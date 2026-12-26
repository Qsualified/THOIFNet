#if THOIFNET_TEST
using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    // Once both reports are complete Open closes. Only the existing host retry
    // after the two Done messages can start another round in this fixture.
    internal bool RejectTerminal(Message kind,bool remote)
    {
        if(!OutputLife || !Open || stage!.endTime<=0) return false;
        if(kind==Message.PauseRequest)
        {
            if(remote) stage.remotePauses++;
            else stage.localPauses++;
        }
        else
        {
            if(remote) stage.remoteRetries++;
            else stage.localRetries++;
        }
        return true;
    }

    private sealed partial class StageRun
    {
        internal int localPauses,localRetries,remotePauses,remoteRetries;
        private int contactLife;
        private float retiredCredit;

        private void ProbeTerminal()
        {
            Plugin.Instance.OpenPause();
            room.RequestRestart();
            if(!room.Host)
            {
                // Exercise the host receive gates too, as if these intents had
                // already left the guest before it saw the stage break.
                room.RequestPause(true);
                pilot.room.Send(Message.RestartRequest,w=>w.Put(epoch));
            }
            Plugin.Log.LogInfo($"LIFE terminal epoch={epoch} step={Step} finished={CoopSession.Finished}");
        }

        private void VerifyTerminal(int stale)
        {
            var p=pilot.actor.Player;
            var plugin=Plugin.Instance;
            var report=new {epoch,room.Host,localPauses,localRetries,remotePauses,remoteRetries,
                launchStep,downStep,peerDownStep,restoredStep,Life,PeerLife,downSeconds,remoteWait,
                pauseStart,pauseEnd,heldAtExpiry,oldHitStep,oldCreditStep,retiredCredit,receivedExp,
                contestStep,finisher,endEvents,endTime,stale,damage,experience,hits,credits=credited.Count,
                localIce,guestIce,iceEnded,sameFrame,viewEnds,activeViews=views.Count,awardExp,beforeReward,
                p.CurHP,p.CurExp,plugin.Paused,plugin.GuestWantsPause,plugin.RemotePausePending,CoopSession.Result};
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"life-{epoch}.json"),json);
            Plugin.Log.LogInfo("LIFE report "+json);
            int remote=room.Host?1:0;
            if(room.Epoch!=epoch || localPauses!=1 || localRetries!=1 || remotePauses!=remote || remoteRetries!=remote ||
                plugin.Paused || plugin.GuestWantsPause || plugin.RemotePausePending || !CoopSession.Finished ||
                CoopSession.Result!=CoopText.Get("boss.win") || awardExp!=5 || beforeReward==null)
                throw new InvalidOperationException("Terminal requests escaped or were not exercised");
            if(epoch==1) return;
            if(!heldAtExpiry || pauseEnd<CoopSession.ReviveDelay || finisher!=2 || stale!=0 || pendingDamage.Count!=0 ||
                invalidEvent || pilot.actor.Dead || PeerDown || Player.AllStageNoKill!=0 ||
                (room.Host ? !peerRestored || PeerLife!=2 || peerDownStep<=0 || oldHitStep<=peerDownStep ||
                    contestStep<=oldHitStep || endEvents!=1 || hits[1]!=2 || guestIce!=2 || iceEnded!=2 || ice.Count!=0 ||
                    !Mathf.Approximately(damage[1],1.5f) || p.CurExp!=5 :
                    !handshake || Life!=2 || dying!=1 || launchStep>=downStep || restoredStep<=downStep ||
                    oldCreditStep<=restoredStep || localIce!=2 || sameFrame!=2 || viewEnds!=2 || views.Count!=0 ||
                    credited.Count!=1 || !Mathf.Approximately(receivedExp,.8f) || !Mathf.Approximately(p.CurExp,5.8f)))
                throw new InvalidOperationException("Incomplete cross-life shot or settlement");
        }
    }
}
#endif
