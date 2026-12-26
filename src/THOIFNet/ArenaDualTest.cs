#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

// Run through the real compass, equipment, opening, native input, pause,
// guest restart and camp return. The test cues only synchronize assertions.
internal static class ArenaDualTest
{
    internal static readonly bool Enabled = Plugin.Isolated && Plugin.LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_ARENA_DUAL_CHECK") == "1";
    internal static bool Driving { get; private set; }
    private static readonly bool marisa = Enabled && Environment.GetEnvironmentVariable("THOIFNET_PARITY") == "marisa";
    private enum Cue : byte { Fire = 1, Credited, ClipFire, Clipped, Paused, Retried, Camp }
    private static Cue received;

    private static void Send(NetworkSession room, Cue cue) =>
        room.Send(Message.TestCue, w => { w.Put(room.Epoch); w.Put((byte)cue); });

    internal static void Read(NetworkSession room, NetDataReader reader)
    {
        Protocol.Require(reader, 5);
        uint epoch = reader.GetUInt();
        var cue = (Cue)reader.GetByte();
        if (epoch != room.Epoch || room.Host == (cue is Cue.Fire or Cue.ClipFire) || cue <= received || cue > Cue.Camp)
            throw new InvalidOperationException("Unexpected Boss test cue " + cue);
        received = cue;
    }

    internal static IEnumerator Run(NetworkSession room, object originalSave)
    {
        if (marisa) HeroLoadingObservationTest.Start();
        // Keep nested Wait failures from disappearing in Unity's coroutine dispatcher.
        var pending = new Stack<IEnumerator>();
        pending.Push(CheckRound(room, originalSave));
        float deadline = Time.realtimeSinceStartup + (marisa ? 260 : 175);
        while (pending.Count > 0)
        {
            object? current;
            try
            {
                if (Time.realtimeSinceStartup > deadline) throw new TimeoutException("Boss dual check time budget");
                var step = pending.Peek();
                if (!step.MoveNext()) { (pending.Pop() as IDisposable)?.Dispose(); continue; }
                current = step.Current;
                if (current is IEnumerator child && current is not CustomYieldInstruction)
                {
                    pending.Push(child);
                    continue;
                }
            }
            catch (Exception error)
            {
                while (pending.Count > 0) (pending.Pop() as IDisposable)?.Dispose();
                Plugin.Log.LogError($"ARENA DUAL FAIL host={room.Host} epoch={room.Epoch} phase={RoundPresentation.Phase} " +
                    $"cue={received} actors={ActorContexts.Actors.Count} laser={HeroDualCombatSync.LaserDiagnostics} " + error);
                if (!Plugin.Instance.LeavingRoom && room.Connected) Plugin.Instance.LeaveRoom();
                Application.Quit(1);
                yield break;
            }
            yield return current;
        }
        Application.Quit();
    }

    private static bool Ready(NetworkSession room) =>
        HeroDualCombatBridge.ArenaFighting && !LoadingPanel.Instance.gameObject.activeInHierarchy &&
        !Plugin.Instance.Paused && Time.timeScale > 0 && ActorContexts.Actors.Count == 1 &&
        ActorContexts.Primary is { Initialized:true, Ready:true, Dead:false } actor && actor.Player &&
        actor.Player.CurHP > 0 && actor.Player == Player.Instance && Player.Rigidbody2D.simulated &&
        (room.Host ? room.RemoteReady && CoopSession.MainBoss && HeroDualCombatSync.LiveGuestTarget &&
            HeroDualCombatSync.RemoteHud.Hp > 0 && CoopSession.NativeBattleControlsOpen :
            room.World.CampViewReady && room.World.Hud.Ready && room.World.Hud.BossMax > 0 &&
            BattlePanel.Instance.gameObject.activeInHierarchy);

    private static IEnumerator CheckRound(NetworkSession room, object originalSave)
    {
        var plugin = Plugin.Instance;
        var role = room.Host ? "host" : "client";
        yield return Enter();
        uint epoch = room.Epoch;
        var actor = ActorContexts.Primary!;
        var hero = CoopSession.Hero!;
        Check(hero.Suspended && !BaseMonoSingleTon<GameManager>.Instance.HeroMode &&
            BaseMonoSingleTon<GameManager>.Instance.PracticeMode == !marisa &&
            room.Lobby.Encounter.Stage == (marisa ? -1 : 2) &&
            room.Lobby.Choices[1].Weapon == 103 && actor.Id == (room.Host ? 1 : 2) &&
            Player.Data == actor.Data && actor.Data == BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data,
            "Boss dual actor, loadout and temporary save");
        using (actor.Enter()) actor.Player.InvincibleTime = marisa ? 150 : 90;
        if (room.Host)
        {
            yield return Wait("Boss vulnerable to native P2 laser", () => Boss.Instance && Boss.Instance.InCombat &&
                !Boss.Instance.Invincible && !Boss.Instance.InvincibleStage && Boss.Instance.CurHP > 0, 20);
            float hp = Boss.Instance.CurHP;
            var start = HeroDualCombatSync.Anchor!.Value;
            Send(room, Cue.Fire);
            yield return Wait("P2 native movement and laser credit", () => received == Cue.Credited, 18);
            var laser = HeroDualCombatSync.LaserDiagnostics;
            var moved = Mathf.Abs(HeroDualCombatSync.Anchor!.Value.x - start.x);
            float damage = hp - Boss.Instance.CurHP;
            Plugin.Log.LogInfo($"ARENA DUAL host moved={moved} damage={damage} laser={laser}");
            Check(moved > .15f && laser.Proxies > 0 && laser.Contacts > 0 && laser.Credit > 0 && damage > 0,
                "P2 visible movement and host-authoritative laser hit");
            if (marisa)
            {
                yield return Wait("first laser ended", () => HeroDualCombatSync.LaserDiagnostics.Active == 0, 8);
                yield return MarisaStageFour();
                HeroDualCombatSync.ResetLaserClipDiagnostics();
                Send(room, Cue.ClipFire);
                yield return CaptureHit(room);
                yield return Wait("obstruction and aim change", () => received == Cue.Clipped, 14);
                CheckClip(room);
            }
            else CoopPausePanel.Open(PausePanel.Instance, null);
        }
        else
        {
            Check(!Boss.Instance && actor.Data.CurEquipPropsMain.Any(item => item.ID == 103) &&
                actor.Player.PlayerShoot.CurLevel == EnumAttackType.A4, "P2 native 103 and no guest Boss");
            yield return Wait("host firing cue", () => received == Cue.Fire, 25);
            yield return MoveAndFire(room, actor);
            Send(room, Cue.Credited);
            if (marisa)
            {
                yield return Wait("stage four firing cue", () => received == Cue.ClipFire &&
                    HeroDualCombatSync.LaserDiagnostics.Active == 0, 120);
                HeroDualCombatSync.ResetLaserClipDiagnostics();
                HeroPhase6ObsTest.Record("marisaGuestStage", new { room.World.Hud.StageName,
                    room.World.Hud.Invincible, room.World.Hud.CountdownVisible });
                yield return MoveAndFire(room, actor, checkClip:true);
                CheckClip(room);
                Send(room, Cue.Clipped);
            }
        }

        if (!marisa)
        {
            var pause = PausePanel.Instance;
            var hideCooldown = AccessTools.Field(typeof(PanelBase), "HideCD");
            yield return Wait("synchronized Boss pause", () => plugin.Paused && Time.timeScale == 0 &&
                pause.gameObject.activeInHierarchy && !pause.ShowDuration && (float)hideCooldown.GetValue(pause) <= 0, 8);
            if (room.Host)
            {
                yield return Wait("guest pause observed", () => received == Cue.Paused, 8);
                pause.Hide();
            }
            else Send(room, Cue.Paused);
            yield return Wait("synchronized Boss resume", () => !plugin.Paused && Time.timeScale > 0 &&
                !pause.gameObject.activeInHierarchy, 8);
            if (!room.Host) room.RequestRestart();
            yield return Wait("fresh dual Boss retry", () => room.Epoch == epoch + 1 && Ready(room), 45);
            Check(!actor.Player && !actor.Root && ActorContexts.Primary!.Id == (room.Host ? 1 : 2) &&
                HeroDualCombatSync.LaserDiagnostics.Credit == 0 && !plugin.Paused, "new actor and cleared laser life after retry");
            Plugin.Log.LogInfo($"ARENA DUAL retry ready role={role} epoch={room.Epoch}");
            if (room.Host) yield return Wait("guest ready again", () => received == Cue.Retried, 8);
            else Send(room, Cue.Retried);
        }
        if (room.Host) room.Lobby.ReturnSelectionFromBattle();

        yield return Wait("restored compass after dual Boss", () => CoopSession.CampOverlay &&
            !CoopSession.Starting && !hero.RestoringCamp && !room.InBattle && !HeroDualCombatBridge.DualActive &&
            room.RemoteReady && (room.Host ? ActorContexts.Actors.Count == 2 : ActorContexts.Primary == null), 45);
        if (marisa)
        {
            HeroPhase6ObsTest.Record("marisaReturn", new { room.Host, HeroLoadingObservationTest.ReturnFrames,
                HeroLoadingObservationTest.OverlapFrames, HeroLoadingObservationTest.DeclarationVisible });
            Check(HeroLoadingObservationTest.ReturnFrames > 0 && HeroLoadingObservationTest.OverlapFrames == 0 &&
                !HeroLoadingObservationTest.DeclarationVisible, "battle announcement cleared throughout loading");
        }
        if (room.Host)
        {
            yield return Wait("guest restored camp", () => received == Cue.Camp, 10);
            plugin.LeaveRoom();
        }
        else Send(room, Cue.Camp);
        yield return Wait("dual Boss room cleanup", () => !CoopSession.Active && !plugin.LeavingRoom &&
            MainMenuPanel.Instance.gameObject.activeInHierarchy, 35);
        Check(!plugin.LeaveFailed && !plugin.Paused && Time.timeScale == 1 && ActorContexts.Primary == null &&
            !HeroDualCombatBridge.DualActive && !HeroDualCombatSync.LiveGuestTarget && !GameObject.Find("THOIFNet-Visuals") &&
            ReferenceEquals(originalSave, BaseSingleTon<SaveManager>.Instance.CurSave1Data) &&
            BattlePanel.Instance.enabled && BattlePanel.Instance.SpellChange.enabled, "original save and HUD after dual Boss");
        Plugin.Log.LogInfo($"ARENA DUAL {role.ToUpperInvariant()} PASS");
        if (!room.Host) Plugin.Log.LogInfo("NETTEST client passed=True");
        Plugin.Log.LogInfo($"NETTEST {role} cleanup completed");

        IEnumerator Enter()
        {
            yield return HeroExpeditionTest.EnterFromRoom(room);
            if (room.Host)
            {
                room.Lobby.SelectEncounter(marisa ? new EncounterSelection(2) : new EncounterSelection(4, false, 2));
                room.Lobby.EnterEquipment();
            }
            yield return Wait("compass equipment book", () => !room.Lobby.Selecting && EquipmentUI.Instance?.Built == true, 20);
            if (!room.Host)
                room.Lobby.SetLocal(new LoadoutSelection(new[]{103,-1,-1,-1,-1}, new[]{2,-1,-1,-1}));
            room.Lobby.ToggleReady();
            yield return Wait("Boss dual native controls", () => Ready(room), 55);
        }
    }

    private static bool InStageFour() => Boss.Instance && Boss.Instance.CurrentStageIndex == 3 &&
        !Boss.Instance.Nexting && !Boss.Instance.Closing && Boss.Instance.StageDuration;

    private static IEnumerator MarisaStageFour()
    {
        for (int stage = 0; stage < 3; stage++)
        {
            yield return Wait("Marisa phase " + (stage + 1), () => Boss.Instance &&
                (Boss.Instance.CurrentStageIndex > stage || Boss.Instance.CurrentStageIndex == stage &&
                 !Boss.Instance.Nexting && !Boss.Instance.Closing && Boss.Instance.StageDuration), 24);
            var boss = Boss.Instance;
            if (boss.CurrentStageIndex != stage) continue;
            // Follow the native stage timeout path. No collision or ray is mocked.
            yield return new WaitForSeconds(.5f);
            if (boss && boss.CurrentStageIndex == stage && !boss.Nexting) boss.EnterNextStage();
        }
        yield return Wait("Marisa stage four active", InStageFour, 25);
        yield return new WaitForSeconds(.5f);
        var target = Boss.Instance;
        HeroPhase6ObsTest.Record("marisaStage", new { target.name, target.CurrentStageIndex,
            count = target.Stages.Count, target.InvincibleStage, target.InvincibleTime, target.Ghost, target.Inv,
            target.InCombat, target.CurrentDurationTime, target.CurHP, target.Stages[3].IsInvincible });
    }

    private static void CheckClip(NetworkSession room)
    {
        var clip = HeroDualCombatSync.LaserClipDiagnostics;
        var laser = HeroDualCombatSync.LaserDiagnostics;
        HeroPhase6ObsTest.Record("marisaClip", new { room.Host, clip.Hits, clip.Misses, clip.Emitter, clip.Length,
            clip.ScaleX, clip.Error, laser.Credit, laser.Contacts });
        Check((!room.Host || InStageFour()) && clip.Hits > 0 && clip.Misses > 0 &&
            clip.Error < .001f && clip.Length > 0 && clip.Length < 40,
            "native Marisa obstruction and open ray");
    }

    private static IEnumerator CaptureHit(NetworkSession room)
    {
        var end = new WaitForEndOfFrame();
        float deadline = Time.realtimeSinceStartup + 12;
        do
        {
            yield return end;
            if (Time.realtimeSinceStartup >= deadline || room.Host && !InStageFour())
                throw new InvalidOperationException("No P2 laser hit in Marisa stage four");
        } while (HeroDualCombatSync.LaserHitFrame != Time.frameCount ||
            HeroDualCombatSync.LaserClipDiagnostics.Hits < 3);
        HeroCampPresentationTest.Preview("laser");
        var clip = HeroDualCombatSync.LaserClipDiagnostics;
        HeroPhase6ObsTest.Record("marisaHit", new { room.Host, clip.Length, clip.ScaleX, clip.Hits,
            clip.Emitter, HeroDualCombatSync.LaserBlocker, HeroLoadingObservationTest.DeclarationVisible,
            hp = room.Host ? Boss.Instance.CurHP : room.World.Hud.BossHp });
    }

    private static IEnumerator MoveAndFire(NetworkSession room, CoopActor actor, bool checkClip = false)
    {
        var player = actor.Player;
        var focus = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
        object original = focus.GetValue(null);
        bool active = InputMgr.m_Focus;
        float startX = player.transform.position.x;
        bool moving = false, fired = false;
        float captured = -1;
        int missesBeforeTurn = 0;
        float until = Time.realtimeSinceStartup + 12;
        Driving = true;
        try
        {
            using (actor.Enter()) player.CurLevel = 4;
            while (Time.realtimeSinceStartup < until)
            {
                InputMgr.m_Focus = true;
                focus.SetValue(null, true);
                bool move = Mathf.Abs(player.transform.position.x - startX) < .5f;
                Vector2 target = room.World.LocalBossCenter ?? (Vector2)room.World.BossPosition;
                var center = (Vector2)player.PlayerShoot.ShootDataSetting.ShootCenter.position;
                if (checkClip && captured >= 0)
                    target = center + (center - target).normalized * 12;
                using (actor.Enter())
                    GameInput.Apply(new GameInput { Right = move ? 1 : 0, MouseAim = true, MouseWorld = target,
                        Aim = move ? Vector2.zero : (target - center).normalized, Shoot = move ? 0 : 1 });
                moving |= Mathf.Abs(player.PlayerMove.CurrentSpeed) > .05f;
                var laser = HeroDualCombatSync.LaserDiagnostics;
                fired |= laser.Active > 0;
                if (checkClip && captured < 0 && HeroDualCombatSync.LaserClipDiagnostics.Hits >= 3)
                {
                    yield return CaptureHit(room);
                    missesBeforeTurn = HeroDualCombatSync.LaserClipDiagnostics.Misses;
                    captured = Time.realtimeSinceStartup;
                }
                if (!move && moving && fired && laser.Credit > 0 &&
                    (!checkClip || captured >= 0 && Time.realtimeSinceStartup - captured > .55f &&
                     HeroDualCombatSync.LaserClipDiagnostics.Misses > missesBeforeTurn)) break;
                yield return null;
            }
        }
        finally
        {
            Driving = false;
            InputMgr.m_Focus = active;
            focus.SetValue(null, original);
            if (actor == ActorContexts.Primary && player)
                using (actor.Enter()) GameInput.Apply(new GameInput { MouseAim = true });
        }
        float dx = Mathf.Abs(player.transform.position.x - startX);
        var result = HeroDualCombatSync.LaserDiagnostics;
        if (checkClip) Check(captured >= 0 && HeroDualCombatSync.LaserClipDiagnostics.Misses > missesBeforeTurn,
            "P2 clears the endpoint after turning away");
        Plugin.Log.LogInfo($"ARENA DUAL client moved={dx} moving={moving} fired={fired} laser={result}");
        Check(moving && dx > .15f && fired && result.Credit > 0 && !Boss.Instance, "native P2 input and received laser credit");
    }
}
#endif
