#if THOIFNET_TEST
using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool OutputTerminal=>WaveMode=="output-terminal" && Plugin.Isolated && Plugin.LoopbackTest;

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
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"terminal-{epoch}.json"),json);
            Plugin.Log.LogInfo("TERMINAL "+json);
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
    }
}
#endif
