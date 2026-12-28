#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal static partial class ClownpiecePatternTest
{
    private static readonly bool LaserEnabled=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_LASER")=="1";
    private static readonly bool SweepTrial=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_LASER_SWEEP")=="1";
    internal static bool LaserTrial=>LaserEnabled && ProxyEnabled && ClownpieceDerivedTest.Enabled && Normal0;
    private static LaserSamples? laserTrial;
    private static Rigidbody2D? sweepBody;

    private sealed class LaserSamples
    {
        internal int LastPlacement=-100,Checks,Entries,Stays,Exits,Protected,Reentries;
        internal readonly HashSet<uint> Beams=new(),Entered=new();
        internal readonly List<Collider2D> Nearby=new();
        internal Vector2 Center,Normal;
        internal BoxCollider2D[] Pair=Array.Empty<BoxCollider2D>();
        internal bool FirstInside,SecondInside,SawProtection;
        internal int FirstContact,LastContact,DoubleSteps,FirstHit,SecondHit;
        internal int AcceptedStep=-1;
    }

    // The native beams are too short to guarantee a full invincibility window.
    // These two trigger strips cross the stationary guest before the first real warning.
    private static void SweepLasers(NetworkSession room,int step)
    {
        if(step<35) return;
        var t=laserTrial??=new LaserSamples();
        if(sweepBody==null)
        {
            var root=new GameObject("THOIFNet-LaserSweep");
            sweepBody=root.AddComponent<Rigidbody2D>();
            sweepBody.bodyType=RigidbodyType2D.Kinematic;
            sweepBody.position=new Vector2(-6,2);
            t.Pair=new[]{root.AddComponent<BoxCollider2D>(),root.AddComponent<BoxCollider2D>()};
            for(int i=0;i<t.Pair.Length;i++)
            {
                var strip=t.Pair[i];
                strip.isTrigger=true;
                strip.size=new Vector2(0.3f,4);
                strip.offset=new Vector2(0,i*0.4f);
            }
            return;
        }
        int before=proxyHitsSent;
        SampleLaser(room,step,uint.MaxValue,t.Pair[0],ref t.FirstInside);
        SampleLaser(room,step,uint.MaxValue-1,t.Pair[1],ref t.SecondInside);
        if(t.FirstInside && t.SecondInside)
        {
            if(t.DoubleSteps==0) t.FirstContact=step;
            t.LastContact=step;
            t.DoubleSteps++;
            if(proxyCoreInvincible) t.SawProtection=true;
        }
        if(before!=proxyHitsSent)
        {
            if(proxyHitsSent!=before+1 || !t.FirstInside || !t.SecondInside)
                throw new InvalidOperationException("Unexpected double laser damage");
            if(before==0) t.FirstHit=step;
            else if(before==1 && t.SawProtection && !proxyCoreInvincible) t.SecondHit=step;
        }
        if(step<210)
        {
            float x=step<180?Mathf.Min(-4.5f,-6f+(step-35)*0.075f):-4.5f+(step-180)*0.075f;
            sweepBody.MovePosition(new Vector2(x,2));
            return;
        }
        UnityEngine.Object.Destroy(sweepBody.gameObject);
        sweepBody=null;
        Plugin.Log.LogInfo($"PILOT laser sweep first={t.FirstContact} last={t.LastContact} doubleSteps={t.DoubleSteps} entries={t.Entries} exits={t.Exits} hits={proxyHitsSent} firstHit={t.FirstHit} secondHit={t.SecondHit} sawProtection={t.SawProtection} hp={proxyCoreHp}");
        if(t.Entries!=2 || t.Exits!=2 || t.LastContact-t.FirstContact+1!=t.DoubleSteps ||
            t.FirstHit<=t.FirstContact || t.SecondHit<=t.FirstHit || proxyHitsSent!=2)
            throw new InvalidOperationException("Incomplete continuous double laser sweep");
        laserTrial=new LaserSamples();
    }

    internal static void SampleLaser(NetworkSession room,int step,uint id,Collider2D damage,ref bool overlap)
    {
        if(!room.Connected || !damage.isActiveAndEnabled || !damage.attachedRigidbody.simulated ||
            !proxyPoseSeen || Time.realtimeSinceStartup-proxyPoseTime>0.5f)
        {
            overlap=false;
            return;
        }
        var trial=laserTrial??=new LaserSamples();
        if(trial.Beams.Add(id) && !SweepTrial && !ClownpieceDerivedTest.NativeTrial && step-trial.LastPlacement>=40)
        {
            // Aim the isolated guest at a point on this real beam near the middle of the arena.
            var point=damage.ClosestPoint(new Vector2(0,4));
            var normal=damage.transform.up;
            ClownpieceDerivedTest.Send(DerivedEventKind.LaserProbe,id,0,0,point.x,point.y,normal.x,normal.y);
            trial.LastPlacement=step;
            Plugin.Log.LogInfo($"PILOT laser beam={id} step={step} shape={damage.GetType().Name} point={point} angle={damage.transform.eulerAngles.z:F2}");
        }
        var center=ProxyCurrentCenter(out _);
        float distance=Vector2.Distance(center,damage.ClosestPoint(center));
        bool inside=distance<=proxyCoreRadius;
        Physics2D.OverlapCircle(center,proxyCoreRadius,new ContactFilter2D {useTriggers=true},trial.Nearby);
        if(inside!=trial.Nearby.Contains(damage) && Mathf.Abs(distance-proxyCoreRadius)>0.001f)
            throw new InvalidOperationException($"Laser {id} closest point disagrees with physics at {step}");
        trial.Checks++;
        bool stay=inside && overlap;
        if(inside && !overlap)
        {
            trial.Entries++;
            if(!trial.Entered.Add(id)) trial.Reentries++;
        }
        if(!inside && overlap) trial.Exits++;
        overlap=inside;
        // PlayerHeart checks EnemyLaser in OnTriggerStay2D, including after invincibility expires.
        if(!stay || !proxyCoreNormal || proxyCoreHp<=0) return;
        trial.Stays++;
        float now=Time.realtimeSinceStartup;
        if(proxyCoreInvincible || now<proxyPredictedInvincibleUntil)
        {
            trial.Protected++;
            return;
        }
        int amount=damage.name.Contains("哆来咪高伤害激光")?2:1;
        trial.AcceptedStep=step;
        proxyPredictedInvincibleStart=now;
        proxyPredictedInvincibleUntil=now+2.05f;
        proxyHitsSent++;
        room.SendProxyHit(new ProxyHitPacket(room.Epoch,++nextProxyHitId,id,-1,step,amount));
        Plugin.Log.LogInfo($"PILOT laser hit={nextProxyHitId} beam={id} step={step} amount={amount} distance={distance:F4} radius={proxyCoreRadius:F4}");
    }

    internal static void PlaceLaserProbe(DerivedPacket packet)
    {
        var trial=laserTrial??=new LaserSamples();
        trial.LastPlacement=currentStep;
        trial.Center=new Vector2(packet.F0,packet.F1);
        trial.Normal=new Vector2(packet.F2,packet.F3);
    }

    private static void MoveLaserProbe(int step)
    {
        if(ClownpieceDerivedTest.NativeTrial)
        {
            laserTrial??=new LaserSamples();
            laserTrial.Center=ClownpieceDerivedTest.ContactPoint;
            laserTrial.LastPlacement=step;
        }
        if(laserTrial==null) return;
        int age=step-laserTrial.LastPlacement;
        if(age>36) return;
        var actor=ActorContexts.Primary!;
        var center=SuikaPatternTest.Center(PlayerCore(actor)!);
        var target=laserTrial.Center;
        if(age is >=10 and <18) target+=laserTrial.Normal*1.5f;
        HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)(target-center));
        Player.Rigidbody2D.linearVelocity=Vector2.zero;
    }

    private static void ReportLaser(bool host,float startHp,float endHp)
    {
        if(!host)
        {
            Plugin.Log.LogInfo($"PILOT laser received={guestProxyHitIds.Count} hp={startHp}->{endHp}");
            if(ClownpieceDerivedTest.NativeTrial && ClownpieceDerivedTest.MixedOrder &&
                (guestProxyHitIds.Count!=2 || startHp-endHp!=3))
                throw new InvalidOperationException("Guest mixed order damage mismatch");
            return;
        }
        var t=laserTrial!;
        int hits=proxyHitsSent-(SweepTrial?2:0)-proxyHostHits.Count;
        Plugin.Log.LogInfo($"PILOT laser beams={t.Beams.Count} checks={t.Checks} entries={t.Entries} stays={t.Stays} exits={t.Exits} reentries={t.Reentries} protected={t.Protected} hits={hits}");
    }
}

// The native emitter feeds the same sweep and overlap checks as the replicated beam.
internal static partial class ClownpieceDerivedTest
{
    private static readonly bool NativeEnabled=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_LASER_NATIVE")=="1";
    internal static bool NativeTrial=>NativeEnabled && ClownpiecePatternTest.LaserTrial;
    internal static readonly bool MixedOrder=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_MIXED_ORDER")=="1";
    internal static readonly Vector2 ContactPoint=new(-6,3);
    private static NativeContacts? nativeTrial;

    private sealed class NativeContacts
    {
        internal int NativeAmount;
        private float initialHp;
        private GameObject? highRoot;
        internal Collider2D? HighDamage;
        private bool highOverlap;
        private int orderedPairs;
        internal CircleCollider2D? Wall;
        internal LaserHitAndChild? Beam;
        internal bool Impact,GroundRay,StopRay;
        private HostLaser? first,second,mixed;
        private int pairStep,mixedStep,pairStays;
        private float beforeWall;
        internal Collider2D? WallBeam;
        internal bool NativeWallHit;

        internal void Dispose()
        {
            if(Wall!=null) Object.Destroy(Wall.gameObject);
            if(highRoot!=null) Object.Destroy(highRoot);
        }

        // No matching named asset was found in the 1.0.99 catalog bundles.
        // Exercise the native name check and the proxy against the same isolated trigger.
        private void StartHighDamageProbe()
        {
            initialHp=Player.Instance.CurHP;
            highRoot=new GameObject("THOIFNet-TestOnly-哆来咪高伤害激光") {tag="EnemyLaser"};
            highRoot.transform.position=new Vector3(-4.5f,2,0);
            highRoot.AddComponent<Rigidbody2D>().bodyType=RigidbodyType2D.Kinematic;
            var box=highRoot.AddComponent<BoxCollider2D>();
            box.size=new Vector2(5,4);
            box.isTrigger=true;
            HighDamage=box;
        }

        private static bool Live(HostLaser laser)=>laser.Damage!=null && laser.Damage.isActiveAndEnabled &&
            laser.Emitter!=null && ReferenceEquals(laser.Body,ClownpiecePatternTest.ReadMember(laser.Emitter,"_durationEffect"));

        private static void Position(HostLaser laser)
        {
            var tr=laser.Body!.transform;
            Vector2 axis=(Vector2)laser.Damage!.bounds.center-(Vector2)tr.position;
            tr.position+=(Vector3)(ContactPoint-(Vector2)tr.position-axis.normalized*3f);
            Plugin.Log.LogInfo($"PILOT laser position id={laser.Id} emitter={laser.Emitter.GetInstanceID()} shape={laser.Damage.GetInstanceID()} origin={tr.position} axis={axis.normalized}");
        }

        internal void Step(NetworkSession room,int step)
        {
            if(MixedOrder)
            {
                if(step==120)
                {
                    StartHighDamageProbe();
                    highRoot!.transform.position=ContactPoint;
                    ((BoxCollider2D)HighDamage!).size=Vector2.one;
                }
                if(step>120 && orderedPairs<2 && ClownpiecePatternTest.SampleOrder(room,step,HighDamage!,ref highOverlap,orderedPairs))
                    orderedPairs++;
                return;
            }
            if(step==120) StartHighDamageProbe();
            if(step>120 && step<145)
                ClownpiecePatternTest.SampleLaser(room,step,uint.MaxValue,HighDamage!,ref highOverlap);
            if(step==145)
            {
                highRoot!.SetActive(false);
                Plugin.Log.LogInfo($"PILOT laser high fixture=true nativeAmount={NativeAmount} p1={initialHp}->{Player.Instance.CurHP}");
            }
            if(step<250) return;
            if(first==null && step<620)
            {
                var pair=hostLasers.Where(Live).Take(2).ToArray();
                if(pair.Length<2) return;
                first=pair[0];second=pair[1];
                Position(first);
                Position(second);
                pairStep=step;
                beforeWall=Player.Instance.CurHP;
                WallBeam=first.Damage;
                Beam=first.Body!.GetComponent<LaserHitAndChild>();
                var wall=new GameObject("THOIFNet-LaserHit") {tag="Ground"};
                wall.transform.position=Vector2.Lerp(first.Body.transform.position,ContactPoint,0.5f);
                Wall=wall.AddComponent<CircleCollider2D>();
                Wall.radius=0.35f;
                Wall.isTrigger=false;
                return;
            }
            if(Impact && first!=null && step<=pairStep+25 && Live(first) && Live(second!))
            {
                // Keep P1 on beam one below the intersection. Both beams cover P2.
                if(!NativeWallHit)
                {
                    Vector2 axis=(ContactPoint-(Vector2)first.Body!.transform.position).normalized;
                    Vector2 core=ContactPoint+axis*1.9f;
                    var actor=ActorContexts.Primary!;
                    var delta=core-(Vector2)Player.Heart.transform.position;
                    HeroPlaytestTest.At(actor,actor.Player.transform.position+(Vector3)delta);
                }
                bool staying=first.Overlap && second!.Overlap;
                ClownpiecePatternTest.SampleLaser(room,step,first.Id,first.Damage!,ref first.Overlap);
                ClownpiecePatternTest.SampleLaser(room,step,second!.Id,second.Damage!,ref second.Overlap);
                if(staying && first.Overlap && second.Overlap) pairStays++;
            }
            if(step==pairStep+14 && Wall!=null) Wall.tag="LaserHit";
            if(step==pairStep+26 && Wall!=null)
            {
                Plugin.Log.LogInfo($"PILOT laser pair ids={first!.Id},{second!.Id} start={pairStep} doubleStaysAfterImpact={pairStays} groundRay={GroundRay} stopRay={StopRay} nativeWallHit={NativeWallHit} p1={beforeWall}->{Player.Instance.CurHP}");
                Object.Destroy(Wall.gameObject);
            }
            if(step<700) return;
            if(mixed==null && ClownpiecePatternTest.HasMixedBullet)
            {
                mixed=hostLasers.FirstOrDefault(Live);
                if(mixed==null) return;
                Position(mixed);
                mixedStep=step;
                return;
            }
            if(mixed!=null && step<=mixedStep+16 && Live(mixed))
                ClownpiecePatternTest.SampleMixed(room,step,mixed.Id,mixed.Damage!,ref mixed.Overlap);
        }
    }

    [HarmonyPatch(typeof(Player),nameof(Player.Hit))]
    private static class NativeDamageProbe
    {
        private static bool Prepare()=>NativeEnabled;
        private static void Prefix(Collider2D __0,int __1)
        {
            var t=nativeTrial;
            if(t==null || __0==null) return;
            if(__0==t.HighDamage) t.NativeAmount=__1;
            if(t.Impact && !t.NativeWallHit && __0==t.WallBeam)
            {
                t.NativeWallHit=true;
                Plugin.Log.LogInfo($"PILOT laser native wall step={currentStep} shape={__0.GetInstanceID()} heart={Player.Heart.transform.position} amount={__1}");
            }
        }
    }

    [HarmonyPatch(typeof(LaserHitAndChild),"CastHits")]
    private static class WallProbe
    {
        private static bool Prepare()=>NativeEnabled;
        private static void Postfix(LaserHitAndChild __instance,Vector2 __0,Vector2 __1,
            List<RaycastHit2D> ____raycastHits,int __result)
        {
            var t=nativeTrial;
            if(t==null || t.Wall==null || __instance!=t.Beam) return;
            for(int i=0;i<__result;i++)
            {
                var hit=____raycastHits[i];
                if(hit.collider!=t.Wall) continue;
                bool ground=t.Wall.CompareTag("Ground");
                if(ground?t.GroundRay:t.StopRay) return;
                if(ground) t.GroundRay=true;
                else t.StopRay=true;
                Plugin.Log.LogInfo($"PILOT laser ray step={currentStep} tag={t.Wall.tag} origin={__0} direction={__1} hit={hit.point} target={ContactPoint}");
                return;
            }
        }
    }

    [HarmonyPatch(typeof(LaserHitAndChild),"PlaceGroundEffect")]
    private static class ImpactProbe
    {
        private static bool Prepare()=>NativeEnabled;
        private static void Postfix(LaserHitAndChild __instance,Vector2 __0,bool __result)
        {
            var t=nativeTrial;
            if(!__result || t==null || t.Impact || t.Wall==null || __instance!=t.Beam ||
                Vector2.Distance(__0,t.Wall.transform.position)>t.Wall.radius+0.01f) return;
            t.Impact=true;
            Plugin.Log.LogInfo($"PILOT laser impact step={currentStep} point={__0} wall={t.Wall.transform.position} target={ContactPoint}");
        }
    }
}

internal static partial class ClownpiecePatternTest
{
    private static HostShot? MixedBullet=>activeHostShots.Values.FirstOrDefault(s=>s.Bullet && !s.Bullet.isDestoryed &&
        s.Bullet.CanHitTarget && s.Bullet.CanInteraction && s.Bullet.CanBeBlockByPlayer && !s.ProxyOverlap);
    internal static bool HasMixedBullet=>MixedBullet!=null;

    internal static bool SampleOrder(NetworkSession room,int step,Collider2D beam,ref bool overlap,int pair)
    {
        // Prime one stay without changing HP. Re-arm after the guest's previous hit has resolved.
        if(!overlap)
        {
            SampleLaser(room,step,uint.MaxValue,beam,ref overlap);
            return false;
        }
        if(!proxyCoreNormal || proxyCoreInvincible || Time.realtimeSinceStartup<proxyPredictedInvincibleUntil ||
            proxyCoreHp!=(pair==0?6:4) || Time.realtimeSinceStartup-proxyPoseTime>0.5f) return false;
        var shot=MixedBullet;
        if(shot==null) return false;
        var bullet=shot.Bullet;
        bullet.transform.position=ProxyCurrentCenter(out _);
        int before=proxyHitsSent,protectedBefore=laserTrial!.Protected;
        int rejectedBefore=proxyPredictedInvincibleRejects;
        if(pair==0) SampleLaser(room,step,uint.MaxValue,beam,ref overlap);
        ProxyCheckHost(room,step);
        if(pair==1) SampleLaser(room,step,uint.MaxValue,beam,ref overlap);
        bool recycled=shot.HitPlayer && !activeHostShots.ContainsKey(bullet);
        bool suppressed=pair==0?shot.ProxyOverlap && proxyPredictedInvincibleRejects>rejectedBefore:
            laserTrial.Protected==protectedBefore+1;
        Plugin.Log.LogInfo($"PILOT laser mixed pair={pair} step={step} first={(pair==0?"laser":"bullet")} hpBefore={proxyCoreHp} notifications={proxyHitsSent-before} secondProtected={suppressed} bulletRecycled={recycled}");
        if(!overlap || proxyHitsSent!=before+1 || !suppressed || !recycled)
            throw new InvalidOperationException("Mixed contact order mismatch");
        overlap=false;
        return true;
    }

    internal static void SampleMixed(NetworkSession room,int step,uint id,Collider2D damage,ref bool overlap)
    {
        var shot=MixedBullet;
        if(!overlap || shot==null || proxyHostHits.Count>0)
        {
            SampleLaser(room,step,id,damage,ref overlap);
            return;
        }
        var center=ProxyCurrentCenter(out _);
        shot.Bullet.transform.position=(Vector3)center;
        int before=proxyHitsSent,protectedBefore=laserTrial!.Protected;
        ProxyCheckHost(room,step);
        SampleLaser(room,step,id,damage,ref overlap);
        Plugin.Log.LogInfo($"PILOT laser mixed step={step} beam={id} batch={shot.Wave.BatchId} point={shot.PointIndex} recycled={shot.HitPlayer && !activeHostShots.ContainsKey(shot.Bullet)} stay={overlap} protected={laserTrial.Protected-protectedBefore} notifications={proxyHitsSent-before}");
    }
}
#endif
