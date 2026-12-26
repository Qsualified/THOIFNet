#if THOIFNET_TEST
using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using Spine.Unity;
using UnityEngine;
using UnityEngine.LowLevel;
using Object=UnityEngine.Object;

namespace THOIFNet;

// One isolated independent practice. No hero run, shared damage or world snapshots.
internal sealed partial class MovementPilotTest
{
    private enum Control : byte { Ready, Place, Grounded, Open, Started, Done, WaveStart, Trace, WaveEnd, StageStart, StageEnd, StageClosed, HitObserved, MenuRequest, MenuOffer, MenuReply, MenuHeld, MenuCommit, MenuRefused, MenuReady, PauseTarget, PauseReached, Down, Revive, Restored, Resume, Cutoff, SurvivorReady, IceShot, IceHit, IceEnd, Broken, TraceStopped, SelectionRestored, TrialShape, SummonPose, FlightRequest, FlightResult, SummonMotion, LooseShot, NaturalPose, NaturalAttack, WindPose, SkillClear, SkillWorld, LaserBeam, LaserCredit, LaserSync, DropSpawn, DropState, DropClaim, DropDecision, DropSync, TerrainState, TerrainEvent, TerrainSync, StageFlow, StageSync, AttractionState, AttractionSync, DirectBullet, DirectSync }
    private readonly NetworkSession room;
    private readonly PoseBuffer poses=new(PoseHistory.CriticalCapacity);
    internal readonly bool Manual=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_MANUAL")=="1";
    internal readonly bool InterruptLoading=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_CASE")=="lifecycle";
    private readonly bool extended=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_CASE")=="actions";
    private bool aborted,checkingActions,boundaryArmed;
    private readonly bool recovery=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_CASE")=="recovery";
    internal readonly bool ClownpieceBaseline=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_BASELINE")=="1" && Plugin.Isolated && Plugin.LoopbackTest;
    internal readonly bool ClownpiecePattern=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PATTERN")=="1" && Plugin.Isolated && Plugin.LoopbackTest;
    internal readonly bool ClownpieceDerived=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PATTERN")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_DERIVED")=="1" && Plugin.Isolated && Plugin.LoopbackTest;
    internal readonly bool ClownpieceNormal0=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_NORMAL0")=="1" && Plugin.Isolated && Plugin.LoopbackTest;
    private bool ClownpieceMode=>ClownpieceBaseline || ClownpiecePattern;
    private static readonly EncounterSelection suikaEncounter=new(4,false,2);
    private static readonly EncounterSelection clownpieceChallenge3=new(1,true,2);
    private static readonly EncounterSelection clownpieceNormal0=new(1,false,0);
    private EncounterSelection ClownpieceEncounter=>ClownpieceNormal0?clownpieceNormal0:clownpieceChallenge3;
    private EncounterSelection TargetEncounter=>DirectDlcTrial?suikaEncounter:AttractionTrial?new EncounterSelection(4,false,3):StageTrial?(stageSwitchToFull?fullSuika:suikaEncounter):
        TerrainTrial?new EncounterSelection(5,false,3):DropTrial || LaserTrial || SkillTrial?suikaEncounter:WindTrial?new EncounterSelection(6,false,5):
        NaturalTrial?new EncounterSelection(2,false,2):
        BladeTrial?new EncounterSelection(3,false,0):ClownpieceMode?ClownpieceEncounter:suikaEncounter;
    private bool PatternCapture=>ClownpiecePattern && !DirectDlcTrial && !AttractionTrial && !StageTrial && !TerrainTrial && !DropTrial && !LaserTrial && !SkillTrial && !ShapeTrial && !ContactTrial && !SummonTrial && !BladeTrial && !NaturalTrial && !WindTrial;
    private static readonly LoadoutSelection empty=new(new[]{-1,-1,-1,-1,-1},new[]{-1,-1,-1,-1});
    private static readonly Action<Player,Vector3> place=AccessTools.MethodDelegate<Action<Player,Vector3>>(
        AccessTools.Method(typeof(Player),"SetDirectWorldPosition"));
    private static readonly Action<Player,float> clearGround=AccessTools.MethodDelegate<Action<Player,float>>(
        AccessTools.Method(typeof(Player),"ClearTraversalGround"));
    private static readonly Func<Player,Collider2D> support=AccessTools.MethodDelegate<Func<Player,Collider2D>>(
        AccessTools.PropertyGetter(typeof(Player),"GroundSupport"));
    private CoopActor actor=null!;
    private SkeletonAnimation mirror=null!;
    private SkeletonAnimationIndex clips=null!;
    private PlayerLoopSystem? savedLoop;
    private Vector4 walls;
    private Vector2 origin, cameraPoint;
    private float size,health,openAt,opened,firstStep,peerOpened,peerStep,lastArrival,peak,travel;
    private int steps,sent,received,presented,takeoffs;
    private int lastJump,actionStep,remoteActionStep,lateStateBoundaries;
    private State state;
    private FrameHistogram jumpResponse=null!,sprintResponse=null!,flightResponse=null!;
    private double jumpPressed,sprintPressed;
    private int jumpRequests,sprintRequests;
    private int zeroFrames,invincibleRises;
    private float pauseInvincible,lastInvincible;
    internal int StartedSteps;
    internal bool CancelledPendingPause;
    private static readonly Func<bool> jumpBlocked=AccessTools.MethodDelegate<Func<bool>>(
        AccessTools.PropertyGetter(typeof(PlayerJump),"GameplayInputBlocked"));
    private int sprintStarts,flightStarts;
    private float minEnergy,maxSprintCooldown;
    private bool airborne;
    private int pauses,pausedSteps,framesWithBoth,overlapFrames,previousStep,maxStepBatch;
    private float pauseEnergy,pauseUntil,firstJumpY;
    private bool tapSent;
    private double jumpVisibleFrom;
    private FrameHistogram visibleJump=null!;
    private Renderer localRenderer=null!,remoteRenderer=null!;
    private int visibleJumps,visibleFrame;
    private int maxVisibleFrames;
    private readonly int[] jumpSteps=new int[3];
    // Flight follows the third tap. Only the first two jumps have isolated height windows.
    private readonly float[] shortAndHeldPeak=new float[2];
    private bool prepared,placed,grounded,done,peerDone,peerReturned;
    private byte[]? peerWalls;
    private static readonly Action<Action<float>,double> dispatchJump=
        AccessTools.MethodDelegate<Action<Action<float>,double>>(AccessTools.Method(typeof(InputMgr),"DispatchJump"));
    private Vector2 Spawn(int id)=>origin+Vector2.left*((id-1)*1.5f);
    private float Now=>room.Host?Time.realtimeSinceStartup:room.Timing.HostNow(Time.realtimeSinceStartup);
    private readonly bool compare=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_CASE")=="compare";
    internal readonly bool LocalControl;
    internal readonly bool ReconnectProxy;
    private readonly System.Collections.Generic.List<object> transitions=new();
    private readonly System.Collections.Generic.HashSet<int> visibleSteps=new();
    private int displayedStep;
    private GameObject flight=null!;
    private ProjectileEffects flightEffects;
    private Renderer[] flightRenderers=Array.Empty<Renderer>();
    private readonly System.Collections.Generic.HashSet<int> receivedFlight=new();
    private readonly System.Collections.Generic.HashSet<int> visibleFlight=new();

    private Coroutine? checkActionsCoroutine;
    private DG.Tweening.Tween? boundaryTween;
    private bool displaySettingsSaved,focusDisabledByActions;
    private int savedScreenWidth,savedScreenHeight,savedTargetFrameRate,savedVSyncCount;
    private FullScreenMode savedFullScreenMode;
    internal MovementPilotTest(NetworkSession session,bool repeat)
    {
        room=session;
        LocalControl=compare && !repeat;
        ReconnectProxy=ClownpiecePatternTest.ProxyRetry && !repeat;
        if(ClownpieceBaseline && ClownpiecePattern)
            throw new InvalidOperationException("Clownpiece baseline and pattern modes cannot be combined");
        if(ClownpieceMode && (!string.IsNullOrEmpty(WaveMode) || Environment.GetEnvironmentVariable("THOIFNET_SUIKA_PATTERN")=="1"))
            throw new InvalidOperationException("Clownpiece modes cannot be combined with Suika pilot modes");
    }

    internal bool CanRestart=>Open || DemoPlay && room.Host || !Manual && room.Host && (room.Epoch==1 || StageTrial && room.Epoch==2 || (OutputTerminal || GuestDeadline) && room.Epoch<(ItemTrial || TraceTrial?3:4)) && done && peerDone;
    internal bool Open=>prepared && opened>0 && !done && !Plugin.Instance.LeavingRoom;

    // Reuse the existing player-method filter. Never suppress release/device-loss callbacks.
    internal bool AllowLocalMethod(object target,string method)
    {
        if(Rescue && actor is {Dead:true} && (method is "Update" or "LateUpdate" or "FixedUpdate" or
            "ResolveActionBatch" or "JumpD" or "SprintD") && ActorContexts.Resolve(target)==actor) return false;
        if(target is PlayerNormal)
        {
            if(method is "ReleaseSkillQ" or "ReleaseSkillE") return SkillTrial || (DropTrial || LaserTrial) && method=="ReleaseSkillQ";
            if(method=="ResolveActionBatch")
            {
                if(compare && Open && !ReferenceEquals(target,actor.Player.PlayerNormal))
                    throw new InvalidOperationException("Previous input batch subscription survived re-entry");
                return Open && Time.timeScale>0;
            }
            if(method=="SprintD")
            {
                if(!Open || Time.timeScale==0) return false;
                sprintRequests++;
                sprintPressed=Time.realtimeSinceStartupAsDouble;
            }
        }
        if(target is PlayerJump && method=="JumpD")
        {
            if(!Open || Time.timeScale==0) return false;
            jumpRequests++;
            if(!Manual && !DemoPlay && jumpBlocked())
                Plugin.Log.LogWarning($"PILOT blocked jump P{actor.Id} step={steps} focus={InputMgr.m_Focus} background={InputMgr.AcceptsBackgroundInput} pause={actor.Player.PauseOpen} modal={CoopLobbyPage.NativeModalOpen} any={DynamicPanel.Instance.Any!=null} scale={Time.timeScale}");
            jumpPressed=Time.realtimeSinceStartupAsDouble;
        }
        if(target is Player)
        {
            if(method is "Skip" or "TestFun") return false;
            if(method=="Update")
            {
                if(Time.timeScale==0) return false;
                // Practice hotkeys write HP/level directly inside Player.Update.
                if(Input.anyKeyDown && (Input.GetKeyDown(KeyCode.Minus) || Input.GetKeyDown(KeyCode.Equals) ||
                    Enumerable.Range(1,9).Any(i=>Input.GetKeyDown(KeyCode.Alpha0+i)))) return false;
            }
        }
        return true;
    }

    private PlayerSprint? pausedSprint;
    internal void Pause(bool pause)
    {
        if(!Open) return;
        if(pause)
        {
            // A sprint tween can open pause inside FixedUpdate. That step already
            // belongs to the simulation and must still reach the post-physics sampler.
            pausedSteps=StartedSteps;
            if(steps!=pausedSteps) Plugin.Log.LogInfo($"PILOT pause inside fixed step {pausedSteps}");
            pauseEnergy=actor.Player.Energy;
            pauseInvincible=actor.Player.InvincibleTime;
            pauses++;
        }
        else if(steps!=pausedSteps || actor.Player.Energy!=pauseEnergy || actor.Player.InvincibleTime!=pauseInvincible)
            throw new InvalidOperationException($"Pause changed steps {pausedSteps}/{steps}, energy {pauseEnergy}/{actor.Player.Energy}, invincibility {pauseInvincible}/{actor.Player.InvincibleTime}");
        if(MenuPilot && room.Connected) stage!.RecordMenuPause(pause);
        if(RepeatRescue || (ReviveTiming || OutputLife) && room.Epoch==2) stage!.RecordRevivePause(pause);
        poses.Clear();
        if(pause)
        {
            jumpPressed=sprintPressed=0;
            actor.Player.PlayerNormal.CancelPendingResourceFeedback();
            if(Player.CurrentState is PlayerSprint sprint)
            {
                // Native FinishShortSprint defers the frame task while portal passage is paused.
                pausedSprint=sprint;
                sprint.PauseForSecretDoor();
            }
        }
        else if(pausedSprint!=null)
        {
            if(Player.CurrentState!=pausedSprint) throw new InvalidOperationException("Sprint changed while paused");
            pausedSprint.ResumeFromSecretDoor();
            pausedSprint=null;
        }
    }

    private static IEnumerator BeginPractice(NetworkSession room,bool cancel)
    {
        var lobby=room.Lobby;
        yield return HeroCampTest.Wait("pilot pair",()=>room.Connected && room.Pair?.Ready==true,35);
        Plugin.BootMark("paired");
        if(room.Pilot is {MovingPlay:true} && room.Epoch==0)
        {
            if(room.Host) room.ChangeBossHp(10);
            yield return HeroCampTest.Wait("practice HP multiplier",()=>room.BossHp==20,5);
        }
        if(room.Host)
        {
            lobby.SelectEncounter(room.Pilot?.TargetEncounter ?? suikaEncounter);
            lobby.SetLocal(room.Pilot?.DirectDlcTrial==true?empty:room.Pilot?.DropTrial==true?DropLoadout:room.Pilot?.LaserTrial==true?LaserLoadout:room.Pilot?.SkillTrial==true?room.Pilot.SkillLoadout(0):empty);
            lobby.EnterEquipment();
        }
        else
        {
            yield return HeroCampTest.Wait("pilot selection",()=>lobby.ConfigurationReceived && !lobby.Selecting,15);
            if(room.Pilot?.RepeatItems==true)
            {
                lobby.SetLocal(empty);
                EquipmentUI.Show(room);
                yield return HeroCampTest.Wait("guest book",()=>EquipmentUI.Instance?.Built==true,12);
                var ui=EquipmentUI.Instance!;
                yield return new WaitForSecondsRealtime(.6f);
                foreach(int id in lifelines.Props.Where(id=>id>0))
                {
                    var card=ui.GetComponentsInChildren<EquipmentCard>().Single(c=>c.Slot<0 && c.Id==id);
                    var scroll=card.GetComponentInParent<UnityEngine.UI.ScrollRect>();
                    Canvas.ForceUpdateCanvases();
                    var viewport=scroll.viewport;
                    var bounds=RectTransformUtility.CalculateRelativeRectTransformBounds(viewport,card.transform);
                    float height=scroll.content.rect.height-viewport.rect.height;
                    if(height>0)
                    {
                        scroll.StopMovement();
                        scroll.verticalNormalizedPosition=Mathf.Clamp01(scroll.verticalNormalizedPosition+
                            (bounds.center.y-viewport.rect.center.y)/height);
                    }
                    yield return new WaitForSecondsRealtime(.25f);
                    Plugin.Log.LogInfo($"REPEAT card {id} scroll={scroll.verticalNormalizedPosition} height={height} pos={card.transform.position} viewport={viewport.position}");
                    CoopLobbyTest.ClickPauseRow(card.transform);
                    yield return null;
                }
                if(!lobby.LocalChoice.SameEquipment(lifelines)) throw new InvalidOperationException("Wrong guest selection");
                CoopLobbyTest.ClickPauseRow(NativeLobbyPage.Field<NativeLobbyClick>(ui,"confirmButton").transform);
                if(!lobby.Ready[lobby.Local]) throw new InvalidOperationException("Guest book did not confirm");
                Plugin.Log.LogInfo("REPEAT selected and confirmed 114/129");
                yield break;
            }
            lobby.SetLocal(room.Pilot?.DirectDlcTrial==true?empty:room.Pilot?.DropTrial==true?DropLoadout:room.Pilot?.LaserTrial==true?LaserLoadout:room.Pilot?.SkillTrial==true?room.Pilot.SkillLoadout(1):room.Pilot?.ItemTrial==true?lifelines:empty);
        }
        if(room.Host && room.Pilot?.recovery==true)
        {
            HeroExpeditionTest.InjectNextEquipmentFault=true;
            lobby.ToggleReady();
            yield return HeroCampTest.Wait("pilot failed warmup",()=>
                !HeroExpeditionTest.InjectNextEquipmentFault && !lobby.WarmingForTest,30);
            if(lobby.Ready[0] || lobby.Warmed[0]!=0 || room.InBattle || room.Epoch!=0 ||
                CoopSession.Starting || EquipmentVisuals.HeldResources!=0)
                throw new InvalidOperationException("Failed warmup retained resources or committed a round");
            // EquipmentUI.Confirm refuses input while a native prompt owns it.
            // CloseTipFrame also consumes jump input, so let it finish before retrying.
            var panel=DynamicPanel.Instance;
            if(!panel.ExistFrame || !panel.TipFrameGo.activeInHierarchy)
                throw new InvalidOperationException("Missing warmup failure prompt");
            Plugin.Log.LogInfo($"PILOT warmup prompt open blocked={jumpBlocked()}");
            yield return HeroCampTest.Wait("pilot warmup prompt closed",()=>
                !CoopLobbyPage.NativeModalOpen && panel.BtnClickCD<=0,10);
            Plugin.Log.LogInfo($"PILOT warmup prompt closed blocked={jumpBlocked()}, retrying");
        }
        lobby.ToggleReady();
        if(room.Host)
        {
            if(cancel)
            {
                yield return HeroCampTest.Wait("pilot both confirmed",()=>lobby.Ready[1],15);
                lobby.ToggleReady();
                yield return null;
                if(lobby.Ready[0] || lobby.BothReady || room.InBattle || room.Epoch!=0)
                    throw new InvalidOperationException("Cancelled preparation started a round");
                Plugin.Log.LogInfo("PILOT preparation cancelled before Begin");
                lobby.ToggleReady();
            }
            yield return HeroCampTest.Wait("pilot warm",()=>lobby.BothReady,40);
            room.Begin();
        }
    }

    internal IEnumerator Run(object original)
    {
        Plugin.Instance.TestRunning=true;
        yield return BeginPractice(room,InterruptLoading);
        if(ClownpiecePattern && ClownpiecePatternTest.ProxyDisconnect)
        {
            if(ReconnectProxy)
            {
                if(room.Host)
                {
                    yield return HeroCampTest.Wait("first proxy damage confirmed",()=>peerDone,60);
                    priorHit=ClownpiecePatternTest.FirstHit;
                    if(priorHit.Epoch!=1) throw new InvalidOperationException("Missing first-round hit");
                    room.RequestRestart();
                }
                else
                {
                    yield return HeroCampTest.Wait("first proxy damage",()=>prepared &&
                        ClownpiecePatternTest.FirstHitReceived && ClownpiecePatternTest.CanDisconnect &&
                        actor.Player.CurHP==health-1,55);
                    Plugin.Log.LogInfo($"PILOT proxy retry HP={health}->{actor.Player.CurHP} hit=1");
                    Send(Control.Done);
                }
                yield return HeroCampTest.Wait("proxy retry",()=>room.Epoch==2,15);
            }
            uint expectedEpoch=ReconnectProxy?2u:1u;
            if(!room.Host)
            {
                yield return HeroCampTest.Wait("proxy hit with live bullets",
                    ()=>prepared && ClownpiecePatternTest.CanDisconnect && actor.Player.CurHP<health,65);
                if(ClownpiecePatternTest.ProxyRetry)
                {
                    int reused=ClownpiecePatternTest.CrossEpochBorrows;
                    if(!ClownpiecePatternTest.FirstHitReceived || actor.Player.CurHP!=health-1 ||
                        (ReconnectProxy ? !rejectedPriorHit || reused==0 : reused!=0))
                        throw new InvalidOperationException($"Invalid proxy reuse epoch={room.Epoch} reused={reused} rejected={rejectedPriorHit}");
                    Plugin.Log.LogInfo($"PILOT proxy epoch={room.Epoch} hit=1 crossEpochBorrows={reused} rejectedPriorHit={rejectedPriorHit}");
                }
                Plugin.Log.LogInfo($"PILOT proxy disconnect HP={health}->{actor.Player.CurHP}");
                Plugin.Instance.LeaveRoom(false);
            }
            yield return HeroCampTest.Wait("proxy disconnect cleanup",()=>room.Epoch==expectedEpoch && !room.Connected &&
                !CoopSession.Active && !Plugin.Instance.LeavingRoom,room.Host?75:20);
            if(!stoppedWithProxyHit || Plugin.Instance.LeaveFailed)
                throw new InvalidOperationException("Missing live proxy disconnect or failed room exit");
            CheckCleanup(original);
            ClownpiecePatternTest.CheckDisconnected();
            Plugin.Log.LogInfo("PILOT proxy disconnect cleanup passed");
            if(!ReconnectProxy) Finish(room);
            yield break;
        }
        if(recovery)
        {
            yield return HeroCampTest.Wait("pilot first jump",()=>Open && steps>=20 && received>0,35);
            if(jumpRequests!=1 || jumpSteps[0]!=11 || actor.Player.PlayerJump.TakeoffSequence-takeoffs!=1 || visibleJumps!=1)
                throw new InvalidOperationException($"Recovery P{actor.Id} requests={jumpRequests} takeoff={jumpSteps[0]} visible={visibleJumps}");
            Plugin.Log.LogInfo($"PILOT recovery P{actor.Id} requests={jumpRequests} takeoff={jumpSteps[0]} visible={visibleJumps}");
            if(room.Host) Send(Control.Done);
            else
            {
                yield return HeroCampTest.Wait("pilot host jump confirmed",()=>peerDone,5);
                // A clean menu can have no selected save. Arm the check independently.
                Plugin.Instance.VerifyPilotQuit=()=>CheckCleanup(original);
                Application.Quit();
                yield break;
            }
            yield return HeroCampTest.Wait("pilot quit recovery",()=>room.Epoch==1 && !room.Connected &&
                !CoopSession.Active && !Plugin.Instance.LeavingRoom,45);
            CheckCleanup(original);
            Plugin.Log.LogInfo("PILOT host cleaned after guest quit");
            Finish(room);
            yield break;
        }
        if(MenuLink || MenuLoss)
        {
            yield return HeroCampTest.Wait("paused peer loss",()=>room.Epoch==1 && !room.Connected &&
                !CoopSession.Active && !Plugin.Instance.LeavingRoom,75);
            CheckCleanup(original);
            var plugin=Plugin.Instance;
            var panel=PausePanel.m_Instance;
            if(disconnectEvidence==null || plugin.Paused || plugin.RemotePausePending || plugin.GuestWantsPause ||
                plugin.LeaveFailed || Time.timeScale!=1 || panel && panel.gameObject.activeInHierarchy)
                throw new InvalidOperationException($"Paused disconnect incomplete proof={disconnectEvidence!=null} paused={plugin.Paused} scale={Time.timeScale}");
            if(MenuLoss)
            {
                if(!timeoutObserved) throw new InvalidOperationException("Missing paused peer timeout");
                Plugin.Log.LogInfo("DISCONNECT CLEANUP PASS pauseCleared=True");
            }
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"paused-link.json"),disconnectEvidence);
            Finish(room);
            yield break;
        }
        if(InterruptLoading)
        {
            yield return HeroCampTest.Wait("pilot loading disconnect",()=>room.Epoch==1 && !room.Connected && !CoopSession.Active && !Plugin.Instance.LeavingRoom,35);
            CheckCleanup(original);
            if(!room.Host && !aborted) throw new InvalidOperationException("Missed delayed initialization window");
            Plugin.Log.LogInfo("PILOT loading disconnect restored menu");
            yield break;
        }
        if(StageTrial) yield return RunStageEpochs();
        else if(SkillTrial && !SkillWorld)
        {
            if(room.Host)
            {
                yield return HeroCampTest.Wait("skill opening reports",()=>done && peerDone,40);
                RequireSkill(skillEnterTaskId>=0,"late opening retry");
                room.RequestRestart();
            }
            yield return HeroCampTest.Wait("skill retry",()=>room.Epoch==2,50);
        }
        else if(OutputTerminal || GuestDeadline)
        {
            for(uint round=1;!Play && round<(ItemTrial || TraceTrial?3:4);round++)
            {
                if(room.Host)
                {
                    yield return HeroCampTest.Wait("terminal retry",()=>OutputTerminal && round==1 ? stage?.RetryReady==true : done && peerDone,35);
                    room.RequestRestart();
                }
                yield return HeroCampTest.Wait("terminal begin",()=>room.Epoch==round+1,45);
            }
        }
        else if(!Manual && !compare && !ClownpieceMode && (!WavePilot || FullStage && !HitPilot && !OutputPilot || BreakPilot || Wipe || ReviveTiming))
        {
            if(room.Host)
            {
                yield return HeroCampTest.Wait("pilot actions",()=>done && peerDone,ReviveTiming || BreakPilot?65:40);
                room.RequestRestart();
            }
            yield return HeroCampTest.Wait("pilot retry",()=>room.Epoch==2,ReviveTiming || BreakPilot?75:50);
        }
        if(DemoPlay)
        {
            Application.runInBackground=true;
            double restartAt=0;
            while(room.Connected && !Plugin.Instance.LeavingRoom)
            {
                if(room.Host && InputMgr.m_Focus && Input.GetKeyDown(KeyCode.R) && !CoopSession.Starting)
                {
                    restartAt=0;
                    room.RequestRestart();
                    yield return new WaitForSecondsRealtime(.3f);
                }
                else if(done && peerDone)
                {
                    if(restartAt==0) restartAt=Time.realtimeSinceStartupAsDouble+2.5;
                    else if(room.Host && Time.realtimeSinceStartupAsDouble>=restartAt)
                    {
                        restartAt=0;
                        room.RequestRestart();
                    }
                }
                else restartAt=0;
                yield return null;
            }
            yield break;
        }
        yield return HeroCampTest.Wait("pilot movement",()=>done && peerDone || Plugin.Instance.LeavingRoom,StageTrial?105:Manual?300:ClownpieceMode?85:FullStage?75:extended?60:35);
        if(!done || !peerDone) throw new InvalidOperationException("Pilot closed before both reports");
        if(MovingPlay)
        {
            if(room.Host) RoundPresentation.Finish(true);
            for(int round=1;round<=2;round++)
            {
                yield return HeroCampTest.Wait("practice selection",()=>!CoopSession.Active &&
                    !room.InBattle && room.Lobby.Selecting && CoopSession.Mode==CoopMode.BossLobby &&
                    EncounterUI.Instance is {Built:true} page && page.gameObject.activeInHierarchy,30);
                CheckCleanup(original);
                if(!room.Connected || room.Epoch!=round || RoundPresentation.Wins!=1 || RoundPresentation.Intros!=round ||
                    room.Lobby.Ready[0] || room.Lobby.Ready[1])
                    throw new InvalidOperationException($"Incomplete practice return connected={room.Connected} wins={RoundPresentation.Wins} intros={RoundPresentation.Intros} ready={room.Lobby.Ready[0]}/{room.Lobby.Ready[1]}");
                Plugin.Log.LogInfo($"PLAY selection restored P{(room.Host?1:2)} round={round} revision={room.Lobby.Revision}");
                // The host starts the next round. The guest initiates final disconnect.
                if(room.Host==(round==1))
                    yield return HeroCampTest.Wait("peer selected",()=>peerReturned,10);
                else Send(Control.SelectionRestored);
                if(round==2) break;

                peerReturned=false;
                yield return BeginPractice(room,false);
                yield return HeroCampTest.Wait("reentered practice",()=>room.Epoch==2 && Open && stage!.Reentered,40);
                if(room.Host)
                {
                    yield return HeroCampTest.Wait("guest reentered",()=>peerDone,10);
                    room.Lobby.ReturnSelectionFromBattle();
                }
                else Send(Control.Done);
            }
            if(room.Host) yield return HeroCampTest.Wait("guest left selection",()=>!room.Connected,10);
        }
        if(!room.Host) Plugin.Instance.LeaveRoom();
        yield return HeroCampTest.Wait("pilot cleanup",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom,30);
        CheckCleanup(original);
        if(MovingPlay && !movingFireVerified) throw new InvalidOperationException("Missing moving fire or level 3");
        if(!LocalControl) Finish(room);
    }

    private void CheckCleanup(object original)
    {
        if(PlayerLoop.GetCurrentPlayerLoop().subSystemList.SelectMany(system=>system.subSystemList ?? Array.Empty<PlayerLoopSystem>())
            .Any(system=>system.type==typeof(MovementPilotTest)))
            throw new InvalidOperationException("Pilot physics callback survived cleanup");
        if(compare)
        {
            foreach(string name in new[]{"JumpD","JumpU","SprintD","SprintU","InputEligibilityLost","JumpDeviceLost","SprintDeviceLost"})
            {
                var callbacks=(Delegate?)AccessTools.Field(typeof(InputMgr),name).GetValue(null);
                if(callbacks?.GetInvocationList().Any(callback=>callback.Target is PlayerJump or PlayerNormal)==true)
                    throw new InvalidOperationException($"Movement subscriber survived cleanup: {name}");
            }
            Plugin.Log.LogInfo($"PILOT subscriptions released local={LocalControl}");
        }
        if(savedLoop!=null || ActorContexts.Actors.Count!=0 || !ReferenceEquals(original,BaseSingleTon<SaveManager>.Instance.CurSave1Data))
            throw new InvalidOperationException("Pilot cleanup incomplete");
    }

    // Re-enter the same independent practice through the unmodified host-authoritative path.
    internal static IEnumerator CheckLegacy(NetworkSession room,object original)
    {
        yield return BeginPractice(room,false);
        if(room.Host)
        {
            yield return HeroCampTest.Wait("legacy input",()=>room.RemoteReady && !CoopSession.Starting &&
                ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready && room.AppliedInputSequence!=0,35);
            var first=ActorContexts.Actors[0];
            var jump=first.Player.PlayerJump;
            int initial=jump.TakeoffSequence;
            var fixedStep=new WaitForFixedUpdate();
            for(int i=0;i<180;i++)
            {
                using(first.Enter())
                {
                    if(i==150) TapJump();
                    GameInput.Apply(new GameInput {MouseAim=true,Jump=i is >=10 and <14 or >=80 and <97?1:0});
                }
                yield return fixedStep;
            }
            Plugin.Log.LogInfo($"PILOT legacy actors={ActorContexts.Actors.Count} applied={room.AppliedInputSequence} jumps={jump.TakeoffSequence-initial}");
            if(jump.TakeoffSequence-initial!=3) throw new InvalidOperationException("Legacy P1 takeoff mismatch");
            Plugin.Instance.LeaveRoom();
        }
        else
        {
            yield return HeroCampTest.Wait("legacy world",()=>room.World.ReceivedSnapshots>30 && room.World.Hud.Ready,35);
            Plugin.Log.LogInfo($"PILOT legacy snapshots={room.World.ReceivedSnapshots} localActors={ActorContexts.Actors.Count}");
            if(ActorContexts.Actors.Count!=0) throw new InvalidOperationException("Local P2 survived legacy restore");
        }
        yield return HeroCampTest.Wait("legacy cleanup",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom,30);
        if(!ReferenceEquals(original,BaseSingleTon<SaveManager>.Instance.CurSave1Data)) throw new InvalidOperationException("Legacy save binding changed");
        Finish(room);
    }

    private static void Finish(NetworkSession room)
    {
        if(!room.Host) Plugin.Log.LogInfo("NETTEST client passed=True");
        Plugin.Log.LogInfo($"NETTEST {(room.Host?"host":"client")} cleanup completed");
        Application.Quit();
    }

    internal void CheckConfiguration()
    {
        var lobby=room.Lobby;
        if(!lobby.BothReady || !lobby.Encounter.Equals(TargetEncounter) || !lobby.Choices[0].SameEquipment(DirectDlcTrial || AttractionTrial || StageTrial?empty:DropTrial?DropLoadout:LaserTrial?LaserLoadout:SkillTrial?SkillLoadout(0):empty) ||
            !lobby.Choices[1].SameEquipment(DirectDlcTrial || AttractionTrial || StageTrial?empty:DropTrial?DropLoadout:LaserTrial?LaserLoadout:SkillTrial?SkillLoadout(1):ItemTrial?lifelines:empty) ||
            room.BossHp!=(MovingPlay?20:Protocol.DefaultBossHp) || CoopSession.Hero!=null || room.InBattle && opened==0)
            throw new InvalidDataException(DirectDlcTrial?"Unexpected direct/DLC trial configuration":AttractionTrial?"Unexpected Suika attraction trial configuration":StageTrial?"Unexpected Suika stage trial configuration":TerrainTrial?"Unexpected Nitori terrain trial configuration":DropTrial?"Unexpected Suika drop trial configuration":LaserTrial?"Unexpected Suika laser trial configuration":SkillTrial?"Unexpected Suika skill trial configuration":ClownpieceMode
                ?(ClownpieceNormal0?"Pilot requires warmed Clownpiece normal 0, empty loadouts and no expedition":"Pilot requires warmed Clownpiece challenge 3, empty loadouts and no expedition")
                :"Pilot requires warmed normal Suika 3, the expected loadouts and no expedition");
    }

    internal void EnterScene()
    {
        jumpResponse=new();sprintResponse=new();flightResponse=new();visibleJump=new();
        pauses=framesWithBoth=overlapFrames=previousStep=maxStepBatch=visibleJumps=maxVisibleFrames=0;
        StartedSteps=zeroFrames=invincibleRises=0;
        tapSent=false;
        pauseUntil=0;
        jumpVisibleFrom=0;
        Array.Clear(jumpSteps,0,jumpSteps.Length);
        Array.Clear(shortAndHeldPeak,0,shortAndHeldPeak.Length);
        var gm=BaseMonoSingleTon<GameManager>.Instance;
        var battle=BaseSingleTon<BattleManager>.Instance;
        if(StageTrial) CheckStageScene(gm,battle);
        else if(ClownpieceMode && !DirectDlcTrial && !DropTrial && !LaserTrial && !SkillTrial)
        {
            var mode=EncounterCatalog.Definition(TargetEncounter).Mode(TargetEncounter.Challenge);
            var expectedIndex=mode.stageIndex.IndexOf(TargetEncounter.Stage);
            if(!gm.PracticeMode || gm.Challenge!=TargetEncounter.Challenge || gm.HeroMode || gm.CurTaskId!=333 ||
                gm.CurPracticeStageIndex!=TargetEncounter.Stage || expectedIndex<0 || gm.CurIndex!=expectedIndex ||
                gm.Cur.level!=mode.level || gm.Cur.stageNames[gm.CurIndex]!=mode.stageNames[expectedIndex] ||
                battle._currentLevelId!=mode.level || ActorContexts.Actors.Count!=0)
                throw new InvalidOperationException("Unexpected Clownpiece scene");
        }
        else if(!gm.PracticeMode || gm.Challenge || gm.HeroMode || gm.CurTaskId!=333 || gm.CurPracticeStageIndex!=2 ||
            gm.Cur.level!=4 || gm.Cur.stageNames[gm.CurIndex]!=70103 || battle._currentLevelId!=4 || ActorContexts.Actors.Count!=0)
            throw new InvalidOperationException("Unexpected movement scene");
        gm.CanOparte=false;
        battle.QTimes=battle.ETimes=0;
        origin=ToolFun.StringToV2(gm.Cur.playerPos);
        cameraPoint=ToolFun.StringToV2(gm.Cur.cameraPos);
        size=gm.Cur.cameraSize;
        walls=EquipmentVisuals.Prefab("battle/"+EncounterCatalog.Level.bossId).GetComponent<Boss>().PlayerMoveRange;
        var container=new GameObject("Movement spawn");
        container.SetActive(false);
        var root=Object.Instantiate(EquipmentVisuals.Prefab("player"),container.transform);
        actor=ActorContexts.Register(root.GetComponentInChildren<Player>(true),room.Host?1:2);
        root.transform.SetParent(null,true);
        Object.Destroy(container);
        Plugin.Instance.StartCoroutine(Prepare(room.Epoch));
    }

    private IEnumerator Prepare(uint epoch)
    {
        var deadline=Time.realtimeSinceStartup+10;
        while(room.Epoch==epoch && room.InBattle && !Plugin.Instance.LeavingRoom)
        {
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Pilot Player.Start or delayed HP initialization");
            if(actor.Initialized)
            {
                Player.CanShoot=Player.CanLevelShoot=false;
                Player.Rigidbody2D.simulated=false;
                if(InterruptLoading && !room.Host && actor.Player.CurHP<=0)
                {
                    aborted=true;
                    Plugin.Log.LogInfo("PILOT P2 disconnected after Start before HP");
                    Plugin.Instance.LeaveRoom(false);
                    yield break;
                }
                if(actor.Player.CurHP>0) break;
            }
            yield return null;
        }
        if(room.Epoch!=epoch || !room.InBattle || Plugin.Instance.LeavingRoom) yield break;
        var p=actor.Player;
        if(p!=Player.Instance || Player.Data!=actor.Data || Player.Data!=BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data ||
            Player.CurrentState.State!=State.Static || !Player.Heart || (LaserTrial?p.PlayerShoot.CurLevel!=EnumAttackType.A4:!DefaultFireRules.Equipped(p)) || Boss.Instance!=null)
            throw new InvalidOperationException($"Pilot P{actor.Id} init state={Player.CurrentState.State} HP={p.CurHP} boss={Boss.Instance}");
        health=p.CurHP;
        var rig=Player.Spine.Anim;
        mirror=SkeletonAnimation.NewSkeletonAnimationGameObject(rig.skeletonDataAsset);
        mirror.name="Remote P"+(3-actor.Id);
        mirror.timeScale=0;
        mirror.Skeleton.SetSkin(rig.Skeleton.Skin);
        mirror.Skeleton.SetSlotsToSetupPose();
        mirror.transform.localScale=rig.transform.lossyScale;
        mirror.gameObject.layer=rig.gameObject.layer;
        var renderer=mirror.GetComponent<MeshRenderer>();
        var source=rig.GetComponent<MeshRenderer>();
        localRenderer=source;
        remoteRenderer=renderer;
        // Wait for the peer's first pose before showing its facing or marker.
        renderer.enabled=false;
        if(!LocalControl)
        {
            // Both loadouts use the default flight trail.
            var fly=p.PlayerFly.FlyDataSetting;
            var template=room.World.PilotTemplate(p.FlyDamage>0?fly.FlyEffect1:fly.FlyEffect);
            flight=Object.Instantiate(template,template.transform.parent);
            flight.SetActive(false);
            flight.transform.SetParent(null,false);
            flightEffects=new ProjectileEffects(flight);
            flightRenderers=flight.GetComponentsInChildren<Renderer>(true);
        }
        if(mirror.GetComponentInChildren<Collider2D>() || mirror.GetComponentInChildren<Player>())
            throw new InvalidOperationException("The peer mirror participates in simulation");
        renderer.sortingLayerID=source.sortingLayerID;
        renderer.sortingOrder=source.sortingOrder-1;
        clips=SkeletonAnimationIndex.For(rig.Skeleton.Data);
        PlayerMarkers.Bind(actor.Id,rig);
        PlayerMarkers.Bind(3-actor.Id,mirror);
        if(WavePilot) yield return PrepareWave();
        if(ClownpieceBaseline) yield return PrepareClownpieceBaseline();
        if(SummonTrial && LifetimeTrial && !room.Host)
        {
            yield return room.World.PrewarmBattle();
            yield return HeroCampTest.Wait("lifetime prefabs",()=>room.World.PilotBulletPrefab(20001) &&
                room.World.PilotBulletPrefab(50),8);
            ClownpieceDerivedTest.InitGuest(room,room.World.PilotBulletPrefab(20001)!,room.World.PilotEffectPrefab(7));
            looseView=Object.Instantiate(room.World.PilotTemplate(room.World.PilotBulletPrefab(50)!));
        }
        if(PatternCapture) yield return PrepareClownpiecePattern();
        if(DirectDlcTrial) PrepareDirectDlc();
        else if(AttractionTrial) PrepareAttraction();
        else if(StageTrial) PrepareStage();
        else if(TerrainTrial) PrepareTerrain();
        else if(DropTrial) PrepareDrop();
        else if(LaserTrial) PrepareLaser();
        else if(SkillTrial) PrepareSkill();
        prepared=true;
        if(!room.Host)
        {
            if(!Manual && epoch==1) yield return new WaitForSecondsRealtime(.25f);
            if(room.Epoch!=epoch || !room.InBattle || Plugin.Instance.LeavingRoom) yield break;
            Send(Control.Ready);
        }
        Plugin.Log.LogInfo($"MOVEMENT P{actor.Id} ready HP={health} walls={walls}");
    }

    private int positionFrame;
    private void Locate()
    {
        positionFrame=Time.frameCount;
        var camera=CameraFollow.Instance;
        camera.IsFollow=false;
        camera.transform.position=new Vector3(cameraPoint.x,cameraPoint.y,-10);
        SettingMgr.Instance.Size=size;
        EventMgr.ExecuteEvent(EventName.CreateTempAirWall,new object[]{walls});
        if(!camera.m_TempAirWall) throw new InvalidOperationException("Missing native practice walls");
        place(actor.Player,Spawn(actor.Id));
        clearGround(actor.Player,0);
        actor.Player.PlayerMove.ForceResetSpeed();
        Player.Rigidbody2D.linearVelocity=Vector2.zero;
        Player.Rigidbody2D.simulated=true;
        mirror.transform.position=Spawn(3-actor.Id);
        savedLoop=PlayerLoop.GetCurrentPlayerLoop();
        var loop=savedLoop.Value;
        loop.subSystemList=(PlayerLoopSystem[])loop.subSystemList.Clone();
        ref var fixedLoop=ref loop.subSystemList[Array.FindIndex(loop.subSystemList,x=>x.type==typeof(UnityEngine.PlayerLoop.FixedUpdate))];
        if(!fixedLoop.subSystemList.Any(x=>x.type==typeof(UnityEngine.PlayerLoop.FixedUpdate.Physics2DFixedUpdate)))
            throw new InvalidOperationException("Missing Unity 2D physics loop");
        fixedLoop.subSystemList=fixedLoop.subSystemList.Append(new PlayerLoopSystem{type=typeof(MovementPilotTest),updateDelegate=AfterPhysics}).ToArray();
        if((ShapeTrial || BladeTrial) && room.Host)
        {
            var systems=fixedLoop.subSystemList.ToList();
            systems.Insert(systems.FindIndex(x=>x.type==typeof(UnityEngine.PlayerLoop.FixedUpdate.Physics2DFixedUpdate)),
                new PlayerLoopSystem {type=typeof(MovementPilotTest),updateDelegate=BladeTrial?SampleBlade:SampleShape});
            fixedLoop.subSystemList=systems.ToArray();
        }
        PlayerLoop.SetPlayerLoop(loop);
        placed=true;
    }

    private void Send(Control kind,Action<NetDataWriter>? payload=null)
    {
        room.Send(Message.MovementControl,w=>{
            w.Put(room.Epoch);w.Put((byte)kind);w.Put(Now);
            if((RepeatRescue || ReviveTiming && room.Epoch==2) && kind>=Control.Down && !stage!.Sent.ContainsKey(kind))
            {
                int start=w.Length;
                payload!(w);
                stage.Sent.Add(kind,w.Data.AsSpan(start,w.Length-start).ToArray());
            }
            else payload?.Invoke(w);
        });
    }

    private void Layout(NetDataWriter w)
    {
        w.Put(origin.x);w.Put(origin.y);w.Put(cameraPoint.x);w.Put(cameraPoint.y);w.Put(size);
        for(int i=0;i<4;i++) w.Put(walls[i]);
        w.Put(Time.fixedDeltaTime);
    }

    internal void Receive(Message type,NetDataReader r)
    {
        Protocol.Require(r,4);
        if(r.GetUInt()!=room.Epoch) {r.SkipBytes(r.AvailableBytes);return;}
        if(!room.InBattle)
        {
            if(MovingPlay && type==Message.MovementControl && r.AvailableBytes==5 &&
                (Control)r.GetByte()==Control.SelectionRestored) peerReturned=true;
            r.SkipBytes(r.AvailableBytes);
            return;
        }
        if(type==Message.MovementPose)
        {
            ReadPose(r);
            return;
        }
        Protocol.Require(r,5);
        var kind=(Control)r.GetByte();
        float clock=Protocol.Float(r);
        if(!room.Host) room.Timing.ObserveClock(clock,Time.realtimeSinceStartup,room.Ping);
        switch(kind)
        {
            case Control.DirectBullet or Control.DirectSync when DirectDlcTrial && prepared:
                ReceiveDirectDlc(kind,r);
                break;
            case Control.AttractionState or Control.AttractionSync when AttractionTrial && prepared:
                ReceiveAttraction(kind,r);
                break;
            case Control.StageFlow or Control.StageSync when StageTrial && prepared:
                ReceiveStage(kind,r);
                break;
            case Control.TerrainState or Control.TerrainEvent or Control.TerrainSync when TerrainTrial && prepared:
                ReceiveTerrain(kind,r);
                break;
            case Control.DropSpawn or Control.DropState or Control.DropClaim or Control.DropDecision or Control.DropSync when DropTrial && prepared:
                ReceiveDrop(kind,r);
                break;
            case Control.LaserBeam or Control.LaserCredit or Control.LaserSync when LaserTrial && prepared:
                ReceiveLaser(kind,r);
                break;
            case Control.SkillClear or Control.SkillWorld or Control.PauseReached or Control.Resume when SkillTrial && prepared:
                ReceiveSkill(kind,r);
                break;
            case Control.WindPose when WindTrial && !room.Host:
                ReadWind(r);
                break;
            case Control.NaturalAttack when NaturalTrial && !room.Host:
                ReceiveNaturalAttack(r);
                break;
            case Control.NaturalPose when NaturalTrial && !room.Host:
                ReceiveNatural(r);
                break;
            case Control.LooseShot when SummonTrial && LifetimeTrial && !room.Host:
                ReadLooseShot(r);
                break;
            case Control.SummonMotion when SummonTrial && MovingClone && !room.Host:
                Protocol.Require(r,16);
                if(r.GetInt()!=cloneId || r.GetInt()!=++motionStep || killed)
                    throw new InvalidDataException("Unexpected moving clone step");
                cloneProxy!.transform.position=new Vector2(Protocol.Float(r),Protocol.Float(r));
                break;
            case Control.SummonPose or Control.FlightRequest or Control.FlightResult when SummonTrial:
                ReceiveSummon(kind,r);
                break;
            case Control.TrialShape when (ShapeTrial || BladeTrial) && !room.Host:
                ReadShape(r);
                break;
            case >=Control.MenuRequest and <=Control.MenuReady when MenuPilot && Open:
                stage!.ReceiveMenu(kind,r);
                break;
            case Control.PauseTarget or Control.PauseReached when HostRepeat && Open:
                stage!.ReceivePauseStep(kind,r);
                break;
            case Control.Down or Control.Revive or Control.Restored or Control.Resume or
                Control.Cutoff or Control.SurvivorReady when Rescue && Open:
                stage!.ReceiveRescue(kind,r);
                break;
            case Control.IceShot when room.Host && DemoPlay && (done || Plugin.Instance.LeavingRoom):
                // The guest may still be firing on its delayed timeline after StopWave.
                Protocol.Require(r,44);
                r.SkipBytes(r.AvailableBytes);
                break;
            case Control.IceShot when room.Host && OutputPilot && (Open || DemoPlay && openAt>0 && opened==0):
                stage!.ReceiveIce(r);
                break;
            case Control.Broken when !room.Host && BreakPilot && Open:
                stage!.ReceiveBreak(r);
                break;
            case Control.IceEnd when !room.Host && OutputPilot && Open:
                Protocol.Require(r,4);
                stage!.EndView(r.GetInt());
                break;
            case Control.IceHit when !room.Host && OutputPilot && Open:
                stage!.ReceiveCredit(r);
                break;
            case Control.HitObserved when SingleDamage && Open:
                stage!.PeerDamage();
                break;
            case Control.TraceStopped when TraceTrial && room.Host && Open:
                stage!.AbortTrace(r);
                break;
            case Control.Trace when !room.Host && HitPilot && prepared:
            case Control.StageStart or Control.StageEnd or Control.StageClosed when !room.Host && FullStage && prepared:
                stage!.Receive(kind,r,clock);
                break;
            case Control.WaveStart or Control.Trace or Control.WaveEnd when !room.Host && WavePilot && !FullStage && prepared:
                ReadWave(kind,r,clock);
                break;
            case Control.Ready when room.Host:
                room.RemoteReady=true;
                break;
            case Control.Place when !room.Host && prepared:
                var expected=new NetDataWriter();
                Layout(expected);
                if(!r.GetRemainingBytesSpan().SequenceEqual(expected.AsReadOnlySpan())) throw new InvalidDataException("Practice layout mismatch");
                if(!placed) Locate();
                else if(grounded) SendGrounded();
                break;
            case Control.Grounded when room.Host && placed:
                CheckSpawn(2,new Vector2(Protocol.Float(r),Protocol.Float(r)));
                if(r.AvailableBytes!=4*(sizeof(int)+4*sizeof(float))) throw new InvalidDataException("Invalid wall layout size");
                peerWalls=r.GetRemainingBytes();
                break;
            case Control.Open when !room.Host && grounded && openAt==0:
                CheckSpawn(1,new Vector2(Protocol.Float(r),Protocol.Float(r)));
                openAt=Protocol.Float(r);
                if(openAt<=Now) throw new InvalidDataException("Late movement open");
                break;
            case Control.Started when openAt>0:
                peerOpened=Protocol.Float(r);
                peerStep=Protocol.Float(r);
                break;
            case Control.Done when opened>0:
                peerDone=true;
                break;
            default: throw new InvalidDataException("Unexpected movement transition "+kind);
        }
    }

    private Vector2 landed;
    private void SendGrounded()=>Send(Control.Grounded,w=>{w.Put(landed.x);w.Put(landed.y);WriteWalls(w);});

    private void CheckSpawn(int id,Vector2 point)
    {
        var expected=Spawn(id);
        if(Mathf.Abs(point.x-expected.x)>.1f || Mathf.Abs(point.y-expected.y)>1 ||
            point.x<=walls.z || point.x>=walls.w || point.y<=walls.y || point.y>=walls.x)
            throw new InvalidDataException($"Invalid P{id} spawn {point}, expected {expected} in {walls}");
    }

    // Compare live wall geometry once the old wall has actually left the scene.
    private static void WriteWalls(NetDataWriter w)
    {
        var root=CameraFollow.Instance.m_TempAirWall.transform;
        foreach(var name in new[]{"顶部空气墙","底部空气墙","左侧空气墙","右侧空气墙"})
        {
            var collider=root.Find(name).GetComponentInChildren<Collider2D>();
            if(!collider || !collider.isActiveAndEnabled) throw new InvalidOperationException("Missing movement wall "+name);
            var bounds=collider.bounds;
            w.Put(collider.gameObject.layer);
            w.Put(bounds.min.x);w.Put(bounds.min.y);w.Put(bounds.max.x);w.Put(bounds.max.y);
        }
    }

    private Vector2 sample;
    private void AfterPhysics()
    {
        if(!placed || !Open || Time.timeScale==0 && steps==StartedSteps) return;
        if(SummonTrial && LifetimeTrial && room.Host && poseStep!=0 && !done)
            SampleLooseShot();
        if(SummonTrial && MovingClone && room.Host && poseStep!=0 && !killed)
        {
            var pos=targetClone!.transform.position;
            motionStep=StartedSteps;
            Send(Control.SummonMotion,w=>{w.Put(cloneId);w.Put(motionStep);w.Put(pos.x);w.Put(pos.y);});
        }
        if(WavePilot) SampleWaveStep();
        if(ClownpieceBaseline) SampleClownpieceBaselineStep();
        if(PatternCapture) SampleClownpiecePatternStep();
        if(SkillTrial) SampleSkill();
        if(NaturalTrial && room.Host && patternLaunched && !done) SampleNatural();
        if(WindTrial && room.Host && patternLaunched && !done) SampleWind();
        sample=Player.Rigidbody2D.position;
        if(steps++==0) firstStep=Now;
        if(TerrainTrial && Open) SampleTerrainPhysics();
        if(steps!=StartedSteps)
            throw new InvalidOperationException($"Movement fixed steps started={StartedSteps} sampled={steps}");
        var p=actor.Player;
        if(steps>=210 && steps<270 && p.InvincibleTime>lastInvincible) invincibleRises++;
        lastInvincible=p.InvincibleTime;
        var current=Player.CurrentState.State;
        bool tookOff=lastJump!=p.PlayerJump.TakeoffSequence;
        if(tookOff || state!=current || airborne!=Player.IsAir)
        {
            actionStep=steps;
            if(compare) transitions.Add(new {steps,tookOff,air=Player.IsAir,state=current.ToString(),p.Energy,p.PlayerSprint.SprintCD});
        }
        double now=Time.realtimeSinceStartupAsDouble;
        int jump=p.PlayerJump.TakeoffSequence-takeoffs-1;
        if(tookOff && jump>=0 && jump<jumpSteps.Length) jumpSteps[jump]=steps;
        if(!Manual && jump>=0 && jump<shortAndHeldPeak.Length)
            shortAndHeldPeak[jump]=Mathf.Max(shortAndHeldPeak[jump],sample.y-landed.y);
        if(tookOff && jumpPressed!=0)
        {
            jumpResponse.Record((float)((now-jumpPressed)*1000));
            jumpVisibleFrom=jumpPressed;
            visibleFrame=Time.frameCount;
            jumpPressed=0;
        }
        if(state!=current && current is State.Sprint or State.Fly)
        {
            if(current==State.Fly) flightStarts++; else sprintStarts++;
            if(sprintPressed!=0)
                (current==State.Fly?flightResponse:sprintResponse).Record((float)((now-sprintPressed)*1000));
            sprintPressed=jumpPressed=0;
        }
        state=current;
        lastJump=p.PlayerJump.TakeoffSequence;
        airborne=Player.IsAir;
        minEnergy=Mathf.Min(minEnergy,p.Energy);
        maxSprintCooldown=Mathf.Max(maxSprintCooldown,p.PlayerSprint.SprintCD);
        peak=Mathf.Max(peak,sample.y);
        travel=Mathf.Max(travel,Mathf.Abs(sample.x-Spawn(actor.Id).x));
        if(HostRepeat || MenuPilot) stage!.FinishPauseStep();
    }

    private static void TapJump()
    {
        // Simulate two events delivered in the same input update, 12 ms apart.
        var released=Time.realtimeSinceStartupAsDouble;
        InputMgr.Jump=1;
        dispatchJump(InputMgr.JumpD,released-.012);
        InputMgr.Jump=0;
        dispatchJump(InputMgr.JumpU,released);
    }

    // Hidden windows can lose focus after launch too. Keep native background eligibility.
    private void RestorePilotFocus()
    {
        if(Manual || DemoPlay || InputMgr.m_Focus || !InputMgr.AcceptsBackgroundInput) return;
        Plugin.Log.LogInfo($"PILOT restore input P{actor.Id}");
        MonoSingleton<InputMgr>.Instance.ResetValue(true);
    }

    internal void Tick()
    {
        if(!prepared || !room.Connected || done) return;
        if(!placed)
        {
            if(room.Host && room.RemoteReady)
            {
                Send(Control.Place,Layout);
                Locate();
            }
            return;
        }
        var p=actor.Player;
        if(FullStage && CoopSession.Finished)
        {
            stage!.Tick();
            return;
        }
        if(ClownpieceMode && CoopSession.Finished)
        {
            if((DirectDlcTrial || AttractionTrial || StageTrial || TerrainTrial || DropTrial || LaserTrial || SkillTrial || SummonTrial || BladeTrial || NaturalTrial || WindTrial) && !done) throw new InvalidOperationException("Encounter ended before native samples");
            if(ClownpiecePattern) TickClownpiecePattern();
            else TickClownpieceBaseline();
            return;
        }
        if(CoopSession.Finished || p.CurHP!=health && !(DemoPlay || ClownpieceMode || Rescue && (p.CurHP==0 && actor.Dead || stage!.Life>=2 && p.CurHP>=1 && p.CurHP<=p.MaxHP) || StageDamage && p.CurHP>=1 && p.CurHP<health || SingleDamage && stage!.Submitted && p.CurHP==health-1) || ActorContexts.Actors.Count!=1 ||
            (Boss.Instance!=null && !((BossPilot || ClownpieceMode) && room.Host)) ||
            (!(BossPilot || ClownpieceMode) && (Player.CanShoot || Player.CanLevelShoot || room.World.ReceivedSnapshots!=0)))
            throw new InvalidOperationException("Unexpected combat or world state in movement pilot");
        if(OutputTerminal && Open && room.Epoch==2) stage!.TickBreakMenu();
        if(MenuPilot && Open) stage!.TickMenu();
        if(HostRepeat && Open) stage!.CheckPauseBarrier();
        if((ReviveTiming || OutputLife) && room.Epoch==2 && Open) stage!.CheckRevivePause();
        if(pauseUntil>0 && Time.realtimeSinceStartup>=pauseUntil)
        {
            pauseUntil=0;
            Plugin.Instance.ClosePause();
        }
        if(Time.timeScale==0) return;
        Vector2 position=Player.Rigidbody2D.position;
        if(!grounded)
        {
            if(Time.frameCount<=positionFrame) return;
            if(!Player.IsGround || !support(p)) return;
            CheckSpawn(actor.Id,position);
            landed=position;
            grounded=true;
            Plugin.Log.LogInfo($"MOVEMENT P{actor.Id} grounded {position}");
            if(!room.Host) SendGrounded();
        }
        if(room.Host && peerWalls!=null && openAt==0)
        {
            // A fast peer can land before our first post-placement physics step.
            var actual=new NetDataWriter();
            WriteWalls(actual);
            if(!actual.AsReadOnlySpan().SequenceEqual(peerWalls)) throw new InvalidDataException("Movement walls differ after landing");
            openAt=Now+.35f+room.Ping*.002f+(DemoPlay?room.DemoLatencyMs*.001f:0);
            Send(Control.Open,w=>{w.Put(position.x);w.Put(position.y);w.Put(openAt);});
        }
        if(openAt==0 || Now<openAt) return;
        if(opened==0)
        {
            if(!DemoPlay && (Now-openAt>.15f || !Player.IsGround || !support(p))) throw new InvalidOperationException("Missed movement start");
            CheckSpawn(actor.Id,position);
            Player.PlayerCantOprate=p.CantOparate=p.StaticTime=0;
            p.CanFly=1;
            actor.Ready=true;
            CoopSession.Starting=false;
            p.Free(true,false);
            if(DemoPlay) BaseMonoSingleTon<GameManager>.Instance.CanOparte=true;
            if(Player.CurrentState.State!=State.Normal) throw new InvalidOperationException("Player did not leave Static");
            UIMgr.Instance.SceneMask.gameObject.SetActive(false);
            UIMgr.Instance.PanelFadeMask.gameObject.SetActive(false);
            BattlePanel.Instance.Show();
            p.PlayerNormal.CancelPendingResourceFeedback();
            RestorePilotFocus();
            opened=Now;
            if(DemoPlay) stage!.OpenDemoFire();
            if(DirectDlcTrial) OpenDirectDlc();
            else if(AttractionTrial) OpenAttraction();
            else if(StageTrial) OpenStage();
            else if(TerrainTrial) OpenTerrain();
            else if(DropTrial) OpenDrop();
            else if(LaserTrial) OpenLaser();
            else if(SkillTrial) OpenSkill();
            Plugin.BootMark("playable");
            takeoffs=lastJump=p.PlayerJump.TakeoffSequence;
            Plugin.Instance.StartCoroutine(ObserveRenderedFrames(room.Epoch));
            state=Player.CurrentState.State;
            airborne=Player.IsAir;
            minEnergy=p.Energy;
        }
        if(!Manual && !checkingActions && !WavePilot && !ClownpieceMode)
        {
            var input=new GameInput {MouseAim=true};
            if(steps<22 || steps>=35 && steps<57)
            {
                if(room.Host!=(steps<22)) input.Right=1;
                else input.Left=1;
            }
            if(steps is >=10 and <14 or >=80 and <97) input.Jump=1;
            if(steps>=150 && !tapSent)
            {
                tapSent=true;
                TapJump();
            }
            if(steps is >=210 and <215 && !boundaryArmed) input.Sprint=1;
            if(steps>=270 && steps<(!compare && room.Epoch==1?305:298)) input.Sprint=input.Up=1;
            GameInput.Apply(input);
            if(!compare && room.Host && room.Epoch==1 && pauses==0 && !boundaryArmed && steps>=210 && state==State.Sprint)
            {
                if(extended)
                {
                    boundaryArmed=true;
                    GameInput.Apply(new GameInput {MouseAim=true});
                    // Append after ScheduleSprintMotion has queued its one-frame completion.
                    if(boundaryTween!=null) boundaryTween.onComplete-=PauseSprint;
                    boundaryTween=p.PlayerSprint.m_SprintTween;
                    boundaryTween.onComplete+=PauseSprint;
                }
                else PauseSprint();
            }
        }
        if(steps!=sent)
        {
            if(sent==0) Send(Control.Started,w=>{w.Put(opened);w.Put(firstStep);});
            if(!LocalControl && !actor.Dead) SendPose();
            sent=steps;
        }
        if(DirectDlcTrial) { TickDirectDlc(); return; }
        if(AttractionTrial) { TickAttraction(); return; }
        if(StageTrial) { TickStage(); return; }
        if(TerrainTrial) { TickTerrain(); return; }
        if(DropTrial) return;
        if(LaserTrial)
        {
            TickLaser();
            return;
        }
        if(SkillTrial)
        {
            if(SkillWorld && room.Host) AggregateSkillWorld();
            return;
        }
        if(WavePilot)
        {
            if(peerStep>0) TickWave();
            return;
        }
        if(ClownpieceBaseline)
        {
            if(peerStep>0) TickClownpieceBaseline();
            return;
        }
        if(WindTrial)
        {
            if(peerStep>0 && steps>=15 && !done) TickWind();
            return;
        }
        if(NaturalTrial)
        {
            if(peerStep>0 && steps>=15 && !done) TickNatural();
            return;
        }
        if(BladeTrial)
        {
            if(peerStep>0 && steps>=15 && !done) TickBlade();
            return;
        }
        if(SummonTrial)
        {
            if(peerStep>0 && steps>=15 && !done) TickSummon();
            return;
        }
        if(ContactTrial)
        {
            if(peerStep>0) contactRun??=Plugin.Instance.StartCoroutine(RunContacts());
            return;
        }
        if(ShapeTrial)
        {
            if(peerStep>0) TickShapeTrial();
            return;
        }
        if(ClownpiecePattern)
        {
            if(peerStep>0) TickClownpiecePattern();
            return;
        }
        if(checkingActions || peerStep==0 || steps<(Manual?3000:!compare && room.Epoch==1?284:345)) return;
        int jumps=p.PlayerJump.TakeoffSequence-takeoffs;
        if(compare)
            Plugin.Log.LogInfo("PILOT comparison "+JsonConvert.SerializeObject(new {LocalControl,transitions,visibleSteps,receivedFlight,visibleFlight}));
        var result=new {room.Epoch,actor.Id,steps,received,presented,travel,peak,jumps,health,
            Manual,Version=Plugin.Version,Protocol=Protocol.Version,NetworkSession.ModHash,
            pauses,zeroFrames,invincibleRises,framesWithBoth,overlapFrames,maxStepBatch,visibleJumps,maxVisibleFrames,
            JumpToVisibleFrame=visibleJump.Report,jumpSteps,ShortAndHeldPeak=Manual?null:shortAndHeldPeak,
            JumpStepP95Ms=jumpResponse.UpperP95,JumpVisibleP95Ms=visibleJump.UpperP95,EndState=state.ToString(),
            GroundX=landed.x,GroundY=landed.y,room.Lobby.Revision,
            jumpRequests,sprintRequests,sprintStarts,flightStarts,lateStateBoundaries,minEnergy,maxSprintCooldown,
            JumpToStep=jumpResponse.Report,SprintToStep=sprintResponse.Report,SprintToFlightStep=flightResponse.Report,
            p.Energy,openAt,opened,firstStep,peerOpened,peerStep,room.Ping,Time.fixedDeltaTime,
            StartGapMs=Mathf.Abs(opened-peerOpened)*1000,StepGapMs=Mathf.Abs(firstStep-peerStep)*1000};
        Plugin.Log.LogInfo("MOVEMENT "+JsonConvert.SerializeObject(result));
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"movement-"+room.Epoch+".json"),JsonConvert.SerializeObject(result));
        bool badPeer=LocalControl ? received!=0 || presented!=0 || framesWithBoth!=0 :
            received==0 || presented==0 || !Manual && (framesWithBoth==0 || overlapFrames==0);
        if(badPeer || !Manual && (travel<.2f || jumps!=3 || jumpRequests!=3 ||
            visibleJumps!=3 || shortAndHeldPeak[0]>=shortAndHeldPeak[1] ||
            sprintStarts!=1 || flightStarts!=1 || pauses!=(!compare && room.Epoch==1?1:0)))
            throw new InvalidOperationException("Local movement or peer presentation missing");
        boundaryArmed=false;
        if(extended && room.Epoch==2)
        {
            checkingActions=true;
            checkActionsCoroutine=Plugin.Instance.StartCoroutine(CheckActions(room.Epoch));
            return;
        }
        done=true;
        Send(Control.Done);
    }

    private void PauseSprint()
    {
        Plugin.Instance.OpenPause();
        pauseUntil=Time.realtimeSinceStartup+.32f;
    }

    private void RestoreCheckActionSettings()
    {
        if(focusDisabledByActions && !Manual)
        {
            focusDisabledByActions=false;
            if(MonoSingleton<InputMgr>.Instance!=null) MonoSingleton<InputMgr>.Instance.ResetValue(true);
        }
        if(!displaySettingsSaved) return;
        displaySettingsSaved=false;
        Application.targetFrameRate=savedTargetFrameRate;
        QualitySettings.vSyncCount=savedVSyncCount;
        if(Screen.width!=savedScreenWidth || Screen.height!=savedScreenHeight || Screen.fullScreenMode!=savedFullScreenMode)
            Screen.SetResolution(savedScreenWidth,savedScreenHeight,savedFullScreenMode);
    }

    private IEnumerator CheckActions(uint epoch)
    {
        bool StillActive()=>Open && room.Epoch==epoch && !Plugin.Instance.LeavingRoom;
        try
        {
            var p=actor.Player;
            var jump=p.PlayerJump;
            var idle=new GameInput {MouseAim=true};
            var press=new GameInput {MouseAim=true,Jump=1};
            var dash=new GameInput {MouseAim=true,Sprint=1};
            var chord=new GameInput {MouseAim=true,Jump=1,Sprint=1};
            var settle=new WaitForSeconds(1);
            int initial=jump.TakeoffSequence;
            var inputs=MonoSingleton<InputMgr>.Instance;
            int requests=jumpRequests;
            focusDisabledByActions=true;
            inputs.ResetValue(false);
            bool blocked=jumpBlocked();
            for(int i=0;i<3;i++)
            {
                TapJump();
                yield return new WaitForSeconds(.12f);
                if(!StillActive()) yield break;
            }
            inputs.ResetValue(true);
            focusDisabledByActions=false;
            yield return new WaitForSeconds(.2f);
            if(!StillActive()) yield break;
            Plugin.Log.LogInfo($"PILOT focus blocked={blocked} requests={jumpRequests-requests} jumps={jump.TakeoffSequence-initial} restored={!jumpBlocked()}");
            if(!blocked || jumpRequests-requests!=3 || jump.TakeoffSequence!=initial || jumpBlocked())
                throw new InvalidOperationException("Unexpected native jump eligibility after focus change");
            // Exercise the native cancellation subscribers without changing desktop focus or devices.
            foreach(string name in new[]{"InputEligibilityLost","JumpDeviceLost","SprintDeviceLost"})
            {
                GameInput.Apply(name=="JumpDeviceLost"?press:name=="SprintDeviceLost"?dash:chord);
                ((Action)AccessTools.Field(typeof(InputMgr),name).GetValue(null))();
                GameInput.Apply(idle);
                yield return new WaitForSeconds(.25f);
                if(!StillActive()) yield break;
            }
            bool cancelled=jump.TakeoffSequence==initial && sprintStarts==1 && flightStarts==1;
            float floor=sample.y;
            GameInput.Apply(press);
            yield return new WaitForSeconds(.1f);
            if(!StillActive()) yield break;
            GameInput.Apply(idle);
            int deadline=steps+60;
            while(StillActive() && steps<deadline && !(Player.IsAir && Player.Rigidbody2D.linearVelocity.y<0 && sample.y-floor<1.2f))
                yield return null;
            if(!StillActive()) yield break;
            float bufferHeight=sample.y-floor;
            GameInput.Apply(press);
            yield return new WaitForSeconds(.1f);
            if(!StillActive()) yield break;
            GameInput.Apply(idle);
            yield return settle;
            if(!StillActive()) yield break;
            bool buffered=bufferHeight>0 && jump.TakeoffSequence==initial+2 && jump.LastTakeoffWasGrounded;

            p.Energy=p.MaxEnergy;
            initial=jump.TakeoffSequence;
            int runs=sprintStarts,flights=flightStarts;
            GameInput.Apply(chord);
            yield return new WaitForSeconds(.16f);
            if(!StillActive()) yield break;
            GameInput.Apply(idle);
            yield return settle;
            if(!StillActive()) yield break;
            var competition=new {jumps=jump.TakeoffSequence-initial,dashes=sprintStarts-runs,flies=flightStarts-flights};
            Plugin.Log.LogInfo($"PILOT cancelled={cancelled} buffer={buffered} height={bufferHeight} chord={competition}");

            p.Energy=p.MaxEnergy;
            runs=sprintStarts;
            minEnergy=p.Energy;
            var inLong=AccessTools.FieldRefAccess<PlayerSprint,bool>("m_InLongSprintPhase");
            var inward=dash;
            if(sample.x<0) inward.Right=1;
            else inward.Left=1;
            GameInput.Apply(inward);
            bool longDash=false;
            deadline=steps+25;
            while(StillActive() && steps<deadline)
            {
                longDash|=inLong(p.PlayerSprint);
                yield return null;
            }
            if(!StillActive()) yield break;
            GameInput.Apply(idle);
            float cost=p.MaxEnergy-minEnergy;
            longDash&=sprintStarts==runs+1 && cost>0;
            yield return settle;
            if(!StillActive()) yield break;
            p.Energy=p.MaxEnergy;
            runs=sprintStarts;
            GameInput.Apply(press);
            yield return new WaitForSeconds(.14f);
            if(!StillActive()) yield break;
            flights=flightStarts;
            bool canAirSprint=p.PlayerFly.AllowAirSprint;
            bool air=Player.IsAir;
            GameInput.Apply(dash);
            yield return new WaitForSeconds(.14f);
            if(!StillActive()) yield break;
            GameInput.Apply(idle);
            yield return settle;
            if(!StillActive()) yield break;
            Plugin.Log.LogInfo($"PILOT airborne={air} allowDash={canAirSprint} dashes={sprintStarts-runs} flies={flightStarts-flights}");
            air&=canAirSprint ? sprintStarts==runs+1 : flightStarts==flights+1 && sprintStarts==runs;

            flights=flightStarts;
            minEnergy=p.Energy=p.FlyCost+p.FlyDurationCost*.2f;
            GameInput.Apply(new GameInput {MouseAim=true,Sprint=1,Up=1});
            deadline=steps+60;
            while(StillActive() && steps<deadline && minEnergy>0) yield return null;
            if(!StillActive()) yield break;
            yield return new WaitForSeconds(.1f);
            if(!StillActive()) yield break;
            Plugin.Log.LogInfo($"PILOT flight starts={flightStarts-flights} state={state} energy={p.Energy}");
            bool exhausted=flightStarts==flights+1 && minEnergy<=0 && state!=State.Fly;
            GameInput.Apply(idle);
            yield return settle;
            if(!StillActive()) yield break;
            bool landed=Player.IsGround && support(p);
            Plugin.Log.LogInfo($"PILOT long={longDash} cost={cost} air={air} exhausted={exhausted} min={minEnergy} landed={landed}");

            p.Energy=p.MaxEnergy;
            if(!room.Host)
            {
                Plugin.Instance.OpenPause();
                Plugin.Instance.ClosePause();
            }
            yield return new WaitForSecondsRealtime(2);
            if(!StillActive()) yield break;
            var plugin=Plugin.Instance;
            bool resumed=(!room.Host || CancelledPendingPause) && !p.PauseOpen && !plugin.Paused && !plugin.GuestWantsPause && !plugin.RemotePausePending &&
                !PausePanel.Instance.gameObject.activeInHierarchy && Time.timeScale>0;
            Plugin.Log.LogInfo($"PILOT resumed={resumed} state={state} pos={sample} lock={Player.PlayerCantOprate} local={p.CantOparate}");
            savedTargetFrameRate=Application.targetFrameRate;
            savedVSyncCount=QualitySettings.vSyncCount;
            savedScreenWidth=Screen.width;
            savedScreenHeight=Screen.height;
            savedFullScreenMode=Screen.fullScreenMode;
            displaySettingsSaved=true;
            QualitySettings.vSyncCount=0;
            Application.targetFrameRate=24;
            if(!room.Host) Screen.SetResolution(960,720,FullScreenMode.Windowed);
            yield return new WaitForSeconds(.4f);
            if(!StillActive()) yield break;
            int both=framesWithBoth,packets=received;
            maxStepBatch=0;
            initial=jump.TakeoffSequence;
            TapJump();
            yield return settle;
            if(!StillActive()) yield break;
            int width=Screen.width;
            RestoreCheckActionSettings();
            Plugin.Log.LogInfo($"PILOT width={width} batch={maxStepBatch} both={framesWithBoth-both} poses={received-packets} jumps={jump.TakeoffSequence-initial}");
            if(zeroFrames==0 || !resumed || !cancelled || !buffered ||
                competition.jumps!=0 || competition.dashes!=0 || competition.flies!=1 ||
                !longDash || !air || !exhausted || !landed || width!=(room.Host?1280:960) ||
                maxStepBatch<2 || framesWithBoth==both || received==packets || jump.TakeoffSequence!=initial+1)
                throw new InvalidOperationException("Pilot action checks failed");
            done=true;
            Send(Control.Done);
        }
        finally
        {
            RestoreCheckActionSettings();
            checkActionsCoroutine=null;
        }
    }

    private IEnumerator ObserveRenderedFrames(uint epoch)
    {
        var wait=new WaitForEndOfFrame();
        var camera=Camera.main;
        while(true)
        {
            yield return wait;
            if(!Open || room.Epoch!=epoch) yield break;
            if(WavePilot) ObserveWave(camera);
            if(steps!=StartedSteps) throw new InvalidOperationException($"Missing post-physics sample started={StartedSteps} sampled={steps} scale={Time.timeScale}");
            if(steps==previousStep && Time.timeScale>0) zeroFrames++;
            maxStepBatch=Math.Max(maxStepBatch,steps-previousStep);
            previousStep=steps;
            // Native PlayerFly hides the local Spine. Its visibility says nothing about the peer.
            bool localVisible=localRenderer.enabled && localRenderer.isVisible;
            bool flying=flight && flight.activeSelf;
            bool peerVisible=poses.Ready && (flying
                ? Array.Exists(flightRenderers,r=>r.enabled && r.isVisible)
                : remoteRenderer.enabled && remoteRenderer.isVisible);
            if(compare && peerVisible && displayedStep>0)
            {
                visibleSteps.Add(displayedStep);
                if(flying) visibleFlight.Add(displayedStep);
            }
            if(!localVisible) continue;
            if(peerVisible && !flying)
            {
                framesWithBoth++;
                if(localRenderer.bounds.Intersects(remoteRenderer.bounds)) overlapFrames++;
            }
            if(steps<10) firstJumpY=localRenderer.transform.position.y;
            if(jumpVisibleFrom==0 || localRenderer.transform.position.y<=firstJumpY+.02f) continue;
            var screen=camera.WorldToViewportPoint(localRenderer.bounds.center);
            if(screen.z<=0 || screen.x<0 || screen.x>1 || screen.y<0 || screen.y>1) continue;
            visibleJump.Record((float)((Time.realtimeSinceStartupAsDouble-jumpVisibleFrom)*1000));
            maxVisibleFrames=Math.Max(maxVisibleFrames,Time.frameCount-visibleFrame);
            visibleJumps++;
            jumpVisibleFrom=0;
        }
    }

    private void SendPose()
    {
        var rig=Player.Spine.Anim;
        var track=rig.AnimationState.GetCurrent(0);
        var w=room.BeginMessage(Message.MovementPose);
        // Position is assigned once per epoch. Keep the last state boundary even across a lost sample.
        w.Put(room.Epoch);w.Put(steps);w.Put(actionStep);w.Put(openAt+steps*Time.fixedDeltaTime);
        w.Put(sample.x);w.Put(sample.y);
        var offset=actor.Player.Flying?Vector3.zero:rig.transform.position-actor.Player.transform.position;
        w.Put(offset.x);w.Put(offset.y);
        w.Put(rig.transform.lossyScale.x);w.Put(rig.transform.lossyScale.y);
        w.Put(rig.Skeleton.ScaleX);
        w.Put(rig.transform.right.x<0);
        w.Put(track==null?(ushort)0:clips[track.Animation.Name]);w.Put(track?.TrackTime??0);w.Put(track?.Loop??false);
        w.Put(actor.Player.Flying);
        if(Rescue) w.Put(stage!.Life);
        if(!room.Host && ClownpiecePatternTest.ProxyEnabled) ClownpiecePatternTest.ProxyWritePose(w,actor.Player,steps,room.Epoch);
        room.SendLatestWritten(Message.MovementPose);
    }

    private int lastRemote;
    private void ReadPose(NetDataReader r)
    {
        Protocol.Require(r,49);
        int step=r.GetInt(),boundary=r.GetInt();
        var stamp=Protocol.Float(r);
        var body=new Vector3(Protocol.Float(r),Protocol.Float(r),0);
        var pose=new RenderPose {
            Position=body+new Vector3(Protocol.Float(r),Protocol.Float(r),0),
            Scale=new Vector3(Protocol.Float(r),Protocol.Float(r),1),FlipX=Protocol.Float(r)<0,
            Rotation=r.GetBool()?Quaternion.Euler(0,180,0):Quaternion.identity,
            AnimationId=r.GetUShort(),AnimationTime=Protocol.Float(r),Loop=r.GetBool(),Visible=!r.GetBool()
        };
        int life=0;
        if(Rescue)
        {
            Protocol.Require(r,4);
            life=r.GetInt();
        }
        if(room.Host && ClownpiecePatternTest.ProxyEnabled) ClownpiecePatternTest.ProxyReadPose(r,steps,room.Ping*0.0005f,stamp,openAt+steps*Time.fixedDeltaTime,room.Epoch);
        if(room.Host && ClownpiecePatternTest.ProxyEnabled && r.AvailableBytes!=0) throw new InvalidDataException("Unexpected trailing proxy pose bytes");
        if(r.AvailableBytes!=0) throw new InvalidDataException("Unexpected trailing movement pose bytes");
        if(Rescue && (life!=stage!.PeerLife || PeerDown)) return;
        if(!placed || step<=lastRemote || openAt==0 || Time.timeScale==0) return;
        if(Mathf.Abs(stamp-(openAt+step*Time.fixedDeltaTime))>.01f || pose.AnimationTime<0)
            throw new InvalidDataException("Unexpected movement clock");
        clips.Validate(pose.AnimationId,room.Epoch,0);
        if(boundary<remoteActionStep || boundary>step) throw new InvalidDataException("Invalid movement state step");
        if(boundary!=remoteActionStep && boundary<step && boundary>lastRemote) lateStateBoundaries++;
        remoteActionStep=boundary;
        lastRemote=step;
        if(TerrainTrial) ObserveTerrainRemoteBody(body);
        if(room.Host && ClownpiecePatternTest.ProxyEnabled) ClownpiecePatternTest.ConfirmGuestTarget(body);
        received++;
        if(compare && !pose.Visible) receivedFlight.Add(step);
        poses.Push(stamp,pose);
        lastArrival=Time.realtimeSinceStartup;
    }

    internal bool MarkerDead(int playerId)=>playerId==actor.Id?actor.Dead:PeerDown;

    internal void Present()
    {
        if(GuestDeadline && room.Host && Open) stage!.ObserveCountdown();
        if(opened==0 || Plugin.Instance.LeavingRoom) return;
        if(!room.Host && DemoPlay)
        {
            // Pilot LateUpdate bypasses the normal guest presentation path.
            SceneEnvironment.Present();
            CoopHud.Update();
        }
        if(Time.timeScale==0 || PeerDown || !poses.Ready)
        {
            if(PeerDown)
            {
                if(remoteRenderer.enabled) remoteRenderer.enabled=false;
                if(flight && flight.activeSelf) flightEffects.Release(flight);
            }
            PlayerMarkers.Present();
            return;
        }
        var pose=poses.Sample(Mathf.Min(poses.LatestTime,poses.LatestTime+Time.realtimeSinceStartup-lastArrival-.04f));
        // PoseBuffer retains the source stamp of the selected animation during interpolation.
        if(compare) displayedStep=pose.Visible && pose.AnimationId==0?0:Mathf.RoundToInt((pose.Stamp-openAt)/Time.fixedDeltaTime);
        // PoseBuffer slerps rotations. Snap to the nearer side so Spine never turns edge-on.
        var facing=(pose.Rotation*Vector3.right).x<0?Quaternion.Euler(0,180,0):Quaternion.identity;
        if(!pose.Visible)
        {
            flight.transform.SetPositionAndRotation(pose.Position,facing);
            if(!flight.activeSelf) flightEffects.Activate(flight);
        }
        else if(flight.activeSelf) flightEffects.Release(flight);
        // Down hides both views. The first pose of a new life need not switch flight mode.
        if(remoteRenderer.enabled!=pose.Visible) remoteRenderer.enabled=pose.Visible;
        mirror.transform.SetPositionAndRotation(pose.Position,facing);
        mirror.transform.localScale=pose.Scale;
        mirror.Skeleton.ScaleX=pose.FlipX?-1:1;
        if(pose.Visible && pose.AnimationId!=0)
        {
            var track=mirror.AnimationState.GetCurrent(0);
            var name=clips[pose.AnimationId];
            if(track?.Animation.Name!=name) track=mirror.AnimationState.SetAnimation(0,name,pose.Loop);
            track.TrackTime=pose.AnimationTime;
            mirror.Update(0);
        }
        PlayerMarkers.Present();
        presented++;
    }

    internal IEnumerator DrainInitialization()
    {
        // Native Start queues HP initialization and YGS.FZXS keeps its renderer for another 100 ms.
        if(actor?.Player==null || !actor.Initialized || actor.Dead) yield break;
        if(actor.Player.CurHP<=0)
            yield return HeroCampTest.Wait("pilot delayed HP",()=>actor.Player.CurHP>0,5);
        yield return new WaitForSecondsRealtime(.2f);
    }

    internal void Stop()
    {
        if(DemoPlay) BattleMusic.Clear();
        if(checkActionsCoroutine!=null)
        {
            Plugin.Instance.StopCoroutine(checkActionsCoroutine);
            checkActionsCoroutine=null;
        }
        RestoreCheckActionSettings();
        if(boundaryTween!=null)
        {
            boundaryTween.onComplete-=PauseSprint;
            boundaryTween=null;
        }
        // Native scale tweens created outside ActorScope aren't in ActorTweenContext.Owners.
        if(actor?.Player)
        {
            if(BreakPilot && actor.Initialized)
            {
                // The final shot can still be animating when the result freezes time.
                actor.Player.PlayerShoot.FZXS(true);
                foreach(var child in actor.Root.GetComponentsInChildren<Transform>(true))
                    if(child!=actor.Player.transform && DG.Tweening.DOTween.Kill(child,complete:false)>0)
                        Plugin.Log.LogInfo("BREAK stopped player tween "+child.name);
            }
            DG.Tweening.DOTween.Kill(actor.Player.transform,complete:false);
        }
        if(WavePilot) StopWave();
        if(ClownpieceBaseline) StopClownpieceBaseline();
        if(DirectDlcTrial) StopDirectDlc();
        else if(AttractionTrial) StopAttraction();
        else if(StageTrial) StopStage();
        else if(TerrainTrial) StopTerrain();
        else if(DropTrial) StopDrop();
        else if(LaserTrial) StopLaser();
        else if(SkillTrial) StopSkill();
        else if(WindTrial) StopWind();
        else if(NaturalTrial)
        {
            if(!room.Host && naturalTarget) Object.Destroy(naturalTarget!.gameObject);
            naturalHooks?.UnpatchSelf();
            if(!room.Host && naturalShotView) Object.Destroy(naturalShotView);
        }
        else if(SummonTrial) StopSummon();
        else if(ContactTrial)
        {
            if(contactRun!=null) Plugin.Instance.StopCoroutine(contactRun);
            contactRun=null;
            foreach(var fixture in contactFixtures) Object.Destroy(fixture);
            contactFixtures.Clear();
        }
        else if(ShapeTrial || BladeTrial) StopShapeTrial();
        else if(ClownpiecePattern) StopClownpiecePattern();
        if(savedLoop is {} loop) PlayerLoop.SetPlayerLoop(loop);
        savedLoop=null;
        pausedSprint=null;
        if(flight) Object.Destroy(flight);
        if(mirror) Object.Destroy(mirror.gameObject);
        PlayerMarkers.ClearBindings();
        poses.Clear();
        peerWalls=null;
        prepared=placed=grounded=false;
        // Leave may follow Done in the same poll. Run still needs both acknowledgements.
        if(Plugin.Instance.LeavingRoom) return;
        done=peerDone=false;
        boundaryArmed=checkingActions=aborted=false;
        pauseUntil=0;
        openAt=opened=firstStep=peerOpened=peerStep=peak=travel=0;
        steps=sent=received=presented=lastRemote=0;
        actionStep=remoteActionStep=lateStateBoundaries=0;
        jumpRequests=sprintRequests=sprintStarts=flightStarts=0;
        jumpPressed=sprintPressed=maxSprintCooldown=0;
    }
}
#endif
