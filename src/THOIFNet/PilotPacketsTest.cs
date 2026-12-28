#if THOIFNET_TEST
using System;
using System.IO;
using LiteNetLib.Utils;

namespace THOIFNet;

// Wire formats for isolated drivers. The offline tests link this file directly.
internal sealed partial class MovementPilotTest
{
    internal static int ReadBarrier(NetDataReader reader, int previous, int last, string scenario)
    {
        if (reader.AvailableBytes != 1) throw new InvalidDataException(scenario + " barrier size");
        int next = reader.GetByte();
        if (next != previous + 1 || next > last) throw new InvalidDataException(scenario + " barrier order");
        return next;
    }

    // Both the Youmu blade recording and the generic collider test use this frame.
    // Parse the entire packet before creating a Unity object or changing a transform.
    internal readonly struct ShapeFrame
    {
        internal readonly int Index, Step;
        internal readonly byte Kind;
        internal readonly float Angle;
        internal readonly (float X, float Y) Position, Scale, Offset, Dimensions, Center, Size;

        internal ShapeFrame(NetDataReader reader, bool blade)
        {
            if (reader.AvailableBytes != 61) throw new InvalidDataException("Invalid collider frame size");
            Index = reader.GetInt();
            Step = reader.GetInt();
            Kind = reader.GetByte();
            if (Index < 1 || Kind is < 1 or > 4 || blade && (Index > 2 || Kind != Index))
                throw new InvalidDataException("Invalid collider index or kind");
            Position = ReadPair();
            Angle = Protocol.Float(reader);
            Scale = ReadPair();
            Offset = ReadPair();
            Dimensions = ReadPair();
            Center = ReadPair();
            Size = ReadPair();

            (float, float) ReadPair() => (Protocol.Float(reader), Protocol.Float(reader));
        }

        internal void CheckOrder(int previousIndex, int previousStep, byte previousKind)
        {
            if (Index == previousIndex)
            {
                if (Step != previousStep + 1 || Kind != previousKind)
                    throw new InvalidDataException("Missing collider step or changed shape");
            }
            else if (Index != previousIndex + 1) throw new InvalidDataException("Skipped collider case");
        }
    }

    internal enum DropMode : byte { Unique, PerPlayer, PersonalOnly }
    internal enum DropOutcome : byte { Grant, DenyAlreadyClaimed, DenyIneligible, DenyNotOwner, DenyRetired }

    internal sealed partial class DropRecord
    {
        internal readonly int Id;
        internal readonly DropMode Mode;
        internal readonly byte Owner;
        internal int ClaimedMask { get; private set; }
        internal int Winner { get; private set; }
        internal DropRecord(int id)
        {
            Id=id;
            Mode=id switch {4=>DropMode.PerPlayer,5=>DropMode.PersonalOnly,_=>DropMode.Unique};
            Owner=(byte)(id is 1 or 5?2:0);
        }

        internal DropOutcome Claim(int player, bool available, bool ineligible)
        {
            if (player is not (1 or 2)) throw new InvalidDataException("Invalid pickup player");
            if (Mode == DropMode.PersonalOnly && player != Owner) return DropOutcome.DenyNotOwner;
            int bit = 1 << (player - 1);
            if ((ClaimedMask & bit) != 0 || Mode == DropMode.Unique && Winner != 0)
                return DropOutcome.DenyAlreadyClaimed;
            if (!available) return DropOutcome.DenyRetired;
            if (ineligible) return DropOutcome.DenyIneligible;
            ClaimedMask |= bit;
            if (Mode == DropMode.Unique) Winner = player;
            return DropOutcome.Grant;
        }
    }
}

internal static partial class ArenaDualTest
{
    internal enum Cue : byte { Fire = 1, Credited, ClipFire, Clipped, Paused, Retried, Camp }

    internal static Cue ReadCue(NetDataReader reader, uint epoch, bool host, Cue received)
    {
        if (reader.AvailableBytes != 5) throw new InvalidDataException("Invalid Boss test cue size");
        uint incoming = reader.GetUInt();
        var cue = (Cue)reader.GetByte();
        if (incoming != epoch || host == (cue is Cue.Fire or Cue.ClipFire) || cue <= received || cue > Cue.Camp)
            throw new InvalidDataException("Unexpected Boss test cue " + cue);
        return cue;
    }
}

internal static partial class HudPositionTest
{
    internal static bool TryReadPositions(NetDataReader reader, uint epoch, uint? previous, out uint tick,
        out (float X,float Y,float Z) first, out (float X,float Y,float Z) second)
    {
        if (reader.AvailableBytes != 32) throw new InvalidDataException("Invalid HUD position size");
        uint incoming = reader.GetUInt();
        tick = reader.GetUInt();
        first = (Protocol.Float(reader),Protocol.Float(reader),Protocol.Float(reader));
        second = (Protocol.Float(reader),Protocol.Float(reader),Protocol.Float(reader));
        return incoming == epoch && (!previous.HasValue || Protocol.Newer(tick, previous.Value));
    }
}

internal static partial class ClownpiecePatternTest
{
    internal readonly struct ProxyHitPacket
    {
        internal readonly uint Epoch,HitId,BatchId;
        internal readonly int PointIndex,HostStep,Amount;
        internal ProxyHitPacket(uint epoch,uint hitId,uint batchId,int pointIndex,int hostStep,int amount)
        {Epoch=epoch;HitId=hitId;BatchId=batchId;PointIndex=pointIndex;HostStep=hostStep;Amount=amount;}
    }
    internal const int ProxyHitPacketSize=24;
    internal static bool TryReadProxyHit(NetDataReader r,out ProxyHitPacket packet)
    {
        packet=default;
        if(r.AvailableBytes!=ProxyHitPacketSize) return false;
        uint epoch=r.GetUInt(),hitId=r.GetUInt(),batchId=r.GetUInt();
        int point=r.GetInt(),hostStep=r.GetInt(),amount=r.GetInt();
        if(amount<=0 || amount>100) return false;
        packet=new ProxyHitPacket(epoch,hitId,batchId,point,hostStep,amount);
        return true;
    }
}

internal enum DerivedEventKind : byte
{
    MotherSpawn=1,
    MotherEnd=2,
    CloneSpawn=3,
    CloneEnd=4,
    LaserWarn=5,
    LaserBody=6,
    LaserEnd=7,
    BombEffect=8,
    VisualEffect=9,
    MotherPose=10,
    LaserProbe=11
}

internal readonly struct DerivedPacket
{
    internal readonly uint Epoch,EntityId;
    internal readonly int HostStep;
    internal readonly DerivedEventKind Kind;
    internal readonly byte Variant,Flags;
    internal readonly float F0,F1,F2,F3;

    internal DerivedPacket(uint epoch,DerivedEventKind kind,uint entityId,int hostStep,byte variant=0,byte flags=0,float f0=0f,float f1=0f,float f2=0f,float f3=0f)
    {
        Epoch=epoch;Kind=kind;EntityId=entityId;HostStep=hostStep;Variant=variant;Flags=flags;
        F0=f0;F1=f1;F2=f2;F3=f3;
    }
}

internal static class DerivedCodec
{
    internal const int PacketSize=4+1+4+4+1+1+16;

    internal static void Write(NetDataWriter w,in DerivedPacket p)
    {
        w.Put(p.Epoch);w.Put((byte)p.Kind);w.Put(p.EntityId);w.Put(p.HostStep);
        w.Put(p.Variant);w.Put(p.Flags);
        w.Put(p.F0);w.Put(p.F1);w.Put(p.F2);w.Put(p.F3);
    }

    internal static bool TryRead(NetDataReader r,out DerivedPacket p)
    {
        p=default;
        if(r.AvailableBytes!=PacketSize) return false;
        uint epoch=r.GetUInt();
        var kind=(DerivedEventKind)r.GetByte();
        uint id=r.GetUInt();
        int hostStep=r.GetInt();
        byte variant=r.GetByte(),flags=r.GetByte();
        float f0=r.GetFloat(),f1=r.GetFloat(),f2=r.GetFloat(),f3=r.GetFloat();
        if(kind<DerivedEventKind.MotherSpawn || kind>DerivedEventKind.LaserProbe) return false;
        if(float.IsNaN(f0) || float.IsInfinity(f0) || float.IsNaN(f1) || float.IsInfinity(f1) ||
            float.IsNaN(f2) || float.IsInfinity(f2) || float.IsNaN(f3) || float.IsInfinity(f3)) return false;
        p=new DerivedPacket(epoch,kind,id,hostStep,variant,flags,f0,f1,f2,f3);
        return true;
    }
}
#endif
