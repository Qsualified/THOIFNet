#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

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
            laser.Emitter!=null && ReferenceEquals(laser.Body,ReadRawMember(laser.Emitter,"_durationEffect"));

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
