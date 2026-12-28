using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// CreateTip schedules a callback and instantiates the warning and encounter there.
// The warning uses the two-argument overload. Only the host starts event logic.
[HarmonyPatch]
internal static class HeroEncounter
{
    private static MethodBase TargetMethod()=>typeof(HoreModeSettings).GetNestedTypes(BindingFlags.NonPublic)
        .SelectMany(t=>AccessTools.GetDeclaredMethods(t)).Single(m=>m.Name.StartsWith("<CreateTip>b__",System.StringComparison.Ordinal));
    private static bool Prefix() => !CoopSession.Active || CanSpawn();

    private static bool CanSpawn() =>
        CoopSession.HeroInFlow is { Leaving:false, Level:>=0 } run && !Plugin.Instance.LeavingRoom &&
        NetworkSession.Instance is { Host:true, Connected:true, InBattle:true } &&
        run.Camp.Phase is CampPhase.Loading or CampPhase.Retrying or CampPhase.Fighting;

    // Retry advances the epoch before Again deactivates the controller.
    // Old drone timers and event subscriptions can still fire in that gap.
    internal static bool Current(MonoBehaviour controller) =>
        CanSpawn() && controller && controller.isActiveAndEnabled &&
        CoopSession.HeroInFlow is { Encounter:GameObject root } run && root &&
        run.EncounterEpoch==NetworkSession.Instance!.Epoch &&
        controller.transform.IsChildOf(root.transform);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach(var i in code)
        {
            if(i.operand is MethodInfo m && m.DeclaringType==typeof(Object) && m.Name==nameof(Object.Instantiate) &&
                m.ReturnType==typeof(GameObject))
                i.operand=AccessTools.Method(typeof(HeroEncounter),m.GetParameters().Length==1?nameof(Spawn):nameof(Warning));
            yield return i;
        }
    }
    private static GameObject Warning(GameObject prefab,Transform parent)
    {
        var tip=Object.Instantiate(prefab,parent);
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run)
        {
            run.Camp.EncounterWarning=tip;
            var room=NetworkSession.Instance!;
            room.Send(Message.HeroEncounterTip,w=>{w.Put(room.Epoch);w.Put(run.Shared.CurData3);w.Put(false);});
        }
        return tip;
    }
    private static GameObject Spawn(GameObject prefab)
    {
        var go=Object.Instantiate(prefab);
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run)
        {
            run.Encounter=go;
            run.EncounterEpoch=NetworkSession.Instance!.Epoch;
        }
        return go;
    }
}

[HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.CreateTip))]
internal static class HostEncounterController
{
    private static bool Prefix()=>!CoopSession.HeroHooksActive || CoopSession.Host;
}

// Native controllers instantiate these outside their own transform hierarchy.
[HarmonyPatch]
internal static class HeroEncounterEffects
{
    private static bool Prefix(MonoBehaviour __instance)
    {
        if(!CoopSession.Active) return true;
        if(!HeroEncounter.Current(__instance)) return false;
        if(__instance is BattleEvent2 dark)
        {
            if(!dark.黑瞳) return false;
            HeroDarkCleanup.Owner=dark;
        }
        if(__instance is BattleEvent3 single) return single.Prefab;
        if(__instance is BattleEvent4 drones) return Camera.main && drones.PrefabL && drones.PrefabR;
        return true;
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(BattleEvent2),"Start");
        yield return AccessTools.Method(typeof(BattleEvent3),"AAA");
        yield return AccessTools.GetDeclaredMethods(typeof(BattleEvent4)).Single(m=>m.Name.StartsWith("<AAA>b__",System.StringComparison.Ordinal));
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach(var instruction in instructions)
        {
            if(instruction.operand is MethodInfo m && m.DeclaringType==typeof(Object) && m.Name==nameof(Object.Instantiate) &&
                m.ReturnType==typeof(GameObject) && m.GetParameters().Length==1)
                instruction.operand=AccessTools.Method(typeof(HeroEncounterEffects),nameof(Spawn));
            yield return instruction;
        }
    }
    private static GameObject Spawn(GameObject prefab)
    {
        var go=Object.Instantiate(prefab);
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run)
        {
            run.EncounterEffects.Add(go);
            NetworkSession.Instance!.World.SpawnEncounter(go,run.Shared.CurData3,prefab.name);
        }
        return go;
    }
    internal static GameObject Prefab(int row,string key)
    {
        var controller=HoreModeSettings.Instance.Data3s[row].EventPrefab;
        if(!controller) throw new System.IO.InvalidDataException("Missing encounter controller: "+row);
        if(controller.TryGetComponent<BattleEvent2>(out var dark) && dark.黑瞳 && dark.黑瞳.name==key) return dark.黑瞳;
        if(controller.TryGetComponent<BattleEvent3>(out var single) && single.Prefab && single.Prefab.name==key) return single.Prefab;
        if(controller.TryGetComponent<BattleEvent4>(out var drones))
        {
            if(drones.PrefabL && drones.PrefabL.name==key) return drones.PrefabL;
            if(drones.PrefabR && drones.PrefabR.name==key) return drones.PrefabR;
        }
        throw new System.IO.InvalidDataException("Unknown encounter effect: "+row+"/"+key);
    }
}

// A skipped Start still receives OnDestroy. The native cleanup touches a
// static effect and creates a new battle panel if the old UI has unloaded.
[HarmonyPatch(typeof(BattleEvent2),"OnDestroy")]
internal static class HeroDarkCleanup
{
    internal static BattleEvent2? Owner;

    private static bool Prefix(BattleEvent2 __instance)
    {
        if(!ReferenceEquals(Owner,__instance)) return !CoopSession.Active;
        Owner=null;
        if(BattlePanel.m_Instance) BattlePanel.m_Instance.ShowUI=true;
        if(BattleEvent2.m_Go) Object.Destroy(BattleEvent2.m_Go);
        BattleEvent2.m_Go=null;
        return false;
    }
}

[HarmonyPatch(typeof(BattleEvent1),"Start")]
internal static class HeroEncounterBuff
{
    private static bool Prefix(BattleEvent1 __instance) => !CoopSession.Active ||
        HeroEncounter.Current(__instance) && Player.Instance;

    private static void Postfix(BattleEvent1 __instance, bool __runOriginal)
    {
        if(!__runOriginal || !CoopSession.Host || !CoopSession.HeroHooksActive) return;
        if (HeroDualCombatBridge.HostSingleP1Active)
        {
            // CreateTip(false) re-creates the controller on retry without its
            // warning. Announce the actual native grant, not the warning.
            var room=NetworkSession.Instance!;
            var row=CoopSession.RequireHeroFlow().Shared.CurData3;
            room.Send(Message.HeroEncounterTip,w=>{w.Put(room.Epoch);w.Put(row);w.Put(true);});
        }
        else if (!ActorContexts.HasPlayerPair) return;
        if (!ActorContexts.Actors.Exists(actor=>actor.Player==Player.Instance)) return;

        // The native grant follows Player.Instance (possibly P2). The actor
        // gate skips TryAddBuff for downed players, including a lone host.
        foreach (var actor in ActorContexts.Actors)
        {
            if (actor.Dead)
            {
                actor.FinishEffectsOnRevive += () =>
                {
                    // Settlement also restores downed players. Only resume an
                    // encounter still running on the same controller.
                    if (actor.CanSample && HeroEncounter.Current(__instance) &&
                        CoopSession.RequireHeroFlow().Camp.Phase==CampPhase.Fighting && Boss.Instance && !Boss.Instance.Die)
                        Apply(__instance,actor);
                };
            }
            else if (actor.CanSample && actor.Player!=Player.Instance) Apply(__instance,actor);
        }
    }
    internal static void Apply(BattleEvent1 effect,CoopActor actor)
    {
        if (effect.BuffList==null) return;
        using(actor.Enter())
            foreach(var buff in effect.BuffList) actor.Player.BuffContainer.TryAddBuff(buff,actor.Player);
    }
}

// BuffTool1 broadcasts to every player container and stores one flat list
// of IDs. Keep the actual IDs returned by the player who touched this area.
// Its movement speed is shared by players, bosses, devices and drops.
[HarmonyPatch]
internal static class AreaBuffContacts
{
    private sealed class Contact
    {
        internal readonly CoopActor Actor;
        internal readonly Collider2D Core;
        internal readonly List<int> Ids=new();
        internal Contact(CoopActor actor,Collider2D core) { Actor=actor;Core=core; }
        internal bool Current => CoopSession.Active && Actor.CanSample && ActorContexts.Actors.Contains(Actor);
        internal bool Inside => Current && !Actor.Dead && Core && Core.isActiveAndEnabled;

        internal void Remove()
        {
            if(!Current) return;
            using(Actor.Enter())
                TimedBuffExpiry.Dispatch(Actor.Player,() =>
                {
                    foreach(int id in Ids)
                        BaseSingleTon<EventManager>.Instance.ExecuteEvent(EventId.BuffRemove,id);
                });
        }
    }

    private static readonly ConditionalWeakTable<BuffTool1,List<Contact>> contacts=new();

    [HarmonyPrefix,HarmonyPatch(typeof(BuffTool1),"OnTriggerEnter2D")]
    private static bool Enter(BuffTool1 __instance,Collider2D __0,ref bool ___m_Enter)
    {
        if(!CoopSession.Active || CoopSession.Movement) return true;
        if(!__instance.isActiveAndEnabled || !__0 || !__0.CompareTag("PlayerCore") ||
            ActorContexts.Resolve(__0) is not { CanSample:true, Dead:false } actor) return false;
        var inside=contacts.GetOrCreateValue(__instance);
        if(inside.Any(c=>c.Core==__0)) return false;
        var contact=new Contact(actor,__0);
        using(actor.Enter())
            foreach(int id in __instance.BuffID)
                contact.Ids.Add(actor.Player.BuffContainer.TryAddBuff(id,actor.Player));
        if(!__instance || !__instance.isActiveAndEnabled || !contact.Inside ||
            !contacts.TryGetValue(__instance,out var live) || live!=inside) contact.Remove();
        else { inside.Add(contact);___m_Enter=true; }
        return false;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(BuffTool1),"OnTriggerExit2D")]
    private static bool Exit(BuffTool1 __instance,Collider2D __0,ref bool ___m_Enter)
    {
        if(!contacts.TryGetValue(__instance,out var inside)) return true;
        int index=inside.FindIndex(c=>ReferenceEquals(c.Core,__0));
        if(index>=0)
        {
            var contact=inside[index];
            inside.RemoveAt(index);
            ___m_Enter=inside.Count!=0;
            if(!___m_Enter) contacts.Remove(__instance);
            contact.Remove();
        }
        return false;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(BuffTool1),"OnDisable")]
    private static void Disable(BuffTool1 __instance,ref bool ___m_Enter)
    {
        if(!contacts.TryGetValue(__instance,out var inside)) return;
        contacts.Remove(__instance);
        ___m_Enter=false;
        foreach(var contact in inside) contact.Remove();
        // The native OnDisable still resets the shared movement speed.
    }

    [HarmonyPrefix,HarmonyPatch(typeof(BuffTool1),"Update")]
    private static void Update(BuffTool1 __instance,ref bool ___m_Enter,out ActorScope __state)
    {
        __state=default;
        if(!contacts.TryGetValue(__instance,out var inside)) return;
        // Disabling a collider on death does not guarantee an exit callback.
        for(int i=inside.Count-1;i>=0;i--)
        {
            var contact=inside[i];
            if(contact.Inside) continue;
            inside.RemoveAt(i);
            contact.Remove();
            if(!__instance || !__instance.isActiveAndEnabled) return;
        }
        ___m_Enter=inside.Count!=0;
        if(!___m_Enter) {contacts.Remove(__instance);return;}
        foreach(var contact in inside)
            if(contact.Actor.Player==Player.Instance) return;
        __state=inside[0].Actor.Enter();
    }

    [HarmonyFinalizer,HarmonyPatch(typeof(BuffTool1),"Update")]
    private static void Restore(ActorScope __state) => __state.Dispose();
}

[HarmonyPatch]
internal static class SceneConveyorSpeed
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(OtherMoveManager),nameof(OtherMoveManager.MoveDelta));
        yield return AccessTools.Method(typeof(OtherMoveManager),nameof(OtherMoveManager.MoveDeltaFixed));
    }

    private static float Speed(ConveyorManager belt) => CoopSession.Active && !belt ? 0 : belt.CurSpeed;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var speed=AccessTools.Field(typeof(ConveyorManager),nameof(ConveyorManager.CurSpeed));
        foreach(var op in code)
        {
            if(op.LoadsField(speed))
            {
                op.opcode=OpCodes.Call;
                op.operand=AccessTools.Method(typeof(SceneConveyorSpeed),nameof(Speed));
            }
            yield return op;
        }
    }
}

// GetTarget can pop the last dead transform before TargetBuffer.Update removes
// the key. Patrols and these four wave iterators check only for the key or a
// non-null stack before Peek. Keep their own no-target and fixed-angle paths.
[HarmonyPatch]
internal static class EncounterTrackingTargets
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(PatrolMoveAI),"FixedUpdate");
        foreach(var type in new[] {typeof(GraspEmitter),typeof(CommonRangeEmitter),typeof(LineEmitter),typeof(RandomRangeEmitter)})
            yield return AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(type,"WaveShootInteral"));
    }

    private static Stack<Transform>? LiveStack(Dictionary<EnumTargetId,Stack<Transform>> targets,EnumTargetId id)
    {
        targets.TryGetValue(id,out var stack);
        if (CoopSession.Active && (stack==null || stack.Count==0 || !stack.Peek())) return null;
        return stack;
    }

    internal static bool CanTrack(Dictionary<EnumTargetId,Stack<Transform>> targets,EnumTargetId id) =>
        CoopSession.Active ? LiveStack(targets,id)!=null : targets.ContainsKey(id);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var lookup=AccessTools.Method(typeof(DotNetExtensions),nameof(DotNetExtensions.TryGetValue))
            .MakeGenericMethod(typeof(EnumTargetId),typeof(Stack<Transform>));
        code=Transpilers.MethodReplacer(code,lookup,AccessTools.Method(typeof(EncounterTrackingTargets),nameof(LiveStack)));
        return Transpilers.MethodReplacer(code,
            AccessTools.Method(typeof(Dictionary<EnumTargetId,Stack<Transform>>),"ContainsKey"),
            AccessTools.Method(typeof(EncounterTrackingTargets),nameof(CanTrack)));
    }
}

// LineEmitter also re-aims after the warning or an asynchronous bullet
// load. If the target is gone, use the angle already chosen for this line.
[HarmonyPatch]
internal static class LineShotTarget
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(LineEmitter),"SpawnBullet");
        foreach(var type in typeof(LineEmitter).GetNestedTypes(BindingFlags.NonPublic))
            foreach(var method in AccessTools.GetDeclaredMethods(type))
                if(method.Name.StartsWith("<SpawnBullet>b__",System.StringComparison.Ordinal)) yield return method;
    }

    private static EnumTargetId Available(EnumTargetId id)
    {
        if(!CoopSession.Active || id is EnumTargetId.None or EnumTargetId.NoTarget) return id;
        return EncounterTrackingTargets.CanTrack(TargetBuffer.TargetTransStack,id) ? id : EnumTargetId.None;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var target=AccessTools.Field(typeof(LineEmitterData),nameof(LineEmitterData.Target));
        foreach(var op in code)
        {
            yield return op;
            // The first read tests Target != None before the dictionary access.
            if(target!=null && op.LoadsField(target))
            {
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(LineShotTarget),nameof(Available)));
                target=null;
            }
        }
    }
}

// A failed arena objective (e.g. the factory robots) can request ReStart(true)
// directly, without either Player.DieFun. Let the team own that failure too.
[HarmonyPatch(typeof(BattleManager),nameof(BattleManager.ReStart))]
internal static class HeroArenaFailure
{
    private static bool Prefix(bool playerIsDie,ref System.Collections.IEnumerator __result)
    {
        if (!playerIsDie) return true;
        // Robot4.Bomb calls ReStart directly. In a compass battle the expedition
        // is suspended, so HeroInFlow is null. A native retry here would replace
        // P1 without changing the room epoch or respawning the guest's replica.
        if (CoopSession.Active && CoopSession.Mode == CoopMode.BossBattle)
        {
            if (CoopSession.Host && !CoopSession.Starting && !CoopSession.Finished &&
                !Plugin.Instance.LeavingRoom && !RoundPresentation.Blocked &&
                NetworkSession.Instance is { Connected:true, InBattle:true })
            {
                var boss = CoopSession.MainBoss;
                CoopSession.Complete(boss && CoopCamera.FactoryTracks(boss!.CurrentStageIndex + 1)
                    ? BossOutcome.FactoryBomb : BossOutcome.ObjectiveFailed);
            }
            __result = System.Array.Empty<object>().GetEnumerator();
            return false;
        }
        if(CoopSession.HeroInFlow is not HeroRun run || run.Endgame.StartingNativeRetry) return true;
        if(CoopSession.Host && run.Camp.Phase==CampPhase.Fighting && !run.Endgame.TeamDown)
        {
            run.Endgame.TeamDown=true;
            run.Endgame.TeamDownFrame=Time.frameCount;
            Plugin.Log.LogInfo("HERO native arena defeat level="+run.Level);
        }
        __result=System.Array.Empty<object>().GetEnumerator();
        return false;
    }
}

// Cappa schedules the animation mix one second after entry, including on
// retry. A quick return to camp may destroy the owner during that delay.
[HarmonyPatch]
internal static class KappaAnimationLifetime
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(BossPerformance_Cappa),
        nameof(BossPerformance_Cappa.AnimMixSetting)).GetCustomAttribute<AsyncStateMachineAttribute>()
        .StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
        ILGenerator generator, MethodBase original)
    {
        var code = instructions.ToList();
        var owner = AccessTools.GetDeclaredFields(original.DeclaringType)
            .Single(field => field.FieldType == typeof(BossPerformance_Cappa));
        var resume = AccessTools.Method(typeof(TaskAwaiter), nameof(TaskAwaiter.GetResult));
        int afterDelay = code.FindIndex(op => op.Calls(resume)) + 1;
        int finish = code.FindIndex(afterDelay, op => op.opcode == OpCodes.Leave || op.opcode == OpCodes.Leave_S);
        if (afterDelay == 0 || finish < 0) throw new System.InvalidOperationException("Unexpected Cappa animation delay");

        // Follow the native success exit so the async builder still completes.
        var done = generator.DefineLabel();
        var labels = AccessTools.Field(typeof(CodeInstruction), "labels");
        ((System.Collections.IList)labels.GetValue(code[finish])).Add(done);
        code.InsertRange(afterDelay, new[] {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, owner),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Object), "op_Implicit")),
            new CodeInstruction(OpCodes.Brfalse, done)
        });
        return code;
    }
}

// Again clears summons and destroys their transforms in the same frame.
[HarmonyPatch(typeof(Patrol),nameof(Patrol.Die))]
internal static class HeroRetrySummonDeath
{
    private static void Prefix(Patrol __instance,bool killDie,out bool __state)
    {
        __state=__instance.DontScale;
        if(!killDie && CoopSession.Host && CoopSession.HeroInFlow?.Camp.Phase==CampPhase.Retrying)
            __instance.DontScale=true;
    }
    private static void Postfix(Patrol __instance,bool __state)=>__instance.DontScale=__state;
}

// Keep native groups, random draws, floor restrictions and history exclusions.
[HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
internal static class HeroBaseRoute
{
    internal static bool AllChallenge=>CoopSession.HeroHooksActive &&
        (NetworkSession.Instance!.Rules & HeroRules.Challenge)!=0;

    private static bool Challenge(List<bool> schedule,int index)=>AllChallenge || schedule[index];

    private static bool Available(bool installed,HeroDlc pack)
    {
        if(!installed || !CoopSession.HeroHooksActive) return installed;
        var room=NetworkSession.Instance!;
        return (room.Rules & HeroRules.Dlc)!=0 && (room.Pair!.SharedDlc & pack)!=0;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var gates=new Dictionary<MethodInfo,HeroDlc>
        {
            [AccessTools.PropertyGetter(typeof(GameManager),nameof(GameManager.恋恋DLC))]=HeroDlc.Koishi,
            [AccessTools.PropertyGetter(typeof(GameManager),nameof(GameManager.妹红辉夜DLC))]=HeroDlc.MokouKaguya,
            [AccessTools.PropertyGetter(typeof(GameManager),nameof(GameManager.未确定DLC))]=HeroDlc.Third
        };
        var scheduled=AccessTools.PropertyGetter(typeof(List<bool>),"Item");
        var challenge=AccessTools.Method(typeof(HeroBaseRoute),nameof(Challenge));
        var available=AccessTools.Method(typeof(HeroBaseRoute),nameof(Available));
        foreach(var instruction in Transpilers.MethodReplacer(code,scheduled,challenge))
        {
            yield return instruction;
            if(instruction.operand is MethodInfo call && gates.TryGetValue(call,out var pack))
            {
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldc_I4,(int)pack);
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,available);
            }
        }
    }
}
