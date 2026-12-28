using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Traverse serialized prefab references once, before either player marks ready.
// Keys describe their source field, not per-process Unity instance IDs.
internal static class BattleVisuals
{
    private static readonly Dictionary<string,GameObject> prefabs=new Dictionary<string,GameObject>();
    private static readonly Dictionary<int,string> sources=new Dictionary<int,string>();
    private static readonly Dictionary<string,string> paths=new Dictionary<string,string>();
    private static readonly HashSet<int> runtimeIds=new();
    private static readonly List<Transform> bindingNodes=new();
#if THOIFNET_TEST
    private static readonly Dictionary<GameObject,(string Key,(string Name,int Ordinal)[] Path)[]> bindingPaths=new();
    private static readonly HashSet<RuntimeVisualBinding> runtimeBindings=new();
    private static readonly Dictionary<int,(RuntimeVisualBinding Owner,string Key,(string Name,int Ordinal)[] Path)> runtimeSources=new();
#endif
    private static readonly HashSet<object> visited=new HashSet<object>();
    private static readonly SortedSet<string> bulletPaths=new SortedSet<string>(StringComparer.Ordinal);
    private static readonly HashSet<Rigidbody2D> pendingSummons=new HashSet<Rigidbody2D>();
    private static readonly Dictionary<string,int> used=new Dictionary<string,int>();
    internal static int Spawned,Destroyed,Presented;
    internal static IEnumerable<GameObject> Prefabs=>prefabs.Values;
    private const string CampSprintPath="player/PlayerSprint/SprintDataSetting";
    internal static bool CampSprint(string key)=>paths[key].StartsWith(CampSprintPath+"/",StringComparison.Ordinal);

    internal static void RegisterCampMovement(GameObject player)
    {
        var fly=player.GetComponentInChildren<PlayerFly>(true);
        if(fly && fly.FlyDataSetting.FlyEffect)
            Register("player/PlayerFly/FlyDataSetting/FlyEffect",fly.FlyDataSetting.FlyEffect);
        if(fly && fly.FlyDataSetting.FlyEffect1)
            Register("player/PlayerFly/FlyDataSetting/FlyEffect1",fly.FlyDataSetting.FlyEffect1);
        // The camp skips the battle prefab scan. Include the burst, airflow
        // and both speed lines referenced by the native sprint settings.
        var sprint=player.GetComponentInChildren<PlayerSprint>(true);
        if(sprint) Walk(sprint.SprintDataSetting,CampSprintPath);
    }
#if THOIFNET_TEST
    // The component-based cache remains opt-in after the Marisa combat regression.
    private static readonly bool cacheBindings=Environment.GetEnvironmentVariable("THOIFNET_B02")=="1";
    private static int repeatedBindings;
    internal static object Registry=>paths.OrderBy(p=>p.Key,StringComparer.Ordinal).ToArray();
    internal static object BindingAudit=>new {Enabled=cacheBindings,Repeated=repeatedBindings,Registered=runtimeSources.Count};
    internal static void CheckRuntimeBindingsTest()
    {
        var prefab=new GameObject("WP3 binding prefab");
        var first=new GameObject("same name");first.transform.SetParent(prefab.transform);
        var registered=new GameObject("same name");registered.transform.SetParent(prefab.transform);
        var runtime=Object.Instantiate(prefab);
        var parent=new GameObject("WP3 binding parent");
        try
        {
            Register("wp3/binding-test",registered);
            var key=sources[registered.GetInstanceID()];
            BindRuntime(prefab,runtime);
            BindRuntime(prefab,runtime);
            Wp3ProjectileTest.Check(!TrySource(runtime.transform.GetChild(0).gameObject,out _) &&
                TrySource(runtime.transform.GetChild(1).gameObject,out var bound) && bound==key,"B02 named paths keep sibling ordinals and registration keys");
            if(cacheBindings)
            {
                Wp3ProjectileTest.Check(runtimeSources.Count==1 && runtimeBindings.Count==1,"B02 duplicate binds create a single registration");
                runtime.transform.SetParent(parent.transform);
                var target=runtime.transform.GetChild(1).gameObject;
                Wp3ProjectileTest.Check(TrySource(target,out var rebound) && rebound==key,"B02 root reparent rebuilds its binding");
                target.transform.SetParent(parent.transform);
                Wp3ProjectileTest.Check(!TrySource(target,out _),"B02 moved child loses its old binding");
                target.transform.SetParent(runtime.transform);
                BindRuntime(prefab,runtime);
                Object.DestroyImmediate(runtime);
                Wp3ProjectileTest.Check(runtimeSources.Count==0 && runtimeBindings.Count==0,"B02 destroy removes bindings");
            }
            ClearRuntime();
            Wp3ProjectileTest.Check(runtimeSources.Count==0 && runtimeIds.Count==0,"B02 new scene clears runtime bindings");
        }
        finally
        {
            Object.DestroyImmediate(runtime);Object.DestroyImmediate(parent);Object.DestroyImmediate(prefab);Clear();
        }
    }
#endif
    internal static void Register(string path,GameObject prefab)
    {
        if(sources.ContainsKey(prefab.GetInstanceID())) return;
#if THOIFNET_TEST
        bindingPaths.Clear();
#endif
        string key;using(var hash=SHA256.Create()) key=string.Concat(hash.ComputeHash(Encoding.UTF8.GetBytes(path)).Select(b=>b.ToString("x2")));
        sources.Add(prefab.GetInstanceID(),key);prefabs.Add(key,prefab);paths.Add(key,path+" ["+prefab.name+"]");
        var scripts=prefab.GetComponentsInChildren<MonoBehaviour>(true);
        for(var i=0;i<scripts.Length;i++) {var script=scripts[i];if(script!=null) Walk(script,path+"/"+Relative(script.transform,prefab.transform)+"/"+script.GetType().Name+"/"+i);}
    }
    private static string Relative(Transform node,Transform root)
    {
        var result="";while(node!=root) {result=node.GetSiblingIndex()+"/"+result;node=node.parent;}return result;
    }
    private static void Walk(object value,string path)
    {
        // Serialized fields and lists can still hold a released Unity object.
        if(value is GameObject go) {if(go && !go.scene.IsValid()) Register(path,go);return;}
        if(value is EnumBullet bullet)
        {
            if(bullet is not (EnumBullet.None or EnumBullet.A999) && DataMgr.BulletPathDic.TryGetValue(bullet,out var asset)) bulletPaths.Add(asset);
            return;
        }
        if(value is IList list) {for(var i=0;i<list.Count;i++) if(list[i]!=null) Walk(list[i]!,path+"/"+i);return;}
        var type=value.GetType();
        if(type.Assembly!=typeof(Player).Assembly || type.IsEnum || type.IsPrimitive || !visited.Add(value)) return;
        foreach(var field in type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Where(f=>f.DeclaringType!.Assembly==typeof(Player).Assembly && !f.IsNotSerialized && (f.IsPublic || f.IsDefined(typeof(SerializeField),true))).OrderBy(f=>f.MetadataToken))
        {
            var child=field.GetValue(value);if(child!=null) Walk(child,path+"/"+field.Name);
        }
    }
    internal static IEnumerable<string> ConfiguredBulletAssets(RowCfgLevel level) =>
        BaseSingleTon<ConfigManager>.Instance.cfgBulletPreload.AllConfigs
            .Where(row=>level.preloadGroupId?.Contains(row.groupId)==true)
            .Select(row=>DataMgr.AssetPathDic[row.annotate]);

    internal static IEnumerable<string> BulletAssets(RowCfgLevel level)
    {
        bulletPaths.UnionWith(ConfiguredBulletAssets(level));
        var loaded=new HashSet<string>(StringComparer.Ordinal);
        while(bulletPaths.Count>0)
        {
            var path=bulletPaths.Min!;bulletPaths.Remove(path);
            if(loaded.Add(path)) yield return path;
        }
    }
    internal static void BindRuntime(GameObject prefab,GameObject runtime)
    {
#if THOIFNET_TEST
        if(cacheBindings)
        {
            BindCachedRuntime(prefab,runtime);
            return;
        }
#endif
        prefab.GetComponentsInChildren(true,bindingNodes);
        foreach(var source in bindingNodes)
            if(sources.TryGetValue(source.gameObject.GetInstanceID(),out var key) &&
                WorldReplication.TryCorresponding(source,prefab.transform,runtime.transform,out var match))
            {
                var id=match.gameObject.GetInstanceID();
                if(runtimeIds.Add(id) || sources[id]!=key) sources[id]=key;
            }
        bindingNodes.Clear();
    }

#if THOIFNET_TEST
    internal static void BindCachedRuntime(GameObject prefab,GameObject runtime,RuntimeVisualBinding? owner=null)
    {
        if(!bindingPaths.TryGetValue(prefab,out var bindings))
        {
            var found=new List<(string,(string,int)[])>();
            foreach(var source in prefab.GetComponentsInChildren<Transform>(true))
                if(TrySource(source.gameObject,out var key))
                    found.Add((key,WorldReplication.NamedPath(source,prefab.transform)));
            bindings=found.ToArray();
            if(!prefab.scene.IsValid()) bindingPaths.Add(prefab,bindings);
        }
        if(bindings.Length==0) return;
        owner??=runtime.GetComponent<RuntimeVisualBinding>()??runtime.AddComponent<RuntimeVisualBinding>();
        if(owner.Prefab==prefab && owner.Scene==runtime.scene.handle)
        {
            repeatedBindings++;
            return;
        }
        UnbindRuntime(owner);
        owner.Prefab=prefab;owner.Scene=runtime.scene.handle;runtimeBindings.Add(owner);
        var ids=owner.Ids??=new List<int>(bindings.Length);
        foreach(var (key,path) in bindings)
            if(WorldReplication.TryCorresponding(path,runtime.transform,out var match))
            {
                var id=match.gameObject.GetInstanceID();
                ids.Add(id);runtimeSources[id]=(owner,key,path);
            }
    }
    internal static void UnbindRuntime(RuntimeVisualBinding owner)
    {
        if(owner.Ids is not { } ids) return;
        foreach(var id in ids)
            if(runtimeSources.TryGetValue(id,out var source) && source.Owner==owner) runtimeSources.Remove(id);
        ids.Clear();owner.Prefab=null;runtimeBindings.Remove(owner);
    }
#endif
    internal static void ClearRuntime()
    {
#if THOIFNET_TEST
        foreach(var owner in runtimeBindings)
        {
            owner.Ids!.Clear();owner.Prefab=null;
        }
        runtimeBindings.Clear();runtimeSources.Clear();
        bindingPaths.Clear();
#endif
        foreach(var id in runtimeIds) sources.Remove(id);
        runtimeIds.Clear();
    }
    private static bool TrySource(GameObject prefab,out string key)
    {
        var id=prefab.GetInstanceID();
#if THOIFNET_TEST
        if(runtimeSources.TryGetValue(id,out var source))
        {
            if(source.Owner.Scene==prefab.scene.handle &&
                WorldReplication.TryCorresponding(source.Path,source.Owner.transform,out var match) && match==prefab.transform)
            {key=source.Key;return true;}
            UnbindRuntime(source.Owner);
        }
#endif
        return sources.TryGetValue(id,out key!);
    }
    internal static GameObject Prefab(string key)
    {
        if(!prefabs.TryGetValue(key,out var prefab)) throw new InvalidDataException("Battle visual was not preloaded: "+key);
        return prefab;
    }
    internal static bool FlightTrail(string key)
    {
        if(!paths.TryGetValue(key,out var path)) throw new InvalidDataException("Battle visual was not preloaded: "+key);
        return path.Contains("/FlyDataSetting/FlyEffect");
    }
    internal static string Source(string key)=>paths[key];
    internal static string SourcePath(string key)=>paths.TryGetValue(key,out var path)?path:"";
    internal static void TrackKnown(GameObject prefab,GameObject clone,bool enemyProjectile=false)
    {
        if(!CoopSession.Active || !CoopSession.Host || NetworkSession.Instance?.WorldActive!=true || prefab==null || clone==null || !TrySource(prefab,out var key) || clone.transform is RectTransform) return;
        var actor=enemyProjectile?null:ActorContexts.Current;
        var flightTrail=FlightTrail(key);
        if(flightTrail || CampSprint(key)) actor=ActorContexts.Resolve(clone.transform)??actor;
        if(EquipmentVisuals.Known(prefab) && actor!=null) return;
        // OnEnable already queues a pooled instance in its current battle. After a
        // retry the same object needs fresh bindings and the new battle epoch.
        if(clone.TryGetComponent<BattleVisualLifetime>(out var lifetime) && lifetime.Epoch==NetworkSession.Instance.Epoch) return;
#if THOIFNET_TEST
        if(ClownpieceDerivedTest.TryCaptureEffect(prefab,clone)) return;
#endif
        if(actor!=null) ActorContexts.Bind(clone,actor);
        // Aya's shadow prefab retains a Boss controller alongside its Summon controller.
        // Only SummonPerformance_Aya owns this object; the Boss controller has no Boss owner.
        if(clone.TryGetComponent<Summon>(out _) && clone.TryGetComponent<BossPerformance_Aya>(out var unusedBoss))
        {
            unusedBoss.enabled=false;
            // Aya can instantiate a shadow during a physics step. Keep its configured
            // colliders intact, but admit contacts only after native Start initialized it.
            if(clone.TryGetComponent<Rigidbody2D>(out var body) && body.simulated)
            {
                pendingSummons.Add(body);
                body.simulated=false;
            }
        }
        if(lifetime==null) lifetime=clone.AddComponent<BattleVisualLifetime>();
#if THOIFNET_TEST
        if(cacheBindings) BindCachedRuntime(prefab,clone,lifetime);
        else
#endif
            BindRuntime(prefab,clone);
        lifetime.Key=key;lifetime.Actor=(paths[key].Contains("/PlayerSprint/") || paths[key].Contains("/PlayerFly/"))?actor?.Id??0:0;lifetime.Epoch=NetworkSession.Instance!.Epoch;
        if(flightTrail) clone.AddComponent<BattleVisualTrailDrain>();
        NetworkSession.Instance!.World.SpawnBattleVisual(clone,key,lifetime.Actor,clone.GetComponent<Patrol>()!=null);Spawned++;
        used.TryGetValue(key,out var count);used[key]=count+1;
#if THOIFNET_TEST
        if(VisualTest.Enabled) VisualTest.EffectSeen(key);
#endif
    }
    internal static void SummonStarted(Summon summon)
    {
        if(pendingSummons.Count!=0 && summon && summon.TryGetComponent<Rigidbody2D>(out var body) &&
            pendingSummons.Remove(body)) body.simulated=true;
    }
    internal static object Report=>new {Registered=prefabs.Count,Spawned,Destroyed,Presented,Used=used.Select(p=>new {Key=p.Key,Source=paths[p.Key],Count=p.Value,Renderers=prefabs[p.Key].GetComponentsInChildren<Renderer>(true).Select(r=>new {Type=r.GetType().Name,r.name,Shader=r.sharedMaterial!=null?r.sharedMaterial.shader.name:""}).ToArray()}).ToArray()};
    internal static void ResetCounters() {Spawned=0;Destroyed=0;Presented=0;used.Clear();}
    internal static void Clear() {ClearRuntime();prefabs.Clear();sources.Clear();visited.Clear();bulletPaths.Clear();paths.Clear();pendingSummons.Clear();ResetCounters();}
    internal static GameObject Spawn(GameObject prefab) {var clone=Object.Instantiate(prefab);TrackKnown(prefab,clone);return clone;}
    internal static GameObject Spawn(GameObject prefab,Transform parent) {var clone=Object.Instantiate(prefab,parent);TrackKnown(prefab,clone);return clone;}
    internal static GameObject Spawn(GameObject prefab,Transform parent,bool world) {var clone=Object.Instantiate(prefab,parent,world);TrackKnown(prefab,clone);return clone;}
    internal static GameObject Spawn(GameObject prefab,Vector3 position,Quaternion rotation) {var clone=Object.Instantiate(prefab,position,rotation);TrackKnown(prefab,clone);return clone;}
    internal static GameObject Spawn(GameObject prefab,Vector3 position,Quaternion rotation,Transform parent) {var clone=Object.Instantiate(prefab,position,rotation,parent);TrackKnown(prefab,clone);return clone;}
}
#if THOIFNET_TEST
internal class RuntimeVisualBinding : MonoBehaviour
{
    internal GameObject? Prefab;
    internal int Scene;
    internal List<int>? Ids;
    protected void OnTransformParentChanged()
    {
        if(Prefab is not GameObject prefab) return;
        BattleVisuals.UnbindRuntime(this);
        if(prefab!=null) BattleVisuals.BindCachedRuntime(prefab,gameObject,this);
    }
    protected virtual void OnDestroy()=>BattleVisuals.UnbindRuntime(this);
}
internal sealed class BattleVisualLifetime : RuntimeVisualBinding
#else
internal sealed class BattleVisualLifetime : MonoBehaviour
#endif
{
    internal string Key="";internal uint Epoch;internal int Actor;
    private void OnEnable() {if(Key.Length>0 && NetworkSession.Instance?.Epoch==Epoch) NetworkSession.Instance.World.SpawnBattleVisual(gameObject,Key,Actor);}
    private void OnDisable() {if(Key.Length>0 && NetworkSession.Instance?.Epoch==Epoch) {NetworkSession.Instance.World.Recycled(gameObject);BattleVisuals.Destroyed++;}}
#if THOIFNET_TEST
    protected override void OnDestroy()
    {
        base.OnDestroy();
        NetworkSession.Instance?.World.Recycled(gameObject);
    }
#else
    private void OnDestroy()=>NetworkSession.Instance?.World.Recycled(gameObject);
#endif
}

internal sealed class BattleVisualTrailDrain : MonoBehaviour
{
    private ParticleSystem[] particles=null!;
    private TrailRenderer[] trails=null!;
    private bool draining;
    private void Start()
    {
        particles=GetComponentsInChildren<ParticleSystem>(true);
        trails=GetComponentsInChildren<TrailRenderer>(true);
    }
    private void Update()
    {
        if(transform.parent!=null) return;
        if(!draining)
        {
            draining=true;
            foreach(var particle in particles) if(particle) particle.Stop(false,ParticleSystemStopBehavior.StopEmitting);
            foreach(var renderer in trails) if(renderer) renderer.emitting=false;
        }
        foreach(var particle in particles) if(particle && particle.IsAlive(false)) return;
        foreach(var renderer in trails) if(renderer && renderer.positionCount>1) return;
        Object.Destroy(gameObject);
    }
}
[HarmonyPatch]
internal static class BattleVisualInstantiation
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var type in GameTypes.All(typeof(Player).Assembly))
        {
            var root=GameTypes.Root(type);
            if(root==typeof(PlayerLaserEmitter)) continue; // Its equipment interceptor owns this call site.
            // FengQiang2 builds the moving wind trails in Node.Init after its prefab has spawned.
            if(root!=typeof(global::Node) && !typeof(Emitter).IsAssignableFrom(root) && !typeof(Bullet).IsAssignableFrom(root) && root!=typeof(LaserHitAndChild) && root!=typeof(PlayerSprint) && root!=typeof(PlayerFly) && !typeof(BossPerformanceBase).IsAssignableFrom(root) && !typeof(BossSkillBase).IsAssignableFrom(root) && !typeof(NewBossSkillBase).IsAssignableFrom(root) && !typeof(SummonPerformanceBase).IsAssignableFrom(root) && !typeof(Patrol).IsAssignableFrom(root) && root!=typeof(MarisaMasterSpark) && root!=typeof(CreateTool) && root!=typeof(CreateChild) && root!=typeof(ArcShootTool) && root!=typeof(AnimEventTool) && root!=typeof(SurroundsMgr) && root!=typeof(Track)) continue;
            foreach(var method in type.GetMethods(BindingFlags.Instance|BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly))
                // Pre-filter by IL: Harmony would otherwise transpile every method of every Boss
                // performance type, which alone cost ~7.6s of startup.
                if(!method.ContainsGenericParameters && GameTypes.CallsInstantiate(method)) yield return method;
        }
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach(var instruction in instructions)
        {
            if(instruction.operand is MethodInfo method && method.DeclaringType==typeof(Object) && method.Name=="Instantiate" && method.IsGenericMethod && method.GetGenericArguments()[0]==typeof(GameObject))
            {
                var types=method.GetParameters().Select(p=>p.ParameterType==method.GetGenericMethodDefinition().GetGenericArguments()[0]?typeof(GameObject):p.ParameterType).ToArray();
                instruction.operand=AccessTools.Method(typeof(BattleVisuals),nameof(BattleVisuals.Spawn),types);
                if(instruction.operand==null) throw new InvalidOperationException("Unsupported battle visual instantiation: "+method);
            }
            yield return instruction;
        }
    }
}
[HarmonyPatch]
internal static class BattleVisualNativeEffect
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        // 1.0.96 moved laser impacts and boss afterimages to this pool-aware factory.
        yield return AccessTools.Method(typeof(AssetUtil),nameof(AssetUtil.SpawnBySwitch));
        yield return AccessTools.Method(typeof(ToolFun),nameof(ToolFun.ShowEffect),new[]{typeof(GameObject),typeof(Vector3),typeof(bool),typeof(Transform)});
        foreach(var method in typeof(UnityExtensions).GetMethods(BindingFlags.Public|BindingFlags.Static)) if(method.Name=="Instantiate" && method.ReturnType==typeof(GameObject)) yield return method;
    }
    private static void Postfix(GameObject prefab,GameObject __result)=>BattleVisuals.TrackKnown(prefab,__result);
}

[HarmonyPatch(typeof(ToolFun),nameof(ToolFun.ShowEffect),new[]{typeof(Vector2),typeof(GameObject),typeof(float),typeof(float)})]
internal static class BattleVisualTimedEffect
{
    private static void Postfix(GameObject effectPrefab,GameObject __result)=>BattleVisuals.TrackKnown(effectPrefab,__result);
}

[HarmonyPatch(typeof(Summon),"Start")]
internal static class BattleSummonReady
{
    private static void Postfix(Summon __instance)=>BattleVisuals.SummonStarted(__instance);
}

// A challenge Youmu shadow can carry Boss-only stages. In 1.0.99 the native
// getter schedules an orphan for destruction but Update still dereferences it.
[HarmonyPatch(typeof(BossStageBase),"Update")]
internal static class OrphanBossStage
{
    // The singleton getter constructs a new GameManager when the old scene has
    // already released it. Only inspect the manager that owns this frame.
    private static readonly AccessTools.FieldRef<GameManager> currentManager =
        AccessTools.StaticFieldRefAccess<GameManager>(AccessTools.Field(typeof(BaseMonoSingleTon<GameManager>), "_instance"));

    private static bool Prefix(BossStageBase __instance)
    {
        if(!CoopSession.Active) return true;
        var manager=currentManager();
        if(!manager) return false;
        if(manager.CloseNew || __instance.Instance) return true;
        __instance.enabled=false;
        return false;
    }
}

// Native Start already rejects an unowned Aya shadow, but Update also runs
// after a pooled controller is re-enabled and reads Instance.Trans directly.
[HarmonyPatch(typeof(BossPerformance_Aya),"Update")]
internal static class AyaShadowPerformance
{
    private static bool Prefix(BossPerformance_Aya __instance)
    {
        if(!CoopSession.Active || __instance.Instance) return true;
        __instance.enabled=false;
        return false;
    }
}
