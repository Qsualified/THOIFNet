#if THOIFNET_TEST
using System;
using System.IO;
using Newtonsoft.Json;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool RepeatItems=>WaveMode=="output-repeat" && Plugin.Isolated && Plugin.LoopbackTest;

    private sealed partial class StageRun
    {
        // A personal lifeline keeps the cooperative life number.
        private bool RepeatVictim=>pilot.RepeatItems && !room.Host;
        private int HitLimit=>RepeatVictim?2:Life;
        private int firstRecovery,cutoffAttempts;

        private void VerifyRepeat(int stale,int stages,int clean)
        {
            var p=pilot.actor.Player;
            bool wipe=epoch==1,win=epoch==2;
            int contact=lethalContact-(room.Host?firstStep:playbackStart);
            var report=new {epoch,room.Host,deadlineSends,cutoffAttempts,duplicates,deadlineAborted,
                cutoff,contact,firstRecovery,readyTick,downStep,playbackStart,decisionTick,teamDown,
                survivorReady,Life,PeerLife,stages,endEvents,events,dying,p.Miss,p.NewFumoCD,
                p.CurHP,p.CurExp,p.CurLevel,p.MaxLevel,p.蓬莱之药,pilot.actor.Data.复活次数,
                token=BaseSingleTon<BattleManager>.Instance.GZZY,buff40=p.BuffContainer.BuffDictContainsKey(40),
                CoopSession.Finished,CoopSession.Result};
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"repeat-{epoch}.json"),json);
            Plugin.Log.LogInfo("REPEAT "+json);
            if(stale!=0 || pendingDamage.Count!=0 || invalidEvent || stoppedAt!=0 || commandSent ||
                deadlineAborted!=(epoch==3) || survivorReady!=win || Life!=1 || PeerLife!=1 ||
                CoopSession.Finished!=(epoch!=3) || !deadlineAborted && CoopSession.Result!=CoopText.Get(win?"boss.win":"boss.defeat") ||
                (beforeReward!=null)!=win || endEvents!=(room.Host && win?1:0) || stages!=endEvents ||
                clean!=0 || cleanEvents!=0 || pilot.actor.Dead!=(room.Host || wipe) || PeerDown!=(!room.Host || wipe))
                throw new InvalidOperationException("Incorrect repeated lethal settlement");
            if(room.Host)
            {
                if(deadlineSends!=3 || cutoff<=0 || teamDown!=wipe || wipe && decisionTick<cutoff ||
                    p.CurExp!=(win?5:0) || pilot.actor.Data.复活次数!=0)
                    throw new InvalidOperationException("Incorrect cutoff outcome");
            }
            else if(cutoffAttempts!=3 || duplicates!=(wipe?1:0) || firstRecovery<=34 ||
                p.MaxLevel!=(win?initialMax-2:initialMax) || pilot.actor.Data.复活次数!=(win?2:1) ||
                BaseSingleTon<BattleManager>.Instance.GZZY || events!=(deadlineAborted?4:8) ||
                dying!=(deadlineAborted?1:2) || p.CurHP!=(wipe?0:1) ||
                (deadlineAborted ? cutoff!=0 || contact!=34 : cutoff<=firstRecovery || contact!=cutoff) ||
                win && readyTick<=cutoff)
                throw new InvalidOperationException("Guest repeated damage or cutoff mismatch");
        }
    }
}
#endif
