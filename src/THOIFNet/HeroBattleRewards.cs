using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace THOIFNet;

// Phase 6 (§8.9) pre-blocker 2:
// Allows Host to run per-owner Hero settlement, JieSuan_Temp.Calc, and reward selection
// without requiring a native P2 CoopActor and without polluting P1 static fields.
internal readonly struct HeroOwnerScope : IDisposable
{
    internal static (HeroRun Run, int OwnerId)? ActiveOwner { get; private set; }
    internal static bool BindOnly { get; private set; }
    private readonly bool previousBindOnly;

    internal static HeroBattleFacts? ActiveFacts => ActiveOwner is { } owner
        ? HeroBattleFacts.ForOwner(owner.Run.BattleFacts,owner.OwnerId) : null;

    private readonly bool active;
    private readonly bool synthetic;
    private readonly bool bindOnly;
    private readonly HeroRun? run;
    private readonly HeroBattleFacts? facts;
    private readonly ActorScope actorScope;
    private readonly (HeroRun Run, int OwnerId)? previousOwner;
    private readonly int prevHitTimes, prevNoHit, prevNoKill, prevPropAward;
    private readonly bool hasSummary;
    private readonly List<int>? prevDelItems;

    private HeroOwnerScope(HeroRun run, int actorId, ActorScope actorScope)
    {
        active = true;
        synthetic = false;
        bindOnly = false;
        this.run = run;
        facts = null;
        this.actorScope = actorScope;
        previousOwner = ActiveOwner;
        previousBindOnly = BindOnly;
        BindOnly = false;
        ActiveOwner = (run, actorId);
        prevHitTimes = prevNoHit = prevNoKill = prevPropAward = 0;
        hasSummary = false;
        prevDelItems = null;
    }

    private HeroOwnerScope(HeroRun run, int actorId, HeroBattleFacts? facts, bool bindOnly)
    {
        active = true;
        synthetic = !bindOnly;
        this.bindOnly = bindOnly;
        this.run = run;
        this.facts = facts;
        // Keep native actor-specific equipment and callback bindings when an actor exists.
        actorScope = !bindOnly && actorId<=ActorContexts.Actors.Count
            ? ActorContexts.Actors[actorId-1].Enter() : default;
        previousOwner = ActiveOwner;
        previousBindOnly = BindOnly;
        BindOnly = bindOnly;
        ActiveOwner = (run, actorId);
        run.Bind(actorId);
        if (bindOnly)
        {
            prevHitTimes = prevNoHit = prevNoKill = prevPropAward = 0;
            hasSummary = false;
            prevDelItems = null;
            return;
        }
        prevHitTimes = Player.HitTimes;
        prevNoHit = Player.AllStageNoHit;
        prevNoKill = Player.AllStageNoKill;
        prevDelItems = Player.DelItemID;
        var summary = JieSuan_Temp.m_Instance;
        hasSummary = summary != null;
        prevPropAward = summary != null ? summary.PropAward : 0;

        Player.HitTimes = facts?.HitTimes ?? 0;
        Player.AllStageNoHit = facts?.AllStageNoHit ?? 0;
        Player.AllStageNoKill = facts?.AllStageNoKill ?? 0;
        Player.DelItemID = facts != null ? new List<int>(facts.DelItemID) : new List<int>();
        if (summary != null) summary.PropAward = facts?.HeroPropAward ?? 0;
    }

    internal static HeroOwnerScope Enter(HeroRun run, int actorId, HeroBattleFacts? facts = null)
    {
        if (facts == null && actorId >= 1 && actorId <= ActorContexts.Actors.Count)
            return new HeroOwnerScope(run, actorId, ActorContexts.Actors[actorId - 1].Enter());
        if (facts==null) throw new InvalidOperationException($"Missing battle facts for P{actorId}");
        return new HeroOwnerScope(run, actorId, facts, bindOnly: false);
    }

    internal static HeroOwnerScope EnterBindOnly(HeroRun run, int actorId) =>
        new HeroOwnerScope(run, actorId, null, bindOnly: true);

    public void Dispose()
    {
        if (!active) return;
        BindOnly = previousBindOnly;
        if (synthetic)
        {
            if (facts != null) facts.DelItemID = Player.DelItemID.ToArray();
            Player.HitTimes = prevHitTimes;
            Player.AllStageNoHit = prevNoHit;
            Player.AllStageNoKill = prevNoKill;
            Player.DelItemID = prevDelItems!;
            if (hasSummary && JieSuan_Temp.m_Instance is { } summary)
                summary.PropAward = prevPropAward;
            ActiveOwner = previousOwner;
            actorScope.Dispose();
            run!.Bind(previousOwner?.OwnerId ?? ActorContexts.Current?.Id ?? 1);
            return;
        }
        ActiveOwner = previousOwner;
        if (bindOnly)
        {
            if (previousOwner is { } prev) prev.Run.Bind(prev.OwnerId);
            else if (ActorContexts.Current != null) ActorContexts.Current.BindSave();
            else run!.Bind(1);
            return;
        }
        actorScope.Dispose();
    }
}

// After the first win these setters also update Player.Instance. During remote
// settlement or retry the save belongs to P2, but the only native player is P1.
// Let the original setters clamp and store the values without touching P1.
[HarmonyPatch]
internal static class HeroRemoteOwnerVitals
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertySetter(typeof(PlayerData), nameof(PlayerData.HeroHp));
        yield return AccessTools.PropertySetter(typeof(PlayerData), nameof(PlayerData.HeroSnowflakeFragment));
        yield return AccessTools.PropertySetter(typeof(PlayerData), nameof(PlayerData.HeroLevel));
    }

    private static Player? OwnerPlayer()
    {
        // TradeState updates the mirrored inventory, not the movement-only P2.
        if (HeroDualCamp.Guest is { } guest && ActorContexts.Current != guest) return null;
        if (HeroOwnerScope.ActiveOwner?.OwnerId == 2 && CoopSession.Host && ActorContexts.Actors.Count == 1)
            return null;
        return Player.Instance;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var instance = AccessTools.Field(typeof(Player), nameof(Player.Instance));
        var owner = AccessTools.Method(typeof(HeroRemoteOwnerVitals), nameof(OwnerPlayer));
        foreach (var instruction in instructions)
        {
            if (instruction.LoadsField(instance))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = owner;
            }
            yield return instruction;
        }
    }
}

internal sealed class HeroBattleRewards
{
    private readonly bool[] curse=new bool[2];
    private readonly HoreModeSettings.万宝槌奖池[] hammer=new HoreModeSettings.万宝槌奖池[2];
    private readonly Queue<Prop>[] unequipped={new(),new()};
    private readonly Queue<int>[] extra={new(),new()};
    private readonly Prop?[] replacement=new Prop?[2];
    private Queue<int>? bonusDraw;
    internal bool DrawingBonus => bonusDraw!=null;
    internal void AddBonus(List<RowCfgShopItem> items)
    {
        if (items is { Count:>0 }) bonusDraw!.Enqueue(items[0].id);
    }

    internal void Complete(HeroRun run)
    {
        if (run.Camp.Phase!=CampPhase.Fighting || NetworkSession.Instance is not { Host:true, Connected:true, Pair:{ } pair } room ||
            pair.Store.Current?.Open is not { Phase:"battle", Ending:null } basis) return;
        if (!run.PairBoundary.AllowExplicitCapture(true) || !run.PrepareBattleFacts()) return;
        var offers=new BattleReward[2];
        for (int actorId=1;actorId<=2;actorId++)
        {
            var actor=actorId<=ActorContexts.Actors.Count ? ActorContexts.Actors[actorId-1] : null;
            var facts=run.BattleFacts[actorId-1]!;
            int owner=pair.Owner(actorId);
            // ResolveHitAsync can subtract the last HP and then see Boss.Die,
            // returning before DieFun sets the actor's death flag.
            if (actor is { CanSample:true } && (actor.Dead || actor.Player.CurHP<=0)) CoopSession.RestoreActor(actor);
            using (HeroOwnerScope.Enter(run,actorId,facts))
            {
                var d=run.Personal(actorId);
                bool usedDreamDiary=facts.UsedDreamDiary;
                int propAward=facts.HeroPropAward;
                d.CurDataIndex=basis.Level;
                d.CurData3=run.Shared.CurData3;
                d.Out.Add((basis.Level,Player.AllStageNoHit==1,Player.AllStageNoHit==1 && Player.AllStageNoKill==1));
                d.结束一局战斗=true;
                d.AreadyRefresh=false;
                BaseSingleTon<BattleManager>.Instance.战后重置数据();
                RemoveBattleItems();
                RemoveSpentCards(d, beforeChoice:true, usedDreamDiary);
                if (actor!=null) actor.UsedDreamDiary=false;
                facts.UsedDreamDiary=false;
                foreach (var card in d.CurEquipSpellCards) card.Times=card.Times1;
                curse[owner]=d.战后诅咒剩余次数>0 && UnityEngine.Random.value<d.战后获得诅咒概率;
                hammer[owner]=DrawHammer(d);
                var summary=JieSuan_Temp.Instance;
                summary.PropAward=propAward;
                var breakdown=summary.Calc().ToArray();
                var amount=(int)(breakdown.Sum()*d.MultiplyingPower);
                int before=d.CoinTotal;
                if (d.局内代币获取倍率>0)
                    HoreModeSettings.Instance.CoinInner+=(int)(amount/d.局内代币获取倍率);
                var reward=new BattleReward { Breakdown=breakdown, Multiplier=d.MultiplyingPower, Wallet=d.CoinInner, Coins=d.CoinTotal-before };
                if (d.战后奖励开关>0)
                {
                    var panel=AwardPanel1.Instance;
                    panel.AwardCount=Mathf.Clamp(3+d.ExtraItemCount,1,99);
                    var items=panel.GetItems();
                    if (Player.ContainItem(443) && !panel.ContainSR_Or_SSR(items))
                    {
                        // GetItems can exhaust a category. Keep the last usable native
                        // offer if a hidden or zero-weight pool never produces a rare.
                        int retries=CanDrawRareReward() ? 100 : 0;
                        for (int draw=0; draw<retries && !panel.ContainSR_Or_SSR(items); draw++)
                        {
                            var next=panel.GetItems();
                            if (next.Count>0) items=next;
                        }
                        if (!panel.ContainSR_Or_SSR(items))
                            Plugin.Log.LogWarning($"HERO P{actorId} item 443: no rare reward after {retries} rerolls");
                    }
                    reward.Items=items.Select(item=>item.id).ToArray();
                    if(d.NotAll) {d.全都要次数++;d.NotAll=false;}
                    reward.HasAll=d.全都要次数>0;
                    reward.Exchange=Exchange(d,items.Count);
                }
                offers[owner]=reward;
            }
        }
        // No UI, yield or outgoing choice can intervene between computing both
        // native payouts and writing the single authoritative victory revision.
        if (room.CaptureHero(run,phase:"reward",rewards:offers,operation:"win/"+basis.Attempt,atomic:true))
        {
            run.PairBoundary.MarkSynchronized();
            run.Camp.ShowRewards();
            run.Trade.Changed(2);
        }
    }

    internal static void RemoveBattleItems()
    {
        // AA38 queues IDs without reserving a copy. Sell takes the last
        // matching copy and runs removeEffect, which can queue more IDs.
        // Bound chained removals by the inventory at settlement.
        var pending=Player.DelItemID;
        int remaining=Player.Data.CurKnapsack.Count;
        for(int i=0;i<pending.Count && remaining>0;i++)
        {
            if(HeroEventItemRemoval.Consume(pending[i])) remaining--;
        }
    }

    private static bool CanDrawRareReward()
    {
        // Only exclude impossible candidates. Leave hide conditions, random draws
        // and per-item weight adjustments to AwardPanel1.GetItems.
        bool sr=HoreModeSettings.Instance.RewardSR*DataMgr.Instance.奖励界面稀有倍率>0;
        bool ssr=DataMgr.Instance.奖励界面罕见倍率>0;
        foreach (var row in BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs)
        {
            if (row.id==0 || row.site?.Contains(1)==true) continue;
            if (!(sr && row.quality=="2" || ssr && row.quality=="3")) continue;
            int limit=row.type==1 ? 1 : row.maxCount==0 ? 99 : row.maxCount;
            if (DataMgr.GetItemCount(row.itemID)<limit) return true;
        }
        return false;
    }

    // The pair history can close a run before the control channel closes its page.
    private static BattleReward? LocalOffer(NetworkSession? room)
    {
        if (room is not { Connected:true, Pair: { } pair } || Plugin.Instance.LeavingRoom ||
            pair.Store.Current?.Open is not { Phase:"reward", Ending:null, Rewards: { } offers }) return null;
        return offers[pair.Store.Index(pair.Local)];
    }

    internal void Local(int choice,bool equip=false)
    {
        var room=NetworkSession.Instance;
        if (room==null || LocalOffer(room) is not BattleReward offer) return;
        if (room.Host) Choose(1,offer.Step,choice,equip);
        else room.Send(Message.RewardChoice,w=>{w.Put(room.Epoch);w.Put(offer.Step);w.Put(choice);w.Put(equip);});
    }

    internal void Choose(int actor,int step,int choice,bool equip)
    {
        var room=NetworkSession.Instance!;
        var run=CoopSession.RequireHeroFlow();
        var pair=room.Pair!;
        var basis=pair.Store.Current?.Open;
        if (run.Leaving || Plugin.Instance.LeavingRoom || !room.Connected || run.Camp.Phase!=CampPhase.Rewards ||
            basis?.Phase!="reward" || basis.Ending!=null) return;
        if (!run.PairBoundary.AllowExplicitCapture(false)) return;
        int owner=pair.Owner(actor);
        var offers=(BattleReward[])basis.Rewards!.Clone();
        var offer=offers[owner].Copy();
        if (step!=offer.Step) return;
        if(choice==BattleReward.NoticeDone)
        {
            if(!offer.Finished || offer.Notices.Length==0) return;
            // Publish that the notices are cleared so the guest can tell whether
            // the host still has a reward step before showing the waiting prompt.
            offer.Notices=Array.Empty<BattleNotice>();
            offers[owner]=offer;
            room.CaptureHero(run,phase:"reward",rewards:offers,operation:$"notice/{basis.Attempt}/{owner}/{step}");
            return;
        }
        var players=(HeroMeta[])pair.Store.Current!.Players.Clone();
        using (HeroOwnerScope.Enter(run,actor,run.BattleFacts[actor-1]))
        {
            var d=Player.Data;
            if (offer.Choice==-2)
            {
                bool all=choice==BattleReward.TakeAll && offer.HasAll && offer.Items.Length>0;
                if(choice!=-1 && !all && !offer.Items.Contains(choice)) return;
                offer.Choice=choice;
                if(all)
                {
                    d.全都要次数--;
                    d.NotAll=false;
                    foreach (int item in offer.Items) Grant(owner,item);
                }
                else if(choice>=0) Grant(owner,choice);
                else if(offer.Exchange>0) HoreModeSettings.Instance.CoinInner+=offer.Exchange;
            }
            else if (offer.EquipPrompt!=0)
            {
                if(choice!=BattleReward.Equip) return;
                if (equip && replacement[owner] is { } card && d.CurKnapsack.Contains(card))
                {
                    int slot = EquipSlot(d, card.ID);
                    if (slot==2) d.CurEquipSpellCards[slot]=card;
                    else if (slot>=0) SecretDoorLoadout.AutoEquip(d,card);
                }
                replacement[owner]=null;
                offer.EquipPrompt=0;
            }
            else if (offer.ExtraItem>=0)
            {
                if(choice==offer.ExtraItem) Grant(owner,choice);
                else if(choice==-1) HoreModeSettings.Instance.CoinInner+=offer.ExtraExchange;
                else return;
                offer.ExtraItem=-1;
                offer.ExtraExchange=0;
            }
            else return;
            while (unequipped[owner].Count>0 && offer.EquipPrompt==0)
            {
                var item=unequipped[owner].Dequeue();
                int slot=EquipSlot(d,item.ID);
                if (slot>=0)
                {
                    replacement[owner]=item;
                    offer.EquipPrompt=slot<2 ? 110401 : d.CurEquipSpellCards[2].ID==0 ? 110402 : 110403;
                }
            }
            if(offer.EquipPrompt==0 && extra[owner].Count>0)
            {
                offer.ExtraItem=extra[owner].Dequeue();
                offer.ExtraExchange=Exchange(d,1);
            }
            if(offer.Finished) FinishPersonal(run,owner,offer);
            offer.Wallet=d.CoinInner;
            offer.Step++;
            players[owner]=HeroPairSession.Native(d);
        }
        offers[owner]=offer;
        if (!room.CaptureHero(run,phase:"reward",rewards:offers,operation:$"choice/{basis.Attempt}/{owner}/{offer.Step}",players:players)) return;
        if(offer.Finished && hammer[owner].Type==HoreModeSettings.万宝槌奖励类型.重生次数) run.Camp.Publish();
        if(actor==2) run.Trade.Changed(2);
    }

    private void Grant(int owner,int id)
    {
        bonusDraw=extra[owner];
        try {unequipped[owner].Enqueue(Player.AddItem(id,autoEquip:false));}
        finally {bonusDraw=null;}
    }

    private static int EquipSlot(PlayerData d,int id)
    {
        // This is an auto-equip offer, not permission to overwrite an occupied Q/E pair.
        if (id < 0 || id < 30 && !SecretDoorLoadout.CanAutoEquip(d, id))
            return -1;
        return id<30
        ? d.CurEquipSpellCards[0].ID<0 ? 0 : d.CurEquipSpellCards[1].ID<0 ? 1 : -1
        : DataMgr.PropsDic[id].type==1 ? 2 : -1;
    }

    private static void RemoveSpentCards(PlayerData d, bool beforeChoice, bool usedDreamDiary)
    {
        // Native HeroModeBattleAfter preserves Secret Door even at zero charges.
        foreach (var card in d.CurRealEquipSpellCards)
        {
            if (card.ID < 0 || card.ID == SecretDoorLoadout.CardId || card.ID > (beforeChoice ? 29 : 30)) continue;
            if (card.Times1 > 0 && !(beforeChoice && card.ID == 23 && usedDreamDiary)) continue;
            d.CurKnapsack.Remove(card);
            d.CurSpellCard.Remove(card);
            card.ID = -1;
        }
    }

    private static int Exchange(PlayerData d,int count)
    {
        var settings=HoreModeSettings.Instance;
        return (int)((settings.SellBase+count*settings.SellPerItem)*d.局内代币获取倍率*d.放弃物品奖励倍率);
    }

    private void FinishPersonal(HeroRun run,int owner,BattleReward offer)
    {
        var d=Player.Data;
        var notices=new List<BattleNotice>();
        if(offer.Choice==BattleReward.TakeAll) AddCurse(notices,56353025);
        if(curse[owner])
        {
            d.战后诅咒剩余次数--;
            AddCurse(notices,56353025);
        }
        RemoveSpentCards(d, beforeChoice:false, usedDreamDiary:false);
        ApplyHammer(run,hammer[owner],notices);
        if(d.随机三张符卡次数加1==1f)
        {
            d.CurKnapsack.Shuffle();
            foreach(var card in d.CurKnapsack.Where(card=>card.ID<30).Take(3))
            {
                if(d.CurEquipSpellCards.Contains(card)) card.Times1++;
                card.Times++;
            }
        }
        if(d.战后等级换代币比例!=0 && d.HeroLevel!=0)
        {
            int level=d.HeroLevel, coins=level*d.战后等级换代币比例;
            d.CoinInner+=coins;
            d.HeroLevel=0;
            notices.Add(new BattleNotice {Text=110510,Value=level,Extra=coins});
        }
        foreach(var card in d.CurEquipSpellCards) card.Times=card.Times1;
        offer.Notices=notices.ToArray();
    }

    private void Advance(HeroRun run,BattleReward[] offers)
    {
        if (advancing || run.Leaving || Plugin.Instance.LeavingRoom || CoopSession.HeroInFlow!=run ||
            offers.Any(reward=>!reward.Finished || reward.Notices.Length>0)) return;
        if (ActorContexts.Primary is not { Id:1, CanSample:true } host)
        {
            Plugin.Log.LogError("HERO lost P1 before returning to camp");
            Plugin.Instance.LeaveRoom();
            return;
        }
        advancing=true;
        if(waitingPrompt) waitingPrompt!.gameObject.SetActive(false);
        using (host.Enter())
        {
            run.Personal(2).重开次数=run.Shared.重开次数;
            DataMgr.NextLevel();
            BaseSingleTon<BattleManager>.Instance.GotoIntermission(battle:true);
        }
    }

    private static void AddCurse(List<BattleNotice> notices,int text)
    {
        var d=Player.Data;
        // RandomGetZuZhou recursively retries a failed condition. After
        // Take All, the only remaining curses may all be ineligible.
        var choices=HoreModeSettings.Instance.诅咒道具ID数组.Where(row=>!d.CurKnapsack.Any(item=>item.ID==row.ID));
        foreach(var curse in HeroTrade.DrawWithoutReplacement(choices,row=>row.Weight))
        {
            if(!string.IsNullOrEmpty(curse.Condition) && !ToolFun.ExecuteJudgeEvents(curse.Condition)) continue;
            d.Zuzhou.Add(Player.AddItem(curse.ID,null,true,d.永久诅咒,curse.MaxTimes));
            notices.Add(new BattleNotice {Text=text,Value=curse.ID});
            return;
        }
        Plugin.Log.LogWarning("HERO no eligible curse remains for this owner");
    }

    private static HoreModeSettings.万宝槌奖池 DrawHammer(PlayerData d)
    {
        if(d.万宝槌==0) return default;
        var settings=HoreModeSettings.Instance;
        // Keep the native removal criterion without recursively rerolling it.
        if(d.CurKnapsack.Any(item=>item.ID is >=320 and <=350)) return settings.GetWBCAward();
        var choices=settings.WBCDatas.Where(row=>row.Type!=HoreModeSettings.万宝槌奖励类型.移除全部诅咒);
        return HeroTrade.DrawWithoutReplacement(choices,row=>row.Weight).FirstOrDefault();
    }

    private static void ApplyHammer(HeroRun run,HoreModeSettings.万宝槌奖池 award,List<BattleNotice> notices)
    {
        var d=Player.Data;
        switch(award.Type)
        {
            case HoreModeSettings.万宝槌奖励类型.None:
                return;
            case HoreModeSettings.万宝槌奖励类型.局内代币:
                d.CoinInner+=award.Count;d.CoinInner1=d.CoinInner;
                break;
            case HoreModeSettings.万宝槌奖励类型.生命雪花:
                if(d.勇者模式禁疗==0) d.HeroHp=Mathf.Clamp(d.HeroHp+award.Count,0,d.勇者模式血量上限);
                break;
            case HoreModeSettings.万宝槌奖励类型.勇气等级:
                d.HeroLevel=Mathf.Clamp(d.HeroLevel+award.Count,0,Mathf.Min(d.勇者模式等级上限,d.勇者模式等级上限1));
                break;
            case HoreModeSettings.万宝槌奖励类型.商店免费刷新次数:
                d.RefreshTime+=award.Count;
                break;
            case HoreModeSettings.万宝槌奖励类型.移除全部诅咒:
                var items=BaseSingleTon<ConfigManager>.Instance.cfgShopItem;
                foreach(var item in d.CurKnapsack.Where(item=>items[item.ID].type==4).ToArray())
                    HoreModeSettings.Instance.RemoveProp(item);
                d.Zuzhou.Clear();d.ZuZhouCopy.Clear();
                break;
            case HoreModeSettings.万宝槌奖励类型.重生次数:
                run.Shared.重开次数+=award.Count;
                run.Personal(2).重开次数=run.Shared.重开次数;
                break;
            case HoreModeSettings.万宝槌奖励类型.获得随机诅咒:
                AddCurse(notices,30002);
                return;
            case HoreModeSettings.万宝槌奖励类型.包内符卡次数加一:
                ToolFun.ExecuteEvents("【符卡次数，1】");
                break;
        }
        int message=award.Type==HoreModeSettings.万宝槌奖励类型.包内符卡次数加一?30017:30010+(int)award.Type;
        notices.Add(new BattleNotice {Text=message});
    }

    private string displayedAttempt="";
    private bool summaryOpen, itemsOpen, guestBackdrop, previousMaskVisible;
    private int noticeIndex;
    private int presentedStep;
    private bool noticeAcknowledged, advancing;
    private Text? waitingPrompt;
    private Color previousMaskColor;
    internal BattleReward? DisplayCalculation;

    internal void Present(NetworkSession room)
    {
        if(room!=NetworkSession.Instance || !room.Connected || Plugin.Instance.LeavingRoom) return;
        var pair=room.Pair!;
        var basis=pair.Store.Current?.Open;
        // Adopt can advance the in-memory choice before its write finishes.
        if(basis?.Phase!="reward" || basis.Ending!=null || pair.DurableRevision < pair.Store.Lines.Count) return;
        var offer=basis.Rewards![pair.Store.Index(pair.Local)];
        if(offer.Choice!=-2)
        {
            var modal=DynamicPanel.Instance;
            if(modal.ExistFrame || modal.ExistTC || modal.ExistTeaching || modal.BtnClickCD>0) return;
            if(presentedStep!=offer.Step)
            {
                HidePages();
                presentedStep=offer.Step;
                if(!room.Host)
                {
                    var d=CoopSession.RequireHeroFlow().Personal(2);
                    d.CoinInner=d.CoinInner1=offer.Wallet;
                }
                if(offer.EquipPrompt!=0)
                {
                    var run=CoopSession.HeroInFlow;
                    void Reply(bool equip)
                    {
                        if(run!=null && CoopSession.HeroInFlow==run && run.Camp.Phase==CampPhase.Rewards &&
                            pair.Store.Current?.Open?.Attempt==basis.Attempt && LocalOffer(room)?.Step==offer.Step)
                            Local(BattleReward.Equip,equip);
                    }
                    HeroConfirmation.Show(offer.EquipPrompt,Reply);
                    return;
                }
                if(offer.ExtraItem>=0)
                {
                    ShowItems(new[]{offer.ExtraItem},offer.ExtraExchange,false);
                    return;
                }
            }
            if(!offer.Finished) return;
            if(offer.Notices.Length==0)
            {
                // GotoIntermission waits for BtnClickCD in an uncancellable
                // async callback. Only enter it from the live rewards tick,
                // after the last choice is durable and the modal has closed.
                if(room.Host) Advance(CoopSession.RequireHeroFlow(),basis.Rewards!);
                return;
            }
            if(noticeAcknowledged) return;
            if(noticeIndex<offer.Notices.Length) ShowNotice(offer.Notices[noticeIndex++]);
            else {noticeAcknowledged=true;Local(BattleReward.NoticeDone);}
            return;
        }
        if(displayedAttempt==basis.Attempt) return;
        displayedAttempt=basis.Attempt;
        noticeIndex=0;
        presentedStep=0;
        noticeAcknowledged=advancing=false;
        if(!room.Host)
        {
            var run=CoopSession.RequireHeroFlow();
            run.Bind(2);
            ShowGuestBackdrop();
            run.Personal(2).CoinInner=run.Personal(2).CoinInner1=offer.Wallet;
            run.Personal(2).MultiplyingPower=offer.Multiplier;
        }
        var page=JieSuan_Temp.Instance;
        DisplayCalculation=offer;
        try {page.InitItem();} finally {DisplayCalculation=null;}
        summaryOpen=true;
        page.RealShow();
    }

    internal void PresentWaitingPrompt(HeroRun run,NetworkSession? room)
    {
        bool waiting=false;
        if(run.Camp.Phase==CampPhase.Rewards && !advancing && !summaryOpen && !itemsOpen &&
            room?.Pair is HeroPairSession pair && pair.Store.Current?.Open is {Phase:"reward"} basis)
        {
            var offer=basis.Rewards![pair.Store.Index(pair.Local)];
            var modal=DynamicPanel.Instance;
            bool finished=offer.Finished && presentedStep==offer.Step && (offer.Notices.Length==0 || noticeAcknowledged);
            if(!room.Host && finished)
            {
                var hostOffer=basis.Rewards[pair.Owner(1)];
                advancing=hostOffer.Finished && hostOffer.Notices.Length==0;
            }
            // The native tip releases ExistFrame before its closing animation ends.
            bool tipFading=modal.TipFrameGo && modal.TipFrameGo.activeInHierarchy && modal.TipFrameGo.transform.localScale.x>0f;
            waiting=finished && !advancing && !modal.ExistFrame && !modal.ExistTC && !modal.ExistTeaching &&
                !tipFading && !LoadingPanel.Instance.gameObject.activeInHierarchy;
        }
        if(waiting && !waitingPrompt)
        {
            var label=DynamicPanel.Instance.NpcTip;
            if(!label || !label.font) return;
            var font=label.font;
            string message=font.HasCharacter('…') ? "等待另一名玩家选择道具…" : "等待另一名玩家选择道具...";
            if(!message.All(font.HasCharacter))
            {
                message=CoopText.Get("boss.waitForPeer");
                if(!message.All(font.HasCharacter)) return;
            }

            var ui=UIMgr.Instance;
            var prompt=new GameObject("HeroRewardWaitingPrompt",typeof(RectTransform),typeof(Text));
            var rect=(RectTransform)prompt.transform;
            // Both backdrops are children of the native Canvas, before loading and popup UI.
            rect.SetParent(ui.transform,false);
            rect.SetSiblingIndex(Mathf.Max(ui.DefeatMask.transform.GetSiblingIndex(),ui.SceneMask.transform.GetSiblingIndex())+1);
            rect.sizeDelta=new Vector2(800,90);
            waitingPrompt=prompt.GetComponent<Text>();
            waitingPrompt.font=font;
            waitingPrompt.text=message;
            waitingPrompt.fontSize=42;
            waitingPrompt.alignment=TextAnchor.MiddleCenter;
            waitingPrompt.color=Color.white;
            waitingPrompt.raycastTarget=false;
        }
        if(waitingPrompt && waitingPrompt!.gameObject.activeSelf!=waiting)
            waitingPrompt.gameObject.SetActive(waiting);
    }

    private static void ShowNotice(BattleNotice notice)
    {
        var cfg=BaseSingleTon<ConfigManager>.Instance;
        var modal=DynamicPanel.Instance;
        int language=(int)BaseMonoSingleTon<GameManager>.Instance.LanguageId;
        if(notice.Text is 56353025 or 30002)
            modal.ShowAlert(notice.Text,null,pause:false,new object[]{cfg.cfgText[cfg.cfgProps[notice.Value].effectIntroduce].contents[language]});
        else if(notice.Text==110510)
            modal.ShowTipFrame(notice.Text,()=>{},-1f,false,true,new object[]{notice.Value,notice.Extra});
        else modal.ShowTipFrame(30001,()=>{},-1f,false,true,new object[]{cfg.cfgText[notice.Text].contents[language]});
    }

    internal void Next()
    {
        if(!summaryOpen || JieSuan_Temp.Instance.CantOprate || LocalOffer(NetworkSession.Instance) is not BattleReward offer) return;
        HidePages();
        if(offer.Items.Length==0) {Local(-1);return;}
        ShowItems(offer.Items,offer.Exchange,offer.HasAll);
    }

    private void ShowItems(int[] ids,int exchange,bool all)
    {
        var page=AwardPanel1.Instance;
        page.InitItem(1,all?3:ids.Length,ids.Select(id=>BaseSingleTon<ConfigManager>.Instance.cfgShopItem[id]).ToList());
        page.Number.text="+"+exchange;
        page.AllButtom.SetActive(all);
        page.Bg.sizeDelta=new Vector2(page.Bg.sizeDelta.x,all?477f:300f);
        itemsOpen=true;
        page.RealShow();
    }

    internal void Pick(int slot)
    {
        var panel=AwardPanel1.Instance;
        if(!itemsOpen || panel.CantOprate || DynamicPanel.Instance.ExistFrame || DynamicPanel.Instance.ExistTeaching || DynamicPanel.Instance.ExistTC) return;
        if(LocalOffer(NetworkSession.Instance) is not BattleReward offer) return;
        if(offer.Choice!=-2 && (offer.ExtraItem<0 || presentedStep!=offer.Step)) return;
        if(slot==BattleReward.TakeAll)
        {
            if(offer.Choice!=-2 || !offer.HasAll) return;
            AudioMgr.PlaySoundGP(HoreModeSettings.Instance.GetAudioClip(HoreModeSettings.Instance.全都要));
            HidePages();Local(BattleReward.TakeAll);return;
        }
        if(offer.ExtraItem<0 && slot>=offer.Items.Length) return;
        int id=slot<0 ? -1 : offer.ExtraItem>=0 ? offer.ExtraItem : offer.Items[slot];
        HidePages();Local(id);
    }

    internal void ShowGuestBackdrop()
    {
        if(guestBackdrop) return;
        var mask=UIMgr.Instance.DefeatMask;
        previousMaskVisible=mask.gameObject.activeSelf;previousMaskColor=mask.color;
        guestBackdrop=true;mask.color=Color.black;mask.gameObject.SetActive(true);
    }

    internal void Close()
    {
        advancing=true;
        if(waitingPrompt)
        {
            waitingPrompt!.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(waitingPrompt.gameObject);
            waitingPrompt=null;
        }
        HidePages();
        if(!guestBackdrop) return;
        guestBackdrop=false;
        var mask=UIMgr.Instance.DefeatMask;
        mask.color=previousMaskColor;mask.gameObject.SetActive(previousMaskVisible);
    }
    private void HidePages()
    {
        if(summaryOpen) HeroTrade.ClosePage(JieSuan_Temp.Instance);
        if(itemsOpen) HeroTrade.ClosePage(AwardPanel1.Instance);
        summaryOpen=itemsOpen=false;
    }
}

[HarmonyPatch]
internal static class HeroDreamDiary
{
    private static MethodBase TargetMethod() => AccessTools.Method(typeof(PlayerNormal),"ReleaseSkill")
        .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType.GetMethod("MoveNext",BindingFlags.Instance|BindingFlags.NonPublic);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var used=AccessTools.Field(typeof(BattleManager),nameof(BattleManager.用过梦日记));
        foreach(var op in code)
        {
            if(op.StoresField(used))
            {
                op.opcode=OpCodes.Call;
                op.operand=AccessTools.Method(typeof(HeroDreamDiary),nameof(MarkUsed));
            }
            yield return op;
        }
    }

    private static void MarkUsed(BattleManager battle,bool used)
    {
        if(HeroOwnerScope.ActiveFacts is { } facts) facts.UsedDreamDiary=used;
        else if(CoopSession.HeroHooksActive &&
            (ActorContexts.Current ?? (HeroDualCombatBridge.DualActive ? ActorContexts.Primary : null)) is CoopActor actor)
            actor.UsedDreamDiary=used;
        else battle.用过梦日记=used;
    }
}

[HarmonyPatch(typeof(JieSuan_Temp),nameof(JieSuan_Temp.Calc))]
internal static class HeroRewardBreakdown
{
    private static bool Prefix(ref List<int> __result)
    {
        if(CoopSession.HeroInFlow?.Rewards.DisplayCalculation is not BattleReward offer) return true;
        __result=offer.Breakdown.ToList();
        return false;
    }
}

[HarmonyPatch(typeof(JieSuan_Temp),nameof(JieSuan_Temp.Close))]
internal static class HeroRewardContinue
{
    private static bool Prefix()
    {
        if(CoopSession.HeroInFlow is not HeroRun run || run.Camp.Phase!=CampPhase.Rewards) return true;
        run.Rewards.Next();
        return false;
    }
}

[HarmonyPatch(typeof(BattleManager),nameof(BattleManager.HeroModeBattleAfter))]
internal static class OrdinaryHeroVictory
{
    private static bool Prefix()
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        if (HeroDualCombatBridge.TerminalDecided || NetworkSession.Instance?.Connected != true) return false;
        if (HeroDualCombatBridge.DualActive && !Plugin.Instance.LeavingRoom && !run.Leaving &&
            HeroDualCombatBridge.TryHandleVictory(run,CoopSession.Host && DataMgr.Finish())) return false;
        if (!CoopSession.Host || Plugin.Instance.LeavingRoom || run.Leaving) return false;
        if (DataMgr.Finish()) {run.Endgame.Conclude(run,"victory");return false;}
        run.Rewards.Complete(run);
        return false;
    }
}

// The native wallet tween resolves the ambient save on later frames, after the
// owner scope has closed. The personal HUD and reward page display the balance.
[HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.ShowCoin))]
internal static class HeroWalletDisplay
{
    private static bool Prefix()
    {
        if (!CoopSession.HeroHooksActive) return true;
        var d=BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data;
        d.CoinInner1=d.CoinInner;
        return false;
    }
}

[HarmonyPatch(typeof(JieSuan_Temp),"A78")]
internal static class PersonalPropAward
{
    private static void Prefix(JieSuan_Temp __instance, out (HeroAwardBinding Binding, CoopActor? Actor) __state)
    {
        var owner=HeroOwnerScope.ActiveOwner;
        var facts=HeroOwnerScope.ActiveFacts;
        CoopActor? actor=null;
        if (owner is { } bound)
        {
            if (bound.OwnerId<=ActorContexts.Actors.Count) actor=ActorContexts.Actors[bound.OwnerId-1];
        }
        else if (CoopSession.HeroHooksActive) actor=ActorContexts.Current ?? ActorContexts.Primary;
        __state=(new HeroAwardBinding(facts,actor?.HeroPropAward,__instance.PropAward,HeroOwnerScope.BindOnly),actor);
        __instance.PropAward=__state.Binding.Installed;
    }
    private static Exception? Finalizer(JieSuan_Temp __instance, Exception? __exception,
        (HeroAwardBinding Binding, CoopActor? Actor) __state)
    {
        __instance.PropAward=__state.Binding.Finish(__instance.PropAward,__exception==null,out var award);
        if (award.HasValue && __state.Actor is { } actor) actor.HeroPropAward=award.Value;
        return __exception;
    }
}

// Stop both sets of followers before the native scene exit destroys the player.
[HarmonyPatch(typeof(BattleManager),nameof(BattleManager.OnExit))]
internal static class HeroBattleActorExit
{
    private static void Prefix()
    {
        // The scene transition may already have reset the attempt and changed Level to -1.
        if (CoopSession.InHeroFlow && ActorContexts.Actors.Count == 1)
        {
            CoopSession.StopActors();
            ActorContexts.Reset();
            return;
        }
        if (!CoopSession.Host || CoopSession.HeroInFlow is not HeroRun run || run.Level<0 || ActorContexts.Actors.Count!=2) return;
        CoopSession.StopBeforeNativeClear();
    }
}

[HarmonyPatch(typeof(DataMgr),nameof(DataMgr.RealNextLevel))]
internal static class HeroNextSnapshot
{
    private static void Prefix()
    {
        if (!CoopSession.Host || CoopSession.HeroInFlow is not HeroRun run || run.Shared.Out.Count==0) return;
        var d=run.Personal(2);
        d.CurTaskID=run.Shared.CurTaskID;
        d.CurDataIndex=run.Shared.CurDataIndex;
        d.CurData3=run.Shared.CurData3;
        HeroEndgame.SavePersonalSnapshot(d);
    }
}

// Boss.Start sets both grade flags together before the first stage. The native
// assignment targets the ambient Player, while each actor owns its later hits.
[HarmonyPatch(typeof(Boss),"Start")]
internal static class HeroGradeStart
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach (var instruction in code)
        {
            yield return instruction;
            if (instruction.StoresField(AccessTools.Field(typeof(Player),nameof(Player.AllStageNoKill))))
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroGradeStart),nameof(InitializeGuest)));
        }
    }
    private static void InitializeGuest()
    {
        if (!CoopSession.HeroHooksActive || ActorContexts.Actors.Count!=2) return;
        int hit=Player.AllStageNoHit, evade=Player.AllStageNoKill;
        using(ActorContexts.Actors[1].Enter()) { Player.AllStageNoHit=hit; Player.AllStageNoKill=evade; }
    }
}

// Boss.Next awards each completed stage through one Player.Instance setter.
[HarmonyPatch]
internal static class HeroStageExperience
{
    private static MethodBase TargetMethod()=>AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(Boss),"Next"));
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(AccessTools.PropertySetter(typeof(Player),nameof(Player.CurExp))))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=AccessTools.Method(typeof(HeroStageExperience),nameof(Grant));
            }
            yield return instruction;
        }
    }
    private static void Grant(Player player,float next)
    {
        if (!CoopSession.HeroHooksActive && !HeroDualCombatBridge.ArenaActive) { player.CurExp=next; return; }
        float gain=next-player.CurExp;
        foreach (var actor in ActorContexts.Actors)
            using(actor.Enter()) actor.Player.CurExp+=gain;
        if (HeroDualCombatBridge.HostSingleP1Active) HeroDualCombatSync.CreditStage(gain);
    }
}

// AA38 sells immediately outside combat. During combat it queues the ID
// for settlement. In both paths removeEffect runs before the bag is updated.
[HarmonyPatch(typeof(HoreModeSettings),"AA38")]
internal static class HeroEventItemRemoval
{
    private static readonly HashSet<Prop> removing=new();

    internal static bool Consume(int id)
    {
        var data=BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data;
        var item=data.CurKnapsack.FindLast(p=>p.ID==id);
        if(item==null || !removing.Add(item)) return false;
        try
        {
            HoreModeSettings.Instance.Sell(id,0);
            data.Zuzhou.Remove(item);
            return true;
        }
        finally { removing.Remove(item); }
    }

    private static void Sell(HoreModeSettings settings,int id,int price,bool onlyId)
    {
        if(CoopSession.HeroHooksActive) Consume(id);
        else settings.Sell(id,price,onlyId);
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) =>
        Transpilers.MethodReplacer(code,
            AccessTools.Method(typeof(HoreModeSettings),nameof(HoreModeSettings.Sell),new[]{typeof(int),typeof(int),typeof(bool)}),
            AccessTools.Method(typeof(HeroEventItemRemoval),nameof(Sell)));
}

// Both courage bonuses index the number of equipped cards minus one.
// All slots can be empty. Level and coin bonuses also use finite tables.
[HarmonyPatch]
internal static class HeroBuffTiers
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertyGetter(typeof(Player),nameof(Player.ExpRate));
        yield return AccessTools.Method(typeof(Player),nameof(Player.Add),Type.EmptyTypes);
        yield return AccessTools.PropertyGetter(typeof(Player),nameof(Player.SSBSSDJGL));
        yield return AccessTools.PropertyGetter(typeof(Player),"DamageRateBeforeTest");
    }

    private static float Bonus(List<float> tiers,int index)
    {
        if (!CoopSession.HeroHooksActive) return tiers[index];
        if (index<0 || tiers==null || tiers.Count==0) return 0;
        return tiers[Math.Min(index,tiers.Count-1)];
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) =>
        Transpilers.MethodReplacer(code,AccessTools.PropertyGetter(typeof(List<float>),"Item"),
            AccessTools.Method(typeof(HeroBuffTiers),nameof(Bonus)));
}

[HarmonyPatch(typeof(Player),nameof(Player.Init))]
internal static class HeroGuestBattleGrowth
{
    // The camp level setter can write the fresh instance's zero back to the
    // owner's save before the next native instruction reads its experience.
    private static float SavedCampExp() => !CoopSession.HeroHooksActive ? 0 : Player.Data.HeroExp;
    private static float CampInput(PlayerData data,float saved) => !CoopSession.HeroHooksActive ? data.HeroExp : saved;
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,ILGenerator generator)
    {
        var saved=generator.DeclareLocal(typeof(float));
        yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroGuestBattleGrowth),nameof(SavedCampExp)));
        yield return new CodeInstruction(OpCodes.Stloc,saved);
        var exp=AccessTools.Field(typeof(PlayerData),nameof(PlayerData.HeroExp));
        foreach (var instruction in code)
        {
            if (!instruction.LoadsField(exp)) {yield return instruction; continue;}
            instruction.opcode=OpCodes.Ldloc; instruction.operand=saved;
            yield return instruction;
            yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroGuestBattleGrowth),nameof(CampInput)));
        }
    }
    private static bool Prefix(Player __instance,out (bool,float,int,int,float) __state)
    {
        __state=default;
        if (CoopSession.HeroInFlow is not HeroRun run || run.Level<0) return true;
        if (HeroDualCombatBridge.GuestNeedsInitGate(run)) return false;
        if (HeroDualCombatBridge.PreparingGuest) run.Bind(2);
        else
        if (ActorContexts.Resolve(__instance)?.Id!=2) return true;
        var battle=BaseSingleTon<BattleManager>.Instance;
        __state=(true,battle.CurHp,battle.CurHpClip,battle.CurLevel,battle.CurExp);
        var d=run.Personal(2);
        // Again increments only the shared counter. On the host, P2's
        // Player.Init also uses it for item 441 (蓬莱玉枝). A local guest
        // already received the same value in the combat init payload.
        if (CoopSession.Host) d.本关死亡次数=run.Shared.本关死亡次数;
        battle.CurHp=d.CurHp1; battle.CurHpClip=d.CurHpClip1;
        battle.CurLevel=d.CurLevelSave1; battle.CurExp=d.CurExp1;
        return true;
    }
    private static Exception? Finalizer(Exception? __exception,(bool,float,int,int,float) __state)
    {
        if (__state.Item1)
        {
            var battle=BaseSingleTon<BattleManager>.Instance;
            (_,battle.CurHp,battle.CurHpClip,battle.CurLevel,battle.CurExp)=__state;
        }
        return __exception;
    }
}
