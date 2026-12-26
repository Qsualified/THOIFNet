#if THOIFNET_TEST
using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using static THOIFNet.HeroCampTest;
using Probe=THOIFNet.Wp0MeasurementTest;

namespace THOIFNet;

internal static class Wp0ScenarioTest
{
    private static IEnumerator Both(NetworkSession room,string key)
    {
        HeroCampTest.Mark("wp0-"+key+room.Host);
        return Wait("WP0 peer "+key,()=>Seen("wp0-"+key+!room.Host));
    }

    internal static IEnumerator OpenRoomPage()
    {
        Plugin.Instance.TestRunning=true;
        var menu=MainMenuPanel.Instance;
        yield return Wait("WP0 main menu",()=>Plugin.Instance.LobbyAvailable && menu.m_Step==0 &&
            NativeLobbyPage.Field<float>(menu,"m_ChangeCD")<=0);
        menu.Step0_1();
        yield return Wait("WP0 room entry",()=>CoopLobbyTest.HeroButtonReady(menu));
        Probe.Mark("room.start");
        menu.MainBtnList2[2].Click();
        if(!CoopLobbyPage.IsOpen) throw new InvalidOperationException("WP0 native Hero click did not open the lobby");
        yield return Wait("WP0 room page",()=>CoopLobbyPage.Instance?.Built==true);
        yield return new WaitForEndOfFrame();
        Probe.Mark("room.ready");
        if(Environment.GetEnvironmentVariable("THOIFNET_WP5_UI")=="1")
        {
            var page=CoopLobbyPage.Instance!;
            var resultPath=Path.GetDirectoryName(Application.consoleLogPath)!;
            void Click(string name)=>page.GetComponentsInChildren<NativeLobbyClick>().Single(control=>control.name==name).Activate();
            Click("Tab2");
            var portrait=page.transform.Find("Preview/P2").GetComponent<UnityEngine.UI.Image>();
            var original=portrait.sprite;
            var tint=PlayerMarkers.Tint;
            PlayerMarkers.Tint=true;
            yield return Wait("WP5 initial palette",()=>portrait.sprite!=original);
            var previous=portrait.sprite;
            Probe.Mark("lobby-palette.start");
            Click("PalettePrevious");
            yield return Wait("WP5 first palette change",()=>portrait.sprite!=previous && portrait.sprite!=original);
            yield return new WaitForEndOfFrame();
            Probe.Mark("lobby-palette.ready");
            if(IntegrationTest.AutomaticCapture("lobby-palette")) ScreenCapture.CaptureScreenshot(Path.Combine(resultPath,"lobby-palette.png"));
            Probe.Mark("lobby-idle.start");
            yield return new WaitForSecondsRealtime(2);
            Probe.Mark("lobby-idle.ready");
            Click("PaletteNext");
            PlayerMarkers.Tint=tint;
        }
        InputMgr.StartD?.Invoke(1);
        yield return Wait("WP0 room closed",()=>!CoopLobbyPage.IsOpen && menu.gameObject.activeInHierarchy);
    }

    internal static IEnumerator Expedition(NetworkSession room)
    {
        bool host=room.Host;
        bool extended=Environment.GetEnvironmentVariable("THOIFNET_WP4")=="extended";
        bool Compass()=>EncounterUI.Instance?.Built==true && room.Lobby.Selecting && !room.InBattle;
        bool Equipment()=>EquipmentUI.Instance?.Built==true && !room.Lobby.Selecting && !room.InBattle;
        bool Combat()=>room.InBattle && !CoopSession.Starting && RoundPresentation.Phase==RoundDisplay.Combat &&
            (host ? room.RemoteReady && CoopSession.NativeBattleControlsOpen : room.World.Hud.Ready && room.World.Hud.BossMax>0);
        var hero=CoopSession.Hero!;
        yield return Wait("WP0 compass",Compass);
        yield return Both(room,"initial-compass");
        var projectileBoss=Environment.GetEnvironmentVariable("THOIFNET_WP3_BOSS");
        if(host)
        {
            // Sample the final available stage of the vanilla Extra boss.
            int boss=int.Parse(projectileBoss??"9");
            var mode=EncounterCatalog.Definition(new EncounterSelection(boss)).Normal;
            room.Lobby.SelectEncounter(new EncounterSelection(boss,stage:mode.stageIndex.Take(mode.stageNames.Count).Last()));
        }
        // Retain the exact WP0 warm-up for its frozen Doremy comparison.
        int preparationRounds=projectileBoss==null || projectileBoss=="9"?10:0;
        for(int i=1;i<=preparationRounds;i++)
        {
            if(host) {Probe.Mark("equipment-"+i+".start");room.Lobby.EnterEquipment();}
            yield return Wait("WP0 equipment "+i,Equipment);
            Probe.Mark("equipment-"+i+".ready");
            yield return Both(room,"equipment-"+i);
            if(host) {Probe.Mark("compass-"+i+".start");room.Lobby.ReturnSelection();}
            yield return Wait("WP0 compass "+i,Compass);
            Probe.Mark("compass-"+i+".ready");
            yield return Both(room,"compass-"+i);
        }
        if(host) room.Lobby.EnterEquipment();
        yield return Wait("WP0 equipment for battle",Equipment);
        if(extended)
        {
            yield return Both(room,"wp4-equipment-open");
            for(var i=1;i<=20;i++)
            {
                var weapon=i%2==0?103:118;
                var label="loadout-"+i;
                if(host)
                {
                    Probe.Mark(label+".start");
                    EquipmentUI.Instance!.TestSelect(0,weapon);
                }
                yield return Wait("WP4 weapon "+i,()=>room.Lobby.Choices[0].Weapon==weapon &&
                    EquipmentUI.Instance is {Built:true,IconsVisible:true});
                yield return new WaitForEndOfFrame();
                Probe.Mark(label+".ready");
                yield return Both(room,label);
            }
        }
        room.Lobby.SetLocal(new LoadoutSelection(103,-1,-1));
        if(!host) room.Lobby.ToggleReady();
        else
        {
            yield return Wait("WP0 guest confirmed",()=>room.Lobby.Ready[1]);
            Probe.Mark("boss-in.start");
            room.Lobby.ToggleReady();
        }
        yield return Wait("WP0 playable Boss",Combat);
        Probe.Mark("boss-in.ready");
        uint epoch=room.Epoch;
        yield return Both(room,"combat");

        if(host)
            foreach(var actor in ActorContexts.Actors)
                using(actor.Enter()) actor.Player.InvincibleTime=99999;
        room.World.StartProjectileTrace();
        Probe.Mark("dense-boss.start");
        bool moving=Environment.GetEnvironmentVariable("THOIFNET_TEST_MOVEMENT")=="1";
        float initial=host?Boss.Instance.MaxHP:room.World.Hud.BossMax;
        if(moving)
        {
            Plugin.Log.LogInfo($"STAGE HUD before retry max={initial} room={room.BossHp}");
            for(int i=0;i<20;i++)
            {
                var move=new GameInput {Left=i%2,Right=1-i%2,MouseAim=true};
                if(host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(move);}
                else HeroCampTest.Input=move;
                yield return new WaitForSecondsRealtime(.9f);
            }
            if(host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);}
            else HeroCampTest.Input=default;
        }
        else yield return new WaitForSecondsRealtime(18);
        Probe.Mark("dense-boss.ready");
        room.World.StopProjectileTrace();
        yield return Both(room,"dense");

        for(var i=1;i<=(extended?5:1);i++)
        {
            if(i>1) yield return new WaitForSecondsRealtime(6);
            var label=i==1?"retry":"retry-"+i;
            if(host) {Probe.Mark(label+".start");room.RequestRestart();}
            yield return Wait("WP0 same encounter playable",()=>room.Epoch!=epoch && Combat());
            epoch=room.Epoch;
            Probe.Mark(label+".ready");
            if(moving)
            {
                float current=host?Boss.Instance.MaxHP:room.World.Hud.BossMax;
                Check(initial==current,$"STAGE HUD retry max={current} room={room.BossHp}");
            }
            if(extended && host)
                foreach(var actor in ActorContexts.Actors)
                    using(actor.Enter()) actor.Player.InvincibleTime=99999;
            yield return Both(room,label);
            if(extended && !host) Check(room.World.ReplicaAuditOnlyCurrentEpoch &&
                room.World.ReplicaAuditCapacityMismatches==0,"WP4 repeat has only current IDs and matching pose slots");
        }
        if(host) {Probe.Mark("boss-out.start");room.Lobby.ReturnSelectionFromBattle();}
        yield return Wait("WP0 back to Boss selection",()=>Compass() && hero.CampEntered && !CoopSession.Starting);
        Probe.Mark("boss-out.ready");
        yield return Both(room,"boss-out");
        if(extended)
        {
            if(host) room.Lobby.EnterEquipment();
            yield return Wait("WP4 book after returning from Boss",()=>Equipment() && EquipmentUI.Instance!.IconsVisible);
            yield return Both(room,"wp4-after-boss-book");
            if(host) room.Lobby.ReturnSelection();
            yield return Wait("WP4 compass after the book reopens",Compass);
            yield return Both(room,"wp4-after-boss-compass");
        }
        if(host) room.RequestCampReturn();
        yield return Wait("WP0 camp resumed",()=>CoopSession.InHeroFlow && !hero.Suspended &&
            (host?room.RemoteReady:room.Prediction.Ready));
        if(moving && !host && projectileBoss=="6")
        {
            yield return new WaitForSecondsRealtime(.15f);
            Check(room.Prediction.MaxCorrection<3,
                $"WP0 walking, retry and camp return never replay a teleport as movement (max {room.Prediction.MaxCorrection:F3})");
        }
    }

    internal static IEnumerator PauseSettings(NetworkSession room)
    {
        yield return Both(room,"camp-playable");
        var pause=PausePanel.Instance;
        var page=pause.Page2Btns[3].transform.parent;
        var preparedTab=page.Find("pause.coop");
        var preparedSettings=page.Find("CoopPauseSettings");
        Check(CoopPauseMenu.TabArtPrepared,"pause tab art prepared while loading");
        if(preparedTab)
            Check(!preparedTab.gameObject.activeSelf && preparedSettings && !preparedSettings.gameObject.activeSelf &&
                !pause.Page2Btns.Any(button=>button.name=="pause.coop"),"pause settings prepared while loading without exposing co-op controls");
        if(room.Host) CoopPausePanel.Open(pause,null);
        yield return Wait("WP0 pause",()=>pause.gameObject.activeInHierarchy && Plugin.Instance.Paused &&
            pause.Page1Btns[2].isActiveAndEnabled && DynamicPanel.Instance.EnterCD<=0);
        yield return Both(room,"pause");
        Probe.Mark("pause-settings.start");
        pause.Page1Btns[2].OnClick();
        yield return Wait("WP0 pause settings",()=>pause.m_PageIndex==2 && pause.Page2Btns[3].isActiveAndEnabled);
        yield return new WaitForEndOfFrame();
        Probe.Mark("pause-settings.ready");
        if(Environment.GetEnvironmentVariable("THOIFNET_WP5_UI")=="1" && IntegrationTest.AutomaticCapture("pause-settings"))
            ScreenCapture.CaptureScreenshot(Path.Combine(Path.GetDirectoryName(Application.consoleLogPath)!,"pause-settings.png"));
        if(preparedTab)
            Check(pause.Page2Btns.Single(button=>button.name=="pause.coop").transform==preparedTab &&
                page.Find("CoopPauseSettings")==preparedSettings,"first settings open reuses the prepared tab and sheet");
        yield return Both(room,"pause-settings");
        if(room.Host) {pause.Hide();Plugin.Instance.ClosePause();}
        yield return Wait("WP0 unpause",()=>!Plugin.Instance.Paused && !pause.gameObject.activeInHierarchy);
    }
}
#endif
