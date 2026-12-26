#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using UnityEngine;
using UnityEngine.LowLevel;

namespace THOIFNet;

internal static class MotionShadowTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetCommandLineArgs().Contains("--thoifnet-motion-shadow-test");
    private const int JumpTrials=6, FlyTrials=4, ReplayWindow=4;
    private const float JumpPeriod=2, FlyPeriod=2.6f, JumpDuration=JumpTrials*JumpPeriod;
    private const float Duration=JumpDuration+FlyTrials*FlyPeriod;
    private static readonly AccessTools.FieldRef<PlayerFly,float> flyX=AccessTools.FieldRefAccess<PlayerFly,float>("m_H");
    private static readonly AccessTools.FieldRef<PlayerFly,float> flyY=AccessTools.FieldRefAccess<PlayerFly,float>("m_V");
    private static readonly ContactPoint2D[] contacts=new ContactPoint2D[16];
    private static readonly JsonSerializerSettings json=new()
    {
        ContractResolver=new TraceContract(),
        Converters={new StringEnumConverter()}
    };
    private static readonly List<Frame> frames=new(2048);
    private static readonly List<object> guestInputs=new(1600);
    private static MotionProfile? profile;
    private static CoopActor? actor;
    private static Collider2D? floor;
    private static Bounds floorBounds;
    private static float floorSurface;
    private static Vector3 floorPosition;
    private static Quaternion floorRotation;
    private static Frame? pending;
    private static bool pauseOrScene, guestInputDone, guestVerified;
    private static float guestStart=-1;
    private static uint firstFlightSequence;
    private static GameInput guestInput;
    private static float guestElapsed;
    private static string Shared(string file)=>Path.Combine(BepInEx.Paths.GameRootPath,"..",
        "motion-shadow-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN")+"-"+file);

    private sealed class TraceContract : DefaultContractResolver
    {
        protected override List<MemberInfo> GetSerializableMembers(Type type)=>
            type==typeof(InputSample) ? type.GetFields(BindingFlags.Instance|BindingFlags.NonPublic).Cast<MemberInfo>().ToList() :
                base.GetSerializableMembers(type);

        protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)=>
            base.CreateProperties(type,type==typeof(InputSample)?MemberSerialization.Fields:memberSerialization);
    }

    private sealed class Frame
    {
        public MotionState State;
        public InputSample Effective;
        public int Horizontal,Vertical;
        public bool JumpHeld,NativeGrounded,NativeFlow;
        public State Before,After;
        public MotionFallback Boundary;
        public double FixedTime;
    }

    private sealed class Trace
    {
        public MotionProfile Profile=null!;
        public Frame[] Frames=null!;
        public string Scene="",Floor="",Terrain="";
        public float FloorSurface,GroundBoxX,GroundBoxY,MoveSpeedRate,JumpPowerRate,FlySpeedRate,FlyReleaseDeceleration,FlyTimeLimit;
        public float FlowStrength,FlowTriggerTime,FlowMaxPowerTime;
        public int[] Props=null!,Spells=null!;
    }

    private enum Action { Jump, FallLand, HoverFly }

    internal static GameInput GuestInput(NetworkSession session)
    {
        guestInput=default;
        if(!session.Prediction.Ready || session.World.ReceivedSnapshots<300) return guestInput;
        var now=Time.realtimeSinceStartup;
        if(guestStart<0) guestStart=now;
        guestElapsed=now-guestStart;
        if(guestElapsed<JumpDuration)
        {
            var trial=(int)(guestElapsed/JumpPeriod);
            guestInput.Jump=guestElapsed-trial*JumpPeriod<(trial%2==0?.08f:.34f)?1:0;
        }
        else if(guestElapsed<Duration)
        {
            var trial=(int)((guestElapsed-JumpDuration)/FlyPeriod);
            var phase=guestElapsed-JumpDuration-trial*FlyPeriod;
            guestInput.Jump=phase<.10f?1:0;
            guestInput.Sprint=phase>=.18f && phase<.90f?1:0;
            if(phase>=.39f && phase<.62f)
            {
                guestInput.Up=1;
                guestInput.Right=trial%2==0?1:0;
                guestInput.Left=1-guestInput.Right;
            }
        }
        else if(!guestInputDone)
        {
            Write("motion-inputs.json",guestInputs);
            File.WriteAllText(Shared("inputs-done"),"");
            guestInputDone=true;
        }
        return guestInput;
    }

    internal static void GuestSent(uint sequence)
    {
        if(guestStart<0 || guestElapsed>=Duration) return;
        // A neutral interval separates the last land and the first flight setup.
        if(firstFlightSequence==0 && guestElapsed>=JumpDuration-.4f) firstFlightSequence=sequence;
        // Record the guest's interpolated P2 anchor as well as the host physics trace.
        guestInputs.Add(new {Sequence=sequence,Seconds=guestElapsed,PresentedY=NetworkSession.Instance!.World.CampViewer.y,
            guestInput.Jump,guestInput.Sprint,guestInput.Up,guestInput.Left,guestInput.Right});
    }

    internal static IEnumerator Host(NetworkSession session)
    {
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 ||
            !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat)
            yield return null;
        var second=ActorContexts.Actors[1];
        var deadline=Time.realtimeSinceStartup+45;
        Trace? trace=null;
        while(trace==null)
        {
            using(second.Enter())
                if(Player.IsGround && Mathf.Abs(Player.Rigidbody2D.linearVelocity.y)<.01f)
                    trace=Configure(session,second);
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Motion shadow lacked a settled static-floor seed");
            if(trace==null) yield return null;
        }

        var oldLoop=PlayerLoop.GetCurrentPlayerLoop();
        var loop=oldLoop;
        loop.subSystemList=(PlayerLoopSystem[])oldLoop.subSystemList.Clone();
        var fixedIndex=Array.FindIndex(loop.subSystemList,part=>part.type==typeof(UnityEngine.PlayerLoop.FixedUpdate));
        var fixedLoop=loop.subSystemList[fixedIndex];
        var physicsIndex=Array.FindIndex(fixedLoop.subSystemList,part=>part.type==typeof(UnityEngine.PlayerLoop.FixedUpdate.Physics2DFixedUpdate));
        if(physicsIndex<0) throw new InvalidOperationException("Unity Physics2DFixedUpdate is missing");
        fixedLoop.subSystemList=fixedLoop.subSystemList.Append(
            new PlayerLoopSystem {type=typeof(MotionShadowTest),updateDelegate=AfterStep}).ToArray();
        loop.subSystemList[fixedIndex]=fixedLoop;
        actor=second;
        PlayerLoop.SetPlayerLoop(loop);
        try
        {
            while(!File.Exists(Shared("inputs-done")))
            {
                if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Motion shadow guest input did not finish");
                pauseOrScene|=Time.timeScale==0 || Plugin.Instance.Paused || CoopSession.Starting || session.Epoch!=session.FirstTestBossEpoch;
                foreach(var player in ActorContexts.Actors) using(player.Enter())
                {
                    // Protect the fixture from damage while leaving the native movement settings intact.
                    player.Player.InvincibleTime=99999;
                    player.Player.Energy=player.Player.MaxEnergy;
                }
                Boss.Instance.InvincibleTime=99999;
                yield return null;
            }
            yield return new WaitForSecondsRealtime(.55f);
        }
        finally
        {
            PlayerLoop.SetPlayerLoop(oldLoop);
            actor=null;
        }
        trace.Frames=frames.ToArray();
        if(trace.Frames.Length<500) throw new InvalidOperationException("Too few completed host physics steps");
        var file=Write("motion-host.json",trace);
        File.Copy(file,Shared("host.tmp"));
        File.Move(Shared("host.tmp"),Shared("host.json"));
        while(!File.Exists(Shared("guest-verified")))
        {
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Guest did not verify the completed motion trace");
            yield return null;
        }
        Plugin.Log.LogInfo($"MOTION SHADOW HOST PASS ticks={frames.Count} scene={trace.Scene} floor={trace.Floor}");
        CoopSession.Complete(true);
    }

    private static Trace Configure(NetworkSession session, CoopActor second)
    {
        var p=second.Player;
        var body=Player.Rigidbody2D;
        var mask=(int)Player.LayerMask | LayerMask.GetMask("Platform");
        var hit=Physics2D.Raycast(body.position+Vector2.up*.4f,Vector2.down,1,mask);
        if(hit.collider==null || hit.normal.y<.999f ||
            hit.rigidbody!=null && hit.rigidbody.bodyType!=RigidbodyType2D.Static)
            throw new InvalidOperationException("Motion shadow requires a flat static floor");
        floor=hit.collider;
        floorBounds=floor.bounds;
        floorPosition=floor.transform.position;
        floorRotation=floor.transform.rotation;
        floorSurface=hit.point.y;
        var width=p.GetComponent<BoxCollider2D>().bounds.size.x;
        var jump=p.PlayerJump.JumpDataSetting;
        var fly=p.PlayerFly.FlyDataSetting;
        var flow=p.PlayerFlow.FlowDataSetting;
        var loadout=session.Lobby.Choices[1];
        if(loadout.Props.Count(id=>id>=0 && DataMgr.PropsDic[id].type!=1)!=0 || loadout.Spells.Skip(2).Any(id=>id>=0) ||
            p.MoveSpeedRate!=1 || p.JumpPowerRate!=1 || p.FlySpeedRate!=1 || body.gravityScale!=1 || width<=0)
            throw new InvalidOperationException($"Expected stock movement: move={p.MoveSpeedRate} jump={p.JumpPowerRate} fly={p.FlySpeedRate} gravityScale={body.gravityScale} width={width}");
        profile=new MotionProfile
        {
            Version=1,Step=Time.fixedDeltaTime,Gravity=Physics2D.gravity.y,Damping=body.linearDamping,
            JumpSpeed=jump.JumpPower,ReleasedGravity=jump.JumpResistance,FallGravity=jump.DownSpeed,
            MaxJumpHold=jump.MaxXuLiTime,FallSpeedLimit=99,FlySpeed=fly.FlySpeed,FlyAcceleration=fly.AcceleratedSpeed,
            FloorY=body.position.y,MinX=floorBounds.min.x+width/2,MaxX=floorBounds.max.x-width/2,CharacterWidth=width
        };
        return new Trace {Profile=profile,Scene=p.gameObject.scene.name,Floor=floor.name,Terrain=floor.GetType().Name,
            FloorSurface=floorSurface,GroundBoxX=Player.CheckBoxSize.x,GroundBoxY=Player.CheckBoxSize.y,Props=loadout.Props,Spells=loadout.Spells,
            MoveSpeedRate=p.MoveSpeedRate,JumpPowerRate=p.JumpPowerRate,FlySpeedRate=p.FlySpeedRate,
            FlyReleaseDeceleration=p.FlyMinusSpeed,FlyTimeLimit=fly.MaxFlyTime,
            FlowStrength=flow.FlowStrength,FlowTriggerTime=flow.FlowTriggerTime,FlowMaxPowerTime=flow.MaxPowerTriggerTime};
    }

    internal static void BeforeStep(NetworkSession? session)
    {
        if(actor==null || session is not {Host:true}) return;
        using(actor.Enter())
        {
            var input=actor.Input.ToWire(session.AppliedInputSequence);
            pending=new Frame
            {
                State=new MotionState {Epoch=session.Epoch,Tick=frames.Count+1},
                FixedTime=Time.fixedTimeAsDouble,Effective=input,JumpHeld=InputMgr.PlayerIsJump,
                Horizontal=(InputMgr.PlayerIsRight1?1:0)-(InputMgr.PlayerIsLeft1?1:0),
                Vertical=(InputMgr.PlayerIsUp1?1:0)-(InputMgr.PlayerIsDown1?1:0),
                Before=Player.CurrentState.State,Boundary=pauseOrScene ? MotionFallback.PauseOrScene : Boundary(actor,false)
            };
            pauseOrScene=false;
        }
    }

    private static void AfterStep()
    {
        if(pending==null) return;
        var frame=pending;
        pending=null;
        using(actor!.Enter())
        {
            var body=Player.Rigidbody2D;
            var p=actor.Player;
            frame.After=Player.CurrentState.State;
            if(frame.Boundary==MotionFallback.None) frame.Boundary=Boundary(actor,true);
            if(frame.After==State.Fly && (frame.Before==State.Sprint || frames.Count>0 && frames[frames.Count-1].After==State.Sprint))
                frame.Boundary=MotionFallback.SprintToFly;
            frame.NativeGrounded=Player.IsGround;
            frame.NativeFlow=p.PlayerFlow.IsFlowing;
            frame.State.X=body.position.x; frame.State.Y=body.position.y;
            frame.State.Vx=body.linearVelocity.x; frame.State.Vy=body.linearVelocity.y;
            frame.State.Version=frame.Boundary==MotionFallback.ParameterChange?(ushort)2:profile!.Version;
            frame.State.Grounded=frame.After!=State.Fly && Mathf.Abs(body.linearVelocity.y)<=.01f &&
                Mathf.Abs(body.position.y-profile!.FloorY)<.018f;
            frame.State.Mode=frame.After==State.Fly?MotionMode.Fly:frame.State.Grounded?MotionMode.Ground:
                frame.State.Vy>0?MotionMode.Rise:MotionMode.Fall;
            frame.State.JumpHold=p.PlayerJump.m_CurXuLiTime;
            if(frame.After==State.Fly) {frame.State.FlyX=flyX(p.PlayerFly);frame.State.FlyY=flyY(p.PlayerFly);}
        }
        frames.Add(frame);
    }

    private static MotionFallback Boundary(CoopActor current, bool completed)
    {
        var p=current.Player;
        var body=Player.Rigidbody2D;
        var mode=Player.CurrentState.State;
        var settings=profile!;
        if(current.Dead || p.Die) return MotionFallback.Death;
        if(p.Dizzy>0) return MotionFallback.Knockback;
        if(p.Attraction!=Vector2.zero || p.禁止移动 || Player.PlayerCantOprate>0 || p.CantOparate>0)
            return MotionFallback.BossDisplacement;
        if(p.MoveSpeedRate!=1 || p.JumpPowerRate!=1 || p.FlySpeedRate!=1 || p.PlayerJump.v!=0 ||
            p.PlayerJump.辅助中 || Time.fixedDeltaTime!=settings.Step || Physics2D.gravity.y!=settings.Gravity ||
            body.linearDamping!=settings.Damping || body.gravityScale!=(mode==State.Fly?0:1) ||
            p.PlayerJump.JumpDataSetting.JumpPower!=settings.JumpSpeed ||
            p.PlayerJump.JumpDataSetting.JumpResistance!=settings.ReleasedGravity ||
            p.PlayerJump.JumpDataSetting.DownSpeed!=settings.FallGravity ||
            p.PlayerJump.JumpDataSetting.MaxXuLiTime!=settings.MaxJumpHold ||
            p.PlayerFly.FlyDataSetting.FlySpeed!=settings.FlySpeed ||
            p.PlayerFly.FlyDataSetting.AcceleratedSpeed!=settings.FlyAcceleration)
            return MotionFallback.ParameterChange;
        if(mode!=State.Normal && mode!=State.Fly) return MotionFallback.UnsupportedMotion;
        if(floor==null) return MotionFallback.UnknownContact;
        if(floor.transform.position!=floorPosition || floor.transform.rotation!=floorRotation ||
            floor.bounds!=floorBounds || floor.attachedRigidbody!=null && floor.attachedRigidbody.bodyType!=RigidbodyType2D.Static)
            return MotionFallback.DynamicContact;
        if(!completed) return MotionFallback.None;
        var mask=(int)Player.LayerMask | LayerMask.GetMask("Platform");
        for(var side=-1;side<=1;side+=2)
        {
            var origin=body.position+new Vector2(side*settings.CharacterWidth/2,.4f);
            var hit=Physics2D.Raycast(origin,Vector2.down,origin.y-floorSurface+.1f,mask);
            if(hit.rigidbody!=null && hit.rigidbody.bodyType!=RigidbodyType2D.Static) return MotionFallback.DynamicContact;
            if(hit.collider!=floor || hit.normal.y<.999f || Mathf.Abs(hit.point.y-floorSurface)>.002f)
                return MotionFallback.UnknownContact;
        }
        var count=body.GetContacts(contacts);
        if(count==contacts.Length) return MotionFallback.UnknownContact;
        for(var i=0;i<count;i++)
        {
            var contact=contacts[i];
            var other=contact.collider.attachedRigidbody==body?contact.otherCollider:contact.collider;
            if(other.attachedRigidbody!=null && other.attachedRigidbody.bodyType!=RigidbodyType2D.Static)
                return MotionFallback.DynamicContact;
            if(other!=floor || Mathf.Abs(contact.normal.y)<.999f) return MotionFallback.UnknownContact;
        }
        return MotionFallback.None;
    }

    private static string Write(string name, object data)
    {
        var path=Path.Combine(Plugin.SaveDirectory,name);
        File.WriteAllText(path,JsonConvert.SerializeObject(data,Formatting.Indented,json));
        return path;
    }

    internal static void GuestVerifyWhenReady(NetworkSession session)
    {
        if(!guestInputDone || guestVerified || !File.Exists(Shared("host.json"))) return;
        var trace=JsonConvert.DeserializeObject<Trace>(File.ReadAllText(Shared("host.json")),json)!;
        if(firstFlightSequence==0 || !trace.Frames.Any(frame=>frame.Effective.Sequence>=firstFlightSequence &&
            (frame.Effective.Buttons&32)!=0))
            throw new InvalidDataException("Missing flight-phase input coverage in host trace");
        var shadow=new MotionShadow(trace.Profile);
        var observations=new List<Observation>(512);
        var bouts=new int[3];
        var completed=new int[3];
        var replayDepth=new int[ReplayWindow+1];
        Action? action=null;
        var awaitingFall=false;
        var seedIndex=0;
        for(var i=1;i<trace.Frames.Length;i++)
        {
            var prev=trace.Frames[i-1];
            var frame=trace.Frames[i];
            var actual=frame.State;
            if(actual.Tick!=prev.State.Tick+1 || actual.Epoch!=prev.State.Epoch ||
                Math.Abs(frame.FixedTime-prev.FixedTime-trace.Profile.Step)>.00001)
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
            if(flightTrial && frame.After==State.Fly && prev.After!=State.Fly && prev.Boundary==MotionFallback.None)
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
            if(action==Action.HoverFly && frame.After!=State.Fly)
            {
                shadow.Suspend(MotionFallback.FlightExit,actual.Epoch,actual.Tick);
                completed[(int)action.Value]++;
                action=null;
                continue;
            }
            var baseIndex=Math.Max(seedIndex,i-ReplayWindow);
            var start=Stopwatch.GetTimestamp();
            shadow.CoverThrough(trace.Frames[baseIndex].State.Tick);
            var advanced=shadow.Advance(input) &&
                shadow.Replay(trace.Frames[baseIndex].State,actual.Tick,out _);
            var cpuMs=(float)((Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency);
            if(!advanced) {action=null;continue;}
            var predicted=shadow.Current!.Value;
            if(!MotionShadow.SameTickError(predicted,actual,trace.Profile.CharacterWidth,out var world,out var widths))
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
            return new {Action=kind,Expected=expected,Bouts=bouts[(int)kind],Completed=completed[(int)kind],Covered=covered,
                World=MotionShadow.Summarize(measured.Select(o=>o.World).ToArray()),Widths=widths,CpuMs=cpu,
                WithinThresholds=covered && widths.P95<=.10f && widths.P99<=.25f && cpu.P95<=.5f && cpu.P99<=1f};
        }).ToArray();
        var fallbacks=Enum.GetValues(typeof(MotionFallback)).Cast<MotionFallback>().Where(reason=>reason!=MotionFallback.None)
            .ToDictionary(reason=>reason.ToString(),shadow.FallbackCount);
        Write("motion-guest.json",new {FirstFlightSequence=firstFlightSequence,HostTicks=trace.Frames.Length,
            trace.Profile,ReplayDepth=replayDepth,Actions=summaries,Fallbacks=fallbacks,Observations=observations,
            session.World.ReceivedSnapshots});
        if(summaries.Any(summary=>!summary.Covered))
            throw new InvalidOperationException("Incomplete motion-shadow trials: "+JsonConvert.SerializeObject(summaries,json));
        guestVerified=true;
        File.WriteAllText(Shared("guest-verified"),"");
        Plugin.Log.LogInfo("MOTION SHADOW CLIENT PASS aligned="+observations.Count);
    }

    private sealed class Observation
    {
        public Action Action;
        public MotionState Actual,Predicted;
        public int ReplaySteps;
        public float World,Widths,CpuMs;
    }
}
#endif
