#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Phase 5B-3: display-only compact replication for Clownpiece mother bullets (20001/20002),
// clones spawned by BulletPropertySubComp.CreateSubObj, and red/blue laser warning/body views.
// Native emission, damage, blocking, recycle and lifetimes remain host-authoritative.
internal enum DerivedEventKind : byte
{
    MotherSpawn=1,
    MotherEnd=2,
    CloneSpawn=3,
    CloneEnd=4,
    LaserWarn=5,
    LaserBody=6,
    LaserEnd=7,
    BombEffect=8,
    VisualEffect=9,
    MotherPose=10,
    LaserProbe=11
}

internal readonly struct DerivedPacket
{
    internal readonly uint Epoch,EntityId;
    internal readonly int HostStep;
    internal readonly DerivedEventKind Kind;
    internal readonly byte Variant,Flags;
    internal readonly float F0,F1,F2,F3;

    internal DerivedPacket(uint epoch,DerivedEventKind kind,uint entityId,int hostStep,byte variant=0,byte flags=0,float f0=0f,float f1=0f,float f2=0f,float f3=0f)
    {
        Epoch=epoch;Kind=kind;EntityId=entityId;HostStep=hostStep;Variant=variant;Flags=flags;
        F0=f0;F1=f1;F2=f2;F3=f3;
    }
}

internal static class DerivedCodec
{
    internal const int PacketSize=4+1+4+4+1+1+16;

    internal static void Write(NetDataWriter w,in DerivedPacket p)
    {
        w.Put(p.Epoch);w.Put((byte)p.Kind);w.Put(p.EntityId);w.Put(p.HostStep);
        w.Put(p.Variant);w.Put(p.Flags);
        w.Put(p.F0);w.Put(p.F1);w.Put(p.F2);w.Put(p.F3);
    }

    internal static bool TryRead(NetDataReader r,out DerivedPacket p)
    {
        p=default;
        if(r.AvailableBytes<PacketSize) return false;
        uint epoch=r.GetUInt();
        var kind=(DerivedEventKind)r.GetByte();
        uint id=r.GetUInt();
        int hostStep=r.GetInt();
        byte variant=r.GetByte(),flags=r.GetByte();
        float f0=r.GetFloat(),f1=r.GetFloat(),f2=r.GetFloat(),f3=r.GetFloat();
        if(kind<DerivedEventKind.MotherSpawn || kind>DerivedEventKind.LaserProbe) return false;
        if(float.IsNaN(f0) || float.IsInfinity(f0) || float.IsNaN(f1) || float.IsInfinity(f1) ||
            float.IsNaN(f2) || float.IsInfinity(f2) || float.IsNaN(f3) || float.IsInfinity(f3)) return false;
        p=new DerivedPacket(epoch,kind,id,hostStep,variant,flags,f0,f1,f2,f3);
        return true;
    }
}

internal static partial class ClownpieceDerivedTest
{
    internal static readonly bool Enabled=ClownpiecePatternTest.Enabled &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_DERIVED")=="1";
    internal static int SourceBulletId=>ClownpiecePatternTest.Normal0?20002:20001;

    private const int MotherPrewarm=8,ClonePrewarm=8,LaserPrewarm=4,BombPrewarm=16,EffectPrewarm=4;
    private const float BombLifeSeconds=5f;

    private sealed class HostMother
    {
        internal uint Id;
        internal int LastPoseStep;
        internal float LastPoseX,LastPoseY;
    }

    private sealed class HostLaser
    {
        internal uint Id;
        internal Component Emitter=null!;
        internal int StartStep;
        internal bool WarnSent,BodySent;
        internal Collider2D? Damage;
        internal GameObject? Body;
        internal bool Overlap;
    }

    private sealed class HostClone
    {
        internal uint Id;
        internal GameObject Root=null!;
        internal string Prefab="";
        internal int SpawnStep;
    }

    private sealed class GuestMother
    {
        internal uint Id;
        internal GameObject Root=null!;
        internal Vector2 Position,Dir,LastPosePos;
        internal float Speed;
        internal int BornStep,LastPoseStep;
        internal bool InFixed;
        internal bool HasPose;
    }

    private sealed class GuestClone
    {
        internal uint Id;
        internal GameObject Root=null!;
    }

    private sealed class GuestLaser
    {
        internal uint Id;
        internal GameObject? Warning;
        internal GameObject? Body;
    }

    private sealed class GuestBomb
    {
        internal uint Id;
        internal GameObject Root=null!;
        internal float ReleaseAt;
    }

    private sealed class GuestEffect
    {
        internal uint Id;
        internal GameObject Root=null!;
        internal ViewPool Pool=null!;
        internal float ReleaseAt;
    }

    private sealed class ViewPool
    {
        private readonly GameObject template;
        private readonly Stack<GameObject> idle=new();
        private readonly List<GameObject> all=new();
        internal readonly int Prewarmed;
        internal int Created,Reused,Active,MaxActive;

        internal ViewPool(GameObject template,int prewarm)
        {
            this.template=template;
            var warmed=new List<GameObject>();
            for(int i=0;i<prewarm;i++) warmed.Add(Make());
            Prewarmed=warmed.Count;
            for(int i=warmed.Count-1;i>=0;i--) idle.Push(warmed[i]);
        }

        private GameObject Make()
        {
            var root=Object.Instantiate(template,template.transform.parent);
            root.SetActive(false);
            root.transform.SetParent(null,false);
            all.Add(root);
            Created++;
            return root;
        }

        internal GameObject Get()
        {
            GameObject root;
            if(idle.Count>0) {root=idle.Pop();Reused++;}
            else root=Make();
            Active++;
            if(Active>MaxActive) MaxActive=Active;
            return root;
        }

        internal void Release(GameObject? root)
        {
            if(root==null) return;
            foreach(var p in root.GetComponentsInChildren<ParticleSystem>(true))
                p.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
            foreach(var t in root.GetComponentsInChildren<TrailRenderer>(true)) t.Clear();
            root.SetActive(false);
            idle.Push(root);
            if(Active>0) Active--;
        }

        internal void Dispose()
        {
            foreach(var root in all) if(root!=null) Object.Destroy(root);
            all.Clear();idle.Clear();Active=0;
        }

        internal object Report=>new {created=Created,prewarmed=Prewarmed,reused=Reused,active=Active,maxActive=MaxActive};
    }

    private static NetworkSession? roomRef;
    private static bool active,host;
    private static int currentStep;
    private static uint captureEpoch,nextEntityId;

    // Host state
    private static readonly Dictionary<Bullet,HostMother> hostMothers=new();
    private static readonly List<HostClone> hostClones=new();
    private static readonly List<HostLaser> hostLasers=new();
    private static HashSet<int>? scanBefore;
    private static int hostMotherSpawns,hostMotherEnds,hostMotherPoses,hostCloneSpawns,hostCloneEnds,hostLaserStarts,hostWarnSent,hostBodySent,hostLaserEnds,hostBombSpawns;
    private static readonly int[] hostVisualEffectSpawns=new int[4];
    private static int sumHostVisualEffects()=>hostVisualEffectSpawns[0]+hostVisualEffectSpawns[1]+hostVisualEffectSpawns[2]+hostVisualEffectSpawns[3];
    private static readonly HashSet<int> hostVisualEffectIds=new();
    private static readonly Dictionary<string,int> hostVisualVariants=new(StringComparer.Ordinal);
    private static readonly HashSet<string> hostSuppressNames=new(StringComparer.Ordinal);
    private static int suppressedBullets,suppressedClones,suppressedLaserVisuals,suppressedBombs,suppressedVisualEffects;

    // Guest state
    private static ViewPool? motherPool,clonePool,warningPool,bodyPool,bombPool,startPool,hitPool,endPool,destroyPool;
    private static readonly Dictionary<uint,GuestMother> guestMothers=new();
    private static readonly Dictionary<uint,GuestClone> guestClones=new();
    private static readonly Dictionary<uint,GuestLaser> guestLasers=new();
    private static readonly Dictionary<uint,GuestBomb> guestBombs=new();
    private static readonly HashSet<uint> guestBombIds=new();
    private static readonly Dictionary<uint,GuestEffect> guestEffects=new();
    private static readonly HashSet<uint> guestEffectIds=new();
    private static int guestEvents,guestDuplicates,guestUnknownEnds,guestMissingTemplates;
    private static float maxMotherEndPosError;private static int motherEndPosSamples;
    private static float maxMotherPrePoseError;private static int motherPoseSamples;
    private static readonly List<object> hostMotherEndRecords=new();
    private static readonly List<object> guestMotherEndRecords=new();
    private static int guestMotherCreated,guestMotherEnded,guestCloneCreated,guestCloneEnded;
    private static int guestWarnCreated,guestBodyCreated,guestLaserEnded,guestBombCreated,guestBombEnded;
    private static int guestEffectCreated,guestEffectEnded;
    private static readonly int[] guestVisualEffectCreated=new int[4];
    private static int guestEventMothers,guestEventClones,guestEventLasers;
    private static object? guestTemplates;
    private static readonly List<string> guestIssues=new();

    internal static int ActiveGuestCount
    {
        get
        {
            int count=guestMothers.Count+guestClones.Count;
            foreach(var l in guestLasers.Values) if(l.Warning!=null || l.Body!=null) count++;
            return count;
        }
    }

    internal static void ResetSession()
    {
        nativeTrial?.Dispose();
        nativeTrial=null;
        DisposePools();
        active=false;host=false;roomRef=null;currentStep=0;captureEpoch=0;nextEntityId=0;
        hostMothers.Clear();hostClones.Clear();hostLasers.Clear();scanBefore=null;
        hostMotherSpawns=hostMotherEnds=hostMotherPoses=hostCloneSpawns=hostCloneEnds=0;
        hostLaserStarts=hostWarnSent=hostBodySent=hostLaserEnds=hostBombSpawns=0;
        Array.Clear(hostVisualEffectSpawns,0,hostVisualEffectSpawns.Length);hostVisualEffectIds.Clear();
        hostVisualVariants.Clear();hostSuppressNames.Clear();
        suppressedBullets=suppressedClones=suppressedLaserVisuals=suppressedBombs=suppressedVisualEffects=0;
        guestMothers.Clear();guestClones.Clear();guestLasers.Clear();guestBombs.Clear();guestBombIds.Clear();guestEffects.Clear();guestEffectIds.Clear();
        guestEvents=guestDuplicates=guestUnknownEnds=guestMissingTemplates=0;
        maxMotherEndPosError=0f;motherEndPosSamples=0;
        maxMotherPrePoseError=0f;motherPoseSamples=0;
        hostMotherEndRecords.Clear();guestMotherEndRecords.Clear();
        guestMotherCreated=guestMotherEnded=guestCloneCreated=guestCloneEnded=0;
        guestWarnCreated=guestBodyCreated=guestLaserEnded=guestBombCreated=guestBombEnded=0;
        guestEffectCreated=guestEffectEnded=0;Array.Clear(guestVisualEffectCreated,0,guestVisualEffectCreated.Length);
        guestEventMothers=guestEventClones=guestEventLasers=0;
        guestTemplates=null;guestIssues.Clear();
    }

    private static void DisposePools()
    {
        motherPool?.Dispose();motherPool=null;
        clonePool?.Dispose();clonePool=null;
        warningPool?.Dispose();warningPool=null;
        bodyPool?.Dispose();bodyPool=null;
        bombPool?.Dispose();bombPool=null;
        startPool?.Dispose();startPool=null;
        hitPool?.Dispose();hitPool=null;
        endPool?.Dispose();endPool=null;
        destroyPool?.Dispose();destroyPool=null;
    }

    internal static void BeginCapture(NetworkSession room,int step)
    {
        if(!Enabled) return;
        roomRef=room;host=room.Host;active=true;currentStep=step;captureEpoch=room.Epoch;
    }

    internal static bool Replaces(GameObject root,EntityKind kind,int variant)
    {
        if(!Enabled || root==null) return false;
        if(kind==EntityKind.Bullet)
            return root.TryGetComponent<Bullet>(out var bullet) && (int)bullet.BulletType==SourceBulletId;
        if(kind==EntityKind.Effect) return variant==7;
        if(kind is EntityKind.BattleVisual or EntityKind.Hazard)
        {
            var name=NormalizeName(root.name);
            if(hostSuppressNames.Contains(name)) return true;
            var raw=root.name;
            return raw.StartsWith("皮丝分身_红激光") || raw.StartsWith("皮丝分身_蓝激光") ||
                raw.StartsWith("细预警线") || raw.StartsWith("激光持续") ||
                raw.StartsWith("激光出现") || raw.StartsWith("激光受击") ||
                raw.StartsWith("激光消失") || raw.StartsWith("蓝色悬浮炮_消失");
        }
        return false;
    }

    internal static void NoteSuppressed(GameObject root,EntityKind kind)
    {
        if(kind==EntityKind.Bullet) suppressedBullets++;
        else if(kind==EntityKind.Effect) suppressedBombs++;
        else if(root.name.StartsWith("皮丝分身")) suppressedClones++;
        else if(NormalizeName(root.name) is var normalized &&
            (hostVisualVariants.ContainsKey(normalized) ||
             root.name.StartsWith("激光出现") || root.name.StartsWith("激光受击") ||
             root.name.StartsWith("激光消失") || root.name.StartsWith("蓝色悬浮炮_消失"))) suppressedVisualEffects++;
        else suppressedLaserVisuals++;
    }

    internal static bool TryCaptureEffect(GameObject? prefab,GameObject? clone)
    {
        if(!Enabled || !CoopSession.Active || !CoopSession.Host || prefab==null || clone==null) return false;
        if(NetworkSession.Instance?.WorldActive!=true) return false;
        var name=NormalizeName(clone.name);
        var source=NormalizeName(prefab.name);
        int variant=name switch
        {
            "激光出现" => 0,
            "激光受击" => 1,
            "激光消失" => 2,
            "蓝色悬浮炮_消失" => 3,
            _ => source switch
            {
                "激光出现" => 0,
                "激光受击" => 1,
                "激光消失" => 2,
                "蓝色悬浮炮_消失" => 3,
                _ => hostVisualVariants.TryGetValue(name,out var known)?known:
                    hostVisualVariants.TryGetValue(source,out known)?known:-1
            }
        };
        if(variant<0) return false;
        int instanceId=clone.GetInstanceID();
        if(!hostVisualEffectIds.Add(instanceId)) return true;
        if(!active || !host) return true;
        hostVisualEffectSpawns[variant]++;
        float lifetime=variant switch
        {
            0 => EmitterDuration(clone,0,0.2f),
            1 => EmitterDuration(clone,1,1.0f),
            2 => EmitterDuration(clone,2,0.4f),
            _ => 5f
        };
        var t=clone.transform;
        Send(DerivedEventKind.VisualEffect,++nextEntityId,(byte)variant,0,t.position.x,t.position.y,t.eulerAngles.z,lifetime);
        return true;
    }

    private static string NormalizeName(string name)=>
        name.Replace("(Clone)","").Trim();

    private static void RegisterHostDerivedPrefabs(GameObject cloneRoot)
    {
        if(cloneRoot==null) return;
        hostSuppressNames.Add(NormalizeName(cloneRoot.name));
        if(cloneRoot.TryGetComponent<Patrol>(out var patrol) && ReadRawMember(patrol,"DestroyEffect") is GameObject destroy && destroy!=null)
        {
            var destroyName=NormalizeName(destroy.name);
            hostSuppressNames.Add(destroyName);hostVisualVariants[destroyName]=3;
        }
        var laserType=AccessTools.TypeByName("LaserEmitter");
        if(laserType==null) return;
        foreach(var emitter in cloneRoot.GetComponentsInChildren(laserType,true))
        {
            if(ReadRawMember(emitter,"aiEmitterData") is { } ai && ReadRawMember(ai,"warningLine") is GameObject warning && warning!=null)
                hostSuppressNames.Add(NormalizeName(warning.name));
            if(ReadRawMember(emitter,"laserEmitterData") is not { } data) continue;
            if(ReadRawMember(data,"durationEffect") is GameObject body && body!=null)
                hostSuppressNames.Add(NormalizeName(body.name));
            if(ReadRawMember(data,"startEffect") is GameObject start && start!=null)
            {
                var n=NormalizeName(start.name);hostSuppressNames.Add(n);hostVisualVariants[n]=0;
            }
            if(ReadRawMember(data,"hitEffect") is GameObject hit && hit!=null)
            {
                var n=NormalizeName(hit.name);hostSuppressNames.Add(n);hostVisualVariants[n]=1;
            }
            if(ReadRawMember(data,"endEffect") is GameObject end && end!=null)
            {
                var n=NormalizeName(end.name);hostSuppressNames.Add(n);hostVisualVariants[n]=2;
            }
        }
    }

    private static float EmitterDuration(GameObject root,int kind,float fallback)
    {
        var laserType=AccessTools.TypeByName("LaserEmitter");
        if(laserType==null) return fallback;
        var emitter=root.GetComponentInParent(laserType);
        if(emitter==null) return fallback;
        var data=ReadRawMember(emitter,"laserEmitterData");
        if(data==null) return fallback;
        string field=kind==0?"startEffectDuration":kind==1?"middleEffectDuration":"endEffectDuration";
        return ReadRawMember(data,field) is float value && value>0f ? value : fallback;
    }

    internal static void HostStep(NetworkSession room,int step)
    {
        if(!Enabled) return;
        roomRef=room;currentStep=step;
        if(!active || !host) return;
        foreach(var pair in hostMothers)
        {
            var mother=pair.Value;
            if(step<=mother.LastPoseStep) continue;
            if(pair.Key==null) continue;
            mother.LastPoseStep=step;hostMotherPoses++;
            var pos=pair.Key.transform.position;
            mother.LastPoseX=pos.x;mother.LastPoseY=pos.y;
            Send(DerivedEventKind.MotherPose,mother.Id,0,0,pos.x,pos.y);
        }
        for(int i=hostClones.Count-1;i>=0;i--)
        {
            var clone=hostClones[i];
            if(clone.Root!=null && clone.Root.activeInHierarchy) continue;
            hostClones.RemoveAt(i);hostCloneEnds++;
            Send(DerivedEventKind.CloneEnd,clone.Id);
        }
        for(int i=hostLasers.Count-1;i>=0;i--)
        {
            var laser=hostLasers[i];
            if(laser.Emitter is not Component comp || comp==null)
            {
                hostLasers.RemoveAt(i);hostLaserEnds++;
                Send(DerivedEventKind.LaserEnd,laser.Id);
                continue;
            }
            if(!laser.WarnSent && ReadRawMember(comp,"_warningLine") is GameObject warning && warning!=null)
            {
                laser.WarnSent=true;hostWarnSent++;
                Send(DerivedEventKind.LaserWarn,laser.Id,0,0,warning.transform.position.x,warning.transform.position.y,warning.transform.eulerAngles.z);
            }
            if(!laser.BodySent && ReadRawMember(comp,"_durationEffect") is GameObject body && body!=null)
            {
                laser.BodySent=true;hostBodySent++;
                Send(DerivedEventKind.LaserBody,laser.Id,0,0,body.transform.position.x,body.transform.position.y,body.transform.eulerAngles.z);
                if(ClownpiecePatternTest.LaserTrial)
                {
                    laser.Body=body;
                    laser.Damage=body.GetComponentsInChildren<Collider2D>(true).Single(c=>c.CompareTag("EnemyLaser"));
                }
            }
            if(!NativeTrial && laser.Damage!=null && ReferenceEquals(laser.Body,ReadRawMember(comp,"_durationEffect")))
                ClownpiecePatternTest.SampleLaser(room,step,laser.Id,laser.Damage,ref laser.Overlap);
        }
        if(NativeTrial)
        {
            nativeTrial??=new NativeContacts();
            nativeTrial.Step(room,step);
        }
    }

    internal static void GuestStep(NetworkSession room,int step)
    {
        if(!Enabled) return;
        roomRef=room;currentStep=step;
        if(!active || host) return;
        var now=Time.realtimeSinceStartup;
        if(guestBombs.Count>0)
        {
            foreach(var bomb in guestBombs.Values.ToArray())
            {
                if(now<bomb.ReleaseAt) continue;
                bombPool?.Release(bomb.Root);
                guestBombs.Remove(bomb.Id);
                guestBombEnded++;
            }
        }
        if(guestEffects.Count>0)
        {
            foreach(var effect in guestEffects.Values.ToArray())
            {
                if(now<effect.ReleaseAt) continue;
                effect.Pool.Release(effect.Root);
                guestEffects.Remove(effect.Id);
                guestEffectEnded++;
            }
        }
    }

    internal static void Send(DerivedEventKind kind,uint id,byte variant=0,byte flags=0,float f0=0f,float f1=0f,float f2=0f,float f3=0f)
    {
        if(!active || !host || roomRef==null || !roomRef.Connected || !roomRef.InBattle) return;
        roomRef.SendDerived(new DerivedPacket(roomRef.Epoch,kind,id,currentStep,variant,flags,f0,f1,f2,f3));
    }

    [HarmonyPatch(typeof(Bullet),nameof(Bullet.InitFinish))]
    private static class MotherSpawnProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Postfix(Bullet __instance,Transform source)
        {
            if(!active || !host || !__instance) return;
            int id=(int)__instance.BulletType;
            if(id!=20001 && id!=20002) return;
            if(hostMothers.ContainsKey(__instance)) return;
            uint entityId=++nextEntityId;
            var spawnPos=__instance.transform.position;
            hostMothers[__instance]=new HostMother {Id=entityId,LastPoseStep=currentStep,LastPoseX=spawnPos.x,LastPoseY=spawnPos.y};
            hostMotherSpawns++;
            Send(DerivedEventKind.MotherSpawn,entityId,(byte)(id==20002?1:0),(byte)(Time.inFixedTimeStep?1:0),
                __instance.transform.position.x,__instance.transform.position.y,__instance.transform.eulerAngles.z,__instance.Velocity);
        }
    }

    [HarmonyPatch(typeof(Bullet),nameof(Bullet.OnRecycle))]
    private static class MotherEndProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Bullet __instance)
        {
            if(!active || !host || __instance==null) return;
            if(!hostMothers.Remove(__instance,out var mother)) return;
            hostMotherEnds++;
            var endPos=__instance.transform.position;
            if(hostMotherEndRecords.Count<16)
                hostMotherEndRecords.Add(new {id=mother.Id,lastPoseStep=mother.LastPoseStep,endStep=currentStep,
                    gap=Vector2.Distance(new Vector2(mother.LastPoseX,mother.LastPoseY),new Vector2(endPos.x,endPos.y)),
                    lastPose=new[]{mother.LastPoseX,mother.LastPoseY},end=new[]{endPos.x,endPos.y}});
            Send(DerivedEventKind.MotherEnd,mother.Id,0,0,endPos.x,endPos.y);
        }
    }

    [HarmonyPatch]
    private static class CloneSpawnProbe
    {
        private static MethodBase[] Targets()
        {
            var root=AccessTools.TypeByName("BulletPropertySubComp");
            if(root==null) return Array.Empty<MethodBase>();
            var types=new List<Type>{root};
            foreach(var type in root.Assembly.GetTypes())
                if(type.Name=="BulletPropertySubComp_1" || type.Name=="BulletPropertySubComp_2") types.Add(type);
            return types.SelectMany(type=>type.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
                .Where(method=>method.Name=="CreateSubObj")).Cast<MethodBase>().ToArray();
        }
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Prefix(object __instance,Vector2 __0)
        {
            if(!active || !host) {scanBefore=null;return;}
            scanBefore=new HashSet<int>();
            foreach(var patrol in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None))
                scanBefore.Add(patrol.GetInstanceID());
        }
        private static void Postfix(object __instance,Vector2 __0)
        {
            var seen=scanBefore;
            scanBefore=null;
            if(!active || !host || seen==null) return;
            foreach(var patrol in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None))
            {
                if(seen.Contains(patrol.GetInstanceID())) continue;
                if(!patrol.name.StartsWith("皮丝分身")) continue;
                RegisterHostDerivedPrefabs(patrol.gameObject);
                uint entityId=++nextEntityId;
                hostClones.Add(new HostClone {Id=entityId,Root=patrol.gameObject,Prefab=patrol.name,SpawnStep=currentStep});
                hostCloneSpawns++;
                byte variant=(byte)(patrol.name.Contains("蓝")?1:0);
                Send(DerivedEventKind.CloneSpawn,entityId,variant,0,patrol.transform.position.x,patrol.transform.position.y,patrol.transform.eulerAngles.z);
            }
        }
    }

    [HarmonyPatch]
    private static class LaserShootProbe
    {
        private static MethodBase[] Targets()=>
            AccessTools.TypeByName("LaserEmitter") is { } type
                ? type.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(method=>method.Name=="Shoot").Cast<MethodBase>().ToArray()
                : Array.Empty<MethodBase>();
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Postfix(object __instance,float __0)
        {
            if(!active || !host || __instance is not Component comp) return;
            var owner=comp.GetComponentInParent<Patrol>();
            if(owner==null || !owner.name.StartsWith("皮丝分身")) return;
            hostLasers.Add(new HostLaser {Id=++nextEntityId,Emitter=comp,StartStep=currentStep});
            hostLaserStarts++;
        }
    }

    [HarmonyPatch]
    private static class LaserStopProbe
    {
        private static MethodBase[] Targets()=>
            AccessTools.TypeByName("LaserEmitter") is { } type
                ? type.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(method=>method.Name=="StopShoot").Cast<MethodBase>().ToArray()
                : Array.Empty<MethodBase>();
        private static bool Prepare()=>Enabled && Targets().Length>0;
        private static IEnumerable<MethodBase> TargetMethods()=>Targets();
        private static void Prefix(object __instance)
        {
            if(!active || !host) return;
            for(int i=hostLasers.Count-1;i>=0;i--)
            {
                if(!ReferenceEquals(hostLasers[i].Emitter,__instance)) continue;
                var laser=hostLasers[i];
                hostLasers.RemoveAt(i);hostLaserEnds++;
                Send(DerivedEventKind.LaserEnd,laser.Id);
            }
        }
    }

    internal static void InitGuest(NetworkSession room,GameObject sourceBulletPrefab,GameObject? bombPrefab)
    {
        DisposePools();
        roomRef=room;
        var warnings=new List<string>();
        GameObject? motherTemplate=null,cloneTemplate=null,warningTemplate=null,bodyTemplate=null,bombTemplate=null;
        GameObject? startTemplate=null,hitTemplate=null,endTemplate=null,destroyTemplate=null;
        var clonePrefab=FindClonePrefab(sourceBulletPrefab,warnings);
        GameObject? warningPrefab=null,bodyPrefab=null,startPrefab=null,hitPrefab=null,endPrefab=null,destroyPrefab=null;
        if(clonePrefab!=null)
        {
            FindLaserPrefabs(clonePrefab,warnings,out warningPrefab,out bodyPrefab,out startPrefab,out hitPrefab,out endPrefab);
            destroyPrefab=FindDestroyPrefab(clonePrefab,warnings);
        }
        motherTemplate=BuildTemplate(room,sourceBulletPrefab,"mother",warnings);
        if(clonePrefab!=null) cloneTemplate=BuildTemplate(room,clonePrefab,"clone",warnings);
        if(warningPrefab!=null) warningTemplate=BuildTemplate(room,warningPrefab,"warning",warnings);
        if(bodyPrefab!=null) bodyTemplate=BuildTemplate(room,bodyPrefab,"body",warnings);
        if(bombPrefab!=null) bombTemplate=BuildTemplate(room,bombPrefab,"bomb",warnings);
        else warnings.Add("bombPrefabMissing");
        if(startPrefab!=null) startTemplate=BuildTemplate(room,startPrefab,"startEffect",warnings);
        if(hitPrefab!=null) hitTemplate=BuildTemplate(room,hitPrefab,"hitEffect",warnings);
        if(endPrefab!=null) endTemplate=BuildTemplate(room,endPrefab,"endEffect",warnings);
        if(destroyPrefab!=null) destroyTemplate=BuildTemplate(room,destroyPrefab,"destroyEffect",warnings);
        if(motherTemplate!=null) motherPool=new ViewPool(motherTemplate,MotherPrewarm);
        if(cloneTemplate!=null) clonePool=new ViewPool(cloneTemplate,ClonePrewarm);
        if(warningTemplate!=null) warningPool=new ViewPool(warningTemplate,LaserPrewarm);
        if(bodyTemplate!=null) bodyPool=new ViewPool(bodyTemplate,LaserPrewarm);
        if(bombTemplate!=null) bombPool=new ViewPool(bombTemplate,BombPrewarm);
        if(startTemplate!=null) startPool=new ViewPool(startTemplate,EffectPrewarm);
        if(hitTemplate!=null) hitPool=new ViewPool(hitTemplate,EffectPrewarm);
        if(endTemplate!=null) endPool=new ViewPool(endTemplate,EffectPrewarm);
        if(destroyTemplate!=null) destroyPool=new ViewPool(destroyTemplate,EffectPrewarm);
        foreach(var message in warnings) if(guestIssues.Count<16) guestIssues.Add(message);
        guestTemplates=new {
            sourceBullet=sourceBulletPrefab.name,
            clone=clonePrefab?clonePrefab.name:"null",
            warning=warningPrefab?warningPrefab.name:"null",
            body=bodyPrefab?bodyPrefab.name:"null",
            motherTemplate=motherTemplate?motherTemplate.name:"null",
            cloneTemplate=cloneTemplate?cloneTemplate.name:"null",
            warningTemplate=warningTemplate?warningTemplate.name:"null",
            bodyTemplate=bodyTemplate?bodyTemplate.name:"null",
            bomb=bombPrefab?bombPrefab.name:"null",
            bombTemplate=bombTemplate?bombTemplate.name:"null",
            startEffect=startPrefab?startPrefab.name:"null",
            startTemplate=startTemplate?startTemplate.name:"null",
            hitEffect=hitPrefab?hitPrefab.name:"null",
            hitTemplate=hitTemplate?hitTemplate.name:"null",
            endEffect=endPrefab?endPrefab.name:"null",
            endTemplate=endTemplate?endTemplate.name:"null",
            destroyEffect=destroyPrefab?destroyPrefab.name:"null",
            destroyTemplate=destroyTemplate?destroyTemplate.name:"null"
        };
    }

    private static GameObject? BuildTemplate(NetworkSession room,GameObject prefab,string label,List<string> warnings)
    {
        try
        {
            var template=room.World.PilotTemplate(prefab);
            if(template==null) {warnings.Add(label+":template_null");return null;}
            return template;
        }
        catch(Exception ex)
        {
            warnings.Add(label+":"+ex.GetType().Name+":"+ex.Message);
            return null;
        }
    }

    private static GameObject? ReadSubAsset(object? data,string property,string serializedField)
    {
        if(data==null) return null;
        if(ReadProp(data,property) is GameObject asset && asset!=null) return asset;
        if(ReadRawMember(data,serializedField) is GameObject raw && raw!=null) return raw;
        return null;
    }

    private static GameObject? FindClonePrefab(GameObject bulletPrefab,List<string> warnings)
    {
        var comps=bulletPrefab.GetComponentsInChildren<MonoBehaviour>(true);
        foreach(var comp in comps)
        {
            if(comp==null) continue;
            var name=comp.GetType().Name;
            if(name!="BulletPropertySubComp" && name!="BulletPropertySubComp_1" && name!="BulletPropertySubComp_2") continue;
            if(ReadSubAsset(ReadRawMember(comp,"data"),"SubObjAsset","subObjAsset") is { } asset) return asset;
        }
        var bullet=bulletPrefab.GetComponentInChildren<Bullet>(true);
        if(bullet!=null)
            foreach(var slot in new[]{"bulletPropertySubData","bulletPropertySubData_1","bulletPropertySubData_2"})
                if(ReadSubAsset(ReadRawMember(bullet,slot),"SubObjAsset","subObjAsset") is { } asset) return asset;
        var subComps=comps.Count(c=>c!=null && c.GetType().Name.StartsWith("BulletPropertySubComp"));
        warnings.Add("clonePrefabMissing:comps="+comps.Length+":subComps="+subComps+":bullet="+(bullet!=null));
        return null;
    }

    private static void FindLaserPrefabs(GameObject clonePrefab,List<string> warnings,
        out GameObject? warning,out GameObject? body,out GameObject? start,out GameObject? hit,out GameObject? end)
    {
        warning=null;body=null;start=null;hit=null;end=null;
        var laserType=AccessTools.TypeByName("LaserEmitter");
        if(laserType==null) {warnings.Add("laserEmitterTypeMissing");return;}
        var emitters=clonePrefab.GetComponentsInChildren(laserType,true);
        if(emitters.Length==0) {warnings.Add("cloneHasNoLaserEmitter");return;}
        var emitter=emitters[0];
        if(ReadRawMember(emitter,"aiEmitterData") is { } ai && ReadRawMember(ai,"warningLine") is GameObject aiWarning && aiWarning!=null)
            warning=aiWarning;
        if(warning==null && ReadRawMember(emitter,"_warningLinePrefab") is GameObject serializedWarning) warning=serializedWarning;
        if(ReadRawMember(emitter,"laserEmitterData") is { } data)
        {
            if(ReadRawMember(data,"durationEffect") is GameObject bodyPrefab) body=bodyPrefab;
            if(ReadRawMember(data,"startEffect") is GameObject startPrefab) start=startPrefab;
            if(ReadRawMember(data,"hitEffect") is GameObject hitPrefab) hit=hitPrefab;
            if(ReadRawMember(data,"endEffect") is GameObject endPrefab) end=endPrefab;
        }
        if(warning==null) warnings.Add("warningPrefabMissing");
        if(body==null) warnings.Add("bodyPrefabMissing");
        if(start==null) warnings.Add("startEffectPrefabMissing");
        if(hit==null) warnings.Add("hitEffectPrefabMissing");
        if(end==null) warnings.Add("endEffectPrefabMissing");
    }

    private static GameObject? FindDestroyPrefab(GameObject clonePrefab,List<string> warnings)
    {
        foreach(var patrol in clonePrefab.GetComponentsInChildren<Patrol>(true))
            if(ReadRawMember(patrol,"DestroyEffect") is GameObject effect && effect!=null) return effect;
        warnings.Add("destroyEffectPrefabMissing");
        return null;
    }

    [HarmonyPatch(typeof(AssetUtil),nameof(AssetUtil.SpawnEffectAsync))]
    private static class BombSpawnProbe
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(EnumEffect __0,Vector3 __1)
        {
            if(!active || !host || (int)__0!=7) return;
            hostBombSpawns++;
            Send(DerivedEventKind.BombEffect,++nextEntityId,0,0,__1.x,__1.y);
        }
    }

    internal static void Receive(DerivedPacket packet)
    {
        if(!Enabled || !active || host) return;
        if(packet.Epoch!=captureEpoch) return;
        guestEvents++;
        switch(packet.Kind)
        {
            case DerivedEventKind.MotherSpawn: ReceiveMotherSpawn(packet);break;
            case DerivedEventKind.MotherEnd: ReceiveMotherEnd(packet);break;
            case DerivedEventKind.MotherPose: ReceiveMotherPose(packet);break;
            case DerivedEventKind.CloneSpawn: ReceiveCloneSpawn(packet);break;
            case DerivedEventKind.CloneEnd: ReceiveCloneEnd(packet);break;
            case DerivedEventKind.LaserWarn: ReceiveLaserWarn(packet);break;
            case DerivedEventKind.LaserBody: ReceiveLaserBody(packet);break;
            case DerivedEventKind.LaserEnd: ReceiveLaserEnd(packet);break;
            case DerivedEventKind.LaserProbe when ClownpiecePatternTest.LaserTrial:
                ClownpiecePatternTest.PlaceLaserProbe(packet);
                break;
            case DerivedEventKind.BombEffect: ReceiveBombEffect(packet);break;
            case DerivedEventKind.VisualEffect: ReceiveVisualEffect(packet);break;
            default: guestUnknownEnds++;break;
        }
    }

    private static void ReceiveMotherSpawn(DerivedPacket packet)
    {
        if(guestMothers.ContainsKey(packet.EntityId)) {guestDuplicates++;return;}
        if(motherPool==null) {guestMissingTemplates++;return;}
        var root=motherPool.Get();
        float eulerZ=packet.F2;
        root.transform.SetPositionAndRotation(new Vector3(packet.F0,packet.F1,0f),Quaternion.Euler(0f,0f,eulerZ));
        root.transform.localScale=Vector3.one;
        root.SetActive(true);
        Play(root);
        float dirAngle=(eulerZ+90f)*Mathf.Deg2Rad;
        guestMothers[packet.EntityId]=new GuestMother {
            Id=packet.EntityId,Root=root,Position=new Vector2(packet.F0,packet.F1),
            Dir=new Vector2(Mathf.Cos(dirAngle),Mathf.Sin(dirAngle)),
            Speed=packet.F3,BornStep=currentStep,InFixed=(packet.Flags&1)!=0
        };
        guestMotherCreated++;guestEventMothers++;
    }

    private static void ReceiveMotherPose(DerivedPacket packet)
    {
        if(!guestMothers.TryGetValue(packet.EntityId,out var mother)) {guestUnknownEnds++;return;}
        var hostPos=new Vector2(packet.F0,packet.F1);
        float drift=Vector2.Distance(mother.Position,hostPos);
        if(drift>maxMotherPrePoseError) maxMotherPrePoseError=drift;
        motherPoseSamples++;
        mother.HasPose=true;mother.LastPosePos=hostPos;mother.LastPoseStep=packet.HostStep;
        mother.Position=hostPos;
        mother.Root.transform.position=new Vector3(hostPos.x,hostPos.y,0f);
    }

    private static void ReceiveMotherEnd(DerivedPacket packet)
    {
        if(!guestMothers.Remove(packet.EntityId,out var mother)) {guestUnknownEnds++;return;}
        var endPos=new Vector2(packet.F0,packet.F1);
        float error=Vector2.Distance(mother.Position,endPos);
        if(error>maxMotherEndPosError) maxMotherEndPosError=error;
        motherEndPosSamples++;
        if(guestMotherEndRecords.Count<16)
            guestMotherEndRecords.Add(new {id=packet.EntityId,error,lastPoseStep=mother.LastPoseStep,endHostStep=packet.HostStep,
                lastPose=new[]{mother.LastPosePos.x,mother.LastPosePos.y},end=new[]{endPos.x,endPos.y},
                guestPos=new[]{mother.Position.x,mother.Position.y},hasPose=mother.HasPose});
        motherPool?.Release(mother.Root);
        guestMotherEnded++;
    }

    private static void ReceiveCloneSpawn(DerivedPacket packet)
    {
        if(guestClones.ContainsKey(packet.EntityId)) {guestDuplicates++;return;}
        if(clonePool==null) {guestMissingTemplates++;return;}
        var root=clonePool.Get();
        root.transform.SetPositionAndRotation(new Vector3(packet.F0,packet.F1,0f),Quaternion.Euler(0f,0f,packet.F2));
        root.transform.localScale=Vector3.one;
        root.SetActive(true);
        Play(root);
        guestClones[packet.EntityId]=new GuestClone {Id=packet.EntityId,Root=root};
        guestCloneCreated++;guestEventClones++;
    }

    private static void ReceiveCloneEnd(DerivedPacket packet)
    {
        if(!guestClones.Remove(packet.EntityId,out var clone)) {guestUnknownEnds++;return;}
        clonePool?.Release(clone.Root);
        guestCloneEnded++;
    }

    private static void ReceiveLaserWarn(DerivedPacket packet)
    {
        if(!guestLasers.TryGetValue(packet.EntityId,out var laser))
        {
            laser=new GuestLaser {Id=packet.EntityId};
            guestLasers[packet.EntityId]=laser;
            guestEventLasers++;
        }
        if(laser.Warning!=null) return;
        if(warningPool==null) {guestMissingTemplates++;return;}
        var root=warningPool.Get();
        root.transform.SetPositionAndRotation(new Vector3(packet.F0,packet.F1,0f),Quaternion.Euler(0f,0f,packet.F2));
        root.transform.localScale=Vector3.one;
        root.SetActive(true);
        Play(root);
        laser.Warning=root;guestWarnCreated++;
    }

    internal static GameObject ReceiveTrialBeam(DerivedPacket packet)
    {
        ReceiveLaserBody(packet);
        return guestLasers[packet.EntityId].Body!;
    }

    private static void ReceiveLaserBody(DerivedPacket packet)
    {
        if(!guestLasers.TryGetValue(packet.EntityId,out var laser))
        {
            laser=new GuestLaser {Id=packet.EntityId};
            guestLasers[packet.EntityId]=laser;
            guestEventLasers++;
        }
        if(laser.Body!=null) return;
        if(bodyPool==null) {guestMissingTemplates++;return;}
        var root=bodyPool.Get();
        root.transform.SetPositionAndRotation(new Vector3(packet.F0,packet.F1,0f),Quaternion.Euler(0f,0f,packet.F2));
        root.transform.localScale=Vector3.one;
        root.SetActive(true);
        Play(root);
        laser.Body=root;guestBodyCreated++;
        if(laser.Warning!=null) {warningPool?.Release(laser.Warning);laser.Warning=null;}
    }

    internal static void ReceiveLaserEnd(DerivedPacket packet)
    {
        if(!guestLasers.Remove(packet.EntityId,out var laser)) {guestUnknownEnds++;return;}
        if(laser.Warning!=null) warningPool?.Release(laser.Warning);
        if(laser.Body!=null) bodyPool?.Release(laser.Body);
        guestLaserEnded++;
    }

    private static void ReceiveBombEffect(DerivedPacket packet)
    {
        if(!guestBombIds.Add(packet.EntityId)) {guestDuplicates++;return;}
        if(bombPool==null) {guestMissingTemplates++;return;}
        var root=bombPool.Get();
        root.transform.SetPositionAndRotation(new Vector3(packet.F0,packet.F1,0f),Quaternion.identity);
        root.transform.localScale=Vector3.one;
        root.SetActive(true);
        Play(root);
        guestBombs[packet.EntityId]=new GuestBomb {Id=packet.EntityId,Root=root,ReleaseAt=Time.realtimeSinceStartup+BombLifeSeconds};
        guestBombCreated++;
    }

    private static void ReceiveVisualEffect(DerivedPacket packet)
    {
        if(!guestEffectIds.Add(packet.EntityId)) {guestDuplicates++;return;}
        int variant=packet.Variant;
        if(variant<0 || variant>=guestVisualEffectCreated.Length) {guestUnknownEnds++;return;}
        var pool=variant switch {0=>startPool,1=>hitPool,2=>endPool,3=>destroyPool,_=>null};
        if(pool==null) {guestMissingTemplates++;return;}
        var root=pool.Get();
        root.transform.SetPositionAndRotation(new Vector3(packet.F0,packet.F1,0f),Quaternion.Euler(0f,0f,packet.F2));
        root.transform.localScale=Vector3.one;
        root.SetActive(true);
        Play(root);
        float lifetime=packet.F3>0.02f?packet.F3:0.02f;
        guestEffects[packet.EntityId]=new GuestEffect {Id=packet.EntityId,Root=root,Pool=pool,ReleaseAt=Time.realtimeSinceStartup+lifetime};
        guestEffectCreated++;guestVisualEffectCreated[variant]++;
    }

    private static void Play(GameObject root)
    {
        foreach(var p in root.GetComponentsInChildren<ParticleSystem>(true)) p.Play(false);
    }

    internal static object? HostReport()=>!Enabled || !host ? null : new {
        sourceBulletId=SourceBulletId,
        motherSpawns=hostMotherSpawns,motherEnds=hostMotherEnds,motherPoses=hostMotherPoses,motherActive=hostMothers.Count,
        motherEndRecords=hostMotherEndRecords.ToArray(),
        cloneSpawns=hostCloneSpawns,cloneEnds=hostCloneEnds,cloneActive=hostClones.Count,
        laserStarts=hostLaserStarts,laserWarnings=hostWarnSent,laserBodies=hostBodySent,laserEnds=hostLaserEnds,laserActive=hostLasers.Count,
        bombSpawns=hostBombSpawns,
        visualEffectSpawns=sumHostVisualEffects(),visualEffects=hostVisualEffectSpawns,
        visualVariants=hostVisualVariants.ToDictionary(p=>p.Key,p=>p.Value),
        suppressedBullets,suppressedClones,suppressedLaserVisuals,suppressedBombs,suppressedVisualEffects
    };

    internal static object? GuestReport()=>!Enabled || host ? null : new {
        sourceBulletId=SourceBulletId,
        events=guestEvents,duplicates=guestDuplicates,unknownEnds=guestUnknownEnds,missingTemplates=guestMissingTemplates,
        eventMothers=guestEventMothers,eventClones=guestEventClones,eventLasers=guestEventLasers,
        motherCreated=guestMotherCreated,motherEnded=guestMotherEnded,motherActive=guestMothers.Count,
        maxMotherEndPosError,motherEndPosSamples,maxMotherPrePoseError,motherPoseSamples,
        motherEndRecords=guestMotherEndRecords.ToArray(),
        cloneCreated=guestCloneCreated,cloneEnded=guestCloneEnded,cloneActive=guestClones.Count,
        warningCreated=guestWarnCreated,bodyCreated=guestBodyCreated,laserEnded=guestLaserEnded,
        laserActive=guestLasers.Count,
        bombCreated=guestBombCreated,bombEnded=guestBombEnded,bombActive=guestBombs.Count,
        effectCreated=guestEffectCreated,effectEnded=guestEffectEnded,effectActive=guestEffects.Count,
        effectCreatedByKind=guestVisualEffectCreated,
        activeAtStop=ActiveGuestCount,
        accountingExact=guestMotherCreated==guestMotherEnded+guestMothers.Count &&
            guestCloneCreated==guestCloneEnded+guestClones.Count &&
            guestBombCreated==guestBombEnded+guestBombs.Count &&
            guestEffectCreated==guestEffectEnded+guestEffects.Count,
        templates=guestTemplates,
        issues=guestIssues.ToArray(),
        pools=new {mother=motherPool?.Report,clone=clonePool?.Report,warning=warningPool?.Report,body=bodyPool?.Report,bomb=bombPool?.Report,
            startEffect=startPool?.Report,hitEffect=hitPool?.Report,endEffect=endPool?.Report,destroyEffect=destroyPool?.Report}
    };

    private static object? ReadRawMember(object? obj,string name)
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

    private static object? ReadProp(object? obj,string name)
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
}
#endif
