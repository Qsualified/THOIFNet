using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace THOIFNet;

internal static class ConsolidationTest
{
    internal static readonly string Scenario=Plugin.Isolated ? Environment.GetEnvironmentVariable("THOIFNET_CONSOLIDATION")??"" : "";
    internal static bool Enabled=>Scenario.Length!=0;
    internal static bool PressStart;
    internal static bool MoveAfterRejection;
    private static int withheldBossSamples;
    private static KeyTip? settingsTip;
    internal static bool SkipEarlyBoss(uint epoch)=>Scenario=="hud" && epoch==NetworkSession.Instance!.FirstTestBossEpoch+1 && withheldBossSamples++<8;
    private static readonly AccessTools.FieldRef<PausePanel,int> page=AccessTools.FieldRefAccess<PausePanel,int>("m_PageIndex");
    private static string Role=>CoopSession.Host?"host":"guest";

    internal static void Trace(string name)
    {
        if(Enabled)
            Plugin.Log.LogInfo($"CONSOLIDATION {name} role={Role} utc={DateTime.UtcNow.Ticks} ticks={Stopwatch.GetTimestamp()} frame={Time.frameCount} paused={Plugin.Instance.Paused} scale={Time.timeScale}");
    }

    internal static IEnumerator Wait(Func<bool> ready,string label,float seconds=10)
    {
        var deadline=Time.realtimeSinceStartupAsDouble+seconds;
        while(!ready())
        {
            if(Time.realtimeSinceStartupAsDouble>=deadline)
                throw new TimeoutException($"CONSOLIDATION {Role} {label} paused={Plugin.Instance.Paused} clock={Time.timeScale} pending={Plugin.Instance.RemotePausePending}");
            yield return null;
        }
    }

    private static bool Visible(PausePanel panel)=>panel.gameObject.activeInHierarchy &&
        panel.PanelFade.GetComponent<CanvasGroup>().alpha>.04f;
    internal static bool Operable(PausePanel panel)=>Visible(panel) && page(panel)==1 &&
        CoopHostPauseDelayShow.ContinueOperable(panel) && DynamicPanel.Instance.EnterCD<=0;

    internal static IEnumerator Esc()
    {
        PressStart=true;
        yield return null;
        yield return null;
        PressStart=false;
        yield return null;
    }

    internal static IEnumerator Run(NetworkSession session)
    {
        yield return Wait(()=>!CoopSession.Starting && (session.Host
            ?session.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready && Boss.Instance!=null && Boss.Instance.InCombat
            :session.World.Hud.Ready && session.World.ReceivedSnapshots>40),"combat",70);
        if(session.Host)
        {
            foreach(var actor in ActorContexts.Actors)
                using(actor.Enter()) actor.Player.InvincibleTime=99999;
            Boss.Instance.InvincibleTime=99999;
        }
        var peer=session.Host?"guest":"host";
        var root=Path.Combine(BepInEx.Paths.GameRootPath,"..","consolidation-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN"));
        var panel=PausePanel.Instance;
        var loops=Scenario=="settings"?2:6;
        if(Scenario is "timers" or "esc" or "esc-visible" or "refused" or "hud" or "switch" or "revive-transition" or "pause-rejection") loops=0;
        for(var i=0;i<loops;i++)
        {
            yield return new WaitForSecondsRealtime(.85f);
            File.WriteAllText(root+"-ready-"+i+"-"+Role,"");
            yield return Wait(()=>File.Exists(root+"-ready-"+i+"-"+peer),"peer ready "+i);
            var initiator=session.Host==(i%2==0);
            if(initiator)
            {
                Trace("open-input-"+i);
                yield return Esc();
            }
            yield return Wait(()=>Visible(panel),"visible "+i);
            yield return new WaitForEndOfFrame();
            Trace("visible-"+i);
            yield return Wait(()=>Operable(panel),"operable "+i);
            Trace("operable-"+i);
            yield return Wait(()=>Plugin.Instance.Paused && Time.timeScale==0,"confirmed "+i);
            Trace("confirmed-"+i);
            File.WriteAllText(root+"-open-"+i+"-"+Role,"");
            yield return Wait(()=>File.Exists(root+"-open-"+i+"-"+peer),"peer confirmed "+i);
            if(i<2) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"pause-"+i+".png"));
            if(initiator)
            {
                yield return new WaitForSecondsRealtime(.55f);
                if(Scenario=="settings")
                {
                    var settings=BaseSingleTon<SaveManager>.Instance.SettingData;
                    Trace($"settings-enter keyboard={InputMgr.IsKeyboard} save={settings!=null} saveCurrent={settings?.Current!=null} singleton={Singleton<SettingData>.Instance!=null} singletonCurrent={Singleton<SettingData>.Instance?.Current!=null}");
                    panel.Page1Btns[2].OnClick();
                    yield return Wait(()=>page(panel)==2,"settings page");
                    Trace("settings-page-open");
                    yield return new WaitForSecondsRealtime(.45f);
                    ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"settings-"+i+".png"));
                    var tips=panel.GetComponentsInChildren<KeyTip>(true).Where(CoopPauseSettingsTip.Matches).ToArray();
                    var hints=tips.Select(tip=>tip.GetComponent<TransImage>()).ToArray();
                    if(hints.Length==0 || hints.Any(hint=>hint.isActiveAndEnabled))
                        throw new InvalidOperationException("CONSOLIDATION controller-only hint is visible to keyboard");
                    // Match the device switch side effects of InputMgr.ChangeAction.
                    // A mixed mouse raycaster and controller state can send a native
                    // OnPointerEnter to the controller layout during the transition.
                    var input=MonoSingleton<InputMgr>.Instance;
                    InputMgr.IsKeyboard=false;
                    InputMgr.ControllerChange?.Invoke(0);
                    Cursor.visible=false;
                    input.Raycaster.enabled=false;
                    yield return Wait(()=>hints.Any(hint=>hint.isActiveAndEnabled),"native gamepad glyph");
                    Trace("settings-gamepad-glyph");
                    InputMgr.WestD?.Invoke(1);
                    yield return Wait(()=>OtherSettingPanel.Instance.gameObject.activeInHierarchy,"controller opens other settings");
                    Trace("settings-subpage-open");
                    yield return new WaitForSecondsRealtime(.35f);
                    ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"settings-controller-"+i+".png"));
                    OtherSettingPanel.Instance.Back();
                    yield return Wait(()=>!OtherSettingPanel.Instance.gameObject.activeInHierarchy,"other settings closes");
                    Trace("settings-subpage-closed");
                    AccessTools.Method(typeof(InputMgr),"ChangeAction").Invoke(input,new object?[]{null});
                    yield return Wait(()=>hints.All(hint=>!hint.isActiveAndEnabled),"keyboard hides unbound hint again");
                    var graphic=AccessTools.Field(typeof(KeyTip),"m_Image");
                    settingsTip=tips.FirstOrDefault(tip=>graphic.GetValue(tip) is TransImage image && !image.enabled);
                    InputMgr.EastD?.Invoke(1);
                    yield return Wait(()=>Operable(panel),"return from settings");
                    Trace("settings-return-"+i);
                    yield return new WaitForSecondsRealtime(.55f);
                }
                Trace("continue-"+i);
                panel.Page1Btns[0].OnClick();
            }
            yield return Wait(()=>!Plugin.Instance.Paused && Time.timeScale==1,"running clock "+i,Scenario=="settings"?30:10);
            Trace("clock-resumed-"+i);
            yield return Wait(()=>!panel.gameObject.activeInHierarchy,"hidden "+i);
            Trace("hidden-"+i);
        }
        if(Scenario is "timers" or "esc" or "esc-visible" or "refused")
        {
            // Keep the first native Show pending long enough for both input edges. The
            // "esc" arm also reproduces the old local Show guard before the first paint.
            if(session.Host)
            {
                if(Scenario=="refused") DynamicPanel.Instance.CantOpenOther=3f;
                else panel.ShowDelay=.65f;
                File.WriteAllText(root+"-pending","");
                yield return Wait(()=>File.Exists(root+"-sent"),"guest sent");
            }
            else
            {
                yield return Wait(()=>File.Exists(root+"-pending"),"host armed");
                if(Scenario!="timers")
                {
                    if(Scenario=="esc") DynamicPanel.Instance.CantOpenOther=.5f;
                    Trace("esc-first");
                    yield return Esc();
                    if(Scenario!="esc")
                    {
                        yield return Wait(()=>Visible(panel),"optimistic visible");
                        yield return new WaitForEndOfFrame();
                        Trace("optimistic-visible");
                        if(Plugin.Instance.Paused || Time.timeScale!=1)
                            throw new InvalidOperationException("CONSOLIDATION guest preview owned the clock");
                    }
                    if(Scenario!="refused")
                    {
                        Trace("esc-second");
                        yield return Esc();
                    }
                }
                else
                {
                    session.RequestPause(true);
                    session.RequestPause(true);
                    session.RequestPause(false);
                }
                File.WriteAllText(root+"-sent","");
            }
            var deadline=Time.realtimeSinceStartupAsDouble+2.2;
            while(Time.realtimeSinceStartupAsDouble<deadline)
            {
                if(Plugin.Instance.Paused || Time.timeScale!=1 || (Scenario=="timers" && panel.gameObject.activeInHierarchy))
                    throw new InvalidOperationException("CONSOLIDATION "+Role+" cancelled opening froze the round");
                yield return null;
            }
            if(panel.gameObject.activeInHierarchy || Plugin.Instance.RemotePausePending)
                throw new InvalidOperationException("CONSOLIDATION cancelled menu is still pending or open");
            Trace("cancel-pass");
        }
        if(Scenario=="pause-rejection") yield return PauseRejection(session,root,panel);
        if(Scenario=="hud") yield return HudRestart(session,root,peer);
        if(Scenario=="switch") yield return RestartWhileOpening(session,panel);
        if(Scenario=="revive-transition") yield return ReviveTransition(session);
        Performance.Save();
        Plugin.Log.LogInfo("CONSOLIDATION COMPLETE "+Role+" "+Scenario);
        File.WriteAllText(root+"-done-"+Role,"");
        yield return Wait(()=>File.Exists(root+"-done-"+peer),"peer complete",Scenario=="revive-transition"?25:10);
    }

    private static IEnumerator PauseRejection(NetworkSession session,string root,PausePanel panel)
    {
        uint epoch=session.Epoch;
        if(session.Host)
        {
            var music=(bool)JObject.FromObject(BattleMusic.Report)["paused"]!;
            File.WriteAllText(root+"-stale-ready","");
            yield return Wait(()=>File.Exists(root+"-stale-sent"),"stale request sent");
            yield return new WaitForSecondsRealtime(.2f);
            if(Plugin.Instance.Paused || Plugin.Instance.RemotePausePending || Time.timeScale!=1 || Visible(panel))
                throw new InvalidOperationException("Stale epoch changed the host's state");
            CoopSession.Starting=true;
            File.WriteAllText(root+"-reject-ready","");
            yield return Wait(()=>File.Exists(root+"-rejected"),"guest recovered while starting");
            if(Plugin.Instance.Paused || Plugin.Instance.RemotePausePending || Time.timeScale!=1 || Visible(panel) ||
                (bool)JObject.FromObject(BattleMusic.Report)["paused"]! !=music)
                throw new InvalidOperationException("Guest pause rejection changed the host's state");
            CoopSession.Starting=false;
            var player=ActorContexts.Actors[1].Player;
            float x=player.transform.position.x;
            File.WriteAllText(root+"-move-ready","");
            yield return Wait(()=>Mathf.Abs(x-player.transform.position.x)>.3f,"guest movement after rejection");
            File.WriteAllText(root+"-moved","");
        }
        else
        {
            yield return Wait(()=>File.Exists(root+"-stale-ready"),"host running");
            session.Send(Message.PauseRequest,w=>Protocol.WritePause(w,epoch-1,true));
            File.WriteAllText(root+"-stale-sent","");
            yield return Wait(()=>File.Exists(root+"-reject-ready"),"host starting gate");
            DynamicPanel.Instance.CantOpenOther=0;
            panel.Show();
            if(!Plugin.Instance.GuestPausePreview)
                throw new InvalidOperationException("Guest did not enter preview before rejection");
            CoopSession.Starting=true;
            yield return Wait(()=>!Plugin.Instance.GuestPausePreview && !Visible(panel),"preview clear while starting");
            if(Plugin.Instance.GuestWantsPause || Plugin.Instance.Paused || Time.timeScale!=1)
                throw new InvalidOperationException("Guest pause intent or clock survived rejection");
            File.WriteAllText(root+"-rejected","");
            CoopSession.Starting=false;
            yield return Wait(()=>File.Exists(root+"-move-ready"),"host input ready");
            MoveAfterRejection=true;
            yield return Wait(()=>File.Exists(root+"-moved"),"host received guest input");
            MoveAfterRejection=false;
            DynamicPanel.Instance.CantOpenOther=0;
            panel.Show();
        }
        yield return Wait(()=>Plugin.Instance.Paused && Operable(panel),"same-epoch pause");
        File.WriteAllText(root+(session.Host?"-paused-host":"-paused-guest"),"");
        yield return Wait(()=>File.Exists(root+(session.Host?"-paused-guest":"-paused-host")),"both panels confirmed");
        if(!session.Host) panel.Hide();
        yield return Wait(()=>!Plugin.Instance.Paused && !Visible(panel) && Time.timeScale==1,"same-epoch resume");
        if(session.Epoch!=epoch) throw new InvalidOperationException("Pause retry changed epochs");
        Trace("rejected preview, restored input and same-epoch retry PASS");
    }

    internal static void CheckSettingsAfterLeave()
    {
        if(Scenario!="settings") return;
        if(settingsTip==null)
        {
            Trace("settings native hint instance absent after leave");
            return;
        }
        var keyboard=InputMgr.IsKeyboard;
        InputMgr.IsKeyboard=false;
        try {AccessTools.Method(typeof(KeyTip),"UpdateUI",Type.EmptyTypes).Invoke(settingsTip,null);}
        finally {InputMgr.IsKeyboard=keyboard;}
        if(!settingsTip.GetComponent<TransImage>().enabled)
            throw new InvalidOperationException("CONSOLIDATION reused native controller hint remained hidden after leave");
        Trace("settings native controller hint restored after leave");
    }

    internal static IEnumerator PauseForDisconnect(NetworkSession session)
    {
        yield return Wait(()=>session.Host
            ?session.RemoteReady && !CoopSession.Starting && ActorContexts.Actors.Count==2 &&
                ActorContexts.Actors[1].Ready && Boss.Instance!=null && Boss.Instance.InCombat
            :session.World.Hud.Ready && !CoopSession.Starting && session.World.ReceivedSnapshots>40,"combat before disconnect",65);
        if(session.Host) PausePanel.Instance.Show();
        yield return Wait(()=>Operable(PausePanel.Instance) && Plugin.Instance.Paused && Time.timeScale==0,"armed disconnect");
        Plugin.Log.LogInfo("CONSOLIDATION DISCONNECT ARMED "+Role);
    }

    private static IEnumerator RestartWhileOpening(NetworkSession session,PausePanel panel)
    {
        var epoch=session.Epoch;
        if(session.Host)
        {
            panel.ShowDelay=.65f;
            yield return Esc();
            if(!CoopPauseTasks.HasPendingOpen(panel) || panel.gameObject.activeInHierarchy)
                throw new InvalidOperationException("CONSOLIDATION no native show pending at restart");
            Trace("show-queued-before-restart");
            session.RequestRestart();
        }
        yield return Wait(()=>session.Epoch!=epoch && !CoopSession.Starting,"restart after queued show",65);
        yield return new WaitForSecondsRealtime(.8f);
        if(panel.gameObject.activeInHierarchy || PausePanel.Instance.gameObject.activeInHierarchy || Plugin.Instance.Paused || Time.timeScale!=1)
            throw new InvalidOperationException("CONSOLIDATION old pause reopened after restart");
        Trace("restart-cancel-pass");
    }

    private static IEnumerator ReviveTransition(NetworkSession session)
    {
        foreach(var restart in new[]{true,false})
        {
            var epoch=session.Epoch;
            var deadline=Time.realtimeSinceStartupAsDouble;
            CoopActor? old=null;
            if(session.Host)
            {
                yield return Wait(()=>session.RemoteReady && !CoopSession.Starting &&
                    ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready &&
                    Boss.Instance!=null && Boss.Instance.InCombat,"combat before revival teardown",65);
                old=ActorContexts.Actors[restart?1:0];
                using(old.Enter())
                {
                    old.Player.CurHP=1;
                    old.Player.Invincible=false;
                    old.Player.InvincibleTime=0;
                    old.Player.SpecialInvincibleTime=0;
                    old.Player.踢飞(18f,new Vector2(6f,4f));
                    old.Player.Hit(null,2,true);
                }
                yield return Wait(()=>old.Dead,"native lethal hit before teardown");
                deadline=Time.realtimeSinceStartupAsDouble+15.25;
                Trace($"revive-pause-gates victim={old.Id} ambient={ActorContexts.Resolve(Player.Instance)?.Id} canOpen={Player.CanOpenPause} cooldown={Player.Instance.CanOpenPauseTime} operations={BaseMonoSingleTon<GameManager>.Instance.CanOparte} dynamic={DynamicPanel.Instance.CantOpenOther}");
                yield return Wait(()=>DynamicPanel.Instance.CantOpenOther<=0 && Player.CanOpenPause &&
                    Player.Instance.CanOpenPauseTime<0 && Player.Instance.CanOpenPausePanel(),"native pause eligibility after death");
                yield return Esc();
                var menu=PausePanel.Instance;
                yield return Wait(()=>Plugin.Instance.Paused && Visible(menu),"real pause before revival teardown");
                yield return new WaitForSecondsRealtime(.55f);
                Trace("revive-pending-"+(restart?"restart":"exit"));
                menu.Page1Btns[restart?1:3].OnClick();
            }
            if(restart)
            {
                yield return Wait(()=>session.Epoch!=epoch && !CoopSession.Starting,"paused revival reload",65);
                if(session.Host)
                {
                    yield return Wait(()=>ActorContexts.Actors[1].Ready && Boss.Instance!=null && Boss.Instance.InCombat,
                        "new boss before waiting out original revival",65);
                    Boss.Instance.InvincibleTime=99999;
                }
            }
            else
                yield return Wait(()=>CoopSession.CampOverlay && !CoopSession.Starting && !session.InBattle && session.Lobby.Selecting && session.Connected,
                    "paused revival exit to Boss page",65);
            if(session.Host)
            {
                while(Time.realtimeSinceStartupAsDouble<deadline) yield return null;
                if(old==null || old.Player!=null || !old.Dead || Plugin.Instance.Paused || Time.timeScale!=(restart?1:0))
                    throw new InvalidOperationException("CONSOLIDATION old revival remained eligible after transition");
            }
            Trace("revive-cancel-"+(restart?"restart":"exit"));
        }
    }

    private static IEnumerator HudRestart(NetworkSession session,string root,string peer)
    {
        var hud=session.World.Hud;
        yield return Wait(()=>hud.Ready && hud.BossMax>0 && hud.Portrait.Length>0 && hud.Stage>0,"first round boss HUD");
        Trace("hud-before-restart portrait="+hud.Portrait+" stage="+hud.Stage);
        File.WriteAllText(root+"-boss-"+Role,"");
        yield return Wait(()=>File.Exists(root+"-boss-"+peer),"peer boss before restart");
        if(session.Host) session.RequestRestart();
        yield return Wait(()=>session.Epoch==session.FirstTestBossEpoch+1 && hud.Ready,"first HUD in new round",45);
        var invalid=hud.BossMax!=0 || hud.BossHp!=0 || hud.Stage!=0 || hud.StageCount!=0 ||
            hud.BossName.Length!=0 || hud.BossBackground.Length!=0 || hud.Portrait.Length!=0 || hud.StageName.Length!=0 ||
            hud.StageIcon.Length!=0 || hud.StageCountIcon.Length!=0 || hud.Invincible || hud.CountdownVisible || hud.Countdown!=0;
        Trace($"hud-first-packet epoch={session.Epoch} max={hud.BossMax} stage={hud.Stage} portrait={hud.Portrait} p2={hud.Players[1].Hp}/{hud.Players[1].MaxHp}");
        if(!session.Host)
        {
            yield return new WaitForEndOfFrame();
            var panel=BattlePanel.Instance;
            var bossVisible=panel.BossFade.gameObject.activeInHierarchy && panel.BossFade.GetComponent<CanvasGroup>().alpha>.04f;
            var playerVisible=CoopHud.HealthRoot!=null && CoopHud.HealthRoot.gameObject.activeInHierarchy;
            Trace($"hud-first-frame bossVisible={bossVisible} playerVisible={playerVisible}");
            ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"hud-first-without-boss.png"));
            yield return null;
            if(bossVisible || !playerVisible) throw new InvalidOperationException("CONSOLIDATION first HUD frame is incorrect");
        }
        if(invalid || hud.Players[1].MaxHp<=0)
            throw new InvalidOperationException("CONSOLIDATION new epoch HUD contained stale boss fields or no P2");
        yield return Wait(()=>hud.BossMax>0 && hud.Stage>0,"current boss arrives");
        if(!session.Host)
        {
            yield return new WaitForEndOfFrame();
            yield return Wait(()=>BattlePanel.Instance.BossFade.gameObject.activeInHierarchy,"current boss is rendered");
            Trace("hud-first-valid-frame");
            ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"hud-first-valid-boss.png"));
        }
    }
}

[HarmonyPatch(typeof(InputMgr),"Update")]
internal static class ConsolidationPauseInputTest
{
    private static bool Prepare()=>ConsolidationTest.Enabled || ReviveAuditTest.Enabled && ReviveAuditTest.PauseMenu ||
        HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="EndSettings";
    private static bool started;

    [HarmonyPriority(Priority.First)]
    private static void Postfix()
    {
        var press=ConsolidationTest.PressStart;
        InputMgr.Startt=press?1f:0f;
        if(press && !started) InputMgr.StartD?.Invoke(1);
        started=press;
    }
}
