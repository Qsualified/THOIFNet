using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal static class InputIntent
{
    internal static readonly AsyncLocal<uint> Edge=new AsyncLocal<uint>();
    internal static readonly AsyncLocal<uint> Epoch=new AsyncLocal<uint>();
}
[HarmonyLib.HarmonyPatch(typeof(PlayerNormal),"Sprint")]
internal static class SprintIntentPatch
{
    internal static readonly HarmonyLib.AccessTools.FieldRef<PlayerNormal,bool> Pending=
        HarmonyLib.AccessTools.FieldRefAccess<PlayerNormal,bool>("m_SprintInputPending");
    internal static readonly Action<PlayerNormal> Clear=HarmonyLib.AccessTools.MethodDelegate<Action<PlayerNormal>>(
        HarmonyLib.AccessTools.Method(typeof(PlayerNormal),"ClearSprintInput"));

    private static bool Prefix()
    {
        if(!CoopSession.Active || !CoopSession.Host || ActorContexts.Current?.Id!=2 ||
            NetworkSession.Instance is not {} session) return true;
        var edge=InputIntent.Edge.Value!=0 && InputIntent.Epoch.Value==session.Epoch?InputIntent.Edge.Value:ActorContexts.Current.SprintInput;
        return session.StartSprint(edge);
    }
}

[HarmonyLib.HarmonyPatch(typeof(PlayerJump),"ExecuteJump")]
internal static class JumpIntentPatch
{
    // Two different guest input updates may reach one host PollEvents.
    // Let the native batch resolve the first jump before feeding a later
    // sprint. Do not force a takeoff or consume a landing buffer here.
    private static readonly Action<PlayerNormal> ResolveBatch=HarmonyLib.AccessTools.MethodDelegate<Action<PlayerNormal>>(
        HarmonyLib.AccessTools.Method(typeof(PlayerNormal),"ResolveActionBatch"));
    internal static void ResolveEarlierJump(Player player)
    {
        if (Press(player.PlayerJump)) ResolveBatch(player.PlayerNormal);
    }

    // A press may wait for interaction arbitration before entering the native landing buffer.
    private static readonly Func<PlayerJump,bool> Press=HarmonyLib.AccessTools.MethodDelegate<Func<PlayerJump,bool>>(
        HarmonyLib.AccessTools.PropertyGetter(typeof(PlayerJump),"HasPendingJump"));
    private static readonly Func<PlayerJump,bool> Buffered=HarmonyLib.AccessTools.MethodDelegate<Func<PlayerJump,bool>>(
        HarmonyLib.AccessTools.PropertyGetter(typeof(PlayerJump),"Buffered"));
    private static readonly HarmonyLib.AccessTools.FieldRef<PlayerJump,bool> LedgePress=
        HarmonyLib.AccessTools.FieldRefAccess<PlayerJump,bool>("bufferedDuringLedgeGrab");
    private static readonly Func<PlayerJump,bool> LedgeActive=HarmonyLib.AccessTools.MethodDelegate<Func<PlayerJump,bool>>(
        HarmonyLib.AccessTools.PropertyGetter(typeof(PlayerJump),"LedgeProbeActive"));
    internal static readonly Action<PlayerJump> Clear=HarmonyLib.AccessTools.MethodDelegate<Action<PlayerJump>>(
        HarmonyLib.AccessTools.Method(typeof(PlayerJump),"ClearJumpBuffer"));
    internal static bool Pending(PlayerJump jump)=>Press(jump) || Buffered(jump) || (LedgePress(jump) && LedgeActive(jump));

    private static void Postfix()
    {
        if(CoopSession.Active && CoopSession.Host && ActorContexts.Current?.Id==2)
            NetworkSession.Instance?.AcceptJump();
    }
}

[HarmonyLib.HarmonyPatch(typeof(PlayerNormal),"ReleaseSkill")]
internal static class SpellIntentPatch
{
    private static void Prefix(bool ___m_SkillDuration,out bool __state)=>__state=___m_SkillDuration;
    private static void Postfix(bool ___m_SkillDuration,bool __state)
    {
        if(!__state && ___m_SkillDuration && CoopSession.Active && CoopSession.Host && ActorContexts.Current?.Id==2)
            NetworkSession.Instance?.AcceptSpell();
    }
}

// A tap may already be released when the native 40 ms startup finishes.
[HarmonyLib.HarmonyPatch(typeof(PlayerSprint),nameof(PlayerSprint.OnEnter))]
internal static class ReleasedSprintDuration
{
    private static readonly HarmonyLib.AccessTools.FieldRef<PlayerSprint,bool> longAllowed=HarmonyLib.AccessTools.FieldRefAccess<PlayerSprint,bool>("m_CanLongSprint");
    private static void Postfix(PlayerSprint __instance)
    {
        if(!CoopSession.Active || !CoopSession.Host || ActorContexts.Current?.Id!=2) return;
        if(InputMgr.Sprint<=.1f) longAllowed(__instance)=false;
        ActionDiagnostics.Record(InputEventKind.SprintSegment,ActorContexts.Current,ActorContexts.Current.ActionInput);
    }
}
internal sealed class ClientInputs : IDisposable
{
    private readonly NetworkSession session;
    private readonly Queue<(uint Id,ushort Changed,InputSample Input,float Time)> pending=new Queue<(uint,ushort,InputSample,float)>();
    private readonly Dictionary<uint,(ushort Changed,InputSample Input,float Time)> sent=new();
    private readonly List<uint> unacknowledged=new();
    private readonly PendingActions actions=new();
    private readonly System.Action<ActionResult> finish;
    internal readonly uint[] Transitions=new uint[5];
    private readonly uint[] lastPress=new uint[5];
    private double acknowledgementMs;
    private int expiredAcks;
    private readonly Metric[] ackMetrics=new Metric[5];
    internal object AckReport=>new {
        Scope="Local sample to host consumption ACK. Native decisions and terminations are recorded separately in InputResults.",
        ExpiredLocal=expiredAcks,
        Buttons=new[]{"Jump","Sprint","Shoot","Skill","Change"}.Select((button,index)=>new {Button=button,
            SampleToAckMs=ackMetrics[index].Report}).ToArray()
    };
    private readonly List<(ushort Bit,Action<float> Down,Action<float> Up)> handlers=new List<(ushort,Action<float>,Action<float>)>();
    private readonly Queue<(float Time,uint Epoch,ActionResult Result)> results=new(256);
    internal object ResultTrace=>results.Select(entry=>new {entry.Time,entry.Epoch,Input=entry.Result.Edge,entry.Result.Button,
        Status=entry.Result.Status.ToString(),Mode=entry.Result.Mode.ToString(),entry.Result.StartedAt,entry.Result.Version}).ToArray();
    private ushort held;
    private uint nextEdge;
    private int campPressFrame = -1;
    private float campPressTime;
    private bool attached;
#if THOIFNET_TEST
    private (uint Id,InputSample Sample,float Time) lastSprint;
#endif
    internal int SentEdges,AcknowledgedEdges;
    internal float AckAverageMs=>AcknowledgedEdges==0?-1:(float)(acknowledgementMs/AcknowledgedEdges);
    internal static bool CanReadLocal=>Application.isFocused
#if THOIFNET_TEST
        || InputTest.Enabled || ResponseTest.Enabled || VisualTest.Enabled || LaserTest.Enabled
#endif
        ;
#if THOIFNET_TEST
    private static bool TestInputWanted()=>!(Plugin.Isolated && Plugin.ClientTest) || InputTest.Enabled || ResponseTest.Enabled || VisualTest.Enabled || LaserTest.Enabled;
#else
    private static bool TestInputWanted()=>true;
#endif
    internal ClientInputs(NetworkSession session) {this.session=session;finish=FinishAction;}
    internal void Attach()
    {
        if(attached) return;attached=true;held=0;
        foreach(var bit in new ushort[]{16,32,64,128,256})
        {
            var captured=bit;Action<float> down=_=>{if(CanReadLocal && TestInputWanted()) Record(captured,true,GameInput.Read());};Action<float> up=_=>{if(CanReadLocal && TestInputWanted()) Record(captured,false,GameInput.Read());};
            handlers.Add((bit,down,up));
            switch(bit)
            {
                case 16:InputMgr.JumpD+=down;InputMgr.JumpU+=up;break;
                case 32:InputMgr.SprintD+=down;InputMgr.SprintU+=up;break;
                case 64:InputMgr.ShootKeyboardD+=down;InputMgr.ShootKeyboardU+=up;break;
                case 128:InputMgr.ReleaseSkillD+=down;InputMgr.ReleaseSkillU+=up;break;
                case 256:InputMgr.ChangeSkillD+=down;InputMgr.ChangeSkillU+=up;break;
            }
        }
    }
    private void Record(ushort bit,bool down,GameInput input)
    {
        if(!session.WorldActive || CoopSession.Starting || down && CoopSession.HeroBlocksInput(2) || ((held&bit)!=0)==down ||
            down && Plugin.Instance.GuestPausePreview) return;
        if(down) held|=bit;else held&=(ushort)~bit;
        var raw=input.ToWire(session.NextInputSequence());
        var value=new InputSample(raw.Sequence,(ushort)((raw.Buttons&~Protocol.ActionMask)|held),raw.MoveX,raw.MoveY,raw.DpadX,raw.DpadY,raw.AimX,raw.AimY,raw.MouseX,raw.MouseY);
        var id=++nextEdge;var now=Time.realtimeSinceStartup;
        // Preserve a genuine simultaneous jump + sprint as one batch, even
        // when its two device callbacks read slightly different wall times.
        if (down && bit is 16 or 32 && CoopSession.HeroInFlow is { Level:-1 })
        {
            if (campPressFrame != Time.frameCount)
            {
                campPressFrame = Time.frameCount;
                campPressTime = now;
            }
            now = campPressTime;
        }
        var button=InputHolds.Index(bit);
        Transitions[button]=value.Sequence;
        if(sent.Count==PendingActions.Capacity)
        {
            sent.Remove(unacknowledged[0]);unacknowledged.RemoveAt(0);expiredAcks++;
        }
        pending.Enqueue((id,bit,value,now));sent.Add(id,(bit,value,now));unacknowledged.Add(id);SentEdges++;
#if THOIFNET_TEST
        if(bit==32 && down) lastSprint=(id,value,now);
#endif
        bool tracked=!down || actions.TryAdd(id,bit,now);
        if(down) lastPress[button]=id;
        else actions.Release(lastPress[button],now);
        if(!tracked) FinishAction(new ActionResult(id,bit,ActionStatus.LocalCancelled,version:0));
        if(bit==32 && tracked) session.Prediction.Sprint(down,id,input);
        if(bit==64 && down && tracked) session.FireStartup.Capture(id,input,FireBlocked);
    }
#if THOIFNET_TEST
    internal void TestTap(GameInput input) {if(!ResponseTest.Enabled) throw new InvalidOperationException("Test-only input");input.Sprint=1;GameInput.Apply(input);input.Sprint=0;GameInput.Apply(input);}
#endif
    internal void ReplaySprint()
    {
#if THOIFNET_TEST
        if(!VisualTest.Enabled) throw new InvalidOperationException("Test-only input replay");
        session.Send(Message.InputEdges,w=>{w.Put(session.Epoch);w.Put((byte)1);Protocol.WriteEdge(w,lastSprint.Id,32,lastSprint.Sample,lastSprint.Time);});
#endif
    }
    internal void Capture(GameInput input)
    {
        var bits=(ushort)(input.ToWire(0).Buttons&Protocol.ActionMask);
        foreach(var handler in handlers) if((bits&handler.Bit)!=(held&handler.Bit)) Record(handler.Bit,(bits&handler.Bit)!=0,input);
    }
    internal void Flush()
    {
        var now=Time.realtimeSinceStartup;
        int expired=0;
        while(expired<unacknowledged.Count && now-sent[unacknowledged[expired]].Time>PendingActions.Timeout)
        {
            sent.Remove(unacknowledged[expired++]);expiredAcks++;
        }
        if(expired>0) unacknowledged.RemoveRange(0,expired);
#if THOIFNET_TEST
        if(ResponseTest.RedundantOnly) {pending.Clear();return;}
#endif
        while(pending.Count>0)
        {
            var count=Math.Min(16,pending.Count);
            if(!session.Connected) return;
            var w=session.BeginMessage(Message.InputEdges);
            w.Put(session.Epoch);w.Put((byte)count);
            for(var i=0;i<count;i++) {var edge=pending.Dequeue();Protocol.WriteEdge(w,edge.Id,edge.Changed,edge.Input,edge.Time);}
            session.SendWritten(Message.InputEdges);
        }
    }
    internal void WriteRedundant(NetDataWriter w)
    {
        var count=Math.Min(Protocol.RedundantEdges,unacknowledged.Count);
        w.Put((byte)count);
        for(var i=0;i<count;i++)
        {
            uint id=unacknowledged[i];
            var edge=sent[id];
            Protocol.WriteEdge(w,id,edge.Changed,edge.Input,edge.Time);
        }
    }
    internal void ReadAck(NetDataReader r)
    {
        var (epoch,id,sequence)=Protocol.ReadInputAck(r);
        if(epoch!=session.Epoch) return;
        if(sent.TryGetValue(id,out var edge))
        {
            if(sequence!=edge.Input.Sequence) throw new InvalidDataException("Invalid input acknowledgement");
            var elapsedMs=(Time.realtimeSinceStartup-edge.Time)*1000;
            ackMetrics[InputHolds.Index(edge.Changed)].Record(elapsedMs);
            acknowledgementMs+=elapsedMs;sent.Remove(id);unacknowledged.Remove(id);AcknowledgedEdges++;
        }
    }
    internal void ReadActionResult(uint epoch,NetDataReader r)
    {
        var result=Protocol.ReadActionResult(r);
        if(epoch!=session.Epoch) return;
        session.FireStartup.Resolve(result);
        if(actions.Resolve(result)) FinishAction(result);
    }
    private void FinishAction(ActionResult result)
    {
        if(results.Count==256) results.Dequeue();
        results.Enqueue((Time.realtimeSinceStartup,session.Epoch,result));
        session.Prediction.Resolve(result);
    }
    private bool FireBlocked=>!session.InBattle || CoopSession.Starting || CoopSession.Finished ||
        Plugin.Instance.Paused || Plugin.Instance.GuestPausePreview || Plugin.Instance.LeavingRoom ||
        Time.timeScale==0 || RoundPresentation.Blocked || CoopSession.HeroBlocksInput(2);
    internal void Tick()
    {
        // A late Hero init can arrive after SceneReady attached the legacy handlers.
        if (HeroDualCombatBridge.DualActive)
        {
            if (attached) Dispose();
            return;
        }
        session.FireStartup.Tick(FireBlocked);
        actions.Expire(Time.realtimeSinceStartup,finish);
    }
    public void Dispose()
    {
        foreach(var h in handlers)
            switch(h.Bit)
            {
                case 16:InputMgr.JumpD-=h.Down;InputMgr.JumpU-=h.Up;break;
                case 32:InputMgr.SprintD-=h.Down;InputMgr.SprintU-=h.Up;break;
                case 64:InputMgr.ShootKeyboardD-=h.Down;InputMgr.ShootKeyboardU-=h.Up;break;
                case 128:InputMgr.ReleaseSkillD-=h.Down;InputMgr.ReleaseSkillU-=h.Up;break;
                case 256:InputMgr.ChangeSkillD-=h.Down;InputMgr.ChangeSkillU-=h.Up;break;
            }
        actions.Clear(finish);
        session.FireStartup.Clear();
        handlers.Clear();pending.Clear();sent.Clear();unacknowledged.Clear();Array.Clear(Transitions,0,Transitions.Length);
        Array.Clear(lastPress,0,lastPress.Length);
        nextEdge=0;held=0;attached=false;
    }
}
internal readonly struct ActorAction
{
    internal readonly float Time,TrackTime;
    internal readonly ushort AnimationId,Node;
    internal readonly uint Input;
    internal readonly bool Loop;
    internal readonly State State;
    internal ActorAction(float time,float trackTime,ushort animation,ushort node,bool loop,uint input,State state) {Input=input;Time=time;TrackTime=trackTime;AnimationId=animation;Node=node;Loop=loop;State=state;}
}
internal sealed class ActorActions
{
    private readonly NetworkSession session;
    private readonly Queue<ActorAction>[] history={new Queue<ActorAction>(),new Queue<ActorAction>()};
    private uint sequence,lastSequence;
    internal int Received,Late;
    internal ActorActions(NetworkSession session) {this.session=session;}
    internal void Capture(CoopActor actor)
    {
        if(!session.InBattle || CoopSession.Starting || actor.Player==null) return;
#if THOIFNET_TEST
        ConcurrentSprintTest.Capture(actor);
#endif
        var state=Player.CurrentState.State;
        var input=actor.Id==2?(InputIntent.Edge.Value!=0 && InputIntent.Epoch.Value==session.Epoch
            ?InputIntent.Edge.Value:actor.ActionInput!=0?actor.ActionInput:actor.SprintInput):0;
        var result=actor.Id==2?session.SprintTransition(actor,state,input):null;
        if(state==State.Sprint || state==State.Fly)
        {
            actor.ActionInput=input;
        }
        else actor.ActionInput=0;
        ActionDiagnostics.Record(InputEventKind.Action,actor,input,actionState:state);
        if(!session.World.ActionDescriptor(actor,out var node,out var animation,out var trackTime,out var loop))
        {
            if(result is ActionResult transition) session.SendActionResult(transition);
            return;
        }
        var serial=++sequence;
        if(!session.Connected) return;
        var w=session.BeginMessage(Message.Action);
        w.Put(session.Epoch);w.Put(serial);w.Put((byte)actor.Id);w.Put(input);w.Put(Time.realtimeSinceStartup);
        w.Put(node);w.Put(animation);w.Put(trackTime);w.Put(loop);w.Put((byte)state);
        w.Put(result.HasValue);
        if(result is ActionResult native) Protocol.WriteActionResult(w,native);
        session.SendWritten(Message.Action);
    }
    internal void Read(NetDataReader r)
    {
        Protocol.Require(r,28);var epoch=r.GetUInt();var serial=r.GetUInt();var actor=r.GetByte();var input=r.GetUInt();var time=Protocol.Float(r);var node=r.GetUShort();var animation=r.GetUShort();var track=Protocol.Float(r);var loop=r.GetBool();var state=(State)r.GetByte();
        if(actor<1 || actor>2) throw new InvalidDataException("Invalid action actor");
        if(!Enum.IsDefined(typeof(State),state)) throw new InvalidDataException("Invalid actor state");
        if(r.GetBool())
        {
            if(actor!=2) throw new InvalidDataException("Invalid native action actor");
            session.Inputs.ReadActionResult(epoch,r);
        }
        if(epoch!=session.Epoch || !Protocol.Newer(serial,lastSequence)) return;
        lastSequence=serial;Received++;
        if(time<session.Timing.RenderTime) Late++;
        var action=new ActorAction(time,track,animation,node,loop,input,state);
        session.World.ValidateAction(actor,action);
        var queue=history[actor-1];queue.Enqueue(action);if(queue.Count>16) queue.Dequeue();
    }
    internal IEnumerable<ActorAction> History(int actor)=>history[actor-1];
    internal bool TrySample(int actor,float time,out ActorAction action)
    {
        action=default;var found=false;
        foreach(var value in history[actor-1]) if(value.Time<=time) {action=value;found=true;}
        return found;
    }
    internal void Clear() {foreach(var q in history) q.Clear();lastSequence=0;}
}
