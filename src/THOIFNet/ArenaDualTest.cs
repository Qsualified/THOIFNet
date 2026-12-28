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
internal static partial class ArenaDualTest
{
    internal static readonly bool Enabled = Plugin.Isolated && Plugin.LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_ARENA_DUAL_CHECK") == "1";
    internal static bool Driving { get; private set; }
    private static readonly bool marisa = Enabled && Environment.GetEnvironmentVariable("THOIFNET_PARITY") == "marisa";
    private static readonly bool factory = Enabled && Environment.GetEnvironmentVariable("THOIFNET_PARITY") == "factory";
    private static readonly string? factoryCase = factory ? Environment.GetEnvironmentVariable("THOIFNET_FACTORY_CASE") : null;
    private static bool FullFactory => factoryCase is "full" or "edge";
    internal static bool DropGuestPose { get; private set; }
    private static Cue received;

    private static void Send(NetworkSession room, Cue cue) =>
        room.Send(Message.TestCue, w => { w.Put(room.Epoch); w.Put((byte)cue); });

    internal static void Read(NetworkSession room, NetDataReader reader) =>
        received = ReadCue(reader, room.Epoch, room.Host, received);

    internal static IEnumerator Run(NetworkSession room, object originalSave)
    {
        if (marisa) HeroLoadingObservationTest.Start();
        float deadline = Time.realtimeSinceStartup + (marisa || factory ? 260 : 175);
        void Tick()
        {
            if (Time.realtimeSinceStartup > deadline) throw new TimeoutException("Boss dual check time budget");
        }

        Exception? failure = null;
        foreach (var step in TrialDriverTest.Run(CheckRound(room, originalSave), Tick, error => failure = error,
            propagate: false, yieldToEngine: child => child is CustomYieldInstruction))
            yield return step;
        if (failure != null)
        {
            Plugin.Log.LogError($"ARENA DUAL FAIL host={room.Host} epoch={room.Epoch} phase={RoundPresentation.Phase} " +
                $"cue={received} actors={ActorContexts.Actors.Count} laser={HeroDualCombatSync.LaserDiagnostics} " + failure);
            if (!Plugin.Instance.LeavingRoom && room.Connected) Plugin.Instance.LeaveRoom();
            Application.Quit(1);
            yield break;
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
            room.World.CampViewReady && room.World.Hud.Ready && (factory ? room.World.BossStage > 0 &&
                (FullFactory || CoopCamera.FactoryTracks(room.World.BossStage)) : room.World.Hud.BossMax > 0) &&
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
            BaseMonoSingleTon<GameManager>.Instance.PracticeMode == !(marisa || FullFactory) &&
            room.Lobby.Encounter.Stage == (marisa || FullFactory ? -1 : factory ? 3 : 2) &&
            room.Lobby.Choices[1].Weapon == 103 && actor.Id == (room.Host ? 1 : 2) &&
            Player.Data == actor.Data && actor.Data == BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data,
            "Boss dual actor, loadout and temporary save");
        using (actor.Enter()) actor.Player.InvincibleTime = marisa ? 150 : 90;
        if (factoryCase is "full" or "down" or "edge")
            yield return FactoryStress(room, epoch);
        else if (factory)
            yield return FactoryRound(room, actor, epoch);
        else if (room.Host)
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

        if (!marisa && !factory)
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
        if (room.Host && factoryCase != "down") room.Lobby.ReturnSelectionFromBattle();

        yield return Wait("restored compass after dual Boss", () => CoopSession.CampOverlay &&
            !CoopSession.Starting && !hero.RestoringCamp && !room.InBattle && !HeroDualCombatBridge.DualActive &&
            room.RemoteReady && (room.Host ? ActorContexts.Actors.Count == 2 : ActorContexts.Primary == null), 45);
        if (factoryCase != null)
        {
            // The returned compass intentionally pauses the camp until selection closes.
            yield return Wait("compass visible after factory", () => EncounterUI.Instance?.Built == true, 12);
            Check(!GameObject.Find("THOIFNet-DefeatWait") && !DynamicPanel.Instance.Comfirm.activeInHierarchy &&
                !RoundPresentation.Blocked && !CoopSession.Finished && Time.timeScale == 0,
                "factory retry UI released on return to the paused compass");
        }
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
                room.Lobby.SelectEncounter(marisa ? new EncounterSelection(2) :
                    factory ? new EncounterSelection(5, false, FullFactory ? -1 : 3) : new EncounterSelection(4, false, 2));
                room.Lobby.EnterEquipment();
            }
            yield return Wait("compass equipment book", () => !room.Lobby.Selecting && EquipmentUI.Instance?.Built == true, 20);
            if (!room.Host)
                room.Lobby.SetLocal(new LoadoutSelection(new[]{103,-1,-1,-1,-1}, new[]{2,-1,-1,-1}));
            room.Lobby.ToggleReady();
            yield return Wait("Boss dual native controls", () => Ready(room), 55);
        }
    }

    // Only on the retry, allow enough time for an ordinary 15 s co-op revival.
    // The first attempt uses the game's own walk, charge and detonation times.
    [HarmonyPatch(typeof(Robot4), "PrepareBomb")]
    private static class FactoryRetry
    {
        internal static bool HoldFuses;
        internal static Robot4? Charging;
        internal static bool AfterRevive;
        private static bool Prepare() => factory;
        private static void Prefix(Robot4 __instance)
        {
            if (HoldFuses) __instance.XuLiTime = Mathf.Max(35f, __instance.XuLiTime);
            if (AfterRevive) __instance.XuLiTime = HeroReviveTracker.Delay + 2.5f;
            if (!Charging) Charging = __instance;
        }
    }

    private static IEnumerator FactoryStress(NetworkSession room, uint epoch)
    {
        if (FullFactory && room.Host) yield return AdvanceToStageFour();
        yield return Wait("factory stage on both tracks", () => room.Host
            ? Boss.Instance && (FullFactory ? InStageFour() : Boss.Instance.StageDuration)
            : room.World.BossStage == (FullFactory ? 4 : 1), 85);
        int stages = room.Host ? Boss.Instance.Stages.Count : room.World.BossStageCount;
        Check(stages == (FullFactory ? 6 : 1), $"factory {factoryCase} stage {(FullFactory ? 4 : 1)}/{stages}");
        if (factoryCase == "edge")
        {
            yield return FactoryTransition(room, epoch);
            yield break;
        }

        int attempts = factoryCase == "down" ? 2 : 1;
        for (int i = 0; i < attempts; i++)
        {
            var actor = ActorContexts.Primary!;
            if (room.Host)
            {
                yield return Wait("robot starts charging", () => FactoryRetry.Charging, 42);
                Plugin.Log.LogInfo($"FACTORY charge epoch={room.Epoch} fuse={FactoryRetry.Charging!.XuLiTime:F2} " +
                    $"remaining={Boss.Instance.CurrentDurationTime:F2} HP={actor.Player.CurHP}/{HeroDualCombatSync.RemoteHud.Hp}");
                if (factoryCase == "down")
                {
                    CoopSession.Die(actor.Player);
                    Check(actor.Dead && !CoopSession.Finished, "P1 down alone does not end the battle");
                    if (i == 1)
                    {
                        yield return Wait("P1 revives before second detonation", () => !actor.Dead && Ready(room), 21);
                        Plugin.Log.LogInfo($"FACTORY revived before bomb HP={actor.Player.CurHP}");
                    }
                }
            }
            yield return Wait("detonation settles both peers", () => CoopSession.Finished &&
                RoundPresentation.Phase == RoundDisplay.Defeat, 70);
            Check(room.Epoch == epoch + i && ActorContexts.Primary == actor && actor.Player &&
                actor.Dead == (room.Host && factoryCase == "down" && i == 0) &&
                (actor.Dead || actor.Player.CurHP > 0) && !HeroDualCombatBridge.TeamDown &&
                RoundPresentation.Defeats == i + 1 && CoopSession.Result == CoopText.Get("boss.factoryBomb"),
                "one objective failure per attempt with correct death state");
            bool retry = i == 0;
            yield return FactoryDecision(room, retry);
            if (!retry) yield break;
            yield return Wait("clean factory retry", () => room.Epoch == epoch + 1 && Ready(room), 55);
            Check(!actor.Player && !CoopSession.Finished && !RoundPresentation.DefeatWait &&
                !GameObject.Find("THOIFNet-DefeatWait") && !UIMgr.Instance.DefeatMask.gameObject.activeInHierarchy &&
                !DynamicPanel.Instance.Comfirm.activeInHierarchy && !HeroDualCombatBridge.TeamDown &&
                RoundPresentation.Defeats == 1, "fresh retry with no failure UI or dead player");
            var next = ActorContexts.Primary!;
            using (next.Enter()) next.Player.InvincibleTime = 90;
            if (room.Host) yield return Wait("guest playing after retry", () => Seen("factory-playing"), 10);
            else Mark("factory-playing");
        }
    }

    private static IEnumerator FactoryDecision(NetworkSession room, bool retry)
    {
        uint epoch = room.Epoch;
        var panel = DynamicPanel.Instance;
        bool Visible()
        {
            var label = RoundPresentation.DefeatWait;
            if (room.Host)
                return panel.Comfirm.activeInHierarchy && panel.BtnClickCD < 99999f &&
                    panel.ComfirmTip.text.Contains(CoopSession.Result) && !label;
            return RoundPresentation.LocalDone && !panel.Comfirm.activeInHierarchy &&
                UIMgr.Instance.DefeatMask.isActiveAndEnabled && label && label!.isActiveAndEnabled &&
                !label.raycastTarget && label.text.Contains(CoopSession.Result) && label.text.Contains(CoopText.Get("boss.waitForHost"));
        }
        yield return Wait("visible factory retry or waiting panel", Visible, 25);
        if (room.Host) Mark("factory-dialog-" + epoch);
        else yield return Wait("host deciding", () => Seen("factory-dialog-" + epoch), 10);
        float start = Time.realtimeSinceStartup;
        int frames = 0;
        do
        {
            yield return new WaitForEndOfFrame();
            frames++;
            if (!Visible() || !RoundPresentation.Frozen || Time.timeScale != 0 || room.Epoch != epoch ||
                HeroDualCombatBridge.ArenaFighting || !CoopSession.Finished)
                throw new InvalidOperationException("Factory decision lost during wait");
        } while (Time.realtimeSinceStartup - start < 2.5f);
        Plugin.Log.LogInfo($"FACTORY decision epoch={epoch} host={room.Host} retry={retry} " +
            $"seconds={Time.realtimeSinceStartup-start:F2} frames={frames} result={CoopSession.Result}");
        HeroCampPresentationTest.Preview(retry ? "factory-wait" : "factory-cancel");
        if (!room.Host)
        {
            Mark("factory-wait-" + epoch);
            yield break;
        }
        yield return Wait("guest still on defeat screen", () => Seen("factory-wait-" + epoch), 10);
        FactoryRetry.Charging = null;
        FactoryRetry.AfterRevive = factoryCase == "down" && retry;
        if (retry) panel.ComfrimYesBtn.onClick.Invoke();
        else panel.ComfirmNoBtn.onClick.Invoke();
    }

    private static IEnumerator FactoryTransition(NetworkSession room, uint epoch)
    {
        if (room.Host)
        {
            yield return Wait("live P2 and robot on stage four", () => HeroDualCombatSync.LiveGuestTarget &&
                UnityEngine.Object.FindFirstObjectByType<Robot4>(), 35);
            Mark("factory-drop");
            yield return Wait("delayed P2 motion", () => !HeroDualCombatSync.Anchor.HasValue, 6);
            Check(!HeroDualCombatSync.LiveGuestTarget && !HeroDualCombatSync.RemoteHud.Dead &&
                HeroDualCombatSync.RemoteHud.Hp > 0 && !CoopSession.Finished, "stale pose suspends aiming without death");
            var boss = Boss.Instance;
            var robot = UnityEngine.Object.FindFirstObjectByType<Robot4>();
            // Put the real stage clock just before expiry, then let the native kill event or timeout advance it.
            boss.CurrentDurationTime = .6f;
            Check(boss.CurrentDurationTime > 0 && boss.CurrentDurationTime <= .6f && robot, "kill just before timeout");
            robot!.Die(killDie:true);
            Mark("factory-killed");
            yield return Wait("fifth stage after last kill", () => boss && boss.CurrentStageIndex == 4 &&
                !boss.Nexting && !boss.Closing && boss.StageDuration && Ready(room), 35);
        }
        else
        {
            yield return Wait("host ready for motion gap", () => Seen("factory-drop"), 42);
            DropGuestPose = true;
            try {yield return Wait("host killed robot", () => Seen("factory-killed"), 8);}
            finally {DropGuestPose = false;}
            yield return Wait("guest stage five with controls", () => room.World.BossStage == 5 && Ready(room), 40);
        }
        yield return new WaitForSecondsRealtime(2);
        yield return new WaitForEndOfFrame();
        Check(room.Epoch == epoch && Ready(room) && !CoopSession.Finished && RoundPresentation.Defeats == 0 &&
            !RoundPresentation.DefeatWait && !DynamicPanel.Instance.Comfirm.activeInHierarchy &&
            (room.Host ? Boss.Instance.CurrentStageIndex == 4 : room.World.BossStage == 5),
            "fifth stage playable without stale self-destruct");
        HeroCampPresentationTest.Preview("factory-five");
        if (room.Host) yield return Wait("guest playing stage five", () => Seen("factory-five"), 10);
        else Mark("factory-five");
    }

    private static IEnumerator FactoryRound(NetworkSession room, CoopActor original, uint epoch)
    {
        bool P1Visible()
        {
            var rig = PlayerMarkers.TestRenderer(1);
            if (!rig || !rig!.enabled || rig.forceRenderingOff || !rig.gameObject.activeInHierarchy) return false;
            var point = Camera.main.WorldToViewportPoint(rig.bounds.center);
            return point.z > 0 && point.x > 0 && point.x < 1 && point.y > 0 && point.y < 1;
        }

        // Stay alive and let the actual robot finish walking and charging.
        yield return Wait("factory actors and first robot", () => P1Visible() &&
            (!room.Host || UnityEngine.Object.FindFirstObjectByType<Robot4>()), 30);
        if (room.Host) Mark("factory-start");
        else yield return Wait("first robot on host", () => Seen("factory-start"), 20);
        bool firstWaveOnly = Environment.GetEnvironmentVariable("THOIFNET_FACTORY_TURRETS") == "1";
        bool sawTurret = false;
        float began = Time.realtimeSinceStartup;
        int samples = 0;
        while (!CoopSession.Finished && Time.realtimeSinceStartup - began < 70)
        {
            yield return new WaitForEndOfFrame();
            if (CoopSession.Finished) break;
            var camera = Camera.main;
            var follow = CameraFollow.Instance;
            var robots = UnityEngine.Object.FindObjectsByType<Robot4>(FindObjectsSortMode.None);
            string lanes = string.Join(" ", robots.Select(r => $"{r.name}:{r.transform.position}=>{camera.WorldToViewportPoint(r.transform.position)}"));
            var turrets = room.World.FactoryTurrets();
            sawTurret |= turrets.Length != 0;
            Plugin.Log.LogInfo($"FACTORY tracks {samples} camera={camera.transform.position} size={camera.orthographicSize} " +
                $"offset={follow.FollowOffset} walls={HeroCamp.Walls} player={original.Player.transform.position} " +
                $"personal={room.World.LocalBossCenter.HasValue} turrets={turrets} robots={lanes}");
            if (samples is 1 or 4) HeroCampPresentationTest.Preview("tracks-" + samples);
            if (firstWaveOnly && samples == 4)
            {
                Check(sawTurret, "lower-track turret in view with the sampled barrel rotation");
                if (room.Host) yield return Wait("guest captured lower track", () => Seen("factory-tracks"), 5);
                else Mark("factory-tracks");
                yield break;
            }
            samples++;
            yield return new WaitForSecondsRealtime(2f);
        }
        yield return Wait("both peers play factory defeat", () => CoopSession.Finished &&
            RoundPresentation.Phase == RoundDisplay.Defeat, 5);
        Check(original.Player && original.Player.CurHP > 0 && !original.Dead && ActorContexts.Primary == original &&
            room.Epoch == epoch && RoundPresentation.Defeats == 1, "factory defeat is shared without native P1 replacement");
        if (room.Host)
        {
            var panel = DynamicPanel.Instance;
            yield return Wait("factory retry prompt", () => Seen("factory-defeat") &&
                panel.Comfirm.activeInHierarchy && panel.BtnClickCD < 99999f, 25);
            FactoryRetry.HoldFuses = true;
            panel.ComfrimYesBtn.onClick.Invoke();
        }
        else Mark("factory-defeat");

        yield return Wait("fresh factory attempt", () => room.Epoch == epoch + 1 && Ready(room) && P1Visible(), 55);
        var actor = ActorContexts.Primary!;
        Check(!original.Player && actor != original, "both peers replaced the old factory actor");
        using (actor.Enter()) actor.Player.InvincibleTime = 90;
        if (room.Host)
        {
            yield return Wait("guest sees P1 on retry", () => Seen("factory-retry"), 10);
            CoopSession.Die(actor.Player);
        }
        else Mark("factory-retry");
        yield return Wait("ordinary P1 down", () => (room.Host ? actor.Dead : room.World.Dead[0]) && !P1Visible(), 6);
        float downTime = Time.realtimeSinceStartup;
        yield return Wait("P1 visible after timed revival", () => Ready(room) && !room.World.Dead[0] &&
            P1Visible() && room.World.Health[0] > 0, 24);
        float elapsed = Time.realtimeSinceStartup - downTime;
        Plugin.Log.LogInfo($"FACTORY P1 visible after {elapsed:F2}s HP={room.World.Health[0]} epoch={room.Epoch}");
        Check(elapsed >= 14f && room.Epoch == epoch + 1 && ActorContexts.Primary == actor && RoundPresentation.Defeats == 1,
            "P1 revival keeps both actors and does not start another attempt");
        // Revival places P1 at P2. Walk P2 away so the two sprites can be inspected.
        if (!room.Host)
        {
            yield return MoveAndFire(room, actor, walkOnly:true);
            Mark("factory-revived");
        }
        else yield return Wait("guest sees revived P1", () => Seen("factory-revived"), 10);
        yield return new WaitForSecondsRealtime(.3f);
        yield return new WaitForEndOfFrame();
        Plugin.Log.LogInfo($"FACTORY revival turrets={room.World.FactoryTurrets()}");
        HeroCampPresentationTest.Preview("factory-revive");
        if (!room.Host) Mark("factory-preview");
        else yield return Wait("guest finished revival preview", () => Seen("factory-preview"), 10);
    }

    private static bool InStageFour() => Boss.Instance && Boss.Instance.CurrentStageIndex == 3 &&
        !Boss.Instance.Nexting && !Boss.Instance.Closing && Boss.Instance.StageDuration;

    private static IEnumerator AdvanceToStageFour()
    {
        for (int stage = 0; stage < 3; stage++)
        {
            yield return Wait("Boss phase " + (stage + 1), () => Boss.Instance &&
                (Boss.Instance.CurrentStageIndex > stage || Boss.Instance.CurrentStageIndex == stage &&
                 !Boss.Instance.Nexting && !Boss.Instance.Closing && Boss.Instance.StageDuration), 24);
            var boss = Boss.Instance;
            if (boss.CurrentStageIndex != stage) continue;
            // Follow the native stage timeout path. No collision or ray is mocked.
            yield return new WaitForSeconds(.5f);
            if (boss && boss.CurrentStageIndex == stage && !boss.Nexting) boss.EnterNextStage();
        }
        yield return Wait("Boss stage four active", InStageFour, 25);
        yield return new WaitForSeconds(.5f);
    }

    private static IEnumerator MarisaStageFour()
    {
        yield return AdvanceToStageFour();
        var target = Boss.Instance;
        HeroPhase6ObsTest.Record("marisaStage", new { target.name, target.CurrentStageIndex,
            count = target.Stages.Count, target.InvincibleStage, target.InvincibleTime, target.Ghost, target.Inv,
            target.InCombat, target.CurrentDurationTime, target.CurHP, target.Stages[3].IsInvincible });
    }

    private const int ClipSampleCount = 3;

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
            HeroDualCombatSync.LaserClipDiagnostics.Hits < ClipSampleCount);
        HeroCampPresentationTest.Preview("laser");
        var clip = HeroDualCombatSync.LaserClipDiagnostics;
        HeroPhase6ObsTest.Record("marisaHit", new { room.Host, clip.Length, clip.ScaleX, clip.Hits,
            clip.Emitter, HeroDualCombatSync.LaserBlocker, HeroLoadingObservationTest.DeclarationVisible,
            hp = room.Host ? Boss.Instance.CurHP : room.World.Hud.BossHp });
    }

    private static IEnumerator MoveAndFire(NetworkSession room, CoopActor actor, bool checkClip = false, bool walkOnly = false)
    {
        var player = actor.Player;
        var focus = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
        object original = focus.GetValue(null);
        bool active = InputMgr.m_Focus;
        float startX = player.transform.position.x;
        bool moving = false, fired = false;
        float captured = -1;
        int missesBeforeTurn = 0;
        float until = Time.realtimeSinceStartup + (walkOnly ? 2 : 12);
        Driving = true;
        try
        {
            if (!walkOnly)
                using (actor.Enter()) player.CurLevel = 4;
            while (Time.realtimeSinceStartup < until)
            {
                InputMgr.m_Focus = true;
                focus.SetValue(null, true);
                bool move = Mathf.Abs(player.transform.position.x - startX) < (walkOnly ? 3f : .5f);
                if (walkOnly && !move) break;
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
                if (checkClip && captured < 0 && HeroDualCombatSync.LaserClipDiagnostics.Hits >= ClipSampleCount)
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
        if (walkOnly)
        {
            Plugin.Log.LogInfo($"FACTORY separation dx={dx:F2}");
            yield break;
        }
        var result = HeroDualCombatSync.LaserDiagnostics;
        if (checkClip) Check(captured >= 0 && HeroDualCombatSync.LaserClipDiagnostics.Misses > missesBeforeTurn,
            "P2 clears the endpoint after turning away");
        Plugin.Log.LogInfo($"ARENA DUAL client moved={dx} moving={moving} fired={fired} laser={result}");
        Check(moving && dx > .15f && fired && result.Credit > 0 && !Boss.Instance, "native P2 input and received laser credit");
    }
}

internal static partial class HeroDualCombatSync
{
    private static readonly HashSet<PlayerJG> clippedLasers = new();
    private static PlayerJG? measuredLaser;
    private static float expectedLength;
    private static int clipHits, clipMisses, clipEmitter;
    private static float clipLength, clipScale, clipError;

    internal static (int Hits, int Misses, int Emitter, float Length, float ScaleX, float Error) LaserClipDiagnostics =>
        (clipHits, clipMisses, clipEmitter, clipLength, clipScale, clipError);
    internal static int LaserHitFrame { get; private set; } = -1;
    internal static string LaserBlocker { get; private set; } = "";
    private static readonly AccessTools.FieldRef<PlayerJG, List<RaycastHit2D>> nativeHits =
        AccessTools.FieldRefAccess<PlayerJG, List<RaycastHit2D>>("_raycastHits");

    internal static void ResetLaserClipDiagnostics()
    {
        LaserBlocker = "";
        clippedLasers.Clear();
        measuredLaser = null;
        clipHits = clipMisses = 0;
        clipEmitter = -1;
        LaserHitFrame = -1;
        clipLength = clipScale = clipError = 0;
    }

    private static void ObserveLaserClip(PlayerJG beam, bool hit, Vector2 origin, Vector2 point)
    {
        measuredLaser = beam;
        expectedLength = hit ? Vector2.Distance(origin, point) : -1;
        if (!hit || !CoopSession.Host) return;
        LaserBlocker = "";
        foreach (var sample in nativeHits(beam))
        {
            if (!sample.collider || sample.point != point) continue;
            LaserBlocker = sample.collider.tag;
            break;
        }
    }

    // Count only native AdjustScale calls that actually used a proxy sample
    // or a validated reply. An unmodified local ray cannot satisfy this check.
    [HarmonyPatch(typeof(PlayerJG), nameof(PlayerJG.AdjustScale))]
    private static class LaserClipProbe
    {
        private static void Postfix(PlayerJG __instance)
        {
            if (!ReferenceEquals(measuredLaser, __instance)) return;
            measuredLaser = null;
            float scale = __instance.transform.localScale.x;
            float expected = expectedLength < 0 ? 1 : expectedLength * __instance.ScaleRate;
            clipError = Mathf.Max(clipError, Mathf.Abs(scale - expected));
            if (expectedLength < 0)
            {
                if (clippedLasers.Remove(__instance)) ++clipMisses;
                return;
            }
            clippedLasers.Add(__instance);
            LaserHitFrame = Time.frameCount;
            ++clipHits;
            clipEmitter = laserContact != null ? laserContact.Emitter : Array.IndexOf(localLasers!, __instance);
            clipLength = expectedLength;
            clipScale = scale;
        }
    }
}
#endif
