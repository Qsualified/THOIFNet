using System;
using System.Diagnostics;

namespace THOIFNet;

internal sealed class NetworkTiming
{
    private readonly bool[] received=new bool[512];
    private uint highest,firstSequence;
    private bool hasPacket,hasClock;
    private long finalized,missing;
    private float offset,targetOffset,lastHost,lastArrival,renderTime,lastAdvance,snapshotInterval;
    private int lastRtt;
    private float recentTransit,baselineTransit;
    internal byte DelayGrowthMs=>(byte)Math.Min(255f,Math.Max(0f,(recentTransit-baselineTransit)*1000f));
    private float guestOffsetUpper,guestLastArrival,guestLastSample,guestJitter;
    private int guestClockSamples;
    internal float BufferSeconds=.045f, JitterSeconds,MaxGapSeconds;
    internal float SnapshotAge;
    internal int CameraSamples,PredictionSamples;
    internal double EstimatedLoss=>finalized==0?0:100.0*missing/finalized;
    internal float RenderTime=>renderTime;
    internal float HostNow(float local)=>local+offset;
    // Begin() resets the per-round counters elsewhere; without this the loss/jitter/snapshot
    // estimates carried the previous round into the next one.
    internal void Reset()
    {
        Array.Clear(received,0,received.Length);
        highest=0;firstSequence=0;hasPacket=false;hasClock=false;finalized=0;missing=0;
        offset=0;targetOffset=0;lastHost=0;lastArrival=0;renderTime=0;lastAdvance=0;
        BufferSeconds=.045f;JitterSeconds=0;MaxGapSeconds=0;SnapshotAge=0;
        CameraSamples=PredictionSamples=0;
        lastRtt=0;snapshotInterval=1f/60;
        recentTransit=baselineTransit=0;
        guestOffsetUpper=guestLastArrival=guestLastSample=guestJitter=0;guestClockSamples=0;
    }
    internal void ObservePacket(uint sequence)
    {
        if(!hasPacket) {hasPacket=true;highest=sequence;firstSequence=sequence;received[sequence%512]=true;return;}
        if(Protocol.Newer(sequence,highest))
        {
            var steps=Math.Min(unchecked(sequence-highest),4096u);
            for(uint i=1;i<=steps;i++)
            {
                var n=unchecked(highest+i);
                if(unchecked(n-firstSequence)>=512) {finalized++;if(!received[n%512]) missing++;}
                received[n%512]=false;
            }
            highest=sequence;
        }
        if(unchecked(highest-sequence)<512) received[sequence%512]=true;
    }
    // Unity and LiteNetLib both use monotonic clocks, but with different origins.
    internal static float SocketTime(long socketTicks,long originTicks,double originSeconds) =>
        (float)(originSeconds+(socketTicks-originTicks)/(double)Stopwatch.Frequency);

    internal void ObserveGuestClock(float sampled,float arrival)
    {
        if(guestClockSamples>0 && (sampled<=guestLastSample || arrival<guestLastArrival)) return;
        // Arrival gives an upper bound on guest-to-host offset: upstream delay is nonnegative.
        // A delayed packet can only loosen its own bound, including on asymmetric links.
        var bound=arrival-sampled;
        if(guestClockSamples>0)
        {
            var elapsed=arrival-guestLastArrival;
            bound=Math.Min(bound,guestOffsetUpper+elapsed*.001f);
            var jitter=Math.Abs(elapsed-(sampled-guestLastSample));
            guestJitter+=(jitter-guestJitter)*(jitter>guestJitter?.16f:.06f);
        }
        guestOffsetUpper=bound;guestLastArrival=arrival;guestLastSample=sampled;
        guestClockSamples=Math.Min(3,guestClockSamples+1);
    }

    internal float GuestAgeLowerBound(float sampled,float arrival,float now)
    {
        var residence=now-arrival;
        if(guestClockSamples<3) return residence;
        // Include drift (1 ms/s), clock granularity and the measured interarrival jitter.
        var error=.010f+Math.Abs(sampled-guestLastSample)*.001f+guestJitter;
        return Math.Max(residence,now-(sampled+guestOffsetUpper)-error);
    }

    internal void ObservePrediction(float host,float arrival,int rtt)
    {
        PredictionSamples++;
        // Seed input replay before the first image, without advancing playback.
        if(!hasClock) offset=host+rtt*.0005f-arrival;
    }

    internal void ObserveClock(float host,float local,int rtt)
    {
        // Only a newer camera header can update its arrival cadence.
        if(hasClock && (host<=lastHost || local<lastArrival)) return;
        CameraSamples++;
        // Both averages include the same clock offset. Their difference
        // measures rising downlink delay over ~4 vs ~120 camera headers.
        float transit=local-host;
        if(!hasClock) recentTransit=baselineTransit=transit;
        else
        {
            recentTransit+=(transit-recentTransit)*.25f;
            baselineTransit+=(transit-baselineTransit)/120;
        }
        var measured=host+rtt*.0005f-local;
        if(!hasClock)
        {
            BufferSeconds=Math.Min(.18f,rtt*.0005f+2f/60);
            offset=targetOffset=measured;renderTime=local+offset-BufferSeconds;
            lastAdvance=local;hasClock=true;lastRtt=rtt;snapshotInterval=1f/60;
        }
        else
        {
            var gap=local-lastArrival;MaxGapSeconds=Math.Max(MaxGapSeconds,gap);
            var interval=host-lastHost;
            snapshotInterval+=(Math.Min(interval,.12f)-snapshotInterval)*.1f;
            var jitter=Math.Abs(gap-interval);
            JitterSeconds+=(jitter-JitterSeconds)*(jitter>JitterSeconds?.16f:.06f);
            targetOffset+=(measured-targetOffset)*(Math.Abs(rtt-lastRtt)>=15?.6f:.12f);
            lastRtt=rtt;
        }
        lastHost=host;lastArrival=local;
    }
    internal void Advance(float local)
    {
        if(!hasClock) return;
        // Use elapsed clock time once. Unity's frame delta may include work
        // already elapsed before the first clock sample or the previous poll.
        var delta=Math.Max(0,local-lastAdvance);lastAdvance=local;
        var clockStep=delta*.35f;
        offset+=Math.Max(-clockStep,Math.Min(clockStep,targetOffset-offset));
        // HostNow includes half the RTT. Playback needs that transit time plus the
        // camera cadence, or it runs ahead of every snapshot on a stable WAN.
        var headroom=Math.Max(.030f,2*snapshotInterval+2.5f*JitterSeconds);
        var target=Math.Min(.18f,lastRtt*.0005f+headroom);
        var maxStep=delta*(target>BufferSeconds?.35f:.025f);
        BufferSeconds+=Math.Max(-maxStep,Math.Min(maxStep,target-BufferSeconds));
        // The render clock stays monotonic while catching up to a new RTT or jitter buffer.
        var desired=local+offset-BufferSeconds;
        var advance=Math.Max(delta*.55f,Math.Min(delta*1.45f,desired-renderTime));
        renderTime+=advance;
        SnapshotAge=Math.Max(0,local+offset-lastHost);
    }
}
