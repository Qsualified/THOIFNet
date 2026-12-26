using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;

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
            if(Plugin.Instance.Paused) Plugin.Instance.StartCoroutine(ResumeAfterPause());
            else Resume();
        },null);

        bool Valid()=>!Plugin.Instance.LeavingRoom && (run == null
            ? HeroDualCombatBridge.ArenaFighting && NetworkSession.Instance?.Epoch == epoch
            : CoopSession.HeroInFlow==run && !run.Leaving &&
                run.Camp.Phase is not (CampPhase.Terminal or CampPhase.Retrying or CampPhase.Rewards)) &&
            (CoopSession.Host || HeroDualCombatBridge.GuestLocalCombatActive) &&
            owner.Player && !owner.Dead && ActorContexts.Actors.Contains(owner);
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
