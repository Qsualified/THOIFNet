using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace THOIFNet;

[HarmonyPatch]
internal static class HeroRouteItems
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var name in new[]{nameof(RoomSelected.GetNewData),nameof(RoomSelected.ShowInterval),nameof(RoomSelected.镶嵌宝石)})
            yield return AccessTools.Method(typeof(RoomSelected),name);
        foreach(var name in new[]{nameof(DataMgr.NextLevel),nameof(DataMgr.Finish)})
            yield return AccessTools.Method(typeof(DataMgr),name);
        foreach(var method in AccessTools.GetDeclaredMethods(typeof(HoreModeSettings)))
            if(method.Name is nameof(HoreModeSettings.GetEventType) or nameof(HoreModeSettings.GetEventType1)) yield return method;
    }
    // Only world selection can see both inventories. Payments and rewards keep using
    // the individual inventory of the actor who interacts with the NPC.
    private static int Held(int item)
    {
        var count=DataMgr.GetItemCount(item);
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run && item is 451 or 452 or 453 or 454)
            return run.Shared.CurKnapsack.Count(p=>p.ID==item)+run.Personal(2).CurKnapsack.Count(p=>p.ID==item);
        return count;
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)=>
        Transpilers.MethodReplacer(instructions,AccessTools.Method(typeof(DataMgr),nameof(DataMgr.GetItemCount),new[]{typeof(int)}),
            AccessTools.Method(typeof(HeroRouteItems),nameof(Held)));
}

// Contract 348 contributes +999 while held. Native CalcTool applies additions,
// overrides and multipliers in order. Each owner's removal edits only its list.
[HarmonyPatch]
internal static class HeroEncounterChance
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertyGetter(typeof(DataMgr),nameof(DataMgr.战斗事件出现概率));
        yield return AccessTools.PropertyGetter(typeof(DataMgr),nameof(DataMgr.有利战斗事件倍率));
        yield return AccessTools.PropertyGetter(typeof(DataMgr),nameof(DataMgr.不利战斗事件倍率));
    }
    private static bool Prefix(MethodBase __originalMethod,ref float __result)
    {
        if(!CoopSession.Host || CoopSession.HeroInFlow is not HeroRun run) return true;
        var host=run.Shared;var guest=run.Personal(2);
        var (baseValue,first,second)=__originalMethod.Name switch {
            "get_"+nameof(DataMgr.有利战斗事件倍率)=>(1f,host.PP13,guest.PP13),
            "get_"+nameof(DataMgr.不利战斗事件倍率)=>(1f,host.PP15,guest.PP15),
            _=>(0f,host.PP16,guest.PP16)
        };
        __result=DataMgr.CalcTool(baseValue,second.Count==0?first:first.Concat(second).ToList());
        return false;
    }
}

[HarmonyPatch]
internal static class HeroSocketConfirmation
{
    private static IEnumerable<MethodBase> TargetMethods()=>AccessTools.GetDeclaredMethods(typeof(RoomSelected))
        .Where(m=>m.Name.StartsWith("<镶嵌宝石>b__",StringComparison.Ordinal) && m.GetParameters().Length==0 &&
            m.GetMethodBody()!=null && m.ReturnType==typeof(void));
    private static void Spend(string events,List<int> tasks,bool queueOnlyWaitForPerformanceAndDialogue)
    {
        if(CoopSession.HeroInFlow is not HeroRun run || events!="【移除道具，454】") {ToolFun.ExecuteEvents(events,tasks,queueOnlyWaitForPerformanceAndDialogue);return;}
        var room=NetworkSession.Instance!;
        // The host supplies the stone when both owners have one.
        var owner=ActorContexts.Actors.First(a=>a.Data.CurKnapsack.Any(p=>p.ID==454));
        using(owner.Enter()) ToolFun.ExecuteEvents(events,tasks,queueOnlyWaitForPerformanceAndDialogue);
        run.GemOwner=owner.Id==1?room.Pair!.Local:room.Pair!.Remote;
    }
    private static void Save(HoreModeSettings settings)
    {
        if(CoopSession.HeroInFlow is HeroRun run)
        {
            var room=NetworkSession.Instance!;
            if(!room.CaptureHero(run,phase:"camp",operation:"socket/"+room.Pair!.Store.Current!.Open!.Run)) return;
            if(run.GemOwner==room.Pair.Remote) run.Trade.Changed(2);
        }
        settings.SaveData();
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> source)=>
        Transpilers.MethodReplacer(Transpilers.MethodReplacer(source,AccessTools.Method(typeof(ToolFun),nameof(ToolFun.ExecuteEvents)),
            AccessTools.Method(typeof(HeroSocketConfirmation),nameof(Spend))),
            AccessTools.Method(typeof(HoreModeSettings),nameof(HoreModeSettings.SaveData)),AccessTools.Method(typeof(HeroSocketConfirmation),nameof(Save)));
}

[HarmonyPatch(typeof(HeroModeEvent8),"AAA")]
internal static class NativeQuizQuestions
{
    // Keep the game's three draws, story gates and fragment-specific third question.
    // The following solo code writes answer links into global configuration rows.
    [HarmonyReversePatch]
    internal static object Draw(HeroModeEvent8 tv,object[] args)
    {
        IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code=instructions.ToList();
            int end=code.FindIndex(c=>c.LoadsConstant(1480901));
            var rows=code.Take(end).Select(c=>c.operand).OfType<FieldInfo>().First(f=>f.FieldType==typeof(List<RowCfgDialogueBubble>));
            var load=code.FindIndex(c=>c.LoadsField(rows));
            foreach(var c in code.Take(end)) yield return c;
            yield return new CodeInstruction(code[load-1].opcode,code[load-1].operand).MoveLabelsFrom(code[end]);
            yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldfld,rows);
            yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ret);
        }
        _=Transpiler(null!);
        throw new NotSupportedException("Harmony reverse patch");
    }
}

[HarmonyPatch(typeof(DialoguePanel),nameof(DialoguePanel.SelectIndex))]
internal static class HeroQuizAnswer
{
    private static bool Prefix(int __0)=>CoopSession.HeroInFlow?.Trade.Answer(__0)!=true;
}

[HarmonyPatch(typeof(RoomSelected),nameof(RoomSelected.ShowInterval))]
internal static class HeroSocketVisibility
{
    private static void Postfix(RoomSelected __instance)
    {
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run && run.Shared.Out.Count<7 &&
            run.Personal(2).m_Knapsack.Contains(454))
            __instance.镶嵌按钮.SetActive(true);
    }
}

[HarmonyPatch(typeof(RoomSelected),nameof(RoomSelected.镶嵌宝石))]
internal static class HeroSocketRequest
{
    private static void Confirm(DynamicPanel panel,int prompt,UnityEngine.Events.UnityAction yes,bool pause,UnityEngine.Events.UnityAction no)
    {
        var run=CoopSession.HeroInFlow;
        if(run==null) {panel.ShowComfirm(prompt,yes,pause,no);return;}
        var camp=run.Camp; var visit=camp.Visit;var cycle=camp.Cycle;
        panel.ShowComfirm(prompt,()=>
        {
        if(CoopSession.HeroInFlow==run && !run.Leaving && !Plugin.Instance.LeavingRoom && camp.Selecting && camp.Visit==visit && camp.Cycle==cycle && run.GemOwner.Length==0)
                yes();
        },pause,no);
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)=>
        Transpilers.MethodReplacer(instructions,AccessTools.Method(typeof(DynamicPanel),nameof(DynamicPanel.ShowComfirm)),
            AccessTools.Method(typeof(HeroSocketRequest),nameof(Confirm)));
}

// Player.Update opens global solo reward pages. In co-op the authority routes
// these two grants to their owner's native page after the camp becomes usable.
[HarmonyPatch(typeof(Player),"Update")]
internal static class HeroPersonalGem
{
    private static bool SoloGrant(bool acquired)=>!CoopSession.HeroHooksActive && acquired;
    private static int FragmentCount(int item)=>item==453 && CoopSession.HeroHooksActive?0:DataMgr.GetItemCount(item);
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var flag=AccessTools.Field(typeof(PlayerData),nameof(PlayerData.得到过宝石));
        var count=AccessTools.Method(typeof(DataMgr),nameof(DataMgr.GetItemCount),new[]{typeof(int)});
        foreach(var instruction in instructions)
        {
            if(instruction.Calls(count)) instruction.operand=AccessTools.Method(typeof(HeroPersonalGem),nameof(FragmentCount));
            yield return instruction;
            if(instruction.LoadsField(flag)) yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,
                AccessTools.Method(typeof(HeroPersonalGem),nameof(SoloGrant)));
        }
    }
}
