#if THOIFNET_TEST
using System;
using System.Collections;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private static readonly bool ShapeEnabled=Environment.GetEnvironmentVariable("THOIFNET_SHAPE_TRIAL")=="1";
    private bool ShapeTrial=>ClownpiecePattern && ShapeEnabled;
    private static readonly bool Homing=Environment.GetEnvironmentVariable("THOIFNET_HOMING_TRIAL")=="1";
    private int homingTurns;
    private float priorAngle;
    private Coroutine? shapeRun;
    private Bullet? shapeBullet;
    private Collider2D? shapeCollider,replica;
    private int shapeIndex,shapeCount,lastShapeStep,speedStep,scaleStep;
    private float maxCenterError,maxSizeError,initialSpeed,initialScale;

    private void TickShapeTrial()
    {
        if(room.Host)
        {
            shapeRun??=Plugin.Instance.StartCoroutine(Homing?RunHoming():RunShapes());
            return;
        }
        if(!peerDone) return;
        Plugin.Log.LogInfo($"PILOT shape guest samples={shapeCount} cases={shapeIndex} centerError={maxCenterError:F6} sizeError={maxSizeError:F6}");
        if(shapeIndex!=(Homing?2:6) || !ShapeMatches)
            throw new InvalidDataException("Projectile shape mismatch");
        done=true;
        Send(Control.Done);
    }

    private IEnumerator RunHoming()
    {
        var type=DataMgr.BulletPathDic.Where(p=>p.Value.Contains("追踪") || p.Value.Contains("跟踪") ||
            p.Value.Contains("导弹") || p.Value.Contains("灵体") || p.Value.Contains("追尾") || p.Value.Contains("自机狙"))
            .OrderByDescending(p=>p.Value.Contains("追踪"))
            .First(p=>room.World.PilotBulletPrefab((int)p.Key)!.GetComponent<Bullet>()
                .propertyTypeList.Any(a=>a.bulletPropertyId==BulletPropertyId.Tracking)).Key;
        var prefab=room.World.PilotBulletPrefab((int)type)!;
        int lastId=0;
        for(int pass=0;pass<2;pass++)
        {
            var b=AssetUtil.SpawnPooled<Bullet>(prefab);
            shapeBullet=b;
            b.transform.SetPositionAndRotation(new Vector3(0,5,0),Quaternion.Euler(0,0,-90));
            b.InitFinish(actor.Player.transform);
            var tracking=b.TryGetComp<BulletPropertyTrackingComp>();
            Plugin.Log.LogInfo($"PILOT verify homing type={(int)type} name={b.name} id={b.GetInstanceID()} pass={pass} enemy={b.isFromEnemy} active={tracking.IsActive()} delay={tracking.data.Delay} rate={tracking.data.TrackLevel}");
            if(!tracking.IsActive() || !b.isFromEnemy || pass==1 && b.GetInstanceID()!=lastId)
                throw new InvalidOperationException("Tracking component or reuse mismatch");
            lastId=b.GetInstanceID();
            b.MoveDelay=0;
            b.Velocity=1;
            b.RecycleTime=Mathf.Max(1.2f,tracking.data.Delay+0.9f);
            shapeIndex++;
            homingTurns=0;
            priorAngle=b.transform.eulerAngles.z;
            shapeCollider=b.GetComponentsInChildren<Collider2D>().First();
            int begin=StartedSteps;
            yield return HeroCampTest.Wait("tracking recycle",()=>!b || !b.gameObject.activeInHierarchy,8);
            shapeCollider=null;
            shapeBullet=null;
            Plugin.Log.LogInfo($"PILOT verify homing end steps={StartedSteps-begin} turns={homingTurns} samples={shapeCount} lastAngle={priorAngle}");
            if(homingTurns<3) throw new InvalidOperationException("No sustained tracking");
        }
        done=true;
        Send(Control.Done);
    }

    private IEnumerator RunShapes()
    {
        var scale=DataMgr.BulletPathDic.Where(pair=>pair.Value.Contains("河童地雷溅射缩小弹") ||
            pair.Value.Contains("萃香巨大火球弹") || pair.Value.Contains("电磁圈"))
            .OrderByDescending(pair=>pair.Value.Contains("河童地雷溅射缩小弹"))
            .First(pair=>room.World.PilotBulletPrefab((int)pair.Key)!.GetComponent<Bullet>()
                .propertyTypeList.Any(p=>p.bulletPropertyId==BulletPropertyId.Scale)).Key;
        Plugin.Log.LogInfo($"PILOT shape scale source={(int)scale}");
        foreach(var type in new[]{EnumBullet.A30039,EnumBullet.A60003,scale})
        {
            var prefab=room.World.PilotBulletPrefab((int)type)!;
            int previous=0;
            for(int pass=0;pass<2;pass++)
            {
                var b=AssetUtil.SpawnPooled<Bullet>(prefab);
                shapeBullet=b;
                b.transform.SetPositionAndRotation(new Vector3(0,5,0),Quaternion.Euler(0,0,-90));
                b.InitFinish(actor.Player.transform);
                var acc=b.TryGetComp<BulletPropertyAcceleratingComp>();
                var size=b.TryGetComp<BulletPropertyScaleComp>();
                Plugin.Log.LogInfo($"PILOT shape type={(int)type} prefab={prefab.name} instance={b.GetInstanceID()} pass={pass} properties={string.Join(",",b.propertyTypeList.Select(p=>p.bulletPropertyId))} acc={acc?.IsActive()} scale={size?.IsActive()}");
                if(pass==1 && previous!=b.GetInstanceID()) throw new InvalidOperationException("Different pooled bullet");
                previous=b.GetInstanceID();
                shapeCollider=b.GetComponentsInChildren<Collider2D>().First();
                b.RecycleTime=5;
                b.MoveDelay=0;
                b.Velocity=1;
                if(type!=scale)
                {
                    if(acc==null || !acc.IsActive()) throw new InvalidOperationException("Inactive acceleration");
                    var data=acc.data;
                    Plugin.Log.LogInfo($"PILOT shape native delay={data.Delay} from={data.StartVelocity} to={data.MaxVelocity} duration={data.AccTime} pingPong={data.pingPong} ease={data.Ease}");
                    data.Delay=0.24f;
                    data.StartVelocity=1;
                    data.MaxVelocity=pass==0?4:7;
                    data.AccTime=0.6f;
                }
                else
                {
                    if(size==null || !size.IsActive()) throw new InvalidOperationException("Inactive scale");
                    var data=size.data;
                    Plugin.Log.LogInfo($"PILOT shape native delay={data.Delay} multiplier={data.TargetMultiper} duration={data.Duration} ease={data.Ease}");
                    data.Delay=0.24f;
                    data.TargetMultiper=pass==0?0.5f:0.3f;
                    data.Duration=0.6f;
                    data.IsDissapearAfterScale=false;
                }
                shapeIndex++;
                initialSpeed=b.Velocity;
                initialScale=b.transform.localScale.x;
                speedStep=scaleStep=0;
                int start=StartedSteps;
                yield return new WaitForSeconds(0.08f);
                if(pass==0)
                {
                    Plugin.Instance.OpenPause();
                    int paused=StartedSteps;
                    float delay=type==scale?size!.data.Delay:acc!.data.Delay;
                    yield return new WaitForSecondsRealtime(0.35f);
                    if(!Plugin.Instance.Paused || paused!=StartedSteps || delay<=0 ||
                        delay!=(type==scale?size!.data.Delay:acc!.data.Delay))
                        throw new InvalidOperationException("Projectile delay advanced during pause");
                    Plugin.Log.LogInfo($"PILOT shape paused type={(int)type} remaining={delay} step={paused}");
                    Plugin.Instance.ClosePause();
                }
                yield return new WaitForSeconds(pass==0?0.42f:0.95f);
                Plugin.Log.LogInfo($"PILOT shape end type={(int)type} pass={pass} start={start} speedStep={speedStep} scaleStep={scaleStep} stop={StartedSteps} speed={b.Velocity} scale={b.transform.localScale.x} collider={shapeCollider.GetType().Name}");
                int firstChange=type==scale?scaleStep:speedStep;
                float result=type==scale?b.transform.localScale.x:b.Velocity;
                float target=type==scale?0.3f:7;
                bool intermediate=type==scale?result>0.5f && result<initialScale:result>initialSpeed && result<4;
                if(!b.gameObject.activeInHierarchy || firstChange<=start ||
                    (pass==0?!intermediate:Mathf.Abs(result-target)>0.01f))
                    throw new InvalidOperationException("Unexpected native property result");
                shapeCollider=null;
                AssetUtil.Recycle(b);
                shapeBullet=null;
                yield return null;
            }
        }
        Plugin.Log.LogInfo($"PILOT shape host samples={shapeCount} cases={shapeIndex}");
        done=true;
        Send(Control.Done);
    }

    // Runs after the game's fixed scripts, immediately before Physics2DFixedUpdate.
    private void SampleShape()
    {
        if(shapeCollider==null || !shapeCollider.isActiveAndEnabled) return;
        var b=shapeBullet!;
        if(Homing)
        {
            var angle=b.transform.eulerAngles.z;
            if(Mathf.Abs(Mathf.DeltaAngle(priorAngle,angle))>0.001f) homingTurns++;
            priorAngle=angle;
        }
        if(speedStep==0 && Mathf.Abs(b.Velocity-initialSpeed)>0.001f) speedStep=StartedSteps;
        if(scaleStep==0 && Mathf.Abs(b.transform.localScale.x-initialScale)>0.001f) scaleStep=StartedSteps;
        SendShape(shapeCollider);
    }

    private void SendShape(Collider2D c)
    {
        var tr=c.transform;
        Physics2D.SyncTransforms();
        var bounds=c.bounds;
        var dimensions=c switch {
            CircleCollider2D circle=>new Vector2(circle.radius,0),
            BoxCollider2D box=>box.size,
            CapsuleCollider2D capsule=>capsule.size,
            _=>throw new InvalidOperationException("Unsupported collider "+c.GetType().Name)
        };
        byte kind=c is CircleCollider2D?(byte)1:c is BoxCollider2D?(byte)2:
            ((CapsuleCollider2D)c).direction==CapsuleDirection2D.Vertical?(byte)3:(byte)4;
        Vector2 position=tr.position,scale=tr.lossyScale,offset=c.offset;
        var angle=tr.eulerAngles.z;
        if(BladeTrial)
        {
            // Use the physics vertices, including the signed offset under a mirrored parent.
            bladeGeometry.Clear();
            if(c.GetShapes(bladeGeometry)!=1) throw new InvalidOperationException("Unexpected blade geometry");
            var matrix=bladeGeometry.localToWorldMatrix;
            Vector2 Vertex(int i)=>matrix.MultiplyPoint3x4(bladeGeometry.GetShapeVertex(0,i));
            var geometry=bladeGeometry.GetShape(0);
            offset=Vector2.zero;
            scale=Vector2.one;
            if(kind==1)
            {
                position=Vertex(0);
                dimensions=new Vector2(geometry.radius,0);
            }
            else
            {
                if(geometry.vertexCount!=4) throw new InvalidOperationException("Unexpected dash polygon");
                position=(Vertex(0)+Vertex(2))*0.5f;
                var edge=Vertex(1)-Vertex(0);
                angle=Mathf.Atan2(edge.y,edge.x)*Mathf.Rad2Deg;
                dimensions=new Vector2(edge.magnitude,Vector2.Distance(Vertex(1),Vertex(2)));
            }
        }
        Send(Control.TrialShape,w=>{
            w.Put(shapeIndex);w.Put(StartedSteps);w.Put(kind);
            w.Put(position.x);w.Put(position.y);w.Put(angle);
            w.Put(scale.x);w.Put(scale.y);
            w.Put(offset.x);w.Put(offset.y);w.Put(dimensions.x);w.Put(dimensions.y);
            w.Put(bounds.center.x);w.Put(bounds.center.y);w.Put(bounds.size.x);w.Put(bounds.size.y);
        });
        shapeCount++;
    }

    private byte lastShapeKind;

    private static Collider2D CreateProbe(string name, byte kind)
    {
        var root = new GameObject(name);
        Collider2D probe = kind switch
        {
            1 => root.AddComponent<CircleCollider2D>(),
            2 => root.AddComponent<BoxCollider2D>(),
            _ => root.AddComponent<CapsuleCollider2D>()
        };
        probe.isTrigger = true;
        return probe;
    }

    private void ReadShape(NetDataReader r)
    {
        var frame = new ShapeFrame(r, BladeTrial);
        int index = frame.Index;
        byte kind = frame.Kind;
        if (BladeTrial)
        {
            var track = blades[index - 1];
            if (track.Frames == 0)
                track.Collider = CreateProbe("THOIFNet-BladeProbe", kind);
            else
                frame.CheckOrder(index, track.Last, kind);
            track.Last = frame.Step;
        }
        else
        {
            frame.CheckOrder(shapeIndex, lastShapeStep, lastShapeKind);
            if (index != shapeIndex)
            {
                if (replica != null) Object.Destroy(replica.gameObject);
                replica = CreateProbe("THOIFNet-ShapeProbe", kind);
                shapeIndex = index;
            }
            lastShapeStep = frame.Step;
            lastShapeKind = kind;
        }
        var c = BladeTrial ? blades[index - 1].Collider! : replica!;
        var pos = new Vector2(frame.Position.X, frame.Position.Y);
        c.transform.SetPositionAndRotation(pos, Quaternion.Euler(0, 0, frame.Angle));
        c.transform.localScale = new Vector3(frame.Scale.X, frame.Scale.Y, 1);
        c.offset = new Vector2(frame.Offset.X, frame.Offset.Y);
        var dimensions = new Vector2(frame.Dimensions.X, frame.Dimensions.Y);
        if(c is CircleCollider2D circle) circle.radius=dimensions.x;
        if(c is BoxCollider2D box) box.size=dimensions;
        if(c is CapsuleCollider2D capsule)
        {
            capsule.direction=kind==3?CapsuleDirection2D.Vertical:CapsuleDirection2D.Horizontal;
            capsule.size=dimensions;
        }
        var center = new Vector2(frame.Center.X, frame.Center.Y);
        var size = new Vector2(frame.Size.X, frame.Size.Y);
        Physics2D.SyncTransforms();
        maxCenterError=Mathf.Max(maxCenterError,Vector2.Distance(center,c.bounds.center));
        maxSizeError=Mathf.Max(maxSizeError,Vector2.Distance(size,c.bounds.size));
        if (BladeTrial) blades[index - 1].Sample(c.bounds.center);
        shapeCount++;
    }

    private bool ShapeMatches => maxCenterError <= 0.001f && maxSizeError <= 0.001f;

    private static readonly bool BladeEnabled=Environment.GetEnvironmentVariable("THOIFNET_BLADE_TRIAL")=="1";
    internal bool BladeTrial=>ClownpiecePattern && BladeEnabled;
    private int pendingDashTimers;

    // The hitbox closes before Youmu restores CanContinue and the idle animation.
    internal Action<int> TrackDashRecovery(Action<int> callback)
    {
        pendingDashTimers++;
        return id=>{
            try { callback(id); }
            finally { pendingDashTimers--; }
        };
    }
    private sealed class BladeTrack
    {
        internal Collider2D? Collider;
        internal int Frames,Last;
        internal Vector2 Center;
        internal float Travel;
        internal bool Ended;

        internal void Sample(Vector2 center)
        {
            if (Frames++ > 0) Travel += Vector2.Distance(Center, center);
            Center = center;
        }
    }
    private readonly BladeTrack[] blades={new(),new()};
    private readonly PhysicsShapeGroup2D bladeGeometry=new();
    private int bladeStart;

    private void SampleBlade()
    {
        if(!patternLaunched || done) return;
        if(!blades[0].Ended && !blades[0].Collider || !blades[1].Ended && !blades[1].Collider)
        {
            foreach(var c in Object.FindObjectsByType<Collider2D>(FindObjectsSortMode.None))
            {
                if(!c.isActiveAndEnabled) continue;
                int slot=c is CircleCollider2D && c.CompareTag("Bullet") && c.name.StartsWith("弧形剑气")?0:
                    c is BoxCollider2D && c.CompareTag("BossCore") && c.name=="冲刺斩碰撞器"?1:-1;
                if(slot<0) continue;
                var track=blades[slot];
                if(track.Ended || track.Frames!=0 || track.Collider) continue;
                track.Collider=c;
                Plugin.Log.LogInfo($"PILOT blade track slot={slot} step={StartedSteps} id={c.GetInstanceID()} name={c.name} tag={c.tag} shape={c.GetType().Name}");
            }
        }
        for(int slot=0;slot<blades.Length;slot++)
        {
            var track=blades[slot];
            if(track.Ended) continue;
            var c=track.Collider;
            if(!c || !c!.isActiveAndEnabled)
            {
                if(track.Frames==0) continue;
                Plugin.Log.LogInfo($"PILOT blade end slot={slot} step={StartedSteps} samples={track.Frames} center={track.Center} travel={track.Travel}");
                track.Ended=true;
                continue;
            }
            shapeIndex=slot+1;
            SendShape(c);
            track.Sample(c.bounds.center);
        }
    }

    private void TickBlade()
    {
        if(room.Host)
        {
            if(!patternLaunched)
            {
                bladeStart=steps;
                patternLaunched=true;
                actor.Player.InvincibleTime=60;
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
            }
            if(steps-bladeStart>1300) throw new InvalidOperationException("Missing blade window");
            if(!blades[0].Ended || !blades[1].Ended || pendingDashTimers!=0) return;
        }
        else if(!peerDone) return;
        Plugin.Log.LogInfo($"PILOT blade host={room.Host} arc={blades[0].Frames} dash={blades[1].Frames} arcTravel={blades[0].Travel} dashTravel={blades[1].Travel} centerError={maxCenterError:F6} sizeError={maxSizeError:F6}");
        foreach(var track in blades)
            if(track.Frames<2 || track.Travel<=0.01f || !ShapeMatches)
                throw new InvalidDataException("Blade trajectory mismatch");
        done=true;
        Send(Control.Done);
    }

    private void StopShapeTrial()
    {
        if(shapeRun!=null) Plugin.Instance.StopCoroutine(shapeRun);
        if(shapeBullet!=null && shapeBullet.gameObject.activeSelf) AssetUtil.Recycle(shapeBullet);
        if(replica!=null) Object.Destroy(replica.gameObject);
        if(BladeTrial && !room.Host)
            foreach(var track in blades)
                if(track.Collider) Object.Destroy(track.Collider!.gameObject);
    }
}
#endif
