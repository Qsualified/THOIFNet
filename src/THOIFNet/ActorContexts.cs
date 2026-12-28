using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal sealed class CoopActor
{
    internal readonly int Id;
    internal readonly Player Player;
    internal readonly GameObject Root;
    internal PlayerData Data;
    internal readonly object State;
    internal GameInput Input;
    internal float SprintDebounceUntil;
    internal uint SprintInput,ActionInput;
    internal bool Initialized;
    internal bool Ready;
    internal int HeroPropAward;
    internal bool UsedDreamDiary;
    internal bool Dead;
    internal bool LifelineAvailable=true;
    internal Coroutine? Revival;
    internal Action? FinishEffectsOnRevive;
    internal bool Destroying;
    internal bool CanSample => Initialized && !Destroying && Player;
    internal Collider2D[] DeathColliders = System.Array.Empty<Collider2D>();
    internal Renderer[] DeathRenderers = System.Array.Empty<Renderer>();
    internal CoopActor(int id, Player player)
    {
        Id = id;
        Player = player;
        Root = player.transform.parent.gameObject;
        var hero = CoopSession.CampScene ?? CoopSession.HeroInFlow;
        bool heroFlow = hero != null;
        if(CoopSession.Movement)
        {
            Data=BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data;
            State=ActorFields.Create();
            return;
        }
        // The sole local Boss P2 already owns the guest's temporary battle
        // slot. Only a second player on the host needs a separate data clone.
        bool localArena = !CoopSession.Host && HeroDualCombatBridge.ArenaActive;
        Data = hero != null ? hero.CampPersonal(id) : id == 1 || localArena ?
            BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data : UnityEngine.Object.Instantiate(CoopSession.Template);
        if (!heroFlow && !localArena) EquipmentCatalog.Apply(Data,NetworkSession.Instance?.Lobby.Choices[id-1]??EquipmentCatalog.Default,id);
        State = ActorFields.Create();
        for(var i=0;i<ActorContexts.Fields.Length;i++)
        {
            var field=ActorContexts.Fields[i];
            if(field.DeclaringType==typeof(PlayerNormal)) {ActorFields.Set(State,i,0);continue;}
            if(field.DeclaringType==typeof(BEIceShield)) {ActorFields.Set(State,i,false);continue;}
            if(id==2 && field.DeclaringType==typeof(PlayerEmitterA)) {ActorFields.Set(State,i,field.FieldType.IsValueType?Activator.CreateInstance(field.FieldType):null);continue;}
            if(field.DeclaringType!=typeof(SpellChange)) continue;
            if(field.Name==nameof(SpellChange.PlayerNormal)) ActorFields.Set(State,i,player.GetComponent<PlayerNormal>());
            else if(id==2)
            {
                var slot=field.Name==nameof(SpellChange.QTimes)?0:1;
                var card=Data.CurEquipSpellCards[slot].ID;
                var count=card<0?0:DataMgr.SpellCardDic[card].times;
                ActorFields.Set(State,i,heroFlow ? (slot == 0 ? Data.QTimes : Data.ETimes) : card<0?0:count==0?9999999:count);
            }
        }
        if (id == 2)
        {
            for (var i = 0; i < ActorContexts.Fields.Length; i++)
            {
                var field = ActorContexts.Fields[i];
                // P2 receives network input. The host's window, Steam overlay and
                // partially released physical trigger must not seed P2's input state.
                if (field.DeclaringType==typeof(InputMgr))
                {
                    switch(field.Name)
                    {
                        case nameof(InputMgr.m_Focus):
                        case "s_WindowFocused": ActorFields.Set(State,i,true); continue;
                        case "s_OverlayOpen": ActorFields.Set(State,i,false); continue;
                        case "s_ReleasingSprint": ActorFields.Set(State,i,null); continue;
                    }
                }
                var value=ActorFields.Get(State,i);
                if (value is Delegate action)
                {
                    Delegate? filtered = null;
                    foreach (var invocation in action.GetInvocationList())
                        if (ActorContexts.Resolve(invocation.Target) == null)
                            filtered = Delegate.Combine(filtered, invocation);
                    ActorFields.Set(State,i,filtered);
                }
                else if (field.DeclaringType == typeof(Player) && value is IList list)
                {
                    var copy = (IList)Activator.CreateInstance(field.FieldType);
                    foreach (var item in list) copy.Add(item);
                    ActorFields.Set(State,i,copy);
                }
            }
        }
    }
    internal ActorScope Enter() => ActorContexts.Enter(this);
    internal void Capture() {ActorFields.CapturePlayer(State);ActorFields.CaptureInput(State);}
    internal void Apply()
    {
        ActorFields.ApplyPlayer(State);ActorFields.ApplyInput(State);
        BindSave();
    }
    internal void BindSave()
    {
        if ((CoopSession.CampScene ?? CoopSession.HeroInFlow) is HeroRun hero) hero.Bind(Id);
        else BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data = Data;
    }
}

internal readonly struct ActorScope : IDisposable
{
    private readonly CoopActor? actor;
    private readonly CoopActor? previous;
    private readonly bool ambientInPlace;
    internal ActorScope(CoopActor actor, CoopActor? previous,bool ambientInPlace=false)
    {this.actor=actor;this.previous=previous;this.ambientInPlace=ambientInPlace;}
    public void Dispose()
    {
        // A retry can reset the actor list inside a native callback. Its old
        // scope no longer owns the ambient player or the save binding.
        if(actor==null || ActorContexts.Current!=actor) return;
        var perfStart=System.Diagnostics.Stopwatch.GetTimestamp();
        // The living primary still owns the statics. Enter captures them
        // before switching owners. Death and the camp overlay restore now.
        bool keepPrimary=ambientInPlace && !actor.Dead && !CoopSession.CampOverlay;
        if(!keepPrimary) actor.Capture();
        ActorContexts.Current = previous;
        if (ambientInPlace && actor == HeroDualCamp.Guest) HeroDualCamp.RestoreBindings();
        else if (previous != null) previous.Apply();
        else if(keepPrimary) actor.BindSave();
        else ActorContexts.ApplyAmbient();
        Performance.ContextTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-perfStart;
    }
}

internal static class ActorContexts
{
    internal static readonly List<CoopActor> Actors = new List<CoopActor>();
    internal static CoopActor? Current;
    internal static CoopActor? Primary => Actors.Count == 0 ? null : Actors[0];
    internal static bool HasPlayerPair => Actors.Count==2 && Actors[0].CanSample && Actors[1].CanSample;
    // Combat init can arrive while the retired camp player's OnDestroy is pending.
    internal static bool LocalGuestActive => HeroDualCamp.Guest != null
        ? HeroDualCamp.LocalActive : HeroDualCombatBridge.GuestLocalCombatActive;
    internal static readonly FieldInfo[] Fields = new[] { typeof(Player), typeof(InputMgr),typeof(PlayerNormal),typeof(PlayerEmitterA),typeof(BEIceShield),typeof(PlayerAttack) }
        .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        .Where(f => !f.IsLiteral && !f.IsInitOnly)
        .Concat(new[]{AccessTools.Field(typeof(SpellChange),nameof(SpellChange.QTimes)),AccessTools.Field(typeof(SpellChange),nameof(SpellChange.ETimes)),AccessTools.Field(typeof(SpellChange),nameof(SpellChange.PlayerNormal))}).ToArray();
    private static readonly Dictionary<int, CoopActor> components = new Dictionary<int, CoopActor>();
    private static readonly Dictionary<Type,Func<object,object?>?> ownerFields=new();
    internal static CoopActor Register(Player player, int id)
    {
        var actor = new CoopActor(id, player);
        Actors.Add(actor);
        foreach (var component in actor.Root.GetComponentsInChildren<Component>(true))
            if (component != null) components[component.GetInstanceID()] = actor;
        return actor;
    }
    internal static void Bind(GameObject root,CoopActor actor)
    {foreach(var component in root.GetComponentsInChildren<Component>(true)) if(component!=null) components[component.GetInstanceID()]=actor;}
    private static readonly AccessTools.FieldRef<BuffContainer,IBuffOwner> buffOwner=AccessTools.FieldRefAccess<BuffContainer,IBuffOwner>("_owner");
    internal static IBuffOwner? BuffOwner(BuffContainer container) => buffOwner(container);

    internal static CoopActor? EventOwner(object? target)
    {
        // Bosses and summons may attach their own listeners inside a player's
        // hit callback. Their buffs must not inherit that player's lifetime.
        if (target is BuffContainer or BaseBuff or BaseBuffEffect) return Resolve(target);
        return Resolve(target) ?? Current;
    }
    internal static CoopActor? Resolve(object? target)
    {
        if (target is Component component)
        {
            if(component==null) return null;
            var id=component.GetInstanceID();
            if(component is Bullet && ProjectileOwners.Owners.TryGetValue(id,out var projectileOwner)) return projectileOwner;
            if(component is Collider2D collider)
            {
                var bullet=ProjectileOwners.FindBullet(collider);
                if(bullet!=null && ProjectileOwners.Owners.TryGetValue(bullet.GetInstanceID(),out var collisionOwner)) return collisionOwner;
            }
            if(components.TryGetValue(id,out var mapped)) return mapped;
            if (Primary is {Id: 2} guest && HeroDualCombatBridge.GuestBattle)
            {
                var bulletOwner = component.GetComponentInParent<Bullet>(true);
                if (bulletOwner != null)
                    return !bulletOwner.isFromEnemy && ProjectileOwners.Owners.TryGetValue(
                        bulletOwner.GetInstanceID(), out var owner) ? owner : null;
                if (component is Emitter emitter && emitter._userType == EmitterUserType.Player &&
                    emitter.GetComponentInParent<Boss>(true) == null && emitter.GetComponentInParent<Patrol>(true) == null)
                    return guest;
            }
            var transform=component.transform;
            foreach(var candidate in Actors)
                if(candidate.Root!=null && transform.IsChildOf(candidate.Root.transform))
                {components[id]=candidate;return candidate;}
            return null;
        }
        if(target is BuffContainer container) return Resolve(BuffOwner(container)?.Mono);
        if(target is BaseBuffEffect effect) return Resolve(effect.BaseBuff?.Owner?.Mono);
        if(target is BaseBuff buff) return Resolve(buff.Owner?.Mono);
        if(target==null) return null;
        var captured=CapturedOwner(target);
        return captured==null ? null : Resolve(captured);
    }

    internal static object? CapturedOwner(object target)
    {
        var type = target.GetType();
#if THOIFNET_TEST
        if(Wp0MeasurementTest.B11aOff)
        {
            if(!reflectionOwnerFields.TryGetValue(type,out var field))
                reflectionOwnerFields[type]=field=type.GetField("<>4__this",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            return field?.GetValue(target);
        }
#endif
        if(!ownerFields.TryGetValue(type,out var readOwner))
            ownerFields[type]=readOwner=CompileOwnerField(type);
        return readOwner?.Invoke(target);
    }
#if THOIFNET_TEST
    private static readonly Dictionary<Type,FieldInfo?> reflectionOwnerFields=new();
#endif
    internal static void WarmEmitterOwners()
    {
        foreach(var emitter in new[]{typeof(BulletEmitter),typeof(RangeEmitter)})
            foreach(var type in emitter.GetNestedTypes(BindingFlags.NonPublic))
                ownerFields[type]=CompileOwnerField(type);
    }
    private static Func<object,object?>? CompileOwnerField(Type type)
    {
        var field=type.GetField("<>4__this",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
        if(field==null) return null;
#if THOIFNET_TEST
        using var compilation=Wp0MeasurementTest.Enabled?new Wp0MeasurementTest.Segment("B11a.Compile:"+type.FullName):default;
#endif
        var declaring=field.DeclaringType!;
        var method=new DynamicMethod("ReadClosureOwner",typeof(object),new[]{typeof(object)},typeof(ActorContexts).Module,true);
        var il=method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(declaring.IsValueType?OpCodes.Unbox:OpCodes.Castclass,declaring);
        il.Emit(OpCodes.Ldfld,field);
        if(field.FieldType.IsValueType) il.Emit(OpCodes.Box,field.FieldType);
        il.Emit(OpCodes.Ret);
        return (Func<object,object?>)method.CreateDelegate(typeof(Func<object,object?>));
    }
    internal static void Reset()
    {
        // A victory while down skips Revive. Release only Die's permanent
        // input lock before retiring that player, never a timed cutscene lock.
        if (Primary is { Dead: true } && float.IsPositiveInfinity(Player.PlayerCantOprate))
            Player.PlayerCantOprate = 0f;
        HeroDualCamp.Reset();
        ActorEventPatch.Reset();BuffEventPatch.Reset();ActorTweenContext.Owners.Clear();GuestHitCooldown.Reset();
        Actors.Clear(); components.Clear(); Current=null; ProjectileOwners.Reset();
    }
    private static CoopActor Ambient
    {
        get {foreach(var actor in Actors) if(!actor.Dead) return actor; return Primary!;}
    }
    private static void CaptureAmbient()
    {
        ActorFields.CapturePlayer(Ambient.State);ActorFields.CaptureInput(Primary!.State);
    }
    internal static void ApplyAmbient()
    {
        var player=Ambient;
        ActorFields.ApplyPlayer(player.State);ActorFields.ApplyInput(Primary!.State);
        if (CoopSession.CampOverlay && CoopSession.Hero is { RestoringCamp:false }) CoopSession.BindBoss();
        else if ((CoopSession.CampScene ?? CoopSession.HeroInFlow) is HeroRun hero)
            // The sole guest actor still owns the save during ResultSent and OnDestroy.
            hero.Bind(HeroDualCombatBridge.Enabled && !CoopSession.Host && Primary?.Id == 2 ? 2 : 1);
        else BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data=player.Data;
    }
    internal static ActorScope Enter(CoopActor actor)
    {
        if(CoopSession.Movement || Current==actor) return default;
        var perfStart=System.Diagnostics.Stopwatch.GetTimestamp();
        var previous=Current;
        // With the living primary in ambient scope, both Player and InputMgr
        // already belong to this actor. A native menu can still have bound a save.
        if(previous==null && actor==Primary && !actor.Dead)
        {
            if (actor == HeroDualCamp.Guest) HeroDualCamp.Bind();
            else actor.BindSave();
            Current=actor;
            Performance.ContextTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-perfStart;
            return new ActorScope(actor,null,ambientInPlace:true);
        }
        if(previous!=null) previous.Capture(); else CaptureAmbient();
        actor.Apply();
        Current=actor;
        Performance.ContextTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-perfStart;Performance.ContextSwitches++;
        return new ActorScope(actor,previous);
    }
}

[HarmonyPatch]
internal static class ActorMethodPatch
{
    private static readonly MethodInfo emitterUpdate=AccessTools.DeclaredMethod(typeof(Emitter),"Update");
    private static readonly AccessTools.FieldRef<Emitter,bool> autoShot=AccessTools.FieldRefAccess<Emitter,bool>("_isAutoShoot");
    private static readonly AccessTools.FieldRef<Emitter,bool> autoArmed=AccessTools.FieldRefAccess<Emitter,bool>("auto");
    private static readonly AccessTools.FieldRef<Player,BuffContainer> playerBuffs =
        AccessTools.FieldRefAccess<Player,BuffContainer>("_buffContainer");
#if THOIFNET_TEST
    private static readonly bool profile=Environment.GetEnvironmentVariable("THOIFNET_CONTEXT_PROFILE")=="1";
    private static readonly Dictionary<MethodBase,int> switches=new();
    internal static void ReportProfile()
    {
        if(!profile || !CoopSession.Host) return;
        Plugin.Log.LogInfo("ACTOR CONTEXTS total="+switches.Values.Sum()+" top="+string.Join(", ",switches.OrderByDescending(p=>p.Value)
            .Take(20).Select(p=>$"{p.Key.DeclaringType!.FullName}.{p.Key.Name}={p.Value}")));
    }
#endif
    private static MethodBase[]? targets;
    internal static IEnumerable<MethodBase> TargetMethods()
    {
        if(targets==null)
        {
            var discovered=new List<MethodBase>();
            foreach(var target in FindTargets()) {discovered.Add(target);yield return target;}
            targets=discovered.ToArray();
        }
        else foreach(var target in targets) yield return target;
    }
    private static IEnumerable<MethodBase> FindTargets()
    {
        var roots = GameTypes.All(typeof(Player).Assembly).Where(t =>
            (t.Name.StartsWith("Player", StringComparison.Ordinal) && typeof(Component).IsAssignableFrom(t)) || typeof(PlayerStateBase).IsAssignableFrom(t) ||
            t == typeof(PlayerSpine) || t == typeof(SpineBase) || t == typeof(AuxItemMgr) || t==typeof(BuffContainer) || typeof(BaseBuffEffect).IsAssignableFrom(t) || t==typeof(WuZi) || t==typeof(RewardTool) || t==typeof(CanHitItem) || t==typeof(TriggerEvent) || typeof(Emitter).IsAssignableFrom(t)).ToArray();
        foreach (var root in roots)
        {
            // PlayerRenderPose only samples its own transforms. Its coroutine
            // must keep running while gameplay callbacks are gated on death.
            if (root == typeof(PlayerRenderPose)) continue;
            foreach (var method in root.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!method.ContainsGenericParameters && method.GetMethodBody() is MethodBody body && !(root == typeof(Player) && method.Name == "Start") && !PureInstanceMethod(method,body))
                    yield return method;
            foreach (var nested in NestedTypes(root))
                foreach (var method in nested.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    // These two completion handlers only forward a delegate.
                    // The player's actual callback retains its own owner check.
                    if (root == typeof(SpineBase) && (method.Name.StartsWith("<SetAnim>", StringComparison.Ordinal) ||
                        method.Name.StartsWith("<SetAnimForce>", StringComparison.Ordinal))) continue;
                    if (!nested.IsValueType && !method.ContainsGenericParameters && method.GetMethodBody() is MethodBody body && !PureInstanceMethod(method,body))
                        yield return method;
                }
        }
    }
    private static bool PureInstanceMethod(MethodInfo method,MethodBody body)
    {
        // The timer only waits and re-enables its own trigger. Blocking MoveNext
        // during a death would leave that buff on cooldown for the entire fight.
        if (method.DeclaringType==typeof(BuffEffectTrigger) && method.Name=="RecoverCooldown" ||
            method.DeclaringType?.DeclaringType==typeof(BuffEffectTrigger) &&
            method.DeclaringType.Name.StartsWith("<RecoverCooldown>",StringComparison.Ordinal)) return true;
        if(method.IsGenericMethod || method.DeclaringType!.IsGenericType || method.ReturnType.IsGenericType ||
            body.ExceptionHandlingClauses.Count!=0 || body.LocalVariables.Count!=0 ||
            method.Name is "OnEnter" or "OnDestroy") return false;
        var il=body.GetILAsByteArray()!;
        if(il.Length==0 || il.Length>32 || il[il.Length-1]!=0x2a) return false;
        // Accept only straight-line loads and arithmetic, plus a setter that stores directly to
        // this. An unknown opcode, a prefix, or an indirect read/write keeps the patch.
        int end=il.Length-1;
        for(int index=0;index<end;)
        {
            int opcode=il[index++];
            switch(opcode)
            {
                case >=0x02 and <=0x05: // ldarg.0 through ldarg.3
                case >=0x14 and <=0x1e: // ldnull, ldc.i4.m1 through ldc.i4.8
                case >=0x58 and <=0x5a: // add, sub, mul (unchecked)
                case >=0x5f and <=0x66: // bitwise operations, shifts, neg, not
                    break;
                case 0x0e: // ldarg.s
                case 0x1f: // ldc.i4.s
                    index++;break;
                case 0x20: // ldc.i4
                case 0x22: // ldc.r4
                    index+=4;break;
                case 0x21: // ldc.i8
                case 0x23: // ldc.r8
                    index+=8;break;
                case 0x7b: // ldfld: the immediately preceding instruction must be ldarg.0
                    if(index!=2 || il[0]!=0x02) return false;
                    goto case 0x7d;
                case 0x7d: // stfld: only ldarg.0, ldarg.1, stfld, ret
                    if(opcode==0x7d && !(method.IsSpecialName && method.Name.StartsWith("set_",StringComparison.Ordinal) &&
                        il.Length==8 && index==3 && il[0]==0x02 && il[1]==0x03)) return false;
                    var field=method.Module.ResolveField(BitConverter.ToInt32(il,index));
                    if(field.IsStatic || field.FieldType.IsGenericType || field.DeclaringType!.IsGenericType) return false;
                    index+=4;break;
                default:
                    return false;
            }
        }
        return !method.GetParameters().Any(parameter=>parameter.ParameterType.IsGenericType);
    }
    private static IEnumerable<Type> NestedTypes(Type type)
    {
        foreach (var child in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            yield return child;
            foreach (var nested in NestedTypes(child)) yield return nested;
        }
    }
    private static bool IsPlayerClosure(Type type)
    {
        if (!type.Name.StartsWith("<", StringComparison.Ordinal)) return false;
        for (var parent = type.DeclaringType; parent != null; parent = parent.DeclaringType)
            if (parent == typeof(PlayerSpine) || typeof(PlayerStateBase).IsAssignableFrom(parent) ||
                (parent.Name.StartsWith("Player", StringComparison.Ordinal) &&
                 typeof(Component).IsAssignableFrom(parent) && !typeof(Emitter).IsAssignableFrom(parent))) return true;
        return false;
    }

    private static bool GuestShotClosure(object closure, CoopActor guest)
    {
        var type = closure.GetType();
        if (type.DeclaringType != typeof(BulletEmitter) && type.DeclaringType != typeof(PlayerEmitter)) return false;
        // CreateBullet's callback captures ac (SpawnBullet.Finish), not the emitter.
        // The asset can arrive asynchronously, so require the actual shooter even inside a P2 scope.
        if (AccessTools.Field(type, "ac")?.GetValue(closure) is not Action<Bullet> { Target: { } target }) return false;
        var emitter = target as BulletEmitter ??
            AccessTools.Field(target.GetType(), "<>4__this")?.GetValue(target) as BulletEmitter;
        return emitter != null && emitter._userType == EmitterUserType.Player &&
            emitter.GetComponentInParent<Boss>(true) == null && emitter.GetComponentInParent<Patrol>(true) == null &&
            ActorContexts.Resolve(emitter) == guest;
    }
    internal static bool Prefix(object __instance, MethodBase __originalMethod, out ActorScope __state)
    {
        __state = default;
        if (!CoopSession.Active) return true;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {} pilot)
            return pilot.AllowLocalMethod(__instance,__originalMethod.Name);
#endif
        CoopActor? actor;
        if (!CoopSession.Host)
        {
            var local = ActorContexts.Primary;
            actor = local is {Id: 2} ? ActorContexts.Resolve(__instance) : null;
            // Player stores its new container before Attach sets the owner.
            // Without this first call, all later buff methods appear unowned.
            if (actor == null && __instance is BuffContainer container &&
                __originalMethod.Name == nameof(BuffContainer.Attach) && local is { Id: 2 } &&
                local.Player && ReferenceEquals(playerBuffs(local.Player), container))
                actor = local;
            bool owned = actor != null && actor == local;
            // These ForEach callbacks do not capture their owner. The enclosing
            // buff operation or the bound timer already entered this exact P2.
            if (actor == null && local is {Id:2} && ActorContexts.Current == local)
            {
                var enclosing = __instance.GetType().DeclaringType;
                if (enclosing == typeof(BuffContainer) || enclosing == typeof(BuffEffectPropertyBuff) ||
                    enclosing == typeof(BEIceLase) && __originalMethod.Name.StartsWith("<OnRemove>", StringComparison.Ordinal) ||
                    enclosing == typeof(PlayerXuLiEmitter1) && __originalMethod.Name.StartsWith("<Update>", StringComparison.Ordinal) ||
                    enclosing == typeof(Emitter) && __originalMethod.Name.StartsWith("<StopShoot>", StringComparison.Ordinal))
                    return true;
            }
            if (HeroDualLifeState.AllowGuestCleanup(owned, __originalMethod.Name))
            {
                if (__instance is Player player && __originalMethod.Name == "OnDestroy")
                {
                    local!.Destroying = true;
                    // DoScaleAnim can target the P2 transform outside the
                    // actor scope. Player.OnDestroy only kills Tween1.
                    if ((HeroDualCombatBridge.GuestBattle || local == HeroDualCamp.Guest) && player == local.Player)
                        DG.Tweening.DOTween.Kill(player.transform, complete: false);
                }
                __state = local!.Enter();
                return true;
            }
            // Player.OnDestroy calls UnRegisterEvent and buff removal synchronously.
            if (owned && local!.Destroying && ActorContexts.Current == local) return true;
            if (!owned && __instance is Emitter emitterInstance && ClientSceneLogic.NativeEnemy(emitterInstance))
            {
                if (__originalMethod.Name is "OnDisable" or "OnDestroy" or "StopShoot") return true;
                // EquipmentVisuals.Track binds a detached clone after OnEnable but before Start.
                if (__originalMethod.Name == "Start")
                {
                    emitterInstance.enabled = false;
                    UnityEngine.Object.Destroy(emitterInstance.gameObject);
                }
                return false;
            }
            // Native HUD and scene scripts still query the old P2 until OnDestroy.
            // These getters only call GetComponent. BuffContainer can attach a
            // new owner, so leave it and all simulation methods behind the gate.
            if (owned && local == HeroDualCamp.Guest && __instance is Player &&
                __originalMethod.Name is "OpenBag" or "Skip" or "TestFun") return false;
            if (!ActorContexts.LocalGuestActive)
                return owned && __instance is Player && (HeroDualCombatBridge.GuestBattle || local == HeroDualCamp.Guest) &&
                    __originalMethod.Name is "get_PlayerShoot" or "get_PlayerNormal" or "get_PlayerJump" or "get_PlayerMove";
        }
        else actor = ActorContexts.Resolve(__instance);
        if (!CoopSession.Host && actor?.Id != 2)
        {
            // Native FSM states and noncapturing callbacks have no component hierarchy.
            if (actor == null && ActorContexts.Primary is { Id: 2 } guest &&
                (__instance is PlayerStateBase && guest != HeroDualCamp.Guest || GuestShotClosure(__instance, guest) ||
                 (IsPlayerClosure(__instance.GetType()) &&
                    (ActorContexts.Current == guest || HeroDualCombatBridge.PreparingGuest ||
                     guest.Player != null || guest.Destroying))))
            {
                if ((guest.Dead || (guest.Player == null && !guest.Destroying)) &&
                    __originalMethod.Name != "OnExit" &&
                    !HeroDualLifeState.AllowGuestCleanup(true, __originalMethod.Name)) return false;
                __state = guest.Enter();
                return true;
            }
            // Unity runs these before Player.Start registers the native P2 hierarchy.
            return HeroDualCombatBridge.PreparingGuest && ActorContexts.Primary == null &&
                __originalMethod.Name is "Awake" or "OnEnable" &&
                __instance is Component component && component.GetComponentInParent<Player>() != null;
        }
        if (actor == null) return true;
        if (CoopSession.CampOverlay && CoopSession.Hero is {RestoringCamp:false} &&
            __originalMethod.Name is "Update" or "FixedUpdate" or "LateUpdate") return false;
        if(__instance is Player && __originalMethod.Name=="OnDestroy") actor.Destroying=true;
        if (actor.Dead && !actor.Destroying && !(__instance is CanHitItem) && __originalMethod.Name!="OnDestroy" && !__originalMethod.IsSpecialName && __originalMethod.Name!="OnDisable" && __originalMethod.Name!="OnRemove" && __originalMethod.Name!="StopShoot" && __originalMethod.Name!="OnRecycle") return false;
        // The base update only decrements two instance timers when it neither
        // destroys the emitter, starts an automatic shot nor tracks a target.
        if(__originalMethod==emitterUpdate && __instance is Emitter emitter &&
            !emitter.Die && !emitter.朝向目标方向 && !(autoShot(emitter) && autoArmed(emitter))) return true;
#if THOIFNET_TEST
        if(profile && actor!=ActorContexts.Current && CoopSession.HeroInFlow is {Level:-1,Camp.Phase:CampPhase.Free} && actor.Ready)
        {
            switches.TryGetValue(__originalMethod,out var count);
            switches[__originalMethod]=count+1;
        }
#endif
        __state = actor.Enter();
        return true;
    }
    internal static Exception? Finalizer(Exception? __exception, ActorScope __state)
    {
        __state.Dispose();
        return __exception;
    }
}

// Only state entry publishes an action. Keep the postfix out of every other
// actor method while still capturing before ActorMethodPatch restores ambient state.
[HarmonyPatch]
internal static class ActorStateActionPatch
{
    private static IEnumerable<MethodBase> TargetMethods()=>ActorMethodPatch.TargetMethods().Where(method=>
        method.Name=="OnEnter" && typeof(PlayerStateBase).IsAssignableFrom(method.DeclaringType));

    private static void Postfix(PlayerStateBase __instance, bool __runOriginal)
    {
        // A skipped OnEnter leaves no action to publish. In particular the
        // native victory timers still fire after a lethal hit cleared the FSM.
        if(!__runOriginal || !CoopSession.Active || !CoopSession.Host || CoopSession.Movement) return;
        var actor=ActorContexts.Resolve(__instance);
        if(actor is { Dead:false, Destroying:false } && Player.CurrentState)
            NetworkSession.Instance?.Actions.Capture(actor);
    }
}

// Spine invokes native animation callbacks outside Player.Update as well.
[HarmonyPatch(typeof(Spine.Unity.SkeletonAnimation),nameof(Spine.Unity.SkeletonAnimation.Update),new[]{typeof(float)})]
internal static class ActorSkeletonUpdate
{
    private static void Prefix(Spine.Unity.SkeletonAnimation __instance,out ActorScope __state)
    {
        __state=default;
        if(!CoopSession.Active || (!CoopSession.Host && !HeroDualCamp.LocalActive) || CoopSession.Movement) return;
        var actor=ActorContexts.Resolve(__instance);if(actor!=null) __state=actor.Enter();
    }
    private static Exception? Finalizer(Exception? __exception,ActorScope __state) {__state.Dispose();return __exception;}
}
