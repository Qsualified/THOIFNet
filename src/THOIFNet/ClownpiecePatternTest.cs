#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Pool;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Phase 5B-1b: display-only replacement pilot for Clownpiece challenge stage 3 bullet 50 (StarRed).
// Native emission, hits, blocking recycle, 20001/clones/lasers and all damage stay authoritative on host.
internal static partial class ClownpiecePatternTest
{
    internal const int TargetBulletId=50;
    internal static bool Normal0;
    internal static void Configure(bool normal0)=>Normal0=normal0;
    // Verified by 5A W02/W11 (dist=1.0000 exact) and RangeEmitter.SpawnBullet IL (aiEmitterData.distance).
    internal const float SpawnDistance=1.0f;
    private const int GuestPoolCapacity=64; // Covers measured 5A maxActive=45 without cold builds mid-wave.
    private const int SafetyMaxSteps=2500;
    private const float SafetyMaxSeconds=45f;
    private const int TailStepsAfterSecondWave=250;
    private const int WaveGapStepsThreshold=20;

    private const float BulletWorldRadius=0.2025f;
    internal static readonly string? ContactMode=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_CONTACT");
    internal static bool ContactHost=>Enabled && ContactMode is "p1" or "both";
    internal static bool ContactGuest=>Enabled && ContactMode is "p2" or "both" or "p2p1";
    internal static bool ContactOrderP2P1=>Enabled && ContactMode=="p2p1";
    private static bool ContactRecordHost=>ContactHost || ContactOrderP2P1;
    private static readonly int ContactLead=int.TryParse(Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_CONTACT_LEAD"),out int lead)&&lead>0?lead:1;
    private static readonly bool ContactHold=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_CONTACT_HOLD")=="1";
    private static readonly int ProxyInvincibleReportDelay=int.TryParse(Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PROXY_REPORT_DELAY"),out int rdelay)&&rdelay>0?rdelay:0;
    private static readonly bool ProxyMoveP2=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_P2_MOVE")=="1";
    private static readonly bool ProxyForceNonBlockable=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PROXY_NONBLOCK")=="1";
    private static readonly bool ProxySelfTest=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PROXY_SELFTEST")=="1";
    private static float proxyMoveDir=1f;
    private static uint proxyEpoch;private static int proxyEpochResets;
    private static bool? proxyEpochSelfTestOk;
    internal static readonly bool Enabled=Plugin.Isolated && Plugin.LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PATTERN")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_BASELINE")!="1" &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THOIFNET_SUIKA_WAVE")) &&
        Environment.GetEnvironmentVariable("THOIFNET_SUIKA_PATTERN")!="1";
    internal static readonly bool ProxyEnabled=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PROXY")=="1" && Enabled;
    private static readonly bool TargetPilot=ProxyEnabled &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_TARGET")=="1";
    private static GameObject? guestTarget;
    private static float lastTargetPoseTime;

    // Called on the host only after the movement step, clock and epoch have been accepted.
    internal static void ConfirmGuestTarget(Vector3 body)
    {
        if(!TargetPilot || !Normal0 || !active) return;
        if(proxyCoreHp<=0f || proxyCoreRadius<=0f)
        {
            guestTarget?.SetActive(false);
            return;
        }
        if(guestTarget==null)
        {
            guestTarget=new GameObject("THOIFNet-P2-Heart");
            guestTarget.SetActive(false);
            guestTarget.AddComponent<TargetTool>().TargetId=EnumTargetId.Player;
            if(TargetLife)
            {
                guestBody=new GameObject("THOIFNet-P2-Body").transform;
                guestBody.SetParent(guestTarget.transform,false);
            }
        }
        lastTargetPoseTime=proxyPoseTime;
        guestTarget.transform.position=proxyCoreCenter;
        if(TargetLife) guestBody.position=body;
        if(!guestTarget.activeSelf) guestTarget.SetActive(true);
    }
    internal static readonly bool ProxyRetry=ProxyEnabled &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PROXY_RETRY")=="1";
    internal static readonly bool ProxyDisconnect=ProxyRetry || ProxyEnabled &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PROXY_DISCONNECT")=="1";
    internal static int CrossEpochBorrows {get; private set;}
    internal static bool FirstHitReceived => guestProxyHitIds.Contains(1);
    internal static ProxyHitPacket FirstHit {get; private set;}
    internal static bool CanDisconnect => guestProxyHitIds.Count>0 && activeGuestShots.Count>0;
    internal static bool SentProxyHit => proxyHitsSent>0 && proxyPoseSeen;
    internal static string DisconnectState =>
        $"poses={proxyPoseCount} sent={proxyHitsSent} received={guestProxyHitIds.Count} hostShots={activeHostShots.Count} guestShots={activeGuestShots.Count}";

    internal static void CheckDisconnected()
    {
        if(active || proxyEpoch!=0 || proxyPoseSeen || proxyHitsSent!=0 || nextProxyHitId!=0 ||
            proxyPredictedInvincibleUntil!=-1f || guestProxyHitIds.Count!=0 || proxyGuestHits.Count!=0 ||
            activeHostShots.Count!=0 || pendingEnds.Count!=0 || activeGuestShots.Count!=0 ||
            guestPool!=null || guestTemplate!=null || ClownpieceDerivedTest.ActiveGuestCount!=0)
            throw new InvalidOperationException("Clownpiece proxy state survived disconnect");
    }

    internal readonly struct ProxyHitPacket
    {
        internal readonly uint Epoch,HitId,BatchId;
        internal readonly int PointIndex,HostStep,Amount;
        internal ProxyHitPacket(uint epoch,uint hitId,uint batchId,int pointIndex,int hostStep,int amount)
        {Epoch=epoch;HitId=hitId;BatchId=batchId;PointIndex=pointIndex;HostStep=hostStep;Amount=amount;}
    }
    internal const int ProxyHitPacketSize=24;
    internal static bool TryReadProxyHit(NetDataReader r,out ProxyHitPacket packet)
    {
        packet=default;
        if(r.AvailableBytes!=ProxyHitPacketSize) return false;
        uint epoch=r.GetUInt(),hitId=r.GetUInt(),batchId=r.GetUInt();
        int point=r.GetInt(),hostStep=r.GetInt(),amount=r.GetInt();
        if(amount<=0 || amount>100) return false;
        packet=new ProxyHitPacket(epoch,hitId,batchId,point,hostStep,amount);
        return true;
    }

    private sealed class HostWave
    {
        internal uint BatchId,StreamSeq;
        internal int Number,EmitterId,ExpectedCount,Calls,BornCount,RecycledCount;
        internal ushort EmitterSlot;
        internal string EmitterName="",EmitterSkillHint="",MirrorFlag="";
        internal bool PerBullet,FirstPointInFixed;
        internal int NativeId,FirstStep,LastCallStep,FirstMoveDelta=-1;
        internal float FirstAngle,LastAngle,PrevAngle,Speed,WorldRadius,Scale,Damage;
        internal Vector2 Origin;
        internal bool HasPrevAngle,NonUniform;
        internal float SignedDeltaMin=float.PositiveInfinity,SignedDeltaMax=float.NegativeInfinity;
        internal double SignedDeltaSum;
        internal int SignedDeltaCount;
        internal ulong BornMask,SentStartMask,EndedMask;
        internal float MaxBirthOffsetError,MaxDirectionError;
        internal readonly Dictionary<int,float> PointAngles=new();
        internal readonly Dictionary<int,float> PointDamages=new();
        internal readonly List<PatternPointEntry> PendingEntries=new();
        internal readonly Dictionary<string,int> RecycleCauses=new();
        internal object? TargetStackFirst,TargetStackLast;
        internal int TargetStackCalls,TargetStackChangeCount;
        internal float TrackingAngleFirst,RangeCenter;
        internal bool HasTrackingAngle,HasLastTarget;
        internal Vector2 LastTargetPos;
        internal string EmitterBullets="";
        internal uint SweepId;
        internal int SweepCallStep;
    }

    private sealed class HostShot
    {
        internal HostWave Wave=null!;
        internal Bullet Bullet=null!;
        internal int PointIndex,BornStep;
        internal Vector2 BornPos;
        internal bool HitPlayer,OnHit,Moved;
        internal bool ProxyOverlap;
        internal ContactRecord? Contact;
    }

    internal sealed class ContactRecord
    {
        public uint BatchId;public int PointIndex,Age,HitStep=-1,RecycleStep=-1;
        public float BulletX,BulletY,PlayerX,PlayerY,HeartX,HeartY,HeartDistance,Damage,HpBefore=-1,HpAfter=-1;
        public bool Invincible,Blockable,IsDestroyed;
        public string State="",RecycleReason="";
    }

    internal sealed class GuestContactRecord
    {
        public uint BatchId;public int PointIndex,FirstOverlapStep=-1,OverlapSteps,BornGuestStep;
        public float MinDistance=float.PositiveInfinity,FirstDistance,Hp;
        public bool Invincible;public string State="",Accepted="";
    }

    private sealed class GuestReplica
    {
        internal uint LastEpoch;
        internal GameObject Root=null!;
        internal ParticleSystem[] Particles=Array.Empty<ParticleSystem>();
        internal TrailRenderer[] Trails=Array.Empty<TrailRenderer>();
    }

    private sealed class GuestShot
    {
        internal uint BatchId;
        internal int PointIndex,BornGuestStep,HostBornStep,Age;
        internal bool InFixed,Moved;
        internal Vector2 Position,Direction;
        internal float Speed,FixedDt;
        internal GuestReplica View=null!;
    }

    private sealed class GuestBatchSummary
    {
        internal uint BatchId;
        internal int BornStep,FirstGuestStep,Created,Ended,FirstMoveStep=-1;
        internal bool InFixed,Uniform;
        internal ulong PointMask,EndedMask;
        internal float OriginX,OriginY,FirstAngleDeg,SignedDeltaDeg,Speed,Scale;
        internal readonly Dictionary<string,int> EndReasons=new();
    }

    // Shared state
    private static int currentStep,launchStep=-1;
    private static float launchRealtime;
    private static bool active,reported;

    // Host state
    private static uint nextBatchId;
    private static ushort nextEmitterSlot;
    private static readonly Dictionary<int,ushort> emitterSlots=new();
    private static readonly List<HostWave> hostWaves=new();
    private static readonly Dictionary<CommonRangeEmitter,HostWave> latestByEmitter=new();
    private static readonly Dictionary<Bullet,HostShot> activeHostShots=new();
    private static readonly Dictionary<(uint BatchId,int EndStep,PatternEndReason Reason,bool InFixed),ulong> pendingEnds=new();
    private static readonly Dictionary<PatternEndReason,int> hostEndReasons=new();
    private static int hostCreated,hostEnded,hostMaxActive,hostSentStartMsgs,hostSentEndMsgs;
    private static int hostNonUniformWaves,hostSplitBatches;
    private static float hostMaxBirthOffsetError,hostMaxDirectionError;
    private static readonly HashSet<int> firstMoveDeltasNonFixed=new();
    private static readonly HashSet<int> firstMoveDeltasFixed=new();
    private static HostWave? issuing;
    private static int issuingPoint=-1;
    private static readonly HashSet<uint> sweepSourceWaves=new();
    private static int hostSweepCount,lastHostBulletSpawnStep=-1;
    private static Bullet? initBullet;
    private static Transform? initSource;
    private static long udpSentBefore,udpRecvBefore;
    private static bool hostContactPlaced,guestContactPlaced;
    private static Vector3 guestContactFootPosition;
    private static HostShot? contactTarget;
    private static object? hostContactPlacement,guestContactPlacement;
    private static (uint BatchId,int PointIndex)? guestContactTarget;
    private static readonly List<ContactRecord> hostContacts=new();
    private static readonly List<GuestContactRecord> guestContacts=new();
    private static readonly List<object> hostHitCalls=new(),hostHpTimeline=new();
    private static float lastContactHp=-1f;private static bool lastContactInvincible;
    private static bool proxyPoseSeen;private static float proxyPoseTime;
    private static int proxyPoseCount,proxyPosesWritten,proxyContacts,proxyHitsSent,proxyStaleRejects,proxyStateRejects,proxyInvincibleRejects,proxyPredictedInvincibleRejects,proxyBulletRejects;
    private static float proxyPredictedInvincibleStart=-1f,proxyPredictedInvincibleUntil=-1f;
    private static int proxyGuestInvincibleStartStep=-1,proxyDelayedInvincibleSamples;
    private static uint nextProxyHitId;
    private static Vector2 proxyCoreCenter,proxyCoreVelocity;private static float proxyCoreRadius,proxyCoreInvincibleTime,proxyCoreHp;
    private static float proxyPoseStamp,proxyPoseLatency;
    private static bool proxyCoreNormal,proxyCoreInvincible;
    private static readonly List<object> proxyHostContacts=new(),proxyHostHits=new(),proxyGuestHits=new(),proxyGuestHpTimeline=new();
    private static bool proxyOrderPlaced;private static object? proxyOrderPlacement;
    private static readonly HashSet<uint> guestProxyHitIds=new();
    private static float lastGuestProxyHp=-1f;private static bool lastGuestProxyInvincible;

    // Guest state
    private static PatternStreamTracker tracker=new();
    private static ObjectPool<GuestReplica>? guestPool;
    private static GameObject? guestTemplate;
    private static readonly Dictionary<(uint BatchId,int PointIndex),GuestShot> activeGuestShots=new();
    private static readonly Dictionary<uint,GuestBatchSummary> guestBatches=new();
    private static readonly Dictionary<PatternEndReason,int> guestEndReasons=new();
    private static int guestCreated,guestEnded,guestMaxActive,guestStartMsgs,guestEndMsgs;
    private static int guestPoolCreated,guestPoolReused,guestPrewarmedCount;
    private static double guestPrewarmMs=-1;
    private static bool guestPrewarmOk;
    private static long guestUdpSentBefore,guestUdpRecvBefore;

    internal static void ResetSession()
    {
        if(sweepBody!=null) Object.Destroy(sweepBody.gameObject);
        sweepBody=null;
        laserTrial=null;
        if(trackingTrial!=null)
        {
            Object.Destroy(trackingTrial.Probe.gameObject);
            trackingTrial=null;
        }
        if(guestTarget!=null)
        {
            guestTarget.SetActive(false);
            if(TargetBuffer.TargetTransStack.TryGetValue(EnumTargetId.Player,out var targets) &&
                targets.Contains(guestTarget.transform))
                throw new InvalidOperationException("P2 target survived native unregister");
            Object.Destroy(guestTarget);
            guestTarget=null;
            guestBody=null!;
            Plugin.Log.LogInfo("PILOT proxy P2 target unregistered");
        }
        currentStep=0;launchStep=-1;launchRealtime=0;active=false;reported=false;
        nextBatchId=0;nextEmitterSlot=0;
        emitterSlots.Clear();hostWaves.Clear();latestByEmitter.Clear();
        activeHostShots.Clear();pendingEnds.Clear();hostEndReasons.Clear();
        hostCreated=hostEnded=hostMaxActive=hostSentStartMsgs=hostSentEndMsgs=0;
        hostNonUniformWaves=hostSplitBatches=0;
        hostMaxBirthOffsetError=hostMaxDirectionError=0;
        firstMoveDeltasNonFixed.Clear();firstMoveDeltasFixed.Clear();
        issuing=null;issuingPoint=-1;initBullet=null;initSource=null;
        sweepSourceWaves.Clear();hostSweepCount=0;lastHostBulletSpawnStep=-1;
        tracker.Clear();
        activeGuestShots.Clear();guestBatches.Clear();guestEndReasons.Clear();
        guestCreated=guestEnded=guestMaxActive=guestStartMsgs=guestEndMsgs=0;
        guestPoolCreated=guestPoolReused=guestPrewarmedCount=0;
        CrossEpochBorrows=0;
        FirstHit=default;
        guestPrewarmMs=-1;guestPrewarmOk=false;
        hostContactPlaced=guestContactPlaced=false;guestContactFootPosition=default;contactTarget=null;
        hostContactPlacement=guestContactPlacement=null;guestContactTarget=null;
        hostContacts.Clear();guestContacts.Clear();hostHitCalls.Clear();hostHpTimeline.Clear();
        lastContactHp=-1f;lastContactInvincible=false;
        ResetProxyRuntime();
        proxyEpoch=0;proxyEpochResets=0;proxyEpochSelfTestOk=null;
        ClownpieceDerivedTest.ResetSession();
    }

    internal static void BeginCapture(NetworkSession room,int step)
    {
        active=true;
        currentStep=step;
        launchStep=step;
        launchRealtime=Time.realtimeSinceStartup;
        tracker.Reset(room.Epoch);
        udpSentBefore=room.SentBytes;
        udpRecvBefore=room.ReceivedBytes;
        guestUdpSentBefore=room.SentBytes;
        guestUdpRecvBefore=room.ReceivedBytes;
        if(ProxyEnabled && ProxySelfTest) RunProxyEpochSelfTest(room);
        ClownpieceDerivedTest.BeginCapture(room,step);
    }

    internal static bool ReplacesBullet(GameObject? root)=>
        root!=null && root.TryGetComponent<Bullet>(out var bullet) && (int)bullet.BulletType==TargetBulletId;

    internal static void InitGuestPool(GameObject template)
    {
        // World.Clear retires the previous template even when we keep its stripped replicas.
        if(ProxyRetry && guestPool!=null)
        {
            guestTemplate=template;
            return;
        }
        DisposeGuestPool();
        guestTemplate=template;
        guestPool=new ObjectPool<GuestReplica>(()=>
        {
            var root=Object.Instantiate(guestTemplate!,guestTemplate!.transform.parent);
            root.SetActive(false);
            root.transform.SetParent(null,false);
            if(ProxyRetry) Object.DontDestroyOnLoad(root);
            guestPoolCreated++;
            return new GuestReplica {
                Root=root,
                Particles=root.GetComponentsInChildren<ParticleSystem>(true),
                Trails=root.GetComponentsInChildren<TrailRenderer>(true)
            };
        },actionOnRelease:view=>
        {
            foreach(var p in view.Particles) p.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
            foreach(var t in view.Trails) t.Clear();
            view.Root.SetActive(false);
        },actionOnDestroy:view=>
        {
            if(view.Root) Object.Destroy(view.Root);
        },defaultCapacity:GuestPoolCapacity,maxSize:128);
        var warmed=new List<GuestReplica>(GuestPoolCapacity);
        for(int i=0;i<GuestPoolCapacity;i++) warmed.Add(guestPool.Get());
        for(int i=0;i<warmed.Count;i++) guestPool.Release(warmed[i]);
        guestPrewarmedCount=warmed.Count;
    }

    internal static void DisposeGuestPool(bool keepForRetry=false)
    {
        if(guestPool==null) return;
        foreach(var shot in activeGuestShots.Values) guestPool.Release(shot.View);
        activeGuestShots.Clear();
        guestTemplate=null;
        if(keepForRetry) return;
        guestPool.Dispose();
        guestPool=null;
    }

    internal static void SetGuestPrewarm(bool ok,double ms) {guestPrewarmOk=ok;guestPrewarmMs=ms;}

    private static void ResetProxyRuntime()
    {
        proxyPoseSeen=false;proxyPoseTime=0;
        proxyPoseCount=proxyPosesWritten=proxyContacts=proxyHitsSent=proxyStaleRejects=proxyStateRejects=proxyInvincibleRejects=proxyPredictedInvincibleRejects=proxyBulletRejects=0;
        proxyPredictedInvincibleStart=proxyPredictedInvincibleUntil=-1f;
        proxyGuestInvincibleStartStep=-1;proxyDelayedInvincibleSamples=0;
        nextProxyHitId=0;proxyCoreCenter=proxyCoreVelocity=Vector2.zero;
        proxyCoreRadius=proxyCoreInvincibleTime=proxyCoreHp=0f;proxyCoreNormal=proxyCoreInvincible=false;
        proxyPoseStamp=proxyPoseLatency=0f;proxyMoveDir=1f;
        proxyHostContacts.Clear();proxyHostHits.Clear();proxyGuestHits.Clear();proxyGuestHpTimeline.Clear();
        guestProxyHitIds.Clear();lastGuestProxyHp=-1f;lastGuestProxyInvincible=false;
        proxyOrderPlaced=false;proxyOrderPlacement=null;
    }

    private static void EnsureProxyEpoch(uint epoch)
    {
        if(proxyEpoch==epoch) return;
        if(proxyEpoch!=0) proxyEpochResets++;
        ResetProxyRuntime();
        proxyEpoch=epoch;
    }

    private static void RunProxyEpochSelfTest(NetworkSession room)
    {
        ResetProxyRuntime();
        proxyEpoch=111;proxyEpochResets=0;
        proxyPoseSeen=true;proxyPredictedInvincibleStart=1f;proxyPredictedInvincibleUntil=2f;
        proxyCoreCenter=new Vector2(1,2);proxyCoreVelocity=new Vector2(3,4);
        proxyHostContacts.Add("x");proxyGuestHits.Add("y");guestProxyHitIds.Add(7);
        nextProxyHitId=9;proxyCoreNormal=true;proxyCoreInvincible=true;proxyDelayedInvincibleSamples=5;
        EnsureProxyEpoch(room.Epoch);
        bool ok=!proxyPoseSeen && proxyPredictedInvincibleStart<0f && proxyCoreCenter==Vector2.zero &&
            proxyCoreVelocity==Vector2.zero && proxyHostContacts.Count==0 && proxyGuestHits.Count==0 &&
            guestProxyHitIds.Count==0 && nextProxyHitId==0 && !proxyCoreNormal && !proxyCoreInvincible &&
            proxyDelayedInvincibleSamples==0 && proxyEpoch==room.Epoch && proxyEpochResets==1;
        proxyEpochSelfTestOk=ok;
        proxyEpochResets=0;
    }

    internal static void ProxyWritePose(NetDataWriter w,Player player,int guestStep,uint epoch)
    {
        EnsureProxyEpoch(epoch);
        CoopActor? actor=null;
        foreach(var candidate in ActorContexts.Actors)
            if(candidate.Player==player) {actor=candidate;break;}
        var core=actor!=null?PlayerCore(actor):PlayerCore(ActorContexts.Primary!);
        Vector2 center=core!=null?SuikaPatternTest.Center(core):(Vector2)player.transform.position;
        float radius=core!=null?SuikaPatternTest.Radius(core):0f;
        bool normal=Player.CurrentState!=null && Player.CurrentState.State==State.Normal;
        bool invincible=player.Invincible;
        float invincibleTime=player.InvincibleTime;
        if(!invincible) proxyGuestInvincibleStartStep=-1;
        else if(ProxyInvincibleReportDelay>0)
        {
            if(proxyGuestInvincibleStartStep<0) proxyGuestInvincibleStartStep=guestStep;
            if(guestStep-proxyGuestInvincibleStartStep<ProxyInvincibleReportDelay)
            {
                invincible=false;invincibleTime=0f;proxyDelayedInvincibleSamples++;
            }
        }
        var velocity=Player.Rigidbody2D!=null?Player.Rigidbody2D.linearVelocity:Vector2.zero;
        w.Put(center.x);w.Put(center.y);w.Put(radius);w.Put(invincibleTime);
        w.Put(player.CurHP);w.Put((byte)(normal?1:0));w.Put((byte)(invincible?1:0));
        w.Put(velocity.x);w.Put(velocity.y);
        proxyPosesWritten++;
    }

    internal static void ProxyReadPose(NetDataReader r,int hostStep,float oneWayLatencySeconds,float stamp,float hostGameTime,uint epoch)
    {
        EnsureProxyEpoch(epoch);
        if(r.AvailableBytes<22) throw new InvalidDataException("Truncated Clownpiece proxy pose");
        proxyCoreCenter=new Vector2(r.GetFloat(),r.GetFloat());
        proxyCoreRadius=r.GetFloat();
        proxyCoreInvincibleTime=r.GetFloat();
        proxyCoreHp=r.GetFloat();
        proxyCoreNormal=r.GetByte()!=0;
        proxyCoreInvincible=r.GetByte()!=0;
        if(r.AvailableBytes>=8) proxyCoreVelocity=new Vector2(r.GetFloat(),r.GetFloat());
        else proxyCoreVelocity=Vector2.zero;
        proxyPoseStamp=stamp;
        proxyPoseLatency=Mathf.Clamp(hostGameTime-stamp,0f,0.5f);
        proxyPoseSeen=true;proxyPoseTime=Time.realtimeSinceStartup;proxyPoseCount++;
        if(proxyCoreInvincible)
        {
            float now=Time.realtimeSinceStartup;
            float remaining=Mathf.Max(0f,proxyCoreInvincibleTime-Mathf.Max(0f,oneWayLatencySeconds));
            proxyPredictedInvincibleStart=Mathf.Min(proxyPredictedInvincibleStart<0f?now:proxyPredictedInvincibleStart,now);
            proxyPredictedInvincibleUntil=now+remaining;
        }
    }

    private static Vector2 ProxyCurrentCenter(out float extrapolationAge)
    {
        extrapolationAge=Mathf.Clamp(proxyPoseLatency+Mathf.Max(0f,Time.realtimeSinceStartup-proxyPoseTime),0f,0.5f);
        return proxyCoreCenter+proxyCoreVelocity*extrapolationAge;
    }

    private static void UpdateHostProxyOrder(int step)
    {
        if(proxyOrderPlaced || !ContactOrderP2P1 || !ProxyEnabled || !active || !CoopSession.Host) return;
        if(!proxyPoseSeen || Time.realtimeSinceStartup-proxyPoseTime>0.5f) return;
        var proxyCenter=ProxyCurrentCenter(out _);
        if(!proxyCoreNormal || proxyCoreInvincible || proxyCenter.y>2.5f) return;
        foreach(var shot in activeHostShots.Values.ToList())
        {
            var bullet=shot.Bullet;
            if(bullet==null || bullet.isDestoryed || !bullet.gameObject.activeInHierarchy) continue;
            if(!bullet.isFromEnemy || !bullet.CanInteraction || !bullet.CanHitTarget || !bullet.CanBeBlockByPlayer) continue;
            var bulletPos=(Vector2)bullet.transform.position;
            float bulletRadius=shot.Wave.WorldRadius>0f?shot.Wave.WorldRadius:BulletWorldRadius;
            float sum=bulletRadius+proxyCoreRadius;
            float distance=Vector2.Distance(bulletPos,proxyCenter);
            float margin=Mathf.Max(0.6f,shot.Wave.Speed*Time.fixedDeltaTime*2f);
            if(distance<=sum || distance>sum+margin) continue;
            var dir=(Vector2)bullet.transform.up;
            if(Vector2.Dot(dir,proxyCenter-bulletPos)<=0f) continue;
            var actor=LocalActor();
            var core=actor!=null?PlayerCore(actor):null;
            if(actor==null || core==null) return;
            var heart=SuikaPatternTest.Center(core);
            var player=actor.Player;
            var dest=(Vector2)player.transform.position+(proxyCenter-heart);
            HeroPlaytestTest.At(actor,new Vector3(dest.x,dest.y,player.transform.position.z));
            proxyOrderPlaced=true;
            proxyOrderPlacement=new {step,batch=shot.Wave.BatchId,point=shot.PointIndex,bulletPos=new[]{bulletPos.x,bulletPos.y},
                corePos=new[]{proxyCenter.x,proxyCenter.y},distance,sum,margin,
                hp=player.CurHP,invincible=player.Invincible,state=Player.CurrentState?.State.ToString()};
            return;
        }
    }

    private static void ProxyCheckHost(NetworkSession room,int step)
    {
        if(!ProxyEnabled || !active || !room.Host || !room.Connected) return;
        EnsureProxyEpoch(room.Epoch);
        if(!proxyPoseSeen || Time.realtimeSinceStartup-proxyPoseTime>0.5f)
        {
            if(activeHostShots.Count>0) proxyStaleRejects++;
            return;
        }
        var proxyCenter=ProxyCurrentCenter(out float extrapolationAge);
        foreach(var shot in activeHostShots.Values.ToList())
        {
            var bullet=shot.Bullet;
            if(bullet==null || bullet.isDestoryed || !bullet.gameObject.activeInHierarchy) continue;
            var bulletPos=(Vector2)bullet.transform.position;
            float bulletRadius=shot.Wave.WorldRadius>0f?shot.Wave.WorldRadius:BulletWorldRadius;
            float sum=bulletRadius+proxyCoreRadius;
            float distance=Vector2.Distance(bulletPos,proxyCenter);
            if(distance>sum)
            {
                shot.ProxyOverlap=false;
                continue;
            }
            if(shot.ProxyOverlap) continue;
            shot.ProxyOverlap=true;
            if(ProxyForceNonBlockable) bullet.CanBeBlockByPlayer=false;
            bool blockable=bullet.CanBeBlockByPlayer;
            bool bulletOk=bullet.isFromEnemy && bullet.CanInteraction && bullet.CanHitTarget && !bullet.isDestoryed;
            float now=Time.realtimeSinceStartup;
            bool localInvincible=now>=proxyPredictedInvincibleStart && now<proxyPredictedInvincibleUntil;
            bool invincible=proxyCoreInvincible || localInvincible;
            bool accepted=bulletOk && proxyCoreNormal && !invincible;
            if(proxyHostContacts.Count<128)
                proxyHostContacts.Add(new {step,age=step-shot.BornStep,batch=shot.Wave.BatchId,point=shot.PointIndex,
                    bulletPos=new[]{bulletPos.x,bulletPos.y},corePos=new[]{proxyCenter.x,proxyCenter.y},
                    rawCorePos=new[]{proxyCoreCenter.x,proxyCoreCenter.y},velocity=new[]{proxyCoreVelocity.x,proxyCoreVelocity.y},
                    extrapolationAge,proxyPoseLatency,distance,sum,coreRadius=proxyCoreRadius,bulletRadius,
                    bulletOk,blockable,normal=proxyCoreNormal,invincible,guestInvincible=proxyCoreInvincible,localInvincible,
                    coreHp=proxyCoreHp,coreInvincibleTime=proxyCoreInvincibleTime,accepted});
            proxyContacts++;
            if(!bulletOk) {proxyBulletRejects++;continue;}
            if(!proxyCoreNormal) {proxyStateRejects++;continue;}
            if(proxyCoreInvincible) {proxyInvincibleRejects++;continue;}
            if(localInvincible)
            {
                proxyPredictedInvincibleRejects++;
                // OnHitPlayer still consumes the blockable shot in the laser's hit step.
                if(blockable && LaserTrial && laserTrial?.AcceptedStep==step)
                {
                    shot.HitPlayer=true;
                    AssetUtil.Recycle(bullet);
                }
                continue;
            }
            if(!accepted) continue;
            if(now>=proxyPredictedInvincibleUntil)
            {
                proxyPredictedInvincibleStart=now+0.05f;
                proxyPredictedInvincibleUntil=proxyPredictedInvincibleStart+2f;
            }
            if(blockable) shot.HitPlayer=true;
            uint hitId=++nextProxyHitId;
            int amount=ProjectileDamagePatch.Amount(bullet.Damage);
            proxyHitsSent++;
            if(proxyHostHits.Count<128)
                proxyHostHits.Add(new {step,hitId,batch=shot.Wave.BatchId,point=shot.PointIndex,amount,
                    blockable,recycled=blockable,
                    bulletPos=new[]{bulletPos.x,bulletPos.y},corePos=new[]{proxyCenter.x,proxyCenter.y},distance,extrapolationAge});
            if(blockable) AssetUtil.Recycle(bullet);
            var packet=new ProxyHitPacket(room.Epoch,hitId,shot.Wave.BatchId,shot.PointIndex,step,amount);
            if(ProxyRetry && hitId==1) FirstHit=packet;
            room.SendProxyHit(packet);
        }
    }

    internal static void ReceiveProxy(NetworkSession room,ProxyHitPacket packet)
    {
        if(!ProxyEnabled || !active || room.Host || packet.Epoch!=room.Epoch) return;
        EnsureProxyEpoch(packet.Epoch);
        if(!guestProxyHitIds.Add(packet.HitId)) return;
        var p=Player.Instance;
        if(proxyGuestHits.Count<128)
            proxyGuestHits.Add(new {step=currentStep,hitId=packet.HitId,batch=packet.BatchId,point=packet.PointIndex,
                hostStep=packet.HostStep,amount=packet.Amount,hpBefore=p.CurHP,invincible=p.Invincible,
                state=Player.CurrentState!=null?Player.CurrentState.State.ToString():"null",t=Time.realtimeSinceStartup});
        p.Hit(null,packet.Amount);
    }

    internal static object? ProxyHostReport()=>!ProxyEnabled?null:new {
        epoch=proxyEpoch,epochResets=proxyEpochResets,forceNonBlockable=ProxyForceNonBlockable,
        posesReceived=proxyPoseCount,contacts=proxyContacts,hitsSent=proxyHitsSent,
        staleRejects=proxyStaleRejects,stateRejects=proxyStateRejects,invincibleRejects=proxyInvincibleRejects,
        predictedInvincibleRejects=proxyPredictedInvincibleRejects,bulletRejects=proxyBulletRejects,
        predictedInvincibleStart=proxyPredictedInvincibleStart,predictedInvincibleUntil=proxyPredictedInvincibleUntil,
        orderPlacement=proxyOrderPlacement,
        contactRecords=proxyHostContacts.ToArray(),hits=proxyHostHits.ToArray()
    };

    internal static object? ProxyGuestReport()=>!ProxyEnabled?null:new {
        epoch=proxyEpoch,epochResets=proxyEpochResets,
        posesWritten=proxyPosesWritten,hitsReceived=proxyGuestHits.Count,
        reportDelaySteps=ProxyInvincibleReportDelay,delayedInvincibleSamples=proxyDelayedInvincibleSamples,
        hitRecords=proxyGuestHits.ToArray(),hpTimeline=proxyGuestHpTimeline.ToArray()
    };

    private static CoopActor? LocalActor()
    {
        foreach(var a in ActorContexts.Actors) if(a.Player==Player.Instance) return a;
        return ActorContexts.Primary;
    }

    private static CircleCollider2D? PlayerCore(CoopActor actor)
    {
        if(actor?.Root==null) return null;
        foreach(var c in actor.Root.GetComponentsInChildren<CircleCollider2D>(true))
            if(c.CompareTag("PlayerCore")) return c;
        return null;
    }

    private static void UpdateHostContact(int step)
    {
        if(hostContactPlaced || !CoopSession.Host) return;
        foreach(var category in new[]{activeHostShots.Values.ToList()})
        {
            foreach(var shot in category)
            {
                if(shot.Bullet==null || !shot.Bullet.gameObject.activeInHierarchy) continue;
                int age=step-shot.BornStep;
                if(age<3 || age>5) continue;
                var pos=(Vector2)shot.Bullet.transform.position;
                if(pos.x<-9f || pos.x>9f || pos.y<0f || pos.y>12f) continue;
                var actor=LocalActor();
                var core=PlayerCore(actor!);
                if(actor==null || core==null) return;
                var dir=(Vector2)shot.Bullet.transform.up;
                var heartCenter=SuikaPatternTest.Center(core);
                float heartRadius=SuikaPatternTest.Radius(core);
                var target=pos+dir*(shot.Wave.Speed*Time.fixedDeltaTime);
                var player=actor.Player;
                string state=Player.CurrentState.State.ToString();
                bool invincible=player.Invincible;
                float hp=player.CurHP;
                var delta=target-heartCenter;
                var dest=(Vector2)player.transform.position+delta;
                HeroPlaytestTest.At(actor,new Vector3(dest.x,dest.y,player.transform.position.z));
                contactTarget=shot;hostContactPlaced=true;
                hostContactPlacement=new {step,batch=shot.Wave.BatchId,point=shot.PointIndex,age,
                    bulletPos=new[]{pos.x,pos.y},dir=new[]{dir.x,dir.y},speed=shot.Wave.Speed,
                    bulletRadius=BulletWorldRadius,heartCenterBefore=new[]{heartCenter.x,heartCenter.y},heartRadius,
                    target=new[]{target.x,target.y},playerBefore=new[]{player.transform.position.x,player.transform.position.y},
                    hp,invincible,state};
                return;
            }
        }
    }

    private static void MoveGuestP2()
    {
        var actor=LocalActor();
        if(actor==null || actor.Player==null) return;
        var p=actor.Player;
        var pos=(Vector2)p.transform.position;
        if(pos.x>6f) proxyMoveDir=-1f;
        else if(pos.x<-6f) proxyMoveDir=1f;
        float vx=proxyMoveDir*6f;
        var next=new Vector2(pos.x+vx*Time.fixedDeltaTime,0.17f);
        HeroPlaytestTest.At(actor,new Vector3(next.x,next.y,0f));
        if(Player.Rigidbody2D!=null) Player.Rigidbody2D.linearVelocity=new Vector2(vx,0f);
    }

    private static void UpdateGuestContact(int step)
    {
        if(!guestContactPlaced)
        {
            if(activeGuestShots.Count==0) return;
            var actor=LocalActor();
            var core=PlayerCore(actor!);
            if(actor==null || core==null) return;
            foreach(var pair in activeGuestShots)
            {
                var shot=pair.Value;
                int age=step-shot.BornGuestStep;
                if(age<3 || age>5) continue;
                if(shot.Position.x<-9f || shot.Position.x>9f || shot.Position.y<0f || shot.Position.y>12f) continue;
                var heartCenter=SuikaPatternTest.Center(core);
                float heartRadius=SuikaPatternTest.Radius(core);
                var target=shot.Position+shot.Direction*(shot.Speed*Time.fixedDeltaTime*ContactLead);
                if(ContactHold)
                {
                    Vector2 posSum=Vector2.zero,dirSum=Vector2.zero;float speedSum=0f;int count=0;
                    foreach(var other in activeGuestShots.Values)
                    {
                        if(other.BatchId!=shot.BatchId || other.PointIndex<shot.PointIndex || other.PointIndex>shot.PointIndex+3) continue;
                        posSum+=other.Position;dirSum+=other.Direction;speedSum+=other.Speed;count++;
                    }
                    if(count>0)
                    {
                        var avgPos=posSum/count;var avgDir=dirSum.sqrMagnitude>0.0001f?dirSum.normalized:shot.Direction;
                        target=avgPos+avgDir*((speedSum/count)*Time.fixedDeltaTime*ContactLead);
                    }
                }
                var delta=target-heartCenter;
                var dest=(Vector2)actor.Player.transform.position+delta;
                var foot=new Vector3(dest.x,dest.y,actor.Player.transform.position.z);
                guestContactFootPosition=foot;
                HeroPlaytestTest.At(actor,foot);
                guestContactTarget=pair.Key;guestContactPlaced=true;
                var rec=new GuestContactRecord {BatchId=pair.Key.BatchId,PointIndex=pair.Key.PointIndex,BornGuestStep=shot.BornGuestStep,
                    Hp=actor.Player.CurHP,Invincible=actor.Player.Invincible,State=Player.CurrentState.State.ToString()};
                guestContacts.Add(rec);
                guestContactPlacement=new {step,batch=pair.Key.BatchId,point=pair.Key.PointIndex,age,
                    bulletPos=new[]{shot.Position.x,shot.Position.y},dir=new[]{shot.Direction.x,shot.Direction.y},
                    bulletRadius=BulletWorldRadius,heartCenterBefore=new[]{heartCenter.x,heartCenter.y},heartRadius,
                    target=new[]{target.x,target.y}};
                return;
            }
            return;
        }
        if(guestContactTarget is not { } key || guestContacts.Count==0) return;
        var a=LocalActor();var c=PlayerCore(a!);
        if(a==null || c==null) return;
        if(ContactHold && proxyGuestHits.Count==0) HeroPlaytestTest.At(a,guestContactFootPosition);
        if(!activeGuestShots.TryGetValue(key,out var current)) return;
        var center=SuikaPatternTest.Center(c);
        float radius=SuikaPatternTest.Radius(c);
        float distance=Vector2.Distance(current.Position,center);
        var record=guestContacts[guestContacts.Count-1];
        if(distance<record.MinDistance) record.MinDistance=distance;
        if(distance<=radius+BulletWorldRadius)
        {
            record.OverlapSteps++;
            if(record.FirstOverlapStep<0)
            {
                record.FirstOverlapStep=step;record.FirstDistance=distance;
                record.Hp=a.Player.CurHP;record.Invincible=a.Player.Invincible;
                record.State=Player.CurrentState.State.ToString();
                record.Accepted=!record.Invincible && record.State=="Normal" ? "geometry-and-state-candidate" : "blocked-by-state-or-invincible";
            }
        }
    }

    internal static void HostStep(NetworkSession room,int step)
    {
        currentStep=step;
        if(!active || !room.Host) return;
        if(guestTarget!=null && guestTarget.activeSelf &&
            (!room.Connected || Time.realtimeSinceStartup-lastTargetPoseTime>0.5f))
            guestTarget.SetActive(false);
        if(TargetLife && LiveGuestTarget!=null)
        {
            trackingTrial??=new TrackingTrial();
            trackingTrial.Sample(step,LiveGuestTarget);
        }
        foreach(var shot in activeHostShots.Values)
        {
            if(shot.Moved || !shot.Bullet || step<=shot.BornStep) continue;
            if(Vector2.Distance(shot.Bullet.transform.position,shot.BornPos)>0.0001f)
            {
                shot.Moved=true;
                int delta=step-shot.BornStep;
                if(shot.Wave.FirstMoveDelta<0) shot.Wave.FirstMoveDelta=delta;
                if(shot.Wave.FirstPointInFixed) firstMoveDeltasFixed.Add(delta);
                else firstMoveDeltasNonFixed.Add(delta);
            }
        }
        if(ContactHost)
        {
            UpdateHostContact(step);
            var p=Player.Instance;
            if(p!=null && (p.CurHP!=lastContactHp || p.Invincible!=lastContactInvincible))
            {
                lastContactHp=p.CurHP;lastContactInvincible=p.Invincible;
                if(hostHpTimeline.Count<128)
                    hostHpTimeline.Add(new {step,hp=p.CurHP,invincible=p.Invincible,invincibleTime=p.InvincibleTime,
                        state=Player.CurrentState.State.ToString(),t=Time.realtimeSinceStartup});
            }
        }
        if(ContactOrderP2P1) UpdateHostProxyOrder(step);
        if(ProxyEnabled && !LaserTrial) { EnsureProxyEpoch(room.Epoch); ProxyCheckHost(room,step); }
        FlushPendingStarts(room);
        FlushPendingEnds(room);
        if(LaserTrial && SweepTrial && step<=210) SweepLasers(room,step);
        ClownpieceDerivedTest.HostStep(room,step);
    }

    internal static void GuestStep(NetworkSession room,int step)
    {
        currentStep=step;
        if(!active || room.Host) return;
        if(ProxyEnabled) EnsureProxyEpoch(room.Epoch);
        if(LaserTrial && SweepTrial)
        {
            if(step>230) MoveGuestP2();
        }
        else if(LaserTrial) MoveLaserProbe(step);
        if((ProxyMoveP2 || TargetLife) && !ContactGuest) MoveGuestP2();
        foreach(var shot in activeGuestShots.Values)
        {
            // inFixed=false waves (W02/W11) spawn during Update; skip moving on the spawn step so they
            // do not get one extra displacement step ahead of the host's first FixedUpdate.
            if(shot.BornGuestStep==step && !shot.InFixed) continue;
            if(shot.BornGuestStep>step) continue;
            shot.Position+=shot.Direction*(shot.Speed*shot.FixedDt);
            shot.View.Root.transform.position=shot.Position;
            shot.Age++;
            if(!shot.Moved)
            {
                shot.Moved=true;
                if(guestBatches.TryGetValue(shot.BatchId,out var summary) && summary.FirstMoveStep<0)
                    summary.FirstMoveStep=step;
            }
        }
        if(ContactGuest) UpdateGuestContact(step);
        if(ProxyEnabled)
        {
            var p=Player.Instance;
            if(p!=null && (p.CurHP!=lastGuestProxyHp || p.Invincible!=lastGuestProxyInvincible))
            {
                lastGuestProxyHp=p.CurHP;lastGuestProxyInvincible=p.Invincible;
                if(proxyGuestHpTimeline.Count<128)
                    proxyGuestHpTimeline.Add(new {step,hp=p.CurHP,invincible=p.Invincible,
                        invincibleTime=p.InvincibleTime,state=Player.CurrentState!=null?Player.CurrentState.State.ToString():"null",
                        t=Time.realtimeSinceStartup});
            }
        }
        ClownpieceDerivedTest.GuestStep(room,step);
    }

    internal static int ActiveGuestCount=>activeGuestShots.Count;

    private static bool IsDistinctSecondWave(HostWave first,HostWave candidate)=>
        candidate.Number!=first.Number &&
        (candidate.EmitterSkillHint!=first.EmitterSkillHint ||
         candidate.EmitterId!=first.EmitterId ||
         candidate.MirrorFlag!=first.MirrorFlag ||
         Mathf.Abs(Mathf.DeltaAngle(candidate.FirstAngle,first.FirstAngle))>30f);

    internal static bool ShouldFinish(int step,out string reason)
    {
        if(CoopSession.Finished) {reason="coop_finished_early";return true;}
        if(launchStep<0) {reason="not_launched";return false;}
        if(step-launchStep>=SafetyMaxSteps || Time.realtimeSinceStartup-launchRealtime>=SafetyMaxSeconds)
        {
            reason="safety_timeout";
            return true;
        }
        if(Normal0)
        {
            if(hostSweepCount>=2 && hostCreated>0)
            {
                if(activeHostShots.Count==0 && step-lastHostBulletSpawnStep>=10)
                {
                    reason="two_sweeps_recycled";
                    return true;
                }
                if(step-lastHostBulletSpawnStep>=TailStepsAfterSecondWave)
                {
                    reason="two_sweeps_tail_complete";
                    return true;
                }
            }
            reason="";
            return false;
        }
        var targetWaves=hostWaves.Where(w=>w.BornCount>0 || w.NativeId==TargetBulletId).ToList();
        if(targetWaves.Count>=2)
        {
            var first=targetWaves[0];
            var second=targetWaves.Skip(1).FirstOrDefault(w=>IsDistinctSecondWave(first,w));
            if(second!=null)
            {
                bool firstDone=first.Calls>=Math.Max(1,first.ExpectedCount) || step-first.LastCallStep>=WaveGapStepsThreshold;
                bool secondDone=second.Calls>=Math.Max(1,second.ExpectedCount) || step-second.LastCallStep>=WaveGapStepsThreshold;
                if(firstDone && secondDone)
                {
                    bool trackedRecycled=activeHostShots.Values.All(s=>s.Wave.Number>second.Number);
                    if(trackedRecycled && first.BornCount>0 && second.BornCount>0 && step-second.LastCallStep>=10)
                    {
                        reason="target_and_mirrored_waves_recycled";
                        return true;
                    }
                    if(step-second.LastCallStep>=TailStepsAfterSecondWave)
                    {
                        reason="target_and_mirrored_waves_tail_complete";
                        return true;
                    }
                }
            }
        }
        reason="";
        return false;
    }

    internal static void FlushHostNow(NetworkSession room)
    {
        if(!active || !room.Host) return;
        FlushPendingStarts(room);
        FlushPendingEnds(room);
    }

    internal static void FlushBeforeFinish(NetworkSession room)
    {
        if(!room.Host) return;
        FlushPendingStarts(room);
        FlushPendingEnds(room);
    }

    private static void FlushPendingStarts(NetworkSession room)
    {
        if(!room.Connected || !room.InBattle || reported) return;
        foreach(var wave in hostWaves)
        {
            ulong unsent=wave.BornMask & ~wave.SentStartMask;
            if(unsent==0) continue;
            // For synchronous bursts, emit one uniform start immediately once the burst finishes calling.
            if(wave.Calls<Math.Max(1,wave.ExpectedCount) && currentStep==wave.LastCallStep) continue;
            bool canUniform=!wave.NonUniform && wave.SentStartMask==0 &&
                (wave.SignedDeltaCount>0 || PopCount(unsent)==1);
            float meanDelta=wave.SignedDeltaCount>0?(float)(wave.SignedDeltaSum/wave.SignedDeltaCount):0f;
            if(canUniform)
            {
                for(int i=0;i<64;i++)
                {
                    if((unsent&(1UL<<i))==0) continue;
                    if(!wave.PointAngles.TryGetValue(i,out var a) ||
                        Mathf.Abs(Mathf.DeltaAngle(a,wave.FirstAngle+i*meanDelta))>0.05f)
                    {
                        canUniform=false;
                        break;
                    }
                }
            }
            var flags=(wave.FirstPointInFixed?PatternFlags.InFixed:PatternFlags.None)|(canUniform?PatternFlags.Uniform:PatternFlags.None);
            var entries=canUniform
                ?Array.Empty<PatternPointEntry>()
                :wave.PendingEntries.Where(e=>(unsent&(1UL<<e.PointIndex))!=0).ToArray();
            if(!canUniform) hostNonUniformWaves++;
            var packet=new PatternStartPacket(
                room.Epoch,1u,wave.BatchId,++wave.StreamSeq,wave.EmitterSlot,(ushort)TargetBulletId,
                wave.FirstStep,flags,0,(byte)PopCount(unsent),unsent,
                wave.Origin.x,wave.Origin.y,wave.FirstAngle,meanDelta,
                wave.Speed,wave.WorldRadius,wave.Scale,Time.fixedDeltaTime,wave.Damage,entries);
            int beforeCount=room.PatternStartCount;
            room.SendPatternStart(packet);
            int sent=room.PatternStartCount-beforeCount;
            if(sent>1)
            {
                hostSplitBatches+=sent;
                wave.StreamSeq+=(uint)(sent-1);
            }
            hostSentStartMsgs+=sent;
            wave.SentStartMask|=unsent;
            wave.PendingEntries.RemoveAll(e=>(unsent&(1UL<<e.PointIndex))!=0);
        }
    }

    private static void FlushPendingEnds(NetworkSession room)
    {
        if(!room.Connected || !room.InBattle || reported || pendingEnds.Count==0) return;
        foreach(var pair in pendingEnds.ToArray())
        {
            var (batchId,endStep,reason,inFixed)=pair.Key;
            var mask=pair.Value;
            var wave=hostWaves.FirstOrDefault(w=>w.BatchId==batchId);
            if(wave==null) {pendingEnds.Remove(pair.Key);continue;}
            // Never emit PatternEnd before the matching PatternStart has been queued on the same channel.
            ulong readyMask=mask & wave.SentStartMask;
            if(readyMask==0) continue;
            var end=new PatternEndPacket(room.Epoch,batchId,++wave.StreamSeq,endStep,reason,inFixed,0,readyMask);
            room.SendPatternEnd(end);
            hostSentEndMsgs++;
            hostEndReasons.TryGetValue(reason,out int rc);
            hostEndReasons[reason]=rc+PopCount(readyMask);
            ulong remain=mask & ~readyMask;
            if(remain==0) pendingEnds.Remove(pair.Key);
            else pendingEnds[pair.Key]=remain;
        }
    }

    internal static void ReceiveStart(MovementPilotTest pilot,NetworkSession room,PatternStartPacket packet)
    {
        if(room.Host || !active) return;
        guestStartMsgs++;
        var status=tracker.ApplyStart(packet,out var newPointsMask);
        if(status!=ApplyStatus.Accepted || newPointsMask==0) return;
        if(!guestBatches.TryGetValue(packet.BatchId,out var summary))
        {
            summary=new GuestBatchSummary {
                BatchId=packet.BatchId,
                BornStep=packet.BornStep,
                FirstGuestStep=currentStep,
                InFixed=(packet.Flags&PatternFlags.InFixed)!=0,
                Uniform=(packet.Flags&PatternFlags.Uniform)!=0,
                OriginX=packet.OriginX,
                OriginY=packet.OriginY,
                FirstAngleDeg=packet.FirstAngleDeg,
                SignedDeltaDeg=packet.SignedDeltaDeg,
                Speed=packet.Speed,
                Scale=packet.Scale
            };
            guestBatches[packet.BatchId]=summary;
        }
        summary.PointMask|=newPointsMask;
        bool uniform=(packet.Flags&PatternFlags.Uniform)!=0;
        for(int i=0;i<64;i++)
        {
            if((newPointsMask&(1UL<<i))==0) continue;
            int pointIndex=packet.PointOffset+i;
            float angleDeg=packet.FirstAngleDeg+pointIndex*packet.SignedDeltaDeg;
            if(!uniform && packet.Points!=null)
            {
                for(int k=0;k<packet.Points.Length;k++)
                    if(packet.Points[k].PointIndex==pointIndex) {angleDeg=packet.Points[k].AngleDeg;break;}
            }
            float rad=angleDeg*Mathf.Deg2Rad;
            var dir=new Vector2(Mathf.Cos(rad),Mathf.Sin(rad));
            var pos=new Vector2(packet.OriginX,packet.OriginY)+dir*SpawnDistance;
            int priorCreated=guestPoolCreated;
            var view=guestPool!.Get();
            if(ProxyRetry)
            {
                if(view.Root.activeSelf) throw new InvalidOperationException("Borrowed active bullet replica");
                if(view.LastEpoch!=0 && view.LastEpoch!=room.Epoch) CrossEpochBorrows++;
                view.LastEpoch=room.Epoch;
            }
            if(guestPoolCreated==priorCreated) guestPoolReused++;
            view.Root.transform.SetPositionAndRotation(pos,Quaternion.Euler(0,0,angleDeg-90f));
            view.Root.transform.localScale=Vector3.one*(packet.Scale>0?packet.Scale:1f);
            view.Root.SetActive(true);
            foreach(var p in view.Particles) p.Play(false);
            var key=(packet.BatchId,pointIndex);
            activeGuestShots[key]=new GuestShot {
                BatchId=packet.BatchId,PointIndex=pointIndex,
                BornGuestStep=currentStep,HostBornStep=packet.BornStep,
                InFixed=(packet.Flags&PatternFlags.InFixed)!=0,
                Position=pos,Direction=dir,Speed=packet.Speed,FixedDt=packet.FixedDt,View=view
            };
            guestCreated++;
            summary.Created++;
            if(activeGuestShots.Count>guestMaxActive) guestMaxActive=activeGuestShots.Count;
        }
    }

    internal static void ReceiveEnd(MovementPilotTest pilot,NetworkSession room,PatternEndPacket packet)
    {
        if(room.Host || !active) return;
        guestEndMsgs++;
        var status=tracker.ApplyEnd(packet,out var newlyEndedMask);
        if(status!=ApplyStatus.Accepted || newlyEndedMask==0) return;
        guestBatches.TryGetValue(packet.BatchId,out var summary);
        var reasonKey=packet.Reason.ToString();
        for(int i=0;i<64;i++)
        {
            if((newlyEndedMask&(1UL<<i))==0) continue;
            int pointIndex=packet.PointOffset+i;
            if(activeGuestShots.Remove((packet.BatchId,pointIndex),out var shot))
            {
                guestPool!.Release(shot.View);
                guestEnded++;
                if(summary!=null)
                {
                    summary.Ended++;
                    summary.EndedMask|=1UL<<i;
                    summary.EndReasons.TryGetValue(reasonKey,out int ec);
                    summary.EndReasons[reasonKey]=ec+1;
                }
                guestEndReasons.TryGetValue(packet.Reason,out int gr);
                guestEndReasons[packet.Reason]=gr+1;
            }
        }
    }

    internal static void WriteReport(NetworkSession room,string stopReason,float startHp,float endHp,int steps)
    {
        if(room.Host && TargetLife) trackingTrial!.Report();
        if(LaserTrial) ReportLaser(room.Host,startHp,endHp);
        if(reported) return;
        reported=true;
        active=false;
        var hashes=NetworkSession.Fingerprints.GetAwaiter().GetResult();
        var catalogPath=Path.Combine(Application.streamingAssetsPath,"aa","catalog.json");
        var catalogSha=File.Exists(catalogPath)?NetworkSession.Fingerprint(catalogPath):"missing";
        var derived=ClownpieceDerivedTest.Enabled;
        var report=new {
            mode=derived?"clownpiece-pattern-5b3":Normal0?"clownpiece-pattern-5b2":"clownpiece-pattern-5b1",
            caseName=Normal0?"normal0":"challenge3",
            version=Plugin.Version,
            protocol=Protocol.Version,
            host=room.Host,
            epoch=room.Epoch,
            bossHpMultiplier=room.BossHp,
            gameSha256=hashes.Game,
            modSha256=hashes.Mod,
            catalogSha256=catalogSha,
            fixedDeltaTime=Time.fixedDeltaTime,
            stopReason,
            launchStep,
            stopStep=steps,
            elapsedSeconds=launchRealtime>0?Time.realtimeSinceStartup-launchRealtime:0f,
            playerHpStart=startHp,
            playerHpEnd=endHp,
            suppressedBullet50Count=room.World.SuppressedBullet50Count,
            oldBullet50SpawnCount=room.World.OldBullet50SpawnCount,
            oldBullet50RegisteredFireballs=room.World.RegisteredFireballs,
            worldTraffic=room.Host?room.World.TrafficBreakdownReport():null,
            udpSentDeltaBytes=room.TotalSentBytes-(room.Host?udpSentBefore:guestUdpSentBefore),
            udpRecvDeltaBytes=room.TotalReceivedBytes-(room.Host?udpRecvBefore:guestUdpRecvBefore),
            patternStartCount=room.PatternStartCount,
            patternStartBytes=room.PatternStartBytes,
            patternEndCount=room.PatternEndCount,
            patternEndBytes=room.PatternEndBytes,
            derivedEnabled=derived,
            derivedSentCount=room.DerivedSentCount,
            derivedSentBytes=room.DerivedSentBytes,
            derivedRecvCount=room.DerivedRecvCount,
            derivedRecvBytes=room.DerivedRecvBytes,
            derivedHost=room.Host?ClownpieceDerivedTest.HostReport():null,
            derivedGuest=!room.Host?ClownpieceDerivedTest.GuestReport():null,
            contactMode=ContactMode??"",contactHold=ContactHold,contactLead=ContactLead,proxyMoveP2=ProxyMoveP2,proxyNonBlockable=ProxyForceNonBlockable,
            contactHost=room.Host?new {placement=hostContactPlacement,contacts=hostContacts.ToArray(),
                hitCalls=hostHitCalls.ToArray(),hpTimeline=hostHpTimeline.ToArray()}:null,
            contactGuest=!room.Host?new {placement=guestContactPlacement,contacts=guestContacts.ToArray()}:null,
            proxyEpochSelfTest=proxyEpochSelfTestOk,
            proxyHost=room.Host?ProxyHostReport():null,
            proxyGuest=!room.Host?ProxyGuestReport():null,
            proxySentCount=room.ProxySentCount,
            hostStats=room.Host?new {
                created=hostCreated,ended=hostEnded,activeAtStop=activeHostShots.Count,
                accountingExact=hostCreated==hostEnded+activeHostShots.Count,
                maxActive=hostMaxActive,
                sentStartMsgs=hostSentStartMsgs,sentEndMsgs=hostSentEndMsgs,
                nonUniformWaves=hostNonUniformWaves,splitBatches=hostSplitBatches,
                maxBirthOffsetError=hostMaxBirthOffsetError,maxDirectionError=hostMaxDirectionError,
                firstMoveDeltasNonFixed=firstMoveDeltasNonFixed.OrderBy(x=>x).ToArray(),
                firstMoveDeltasFixed=firstMoveDeltasFixed.OrderBy(x=>x).ToArray(),
                endReasons=hostEndReasons.ToDictionary(p=>p.Key.ToString(),p=>p.Value),
                waves=hostWaves.Where(w=>Normal0
                    ?(w.SweepId==0 && w.EmitterBullets.Contains("A50"))
                    :(w.BornCount>0 || w.NativeId==TargetBulletId)).Select(w=>new {
                    w.Number,w.BatchId,w.EmitterId,w.EmitterName,w.EmitterSkillHint,w.MirrorFlag,w.EmitterBullets,
                    w.FirstStep,w.LastCallStep,w.FirstPointInFixed,w.FirstMoveDelta,
                    w.ExpectedCount,w.Calls,w.BornCount,w.RecycledCount,
                    pointMaskHex=$"0x{w.BornMask:X}",
                    origin=new[]{w.Origin.x,w.Origin.y},
                    w.FirstAngle,w.LastAngle,
                    signedDeltaMean=w.SignedDeltaCount>0?(double?)(w.SignedDeltaSum/w.SignedDeltaCount):null,
                    w.Speed,w.WorldRadius,w.Scale,w.NonUniform,
                    w.MaxBirthOffsetError,w.MaxDirectionError,
                    targetStackFirst=w.TargetStackFirst,
                    targetStackLast=w.TargetStackLast,
                    targetStackCalls=w.TargetStackCalls,
                    targetStackChangeCount=w.TargetStackChangeCount,
                    rangeCenter=w.RangeCenter,
                    trackingAngleFirst=w.HasTrackingAngle?(float?)w.TrackingAngleFirst:null,
                    trackingMinusCenter=w.HasTrackingAngle?Mathf.DeltaAngle(w.RangeCenter,w.TrackingAngleFirst):(float?)null,
                    recycleCauses=w.RecycleCauses
                }).ToArray(),
                sweeps=Normal0?hostWaves.Where(w=>w.SweepId>0).GroupBy(w=>w.SweepId)
                    .OrderBy(g=>hostWaves.First(w=>w.BatchId==g.Key).Number)
                    .Select(g=>
                    {
                        var call=hostWaves.FirstOrDefault(c=>c.BatchId==g.Key);
                        var bullets=g.OrderBy(b=>b.FirstStep).ThenBy(b=>b.Number).ToList();
                        return new {
                            sweepId=g.Key,
                            callStep=call?.FirstStep??0,
                            emitterId=call?.EmitterId??0,
                            emitterName=call?.EmitterName??"",
                            skillHint=call?.EmitterSkillHint??"",
                            aimAngle=call?.FirstAngle??0f,
                            rangeCenter=call?.RangeCenter??0f,
                            trackingAngleFirst=call!=null&&call.HasTrackingAngle?(float?)call.TrackingAngleFirst:null,
                            trackingMinusCenter=call!=null&&call.HasTrackingAngle?Mathf.DeltaAngle(call.RangeCenter,call.TrackingAngleFirst):(float?)null,
                            targetStackFirst=call?.TargetStackFirst,
                            targetStackLast=call?.TargetStackLast,
                            targetStackCalls=call?.TargetStackCalls??0,
                            targetStackChangeCount=call?.TargetStackChangeCount??0,
                            bulletCount=bullets.Sum(b=>b.BornCount),
                            recycled=bullets.Sum(b=>b.RecycledCount),
                            firstSpawnStep=bullets.Count>0?bullets.Min(b=>b.FirstStep):0,
                            lastSpawnStep=bullets.Count>0?bullets.Max(b=>b.FirstStep):0,
                            spawnSteps=bullets.Select(b=>b.FirstStep).ToArray(),
                            angles=bullets.Select(b=>b.FirstAngle).ToArray(),
                            recycleReasons=bullets.SelectMany(b=>b.RecycleCauses).GroupBy(p=>p.Key).ToDictionary(x=>x.Key,x=>x.Sum(y=>y.Value)),
                            maxBirthOffsetError=bullets.Count>0?bullets.Max(b=>b.MaxBirthOffsetError):0f,
                            maxDirectionError=bullets.Count>0?bullets.Max(b=>b.MaxDirectionError):0f
                        };
                    }).ToArray():null
            }:null,
            guestStats=!room.Host?new {
                prewarmOk=guestPrewarmOk,prewarmMs=guestPrewarmMs,
                poolPrewarmed=guestPrewarmedCount,poolCreated=guestPoolCreated,poolReused=guestPoolReused,
                created=guestCreated,ended=guestEnded,aliveAtStop=activeGuestShots.Count,
                accountingExact=guestCreated==guestEnded+activeGuestShots.Count,
                maxActive=guestMaxActive,
                receivedStartMsgs=guestStartMsgs,receivedEndMsgs=guestEndMsgs,
                activeBatches=tracker.ActiveBatchCount,tombstones=tracker.TombstoneCount,
                duplicate=tracker.DuplicateCount,stale=tracker.StaleCount,
                lateSuppressedBits=tracker.LateSuppressedBits,
                endReasons=guestEndReasons.ToDictionary(p=>p.Key.ToString(),p=>p.Value),
                batches=guestBatches.Values.OrderBy(b=>b.BatchId).Select(b=>new {
                    b.BatchId,b.BornStep,b.FirstGuestStep,b.FirstMoveStep,
                    b.InFixed,b.Uniform,b.Created,b.Ended,
                    pointMaskHex=$"0x{b.PointMask:X}",endedMaskHex=$"0x{b.EndedMask:X}",
                    origin=new[]{b.OriginX,b.OriginY},b.FirstAngleDeg,b.SignedDeltaDeg,
                    b.Speed,b.Scale,b.EndReasons
                }).ToArray()
            }:null
        };
        var file=derived
            ?(room.Host?"clownpiece-phase5b3-host.json":"clownpiece-phase5b3-guest.json")
            :Normal0
                ?(room.Host?"clownpiece-phase5b2-host.json":"clownpiece-phase5b2-guest.json")
                :(room.Host?"clownpiece-phase5b1-host.json":"clownpiece-phase5b1-guest.json");
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,file),JsonConvert.SerializeObject(report,Formatting.Indented));
        Plugin.Log.LogInfo($"CLOWNPIECE {(derived?"5B-3":Normal0?"5B-2":"5B-1")} host={room.Host} stop={stopReason} created={(room.Host?hostCreated:guestCreated)} ended={(room.Host?hostEnded:guestEnded)} alive={(room.Host?activeHostShots.Count:activeGuestShots.Count)} suppressed={room.World.SuppressedBullet50Count} old50={room.World.OldBullet50SpawnCount} derivedSent={room.DerivedSentCount} derivedRecv={room.DerivedRecvCount}");
    }

    private static int PopCount(ulong mask)
    {
        int count=0;
        while(mask!=0) {mask&=mask-1;count++;}
        return count;
    }

    private static object? ReadMember(object? obj,string name)
    {
        if(obj==null) return null;
        for(var type=obj.GetType();type!=null;type=type.BaseType)
        {
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
            var field=type.GetField(name,flags);
            if(field!=null) return field.GetValue(obj);
            var prop=type.GetProperty(name,flags);
            if(prop!=null && prop.CanRead && prop.GetIndexParameters().Length==0) return prop.GetValue(obj);
        }
        return null;
    }

    // Read-only snapshot of TargetBuffer.TargetTransStack top at PointShoot time. WaveShootInteral
    // reads the stack directly (Peek) when tracking is enabled, bypassing CoopTargetPatch.GetTarget.
    private static object? DescribeTargetStack(CommonRangeEmitter emitter,out float trackingAngleDeg,out Vector2 topPos,out bool hasTop)
    {
        trackingAngleDeg=0f;topPos=default;hasTop=false;
        if(ReadMember(emitter,"_targetId") is not EnumTargetId id) return null;
        if(!TargetBuffer.TargetTransStack.TryGetValue(id,out var stack) || stack==null)
            return new {targetId=id.ToString(),present=false};
        if(stack.Count==0) return new {targetId=id.ToString(),present=true,depth=0};
        var top=stack.Peek();
        if(top==null) return new {targetId=id.ToString(),present=true,depth=stack.Count,topNull=true};
        var offset=ReadMember(emitter,"_shootOffset") is Vector3 o?o:Vector3.zero;
        var dir=(Vector2)(top.position+offset-emitter.transform.position);
        trackingAngleDeg=Vector2.SignedAngle(Vector2.right,dir);
        topPos=top.position;hasTop=true;
        var names=new List<string>();
        foreach(var t in stack) if(names.Count<4) names.Add(t!=null?t.name:"null");
        return new {
            targetId=id.ToString(),present=true,depth=stack.Count,topName=top.name,
            topPos=new[]{top.position.x,top.position.y},
            offset=new[]{offset.x,offset.y},
            prejudgment=ReadMember(emitter,"_isPrejudgmentEnable"),
            trackingAngle=trackingAngleDeg,
            stackNames=names.ToArray()
        };
    }

    private static float MidAngle(float a,float b)
    {
        float ra=a*Mathf.Deg2Rad,rb=b*Mathf.Deg2Rad;
        float x=Mathf.Cos(ra)+Mathf.Cos(rb),y=Mathf.Sin(ra)+Mathf.Sin(rb);
        if(Mathf.Abs(x)<0.0001f && Mathf.Abs(y)<0.0001f) return Mathf.DeltaAngle(0f,(a+b)*0.5f);
        return Mathf.Atan2(y,x)*Mathf.Rad2Deg;
    }

    private static ushort EmitterSlotFor(int emitterId)
    {
        if(!emitterSlots.TryGetValue(emitterId,out var slot))
        {
            slot=nextEmitterSlot++;
            emitterSlots[emitterId]=slot;
        }
        return slot;
    }

    private static void RecordHostBullet50(Bullet bullet,HostWave? wave,int pointIndex)
    {
        if(!active || !CoopSession.Host || !bullet || (int)bullet.BulletType!=TargetBulletId) return;
        if(wave==null || pointIndex<0 || pointIndex>=64) return;
        var origin=initSource?(Vector2)initSource.position:(Vector2)wave.Origin;
        var up=(Vector2)bullet.transform.up;
        var pos=(Vector2)bullet.transform.position;
        if(Normal0)
        {
            // Normal stage 0 "地狱鞭挞" spawns 87 rotating bullets over time from one PointShoot call.
            // Represent every timed bullet as its own one-point batch so spawn step and angle stay exact.
            var source=wave;
            wave=new HostWave {
                BatchId=++nextBatchId,
                Number=hostWaves.Count+1,
                EmitterId=source.EmitterId,
                EmitterSlot=EmitterSlotFor(source.EmitterId),
                EmitterName=source.EmitterName,
                EmitterSkillHint=source.EmitterSkillHint,
                MirrorFlag=source.MirrorFlag,
                EmitterBullets=source.EmitterBullets,
                ExpectedCount=1,
                Calls=1,
                NativeId=TargetBulletId,
                FirstStep=currentStep,
                LastCallStep=currentStep,
                FirstPointInFixed=Time.inFixedTimeStep,
                SweepId=source.BatchId,
                SweepCallStep=source.FirstStep
            };
            hostWaves.Add(wave);
            pointIndex=0;
            lastHostBulletSpawnStep=currentStep;
            if(sweepSourceWaves.Add(source.BatchId)) hostSweepCount++;
        }
        if(wave.BornCount==0)
        {
            wave.Origin=origin;
            wave.Speed=bullet.Velocity;
            wave.Scale=bullet.transform.lossyScale.x;
            wave.Damage=bullet.Damage;
            var circle=bullet.GetComponentInChildren<CircleCollider2D>(true);
            if(circle!=null)
            {
                var s=circle.transform.lossyScale;
                wave.WorldRadius=circle.radius*Mathf.Max(Mathf.Abs(s.x),Mathf.Abs(s.y));
            }
        }
        if(!wave.PointAngles.TryGetValue(pointIndex,out var angleDeg))
        {
            angleDeg=Mathf.Atan2(up.y,up.x)*Mathf.Rad2Deg;
            wave.PointAngles[pointIndex]=angleDeg;
        }
        if(Normal0 && wave.BornCount==0) {wave.FirstAngle=angleDeg;wave.LastAngle=angleDeg;}
        float rad=angleDeg*Mathf.Deg2Rad;
        var expectedDir=new Vector2(Mathf.Cos(rad),Mathf.Sin(rad));
        var expectedPos=origin+expectedDir*SpawnDistance;
        float birthErr=Vector2.Distance(pos,expectedPos);
        float dirErr=Vector2.Distance(up,expectedDir);
        wave.MaxBirthOffsetError=Mathf.Max(wave.MaxBirthOffsetError,birthErr);
        wave.MaxDirectionError=Mathf.Max(wave.MaxDirectionError,dirErr);
        hostMaxBirthOffsetError=Mathf.Max(hostMaxBirthOffsetError,birthErr);
        hostMaxDirectionError=Mathf.Max(hostMaxDirectionError,dirErr);
        if(birthErr>0.01f || dirErr>0.01f || Mathf.Abs(bullet.Velocity-wave.Speed)>0.001f ||
            Mathf.Abs(bullet.Damage-wave.Damage)>0.001f || (wave.BornMask&(1UL<<pointIndex))!=0)
            wave.NonUniform=true;
        wave.PointDamages[pointIndex]=bullet.Damage;
        byte subIndex=(byte)wave.PendingEntries.Count(e=>e.PointIndex==pointIndex);
        wave.PendingEntries.Add(new PatternPointEntry((byte)pointIndex,subIndex,angleDeg,bullet.Damage));
        wave.BornMask|=1UL<<pointIndex;
        wave.BornCount++;
        hostCreated++;
        activeHostShots[bullet]=new HostShot {
            Wave=wave,Bullet=bullet,PointIndex=pointIndex,BornStep=currentStep,BornPos=pos
        };
        if(activeHostShots.Count>hostMaxActive) hostMaxActive=activeHostShots.Count;
    }

    [HarmonyPatch(typeof(CommonRangeEmitter),nameof(CommonRangeEmitter.PointShoot))]
    private static class PointShootProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Postfix(CommonRangeEmitter __instance,float __0,float __1,int ___currentBulletId,ref IEnumerator __result)
        {
            if(!active || !CoopSession.Host) return;
            int expected=__instance.commonEmitterData.subShootPointCount;
            bool perBullet=__instance.emitterBulletData.PerBullet;
            bool newWave=!latestByEmitter.TryGetValue(__instance,out var wave) ||
                wave.Calls>=Math.Max(1,expected) ||
                currentStep-wave.LastCallStep>WaveGapStepsThreshold ||
                (!perBullet && wave.NativeId!=___currentBulletId);
            if(newWave)
            {
                wave=new HostWave {
                    BatchId=++nextBatchId,
                    Number=hostWaves.Count+1,
                    EmitterId=__instance.GetInstanceID(),
                    EmitterSlot=EmitterSlotFor(__instance.GetInstanceID()),
                    EmitterName=__instance.name,
                    EmitterSkillHint=__instance.transform.parent?__instance.transform.parent.name:"",
                    MirrorFlag=ReadMember(__instance.commonEmitterData,"Mirror")?.ToString()??"",
                    EmitterBullets=string.Join(",",__instance.emitterBulletData.bulletIdList.Select(b=>b.ToString())),
                    ExpectedCount=expected,
                    PerBullet=perBullet,
                    NativeId=___currentBulletId,
                    FirstStep=currentStep,
                    LastCallStep=currentStep,
                    FirstPointInFixed=Time.inFixedTimeStep,
                    Origin=__instance.transform.position,
                    FirstAngle=__0
                };
                hostWaves.Add(wave);
                latestByEmitter[__instance]=wave;
            }
            int index=wave!.Calls++;
            wave.LastCallStep=currentStep;
            wave.LastAngle=__0;
            wave.PointAngles[index]=__0;
            wave.RangeCenter=MidAngle(wave.FirstAngle,__0);
            var stack=DescribeTargetStack(__instance,out float trackingAngle,out var topPos,out bool hasTop);
            if(stack!=null)
            {
                if(wave.TargetStackCalls==0)
                {
                    wave.TargetStackFirst=stack;
                    if(hasTop) {wave.TrackingAngleFirst=trackingAngle;wave.HasTrackingAngle=true;}
                }
                wave.TargetStackLast=stack;
                wave.TargetStackCalls++;
                if(hasTop)
                {
                    if(wave.HasLastTarget && Vector2.Distance(wave.LastTargetPos,topPos)>0.001f) wave.TargetStackChangeCount++;
                    wave.LastTargetPos=topPos;wave.HasLastTarget=true;
                }
            }
            if(wave.HasPrevAngle)
            {
                float d=Mathf.DeltaAngle(wave.PrevAngle,__0);
                wave.SignedDeltaMin=Mathf.Min(wave.SignedDeltaMin,d);
                wave.SignedDeltaMax=Mathf.Max(wave.SignedDeltaMax,d);
                wave.SignedDeltaSum+=d;
                wave.SignedDeltaCount++;
            }
            wave.PrevAngle=__0;
            wave.HasPrevAngle=true;
            __result=RunPoint(__result,wave,index);
        }

        private static IEnumerator RunPoint(IEnumerator original,HostWave wave,int index)
        {
            while(true)
            {
                issuing=wave;
                issuingPoint=index;
                bool more;
                try {more=original.MoveNext();}
                finally {issuing=null;issuingPoint=-1;}
                if(!more) yield break;
                yield return original.Current;
            }
        }
    }

    [HarmonyPatch(typeof(AssetUtil),nameof(AssetUtil.SpawnBulletSync))]
    private static class SpawnBulletProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(EnumBullet __0,ref Action<Bullet> __1)
        {
            if(!active || !CoopSession.Host || __1==null || (int)__0!=TargetBulletId) return;
            var wave=issuing;
            int pointIndex=issuingPoint;
            var callback=__1;
            __1=bullet=>
            {
                initBullet=bullet;
                initSource=null;
                try {callback(bullet);}
                finally
                {
                    if(bullet!=null) RecordHostBullet50(bullet,wave,pointIndex);
                    initBullet=null;
                    initSource=null;
                }
            };
        }
    }

    [HarmonyPatch(typeof(Bullet),nameof(Bullet.InitFinish))]
    private static class InitFinishProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Bullet __instance,Transform source)
        {
            if(active && CoopSession.Host && ReferenceEquals(initBullet,__instance)) initSource=source;
        }
        private static void Postfix(Bullet __instance,Transform source)
        {
            if(!active || !CoopSession.Host || ReferenceEquals(initBullet,__instance) || (int)__instance.BulletType!=TargetBulletId) return;
            initSource=source;
            try {RecordHostBullet50(__instance,issuing,issuingPoint);}
            finally {initSource=null;}
        }
    }

    [HarmonyPatch(typeof(Player),nameof(Player.Hit))]
    private static class HitCallProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Player __instance,Collider2D __0,int __1,bool __2,bool __3,bool __4)
        {
            if(!active || !CoopSession.Host || !ContactRecordHost) return;
            if(hostHitCalls.Count>=128) return;
            hostHitCalls.Add(new {step=currentStep,hp=__instance.CurHP,invincible=__instance.Invincible,
                invincibleTime=__instance.InvincibleTime,state=Player.CurrentState.State.ToString(),
                collision=__0!=null?__0.name:"null",damage=__1,s=__2,invincibleArg=__3,groundSpike=__4,
                t=Time.realtimeSinceStartup});
        }
    }

    [HarmonyPatch(typeof(Bullet),"OnHitPlayer")]
    private static class HitPlayerProbe
    {
        private static bool Prepare()=>Enabled;
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Bullet __instance)
        {
            if(!active || !CoopSession.Host || !activeHostShots.TryGetValue(__instance,out var shot)) return;
            shot.HitPlayer=true;
            if(!ContactRecordHost || shot.Contact!=null) return;
            var p=Player.Instance;
            var heart=Player.Heart;
            var bulletPos=__instance.transform.position;
            var rec=new ContactRecord {
                BatchId=shot.Wave.BatchId,PointIndex=shot.PointIndex,Age=currentStep-shot.BornStep,
                HitStep=currentStep,BulletX=bulletPos.x,BulletY=bulletPos.y,
                PlayerX=p.transform.position.x,PlayerY=p.transform.position.y,
                HeartX=heart.position.x,HeartY=heart.position.y,
                HeartDistance=Vector2.Distance(new Vector2(bulletPos.x,bulletPos.y),new Vector2(heart.position.x,heart.position.y)),
                Damage=__instance.Damage,HpBefore=p.CurHP,Invincible=p.Invincible,
                Blockable=__instance.CanBeBlockByPlayer,IsDestroyed=__instance.isDestoryed,
                State=Player.CurrentState.State.ToString()
            };
            shot.Contact=rec;hostContacts.Add(rec);
        }
    }

    [HarmonyPatch]
    private static class OnHitProbe
    {
        private static bool Prepare()=>Enabled;
        private static IEnumerable<MethodBase> TargetMethods()=>
            Enabled?typeof(Bullet).GetMethods().Where(m=>m.Name==nameof(Bullet.OnHit)):Array.Empty<MethodBase>();
        private static void Prefix(Bullet __instance)
        {
            if(active && CoopSession.Host && activeHostShots.TryGetValue(__instance,out var shot))
                shot.OnHit=true;
        }
    }

    [HarmonyPatch(typeof(Bullet),nameof(Bullet.OnRecycle))]
    private static class RecycleProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Bullet __instance)
        {
            if(!active || !CoopSession.Host || !activeHostShots.Remove(__instance,out var shot)) return;
            var reason=shot.HitPlayer?PatternEndReason.BlockPlayer:shot.OnHit?PatternEndReason.OnHit:PatternEndReason.RecycleOther;
            var reasonName=reason.ToString();
            if(shot.Contact!=null)
            {
                shot.Contact.RecycleStep=currentStep;
                shot.Contact.RecycleReason=reasonName;
                shot.Contact.HpAfter=Player.Instance!=null?Player.Instance.CurHP:-1f;
                shot.Contact.IsDestroyed=__instance.isDestoryed;
            }
            shot.Wave.RecycledCount++;
            shot.Wave.RecycleCauses.TryGetValue(reasonName,out int rc);
            shot.Wave.RecycleCauses[reasonName]=rc+1;
            hostEnded++;
            if(shot.PointIndex>=0 && shot.PointIndex<64)
            {
                ulong bit=1UL<<shot.PointIndex;
                shot.Wave.EndedMask|=bit;
                var key=(shot.Wave.BatchId,currentStep,reason,Time.inFixedTimeStep);
                pendingEnds.TryGetValue(key,out ulong mask);
                pendingEnds[key]=mask|bit;
            }
        }
    }
}

internal sealed partial class MovementPilotTest
{
    private bool patternLaunched,patternFinished;
    private float patternGuestDeadline,patternDrainDeadline;

    internal bool ReplacesClownpieceBullet(GameObject root)=>
        ClownpiecePattern && ClownpiecePatternTest.ReplacesBullet(root);

    internal bool ReceivePatternStart(PatternStartPacket packet)
    {
        if(!ClownpiecePattern || !prepared || packet.Epoch!=room.Epoch) return false;
        ClownpiecePatternTest.ReceiveStart(this,room,packet);
        return true;
    }

    internal bool ReceivePatternEnd(PatternEndPacket packet)
    {
        if(!ClownpiecePattern || !prepared || packet.Epoch!=room.Epoch) return false;
        ClownpiecePatternTest.ReceiveEnd(this,room,packet);
        return true;
    }

    internal bool ReceiveDerived(DerivedPacket packet)
    {
        if(!ClownpiecePattern || !prepared || packet.Epoch!=room.Epoch) return false;
        ClownpieceDerivedTest.Receive(packet);
        return true;
    }

    internal void ReceiveProxy(ClownpiecePatternTest.ProxyHitPacket packet)
    {
        if(!ClownpiecePattern || !prepared) return;
        if(packet.Epoch!=room.Epoch)
        {
            if(ClownpiecePatternTest.ProxyRetry && packet.Epoch==1 && room.Epoch==2 && packet.HitId==1)
            {
                if(actor.Player.CurHP!=health || ClownpiecePatternTest.FirstHitReceived)
                    throw new InvalidOperationException("Retry inherited proxy damage");
                rejectedPriorHit=true;
                Plugin.Log.LogInfo("PILOT proxy rejected epoch=1 hit=1 before fresh damage");
            }
            return;
        }
        ClownpiecePatternTest.ReceiveProxy(room,packet);
    }

    private IEnumerator PrepareClownpiecePattern()
    {
        ClownpiecePatternTest.Configure(ClownpieceNormal0);
        ClownpiecePatternTest.ResetSession();
        if(!room.Host)
        {
            var sw=System.Diagnostics.Stopwatch.StartNew();
            var prewarm=room.World.PrewarmBattle();
            bool ok=true;
            try
            {
                while(true)
                {
                    bool more;
                    try {more=prewarm.MoveNext();}
                    catch(Exception ex)
                    {
                        ok=false;
                        Plugin.Log.LogWarning("CLOWNPIECE 5B-1 guest PrewarmBattle failed: "+ex.Message);
                        break;
                    }
                    if(!more) break;
                    yield return prewarm.Current;
                }
            }
            finally {sw.Stop();}
            ClownpiecePatternTest.SetGuestPrewarm(ok,sw.Elapsed.TotalMilliseconds);
            GameObject? prefab=null;
            var deadline=Time.realtimeSinceStartup+5f;
            while((prefab=room.World.PilotBulletPrefab(ClownpiecePatternTest.TargetBulletId))==null &&
                Time.realtimeSinceStartup<deadline)
                yield return null;
            if(prefab==null) throw new InvalidOperationException("Missing bullet 50 prefab for 5B-1");
            var template=room.World.PilotTemplate(prefab);
            ClownpiecePatternTest.InitGuestPool(template);
            if(ClownpieceDerivedTest.Enabled)
            {
                GameObject? derivedSource=null;
                var derivedDeadline=Time.realtimeSinceStartup+8f;
                while((derivedSource=room.World.PilotBulletPrefab(ClownpieceDerivedTest.SourceBulletId))==null &&
                    Time.realtimeSinceStartup<derivedDeadline)
                    yield return null;
                if(derivedSource==null) throw new InvalidOperationException("Missing Clownpiece derived source bullet prefab "+ClownpieceDerivedTest.SourceBulletId);
                GameObject? derivedBomb=null;
                var bombDeadline=Time.realtimeSinceStartup+8f;
                while((derivedBomb=room.World.PilotEffectPrefab(7))==null &&
                    Time.realtimeSinceStartup<bombDeadline)
                    yield return null;
                ClownpieceDerivedTest.InitGuest(room,derivedSource,derivedBomb);
            }
            ClownpiecePatternTest.BeginCapture(room,StartedSteps);
            patternLaunched=true;
        }
    }

    private void SampleClownpiecePatternStep()
    {
        if(room.Host) ClownpiecePatternTest.HostStep(room,StartedSteps);
        else ClownpiecePatternTest.GuestStep(room,StartedSteps);
    }

    private void TickClownpiecePattern()
    {
        if(patternFinished) return;
        if(room.Host)
        {
            if(CoopSession.Finished)
            {
                patternFinished=true;
                ClownpiecePatternTest.FlushBeforeFinish(room);
                ClownpiecePatternTest.WriteReport(room,"coop_finished_early",health,actor.Player.CurHP,StartedSteps);
                done=true;
                Send(Control.Done);
                return;
            }
            if(!patternLaunched && steps>=15)
            {
                patternLaunched=true;
                ClownpiecePatternTest.BeginCapture(room,StartedSteps);
                if(ClownpiecePatternTest.ProxyRetry && room.Epoch==2)
                    room.SendProxyHit(priorHit);
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
                Plugin.Log.LogInfo("CLOWNPIECE 5B-1 native practice started");
                return;
            }
            if(patternLaunched)
            {
                ClownpiecePatternTest.FlushHostNow(room);
                if(ClownpiecePatternTest.ShouldFinish(StartedSteps,out var reason))
                {
                    patternFinished=true;
                    ClownpiecePatternTest.FlushBeforeFinish(room);
                    ClownpiecePatternTest.WriteReport(room,reason,health,actor.Player.CurHP,StartedSteps);
                    done=true;
                    Send(Control.Done);
                }
            }
            return;
        }
        if(patternGuestDeadline==0) patternGuestDeadline=Time.realtimeSinceStartup+65f;
        if(!patternLaunched)
        {
            patternLaunched=true;
            ClownpiecePatternTest.BeginCapture(room,StartedSteps);
        }
        if(peerDone || CoopSession.Finished || Time.realtimeSinceStartup>=patternGuestDeadline)
        {
            // Channels 5..8 deliver PatternEnd and derived events independently of channel 0 Control.Done. Allow a brief drain.
            if(peerDone && (ClownpiecePatternTest.ActiveGuestCount>0 || ClownpieceDerivedTest.ActiveGuestCount>0))
            {
                if(patternDrainDeadline==0) patternDrainDeadline=Time.realtimeSinceStartup+0.5f;
                if(Time.realtimeSinceStartup<patternDrainDeadline) return;
            }
            patternFinished=true;
            var guestReason=peerDone?"host_done":CoopSession.Finished?"coop_finished_early":"guest_timeout";
            ClownpiecePatternTest.WriteReport(room,guestReason,health,actor.Player.CurHP,StartedSteps);
            done=true;
            Send(Control.Done);
        }
    }

    private bool stoppedWithProxyHit;
    private bool rejectedPriorHit;
    private ClownpiecePatternTest.ProxyHitPacket priorHit;

    private void StopClownpiecePattern()
    {
        if(ClownpiecePatternTest.ProxyDisconnect && patternLaunched)
        {
            stoppedWithProxyHit=room.Host ? !room.Connected && ClownpiecePatternTest.SentProxyHit : ClownpiecePatternTest.CanDisconnect;
            Plugin.Log.LogInfo($"PILOT proxy stopping connected={room.Connected} epoch={room.Epoch} step={StartedSteps} state={ClownpiecePatternTest.DisconnectState}");
        }
        patternLaunched=false;
        patternFinished=false;
        patternGuestDeadline=0;
        patternDrainDeadline=0;
        ClownpiecePatternTest.DisposeGuestPool(ClownpiecePatternTest.ProxyRetry &&
            room.Epoch==1 && !Plugin.Instance.LeavingRoom);
        ClownpiecePatternTest.ResetSession();
    }
}
#endif
