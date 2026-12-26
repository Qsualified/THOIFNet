using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using System.Linq;
using System.Threading.Tasks;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Only equipment-created native objects are intercepted. Their combat stays on the host.
internal static class EquipmentVisuals
{
    internal static readonly string[] Keys={"急冻气泡","冰榴弹0","冰榴弹1","冰榴弹2","冰榴弹3","冰榴弹4","冰榴弹5","物资预制体","冰护盾持续","冰护盾破碎","暴风雪","暴风雪发射器","吸血攻击1","红光冲击波","加血特效","加血持续特效","加攻持续特效","绝对零度1","绝对零度2"};
    private static readonly Dictionary<string,GameObject> prefabs=new Dictionary<string,GameObject>();
    private static readonly Dictionary<int,string> names=new Dictionary<int,string>();
    internal static readonly Dictionary<string,Sprite> Sprites=new Dictionary<string,Sprite>(StringComparer.Ordinal);
    internal static readonly HashSet<string> RewardKeys=new HashSet<string>();
    internal static PlayerLaserEmitter[] PlayerLasers { get; private set; } = Array.Empty<PlayerLaserEmitter>();
    private static readonly Dictionary<(int Actor,string Key),int> spawned=new Dictionary<(int,string),int>();
    internal static int HeldResources=>handles.Count;
    internal static object Report=>new {HeldResources=handles.Count,Preloaded=prefabs.Count,Spawns=spawned.Select(p=>new {p.Key.Actor,p.Key.Key,Count=p.Value}).ToArray()};
    private static uint generation;
    // Handles use the resolved asset identity. Protocol keys still name the
    // registrations, including aliases to the same prefab.
    private static readonly Dictionary<string,AsyncOperationHandle<GameObject>> handles=new(StringComparer.Ordinal);
    private static HashSet<string>? preparation;
    // Native CreateAux buffs and the Dream Diary's first cast use these prefabs.
    private static readonly string[] heroAuxiliaries={"攻击阴阳玉","护身鼓","小月球","红光冲击波"};
    internal static AsyncOperationHandle<GameObject> BeginPrefabLoad(string path) =>
        Addressables.LoadAssetAsync<GameObject>(ChangeScenePrucedure.GetPath(path));

    internal static GameObject LoadedPrefab(string path,AsyncOperationHandle<GameObject> handle) =>
        handle.Status==AsyncOperationStatus.Succeeded ? handle.Result :
            throw new InvalidOperationException("Prefab preload failed: "+path,handle.OperationException);

    internal static async Task LoadHeroAuxiliaries()
    {
        uint current=generation;
        await Task.WhenAll(Keys.Union(heroAuxiliaries,StringComparer.Ordinal).Select(key=>PreloadAsync(key,DataMgr.AssetPathDic[key])));
        // WuZi only names its RewardTool. Resolve the actual drop prefabs on
        // both peers before a roll, as in EquipmentLobby's preparation.
        if(current==generation)
            await Task.WhenAll(RewardKeys.ToArray().Select(key=>PreloadAsync(key,DataMgr.AssetPathDic[key])));
    }

    internal static IEnumerator Preload(string key,string path)
    {
        if(!prefabs.ContainsKey(key))
        {
            var handle=BeginPreload(path);
            while(!handle.IsDone) yield return null;
            Cache(key,LoadedPrefab(path,handle));
        }
#if THOIFNET_TEST
        HeroExpeditionTest.InjectEquipmentFault(key);
#endif
    }

    internal static AsyncOperationHandle<GameObject> BeginPreload(string path)
    {
        var resolved=ChangeScenePrucedure.GetPath(path);
        preparation?.Add(resolved);
        if(!handles.TryGetValue(resolved,out var handle)) handles.Add(resolved,handle=Addressables.LoadAssetAsync<GameObject>(resolved));
        return handle;
    }

    internal static void BeginPreparation()
    {
        preparation=new HashSet<string>(StringComparer.Ordinal);
        ClearRegistry();
    }

    internal static void FinishPreparation()
    {
        if(preparation==null) return;
        foreach(var entry in handles.ToArray())
            if(!preparation.Contains(entry.Key)) {Addressables.Release(entry.Value);handles.Remove(entry.Key);}
        preparation=null;
    }

    private static async Task PreloadAsync(string key,string path)
    {
        if(prefabs.ContainsKey(key)) return;
        var current=generation;
        var handle=BeginPreload(path);
        await handle.Task;
        if(current==generation && !prefabs.ContainsKey(key)) Cache(key,LoadedPrefab(path,handle));
    }
    internal static void Clear()
    {
        generation++;
        foreach(var handle in handles.Values) Addressables.Release(handle);
        handles.Clear();preparation=null;ClearRegistry();
    }
    private static void ClearRegistry()
    {
        prefabs.Clear();names.Clear();RewardKeys.Clear();Sprites.Clear();spawned.Clear();
        PlayerLasers=Array.Empty<PlayerLaserEmitter>();
    }
    internal static void Cache(string key,GameObject prefab)
    {
        prefabs[key]=prefab;names[prefab.GetInstanceID()]=key;
        foreach(var renderer in prefab.GetComponentsInChildren<SpriteRenderer>(true)) if(renderer.sprite!=null) Sprites[renderer.sprite.name]=renderer.sprite;
        if(prefab.TryGetComponent<Bullet>(out var bullet))
        {
            var subData=new object[]{bullet.bulletPropertySubData,bullet.bulletPropertySubData_1,bullet.bulletPropertySubData_2};
            for(var i=0;i<subData.Length;i++)
            {
                var asset=(GameObject)AccessTools.Field(subData[i].GetType(),"subObjAsset").GetValue(subData[i]);
                if(asset!=null) Cache(key+"/Sub/"+i,asset);
            }
        }
        foreach(var item in prefab.GetComponentsInChildren<CanHitItem>(true))
        {
            if(item.HitEffect!=null) Cache(key+"/HitEffect",item.HitEffect);
            if(item.DieEffect!=null) Cache(key+"/DieEffect",item.DieEffect);
        }
        var beams=prefab.GetComponentsInChildren<PlayerJG>(true);
        for(var i=0;i<beams.Length;i++) if(beams[i].HitEffectPrefab!=null) Cache(key+"/Hit/"+i,beams[i].HitEffectPrefab);
        if(prefab.TryGetComponent<WuZi>(out var supply)) {Cache(key+"/Warning",supply.Warning);Cache(key+"/Reward",supply.RewardTool);}
        if(prefab.TryGetComponent<RewardTool>(out var tool))
            foreach(var id in tool.RewardCfgIds) RewardKeys.Add(BaseSingleTon<ConfigManager>.Instance.cfgReward[id].prefab);
        if(prefab.TryGetComponent<Reward>(out var reward))
        {
            var effects=new[]{reward.创主角身上的特效,reward.UIPrefab,reward.EatEffect,reward.DesEffect};
            for(var i=0;i<effects.Length;i++) if(effects[i]!=null) Cache(key+"/Effect/"+i,effects[i]);
            for(var i=0;i<reward.Clips.Count;i++) Cache(key+"/Clip/"+i,reward.Clips[i]);
        }
    }
    internal static void RegisterPlayerLasers(GameObject playerPrefab)
    {
        var lasers=PlayerLasers=playerPrefab.GetComponentsInChildren<PlayerLaserEmitter>(true);
        for(var i=0;i<lasers.Length;i++) if(lasers[i].Prefab!=null) Cache("laser/"+i,lasers[i].Prefab);
        var hits=playerPrefab.GetComponentsInChildren<PlayerJG>(true);
        for(var i=0;i<hits.Length;i++) if(hits[i].HitEffectPrefab!=null) Cache("player-hit/"+i,hits[i].HitEffectPrefab);
    }
    internal static bool Known(GameObject prefab)=>names.ContainsKey(prefab.GetInstanceID());
    internal static GameObject Prefab(string key)
    {
        if(!prefabs.TryGetValue(key,out var prefab)) throw new System.IO.InvalidDataException("Equipment prefab was not preloaded: "+key);
        return prefab;
    }
    internal static void TrackKnownEffect(GameObject prefab,GameObject clone)
    {
        if(prefab!=null && clone!=null && names.ContainsKey(prefab.GetInstanceID())) Track(prefab,clone);
    }
    private static void Track(GameObject prefab,GameObject clone)
    {
        if(!CoopSession.Active || !CoopSession.Host || ActorContexts.Current==null) return;
        var owner=ActorContexts.Current;ActorContexts.Bind(clone,owner);
        if(clone.transform is RectTransform) return;
        if(names.TryGetValue(prefab.GetInstanceID(),out var key))
        {
            spawned.TryGetValue((owner.Id,key),out var count);spawned[(owner.Id,key)]=count+1;
            var lifetime=clone.AddComponent<EquipmentLifetime>();lifetime.Key=key;
            NetworkSession.Instance!.World.SpawnEquipment(clone,key);
        }
        else if(clone.GetComponent<Thing>()!=null) NetworkSession.Instance!.World.Spawned(clone);
        else throw new InvalidOperationException("Equipment visual is not registered: "+prefab.name);
    }
    internal static GameObject Spawn(GameObject prefab)
    {
        var clone=Object.Instantiate(prefab);
        if(CoopSession.Host && HeroDualCombatBridge.DualActive &&
            (HeroDualCombatSync.ProxyLaserHitEffect(prefab) || HeroDualCombatSync.TrackSupplyTool(prefab,clone))) return clone;
        Track(prefab,clone);
        if(ActorContexts.Current==null) BattleVisuals.TrackKnown(prefab,clone);
        return clone;
    }
    internal static GameObject Spawn(GameObject prefab,Transform parent) {var clone=Object.Instantiate(prefab,parent);Track(prefab,clone);if(ActorContexts.Current==null) BattleVisuals.TrackKnown(prefab,clone);return clone;}
    internal static GameObject Spawn(GameObject prefab,Transform parent,bool world) {var clone=Object.Instantiate(prefab,parent,world);Track(prefab,clone);if(ActorContexts.Current==null) BattleVisuals.TrackKnown(prefab,clone);return clone;}
    private static readonly AccessTools.FieldRef<BaseBulletPropertyComp,Bullet> propertyBullet=AccessTools.FieldRefAccess<BaseBulletPropertyComp,Bullet>("bullet");
    internal static GameObject SpawnProjectileChild(GameObject prefab,BaseBulletPropertyComp property)
    {
        var bullet=propertyBullet(property);
        if(!bullet.isFromEnemy) return Spawn(prefab);
        var clone=Object.Instantiate(prefab);
        BattleVisuals.TrackKnown(prefab,clone,enemyProjectile:true);
#if THOIFNET_TEST
        VisualTest.ProjectileChild(bullet,prefab);
#endif
        return clone;
    }
}
internal sealed class EquipmentLifetime : MonoBehaviour
{
    internal string Key="";
    internal Collider2D[]? SupplyColliders;
    private void OnEnable() {if(Key.Length>0) NetworkSession.Instance?.World.SpawnEquipment(gameObject,Key);}
    private void OnDisable()=>NetworkSession.Instance?.World.Recycled(gameObject);
    private void OnDestroy()
    {
        if (SupplyColliders != null) HeroDualCombatSync.ReleaseSupply(gameObject, SupplyColliders);
        NetworkSession.Instance?.World.Recycled(gameObject);
    }
}
[HarmonyPatch]
internal static class EquipmentInstantiationPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var type in GameTypes.All(typeof(Player).Assembly))
        {
            var root=GameTypes.Root(type);
            if(!typeof(BaseBuffEffect).IsAssignableFrom(root) && !typeof(BaseBulletPropertyComp).IsAssignableFrom(root) && root!=typeof(WuZi) && root!=typeof(RewardTool) && root!=typeof(Reward) && root!=typeof(Player) && root!=typeof(PlayerLaserEmitter) && root!=typeof(PlayerJG)) continue;
            foreach(var method in type.GetMethods(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly))
                if((root!=typeof(Player) || method.Name=="A20" || type.Name.StartsWith("<A20>",StringComparison.Ordinal)) && !method.ContainsGenericParameters && GameTypes.CallsInstantiate(method)) yield return method;
        }
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        foreach(var instruction in instructions)
        {
            if(instruction.operand is MethodInfo method && method.DeclaringType==typeof(Object) && method.Name=="Instantiate" && method.IsGenericMethod && method.GetGenericArguments()[0]==typeof(GameObject))
            {
                var types=method.GetParameters().Select(p=>p.ParameterType==method.GetGenericMethodDefinition().GetGenericArguments()[0]?typeof(GameObject):p.ParameterType).ToArray();
                if(typeof(BaseBulletPropertyComp).IsAssignableFrom(__originalMethod.DeclaringType) && types.Length==1)
                {
                    var loadOwner=new CodeInstruction(OpCodes.Ldarg_0);
                    instruction.MoveLabelsTo(loadOwner);instruction.MoveBlocksTo(loadOwner);
                    yield return loadOwner;
                    instruction.operand=AccessTools.Method(typeof(EquipmentVisuals),nameof(EquipmentVisuals.SpawnProjectileChild));
                }
                else instruction.operand=AccessTools.Method(typeof(EquipmentVisuals),nameof(EquipmentVisuals.Spawn),types);
                if(instruction.operand==null) throw new InvalidOperationException("Unsupported equipment instantiation: "+method);
            }
            yield return instruction;
        }
    }
}
[HarmonyPatch(typeof(GameManager),"AA1")]
internal static class SupplySpawnPatch
{
    private static bool Prefix(string path)
    {
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {DropTrial:true} pilot && path=="物资预制体")
        {pilot.OnSupplyCast();return false;}
#endif
        if(!CoopSession.Active || path!="物资预制体") return true;
        if(HeroDualCombatBridge.DualActive)
        {
            HeroDualCombatSync.CastSupply();
            return false;
        }
        if(CoopSession.Host) Spawn(ActorContexts.Current!,NetworkSession.Instance!.Epoch,path);
        return false;
    }
    private static async void Spawn(CoopActor actor,uint epoch,string key)
    {
        var prefab=(await BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<GameObject>(DataMgr.AssetPathDic[key])).Result;
        if(NetworkSession.Instance==null || NetworkSession.Instance.Epoch!=epoch || actor.Player==null || actor.Dead) return;
        using(actor.Enter())
        {
            var clone=EquipmentVisuals.Spawn(prefab);
            clone.transform.position=new Vector3(Player.Heart.position.x,clone.transform.position.y,0);
        }
    }
}

[HarmonyPatch]
internal static class BuffEventPatch
{
    private static readonly Dictionary<(EventManager Manager, EventId Id, CoopActor Owner, Action<object[]> Original),
        (Action<object[]> Callback, int Count)> wrappers = new();
#if THOIFNET_TEST
    internal static (CoopActor? Owner,Delegate Original) Inspect(Action<object[]> callback)
    {
        foreach(var pair in wrappers)
            if(pair.Value.Callback==callback) return (pair.Key.Owner, pair.Key.Original);
        return (ActorContexts.Resolve(callback.Target),callback);
    }
#endif
    internal static void Reset()
    {
        // A retry can retire the actor before Unity calls OnDestroy. Remove
        // the actual registered delegates while we still have their identities.
        foreach (var (key, registration) in wrappers)
            for (int i = 0; i < registration.Count; i++)
                key.Manager.UnRegisterEvent(key.Id, registration.Callback);
        wrappers.Clear();
    }
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(EventManager),nameof(EventManager.RegisterEvent));
        yield return AccessTools.Method(typeof(EventManager),nameof(EventManager.UnRegisterEvent));
    }
    private static void Prefix(EventManager __instance, EventId __0, ref Action<object[]> __1, MethodBase __originalMethod)
    {
        if(!CoopSession.Active) return;
        bool removal=__1.Target is BuffContainer && __1.Method.Name is "OnBuffRemoved" or "OnBuffRemovedByBuffID";
        if(!CoopSession.Host && (!removal || ActorContexts.Primary is not {Id:2})) return;
#if THOIFNET_TEST
        // OnEnable subscribes before InitFinish assigns a shooter. OnDisable must
        // remove the same native delegate even if this pool loan now belongs to P1.
        if(__1.Target is Bullet && NetworkSession.Instance?.Pilot is {OutputPilot:true}) return;
#endif
        var owner=ActorContexts.Resolve(__1.Target)??ActorContexts.Current;
        if(owner==null) return;
        var key = (__instance, __0, owner, __1);
        bool removing = __originalMethod.Name == nameof(EventManager.UnRegisterEvent);
        if(!wrappers.TryGetValue(key,out var registration))
        {
            if(removing) return;
            var original=__1;
            registration.Callback=args=>{
                if(owner.Player==null || (ActorContexts.Current!=null && ActorContexts.Current!=owner)) return;
                if(owner.Dead)
                {
                    // Buff expiration is a one-shot event. Deliver only to the
                    // original container once its actor can run removal hooks.
                    if(removal && HeroDualCombatBridge.DualActive && owner==ActorContexts.Primary)
                        owner.FinishEffectsOnRevive += () => original(args);
                    return;
                }
                using(owner.Enter()) original(args);
            };
        }
        __1=registration.Callback;
        registration.Count += removing ? -1 : 1;
        if (registration.Count == 0) wrappers.Remove(key);
        else wrappers[key] = registration;
    }
}


[HarmonyPatch(typeof(ToolFun),nameof(ToolFun.ShowEffect),new[]{typeof(GameObject),typeof(Vector3),typeof(bool),typeof(Transform)})]
internal static class EquipmentNativeEffect
{
    private static void Postfix(GameObject prefab,GameObject __result)=>EquipmentVisuals.TrackKnownEffect(prefab,__result);
}
