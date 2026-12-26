#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Pool;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private StageRun? stage;
    internal void ReceiveStageResult(bool won)=>stage!.Won=won;

    // One life per round. Epoch and the ordered channel are handled by MovementControl.
    private sealed partial class StageRun
    {
        private sealed class Replica
        {
            internal GameObject Root=null!;
            internal WaveContact Probe=null!;
            internal ProjectileEffects Effects;
        }

        private sealed class Shot
        {
            internal int Id,Born,Age,End;
            internal float Damage;
            internal int Enters,ExpectedStep,HostBorn,FilterBalance;
            internal bool Reverse,Visible;
            internal Vector2 Origin,Direction;
            internal Bullet Bullet=null!;
            internal uint Life,Loan;
            internal Replica View=null!;
            internal Vector2 Position(int age)=>SuikaPatternTest.Position(Origin,Direction,age);
        }

        private readonly MovementPilotTest pilot;
        private readonly NetworkSession room;
        private readonly uint epoch;
        private readonly Dictionary<Bullet,Shot> native=new();
        private readonly Dictionary<int,Shot> local=new();
        private readonly List<int> expired=new();
        private readonly Shot[] pending=new Shot[3];
        private ObjectPool<Replica>? pool;
        private int batches,created,ended,peak,visible,samples,contacts,earlyEnds,lateStarts,lateEnds;
        private int switches,crossing,overlap,clearCount,firstStep,maxLate,reverseCount;
        private bool currentReverse,lastReverse,closed,clearing;
        internal bool? Won;
        private int expectedSamples,incomplete,waitingAtClose;
        private Transform? source;
        private float maxError,remaining;
        private bool Settle=>pilot.StageDamage || pilot.OutputPilot;
        private int Step=>pilot.StartedSteps;

        internal StageRun(MovementPilotTest owner)
        {
            pilot=owner;
            room=owner.room;
            epoch=room.Epoch;
        }

        internal void Prepare(GameObject template,CircleCollider2D shape)
        {
            pool=new ObjectPool<Replica>(()=>
            {
                var root=Object.Instantiate(template,template.transform.parent);
                root.SetActive(false);
                root.transform.SetParent(null,false);
                return new Replica {Root=root,Probe=pilot.Probe(shape),Effects=new ProjectileEffects(root)};
            },actionOnRelease:view=>
            {
                view.Probe.gameObject.SetActive(false);
                view.Probe.Entries=0;
                view.Effects.Release(view.Root);
            },actionOnDestroy:view=>
            {
                Object.Destroy(view.Probe.gameObject);
                Object.Destroy(view.Root);
            });
        }

        internal void Emitter(CommonRangeEmitter emitter,bool reverse)
        {
            source=emitter.transform;
            currentReverse=reverse;
        }

        internal bool Owns(GameObject root)=>root.TryGetComponent<Bullet>(out var bullet) &&
            ((native.TryGetValue(bullet,out var shot) && bullet.IsCurrentLifetime(shot.Life) &&
              BaseSingleTon<ObjectPoolManager>.Instance.GetLifetimeVersion(root)==shot.Loan) ||
             (pilot.OutputPilot && ice.TryGetValue(bullet,out var pellet) && pellet.owner==2 &&
              bullet.IsCurrentLifetime(pellet.life)));

        internal Action<Bullet> Capture(Action<Bullet> create)
        {
            var (number,index)=SuikaPatternTest.ClaimPoint();
            return bullet=>
            {
                source=null;
                create(bullet);
                if(epoch!=room.Epoch || !pilot.Open) return;
                if(number!=batches+1 || !source || !bullet || bullet.Velocity!=-15 || closed)
                    throw new InvalidOperationException($"Unexpected fireball {number}/{index}");
                var shot=new Shot {Id=batches*3+index,Born=Step,Origin=source!.position,Reverse=currentReverse,
                    Bullet=bullet,Life=bullet.LifecycleVersion,
                    Loan=BaseSingleTon<ObjectPoolManager>.Instance.GetLifetimeVersion(bullet.gameObject)};
                if(pilot.HitPilot)
                {
                    if(shot.Id<3) opening[shot.Id]=shot;
                    shot.Damage=bullet.Damage;
                    CheckSource(shot);
                }
                native.Add(bullet,shot);
                pending[index]=shot;
                if(index!=2) return;
                var first=pending[0];
                var up=first.Bullet.transform.up;
                float angle=Mathf.Atan2(up.y,up.x);
                var circle=first.Bullet.GetComponentInChildren<CircleCollider2D>();
                float radius=circle.radius*Mathf.Abs(circle.transform.lossyScale.x);
                float scale=first.Bullet.transform.lossyScale.x;
                for(int i=0;i<3;i++)
                {
                    var item=pending[i];
                    item.Direction=SuikaPatternTest.Direction(angle,i);
                    if(item.Born!=Step || item.Reverse!=first.Reverse || item.Origin!=first.Origin ||
                        Vector2.Distance(item.Position(0),item.Bullet.transform.position)>.002f)
                        throw new InvalidOperationException($"Split or divergent fireball batch {number}/{i}");
                }
                BeginBatch(first.Reverse,native.Values.Any(s=>s.Reverse!=first.Reverse));
                pilot.Send(Control.StageStart,w=>
                {
                    if(pilot.OutputPilot)
                    {
                        aimPoint=core.bounds.center;
                        w.Put(aimPoint.x);w.Put(aimPoint.y);
                    }
                    w.Put(number);w.Put(first.Reverse);w.Put(first.Origin.x);w.Put(first.Origin.y);
                    w.Put(angle);w.Put(radius);w.Put(scale);w.Put(Time.fixedDeltaTime);
                    if(pilot.HitPilot)
                    {
                        w.Put(first.Born-firstStep);
                        foreach(var item in pending) w.Put(item.Damage);
                    }
                });
            };
        }

        private void BeginBatch(bool reverse,bool previousAlive)
        {
            if(batches==0 && (pilot.HitPilot || pilot.OutputPilot)) BeginHits();
            if(batches==0)
            {
                firstStep=Step;
                Plugin.BootMark("wave");
            }
            else if(lastReverse!=reverse)
            {
                switches++;
                if(previousAlive) crossing++;
            }
            if(batches==0 || lastReverse!=reverse)
                Plugin.Log.LogInfo($"STAGE epoch={epoch} batch={batches+1} step={Step} reverse={reverse} previousAlive={previousAlive}");
            lastReverse=reverse;
            batches++;
            if(reverse) reverseCount+=3;
            created+=3;
            peak=Math.Max(peak,created-ended);
        }

        internal void Recycle(Bullet bullet)
        {
            if(pilot.OutputPilot && ice.Remove(bullet,out var pellet))
            {
                iceEnded++;
                if(pellet.owner==2) pilot.Send(Control.IceEnd,w=>w.Put(pellet.id));
                return;
            }
            if(!native.TryGetValue(bullet,out var shot)) return;
            native.Remove(bullet);
            ended++;
            if(shot.Age<190) earlyEnds++;
            pilot.Send(Control.StageEnd,w=>{w.Put(shot.Id);w.Put(shot.Age+1);});
        }

        internal void Receive(Control kind,NetDataReader r,float clock)
        {
            if(closed) throw new InvalidDataException("Fireball after terminal message");
            if(traceFailure!=null && kind!=Control.StageClosed)
            {
                r.SkipBytes(r.AvailableBytes);
                return;
            }
            if(kind==Control.Trace)
            {
                ReceiveProof(r);
                return;
            }
            if(kind==Control.StageClosed)
            {
                Protocol.Require(r,12);
                int total=r.GetInt();
                clearCount=r.GetInt();
                expectedSamples=r.GetInt();
                if(Settle)
                {
                    Protocol.Require(r,4);
                    awardExp=r.GetInt();
                    if(awardExp<0 || awardExp>5) throw new InvalidDataException("Invalid pilot award");
                }
                waitingAtClose=local.Count;
                if(pilot.GuestDeadline)
                {
                    Protocol.Require(r,1);
                    deadlineAborted=r.GetBool();
                }
                if(traceFailure!=null ? !deadlineAborted || total<created : total!=created || local.Values.Any(s=>s.End==0))
                    throw new InvalidDataException("Incomplete fireball termination");
                closed=true;
                return;
            }
            if(kind==Control.StageEnd)
            {
                Protocol.Require(r,8);
                int id=r.GetInt(),end=r.GetInt();
                if(!local.TryGetValue(id,out var shot) || shot.End!=0 || end<1 || end>220)
                    throw new InvalidDataException($"Unexpected fireball end {id}/{end}");
                if(pilot.HitPilot)
                {
                    if(pilot.TraceTrial && shot.HostBorn+end-1>confirmed)
                    {
                        StopTrace("end");
                        return;
                    }
                    if(shot.HostBorn+end-1!=confirmed)
                        throw new InvalidDataException($"End {id} inconsistent with completed physics {shot.HostBorn}+{end}-1 vs {confirmed}");
                    minEndLead=Math.Min(minEndLead,end-shot.Age);
                }
                shot.End=end;
                if(end<191) earlyEnds++;
                if(shot.Age>=end)
                {
                    lateEnds++;
                    maxLate=Math.Max(maxLate,shot.Age-end+1);
                    Retire(shot);
                }
                return;
            }
            if(pilot.OutputPilot)
            {
                Protocol.Require(r,8);
                aimPoint=new Vector2(Protocol.Float(r),Protocol.Float(r));
            }
            Protocol.Require(r,pilot.HitPilot?45:29);
            int number=r.GetInt();
            bool reverse=r.GetBool();
            var origin=new Vector2(Protocol.Float(r),Protocol.Float(r));
            float angle=Protocol.Float(r),radius=Protocol.Float(r),scale=Protocol.Float(r),dt=Protocol.Float(r);
            int elapsed=Mathf.RoundToInt((pilot.Now-clock)/Time.fixedDeltaTime);
            if(number!=batches+1 || Mathf.Abs(radius-.512f)>.001f || scale<=0 || scale>2 ||
                Mathf.Abs(dt-Time.fixedDeltaTime)>.000001f || elapsed< -(pilot.DemoPlay?60:10) || elapsed>(pilot.DemoPlay?60:10))
                throw new InvalidDataException($"Invalid fireball batch {number}, elapsed={elapsed}");
            if(!pilot.HitPilot && elapsed>pilot.DelaySteps) lateStarts++;
            int hostBorn=pilot.HitPilot?r.GetInt():0;
            if(pilot.TraceTrial && hostBorn>confirmed+1)
            {
                r.SkipBytes(r.AvailableBytes);
                StopTrace("birth");
                return;
            }
            if(pilot.HitPilot && (hostBorn<confirmed || hostBorn>confirmed+1 || playbackStart!=0 && hostBorn<Step-playbackStart))
                throw new InvalidDataException($"Unaligned birth {hostBorn}/{confirmed} at {Step}");
            BeginBatch(reverse,local.Values.Any(s=>s.Reverse!=reverse));
            for(int i=0;i<3;i++)
            {
                var view=pool!.Get();
                var shot=new Shot {Id=(number-1)*3+i,Born=Step-elapsed+pilot.DelaySteps,
                    Origin=origin,Direction=SuikaPatternTest.Direction(angle,i),Reverse=reverse,View=view};
                if(pilot.HitPilot)
                {
                    if(shot.Id<3) opening[shot.Id]=shot;
                    shot.HostBorn=hostBorn;
                    shot.Born=playbackStart+hostBorn;
                    shot.Damage=Protocol.Float(r);
                    view.Probe.ShotId=shot.Id;
                }
                view.Root.transform.localScale=Vector3.one*scale;
                view.Root.transform.up=shot.Direction;
                view.Probe.GetComponent<CircleCollider2D>().radius=radius;
                local.Add(shot.Id,shot);
            }
        }

        private void Retire(Shot shot)
        {
            if(shot.Age!=shot.End-1) incomplete++;
            contacts+=shot.View.Probe.Entries;
            pool!.Release(shot.View);
            local.Remove(shot.Id);
            ended++;
        }

        internal void BeforePhysics()
        {
            if(pilot.OutputPilot) MoveIce();
            if(pilot.HitPilot)
            {
                if(playbackStart==0)
                {
                    if(confirmed<(pilot.StageDamage?10:StartConfirmations)) return;
                    playbackStart=Step-1;
                    foreach(var item in local.Values) item.Born=playbackStart+item.HostBorn;
                }
                GateContacts(Step-playbackStart);
            }
            foreach(var shot in local.Values)
            {
                int age=Step-shot.Born;
                if(age<=0) continue;
                if(shot.End!=0 && age>=shot.End)
                {
                    expired.Add(shot.Id);
                    continue;
                }
                if(age>220) throw new TimeoutException("Missing fireball end "+shot.Id);
                if(pilot.HitPilot && stoppedAt==0) MoveReference(shot,age);
                var view=shot.View;
                view.Root.transform.position=view.Probe.transform.position=shot.Position(age);
                if(shot.Age==0)
                {
                    if(stoppedAt==0) view.Probe.gameObject.SetActive(true);
                    view.Effects.Activate(view.Root);
                }
                shot.Age=age;
                samples++;
            }
            foreach(int id in expired) Retire(local[id]);
            expired.Clear();
        }

        internal void AfterPhysics()
        {
            if(pilot.HitPilot && batches>0 && (room.Host ? !closed : playbackStart!=0))
            {
                if(pilot.OutputRace && room.Host) ResolveHeldContender();
                CheckHitStep();
                if(room.Host && Step>firstStep) SendProof();
            }
            if(!room.Host) return;
            foreach(var shot in native.Values)
            {
                if(Step<=shot.Born) continue;
                if(pilot.HitPilot) CheckSource(shot);
                shot.Age=Step-shot.Born;
                float error=Vector2.Distance(shot.Position(shot.Age),shot.Bullet.transform.position);
                maxError=Mathf.Max(maxError,error);
                samples++;
            }
        }

        internal void Observe(Camera camera)
        {
            if(room.Host) return;
            if(pilot.OutputPilot) ObserveIce();
            int directions=0;
            foreach(var shot in local.Values)
            {
                if(shot.Age==0) continue;
                int bit=shot.Reverse?2:1;
                if(shot.Visible && (directions&bit)!=0) continue;
                foreach(var particle in shot.View.Effects.Particles)
                {
                    if(!particle.GetComponent<ParticleSystemRenderer>().isVisible || !room.World.ParticleInView(camera,particle)) continue;
                    if(!shot.Visible) visible++;
                    shot.Visible=true;
                    directions|=bit;
                    break;
                }
            }
            if(directions==3) overlap++;
        }

        internal void Tick()
        {
            if(pilot.HitPilot && !pilot.DamagePilot && batches>0 && (room.Host || playbackStart!=0)) HitInput();
            if(pilot.OutputPilot && batches>0 && !closed && !CoopSession.Finished) FireInput();
            if(pilot.Rescue && batches>0 && !closed) TickRescue();
            if(room.Host && !closed)
            {
                if(Boss.Instance && Boss.Instance.InCombat) remaining=Boss.Instance.CurrentDurationTime;
                if(!clearing && (teamDown || deadlineAborted || epoch==1 && !Settle &&
                    (pilot.HitPilot ? batches>0 && Step-firstStep>=215 : batches>=12)))
                {
                    clearing=true;
                    clearCount=native.Count;
                    EventMgr.ExecuteEvent(EventName.StopEnemyAllEmitter);
                    EventMgr.ExecuteEvent(EventName.DesAllEnemyBullets);
                    Plugin.Log.LogInfo($"STAGE early clear {clearCount}, remaining={native.Count}");
                }
                if(!clearing && !CoopSession.Finished) return;
                if(pilot.DemoPlay && native.Count!=0)
                {
                    EventMgr.ExecuteEvent(EventName.StopEnemyAllEmitter);
                    EventMgr.ExecuteEvent(EventName.DesAllEnemyBullets);
                }
                if(!pilot.DemoPlay && native.Count!=0) throw new InvalidOperationException($"Uncleared native shots {native.Count}");
                if(pilot.MovingPlay)
                {
                    // The final volley can still be in flight when the result freezes physics.
                    foreach(var bullet in ice.Keys.ToArray()) AssetUtil.Recycle(bullet);
                }
                closed=true;
                expectedSamples=samples;
                pilot.Send(Control.StageClosed,w=>{
                    w.Put(created);w.Put(clearCount);w.Put(samples);
                    if(Settle) w.Put(teamDown || deadlineAborted?0:awardExp);
                    if(pilot.GuestDeadline) w.Put(deadlineAborted);
                });
                if(teamDown) CoopSession.Complete(false);
            }
            if(!closed || local.Count!=0 || pilot.TraceTrial && pendingDamage.Count!=0) return;
            // Result freezes Unity. Let the delayed guest timeline consume the final ordered ends first.
            if(!room.Host && !deadlineAborted && (epoch==2 || Settle))
            {
                if(!Won.HasValue) return;
                if(Settle && Won.Value)
                {
                    // Only the host runs Boss stage exit. Apply its base award through the native setter.
                    CaptureReward();
                    pilot.actor.Player.CurExp+=awardExp;
                }
                CoopSession.Complete(Won.Value);
            }
            if(pilot.OutputPilot) VerifyOutput();
            if(pilot.HitPilot && !pilot.OutputRace) VerifyHits();
            var result=new {epoch,room.Host,menus=pilot.MenuPilot?menus:null,lateTarget,lateAt,staleOffers,batches,created,ended,peak,visible,samples,contacts,earlyEnds,
                expectedSamples,incomplete,waitingAtClose,lateStarts,lateEnds,maxLate,switches,crossing,overlap,clearCount,firstStep,maxError,remaining,
                forward=created-reverseCount,reverse=reverseCount,room.World.RegisteredFireballs,
                poolActive=pool?.CountActive??0,poolSize=pool?.CountAll??0,health=pilot.actor.Player.CurHP,
                CoopSession.Finished,CoopSession.Result};
            var json=JsonConvert.SerializeObject(result);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"stage-{epoch}.json"),json);
            Plugin.Log.LogInfo("STAGE REPORT "+json);
            if(created==0 || created!=ended+abandoned || result.poolActive!=0 || result.RegisteredFireballs!=0 ||
                abandoned==0 && samples!=expectedSamples || incomplete!=0 || lateEnds!=0 || lateStarts!=0 ||
                maxError>.002f || !pilot.OutputRace && result.health!=(pilot.MenuFault?(LocalVictim?restoredHP:pilot.health):pilot.Wipe?0:pilot.RepeatRescue && room.Host!=pilot.HostRepeat?pilot.health:pilot.HostRepeat?restoredHP:pilot.Rescue?restoredHP-1:pilot.health-(pilot.StageDamage?losses:pilot.SingleDamage?1:0)) ||
                epoch==1 && !Settle && (clearCount==0 || !pilot.HitPilot && earlyEnds!=clearCount || CoopSession.Finished) ||
                pilot.Wipe && (!CoopSession.Finished || clearCount==0 || CoopSession.Result!=CoopText.Get("boss.defeat")) ||
                !deadlineAborted && !pilot.Wipe && (epoch==2 || Settle) && (!CoopSession.Finished || !pilot.BreakPilot && (switches<2 || crossing==0 || !room.Host && overlap==0)))
                throw new InvalidOperationException("Full stage verification failed");
            pilot.done=true;
            pilot.Send(Control.Done);
        }

        internal void Dispose()
        {
            if(pilot.OutputTerminal && epoch==1 && room.Host && RetryReady) RetireRetry();
            // No guest Boss to retire the native follower before Player.Instance is cleared.
            if(pilot.ItemTrial && !room.Host && batches>0) EventMgr.ExecuteEvent(EventName.BossDes);
            ReleaseContinue();
            if(batches>0 && (pilot.HitPilot || pilot.OutputPilot)) UnsubscribeHits();
            if(pilot.HitPilot)
            {
                if(!room.Host)
                {
                    if(referenceBullet) UnityEngine.Object.Destroy(referenceBullet.gameObject);
                    foreach(var probe in pilot.reference) if(probe) UnityEngine.Object.Destroy(probe.gameObject);
                }
            }
            if(room.Host) SuikaPatternTest.ResetPoints();
            foreach(var shot in local.Values) pool!.Release(shot.View);
            pool?.Dispose();
            if(pilot.OutputPilot) DisposeIce();
        }
    }
}
#endif
