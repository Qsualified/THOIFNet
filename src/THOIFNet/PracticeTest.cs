#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using System.IO;
using System.Linq;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class PracticeTest
{
    // The two scripted windows cannot both own OS focus. Keep all native
    // pause input gates except the focus check for this isolated scenario.
    [HarmonyPatch(typeof(UIMgr),nameof(UIMgr.NeedReturn))]
    private static class ScriptedPauseInput
    {
        private static bool Prepare()=>Plugin.Isolated && (CoopLobbyTest.Enabled ||
            Environment.GetEnvironmentVariable("THOIFNET_EXPEDITION_SCENARIO")=="practice-return");

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var focus=AccessTools.PropertyGetter(typeof(Application),nameof(Application.isFocused));
            foreach(var instruction in code)
            {
                if(instruction.Calls(focus))
                {
                    instruction.opcode=OpCodes.Ldc_I4_1;
                    instruction.operand=null;
                }
                yield return instruction;
            }
        }
    }

    private static IEnumerator Both(NetworkSession room,string key)
    {
        Mark(key+room.Host);
        yield return Wait(key,()=>Seen(key+!room.Host));
    }

    private static IEnumerator Capture(string name)
    {
        yield return new WaitForSecondsRealtime(.45f);
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,name+".png"));
        yield return new WaitForEndOfFrame();
    }

    private static IEnumerator Pause(NetworkSession room,string key)
    {
        var panel=PausePanel.Instance;
        if(room.Host) CoopPausePanel.Open(panel,null);
        yield return Wait("native practice "+key,()=>room.PracticePaused && panel.gameObject.activeInHierarchy &&
            !panel.ShowDuration && !UIMgr.NeedReturn(panel.gameObject) && DynamicPanel.Instance.BtnClickCD<=0);
        yield return Capture(key);
        Check(panel.Btns1.Length>1 && panel.Btns1[0].gameObject.activeInHierarchy && panel.StageIds[0]==-1 && panel.Btns2.Length==EncounterCatalog.Bosses.Length &&
            panel.背包.activeInHierarchy && panel.Depart.raycastTarget==room.Host && room.Preview.Equals(room.Lobby.Encounter),
            "practice panel and permissions "+key);
        yield return Both(room,key);
    }

    private static IEnumerator Combat(NetworkSession room,uint epoch)
    {
        yield return Wait("both ready for new practice",()=>room.Epoch==epoch+1 && room.InBattle && !CoopSession.Starting &&
            RoundPresentation.Phase==RoundDisplay.Combat && !LoadingPanel.Instance.gameObject.activeInHierarchy &&
            (room.Host?room.RemoteReady && CoopSession.NativeBattleControlsOpen:room.World.Hud.Ready && room.World.Hud.BossMax>0));
        if(room.Host)
            foreach(var actor in ActorContexts.Actors)
                using(actor.Enter()) actor.Player.InvincibleTime=99999;
        yield return Both(room,"practice-combat-"+room.Epoch);
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        var panel=PausePanel.Instance;
        var prompt=DynamicPanel.Instance;
        var start=room.Lobby.Encounter;
        yield return Pause(room,"whole");
        panel.ShowPracticePageTwo();
        yield return Both(room,"expanded");
        if(!room.Host)
        {
            panel.Btns1[1].Click();
            Check(!panel.Btns1[1].Selected,"guest cannot change preview");
        }
        yield return Both(room,"guest-preview");
        if(room.Host)
        {
            panel.Btns2[1].Click();
            panel.ChallengeMode.isOn=true;
            panel.X=0;
            panel.X1=0;
            InputMgr.VAction.Invoke(-1);
        }
        yield return Wait("challenge stage preview",()=>room.Preview.Challenge && room.Preview.Stage>=0);
        Check(room.Lobby.Encounter.Equals(start) && panel.Btns1[1].Selected && panel.Btns2[1].Selected,"preview keeps current battle");
        yield return Capture("challenge");
        var epoch=room.Epoch;
        for(int pass=0;pass<4;pass++)
        {
            var before=room.Lobby.Choices.ToArray();
            yield return Both(room,"ready-for-book-"+pass);
            if(room.Host==(pass%2==0))
            {
                if(pass==0) InputMgr.RBD.Invoke(1);
                else panel.OpenFukaDaoJuPage(1);
            }
            yield return Wait("both editing "+pass,()=>room.Editing && EquipmentUI.Instance is {Built:true},12);
            var page=EquipmentUI.Instance!;
            bool modify=pass==3 || pass==1 && room.Host || pass==2 && !room.Host;
            if(modify) page.TestSelect(0,room.Lobby.LocalChoice.Weapon==118?103:118);
            Check(modify!=before[room.Lobby.Local].SameEquipment(room.Lobby.LocalChoice) &&
                before.SequenceEqual(room.Lobby.Choices) && Time.timeScale==0,"independent draft "+pass);
            if(pass==3) yield return Capture("editing");
            yield return Both(room,"draft-"+pass);
            NativeLobbyPage.Field<NativeLobbyClick>(page,"confirmButton").Activate();
            if(room.Host && pass!=0)
            {
                yield return Wait("host decides "+pass,()=>prompt.Comfirm.activeInHierarchy && prompt.BtnClickCD<99999f);
                if(pass==3) yield return Capture("apply");
                if(pass==3) prompt.ComfrimYesBtn.onClick.Invoke();
                else prompt.ComfirmNoBtn.onClick.Invoke();
            }
            if(pass!=3)
            {
                yield return Wait("back to pause "+pass,()=>!room.Editing && panel.gameObject.activeInHierarchy &&
                    !UIMgr.NeedReturn(panel.gameObject) && !prompt.ExistFrame && prompt.BtnClickCD<=0,15);
                yield return Capture("back-"+pass);
                Check(room.Epoch==epoch && room.PracticePaused && before.SequenceEqual(room.Lobby.Choices) && Time.timeScale==0,
                    "unchanged or discarded draft "+pass);
            }
            else
            {
                yield return Combat(room,epoch);
                Check(start.Equals(room.Lobby.Encounter) && before.Zip(room.Lobby.Choices,(a,b)=>!a.SameEquipment(b)).All(changed=>changed),
                    "host applied both drafts to original encounter");
            }
        }
        var equipped=room.Lobby.Choices.ToArray();
        yield return Pause(room,"restarted");
        if(room.Host)
        {
            panel.ShowPracticePageTwo();
            panel.Btns2[Array.FindIndex(EncounterCatalog.Bosses,d=>d.Boss.id==6)].Click();
            panel.Btns1.Last().Click();
        }
        yield return Wait("Aya stage preview",()=>room.Preview.Boss==6 && room.Preview.Stage>=0);
        yield return Capture("aya-selection");
        yield return Both(room,"ready-to-launch");
        epoch=room.Epoch;
        if(room.Host) InputMgr.WestD.Invoke(1);
        yield return Combat(room,epoch);
        Check(room.Lobby.Encounter.Boss==6 && room.Lobby.Encounter.Stage>=0 &&
            equipped.Zip(room.Lobby.Choices,(a,b)=>a.SameEquipment(b)).All(same=>same),"stage starts with both loadouts");

        for(int i=0;i<2;i++)
        {
            yield return Wait("moving smoke "+i,()=>MovingSmoke().Length>=4,25);
            yield return new WaitForSecondsRealtime(2f);
            yield return Capture("wind-"+i);
            yield return Both(room,"wind-visible-"+i);
            if(i==1)
            {
                yield return new WaitForSecondsRealtime(6f);
                yield return Capture("repeated-wind");
                yield return Both(room,"later-smoke");
            }
            if(i==0)
            {
                yield return Pause(room,"paused-wind");
                var paused=MovingSmoke();
                Check(paused.Length>0,"smoke visible in pause");
                var particleTime=paused[0].time;
                yield return new WaitForSecondsRealtime(.35f);
                Check(paused[0].time==particleTime,"paused smoke clock");
                panel.Btns1[0].Click();
                yield return Wait("whole battle preview from stage",()=>room.Preview.Stage==-1);
                yield return Both(room,"whole-preview");
                if(room.Host) panel.Page1Btns[0].OnClick();
                yield return Wait("resume",()=>!Plugin.Instance.Paused && !panel.gameObject.activeInHierarchy);
                yield return Capture("resumed-wind");
                yield return Both(room,"resumed-wind");
            }
            epoch=room.Epoch;
            if(room.Host)
                foreach(var actor in ActorContexts.Actors.ToArray()) CoopSession.Die(actor.Player);
            yield return Wait("wipe visual",()=>GameObject.Find("THOIFNet-Defeat"));
            Check(!prompt.Comfirm.activeInHierarchy,"defeat shown alone");
            yield return new WaitForSecondsRealtime(.62f);
            yield return Capture("defeat-"+i);
            yield return Wait("defeat object removed",()=>!GameObject.Find("THOIFNet-Defeat"));
            if(room.Host)
                yield return Wait("retry after both animations",()=>prompt.Comfirm.activeInHierarchy && prompt.BtnClickCD<99999f);
            yield return Capture("retry-"+i);
            Check(UIMgr.Instance.DefeatMask.gameObject.activeInHierarchy == !room.Host &&
                room.Host == prompt.Comfirm.activeInHierarchy && (room.Host || RoundPresentation.DefeatWait),
                "host owns retry and guest keeps the defeat screen");
            yield return Both(room,"retry-"+i);
            var oldSmoke=MovingSmoke();
            if(room.Host)
            {
                if(i==0) prompt.ComfrimYesBtn.onClick.Invoke();
                else prompt.ComfirmNoBtn.onClick.Invoke();
            }
            if(i==0)
            {
                yield return Combat(room,epoch);
                // The new wind attack can already have started by the first Combat frame.
                Check(oldSmoke.All(p=>!p || !p.gameObject.activeInHierarchy || p.particleCount==0) &&
                    (room.Host || room.World.ReplicaAuditOnlyCurrentEpoch),"retry cleared old smoke");
                Plugin.Log.LogInfo($"PRACTICE retry old emitters={oldSmoke.Length} current={MovingSmoke().Length} epoch={room.Epoch}");
            }
        }
        yield return Wait("cancel reopens compass",()=>CoopSession.CampOverlay && EncounterUI.Instance is {Built:true});
        yield return Both(room,"return-from-wipe");
        if(room.Host)
        {
            room.Lobby.SelectEncounter(new EncounterSelection(2,true));
            room.Lobby.EnterEquipment();
        }
        yield return Wait("new equipment",()=>EquipmentUI.Instance is {Built:true});
        epoch=room.Epoch;
        room.Lobby.ToggleReady();
        yield return Combat(room,epoch);
        Check(room.Lobby.Encounter.Challenge,"challenge battle ready");
        yield return Pause(room,"guest-return");
        if(!room.Host) panel.Page1Btns[3].OnClick();
    }

    internal static IEnumerator ReturnFromSettings(NetworkSession room)
    {
        var epoch=room.Epoch;
        yield return Both(room,"reopened");
        if(room.Host) room.Lobby.EnterEquipment();
        yield return Wait("reopened book",()=>EquipmentUI.Instance is {Built:true});
        room.Lobby.ToggleReady();
        yield return Combat(room,epoch);
        yield return Pause(room,"host-settings");
        if(room.Host)
        {
            var pause=PausePanel.Instance;
            yield return CoopLobbyTest.OpenPauseSettings(pause);
            yield return Capture("return-camp");
            CoopLobbyTest.ClickPauseRow(CoopLobbyTest.PauseSettings(pause).Find("pause.returnCamp"));
        }
        yield return Wait("free camp from settings",()=>CoopSession.InHeroFlow && !CoopSession.Starting &&
            (room.Host?room.RemoteReady:room.Prediction.Ready));
        Check(room.Connected && room.BossHp==Protocol.DefaultBossHp+2 && EncounterUI.Instance==null &&
            CoopSession.Hero!.Camp.Phase==CampPhase.Free && Time.timeScale>0,"settings kept the room and HP");
        yield return Capture("camp-again");
    }

    private static ParticleSystem[] MovingSmoke()=>UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None)
        .Where(p=>p.name=="ef_color_05" && p.transform.parent.name=="移动气流" && p.particleCount>0).ToArray();
}
#endif
