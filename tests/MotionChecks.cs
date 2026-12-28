using System;
using System.Collections.Generic;
using System.Linq;
using THOIFNet;

internal static class MotionChecks
{
    internal static MotionProfile FlatFloor() => new MotionProfile {Version=1,Step=.02f,Gravity=-10,Damping=2,JumpSpeed=10,
        ReleasedGravity=3,FallGravity=2,MaxJumpHold=.10f,FallSpeedLimit=99,
        FlySpeed=10,FlyAcceleration=5,FloorY=0,MinX=-2,MaxX=2,CharacterWidth=.5f};

#if THOIFNET_TEST
    internal static void Replay(Action<bool,string> check, Action<Action,string> reject)
    {
        var profile = FlatFloor();
        var samples = new List<MotionShadowTest.Frame>();
        var ground = new MotionState { Epoch = 2, Version = 1, Grounded = true, Mode = MotionMode.Ground };
        var source = new MotionShadow(profile);

        InputSample Press(int tick, ushort buttons) => new((uint)tick, buttons, 0, 0, 0, 0, 0, 0, 0, 0);
        void Append(MotionState state, ushort buttons = 0)
        {
            state.Tick = samples.Count + 1;
            samples.Add(new MotionShadowTest.Frame
            {
                State = state, Effective = Press(state.Tick,buttons), FixedTime = state.Tick * (double)profile.Step,
                JumpHeld = (buttons & 16) != 0, NativeFlow = false, Horizontal = 0, Vertical = 0, Boundary = MotionFallback.None
            });
        }

        // Generate a clean flat-floor trace with known button edges. The release tests
        // cover individual physics steps. Here the assertion is about aligning and grouping the steps.
        Append(ground);
        for (int jump = 0; jump < 6; jump++)
        {
            source.Synchronize(samples[^1].State);
            for (int elapsed = 0; elapsed < 100; elapsed++)
            {
                int tick = samples.Count + 1;
                bool held = elapsed < 2;
                ushort buttons = held ? (ushort)16 : (ushort)0;
                if (!source.Advance(new MotionInput(2,tick,1,Press(tick,buttons),0,0,held,elapsed == 0)))
                    throw new Exception("Could not generate jump trace");
                Append(source.Current.Value,buttons);
                if (source.Current.Value.Grounded) break;
            }
        }
        uint firstFlight = (uint)samples.Count + 1;
        var flight = new MotionState { Epoch = 2, Version = 1, Grounded = false, Mode = MotionMode.Fly, Y = 1 };
        for (int i = 0; i < 4; i++)
        {
            for (int tick = 0; tick < 6; tick++) Append(flight,32);
            Append(ground);
        }

        var trace = samples.ToArray();
        var result = MotionShadowTest.Analyze(profile,trace,firstFlight);
        check(result.Actions.Select(a => a.Completed).SequenceEqual(new[] {6,6,4}) &&
            result.Actions.All(a => a.Covered && a.World.Max == 0), "six jumps, six landings and four flights");
        check(result.ReplayDepth[4] > 0 && result.ReplayDepth.Sum() == result.Observations.Count &&
            result.Fallbacks["FlightExit"] == 4, "motion samples align through the four-step replay window");
        var shortRun = MotionShadowTest.Analyze(profile,trace[..^1],firstFlight);
        check(shortRun.Actions.Single(a => a.Action == MotionShadowTest.Action.HoverFly).Covered == false,
            "missing final flight exit cannot complete the trial");
        reject(() => MotionShadowTest.Analyze(profile,trace,uint.MaxValue), "no flight inputs");
        reject(() => MotionShadowTest.Analyze(profile,trace.Where((_,i) => i != 2).ToArray(),firstFlight), "missing physics step");
        trace[^1].State.Epoch++;
        reject(() => MotionShadowTest.Analyze(profile,trace,firstFlight), "mixed physics epochs");
        trace[^1].State.Epoch--;
        trace[^1].FixedTime = double.NaN;
        reject(() => MotionShadowTest.Analyze(profile,trace,firstFlight), "invalid physics clock");
    }
#endif
}
