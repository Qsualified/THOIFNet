using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using HarmonyLib;

namespace THOIFNet;

internal struct GameInput
{
    private static readonly AccessTools.FieldRef<PlayerJump,bool> jumpHeld=
        AccessTools.FieldRefAccess<PlayerJump,bool>("m_JumpKeyDown");
    internal float Left, Right, Up, Down, Jump, Sprint, Shoot, Skill, Change;
    internal Vector2 MoveStick, MoveDpad, Aim, MouseWorld;
    internal bool MouseAim;
    internal static GameInput Read()
    {
        var camera=Camera.main;
        var cursor=camera.ScreenToWorldPoint(new Vector3(Input.mousePosition.x,Input.mousePosition.y,-camera.transform.position.z));
#if THOIFNET_TEST
        var testAim=(InputTest.Enabled || ResponseTest.Enabled) && NetworkSession.Instance!=null;
#else
        var testAim=false;
#endif
        return new GameInput { MouseWorld=testAim?NetworkSession.Instance!.World.BossPosition:cursor,MouseAim=InputMgr.IsKeyboard,
        Left=InputMgr.PlayerLeft, Right=InputMgr.PlayerRight, Up=InputMgr.PlayerUp, Down=InputMgr.PlayerDown,
        Jump=InputMgr.Jump, Sprint=InputMgr.Sprint, Shoot=InputMgr.ShootKeyboard,
        Skill=InputMgr.ReleaseSkill, Change=InputMgr.ChangeSkill,
        MoveStick=InputMgr.PlayerMoveStick, MoveDpad=InputMgr.PlayerMoveDpad, Aim=InputMgr.ShootGamepad
    };
    }
    // An axis pressed during the Hero opening was filtered before InputMgr
    // stored it. Sample held movement when the gate opens without replaying attacks.
    internal static void RefreshMovement()
    {
        if(!InputMgr.m_Focus) return;
        var input=(UnityEngine.InputSystem.PlayerInput)AccessTools.Field(typeof(InputMgr),"m_PlayerInput").GetValue(null);
        var actions=input.actions;
        Float(ref InputMgr.PlayerLeft,actions["PlayerLeft"].ReadValue<float>(),InputMgr.PlayerLeftD,InputMgr.PlayerLeftU);
        Float(ref InputMgr.PlayerRight,actions["PlayerRight"].ReadValue<float>(),InputMgr.PlayerRightD,InputMgr.PlayerRightU);
        Float(ref InputMgr.PlayerUp,actions["PlayerUp"].ReadValue<float>(),InputMgr.PlayerUpD,InputMgr.PlayerUpU);
        Float(ref InputMgr.PlayerDown,actions["PlayerDown"].ReadValue<float>(),InputMgr.PlayerDownD,InputMgr.PlayerDownU);
        Vector(ref InputMgr.PlayerMoveStick,actions["PlayerMoveStick"].ReadValue<Vector2>(),InputMgr.PlayerMoveStickD,InputMgr.PlayerMoveStickU);
        Vector(ref InputMgr.PlayerMoveDpad,actions["PlayerMoveDpad"].ReadValue<Vector2>(),InputMgr.PlayerMoveDpadD,InputMgr.PlayerMoveDpadU);
    }
    internal InputSample ToWire(uint sequence)
    {
        ushort bits=0;
        if(Left>.1f) bits|=1;if(Right>.1f) bits|=2;if(Up>.1f) bits|=4;if(Down>.1f) bits|=8;
        if(Jump>.1f) bits|=16;if(Sprint>.1f) bits|=32;if(Shoot>.1f) bits|=64;if(Skill>.1f) bits|=128;if(Change>.1f) bits|=256;
        if(MouseAim) bits|=512;
        return new InputSample(sequence,bits,Protocol.Axis(MoveStick.x),Protocol.Axis(MoveStick.y),Protocol.Axis(MoveDpad.x),Protocol.Axis(MoveDpad.y),Protocol.Axis(Aim.x),Protocol.Axis(Aim.y),MouseWorld.x,MouseWorld.y);
    }
    internal static GameInput FromWire(InputSample s) => new GameInput {
        Left=(s.Buttons&1)!=0?1:0,Right=(s.Buttons&2)!=0?1:0,Up=(s.Buttons&4)!=0?1:0,Down=(s.Buttons&8)!=0?1:0,
        Jump=(s.Buttons&16)!=0?1:0,Sprint=(s.Buttons&32)!=0?1:0,Shoot=(s.Buttons&64)!=0?1:0,Skill=(s.Buttons&128)!=0?1:0,Change=(s.Buttons&256)!=0?1:0,
        MouseWorld=new Vector2(s.MouseX,s.MouseY),MouseAim=(s.Buttons&512)!=0,
        MoveStick=new Vector2(s.MoveX/32767f,s.MoveY/32767f),MoveDpad=new Vector2(s.DpadX/32767f,s.DpadY/32767f),Aim=new Vector2(s.AimX/32767f,s.AimY/32767f)
    };
    internal static void Apply(GameInput input,ushort actionDown=Protocol.ActionMask)
    {
        if(ActorContexts.Current!=null) ActorContexts.Current.Input=input;
        InputMgr.IsKeyboard=input.MouseAim;
        if(input.MouseAim && (CoopSession.Host
#if THOIFNET_TEST
            || NetworkSession.Instance?.Pilot is {OutputPilot:true}
#endif
            ))
        {
            input.Aim=input.Shoot>.1f
                ? (input.MouseWorld-(Vector2)Player.Instance.PlayerShoot.ShootDataSetting.ShootCenter.position).normalized
                : Vector2.zero;
        }
        Float(ref InputMgr.PlayerLeft, input.Left, InputMgr.PlayerLeftD, InputMgr.PlayerLeftU);
        Float(ref InputMgr.PlayerRight, input.Right, InputMgr.PlayerRightD, InputMgr.PlayerRightU);
        Float(ref InputMgr.PlayerUp, input.Up, InputMgr.PlayerUpD, InputMgr.PlayerUpU);
        Float(ref InputMgr.PlayerDown, input.Down, InputMgr.PlayerDownD, InputMgr.PlayerDownU);
        Vector(ref InputMgr.PlayerMoveStick, input.MoveStick, InputMgr.PlayerMoveStickD, InputMgr.PlayerMoveStickU);
        Vector(ref InputMgr.PlayerMoveDpad, input.MoveDpad, InputMgr.PlayerMoveDpadD, InputMgr.PlayerMoveDpadU);
        Vector(ref InputMgr.ShootGamepad, input.Aim, InputMgr.ShootGamepadD, InputMgr.ShootGamepadU);
        // Restoring a previously delivered hold must not refill the native jump buffer.
        if((actionDown&16)==0 && InputMgr.Jump<=.1f && input.Jump>.1f) jumpHeld(Player.Instance.PlayerJump)=true;
        Float(ref InputMgr.Jump, input.Jump, (actionDown&16)!=0?InputMgr.JumpD:null, InputMgr.JumpU);
        Float(ref InputMgr.Sprint, input.Sprint, (actionDown&32)!=0?InputMgr.SprintD:null, InputMgr.SprintU);
        Float(ref InputMgr.ShootKeyboard, input.Shoot, (actionDown&64)!=0?InputMgr.ShootKeyboardD:null, InputMgr.ShootKeyboardU);
        Float(ref InputMgr.ReleaseSkill, input.Skill, (actionDown&128)!=0?InputMgr.ReleaseSkillD:null, InputMgr.ReleaseSkillU);
        Float(ref InputMgr.ChangeSkill, input.Change, (actionDown&256)!=0?InputMgr.ChangeSkillD:null, InputMgr.ChangeSkillU);
    }
    internal static void EndRemoteFrame()
    {
        if(!CoopSession.Active || !CoopSession.Host || !ActorContexts.HasPlayerPair) return;
        using(ActorContexts.Actors[1].Enter())
        {
            InputMgr.UpDown=false;InputMgr.DownDown=false;InputMgr.LeftDown=false;InputMgr.RightDown=false;
            InputMgr.SouthDown=false;InputMgr.SouthUp=false;InputMgr.EDown=false;InputMgr.JumpDown=false;
            InputMgr.EastDown=false;InputMgr.LtDown=false;InputMgr.RtDown=false;InputMgr.RtUp=false;
        }
    }
    private static void Float(ref float value, float next, System.Action<float>? down, System.Action<float>? up)
    {
        var old=value; value=next;
        if (old <= .1f && next > .1f) down?.Invoke(next);
        else if (old > .1f && next <= .1f) up?.Invoke(0);
    }
    private static void Vector(ref Vector2 value, Vector2 next, System.Action<Vector2> down, System.Action<Vector2> up)
    {
        var old=value; value=next;
        if (next != old && next.sqrMagnitude > .01f) down?.Invoke(next);
        else if (old.sqrMagnitude > .01f && next.sqrMagnitude <= .01f) up?.Invoke(Vector2.zero);
    }
}

[HarmonyLib.HarmonyPatch(typeof(Player),nameof(Player.GetAngle))]
internal static class RemoteSpellAim
{
    private static bool Prefix(Player __instance,ref float __result)
    {
        if(!CoopSession.Active || !CoopSession.Host || InputMgr.PlayerIsShoot1) return true;
        var actor=ActorContexts.Resolve(__instance);
        if(actor?.Id!=2 || !actor.Input.MouseAim) return true;
        __result=(Vector2.SignedAngle(Vector2.right,actor.Input.MouseWorld-(Vector2)__instance.ShootPoint.position)+360)%360;
        return false;
    }
}
[HarmonyPatch]
internal static class RemoteShootFocus
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertyGetter(typeof(PlayerShoot),"CanReadShootInput");
        yield return AccessTools.Method(typeof(PlayerShoot),"ShootHasHeadPriority");
    }

    private static bool Focused()=>
#if THOIFNET_TEST
        // Either of the two isolated game windows can own desktop focus.
        NetworkSession.Instance?.Pilot is {OutputPilot:true,Open:true} || HeroExpeditionTest.DrivingElevatorInput || ArenaDualTest.Driving ||
#endif
        CoopSession.Active && CoopSession.Host && ActorContexts.Current?.Id==2 || Application.isFocused;
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var getter=AccessTools.PropertyGetter(typeof(Application),nameof(Application.isFocused));
        foreach(var instruction in code)
        {
            if(instruction.Calls(getter)) instruction.operand=AccessTools.Method(typeof(RemoteShootFocus),nameof(Focused));
            yield return instruction;
        }
    }
}

[DefaultExecutionOrder(-30000)]
internal sealed class NetworkInputPump : MonoBehaviour
{
    private void Update()
    {
        CoopSession.HeroInFlow?.Trade.RestoreInteractionCamera();
        Plugin.Instance.PollNetwork();
    }
    private void FixedUpdate()
    {
        NetworkSession.Instance?.BeforePhysics();
        HeroDualCamp.BeforePhysics();
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {Open:true} pilot && Time.timeScale>0)
        {
            pilot.StartedSteps++;
            if(pilot.WavePilot) pilot.BeginWaveStep();
        }
        if(SuikaPatternTest.Enabled && CoopSession.Host) SuikaPatternTest.BeforeStep();
        if(MotionShadowTest.Enabled) MotionShadowTest.BeforeStep(NetworkSession.Instance);
#endif
    }
}

// Keep the native per-press debounce, without one player's dash suppressing the other.
[HarmonyPatch]
internal static class ActorSprintDebounce
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(PlayerNormal),"TryConsumeSprintInput");
        yield return AccessTools.Method(typeof(PlayerNormal),"CheckFlyAndSprint");
    }

    internal static float Read(GameManager manager)=>CoopSession.Active && CoopSession.Host && !CoopSession.Movement?Mathf.Max(manager.CantOpen,ActorContexts.Current!.SprintDebounceUntil-Time.time):manager.CantOpen;
    private static void Write(GameManager manager,float delay)
    {
        if(CoopSession.Active && CoopSession.Host && !CoopSession.Movement) ActorContexts.Current!.SprintDebounceUntil=Time.time+delay;
        else manager.CantOpen=delay;
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var field=AccessTools.Field(typeof(GameManager),nameof(GameManager.CantOpen));
        foreach(var instruction in code)
        {
            if(Equals(instruction.operand,field))
            {
                var name=instruction.opcode==System.Reflection.Emit.OpCodes.Ldfld?nameof(Read):nameof(Write);
                instruction.opcode=System.Reflection.Emit.OpCodes.Call;instruction.operand=AccessTools.Method(typeof(ActorSprintDebounce),name);
            }
            yield return instruction;
        }
    }
}
