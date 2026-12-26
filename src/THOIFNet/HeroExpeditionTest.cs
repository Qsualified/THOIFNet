#if THOIFNET_TEST
using System;
using System.Collections;
using System.IO;
using System.Linq;
using LiteNetLib;
using Rabi;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroExpeditionTest
{
    internal static bool Enabled => Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP") == "Expedition";
    private static string Scenario => Environment.GetEnvironmentVariable("THOIFNET_EXPEDITION_SCENARIO") ?? "rounds";
    internal static string? BossReturnFault => Enabled && Scenario.StartsWith("boss-fault-",StringComparison.Ordinal)
        ? Scenario.Substring("boss-fault-".Length) : null;
    internal static bool DrivingElevatorInput { get; private set; }
    internal static bool InjectNextEquipmentFault;
    private static bool? failedReturnSaveRan;

    [HarmonyLib.HarmonyPatch(typeof(SaveManager),nameof(SaveManager.SavePlayerData))]
    private static class FailedReturnSaveProbe
    {
        private static void Postfix(bool __runOriginal)
        {
            if (CoopSession.BossReturnFailed && BossReturnFault!=null) failedReturnSaveRan=__runOriginal;
        }
    }

    internal static void InjectEquipmentFault(string key)
    {
        if(!InjectNextEquipmentFault || key!="player") return;
        InjectNextEquipmentFault=false;
        throw new InvalidOperationException("WP1 injected nested equipment preload failure");
    }

    private static IEnumerator Capture(string name)
    {
        var directory = Environment.GetEnvironmentVariable("THOIFNET_EXPEDITION_SCREENSHOTS");
        if (directory == null || !IntegrationTest.AutomaticCapture(name)) yield break;
        yield return new WaitForSecondsRealtime(.65f);
        yield return new WaitForEndOfFrame();
        var texture = ScreenCapture.CaptureScreenshotAsTexture();
        try { File.WriteAllBytes(Path.Combine(directory,name+".png"),texture.EncodeToPNG()); }
        finally { UnityEngine.Object.Destroy(texture); }
    }

    internal static IEnumerator EnterFromRoom(NetworkSession room,string key="first")
    {
        if (room.Host) BaseSingleTon<SaveManager>.Instance.SettingData.UnlockHeroMode=true;
        var panel=DynamicPanel.Instance;
        yield return Wait("both seats can ready",()=>room.CanToggleLobbyReady && !CoopLobbyPage.NativeModalOpen && panel.BtnClickCD<=0);
        if(Scenario=="practice-return")
        {
            if(room.Host) room.ChangeBossHp(2);
            yield return Wait("practice HP multiplier",()=>room.BossHp==Protocol.DefaultBossHp+2);
        }
        Wp0MeasurementTest.Mark("camp.start");
        room.ToggleLobbyReady();
        if (panel.ExistFrame)
        {
            Check(panel.ComfirmTip.transId==100039,"first Ready opens the story prompt");
            panel.ComfrimYesBtn.onClick.Invoke();
        }
        yield return WaitForCamp(room);
        Wp0MeasurementTest.Mark("camp.ready");
        if(Wp0MeasurementTest.Scenario=="expedition") yield return Wp0ScenarioTest.PauseSettings(room);
        yield return Invite(room,key);
        yield return Wait("Boss lobby config",()=>room.Lobby.ConfigurationReceived && CoopSession.CampOverlay);
        room.FirstTestBossEpoch=room.Epoch+1;
    }

    private static IEnumerator WaitForCamp(NetworkSession room)
    {
        var panel=DynamicPanel.Instance;
        yield return Wait("actors",()=>CoopSession.HeroInFlow is {CampEntered:true} run && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && !panel.ExistTC && !panel.ExistTeaching && !panel.ExistFrame &&
            panel.BtnClickCD<=0 && !DialoguePanel.Instance.gameObject.activeInHierarchy &&
            (room.Host ? room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready &&
                !CameraFollow.Instance.Performance && !HeroModePerformance.Performance :
                !run.FixedView.CampCameraLocked && room.Prediction.Ready));
    }

    internal static IEnumerator Invite(NetworkSession room,string key)
    {
        int local=room.Host?1:2;
        Mark($"expedition-ready-{key}-{local}");
        yield return Wait("both ready for invite",()=>Seen($"expedition-ready-{key}-{3-local}"));
        if (room.Host)
        {
            var camp=CoopSession.RequireHeroFlow().Camp;
            var position=CampCompass.Find()!.transform.position;
            HeroPlaytestTest.At(ActorContexts.Actors[0],position+Vector3.left);
            HeroPlaytestTest.At(ActorContexts.Actors[1],position+Vector3.right);
            yield return Wait("P1 targets the map",()=>camp.HostCompassHint);
            camp.Local(CampAction.CompassInvite);
            Check(camp.CompassPending,"expedition invitation started");
        }
        else
        {
            var panel=DynamicPanel.Instance;
            yield return Wait("native expedition invite",()=>panel.Comfirm.activeInHierarchy && panel.BtnClickCD<99999f);
            panel.ComfrimYesBtn.onClick.Invoke();
        }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        QualitySettings.vSyncCount=0;
        if(HeroPolishTest.Enabled)
        {
            Application.targetFrameRate=60;
            Screen.SetResolution(1920,1080,FullScreenMode.Windowed);
            HeroPolishTest.Start();
            if (room.Host) BaseSingleTon<SaveManager>.Instance.SettingData.UnlockHeroMode=true;
            yield return Wait("both seats can ready",()=>room.CanToggleLobbyReady && !CoopLobbyPage.NativeModalOpen && DynamicPanel.Instance.BtnClickCD<=0);
            room.ToggleLobbyReady();
            if(DynamicPanel.Instance.ExistFrame) DynamicPanel.Instance.ComfrimYesBtn.onClick.Invoke();
            yield return WaitForCamp(room);
            yield return HeroPolishTest.Run(room);
            yield break;
        }
        bool elevator=Scenario=="elevator";
        Application.targetFrameRate=elevator && !Wp0MeasurementTest.Enabled?-1:60;
        if(elevator) Screen.SetResolution(1920,1080,FullScreenMode.Windowed);
        var saves=BaseSingleTon<SaveManager>.Instance;
        object[] SaveReferences()=>new object[]{saves.Save1,saves.Save2,saves.Save3,saves.Save4};
        var originalSaves=BossReturnFault!=null ? SaveReferences() : Array.Empty<object>();
        yield return EnterFromRoom(room);
        var panel=DynamicPanel.Instance;
        var hero=CoopSession.Hero!;
        if(Wp0MeasurementTest.Scenario=="expedition")
        {
            yield return Wp0ScenarioTest.Expedition(room);
            if(Environment.GetEnvironmentVariable("THOIFNET_WP3_BOSS")!=null)
            {
                Mark("wp3-camp-return-"+room.Host);
                yield return Wait("WP3 both peers returned to camp",()=>Seen("wp3-camp-return-"+!room.Host));
                if(room.Host) Plugin.Instance.LeaveRoom();
                yield return Wait("WP3 expedition room cleanup",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom &&
                    Plugin.Instance.Room==null && MainMenuPanel.Instance && MainMenuPanel.Instance.gameObject.activeInHierarchy);
                Plugin.Log.LogInfo("HERO CAMP PASS WP3 projectile expedition");
                Application.Quit();
                yield break;
            }
            yield return Elevator(room,hero,room.Host?1:2);
            yield break;
        }

        var visit = hero.Camp.Visit;
        var cycle = hero.Camp.Cycle;
        var selected = EncounterCatalog.Bosses.Select(b=>b.Boss.id).ToArray();
        int local = room.Host ? 1 : 2;
        var scenario = Scenario.Split('-');
        bool rounds = scenario[0] == "rounds";
        bool returns = !rounds && !elevator && scenario[1] is "return" or "abandon";
        for (int i=0; i<(rounds?selected.Length:1); i++)
        {
            if (i>=4) yield return Invite(room,i.ToString());
            yield return Wait("compass overlay",()=>EncounterUI.Instance?.Built == true && room.Lobby.ConfigurationReceived);
            Check(!EncounterUI.Instance!.GetComponentsInChildren<Transform>(true).Any(t=>t.name=="CoopStatus"),
                "compass has no edge status text");
            Check(hero.Suspended && CoopSession.CampOverlay && CoopSession.HeroBlocksInput(local) &&
                Time.timeScale==0 && CampCompass.FirstCamp(hero),"B compass is over frozen A999");
            PausePanel.Instance.Show();
            Check(!PausePanel.Instance.gameObject.activeInHierarchy && !PausePanel.Instance.ShowDuration,
                "B compass blocks the native pause page");
            if (!rounds && scenario[0] == "compass") break;
            if (i==0 && room.Host) yield return Capture("02a-compass");
            Mark($"expedition-compass-{i}-{local}");
            yield return Wait("both compasses open",()=>Seen($"expedition-compass-{i}-{3-local}"));
            if (room.Host)
            {
                room.Lobby.SelectEncounter(new EncounterSelection(selected[i]));
                room.Lobby.EnterEquipment();
            }
            yield return Wait("equipment overlay",()=>EquipmentUI.Instance?.Built == true);
            Check(!EquipmentUI.Instance!.GetComponentsInChildren<Transform>(true).Any(t=>t.name=="CoopStatus"),
                "equipment book has no edge status text");
            if (!rounds && scenario[0] == "equipment") break;
            if (i==0 && room.Host) yield return Capture("02b-equip");
            if (Scenario=="warm-fault" && room.Host) InjectNextEquipmentFault=true;
            room.Lobby.ToggleReady();
            if (Scenario=="warm-fault")
            {
                if (room.Host)
                {
                    yield return Wait("injected warmup finishes",()=>!InjectNextEquipmentFault && !room.Lobby.WarmingForTest);
                    Check(!room.Lobby.Ready[0] && room.Lobby.Warmed[0]==0 && !room.Lobby.BothReady && !room.InBattle &&
                        !CoopSession.Starting && EquipmentVisuals.HeldResources==0,"F02 failed warmup resets resources and readiness");
                    Check(Plugin.Instance.Status=="装备资源预热失败，请重新准备","F02 failed warmup tells the player to ready again");
                    room.Lobby.ToggleReady();
                    yield return Wait("equipment warmup succeeds after re-ready",()=>room.Lobby.Warmed[0]==room.Lobby.Revision);
                }
            }
            if (!rounds && scenario[0] == "loading")
            {
                yield return Wait("Boss loading",()=>room.InBattle && CoopSession.Starting && LoadingPanel.Instance.gameObject.activeInHierarchy);
                break;
            }
            yield return Wait("Boss battle",()=>CoopSession.Mode==CoopMode.BossBattle && !CoopSession.Starting &&
                !LoadingPanel.Instance.gameObject.activeInHierarchy && !RoundPresentation.Blocked &&
                (room.Host?room.RemoteReady && CoopSession.MainBoss!=null && CoopSession.NativeBattleControlsOpen:
                    room.World.Hud.Ready && room.World.Hud.BossMax>0),75);
            Check(hero.Suspended && !BaseMonoSingleTon<GameManager>.Instance.HeroMode,"B ordinary Boss scene with retained HeroRun");
            if (Scenario=="warm-fault")
            {
                Mark($"wp1-warm-recovered-{local}");
                yield return Wait("both peers reach battle only after warmup recovery",()=>Seen($"wp1-warm-recovered-{3-local}"));
                if (room.Host) Plugin.Instance.LeaveRoom();
                yield return Wait("equipment warmup regression clean exit",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom,65);
                Plugin.Log.LogInfo("F02 WARMUP RECOVERY PASS");
                Plugin.Log.LogInfo("HERO CAMP PASS Expedition " + Scenario);
                Application.Quit();
                yield break;
            }
            if (!rounds && !returns && !elevator && BossReturnFault==null) break;
            Mark($"expedition-combat-{i}-{local}");
            yield return Wait("both peers entered Boss combat",()=>Seen($"expedition-combat-{i}-{3-local}"));
            if (BossReturnFault is string fault)
            {
                var head=room.Pair!.Store.Head;
                if (room.Host) room.Lobby.ReturnSelectionFromBattle();
                yield return Wait("F03 safe failure and transport closed",()=>Plugin.Instance.LeaveFailed &&
                    !Plugin.Instance.LeavingRoom && !room.Connected);
                Check(CoopSession.BossReturnFailed && CoopSession.Active && CoopSession.Starting &&
                    hero.RestoringCamp && hero.Suspended && Time.timeScale==0 && !Plugin.Instance.LobbyAvailable,
                    "F03 safe failure keeps scene and room entry locked");
                Check(!SaveReferences().Zip(originalSaves,ReferenceEquals).Any(same=>same) && room.Pair.Store.Head==head,
                    "F03 temporary save references retained and pair head unchanged");
                saves.SavePlayerData(true,true,true);
                Check(failedReturnSaveRan==false,"F03 native save write blocked");
                Check(!room.Connected && (!room.Host || !room.Lobby.ReturningFromBattle),"F03 room disconnected and return finished");
                Plugin.Log.LogInfo($"F03 BOSS RETURN {fault} PASS");
                Plugin.Log.LogInfo("HERO CAMP PASS Expedition " + Scenario);
                Application.Quit();
                yield break;
            }
            if (i==0 && rounds && room.Host) yield return Capture("03-boss-coop");
            if (i==0 && rounds)
            {
                var epoch = room.Epoch;
                if (room.Host)
                    foreach (var actor in ActorContexts.Actors.ToArray()) CoopSession.Die(actor.Player);
                yield return Wait("team wipe",()=>CoopSession.Finished);
                Mark($"expedition-wipe-{local}");
                yield return Wait("both saw team wipe",()=>Seen($"expedition-wipe-{3-local}"));
                if (room.Host)
                {
                    yield return Wait("native Boss retry decision",()=>panel.Comfirm.activeInHierarchy && panel.BtnClickCD<99999f);
                    panel.ComfrimYesBtn.onClick.Invoke();
                }
                yield return Wait("B03 retry in the same room",()=>room.Epoch!=epoch && CoopSession.Mode==CoopMode.BossBattle &&
                    !CoopSession.Starting && !RoundPresentation.Blocked &&
                    (room.Host?CoopSession.MainBoss!=null && CoopSession.NativeBattleControlsOpen:room.World.Hud.Ready),75);
            }
            if(Scenario=="practice-return") yield return PracticeTest.Run(room);
            else if (returns && room.Host)
            {
                if (scenario[1]=="return")
                {
                    var pause=PausePanel.Instance;
                    CoopPausePanel.Open(pause,null);
                    yield return Wait("expedition pause page",()=>pause.gameObject.activeInHierarchy &&
                        !pause.ShowDuration && Plugin.Instance.Paused);
                    yield return Capture("04a-pause");
                    yield return Wait("return to camp button ready",()=>!UIMgr.NeedReturn(pause.gameObject));
                    pause.Page1Btns[3].OnClick();
                }
                else
                {
                    foreach (var actor in ActorContexts.Actors.ToArray()) CoopSession.Die(actor.Player);
                    yield return Wait("native Boss abandon decision",()=>panel.Comfirm.activeInHierarchy && panel.BtnClickCD<99999f);
                    panel.ComfirmNoBtn.onClick.Invoke();
                }
            }
            else if ((rounds || elevator) && room.Host)
            {
                foreach (var actor in ActorContexts.Actors)
                    using (actor.Enter()) actor.Player.InvincibleTime = 99999;
                var deadline = Time.realtimeSinceStartup+90;
                while (!CoopSession.Finished)
                {
                    if (Time.realtimeSinceStartup >= deadline)
                        throw new TimeoutException($"Boss {selected[i]} did not reach its native victory callback");
                    if (Boss.Instance is { InCombat:true, Nexting:false, Performancing:false, CurHP:>0 } boss)
                    {
                        Plugin.Log.LogInfo($"HERO EXPEDITION boss={selected[i]} stage={boss.CurrentStageIndex}");
                        boss.CurHP = 0;
                    }
                    yield return null;
                }
                Check(CoopSession.Result==CoopText.Get("boss.win"),"B02 native boss victory");
            }
            if(returns && scenario[1]=="return")
            {
                yield return Wait("direct return to free first camp",()=>CoopSession.InHeroFlow && !hero.Suspended &&
                    !CoopSession.Starting && (room.Host?room.RemoteReady:room.Prediction.Ready),90);
                Check(room.Connected && Time.timeScale>0 && EncounterUI.Instance==null && EquipmentUI.Instance==null &&
                    hero.Camp.Phase==CampPhase.Free && hero.Camp.Visit==visit && hero.Camp.Cycle==cycle,"return preserves room and first camp");
                if(Scenario=="practice-return")
                {
                    yield return WaitForCamp(room);
                    Check(room.BossHp==Protocol.DefaultBossHp+2,"HP retained after retry and guest return");
                    ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"free-camp.png"));
                    Mark("free-camp-"+local);
                    yield return Wait("both free",()=>Seen("free-camp-"+(3-local)));
                    if(room.Host)
                    {
                        var actors=ActorContexts.Actors;
                        var origin=actors.Select(a=>a.Player.transform.position.x).ToArray();
                        using(actors[0].Enter()) GameInput.Apply(new GameInput{Right=1,MouseAim=true});
                        yield return Wait("both walk after return",()=>actors.Select((a,j)=>
                            Mathf.Abs(a.Player.transform.position.x-origin[j])>.25f).All(moved=>moved),6);
                        using(actors[0].Enter()) GameInput.Apply(default);
                        Mark("walked-after-return");
                    }
                    else
                    {
                        HeroCampTest.Input=new GameInput{Right=1,MouseAim=true};
                        yield return Wait("both walked",()=>Seen("walked-after-return"));
                        HeroCampTest.Input=default;
                    }
                    if(room.Host)
                    {
                        var merchant=BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict[3000];
                        HeroPlaytestTest.At(ActorContexts.Actors[0],merchant.transform.position);
                        hero.Personal(1).局外商店教学=true;
                        hero.Trade.Request(TradeOp.Open,3000);
                        Check(hero.Trade.LocalPage==TradePage.Outer,"shop after guest return");
                        yield return Wait("shop can close",()=>!ShopOut.Instance.CantOprate);
                        ShopOut.Instance.Hide();
                        yield return Wait("shop closed",()=>hero.Trade.LocalPage==TradePage.None);
                    }
                    yield return Invite(room,"reopen");
                    yield return Wait("new selection after free camp",()=>EncounterUI.Instance is {Built:true});
                    yield return PracticeTest.ReturnFromSettings(room);
                }
                yield return Capture("04-free-camp");
                break;
            }
            yield return Wait("B04 selection reopens",()=>CoopSession.CampOverlay && EncounterUI.Instance?.Built==true &&
                hero.CampEntered && !CoopSession.Starting,90);
            Check(hero.Camp.Visit==visit && hero.Camp.Cycle==cycle && hero.Camp.IntroSeen &&
                CampCompass.FirstCamp(hero),"B04 A999 restored without NewVisit or intro");
            room.CheckExpeditionBasis();
            if (room.Host && i==0 && rounds)
                yield return Capture("04-compass-reopened");
            Mark($"expedition-return-{i}-{local}");
            yield return Wait("both restored A999",()=>Seen($"expedition-return-{i}-{3-local}"));
            if (rounds && i<3)
            {
                Plugin.Log.LogInfo($"HERO EXPEDITION ROUND PASS boss={selected[i]} round={i+1}");
                continue;
            }
            if (local == i%2+1) room.RequestCampReturn();
            yield return Wait("B01 hero resumed",()=>CoopSession.InHeroFlow && !hero.Suspended &&
                (room.Host?room.RemoteReady:room.Prediction.Ready));
            Plugin.Log.LogInfo($"HERO EXPEDITION RESUME PASS round={i+1}");
            Plugin.Log.LogInfo($"HERO EXPEDITION ROUND PASS boss={selected[i]} round={i+1}");
            yield return new WaitForSecondsRealtime(.35f);
        }
        if(elevator)
        {
            yield return Elevator(room,hero,local);
            yield break;
        }
        if (rounds && room.Host)
        {
            var npcs = BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict;
            HeroPlaytestTest.At(ActorContexts.Actors[0],npcs[3000].transform.position);
            hero.Personal(1).局外商店教学 = true;
            hero.Trade.Request(TradeOp.Open,3000);
            Check(hero.Trade.LocalPage==TradePage.Outer,"B05 merchant opens after expedition");
            yield return Wait("merchant can close",()=>!ShopOut.Instance.CantOprate);
            ShopOut.Instance.Hide();
            yield return Wait("merchant closes",()=>hero.Trade.LocalPage==TradePage.None);
            foreach (var actor in ActorContexts.Actors)
                HeroPlaytestTest.At(actor,npcs[4003].transform.position);
            hero.Camp.Local(CampAction.Wait);
        }
        if (rounds)
        {
            yield return Wait("B05 first lift ready",()=>hero.Camp.Waiting==1 && (room.Host || hero.Camp.GuestNearLift));
            if (!room.Host) hero.Camp.Local(CampAction.Wait);
            yield return Wait("B05 elevator opens after expedition",()=>hero.Camp.Selecting);
        }
        if (hero.Suspended) room.CheckExpeditionBasis();
        Mark($"expedition-cut-{local}");
        yield return Wait("both at the test boundary",()=>Seen($"expedition-cut-{3-local}"));
        if ((rounds || returns) && room.Host || !rounds && scenario[1]=="leave" && !room.Host) Plugin.Instance.LeaveRoom();
        if (!rounds && scenario[1]=="disconnect" && !room.Host)
            NativeLobbyPage.Field<NetPeer>(room,"peer").Disconnect();
        yield return Wait("expedition clean exit",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom,65);
        if (room.Host)
        {
            var final = room.Pair!.Store.Current!.Final!;
            Check(final.Reason=="abandon" && final.Basis.Phase=="camp" && final.Basis.Scores.All(s=>s.History.Length==0),
                "S03 expedition exit settled as an empty first camp");
            if (!rounds && !returns)
                Check(final.Expedition is { } exit && exit.Epoch==room.Epoch && exit.Phase==scenario[0] &&
                    exit.Reason==scenario[1], "S03 durable expedition audit "+Scenario);
        }
        Plugin.Log.LogInfo("HERO CAMP PASS Expedition " + Scenario);
        Application.Quit();
    }

    private static IEnumerator Elevator(NetworkSession room,HeroRun hero,int local)
    {
        var camp=hero.Camp;
        if(room.Host)
        {
            var lift=BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict[4003];
            foreach(var actor in ActorContexts.Actors) HeroPlaytestTest.At(actor,lift.transform.position);
            camp.Local(CampAction.Wait);
        }
        yield return Wait("post-Boss elevator ready",()=>camp.Waiting==1 && (room.Host || camp.GuestNearLift));
        if(room.Host) yield return Capture("02-ready-prompt-size");
        else
        {
            yield return new WaitForSecondsRealtime(1.25f);
            camp.Local(CampAction.Wait);
        }
        var panel=DynamicPanel.Instance;
        yield return Wait("select post-Boss first floor",()=>camp.Selecting && (!room.Host ||
            !LevelSelected.Instance.HideDuration && !LevelSelected.Instance.CantOprate &&
            !panel.ExistTeaching && !panel.ExistTC && !panel.ExistFrame));
        if(room.Host)
        {
            Wp0MeasurementTest.Mark("elevator.start");
            LevelSelected.Instance.Depart();
            if(panel.ExistFrame && camp.Selecting) panel.ComfirmNoBtn.onClick.Invoke();
        }
        yield return Wait("first post-Boss battle playable",()=>camp.Phase==CampPhase.Fighting &&
            room.World.Hud.Ready && room.World.Hud.BossMax>0 &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy &&
            (!UIMgr.Instance.SceneMask.isActiveAndEnabled || UIMgr.Instance.SceneMask.color.a<.01f),65);
        Check(hero.Level>=0 && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name==hero.Row.sceneId &&
            !camp.Blocks(local),"post-Boss elevator reached visible first-floor combat");
        Wp0MeasurementTest.Mark("elevator.ready");
        if(Wp0MeasurementTest.Scenario=="expedition")
        {
            Mark("wp0-elevator-ready-"+local);
            yield return Wait("WP0 both saw elevator exit",()=>Seen("wp0-elevator-ready-"+(3-local)));
            for(int frame=0;frame<61;frame++) yield return null;
            if(room.Host)
            {
                Wp0MeasurementTest.Mark("leave.start");
                Plugin.Instance.LeaveRoom();
            }
            yield return Wait("WP0 leave complete",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom &&
                Plugin.Instance.Room==null && MainMenuPanel.Instance && MainMenuPanel.Instance.gameObject.activeInHierarchy);
            Wp0MeasurementTest.Mark("leave.ready");
            Plugin.Log.LogInfo("HERO CAMP PASS Expedition elevator");
            Application.Quit();
            yield break;
        }
        if(!room.Host) yield return Capture("01-elevator-after-boss");
        var before=room.Host?ActorContexts.Actors[0].Player.transform.position.x:room.World.CampViewer.x;
        var shots=(int[])ActionDiagnostics.Shots.Clone();
        var fire=new GameInput {Right=1,Shoot=1,MouseAim=true,MouseWorld=room.World.BossPosition};
        DrivingElevatorInput=room.Host;
        var start=Time.realtimeSinceStartup;
        while(Time.realtimeSinceStartup<start+.25f)
        {
            if(room.Host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(fire);}
            else HeroCampTest.Input=fire;
            yield return null;
        }
        DrivingElevatorInput=false;
        if(room.Host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);}
        else HeroCampTest.Input=default;
        Check(Mathf.Abs((room.Host?ActorContexts.Actors[0].Player.transform.position.x:room.World.CampViewer.x)-before)>.1f,
            "post-Boss elevator accepts local movement");
        Mark("expedition-elevator-"+local);
        yield return Wait("both saw the playable first floor",()=>Seen("expedition-elevator-"+(3-local)));
        if(room.Host)
        {
            Check(ActionDiagnostics.Shots[0]>shots[0] && ActionDiagnostics.Shots[1]>shots[1],
                "post-Boss elevator accepts both players' fire");
            if(Environment.GetEnvironmentVariable("THOIFNET_EXPEDITION_APPEARANCE")=="1") yield return Appearance();
        }
        if(room.Host) room.EndHero();
        yield return Wait("expedition elevator clean exit",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom,65);
        Plugin.Log.LogInfo("HERO CAMP PASS Expedition elevator");
        Application.Quit();
    }

    private static IEnumerator Appearance()
    {
        PlayerMarkers.Tint=PlayerMarkers.Arrows=true;
        PlayerMarkers.OutlineEnabled=false;
        PlayerMarkers.ColorIndex=0;
        var pause=PausePanel.Instance;
        CoopPausePanel.Open(pause,null);
        yield return Wait("appearance pause menu",()=>Plugin.Instance.Paused && pause.gameObject.activeInHierarchy && !pause.ShowDuration);
        yield return CoopLobbyTest.OpenPauseSettings(pause);
        var card=CoopLobbyTest.PauseSettings(pause);
        foreach(var index in new[]{0,2,3})
        {
            var key=PlayerMarkers.SettingKeys[index];
            var before=PlayerMarkers.SettingLabel(index);
            var row=card.Find(key).GetComponent<SoraButton>();
            row.Click();
            Check(row.GetComponentInChildren<UnityEngine.UI.Text>().text!=before,"appearance row "+key);
            row.Click();
        }
        var palette=card.Find("visual.palette").GetComponent<SoraButton>();
        for(int i=1;i<=5;i++)
        {
            palette.Click();
            Check(PlayerMarkers.ColorIndex==i%5,"appearance palette choice "+i%5);
        }
        for(int i=0;i<3;i++) palette.Click();
        var enabledAt=Time.realtimeSinceStartupAsDouble;
        card.Find("visual.outline").GetComponent<SoraButton>().Click();
        Check(PlayerMarkers.Tint && PlayerMarkers.Arrows && PlayerMarkers.OutlineEnabled && PlayerMarkers.ColorIndex==3,
            "appearance options independently select emerald and outlines");
        yield return Capture("03-settings");
        card.Find("lobby.return").GetComponent<SoraButton>().Click();
        pause.Hide();
        yield return Wait("appearance unpaused",()=>!Plugin.Instance.Paused && !pause.gameObject.activeInHierarchy);
        // Cold masks use asynchronous GPU readback. Checking immediately after
        // unpausing only worked if capturing the settings screenshot added a delay.
        var resumedAt=Time.realtimeSinceStartupAsDouble;
        var frame=Time.frameCount;
        yield return Wait("appearance draws both native mesh silhouettes",()=>
        {
            var outlines=ActorContexts.Actors.SelectMany(actor=>actor.Root.GetComponentsInChildren<MeshRenderer>(true))
                .Where(renderer=>renderer.transform.parent.name=="THOIFNet Character Outline").ToArray();
            return outlines.Length==8 && outlines.All(renderer=>renderer.GetComponent<MeshFilter>().sharedMesh && renderer.isVisible);
        },1);
        var visibleAt=Time.realtimeSinceStartupAsDouble;
        Plugin.Log.LogInfo(FormattableString.Invariant($"OUTLINE ready after unpause ms={(visibleAt-resumedAt)*1000:F1} frames={Time.frameCount-frame} sinceToggleMs={(visibleAt-enabledAt)*1000:F1}"));
        yield return Capture("03-characters");
        Time.timeScale=0;
        yield return Capture("03-outline-on");
        PlayerMarkers.OutlineEnabled=false;
        yield return Capture("03-outline-off");
        PlayerMarkers.OutlineEnabled=true;
        Time.timeScale=1;
    }
}
#endif
