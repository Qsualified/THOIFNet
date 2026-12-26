#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Phase 5A step 1: read-only baseline observer for Clownpiece challenge stage 3 (1, true, 2).
// Never alters native emission, visuals, damage, recycling, or pools.
internal static class ClownpieceBaselineTest
{
    internal const int TargetBulletId=50;
    // 5B-2 selects Clownpiece normal stage 0 (1, false, 0) "地狱鞭挞": onlyFirst=1 + TargetTransStack aim.
    internal static bool Normal0;
    private const int MaxWavesRecorded=16;
    private const int MaxEventsRecorded=32;
    private const int MaxPointSamplesPerWave=14;
    private const int MaxBornSamplesPerWave=14;
    private const int SafetyMaxSteps=2500; // ~50s at 50Hz
    private const float SafetyMaxSeconds=45f;
    private const int TailStepsAfterSecondWave=250; // ~5s after last call of mirrored/second wave
    private const int WaveGapStepsThreshold=20;

    internal static readonly bool Enabled=Plugin.Isolated && Plugin.LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_BASELINE")=="1" &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THOIFNET_SUIKA_WAVE")) &&
        Environment.GetEnvironmentVariable("THOIFNET_SUIKA_PATTERN")!="1";

    private sealed class WaveRecord
    {
        internal int Number,EmitterId,ExpectedCount,Calls,BornCount,RecycledCount,HitPlayerCount,OnHitCount;
        internal string EmitterName="",NewWaveReason="",EmitterSkillHint="",MirrorFlag="";
        internal bool PerBullet;
        internal bool? FirstPointInFixed;
        internal readonly HashSet<bool> PointInFixed=new();
        internal readonly HashSet<bool> BornInFixed=new();
        internal int NativeId,FirstStep,LastCallStep;
        internal ulong PointMask;
        internal int DuplicatePointHits;
        internal float FirstAngle,LastAngle,PrevAngle;
        internal bool HasPrevAngle;
        internal float SignedDeltaMin=float.PositiveInfinity,SignedDeltaMax=float.NegativeInfinity;
        internal double SignedDeltaSum;
        internal int SignedDeltaCount;
        internal int PoolReused,PoolFresh;
        internal object? EmitterConfig;
        internal readonly Dictionary<int,int> PointCounts=new();
        internal readonly List<int> OutOfRangePoints=new();
        internal readonly List<object> WarningCalls=new();
        internal readonly List<object> SampleCalls=new();
        internal int PointSampleCount,BornSampleCount;
        internal readonly HashSet<int> BornSteps=new();
        internal readonly HashSet<string> BulletFlags=new();
        internal readonly HashSet<string> ColliderShapes=new();
        internal readonly Dictionary<string,int> RecycleCauses=new();
        internal int AgeMin=int.MaxValue,AgeMax=-1;
        internal readonly HashSet<int> AgeDistinct=new();
        internal readonly Dictionary<int,int> BornPerPoint=new();
        internal object? TargetStackFirst,TargetStackLast;
        internal int TargetStackCalls,TargetStackChangeCount;
        internal float TrackingAngleFirst,RangeCenter;
        internal bool HasTrackingAngle,HasLastTarget;
        internal Vector2 LastTargetPos;
    }

    private sealed class ShotRecord
    {
        internal WaveRecord? Wave;
        internal MotherRecord? Mother;
        internal int PointIndex,BulletId,RequestedStep,BornStep;
        internal uint Life,Lease;
        internal bool HitPlayer,OnHit,PoolReused,PoolKnown;
        internal string Via="";
    }

    private sealed class MotherRecord
    {
        internal int Index,BulletId,Step,EndStep=-1;
        internal Vector2 Pos,Dir;
        internal float Vel,EulerZ;
        internal string Source="",Parent="",EndCause="",SubInfo="";
        internal bool HitPlayer,OnHit,Destroyed;
    }

    private sealed class CloneRecord
    {
        internal int Step,EndStep=-1,InstanceId,OwnerBulletId;
        internal string Name="",Parent="",OwnerBullet="",Assets="",Flags="",Components="",Emitters="",EmitterPrefabs="",Colliders="",PatrolInfo="",CreatedVia="";
        internal Vector3 Pos,Euler,LastPos,LastEuler;
        internal float Travel,RotationTravel,MaxStepDelta;
        internal int RendererCount,ChildCount;
        internal bool Destroyed;
        internal GameObject? Root;
        internal readonly List<object> Samples=new();
    }

    private sealed class LaserRecord
    {
        internal int Step,EndStep=-1,InstanceId;
        internal string Name="",ParentChain="",EndCause="",BodyName="",BodyInfo="";
        internal Vector3 Pos,Euler;
        internal float RequestedAngle,StartAngle,EndAngle;
        internal object? Config;
        internal int WarningFirstStep=-1,WarningLastStep=-1,WarningEndStep=-1;
        internal int BodyFirstStep=-1,BodyLastStep=-1,BodyRetireStep=-1;
        internal GameObject? Body;
        internal UnityEngine.Object? Emitter;
        internal readonly List<object> BodySamples=new();
    }

    private sealed class SubCallState
    {
        internal int BulletId,BulletInstanceId;
        internal string BulletName="";
        internal Vector3 BulletPos;
        internal float EulerZ;
        internal bool Blocked,IsWorld,IsGen;
        internal string Asset="",Asset1="";
        internal object? Data;
        internal Vector2 HitPoint;
        internal Vector3 ExpectedPos;
        internal readonly HashSet<int> PatrolsBefore=new();
    }

    private sealed class OtherBulletSummary
    {
        internal int BulletId,Count,FirstStep,LastStep,HitPlayerCount,OnHitCount,RecycleCount;
        internal string FirstSource="",FirstParent="";
        internal readonly HashSet<string> Flags=new();
        internal bool HasSubData;
    }

    private static readonly List<WaveRecord> waves=new();
    private static readonly Dictionary<CommonRangeEmitter,WaveRecord> latestByEmitter=new();
    private static readonly Dictionary<Bullet,ShotRecord> activeBullet50=new();
    private static readonly Dictionary<Bullet,ShotRecord> activeOther=new();
    private static readonly HashSet<int> bullet50Instances=new();
    private static readonly Dictionary<int,OtherBulletSummary> otherBullets=new();
    private static readonly List<object> subObjectEvents=new();
    private static readonly List<object> laserEvents=new();
    private static readonly List<MotherRecord> motherRecords=new();
    private static readonly Dictionary<Bullet,MotherRecord> motherByBullet=new();
    private static readonly List<CloneRecord> cloneRecords=new();
    private static readonly List<CloneRecord> activeClones=new();
    private static readonly List<LaserRecord> laserRecords=new();
    private static readonly List<object> subDetails=new();
    private static SubCallState? subCall;
    private const int MaxDerivedRecords=256;
    private const int MaxLaserConfigs=64;
    private static readonly List<object> playerHpEvents=new();
    private static readonly HashSet<string> bossNames=new();
    private static readonly HashSet<string> patrolNames=new();
    private static int currentStep,launchStep=-1,maxBossCount,maxPatrolCount,bullet50SpawnedTotal,bullet50PoolReused,bullet50PoolFresh,bullet50MaxActive;
    private static int bullet50HitPlayerTotal,otherBulletHitPlayerTotal;
    private static float launchRealtime,lastPlayerHp=-1,bossHpStart=-1;
    private static int bossStagesCount;
    private static string bossObjectName="";
    private static WaveRecord? issuing;
    private static int issuingPoint=-1;
    private static Bullet? initBullet;
    private static Transform? initSource;
    private static bool reported,active,guestPrewarmOk;
    private static double guestPrewarmMs=-1;
    private static object? bullet50PrefabInfo;
    private static object? sceneInfo;

    internal static void Configure(bool normal0)=>Normal0=normal0;

    internal static void ResetSession()
    {
        waves.Clear();latestByEmitter.Clear();activeBullet50.Clear();activeOther.Clear();
        bullet50Instances.Clear();otherBullets.Clear();subObjectEvents.Clear();laserEvents.Clear();
        motherRecords.Clear();motherByBullet.Clear();cloneRecords.Clear();activeClones.Clear();laserRecords.Clear();subDetails.Clear();subCall=null;
        playerHpEvents.Clear();bossNames.Clear();patrolNames.Clear();
        currentStep=0;launchStep=-1;maxBossCount=maxPatrolCount=0;
        bullet50SpawnedTotal=bullet50PoolReused=bullet50PoolFresh=bullet50MaxActive=0;
        bullet50HitPlayerTotal=otherBulletHitPlayerTotal=0;
        launchRealtime=0;lastPlayerHp=-1;bossHpStart=-1;bossStagesCount=0;bossObjectName="";
        issuing=null;issuingPoint=-1;initBullet=null;initSource=null;
        reported=false;active=false;guestPrewarmOk=false;guestPrewarmMs=-1;
        bullet50PrefabInfo=null;sceneInfo=null;
    }

    internal static void BeginCapture(int step)
    {
        active=true;
        currentStep=step;
        launchStep=step;
        launchRealtime=Time.realtimeSinceStartup;
    }

    internal static void SetStep(int step)
    {
        currentStep=step;
        if(!active) return;
        var player=Player.Instance;
        if(player!=null)
        {
            if(lastPlayerHp<0) lastPlayerHp=player.CurHP;
            else if(player.CurHP!=lastPlayerHp)
            {
                if(playerHpEvents.Count<16) playerHpEvents.Add(new {step,before=lastPlayerHp,after=player.CurHP});
                lastPlayerHp=player.CurHP;
            }
        }
        var boss=Boss.Instance;
        if(boss!=null && bossHpStart<0)
        {
            bossHpStart=boss.MaxHP;
            bossStagesCount=boss.Stages?.Count??0;
            bossObjectName=boss.name;
        }
        if(step%10==0)
        {
            var bosses=Object.FindObjectsByType<Boss>(FindObjectsSortMode.None);
            if(bosses.Length>maxBossCount) maxBossCount=bosses.Length;
            foreach(var b in bosses) if(bossNames.Count<16) bossNames.Add(b.name.Replace("(Clone)","").Trim());
            var patrols=Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None);
            if(patrols.Length>maxPatrolCount) maxPatrolCount=patrols.Length;
            foreach(var p in patrols) if(patrolNames.Count<24) patrolNames.Add(p.name.Replace("(Clone)","").Trim());
        }
        SampleDerived();
    }

    internal static void SetSceneInfo(object info)=>sceneInfo=info;
    internal static void SetGuestPrewarm(bool ok,double ms) {guestPrewarmOk=ok;guestPrewarmMs=ms;}
    internal static void SetBullet50Prefab(GameObject? prefab)
    {
        if(prefab==null) {bullet50PrefabInfo=new {found=false};return;}
        var bullet=prefab.GetComponent<Bullet>();
        var circle=prefab.GetComponentInChildren<CircleCollider2D>(true);
        bullet50PrefabInfo=new {
            found=true,
            name=prefab.name,
            bulletPresent=bullet!=null,
            isFromEnemy=bullet?.isFromEnemy,
            canBeBlockByPlayer=bullet?.CanBeBlockByPlayer,
            canHitTarget=bullet?.CanHitTarget,
            canInteraction=bullet?.CanInteraction,
            interactionCondition=bullet?.InteractionCondition??"",
            damage=bullet?.Damage,
            velocity=bullet?.Velocity,
            hasSubData=HasAnySubData(bullet),
            collider=DescribeCollider(circle)
        };
    }

    private static bool IsDistinctSecondWave(WaveRecord first,WaveRecord candidate)=>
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
        // Target: 1 initial-side bullet-50 wave + 1 distinct parent-skill / mirrored / left-side bullet-50 wave.
        var targetWaves=waves.Where(w=>w.BornCount>0 || w.NativeId==TargetBulletId).ToList();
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
                    bool trackedRecycled=activeBullet50.Values.All(s=>s.Wave==null || s.Wave.Number>second.Number);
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

    internal static void WriteReport(NetworkSession room,string stopReason,float startHp,float endHp,int steps)
    {
        if(reported) return;
        reported=true;
        active=false;
        var hashes=NetworkSession.Fingerprints.GetAwaiter().GetResult();
        var catalogPath=Path.Combine(Application.streamingAssetsPath,"aa","catalog.json");
        var catalogSha=File.Exists(catalogPath)?NetworkSession.Fingerprint(catalogPath):"missing";
        var waveReports=waves.Select(w=>new {
            w.Number,w.EmitterId,w.EmitterName,w.EmitterSkillHint,w.MirrorFlag,w.NewWaveReason,w.ExpectedCount,w.Calls,w.PerBullet,
            w.NativeId,w.FirstStep,w.LastCallStep,
            firstPointInFixed=w.FirstPointInFixed,
            pointInFixedSet=w.PointInFixed.OrderBy(x=>x).ToArray(),
            bornInFixedSet=w.BornInFixed.OrderBy(x=>x).ToArray(),
            pointMaskHex=$"0x{w.PointMask:X}",
            distinctPoints=w.PointCounts.Count,
            w.DuplicatePointHits,
            missingPoints=Enumerable.Range(0,Math.Max(0,Math.Min(w.ExpectedCount,64)))
                .Where(i=>(w.PointMask&(1UL<<i))==0).ToArray(),
            multiShotPoints=w.PointCounts.Where(p=>p.Value>1).Select(p=>new {point=p.Key,count=p.Value}).ToArray(),
            bornMultiShotPoints=w.BornPerPoint.Where(p=>p.Value>1).Select(p=>new {point=p.Key,count=p.Value}).ToArray(),
            outOfRangePoints=w.OutOfRangePoints.ToArray(),
            w.BornCount,
            bornStepsDistinct=w.BornSteps.OrderBy(s=>s).ToArray(),
            w.RecycledCount,
            stillAliveAtStop=Math.Max(0,w.BornCount-w.RecycledCount),
            w.HitPlayerCount,w.OnHitCount,
            w.FirstAngle,w.LastAngle,
            signedDeltaMin=w.SignedDeltaCount>0?(float?)w.SignedDeltaMin:null,
            signedDeltaMax=w.SignedDeltaCount>0?(float?)w.SignedDeltaMax:null,
            signedDeltaMean=w.SignedDeltaCount>0?(double?)(w.SignedDeltaSum/w.SignedDeltaCount):null,
            w.EmitterConfig,
            w.WarningCalls,
            w.SampleCalls,
            bulletFlags=w.BulletFlags.OrderBy(x=>x).ToArray(),
            colliderShapes=w.ColliderShapes.OrderBy(x=>x).ToArray(),
            w.PoolReused,w.PoolFresh,
            recycleCauses=w.RecycleCauses,
            ageStepsMin=w.AgeMax>=0?(int?)w.AgeMin:null,
            ageStepsMax=w.AgeMax>=0?(int?)w.AgeMax:null,
            ageStepsDistinctCount=w.AgeDistinct.Count,
            targetStackFirst=w.TargetStackFirst,
            targetStackLast=w.TargetStackLast,
            targetStackCalls=w.TargetStackCalls,
            targetStackChangeCount=w.TargetStackChangeCount,
            rangeCenter=w.RangeCenter,
            trackingAngleFirst=w.HasTrackingAngle?(float?)w.TrackingAngleFirst:null,
            trackingMinusCenter=w.HasTrackingAngle?Mathf.DeltaAngle(w.RangeCenter,w.TrackingAngleFirst):(float?)null
        }).ToArray();
        var otherReports=otherBullets.Values.OrderBy(o=>o.BulletId).Select(o=>new {
            o.BulletId,o.Count,o.FirstStep,o.LastStep,o.FirstSource,o.FirstParent,
            o.HasSubData,flags=o.Flags.OrderBy(x=>x).ToArray(),o.HitPlayerCount,o.OnHitCount,o.RecycleCount
        }).ToArray();
        var report=new {
            mode=Normal0?"clownpiece-baseline-5b2":"clownpiece-baseline-5a",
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
            bossObjectName,
            bossStagesCount,
            bossHpStart,
            bossHpEnd=Boss.Instance?Boss.Instance.CurHP:(float?)null,
            scene=sceneInfo,
            guestPrewarmOk=room.Host?(bool?)null:guestPrewarmOk,
            guestPrewarmMs=room.Host?(double?)null:guestPrewarmMs,
            bullet50Prefab=bullet50PrefabInfo,
            worldTraffic=room.Host?room.World.TrafficBreakdownReport():null,
            poolStats=room.Host?new {
                bullet50SpawnedTotal,bullet50PoolReused,bullet50PoolFresh,
                bullet50DistinctInstances=bullet50Instances.Count,
                bullet50MaxActive,bullet50ActiveAtStop=activeBullet50.Count
            }:null,
            playerContacts=new {bullet50HitPlayerTotal,otherBulletHitPlayerTotal,playerHpEvents},
            wavesObserved=waves.Count,
            waves=waveReports,
            otherBullets=otherReports,
            subObjectEvents,
            laserEvents,
            motherBullets=motherRecords.Select(m=>new {
                m.Index,m.BulletId,m.Step,m.EndStep,
                lifeSteps=m.EndStep>=0?m.EndStep-m.Step:(int?)null,
                pos=new[]{m.Pos.x,m.Pos.y},dir=new[]{m.Dir.x,m.Dir.y},m.Vel,m.EulerZ,
                m.Source,m.Parent,m.EndCause,m.HitPlayer,m.OnHit,m.Destroyed,
                subInfo=string.IsNullOrEmpty(m.SubInfo)?null:JsonConvert.DeserializeObject(m.SubInfo)
            }).ToArray(),
            clones=cloneRecords.Select(c=>new {
                c.Step,c.EndStep,c.InstanceId,c.OwnerBulletId,c.OwnerBullet,c.Name,c.Parent,c.Assets,c.CreatedVia,
                pos=new[]{c.Pos.x,c.Pos.y,c.Pos.z},euler=new[]{c.Euler.x,c.Euler.y,c.Euler.z},
                c.Travel,c.RotationTravel,c.MaxStepDelta,c.RendererCount,c.ChildCount,c.Destroyed,
                stillActiveAtStop=activeClones.Contains(c),
                patrolInfo=string.IsNullOrEmpty(c.PatrolInfo)?null:JsonConvert.DeserializeObject(c.PatrolInfo),
                emitters=string.IsNullOrEmpty(c.Emitters)?null:JsonConvert.DeserializeObject(c.Emitters),
                emitterPrefabs=c.EmitterPrefabs,
                colliders=string.IsNullOrEmpty(c.Colliders)?null:JsonConvert.DeserializeObject(c.Colliders),
                components=c.Components,c.Samples
            }).ToArray(),
            lasers=laserRecords.Select(l=>new {
                l.Step,l.EndStep,
                lifeSteps=l.EndStep>=0?(int?)(l.EndStep-l.Step):null,
                l.InstanceId,l.Name,l.ParentChain,l.EndCause,
                pos=new[]{l.Pos.x,l.Pos.y},euler=new[]{l.Euler.x,l.Euler.y,l.Euler.z},
                l.RequestedAngle,l.StartAngle,l.EndAngle,
                warningSteps=l.WarningFirstStep>=0?(int?)((l.WarningEndStep>=0?l.WarningEndStep:currentStep)-l.WarningFirstStep):null,
                l.WarningFirstStep,l.WarningEndStep,l.BodyFirstStep,l.BodyLastStep,l.BodyRetireStep,
                bodyInfo=string.IsNullOrEmpty(l.BodyInfo)?null:JsonConvert.DeserializeObject(l.BodyInfo),
                bodySamples=l.BodySamples,
                config=l.Config
            }).ToArray(),
            subObjectDetails=subDetails,
            bossAndPatrolSummary=room.Host?new {
                maxBossCount,bossNames=bossNames.OrderBy(x=>x).ToArray(),
                maxPatrolCount,patrolNames=patrolNames.OrderBy(x=>x).ToArray()
            }:null
        };
        var file=Normal0
            ?(room.Host?"clownpiece-phase5b2-baseline-host.json":"clownpiece-phase5b2-baseline-guest.json")
            :(room.Host?"clownpiece-baseline-host.json":"clownpiece-baseline-guest.json");
        var path=Path.Combine(Plugin.SaveDirectory,file);
        File.WriteAllText(path,JsonConvert.SerializeObject(report,Formatting.Indented));
        Plugin.Log.LogInfo($"CLOWNPIECE BASELINE{(Normal0?" 5B-2":" 5A")} host={room.Host} stop={stopReason} waves={waves.Count} bullet50={bullet50SpawnedTotal} reused={bullet50PoolReused} otherKinds={otherBullets.Count} file={file}");
    }

    private static object? ReadPropValue(object? obj,string name)
    {
        if(obj==null) return null;
        for(var type=obj.GetType();type!=null;type=type.BaseType)
        {
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
            var prop=type.GetProperty(name,flags);
            if(prop!=null && prop.CanRead && prop.GetIndexParameters().Length==0) return prop.GetValue(obj);
            var field=type.GetField(name,flags);
            if(field!=null) return field.GetValue(obj);
        }
        return null;
    }

    private static object? DescribeSubData(object? data)
    {
        if(data==null) return null;
        var asset=ReadPropValue(data,"SubObjAsset") as Object;
        var asset1=ReadPropValue(data,"SubObjAsset1") as Object;
        Vector3 offset=ReadPropValue(data,"Offset") is Vector3 o?o:Vector3.zero;
        var tags=new List<string>();
        if(ReadPropValue(data,"Tags") is IEnumerable en)
            foreach(var t in en) if(tags.Count<8) tags.Add(t?.ToString()??"");
        return new {
            asset=asset?asset.name:"null",asset1=asset1?asset1.name:"null",
            world=ReadPropValue(data,"World"),isGenerateOnHitPoint=ReadPropValue(data,"IsGenerateOnHitPoint"),
            isFollowParentRotate=ReadPropValue(data,"IsFollowParentRotate"),autoDesCreateChild=ReadPropValue(data,"AutoDesCreateChild"),
            offset=new[]{offset.x,offset.y,offset.z},tags=tags.ToArray()
        };
    }

    private static string DescribeBulletSubs(Bullet b)
    {
        var list=new List<object>();
        foreach(var slot in new[]{"bulletPropertySubData","bulletPropertySubData_1","bulletPropertySubData_2"})
        {
            var d=ReadRawField(b,slot);
            if(d!=null) list.Add(new {slot,data=DescribeSubData(d)});
        }
        return list.Count==0?"":JsonConvert.SerializeObject(list);
    }

    private static object? DescribeLaserData(object? data)
    {
        if(data==null) return null;
        Object? Go(string n)=>ReadRawField(data,n) as Object;
        Vector2 V2(string n)=>ReadRawField(data,n) is Vector2 v?v:Vector2.zero;
        Vector3 tv=ReadRawField(data,"trakingOffset") is Vector3 t?t:Vector3.zero;
        var range=V2("range");var randomRange=V2("RandomRange");var clamp=V2("Clamp");
        return new {
            uniqueEmitterSoundId=ReadRawField(data,"UniqueEmitterSoundId"),
            emitterSoundDelay=ReadRawField(data,"EmitterSoundDelay"),
            notLoop=ReadRawField(data,"NotLoop"),
            startEffect=Go("startEffect")?.name??"null",
            durationEffect=Go("durationEffect")?.name??"null",
            endEffect=Go("endEffect")?.name??"null",
            hitEffect=Go("hitEffect")?.name??"null",
            startEffectDuration=ReadRawField(data,"startEffectDuration"),
            middleEffectDuration=ReadRawField(data,"middleEffectDuration"),
            endEffectDuration=ReadRawField(data,"endEffectDuration"),
            laserStartAngle=ReadRawField(data,"laserStartAngle"),
            laserEndAngle=ReadRawField(data,"laserEndAngle"),
            rorationEase=ReadRawField(data,"rorationEase")?.ToString(),
            needDestoryAfterShooting=ReadRawField(data,"needDestoryAfterShooting"),
            count=ReadRawField(data,"count"),
            range=new[]{range.x,range.y},randomRange=new[]{randomRange.x,randomRange.y},clamp=new[]{clamp.x,clamp.y},
            needTrackTarget=ReadRawField(data,"needTrackTarget"),
            trakingOffset=new[]{tv.x,tv.y,tv.z},trakingAcce=ReadRawField(data,"trakingAcce"),
            trakingLevel=ReadRawField(data,"trakingLevel"),damp=ReadRawField(data,"damp")
        };
    }

    private static object? DescribeChildSetting(object? setting)
    {
        if(setting==null) return null;
        var asset=ReadRawField(setting,"subObjAsset") as Object;
        Vector3 off=ReadRawField(setting,"subOffset") is Vector3 o?o:Vector3.zero;
        return new {
            subObjAsset=asset?asset.name:"null",subOffset=new[]{off.x,off.y,off.z},
            isFollowParentRotate=ReadRawField(setting,"isFollowParentRotate")?.ToString()
        };
    }

    private static object DescribeLaserEmitter(object? emitter)
    {
        var comp=emitter as Component;
        var t=comp?comp.transform:null;
        return new {
            name=comp?comp.name:"",instanceId=emitter is Object eo?eo.GetInstanceID():0,
            active=comp?comp.gameObject.activeInHierarchy:false,
            pos=t!=null?new[]{t.position.x,t.position.y}:null,
            localPos=t!=null?new[]{t.localPosition.x,t.localPosition.y}:null,
            eulerZ=t!=null?(float?)t.eulerAngles.z:null,
            lossyScale=t!=null?new[]{t.lossyScale.x,t.lossyScale.y}:null,
            aim=ReadMember(emitter,"Aim"),
            warningDuration=ReadMember(emitter,"_warningDuration"),
            warningPrefab=(ReadRawField(emitter,"_warningLinePrefab") as Object)?.name??"null",
            data=DescribeLaserData(ReadRawField(emitter,"laserEmitterData")),
            childSetting=DescribeChildSetting(ReadRawField(emitter,"childSetting"))
        };
    }

    private static string DescribeParentChain(Transform? t,int max)
    {
        if(t==null) return "";
        var parts=new List<string>();
        var laserType=AccessTools.TypeByName("LaserEmitter");
        for(var cur=t;cur!=null && parts.Count<max;cur=cur.parent)
        {
            var patrol=cur.GetComponent<Patrol>();
            var laser=laserType!=null?cur.GetComponent(laserType):null;
            parts.Add(cur.name+(patrol!=null?"[Patrol#"+patrol.GetInstanceID()+"]":"")+(laser!=null?"[LaserEmitter#"+laser.GetInstanceID()+"]":""));
        }
        return string.Join("<-",parts);
    }

    private static object[] DescribeColliders(GameObject root) =>
        root.GetComponentsInChildren<Collider2D>(true).Take(12).Select(c=>
        {
            object shape;
            if(c is CircleCollider2D cc) shape=new {type="Circle",radius=cc.radius,offset=new[]{cc.offset.x,cc.offset.y}};
            else if(c is BoxCollider2D bc) shape=new {type="Box",size=new[]{bc.size.x,bc.size.y},offset=new[]{bc.offset.x,bc.offset.y}};
            else if(c is CapsuleCollider2D cap) shape=new {type="Capsule",size=new[]{cap.size.x,cap.size.y},offset=new[]{cap.offset.x,cap.offset.y}};
            else shape=new {type=c.GetType().Name};
            var s=c.transform.lossyScale;
            return new {c.name,c.tag,layer=c.gameObject.layer,c.isTrigger,c.enabled,hasRigidbody=c.attachedRigidbody!=null,shape,worldScale=new[]{s.x,s.y}};
        }).ToArray();

    private static string DescribeNames(IEnumerable? list)
    {
        if(list==null) return "";
        var names=new List<string>();
        foreach(var item in list)
        {
            if(names.Count>=8) break;
            names.Add(item is Object o?o.name:item?.ToString()??"");
        }
        return string.Join(",",names);
    }

    private static object DescribePatrolFields(Patrol p)=>new {
        uniqueId=ReadMember(p,"uniqueId"),
        owner=ReadMember(p,"持有者"),
        destroyOnSkillEnd=ReadMember(p,"技能结束也销毁"),
        oneShot=ReadMember(p,"一次性小怪"),
        dontDestroyOnDeath=ReadMember(p,"死亡不销毁"),
        stageEndDontDes=ReadMember(p,"StageEndDontDes"),
        ignoreClearWall=ReadMember(p,"不被消除墙消除"),
        autoDesTime=ReadMember(p,"AutoDesTime"),
        autoDesTimeRandomRange=ReadMember(p,"AutoDesTimeRandomRange"),
        hp=ReadMember(p,"HP"),
        canHit=ReadMember(p,"CanHit"),
        radius=ReadMember(p,"Radius"),
        delayDes=ReadMember(p,"DelayDes"),
        bornType=ReadMember(p,"BornType"),
        bornTime=ReadMember(p,"BornTime"),
        bornDelay=ReadMember(p,"BornDelay"),
        dlc3=ReadMember(p,"DLC3小怪"),
        offset=ReadMember(p,"Offset"),
        ignoreBulletDamage=ReadMember(p,"IgnoreBulletDamage"),
        dontScale=ReadMember(p,"DontScale"),
        room=ReadMember(p,"房间号"),
        aiCount=(ReadRawField(p,"AI") as IList)?.Count,
        emitterPrefabCount=(ReadRawField(p,"EmitterPrefabs") as IList)?.Count
    };

    private static CloneRecord DescribeClone(Patrol p,SubCallState st)
    {
        var go=p.gameObject;
        var laserType=AccessTools.TypeByName("LaserEmitter");
        var emitters=laserType!=null
            ?go.GetComponentsInChildren(laserType,true).Cast<Component>().Take(8).Select(DescribeLaserEmitter).ToArray()
            :Array.Empty<object>();
        var rec=new CloneRecord {
            Step=currentStep,InstanceId=go.GetInstanceID(),OwnerBulletId=st.BulletId,
            OwnerBullet=$"{st.BulletName}#{st.BulletInstanceId}",
            Name=go.name,Parent=DescribeParentChain(go.transform.parent,4),
            Assets=$"{st.Asset}|{st.Asset1}",
            Pos=go.transform.position,Euler=go.transform.eulerAngles,
            ChildCount=go.transform.childCount,
            RendererCount=go.GetComponentsInChildren<Renderer>(true).Length,
            Colliders=JsonConvert.SerializeObject(DescribeColliders(go)),
            Components=string.Join(",",go.GetComponentsInChildren<MonoBehaviour>(true).Where(m=>m!=null).Select(m=>m.GetType().Name).Distinct().Take(32)),
            Emitters=JsonConvert.SerializeObject(emitters),
            EmitterPrefabs=DescribeNames(ReadRawField(p,"EmitterPrefabs") as IEnumerable),
            PatrolInfo=JsonConvert.SerializeObject(DescribePatrolFields(p)),
            CreatedVia="CreateSubObj",
            Root=go
        };
        rec.LastPos=rec.Pos;rec.LastEuler=rec.Euler;
        return rec;
    }

    private static string DescribeLaserBody(GameObject body)
    {
        var hit=body.GetComponent<LaserHitAndChild>();
        object? hitInfo=null;
        if(hit!=null)
        {
            hitInfo=new {
                hitEffect=(ReadRawField(hit,"hitEffect") as Object)?.name??"null",
                subObjAsset=(ReadRawField(hit,"subObjAsset") as Object)?.name??"null",
                subOffset=FormatValue(ReadRawField(hit,"subOffset")),
                usesAlignedBeam=ReadMember(hit,"UsesAlignedBeam"),
                subObj=(ReadRawField(hit,"_subObj") as Object)?.name??"null",
                groundEffect=(ReadRawField(hit,"_hitGroundEffect") as Object)?.name??"null"
            };
        }
        return JsonConvert.SerializeObject(new {
            name=body.name,parent=body.transform.parent?body.transform.parent.name:"",
            localPos=new[]{body.transform.localPosition.x,body.transform.localPosition.y},
            childCount=body.transform.childCount,
            children=Enumerable.Range(0,body.transform.childCount).Take(8).Select(i=>{
                var ch=body.transform.GetChild(i);
                return new {ch.name,depth=ch.childCount};
            }).ToArray(),
            components=body.GetComponentsInChildren<MonoBehaviour>(true).Where(m=>m!=null).Select(m=>m.GetType().Name).Distinct().Take(32).ToArray(),
            rendererCount=body.GetComponentsInChildren<Renderer>(true).Length,
            colliders=DescribeColliders(body),
            hitAndChild=hitInfo
        });
    }

    private static void SampleDerived()
    {
        if(!active || !CoopSession.Host) return;
        for(int i=activeClones.Count-1;i>=0;i--)
        {
            var c=activeClones[i];
            if(c.Root==null) {c.Destroyed=true;c.EndStep=currentStep;activeClones.RemoveAt(i);continue;}
            if(!c.Root.activeInHierarchy) {c.Destroyed=false;c.EndStep=currentStep;activeClones.RemoveAt(i);continue;}
            var pos=c.Root.transform.position;
            var eul=c.Root.transform.eulerAngles;
            float d=Vector3.Distance(pos,c.LastPos);
            c.Travel+=d;if(d>c.MaxStepDelta) c.MaxStepDelta=d;
            c.RotationTravel+=Mathf.Abs(Mathf.DeltaAngle(c.LastEuler.z,eul.z));
            c.LastPos=pos;c.LastEuler=eul;
            if(c.Samples.Count<12 && (currentStep-c.Step)%10==0)
                c.Samples.Add(new {step=currentStep,pos=new[]{pos.x,pos.y},eulerZ=eul.z,active=c.Root.activeInHierarchy});
        }
        foreach(var l in laserRecords)
        {
            bool emitterAlive=l.Emitter is Component ec && ec!=null;
            if(!emitterAlive)
            {
                if(l.EndStep<0) {l.EndStep=currentStep;l.EndCause="emitter_destroyed";}
                continue;
            }
            if(l.EndStep>=0) continue;
            var comp=(Component)l.Emitter!;
            var wl=ReadRawField(comp,"_warningLine") as GameObject;
            if(wl!=null)
            {
                if(l.WarningFirstStep<0) l.WarningFirstStep=currentStep;
                l.WarningLastStep=currentStep;
            }
            else if(l.WarningFirstStep>=0 && l.WarningEndStep<0) l.WarningEndStep=currentStep;
            var body=ReadRawField(comp,"_durationEffect") as GameObject;
            if(body!=null)
            {
                if(l.Body==null || !ReferenceEquals(l.Body,body))
                {
                    l.Body=body;
                    if(l.BodyFirstStep<0) {l.BodyFirstStep=currentStep;l.BodyInfo=DescribeLaserBody(body);}
                }
                l.BodyLastStep=currentStep;
                if(l.BodySamples.Count<12 && (currentStep-l.BodyFirstStep)%4==0)
                    l.BodySamples.Add(new {
                        step=currentStep,pos=new[]{body.transform.position.x,body.transform.position.y},
                        eulerZ=body.transform.eulerAngles.z,localEulerZ=body.transform.localEulerAngles.z,
                        active=body.activeInHierarchy,scale=body.transform.lossyScale.x,children=body.transform.childCount
                    });
            }
            else if(l.BodyFirstStep>=0 && l.BodyRetireStep<0 && l.BodyLastStep>=0) l.BodyRetireStep=currentStep;
        }
    }

    private static bool HasAnySubData(Bullet? b)
    {
        if(b==null) return false;
        return HasSubAsset(b.bulletPropertySubData) || HasSubAsset(b.bulletPropertySubData_1) || HasSubAsset(b.bulletPropertySubData_2);
    }
    private static bool HasSubAsset(object? data)
    {
        if(data==null) return false;
        var field=AccessTools.Field(data.GetType(),"subObjAsset");
        return field?.GetValue(data) is Object obj && obj!=null;
    }

    private static object? DescribeCollider(CircleCollider2D? c)
    {
        if(c==null) return null;
        var s=c.transform.lossyScale;
        var wr=c.radius*Mathf.Max(Mathf.Abs(s.x),Mathf.Abs(s.y));
        return new {
            c.name,c.tag,c.gameObject.layer,c.isTrigger,c.enabled,
            offset=new[]{c.offset.x,c.offset.y},
            radius=c.radius,worldRadius=wr,
            body=c.attachedRigidbody?.bodyType.ToString(),
            detection=c.attachedRigidbody?.collisionDetectionMode.ToString()
        };
    }

    private static object? ReadMember(object? obj,string name)
    {
        if(obj==null) return null;
        // Walk types via BCL reflection instead of AccessTools.Field/Property to avoid HarmonyX warnings on optional members.
        for(var type=obj.GetType();type!=null;type=type.BaseType)
        {
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
            var field=type.GetField(name,flags);
            if(field!=null) return FormatValue(field.GetValue(obj));
            var prop=type.GetProperty(name,flags);
            if(prop!=null && prop.CanRead && prop.GetIndexParameters().Length==0) return FormatValue(prop.GetValue(obj));
        }
        return null;
    }

    private static object? ReadRawField(object? obj,string name)
    {
        if(obj==null) return null;
        for(var type=obj.GetType();type!=null;type=type.BaseType)
        {
            var field=type.GetField(name,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly);
            if(field!=null) return field.GetValue(obj);
        }
        return null;
    }

    // Read-only snapshot of TargetBuffer.TargetTransStack top at PointShoot time. WaveShootInteral
    // reads the stack directly (Peek) when tracking is enabled, bypassing CoopTargetPatch.GetTarget.
    internal static object? DescribeTargetStack(CommonRangeEmitter emitter,out float trackingAngleDeg,out Vector2 topPos,out bool hasTop)
    {
        trackingAngleDeg=0f;topPos=default;hasTop=false;
        if(ReadRawField(emitter,"_targetId") is not EnumTargetId id) return null;
        if(!TargetBuffer.TargetTransStack.TryGetValue(id,out var stack) || stack==null)
            return new {targetId=id.ToString(),present=false};
        if(stack.Count==0) return new {targetId=id.ToString(),present=true,depth=0};
        var top=stack.Peek();
        if(top==null) return new {targetId=id.ToString(),present=true,depth=stack.Count,topNull=true};
        var offset=ReadRawField(emitter,"_shootOffset") is Vector3 o?o:Vector3.zero;
        var dir=(Vector2)(top.position+offset-emitter.transform.position);
        trackingAngleDeg=Vector2.SignedAngle(Vector2.right,dir);
        topPos=top.position;hasTop=true;
        var names=new List<string>();
        foreach(var t in stack) if(names.Count<4) names.Add(t!=null?t.name:"null");
        return new {
            targetId=id.ToString(),present=true,depth=stack.Count,topName=top.name,
            topPos=new[]{top.position.x,top.position.y},
            offset=new[]{offset.x,offset.y},
            prejudgment=ReadRawField(emitter,"_isPrejudgmentEnable"),
            trackingAngle=trackingAngleDeg,
            stackNames=names.ToArray()
        };
    }

    internal static float MidAngle(float a,float b)
    {
        float ra=a*Mathf.Deg2Rad,rb=b*Mathf.Deg2Rad;
        float x=Mathf.Cos(ra)+Mathf.Cos(rb),y=Mathf.Sin(ra)+Mathf.Sin(rb);
        if(Mathf.Abs(x)<0.0001f && Mathf.Abs(y)<0.0001f) return Mathf.DeltaAngle(0f,(a+b)*0.5f);
        return Mathf.Atan2(y,x)*Mathf.Rad2Deg;
    }

    private static object? DescribeRotationList(object? raw)
    {
        if(raw is not IList list) return null;
        var items=new List<object>();
        for(int i=0;i<Math.Min(list.Count,4);i++)
        {
            var item=list[i];
            items.Add(new {
                loop=ReadMember(item,"Loop"),
                isVelocityMode=ReadMember(item,"isVelocityMode"),
                targetAngle=ReadMember(item,"TargetAngle"),
                duration=ReadMember(item,"rorationDuration"),
                velocity=ReadMember(item,"velocity"),
                accelerate=ReadMember(item,"accelerate")
            });
        }
        return new {count=list.Count,items};
    }

    private static object? FormatValue(object? val)
    {
        if(val==null) return null;
        if(val is Vector2 v2) return new[]{v2.x,v2.y};
        if(val is Vector3 v3) return new[]{v3.x,v3.y,v3.z};
        if(val is bool or int or uint or long or float or double or string) return val;
        if(val is Enum e) return e.ToString();
        if(val is IList list) return list.Cast<object?>().Take(8).Select(FormatValue).ToArray();
        return val.ToString();
    }

    // Verified against .cache/game-baselines/27512662/Assembly-CSharp.dll:
    // CommonEmitterData.{subShootPointCount,shootRange,ParentAngle,Mirror,Clamp,map}
    // CommonRangeEmitter.{waveRange,Range,old}
    // AIEmitter.{aiEmitterData,waveInterval,pointInterval}
    // AIEmitterData.{togetherLaunch,isStraightLaunch,waveInterval,waveIntervalRange,minWaveInterval,pointInterval,pointAcce,minPointInterval,bulletCountEachTime}
    // AIEmitterDataBase.{warningAll,warningDuration,rotationDataList,emitterTrackingData(onlyFirst)}
    // Emitter.{OnlyWarningFirst,ClampRange,RotateDelay,ShootDelay,_warningDuration}
    private static object ReadEmitterConfig(CommonRangeEmitter emitter)
    {
        var ced=emitter.commonEmitterData;
        var ebd=emitter.emitterBulletData;
        var aiData=ReadRawField(emitter,"aiEmitterData");
        var trackingData=ReadRawField(aiData,"emitterTrackingData");
        var rotList=ReadRawField(aiData,"rotationDataList");
        return new {
            subShootPointCount=ced.subShootPointCount,
            shootRange=new[]{ced.shootRange.x,ced.shootRange.y},
            parentAngle=ReadMember(ced,"ParentAngle"),
            mirror=ReadMember(ced,"Mirror"),
            clamp=ReadMember(ced,"Clamp"),
            map=ReadMember(ced,"map"),
            waveRange=ReadMember(emitter,"waveRange"),
            range=ReadMember(emitter,"Range"),
            old=ReadMember(emitter,"old"),
            onlyWarningFirst=ReadMember(emitter,"OnlyWarningFirst"),
            clampRange=ReadMember(emitter,"ClampRange"),
            rotateDelay=ReadMember(emitter,"RotateDelay"),
            shootDelay=ReadMember(emitter,"ShootDelay"),
            warningDurationRuntime=ReadMember(emitter,"_warningDuration"),
            warningAll=ReadMember(aiData,"warningAll"),
            warningDuration=ReadMember(aiData,"warningDuration"),
            togetherLaunch=ReadMember(aiData,"togetherLaunch"),
            isStraightLaunch=ReadMember(aiData,"isStraightLaunch"),
            onlyFirst=ReadMember(trackingData,"onlyFirst"),
            waveInterval=ReadMember(emitter,"waveInterval"),
            waveIntervalData=ReadMember(aiData,"waveInterval"),
            waveIntervalRange=ReadMember(aiData,"waveIntervalRange"),
            minWaveInterval=ReadMember(aiData,"minWaveInterval"),
            pointInterval=ReadMember(emitter,"pointInterval"),
            pointIntervalData=ReadMember(aiData,"pointInterval"),
            pointAcce=ReadMember(aiData,"pointAcce"),
            minPointInterval=ReadMember(aiData,"minPointInterval"),
            bulletCountEachTime=ReadMember(aiData,"bulletCountEachTime"),
            rotationDataList=DescribeRotationList(rotList),
            perBullet=ebd.PerBullet,
            bulletIdList=ReadMember(ebd,"bulletIdList"),
            emitterWorldPos=new[]{emitter.transform.position.x,emitter.transform.position.y},
            emitterEulerZ=emitter.transform.eulerAngles.z,
            parentName=emitter.transform.parent?emitter.transform.parent.name:"",
            parentEulerZ=emitter.transform.parent?emitter.transform.parent.eulerAngles.z:(float?)null
        };
    }

    private static bool ShouldSampleCall(int callIndex,int expected,float warningAngle) =>
        callIndex<=2 || warningAngle!=-9999f || callIndex is 19 or 20 or 31 or 32 || (expected>0 && callIndex>=expected-2);

    private static void RecordBulletSpawn(Bullet bullet,WaveRecord? wave,int pointIndex,int reqStep,string via)
    {
        if(!active || !CoopSession.Host || !bullet) return;
        int id=(int)bullet.BulletType;
        var pool=BaseSingleTon<ObjectPoolManager>.Instance;
        uint lease=pool.GetLifetimeVersion(bullet.gameObject);
        bool poolKnown=pool.TryGetPoolUsage(bullet.gameObject,out bool reused);
        var srcName=initSource?initSource.name:(bullet.transform.parent?bullet.transform.parent.name:"");
        var srcPos=initSource?initSource.position:Vector3.zero;
        var flags=$"enemy={bullet.isFromEnemy};block={bullet.CanBeBlockByPlayer};hit={bullet.CanHitTarget};inter={bullet.CanInteraction};cond={bullet.InteractionCondition};dmg={bullet.Damage};vel={bullet.Velocity};sub={HasAnySubData(bullet)}";
        if(id==TargetBulletId)
        {
            bullet50SpawnedTotal++;
            bool repeatedInstance=!bullet50Instances.Add(bullet.GetInstanceID());
            bool countedReuse=poolKnown?reused:repeatedInstance;
            if(countedReuse) bullet50PoolReused++; else bullet50PoolFresh++;
            var shot=new ShotRecord {
                Wave=wave,PointIndex=pointIndex,BulletId=id,RequestedStep=reqStep,BornStep=currentStep,
                Life=bullet.LifecycleVersion,Lease=lease,PoolReused=countedReuse,PoolKnown=poolKnown,Via=via
            };
            activeBullet50[bullet]=shot;
            if(activeBullet50.Count>bullet50MaxActive) bullet50MaxActive=activeBullet50.Count;
            if(wave!=null)
            {
                wave.BornCount++;
                wave.BornSteps.Add(currentStep);
                wave.BornInFixed.Add(Time.inFixedTimeStep);
                wave.BulletFlags.Add(flags);
                var circle=bullet.GetComponentInChildren<CircleCollider2D>(true);
                if(circle!=null) wave.ColliderShapes.Add(JsonConvert.SerializeObject(DescribeCollider(circle)));
                if(countedReuse) wave.PoolReused++; else wave.PoolFresh++;
                wave.BornPerPoint.TryGetValue(pointIndex,out int pc);
                wave.BornPerPoint[pointIndex]=pc+1;
                if(wave.BornSampleCount<MaxBornSamplesPerWave && ShouldSampleCall(pointIndex,wave.ExpectedCount,-9999f))
                {
                    wave.BornSampleCount++;
                    wave.SampleCalls.Add(new {
                        kind="born",point=pointIndex,reqStep,bornStep=currentStep,inFixed=Time.inFixedTimeStep,via,
                        emitterPos=new[]{srcPos.x,srcPos.y},pos=new[]{bullet.transform.position.x,bullet.transform.position.y},
                        up=new[]{bullet.transform.up.x,bullet.transform.up.y},vel=bullet.Velocity,poolReused=countedReuse,poolKnown
                    });
                }
            }
            return;
        }
        if(!otherBullets.TryGetValue(id,out var summary))
        {
            summary=new OtherBulletSummary {
                BulletId=id,FirstStep=currentStep,FirstSource=srcName,
                FirstParent=bullet.transform.parent?bullet.transform.parent.name:"",
                HasSubData=HasAnySubData(bullet)
            };
            otherBullets[id]=summary;
        }
        summary.Count++;
        summary.LastStep=currentStep;
        if(summary.Flags.Count<4) summary.Flags.Add(flags);
        var shotOther=new ShotRecord {BulletId=id,BornStep=currentStep,Life=bullet.LifecycleVersion,Lease=lease,Via=via};
        if((id==20001 || id==20002) && motherRecords.Count<MaxDerivedRecords)
        {
            var up=bullet.transform.up;
            var mother=new MotherRecord {
                Index=motherRecords.Count+1,BulletId=id,Step=currentStep,
                Pos=new Vector2(bullet.transform.position.x,bullet.transform.position.y),
                Dir=new Vector2(up.x,up.y),Vel=bullet.Velocity,EulerZ=bullet.transform.eulerAngles.z,
                Source=srcName,Parent=bullet.transform.parent?bullet.transform.parent.name:"",
                SubInfo=DescribeBulletSubs(bullet)
            };
            motherRecords.Add(mother);
            motherByBullet[bullet]=mother;
            shotOther.Mother=mother;
        }
        activeOther[bullet]=shotOther;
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
            string reason="";
            if(!latestByEmitter.TryGetValue(__instance,out var wave)) reason="first";
            else if(wave.Calls>=Math.Max(1,expected)) reason="count_reached";
            else if(currentStep-wave.LastCallStep>WaveGapStepsThreshold) reason="gap_gt_20_steps";
            else if(!perBullet && wave.NativeId!=___currentBulletId) reason="native_id_changed";
            if(reason.Length>0)
            {
                if(waves.Count>=MaxWavesRecorded) return;
                wave=new WaveRecord {
                    Number=waves.Count+1,
                    EmitterId=__instance.GetInstanceID(),
                    EmitterName=__instance.name,
                    EmitterSkillHint=__instance.transform.parent?__instance.transform.parent.name:"",
                    MirrorFlag=ReadMember(__instance.commonEmitterData,"Mirror")?.ToString()??"",
                    NewWaveReason=reason,
                    ExpectedCount=expected,
                    PerBullet=perBullet,
                    NativeId=___currentBulletId,
                    FirstStep=currentStep,
                    LastCallStep=currentStep,
                    FirstAngle=__0,
                    EmitterConfig=ReadEmitterConfig(__instance)
                };
                waves.Add(wave);
                latestByEmitter[__instance]=wave;
            }
            int index=wave!.Calls++;
            if(!wave.FirstPointInFixed.HasValue) wave.FirstPointInFixed=Time.inFixedTimeStep;
            wave.PointInFixed.Add(Time.inFixedTimeStep);
            wave.LastCallStep=currentStep;
            wave.LastAngle=__0;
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
            if(index>=0 && index<64)
            {
                ulong bit=1UL<<index;
                if((wave.PointMask&bit)!=0) wave.DuplicatePointHits++;
                wave.PointMask|=bit;
            }
            else if(wave.OutOfRangePoints.Count<16) wave.OutOfRangePoints.Add(index);
            wave.PointCounts.TryGetValue(index,out int c);
            wave.PointCounts[index]=c+1;
            if(__1!=-9999f && wave.WarningCalls.Count<8)
                wave.WarningCalls.Add(new {point=index,step=currentStep,angle=__0,warningAngle=__1});
            if(wave.PointSampleCount<MaxPointSamplesPerWave && ShouldSampleCall(index,expected,__1))
            {
                wave.PointSampleCount++;
                wave.SampleCalls.Add(new {kind="point",point=index,step=currentStep,inFixed=Time.inFixedTimeStep,angle=__0,warningAngle=__1,nativeId=___currentBulletId});
            }
            __result=RunPoint(__result,wave,index);
        }

        private static IEnumerator RunPoint(IEnumerator original,WaveRecord wave,int index)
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
            if(!active || !CoopSession.Host || __1==null) return;
            var wave=issuing;
            int pointIndex=issuingPoint;
            int reqStep=currentStep;
            var callback=__1;
            __1=bullet=>
            {
                initBullet=bullet;
                initSource=null;
                try {callback(bullet);}
                finally
                {
                    if(bullet!=null) RecordBulletSpawn(bullet,wave,pointIndex,reqStep,"SpawnBulletSync");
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
            if(!active || !CoopSession.Host || ReferenceEquals(initBullet,__instance)) return;
            initSource=source;
            try {RecordBulletSpawn(__instance,issuing,issuingPoint,currentStep,"InitFinishOnly");}
            finally {initSource=null;}
        }
    }

    [HarmonyPatch(typeof(Bullet),nameof(Bullet.OnRecycle))]
    private static class RecycleProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Bullet __instance)
        {
            if(!active || !CoopSession.Host) return;
            if(activeBullet50.Remove(__instance,out var shot))
            {
                if(shot.Wave!=null)
                {
                    shot.Wave.RecycledCount++;
                    int age=Math.Max(0,currentStep-shot.BornStep);
                    shot.Wave.AgeMin=Math.Min(shot.Wave.AgeMin,age);
                    shot.Wave.AgeMax=Math.Max(shot.Wave.AgeMax,age);
                    shot.Wave.AgeDistinct.Add(age);
                    var cause=shot.HitPlayer?"hit_player":shot.OnHit?"on_hit":__instance.isDestoryed?"destroyed_flag":"recycle_other";
                    shot.Wave.RecycleCauses.TryGetValue(cause,out int n);
                    shot.Wave.RecycleCauses[cause]=n+1;
                }
                return;
            }
            if(activeOther.Remove(__instance,out var other) && otherBullets.TryGetValue(other.BulletId,out var summary))
            {
                summary.RecycleCount++;
                if(other.Mother!=null)
                {
                    other.Mother.EndStep=currentStep;
                    other.Mother.Destroyed=__instance.isDestoryed;
                    other.Mother.EndCause=other.HitPlayer?"hit_player":other.OnHit?"on_hit":__instance.isDestoryed?"destroyed_flag":"recycle_other";
                }
            }
        }
    }

    [HarmonyPatch(typeof(Bullet),"OnHitPlayer")]
    private static class HitPlayerProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Bullet __instance)
        {
            if(!active || !CoopSession.Host) return;
            if(activeBullet50.TryGetValue(__instance,out var shot))
            {
                bullet50HitPlayerTotal++;
                shot.HitPlayer=true;
                if(shot.Wave!=null) shot.Wave.HitPlayerCount++;
            }
            else if(activeOther.TryGetValue(__instance,out var other) && otherBullets.TryGetValue(other.BulletId,out var summary))
            {
                otherBulletHitPlayerTotal++;
                other.HitPlayer=true;
                summary.HitPlayerCount++;
                if(other.Mother!=null) other.Mother.HitPlayer=true;
            }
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
            if(!active || !CoopSession.Host) return;
            if(activeBullet50.TryGetValue(__instance,out var shot))
            {
                shot.OnHit=true;
                if(shot.Wave!=null) shot.Wave.OnHitCount++;
            }
            else if(activeOther.TryGetValue(__instance,out var other) && otherBullets.TryGetValue(other.BulletId,out var summary))
            {
                other.OnHit=true;
                summary.OnHitCount++;
                if(other.Mother!=null) other.Mother.OnHit=true;
            }
        }
    }

    [HarmonyPatch]
    private static class SubObjectProbe
    {
        private static MethodBase[] Targets()
        {
            var root=AccessTools.TypeByName("BulletPropertySubComp");
            if(root==null) return Array.Empty<MethodBase>();
            var types=new List<Type>{root};
            foreach(var t in root.Assembly.GetTypes())
                if(t.Name=="BulletPropertySubComp_1" || t.Name=="BulletPropertySubComp_2") types.Add(t);
            return types.SelectMany(t=>t.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(m=>m.Name=="CreateSubObj"))
                .Cast<MethodBase>().ToArray();
        }
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Prefix(object __instance, Vector2 __0)
        {
            if(!active || !CoopSession.Host || subDetails.Count>=MaxDerivedRecords) {subCall=null;return;}
            var st=new SubCallState();
            var bullet=ReadRawField(__instance,"bullet") as Bullet;
            var data=ReadRawField(__instance,"data");
            st.BulletId=bullet!=null?(int)bullet.BulletType:-1;
            st.BulletName=bullet?bullet.name:"";
            st.BulletInstanceId=bullet?bullet.GetInstanceID():0;
            st.BulletPos=bullet?bullet.transform.position:Vector3.zero;
            st.EulerZ=bullet?bullet.transform.eulerAngles.z:0f;
            st.Blocked=ReadRawField(bullet,"格挡") is bool b && b;
            st.HitPoint=__0;
            st.Asset=(ReadPropValue(data,"SubObjAsset") as Object)?.name??"null";
            st.Asset1=(ReadPropValue(data,"SubObjAsset1") as Object)?.name??"null";
            st.Data=DescribeSubData(data);
            st.IsGen=ReadPropValue(data,"IsGenerateOnHitPoint") is bool g && g;
            st.IsWorld=ReadPropValue(data,"World") is bool w && w;
            Vector3 offset=ReadPropValue(data,"Offset") is Vector3 o?o:Vector3.zero;
            // IL: !gen => base=bullet.position, pos=bullet.position+offset;
            //     gen  => pos=hitPoint+offset (then +offset again) = hitPoint+2*offset.
            //     world overrides V_1 with per-axis offset!=0?offset:base without the extra addition.
            if(st.IsWorld)
            {
                Vector3 basePos=st.IsGen?(Vector3)__0:st.BulletPos;
                st.ExpectedPos=new Vector3(offset.x!=0f?offset.x:basePos.x,offset.y!=0f?offset.y:basePos.y,0f);
            }
            else st.ExpectedPos=st.IsGen?(Vector3)__0+offset+offset:st.BulletPos+offset;
            foreach(var p in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None)) st.PatrolsBefore.Add(p.GetInstanceID());
            subCall=st;
        }
        private static void Postfix(object __instance, Vector2 __0)
        {
            var st=subCall;
            subCall=null;
            if(st==null || !active || !CoopSession.Host) return;
            if(subObjectEvents.Count<MaxEventsRecorded)
                subObjectEvents.Add(new {step=currentStep,owner=(ReadMember(__instance,"bullet")??"").ToString(),type=__instance.GetType().Name});
            var created=new List<CloneRecord>();
            foreach(var p in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None))
            {
                if(st.PatrolsBefore.Contains(p.GetInstanceID())) continue;
                if(cloneRecords.Count>=MaxDerivedRecords) break;
                var rec=DescribeClone(p,st);
                cloneRecords.Add(rec);
                activeClones.Add(rec);
                created.Add(rec);
            }
            if(subDetails.Count<MaxDerivedRecords)
            {
                subDetails.Add(new {
                    step=currentStep,owner=$"{st.BulletName}#{st.BulletInstanceId}",ownerBulletId=st.BulletId,
                    ownerPos=new[]{st.BulletPos.x,st.BulletPos.y},ownerEulerZ=st.EulerZ,blocked=st.Blocked,
                    hitPoint=new[]{st.HitPoint.x,st.HitPoint.y},
                    asset=st.Asset,asset1=st.Asset1,isWorld=st.IsWorld,isGen=st.IsGen,
                    expectedPos=new[]{st.ExpectedPos.x,st.ExpectedPos.y},data=st.Data,
                    created=created.Select(c=>new {
                        c.InstanceId,c.Name,c.Parent,pos=new[]{c.Pos.x,c.Pos.y,c.Pos.z},
                        euler=new[]{c.Euler.x,c.Euler.y,c.Euler.z},
                        posError=Vector3.Distance(c.Pos,st.ExpectedPos)
                    }).ToArray()
                });
            }
        }
    }

    [HarmonyPatch]
    private static class LaserShootProbe
    {
        private static MethodBase[] Targets()=>
            AccessTools.TypeByName("LaserEmitter") is { } t
                ? t.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(m=>m.Name=="Shoot").Cast<MethodBase>().ToArray()
                : Array.Empty<MethodBase>();
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Postfix(object __instance,float __0)
        {
            if(!active || !CoopSession.Host) return;
            var comp=__instance as Component;
            if(laserEvents.Count<MaxEventsRecorded)
                laserEvents.Add(new {step=currentStep,name=comp?.name??"",type=__instance.GetType().Name});
            if(laserRecords.Count>=MaxDerivedRecords) return;
            var rec=new LaserRecord {
                Step=currentStep,InstanceId=comp!=null?comp.GetInstanceID():0,
                Name=comp?.name??"",ParentChain=DescribeParentChain(comp?comp.transform:null,4),
                Pos=comp?comp.transform.position:Vector3.zero,Euler=comp?comp.transform.eulerAngles:Vector3.zero,
                RequestedAngle=__0,Emitter=comp!=null?(Object)comp:null,
                Config=DescribeLaserEmitter(__instance)
            };
            laserRecords.Add(rec);
        }
    }

    [HarmonyPatch]
    private static class LaserStopProbe
    {
        private static MethodBase[] Targets()=>
            AccessTools.TypeByName("LaserEmitter") is { } t
                ? t.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(m=>m.Name=="StopShoot").Cast<MethodBase>().ToArray()
                : Array.Empty<MethodBase>();
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Prefix(object __instance)
        {
            if(!active || !CoopSession.Host) return;
            foreach(var l in laserRecords)
            {
                if(l.EndStep>=0 || !ReferenceEquals(l.Emitter,__instance)) continue;
                l.EndStep=currentStep;
                l.EndCause="stop_shoot";
                if(ReadRawField(__instance,"_durationEffect")==null && l.BodyFirstStep>=0 && l.BodyRetireStep<0)
                    l.BodyRetireStep=currentStep;
            }
        }
    }

    [HarmonyPatch]
    private static class LaserDurationProbe
    {
        private static MethodBase[] Targets()=>
            AccessTools.TypeByName("LaserEmitter") is { } t
                ? t.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                    .Where(m=>m.Name=="CreateDurationEffect" || m.Name=="CreateWarningLine").Cast<MethodBase>().ToArray()
                : Array.Empty<MethodBase>();
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Prefix(object __instance,MethodBase __originalMethod,object[] __args)
        {
            if(!active || !CoopSession.Host || __instance is not Component comp) return;
            if(__originalMethod.Name=="CreateWarningLine")
            {
                float warningAngle=-9999f;
                if(__args.Length>=3 && __args[2] is float wa) warningAngle=wa;
                // Record first warning call on the active shot (count=1 path passes angle only through Emitter::CreateWarningLine).
                foreach(var l in laserRecords)
                {
                    if(l.EndStep>=0 || !ReferenceEquals(l.Emitter,__instance)) continue;
                    if(l.WarningFirstStep<0) l.WarningFirstStep=currentStep;
                    l.WarningLastStep=currentStep;
                    if(l.StartAngle==0f && l.RequestedAngle==0f && warningAngle==-9999f) l.StartAngle=__args.Length>=2 && __args[1] is float a?a:l.StartAngle;
                    break;
                }
            }
            else if(__originalMethod.Name=="CreateDurationEffect")
            {
                float angle=__args.Length>=2 && __args[1] is float a?a:0f;
                Vector3 offset=__args.Length>=1 && __args[0] is Vector3 o?o:Vector3.zero;
                foreach(var l in laserRecords)
                {
                    if(l.EndStep>=0 || !ReferenceEquals(l.Emitter,__instance)) continue;
                    l.StartAngle=angle;
                    l.EndAngle=ReadRawField(__instance,"_tempEndAngle") is float e?e:angle;
                    l.RequestedAngle=ReadRawField(__instance,"_tempStartAngle") is float s?s:l.RequestedAngle;
                    l.WarningEndStep=currentStep;
                    l.WarningLastStep=currentStep;
                    l.BodyName=offset.ToString();
                    break;
                }
            }
        }
    }
}

internal sealed partial class MovementPilotTest
{
    private bool clownLaunched,clownFinished;
    private float clownGuestDeadline;

    private IEnumerator PrepareClownpieceBaseline()
    {
        ClownpieceBaselineTest.Configure(ClownpieceNormal0);
        ClownpieceBaselineTest.ResetSession();
        var gm=BaseMonoSingleTon<GameManager>.Instance;
        var def=EncounterCatalog.Definition(TargetEncounter);
        var mode=def.Mode(TargetEncounter.Challenge);
        ClownpieceBaselineTest.SetSceneInfo(new {
            scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene().name,
            bossId=EncounterCatalog.Level.bossId,
            sceneId=EncounterCatalog.Level.sceneId,
            groupId=def.Group.id,
            level=gm.Cur.level,
            stageIndex=gm.CurPracticeStageIndex,
            curIndex=gm.CurIndex,
            stageNameId=gm.Cur.stageNames[gm.CurIndex],
            origin=new[]{origin.x,origin.y},
            cameraPoint=new[]{cameraPoint.x,cameraPoint.y},
            cameraSize=size,
            walls=new[]{walls.x,walls.y,walls.z,walls.w}
        });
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
                        Plugin.Log.LogWarning("CLOWNPIECE baseline guest PrewarmBattle failed: "+ex.Message);
                        break;
                    }
                    if(!more) break;
                    yield return prewarm.Current;
                }
            }
            finally {sw.Stop();}
            ClownpieceBaselineTest.SetGuestPrewarm(ok,sw.Elapsed.TotalMilliseconds);
        }
        GameObject? prefab=null;
        var prefabDeadline=Time.realtimeSinceStartup+5f;
        while((prefab=room.World.PilotBulletPrefab(ClownpieceBaselineTest.TargetBulletId))==null &&
            Time.realtimeSinceStartup<prefabDeadline)
            yield return null;
        ClownpieceBaselineTest.SetBullet50Prefab(prefab);
    }

    private void SampleClownpieceBaselineStep()
    {
        if(room.Host) ClownpieceBaselineTest.SetStep(StartedSteps);
    }

    private void TickClownpieceBaseline()
    {
        if(clownFinished) return;
        if(room.Host)
        {
            if(CoopSession.Finished)
            {
                clownFinished=true;
                ClownpieceBaselineTest.WriteReport(room,"coop_finished_early",health,actor.Player.CurHP,StartedSteps);
                done=true;
                Send(Control.Done);
                return;
            }
            if(!clownLaunched && steps>=15)
            {
                clownLaunched=true;
                ClownpieceBaselineTest.BeginCapture(StartedSteps);
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
                Plugin.Log.LogInfo("CLOWNPIECE BASELINE native practice started");
                return;
            }
            if(clownLaunched && ClownpieceBaselineTest.ShouldFinish(StartedSteps,out var reason))
            {
                clownFinished=true;
                ClownpieceBaselineTest.WriteReport(room,reason,health,actor.Player.CurHP,StartedSteps);
                done=true;
                Send(Control.Done);
            }
            return;
        }
        if(clownGuestDeadline==0) clownGuestDeadline=Time.realtimeSinceStartup+65f;
        if(peerDone || CoopSession.Finished || Time.realtimeSinceStartup>=clownGuestDeadline)
        {
            clownFinished=true;
            var guestReason=peerDone?"host_done":CoopSession.Finished?"coop_finished_early":"guest_timeout";
            ClownpieceBaselineTest.WriteReport(room,guestReason,health,actor.Player.CurHP,StartedSteps);
            done=true;
            Send(Control.Done);
        }
    }

    private void StopClownpieceBaseline()
    {
        clownLaunched=false;
        clownFinished=false;
        clownGuestDeadline=0;
        ClownpieceBaselineTest.ResetSession();
    }
}
#endif
