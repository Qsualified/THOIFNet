using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BepInEx;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Profiling;
using UnityEngine;

namespace THOIFNet;

internal static class Performance
{
    private struct Sample
    {
        public float FrameMs,WallFrameMs,ContextMs,SyncMs,Time,MainThreadMs,SnapshotAgeMs,JitterMs,BufferMs;
        public int ReliableQueue;
        public long Allocated;
        public int Entities,Stage,Rtt,Switches;
        public uint Round,Visit;
        public int Level;
        public bool Moving,Eligible;
        public PlaybackFrame Camera,P1,P2,Boss,Bullets;
        public float? DirectionFeedbackMs;
        public byte Phase;
        public bool Legacy;
        public float DecodeMs,CreationMs,PoseMs,SkeletonMs,ParticleMs,BackgroundMs,HudMs,QueueWaitMs,ExtrapolationMs,Correction;
        public int Gc0,Gc1,Gc2,Starved,Corrections,QueueLength,ShakeTasks;
        public float CameraX,CameraY,ShakeX,ShakeY,LastHit;
        public float CpuMs,GpuMs;
    }
    // Keep the same rolling window, without reserving a long battle at startup.
    private const int SampleCapacity=36000,BlockSize=1000;
    private static readonly Sample[][] blocks=new Sample[SampleCapacity/BlockSize][];

    private static ref Sample FrameAt(int sequence)
    {
        int index=sequence%SampleCapacity;
        var block=blocks[index/BlockSize]??=new Sample[BlockSize];
        return ref block[index%BlockSize];
    }
    private static int count,lastSavedCount=-1,startGc;
    private const int SegmentSeconds=60;
    private static readonly (int Index,FrameHistogram Frames)[] frameSegments=new (int,FrameHistogram)[128];
    private static FrameHistogram allFrames=new();
    private static float firstFrameTime,nextBaselineSample;
    private static readonly PerformanceReportQueue saves=new();
    private static long startHeap,lastFrameTick;
    private static Func<long>? allocated;
    private static long lastAllocated;
    private static ProfilerRecorder gc,mainThread,memory,cpu,gpu;
    private static float nextSummary,lastSummaryTime;
    private static long lastSent,lastReceived;
    private static double peakSendMbps,peakReceiveMbps;
    internal static long ContextTicks,SyncTicks;
    internal static long DecodeTicks,CreationTicks,PoseTicks,SkeletonTicks,ParticleTicks,BackgroundTicks,HudTicks;
    internal static float QueueWaitMs,ExtrapolationMs,Correction;
    internal static int Starved,Corrections;
    internal static PlaybackFrame CameraFrame,P1Frame,P2Frame,BossFrame,BulletFrame;
    internal static float? DirectionFeedbackMs;
    private static int lastGc0,lastGc1,lastGc2;
    internal static byte Phase
    {
        get
        {
            if(CoopSession.Starting) return 0;
            if(CoopSession.Finished) return 5;
            if(Time.timeScale==0) return 4;
            if(!CoopSession.Host) {var hud=NetworkSession.Instance!.World.Hud;return hud.Ready?hud.Phase:(byte)1;}
            var boss=Boss.Instance;
            return boss==null || !boss.InCombat?(byte)1:boss.Nexting?(byte)3:(byte)2;
        }
    }
    internal static int ContextSwitches;
    internal static string Summary="";
    internal static string Label=Plugin.Version;
    internal static void Initialize()
    {
        gc=ProfilerRecorder.StartNew(ProfilerCategory.Memory,"GC Allocated In Frame");
        mainThread=ProfilerRecorder.StartNew(ProfilerCategory.Internal,"Main Thread");
        memory=ProfilerRecorder.StartNew(ProfilerCategory.Memory,"System Used Memory");
        cpu=ProfilerRecorder.StartNew(ProfilerCategory.Render,"CPU Total Frame Time");
        gpu=ProfilerRecorder.StartNew(ProfilerCategory.Render,"GPU Frame Time");
        var method=typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread",Type.EmptyTypes);
        if(method!=null) {allocated=(Func<long>)Delegate.CreateDelegate(typeof(Func<long>),method);var before=allocated();var probe=new byte[1024];var after=allocated();GC.KeepAlive(probe);
            if(after<=before) allocated=null;else lastAllocated=after;}
        Plugin.Log.LogInfo("Performance recorder: GC counter available="+gc.Valid+" allocation counter="+(allocated!=null)+" mainThread="+mainThread.Valid+" memory="+memory.Valid);
        lastFrameTick=Stopwatch.GetTimestamp();
        lastGc0=GC.CollectionCount(0);lastGc1=GC.CollectionCount(1);lastGc2=GC.CollectionCount(2);
    }
    internal static void Tick(bool showDiagnostics)
    {
#if THOIFNET_TEST
        if(HeroCampStabilityTest.Sampling) HeroCampStabilityTest.MeasureFrame(Ms(SkeletonTicks),Corrections,Correction,Starved);
        if(Wp0MeasurementTest.Enabled)
        {
            Wp0MeasurementTest.Context=ContextTicks;
            Wp0MeasurementTest.Switches=ContextSwitches;
            Wp0MeasurementTest.Sync=SyncTicks;
            Wp0MeasurementTest.Pose=PoseTicks;
            Wp0MeasurementTest.Particle=ParticleTicks;
            Wp0MeasurementTest.Skeleton=SkeletonTicks;
        }
#endif
        var now=Stopwatch.GetTimestamp();var wallFrameMs=Ms(now-lastFrameTick);lastFrameTick=now;
        var network=NetworkSession.Instance;
        var currentAllocated=allocated?.Invoke()??0;
        var gc0=GC.CollectionCount(0);var gc1=GC.CollectionCount(1);var gc2=GC.CollectionCount(2);
        if(network!=null && network.InBattle && CoopSession.Active)
        {
            var time=Time.realtimeSinceStartup;
            if(count==0) {startGc=GC.CollectionCount(0);startHeap=GC.GetTotalMemory(false);firstFrameTime=time;}
            var segment=(int)((time-firstFrameTime)/SegmentSeconds);
            ref var bucket=ref frameSegments[segment%frameSegments.Length];
            if(bucket.Frames==null || bucket.Index!=segment) bucket=(segment,new FrameHistogram());
            var frameMs=Time.unscaledDeltaTime*1000;
            bucket.Frames.Record(frameMs);
            allFrames.Record(frameMs);
            var stage=CoopSession.Host ? (Boss.Instance!=null?Boss.Instance.CurrentStageIndex+1:0) : network!.World.BossStage;
            var basis=CameraFollow.Instance!=null?CameraFollow.Instance.transform.position:Vector3.zero;
            var shake=Camera.main!=null?Camera.main.transform.position-basis:Vector3.zero;
            var hero=CoopSession.CampScene ?? CoopSession.HeroInFlow;
            byte phase=Phase;
            if(hero?.Level==-1 && phase is not (0 or 4 or 5))
                phase=hero.Camp.Phase==CampPhase.Free?(byte)6:(byte)3;
            FrameAt(count)=new Sample {Round=network.Epoch,Phase=phase,
                Visit=CoopSession.Hero?.Camp.Visit??0,Level=hero?.Level??EncounterCatalog.Level.id,
                Moving=!network.Host && (network.Prediction.Moving || network.Prediction.Dashing),
                Eligible=(phase==2 || phase==6) && !Plugin.Instance.Paused && !Plugin.Instance.GuestPausePreview &&
                    !RoundPresentation.Blocked && CameraFrame.Samples>0,
                Camera=CameraFrame,P1=P1Frame,P2=P2Frame,Boss=BossFrame,Bullets=BulletFrame,DirectionFeedbackMs=DirectionFeedbackMs,
                Legacy=!CoopSession.Starting && !CoopSession.Finished && Time.timeScale>0,
                CpuMs=cpu.Valid && cpu.LastValue>0?cpu.LastValue/1000000f:-1,GpuMs=gpu.Valid && gpu.LastValue>0?gpu.LastValue/1000000f:-1,
                DecodeMs=Ms(DecodeTicks),CreationMs=Ms(CreationTicks),PoseMs=Ms(PoseTicks),SkeletonMs=Ms(SkeletonTicks),ParticleMs=Ms(ParticleTicks),BackgroundMs=Ms(BackgroundTicks),HudMs=Ms(HudTicks),QueueWaitMs=QueueWaitMs,QueueLength=network.World.CreationQueueLength,ExtrapolationMs=ExtrapolationMs,Starved=Starved,Correction=Correction,Corrections=Corrections,Gc0=gc0-lastGc0,Gc1=gc1-lastGc1,Gc2=gc2-lastGc2,CameraX=basis.x,CameraY=basis.y,ShakeX=shake.x,ShakeY=shake.y,ShakeTasks=CameraDiagnostics.TaskCount,LastHit=CameraDiagnostics.LastHit,
                SnapshotAgeMs=network.Timing.SnapshotAge*1000,JitterMs=network.Timing.JitterSeconds*1000,BufferMs=network.Timing.BufferSeconds*1000,ReliableQueue=network.ReliableBacklog,Time=UnityEngine.Time.realtimeSinceStartup,Rtt=network.Ping,Switches=ContextSwitches,MainThreadMs=mainThread.Valid?mainThread.LastValue/1000000f:-1,FrameMs=frameMs,WallFrameMs=wallFrameMs,ContextMs=Ms(ContextTicks),SyncMs=Ms(SyncTicks),Allocated=gc.Valid?gc.LastValue:allocated!=null?currentAllocated-lastAllocated:-1,Entities=network.World.EntityCount,Stage=stage};
            count++;
        }
        lastAllocated=currentAllocated;
        lastGc0=gc0;lastGc1=gc1;lastGc2=gc2;
        ContextTicks=0;SyncTicks=0;ContextSwitches=0;
        CameraFrame=P1Frame=P2Frame=BossFrame=BulletFrame=default;
        DirectionFeedbackMs=null;
        DecodeTicks=0;CreationTicks=0;PoseTicks=0;SkeletonTicks=0;ParticleTicks=0;BackgroundTicks=0;HudTicks=0;QueueWaitMs=0;ExtrapolationMs=0;Correction=0;Corrections=0;Starved=0;
        if(network!=null && Time.realtimeSinceStartup>=nextBaselineSample)
        {
            nextBaselineSample=Time.realtimeSinceStartup+.25f;
            network.ObserveReliableQueues();
            network.World.ObservePool();
        }
        if(Time.realtimeSinceStartup<nextSummary) return;
        nextSummary=Time.realtimeSinceStartup+1;
        var seconds=Time.realtimeSinceStartup-lastSummaryTime;
        var sent=network?.SentBytes??0;var received=network?.ReceivedBytes??0;
        var send=sent>=lastSent?(sent-lastSent)*8.0/Math.Max(seconds,.001)/1000000:0;
        var receive=received>=lastReceived?(received-lastReceived)*8.0/Math.Max(seconds,.001)/1000000:0;
        peakSendMbps=Math.Max(peakSendMbps,send);peakReceiveMbps=Math.Max(peakReceiveMbps,receive);
        lastSent=sent;lastReceived=received;lastSummaryTime=Time.realtimeSinceStartup;
        if(!showDiagnostics) return;
        var take=Math.Min(count,120);double total=0;for(var i=count-take;i<count;i++)total+=FrameAt(i).WallFrameMs;
        Summary=CoopText.Get("debug.stats",take>0?1000/(total/take):1000/wallFrameMs,network?.Ping??0,send,receive);
        if(network is {Host:false})
            Summary+="\n"+CoopText.Get("debug.playback",network.Timing.BufferSeconds*1000,
                network.Timing.JitterSeconds*1000,network.Timing.EstimatedLoss);
    }
    private static float Ms(long ticks)=>(float)(ticks*1000.0/Stopwatch.Frequency);

#if THOIFNET_TEST
    // Unity's Mono version can expose this API without implementing the counter.
    internal static long Wp0AllocationDelta(ref long previous)
    {
        long current=allocated?.Invoke() ?? -1;
        long delta=previous<0 || current<0 ? -1 : current-previous;
        previous=current;
        return delta;
    }
#endif

    internal sealed class LatencySamples
    {
        private float[] samples=Array.Empty<float>();
        private long count;
        internal void Record(long ticks)
        {
            // Unused role-specific clocks need no history.
            if(count==0) samples=new float[4096];
            samples[count%samples.Length]=Ms(ticks);
            count++;
        }
        internal object Report=>new LatencySnapshot(count,samples.AsSpan(0,(int)Math.Min(count,samples.Length)).ToArray());

        private sealed class LatencySnapshot
        {
            private readonly float[] values;
            public long TotalSamples {get;}
            public object RecentMs=>Distribution(values);
            internal LatencySnapshot(long count,float[] values) {TotalSamples=count;this.values=values;}
        }
    }

    internal sealed class ReceiveLatency
    {
        private readonly LatencySamples socketToPoll=new(),socketToEvent=new(),eventToPoll=new();
        internal void Record(long socket,long queued,long poll)
        {
            socketToPoll.Record(poll-socket);
            socketToEvent.Record(queued-socket);
            eventToPoll.Record(poll-queued);
        }
        internal object Report=>new {SocketToPoll=socketToPoll.Report,SocketToEventQueue=socketToEvent.Report,EventQueueToPoll=eventToPoll.Report};
    }

    private static object Distribution(System.Collections.Generic.IEnumerable<float> source)
    {
        var values=source.ToArray();
        Array.Sort(values);
        return values.Length==0?(object)new {Samples=0}:new {Samples=values.Length,Average=values.Average(),P50=values[(int)((values.Length-1)*.50)],P95=values[(int)((values.Length-1)*.95)],P99=values[(int)((values.Length-1)*.99)],Max=values.Last()};
    }
    internal static void NewSession()
    {
        Array.Clear(blocks,0,blocks.Length);
        Array.Clear(frameSegments,0,frameSegments.Length);allFrames=new FrameHistogram();
        nextBaselineSample=0;
        count=0;lastSavedCount=-1;peakSendMbps=0;peakReceiveMbps=0;lastSent=0;lastReceived=0;lastSummaryTime=Time.realtimeSinceStartup;
    }
    internal static void Save(bool manual=false)
    {
        if(!manual && (count==0 || lastSavedCount==count)) return;
        var retained=Math.Min(count,SampleCapacity);
        var rows=new Sample[retained];
        for(int copied=0;copied<retained;)
        {
            int index=(count-retained+copied)%SampleCapacity;
            int offset=index%BlockSize;
            int length=Math.Min(BlockSize-offset,retained-copied);
            Array.Copy(blocks[index/BlockSize],offset,rows,copied,length);
            copied+=length;
        }
        var directory=Path.Combine(Paths.BepInExRootPath,"THOIFNet-Reports");
        var filename="performance-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfffffff")+"-"+(CoopSession.Host?"host":"client")+"-p"+System.Diagnostics.Process.GetCurrentProcess().Id+"-r"+(NetworkSession.Instance?.Epoch??0)+".json";
#if THOIFNET_TEST
        if(Plugin.Isolated) {directory=Plugin.SaveDirectory;filename="performance.json";}
#endif
        var path=Path.Combine(directory,filename);
        var network=NetworkSession.Instance;
        // Capture report data while the room and Unity state are still available. The worker owns
        // these copies and never reads the live session or the sample ring.
        var (game,mod)=NetworkSession.Fingerprints.GetAwaiter().GetResult();
        var metadata=new {Version=Label,Protocol=Protocol.Version,GameSha256=game,
            ModSha256=mod,CapturedFrames=count,RetainedFrames=retained,
            EntityRender=network?.World.RenderReport,ReplicaPool=network?.World.PoolReport,ReplicaCreation=network?.World.CreationReport,
            FullSessionFrameMs=allFrames.Report,FrameSegments=new {SecondsPerSegment=SegmentSeconds,
                Scope="Battle LateUpdate samples; starts at first captured frame. Last 128 nonempty one-minute segments. Lifetime includes every frame. Histogram percentiles are lower bounds in quarter-ms buckets, with 256 ms as the tail boundary.",
                Segments=frameSegments.Where(segment=>segment.Frames!=null).OrderBy(segment=>segment.Index)
                    .Select(segment=>new {StartSeconds=segment.Index*SegmentSeconds,FrameMs=segment.Frames.Report}).ToArray()},
            MetricScope="Summary/Stages: current round, legacy active-frame inclusion; Sync: network update + World.Update + music, unchanged. Rounds/Phases retain loading/entry/transition frames. Correction/queue distributions use per-frame maximum; sub-timings overlap Sync.",
            Camera=CameraDiagnostics.Report,Role=CoopSession.Host?"host":"client",Resolution=Screen.width+"x"+Screen.height,Quality=QualitySettings.names[QualitySettings.GetQualityLevel()],VSync=QualitySettings.vSyncCount,TargetFrameRate=Application.targetFrameRate,FullScreen=Screen.fullScreenMode.ToString(),Graphics=SystemInfo.graphicsDeviceName,Processor=SystemInfo.processorType,Network=network?.Report,Music=BattleMusic.Report,PeakSendMbps=peakSendMbps,PeakReceiveMbps=peakReceiveMbps,ManagedHeapBytes=GC.GetTotalMemory(false),ManagedHeapAtSamplingStartBytes=startHeap,Gen0Collections=GC.CollectionCount(0),Gen0CollectionsDuringSamples=GC.CollectionCount(0)-startGc,SystemMemoryCounterAvailable=memory.Valid,SystemMemoryBytes=memory.Valid?(long?)memory.LastValue:null};
        bool hasGc=gc.Valid,hasMainThread=mainThread.Valid,hasAllocation=allocated!=null;
        saves.Enqueue(path,manual,()=>WriteReport(path,rows,metadata,hasGc,hasMainThread,hasAllocation));
        lastSavedCount=count;
    }

    private static void WriteReport(string path,Sample[] rows,object metadata,bool hasGc,bool hasMainThread,bool hasAllocation)
    {
        object Aggregate(int[] indices)
        {
            if(indices.Length==0) return new {Frames=0};
            var frames=indices.Select(i=>rows[i].FrameMs).ToArray();
            Array.Sort(frames);
            return new {
                Frames=indices.Length,
                WallFrameMs=Distribution(indices.Select(i=>rows[i].WallFrameMs)),
                WallAverageFps=1000/indices.Average(i=>rows[i].WallFrameMs),
                WallOver50Ms=indices.Count(i=>rows[i].WallFrameMs>50),
                AverageFps=1000/frames.Average(),
                P50Ms=frames[(int)((frames.Length-1)*.50)],
                P95Ms=frames[(int)((frames.Length-1)*.95)],
                P99Ms=frames[(int)((frames.Length-1)*.99)],
                MaxMs=frames.Last(),
                Over16_7Ms=frames.Count(f=>f>16.7f),
                Over33_3Ms=frames.Count(f=>f>33.3f),
                Over50Ms=frames.Count(f=>f>50),
                Over100Ms=frames.Count(f=>f>100),
                ContextAverageMs=indices.Average(i=>rows[i].ContextMs),
                SyncAverageMs=indices.Average(i=>rows[i].SyncMs),
                GcCounterAvailable=hasGc,
                AllocationCounterAvailable=hasAllocation,
                AllocatedAverageBytes=indices.Where(i=>rows[i].Allocated>=0).Select(i=>(double?)rows[i].Allocated).Average(),
                MaxEntities=indices.Max(i=>rows[i].Entities),
                AverageRttMs=indices.Average(i=>rows[i].Rtt),
                MaxRttMs=indices.Max(i=>rows[i].Rtt),
                ContextSwitchesPerFrame=indices.Average(i=>rows[i].Switches),
                MainThreadCounterAvailable=hasMainThread,
                MainThreadAverageMs=indices.Where(i=>rows[i].MainThreadMs>=0).Select(i=>(float?)rows[i].MainThreadMs).Average(),
                SnapshotAgeAverageMs=indices.Average(i=>rows[i].SnapshotAgeMs),
                SnapshotAgeMaxMs=indices.Max(i=>rows[i].SnapshotAgeMs),
                JitterAverageMs=indices.Average(i=>rows[i].JitterMs),
                BufferAverageMs=indices.Average(i=>rows[i].BufferMs),
                ReliableQueueMax=indices.Max(i=>rows[i].ReliableQueue)
            };
        }
        var phases=new[]{"loading","entry","combat","transition","paused","finished","camp"};
        object Playback(PlaybackFrame[] frames)
        {
            var valid=frames.Count(f=>f.Samples>0);
            var beyond=frames.Count(f=>f.ExtrapolatedMs>0 || f.FrozenMs>0);
            return new {
                ValidFrames=valid,
                MissingSamples=frames.Sum(f=>f.Missing),
                Samples=frames.Sum(f=>f.Samples),
                BeyondLatestFrames=beyond,BeyondLatestPercent=valid==0?(double?)null:100.0*beyond/valid,
                ExtrapolatedMs=Distribution(frames.Where(f=>f.ExtrapolatedMs>0).Select(f=>f.ExtrapolatedMs)),
                FrozenMs=Distribution(frames.Where(f=>f.FrozenMs>0).Select(f=>f.FrozenMs))
            };
        }
        object Movement(int[] indices)
        {
            var moving=indices.Where(i=>rows[i].Moving && rows[i].Eligible).ToArray();
            return new {
                InputFrames=indices.Count(i=>rows[i].Moving),
                ExcludedFrames=indices.Count(i=>rows[i].Moving && !rows[i].Eligible),
                Camera=Playback(moving.Select(i=>rows[i].Camera).ToArray()),
                P1=Playback(moving.Select(i=>rows[i].P1).ToArray()),
                P2=Playback(moving.Select(i=>rows[i].P2).ToArray()),
                Boss=Playback(moving.Select(i=>rows[i].Boss).ToArray()),
                Bullets=Playback(moving.Select(i=>rows[i].Bullets).ToArray()),
                WallFrameMs=Distribution(moving.Select(i=>rows[i].WallFrameMs)),
                DirectionFeedbackMs=Distribution(moving.Where(i=>rows[i].DirectionFeedbackMs.HasValue).Select(i=>rows[i].DirectionFeedbackMs!.Value))
            };
        }
        object Detail(int[] indices)=>indices.Length==0?new {Frames=0}:new {
            Frames=indices.Length,
            WallFrameMs=Distribution(indices.Select(i=>rows[i].WallFrameMs)),
            CpuFrameMs=indices.Any(i=>rows[i].CpuMs>=0)?Distribution(indices.Where(i=>rows[i].CpuMs>=0).Select(i=>rows[i].CpuMs)):null,
            GpuFrameMs=indices.Any(i=>rows[i].GpuMs>=0)?Distribution(indices.Where(i=>rows[i].GpuMs>=0).Select(i=>rows[i].GpuMs)):null,
            DecodeMs=Distribution(indices.Select(i=>rows[i].DecodeMs)),
            CreationMs=Distribution(indices.Select(i=>rows[i].CreationMs)),
            PoseMs=Distribution(indices.Select(i=>rows[i].PoseMs)),
            SkeletonMs=Distribution(indices.Select(i=>rows[i].SkeletonMs)),
            ParticleMs=Distribution(indices.Select(i=>rows[i].ParticleMs)),
            BackgroundMs=Distribution(indices.Select(i=>rows[i].BackgroundMs)),
            HudMs=Distribution(indices.Select(i=>rows[i].HudMs)),
            Movement=Movement(indices),
            Camera=Playback(indices.Select(i=>rows[i].Camera).ToArray()),
            P1=Playback(indices.Select(i=>rows[i].P1).ToArray()),
            P2=Playback(indices.Select(i=>rows[i].P2).ToArray()),
            Boss=Playback(indices.Select(i=>rows[i].Boss).ToArray()),
            Bullets=Playback(indices.Select(i=>rows[i].Bullets).ToArray()),
            CreationFramesOver16_7Ms=indices.Count(i=>rows[i].CreationMs>16.7f),
            QueueWaitMs=Distribution(indices.Where(i=>rows[i].QueueWaitMs>0).Select(i=>rows[i].QueueWaitMs)),
            QueueLengthMax=indices.Max(i=>rows[i].QueueLength),
            InterpolationStarvedFrames=indices.Count(i=>rows[i].Starved>0),
            ExtrapolationMs=Distribution(indices.Where(i=>rows[i].ExtrapolationMs>0).Select(i=>rows[i].ExtrapolationMs)),
            CorrectionUnits=Distribution(indices.Where(i=>rows[i].Corrections>0).Select(i=>rows[i].Correction)),
            Corrections=indices.Sum(i=>rows[i].Corrections),
            Gc0=indices.Sum(i=>rows[i].Gc0),
            Gc1=indices.Sum(i=>rows[i].Gc1),
            Gc2=indices.Sum(i=>rows[i].Gc2),
            GcFrames=indices.Count(i=>rows[i].Gc0+rows[i].Gc1+rows[i].Gc2>0),
            FrameBins=new {
                UpTo8=indices.Count(i=>rows[i].FrameMs<=8),
                From8To16_67=indices.Count(i=>rows[i].FrameMs>8 && rows[i].FrameMs<=16.67f),
                From16_67To25=indices.Count(i=>rows[i].FrameMs>16.67f && rows[i].FrameMs<=25),
                From25To50=indices.Count(i=>rows[i].FrameMs>25 && rows[i].FrameMs<=50),
                From50To100=indices.Count(i=>rows[i].FrameMs>50 && rows[i].FrameMs<=100),
                Over100=indices.Count(i=>rows[i].FrameMs>100)
            }
        };
        var round=rows.Length==0?0u:rows[rows.Length-1].Round;
        // Each snapshot is immutable. Group its indices rather than copying
        // the full frame data for every round, phase, stage and movement slice.
        var all=Enumerable.Range(0,rows.Length).ToArray();
        var current=all.Where(i=>rows[i].Legacy && rows[i].Round==round).ToArray();
        var rounds=all.GroupBy(i=>rows[i].Round).Select(group=>new
        {
            Round=group.Key,
            Statistics=Aggregate(group.Where(i=>rows[i].Legacy).ToArray()),
            Phases=group.GroupBy(i=>(rows[i].Phase,rows[i].Stage,rows[i].Level,rows[i].Visit)).Select(phase=>
            {
                var indices=phase.ToArray();
                return new {Phase=phases[phase.Key.Phase],phase.Key.Stage,phase.Key.Level,phase.Key.Visit,
                    Statistics=Aggregate(indices),Details=Detail(indices)};
            }).ToArray()
        }).ToArray();
        var report=JObject.FromObject(metadata);
        var details=JObject.FromObject(new {
            Round=round,
            Counters=new {
                FrameMs="legacy Unity Time.unscaledDeltaTime; preserved for comparison",
                WallFrameMs="Stopwatch interval between consecutive LateUpdate samples; diagnostics FPS uses this clock",
                GpuFrameMs=rows.Any(s=>s.GpuMs>=0)?"GPU Frame Time":"unavailable (no valid positive counter samples)",
                CpuFrameMs=rows.Any(s=>s.CpuMs>=0)?"CPU Total Frame Time":"unavailable (no valid positive counter samples); Main Thread is separate",
                AllocatedBytes=hasGc?"GC Allocated In Frame":hasAllocation?"GetAllocatedBytesForCurrentThread":"unavailable",
                GcCollections="GC.CollectionCount deltas"
            },
            Rounds=rounds,
            Details=Detail(all),
            Summary=Aggregate(current),
            Stages=current.GroupBy(i=>rows[i].Stage).Select(g=>new{Stage=g.Key,Statistics=Aggregate(g.ToArray())}).ToArray()
        });
        var hitches=rows.Where(s=>s.FrameMs>50 || s.WallFrameMs>50).Select(s=>new {
            s.Round,s.Level,s.Visit,s.Moving,Phase=phases[s.Phase],
            s.Time,s.Stage,s.FrameMs,s.WallFrameMs,s.ContextMs,s.SyncMs,
            s.DecodeMs,s.CreationMs,s.PoseMs,s.SkeletonMs,s.ParticleMs,s.BackgroundMs,s.HudMs,
            s.Gc0,s.Gc1,s.Gc2,s.SnapshotAgeMs,s.ExtrapolationMs,s.ReliableQueue,
            s.CameraX,s.CameraY,s.ShakeX,s.ShakeY,s.ShakeTasks,s.LastHit
        });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A slow session can have thousands of hitches. Write them directly
        // instead of retaining a second JSON tree and a full output string.
        using var file=File.CreateText(path);
        using var writer=new JsonTextWriter(file) {Formatting=Formatting.Indented};
        writer.WriteStartObject();
        foreach(var property in report.Properties()) property.WriteTo(writer);
        foreach(var property in details.Properties()) property.WriteTo(writer);
        writer.WritePropertyName("Hitches");
        JsonSerializer.CreateDefault().Serialize(writer,hitches);
        writer.WriteEndObject();
    }

    internal static void PublishSaves()
    {
        while(saves.TryTakeCompleted(out var report))
        {
            var (work,path,manual)=report;
            if(work.IsFaulted)
            {
                Plugin.Log.LogError("Performance report failed: "+path+": "+work.Exception);
                var error=CoopText.Get("performance.failed",work.Exception!.GetBaseException().Message);
                if(manual && CoopLobbyPage.IsOpen) Plugin.Instance.RoomError(error);
                else Plugin.Instance.Status=error;
                if(manual) CoopPauseMenu.ReportSaved(error);
            }
            else
            {
                Plugin.Log.LogInfo("Performance report saved: "+path);
                if(manual)
                {
                    Plugin.Instance.Status=CoopText.Get("performance.saved",path);
                    CoopPauseMenu.ReportSaved(Plugin.Instance.Status);
                }
            }
        }
    }

    internal static void WaitForSaves()
    {
        // Quit and Destroy share a single budget, including earlier successful writes.
        while(saves.Wait(5000)) PublishSaves();
        foreach(var path in saves.Unfinished())
            Plugin.Log.LogWarning("Performance report still pending at shutdown: "+path);
    }
    internal static void Dispose() {gc.Dispose();mainThread.Dispose();memory.Dispose();cpu.Dispose();gpu.Dispose();}
}
