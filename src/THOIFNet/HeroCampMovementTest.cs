#if THOIFNET_TEST
using System.Collections;
using HarmonyLib;
using UnityEngine;
using static THOIFNet.HeroCampTest;
using static THOIFNet.HeroPhase6ObsTest;

namespace THOIFNet;

internal static class HeroCampMovementTest
{
    private static readonly AccessTools.FieldRef<PlayerSprint, bool> startedInAir =
        AccessTools.FieldRefAccess<PlayerSprint, bool>("sprintStartedInAir");
    private static readonly System.Func<bool> blocked = AccessTools.MethodDelegate<System.Func<bool>>(
        AccessTools.PropertyGetter(typeof(PlayerJump), "GameplayInputBlocked"));
    internal static bool Probing { get; private set; }
    internal static bool Passed { get; private set; }

    internal static void ObservePress(Player player, ushort button, float sampled)
    {
        Record("campMovementPress", new { button, sampled, pending = JumpIntentPatch.Pending(player.PlayerJump),
            blocked = blocked(), state = Player.CurrentState.State.ToString(), Player.IsGround, player.PlayerJump.JumpTimes,
            player.Energy, player.JumpCost, Player.PlayerCantOprate, player.CantOparate, InputMgr.m_Focus,
            InputMgr.AcceptsBackgroundInput, player.PlayerJump.TakeoffSequence });
    }

    internal static IEnumerator CheckCamp(NetworkSession room)
    {
        Check(HeroCampTest.Enabled && CoopSession.CampScene is { Level:-1, Camp.Phase:CampPhase.Free } &&
            (room.Host ? ActorContexts.Actors.Count == 2 : HeroDualCamp.Visible), "free camp with native P2");
        var actor = room.Host ? ActorContexts.Actors[1] : HeroDualCamp.Guest!;
        foreach (var local in ActorContexts.Actors)
        using (local.Enter())
        {
            var player = local.Player;
            Record("campMovementRules", new { room.Host, local.Id, player.CanFly, player.JumpPowerRate,
                player.PlayerFly.AllowAirSprint });
            Check(player.CanFly <= 0 && Mathf.Abs(player.JumpPowerRate - .761f) < .001f &&
                !player.PlayerFly.AllowAirSprint, "stock camp movement P" + local.Id);
        }

        Probing = Passed = true;
        try
        {
            yield return Probe(room, actor, true);
            yield return Probe(room, actor, false);
        }
        finally { Probing = false; }
    }

    // Drive the guest's native button callbacks and the camp test's network
    // sampler together. The host observes only the actual remote input.
    private static void Press(CoopActor actor, bool jump, bool sprint)
    {
        HeroCampTest.Input = new GameInput { MouseAim = true, Jump = jump ? 1 : 0, Sprint = sprint ? 1 : 0 };
        using (actor.Enter()) GameInput.Apply(HeroCampTest.Input);
    }

    private static IEnumerator Probe(NetworkSession room, CoopActor actor, bool jumpFirst)
    {
        float deadline = Time.realtimeSinceStartup + 10;
        string step = jumpFirst ? "jumpThenSprint" : "sprintThenJump";
        string key = "campMovement" + room.Epoch + step;
        var player = actor.Player;
        bool Ready()
        {
            if (!actor.Ready || !room.Host && !HeroDualCamp.Visible) return false;
            using (actor.Enter())
                return Player.IsGround && Player.CurrentState.State == State.Normal &&
                    (!room.Host || !blocked()) && player.PlayerJump.JumpTimes > 0 && player.Energy > player.JumpCost &&
                    Player.PlayerCantOprate <= 0 && player.CantOparate <= 0 &&
                    player.PlayerSprint.SprintCD <= 0 && !InputMgr.PlayerIsJump && !InputMgr.PlayerIsSprint;
        }
        yield return Wait(step + " ready", Ready, deadline - Time.realtimeSinceStartup);
        Mark(key + room.Host);
        yield return Wait(step + " both ready", () => Seen(key + !room.Host), deadline - Time.realtimeSinceStartup);

        var focus = InputMgr.m_Focus;
        var window = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
        var before = window.GetValue(null);
        float floor = player.transform.position.y;
        float rise = 0, sprintAt = -1, chordAt = -1;
        bool sawChord = false, flight = false, airSprint = false, finished = false, released = false;
        try
        {
            if (!room.Host)
            {
                InputMgr.m_Focus = true;
                window.SetValue(null, true);
                Press(actor, jumpFirst, !jumpFirst);
            }
            while (Time.realtimeSinceStartup < deadline)
            {
                yield return null;
                if (!room.Host && !HeroDualCamp.Visible) break;
                using (actor.Enter())
                {
                    var state = Player.CurrentState.State;
                    flight = state == State.Fly;
                    airSprint = state == State.Sprint && startedInAir(player.PlayerSprint);
                    if (flight || airSprint) break;
                    float height = Player.Rigidbody2D.position.y - floor;
                    rise = Mathf.Max(rise, height);
                    bool airborne = !Player.IsGround && height > .2f;
                    if (state == State.Sprint && sprintAt < 0) sprintAt = Time.time;
                    bool jump = InputMgr.PlayerIsJump, sprint = InputMgr.PlayerIsSprint;
                    sawChord |= jump && sprint && (jumpFirst ? airborne : sprintAt >= 0);
                    if ((sawChord || room.Host && Seen(key + "doneFalse")) &&
                        !jump && !sprint && Player.IsGround && state == State.Normal)
                    {
                        finished = true;
                        break;
                    }
                    if (room.Host) continue;
                    // Allow the normal jump buffer to carry a late press past
                    // the ground dash. Keep sprint held through the handoff.
                    bool pressNext = jumpFirst ? airborne && jump :
                        sprintAt >= 0 && Time.time - sprintAt >= player.PlayerSprint.SprintDataSetting.LongSprintTime - .1f;
                    if (chordAt < 0 && pressNext)
                    {
                        chordAt = Time.time;
                        Press(actor, true, true);
                    }
                    else if (chordAt >= 0 && !released && Time.time - chordAt >= .25f)
                    {
                        released = true;
                        Press(actor, false, false);
                    }
                }
            }
        }
        finally
        {
            if (!room.Host)
            {
                HeroCampTest.Input = default;
                InputMgr.m_Focus = focus;
                window.SetValue(null, before);
                if (!released && HeroDualCamp.Visible)
                    using (actor.Enter()) GameInput.Apply(new GameInput { MouseAim = true });
            }
        }
        Record("campMovementKeys", new { room.Host, step, rise, groundSprint = sprintAt >= 0, sawChord,
            flight, airSprint, finished });
        // Keep independent observations (second chord, loading and meal) even
        // if the two simulations disagreed. Fail the gate after recording them.
        Passed &= finished && sawChord && !flight && !airSprint && (jumpFirst ? rise > .2f : sprintAt >= 0);
        Mark(key + "done" + room.Host);
        yield return Wait(step + " both stopped", () => Seen(key + "done" + !room.Host), 12);
    }
}
#endif
