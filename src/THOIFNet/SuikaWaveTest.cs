#if THOIFNET_TEST
using System;
using System.Collections;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// The guest has one real PlayerCore. Both probes are untagged triggers without Bullet scripts.
internal sealed class WaveContact : MonoBehaviour
{
    internal Collider2D Heart=null!;
    internal int Entries,ShotId;
    private void OnTriggerEnter2D(Collider2D other)
    {
        if(other!=Heart) return;
        Entries++;
        if(NetworkSession.Instance?.Pilot is {HitPilot:true,Open:true} pilot)
            pilot.LocalEntry(ShotId,other);
    }
}

internal sealed partial class MovementPilotTest
{
    internal readonly string? WaveMode=Environment.GetEnvironmentVariable("THOIFNET_SUIKA_WAVE");
    internal bool SingleDamage=>WaveMode=="hit-one" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool ReviveTiming=>WaveMode=="hit-timing" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool Wipe=>ReviveTiming && room.Epoch==1 || WaveMode=="hit-wipe" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool HostRepeat=>WaveMode=="hit-host" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool RepeatRescue=>HostRepeat || WaveMode=="hit-repeat" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool MenuLink=>WaveMode=="hit-link" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool MenuRecovery=>MenuLink || WaveMode=="hit-recover" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool MenuFault=>MenuRecovery || WaveMode=="hit-fault" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool Rescue=>GuestDeadline || OutputTerminal && room.Epoch>=2 || OutputRace && room.Epoch==2 || MenuFault || RepeatRescue || ReviveTiming || Wipe || WaveMode=="hit-revive" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool MenuRace=>WaveMode=="hit-race" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool MenuLoss=>WaveMode is "hit-silence" or "hit-crash" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool MenuPilot=>MenuLoss || MenuFault || MenuRace || WaveMode=="hit-menu" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool StageDamage=>MenuPilot || Rescue || WaveMode=="hit-stage" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool DamagePilot=>SingleDamage || StageDamage;
    internal bool HitPilot=>WaveMode is "hit" or "hit-stop" || DamagePilot;
    internal bool OutputLife=>WaveMode=="output-life" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool OutputRace=>GuestDeadline || OutputTerminal || OutputLife || WaveMode=="output-race" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool BreakPilot=>OutputRace || WaveMode=="output-break" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool OutputPilot=>BreakPilot || WaveMode=="output" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool FullStage=>WaveMode=="stage" || HitPilot || OutputPilot;
    internal bool BossPilot=>FullStage || WaveMode=="boss";
    internal bool WavePilot=>BossPilot || WaveMode is "compare" or "replace";
    private bool Replace=>BossPilot || WaveMode=="replace";
    internal Vector2 PeerAnchor=>mirror.transform.position;
    private int forward,reverse,reverseAt,overlapFramesWithBoss,postWaveFrames;
    private readonly System.Collections.Generic.HashSet<uint> visibleLater=new();
    private readonly uint[] loans=new uint[3];

    internal bool OpeningBullet(GameObject root)
    {
        if(FullStage) return stage!.Owns(root);
        for(int i=0;i<3;i++)
            if(native[i] && native[i].gameObject==root &&
                BaseSingleTon<ObjectPoolManager>.Instance.GetLifetimeVersion(root)==loans[i]) return true;
        return false;
    }

    internal void ObserveEmitter(Transform source)
    {
        if(!Open || !source.TryGetComponent<CommonRangeEmitter>(out var current)) return;
        var skills=Boss.Instance.Stages[0].LoopSkills;
        if(skills[0].AI[0].Emitters.Contains(current))
        {
            emitter=current;
            forward++;
            if(FullStage) stage!.Emitter(current,false);
        }
        else if(skills[1].AI[0].Emitters.Contains(current))
        {
            if(reverse++==0) reverseAt=StartedSteps;
            if(FullStage) stage!.Emitter(current,true);
        }
    }
    // A single batch per Epoch. The reference stream exists only in the comparison run.
    // Comparison waits for reference positions. The parameter-only run needs only start and end.
    private int DelaySteps=>OutputRace && !HitPilot?6:Replace && !HitPilot?2:4;
    private readonly Bullet[] native=new Bullet[3];
    private readonly GameObject[] visuals=new GameObject[3];
    private readonly ProjectileEffects[] effects=new ProjectileEffects[3];

    // Only visual copies use this lifecycle. The host's native bullets own their effects.
    private readonly struct ProjectileEffects
    {
        internal readonly ParticleSystem[] Particles;
        private readonly TrailRenderer[] trails;

        internal ProjectileEffects(GameObject root)
        {
            Particles=root.GetComponentsInChildren<ParticleSystem>(true);
            trails=root.GetComponentsInChildren<TrailRenderer>(true);
        }

        private void ClearTrails()
        {
            foreach(var trail in trails)
            {
                trail.emitting=false;
                trail.Clear();
            }
        }

        internal void Release(GameObject root)
        {
            ClearTrails();
            foreach(var particle in Particles) particle.Stop(true,ParticleSystemStopBehavior.StopEmittingAndClear);
            root.SetActive(false);
        }

        internal void Activate(GameObject root)
        {
            // The caller has already placed the inactive copy at its new spawn.
            ClearTrails();
            root.SetActive(true);
            foreach(var trail in trails)
            {
                trail.Clear();
                trail.emitting=true;
            }
            foreach(var particle in Particles)
            {
                particle.Stop(true,ParticleSystemStopBehavior.StopEmittingAndClear);
                particle.Simulate(0f,true,true,false);
                particle.Play(true);
            }
        }
    }
    private readonly WaveContact[] predicted=new WaveContact[3],reference=new WaveContact[3];
    private readonly Vector2[,] trace=new Vector2[220,3];
    private readonly double[] contactMs=new double[3];
    private readonly int[] contactAt=new int[3],firstVisibleAt=new int[3];
    private readonly double[] firstVisibleMs=new double[3];
    private long frequency;
    private CommonRangeEmitter emitter=null!;
    private CircleCollider2D heart=null!;
    private int requests,births,born=-1,frames,traceCount,ended,stopAt=-1,lead;
    private bool launched,retired;
    private float angle,radius,maxError;
    private Vector2 center;
    private Vector3 home;

    private IEnumerator PrepareWave()
    {
        if(FullStage)
        {
            launched=false;
            forward=reverse=reverseAt=0;
            stage=new StageRun(this);
        }
        BattleOpeningTest.QueryPerformanceFrequency(out frequency);
        heart=actor.Root.GetComponentsInChildren<CircleCollider2D>(true).Single(c=>c.CompareTag("PlayerCore"));
        GameObject? prefab;
        while((prefab=room.World.PilotBulletPrefab(SuikaPatternTest.Fireball))==null) yield return null;
        if(room.Host)
        {
            if(BossPilot) yield break;
            var boss=EquipmentVisuals.Prefab("battle/"+EncounterCatalog.Level.bossId).GetComponent<Boss>();
            var skill=boss.Stages[2].LoopSkills[0];
            var source=(CommonRangeEmitter)skill.AI.Single().Emitters.Single();
            if(source.commonEmitterData.subShootPointCount!=3 || source.commonEmitterData.shootRange.x!=-15)
                throw new InvalidOperationException("Unexpected Suika forward emitter");
            // Only the emitter is active. Use the measured opening origin from 2A.
            emitter=Object.Instantiate(source,new Vector3(0,6,0),Quaternion.identity);
            emitter.gameObject.SetActive(true);
            Plugin.Log.LogInfo($"WAVE emitter {skill.name}/{source.name}");
            yield break;
        }
        var shape=prefab.GetComponentsInChildren<CircleCollider2D>(true).Single();
        if(!shape.isTrigger || shape.offset!=Vector2.zero || !shape.CompareTag("Bullet"))
            throw new InvalidOperationException("Unexpected fireball trigger");
        var template=room.World.PilotTemplate(prefab);
        if(FullStage)
        {
            stage!.Prepare(template,shape);
            if(OutputPilot)
            {
                foreach(var type in new[]{EnumBullet.A6,EnumBullet.A75})
                {
                    GameObject? ice;
                    while((ice=room.World.PilotBulletPrefab((int)type))==null) yield return null;
                    stage.PrepareIce(type,room.World.PilotTemplate(ice));
                }
            }
            if(HitPilot) stage.PrepareReference(prefab,shape);
            yield break;
        }
        for(int i=0;i<3;i++)
        {
            var root=Object.Instantiate(template,template.transform.parent);
            root.SetActive(false);
            root.transform.SetParent(null,false);
            visuals[i]=root;
            effects[i]=new ProjectileEffects(root);
            predicted[i]=Probe(shape);
            if(!Replace) reference[i]=Probe(shape);
        }
    }

    private WaveContact Probe(CircleCollider2D source)
    {
        var root=new GameObject("Suika 30035 contact"){layer=source.gameObject.layer};
        root.SetActive(false);
        var body=root.AddComponent<Rigidbody2D>();
        body.bodyType=source.attachedRigidbody.bodyType;
        body.gravityScale=0;
        body.collisionDetectionMode=source.attachedRigidbody.collisionDetectionMode;
        root.AddComponent<CircleCollider2D>().isTrigger=true;
        var probe=root.AddComponent<WaveContact>();
        probe.Heart=heart;
        return probe;
    }

    private Vector2 Position(int index,int age)=>
        SuikaPatternTest.Position(center,SuikaPatternTest.Direction(angle,index),age);

    internal Action<Bullet> WaveCreation(EnumBullet type,Action<Bullet> create)
    {
        if(FullStage)
            return Open && (int)type==SuikaPatternTest.Fireball?stage!.Capture(create):create;
        if(BossPilot && ((int)type!=SuikaPatternTest.Fireball || requests>=3)) return create;
        if(!launched || (int)type!=SuikaPatternTest.Fireball || requests>=3)
            throw new InvalidOperationException("Unexpected pilot projectile "+type);
        int index=requests++;
        uint epoch=room.Epoch;
        return bullet=>{
            create(bullet);
            if(room.Epoch!=epoch || !Open) return;
            if(births==0) born=StartedSteps;
            if(!bullet || born!=StartedSteps || bullet.Velocity!=-15)
                throw new InvalidOperationException("Split or missing opening volley");
            native[index]=bullet;
            loans[index]=BaseSingleTon<ObjectPoolManager>.Instance.GetLifetimeVersion(bullet.gameObject);
            visuals[index]=bullet.gameObject;
            effects[index]=new ProjectileEffects(bullet.gameObject);
            if(++births!=3) return;
            if(BossPilot && (forward!=3 || reverse!=0 || Boss.Instance.MaxHP!=130 || !Boss.Instance.InCombat))
                throw new InvalidOperationException("Expected first three forward shots of Suika practice");
            center=emitter.transform.position;
            Plugin.Log.LogInfo($"WAVE start step={born} center={center} emitter={emitter.name}");
            var up=native[0].transform.up;
            angle=Mathf.Atan2(up.y,up.x);
            var circle=native[0].GetComponentsInChildren<CircleCollider2D>(true).Single();
            radius=circle.radius*Mathf.Abs(circle.transform.lossyScale.x);
            for(int i=0;i<3;i++)
                if(Vector2.Distance(native[i].transform.position,Position(i,0))>.002f)
                    throw new InvalidOperationException("Opening point mismatch");
            Send(Control.WaveStart,w=>{
                w.Put(born);w.Put(center.x);w.Put(center.y);w.Put(angle);w.Put(radius);
                w.Put(native[0].transform.lossyScale.x);w.Put(Time.fixedDeltaTime);
            });
        };
    }

    internal void WaveRecycle(Bullet bullet)
    {
        if(!room.Host || !Open || retired) return;
        if(FullStage) {stage!.Recycle(bullet);return;}
        int index=Array.IndexOf(native,bullet);
        if(index<0) return;
        native[index]=null!;
        if(++ended==3)
        {
            stopAt=frames+1;
            Send(Control.WaveEnd,w=>w.Put(stopAt));
            retired=true;
        }
    }

    private int localBorn;
    private float arrivalAge;
    private void ReadWave(Control kind,NetDataReader r,float hostStamp)
    {
        if(kind==Control.WaveStart && born<0)
        {
            Protocol.Require(r,28);
            born=r.GetInt();
            center=new Vector2(Protocol.Float(r),Protocol.Float(r));
            angle=Protocol.Float(r);
            radius=Protocol.Float(r);
            float scale=Protocol.Float(r);
            // Native Boss initialization can cost different numbers of fixed steps on the two peers.
            // Map this batch once through the synchronized host clock. Do not retime subsequent steps.
            arrivalAge=Now-hostStamp;
            localBorn=BossPilot?StartedSteps-Mathf.RoundToInt(arrivalAge/Time.fixedDeltaTime):born;
            lead=localBorn+DelaySteps-StartedSteps;
            if(lead<0 || lead>20 || Mathf.Abs(radius-.512f)>.001f || scale<=0 || scale>2 ||
                Mathf.Abs(Protocol.Float(r)-Time.fixedDeltaTime)>.000001f)
                throw new InvalidDataException($"Invalid or late volley lead={lead}");
            for(int i=0;i<3;i++)
            {
                predicted[i].GetComponent<CircleCollider2D>().radius=radius;
                if(!Replace) reference[i].GetComponent<CircleCollider2D>().radius=radius;
                visuals[i].transform.localScale=Vector3.one*scale;
                visuals[i].transform.up=SuikaPatternTest.Direction(angle,i);
            }
        }
        else if(kind==Control.Trace && !Replace && born>=0 && stopAt<0)
        {
            Protocol.Require(r,28);
            int age=r.GetInt();
            if(age!=traceCount+1 || age>=trace.GetLength(0)) throw new InvalidDataException("Out of order reference");
            for(int i=0;i<3;i++) trace[age,i]=new Vector2(Protocol.Float(r),Protocol.Float(r));
            traceCount=age;
        }
        else if(kind==Control.WaveEnd && born>=0 && stopAt<0)
        {
            Protocol.Require(r,4);
            stopAt=r.GetInt();
            if(stopAt<=frames || stopAt>220 || !Replace && stopAt!=traceCount+1)
                throw new InvalidDataException($"Late or inconsistent end {stopAt}/{frames}/{traceCount}");
        }
        else throw new InvalidDataException("Unexpected opening volley control");
    }

    internal void BeginWaveStep()
    {
        if(FullStage) {if(!room.Host) stage!.BeforePhysics();return;}
        if(room.Host || born<0 || retired) return;
        int age=StartedSteps-localBorn-DelaySteps;
        if(age<=0) return;
        if(age==stopAt)
        {
            for(int i=0;i<3;i++)
            {
                predicted[i].gameObject.SetActive(false);
                if(!Replace) reference[i].gameObject.SetActive(false);
                effects[i].Release(visuals[i]);
            }
            retired=true;
            return;
        }
        if(age>219 || !Replace && age>traceCount) throw new InvalidOperationException($"Missing wave sample {age}/{traceCount}");
        for(int i=0;i<3;i++)
        {
            var point=Position(i,age);
            predicted[i].transform.position=point;
            if(!Replace)
            {
                reference[i].transform.position=trace[age,i];
                maxError=Mathf.Max(maxError,Vector2.Distance(point,trace[age,i]));
            }
            visuals[i].transform.position=Replace?point:trace[age,i];
            if(age==1)
            {
                predicted[i].gameObject.SetActive(true);
                if(!Replace) reference[i].gameObject.SetActive(true);
                effects[i].Activate(visuals[i]);
            }
        }
        // Cross the first point, stay inside, separate and re-enter on the same native P2.
        if(BossPilot) {frames=age;return;}
        if(age==48) home=actor.Player.transform.position;
        if(age is 48 or 49 or 51 or 56 or 60)
        {
            int point=age==56?1:age==60?2:0;
            var target=Position(point,age);
            HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)(target-(Vector2)heart.transform.position));
        }
        if(age is 50 or 52 or 57 or 61) HeroPlaytestTest.At(actor,home);
        frames=age;
    }

    private void SampleWaveStep()
    {
        if(FullStage) {stage!.AfterPhysics();return;}
        if(born<0 || retired) return;
        if(room.Host)
        {
            if(ended!=0 || StartedSteps<=born) return;
            frames=StartedSteps-born;
            for(int i=0;i<3;i++)
                maxError=Mathf.Max(maxError,Vector2.Distance(native[i].transform.position,Position(i,frames)));
            if(!Replace)
            {
                Send(Control.Trace,w=>{
                    w.Put(frames);
                    foreach(var bullet in native)
                    {
                        var p=bullet.transform.position;
                        w.Put(p.x);w.Put(p.y);
                    }
                });
                traceCount++;
            }
        }
        else for(int i=0;i<3;i++)
        {
            if(!Replace && predicted[i].Entries!=reference[i].Entries)
                throw new InvalidOperationException($"Contact mismatch point={i} age={frames}");
            if(predicted[i].Entries>0 && contactAt[i]==0)
            {
                contactAt[i]=frames;
                contactMs[i]=BattleOpeningTest.Timestamp()*1000.0/frequency;
            }
        }
    }

    private void ObserveWave(Camera camera)
    {
        if(FullStage) {stage!.Observe(camera);return;}
        if(BossPilot && !room.Host && born>=0)
        {
            var (boss,later)=room.World.ObserveCoexistence(camera,visibleLater);
            if(boss && later)
            {
                if(retired) postWaveFrames++;
                else if(visuals.Any(v=>v.activeInHierarchy && v.GetComponentsInChildren<ParticleSystem>().Any(
                    p=>p.GetComponent<ParticleSystemRenderer>().isVisible && room.World.ParticleInView(camera,p))))
                    overlapFramesWithBoss++;
            }
        }
        if(born<0 || retired) return;
        for(int i=0;i<3;i++)
        {
            if(firstVisibleAt[i]!=0 || !visuals[i].activeInHierarchy) continue;
            foreach(var particle in effects[i].Particles)
            {
                var renderer=particle.GetComponent<ParticleSystemRenderer>();
                if(!renderer.enabled || !renderer.isVisible || !room.World.ParticleInView(camera,particle)) continue;
                firstVisibleAt[i]=frames;
                firstVisibleMs[i]=BattleOpeningTest.Timestamp()*1000.0/frequency;
                break;
            }
        }
    }

    private void TickWave()
    {
        if(room.Host && !launched && steps>=15)
        {
            launched=true;
            if(BossPilot)
            {
                // InitPractice dispatches BattleStart only from the active mask's fade completion.
                var mask=UIMgr.Instance.SceneMask;
                mask.color=Color.clear;
                mask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
                Plugin.Log.LogInfo("WAVE native practice started");
            }
            else emitter.StartShoot();
        }
        if(FullStage) {stage!.Tick();return;}
        if(!BossPilot && room.Host && births==3 && emitter.enabled)
        {
            emitter.StopShoot();
            emitter.enabled=false;
        }
        if(!retired && steps>(BossPilot?750:350))
            throw new TimeoutException($"Opening wave stalled requests={requests} born={born} frames={frames} ended={ended} boss={Boss.Instance} state={Player.CurrentState.State}");
        if(!retired || steps<born+220) return;
        if(BossPilot)
        {
            if(steps>1350) throw new TimeoutException($"Missing reverse cycle forward={forward} reverse={reverse}");
            if(room.Host ? reverseAt==0 || steps<reverseAt+65 || forward+reverse-3>room.World.RegisteredFireballs : !peerDone) return;
        }
        var entries=room.Host?Array.Empty<int>():predicted.Select(p=>p.Entries).ToArray();
        var report=new {room.Host,room.Epoch,WaveMode,born,localBorn,arrivalAge,lead,DelaySteps,frames,stopAt,births,ended,traceCount,
            origin=new[]{center.x,center.y},angle,radius,maxError=room.Host || !Replace?maxError:(float?)null,
            referenceEntries=room.Host || Replace?null:reference.Select(p=>p.Entries).ToArray(),contactMs,
            firstVisibleAt,firstVisibleMs,entries,contactAt,health,actor.Player.CurHP,received,presented,
            forward,reverse,reverseAt,overlapFramesWithBoss,postWaveFrames,laterVisible=visibleLater.Count,
            room.World.RegisteredFireballs,room.World.ReceivedSnapshots};
        var json=JsonConvert.SerializeObject(report);
        Plugin.Log.LogInfo("SUIKA WAVE "+json);
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"wave.json"),json);
        if(BossPilot && (traceCount!=0 || room.World.RegisteredFireballs<6 ||
            (room.Host ? forward+reverse-3!=room.World.RegisteredFireballs :
                overlapFramesWithBoss==0 || postWaveFrames==0 || visibleLater.Count<3 || room.World.ReceivedSnapshots==0)))
            throw new InvalidOperationException("Opening/later wave coexistence check failed");
        if(frames<190 || maxError>.002f || firstVisibleAt.Contains(0) || received==0 || presented==0 ||
            !room.Host && (visuals.Any(v=>v.activeSelf) || !BossPilot && (entries[0]<2 || contactAt[0]!=48 ||
                contactAt.Where((t,i)=>t<=firstVisibleAt[i]).Any())))
            throw new InvalidOperationException("Opening wave check failed");
        done=true;
        Send(Control.Done);
    }

    private void StopWave()
    {
        if(FullStage)
        {
            stage?.Dispose();
            stage=null;
            return;
        }
        if(room.Host)
        {
            if(!BossPilot && emitter) Object.Destroy(emitter.gameObject);
            return;
        }
        foreach(var probe in predicted.Concat(reference)) if(probe) Object.Destroy(probe.gameObject);
        foreach(var visual in visuals) if(visual) Object.Destroy(visual);
    }
}
#endif
