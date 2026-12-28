using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

// In free camp P2 moves locally. The host still simulates the same inputs on
// its own body, including all proximity tests, purchases and elevator actions.
internal static class HeroDualCamp
{
    internal static CoopActor? Guest { get; private set; }
    internal static bool LocalActive => Guest != null && !suspended && !failed;
    // Instantiation enables the local renderers before Start readies the body.
    // Hide the replica in that first frame, but keep input and camera gated on Ready.
    internal static bool RenderingLocal => LocalActive && Guest is { Destroying:false } actor &&
        actor.Player && actor.Root && actor.Root.activeInHierarchy;
    internal static bool Visible => RenderingLocal && Guest is { Ready:true } actor &&
        actor.Player == Player.Instance && Player.Rigidbody2D;

    private static HeroRun? owner;
    private static HeroSaveBindings? movementSave, previous;
    private static PlayerData? previousPlayer;
    private static (bool Intermission, int Q, int E) previousBattle;
    private static Renderer? renderer;
    private static bool suspended, failed, movable, resetShootPose;
    private static uint epoch;
    private static float lastState = float.NegativeInfinity;
    private static Vector3 position;

    // Compare positions at the acknowledged input, never the current body
    // against a round trip old snapshot. Account for already applied corrections.
    private static readonly (uint Sequence, float Time, Vector2 Position, bool Ground, bool Stopped)[] history =
        new (uint, float, Vector2, bool, bool)[128];
    private static Vector2 applied, correction, previousError;
    private static float driftSince;

    internal static void Sent(uint sequence, float now)
    {
        bool stopped = Mathf.Abs(Guest!.Player.PlayerMove.CurrentSpeed) < .05f;
        history[sequence % history.Length] = (sequence, now, Player.Rigidbody2D.position - applied, Player.IsGround, stopped);
    }

    internal static void Authority(NetworkSession room, Vector3 at, bool canMove, bool ground, ClientPrediction.Movement movement)
    {
        if (room.Pair is not { LocalDualCombat:true, PeerDualCombat:true } ||
            CoopSession.HeroInFlow is not { Level:-1, CampEntered:true, Leaving:false }) return;
        at.x = movement.X;
        if (Mathf.Abs(at.x) > 10000 || Mathf.Abs(at.y) > 10000 || Mathf.Abs(at.z) > 10000) return;
        if (CameraFollow.Instance)
        {
            var walls = HeroCamp.Walls;
            if (walls.w > walls.z && (at.x < walls.z - 1 || at.x > walls.w + 1)) return;
        }
        position = at;
        movable = canMove && InputEdgeDelivery.CampInputCurrent(movement.Ack, movement.Stamp, movement.AppliedAt);
        epoch = room.Epoch;
        lastState = Time.realtimeSinceStartup;
        if (!Visible || !movable) return;

        ref var sample = ref history[movement.Ack % history.Length];
        if (sample.Sequence != movement.Ack || sample.Time <= 0 || lastState - sample.Time > 1f) return;
        sample.Time = 0; // Duplicate ACKs have different host simulation times.
        if (!movement.Walking || !Player.CurrentState || Player.CurrentState.State != State.Normal)
        {
            ClearDrift();
            return;
        }
        var error = (Vector2)position - sample.Position - applied;
        // Slightly different jump and landing frames must not pull P2 out of the air.
        if ((!sample.Ground || !ground) && Mathf.Abs(error.y) < 3f) error.y = 0;
        // At rest there is no prediction horizon to absorb. Reconcile even
        // sub-step offsets near the edge of a shop or elevator trigger.
        bool settled = ground && sample.Ground && sample.Stopped &&
            movement.Direction == 0 && Mathf.Abs(movement.Speed) < .05f &&
            Mathf.Abs(Guest!.Player.PlayerMove.CurrentSpeed) < .05f;
        // The first packet we receive for an ACK can already include several
        // more host steps. Their travel alone is not evidence of drift.
        float extraSteps = Mathf.Max(0, movement.Stamp - movement.AppliedAt) / movement.WallStep;
        float tolerance = settled ? .04f : Mathf.Max(.18f, movement.MaxSpeed * movement.Step * (1.5f + extraSteps));
        if (settled && Mathf.Abs(error.y) < .18f) error.y = 0;
        if (error.sqrMagnitude < tolerance * tolerance)
        {
            ClearDrift();
            return;
        }
        if (driftSince == 0 || Vector2.Dot(error, previousError) <= 0)
        {
            driftSince = lastState;
            correction = Vector2.zero;
        }
        previousError = error;
        if (settled || lastState - driftSince >= .15f) correction = error;
    }

    internal static void Tick(NetworkSession room, HeroRun run)
    {
        if (failed || room.Pair is not { LocalDualCombat:true, PeerDualCombat:true }) return;
        if (!room.Connected || run.Leaving || Plugin.Instance.LeavingRoom)
        {
            Suspend();
            return;
        }
        if (Plugin.Instance.Paused || Plugin.Instance.GuestPausePreview) return;
        if (movementSave == null && run.Trade.GuestInventoryReady)
        {
            // The initial trade receipt can precede camera release. Prepare the
            // private data separately from the expensive player activation frame.
            try { movementSave = run.CopyGuestCampSave(); }
            catch (Exception error) { Failed(error); }
            return;
        }
        if (room.Epoch != epoch || !movable || Time.realtimeSinceStartup - lastState > 1f ||
            !room.World.CampViewReady || run.FixedView.CampCameraLocked || run.Camp.Blocks(2) ||
            !run.Trade.GuestInventoryReady || LoadingPanel.Instance.gameObject.activeInHierarchy)
        {
            Suspend();
            return;
        }
        if (Guest == null)
        {
            if (movementSave == null || ActorContexts.Primary != null || room.World.CampPlayerPrefab(run) is not GameObject prefab) return;
            try { Spawn(run, prefab); }
            catch (Exception error) { Failed(error); }
            return;
        }
        if (Guest.Destroying || !Guest.Player || !Guest.Root ||
            Guest.Initialized && (Guest.Player != Player.Instance || !Player.Rigidbody2D))
        {
            Suspend();
            return;
        }
        if (suspended)
        {
            suspended = false;
            using (Guest.Enter())
            {
                Guest.Root.SetActive(true);
                if (Guest.Initialized) Started(Guest);
            }
        }
        if (!Guest.Initialized) return;
        if (resetShootPose)
        {
            // Player.Start went straight from Static to Normal here, skipping
            // Player.Update's first FZXS. Wait until YGS.Start has subscribed.
            resetShootPose = false;
            using (Guest.Enter()) Guest.Player.PlayerShoot.FZXS(true);
        }
        if (renderer != null && renderer.sortingOrder != run.FixedView.LiftOrder + 1)
            renderer.sortingOrder = run.FixedView.LiftOrder + 1;
    }

    // Run after PlayerRenderPose records stepStart, before the physics solve.
    // Moving the body during Update invalidates its recorded interpolation.
    internal static void BeforePhysics()
    {
        if (correction == Vector2.zero || !Visible || !movable || Plugin.Instance.Paused ||
            Plugin.Instance.GuestPausePreview || !Player.CurrentState || Player.CurrentState.State != State.Normal) return;
        // Walk off small persistent errors. Only a major disagreement (for
        // example a rejected long sprint) warrants correcting in one step.
        var delta = correction;
        if (delta.sqrMagnitude > 36f)
            HeroDualCombatBridge.PlaceArenaPlayer(Guest!.Player, Player.Rigidbody2D.position + delta);
        else
        {
            delta = Vector2.ClampMagnitude(delta, 3f * Time.fixedDeltaTime);
            Player.Rigidbody2D.position += delta;
        }
        applied += delta;
        correction -= delta;
    }

    private static void Spawn(HeroRun run, GameObject prefab)
    {
        owner = run;
        var container = new GameObject("THOIFNet-CampSpawn");
        container.SetActive(false);
        try
        {
            var root = Object.Instantiate(prefab, container.transform);
            var player = root.GetComponentInChildren<Player>(true);
            Guest = ActorContexts.Register(player, 2);
            Guest.Data = movementSave!.Slot.Data;
            ActorFields.ApplyPlayer(Guest.State); // Preserve this machine's focus and input delegates.
            player.transform.position = position;
            using (Guest.Enter()) root.transform.SetParent(null, true);
        }
        finally { Object.Destroy(container); }
    }

    // The native guest skips IntermissionManager.OnPreload. Supply its camp
    // flag only in P2's scope and restore the current trade or lobby bindings.
    internal static void Bind()
    {
        var battle = BaseSingleTon<BattleManager>.Instance;
        previousBattle = (battle.IsIntermission, battle.QTimes, battle.ETimes);
        previous = owner!.BoundSave;
        previousPlayer = Player.Data;
        movementSave!.Bind(BaseSingleTon<SaveManager>.Instance);
        Player.Data = movementSave.Slot.Data;
        battle.IsIntermission = true;
    }

    internal static void RestoreBindings()
    {
        var battle = BaseSingleTon<BattleManager>.Instance;
        (battle.IsIntermission, battle.QTimes, battle.ETimes) = previousBattle;
        previous!.Bind(BaseSingleTon<SaveManager>.Instance);
        Player.Data = previousPlayer!;
        previous = null;
        previousPlayer = null;
    }

    internal static void Started(CoopActor actor)
    {
        var player = actor.Player;
        Player.PlayerCantOprate = player.CantOparate = player.StaticTime = 0;
        Player.InTheInteraction = Player.IsPerformancing = false;
        Player.CanOpenPause = false; // CoopGuestPause owns the local Start edge.
        HeroCamp.ConfigurePlayerOnSpawn(player, position);
        Player.StateDic[State.Normal].OnEnter();
        HeroDualCombatBridge.PlaceArenaPlayer(player, position);
        // Match PlayerShoot.FZCX for unequipped props. In camp no shot would
        // otherwise update their prefab defaults, even after a quick shop visit.
        if (player.MonsterKasa && player.Kasa < 1) player.MonsterKasa.SetActive(false);
        if (player.GDFJGo && player.GDFJ < 1) player.GDFJGo.SetActive(false);
        resetShootPose = true;
        renderer = Player.Spine.Anim.GetComponent<Renderer>();
        PlayerMarkers.Bind(2, Player.Spine.Anim);
        actor.Ready = true;
        GameInput.RefreshMovement();
    }

    // Let the host replica take over for cutscenes, shops and the compass.
    // Keep registration until Unity has run OnDestroy on an actual scene exit.
    internal static void Suspend()
    {
        if (Guest == null || suspended) return;
        if (Guest.Root)
        {
            using (Guest.Enter())
            {
                // OnDestroy clears Player.Instance before the parent and
                // the old state dictionary have necessarily been retired.
                if (Guest.Ready && Guest.CanSample && Guest.Player == Player.Instance && Player.Rigidbody2D &&
                    Player.StateDic.TryGetValue(State.Static, out var idle) && idle) idle.OnEnter();
                Guest.Root.SetActive(false);
            }
        }
        suspended = true;
        Guest.Ready = false;
        NetworkSession.Instance?.World.ShowCampReplica();
        ClearHistory();
    }

    internal static void Failed(Exception error)
    {
        failed = true;
        Suspend();
        Plugin.Log.LogWarning("HERO using host camp replica after local P2 initialization failed: " + error);
    }

    private static void ClearDrift()
    {
        correction = previousError = Vector2.zero;
        driftSince = 0;
    }

    private static void ClearHistory()
    {
        Array.Clear(history, 0, history.Length);
        applied = Vector2.zero;
        ClearDrift();
    }

    internal static void Reset()
    {
        if (movementSave != null) Object.Destroy(movementSave.Slot.Data);
        Guest = null;
        owner = null;
        renderer = null;
        movementSave = previous = null;
        previousPlayer = null;
        failed = suspended = movable = resetShootPose = false;
        lastState = float.NegativeInfinity;
        ClearHistory();
    }

#if THOIFNET_TEST
    internal static System.Collections.IEnumerator VerifyLocalMovement(NetworkSession room)
    {
        if (room.Pair is not { LocalDualCombat:true, PeerDualCombat:true }) yield break;
        string key = "dualCamp" + room.Epoch;
        if (!room.Host)
        {
            yield return HeroCampTest.Wait("local camp P2", () => Visible && Player.CurrentState.State == State.Normal, 15);
            HeroCampTest.Check(ActorContexts.Actors.Count == 1 && Guest == ActorContexts.Primary &&
                Guest!.Player == Player.Instance && Guest.Data != CoopSession.RequireHeroFlow().Personal(2),
                "native P2 has a private camp save");
        }
        var actor = room.Host ? ActorContexts.Actors[1] : Guest!;
        float start = actor.Player.transform.position.x;
        bool Moved() => Mathf.Abs(actor.Player.transform.position.x - start) > .65f &&
            Mathf.Abs(actor.Player.PlayerMove.CurrentSpeed) > .1f;
        HeroCampTest.Mark(key + room.Host);
        yield return HeroCampTest.Wait("both camp players playable", () => HeroCampTest.Seen(key + !room.Host), 15);
        if (room.Host)
        {
            yield return HeroCampTest.Wait("P2 shadow moving", Moved, 5);
            HeroCampTest.Mark(key + "moving");
        }
        else
        {
            var focus = InputMgr.m_Focus;
            var window = HarmonyLib.AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
            var before = window.GetValue(null);
            try
            {
                InputMgr.m_Focus = true;
                window.SetValue(null, true);
                var walls = HeroCamp.Walls;
                bool right = start <= (walls.z + walls.w) * .5f;
                HeroCampTest.Input = new GameInput { MouseAim=true, Left=right ? 0 : 1, Right=right ? 1 : 0 };
                using (actor.Enter()) GameInput.Apply(HeroCampTest.Input);
                yield return HeroCampTest.Wait("native P2 walking", () => Visible && Moved(), 5);
                yield return HeroCampTest.Wait("host saw native walk", () => HeroCampTest.Seen(key + "moving"), 5);
            }
            finally
            {
                HeroCampTest.Input = default;
                using (actor.Enter()) GameInput.Apply(new GameInput { MouseAim=true });
                InputMgr.m_Focus = focus;
                window.SetValue(null, before);
            }
        }
        yield return HeroCampTest.Wait("P2 stopped", () => Mathf.Abs(actor.Player.PlayerMove.CurrentSpeed) < .05f &&
            actor.Input.Left == 0 && actor.Input.Right == 0, 5);
        float end = actor.Player.transform.position.x;
        HeroCampTest.Check(Mathf.Abs(end - start) > .65f && (room.Host || Visible), "P2 moved then stopped");
        HeroPhase6ObsTest.Record("dualCampMovement", new { room.Host, start, end, actor.Player.PlayerMove.CurrentSpeed, Visible });
        HeroCampTest.Mark(key + "done" + room.Host);
        yield return HeroCampTest.Wait("both P2 bodies stopped", () => HeroCampTest.Seen(key + "done" + !room.Host), 5);
        if (!room.Host)
        {
            float stoppedAt = Time.realtimeSinceStartup;
            yield return HeroCampTest.Wait("acknowledged P2 stop", () => Visible && lastState > stoppedAt + .12f &&
                Mathf.Abs(position.x - Player.Rigidbody2D.position.x) <= .08f && correction.sqrMagnitude < .01f, 4);
            HeroPhase6ObsTest.Record("dualCampStop", new { host = position.x, guest = Player.Rigidbody2D.position.x,
                seconds = Time.realtimeSinceStartup - stoppedAt, Player.IsGround });
            HeroCampTest.Mark(key + "settled");
        }
        else yield return HeroCampTest.Wait("guest acknowledged P2 stop", () => HeroCampTest.Seen(key + "settled"), 6);
    }
#endif
}
