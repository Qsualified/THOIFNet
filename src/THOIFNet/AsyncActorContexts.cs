using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// Async void continuations are value-type MoveNext methods. Read their owner
// directly in IL, avoiding Harmony's boxed __instance handling for structs.
[HarmonyPatch]
internal static class AsyncActorContexts
{
    private static readonly AccessTools.FieldRef<PlayerNormal,bool> skillActive =
        AccessTools.FieldRefAccess<PlayerNormal,bool>("m_SkillDuration");
    private static IEnumerable<MethodBase> TargetMethods()
    {
#if THOIFNET_TEST
        // The isolated pilot has a single native Player and no actor switch across awaits.
        bool nativeHit=Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
            Environment.GetEnvironmentVariable("THOIFNET_SUIKA_WAVE") is "output-race" or "output-life" or "output-terminal" or "output-deadline" or "output-items" or "output-repeat" or "output-free" or "output-trace" or "output-play" or "output-move" or "hit-one" or "hit-stage" or "hit-revive" or "hit-wipe" or "hit-timing" or "hit-repeat" or "hit-host" or "hit-menu" or "hit-race" or "hit-fault" or "hit-recover" or "hit-link" or "hit-silence" or "hit-crash";
#endif
        foreach(var type in GameTypes.AsyncStateMachines(typeof(Player).Assembly))
        {
            var owner=type.GetField("<>4__this",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            var builder=type.GetField("<>t__builder",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            // 1.0.96 moved hit resolution (including the delayed HP check) into Task methods.
            if(owner==null || builder==null) continue;
            if(builder.FieldType!=typeof(AsyncVoidMethodBuilder) &&
                !(builder.FieldType==typeof(AsyncTaskMethodBuilder) && owner.FieldType==typeof(Player) &&
                  (type.Name.StartsWith("<ResolveHitAsync>",StringComparison.Ordinal) ||
                   type.Name.StartsWith("<ReviveAsync>",StringComparison.Ordinal) ||
                   type.Name.StartsWith("<HitAsync>",StringComparison.Ordinal) ||
                   type.Name.StartsWith("<NewHitAsync>",StringComparison.Ordinal) ||
                   type.Name.StartsWith("<HitRespawnHazardAsync>",StringComparison.Ordinal)))) continue;
            if(!typeof(PlayerStateBase).IsAssignableFrom(owner.FieldType) && owner.FieldType!=typeof(Player) && owner.FieldType!=typeof(PlayerSpine) && !typeof(BaseBuffEffect).IsAssignableFrom(owner.FieldType) && !typeof(Emitter).IsAssignableFrom(owner.FieldType) && owner.FieldType!=typeof(RewardTool) && owner.FieldType!=typeof(TestRocket)) continue;
#if THOIFNET_TEST
            if(nativeHit && owner.FieldType==typeof(Player) &&
                (type.Name.StartsWith("<Hit>",StringComparison.Ordinal) ||
                 type.Name.StartsWith("<HitAsync>",StringComparison.Ordinal) ||
                 type.Name.StartsWith("<ResolveHitAsync>",StringComparison.Ordinal))) continue;
#endif
            var move=AccessTools.Method(type,"MoveNext");
            if(move!=null) yield return move;
        }
    }
    private static bool Enter(object owner, string method, out ActorScope scope)
    {
        scope=default;
        if(owner is Component expired && expired==null) return false;
        if(owner is TestRocket rocket && !rocket.gameObject.activeInHierarchy) return false;
        if(owner is BaseBuffEffect effect && effect.BaseBuff.Owner.Mono==null) return false;
        if(!CoopSession.Active || CoopSession.Movement) return true;
        var actor = CoopSession.Host || ActorContexts.Primary is { Id:2 } ? ActorContexts.Resolve(owner) : null;
        // ReleaseSkill can await a flash asset before registering its cooldown.
        // Both roles discard the continuation on death. Unlock the next life.
        if (actor is { Dead:true } && method == "ReleaseSkill" && owner is PlayerNormal normal)
            skillActive(normal) = false;
        if (!CoopSession.Host)
        {
            var local = ActorContexts.Primary;
            if (HeroDualLifeState.AllowGuestCleanup(local is {Id: 2} && actor == local, method))
            {
                scope = local!.Enter();
                return true;
            }
            if (!ActorContexts.LocalGuestActive) return false;
            if (owner is PlayerStateBase && local is { Id: 2 })
            {
                if (local == HeroDualCamp.Guest && actor != local) return false;
                if (local.Dead || local.Player == null) return false;
                scope = local.Enter();
                return true;
            }
        }
        if (!CoopSession.Host && actor?.Id != 2) return false;
        if(actor==null) return true;
        if(actor.Dead || actor.Player==null) return false;
        scope=actor.Enter();
        return true;
    }
    private static void Exit(ActorScope scope)=>scope.Dispose();

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase original)
    {
        var code=instructions.ToList();
        var scope=generator.DeclareLocal(typeof(ActorScope));
        var run=generator.DefineLabel();
        var labelField=AccessTools.Field(typeof(CodeInstruction),"labels");
        ((IList)labelField.GetValue(code[0])).Add(run);
        var type=original.DeclaringType!;
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(type,"<>4__this"));
        // Capture the source method name once at patch time, not on every continuation.
        int end = type.Name.IndexOf('>');
        yield return new CodeInstruction(OpCodes.Ldstr, end > 1 ? type.Name.Substring(1, end - 1) : "");
        yield return new CodeInstruction(OpCodes.Ldloca,scope);
        yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(AsyncActorContexts),nameof(Enter)));
        yield return new CodeInstruction(OpCodes.Brtrue,run);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldc_I4,-2);
        yield return new CodeInstruction(OpCodes.Stfld,AccessTools.Field(type,"<>1__state"));
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        var builder=AccessTools.Field(type,"<>t__builder");
        yield return new CodeInstruction(OpCodes.Ldflda,builder);
        yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(builder.FieldType,nameof(AsyncVoidMethodBuilder.SetResult)));
        yield return new CodeInstruction(OpCodes.Ret);
        foreach(var instruction in code)
        {
            if(instruction.opcode==OpCodes.Ret)
            {
                var load=new CodeInstruction(OpCodes.Ldloc,scope);
                var labels=(IList)labelField.GetValue(instruction);
                var destination=(IList)labelField.GetValue(load);
                foreach(var label in labels) destination.Add(label);
                labels.Clear();
                yield return load;
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(AsyncActorContexts),nameof(Exit)));
            }
            yield return instruction;
        }
    }
}
