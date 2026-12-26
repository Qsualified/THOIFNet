#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace THOIFNet;

// Phase 6 (§8.9) pre-blocker 1:
// LevelSelected.AAA synchronously calls DataMgr.RealNextLevel -> StartBattleScene
// before P1 and P2 first-battle grants finish. Track the barrier explicitly so
// 2.0 combat assembly and initial payload dispatch never read half-granted state.
internal sealed class HeroFirstGrantBarrier
{
    internal uint Epoch { get; private set; }
    internal bool PendingFirstGrants { get; private set; }
    internal bool HostGrantDone { get; private set; }
    internal bool GuestGrantDone { get; private set; }
    internal int? DeferredBattleLevel { get; private set; }

    internal void BeginFirstBattle(uint epoch)
    {
        Epoch = epoch;
        PendingFirstGrants = true;
        HostGrantDone = false;
        GuestGrantDone = false;
        DeferredBattleLevel = null;
    }

    // Returns true if grants are already settled and battle assembly can proceed immediately;
    // returns false if StartBattleScene arrived synchronously before both grants finished.
    internal bool NoteSceneTransition(int level)
    {
        if (CanAssembleCombatActor) return true;
        DeferredBattleLevel = level;
        return false;
    }

    internal void CompleteHostGrant()
    {
        if (PendingFirstGrants) HostGrantDone = true;
    }

    // Returns true when both grants succeeded and a deferred first-battle transition is now ready.
    internal bool CompleteGuestGrant()
    {
        if (!PendingFirstGrants || !HostGrantDone) return false;
        GuestGrantDone = true;
        PendingFirstGrants = false;
        return DeferredBattleLevel.HasValue;
    }

    internal bool CanAssembleCombatActor => !PendingFirstGrants;

    internal void Reset()
    {
        Epoch = 0;
        PendingFirstGrants = false;
        HostGrantDone = false;
        GuestGrantDone = false;
        DeferredBattleLevel = null;
    }

    // Matches native HoreModeSettings.AA315/AA325 level cap clamp synchronously before snapshot.
    internal static int ClampHeroLevel(int heroLevel, int levelCap, int levelCap1)
    {
        int cap = Math.Min(levelCap, levelCap1);
        return heroLevel >= cap ? cap : heroLevel;
    }
}

// Phase 6 (§8.9) pre-blocker 2:
// Explicit per-player combat facts so Host can compute P2's 7 JieSuan_Temp.Calc items
// and reward selection under single-P1 host architecture without reading P1 static fields.
internal sealed class HeroBattleFacts
{
    internal static HeroBattleFacts? ForOwner(HeroBattleFacts?[] owners, int actorId) =>
        owners[actorId - 1];

    internal int HitTimes { get; set; }
    internal int AllStageNoHit { get; set; }
    internal int AllStageNoKill { get; set; }
    internal int HeroPropAward { get; set; }
    internal bool UsedDreamDiary { get; set; }
    internal int[] DelItemID { get; set; } = Array.Empty<int>();
}

internal readonly struct HeroAwardBinding
{
    private readonly HeroBattleFacts? facts;
    private readonly int? restore;
    private readonly bool writeActor;
    internal readonly int Installed;

    internal HeroAwardBinding(HeroBattleFacts? facts, int? actorAward, int ambient, bool bindOnly)
    {
        this.facts = facts;
        restore = bindOnly ? ambient : null;
        writeActor = facts == null && actorAward.HasValue;
        Installed = facts?.HeroPropAward ?? actorAward ?? ambient;
    }

    internal int Finish(int award, bool success, out int? actorAward)
    {
        if (success && facts != null) facts.HeroPropAward = award;
        actorAward = success && writeActor ? award : null;
        return restore ?? award;
    }
}

internal readonly struct HeroBreakdownInput
{
    internal readonly int AwardRowId;
    internal readonly int LevelAward;
    internal readonly int HitTimesAward;
    internal readonly int NoHitAward;
    internal readonly int NoAttackAward;
    internal readonly int TimeAward;
    internal readonly float HitMinus;
    internal readonly float CoinRate;
    internal readonly float EncounterCoinRate;
    internal readonly int EncounterAward;
    internal readonly float UsedTime;
    internal readonly float InvTime;
    internal readonly float TotalTime;
    internal readonly float MultiplyingPower;

    internal HeroBreakdownInput(
        int awardRowId, int levelAward, int hitTimesAward, int noHitAward, int noAttackAward, int timeAward,
        float hitMinus, float coinRate, float encounterCoinRate, int encounterAward,
        float usedTime, float invTime, float totalTime, float multiplyingPower)
    {
        AwardRowId = awardRowId;
        LevelAward = levelAward;
        HitTimesAward = hitTimesAward;
        NoHitAward = noHitAward;
        NoAttackAward = noAttackAward;
        TimeAward = timeAward;
        HitMinus = hitMinus;
        CoinRate = coinRate;
        EncounterCoinRate = encounterCoinRate;
        EncounterAward = encounterAward;
        UsedTime = usedTime;
        InvTime = invTime;
        TotalTime = totalTime;
        MultiplyingPower = multiplyingPower;
    }
}

// Pure reference mirror of native JieSuan_Temp.Calc + HeroBattleRewards.Complete payout math
// for unit verification of threshold boundaries, id=15, zero/fractional rates, and P1/P2 isolation.
internal static class HeroRewardMath
{
    internal static int[] ComputeBreakdown(in HeroBreakdownInput input, HeroBattleFacts facts)
    {
        var result = new int[7];
        result[0] = (int)(input.LevelAward * input.CoinRate);

        float hitRaw = (1f - facts.HitTimes * input.HitMinus) * input.HitTimesAward * input.CoinRate;
        result[1] = (int)Math.Clamp(hitRaw, 0f, 9999f);

        bool noHit = facts.AllStageNoHit == 1;
        bool noKill = facts.AllStageNoKill == 1;
        result[2] = (noHit && !noKill) ? (int)(input.NoHitAward * input.CoinRate) : 0;
        result[3] = (noHit && noKill) ? (int)(input.NoAttackAward * input.CoinRate) : 0;

        float ratio = input.AwardRowId == 15
            ? (input.UsedTime - 22f) / 380f
            : (input.UsedTime - input.InvTime) / input.TotalTime;
        if (noHit && noKill) ratio = 1f;

        if (ratio < 0.4f) result[4] = (int)(input.TimeAward * input.CoinRate);
        else if (ratio < 0.5f) result[4] = (int)(input.TimeAward * 0.8f * input.CoinRate);
        else if (ratio < 0.6f) result[4] = (int)(input.TimeAward * 0.6f * input.CoinRate);
        else if (ratio < 0.7f) result[4] = (int)(input.TimeAward * 0.4f * input.CoinRate);
        else if (ratio < 0.8f) result[4] = (int)(input.TimeAward * 0.2f * input.CoinRate);
        else result[4] = 0;

        result[5] = (int)(facts.HeroPropAward * input.CoinRate);
        result[6] = (int)(input.EncounterAward * input.CoinRate * input.EncounterCoinRate);
        return result;
    }

    internal static (int TotalDisplay, int WalletDelta, int CoinTotalDelta) ComputeWalletPayout(
        int[] breakdown, float multiplyingPower, float coinRate)
    {
        int amount = (int)(breakdown.Sum() * multiplyingPower);
        if (coinRate <= 0f) return (amount, 0, 0);
        int rawIncrement = (int)(amount / coinRate);
        if (rawIncrement <= 0) return (amount, 0, 0);
        // Native HoreModeSettings.CoinInner setter multiplies positive increments by coinRate again.
        int applied = (int)(rawIncrement * coinRate);
        return (amount, applied, applied);
    }
}

// Phase 6 (§8.9) pre-blocker 3:
// Prevent merging one player's live/new battle state with the other player's pre-battle/old state
// when disconnecting or during partial post-battle handover under 2.0 dual-client execution.
internal enum HeroCaptureDecision { Block, Skip, Write }

internal sealed class HeroPairBoundary
{
    internal bool Diverged { get; private set; }
    internal string ActiveAttempt { get; private set; } = "";
    internal bool P1Submitted { get; private set; }
    internal bool P2Submitted { get; private set; }

    internal bool BothSubmitted => P1Submitted && P2Submitted;

    // While diverged, frame-loop auto CaptureHero must not persist partially updated Personal(1/2).
    internal bool AllowAutoCapture => !Diverged;

    internal void BeginDualClientBattle(string attempt)
    {
        if (string.IsNullOrEmpty(attempt)) throw new ArgumentException("Attempt id required", nameof(attempt));
        Diverged = true;
        ActiveAttempt = attempt;
        P1Submitted = false;
        P2Submitted = false;
    }

    internal bool RecordPeerResult(int actorId, string attempt)
    {
        if (!Diverged || attempt != ActiveAttempt) return false;
        if (actorId == 1) P1Submitted = true;
        else if (actorId == 2) P2Submitted = true;
        else return false;
        return BothSubmitted;
    }

    internal void ClearPeerResult(int actorId)
    {
        if (actorId == 2 && Diverged && !P1Submitted) P2Submitted = false;
    }

    // Only a retry or non-victory decision copying committed scores can skip live results.
    internal bool AllowExplicitCapture(bool atomicHandover, bool preserveScores = false) =>
        !Diverged || (atomicHandover && (BothSubmitted || preserveScores));

    internal static bool CaptureSucceeded(HeroCaptureDecision decision) =>
        decision is HeroCaptureDecision.Write or HeroCaptureDecision.Skip;

    internal HeroCaptureDecision DecideCapture(SettlementBasis? open, bool atomic, bool host, bool passive, bool preserveScores = false)
    {
        if (!AllowExplicitCapture(atomic, preserveScores)) return HeroCaptureDecision.Block;
        if (host && open != null && open.Ending == null) return HeroCaptureDecision.Write;
        // Guest native saves and completed-run camp returns need no host checkpoint.
        return !atomic && (passive || !host) ? HeroCaptureDecision.Skip : HeroCaptureDecision.Block;
    }

    // On disconnect or unfinished handover while diverged, QueueClose MUST NOT call Capture(run);
    // Store.Finish must settle from the last committed synchronized SettlementBasis instead.
    internal bool ShouldCaptureOnClose() => !Diverged;

    internal void MarkSynchronized()
    {
        Diverged = false;
        ActiveAttempt = "";
        P1Submitted = false;
        P2Submitted = false;
    }

    internal void Reset() => MarkSynchronized();
}
