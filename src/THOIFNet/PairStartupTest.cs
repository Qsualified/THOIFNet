using System;
using System.Diagnostics;

namespace THOIFNet;

internal static class PairStartupTest
{
    internal static readonly string? Profile=Environment.GetEnvironmentVariable("THOIFNET_STARTUP_PROFILE");
    private static readonly string? mode=Environment.GetEnvironmentVariable("THOIFNET_STARTUP_SCAN");
    internal static bool Enabled=>Plugin.Isolated && mode!=null;
    internal static bool Synchronous=>Enabled && mode=="sync";
    internal static bool CanPublish=>!Enabled || mode!="stale" || NetworkSession.Instance?.Pair?.Ready==true;
    internal static bool VerifiedStale { get; private set; }
    private static int unityThread;
    private static long started;

    internal static void Begin()
    {
        if(!Enabled) return;
        unityThread=Environment.CurrentManagedThreadId;
        started=Stopwatch.GetTimestamp();
    }

    private static double Elapsed=>(Stopwatch.GetTimestamp()-started)*1000d/Stopwatch.Frequency;

    internal static void Scheduled()
    {
        if(Enabled) Plugin.Log.LogInfo(FormattableString.Invariant($"STARTUP SCAN mode={mode} mainMs={Elapsed:F3} unityThread={unityThread}"));
    }

    internal static void Published((string Notice,string Log,bool Error) result,bool applied,string current)
    {
        if(!Enabled) return;
        int thread=Environment.CurrentManagedThreadId;
        if(thread!=unityThread) throw new InvalidOperationException("Startup notice was published outside Unity's thread");
        if(mode=="stale")
        {
            if(applied || result.Error || result.Notice.Length==0 || current.Length!=0)
                throw new InvalidOperationException("Startup scan did not preserve the reconciled session notice");
            VerifiedStale=true;
        }
        Plugin.Log.LogInfo(FormattableString.Invariant($"STARTUP SCAN result error={result.Error} applied={applied} elapsedMs={Elapsed:F3} thread={thread} notice={result.Notice}"));
    }

    internal static void CheckMenu(string current)
    {
        string expected=Environment.GetEnvironmentVariable("THOIFNET_STARTUP_EXPECT_ERROR")=="1"?
            "勇者配对档需要恢复：" : "上局结算待同组核对";
        if(!current.StartsWith(expected,StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected main menu startup notice: "+current);
        Plugin.Log.LogInfo("STARTUP MENU PASS "+current);
    }
}
