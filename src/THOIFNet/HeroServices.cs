using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Rabi;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class HeroTrade
{
    private readonly Dictionary<SpinPanel.AwardType,float>?[] wheelOdds=new Dictionary<SpinPanel.AwardType,float>?[2];
    private static readonly AccessTools.FieldRef<SpinPanel,Dictionary<SpinPanel.AwardType,float>> weights=
        AccessTools.FieldRefAccess<SpinPanel,Dictionary<SpinPanel.AwardType,float>>("m_TempWeight");
    private static bool drawingWheel;
    internal static bool DrawingWheel => drawingWheel && CoopSession.HeroHooksActive;
    private readonly int[] lotteryMisses=new int[2];
    internal (bool hp,int count,bool snow,bool cat) GuestTip;
    private int nextPrompt,nextPrice,nextSpins,nextBank,nextScore,equipPrompt;
    private uint equipRevision;
    private uint promptVersion;
    private readonly bool[] mergePending=new bool[2];
    private readonly Queue<RowCfgDialogueBubble>[] questions={new(),new()};
    private readonly int[] scores=new int[2];
    private int shownQuestion;

    private bool ReadyToMerge(int i,PlayerData d)=>mergePending[i] && d.Out.Count>=2 &&
        d.CurKnapsack.Any(p=>p.ID==452) && d.CurKnapsack.Any(p=>p.ID==453);

    private void MergeGems(int i)
    {
        mergePending[i]=false;
        ToolFun.ExecuteEvents("【移除道具，452】。【移除道具，453】");
        AddPrize(new[]{BaseSingleTon<ConfigManager>.Instance.cfgShopItem[454]});
    }
    internal void OfferDeferredMerge()
    {
        if(!Room.Host || Run.Camp.Phase!=CampPhase.Free || ActorContexts.Actors.Count!=2) return;
        for(int i=0;i<2;i++)
        {
            var actor=ActorContexts.Actors[i];
            if(!actor.Ready || pages[i]!=TradePage.None) continue;
            var d=actor.Data;
            if(d.Out.Count==0 && d.得到过宝石 && !d.Knapsack.Contains(454))
            {
                using(actor.Enter())
                {
                    var meta=HeroPairSession.Native(d);
                    meta.Owned=meta.Owned.Append(454).ToArray();
                    if(!Room.SaveHeroPurchase(i+1,revisions[i],meta)) return;
                    d.UpdateKnapsack();
                }
                Changed(i+1,permanentGem:true);
                continue;
            }
            if(!ReadyToMerge(i,d)) continue;
            using(actor.Enter())
            {
                MergeGems(i);pages[i]=TradePage.Service;Player.StateDic[State.Static].OnEnter();
            }
            Changed(i+1);
        }
    }
    private void CloseQuiz()
    {
        if(shownQuestion==0) return;
        shownQuestion=0;
        var dialogue=DialoguePanel.Instance;
        dialogue.InTheOptionsDisplay=false;
        dialogue.SelectPanel.gameObject.SetActive(false);
        dialogue.gameObject.SetActive(false);
    }
    internal bool Answer(int choice)
    {
        if(shownQuestion==0) return false;
        var page=DialoguePanel.Instance;
        if(page.InTheOptionsDisplay && page.SelectPanel.gameObject.activeInHierarchy && !pending) Request(TradeOp.Use,choice);
        return true;
    }
    internal bool CancelQuestion()
    {
        if(shownQuestion==0 || !DialoguePanel.Instance.InTheOptionsDisplay) return false;
        Request(TradeOp.Close);
        return true;
    }
    private void QueuePrompt(int prompt,int price,int spins,int bank,int score) {nextPrompt=prompt;nextPrice=price;nextSpins=spins;nextBank=bank;nextScore=score;promptVersion=revisions[Local];}

    internal void TickPrompt()
    {
        if (equipPrompt!=0 && equipRevision==revisions[Local] && !Run.Leaving)
        {
            var modal=DynamicPanel.Instance;
            if (!modal.ExistFrame && !modal.ExistTeaching && !modal.ExistTC && modal.BtnClickCD<=0)
            {
                uint revision=equipRevision;
                void Reply(int answer) {if (CoopSession.HeroInFlow?.Trade==this && revisions[Local]==revision) Request(TradeOp.Equip,answer);}
                HeroConfirmation.Show(equipPrompt,accepted=>Reply(accepted?1:0));equipPrompt=0;
            }
            return;
        }
        if (nextPrompt==0 || displayed!=TradePage.Service || promptVersion!=revisions[Local] || Run.Leaving) return;
        var frame=DynamicPanel.Instance;
        if (frame.BtnClickCD>0 || frame.ExistFrame || frame.ExistTC || frame.ExistTeaching) return;
        var row=BaseSingleTon<ConfigManager>.Instance.cfgDialogueBubble[nextPrompt];
        if(new[]{row.aEvent,row.bEvent,row.cEvent,row.dEvent}.Any(e=>e!=null && e.Contains("回答正确")))
        {
            var version=promptVersion;
            nextPrompt=0; shownQuestion=row.id;
            frame.ShowTipFrame(row.contents[(int)BaseMonoSingleTon<GameManager>.Instance.LanguageId].Replace("^","\n"),()=>
            {
                if(CoopSession.HeroInFlow?.Trade!=this || revisions[Local]!=version || shownQuestion!=row.id) return;
                var page=DialoguePanel.Instance;
                // ShowSelect only populates the answers. Clear the previous native story speakers
                // as DialoguePanel.DelayShow does before showing a new conversation.
                page.SpriteParent1.SetActive(false);
                page.SpriteParent2.SetActive(false);
                page.SpriteParent3.SetActive(false);
                page.Left.SetActive(false);
                page.Right.SetActive(false);
                page.Tip.SetActive(false);
                page.SelectPanel.gameObject.SetActive(false);
                page.gameObject.SetActive(true);
                page.ShowSelect(new RowCfgDialogueBubble {id=row.id,cameraDontGo=1,aContents=row.aContents,
                    bContents=row.bContents,cContents=row.cContents,dContents=row.dContents});
            });
            return;
        }
        int lang=(int)BaseMonoSingleTon<GameManager>.Instance.LanguageId;
        var rev=promptVersion; int dialogue=nextPrompt;
        nextPrompt=0;
        void Respond(TradeOp op,int arg)
        {
            if (CoopSession.HeroInFlow?.Trade==this && displayed==TradePage.Service && rev==revisions[Local]) Request(op,arg);
        }
        HeroConfirmation.Show(100212,accepted=>
            Respond(accepted || dialogue==1477851?TradeOp.Use:TradeOp.Close,accepted?1:0));
        frame.ComfirmTip.transId=0;
        frame.ComfirmTip.UpdateTrans(Array.Empty<TransContent>());
        string Format(string source)=>source.Replace("抽奖所需代币",nextPrice.ToString()).Replace("剩余抽奖次数",nextSpins.ToString())
            .Replace("银行存款",nextBank.ToString()).Replace("银行积分",nextScore.ToString()).Replace("^","\n").Replace("%","#");
        var lines=new[]{row.contents[lang],row.aContents[lang],row.bContents[lang]};
        frame.ComfirmTip.text=string.Join("\n",lines.Where(s=>!string.IsNullOrEmpty(s)).Select(Format));
    }
    private int ServiceCost(int i,PlayerData d)
    {
        if (!services[i]) return 0;
        int id=NpcId(services[i]!);
        if (id is >=3040 and <=3042 && d.SpinTimes>0 && d.当前转盘次数<SpinPanel.Instance.Cost.Count)
            return SpinPanel.Instance.Cost[d.当前转盘次数];
        return id is >=3090 and <=3092?30:id==4020?4:id==4030?5:0;
    }
    private void DrawPrize(int count)
    {
        var panel=AwardPanel1.Instance;
        var type=HoreModeSettings.Instance.GetType(Mathf.Clamp(count+Player.Data.ExtraItemCount,1,99),isShop:false);
        AddPrize(panel.GetItems(type,shop:false));
    }
    internal void WheelPrize()=>DrawPrize(1);
    private void OpenService(int i,PlayerData d,InteractableObject npc)
    {
        services[i]=npc;
        int id=NpcId(npc);
        if(id==4005)
        {
            if(!d.已刷新过香薰)
            {
                d.当前刷到的香薰=香薰界面.Instance.获取一组新数据(3);
                d.已刷新过香薰=true;
            }
            pages[i]=TradePage.Aroma;
        }
        else if (id is >=3110 and <=3112 && d.契约次数>0)
        {
            if (d.当前契约==null || d.当前契约.Count==0) d.当前契约=契约界面.Instance.抽取契约();
            pages[i]=TradePage.Contract;
        }
        else if (id is >=3050 and <=3052 && d.ExchangeTimes>0) pages[i]=TradePage.Exchange;
        else if (id is >=3060 and <=3062 && d.SellTimes>0) pages[i]=TradePage.Recycle;
        else if (id is >=3070 and <=3072 && d.XJTimes>0) pages[i]=TradePage.Sacrifice;
        else if (id is >=3040 and <=3042 && d.SpinTimes>0 && d.当前转盘次数<SpinPanel.Instance.Cost.Count) prompts[i]=1477351;
        else if(id is >=3080 and <=3082 && d.WDTimes>0)
        {
            questions[i]=new Queue<RowCfgDialogueBubble>((List<RowCfgDialogueBubble>)NativeQuizQuestions.Draw(npc.GetComponent<HeroModeEvent8>(),Array.Empty<object>()));
            scores[i]=0;prompts[i]=questions[i].Peek().id;
        }
        else if (id is >=3090 and <=3092)
            prompts[i]=d.YHTimes存>0?(d.YHTimes取>0 && d.BankCoin>0?1477851:1477852):d.YHTimes取>0 && d.BankCoin>0?1477853:0;
        else if(id==4000 && d.壁挂零食箱次数>0)
        {
            float chance=d.HeroHp>=9?.1f:d.HeroHp>=6?.16f:d.HeroHp>=3?.28f:.54f;
            if(d.HeroHp>=3 && d.HeroSnowflakeFragment==1) chance*=1.25f;
            float threshold=d.HeroSnowflakeFragment==1?2.5f:2f;
            int count=d.HeroHp<threshold || UnityEngine.Random.value<=chance*DataMgr.Instance.餐车二血倍率?2:1;
            npc.GetComponent<HeroModeEvent11>().AddHp(count);d.壁挂零食箱次数--;
        }
        else if (id==4030 && d.抽奖的箱子次数>0) prompts[i]=8880301;
        else if (id==4010 && d.上锁的箱子次数>0) prompts[i]=8880101;
        else if (id==4020 && d.投币的箱子次数>0) prompts[i]=8880201;
        else if (id is >=3020 and <=3022 && d.PropTimes>0) {DrawPrize(1);d.PropTimes--;}
        else if (id is >=3030 and <=3032 && d.CoinTimes>0)
        {
            var min=d.Out.Count<=2?4:d.Out.Count<=4?6:8;
            HoreModeSettings.Instance.CoinInner+=5*UnityEngine.Random.Range(min,min+2);
            d.CoinTimes--;
        }
        else if (id==3010 && d.EatTimes>0)
        {
            float roll=UnityEngine.Random.value;
            float two=d.HeroHp>=9?.1f:d.HeroHp>=6?.16f:d.HeroHp>=3?.28f:d.HeroHp>=2?.54f:1f;
            float three=d.HeroHp>=9?0:d.HeroHp>=6?.04f:d.HeroHp>=3?.08f:d.HeroHp>=2?.12f:.16f;
            int hp=roll<three*DataMgr.Instance.餐车三血倍率?3:d.HeroHp<2 || roll<=two*DataMgr.Instance.餐车二血倍率?2:1;
            npc.GetComponent<HeroModeEvent1>().AddHp(hp);d.EatTimes--;
        }
        if (prompts[i]!=0 || prizes[i].Count>0) pages[i]=TradePage.Service;
        if (pages[i]==TradePage.None) services[i]=null;
    }

    private static void AromaPurchase(PlayerData d,TradeOp op,int slot)
    {
        var panel=香薰界面.Instance;
        if(op==TradeOp.Refresh)
        {
            int cost=panel.刷新花费[Math.Min(d.当前香薰刷新次数,panel.刷新花费.Count-1)];
            if(d.当前已锁香薰槽位.Count==3 || d.CoinOut<cost) return;
            var fresh=panel.获取一组新数据(3-d.当前已锁香薰槽位.Count);
            int j=0;
            for(int index=0;index<3;index++) if(!d.当前已锁香薰槽位.Contains(index)) d.当前刷到的香薰[index]=fresh[j++];
            d.当前香薰刷新次数++;d.CoinOut-=cost;
        }
        else if(slot>=0 && slot<3 && !d.当前已锁香薰槽位.Contains(slot))
        {
            var row=d.当前刷到的香薰[slot];
            if(d.CoinOut<row.cost) return;
            d.CoinOut-=row.cost;d.当前已锁香薰槽位.Add(slot);d.当前已锁香薰.Add(row);
        }
    }

    internal static int RecycleBase(PlayerData d,RowCfgShopItem row)=>
        (int)(row.priceInside*HoreModeSettings.Instance.SellDiscount[int.Parse(row.quality)-1]*d.局内代币获取倍率*d.通道回收倍率);

    private bool UseService(int i,PlayerData d,int choice)
    {
        int prompt=prompts[i];
        prompts[i]=0;
        var settings=HoreModeSettings.Instance;
        var cfg=BaseSingleTon<ConfigManager>.Instance;
        switch(pages[i])
        {
            case TradePage.Contract:
                if (choice<0 || choice>=d.当前契约.Count || d.契约次数<=0) return false;
                var contract=d.当前契约[choice];
                d.Zuzhou.Add(Player.AddItem(contract.对应道具,autoEquip:true,maxTimes:2));
                d.契约次数--;
                break;
            case TradePage.Exchange:
            case TradePage.Recycle:
            case TradePage.Sacrifice:
                var item=d.CurKnapsack.FirstOrDefault(p=>p.ID==choice && p.ID>30 && DataMgr.PropsDic[p.ID].type!=3);
                if (item==null) return false;
                var row=cfg.cfgShopItem[item.ID];
                if (pages[i]==TradePage.Exchange)
                {
                    if(d.ExchangeTimes<=0) return false;
                    int grade=int.Parse(row.quality);
                    bool upgrade=d.信箱概率出更高稀有==1;
                    var quality=Enumerable.Range(1,3).Select(g=>g==grade || upgrade && g>grade?1:0).ToList();
                    var odds=new List<float>{1f,1.2f*DataMgr.Instance.信箱筒稀有倍率,1.2f*DataMgr.Instance.信箱筒罕见倍率};
                    if(upgrade && grade==2) odds[1]=1f;
                    settings.Sell(item.ID,0);
                    var type=settings.GetType(1,false);
                    var rows=AwardPanel1.Instance.GetItems(type,false,quality,odds,new List<int>{row.id});
                    AddPrize(rows);d.ExchangeTimes--;
                }
                else if (pages[i]==TradePage.Recycle)
                {
                    if(d.SellTimes<=0) return false;
                    settings.Sell(item.ID,RecycleBase(d,row));d.SellTimes--;
                }
                else
                {
                    if(d.XJTimes<=0) return false;
                    d.XJTypes.Add(row.type);d.XJTimes--;settings.Sell(item.ID,0);
                    d.CoinOut+=(int)(row.priceOutsidUnknown/2f);
                    if (row.tags.Contains("铃仙相关") && DataMgr.GetItemCount(452)==0 && DataMgr.GetItemCount(454)==0 && !Run.Shared.HasReiSen && !Run.Shared.镶嵌了宝石)
                        AddPrize(new[]{cfg.cfgShopItem[452]});
                }
                break;
            case TradePage.Service:
                if(questions[i].Count>0 && prompt==questions[i].Peek().id)
                {
                    var q=questions[i].Peek();
                    var options=new[]{q.aContents,q.bContents,q.cContents,q.dContents};
                    if(choice<0 || choice>=options.Length || string.IsNullOrEmpty(options[choice][0]))
                    {prompts[i]=prompt;return false;}
                    questions[i].Dequeue();
                    if(new[]{q.aEvent,q.bEvent,q.cEvent,q.dEvent}[choice].Contains("回答正确")) scores[i]++;
                    if(questions[i].Count>0) prompts[i]=questions[i].Peek().id;
                    else
                    {
                        int score=scores[i];d.WDTimes--;
                        settings.CoinInner+=(int)((score==0?1:score==1?20:30)*d.局内代币获取倍率);
                        if(score==3) DrawPrize(1);
                        if((DataMgr.GetItemCount(452)>0 || d.电视铃仙==1) && DataMgr.GetItemCount(454)==0 && !Run.Shared.HasReiSen && !Run.Shared.镶嵌了宝石)
                        {
                            if(d.电视铃仙==1) d.电视铃仙++;
                            AddPrize(new[]{cfg.cfgShopItem[453]});
                        }
                    }
                }
                else if (prompt==1477351 && choice==1 && d.SpinTimes>0 && d.CoinInner>=ServiceCost(i,d))
                {
                    settings.CoinInner-=ServiceCost(i,d);
                    var panel=SpinPanel.Instance;
                    var previous=weights(panel);
                    var callback=WheelReward(panel);
                    int retries=d.重开次数;
                    weights(panel)=wheelOdds[i]??=panel.Datas.ToDictionary(x=>x.Type,x=>x.Weight);
                    drawingWheel=true;
                    try {WheelReward(panel)=null!;panel.Spin(()=>{});}
                    finally {drawingWheel=false;weights(panel)=previous;WheelReward(panel)=callback;}
                    int gained=d.重开次数-retries;
                    if (gained!=0)
                    {
                        if (i==1) Run.Shared.重开次数+=gained;
                        Run.Personal(2).重开次数=Run.Shared.重开次数;
                        Run.Camp.Publish();
                    }
                    d.SpinTimes--;
                }
                else if (prompt is 1477851 or 1477852 && choice==1 && d.YHTimes存>0 && d.CoinInner>=30)
                {
                    settings.CoinInner-=30;d.BankCoin+=25;d.BankScore+=10;d.YHTimes存--;
                    if (d.BankScore>=30)
                    { d.BankScore-=30;d.CoinOut+=10;settings.CoinInner+=(int)(20f/d.局内代币获取倍率); }
                }
                else if (prompt==1477851 && choice==0) {prompts[i]=1477853;return true;}
                else if (prompt==1477853 && choice==1 && d.YHTimes取>0 && d.BankCoin>0)
                {
                    int amount=Math.Min(30,d.BankCoin);
                    d.YHTimes取--;d.BankCoin-=amount;settings.CoinInner+=(int)(amount/d.局内代币获取倍率);
                }
                else if (prompt==8880301 && choice==1 && d.CoinInner>=5 && d.抽奖的箱子次数>0)
                {
                    settings.CoinInner-=5;
                    if(UnityEngine.Random.value<.15f+.1f*lotteryMisses[i] || lotteryMisses[i]>=9)
                    { DrawPrize(1);d.抽奖的箱子次数--; }
                    else {lotteryMisses[i]++;prompts[i]=8880301;}
                }
                else if (prompt==8880201 && choice==1 && d.CoinOut>=4 && d.投币的箱子次数>0)
                { DrawPrize(1);d.CoinOut-=4;d.投币的箱子次数--; }
                else if (prompt==8880101 && choice==1 && DataMgr.GetItemCount(451)>0 && d.上锁的箱子次数>0)
                {
                    settings.Sell(451,0);d.上锁的箱子次数--;
                    for (int gift=0;gift<2;gift++) AddPrize(AwardPanel1.Instance.GetItems(settings.GetType(1,false),false,new(){0,1,1},new(){1,1,1.2f}));
                }
                break;
        }
        return true;
    }
    internal static readonly AccessTools.FieldRef<SpinPanel,Action> WheelReward=AccessTools.FieldRefAccess<SpinPanel,Action>("m_Ac");
    internal void ResetServices() {Array.Clear(wheelOdds,0,2);Array.Clear(lotteryMisses,0,2);}
}

[HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.SetPatchData))]
internal static class PersonalVisitQuotas
{
    private static void Postfix(bool __0)
    {
        if(!__0 || !CoopSession.Host || CoopSession.HeroInFlow is not HeroRun run) return;
        var a=run.Shared;var b=run.Personal(2);
        b.WDTimes=a.WDTimes;
        b.SpinTimes=a.SpinTimes;b.当前转盘次数=a.当前转盘次数;b.EatTimes=a.EatTimes;
        b.CoinTimes=a.CoinTimes;b.PropTimes=a.PropTimes;b.契约次数=a.契约次数;b.SellTimes=a.SellTimes;
        b.ExchangeTimes=a.ExchangeTimes;b.抽奖的箱子次数=a.抽奖的箱子次数;b.壁挂零食箱次数=a.壁挂零食箱次数;
        b.XJTimes=a.XJTimes;b.YHTimes存=a.YHTimes存;b.YHTimes取=a.YHTimes取;
        b.投币的箱子次数=a.投币的箱子次数;b.上锁的箱子次数=a.上锁的箱子次数;
        run.Trade.ResetServices();
    }
}

// The native Spine completion and global dialogue normally own payment delivery. During
// a paid co-op spin deliver its original callback inside this synchronous owner transaction.
[HarmonyPatch(typeof(SpinPanel),nameof(SpinPanel.PlayAnim))]
internal static class PersonalWheelAnimation
{
    private static bool Prefix(string __0,string __1,Action __2)
    {
        if (!HeroTrade.DrawingWheel) return true;
        var anim=HeroModeEvent4.Instance.Anim.AnimationState;
        anim.SetAnimation(0,__0,true);anim.SetAnimation(1,__1,false);
        __2();return false;
    }
}
[HarmonyPatch(typeof(DialogueMgr),nameof(DialogueMgr.InitDialogue))]
internal static class PersonalWheelDialogue
{
    private static bool Prefix()
    {
        if (!HeroTrade.DrawingWheel) return true;
        var callback=HeroTrade.WheelReward(SpinPanel.Instance);
        HeroTrade.WheelReward(SpinPanel.Instance)=null!;
        callback?.Invoke(); return false;
    }
}
[HarmonyPatch]
internal static class PersonalWheelResult
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(SpinPanel),"Delay");
        yield return AccessTools.Method(typeof(SpinPanel),"Delay1");
    }
    private static bool Prefix(System.Reflection.MethodBase __originalMethod,ref IEnumerator __result)
    {
        if(!HeroTrade.DrawingWheel) return true;
        if (__originalMethod.Name=="Delay1") CoopSession.RequireHeroFlow().Trade.WheelPrize();
        __result=Array.Empty<object>().GetEnumerator();return false;
    }
}
[HarmonyPatch(typeof(契约界面),nameof(契约界面.Take))]
internal static class PersonalContractChoice
{
    private static bool Prefix(int __0)
    {
        if(CoopSession.HeroInFlow is not HeroRun run) return true;
        if(run.Trade.LocalPage==TradePage.Contract) run.Trade.Request(TradeOp.Use,__0);
        return false;
    }
}
[HarmonyPatch(typeof(SellAndExchangePanel),nameof(SellAndExchangePanel.Comfirm))]
internal static class PersonalSaleChoice
{
    private static bool Prefix(SellAndExchangePanel __instance)
    {
        if(CoopSession.HeroInFlow is not HeroRun run) return true;
        if (__instance.Cur>0 && !__instance.CantOprate && run.Trade.LocalPage is (TradePage.Exchange or TradePage.Recycle or TradePage.Sacrifice))
            run.Trade.Request(TradeOp.Use,__instance.Cur);
        return false;
    }
}
[HarmonyPatch]
internal static class PersonalCampWalletDisplay
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(HoreModeSettings),nameof(HoreModeSettings.ShowCoin));
        yield return AccessTools.Method(typeof(HoreModeSettings),nameof(HoreModeSettings.ShowCoin1));
    }
    private static bool Prefix(System.Reflection.MethodBase __originalMethod)
    {
        if (CoopSession.HeroInFlow?.CampEntered!=true || ActorContexts.Current==null) return true;
        if(__originalMethod.Name==nameof(HoreModeSettings.ShowCoin)) Player.Data.CoinInner1=Player.Data.CoinInner;
        else Player.Data.CoinOut1=Player.Data.CoinOut;
        return false;
    }
}

[HarmonyPatch]
internal static class PersonalRecycleQuote
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(SellAndExchangePanel),nameof(SellAndExchangePanel.Selected));
        yield return AccessTools.Method(typeof(SellAndExchangePanel),nameof(SellAndExchangePanel.Click));
    }
    private static void Postfix(SellAndExchangePanel __instance,GameObject __0,System.Reflection.MethodBase __originalMethod)
    {
        if (!__0 || CoopSession.HeroInFlow?.Trade.LocalPage!=TradePage.Recycle) return;
        bool selected=__originalMethod.Name==nameof(SellAndExchangePanel.Selected);
        if (!selected && __instance.Cur<0) return;
        var row=BaseSingleTon<ConfigManager>.Instance.cfgShopItem[int.Parse(__0.name)];
        var data=Player.Data;
        // The native wallet applies the income multiplier again when crediting a sale.
        var label=selected?__instance.SellPrice1:__instance.SellPrice;
        label.text=((int)(HeroTrade.RecycleBase(data,row)*data.局内代币获取倍率)).ToString();
    }
}

[HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.ShopTip))]
internal static class PersonalCampTip
{
    private static bool Prefix(bool hp,int count,bool s,bool z)
    {
        if (CoopSession.HeroInFlow is not HeroRun run || run.Level!=-1 || ActorContexts.Current?.Id!=2) return true;
        run.Trade.GuestTip=(hp,count,s,z);
        return false;
    }
    // The guest has a replicated character. Use its camp position for the game's floating tip.
    private static Vector3 Position(Transform player)=>CoopSession.HeroHooksActive && !CoopSession.Host?
        NetworkSession.Instance!.World.CampViewer:player.position;
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)=>
        Transpilers.MethodReplacer(code,AccessTools.PropertyGetter(typeof(Transform),nameof(Transform.position)),
            AccessTools.Method(typeof(PersonalCampTip),nameof(Position)));
}

[HarmonyPatch(typeof(香薰界面),nameof(香薰界面.选择效果))]
internal static class PersonalAromaChoice
{
    private static bool Prefix(int __0)
    {
        if(CoopSession.HeroInFlow is not HeroRun run) return true;
        if(run.Trade.LocalPage==TradePage.Aroma) run.Trade.Request(TradeOp.Use,__0);
        return false;
    }
}
[HarmonyPatch(typeof(香薰界面),nameof(香薰界面.刷新))]
internal static class PersonalAromaRefresh
{
    private static bool Prefix()
    {
        if(CoopSession.HeroInFlow is not HeroRun run) return true;
        if(run.Trade.LocalPage==TradePage.Aroma) run.Trade.Request(TradeOp.Refresh);
        return false;
    }
}
