using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// Boss rounds already have an ordered Begin, a warmed loadout and an epoch.
// They share Hero's player, damage and revival pipeline, but have no Hero
// attempt or payout. A suspended expedition stays bound to its camp copy.
internal static partial class HeroDualCombatBridge
{
    private static uint arenaEpoch;
    private static GuestCombatState arenaGuest;
    internal static bool ArenaActive => arenaEpoch != 0 && CoopSession.Mode == CoopMode.BossBattle;
    private static bool ArenaGuestActive => !CoopSession.Finished && NetworkSession.Instance?.InBattle == true &&
        arenaGuest is GuestCombatState.InitApplied or GuestCombatState.LocalP2Prepared or GuestCombatState.Fighting;
    internal static bool ArenaFighting => ArenaActive && !CoopSession.Starting && !CoopSession.Finished &&
        NetworkSession.Instance is { InBattle:true, Connected:true } room && room.Epoch == arenaEpoch &&
        RoundPresentation.Phase == RoundDisplay.Combat && (room.Host ? room.RemoteReady : arenaGuest == GuestCombatState.Fighting);

    internal static bool BeginArena(NetworkSession room, bool? selected = null)
    {
        bool allowed = !CoopSession.Movement && room.Pair is { LocalDualCombat:true, PeerDualCombat:true };
        if (selected == true && !allowed)
            throw new InvalidDataException("Dual Boss combat was not negotiated");
        Reset();
        if (!(selected ?? allowed)) return false;
        arenaEpoch = room.Epoch;
        HeroDualCombatSync.Begin(arenaEpoch, life);
        return true;
    }

    internal static void EndArena()
    {
        if (arenaEpoch != 0) Reset();
    }

    internal static void SpawnArenaGuest(NetworkSession room)
    {
        if (arenaGuest != GuestCombatState.None) return;
        arenaGuest = GuestCombatState.InitApplied;
        uint epoch = arenaEpoch;
        Plugin.Instance.StartCoroutine(TransitionCoroutine.Run(PrepareArenaGuest(room, epoch), error =>
        {
            if (epoch != arenaEpoch || NetworkSession.Instance != room || Plugin.Instance.LeavingRoom) return;
            Plugin.Log.LogError("Boss local P2 initialization failed: " + error);
            CoopSession.Starting = false;
            Plugin.Instance.LeaveRoom();
        }).GetEnumerator());
    }

    private static IEnumerator PrepareArenaGuest(NetworkSession room, uint epoch)
    {
        bool Current() => ArenaActive && arenaEpoch == epoch && NetworkSession.Instance == room &&
            room.Connected && room.InBattle && room.Epoch == epoch && !Plugin.Instance.LeavingRoom;
        // Leave the native scene callback before activating the preloaded prefab.
        yield return null;
        if (!Current()) yield break;
        if (ActorContexts.Primary != null) throw new InvalidOperationException("Stale actor before Boss P2 spawn");
        ClientSceneLogic.ClearGuestEnemies();
        var game = BaseMonoSingleTon<GameManager>.Instance;
        var battle = BaseSingleTon<BattleManager>.Instance;
        battle.IsIntermission = battle.BattleAfter = battle.BattleFinish = false;
        battle.BattleBefore = battle.GZZY = true;
        battle._currentLevelId = EncounterCatalog.Level.id;
        battle.BossName = EncounterCatalog.Level.bossId;
        battle.QTimes = battle.ETimes = 0;
        game.CanOparte = false;
        SpawnLocalPlayer(EquipmentVisuals.Prefab("player"), game.Cur.playerPos, null);
        var actor = ActorContexts.Primary!;
        // Non-Hero Player.Init defers HP, fragments and level to a PETimer.
        // Keep that timer running while movement and firing are still locked.
        float deadline = Time.realtimeSinceStartup + 10;
        while (Current())
        {
            if (!actor.Player || actor != ActorContexts.Primary)
                throw new InvalidOperationException("Lost local Boss P2 during initialization");
            if (actor.Initialized)
            {
                Player.CanShoot = Player.CanLevelShoot = Player.CanFukaShoot = false;
                Player.Rigidbody2D.simulated = false;
                if (actor.Player.CurHP > 0) break;
            }
            if (Time.realtimeSinceStartup >= deadline)
                throw new TimeoutException("Boss P2 Player.Start or HP initialization");
            yield return null;
        }
        if (!Current()) yield break;
        if (actor.Player != Player.Instance || Player.Data != actor.Data || !HeroDualCombatSync.Prepare(actor.Player))
            throw new InvalidOperationException("Invalid local Boss P2 bindings or PlayerCore");
        PlaceArenaPlayer(actor.Player, ToolFun.StringToV2(game.Cur.playerPos) + Vector2.left * 1.5f);
        UIMgr.Instance.SceneMask.gameObject.SetActive(false);
        UIMgr.Instance.PanelFadeMask.gameObject.SetActive(false);
        MainMenuPanel.Instance.gameObject.SetActive(false);
        arenaGuest = GuestCombatState.LocalP2Prepared;
        CoopSession.Starting = false;
        room.SceneReady();
    }

    // As in the movement pilot, invalidate support from the previous platform
    // when the host transports P1 into the arena or a stage changes position.
    private static class ArenaMovement
    {
        internal static readonly Action<Player,Vector3> SetPosition = AccessTools.MethodDelegate<Action<Player,Vector3>>(
            AccessTools.Method(typeof(Player), "SetDirectWorldPosition"));
        internal static readonly Action<Player,float> ClearGround = AccessTools.MethodDelegate<Action<Player,float>>(
            AccessTools.Method(typeof(Player), "ClearTraversalGround"));
    }

    internal static void PlaceArenaPlayer(Player player, Vector2 at)
    {
        ArenaMovement.SetPosition(player, new Vector3(at.x, at.y, player.transform.position.z));
        Player.Rigidbody2D.position = at;
        ArenaMovement.ClearGround(player, 0);
        player.PlayerMove.ForceResetSpeed();
        Player.Rigidbody2D.linearVelocity = Vector2.zero;
    }

    internal static void OpenArenaGuest(Vector2 hostPosition)
    {
        if (!ArenaActive || arenaGuest != GuestCombatState.LocalP2Prepared ||
            ActorContexts.Primary is not { Id:2, Initialized:true } actor || !actor.Player)
            throw new InvalidDataException("Boss start before P2 readiness");
        var player = actor.Player;
        var battle = BaseSingleTon<BattleManager>.Instance;
        battle.BattleBefore = false;
        battle.AlreadyReStart = true;
        using (actor.Enter())
        {
            PlaceArenaPlayer(player, hostPosition + Vector2.left * 1.5f);
            Player.Rigidbody2D.simulated = true;
            Player.PlayerCantOprate = player.CantOparate = player.StaticTime = 0;
            Player.CanShoot = Player.CanLevelShoot = Player.CanFukaShoot = true;
            player.CanFly = 1;
            actor.Ready = true;
            player.Free(true, false);
            BattlePanel.Instance.Show();
            player.PlayerNormal.CancelPendingResourceFeedback();
        }
        arenaGuest = GuestCombatState.Fighting;
    }
}
