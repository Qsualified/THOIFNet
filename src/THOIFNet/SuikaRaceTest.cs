#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool CancelContender(Bullet bullet,Collider2D other)=>
        other.CompareTag("BossCore") && stage!.CancelContender(bullet);

    private sealed partial class StageRun
    {
        private readonly List<int> contenders=new();
        private int contestStep,lethalContact,cancelled,oldHitStep,oldCreditStep,launchStep,peerDownStep;
        private Bullet racingIce=null!;
        private Collider2D pairedFireball=null!;
        private int fireballOverlapStep,racerBorn;
        private bool placedRace,heldContender;
        private int pendingAtBoundary;
        private readonly bool downFirst=Environment.GetEnvironmentVariable("THOIFNET_RACE_DOWN_FIRST")=="1";

        private EmitterBulletData RaceData()=>new()
        {
            bulletIdList=new List<EnumBullet>{EnumBullet.A75},damage=1,exp=1,
            velocity=pilot.OutputTerminal?4:epoch==1?40:pilot.OutputLife?2:4
        };

        private void SpawnRacer(Vector2 pos,float angle)
        {
            var source=(PlayerEmitter)Emitters(pilot.actor.Player.CurLevel)[0];
            spawnRegular(source,RaceData(),0,bullet=>{
                bullet.transform.SetPositionAndRotation(pos,Quaternion.Euler(0,0,angle));
                bullet.ClearToil();
                bullet.InitFinish(source.transform);
                if(room.Host) {racingIce=bullet;racerBorn=Step;}
            });
        }

        // First round: the host emits its own control shot when it creates the guest
        // shot. Matching origins and velocities leave ordering to Unity's solver.
        private void FireRace()
        {
            if(room.Host)
            {
                if(!placedRace)
                {
                    Boss.Instance.CurHP=epoch==1?.5f:1.5f;
                    placedRace=true;
                }
                if(!pilot.OutputLife && epoch==2 && oldHitStep!=0 && localIce==0 && Step-firstStep>=95)
                    SpawnRacer(aimPoint-new Vector2(4,4),-90);
            }
            else if(launchStep==0 && (epoch==1?Step-firstStep>=15:playbackStart!=0 && Step-playbackStart>=12))
            {
                launchStep=Step;
                SpawnRacer(aimPoint-new Vector2(4,4),-45);
            }
            if(pilot.OutputLife && epoch==2 && !room.Host && handshake && oldCreditStep>0 && localIce==1)
            {
                if(pilot.actor.Player.CurExp!=0 || !Mathf.Approximately(retiredCredit,.8f))
                    throw new InvalidOperationException("Old reward crossed revival");
                SpawnRacer(aimPoint-new Vector2(4,4),-45);
            }
            if(Step-firstStep>410) throw new TimeoutException($"Race stalled epoch={epoch} old={oldHitStep} contacts={contenders.Count} lethal={lethalContact} down={downStep} peer={PeerDown}");
        }

        private void PlaceRace(int age)
        {
            armedShot=-1;
            if(age<34 || pilot.actor.Dead || requests.Count!=0 || finisher!=0) return;
            if(!room.Host)
            {
                PlaceContact(pilot.actor.Player,false);
                return;
            }
            if(PeerDown && peerDownStep==0) peerDownStep=Step;
            if(pilot.OutputLife)
            {
                if(PeerDown && localCutoff==0 && Time.realtimeSinceStartupAsDouble-confirmedAt>=CoopSession.ReviveDelay)
                {
                    localCutoff=age;
                    localWait=Time.realtimeSinceStartupAsDouble-confirmedAt;
                }
                return;
            }
            if(!racingIce || contestStep!=0 || Step-racerBorn<58) return;
            // Isolated placement before physics. Both triggers must actually fire.
            var p=pilot.actor.Player;
            PlaceContact(p,true);
            if(armedShot<0) return;
            pairedFireball=native.Values.Single(s=>s.Id==armedShot).Bullet.GetComponentInChildren<CircleCollider2D>();
            p.CurHP=1;
            racingIce.transform.position=core.bounds.center;
            Plugin.Log.LogInfo($"RACE paired placement step={Step} fireball={armedShot}");
        }

        private void RecordCandidate(int owner)
        {
            if(pilot.OutputLife && epoch==2)
            {
                if(owner!=2 || PeerDown || PeerLife!=2 || !peerRestored ||
                    (oldHitStep==0 ? contactLife!=1 || contactId!=1 : contactLife!=2 || contactId!=2))
                    throw new InvalidOperationException($"Unexpected restored contact {contactLife}/{PeerLife}/{contactId}");
                if(contactLife==1) oldHitStep=Step;
                else contestStep=Step;
            }
            else if(epoch==2 && owner==2)
            {
                if(!PeerDown || peerDownStep==0 || Step<=peerDownStep || PeerLife!=1)
                    throw new InvalidOperationException("Expected guest shot after confirmed down");
                oldHitStep=Step;
            }
            else
            {
                if(epoch==2)
                {
                    if(!pairedFireball) throw new InvalidOperationException("Contender hit before joint placement");
                    if(pairedFireball.IsTouching(pilot.heart)) fireballOverlapStep=Step;
                }
                if(contestStep==0) contestStep=Step;
                if(Step!=contestStep || contenders.Contains(owner))
                    throw new InvalidOperationException("Duplicate or staggered contender");
                contenders.Add(owner);
            }
            Plugin.Log.LogInfo($"RACE contact P{owner} step={Step} pending={pendingDamage.Count} winner={finisher}");
        }

        internal bool CancelContender(Bullet bullet)
        {
            // A native StageEnd already committed, or an earlier lethal contact is
            // unresolved. This fixture has no protection, revive or spare life.
            if(finisher==0 && pendingDamage.Count==0)
            {
                // Test injection only. Hold this one lethal candidate until the solver
                // has dispatched the already touching fireball. Never replay damage.
                if(!downFirst || epoch!=2 || fireballOverlapStep!=Step || contactOwner!=1) return false;
                heldContender=true;
                contactOwner=0;
                return true;
            }
            if(finisher==0) pendingAtBoundary=pendingDamage.Count;
            if(finisher==0 && (!PeerDown || lethalContact!=Step || pilot.actor.Player.CurHP!=1))
                throw new InvalidOperationException("Ambiguous lethal boundary");
            cancelled=contactOwner;
            contactOwner=0;
            AssetUtil.Recycle(bullet);
            return true;
        }

        private void ResolveHeldContender()
        {
            if(!heldContender) return;
            heldContender=false;
            if(lethalContact!=Step || pendingDamage.Count!=1 || !PeerDown || !ice.TryGetValue(racingIce,out var shot) ||
                !racingIce.IsCurrentLifetime(shot.life) || shot.owner!=1)
                throw new InvalidOperationException("Missing same-step lethal submission");
            contactOwner=shot.owner;
            CancelContender(racingIce);
        }

        private void VerifyRace(int stale)
        {
            var p=pilot.actor.Player;
            if(pilot.OutputLife)
            {
                VerifyTerminal(stale);
                if(epoch==2) return;
            }
            bool won=finisher!=0;
            var report=new {epoch,room.Host,downFirst,pendingAtBoundary,contenders,contestStep,fireballOverlapStep,lethalContact,oldHitStep,oldCreditStep,
                launchStep,peerDownStep,downStep,decisionTick,teamDown,PeerDown,Life,PeerLife,events,dying,
                pending=pendingDamage.Count,finisher,cancelled,endEvents,endHP,endTime,hits,damage,experience,
                receivedExp,credits=credited.Count,localIce,guestIce,iceEnded,viewEnds,sameFrame,stale,
                p.CurHP,p.CurExp,p.CurLevel,Player.AllStageNoKill,award=won?awardExp:0,CoopSession.Result};
            RecordOutput("race", report, detailed: true);
            bool dead=epoch==2 && (!room.Host || !won);
            if(stale!=0 || !CoopSession.Finished || CoopSession.Result!=CoopText.Get(won?"boss.win":"boss.defeat") ||
                Player.AllStageNoKill!=(won?0:1) || invalidEvent || pendingDamage.Count!=0 ||
                pilot.actor.Dead!=dead || p.CurHP!=(dead?0:epoch==2?1:pilot.health) || dying!=(dead?1:0) ||
                (won ? awardExp!=5 || beforeReward==null : beforeReward!=null) ||
                Mathf.Abs(p.CurExp-((room.Host?experience[0]:receivedExp)+(won?5:0)))>.001f)
                throw new InvalidOperationException("Invalid final race state");
            if(room.Host)
            {
                if(epoch==2 && downFirst && (won || pendingAtBoundary!=1) || endEvents!=(won?1:0) || localIce!=1 || guestIce!=1 || iceEnded!=2 || ice.Count!=0 ||
                    (epoch==1 ? !won || contenders.Count!=2 || finisher!=contenders[0] || cancelled!=contenders[1] ||
                        hits[0]+hits[1]!=1 : !PeerDown || oldHitStep<=peerDownStep || hits[1]!=1 ||
                        contestStep==0 || contestStep!=fireballOverlapStep || !won && contestStep!=lethalContact || teamDown==won ||
                        (won ? finisher!=1 || hits[0]!=1 : cancelled!=1 || hits[0]!=0 || decisionTick<downStep-firstStep)))
                    throw new InvalidOperationException("Unproven host contact order");
            }
            else if(Won!=won || localIce!=1 || sameFrame!=1 || viewEnds!=1 || views.Count!=0 ||
                credited.Count!=(epoch==2 || finisher==2?1:0) ||
                epoch==2 && (launchStep>=downStep || downStep==0 || oldCreditStep<=downStep || Life!=1 || PeerDown==won))
                throw new InvalidOperationException("Unproven guest life or reward");
        }

        private readonly float[,] bornAt=new float[2,3];
        private readonly List<object> probes=new();
        private int probeCount,finisher;
        private float probeAge,probeDamage,probeExp;

        // Controlled muzzle and speeds keep the three flight times inside the arena.
        // The native A75 property owns both tween clocks and their pooled cleanup.
        private static EmitterBulletData ProbeData(int id)=>new()
        {
            bulletIdList=new List<EnumBullet>{EnumBullet.A75},
            damage=1,exp=1,velocity=id==1?40:id==2?14:8
        };

        private void FireBreak()
        {
            if(pilot.Play)
            {
                PlayInput();
                return;
            }
            if(pilot.GuestDeadline) return;
            if(pilot.OutputTerminal) {RunTerminal();return;}
            if(pilot.OutputRace) {FireRace();return;}
            if(finisher!=0)
            {
                if(held) GameInput.Apply(new GameInput {MouseAim=true});
                held=false;
                return;
            }
            int age=Step-firstStep;
            if(probeCount<3)
            {
                if(age<10+probeCount*45) return;
                var source=(PlayerEmitter)Emitters(initialLevel)[0];
                var position=aimPoint-new Vector2(4,4);
                spawnRegular(source,ProbeData(++probeCount),0,bullet=>{
                    bullet.transform.SetPositionAndRotation(position,Quaternion.Euler(0,0,-45));
                    bullet.ClearToil();
                    bullet.InitFinish(source.transform);
                });
                return;
            }
            if(age<150) return;
            if(presses==0 && (room.Host?probes.Count!=6:credited.Count!=3))
                throw new InvalidOperationException($"Incomplete native probes {probes.Count}/{credited.Count}");
            // Both hold for the opening. Let the selected player finish with individual
            // presses, leaving time for the last pair and its result before pressing again.
            const int burst=60;
            if(held && releases>=presses+burst-1)
            {
                GameInput.Apply(new GameInput {MouseAim=true});
                held=false;
                nextPress=Step+13;
            }
            if(!held)
            {
                if(presses>0 && (pilot.actor.Id!=epoch || Step<nextPress)) return;
                presses++;
                held=true;
            }
            GameInput.Apply(new GameInput {MouseAim=true,MouseWorld=aimPoint,Shoot=1});
        }

        private void CheckProbe(int owner,float loss,float xp)
        {
            var sample=new {owner,contactId,probeAge,probeDamage,probeExp,loss,xp};
            probes.Add(sample);
            Plugin.Log.LogInfo("BREAK A75 "+JsonConvert.SerializeObject(sample));
            bool phase=contactId switch
            {
                1=>probeAge<.25f && probeDamage==1,
                2=>probeDamage>.8f && probeDamage<1,
                3=>probeAge>.35f && Mathf.Approximately(probeDamage,.8f),
                _=>false
            };
            if(!phase || Mathf.Abs(loss-probeDamage)>.0001f || Mathf.Abs(xp-probeExp)>.0001f ||
                Mathf.Abs(probeDamage-probeExp)>.0001f)
                throw new InvalidOperationException("Native A75 hit diverged from contact");
        }

        internal void ReceiveBreak(NetDataReader r)
        {
            Protocol.Require(r,8);
            int owner=r.GetInt();
            endTime=Protocol.Float(r);
            if(finisher!=0 || (pilot.OutputRace?owner is not (1 or 2):owner!=epoch) || endTime<=0 || endTime>36)
                throw new InvalidDataException("Invalid stage break");
            finisher=owner;
            Player.AllStageNoKill=0;
            if(pilot.OutputLife) ProbeTerminal();
        }

        private void VerifyBreak(int stale)
        {
            var p=pilot.actor.Player;
            float earned=room.Host?experience[0]:receivedExp;
            float expected=earned+awardExp;
            for(int i=initialLevel;i<p.CurLevel;i++) expected-=Player.NeedExp[i];
            var report=new {epoch,room.Host,finisher,endTime,endHP,endEvents,probes,stale,presses,releases,
                localIce,guestIce,iceEnded,hits,damage,experience,credits=credited.Count,receivedExp,
                shown,sameFrame,viewEnds,activeViews=views.Count,room.World.IceRegistrations,
                Player.AllStageNoKill,Player.AllStageNoHit,awardExp,beforeReward,p.CurLevel,p.CurExp,expected,CoopSession.Result};
            RecordOutput("break", report, detailed: true);
            if(stale!=0 || finisher!=epoch || (pilot.actor.Id==finisher?releases<=60:releases!=60) || endTime<=0 || Player.AllStageNoKill!=0 || Player.AllStageNoHit!=1 ||
                releases<60 || held || beforeReward==null || awardExp!=5 || Mathf.Abs(p.CurExp-expected)>.002f ||
                !CoopSession.Finished || CoopSession.Result!=CoopText.Get("boss.win") ||
                (room.Host ? endEvents!=1 || iceEnded!=localIce+guestIce || ice.Count!=0 ||
                    probes.Count!=6 || hits[0]!=localIce || hits[1]!=guestIce || Mathf.Abs(130-damage[0]-damage[1])>.002f :
                    credited.Count!=localIce || viewEnds!=localIce || views.Count!=0 || sameFrame!=localIce))
                throw new InvalidOperationException("Incomplete early victory");
        }
    }
}
#endif
