#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal readonly bool StageTrial=Environment.GetEnvironmentVariable("THOIFNET_STAGE_TRIAL")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PATTERN")=="1" && Plugin.Isolated && Plugin.LoopbackTest;
    private static readonly EncounterSelection fullSuika=new(4,false,-1);
    private bool stageSwitchToFull;
    private const byte StageOpened=1, StaleProbe=2, StagePausedSignal=200;
    private Coroutine? stageRun;
    private Exception? stageFailure;
    private Harmony? stageHooks;
    private static MovementPilotTest? stageProbe;
    private static FieldInfo? stageNextState,stageExitState;
    private readonly Dictionary<EventId,Action<object[]>> stageEvents=new();
    private StageEpoch trial=new();

    private sealed class StageEpoch
    {
        internal int hostStageEntrySeq,guestStageSeq,staleStageRejected;
        internal byte peerBarrier;
        internal bool peerPaused;
        internal float guestAward;
        internal readonly List<string> trace=new();
        internal bool clearInv,clearNexting,clearClosing;
        internal int beforeIndex,bulletsAtStageAfter,stageAfterLevel,encounterFlowMaxDepth;
        internal bool pauseAtEnter;
        internal float stageAfterExp,enterAt;
    }

    private static void RequireStage(bool ok,string reason)
    {
        if(!ok) throw new InvalidOperationException("Suika stage trial: "+reason);
    }

    private void CheckStageScene(GameManager gm,BattleManager battle)
    {
        var def=EncounterCatalog.Definition(TargetEncounter);
        var mode=def.Mode(false);
        bool selected=TargetEncounter.Stage>=0
            ? gm.PracticeMode && gm.CurTaskId==333 && gm.CurPracticeStageIndex==TargetEncounter.Stage
            : !gm.PracticeMode && gm.CurTaskId==def.Boss.normalTaskID && gm.CurPracticeStageIndex==0 && gm.CurIndex==0;
        RequireStage(selected && !gm.Challenge && !gm.HeroMode && gm.Cur.level==mode.level &&
            battle._currentLevelId==mode.level && ActorContexts.Actors.Count==0,"unexpected scene for "+TargetEncounter.Stage);
    }

    private IEnumerator RunStageEpochs()
    {
        yield return WaitStage("practice reports",()=>done && peerDone,65);
        if(room.Host) Plugin.Instance.OpenPause();
        yield return WaitStage("local practice pause",()=>room.PracticePaused,8);
        if(!room.Host) Send(Control.StageSync,w=>w.Put(StagePausedSignal));
        else
        {
            yield return WaitStage("both paused",()=>room.PracticePaused && trial.peerPaused,8);
            // CoopPractice.Init skips preview initialization for movement pilots.
            RequireStage(room.Lobby.Encounter.Equals(suikaEncounter),"unexpected practice selection");
            room.Preview=room.Lobby.Encounter;
            room.PreviewEncounter(fullSuika);
            RequireStage(room.Preview.Equals(fullSuika),"full preview rejected");
            stageSwitchToFull=true;
            room.StartPractice();
        }
        yield return WaitStage("practice revoked",()=>!room.InBattle && room.Lobby.Encounter.Equals(fullSuika),8);
        stageSwitchToFull=true;
        Plugin.Log.LogInfo($"PILOT verify stage-switch host={room.Host} target=(4,false,-1) inBattle={room.InBattle}");
        if(room.Host)
        {
            yield return WaitStage("full warmup",()=>room.Lobby.BothReady,40);
            room.Begin();
        }
        yield return WaitStage("full begin",()=>room.Epoch==2,45);
        // Begin clears both Done flags. The guest may receive Done and Begin in one poll.
        if(room.Host)
        {
            yield return WaitStage("stage 4 reports",()=>done && peerDone,105);
            RequireStage(StageOpen(4),"retry outside stage 4");
            room.RequestRestart();
        }
        else yield return WaitStage("stage 4 report",()=>done || room.Epoch==3,105);
        yield return WaitStage("full retry",()=>room.Epoch==3,45);
    }

    private void TickStage()
    {
        if(stageFailure!=null) throw new InvalidOperationException("Stage trial failed",stageFailure);
        if(room.Host && prepared && !done) actor.Player.InvincibleTime=99;
    }

    private IEnumerator WaitStage(string label,Func<bool> ready,float seconds)
    {
        double end=Time.realtimeSinceStartupAsDouble+seconds;
        while(!ready())
        {
            TickStage();
            if(Time.realtimeSinceStartupAsDouble>=end)
                throw new TimeoutException($"Stage trial {room.Epoch} {label}: {string.Join(",",trial.trace)}");
            yield return null;
        }
    }

    private void OpenStage()=>stageRun=Plugin.Instance.StartCoroutine(GuardStage(RunStage()));

    private IEnumerator GuardStage(IEnumerator run)
    {
        var stack=new Stack<IEnumerator>();
        stack.Push(run);
        while(stack.Count>0)
        {
            try
            {
                TickStage();
                var current=stack.Peek();
                if(!current.MoveNext()) { stack.Pop(); continue; }
                if(current.Current is IEnumerator child) { stack.Push(child); continue; }
            }
            catch(Exception ex)
            {
                stageFailure??=ex;
                throw;
            }
            yield return null;
        }
        stageRun=null;
    }

    private IEnumerator StageBarrier(byte id)
    {
        Send(Control.StageSync,w=>w.Put(id));
        return WaitStage("barrier "+id,()=>trial.peerBarrier>=id,8);
    }

    private void SendStage(int seq,float award=0,byte kind=StageOpened)
    {
        Send(Control.StageFlow,w=>{
            w.Put(kind);
            w.Put(seq);
            w.Put(seq-1);
            w.Put(award);
        });
    }

    private void ReceiveStage(Control kind,NetDataReader r)
    {
        int expected=kind==Control.StageSync?1:13;
        Protocol.Require(r,expected);
        if(r.AvailableBytes!=expected) throw new InvalidDataException("Invalid stage payload size");
        if(kind==Control.StageSync)
        {
            byte id=r.GetByte();
            if(id==StagePausedSignal && room.Host && room.Epoch==1 && room.PracticePaused &&
                trial.peerBarrier==1 && !trial.peerPaused) trial.peerPaused=true;
            else
            {
                bool valid=room.Epoch switch {
                    1=>id==1, 2=>id==(trial.peerBarrier==0?2:trial.peerBarrier+1) && id<=4, 3=>id==5, _=>false
                };
                if(!valid || id<=trial.peerBarrier) throw new InvalidDataException("Invalid stage barrier");
                trial.peerBarrier=id;
            }
        }
        else
        {
            if(room.Host) throw new InvalidDataException("Guest sent StageFlow");
            byte flow=r.GetByte();
            int seq=r.GetInt(),index=r.GetInt();
            float award=Protocol.Float(r);
            if(index!=seq-1 || award<0) throw new InvalidDataException("Invalid stage opening");
            ApplyStageFlow(flow,seq,award);
        }
        if(r.AvailableBytes!=0) throw new InvalidDataException("Trailing stage data");
    }

    private void ApplyStageFlow(byte flow,int seq,float award)
    {
        var p=actor.Player;
        if(seq<trial.guestStageSeq)
        {
            if(flow!=StaleProbe || room.Epoch!=2 || seq!=3 || trial.guestStageSeq!=4 ||
                award!=0 || trial.staleStageRejected!=0) throw new InvalidDataException("Unexpected stale stage");
            trial.staleStageRejected++;
            return;
        }
        int next=room.Epoch switch {
            1 or 3 when trial.guestStageSeq==0=>1,
            2 when trial.guestStageSeq==0=>3,
            2 when trial.guestStageSeq==3=>4,
            2 when trial.guestStageSeq==4 && trial.staleStageRejected==1=>5,
            _=>-1
        };
        if(flow!=StageOpened || next<0 || seq!=next || seq<=3 && award!=0)
            throw new InvalidDataException("Unexpected stage sequence "+seq);
        if(seq==3) p.StageNoHit=0;
        if(seq>=4)
        {
            if(seq==4) RequireStage(p.StageNoHit==0 && award>0,"missing independent P2 hit or award");
            var level=p.CurLevel;
            float exp=p.CurExp;
            p.CurExp+=award;
            RequireStage(p.CurLevel>level || Mathf.Approximately(p.CurExp,exp+award*p.ExpRate),"incorrect P2 award");
            trial.guestAward=award;
            p.StageNoHit=1;
        }
        trial.guestStageSeq=seq;
    }

    private static int ActiveStageFireballs()=>
        UnityEngine.Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None).Count(ActiveFireball);

    private void PrepareStage()
    {
        stageProbe=this;
        stageHooks=new Harmony("org.dongfang.thoifnet.stage-trial");
        void Prefix(Type type,string method,string probe)
        {
            stageHooks.Patch(AccessTools.Method(type,method),prefix:new HarmonyMethod(typeof(MovementPilotTest),probe));
        }
        // Movement skips the pause page buttons on both peers. Keep the preview messages.
        Prefix(typeof(CoopPractice),nameof(CoopPractice.Refresh),nameof(AllowStageRefresh));
        if(!room.Host) return;
        // Patch iterator MoveNext instead of the tiny factory methods (which Mono JIT can inline).
        var next=typeof(Boss).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Single(type=>type.Name.StartsWith("<Next>",StringComparison.Ordinal));
        stageNextState=AccessTools.Field(next,"<>1__state");
        Prefix(next,"MoveNext",nameof(StageNext));
        Prefix(typeof(Boss),"ClearAndClose",nameof(StageClear));
        // Update also creates unused Exit enumerators. Only observe initial MoveNext execution.
        var exit=typeof(BossStageBase).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Single(type=>type.Name.StartsWith("<Exit>",StringComparison.Ordinal));
        stageExitState=AccessTools.Field(exit,"<>1__state");
        Prefix(exit,"MoveNext",nameof(StageExit));
        Prefix(typeof(BossPerformanceBase),"StageAfter",nameof(StageAfter));
        Prefix(typeof(BossPerformanceBase),"StageBetween",nameof(StageBetween));
        Prefix(typeof(BossPerformanceBase),"StageBefore",nameof(StageBefore));
        Prefix(typeof(BossStageBase),"Enter",nameof(StageEnter));
        // Run after EncounterFlowScope.Prefix, inside the wrapped iterator itself.
        foreach(var type in GameTypes.All(typeof(BossPerformanceBase).Assembly))
        {
            if(type.DeclaringType==null || !typeof(BossPerformanceBase).IsAssignableFrom(type.DeclaringType)) continue;
            if(!type.Name.StartsWith("<StageAfter_2>",StringComparison.Ordinal) &&
                !type.Name.StartsWith("<StageBefore_3>",StringComparison.Ordinal)) continue;
            stageHooks.Patch(AccessTools.Method(type,"MoveNext"),
                prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(SampleStageDepth)){priority=Priority.Last});
        }
        var events=BaseSingleTon<EventManager>.Instance;
        foreach(var id in new[]{EventId.StageEnd,EventId.StageEndNotLast,EventId.StageEnd3,EventId.StageEnd4,
            EventId.StageJiPo,EventId.StageJiPoWuShang,EventId.StageNotJiPo})
        {
            Action<object[]> record=_=>trial.trace.Add(id.ToString());
            events.RegisterEvent(id,record);
            stageEvents.Add(id,record);
        }
    }

    private static bool AllowStageRefresh()=>stageProbe?.StageTrial!=true;
    private static void StageNext(object __instance)
    {
        if(stageNextState?.GetValue(__instance) is not 0) return;
        stageProbe!.trial.trace.Add("Boss.Next");
    }
    private static void StageClear(Boss __instance)
    {
        var t=stageProbe!.trial;
        t.trace.Add("ClearAndClose");
        t.clearInv=__instance.Inv;
        t.clearNexting=__instance.Nexting;
        t.clearClosing=__instance.Closing;
    }
    private static void StageExit(object __instance)
    {
        if(stageExitState?.GetValue(__instance) is not 0) return;
        stageProbe!.trial.trace.Add("Stage.Exit");
    }
    private static void SampleStageDepth()
    {
        var t=stageProbe!.trial;
        t.encounterFlowMaxDepth=Math.Max(t.encounterFlowMaxDepth,EncounterFlow.Depth);
    }
    private static void StageAfter()
    {
        var t=stageProbe!.trial;
        t.trace.Add("StageAfter");
        t.stageAfterExp=Player.Instance.CurExp;
        t.stageAfterLevel=Player.Instance.CurLevel;
        t.bulletsAtStageAfter=ActiveStageFireballs();
        SampleStageDepth();
    }
    private static void StageBetween()=>stageProbe!.trial.trace.Add("StageBetween");
    private static void StageBefore()
    {
        var t=stageProbe!.trial;
        t.trace.Add("StageBefore");
        t.beforeIndex=Boss.Instance.CurrentStageIndex;
        SampleStageDepth();
    }
    private static void StageEnter()
    {
        var t=stageProbe!.trial;
        t.trace.Add("Stage.Enter");
        t.hostStageEntrySeq++;
        if(Boss.Instance.CurrentStageIndex==3)
        {
            t.enterAt=Time.time;
            t.pauseAtEnter=Player.CanOpenPause;
        }
    }

    private static bool StageOpen(int index)
    {
        var boss=Boss.Instance;
        return boss!=null && boss.CurrentStageIndex==index && !boss.Nexting && !boss.Closing && boss.StageDuration;
    }

    private static bool StageActive(int index)=>StageOpen(index) && !Boss.Instance.Inv;

    private IEnumerator StartStageArena()
    {
        var p=actor.Player;
        p.InvincibleTime=99;
        var mask=UIMgr.Instance.SceneMask;
        mask.color=Color.clear;
        mask.gameObject.SetActive(true);
        EncounterArenaEntry.StartPractice();
        yield return WaitStage("Suika intro Player.Free",()=>StageActive(0) &&
            Player.CurrentState.State==State.Normal && !p.禁止移动 && Player.PlayerCantOprate<=0 && p.CantOparate<=0,25);
        p.InvincibleTime=99;
        var gm=BaseMonoSingleTon<GameManager>.Instance;
        int count=Boss.Instance.Stages.Count;
        RequireStage(trial.hostStageEntrySeq==1 && (room.Epoch==1
            ? gm.PracticeMode && gm.CurTaskId==333 && count==1
            : !gm.PracticeMode && gm.CurTaskId==EncounterCatalog.Definition(fullSuika).Boss.normalTaskID && count>=5),
            $"opening count={count} seq={trial.hostStageEntrySeq}");
    }

    private IEnumerator RunStage()
    {
        if(room.Host) yield return StartStageArena();
        if(room.Epoch==2) yield return FullStageTransitions();
        else
        {
            bool practice=room.Epoch==1;
            int fireballs=0;
            if(room.Host)
            {
                if(practice) yield return WaitStage("practice fireballs",()=>(fireballs=ActiveStageFireballs())>0,12);
                SendStage(1);
            }
            else yield return WaitStage("first stage",()=>trial.guestStageSeq==1,45);
            RequireStage(trial.staleStageRejected==0 && EncounterFlow.Depth==0 && !EncounterFlow.Frozen,
                "dirty opening state");
            yield return StageBarrier(practice?(byte)1:(byte)5);
            if(practice)
                Plugin.Log.LogInfo($"PILOT verify stage-epoch1 host={room.Host} practiceMode={BaseMonoSingleTon<GameManager>.Instance.PracticeMode} "+
                    $"stages={(room.Host?Boss.Instance.Stages.Count:0)} curIdx=0 seq={StageSequence} fireballs={fireballs}");
            else
            {
                Plugin.Log.LogInfo($"PILOT verify stage-retry host={room.Host} epoch={room.Epoch} curIdx=0 seq={StageSequence} "+
                    $"flowDepth={EncounterFlow.Depth} flowFrozen={EncounterFlow.Frozen} staleRejected={trial.staleStageRejected}");
                Plugin.Log.LogInfo($"PILOT verify stage-done host={room.Host} ok=True");
            }
        }
        Send(Control.Done);
        done=true;
    }

    private int StageSequence=>room.Host?trial.hostStageEntrySeq:trial.guestStageSeq;

    private IEnumerator FullStageTransitions()
    {
        var p=actor.Player;
        if(room.Host)
        {
            for(int index=1;index<=2;index++)
            {
                var boss=Boss.Instance;
                RequireStage(StageActive(index-1),"inactive fast advance source");
                p.InvincibleTime=99;
                if(boss.InvincibleStage) boss.EnterNextStage();
                else
                {
                    p.Target=null;
                    boss.CurHP=0;
                }
                yield return WaitStage("fast advance "+index,()=>StageActive(index),15);
                RequireStage(StageSequence==index+1,"fast advance entry count");
                Plugin.Log.LogInfo($"PILOT verify stage-advance curIdx={index} seq={StageSequence}");
            }
            yield return WaitStage("stage 2 fireballs",()=>StageActive(2) && ActiveStageFireballs()>0,12);
            SendStage(3);
        }
        else yield return WaitStage("stage 2 open",()=>StageSequence==3,75);
        RequireStage(p.StageNoHit==(room.Host?1:0),"independent no-hit flags");
        yield return StageBarrier(2);

        if(room.Host)
        {
            yield return WaitStage("live JiPo target",()=>StageActive(2) && ActiveStageFireballs()>0,12);
            yield return StageJipo();
        }
        else
        {
            yield return WaitStage("stage 3 and stale probe",()=>StageSequence==4 && trial.staleStageRejected==1,32);
            RequireStage(p.StageNoHit==1,"P2 stage reset");
        }
        yield return StageBarrier(3);
        Plugin.Log.LogInfo($"PILOT verify stage-jipo host={room.Host} seq={StageSequence} curIdx=3 "+
            $"awardExp={(room.Host?Boss.Instance.Stages[2].AwardExp:trial.guestAward)} p1NoHitWuShang={trial.trace.Contains("StageJiPoWuShang")} "+
            $"bulletsAfter={trial.bulletsAtStageAfter} flowMaxDepth={trial.encounterFlowMaxDepth} canPause={Player.CanOpenPause} "+
            $"staleRejected={trial.staleStageRejected} trace={string.Join(",",trial.trace)}");

        int delta=0;
        if(room.Host)
        {
            RequireStage(StageOpen(3),"inactive timeout source");
            trial.trace.Clear();
            var stats=GameManager.StatisticsMgr;
            int total=stats.TotalStage1,evaded=stats.TotalStage3;
            Boss.Instance.EnterNextStage();
            yield return WaitStage("timeout",()=>StageOpen(4),15);
            CheckStageTrace(false);
            delta=stats.TotalStage3-evaded;
            RequireStage(stats.TotalStage1==total+1,"timeout statistics");
            SendStage(5,Boss.Instance.Stages[3].AwardExp);
        }
        else yield return WaitStage("stage 4 open",()=>StageSequence==5,20);
        yield return StageBarrier(4);
        Plugin.Log.LogInfo($"PILOT verify stage-timeout host={room.Host} seq={StageSequence} curIdx=4 "+
            $"totalStage3Delta={delta} trace={string.Join(",",trial.trace)}");
    }

    private IEnumerator StageJipo()
    {
        var p=actor.Player;
        var boss=Boss.Instance;
        var stats=GameManager.StatisticsMgr;
        float before=p.CurExp,award=boss.Stages[2].AwardExp;
        int level=p.CurLevel,total=stats.TotalStage1,broken=stats.TotalStage2;
        trial.trace.Clear();
        trial.encounterFlowMaxDepth=0;
        Player.CanOpenPause=false;
        RequireStage(p.StageNoHit==1,"JiPo preconditions");
        p.Target=null;
        boss.CurHP=0;
        yield return WaitStage("JiPo and pause restoration",()=>StageActive(3) && Player.CanOpenPause,15);
        RequireStage(!trial.pauseAtEnter && Time.time-trial.enterAt>=.85f,"pause permission was not delayed after stage entry");
        CheckStageTrace(true);
        RequireStage(stats.TotalStage1==total+1 && stats.TotalStage2==broken+1,"JiPo statistics");
        RequireStage(trial.clearInv && trial.clearNexting && trial.clearClosing,"ClearAndClose flags");
        RequireStage(trial.stageAfterLevel>level || Mathf.Approximately(trial.stageAfterExp,before+award*p.ExpRate),
            "incorrect P1 award at StageAfter");
        RequireStage(trial.bulletsAtStageAfter==0,"stage 2 bullets survived exit");
        RequireStage(trial.encounterFlowMaxDepth>0 && EncounterFlow.Depth==0,"EncounterFlow scope");
        RequireStage(p.StageNoHit==1 && Player.CanOpenPause,"stage 3 player reset");
        SendStage(4,award);
        SendStage(3,0,StaleProbe);
    }

    private void CheckStageTrace(bool jipo)
    {
        int index=jipo?3:4;
        var expected=new List<string>();
        if(jipo) expected.Add("StageJiPoWuShang");
        expected.AddRange(new[]{"StageEnd","StageEndNotLast","StageEnd"+index,jipo?"StageJiPo":"StageNotJiPo",
            "Boss.Next","ClearAndClose","Stage.Exit","StageAfter","StageBetween","StageBefore","Stage.Enter"});
        int matched=0;
        foreach(string entry in trial.trace)
        {
            if(entry!=expected[matched]) continue;
            matched++;
            if(matched==expected.Count) break;
        }
        RequireStage(matched==expected.Count && trial.beforeIndex==index && StageSequence==index+1,
            $"transition to {index} seq={StageSequence} before={trial.beforeIndex} trace={string.Join(",",trial.trace)}");
    }

    private void StopStage()
    {
        if(stageRun!=null) Plugin.Instance.StopCoroutine(stageRun);
        stageRun=null;
        foreach(var pair in stageEvents)
        {
            try { BaseSingleTon<EventManager>.Instance.UnRegisterEvent(pair.Key,pair.Value); }
            catch(Exception ex) { Plugin.Log.LogWarning($"Stage listener {pair.Key}: {ex}"); }
        }
        stageEvents.Clear();
        stageHooks?.UnpatchSelf();
        stageHooks=null;
        stageProbe=null;
        trial=new();
        stageFailure=null;
        GameInput.Apply(new GameInput { MouseAim=true });
    }
}
#endif
