using System;

namespace THOIFNet;

internal enum MotionMode { Ground, Rise, Fall, Fly }
internal enum MotionFallback
{
    None, SprintToFly, Knockback, Death, ParameterChange, BossDisplacement,
    DynamicContact, UnknownContact, PauseOrScene, HistoryOverflow, ReplayLimit, FlightExit,
    UnsupportedMotion
}

internal sealed class MotionProfile
{
    public float Step {get;set;}
    public float Gravity {get;set;}
    public float Damping {get;set;}
    public float JumpSpeed {get;set;}
    public float ReleasedGravity {get;set;}
    public float FallGravity {get;set;}
    public float MaxJumpHold {get;set;}
    public float FallSpeedLimit {get;set;}
    public float FlySpeed {get;set;}
    public float FlyAcceleration {get;set;}
    public float FloorY {get;set;}
    public float MinX {get;set;}
    public float MaxX {get;set;}
    public float CharacterWidth {get;set;}
    public ushort Version {get;set;}
}

internal struct MotionState
{
    public uint Epoch {get;set;}
    public int Tick {get;set;}
    public float X {get;set;}
    public float Y {get;set;}
    public float Vx {get;set;}
    public float Vy {get;set;}
    public float JumpHold {get;set;}
    public float FlyX {get;set;}
    public float FlyY {get;set;}
    public MotionMode Mode {get;set;}
    public bool Grounded {get;set;}
    public ushort Version {get;set;}
}

internal readonly struct MotionInput
{
    internal readonly uint Epoch;
    internal readonly int Tick, Horizontal, Vertical;
    internal readonly ushort Version;
    internal readonly InputSample Effective;
    internal readonly bool JumpHeld, JumpPressed;

    internal MotionInput(uint epoch, int tick, ushort version, InputSample effective,
        int horizontal, int vertical, bool jumpHeld, bool jumpPressed)
    {
        Epoch=epoch;Tick=tick;Version=version;Effective=effective;
        Horizontal=horizontal;Vertical=vertical;JumpHeld=jumpHeld;JumpPressed=jumpPressed;
    }
}

internal sealed class InputHistory
{
    internal const int Capacity=64;
    private readonly MotionInput[] steps=new MotionInput[Capacity];
    private int first, count;

    internal bool Append(in MotionInput input)
    {
        var last=steps[(first+count-1+Capacity)%Capacity];
        if(count==Capacity || count>0 && (input.Epoch!=last.Epoch || input.Tick!=last.Tick+1))
            return false;
        steps[(first+count++)%Capacity]=input;
        return true;
    }

    internal bool TryRead(int tick, out MotionInput input)
    {
        var index=tick-steps[first].Tick;
        if(index>=0 && index<count)
        {
            input=steps[(first+index)%Capacity];
            return true;
        }
        input=default;
        return false;
    }

    internal void DiscardThrough(int tick)
    {
        while(count>0 && steps[first].Tick<=tick)
        {
            first=(first+1)%Capacity;
            count--;
        }
    }

    internal void Clear()=>count=first=0;
}

// Deliberately limited to stationary normal movement and free flight above a known flat floor.
// The integration supplies contact/interaction eligibility and, for Fly, an authoritative entry.
internal sealed class MotionShadow
{
    internal const int MaxReplaySteps=12;
    private readonly MotionProfile profile;
    private readonly InputHistory history=new();
    private readonly int[] fallbackCounts=new int[(int)MotionFallback.UnsupportedMotion+1];
    private MotionFallback suspendedFor;
    private uint blockedEpoch;
    private int blockedTick;
    internal MotionState? Current {get;private set;}

    internal MotionShadow(MotionProfile profile)=>this.profile=profile;
    internal int FallbackCount(MotionFallback reason)=>fallbackCounts[(int)reason];

    internal bool Synchronize(in MotionState authority)
    {
        if(authority.Version!=profile.Version ||
            suspendedFor!=MotionFallback.None && (authority.Epoch==blockedEpoch ?
                authority.Tick<=blockedTick : !Protocol.Newer(authority.Epoch,blockedEpoch)))
            return false;
        Current=authority;
        suspendedFor=MotionFallback.None;
        history.Clear();
        return true;
    }

    internal void Suspend(MotionFallback reason, uint epoch, int tick)
    {
        if(suspendedFor!=reason) fallbackCounts[(int)reason]++;
        suspendedFor=reason;
        blockedEpoch=epoch;
        blockedTick=tick;
        Current=null;
        history.Clear();
    }

    internal bool Advance(in MotionInput input, MotionFallback boundary=MotionFallback.None)
    {
        if(boundary!=MotionFallback.None)
        {
            Suspend(boundary,input.Epoch,input.Tick);
            return false;
        }
        if(Current is not MotionState state) return false;
        var reason=input.Epoch!=state.Epoch ? MotionFallback.PauseOrScene :
            input.Tick!=state.Tick+1 || !history.Append(input) ? MotionFallback.HistoryOverflow : Step(ref state,input);
        if(reason!=MotionFallback.None)
        {
            Suspend(reason,input.Epoch,input.Tick);
            return false;
        }
        Current=state;
        return true;
    }

    internal void CoverThrough(int tick)=>history.DiscardThrough(tick);

    internal bool Replay(in MotionState authority, int completedTick, out MotionState result)
    {
        result=default;
        if(Current is not MotionState current || completedTick>current.Tick || completedTick<authority.Tick)
            return false;
        result=authority;
        var reason=authority.Epoch!=current.Epoch ? MotionFallback.PauseOrScene :
            authority.Version!=profile.Version ? MotionFallback.ParameterChange :
            completedTick-authority.Tick>MaxReplaySteps ? MotionFallback.ReplayLimit : MotionFallback.None;
        for(var tick=authority.Tick+1;reason==MotionFallback.None && tick<=completedTick;tick++)
            reason=history.TryRead(tick,out var input) ? Step(ref result,input) : MotionFallback.HistoryOverflow;
        if(reason==MotionFallback.None) return true;
        Suspend(reason,current.Epoch,current.Tick);
        result=default;
        return false;
    }

    private MotionFallback Step(ref MotionState state, in MotionInput input)
    {
        if(input.Version!=profile.Version) return MotionFallback.ParameterChange;
        var sprint=(input.Effective.Buttons&32)!=0;
        if(state.Mode==MotionMode.Fly)
        {
            if(!sprint) return MotionFallback.FlightExit;
            if(input.JumpPressed) return MotionFallback.UnsupportedMotion;
            state.FlyX=FlightAxis(state.FlyX,input.Horizontal);
            state.FlyY=FlightAxis(state.FlyY,input.Vertical);
            var scale=profile.FlySpeed*profile.Step/
                Math.Max(1,MathF.Sqrt(state.FlyX*state.FlyX+state.FlyY*state.FlyY));
            state.X+=state.FlyX*scale;
            state.Y+=state.FlyY*scale;
            if(state.Y<=profile.FloorY) return MotionFallback.UnknownContact;
        }
        else
        {
            if(sprint) return MotionFallback.SprintToFly;
            if(input.Horizontal!=0 || state.Vx!=0 || input.JumpPressed && !state.Grounded ||
                state.Mode==MotionMode.Fall && input.JumpHeld)
                return MotionFallback.UnsupportedMotion;
            if(input.JumpPressed)
            {
                state.Vy=profile.JumpSpeed;
                state.JumpHold=0;
            }
            state.JumpHold=input.JumpHeld ? state.JumpHold+profile.Step : 0;
            // The native movement setter has a conditional cap. Deep falls that can
            // reach it are outside this stationary model.
            if(state.Vy < -profile.FallSpeedLimit) return MotionFallback.UnsupportedMotion;
            var extra=state.Vy<0 ? profile.FallGravity :
                state.Vy>0 && (!input.JumpHeld || state.JumpHold>profile.MaxJumpHold) ? profile.ReleasedGravity : 0;
            state.Vy=(state.Vy+profile.Gravity*(1+extra)*profile.Step)/(1+profile.Damping*profile.Step);
            state.Y+=state.Vy*profile.Step;
            state.Grounded=state.Y<=profile.FloorY;
            if(state.Grounded)
            {
                state.Y=profile.FloorY;
                state.Vy=0;
            }
            state.Mode=state.Grounded ? MotionMode.Ground : state.Vy>0 ? MotionMode.Rise : MotionMode.Fall;
        }
        if(state.X<profile.MinX || state.X>profile.MaxX) return MotionFallback.UnknownContact;
        state.Tick=input.Tick;
        return MotionFallback.None;
    }

    private float FlightAxis(float value, int direction)=>direction==0 || value*direction<0 ? 0 :
        Math.Clamp(value+direction*profile.FlyAcceleration*profile.Step,-1,1);

    internal static bool SameTickError(in MotionState predicted, in MotionState authority, float width,
        out float world, out float widths)
    {
        world=widths=0;
        if(predicted.Epoch!=authority.Epoch || predicted.Tick!=authority.Tick ||
            predicted.Version!=authority.Version || !float.IsFinite(width) || width<=0)
            return false;
        var x=predicted.X-authority.X;
        var y=predicted.Y-authority.Y;
        var distance=MathF.Sqrt(x*x+y*y);
        var ratio=distance/width;
        if(!float.IsFinite(ratio)) return false;
        world=distance;
        widths=ratio;
        return true;
    }

    internal static MotionDistribution Summarize(float[] samples)
    {
        if(samples.Length==0) return default;
        Array.Sort(samples);
        return new MotionDistribution(samples.Length,samples[Rank(samples.Length,.50)],
            samples[Rank(samples.Length,.95)],samples[Rank(samples.Length,.99)],samples[samples.Length-1]);
    }

    private static int Rank(int count, double fraction)=>(int)Math.Ceiling(count*fraction)-1;
}

internal readonly struct MotionDistribution
{
    public int Samples {get;}
    public float? P50 {get;}
    public float? P95 {get;}
    public float? P99 {get;}
    public float? Max {get;}

    internal MotionDistribution(int samples, float p50, float p95, float p99, float max)
    {
        Samples=samples;P50=p50;P95=p95;P99=p99;Max=max;
    }
}
