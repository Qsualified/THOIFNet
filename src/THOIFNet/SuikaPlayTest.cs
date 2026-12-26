#if THOIFNET_TEST
using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool MovingPlay=>WaveMode=="output-move" && Plugin.Isolated && Plugin.LoopbackTest;
    internal bool DemoPlay=>MovingPlay && Environment.GetEnvironmentVariable("THOIFNET_DEMO_PLAY")=="1";
    internal bool Play=>MovingPlay || WaveMode=="output-play" && Plugin.Isolated && Plugin.LoopbackTest;

    internal void DrawDemoOverlay()
    {
        if(!DemoPlay) return;
        string role=room.Host?"P1 房主 (Host)":"P2 客机 (Guest · 本地零延迟)";
        int sim=room.DemoLatencyMs;
        string net=sim>0?$"RTT: {room.Ping}ms (模拟延迟 +{sim}ms)":$"RTT: {room.Ping}ms (本机回环)";
        string hp=actor?.Player!=null?$"HP {Mathf.CeilToInt(actor.Player.CurHP)}/{Mathf.CeilToInt(actor.Player.MaxHP)} · LV {actor.Player.CurLevel}":"准备中...";
        string boss=room.Host && Boss.Instance!=null?$"萃香 HP {Mathf.CeilToInt(Boss.Instance.CurHP)}/{Mathf.CeilToInt(Boss.Instance.MaxHP)}":
            room.World.Hud is {Ready:true,BossMax:>0} hud?$"萃香 HP {Mathf.CeilToInt(hud.BossHp)}/{Mathf.CeilToInt(hud.BossMax)}":"萃香等待入场";
        string state=done?"本局已结束，即将自动重开（房主按 R 立即重开）":InputMgr.m_Focus?"【当前受控】移动/跳/冲刺/飞行/左键射击":"【后台待机】点击本窗口即可切过来操作";
        var width=Mathf.Min(470,Screen.width*.6f);
        GUILayout.BeginArea(new Rect(Screen.width-width-10,Screen.height-104,width,94),GUI.skin.box);
        GUILayout.Label($"<b>THOIFNet 2.0 手感 Demo</b>  |  {role}");
        GUILayout.Label($"{net}  |  {hp}  |  {boss}");
        GUILayout.Label($"{state}  |  房主按 R 重开 · 关窗退出");
        GUILayout.EndArea();
    }

    private bool movingFireVerified;

    private sealed partial class StageRun
    {
        private float playExp;
        private int movingShots,airShots,highestLevel;
        private bool goLeft;
        private int dodgeUntil;
        private bool dash;
        private int focusStep=-1,jumpsBeforeLoss;
        internal bool Reentered {get;private set;}

        private void PlayInput()
        {
            if(pilot.DemoPlay) return;
            if(pilot.MovingPlay && epoch==2)
            {
                if(focusStep<0)
                {
                    focusStep=Step;
                    jumpsBeforeLoss=pilot.actor.Player.PlayerJump.TakeoffSequence;
                    MonoSingleton<InputMgr>.Instance.ResetValue(false);
                    if(InputMgr.m_Focus || !jumpBlocked()) throw new InvalidOperationException("Jump still enabled after focus loss");
                    Plugin.Log.LogInfo($"PLAY focus lost P{pilot.actor.Id} step={Step}");
                    return;
                }
                if(Step==focusStep) return;
                pilot.RestorePilotFocus();
                int age=Step-focusStep;
                GameInput.Apply(new GameInput {MouseAim=true,MouseWorld=aimPoint,Jump=age<9?1:0,Shoot=releases==0?1:0});
                if(!Reentered && pilot.actor.Player.PlayerJump.TakeoffSequence>jumpsBeforeLoss &&
                    InputMgr.m_Focus && RoundPresentation.Phase==RoundDisplay.Combat &&
                    (room.Host ? hits[0]>0 && hits[1]>0 : credited.Count>0))
                {
                    Reentered=true;
                    Plugin.Log.LogInfo($"PLAY reentered P{pilot.actor.Id} epoch={epoch} age={age} jumps={pilot.actor.Player.PlayerJump.TakeoffSequence-jumpsBeforeLoss} ice={localIce} hits={(room.Host?hits[0]:credited.Count)}");
                }
                return;
            }
            // Let P1 finish unless downed. A lone P2 waits for the previous volley to settle.
            bool guestFire=pilot.MovingPlay ? (PeerDown?views.Count==0:highestLevel<3) : releases<65;
            bool shoot=finisher==0 && !pilot.actor.Dead && (room.Host || guestFire);
            if(shoot && !held) presses++;
            held=shoot;
            var input=new GameInput {MouseAim=true,MouseWorld=aimPoint,Shoot=shoot?1:0};
            if(pilot.MovingPlay && finisher==0 && !pilot.actor.Dead)
            {
                pilot.RestorePilotFocus();
                var pos=Player.Rigidbody2D.position;
                float dx=pos.x-pilot.origin.x;
                if(Mathf.Abs(dx)>6) goLeft=dx>0;
                if(goLeft) input.Left=1;
                else input.Right=1;
                if(Step>dodgeUntil+8 && Player.CurrentState.State==State.Normal)
                {
                    var heart=SuikaPatternTest.Center(pilot.heart);
                    var ahead=heart+Vector2.right*(Player.Rigidbody2D.linearVelocity.x*Time.fixedDeltaTime*7);
                    System.Collections.Generic.IEnumerable<Shot> shots=room.Host?native.Values:local.Values;
                    foreach(var shot in shots)
                    {
                        if((shot.Position(shot.Age+7)-ahead).sqrMagnitude>1.5f) continue;
                        dodgeUntil=Step+3;
                        dash=!pilot.actor.Player.Invincible && pilot.actor.Player.PlayerSprint.SprintCD<=0;
                        break;
                    }
                }
                if(Step<dodgeUntil)
                {
                    if(dash) input.Sprint=1;
                    else input.Jump=1;
                }
            }
            GameInput.Apply(input);
        }

        private void VerifyPlay(int stale)
        {
            if(pilot.DemoPlay) return;
            var p=pilot.actor.Player;
            int jumps=p.PlayerJump.TakeoffSequence-pilot.takeoffs;
            var report=new {room.Host,room.BossHp,pilot.actor.Dead,PeerDown,pilot.travel,pilot.sprintStarts,jumps,movingShots,airShots,highestLevel,presses,releases,localIce,guestIce,iceEnded,hits,damage,experience,
                simultaneous,levelShots,peerLevelShots,credits=credited.Count,receivedExp,shown,sameFrame,
                viewEnds,activeViews=views.Count,room.World.IceRegistrations,stale,losses,damageSteps,
                finisher,endTime,endHP,endEvents,awardExp,playExp,p.CurHP,p.CurLevel,p.CurExp,CoopSession.Result};
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"play-{epoch}.json"),json);
            Plugin.Log.LogInfo("PLAY report "+json);
            // A missing input sample must not prevent the independent check of the return flow.
            pilot.movingFireVerified=pilot.travel>=2 && jumps>0 && movingShots>0 && airShots>0 && highestLevel>=3;
            bool hostDown=room.Host?pilot.actor.Dead:PeerDown;
            bool guestFinishing=pilot.MovingPlay && !room.Host && PeerDown;
            if(stale!=0 || finisher!=(hostDown?2:1) || endTime<=0 ||
                !pilot.MovingPlay && losses==0 || losses!=deductions || losses!=resolved ||
                p.CurHP!=pilot.health-losses || (p.CurHP==0)!=pilot.actor.Dead ||
                !guestFinishing && presses!=1 || releases<65 || localIce!=2*releases ||
                beforeReward==null || awardExp!=5 || Mathf.Abs(p.CurExp-playExp-awardExp+(p.CurExp<playExp?Player.NeedExp[p.CurLevel-1]:0))>.002f ||
                !CoopSession.Finished || CoopSession.Result!=CoopText.Get("boss.win") ||
                (room.Host ? endEvents!=1 || iceEnded!=localIce+guestIce || ice.Count!=0 ||
                    hits[0]==0 || hits[1]==0 || Mathf.Abs(130f*room.BossHp/10f-damage[0]-damage[1])>.002f :
                    credited.Count==0 || viewEnds!=localIce || views.Count!=0 || sameFrame!=localIce))
                throw new InvalidOperationException("Incomplete normal two-player battle");
        }
    }
}
#endif
