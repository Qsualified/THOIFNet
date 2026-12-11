#if THOIFNET_TEST
using System;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal static class HudPositionTest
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
        Protocol.Require(r,32);
        uint incomingEpoch=r.GetUInt(),incomingTick=r.GetUInt();
        var first=new Vector3(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r));
        var second=new Vector3(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r));
        if(!enabled || incomingEpoch!=room.Epoch ||
            session==room && epoch==incomingEpoch && !Protocol.Newer(incomingTick,tick)) return;
        session=room;epoch=incomingEpoch;tick=incomingTick;
        Players[0]=first;Players[1]=second;
    }
}
#endif
