using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using HarmonyLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UI;

#if THOIFNET_TEST

namespace THOIFNet;

// Bounded two-process fixture; all room changes still travel through the real UDP session.
internal static class FrontendTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetCommandLineArgs().Contains("--thoifnet-frontendtest");
    private static readonly List<object> checks=new List<object>();
    private static string Shared(string role)=>Path.GetFullPath(Path.Combine(Paths.GameRootPath,"..","frontend-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN")+"-"+role+"."));
    private static void Step(bool host,int value)=>File.WriteAllText(Shared(host?"host":"client")+value+".step","");
    private static int Other(bool host) {for(var i=30;i>=0;i--) if(File.Exists(Shared(host?"client":"host")+i+".step")) return i;return 0;}
    private static void Check(bool value,string text)
    {
        if(!value) throw new InvalidOperationException("FRONTENDTEST failed: "+text);
        checks.Add(new {Check=text,Passed=true});Plugin.Log.LogInfo("FRONTENDTEST check "+text);
    }
    private static IEnumerator Book(NetworkSession s)
    {while(s.InBattle || EncounterUI.Instance!=null || EquipmentUI.Instance?.Built!=true) yield return null;}
    private static IEnumerator Selection(NetworkSession s)
    {while(!s.Lobby.Selecting || EquipmentUI.Instance!=null || EncounterUI.Instance?.Built!=true) yield return null;}
    private static void ClickFocus(int index)=>EquipmentUI.Instance!.GetComponentsInChildren<NativeLobbyClick>(true).Single(c=>c.name==(index==0?"确认按钮":"CoopReturnToBoss")).OnPointerEnter(null!);
    private static void Confirm() {ClickFocus(0);InputMgr.SouthD?.Invoke(1);}
    private static void Back() {InputMgr.StartD?.Invoke(1);}
    private static void Depart()
    {
        // The page may already be torn down when this runs (leaving a battle rebuilds the room and
        // destroys the old clipboard first). Touching it threw from inside the test coroutine.
        if(EncounterUI.Instance==null) return;
        var view=NativeLobbyPage.Field<CompassPanel>(EncounterUI.Instance,"view");
        if(view==null || view.Depart==null) return;
        var click=view.Depart.GetComponent<NativeLobbyClick>();
        if(click!=null) click.Activate();
    }
    // Stability round: an opt-in second scenario that runs inside the same two isolated processes
    // after the existing front-end flow. It opens a second room through the normal NetworkSession
    // path, starts a real battle and then requires the real native pause controls to drive two
    // consecutive restarts and a real battle exit. No Player Shell, no new production accessor and
    // no game launch of its own: everything below uses members that already exist in production.
    private static readonly bool Stability=Enabled && Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_STABILITY")=="1";
    private static readonly System.Reflection.FieldInfo? NetworkField=AccessTools.Field(typeof(Plugin),"network");
    private static void Deadline(float until,string stage)
    {if(Time.realtimeSinceStartup>until) throw new TimeoutException("STABILITY timed out at "+stage);}
    // Shared() already ends with the role prefix plus a dot, so a bare name lands beside the steps.
    private static string Side(bool host,string name)=>Shared(host?"host":"client")+name+".txt";
    private static IEnumerator WaitStep(bool host,int step,string stage,float seconds=120)
    {
        var until=Time.realtimeSinceStartup+seconds;
        while(Other(host)<step) {Deadline(until,stage+": otherStep="+Other(host));yield return null;}
    }
    // Guest replica evidence without a test-only production accessor: every replicated entity is a
    // THOIFNet-Entity container under the replica root, so its existence is observable from outside.
    private static int VisualEntities()
    {
        var root=GameObject.Find("THOIFNet-Visuals");
        return root==null?0:root.GetComponentsInChildren<Transform>(true).Count(t=>t.name=="THOIFNet-Entity" && t.gameObject.activeInHierarchy);
    }
    private static IEnumerator StabilityBattle(bool host,NetworkSession s,string tag)
    {
        var until=Time.realtimeSinceStartup+120;
        while(!s.Connected) {Deadline(until,tag+": peer connection");yield return null;}
        while(!s.Lobby.ConfigurationReceived) {Deadline(until,tag+": room configuration");yield return null;}
        while(EncounterUI.Instance==null || !EncounterUI.Instance.Built || !s.Lobby.Selecting)
        {Deadline(until,tag+": native encounter page built="+(EncounterUI.Instance!=null && EncounterUI.Instance.Built)+" selecting="+s.Lobby.Selecting);yield return null;}
        // The host must not advance while the guest page is still building. The guest announces its
        // own built+selecting state by writing this marker; the host departs only after seeing the
        // exact same file. Candidate-v6 timed out here with selecting=False, so the old
        // "host departs as soon as its own page is ready" order is replaced by this handshake.
        var marker=Side(false,"selecting-"+s.Epoch);
        if(host)
        {
            while(!File.Exists(marker)) {Deadline(until,tag+": guest selection marker "+marker);yield return null;}
            Depart();
        }
        else File.WriteAllText(marker,s.Epoch.ToString());
        while(EquipmentUI.Instance?.Built!=true || EncounterUI.Instance!=null || s.Lobby.Selecting)
        {Deadline(until,tag+": native equipment page built="+(EquipmentUI.Instance?.Built)+" encounter="+(EncounterUI.Instance!=null)+" selecting="+s.Lobby.Selecting);yield return null;}
        s.Lobby.SetLocal(new LoadoutSelection(103,-1,-1));yield return null;
        if(!s.Lobby.Ready[s.Lobby.Local]) s.Lobby.ToggleReady();
        while(!s.InBattle) {Deadline(until,tag+": battle begin");yield return null;}
        while(RoundPresentation.Phase!=RoundDisplay.Combat)
        {
            // A pause menu left over from the previous action would hold the phase. Close it through
            // the same native path instead of waiting for a phase that cannot arrive.
            if(PausePanel.Instance!=null && PausePanel.Instance.gameObject.activeInHierarchy)
            {PausePanel.Instance.Hide();Plugin.Instance.ClosePause();}
            Deadline(until,tag+": combat phase="+RoundPresentation.Phase+" epoch="+s.Epoch+" paused="+Plugin.Instance.Paused);
            yield return null;
        }
    }
    // Opens the real pause menu. The host runs its own native Show path (it owns Player.Instance);
    // the guest drives the same ESC handler a real press runs, which is how an unfocused guest asks
    // the host for a pause. No pause gate is cleared here: if the game legitimately refuses to open
    // the menu, this must fail with the observed gate values instead of manufacturing success.
    private static IEnumerator OpenNativePauseMenu(bool host,string role)
    {
        var until=Time.realtimeSinceStartup+45;
        if(PausePanel.Instance.gameObject.activeInHierarchy)
        {
            for(var i=0;i<200 && PausePanel.Instance.gameObject.activeInHierarchy;i++)
            {PausePanel.Instance.Hide();Plugin.Instance.ClosePause();yield return null;}
            if(PausePanel.Instance.gameObject.activeInHierarchy) throw new TimeoutException("STABILITY "+role+": previous pause menu will not close");
        }
        while(DynamicPanel.Instance.EnterCD>0f) {Deadline(until,role+" entry cooldown");yield return null;}
        if(host) PausePanel.Instance.Show();
        else
        {
            InputMgr.Startt=1f;AccessTools.Method(typeof(CoopGuestPause),"Postfix")!.Invoke(null,null);
        }
        while(!PausePanel.Instance.gameObject.activeInHierarchy || !Plugin.Instance.Paused)
        {
            Deadline(until,role+" native pause menu: active=false paused="+Plugin.Instance.Paused+" timeScale="+Time.timeScale+" canOpen="+PauseGate());
            yield return null;
        }
        InputMgr.Startt=0f;
        if(!host) AccessTools.Method(typeof(CoopGuestPause),"Postfix")!.Invoke(null,null);
        yield return null;
        Check(PausePanel.Instance.gameObject.activeInHierarchy,role+" native pause menu is open");
        Check(Time.timeScale==0f,role+" native pause menu freezes the battle");
    }
    // Read-only diagnostic for the deadline message above: the native pause gate the game raises
    // during boss performances. Values are only reported, never written.
    private static float PauseGate()
    {
        if(ActorContexts.Actors.Count==0 || ActorContexts.Actors[0].Player==null) return -1f;
        using(ActorContexts.Actors[0].Enter()) return ActorContexts.Actors[0].Player.CanOpenPauseTime;
    }
    // Two different preconditions, because the two callers need opposite states.
    //
    // Opening a NEW menu has to wait for the session to be unpaused (and the native entry cooldown to
    // clear). Clicking a row of a menu that is ALREADY open must not: an open native menu is exactly
    // what keeps Plugin.Instance.Paused true, so waiting for it to clear never completes with the
    // panel visible and frozen - the fixture timed out there after the real host pause succeeded.
    // For that case only the native entry cooldown and the target row's own operability matter; the
    // row's precise assertions still run in the caller.
    private static IEnumerator StableForCooldown(string role,string action,int openRow=-1)
    {
        var until=Time.realtimeSinceStartup+20;
        if(openRow>=0)
        {
            while(DynamicPanel.Instance.EnterCD>0f)
            {Deadline(until,role+" "+action+" entry cooldown: enter="+DynamicPanel.Instance.EnterCD);yield return null;}
            while(true)
            {
                var panel=PausePanel.Instance;
                if(panel!=null && panel.gameObject.activeInHierarchy && panel.Page1Btns!=null && openRow<panel.Page1Btns.Count)
                {
                    var button=panel.Page1Btns[openRow];
                    if(button!=null && button.gameObject.activeInHierarchy && button.isActiveAndEnabled) break;
                }
                Deadline(until,role+" "+action+" native row " + openRow + " operability: paused="+Plugin.Instance.Paused+" enter="+DynamicPanel.Instance.EnterCD);
                yield return null;
            }
            yield break;
        }
        while(DynamicPanel.Instance.EnterCD>0f || Plugin.Instance.Paused)
        {Deadline(until,role+" "+action+" cooldown: enter="+DynamicPanel.Instance.EnterCD+" paused="+Plugin.Instance.Paused);yield return null;}
        yield return null;
    }
    // A restart returns to the intro presentation before combat; the next native click must not run
    // while RoundPresentation is still blocked, or the menu could not be opened at all.
    private static IEnumerator AwaitCombat(NetworkSession s,string tag)
    {
        var until=Time.realtimeSinceStartup+180;
        while(RoundPresentation.Phase!=RoundDisplay.Combat)
        {
            Deadline(until,tag+": combat phase="+RoundPresentation.Phase+" starting="+CoopSession.Starting+" inBattle="+s.InBattle+" epoch="+s.Epoch);
            yield return null;
        }
    }
    // The host menu must really be open because the guest asked for it, not because the honest
    // local ESC path ran. This is the unfocused-window case: the guest requests, the host shows.
    private static IEnumerator WaitHostPauseFromGuest(string role)
    {
        var until=Time.realtimeSinceStartup+45;
        while(!Plugin.Instance.Paused || PausePanel.Instance==null || !PausePanel.Instance.gameObject.activeInHierarchy)
        {
            Deadline(until,role+" host native menu for the guest pause request: paused="+Plugin.Instance.Paused+" panel="+(PausePanel.Instance!=null && PausePanel.Instance.gameObject.activeInHierarchy));
            yield return null;
        }
        yield return null;
        Check(PausePanel.Instance.gameObject.activeInHierarchy,"guest pause request opens the host native pause menu");
        Check(!Application.isFocused,"guest pause opened the native host menu while host window was unfocused");
        Check(Time.timeScale==0f,"guest pause request freezes the host battle");
        Check(!PausePanel.Instance.结束按钮.activeSelf,"host menu opened by the guest shows no give-up button");
        Check(PausePanel.Instance.ReStartBtn!=null && PausePanel.Instance.ReStartBtn.raycastTarget,"host menu opened by the guest keeps restart interactable");
    }
    // The guest's own pause mirror must close because the host answered, not because the test hid
    // it: the host restart hides its panel and resumes the clock, and Message.Pause mirrors that back
    // through the native Hide path on the guest.
    private static IEnumerator WaitGuestMirrorClosed(string role)
    {
        var until=Time.realtimeSinceStartup+45;
        while(PausePanel.Instance.gameObject.activeInHierarchy || Plugin.Instance.Paused || Time.timeScale==0f)
        {
            Deadline(until,role+" host pause mirror on the guest: panel="+PausePanel.Instance.gameObject.activeInHierarchy+" paused="+Plugin.Instance.Paused+" timeScale="+Time.timeScale);
            yield return null;
        }
        Check(!PausePanel.Instance.gameObject.activeInHierarchy,role+" host pause response closes the guest native pause mirror");
        Check(!Plugin.Instance.Paused && Time.timeScale==1f,role+" host pause response resumes the guest battle clock");
    }
    // Proof that the control used for the restart is the native one, without depending on a localized
    // label: the native Page1Btns[1] entry must be the panel's live pause-page row and the native
    // ReStartBtn must be interactable. The reload assertions after it prove the click really ran.
    private static void CheckNativeRestartControl(string role)
    {
        var panel=PausePanel.Instance;
        Check(panel.Page1Btns!=null && panel.Page1Btns.Count>1,role+" native pause page exposes its restart row");
        var button=panel.Page1Btns![1];
        if(button==null) throw new InvalidOperationException("FRONTENDTEST failed: "+role+" native restart button is missing");
        Check(button!.gameObject.activeInHierarchy,role+" native restart row is active on the paused page");
        Check(button.isActiveAndEnabled,role+" native restart row is enabled");
        Check(panel.ReStartBtn!=null && panel.ReStartBtn.raycastTarget && panel.ReStartBtn.color==Color.white,role+" native restart button is interactable");
    }
    private static int stabilityHostPlayerId;
    // Waits for the selected restart path to complete: exactly one new round on both peers, a new
    // host native primary Player identity and freshly rebuilt live guest replicas.
    private static IEnumerator AwaitReload(bool host,NetworkSession s,string tag,uint epochBefore)
    {
        var until=Time.realtimeSinceStartup+120;
        if(host)
        {
            while(CoopSession.Starting || ActorContexts.Actors.Count!=2 || ActorContexts.Actors[0].Player==null)
            {
                Deadline(until,tag+" host reload: starting="+CoopSession.Starting+" actors="+ActorContexts.Actors.Count+" epoch="+s.Epoch+" connected="+s.Connected);
                yield return null;
            }
            var rebuilt=ActorContexts.Actors[0].Player;
            var second=ActorContexts.Actors[1].Player;
            if(rebuilt==null) throw new InvalidOperationException("FRONTENDTEST failed: tag "+tag+" host primary Player is missing after the reload");
            var rebuiltId=rebuilt.GetInstanceID();
            Check(stabilityHostPlayerId==0 || stabilityHostPlayerId!=rebuiltId,tag+" replaces the host primary Player with a new native identity old="+stabilityHostPlayerId+" new="+rebuiltId);
            Check(second!=null,tag+" rebuilds the guest native actor");
            stabilityHostPlayerId=rebuiltId;
            Check(s.InBattle && !CoopSession.Starting,tag+" host is back in a live battle");
            Check(s.Epoch==epochBefore+1,tag+" opens exactly one new round on the host before="+epochBefore+" after="+s.Epoch);
            Plugin.Log.LogInfo("STABILITY reload role=host tag="+tag+" epoch="+s.Epoch+" player="+rebuiltId);
        }
        else
        {
            // The reload clears this peer's world counters, so the count may restart from zero:
            // follow the drop and then require it to advance again.
            var seen=s.World.ReceivedSnapshots;
            while(true)
            {
                Deadline(until,tag+" guest snapshots: seen="+seen+" now="+s.World.ReceivedSnapshots+" inBattle="+s.InBattle+" epoch="+s.Epoch);
                var now=s.World.ReceivedSnapshots;
                if(now<seen) seen=now;else if(now>seen) break;
                yield return null;
            }
            while(s.Epoch!=epochBefore+1)
            {
                Deadline(until,tag+" guest epoch: before="+epochBefore+" now="+s.Epoch+" inBattle="+s.InBattle);
                yield return null;
            }
            var visualUntil=Time.realtimeSinceStartup+120;
            while(VisualEntities()==0)
            {
                Deadline(visualUntil,tag+" guest replicas: visuals="+VisualEntities()+" snapshots="+s.World.ReceivedSnapshots+" inBattle="+s.InBattle+" epoch="+s.Epoch);
                yield return null;
            }
            Check(VisualEntities()>0,tag+" guest rebuilds live replicas for the new round");
            Check(s.InBattle,tag+" guest stays inside the battle session");
            Plugin.Log.LogInfo("STABILITY reload role=guest tag="+tag+" epoch="+s.Epoch+" visuals="+VisualEntities()+" snapshots="+s.World.ReceivedSnapshots);
        }
    }
    private static IEnumerator CheckEpochParity(bool host,NetworkSession s,int round,uint epochBefore)
    {
        File.WriteAllText(Side(host,"epoch"+round),s.Epoch.ToString());
        File.WriteAllText(Side(host,"delta"+round),(s.Epoch-epochBefore).ToString());
        var path=Shared(host?"client":"host")+"epoch"+round+".txt";
        var until=Time.realtimeSinceStartup+30;
        while(!File.Exists(path)) {Deadline(until,"round "+round+" peer epoch");yield return null;}
        var peerEpoch=int.Parse(File.ReadAllText(path).Trim());
        Plugin.Log.LogInfo("STABILITY epoch role="+(host?"host":"guest")+" round="+round+" before="+epochBefore+" after="+s.Epoch+" delta="+(s.Epoch-epochBefore)+" peer="+peerEpoch);
        Check(peerEpoch==s.Epoch,"restart "+round+" peers agree on the new round epoch local="+s.Epoch+" peer="+peerEpoch);
        // The selected production opens a new round on every restart, so the round identity must
        // advance exactly once on BOTH peers. A reload that keeps the same epoch (the base master
        // behaviour) is the exact symptom this scenario has to surface, so it fails here on purpose.
        Check(s.Epoch==epochBefore+1,"restart "+round+" opens exactly one new round on both peers before="+epochBefore+" after="+s.Epoch+" peer="+peerEpoch);
    }
    // The round identity before a restart is written by the peer that issues it, so both sides
    // compare the SAME baseline instead of racing the click.
    private static void MarkEpochBefore(bool host,int round,uint epoch)=>File.WriteAllText(Side(host,"before"+round),epoch.ToString());
    private static IEnumerator EpochBefore(bool host,int round,System.Action<uint> sink)
    {
        var path=Shared(host?"client":"host")+"before"+round+".txt";
        var until=Time.realtimeSinceStartup+45;
        while(!File.Exists(path)) {Deadline(until,"round "+round+" epoch baseline");yield return null;}
        sink(uint.Parse(File.ReadAllText(path).Trim()));
    }
    // Real native restart control: Page1Btns[1] is the panel's own restart row, and OnClick is the
    // same entry a mouse click runs. The co-op patch turns it into a session restart. The control is
    // proven by position, activity and the native interactable flag rather than a localized label,
    // and the epoch/Player assertions after the click prove the restart really ran.
    private static IEnumerator ClickNativeRestart(string role)
    {
        yield return StableForCooldown(role,"native restart",1);
        Check(PausePanel.Instance.gameObject.activeInHierarchy,role+" native restart click runs from an open pause menu");
        CheckNativeRestartControl(role);
        var panel=PausePanel.Instance;
        ClickPauseTransition(panel,panel.Page1Btns[1]);
        yield return null;
    }
    private static IEnumerator ClickNativeExit(string role)
    {
        var panel=PausePanel.Instance;
        yield return StableForCooldown(role,"settings",2);
        yield return CoopLobbyTest.OpenPauseSettings(panel);
        var button=CoopLobbyTest.PauseSettings(panel).Find("pause.returnCamp").GetComponent<SoraButton>();
        Check(button.gameObject.activeInHierarchy,role+" settings offer return to camp");
        Check(!panel.Depart.raycastTarget,role+" native give-up ribbon stays disabled");
        ClickPauseTransition(panel,button);
        yield return null;
    }
    private static void ClickPauseTransition(PausePanel panel,SoraButton button)
    {
        if(Environment.GetEnvironmentVariable("THOIFNET_PAUSE_DEFERRED_CLOSE")!="1") {button.OnClick();return;}
        var delay=panel.HideDelay;
        panel.HideDelay=.65f;
        try
        {
            Plugin.Log.LogInfo("STABILITY deferred native hide");
            button.OnClick();
        }
        finally {panel.HideDelay=delay;}
    }

    private static IEnumerator StabilitySelection(bool host,NetworkSession s,string tag,float seconds)
    {
        var until=Time.realtimeSinceStartup+seconds;
        while(!s.Connected) {Deadline(until,tag+": session disconnected");yield return null;}
        while(!s.Lobby.Selecting || EncounterUI.Instance==null || !EncounterUI.Instance.Built)
        {Deadline(until,tag+": selection selecting="+s.Lobby.Selecting+" encounter="+(EncounterUI.Instance!=null)+" built="+(EncounterUI.Instance!=null && EncounterUI.Instance.Built)+" inBattle="+s.InBattle+" epoch="+s.Epoch);yield return null;}
        Check(s.Connected,"stability keeps the session connected through "+tag);
        Check(!s.InBattle,"stability leaves the battle session on "+tag);
    }
    private static IEnumerator StabilityCase(bool host)
    {
        var role=host?"host":"guest";
        var field=NetworkField ?? throw new MissingFieldException("Plugin.network not found for the stability case");
        var session=new NetworkSession(host);
        field.SetValue(Plugin.Instance,session);
        // The driver clears TestRunning before EXIT READY; re-arm it so a stability failure aborts
        // the isolated run instead of being swallowed by the coroutine.
        var testRunning=Plugin.Instance.TestRunning;Plugin.Instance.TestRunning=true;
        Plugin.Log.LogInfo("STABILITY start role="+role);
        if(host)
        {
            if(!session.Listen(17780)) throw new IOException("STABILITY join port 17780 is occupied");
            Step(true,12);
        }
        else
        {
            yield return WaitStep(false,12,"host listening");
            if(!session.Connect("127.0.0.1",17780)) throw new IOException("STABILITY client network could not start");
        }
        yield return HeroExpeditionTest.EnterFromRoom(session,"stability");
        yield return StabilityBattle(host,session,"stability room");
        if(host) Check(ActorContexts.Actors.Count==2,"stability host builds both native actors for the opening battle");
        else Check(VisualEntities()>0,"stability guest renders the opening battle");
        var openingEpoch=session.Epoch;
        if(host) stabilityHostPlayerId=ActorContexts.Actors[0].Player!.GetInstanceID();
        Plugin.Log.LogInfo("STABILITY opening role="+role+" epoch="+openingEpoch+" visuals="+VisualEntities()+" snapshots="+session.World.ReceivedSnapshots);
        Step(host,13);yield return WaitStep(host,13,"opening battle");
        // Restart 1: the guest asks for a pause from a window that is never focused. The host must
        // show its own native pause menu, and the restart must come from that menu's own button.
        var firstEpoch=session.Epoch;
        if(!host)
        {
            yield return OpenNativePauseMenu(false,role+" pause request 1");
            Step(false,14);
            yield return WaitStep(false,15,"host native pause menu for the guest request");
            // The host restart hides its panel and resumes the clock, and Message.Pause mirrors that
            // back here. The mirror must close from the real host response, never from this side.
            yield return WaitStep(false,16,"host native restart issue");
            yield return WaitGuestMirrorClosed(role);
        }
        else
        {
            // Nothing is cleared here on purpose: a pause gate the game legitimately raised must
            // make this assertion fail, which is the behaviour under test.
            yield return WaitStep(true,14,"guest pause request 1");
            yield return WaitHostPauseFromGuest(role);
            // The baseline is written immediately before the native click, so it cannot race it.
            MarkEpochBefore(true,1,firstEpoch);
            Step(true,15);
            yield return ClickNativeRestart(role+" restart 1");
            Check(CoopSession.Starting,"restart 1 native restart click starts the host reload");
            Step(true,16);
        }
        yield return AwaitReload(host,session,"restart 1",firstEpoch);
        Step(host,17);yield return WaitStep(host,17,"restart 1 completed");
        yield return CheckEpochParity(host,session,1,firstEpoch);
        yield return AwaitCombat(session,"restart 1");
        // Restart 2: the guest restarts from a real native restart button in its own menu.
        var secondEpoch=session.Epoch;
        if(!host)
        {
            yield return OpenNativePauseMenu(false,role+" restart 2");
            MarkEpochBefore(false,2,secondEpoch);
            yield return ClickNativeRestart(role+" restart 2");
            Step(false,18);
        }
        else
        {
            yield return WaitStep(true,18,"guest restart 2 request");
            yield return EpochBefore(true,2,e=>secondEpoch=e);
        }
        if(host)
        {
            var waitRestart=Time.realtimeSinceStartup+15;
            while(session.Epoch==secondEpoch) {Deadline(waitRestart,"await guest restart request");yield return null;}
        }
        yield return AwaitReload(host,session,"restart 2",secondEpoch);
        Step(host,19);yield return WaitStep(host,19,"restart 2 completed");
        yield return CheckEpochParity(host,session,2,secondEpoch);
        yield return AwaitCombat(session,"restart 2");
        // Real guest battle exit through the native exit button: both peers must return to Boss
        // selection while the session stays connected, not just the one that clicked.
        if(!host)
        {
            yield return OpenNativePauseMenu(false,role+" battle exit");
            yield return ClickNativeExit("guest battle exit");
            Step(false,20);
        }
        else yield return WaitStep(true,20,"guest battle exit issued");
        yield return StabilitySelection(host,session,"guest battle exit",90);
        Step(host,21);yield return WaitStep(host,21,"guest battle exit");
        // Re-enter through the native pages. A fresh Begin is the one production path that is
        // expected to increment the round epoch, so this asserts the exact increment on both peers.
        var beforeReenter=session.Epoch;
        var playersBeforeReenter=host?(ActorContexts.Actors.Count>0&&ActorContexts.Actors[0].Player!=null?ActorContexts.Actors[0].Player!.GetInstanceID():0):0;
        yield return StabilityBattle(host,session,"re-enter room");
        Step(host,22);yield return WaitStep(host,22,"re-entered battle");
        Check(session.Epoch==beforeReenter+1,"re-enter increments the round epoch exactly once before="+beforeReenter+" after="+session.Epoch);
        if(host)
        {
            Check(ActorContexts.Actors.Count==2,"re-entered battle rebuilds both host actors");
            Check(ActorContexts.Actors[0].Player!=null && ActorContexts.Actors[0].Player!.GetInstanceID()!=playersBeforeReenter,"re-entered battle uses a new host primary Player identity");
        }
        else Check(VisualEntities()>0,"re-entered battle rebuilds guest replicas");
        Plugin.Log.LogInfo("STABILITY reenter role="+role+" before="+beforeReenter+" after="+session.Epoch+" visuals="+VisualEntities());
        // Real host battle exit, again through the native exit button.
        if(host)
        {
            yield return OpenNativePauseMenu(true,role+" battle exit");
            yield return ClickNativeExit("host battle exit");
            Step(true,23);
        }
        else yield return WaitStep(false,23,"host battle exit issued");
        yield return StabilitySelection(host,session,"host battle exit",90);
        Step(host,24);yield return WaitStep(host,24,"host battle exit");
        var leaveUntil=Time.realtimeSinceStartup+120;
        if(host) Plugin.Instance.LeaveRoom();
        while(CoopSession.Active || Plugin.Instance.LeavingRoom || field.GetValue(Plugin.Instance)!=null)
        {Deadline(leaveUntil,"stability cleanup: active="+CoopSession.Active+" leaving="+Plugin.Instance.LeavingRoom+" session="+(field.GetValue(Plugin.Instance)!=null));yield return null;}
        yield return null;
        Check(field.GetValue(Plugin.Instance)==null && !CoopSession.Active && !Plugin.Instance.LeavingRoom,"stability cleanup releases the second session");
        Check(GameObject.Find("THOIFNet-Visuals")==null,"stability cleanup clears the replica root");
        Check(EquipmentUI.Instance==null && EncounterUI.Instance==null,"stability cleanup clears the room pages");
        Check(MainMenuPanel.Instance!=null && MainMenuPanel.Instance.gameObject.activeInHierarchy,"stability cleanup restores the main menu");
        Plugin.Instance.TestRunning=testRunning;
        Plugin.Log.LogInfo("STABILITY RESULT role="+role+" PASS epoch="+session.Epoch);
        Step(host,25);yield return WaitStep(host,25,"stability cleanup");
    }
    private static IEnumerator Capture(string name)
    {
        yield return new WaitForSecondsRealtime(.4f);yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,name+".png"));
        yield return null;
    }
    private static IEnumerator Devices(GameObject root,string page)
    {
        // Isolated virtual-device checks must not compete with physical mouse motion.
        var mouse=Mouse.current;InputSystem.DisableDevice(mouse);
        var pad=InputSystem.AddDevice<Gamepad>();
        using(var action=new InputAction("FrontendDevice",InputActionType.Button,"<Gamepad>/rightShoulder"))
        {
            action.Enable();InputSystem.QueueStateEvent(pad,new GamepadState().WithButton(GamepadButton.RightShoulder));
            // Poll instead of a fixed delay: the virtual pad event needs a frame or two to be
            // picked up, and a fixed wait flaked whenever the machine was busy.
            var padDeadline=Time.realtimeSinceStartup+3;
            while(InputMgr.IsKeyboard && Time.realtimeSinceStartup<padDeadline) yield return null;
            Plugin.Log.LogWarning("PASSTHRU padcheck page="+page+" keyboard="+InputMgr.IsKeyboard);
            yield return Capture(page+"-gamepad-1080");EquipmentUI.DiagnosticsView(root,page+"-gamepad-hierarchy.json");
            InputSystem.QueueStateEvent(pad,new GamepadState());
        }
        InputSystem.RemoveDevice(pad);
        using(var action=new InputAction("FrontendKeyboard",InputActionType.Button,"<Keyboard>/f7"))
        {
            action.Enable();InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState(Key.F7));
            yield return new WaitForSecondsRealtime(.5f);Check(InputMgr.IsKeyboard,page+" native keyboard detection after removal");
            InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState());
            foreach(var tip in root.GetComponentsInChildren<KeyTip>().Where(t=>t.GetComponent<Graphic>().enabled))
            {
                var key=DataMgr.KeyAssetName[tip.GetKey(tip.Keyborad.ToString())]+(tip.Style==0?"":"_"+tip.Style);
                Check(tip.GetComponent<Image>().sprite.name==key,page+" bound keyboard icon "+tip.Keyborad);
            }
            yield return Capture(page+"-keyboard-1080");
        }
        var tips=root.GetComponentsInChildren<KeyTip>(true).Select(t=>new {Path=NodePath(t.transform),t.Keyborad,t.Gamepad,t.Style,t.enabled,t.gameObject.activeInHierarchy,Sprite=t.GetComponent<Image>()?.sprite?.name}).ToArray();
        var tools=root.GetComponentsInChildren<InputTipTool>(true).Select(t=>new {Path=NodePath(t.transform),Keyboard=t.KeyBoard.Select(g=>new{g.name,g.activeInHierarchy}).ToArray(),Gamepad=t.Gamepad.Select(g=>new{g.name,g.activeInHierarchy}).ToArray()}).ToArray();
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,page+"-input-tips.json"),JsonConvert.SerializeObject(new {tips,tools},Formatting.Indented));
        Screen.SetResolution(2560,1440,FullScreenMode.Windowed);yield return new WaitForSecondsRealtime(.5f);yield return Capture(page+"-keyboard-2k");
        Screen.SetResolution(1920,1080,FullScreenMode.Windowed);yield return new WaitForSecondsRealtime(.5f);
        InputSystem.EnableDevice(mouse);
    }
    private static string NodePath(Transform t) {var result=t.name;while(t.parent!=null) {t=t.parent;result=t.name+"/"+result;}return result;}
    internal static IEnumerator Probe()
    {
        var paths=new[]{DataMgr.AssetPathDic[EncounterCatalog.Level.bossId],DataMgr.AssetPathDic["决着"],UIMgr.Instance.获取挂载点和资源路径(PanelEnum.时空罗盘界面).Path,UIMgr.Instance.获取挂载点和资源路径(PanelEnum.符卡配置界面).Path};
        var prefabs=new List<GameObject>();
        foreach(var path in paths)
        {
            var task=BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<GameObject>(path);
            while(!task.GetAwaiter().IsCompleted) yield return null;prefabs.Add(task.GetAwaiter().GetResult().Result);
        }
        var die=UIMgr.Instance.Die;
        if(!Plugin.ClientTest && Environment.GetEnvironmentVariable("THOIFNET_AUDIT_INTROS")=="1")
        {
            var catalog=new List<object>();
            foreach(var definition in EncounterCatalog.Bosses) foreach(var hard in new[]{false,true})
            {
                if(hard && definition.Hard==null) continue;
                var level=BaseSingleTon<ConfigManager>.Instance.cfgLevel[definition.Mode(hard).level];
                var task=BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<GameObject>(DataMgr.AssetPathDic[level.bossId]);
                while(!task.GetAwaiter().IsCompleted) yield return null;
                var prefab=task.GetAwaiter().GetResult().Result;var start=prefab.GetComponent<Boss>().StartSpine;
                Check(start!=null,"native intro asset "+level.bossId);
                catalog.Add(new {level.bossId,Challenge=hard,Prefab=start!.name,Animations=start.GetComponentsInChildren<Spine.Unity.SkeletonGraphic>(true).Select(g=>new {g.name,g.startingAnimation,g.startingLoop,Duration=g.skeletonDataAsset.GetSkeletonData(false).FindAnimation(g.startingAnimation).Duration}).ToArray(),Events=start.GetComponentsInChildren<Animator>(true).SelectMany(a=>a.runtimeAnimatorController.animationClips).SelectMany(c=>c.events).Select(e=>new{e.functionName,e.stringParameter}).ToArray()});
            }
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"presentation-boss-catalog.json"),JsonConvert.SerializeObject(catalog,Formatting.Indented));
        }
        var visuals=new[]{prefabs[0].GetComponent<Boss>().StartSpine,prefabs[1],die.GetComponent<DieAnim>().Prefab};
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"presentation-clips.json"),JsonConvert.SerializeObject(visuals.Select(v=>new {v.name,Components=v.GetComponentsInChildren<MonoBehaviour>(true).Select(c=>c.GetType().Name).ToArray(),Animations=v.GetComponentsInChildren<Animator>(true).SelectMany(a=>a.runtimeAnimatorController.animationClips).Select(c=>new {c.name,c.length,c.isLooping,Events=c.events.Select(e=>new{e.functionName,e.stringParameter,e.time}).ToArray()}).ToArray(),Skeletons=v.GetComponentsInChildren<Spine.Unity.SkeletonGraphic>(true).Select(g=>new {g.name,g.startingAnimation,g.startingLoop,Animations=g.skeletonDataAsset.GetSkeletonData(false).Animations.Select(a=>new{a.Name,a.Duration}).ToArray()}).ToArray()}),Formatting.Indented));
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"native-page-tips.json"),JsonConvert.SerializeObject(prefabs.Skip(2).Select(p=>new {p.name,Tips=p.GetComponentsInChildren<KeyTip>(true).Select(t=>new {Path=NodePath(t.transform),Keyboard=t.Keyborad.ToString(),Gamepad=t.Gamepad.ToString(),t.Style,t.enabled,t.gameObject.activeSelf,Image=t.GetComponent<TransImage>()?.sprite?.name}).ToArray(),Tools=p.GetComponentsInChildren<InputTipTool>(true).Select(t=>new {Path=NodePath(t.transform),Keyboard=t.KeyBoard.Select(g=>NodePath(g.transform)).ToArray(),Gamepad=t.Gamepad.Select(g=>NodePath(g.transform)).ToArray()}).ToArray()}),Formatting.Indented));
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"presentation-prefabs.json"),JsonConvert.SerializeObject(new {Die=die.GetComponentsInChildren<Transform>(true).Select(t=>new{t.name,Components=t.GetComponents<Component>().Select(c=>c.GetType().Name).ToArray()}).ToArray(),Start=prefabs[0].GetComponent<Boss>().StartSpine.GetComponentsInChildren<Transform>(true).Select(t=>new{t.name,Components=t.GetComponents<Component>().Select(c=>c.GetType().Name).ToArray()}).ToArray(),Win=prefabs[1].GetComponentsInChildren<Transform>(true).Select(t=>new{t.name,Components=t.GetComponents<Component>().Select(c=>c.GetType().Name).ToArray()}).ToArray(),Actions=UnityEngine.Object.FindFirstObjectByType<PlayerInput>().actions.actionMaps.SelectMany(m=>m.actions).Where(a=>new[]{"South","East","Start","LT","RT"}.Contains(a.name)).Select(a=>new{a.name,Bindings=a.bindings.Select(b=>b.effectivePath).ToArray()}).ToArray()},Formatting.Indented));
    }
    private static uint inputEpoch;
    private static float combatAt;
    internal static GameInput Input(NetworkSession s)
    {
        if(inputEpoch!=s.Epoch) {inputEpoch=s.Epoch;combatAt=Time.realtimeSinceStartup;}
        var elapsed=Time.realtimeSinceStartup-combatAt;
        return new GameInput {MouseAim=true,MouseWorld=s.World.BossPosition,Shoot=1,Sprint=elapsed>=1 && elapsed<1.08f?1:0};
    }
    private static readonly Dictionary<uint,int> loadingFrames=new Dictionary<uint,int>();
    private static readonly HashSet<uint> loadingPictures=new HashSet<uint>();
    internal static void InspectLoading()
    {
        if(!Enabled || !CoopSession.Active || !CoopSession.Starting || NetworkSession.Instance?.InBattle==true || LoadingPanel.Instance==null || !LoadingPanel.Instance.gameObject.activeInHierarchy) return;
        var epoch=NetworkSession.Instance?.Epoch??3;
        var old=UnityEngine.Object.FindObjectsByType<RectTransform>(FindObjectsInactive.Exclude,FindObjectsSortMode.None).Where(t=>t.name=="THOIFNet-Win" || t.name=="THOIFNet-Defeat" || t.name=="THOIFNet-Intro" || t.name=="CoopEquipmentHelp").ToArray();
        if(old.Length!=0) throw new InvalidOperationException("Loading page contains cooperative overlay: "+old[0].name);
        loadingFrames.TryGetValue(epoch,out var count);loadingFrames[epoch]=++count;
        if(count==5 && loadingPictures.Add(epoch)) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"loading-r"+epoch+".png"));
    }
    internal static IEnumerator Run(NetworkSession s)
    {
        Plugin.Instance.TestRunning=true;Step(s.Host,0);Screen.SetResolution(1920,1080,FullScreenMode.Windowed);
        if(s.Host) Plugin.Log.LogWarning("PASSTHRU early actors="+ActorContexts.Actors.Count);
        while(!s.Connected || !s.Lobby.ConfigurationReceived) yield return null;
        yield return Selection(s);Check(EquipmentUI.Instance==null,"connected peers open Boss selection only");
        Check(CoopSession.CampOverlay,"Boss selection opens over the first camp");
        var firstBossEpoch=s.FirstTestBossEpoch;
        yield return Devices(EncounterUI.Instance!.gameObject,"boss");
        Step(s.Host,1);while(Other(s.Host)<1) yield return null;
        if(s.Host)
        {
            Depart();yield return Book(s);EquipmentUI.Instance!.Hover(EquipmentUI.Instance.GetComponentsInChildren<EquipmentCard>(true).First(c=>c.Id==103));
            yield return Devices(EquipmentUI.Instance.gameObject,"equipment");
            ClickFocus(0);Check(!EquipmentUI.Instance.GetComponentsInChildren<Transform>(true).Any(t=>t.name=="CoopReturnToBoss" || t.name=="CoopButtonKey"),"no visible return widget or added footer key tips");
            EquipmentUI.Instance.OpenHelp();yield return new WaitForSecondsRealtime(1);yield return Capture("equipment-help");
            var readyBefore=s.Lobby.Ready[s.Lobby.Local];EquipmentUI.Instance.Put(EquipmentCatalog.Weapons.Last().id,10,-1);InputMgr.StartD?.Invoke(1);yield return null;
            Check(!EquipmentUI.Instance.HelpOpen && !s.Lobby.Selecting && s.Lobby.Ready[s.Lobby.Local]==readyBefore,"Escape closes only help without confirming or returning");
            Step(true,2);while(Other(true)<2) yield return null;
            yield return Selection(s);Check(!s.Lobby.Ready.Any(v=>v),"guest return cancels both confirmations");
            Depart();yield return Book(s);Confirm();Check(s.Lobby.Ready[0],"host confirm");
            Confirm();Check(!s.Lobby.Ready[0],"host cancel confirmation");InputMgr.StartD?.Invoke(1);yield return Selection(s);
            Step(true,3);while(Other(true)<3) yield return null;
            var old=s.Lobby.Revision;var stale=new NetDataWriter();stale.Put(0u);stale.Put(old-1);stale.Put(true);stale.Put(old-1);s.Lobby.ReadReady(new NetDataReader(stale.CopyData()));
            Check(!s.Lobby.Ready.Any(v=>v),"old confirmation cannot restore readiness");
            s.Lobby.SelectEncounter(new EncounterSelection(9));
            var over=new LoadoutSelection(new[]{103,-1,-1,-1,EquipmentCatalog.Items[0].id},new[]{-1,-1,-1,-1});s.Lobby.SetLocal(over);Depart();yield return Book(s);
            Check(EquipmentCatalog.Validate(over).Length==0,"carry-over loadout is legal in final Boss template");
            Back();yield return Selection(s);s.Lobby.SelectEncounter(new EncounterSelection(1));yield return null;Depart();yield return Book(s);
            Confirm();Check(s.Lobby.Ready[0] && s.Lobby.Choices[0].Props[4]>=0,"fifth slot is legal for the first Boss too");
            yield return Capture("full-budget");
            Confirm();
            s.Lobby.SetLocal(new LoadoutSelection(103,-1,-1));
            Step(true,4);while(!s.Lobby.Ready[1]) yield return null;Confirm();Back();
            yield return Selection(s);yield return new WaitForSecondsRealtime(1);Check(!s.InBattle && !s.Lobby.Ready.Any(v=>v),"return during preload cancels automatic battle");
            Step(true,5);while(Other(true)<5) yield return null;
            Depart();yield return Book(s);Step(true,6);while(!s.Lobby.Ready[1]) yield return null;Confirm();Confirm();
            // The second click cancels before submission; one final confirmation submits once.
            Check(!s.Lobby.Ready[0],"repeated confirm clicks toggle before submission");Confirm();
            while(!s.InBattle || RoundPresentation.Phase!=RoundDisplay.Intro) yield return null;
            yield return Capture("battle-start-r1");while(RoundPresentation.Phase!=RoundDisplay.Combat) yield return null;
            Check(s.Epoch==firstBossEpoch && RoundPresentation.Intros==1,"first battle automatically starts once after original intro");
            var until=Time.realtimeSinceStartup+4;while(Time.realtimeSinceStartup<until) {foreach(var a in ActorContexts.Actors) using(a.Enter()) a.Player.InvincibleTime=99999;yield return null;}
            Check(ActionDiagnostics.Shots[1]>0,"guest attacks through normal input and UDP");
            Check(s.AcceptedSprints+s.AcceptedFlights==1,"guest sprint input resumes once after intro");
            Plugin.Instance.OpenPause();yield return new WaitForSecondsRealtime(.3f);Check(Time.timeScale==0,"host pause still freezes combat");Plugin.Instance.Paused=false;Time.timeScale=1;BattleMusic.SetPaused(false);s.SendPause(false);yield return new WaitForSecondsRealtime(.4f);
            yield return Capture("combat-r1");Diagnostics.Capture("frontend-combat.json");
            // Dash pass-through runs here: the host owns both native Players during live combat.
            yield return CoopSession.PassThroughTest(ActorContexts.Actors[0],ActorContexts.Actors[1]);
            // The sprint state clears on a later frame, so wait for it before asserting restore.
            var restoreDeadline=Time.realtimeSinceStartup+2;
            while(PlayerCollision.PassingThrough && Time.realtimeSinceStartup<restoreDeadline) yield return null;
            Check(!PlayerCollision.PassingThrough,"dash pass-through restores collision after sprint");
            CoopSession.Complete(true);
            yield return Capture("victory-r1");yield return Selection(s);Check(!s.Lobby.Ready.Any(v=>v),"win automatically returns to Boss selection unconfirmed");
            Step(true,7);while(Other(true)<7) yield return null;
            Depart();yield return Book(s);Confirm();Step(true,8);
            while(!s.InBattle || RoundPresentation.Phase!=RoundDisplay.Intro) yield return null;
            yield return Capture("battle-start-r2");while(RoundPresentation.Phase!=RoundDisplay.Combat) yield return null;
            Check(s.Epoch==firstBossEpoch+2 && RoundPresentation.Intros==2,"second confirmation order starts once");
            foreach(var actor in ActorContexts.Actors.ToArray()) using(actor.Enter()) CoopSession.Die(actor.Player);
            yield return new WaitForSecondsRealtime(.7f);yield return Capture("defeat-r2");
            var retry=DynamicPanel.Instance;
            yield return HeroCampTest.Wait("Boss retry decision",()=>retry.Comfirm.activeInHierarchy && retry.BtnClickCD<99999f);
            retry.ComfirmNoBtn.onClick.Invoke();
            yield return Selection(s);Check(!s.Lobby.Ready.Any(v=>v),"declining the retry returns to Boss selection unconfirmed");
            Step(true,9);while(Other(true)<9) yield return null;
            Depart();yield return Book(s);Confirm();Step(true,10);
            while(s.Epoch<firstBossEpoch+4 || RoundPresentation.Phase!=RoundDisplay.Combat) yield return null;
            // REVIVE-001: a lone death must not end the round, and must restore the actor beside its
            // teammate after the full delay. Assert the real timer rather than a shortened stand-in.
            var dying=ActorContexts.Actors[1];var survivor=ActorContexts.Actors[0];
            // REVIVE-004: die the way a boss kills a player - knock-back first, then death. The
            // knock-back drag is what left the revived body heavy and unresponsive, so a bare
            // Die() call never reproduced the reported symptom.
            var normalDamping=0f;
            using(dying.Enter()) {normalDamping=Player.Rigidbody2D.linearDamping;dying.Player.踢飞(18f,new Vector2(6f,4f));}
            using(dying.Enter()) CoopSession.Die(dying.Player);
            Check(dying.Dead && !CoopSession.Finished,"a lone death keeps the round running");
            var reviveDeadline=Time.realtimeSinceStartup+17;
            while(dying.Dead && Time.realtimeSinceStartup<reviveDeadline) yield return null;
            Check(!dying.Dead && !CoopSession.Finished,"dead actor revives without ending the round");
            using(dying.Enter()) Check(!dying.Player.Die && !dying.Player.IsDie && dying.Player.CurHP>0,"revived actor is alive again with health");
            // REVIVE-002: the revived actor used to stand still with a stray sprite, because the death
            // teardown left 禁止移动 set and the revive re-enabled every renderer instead of the live set.
            using(dying.Enter()) Check(!dying.Player.禁止移动 && Player.PlayerCantOprate<=0f && dying.Player.Dizzy<=0f && Player.CurrentState.State==State.Normal,"revived actor has every movement gate cleared");
            using(dying.Enter()) Check(!dying.Player.KeyboardDizzy.activeSelf && !dying.Player.GamepadDizzy.activeSelf,"revived actor carries no dizzy marker");
            using(dying.Enter()) Check(Mathf.Abs(Player.Rigidbody2D.linearDamping-normalDamping)<0.01f,"revived actor keeps the drag it had before the knock-back");
            // REVIVE-005: the native revive zeroes gravityScale while inert and restores it at the end,
            // and sets 复活中 so PlayerStatic.OnEnter does not force it back to 1. Both were missing.
            using(dying.Enter()) Check(!dying.Player.复活中,"revived actor clears the reviving flag");
            using(dying.Enter()) Check(Player.Rigidbody2D.gravityScale>0f,"revived actor keeps a usable gravity scale");
            // REVIVE-003: gates being clear is not the same as moving. Hold right and require real
            // displacement, so a drag-heavy or still-gated body fails here instead of in a playtest.
            // Input is re-read every frame, so the direction has to be held the same way the game
            // holds it: applied per frame inside the actor scope, not set once.
            var moveFrom=dying.Player.transform.position.x;
            var moveDeadline=Time.realtimeSinceStartup+1.5f;
            while(Time.realtimeSinceStartup<moveDeadline)
            {
                using(dying.Enter()) GameInput.Apply(new GameInput {Right=1});
                yield return null;
            }
            using(dying.Enter()) GameInput.Apply(default);
            var moved=Mathf.Abs(dying.Player.transform.position.x-moveFrom);
            Plugin.Log.LogInfo("REVIVEMOVE moved="+moved.ToString("F3")+" damping="+Player.Rigidbody2D.linearDamping+" history="+dying.Player.历史阻力);
            Check(moved>0.3f,"revived actor actually moves when the player holds a direction");
            var gap=Vector3.Distance(dying.Player.transform.position,survivor.Player.transform.position);
            Check(gap<3f,"revived actor reappears beside its teammate");
            Plugin.Instance.LeaveRoom();while(CoopSession.Active || Plugin.Instance.LeavingRoom) yield return null;Step(true,11);while(Other(true)<11) yield return null;
        }
        else
        {
            while(Other(false)<2) yield return null;yield return Book(s);EquipmentUI.Instance!.Hover(EquipmentUI.Instance.GetComponentsInChildren<EquipmentCard>(true).First(c=>c.Id==103));
            yield return Devices(EquipmentUI.Instance.gameObject,"equipment");
            ClickFocus(0);Check(!EquipmentUI.Instance.GetComponentsInChildren<Transform>(true).Any(t=>t.name=="CoopReturnToBoss" || t.name=="CoopButtonKey"),"no visible return widget or added footer key tips");
            EquipmentUI.Instance.OpenHelp();yield return new WaitForSecondsRealtime(1);yield return Capture("equipment-help");
            var readyBefore=s.Lobby.Ready[s.Lobby.Local];EquipmentUI.Instance.Put(EquipmentCatalog.Weapons.Last().id,10,-1);InputMgr.StartD?.Invoke(1);yield return null;
            Check(!EquipmentUI.Instance.HelpOpen && !s.Lobby.Selecting && s.Lobby.Ready[s.Lobby.Local]==readyBefore,"Escape closes only help without confirming or returning");
            Confirm();yield return Capture("equipment-confirmed");Check(s.Lobby.Ready[1],"guest confirm enters read-only waiting");var old=s.Lobby.Choices[1];EquipmentUI.Instance!.Put(EquipmentCatalog.Weapons.Last().id,10,-1);Check(s.Lobby.Choices[1].Props.SequenceEqual(old.Props),"confirmed loadout ignores edits");
            InputMgr.EastD?.Invoke(1);yield return Selection(s);Step(false,2);while(Other(false)<3) yield return null;yield return Selection(s);Check(!s.Lobby.Ready.Any(v=>v),"host return moves guest to Boss page");Step(false,3);
            while(Other(false)<4) yield return null;yield return Book(s);s.Lobby.SetLocal(new LoadoutSelection(103,-1,-1));yield return null;Confirm();
            yield return Selection(s);Step(false,5);while(Other(false)<6) yield return null;yield return Book(s);Confirm();
            while(!s.InBattle || RoundPresentation.Phase!=RoundDisplay.Intro) yield return null;yield return Capture("battle-start-r1");while(RoundPresentation.Phase!=RoundDisplay.Combat) yield return null;
            yield return new WaitForSecondsRealtime(2);yield return Capture("combat-r1");Diagnostics.Capture("frontend-combat.json");
            // PAUSE-002: drive the handler the player actually uses, so the assertion covers the real
            // chain: CoopGuestPause -> PausePanel.Show -> OpenPause (host clock) -> DelayShow, then
            // Hide -> DelayHide -> resume. Calling Show() directly skipped the entry that decides
            // whether the menu may open at all.
            var guestPause=AccessTools.Method(typeof(CoopGuestPause),"Postfix");
            InputMgr.Startt=1f;
            guestPause.Invoke(null,null);
            var pauseOpen=Time.realtimeSinceStartup+3;
            InputMgr.Startt=0f;
            guestPause.Invoke(null,null);
            while((!PausePanel.Instance.gameObject.activeInHierarchy || !Plugin.Instance.Paused) &&
                Time.realtimeSinceStartup<pauseOpen) yield return null;
            Check(PausePanel.Instance.gameObject.activeInHierarchy && Time.timeScale==0f,"guest pause opens the native menu");
            // PAUSE-007: the menu must be the battle menu. A leftover practice-page state showed the
            // give-up ribbon co-op never uses and the wrong exit label; the restart button stayed grey
            // because the guest disables the Boss script its native gate reads.
            Check(!PausePanel.Instance.结束按钮.activeSelf,"guest pause menu shows no give-up button");
            Check(PausePanel.Instance.Page1Btns.Count==4,"guest pause uses the native button list");
            Check(!PausePanel.Instance.Depart.raycastTarget,"guest pause menu keeps the depart ribbon disabled");
            Check(PausePanel.Instance.ReStartBtn.raycastTarget,"guest can restart the battle from the pause menu");
            // PAUSE-011: the health row must stay on screen; it only has to sort BELOW the native UI.
            // Hiding it was the previous wrong fix, and sorting it at 100 was the original bug.
            yield return null;
            var healthCanvas=CoopHud.HealthRoot?.root.gameObject;
            Check(healthCanvas!=null && healthCanvas.activeInHierarchy,"teammate health overlay stays active while paused");
            var healthSort=healthCanvas!.GetComponentInParent<Canvas>();
            Check(healthSort!=null && healthSort.sortingOrder<0,"teammate health overlay sorts below the native UI");
            var pauseClose=Time.realtimeSinceStartup+5;
            // The native page arms its continue button after the opening animation.
            while(DynamicPanel.Instance.EnterCD>0f && Time.realtimeSinceStartup<pauseClose) yield return null;
            yield return new WaitForSecondsRealtime(.4f);
            PausePanel.Instance.Page1Btns[0].OnClick();
            while((PausePanel.Instance.gameObject.activeInHierarchy || Time.timeScale==0f) && Time.realtimeSinceStartup<pauseClose) yield return null;
            InputMgr.Startt=0f;
            Check(!PausePanel.Instance.gameObject.activeInHierarchy && Time.timeScale==1f,"guest pause closes the menu and restores its clock");
            while(RoundPresentation.Phase!=RoundDisplay.Win) yield return null;
            yield return Capture("victory-r1");yield return Selection(s);Step(false,7);yield return Book(s);
            while(Other(false)<8) yield return null;Confirm();
            while(!s.InBattle || RoundPresentation.Phase!=RoundDisplay.Intro) yield return null;
            yield return Capture("battle-start-r2");while(RoundPresentation.Phase!=RoundDisplay.Defeat) yield return null;
            yield return new WaitForSecondsRealtime(.7f);yield return Capture("defeat-r2");yield return Selection(s);
            Check(!s.Lobby.Ready.Any(v=>v),"guest sees cleared confirmation after defeat");Step(false,9);
            yield return Book(s);while(Other(false)<10) yield return null;Confirm();
            while(s.Epoch<firstBossEpoch+4 || NetworkSession.Instance==s) yield return null;
            while(CoopSession.Active || Plugin.Instance.LeavingRoom) yield return null;
            Step(false,11);while(Other(false)<11) yield return null;
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"frontend-result.json"),JsonConvert.SerializeObject(new{Version=Plugin.Version,Protocol=Protocol.Version,ModSha256=NetworkSession.ModHash,Role=s.Host?"host":"client",Checks=checks,Presentation=RoundPresentation.Report,LoadingFrames=loadingFrames,LoadingPictures=loadingPictures,Epoch=s.Epoch},Formatting.Indented));
        Check(loadingPictures.Contains(firstBossEpoch+1) && loadingPictures.Contains(firstBossEpoch+3),"win and defeat loading frames contain no presentation overlay");
        Check(RoundPresentation.Intros==3 && RoundPresentation.Wins==1 && RoundPresentation.Defeats==1,"original presentation counts");
        Plugin.Log.LogInfo("FRONTENDTEST PASS "+(s.Host?"host":"client"));Plugin.Instance.TestRunning=false;
        Plugin.Instance.LeaveRoom();while(Plugin.Instance.LeavingRoom) yield return null;yield return new WaitForSecondsRealtime(1);
        Check(EquipmentUI.Instance==null && EncounterUI.Instance==null && EquipmentVisuals.HeldResources==0 && MainMenuPanel.Instance.gameObject.activeInHierarchy,"leave clears pages/resources and restores main menu");
        // LEAVE-002: SetActive alone skipped DelayShow -> Step0, leaving the previous step's button list
        // live under a black SceneMask, so a stray Enter pressed "continue game". Wait for the native
        // Show() chain and assert the step machine actually reset.
        var stepField=AccessTools.FieldRefAccess<MainMenuPanel,int>("m_Step");
        var listField=AccessTools.FieldRefAccess<MainMenuPanel,System.Collections.Generic.List<SoraButton>>("m_CurBtnListY");
        var deadline=Time.realtimeSinceStartup+5;
        while(stepField(MainMenuPanel.Instance)!=0 && Time.realtimeSinceStartup<deadline) yield return null;
        Check(stepField(MainMenuPanel.Instance)==0,"leave resets main menu step machine to Step0");
        Check(listField(MainMenuPanel.Instance)==null,"leave clears the selectable button list");
        Check(!UIMgr.Instance.SceneMask.gameObject.activeInHierarchy,"leave removes the scene mask instead of leaving a black screen");
        if(Stability) yield return StabilityCase(s.Host);
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"frontend-cleanup.json"),JsonConvert.SerializeObject(new {ModSha256=NetworkSession.ModHash,Checks=checks},Formatting.Indented));Plugin.Log.LogInfo("FRONTENDTEST EXIT READY");
        Application.Quit();
    }
}
#endif
