using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using LiteNetLib.Utils;
using Spine.Unity;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using Object=UnityEngine.Object;
using Pose=THOIFNet.RenderPose;
using Stopwatch=System.Diagnostics.Stopwatch;

namespace THOIFNet;

internal sealed class WorldReplication
{
    // The host has already spawned this entity; only the guest's copy is missing because the hazard
    // prefab asset has not been loaded yet, which is a timing condition and therefore retryable. Every
    // other failure here is a prefab/protocol layout defect and must reach the caller unchanged instead
    // of being retried as if waiting longer could fix it. Deliberately not an InvalidDataException:
    // NetworkSession treats that type as a malformed packet and disconnects the peer.
    private sealed class PrefabNotReadyException : Exception
    {
        internal PrefabNotReadyException(string message):base(message) {}
    }
    private static class NativePrefabCache
    {
        internal static readonly HarmonyLib.AccessTools.FieldRef<AssetManager,List<AsyncOperationHandle>> Handles=
            HarmonyLib.AccessTools.FieldRefAccess<AssetManager,List<AsyncOperationHandle>>("_managedHandles");
    }
    private sealed class VisualNode
    {
        internal readonly Renderer Renderer;
        internal readonly Transform Transform;
        internal readonly GameObject Object;
        internal readonly SpriteRenderer? Sprite;
        internal readonly SkeletonAnimation? Rig;
        internal readonly ParticleSystem? Particle;
        internal readonly ParticleSystem.MinMaxCurve ParticleSize;
        internal readonly float ParticleSpeed;
        internal float AppliedParticleRate=1;
        internal readonly bool Local;
        internal Transform? CampOutline;
        internal bool Applied,Missing;
        internal Pose Last;
        internal bool ParentDriven;
        internal bool BeamDriven;
        internal VisualNode? ParentNode;
        internal int TransformFrame=-1;
        internal byte AppliedParticles=255;
        internal float PresentedTime,LastRigTime=-1;
        internal bool RigCulled;
        internal ushort RigAnimation;
        internal bool RigLoop;
        internal float RigFrame;
        internal Color RigColor;
        internal readonly MaterialPropertyBlock? AlphaBlock;
#if THOIFNET_TEST
        internal readonly Material? CaptureMaterial;
        internal bool DemoProjectile,TrailEmitting;
#endif
        internal Sprite? SpriteAsset;
        internal string SpriteName="",AppliedSprite="";
        internal uint SpriteRevision;
        internal ushort LastLocomotion;internal float LocomotionTime;
        internal readonly SkeletonAnimationIndex Animations;
        internal bool FirstMesh=true;
        internal Spine.Bone? FireHand,FireHead;
        internal Spine.Bone? Turret;
        internal bool FireAimApplied;
        internal bool FireCircleNode;
        internal VisualNode(Renderer renderer,bool local=false,ReplicaCreationProfile? profile=null)
        {
            Local=local;
            Renderer=renderer;Transform=renderer.transform;Object=renderer.gameObject;Sprite=renderer as SpriteRenderer;Rig=renderer.GetComponent<SkeletonAnimation>();Particle=renderer.GetComponent<ParticleSystem>();
            if(Particle!=null) {ParticleSize=Particle.main.startSize;ParticleSpeed=Particle.main.simulationSpeed;}
            if(Rig!=null && !Rig.skeletonDataAsset) Rig=null;
            if(Rig!=null)
            {
                var started=profile!=null?Stopwatch.GetTimestamp():0;
                Rig.Initialize(false);
                profile?.Stage(ReplicaCreationStage.SpineInit,Stopwatch.GetTimestamp()-started);
                if(Rig.Skeleton==null) Rig=null;
            }
            Animations=SkeletonAnimationIndex.For(Rig!=null?Rig.Skeleton.Data:null);
            if(Sprite==null && Rig==null)
            {
                var material=renderer.sharedMaterial;
#if THOIFNET_TEST
                CaptureMaterial=material;
#endif
                if(material!=null && material.HasProperty(MainAlpha)) AlphaBlock=new MaterialPropertyBlock();
            }
            SpriteAsset=Sprite!=null?Sprite.sprite:null;SpriteName=SpriteAsset!=null?SpriteAsset.name:"";
        }
        internal void BeforeApply(ISkeletonAnimation skeleton)
        {
            var track=Rig!.AnimationState.GetCurrent(0);
            if(track!=null) track.TrackTime=PresentedTime;
        }
    }
    private sealed class Entity
    {
        internal bool Presented,MeasuredVisible;
        internal float SpawnDecodedAt;
        internal Renderer? CampPlayerRenderer;
        internal uint Id;
        internal EntityKind Kind;
        internal GameObject Root=null!;
        internal VisualNode[] Nodes=Array.Empty<VisualNode>();
        internal Pose[] Description=Array.Empty<Pose>();
        internal (EntityKind Kind,int Variant,string Key) PoolKey;
        internal int Variant;
        internal SnapshotPose[] Baseline=Array.Empty<SnapshotPose>();
        internal PoseBuffer[] Buffers=Array.Empty<PoseBuffer>();
        internal SpriteTimeline[] Sprites=Array.Empty<SpriteTimeline>();
        internal uint[] Ticks=Array.Empty<uint>();
        internal float BirthTime,DeathTime=float.PositiveInfinity;
        internal string Key="";
        internal bool Attached;
        internal LinkedListNode<Entity>? RegularLink;
        internal bool FlightTrail;
        internal bool MovementTrail;
        // The trail moves rigidly with either a leaf sprite or twelve particle renderers.
        internal bool LeafSprite=>Baseline.Length==2 && Variant is 60001 or 60003 or 60005;
        internal bool Maple=>Kind==EntityKind.Bullet && (LeafSprite || Variant==60003 && Baseline.Length==13);
        internal byte LifecycleChannel=>Maple?Protocol.MapleChannel(Id):Protocol.WorldChannel;
        internal int PoseCount=>Maple?1:Baseline.Length;
        internal bool Wind;
        internal bool HighRate=>Critical || Maple || Wind;

        internal void BindVisual()
        {
            FlightTrail=Kind==EntityKind.BattleVisual && BattleVisuals.FlightTrail(Key);
            // Sample attached speed lines with their player at 60 Hz. Only
            // native flight trails use the separate detach-and-drain path.
            MovementTrail=FlightTrail || Kind==EntityKind.BattleVisual && Attached && BattleVisuals.CampSprint(Key);
            Wind=Kind==EntityKind.BattleVisual && BattleVisuals.Source(Key).EndsWith("[风墙气流_无双风声]",StringComparison.Ordinal);
        }
        internal float DetachTime=float.PositiveInfinity;
        internal bool Draining;
        internal PlayerBeamView? Beam;
        internal PoseBuffer[] BeamBuffers=Array.Empty<PoseBuffer>();
        internal uint[] BeamTicks=Array.Empty<uint>();
        internal float QueuedAt;
        // Retry bookkeeping for a creation that failed because an asset was not loaded yet. Both are
        // reset on pooled reuse so a recycled entity starts with a full budget for its new life.
        internal float RetryAt;
        internal int CreationAttempts;
        internal int PlayerFacingNode=-1;
        internal PlayerShoot.ShootData FireSettings;
        internal Transform? FireCircle;
        internal (VisualNode Node,Vector3 Position,Quaternion Rotation,Vector3 Scale)[] FireMuzzle=
            Array.Empty<(VisualNode,Vector3,Quaternion,Vector3)>();
        internal Quaternion FireCircleRotation;
        internal bool FireCircleApplied;
        internal bool BeamWasActive;
        internal byte[] QuietFrames=Array.Empty<byte>();
        internal ReplicaCreationProfile Profile=null!;
        internal long ResourceStarted;
        internal bool Prebuilt,RetryIdle;
        internal int PoolNodes=>Nodes.Length+BeamBuffers.Length;
#if THOIFNET_TEST
        internal uint SpawnEpoch;
#endif

        internal bool Critical=>PoseBuffer.IsCritical(Kind,Beam?.Count??BeamBuffers.Length,MovementTrail);

        internal void CountPoseSlots(ref PoseSlotCounts counts)
        {
            bool critical=Critical;
            foreach(var buffer in Buffers) counts.Record(critical,buffer.Capacity);
            foreach(var buffer in BeamBuffers) counts.Record(true,buffer.Capacity);
        }
    }
    private static readonly int MainAlpha=Shader.PropertyToID("_MainAlpha");
    private readonly NetworkSession session;
    private readonly HashSet<GameObject> pending=new HashSet<GameObject>();
    private readonly List<int> removals=new List<int>();
    private readonly ReplicaPoolBudget<(EntityKind,int,string),Entity> pool=new(432,1536,64,128,16,24);
    private readonly Dictionary<(EntityKind,int,string),GameObject> prefabs=new();
    private readonly Dictionary<string,AsyncOperationHandle<GameObject>> prefabLoads=new(StringComparer.Ordinal);
    private readonly Dictionary<GameObject,(GameObject Root,int Generation,int Scene)> visualTemplates=new();
    private readonly HashSet<GameObject> retryTemplates=new();
    private ReplicaSceneLifetime replicaLifetime;
    private readonly Dictionary<GameObject,(Renderer Renderer,int Index,(int Child,int Siblings)[] Path)[]> prefabNodes=new();
#if THOIFNET_TEST
    // Aya's dense-stage P99 regressed with reuse enabled. Keep the candidate available for A/B.
    private ConditionalWeakTable<GameObject,Entity> projectileMetadata=new();
    private static readonly bool reuseProjectileMetadata=Environment.GetEnvironmentVariable("THOIFNET_B01")=="1";
    private int reusedProjectileMetadata;
    internal object ProjectileMetadataAudit=>new {Enabled=reuseProjectileMetadata,Reused=reusedProjectileMetadata};
#endif
    private readonly List<Renderer> rendererBuffer=new();
    private readonly Dictionary<Renderer,VisualNode> nodesByRenderer=new();
    private readonly Dictionary<GameObject,(string Key,EntityKind Kind,int Variant)> equipmentSpawns=new Dictionary<GameObject,(string,EntityKind,int)>();
    internal void SpawnEquipment(GameObject root,string key) {equipmentSpawns[root]=(key,EntityKind.Equipment,ActorContexts.Resolve(root.transform)?.Id??0);}
    internal void SpawnBattleVisual(GameObject root,string key,int actor,bool beforeNativeStart=false) {if(beforeNativeStart) Track(root,EntityKind.BattleVisual,actor,key);else equipmentSpawns[root]=(key,EntityKind.BattleVisual,actor);}
    private bool scanned;
    private float nextHud,nextEnvironment;
    private readonly Dictionary<int,Entity> native=new Dictionary<int,Entity>();
    private readonly HashSet<Entity> criticalEntities=new(),beamEntities=new();
    private readonly List<Entity> attachedEntities=new();
    private readonly LinkedList<Entity> regularEntities=new();
    private readonly Dictionary<uint,Entity> replicas=new Dictionary<uint,Entity>();
    private readonly NetDataWriter packet=new NetDataWriter(), nodePacket=new NetDataWriter();
    private readonly Dictionary<string,Sprite> sprites=new Dictionary<string,Sprite>(StringComparer.Ordinal);
    // Reported once each, so a prefab mismatch cannot flood the log every frame.
    private readonly HashSet<string> missingSprites=new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string,(GameObject Prefab,AsyncOperationHandle? Load)> hazardPrefabs=new(StringComparer.Ordinal);
    private bool sceneHazardsRegistered;
    private float nextHazardRefresh;
    private readonly Dictionary<string,int> effectIds=new Dictionary<string,int>(StringComparer.Ordinal);
    private GameObject? replicaRoot;
    private GameObject? templateRoot;
    private uint nextId, tick;
    private float nextSnapshot,nextCritical;
    private int earlyStateFrame=-1;
    private static readonly Quaternion playerTurn=Quaternion.Euler(0,180,0);
    private uint packetSequence;
    private readonly Queue<uint> creation=new(), priorityCreation=new();
    private readonly Queue<(uint Id,float Stamp,int Frame)> despawnHints=new();
    private readonly List<uint> retired=new List<uint>();
    private readonly PoseBuffer cameraBuffer=new PoseBuffer(PoseHistory.CriticalCapacity);
    private readonly PoseBuffer shakeBuffer=new PoseBuffer(PoseHistory.CriticalCapacity);
    private Vector3 presentedCameraPosition;
    private Vector3 cameraBasis,cameraShake;
    private float cameraSize,cameraHalfWidth,campCameraOffset;
    private bool cameraPrepared,personalCamera;
    private BattleFocus battleFocus;
    private BattleCamera battleCamera;
    private Vector3 shotOffset;
    private float nativeCameraSize;
    internal Vector2? LocalBossCenter { get; private set; }
    internal readonly float[] Health=new float[2], MaxHealth=new float[2];
    internal readonly bool[] Dead=new bool[2];
    internal readonly int[] Levels=new int[2];
    internal readonly float[] Energy=new float[2],MaxEnergy=new float[2],Cooldown=new float[2];
    internal readonly bool[] SkillReady=new bool[2];
    internal int BossStage,BossStageCount;
    internal float BossHealth, BossMaxHealth;
    internal Vector3 BossPosition;
    internal int EntityCount=>session.Host?native.Count:replicas.Count;
    internal readonly BattleHud Hud=new BattleHud();
#if THOIFNET_TEST
    internal string FactoryTurrets()
    {
        IEnumerable<Entity> entities = session.Host ? native.Values : replicas.Values;
        var samples = new List<string>();
        foreach (var entity in entities)
        {
            if (!entity.Root || entity.Kind is not (EntityKind.BattleVisual or EntityKind.Hazard)) continue;
            foreach (var node in entity.Nodes)
            {
                if (node.Turret == null || !node.Renderer || !InCamera(node.Renderer)) continue;
                float current = node.Turret.Rotation;
                if (!session.Host && (node.Last.TurretAngle is not float angle || Mathf.Abs(Mathf.DeltaAngle(angle, current)) > .01f)) continue;
                samples.Add($"{entity.Id}:{current:F2}");
            }
        }
        return string.Join(" ", samples);
    }
    internal GameObject? ReplicaAuditRoot=>replicaRoot;
    internal long ReplicaAuditRetryHits=>retryTemplateHits;
    internal bool ReplicaAuditReleased=>replicaRoot==null && templateRoot==null && visualTemplates.Count==0 &&
        prefabLoads.Count==0 && replicas.Count==0 && pool.Idle==0 && pool.Deferred==0 && CreationQueueLength==0;
    internal bool ReplicaAuditOnlyCurrentEpoch=>replicas.Values.All(e=>e.SpawnEpoch==session.Epoch) &&
        pool.IdleReplicas().All(e=>e.Prebuilt || e.SpawnEpoch==session.Epoch || e.RetryIdle && e.Id==0 && !e.Root.activeSelf &&
            e.Buffers.All(buffer=>!buffer.Ready) &&
            e.Root.GetComponentsInChildren<ParticleSystem>(true).All(particle=>particle.particleCount==0) &&
            e.Root.GetComponentsInChildren<TrailRenderer>(true).All(trail=>trail.positionCount==0)) &&
        pool.DeferredReplicas().All(e=>e.Prebuilt || e.SpawnEpoch==session.Epoch);
    internal long ReplicaAuditCapacityMismatches=>capacityMismatches;
    internal object ReplicaAudit=>new {session.Epoch,Pool=PoolReport,Creation=CreationReport,Render=RenderReport};
    internal int[] VisibleCampOutlines => replicas.Values.Where(e=>e.Kind==EntityKind.CampObject &&
        e.Nodes.Any(n=>n.CampOutline is not null && n.Renderer.enabled && n.Object.activeInHierarchy))
        .Select(e=>e.Variant).ToArray();
    internal bool VisibleCampNpc => replicas.Values.Any(e=>e.Kind==EntityKind.CampObject && e.Nodes.Any(n=>n.Rig && n.Renderer.enabled && n.Renderer.gameObject.activeInHierarchy));
    internal object[] CampStationAnimations()
    {
        IEnumerable<Entity> entities=session.Host?native.Values:replicas.Values;
        return entities.Where(e=>e.Kind==EntityKind.CampObject && HeroTrade.Supported(e.Variant))
            .SelectMany(e=>e.Nodes.Where(n=>!n.Missing && n.CampOutline==null && n.Rig && n.Renderer.enabled && n.Object.activeInHierarchy)
                .Select(n=>(object)new { id=e.Variant, clip=n.Rig!.AnimationState.GetCurrent(0)?.Animation?.Name }))
            .ToArray();
    }
    internal Renderer? ReviveAuditRig=>replicas.Values
        .FirstOrDefault(e=>e.Kind==EntityKind.Player && e.Variant==2) is {PlayerFacingNode:>=0} player
        ?player.Nodes[player.PlayerFacingNode].Renderer:null;
#endif
    internal int ReceivedSnapshots;
    internal int ReceivedHazards;
    internal int CreatedReplicas,ReusedReplicas,InitialScans;
    internal int CreationQueueLength=>creation.Count+priorityCreation.Count;
    // First column is Camera. Remaining columns follow EntityKind.
    private readonly RenderMetrics[,] renderMetrics=new RenderMetrics[2,(int)EntityKind.HeroEncounter+1];
    private readonly Dictionary<(EntityKind,int,string),ReplicaCreationProfile> creationProfiles=new();
    private readonly ReplicaCreationProfile otherCreation=new("Other");
    internal object? CreationReport=>session.Host?null:new {
        Scope="Main-thread jobs over 16.7 ms: resource lookup, template build, instance build, or first activation and first Spine meshes per replica per frame. Resource wait is elapsed time until readiness is observed. Warm jobs are counted separately.",
        Over16_7Ms=creationProfiles.Values.Sum(p=>p.LongTasks)+otherCreation.LongTasks,
        PrefabLimit=256,Untracked=otherCreation.Report,
        Hotspots=creationProfiles.Values.OrderByDescending(p=>p.TotalTicks).Take(12).Select(p=>p.Report).ToArray(),
        Prefabs=creationProfiles.Values.Select(p=>p.Report).ToArray()};

    private ReplicaCreationProfile Profile((EntityKind Kind,int Variant,string Key) key)
    {
        if(creationProfiles.TryGetValue(key,out var profile)) return profile;
        if(creationProfiles.Count==256) return otherCreation;
        profile=new ReplicaCreationProfile($"{key.Kind}/{key.Variant}/{key.Key}");
        creationProfiles.Add(key,profile);
        return profile;
    }
    private long poolHits,poolMisses,coldReplicas,prebuiltReplicas,prebuiltHits,evictionsDestroyed,evictionsCleared;
    private int peakActive,peakActiveNodes;
    private long destroyMaxTicks;
    private int destroyMaxNodes;
    private long retryIdleRetained,retryIdleHits;
    private long retryClears,fullClears,templatesRetained,retryTemplateHits,templatesReleased,epochInstancesCleared,stalePrewarms;
    private int capacityMismatches;
    internal object? RenderReport=>session.Host?null:new {
        Scope="Guest renderer node, beam control, camera and actor-anchor presentation samples by snapshot stream. Underflow includes empty or newer-than-latest playback. FrozenMs is playback time past the extrapolation limit at each sample. StateAge and birth-to-visible use the estimated host clock. Visibility is the first enabled, active, nontransparent renderer with an available sprite if required; camera and anchors have no spawn. Critical spawn P95 uses 0.25 ms bins with overflow at 256 ms.",
        Groups=Enumerable.Range(0,2).SelectMany(stream=>Enumerable.Range(0,renderMetrics.GetLength(1))
            .Select(kind=>new {Stream=stream==1?"Critical":"Ordinary",Entity=kind==0?"Camera":((EntityKind)kind).ToString(),Metrics=renderMetrics[stream,kind].Report})).ToArray()};
    private (int Active,int Idle,int ActiveNodes,int IdleNodes,int Pending) PoolCounts()
    {
        int active=0,activeNodes=0,pending=0;
        foreach(var entity in replicas.Values)
        {
            if(entity.Root==null) {pending++;continue;}
            active++;activeNodes+=entity.Nodes.Length+entity.BeamBuffers.Length;
        }
        return (active,pool.Idle,activeNodes,pool.Nodes,pending);
    }

    internal void ObservePool()
    {
        if(session.Host) return;
        var counts=PoolCounts();
        peakActive=Math.Max(peakActive,counts.Active);
        peakActiveNodes=Math.Max(peakActiveNodes,counts.ActiveNodes);
    }

    internal object? PoolReport
    {
        get
        {
            if(session.Host) return null;
            ObservePool();
            var counts=PoolCounts();
            PoseSlotCounts activeSlots=default,idleSlots=default;
            foreach(var entity in replicas.Values)
                if(entity.Root!=null) entity.CountPoseSlots(ref activeSlots);
            foreach(var entity in pool.IdleReplicas()) entity.CountPoseSlots(ref idleSlots);
            return new {Hits=poolHits,ColdMisses=poolMisses,ColdCreated=coldReplicas,counts.Active,counts.Idle,
                counts.ActiveNodes,counts.IdleNodes,counts.Pending,Templates=visualTemplates.Count,
                PeakActive=peakActive,PeakIdle=pool.PeakIdle,PeakActiveNodes=peakActiveNodes,PeakIdleNodes=pool.PeakNodes,
                Prebuilt=prebuiltReplicas,PrebuiltHits=prebuiltHits,pool.Evictions,EvictionsDestroyed=evictionsDestroyed,EvictionsCleared=evictionsCleared,
                DestroyMaxMs=destroyMaxTicks*1000d/Stopwatch.Frequency,DestroyMaxNodes=destroyMaxNodes,
                DeferredDestroy=pool.Deferred,pool.DeferredNodes,pool.PeakDeferred,pool.PeakResident,pool.PeakResidentNodes,
                Budget=new {pool.InstanceLimit,pool.NodeLimit,pool.DestroyBatch,pool.PeakPerPrefab,
                    Ordinary=pool.PrefabLimit(ReplicaPoolPriority.Ordinary),Frequent=pool.PrefabLimit(ReplicaPoolPriority.Frequent),
                    Critical=pool.PrefabLimit(ReplicaPoolPriority.Critical)},
                TemplatesLifecycle=new {RetryIdleRetained=retryIdleRetained,RetryIdleHits=retryIdleHits,RetryClears=retryClears,FullClears=fullClears,Retained=templatesRetained,
                    RetryHits=retryTemplateHits,Released=templatesReleased,EpochInstancesCleared=epochInstancesCleared,
                    StalePrewarms=stalePrewarms,PrefabLoads=prefabLoads.Count},
                CapacityMismatches=capacityMismatches,
                PoseSlots=new {Active=activeSlots.Report,Idle=idleSlots.Report,
                    CameraAndAnchors=new {Camera=cameraBuffer.Capacity,Shake=shakeBuffer.Capacity,
                        Actor1=actorAnchors[0].Capacity,Actor2=actorAnchors[1].Capacity}}};
        }
    }

    private static int RenderStream(Entity entity)=>entity.HighRate?1:0;

    private Vector3 predictionOffset;
    internal object BeamDiagnostics=>(session.Host?(IEnumerable<Entity>)native.Values:replicas.Values).Where(e=>e.Root!=null && e.Beam!=null).Select(e=>new {e.Id,e.Variant,e.Key,e.Attached,Controls=e.Beam!.Report(session.Host?null:e.BeamBuffers,session.Timing.RenderTime,e.Variant==2 && (e.Kind==EntityKind.Player || e.Attached && session.Timing.RenderTime<e.DetachTime)?predictionOffset:Vector3.zero,e.Variant>0?Reference(e.Variant,session.Timing.RenderTime):Vector3.zero)}).ToArray();
    internal object EmitterDiagnostics=>(session.Host?(IEnumerable<Entity>)native.Values:replicas.Values).Where(e=>e.Root!=null && e.Kind==EntityKind.BattleVisual && BattleVisuals.Source(e.Key).Contains("subObjAsset [")).Select(e=>new {e.Id,Source=BattleVisuals.Source(e.Key),Nodes=e.Nodes.Select((n,i)=>new {n.Renderer.name,n.Local,n.ParentDriven,n.Applied,Actual=n.Transform.position.ToString("F5"),Scale=n.Transform.lossyScale.ToString("F5"),Expected=session.Host?Capture(n).Position.ToString("F5"):e.Buffers[i].Sample(session.Timing.RenderTime).Position.ToString("F5"),PositionError=session.Host?0:Vector3.Distance(n.Transform.position,e.Buffers[i].Sample(session.Timing.RenderTime).Position),n.Last.Active,n.Last.Visible,Hierarchy=string.Join("/",n.Transform.GetComponentsInParent<Transform>(true).AsEnumerable().Reverse().Select(t=>t.name)),Space=n.Particle!=null?n.Particle.main.simulationSpace.ToString():""}).ToArray()}).ToArray();
#if THOIFNET_TEST
    internal IEnumerable<(uint Id, string Name, GameObject Root)> EffectAudit =>
        (session.Host ? (IEnumerable<Entity>)native.Values : replicas.Values)
        .Where(e => e.Root && e.Kind is EntityKind.BattleVisual or EntityKind.Hazard or EntityKind.Boss)
        .Select(e => (e.Id, e.Kind == EntityKind.BattleVisual ? BattleVisuals.Prefab(e.Key).name : e.Key, e.Root!));

    internal IEnumerable<(uint Id,int Actor,string Source,bool Attached,bool Draining,Renderer[] Nodes)> VisualAudit =>
        (session.Host?(IEnumerable<Entity>)native.Values:replicas.Values).Where(e=>e.Root!=null && e.Kind==EntityKind.BattleVisual)
        .Select(e=>(e.Id,e.Variant,BattleVisuals.Source(e.Key),e.Attached && (session.Host || session.Timing.RenderTime<e.DetachTime),
            e.Draining && (session.Host || session.Timing.RenderTime>=e.DetachTime),e.Nodes.Select(n=>n.Renderer).Where(r=>r!=null).ToArray()));
#endif
    internal object CameraDiagnostics=>new {lastFrame,ReceivedSnapshots,bufferMs=session.Timing.BufferSeconds*1000,ageMs=session.Timing.SnapshotAge*1000};
    internal float CameraError=>Vector3.Distance(Camera.main.transform.position,presentedCameraPosition);
    private uint lastFrame;
    private float sampleTime;
    private readonly PoseBuffer[] actorAnchors={new PoseBuffer(PoseHistory.CriticalCapacity),new PoseBuffer(PoseHistory.CriticalCapacity)};
    internal readonly (int Direction,bool Dead,bool Movable)[] BeamActorStatus=new (int,bool,bool)[2];
    internal Vector3 Reference(int actor,float time)=>actorAnchors[actor-1].Ready?actorAnchors[actor-1].Sample(time).Position:Vector3.zero;

    internal WorldReplication(NetworkSession session) { this.session=session; }
#if THOIFNET_TEST
    internal bool FireStartupVisualActive=>replicas.Values.Any(entity=>entity.FireCircleApplied ||
        entity.PlayerFacingNode>=0 && entity.Nodes[entity.PlayerFacingNode].FireAimApplied);
#endif

    internal void SendMovementStateEarly()
    {
        var now=Time.realtimeSinceStartup;
        if(now<nextCritical || earlyStateFrame==Time.frameCount) return;
        earlyStateFrame=Time.frameCount;
        nextCritical=Protocol.NextTick(nextCritical,now,1f/60);
        session.SendPlayerState(now);
        session.FlushLatencySensitive();
    }

#if THOIFNET_TEST
    internal int RegisteredFireballs,IceRegistrations,SuppressedBullet50Count,OldBullet50SpawnCount;
    internal sealed class TrafficBreakdownEntry
    {
        internal long SpawnBytes,SnapshotNodeBytes;
        internal int SpawnCount,DespawnCount,SnapshotNodes;
        internal EntityKind Kind;
        internal int Variant;
        internal string Key="";
    }
    internal readonly Dictionary<string,TrafficBreakdownEntry> TrafficBreakdown=new();
    private readonly Dictionary<int,string> effectNames=new();
    private static string TrafficKey(EntityKind kind,int variant,string key)=>kind switch
    {
        EntityKind.Bullet=>"Bullet#"+variant,
        EntityKind.Hazard=>"Hazard:"+key,
        EntityKind.Boss=>"Boss:"+key,
        EntityKind.Effect=>"Effect#"+variant+(string.IsNullOrEmpty(key)?"":"."+key),
        EntityKind.Player=>"Player#"+variant,
        _=>kind+(string.IsNullOrEmpty(key)?"":"."+key)+(variant!=0?"#"+variant:"")
    };
    private string TrafficLabel(EntityKind kind,int variant,string key)=>kind switch
    {
        EntityKind.BattleVisual=>BattleVisuals.SourcePath(key),
        EntityKind.Effect=>effectNames.TryGetValue(variant,out var name)?name:"",
        EntityKind.Bullet=>Enum.GetName(typeof(EnumBullet),variant)??variant.ToString(),
        EntityKind.Hazard=>key,
        EntityKind.Boss=>key,
        _=>""
    };
    private TrafficBreakdownEntry TrafficFor(EntityKind kind,int variant,string key)
    {
        var trafficKey=TrafficKey(kind,variant,key);
        if(!TrafficBreakdown.TryGetValue(trafficKey,out var entry)) TrafficBreakdown[trafficKey]=entry=new TrafficBreakdownEntry {Kind=kind,Variant=variant,Key=key};
        return entry;
    }
    internal object TrafficBreakdownReport()=>TrafficBreakdown.OrderBy(p=>p.Key).ToDictionary(p=>p.Key,p=>new {
        label=TrafficLabel(p.Value.Kind,p.Value.Variant,p.Value.Key),
        p.Value.SpawnCount,p.Value.SpawnBytes,p.Value.DespawnCount,p.Value.SnapshotNodes,p.Value.SnapshotNodeBytes
    });
    internal (bool Boss,bool Later) ObserveCoexistence(Camera camera,HashSet<uint> visible)
    {
        bool boss=false,later=false;
        foreach(var e in replicas.Values)
        {
            if(!e.MeasuredVisible || !e.Root || !e.Root.activeInHierarchy) continue;
            if(e.Kind==EntityKind.Boss)
                boss=e.Nodes.Any(n=>n.Renderer && n.Renderer.enabled && n.Renderer.isVisible && InView(camera,n.Renderer.bounds.center));
            if(e.Kind!=EntityKind.Bullet || e.Variant!=SuikaPatternTest.Fireball) continue;
            foreach(var node in e.Nodes)
            {
                if(!node.Particle || !node.Renderer.enabled || !node.Renderer.isVisible || !ParticleInView(camera,node.Particle)) continue;
                visible.Add(e.Id);
                later=true;
                break;
            }
        }
        return (boss,later);
    }
    private ParticleSystem.Particle[] fireballParticles=Array.Empty<ParticleSystem.Particle>();
    internal readonly Dictionary<string,int> FireballNodes=new();
    private static bool InView(Camera camera,Vector3 position)
    {
        var p=camera.WorldToViewportPoint(position);
        return p.z>0 && p.x>=0 && p.x<=1 && p.y>=0 && p.y<=1;
    }
    internal bool ParticleInView(Camera camera,ParticleSystem system)
    {
        if(!InView(camera,system.transform.position)) return false;
        int count=system.particleCount;
        if(count==0) return false;
        if(fireballParticles.Length<count) fireballParticles=new ParticleSystem.Particle[Mathf.NextPowerOfTwo(count)];
        count=system.GetParticles(fireballParticles);
        var main=system.main;
        var space=main.simulationSpace==ParticleSystemSimulationSpace.World?null:
            main.simulationSpace==ParticleSystemSimulationSpace.Custom?main.customSimulationSpace:system.transform;
        bool visible=false;
        for(int i=0;i<count;i++)
        {
            var particle=fireballParticles[i];
            if(particle.GetCurrentColor(system).a==0 || particle.GetCurrentSize(system)<=0) continue;
            var position=space==null?particle.position:space.TransformPoint(particle.position);
            if(InView(camera,position)) { visible=true;break; }
        }
        return visible;
    }

    internal void SampleFireballs(Dictionary<uint,double> firstVisible,Dictionary<uint,double> ready,Dictionary<uint,double> decoded,Dictionary<uint,double> bodyVisible)
    {
        var camera=Camera.main;
        double frameTime=SuikaPatternTest.NowMs;
        float now=Time.realtimeSinceStartup;
        foreach(var e in (session.Host?native.Values.AsEnumerable():replicas.Values))
        {
            if(e.Kind!=EntityKind.Bullet || e.Variant!=SuikaPatternTest.Fireball || bodyVisible.ContainsKey(e.Id)) continue;
            if(!session.Host)
            {
                if(!decoded.ContainsKey(e.Id)) decoded.Add(e.Id,frameTime-(now-e.SpawnDecodedAt)*1000);
                if(!e.MeasuredVisible) continue;
                if(!ready.ContainsKey(e.Id)) ready.Add(e.Id,frameTime);
            }
            foreach(var node in e.Nodes)
            {
                var renderer=node.Renderer;
                if(!renderer || !renderer.enabled || !renderer.isVisible) continue;
                if(!firstVisible.ContainsKey(e.Id) && InView(camera,renderer.bounds.center))
                    firstVisible.Add(e.Id,frameTime);
                if(renderer is TrailRenderer || !node.Object.activeInHierarchy ||
                    (camera.cullingMask & (1<<node.Object.layer))==0 || !InView(camera,node.Transform.position)) continue;
                if(node.Particle!=null)
                {
                    if(!ParticleInView(camera,node.Particle)) continue;
                }
                else if(node.Sprite==null || !node.Sprite.sprite || node.Sprite.color.a<=0) continue;
                string key=renderer.GetType().Name+"/"+node.Object.name;
                FireballNodes.TryGetValue(key,out int seen);
                FireballNodes[key]=seen+1;
                bodyVisible.Add(e.Id,frameTime);
                break;
            }
        }
    }
    private BinaryWriter? projectileTrace;
    internal void StartProjectileTrace()
    {
        if(Environment.GetEnvironmentVariable("THOIFNET_PROJECTILE_TRACE")=="1")
            projectileTrace=new BinaryWriter(File.Create(Path.Combine(Plugin.SaveDirectory,"projectiles.bin")));
    }
    internal void StopProjectileTrace()
    {
        projectileTrace?.Dispose();
        projectileTrace=null;
    }
#endif

    // A pooled P2 effect can outlive the second host actor during a Hero transition.
    private static bool AttachedToActor(GameObject root, int actor)
    {
        if (actor < 1 || actor > ActorContexts.Actors.Count) return false;
        var owner = ActorContexts.Actors[actor - 1];
        return owner.Id == actor && owner.Root && root.transform.IsChildOf(owner.Root.transform);
    }

    internal void Update()
    {
        cameraPrepared=false;
        LocalBossCenter=null;
        if(!session.WorldActive || !session.Connected) return;
        if(!sceneHazardsRegistered && !CoopSession.Starting)
        {
            RegisterSceneHazards();
            sceneHazardsRegistered=true;
        }
        if(session.Host)
        {
            if(!session.RemoteReady || CoopSession.Starting || !PrepareHostCamera()) return;
#if THOIFNET_TEST
            HeroCameraObservationTest.Sample(this);
#endif
            // Separate the two sends so the transport does not normally merge
            // a bullet's reliable removal and its hint into the same datagram.
            while(despawnHints.Count!=0 && despawnHints.Peek().Frame!=Time.frameCount)
            {
                var hint=despawnHints.Dequeue();
                WriteDespawn(hint.Id,hint.Stamp);
                session.SendLatestWritten(Message.Despawn);
            }
            if (CoopSession.CampScene is HeroRun hero)
            {
                if (!hero.CampEntered || hero.Leaving) return;
                foreach (var actor in ActorContexts.Actors)
                    Track(actor.Root, EntityKind.Player, actor.Id, "");
                if (!scanned) { foreach (var npc in Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None)) Track(npc.gameObject,EntityKind.CampObject,HeroTrade.NpcId(npc),""); scanned=true; }
            }
            else if(!scanned) {Scan();scanned=true;InitialScans++;}
            foreach(var pair in equipmentSpawns) if(pair.Key!=null && pair.Key.activeInHierarchy) Track(pair.Key,pair.Value.Kind,pair.Value.Variant,pair.Value.Key);
            equipmentSpawns.Clear();
            foreach(var root in pending) if(root!=null && root.activeInHierarchy) TrackSpawn(root);
            pending.Clear();removals.Clear();
            foreach(var pair in native)
            {
                var entity=pair.Value;
                // Aya's compact leaf stream has one transform for the entire trail.
                if(!entity.Root || !entity.Root.activeInHierarchy ||
                    entity.Maple && (entity.Nodes[0].Missing || !entity.Nodes[0].Transform)) removals.Add(pair.Key);
            }
            foreach(var id in removals) RemoveNative(id);
            var now=Time.realtimeSinceStartup;
            for(int i=0;i<attachedEntities.Count;)
            {
                var entity=attachedEntities[i];
                if(!AttachedToActor(entity.Root, entity.Variant))
                {
                    attachedEntities.RemoveAt(i);
                    entity.Attached=false;entity.DetachTime=now;
                    entity.Draining=entity.FlightTrail;
                    var w=session.BeginMessage(Message.EffectState);
                    w.Put(session.Epoch);w.Put(entity.Id);w.Put(now);w.Put(entity.Draining);
                    session.SendWritten(Message.EffectState);
                }
                else i++;
            }
            var sentEarly=earlyStateFrame==Time.frameCount;
            if(sentEarly || now>=nextCritical)
            {
                if(!sentEarly) nextCritical=Protocol.NextTick(nextCritical,now,1f/60);
                Broadcast(true,Time.realtimeSinceStartup);
                session.CriticalSnapshotsQueued();
                if(!sentEarly) session.SendPlayerState(sampleTime);
                session.FlushLatencySensitive();
            }
            if(now>=nextSnapshot) {nextSnapshot=Protocol.NextTick(nextSnapshot,now,.05f);Broadcast(false,Time.realtimeSinceStartup);}
#if THOIFNET_TEST
            if(session.Pilot is {BossPilot:true,DemoPlay:false} or {ClownpiecePattern:true}) return;
#endif
            if(now>=nextHud)
            {
                nextHud=Protocol.NextTick(nextHud,now,.05f);
                // New player instances exist before both native skill slots finish binding.
                if(!CoopSession.CampOverlay && (!CoopSession.InHeroFlow || CoopSession.RequireHeroFlow().Camp.Phase is CampPhase.Fighting or CampPhase.Rewards ||
                    CoopSession.RequireHeroFlow().Camp.Phase==CampPhase.Loading && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready && BattlePanel.Instance && BattlePanel.Instance.gameObject.activeInHierarchy))
                {
                    if (Hud.TryCapture(this)) Hud.Send(session,now);
                }
            }
            if(now>=nextEnvironment)
            {
                nextEnvironment=Protocol.NextTick(nextEnvironment,now,.1f);
                SceneEnvironment.Send(session);
            }
        }
        else
        {
            if(!scanned) {PreloadSprites();scanned=true;}
#if THOIFNET_TEST
            using(new Wp0MeasurementTest.Segment("Replica.Drain"))
#endif
            {
                var destroyStart=Stopwatch.GetTimestamp();
                var deferredNodes=pool.DeferredNodes;
                evictionsDestroyed+=pool.Drain(destroyEvicted,192,destroyStart+Stopwatch.Frequency/2000);
                if(deferredNodes!=pool.DeferredNodes)
                {
                    destroyMaxNodes=Math.Max(destroyMaxNodes,deferredNodes-pool.DeferredNodes);
                    destroyMaxTicks=Math.Max(destroyMaxTicks,Stopwatch.GetTimestamp()-destroyStart);
                }
            }
            var start=System.Diagnostics.Stopwatch.GetTimestamp();
            // A retry re-enqueues the same id, so the loop is bounded by the number of ids it started
            // with. Draining `creation` until empty would spin forever on a permanently failing entry.
            var high=pool.CreationAttempts(priorityCreation.Count,priority:true);
            var normal=pool.CreationAttempts(creation.Count,priority:false);
            while(high>0 || normal>0)
            {
                if((Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency>=2) break;
                var queue=high>0?priorityCreation:creation;
                if(high>0) high--;else normal--;
                var id=queue.Dequeue();
                if(replicas.TryGetValue(id,out var e) && e.DeathTime>session.Timing.RenderTime)
                {
                    if(Time.realtimeSinceStartup<e.RetryAt) {queue.Enqueue(id);continue;}
                    try
                    {
                        var lookupAt=Stopwatch.GetTimestamp();
                        if(e.ResourceStarted==0) e.ResourceStarted=lookupAt;
                        var prefab=Prefab(e.Kind,e.Variant,e.Key,lastAttempt:e.CreationAttempts==4);
                        var readyAt=Stopwatch.GetTimestamp();
                        e.Profile.Task(e.Profile.Stage(ReplicaCreationStage.ResourceReady,readyAt-lookupAt));
                        if(prefab!=null && e.ResourceStarted>0)
                        {
                            e.Profile.ResourceWait(readyAt-e.ResourceStarted);
                            e.ResourceStarted=-1;
                            if(e.Profile!=otherCreation && e.Profile.Prefab.Length==0) e.Profile.Prefab=prefab.name;
                        }
                        if(prefab==null) queue.Enqueue(id);
                        else if(!TryTemplate(prefab,out var template))
                        {
                            BuildTemplate(prefab,e.Profile,warm:false,replicaLifetime.EpochGeneration).GetAwaiter().GetResult();
                            queue.Enqueue(id);
                        }
                        else
                        {
                            Performance.QueueWaitMs=Mathf.Max(Performance.QueueWaitMs,(Time.realtimeSinceStartup-e.QueuedAt)*1000);
                            CreateReplica(e,prefab,template);
                        }
                    }
                    catch(InvalidDataException exception)
                    {
                        session.RejectViewPacket(exception);
                        return;
                    }
                    catch(PrefabNotReadyException exception)
                    {
                        // Only the missing-asset case is retried. CreateReplica has already released
                        // exactly the container it made, so nothing of this entity survives the throw.
                        e.CreationAttempts++;
                        if(e.CreationAttempts<5)
                        {
                            e.RetryAt=Time.realtimeSinceStartup+1f;
                            Plugin.Log.LogWarning("Replica "+id+" waits for an unloaded prefab (attempt "+e.CreationAttempts+"): "+exception.Message);
                            queue.Enqueue(id);
                        }
                        else
                        {
                            Plugin.Log.LogError("Replica "+id+" gave up after "+e.CreationAttempts+" attempts: "+exception.Message);
                            Plugin.Instance.Status="客机实体加载失败，请检查日志并重新进入战斗";
                        }
                    }
                }
            }
#if THOIFNET_TEST
            Wp0MeasurementTest.ReplicaCreation(Stopwatch.GetTimestamp()-start);
#endif
            Performance.CreationTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
            var playback=session.Timing.RenderTime;var frame=Time.frameCount;
            var now=Time.realtimeSinceStartup;var hostNow=session.Timing.HostNow(now);
            var cameraSample=cameraBuffer.Observe(playback,hostNow);
            renderMetrics[1,0].Record(cameraSample);
            Performance.P1Frame.Record(actorAnchors[0].Observe(playback,hostNow));
            Performance.P2Frame.Record(actorAnchors[1].Observe(playback,hostNow));
            renderMetrics[1,(int)EntityKind.Player].Record(actorAnchors[0].Observe(playback,hostNow));
            renderMetrics[1,(int)EntityKind.Player].Record(actorAnchors[1].Observe(playback,hostNow));
            var (p1Direction,p1Dead,p1Movable)=BeamActorStatus[0];
            var (p2Direction,p2Dead,p2Movable)=BeamActorStatus[1];
            var p1Anchor=(Position:Reference(1,playback),Direction:p1Direction,Dead:p1Dead,Movable:p1Movable);
            var p2Position=Reference(2,playback);
            bool renderingLocalCamp=HeroDualCamp.RenderingLocal;
            float predictionWeight=actorAnchors[0].Ready && !p1Dead && !p2Dead
                ? PlayerMarkers.PredictionWeight(p1Anchor.Position,p2Position) : 1;
            var localFacing=predictionWeight==0?0:session.Prediction.LocalFacing;
            var p2Anchor=(Position:p2Position,Direction:localFacing==0?p2Direction:localFacing,Dead:p2Dead,Movable:p2Movable);
            var prediction=session.Prediction.Ready && actorAnchors[1].Ready
                ? Vector3.right*((session.Prediction.X-p2Position.x)*predictionWeight) : Vector3.zero;
            predictionOffset=prediction;
            // The native player draws between physics steps. Follow the same
            // frame as CameraFollow, keeping the host's physics ACK untouched.
            CampViewer=HeroDualCamp.Visible ? CoopCamera.FollowPosition(HeroDualCamp.Guest!.Player) : p2Position+prediction;
            if(actorAnchors[1].Ready) session.Prediction.Presented(CampViewer.x);
            PrepareCamera();
            if(cameraPrepared) Performance.CameraFrame.Record(cameraSample);
            var hasP1=session.Actions.TrySample(1,playback,out var p1Action);
            var hasP2=session.Actions.TrySample(2,playback,out var p2Action);
            retired.Clear();
            foreach(var entity in replicas.Values)
            {
                if(playback>=entity.DeathTime) {retired.Add(entity.Id);continue;}
                if(entity.Root==null || entity.BirthTime>playback) continue;
                // In camp the only BattleVisuals tagged with their player are
                // sprint and flight effects. The local P2 already emits both.
                if(renderingLocalCamp && entity.Variant==2 && entity.Kind is EntityKind.Player or EntityKind.BattleVisual)
                {
                    if(entity.Root.activeSelf) entity.Root.SetActive(false);
                    continue;
                }
                ref var metrics=ref renderMetrics[RenderStream(entity),(int)entity.Kind];
                long firstWork=0;
                if(!entity.Root.activeSelf)
                {
                    var activation=Stopwatch.GetTimestamp();
                    if(entity.Maple) entity.Root.transform.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
                    entity.Root.SetActive(true);
                    firstWork=entity.Profile.Stage(ReplicaCreationStage.Activate,Stopwatch.GetTimestamp()-activation);
                }
                if(entity.Maple && entity.Presented)
                {
                    var observation=entity.Buffers[0].Observe(playback,hostNow);
                    metrics.Record(observation);
                    Performance.BulletFrame.Record(observation);
                    PresentMaple(entity,playback);
                    continue;
                }
                if(entity.CampPlayerRenderer && CoopSession.CampScene is {} camp)
                {
                    var renderer=entity.CampPlayerRenderer!;
                    int order=camp.FixedView.LiftOrder+(entity.Variant==2?1:0);
                    if(renderer.sortingOrder!=order) renderer.sortingOrder=order;
                }
                var attached=entity.Attached && playback<entity.DetachTime;
                var offset=(entity.Kind==EntityKind.Player || (entity.Kind==EntityKind.BattleVisual || entity.Beam!=null) && attached) && entity.Variant==2?prediction:Vector3.zero;
                var hasAction=entity.Variant==1?hasP1:hasP2;var action=entity.Variant==1?p1Action:p2Action;
                var player=entity.Kind==EntityKind.Player;var localPlayer=player && entity.Variant==2;
                var dash=localPlayer && session.Prediction.Dashing;
                var flip=false;
                if(localPlayer && localFacing!=0 && entity.PlayerFacingNode>=0)
                {
                    var facingNode=entity.Nodes[entity.PlayerFacingNode];
                    var facingPose=entity.Buffers[entity.PlayerFacingNode].Sample(playback);
                    var clip=facingPose.AnimationId==0?"":facingNode.Animations[facingPose.AnimationId];
                    var sprintAction=hasP2 && p2Action.State==State.Sprint &&
                        p2Action.Node==entity.PlayerFacingNode && p2Action.Time>facingPose.Stamp;
                    // The native player faces left at Y=0 and right at Y=180.
                    flip=!sprintAction && !session.Prediction.IsDashClip(clip) &&
                        !session.Prediction.IsAimedMovement(clip) && (facingPose.Rotation*Vector3.left).x*localFacing<0;
                }
                var dashAnimation=dash?session.Prediction.DashAnimation:"";
                GameInput fireInput=default;float fireAge=0;
                var fireRig=localPlayer?entity.Nodes[entity.PlayerFacingNode]:null;
                var fire=localPlayer && session.FireStartup.Frame(
                    fireRig!.FireHand!=null && !dash && p2Movable && !p2Dead && entity.FireMuzzle.Length>0,
                    out fireInput,out fireAge);
                var clearingFire=entity.FireCircleApplied && !fire;
                if(clearingFire && !session.FireStartup.RetainConfirmedParticles)
                    foreach(var muzzle in entity.FireMuzzle)
                        muzzle.Node.Particle!.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
                if(entity.Beam!=null)
                {
                    (Vector3 Position,int Direction,bool Dead,bool Movable) anchor=entity.Variant switch {1=>p1Anchor,2=>p2Anchor,_=>default};
                    for(var i=0;i<entity.BeamBuffers.Length;i++)
                    {
                        var buffer=entity.BeamBuffers[i];
                        metrics.Record(buffer.Observe(playback,hostNow));
                        entity.Beam.Apply(i,buffer.Sample(playback),offset,anchor);
                    }
                }
                for(var i=0;i<entity.Nodes.Length;i++)
                {
                    var node=entity.Nodes[i];
                    var buffer=entity.Buffers[entity.Maple?0:i];
                    if(node.FireCircleNode)
                    {
                        if(fire) continue;
                        if(clearingFire) node.Applied=false;
                    }
                    var sprite=entity.Sprites[i].Sample(playback);
                    if(node.CampOutline is null && node.Applied && !node.Last.Active && !buffer.Latest.Active && buffer.LatestTime<=playback &&
                        node.AppliedParticles==buffer.Latest.Particles && node.Last.Sprite==sprite) continue;
                    var observation=buffer.Observe(playback,hostNow);
                    metrics.Record(observation);
                    if(entity.Kind==EntityKind.Boss) Performance.BossFrame.Record(observation);
                    if(entity.Kind==EntityKind.Bullet) Performance.BulletFrame.Record(observation);
                    var pose=entity.Maple?entity.Description[i]:buffer.Sample(playback);
                    pose.Sprite=sprite;
                    if(node.CampOutline is not null)
                    {
                        bool selected=CoopSession.HeroInFlow?.Camp.GuestOutline==entity.Variant;
                        pose.Active=pose.Visible=pose.Active && selected;
                    }
                    if(!node.Local)
                    {
                        if(flip && !node.BeamDriven)
                        {
                            pose.Position=p2Anchor.Position+playerTurn*(pose.Position-p2Anchor.Position);
                            pose.Rotation=playerTurn*pose.Rotation;
                        }
                        pose.Position+=offset;
                    }
                    if(player && hasAction && action.State==State.Sprint && action.Node==i && action.Time>pose.Stamp)
                    {pose.AnimationId=action.AnimationId;pose.AnimationTime=Mathf.Max(0,playback-action.Time+action.TrackTime);pose.Loop=action.Loop;}
                    if(localPlayer)
                    {
                        var clip=pose.AnimationId>0?node.Animations[pose.AnimationId]:"";
                        if(!session.Prediction.IsDashClip(clip) && pose.AnimationId>0) {node.LastLocomotion=pose.AnimationId;node.LocomotionTime=pose.AnimationTime;}
                        // A camp speed line uses the host playback clock. Keep
                        // its matching sprint pose even if prediction finished first.
                        else if(!dash && hasP2 && session.Prediction.OwnAction(p2Action.Input) && node.LastLocomotion>0 &&
                            (!entity.CampPlayerRenderer || p2Action.State!=State.Sprint))
                        {pose.AnimationId=node.LastLocomotion;node.LocomotionTime+=Time.unscaledDeltaTime;pose.AnimationTime=node.LocomotionTime;pose.Loop=true;}
                    }
                    if(dash && node.Animations.TryGetValue(dashAnimation,out var animation))
                    {pose.Active=true;pose.Visible=true;pose.AnimationId=animation;pose.AnimationTime=session.Prediction.DashElapsed;pose.Loop=true;}
                    if(entity.Draining && playback>=entity.DetachTime && (pose.Particles&1)!=0) pose.Particles=(byte)((pose.Particles&~12)|16);
                    if(entity.FlightTrail && node.Renderer is TrailRenderer trail) trail.emitting=attached && pose.Active && pose.Visible;
#if THOIFNET_TEST
                    var skeletonBefore=Performance.SkeletonTicks;
                    var updateBefore=HeroCampStabilityTest.RigUpdateTicks;
                    var meshBefore=HeroCampStabilityTest.RigMeshTicks;
#endif
                    (float Hand,float Head)? fireAim=null;
                    if(fire && node==fireRig)
                    {
                        var anchor=pose.Position;
                        var direction=fireInput.MouseAim?fireInput.MouseWorld-(Vector2)anchor:fireInput.Aim;
                        var angle=Vector2.SignedAngle(Vector2.right,direction);
                        bool right=(pose.Rotation*Vector3.right).x<0;
                        var settings=entity.FireSettings;
                        var headAngle=Mathf.Abs(angle)>90?Mathf.Sign(angle)*180-angle:angle;
                        bool reversed=Mathf.Abs(direction.x)>.01f && (direction.x>0)!=right;
                        bool moving=ClientPrediction.Direction(fireInput,0)!=0;
                        var handOffset=reversed
                            ? (right?settings.Fly1RightOffset:settings.Fly1LeftOffset)
                            : moving
                            ? (right?settings.FlyRightOffset:settings.FlyLeftOffset)
                            : (right?settings.BreathRightOffset:settings.BreathLeftOffset);
                        var headRange=reversed?settings.Fly1Range:moving?settings.FlyRange:settings.BreathRange;
                        var head=reversed?settings.Fly1Start+settings.Fly1Rate*headAngle:
                            moving?settings.FlyStart+settings.FlyRate*headAngle:settings.BreathStart+settings.BreathRate*headAngle;
                        fireAim=(handOffset+(right?-angle:angle),Mathf.Clamp(head,headRange.x,headRange.y));
                    }
                    string? pointer=null;
                    if(entity.Kind==EntityKind.CampObject && entity.Variant is >=3040 and <=3042 && node.Rig && CoopSession.CampScene is HeroRun campRun)
                        pointer=campRun.Trade.GuestWheel(entity.Variant,node.Rig!,node.Animations,ref pose);
                    Apply(node,pose,playback,frame,entity.Profile,ref firstWork,entity.Wind,fireAim,pointer);
                    if(!entity.MeasuredVisible && pose.Active && pose.Visible && pose.Color.a>0 &&
                        node.Object.activeInHierarchy && ReplicaPresentation.SpriteReady(
                            node.Sprite!=null,node.Sprite!=null && node.Sprite.sprite!=null,node.AppliedSprite,pose.Sprite))
                    {
                        entity.MeasuredVisible=true;
                        metrics.Visible(Mathf.Max(0,hostNow-entity.BirthTime)*1000,(now-entity.SpawnDecodedAt)*1000,entity.Critical);
                    }
#if THOIFNET_TEST
                    if(HeroCampStabilityTest.Sampling && node.Rig!=null)
                        HeroCampStabilityTest.MeasureRig(entity.Variant,node.Renderer,node.Rig,Performance.SkeletonTicks-skeletonBefore,
                            HeroCampStabilityTest.RigUpdateTicks-updateBefore,HeroCampStabilityTest.RigMeshTicks-meshBefore);
#endif
                    if(entity.Kind==EntityKind.BattleVisual && !entity.Presented && pose.Visible && pose.Color.a>0)
                    {entity.Presented=true;BattleVisuals.Presented++;}
                    if(dash && pose.Visible && node.Rig!=null && node.Animations[pose.AnimationId]==dashAnimation) session.Prediction.MarkRendered(
#if THOIFNET_TEST
                        node.Rig,pose.AnimationTime
#endif
                        );
                }
                if(fire && fireRig!.FireAimApplied && fireRig.Object.activeInHierarchy)
                {
                    var anchor=fireRig.Transform.position;
                    var direction=fireInput.MouseAim?fireInput.MouseWorld-(Vector2)anchor:fireInput.Aim;
                    var rotation=Quaternion.AngleAxis(Vector2.SignedAngle(Vector2.right,direction)-90,Vector3.forward);
                    var scale=Mathf.Lerp(.25f,1,fireAge/entity.FireSettings.FZShowTime);
                    var circle=entity.FireCircle!;
                    circle.SetPositionAndRotation(anchor,rotation*entity.FireCircleRotation);
                    circle.localScale=Vector3.one*scale;
                    circle.gameObject.SetActive(true);
                    bool visible=false;
                    foreach(var muzzle in entity.FireMuzzle)
                    {
                        var node=muzzle.Node;
                        node.Transform.SetLocalPositionAndRotation(muzzle.Position,muzzle.Rotation);
                        node.Transform.localScale=muzzle.Scale;
                        node.Object.SetActive(true);
                        node.Renderer.enabled=true;
                        var particles=node.Particle!;
                        if(!entity.FireCircleApplied && particles.particleCount==0)
                        {
                            // Advance the original emitter to its first visible particles.
                            particles.Simulate(.10f,withChildren:false,restart:true);
                            particles.Play(withChildren:false);
                        }
                        visible|=node.Object.activeInHierarchy && particles.particleCount>0;
                    }
                    entity.FireCircleApplied=true;
#if THOIFNET_TEST
                    FireStartupTest.Visual(circle,anchor);
#endif
                    if(visible && InCamera(fireRig.Renderer)) session.FireStartup.Rendered();
                }
                if(clearingFire) {entity.FireCircleApplied=false;session.FireStartup.ClearedVisual();}
                if(entity.Maple)
                {
                    // Keep retrying Apply while the leaf sprite is still loading.
                    entity.Presented=entity.Nodes.Length!=2 || entity.Nodes[1].AppliedSprite.Length!=0;
                    PresentMaple(entity,playback);
                }
                if(firstWork>0) entity.Profile.Task(firstWork);
            }
            foreach(var id in retired) ReleaseReplica(id);
        }
#if THOIFNET_TEST
        if(projectileTrace is {} trace && session.InBattle && !CoopSession.Starting)
        {
            // Frame, wall clock and host playback time, then one point per entity (zero ends the frame).
            // In the two-node maple prefab the visible leaf is node 1. Node 0 is the trail.
            var wall=Time.realtimeSinceStartup;
            float time=session.Host?wall:session.Timing.RenderTime;
            trace.Write(Time.frameCount);
            trace.Write(wall);
            trace.Write(time);
            var camera=Camera.main;
            foreach(var entity in session.Host?(IEnumerable<Entity>)native.Values:replicas.Values)
            {
                if(entity.Kind!=EntityKind.Bullet || entity.Root==null || entity.Nodes.Length==0 ||
                    !session.Host && entity.BirthTime>time) continue;
                var node=entity.Nodes[entity.LeafSprite?1:0];
                if(!node.Renderer) continue;
                var position=node.Transform.position;
                var view=camera.WorldToViewportPoint(position);
                trace.Write(entity.Id);
                trace.Write(entity.Variant);
                trace.Write(position.x);
                trace.Write(position.y);
                trace.Write(node.Renderer.enabled && node.Renderer.gameObject.activeInHierarchy &&
                    (node.Sprite==null || node.Sprite.sprite!=null && node.Sprite.color.a>0));
                trace.Write(view.z>0 && view.x>=0 && view.x<=1 && view.y>=0 && view.y<=1);
            }
            trace.Write(0u);
        }
#endif
    }

    private static void PresentMaple(Entity entity,float playback)
    {
        // The spawn poses are in world space. Move their common container by the
        // change from the original trail pose, keeping all offsets in phase.
        var basis=entity.Description[0];
        var pose=entity.Buffers[0].Sample(playback);
        var rotation=pose.Rotation*Quaternion.Inverse(basis.Rotation);
        entity.Root.transform.SetPositionAndRotation(pose.Position-rotation*basis.Position,rotation);
    }

    private bool PersonalCampCamera => CoopSession.CampScene is HeroRun run && run.CampEntered && run.Camp.Phase==CampPhase.Free &&
        !run.FixedView.CampCameraLocked && !run.Leaving && !CoopSession.Starting && actorAnchors[1].Ready;
    internal bool CampViewReady => actorAnchors[0].Ready && actorAnchors[1].Ready && cameraBuffer.Ready;
    internal Vector3 CampViewer {get;private set;}
    internal Transform? StationParent(int id)
    {
        IEnumerable<Entity> entities=session.Host?native.Values:replicas.Values;
        foreach(var entity in entities)
            if(entity.Kind==EntityKind.CampObject && entity.Variant==id && entity.Root && entity.Root.activeInHierarchy)
                return entity.Root.transform;
        return null;
    }
    private SkeletonAnimation? campReplica;
    internal void ShowCampReplica()
    {
        if (campReplica) PlayerMarkers.Bind(2, campReplica!);
    }

    private bool PrepareHostCamera()
    {
        var follow=CameraFollow.Instance;
        var camera=Camera.main;
        // Scene changes can remove either camera before WorldActive turns off.
        // A critical snapshot requires a live camera root and a positive zoom.
        if (!follow || !camera || !(camera.orthographicSize > 0)) return false;
        battleFocus=CoopCamera.Capture(follow,camera,battleFocus);
        if(!battleFocus.Active || ActorContexts.Primary is not { } host || !host.Player)
        {
            battleFocus=default;
            battleCamera=default;
            return true;
        }

        // Native follow has just run. Keep the shake relative to the camera
        // root and send the unmodified zoom so P2 can frame a different span.
        var basis=follow.transform.position;
        var shake=camera.transform.position-basis;
        var player=CoopCamera.TargetPosition(host.Player.transform.position);
        LocalBossCenter=new Vector2(battleFocus.BossX,battleFocus.BossY);
        nativeCameraSize=camera.orthographicSize;
        battleCamera.Frame(battleFocus,player.x,player.y,nativeCameraSize,camera.aspect,Time.deltaTime,
            CoopCamera.SweepingBoss, CoopCamera.FactoryTracks(Boss.Instance.CurrentStageIndex + 1) ? basis.y : null);
        basis.x=battleCamera.X;
        basis.y=battleCamera.Y;
        follow.transform.position=basis;
        camera.transform.position=basis+shake;
        camera.orthographicSize=battleCamera.Size;
        return true;
    }

    private Vector3 GuestViewTarget()
    {
        // In the fallback path this is the same predicted anchor as the
        // rendered P2. The dual path has an actual local Player instead.
        if(HeroDualCombatBridge.GuestLocalCombatActive && ActorContexts.Primary is { Id:2 } local && local.Player)
            return local.Dead || local.Player.Die ? Reference(1,session.Timing.RenderTime) : CoopCamera.FollowPosition(local.Player);
        return Dead[1] && !Dead[0] ? Reference(1,session.Timing.RenderTime) : CampViewer;
    }

    private void EaseBackToPlayer(Vector3 player,float aspect)
    {
        // The shot may have ended on the other side of the arena. Limit the
        // carry-over speed, then fit P2 before applying the residual offset.
        float dt=Time.unscaledDeltaTime;
        float distance=Mathf.Max(Mathf.Abs(shotOffset.x)/aspect,Mathf.Abs(shotOffset.y));
        float decay=Mathf.Exp(-dt*10f);
        if(distance>0) decay=Mathf.Max(decay,1-2*cameraSize*dt/distance);
        shotOffset*=decay;

        // Reserve a little room for the native shake. Only trim the offset
        // if even the widest allowed view cannot contain the player.
        float dx=player.x-battleCamera.X,dy=player.y-battleCamera.Y;
        float needed=Mathf.Max(Mathf.Abs(dx-shotOffset.x)/(aspect*.93f),Mathf.Abs(dy-shotOffset.y)/.88f);
        float size=Mathf.Min(battleFocus.MaxSize,Mathf.Max(needed,battleCamera.Size*(1+shotOffset.z)));
        shotOffset.z=size/battleCamera.Size-1;
        float width=size*aspect*.93f,height=size*.88f;
        shotOffset.x=Mathf.Clamp(shotOffset.x,Mathf.Min(0,dx-width),Mathf.Max(0,dx+width));
        shotOffset.y=Mathf.Clamp(shotOffset.y,Mathf.Min(0,dy-height),Mathf.Max(0,dy+height));
    }

    private void PrepareCamera()
    {
        if(CoopSession.Starting || !cameraBuffer.Ready) return;
        var camera=Camera.main;
        if(!camera || !CameraFollow.Instance) return;
        var pose=cameraBuffer.Sample(session.Timing.RenderTime);
        if(!(pose.Scale.x>0)) return;
        bool personal=PersonalCampCamera;
        bool combat=CoopCamera.InCombat;
        bool previousPersonal=battleCamera.Size>0;
        Vector3 player=default;
        if(pose.Active && battleFocus.Active && combat && camera.aspect>0 && actorAnchors[1].Ready)
        {
            var focus=battleFocus;
            focus.BossX=pose.ExtraPosition.x;
            focus.BossY=pose.ExtraPosition.y;
            LocalBossCenter=pose.ExtraPosition;
            player=GuestViewTarget();
            battleCamera.Frame(focus,player.x,player.y,pose.Scale.x,camera.aspect,Time.deltaTime,
                CoopCamera.SweepingBoss, CoopCamera.FactoryTracks(BossStage) ? pose.Position.y : null);
            pose.Position.x=battleCamera.X;
            pose.Position.y=battleCamera.Y;
            pose.Scale.x=battleCamera.Size;
        }
        else battleCamera=default;

        // Native cutscenes start from P1's camera root. Carry the difference
        // from our last displayed frame briefly across either handoff, without
        // delaying movement within the shot or blending the shake itself.
        if(combat && cameraSize>0)
        {
            if(previousPersonal!=(battleCamera.Size>0))
                shotOffset=new Vector3(cameraBasis.x-pose.Position.x,cameraBasis.y-pose.Position.y,cameraSize/pose.Scale.x-1);
            if(shotOffset.sqrMagnitude<.000001f) shotOffset=Vector3.zero;
            else if(battleCamera.Size>0) EaseBackToPlayer(player,camera.aspect);
            else shotOffset*=Mathf.Exp(-Time.unscaledDeltaTime*10f);
            pose.Position.x+=shotOffset.x;
            pose.Position.y+=shotOffset.y;
            pose.Scale.x*=1+shotOffset.z;
        }
        else shotOffset=Vector3.zero;

        // Cinematics retain the host's camera. Camp has its own fixed-height view.
        if (personal)
        {
            var follow=CameraFollow.Instance;
            var walls=HeroCamp.Walls;
            float center=(walls.z+walls.w)*.5f;
            float travel=Mathf.Max(0,(walls.w-walls.z)*.5f-pose.Scale.x*camera.aspect);
            pose.Position.x=Mathf.Clamp(CampViewer.x+follow.FollowOffset.x,center-travel,center+travel);
        }
        if(CoopSession.CampScene != null)
        {
            var follow=CameraFollow.Instance;
            if(personal!=personalCamera) campCameraOffset=follow.transform.position.x-pose.Position.x;
            campCameraOffset*=Mathf.Exp(-Time.unscaledDeltaTime/follow.OuterSmooth);
            pose.Position.x+=campCameraOffset;
        }
        personalCamera=personal;
        cameraBasis=pose.Position;cameraSize=pose.Scale.x;cameraHalfWidth=cameraSize*camera.aspect;
        // A shake alternates direction. Projecting its last velocity through
        // a missing packet amplifies the kick far beyond the host's amplitude.
        cameraShake=shakeBuffer.Sample(Mathf.Min(session.Timing.RenderTime,shakeBuffer.LatestTime)).Position;
        cameraPrepared=true;
    }

    internal bool InCamera(Renderer renderer)
    {
        // Keep one mesh extent beyond the view to cover changes between the last sampled bounds
        // and the next pose. First poses and newly active nodes are evaluated before culling.
        if(!cameraPrepared) return true;
        var bounds=renderer.bounds;
        var delta=bounds.center-(cameraBasis+cameraShake);
        return Mathf.Abs(delta.x)<=cameraHalfWidth+2*bounds.extents.x &&
            Mathf.Abs(delta.y)<=cameraSize+2*bounds.extents.y;
    }

    internal void PresentCamera()
    {
        if(!cameraPrepared) return;
        var follow=CameraFollow.Instance;
        var camera=Camera.main;
        if(!follow || !camera) return;
        follow.transform.position=cameraBasis;
        camera.transform.position=presentedCameraPosition=cameraBasis+cameraShake;
        camera.orthographicSize=cameraSize;
#if THOIFNET_TEST
        HeroCameraObservationTest.Sample(this,shotOffset.sqrMagnitude>0);
#endif
        var age=Mathf.Max(0,session.Timing.RenderTime-cameraBuffer.LatestTime);
        Performance.Starved=age>0?1:0;Performance.ExtrapolationMs=Mathf.Min(.1f,age)*1000;
    }
    internal void PreloadSprites()
    {
        foreach(var pair in EquipmentVisuals.Sprites)
        {
            sprites[pair.Key]=pair.Value;
            SceneEnvironment.RegisterSprite(pair.Value,registerName:false);
        }
    }
    private void Scan()
    {
        foreach(var actor in ActorContexts.Actors)
            if(actor.Player!=null) Track(actor.Root,EntityKind.Player,actor.Id,"");
        foreach(var boss in Object.FindObjectsByType<Boss>(FindObjectsSortMode.None))
        {
            var key=boss.gameObject.name.Replace("(Clone)","").Trim();
            if(DataMgr.AssetPathDic.ContainsKey(key)) Track(boss.gameObject,EntityKind.Boss,0,key);
        }
        foreach(var hazard in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None))
        {
            if(equipmentSpawns.ContainsKey(hazard.gameObject)) continue;
            TrackHazard(hazard);
        }
        foreach(var bullet in Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None))
            if(bullet.BulletType!=EnumBullet.None && bullet.gameObject.activeInHierarchy)
                Track(bullet.gameObject,EntityKind.Bullet,(int)bullet.BulletType,"");
        if(effectIds.Count==0)
            foreach(var row in BaseSingleTon<ConfigManager>.Instance.cfgEffect.AllConfigs)
            {
                if(string.IsNullOrEmpty(row.path)) continue;
                var effectName=Path.GetFileNameWithoutExtension(row.path);
                effectIds[effectName]=row.id;
#if THOIFNET_TEST
                effectNames[row.id]=effectName;
#endif
            }
        foreach(var thing in Object.FindObjectsByType<Thing>(FindObjectsSortMode.None))
            if(!(thing is Bullet) && effectIds.TryGetValue(thing.gameObject.name.Replace("(Clone)","").Trim(),out var id))
                Track(thing.gameObject,EntityKind.Effect,id,"");
    }
    internal Action<Bullet> BindDirectBullet(EnumBullet type, Action<Bullet> created,
        MonoBehaviour? owner, Transform? follower, ref Func<bool>? canCreate)
    {
        var epoch = session.Epoch;
        var generation = replicaLifetime.EpochGeneration;
        bool Current() => session == NetworkSession.Instance && session.Epoch == epoch &&
            replicaLifetime.IsCurrent(generation) && session.WorldActive &&
            (owner is null || owner != null && owner.isActiveAndEnabled) &&
            (owner is not Tool060 || follower != null && follower.gameObject.activeInHierarchy);

        // A cold load can complete after a retry or the end of the pattern.
        // AssetUtil still invokes the callback with null when creation is cancelled.
        var original = canCreate;
        canCreate = () => Current() && (original?.Invoke() ?? true);
        return bullet =>
        {
            if (!bullet) return;
            if (!Current())
            {
                AssetUtil.RecycleBySwitch(bullet, SettingMgr.UsePoolBullets);
                return;
            }
            created(bullet);
            if (Current() && bullet && bullet.gameObject.activeInHierarchy)
                equipmentSpawns[bullet.gameObject] = ("", EntityKind.Bullet, (int)type);
        };
    }

    internal void SpawnEncounter(GameObject root,int row,string key) => equipmentSpawns[root]=(key,EntityKind.HeroEncounter,row);
    internal void Spawned(GameObject root)
    {
        if(session.Host && session.WorldActive) pending.Add(root);
    }
    private void TrackHazard(Patrol hazard)
    {
        if(hazard.GetComponentsInChildren<Renderer>(true).Any(r=>r.GetComponentInParent<Patrol>()==hazard && !SceneEnvironment.Contains(r)))
            Track(hazard.gameObject,EntityKind.Hazard,0,hazard.name.Replace("(Clone)","").Trim());
    }
    // Water turrets are Patrols spawned as battle visuals before Patrol.Start.
    // The guest has no AimPlayer. Resolve its bone once from the source prefab.
    private static void BindTurret(GameObject prefab, VisualNode[] nodes)
    {
        if (!prefab.TryGetComponent<KappaBattery>(out var battery)) return;
        var aim = battery.GetComponentInChildren<AimPlayer>(true);
        if (!aim || !aim.TryGetComponent<SkeletonUtilityBone>(out var bone) || string.IsNullOrEmpty(bone.boneName)) return;
        foreach (var node in nodes)
        {
            if (node.Missing || !node.Rig || battery.Anim && node.Rig!.skeletonDataAsset != battery.Anim.skeletonDataAsset) continue;
            node.Turret = node.Rig!.Skeleton.FindBone(bone.boneName);
            if (node.Turret != null) return;
        }
    }

    private void TrackSpawn(GameObject root)
    {
        if(CoopSession.CampScene != null && root.TryGetComponent<Rabi.InteractableObject>(out var npc))
            Track(root,EntityKind.CampObject,HeroTrade.NpcId(npc),"");
        else if(root.TryGetComponent<Boss>(out _))
        {var key=root.name.Replace("(Clone)","").Trim();if(DataMgr.AssetPathDic.ContainsKey(key)) Track(root,EntityKind.Boss,0,key);}
        else if(root.TryGetComponent<Bullet>(out var bullet))
        {if(bullet.BulletType!=EnumBullet.None) Track(root,EntityKind.Bullet,(int)bullet.BulletType,"");}
        else if(root.TryGetComponent<Patrol>(out var hazard)) TrackHazard(hazard);
        else if(root.TryGetComponent<Thing>(out _))
        {
            if(effectIds.TryGetValue(root.name.Replace("(Clone)","").Trim(),out var id)) Track(root,EntityKind.Effect,id,"");
        }
    }
    private void RemoveNative(int key)
    {
        var entity=native[key];
#if THOIFNET_TEST
        if(session.Host) TrafficFor(entity.Kind,entity.Variant,entity.Key).DespawnCount++;
#endif
        if(session.Connected)
        {
            float stamp=Time.realtimeSinceStartup;
            WriteDespawn(entity.Id,stamp);
            session.SendWritten(Message.Despawn,entity.LifecycleChannel);
            if(entity.Kind==EntityKind.Bullet) despawnHints.Enqueue((entity.Id,stamp,Time.frameCount));
        }
        native.Remove(key);
        if(entity.HighRate) criticalEntities.Remove(entity);
        else
        {
            var link=entity.RegularLink!;
            if(regularResume==link)
            {
                regularResume=link.Next??regularEntities.First;
                if(regularResume==link) regularResume=null;
                regularResumeNode=0;
            }
            regularEntities.Remove(link);
        }
        if(entity.Attached) attachedEntities.Remove(entity);
        if(entity.Beam!=null) beamEntities.Remove(entity);
    }
    private GameObject? Prefab(EntityKind kind,int variant,string key,bool lastAttempt=false)
    {
        // Hazard sources may be released by the native cache. Do not retain a second copy
        // of the lookup in the general prefab cache, which can survive a same-scene retry.
        if(kind==EntityKind.Hazard) return HazardPrefab(key,lastAttempt);
        var cacheKey=(kind,variant,key);
        if(prefabs.TryGetValue(cacheKey,out var cached))
        {
            if(cached) return cached;
            prefabs.Remove(cacheKey);
        }
        var loaded=LoadPrefab(kind,variant,key);
        if(loaded!=null) prefabs.Add(cacheKey,loaded);
        return loaded;
    }

    private void RegisterSceneHazards()
    {
        // Native preloads are complete when the scene is ready. Use their existing
        // handles instead of walking every loaded Unity object or loading anything anew.
        var visited=new HashSet<GameObject>();
        foreach(var load in NativePrefabCache.Handles(BaseSingleTon<AssetManager>.Instance))
        {
            if(!load.IsValid() || !load.IsDone || load.Status!=AsyncOperationStatus.Succeeded) continue;
            if(load.Result is GameObject prefab)
            {
                if(visited.Add(prefab)) RegisterHazards(prefab,load);
            }
            else if(load.Result is IList<GameObject> batch)
            {
                foreach(var asset in batch)
                    if(visited.Add(asset)) RegisterHazards(asset,load);
            }
        }
        foreach(var prefab in BattleVisuals.Prefabs)
            if(visited.Add(prefab)) RegisterHazards(prefab);
    }

    private static bool IsHazardSource(GameObject prefab,AsyncOperationHandle? load) =>
        prefab!=null && !prefab.scene.IsValid() && (!load.HasValue || load.Value.IsValid());

    private void RegisterHazard(Patrol hazard,AsyncOperationHandle? load=null)
    {
        var prefab=hazard.gameObject;
        if(prefab.scene.IsValid()) return;
        var name=prefab.name;
        if(!hazardPrefabs.TryGetValue(name,out var previous) || !IsHazardSource(previous.Prefab,previous.Load))
            hazardPrefabs[name]=(prefab,load);
    }

    private void RegisterHazards(GameObject prefab,AsyncOperationHandle? load=null)
    {
        if(prefab==null || prefab.scene.IsValid()) return;
        foreach(var hazard in prefab.GetComponentsInChildren<Patrol>(true)) RegisterHazard(hazard,load);
    }

    private GameObject? HazardPrefab(string key,bool lastAttempt)
    {
        if(hazardPrefabs.TryGetValue(key,out var source))
        {
            if(IsHazardSource(source.Prefab,source.Load)) return source.Prefab;
            hazardPrefabs.Remove(key);
        }
        // Native loads outside the visual registry can arrive late. Share refreshes on
        // retrying guests, but check again before giving up. The host needs Spawn now.
        var now=Time.realtimeSinceStartup;
        if(session.Host || lastAttempt || now>=nextHazardRefresh)
        {
            nextHazardRefresh=now+1f;
            foreach(var hazard in Resources.FindObjectsOfTypeAll<Patrol>()) RegisterHazard(hazard);
            if(hazardPrefabs.TryGetValue(key,out source)) return source.Prefab;
        }
        // Reisen's opening spawns this original hazard through a host-only performance.
        if(CoopSession.HeroInFlow?.Level==5202 && key=="铃仙关黑瞳")
        {
            const string path="Assets/AddressableAssets/Mix/Emitter/哆来咪相关/分身/铃仙关黑瞳.prefab";
            var load=session.Host?BaseSingleTon<AssetManager>.Instance.LoadAssetSync<GameObject>(path):BeginPrefabLoad(path);
            var loaded=FinishPrefabLoad(path,load);
            if(loaded==null) return null;
            if(!loaded.TryGetComponent<Patrol>(out _) || loaded.scene.IsValid())
                throw new InvalidOperationException("危险物预制体无效："+key);
            hazardPrefabs[key]=(loaded,load);
            return loaded;
        }
        throw new PrefabNotReadyException("危险物预制体未加载："+key);
    }

    private GameObject? LoadPrefab(EntityKind kind,int variant,string key)
    {
        string path;
        var config=BaseSingleTon<ConfigManager>.Instance;
        switch(kind)
        {
            case EntityKind.Player:
                if(variant!=1 && variant!=2) throw new InvalidDataException("玩家编号无效");
                var level = (CoopSession.CampScene ?? CoopSession.HeroInFlow)?.Row ?? EncounterCatalog.Level;
                path=DataMgr.AssetPathDic[level.playerId]; break;
            case EntityKind.HeroEncounter: return HeroEncounterEffects.Prefab(variant,key);
            case EntityKind.CampObject:
                var npc=config.cfgInteractableObject.AllConfigs.FirstOrDefault(row=>row.id==variant);
                if (CoopSession.CampScene == null || npc==null) throw new InvalidDataException("Invalid camp object");
                path=npc.assetPath; break;
            case EntityKind.Bullet:
                if(!DataMgr.BulletPathDic.TryGetValue((EnumBullet)variant,out path!)) throw new InvalidDataException("子弹资源编号无效");
                break;
            case EntityKind.Boss:
                if(CoopSession.HeroInFlow is HeroRun hero && key==hero.BossKey) path=hero.BossPath;
                else
                {
                    // Both map room 201 and Hero 5201 use Doremy's original clone prefabs.
                    bool dreamForm = key.StartsWith("哆来分身_", StringComparison.Ordinal) &&
                        (CoopSession.HeroInFlow?.Level == 5201 ||
                         CoopSession.Mode == CoopMode.BossBattle && EncounterCatalog.Level.id == 201);
                    if((!dreamForm && !EncounterCatalog.BossAssets.Contains(key)) || !DataMgr.AssetPathDic.TryGetValue(key,out path!))
                        throw new InvalidDataException("当前版本不支持此 Boss 资源："+key);
                }
                break;
            case EntityKind.BattleVisual: return BattleVisuals.Prefab(key);
            case EntityKind.Equipment: return EquipmentVisuals.Prefab(key);
            case EntityKind.Effect:
                var row=config.cfgEffect.AllConfigs.FirstOrDefault(r=>r.id==variant);
                if(row==null) throw new InvalidDataException("特效编号无效");
                path=row.path; break;
            default: throw new InvalidDataException("网络实体类型无效");
        }
        return LoadAddressablePrefab(path);
    }

    private GameObject? LoadAddressablePrefab(string path)
    {
        if(session.Host) return BaseSingleTon<AssetManager>.Instance.LoadAssetSync<GameObject>(path).Result;
        return FinishPrefabLoad(path,BeginPrefabLoad(path));
    }

    private AsyncOperationHandle<GameObject> BeginPrefabLoad(string path)
    {
        if(!prefabLoads.TryGetValue(path,out var load))
        {
            if(CombatTips.TryHeroLoad(path,out load)) Addressables.ResourceManager.Acquire(load);
            else load=EquipmentVisuals.BeginPrefabLoad(path);
            prefabLoads.Add(path,load);
        }
        return load;
    }

    private GameObject? FinishPrefabLoad(string path,AsyncOperationHandle<GameObject> load)
    {
        if(!load.IsDone) return null;
        if(load.Status!=AsyncOperationStatus.Succeeded) throw new InvalidOperationException("Replica prefab load failed: "+path,load.OperationException);
        var prefab=load.Result;
        RegisterHazards(prefab,load);
        return prefab;
    }

    internal Task PrewarmCamp()
    {
        var config=BaseSingleTon<ConfigManager>.Instance;
        return PrewarmPrefabs(
            (DataMgr.AssetPathDic[config.cfgLevel[-1].playerId],EntityKind.Player,1,"",0),
            (config.cfgInteractableObject[3000].assetPath,EntityKind.CampObject,3000,"",0),
            (config.cfgInteractableObject[4003].assetPath,EntityKind.CampObject,4003,"",0));
    }

    internal GameObject? CampPlayerPrefab(HeroRun run)
    {
        if (prefabs.TryGetValue((EntityKind.Player, 1, ""), out var player) && player) return player;
        var path = DataMgr.AssetPathDic[run.Row.playerId];
        return prefabLoads.TryGetValue(path, out var load) && load.IsValid() && load.IsDone &&
            load.Status == AsyncOperationStatus.Succeeded ? load.Result : null;
    }

    // Boss selection clears the battle registry, but returning to the existing
    // camp does not run LoadCampPlayerVisuals again. Reuse that scene's player.
    internal void RestoreCampMovement()
    {
        if (CoopSession.CampScene is not { Level:-1, CampEntered:true, Leaving:false } run) return;
        if (prefabs.TryGetValue((EntityKind.Player, 1, ""), out var player) && player)
        {
            BattleVisuals.RegisterCampMovement(player);
            return;
        }
        // A return straight from practice can precede the first world snapshot.
        if (session.Host)
        {
            if (ActorContexts.Primary is { Id:1 } host && host.Player)
                BattleVisuals.RegisterCampMovement(host.Player.gameObject);
            return;
        }
        var prefab = CampPlayerPrefab(run);
        if (prefab) BattleVisuals.RegisterCampMovement(prefab!);
    }

    internal IEnumerator PrewarmBattle()
    {
        var hero=CoopSession.HeroInFlow;
        var level=hero?.Row??EncounterCatalog.Level;
        var player=(DataMgr.AssetPathDic[level.playerId],EntityKind.Player,1,"",1);
        var boss=(hero?.BossPath??DataMgr.AssetPathDic[level.bossId],EntityKind.Boss,0,hero?.BossKey??level.bossId,0);
        var config=BaseSingleTon<ConfigManager>.Instance;
        // The loopback Flow profile showed Bomb and Spray had the most cold builds and
        // StarRed was the dominant boss bullet by frequency and total build work.
        var actors=PrewarmPrefabs(player,boss);
        var work=CoopSession.InBossFlow && EncounterCatalog.Current.Boss==1
            ? Task.WhenAll(actors,PrewarmPrefabs((config.cfgEffect[7].path,EntityKind.Effect,7,"",8),
                (config.cfgEffect[6].path,EntityKind.Effect,6,"",8),
                (DataMgr.BulletPathDic[(EnumBullet)50],EntityKind.Bullet,50,"",8)))
            : actors;
        while(!work.IsCompleted) yield return null;
        work.GetAwaiter().GetResult();
    }

    private bool PrewarmCurrent(int generation)
    {
        if(replicaLifetime.IsCurrent(generation)) return true;
        stalePrewarms++;
        return false;
    }

    private async Task PrewarmPrefabs(params (string Path,EntityKind Kind,int Variant,string Key,int Count)[] plans)
    {
        var generation=replicaLifetime.EpochGeneration;
        var loads=new AsyncOperationHandle<GameObject>[plans.Length];
        var requested=new long[plans.Length];
        for(var i=0;i<plans.Length;i++)
        {
            requested[i]=Stopwatch.GetTimestamp();
            loads[i]=BeginPrefabLoad(plans[i].Path);
        }
        for(var i=0;i<plans.Length;i++)
        {
            var (path,kind,variant,key,count)=plans[i];var load=loads[i];
            await load.Task;
            if(!PrewarmCurrent(generation)) return;
            var readyAt=Stopwatch.GetTimestamp();
            var prefab=FinishPrefabLoad(path,load)!;
            var poolKey=(kind,variant,key);
            var profile=Profile(poolKey);
            if(profile!=otherCreation && profile.Prefab.Length==0) profile.Prefab=prefab.name;
            profile.ResourceWait(readyAt-requested[i]);
            profile.Task(profile.Stage(ReplicaCreationStage.ResourceReady,Stopwatch.GetTimestamp()-readyAt),warm:true);
            var markers=kind==EntityKind.Player?PlayerMarkers.Prewarm(prefab):Task.CompletedTask;
            var template=await BuildTemplate(prefab,profile,warm:true,generation);
            if(template==null) {await markers;return;}
            await Task.Yield();
            if(!PrewarmCurrent(generation)) {await markers;return;}
            foreach(var rig in template.GetComponentsInChildren<SkeletonAnimation>(true))
            {
                if(rig.skeletonDataAsset)
                {
                    var started=Stopwatch.GetTimestamp();
                    rig.skeletonDataAsset.GetSkeletonData(false);
                    profile.Task(profile.Stage(ReplicaCreationStage.SpineInit,Stopwatch.GetTimestamp()-started),warm:true);
                }
                await Task.Yield();
                if(!PrewarmCurrent(generation)) {await markers;return;}
            }
            if(kind==EntityKind.Player && count>0)
            {
                Prebuild(poolKey,prefab,template,template.GetComponentsInChildren<Renderer>(true).Length);
                await Task.Yield();
                if(!PrewarmCurrent(generation)) {await markers;return;}
                Prebuild((kind,2,key),prefab,template,template.GetComponentsInChildren<Renderer>(true).Length);
            }
            else if(count>0)
            {
                var nodes=template.GetComponentsInChildren<Renderer>(true).Length;
                for(var n=0;n<count;n++)
                {
                    if(!Prebuild(poolKey,prefab,template,nodes)) break;
                    await Task.Yield();
                    if(!PrewarmCurrent(generation)) return;
                }
            }
            await markers;
            if(!PrewarmCurrent(generation)) return;
        }
    }

    private bool Prebuild((EntityKind Kind,int Variant,string Key) key,GameObject prefab,GameObject template,int nodes)
    {
        if(!CoopSession.Starting || pool.Deferred>=256) return false;
        var profile=Profile(key);
        var priority=PoolPriority(key.Kind,key.Variant,critical:key.Kind==EntityKind.Player);
        if((key.Kind==EntityKind.Player && replicas.Values.Any(e=>e.PoolKey==key)) ||
            !pool.CanPrebuild(key,nodes,priority)) return false;
        var entity=new Entity {PoolKey=key,Kind=key.Kind,Variant=key.Variant,Key=key.Key,Profile=profile,Prebuilt=true};
        if(profile!=otherCreation && profile.Prefab.Length==0) profile.Prefab=prefab.name;
        entity.Description=new Pose[nodes];entity.Baseline=new SnapshotPose[nodes];entity.Ticks=new uint[nodes];
        entity.Buffers=new PoseBuffer[entity.PoseCount];
        CreateReplica(entity,prefab,template,warm:true);
        if(!pool.CanPrebuild(key,entity.PoolNodes,priority)) {destroyEvicted(entity);return false;}
        PoseBuffer.PrepareForSpawn(entity.Buffers,entity.Critical?PoseHistory.CriticalCapacity:PoseHistory.OrdinaryCapacity);
        PoseBuffer.PrepareForSpawn(entity.BeamBuffers,PoseHistory.CriticalCapacity);
        prefabs.TryAdd(key,prefab);
        profile.PeakIdle=Math.Max(profile.PeakIdle,pool.Return(key,entity,entity.PoolNodes,priority));
        prebuiltReplicas++;profile.Prebuilt++;
        return true;
    }

    internal static Transform Corresponding(Transform source,Transform sourceRoot,Transform targetRoot)
    {
        var indices=new Stack<int>();
        while(source!=sourceRoot) { indices.Push(source.GetSiblingIndex()); source=source.parent; }
        var target=targetRoot;
        while(indices.Count>0) {var index=indices.Pop();if(index>=target.childCount) throw new InvalidOperationException("Visual hierarchy changed: "+sourceRoot.name+"/"+source.name+" -> "+targetRoot.name+" at "+target.name+" child "+index+"/"+target.childCount);target=target.GetChild(index);}
        return target;
    }

    // Native hazards may delete optional forms in Awake/Start. Match surviving named
    // branches and describe absent renderers as hidden, keeping the shared prefab layout.
    internal static bool TryCorresponding(Transform source,Transform sourceRoot,Transform targetRoot,out Transform target)
    {
        if(!source || !sourceRoot || !targetRoot) {target=null!;return false;}
        if(source==sourceRoot) {target=targetRoot;return true;}
        if(!TryCorresponding(source.parent,sourceRoot,targetRoot,out target)) return false;
        var name=source.name;
        var parent=source.parent;
        if(target.childCount<parent.childCount)
        {
            // Deleting one of several identically named siblings shifts their
            // ordinals. Hide that group instead of binding a different effect.
            int expected=0, actual=0;
            for(int i=0;i<parent.childCount;i++) if(parent.GetChild(i).name==name) expected++;
            for(int i=0;i<target.childCount;i++) if(target.GetChild(i).name==name) actual++;
            if(expected!=actual) return false;
        }
        return TryNamedChild(target,name,SiblingOrdinal(source,name),out target);
    }

    private static int SiblingOrdinal(Transform node,string name)
    {
        var ordinal=0;
        for(var i=0;i<node.GetSiblingIndex();i++) if(node.parent.GetChild(i).name==name) ordinal++;
        return ordinal;
    }

    private static bool TryNamedChild(Transform parent,string name,int ordinal,out Transform target)
    {
        target=parent;
        for(var i=0;i<parent.childCount;i++)
        {
            var child=parent.GetChild(i);
            if(child.name==name && ordinal--==0) {target=child;return true;}
        }
        return false;
    }

#if THOIFNET_TEST
    internal static (string Name,int Ordinal)[] NamedPath(Transform node,Transform root)
    {
        var path=new Stack<(string,int)>();
        for(;node!=root;node=node.parent)
        {
            var name=node.name;
            path.Push((name,SiblingOrdinal(node,name)));
        }
        return path.ToArray();
    }

    internal static bool TryCorresponding((string Name,int Ordinal)[] path,Transform targetRoot,out Transform target)
    {
        target=targetRoot;
        foreach(var (name,ordinal) in path)
            if(!TryNamedChild(target,name,ordinal,out target)) return false;
        return true;
    }
#endif

    private static Transform? FindCampOutline(Transform node,Transform root)
    {
        for(;node!=root;node=node.parent)
            if(node.name=="外轮廓") return node;
        return null;
    }

    private void Track(GameObject root,EntityKind kind,int variant,string key)
    {
        if(!root) return;
        if (kind == EntityKind.Bullet && HeroDualCombatSync.IsProxy(root)) return;
#if THOIFNET_TEST
        if(session.Pilot is {ClownpiecePattern:true} cp && kind==EntityKind.Bullet && cp.ReplacesClownpieceBullet(root))
        {
            SuppressedBullet50Count++;
            return;
        }
        if(ClownpieceDerivedTest.Enabled && ClownpieceDerivedTest.Replaces(root,kind,variant))
        {
            ClownpieceDerivedTest.NoteSuppressed(root,kind);
            return;
        }
        if(session.Pilot is {BossPilot:true} pilot && kind!=EntityKind.Boss &&
            (kind!=EntityKind.Bullet || pilot.OpeningBullet(root))) return;
#endif
        if(kind==EntityKind.CampObject && variant is CampCompass.NativeId or CampCompass.Id) return;
        var instanceId=root.GetInstanceID();
        if(native.ContainsKey(instanceId)) return;
        var prefab=Prefab(kind,variant,key)!;
        if(kind==EntityKind.Player || kind==EntityKind.Boss || kind==EntityKind.Bullet) BattleVisuals.BindRuntime(prefab,root);
        var poolKey=(kind,variant,key);
        Entity? entity=null;
#if THOIFNET_TEST
        bool reuse=reuseProjectileMetadata && kind is (EntityKind.Bullet or EntityKind.Effect or EntityKind.BattleVisual);
        if(reuse && projectileMetadata.TryGetValue(root,out var cached) && cached.PoolKey==poolKey)
        {
            entity=cached;
            reusedProjectileMetadata++;
        }
#endif
        if(!prefabNodes.TryGetValue(prefab,out var sourceNodes))
        {
            var renderers=prefab.GetComponentsInChildren<Renderer>(true);
            sourceNodes=new (Renderer,int,(int Child,int Siblings)[])[renderers.Length];
            var indices=new Stack<(int Child,int Siblings)>();
            for(var i=0;i<renderers.Length;i++)
            {
                var source=renderers[i];source.GetComponents(rendererBuffer);
                // Prefab indices stay constant across instances, even when the
                // native object pool hands us a different set of renderers.
                indices.Clear();
                for(var part=source.transform;part!=prefab.transform;part=part.parent)
                    indices.Push((part.GetSiblingIndex(),part.parent.childCount));
                sourceNodes[i]=(source,rendererBuffer.IndexOf(source),indices.ToArray());
            }
            prefabNodes.Add(prefab,sourceNodes);
        }
        // Aya's column emitter has no visual of its own. Its bullets are tracked
        // individually, so cloning the controller on the guest only costs a spawn.
        if(kind==EntityKind.BattleVisual && sourceNodes.Length==0 && prefab.name=="枫叶柱发射器_无双风神") return;
        var beam=PlayerBeamView.Create(prefab,root,kind,variant);
        var nodes=entity?.Nodes??new VisualNode[sourceNodes.Length];
        for(var i=0;i<nodes.Length;i++)
        {
            var (source,index,path)=sourceNodes[i];
            Transform target;bool matched;
            if(kind is EntityKind.Hazard or EntityKind.CampObject or EntityKind.HeroEncounter) matched=TryCorresponding(source.transform,prefab.transform,root.transform,out target);
            else
            {
                target=root.transform;matched=true;
                foreach(var (child,siblings) in path)
                {
                    if(target.childCount<siblings)
                    {
                        // Losing an earlier child shifts every subsequent index,
                        // including those which still fall within the shorter array.
                        matched=TryCorresponding(source.transform,prefab.transform,root.transform,out target);
                        break;
                    }
                    target=target.GetChild(child);
                }
            }
            if(matched) target.GetComponents(rendererBuffer);
            if(!matched || index>=rendererBuffer.Count) {nodes[i]=new VisualNode(source) {Missing=true};continue;}
            var renderer=rendererBuffer[index];
            var outline=kind==EntityKind.CampObject?FindCampOutline(renderer.transform,root.transform):null;
#if THOIFNET_TEST
            if(entity==null || nodes[i].Missing || nodes[i].Renderer!=renderer || nodes[i].Rig!=null ||
                nodes[i].Sprite==null && nodes[i].CaptureMaterial!=renderer.sharedMaterial)
#endif
                nodes[i]=new VisualNode(renderer,outline is not null || beam!=null && beam.Local(renderer.transform)) {CampOutline=outline};
        }
        rendererBuffer.Clear();
        if(kind is EntityKind.BattleVisual or EntityKind.Hazard) BindTurret(prefab,nodes);
#if THOIFNET_TEST
        if(Plugin.Isolated && kind==EntityKind.Hazard && nodes.Any(n=>n.Missing)) Plugin.Log.LogInfo("DYNAMIC HAZARD "+root.name+" hidden="+nodes.Count(n=>n.Missing)+"/"+nodes.Length);
#endif
        if(nodes.Length>512) throw new InvalidOperationException("Prefab contains too many visual nodes: "+root.name);
        if(entity==null)
        {
            entity=new Entity {Root=root,Kind=kind,Variant=variant,Key=key,PoolKey=poolKey,Nodes=nodes,Description=new Pose[nodes.Length],Baseline=new SnapshotPose[nodes.Length],QuietFrames=new byte[nodes.Length]};
#if THOIFNET_TEST
            if(reuse)
            {
                projectileMetadata.Remove(root);
                projectileMetadata.Add(root,entity);
            }
#endif
        }
#if THOIFNET_TEST
        var previousId=entity.Id;
#endif
        entity.Id=++nextId;entity.Beam=beam;
        entity.Attached=(kind==EntityKind.BattleVisual || kind==EntityKind.Equipment) && AttachedToActor(root, variant);
        entity.DetachTime=float.PositiveInfinity;entity.Draining=false;entity.BeamWasActive=false;
        entity.BindVisual();
        for(var i=0;i<nodes.Length;i++)
        {
            var node=nodes[i];
            node.SpriteRevision=0;entity.QuietFrames[i]=0;
            if(!node.Missing) {node.SpriteAsset=null;node.SpriteName="";}
            entity.Description[i]=Capture(node,CaptureVisibility(node),entity);entity.Baseline[i]=Wire(entity.Description[i]);
        }
#if THOIFNET_TEST
        if(previousId!=0 && entity.Id<=previousId) throw new InvalidOperationException("Reused projectile must receive a new network ID");
#endif
        native.Add(instanceId,entity);
        if(entity.HighRate) criticalEntities.Add(entity);
        else regularEntities.AddLast(entity.RegularLink??=new LinkedListNode<Entity>(entity));
        if(entity.Attached) attachedEntities.Add(entity);
        if(entity.Beam!=null) beamEntities.Add(entity);
        if(!session.Connected) return;
        var w=session.BeginMessage(Message.Spawn);
        w.Put(session.Epoch);w.Put(entity.Id);w.Put((byte)kind);w.Put(variant);w.Put(key);w.Put(entity.Attached);w.Put(Time.realtimeSinceStartup);w.Put((ushort)nodes.Length);
        for(var i=0;i<nodes.Length;i++) Protocol.WriteSpawnNode(w,entity.Baseline[i],entity.Description[i].Sprite);
        w.Put((ushort)(beam?.Count??0));
        if(beam!=null) for(var i=0;i<beam.Count;i++) Protocol.WriteBeam(w,beam.Capture(i));
#if THOIFNET_TEST
        if(session.Host)
        {
            var traffic=TrafficFor(kind,variant,key);
            traffic.SpawnCount++;traffic.SpawnBytes+=w.Length;
        }
#endif
        session.SendWritten(Message.Spawn,entity.LifecycleChannel);
#if THOIFNET_TEST
        if(kind==EntityKind.Bullet && variant==50 && session.Pilot is {ClownpiecePattern:true}) OldBullet50SpawnCount++;
        if(kind==EntityKind.Bullet && (variant==(int)EnumBullet.A6 || variant==(int)EnumBullet.A75) && session.Pilot is {OutputPilot:true}) IceRegistrations++;
        if(kind==EntityKind.Bullet && variant==SuikaPatternTest.Fireball && (ContentTest.Baseline || session.Pilot is {BossPilot:true}))
        {
            RegisteredFireballs++;
            if(SuikaPatternTest.Enabled) SuikaPatternTest.Registered(root,entity.Id);
        }
        if(Wp3ProjectileTest.Enabled) Wp3ProjectileTest.Register(session.Epoch,entity.Id,kind,variant,key,nodes.Length,beam?.Count??0);
#endif
    }

    internal void Recycled(GameObject root)
    {
        if(session.Host) equipmentSpawns.Remove(root);
        if(session.Host && native.ContainsKey(root.GetInstanceID())) RemoveNative(root.GetInstanceID());
    }

    private void WriteDespawn(uint id,float stamp)
    {
        var w=session.BeginMessage(Message.Despawn);
        w.Put(session.Epoch);w.Put(id);w.Put(stamp);
    }

    private static Pose CaptureVisibility(VisualNode node)
    {
        if(node.Missing) return new Pose {Sprite=node.SpriteName,Particles=1};
        var sprite=node.Sprite;
        var asset=sprite!=null?sprite.sprite:null;
        if(asset ? asset!=node.SpriteAsset : node.SpriteName.Length!=0)
        {
            node.SpriteAsset=asset;
            node.SpriteName=asset!=null?asset.name:"";
        }
        // P1 toggles the native outline subtree. Read visibility outside it so P2
        // can select an outline whose renderers are nested under that root.
        var outline=node.CampOutline;
        bool active=outline!=null && outline.parent ? outline.parent.gameObject.activeInHierarchy : node.Object.activeInHierarchy;
        var particle=node.Particle;
        return new Pose {Active=active,Sprite=node.SpriteName,
            Particles=particle!=null?(byte)(1|(particle.isPlaying?2:0)|(particle.isEmitting?4:0)|(particle.main.loop?8:0)|
                (particle.main.startSize.mode==ParticleSystemCurveMode.Constant && particle.main.startSize.constant==0?16:0)):(byte)0};
    }

    private static Pose Capture(VisualNode node)=>Capture(node,CaptureVisibility(node));

    private static bool NeedsFullPose(in Pose previous,in Pose current,bool refresh)=>
        previous.Active || current.Active || previous.Particles!=current.Particles || previous.Sprite!=current.Sprite || refresh;

    private static Pose Capture(VisualNode node,Pose pose,Entity? entity=null)
    {
        if(node.Missing)
        {
            pose.Rotation=Quaternion.identity;pose.Scale=Vector3.one;pose.Color=Color.white;
            return pose;
        }
        var color=Color.white;
        var sprite=node.Sprite;
        var rig=node.Rig;
        if(sprite!=null) color=sprite.color;
        if(node.AlphaBlock is MaterialPropertyBlock alpha)
        {
            node.Renderer.GetPropertyBlock(alpha);
            if(alpha.HasProperty(MainAlpha)) color.a=alpha.GetFloat(MainAlpha);
            else if(node.Renderer.sharedMaterial is Material material && material && material.HasProperty(MainAlpha))
                color.a=material.GetFloat(MainAlpha);
        }
        if(rig!=null && rig.Skeleton!=null) color=new Color(rig.Skeleton.R,rig.Skeleton.G,rig.Skeleton.B,rig.Skeleton.A);
        var track=rig!=null?rig.AnimationState?.GetCurrent(0):null;
        pose.Position=node.Local?node.Transform.localPosition:node.Transform.position;
        pose.Rotation=node.Local?node.Transform.localRotation:node.Transform.rotation;
        pose.Scale=node.Local?node.Transform.localScale:node.Transform.lossyScale;
        pose.Color=color;pose.Visible=node.CampOutline is null && node.Renderer.enabled && pose.Active;
        pose.FlipX=sprite!=null && sprite.flipX;pose.FlipY=sprite!=null && sprite.flipY;
        // Spine's empty mixing entry is not a numbered skeleton animation.
        if(track?.Animation!=null && node.Animations.TryGetValue(track.Animation.Name,out pose.AnimationId))
        {
            pose.AnimationTime=track.TrackTime;
            pose.Loop=track.Loop;
        }
        pose.TurretAngle=node.Turret?.Rotation;
        if(entity?.Kind==EntityKind.CampObject && rig!=null && CoopSession.CampScene is HeroRun run)
            run.Trade.GuestServicePose(entity.Variant,run.Personal(2),rig,node.Animations,ref pose);
        return pose;
    }

    private void Header(bool critical,bool hasHeader)
    {
        packet.Reset();packet.Put((byte)Message.Snapshot);
        Protocol.WriteSnapshotHeader(packet,session.Epoch,tick,++packetSequence,sampleTime,critical,hasHeader);
        if(!hasHeader) return;
        var camera=Camera.main;
        var basis=CameraFollow.Instance.transform.position;
        PutVector(packet,basis);
        PutVector(packet,camera.transform.position-basis);
        packet.Put(battleFocus.Active?nativeCameraSize:camera.orthographicSize);
        Protocol.WriteBattleFocus(packet,battleFocus);
        // ConveyorManager tweens are driven by boss scripts that only the host
        // runs. Keep the current speed in the sequenced world sample so that
        // a lost reversal/stop is repaired without a reliable per-frame stream.
        var conveyor = ConveyorManager.Instance;
        packet.Put(HeroDualCombatBridge.HostSingleP1Active && conveyor ? conveyor.CurSpeed : 0f);
        // ReadSnapshot always consumes exactly two anchors, including the frame
        // after a terminal transition has already released a player or the arena.
        var primary = ActorContexts.Primary?.Player;
        var secondary = ActorContexts.Actors.Count > 1 ? ActorContexts.Actors[1].Player : null;
        var first = primary != null ? primary.transform.position : Vector3.zero;
        var second = secondary != null ? secondary.transform.position : HeroDualCombatSync.Anchor ?? first;
#if THOIFNET_TEST
        if(session.Pilot is {} pilot && (pilot.BossPilot || pilot.ClownpiecePattern)) second=pilot.PeerAnchor;
#endif
        PutVector(packet,first);
        PutVector(packet,second);
    }

    private LinkedListNode<Entity>? regularResume;
    private int regularResumeNode;
    private IEnumerable<Entity> ResumeRegularEntities()
    {
        var start=regularResume??regularEntities.First;
        if(start==null) yield break;
        var current=start;
        do
        {
            yield return current.Value;
            current=current.Next??regularEntities.First!;
        } while(current!=start);
    }

    private void Broadcast(bool critical,float time)
    {
        var maxPacket=session.MaxSnapshotSize;
        var packetsLeft=critical?int.MaxValue:session.RegularSnapshotBudget(maxPacket)/maxPacket;
        if(packetsLeft==0) return;
#if THOIFNET_TEST
        if(!critical && Wp0MeasurementTest.Enabled) Wp0MeasurementTest.Snapshots.Resumed=regularResume!=null;
#endif
        sampleTime=time;tick++;
        var header=true;
        uint sweep=critical?++criticalSweep:++regularSweep;
        bool reduced=critical && session.ReducedVisualRate;
#if THOIFNET_TEST
        if(Plugin.Isolated && CoopSession.InBossFlow && tick==120)
        {
            Diagnostics.Capture();
            if(IntegrationTest.AutomaticCapture("host")) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"host.png"));
        }
#endif
        foreach(var entity in critical?(IEnumerable<Entity>)criticalEntities:ResumeRegularEntities())
        {
            // Spread visual poses over three ticks. Camera, anchors, player
            // physics, beam controls and reliable lifetimes keep their cadence.
            if(reduced && (sweep+entity.Id)%3!=0) continue;
            int groupCount=0,countPosition=0;
            var count=entity.PoseCount;
            for(var i=!critical && entity.RegularLink==regularResume && regularResume!=null?regularResumeNode:0;i<count;i++)
            {
                var node=entity.Nodes[i];var old=entity.Description[i];
                bool refresh=((reduced?sweep/3:sweep)+entity.Id+(uint)i)%(critical && !reduced?30u:10u)==0;
                var pose=old;
                if(entity.Maple)
                {
                    node.Transform.GetPositionAndRotation(out pose.Position,out pose.Rotation);
                    // Stagger straight columns over two ticks. Send every turn as soon
                    // as the vortex takes over, including the first change of heading.
                    if(old.Rotation==pose.Rotation)
                    {
                        // Keep the even sweep containing the stationary refresh.
                        if(!reduced && ((sweep+entity.Id)&1)!=0) continue;
                        pose.Rotation=old.Rotation;
                    }
                }
                else
                {
                    bool hasRenderer=node.Renderer!=null;
                    if(hasRenderer) pose=CaptureVisibility(node);
                    else {pose.Active=false;pose.Visible=false;pose.Particles=1;}
                    if(!NeedsFullPose(old,pose,refresh)) continue;
                    if(hasRenderer) pose=Capture(node,pose,entity);
                }
                var spriteChanged=old.Sprite!=pose.Sprite;
                var quiet=entity.QuietFrames[i];
                bool unchanged=old.Position.Equals(pose.Position) && old.Scale.Equals(pose.Scale) &&
                    old.Rotation.Equals(pose.Rotation) && old.Color.Equals(pose.Color) && old.Active==pose.Active &&
                    old.Visible==pose.Visible && old.FlipX==pose.FlipX && old.FlipY==pose.FlipY && old.Sprite==pose.Sprite &&
                    old.AnimationId==pose.AnimationId && old.AnimationTime==pose.AnimationTime && old.Loop==pose.Loop &&
                    old.Particles==pose.Particles && old.TurretAngle==pose.TurretAngle;
                var nextQuiet=unchanged?(byte)Math.Min(2,quiet+1):(byte)0;
                // Send the first stationary sample to stop extrapolation, then spread
                // stationary refreshes out over 0.5 seconds.
                if(unchanged && quiet!=0 && !refresh) {entity.QuietFrames[i]=nextQuiet;continue;}
                nodePacket.Reset();
                var wire=Wire(pose);
                bool compact=entity.Maple && quiet<2 && Protocol.TryWriteMaple(nodePacket,entity.Id,wire,entity.Baseline[i]);
                if(!compact)
                {
                    // Wind recognizes its first move by exact equality with its spawn.
                    bool packedXY=!entity.Wind && Protocol.FitsPackedXY(wire);
                    Protocol.WriteNodeHeader(nodePacket,i,quiet>=2,packedXY,pose.TurretAngle);
                    Protocol.WritePose(nodePacket,wire,entity.Baseline[i],packedXY:packedXY);
                }
                if(header) {Header(critical,critical);header=false;}
                if(packet.Length+nodePacket.Length+(!compact && groupCount==0?6:0)>maxPacket)
                {
                    session.Snapshot(packet,critical);
                    if(--packetsLeft==0)
                    {
#if THOIFNET_TEST
                        if(Wp0MeasurementTest.Enabled) Wp0MeasurementTest.Snapshots.Cut=true;
#endif
                        regularResume=entity.RegularLink;regularResumeNode=i;return;
                    }
                    Header(critical,false);groupCount=0;
                }
                if(spriteChanged) SendSprite(entity.Id,i,++node.SpriteRevision,time,pose.Sprite);
                entity.Description[i]=pose;entity.QuietFrames[i]=nextQuiet;
                bool groupHeader=!compact && groupCount==0;
                if(groupHeader) {countPosition=packet.Length;packet.Put((ushort)0);packet.Put(entity.Id);}
                packet.Put(nodePacket.Data,0,nodePacket.Length);
#if THOIFNET_TEST
                if(session.Host)
                {
                    var traffic=TrafficFor(entity.Kind,entity.Variant,entity.Key);
                    traffic.SnapshotNodes++;
                    traffic.SnapshotNodeBytes+=nodePacket.Length+(groupHeader?6:0);
                }
#endif
                if(compact) continue;
                int end=packet.Length;
                packet.SetPosition(countPosition);packet.Put((ushort)++groupCount);packet.SetPosition(end);
            }
        }
        if(header && critical) {Header(true,true);header=false;}
        if(!header) session.Snapshot(packet,critical);
        if(critical) BroadcastBeams();
        else regularResume=null;
    }
    private uint criticalSweep,regularSweep;
    private void SendSprite(uint id,int index,uint revision,float time,string name)
    {
        var w=session.BeginMessage(Message.Visual);
        Protocol.WriteVisual(w,session.Epoch,id,(ushort)index,revision,time,name);
        session.SendWritten(Message.Visual);
    }
    private void BeamHeader(float? replyTime=null)
    {
        packet.Reset();packet.Put((byte)Message.PlayerBeam);packet.Put(session.Epoch);packet.Put(tick);packet.Put(replyTime??sampleTime);
    }
    private void BroadcastBeams()
    {
        foreach(var entity in beamEntities)
        {
            var beam=entity.Beam!;
            var active=beam.Active;var changed=active!=entity.BeamWasActive;
            if(!active && !changed && tick%30!=0) continue;
            entity.BeamWasActive=active;BeamHeader();
            for(var i=0;i<beam.Count;i++)
            {
                nodePacket.Reset();nodePacket.Put(entity.Id);nodePacket.Put((ushort)i);Protocol.WriteBeam(nodePacket,beam.Capture(i));
                if(packet.Length+nodePacket.Length>session.MaxSnapshotSize) {session.Beam(packet,changed);BeamHeader();}
                packet.Put(nodePacket.Data,0,nodePacket.Length);
            }
            session.Beam(packet,changed);
        }
        if(HeroDualCombatSync.LaserReplyTime is float time)
        {
            BeamHeader(time);
            if(HeroDualCombatSync.WriteLaserReplies(packet)) session.Beam(packet,false);
        }
    }
    internal void ReadSpawn(NetDataReader reader)
    {
        Protocol.Require(reader,13);
        var epoch=reader.GetUInt();var id=reader.GetUInt();var kind=(EntityKind)reader.GetByte();var variant=reader.GetInt();
        var key=Protocol.ReadString(reader,128);Protocol.Require(reader,1);var attached=reader.GetBool();var time=Protocol.Float(reader);Protocol.Require(reader,2);var count=reader.GetUShort();
        if(count>512 || kind<EntityKind.Player || kind>EntityKind.HeroEncounter ||
            kind==EntityKind.HeroEncounter && (variant<0 || attached) ||
            kind==EntityKind.BattleVisual && (variant<0 || variant>2)) throw new InvalidDataException("Invalid entity descriptor");
        // During preparation, the visual registry can be rebuilt before the epoch advances.
        if(epoch!=session.Epoch || !session.WorldActive) {reader.SkipBytes(reader.AvailableBytes);return;}
        if(kind==EntityKind.HeroEncounter && (!CoopSession.InHeroFlow || variant>=HoreModeSettings.Instance.Data3s.Count))
            throw new InvalidDataException("Invalid entity descriptor");
        var poolKey=(kind,variant,key);
        var profile=Profile(poolKey);
        Entity entity;
        if(pool.TryTake(poolKey,out entity!))
        {
            ReusedReplicas++;poolHits++;profile.Hits++;
            if(entity.Baseline.Length!=count) throw new InvalidDataException("Prefab node count changed");
            if(entity.RetryIdle)
            {
                entity.RetryIdle=false;retryIdleHits++;
                foreach(var node in entity.Nodes)
                    if(node.Rig!=null) node.Rig.BeforeApply+=node.BeforeApply;
            }
            // A prebuilt replica still has its original prefab state. Reset presentation state
            // only when this object has already drawn a previous entity.
            if(!entity.Prebuilt)
            {
                Array.Clear(entity.Ticks,0,entity.Ticks.Length);
                entity.BeamWasActive=false;entity.QueuedAt=0;
                foreach(var node in entity.Nodes)
                {
                    node.Applied=false;node.Missing=false;node.AppliedParticles=255;
                    node.LastRigTime=-1;node.TransformFrame=-1;
                    node.PresentedTime=0;node.Last=default;node.LastLocomotion=0;node.LocomotionTime=0;
                    // Otherwise a sprite from the previous life can remain visible while the
                    // replacement from this spawn is still resolving.
                    node.AppliedSprite="";node.SpriteName="";node.SpriteAsset=null;
                    if(node.Sprite!=null) node.Sprite.sprite=null;
                }
            }
        }
        else
        {
            poolMisses++;profile.ColdMisses++;
            entity=new Entity {PoolKey=poolKey,Profile=profile,Description=new Pose[count],Baseline=new SnapshotPose[count],Ticks=new uint[count],Kind=kind,Variant=variant};
            entity.Buffers=new PoseBuffer[entity.PoseCount];
        }
        entity.SpawnDecodedAt=Time.realtimeSinceStartup;entity.MeasuredVisible=false;
#if THOIFNET_TEST
        entity.SpawnEpoch=epoch;
#endif
        entity.Presented=false;entity.Id=id;entity.Kind=kind;entity.Variant=variant;entity.Key=key;entity.BirthTime=time;entity.DeathTime=float.PositiveInfinity;entity.Attached=attached;entity.DetachTime=float.PositiveInfinity;entity.Draining=false;
        // A reused entity keeps its GameObject; its retry budget belongs to the new instance's
        // creation, not to the previous life's failures.
        entity.CreationAttempts=0;entity.RetryAt=0;
        if(entity.Sprites.Length!=count) entity.Sprites=new SpriteTimeline[count];
        for(var i=0;i<count;i++)
        {
            var (basis,sprite)=Protocol.ReadSpawnNode(reader);entity.Baseline[i]=basis;
            if(entity.Root!=null) entity.Nodes[i].Animations.Validate(basis.AnimationId,id,i);
            entity.Sprites[i].Reset(time,sprite);
            entity.Description[i]=FromWire(basis);
        }
        Protocol.Require(reader,2);var beamCount=reader.GetUShort();
        if(beamCount>128) throw new InvalidDataException("Too many beam controls");
        if(entity.Root!=null && (entity.Beam?.Count??0)!=beamCount) throw new InvalidDataException("Player beam layout differs");
        // Protocol 23 puts the beam count after the node descriptors. Decode those
        // first so each history is allocated at its final capacity.
        entity.BindVisual();
        int capacity=PoseBuffer.IsCritical(kind,beamCount,entity.MovementTrail)?PoseHistory.CriticalCapacity:PoseHistory.OrdinaryCapacity;
        if(entity.BeamBuffers.Length!=beamCount) {entity.BeamBuffers=new PoseBuffer[beamCount];entity.BeamTicks=new uint[beamCount];}
        bool nodesRepaired=PoseBuffer.PrepareForSpawn(entity.Buffers,capacity);
        bool beamsRepaired=PoseBuffer.PrepareForSpawn(entity.BeamBuffers,PoseHistory.CriticalCapacity);
        if(nodesRepaired || beamsRepaired)
        {
            capacityMismatches++;
            Plugin.Log.LogWarning($"Pooled pose capacity mismatch for {poolKey}: node capacity {capacity}, beam capacity {PoseHistory.CriticalCapacity}; replaced mismatched histories");
        }
        for(var i=0;i<entity.Buffers.Length;i++) entity.Buffers[i].Push(time,entity.Description[i]);
        Array.Clear(entity.BeamTicks,0,entity.BeamTicks.Length);
        for(var i=0;i<beamCount;i++) entity.BeamBuffers[i].Push(time,BeamPose(Protocol.ReadBeam(reader)));
        if(replicas.Count>=4096 || replicas.ContainsKey(id)) throw new InvalidDataException("Invalid entity lifecycle");
        replicas.Add(id,entity);
#if THOIFNET_TEST
        if(kind==EntityKind.Bullet && variant==50 && session.Pilot is {ClownpiecePattern:true}) OldBullet50SpawnCount++;
        if(kind==EntityKind.Bullet && (variant==(int)EnumBullet.A6 || variant==(int)EnumBullet.A75) && session.Pilot is {OutputPilot:true}) IceRegistrations++;
        if(kind==EntityKind.Bullet && variant==SuikaPatternTest.Fireball && (ContentTest.Baseline || session.Pilot is {BossPilot:true})) RegisteredFireballs++;
        if(Wp3ProjectileTest.Enabled) Wp3ProjectileTest.Register(epoch,id,kind,variant,key,count,beamCount);
#endif
        if(entity.Kind==EntityKind.Player && entity.Root!=null)
            foreach(var action in session.Actions.History(variant)) ValidateAction(entity,action);
        if(entity.Prebuilt)
        {
            entity.Prebuilt=false;prebuiltHits++;profile.PrebuiltHits++;
            if(kind==EntityKind.Player)
            {
                var binding=Stopwatch.GetTimestamp();
                BindPlayer(entity,prefabs[poolKey]);
                profile.Task(profile.Stage(ReplicaCreationStage.NodeBind,Stopwatch.GetTimestamp()-binding));
            }
        }
        if(entity.Root==null)
        {
            entity.QueuedAt=Time.realtimeSinceStartup;
            var priority=kind is EntityKind.Player or EntityKind.Boss or EntityKind.Equipment or EntityKind.CampObject or EntityKind.HeroEncounter ||
                kind==EntityKind.BattleVisual && (attached || beamCount>0);
            (priority?priorityCreation:creation).Enqueue(id);
        }
        if(kind==EntityKind.Hazard) ReceivedHazards++;
    }
    private void CreateReplica(Entity entity,GameObject prefab,GameObject template,bool warm=false)
    {
        var started=Stopwatch.GetTimestamp();
        var profile=entity.Profile;
        var count=entity.Baseline.Length;
        var cloneName=template.name;
        if(replicaRoot==null)
        {
            replicaRoot=new GameObject("THOIFNet-Visuals");
            Object.DontDestroyOnLoad(replicaRoot);
        }
        var container=new GameObject("THOIFNet-Entity");container.SetActive(false);container.transform.SetParent(replicaRoot!.transform);
        // Ownership window: from here on the container and everything below it belong to this call
        // alone. A failure releases exactly this container - not the root, not another replica, not
        // the pool - and rethrows, so the caller decides whether the cause is worth retrying.
        try
        {
            var clone=Object.Instantiate(template,container.transform);clone.name=cloneName;
            var binding=Stopwatch.GetTimestamp();
            profile.Stage(ReplicaCreationStage.Instantiate,binding-started);
            var spineBefore=profile.StageTotal(ReplicaCreationStage.SpineInit);
            entity.Beam=PlayerBeamView.Create(prefab,clone,entity.Kind,entity.Variant,visualOnly:true);
            var beamCount=entity.Beam?.Count??0;
            if(warm) {entity.BeamBuffers=new PoseBuffer[beamCount];entity.BeamTicks=new uint[beamCount];}
            else if(beamCount!=entity.BeamBuffers.Length) throw new InvalidDataException("Player beam layout differs");
            clone.GetComponentsInChildren(true,rendererBuffer);
            if(rendererBuffer.Count!=count) throw new InvalidDataException("Client prefab renderer layout differs");
            if(entity.Kind==EntityKind.Player)
            {
                var playerRig=Corresponding(prefab.GetComponentInChildren<PlayerSpine>(true).Anim.transform,prefab.transform,clone.transform);
                entity.PlayerFacingNode=rendererBuffer.IndexOf(playerRig.GetComponent<Renderer>());
                if(CoopSession.CampScene != null) entity.CampPlayerRenderer=playerRig.GetComponent<Renderer>();
            }
            var nodes=new VisualNode[count];
#if THOIFNET_TEST
            bool demoProjectile=entity.Kind==EntityKind.Bullet && session.Pilot is {DemoPlay:true};
#endif
            for(var i=0;i<count;i++)
            {
                var renderer=rendererBuffer[i];
                var outline=entity.Kind==EntityKind.CampObject?FindCampOutline(renderer.transform,clone.transform):null;
                var node=new VisualNode(renderer,outline is not null || entity.Beam!=null && entity.Beam.Local(renderer.transform),profile) {CampOutline=outline};
                nodes[i]=node;nodesByRenderer.TryAdd(renderer,node);
#if THOIFNET_TEST
                node.DemoProjectile=demoProjectile;
                if(demoProjectile && renderer is TrailRenderer trail)
                {
                    node.TrailEmitting=trail.emitting;
                    trail.emitting=false;
                }
#endif
                if(node.SpriteAsset!=null)
                {
                    sprites[node.SpriteName]=node.SpriteAsset;
                    SceneEnvironment.RegisterSprite(node.SpriteAsset,registerName:false);
                }
            }
            if(entity.Kind is EntityKind.BattleVisual or EntityKind.Hazard) BindTurret(prefab,nodes);
            foreach(var node in nodes)
            {
                node.BeamDriven=entity.Beam!=null && entity.Beam.Controls(node.Transform);
                var parentRenderer=node.Transform.parent.GetComponentInParent<Renderer>(true);
                node.ParentDriven=parentRenderer!=null || entity.Beam!=null;
                if(parentRenderer!=null && nodesByRenderer.TryGetValue(parentRenderer,out var parent)) node.ParentNode=parent;
            }
            foreach(var node in nodes) if(node.Rig!=null) {node.Rig.clearStateOnDisable=false;node.Rig.enabled=false;node.Rig.UpdateTiming=UpdateTiming.ManualUpdate;node.Rig.UpdateMode=UpdateMode.FullUpdate;node.Rig.BeforeApply+=node.BeforeApply;}
            for(var i=0;i<count;i++) nodes[i].Renderer.gameObject.SetActive(false);
            entity.Nodes=nodes;
            if(!warm)
            {
                // Spawn and snapshot packets may precede the prefab. Beam phase bytes use separate buffers.
                for(int i=0;i<count;i++)
                {
                    nodes[i].Animations.Validate(entity.Description[i].AnimationId,entity.Id,i);
                    if(i<entity.Buffers.Length) entity.Buffers[i].ValidateAnimations(nodes[i].Animations,entity.Id,i);
                }
                if(entity.Kind==EntityKind.Player)
                    foreach(var action in session.Actions.History(entity.Variant)) ValidateAction(entity,action);
            }
            if(entity.Kind==EntityKind.Player && entity.Variant==2)
            {
                var settings=prefab.GetComponentInChildren<PlayerShoot>(true).ShootDataSetting;
                var node=nodes[entity.PlayerFacingNode];
                entity.FireSettings=settings;
                node.FireHand=node.Rig!.Skeleton.FindBone(settings.Hand.GetComponent<SkeletonUtilityBone>().boneName);
                node.FireHead=node.Rig.Skeleton.FindBone(settings.Head.GetComponent<SkeletonUtilityBone>().boneName);
                var muzzle=settings.FZ.transform;
                var circle=muzzle.GetChild(0);
                entity.FireCircle=Corresponding(circle,prefab.transform,clone.transform);
                entity.FireCircleRotation=circle.localRotation;
                var muzzleNodes=new List<(VisualNode,Vector3,Quaternion,Vector3)>();
                foreach(var renderer in circle.GetComponentsInChildren<ParticleSystemRenderer>(true))
                {
                    var source=renderer.transform;
                    var target=Corresponding(source,prefab.transform,clone.transform).GetComponent<ParticleSystemRenderer>();
                    var visual=Array.Find(nodes,item=>item.Renderer==target)!;
                    visual.FireCircleNode=true;
                    if(renderer.sharedMaterial==null) continue;
                    var particles=visual.Particle!;
                    var collision=particles.collision;collision.enabled=false;
                    var trigger=particles.trigger;trigger.enabled=false;
                    muzzleNodes.Add((visual,source.localPosition,source.localRotation,source.localScale));
                }
                entity.FireMuzzle=muzzleNodes.ToArray();
#if THOIFNET_TEST
                FireStartupTest.Assets(settings,node.FireHand,node.FireHead,entity.FireMuzzle.Length);
#endif
            }
            if(!warm && entity.Kind==EntityKind.Player) BindPlayer(entity,prefab);
            profile.Stage(ReplicaCreationStage.NodeBind,Stopwatch.GetTimestamp()-binding-
                (profile.StageTotal(ReplicaCreationStage.SpineInit)-spineBefore));
        }
        catch
        {
            // entity.Root is still null, so this entity stays "not created" and cannot be presented
            // half-built. The container is the only object this call made.
            entity.Nodes=Array.Empty<VisualNode>();entity.Beam=null;
            Object.Destroy(container);
            throw;
        }
        finally {rendererBuffer.Clear();nodesByRenderer.Clear();}
        entity.Root=container;
        profile.Task(Stopwatch.GetTimestamp()-started,warm);
        if(warm) return;
#if THOIFNET_TEST
        if(entity.Kind==EntityKind.Boss && CoopSession.HeroInFlow?.Level==5201)
            Plugin.Log.LogInfo($"S7 dream replica prefab={entity.Key} nodes={entity.Nodes.Length}");
        if(entity.Kind==EntityKind.HeroEncounter) Plugin.Log.LogInfo($"S7 replica row={entity.Variant} prefab={entity.Key} nodes={entity.Nodes.Length}");
#endif
        CreatedReplicas++;coldReplicas++;
        renderMetrics[RenderStream(entity),(int)entity.Kind].Created((Time.realtimeSinceStartup-entity.SpawnDecodedAt)*1000);
    }

    private void BindPlayer(Entity entity,GameObject prefab)
    {
        var rig=entity.Nodes[entity.PlayerFacingNode].Rig!;
        // Visual replicas have no Player.UpdateSkin. Both co-op modes use the full ice crystals.
        rig.Skeleton.SetSkin("冰晶/全冰晶");
        rig.Skeleton.SetSlotsToSetupPose();
        if(entity.Variant==2 && CoopSession.CampScene!=null) campReplica=rig;
        if(entity.Variant!=2 || !HeroDualCamp.RenderingLocal) PlayerMarkers.Bind(entity.Variant,rig);
        if(entity.Variant==2) session.Prediction.Configure(prefab.GetComponentInChildren<Player>(true));
    }
#if THOIFNET_TEST
    internal GameObject? PilotBulletPrefab(int type)=>LoadPrefab(EntityKind.Bullet,type,"");
    internal GameObject? PilotEffectPrefab(int type)=>LoadPrefab(EntityKind.Effect,type,"");
    internal GameObject PilotTemplate(GameObject prefab)=>
        BuildTemplate(prefab,otherCreation,warm:false,replicaLifetime.EpochGeneration).GetAwaiter().GetResult()!;
#endif
    private async Task<GameObject?> BuildTemplate(GameObject prefab,ReplicaCreationProfile profile,bool warm,int generation)
    {
        if(TryTemplate(prefab,out var existing)) return existing;
        var started=Stopwatch.GetTimestamp();
        var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
        if(templateRoot==null)
        {
            templateRoot=new GameObject("THOIFNet-Templates");
            Object.DontDestroyOnLoad(templateRoot);
            templateRoot.SetActive(false);
        }
        var template=Object.Instantiate(prefab,templateRoot!.transform);
        var published=false;
        long elapsed=0;
        try
        {
            var components=template.GetComponentsInChildren<Component>(true);
            // RequireComponent can prevent removal of physics until the dependent scripts are gone.
            for(var pass=0;pass<2;pass++)
            foreach(var component in components)
            {
                if((component is Collider2D or Rigidbody2D)!=(pass==1)) continue;
                if(warm && Stopwatch.GetTimestamp()-started>=Stopwatch.Frequency/500)
                {
                    var slice=Stopwatch.GetTimestamp()-started;
                    elapsed+=slice;profile.Task(slice,warm:true);
                    await Task.Yield();
                    if(!PrewarmCurrent(generation)) return null;
                    if(TryTemplate(prefab,out existing)) return existing;
                    started=Stopwatch.GetTimestamp();
                }
                switch(component)
                {
                    case Transform transform: transform.gameObject.SetActive(true);break;
                    case MonoBehaviour script when script is not SkeletonAnimation: Object.DestroyImmediate(script);break;
                    case Collider2D collider: Object.DestroyImmediate(collider);break;
                    case Rigidbody2D body: Object.DestroyImmediate(body);break;
                    case Animator animator: animator.enabled=false;break;
                    case UnityEngine.Animation animation: animation.enabled=false;break;
                    case ParticleSystem particle: var main=particle.main;main.stopAction=ParticleSystemStopAction.None;break;
                    case TrailRenderer trail: trail.autodestruct=false;break;
                }
            }
            visualTemplates.Add(prefab,(template,replicaLifetime.SceneGeneration,scene));
            published=true;
            var finalSlice=Stopwatch.GetTimestamp()-started;
            profile.Stage(ReplicaCreationStage.TemplateSanitize,elapsed+finalSlice);
            profile.Task(finalSlice,warm);
            return template;
        }
        finally {if(!published && template!=null) Object.Destroy(template);}
    }
    private bool TryTemplate(GameObject prefab,out GameObject template)
    {
        if(visualTemplates.TryGetValue(prefab,out var entry))
        {
            template=entry.Root;
            if(retryTemplates.Remove(prefab)) retryTemplateHits++;
            return true;
        }
        template=null!;
        return false;
    }
    internal void ReadEffectState(NetDataReader reader)
    {
        Protocol.Require(reader,13);var epoch=reader.GetUInt();var id=reader.GetUInt();var time=Protocol.Float(reader);var draining=reader.GetBool();
        if(epoch==session.Epoch && replicas.TryGetValue(id,out var entity)) {entity.DetachTime=time;entity.Draining=draining;}
    }
    internal void ReadDespawn(NetDataReader reader)
    {
        Protocol.Require(reader,12);var epoch=reader.GetUInt();var id=reader.GetUInt();var time=Protocol.Float(reader);
        if(epoch==session.Epoch && replicas.TryGetValue(id,out var entity)) entity.DeathTime=time;
    }
    private void ReleaseReplica(uint id)
    {
        var entity=replicas[id];
#if THOIFNET_TEST
        if(Wp3ProjectileTest.Enabled) Wp3ProjectileTest.Retired(entity.Root!=null && entity.Root.activeSelf);
#endif
        if(entity.Root!=null)
        {
            entity.Root.SetActive(false);
            entity.Beam?.Invalidate();
            foreach(var node in entity.Nodes)
            {
                if(node.Particle!=null) node.Particle.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
                if(node.Renderer is TrailRenderer trail && trail)
                {
#if THOIFNET_TEST
                    if(node.DemoProjectile) trail.emitting=false;
#endif
                    trail.Clear();
                }
#if THOIFNET_TEST
                // Keep child emitters inactive when the container is reused before Apply.
                if(node.DemoProjectile) node.Object.SetActive(false);
                if(Wp3ProjectileTest.Enabled) Wp3ProjectileTest.Released(node.Particle,node.Renderer);
#endif
                node.AppliedParticles=255;node.LastRigTime=-1;node.LastLocomotion=0;node.Applied=false;node.TransformFrame=-1;node.FireAimApplied=false;
                if(node.Rig!=null) {node.Rig.AnimationState?.ClearTracks();node.Rig.Skeleton?.SetToSetupPose();}
            }
            if(entity.FireCircleApplied) session.FireStartup.ClearedVisual();
            entity.FireCircleApplied=false;
            entity.Profile.PeakIdle=Math.Max(entity.Profile.PeakIdle,
                pool.Return(entity.PoolKey,entity,entity.PoolNodes,PoolPriority(entity.Kind,entity.Variant,entity.Critical)));
        }
        replicas.Remove(id);
    }
    private static ReplicaPoolPriority PoolPriority(EntityKind kind,int variant,bool critical)=>critical?ReplicaPoolPriority.Critical:
        (kind==EntityKind.Effect && variant is 6 or 7 ||
         kind==EntityKind.Bullet && variant is 6 or 50 or 20004 or 20005)
        ?ReplicaPoolPriority.Frequent:ReplicaPoolPriority.Ordinary;

    private static readonly Action<Entity> destroyEvicted=entity=>
    {
        UnbindReplica(entity);
        Object.Destroy(entity.Root);
    };

    private static void UnbindReplica(Entity entity)
    {
        entity.Beam?.Invalidate();
        foreach(var node in entity.Nodes)
            if(node.Rig!=null) node.Rig.BeforeApply-=node.BeforeApply;
    }
    private bool ResetRetryReplica((EntityKind,int,string) key,Entity entity)
    {
        if(entity.Kind is EntityKind.Player or EntityKind.Boss or EntityKind.CampObject or EntityKind.HeroEncounter ||
            !prefabs.TryGetValue(key,out var prefab) || !retryTemplates.Contains(prefab)) return false;
        // Templates contain only presentation components. Actors and scene objects
        // also own local gameplay bindings and are excluded above.
        if(!entity.Root || entity.Root.transform.childCount==0) return false;
        var clone=entity.Root.transform.GetChild(0);
        var template=visualTemplates[prefab].Root.transform;
        UnbindReplica(entity);
        foreach(var node in entity.Nodes)
        {
            // Drop a broken copy with the retiring root instead of carrying
            // a released component into the next attempt.
            if(!node.Renderer || node.Rig is { } rig && (!rig || rig.Skeleton==null || rig.AnimationState==null)) return false;
            if(!TryCorresponding(node.Transform,clone,template,out var original)) return false;
            node.Object.SetActive(false);
            node.Transform.SetLocalPositionAndRotation(original.localPosition,original.localRotation);
            node.Transform.localScale=original.localScale;
            node.Renderer.SetPropertyBlock(null);
            if(node.Sprite!=null) node.Sprite.sprite=null;
            node.SpriteAsset=null;node.SpriteName=node.AppliedSprite="";node.SpriteRevision=0;
            if(node.Particle!=null)
            {
                var main=node.Particle.main;
                main.startSize=node.ParticleSize;main.simulationSpeed=node.ParticleSpeed;
                node.AppliedParticleRate=1;
            }
            if(node.Rig!=null)
            {
                node.Rig.AnimationState.ClearTracks();
                node.Rig.Skeleton.SetToSetupPose();
                node.Rig.ResetLastPositionAndRotation();
                node.Rig.Skeleton.UpdateWorldTransform(Spine.Skeleton.Physics.Reset);
            }
            node.Last=default;node.PresentedTime=0;node.RigCulled=false;node.FirstMesh=true;
        }
        foreach(var particle in clone.GetComponentsInChildren<ParticleSystem>(true))
            particle.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
        foreach(var trail in clone.GetComponentsInChildren<TrailRenderer>(true))
        {
            trail.Clear();
            if(!TryCorresponding(trail.transform,clone,template,out var source) ||
                !source.TryGetComponent<TrailRenderer>(out var originalTrail)) return false;
            trail.emitting=originalTrail.emitting;
        }
        entity.Id=0;entity.RetryIdle=true;
#if THOIFNET_TEST
        entity.SpawnEpoch=0;
#endif
        foreach(var buffer in entity.Buffers) buffer.Clear();
        Array.Clear(entity.Baseline,0,entity.Baseline.Length);
        Array.Clear(entity.Description,0,entity.Description.Length);
        Array.Clear(entity.Sprites,0,entity.Sprites.Length);
        Array.Clear(entity.Ticks,0,entity.Ticks.Length);
        retryIdleRetained++;
        return true;
    }

    internal void ValidateAction(int actor,ActorAction action)
    {
        foreach(var entity in replicas.Values)
            if(entity.Kind==EntityKind.Player && entity.Variant==actor && entity.Root!=null && action.Time<entity.DeathTime)
                ValidateAction(entity,action);
    }

    private static void ValidateAction(Entity entity,ActorAction action)
    {
        if(action.Node>=entity.Nodes.Length)
            throw new InvalidDataException($"Entity {entity.Id}: invalid action node {action.Node}, animation {action.AnimationId}");
        entity.Nodes[action.Node].Animations.Validate(action.AnimationId,entity.Id,action.Node);
    }

    internal void ReadSnapshot(NetDataReader reader,long socketAt)
    {
        var (epoch,frame,sequence,time,critical,hasHeader)=Protocol.ReadSnapshotHeader(reader);
        if(!hasHeader && reader.AvailableBytes==0) throw new InvalidDataException("Empty snapshot fragment");
        if(epoch==session.Epoch) session.Timing.ObservePacket(sequence);
        if(hasHeader)
        {
            var position=GetVector(reader);var shake=GetVector(reader);var size=GetFinite(reader);
            var focus=Protocol.ReadBattleFocus(reader);
            float conveyorSpeed=GetFinite(reader);
            if(Mathf.Abs(conveyorSpeed)>1000) throw new InvalidDataException("Invalid conveyor speed");
            if(size<=0 || focus.Active && focus.MaxSize<size) throw new InvalidDataException("Invalid camera size");
            var first=GetVector(reader);var second=GetVector(reader);
            if(epoch==session.Epoch && (ReceivedSnapshots==0 || Protocol.Newer(frame,lastFrame)))
            {
                actorAnchors[0].Push(time,new Pose {Position=first,Rotation=Quaternion.identity,Scale=Vector3.one,Color=Color.white,Sprite=""});actorAnchors[1].Push(time,new Pose {Position=second,Rotation=Quaternion.identity,Scale=Vector3.one,Color=Color.white,Sprite=""});
                cameraBuffer.Push(time,new Pose {
                    Position=position,Scale=new Vector3(size,1,1),Rotation=Quaternion.identity,Color=Color.white,Sprite="",
                    ExtraPosition=new Vector3(focus.BossX,focus.BossY,0),Active=focus.Active,Teleport=focus.Active!=battleFocus.Active
                });
                battleFocus=focus;
                if(HeroDualCombatBridge.GuestLocalCombatActive)
                    HeroDualCombatSync.ApplyConveyor(conveyorSpeed);
                shakeBuffer.Push(time,new Pose {Position=shake,Scale=Vector3.one,Rotation=Quaternion.identity,Color=Color.white,Sprite=""});
                session.ObserveClock(time,socketAt);ReceivedSnapshots++;lastFrame=frame;
            }
        }
        if(epoch!=session.Epoch) {reader.SkipBytes(reader.AvailableBytes);return;}
        while(reader.AvailableBytes>0)
        {
            var (id,count,compact)=Protocol.ReadSnapshotGroup(reader);
            replicas.TryGetValue(id,out var entity);
            if(compact && entity!=null && !entity.Maple) throw new InvalidDataException("Maple snapshot for a different entity");
            var previous=-1;
            for(var i=0;i<count;i++)
            {
                var (index,sparse,packedXY,turretAngle)=compact ? default : Protocol.ReadNodeHeader(reader);
                if(index<=previous || entity!=null && index>=entity.Buffers.Length)
                    throw new InvalidDataException("Renderer index out of range");
                if(turretAngle.HasValue && entity!=null && entity.Kind is not (EntityKind.BattleVisual or EntityKind.Hazard))
                    throw new InvalidDataException("Unexpected turret rotation");
                previous=index;
                var basis=entity==null?Protocol.DefaultPose:entity.Baseline[index];
                var wire=compact?Protocol.ReadMaple(reader,basis):Protocol.ReadPose(reader,basis,packedXY);
                if(entity==null || entity.Ticks[index]!=0 && !Protocol.Newer(frame,entity.Ticks[index])) continue;
                if(entity.Root!=null) entity.Nodes[index].Animations.Validate(wire.AnimationId,id,index);
                var pose=FromWire(wire);
                pose.TurretAngle=turretAngle;
                entity.Ticks[index]=frame;
                var buffer=entity.Buffers[index];
                if(entity.Wind) pose.TrackWind(buffer.Latest,entity.Description[index].Position);
                if(sparse) buffer.PushSparse(time,pose,critical?1f/60:.05f);
                else buffer.Push(time,pose);
                if(entity.Kind==EntityKind.Boss && index==0) BossPosition=pose.Position;
            }
        }
    }
    private static Pose BeamPose(BeamState state)
    {
        var pose=FromWire(state.Pose);pose.AnimationId=state.Phase;pose.ExtraPosition=new Vector3(state.HitX,state.HitY,state.HitZ);return pose;
    }
    internal void ReadBeam(NetDataReader reader)
    {
        Protocol.Require(reader,12);var epoch=reader.GetUInt();var sequence=reader.GetUInt();var time=Protocol.Float(reader);
        while(reader.AvailableBytes>0)
        {
            Protocol.Require(reader,6);var id=reader.GetUInt();var index=reader.GetUShort();var state=Protocol.ReadBeam(reader);
            if(epoch!=session.Epoch) continue;
            if(id==0) {HeroDualCombatSync.ReceiveLaserReply(index,sequence,time,state);continue;}
            if(!replicas.TryGetValue(id,out var entity)) continue;
            var pose=BeamPose(state);
            if(index>=entity.BeamBuffers.Length) throw new InvalidDataException("Beam index out of range");
            if(entity.BeamTicks[index]!=0 && !Protocol.Newer(sequence,entity.BeamTicks[index])) continue;
            entity.BeamTicks[index]=sequence;if(entity.BeamBuffers[index].Ready && ((entity.BeamBuffers[index].Latest.AnimationId^pose.AnimationId)&16)!=0) entity.BeamBuffers[index].Clear();entity.BeamBuffers[index].Push(time,pose);
        }
    }
    internal void ReadVisual(NetDataReader reader)
    {
        var (epoch,id,index,revision,time,sprite)=Protocol.ReadVisual(reader);
        if(epoch!=session.Epoch || !replicas.TryGetValue(id,out var entity)) return;
        if(index>=entity.Baseline.Length) throw new InvalidDataException("Renderer index out of range");
        entity.Sprites[index].Push(revision,time,sprite,entity.DeathTime);
    }
    internal bool ActionDescriptor(CoopActor actor,out ushort node,out ushort animation,out float trackTime,out bool loop)
    {
        node=0;animation=0;trackTime=0;loop=false;
        foreach(var entity in native.Values)
        {
            if(entity.Kind!=EntityKind.Player || entity.Variant!=actor.Id) continue;
            if (!entity.Root || entity.Root != actor.Root || !Player.Spine || !Player.Spine.Anim) continue;
            var rig=Player.Spine.Anim;
            for(var i=0;i<entity.Nodes.Length;i++)
            {
                var visual=entity.Nodes[i];if(visual.Rig!=rig) continue;
                var track=rig.AnimationState?.GetCurrent(0);
                if (track?.Animation == null || !visual.Animations.TryGetValue(track.Animation.Name, out animation)) return false;
                node=(ushort)i;trackTime=track.TrackTime;loop=track.Loop;return true;
            }
        }
        // Entry and rig replacement can precede visual registration. The
        // caller still sends the input result without an animation payload.
        return false;
    }

    private void Apply(VisualNode node,Pose pose,float playbackTime,int frame,ReplicaCreationProfile profile,ref long firstWork,
        bool wind,(float Hand,float Head)? fireAim=null,string? pointer=null)
    {
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        var renderer=node.Renderer;
        var rig=node.Rig;
        var teleport=rig is not null && Vector3.SqrMagnitude((node.Local?node.Transform.localPosition:node.Transform.position)-pose.Position)>9;
        ref var last=ref node.Last;
        var firstPose=!node.Applied;
        if(firstPose || last.Visible!=pose.Visible) renderer.enabled=pose.Visible;
        if(pose.Active && !node.BeamDriven)
        {
            var parentChanged=node.ParentDriven && (node.ParentNode==null || node.ParentNode.TransformFrame==frame);
            if(parentChanged) node.TransformFrame=frame;
            var entering=firstPose || !last.Active;
            if(node.Local)
            {
                if(entering || !last.Position.Equals(pose.Position) || !last.Rotation.Equals(pose.Rotation)) {node.Transform.SetLocalPositionAndRotation(pose.Position,pose.Rotation);node.TransformFrame=frame;}
                if(entering || !last.Scale.Equals(pose.Scale)) {node.Transform.localScale=pose.Scale;node.TransformFrame=frame;}
            }
            else
            {
                // Inactive samples update Last without writing a transform. Apply the
                // first visible pose even when its coordinates have not changed.
                if(entering || parentChanged || !last.Position.Equals(pose.Position) || !last.Rotation.Equals(pose.Rotation)) {node.Transform.SetPositionAndRotation(pose.Position,pose.Rotation);node.TransformFrame=frame;}
                if(entering || parentChanged || !last.Scale.Equals(pose.Scale))
                {
                    var parentScale=node.Transform.parent.lossyScale;
                    node.Transform.localScale=new Vector3(parentScale.x==0?0:pose.Scale.x/parentScale.x,parentScale.y==0?0:pose.Scale.y/parentScale.y,parentScale.z==0?0:pose.Scale.z/parentScale.z);
                    node.TransformFrame=frame;
                }
            }
        }
        if(firstPose || last.Active!=pose.Active || node.ParentDriven && node.Object.activeSelf!=pose.Active)
        {
            var activation=firstPose?Stopwatch.GetTimestamp():0;
#if THOIFNET_TEST
            var trail=node.DemoProjectile?renderer as TrailRenderer:null;
            if(trail!=null)
            {
                trail.emitting=false;
                trail.Clear();
            }
#endif
            node.Object.SetActive(pose.Active);
#if THOIFNET_TEST
            if(trail!=null && pose.Active)
            {
                trail.Clear();
                trail.emitting=node.TrailEmitting;
            }
#endif
            if(firstPose) firstWork+=profile.Stage(ReplicaCreationStage.Activate,Stopwatch.GetTimestamp()-activation);
        }
        if(node.AlphaBlock is MaterialPropertyBlock alpha && (firstPose || last.Color.a!=pose.Color.a)) {alpha.SetFloat(MainAlpha,pose.Color.a);renderer.SetPropertyBlock(alpha);}
        if(node.Sprite is SpriteRenderer sprite)
        {
            if(firstPose || !last.Color.Equals(pose.Color)) sprite.color=pose.Color;
            if(firstPose || last.FlipX!=pose.FlipX) sprite.flipX=pose.FlipX;
            if(firstPose || last.FlipY!=pose.FlipY) sprite.flipY=pose.FlipY;
            // A new clone may still carry the template sprite before any pose has been applied.
            if(firstPose || node.AppliedSprite!=pose.Sprite || pose.Sprite.Length!=0 && !node.SpriteAsset)
            {
                if(pose.Sprite.Length==0)
                {
                    // The host deliberately draws nothing on this renderer. Clearing the name but
                    // keeping the last image is what left a destroyed entity's picture on screen,
                    // and a pooled entity is the same GameObject, so the stale image would also
                    // follow the id into its next life.
                    sprite.sprite=null;node.SpriteAsset=null;node.SpriteName="";node.AppliedSprite="";
                }
                else
                {
                    if(!sprites.TryGetValue(pose.Sprite,out var asset) || asset==null) asset=SceneEnvironment.FindSprite(pose.Sprite);
                    if(asset!=null)
                    {
                        // A reliable Visual packet can arrive before the guest has the sprite. Throwing
                        // here aborted World.Update and with it HUD, remote input and performance
                        // sampling for that frame, every frame, until the sprite appeared. Keeping the
                        // previous image and retrying on the next packet is the recoverable choice;
                        // the name is not recorded as applied, so the retry really happens.
                        missingSprites.Remove(pose.Sprite);
                        sprite.sprite=asset;node.AppliedSprite=pose.Sprite;node.SpriteAsset=asset;node.SpriteName=pose.Sprite;
                    }
                    else if(missingSprites.Add(pose.Sprite)) Plugin.Log.LogWarning("Guest sprite not loaded yet: "+pose.Sprite);
                }
            }
        }
        var poseEnd=Stopwatch.GetTimestamp();
        Performance.PoseTicks+=poseEnd-started;
        if(node.Particle is ParticleSystem particle && particle)
        {
            if(CoopSession.HeroInFlow is HeroRun hero && node.AppliedParticleRate!=hero.FixedView.ParticleRate)
            {
                var main=particle.main;
                node.AppliedParticleRate=hero.FixedView.ParticleRate;
                if(!main.useUnscaledTime) main.simulationSpeed=node.ParticleSpeed*node.AppliedParticleRate;
            }
            // Distance emission keeps its own previous position across pool reuse.
            // Start its next segment at the actual ring, never at the old emitter.
            bool placeWind=wind && pose.Visible && (firstPose || !last.Active || pose.WindSegment!=last.WindSegment);
#if THOIFNET_TEST
            if(node.DemoProjectile && pose.Active && (firstPose || !last.Active)) placeWind=true;
#endif
            if(placeWind || firstPose || node.AppliedParticles!=pose.Particles || last.Active!=pose.Active)
            {
                var main=particle.main;
                main.loop=(pose.Particles&8)!=0;main.startSize=(pose.Particles&16)!=0?new ParticleSystem.MinMaxCurve(0):node.ParticleSize;
                if(!pose.Active || (pose.Particles&2)==0) particle.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
                else if((pose.Particles&4)==0 || (pose.Particles&16)!=0) particle.Stop(false,ParticleSystemStopBehavior.StopEmitting);
                else if(placeWind)
                {
                    particle.Stop(false,ParticleSystemStopBehavior.StopEmittingAndClear);
                    particle.Simulate(0f,false,true,false);
                    particle.Play(false);
                }
                else if(!particle.isEmitting) particle.Play(false);
                node.AppliedParticles=pose.Particles;
            }
            Performance.ParticleTicks+=Stopwatch.GetTimestamp()-poseEnd;
        }
        else node.AppliedParticles=pose.Particles;
        if(rig!=null && pose.Visible && pose.Active && rig.Skeleton!=null && rig.AnimationState!=null)
        {
            var rigStarted=Stopwatch.GetTimestamp();
            var current=rig.AnimationState.GetCurrent(0);
            bool first=node.LastRigTime<0 || !node.Last.Active || !node.Last.Visible;
            bool switched=first || node.RigAnimation!=pose.AnimationId;
            if(!switched && !teleport && !node.FireAimApplied && !fireAim.HasValue && !InCamera(renderer))
            {
                node.RigCulled=true;
            }
            else
            {
                if(switched)
                {
                    rig.AnimationState.ClearTracks();
                    rig.Skeleton.SetToSetupPose();
                    current=null;
                    if(pose.AnimationId!=0)
                    {
                        current=rig.AnimationState.SetAnimation(0,node.Animations[pose.AnimationId],pose.Loop);
                        current.MixDuration=0;
                    }
                }
                if(pointer!=null)
                {
                    var hand=rig.AnimationState.GetCurrent(1);
                    if(hand?.Animation?.Name!=pointer) hand=rig.AnimationState.SetAnimation(1,pointer,pointer=="旋转_转盘");
                    hand.TrackTime=pose.AnimationTime;
                }
                var animationTime=pose.AnimationTime;
                var duration=current?.Animation?.Duration??0;
                if(duration>0) animationTime=pose.Loop?animationTime%duration:Mathf.Min(animationTime,duration);
                var delta=first || node.RigCulled || Time.timeScale==0?0:Mathf.Clamp(playbackTime-node.LastRigTime,0,.1f);
                bool reset=teleport || node.RigCulled;
                if(switched || reset || fireAim.HasValue || node.FireAimApplied || node.RigColor!=pose.Color || node.RigLoop!=pose.Loop ||
                    last.TurretAngle!=pose.TurretAngle ||
                    last.FlipX!=pose.FlipX || last.FlipY!=pose.FlipY || FacingChanged(last,pose) ||
                    AnimationFrameChanged(node.RigFrame,animationTime,duration,pose.Loop) ||
                    (delta>0 || node.TransformFrame==frame) && HasActivePhysics(rig.Skeleton))
                {
                    rig.Skeleton.R=pose.Color.r;rig.Skeleton.G=pose.Color.g;
                    rig.Skeleton.B=pose.Color.b;rig.Skeleton.A=pose.Color.a;
                    if(current!=null) current.Loop=pose.Loop;
                    node.PresentedTime=pose.AnimationTime;
                    // BeforeApply pins animation to the network sample, while Spine advances physics.
#if THOIFNET_TEST
                    var rigStart=HeroCampStabilityTest.Sampling?System.Diagnostics.Stopwatch.GetTimestamp():0;
#endif
                    if(reset) rig.ResetLastPositionAndRotation();
                    var firstMeshAt=node.FirstMesh?Stopwatch.GetTimestamp():0;
                    if(node.FireAimApplied)
                    {
                        node.FireHand!.Rotation=node.FireHand.Data.Rotation;
                        node.FireHead!.Rotation=node.FireHead.Data.Rotation;
                    }
                    rig.Update(delta);
                    if(reset) rig.Skeleton.UpdateWorldTransform(Spine.Skeleton.Physics.Reset);
                    if(fireAim is { } aim)
                    {
                        node.FireHand!.Rotation=aim.Hand;
                        node.FireHead!.Rotation=aim.Head;
                    }
                    if(node.Turret!=null && pose.TurretAngle is float angle)
                        node.Turret.Rotation=angle;
                    if(fireAim.HasValue || node.Turret!=null && pose.TurretAngle.HasValue)
                        rig.Skeleton.UpdateWorldTransform(Spine.Skeleton.Physics.Pose);
                    node.FireAimApplied=fireAim.HasValue;
#if THOIFNET_TEST
                    var meshStart=rigStart!=0?System.Diagnostics.Stopwatch.GetTimestamp():0;
                    if(rigStart!=0) HeroCampStabilityTest.RigUpdateTicks+=meshStart-rigStart;
#endif
                    rig.LateUpdateMesh();
                    if(node.FirstMesh)
                    {
                        node.FirstMesh=false;
                        firstWork+=profile.Stage(ReplicaCreationStage.FirstMesh,Stopwatch.GetTimestamp()-firstMeshAt);
                    }
#if THOIFNET_TEST
                    if(meshStart!=0) HeroCampStabilityTest.RigMeshTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-meshStart;
#endif
                    node.RigAnimation=pose.AnimationId;node.RigLoop=pose.Loop;node.RigFrame=animationTime;node.RigColor=pose.Color;
                    node.LastRigTime=playbackTime;
                }
                node.RigCulled=false;
            }
            Performance.SkeletonTicks+=Stopwatch.GetTimestamp()-rigStarted;
        }
        last=pose;node.Applied=true;
    }

    // Allow a little timing jitter at 120 FPS, and always apply a wrap or the final frame.
    internal static bool AnimationFrameChanged(float applied,float sample,float duration,bool loop) =>
        sample!=applied && (sample<applied || sample-applied>=1f/120f-.00025f || !loop && sample==duration);

    internal static bool FacingChanged(in Pose previous,in Pose pose) =>
        (previous.Scale.x<0)!=(pose.Scale.x<0) || (previous.Scale.y<0)!=(pose.Scale.y<0) ||
        Mathf.Abs(Quaternion.Dot(previous.Rotation,pose.Rotation))<.7f;

    internal static bool HasActivePhysics(Spine.Skeleton skeleton)
    {
        var constraints=skeleton.PhysicsConstraints;
        for(int i=0;i<constraints.Count;i++)
            if(constraints.Items[i].Active && constraints.Items[i].Mix!=0) return true;
        return false;
    }

    private static void PutVector(NetDataWriter w,Vector3 v) {w.Put(v.x);w.Put(v.y);w.Put(v.z);}
    private static Vector3 GetVector(NetDataReader r) => new Vector3(GetFinite(r),GetFinite(r),GetFinite(r));
    private static float GetFinite(NetDataReader r)
    {
        Protocol.Require(r,4); var value=r.GetFloat();
        if(float.IsNaN(value) || float.IsInfinity(value) || Math.Abs(value)>1000000) throw new InvalidDataException("状态数值无效");
        return value;
    }
    private static SnapshotPose Wire(Pose p)
    {
        var color=(Color32)p.Color;
        return new SnapshotPose {ScaleX=p.Scale.x,ScaleY=p.Scale.y,ScaleZ=p.Scale.z,Color=(uint)(color.r|color.g<<8|color.b<<16|color.a<<24),X=p.Position.x,Y=p.Position.y,Z=p.Position.z,Qx=p.Rotation.x,Qy=p.Rotation.y,Qz=p.Rotation.z,Qw=p.Rotation.w,Flags=(byte)((p.Visible?1:0)|(p.FlipX?2:0)|(p.FlipY?4:0)|(p.Loop?8:0)|(p.Active?16:0)),Particles=p.Particles,AnimationTime=p.AnimationTime,AnimationId=p.AnimationId};
    }
    private static Pose FromWire(SnapshotPose p)=>new Pose {Scale=new Vector3(p.ScaleX,p.ScaleY,p.ScaleZ),Color=(Color)new Color32((byte)p.Color,(byte)(p.Color>>8),(byte)(p.Color>>16),(byte)(p.Color>>24)),Position=new Vector3(p.X,p.Y,p.Z),Rotation=new Quaternion(p.Qx,p.Qy,p.Qz,p.Qw).normalized,Active=(p.Flags&16)!=0,Visible=(p.Flags&1)!=0,FlipX=(p.Flags&2)!=0,FlipY=(p.Flags&4)!=0,Loop=(p.Flags&8)!=0,Particles=p.Particles,AnimationTime=p.AnimationTime,AnimationId=p.AnimationId,Sprite=""};

#if THOIFNET_TEST
    internal void CheckProjectileHotPathTest()
    {
        var prefab=new GameObject("WP3 projectile preset");
        var child=new GameObject("renderer");
        child.transform.SetParent(prefab.transform);
        child.AddComponent<SpriteRenderer>();
        var root=Object.Instantiate(prefab);
        var next=Object.Instantiate(prefab);
        var last=Object.Instantiate(prefab);
        var key=(EntityKind.Effect,1,"");
        prefabs.Add(key,prefab);
        try
        {
            Track(root,key.Item1,key.Item2,key.Item3);
            var first=native[root.GetInstanceID()];
            var firstId=first.Id;
            first.QuietFrames[0]=2;first.Nodes[0].SpriteRevision=3;first.Draining=true;
            first.DetachTime=1;
            Recycled(root);
            root.transform.position=new Vector3(3,4,5);
            Track(root,key.Item1,key.Item2,key.Item3);
            var reused=native[root.GetInstanceID()];
            Wp3ProjectileTest.Check(ReferenceEquals(first,reused)==reuseProjectileMetadata && reused.Id>firstId,"B01 reuse matches switch and issues a new ID");
            Wp3ProjectileTest.Check(reused.Description[0].Position==root.transform.position && reused.Baseline[0].X==3,"B01 fresh position baseline");
            Wp3ProjectileTest.Check(reused.QuietFrames[0]==0 && reused.Nodes[0].SpriteRevision==0 && !reused.Draining &&
                float.IsPositiveInfinity(reused.DetachTime),"B01 new life clears mutable capture state");

            Track(next,key.Item1,key.Item2,key.Item3);
            Track(last,key.Item1,key.Item2,key.Item3);
            regularResume=native[next.GetInstanceID()].RegularLink;regularResumeNode=1;
            Wp3ProjectileTest.Check(ResumeRegularEntities().Select(e=>e.Root).SequenceEqual(new[]{next,last,root}),"B04 regular cursor wraps without copying the index");
            Recycled(next);
            Wp3ProjectileTest.Check(regularResumeNode==0 && ResumeRegularEntities().Select(e=>e.Root).SequenceEqual(new[]{last,root}),"B04 recycles the cursor and resumes at its successor");
            Recycled(last);Recycled(root);
            Wp3ProjectileTest.Check(!ResumeRegularEntities().Any() && native.Count==0 && regularResume==null,"B04 empty stream has no stale cursor");

            var node=reused.Nodes[0];
            node.Object.SetActive(false);
            var hidden=CaptureVisibility(node);
            Wp3ProjectileTest.Check(!NeedsFullPose(hidden,hidden,false) && NeedsFullPose(hidden,hidden,true),"B05 stable hidden node skips until refresh");
            var changed=hidden;changed.Particles=1;
            Wp3ProjectileTest.Check(NeedsFullPose(hidden,changed,false),"B05 hidden particle changes force a sample");
            changed=hidden;changed.Sprite="new sprite";
            Wp3ProjectileTest.Check(NeedsFullPose(hidden,changed,false),"B05 hidden sprite changes force a sample");
            root.transform.position=Vector3.one;node.Object.SetActive(true);
            var visible=CaptureVisibility(node);
            Wp3ProjectileTest.Check(NeedsFullPose(hidden,visible,false) && Capture(node,visible).Position==Vector3.one,"B05 reactivation samples current full pose");
        }
        finally
        {
            Object.DestroyImmediate(root);Object.DestroyImmediate(next);Object.DestroyImmediate(last);Object.DestroyImmediate(prefab);
        }
        BattleVisuals.CheckRuntimeBindingsTest();
    }
#endif
    internal void Clear(bool sameScene=false)
    {
#if THOIFNET_TEST
        RegisteredFireballs=IceRegistrations=SuppressedBullet50Count=OldBullet50SpawnCount=0;
        TrafficBreakdown.Clear();
        using var wp0=new Wp0MeasurementTest.Segment("Replica.Clear");
        if(Wp3ProjectileTest.Enabled && (native.Count!=0 || replicas.Count!=0)) Wp3ProjectileTest.Capture(this,session.Host,session.Epoch);
#endif
        replicaLifetime.Reset(sameScene);
        if(!session.Host)
        {
            session.FireStartup.Clear();
            PlayerMarkers.ClearBindings();
            if(sameScene) retryClears++;else fullClears++;
            epochInstancesCleared+=replicas.Count+pool.Idle+pool.Deferred;
        }
        retryTemplates.Clear();
        if(sameScene)
        {
            int scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            foreach(var entry in visualTemplates.ToArray())
            {
                var (root,generation,owner)=entry.Value;
                bool valid=entry.Key && !entry.Key.scene.IsValid() && root;
                if(replicaLifetime.OwnsTemplate(generation,owner,scene,valid))
                    retryTemplates.Add(entry.Key!);
                else
                {
                    Object.Destroy(root);visualTemplates.Remove(entry.Key!);templatesReleased++;
                }
            }
            templatesRetained+=retryTemplates.Count;
        }
        else
        {
            if(templateRoot!=null) Object.Destroy(templateRoot);
            templateRoot=null;templatesReleased+=visualTemplates.Count;visualTemplates.Clear();
        }
        bool retainIdle=sameScene && !session.Host;
#if THOIFNET_TEST
        retainIdle &= Environment.GetEnvironmentVariable("THOIFNET_A11_RETRY_POOL")!="0";
#endif
        evictionsCleared+=pool.Deferred;
        if(retainIdle && replicaRoot!=null)
        {
            var previousRoot=replicaRoot;
            previousRoot.SetActive(false);
            foreach(var entity in replicas.Values) UnbindReplica(entity);
            pool.RetainIdle(ResetRetryReplica,UnbindReplica);
            epochInstancesCleared-=pool.Idle;
            replicaRoot=null;
            if(pool.Idle>0)
            {
                replicaRoot=new GameObject("THOIFNet-Visuals");
                Object.DontDestroyOnLoad(replicaRoot);
                foreach(var entity in pool.IdleReplicas()) entity.Root.transform.SetParent(replicaRoot.transform,false);
            }
            Object.Destroy(previousRoot);
        }
        else
        {
            if(replicaRoot!=null)
            {
                replicaRoot.SetActive(false);
                foreach(var entity in replicas.Values) UnbindReplica(entity);
                foreach(var entity in pool.IdleReplicas()) UnbindReplica(entity);
                foreach(var entity in pool.DeferredReplicas()) UnbindReplica(entity);
                Object.Destroy(replicaRoot);
                replicaRoot=null;
            }
            pool.Clear();
        }
        if(!session.Host) session.FireStartup.ClearedVisual();
        retired.Clear();
        foreach(var entry in prefabLoads.ToArray())
        {
            var load=entry.Value;
            if(sameScene && load.IsDone && load.Status==AsyncOperationStatus.Succeeded && retryTemplates.Contains(load.Result)) continue;
            Addressables.Release(load);prefabLoads.Remove(entry.Key);
        }
        prefabNodes.Clear();rendererBuffer.Clear();nodesByRenderer.Clear();
#if THOIFNET_TEST
        projectileMetadata=new();
#endif
        despawnHints.Clear();
        regularResume=null;regularResumeNode=0;regularEntities.Clear();criticalEntities.Clear();attachedEntities.Clear();beamEntities.Clear();
        session.ResetInputLatency();
        ActionDiagnostics.ClearSpineCache();
        Array.Clear(BeamActorStatus,0,BeamActorStatus.Length);
        Hud.Ready=false;Hud.Clear();BattleVisuals.ClearRuntime();CombatTips.Clear();native.Clear(); replicas.Clear();equipmentSpawns.Clear(); ReceivedSnapshots=0; ReceivedHazards=0; lastFrame=0;foreach(var anchor in actorAnchors) anchor.Clear();cameraBuffer.Clear();shakeBuffer.Clear();creation.Clear();priorityCreation.Clear();earlyStateFrame=-1;session.Actions.Clear();session.Prediction.Clear();nextCritical=0;nextSnapshot=0;
        // Counters and per-player HUD arrays are reported and drawn; left over from the previous
        // round they made diagnostics and the teammate bar show stale numbers.
        CreatedReplicas=0;ReusedReplicas=0;
        Array.Clear(Health,0,Health.Length);Array.Clear(MaxHealth,0,MaxHealth.Length);Array.Clear(Dead,0,Dead.Length);
        Array.Clear(Levels,0,Levels.Length);Array.Clear(Energy,0,Energy.Length);Array.Clear(MaxEnergy,0,MaxEnergy.Length);
        Array.Clear(Cooldown,0,Cooldown.Length);Array.Clear(SkillReady,0,SkillReady.Length);
        BossStage=0;BossStageCount=0;BossHealth=0;BossMaxHealth=0;BossPosition=Vector3.zero;
        hazardPrefabs.Clear();sceneHazardsRegistered=false;nextHazardRefresh=0;
#if THOIFNET_TEST
        effectNames.Clear();
#endif
        effectIds.Clear();sprites.Clear();if(!retainIdle) prefabs.Clear();else
            foreach(var entry in prefabs.ToArray()) if(!retryTemplates.Contains(entry.Value)) prefabs.Remove(entry.Key);
        pending.Clear();scanned=false;nextHud=nextEnvironment=0;Hud.Ready=false;
        campReplica=null;
        cameraPrepared=personalCamera=false;campCameraOffset=0;predictionOffset=CampViewer=Vector3.zero;
        battleFocus=default;battleCamera=default;LocalBossCenter=null;
        shotOffset=cameraBasis=Vector3.zero;cameraSize=0;
        missingSprites.Clear();
        if(sameScene)
        {
            SceneEnvironment.ClearExactSpriteIndex();
            SceneEnvironment.Retry();
        }
        else SceneEnvironment.Clear();
    }
}
