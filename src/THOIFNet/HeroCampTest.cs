using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal static class HeroCampTest
{
    internal static bool Enabled => Environment.GetCommandLineArgs().Contains("--thoifnet-hero-camp");
    internal static GameInput Input;
    internal static int StaleReceived;
    internal static int SceneAdvances;
    [HarmonyLib.HarmonyPatch(typeof(DataMgr),nameof(DataMgr.RealNextLevel))]
    private static class CountWorldAdvances
    {
        private static void Prefix() { if (Enabled && CoopSession.Hero!=null) SceneAdvances++; }
    }
    // Interrupt this one real departure after the host's disk commit but before the
    // peer receives its record. Reconnection below uses the ordinary pair protocol.
    private static bool holdDeparture;
    [HarmonyLib.HarmonyPatch(typeof(HeroPairSession),"SendFrom")]
    private static class HoldDepartureRecord
    {
        private static bool Prefix() => !holdDeparture;
    }
    private static string marker=Path.Combine(Path.GetTempPath(),"thoif-camp-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN"));
    internal static void Mark(string id) => File.WriteAllText(marker+id,"");
    internal static bool Seen(string id) => File.Exists(marker+id);
    internal static IEnumerator Wait(string step,Func<bool> condition,float timeout=100)
    {
        Plugin.Log.LogInfo($"HERO CAMP wait {step} t={Time.realtimeSinceStartup:F2}");
        bool experience=Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Experience";
        float limit=Time.realtimeSinceStartup+(step=="actors"?Mathf.Max(timeout,240):timeout), nextHiddenReport=0;
        bool pictureAudit=Environment.GetEnvironmentVariable("THOIFNET_FIXED_FRAMES")=="1";
        TC? lastTutorial=null;
        float readUntil=0, nextDialogue=0;
        while (!condition())
        {
            if (CoopSession.Host && (step=="actors" || step=="select" || step.Contains("playable")))
            {
                if (!experience && step.Contains("playable") && CoopSession.Hero is HeroRun hidden && hidden.Level==5202 &&
                    hidden.Camp.Phase==CampPhase.Loading && !CoopSession.Starting && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready)
                {
                    var first=ActorContexts.Actors[0];
                    using(first.Enter())
                    {
                        var body=Player.Rigidbody2D;
                        bool walking=Player.CurrentState.State==State.Normal && (!Boss.Instance || !Boss.Instance.InCombat) && body.position.x< -8;
                        GameInput.Apply(new GameInput {Right=walking?1:0,MouseAim=true});
                        if(Time.realtimeSinceStartup>=nextHiddenReport)
                        {
                            nextHiddenReport=Time.realtimeSinceStartup+5;
                            Plugin.Log.LogInfo($"S6 hidden approach x={body.position.x} state={Player.CurrentState.State} boss={Boss.Instance}");
                        }
                        if(walking)
                        {
                            body.MovePosition(Vector2.MoveTowards(body.position,new Vector2(-8,body.position.y),8*Time.deltaTime));
                        }
                    }
                }
                var dialogue=DialogueMgr.Instance;
                if(step=="retry playable" && CoopSession.Hero?.Level==5202)
                {
                    var panel=DialoguePanel.Instance;
                    if(panel.InTheOptionsDisplay) panel.SelectIndex(panel.CurSelectIndex);
                    if(Time.realtimeSinceStartup>=nextHiddenReport)
                    {
                        nextHiddenReport=Time.realtimeSinceStartup+5;
                        Plugin.Log.LogInfo($"S6 hidden retry phase={CoopSession.Hero.Camp.Phase} clock={Time.timeScale} count={CoopSession.Hero.Shared.重开次数} actors={ActorContexts.Actors.Count} dialogue={panel.gameObject.activeInHierarchy}/{dialogue.InitFinish}/{panel.InTheOptionsDisplay} alert={DynamicPanel.Instance.ExistFrame}/{DynamicPanel.Instance.Alert.activeInHierarchy}");
                    }
                }
                if (dialogue && dialogue.isActiveAndEnabled && dialogue.InitFinish && Time.realtimeSinceStartup>=nextDialogue)
                {
                    if(pictureAudit && !HeroPostBattleTest.Enabled) nextDialogue=Time.realtimeSinceStartup+1.5f;
                    if(step=="actors" && DialoguePanel.Instance.InTheOptionsDisplay)
                        DialoguePanel.Instance.SelectIndex(DialoguePanel.Instance.CurSelectIndex);
                    else dialogue.Next();
                }
                if(step=="actors" && Time.realtimeSinceStartup>=nextHiddenReport)
                {
                    nextHiddenReport=Time.realtimeSinceStartup+8;
                    Plugin.Log.LogInfo($"camp entry wait frame={Time.frameCount} remote={NetworkSession.Instance?.RemoteReady} actors={ActorContexts.Actors.Count} loading={LoadingPanel.Instance.gameObject.activeInHierarchy} dialogue={dialogue?.isActiveAndEnabled}/{dialogue?.InitFinish}/{DialoguePanel.Instance.InTheOptionsDisplay} alert={DynamicPanel.Instance.ExistFrame}");
                }
                if (DynamicPanel.Instance.ExistTeaching) DynamicPanel.Instance.CloseTeaching();
            }
            if(step=="retry playable" && CoopSession.Hero?.Level==5202 && DynamicPanel.Instance.Alert.activeInHierarchy &&
                DynamicPanel.Instance.Alert.transform.localScale.x>.95f && DynamicPanel.Instance.A!=null)
            {
                yield return HeroTwoBattlesTest.Views(NetworkSession.Instance!,"hotel");
                DynamicPanel.Instance.AlertYesBtn.onClick.Invoke();
            }
            if ((experience || HeroRouteTest.ReleaseAudit) && DynamicPanel.Instance.ExistTeaching && DynamicPanel.Instance.TeachingCloseDelay<=0)
                DynamicPanel.Instance.CloseTeaching();
            if ((CoopSession.Host || step=="native final confirmation available" ||
                Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP") is "Route" or "Experience") && DynamicPanel.Instance.ExistTC)
                foreach(var popup in UnityEngine.Object.FindObjectsByType<TC>(FindObjectsSortMode.None))
                {
                    if(!popup.enabled) continue;
                    if(pictureAudit && popup!=lastTutorial) {lastTutorial=popup;readUntil=Time.realtimeSinceStartup+2;}
                    if(Time.realtimeSinceStartup<readUntil) continue;
                    if (popup.CloseBtn==null || popup.CloseBtn.gameObject.activeInHierarchy) popup.CloseInternal(1);
                    else popup.PageDownOrUpInternal(1);
                }
            if (Time.realtimeSinceStartup>=limit)
            {
                var run=CoopSession.Hero;
                throw new TimeoutException($"Hero camp {step} phase={run?.Camp.Phase} ready={run?.Camp.Waiting} scene={run?.Level} state={Player.CurrentState?.State} loading={CoopSession.Starting} clock={Time.timeScale} boss={Boss.Instance} TC={DynamicPanel.Instance.ExistTC} t={Time.realtimeSinceStartup:F2}");
            }
            yield return null;
        }
    }
    // Allow clips to load without waiting indefinitely on an empty source after retry.
    internal static bool RouteHitReady(float nextHit)
    {
        if(Time.realtimeSinceStartup<nextHit) return false;
        if(!AudioMgr.m_EnemyAttackAudios.Any(source=>source && !source.clip)) return true;
        if(Time.realtimeSinceStartup-nextHit<1) return false;
        Plugin.Log.LogInfo("S7 waiting for clip exceeded one second during controlled hit");
        return true;
    }

    internal static IEnumerator SubmitRouteReward(NetworkSession room,HeroRun run,int index)
    {
        var panel=AwardPanel1.Instance;
        var modal=DynamicPanel.Instance;
        var pair=room.Pair!;
        int owner=pair.Store.Index(pair.Local);
        var offer=pair.Store.Current!.Open!.Rewards![owner];
        int choice=index<0 ? -1 : offer.Items[index];
        Plugin.Log.LogInfo($"S7 reward before choice={choice} step={offer.Step} epoch={room.Epoch} active={panel.gameObject.activeInHierarchy} busy={panel.CantOprate}/{panel.HideDuration} modal={modal.ExistFrame}/{modal.ExistTeaching}/{modal.ExistTC}");
        yield return HeroPlaytestTest.CloseTutorials("reward teaching dismissed");
        yield return Wait("reward buttons usable",()=>panel==AwardPanel1.m_Instance && PersonalBonusChoice.ArtReady(panel) &&
            !panel.CantOprate && !panel.HideDuration && !modal.ExistFrame && !modal.ExistTeaching && !modal.ExistTC,15);
        if(index<0) panel.Sell(); else panel.Take(index);
        Plugin.Log.LogInfo($"S7 reward clicked choice={choice} epoch={room.Epoch} active={panel.gameObject.activeInHierarchy} revision={pair.Store.Lines.Count}");
        yield return Wait("personal reward recorded",()=>run.Camp.Phase!=CampPhase.Rewards ||
            pair.Store.Current!.Open?.Rewards?[owner].Choice==choice,15);
        yield return HeroPostBattleTest.DrainChoices(room,run,sellExtras:true);
    }

    [HarmonyPatch(typeof(HeroBattleRewards),nameof(HeroBattleRewards.Choose))]
    private static class RewardRecord
    {
        private static void Postfix(int actor,int step,int choice)
        {
            if(!Enabled || !CoopSession.Host || NetworkSession.Instance?.Pair is not { } pair) return;
            var offer=pair.Store.Current?.Open?.Rewards?[pair.Owner(actor)];
            Plugin.Log.LogInfo($"S7 reward decision P{actor} step={step} requested={choice} recorded={offer?.Choice} next={offer?.Step} epoch={NetworkSession.Instance.Epoch}");
        }
    }

    internal static void Check(bool ok,string label)
    {
        if (!ok) throw new InvalidOperationException("Hero camp "+label);
        Plugin.Log.LogInfo("HERO CAMP checked "+label);
    }
    internal static IEnumerator ConfirmFinal()
    {
        yield return Wait("native final confirmation available",()=>!DynamicPanel.Instance.ExistTC &&
            !EquipPanel.Instance.gameObject.activeInHierarchy && !JieSuan_Final.Instance.CantOprate);
        JieSuan_Final.Instance.Close(1);
    }

    private static IEnumerator CheckOverlap(NetworkSession room)
    {
        if(room.Host)
            yield return Wait("actors",()=>room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready);
        yield return Wait("overlap models",()=>PlayerMarkers.TestRenderer(1) is {enabled:true} && PlayerMarkers.TestRenderer(2) is {enabled:true});
        var first=PlayerMarkers.TestRenderer(1)!;
        var second=PlayerMarkers.TestRenderer(2)!;
        if(room.Host)
            yield return Wait("player bodies ignore one another at rest",()=>PlayerCollision.PassingThrough);
        foreach(var (index,offset) in new[]{(0,-2f),(1,-.2f),(2,0f),(3,.2f),(4,2f)})
        {
            var cue="overlap-"+index;
            if(room.Host)
            {
                var a=ActorContexts.Actors[0];
                var b=ActorContexts.Actors[1];
                HeroPlaytestTest.At(b,a.Player.transform.position+Vector3.right*offset);
                Mark(cue);
            }
            else yield return Wait(cue,()=>Seen(cue),index==0?100:8);
            yield return Wait("paired model positions "+cue,()=>Mathf.Abs(second.transform.position.x-first.transform.position.x-offset)<.12f &&
                second.sortingOrder>first.sortingOrder,8);
            yield return new WaitForEndOfFrame();
            Shot(cue);
            if(room.Host) yield return Wait("guest captured "+cue,()=>Seen(cue+"-guest"),8);
            else Mark(cue+"-guest");
        }
        if(room.Host)
            yield return Wait("player bodies remain independent after overlap",()=>PlayerCollision.PassingThrough);
        Plugin.Log.LogInfo("HERO CAMP PASS character overlap presentation");
    }

    private static void Shot(string name)
    {
        if(IntegrationTest.AutomaticCapture(name)) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,name+".png"));
    }
    private static IEnumerator Interrupt(NetworkSession room,string boundary)
    {
        var pair=room.Pair!;
        string reason=boundary=="Before" ? "abandon" : "failure";
        var open=pair.Store.Current!.Open!;
        string localReason=boundary=="AfterStale" && !room.Host ? "abandon" : reason;
        Check(CoopSession.Hero!.Level==-1 && pair.Store.Current.Pending!.Reason==localReason,"interruption "+boundary+" still in camp");
        if (!room.Host) Plugin.Instance.LeaveRoom();
        yield return Wait("disconnect cleanup",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
        if (room.Host)
        {
            var final=pair.Store.Current!.Final!;
            Check(final.Reason==reason && final.Basis.Scores.All(s=>s.History.Length==(boundary=="Before"?0:1)) &&
                pair.Store.Applied("end/"+open.Run),"authoritative "+reason+" once");
        }
        else Check(pair.Store.Current!.Pending?.Reason==localReason && pair.Store.Current.Open?.Run==open.Run,"offline peer pending "+localReason);
        if (boundary=="AfterStale")
        {
            yield return Reconcile(room,open.Run,reason);
        }
        Plugin.Log.LogInfo("HERO CAMP PASS disconnect "+boundary+" "+reason);
        Application.Quit();
    }
    internal static IEnumerator Reconcile(NetworkSession room,string run,string reason)
    {
        holdDeparture=false;
        var pair=room.Pair!;
        string authorityHead=marker+"authority-head";
        if (room.Host) File.WriteAllText(authorityHead,pair.Store.Head);
        using var reconnect=new NetworkSession(!room.Host);
        // The old relay may still have delayed packets from before LeaveRoom.
        var relayPort = Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_PHASE6_OBS") == "1" &&
            (Environment.GetEnvironmentVariable("THOIFNET_PHASE6_SCENARIO") is "6g-effects" or "6g-cut")
            ? Environment.GetEnvironmentVariable("THOIFNET_TEST_RECONNECT_RELAY_PORT") : null;
        int listenPort = relayPort == null ? 0 : int.Parse(Environment.GetEnvironmentVariable("THOIFNET_TEST_RECONNECT_HOST_PORT")!);
        if (reconnect.Host)
        {
            Check(reconnect.Listen(listenPort,System.Net.IPAddress.Loopback),"reconcile listen");
            File.WriteAllText(marker+"reconnect-port",reconnect.LocalPort.ToString());
        }
        else
        {
            yield return Wait("reconnect port",()=>Seen("reconnect-port"));
            int targetPort = int.Parse(relayPort ?? File.ReadAllText(marker+"reconnect-port"));
            Check(reconnect.Connect("127.0.0.1",targetPort),"reconcile connect");
        }
        if (relayPort != null)
            Plugin.Log.LogInfo($"HERO CAMP reconnect relay host={reconnect.Host} listen={listenPort} relay={relayPort}");
        yield return Wait("reconcile stale basis",()=>{reconnect.Update(); return reconnect.Pair?.Ready==true && File.Exists(authorityHead);});
        var restored=reconnect.Pair!.Store;
        Check(restored.Head==File.ReadAllText(authorityHead) && restored.Current!.Final!.Reason==reason &&
            restored.Current.Open==null && restored.Applied("end/"+run),"swapped host adopted same terminal without second payout");
        string own=reconnect.Host?"new-host":"old-host";
        Mark(own);
        yield return Wait("both reconciled",()=>{reconnect.Update(); return Seen(reconnect.Host?"old-host":"new-host");});
    }
    // Both processes share the same wall clock. Keep the evidence outside the save
    // so frames from either side of a scene load can be paired after the run.
    private static IEnumerator CaptureFixedFlow(NetworkSession room)
    {
        var folder=System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.consoleLogPath),"frames");
        System.IO.Directory.CreateDirectory(folder);
        var frameEnd=new WaitForEndOfFrame();
        var interval=new WaitForSecondsRealtime(.4f);
        TC? observed=null;
        while(room.Connected)
        {
            yield return frameEnd;
            if(CoopSession.Hero is HeroRun run)
            {
                var stamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var ui=UIMgr.Instance;
                var dialogue=ui.GetComponentsInChildren<DialoguePanel>().FirstOrDefault();
                var tc=ui.GetComponentInChildren<TC>();
                if(tc && tc!=observed)
                {
                    var prefab=AccessTools.FieldRefAccess<TC,GameObject>("m_Prefab")(tc);
                    Plugin.Log.LogInfo($"HERO TUTORIAL {tc.name} picture={tc.Target.transId} prefabs={string.Join("/",tc.Prefabs)} " +
                        $"instance={prefab?.name} dialogue={dialogue?.transform.parent.name}/{dialogue?.transform.GetSiblingIndex()} " +
                        $"tutorialParent={tc.transform.parent.name}/{tc.transform.parent.GetSiblingIndex()}");
                    observed=tc;
                }
                var video=tc?tc.GetComponentInChildren<UnityEngine.Video.VideoPlayer>():null;
                if(video && video!.frame>=0)
                    System.IO.File.AppendAllText(System.IO.Path.Combine(folder,"../tutorial-frames.tsv"),
                        $"{stamp}\t{room.Epoch}\t{tc!.name}\t{video.frame}\t{video.frameCount}\t{video.frameRate}\t{video.timeReference}\n");
                var visible=dialogue ? string.Join("|",dialogue!.GetComponentsInChildren<TMPro.TMP_Text>()
                    .Where(t=>t.enabled && !t.canvasRenderer.cull && t.color.a>.01f && t.canvasRenderer.GetInheritedAlpha()>.01f && !string.IsNullOrEmpty(t.text)).Select(t=>t.text.Replace("\n"," "))) : "";
                static string Mask(UnityEngine.UI.Image mask)=>mask.isActiveAndEnabled ? mask.color.a.ToString("F2",System.Globalization.CultureInfo.InvariantCulture) : "-";
                string title=ui.transform.Find(room.Host?"完美决着(Clone)":"完美决着")?"完美决着":
                    ui.transform.Find(room.Host?"决着(Clone)":"决着")?"决着":"";
                System.IO.File.AppendAllText(System.IO.Path.Combine(folder,"../fixed-frames.tsv"),
                    $"{stamp}\t{room.Epoch}\t{run.Camp.Phase}\t{BattlePanel.Instance.gameObject.activeInHierarchy}\t{Mask(ui.SceneMask)}\t{Mask(ui.PanelFadeMask)}\t{Mask(ui.DefeatMask)}\t{tc?.name}\t{visible}\t{Time.timeScale:F2}\t{run.FixedView.ParticleRate:F2}\t{title}\n");
                var frame=ScreenCapture.CaptureScreenshotAsTexture();
                try
                {
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder,$"{stamp}-{room.Epoch}-{run.Camp.Phase}.jpg"),frame.EncodeToJPG(74));
                }
                finally { UnityEngine.Object.Destroy(frame); }
            }
            yield return interval;
        }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        Plugin.Instance.TestRunning=true;
        if (Plugin.Isolated && Plugin.LoopbackTest && Environment.GetEnvironmentVariable("THOIFNET_PARITY")=="camp")
        {
            HeroLoadingObservationTest.Start();
            yield return CoopLobbyTest.Open(MainMenuPanel.Instance);
        }
        if (HeroCampPresentationTest.Enabled) yield return HeroCampPresentationTest.Open(room.Host);
        var sm=BaseSingleTon<SaveManager>.Instance;
        var original=sm.SettingData; var tip=original.HeroModeJuTouTip;
        var panel=DynamicPanel.Instance;
        var relayPort=Environment.GetEnvironmentVariable("THOIFNET_TEST_REMOTE_PORT");
        var pairStarted=System.Diagnostics.Stopwatch.GetTimestamp();
        if (room.Host) { Check(room.Listen(relayPort==null?0:17777,System.Net.IPAddress.Loopback),"listen"); File.WriteAllText(marker+"port",room.LocalPort.ToString()); Mark("listen"); }
        else { yield return Wait("listen",()=>Seen("listen")); Check(room.Connect("127.0.0.1",int.Parse(relayPort??File.ReadAllText(marker+"port"))),"connect"); }
        yield return Wait("pair",()=>room.Pair?.Ready==true);
        if (HeroCampPresentationTest.Enabled)
        {
            yield return HeroCampPresentationTest.RunCamp(room);
            yield break;
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_DEMO_PLAY") == "1")
        {
            if (room.Host)
            {
                yield return Wait("hero demo entry", () => room.CanBeginHero);
                room.BeginHero();
            }
            Plugin.Instance.TestRunning = false;
            Plugin.Log.LogInfo("HERO DEMO manual control");
            yield break;
        }
        if(Environment.GetEnvironmentVariable("THOIFNET_TEST_BOSS_HP") is string hp)
        {
            int expected=int.Parse(hp);
            if(room.Host) room.ChangeBossHp(expected-room.BossHp);
            yield return Wait("room HP before entry",()=>room.BossHp==expected);
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_PHASE6_OBS") == "1")
        {
            yield return HeroPhase6ObsTest.Run(room);
            yield break;
        }
        if(HeroExpeditionTest.Enabled)
        {
            yield return HeroExpeditionTest.Run(room);
            yield break;
        }
        if(Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Compass")
        {
            yield return HeroCompassTest.Run(room);
            yield break;
        }
        if(HeroPairTest.HistoryEnabled)
        {
            yield return HeroPairTest.RunHistory(room,pairStarted);
            yield break;
        }
        if(Environment.GetEnvironmentVariable("THOIFNET_FIXED_FRAMES")=="1")
            Plugin.Instance.StartCoroutine(CaptureFixedFlow(room));
        if(HeroPlaytestTest.Enabled)
        {
            yield return HeroPlaytestTest.Run(room);
            yield break;
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Experience")
        {
            yield return HeroExperienceTest.Run(room);
            yield break;
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Route")
        {
            yield return HeroRouteTest.Run(room);
            yield break;
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")?.StartsWith("End",StringComparison.Ordinal)==true)
        {
            yield return HeroEndgameTest.Run(room);
            yield break;
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP") is "Trade" or "TradeResume" or "TradeCut" or "TradeNpc")
        {
            yield return HeroTradeTest.Run(room);
            yield break;
        }
        if (Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP") is "TwoBattles" or "RewardCut" or "CampCut")
        {
            yield return HeroTwoBattlesTest.Run(room);
            yield break;
        }
        if(room.Host)
        {
            original.更新提示教学=true;
            original.UnlockHeroMode=true;
        }
        yield return Wait("ready available",()=>room.CanToggleLobbyReady && panel.BtnClickCD<=0);
        room.ToggleLobbyReady();
        if (room.Host)
        {
            Check(panel.ExistFrame && File.Exists(room.Pair!.EntryTip) && original.HeroModeJuTouTip==tip,"N01 prompt consumed before cancel");
            panel.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("cancelled",()=>!panel.ExistFrame && panel.BtnClickCD<=0);
            Check(!CoopSession.Active && room.Pair!.Store.Current==null,"N01 cancel");
            room.ToggleLobbyReady();
        }
        else
        {
            yield return Wait("first prompt",()=>panel.ExistFrame && File.Exists(room.Pair!.EntryTip));
            Check(original.HeroModeJuTouTip==tip,"N01 own first prompt");
            panel.ComfrimYesBtn.onClick.Invoke();
        }
        yield return Wait("camp",()=>CoopSession.Hero?.CampEntered==true && !CoopSession.Starting && !LoadingPanel.Instance.gameObject.activeInHierarchy);
        var run=CoopSession.Hero!; var camp=run.Camp;
        if (Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Stability")
        {
            yield return HeroCampStabilityTest.Run(room,run);
            yield break;
        }
        if(LaserTest.Expedition && !LaserTest.Benchmark) yield return CheckOverlap(room);
        // The first camp uses the shop loadout. Tab closes the native panel
        // and submits both sets of slots before movement is unlocked.
        bool BagReady()=>run.Trade.LocalPage==TradePage.OuterBag && !run.Trade.Awaiting &&
            FuKaDaoJuPanel.m_Instance is {ShowDuration:false,RewardFinish:true} bag &&
            bag.gameObject.activeInHierarchy && !bag.Mask.activeSelf;
        bool BagClosed()=>camp.Bags==0 && !run.Trade.Awaiting && run.Trade.LocalPage==TradePage.None &&
            !FuKaDaoJuPanel.Instance.gameObject.activeInHierarchy;
        if (room.Host)
        {
            yield return Wait("actors",()=>room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready);
            var lift=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
            foreach(var a in ActorContexts.Actors) a.Player.transform.position=lift.transform.position+Vector3.right*(a.Id==1?0:.4f);
            Plugin.Log.LogInfo($"HERO CAMP lift={lift.transform.position} range={lift.InteractableRangeRadius} scale={Time.timeScale}");
            lift.OnInteract();
            Check(camp.Waiting==1 && !camp.Blocks(2),"F01 host waits guest free");
            var p=ActorContexts.Actors[1].Player; float x=p.transform.position.x;
            yield return Wait("guest walks",()=>Mathf.Abs(p.transform.position.x-x)>.2f);
            Mark("moved"); yield return Wait("guest bag",()=>camp.Bags==2);
            Check(camp.Waiting==1 && Time.timeScale>0,"F01 guest bag and clock");
            Shot("camp-host"); Mark("bag-seen");
            yield return Wait("guest closed",()=>camp.Bags==0);
            var wall=CameraFollow.Instance.m_TempAirWall.transform.Find("右侧空气墙").GetComponent<Collider2D>();
            float edge=wall.bounds.min.x;
            Mark("walk-to-wall");
            yield return Wait("guest reaches native camp wall",()=>p.transform.position.x>edge-1.5f);
            var collider=p.GetComponent<BoxCollider2D>();
            for (int tick=0;tick<12;tick++) yield return new WaitForFixedUpdate();
            Check(collider.bounds.max.x<=edge+.12f && camp.Waiting==1,"F01 held movement stops at native wall");
            Plugin.Log.LogInfo($"HERO CAMP wall={edge:F2} P2right={collider.bounds.max.x:F2} P2pivot={p.transform.position.x:F2} P1camera={Camera.main.transform.position.x:F2}");
            Mark("wall"); yield return Wait("guest camera",()=>Seen("camera"));
            camp.Local(CampAction.Cancel);
            ActorContexts.Actors[1].Player.transform.position=lift.transform.position;
            Mark("guest-first"); yield return Wait("guest first",()=>camp.Waiting==2);
            Check(!camp.Blocks(1) && !LevelSelected.Instance.gameObject.activeInHierarchy,"F02 guest waits host free");
            var p1=ActorContexts.Actors[0]; var startX=p1.Player.transform.position.x;
            using(p1.Enter()) GameInput.Apply(new GameInput{Right=1,MouseAim=true});
            yield return Wait("host walks while guest waits",()=>Mathf.Abs(p1.Player.transform.position.x-startX)>.2f);
            using(p1.Enter()) GameInput.Apply(default);
            run.Trade.ToggleBag();
            yield return Wait("host loadout open",BagReady);
            Check(camp.Bags==1 && camp.Waiting==2 && Time.timeScale>0,"F02 host bag and clock");
            run.Trade.ToggleBag();
            yield return Wait("host loadout closed",BagClosed);
            bool checkHeat=Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Before";
            if(checkHeat)
            {
                run.Shared.MaxLevel=1;
                run.Shared.难度选择教学=true;
            }
            ActorContexts.Actors[0].Player.transform.position=lift.transform.position;
            camp.Local(CampAction.Wait);
            yield return Wait("both select native difficulty",()=>camp.Selecting && LevelSelected.Instance.gameObject.activeInHierarchy);
            Check(camp.Waiting==3 && camp.Blocks(1) && camp.Blocks(2),"both select native difficulty");
            yield return Wait("guest observed selection",()=>Seen("selection"));
            if(checkHeat)
            {
                var level=LevelSelected.Instance;
                yield return Wait("select difficulty editable",()=>!level.CantOprate && !panel.ExistTC && !panel.ExistTeaching);
                level.R();
                var toggle=level.ItemParent.GetComponentsInChildren<UnityEngine.UI.Toggle>().First();
                toggle.isOn=true;
                yield return Wait("selected heat reaches host view",()=>camp.Selection[1]==1 && run.Shared.CurHots.Count>0);
                yield return HeroTwoBattlesTest.Views(room,"changed-floor");
            }
            var prior=camp.Cycle;
            yield return Wait("selection fade",()=>!LevelSelected.Instance.HideDuration && !DynamicPanel.Instance.ExistTC);
            LevelSelected.Instance.Hide();
            Check(camp.Cycle>prior && camp.Waiting==0 && camp.Phase==CampPhase.Free,"F03 cancel selection");
            // A controlled return-camp fixture opens the real native RoomSelected page twice.
            // It supplies the pre-existing target and event options, as the previous camp would.
            yield return Wait("native difficulty closed",()=>!LevelSelected.Instance.gameObject.activeInHierarchy);
            var d=run.Shared;
            var task=d.CurTaskID; var eventId=d.CurData3_0; var eventDisplay=d.特殊事件开关;
            var originalLeft=d.HeroModeEventTypes1; var originalRight=d.HeroModeEventTypes2;
            var extraLeft=d.HeroModeEventTypes1_1; var extraRight=d.HeroModeEventTypes2_1;
            d.Out.Add((1,false,false)); d.CurTaskID=10001; d.特殊事件开关=1;
            var left=d.HeroModeEventTypes1=new(){HoreModeSettings.HeroModeEventType.餐车};
            var right=d.HeroModeEventTypes2=new(){HoreModeSettings.HeroModeEventType.银行};
            d.HeroModeEventTypes1_1=new(); d.HeroModeEventTypes2_1=new(); d.CurData3_0=10;
            for (int open=0;open<2;open++)
            {
                camp.Act(1,CampAction.Wait); camp.Act(2,CampAction.Wait);
                var page=RoomSelected.Instance;
                yield return Wait("existing native options",()=>
                {
                    if (!page.右侧有内容.activeInHierarchy || page.HideDuration || DynamicPanel.Instance.ExistTC) return false;
                    var label=page.右侧内容父物体.GetChild(1).GetComponent<UnityEngine.UI.Text>().text.Trim(' ','　','—','－');
                    return label.Length>0 && camp.Selection[0]==2 && camp.Selection[11]==page.右侧内容父物体.GetChild(1).GetComponent<TransText>().transId;
                });
                Check(ReferenceEquals(left,d.HeroModeEventTypes1) && ReferenceEquals(right,d.HeroModeEventTypes2) && d.CurTaskID==10001,"F03 retained native candidates "+open);
                RoomSelected.Instance.Hide();
                yield return Wait("native room page closed",()=>!RoomSelected.Instance.gameObject.activeInHierarchy);
            }
            d.Out.Clear(); d.CurTaskID=task; d.CurData3_0=eventId; d.特殊事件开关=eventDisplay;
            d.HeroModeEventTypes1=originalLeft; d.HeroModeEventTypes2=originalRight;
            d.HeroModeEventTypes1_1=extraLeft; d.HeroModeEventTypes2_1=extraRight;
            Mark("first-camp-again");
            yield return Wait("stale requests delivered",()=>StaleReceived==2);
            Check(camp.Waiting==0 && camp.Phase==CampPhase.Free && SceneAdvances==0,"F03 stale visit and cycle ignored");
            Mark("stale-rejected");
            yield return Wait("guest ready again",()=>camp.Waiting==2);
            camp.Local(CampAction.Wait);
            yield return Wait("native selection",()=>LevelSelected.Instance.gameObject.activeInHierarchy && !LevelSelected.Instance.HideDuration);
            if (panel.ExistTeaching) panel.CloseTeaching();
            string stop=Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP");
            if (stop=="Before") {Mark("cut"); yield return Interrupt(room,stop); yield break;}
            holdDeparture=stop=="AfterStale";
            run.Personal(2).CurSp1[0]=20;
            if(LaserTest.Expedition)
                foreach(var actor in ActorContexts.Actors)
                {
                    actor.Data.CurProp1=new(){103,-1,-1,-1};
                    if(!actor.Data.Knapsack.Contains(103)) actor.Data.Knapsack.Add(103);
                }
            LevelSelected.Instance.Depart();
            if (panel.ExistFrame && camp.Selecting) panel.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("committed",()=>room.Pair!.Store.Current?.Open?.Phase=="battle");
            if (holdDeparture) Mark("committed-offline");
            Check(room.Pair!.Store.Current!.Open!.Level==run.Shared.CurDataIndex && room.Pair.Store.Current.Pending!.Reason=="failure","D06 durable departure");
        }
        else
        {
            yield return Wait("P1 waiting",()=>camp.Waiting==1);
            Input=new GameInput{Right=1,MouseAim=true};
            yield return Wait("walk accepted",()=>Seen("moved")); Input=default;
            run.Trade.ToggleBag();
            yield return Wait("guest loadout open",()=>camp.Bags==2 && BagReady());
            yield return Wait("visible NPC replica",()=>room.World.VisibleCampNpc);
            Shot("camp-client"); yield return Wait("bag seen",()=>Seen("bag-seen"));
            run.Trade.ToggleBag();
            yield return Wait("guest loadout closed",BagClosed);
            yield return Wait("walk to wall",()=>Seen("walk-to-wall"));
            float firstCamera=Camera.main.transform.position.x;
            Input=new GameInput{Right=1,MouseAim=true};
            yield return Wait("wall reached",()=>Seen("wall"));
            Plugin.Log.LogInfo($"HERO CAMP wall arrival P2={room.World.CampViewer.x:F2} view={Camera.main.WorldToViewportPoint(room.World.CampViewer)} camera={Camera.main.transform.position.x:F2} initial={firstCamera:F2} size={Camera.main.orthographicSize:F2} aspect={Camera.main.aspect:F2}");
            yield return Wait("own camera follows away from waiting host",()=>Camera.main.transform.position.x>firstCamera+2 &&
                Camera.main.WorldToViewportPoint(room.World.CampViewer).x is >0 and <1);
            Input=default;
            Plugin.Log.LogInfo($"HERO CAMP P2camera={Camera.main.transform.position.x:F2} initial={firstCamera:F2} nativeWall={CameraFollow.Instance.m_TempAirWall.transform.Find("右侧空气墙").position.x:F2}");
            Mark("camera");
            yield return Wait("guest first cue",()=>Seen("guest-first")); camp.Local(CampAction.Wait);
            yield return Wait("selection",()=>camp.Selecting); Mark("selection");
            Check(!LevelSelected.Instance.gameObject.activeInHierarchy && camp.GuestSelection is LevelSelected && camp.GuestSelection.gameObject.activeInHierarchy,"guest sees host selection");
            if(Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Before")
            {
                yield return Wait("changed spectator difficulty",()=>camp.Selection.Length>8 && camp.Selection[1]==1 &&
                    ((LevelSelected)camp.GuestSelection!).ItemParent.GetComponentsInChildren<UnityEngine.UI.Toggle>().Any(t=>t.isOn));
                var level=(LevelSelected)camp.GuestSelection!;
                Check(level.ItemParent.Cast<Transform>().Count(row=>row.gameObject.activeSelf)==(camp.Selection.Length-8)/2 &&
                    level.CoinCount.text==camp.Selection[6].ToString() && level.ItemCount.text==camp.Selection[7]+"x",
                    "guest heat rows and reward labels match the host without native ShowInterval");
                yield return HeroTwoBattlesTest.Views(room,"changed-floor");
            }
            uint old=camp.Cycle; yield return Wait("new cycle",()=>camp.Cycle!=old);
            yield return Wait("spectator selection fade finished",()=>!camp.GuestSelection);
            Check(!camp.GuestSelection,"cancel closed spectator panel");
            yield return Wait("first camp again",()=>Seen("first-camp-again"));
            room.Send(Message.CampAction,w=>{w.Put(room.Epoch);w.Put(camp.Visit-1);w.Put(camp.Cycle);w.Put((byte)CampAction.Wait);});
            room.Send(Message.CampAction,w=>{w.Put(room.Epoch);w.Put(camp.Visit);w.Put(old);w.Put((byte)CampAction.Wait);});
            yield return Wait("stale confirmed",()=>Seen("stale-rejected"));
            camp.Local(CampAction.Wait); camp.Local(CampAction.Wait);
        }
        string boundary=Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP");
        if (boundary=="Before" || boundary=="After" || boundary=="AfterStale")
        {
            if (boundary=="Before") yield return Wait("before departure",()=>Seen("cut"));
            else if (boundary=="AfterStale") yield return Wait("unreplicated departure",()=>Seen("committed-offline"));
            else yield return Wait("after departure",()=>room.Pair!.Store.Current?.Open?.Phase=="battle");
            yield return Interrupt(room,boundary); yield break;
        }
        yield return Wait("first battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0);
        Check(camp.IntroSeen && !camp.Blocks(1) && !camp.Blocks(2),"native opening finished and both inputs open");
        var basis=room.Pair!.Store.Current!.Open!;
        Check(basis.Phase=="battle" && run.Level>=0 && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name==run.Row.sceneId,"same native first battle");
        Check(room.World.Hud.Players[0].Q!=room.World.Hud.Players[1].Q,"independent first grants and HUD");
        int bosses=UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsSortMode.None).Length;
        Check(SceneAdvances==(room.Host?1:0) && bosses==(room.Host?1:0),"world advances and logic Boss count "+SceneAdvances+"/"+bosses);
        if (room.Host)
            foreach (var actor in ActorContexts.Actors)
            {
                var d=actor.Data;
                Plugin.Log.LogInfo($"HERO CAMP P{actor.Id} snapshot/live Q={d.QUniID1}/{d.CurEquipSpellCards[0].UniqueID} E={d.EUniID1}/{d.CurEquipSpellCards[1].UniqueID} charges={d.QTimes1},{d.ETimes1}/{d.CurEquipSpellCards[0].Times},{d.CurEquipSpellCards[1].Times}");
                Check(actor.Initialized && (actor.Id==1 || actor.Ready) && d.QUniID1==d.CurEquipSpellCards[0].UniqueID &&
                    d.EUniID1==d.CurEquipSpellCards[1].UniqueID && d.QTimes1==d.CurEquipSpellCards[0].Times &&
                    d.ETimes1==d.CurEquipSpellCards[1].Times,"post-AAA personal snapshot P"+actor.Id);
            }
        Shot(room.Host?"battle-host":"battle-client");
        Plugin.Log.LogInfo($"HERO CAMP battle task={run.Shared.CurTaskID} scene={run.Level} attempt={basis.Attempt} Q={room.World.Hud.Players[0].Q}/{room.World.Hud.Players[1].Q} boss={room.World.Hud.BossMax} ping={room.Ping} snapshots={room.World.ReceivedSnapshots}");
        yield return new WaitForEndOfFrame();
        if(VisualTest.HeroRepair)
        {
            if(!LaserTest.Benchmark) Plugin.Instance.StartCoroutine(VisualTest.Audit(room));
            if(room.Host)
            {
                yield return Wait("guest visual start",()=>Seen("visual-start"));
                if(LaserTest.Expedition)
                {
                    QualitySettings.vSyncCount=0;
                    Application.targetFrameRate=60;
                    yield return LaserTest.Exercise(room);
                }
                else yield return VisualTest.Flights(room);
                if(LaserTest.Benchmark)
                    room.Send(Message.TestCue,w=>w.Put((byte)2));
                else yield return VisualTest.BossVisuals(room);
                yield return Wait("guest visual complete",()=>Seen("visual-complete"));
            }
            else
            {
                if(LaserTest.Expedition)
                {
                    QualitySettings.vSyncCount=0;
                    Application.targetFrameRate=60;
                }
                Mark("visual-start");
                yield return Wait("guest visual complete",()=>VisualTest.Complete,240);
                yield return new WaitForEndOfFrame();
                Mark("visual-complete");
            }
        }
        if (room.Host) { yield return Wait("client battle",()=>Seen("battle")); room.EndHero(); }
        else Mark("battle");
        yield return Wait("returned",()=>CoopSession.Hero==null && MainMenuPanel.Instance.gameObject.activeInHierarchy);
        Check(ReferenceEquals(original,sm.SettingData) && original.HeroModeJuTouTip==tip,"N01 normal return and formal settings");
        Check(room.Pair.Store.Current!.Open==null && room.Pair.Store.Current.Final!.Reason=="failure","D06 terminal");
        Mark(room.Host?"host-done":"guest-done"); yield return Wait("both done",()=>Seen(room.Host?"guest-done":"host-done"));
        Plugin.Log.LogInfo("HERO CAMP PASS"); Application.Quit();
    }
}
