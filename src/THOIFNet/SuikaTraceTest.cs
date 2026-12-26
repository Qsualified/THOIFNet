#if THOIFNET_TEST
using System;
using System.IO;
using LiteNetLib.Utils;
using Newtonsoft.Json;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool TraceTrial=>Play || WaveMode=="output-trace" && Plugin.Isolated && Plugin.LoopbackTest;

    private sealed partial class StageRun
    {
        private int omitted,abandoned,peerThrough;
        private string? traceFailure;

        // A later proof cannot authorize a missing physics step. Return the views
        // without reporting them as ordinary ends, and wait for ordered cleanup.
        private void StopTrace(string reason)
        {
            traceFailure=reason;
            DisableContacts(Step-playbackStart,confirmed);
            abandoned=local.Count;
            foreach(var shot in local.Values) pool!.Release(shot.View);
            local.Clear();
            pilot.Send(Control.TraceStopped,w=>w.Put(confirmed));
            Plugin.Log.LogInfo($"TRACE stop {reason} through={confirmed} at={stoppedAt} released={abandoned}");
        }

        internal void AbortTrace(NetDataReader r)
        {
            Protocol.Require(r,4);
            peerThrough=r.GetInt();
            if(peerThrough<0 || peerThrough>Step-firstStep || closed || CoopSession.Finished)
                throw new InvalidDataException("Invalid trace stop");
            deadlineAborted=true;
        }

        private void VerifyTrace(int stale,int stages,int clean)
        {
            var p=pilot.actor.Player;
            bool wipe=epoch==3;
            int through=room.Host?peerThrough:stopThrough;
            var report=new {epoch,room.Host,omitted,through,traceFailure,stoppedAt,abandoned,disabled,
                entriesAtStop,contactsSeen=trace.Count,confirmed,damageThrough,lastAccepted,deadlineAborted,
                losses,damageSteps,expirySteps,starts,resolved,deductions,dying,downStep,firstStep,playbackStart,
                PeerDown,teamDown,decisionTick,clearCount,endEvents,stages,p.CurHP,p.CurExp,
                CoopSession.Finished,CoopSession.Result};
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"trace-{epoch}.json"),json);
            Plugin.Log.LogInfo("TRACE "+json);
            if(stale!=0 || invalidEvent || stoppedAt>0 && entriesAtStop!=trace.Count ||
                pendingDamage.Count!=0 || deadlineAborted==wipe || CoopSession.Finished!=wipe ||
                pilot.actor.Dead!=wipe || PeerDown!=wipe || teamDown!=(room.Host && wipe) ||
                (downStep>0)!=wipe || dying!=(wipe?1:0) || commandSent || survivorReady ||
                endEvents!=0 || beforeReward!=null || stages!=0 || clean!=0 || cleanEvents!=0 ||
                p.CurExp!=0 || p.CurHP!=pilot.health-losses || losses!=deductions || losses!=resolved)
                throw new InvalidOperationException("Unexpected trace or damage outcome");
            if(wipe)
            {
                if(omitted!=0 || abandoned!=0 || stoppedAt!=0 || losses!=6 || clearCount==0 ||
                    CoopSession.Result!=CoopText.Get("boss.defeat") || room.Host && decisionTick<downStep-firstStep)
                    throw new InvalidOperationException("Incomplete free wipe");
                return;
            }
            if(through!=(epoch==1?35:177) || clearCount==0 ||
                (room.Host ? omitted<1 || epoch==1 && omitted!=1 :
                    traceFailure==null || disabled==0 || abandoned==0 || confirmed!=through ||
                    lastAccepted>through || losses!=(epoch==1?0:1) || samples>=expectedSamples))
                throw new InvalidOperationException("Missing fail-closed trace evidence");
        }
    }
}
#endif
