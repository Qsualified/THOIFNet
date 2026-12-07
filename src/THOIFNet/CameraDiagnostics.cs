using System.Collections.Generic;
using System.Linq;
using System;
using System.Linq.Expressions;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal static class CameraDiagnostics
{
    private struct Entry
    {
        public uint Round;
        public int Frame,Task,Count;
        public float Time,X,Y,Duration;
    }
    private static readonly Entry[] events=new Entry[256];
    private static int count;
    private static readonly Func<List<CameraShakeMgr.ShakeTask>> tasks=Expression.Lambda<Func<List<CameraShakeMgr.ShakeTask>>>(Expression.Field(null,AccessTools.Field(typeof(CameraShakeMgr),"m_Tasks"))).Compile();
    internal static int TaskCount=>CoopSession.Active && CoopSession.Host?tasks().Count:0;
    internal static float LastHit;
    internal static void Record(CameraShakeMgr.ShakeTask task)
    {
        if(!CoopSession.Active || !CoopSession.Host) return;
        events[count++%events.Length]=new Entry {Round=NetworkSession.Instance!.Epoch,Frame=Time.frameCount,Task=task.UniqueId,Time=Time.realtimeSinceStartup,X=task.StrengthX,Y=task.StrengthY,Duration=task.Time,Count=tasks().Count};
    }
    internal static object Report=>new {LastHit,ShakeEvents=Enumerable.Range(count-System.Math.Min(count,events.Length),System.Math.Min(count,events.Length)).Select(i=>events[i%events.Length]).ToArray()};
}
[HarmonyPatch(typeof(CameraShakeMgr),nameof(CameraShakeMgr.SetVibration))]
internal static class CameraShakeTrace
{
    private static void Postfix(CameraShakeMgr.ShakeTask __result)=>CameraDiagnostics.Record(__result);
}
[HarmonyPatch(typeof(Boss),nameof(Boss.Hit))]
internal static class CameraHitTrace
{
    private static void Prefix(Boss __instance,out float __state)=>__state=__instance.CurHP;
    private static void Postfix(Boss __instance,float __state)
    {
        if(CoopSession.Active && CoopSession.Host && __instance.CurHP<__state) CameraDiagnostics.LastHit=Time.realtimeSinceStartup;
    }
}
