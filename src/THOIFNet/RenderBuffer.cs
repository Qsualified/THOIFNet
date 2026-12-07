#nullable enable
using System.Collections.Generic;
using UnityEngine;

namespace THOIFNet;

internal struct RenderPose
{
    internal Vector3 Position,Scale,ExtraPosition;
    internal Quaternion Rotation;
    internal Color Color;
    internal bool Active,Visible,FlipX,FlipY,Loop;
    internal byte Particles;
    internal string Sprite;
    internal ushort AnimationId;
    internal float AnimationTime,Stamp;
}

internal struct SpriteTimeline
{
    private string current;
    private uint revision;
    private float latestTime;
    private Queue<(float Time,string Sprite)>? pending;

    internal void Reset(float birthTime,string sprite)
    {
        pending?.Clear();
        current=sprite;latestTime=birthTime;revision=0;
    }

    internal bool Push(uint version,float time,string sprite,float deathTime)
    {
        if(!Protocol.Newer(version,revision) || time<latestTime || time>=deathTime) return false;
        revision=version;latestTime=time;
        pending ??= new Queue<(float,string)>();
        pending.Enqueue((time,sprite));
        return true;
    }

    internal string Sample(float playback)
    {
        while(pending!=null && pending.Count>0 && pending.Peek().Time<=playback)
            current=pending.Dequeue().Sprite;
        return current;
    }
}

internal sealed class PoseBuffer : PoseHistory<RenderPose>
{
    internal PoseBuffer(int capacity=PoseHistory.OrdinaryCapacity):base(capacity) {}

    internal static bool IsCritical(EntityKind kind,int beamCount,bool flightTrail)=>
        kind is EntityKind.Player or EntityKind.Boss || beamCount>0 || kind==EntityKind.BattleVisual && flightTrail;

    internal static bool PrepareForSpawn(PoseBuffer[] buffers,int capacity)
    {
        bool repaired=false;
        for(var i=0;i<buffers.Length;i++)
        {
            var buffer=buffers[i];
            if(buffer==null) buffers[i]=new PoseBuffer(capacity);
            else if(buffer.Capacity!=capacity)
            {
                buffers[i]=new PoseBuffer(capacity);
                repaired=true;
            }
            else buffer.Clear();
        }
        return repaired;
    }

    internal void PushSparse(float time,RenderPose pose,float interval)
    {
        if(Ready && LatestTime<time-interval) Push(time-interval,Latest);
        Push(time,pose);
    }
    internal void Push(float time,RenderPose pose)
    {
        pose.Stamp=time;
        Store(time,pose);
    }
    internal RenderPose Sample(float time)
    {
        if(count<2) return Latest;
        var oldest=Oldest;
        if(time<=times[oldest]) return poses[oldest];
        var previous=oldest;
        for(var n=1;n<count;n++)
        {
            var next=(oldest+n)%Capacity;
            if(time<=times[next]) return Interpolate(poses[previous],poses[next],(time-times[previous])/(times[next]-times[previous]));
            previous=next;
        }
        var before=(head+Capacity-1)%Capacity;var delta=times[head]-times[before];
        var extra=Mathf.Min(PoseHistory.ExtrapolationLimit,Mathf.Max(0,time-times[head]));
        var result=poses[head];
        if(delta>0)
        {
            result.Position+=(poses[head].Position-poses[before].Position)*(extra/delta);
            if(result.AnimationId==poses[before].AnimationId)
                result.AnimationTime+=Mathf.Max(0,poses[head].AnimationTime-poses[before].AnimationTime)*(extra/delta);
        }
        return result;
    }
    internal string SpriteAt(float time)
    {
        if(!Ready) return "";
        var index=head;
        for(var n=1;n<count && time<times[index];n++) index=(index+Capacity-1)%Capacity;
        return poses[index].Sprite;
    }
    private static RenderPose Interpolate(RenderPose a,RenderPose b,float t)
    {
        var p=t<1?a:b;
        p.Position=Vector3.LerpUnclamped(a.Position,b.Position,t);p.Rotation=a.Rotation.Equals(b.Rotation)?a.Rotation:Quaternion.SlerpUnclamped(a.Rotation,b.Rotation,t);p.Scale=Vector3.LerpUnclamped(a.Scale,b.Scale,t);p.Color=Color.LerpUnclamped(a.Color,b.Color,t);p.ExtraPosition=Vector3.LerpUnclamped(a.ExtraPosition,b.ExtraPosition,t);
        if(a.AnimationId==b.AnimationId) p.AnimationTime=Mathf.Lerp(a.AnimationTime,b.AnimationTime,t);
        return p;
    }
}
