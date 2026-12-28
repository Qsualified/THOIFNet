#if THOIFNET_TEST
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

// Aggregate once per stage. CameraFollow is the unshaken root, Camera.main
// includes the native hit/phase shake and is also used for visibility checks.
internal static class HeroCameraObservationTest
{
    private sealed class StageMetrics
    {
        public int Frames, PersonalFrames, LostFocus, NativeShotFrames, ZoomCueFrames, FrozenFrames;
        public int NextingFrames, NextingWithoutFocus, LockedWithoutFocus, EndingFrames;
        public int PlayerSamples, PlayerOutside, BossOutside, HandoffFrames, OutsideDuringHandoff;
        public float MaxHandoffPan, MaxActivePan, MaxActiveZoomStep;
        public float MaxPan, MaxZoomStep, MaxShake, MaxPersonalPan, MaxBossStep;
        public float MaxTransitionPan, MaxFocusSwitchPan, MaxFrameMs, MaxPersonalZoomStep;
    }

    private static readonly SortedDictionary<int, StageMetrics> stages = new();
    private static bool active, previousPersonal, guestEnding;
    private static int previousFrame, previousStage;
    private static float previousSize;
    private static Vector2 previousPosition, previousBoss;

    internal static void Begin()
    {
        stages.Clear();
        previousFrame = -1;
        previousStage = 0;
        guestEnding = false;
        active = true;
    }

    internal static void Sample(WorldReplication world, bool handoff = false)
    {
        if (!active || Time.frameCount == previousFrame || !CoopCamera.InCombat) return;
        var camera = Camera.main;
        var follow = CameraFollow.Instance;
        if (!camera || !follow) return;

        bool host = CoopSession.Host;
        var boss = host ? Boss.Instance : null;
        int stage = boss ? boss!.CurrentStageIndex + 1 : world.BossStage;
        if (stage <= 0) stage = previousStage;
        if (!stages.TryGetValue(stage, out var stats)) stages.Add(stage, stats = new StageMetrics());

        bool personal = world.LocalBossCenter.HasValue;
        bool frozen = EncounterFlow.Frozen;
        bool shot = host && CoopCamera.ScriptedShot(follow);
        // The final timer may expire with positive HP. HUD phase 3 comes
        // from the host's Boss.Nexting and remains useful for guest samples.
        if (!host && !personal && stage > 0 && stage == world.BossStageCount && world.Hud.Phase == 3)
            guestEnding = true;
        bool ending = host ? boss && boss!.Die : guestEnding;
        bool nexting = !ending && (host ? boss && boss!.Nexting : world.Hud.Phase == 3);
        Vector2 position = follow.transform.position;
        float size = camera.orthographicSize;
        stats.Frames++;
        if (personal) stats.PersonalFrames++;
        if (handoff && personal) stats.HandoffFrames++;
        if (ending) stats.EndingFrames++;
        if (shot) stats.NativeShotFrames++;
        else if (host && follow.Performance) stats.ZoomCueFrames++;
        if (nexting) stats.NextingFrames++;
        if (nexting && !personal && !shot) stats.NextingWithoutFocus++;
        if (frozen) stats.FrozenFrames++;
        if (frozen && !personal && !shot && !ending) stats.LockedWithoutFocus++;
        stats.MaxShake = Mathf.Max(stats.MaxShake, Vector2.Distance(camera.transform.position, position));
        stats.MaxFrameMs = Mathf.Max(stats.MaxFrameMs, Time.unscaledDeltaTime * 1000);

        if (previousFrame == Time.frameCount - 1)
        {
            float pan = Vector2.Distance(previousPosition, position);
            float zoom = Mathf.Abs(previousSize - size);
            stats.MaxPan = Mathf.Max(stats.MaxPan, pan);
            stats.MaxZoomStep = Mathf.Max(stats.MaxZoomStep, zoom);
            if (handoff && personal) stats.MaxHandoffPan = Mathf.Max(stats.MaxHandoffPan, pan);
            if (personal && previousPersonal)
            {
                if (!handoff)
                {
                    stats.MaxActivePan = Mathf.Max(stats.MaxActivePan, pan);
                    stats.MaxActiveZoomStep = Mathf.Max(stats.MaxActiveZoomStep, zoom);
                }
                stats.MaxPersonalPan = Mathf.Max(stats.MaxPersonalPan, pan);
                stats.MaxPersonalZoomStep = Mathf.Max(stats.MaxPersonalZoomStep, zoom);
                stats.MaxBossStep = Mathf.Max(stats.MaxBossStep,
                    Vector2.Distance(previousBoss, world.LocalBossCenter.GetValueOrDefault()));
            }
            if (previousPersonal && !personal) stats.LostFocus++;
            if (previousPersonal != personal) stats.MaxFocusSwitchPan = Mathf.Max(stats.MaxFocusSwitchPan, pan);
            if (nexting || frozen || stage != previousStage) stats.MaxTransitionPan = Mathf.Max(stats.MaxTransitionPan, pan);
        }
        if (world.LocalBossCenter is Vector2 center)
        {
            if (Outside(camera, center)) stats.BossOutside++;
            if (ActorContexts.Primary is { Dead: false } actor && actor.Player && actor.Id == (host ? 1 : 2))
            {
                stats.PlayerSamples++;
                if (Outside(camera, CoopCamera.FollowPosition(actor.Player)))
                {
                    stats.PlayerOutside++;
                    if (handoff) stats.OutsideDuringHandoff++;
                }
            }
            previousBoss = center;
        }
        previousPosition = position;
        previousSize = size;
        previousStage = stage;
        previousPersonal = personal;
        previousFrame = Time.frameCount;
    }

    private static bool Outside(Camera camera, Vector2 point)
    {
        var p = camera.WorldToViewportPoint(point);
        return p.x < 0 || p.x > 1 || p.y < 0 || p.y > 1;
    }

    internal static void End()
    {
        if (!active) return;
        active = false;
        Plugin.Log.LogInfo("206CAM " + JsonConvert.SerializeObject(new { host = CoopSession.Host, stages }));
        stages.Clear();
    }
}
#endif
