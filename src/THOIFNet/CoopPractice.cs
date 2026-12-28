using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

[HarmonyPatch]
internal static class CoopPractice
{
    internal static bool Active=>CoopSession.Mode==CoopMode.BossBattle && CoopSession.Hero is {Suspended:true};

    // The native delayed visibility check would hide the paper 100 ms later
    // when the whole fight is advancing through its stages.
    [HarmonyPrefix,HarmonyPatch(typeof(PracticeMode),nameof(PracticeMode.De))]
    private static bool ShowPaper(PracticeMode __instance)
    {
        // StartPrucedure instantiates the pause prefab to read its brightness range.
        // OnEnable already hid the paper. The delayed check would construct the
        // entire compass just to ask whether it is visible.
        if(!__instance.GetComponentInParent<PausePanel>()) return true;
        if(!PausePanel.m_Instance || CoopSession.InHeroFlow) return false;
        if(!Active) return true;
        __instance.transform.GetChild(0).gameObject.SetActive(true);
        return false;
    }

    [HarmonyPostfix,HarmonyPatch(typeof(PausePanel),"DelayShow")]
    private static void Shown(PausePanel __instance)
    {
        if(!Active || !__instance.gameObject.activeInHierarchy) return;
        __instance.结束按钮.SetActive(false);
        __instance.Page1Btns[3].Type=1;
        // DelayShow freezes the clock after populating the buttons. Start the
        // native scroll tweens now, so they use unscaled time from the first frame.
        __instance.Page1.Selected(__instance.PracticePageLIndex,0,.001f);
        __instance.Page2.Selected(__instance.PracticePageRIndex,0,.001f);
    }

    // The temporary Boss save has no unlock progress. Keep the native buttons and
    // scroll views, but populate both lists from the same catalogue as the camp.
    [HarmonyPrefix,HarmonyPatch(typeof(PausePanel),nameof(PausePanel.InitPracticePage))]
    private static bool Init(PausePanel __instance)
    {
        // The pilot owns one fixed stage. The temporary Save2 has no solo unlock table.
        if(CoopSession.Movement)
        {
            __instance.PracticePageAnim.gameObject.SetActive(false);
            return false;
        }
        if(!Active) return true;
        var panel=__instance;
        var room=NetworkSession.Instance!;
        room.Preview=room.Lobby.Encounter;
        panel.X1=0;
        panel.Group=null;
        panel.m_TempCur=null;
        panel.PracticePageAnim.gameObject.SetActive(true);
        NativeLobbyPage.Clear(panel.Parent1);
        var bosses=EncounterCatalog.Bosses;
        panel.Btns2=new PracticeButton[bosses.Length];
        for(int i=0;i<bosses.Length;i++)
        {
            var row=Object.Instantiate(panel.Prefab1,panel.Parent1);
            row.name=i+"-"+bosses[i].Group.id;
            row.GetComponentInChildren<TransText>().UpdateTrans(bosses[i].Group.name);
            panel.Btns2[i]=row.GetComponent<PracticeButton>();
        }
        Refresh(panel,room.Preview);
        panel.X=1;
        return false;
    }

    internal static void Refresh(PausePanel panel,EncounterSelection value)
    {
        var definition=EncounterCatalog.Definition(value);
        var mode=definition.Mode(value.Challenge);
        if(panel.m_TempCur!=mode)
        {
            panel.m_TempCur=mode;
            panel.Name.UpdateTrans(definition.Group.name);
            NativeLobbyPage.Clear(panel.Parent);
            panel.StageIds=new List<int>{-1};
            panel.Btns1=new PracticeButton[mode.stageNames.Count+1];
            for(int i=0;i<panel.Btns1.Length;i++)
            {
                var row=Object.Instantiate(panel.Prefab,panel.Parent);
                row.name=i.ToString();
                var label=row.GetComponentInChildren<TransText>();
                var number=row.transform.Find("序号背景");
                if(i==0)
                {
                    label.transId=0;
                    label.UpdateTrans(Array.Empty<TransContent>());
                    label.text="整场战斗";
                    number.gameObject.SetActive(false);
                }
                else
                {
                    label.UpdateTrans(mode.stageNames[i-1]);
                    number.Find("数字").GetComponent<TransText>().text=i.ToString();
                    panel.StageIds.Add(mode.stageIndex[i-1]);
                }
                panel.Btns1[i]=row.GetComponent<PracticeButton>();
            }
        }
        panel.PracticePageLIndex=panel.StageIds.IndexOf(value.Stage);
        panel.PracticePageRIndex=Array.IndexOf(EncounterCatalog.Bosses,definition);
        // ShowPracticePageTwo indexes the visible list by this one-based position.
        panel.m_TempGroupIndex=panel.PracticePageRIndex+1;
        panel.m_TempChallenge=value.Challenge;
        panel.ChallengeMode.SetIsOnWithoutNotify(value.Challenge);
        panel.ChallengeMode.interactable=CoopSession.Host && definition.Hard!=null;
        panel.ChallengeMode1.color=panel.ChallengeMode.interactable?Color.white:panel.Grey;
        Select(panel.Btns1,panel.PracticePageLIndex,panel.Page1);
        Select(panel.Btns2,panel.PracticePageRIndex,panel.Page2);
    }

    private static void Select(PracticeButton[] buttons,int index,SoraViewScoree page)
    {
        for(int i=0;i<buttons.Length;i++)
        {
            buttons[i].Selected=i==index;
            buttons[i].Bg.SetActive(i==index);
        }
        if(Time.timeScale==0) page.Selected(index,0,.001f);
    }

    [HarmonyPrefix,HarmonyPatch(typeof(PausePanel),nameof(PausePanel.Click),new[]{typeof(string),typeof(bool),typeof(PracticeButton)})]
    private static bool Choose(PausePanel __instance,bool L,PracticeButton button)
    {
        if(!Active) return true;
        if(!button || __instance!=PausePanel.m_Instance || NetworkSession.Instance is not {Host:true,PracticePaused:true,Editing:false} room) return false;
        // Switching boss or difficulty replaces the stage buttons immediately.
        // A click from the old list must not index the new list with -1.
        int index=Array.IndexOf(L?__instance.Btns1:__instance.Btns2,button);
        if(index<0) return false;
        var current=room.Preview;
        __instance.X1=L?0:1;
        if(L)
        {
            var stage=__instance.StageIds[index];
            room.PreviewEncounter(new EncounterSelection(current.Boss,current.Challenge,stage));
        }
        else
        {
            var boss=EncounterCatalog.Bosses[index];
            if(boss.Boss.id!=current.Boss)
                room.PreviewEncounter(new EncounterSelection(boss.Boss.id,current.Challenge && boss.Hard!=null));
        }
        return false;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(PausePanel),nameof(PausePanel.Challenge))]
    private static bool Challenge(PausePanel __instance)
    {
        if(!Active) return true;
        if(__instance!=PausePanel.m_Instance || NetworkSession.Instance is not {Host:true,PracticePaused:true,Editing:false} room) return false;
        room.PreviewEncounter(new EncounterSelection(room.Preview.Boss,__instance.ChallengeMode.isOn));
        return false;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(PausePanel),nameof(PausePanel.StartPractice))]
    private static bool Start()
    {
        if(!Active) return true;
        NetworkSession.Instance?.StartPractice();
        return false;
    }

    [HarmonyPrefix,HarmonyPatch(typeof(PausePanel),nameof(PausePanel.OpenFukaDaoJuPage))]
    private static bool Equipment(PausePanel __instance)
    {
        if(!Active) return true;
        if(__instance.m_PageIndex==1 && !UIMgr.NeedReturn(__instance.gameObject))
            NetworkSession.Instance?.OpenBattleBook();
        return false;
    }

    [HarmonyPatch]
    private static class ReadOnlyGuest
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PracticeButton),nameof(PracticeButton.Enter));
            yield return AccessTools.Method(typeof(PracticeButton),nameof(PracticeButton.Click));
        }
        private static bool Prefix(PracticeButton __instance)=>!Active || __instance && (__instance.C || CoopSession.Host);
    }

    // Only the pause controller treats a whole encounter as practice. Changing
    // GameManager.PracticeMode itself would stop the battle after the first stage.
    [HarmonyPatch]
    private static class Controller
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach(var name in new[]{"XDown","MoveH","MoveVWithFeedback"})
                yield return AccessTools.Method(typeof(PausePanel),name);
        }

        private static bool CanSelect(GameManager game)=>Active?CoopSession.Host:game.PracticeMode;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var flag=AccessTools.Field(typeof(GameManager),nameof(GameManager.PracticeMode));
            foreach(var instruction in instructions)
            {
                if(instruction.LoadsField(flag))
                {
                    instruction.opcode=OpCodes.Call;
                    instruction.operand=AccessTools.Method(typeof(Controller),nameof(CanSelect));
                }
                yield return instruction;
            }
        }
    }
}
