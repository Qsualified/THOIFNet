using System;
using System.Diagnostics;
using System.Linq;

namespace THOIFNet;

internal enum ReplicaCreationStage {ResourceReady,TemplateSanitize,Instantiate,NodeBind,SpineInit,FirstMesh,Activate}

internal sealed class ReplicaCreationProfile
{
    private struct Timing
    {
        internal long Count,Total,Max;
        internal void Add(long ticks) {Count++;Total+=ticks;Max=Math.Max(Max,ticks);}
        internal object Report=>new {Samples=Count,TotalMs=Ms(Total),AverageMs=Count==0?(double?)null:Ms(Total)/Count,
            MaxMs=Count==0?(double?)null:Ms(Max)};
    }

    private static readonly ReplicaCreationStage[] stages=(ReplicaCreationStage[])Enum.GetValues(typeof(ReplicaCreationStage));
    private readonly Timing[] timings=new Timing[stages.Length];
    private Timing tasks,warmTasks,resourceWait;
    private long longTasks,longWarmTasks;
    internal readonly string Key;
    internal string Prefab="";
    internal long Hits,ColdMisses,Prebuilt,PrebuiltHits;
    internal int PeakIdle;
    internal long TotalTicks=>tasks.Total;
    internal long LongTasks=>longTasks;
    internal ReplicaCreationProfile(string key) {Key=key;}
    private static double Ms(long ticks)=>ticks*1000d/Stopwatch.Frequency;
    internal long Stage(ReplicaCreationStage stage,long ticks) {timings[(int)stage].Add(ticks);return ticks;}
    internal long StageTotal(ReplicaCreationStage stage)=>timings[(int)stage].Total;
    internal void ResourceWait(long ticks)=>resourceWait.Add(ticks);
    internal void Task(long ticks,bool warm=false)
    {
        if(warm) {warmTasks.Add(ticks);if(Ms(ticks)>16.7) longWarmTasks++;}
        else {tasks.Add(ticks);if(Ms(ticks)>16.7) longTasks++;}
    }
    internal object Report=>new {Key,Prefab,Hits,ColdMisses,Prebuilt,PrebuiltHits,PeakIdle,Tasks=tasks.Report,
        Over16_7Ms=longTasks,WarmTasks=warmTasks.Report,WarmOver16_7Ms=longWarmTasks,ResourceWaitMs=resourceWait.Report,
        Stages=stages.ToDictionary(stage=>stage.ToString(),stage=>timings[(int)stage].Report)};
}
