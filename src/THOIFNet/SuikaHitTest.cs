#if THOIFNET_TEST
using System;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Generic;
using Newtonsoft.Json;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal void PositionForHit()=>stage!.Place();
    internal void NativeEntry(Bullet bullet,Collider2D other)=>stage!.NativeEntry(bullet,other);
    internal void NativeHit(Bullet bullet)=>stage!.NativeHit(bullet);
    internal bool ReferenceHit(Bullet bullet)=>stage?.ReferenceHit(bullet)==true;
    internal void LocalEntry(int id,Collider2D other)=>stage!.LocalEntry(id,other);

    private sealed partial class StageRun
    {
        private readonly Shot[] opening=new Shot[3];
        private readonly List<object> trace=new();
        private readonly List<(int id,int age,State state,bool invincible)> firstEntries=new();
        private float outsideGap,insideGap;
        private int previousNoHit,previousNoKill;
        private int eligible,nativeCalls,events,pressed,sprintAge,protectedAge,expiredAge;
        private Vector3 returnTo;
        private object initial=null!;

        private const int ReferenceSteps=135;
        private Bullet referenceBullet=null!;
        private Action<Collider2D> enterReference=null!;
        private int referenceCalls,referenceSamples,confirmed;
        private int minLead=int.MaxValue,minEndLead=int.MaxValue;
        private float referenceError;

        internal void PrepareReference(GameObject prefab,CircleCollider2D shape)
        {
            for(int i=0;i<3;i++)
            {
                var probe=pilot.reference[i]=pilot.Probe(shape);
                probe.ShotId=~i;
            }
            // Keep the original script inactive. Only the comparison trigger calls its native filter.
            referenceBullet=UnityEngine.Object.Instantiate(prefab,pilot.reference[0].transform).GetComponent<Bullet>();
            referenceBullet.gameObject.SetActive(false);
            referenceBullet.CanHitTarget=true;
            enterReference=AccessTools.MethodDelegate<Action<Collider2D>>(
                AccessTools.Method(typeof(Bullet),"OnTriggerEnter2D"),referenceBullet);
        }

        internal bool ReferenceHit(Bullet bullet)
        {
            if(bullet!=referenceBullet) return false;
            referenceCalls++;
            return true;
        }

        // Ordered after any end observed before this solver. Never infer future validity.
        private void SendProof()
        {
            int tick=Step-firstStep;
            if(!pilot.Play && pilot.TraceTrial && (epoch==1 && tick==36 || epoch==2 && tick>=178))
            {
                omitted++;
                return;
            }
            // Deliver the original boundary within the playback lead, before later proofs.
            if((pilot.RepeatItems || pilot.FreeTrial) && cutoff>0 && deadlineSends<3) SendDeadline();
            pilot.Send(Control.Trace,w=>
            {
                w.Put(tick);
                if(pilot.FreeTrial) w.Put(cutoff==0);
                if(tick>ReferenceSteps) return;
                foreach(var shot in opening)
                {
                    if(!Owns(shot.Bullet.gameObject)) throw new InvalidOperationException("Reference ended early");
                    var point=shot.Bullet.transform.position;
                    w.Put(point.x);
                    w.Put(point.y);
                }
            });
        }

        private void ReceiveProof(NetDataReader r)
        {
            Protocol.Require(r,4);
            int tick=r.GetInt();
            if(pilot.TraceTrial && tick>confirmed+1)
            {
                r.SkipBytes(r.AvailableBytes);
                StopTrace("gap");
                return;
            }
            if(batches==0 || tick!=confirmed+1) throw new InvalidDataException($"Proof gap {confirmed}/{tick}");
            confirmed=tick;
            if(pilot.FreeTrial)
            {
                Protocol.Require(r,1);
                if(!r.GetBool()) proofClosed=true;
                else
                {
                    if(proofClosed || cutoff>0) throw new InvalidDataException("Damage proof reopened");
                    damageThrough=tick;
                }
            }
            if(tick>ReferenceSteps) return;
            Protocol.Require(r,24);
            for(int i=0;i<3;i++) pilot.trace[tick,i]=new Vector2(Protocol.Float(r),Protocol.Float(r));
        }

        // One guest timeline for every batch. Leave one confirmed step in reserve
        // until the ordered terminal message accounts for every remaining shot.
        private const int StartConfirmations=6, FaultTick=210;
        private int playbackStart,stoppedAt,entriesAtStop,disabled,stepsStopped,stopThrough;
        private float stoppedDistance=float.MaxValue;
        private Vector2 stoppedPoint;

        private void GateContacts(int tick)
        {
            if(stoppedAt!=0 || local.Count==0 || closed && tick>confirmed) return;
            int lead=confirmed-tick;
            if(!closed) minLead=Math.Min(minLead,lead);
            bool inject=pilot.WaveMode=="hit-stop" && tick==FaultTick;
            int available=inject?Math.Min(confirmed,tick-1):confirmed;
            if(available>=tick+(closed?0:1)) return;

            if(pilot.TraceTrial)
            {
                StopTrace("lead");
                return;
            }
            // A Unity exception alone would leave previously enabled triggers live.
            DisableContacts(tick,available);
            if(!inject || lead<1)
                throw new InvalidOperationException($"Stopped local contacts at {tick}, confirmed through {confirmed}");
            var target=local.Values.First(s=>s.Age is >=55 and <=85 && (s.End==0 || s.End>s.Age+1));
            stoppedPoint=target.Position(target.Age+1);
        }

        private void DisableContacts(int tick,int available)
        {
            stoppedAt=tick;
            stopThrough=available;
            entriesAtStop=trace.Count;
            foreach(var shot in local.Values)
            {
                var probe=shot.View.Probe.gameObject;
                if(!probe.activeSelf) continue;
                disabled++;
                probe.SetActive(false);
            }
            foreach(var probe in pilot.reference) probe.gameObject.SetActive(false);
        }

        private void MoveReference(Shot shot,int age)
        {
            if(shot.Id>=3 || age>ReferenceSteps+1) return;
            var probe=pilot.reference[shot.Id];
            if(age>ReferenceSteps)
            {
                probe.gameObject.SetActive(false);
                return;
            }
            var point=pilot.trace[age,shot.Id];
            referenceError=Mathf.Max(referenceError,Vector2.Distance(shot.Position(age),point));
            probe.transform.position=point;
            if(age==1)
            {
                probe.GetComponent<CircleCollider2D>().radius=shot.View.Probe.GetComponent<CircleCollider2D>().radius;
                probe.gameObject.SetActive(true);
            }
            referenceSamples++;
        }

        private void CompareReference(int age)
        {
            foreach(var shot in opening)
            {
                if(shot.Enters!=pilot.reference[shot.Id].Entries || shot.FilterBalance!=0)
                    throw new InvalidOperationException($"Reference mismatch {shot.Id}/{age} local={shot.Enters} original={pilot.reference[shot.Id].Entries} filter={shot.FilterBalance}");
            }
        }

        private object Snapshot()
        {
            var p=pilot.actor.Player;
            return new {p.CurHP,p.CurExp,p.CurLevel,p.MaxLevel,p.ExpRate,p.StageNoHit,Player.AllStageNoHit,Player.AllStageNoKill,p.OneHP,p.Fumo,
                p.HitSkipStageRate,p.EnemyBulletSpeedRate,bossHP=room.Host?Boss.Instance.CurHP:0};
        }

        private void BeginHits()
        {
            // Fresh practice only. No Boss on P2 to initialize the two grade flags.
            if(!room.Host)
            {
                previousNoHit=Player.AllStageNoHit;
                previousNoKill=Player.AllStageNoKill;
                Player.AllStageNoHit=Player.AllStageNoKill=1;
            }
            initial=Snapshot();
            if(Settle && room.Host)
            {
                awardExp=Boss.Instance.Stages[0].AwardExp;
                BaseSingleTon<EventManager>.Instance.RegisterEvent(EventId.StageEnd,OnStageEnd);
            }
            if(pilot.OutputPilot)
            {
                BeginOutput();
                if(pilot.OutputTerminal || pilot.GuestDeadline) StartGrade();
                if(pilot.ItemTrial) StartItems();
                if(!pilot.Rescue) return;
            }
            if(pilot.StageDamage) hitAsync=AccessTools.Method(typeof(Player),"HitAsync");
            if(pilot.DamagePilot)
            {
                hitBaseline=Player.HitTimes;
                statisticsBaseline=GameManager.StatisticsMgr.HitTimes;
            }
            if(Player.AllStageNoHit!=1 || Player.AllStageNoKill!=1 || pilot.actor.Player.StageNoHit!=1 ||
                pilot.actor.Player.HitSkipStageRate!=0 || pilot.actor.Player.OneHP!=0 || pilot.actor.Player.Fumo!=0)
                throw new InvalidOperationException("Unexpected practice protections or grade");
            var manager=BaseSingleTon<EventManager>.Instance;
            var handlers=AccessTools.FieldRefAccess<EventManager,Dictionary<EventId,Action<object[]>>>("_eventDict")(manager);
            var strings=(Dictionary<string,Func<object[],object>>)AccessTools.Field(typeof(EventMgr),"events").GetValue(null);
            foreach(var key in new[]{EventName.AllStageNoHit,EventName.AllStageNoKill,EventName.InvincibleTime})
            {
                strings.TryGetValue(key,out var callback);
                InspectOwners(key,callback);
                stringListeners.Add(key,callback);
            }
            foreach(var key in new[]{EventId.PlayerHit,EventId.PlayerHit1,EventId.PlayerHitAndMinusHP,EventId.PlayerDying})
            {
                handlers.TryGetValue(key,out var callback);
                InspectOwners(key.ToString(),callback);
                listeners.Add(key,callback);
                Action<object[]> observer=args=>OnHitEvent(key,args);
                observers.Add(key,observer);
                manager.RegisterEvent(key,observer);
                if(handlers[key].GetInvocationList().Length!=(callback?.GetInvocationList().Length??0)+1)
                    throw new InvalidOperationException($"Missing hit observer {key}");
            }
        }

        private readonly Dictionary<EventId,Action<object[]>?> listeners=new();
        private readonly Dictionary<EventId,Action<object[]>> observers=new();
        private readonly Dictionary<string,Func<object[],object>?> stringListeners=new();
        private readonly List<string> owners=new();

        private void AuditListeners()
        {
            var manager=BaseSingleTon<EventManager>.Instance;
            var handlers=AccessTools.FieldRefAccess<EventManager,Dictionary<EventId,Action<object[]>>>("_eventDict")(manager);
            var strings=(Dictionary<string,Func<object[],object>>)AccessTools.Field(typeof(EventMgr),"events").GetValue(null);
            foreach(var pair in listeners)
            {
                manager.UnRegisterEvent(pair.Key,observers[pair.Key]);
                handlers.TryGetValue(pair.Key,out var callback);
                if(callback!=pair.Value) throw new InvalidOperationException($"Hit listeners changed {pair.Key}");
            }
            listeners.Clear();
            foreach(var pair in stringListeners)
            {
                strings.TryGetValue(pair.Key,out var callback);
                if(callback!=pair.Value) throw new InvalidOperationException($"Grade listeners changed {pair.Key}");
            }
            Plugin.Log.LogInfo("HIT subscriptions restored");
        }

        private void InspectOwners(string key,Delegate? callbacks)
        {
            if(callbacks==null) return;
            foreach(var handler in callbacks.GetInvocationList())
            {
                var (owner,original)=handler is Action<object[]> action
                    ? BuffEventPatch.Inspect(action)
                    : ActorEventPatch.Inspect(key,(Func<object[],object>)handler);
                if(owner!=null && owner!=pilot.actor) throw new InvalidOperationException($"Foreign subscriber {key}");
                string scope=owner!=null?$"P{owner.Id}":original.Method.IsStatic?"static":
                    original.Target is Boss?"boss":"unknown";
                owners.Add($"{key} {original.Method.DeclaringType?.Name}.{original.Method.Name} owner={scope}");
                if(scope=="unknown" || handler is Action<object[]> && owner==null)
                    throw new InvalidOperationException($"Unverified hit subscriber {owners.Last()}");
            }
        }

        private void OnHitEvent(EventId key,object[] args)
        {
            events++;
            if(!pilot.DamagePilot) return;
            var p=pilot.actor.Player;
            // Never throw from the game's multicast callbacks while ResolveHitAsync is running.
            bool local=args.Length==1 && ReferenceEquals(args[0],p) && Player.Instance==p;
            bool valid=Submitted && local && events<=HitOrder.Length && key==HitOrder[events-1] && p.CurHP==pilot.health;
            if(pilot.StageDamage)
            {
                if(key==EventId.PlayerHit) starts++;
                if(key==EventId.PlayerHit1) resolved++;
                if(key==EventId.PlayerHitAndMinusHP) deductions++;
                valid=local && p.CurHP==pilot.health-losses && key!=EventId.PlayerDying &&
                    starts==requests.Count && resolved<=starts && deductions<=resolved &&
                    (key==EventId.PlayerHit ? resolved==deductions :
                     key==EventId.PlayerHit1 ? resolved==deductions+1 : resolved==deductions);
            }
            if(pilot.TraceTrial && key==EventId.PlayerDying)
            {
                dying++;
                valid=local && dying==1 && deductions==pilot.health && p.CurHP==0;
            }
            if(pilot.Rescue && !FreeGuest && !pilot.TraceTrial)
            {
                if(key==EventId.PlayerDying) dying++;
                int index=events-1-4*(RepeatVictim?requests.Count-1:Life-1);
                valid=local && index>=0 && index<(LethalLife?4:3) && key==rescueOrder[index] &&
                    p.CurHP==(key==EventId.PlayerDying?0:LethalLife?1:restoredHP);
            }
            invalidEvent|=!valid;
            Plugin.Log.LogInfo($"HIT event {key} count={events} P{pilot.actor.Id} valid={valid} HP={p.CurHP}");
            hitEvents.Add(new {key=key.ToString(),actor=pilot.actor.Id,age=Step-opening[0].Born,p.CurHP,p.Invincible,local});
        }

        private void UnsubscribeHits()
        {
            var manager=BaseSingleTon<EventManager>.Instance;
            if(!room.Host)
            {
                Player.AllStageNoHit=previousNoHit;
                Player.AllStageNoKill=previousNoKill;
            }
            RestoreBodyContact();
            if(pilot.OutputTerminal || pilot.GuestDeadline) manager.UnRegisterEvent(EventId.StageWuShang,ObserveGrade);
            if(Settle && room.Host) manager.UnRegisterEvent(EventId.StageEnd,OnStageEnd);
            foreach(var key in listeners.Keys) manager.UnRegisterEvent(key,observers[key]);
        }

        // Only invariant enemy shots can share the local player filter.
        private static void CheckSource(Shot shot)
        {
            var b=shot.Bullet;
            if(!b.isFromEnemy || b.CanBeBlockByPlayer || b.isDestoryed || !b.CanHitTarget ||
                !b.CanInteraction || !string.IsNullOrEmpty(b.InteractionCondition) || b.Damage!=shot.Damage)
                throw new InvalidOperationException($"Unexpected source {shot.Id}/{shot.Age} enemy={b.isFromEnemy} block={b.CanBeBlockByPlayer} destroyed={b.isDestoryed} target={b.CanHitTarget} interaction={b.CanInteraction}/{b.InteractionCondition} damage={b.Damage}");
        }

        internal void NativeEntry(Bullet bullet,Collider2D other)
        {
            if(other!=pilot.heart || !native.TryGetValue(bullet,out var shot)) return;
            if(!Owns(bullet.gameObject)) throw new InvalidOperationException("Stale native shot");
            CheckSource(shot);
            Observe(shot);
        }

        internal void NativeHit(Bullet bullet)
        {
            var shot=native[bullet];
            if(shot.ExpectedStep!=Step || shot.Damage!=bullet.Damage)
                throw new InvalidOperationException($"Unexpected OnHitPlayer {shot.Id}/{Step}");
            shot.ExpectedStep=0;
            nativeCalls++;
            if(pilot.DamagePilot) SubmitDamage(shot);
        }

        internal void LocalEntry(int id,Collider2D other)
        {
            if(stoppedAt!=0 || other!=pilot.heart || room.Host) throw new InvalidOperationException("Foreign replica contact");
            if(id<0)
            {
                var shot=opening[~id];
                referenceBullet.Damage=shot.Damage;
                int before=referenceCalls;
                enterReference(other);
                shot.FilterBalance-=referenceCalls-before;
                return;
            }
            var replica=local[id];
            if(Observe(replica) && pilot.DamagePilot) SubmitDamage(replica);
        }

        private bool Observe(Shot shot)
        {
            var p=pilot.actor.Player;
            if(Player.Instance!=p || !pilot.heart.CompareTag("PlayerCore"))
                throw new InvalidOperationException("Wrong local core");
            var state=Player.CurrentState.State;
            bool invincible=p.Invincible;
            bool accepted=state==State.Normal && !invincible;
            if(accepted)
            {
                eligible++;
                if(room.Host) shot.ExpectedStep=Step;
                else
                {
                    if(shot.Id<3 && shot.Age<=ReferenceSteps) shot.FilterBalance++;
                }
            }
            if(pilot.Rescue && Life>=2 && invincible && !accepted) protectedEntries++;
            if(shot.Id<3) firstEntries.Add((shot.Id,Step-shot.Born,state,invincible));
            trace.Add(new {shot.Id,age=Step-shot.Born,entry=++shot.Enters,state=state.ToString(),
                invincible,accepted,amount=ProjectileDamagePatch.Amount(shot.Damage)});
            return accepted;
        }

        internal bool Submitted {get;private set;}
        private int HitAge=>room.Host?34:58;
        private int peerAt,appliedAge,expiredAt;
        private float firstTimer,hitBaseline,statisticsBaseline;
        private static readonly EventId[] HitOrder={EventId.PlayerHit,EventId.PlayerHit1,EventId.PlayerHitAndMinusHP};
        private bool invalidEvent;
        private readonly List<object> hitEvents=new();
        private object afterDamage=null!;

        private void SubmitDamage(Shot shot)
        {
            if(pilot.OutputRace && shot.Id==armedShot)
            {
                if(pilot.GuestDeadline && !room.Host && cutoff>0 && Step-playbackStart>cutoff)
                {
                    lateContact=Step-playbackStart;
                    return;
                }
                lethalContact=Step;
                if(pilot.OutputTerminal && room.Host && epoch==3)
                {
                    if(endEvents==0) AttemptTimeout();
                    return;
                }
                if(finisher!=0) return;
            }
            if(pilot.MenuPilot && !pilot.MenuFault && (!pilot.MenuRace || Step!=pauseTarget || shot.Id!=armedShot || requests.Count!=0)) return;
            if(pilot.SingleDamage && (Submitted || shot.Id!=0 || Step-shot.Born!=HitAge)) return;
            var p=pilot.actor.Player;
            int amount=ProjectileDamagePatch.Amount(shot.Damage);
            if(FreeGuest)
            {
                int age=Step-playbackStart;
                if(age>damageThrough)
                {
                    if(!proofClosed) throw new InvalidOperationException("Contact beyond proof");
                    if(lateContact==0) lateContact=age;
                    blockedHits++;
                    return;
                }
                if(cutoff==0) unnumberedHits++;
                lastAccepted=age;
            }
            else if(pilot.Rescue && !pilot.TraceTrial && (shot.Id!=armedShot || requests.Count>=HitLimit || !room.Host && survivorReady && PeerDown))
            {
                withheld++;
                return;
            }
            if(pilot.StageDamage && !pilot.Rescue && p.CurHP-pendingDamage.Count<=1)
            {
                withheld++;
                return;
            }
            if(pilot.Rescue && !FreeGuest && !pilot.TraceTrial && (p.CurHP!=(LethalLife?1:restoredHP) || p.蓬莱之药>0 && !DrugTrial || p.m_Hiting ||
                pilot.actor.Dead || !pilot.Open || pendingDamage.Count>0 || awaitingResume))
                throw new InvalidOperationException("Unexpected lethal protection or life");
            if(amount!=1 || pilot.health!=6 || p.OneHP!=0 || p.Fumo!=0 && !ShieldTrial || p.HitSkipStageRate!=0 ||
                pilot.SingleDamage && (shot.Enters!=1 || !initial.Equals(Snapshot()) || p.m_Hiting) ||
                p.NewFumo!=(pilot.ItemTrial && !room.Host?1:0) || p.WoundHPDecrease!=1 || p.受伤不扣血概率!=0 ||
                p.翻倍扣血概率!=0 || p.ExtraHitP!=0 || p.HitInvincible<=0 ||
                !room.Host && (stoppedAt!=0 || pilot.SingleDamage && (peerAt==0 || confirmed<=HitAge)))
                throw new InvalidOperationException($"Nonlethal hit rejected P{pilot.actor.Id} entry={shot.Enters} amount={amount} peer={peerAt} HP={p.CurHP} wound={p.WoundHPDecrease} miss={p.受伤不扣血概率} double={p.翻倍扣血概率} extra={p.ExtraHitP} protection={p.NewFumo}");

            if(pilot.StageDamage)
            {
                int tick=Step-opening[0].Born;
                if(pilot.Wipe && tick!=LethalTick)
                    throw new InvalidOperationException("Missed lethal contact step");
                requests.Add(new {tick,shot.Id,shot.Reverse,age=Step-shot.Born,p.CurHP});
                if(tick==66 && shot.Id<3) concurrent++;
                // Hit is async void. Its native HitAsync returns the actual completion,
                // including requests that lose the post-delay invincibility check.
                using(pilot.actor.Enter())
                    pendingDamage.Add((Task)hitAsync.Invoke(p,new object?[]{null,amount,false,false,false,null,null}));
                if(pilot.OutputTerminal && room.Host && epoch==4) AttemptTimeout();
                if(invalidEvent || starts!=requests.Count) throw new InvalidOperationException($"Missing local PlayerHit starts={starts} requests={requests.Count}");
                return;
            }
            Submitted=true;
            using(pilot.actor.Enter()) Player.Instance.Hit(null,amount);
            if(events!=1 || invalidEvent) throw new InvalidOperationException($"Missing synchronous PlayerHit P{pilot.actor.Id}");
        }

        // A test receipt only. Receiving it must never change this player's state.
        internal void PeerDamage()
        {
            var p=pilot.actor.Player;
            if(peerAt!=0 || (room.Host ? appliedAge==0 || p.CurHP!=5 :
                Submitted || events!=0 || p.Invincible || !initial.Equals(Snapshot())))
                throw new InvalidOperationException($"Unexpected peer receipt P{pilot.actor.Id} HP={p.CurHP}");
            peerAt=Step-opening[0].Born;
            Plugin.Log.LogInfo($"HIT peer receipt P{pilot.actor.Id} age={peerAt} localHP={p.CurHP}");
        }

        private void CheckDamage(int age)
        {
            var p=pilot.actor.Player;
            if(appliedAge==0 && p.CurHP==pilot.health)
            {
                if(!initial.Equals(Snapshot()) || age>HitAge+8 || events!=(Submitted?1:0))
                    throw new InvalidOperationException($"Single hit stalled P{pilot.actor.Id} age={age} events={events}");
                return;
            }
            if(!Submitted || events!=HitOrder.Length || invalidEvent || p.CurHP!=5 || p.StageNoHit!=0 || Player.AllStageNoHit!=0 ||
                Player.AllStageNoKill!=1 || p.CurExp!=0 || Player.HitTimes-hitBaseline!=1 ||
                GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=1 || room.Host && Boss.Instance.CurHP!=130)
                throw new InvalidOperationException($"Unexpected damage P{pilot.actor.Id} age={age} events={events} counts={Player.HitTimes-hitBaseline}/{GameManager.StatisticsMgr.HitTimes-statisticsBaseline} {JsonConvert.SerializeObject(Snapshot())}");
            if(appliedAge==0)
            {
                appliedAge=age;
                firstTimer=p.InvincibleTime;
                afterDamage=Snapshot();
                if(!p.Invincible || firstTimer<=0 || p.m_Hiting)
                    throw new InvalidOperationException($"Missing damage protection {firstTimer} pending={p.m_Hiting}");
                pilot.Send(Control.HitObserved);
                Plugin.Log.LogInfo($"HIT applied P{pilot.actor.Id} age={age} timer={firstTimer}");
            }
            if(!afterDamage.Equals(Snapshot())) throw new InvalidOperationException("Secondary damage or grade change");
            if(!p.Invincible && expiredAt==0) expiredAt=age;
            if(expiredAt!=0 && (expiredAt<=HitAge+10 || p.Invincible))
                throw new InvalidOperationException($"Unexpected protection window {appliedAge}/{expiredAt}/{age}");
        }

        private readonly List<Task> pendingDamage=new();
        private readonly List<object> requests=new();
        private readonly List<int> damageSteps=new(),expirySteps=new();
        private System.Reflection.MethodInfo hitAsync=null!;
        private int starts,resolved,deductions,losses,concurrent,withheld;
        private bool bodyContactDisabled,previousCantHit;

        private void PlaceVolley(int age)
        {
            if(age<30 || age>67) return;
            var actor=pilot.actor;
            if(age==30)
            {
                returnTo=actor.Player.transform.position;
                if(room.Host)
                {
                    previousCantHit=Boss.Instance.CantHitPlayer;
                    Boss.Instance.CantHitPlayer=true;
                    bodyContactDisabled=true;
                }
            }
            if(age==67)
            {
                HeroPlaytestTest.At(actor,returnTo);
                RestoreBodyContact();
                return;
            }
            // Wait between the incoming rays, then intersect all three at their shared origin.
            var target=opening[0].Origin;
            if(age<66) target-=opening[0].Direction*2.4f;
            Player.Rigidbody2D.linearVelocity=Vector2.zero;
            HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)(target-SuikaPatternTest.Center(pilot.heart)));
        }

        private void RestoreBodyContact()
        {
            if(!bodyContactDisabled) return;
            if(Boss.Instance) Boss.Instance.CantHitPlayer=previousCantHit;
            bodyContactDisabled=false;
        }

        private int awardExp;
        private object? beforeReward;

        private int rewardLevel,rewardThreshold;
        private void CaptureReward()
        {
            if(pilot.HostRepeat)
            {
                var p=pilot.actor.Player;
                rewardLevel=p.MaxLevel-(room.Host?1:0);
                p.CurLevel=rewardLevel;
                if(room.Host)
                {
                    rewardThreshold=Player.NeedExp[rewardLevel];
                    p.CurExp=rewardThreshold-4;
                }
                if(p.CurLevel!=rewardLevel || p.CurExp!=(room.Host?rewardThreshold-4:0) || p.ExpRate!=1)
                    throw new InvalidOperationException("Unexpected level cap setup");
            }
            else if(pilot.RepeatRescue)
            {
                var p=pilot.actor.Player;
                rewardLevel=p.CurLevel;
                rewardThreshold=Player.NeedExp[rewardLevel];
                // Seed at base rate, then use the native per-30-coin multiplier.
                p.CurExp=rewardThreshold-4;
                BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data.CoinInner=room.Host?150:300;
                p.ExpGetRateCoinOpen=1;
                if(p.CurExp!=rewardThreshold-4 || p.ExpRate!=(room.Host?1.5f:2f))
                    throw new InvalidOperationException($"Unexpected reward setup {p.CurExp}/{rewardThreshold} rate={p.ExpRate}");
            }
            if(pilot.Play) playExp=pilot.actor.Player.CurExp;
            beforeReward=Snapshot();
        }

        private void OnStageEnd(object[] args)
        {
            if((pilot.OutputTerminal || pilot.GuestDeadline) && (Player)args[0]!=pilot.actor.Player) throw new InvalidOperationException("Unexpected stage recipient");
            if(pilot.OutputPilot) RecordOutputEnd();
            CaptureReward();
            Plugin.Log.LogInfo($"HIT before reward {JsonConvert.SerializeObject(beforeReward)} award={awardExp}");
        }

        private void DrainDamage()
        {
            for(int i=pendingDamage.Count-1;i>=0;i--)
            {
                var task=pendingDamage[i];
                if(!task.IsCompleted) continue;
                task.GetAwaiter().GetResult();
                pendingDamage.RemoveAt(i);
            }
            if(clockHeld && pendingDamage.Count==0)
            {
                Boss.Instance.StageDuration=true;
                clockHeld=false;
            }
        }

        private void CheckStageDamage(int age)
        {
            var p=pilot.actor.Player;
            DrainDamage();
            if(!pilot.FreeTrial && !pilot.MenuPilot && age==66 && concurrent!=3)
                throw new InvalidOperationException($"Expected three opening hits at {age}, got {concurrent}, HP={p.CurHP}");
            if(p.CurHP!=pilot.health-losses)
            {
                if(p.CurHP!=pilot.health-losses-1 || p.CurHP<1 || !p.Invincible || p.InvincibleTime<=0 ||
                    expirySteps.Count!=losses || !pilot.FreeTrial && age<66)
                    throw new InvalidOperationException($"Invalid loss at {age} HP={p.CurHP} prior={losses} protection={p.InvincibleTime}");
                losses++;
                damageSteps.Add(age);
                Plugin.Log.LogInfo($"HIT stage P{pilot.actor.Id} tick={age} HP={p.CurHP} requests={starts} pending={pendingDamage.Count}");
            }
            if(!p.Invincible && expirySteps.Count<losses) expirySteps.Add(age);
            // Stage exit can award experience on the host after the last combat step.
            bool combat=beforeReward==null && !CoopSession.Finished;
            if(invalidEvent || resolved!=losses || deductions!=losses ||
                combat && (Player.HitTimes-hitBaseline!=losses || GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=losses ||
                    !pilot.Play && p.CurExp!=0 || losses>0 && (p.StageNoHit!=0 || Player.AllStageNoHit!=0) ||
                    !pilot.Play && room.Host && Boss.Instance.InCombat && Boss.Instance.CurHP!=130))
                throw new InvalidOperationException($"Stage damage mismatch {age} loss={losses} events={starts}/{resolved}/{deductions} invalid={invalidEvent} {JsonConvert.SerializeObject(Snapshot())}");
        }

        private void PlaceSingle(int age)
        {
            var actor=pilot.actor;
            int offset=age-HitAge;
            if(offset==0) returnTo=actor.Player.transform.position;
            if(offset is 0 or 1 or 10 or 11)
            {
                var target=opening[0].Position(age);
                HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)(target-SuikaPatternTest.Center(pilot.heart)));
            }
            else if(offset is 2 or 12) HeroPlaytestTest.At(actor,returnTo);
        }

        private void CheckHitStep()
        {
            int age=Step-opening[0].Born;
            if(stoppedAt!=0)
            {
                if(trace.Count!=entriesAtStop || local.Values.Any(s=>s.View.Probe.gameObject.activeSelf) ||
                    pilot.reference.Any(p=>p.gameObject.activeSelf))
                    throw new InvalidOperationException("Local contacts resumed after stop");
                if(age==stoppedAt && stepsStopped==0)
                    stoppedDistance=Vector2.Distance(SuikaPatternTest.Center(pilot.heart),stoppedPoint);
                if(local.Count>0) stepsStopped++;
            }
            else if(!room.Host && age is >0 and <=ReferenceSteps) CompareReference(age);
            if(age is 47 or 48)
            {
                var shot=opening[2];
                var circle=room.Host?shot.Bullet.GetComponentInChildren<CircleCollider2D>():shot.View.Probe.GetComponent<CircleCollider2D>();
                float gap=Vector2.Distance(SuikaPatternTest.Center(pilot.heart),SuikaPatternTest.Center(circle))
                    -SuikaPatternTest.Radius(pilot.heart)-SuikaPatternTest.Radius(circle);
                if(age==47) outsideGap=gap;
                else insideGap=gap;
            }
            if(pilot.SingleDamage) CheckDamage(age);
            if(pilot.TraceTrial ? pilot.actor.Dead : pilot.Rescue && !FreeGuest) CheckRescue(age);
            else if(pilot.StageDamage) CheckStageDamage(age);
            if(!pilot.DamagePilot && (events!=0 || !initial.Equals(Snapshot())) || room.Host && nativeCalls!=eligible)
                throw new InvalidOperationException($"Hit isolation failed {events}/{nativeCalls}/{eligible} {JsonConvert.SerializeObject(initial)} -> {JsonConvert.SerializeObject(Snapshot())}");
        }

        private void HitInput()
        {
            if(pressed==0 && Step-opening[0].Born>=84)
            {
                pressed=Step;
                GameInput.Apply(new GameInput {MouseAim=true,Sprint=1});
            }
            else if(pressed>0 && Step>pressed)
            {
                pressed=-1;
                GameInput.Apply(new GameInput {MouseAim=true});
            }
        }

        // Move only the isolated actor before simulation. Unity supplies every enter.
        internal void Place()
        {
            if(pilot.TraceTrial || batches==0 || !room.Host && playbackStart==0) return;
            int age=Step-opening[0].Born;
            if(stoppedAt!=0)
            {
                if(age==stoppedAt)
                    HeroPlaytestTest.At(pilot.actor,pilot.actor.Player.transform.position+
                        (Vector3)(stoppedPoint-SuikaPatternTest.Center(pilot.heart)));
                return;
            }
            if(pilot.StageDamage)
            {
                if(pilot.GuestDeadline) PlaceDeadline(age);
                else if(pilot.OutputTerminal) PlaceTerminal(age);
                else if(pilot.OutputRace) PlaceRace(age);
                else if(pilot.Rescue) PlaceRescue(age);
                else if(!pilot.MenuPilot) PlaceVolley(age);
                else if(pilot.MenuRace && menus.Count==2 && Step==pauseTarget)
                    PlaceContact(pilot.actor.Player,true);
                return;
            }
            if(pilot.SingleDamage)
            {
                PlaceSingle(age);
                return;
            }
            if(age<30 || age>135) return;
            var actor=pilot.actor;
            if(age==30) returnTo=actor.Player.transform.position;
            int id=-1;
            if(age==(room.Host?34:37) || age==(room.Host?35:38)) id=0;
            if(age>=(room.Host?44:41) && age<=46) id=1;
            if(age is >=47 and <=50 or 52 or 53) id=2;
            if(age>=84)
            {
                if(Player.CurrentState.State==State.Sprint && sprintAge==0)
                {
                    sprintAge=age;
                    id=0;
                }
                if(sprintAge>0 && Player.CurrentState.State==State.Normal)
                {
                    if(actor.Player.Invincible && protectedAge==0) protectedAge=age;
                    if(protectedAge>0)
                    {
                        if(!actor.Player.Invincible && expiredAge==0) expiredAge=age;
                        if(expiredAge==0 || age<=expiredAge+2 || age==expiredAge+4) id=0;
                    }
                }
            }
            if(id<0)
            {
                if(age is 36 or 39 or 51 or 54 || sprintAge>0 && age==sprintAge+1 ||
                    expiredAge>0 && (age==expiredAge+3 || age==expiredAge+5))
                    HeroPlaytestTest.At(actor,returnTo);
                return;
            }
            var shot=opening[id];
            var target=shot.Position(age);
            if(age is 47 or 48)
            {
                Player.Rigidbody2D.linearVelocity=Vector2.zero;
                target+=Vector2.right*(.512f+SuikaPatternTest.Radius(pilot.heart)+(age==47 ? .08f : -.08f));
            }
            HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)(target-SuikaPatternTest.Center(pilot.heart)));
        }

        private void VerifyHits()
        {
            if(pilot.DemoPlay) return;
            CheckHitStep();
            var expected=new[]
            {
                (0,room.Host?34:37,State.Normal,false),
                (1,room.Host?44:41,State.Normal,false),
                (2,48,State.Normal,false),
                (2,52,State.Normal,false),
                (0,sprintAge,State.Sprint,true),
                (0,protectedAge,State.Normal,true),
                (0,expiredAge+4,State.Normal,false)
            };
            var amounts=Array.ConvertAll(new[]{0f,.5f,1f,1.5f},ProjectileDamagePatch.Amount);
            AuditListeners();
            if(pilot.HostRepeat)
            {
                var capped=pilot.actor.Player;
                float prior=capped.CurExp;
                capped.CurExp+=awardExp;
                if(capped.CurExp!=prior || capped.CurLevel!=capped.MaxLevel)
                    throw new InvalidOperationException("Native level cap accepted another award");
            }
            var result=new {epoch,actor=pilot.actor.Id,initial,events,owners,nativeCalls,eligible,sprintAge,protectedAge,expiredAge,
                timing=pilot.ReviveTiming || pilot.RepeatRescue || pilot.MenuRecovery?new {cutoff,survivorReady,localCutoff,localPending,localWait,
                    pauseStart,pauseEnd,heldAtExpiry,pilot.pauses,pilot.pausedSteps,
                    commitPaused,commitResumed,pauseTarget,peerPausedStep,resumedStep,guestPause,revivals,duplicates,controls=received.Keys.Select(k=>k.ToString()).ToArray()}:null,
                defeat=pilot.Wipe?new {cutoff,cutoffPending,decisionTick,teamDown,survivorReady,commandSent,
                    peerDown=PeerDown,localDown=pilot.actor.Dead,CoopSession.Result}:null,
                rescue=pilot.Rescue?new {Life,PeerLife,dying,downStep,restoredStep,downSeconds,hostWait,remoteWait,
                    downSamples,protectedEntries,protectionEnded,postHit,peerHiddenSteps,peerVisibleSteps,
                    x=spawn.x,y=spawn.y,handshake,peerRestored,restoredEnergy,restoredHP}:null,
                volley=pilot.StageDamage?new {requests,concurrent,withheld,starts,resolved,deductions,losses,
                    damageSteps,expirySteps,hitEvents,awardExp,rewardThreshold,beforeReward,final=Snapshot(),pending=pendingDamage.Count,
                    hitDelta=Player.HitTimes-hitBaseline,statisticsDelta=GameManager.StatisticsMgr.HitTimes-statisticsBaseline}:null,
                damage=pilot.SingleDamage?new {hitAge=HitAge,peerAt,appliedAge,expiredAt,firstTimer,hitEvents,
                    final=Snapshot(),hitDelta=Player.HitTimes-hitBaseline,statisticsDelta=GameManager.StatisticsMgr.HitTimes-statisticsBaseline}:null,
                proof=room.Host?null:new {confirmed,minLead,minEndLead,referenceSamples,
                    startAfter=playbackStart-firstStep,stoppedAt,stopThrough,disabled,entriesAtStop,stepsStopped,
                    stoppedDistance=stoppedAt==0?(float?)null:stoppedDistance,
                    referenceCalls,referenceError,entries=pilot.reference.Select(p=>p.Entries).ToArray()},
                outsideGap,insideGap,amounts,trace};
            var json=JsonConvert.SerializeObject(result);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,pilot.ReviveTiming || pilot.RepeatRescue?$"timing-{epoch}.json":pilot.Wipe?$"wipe-{epoch}.json":"hit.json"),json);
            Plugin.Log.LogInfo("HIT "+json);
            if(!room.Host && (referenceSamples!=Math.Min(confirmed,ReferenceSteps)*3 || referenceError>.002f ||
                (!pilot.DamagePilot && referenceCalls!=5) || minLead<1 || minEndLead<1 ||
                (pilot.WaveMode=="hit-stop"
                    ? stoppedAt!=FaultTick || stopThrough!=FaultTick-1 || disabled==0 ||
                      stepsStopped<2 || stoppedDistance>=.512f || confirmed<=stoppedAt
                    : stoppedAt!=0)))
                throw new InvalidOperationException("Missing hit proof");
            if(pilot.StageDamage)
            {
                var player=pilot.actor.Player;
                if(pilot.HostRepeat)
                {
                    // CurExp retains the excess on reaching MaxLevel and ignores subsequent writes.
                    if(beforeReward==null || awardExp!=5 || player.CurLevel!=player.MaxLevel ||
                        player.CurExp!=(room.Host?awardExp-4:0))
                        throw new InvalidOperationException($"Invalid level cap {player.CurLevel}/{player.CurExp}");
                }
                else if(pilot.RepeatRescue)
                {
                    if(beforeReward==null || awardExp!=5 || player.CurLevel!=rewardLevel+1 ||
                        player.CurExp!=awardExp*(room.Host?1.5f:2f)-4)
                        throw new InvalidOperationException($"Invalid rollover {player.CurLevel}/{player.CurExp}");
                }
                else if(player.CurExp!=(pilot.Wipe?0:awardExp) ||
                    !pilot.Wipe && (awardExp<=0 || beforeReward==null))
                    throw new InvalidOperationException($"Unexpected pilot experience {pilot.actor.Player.CurExp}/{awardExp}");
                if(pendingDamage.Count!=0) throw new InvalidOperationException("Pending damage at result");
                if(pilot.Rescue && !pilot.MenuFault)
                {
                    VerifyRescue();
                    return;
                }
                if(pilot.MenuPilot)
                {
                    VerifyMenus();
                    return;
                }
                if(concurrent!=3 || losses<2 || requests.Count+withheld!=eligible ||
                    starts!=requests.Count || resolved!=losses || deductions!=losses || expirySteps.Count<losses-1 ||
                    !room.Host && (trace.Count!=contacts || Won!=true))
                    throw new InvalidOperationException("Missing stage hit evidence");
                return;
            }
            if(pilot.SingleDamage)
            {
                var point=firstEntries.Where(e=>e.id==0).ToArray();
                if(!Submitted || peerAt==0 || appliedAge==0 || expiredAt==0 || events!=HitOrder.Length || invalidEvent ||
                    !point.Contains((0,HitAge,State.Normal,false)) || !point.Contains((0,HitAge+10,State.Normal,true)) ||
                    !room.Host && trace.Count!=contacts)
                    throw new InvalidOperationException("Missing single hit evidence");
                return;
            }
            if(sprintAge==0 || protectedAge<=sprintAge || expiredAge<=protectedAge ||
                outsideGap<=0 || insideGap>=0 || !firstEntries.SequenceEqual(expected) ||
                !amounts.SequenceEqual(new[]{1,0,1,1}) || !room.Host && trace.Count!=contacts)
                throw new InvalidOperationException("Missing local hit coverage");
        }
    }
}
#endif
