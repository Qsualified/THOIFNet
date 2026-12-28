using System.Collections.Generic;
using System.Threading.Tasks;
using HarmonyLib;
using Rabi;
using UnityEngine;

namespace THOIFNet;

[HarmonyPatch]
internal static class CampCompass
{
    internal const int Id=4900, NativeId=4, TipId=6587455;
    internal static bool IsLocal(InteractableObject npc) =>
        npc && (int)npc.enumInteractableObject==NativeId && npc.name=="4900";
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
        var scene=run.Scene;
        bool CurrentCamp() => !run.Leaving && (run.RestoringCamp || !Plugin.Instance.LeavingRoom) &&
            run.Scene==scene && CoopSession.CampScene==run && FirstCamp(run);
        if(!run.RestoringCamp)
        {
            // The host's native preload waits 500 ms after creating the camp
            // director (9999). Read the clipboard during that wait. The guest
            // can overlap it with its own scene preload immediately.
            if(CoopSession.Host)
                while(!preload.IsCompleted && CurrentCamp() && !manager._interactableObjectDict.ContainsKey(9999))
                    await Task.Yield();
            if(CurrentCamp())
                CombatTips.BeginHeroPrefab(UIMgr.Instance.获取挂载点和资源路径(PanelEnum.时空罗盘界面).Path);
        }

        await preload;
        if(!CurrentCamp() || Find()) return;
        // CreateNpc writes the train's ID into the shared dictionary after awaiting
        // the asset. Check the scene first and publish only the local compass ID.
        var path=BaseSingleTon<ConfigManager>.Instance.cfgInteractableObject[NativeId].assetPath;
        var asset=await BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<GameObject>(path);
        if(!CurrentCamp() || Find()) return;
        var npc=Object.Instantiate(asset.Result).GetComponent<InteractableObject>();
        npc.name="4900";
        manager._interactableObjectDict[Id]=npc;
        BaseSingleTon<InteractStateController>.Instance.Bind(npc);
        while(!npc.InitFinish)
        {
            await Task.Yield();
            if(!npc || Find()!=npc) return;
            if(!CurrentCamp()) { Remove(); return; }
        }
        // A999 has a right wall at x=8 and the interaction radius is 2.
        npc.transform.position=new Vector3(4f,-.335f,0f);
    }

    internal static void Remove()
    {
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        if(!manager._interactableObjectDict.Remove(Id,out var npc) || !npc) return;
        BaseSingleTon<InteractStateController>.Instance.Remove(npc);
        Object.Destroy(npc.gameObject);
    }

    // In 1.0.99 both OnPlayerPositionChanged and OnInteractInput use
    // FindNearbyInteractable. Only HeroCamp.Target should select the compass.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(InteractableObject),nameof(InteractableObject.HaveLogicParams),MethodType.Getter)]
    private static bool Selectable(InteractableObject __instance,ref bool __result)
    {
        if(!IsLocal(__instance)) return true;
        __result=false;
        return false;
    }

    [HarmonyTranspiler]
    [HarmonyPatch(typeof(IntermissionManager),"OnPlayerPositionChanged")]
    private static IEnumerable<CodeInstruction> SkipNativeSelection(IEnumerable<CodeInstruction> code)
    {
        var hideTip=AccessTools.Method(typeof(DynamicPanel),nameof(DynamicPanel.HideNpcTip));
        return Transpilers.MethodReplacer(code,hideTip,AccessTools.Method(typeof(CampCompass),nameof(HideNativeHint)));
    }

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
