using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

[HarmonyPatch]
internal static class ActorEventPatch
{
    private sealed class Registration
    {
        internal readonly Func<object[],object> Callback;
        internal int Count;
        internal Registration(CoopActor owner,Func<object[],object> original)
        {
            Callback=args=>{
                if(owner.Dead || owner.Player==null || (ActorContexts.Current!=null && ActorContexts.Current!=owner)) return null!;
                using(owner.Enter()) return original(args);
            };
        }
    }

    private static readonly Dictionary<string,Dictionary<(CoopActor Owner,Func<object[],object> Original),Registration>> wrappers=new();
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(EventMgr), nameof(EventMgr.RegisterEvent), new[] { typeof(string), typeof(Func<object[],object>) });
        yield return AccessTools.Method(typeof(EventMgr), nameof(EventMgr.UnRegisterEvent), new[] { typeof(string), typeof(Func<object[],object>) });
    }
    internal static void Reset()
    {
        foreach(var (name,handlers) in wrappers)
            foreach(var registration in handlers.Values)
                for(int i=0;i<registration.Count;i++) EventMgr.UnRegisterEvent(name,registration.Callback);
        wrappers.Clear();
    }
    internal static void EventDeleted(string name)=>wrappers.Remove(name);
    internal static void AllEventsDeleted()=>wrappers.Clear();

    private static void Prefix(string __0,ref Func<object[],object> __1,MethodBase __originalMethod)
    {
        bool registering=__originalMethod.Name==nameof(EventMgr.RegisterEvent);
        if(registering && (!CoopSession.Active || !CoopSession.Host)) return;
        if(!wrappers.TryGetValue(__0,out var handlers) && !registering) return;
        var owner=ActorContexts.Resolve(__1.Target)??ActorContexts.Current;
        var key=(Owner:owner!,Original:__1);
        if(registering)
        {
            if(owner==null) return;
            if(handlers==null) wrappers.Add(__0,handlers=new());
            if(!handlers.TryGetValue(key,out var registration))
                handlers.Add(key,registration=new Registration(owner,__1));
            registration.Count++;
            __1=registration.Callback;
        }
        else
        {
            if(!handlers!.TryGetValue(key,out var registration))
            {
                // A pooled callback target can have a different owner by the time it unregisters.
                foreach(var entry in handlers)
                {
                    if(entry.Key.Original!=__1) continue;
                    if(registration!=null) return;
                    key=entry.Key;registration=entry.Value;
                }
                if(registration==null) return;
            }
            __1=registration.Callback;
            if(--registration.Count!=0) return;
            handlers.Remove(key);
            if(handlers.Count==0) wrappers.Remove(__0);
        }
    }
}

[HarmonyPatch(typeof(EventMgr),nameof(EventMgr.DelEvent))]
internal static class ActorDeleteEventPatch
{
    private static void Postfix(string __0)=>ActorEventPatch.EventDeleted(__0);
}

[HarmonyPatch(typeof(EventMgr),nameof(EventMgr.DelEventAll))]
internal static class ActorDeleteAllEventsPatch
{
    private static void Postfix()=>ActorEventPatch.AllEventsDeleted();
}

[HarmonyPatch]
internal static class ActorTimerPatch
{
    private static IEnumerable<MethodBase> TargetMethods() => typeof(PETimer).GetMethods()
        .Where(m => m.Name.StartsWith("Add",StringComparison.Ordinal) && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(Action<int>));
    private static void Prefix(ref Action<int> __0)
    {
        if (!CoopSession.Active || !CoopSession.Host) return;
        var owner=ActorContexts.Current;var phaseFlow=EncounterFlow.Depth>0;
        var run = CoopSession.HeroInFlow;
        var scene = run?.Scene;
        if(owner==null && !phaseFlow && (run == null || run.Leaving)) return;
        var original=__0;
        __0=value => {
            if(run != null && (CoopSession.HeroInFlow != run || run.Scene != scene || run.Leaving)) return;
            if(owner!=null && owner.Player==null) return;
            if(phaseFlow) EncounterFlow.Depth++;
            try {if(owner!=null) {using(owner.Enter()) original(value);} else original(value);}
            finally {if(phaseFlow) EncounterFlow.Depth--;}
        };
    }
}

internal static class ProjectileOwners
{
    internal static readonly Dictionary<int,CoopActor> Owners = new Dictionary<int,CoopActor>();
    private static readonly ConditionalWeakTable<Collider2D,Binding> colliders=new();
    private static readonly ConditionalWeakTable<Bullet,Lifetime> lifetimes=new();

    private sealed class Lifetime { internal bool Reused; }
    private sealed class Binding
    {
        internal readonly Bullet Bullet;
        private readonly Lifetime lifetime;
        private readonly List<Transform> parents=new();

        internal Binding(Bullet bullet,Transform collider)
        {
            Bullet=bullet;
            lifetime=lifetimes.GetOrCreateValue(bullet);
            var root=bullet.transform;
            for(var node=collider;node!=root;)
            {
                node=node.parent;
                parents.Add(node);
            }
        }

        internal bool Matches(Collider2D collider)
        {
            if(lifetime.Reused || Bullet==null) return false;
            if(parents.Count==0) return true;
            if(!Bullet.gameObject.activeInHierarchy) return false;
            // Moving an intermediate parent can also change the nearest Bullet.
            var node=collider.transform;
            foreach(var parent in parents)
            {
                node=node.parent;
                if(node!=parent) return false;
            }
            return true;
        }
    }

    internal static Bullet? FindBullet(Collider2D collider)
    {
#if THOIFNET_TEST
        if(Wp0MeasurementTest.B11Audit) Wp0MeasurementTest.CollisionQueries++;
        if(Wp0MeasurementTest.B11bOff) return collider.GetComponentInParent<Bullet>();
#endif
        if(colliders.TryGetValue(collider,out var binding))
        {
            if(binding.Matches(collider))
            {
#if THOIFNET_TEST
                if(Wp0MeasurementTest.B11Audit) Wp0MeasurementTest.CollisionCacheHits++;
#endif
                return binding.Bullet;
            }
            colliders.Remove(collider);
        }
        var bullet=collider.GetComponentInParent<Bullet>();
        if(bullet!=null)
        {
#if THOIFNET_TEST
            long allocation=-1;
            if(Wp0MeasurementTest.B11Audit)
            {
                Wp0MeasurementTest.CollisionBindings++;
                if(!lifetimes.TryGetValue(bullet,out _)) Wp0MeasurementTest.CollisionLifetimes++;
                Performance.Wp0AllocationDelta(ref allocation);
            }
#endif
            colliders.Add(collider,new Binding(bullet,collider.transform));
#if THOIFNET_TEST
            if(Wp0MeasurementTest.B11Audit)
                Wp0MeasurementTest.CollisionAllocationBytes+=Math.Max(0,Performance.Wp0AllocationDelta(ref allocation));
#endif
        }
        return bullet;
    }

    internal static void Reuse(Bullet bullet)
    {
        Owners.Remove(bullet.GetInstanceID());
#if THOIFNET_TEST
        if(Wp0MeasurementTest.B11bOff) return;
#endif
        if(lifetimes.TryGetValue(bullet,out var lifetime))
        {
            lifetime.Reused=true;
            lifetimes.Remove(bullet);
        }
    }

    internal static void Reset() {Owners.Clear();colliders.Clear();lifetimes.Clear();}
}

[HarmonyPatch(typeof(Bullet), nameof(Bullet.OnSpawn))]
internal static class BulletReusePatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(Bullet __instance) => ProjectileOwners.Reuse(__instance);
}

[HarmonyPatch(typeof(Bullet), nameof(Bullet.InitFinish))]
internal static class BulletOwnerPatch
{
    private static void Prefix(Bullet __instance, Transform source,out ActorScope __state)
    {
        __state=default;
        if (!CoopSession.Active || !CoopSession.Host) return;
        var sourceOwner=ActorContexts.Resolve(source);
        if(__instance.isFromEnemy && sourceOwner==null) return;
        var owner=sourceOwner ?? ActorContexts.Current;
        if(owner!=null) {ProjectileOwners.Owners[__instance.GetInstanceID()]=owner;__state=owner.Enter();}
    }
#if THOIFNET_TEST
    private static void Postfix(Bullet __instance)
    {
        EquipmentTest.Grenade(__instance);
        FireStartupTest.NativeBullet(__instance);
    }
#endif
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}

[HarmonyPatch(typeof(Bullet), "OnTriggerEnter2D")]
internal static class ProjectileCollisionPatch
{
    private static void Prefix(Bullet __instance, Collider2D collision, out ActorScope __state)
    {
        __state=default;
        if(!CoopSession.Active || !CoopSession.Host) return;
        var owner=ActorContexts.Resolve(collision);
        if(owner==null) ProjectileOwners.Owners.TryGetValue(__instance.GetInstanceID(),out owner);
        if(owner!=null) __state=owner.Enter();
    }
    private static Exception? Finalizer(Exception? __exception, ActorScope __state) { __state.Dispose(); return __exception; }
}

[HarmonyPatch(typeof(Bullet), "OnHitPlayer")]
internal static class ProjectileDamagePatch
{
    private static bool Prefix(Bullet __instance)
    {
        if(!CoopSession.Active || !CoopSession.Host) return true;
        Player.Instance.Hit(null,(int)(__instance.Damage==0 ? 1 : __instance.Damage));
        if(__instance.CanBeBlockByPlayer && Player.CurrentState.State==State.Normal && !__instance.isDestoryed)
            AssetUtil.Recycle(__instance);
        return false;
    }
}

[HarmonyPatch(typeof(BattleManager), nameof(BattleManager.Invincible))]
internal static class CoopInvinciblePatch
{
    private static bool Prefix(BattleManager __instance, ref bool __result)
    {
        if(!CoopSession.Active || !CoopSession.Host) return true;
        __result=__instance.ReStarting || (Boss.Instance != null && Boss.Instance.Die) || ActorContexts.Actors.All(a=>a.Dead);
        return false;
    }
}

[HarmonyPatch(typeof(TargetBuffer), nameof(TargetBuffer.GetTarget))]
internal static class CoopTargetPatch
{
    private static bool Prefix(EnumTargetId targetId, ref Transform __result)
    {
        if(!CoopSession.Active || !CoopSession.Host || targetId!=EnumTargetId.Player || ActorContexts.Primary==null || CoopSession.Starting) return true;
        var origin=Boss.Instance!=null ? Boss.Instance.transform.position : ActorContexts.Primary.Player.transform.position;
        CoopActor? actor=null;var distance=float.PositiveInfinity;
        foreach(var candidate in ActorContexts.Actors)
        {
            if(candidate.Dead) continue;
            var next=(candidate.Player.transform.position-origin).sqrMagnitude;
            if(next<distance) {actor=candidate;distance=next;}
        }
        // Native boss tracking continues during the team defeat animation.
        __result=(actor??ActorContexts.Primary).Player.transform;
        return false;
    }
}

// Timed expiry can create an explosion without a collision callback.
[HarmonyPatch]
internal static class ProjectileHitContext
{
    private static IEnumerable<MethodBase> TargetMethods()=>typeof(Bullet).GetMethods().Where(m=>m.Name==nameof(Bullet.OnHit));
    private static void Prefix(Bullet __instance,out ActorScope __state)
    {
        __state=default;
        if(CoopSession.Active && CoopSession.Host && ProjectileOwners.Owners.TryGetValue(__instance.GetInstanceID(),out var owner)) __state=owner.Enter();
    }
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}

[HarmonyPatch]
internal static class EquipmentCollisionContext
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(BossHeart),"OnTriggerStay2D");
        yield return AccessTools.Method(typeof(BossPart),"OnTriggerStay2D");
        yield return AccessTools.Method(typeof(Patrol),"OnTriggerStay2D");
        yield return AccessTools.Method(typeof(Reward),"OnTriggerEnter2D");
    }
    private static void Prefix(Collider2D collision,out ActorScope __state)
    {
        __state=default;
        if(!CoopSession.Active || !CoopSession.Host) return;
        var owner=ActorContexts.Resolve(collision);
#if THOIFNET_TEST
        if(EquipmentTest.Enabled && owner==null && collision.CompareTag("PlayerAttack"))
            throw new InvalidOperationException("Unowned equipment collider: "+string.Join("/",collision.GetComponentsInParent<Transform>(true).Select(t=>t.name+"["+string.Join(",",t.GetComponents<Component>().Select(c=>c.GetType().Name))+"]")));
#endif
        if(owner!=null) __state=owner.Enter();
    }
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}

[HarmonyPatch(typeof(Reward),"Start")]
internal static class EquipmentRewardStart
{
    private static void Prefix(Reward __instance,out ActorScope __state)
    {
        __state=default;
        if(!CoopSession.Active || !CoopSession.Host) return;
        var owner=ActorContexts.Resolve(__instance);
        if(owner!=null) __state=owner.Enter();
    }
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}


// Native long-dash callbacks may be compiler singleton delegates with no owner field.
// Their Rigidbody/Transform tween target still identifies the player.
[HarmonyPatch(typeof(DG.Tweening.Tween),"DoGoto")]
internal static class ActorTweenContext
{
    internal static readonly Dictionary<DG.Tweening.Tween,CoopActor> Owners=new Dictionary<DG.Tweening.Tween,CoopActor>();
    internal static CoopActor? Owner(DG.Tweening.Tween tween)
    {
        if(Owners.TryGetValue(tween,out var owner)) return owner.Player!=null?owner:null;
        return ActorContexts.Resolve(tween.target is GameObject go?go.transform:tween.target);
    }
    internal static void KillPlayers()
    {
        foreach(var tween in Owners.Keys.ToArray()) DG.Tweening.TweenExtensions.Kill(tween,false);
        Owners.Clear();
    }
    private static void Prefix(DG.Tweening.Tween t,out ActorScope __state)
    {
        __state=default;if(!CoopSession.Active || !CoopSession.Host) return;
        var actor=Owner(t);if(actor!=null) __state=actor.Enter();
    }
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}

[HarmonyPatch]
internal static class ActorTweenCreation
{
    private static MethodBase TargetMethod()=>AccessTools.Method(typeof(DG.Tweening.Tween).Assembly.GetType("DG.Tweening.Core.TweenManager"),"AddActiveTween");
    private static void Prefix(DG.Tweening.Tween t)
    {
        ActorTweenContext.Owners.Remove(t);
        if(CoopSession.Active && CoopSession.Host && ActorContexts.Current!=null) ActorTweenContext.Owners.Add(t,ActorContexts.Current);
    }
}
[HarmonyPatch]
internal static class ActorTweenDespawn
{
    private static MethodBase TargetMethod()=>AccessTools.Method(typeof(DG.Tweening.Tween).Assembly.GetType("DG.Tweening.Core.TweenManager"),"Despawn",new[]{typeof(DG.Tweening.Tween),typeof(bool)});
    private static void Prefix(DG.Tweening.Tween t,out ActorScope __state)
    {
        __state=default;if(!CoopSession.Active || !CoopSession.Host) return;
        var actor=ActorTweenContext.Owner(t);if(actor!=null) __state=actor.Enter();
    }
    private static Exception? Finalizer(DG.Tweening.Tween t,Exception? __exception,ActorScope __state)
    {ActorTweenContext.Owners.Remove(t);__state.Dispose();return __exception;}
}
