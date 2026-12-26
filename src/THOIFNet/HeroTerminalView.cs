using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;

namespace THOIFNet;

[HarmonyPatch(typeof(JieSuan_Final),nameof(JieSuan_Final.InitItem))]
internal static class HeroTerminalView
{
    private static bool Prefix(JieSuan_Final __instance)
    {
        if(!CoopSession.HeroHooksActive) return true;
        Render(__instance);
        return false;
    }

    private static int HeatBonus()
    {
        var pair=NetworkSession.Instance!.Pair!;
        return pair.Store.Current!.Final!.Basis.Ending?.Bonus(pair.Store.Index(pair.Local)) ?? 0;
    }

    // Reuse the game's row population, localized labels, reward icons and slider.
    // The pair journal already applied the economic and reset portions of InitItem.
    [HarmonyReversePatch]
    internal static void Render(JieSuan_Final instance)
    {
        IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> source)
        {
            var code=source.ToList();
            var panel=typeof(JieSuan_Final);
            int header=code.FindIndex(i=>i.StoresField(AccessTools.Field(panel,"m_Close")));
            int position=code.FindIndex(i=>i.LoadsField(AccessTools.Field(panel,"条目父物体")))-1;
            int defeat=code.FindIndex(i=>i.LoadsField(AccessTools.Field(panel,"失败")));
            int afterTitle=code.FindIndex(defeat,i=>i.Calls(AccessTools.Method(typeof(UnityEngine.GameObject),"SetActive")));
            int items=code.FindIndex(i=>i.LoadsField(AccessTools.Field(panel,"ItemParent")))-1;
            int total=code.FindIndex(i=>i.LoadsField(AccessTools.Field(panel,"TotalCoin")));
            int text=code.FindIndex(total,i=>i.operand is System.Reflection.MethodInfo m && m.Name=="set_text");
            int count=code.FindIndex(i=>i.StoresField(AccessTools.Field(panel,"m_TotalCount")))-3;
            int slider=code.FindIndex(count,i=>i.Calls(AccessTools.PropertySetter(typeof(UnityEngine.UI.Slider),"value")));
            if(!(header<position && position<defeat && afterTitle<items && items<text && text<count && count<slider))
                throw new InvalidOperationException("原生终局页面的显示边界已变化");
            for(int i=0;i<=slider;i++)
            {
                if(i>header && i<position || i>afterTitle && i<items || i>text && i<count) continue;
                if(i>=position && i<defeat && code[i].opcode==OpCodes.Ldc_I4_0 && code[i+1].opcode==OpCodes.Stloc_1)
                    yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroTerminalView),nameof(HeatBonus)));
                else yield return code[i];
            }
            yield return new CodeInstruction(OpCodes.Ret);
        }
        _=Transpiler(null!);
        throw new NotSupportedException("Harmony reverse patch");
    }
}

// RealShow normally puts the live player into Static. The terminal has already
// frozen both owners, and after a double death their movement state is gone.
[HarmonyPatch(typeof(NewPanelBase),nameof(NewPanelBase.RealShow))]
internal static class HeroTerminalPlayer
{
    private static Player? LivePlayer()=>CoopSession.HeroInFlow?.Camp.Phase==CampPhase.Terminal ? null : Player.Instance;
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var player=AccessTools.Field(typeof(Player),nameof(Player.Instance));
        foreach(var op in code)
        {
            if(op.LoadsField(player))
            {
                op.opcode=OpCodes.Call;
                op.operand=AccessTools.Method(typeof(HeroTerminalPlayer),nameof(LivePlayer));
            }
            yield return op;
        }
    }
}

// Again has already consumed the shared special retry when this native alert
// appears. Publish the new count so both screens show the original hotel dialog.
[HarmonyPatch(typeof(DynamicPanel),nameof(DynamicPanel.ShowAlert))]
internal static class HeroHotelNotice
{
    private static void Postfix(DynamicPanel __instance,int __0)
    {
        if(__0==110506 && CoopSession.Host && CoopSession.HeroInFlow is HeroRun run && run.Level==5202 &&
            run.Camp.Phase==CampPhase.Retrying && __instance.Alert.activeInHierarchy) run.Camp.Publish();
    }
}

// Keep the native dialog, but defer all run changes until acceptance. In 1.0.99
// the solo method records the abandoned camp before the user can cancel.
[HarmonyPatch]
internal static class HeroNativeAbandon
{
    private static bool confirming;
    internal static void Cancel()
    {
        if (!confirming) return;
        confirming=false;
        HeroConfirmation.Close();
    }
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(PausePanel),nameof(PausePanel.立即结算1));
        yield return AccessTools.Method(typeof(PausePanel),nameof(PausePanel.立即结算));
    }

    private static bool Prefix(System.Reflection.MethodBase __originalMethod)
    {
        if(CoopSession.HeroInFlow is not HeroRun run) return true;
        if(NetworkSession.Instance is not {Connected:true} room || !Plugin.Instance.Paused ||
            CoopSession.Starting || Plugin.Instance.LeavingRoom || confirming) return false;
        uint epoch=room.Epoch;
        if(__originalMethod.Name==nameof(PausePanel.立即结算))
        {
            DynamicPanel.Instance.CCCCD=0.1f;
            confirming=true;
            HeroConfirmation.Show(110501,accepted=>{
                confirming=false;
                if(accepted) Accept();
            });
        }
        else Accept();
        return false;

        void Accept()
        {
            if(CoopSession.HeroInFlow!=run || run.Leaving || NetworkSession.Instance!=room ||
                !room.Connected || room.Epoch!=epoch || !Plugin.Instance.Paused ||
                CoopSession.Starting || Plugin.Instance.LeavingRoom || run.PairBoundary.P1Submitted) return;
            if(PausePanel.Instance.gameObject.activeInHierarchy) PausePanel.Instance.Hide();
            AudioMgr.PlaySound(EnumBind.PlayerHit);
            run.Endgame.Abandon(run);
        }
    }
}

[HarmonyPatch(typeof(JieSuan_Final),nameof(JieSuan_Final.HideInterval))]
internal static class HeroTerminalClose
{
    private static bool Prefix()
    {
        if(CoopSession.HeroInFlow is not HeroRun run) return true;
        run.Endgame.Dismiss();
        return false;
    }
}
