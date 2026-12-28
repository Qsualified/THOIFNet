#if THOIFNET_TEST
using System;

namespace THOIFNet;

// The host advances the stage, but both players must agree on the result and reward.
// In particular, losing the deadline acknowledgement must not turn into a defeat.
internal enum SuikaResult { Aborted, Victory, Defeat }

internal static class SuikaSettlementTest
{
    internal static SuikaResult Expected(string? mode, uint epoch) => (mode, epoch) switch
    {
        ("output-deadline", 1 or 2 or 3) => SuikaResult.Victory,
        ("output-deadline", 4) => SuikaResult.Defeat,
        ("output-items", 1 or 2) => SuikaResult.Victory,
        ("output-items", 3) => SuikaResult.Aborted,
        ("output-repeat", 1) => SuikaResult.Defeat,
        ("output-repeat", 2) => SuikaResult.Victory,
        ("output-repeat", 3) => SuikaResult.Aborted,
        ("output-free", 1 or 2) => SuikaResult.Victory,
        ("output-free", 3 or 4) => SuikaResult.Aborted,
        ("output-trace", 1 or 2) => SuikaResult.Aborted,
        ("output-trace", 3) => SuikaResult.Defeat,
        _ => throw new InvalidOperationException($"Unknown Suika settlement {mode} epoch {epoch}")
    };

    internal static void Check(SuikaResult result, bool host, bool aborted, bool finished,
        bool rewarded, int endEvents, int stages)
    {
        bool win = result == SuikaResult.Victory;
        int expectedStages = host && win ? 1 : 0;
        if (aborted != (result == SuikaResult.Aborted) || finished == aborted || rewarded != win ||
            endEvents != expectedStages || stages != expectedStages)
            throw new InvalidOperationException($"Suika {result} host={host} aborted={aborted} finished={finished} " +
                $"rewarded={rewarded} endEvents={endEvents} stages={stages}");
    }
}
#endif
