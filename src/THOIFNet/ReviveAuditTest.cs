#if THOIFNET_TEST
using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal static class ReviveAuditTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_REVIVE_AUDIT")=="1";
    internal static readonly bool PauseMenu=Environment.GetEnvironmentVariable("THOIFNET_REVIVE_PAUSE_MENU")=="1";
    private static readonly bool strict=Environment.GetEnvironmentVariable("THOIFNET_REVIVE_STRICT")=="1";
    private static readonly int instanceSlot=Array.FindIndex(ActorContexts.Fields,f=>f.DeclaringType==typeof(Player) && f.Name==nameof(Player.Instance));
    private static readonly int bodySlot=Array.FindIndex(ActorContexts.Fields,f=>f.DeclaringType==typeof(Player) && f.Name==nameof(Player.Rigidbody2D));
    private static readonly int stateSlot=Array.FindIndex(ActorContexts.Fields,f=>f.DeclaringType==typeof(Player) && f.Name=="m_CurrentState");
    private static readonly double[] deadlines=new double[3];
    private static readonly bool[] entered=new bool[3];
    private static readonly bool[] nativeReset=new bool[3];
    private static bool spectated,resumeObserved;
    private static bool usablePose;
    private static bool jumpSent,visibleJump;
    private static float jumpY;
    private static double jumpAt;
    private static int eligibility;
    private static double firstInput=-1;
    private static double firstMove=-1;
    private static float firstX;
    private static bool sprintSent;
    private static bool recordedDash;

    internal static GameInput GuestInput(NetworkSession session)
    {
        var hud=session.World.Hud;
        var input=new GameInput {MouseAim=true,MouseWorld=session.World.BossPosition};
        if(!hud.Ready) return input;
        if(hud.Players[1].Dead)
        {
            if(!spectated)
            {
                spectated=true;
                Plugin.Log.LogInfo("REVIVEAUDIT guest observed P2 death");
                Plugin.Instance.StartCoroutine(CaptureHud("revive-dead"));
            }
            if(!PauseMenu) return input;
        }
        if(!spectated)
        {
            input.Shoot=1;
            return input;
        }
        resumeObserved|=Plugin.Instance.Paused;
        if(PauseMenu ? !resumeObserved || Plugin.Instance.Paused : !session.Prediction.Ready) return input;
        var now=Time.realtimeSinceStartupAsDouble;
        var rig=session.World.ReviveAuditRig;
        if(firstInput<0)
        {
            firstInput=now;
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest move-input t={now:F6} predictionReady={session.Prediction.Ready} hudDead={hud.Players[1].Dead}"));
        }
        if(!usablePose && rig!=null && !hud.Players[1].Dead && rig.gameObject.activeInHierarchy && rig.enabled)
        {
            usablePose=true;
            firstX=rig.bounds.center.x;
            Plugin.Instance.StartCoroutine(CaptureHud("revive-alive"));
        }
        var elapsed=now-firstInput;
        if(elapsed<.40) input.Right=1;
        if(usablePose && firstMove<0 && elapsed<.65 && rig!=null && rig.gameObject.activeInHierarchy && rig.enabled &&
            Mathf.Abs(rig.bounds.center.x-firstX)>.08f)
        {
            firstMove=now;
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest movement replicaMs={(now-firstInput)*1000:F3}"));
        }
        if(elapsed>=.44 && !sprintSent && (PauseMenu || session.Prediction.CanSprint))
        {
            sprintSent=true;
            input.Right=1;
            input.Sprint=1;
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest sprint-input t={now:F6} predictionReady={session.Prediction.Ready} canSprint={session.Prediction.CanSprint}"));
        }
        if(session.Prediction.RenderedSprints>0 && !recordedDash)
        {
            recordedDash=true;
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest sprint renderMs={session.Prediction.FeedbackP95Ms:F3}"));
            Plugin.Instance.StartCoroutine(CaptureHud("revive-sprint"));
        }
        if(elapsed>=.8 && elapsed<1.4) input.Shoot=1;
        if(PauseMenu && elapsed>=1.45 && !jumpSent && rig!=null)
        {
            jumpSent=true;
            jumpAt=now;
            jumpY=rig.bounds.center.y;
            input.Jump=1;
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest jump-input t={now:F6}"));
        }
        if(jumpSent && !visibleJump && now-jumpAt<.7 && rig!=null && rig.bounds.center.y>jumpY+.15f)
        {
            visibleJump=true;
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest jump-visible ms={(now-jumpAt)*1000:F3}"));
        }
        return input;
    }

    internal static void Eligibility(bool dead,bool movable,bool dash,uint ack)
    {
        if(!Enabled || !PauseMenu || !spectated) return;
        var current=(dead?1:0)|(movable?2:0)|(dash?4:0);
        if(eligibility==current) return;
        eligibility=current;
        Plugin.Log.LogInfo(FormattableString.Invariant(
            $"REVIVEAUDIT guest authority t={Time.realtimeSinceStartupAsDouble:F6} dead={dead} movable={movable} dash={dash} inputSequence={ack}"));
    }

    private static IEnumerator CaptureHud(string name)
    {
        if(name=="revive-dead")
        {
            // HUD and buffered poses arrive independently. Measure when the body
            // disappears, then take the spectator shot after playback has settled.
            var rig=NetworkSession.Instance!.World.ReviveAuditRig!;
            var start=Time.realtimeSinceStartupAsDouble;
            while(rig.enabled && rig.gameObject.activeInHierarchy) yield return null;
            var delay=Time.realtimeSinceStartupAsDouble-start;
            yield return new WaitForSecondsRealtime(.5f);
            Check(!rig.enabled || !rig.gameObject.activeInHierarchy,"P2 stays hidden while spectating");
            Plugin.Log.LogInfo(FormattableString.Invariant($"REVIVEAUDIT guest spectator hiddenMs={delay*1000:F3}"));
        }
        if(name=="revive-alive") yield return new WaitForSecondsRealtime(.25f);
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(Plugin.SaveDirectory,name+".png"));
    }
    private static int ActorFor(Component? component)=>component==null?0:ActorContexts.Resolve(component)?.Id??-1;

    internal static void Trace(CoopActor actor,string phase)
    {
        if(!Enabled) return;
        var now=Time.realtimeSinceStartupAsDouble;
        if(phase=="waiting") deadlines[actor.Id]=now+15;
        var storage=string.Join(",",ActorContexts.Actors.Select(a=>
            $"P{a.Id}:{ActorFor(ActorFields.Get(a.State,instanceSlot) as Component)}/{ActorFor(ActorFields.Get(a.State,bodySlot) as Component)}/{ActorFor(ActorFields.Get(a.State,stateSlot) as Component)}"));
        var save=BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data;
        var rawPlayer=ActorFor(Player.Instance);
        var body=ActorFor(Player.Rigidbody2D);
        var state=ActorFor(Player.CurrentState);
        var data=ActorContexts.Actors.Find(a=>ReferenceEquals(a.Data,save))?.Id??0;
        if(phase=="revive-inside") entered[actor.Id]=rawPlayer==actor.Id && body==actor.Id && state==actor.Id && data==actor.Id;
        if(phase=="native-reset") nativeReset[actor.Id]=true;
        Plugin.Log.LogInfo(FormattableString.Invariant(
            $"REVIVEAUDIT {phase} P{actor.Id} t={now:F6} frame={Time.frameCount} dueMs={(now-deadlines[actor.Id])*1000:F3} current={ActorContexts.Current?.Id??0} player/body/state/data={rawPlayer}/{body}/{state}/{data} stored={storage} dead={actor.Dead} canShoot={Player.CanShoot} canPause={Player.CanOpenPause} gate={Player.PlayerCantOprate} gm={BaseMonoSingleTon<GameManager>.Instance.CanOparte} paused={Plugin.Instance.Paused} scale={Time.timeScale} sprintDir={Player.SprintDir} shooting={Player.IsShooting} gravity={Player.Rigidbody2D.gravityScale} drag={Player.Rigidbody2D.linearDamping} sim={Player.Rigidbody2D.simulated}"));
    }

    internal static IEnumerator Host(NetworkSession session)
    {
        var limit=Time.realtimeSinceStartup+45;
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 ||
            !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat)
        {
            Check(Time.realtimeSinceStartup<limit,"combat ready");
            yield return null;
        }
        var method=AccessTools.Method(typeof(Player),"DieFunAtOrigin");
        var prefixes=Harmony.GetPatchInfo(method).Prefixes.Select(p=>p.PatchMethod.DeclaringType!.Name+"@"+p.priority);
        Plugin.Log.LogInfo("REVIVEAUDIT death prefixes "+string.Join(",",prefixes));
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) actor.Player.InvincibleTime=99999;
        Boss.Instance.InvincibleTime=99999;
        foreach(var id in new[]{2,1})
        {
            var actor=ActorContexts.Actors[id-1];
            var survivor=ActorContexts.Actors[2-id];
            Trace(actor,"before-hit");
            using(actor.Enter())
            {
                actor.Player.InvincibleTime=0;
                actor.Player.SpecialInvincibleTime=0;
                actor.Player.Invincible=false;
                actor.Player.CurHP=1;
                actor.Player.踢飞(18f,new Vector2(6f,4f));
                actor.Player.Hit(null,2,true);
            }
            limit=Time.realtimeSinceStartup+3;
            while(!actor.Dead)
            {
                Check(Time.realtimeSinceStartup<limit,"native hit reached cooperative death P"+id);
                yield return null;
            }
            Trace(actor,"after-hit");
            if(strict) Check(BaseMonoSingleTon<GameManager>.Instance.CanOparte,"native lethal hit kept global operations open");
            Check(!survivor.Dead && !CoopSession.Finished,"teammate still alive P"+survivor.Id);
            var hp=survivor.Player.CurHP;
            yield return new WaitForSecondsRealtime(.5f);
            Trace(actor,"during-wait");
            if(strict && (id==1 || PauseMenu))
            {
                while(Time.realtimeSinceStartupAsDouble<deadlines[id]-1.4) yield return null;
                if(PauseMenu)
                {
                    Plugin.Log.LogInfo($"REVIVEAUDIT host ESC with P{id} dead and P{survivor.Id} living");
                    yield return ConsolidationTest.Esc();
                    yield return ConsolidationTest.Wait(()=>Plugin.Instance.Paused && PausePanel.Instance.gameObject.activeInHierarchy,
                        "native ESC while spectating",1.2f);
                    Check(survivor.Player.PauseOpen && !actor.Player.PauseOpen,"only menu owner has PauseOpen");
                }
                else Plugin.Instance.OpenPause();
                while(Time.realtimeSinceStartupAsDouble<deadlines[id]+.6) yield return null;
                Trace(actor,"paused-past-deadline");
                Check(actor.Dead && Plugin.Instance.Paused && Time.timeScale==0,"expired revive remains pending while paused");
                if(PauseMenu)
                {
                    var menu=PausePanel.Instance;
                    var cooldown=actor.Player.CanOpenPauseTime;
                    menu.Page1Btns[0].OnClick();
                    yield return ConsolidationTest.Wait(()=>!menu.gameObject.activeInHierarchy && !Plugin.Instance.Paused,
                        "native continue after paused revival",3);
                    Check(!survivor.Player.PauseOpen && !actor.Player.PauseOpen,"native continue clears the original menu owner");
                    Check(actor.Player.CanOpenPauseTime<=cooldown,"cooldown did not migrate to the revived actor");
                    Plugin.Log.LogInfo($"REVIVEAUDIT PAUSE OWNER PASS P{survivor.Id}");
                }
                else Plugin.Instance.ClosePause();
            }
            limit=Time.realtimeSinceStartup+19;
            while(actor.Dead)
            {
                Check(Time.realtimeSinceStartup<limit,"revive deadline P"+id);
                yield return null;
            }
            Trace(actor,"next-frame");
            Plugin.Log.LogInfo($"REVIVEAUDIT ownership P{id} correct={entered[id]} nativeReset={nativeReset[id]} teammateHP={hp}->{survivor.Player.CurHP}");
            if(strict)
            {
                Check(entered[id],"revive scope owns P"+id);
                Check(survivor.Player.CurHP==hp,"teammate HP unchanged");
                using(actor.Enter())
                    Check(actor.Player.CurHP==actor.Player.MaxHP && !actor.Player.Die && Player.CurrentState.State==State.Normal &&
                        Player.Rigidbody2D.simulated && Player.PlayerCantOprate<=0,"healthy and controllable P"+id);
            }
            if(entered[id]) using(actor.Enter()) actor.Player.InvincibleTime=99999;
            if(strict && id==2)
            {
                var shots=ActionDiagnostics.Shots[1];
                var x=actor.Player.transform.position.x;
                yield return new WaitForSecondsRealtime(2.4f);
                Plugin.Log.LogInfo(FormattableString.Invariant(
                    $"REVIVEAUDIT host P2 inputs sprint={session.AcceptedSprints} rejected={session.RejectedSprints} dx={actor.Player.transform.position.x-x:F3} shots={ActionDiagnostics.Shots[1]-shots}"));
                Check(session.AcceptedSprints==1 && session.RejectedSprints==0 &&
                    Mathf.Abs(actor.Player.transform.position.x-x)>.3f && ActionDiagnostics.Shots[1]>shots,
                    "guest's first move, sprint and shoot reached the revived actor");
            }
        }
        Plugin.Log.LogInfo("REVIVEAUDIT HOST COMPLETE");
        CoopSession.Complete(true);
    }

    private static void Check(bool good,string message)
    {
        if(!good) throw new InvalidOperationException("REVIVEAUDIT "+message);
    }
}
#endif
