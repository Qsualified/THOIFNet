#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace THOIFNet;

[Flags]
internal enum PatternFlags : byte
{
    None = 0,
    InFixed = 1,
    Reverse = 2,
    Uniform = 4,
    IsFinal = 8
}

internal enum PatternEndReason : byte
{
    Unknown = 0,
    OnHit = 1,
    BlockPlayer = 2,
    Ground = 3,
    ClearStage = 4,
    RecycleOther = 5,
    CancelUnborn = 6
}

internal enum ApplyStatus : byte
{
    Accepted = 0,
    Duplicate = 1,
    StaleEpoch = 2,
    Tombstoned = 3,
    Invalid = 4
}

internal readonly struct PatternPointEntry
{
    internal readonly byte PointIndex;
    internal readonly byte SubIndex;
    internal readonly float AngleDeg;
    internal readonly float Damage;

    internal PatternPointEntry(byte pointIndex, byte subIndex, float angleDeg, float damage)
    {
        PointIndex = pointIndex;
        SubIndex = subIndex;
        AngleDeg = angleDeg;
        Damage = damage;
    }
}

internal readonly struct PatternStartPacket
{
    internal readonly uint Epoch;
    internal readonly uint StageEnter;
    internal readonly uint BatchId;
    internal readonly uint StreamSeq;
    internal readonly ushort EmitterSlot;
    internal readonly ushort BulletId;
    internal readonly int BornStep;
    internal readonly PatternFlags Flags;
    internal readonly byte PointOffset;
    internal readonly byte PointCount;
    internal readonly ulong PointMask;
    internal readonly float OriginX;
    internal readonly float OriginY;
    internal readonly float FirstAngleDeg;
    internal readonly float SignedDeltaDeg;
    internal readonly float Speed;
    internal readonly float Radius;
    internal readonly float Scale;
    internal readonly float FixedDt;
    internal readonly float Damage;
    internal readonly PatternPointEntry[] Points;

    internal PatternStartPacket(
        uint epoch,
        uint stageEnter,
        uint batchId,
        uint streamSeq,
        ushort emitterSlot,
        ushort bulletId,
        int bornStep,
        PatternFlags flags,
        byte pointOffset,
        byte pointCount,
        ulong pointMask,
        float originX,
        float originY,
        float firstAngleDeg,
        float signedDeltaDeg,
        float speed,
        float radius,
        float scale,
        float fixedDt,
        float damage,
        PatternPointEntry[]? points = null)
    {
        Epoch = epoch;
        StageEnter = stageEnter;
        BatchId = batchId;
        StreamSeq = streamSeq;
        EmitterSlot = emitterSlot;
        BulletId = bulletId;
        BornStep = bornStep;
        Flags = flags;
        PointOffset = pointOffset;
        PointCount = pointCount;
        PointMask = pointMask;
        OriginX = originX;
        OriginY = originY;
        FirstAngleDeg = firstAngleDeg;
        SignedDeltaDeg = signedDeltaDeg;
        Speed = speed;
        Radius = radius;
        Scale = scale;
        FixedDt = fixedDt;
        Damage = damage;
        Points = points ?? Array.Empty<PatternPointEntry>();
    }
}

internal readonly struct PatternEndPacket
{
    internal readonly uint Epoch;
    internal readonly uint BatchId;
    internal readonly uint StreamSeq;
    internal readonly int EndStep;
    internal readonly PatternEndReason Reason;
    internal readonly bool InFixed;
    internal readonly byte PointOffset;
    internal readonly ulong EndMask;

    internal PatternEndPacket(
        uint epoch,
        uint batchId,
        uint streamSeq,
        int endStep,
        PatternEndReason reason,
        bool inFixed,
        byte pointOffset,
        ulong endMask)
    {
        Epoch = epoch;
        BatchId = batchId;
        StreamSeq = streamSeq;
        EndStep = endStep;
        Reason = reason;
        InFixed = inFixed;
        PointOffset = pointOffset;
        EndMask = endMask;
    }
}

internal static class PatternCodec
{
    internal const int MaxPayloadBytes = 960;
    internal const int ChannelCount = 4;
    internal const int UniformStartSize = 71;
    internal const int NonUniformHeaderSize = 73;
    internal const int PointEntrySize = 10;
    internal const int EndPacketSize = 27;

    private const byte FirstChannel = 5;
    private const PatternFlags AllFlags = PatternFlags.InFixed | PatternFlags.Reverse | PatternFlags.Uniform | PatternFlags.IsFinal;
    private const int MaxEntriesPerPacket = (MaxPayloadBytes - NonUniformHeaderSize) / PointEntrySize;

    internal static byte ChannelForBatch(uint batchId) => (byte)(FirstChannel + (int)(batchId % ChannelCount));

    internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    internal static int PopCount(ulong value)
    {
        int count = 0;
        while (value != 0)
        {
            value &= value - 1;
            count++;
        }
        return count;
    }

    private static bool WindowFitsByte(byte pointOffset, ulong mask) =>
        pointOffset <= 192 || (mask >> (256 - pointOffset)) == 0;

    internal static bool IsValidStart(in PatternStartPacket packet)
    {
        if ((packet.Flags & ~AllFlags) != 0) return false;
        if (packet.PointCount == 0 || packet.PointCount > 64 || packet.PointMask == 0) return false;
        if (!WindowFitsByte(packet.PointOffset, packet.PointMask)) return false;
        if (PopCount(packet.PointMask) != packet.PointCount) return false;
        if (!IsFinite(packet.OriginX) || !IsFinite(packet.OriginY) ||
            !IsFinite(packet.FirstAngleDeg) || !IsFinite(packet.SignedDeltaDeg) ||
            !IsFinite(packet.Speed) || !IsFinite(packet.Radius) ||
            !IsFinite(packet.Scale) || !IsFinite(packet.FixedDt) ||
            !IsFinite(packet.Damage)) return false;
        if (packet.Radius <= 0f || packet.Scale <= 0f || packet.FixedDt <= 0f || packet.Damage < 0f) return false;

        var points = packet.Points;
        if ((packet.Flags & PatternFlags.Uniform) != 0)
            return points == null || points.Length == 0;

        if (points == null || points.Length == 0 || points.Length > MaxEntriesPerPacket) return false;
        ulong seenMask = 0;
        var seenPairs = new HashSet<ushort>();
        for (int i = 0; i < points.Length; i++)
        {
            var entry = points[i];
            if (!IsFinite(entry.AngleDeg) || !IsFinite(entry.Damage) || entry.Damage < 0f) return false;
            int bit = entry.PointIndex - packet.PointOffset;
            if (bit < 0 || bit >= 64) return false;
            ushort key = (ushort)((entry.PointIndex << 8) | entry.SubIndex);
            if (!seenPairs.Add(key)) return false;
            seenMask |= 1UL << bit;
        }
        return seenMask == packet.PointMask;
    }

    internal static bool IsValidEnd(in PatternEndPacket packet)
    {
        if (packet.Reason > PatternEndReason.CancelUnborn) return false;
        if (packet.EndMask == 0) return false;
        return WindowFitsByte(packet.PointOffset, packet.EndMask);
    }

    internal static PatternStartPacket[] EncodeStartBatches(PatternStartPacket packet)
    {
        if ((packet.Flags & ~AllFlags) != 0) throw new ArgumentException("Invalid pattern flags", nameof(packet));
        if (!IsFinite(packet.OriginX) || !IsFinite(packet.OriginY) ||
            !IsFinite(packet.FirstAngleDeg) || !IsFinite(packet.SignedDeltaDeg) ||
            !IsFinite(packet.Speed) || !IsFinite(packet.Radius) ||
            !IsFinite(packet.Scale) || !IsFinite(packet.FixedDt) ||
            !IsFinite(packet.Damage) ||
            packet.Radius <= 0f || packet.Scale <= 0f || packet.FixedDt <= 0f || packet.Damage < 0f)
            throw new ArgumentException("Invalid pattern scalar parameters", nameof(packet));

        if ((packet.Flags & PatternFlags.Uniform) != 0)
        {
            var finalPacket = new PatternStartPacket(
                packet.Epoch, packet.StageEnter, packet.BatchId, packet.StreamSeq,
                packet.EmitterSlot, packet.BulletId, packet.BornStep,
                packet.Flags | PatternFlags.IsFinal,
                packet.PointOffset, packet.PointCount, packet.PointMask,
                packet.OriginX, packet.OriginY, packet.FirstAngleDeg, packet.SignedDeltaDeg,
                packet.Speed, packet.Radius, packet.Scale, packet.FixedDt, packet.Damage,
                Array.Empty<PatternPointEntry>());
            if (!IsValidStart(in finalPacket)) throw new ArgumentException("Invalid uniform pattern packet", nameof(packet));
            return new[] { finalPacket };
        }

        var points = packet.Points;
        if (points == null || points.Length == 0)
            throw new ArgumentException("Non-uniform pattern requires at least one point entry", nameof(packet));

        var seenPairs = new HashSet<ushort>();
        var buckets = new SortedDictionary<byte, List<PatternPointEntry>>();
        for (int i = 0; i < points.Length; i++)
        {
            var entry = points[i];
            if (!IsFinite(entry.AngleDeg) || !IsFinite(entry.Damage) || entry.Damage < 0f)
                throw new ArgumentException("Invalid point entry values", nameof(packet));
            ushort key = (ushort)((entry.PointIndex << 8) | entry.SubIndex);
            if (!seenPairs.Add(key))
                throw new ArgumentException("Duplicate (PointIndex, SubIndex) entry", nameof(packet));
            byte bucketOffset = (byte)((entry.PointIndex / 64) * 64);
            if (!buckets.TryGetValue(bucketOffset, out var list))
            {
                list = new List<PatternPointEntry>();
                buckets.Add(bucketOffset, list);
            }
            list.Add(entry);
        }

        var batches = new List<PatternStartPacket>();
        uint nextSeq = packet.StreamSeq;
        var baseFlags = packet.Flags & ~PatternFlags.IsFinal;
        foreach (var pair in buckets)
        {
            byte offset = pair.Key;
            var entries = pair.Value;
            int index = 0;
            while (index < entries.Count)
            {
                int take = Math.Min(MaxEntriesPerPacket, entries.Count - index);
                var slice = new PatternPointEntry[take];
                ulong mask = 0;
                for (int j = 0; j < take; j++)
                {
                    var entry = entries[index + j];
                    slice[j] = entry;
                    mask |= 1UL << (entry.PointIndex - offset);
                }
                batches.Add(new PatternStartPacket(
                    packet.Epoch, packet.StageEnter, packet.BatchId, unchecked(nextSeq++),
                    packet.EmitterSlot, packet.BulletId, packet.BornStep, baseFlags,
                    offset, (byte)PopCount(mask), mask,
                    packet.OriginX, packet.OriginY, packet.FirstAngleDeg, packet.SignedDeltaDeg,
                    packet.Speed, packet.Radius, packet.Scale, packet.FixedDt, packet.Damage,
                    slice));
                index += take;
            }
        }

        int last = batches.Count - 1;
        var tail = batches[last];
        batches[last] = new PatternStartPacket(
            tail.Epoch, tail.StageEnter, tail.BatchId, tail.StreamSeq,
            tail.EmitterSlot, tail.BulletId, tail.BornStep, tail.Flags | PatternFlags.IsFinal,
            tail.PointOffset, tail.PointCount, tail.PointMask,
            tail.OriginX, tail.OriginY, tail.FirstAngleDeg, tail.SignedDeltaDeg,
            tail.Speed, tail.Radius, tail.Scale, tail.FixedDt, tail.Damage,
            tail.Points);
        return batches.ToArray();
    }

    internal static void WriteStart(NetDataWriter w, in PatternStartPacket packet)
    {
        if (!IsValidStart(in packet)) throw new ArgumentException("Invalid PatternStartPacket", nameof(packet));
        w.Put(packet.Epoch);
        w.Put(packet.StageEnter);
        w.Put(packet.BatchId);
        w.Put(packet.StreamSeq);
        w.Put(packet.EmitterSlot);
        w.Put(packet.BulletId);
        w.Put(packet.BornStep);
        w.Put((byte)packet.Flags);
        w.Put(packet.PointOffset);
        w.Put(packet.PointCount);
        w.Put(packet.PointMask);
        w.Put(packet.OriginX);
        w.Put(packet.OriginY);
        w.Put(packet.FirstAngleDeg);
        w.Put(packet.SignedDeltaDeg);
        w.Put(packet.Speed);
        w.Put(packet.Radius);
        w.Put(packet.Scale);
        w.Put(packet.FixedDt);
        w.Put(packet.Damage);
        if ((packet.Flags & PatternFlags.Uniform) != 0) return;

        var points = packet.Points;
        w.Put((ushort)points.Length);
        for (int i = 0; i < points.Length; i++)
        {
            var entry = points[i];
            w.Put(entry.PointIndex);
            w.Put(entry.SubIndex);
            w.Put(entry.AngleDeg);
            w.Put(entry.Damage);
        }
    }

    internal static bool TryReadStart(NetDataReader r, out PatternStartPacket packet)
    {
        packet = default;
        if (r.AvailableBytes < UniformStartSize || r.AvailableBytes > MaxPayloadBytes) return false;
        uint epoch = r.GetUInt();
        uint stageEnter = r.GetUInt();
        uint batchId = r.GetUInt();
        uint streamSeq = r.GetUInt();
        ushort emitterSlot = r.GetUShort();
        ushort bulletId = r.GetUShort();
        int bornStep = r.GetInt();
        var flags = (PatternFlags)r.GetByte();
        byte pointOffset = r.GetByte();
        byte pointCount = r.GetByte();
        ulong pointMask = r.GetULong();
        float originX = r.GetFloat();
        float originY = r.GetFloat();
        float firstAngleDeg = r.GetFloat();
        float signedDeltaDeg = r.GetFloat();
        float speed = r.GetFloat();
        float radius = r.GetFloat();
        float scale = r.GetFloat();
        float fixedDt = r.GetFloat();
        float damage = r.GetFloat();

        if ((flags & ~AllFlags) != 0) return false;
        PatternPointEntry[] points;
        if ((flags & PatternFlags.Uniform) != 0)
        {
            if (r.AvailableBytes != 0) return false;
            points = Array.Empty<PatternPointEntry>();
        }
        else
        {
            if (r.AvailableBytes < 2) return false;
            ushort count = r.GetUShort();
            if (count == 0 || count > MaxEntriesPerPacket || r.AvailableBytes != count * PointEntrySize) return false;
            points = new PatternPointEntry[count];
            for (int i = 0; i < count; i++)
            {
                byte pointIndex = r.GetByte();
                byte subIndex = r.GetByte();
                float angleDeg = r.GetFloat();
                float pointDamage = r.GetFloat();
                points[i] = new PatternPointEntry(pointIndex, subIndex, angleDeg, pointDamage);
            }
        }

        var decoded = new PatternStartPacket(
            epoch, stageEnter, batchId, streamSeq, emitterSlot, bulletId, bornStep,
            flags, pointOffset, pointCount, pointMask,
            originX, originY, firstAngleDeg, signedDeltaDeg,
            speed, radius, scale, fixedDt, damage, points);
        if (!IsValidStart(in decoded)) return false;
        packet = decoded;
        return true;
    }

    internal static void WriteEnd(NetDataWriter w, in PatternEndPacket packet)
    {
        if (!IsValidEnd(in packet)) throw new ArgumentException("Invalid PatternEndPacket", nameof(packet));
        w.Put(packet.Epoch);
        w.Put(packet.BatchId);
        w.Put(packet.StreamSeq);
        w.Put(packet.EndStep);
        w.Put((byte)packet.Reason);
        w.Put(packet.InFixed ? (byte)1 : (byte)0);
        w.Put(packet.PointOffset);
        w.Put(packet.EndMask);
    }

    internal static bool TryReadEnd(NetDataReader r, out PatternEndPacket packet)
    {
        packet = default;
        if (r.AvailableBytes != EndPacketSize) return false;
        uint epoch = r.GetUInt();
        uint batchId = r.GetUInt();
        uint streamSeq = r.GetUInt();
        int endStep = r.GetInt();
        var reason = (PatternEndReason)r.GetByte();
        byte inFixedByte = r.GetByte();
        byte pointOffset = r.GetByte();
        ulong endMask = r.GetULong();
        if (r.AvailableBytes != 0 || inFixedByte > 1) return false;

        var decoded = new PatternEndPacket(epoch, batchId, streamSeq, endStep, reason, inFixedByte == 1, pointOffset, endMask);
        if (!IsValidEnd(in decoded)) return false;
        packet = decoded;
        return true;
    }
}

internal sealed class PatternStreamTracker
{
    internal const int DefaultMaxBatches = 512;

    private sealed class BatchState
    {
        internal readonly uint BatchId;
        internal readonly ulong[] Started = new ulong[4];
        internal readonly ulong[] Tombstoned = new ulong[4];
        internal HashSet<ushort>? StartedPairs;
        internal bool IsFinalSeen;
        internal bool IsActive;
        internal bool HasTombstone;
        internal LinkedListNode<uint> OrderNode = null!;

        internal BatchState(uint batchId) => BatchId = batchId;

        internal bool HasAnyActive =>
            ((Started[0] & ~Tombstoned[0]) | (Started[1] & ~Tombstoned[1]) |
             (Started[2] & ~Tombstoned[2]) | (Started[3] & ~Tombstoned[3])) != 0;

        internal bool HasAnyTombstone =>
            (Tombstoned[0] | Tombstoned[1] | Tombstoned[2] | Tombstoned[3]) != 0;
    }

    private readonly int maxBatches;
    private readonly Dictionary<uint, BatchState> batches = new();
    private readonly LinkedList<uint> order = new();
    private uint currentEpoch;

    internal int ActiveBatchCount { get; private set; }
    internal int TombstoneCount { get; private set; }
    internal int DuplicateCount { get; private set; }
    internal int StaleCount { get; private set; }
    internal long LateSuppressedBits { get; private set; }

    internal PatternStreamTracker(uint epoch = 1, int maxBatches = DefaultMaxBatches)
    {
        if (maxBatches <= 0) throw new ArgumentOutOfRangeException(nameof(maxBatches));
        this.maxBatches = maxBatches;
        currentEpoch = epoch;
    }

    internal void Reset(uint newEpoch)
    {
        currentEpoch = newEpoch;
        Clear();
    }

    internal void Clear()
    {
        batches.Clear();
        order.Clear();
        ActiveBatchCount = 0;
        TombstoneCount = 0;
        DuplicateCount = 0;
        StaleCount = 0;
        LateSuppressedBits = 0;
    }

    internal ApplyStatus ApplyStart(PatternStartPacket packet, out ulong newPointsMask)
    {
        newPointsMask = 0;
        if (!PatternCodec.IsValidStart(in packet)) return ApplyStatus.Invalid;
        if (packet.Epoch != currentEpoch)
        {
            StaleCount++;
            return ApplyStatus.StaleEpoch;
        }

        var state = GetOrCreate(packet.BatchId);
        ulong started = ReadWindow(state.Started, packet.PointOffset);
        ulong tombstoned = ReadWindow(state.Tombstoned, packet.PointOffset);
        ulong accepted = 0;
        long suppressedCount = 0;
        bool anySuppressed = false;
        if ((packet.Flags & PatternFlags.Uniform) != 0)
        {
            ulong remaining = packet.PointMask & ~started;
            ulong suppressed = remaining & tombstoned;
            accepted = remaining & ~tombstoned;
            if (suppressed != 0)
            {
                anySuppressed = true;
                suppressedCount = PatternCodec.PopCount(suppressed);
            }
        }
        else
        {
            var pairs = state.StartedPairs ??= new HashSet<ushort>();
            var points = packet.Points;
            for (int i = 0; i < points.Length; i++)
            {
                var entry = points[i];
                ulong bitMask = 1UL << (entry.PointIndex - packet.PointOffset);
                ushort key = (ushort)((entry.PointIndex << 8) | entry.SubIndex);
                bool seen = pairs.Contains(key) || (entry.SubIndex == 0 && (started & bitMask) != 0);
                if ((tombstoned & bitMask) != 0)
                {
                    if (!seen)
                    {
                        anySuppressed = true;
                        suppressedCount++;
                    }
                    continue;
                }
                if (seen) continue;
                pairs.Add(key);
                accepted |= bitMask;
            }
        }

        if ((packet.Flags & PatternFlags.IsFinal) != 0) state.IsFinalSeen = true;
        if (suppressedCount != 0) LateSuppressedBits += suppressedCount;

        if (accepted != 0)
        {
            OrWindow(state.Started, packet.PointOffset, accepted);
            RefreshCounters(state);
            newPointsMask = accepted;
            return ApplyStatus.Accepted;
        }
        if (anySuppressed) return ApplyStatus.Tombstoned;
        DuplicateCount++;
        return ApplyStatus.Duplicate;
    }

    internal ApplyStatus ApplyEnd(PatternEndPacket packet, out ulong newlyEndedMask)
    {
        newlyEndedMask = 0;
        if (!PatternCodec.IsValidEnd(in packet)) return ApplyStatus.Invalid;
        if (packet.Epoch != currentEpoch)
        {
            StaleCount++;
            return ApplyStatus.StaleEpoch;
        }

        var state = GetOrCreate(packet.BatchId);
        ulong alreadyEnded = ReadWindow(state.Tombstoned, packet.PointOffset);
        ulong freshEnd = packet.EndMask & ~alreadyEnded;
        if (freshEnd == 0)
        {
            DuplicateCount++;
            return ApplyStatus.Duplicate;
        }

        OrWindow(state.Tombstoned, packet.PointOffset, freshEnd);
        RefreshCounters(state);
        newlyEndedMask = freshEnd;
        return ApplyStatus.Accepted;
    }

    private BatchState GetOrCreate(uint batchId)
    {
        if (batches.TryGetValue(batchId, out var existing)) return existing;
        if (batches.Count >= maxBatches) EvictOne();
        var state = new BatchState(batchId);
        state.OrderNode = order.AddLast(batchId);
        batches.Add(batchId, state);
        return state;
    }

    private void RefreshCounters(BatchState state)
    {
        bool active = state.HasAnyActive;
        if (active != state.IsActive)
        {
            state.IsActive = active;
            ActiveBatchCount += active ? 1 : -1;
        }
        bool tombstoned = state.HasAnyTombstone;
        if (tombstoned != state.HasTombstone)
        {
            state.HasTombstone = tombstoned;
            TombstoneCount += tombstoned ? 1 : -1;
        }
    }

    private void EvictOne()
    {
        BatchState? candidate = null;
        for (var node = order.First; node != null; node = node.Next)
        {
            var state = batches[node.Value];
            if (!state.IsActive && state.IsFinalSeen)
            {
                candidate = state;
                break;
            }
            if (!state.IsActive && candidate == null) candidate = state;
        }
        candidate ??= batches[order.First!.Value];
        if (candidate.IsActive) ActiveBatchCount--;
        if (candidate.HasTombstone) TombstoneCount--;
        order.Remove(candidate.OrderNode);
        batches.Remove(candidate.BatchId);
    }

    private static ulong ReadWindow(ulong[] bits, byte offset)
    {
        int word = offset >> 6;
        int shift = offset & 63;
        if (shift == 0) return bits[word];
        ulong low = bits[word] >> shift;
        ulong high = word + 1 < bits.Length ? bits[word + 1] << (64 - shift) : 0UL;
        return low | high;
    }

    private static void OrWindow(ulong[] bits, byte offset, ulong mask)
    {
        int word = offset >> 6;
        int shift = offset & 63;
        if (shift == 0)
        {
            bits[word] |= mask;
            return;
        }
        bits[word] |= mask << shift;
        if (word + 1 < bits.Length) bits[word + 1] |= mask >> (64 - shift);
    }
}
#endif
