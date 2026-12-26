using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

namespace THOIFNet;

internal static class CoopLobbyTest
{
    private static readonly string? run=Environment.GetEnvironmentVariable("THOIFNET_LOBBY_TEST");
    internal static bool Enabled=>run!=null && Environment.GetCommandLineArgs().Contains("--thoifnet-lobby-test");
    private static bool oldVersion;

    [HarmonyPatch(typeof(NetworkSession),"get_Key")]
    private static class VersionFixture
    {
        private static bool Prepare()=>Enabled;
        private static void Postfix(ref string __result)
        {
            if(oldVersion) __result=Protocol.Key(28,"game","mod");
        }
    }

    private static void Check(bool condition,string step)
    {
        if(!condition) throw new InvalidOperationException("Lobby: "+step);
        Plugin.Log.LogInfo("LOBBY PASS "+step);
    }

    private static void Mark(string step)=>File.WriteAllText(Path.Combine(run!,step),"");
    private static bool Seen(string step)=>File.Exists(Path.Combine(run!,step));

    private static IEnumerator Wait(string step,Func<bool> done)
    {
        var limit=Time.realtimeSinceStartupAsDouble+40;
        while(!done())
        {
            if(Time.realtimeSinceStartupAsDouble>=limit) throw new TimeoutException("Lobby: "+step);
            yield return null;
        }
    }

    private static void Click(string name)
    {
        var button=CoopLobbyPage.Instance!.GetComponentsInChildren<NativeLobbyClick>().Single(b=>b.name==name);
        var pointer=new PointerEventData(EventSystem.current) {button=PointerEventData.InputButton.Left};
        ExecuteEvents.Execute(button.gameObject,pointer,ExecuteEvents.pointerClickHandler);
    }

    internal static void ClickPauseRow(Transform row)
    {
        var rect=(RectTransform)row;
        var canvas=row.GetComponentInParent<Canvas>().rootCanvas;
        var pointer=new PointerEventData(EventSystem.current) {
            button=PointerEventData.InputButton.Left,
            position=RectTransformUtility.WorldToScreenPoint(canvas.worldCamera,rect.TransformPoint(rect.rect.center))
        };
        var hits=new System.Collections.Generic.List<RaycastResult>();
        EventSystem.current.RaycastAll(pointer,hits);
        var button=ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits.First().gameObject);
        Check(button==row.gameObject,"mouse ray reaches "+row.name+" on the native settings sheet ("+
            string.Join(", ",hits.Take(3).Select(hit=>hit.gameObject.name))+")");
        ExecuteEvents.Execute(button,pointer,ExecuteEvents.pointerClickHandler);
    }

    private static bool HostBadge(bool ready) =>
        CoopLobbyPage.Instance!.transform.Find("Room/P1/ReadyBadge").GetComponentInChildren<Text>().text==
            CoopText.Get(ready?"lobby.readyState":"lobby.unreadyState");

    private static void Ready()
    {
        var button=CoopLobbyPage.Instance!.GetComponentsInChildren<NativeLobbyClick>()
            .Single(b=>b.GetComponentInChildren<Text>()?.text is "准备" or "取消准备");
        button.Activate();
    }

    private static IEnumerator Popup(string key)
    {
        var modal=DynamicPanel.Instance;
        yield return Wait(key,()=>modal.ExistFrame && modal.TipFrameGo.activeInHierarchy &&
            modal.TipFrameText.text==CoopText.Get(key));
        Check(true,key+" shown by DynamicPanel");
        yield return Wait(key+" visible",()=>modal.TipFrameGo.transform.localScale.x>=.95f);
        ScreenCapture.CaptureScreenshot(Path.Combine(run!,key+".png"));
        yield return Wait(key+" dismissed",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
    }

    private static IEnumerator EnterReady(bool cancelFirst=false)
    {
        var modal=DynamicPanel.Instance;
        yield return Wait("ready available",()=>Plugin.Instance.Room?.CanToggleLobbyReady==true && !CoopLobbyPage.NativeModalOpen && modal.BtnClickCD<=0);
        var session=Plugin.Instance.Room!;
        Ready();
        if(!modal.ExistFrame) yield break;
        Check(modal.ComfirmTip.transId==100039 && File.Exists(session.Pair!.EntryTip),"first Ready shows the native story prompt");
        if(cancelFirst)
        {
            modal.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("prompt closed",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
            Check(!(session.Host?session.P1Ready:session.P2Ready),"cancelling the warning leaves player unready");
            Ready();
            Check(!modal.ExistFrame,"the first warning is consumed on cancel");
        }
        else
        {
            modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("prompt closed",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
        }
    }

    // The pointer delay uses real time. BindMainButton also checks the menu's scaled clock.
    internal static bool HeroButtonReady(MainMenuPanel menu)=>
        menu.m_Step is 1 or 4 or 6 && menu.MainBtnList2[2].isActiveAndEnabled &&
        DynamicPanel.Instance.EnterCD<=0 && NativeLobbyPage.Field<float>(menu,"m_ChangeCD")<=0 &&
        !CoopLobbyPage.NativeModalOpen && !UIMgr.NeedReturn(menu.gameObject) &&
        !(bool)AccessTools.Property(typeof(MainMenuPanel),"MenuBlocked").GetValue(menu);

    internal static IEnumerator Open(MainMenuPanel menu)
    {
        yield return Wait("native menu ready",()=>menu.m_Step>=0 && NativeLobbyPage.Field<float>(menu,"m_ChangeCD")<=0 && !CoopLobbyPage.NativeModalOpen);
        InputMgr.IdleTime=0;
        if(menu.m_Step is 0 or 2) menu.Step0_1();
        yield return Wait("native Hero button",()=>HeroButtonReady(menu));
        var timer=System.Diagnostics.Stopwatch.StartNew();
        menu.MainBtnList2[2].Click();
        yield return Wait("native scrapbook prefab",()=>CoopLobbyPage.Instance?.Built==true);
        yield return new WaitForEndOfFrame();
        Plugin.Log.LogInfo($"LOBBY click-to-render={timer.Elapsed.TotalMilliseconds:F2} ms");
        Check(!menu.gameObject.activeInHierarchy,"native menu hidden by room page");
        yield return null;
        if(Plugin.Instance.Room==null)
        {
            var page=CoopLobbyPage.Instance!;
            var refresh=page.RefreshCount;
            for(int i=0;i<16;i++) yield return null;
            Check(page.RefreshCount==refresh,"idle lobby does not refresh for 16 unchanged frames");
        }
    }

    internal static IEnumerator OpenPauseSettings(PausePanel pause)
    {
        pause.Page1Btns[2].OnClick();
        yield return Wait("native settings page",()=>pause.m_PageIndex==2 &&
            pause.Page2Btns.Any(b=>b.name=="pause.coop" && b.gameObject.activeInHierarchy));
        yield return new WaitForSecondsRealtime(.45f);
        ClickPauseRow(pause.Page2Btns.Single(b=>b.name=="pause.coop").transform);
        yield return Wait("co-op settings sheet",()=>PauseSettings(pause).gameObject.activeInHierarchy);
        yield return new WaitForEndOfFrame();
        Check(PauseSettings(pause).Find("visual.tint").GetComponentInChildren<TransText>()
            .cachedTextGenerator.vertexCount>0,"native TransText renders the co-op labels");
    }

    internal static Transform PauseSettings(PausePanel pause)=>
        pause.Page2Btns[3].transform.parent.Find("CoopPauseSettings");

    private static void Join(string port)
    {
        if(!CoopLobbyPage.Instance!.transform.Find("Join").gameObject.activeSelf) Click("Tab1");
        var inputs=CoopLobbyPage.Instance!.GetComponentsInChildren<InputField>(true).ToDictionary(field=>field.name);
        inputs["Address"].text="localhost";
        inputs["GuestPort"].text=port;
        Click("lobby.join");
    }

    private static IEnumerator Capture(string name)
    {
        yield return new WaitForEndOfFrame();
        var corners=new Vector3[4];
        var page=CoopLobbyPage.Instance!;
        if(name.EndsWith("-coop-settings"))
        {
            var settings=page.transform.Find("CoopSettings");
            foreach(var button in new[]{"Challenge","DLC"})
                Check(settings.Find(button).GetComponentInChildren<Text>().text==CoopText.Get("visual.on"),name+" displays "+button+" enabled");
        }
        foreach(var label in page.GetComponentsInChildren<Text>())
        {
            if(label.text.Length==0) continue;
            label.rectTransform.GetWorldCorners(corners);
            if(corners.Any(c=>c.x<0 || c.x>Screen.width || c.y<0 || c.y>Screen.height))
                throw new InvalidOperationException("Lobby: label outside the screen in "+name+" "+label.text);
        }
        Check(true,$"{name} text stays within {Screen.width}x{Screen.height}");
        ScreenCapture.CaptureScreenshot(Path.Combine(run!,name+".png"));
        yield return null;
    }

    private static void CheckBook(string step)
    {
        var book=CoopLobbyPage.Instance!.transform.Find("Book");
        foreach(var layer in new[]{"暗底","照片一角","棕底","黄底"})
        {
            var image=book.Find(layer).GetComponent<Image>();
            var sprite=image.sprite;
            var texture=sprite!=null?sprite.texture:null;
            Check(image.isActiveAndEnabled && texture!=null && texture.width>1 && texture.height>1 &&
                image.mainTexture==texture,$"scrapbook {layer} has a valid sprite and texture {step}");
        }
    }

    internal static IEnumerator Run(string role)
    {
        var plugin=Plugin.Instance;
        var modal=DynamicPanel.Instance;
        plugin.TestRunning=true;
        var menu=MainMenuPanel.Instance;
        yield return Wait("main menu ready",()=>plugin.LobbyAvailable && menu.m_Step==0 &&
            NativeLobbyPage.Field<float>(menu,"m_ChangeCD")<=0);
        InputMgr.IdleTime=0;
        menu.Step0_1();
        yield return Wait("main menu options",()=>menu.m_CurBtnListY?.Contains(menu.MainBtnList2[2])==true &&
            menu.MainBtnList2[2].gameObject.activeInHierarchy && modal.EnterCD<=0);
        Check(!DataMgr.UnlockHeroMode(),"locked local profile sees Hero button");
        int width=role=="host"?1920:role=="guest"?1280:2560;
        Screen.SetResolution(width,width*9/16,FullScreenMode.Windowed);
        yield return Wait("screen resolution",()=>Screen.width==width && Screen.height==width*9/16);
        var heroIndex=menu.m_CurBtnListY.IndexOf(menu.MainBtnList2[2]);
        menu.m_CurIndex_Y=heroIndex;
        yield return Open(menu);
        InputMgr.StartD?.Invoke(1);
        yield return Wait("menu restored",()=>!CoopLobbyPage.IsOpen && menu.gameObject.activeInHierarchy);
        Check(menu.m_CurIndex_Y==heroIndex,"back restores original menu focus");
        yield return Open(menu);

        var page=CoopLobbyPage.Instance!;
        Check(page.transform.Find("Book/Back")==null,"no standalone room Back button");
        Check(!PlayerMarkers.Tint && PlayerMarkers.Arrows && !PlayerMarkers.OutlineEnabled,
            "fresh configuration shows arrows with P2 recolor off");
        var hostPort=page.GetComponentsInChildren<InputField>().Single(field=>field.name=="HostPort");
        Check(hostPort.text=="7777" && hostPort.onValidateInput("",0,'x')=='\0' &&
            hostPort.onValidateInput("",0,'7')=='7',"default port and digit-only input");
        var address=page.GetComponentsInChildren<InputField>(true).Single(field=>field.name=="Address");
        Check(address.onValidateInput("",0,'冰')=='\0' && address.onValidateInput("",0,'.')=='.',"ASCII address input");
        Check(page.transform.Find("Create").gameObject.activeSelf &&
            page.transform.Find("Book/Tab3").gameObject.activeSelf, "entry opens with four scrapbook tabs");
        Click("Tab3");
        Check(page.transform.Find("Solo").gameObject.activeSelf && !DataMgr.UnlockHeroMode(),"locked solo entry");
        Click("Tab0");
        yield return Capture(role=="host"?"01-viewA-create":role+"-entry");
        Click("Tab2");
        var preview=page.transform.Find("Preview");
        var palette=PlayerMarkers.ColorIndex;
        var tintBefore=PlayerMarkers.Tint;
        var arrowsBefore=PlayerMarkers.Arrows;
        var outlineBefore=PlayerMarkers.OutlineEnabled;
        var p2=preview.Find("P2").GetComponent<Image>();
        var originalSprite=p2.sprite;
        PlayerMarkers.Tint=true;
        PlayerMarkers.Arrows=true;
        PlayerMarkers.OutlineEnabled=true;
        yield return Wait("initial tinted portrait",()=>p2.sprite!=originalSprite);
        var previousSprite=p2.sprite;
        Click("PalettePrevious");
        yield return new WaitForEndOfFrame();
        bool noUntintedFrame=p2.sprite!=originalSprite;
        yield return Wait("new tinted portrait",()=>{
            noUntintedFrame&=p2.sprite!=originalSprite;
            return p2.sprite!=originalSprite && p2.sprite!=previousSprite;
        });
        Check(noUntintedFrame,"uncached palette change does not flash the original portrait");
        Check(preview.Find("P1Arrow").GetComponent<Image>().enabled &&
            preview.Find("P2Outline").GetComponent<Image>().enabled,"palette, arrows and outline update the portraits");
        Click("PaletteNext");
        Check(PlayerMarkers.ColorIndex==palette,"both palette directions wrap through the same presets");
        yield return Wait("cached tinted portrait",()=>p2.sprite==previousSprite);
        if(role=="host") yield return Capture("03-viewA-settings");
        else yield return Capture(role+"-settings");
        PlayerMarkers.Tint=tintBefore;
        PlayerMarkers.Arrows=arrowsBefore;
        PlayerMarkers.OutlineEnabled=outlineBefore;
        InputMgr.LTD?.Invoke(1);
        Check(page.transform.Find("Join").gameObject.activeSelf,"Q / left trigger opens the previous tab");
        if(role!="guest") yield return Capture(role+"-join");
        InputMgr.RTD?.Invoke(1);
        Check(page.transform.Find("Settings").gameObject.activeSelf,"E / right trigger opens the next tab");
        Click("Tab0");
        var port=Environment.GetEnvironmentVariable("THOIFNET_LOBBY_PORT")!;
        if(role=="host")
        {
            InputMgr.RTD?.Invoke(1);
            InputMgr.SouthD?.Invoke(1);
            yield return Wait("pad focuses address",()=>address.isFocused && Input.imeCompositionMode==IMECompositionMode.Off);
            var clipboard=GUIUtility.systemCopyBuffer;
            try
            {
                GUIUtility.systemCopyBuffer="local冰host";
                address.ProcessEvent(Event.KeyboardEvent("^v"));
                Check(address.text=="localhost","paste keeps ASCII characters");
            }
            finally {GUIUtility.systemCopyBuffer=clipboard;}
            var keyboard=InputMgr.IsKeyboard;
            InputMgr.IsKeyboard=false;
            InputMgr.EastD?.Invoke(1);
            InputMgr.IsKeyboard=keyboard;
            Check(!address.isFocused && CoopLobbyPage.IsOpen,"gamepad navigation and Back leave the edited field first");
            yield return null;
            Click("Tab0");
            hostPort.text="65536";
            Click("lobby.create");
            yield return Popup("lobby.invalidPort");
            hostPort.text=port;
            Click("lobby.create");
            yield return Wait("listening",()=>plugin.Room is {Host:true});
            Check(plugin.Room!.LocalPort==int.Parse(port),"created UDP room");
            Mark("listening");
            yield return Wait("paired guest",()=>plugin.Room?.LobbyPairReady==true);
            Check(!plugin.Room!.CanToggleLobbyReady && page.GetComponentsInChildren<Text>()
                .Any(t=>t.text==CoopText.Get("lobby.unlocked")),"host unlock required");
            Mark("locked-host");
            Screen.SetResolution(2560,1440,FullScreenMode.Windowed);
            yield return Wait("1440p room screenshot",()=>Screen.width==2560 && Screen.height==1440);
            yield return Capture("host-room-1440");
            Screen.SetResolution(1920,1080,FullScreenMode.Windowed);
            yield return Wait("1080p restored",()=>Screen.width==1920 && Screen.height==1080);
            Check(page.transform.Find("Book/Tab2").gameObject.activeSelf && !page.transform.Find("Book/Tab3").gameObject.activeSelf,"room has exactly three tabs");
            var lockedRoom=plugin.Room;
            InputMgr.RTD?.Invoke(1);
            Check(page.transform.Find("Settings").gameObject.activeSelf && plugin.Room==lockedRoom,
                "room settings keep the active session");
            yield return null;
            yield return Capture("01-lobby-no-back");
            var visual=(PlayerMarkers.Tint,PlayerMarkers.Arrows,PlayerMarkers.OutlineEnabled,PlayerMarkers.ColorIndex);
            Click("visual.tint");
            Check(PlayerMarkers.Tint!=visual.Tint && PlayerMarkers.Arrows==visual.Arrows &&
                PlayerMarkers.OutlineEnabled==visual.OutlineEnabled && PlayerMarkers.ColorIndex==visual.ColorIndex,
                "room settings toggle P2 recolor independently");
            Click("visual.tint");
            Click("lobby.savePerformance");
            yield return Wait("lobby diagnostics written",()=>File.Exists(Path.Combine(Plugin.SaveDirectory,"performance.json")));
            Check(true,"performance report saved before battle");
            InputMgr.LTD?.Invoke(1);
            Check(page.transform.Find("Room").gameObject.activeSelf && plugin.Room==lockedRoom,
                "room tab restores both seats without leaving");
            yield return Wait("full checked",()=>Seen("full"));
            yield return null;
            Click("lobby.kick");
            Check(modal.Comfirm.activeInHierarchy && modal.ComfirmTip.text==CoopText.Get("lobby.kickConfirm"),"native kick confirmation");
            modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("host stays listening",()=>plugin.Room is {Host:true,Connected:false,Pair:null});
            Mark("kick-finished");
            yield return Wait("ban confirmed",()=>Seen("banned"));
            InputMgr.StartD?.Invoke(1);
            Check(modal.ComfirmTip.text==CoopText.Get("lobby.leaveConfirm"),"room uses the shared leave confirmation");
            modal.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("room leave cancelled",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
            Check(plugin.Room is {Host:true},"cancelling room leave keeps the room");
            Click("lobby.leave");
            modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("room closed",()=>plugin.Room==null && !plugin.LeavingRoom &&
                !CoopLobbyPage.IsOpen && menu.gameObject.activeInHierarchy);
            Check(true,"room leave returns to the main menu like pause leave");
            var settings=BaseSingleTon<SaveManager>.Instance.SettingData;
            settings.更新提示教学=true;
            settings.UnlockHeroMode=true;
            settings.HeroModeJuTouTip=false;
            yield return Open(menu);
            Click("Tab3");
            Click("lobby.solo");
            yield return Wait("native solo warning",()=>!CoopLobbyPage.IsOpen && modal.Comfirm.activeInHierarchy && modal.ComfirmTip.transId==100039);
            modal.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("solo cancelled",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
            Check(plugin.Room==null && !CoopSession.Active,"cancel solo leaves native bindings");
            yield return Open(menu);
            CoopLobbyPage.Instance!.GetComponentsInChildren<InputField>().Single(field=>field.name=="HostPort").text=port;
            Click("lobby.create");
            yield return Wait("new room listening",()=>plugin.Room is {Host:true});
            var session=plugin.Room!;
            Check(session.BossHp==10 && session.CanEditRoomSettings,"new room starts at 1.0x");
            session.ChangeBossHp(-9);
            session.ChangeBossHp(-1);
            Check(session.BossHp==1,"room HP minimum");
            session.ChangeBossHp(49);
            session.ChangeBossHp(1);
            Check(session.BossHp==50,"room HP maximum");
            session.ChangeBossHp(-40);
            yield return Wait("room tab ready",()=>page.transform.Find("Room").gameObject.activeSelf);
            Click("Tab2");
            yield return Wait("HP controls ready",()=>page.transform.Find("CoopSettings/lobby.more").gameObject.activeInHierarchy);
            Check(!page.transform.Find("Solo").gameObject.activeSelf,"room replaces solo with co-op settings");
            Check(session.Rules==HeroRules.None,"new room defaults to native difficulty and base stages");
            Click("Challenge");
            Check(session.Rules==HeroRules.Challenge,"challenge toggle is independent");
            Click("DLC");
            Click("Challenge");
            Check(session.Rules==HeroRules.Dlc,"DLC toggle is independent");
            Click("Challenge");
            Check(session.Rules==(HeroRules.Challenge|HeroRules.Dlc),"both room settings enabled");
            Click("lobby.more");
            Check(session.BossHp==11,"host edits room HP before guest arrives");
            yield return null; // Render the new values after the lobby's next refresh.
            yield return Capture("host-coop-settings");
            InputMgr.RTD?.Invoke(1);
            Check(page.transform.Find("Room").gameObject.activeSelf,"room tab cycles from co-op settings to seats");
            session.Epoch=3; // Exercise a new guest joining a room that has already advanced its epoch.
            Mark("new-room");

            yield return Wait("paired for room screenshot",()=>session.LobbyPairReady);
            yield return Capture("04-viewB-room");
            yield return EnterReady(cancelFirst:true);
            yield return Wait("p2 cancel",()=>Seen("p2-cancel") && !session.P2Ready && session.LobbySeconds==0);
            Check(CoopSession.Hero==null,"guest cancellation aborts countdown");
            Mark("p2-abort");
            yield return Wait("second countdown",()=>session.LobbySeconds>0);
            session.ChangeBossHp(1);
            session.ToggleRule(HeroRules.Dlc);
            Check(!session.CanEditRoomSettings && session.BossHp==11 && session.Rules==(HeroRules.Challenge|HeroRules.Dlc),
                "readiness locks HP and both route settings");
            Ready();
            yield return Wait("host cancellation",()=>session.LobbySeconds==0 && !session.P1Ready);
            Check(CoopSession.Hero==null,"host cancellation aborts countdown");
            Mark("p1-abort");
            yield return Wait("p1 now ready",()=>Seen("guest-saw-p1-abort"));
            Ready();
            yield return Wait("third countdown",()=>session.LobbySeconds>0);
            yield return Wait("guest disconnected",()=>!session.Connected && !session.P1Ready && !session.P2Ready && session.LobbySeconds==0);
            Check(CoopSession.Hero==null && plugin.Room==session,"disconnect aborts countdown and host stays listening");
            Check(session.CanEditRoomSettings && session.BossHp==11,"unready host keeps the room HP");
            Mark("disconnect-abort");
            yield return Wait("replacement guest ready first",()=>session.P2Ready);
            yield return EnterReady();
            yield return Wait("guest acknowledged both ready",()=>session.LobbySeconds==3 &&
                NativeLobbyPage.Field<double>(session,"startAt")>0);
            var start=NativeLobbyPage.Field<double>(session,"startAt")-3;
            ScreenCapture.CaptureScreenshot(Path.Combine(run!,role+"-room.png"));
            yield return Wait("automatic start",()=>CoopSession.Hero!=null);
            Check(session.LobbyEntryStarted-start>=3,"host runs the full three-second countdown");
        }
        else if(role=="guest")
        {
            yield return Wait("host listening",()=>Seen("listening"));
            Join((int.Parse(port)+1).ToString());
            yield return Wait("connecting",()=>plugin.Connecting);
            yield return null;
            Check(page.GetComponentsInChildren<Text>().Any(t=>t.text==CoopText.Get("lobby.cancel")),"join changes to cancel while connecting");
            Click("lobby.join");
            yield return Wait("connection cancelled",()=>!plugin.Connecting && plugin.Room==null);
            Check(plugin.Status==CoopText.Get("network.cancelled"),"cancel stops the pending connection");
            yield return null;
            oldVersion=true;
            Join(port);
            yield return Popup("network.version");
            oldVersion=false;
            Join(port);
            yield return Wait("paired",()=>plugin.Room?.LobbyPairReady==true);
            yield return Wait("host locked",()=>Seen("locked-host"));
            Check(!plugin.Room!.CanToggleLobbyReady,"guest sees the host unlock restriction");
            yield return Capture("guest-room");
            Mark("guest-connected");
            yield return Popup("network.kicked");
            yield return Wait("kicked guest is back on Join",()=>plugin.Room==null && page.transform.Find("Join").gameObject.activeInHierarchy);
            CheckBook("after kick");
            yield return Wait("host still listening",()=>Seen("kick-finished"));
            Join(port);
            yield return Popup("network.kicked");
            Check(plugin.Room==null,"kicked address cannot reconnect to the same room");
            Mark("banned");
            yield return Wait("new room available",()=>Seen("new-room"));
            Join(port);
            yield return Wait("guest settings available",()=>plugin.Room?.CanToggleLobbyReady==true);
            Click("Tab2");
            Click("Challenge");
            Click("DLC");
            yield return null;
            yield return Capture("guest-coop-settings");
            Click("Tab0");
            yield return EnterReady();
            plugin.Room!.ToggleRule(HeroRules.Challenge);
            Check(plugin.Room.BossHp==11 && !plugin.Room.CanEditRoomSettings && plugin.Room.Rules==(HeroRules.Challenge|HeroRules.Dlc),
                "guest receives read-only Boss HP and both rule switches");
            Check(plugin.Room!.Epoch==3,"new guest adopts the active lobby epoch");
            yield return Wait("first countdown and host badge",()=>plugin.Room!.LobbySeconds>0 && HostBadge(true));
            Ready();
            Mark("p2-cancel");
            yield return Wait("host sees cancellation",()=>Seen("p2-abort"));
            Ready();
            yield return Wait("host cancelled",()=>Seen("p1-abort") && plugin.Room!.LobbySeconds==0 && !plugin.Room.P1Ready && HostBadge(false));
            Mark("guest-saw-p1-abort");
            yield return Wait("countdown before disconnect",()=>plugin.Room!.LobbySeconds>0);
            NativeLobbyPage.Field<LiteNetLib.NetManager>(plugin.Room!,"manager").Stop(false);
            plugin.LeaveRoom(false);
            yield return Wait("host detects disconnect",()=>Seen("disconnect-abort") && plugin.Room==null && !plugin.LeavingRoom && !CoopLobbyPage.NativeModalOpen && modal.BtnClickCD<=0);
            yield return null;
            CheckBook("after disconnect");
            address.text="";
            var guestPort=page.GetComponentsInChildren<InputField>().Single(field=>field.name=="GuestPort");
            guestPort.text="";
            InputMgr.VAction?.Invoke(-1);
            InputMgr.VAction?.Invoke(-1);
            InputMgr.VAction?.Invoke(-1);
            InputMgr.SouthD?.Invoke(1);
            Check(address.text=="localhost" && guestPort.text==port && !plugin.Connecting &&
                plugin.RecentConnections.Length==1, "gamepad selects recent endpoint and only fills the fields");
            Check(page.transform.Find("Preview/P2Arrow").GetComponent<Image>().sprite!=null,
                "preview arrows survive room teardown");
            yield return Capture("guest-join");
            Screen.SetResolution(1920,1080,FullScreenMode.Windowed);
            yield return Wait("1080p join screenshot",()=>Screen.width==1920 && Screen.height==1080);
            yield return Capture("02-viewA-join");
            Screen.SetResolution(1280,720,FullScreenMode.Windowed);
            Click("lobby.join");
            yield return EnterReady();
            yield return Wait("guest sees ready host",()=>plugin.Room!.P1Ready && plugin.Room.LobbySeconds==3 && HostBadge(true));
            yield return Capture("guest-both-ready");
        }
        else
        {
            yield return Wait("first guest connected",()=>Seen("guest-connected"));
            Join(port);
            yield return Popup("network.full");
            Check(plugin.Room==null,"third connection rejected on a full room");
            Mark("full");
            Application.Quit();
            yield break;
        }

        yield return Wait("both entered the original Hero campaign",()=>CoopSession.Hero?.CampEntered==true &&
            !CoopSession.Starting && !LoadingPanel.Instance.gameObject.activeInHierarchy);
        if(Environment.GetEnvironmentVariable("THOIFNET_A08")!=null)
            Plugin.Log.LogInfo(FormattableString.Invariant($"A08 {role} entryMs={(Time.realtimeSinceStartupAsDouble-plugin.Room!.LobbyEntryStarted)*1000:F1}"));
        Check(!CoopLobbyPage.IsOpen && CoopSession.Hero!.Level==-1,"room page closes and native camp loads");
        Mark(role+"-entered");
        yield return Wait("both camps loaded",()=>Seen("host-entered") && Seen("guest-entered"));
        var pause=PausePanel.Instance;
        if(role=="host")
        {
            yield return Wait("native camp controls ready",()=>Player.CanOpenPause && modal.CantOpenOther<=0 &&
                !CoopLobbyPage.NativeModalOpen);
            pause.Show();
        }
        yield return Wait("native pause on both clients",()=>plugin.Paused && pause.gameObject.activeInHierarchy &&
            pause.m_PageIndex==1 && modal.BtnClickCD<=0);
        Check(pause.Page1Btns.Count==4 && pause.Page1Btns.All(b=>!b.name.StartsWith("pause.",StringComparison.Ordinal)),
            "pause uses only the four native rows");
        yield return new WaitForSecondsRealtime(.55f);
        ScreenCapture.CaptureScreenshot(Path.Combine(run!,role+"-pause.png"));
        yield return CoopLobbyTest.OpenPauseSettings(pause);
        var pauseSettings=PauseSettings(pause);
        Check(pauseSettings.gameObject.activeInHierarchy && Time.timeScale==0,"co-op settings open inside native pause");
        var tint=PlayerMarkers.Tint;
        var arrows=PlayerMarkers.Arrows;
        var outline=PlayerMarkers.OutlineEnabled;
        for(int i=0;i<3;i++) InputMgr.VAction?.Invoke(-1);
        InputMgr.SouthD?.Invoke(1);
        Check(PlayerMarkers.OutlineEnabled!=outline && PlayerMarkers.Arrows==arrows && PlayerMarkers.Tint==tint,
            "pause settings toggle outlines independently");
        ClickPauseRow(pauseSettings.Find("visual.tint"));
        Check(PlayerMarkers.Tint!=tint,"pause settings toggle P2 recolor");
        ClickPauseRow(pauseSettings.Find("visual.tint"));
        ClickPauseRow(pauseSettings.Find("visual.arrows"));
        Check(PlayerMarkers.Arrows!=arrows,"pause settings toggle player arrows");
        ClickPauseRow(pauseSettings.Find("visual.arrows"));
        int initialPalette=PlayerMarkers.ColorIndex;
        for(int i=1;i<=5;i++)
        {
            pauseSettings.Find("visual.palette").GetComponent<SoraButton>().Click();
            Check(PlayerMarkers.ColorIndex==(initialPalette+i)%5,"pause settings palette "+i);
        }
        var report=Path.Combine(Plugin.SaveDirectory,"performance.json");
        File.Delete(report);
        ClickPauseRow(pauseSettings.Find("lobby.savePerformance"));
        yield return Wait("pause diagnostics written",()=>File.Exists(report));
        ScreenCapture.CaptureScreenshot(Path.Combine(run!,role+"-pause-settings.png"));
        yield return new WaitForEndOfFrame();
        yield return null;
        InputMgr.EastD?.Invoke(1);
        Check(pause.m_PageIndex==2 && !pauseSettings.gameObject.activeInHierarchy,"B returns to the native settings");
        InputMgr.StartD?.Invoke(1);
        yield return Wait("back to native pause",()=>pause.m_PageIndex==1);
        Mark(role+"-pause-checked");
        yield return Wait("both pause pages checked",()=>Seen("host-pause-checked") && Seen("guest-pause-checked"));
        if(role=="guest")
        {
            yield return OpenPauseSettings(pause);
            ClickPauseRow(pauseSettings.Find("lobby.leave"));
            Check(modal.ComfirmTip.text==CoopText.Get("lobby.leaveConfirm"),"pause uses the shared leave confirmation");
            modal.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("pause leave cancelled",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
            Check(plugin.Room?.Connected==true && plugin.Paused && Time.timeScale==0,"cancelling pause leave keeps room and clock");
            ClickPauseRow(pauseSettings.Find("lobby.leave"));
            modal.ComfrimYesBtn.onClick.Invoke();
        }
        yield return Wait("returned safely before quitting",()=>!CoopSession.Active && plugin.Room==null &&
            !plugin.LeavingRoom && MainMenuPanel.Instance.gameObject.activeInHierarchy);
        Check(true,"both clients leave camp safely");
        Check(!pause || !pause.Page2Btns.Any(b=>b.name=="pause.coop"),"single-player pause list restored");
        menu=MainMenuPanel.Instance;
        yield return Wait("lobby entry available after camp",()=>plugin.LobbyAvailable && !CoopLobbyPage.NativeModalOpen);
        yield return Open(menu);
        CheckBook("after reopening from camp");
        if(role=="host")
        {
            CoopLobbyPage.Instance!.GetComponentsInChildren<InputField>().Single(field=>field.name=="HostPort").text=port;
            Click("lobby.create");
            yield return Wait("post-camp room listening",()=>plugin.Room is {Host:true});
            Mark("post-camp-room");
            yield return Popup("network.guestLeft");
            Check(!plugin.Room!.Connected,"host stays open after guest leaves voluntarily");
            CheckBook("after guest leaves voluntarily");
            Mark("post-camp-voluntary-leave");
            yield return Wait("post-camp guest paired",()=>Seen("post-camp-paired") && plugin.Room?.LobbyPairReady==true);
            yield return null;
            Click("lobby.kick");
            modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("post-camp guest captured",()=>Seen("post-camp-kick"));
            BaseSingleTon<SaveManager>.Instance.SettingData.HeroModeJuTouTip=false;
            Click("lobby.leave");
            modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("solo available again after leaving",()=>plugin.Room==null && !plugin.LeavingRoom &&
                !CoopLobbyPage.IsOpen && menu.gameObject.activeInHierarchy && modal.BtnClickCD<=0);
            yield return Open(menu);
            Click("Tab3");
            Click("lobby.solo");
            yield return Wait("native solo prompt after room cleanup",()=>plugin.Room==null && !plugin.LeavingRoom && !CoopLobbyPage.IsOpen &&
                modal.Comfirm.activeInHierarchy && modal.ComfirmTip.transId==100039);
            modal.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("post-camp room closed",()=>!modal.ExistFrame && modal.BtnClickCD<=0);
            Check(!CoopSession.Active,"room released before entering solo");
        }
        else
        {
            yield return Wait("post-camp room ready to join",()=>Seen("post-camp-room"));
            Join(port);
            yield return Wait("post-camp guest paired locally",()=>plugin.Room?.LobbyPairReady==true);
            yield return Wait("guest can confirm voluntary leave",()=>!CoopLobbyPage.NativeModalOpen && modal.BtnClickCD<=0);
            Click("lobby.leave");
            modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("voluntary leave restores main menu",()=>plugin.Room==null && !CoopLobbyPage.IsOpen && !plugin.LeavingRoom);
            yield return Open(menu);
            CheckBook("after reopening from voluntary leave");
            yield return Wait("host accepts another guest",()=>Seen("post-camp-voluntary-leave"));
            Join(port);
            yield return Wait("post-camp guest rejoined",()=>plugin.Room?.LobbyPairReady==true);
            Mark("post-camp-paired");
            yield return Popup("network.kicked");
            yield return Wait("post-camp Join restored",()=>plugin.Room==null && CoopLobbyPage.Instance!.transform.Find("Join").gameObject.activeInHierarchy);
            Screen.SetResolution(1920,1080,FullScreenMode.Windowed);
            yield return Wait("1080p kick screenshot",()=>Screen.width==1920 && Screen.height==1080);
            CheckBook("after post-camp kick");
            var labels=CoopLobbyPage.Instance!.GetComponentsInChildren<Text>();
            Check(labels.Any(label=>label.text==CoopText.Get("lobby.joinTitle")) &&
                labels.Any(label=>label.text==CoopText.Get("network.kicked")),"Join title and kick footer are visible together");
            yield return Capture("kick_fix");
            Mark("post-camp-kick");
        }
        CoopLobbyPage.Hide(true);
        MainMenuPanel.Instance.gameObject.SetActive(false);
        plugin.RequireRestart();
        yield return Wait("restart confirmation outside menus",()=>modal.ExistFrame && modal.Comfirm.activeInHierarchy &&
            modal.ComfirmTip.text==CoopText.Get("lobby.restart"));
        Check(!plugin.LobbyAvailable,"failed leave locks the lobby while the restart confirmation is open");
        modal.ComfrimYesBtn.onClick.Invoke();
        yield return Wait("restart confirmation dismissed",()=>!modal.ExistFrame);
        plugin.ConnectRoom(true,port);
        MainMenuPanel.Instance.gameObject.SetActive(true);
        MainMenuPanel.Instance.StartHeroMode();
        Check(plugin.Room==null && !CoopLobbyPage.IsOpen && !plugin.LobbyAvailable,"failed leave keeps both room entry paths locked");
        Application.Quit();
    }
}
