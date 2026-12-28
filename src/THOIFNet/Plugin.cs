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
using BepInEx.Configuration;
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
    private void FixedUpdate()
    {
#if THOIFNET_TEST
        if(SuikaPatternTest.Enabled && CoopSession.Host) SuikaPatternTest.BeforeSolver();
        if(network?.Pilot is {HitPilot:true,Open:true} pilot) pilot.PositionForHit();
#endif
        if (HeroDualCombatBridge.HostSingleP1Active) HeroDualCombatSync.CheckGuestContacts();
        // Recheck after player state changes, before Unity resolves contacts.
        else if (CoopSession.Active && CoopSession.Host && ActorContexts.Actors.Count == 2)
            PlayerCollision.Refresh();
    }
#if THOIFNET_TEST
    internal static readonly bool ClientTest=Environment.GetCommandLineArgs().Contains("--thoifnet-clienttest");
    internal static readonly bool LoopbackTest=Environment.GetCommandLineArgs().Contains("--thoifnet-loopback");
    internal static readonly bool Isolated=Environment.GetCommandLineArgs().Contains("--thoifnet-isolated");
#endif
    // Steam and direct launches both load co-op. Existing --thoifnet-force shortcuts still work.
#if THOIFNET_TEST
    internal static readonly string SaveDirectory=Path.Combine(Paths.GameRootPath,"THOIFNet-TestSave","run-"+Guid.NewGuid().ToString("N"));
#endif
    internal string Status="正在初始化游戏";
    internal string PairNotice="";
#if THOIFNET_TEST
    private bool paused;
    internal bool Paused
    {
        get=>paused;
        set
        {
            if(paused!=value) network?.Pilot?.Pause(value);
            paused=value;
        }
    }
#else
    internal bool Paused;
#endif
    internal bool LeavingRoom;
    // A leave that could not be completed safely latches here. Room creation, joining and any new
    // round are refused until the game is restarted: the session may still own the battle scene and
    // the real save references, so starting again would run on top of a half-torn-down state.
    internal bool LeaveFailed {get;private set;}
    private bool restartPrompt;
    private ConfigEntry<bool> debugOverlay=null!;
    private bool debugVisible;
    private bool ready,patchesReady;
    private (MainMenuPanel Menu,int Step)? pendingLobby;
    private int connectionRequest;
    private bool connectionPending;
#if THOIFNET_TEST
    private static readonly bool PilotTest=Isolated && LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1";
    private static readonly bool FastBoot=PilotTest && Environment.GetCommandLineArgs().Contains("--thoifnet-fastboot");
    private static long bootTicks;
    internal static void BootMark(string phase)
    {
        if(bootTicks==0) return;
        long ms=(DateTime.UtcNow.Ticks-bootTicks)/TimeSpan.TicksPerMillisecond;
        Log.LogInfo($"PILOT BOOT fast={FastBoot} {phase} ms={ms}");
    }
    internal int LateCalls;
    internal bool TestRunning;
    internal static bool IsolatedQuitting {get;private set;}
    internal Action? VerifyPilotQuit;
#endif
    private ConfigEntry<string> recentRooms=null!;
    private (string Address,int Port)? joining;
    private string? roomError;
    internal bool LobbyAvailable => ready && patchesReady && !CoopSession.Active && !LeavingRoom && !LeaveFailed;
    internal bool Connecting => connectionPending || network is {Host:false,Connected:false,Pair:null} && !LeavingRoom;
    internal NetworkSession? Room => network;
    private NetworkSession? network;
    private HeroPairStartup? pairStartup;
    internal void SupersedeStartupPairNotice()=>pairStartup?.Supersede();
    private void Awake()
    {
        Instance=this; Log=Logger;
        HeroDualCombatBridge.Configure(Config);
        FireStartupFeedback.Enabled=Config.Bind("Prediction","DefaultFireStartup",true,
            "Show the guest's default-weapon startup before host confirmation.").Value;
#if THOIFNET_TEST
        const string clock="--thoifnet-boot-ticks=";
        if(PilotTest && Environment.GetCommandLineArgs().FirstOrDefault(arg=>arg.StartsWith(clock,StringComparison.Ordinal)) is string start)
        {
            bootTicks=long.Parse(start.Substring(clock.Length));
            BootMark("awake");
        }
        if(FireStartupTest.Enabled) FireStartupFeedback.Enabled=Environment.GetEnvironmentVariable("THOIFNET_FIRE_STARTUP")!="0";
        if (Isolated)
        {
            Application.quitting+=()=>IsolatedQuitting=true;
            bool demoHostAudio=Environment.GetEnvironmentVariable("THOIFNET_DEMO_PLAY")=="1" &&
                Environment.GetCommandLineArgs().Contains("--thoifnet-hosttest");
            AudioListener.volume=demoHostAudio?0.7f:0f;
            Log.LogInfo($"Isolated audio listener volume={AudioListener.volume}");
        }
        if(HeroModeFlowTest.TryStart(this)) return;
#endif
        debugOverlay=Config.Bind("Diagnostics","DebugOverlay",false,"Enable the F9 diagnostics overlay.");
        gameObject.AddComponent<NetworkInputPump>();
#if THOIFNET_TEST
        if(Isolated && Environment.GetEnvironmentVariable("THOIFNET_DEMO_PLAY")!="1")
            Application.logMessageReceived+=(condition,stack,type)=>{if(TestRunning && type==LogType.Exception) {TestRunning=false;Log.LogError("Isolated verification aborted: "+condition+"\n"+stack);Application.Quit(1);}};
#endif
        var fingerprints=NetworkSession.Fingerprints;
        var harmony=new Harmony("org.dongfang.thoifnet");
#if THOIFNET_TEST
        Wp0MeasurementTest.Start(harmony);
        // Install the test save boundary before any optional/gameplay patch can fail.
        if(Isolated)
        {
            Directory.CreateDirectory(SaveDirectory);
            harmony.Patch(AccessTools.PropertyGetter(typeof(CrossPlatformFileManager),"SaveRoot"),prefix:new HarmonyMethod(typeof(IsolatedSavePath),nameof(IsolatedSavePath.Root)));
            harmony.Patch(AccessTools.Method(typeof(CrossPlatformFileManager),nameof(CrossPlatformFileManager.GetSaveFilePath)),prefix:new HarmonyMethod(typeof(IsolatedSavePath),nameof(IsolatedSavePath.Prefix)));
            harmony.Patch(AccessTools.Method(typeof(BackupManager),"InitializeBackupPath"),prefix:new HarmonyMethod(typeof(IsolatedSavePath),nameof(IsolatedSavePath.Backup)));
            harmony.Patch(AccessTools.Method(typeof(SaveManager),nameof(SaveManager.LoadPlayerData)),postfix:new HarmonyMethod(typeof(IsolatedFirstRun),nameof(IsolatedFirstRun.Loaded)));
            if(CoopLobbyTest.Enabled || HeroCampTest.Enabled)
                harmony.Patch(AccessTools.Method(typeof(MainMenuPanel),nameof(MainMenuPanel.Step0_1)),prefix:new HarmonyMethod(typeof(IsolatedFirstRun),nameof(IsolatedFirstRun.AllowMenuInput)));
            Log.LogInfo("ISOLATION ready: "+SaveDirectory);
            Log.LogInfo("Game version: "+Application.version);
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
        if(fingerprints.GetAwaiter().GetResult().Game!="80cb9821baea5df435ad1708d90372dfc0254af451ffb7a4006d2cc6f2e1974b")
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
        var budget=TimeSpan.FromMilliseconds(16);
#if THOIFNET_TEST
        var profile=Environment.GetEnvironmentVariable("THOIFNET_CONTEXT_PROFILE")=="1";
        var sliceHeavyClasses=Environment.GetEnvironmentVariable("THOIFNET_WP5_WHOLE_PATCHES")!="1";
#else
        const bool sliceHeavyClasses=true;
#endif
        bool failed=false;
        double worstSliceMs=0;
        // The pause prefab is created before the menu. Keep the two DelayShow
        // postfixes in their original order when installing the paper check early.
        foreach(var type in typeof(Plugin).Assembly.GetTypes().OrderByDescending(t=>
            t==typeof(HeroMenuEntry) || t==typeof(CoopHostPauseDelayShow) || t==typeof(CoopPractice)))
        {
            if(type.GetCustomAttributes(typeof(HarmonyPatch),true).Length==0) continue;
            bool actorPatch=type==typeof(ActorMethodPatch);
            if(actorPatch || sliceHeavyClasses && IsHeavyStartupPatch(type))
            {
                if(actorPatch) {yield return null;sliceStart=sw.Elapsed;}
                // These classes declare only TargetMethods and ordinary Harmony hooks;
                // classes with Prepare/Cleanup/reverse patches stay on ClassProcessor.
                var prefix=Hook(type,"Prefix");
                var transpiler=Hook(type,"Transpiler");
                var finalizer=Hook(type,"Finalizer");
                var discover=(Func<System.Collections.Generic.IEnumerable<System.Reflection.MethodBase>>)
                    AccessTools.Method(type,"TargetMethods").CreateDelegate(typeof(Func<System.Collections.Generic.IEnumerable<System.Reflection.MethodBase>>));
                int count=0;
                double workMs=0,maxSliceMs=0;
                foreach(var target in discover().Distinct())
                {
                    var started=sw.Elapsed;
                    try {harmony.Patch(target,prefix:prefix,transpiler:transpiler,finalizer:finalizer);count++;}
                    catch(Exception ex) {failed=true;Log.LogError("PATCHFAIL "+target+": "+ex);}
                    workMs+=(sw.Elapsed-started).TotalMilliseconds;
                    var slice=sw.Elapsed-sliceStart;
                    maxSliceMs=Math.Max(maxSliceMs,slice.TotalMilliseconds);
                    if(slice>=budget) {yield return null;sliceStart=sw.Elapsed;}
                }
                worstSliceMs=Math.Max(worstSliceMs,maxSliceMs);
#if THOIFNET_TEST
                if(profile || actorPatch)
#else
                if(actorPatch)
#endif
                    Log.LogInfo($"PATCH PROFILE {type.Name} methods={count} ms={workMs:F3} maxSliceMs={maxSliceMs:F3}");
            }
            else try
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
            worstSliceMs=Math.Max(worstSliceMs,(sw.Elapsed-sliceStart).TotalMilliseconds);
            if(sw.Elapsed-sliceStart>=budget)
            {
                yield return null;
                sliceStart=sw.Elapsed;
            }
        }
        ActorContexts.WarmEmitterOwners();
        GameTypes.ReleaseInstantiationScan();
        patchesReady=!failed;
        if(failed) Status="联机补丁初始化失败，请检查日志并重启。";
        else
        {
            Log.LogInfo($"Patches applied in {sw.ElapsedMilliseconds}ms; maxSliceMs={worstSliceMs:F3}");
#if THOIFNET_TEST
            StartupPatchManifestTest.Export(harmony);
#endif
        }
    }

    private static bool IsHeavyStartupPatch(Type type)=>type==typeof(BattleVisualInstantiation) || type==typeof(EquipmentInstantiationPatch) ||
        type==typeof(AsyncActorContexts) || type==typeof(EncounterFlowScope) || type==typeof(HeroRouteItems) || type==typeof(CoopPauseNativeTimers);

    private static HarmonyMethod? Hook(Type type,string name)=>type.GetMethod(name,
        System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic|
        System.Reflection.BindingFlags.DeclaredOnly) is { } method?new HarmonyMethod(method):null;
    private IEnumerator Initialize()
    {
        while(UIMgr.Instance==null) yield return null;
#if THOIFNET_TEST
        BootMark("ui");
        if(Isolated && !FastBoot)
        {
            var config=BaseSingleTon<ConfigManager>.Instance;
            File.WriteAllText(Path.Combine(SaveDirectory,"config-map.json"),JsonConvert.SerializeObject(
                new {HeroAwards=config.cfgHeroModeLevelAward.AllConfigs,PracticeGroups=config.cfgPracticeGroup.AllConfigs,PracticeModes=config.cfgPracticeMode.AllConfigs,Bosses=config.cfgBoss.AllConfigs,Tasks=config.cfgTask.AllConfigs,Levels=config.cfgLevel.AllConfigs,Props=config.cfgProps.AllConfigs,SpellCards=config.cfgSpellCard.AllConfigs,Buffs=config.cfgBuff.AllConfigs,Events=config.cfgEvents.AllConfigs,Assets=DataMgr.AssetPathDic,Initial=new{BaseMonoSingleTon<GameManager>.Instance.InitData.StrengthValue,BaseMonoSingleTon<GameManager>.Instance.InitData.PropSlotCountMain,BaseMonoSingleTon<GameManager>.Instance.InitData.CurEquipPropsMain,BaseMonoSingleTon<GameManager>.Instance.InitData.CurEquipSpellCardsMain}},Formatting.Indented));
        }
#endif
        EquipmentCatalog.Initialize();
        CoopText.Initialize();
        recentRooms=Config.Bind("Lobby","RecentConnections","", "Last five successful connection addresses, stored locally.");
        ready=true;
        Status=CoopText.Get("lobby.open");
#if THOIFNET_TEST
        if(!Isolated) yield break;
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        BootMark("menu");
        Log.LogInfo("ISOLATED TEST START");
        Wp0MeasurementTest.Mark("startup.ready");
        Wp3ProjectileTest.Start();
        if(IntegrationTest.Flow) CoopModeTest.Run();
        var args=Environment.GetCommandLineArgs();
        if(CoopLobbyTest.Enabled)
        {
            StartCoroutine(CoopLobbyTest.Run(Environment.GetEnvironmentVariable("THOIFNET_LOBBY_ROLE")!));
            yield break;
        }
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
            if(Wp0MeasurementTest.Scenario=="menu") yield return Wp0ScenarioTest.OpenRoomPage();
            if(Environment.GetEnvironmentVariable("THOIFNET_VISUAL_PREFABS")=="1") yield return VisualTest.AuditPrefabs();
            if(IntegrationTest.AutomaticCapture("smoke")) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"smoke.png"));
            yield return new WaitForSecondsRealtime(2);
            Application.Quit();
        }
        if(args.Contains("--thoifnet-hosttest") || args.Contains("--thoifnet-clienttest"))
            StartCoroutine(NetworkTest(args.Contains("--thoifnet-hosttest")));
#endif
    }
#if THOIFNET_TEST
    private IEnumerator NetworkTest(bool host,bool legacy=false,bool repeat=false)
    {
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        var testWidth=Environment.GetEnvironmentVariable("THOIFNET_TEST_WIDTH");
        var benchmarkWidth=Environment.GetEnvironmentVariable("THOIFNET_BENCHMARK_WIDTH");
        int width=testWidth!=null?int.Parse(testWidth):FireStartupTest.Enabled?1280:VisualTest.Repair?1600:
            IntegrationTest.Benchmark && benchmarkWidth!=null?int.Parse(benchmarkWidth):2560;
        Screen.SetResolution(width,width*9/16,FullScreenMode.Windowed);
        if(FireStartupTest.Enabled) {QualitySettings.vSyncCount=0;Application.targetFrameRate=60;}
        if(FastBoot)
        {
            // SetResolution takes effect at the end of the frame.
            yield return null;
            var ui=UIMgr.Instance;
            yield return HeroCampTest.Wait("pilot menu ready",()=>
                Screen.width==width && Screen.height==width*9/16 && !Screen.fullScreen &&
                MainMenuPanel.Instance.gameObject.activeInHierarchy && !MainMenuPanel.Instance.ShowDuration &&
                (!ui.SceneMask.isActiveAndEnabled || ui.SceneMask.color.a<=.01f) &&
                (!ui.PanelFadeMask.isActiveAndEnabled || ui.PanelFadeMask.color.a<=.01f),10);
        }
        else yield return new WaitForSecondsRealtime(2);
        BootMark("network");
        var originalSave=BaseSingleTon<SaveManager>.Instance.CurSave1Data;
        if(Wp0MeasurementTest.Scenario=="expedition") yield return Wp0ScenarioTest.OpenRoomPage();
        if(FrontendTest.Enabled) yield return FrontendTest.Probe();
        var session=new NetworkSession(host);network=session;
        if(!legacy && PilotTest)
            session.Pilot=new MovementPilotTest(session,repeat);
        if (HeroCampTest.Enabled) { yield return HeroCampTest.Run(session); yield break; }
        if (HeroPairTest.Enabled) { yield return HeroPairTest.Run(session); yield break; }
        if (HeroLifecycleTest.Enabled) { yield return HeroLifecycleTest.Run(session); yield break; }
        var expectDisconnect=Environment.GetEnvironmentVariable("THOIFNET_EXPECT_DISCONNECT")=="1";
        var everConnected=false;
        var testListening=Path.GetFullPath(Path.Combine(Paths.GameRootPath,"..","frontend-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN")+"-listen"));
        if(host)
        {
            if(!network.Listen(17777)) throw new IOException("Test port is occupied");
            if(FrontendTest.Enabled || legacy || repeat) File.WriteAllText(testListening,"");
        }
        else
        {
            if(FrontendTest.Enabled) {while(!File.Exists(testListening)) yield return null;}
            else if(legacy || repeat) yield return HeroCampTest.Wait("loopback listener",()=>File.Exists(testListening),30);
            if(!network.Connect("127.0.0.1",int.Parse(Environment.GetEnvironmentVariable("THOIFNET_TEST_REMOTE_PORT")??"17777"))) throw new IOException("Client network could not start");
        }
        if(legacy)
        {
            yield return MovementPilotTest.CheckLegacy(session,originalSave);
            yield break;
        }
        if(session.Pilot is {} pilot)
        {
            yield return pilot.Run(originalSave);
            if(pilot.InterruptLoading) yield return NetworkTest(host,true);
            else if(pilot.LocalControl || pilot.ReconnectProxy) yield return NetworkTest(host,repeat:true);
            yield break;
        }
        if (ArenaDualTest.Enabled)
        {
            yield return ArenaDualTest.Run(session, originalSave);
            yield break;
        }
        yield return HeroExpeditionTest.EnterFromRoom(session);
        if(FrontendTest.Enabled) {yield return FrontendTest.Run(session);yield break;}
        uint firstBossEpoch=session.FirstTestBossEpoch;
        if(host)
        {
            if(ContentTest.Enabled) session.Lobby.SelectEncounter(ContentTest.Selection);
            if(VisualTest.Repair) session.Lobby.SelectEncounter(VisualTest.Selection);
            if(ContentTest.Enabled && (ContentTest.Dynamic || ContentTest.Baseline)) session.Lobby.SetLocal(ContentTest.Choice(0));
            if(EquipmentTest.Enabled) network.Lobby.SetLocal(EquipmentTest.Choice(EquipmentTest.StartRound,0));
            if(InputTest.Enabled) network.Lobby.SetLocal(InputTest.Choice(0));
            if(LaserTest.Enabled) network.Lobby.SetLocal(new LoadoutSelection(103,2,-1));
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
            if(ContentTest.Enabled && (ContentTest.Dynamic || ContentTest.Baseline)) network.Lobby.SetLocal(ContentTest.Choice(1));if(EquipmentTest.Enabled) network.Lobby.SetLocal(EquipmentTest.Choice(EquipmentTest.StartRound,1));if(InputTest.Enabled) network.Lobby.SetLocal(InputTest.Choice(0));if(LaserTest.Enabled) network.Lobby.SetLocal(new LoadoutSelection(103,2,-1));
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
        if(SuikaPatternTest.Enabled) StartCoroutine(SuikaPatternTest.Observe(session));
        if(ContentTest.Enabled) session.World.StartProjectileTrace();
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
                if(InputTest.Enabled || EquipmentTest.Enabled)
                {
                    if(CoopSession.Finished)
                    {
                        // Camp has its own epoch. Count only battles from the first Boss.
                        int nextRound=(int)(network.Epoch-firstBossEpoch)+1;
                        if(EquipmentTest.Enabled) nextRound+=EquipmentTest.StartRound;
                        if(nextRound>=(InputTest.Enabled?InputTest.Rounds:EquipmentTest.Rounds)) break;
                        if(preparedEpoch!=network.Epoch)
                        {
                            preparedEpoch=network.Epoch;
                            network.InBattle=false;
                            if(EquipmentTest.Enabled) Diagnostics.Capture("equipment-"+network.Epoch+".json");
                            network.Lobby.SetLocal(InputTest.Enabled?InputTest.Choice(nextRound):EquipmentTest.Choice(nextRound,1));
                            network.Lobby.ToggleReady();
                        }
                    }
                }
                else if(IntegrationTest.Flow)
                {
                    if(network.Epoch==firstBossEpoch && network.World.Hud.Ready && network.World.Hud.Players[1].Dead && !deathCaptured)
                    {
                        deathCaptured=true;
                        yield return new WaitForEndOfFrame();
                        Diagnostics.Capture("health-dead.json");
                        if(IntegrationTest.AutomaticCapture("health-dead")) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"health-dead.png"));
                        if(!CoopHud.HealthRoot!.GetComponentsInChildren<UnityEngine.UI.Text>().Single().text.Contains("观战")) throw new InvalidOperationException("Dead player HUD lacks spectator status");
                        Log.LogInfo("FLOWTEST PASS dead player HUD shows spectator status");
                    }
                    if(network.Epoch>firstBossEpoch && Paused && !audioPauseChecked) {yield return IntegrationTest.AudioPause();audioPauseChecked=true;}
                    if(network.Epoch>firstBossEpoch && network.World.BossStage!=lastStage && network.World.BossStage>0)
                    {
                        lastStage=network.World.BossStage;
                        captureAt=Time.realtimeSinceStartup+(lastStage==5?18:7);
                        if(IntegrationTest.AutomaticCapture("client-stage")) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"client-stage-"+lastStage+".png"));
                        Log.LogInfo("FLOWTEST client stage="+lastStage);
                    }
                    if(Time.realtimeSinceStartup>=captureAt)
                    {
                        yield return new WaitForEndOfFrame();
                        Diagnostics.Capture("client-stage-"+lastStage+".json");
                        IntegrationTest.Presentation(network);
                        if(IntegrationTest.AutomaticCapture("client-stage-attack")) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"client-stage-"+lastStage+"-attack.png"));
                        captureAt=float.PositiveInfinity;
                    }
                    if(network.Epoch==firstBossEpoch+1 && CoopSession.Finished && network.World.BossStage==5) break;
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
        if(ContentTest.Enabled) session.World.StopProjectileTrace();
        if(!host && ContentTest.Baseline) ContentTest.WriteBaseline(session);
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
            Diagnostics.Capture();
            Log.LogInfo("NETTEST snapshots="+network.World.ReceivedSnapshots+" HP="+string.Join(",",network.World.Health)+" Boss="+network.World.BossHealth+"/"+network.World.BossMaxHealth+" stage="+network.World.BossStage+"/"+network.World.BossStageCount+" hazards="+network.World.ReceivedHazards);
            if(IntegrationTest.AutomaticCapture("client")) ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"client.png"));
            yield return new WaitForSecondsRealtime(2);
            if(ResponseTest.Enabled) ResponseTest.Verify(network);
            if(FireStartupTest.Enabled) FireStartupTest.Verify(network);
            var passed=(EquipmentTest.Enabled?network.Epoch>=firstBossEpoch+EquipmentTest.Rounds-EquipmentTest.StartRound-1:ContentTest.Enabled?network.World.ReceivedSnapshots>30 && CoopSession.Finished:network.World.ReceivedSnapshots>220) && (!IntegrationTest.Flow || (network.Epoch==firstBossEpoch+1 && CoopSession.Finished && network.World.BossStage==5));
            Log.LogInfo("NETTEST client passed="+passed);
            Performance.Save();
            if(IntegrationTest.Flow && !IntegrationTest.Benchmark) yield return IntegrationTest.HealthResolutions(network);
            LeaveRoom();
            yield return HeroCampTest.Wait("Boss regression room cleanup",()=>!CoopSession.Active && !LeavingRoom);
            yield return new WaitForSecondsRealtime(1);
            if(CoopSession.Active || GameObject.Find("THOIFNet-Visuals")!=null || !ReferenceEquals(originalSave,BaseSingleTon<SaveManager>.Instance.CurSave1Data) || !BattlePanel.Instance.enabled || !BattlePanel.Instance.SpellChange.enabled) throw new InvalidOperationException("Client leave did not restore menu state");
            Log.LogInfo("NETTEST client cleanup completed; original save and native HUD restored");
            Application.Quit(passed?0:1);
        }
        else
        {
            while(CoopSession.Active) yield return null;
            if(SuikaPatternTest.Enabled)
                yield return HeroCampTest.Wait("Suika collision scene cleanup",()=>SuikaPatternTest.ReplayReleased);
            Log.LogInfo("NETTEST host cleanup completed");
            yield return new WaitForSecondsRealtime(1);
            Application.Quit();
        }
    }
    private IEnumerator LoadoutUITest()
    {
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        Screen.SetResolution(2560,1440,FullScreenMode.Windowed);
        TestRunning=true;Log.LogInfo("LOADOUTTEST START");
        network=new NetworkSession(true);
        if(!network.Listen(17779)) throw new IOException("UI test port occupied");
        CoopSession.OpenBossLobby();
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
        var expensive=EquipmentCatalog.Items.OrderByDescending(row=>row.strength).Take(5).Select(row=>row.id).ToArray();
        var spellIds=EquipmentCatalog.Spells.OrderByDescending(row=>row.strength).Take(2).Select(row=>row.id)
            .Concat(EquipmentCatalog.Badges.OrderByDescending(row=>row.strength).Take(2).Select(row=>row.id)).ToArray();
        var full=new LoadoutSelection(expensive,spellIds);
        var costs=Enumerable.Range(0,512).Select(mask=>new LoadoutSelection(
            full.Props.Select((id,i)=>(mask & (1<<i))!=0?id:-1).ToArray(),
            full.Spells.Select((id,i)=>(mask & (32<<i))!=0?id:-1).ToArray())).ToLookup(EquipmentCatalog.Cost);
        var max=EquipmentCatalog.MaxCost;
        foreach(var strength in new[]{12,13,max,max+1})
        {
            string expected=strength>max?EquipmentCatalog.StrengthOverflow:"";
            if(EquipmentCatalog.Validate(costs[strength].First())!=expected) throw new InvalidOperationException("Wrong strength limit at "+strength);
        }
        Log.LogInfo($"LOADOUTTEST overload allowed to {max}, rejected at {max+1}");
        if(EquipmentCatalog.Validate(new LoadoutSelection(118,1,1)).Length==0) throw new InvalidOperationException("Invalid loadout accepted");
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
        var follow=NativeLobbyPage.Field<FuKaDaoJuPanel>(ui,"book").FollowImage;
        foreach(var width in new[]{1280,1920,2560})
        {
            Screen.SetResolution(width,width*9/16,FullScreenMode.Windowed);
            yield return new WaitForSecondsRealtime(.4f);
            if(Screen.width!=width || Screen.height!=width*9/16) throw new InvalidOperationException("Drag test resolution mismatch");
            foreach(var point in new[]{new Vector2(width*.78f,Screen.height*.72f),new Vector2(width*.12f,Screen.height*.18f)})
            {
                mouse.position=point;
                UnityEngine.EventSystems.ExecuteEvents.Execute(slot.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.dragHandler);
                yield return new WaitForEndOfFrame();
                var center=RectTransformUtility.WorldToScreenPoint(null,follow.TransformPoint(follow.rect.center));
                if(!follow.gameObject.activeInHierarchy || Vector2.Distance(center,point)>1)
                    throw new InvalidOperationException($"Drag icon {center} is offset from pointer {point} at {Screen.width}x{Screen.height}");
            }
            Log.LogInfo($"LOADOUTTEST drag follows pointer at {Screen.width}x{Screen.height}");
            ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,$"drag-{width}.png"));
            yield return new WaitForEndOfFrame();
        }
        var drop=Pointer(destination.gameObject);
        UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(drop.pointerCurrentRaycast.gameObject,drop,UnityEngine.EventSystems.ExecuteEvents.dropHandler);
        UnityEngine.EventSystems.ExecuteEvents.Execute(slot.gameObject,drop,UnityEngine.EventSystems.ExecuteEvents.endDragHandler);
        if(network.Lobby.Choices[0].Props[1]!=118) throw new InvalidOperationException("Native drag did not move weapon");
        mouse=Pointer(destination.gameObject);mouse.button=UnityEngine.EventSystems.PointerEventData.InputButton.Right;
        UnityEngine.EventSystems.ExecuteEvents.ExecuteHierarchy(mouse.pointerCurrentRaycast.gameObject,mouse,UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        if(network.Lobby.Choices[0].Weapon!=-1) throw new InvalidOperationException("Native right click did not unload");
        InputMgr.HAction?.Invoke(1);InputMgr.SouthD?.Invoke(1);
        network.Lobby.SetLocal(costs[max].First());
        yield return new WaitForSecondsRealtime(.5f);
        var strengthRow=NativeLobbyPage.Field<Transform>(NativeLobbyPage.Field<FuKaDaoJuPanel>(ui,"book"),"m_CurrentStrengthParent");
        if(strengthRow.childCount!=12 || strengthRow.Cast<Transform>().Count(t=>t.GetComponent<Animator>().GetCurrentAnimatorStateInfo(0).IsName("过载"))!=max-12)
            throw new InvalidOperationException("Overload display does not match the maximum");
        ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"overload.png"));
        yield return new WaitForEndOfFrame();
        var over=costs[max+1].First(c=>c.Props[0]>=0);
        var previous=over.With(10,-1);
        network.Lobby.SetLocal(previous);
        yield return null;
        ui.Put(over.Props[0],10,-1);
        yield return new WaitForSecondsRealtime(.5f);
        var alert=DynamicPanel.Instance;
        if(!alert.Alert.activeInHierarchy || !previous.SameEquipment(network.Lobby.LocalChoice))
            throw new InvalidOperationException("Overflow did not keep the previous equipment and show the native alert");
        ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"overflow.png"));
        yield return new WaitForEndOfFrame();
        Pointer(alert.AlertYesBtn.gameObject);
        alert.AlertYesBtn.onClick.Invoke();
        yield return new WaitForSecondsRealtime(.5f);
        network.Lobby.SetLocal(value);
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
        if(native.MenuBtns.Any(button=>button.gameObject.activeInHierarchy)) throw new InvalidOperationException("Boss selection exposed native story tabs");
        yield return new WaitForSecondsRealtime(1);ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"encounter-challenges.png"));
        yield return new WaitForSecondsRealtime(1);
        Log.LogInfo("ENCOUNTERUI PASS original clipboard, raycast boss/phase clicks, native challenge checkbox and max practice budget");
        var budgets=EncounterCatalog.Bosses.Select(d=>new {Boss=d.Boss.id,d.Name,Normal=new {Strength=EquipmentCatalog.StrengthLimit,Props=EquipmentCatalog.PropSlots,EquipmentCatalog.MaxCost},Challenge=d.Hard!=null,Phases=d.Normal.stageIndex.Take(d.Normal.stageNames.Count).ToArray()}).ToArray();
        File.WriteAllText(Path.Combine(SaveDirectory,"lobby-result.json"),Newtonsoft.Json.JsonConvert.SerializeObject(new {Version=Version,Protocol=Protocol.Version,ModSha256=NetworkSession.ModHash,Weapons=EquipmentCatalog.Weapons.Length,Spells=EquipmentCatalog.Spells.Length,Items=EquipmentCatalog.Items.Length,Badges=EquipmentCatalog.Badges.Length,Budgets=budgets,Mouse=true,Drag=true,ControllerCallbacks=true},Newtonsoft.Json.Formatting.Indented));
        LeaveRoom();
        while(LeavingRoom) yield return null;
        if(EquipmentVisuals.HeldResources!=0) throw new InvalidOperationException("Closing preparation left preload handles");
        if(!MainMenuPanel.Instance.gameObject.activeInHierarchy) throw new InvalidOperationException("Preparation UI did not restore main menu");
        if(Environment.GetEnvironmentVariable("THOIFNET_WP4_REOPEN")=="1")
        {
            yield return null;
            if(ui || encounter) throw new InvalidOperationException("Previous room retained a preparation page");
            network=new NetworkSession(true);
            if(!network.Listen(0)) throw new IOException("Could not reopen the isolated room");
            CoopSession.OpenBossLobby();
            EquipmentUI.Show(network);
            yield return HeroCampTest.Wait("reopened room book",()=>EquipmentUI.Instance?.Built==true);
            EquipmentUI.Instance!.TestSelect(0,118);
            yield return HeroCampTest.Wait("reopened room art",()=>EquipmentUI.Instance.IconsVisible);
            yield return new WaitForSecondsRealtime(1);
            yield return new WaitForEndOfFrame();
            ScreenCapture.CaptureScreenshot(Path.Combine(SaveDirectory,"reopened-equipment.png"));
            yield return null;
            Log.LogInfo("WP4 REOPENED ROOM ART PASS");
            LeaveRoom();
            while(LeavingRoom) yield return null;
        }
        Application.Quit();
    }
#endif
    // Both peers may open the original pause menu. Only the host owns the clock, so a guest
    // request is forwarded and applied when the host echoes Message.Pause back.
    internal void OpenPause()
    {
#if THOIFNET_TEST
        if(network?.Pilot?.RejectTerminal(Message.PauseRequest,false)==true) return;
#endif
        if(RoundPresentation.Blocked) return;
        if(CoopSession.Host)
        {
#if THOIFNET_TEST
            if(network?.Pilot?.DeferRevivePause()==true) return;
#endif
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
        if(session.Editing) return;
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
#if THOIFNET_TEST
        if(network?.Pilot?.DeferRevivePause(true)==true) return;
#endif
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
        // A closing panel is still active. Its pending DelayHide would undo a
        // newly confirmed pause and leave the guest frozen with no host menu.
        if(PausePanel.m_Instance && PausePanel.m_Instance.HideDuration)
        {
            network?.SendPause(false,rejected:true);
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
    internal void ApplyPauseState(bool pause)
    {
        Paused=pause;Time.timeScale=pause?0:1;BattleMusic.SetPaused(pause);
    }
    // Only the close side is shared; opening always goes through the native Show path above so its
    // own guards still decide whether a menu can appear.
    internal void HidePausePanelIfOpen()
    {
        HeroNativeAbandon.Cancel();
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
    internal void RejectPendingPause()
    {
        if(!RemotePausePending) return;
        CancelRemotePauseOpening();
        network?.SendPause(Paused,rejected:true);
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
        HeroNativeAbandon.Cancel();
        if(SuppressPauseBroadcast || network is {Editing:true}) return;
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
    internal void RoomError(string message)
    {
        Status=message;
#if THOIFNET_TEST
        if(Isolated && LoopbackTest && network?.Pilot!=null)
        {
            Log.LogInfo("Loopback room status: "+message);
            return;
        }
#endif
        roomError=message;
    }

    private void ShowRoomError()
    {
        if(roomError==null || LeavingRoom || !ready || !CoopLobbyPage.IsOpen &&
            MainMenuPanel.Instance?.gameObject.activeInHierarchy!=true) return;
        var panel=DynamicPanel.Instance;
        if(CoopLobbyPage.NativeModalOpen || panel.BtnClickCD>0) return;
        panel.ShowTipFrame(roomError,()=>{},stayTime:4,showMask:true);
        roomError=null;
    }

    internal void RequireRestart()
    {
        LeaveFailed=true;
        restartPrompt=true;
        Status=CoopText.Get("lobby.restart");
    }

    internal void ConfirmLeaveRoom(Action? dismissed=null)
    {
        var room=network;
        if(room==null || LeavingRoom || LeaveFailed || CoopLobbyPage.NativeModalOpen || DynamicPanel.Instance.BtnClickCD>0)
        {
            dismissed?.Invoke();
            return;
        }
        HeroConfirmation.Show("lobby.leaveConfirm",accepted=>{
            dismissed?.Invoke();
            if(accepted && network==room) LeaveRoom();
        });
    }

    internal (string Address,int Port)[] RecentConnections => recentRooms.Value.Split(';')
        .Select(entry=>entry.Split('|'))
        .Where(parts=>parts.Length==2 && ValidAddress(parts[0]) && ValidPort(parts[1],out _))
        .Select(parts=>(parts[0],int.Parse(parts[1],System.Globalization.CultureInfo.InvariantCulture)))
        .Take(5).ToArray();

    internal void RememberConnection()
    {
        if(joining is not { } target) return;
        joining=null;
        var entries=RecentConnections.Where(entry=>entry.Port!=target.Port ||
            !entry.Address.Equals(target.Address,StringComparison.OrdinalIgnoreCase)).Prepend(target).Take(5);
        try {recentRooms.Value=string.Join(";",entries.Select(entry=>entry.Address+"|"+entry.Port));}
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.LogError(ex);
            RoomError(CoopText.Get("network.recentSave",ex.Message));
        }
    }

    private static bool ValidAddress(string value) => value.Length is > 0 and <= 253 &&
        value.All(c=>c is >= '!' and <= '~') && (IPAddress.TryParse(value,out _) || Uri.CheckHostName(value)==UriHostNameType.Dns);

    private static bool ValidPort(string text,out int value) =>
        int.TryParse(text,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out value) &&
        value is >= 1 and <= 65535;

    internal void ConnectRoom(bool host,string portText,string addressText="")
    {
        if(!LobbyAvailable || network!=null || Connecting) return;
        if(!ValidPort(portText,out var targetPort)) {RoomError(CoopText.Get("lobby.invalidPort"));return;}
        var targetName=addressText.Trim();
        if(!host && !ValidAddress(targetName)) {RoomError(CoopText.Get("lobby.invalidAddress"));return;}
        StartCoroutine(PrepareConnection(host,targetPort,targetName));
    }

    internal void CancelRoomConnection()
    {
        if(!Connecting) return;
        connectionRequest++;
        connectionPending=false;
        joining=null;
        Status=CoopText.Get("network.cancelled");
        if(network is {Host:false,Connected:false}) LeaveRoom(false);
    }

    private IEnumerator PrepareConnection(bool host,int targetPort,string targetName)
    {
        var request=++connectionRequest;
        connectionPending=true;
        Status=CoopText.Get(host?"network.preparingHost":"network.preparingGuest");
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
            if(!CoopLobbyPage.IsOpen && MainMenuPanel.Instance?.gameObject.activeInHierarchy!=true)
            {RoomError(CoopText.Get("network.menu"));yield break;}
            network=new NetworkSession(host,result.Identity);
            if(host?network.Listen(targetPort):network.Connect(result.Target!))
            {
                if(!host) joining=(targetName,targetPort);
                Status=CoopText.Get(host?"network.listening":"network.connecting");
            }
            else
            {
                network.Dispose();network=null;
                RoomError(CoopText.Get(host?"network.listenFailed":"network.startFailed"));
            }
        }
        catch(Exception ex) when(ex is SocketException || ex is ArgumentException || ex is IOException ||
            ex is UnauthorizedAccessException || ex is InvalidDataException)
        {
            Log.LogError("Room preparation failed: "+ex);
            if(request==connectionRequest)
            {
                network?.Dispose();network=null;
                RoomError(CoopText.Get(host?"network.createFailed":"network.joinFailed",ex.Message));
            }
        }
        finally {if(request==connectionRequest) connectionPending=false;}
    }

    internal void LeaveRoom(bool notify=true)
    {
        if(LeavingRoom || LeaveFailed || network==null) return;
        StartCoroutine(ExitRoom(notify));
    }
    private IEnumerator ExitRoom(bool notify)
    {
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Leave.Total");
#endif
        LeavingRoom=true;var previous=network!;var battle=CoopSession.Active;
#if THOIFNET_TEST
        previous.Pilot?.Stop();
#endif
        // Leaving abandons any open still in flight, so a late native confirmation cannot resurrect a
        // pause in the room that is being torn down.
        ClosePause();
        foreach(var frame in TransitionCoroutine.Run(ExitRoomBody(previous,battle,notify),exception=>{
            Log.LogError("ExitRoom failed: "+exception);
            RequireRestart();
            previous.StopTransport();
        })) yield return frame;
        // A failed leave may still own the battle scene and the real save references. Latch it so no
        // later room creation, join or round start runs on top of that half-torn-down state.
        if(battle && CoopSession.Active && !LeaveFailed) RequireRestart();
        if(!CoopSession.BossReturnFailed) ApplyPauseState(false);
        LeavingRoom=false;
        if(notify && !LeaveFailed) Status=CoopText.Get("network.left");
    }
    private IEnumerator ExitRoomBody(NetworkSession previous,bool battle,bool notify)
    {
#if THOIFNET_TEST
        if(battle && CoopSession.Starting && previous.Pilot is {} pilot)
            yield return pilot.DrainInitialization();
#endif
        previous.ResetBattleBook();
        bool inLobbyPage=!battle && CoopLobbyPage.IsOpen && previous.LobbyRoomIdle;
        joining=null;
        if (!battle && !inLobbyPage) MainMenuPanel.Instance.gameObject.SetActive(false);
        EquipmentUI.Hide();EncounterUI.Hide();RoundPresentation.Reset();
        yield return null;
        // Let the return boundary decide whether the scene and its save bindings are safe.
        // A failed return disconnects the transport and retains the temporary scene state.
        while(CoopSession.Hero is {RestoringCamp:true} && !CoopSession.BossReturnFailed) yield return null;
        if(CoopSession.BossReturnFailed) yield break;
        bool acknowledge=CoopSession.Hero is HeroRun hero && previous.Host &&
            previous.QueueHeroExit(hero,notify || previous.Connected ? "leave" : "disconnect") && notify;
        foreach(var frame in previous.WaitForPairWrites()) yield return frame;
        if(acknowledge)
        {
#if THOIFNET_TEST
            using var wp0=new Wp0MeasurementTest.Segment("Leave.PeerAcknowledgement");
#endif
            foreach(var frame in previous.SyncHeroExit()) yield return frame;
        }
        if(notify) {previous.Send(Message.Leave);previous.FlushLatencySensitive();}
        bool deferDispose = CoopSession.Hero is {Suspended:true} || battle && CoopSession.Movement;
        if(!deferDispose) {previous.DisposeAfterPairWrites();network=null;}
        if(inLobbyPage)
        {
            if(notify) CoopLobbyPage.Hide(true);
            yield break;
        }
        if(battle)
        {
#if THOIFNET_TEST
            using var wp0=new Wp0MeasurementTest.Segment("Leave.RestoreScene");
#endif
            // Advance Leave by hand so its exceptions surface from this body's MoveNext, where the
            // ExitRoom wrapper already logs and latches them. `yield return CoopSession.Leave()`
            // handed the nested enumerator to Unity's driver instead, so a throw there escaped.
            var leave=CoopSession.Leave();
            try {while(leave.MoveNext()) yield return leave.Current;}
            finally
            {
                (leave as IDisposable)?.Dispose();
                if(deferDispose) {previous.DisposeAfterPairWrites();network=null;}
            }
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
    internal void PollNetwork()
    {
        if(!LeaveFailed) network?.Update();
    }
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
    internal void OpenHeroLobby(MainMenuPanel menu)
    {
        if(LeaveFailed) {RequireRestart();return;}
        if(CoopSession.Active || LeavingRoom || CoopLobbyPage.NativeModalOpen) return;
        AudioMgr.PlaySound(menu.ClickClip);
        if(ready) CoopLobbyPage.Show(menu);
        else pendingLobby=(menu,menu.m_Step);
    }

    private void Update()
    {
        // The native button can be clicked before the last batch of Harmony patches finishes.
        if(pendingLobby is { } click)
        {
            var menu=click.Menu;
            if(!menu || !menu.isActiveAndEnabled || menu.m_Step!=click.Step ||
                CoopLobbyPage.NativeModalOpen || UIMgr.NeedReturn(menu.gameObject))
                pendingLobby=null;
            else if(LobbyAvailable)
            {
                pendingLobby=null;
                CoopLobbyPage.Show(menu);
            }
        }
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
        if(LeaveFailed)
        {
            if(restartPrompt && !LeavingRoom && !CoopLobbyPage.NativeModalOpen && DynamicPanel.Instance.BtnClickCD<=0)
            {
                restartPrompt=false;
                HeroConfirmation.Show("lobby.restart",_=>{});
            }
            return;
        }
        ShowRoomError();
        if(debugOverlay.Value && Input.GetKeyDown(KeyCode.F9)) debugVisible=!debugVisible;
#if THOIFNET_TEST
        DeveloperOverlayTest.Toggle();
#endif
        if(CoopSession.Movement) return;
        Stage(ref updateFailed,"Update",()=>{CoopSession.Update();RoundPresentation.Update();});
    }
    private void LateUpdate()
    {
        if(!ready || LeaveFailed) return;
#if THOIFNET_TEST
        LateCalls++;
        if(network?.Pilot is {} pilot)
        {
            pilot.Present();
            if(pilot.DemoPlay && pilot.Open) BattleMusic.UpdateDemo();
            if((pilot.BossPilot || pilot.ClownpiecePattern) && pilot.Open)
            {
                network.World.Update();
                if(!network.Host) network.World.PresentCamera();
            }
            return;
        }
#endif
        var start=System.Diagnostics.Stopwatch.GetTimestamp();
        Stage(ref worldFailed,"World",static ()=>{Instance.network?.World.Update();BattleMusic.Update();});
        Performance.SyncTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
        start=System.Diagnostics.Stopwatch.GetTimestamp();
        Stage(ref backgroundFailed,"Background",SceneEnvironment.Present);
        Performance.BackgroundTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
        start=System.Diagnostics.Stopwatch.GetTimestamp();
        Stage(ref hudFailed,"Hud",static ()=>{
            var network=Instance.network;
            if(network is {Host:false})
            {
                network.World.PresentCamera();
                CoopSession.HeroInFlow?.Camp.PresentGuestBagText();
            }
            if(CoopSession.HeroInFlow is HeroRun hero)
            {
                hero.Trade.PresentInteractionCamera();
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
        GameInput.EndRemoteFrame();Performance.Tick(debugOverlay.Value && debugVisible);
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
#if THOIFNET_TEST
        network?.Pilot?.Stop();
#endif
        if(CoopSession.Active && (CoopSession.Host || CoopSession.Movement)) CoopSession.StopActors();
        if(CoopSession.Active && CoopSession.Movement) CoopSession.RestorePlayerBindings(BaseSingleTon<SaveManager>.Instance);
        // Actor teardown must not re-enter a player scope after the HUD has unloaded.
        // Capturing SpellChange would ask BattlePanel.Instance to load the HUD again.
        if(CoopSession.Active || CoopSession.BossReturnFailed) ActorContexts.Reset();
#if THOIFNET_TEST
        if(VerifyPilotQuit!=null)
        {
            VerifyPilotQuit();
            Log.LogInfo("NETTEST client passed=True");
            Log.LogInfo("NETTEST client cleanup completed");
        }
        if(Isolated) Log.LogInfo("ISOLATED TEST QUIT");
#endif
    }
    private void OnDestroy() {connectionRequest++;network?.Dispose();CoopLobbyPage.ReleaseCached();Performance.Save();Performance.WaitForSaves();CombatTips.Release();BattleVisuals.Clear();EquipmentVisuals.Clear();Performance.Dispose();UnityEngine.SceneManagement.SceneManager.sceneLoaded-=ClientSceneLogic.Loaded;}
    private void OnGUI()
    {
        if(debugOverlay.Value && debugVisible)
        {
            GUILayout.BeginArea(new Rect(20,20,540,112),GUI.skin.box);
            GUILayout.Label(CoopText.Get("debug.title",Version,Protocol.Version));
            GUILayout.Label(Status);
            GUILayout.Label(Performance.Summary);
            GUILayout.EndArea();
        }
#if THOIFNET_TEST
        DeveloperOverlayTest.Draw();
        network?.Pilot?.DrawDemoOverlay();
#endif
        // IMGUI ignores Time.timeScale, so the overlay must be hidden explicitly while paused.
        if(CoopSession.Active && !CoopSession.Starting && !Paused && CoopSession.InBossFlow) DrawHealth();
    }
    private (int Other,bool Dead,int Hp,int Max,bool English)? teammateVitals;
    private (string Result,bool English)? endResult;
    private string teammateLabel="",endResultLabel="";

    private void DrawHealth()
    {
#if THOIFNET_TEST
        if(CoopSession.Movement) return;
#endif
        if(RoundPresentation.Phase==RoundDisplay.Defeat) return;
        var world=network?.World;if(world==null || !world.Hud.Ready) return;
        var other=CoopSession.Host?1:0;var data=world.Hud.Players[other];
        var vitals=(other,data.Dead,Mathf.CeilToInt(data.Hp),Mathf.CeilToInt(data.MaxHp),CoopText.English);
        if(teammateVitals!=vitals)
        {
            teammateVitals=vitals;
            teammateLabel=CoopText.Get("boss.teammate",other+1,data.Dead?CoopText.Get("boss.spectating"):vitals.Item3+" / "+vitals.Item4);
        }
        GUI.Box(new Rect(Screen.width/2-125,Screen.height-70,250,60),teammateLabel);
        if(CoopSession.Finished)
        {
            var result=(CoopSession.Result,CoopText.English);
            if(endResult!=result) {endResult=result;endResultLabel=result.Result+"\n"+CoopText.Get("boss.return");}
            GUI.Box(new Rect(Screen.width/2-150,Screen.height-142,300,55),endResultLabel);
        }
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
    // 1.0.96 takes an exclusive lock on SaveRoot before resolving individual files.
    internal static bool Root(ref string __result)
    {
        __result=Plugin.SaveDirectory;
        return false;
    }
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
    // Keep background input from starting a new game before the isolated scenario takes control.
    internal static bool AllowMenuInput()=>Plugin.Instance.TestRunning;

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
