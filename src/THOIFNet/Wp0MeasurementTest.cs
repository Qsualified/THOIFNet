#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.ResourceManagement;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;

namespace THOIFNet;

internal static class Wp0MeasurementTest
{
    internal static readonly string? Scenario=Plugin.Isolated ? Environment.GetEnvironmentVariable("THOIFNET_WP0") : null;
    internal static bool Enabled => Scenario!=null;
    internal static readonly bool B11Audit=Enabled && Environment.GetEnvironmentVariable("THOIFNET_WP0_B11_AUDIT")=="1";
    internal static readonly bool B11aOff=B11Audit && Environment.GetEnvironmentVariable("THOIFNET_WP0_B11A_OFF")=="1";
    internal static readonly bool B11bOff=B11Audit && Environment.GetEnvironmentVariable("THOIFNET_WP0_B11B_OFF")=="1";
    internal static int CollisionQueries,CollisionCacheHits,CollisionBindings,CollisionLifetimes;
    internal static long CollisionAllocationBytes;
    private static readonly List<Frame> frames=new(20000);
    private static readonly List<(string Name,long Tick,int Frame)> marks=new();
    private static readonly List<(string Name,long Start,long End,int Frame)> segments=new();
    private static readonly List<(string Name,long[]? Traffic)> traffic=new();
    private static NetworkSession? lastRoom;
    private static long sharedClockOffset;
    private static long started,lastFrame,lastAllocation=-1,lastMemoryUpdate,rss,privateBytes;
    private static long updateStart,lateStart,update,late,resourceUpdate,resourceCallbacks,destroy;
    private static long fixedStart,physicsStart,frameEndStart,presentStart,fixedTicks,physicsTicks,frameEndTicks,presentTicks;
    private static int resourceCallbackCalls,lastGc0,lastGc1,lastGc2,fixedSteps;
    private static ProfilerRecorder allocationMarker;
    private static ProfilerRecorder gcCollect,gcIncremental,presentWait,targetFpsWait;
    private static string[] loopPhases=Array.Empty<string>();

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        internal uint Size,PageFaults;
        internal UIntPtr PeakWorkingSet,WorkingSet,PeakPagedPool,PagedPool,PeakNonPagedPool,NonPagedPool,Pagefile,PeakPagefile,PrivateUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryPerformanceCounter(out long counter);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryPerformanceFrequency(out long frequency);

    [DllImport("psapi.dll",SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process,ref ProcessMemoryCounters counters,uint size);

    internal struct SnapshotSample
    {
        public bool Attempted,Cut,Resumed,Reduced;
        public byte DelayGrowthMs;
        public int InFlight,WorldInFlight,RttMs,Queued,WaitingForRevision,PriorityBytes,BudgetBytes,Mtu,RegularBytes;
    }
    internal static SnapshotSample Snapshots;
    internal static long Context,Sync,Pose,Particle,Skeleton;
    internal static int Switches;

    private struct Frame
    {
        public SnapshotSample Snapshots;
        public long PrivateBytes,Context,Sync,Pose,Particle,Skeleton;
        public int Switches;
        public int Number,Gc0,Gc1,Gc2,Entities,ReliableBacklog,ResourceCallbackCalls,FixedSteps;
        public long Tick,Wall,AllocatedBytes,AllocationMarkerBytes,ResidentBytes,Update,LateUpdate,ResourceUpdate,ResourceCallbacks,ReplicaDestroy;
        public long FixedUpdate,Physics2D,PostLateUpdate,PresentAfterDraw,Probe,MonoUsedBytes,MonoHeapBytes;
        public long PreviousGcCollectNs,PreviousGcIncrementalNs,PreviousPresentWaitNs,PreviousTargetFpsWaitNs;
        public int CollisionQueries,CollisionCacheHits,CollisionBindings,CollisionLifetimes;
        public long CollisionAllocationBytes;
        public float UnityMs,ReplicaCreateMs;
    }

    internal static void Start(Harmony harmony)
    {
        if(!Enabled) return;
        using var process=Process.GetCurrentProcess();
        started=Stopwatch.GetTimestamp()-(long)((DateTime.UtcNow-process.StartTime.ToUniversalTime()).TotalSeconds*Stopwatch.Frequency);
        // Mono's stopwatch origin differs between Unity processes. Export an
        // offset to the system counter so sub-frame operations can be timed across peers.
        if(!QueryPerformanceFrequency(out var sharedFrequency)) throw new InvalidOperationException("Windows performance counter unavailable");
        long before=Stopwatch.GetTimestamp();
        if(!QueryPerformanceCounter(out var sharedClock)) throw new InvalidOperationException("Windows performance counter unavailable");
        long after=Stopwatch.GetTimestamp();
        sharedClockOffset=(long)(sharedClock*(decimal)Stopwatch.Frequency/sharedFrequency)-(before+(after-before)/2);
        lastGc0=GC.CollectionCount(0);lastGc1=GC.CollectionCount(1);lastGc2=GC.CollectionCount(2);
        QualitySettings.vSyncCount=0;
        Application.targetFrameRate=60;
        var handles=new List<ProfilerRecorderHandle>();
        ProfilerRecorderHandle.GetAvailable(handles);
        var markers=handles.Select(ProfilerRecorderHandle.GetDescription).Where(m=>m.Name.Contains("GC.Alloc")).ToArray();
        Plugin.Log.LogInfo("WP0 profiler allocation markers: "+string.Join(", ",markers.Select(m=>$"{m.Name} ({m.UnitType})")));
        allocationMarker=ProfilerRecorder.StartNew(ProfilerCategory.Memory,"GC.Alloc",1,
            ProfilerRecorderOptions.SumAllSamplesInFrame|ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
        gcCollect=TimingRecorder("GC.Collect");
        gcIncremental=TimingRecorder("GC.CollectIncremental");
        presentWait=TimingRecorder("Gfx.WaitForPresentOnGfxThread");
        targetFpsWait=TimingRecorder("WaitForTargetFPS");
        var loop=PlayerLoop.GetCurrentPlayerLoop();
        loopPhases=loop.subSystemList.SelectMany(LoopNames).ToArray();
        Bracket(ref loop,typeof(Update.ScriptRunBehaviourUpdate),
            () => updateStart=Stopwatch.GetTimestamp(), () => update=Stopwatch.GetTimestamp()-updateStart);
        Bracket(ref loop,typeof(PreLateUpdate.ScriptRunBehaviourLateUpdate),
            () => lateStart=Stopwatch.GetTimestamp(), () => late=Stopwatch.GetTimestamp()-lateStart);
        Bracket(ref loop,typeof(FixedUpdate),
            () => fixedStart=Stopwatch.GetTimestamp(), () => {fixedTicks+=Stopwatch.GetTimestamp()-fixedStart;fixedSteps++;});
        Bracket(ref loop,typeof(FixedUpdate.Physics2DFixedUpdate),
            () => physicsStart=Stopwatch.GetTimestamp(), () => physicsTicks+=Stopwatch.GetTimestamp()-physicsStart);
        Bracket(ref loop,typeof(PostLateUpdate.PresentAfterDraw),
            () => presentStart=Stopwatch.GetTimestamp(), () => presentTicks=Stopwatch.GetTimestamp()-presentStart);
        Bracket(ref loop,typeof(PostLateUpdate),
            () => frameEndStart=Stopwatch.GetTimestamp(), () => {frameEndTicks=Stopwatch.GetTimestamp()-frameEndStart;FrameEnd();});
        PlayerLoop.SetPlayerLoop(loop);
        foreach(var method in new MethodBase[] {
            AccessTools.Method(typeof(ResourceManager),"Update",new[]{typeof(float)}),
            AccessTools.Method(typeof(ResourceManager),"ExecuteDeferredCallbacks"),
            AccessTools.Method(typeof(ClientSceneLogic),nameof(ClientSceneLogic.Loaded)),
            AccessTools.Method(typeof(SceneEnvironment),nameof(SceneEnvironment.Loaded)),
            AccessTools.Method(typeof(AssetManager),nameof(AssetManager.ClearUnused)),
            AccessTools.Method(typeof(AssetsMgr),nameof(AssetsMgr.ClearUnused)),
            AccessTools.Method(typeof(HeroModePerformance),nameof(HeroModePerformance.入场演出结束)),
            AccessTools.Method(typeof(HeroModePerformance),nameof(HeroModePerformance.离场演出结束)),
            AccessTools.Method(typeof(HeroModePerformance),nameof(HeroModePerformance.恢复行动))
        })
            harmony.Patch(method,prefix:new HarmonyMethod(typeof(Wp0MeasurementTest),nameof(TimingPrefix)),
                postfix:new HarmonyMethod(typeof(Wp0MeasurementTest),nameof(TimingPostfix)));
        Application.quitting+=Save;

        ProfilerRecorder TimingRecorder(string name)
        {
            foreach(var handle in handles)
            {
                var description=ProfilerRecorderHandle.GetDescription(handle);
                if(description.Name==name && description.UnitType==ProfilerMarkerDataUnit.TimeNanoseconds)
                    return ProfilerRecorder.StartNew(description.Category,name,1,
                        ProfilerRecorderOptions.SumAllSamplesInFrame|ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            }
            return default;
        }

        static IEnumerable<string> LoopNames(PlayerLoopSystem node)
        {
            yield return node.type.FullName;
            if(node.subSystemList!=null)
                foreach(var child in node.subSystemList)
                    foreach(var name in LoopNames(child)) yield return name;
        }
    }

    private static bool Bracket(ref PlayerLoopSystem parent,Type target,PlayerLoopSystem.UpdateFunction before,PlayerLoopSystem.UpdateFunction after)
    {
        var children=parent.subSystemList;
        if(children==null) return false;
        for(int i=0;i<children.Length;i++)
        {
            if(children[i].type!=target)
            {
                if(Bracket(ref children[i],target,before,after)) return true;
                continue;
            }
            parent.subSystemList=children.Take(i)
                .Append(new PlayerLoopSystem {type=typeof(Wp0MeasurementTest),updateDelegate=before})
                .Append(children[i])
                .Append(new PlayerLoopSystem {type=typeof(Wp0MeasurementTest),updateDelegate=after})
                .Concat(children.Skip(i+1)).ToArray();
            return true;
        }
        return false;
    }

    private static void TimingPrefix(out long __state) => __state=Stopwatch.GetTimestamp();
    private static void TimingPostfix(MethodBase __originalMethod,long __state)
    {
        long now=Stopwatch.GetTimestamp();
        if(__originalMethod.DeclaringType==typeof(ResourceManager))
        {
            if(__originalMethod.Name=="Update") resourceUpdate+=now-__state;
            else { resourceCallbacks+=now-__state;resourceCallbackCalls++; }
        }
        else
        {
            segments.Add((__originalMethod.Name,__state,now,Time.frameCount));
        }
    }

    internal static void Mark(string name)
    {
        if(!Enabled) return;
        marks.Add((name,Stopwatch.GetTimestamp(),Time.frameCount));
        traffic.Add((name,(NetworkSession.Instance??lastRoom)?.Wp0Traffic()));
    }

    internal static void Event(string name)
    {
        if(!Enabled) return;
        long tick=Stopwatch.GetTimestamp();
        segments.Add((name,tick,tick,Time.frameCount));
    }

    internal readonly struct Segment : IDisposable
    {
        private readonly string name;
        private readonly long begin;
        internal Segment(string name) {this.name=name;begin=Enabled?Stopwatch.GetTimestamp():0;}
        public void Dispose()
        {
            if(begin==0) return;
            long end=Stopwatch.GetTimestamp();
            segments.Add((name,begin,end,Time.frameCount));
            if(name is "Replica.Clear" or "Replica.Drain") destroy+=end-begin;
        }
    }

    private static void FrameEnd()
    {
        long now=Stopwatch.GetTimestamp();
        if(now-lastMemoryUpdate>=Stopwatch.Frequency/2)
        {
            // Unity's Mono Process.WorkingSet64 reported zero in the frozen WP0 captures.
            uint size=(uint)Marshal.SizeOf<ProcessMemoryCounters>();
            var counters=new ProcessMemoryCounters {Size=size};
            if(!GetProcessMemoryInfo(GetCurrentProcess(),ref counters,size))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            rss=(long)counters.WorkingSet.ToUInt64();
            privateBytes=(long)counters.PrivateUsage.ToUInt64();
            lastMemoryUpdate=now;
        }
        var room=NetworkSession.Instance;
        if(room!=null) lastRoom=room;
        int gc0=GC.CollectionCount(0),gc1=GC.CollectionCount(1),gc2=GC.CollectionCount(2);
        var frame=new Frame {Number=Time.frameCount,Tick=now,Wall=lastFrame==0?0:now-lastFrame,
            UnityMs=Time.unscaledDeltaTime*1000,AllocatedBytes=Performance.Wp0AllocationDelta(ref lastAllocation),
            AllocationMarkerBytes=TakeProfilerSample(allocationMarker),
            Context=Context,Sync=Sync,Pose=Pose,Particle=Particle,Skeleton=Skeleton,Switches=Switches,
            PrivateBytes=privateBytes,Snapshots=Snapshots,ResidentBytes=rss,Gc0=gc0-lastGc0,Gc1=gc1-lastGc1,Gc2=gc2-lastGc2,
            Update=update,LateUpdate=late,ResourceUpdate=resourceUpdate,ResourceCallbacks=resourceCallbacks,
            ResourceCallbackCalls=resourceCallbackCalls,Entities=room?.World.EntityCount??0,
            ReliableBacklog=room?.ReliableBacklog??0,ReplicaCreateMs=creationMs,ReplicaDestroy=destroy,
            FixedSteps=fixedSteps,FixedUpdate=fixedTicks,Physics2D=physicsTicks,PostLateUpdate=frameEndTicks,PresentAfterDraw=presentTicks,
            MonoUsedBytes=UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong(),
            MonoHeapBytes=UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong(),
            PreviousGcCollectNs=TakeProfilerSample(gcCollect),
            PreviousGcIncrementalNs=TakeProfilerSample(gcIncremental),
            PreviousPresentWaitNs=TakeProfilerSample(presentWait),
            PreviousTargetFpsWaitNs=TakeProfilerSample(targetFpsWait),
            CollisionQueries=CollisionQueries,CollisionCacheHits=CollisionCacheHits,CollisionBindings=CollisionBindings,
            CollisionLifetimes=CollisionLifetimes,CollisionAllocationBytes=lastAllocation<0?-1:CollisionAllocationBytes};
        lastFrame=now;lastGc0=gc0;lastGc1=gc1;lastGc2=gc2;
        update=late=resourceUpdate=resourceCallbacks=destroy=0;
        fixedTicks=physicsTicks=frameEndTicks=presentTicks=0;
        fixedSteps=resourceCallbackCalls=0;creationMs=0;
        Snapshots=default;
        Context=Sync=Pose=Particle=Skeleton=Switches=0;
        CollisionQueries=CollisionCacheHits=CollisionBindings=CollisionLifetimes=0;
        CollisionAllocationBytes=0;
        frame.Probe=Stopwatch.GetTimestamp()-now;
        frames.Add(frame);
    }

    private static long TakeProfilerSample(ProfilerRecorder recorder)
    {
        if(!recorder.Valid) return -1;
        // A marker that did not run leaves its previous sample in the buffer.
        if(recorder.Count==0) return 0;
        long value=recorder.LastValue;
        recorder.Reset();
        recorder.Start();
        return value;
    }

    private static float creationMs;
    internal static void ReplicaCreation(long ticks)
    {
        if(Enabled) creationMs+=(float)(ticks*1000.0/Stopwatch.Frequency);
    }

    private static void Save()
    {
        var data=new {Scenario,TestModSha256=NetworkSession.ModHash,Started=started,Frequency=Stopwatch.Frequency,SharedClockOffset=sharedClockOffset,
            Environment=new {Screen.width,Screen.height,Application.targetFrameRate,QualitySettings.vSyncCount,
                Quality=QualitySettings.names[QualitySettings.GetQualityLevel()],SystemInfo.processorType,SystemInfo.graphicsDeviceName,
                SystemInfo.systemMemorySize,SystemInfo.operatingSystem},
            Marks=marks.Select(m=>new {m.Name,m.Tick,m.Frame}),Segments=segments.Select(s=>new {s.Name,s.Start,s.End,s.Frame}),
            Traffic=traffic.Select(t=>new {t.Name,t.Traffic}),LoopPhases=loopPhases,B11Audit,B11aOff,B11bOff,Frames=frames};
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"wp0.json"),JsonConvert.SerializeObject(data));
    }
}
#endif
