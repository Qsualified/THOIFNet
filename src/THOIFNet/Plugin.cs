using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using LiteNetLib;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

[BepInPlugin("org.dongfang.thoifnet","THOIFNet 双人合作",Version)]
[DefaultExecutionOrder(30000)]
public sealed class Plugin : BaseUnityPlugin
{
    internal const string Version=ModVersion.Value;
    internal static Plugin Instance=null!;
    internal static ManualLogSource Log=null!;
#if THOIFNET_TEST
    internal static readonly bool ClientTest=Environment.GetCommandLineArgs().Contains("--thoifnet-clienttest");
    internal static readonly bool LoopbackTest=Environment.GetCommandLineArgs().Contains("--thoifnet-loopback");
    internal static readonly bool Isolated=Environment.GetCommandLineArgs().Contains("--thoifnet-isolated");
#endif
    // Steam sets SteamClientLaunch=1 for every process it starts; a direct double-click does not.
    // Launching from Steam therefore stays vanilla, while running the exe directly enables co-op.
    // --thoifnet-force overrides the check for shortcuts that must always load the mod.
    internal static readonly bool ForceMod=Environment.GetCommandLineArgs().Contains("--thoifnet-force");
    internal static readonly bool VanillaMode=!ForceMod && Environment.GetEnvironmentVariable("SteamClientLaunch")=="1";
#if THOIFNET_TEST
    internal static readonly string SaveDirectory=Path.Combine(Paths.GameRootPath,"THOIFNet-TestSave","run-"+Guid.NewGuid().ToString("N"));
#endif
    internal string Status="正在初始化游戏";
    internal string PairNotice="";
    internal bool Paused;
    internal bool LeavingRoom;
    // A leave that could not be completed safely latches here. Room creation, joining and any new
    // round are refused until the game is restarted: the session may still own the battle scene and
    // the real save references, so starting again would run on top of a half-torn-down state.
    internal bool LeaveFailed;
    private bool visible=true;
    private bool ready,patchesReady;
    private int connectionRequest;
    private bool connectionPending;
    internal int LateCalls;
#if THOIFNET_TEST
    internal bool TestRunning;
    internal static bool IsolatedQuitting {get;private set;}
#endif
    private Rect window=new Rect(20,20,460,420);
    private string address="127.0.0.1",port="7777",remotePort="7777",password="";
    private string roomPassword="";
    private NetworkSession? network;
    private HeroPairStartup? pairStartup;
    internal void SupersedeStartupPairNotice()=>pairStartup?.Supersede();
    private void Awake()
    {
        Instance=this; Log=Logger;
        FireStartupFeedback.Enabled=Config.Bind("Prediction","DefaultFireStartup",true,
            "Show the guest's default-weapon startup before host confirmation.").Value;
#if THOIFNET_TEST
        if(FireStartupTest.Enabled) FireStartupFeedback.Enabled=Environment.GetEnvironmentVariable("THOIFNET_FIRE_STARTUP")!="0";
        if (Isolated)
        {
            Application.quitting+=()=>IsolatedQuitting=true;
            AudioListener.volume=0f;
            Log.LogInfo($"Isolated audio listener volume={AudioListener.volume}");
        }
        if(HeroModeFlowTest.TryStart(this)) return;
#endif
        if(VanillaMode) { Log.LogInfo("THOIFNet " + Version + " skipped: launched from Steam; run the game exe directly for co-op"); enabled=false; return; }
        gameObject.AddComponent<NetworkInputPump>();
#if THOIFNET_TEST
        if(Isolated) Application.logMessageReceived+=(condition,stack,type)=>{if(TestRunning && type==LogType.Exception) {TestRunning=false;Log.LogError("Isolated verification aborted: "+condition);Application.Quit(1);}};
#endif
        var fingerprints=NetworkSession.Fingerprints;
        var harmony=new Harmony("org.dongfang.thoifnet");
#if THOIFNET_TEST
        // Install the test save boundary before any optional/gameplay patch can fail.
        if(Isolated)
        {
            Directory.CreateDirectory(SaveDirectory);
            harmony.Patch(AccessTools.Method(typeof(CrossPlatformFileManager),nameof(CrossPlatformFileManager.GetSaveFilePath)),prefix:new HarmonyMethod(typeof(IsolatedSavePath),nameof(IsolatedSavePath.Prefix)));
            harmony.Patch(AccessTools.Method(typeof(BackupManager),"InitializeBackupPath"),prefix:new HarmonyMethod(typeof(IsolatedSavePath),nameof(IsolatedSavePath.Backup)));
            harmony.Patch(AccessTools.Method(typeof(SaveManager),nameof(SaveManager.LoadPlayerData)),postfix:new HarmonyMethod(typeof(IsolatedFirstRun),nameof(IsolatedFirstRun.Loaded)));
            Log.LogInfo("ISOLATION ready: "+SaveDirectory);
            if(Environment.GetEnvironmentVariable("THOIFNET_TEST_FAIL_AFTER_ISOLATION")=="1") throw new InvalidOperationException("Injected test failure after save isolation");
        }
#endif
        StartCoroutine(InitializeNetworking(harmony,fingerprints));
    }

    private IEnumerator InitializeNetworking(Harmony harmony,Task<(string Game,string Mod)> fingerprints)
    {
        while(!fingerprints.IsCompleted) yield return null;
        if(fingerprints.IsFaulted)
        {
            Status="无法读取游戏或 Mod 指纹："+fingerprints.Exception!.GetBaseException().Message;
            Log.LogError(fingerprints.Exception);
            yield break;
        }
        if(fingerprints.GetAwaiter().GetResult().Game!="3d75ea6939c9c939a94ca8024fae29ed31d0594e90fb52d4cbe3b3b84824a7bb")
        {Status="当前游戏版本不受支持，请使用说明中列出的版本。";Log.LogError(Status);yield break;}
        string pairDirectory=HeroPairSession.ProfileDirectory();
#if THOIFNET_TEST
        PairStartupTest.Begin();
        if(PairStartupTest.Synchronous) PublishStartupPairNotice(HeroPairStartup.InspectPending(pairDirectory),true);
        else
#endif
            pairStartup=new HeroPairStartup(pairDirectory);
#if THOIFNET_TEST
        PairStartupTest.Scheduled();
#endif
        Application.runInBackground=true;
        PlayerMarkers.Configure(Config);
        Performance.Initialize();
        UnityEngine.SceneManagement.SceneManager.sceneLoaded+=ClientSceneLogic.Loaded;
#if THOIFNET_TEST
        Log.LogInfo("THOIFNet "+Version+" loaded; isolated="+Isolated);
#else
        Log.LogInfo("THOIFNet "+Version+" loaded");
#endif
        yield return PatchAllDeferred(harmony);
        if(patchesReady) yield return Initialize();
    }

    private IEnumerator PatchAllDeferred(Harmony harmony)
    {
        var sw=System.Diagnostics.Stopwatch.StartNew();
        var sliceStart=sw.Elapsed;
        var budget=TimeSpan.FromMilliseconds(9);
#if THOIFNET_TEST
        var profile=Environment.GetEnvironmentVariable("THOIFNET_CONTEXT_PROFILE")=="1";
#endif
        bool failed=false;
        foreach(var type in typeof(Plugin).Assembly.GetTypes())
        {
            if(type.GetCustomAttributes(typeof(HarmonyPatch),true).Length==0) continue;
            if(type==typeof(ActorMethodPatch))
            {
                yield return null;
                sliceStart=sw.Elapsed;
                var prefix=new HarmonyMethod(type,nameof(ActorMethodPatch.Prefix));
                var finalizer=new HarmonyMethod(type,nameof(ActorMethodPatch.Finalizer));
                int count=0;
                double workMs=0,maxSliceMs=0;
                foreach(var target in ActorMethodPatch.TargetMethods().Distinct())
                {
                    var started=sw.Elapsed;
                    try {harmony.Patch(target,prefix:prefix,finalizer:finalizer);count++;}
                    catch(Exception ex) {failed=true;Log.LogError("PATCHFAIL "+target+": "+ex);}
                    workMs+=(sw.Elapsed-started).TotalMilliseconds;
                    var slice=sw.Elapsed-sliceStart;
                    maxSliceMs=Math.Max(maxSliceMs,slice.TotalMilliseconds);
                    if(slice>=budget) {yield return null;sliceStart=sw.Elapsed;}
                }
                Log.LogInfo($"PATCH PROFILE {type.Name} methods={count} ms={workMs:F3} maxSliceMs={maxSliceMs:F3}");
                continue;
            }
            try
            {
#if THOIFNET_TEST
                var start=sw.Elapsed.TotalMilliseconds;
                var methods=harmony.CreateClassProcessor(type).Patch();
                var elapsed=sw.Elapsed.TotalMilliseconds-start;
                if(profile && elapsed>=20)
                    Log.LogInfo($"PATCH PROFILE {type.Name} methods={methods?.Count??0} ms={elapsed:F3}");
#else
                harmony.CreateClassProcessor(type).Patch();
#endif
            }
            catch(Exception ex) {failed=true;Log.LogError("PATCHFAIL "+type.Name+": "+ex);}
            if(sw.Elapsed-sliceStart>=budget)
            {
                yield return null;
                sliceStart=sw.Elapsed;
            }
        }
        patchesReady=!failed;
        if(failed) Status="联机补丁初始化失败，请检查日志并重启。";
        else Log.LogInfo("Patches applied in "+sw.ElapsedMilliseconds+"ms");
    }
    private IEnumerator Initialize()
    {
        while(UIMgr.Instance==null) yield return null;
#if THOIFNET_TEST
        if(Isolated)
        {
            Directory.CreateDirectory(SaveDirectory);
            var config=BaseSingleTon<ConfigManager>.Instance;
            File.WriteAllText(Path.Combine(SaveDirectory,"config-map.json"),JsonConvert.SerializeObject(
                new {PracticeGroups=config.cfgPracticeGroup.AllConfigs,PracticeModes=config.cfgPracticeMode.AllConfigs,Bosses=config.cfgBoss.AllConfigs,Tasks=config.cfgTask.AllConfigs,Levels=config.cfgLevel.AllConfigs,Props=config.cfgProps.AllConfigs,SpellCards=config.cfgSpellCard.AllConfigs,Buffs=config.cfgBuff.AllConfigs,Events=config.cfgEvents.AllConfigs,Assets=DataMgr.AssetPathDic,Initial=new{BaseMonoSingleTon<GameManager>.Instance.InitData.StrengthValue,BaseMonoSingleTon<GameManager>.Instance.InitData.PropSlotCountMain,BaseMonoSingleTon<GameManager>.Instance.InitData.CurEquipPropsMain,BaseMonoSingleTon<GameManager>.Instance.InitData.CurEquipSpellCardsMain}},Formatting.Indented));
        }
#endif
        EquipmentCatalog.Initialize();
        ready=true;
        Status="F8 显示/隐藏联机面板。请在主菜单创建或加入房间。";
#if THOIFNET_TEST
        if(!Isolated) yield break;
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        Log.LogInfo("ISOLATED TEST START");
        var args=Environment.GetCommandLineArgs();
        if(args.Contains("--thoifnet-loadouttest")) StartCoroutine(LoadoutUITest());
        if(args.Contains("--thoifnet-dualtest")) StartCoroutine(CoopSession.DualTest());
        if(args.Contains("--thoifnet-smoke"))
        {
            Log.LogInfo("SMOKETEST main menu ready");
            if(PairStartupTest.Enabled)
            {
                while(pairStartup!=null) yield return null;
                PairStartupTest.CheckMenu(PairNotice);
            }
            yield return new WaitForSecondsRealtime(5);
            if(Environment.GetEnvironmentVariable("THOIFNET_VISUAL_PREFABS")=="1") yield return VisualTest.AuditPrefabs();
            ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"smoke.png"));
            yield return new WaitForSecondsRealtime(2);
            Application.Quit();
        }
        if(args.Contains("--thoifnet-hosttest") || args.Contains("--thoifnet-clienttest"))
            StartCoroutine(NetworkTest(args.Contains("--thoifnet-hosttest")));
#endif
    }
#if THOIFNET_TEST
    private IEnumerator NetworkTest(bool host)
    {
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        var benchmarkWidth=Environment.GetEnvironmentVariable("THOIFNET_BENCHMARK_WIDTH");
        int width=FireStartupTest.Enabled?1280:VisualTest.Repair?1600:IntegrationTest.Benchmark && benchmarkWidth!=null?int.Parse(benchmarkWidth):2560;
        Screen.SetResolution(width,width*9/16,FullScreenMode.Windowed);
        if(FireStartupTest.Enabled) {QualitySettings.vSyncCount=0;Application.targetFrameRate=60;}
        yield return new WaitForSecondsRealtime(2);
        var originalSave=BaseSingleTon<SaveManager>.Instance.CurSave1Data;
        if(FrontendTest.Enabled) yield return FrontendTest.Probe();
        var session=new NetworkSession(host,"123456");network=session;
        if (HeroCampTest.Enabled) { yield return HeroCampTest.Run(session); yield break; }
        if (HeroPairTest.Enabled) { yield return HeroPairTest.Run(session); yield break; }
        if (HeroLifecycleTest.Enabled) { yield return HeroLifecycleTest.Run(session); yield break; }
        var expectDisconnect=Environment.GetEnvironmentVariable("THOIFNET_EXPECT_DISCONNECT")=="1";
        var everConnected=false;
        if(host && ContentTest.Enabled) network.Lobby.SelectEncounter(ContentTest.Selection);
        if(host && VisualTest.Repair) network.Lobby.SelectEncounter(VisualTest.Selection);
        if(host && ContentTest.Enabled && ContentTest.Dynamic) network.Lobby.SetLocal(ContentTest.Choice(0));
        var testListening=Path.GetFullPath(Path.Combine(Paths.GameRootPath,"..","frontend-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN")+"-listen"));
        if(host)
        {
            if(!network.Listen(17777)) throw new IOException("Test port is occupied");
            if(FrontendTest.Enabled) File.WriteAllText(testListening,"");
            while(!network.Connected) yield return null;
            if(EquipmentTest.Enabled) network.Lobby.SetLocal(EquipmentTest.Choice(EquipmentTest.StartRound,0));
            if(InputTest.Enabled) network.Lobby.SetLocal(InputTest.Choice(0));
            if(LaserTest.Enabled) network.Lobby.SetLocal(new LoadoutSelection(103,2,-1));
            if(FrontendTest.Enabled)
            {
                network.OpenBossPreparation();
                yield return FrontendTest.Run(network);yield break;
            }
            network.Lobby.EnterEquipment();network.Lobby.ToggleReady();
            while(!network.Lobby.BothReady) yield return null;
            network.Begin();
            if(IntegrationTest.Flow) StartCoroutine(IntegrationTest.HostFlow(network));
            if(ReviveAuditTest.Enabled) StartCoroutine(ReviveAuditTest.Host(network));
            if(EquipmentTest.Enabled) StartCoroutine(EquipmentTest.Host(network));
            if(ResponseTest.Enabled) StartCoroutine(ResponseTest.Host(network));
            if(MotionShadowTest.Enabled) StartCoroutine(MotionShadowTest.Host(network));
            if(FireStartupTest.Enabled) StartCoroutine(FireStartupTest.Host(network));
            if(InputTest.Enabled) StartCoroutine(InputTest.Host(network));
            if(VisualTest.Enabled) StartCoroutine(VisualTest.Host(network));
            if(LaserTest.Enabled) StartCoroutine(LaserTest.Host(network));
            if(ContentTest.Enabled) StartCoroutine(ContentTest.Host(network));
        }
        else
        {
            if(FrontendTest.Enabled) while(!File.Exists(testListening)) yield return null;
            if(!network.Connect("127.0.0.1",int.Parse(Environment.GetEnvironmentVariable("THOIFNET_TEST_REMOTE_PORT")??"17777"))) throw new IOException("Client network could not start");
        }
        if(!host && FrontendTest.Enabled) {yield return FrontendTest.Run(network);yield break;}
        if(!host)
        {
            while(!network.Connected || !network.Lobby.ConfigurationReceived) yield return null;
            // ConfigurationReceived is not enough: the host's initial Lobby and its SetLocal echo can
            // still carry Selecting=true until the host presses EnterEquipment, and ToggleReady
            // refuses while Selecting. Waiting only on the configuration left the guest ready-less,
            // so the host never saw BothReady and never sent Begin. Wait for the selection phase to
            // actually end, with a finite diagnostic instead of a silent 180 s stall.
            var selectUntil=Time.realtimeSinceStartup+60f;
            while(network.Lobby.Selecting)
            {
                if(Time.realtimeSinceStartup>selectUntil) throw new TimeoutException("Guest waited for the host to leave selection: connected="+network.Connected+" configuration="+network.Lobby.ConfigurationReceived+" selecting="+network.Lobby.Selecting);
                yield return null;
            }
            if(ContentTest.Enabled && ContentTest.Dynamic) network.Lobby.SetLocal(ContentTest.Choice(1));if(EquipmentTest.Enabled) network.Lobby.SetLocal(EquipmentTest.Choice(EquipmentTest.StartRound,1));if(InputTest.Enabled) network.Lobby.SetLocal(InputTest.Choice(0));if(LaserTest.Enabled) network.Lobby.SetLocal(new LoadoutSelection(103,2,-1));
            if(FireStartupTest.Enabled)
                network.Lobby.SetLocal(new LoadoutSelection(network.Lobby.Choices[1].Props.Select(_=>-1).ToArray(),new[]{-1,-1,-1,-1}));
            if(MotionShadowTest.Enabled)
            {
                var props=network.Lobby.Choices[1].Props.Select(id=>id>=0 && DataMgr.PropsDic[id].type==1?id:-1).ToArray();
                network.Lobby.SetLocal(new LoadoutSelection(props,new[]{-1,-1,-1,-1}));
            }
            network.Lobby.ToggleReady();
            if(VisualTest.Repair) StartCoroutine(VisualTest.Audit(network));
        }
        if(expectDisconnect && Environment.GetEnvironmentVariable("THOIFNET_DISCONNECT_PAUSED")=="1")
            StartCoroutine(ConsolidationTest.PauseForDisconnect(session));
        if(ConsolidationTest.Enabled)
        {
            yield return ConsolidationTest.Run(session);
            LeaveRoom();
            yield return ConsolidationTest.Wait(()=>!CoopSession.Active && !LeavingRoom,"main menu return",20);
            if(!ReferenceEquals(originalSave,BaseSingleTon<SaveManager>.Instance.CurSave1Data) || Time.timeScale!=1f ||
                !MainMenuPanel.Instance.gameObject.activeInHierarchy || PausePanel.Instance.gameObject.activeInHierarchy)
                throw new InvalidOperationException("CONSOLIDATION menu, pause or save still belongs to battle after leave");
            ConsolidationTest.CheckSettingsAfterLeave();
            Log.LogInfo("CONSOLIDATION LEAVE PASS");
            Application.Quit();
            yield break;
        }
        var until=Time.realtimeSinceStartup+(ContentTest.Enabled?260:VisualTest.Enabled?300:LaserTest.Enabled?160:InputTest.Enabled?400:EquipmentTest.Enabled?850:IntegrationTest.Flow?210:ResponseTest.Enabled?200:MotionShadowTest.Enabled || FireStartupTest.Enabled?90:ReviveAuditTest.Enabled?130:50);
        uint preparedEpoch=0;
        var lastStage=0;var audioPauseChecked=false;var deathCaptured=false;
        var captureAt=float.PositiveInfinity;
        while(Time.realtimeSinceStartup<until)
        {
            if(!everConnected && session.Connected) {everConnected=true;Log.LogInfo("NETTEST peer connected");}
            if(expectDisconnect && everConnected && !session.Connected) break;
            if(!host && network.InBattle && !CoopSession.Starting)
            {
                if(InputTest.Enabled)
                {
                    if(CoopSession.Finished)
                    {
                        if(network.Epoch>=InputTest.Rounds) break;
                        if(preparedEpoch!=network.Epoch) {preparedEpoch=network.Epoch;network.InBattle=false;network.Lobby.SetLocal(InputTest.Choice((int)network.Epoch));network.Lobby.ToggleReady();}
                    }
                }
                else if(EquipmentTest.Enabled)
                {
                    if(CoopSession.Finished)
                    {
                        if(network.Epoch>=EquipmentTest.Rounds-EquipmentTest.StartRound) break;
                        if(preparedEpoch!=network.Epoch)
                        {
                            preparedEpoch=network.Epoch;network.InBattle=false;
                            Diagnostics.Capture("equipment-"+network.Epoch+".json");
                            network.Lobby.SetLocal(EquipmentTest.Choice((int)network.Epoch+EquipmentTest.StartRound,1));network.Lobby.ToggleReady();
                        }
                    }
                }
                else if(IntegrationTest.Flow)
                {
                    if(network.Epoch==1 && network.World.Hud.Ready && network.World.Hud.Players[1].Dead && !deathCaptured)
                    {
                        deathCaptured=true;
                        yield return new WaitForEndOfFrame();
                        if(!IntegrationTest.Benchmark) {Diagnostics.Capture("health-dead.json");ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"health-dead.png"));}
                        if(!CoopHud.HealthRoot!.GetComponentsInChildren<UnityEngine.UI.Text>().Single().text.Contains("观战")) throw new InvalidOperationException("Dead player HUD lacks spectator status");
                        Log.LogInfo("FLOWTEST PASS dead player HUD shows spectator status");
                    }
                    if(network.Epoch>=2 && Paused && !audioPauseChecked) {yield return IntegrationTest.AudioPause();audioPauseChecked=true;}
                    if(network.Epoch>=2 && network.World.BossStage!=lastStage && network.World.BossStage>0)
                    {
                        lastStage=network.World.BossStage;
                        captureAt=Time.realtimeSinceStartup+(lastStage==5?18:7);
                        if(!IntegrationTest.Benchmark) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"client-stage-"+lastStage+".png"));
                        Log.LogInfo("FLOWTEST client stage="+lastStage);
                    }
                    if(Time.realtimeSinceStartup>=captureAt)
                    {
                        yield return new WaitForEndOfFrame();
                        if(!IntegrationTest.Benchmark) Diagnostics.Capture("client-stage-"+lastStage+".json");
                        IntegrationTest.Presentation(network);
                        if(!IntegrationTest.Benchmark) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"client-stage-"+lastStage+"-attack.png"));
                        captureAt=float.PositiveInfinity;
                    }
                    if(network.Epoch>=2 && CoopSession.Finished && network.World.BossStage==5) break;
                }
                else if(MotionShadowTest.Enabled)
                {
                    MotionShadowTest.GuestVerifyWhenReady(network);
                    if(CoopSession.Finished) break;
                }
                else if(ContentTest.Enabled || ReviveAuditTest.Enabled || FireStartupTest.Enabled) {if(CoopSession.Finished) break;}
                else if(ResponseTest.Enabled || VisualTest.Enabled || LaserTest.Enabled) {if(CoopSession.Finished && (!(VisualTest.Enabled || LaserTest.Enabled) || VisualTest.Complete)) break;}
                else if(!EquipmentTest.Enabled && network.World.ReceivedSnapshots>220) break;
            }
            if(!session.Connected) break;
            yield return null;
        }
        if(expectDisconnect)
        {
            if(!everConnected || session.Connected)
            {
                Log.LogError("DISCONNECT fault not observed: everConnected="+everConnected+" connected="+session.Connected);
                Application.Quit(1);
                yield break;
            }
            Log.LogInfo("DISCONNECT peer gone; auditing "+(host?"host":"client")+" cleanup");
            var deadline=Time.realtimeSinceStartup+20;
            while(CoopSession.Active || LeavingRoom)
            {
                if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Disconnect cleanup timed out: Active="+CoopSession.Active+" LeavingRoom="+LeavingRoom);
                yield return null;
            }
            yield return new WaitForSecondsRealtime(1);
            var visuals=UnityEngine.Object.FindObjectsByType<GameObject>(FindObjectsInactive.Include,FindObjectsSortMode.None).FirstOrDefault(g=>g.name=="THOIFNet-Visuals");
            var saveRestored=ReferenceEquals(originalSave,BaseSingleTon<SaveManager>.Instance.CurSave1Data);
            var hudRestored=BattlePanel.Instance.enabled && BattlePanel.Instance.SpellChange.enabled;
            var clockRestored=Time.timeScale==1;
            var pauseCleared=!Paused && !RemotePausePending && !PausePanel.Instance.gameObject.activeInHierarchy;
            var ok=!CoopSession.Active && !LeavingRoom && visuals==null && saveRestored && hudRestored && clockRestored && pauseCleared;
            Log.LogInfo("DISCONNECT CLEANUP "+(ok?"PASS":"FAIL")+" Active="+CoopSession.Active+" LeavingRoom="+LeavingRoom+" visualsInactiveIncl="+(visuals==null?"none":visuals.name)+" save="+saveRestored+" hud="+hudRestored+" pauseCleared="+pauseCleared+" timeScale="+Time.timeScale);
            Application.Quit(ok?0:1);
            yield break;
        }
        if(!host)
        {
            if(!SceneEnvironment.Synchronized || !BattlePanel.Instance.gameObject.activeInHierarchy) throw new InvalidOperationException("Client background/HUD not ready");
            if(IntegrationTest.Flow && CombatTips.VisibleWarnings==0) throw new InvalidOperationException("Native invincibility warning was never visible on guest");
            if(IntegrationTest.Flow && !audioPauseChecked) throw new InvalidOperationException("Music pause was not observed");
            Log.LogInfo("PRESENTATIONTEST PASS native P2 HUD and background; pooled="+network.World.ReusedReplicas+" created="+network.World.CreatedReplicas);
            yield return new WaitForEndOfFrame();
            IntegrationTest.Presentation(network);
            if(!IntegrationTest.Benchmark) Diagnostics.Capture();
            Log.LogInfo("NETTEST snapshots="+network.World.ReceivedSnapshots+" HP="+string.Join(",",network.World.Health)+" Boss="+network.World.BossHealth+"/"+network.World.BossMaxHealth+" stage="+network.World.BossStage+"/"+network.World.BossStageCount+" hazards="+network.World.ReceivedHazards+" P1="+network.World.PlayerPositions[0]+" P2="+network.World.PlayerPositions[1]);
            if(!IntegrationTest.Benchmark) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"client.png"));
            yield return new WaitForSecondsRealtime(2);
            if(ResponseTest.Enabled) ResponseTest.Verify(network);
            if(FireStartupTest.Enabled) FireStartupTest.Verify(network);
            var passed=(EquipmentTest.Enabled?network.Epoch>=EquipmentTest.Rounds-EquipmentTest.StartRound:ContentTest.Enabled?network.World.ReceivedSnapshots>30 && CoopSession.Finished:network.World.ReceivedSnapshots>220) && (!IntegrationTest.Flow || (network.Epoch>=2 && CoopSession.Finished && network.World.BossStage==5));
            Log.LogInfo("NETTEST client passed="+passed);
            Performance.Save();
            if(IntegrationTest.Flow && !IntegrationTest.Benchmark) yield return IntegrationTest.HealthResolutions(network);
            network.Send(Message.Leave);
            network.Dispose();network=null;
            yield return CoopSession.Leave();
            yield return new WaitForSecondsRealtime(1);
            if(CoopSession.Active || GameObject.Find("THOIFNet-Visuals")!=null || !ReferenceEquals(originalSave,BaseSingleTon<SaveManager>.Instance.CurSave1Data) || !BattlePanel.Instance.enabled || !BattlePanel.Instance.SpellChange.enabled) throw new InvalidOperationException("Client leave did not restore menu state");
            Log.LogInfo("NETTEST client cleanup completed; original save and native HUD restored");
            Application.Quit(passed?0:1);
        }
        else {while(CoopSession.Active) yield return null; Log.LogInfo("NETTEST host cleanup completed"); yield return new WaitForSecondsRealtime(1);Application.Quit();}
    }
    private IEnumerator LoadoutUITest()
    {
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        Screen.SetResolution(2560,1440,FullScreenMode.Windowed);
        TestRunning=true;Log.LogInfo("LOADOUTTEST START");
        network=new NetworkSession(true,"123456");
        if(!network.Listen(17779)) throw new IOException("UI test port occupied");
        EquipmentUI.Show(network);
        while(EquipmentUI.Instance==null || !EquipmentUI.Instance.Built) yield return null;
        yield return new WaitForSecondsRealtime(3);
        EquipmentUI.Instance.TestSelect(1,4);
        EquipmentUI.Instance.TestSelect(2,14);
        EquipmentUI.Instance.TestSelect(0,118);
        yield return new WaitForSecondsRealtime(2);
        ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"loadout-weapons.png"));
        yield return new WaitForSecondsRealtime(1);
        EquipmentUI.Instance.TestSelect(1,4);
        yield return new WaitForSecondsRealtime(1);
        ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"loadout-spells.png"));
        if(!EquipmentUI.Instance.IconsVisible) throw new InvalidOperationException("Loadout icons are not visible");
        var value=network.Lobby.Choices[0];
        if(value.Weapon!=118 || value.Q!=4 || value.E!=14 || EquipmentCatalog.Cost(value)!=5) throw new InvalidOperationException("UI selection did not update the loadout model");
        if(EquipmentCatalog.Validate(new LoadoutSelection(118,3,6)).Length==0 || EquipmentCatalog.Validate(new LoadoutSelection(118,1,1)).Length==0) throw new InvalidOperationException("Invalid loadout accepted");
        var ui=EquipmentUI.Instance;ui.TestSelect(0,118);yield return new WaitForSecondsRealtime(1);
        var inventory=ui.GetComponentsInChildren<EquipmentCard>(true).Single(c=>c.Slot<0 && c.Id==118);
        var slot=ui.GetComponentsInChildren<EquipmentCard>(true).Single(c=>c.Slot==10);
        var destination=ui.GetComponentsInChildren<EquipmentCard>(true).Single(c=>c.Slot==11);
        UnityEngine.EventSystems.PointerEventData Pointer(GameObject target)
        {
            Canvas.ForceUpdateCanvases();var rect=(RectTransform)target.transform;var point=RectTransformUtility.WorldToScreenPoint(null,rect.TransformPoint(rect.rect.center));
            var pointer=new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current) {position=point,button=UnityEngine.EventSystems.PointerEventData.InputButton.Left};
            var hits=new System.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();UnityEngine.EventSystems.EventSystem.current.RaycastAll(pointer,hits);
            if(hits.Count==0 || !hits[0].gameObject.transform.IsChildOf(target.transform))
            {
                if(EncounterUI.Instance!=null) EquipmentUI.DiagnosticsView(EncounterUI.Instance.gameObject,"blocked-ui.json");
                throw new InvalidOperationException("Native UI control blocked: "+target.name+" point="+point+" top="+(hits.Count>0?hits[0].gameObject.name:"none"));
            }
            pointer.pointerCurrentRaycast=hits[0];return pointer;
        }
        var mouse=Pointer(inventory.gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        mouse=Pointer(slot.gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.beginDragHandler);
        var drop=Pointer(destination.gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(drop.pointerCurrentRaycast.gameObject,drop,UnityEngine.EventSystems.ExecuteEvents.dropHandler);
        UnityEngine.EventSystems.ExecuteEvents.Execute(slot.gameObject,drop,UnityEngine.EventSystems.ExecuteEvents.endDragHandler);
        if(network.Lobby.Choices[0].Props[1]!=118) throw new InvalidOperationException("Native drag did not move weapon");
        mouse=Pointer(destination.gameObject);mouse.button=UnityEngine.EventSystems.PointerEventData.InputButton.Right;
        UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        if(network.Lobby.Choices[0].Weapon!=-1) throw new InvalidOperationException("Native right click did not unload");
        InputMgr.HAction?.Invoke(1);InputMgr.SouthD?.Invoke(1);
        Log.LogInfo("LOADOUTTEST PASS original book, raycast mouse clicks, drag/drop, right-click removal, controller callbacks, slots and strength checks");
        EquipmentUI.Hide();EncounterUI.Show(network);
        while(EncounterUI.Instance==null || !EncounterUI.Instance.Built) yield return null;
        yield return new WaitForSecondsRealtime(3);
        ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"encounter-practice.png"));
        yield return new WaitForSecondsRealtime(1);
        var encounter=EncounterUI.Instance;
        var bossButton=encounter.GetComponentsInChildren<NativeLobbyClick>(true).Single(c=>c.name=="CoopBoss-2");
        mouse=Pointer(bossButton.gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        if(network.Lobby.Encounter.Boss!=2) throw new InvalidOperationException("Original boss list click did not select Marisa");
        yield return new WaitForSecondsRealtime(.25f);
        var stageButton=encounter.GetComponentsInChildren<NativeLobbyClick>(true).Single(c=>c.name=="CoopStage-0");
        mouse=Pointer(stageButton.gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        if(network.Lobby.Encounter.Stage!=0 || EquipmentCatalog.StrengthLimit!=12 || EquipmentCatalog.PropSlots!=5) throw new InvalidOperationException("Practice selection or budget failed");
        var native=(CompassPanel)HarmonyLib.AccessTools.Field(typeof(EncounterUI),"view").GetValue(encounter);
        mouse=Pointer(native.ChallengeMode.gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        if(!network.Lobby.Encounter.Challenge) throw new InvalidOperationException("Native challenge checkbox did not update the room");
        mouse=Pointer(native.MenuBtns[1].gameObject);UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        yield return new WaitForSecondsRealtime(1);ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"encounter-challenges.png"));
        yield return new WaitForSecondsRealtime(1);
        Log.LogInfo("ENCOUNTERUI PASS original clipboard, raycast boss/phase clicks, native challenge checkbox and max practice budget");
        var budgets=EncounterCatalog.Bosses.Select(d=>new {Boss=d.Boss.id,d.Name,Normal=EncounterCatalog.Budget(new EncounterSelection(d.Boss.id)),Challenge=d.Hard!=null,Phases=d.Normal.stageIndex.Take(d.Normal.stageNames.Count).ToArray()}).ToArray();
        File.WriteAllText(Path.Combine(SaveDirectory,"lobby-result.json"),Newtonsoft.Json.JsonConvert.SerializeObject(new {Version=Version,Protocol=Protocol.Version,ModSha256=NetworkSession.ModHash,Weapons=EquipmentCatalog.Weapons.Length,Spells=EquipmentCatalog.Spells.Length,Items=EquipmentCatalog.Items.Length,Badges=EquipmentCatalog.Badges.Length,Budgets=budgets,Mouse=true,Drag=true,ControllerCallbacks=true},Newtonsoft.Json.Formatting.Indented));
        EncounterUI.Hide();
        network.Lobby.ToggleReady();network.Dispose();network=null;
        yield return new WaitForSecondsRealtime(2);
        if(EquipmentVisuals.HeldResources!=0) throw new InvalidOperationException("Closing preparation left preload handles");
        if(!MainMenuPanel.Instance.gameObject.activeInHierarchy) throw new InvalidOperationException("Preparation UI did not restore main menu");
        Application.Quit();
    }
#endif
    internal void HidePanel()=>visible=false;
    internal void ShowPanel()=>visible=true;
    // Both peers may open the original pause menu. Only the host owns the clock, so a guest
    // request is forwarded and applied when the host echoes Message.Pause back.
    internal void OpenPause()
    {
        if(RoundPresentation.Blocked) return;
        if(CoopSession.Hero==null) visible=true;
        if(CoopSession.Host)
        {
            Paused=true;Time.timeScale=0;BattleMusic.SetPaused(true);
            network?.SendPause(true);
        }
        else if(guestPauseRequest==false)
        {
            reopenAfterResume=true;
        }
        else if(guestPauseRequest!=true)
        {
            guestPauseRequest=true;
            network?.RequestPause(true);
        }
    }
    private bool? guestPauseRequest;
    private bool reopenAfterResume;
    internal bool GuestWantsPause=>reopenAfterResume || (guestPauseRequest??Paused);
    internal bool GuestPausePreview=>GuestWantsPause && !Paused;

    internal void ReceivePauseState(NetworkSession session,bool pause,bool rejected)
    {
        var blocked=RoundPresentation.Blocked || CoopSession.Starting || CoopSession.Finished || !session.InBattle;
        if(rejected || blocked && !pause)
        {
            guestPauseRequest=null;
            reopenAfterResume=false;
            if(!pause || blocked)
            {
                var panel=PausePanel.m_Instance;
                if(panel!=null && (panel.gameObject.activeSelf || panel.ShowDuration))
                {
                    if(panel.gameObject.activeSelf) CoopPauseTasks.CloseSettingsPage(panel);
                    CoopPauseTasks.HideImmediately(panel);
                }
                if(!pause && Paused)
                {
                    // A scene transition owns the clock while it is still running.
                    Paused=false;BattleMusic.SetPaused(false);
                    if(!blocked) Time.timeScale=1;
                    CoopPauseTasks.GuestEffects(session,false);
                }
                return;
            }
        }
        if(blocked) return;
        var changed=Paused!=pause;
        ApplyPauseState(pause);
        if(changed) CoopPauseTasks.GuestEffects(session,pause);

        if(guestPauseRequest==false)
        {
            // A true can arrive while a cancel is in flight. Apply it to the clock,
            // keep the menu dismissed, and serialize any new open behind the false.
            if(pause) return;
            guestPauseRequest=null;
            if(reopenAfterResume)
            {
                reopenAfterResume=false;
                OpenPause();
                return;
            }
        }
        guestPauseRequest=null;
        if(pause) CoopPausePanel.Open(PausePanel.Instance,null);
        else HidePausePanelIfOpen();
    }

    // A guest request carries the state it wants; the host applies it and echoes Message.Pause so
    // both sides converge. Toggling on the host would desync if requests crossed.
    //
    // The host must also show its own menu. Mirroring only the clock left the host frozen with no
    // menu while the guest sat on a pause screen, which is what "guest presses ESC, host shows
    // nothing" looked like. Opening the panel goes through the native path, so the DelayShow postfix
    // would normally broadcast again; the flag suppresses exactly that one echo.
    internal bool SuppressPauseBroadcast;
    // True while a peer-requested pause is being shown through the native path. The focus guard in
    // CoopPausePanel must not drop it: that request is not local input, and dropping it left the
    // guest frozen on its own menu with a host that never opened one.
    internal bool RemotePausePending;
    private uint remotePauseAttempt;
    internal void SetPauseFromGuest(bool pause)
    {
        if(!CoopSession.Host) return;
        if(!pause)
        {
            // An unpause is authoritative: it cancels any open still pending and tells the guest to
            // resume even if this side never got as far as setting Paused itself.
            CancelRemotePauseOpening();
            ApplyPauseState(false);
            HidePausePanelIfOpen();
            network?.SendPause(false);
            return;
        }
        // A second pause request while the native panel is still opening is the same intent; opening
        // again would queue a second DelayShow and double the confirmation.
        if(RemotePausePending) return;
        // Nothing is frozen or broadcast here. Native Show() has several guards that can return
        // without opening anything, and freezing first left both peers on a frozen frame with no
        // menu - the reported "guest paused, host shows nothing". The clock keeps running while the
        // panel is requested, and DelayShow (postfix below) confirms the pause once it really opened.
        if(Paused)
        {
            network?.SendPause(true);
            return;
        }
        var attempt=++remotePauseAttempt;
        RemotePausePending=true;
        // The opening must not be suppressed: this request is the one that has to be published.
        SuppressPauseBroadcast=false;
        // A panel that is already visible cannot run DelayShow again, so it is its own confirmation -
        // but only when it is actually operable. A leftover panel with a dead continue button is not a
        // menu the player can leave, so the bounded check below must judge it instead.
        if(CoopSession.Active && PausePanel.Instance!=null && PausePanel.Instance.gameObject.activeInHierarchy)
        {
            if(CoopHostPauseDelayShow.ContinueOperable(PausePanel.Instance)) {ConfirmRemotePause();return;}
            // A visible but inoperable panel is not a menu the player can leave; let the bounded
            // check decide instead of confirming a pause nobody can cancel.
            if(network!=null) StartCoroutine(VerifyRemotePause(network,network.Epoch,attempt));
            return;
        }
        PausePanel.Instance?.Show();
        // Even without a PausePanel instance the bounded check still runs and releases the guest.
        if(network!=null) StartCoroutine(VerifyRemotePause(network,network.Epoch,attempt));
    }
    // Called from the host's DelayShow postfix once the native panel has really opened.
    internal void ConfirmRemotePause()
    {
        if(!RemotePausePending) return;
        RemotePausePending=false;remotePauseAttempt++;
        ApplyPauseState(true);
        network?.SendPause(true);
    }
    private void ApplyPauseState(bool pause)
    {
        Paused=pause;Time.timeScale=pause?0:1;BattleMusic.SetPaused(pause);
    }
    // Only the close side is shared; opening always goes through the native Show path above so its
    // own guards still decide whether a menu can appear.
    internal void HidePausePanelIfOpen()
    {
        var panel=PausePanel.m_Instance;
        if(!CoopSession.Active || panel==null || !panel.gameObject.activeInHierarchy) return;
        SuppressPauseBroadcast=true;
        try
        {
            CoopPauseTasks.CloseSettingsPage(panel);
            panel.Hide();
        }
        finally {SuppressPauseBroadcast=false;}
    }
    // The native path can refuse the request, and a panel left behind by the session can be visible
    // with a dead continue button. Either way the guest must not stay frozen on a menu nobody can
    // leave, so a pending open that produced no operable panel is released with an authoritative
    // resume. The operability test is the same one DelayShow confirms with.
    private IEnumerator VerifyRemotePause(NetworkSession session,uint epoch,uint attempt)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        if(attempt!=remotePauseAttempt || network!=session || session.Epoch!=epoch || !session.InBattle) yield break;
        if(!RemotePausePending) yield break;
        // A panel that opened late (after this check started) is still a real pause: confirm it the
        // same way DelayShow does instead of rejecting an operable menu. Only when nothing usable
        // exists is the pending state cleared and the guest released.
        if(PausePanel.Instance!=null && PausePanel.Instance.gameObject.activeInHierarchy && CoopHostPauseDelayShow.ContinueOperable(PausePanel.Instance))
        {
            ConfirmRemotePause();
            yield break;
        }
        CancelRemotePauseOpening();
        Log.LogWarning("Peer pause request produced no operable menu (panel="+(PausePanel.Instance==null?"missing":PausePanel.Instance.gameObject.activeInHierarchy?"inactive":"inoperable")+"); resuming the battle");
        HidePausePanelIfOpen();
        ApplyPauseState(false);
        session.SendPause(false);
        Status="暂停菜单未能打开，已恢复战斗";
    }
    private void CancelRemotePauseOpening()
    {
        RemotePausePending=false;remotePauseAttempt++;
        CoopPauseTasks.CancelOpening();
    }
    internal void ResetPauseForRound()
    {
        CancelRemotePauseOpening();
        guestPauseRequest=null;
        reopenAfterResume=false;
        CoopPauseTasks.Reset();
        if(Paused) ApplyPauseState(false);
    }

    // Leaving the menu must resume the clock the same way it was suspended.
    internal void ClosePause()
    {
        if(SuppressPauseBroadcast) return;
        // An open that has not been confirmed yet is abandoned here: closing the menu while the
        // native path is still pending must not let its late DelayShow confirm a pause nobody wants.
        // This runs even when the session is no longer active, so a pending open cannot outlive the
        // round that requested it.
        CancelRemotePauseOpening();
        if(!CoopSession.Active) return;
        if(CoopSession.Host)
        {
            if(!Paused) return;
            Paused=false;Time.timeScale=1;BattleMusic.SetPaused(false);
            network?.SendPause(false);
        }
        else
        {
            var wasWanted=GuestWantsPause;
            reopenAfterResume=false;
            if(!wasWanted || guestPauseRequest==false) return;
            guestPauseRequest=false;
            network?.RequestPause(false);
        }
    }
    private IEnumerator PrepareConnection(bool host,int targetPort,string targetName,string code)
    {
        var request=++connectionRequest;
        connectionPending=true;
        Status=host?"正在准备创建房间…":"正在解析地址并准备加入…";
        var directory=HeroPairSession.ProfileDirectory();
        var preparation=Task.Run(() => {
            var target=host?null:new IPEndPoint(NetUtils.ResolveAddress(targetName),targetPort);
            return (Target:target,Identity:(directory,HeroPairStore.Identity(directory)));
        });
        while(!preparation.IsCompleted) yield return null;
        try
        {
            var result=preparation.GetAwaiter().GetResult();
            if(request!=connectionRequest) yield break;
            if(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy)
            {Status="请在游戏主菜单创建或加入房间。";yield break;}
            network=new NetworkSession(host,code,result.Identity);
            if(host?network.Listen(targetPort):network.Connect(result.Target!))
            {
                if(host) roomPassword=code;
                Status=host?"房间已创建，等待另一名玩家连接":"正在连接房主";
            }
            else
            {
                network.Dispose();network=null;
                Status=host?"端口监听失败，请换一个端口":"网络启动失败";
            }
        }
        catch(Exception ex) when(ex is SocketException || ex is ArgumentException || ex is IOException ||
            ex is UnauthorizedAccessException || ex is InvalidDataException)
        {
            Log.LogError("Room preparation failed: "+ex);
            if(request==connectionRequest)
            {
                network?.Dispose();network=null;
                Status=(host?"创建房间失败：":"加入房间失败：")+ex.Message;
            }
        }
        finally {if(request==connectionRequest) connectionPending=false;}
    }

    internal void LeaveRoom(bool notify=true)
    {
        if(LeavingRoom || network==null) return;
        StartCoroutine(ExitRoom(notify));
    }
    private IEnumerator ExitRoom(bool notify)
    {
        LeavingRoom=true;var previous=network!;var battle=CoopSession.Active;
        string? failure=null;
        // Leaving abandons any open still in flight, so a late native confirmation cannot resurrect a
        // pause in the room that is being torn down.
        ClosePause();
        // C# forbids yield inside a try that has a catch, so the body runs as its own coroutine and
        // this wrapper advances it by hand. That keeps every step guarded: a throw used to leave
        // LeavingRoom set forever, after which LeaveRoom returned immediately, NetworkSession.Update
        // stopped polling and the session froze with no way back.
        var body=ExitRoomBody(previous,battle,notify);
        while(true)
        {
            object? current;
            try
            {
                if(!body.MoveNext()) break;
                current=body.Current;
            }
            catch(Exception exception)
            {
                failure="离开房间时出错："+exception.Message;
                Log.LogError("ExitRoom failed: "+exception);
                break;
            }
            yield return current;
        }
        // A failed leave may still own the battle scene and the real save references. Latch it so no
        // later room creation, join or round start runs on top of that half-torn-down state.
        if(failure==null && battle && CoopSession.Active)
            failure="合作状态未能安全结束，请退出游戏后重新启动";
        if(failure!=null)
        {
            LeaveFailed=true;
            ApplyPauseState(false);
            LeavingRoom=false;
            ShowPanel();
            Status=failure;
            yield break;
        }
        Paused=false;Time.timeScale=1;
        LeavingRoom=false;
        ShowPanel();
        if(notify) Status="已离开房间";
    }
    private IEnumerator ExitRoomBody(NetworkSession previous,bool battle,bool notify)
    {
        if (!battle) MainMenuPanel.Instance.gameObject.SetActive(false);
        EquipmentUI.Hide();EncounterUI.Hide();RoundPresentation.Reset();
        yield return null;
        if(CoopSession.Hero is HeroRun hero && previous.Host)
        {
            if(previous.SaveHeroExit(hero) && notify)
            {
                var sync=previous.SyncHeroExit();
                while(sync.MoveNext()) yield return sync.Current;
            }
        }
        if(notify) {previous.Send(Message.Leave);previous.FlushLatencySensitive();}
        previous.Dispose();network=null;
        if(battle)
        {
            // Advance Leave by hand so its exceptions surface from this body's MoveNext, where the
            // ExitRoom wrapper already logs and latches them. `yield return CoopSession.Leave()`
            // handed the nested enumerator to Unity's driver instead, so a throw there escaped.
            var leave=CoopSession.Leave();
            try {while(leave.MoveNext()) yield return leave.Current;}
            finally {(leave as IDisposable)?.Dispose();}
            if (CoopSession.Active) yield break;
        }
        else
        {
            // Leaving from selection/preparation never ran the native scene change, so nothing
            // restored the menu: DelayShow -> Step0 never ran, m_Step kept the previous screen's
            // value and SceneMask stayed black. A stray Enter then clicked "continue game".
            // Route this path through the same native change the battle path already uses.
            Time.timeScale=1;
            BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,BaseSingleTon<ConfigManager>.Instance.cfgLevel[-2]);
            var flowDeadline=Time.realtimeSinceStartup+8;
            while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy)
            {
                if(Time.realtimeSinceStartup>flowDeadline) throw new TimeoutException("Main menu did not return after leaving preparation");
                yield return null;
            }
        }
        // The native flow above already ran DelayShow -> Step0 and cleared SceneMask; only the
        // final activation is needed. Finish the initiating UI input cycle first.
        yield return null;
        var actions=((UnityEngine.InputSystem.PlayerInput)AccessTools.Field(typeof(InputMgr),"m_PlayerInput").GetValue(null)).actions;
        while(Input.GetMouseButton(0) || actions["South"].IsPressed() || actions["East"].IsPressed() || actions["Start"].IsPressed()) yield return null;
        UnityEngine.EventSystems.EventSystem.current.SetSelectedGameObject(null);
        Paused=false;Time.timeScale=1;
        var menu=MainMenuPanel.Instance;
        if(menu!=null)
        {
            menu.gameObject.SetActive(true);
            // Native DelayShow runs "m_Step = -1; Step0();" only after FadeIn, and that FadeIn can
            // abort on an original DOTween null-target tween, leaving m_Step on the previous
            // screen so a stray Enter clicked "continue game" behind a black mask. Reset the step
            // machine explicitly instead of relying on the native chain reaching Step0.
            AccessTools.FieldRefAccess<MainMenuPanel,int>("m_Step")(menu)=-1;
            // CanEnterStep refuses while m_ChangeCD is still counting down from the previous page.
            AccessTools.FieldRefAccess<MainMenuPanel,float>("m_ChangeCD")(menu)=0f;
            menu.Step0();
        }
        // Guest mask clearing is skipped for the whole leave sequence (CoopSession.Starting) and stops
        // for good once Active drops, so a native change that left SceneMask black stayed black.
        UIMgr.Instance.SceneMask.gameObject.SetActive(false);
    }
    internal void PollNetwork()=>network?.Update();
    // Each stage runs behind its own guard: one throwing stage must not skip the rest of the
    // frame. Before this, a failed sprite lookup inside World.Update skipped HUD, remote-input
    // flush and performance sampling every frame while the session kept running - the player
    // saw a frozen-looking game with no error. Failures are logged once per stage until the
    // stage recovers, so a per-frame throw cannot flood the log.
    private bool updateFailed,worldFailed,backgroundFailed,hudFailed;
    private void PublishStartupPairNotice((string Notice,string Log,bool Error) result,bool apply)
    {
        if(result.Error) Log.LogError(result.Log);
        else if(apply && result.Log.Length!=0) Log.LogInfo(result.Log);
        if(apply) PairNotice=result.Notice;
#if THOIFNET_TEST
        PairStartupTest.Published(result,apply,PairNotice);
#endif
    }
    private void Update()
    {
        if(pairStartup?.Completed==true
#if THOIFNET_TEST
            && PairStartupTest.CanPublish
#endif
          )
        {
            var startup=pairStartup;
            pairStartup=null;
            bool apply=startup.TryTake(out var result);
            PublishStartupPairNotice(result,apply);
        }
        Performance.PublishSaves();
        if(Input.GetKeyDown(KeyCode.F8)) visible=!visible;
        CoopCamera.Update();

        Stage(ref updateFailed,"Update",()=>{CoopSession.Update();RoundPresentation.Update();});
    }
    private void LateUpdate()
    {
        LateCalls++;
        var start=System.Diagnostics.Stopwatch.GetTimestamp();
        Stage(ref worldFailed,"World",()=>{network?.World.Update();BattleMusic.Update();});
        Performance.SyncTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
        start=System.Diagnostics.Stopwatch.GetTimestamp();
        Stage(ref backgroundFailed,"Background",SceneEnvironment.Present);
        Performance.BackgroundTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
        start=System.Diagnostics.Stopwatch.GetTimestamp();
        Stage(ref hudFailed,"Hud",()=>{
            if(network is {Host:false})
            {
                network.World.PresentCamera();
                CoopSession.Hero?.Camp.PresentGuestBagText();
            }
            if(CoopSession.Hero is HeroRun hero)
            {
                hero.Camp.PresentCancelTip(hero);
                hero.Rewards.PresentWaitingPrompt(hero,network);
            }
            ClientSceneLogic.Update();CoopHud.Update();CombatTips.Update();PlayerMarkers.Present();
        });
        Performance.HudTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
#if THOIFNET_TEST
        FrontendTest.InspectLoading();
        if(network!=null) BattleOpeningTest.Tick(network);
#endif
        network?.FlushLatencySensitive();
        GameInput.EndRemoteFrame();Performance.Tick();
    }
    private static void Stage(ref bool failed,string name,Action action)
    {
        try {action();failed=false;}
        catch(Exception exception)
        {
            if(!failed) {failed=true;Log.LogError(name+" stage failed: "+exception);}
#if THOIFNET_TEST
            if(Isolated) Application.Quit(1);
#endif
        }
    }
    private void OnApplicationQuit()
    {
        Performance.Save();
        Performance.WaitForSaves();
        if(CoopSession.Active && CoopSession.Host) CoopSession.StopActors();
#if THOIFNET_TEST
        if(Isolated) Log.LogInfo("ISOLATED TEST QUIT");
#endif
    }
    private void OnDestroy() {connectionRequest++;network?.Dispose();Performance.Save();Performance.WaitForSaves();CombatTips.Release();BattleVisuals.Clear();EquipmentVisuals.Clear();Performance.Dispose();UnityEngine.SceneManagement.SceneManager.sceneLoaded-=ClientSceneLogic.Loaded;}
    private void OnGUI()
    {
        if(visible && !Paused) window=GUILayout.Window(1955830,window,DrawWindow,"THOIFNet 双人合作 · v"+Version+" · 协议 "+Protocol.Version);
        // IMGUI ignores Time.timeScale, so the overlay must be hidden explicitly while paused.
        if(CoopSession.Active && !CoopSession.Starting && !Paused && CoopSession.Hero==null) DrawHealth();
    }
    private GUIStyle? statusStyle;
    private void DrawWindow(int id)
    {
        statusStyle??=new GUIStyle(GUI.skin.label) {wordWrap=true};
        GUILayout.Label(Status,statusStyle,GUILayout.MinHeight(40));
        if(PairNotice.Length!=0) GUILayout.Label(PairNotice,statusStyle);
        GUILayout.Label(Performance.Summary);
        if(GUILayout.Button("保存性能诊断")) Performance.Save(true);
        PlayerMarkers.Options();
        if(!ready) { GUI.DragWindow(); return; }
        if(network==null && !CoopSession.Active)
        {
            if(connectionPending)
            {
                if(GUILayout.Button("取消连接请求")) {connectionRequest++;connectionPending=false;Status="已取消连接请求";}
                GUI.DragWindow();return;
            }
            // A latched leave owns the battle scene and the original save objects; creating or
            // joining a room here would run a new session on top of that. Only a restart is safe.
            if(LeaveFailed)
            {
                GUILayout.Label("上次离房未安全结束，合作状态可能仍在占用战斗场景与存档。请退出游戏后重新启动。");
                GUI.DragWindow(); return;
            }
            GUILayout.Label("主菜单内创建房间，支持 IP 直连和 Sakura Frp UDP 隧道");
            if(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy)
            { GUILayout.Label("请先返回游戏主菜单。"); GUI.DragWindow(); return; }
            GUILayout.Label("创建房间：本地监听端口"); port=GUILayout.TextField(port,5);
            if(GUILayout.Button("创建双人房间"))
            {
                if(Port(port,out var value))
                {
                    StartCoroutine(PrepareConnection(true,value,"",NetworkSession.NewPassword()));
                }
            }
            GUILayout.Space(8); GUILayout.Label("加入房间：房主 IP / 穿透节点域名（不含端口）");
            address=GUILayout.TextField(address,253);
            GUILayout.Label("连接端口（Frp 填远程端口）");remotePort=GUILayout.TextField(remotePort,5);
            GUILayout.Label("房间口令");password=GUILayout.TextField(password,32);
            if(GUILayout.Button("加入房间") && Port(remotePort,out var targetPort))
            {
                StartCoroutine(PrepareConnection(false,targetPort,address.Trim(),password));
            }
#if THOIFNET_TEST
            if(Isolated && GUILayout.Button("开发验证：本机双角色")) {CoopSession.BeginLocal();visible=false;}
#endif
        }
        if(network!=null)
        {
            if(network.Host) GUILayout.Label("房间口令："+roomPassword+"    UDP 端口："+port);
            GUILayout.Label("连接："+(network.Connected?"已连接":"等待中")+"    延迟："+network.Ping+" ms");
            if(network.Connected && !network.InBattle && !CoopSession.Active && !LeavingRoom)
            {
                if(network.Lobby.ConfigurationReceived)
                    GUILayout.Label(network.Lobby.Selecting?"房主选择关卡后进入配装":"双方确认配装后自动开战");
                else if(network.Host)
                {
                    if(network.CanBeginHero)
                        GUILayout.Label(DataMgr.UnlockHeroMode()?"勇者模式：按 F8 关闭面板，选择主菜单的「勇者模式」。":"勇者模式：需先完成房主的单人剧情解锁。",statusStyle);
                    else if(network.Pair?.Ready!=true)
                        GUILayout.Label("正在核对勇者配对档…");
                    if(network.CanOpenBossPreparation && MainMenuPanel.Instance.gameObject.activeInHierarchy &&
                       !DynamicPanel.Instance.ExistFrame && GUILayout.Button("进入 Boss 战合作"))
                        network.OpenBossPreparation();
                }
                else GUILayout.Label("等待房主选择勇者模式或 Boss 战合作。");
            }
            if(CoopSession.Active && !RoundPresentation.Blocked && !CoopSession.Finished && network.Host && GUILayout.Button(Paused?"继续战斗":"暂停战斗"))
            {
                Paused=!Paused; Time.timeScale=Paused?0:1;BattleMusic.SetPaused(Paused);
                network.SendPause(Paused);
            }
            if(GUILayout.Button("离开房间"))
            {
                LeaveRoom();
            }
        }
        GUILayout.Space(10);
        GUILayout.Label("两人独立血量 · 阵亡观战 · 全员阵亡重开");
        GUILayout.Label("F8：联机面板。键鼠和手柄沿用游戏改键。");
        GUI.DragWindow();
    }
    private bool Port(string text,out int value)
    {
        if(int.TryParse(text,out value) && value>0 && value<=65535) return true;
        Status="端口必须为 1–65535"; return false;
    }
    private void DrawHealth()
    {
        var world=network?.World;if(world==null || !world.Hud.Ready) return;
        var other=CoopSession.Host?1:0;var data=world.Hud.Players[other];
        GUI.Box(new Rect(Screen.width/2-125,Screen.height-70,250,60),"队友 P"+(other+1)+"  "+(data.Dead?"阵亡 · 观战":Mathf.CeilToInt(data.Hp)+" / "+Mathf.CeilToInt(data.MaxHp)));
        if(CoopSession.Finished && !RoundPresentation.Enabled) GUI.Box(new Rect(Screen.width/2-150,Screen.height/2-30,300,60),CoopSession.Result+"\nF8 打开联机面板");
    }

}

#if THOIFNET_TEST
[HarmonyPatch(typeof(CameraFollow),"Clear")]
internal static class IsolatedCameraShutdownTest
{
    // The original OnDestroy calls Clear, which recreates GameManager/InputMgr after Unity
    // has unloaded their assets. Let Unity destroy the camera with the scene during test exit.
    private static bool Prefix()=>!Plugin.IsolatedQuitting;
}

internal static class IsolatedSavePath
{
    internal static bool Prefix(string fileName,ref string __result)
    {
        __result=Path.GetFullPath(Path.IsPathRooted(fileName)?fileName:Path.Combine(Plugin.SaveDirectory,fileName));
        if(!__result.StartsWith(Plugin.SaveDirectory+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new IOException("Test save path escaped isolation: "+__result);
        return false;
    }
    internal static void Backup(BackupManager __instance)=>__instance.backupRootPath=Path.Combine(Plugin.SaveDirectory,"Backups");
}
#endif
[HarmonyPatch(typeof(GameManager),nameof(GameManager.UnlockedAchievement))]
internal static class CoopAchievements
{
    private static bool Prefix()
    {
#if THOIFNET_TEST
        if(Plugin.Isolated) return false;
#endif
        return !CoopSession.Active;
    }
}
[HarmonyPatch(typeof(GameManager),nameof(GameManager.SetStat))]
internal static class CoopStatistics
{
    private static bool Prefix()
    {
#if THOIFNET_TEST
        if(Plugin.Isolated) return false;
#endif
        return !CoopSession.Active;
    }
}
#if THOIFNET_TEST
internal static class IsolatedFirstRun
{
    internal static void Loaded(SaveManager __instance)
    {
        if(!Plugin.Isolated) return;
        Directory.CreateDirectory(Plugin.SaveDirectory);
        __instance.SettingData.First=false;__instance.SettingData.LanguageFirst=false;
        var gm=BaseMonoSingleTon<GameManager>.Instance;
        gm.ShowLanguagePanel=false;gm.跳过Logo=true;
    }
}
#endif
