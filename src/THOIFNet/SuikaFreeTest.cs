#if THOIFNET_TEST
using System;
using System.IO;
using Newtonsoft.Json;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool FreeTrial=>TraceTrial || WaveMode=="output-free" && Plugin.Isolated && Plugin.LoopbackTest;

    private sealed partial class StageRun
    {
        private bool FreeGuest=>pilot.FreeTrial && !room.Host;
        private int LostRequests=>epoch switch {2=>2,3=>5,_=>1};
        private int LostReceipts=>epoch switch {1=>1,2=>2,3=>0,_=>3};
        private int damageThrough,unnumberedHits,lastAccepted,blockedHits;
        private bool proofClosed;

        private void VerifyFree(int stale,int stages,int clean)
        {
            var p=pilot.actor.Player;
            bool win=epoch<=2;
            int sends=epoch==1?4:5;
            var report=new {epoch,room.Host,LostRequests,LostReceipts,deadlineSends,cutoffAttempts,
                receipts,duplicates,deadlineAborted,cutoff,damageThrough,proofClosed,readyTick,
                unnumberedHits,lastAccepted,blockedHits,lateContact,eligible,requests,damageSteps,
                expirySteps,starts,resolved,deductions,downStep,PeerDown,survivorReady,
                endEvents,stages,p.CurHP,p.CurExp,CoopSession.Finished,CoopSession.Result};
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"free-{epoch}.json"),json);
            Plugin.Log.LogInfo("FREE "+json);
            if(stale!=0 || pendingDamage.Count!=0 || invalidEvent || stoppedAt!=0 ||
                commandSent || teamDown || pilot.actor.Dead!=room.Host || PeerDown==room.Host ||
                deadlineAborted==win || CoopSession.Finished!=win || (beforeReward!=null)!=win ||
                win && CoopSession.Result!=CoopText.Get("boss.win") || p.CurExp!=(win?5:0) ||
                endEvents!=(room.Host && win?1:0) || stages!=endEvents || clean!=0 || cleanEvents!=0)
                throw new InvalidOperationException("Unexpected free contact result");
            if(room.Host)
            {
                if(cutoff<=0 || deadlineSends!=sends || receipts!=LostReceipts+(win?1:0) ||
                    survivorReady!=win || remaining!=(win?0:1))
                    throw new InvalidOperationException("Wrong deadline recovery");
                return;
            }
            if(cutoffAttempts!=sends || duplicates!=Math.Max(0,sends-LostRequests-1) ||
                !proofClosed || damageThrough<=0 || cutoff!=(epoch==3?0:damageThrough) ||
                survivorReady!=(epoch!=3) || survivorReady && readyTick<cutoff ||
                unnumberedHits==0 || losses==0 || p.CurHP!=pilot.health-losses || deductions!=losses ||
                eligible!=starts+blockedHits || lastAccepted>damageThrough ||
                blockedHits>0 && lateContact<=damageThrough || epoch==3 && blockedHits==0)
                throw new InvalidOperationException("Incomplete free collision or deadline evidence");
        }
    }
}
#endif
