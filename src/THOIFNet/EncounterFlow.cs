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

    // InitPlayerFsm rebuilds this dictionary for each player. A stale global
    // entry must not switch the other player's state during a retry.
    private static PlayerStateBase? BoundState(CoopActor actor, bool freezing)
    {
        var next = freezing ? global::State.Static : global::State.Normal;
        if (!Player.Rigidbody2D || Player.StateDic == null || !Player.StateDic.TryGetValue(next, out var target) ||
            !target || target.gameObject != actor.Player.gameObject) return null;
        return target;
    }

    internal static void State(PlayerStateBase state)
    {
        if(!CoopSession.Active || !CoopSession.Host || broadcasting || Depth==0 && (!Frozen || ActorContexts.Current!=null)) return;
        var freezing=state is PlayerStatic;
        if (HeroDualCombatSync.Fighting)
        {
            // Some performances repeat Static from a timer. Relay each edge
            // once so that it cannot overwrite the guest's original offset.
            if (Frozen == freezing || ActorContexts.Primary is not { CanSample:true } p1) return;
            Frozen = freezing;
            HeroDualCombatSync.SendArenaStage(freezing ? HeroCombatSyncKind.PeerStageLock :
                HeroCombatSyncKind.PeerStageRelease, p1.Player.transform.position);
            return;
        }
        if (!ActorContexts.HasPlayerPair) return;
        var owner=ActorContexts.Resolve(state);
        if (owner == null || !ActorContexts.Actors.Contains(owner)) return;
        var other = ActorContexts.Actors[0] == owner ? ActorContexts.Actors[1] : ActorContexts.Actors[0];
        if(freezing && !Frozen)
        {
            leader=owner;
            offsets[other.Id-1]=other.Player.transform.position-owner.Player.transform.position;
        }
        Frozen=freezing;
        if (other.Dead) return;
        broadcasting=true;
        try
        {
            using (other.Enter()) BoundState(other, freezing)?.OnEnter();
        }
        finally {broadcasting=false;}
    }
    internal static void ApplyGuestStage(CoopActor actor, bool freezing, Vector2 host)
    {
        if (Frozen == freezing) return;
        Frozen = freezing;
        if (actor.Dead || !actor.CanSample) return;
        using (actor.Enter())
        {
            var target = BoundState(actor, freezing);
            if (target == null) return;
            if (freezing)
            {
                offsets[1] = actor.Player.transform.position - (Vector3)host;
                target.OnEnter();
                Player.Rigidbody2D.simulated = false;
            }
            else
            {
                HeroDualCombatBridge.PlaceArenaPlayer(actor.Player, host + (Vector2)offsets[1]);
                Player.Rigidbody2D.simulated = true;
                actor.Player.StaticTime = 0;
                target.OnEnter();
                // Static hides the guest HUD because there is no local Boss.
                BattlePanel.Instance.Show();
            }
        }
    }
    internal static void Update()
    {
        if (!Frozen) return;
        if (!CoopSession.Host)
        {
            if (HeroDualCombatSync.Fighting && NetworkSession.Instance is { World.CampViewReady:true } room &&
                ActorContexts.Primary is { Id:2, Dead:false, CanSample:true } guest)
                guest.Player.transform.position = room.World.Reference(1, room.Timing.RenderTime) + offsets[1];
            return;
        }
        if (HeroDualCombatSync.Fighting)
        {
            // Some script continuations release the native player after the
            // scoped coroutine has ended. Do not leave P2 stuck in Static.
            if (ActorContexts.Primary is { Dead:false, CanSample:true } primary &&
                CoopSession.NativeBattleControlsOpen)
            {
                Frozen = false;
                HeroDualCombatSync.SendArenaStage(HeroCombatSyncKind.PeerStageRelease, primary.Player.transform.position);
            }
            return;
        }
        if (leader == null || leader.Dead || !leader.CanSample) return;
        foreach (var actor in ActorContexts.Actors)
            if (actor != leader && !actor.Dead && actor.CanSample)
                actor.Player.transform.position = leader.Player.transform.position + offsets[actor.Id-1];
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
            // Challenge Reimu also locks the player inside StageBetween_2 and
            // StageBetween_5. Its timed Static calls must share the same scope.
            if (!type.Name.StartsWith("<StageBefore_",StringComparison.Ordinal) &&
                !type.Name.StartsWith("<StageAfter_",StringComparison.Ordinal) &&
                !type.Name.StartsWith("<StageBetween_",StringComparison.Ordinal) &&
                !type.Name.StartsWith("<BattleBefore>",StringComparison.Ordinal)) continue;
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
    private static bool Prefix(PlayerStateBase __instance)
    {
        if (!CoopSession.Active || CoopSession.Movement) return true;
        if (!__instance) return false;
        // A same-scene retry can leave an old FSM alive until frame end.
        // Reject it before it can broadcast a lock to the new P2.
        var actor = ActorContexts.Primary;
        bool single = HeroDualCombatBridge.HostSingleP1Active;
        if (single && actor is { Initialized:true } &&
            (actor.Destroying || !actor.Player || __instance.gameObject != actor.Player.gameObject)) return false;
        EncounterFlow.State(__instance);
        // BattleAfter queues ten calls to Static even if the only native
        // player fell just before P2 won. Keep the phase signal above, but
        // never re-enter a downed or retired P1 through the global StateDic.
        if (__instance is not PlayerStatic || !single) return true;
        if (actor == null || !actor.Initialized) return true; // Player.InitPlayerFsm
        if (actor.Dead) return false;
        if (!Boss.Instance || !Boss.Instance.Die) return true;
        return actor.Player.CurHP > 0;
    }
}
[HarmonyPatch(typeof(BossStageBase),nameof(BossStageBase.Enter))]
internal static class ArenaStageEntry
{
    private static void Postfix() => HeroDualCombatSync.SendArenaStage(HeroCombatSyncKind.PeerStageEntry);
}
[HarmonyPatch(typeof(DialogueMgr),nameof(DialogueMgr.InitDialogue))]
internal static class EncounterStoryDialogue
{
    private static bool Prefix()=>!CoopSession.Active || !CoopSession.InBossFlow;
}
