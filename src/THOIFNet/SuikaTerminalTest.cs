#if THOIFNET_TEST
using System;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool OutputTerminal=>WaveMode=="output-terminal" && Plugin.Isolated && Plugin.LoopbackTest;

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
        private bool clockHeld;
        internal bool RetryReady=>epoch==1 && racingIce && Step-racerBorn>=5;
        private int total,broken,evaded,cleanEvents,timeoutStep,menuStep;
        private float timerAfter;
        private double menuAt;
        private bool continued;

        private void StartGrade()
        {
            var stats=GameManager.StatisticsMgr;
            total=stats.TotalStage1;
            broken=stats.TotalStage2;
            evaded=stats.TotalStage3;
            BaseSingleTon<EventManager>.Instance.RegisterEvent(EventId.StageWuShang,ObserveGrade);
        }

        private void ObserveGrade(object[] args)
        {
            if((Player)args[0]!=pilot.actor.Player) throw new InvalidOperationException("Wrong grade recipient");
            cleanEvents++;
        }

        private void RunTerminal()
        {
            if(!room.Host || endEvents>0) return;
            int age=Step-firstStep;
            if(age>350) throw new TimeoutException($"Terminal stalled {epoch} peer={PeerDown} contact={lethalContact}");
            if(epoch==1 ? age<15 : !PeerDown || age<145) return;
            if(placedRace) return;
            placedRace=true;
            if(epoch>=3) return;
            Boss.Instance.CurHP=.5f;
            SpawnRacer(aimPoint-new Vector2(4,4),-45);
            if(epoch==2) PausePanel.Instance.Show();
        }

        // StartRound has accepted restart and is now tearing down the old epoch.
        internal void RetireRetry()
        {
            if(ice.Count!=1 || Boss.Instance.CurHP!=.5f || CoopSession.Finished || endEvents!=0)
                throw new InvalidOperationException("Retry lost to break");
            AssetUtil.Recycle(racingIce);
            VerifyBoundary(0);
        }

        internal void TickBreakMenu()
        {
            var panel=PausePanel.Instance;
            if(!Plugin.Instance.Paused || !ConsolidationTest.Operable(panel) || continued) return;
            if(menuStep==0)
            {
                menuStep=Step;
                menuAt=Time.realtimeSinceStartupAsDouble;
                // Probe the native setter while the real A75 is still in flight.
                if(room.Host) Boss.Instance.CurHP=0;
            }
            if(Time.timeScale!=0 || Step!=menuStep || endEvents!=0 ||
                room.Host && (Boss.Instance.CurHP!=.5f || ice.Count!=1))
                throw new InvalidOperationException("Break escaped pause");
            if(room.Host && Time.realtimeSinceStartupAsDouble-menuAt>.8)
            {
                continued=true;
                panel.Page1Btns[0].OnClick();
            }
        }

        private void PlaceTerminal(int age)
        {
            armedShot=-1;
            if(age<34 || pilot.actor.Dead || requests.Count!=0 || endEvents!=0) return;
            var p=pilot.actor.Player;
            if(!room.Host) PlaceContact(p,false);
            else if(epoch>=3 && placedRace)
            {
                PlaceContact(p,true);
                if(armedShot<0) return;
                p.CurHP=1;
                Boss.Instance.CurrentDurationTime=1;
            }
        }

        // Exercise both orderings at the actual last survivor's trigger.
        private void AttemptTimeout()
        {
            var boss=Boss.Instance;
            if(!PeerDown || !boss.StageDuration || boss.CurrentDurationTime!=1 || timeoutStep!=0)
                throw new InvalidOperationException("Missed timeout boundary");
            timeoutStep=Step;
            pendingAtBoundary=pendingDamage.Count;
            // Invincible would also make ResolveHitAsync skip death after PlayerDying.
            if(pendingAtBoundary>0)
            {
                clockHeld=true;
                boss.StageDuration=false;
            }
            boss.CurrentDurationTime--;
            timerAfter=boss.CurrentDurationTime;
            Plugin.Log.LogInfo($"TERMINAL epoch={epoch} step={Step} pending={pendingAtBoundary} timer={timerAfter} ends={endEvents}");
        }

        private void VerifyBoundary(int stale)
        {
            var stats=GameManager.StatisticsMgr;
            int stages=stats.TotalStage1-total;
            int breaks=stats.TotalStage2-broken;
            int dodges=stats.TotalStage3-evaded;
            var p=pilot.actor.Player;
            var report=new {epoch,room.Host,Step,racerBorn,iceEnded,menuStep,continued,hitSteps,finisher,
                timeoutStep,lethalContact,pendingAtBoundary,timerAfter,downStep,PeerDown,teamDown,
                stages,breaks,dodges,cleanEvents,endEvents,endHP,endTime,p.StageNoHit,Player.AllStageNoHit,
                Player.AllStageNoKill,p.CurHP,p.CurExp,beforeReward,CoopSession.Finished,CoopSession.Result};
            RecordOutput("terminal", report);
            bool win=epoch is 2 or 3;
            int counted=room.Host && win?1:0;
            if(stages!=counted || endEvents!=counted || cleanEvents!=counted ||
                breaks!=(epoch==2?counted:0) || dodges!=(epoch==3?counted:0) ||
                clockHeld || stale!=0 || ice.Count!=0 || iceEnded!=(room.Host && epoch<=2?1:0) || pendingDamage.Count!=0 ||
                invalidEvent || CoopSession.Finished!=(epoch!=1))
                throw new InvalidOperationException("Terminal grade or cleanup mismatch");
            if(epoch==1) return;
            bool hurt=!room.Host || !win;
            if(pilot.actor.Dead!=hurt || dying!=(hurt?1:0) || (downStep>0)!=hurt || PeerDown!=(room.Host || !win) || p.StageNoHit!=(hurt?0:1) ||
                Player.AllStageNoHit!=(hurt?0:1) || Player.AllStageNoKill!=(epoch==2?0:1) ||
                CoopSession.Result!=CoopText.Get(win?"boss.win":"boss.defeat") ||
                (beforeReward!=null)!=win || !Mathf.Approximately(p.CurExp,(win?5:0)+(epoch==2 && room.Host?.8f:0)))
                throw new InvalidOperationException("Terminal player or result mismatch");
            if(epoch==2 && (menuStep==0 || pilot.pauses!=1 || Plugin.Instance.Paused || finisher!=1 ||
                room.Host && (!continued || hits[0]!=1 || hitSteps[0]<=menuStep)))
                throw new InvalidOperationException("Missing menu boundary");
            if(room.Host && epoch>=3 && (timeoutStep==0 || timeoutStep!=lethalContact ||
                pendingAtBoundary!=(win?0:1) || timerAfter!=(win?0:1) || teamDown==win))
                throw new InvalidOperationException("Wrong timeout winner");
        }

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
            RecordOutput("life", report, detailed: true);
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
