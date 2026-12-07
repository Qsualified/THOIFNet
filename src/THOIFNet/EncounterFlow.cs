using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// Native phase cinematics address Player.Instance. Keep both living actors in that flow,
// while ordinary actor-owned skills and targeted attacks retain their own context.
internal static class EncounterFlow
{
    internal static int Depth;
    internal static bool Frozen;
    private static CoopActor? leader;
    private static bool broadcasting;
    private static readonly Vector3[] offsets=new Vector3[2];
    internal static void State(PlayerStateBase state)
    {
        if(!CoopSession.Active || !CoopSession.Host || broadcasting || ActorContexts.Actors.Count!=2 || Depth==0 && (!Frozen || ActorContexts.Current!=null)) return;
        var owner=ActorContexts.Resolve(state)!;
        var freezing=state is PlayerStatic;
        if(freezing && !Frozen)
        {
            leader=owner;
            foreach(var actor in ActorContexts.Actors) offsets[actor.Id-1]=actor.Player.transform.position-owner.Player.transform.position;
        }
        Frozen=freezing;
        broadcasting=true;
        try {foreach(var actor in ActorContexts.Actors) if(actor!=owner && !actor.Dead) using(actor.Enter()) Player.StateDic[freezing?global::State.Static:global::State.Normal].OnEnter();}
        finally {broadcasting=false;}
    }
    internal static void Update()
    {
        if(!Frozen || leader==null || leader.Dead) return;
        foreach(var actor in ActorContexts.Actors) if(actor!=leader && !actor.Dead) actor.Player.transform.position=leader.Player.transform.position+offsets[actor.Id-1];
    }
    internal static void Clear() {Frozen=false;leader=null;}
}
[HarmonyPatch]
internal static class EncounterFlowScope
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var type in GameTypes.All(typeof(BossPerformanceBase).Assembly))
        {
            if(type.DeclaringType==null || !typeof(BossPerformanceBase).IsAssignableFrom(type.DeclaringType)) continue;
            if(!type.Name.StartsWith("<StageBefore_",StringComparison.Ordinal) && !type.Name.StartsWith("<StageAfter_",StringComparison.Ordinal) && !type.Name.StartsWith("<BattleBefore>",StringComparison.Ordinal)) continue;
            yield return AccessTools.Method(type,"MoveNext");
        }
    }
    private static void Prefix(out bool __state) {__state=CoopSession.Active && CoopSession.Host;if(__state) EncounterFlow.Depth++;}
    private static Exception? Finalizer(Exception? __exception,bool __state) {if(__state) EncounterFlow.Depth--;return __exception;}
}
[HarmonyPatch]
internal static class EncounterFlowState
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(PlayerStatic),nameof(PlayerStatic.OnEnter));
        yield return AccessTools.Method(typeof(PlayerNormal),nameof(PlayerNormal.OnEnter));
    }
    [HarmonyPriority(Priority.First)]
    private static void Prefix(PlayerStateBase __instance)=>EncounterFlow.State(__instance);
}
[HarmonyPatch(typeof(DialogueMgr),nameof(DialogueMgr.InitDialogue))]
internal static class EncounterStoryDialogue
{
    private static bool Prefix()=>!CoopSession.Active || CoopSession.Hero != null;
}
