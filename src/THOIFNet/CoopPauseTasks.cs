using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// PETimer applies deletions after dispatch. Each native callback also needs to
// check that the operation which scheduled it still owns this pause panel.
internal static class CoopPauseTasks
{
    private sealed class Attempt(PausePanel panel,NetworkSession session,bool opening)
    {
        internal readonly PausePanel Panel=panel;
        internal readonly bool Opening=opening;
        private readonly uint epoch=session.Epoch;
        internal bool Started;
        internal bool Current=>ReferenceEquals(this,current) && Panel!=null && Panel==PausePanel.m_Instance &&
            NetworkSession.Instance==session && session.Epoch==epoch && session.InBattle &&
            !CoopSession.Starting && !CoopSession.Finished && !Plugin.Instance.LeavingRoom && !RoundPresentation.Blocked;
    }

    private static Attempt? current,dispatch;
    private static Player? pausedActor;
    private static Func<bool>? guestAudioOwner;
    private static bool schedulingGuestAudio;
    private static readonly AccessTools.FieldRef<PausePanel,int> page=AccessTools.FieldRefAccess<PausePanel,int>("m_PageIndex");
    private static readonly AccessTools.FieldRef<PanelBase,PanelFade> fade=AccessTools.FieldRefAccess<PanelBase,PanelFade>("m_PanelFade");
    private static readonly AccessTools.FieldRef<PanelBase,Tween> maskTween=AccessTools.FieldRefAccess<PanelBase,Tween>("m_FadeTween");
    private static readonly AccessTools.FieldRef<PanelFade,Tween> canvasTween=AccessTools.FieldRefAccess<PanelFade,Tween>("m_Tween");
    private static readonly AccessTools.FieldRef<PanelFade,int> fadeTask=AccessTools.FieldRefAccess<PanelFade,int>("task");

#if THOIFNET_TEST
    internal static bool HasPendingOpen(PausePanel panel)=>
        current is {Opening:true,Started:false} pending && pending.Panel==panel && pending.Current;
#endif

    internal static void CancelOpening()
    {
        if(current is not {Opening:true,Started:false} pending) return;
        current=null;
        // BeginPauseShow sets PauseOpen before PanelBase schedules DelayShow.
        // Cancelling that task skips both native paths that normally release the input lock.
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {} pilot && pausedActor!=null && pausedActor.PauseOpen)
            pilot.CancelledPendingPause=true;
#endif
        if(pausedActor!=null) pausedActor.PauseOpen=false;
        pausedActor=null;
        if(pending.Panel==null) return;
        pending.Panel.ClearTasks();
        pending.Panel.ShowDuration=false;
    }

    internal static void Reset()
    {
        HeroNativeAbandon.Cancel();
        var panel=current?.Panel;
        current=null;
        if(pausedActor!=null) pausedActor.PauseOpen=false;
        pausedActor=null;
        var guestPaused=guestAudioOwner!=null;
        guestAudioOwner=null;
        if(panel==null && !guestPaused) return;
        var active=panel!=null && panel.gameObject.activeSelf;
        if(panel!=null)
        {
            if(active) CloseSettingsPage(panel);
            HideImmediately(panel);
        }
#if THOIFNET_TEST
        if(Plugin.IsolatedQuitting) return;
#endif
        if(guestPaused || CoopSession.Host && active) ResumeEffects();
    }

    internal static void CloseSettingsPage(PausePanel panel)
    {
        CoopPauseMenu.CloseSettings(panel);
        switch(page(panel))
        {
            case 2: panel.CloseOtherPage();break;
            case 3: KeySettingPanel.Instance.Hide();break;
            case 4: ResolutionPanel.Instance.Hide();break;
        }
    }

    internal static void HideImmediately(PanelBase panel)
    {
        if(current?.Panel==panel) current=null;
        panel.ClearTasks();
        maskTween(panel)?.Kill();
        if(fade(panel) is {} panelFade && panelFade!=null) CancelFade(panelFade);
        panel.HideEvent=null;
        panel.ShowDuration=false;
        panel.HideDuration=false;
        panel.gameObject.SetActive(false);
    }

    internal static void CancelFade(PanelFade panel)
    {
        canvasTween(panel)?.Kill();
        TimeManager.Timer.DeleteTimeTask(fadeTask(panel));
    }

    internal static void GuestEffects(NetworkSession session,bool pause)
    {
        if(!pause)
        {
            guestAudioOwner=null;
            ResumeEffects();
            EventMgr.ExecuteEvent(EventName.Resume);
            return;
        }
        var epoch=session.Epoch;
        Func<bool> owner=null!;
        owner=()=>ReferenceEquals(guestAudioOwner,owner) && NetworkSession.Instance==session &&
            session.InBattle && session.Epoch==epoch && Plugin.Instance.Paused && !Plugin.Instance.LeavingRoom;
        guestAudioOwner=owner;
        SayMgr.Instance.transform.localScale=Vector3.zero;
        UIMgr.Instance.BattleTime.enabled=false;
        schedulingGuestAudio=true;
        try {AudioMgr.Pause();}
        finally {schedulingGuestAudio=false;}
        EventMgr.ExecuteEvent(EventName.Pause);
    }

    private static void ResumeEffects()
    {
        SayMgr.Instance.transform.localScale=Vector3.one;
        UIMgr.Instance.BattleTime.enabled=true;
        AudioMgr.Resume();
    }

    internal static void SetPauseOpen(Player player,bool value)
    {
        if(!CoopSession.Active) {player.PauseOpen=value;return;}
        if(value) pausedActor=player;
        (pausedActor!=null?pausedActor:player).PauseOpen=value;
    }

    internal static void SetCooldown(Player player,float seconds)
    {
        if(!CoopSession.Active) {player.CanOpenPauseTime=seconds;return;}
        if(pausedActor!=null) pausedActor.CanOpenPauseTime=seconds;
        pausedActor=null;
    }

    // Hide can also switch Static to Normal. When the ambient actor has changed,
    // neither the revived actor nor a dead menu owner should run that transition.
    internal static Player? PlayerForHide()=>CoopSession.Active && pausedActor!=Player.Instance?null:Player.Instance;

    internal static void ShowNow(PausePanel panel,Action show)
    {
        var attempt=new Attempt(panel,NetworkSession.Instance!,true);
        current=attempt;
        Run(attempt,show);
    }

    private static void Run(Attempt attempt,Action callback)
    {
        if(!attempt.Current) return;
        if(attempt.Opening && CoopSession.Host && CoopPausePanel.BlocksOpen)
        {
            CancelOpening();
            Plugin.Instance.RejectPendingPause();
            return;
        }
        attempt.Started=true;
        var previous=dispatch;
        dispatch=attempt;
        try {callback();}
        finally
        {
            dispatch=previous;
            if(attempt.Opening && attempt.Panel!=null && !attempt.Panel.gameObject.activeInHierarchy)
                attempt.Panel.ShowDuration=false;
        }
    }

    internal static int Schedule(PETimer timer,Action<int> callback,double delay,TimeUnit unit,int count,PanelBase panel,bool unscaled)
    {
        if(panel is LoadingPanel && CoopSession.Active)
            return ActorTimerPatch.ScheduleLoading(timer,callback,delay,unit,count,unscaled);
        if(panel is PausePanel menu && CoopSession.Active && NetworkSession.Instance is {InBattle:true} session)
        {
            var attempt=new Attempt(menu,session,!menu.HideDuration);
            current=attempt;
            if(attempt.Opening && CoopSession.Host) pausedActor=Player.Instance;
            var native=callback;
            callback=id=>Run(attempt,()=>native(id));
        }
        return unscaled?timer.AddUnscaledTimeTask(callback,delay,unit,count):timer.AddTimeTask(callback,delay,unit,count);
    }

    internal static int ScheduleAudio(PETimer timer,Action<int> callback,double delay,TimeUnit unit,int count)
    {
        var owner=dispatch;
        var guestOwner=schedulingGuestAudio?guestAudioOwner:null;
        if(owner==null && guestOwner==null) return timer.AddUnscaledTimeTask(callback,delay,unit,count);
        return timer.AddUnscaledTimeTask(id=>
        {
            if(owner?.Current==true || guestOwner?.Invoke()==true) callback(id);
        },delay,unit,count);
    }

    internal static int ScheduleDialogue(PETimer timer,Action<int> callback,double delay,TimeUnit unit,int count)
    {
        var owner=dispatch;
        if(owner==null) return timer.AddUnscaledTimeTask(callback,delay,unit,count);
        var frame=DialogueMgr.Instance.DialogueFrame;
        return timer.AddUnscaledTimeTask(_=>
        {
            if(owner.Current && frame!=null && DialogueMgr.Instance.DialogueFrame==frame) frame.gameObject.SetActive(false);
        },delay,unit,count);
    }
}

[HarmonyPatch]
internal static class CoopPauseNativeTimers
{
    // PanelBase tracks scaled and unscaled task IDs in separate lists. Select
    // the native unscaled branch before it registers the ID for ClearTasks.
    private static float PanelTimeScale(PanelBase panel) =>
        panel is LoadingPanel && CoopSession.Active ? 0f : Time.timeScale;

    private static readonly int startInput=Array.FindIndex(ActorContexts.Fields,
        field=>field.DeclaringType==typeof(InputMgr) && field.Name==nameof(InputMgr.Startt));

    private static float StartForActor()
    {
        // The guest already polls Start in InputMgr.Update. Also consume the
        // press which just closed the menu, including a host revived mid-press.
        if(HeroDualCombatBridge.DualActive && CoopGuestPause.ConsumePlayerStart) return 0;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {DemoPlay:true} && CoopGuestPause.ConsumePlayerStart) return 0;
#endif
        // The host still owns its menu input while spectating. Only the surviving
        // Player runs the native ESC eligibility checks in this case.
        if(CoopSession.Active && CoopSession.Host && ActorContexts.Current is {Id:2} &&
            ActorContexts.Primary is {Dead:true} primary)
            return (float)ActorFields.Get(primary.State,startInput)!;
        return InputMgr.Startt;
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(PanelBase),nameof(PanelBase.Show));
        yield return AccessTools.Method(typeof(PanelBase),nameof(PanelBase.Hide));
        yield return AccessTools.Method(typeof(AudioMgr),nameof(AudioMgr.Pause));
        yield return AccessTools.Method(typeof(PausePanel),"DelayShow");
        yield return AccessTools.Method(typeof(PausePanel),nameof(PausePanel.Hide));
        yield return AccessTools.Method(typeof(PausePanel),"DelayHide");
        yield return AccessTools.Method(typeof(Player),"Update");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase original)
    {
        var code=instructions.ToList();
        var unscaled=AccessTools.Method(typeof(PETimer),nameof(PETimer.AddUnscaledTimeTask));
        var scaled=AccessTools.Method(typeof(PETimer),nameof(PETimer.AddTimeTask));
        if(original.DeclaringType==typeof(Player))
        {
            var start=AccessTools.Field(typeof(InputMgr),nameof(InputMgr.Startt));
            foreach(var load in code.Where(i=>Equals(i.operand,start)))
            {
                load.opcode=OpCodes.Call;
                load.operand=AccessTools.Method(typeof(CoopPauseNativeTimers),nameof(StartForActor));
            }
        }
        else if(original.DeclaringType==typeof(PanelBase))
        {
            var clock=AccessTools.PropertyGetter(typeof(Time),nameof(Time.timeScale));
            foreach(var timer in new[]{scaled,unscaled,clock})
            {
                var call=code.Single(i=>i.Calls(timer));
                var panel=new CodeInstruction(OpCodes.Ldarg_0);
                call.MoveLabelsTo(panel);
                call.MoveBlocksTo(panel);
                code.Insert(code.IndexOf(call),panel);
                if(timer==clock)
                {
                    call.operand=AccessTools.Method(typeof(CoopPauseNativeTimers),nameof(PanelTimeScale));
                    continue;
                }
                code.Insert(code.IndexOf(call),new CodeInstruction(timer==unscaled?OpCodes.Ldc_I4_1:OpCodes.Ldc_I4_0));
                call.opcode=OpCodes.Call;
                call.operand=AccessTools.Method(typeof(CoopPauseTasks),nameof(CoopPauseTasks.Schedule));
            }
        }
        else if(original.DeclaringType==typeof(AudioMgr))
        {
            Replace(code.Single(i=>i.Calls(unscaled)),nameof(CoopPauseTasks.ScheduleAudio));
        }
        else
        {
            var pauseOpen=AccessTools.Field(typeof(Player),nameof(Player.PauseOpen));
            switch(original.Name)
            {
                case nameof(PausePanel.Hide):
                    var player=AccessTools.Field(typeof(Player),nameof(Player.Instance));
                    Replace(code.Single(i=>Equals(i.operand,player)),nameof(CoopPauseTasks.PlayerForHide));
                    break;
                case "DelayShow":
                    Replace(code.Single(i=>i.Calls(unscaled)),nameof(CoopPauseTasks.ScheduleDialogue));
                    // A second store clears the native flag if the pause cooldown rejects Show.
                    foreach(var store in code.Where(i=>i.StoresField(pauseOpen)))
                        Replace(store,nameof(CoopPauseTasks.SetPauseOpen));
                    break;
                case "DelayHide":
                    var cooldown=AccessTools.Field(typeof(Player),nameof(Player.CanOpenPauseTime));
                    Replace(code.Single(i=>Equals(i.operand,pauseOpen)),nameof(CoopPauseTasks.SetPauseOpen));
                    Replace(code.Single(i=>Equals(i.operand,cooldown)),nameof(CoopPauseTasks.SetCooldown));
                    break;
            }
        }
        return code;
    }

    private static void Replace(CodeInstruction instruction,string method)
    {
        instruction.opcode=OpCodes.Call;
        instruction.operand=AccessTools.Method(typeof(CoopPauseTasks),method);
    }
}
