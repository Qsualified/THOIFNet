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
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var type in GameTypes.AsyncStateMachines(typeof(Player).Assembly))
        {
            var owner=type.GetField("<>4__this",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            var builder=type.GetField("<>t__builder",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            if(owner==null || builder?.FieldType!=typeof(AsyncVoidMethodBuilder)) continue;
            if(!typeof(PlayerStateBase).IsAssignableFrom(owner.FieldType) && owner.FieldType!=typeof(Player) && owner.FieldType!=typeof(PlayerSpine) && !typeof(BaseBuffEffect).IsAssignableFrom(owner.FieldType) && !typeof(Emitter).IsAssignableFrom(owner.FieldType) && owner.FieldType!=typeof(RewardTool) && owner.FieldType!=typeof(TestRocket)) continue;
            var move=AccessTools.Method(type,"MoveNext");
            if(move!=null) yield return move;
        }
    }
    private static bool Enter(object owner,out ActorScope scope)
    {
        scope=default;
        if(owner is Component expired && expired==null) return false;
        if(owner is TestRocket rocket && !rocket.gameObject.activeInHierarchy) return false;
        if(owner is BaseBuffEffect effect && effect.BaseBuff.Owner.Mono==null) return false;
        if(!CoopSession.Active) return true;
        if(!CoopSession.Host) return false;
        var actor=ActorContexts.Resolve(owner);
        if(actor==null) return true;
        if(actor.Dead || actor.Player==null) return false;
        scope=actor.Enter();
        return true;
    }
    private static void Exit(ActorScope scope)=>scope.Dispose();

    // Player.Hit locks the whole game just before DieFun in single-player. Co-op
    // applies the death gate in the victim's actor scope and keeps the partner live.
    private static void SetHitOperation(GameManager manager,bool allowed)
    {
        if(!CoopSession.Active || !CoopSession.Host) manager.CanOparte=allowed;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase original)
    {
        var code=instructions.ToList();
        var scope=generator.DeclareLocal(typeof(ActorScope));
        var edge=generator.DeclareLocal(typeof(uint));
        var run=generator.DefineLabel();
        var labelField=AccessTools.Field(typeof(CodeInstruction),"labels");
        ((IList)labelField.GetValue(code[0])).Add(run);
        var type=original.DeclaringType!;
        if(type.Name.StartsWith("<Hit>",StringComparison.Ordinal) && type.DeclaringType==typeof(Player))
        {
            var setter=AccessTools.PropertySetter(typeof(GameManager),nameof(GameManager.CanOparte));
            var write=code.Single(i=>i.Calls(setter));
            write.opcode=OpCodes.Call;
            write.operand=AccessTools.Method(typeof(AsyncActorContexts),nameof(SetHitOperation));
        }
        yield return new CodeInstruction(OpCodes.Ldsfld,AccessTools.Field(typeof(InputIntent),nameof(InputIntent.Edge)));
        yield return new CodeInstruction(OpCodes.Callvirt,AccessTools.PropertyGetter(typeof(System.Threading.AsyncLocal<uint>),"Value"));
        yield return new CodeInstruction(OpCodes.Stloc,edge);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(type,"<>4__this"));
        yield return new CodeInstruction(OpCodes.Ldloca,scope);
        yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(AsyncActorContexts),nameof(Enter)));
        yield return new CodeInstruction(OpCodes.Brtrue,run);
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldc_I4,-2);
        yield return new CodeInstruction(OpCodes.Stfld,AccessTools.Field(type,"<>1__state"));
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Ldflda,AccessTools.Field(type,"<>t__builder"));
        yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(AsyncVoidMethodBuilder),nameof(AsyncVoidMethodBuilder.SetResult)));
        if(type.Name.StartsWith("<Sprint>",StringComparison.Ordinal))
        {
            yield return new CodeInstruction(OpCodes.Ldc_I4_1);
            yield return new CodeInstruction(OpCodes.Ldloc,edge);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(type,"<>4__this"));
            yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(InputIntent),nameof(InputIntent.Completed)));
        }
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
                if(type.Name.StartsWith("<Sprint>",StringComparison.Ordinal))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(type,"<>1__state"));
                    yield return new CodeInstruction(OpCodes.Ldc_I4,-2);
                    yield return new CodeInstruction(OpCodes.Ceq);
                    yield return new CodeInstruction(OpCodes.Ldloc,edge);
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(type,"<>4__this"));
            yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(InputIntent),nameof(InputIntent.Completed)));
                }
            }
            yield return instruction;
        }
    }
}
