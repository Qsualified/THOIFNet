using System.Collections.Generic;
using System.Reflection.Emit;
using System.Threading.Tasks;
using HarmonyLib;
using Rabi;
using UnityEngine;

namespace THOIFNet;

[HarmonyPatch]
internal static class CampCompass
{
    internal const int Id=4900, NativeId=4, TipId=6587455;
    internal static bool IsLocal(InteractableObject npc) => npc.name=="4900";
    internal static InteractableObject? Find() =>
        BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict.TryGetValue(Id,out var npc)?npc:null;

    internal static bool FirstCamp(HeroRun run) => run.Level==-1 && run.Camp.Visit==1 && run.Shared.Out.Count==0 &&
        UnityEngine.SceneManagement.SceneManager.GetActiveScene().name=="营地";

    [HarmonyPostfix]
    [HarmonyPatch(typeof(IntermissionManager),"PreloadInteractableObject")]
    private static void HostPreload(IntermissionManager __instance,ref Task __result)
    {
        if(CoopSession.Host && CoopSession.CampScene is {Leaving:false} run && FirstCamp(run))
            __result=Create(__instance,run,__result);
    }

    internal static async Task Create(IntermissionManager manager,HeroRun run,Task preload)
    {
        if(!run.RestoringCamp)
        {
            // The host's native preload waits 500 ms after creating the camp
            // director (9999). Read the clipboard during that wait. The guest
            // can overlap it with its own scene preload immediately.
            if(CoopSession.Host)
                while(!preload.IsCompleted && !manager._interactableObjectDict.ContainsKey(9999))
                    await Task.Yield();
            if(!run.Leaving && FirstCamp(run))
                CombatTips.BeginHeroPrefab(UIMgr.Instance.获取挂载点和资源路径(PanelEnum.时空罗盘界面).Path);
        }

        await preload;
        if(run.Leaving || !FirstCamp(run) || manager._interactableObjectDict.ContainsKey(Id)) return;
        await manager.CreateNpc(NativeId);
        var npc=manager._interactableObjectDict[NativeId];
        manager._interactableObjectDict.Remove(NativeId);
        manager._interactableObjectDict.Add(Id,npc);
        npc.name="4900";
        while(!npc.InitFinish) await Task.Yield();
        // A999 has a right wall at x=8 and the interaction radius is 2.
        npc.transform.position=new Vector3(4f,-.335f,0f);
    }

    internal static void Remove()
    {
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        if(!manager._interactableObjectDict.Remove(Id,out var npc)) return;
        BaseSingleTon<InteractStateController>.Instance.Remove(npc);
        Object.Destroy(npc.gameObject);
    }

    // Keep HeroCamp.Target on its normal interaction path while the native
    // selector skips the compass, whose prefab still carries the train enum.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(InteractableObject),nameof(InteractableObject.HaveLogicParams),MethodType.Getter)]
    private static bool Selectable(InteractableObject __instance,ref bool __result)
    {
        if(!IsLocal(__instance)) return true;
        __result=true;
        return false;
    }

    [HarmonyTranspiler]
    [HarmonyPatch(typeof(IntermissionManager),"OnPlayerPositionChanged")]
    private static IEnumerable<CodeInstruction> SkipNativeSelection(IEnumerable<CodeInstruction> code)
    {
        var getter=AccessTools.PropertyGetter(typeof(InteractableObject),nameof(InteractableObject.HaveLogicParams));
        var hideTip=AccessTools.Method(typeof(DynamicPanel),nameof(DynamicPanel.HideNpcTip));
        foreach(var instruction in code)
        {
            if(instruction.Calls(getter))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=AccessTools.Method(typeof(CampCompass),nameof(NativeTarget));
            }
            else if(instruction.Calls(hideTip))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=AccessTools.Method(typeof(CampCompass),nameof(HideNativeHint));
            }
            yield return instruction;
        }
    }

    private static bool NativeTarget(InteractableObject npc) => !IsLocal(npc) && npc.HaveLogicParams;

    private static void HideNativeHint(DynamicPanel panel)
    {
        if(CoopSession.HeroInFlow?.Camp.HostCompassHint!=true) panel.HideNpcTip();
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(InteractableObject),"Update")]
    private static bool SkipNativeUpdate(InteractableObject __instance) => !IsLocal(__instance);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(IntermissionManager),"OnInteractInput")]
    private static bool Use()
    {
        if(CoopSession.CampOverlay) return false;
        if(!CoopSession.Host || CoopSession.HeroInFlow is not {CampEntered:true,Level:-1} run ||
            !run.Camp.FreeToInteract(run,1) || ActorContexts.Primary is not CoopActor first ||
            HeroCamp.Target(first) is not InteractableObject npc || !IsLocal(npc)) return true;
        run.Camp.Local(CampAction.CompassInvite);
        return false;
    }

    internal static void ShowHint()
    {
        var panel=DynamicPanel.Instance;
        panel.ShowNpcTip(TipId);
        panel.NpcTip.text=CoopText.Get("compass.hint");
    }
}
