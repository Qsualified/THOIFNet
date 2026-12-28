using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// Both ResolveHitAsync and the native lifeline await Task.Delay before they next read
// Player statics. Resume on Unity's own context with the original owner bound.
[HarmonyPatch]
internal sealed class HeroLifeline : SynchronizationContext
{
    private readonly CoopActor owner;
    private readonly HeroRun? run;
    private readonly uint epoch;
    private readonly SynchronizationContext unity;
    private HeroLifeline(CoopActor owner,HeroRun? run,SynchronizationContext unity)
    {
        this.owner=owner; this.run=run; this.unity=unity;
        epoch=NetworkSession.Instance?.Epoch ?? 0;
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(string name in new[]{"ResolveHitAsync","ReviveAsync","能复活","消耗血量"}) yield return AccessTools.Method(typeof(Player),name);
    }

    private readonly struct Binding : IDisposable
    {
        private readonly HeroLifeline? context;
        private readonly SynchronizationContext previous;
        private readonly bool? previousAvailable;
        internal Binding(HeroLifeline context)
        {
            this.context=context; previous=Current;
            // A local guest has its own native GZZY flag. It only needs the
            // pause and lifetime checks, never a swap with the host's actors.
            previousAvailable=null;
            if (CoopSession.Host && context.run != null)
            {
                var battle=BaseSingleTon<BattleManager>.Instance;
                previousAvailable=battle.GZZY;
                battle.GZZY=context.owner.LifelineAvailable;
            }
            SetSynchronizationContext(context);
        }
        public void Dispose()
        {
            if(context==null) return;
            if (previousAvailable is bool previousFlag)
            {
                var battle=BaseSingleTon<BattleManager>.Instance;
                context.owner.LifelineAvailable=battle.GZZY;
                battle.GZZY=previousFlag;
            }
            SetSynchronizationContext(previous);
        }
    }

    public override void Post(SendOrPostCallback callback,object state)
    {
        unity.Post(_=>
        {
            if(!Valid()) return;
            if(Plugin.Instance.Paused) Plugin.Instance.StartCoroutine(ResumeAfterPause());
            else Resume();
        },null);

        // A Hero run survives scene changes. Its old actor can still be
        // registered until Unity finishes OnDestroy at the end of the frame.
        bool Valid()=>Plugin.Instance && !Plugin.Instance.LeavingRoom &&
            NetworkSession.Instance is { Connected:true } room && room.Epoch == epoch && (run == null
            ? HeroDualCombatBridge.ArenaFighting
            : CoopSession.HeroInFlow==run && !run.Leaving &&
                run.Camp.Phase is not (CampPhase.Terminal or CampPhase.Retrying or CampPhase.Rewards)) &&
            (CoopSession.Host || HeroDualCombatBridge.GuestLocalCombatActive) &&
            owner.CanSample && !owner.Dead && ActorContexts.Actors.Contains(owner);
        void Resume()
        {
            if(!Valid()) return;
            using(owner.Enter())
            using(new Binding(this)) callback(state);
        }
        IEnumerator ResumeAfterPause()
        {
            while(Valid() && Plugin.Instance.Paused) yield return null;
            Resume();
        }
    }

    [HarmonyPriority(Priority.Last)]
    private static void Prefix(Player __instance,out Binding __state)
    {
        __state=default;
        var run=CoopSession.HeroInFlow;
        if(run == null && !HeroDualCombatBridge.ArenaFighting ||
            (!CoopSession.Host && !HeroDualCombatBridge.GuestLocalCombatActive) ||
            ActorContexts.Resolve(__instance) is not CoopActor owner) return;
        var current=Current as HeroLifeline;
        if(current?.owner==owner) return;
        __state=new Binding(new HeroLifeline(owner,run,current?.unity ?? Current));
    }

    private static Exception? Finalizer(Exception? __exception,Binding __state)
    {
        __state.Dispose();
        return __exception;
    }
}

// Both hit branches flash the first camera child after an await. During a
// scene change the player may still be live while that child is already gone.
[HarmonyPatch]
internal static class HeroHitFlash
{
    private static MethodBase TargetMethod()
    {
        var hit=AccessTools.Method(typeof(Player),"ResolveHitAsync");
        return AccessTools.Method(hit.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType,"MoveNext");
    }

    private static void Show(Camera camera)
    {
        if (CoopSession.Active && (!camera || camera.transform.childCount==0)) return;
        var flash=camera.transform.GetChild(0);
        if (!CoopSession.Active || flash) flash.gameObject.SetActive(true);
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code=new List<CodeInstruction>(instructions);
        var main=AccessTools.PropertyGetter(typeof(Camera),nameof(Camera.main));
        var transform=AccessTools.PropertyGetter(typeof(Component),nameof(Component.transform));
        var child=AccessTools.Method(typeof(Transform),nameof(Transform.GetChild));
        var gameObject=AccessTools.PropertyGetter(typeof(Component),nameof(Component.gameObject));
        var activate=AccessTools.Method(typeof(GameObject),nameof(GameObject.SetActive));
        for (int i=0;i<code.Count;i++)
        {
            yield return code[i];
            if (!code[i].Calls(main) || i+6>=code.Count || !code[i+1].Calls(transform) ||
                code[i+2].opcode!=OpCodes.Ldc_I4_0 || !code[i+3].Calls(child) || !code[i+4].Calls(gameObject) ||
                code[i+5].opcode!=OpCodes.Ldc_I4_1 || !code[i+6].Calls(activate)) continue;
            yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroHitFlash),nameof(Show)));
            i+=6;
        }
    }
}
