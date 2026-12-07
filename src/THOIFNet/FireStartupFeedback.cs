using System;
using HarmonyLib;
using UnityEngine;
using Stopwatch=System.Diagnostics.Stopwatch;

namespace THOIFNet;

internal sealed class FireStartupFeedback
{
    private readonly FireStartupLedger ledger=new();
    private readonly Action<int> ended;
    private readonly FrameHistogram[] feedback={new(),new()};
    private readonly FrameHistogram[] confirmation={new(),new(),new()};
    private Metric cleanup;
    private uint current;
    private GameInput aim;
    private double firstFrame,cleanupRequestedAt;
    internal bool RetainConfirmedParticles {get;private set;}
    private int presented,sounds,rejectedPreviews,cancelledPreviews,timedOut,repeatsSuppressed,capacityMisses;
    private byte capabilities;
    internal static bool Enabled=true;
    internal bool DefaultWeapon=>(capabilities&Protocol.DefaultFireFlag)!=0;
    internal bool Eligible=>(capabilities&Protocol.FireEligibleFlag)!=0;
    private static double Now=>Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;

    internal FireStartupFeedback()=>ended=Ended;

    internal void Capabilities(byte value)
    {
        capabilities=value;
        if(!Eligible) Tick(true);
    }

    internal void Capture(uint edge,GameInput input,bool blocked)
    {
        if(!DefaultWeapon) return;
        if(!ledger.Begin(edge,Now,Enabled,Eligible && !blocked)) {capacityMisses++;return;}
        current=edge;aim=input;firstFrame=0;
    }

    internal bool Frame(bool canRender,out GameInput input,out float age)
    {
        input=aim;
        double now=Now;
        age=firstFrame==0?0:(float)(now-firstFrame);
        if(current==0) return false;
        if(!canRender) {Tick(true);return false;}
        var index=ledger.Find(current);
        ref var entry=ref ledger.At(index);
        if(age>=.20f)
        {
            Stop(entry.State==FireStartupState.Confirmed);
            return false;
        }
        return ledger.CanPresent(index) && (entry.Presented || now-entry.Sampled<FireStartupLedger.Timeout);
    }

    internal void Rendered()
    {
        int index=ledger.Find(current);
        if(index<0 || !ledger.Present(index,Now)) return;
        firstFrame=Now;
        presented++;
#if THOIFNET_TEST
        FireStartupTest.Rendered(current);
#endif
        // A8 is the default emitter's one-shot firing cue. The guest never runs the emitter.
        var sound=AudioMgr.PlaySound(EnumBind.PlayerShoot,gp:true);
        if(sound!=null) sounds++;
#if THOIFNET_TEST
        FireStartupTest.Audio(sound);
#endif
        ref var entry=ref ledger.At(index);
        if(entry.State==FireStartupState.Confirmed) RecordFeedback(entry);
    }

    internal void Resolve(ActionResult result)
    {
        if(result.Button!=InputHolds.Shoot) return;
        double now=Now;
        ledger.Tick(now,false,ended);
        int index=ledger.Find(result.Edge);
        if(index<0) return;
        if(result.Version==2)
        {
            if(result.Status==ActionStatus.Cancelled && result.Edge==current) Stop();
            return;
        }
        ref var entry=ref ledger.At(index);
        if(entry.AuthorityObserved)
        {
            if(result.Status==ActionStatus.Accepted && entry.Presented) repeatsSuppressed++;
            return;
        }
        entry.AuthorityObserved=true;
        var confirmMs=(float)((now-entry.Sampled)*1000);
        switch(result.Status)
        {
            case ActionStatus.Accepted when result.Mode==ActionMode.DefaultShoot:confirmation[0].Record(confirmMs);break;
            case ActionStatus.Rejected:confirmation[1].Record(confirmMs);break;
            case ActionStatus.Expired:confirmation[2].Record(confirmMs);break;
        }
        if(!ledger.Resolve(index,result,now)) return;
        if(entry.State==FireStartupState.Confirmed)
        {
            if(entry.Presented) {repeatsSuppressed++;RecordFeedback(entry);}
        }
        else Ended(index);
    }

    private void RecordFeedback(FireStartupLedger.Entry entry)
    {
        feedback[entry.Enabled?1:0].Record((float)entry.FeedbackMs);
#if THOIFNET_TEST
        FireStartupTest.Feedback(entry.Edge,entry.FeedbackMs);
#endif
    }

    private void Ended(int index)
    {
        ref var entry=ref ledger.At(index);
        if(entry.State==FireStartupState.LocalTimedOut) timedOut++;
        if(entry.Presented)
        {
            if(entry.State==FireStartupState.Rejected) rejectedPreviews++;
            else cancelledPreviews++;
        }
        if(entry.Edge==current) Stop();
    }

    internal void Tick(bool blocked)
    {
        if(blocked) RetainConfirmedParticles=false;
        ledger.Tick(Now,blocked,ended);
        if(current==0) return;
        var index=ledger.Find(current);
        if(blocked || index<0) Stop();
        else if(firstFrame!=0 && Now-firstFrame>=.20)
            Stop(ledger.At(index).State==FireStartupState.Confirmed);
    }

    private void Stop(bool retainConfirmedParticles=false)
    {
        if(firstFrame!=0)
        {
            cleanupRequestedAt=Now;
            RetainConfirmedParticles=retainConfirmedParticles;
        }
        current=0;aim=default;firstFrame=0;
    }

    internal void ClearedVisual()
    {
        if(cleanupRequestedAt==0) return;
        cleanup.Record((float)((Now-cleanupRequestedAt)*1000));
        cleanupRequestedAt=0;
        RetainConfirmedParticles=false;
    }

    internal void Clear()
    {
        Tick(true);ledger.Clear();capabilities=0;
    }

    internal object Report=>new {
        Enabled,Pending=ledger.Pending,Active=current!=0 && firstFrame!=0,Presented=presented,Sounds=sounds,
        LocalFeedbackMs=new {Disabled=feedback[0].Report,Enabled=feedback[1].Report},
        ActionConfirmMs=new {Accepted=confirmation[0].Report,Rejected=confirmation[1].Report,Expired=confirmation[2].Report},
        RejectedPreviews=rejectedPreviews,CancelledPreviews=cancelledPreviews,LocalTimedOut=timedOut,
        RepeatsSuppressed=repeatsSuppressed,CapacityMisses=capacityMisses,CleanupMs=cleanup.Report
    };
}

internal static class DefaultFireRules
{
    internal static bool Equipped(Player player)=>player.PlayerShoot.CurLevel==EnumAttackType.Default &&
        player.PlayerShoot.FukaEmitter.Count==0 && player.ExtraEmitter_A==0;

    internal static bool Eligible(CoopActor actor)=>!actor.Dead && actor.Ready &&
        !CoopSession.Starting && !CoopSession.Finished && !Plugin.Instance.Paused && Time.timeScale>0 &&
        !RoundPresentation.Blocked && CoopSession.Hero?.Camp.Blocks(2)!=true &&
        !BaseSingleTon<BattleManager>.Instance.IsIntermission && !actor.Player.m_Hiting &&
        Player.CanShoot && Player.CanLevelShoot && !Player.IsPerformancing &&
        Player.PlayerCantOprate<=0 && actor.Player.CantOparate<=0;
}

[HarmonyPatch(typeof(PlayerShoot),nameof(PlayerShoot.OnUpdate))]
internal static class DefaultFireDecision
{
    private static void Postfix()
    {
        if(CoopSession.Active && CoopSession.Host && ActorContexts.Current?.Id==2)
            NetworkSession.Instance!.RejectUnstartedDefaultFire();
    }
}
