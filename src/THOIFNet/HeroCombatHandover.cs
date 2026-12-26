#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;

namespace THOIFNet;

internal enum HeroFallbackReason
{
    None, Disabled, HiddenReisen, ExtraEncounter, UnverifiedRoute, UnverifiedEncounter,
    UnverifiedLifelineOrLoadout, PendingFirstGrants
}

internal static class HeroCombatModeGate
{
    // PlayerJG beams and host-owned supply drops do not emit peer shots.
    // Dream Diary can draw either effect after departure.
    internal static bool RequiresHostSimulation(int weapon, int q, int e)
    {
        static bool UnsupportedSpell(int id) => id is 2 or 16 or 10 or 25 or 13 or 23;
        return weapon == 103 || UnsupportedSpell(q) || UnsupportedSpell(e);
    }

    internal static HashSet<(int Level, int Task, int Award, int Encounter)> DefaultRoutes() => new()
    {
        (5001, 10000, 1, -1),
        (5002, 10001, 2, -1)
    };

    internal static HeroFallbackReason Evaluate(int levelId, int taskId, int awardIndex, int curData3,
        bool isFirstBattle, bool firstGrantsReady, bool hostDualClientEnabled, bool peerDualClientEnabled,
        ISet<(int Level, int Task, int Award, int Encounter)> verifiedFullEncounters,
        bool hasUnverifiedEncounter, bool hasUnverifiedLifelineOrLoadout)
    {
        if (!hostDualClientEnabled || !peerDualClientEnabled) return HeroFallbackReason.Disabled;
        if (levelId == 5202) return HeroFallbackReason.HiddenReisen;
        if (isFirstBattle && !firstGrantsReady) return HeroFallbackReason.PendingFirstGrants;
        if (hasUnverifiedEncounter) return HeroFallbackReason.UnverifiedEncounter;
        if (hasUnverifiedLifelineOrLoadout) return HeroFallbackReason.UnverifiedLifelineOrLoadout;
        if (curData3 < -1 || !verifiedFullEncounters.Contains((levelId, taskId, awardIndex, curData3)))
            return curData3 != -1 ? HeroFallbackReason.ExtraEncounter : HeroFallbackReason.UnverifiedRoute;
        return HeroFallbackReason.None;
    }
}

internal struct HeroPropRecord
{
    internal int Id, UniqueId, Times, Times1, MaxTimes;
}

internal sealed class HeroCombatInitPayload
{
    internal uint Epoch;
    internal Guid Attempt;
    internal int PairRevision, Level, TaskId, AwardIndex, CurData3;
    internal float Hp, HeroExp;
    internal int SnowflakeFragment, HeroLevel, CoinInner, CoinTotal, UniqueIdIndex;
    internal int HeroHpCap, HeroLevelCap, HeroLevelCap1;
    internal HeroPropRecord[] Knapsack = Array.Empty<HeroPropRecord>();
    // Native starting equipment may exist outside CurKnapsack.
    internal HeroPropRecord[] StartingSlots = Array.Empty<HeroPropRecord>();
    internal int[] SpellCardUniqueIds = Array.Empty<int>();
    internal int[] CurEquipPropUniqueIds = new int[4];
    internal int[] CurEquipSpellUniqueIds = new int[4];
    internal int[] CurseUniqueIds = Array.Empty<int>();
    internal int[] HotIds = Array.Empty<int>();
    internal int[] AromaIds = Array.Empty<int>();
    internal int[] HotPropIds = Array.Empty<int>();
    internal int[] LockedAromaIds = Array.Empty<int>();
    internal bool HealingDisabled, MinimumLevelThree;
    internal float CoinRate = 1, FreeSpellChance;
    internal int StageDeaths;
    internal bool LifelineAvailable;
}

internal enum HeroRetryPhase { Idle, StoppingOldRound, RestoringSnapshots, AwaitingGuestReady, Active, Terminal }
internal enum HeroRetryCause { Voluntary, ForcedFailure, TeamDown }
internal enum HeroRetryDecision { Rejected, Accepted, AlreadyPending }
internal enum HeroCombatMode { Legacy, DualClient }

internal sealed class HeroRetryCoordinator
{
    private byte[]? original;
    private (uint Epoch, Guid Attempt) current;
    private (uint Epoch, Guid Attempt)? pending;
    internal HeroRetryPhase Phase { get; private set; }
    internal HeroCombatMode Mode { get; private set; }

    internal static bool CanRetry(int retries, int level) => retries > 0 || retries == 0 && level == 5202;

    internal bool GuestReady(uint epoch, Guid attempt) =>
        Mode == HeroCombatMode.DualClient && Phase == HeroRetryPhase.Active && current == (epoch, attempt);

    internal void Reset()
    {
        original = null;
        current = default;
        pending = null;
        Mode = HeroCombatMode.Legacy;
        Phase = HeroRetryPhase.Idle;
    }

    internal void Terminal()
    {
        Reset();
        Phase = HeroRetryPhase.Terminal;
    }

    internal bool Begin(uint epoch, Guid attempt, HeroCombatInitPayload? initial)
    {
        if (Phase != HeroRetryPhase.Idle || attempt == Guid.Empty ||
            initial != null && (initial.Epoch != epoch || initial.Attempt != attempt)) return false;
        // Keep private wire bytes so neither native inventory mutations nor a restored copy can alias the original.
        original = initial == null ? null : HeroCombatInitCodec.Encode(initial);
        current = (epoch, attempt);
        Mode = initial == null ? HeroCombatMode.Legacy : HeroCombatMode.DualClient;
        Phase = initial == null ? HeroRetryPhase.Active : HeroRetryPhase.AwaitingGuestReady;
        return true;
    }

    internal HeroRetryDecision Request(uint epoch, Guid attempt, HeroRetryCause cause, bool paused,
        int frame, int teamDownFrame, int retries, int level)
    {
        if (pending == (epoch, attempt)) return HeroRetryDecision.AlreadyPending;
        if (Phase != HeroRetryPhase.Active || current != (epoch, attempt) || paused ||
            frame == teamDownFrame || !CanRetry(retries, level) ||
            cause is not (HeroRetryCause.Voluntary or HeroRetryCause.ForcedFailure or HeroRetryCause.TeamDown))
            return HeroRetryDecision.Rejected;
        pending = current;
        Phase = HeroRetryPhase.StoppingOldRound;
        return HeroRetryDecision.Accepted;
    }

    internal bool Restore(uint epoch)
    {
        if (Phase != HeroRetryPhase.StoppingOldRound || epoch != current.Epoch + 1) return false;
        Phase = HeroRetryPhase.RestoringSnapshots;
        return true;
    }

    internal bool Restart(uint epoch, Guid attempt, int revision, out HeroCombatInitPayload? payload)
    {
        payload = null;
        if (Phase != HeroRetryPhase.RestoringSnapshots || epoch != current.Epoch + 1 ||
            attempt == Guid.Empty || attempt == current.Attempt) return false;
        current = (epoch, attempt);
        pending = null;
        if (original != null)
        {
            payload = HeroCombatInitCodec.Decode(original);
            payload.Epoch = epoch;
            payload.Attempt = attempt;
            payload.PairRevision = revision;
            Phase = HeroRetryPhase.AwaitingGuestReady;
        }
        else
        {
            Phase = HeroRetryPhase.Active;
        }
        return true;
    }

    internal bool Ready(uint epoch, Guid attempt)
    {
        if (Phase != HeroRetryPhase.AwaitingGuestReady || current != (epoch, attempt)) return false;
        pending = null;
        Phase = HeroRetryPhase.Active;
        return true;
    }
}

internal enum GuestCombatState { None, InitApplied, LocalP2Prepared, Fighting, ResultSent }

internal sealed class HeroDualLifeState
{
    internal bool HostDead { get; private set; }
    internal bool GuestDead { get; private set; }
    internal bool TeamDown => HostDead && GuestDead;

    internal void RecordDeath(bool host)
    {
        if (host) HostDead = true;
        else GuestDead = true;
    }

    internal void Revive(bool host)
    {
        if (TeamDown) return;
        if (host) HostDead = false;
        else GuestDead = false;
    }

    // A local lifeline can finish before the host timer. Matching alive poses
    // and a newer reliable revive both retire the old death without undoing a wipe.
    internal void ObserveGuestAlive() => Revive(host:false);

    internal bool AdoptGuestRevive(ref uint current, uint next)
    {
        if (TeamDown || current == 0 || next == 0 || next != current + 1) return false;
        current = next;
        ObserveGuestAlive();
        return true;
    }

    internal void Reset() => HostDead = GuestDead = false;

    internal static int ExpectedHostActorCount(bool dualActive, int level) =>
        dualActive && level >= 0 ? 1 : 2;

    internal static bool SuppressNativeEnemy(bool host, bool dualActive, bool battleScene) =>
        !host && dualActive && battleScene;

    internal static bool BossHudOnly(bool host, bool dualActive, int level) =>
        !host && dualActive && level >= 0;

    internal static bool AllowGuestCleanup(bool localP2, string method) =>
        localP2 && method is "OnDestroy" or "OnDisable" or "OnRemove" or "StopShoot" or "OnRecycle";

    internal static bool GuestLocalSimulationAllowed(bool dualActive, int level, GuestCombatState state) =>
        dualActive && level >= 0 && state is GuestCombatState.InitApplied or
            GuestCombatState.LocalP2Prepared or GuestCombatState.Fighting;
}

internal sealed class HeroGuestCombatGate
{
    private uint epoch;
    private Guid attempt;
    internal GuestCombatState State { get; private set; }
    internal bool Waiting { get; private set; }

    internal void Reset()
    {
        epoch = 0;
        attempt = Guid.Empty;
        Waiting = false;
        State = GuestCombatState.None;
    }

    internal bool Retry(uint next)
    {
        if (State == GuestCombatState.None || next != epoch + 1) return false;
        epoch = next;
        Waiting = true;
        State = GuestCombatState.None;
        return true;
    }

    internal bool CanApply(uint incoming, Guid id) => State == GuestCombatState.None &&
        id != Guid.Empty && (!Waiting || incoming == epoch && id != attempt);

    internal bool Apply(uint incoming, Guid id)
    {
        if (!CanApply(incoming, id)) return false;
        epoch = incoming;
        attempt = id;
        Waiting = false;
        State = GuestCombatState.InitApplied;
        return true;
    }

    // A provisional death keeps Fighting so outstanding XP can still arrive.
    // The final victory report closes the actor even if it is still down.
    internal bool ResumeGuestLife(uint incoming, Guid id, HeroDualLifeState life, ref uint current, uint next)
    {
        return incoming == epoch && id == attempt && !Waiting && State == GuestCombatState.Fighting &&
            life.AdoptGuestRevive(ref current, next);
    }

    internal bool Advance(uint incoming, Guid id, GuestCombatState next)
    {
        if (incoming != epoch || id != attempt || State == GuestCombatState.None ||
            State == GuestCombatState.ResultSent || (int)next != (int)State + 1) return false;
        State = next;
        return true;
    }
}

internal static class HeroPacketFields
{
    internal const int MaxItems = 1024;

    internal static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid Hero combat payload");
    }

    internal static void ValidateVitals(Guid attempt, float hp, int fragment, int level, float exp)
    {
        Require(attempt != Guid.Empty && float.IsFinite(hp) && hp >= 0 && fragment >= 0 &&
            level >= 0 && float.IsFinite(exp) && exp >= 0);
    }

    internal static bool ReadFlag(BinaryReader reader)
    {
        byte value = reader.ReadByte();
        Require(value <= 1);
        return value == 1;
    }

    internal static void WriteIds(BinaryWriter writer, int[] values)
    {
        Require(values.Length <= MaxItems);
        writer.Write((ushort)values.Length);
        foreach (int value in values) writer.Write(value);
    }

    internal static int[] ReadIds(BinaryReader reader)
    {
        int count = reader.ReadUInt16();
        Require(count <= MaxItems);
        var values = new int[count];
        for (int i = 0; i < count; i++) values[i] = reader.ReadInt32();
        return values;
    }

    internal static T Decode<T>(byte[] bytes, Func<BinaryReader,T> read)
    {
        Require(bytes.Length >= 20 && bytes.Length <= HeroChunkAssembler.MaxBytes);
        using var reader = new BinaryReader(new MemoryStream(bytes, false));
        try
        {
            var result = read(reader);
            Require(reader.BaseStream.Position == bytes.Length);
            return result;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated Hero combat payload", ex);
        }
    }
}

internal static class HeroCombatInitCodec
{
    private static void Validate(HeroCombatInitPayload p)
    {
        HeroPacketFields.ValidateVitals(p.Attempt, p.Hp, p.SnowflakeFragment, p.HeroLevel, p.HeroExp);
        // Match the pose level bound and reject snapshots the native setter would truncate.
        HeroPacketFields.Require(p.HeroHpCap is > 0 and <= 100 && p.Hp <= p.HeroHpCap &&
            p.HeroLevelCap is >= 0 and <= 100 && p.HeroLevelCap1 is >= 0 and <= 100 &&
            p.HeroLevel <= Math.Min(p.HeroLevelCap, p.HeroLevelCap1));
        HeroPacketFields.Require(p.PairRevision >= 0 && p.Level >= 0 && p.TaskId >= 0 && p.AwardIndex >= 0 &&
            p.CurData3 >= -1 && p.CoinInner >= 0 && p.CoinTotal >= 0 && p.UniqueIdIndex >= 0 &&
            p.Knapsack.Length <= HeroPacketFields.MaxItems && p.StartingSlots.Length <= 8 &&
            p.CurEquipPropUniqueIds.Length == 4 && p.CurEquipSpellUniqueIds.Length == 4);
        var items = new Dictionary<int,int>();
        foreach (var prop in p.Knapsack.Concat(p.StartingSlots))
            HeroPacketFields.Require(prop.Id >= 0 && prop.UniqueId > 0 && items.TryAdd(prop.UniqueId, prop.Id));
        foreach (var prop in p.StartingSlots)
            HeroPacketFields.Require(p.CurEquipPropUniqueIds.Contains(prop.UniqueId) ||
                p.CurEquipSpellUniqueIds.Contains(prop.UniqueId));
        foreach (var ids in new[] { p.SpellCardUniqueIds, p.CurEquipPropUniqueIds, p.CurEquipSpellUniqueIds, p.CurseUniqueIds })
            HeroPacketFields.Require(ids.Length <= HeroPacketFields.MaxItems &&
                ids.All(id => id == -1 || id == 0 || items.ContainsKey(id)));
        var spells = p.CurEquipSpellUniqueIds;
        if (items.GetValueOrDefault(spells[0]) == 28 || items.GetValueOrDefault(spells[1]) == 28)
            HeroPacketFields.Require(spells[0] == spells[1]);
        HeroPacketFields.Require(p.HotIds.Length <= HeroPacketFields.MaxItems && p.AromaIds.Length <= HeroPacketFields.MaxItems &&
            p.HotIds.All(id => id >= 0) && p.AromaIds.All(id => id >= 0));
        HeroPacketFields.Require(p.HotPropIds.Length <= HeroPacketFields.MaxItems && p.HotPropIds.All(id => id >= -1) &&
            p.LockedAromaIds.Length <= HeroPacketFields.MaxItems && p.LockedAromaIds.All(id => id >= 0) &&
            p.CoinRate is >= 0 and <= 1000 && p.FreeSpellChance is >= 0 and <= 1000 &&
            p.StageDeaths is >= 0 and <= HeroPacketFields.MaxItems);
    }

    private static void WriteProps(BinaryWriter writer, HeroPropRecord[] props)
    {
        writer.Write((ushort)props.Length);
        foreach (var prop in props)
        {
            writer.Write(prop.Id);
            writer.Write(prop.UniqueId);
            writer.Write(prop.Times);
            writer.Write(prop.Times1);
            writer.Write(prop.MaxTimes);
        }
    }

    private static HeroPropRecord[] ReadProps(BinaryReader reader)
    {
        int count = reader.ReadUInt16();
        HeroPacketFields.Require(count <= HeroPacketFields.MaxItems);
        var props = new HeroPropRecord[count];
        for (int i = 0; i < count; i++)
            props[i] = new HeroPropRecord {
                Id = reader.ReadInt32(), UniqueId = reader.ReadInt32(), Times = reader.ReadInt32(),
                Times1 = reader.ReadInt32(), MaxTimes = reader.ReadInt32()
            };
        return props;
    }

    internal static byte[] Encode(HeroCombatInitPayload p)
    {
        Validate(p);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(p.Epoch);
        writer.Write(p.Attempt.ToByteArray());
        writer.Write(p.PairRevision);
        writer.Write(p.Level);
        writer.Write(p.TaskId);
        writer.Write(p.AwardIndex);
        writer.Write(p.CurData3);
        writer.Write(p.Hp);
        writer.Write(p.SnowflakeFragment);
        writer.Write(p.HeroLevel);
        writer.Write(p.HeroExp);
        writer.Write(p.CoinInner);
        writer.Write(p.CoinTotal);
        writer.Write(p.UniqueIdIndex);
        WriteProps(writer, p.Knapsack);
        WriteProps(writer, p.StartingSlots);
        HeroPacketFields.WriteIds(writer, p.SpellCardUniqueIds);
        HeroPacketFields.WriteIds(writer, p.CurEquipPropUniqueIds);
        HeroPacketFields.WriteIds(writer, p.CurEquipSpellUniqueIds);
        HeroPacketFields.WriteIds(writer, p.CurseUniqueIds);
        HeroPacketFields.WriteIds(writer, p.HotIds);
        HeroPacketFields.WriteIds(writer, p.AromaIds);
        writer.Write(p.LifelineAvailable);
        HeroPacketFields.WriteIds(writer, p.HotPropIds);
        HeroPacketFields.WriteIds(writer, p.LockedAromaIds);
        writer.Write(p.HealingDisabled);
        writer.Write(p.MinimumLevelThree);
        writer.Write(p.CoinRate);
        writer.Write(p.FreeSpellChance);
        writer.Write(p.StageDeaths);
        writer.Write(p.HeroHpCap);
        writer.Write(p.HeroLevelCap);
        writer.Write(p.HeroLevelCap1);
        return stream.ToArray();
    }

    internal static HeroCombatInitPayload Decode(byte[] bytes) => HeroPacketFields.Decode(bytes, reader =>
    {
        var p = new HeroCombatInitPayload {
            Epoch = reader.ReadUInt32(), Attempt = new Guid(reader.ReadBytes(16)),
            PairRevision = reader.ReadInt32(), Level = reader.ReadInt32(), TaskId = reader.ReadInt32(),
            AwardIndex = reader.ReadInt32(), CurData3 = reader.ReadInt32(), Hp = reader.ReadSingle(),
            SnowflakeFragment = reader.ReadInt32(), HeroLevel = reader.ReadInt32(), HeroExp = reader.ReadSingle(),
            CoinInner = reader.ReadInt32(), CoinTotal = reader.ReadInt32(), UniqueIdIndex = reader.ReadInt32(),
            Knapsack = ReadProps(reader), StartingSlots = ReadProps(reader),
            SpellCardUniqueIds = HeroPacketFields.ReadIds(reader), CurEquipPropUniqueIds = HeroPacketFields.ReadIds(reader),
            CurEquipSpellUniqueIds = HeroPacketFields.ReadIds(reader), CurseUniqueIds = HeroPacketFields.ReadIds(reader),
            HotIds = HeroPacketFields.ReadIds(reader), AromaIds = HeroPacketFields.ReadIds(reader),
            LifelineAvailable = HeroPacketFields.ReadFlag(reader),
            HotPropIds = HeroPacketFields.ReadIds(reader), LockedAromaIds = HeroPacketFields.ReadIds(reader),
            HealingDisabled = HeroPacketFields.ReadFlag(reader), MinimumLevelThree = HeroPacketFields.ReadFlag(reader),
            CoinRate = reader.ReadSingle(), FreeSpellChance = reader.ReadSingle(), StageDeaths = reader.ReadInt32()
        };
        p.HeroHpCap = reader.ReadInt32();
        p.HeroLevelCap = reader.ReadInt32();
        p.HeroLevelCap1 = reader.ReadInt32();
        Validate(p);
        return p;
    });
}

internal sealed class HeroChunkAssembler
{
    internal const int ChunkSize = Protocol.MaxDatagram - 32;
    internal const int MaxChunks = 64;
    internal const int MaxBytes = MaxChunks * ChunkSize;
    private readonly uint epoch;
    private readonly Guid attempt;
    private byte[][]? chunks;
    private int received;

    internal HeroChunkAssembler(uint epoch, Guid attempt)
    {
        HeroPacketFields.Require(attempt != Guid.Empty);
        this.epoch = epoch;
        this.attempt = attempt;
    }

    internal static byte[][] Split(byte[] bytes)
    {
        HeroPacketFields.Require(bytes.Length > 0 && bytes.Length <= MaxBytes);
        var parts = new byte[(bytes.Length + ChunkSize - 1) / ChunkSize][];
        for (int i = 0; i < parts.Length; i++)
        {
            int offset = i * ChunkSize;
            parts[i] = new byte[Math.Min(ChunkSize, bytes.Length - offset)];
            Buffer.BlockCopy(bytes, offset, parts[i], 0, parts[i].Length);
        }
        return parts;
    }

    internal HeroCombatInitPayload? Add(uint epoch, Guid attempt, int index, int total, byte[] data)
    {
        if (epoch != this.epoch || attempt != this.attempt) return null;
        HeroPacketFields.Require(total > 0 && total <= MaxChunks && index >= 0 && index < total &&
            data.Length > 0 && data.Length <= ChunkSize && (index == total - 1 || data.Length == ChunkSize));
        chunks ??= new byte[total][];
        HeroPacketFields.Require(chunks.Length == total);
        if (chunks[index] != null)
        {
            HeroPacketFields.Require(chunks[index].SequenceEqual(data));
            return null;
        }
        chunks[index] = (byte[])data.Clone();
        if (++received != total) return null;
        var payload = HeroCombatInitCodec.Decode(chunks.SelectMany(part => part).ToArray());
        HeroPacketFields.Require(payload.Epoch == epoch && payload.Attempt == attempt);
        return payload;
    }
}

internal sealed class HeroBattleResultPacket
{
    internal uint Epoch;
    internal Guid Attempt;
    internal HeroBattleFacts Facts = new HeroBattleFacts();
    internal float FinalHp, FinalExp;
    internal int FinalFragment, FinalLevel, FinalCoinInner, FinalCoinTotal;
    internal bool Dead, LifelineAvailable, Provisional;
    internal int[] EquipSpellTimes1 = new int[4];

    // Native income increases both counters. Spending only reduces the wallet.
    internal bool ValidWallet(int initialInner, int initialTotal) =>
        FinalCoinInner >= 0 && FinalCoinTotal >= initialTotal &&
        (long)FinalCoinInner - initialInner <= (long)FinalCoinTotal - initialTotal;
}

internal static class HeroBattleResultCodec
{
    private static void Validate(HeroBattleResultPacket p)
    {
        HeroPacketFields.ValidateVitals(p.Attempt, p.FinalHp, p.FinalFragment, p.FinalLevel, p.FinalExp);
        var facts = p.Facts;
        HeroPacketFields.Require(p.FinalCoinInner >= 0 && p.FinalCoinTotal >= 0 &&
            p.FinalHp <= 100 && (!p.Dead || p.FinalHp == 0) && (!p.Provisional || p.Dead) && p.FinalLevel <= 100 &&
            facts.HitTimes >= 0 && facts.AllStageNoHit is 0 or 1 &&
            facts.AllStageNoKill is 0 or 1 && facts.HeroPropAward >= 0 &&
            facts.DelItemID.Length <= HeroPacketFields.MaxItems && facts.DelItemID.All(id => id >= 0) &&
            p.EquipSpellTimes1.Length == 4 && p.EquipSpellTimes1.All(count => count >= 0));
    }

    internal static byte[] Encode(HeroBattleResultPacket p)
    {
        Validate(p);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(p.Epoch);
        writer.Write(p.Attempt.ToByteArray());
        var facts = p.Facts;
        writer.Write(facts.HitTimes);
        writer.Write(facts.AllStageNoHit);
        writer.Write(facts.AllStageNoKill);
        writer.Write(facts.HeroPropAward);
        writer.Write(facts.UsedDreamDiary);
        HeroPacketFields.WriteIds(writer, facts.DelItemID);
        writer.Write(p.FinalHp);
        writer.Write(p.FinalFragment);
        writer.Write(p.FinalLevel);
        writer.Write(p.FinalExp);
        writer.Write(p.Dead);
        writer.Write(p.LifelineAvailable);
        HeroPacketFields.WriteIds(writer, p.EquipSpellTimes1);
        writer.Write(p.Provisional);
        writer.Write(p.FinalCoinInner);
        writer.Write(p.FinalCoinTotal);
        return stream.ToArray();
    }

    internal static HeroBattleResultPacket Decode(byte[] bytes) => HeroPacketFields.Decode(bytes, reader =>
    {
        var p = new HeroBattleResultPacket {
            Epoch = reader.ReadUInt32(), Attempt = new Guid(reader.ReadBytes(16)),
            Facts = new HeroBattleFacts {
                HitTimes = reader.ReadInt32(), AllStageNoHit = reader.ReadInt32(), AllStageNoKill = reader.ReadInt32(),
                HeroPropAward = reader.ReadInt32(), UsedDreamDiary = HeroPacketFields.ReadFlag(reader),
                DelItemID = HeroPacketFields.ReadIds(reader)
            },
            FinalHp = reader.ReadSingle(), FinalFragment = reader.ReadInt32(), FinalLevel = reader.ReadInt32(),
            FinalExp = reader.ReadSingle(), Dead = HeroPacketFields.ReadFlag(reader),
            LifelineAvailable = HeroPacketFields.ReadFlag(reader), EquipSpellTimes1 = HeroPacketFields.ReadIds(reader),
            Provisional = HeroPacketFields.ReadFlag(reader), FinalCoinInner = reader.ReadInt32(), FinalCoinTotal = reader.ReadInt32()
        };
        Validate(p);
        return p;
    });
}

internal static class HeroCombatWire
{
    internal static byte[] WriteReady(uint epoch, Guid attempt)
    {
        HeroPacketFields.Require(attempt != Guid.Empty);
        using var stream = new MemoryStream(20);
        using var writer = new BinaryWriter(stream);
        writer.Write(epoch);
        writer.Write(attempt.ToByteArray());
        return stream.ToArray();
    }

    private static (uint Epoch, Guid Attempt) ReadHeader(BinaryReader reader)
    {
        uint epoch = reader.ReadUInt32();
        var attempt = new Guid(reader.ReadBytes(16));
        HeroPacketFields.Require(attempt != Guid.Empty);
        return (epoch, attempt);
    }

    internal static (uint Epoch, Guid Attempt) ReadReady(byte[] bytes) =>
        HeroPacketFields.Decode(bytes, ReadHeader);

    private static void ValidateChunk(int index, int total, int length) =>
        HeroPacketFields.Require(total is >= 1 and <= HeroChunkAssembler.MaxChunks && index < total &&
            length is >= 1 and <= HeroChunkAssembler.ChunkSize);

    internal static byte[] WriteInitChunk(uint epoch, Guid attempt, ushort index, ushort total, byte[] data)
    {
        ValidateChunk(index, total, data.Length);
        using var stream = new MemoryStream(26 + data.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write(WriteReady(epoch, attempt));
        writer.Write(index);
        writer.Write(total);
        writer.Write((ushort)data.Length);
        writer.Write(data);
        return stream.ToArray();
    }

    internal static (uint Epoch, Guid Attempt, ushort Index, ushort Total, byte[] Data) ReadInitChunk(byte[] bytes) =>
        HeroPacketFields.Decode(bytes, reader =>
        {
            var (epoch, attempt) = ReadHeader(reader);
            ushort index = reader.ReadUInt16(), total = reader.ReadUInt16(), length = reader.ReadUInt16();
            ValidateChunk(index, total, length);
            HeroPacketFields.Require(reader.BaseStream.Length - reader.BaseStream.Position == length);
            return (epoch, attempt, index, total, reader.ReadBytes(length));
        });

    internal static byte[] WriteResult(HeroBattleResultPacket packet) => HeroBattleResultCodec.Encode(packet);
    internal static HeroBattleResultPacket ReadResult(byte[] bytes) => HeroBattleResultCodec.Decode(bytes);
}

internal enum HeroVictoryKind { None, Ordinary, Final }
internal enum HeroHandoverStatus { Ignored, WaitingForPeer, ReadyToSettle }

internal sealed class HeroResultHandoverLatch
{
    internal bool Decided { get; private set; }

    // Claim the terminal path before native settlement callbacks can re-enter.
    // Clearing the attempt also rejects a pending result or timeout.
    internal bool TryDecide()
    {
        if (Decided) return false;
        Reset();
        Decided = true;
        return true;
    }
    // A native hit can still be resolving a lifeline when victory is announced.
    internal const double PeerWaitSeconds = 5;
    private double deadline = double.PositiveInfinity;
    private double? pausedAt;

    internal bool ReleaseDeadGuest(HeroBattleResultPacket? staged, HeroPairBoundary boundary)
    {
        if (Decided || P1Ready || !P2Ready || staged is not { Dead:true, Provisional:true } ||
            !Matches(staged.Epoch, staged.Attempt) || !boundary.Diverged ||
            boundary.ActiveAttempt != Attempt.ToString("N") || boundary.P1Submitted || !boundary.P2Submitted)
            return false;
        boundary.ClearPeerResult(2);
        P2Ready = false;
        return true;
    }

    internal void WaitForResult(double now)
    {
        if (P1Ready && !P2Ready) deadline = now + PeerWaitSeconds;
    }

    internal bool TakeTimeout(double now, bool paused = false)
    {
        if (!P1Ready || P2Ready || double.IsPositiveInfinity(deadline)) return false;
        if (paused)
        {
            pausedAt ??= now;
            return false;
        }
        if (pausedAt is double start)
        {
            deadline += Math.Max(0, now - start);
            pausedAt = null;
        }
        if (now < deadline) return false;
        deadline = double.PositiveInfinity;
        return true;
    }
    internal uint Epoch { get; private set; }
    internal Guid Attempt { get; private set; }
    internal HeroVictoryKind PendingVictoryKind { get; private set; }
    internal bool P1Ready { get; private set; }
    internal bool P2Ready { get; private set; }

    internal void Reset(uint epoch = 0, Guid attempt = default)
    {
        Decided = false;
        deadline = double.PositiveInfinity;
        pausedAt = null;
        Epoch = epoch;
        Attempt = attempt;
        PendingVictoryKind = HeroVictoryKind.None;
        P1Ready = P2Ready = false;
    }

    private bool Matches(uint epoch, Guid attempt) =>
        Attempt != Guid.Empty && epoch == Epoch && attempt == Attempt;

    internal (HeroHandoverStatus, HeroVictoryKind) Victory(uint epoch, Guid attempt, HeroVictoryKind kind)
    {
        if (!Matches(epoch, attempt) || P1Ready || kind is not (HeroVictoryKind.Ordinary or HeroVictoryKind.Final))
            return (HeroHandoverStatus.Ignored, HeroVictoryKind.None);
        P1Ready = true;
        PendingVictoryKind = kind;
        return Advance();
    }

    internal (HeroHandoverStatus, HeroVictoryKind) Receive(HeroBattleResultPacket packet)
    {
        if (!Matches(packet.Epoch, packet.Attempt) || P2Ready || P1Ready && packet.Provisional)
            return (HeroHandoverStatus.Ignored, HeroVictoryKind.None);
        P2Ready = true;
        return Advance();
    }

    private (HeroHandoverStatus, HeroVictoryKind) Advance()
    {
        if (!P1Ready || !P2Ready) return (HeroHandoverStatus.WaitingForPeer, HeroVictoryKind.None);
        var kind = PendingVictoryKind;
        PendingVictoryKind = HeroVictoryKind.None;
        return (HeroHandoverStatus.ReadyToSettle, kind);
    }
}

internal enum HeroCombatSyncKind : byte
{
    PeerShot = 1, PeerShotEnd, PeerCredit, PeerHit, PeerRevive, PeerStageCredit, PeerClear, PeerFreeze, PeerAuxiliaryClear
}

internal enum HeroHitKind : byte { Damage, InstantKill, Body }

internal struct HeroPeerPosePacket
{
    internal uint Epoch, LifeSeq;
    internal float PosX, PosY, VelX, VelY, CoreX, CoreY, CoreRadius;
    internal bool FacingRight;
    internal ushort ClipIndex;
    internal float ClipTime;
    internal bool ClipLoop;
    internal float Hp, MaxHp;
    internal int Level, Fragments, Coins, Q, QTimes, E, ETimes;
    internal bool Invincible;
    internal float InvincibleTime;
    internal bool Dead;
    internal byte StateByte;
    internal float SampleTime;
    internal byte DelayGrowthMs;
    internal float EnemyBulletSpeedRate, Disarm;
}

// Fixed layouts share the epoch and the guest's life. Only a revive advances it.
internal struct HeroPeerAction
{
    internal HeroCombatSyncKind Kind;
    internal uint Epoch, LifeSeq, ShotId, HitId, EffectId;
    internal float ClearRadius;
    internal int BulletType, Amount;
    internal byte DamageType;
    internal float TypeRate;
    internal float PosX, PosY, Angle, Speed, Damage, Exp, DamageRate, Scale, Hp;
    internal HeroHitKind HitKind;
    internal readonly bool InstantKill => HitKind == HeroHitKind.InstantKill;
}

internal static class HeroCombatSyncCodec
{
    private static bool Bounded(float n, float min = 0, float max = 1000000) => n >= min && n <= max;
    private static bool Coord(float n) => Bounded(n, -1000000);
    private static bool Card(int n) => n >= -1 && n <= 1000000;
    // SpellChange starts unlimited cards at 9,999,999 and can decrement them.
    private static bool Uses(int n) => n is >= -1 and <= 9_999_999;
    private static bool Flag(NetDataReader r)
    {
        byte value = r.GetByte();
        HeroPacketFields.Require(value <= 1);
        return value == 1;
    }

    internal static bool IsValid(in HeroPeerPosePacket p) =>
            p.Epoch != 0 && p.LifeSeq != 0 && float.IsFinite(p.SampleTime) && p.SampleTime >= 0 &&
            Bounded(p.EnemyBulletSpeedRate, 0, 1) && Bounded(p.Disarm) &&
            Coord(p.PosX) && Coord(p.PosY) && Coord(p.CoreX) && Coord(p.CoreY) &&
            Bounded(p.VelX, -1000, 1000) && Bounded(p.VelY, -1000, 1000) &&
            Bounded(p.CoreRadius, .001f, 5) && Bounded(p.ClipTime) &&
            Bounded(p.MaxHp, .001f, 100) && Bounded(p.Hp, 0, p.MaxHp) && (!p.Dead || p.Hp == 0) &&
            p.Level is >= 0 and <= 100 && p.Fragments is >= -1 and <= 2 &&
            p.Coins >= 0 && Card(p.Q) && Card(p.E) && Uses(p.QTimes) && Uses(p.ETimes) &&
            Bounded(p.InvincibleTime, 0, 10000) &&
            p.StateByte is 0 or 10 or 11 or 12 or 13 or 14 or 20 or 30 or 40 or 50 or 60 or 70 or 80 or 90 or 100 or 110;

    internal static void WritePose(NetDataWriter w, in HeroPeerPosePacket p)
    {
        HeroPacketFields.Require(IsValid(p));
        w.Put(p.Epoch); w.Put(p.LifeSeq);
        w.Put(p.PosX); w.Put(p.PosY); w.Put(p.VelX); w.Put(p.VelY);
        w.Put(p.CoreX); w.Put(p.CoreY); w.Put(p.CoreRadius);
        w.Put(p.FacingRight); w.Put(p.ClipIndex); w.Put(p.ClipTime); w.Put(p.ClipLoop);
        w.Put(p.Hp); w.Put(p.MaxHp); w.Put(p.Level); w.Put(p.Fragments); w.Put(p.Coins);
        w.Put(p.Q); w.Put(p.QTimes); w.Put(p.E); w.Put(p.ETimes);
        w.Put(p.Invincible); w.Put(p.InvincibleTime); w.Put(p.Dead); w.Put(p.StateByte);
        w.Put(p.SampleTime); w.Put(p.DelayGrowthMs);
        w.Put(p.EnemyBulletSpeedRate); w.Put(p.Disarm);
    }

    internal static bool ReadPose(NetDataReader r, uint epoch, uint life, out HeroPeerPosePacket p)
    {
        HeroPacketFields.Require(r.AvailableBytes == 100);
        p = new HeroPeerPosePacket {
            Epoch = r.GetUInt(), LifeSeq = r.GetUInt(),
            PosX = r.GetFloat(), PosY = r.GetFloat(), VelX = r.GetFloat(), VelY = r.GetFloat(),
            CoreX = r.GetFloat(), CoreY = r.GetFloat(), CoreRadius = r.GetFloat(),
            FacingRight = Flag(r), ClipIndex = r.GetUShort(), ClipTime = r.GetFloat(), ClipLoop = Flag(r),
            Hp = r.GetFloat(), MaxHp = r.GetFloat(), Level = r.GetInt(), Fragments = r.GetInt(), Coins = r.GetInt(),
            Q = r.GetInt(), QTimes = r.GetInt(), E = r.GetInt(), ETimes = r.GetInt(),
            Invincible = Flag(r), InvincibleTime = r.GetFloat(), Dead = Flag(r), StateByte = r.GetByte(),
            SampleTime = r.GetFloat(), DelayGrowthMs = r.GetByte(),
            EnemyBulletSpeedRate = r.GetFloat(), Disarm = r.GetFloat()
        };
        HeroPacketFields.Require(IsValid(p));
        return p.Epoch == epoch && p.LifeSeq == life;
    }

    internal static bool IsValid(in HeroPeerAction a) =>
        a.Epoch != 0 && a.LifeSeq != 0 && (a.Kind switch
        {
            HeroCombatSyncKind.PeerShot => a.ShotId != 0 && a.BulletType is > 0 and <= 200005 and not 999 &&
                Coord(a.PosX) && Coord(a.PosY) && Bounded(a.Angle, 0, 360) && Bounded(a.Speed, -1000, 1000) &&
                Bounded(a.Damage) && Bounded(a.Exp) && Bounded(a.DamageRate, 0, 1000) && Bounded(a.Scale, .001f, 100) &&
                a.DamageType <= 3 && Bounded(a.TypeRate, 0, 1000),
            HeroCombatSyncKind.PeerShotEnd => a.ShotId != 0,
            HeroCombatSyncKind.PeerCredit => a.ShotId != 0 && Bounded(a.Exp) && a.Exp > 0,
            HeroCombatSyncKind.PeerStageCredit => Bounded(a.Exp) && a.Exp > 0,
            HeroCombatSyncKind.PeerClear or HeroCombatSyncKind.PeerAuxiliaryClear =>
                a.EffectId != 0 && Coord(a.PosX) && Coord(a.PosY) && Bounded(a.ClearRadius) && a.ClearRadius > 0,
            HeroCombatSyncKind.PeerFreeze => a.EffectId != 0,
            HeroCombatSyncKind.PeerHit => a.HitId != 0 && a.Amount is >= 0 and <= 1000000 &&
                (a.HitKind is HeroHitKind.Damage or HeroHitKind.InstantKill || a.HitKind == HeroHitKind.Body && a.Amount == 1),
            HeroCombatSyncKind.PeerRevive => a.LifeSeq > 1 && Coord(a.PosX) && Coord(a.PosY) && a.Hp == 1,
            _ => false
        });

    internal static void Write(NetDataWriter w, in HeroPeerAction a)
    {
        HeroPacketFields.Require(IsValid(a));
        w.Put((byte)a.Kind); w.Put(a.Epoch); w.Put(a.LifeSeq);
        switch (a.Kind)
        {
            case HeroCombatSyncKind.PeerShot:
                w.Put(a.ShotId); w.Put(a.BulletType); w.Put(a.PosX); w.Put(a.PosY);
                w.Put(a.Angle); w.Put(a.Speed); w.Put(a.Damage); w.Put(a.Exp);
                w.Put(a.DamageRate); w.Put(a.Scale); w.Put(a.DamageType); w.Put(a.TypeRate);
                break;
            case HeroCombatSyncKind.PeerShotEnd:
                w.Put(a.ShotId);
                break;
            case HeroCombatSyncKind.PeerCredit:
                w.Put(a.ShotId); w.Put(a.Exp);
                break;
            case HeroCombatSyncKind.PeerStageCredit:
                w.Put(a.Exp);
                break;
            case HeroCombatSyncKind.PeerClear:
            case HeroCombatSyncKind.PeerAuxiliaryClear:
                w.Put(a.EffectId); w.Put(a.PosX); w.Put(a.PosY); w.Put(a.ClearRadius);
                break;
            case HeroCombatSyncKind.PeerFreeze:
                w.Put(a.EffectId);
                break;
            case HeroCombatSyncKind.PeerHit:
                w.Put(a.HitId); w.Put(a.Amount); w.Put((byte)a.HitKind);
                break;
            case HeroCombatSyncKind.PeerRevive:
                w.Put(a.PosX); w.Put(a.PosY); w.Put(a.Hp);
                break;
        }
    }

    internal static bool Read(NetDataReader r, uint epoch, uint life, out HeroPeerAction a)
    {
        Protocol.Require(r, 1);
        var kind = (HeroCombatSyncKind)r.GetByte();
        HeroPacketFields.Require(r.AvailableBytes == (kind switch
        {
            HeroCombatSyncKind.PeerShot => 53,
            HeroCombatSyncKind.PeerShotEnd => 12,
            HeroCombatSyncKind.PeerCredit => 16,
            HeroCombatSyncKind.PeerStageCredit => 12,
            HeroCombatSyncKind.PeerClear or HeroCombatSyncKind.PeerAuxiliaryClear => 24,
            HeroCombatSyncKind.PeerFreeze => 12,
            HeroCombatSyncKind.PeerHit => 17,
            HeroCombatSyncKind.PeerRevive => 20,
            _ => -1
        }));
        a = new HeroPeerAction { Kind = kind, Epoch = r.GetUInt(), LifeSeq = r.GetUInt() };
        switch (kind)
        {
            case HeroCombatSyncKind.PeerShot:
                a.ShotId = r.GetUInt(); a.BulletType = r.GetInt();
                a.PosX = r.GetFloat(); a.PosY = r.GetFloat(); a.Angle = r.GetFloat(); a.Speed = r.GetFloat();
                a.Damage = r.GetFloat(); a.Exp = r.GetFloat(); a.DamageRate = r.GetFloat(); a.Scale = r.GetFloat();
                a.DamageType = r.GetByte(); a.TypeRate = r.GetFloat();
                break;
            case HeroCombatSyncKind.PeerShotEnd:
                a.ShotId = r.GetUInt();
                break;
            case HeroCombatSyncKind.PeerCredit:
                a.ShotId = r.GetUInt(); a.Exp = r.GetFloat();
                break;
            case HeroCombatSyncKind.PeerStageCredit:
                a.Exp = r.GetFloat();
                break;
            case HeroCombatSyncKind.PeerClear:
            case HeroCombatSyncKind.PeerAuxiliaryClear:
                a.EffectId = r.GetUInt(); a.PosX = r.GetFloat(); a.PosY = r.GetFloat(); a.ClearRadius = r.GetFloat();
                break;
            case HeroCombatSyncKind.PeerFreeze:
                a.EffectId = r.GetUInt();
                break;
            case HeroCombatSyncKind.PeerHit:
                a.HitId = r.GetUInt(); a.Amount = r.GetInt(); a.HitKind = (HeroHitKind)r.GetByte();
                break;
            case HeroCombatSyncKind.PeerRevive:
                a.PosX = r.GetFloat(); a.PosY = r.GetFloat(); a.Hp = r.GetFloat();
                break;
        }
        HeroPacketFields.Require(IsValid(a));
        return a.Epoch == epoch && life != 0 &&
            a.LifeSeq == (kind == HeroCombatSyncKind.PeerRevive ? life + 1 : life);
    }
}


// Keep a separate running total per shot and for stage awards in this life.
// A repeated or older packet must never add experience a second time.
internal struct HeroExperienceCredit
{
    internal float Total { get; private set; }

    internal bool Add(float award)
    {
        float next = Total + award;
        if (!(next > Total && next <= 1000000)) return false;
        Total = next;
        return true;
    }

    internal float Receive(float cumulative)
    {
        if (!(cumulative > Total && cumulative <= 1000000)) return 0;
        float delta = cumulative - Total;
        Total = cumulative;
        return delta;
    }
}

internal static class HeroShotSpeed
{
    // Wire speed includes the shooter's multiplier. Native Move, InitFinish and
    // gravity damping must not apply the host player's own multiplier again.
    internal static float Effective(float velocity, bool affected, float rate) =>
        affected ? velocity * rate : velocity;

    internal static float LocalRate(float nativeRate, bool proxy) => proxy ? 1f : nativeRate;
}

internal sealed class HeroProxyHitFilter
{
    private HashSet<(int,uint)> previous = new(), current = new();
    private double immuneUntil;
    private bool protectedByPose;

    internal void BeginStep(double now, bool invincible, float remaining)
    {
        (previous, current) = (current, previous);
        current.Clear();
        protectedByPose = invincible;
        // Long scripted immunity may end early. New poses renew the protection.
        if (remaining > 0) immuneUntil = Math.Max(immuneUntil, now + Math.Min(2, remaining));
    }

    internal bool Enter(int collider, uint lifetime, double now, bool continuous = false, bool body = false)
    {
        var key = (collider, lifetime);
        if (!current.Add(key) || !continuous && previous.Contains(key) || protectedByPose || now < immuneUntil) return false;
        // NewHit can stun for a body contact with a one-second cooldown.
        // Actual damage also reports the longer native immunity in the guest pose.
        immuneUntil = now + (body ? 1 : 2);
        return true;
    }

    internal void Reset()
    {
        previous.Clear();
        current.Clear();
        immuneUntil = 0;
        protectedByPose = false;
    }
}

internal sealed class HeroReviveTracker
{
    internal const float Delay = 15f;
    internal float Elapsed { get; private set; }

    internal bool Tick(float seconds, bool paused, bool fighting, bool dead, bool allyAlive)
    {
        if (!fighting || !dead || !allyAlive) { Reset(); return false; }
        if (paused || !float.IsFinite(seconds) || seconds <= 0) return false;
        Elapsed += seconds;
        if (Elapsed < Delay) return false;
        Reset();
        return true;
    }

    internal void Reset() => Elapsed = 0;
}
