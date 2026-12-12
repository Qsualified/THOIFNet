using System;

namespace THOIFNet;

internal readonly struct PoseBufferObservation
{
    internal readonly bool Ready,BeforeOldest,Underflow;
    internal readonly float HistorySpanMs,FrozenMs,StateAgeMs,ExtrapolatedMs;

    internal PoseBufferObservation(float playback,float hostNow,float oldest,float latest,int count)
    {
        Ready=count>0;
        BeforeOldest=Ready && playback<oldest;
        Underflow=!Ready || playback>latest;
        HistorySpanMs=(latest-oldest)*1000;
        FrozenMs=Ready?Math.Max(0,playback-latest-(count>1?PoseHistory.ExtrapolationLimit:0))*1000:0;
        ExtrapolatedMs=Ready?Math.Max(0,(playback-latest)*1000-FrozenMs):0;
        StateAgeMs=Ready?Math.Max(0,hostNow-latest)*1000:0;
    }
}

internal static class PoseHistory
{
    internal const int OrdinaryCapacity=8,CriticalCapacity=16;
    internal const float ExtrapolationLimit=.1f;
}

internal class PoseHistory<T> where T:struct
{
    protected readonly T[] poses;
    protected readonly float[] times;
    protected int head,count;
    internal int Capacity=>poses.Length;
    protected int Oldest=>(head-count+Capacity+1)%Capacity;
    internal bool Ready=>count>0;
    internal float LatestTime=>Ready?times[head]:0;
    internal T Latest=>Ready?poses[head]:default;

    internal PoseHistory(int capacity=PoseHistory.OrdinaryCapacity)
    {
        poses=new T[capacity];
        times=new float[capacity];
    }

    internal void Clear() {count=0;head=0;}
    internal PoseBufferObservation Observe(float playback,float hostNow)=>
        Ready?new PoseBufferObservation(playback,hostNow,times[Oldest],times[head],count):
            new PoseBufferObservation(playback,hostNow,0,0,0);

    internal void Store(float time,T pose)
    {
        if(count>0 && time<times[head]) return;
        if(count>0 && time==times[head]) {poses[head]=pose;return;}
        head=(head+1)%Capacity;poses[head]=pose;times[head]=time;count=Math.Min(Capacity,count+1);
    }
}
