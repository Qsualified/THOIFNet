#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using UnityEngine;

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
#endif
