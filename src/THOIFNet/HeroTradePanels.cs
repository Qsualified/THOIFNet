using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace THOIFNet;

[HarmonyPatch(typeof(ShopInner),nameof(ShopInner.RenewUI))]
internal static class NativeShopRoll
{
    // Cut immediately before the two drawing loops. All random choices and lock checks above
    // them are the shipped game's code. No hidden shop instance or guest UI is necessary.
    [HarmonyReversePatch]
    internal static void Roll(ShopInner instance,List<RowCfgShopItem> rows,bool dontRe,bool dontRenew)
    {
        IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> source)
        {
            var code=source.ToList();
            int draw=code.FindIndex(i=>i.LoadsField(AccessTools.Field(typeof(ShopInner),nameof(ShopInner.ItemParent))));
            int start=code.FindLastIndex(draw,i=>i.opcode==OpCodes.Ldc_I4_0);
            if(start<0 || !code[start+1].opcode.Name.StartsWith("stloc",StringComparison.Ordinal) || code[start+2].opcode.FlowControl!=FlowControl.Branch)
                throw new InvalidOperationException("原生商店抽样边界已变动");
            foreach(var op in code.Take(start)) yield return op;
            code[start].opcode=OpCodes.Ret;code[start].operand=null;
            yield return code[start];
        }
        _=Transpiler(null!);
        throw new NotSupportedException("Harmony reverse patch");
    }
}

[HarmonyPatch(typeof(ShopInner),nameof(ShopInner.Data),MethodType.Getter)]
internal static class PersonalShopData
{
    private static bool Prefix(ref PlayerData __result)
    {
        if (!CoopSession.HeroHooksActive) return true;
        __result=BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data;
        return false;
    }
}

[HarmonyPatch]
internal static class PersonalShopButtons
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var name in new[]{"Buy","Refresh","Lock1","Lock2","Lock3","Lock1_1","Lock2_1","Lock3_1","OpenBag","OpenMerge"})
            foreach(var method in AccessTools.GetDeclaredMethods(typeof(ShopInner)).Where(m=>m.Name==name)) yield return method;
        foreach(var name in new[]{"Buy","LevelUp","OpenBag"})
            yield return AccessTools.Method(typeof(ShopOut),name);
    }
    private static bool Prefix(MethodBase __originalMethod,object[] __args)
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        var t=run.Trade;
        var page=__originalMethod.DeclaringType==typeof(ShopInner)?TradePage.Inner:TradePage.Outer;
        if (t.Rendering || t.LocalPage!=page) return false;
        string name=__originalMethod.Name;
        if (name.StartsWith("Lock",StringComparison.Ordinal)) t.Request(TradeOp.Lock,name[4]-'1');
        else if (name=="Buy") t.Request(TradeOp.Buy,(int)__args[0]);
        else if (name=="LevelUp") t.Request(TradeOp.Upgrade,(int)__args[0]);
        else if (name=="Refresh") t.Request(TradeOp.Refresh);
        else if (name=="OpenBag") t.Request(TradeOp.Bag);
        else if (name=="OpenMerge" && !ShopInner.Instance.CantOprate &&
            !DynamicPanel.Instance.ExistFrame && !DynamicPanel.Instance.ExistTeaching && !DynamicPanel.Instance.ExistTC)
            t.Request(TradeOp.OpenMerge);
        return false;
    }
}

[HarmonyPatch(typeof(NewPanelBase),nameof(NewPanelBase.Hide))]
internal static class PersonalShopClose
{
    private static bool Prefix(NewPanelBase __instance)
    {
        if (CoopSession.HeroInFlow is not HeroRun run || run.Trade.Rendering) return true;
        var page=__instance is ShopInner?TradePage.Inner:__instance is ShopOut?TradePage.Outer:__instance is EquipPanel?TradePage.Bag:__instance is SpellCardMerge?TradePage.Merge:
            __instance is 香薰界面?TradePage.Aroma:__instance is 契约界面?TradePage.Contract:__instance is SellAndExchangePanel?run.Trade.LocalPage:TradePage.None;
        if (page==TradePage.None || run.Trade.LocalPage!=page) return true;
        if (__instance.gameObject.activeInHierarchy && !__instance.HideDuration && !DynamicPanel.Instance.ExistFrame &&
            !DynamicPanel.Instance.ExistTeaching && !DynamicPanel.Instance.ExistTC)
            run.Trade.Request(page==TradePage.Merge?TradeOp.Back:TradeOp.Close);
        return false;
    }
}

[HarmonyPatch(typeof(PanelBase),nameof(PanelBase.Hide))]
internal static class PersonalOuterBagClose
{
    private static bool Prefix(PanelBase __instance)
    {
        if(__instance is not FuKaDaoJuPanel || CoopSession.HeroInFlow?.Trade is not {LocalPage:TradePage.OuterBag} trade) return true;
        if(__instance.gameObject.activeInHierarchy && !__instance.ShowDuration && !__instance.HideDuration)
            trade.SaveOuterLoadout();
        return false;
    }
}

[HarmonyPatch]
internal static class PersonalSpellMerge
{
    [HarmonyPatch(typeof(SpellCardMerge),nameof(SpellCardMerge.Comfirm)), HarmonyPrefix]
    private static bool Submit(SpellCardMerge __instance)
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        if (run.Trade.LocalPage!=TradePage.Merge || __instance.NeedReturn1() || __instance.已选元素.Count<2) return false;
        var bag=run.Personal(CoopSession.Host?1:2).CurKnapsack;
        run.Trade.Request(TradeOp.MergeCards,cards:__instance.已选元素.Select(tool=>bag.IndexOf(tool.Prop)).ToArray());
        return false;
    }

    [HarmonyPatch(typeof(SpellCardMerge),nameof(SpellCardMerge.InitItem)), HarmonyPrefix]
    private static void ResetTools(SpellCardMerge __instance)
    {
        if (!CoopSession.HeroHooksActive) return;
        foreach(Transform item in __instance.ItemParent) item.gameObject.SetActive(false);
        __instance.Tools.Clear();
        __instance.CurTool=null;
    }

    [HarmonyPatch(typeof(SpellCardMerge),nameof(SpellCardMerge.Click)), HarmonyPrefix]
    private static bool Deselect(SpellCardMerge __instance,GameObject go)
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        if (run.Trade.LocalPage!=TradePage.Merge || run.Trade.Awaiting || __instance.NeedReturn1()) return false;
        var tool=go.GetComponent<SelectedTool>();
        if (!__instance.已选元素.Remove(tool)) return true;
        var background=go.transform.Find("道具图标背景");
        background.Find("勾勾").gameObject.SetActive(false);
        background.GetComponent<Image>().color=Color.white;
        background.Find("道具图标").GetComponent<Image>().color=Color.white;
        __instance.CurGo=null;
        __instance.Selected(go);
        __instance.更新右侧界面();
        return false;
    }
}

[HarmonyPatch(typeof(ShopInner),"Update")]
internal static class PersonalRefreshButton
{
    private static void Postfix(ShopInner __instance)
    {
        if (CoopSession.HeroInFlow?.Trade.LocalPage!=TradePage.Inner) return;
        var d=__instance.Data;var costs=HoreModeSettings.Instance.刷新消耗;
        __instance.RefreshBtn.SetActive(d.RefreshTime>0 || d.CoinInner>=costs[Math.Min(d.当前刷新次数,costs.Count-1)]);
        __instance.Coin.text=d.CoinInner.ToString();
    }
}

[HarmonyPatch(typeof(EquipPanel),nameof(EquipPanel.CantChange),MethodType.Getter)]
internal static class TradeBagEdit
{
    private static bool Prefix(ref bool __result)
    {
        if (CoopSession.HeroInFlow is not {Level:-1,CampEntered:true} run || run.Trade.LocalPage!=TradePage.Bag)
            return true;
        __result=run.Camp.Phase!=CampPhase.Free || run.Leaving;
        return false;
    }
}

[HarmonyPatch]
internal static class TradeBagSlots
{
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SlotItem),nameof(SlotItem.OnPointerClick))]
    private static bool Equip(SlotItem __instance)
    {
        if(CoopSession.HeroInFlow?.Trade is not {LocalPage:TradePage.Bag} trade) return true;
        if(!EquipPanel.Instance.CantChange) trade.EquipFromBag(__instance.Prop,-1);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SlotItem),nameof(SlotItem.OnEndDrag))]
    private static bool Drop(SlotItem __instance,PointerEventData eventData)
    {
        if(CoopSession.HeroInFlow?.Trade is not {LocalPage:TradePage.Bag} trade) return true;
        var bag=EquipPanel.Instance;
        bag.FollowImage.gameObject.SetActive(false);
        if(!bag.CantChange && eventData.pointerCurrentRaycast.gameObject?.GetComponent<SlotItemL>() is { } target)
            trade.EquipFromBag(__instance.Prop,target.Index);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SlotItemL),nameof(SlotItemL.OnEndDrag))]
    private static bool Swap(SlotItemL __instance,PointerEventData eventData)
    {
        if(CoopSession.HeroInFlow?.Trade is not {LocalPage:TradePage.Bag} trade) return true;
        var bag=EquipPanel.Instance;
        bag.FollowImage.gameObject.SetActive(false);
        if(!bag.CantChange && __instance.Prop.ID>0 &&
            eventData.pointerCurrentRaycast.gameObject?.GetComponent<SlotItemL>() is { } target)
            trade.MoveEquipment(__instance.Index,target.Index);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SlotItemL),nameof(SlotItemL.Unload))]
    private static bool Unload(SlotItemL __instance)
    {
        if(CoopSession.HeroInFlow?.Trade is not {LocalPage:TradePage.Bag} trade) return true;
        if(!EquipPanel.Instance.CantChange && __instance.Prop.ID>0)
            trade.MoveEquipment(__instance.Index,3);
        return false;
    }
}

// The first two native pools stop after 100 rejected draws. The final pool
// decrements its index indefinitely when every item is a duplicate or capped.
[HarmonyPatch(typeof(AwardPanel1),nameof(AwardPanel1.GetItems),
    new[]{typeof(List<int>),typeof(bool),typeof(List<int>),typeof(List<float>),typeof(List<int>)})]
internal static class HeroItemDrawLimit
{
    private static int Retry(int index,ref int retries)
    {
        if (CoopSession.HeroHooksActive && ++retries > 100) return index;
        return index-1;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,ILGenerator generator)
    {
        // Replace only the two index-- operations in the last loop. Leave the
        // weighted draws, earlier fallback pools and native shop cleanup intact.
        var ops=code.ToList();
        int start=ops.FindLastIndex(op=>op.opcode==OpCodes.Ldfld && op.operand is FieldInfo {Name:"weightTotal0"});
        var retries=generator.DeclareLocal(typeof(int));
        int patched=0;
        for (int i=start+1; start>=0 && i<ops.Count; i++)
        {
            if (ops[i].opcode!=OpCodes.Sub || ops[i-1].opcode!=OpCodes.Ldc_I4_1) continue;
            ops[i-1].opcode=OpCodes.Ldloca;
            ops[i-1].operand=retries;
            ops[i].opcode=OpCodes.Call;
            ops[i].operand=AccessTools.Method(typeof(HeroItemDrawLimit),nameof(Retry));
            patched++;
        }
        if (patched!=2) throw new InvalidOperationException("Unexpected AwardPanel1 item retry loop");
        return ops;
    }
}

// Native get-effects can open a second reward after a purchase. Keep its draw on the host,
// and send the existing AwardPanel to the buyer, even when the other player has one open.
[HarmonyPatch(typeof(HoreModeSettings),"AA158")]
internal static class PersonalBonusDraw
{
    private static bool Personal => HeroTrade.Delivering || CoopSession.HeroInFlow?.Rewards.DrawingBonus==true;
    private static bool Visible(GameObject go)=>!Personal && go.activeInHierarchy;
    private static bool Showing(GameManager gm,PanelEnum page)=>!Personal && gm.IsShow(page);

    private static bool Prefix(object[] __0)
    {
        // Starting aromas, heats and first grants run before a buyer or a
        // reward panel exists. Their pools can be exhausted as well.
        if(!CoopSession.HeroHooksActive || __0.Length<2 || __0[1]?.ToString()!="药品") return true;
        // AA158 keeps rolling these four medicines until one is below its cap.
        var shop=BaseSingleTon<ConfigManager>.Instance.cfgShopItem;
        foreach(int id in new[]{429,430,449,442})
            if(DataMgr.GetItemCount(id)<shop[id].maxCount) return true;
        return false;
    }

    private static bool UseDraw(List<RowCfgShopItem> rows) => !CoopSession.HeroHooksActive || rows is { Count: >0 };

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,ILGenerator generator)
    {
        foreach(var op in code)
        {
            if(op.Calls(AccessTools.PropertyGetter(typeof(GameObject),nameof(GameObject.activeInHierarchy))))
            {op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(PersonalBonusDraw),nameof(Visible));}
            if(op.Calls(AccessTools.Method(typeof(GameManager),nameof(GameManager.IsShow),new[]{typeof(PanelEnum)})))
            {op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(PersonalBonusDraw),nameof(Showing));}
            yield return op;
            // Each of the three native item draws reads rows[0] before InitItem.
            // An exhausted bonus returns null like the normal end of AA158.
            if(op.operand is MethodInfo draw && draw.DeclaringType==typeof(AwardPanel1) &&
                draw.Name==nameof(AwardPanel1.GetItems) && draw.ReturnType==typeof(List<RowCfgShopItem>))
            {
                var next=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Dup);
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(PersonalBonusDraw),nameof(UseDraw)));
                yield return new CodeInstruction(OpCodes.Brtrue,next);
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldnull);
                yield return new CodeInstruction(OpCodes.Ret);
                var resume=new CodeInstruction(OpCodes.Nop);
                var labels=AccessTools.Field(typeof(CodeInstruction),"labels");
                ((System.Collections.IList)labels.GetValue(resume)).Add(next);
                yield return resume;
            }
        }
    }
}
[HarmonyPatch(typeof(AwardPanel1),nameof(AwardPanel1.InitItem))]
internal static class PersonalBonusItems
{
    private static bool Prefix(List<RowCfgShopItem> __2)
    {
        if(CoopSession.HeroInFlow?.Rewards is {DrawingBonus:true} rewards)
        {
            rewards.AddBonus(__2);return false;
        }
        if(!HeroTrade.Delivering) return true;
        CoopSession.RequireHeroFlow().Trade.AddPrize(__2);return false;
    }
}
[HarmonyPatch]
internal static class PersonalBonusChoice
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var name in new[]{"Take","Sell","All"}) yield return AccessTools.Method(typeof(AwardPanel1),name);
    }
    internal static bool ArtReady(AwardPanel1 panel)
    {
        if (!panel || !panel.gameObject.activeInHierarchy || !panel.ItemParent) return false;
        foreach (Transform card in panel.ItemParent)
        {
            if (!card) return false;
            if (!card.gameObject.activeInHierarchy) continue;
            var name=card.Find("名字");
            var icon=card.Find("图标");
            if (!name || !icon || !name.TryGetComponent<Image>(out var label) || !label.enabled ||
                !icon.TryGetComponent<Image>(out var image) || !image.enabled) return false;
        }
        return true;
    }

    private static bool Prefix(AwardPanel1 __instance,MethodBase __originalMethod,object[] __args)
    {
        if (CoopSession.HeroHooksActive)
        {
            // A queued click may outlive its panel. The Instance getter would create a new one.
            if (__instance!=AwardPanel1.m_Instance || !ArtReady(__instance) || __instance.CantOprate || __instance.HideDuration)
                return false;
            if (__originalMethod.Name=="Take")
            {
                int index=(int)__args[0];
                if (index<0 || index>=__instance.ItemParent.childCount ||
                    !__instance.ItemParent.GetChild(index).gameObject.activeInHierarchy) return false;
            }
        }
        if(CoopSession.HeroInFlow?.Camp.Phase==CampPhase.Rewards)
        {
            CoopSession.RequireHeroFlow().Rewards.Pick(__originalMethod.Name switch
            {
                "Take"=>(int)__args[0],
                "All"=>BattleReward.TakeAll,
                _=>-1
            });
            return false;
        }
        if (CoopSession.HeroInFlow is not HeroRun run || run.Trade.LocalPage is not (TradePage.Inner or TradePage.Service or TradePage.Exchange or TradePage.Sacrifice)) return true;
        if (__originalMethod.Name=="Take") run.Trade.Request(TradeOp.TakePrize,(int)__args[0]);
        if (__originalMethod.Name=="Sell") run.Trade.Request(TradeOp.SellPrize);
        return false;
    }
}

// The native close callbacks advance the single-player dialogue queue and use the world's
// recycler singleton. Each co-op peer closes only its personal panel.
[HarmonyPatch]
internal static class PersonalServiceClose
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(香薰界面),"Close");
        foreach(var type in new[]{typeof(契约界面),typeof(SellAndExchangePanel)})
            foreach(var name in new[]{"Close","HideInterval"}) yield return AccessTools.Method(type,name);
    }
    private static bool Prefix(NewPanelBase __instance,MethodBase __originalMethod)
    {
        if (CoopSession.HeroInFlow is not HeroRun run || !run.CampEntered) return true;
        if (__originalMethod.Name=="Close" && __instance.gameObject.activeInHierarchy && !__instance.CantOprate && !__instance.HideDuration && !DynamicPanel.Instance.ExistFrame && !__instance.NeedReturn())
            run.Trade.Request(TradeOp.Close);
        if (__instance is SellAndExchangePanel sale && __originalMethod.Name=="HideInterval")
        {
            sale.Per=false; sale.XJ=false;
            UIMgr.Instance.TempPlayerUI5.SetActive(false);
        }
        return false;
    }
}
