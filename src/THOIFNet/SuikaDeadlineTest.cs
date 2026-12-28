#if THOIFNET_TEST
using System;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool ItemTrial=>RepeatItems || WaveMode=="output-items" && Plugin.Isolated && Plugin.LoopbackTest;
    private static readonly LoadoutSelection lifelines=new(new[]{114,129,-1,-1,-1},new[]{-1,-1,-1,-1});
    internal bool GuestDeadline=>FreeTrial || ItemTrial || WaveMode=="output-deadline" && Plugin.Isolated && Plugin.LoopbackTest;

    internal bool RepeatItems=>WaveMode=="output-repeat" && Plugin.Isolated && Plugin.LoopbackTest;

    private sealed partial class StageRun
    {
        private bool ShieldTrial=>!pilot.ItemTrial && pilot.GuestDeadline && !room.Host && epoch==2;
        private bool DrugTrial=>pilot.GuestDeadline && !room.Host && (pilot.ItemTrial?epoch==2:epoch==3);
        private static readonly AccessTools.FieldRef<Boss,float> countdown=
            AccessTools.FieldRefAccess<Boss,float>("m_CountDownTime");
        private int lastSecond,lateContact,initialMax,revivalsBefore,readyTick;
        private bool sawRevival;
        private float recoveryExp;

        // LateUpdate sees the native Boss.Update accumulator reset after the last
        // physics proof for this frame. Hold only the irreversible final setter.
        internal void ObserveCountdown()
        {
            if(batches==0 || closed || cutoff!=0 || CoopSession.Finished) return;
            var boss=Boss.Instance;
            if(lastSecond==0)
            {
                if(!pilot.TraceTrial && (epoch<4 || pilot.FreeTrial) && downStep>0 && Step-firstStep>=(pilot.FreeTrial?315:pilot.RepeatItems?265:145)) boss.CurrentDurationTime=1;
                if(boss.CurrentDurationTime!=1) return;
                if(!boss.StageDuration || downStep==0) throw new InvalidOperationException("Missing last survivor");
                lastSecond=Step-firstStep;
                boss.StageDuration=false;
                return;
            }
            if(countdown(boss)!=0) return;
            cutoff=Step-firstStep;
            SendDeadline();
            Plugin.Log.LogInfo($"DEADLINE epoch={epoch} last={lastSecond} cutoff={cutoff} down={downStep-firstStep}");
        }

        private void PlaceDeadline(int age)
        {
            armedShot=-1;
            if(FreeGuest || pilot.actor.Dead || requests.Count>=HitLimit) return;
            var p=pilot.actor.Player;
            if(room.Host)
            {
                if(epoch<4 || pilot.FreeTrial)
                {
                    if(age>=34) PlaceContact(p,false);
                    return;
                }
                if(Boss.Instance.CurrentDurationTime>5) return;
            }
            else if(RepeatVictim && requests.Count==0)
            {
                if(age==34)
                {
                    initialMax=p.MaxLevel;
                    revivalsBefore=pilot.actor.Data.复活次数;
                    PlaceContact(p,false);
                }
                return;
            }
            else if(!PeerDown || cutoff==0 || age!=cutoff+(!pilot.ItemTrial && epoch==1?1:0)) return;
            PlaceContact(p,true);
            if(armedShot<0) throw new InvalidOperationException($"Missing deadline fireball at {age}");
            if(RepeatVictim)
            {
                if(firstRecovery==0 || p.CurHP!=1 || p.Invincible || BaseSingleTon<BattleManager>.Instance.GZZY)
                    throw new InvalidOperationException("Second hit before protection expired");
                return;
            }
            p.CurHP=1;
            if(room.Host) return;
            initialMax=p.MaxLevel;
            revivalsBefore=pilot.actor.Data.复活次数;
            if(ShieldTrial) p.Fumo=1;
            if(DrugTrial) p.蓬莱之药=1;
        }

        private bool GuestSurvived()
        {
            var p=pilot.actor.Player;
            if((DrugTrial || pilot.ItemTrial) && p.复活中)
            {
                sawRevival=true;
                return false;
            }
            if(FreeGuest)
            {
                if(cutoff!=damageThrough || !proofClosed)
                    throw new InvalidOperationException("Survival without final damage proof");
            }
            else if(RepeatVictim)
            {
                if(!DrugTrial || !sawRevival || dying!=2 || p.复活中 || p.Die || !p.Invincible ||
                    p.CurHP!=1 || p.MaxLevel!=initialMax-2 || pilot.actor.Data.复活次数!=revivalsBefore+2)
                    throw new InvalidOperationException("Second lifeline did not complete");
            }
            else if(pilot.ItemTrial) CheckItemRecovery();
            else if(epoch!=1 && (lethalContact-playbackStart!=cutoff || p.CurHP!=1 || !p.Invincible ||
                ShieldTrial && (events!=2 || p.Fumo>0 || dying!=0) ||
                DrugTrial && (!sawRevival || p.MaxLevel!=initialMax-2 || pilot.actor.Data.复活次数!=revivalsBefore+1 ||
                    !Player.Rigidbody2D.simulated || p.Die || dying!=1) || epoch==4))
                throw new InvalidOperationException($"Unresolved deadline epoch={epoch} contact={lethalContact-playbackStart} cutoff={cutoff} HP={p.CurHP} events={events} shield={p.Fumo} revived={sawRevival} max={p.MaxLevel}/{initialMax}");
            readyTick=Step-playbackStart;
            return true;
        }

        private int deadlineSends,receipts;
        private double receiptDeadline;
        private bool deadlineAborted;

        private void SendDeadline()
        {
            // Allow the original resurrection sequence before asking for a replay.
            deadlineSends++;
            if(deadlineSends==1 || deadlineSends>3 || !pilot.RepeatItems && !pilot.FreeTrial)
                receiptDeadline=Time.realtimeSinceStartupAsDouble+(deadlineSends==1?2.5:.5);
            pilot.Send(Control.Cutoff,w=>{w.Put(Life);w.Put(cutoff);});
        }

        private void SendSurvivor()
        {
            pilot.Send(Control.SurvivorReady,w=>{
                w.Put(PeerLife);w.Put(cutoff);
                w.Put(survivorPosition.x);w.Put(survivorPosition.y);
            });
        }

        private void StartItems()
        {
            var p=pilot.actor.Player;
            var props=pilot.actor.Data.CurEquipProps;
            bool drug=p.BuffContainer.BuffDictContainsKey(40);
            bool doll=p.BuffContainer.BuffDictContainsKey(5430600);
            Plugin.Log.LogInfo($"ITEMS epoch={epoch} props={props[0].ID}/{props[1].ID} buffs={drug}/{doll} new={p.NewFumo} token={BaseSingleTon<BattleManager>.Instance.GZZY}");
            if(RepeatVictim && DrugTrial) p.蓬莱之药=1;
            if(drug==room.Host || doll==room.Host || p.NewFumo!=(room.Host?0:1) ||
                props[0].ID!=(room.Host?-1:114) || props[1].ID!=(room.Host?-1:129))
                throw new InvalidOperationException("Unexpected practice equipment");
            if(room.Host) return;
            // Guest practice does not run BattleManager's native round reset or BossStageBase.Enter.
            BaseSingleTon<BattleManager>.Instance.GZZY=true;
            if(p.NewFumoCD<=0 && p.FumoExist<=0) p.CreateNewFumo();
        }

        private void CheckItemRecovery()
        {
            var p=pilot.actor.Player;
            recoveryExp=p.CurExp;
            Plugin.Log.LogInfo($"ITEMS revived={sawRevival} HP={p.CurHP} level={p.CurLevel}/{p.MaxLevel} miss={p.Miss} fumoCD={p.NewFumoCD} token={BaseSingleTon<BattleManager>.Instance.GZZY} buff={p.BuffContainer.BuffDictContainsKey(40)}");
            if(lethalContact-playbackStart!=(RepeatVictim?34:cutoff) || !sawRevival || !p.Invincible || p.CurHP!=1 ||
                p.Miss!=1 || p.蓬莱之药!=(DrugTrial?1:0) ||
                p.Die || pilot.actor.Dead || !Player.Rigidbody2D.simulated || events!=4 || dying!=1 ||
                p.MaxLevel!=initialMax || p.CurLevel!=initialMax || BaseSingleTon<BattleManager>.Instance.GZZY ||
                pilot.actor.Data.复活次数!=revivalsBefore+1 || p.NewFumoCD<=0)
                throw new InvalidOperationException("Guest lifeline did not resolve once");
        }

        private void VerifyItems(int stages,bool success)
        {
            var p=pilot.actor.Player;
            int expected=success?1:0;
            var report=new {epoch,room.Host,deadlineSends,receipts,duplicates,deadlineAborted,
                cutoff,readyTick,recoveryExp,endEvents,stages,events,dying,p.Miss,p.NewFumo,p.NewFumoCD,
                p.CurHP,p.CurExp,p.CurLevel,p.MaxLevel,p.蓬莱之药,pilot.actor.Data.复活次数,
                token=BaseSingleTon<BattleManager>.Instance.GZZY,buff40=p.BuffContainer.BuffDictContainsKey(40),
                CoopSession.Finished,CoopSession.Result};
            RecordOutput("items", report);
            int attempts=Math.Min(3,(int)epoch+1);
            if(cutoff<=0 || teamDown ||
                (room.Host ? !pilot.actor.Dead || PeerDown || survivorReady!=success || receipts!=attempts ||
                    deadlineSends!=attempts || p.CurExp!=5*expected || pilot.actor.Data.复活次数!=0 :
                    pilot.actor.Dead || !PeerDown || !survivorReady || duplicates!=attempts-1 ||
                    readyTick<=cutoff || p.CurExp!=recoveryExp || p.CurLevel!=initialMax || p.MaxLevel!=initialMax ||
                    pilot.actor.Data.复活次数!=1 || BaseSingleTon<BattleManager>.Instance.GZZY))
                throw new InvalidOperationException("Invalid equipment or deadline replay");
        }

        private void VerifyDeadline(int stale)
        {
            var p=pilot.actor.Player;
            var stats=GameManager.StatisticsMgr;
            int stages=stats.TotalStage1-total;
            var expected=SuikaSettlementTest.Expected(pilot.WaveMode,epoch);
            bool win=expected==SuikaResult.Victory;
            SuikaSettlementTest.Check(expected,room.Host,deadlineAborted,CoopSession.Finished,
                beforeReward!=null,endEvents,stages);
            if(stale!=0 || pendingDamage.Count!=0 || invalidEvent || commandSent ||
                stats.TotalStage3!=evaded || cleanEvents!=0 || !pilot.TraceTrial && stoppedAt!=0 ||
                !deadlineAborted && CoopSession.Result!=CoopText.Get(win?"boss.win":"boss.defeat"))
                throw new InvalidOperationException($"Invalid deadline cleanup or result {pilot.WaveMode} epoch={epoch}");

            // The more specific trials include the deadline. Record just their own evidence.
            if(pilot.TraceTrial) { VerifyTrace(stages,expected==SuikaResult.Defeat); return; }
            if(pilot.FreeTrial) { VerifyFree(stages,win); return; }
            if(pilot.RepeatItems) { VerifyRepeat(stages,expected); return; }
            if(pilot.ItemTrial) { VerifyItems(stages,win); return; }

            int clean=stats.TotalStage3-evaded;
            int contact=lethalContact==0?0:lethalContact-(room.Host?firstStep:playbackStart);
            var report=new {epoch,room.Host,Step,firstStep,playbackStart,lastSecond,cutoff,cutoffPending,
                contact,lateContact,downStep,PeerDown,survivorReady,readyTick,teamDown,decisionTick,
                events,dying,sawRevival,initialMax,p.MaxLevel,p.Fumo,p.蓬莱之药,p.复活中,
                pilot.actor.Data.复活次数,p.CurHP,p.CurExp,p.StageNoHit,Player.AllStageNoHit,
                endEvents,endHP,endTime,stages,clean,cleanEvents,CoopSession.Result};
            RecordOutput("deadline", report);
            if(cutoff<=0 || survivorReady!=win || pilot.actor.Dead!=(room.Host || !win) ||
                PeerDown!=(!room.Host || !win) || (downStep>0)!=pilot.actor.Dead || p.CurExp!=(win?5:0) ||
                (room.Host ? lastSecond<=0 || lastSecond>=cutoff || teamDown==win || endTime!=0 ||
                    win && endHP!=130 || epoch==4 && (switches<2 || decisionTick<cutoff) :
                    epoch==1 ? lateContact!=cutoff+1 || events!=0 : contact!=cutoff || epoch==4 && cutoffPending!=1))
                throw new InvalidOperationException("Incorrect guest deadline settlement");
        }

        // A personal lifeline keeps the cooperative life number.
        private bool RepeatVictim=>pilot.RepeatItems && !room.Host;
        private int HitLimit=>RepeatVictim?2:Life;
        private int firstRecovery,cutoffAttempts;

        private void VerifyRepeat(int stages,SuikaResult expected)
        {
            var p=pilot.actor.Player;
            bool wipe=expected==SuikaResult.Defeat,win=expected==SuikaResult.Victory;
            int contact=lethalContact-(room.Host?firstStep:playbackStart);
            var report=new {epoch,room.Host,deadlineSends,cutoffAttempts,duplicates,deadlineAborted,
                cutoff,contact,firstRecovery,readyTick,downStep,playbackStart,decisionTick,teamDown,
                survivorReady,Life,PeerLife,stages,endEvents,events,dying,p.Miss,p.NewFumoCD,
                p.CurHP,p.CurExp,p.CurLevel,p.MaxLevel,p.蓬莱之药,pilot.actor.Data.复活次数,
                token=BaseSingleTon<BattleManager>.Instance.GZZY,buff40=p.BuffContainer.BuffDictContainsKey(40),
                CoopSession.Finished,CoopSession.Result};
            RecordOutput("repeat", report);
            if(survivorReady!=win || Life!=1 || PeerLife!=1 ||
                pilot.actor.Dead!=(room.Host || wipe) || PeerDown!=(!room.Host || wipe))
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
