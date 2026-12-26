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
    private readonly HeroRun run;
    private readonly SynchronizationContext unity;
    private HeroLifeline(CoopActor owner,HeroRun run,SynchronizationContext unity)
    {
        this.owner=owner; this.run=run; this.unity=unity;
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(string name in new[]{"ResolveHitAsync","ReviveAsync","能复活","消耗血量"}) yield return AccessTools.Method(typeof(Player),name);
    }

    private readonly struct Binding : IDisposable
    {
        private readonly HeroLifeline? context;
        private readonly SynchronizationContext previous;
        private readonly bool previousAvailable;
        internal Binding(HeroLifeline context)
        {
            this.context=context; previous=Current;
            var battle=BaseSingleTon<BattleManager>.Instance;
            previousAvailable=battle.GZZY;
            battle.GZZY=context.owner.LifelineAvailable;
            SetSynchronizationContext(context);
        }
        public void Dispose()
        {
            if(context==null) return;
            var battle=BaseSingleTon<BattleManager>.Instance;
            context.owner.LifelineAvailable=battle.GZZY;
            battle.GZZY=previousAvailable;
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

        bool Valid()=>CoopSession.HeroInFlow==run && !run.Leaving && run.Camp.Phase is not (CampPhase.Terminal or CampPhase.Retrying) &&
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
        if(CoopSession.HeroInFlow is not HeroRun run || !CoopSession.Host || ActorContexts.Resolve(__instance) is not CoopActor owner) return;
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
