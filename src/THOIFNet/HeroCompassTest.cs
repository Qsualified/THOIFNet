#if THOIFNET_TEST
using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using Rabi;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroCompassTest
{
    private static DynamicPanel Panel=>DynamicPanel.Instance;
    private static bool ModalClear=>!Panel.ExistFrame && !Panel.ExistTC && !Panel.ExistTeaching && Panel.BtnClickCD<=0;

    private static IEnumerator Capture(string name)
    {
        var directory=Environment.GetEnvironmentVariable("THOIFNET_COMPASS_SCREENSHOTS");
        if(directory==null) yield break;
        yield return new WaitForSecondsRealtime(.45f);
        yield return new WaitForEndOfFrame();
        var image=ScreenCapture.CaptureScreenshotAsTexture();
        try { File.WriteAllBytes(Path.Combine(directory,name+".png"),image.EncodeToPNG()); }
        finally { UnityEngine.Object.Destroy(image); }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        int me=room.Host?1:2;
        if(room.Host)
        {
            yield return Wait("hero entry ready",()=>room.CanBeginHero);
            room.BeginHero();
        }
        yield return Wait("actors",()=>CoopSession.HeroInFlow is {CampEntered:true} run && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && ModalClear &&
            (room.Host ? room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready &&
                !CameraFollow.Instance.Performance && !HeroModePerformance.Performance
                : !run.FixedView.CampCameraLocked && room.Prediction.Ready));
        var hero=CoopSession.RequireHeroFlow();
        var camp=hero.Camp;
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        var npc=manager._interactableObjectDict[CampCompass.Id];
        var position=npc.transform.position;
        Check(CampCompass.FirstCamp(hero) && npc.InitFinish && (int)npc.enumInteractableObject==CampCompass.NativeId &&
            npc.name=="4900" && UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None)
                .Count(n=>CampCompass.IsLocal(n) || (int)n.enumInteractableObject==CampCompass.NativeId)==1,
            "M01 one local compass in first A999");
        var coords=position.ToString("R",CultureInfo.InvariantCulture);
        Plugin.Log.LogInfo($"HERO compass P{me} position={coords}, walls={HeroCamp.Walls}");
        Check(position==new Vector3(4,-.335f,0) && position.x+npc.InteractableRangeRadius<HeroCamp.Walls.w,
            "M02 position (4, -0.335, 0) inside right wall");
        if(room.Host)
        {
            foreach(int id in new[]{4003,3000,3001,3002})
                if(manager._interactableObjectDict.TryGetValue(id,out var other))
                    Check(Mathf.Abs(other.transform.position.x-position.x)>npc.InteractableRangeRadius+other.InteractableRangeRadius,
                        $"M02 compass range clears {id}");
            HeroPlaytestTest.At(ActorContexts.Actors[0],position+Vector3.left*1.25f);
            HeroPlaytestTest.At(ActorContexts.Actors[1],position+Vector3.right*1.25f);
            Check(HeroCamp.Target(ActorContexts.Actors[0])==npc,"M01 existing HeroCamp.Target selects 4900");
            Mark("compass-positioned");
        }
        yield return Wait("compass native hints",()=>Seen("compass-positioned") &&
            (room.Host?camp.HostCompassHint:camp.GuestOutline==CampCompass.Id) && Panel.NPCTip.activeInHierarchy &&
            Panel.NpcTip.text==CoopText.Get("compass.hint"),20);
        if(room.Host)
        {
            yield return new WaitForSecondsRealtime(1.2f);
            yield return Capture("01-a999-compass");
        }
        Mark("compass-ready-"+me);
        yield return Wait("both compass targets",()=>Seen("compass-ready-"+(3-me)));

        if(room.Host)
        {
            // Exercise the native host interaction event before allowing the guest's competing input through.
            AccessTools.Method(typeof(IntermissionManager),"OnInteractInput").Invoke(manager,null);
            Check(camp.CompassPending && camp.Waiting==1,"M04 host request reaches room arbitration");
            Mark("compass-race-start");
        }
        else
        {
            yield return Wait("race starts",()=>Seen("compass-race-start"));
            room.Send(Message.CompassInvite,w=>{w.Put(room.Epoch);w.Put(camp.Visit);w.Put(camp.Cycle);w.Put(99u);w.Put((byte)2);});
            Mark("compass-race-guest");
        }
        yield return Wait("M04 one winning invite",()=>camp.CompassPending && camp.Waiting==1 && Seen("compass-race-guest"));
        Check(camp.Blocks(me),"M04 winning invite blocks both participants locally");
        if(room.Host) yield return Capture("02-p1-waiting");
        else
        {
            yield return Wait("guest sees native confirmation",()=>Panel.Comfirm.activeInHierarchy);
            Check(Panel.ComfirmTip.text=="P1邀请你进行合作boss战","guest sees the short P1 invitation");
            var x=room.World.CampViewer.x;
            HeroCampTest.Input=new GameInput {Left=1};
            yield return Capture("03-p2-confirmation");
            yield return new WaitForSecondsRealtime(.4f);
            HeroCampTest.Input=default;
            Check(Mathf.Abs(room.World.CampViewer.x-x)<.05f,"confirmation freezes guest movement input");
            Mark("compass-confirm-shot");
        }
        Mark("compass-race-"+me);
        yield return Wait("both observed one winner",()=>Seen("compass-race-"+(3-me)) && Seen("compass-confirm-shot"));
        if(!room.Host) Panel.ComfirmNoBtn.onClick.Invoke();
        yield return Wait("M06 refusal returned",()=>!camp.CompassPending && camp.Waiting==0 &&
            (!room.Host || Panel.ExistFrame && Panel.TipFrameGo.activeInHierarchy && Panel.TipFrameText.text==CoopText.Get("compass.declined")));
        Check(!camp.Blocks(me),"M06 refusal unlocks movement");
        yield return Wait("notice closed",()=>ModalClear);

        if(room.Host)
        {
            var lift=manager._interactableObjectDict[4003];
            HeroPlaytestTest.At(ActorContexts.Actors[0],lift.transform.position);
            camp.Local(CampAction.Wait);
            Check(camp.Waiting==1,"M05 elevator readiness acquired first");
        }
        yield return Wait("lift remains prepared",()=>camp.Waiting==1);
        if(!room.Host) camp.Local(CampAction.CompassInvite);
        yield return Wait("M05 invitation rejected during readiness",()=>room.Host?Seen("compass-lift-blocked"):
            Panel.ExistFrame && Panel.TipFrameGo.activeInHierarchy && Panel.TipFrameText.text==CoopText.Get("compass.busy"));
        Check(!camp.CompassPending && camp.Waiting==1,"M05 elevator readiness preserved");
        if(!room.Host) Mark("compass-lift-blocked");
        if(room.Host)
        {
            camp.Local(CampAction.Cancel);
            HeroPlaytestTest.At(ActorContexts.Actors[0],manager._interactableObjectDict[3000].transform.position);
            hero.Personal(1).局外商店教学=true;
            hero.Trade.Request(TradeOp.Open,3000);
            Check(hero.Trade.LocalPage==TradePage.Outer,"merchant acquired the camp interaction first");
            Mark("compass-shop-open");
        }
        yield return Wait("merchant acquired",()=>Seen("compass-shop-open") && camp.Waiting==0 && ModalClear);
        if(!room.Host)
        {
            camp.Local(CampAction.CompassInvite);
            yield return Wait("merchant blocks invitation",()=>Panel.ExistFrame && Panel.TipFrameGo.activeInHierarchy &&
                Panel.TipFrameText.text==CoopText.Get("compass.busy"));
            Mark("compass-shop-blocked");
        }
        else
        {
            yield return Wait("merchant blocks invitation",()=>Seen("compass-shop-blocked"));
            Check(hero.Trade.LocalPage==TradePage.Outer && !camp.CompassPending,"merchant remains usable after conflicting invite");
            yield return Wait("native shop can close",()=>ModalClear && !ShopOut.Instance.CantOprate);
            ShopOut.Instance.Hide();
            yield return Wait("native shop closed",()=>hero.Trade.LocalPage==TradePage.None && !ShopOut.Instance.gameObject.activeInHierarchy);
            HeroPlaytestTest.At(ActorContexts.Actors[0],position+Vector3.left*1.25f);
        }
        yield return Wait("ready for guest invitation",()=>ModalClear && hero.Trade.LocalPage==TradePage.None);

        int accepted=0;
        camp.CompassAccepted+=from=>{
            Check(camp.Phase==CampPhase.Compass && from==2,"accept callback runs in Compass for guest invitation");
            accepted++;
        };
        foreach(var scenario in new[]{"withdraw","timeout","range","interrupted","accept"})
        {
            Mark($"compass-{scenario}-ready-{me}");
            yield return Wait(scenario+" starts",()=>Seen($"compass-{scenario}-ready-{3-me}"));
            if(!room.Host) camp.Local(CampAction.CompassInvite);
            yield return Wait(scenario+" pending",()=>camp.CompassPending && camp.Waiting==2 &&
                (!room.Host || Panel.Comfirm.activeInHierarchy));
            if(room.Host) Check(Panel.ComfirmTip.text=="P2邀请你进行合作boss战","host sees the short P2 invitation");
            float start=Time.realtimeSinceStartup;
            Mark($"compass-{scenario}-shown-{me}");
            yield return Wait(scenario+" shown on both",()=>Seen($"compass-{scenario}-shown-{3-me}"));
            if(room.Host)
            {
                // A shop/bag request arriving after the invitation cannot displace it.
                hero.Trade.Request(TradeOp.Bag);
                Check(camp.Bags==0 && hero.Trade.BusyMask==0,"pending compass rejects bag open");
                if(scenario=="range")
                {
                    HeroPlaytestTest.At(ActorContexts.Actors[0],manager._interactableObjectDict[4003].transform.position);
                    camp.Local(CampAction.Wait);
                    Check(camp.Waiting==2,"M05 elevator request cannot replace the pending invite");
                }
                if(scenario=="interrupted")
                    using(ActorContexts.Actors[0].Enter()) Player.StateDic[State.Static].OnEnter();
                if(scenario=="accept")
                {
                    yield return Wait("native yes button ready",()=>Panel.BtnClickCD<99999f);
                    Panel.ComfrimYesBtn.onClick.Invoke();
                }
            }
            else if(scenario=="withdraw")
            {
                InputMgr.m_Focus=true;
                InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState(Key.Escape));
                yield return null;
                InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState());
            }
            string? notice=scenario switch
            {
                "withdraw" when room.Host => "compass.withdrawn",
                "timeout" => "compass.timeout",
                "range" => "compass.range",
                "interrupted" => "compass.interrupted",
                _ => null
            };
            if(scenario=="accept")
            {
                yield return Wait("accepted expedition overlay",()=>EncounterUI.Instance?.Built==true && hero.Suspended);
                var labels=EncounterUI.Instance!.GetComponentsInChildren<TransText>();
                var full=labels.Single(label=>label.text=="整场战斗");
                var stage=full.rectTransform.parent.parent.GetChild(1).GetComponentInChildren<TransText>();
                yield return Wait("native stage text loaded",()=>stage.text.Length>0);
                var outline=stage.GetComponent<Outline>();
                Check(full.font==stage.font && full.fontSize==stage.fontSize &&
                    Mathf.Approximately(full.rectTransform.lossyScale.x,stage.rectTransform.lossyScale.x) &&
                    full.material==stage.material && full.GetComponent<Outline>().effectColor==outline.effectColor &&
                    full.GetComponent<Outline>().effectDistance==outline.effectDistance,
                    "full battle uses the native stage text style");
                Check(!labels.Any(label=>label.name=="CoopStatus"),"compass has no edge status text");
                if(room.Host) yield return Capture("01-full-battle-font");
                Mark($"compass-accepted-{me}");
                yield return Wait("both accepted",()=>Seen($"compass-accepted-{3-me}"));
                if(room.Host) room.RequestCampReturn();
            }
            yield return Wait(scenario+" result",()=>!camp.CompassPending && camp.Waiting==0 && camp.Phase==CampPhase.Free &&
                (notice==null || Panel.ExistFrame && Panel.TipFrameGo.activeInHierarchy && Panel.TipFrameText.text==CoopText.Get(notice)),23);
            Check(!camp.Blocks(me) && !Panel.Comfirm.activeInHierarchy && Time.timeScale>0,scenario+" restores control");
            if(scenario=="timeout") Check(Time.realtimeSinceStartup-start is >=13f and <19f,"M07 fifteen-second real-time timeout");
            if(scenario=="range" && room.Host) HeroPlaytestTest.At(ActorContexts.Actors[0],position+Vector3.left*1.25f);
            if(scenario=="interrupted" && room.Host)
                using(ActorContexts.Actors[0].Enter()) Player.StateDic[State.Normal].OnEnter();
            if(scenario=="withdraw") Check(!PausePanel.Instance.gameObject.activeInHierarchy,"M08 cancel key withdraws without pausing");
            if(scenario=="range") Check(accepted==0,"M09 leaving recipient range cancels invitation");
            if(scenario=="accept") Check(accepted==1 && hero.CampEntered && hero.Level==-1,"accept stays in playable first camp");
            yield return Wait(scenario+" notice closed",()=>ModalClear);
        }

        if(room.Host)
        {
            foreach(var actor in ActorContexts.Actors)
                HeroPlaytestTest.At(actor,manager._interactableObjectDict[4003].transform.position);
            Mark("compass-lift");
        }
        yield return Wait("at elevator",()=>Seen("compass-lift"));
        camp.Local(CampAction.Wait);
        yield return Wait("normal elevator selection",()=>camp.Selecting && (!room.Host ||
            !LevelSelected.Instance.HideDuration && !LevelSelected.Instance.CantOprate && ModalClear));
        if(room.Host)
        {
            LevelSelected.Instance.Depart();
            if(Panel.ExistFrame && camp.Selecting) Panel.ComfirmNoBtn.onClick.Invoke();
        }
        yield return Wait("first battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0);
        if(room.Host) yield return HeroPlaytestTest.WinBattle(hero);
        yield return Wait("first victory",()=>camp.Phase==CampPhase.Rewards);
        yield return Wait("reward summary can close",()=>JieSuan_Temp.Instance.gameObject.activeInHierarchy && !JieSuan_Temp.Instance.CantOprate);
        JieSuan_Temp.Instance.Close(1);
        hero.Rewards.Local(-1);
        yield return Wait("actors",()=>hero.Level==-1 && hero.CampEntered && camp.Visit==2 && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && (room.Host?room.RemoteReady &&
                !HeroModePerformance.Performance && !Player.IsPerformancing && Player.CurrentState.State==State.Normal:
                !hero.FixedView.CampCameraLocked));
        yield return HeroPlaytestTest.CloseTutorials("second camp tutorial dismissed");
        Check(!CampCompass.Find() && !UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None)
            .Any(CampCompass.IsLocal), "M03 compass absent from native second camp");
        yield return EditSecondCampEquipment(room,hero,me);
        Mark("compass-complete-"+me);
        yield return Wait("actors",()=>Seen("compass-complete-"+(3-me)));
        if(room.Host) Plugin.Instance.LeaveRoom();
        yield return Wait("clean room exit",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
        Plugin.Log.LogInfo("HERO CAMP PASS Compass M01-M09 + accept");
        Application.Quit();
    }

    private static IEnumerator EditSecondCampEquipment(NetworkSession room,HeroRun hero,int me)
    {
        var pause=PausePanel.Instance;
        Mark("camp2-equipment-ready-"+me);
        yield return Wait("both players can open the second camp bag",()=>Seen("camp2-equipment-ready-"+(3-me)));
        if(room.Host)
        {
            yield return Wait("camp pause cooldown",()=>Panel.CantOpenOther<=0);
            pause.Show();
        }
        yield return Wait("second camp native pause",()=>Plugin.Instance.Paused && pause.m_PageIndex==1 &&
            ModalClear && !UIMgr.NeedReturn(pause.gameObject),12);
        pause.OpenFukaDaoJuPage(0);
        var bag=EquipPanel.Instance;
        yield return Wait("second camp equipment interactive",()=>hero.Trade.LocalPage==TradePage.Bag &&
            !hero.Trade.Awaiting && bag.gameObject.activeInHierarchy && !bag.CantOprate,12);
        Check(!bag.CantChange && ModalClear,"second camp equipment is editable while paused");
        var slot=bag.GetComponentsInChildren<SlotItemL>().First(row=>row.Index<2 && row.Prop.ID>0);
        int index=slot.Index, id=slot.Prop.ID, uid=slot.Prop.UniqueID;
        bag.CurTool=slot.GetComponent<SelectedTool>();
        InputMgr.NorthD?.Invoke(1);
        yield return Wait("native spell slot cleared",()=>(!hero.Trade.Awaiting && slot.Prop.ID==-1) || Panel.ExistFrame);
        Check(ModalClear && slot.Prop.ID==-1,"camp 2 native unequip succeeds without combat alert");
        var card=bag.GetComponentsInChildren<SlotItem>().First(row=>row.Prop.ID==id && row.Prop.UniqueID==uid);
        if(room.Host)
            ExecuteEvents.Execute(card.gameObject,new PointerEventData(EventSystem.current) {button=PointerEventData.InputButton.Left},
                ExecuteEvents.pointerClickHandler);
        else
        {
            bag.CurTool=card.GetComponent<SelectedTool>();
            InputMgr.SouthD?.Invoke(1);
        }
        yield return Wait("native spell slot updated",()=>(!hero.Trade.Awaiting && slot.Prop.ID==id) || Panel.ExistFrame);
        Check(ModalClear && slot.Prop.ID==id,"camp 2 native equip succeeds without combat alert");
        Mark("camp2-equipped-"+me);
        yield return Wait("both second camp edits acknowledged",()=>Seen("camp2-equipped-"+(3-me)));
        if(room.Host) yield return Capture("03-camp2-equip-ok");
        hero.Trade.Request(TradeOp.Close);
        yield return Wait("second camp equipment closes",()=>hero.Trade.LocalPage==TradePage.None &&
            !bag.gameObject.activeInHierarchy);
    }
}
#endif
