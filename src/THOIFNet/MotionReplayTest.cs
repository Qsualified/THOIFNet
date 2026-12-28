#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace THOIFNet;

// Live capture adds the native states to Frame. Replay only needs the completed
// physics step and the input that was actually applied during it.
internal static partial class MotionShadowTest
{
    private const int JumpTrials=6, FlyTrials=4, ReplayWindow=4;

    internal sealed partial class Frame
    {
        public MotionState State;
        public InputSample Effective;
        public int Horizontal,Vertical;
        public bool JumpHeld,NativeFlow;
        public MotionFallback Boundary;
        public double FixedTime;
    }

    internal enum Action { Jump, FallLand, HoverFly }

    internal sealed class ActionSummary
    {
        public Action Action;
        public int Expected, Bouts, Completed;
        public bool Covered, WithinThresholds;
        public MotionDistribution World, Widths, CpuMs;
    }

    internal static (ActionSummary[] Actions, int[] ReplayDepth, Dictionary<string,int> Fallbacks,
        List<Observation> Observations) Analyze(MotionProfile settings, Frame[] samples, uint firstFlightSequence)
    {
        if(firstFlightSequence==0 || !samples.Any(frame=>frame.Effective.Sequence>=firstFlightSequence &&
            (frame.Effective.Buttons&32)!=0))
            throw new InvalidDataException("Missing flight-phase input coverage in host trace");
        var shadow=new MotionShadow(settings);
        var observations=new List<Observation>(512);
        var bouts=new int[3];
        var completed=new int[3];
        var replayDepth=new int[ReplayWindow+1];
        Action? action=null;
        var awaitingFall=false;
        var seedIndex=0;
        for(var i=1;i<samples.Length;i++)
        {
            var prev=samples[i-1];
            var frame=samples[i];
            var actual=frame.State;
            if(actual.Tick!=prev.State.Tick+1 || actual.Epoch!=prev.State.Epoch ||
                !double.IsFinite(frame.FixedTime) || !double.IsFinite(prev.FixedTime) ||
                Math.Abs(frame.FixedTime-prev.FixedTime-settings.Step)>.00001)
                throw new InvalidDataException("Nonconsecutive completed physics steps in shadow trace");
            var jumpPressed=frame.JumpHeld && !prev.JumpHeld;
            var input=new MotionInput(actual.Epoch,actual.Tick,actual.Version,frame.Effective,
                frame.Horizontal,frame.Vertical,frame.JumpHeld,jumpPressed);
            if(frame.Boundary!=MotionFallback.None)
            {
                shadow.Advance(input,frame.Boundary);
                action=null;
                awaitingFall=false;
                continue;
            }
            var flightTrial=frame.Effective.Sequence>=firstFlightSequence;
            if(flightTrial && actual.Mode==MotionMode.Fly && prev.State.Mode!=MotionMode.Fly && prev.Boundary==MotionFallback.None)
            {
                if(shadow.Synchronize(actual)) {action=Action.HoverFly;seedIndex=i;bouts[(int)action.Value]++;}
                continue;
            }
            if(!flightTrial && jumpPressed && prev.State.Grounded && prev.Boundary==MotionFallback.None &&
                shadow.Synchronize(prev.State))
            {
                action=Action.Jump;seedIndex=i-1;bouts[(int)action.Value]++;
            }
            if(action==null)
            {
                // The independent fall starts at a new authoritative state after release.
                // Holding jump can keep the native Float force active below the apex.
                if(awaitingFall && !frame.JumpHeld && !frame.NativeFlow && actual.Mode==MotionMode.Fall &&
                    shadow.Synchronize(actual))
                {
                    action=Action.FallLand;seedIndex=i;bouts[(int)action.Value]++;
                    awaitingFall=false;
                }
                continue;
            }
            if(action==Action.HoverFly && actual.Mode!=MotionMode.Fly)
            {
                shadow.Suspend(MotionFallback.FlightExit,actual.Epoch,actual.Tick);
                completed[(int)action.Value]++;
                action=null;
                continue;
            }
            var baseIndex=Math.Max(seedIndex,i-ReplayWindow);
            var start=Stopwatch.GetTimestamp();
            shadow.CoverThrough(samples[baseIndex].State.Tick);
            var advanced=shadow.Advance(input) &&
                shadow.Replay(samples[baseIndex].State,actual.Tick,out _);
            var cpuMs=(float)((Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency);
            if(!advanced) {action=null;continue;}
            var predicted=shadow.Current!.Value;
            if(!MotionShadow.SameTickError(predicted,actual,settings.CharacterWidth,out var world,out var widths))
                throw new InvalidDataException("Shadow prediction could not be joined to its completed host step");
            observations.Add(new Observation {Action=action.Value,Actual=actual,Predicted=predicted,
                ReplaySteps=i-baseIndex,World=world,Widths=widths,CpuMs=cpuMs});
            replayDepth[i-baseIndex]++;
            if(action==Action.Jump && actual.Mode==MotionMode.Fall)
            {
                completed[(int)action.Value]++;
                action=null;
                awaitingFall=true;
            }
            else if(action==Action.FallLand && actual.Grounded)
            {
                completed[(int)action.Value]++;
                action=null;
            }
        }
        var summaries=Enum.GetValues(typeof(Action)).Cast<Action>().Select(kind=>
        {
            var measured=observations.Where(o=>o.Action==kind).ToArray();
            var widths=MotionShadow.Summarize(measured.Select(o=>o.Widths).ToArray());
            var cpu=MotionShadow.Summarize(measured.Select(o=>o.CpuMs).ToArray());
            var expected=kind==Action.HoverFly?FlyTrials:JumpTrials;
            var covered=bouts[(int)kind]==expected && completed[(int)kind]==expected && measured.Length>0;
            return new ActionSummary {Action=kind,Expected=expected,Bouts=bouts[(int)kind],Completed=completed[(int)kind],Covered=covered,
                World=MotionShadow.Summarize(measured.Select(o=>o.World).ToArray()),Widths=widths,CpuMs=cpu,
                WithinThresholds=covered && widths.P95<=.10f && widths.P99<=.25f && cpu.P95<=.5f && cpu.P99<=1f};
        }).ToArray();
        var fallbacks=Enum.GetValues(typeof(MotionFallback)).Cast<MotionFallback>().Where(reason=>reason!=MotionFallback.None)
            .ToDictionary(reason=>reason.ToString(),shadow.FallbackCount);
        return (summaries, replayDepth, fallbacks, observations);
    }

    internal sealed class Observation
    {
        public Action Action;
        public MotionState Actual,Predicted;
        public int ReplaySteps;
        public float World,Widths,CpuMs;
    }
}
#endif
