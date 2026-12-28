using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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
                if(owner.Dead || owner.Destroying || !owner.Player || (ActorContexts.Current!=null && ActorContexts.Current!=owner)) return null!;
                if(original.Target is UnityEngine.Object target && !target) return null!;
                if(owner == HeroDualCamp.Guest && !HeroDualCamp.LocalActive) return null!;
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
#if THOIFNET_TEST
    internal static (CoopActor? Owner,Delegate Original) Inspect(string name,Func<object[],object> callback)
    {
        if(wrappers.TryGetValue(name,out var handlers))
            foreach(var pair in handlers)
                if(pair.Value.Callback==callback) return (pair.Key.Owner,pair.Key.Original);
        return (ActorContexts.Resolve(callback.Target),callback);
    }
#endif
    internal static void EventDeleted(string name)=>wrappers.Remove(name);
    internal static void AllEventsDeleted()=>wrappers.Clear();

    private static void Prefix(string __0,ref Func<object[],object> __1,MethodBase __originalMethod)
    {
#if THOIFNET_TEST
        if(__1.Target is Bullet && NetworkSession.Instance?.Pilot is {OutputPilot:true}) return;
#endif
        bool registering=__originalMethod.Name==nameof(EventMgr.RegisterEvent);
        if(registering && (!CoopSession.Active || !CoopSession.Host &&
            (!HeroDualCamp.LocalActive || ActorContexts.Resolve(__1.Target) != HeroDualCamp.Guest))) return;
        if(!wrappers.TryGetValue(__0,out var handlers) && !registering) return;
        var owner=ActorContexts.EventOwner(__1.Target);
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
    [ThreadStatic] private static bool schedulingLoading;

    // LevelSelected.AAA queues LoadingPanel.Show before the second grant commits
    // run.Scene. Losing that callback leaves m_WaitingForActivation set forever.
    internal static int ScheduleLoading(PETimer timer,Action<int> callback,double delay,TimeUnit unit,int count,bool unscaled)
    {
        schedulingLoading=true;
        try { return unscaled ? timer.AddUnscaledTimeTask(callback,delay,unit,count) : timer.AddTimeTask(callback,delay,unit,count); }
        finally { schedulingLoading=false; }
    }

    private static IEnumerable<MethodBase> TargetMethods() => typeof(PETimer).GetMethods()
        .Where(m => m.Name.StartsWith("Add",StringComparison.Ordinal) && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(Action<int>));
    private static bool EncounterTimerType(Type? type)
    {
        if(type==null) return false;
        var root=GameTypes.Root(type);
        return typeof(Boss).IsAssignableFrom(root) || typeof(BossPerformanceBase).IsAssignableFrom(root) ||
            typeof(SummonPerformanceBase).IsAssignableFrom(root);
    }

    private static bool CanRunResolveHitTimer(bool hitAnim)
    {
        if(Player.Instance==null) return false;
        if(!hitAnim) return Player.Rigidbody2D!=null;
        var animator=Player.Animator;
        if(animator==null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController==null || animator.layerCount<=0) return false;
        var clips=animator.GetCurrentAnimatorClipInfo(0);
        return clips.Length>0 && clips[0].clip!=null;
    }

    private static void Prefix(ref Action<int> __0)
    {
        if (schedulingLoading) return;
#if THOIFNET_TEST
        if(__0.Target is BossPerformance_Youmu && NetworkSession.Instance?.Pilot is {BladeTrial:true} blade &&
            __0.Method.Name is "<Update>b__129_7" or "<Update>b__129_8")
            __0=blade.TrackDashRecovery(__0);
        // ResolveHitAsync schedules a damping reset without retaining its PETimer id.
        if(NetworkSession.Instance?.Pilot is {Rescue:true,Open:true} pilot &&
            __0.Method.Name.StartsWith("<ResolveHitAsync>",StringComparison.Ordinal))
        {
            __0=pilot.BindHitTimer(__0);
            return;
        }
#endif
        if (!CoopSession.Active) return;
        // LoadAudios only returns a global AudioSource to AudioMgr's pool. A retry
        // or actor teardown must not discard that cleanup with the old scene.
        if (__0.Method.DeclaringType?.DeclaringType==typeof(AudioMgr) &&
            __0.Method.Name.StartsWith("<LoadAudios>b__",StringComparison.Ordinal)) return;
        bool isResolveHit=__0.Method.DeclaringType?.DeclaringType==typeof(Player) &&
            __0.Method.Name.StartsWith("<ResolveHitAsync>",StringComparison.Ordinal);
        var owner=ActorContexts.Current;
        bool guestTimer = !CoopSession.Host && owner is {Id:2} && ActorContexts.LocalGuestActive;
        // GJWO.Attack and InitAux queue instance callbacks without keeping their timer IDs.
        var doll=__0.Target as GJWO;
        if (!CoopSession.Host && !isResolveHit && !guestTimer && doll is null)
        {
            // TempPlayerUI creates the row after 30 ms and fills its cells
            // on subsequent timers. The trade has released P2's slot by then.
            var type=__0.Method.DeclaringType;
            if ((type==typeof(TempPlayerUI) || type?.DeclaringType==typeof(TempPlayerUI)) &&
                CoopSession.HeroInFlow is {Level:-1} camp)
            {
                var draw=__0;
                var visit=camp.Camp.Visit;
                var cycle=camp.Camp.Cycle;
                __0=id=>
                {
                    if (CoopSession.HeroInFlow!=camp || camp.Leaving || camp.Level!=-1 ||
                        visit!=camp.Camp.Visit || cycle!=camp.Camp.Cycle) return;
                    var previous=camp.BoundSave;
                    var data=Player.Data;
                    try
                    {
                        camp.Bind(2);
                        draw(id);
                        if (draw.Target is TempPlayerUI hud && hud && hud.gameObject==UIMgr.Instance.TempPlayerUI)
                            PersonalCampVitals.RefreshRow(hud, camp.Personal(2));
                    }
                    finally
                    {
                        previous.Bind(BaseSingleTon<SaveManager>.Instance);
                        Player.Data=data;
                    }
                };
            }
            return;
        }
        var phaseFlow=EncounterFlow.Depth>0;
        var heroOwner=HeroOwnerScope.ActiveOwner;
        if (heroOwner.HasValue && owner?.Id!=heroOwner.Value.OwnerId) owner=null;
        var run = CoopSession.HeroInFlow;
        var scene = run?.Scene;
        // The native entrance, dash and defeat sequences use both instance
        // delegates and closures. Some timers are never added to TimeTasks.
        bool enemyTimer=EncounterTimerType(__0.Method.DeclaringType);
        // A retry advances the room epoch before Again retires the old scene.
        bool encounterTip=run!=null && __0.Method.DeclaringType?.DeclaringType==typeof(HoreModeSettings) &&
            __0.Method.Name.StartsWith("<CreateTip>",StringComparison.Ordinal);
        bool roundTimer=enemyTimer || doll is not null || phaseFlow || isResolveHit || encounterTip;
        if(owner==null && !heroOwner.HasValue && !roundTimer && (run == null || run.Leaving)) return;
        Component? source=doll;
        if(enemyTimer && __0.Target is object target)
            source=target as Component ?? ActorContexts.CapturedOwner(target) as Component;
        var original=__0;
        bool spellExpiry = guestTimer && original.Method.DeclaringType?.DeclaringType == typeof(PlayerNormal) &&
            original.Method.Name.StartsWith("<ReleaseSkill>", StringComparison.Ordinal);
        var session=roundTimer ? NetworkSession.Instance : null;
        uint epoch=session?.Epoch??0;
        bool hitAnim=isResolveHit && original.Target?.GetType().Name=="<>c";
        __0=value => {
            if(run != null && (CoopSession.HeroInFlow != run || run.Scene != scene || run.Leaving)) return;
            if(roundTimer && (!CoopSession.Active || CoopSession.Unsafe || session!=NetworkSession.Instance ||
                session!=null && (!session.InBattle || session.Epoch!=epoch))) return;
            // A summon can disappear without a scene or round change.
            if(source is not null && (!source || source is SummonPerformanceBase summon && !summon.Summon)) return;
            // Same-scene retries can replace P2 before Player.Init's delayed
            // EnterLevelScene callback or an equipment timer runs.
            if(guestTimer && (owner != ActorContexts.Primary || !ActorContexts.LocalGuestActive)) return;
            if(owner!=null && (owner.Destroying || !owner.Player || !ActorContexts.Actors.Contains(owner))) return;
            // ReleaseSkill keeps both slots locked until its duration callback
            // installs the real cooldown. A downed actor cannot run it yet.
            if(spellExpiry && owner is {Dead:true})
            {
                owner.FinishEffectsOnRevive += () => original(value);
                return;
            }
            if(phaseFlow) EncounterFlow.Depth++;
            try
            {
                if(owner!=null)
                {
                    using(owner.Enter())
                    {
                        if(isResolveHit && !CanRunResolveHitTimer(hitAnim)) return;
                        original(value);
                    }
                }
                else if(heroOwner is { } bound)
                {
                    if(CoopSession.HeroInFlow != bound.Run || bound.Run.Leaving) return;
                    using(HeroOwnerScope.EnterBindOnly(bound.Run,bound.OwnerId))
                    {
                        if(isResolveHit && !CanRunResolveHitTimer(hitAnim)) return;
                        original(value);
                    }
                }
                else
                {
                    if(isResolveHit && !CanRunResolveHitTimer(hitAnim)) return;
                    original(value);
                }
            }
            finally {if(phaseFlow) EncounterFlow.Depth--;}
        };
    }
}

// Bind detached equipment at the same spawn boundary used by the host's visual tracker.
[HarmonyPatch(typeof(EquipmentVisuals), "Track")]
internal static class HeroGuestEquipmentOwner
{
    private static void Prefix(GameObject clone)
    {
        if (HeroDualCombatBridge.GuestLocalCombatActive && ActorContexts.Primary is {Id: 2} owner && clone)
            ActorContexts.Bind(clone, owner);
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
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {OutputPilot:true,Open:true} output && !__instance.isFromEnemy &&
            output.IceSource(source)) return;
#endif
        if (HeroDualCombatBridge.GuestLocalCombatActive && !__instance.isFromEnemy &&
            ActorContexts.Primary is {Id: 2} guest)
        {
            ProjectileOwners.Owners[__instance.GetInstanceID()] = guest;
            __state = guest.Enter();
            return;
        }
        if (!CoopSession.Active || !CoopSession.Host) return;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {BossPilot:true} pilot) pilot.ObserveEmitter(source);
        if(SuikaPatternTest.Enabled) SuikaPatternTest.Emitter(__instance,source);
#endif
        var sourceOwner=ActorContexts.Resolve(source);
        if(__instance.isFromEnemy && sourceOwner==null) return;
        var owner=sourceOwner ?? ActorContexts.Current;
        if(owner!=null) {ProjectileOwners.Owners[__instance.GetInstanceID()]=owner;__state=owner.Enter();}
    }
    private static void Postfix(Bullet __instance)
    {
#if THOIFNET_TEST
        if(CoopSession.Movement && CoopSession.Active && NetworkSession.Instance!.Pilot!.WavePilot==false && !NetworkSession.Instance.Pilot.ClownpieceBaseline && !NetworkSession.Instance.Pilot.ClownpiecePattern)
            throw new InvalidOperationException("Bullet initialized in movement-only practice: "+__instance.BulletType);
#endif
        HeroDualCombatSync.LocalShot(__instance);
#if THOIFNET_TEST
        EquipmentTest.Grenade(__instance);
        FireStartupTest.NativeBullet(__instance);
#endif
    }
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}

[HarmonyPatch(typeof(Bullet), "OnTriggerEnter2D")]
internal static class ProjectileCollisionPatch
{
    private static bool Prefix(Bullet __instance, Collider2D collision, out ActorScope __state)
    {
        __state=default;
        if (HeroDualCombatBridge.GuestLocalCombatActive)
        {
            if (!__instance.isFromEnemy && collision.tag is "BossCore" or "EnemyClone" or "EnemyClone1") return false;
            if (ProjectileOwners.Owners.TryGetValue(__instance.GetInstanceID(), out var guest))
                __state = guest.Enter();
            return true;
        }
        if(!CoopSession.Active || !CoopSession.Host) return true;
        var owner=ActorContexts.Resolve(collision);
        if(owner==null) ProjectileOwners.Owners.TryGetValue(__instance.GetInstanceID(),out owner);
        if(owner!=null) __state=owner.Enter();
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {OutputPilot:true,Open:true} output && !__instance.isFromEnemy)
        {
            output.BeginIceContact(__instance,collision);
            if(!output.Play && output.OutputRace && output.CancelContender(__instance,collision)) return false;
        }
        if(SuikaPatternTest.Enabled) SuikaPatternTest.Contact(__instance,collision);
        if(NetworkSession.Instance?.Pilot is {HitPilot:true,Open:true} pilot)
            pilot.NativeEntry(__instance,collision);
#endif
        return true;
    }
    private static Exception? Finalizer(Exception? __exception, ActorScope __state)
    {
        __state.Dispose();
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {OutputPilot:true,Open:true} output) output.EndIceContact();
#endif
        return __exception;
    }
}

[HarmonyPatch(typeof(Bullet), "OnHitPlayer")]
internal static class ProjectileDamagePatch
{
    internal static int Amount(float damage)=>damage==0 ? 1 : (int)damage;

    private static bool Prefix(Bullet __instance)
    {
#if THOIFNET_TEST
        if(!CoopSession.Host && NetworkSession.Instance?.Pilot is {HitPilot:true} guest && guest.ReferenceHit(__instance))
            return false;
#endif
        if(!CoopSession.Active || !CoopSession.Host) return true;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {WavePilot:true} pilot)
        {
            if(pilot.HitPilot && pilot.Open) pilot.NativeHit(__instance);
            return false;
        }
        if(SuikaPatternTest.Enabled) SuikaPatternTest.Hit(__instance);
#endif
        Player.Instance.Hit(null,Amount(__instance.Damage));
        if(__instance.CanBeBlockByPlayer && Player.CurrentState.State==State.Normal && !__instance.isDestoryed)
            AssetUtil.Recycle(__instance);
        return false;
    }
}

// Native beams share one interval on each target. Keep the native field for P1
// and advance P2's interval only when the game advances that target's timer.
[HarmonyPatch]
internal static class GuestHitCooldown
{
    private static readonly Dictionary<Component,float> remaining=new();
    internal static void Reset()=>remaining.Clear();

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var type in new[] {typeof(Boss),typeof(BossPart),typeof(Patrol)})
        {
            yield return AccessTools.DeclaredMethod(type,"Hit");
            yield return AccessTools.DeclaredMethod(type,"Update");
        }
        yield return AccessTools.DeclaredMethod(typeof(Summon),"Hit");
        yield return AccessTools.DeclaredMethod(typeof(Patrol),"ResetCombatTimers");
    }

#if THOIFNET_TEST
    internal static bool GuestAttackerOverride;
#endif
    private static bool IsGuest => ActorContexts.Current?.Id == 2
#if THOIFNET_TEST
        || GuestAttackerOverride
#endif
        || HeroDualCombatSync.PeerContact
        ;

    private static float Read(float native,Component target)
    {
        if(!IsGuest) return native;
        return remaining.TryGetValue(target,out var value)?value:0;
    }

    private static float Start(float interval,Component target,float native)
    {
        if(!IsGuest) return interval;
        remaining[target]=interval;
        return native;
    }

    private static void Tick(Component target)
    {
        if(remaining.Count==0 || !remaining.TryGetValue(target,out var value)) return;
        value-=Time.deltaTime;
        if(value>0) remaining[target]=value;
        else remaining.Remove(target);
    }

    private static void ClearTarget(Component target)=>remaining.Remove(target);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        // Hit checks and sets the interval only for nonzero hitInterval. Summon.Hit
        // later writes a death sentinel, which must stay on the native target.
        // Summon uses the field declared by Patrol. Use the exact IL operand.
        var store=code.First(i=>i.opcode==OpCodes.Stfld && i.operand is FieldInfo {Name:"m_HitCD"});
        var field=(FieldInfo)store.operand;
        if(__originalMethod.Name=="Hit")
        {
            var load=code.Single(i=>i.LoadsField(field));
            code.InsertRange(code.IndexOf(load)+1,new[] {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(GuestHitCooldown),nameof(Read)))
            });
            code.InsertRange(code.IndexOf(store),new[] {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld,field),
                new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(GuestHitCooldown),nameof(Start)))
            });
        }
        else
        {
            var action=__originalMethod.Name=="Update"?nameof(Tick):nameof(ClearTarget);
            code.InsertRange(code.IndexOf(store)+1,new[] {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(GuestHitCooldown),action))
            });
        }
#if THOIFNET_TEST
        if(__originalMethod.DeclaringType==typeof(Boss) && __originalMethod.Name=="Hit" &&
            Plugin.Isolated && Plugin.LoopbackTest && Environment.GetEnvironmentVariable("THOIFNET_SUIKA_WAVE") is "output" or "output-break" or "output-race" or "output-life" or "output-terminal" or "output-deadline" or "output-items" or "output-repeat" or "output-free" or "output-trace" or "output-play" or "output-move")
        {
            var redirected=Transpilers.MethodReplacer(code,AccessTools.PropertySetter(typeof(Player),nameof(Player.CurExp)),
                AccessTools.Method(typeof(MovementPilotTest),nameof(MovementPilotTest.HitExperience)));
            return Transpilers.MethodReplacer(redirected,AccessTools.Method(typeof(Player),"增加氛围"),
                AccessTools.Method(typeof(MovementPilotTest),nameof(MovementPilotTest.HitMood)));
        }
#endif
        return code;
    }
}

// Native Boss, Patrol and some Bullet paths award XP directly to Player.Instance.
// Redirect only inside a host-side P2 projectile contact, including after recycle.
[HarmonyPatch(typeof(Player), nameof(Player.CurExp), MethodType.Setter)]
internal static class HeroPeerExperience
{
    private static bool Prefix(Player __instance, float __0)
    {
        if (!HeroDualCombatSync.PeerContact) return true;
        HeroDualCombatSync.Credit(__0 - __instance.CurExp);
        return false;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.增加氛围))]
internal static class HeroPeerMood
{
    private static bool Prefix() => !HeroDualCombatSync.PeerContact;
}

[HarmonyPatch(typeof(BattleManager), nameof(BattleManager.Invincible))]
internal static class CoopInvinciblePatch
{
    private static bool Prefix(BattleManager __instance, ref bool __result)
    {
        if(!CoopSession.Active || !CoopSession.Host) return true;
        bool allDown=ActorContexts.Actors.All(a=>a.Dead);
        if (HeroDualCombatBridge.HostSingleP1Active) allDown = HeroDualCombatBridge.TeamDown;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {Rescue:true} pilot) allDown&=pilot.PeerDown;
        if(ClownpiecePatternTest.LiveGuestTarget!=null) allDown=false;
#endif
        __result=__instance.ReStarting || (Boss.Instance != null && Boss.Instance.Die) || allDown;
        return false;
    }
}

[HarmonyPatch(typeof(TargetBuffer), nameof(TargetBuffer.GetTarget))]
internal static class CoopTargetPatch
{
    private static bool Prefix(EnumTargetId targetId, ref Transform __result)
    {
        if(!CoopSession.Active || !CoopSession.Host || targetId!=EnumTargetId.Player || CoopSession.Starting) return true;
        var primary=ActorContexts.Primary;
        if(primary==null || primary.Destroying || !primary.Player) return true;
        var origin=Boss.Instance!=null ? Boss.Instance.transform.position : primary.Player.transform.position;
        CoopActor? actor=null;var distance=float.PositiveInfinity;
        foreach(var candidate in ActorContexts.Actors)
        {
            if(candidate.Dead || candidate.Destroying || !candidate.Player) continue;
            var next=(candidate.Player.transform.position-origin).sqrMagnitude;
            if(next<distance) {actor=candidate;distance=next;}
        }
        // Keep the same nearest-living-player rule when P2 is a mirror.
        if (HeroDualCombatSync.LiveGuestTarget is Transform peer && (peer.position - origin).sqrMagnitude < distance)
        {
            __result = peer;
            return false;
        }
#if THOIFNET_TEST
        if(ClownpiecePatternTest.LiveGuestTarget is {} guest && (guest.position-origin).sqrMagnitude<distance)
        {
            __result=guest;
            return false;
        }
        if(actor==null && NetworkSession.Instance?.Pilot is {Rescue:true,PeerDown:false} pilot)
        {
            __result=pilot.Survivor;
            return false;
        }
#endif
        // Native boss tracking continues during the team defeat animation.
        __result=(actor??primary).Player.transform;
        return false;
    }
}

// Factory batteries and Eientei's robots can still tick after StopActors.
// Player.Instance can outlive its entry in the native target stack.
[HarmonyPatch]
internal static class CoopDeviceTarget
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(DeviceBase), nameof(DeviceBase.IsActive));
        yield return AccessTools.DeclaredMethod(typeof(Robot2), "LateUpdate");
    }

    private static bool Prefix() =>
        !CoopSession.Active || !CoopSession.Host ||
        !CoopSession.Starting && ActorContexts.Primary is { Initialized:true, Destroying:false } actor &&
        actor.Player && actor.Player.gameObject.activeInHierarchy && Player.CurrentState != null;
}

// Timed expiry can create an explosion without a collision callback.
[HarmonyPatch]
internal static class ProjectileHitContext
{
    private static IEnumerable<MethodBase> TargetMethods()=>typeof(Bullet).GetMethods().Where(m=>m.Name==nameof(Bullet.OnHit));
    private static void Prefix(Bullet __instance,out ActorScope __state)
    {
        __state=default;
        if (HeroDualCombatBridge.GuestLocalCombatActive &&
            ProjectileOwners.Owners.TryGetValue(__instance.GetInstanceID(), out var guest))
            __state = guest.Enter();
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
    private static void Prefix(Collider2D collision,out (ActorScope Actor, HeroDualCombatSync.SupplyImpact Supply) __state)
    {
        __state=default;
        if(!CoopSession.Active || !CoopSession.Host) return;
        if(HeroDualCombatBridge.DualActive)
        {
            __state.Supply=new HeroDualCombatSync.SupplyImpact(collision);
            if(__state.Supply.Active) return;
        }
        var owner=ActorContexts.Resolve(collision);
#if THOIFNET_TEST
        if(EquipmentTest.Enabled && owner==null && collision.CompareTag("PlayerAttack"))
            throw new InvalidOperationException("Unowned equipment collider: "+string.Join("/",collision.GetComponentsInParent<Transform>(true).Select(t=>t.name+"["+string.Join(",",t.GetComponents<Component>().Select(c=>c.GetType().Name))+"]")));
#endif
        if(owner!=null) __state.Actor=owner.Enter();
    }
    private static Exception? Finalizer(Exception? __exception,(ActorScope Actor, HeroDualCombatSync.SupplyImpact Supply) __state)
    {
        __state.Supply.Dispose();
        __state.Actor.Dispose();
        return __exception;
    }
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
        __state=default;if(!CoopSession.Active || !CoopSession.Host && !HeroDualCamp.LocalActive) return;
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
        // StopActors must retire P2's child and untargeted tweens on retry too.
        if(CoopSession.Active && ActorContexts.Current is CoopActor owner &&
            (CoopSession.Host || owner.Id == 2 && ActorContexts.LocalGuestActive))
            ActorTweenContext.Owners.Add(t,owner);
    }
}
[HarmonyPatch]
internal static class ActorTweenDespawn
{
    private static MethodBase TargetMethod()=>AccessTools.Method(typeof(DG.Tweening.Tween).Assembly.GetType("DG.Tweening.Core.TweenManager"),"Despawn",new[]{typeof(DG.Tweening.Tween),typeof(bool)});
    private static void Prefix(DG.Tweening.Tween t,out ActorScope __state)
    {
        __state=default;if(!CoopSession.Active || !CoopSession.Host && HeroDualCamp.Guest == null) return;
        var actor=ActorTweenContext.Owner(t);if(actor!=null) __state=actor.Enter();
    }
    private static Exception? Finalizer(DG.Tweening.Tween t,Exception? __exception,ActorScope __state)
    {ActorTweenContext.Owners.Remove(t);__state.Dispose();return __exception;}
}
