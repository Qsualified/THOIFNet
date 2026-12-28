using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal enum InputBlock : byte { None,NotReady,Dead,Finished,Paused,State,Controls,Ui,Debounce,Energy,Cooldown,JumpStarting,Airborne,Disabled,NoTransition }
internal static class SprintRules
{
    internal static InputBlock Block(CoopActor actor)
    {
        var p=actor.Player;var gm=BaseMonoSingleTon<GameManager>.Instance;
        if(actor.Dead) return InputBlock.Dead;
        if(actor.Id==2 && !actor.Ready) return InputBlock.NotReady;
        if(CoopSession.Finished) return InputBlock.Finished;
        if(Plugin.Instance.Paused || Time.timeScale==0) return InputBlock.Paused;
        if(Player.CurrentState==null || Player.CurrentState.State!=State.Normal) return InputBlock.State;
        if(Player.PlayerCantOprate>0 || p.CantOparate>0 || Player.IsPerformancing) return InputBlock.Controls;
        if(gm.IsShow(PanelEnum.符卡配置界面) || gm.IsShow(PanelEnum.局内装配界面)) return InputBlock.Ui;
        if(ActorSprintDebounce.Read(gm)>0) return InputBlock.Debounce;
        if(p.PlayerJump.StartJumping>0) return InputBlock.JumpStarting;
        if(!Player.IsGround || InputMgr.PlayerIsUp3 || InputMgr.JumpDown) return InputBlock.Airborne;
        if(p.CanSprint<=0) return InputBlock.Disabled;
        if(p.SprintNoCost<=0 && p.Energy<=p.PlayerSprint.SprintDataSetting.SprintCost) return InputBlock.Energy;
        if(p.PlayerSprint.SprintCD>0) return InputBlock.Cooldown;
        return InputBlock.None;
    }
}
internal enum InputEventKind : byte { Edge,Result,Action,SprintAsyncStart,SprintSegment,Shot }

internal static class ActionDiagnostics
{
    private struct Event
    {
        internal float Time,Energy,Held,Debounce;
        internal uint? Epoch;
        internal InputEventKind Kind;
        internal int Actor;
        internal uint Input;
        internal InputBlock Block;
        internal State? State;
        internal State ActionState;
        internal InputOutcome Outcome;
        internal ushort Changed;
        internal bool Down,Ground,JumpDown,CanShoot,Focused,CanChange;
        internal Vector3 Position;
        internal string? Animation;
        internal float? TrackTime;

        internal object Format()=>new {
            Time,Epoch,Kind=Kind switch {
                InputEventKind.Edge=>"edge "+Changed+" "+Down,InputEventKind.Result=>Outcome.ToString(),
                InputEventKind.Action=>"action "+ActionState,InputEventKind.SprintAsyncStart=>"sprint async start",
                InputEventKind.SprintSegment=>"sprint segment",InputEventKind.Shot=>"shot",
                _=>throw new ArgumentOutOfRangeException(nameof(Kind))
            },
            Actor,Input,Block=Block.ToString(),State=State?.ToString(),Ground,JumpDown,CanShoot,Focused,Energy,
            Position=Position.ToString(),Held,CanChange,Animation,TrackTime,Debounce
        };
    }

    private static readonly Event[] events=new Event[256];
    private static int next,count;
    private static readonly (Player? Player,PlayerSpine Spine)[] spines=new (Player?,PlayerSpine)[2];
    internal static readonly int[] Shots=new int[2];

    internal static void Record(InputEventKind kind,CoopActor actor,uint input=0,InputBlock block=InputBlock.None,
        InputOutcome outcome=default,State actionState=default,ushort changed=0,bool down=false)
    {
        var player=actor.Player;
        if(actor.Destroying || !player) return;
        ref var cached=ref spines[actor.Id-1];
        if(!ReferenceEquals(cached.Player,player) || !cached.Spine) cached=(player,player.GetComponent<PlayerSpine>());
        var spine=cached.Spine;
        if(!spine || !spine.Anim) return;
        var track=spine.Anim.AnimationState?.GetCurrent(0);
        events[next]=new Event {
            Time=Time.realtimeSinceStartup,Epoch=NetworkSession.Instance?.Epoch,Kind=kind,Actor=actor.Id,Input=input,Block=block,
            State=Player.CurrentState?.State,Ground=Player.IsGround,JumpDown=InputMgr.JumpDown,CanShoot=Player.CanShoot,
            Focused=Application.isFocused,Energy=player.Energy,Position=player.transform.position,Held=InputMgr.Sprint,
            CanChange=spine.CanChange,Animation=track?.Animation?.Name,TrackTime=track?.TrackTime,
            Debounce=ActorSprintDebounce.Read(BaseMonoSingleTon<GameManager>.Instance),
            Outcome=outcome,ActionState=actionState,Changed=changed,Down=down
        };
        next=(next+1)%events.Length;count=Math.Min(count+1,events.Length);
    }
    internal static object Current
    {
        get
        {
            var states=new List<object>();
            if(CoopSession.Active && CoopSession.Host)
                foreach(var actor in ActorContexts.Actors) if(actor.Player!=null) using(actor.Enter())
                    states.Add(new {Actor=actor.Id,Position=actor.Player.transform.position.ToString(),State=Player.CurrentState?.State.ToString(),Block=SprintRules.Block(actor).ToString(),Left=InputMgr.PlayerLeft,Right=InputMgr.PlayerRight,Speed=actor.Player.PlayerMove.CurrentSpeed,CD=actor.Player.PlayerSprint.SprintCD,Energy=actor.Player.Energy,Ground=Player.IsGround,JumpDown=InputMgr.JumpDown});
            return states;
        }
    }
    internal static object Report
    {
        get
        {
            var formatted=new object[count];
            for(var i=0;i<count;i++) formatted[i]=events[(next-count+i+events.Length)%events.Length].Format();
            return new {Shots=(int[])Shots.Clone(),Current,Events=formatted};
        }
    }
    internal static void Clear()
    {
        next=count=0;
        Array.Clear(events,0,events.Length);ClearSpineCache();Array.Clear(Shots,0,Shots.Length);
    }
    internal static void ClearSpineCache()=>Array.Clear(spines,0,spines.Length);
}
[HarmonyPatch(typeof(PlayerShoot),"ReallyShoot",new[]{typeof(float)})]
internal static class RecordWeaponShot
{
    private static void Prefix(out bool __state)
    {
        __state=CoopSession.Active && CoopSession.Host && ActorContexts.Current is {Id:2,CanSample:true} actor &&
            DefaultFireRules.Equipped(actor.Player) && DefaultFireRules.Eligible(actor);
    }
    private static void Postfix(PlayerShoot __instance,bool __state)
    {
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {OutputPilot:true,Open:true} pilot)
        {
            pilot.RecordRelease();
            return;
        }
#endif
        if(!CoopSession.Active || !CoopSession.Host) return;
        var actor=ActorContexts.Resolve(__instance);
        if(actor==null || !actor.CanSample) return;
        ActionDiagnostics.Shots[actor.Id-1]++;
        var room=NetworkSession.Instance;
        if(actor.Id==2) room?.AcceptShot(actor,__state);
        ActionDiagnostics.Record(InputEventKind.Shot,actor,actor.Id==2?room?.AppliedInputSequence??0:0);
    }
}
