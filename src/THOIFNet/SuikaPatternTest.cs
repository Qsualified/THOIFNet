#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace THOIFNet;

// Only the private 2D scene contains these callbacks. No game scripts, damage or rendering.
internal sealed class SuikaTrigger : MonoBehaviour
{
    internal int Entered;
    private void OnTriggerEnter2D(Collider2D other)
    {
        if(other==SuikaPatternTest.ShadowCores[0]) Entered|=1;
        if(other==SuikaPatternTest.ShadowCores[1]) Entered|=2;
    }
}
internal static class SuikaPatternTest
{
    internal const int Fireball=30035;
    internal static readonly bool Enabled=ContentTest.Baseline && Plugin.LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_SUIKA_PATTERN")=="1";

    private static readonly bool ContactTrial=Environment.GetEnvironmentVariable("THOIFNET_SUIKA_CONTACT")=="1";

    private sealed class Wave
    {
        internal int Number,Emitter,Step,NativeId,Points,Requests;
        internal float Angle;
        internal Shot? First;
        internal bool PerBullet,Invalid;
    }

    private static readonly List<Wave> waves=new();
    private static readonly Dictionary<CommonRangeEmitter,Wave> latest=new();
    private static Wave? issuing;
    private static int point;

    internal static (int Number,int Point) ClaimPoint()
    {
        var wave=issuing ?? throw new InvalidOperationException("30035 outside PointShoot");
        if(wave.Invalid || wave.Step!=step || wave.Requests!=(1<<point)-1)
            throw new InvalidOperationException("Unexpected Suika point sequence");
        wave.Requests|=1<<point;
        return (wave.Number,point);
    }

    internal static void ResetPoints()
    {
        latest.Clear();
        waves.Clear();
    }

    // A request counter cannot distinguish omitted points from a new wave. Observe the
    // public point call before Unity runs it, retaining its identity across async creation.
    [HarmonyPatch(typeof(CommonRangeEmitter),nameof(CommonRangeEmitter.PointShoot))]
    private static class PointProbe
    {
        private static bool Prepare()=>Enabled || Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_SUIKA_WAVE") is "output" or "output-break" or "output-race" or "output-life" or "output-terminal" or "output-deadline" or "output-items" or "output-repeat" or "output-free" or "output-trace" or "output-play" or "output-move" or "stage" or "hit" or "hit-stop" or "hit-one" or "hit-stage" or "hit-revive" or "hit-wipe" or "hit-timing" or "hit-repeat" or "hit-host" or "hit-menu" or "hit-race" or "hit-fault" or "hit-recover" or "hit-link" or "hit-silence" or "hit-crash";
        private static void Postfix(CommonRangeEmitter __instance,float __0,float __1,int ___currentBulletId,ref IEnumerator __result)
        {
            if(!CoopSession.Host || __instance.commonEmitterData.subShootPointCount!=3) return;
            if(!Enabled)
            {
                if(NetworkSession.Instance?.Pilot is not {FullStage:true,Open:true} pilot) return;
                step=pilot.StartedSteps;
            }
            bool perBullet=__instance.emitterBulletData.PerBullet;
            if(!latest.TryGetValue(__instance,out var wave) || wave.Step!=step ||
                (!perBullet && wave.NativeId!=___currentBulletId))
            {
                wave=new Wave {Number=waves.Count+1,Emitter=__instance.GetInstanceID(),Step=step,
                    Angle=__0,NativeId=___currentBulletId,PerBullet=perBullet};
                waves.Add(wave);
                latest[__instance]=wave;
            }
            int index=Mathf.RoundToInt(Mathf.Repeat(__0-wave.Angle,360f)/120f)%3;
            if(Mathf.Abs(Mathf.DeltaAngle(__0,wave.Angle+120f*index))>.001f ||
                (__1!=-9999f)!=(index==1) || wave.Points!=index ||
                ___currentBulletId!=wave.NativeId+(perBullet?index:0)) wave.Invalid=true;
            wave.Points++;
            __result=RunPoint(__result,wave,index);
        }

        private static IEnumerator RunPoint(IEnumerator original,Wave wave,int index)
        {
            while(true)
            {
                issuing=wave;
                point=index;
                bool more;
                try { more=original.MoveNext(); }
                finally { issuing=null; }
                if(!more) yield break;
                yield return original.Current;
            }
        }
    }

    internal static Vector2 Direction(float firstAngle,int index)
    {
        float angle=firstAngle+index*(2*Mathf.PI/3);
        return new Vector2(Mathf.Cos(angle),Mathf.Sin(angle));
    }

    internal static Vector2 Position(Vector2 origin,Vector2 direction,int age)=>
        origin+direction*(20-15*Time.fixedDeltaTime*age);

    private sealed class Shot
    {
        internal Bullet Bullet=null!;
        internal CircleCollider2D Circle=null!;
        internal Vector2 Start,Direction,Offset;
        internal float Radius,Speed;
        internal uint Life,Lease,NetworkId;
        internal int Request,Born,FirstMove,LastStep,Index;
        internal Wave Wave=null!;
        internal Vector2 Origin,SharedDirection;
        internal double FirstContactAt;
        internal int ContactMask;
        internal float MaxError,MinGap=float.PositiveInfinity;
        internal bool Crossed;
        internal int Inside,Triggered;
        internal SuikaTrigger? Trigger;
        internal Vector2 SharedCenter(int age)=>Position(Wave.First!.Origin,SharedDirection,age)+Wave.First.Offset;
        internal bool Sampled=>Current && Circle.isActiveAndEnabled && step>Born;

        internal bool Current=>Bullet && !Bullet.isDestoryed && Bullet.IsCurrentLifetime(Life) &&
            BaseSingleTon<ObjectPoolManager>.Instance.GetLifetimeVersion(Bullet.gameObject)==Lease;
    }

    private static readonly Dictionary<Bullet,Shot> live=new();
    private static readonly List<Shot> shots=new();
    private static readonly List<float> errors=new(),sharedErrors=new();
    private static readonly List<object> edges=new();
    private static readonly Vector2[] before=new Vector2[2],early=new Vector2[2];
    private static int solverStep;
    private static Scene shadow;
    internal static readonly CircleCollider2D[] ShadowCores=new CircleCollider2D[2];
    private static readonly int[] replayEntered=new int[2],replayMatched=new int[2];
    private static int simulatedSteps,simulatedSamples;
    private static float maxCoreError;

    private static CircleCollider2D MirrorCircle(CircleCollider2D source,float radius)
    {
        var root=new GameObject(source.name) {layer=source.gameObject.layer};
        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root,shadow);
        var body=root.AddComponent<Rigidbody2D>();
        body.bodyType=source.attachedRigidbody.bodyType;
        body.gravityScale=0;
        body.collisionDetectionMode=source.attachedRigidbody.collisionDetectionMode;
        var circle=root.AddComponent<CircleCollider2D>();
        circle.isTrigger=source.isTrigger;
        circle.radius=radius;
        return circle;
    }

    // Replay the measured core displacement, not a second player controller. Unity
    // handles contact lifetime, separation and re-entry in its own physics world.
    private static void ReplayStep()
    {
        float dt=Time.fixedDeltaTime;
        for(int i=0;i<cores.Length;i++)
        {
            var body=ShadowCores[i].attachedRigidbody;
            if(body.simulated!=cores[i].isActiveAndEnabled) body.simulated=cores[i].isActiveAndEnabled;
            if(body.position!=before[i]) body.position=before[i];
            body.linearVelocity=(Center(cores[i])-before[i])/dt;
        }
        foreach(var shot in live.Values)
        {
            if(!shot.Sampled || shot.Wave.Invalid) continue;
            if(shot.Trigger==null)
            {
                var circle=MirrorCircle(shot.Circle,shot.Wave.First!.Radius);
                shot.Trigger=circle.gameObject.AddComponent<SuikaTrigger>();
            }
            shot.Trigger.Entered=0;
            shot.Trigger.transform.position=shot.SharedCenter(step-shot.Born);
            simulatedSamples++;
        }
        if(!shadow.GetPhysicsScene2D().Simulate(dt))
            throw new InvalidOperationException("Suika 2D replay failed");
        simulatedSteps++;
        for(int i=0;i<cores.Length;i++)
            maxCoreError=Mathf.Max(maxCoreError,Vector2.Distance(ShadowCores[i].attachedRigidbody.position,Center(cores[i])));
    }

    internal static bool ReplayReleased=>!shadow.IsValid() && cores.Length==0;
    private static readonly List<object> differences=new();
    private static Vector3[] home=Array.Empty<Vector3>();
    private static int sharedDisagreements,sharedBirths;
    private static float maxStartError,maxDirectionError;
    private static readonly List<object> births=new(),contacts=new();
    // Both isolated Windows processes use the same monotonic clock. No network offset estimate.
    private static long frequency;
    internal static double NowMs=>BattleOpeningTest.Timestamp()*1000.0/frequency;
    private static readonly Dictionary<uint,double> firstVisible=new(),ready=new(),decoded=new(),bodyVisible=new();
    private static readonly int[] entered=new int[2],candidates=new int[2],overlaps=new int[2],matched=new int[2];
    private static readonly List<object> hits=new(),health=new();
    private static readonly float[] previousHP=new float[2];
    private static int requests,missing,recycled,invalidated,step;
    private static readonly List<Bullet> expired=new();
    private static Bullet? initializing;
    private static Vector2? emitterPosition;
    private static CircleCollider2D[] cores=Array.Empty<CircleCollider2D>();

    private static IEnumerator SampleFrames(NetworkSession room)
    {
        var end=new WaitForEndOfFrame();
        while(!CoopSession.Finished && room.Connected)
        {
            yield return end;
            room.World.SampleFireballs(firstVisible,ready,decoded,bodyVisible);
        }
    }

    internal static IEnumerator Observe(NetworkSession room)
    {
        BattleOpeningTest.QueryPerformanceFrequency(out frequency);
        Plugin.Instance.StartCoroutine(SampleFrames(room));
        if(!room.Host) yield break;
        var wait=new WaitForFixedUpdate();
        while(!CoopSession.Finished && room.Connected)
        {
            yield return wait;
            if(cores.Length==0 || CoopSession.Finished || !room.Connected) continue;
            if(live.Count>0)
            {
                if(solverStep!=step) throw new InvalidOperationException("Missing pre-physics sample");
                ReplayStep();
            }
            // ResolveHitAsync can resume between physics steps. Keep HP changes independent of the source.
            foreach(var actor in ActorContexts.Actors)
            {
                int index=actor.Id-1;
                float hp=actor.Player.CurHP;
                if(hp<previousHP[index]) health.Add(new {actor.Id,step,before=previousHP[index],hp});
                previousHP[index]=hp;
            }
            foreach(var pair in live)
            {
                var shot=pair.Value;
                if(!shot.Sampled) continue;
                var actual=(Vector2)shot.Bullet.transform.position;
                // Predict from the completed spawn only. Never feed later measurements back.
                var age=step-shot.Born;
                var predicted=shot.Start+shot.Direction*(Time.fixedDeltaTime*shot.Speed*age);
                var center=Center(shot.Circle);
                float error=Vector2.Distance(predicted+shot.Offset,center)+Mathf.Abs(Radius(shot.Circle)-shot.Radius);
                errors.Add(error);
                shot.MaxError=Mathf.Max(shot.MaxError,error);
                if(shot.FirstMove==0 && actual!=shot.Start) shot.FirstMove=step;
                if(Vector2.Dot(actual-shot.Start,shot.Direction)<-20) shot.Crossed=true;
                shot.LastStep=step;
                var first=shot.Wave.First;
                bool valid=!shot.Wave.Invalid && first!=null;
                var shared=valid?shot.SharedCenter(age):Vector2.zero;
                if(valid) sharedErrors.Add(Vector2.Distance(shared,center)+Mathf.Abs(Radius(shot.Circle)-first!.Radius));
                int inside=0;
                for(int i=0;i<cores.Length;i++)
                {
                    var core=cores[i];
                    if(!core.isActiveAndEnabled) continue;
                    float gap=Vector2.Distance(center,Center(core))-Radius(shot.Circle)-Radius(core);
                    shot.MinGap=Mathf.Min(shot.MinGap,gap);
                    int bit=1<<i;
                    bool trigger=(shot.Triggered&bit)!=0;
                    // Bullet.Move translates the Transform before the physics solver moves the player.
                    float preGap=valid?Vector2.Distance(shared,before[i])-first!.Radius-Radius(core):float.NaN;
                    bool replay=valid && (shot.Trigger!.Entered&bit)!=0;
                    if(replay)
                    {
                        replayEntered[i]++;
                        if(trigger) replayMatched[i]++;
                    }
                    if(ContactTrial && shot.Wave.Number<=2 && shot.Index==0 && age is 48 or 49)
                        edges.Add(new {shot.Request,age,actor=i+1,preGap,gap,trigger,replay});
                    if(differences.Count<12 && trigger!=replay)
                        differences.Add(new {shot.Request,age,actor=i+1,preGap,gap,trigger,replay,
                            earlyGap=Vector2.Distance(shared,early[i])-shot.Radius-Radius(core),
                            actualGap=shot.Circle.Distance(core).distance,
                            touching=shot.Circle.IsTouching(core),bodyDelta=Vector2.Distance(core.bounds.center,Center(core))});
                    bool overlap=Vector2.Distance(predicted+shot.Offset,Center(core))<=shot.Radius+Radius(core);
                    if(valid && overlap!=(Vector2.Distance(shared,Center(core))<=first!.Radius+Radius(core))) sharedDisagreements++;
                    if(!overlap) continue;
                    inside|=bit;
                    if((shot.Inside&bit)!=0) continue;
                    overlaps[i]++;
                    if((shot.Triggered&bit)!=0) matched[i]++;
                }
                shot.Inside=inside;
            }
        }
    }

    internal static void BeforeStep()
    {
        if(!CoopSession.Active || CoopSession.Finished) return;
        step++;
        foreach(var pair in live)
            if(!pair.Value.Current) expired.Add(pair.Key);
            else pair.Value.Triggered=0;
        foreach(var bullet in expired) RemoveShot(bullet);
        invalidated+=expired.Count;
        expired.Clear();
        // The input pump survives the encounter. No actor references are valid after teardown.
        if(live.Count==0) return;
        if(cores.Length==0)
        {
            cores=ActorContexts.Actors.Select(a=>a.Root.GetComponentsInChildren<CircleCollider2D>(true)
                .Single(c=>c.CompareTag("PlayerCore"))).ToArray();
            shadow=UnityEngine.SceneManagement.SceneManager.CreateScene("Suika collision replay",new CreateSceneParameters(LocalPhysicsMode.Physics2D));
            for(int i=0;i<cores.Length;i++) ShadowCores[i]=MirrorCircle(cores[i],Radius(cores[i]));
            BaseSingleTon<EventManager>.Instance.RegisterEvent(EventId.PlayerHitAndMinusHP,OnDamage);
        }
        if(ContactTrial) PlaceActors();
        for(int i=0;i<cores.Length;i++) early[i]=Center(cores[i]);
    }

    // Plugin runs after Player.FixedUpdate, the input pump runs before it.
    internal static void BeforeSolver()
    {
        if(!CoopSession.Active || CoopSession.Finished || live.Count==0) return;
        solverStep=step;
        for(int i=0;i<cores.Length;i++) before[i]=Center(cores[i]);
    }

    private static void PlaceActors()
    {
        // Place the test actors for two steps only. Read the actual resulting core gaps
        // after physics; the requested offsets are not evidence of contact.
        foreach(var shot in live.Values)
        {
            if(shot.Wave.Number>2 || shot.Index!=0) continue;
            int age=step-shot.Born;
            if(age<48 || age>50) continue;
            if(age==48) home=ActorContexts.Actors.Select(a=>a.Player.transform.position).ToArray();
            var center=shot.Start+shot.Offset+shot.Direction*(shot.Speed*Time.fixedDeltaTime*age);
            for(int i=0;i<2;i++)
            {
                var actor=ActorContexts.Actors[i];
                if(age==50)
                {
                    HeroPlaytestTest.At(actor,home[i]);
                    continue;
                }
                float margin=shot.Wave.Number==1 && age==48?(i==0 ? .05f : -.05f):-.18f;
                var target=center+Vector2.Perpendicular(shot.Direction)*((i==0?1:-1)*(Radius(cores[i])+shot.Radius+margin));
                HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)(target-Center(cores[i])));
            }
        }
    }

    internal static Vector2 Center(CircleCollider2D circle)=>circle.transform.TransformPoint(circle.offset);
    internal static float Radius(CircleCollider2D circle)
    {
        var scale=circle.transform.lossyScale;
        return circle.radius*Mathf.Max(Mathf.Abs(scale.x),Mathf.Abs(scale.y));
    }

    private static object Shape(CircleCollider2D circle)=>new {
        circle.name,circle.tag,circle.gameObject.layer,circle.isTrigger,circle.enabled,
        offset=new[]{circle.offset.x,circle.offset.y},circle.radius,worldRadius=Radius(circle),
        body=circle.attachedRigidbody?.bodyType.ToString(),detection=circle.attachedRigidbody?.collisionDetectionMode.ToString()
    };

    internal static void Emitter(Bullet bullet,Transform source)
    {
        if(ReferenceEquals(initializing,bullet)) emitterPosition=source.position;
    }

    internal static void Registered(GameObject root,uint id)
    {
        if(live.TryGetValue(root.GetComponent<Bullet>(),out var shot)) shot.NetworkId=id;
    }

    internal static Action<Bullet> ObserveCreation(Action<Bullet> create)
    {
        int request=++requests,requestedAt=step;
        var wave=issuing ?? throw new InvalidOperationException("30035 outside observed PointShoot");
        int index=point;
        if((wave.Requests&(1<<index))!=0 || wave.Step!=step) wave.Invalid=true;
        wave.Requests|=1<<index;
        var room=NetworkSession.Instance!;
        uint epoch=room.Epoch;
        return bullet=>{
            emitterPosition=null;
            initializing=bullet;
            try {create(bullet);}
            finally {initializing=null;}
            if(!bullet || room!=NetworkSession.Instance || epoch!=room.Epoch || !room.InBattle)
            {
                missing++;
                return;
            }
            var pool=BaseSingleTon<ObjectPoolManager>.Instance;
            var circle=bullet.GetComponentsInChildren<CircleCollider2D>(true).Single();
            var shot=new Shot {
                Wave=wave,Index=index,Origin=emitterPosition ?? throw new InvalidOperationException("Missing native emitter transform"),
                Bullet=bullet,Request=request,Born=step,Life=bullet.LifecycleVersion,
                Lease=pool.GetLifetimeVersion(bullet.gameObject),Circle=circle,
                Start=bullet.transform.position,Direction=bullet.transform.up,Speed=bullet.Velocity,
                Offset=Center(circle)-(Vector2)bullet.transform.position,Radius=Radius(circle)
            };
            if(index==0) wave.First=shot;
            if(wave.First is not { } first || first.Born!=step || shot.Speed!=-15) wave.Invalid=true;
            else
            {
                shot.SharedDirection=Direction(Mathf.Atan2(first.Direction.y,first.Direction.x),index);
                maxStartError=Mathf.Max(maxStartError,Vector2.Distance(first.Origin+20*shot.SharedDirection,shot.Start));
                maxDirectionError=Mathf.Max(maxDirectionError,Vector2.Distance(shot.SharedDirection,shot.Direction));
                sharedBirths++;
            }
            if(RemoveShot(bullet)) invalidated++;
            live[bullet]=shot;
            shots.Add(shot);
            if(request<=3)
            {
                var origin=shot.Origin;
                Plugin.Log.LogInfo($"SUIKA shot {request} step={step} origin={origin} start={shot.Start} speed={shot.Speed} radius={shot.Radius}");
                births.Add(new {request,requestedAt,wave.Number,index,shot.Born,inPhysics=Time.inFixedTimeStep,
                    instance=bullet.GetInstanceID(),shot.Life,shot.Lease,
                    pooled=pool.TryGetPoolUsage(bullet.gameObject,out var used)?used:(bool?)null,
                    origin=new[]{origin.x,origin.y},start=new[]{shot.Start.x,shot.Start.y},
                    up=new[]{shot.Direction.x,shot.Direction.y},shot.Speed,shape=Shape(circle)});
            }
        };
    }

    internal static void Recycle(Bullet bullet)
    {
        if(RemoveShot(bullet)) recycled++;
    }

    private static bool RemoveShot(Bullet bullet)
    {
        if(!live.TryGetValue(bullet,out var shot)) return false;
        if(shot.Trigger!=null)
        {
            shot.Trigger.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(shot.Trigger.gameObject);
            shot.Trigger=null;
        }
        return live.Remove(bullet);
    }

    internal static void Contact(Bullet bullet,Collider2D other)
    {
        if(!live.TryGetValue(bullet,out var shot) || !other.CompareTag("PlayerCore")) return;
        int id=ActorContexts.Current!.Id;
        entered[id-1]++;
        shot.Triggered|=1<<(id-1);
        shot.ContactMask|=1<<(id-1);
        if(shot.FirstContactAt==0) shot.FirstContactAt=NowMs;
        if(contacts.Count<12)
            contacts.Add(new {shot.Request,step,id,core=other.GetInstanceID(),
                state=Player.CurrentState.State.ToString(),Player.Instance.Invincible,
                bullet.CanInteraction,bullet.CanHitTarget,bullet.isFromEnemy,bullet.isDestoryed,
                gap=Vector2.Distance(Center(shot.Circle),Center((CircleCollider2D)other))-Radius(shot.Circle)-Radius((CircleCollider2D)other)});
    }

    internal static void Hit(Bullet bullet)
    {
        if(!live.TryGetValue(bullet,out var shot)) return;
        int id=ActorContexts.Current!.Id;
        candidates[id-1]++;
        hits.Add(new {shot.Request,id,step});
    }

    private static void OnDamage(object[] args)
    {
        var player=(Player)args[0];
        var actor=ActorContexts.Actors.Single(a=>a.Player==player);
        hits.Add(new {actor.Id,step,player.CurHP});
    }

    internal static void Write(NetworkSession room)
    {
        errors.Sort();
        sharedErrors.Sort();
        float Quantile(List<float> values,float rank)=>values[Mathf.CeilToInt(values.Count*rank)-1];
        object report;
        if(room.Host)
        {
            BaseSingleTon<EventManager>.Instance.UnRegisterEvent(EventId.PlayerHitAndMinusHP,OnDamage);
            if(births.Count!=3 || errors.Count==0 || cores.Length!=2)
                throw new InvalidOperationException("Incomplete 30035 observation");
            report=new {room.Epoch,requests,missing,born=shots.Count,recycled,invalidated,live=live.Count,
                cores=cores.Select(Shape),births,entered,overlaps,matched,candidates,hits,health,contacts,
                samples=errors.Count,p95=Quantile(errors,.95f),p99=Quantile(errors,.99f),max=errors.Last(),
                waves=waves.Count,invalidWaves=waves.Count(w=>w.Invalid || w.Points!=3 || w.Requests!=7),
                emitters=waves.GroupBy(w=>w.Emitter).Select(g=>new {g.Key,count=g.Count(),perBullet=g.First().PerBullet,
                    first=g.First().NativeId,last=g.Last().NativeId}),
                sharedBirths,maxStartError,maxDirectionError,sharedDisagreements,
                shared=sharedErrors.Count==0?null:new {samples=sharedErrors.Count,p95=Quantile(sharedErrors,.95f),p99=Quantile(sharedErrors,.99f),max=sharedErrors.Last()},
                simulatedSteps,simulatedSamples,maxCoreError,replayEntered,replayMatched,differences,bodyVisible,room.World.FireballNodes,
                ContactTrial,edges,both=shots.Count(s=>s.ContactMask==3),viewportAt=firstVisible,
                touch=shots.Where(s=>s.ContactMask!=0).Select(s=>new {s.NetworkId,s.FirstContactAt,s.ContactMask}),
                first=shots.OrderBy(s=>s.Request).Take(3).Select(s=>new {s.Request,s.NetworkId,s.FirstMove,s.LastStep,s.Crossed,s.MaxError,s.MinGap})};
        }
        else
        {
            if(firstVisible.Count==0) throw new InvalidOperationException("No old fireball replica entered the viewport");
            report=new {room.Epoch,visible=firstVisible.Count,viewportAt=firstVisible,readyAt=ready,decodedAt=decoded,bodyVisible,room.World.FireballNodes};
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"suika-pattern.json"),JsonConvert.SerializeObject(report));
        cores=Array.Empty<CircleCollider2D>();
        latest.Clear();
        if(room.Host)
        {
            Array.Clear(ShadowCores,0,ShadowCores.Length);
            UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(shadow);
        }
        Plugin.Log.LogInfo($"SUIKA PATTERN host={room.Host} born={shots.Count} visible={firstVisible.Count} samples={errors.Count}");
    }
}
#endif
