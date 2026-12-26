#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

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
