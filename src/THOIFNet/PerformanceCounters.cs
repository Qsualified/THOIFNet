#nullable enable
using System;

namespace THOIFNet;

internal struct Metric
{
    private long count;
    private double sum;
    private float max;

    internal void Record(float value)
    {
        count++;
        sum+=value;
        max=Math.Max(max,value);
    }

    internal object Report=>new {Samples=count,Average=count==0?(double?)null:sum/count,Max=count==0?(float?)null:max};
}

// Count a frame once per category, even when several renderers share the same pose.
internal struct PlaybackFrame
{
    internal int Samples,Missing;
    internal float ExtrapolatedMs,FrozenMs;
    internal void Record(PoseBufferObservation sample)
    {
        if(!sample.Ready || sample.BeforeOldest) {Missing++;return;}
        Samples++;
        ExtrapolatedMs=Math.Max(ExtrapolatedMs,sample.ExtrapolatedMs);
        FrozenMs=Math.Max(FrozenMs,sample.FrozenMs);
    }
}

internal struct RenderMetrics
{
    private long samples,beforeOldest,underflow;
    private Metric history,freeze,age,birthToVisible,receiveToVisible,receiveToCreate;
    private FrameHistogram? criticalBirths;

    internal void Record(PoseBufferObservation observation)
    {
        samples++;
        if(observation.BeforeOldest) beforeOldest++;
        if(observation.Underflow) underflow++;
        if(!observation.Ready) return;
        history.Record(observation.HistorySpanMs);
        freeze.Record(observation.FrozenMs);
        age.Record(observation.StateAgeMs);
    }

    internal void Visible(float estimatedBirthMs,float localMs,bool critical=false)
    {
        birthToVisible.Record(estimatedBirthMs);
        receiveToVisible.Record(localMs);
        if(critical) (criticalBirths??=new FrameHistogram()).Record(estimatedBirthMs);
    }

    internal void Created(float localMs)=>receiveToCreate.Record(localMs);

    internal object Report=>new {Samples=samples,BeforeOldest=beforeOldest,Underflow=underflow,HistorySpanMs=history.Report,
        FrozenMs=freeze.Report,StateAgeMs=age.Report,SpawnToVisibleMs=birthToVisible.Report,
        CriticalSpawnToVisibleP95Ms=criticalBirths?.UpperP95,
        SpawnDecodeToVisibleMs=receiveToVisible.Report,SpawnDecodeToCreateMs=receiveToCreate.Report};
}

internal struct PoseSlotCounts
{
    private int criticalNodes,ordinaryNodes,criticalSlots,ordinarySlots,capacityMismatches;

    internal void Record(bool critical,int capacity)
    {
        if(critical) {criticalNodes++;criticalSlots+=capacity;}
        else {ordinaryNodes++;ordinarySlots+=capacity;}
        if(capacity!=(critical?PoseHistory.CriticalCapacity:PoseHistory.OrdinaryCapacity)) capacityMismatches++;
    }

    internal object Report=>new {CriticalNodes=criticalNodes,CriticalSlots=criticalSlots,
        OrdinaryNodes=ordinaryNodes,OrdinarySlots=ordinarySlots,TotalSlots=criticalSlots+ordinarySlots,
        CapacityMismatches=capacityMismatches};
}

internal sealed class FrameHistogram
{
    // Resolution is 0.25 ms below 256 ms; the last bucket collects the tail.
    private readonly long[] bins=new long[1025];
    private long count,over16,over33,over50;
    private float max;

    internal void Record(float ms)
    {
        bins[(int)(Math.Min(256,ms)*4)]++;
        count++;
        if(ms>16.7f) over16++;
        if(ms>33.3f) over33++;
        if(ms>50) over50++;
        max=Math.Max(max,ms);
    }

    private float? Percentile(double fraction,bool nearestRank=false)
    {
        if(count==0) return null;
        var rank=nearestRank?(long)Math.Ceiling(count*fraction)-1:(long)((count-1)*fraction);
        for(var i=0;i<bins.Length;i++)
        {
            rank-=bins[i];
            if(rank<0) return i*.25f;
        }
        throw new InvalidOperationException("Frame histogram count differs from its bins");
    }

    internal float? UpperP95=>Percentile(.95,nearestRank:true);
    internal object Report=>new {Frames=count,P50=Percentile(.50),P95=Percentile(.95),P99=Percentile(.99),
        Over16_7Ms=over16,Over33_3Ms=over33,Over50Ms=over50,Max=count==0?(float?)null:max};
}
