#if THOIFNET_TEST
using System;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal static partial class HudPositionTest
{
    internal static readonly Vector3[] Players=new Vector3[2];
    private static readonly bool enabled=LaserTest.Enabled || HeroCampTest.Enabled &&
        Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Experience";
    private static uint epoch,tick;
    private static NetworkSession? session;

    internal static void Send(NetworkSession room,uint revision)
    {
        if(!enabled) return;
        var w=room.BeginMessage(Message.TestHudPositions);
        w.Put(room.Epoch);w.Put(revision);
        for(int i=0;i<2;i++)
        {
            var position=ActorContexts.Actors[i].Player.transform.position;
            w.Put(position.x);w.Put(position.y);w.Put(position.z);
        }
        room.SendLatestWritten(Message.TestHudPositions);
    }

    internal static void Read(NetDataReader r,NetworkSession room)
    {
        uint? previous = session == room && epoch == room.Epoch ? tick : null;
        if (!TryReadPositions(r, room.Epoch, previous, out uint next, out var first, out var second) || !enabled)
            return;
        session=room;
        epoch=room.Epoch;
        tick=next;
        Players[0]=new Vector3(first.X,first.Y,first.Z);
        Players[1]=new Vector3(second.X,second.Y,second.Z);
    }
}
#endif
