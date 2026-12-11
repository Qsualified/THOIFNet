using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using DG.Tweening.Core;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

// Trace the native callback in Steam build 23940636 before THOIFNet wraps it with the actor context.
internal static class AyaSlashTrace
{
    private static readonly Type iterator = AccessTools.Inner(typeof(BossPerformance_Aya), "<Slash>d__83");
    private static readonly FieldInfo owner = AccessTools.Field(iterator, "<>4__this");
    private static readonly FieldInfo skill = AccessTools.Field(iterator, "index");
    private static readonly FieldInfo dash = AccessTools.Field(iterator, "<i>5__2");
    private static readonly FieldInfo move = AccessTools.Field(typeof(BossPerformance_Aya), "m_CurDashClashTween");
    private static readonly Type closure = AccessTools.Inner(typeof(BossPerformance_Aya), "<>c__DisplayClass83_1");
    private static readonly MethodInfo spawn = AccessTools.Method(closure, "<Slash>b__0");
    private static readonly FieldInfo points = AccessTools.Field(closure, "point");

    private sealed class Batch
    {
        public int Frame, Skill, Dash, PointCount, Scheduled;
        public float Speed;
        public string Prefab = "";
        public float[] CastStart = null!, ResumeFrom = null!, Start = null!, Destination = null!, LastPoint = null!, Spacing = null!;
        public float[]? SecondPoint;
        public int? ReplaySeed;
        public double MinDelayMs, MaxDelayMs;
    }

    private static readonly List<Batch> batches = new();
    private static readonly ConditionalWeakTable<object, float[]> castStarts = new();
    private static Vector2 resumeFrom;
    private static float[] currentCastStart = null!;
    private static object? currentDash, lastCallback;
    private static int replaySeed;
    private static bool replayArmed, restoreRandom;
    private static UnityEngine.Random.State previousRandom;

    internal static void Install(Harmony harmony)
    {
        var requestedSeed = Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_AYA_SEED");
        if (requestedSeed != null && Array.IndexOf(Environment.GetCommandLineArgs(), "--thoifnet-hosttest") >= 0)
        {
            replaySeed = int.Parse(requestedSeed);
            replayArmed = true;
            harmony.Patch(AccessTools.Method(typeof(ToolFun), nameof(ToolFun.GetRandomFormV2)),
                prefix: new HarmonyMethod(typeof(AyaSlashTrace), nameof(SeedFirstDash)));
        }
        harmony.Patch(AccessTools.Method(iterator, "MoveNext"),
            prefix: new HarmonyMethod(typeof(AyaSlashTrace), nameof(Enter)),
            postfix: new HarmonyMethod(typeof(AyaSlashTrace), nameof(Exit)));
        harmony.Patch(AccessTools.Method(typeof(PETimer), "AddTimeTask"),
            prefix: new HarmonyMethod(typeof(AyaSlashTrace), nameof(Register)) { priority = Priority.First });
    }

    private static void Enter(object __instance)
    {
        currentDash = __instance;
        resumeFrom = ((BossPerformance_Aya)owner.GetValue(__instance)!).Instance.Trans.position;
        currentCastStart = castStarts.GetValue(__instance, _ => XY(resumeFrom));
    }
    private static void SeedFirstDash(Vector2 __0)
    {
        if (!replayArmed || currentDash == null || __0.x != 4f || __0.y != 7f || (int)dash.GetValue(currentDash)! != 0) return;
        previousRandom = UnityEngine.Random.state;
        UnityEngine.Random.InitState(replaySeed);
        replayArmed = false;
        restoreRandom = true;
    }

    private static void Exit()
    {
        if (restoreRandom)
        {
            UnityEngine.Random.state = previousRandom;
            restoreRandom = false;
        }
        currentDash = null;
        lastCallback = null;
    }

    private static float[] XY(Vector2 value) => new[] { value.x, value.y };

    private static void Register(Action<int> __0, double __1)
    {
        if (currentDash == null || __0.Method != spawn) return;
        if (!ReferenceEquals(lastCallback, __0.Target))
        {
            var performance = (BossPerformance_Aya)owner.GetValue(currentDash)!;
            var index = (int)skill.GetValue(currentDash)!;
            var data = performance.SlashDatas[index];
            var locations = (List<Vector2>)points.GetValue(__0.Target)!;
            var tween = (TweenerCore<Vector3, Vector3, VectorOptions>)move.GetValue(performance)!;
            batches.Add(new Batch {
                Frame = Time.frameCount, Skill = index, Dash = (int)dash.GetValue(currentDash)!,
                Prefab = data.Prefab.name, PointCount = locations.Count, Speed = data.Speed,
                CastStart = currentCastStart, ResumeFrom = XY(resumeFrom), Start = XY(locations[0]), Destination = XY(tween.endValue),
                LastPoint = XY(locations[locations.Count - 1]), Spacing = XY(data.RandomDistanceRange),
                SecondPoint = locations.Count > 1 ? XY(locations[1]) : null,
                ReplaySeed = restoreRandom ? replaySeed : (int?)null, MinDelayMs = __1, MaxDelayMs = __1
            });
            lastCallback = __0.Target;
        }
        var batch = batches[batches.Count - 1];
        batch.Scheduled++;
        batch.MinDelayMs = Math.Min(batch.MinDelayMs, __1);
        batch.MaxDelayMs = Math.Max(batch.MaxDelayMs, __1);
    }

    internal static void Save(string directory) =>
        File.WriteAllText(Path.Combine(directory, "aya-slash-batches.json"), JsonConvert.SerializeObject(batches));
}
