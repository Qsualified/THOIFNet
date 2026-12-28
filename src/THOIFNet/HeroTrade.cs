using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using DG.Tweening;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using Rabi;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace THOIFNet;

internal enum TradePage : byte { None, Inner, Outer, Bag, Service, Contract, Recycle, Sacrifice, Exchange, Aroma, Merge, OuterBag }
internal enum TradeOp : byte { Open, Close, Buy, Refresh, Lock, Equip, Upgrade, Bag, Back, TakePrize, SellPrize, Use, OpenMerge, MergeCards, SaveOuterLoadout }

internal sealed partial class HeroTrade
{
    private readonly TradePage[] pages=new TradePage[2], parents=new TradePage[2];
    private readonly uint[] revisions=new uint[2];
    private readonly InteractableObject?[] services=new InteractableObject?[2];
    private readonly int[] prompts=new int[2];
    private readonly Prop?[] replacement=new Prop?[2];
    private TradePage displayed;
    private readonly Queue<int[]>[] prizes={new(),new()};
    private static bool delivering;
    internal static bool Delivering => delivering && CoopSession.HeroHooksActive;
    internal void AddPrize(IEnumerable<RowCfgShopItem> rows)=>prizes[ActorContexts.Current!.Id-1].Enqueue(rows.Select(r=>r.id).ToArray());
    private bool prizeVisible;
    private NewPanelBase? guestClosing;
    private GameObject? serviceWallet,serviceHealth;
    private bool pending;
    private int pendingHostPurchase;
    private (FuKaDaoJuPanel Panel,PlayerData Data,List<Prop> Cards,List<Prop> Props)? beforeOuterBag;
    private const int OuterSlots=4;
    private bool guestInventorySent, guestInventoryReady, previewingBag;
    private float nextGuestHud;
    private uint hudVisit;
    internal bool GuestInventoryReady => guestInventoryReady;
    internal bool Awaiting=>pending || pendingHostPurchase!=0;
    internal uint LocalRevision=>revisions[Local];
    internal bool Rendering { get; private set; }
    internal TradePage LocalPage=>displayed;
    private bool introShop;

    internal void AdoptIntroShop()
    {
        if (Rendering || displayed != TradePage.None || pages[0] != TradePage.None) return;
        introShop = true;
        pages[0] = displayed = TradePage.Outer;
    }

    internal int BusyMask=>(pages[0]==TradePage.None?0:1)|(pages[1]==TradePage.None?0:2);
    private static HeroRun Run=>CoopSession.RequireHeroFlow();
    private static NetworkSession Room=>NetworkSession.Instance!;
    private static int Local=>Room.Host?0:1;
    // IntermissionManager names each instance with its configured row. Several camp rows
    // reuse a prefab, whose serialized enum can still identify the base variant.
    internal static int NpcId(InteractableObject npc)=>int.TryParse(npc.name,out var row)?row:(int)npc.enumInteractableObject;
    internal static bool Merchant(int id)=>id is 3000 or 3001;
    internal static bool Supported(int id)=>Merchant(id) || id is 3010 or >=3020 and <=3022 or >=3030 and <=3032 or >=3040 and <=3042 or >=3050 and <=3052 or >=3060 and <=3062 or >=3070 and <=3072 or >=3080 and <=3082 or >=3090 and <=3092 or >=3100 and <=3102 or >=3110 and <=3112 or 4000 or 4005 or 4010 or 4020 or 4030;
    internal static bool InteractPressed=>UnityEngine.Input.GetKeyDown(KeyCode.W) || UnityEngine.InputSystem.Gamepad.current?.buttonSouth.wasPressedThisFrame==true;

    internal bool Input(NetworkSession room)
    {
        if (greeting && (InteractPressed || UnityEngine.Input.GetKeyDown(KeyCode.Space) ||
            UnityEngine.Input.GetKeyDown(KeyCode.Return))) AdvanceGreeting();
        if (pending || displayed!=TradePage.None) return true;
        if (!room.Host && InteractPressed && Run.Camp.GuestOutline>=0 && Run.Camp.GuestOutline!=CampCompass.Id && !Run.Camp.GuestNearLift)
        { Request(TradeOp.Open,Run.Camp.GuestOutline); return true; }
        return false;
    }
    internal void ToggleBag()
    {
        var modal=DynamicPanel.Instance;
        if (Plugin.Instance.Paused || CoopSession.Starting || (Room.Host?HeroModePerformance.Performance:Run.FixedView.CampCameraLocked) ||
            modal.ExistFrame || modal.ExistTeaching || modal.ExistTC || prizeVisible) return;
        if (displayed==TradePage.OuterBag) FuKaDaoJuPanel.Instance.ClosePanel();
        else if (displayed==TradePage.Bag) Request(TradeOp.Close);
        else if (displayed is TradePage.None or TradePage.Inner or TradePage.Outer &&
            (displayed!=TradePage.None || Run.Camp.FreeToInteract(Run,Local+1) ||
                (Run.Camp.Waiting&(1<<Local))!=0))
            Request(TradeOp.Bag);
    }
    internal void Request(TradeOp op,int arg=0,int[]? cards=null)
    {
        if (Rendering || Awaiting || Plugin.Instance.LeavingRoom || CoopSession.HeroInFlow?.Trade!=this ||
            Run.Leaving || NetworkSession.Instance is not { Connected:true }) return;
        if (Room.Host) Act(1,revisions[0],op,arg,cards);
        else
        {
            pending=true;
            if(op==TradeOp.Bag && guestInventoryReady && displayed==TradePage.None && !CampCompass.FirstCamp(Run) &&
                Run.Camp.Phase==CampPhase.Free && (Run.Camp.Waiting&2)==0 && !Run.FixedView.CampCameraLocked)
            {
                // Show the inventory while the host confirms that the bag opened.
                previewingBag=true;
                pages[1]=TradePage.Bag;
                Run.Bind(2);
                Present(TradePage.Bag,View.From(Run.Personal(2),false,null));
            }
            Room.Send(Message.TradeAction,w=>{
                w.Put(Room.Epoch);w.Put(Run.Camp.Visit);w.Put(Run.Camp.Cycle);w.Put(revisions[1]);w.Put((byte)op);w.Put(arg);
                if(cards!=null) w.PutArray(cards);
            });
        }
    }
    internal static int Price(PlayerData d,int i)
    {
        if (d.FreeTimes>0 || d.免费商品ID==i) return 0;
        var row=Effective(d,i);
        int price=(int)(row.priceInside*d.局内商店价格倍率);
        return i==d.m_CurDisCountIndex?(int)(price*d.m_CurDiscount*d.局内商店价格倍率):price;
    }
    internal static RowCfgShopItem Effective(PlayerData d,int i)=>d.Lock1[i]!=0 ?
        BaseSingleTon<ConfigManager>.Instance.cfgShopItem[d.Lock1[i]]:d.Items[i];
    private static int RefreshCost(PlayerData d)
    {
        var costs=HoreModeSettings.Instance.刷新消耗;
        return d.RefreshTime>0?0:costs[Math.Min(costs.Count-1,d.当前刷新次数)];
    }

    private static void Roll(PlayerData d,bool first)
    {
        if (first)
        {
            if (d.Lock1.Count!=3) d.Lock1=new List<int>{0,0,0};
            d.OldItems=new List<int>();
            d.当前刷新次数=0;
        }
        d.AlreadyBuy=new List<int>{0,0,0};
        var types=HoreModeSettings.Instance.GetType(Mathf.Clamp(3+d.ExtraItemCount,1,3),isShop:true);
        d.Items=AwardPanel1.Instance.GetItems(types,shop:true,null,null,d.Lock1.Where(id=>id!=0).ToList());
        // Use the native discount, free-slot and old-item draw. Stop at the first render loop.
        NativeShopRoll.Roll(ShopInner.Instance,d.Items,false,false);
        d.AreadyRefresh=true;
    }

    internal void Act(int actor,uint revision,TradeOp op,int arg,int[]? cards=null)
        =>ApplyTrade(actor,revision,op,arg,cards,null);

    private void ApplyTrade(int actor,uint revision,TradeOp op,int arg,int[]? cards,Opening? arrived)
    {
        var camp=Run.Camp;
        if (!Room.Connected || Run.Leaving || Plugin.Instance.LeavingRoom) return;
        int i=actor-1;
        // Scripted ShopOut holds the intro until its native close callback.
        // Keep P2 locked while P1 uses the same purchase journal as usual.
        bool inIntroShop = introShop && actor == 1 && Room.Host &&
            pages[0] is TradePage.Outer or TradePage.OuterBag;
        if (camp.Phase!=CampPhase.Free || camp.CompassPending || Run.Level!=-1 || !Run.CampEntered || CoopSession.Starting ||
            ActorContexts.Actors.Count!=2 || (!ActorContexts.Actors[1].Ready && !inIntroShop) ||
            !ActorContexts.Actors[i].CanSample || ActorContexts.Actors[i].Dead)
        {
            // A guest can finish loading before the host's second actor. Release that request
            // without rendering an uninitialized wallet or replaying the input later.
            if (actor==2) Room.Send(Message.TradeState,w=>{
                w.Put(Room.Epoch);w.Put(camp.Visit);w.Put(camp.Cycle);w.Put(revision);
            });
            return;
        }
        if (revision!=revisions[i]) { Publish(actor); return; }
        var owner=ActorContexts.Actors[i];
        bool loadoutRejected=false;
        using(owner.Enter())
        {
            var d=owner.Data; var page=pages[i];
            int permanentCoins=d.CoinOut, unlocked=d.Unlock.Count;
            bool obtainedGem=d.得到过宝石;
            HeroMeta? purchase=null;
            bool accepted=true;
            if (openings[i] is { } opening)
            {
                // Only the host can finish the approach. A second Open or a delayed
                // option from a previous page cannot spend or open the station twice.
                if (op==TradeOp.Use && opening.CanAdvance) opening.Advance=true;
                if (arrived!=opening && op!=TradeOp.Close) { Publish(actor);return; }
                openings[i]=null;
                pages[i]=TradePage.None;
                if (arrived==opening && op==TradeOp.Open)
                {
                    if (Merchant(opening.Id))
                    {
                        pages[i]=d.Out.Count==0?TradePage.Outer:TradePage.Inner;
                        if (pages[i]==TradePage.Inner && !d.AreadyRefresh) Roll(d,true);
                    }
                    else OpenService(i,d,opening.Npc);
                }
            }
            else if (op==TradeOp.Equip && replacement[i]!=null && arg is 0 or 1)
            {
                var item=replacement[i]!;
                if (arg==1 && d.CurKnapsack.Contains(item))
                {
                    if (item.ID>=30) d.CurEquipSpellCards[2]=item;
                    else SecretDoorLoadout.AutoEquip(d,item);
                }
                replacement[i]=null;
            }
            else if (op==TradeOp.Equip && page==TradePage.Bag && replacement[i]==null && prizes[i].Count==0)
                ChangeEquipment(d,arg);
            else if (prizes[i].Count>0 && replacement[i]==null)
            {
                var rows=prizes[i].Peek();
                if (op==TradeOp.TakePrize && arg>=0 && arg<rows.Length)
                {
                    prizes[i].Dequeue();
                    int item=rows[arg];
                    Deliver(i,d,item);
                    if(item is 452 or 453 && DataMgr.GetItemCount(452)>0 && DataMgr.GetItemCount(453)>0)
                        mergePending[i]=true;
                }
                else if (op==TradeOp.SellPrize)
                {
                    prizes[i].Dequeue();
                    var settings=HoreModeSettings.Instance;
                    settings.CoinInner+=(int)((settings.SellBase+rows.Length*settings.SellPerItem)*d.局内代币获取倍率*d.放弃物品奖励倍率);
                }
            }
            else if (op==TradeOp.Open && page==TradePage.None && (camp.Bags&(1<<i))==0 &&
                CanApproach(owner) &&
                HeroCamp.Target(owner,arg,tradeOnly:true) is InteractableObject npc && npc.isActiveAndEnabled)
            {
                camp.Act(actor,CampAction.Cancel);
                if (NpcId(npc)==4000) OpenService(i,d,npc);
                else BeginOpening(i,npc);
            }
            else if (services[i] is not null && (op is TradeOp.Use or TradeOp.Refresh) &&
                (!services[i] || HeroCamp.Target(owner,NpcId(services[i]!),tradeOnly:true)!=services[i]))
                pages[i]=TradePage.None;
            else if (page==TradePage.Aroma && (op==TradeOp.Refresh || op==TradeOp.Use))
                AromaPurchase(d,op,arg);
            else if (op==TradeOp.Use && services[i] && page>=TradePage.Service) accepted=UseService(i,d,arg);
            else if (op==TradeOp.Bag && page<TradePage.Bag && replacement[i]==null)
            {
                parents[i]=page;
                // Before departure the shortcut edits the same permanent loadout as the outer shop.
                pages[i]=page==TradePage.Outer || page==TradePage.None && d.Out.Count==0
                    ?TradePage.OuterBag:TradePage.Bag;
                Player.StateDic[State.Static].OnEnter();
            }
            else if (op==TradeOp.OpenMerge && page==TradePage.Inner && replacement[i]==null)
            {
                pages[i]=TradePage.Merge;
            }
            else if (op==TradeOp.MergeCards && page==TradePage.Merge)
            {
                if (MergeSpellCards(d,cards!) && actor==1)
                    AudioMgr.PlaySound(HoreModeSettings.Instance.GetAudioClip(SpellCardMerge.Instance.合并音效));
            }
            else if (page==TradePage.OuterBag && op==TradeOp.SaveOuterLoadout)
            {
                purchase=OuterLoadout(d,cards!,out loadoutRejected);
                pages[i]=parents[i];
            }
            else if ((op==TradeOp.Close || op==TradeOp.Back) && page!=TradePage.None && page!=TradePage.OuterBag && replacement[i]==null)
            {
                pages[i]=page==TradePage.Bag?parents[i]:page==TradePage.Merge && op==TradeOp.Back?TradePage.Inner:TradePage.None;
            }
            else if (page==TradePage.Inner && replacement[i]==null)
            {
                if (op==TradeOp.Refresh && d.CoinInner>=RefreshCost(d))
                {
                    if (d.RefreshTime>0) d.RefreshTime--;
                    else {HoreModeSettings.Instance.CoinInner-=RefreshCost(d); d.当前刷新次数++;}
                    Roll(d,false);
                }
                else if (arg>=0 && arg<d.Items.Count && d.AlreadyBuy[arg]==0)
                {
                    int item=Effective(d,arg).itemID;
                    if (op==TradeOp.Lock)
                    {
                        d.Lock[arg]=1-d.Lock[arg];
                        d.Lock1[arg]=d.Lock[arg]==1?Effective(d,arg).id:0;
                    }
                    else if (op==TradeOp.Buy && d.CoinInner>=Price(d,arg))
                    {
                        int amount=Price(d,arg);
                        bool ticket=d.FreeTimes>0 && arg!=d.免费商品ID;
                        d.Items[arg]=Effective(d,arg);
                        d.AlreadyBuy[arg]=1; d.Lock[arg]=d.Lock1[arg]=0;
                        if (ticket)
                        {
                            var coupon=d.CurKnapsack.FirstOrDefault(p=>p.ID==417);
                            if (coupon!=null) HoreModeSettings.Instance.RemoveProp(coupon);
                            else d.FreeTimes--;
                        }
                        else HoreModeSettings.Instance.CoinInner-=amount;
                        Deliver(i,d,item);
                        d.OldItems.Remove(item);
                    }
                }
            }
            else if (page==TradePage.Outer && (op==TradeOp.Upgrade || op==TradeOp.Buy))
                purchase=Purchase(op,arg,d);
            if(openings[i]==null && ReadyToMerge(i,d)) MergeGems(i);
            if (purchase!=null || d.CoinOut!=permanentCoins || unlocked!=d.Unlock.Count || obtainedGem!=d.得到过宝石)
            {
                if (!Room.SaveHeroPurchase(actor,revisions[i],purchase??HeroPairSession.Native(d))) return;
                if(actor==1 && page is TradePage.Outer or TradePage.OuterBag)
                    pendingHostPurchase=Room.Pair!.Store.Lines.Count;
            }
            if (accepted && (op==TradeOp.Use || op==TradeOp.TakePrize || op==TradeOp.SellPrize || op==TradeOp.Equip) && page is >=TradePage.Service and <TradePage.Aroma && prizes[i].Count==0 && replacement[i]==null && prompts[i]==0)
                pages[i]=TradePage.None;
            // Leave the sale page before showing its station animation. The
            // queued prize is still owned and delivered by the same transaction.
            if(op==TradeOp.Use && page is TradePage.Exchange or TradePage.Sacrifice && prizes[i].Count>0)
                pages[i]=TradePage.Service;
            if(pages[i]==TradePage.None && cues[i] is {Pointer.Length:>0} wheel)
            {
                pages[i]=TradePage.Service;
                wheelEnds[i]=Time.time+wheel.Hold;
            }
            if (pages[i]==TradePage.None && page!=TradePage.None)
            {
                wheelEnds[i]=0;
                EndService(i);
                if (inIntroShop) introShop = false;
                else
                {
                    if(customers[i] is not null) ReleaseInteraction(i);
                    Player.StateDic[State.Normal].OnEnter();
                }
            }
            revisions[i]++;
        }
        camp.SetBag(actor,pages[i] is TradePage.Bag or TradePage.OuterBag);
        Publish(actor,loadoutRejected:loadoutRejected);
    }

    // The existing Equip argument carries a personal item ID or a source slot, plus the target slot.
    // Target 3 unloads a slot. Negative arguments identify moves from an equipped slot.
    internal void EquipFromBag(Prop item,int target)
    {
        var equipped=Run.Personal(Local+1).CurEquipSpellCards;
        if(target<0)
        {
            if(equipped.Any(p=>p.ID==item.ID && p.UniqueID==item.UniqueID)) return;
            if (item.ID==SecretDoorLoadout.CardId) target=0;
            else target=item.ID>30?2:equipped[0].ID==-1?0:equipped[1].ID==-1?1:-1;
        }
        if(target>=0 && (item.ID is >0 and <30 && target<2 || item.ID>30 && target==2))
            Request(TradeOp.Equip,item.UniqueID*4+target);
    }

    internal void MoveEquipment(int source,int target)=>Request(TradeOp.Equip,-1-(source*4+target));

    private static void ChangeEquipment(PlayerData data,int argument)
    {
        var equipped=data.CurEquipSpellCards;
        int packed=argument<0?-1-argument:argument;
        int target=packed%4, source=packed/4;
        if(argument<0)
        {
            if(source>2 || equipped[source].ID<=0) return;
            if(target==3 && !SecretDoorLoadout.RemoveIfOccupying(equipped,source,0))
                equipped[source]=new Prop(-1,0);
            else if(source<2 && target<2) (equipped[source],equipped[target])=(equipped[target],equipped[source]);
            return;
        }
        if(target==3) return;
        var item=target==2
            ?data.CurKnapsack.FirstOrDefault(p=>p.UniqueID==source && p.ID>30 &&
                DataMgr.PropsDic.TryGetValue(p.ID,out var prop) && prop.type==1)
            :data.CurSpellCard.FirstOrDefault(p=>p.UniqueID==source && p.ID is >0 and <30 &&
                (p.Times>0 || p.ID==SecretDoorLoadout.CardId));
        if(item==null) return;
        // A manual click or drag can replace both Q/E slots. An offer cannot.
        if(item.ID==SecretDoorLoadout.CardId)
        {
            SecretDoorLoadout.TryEquip(data,item);
            return;
        }
        for(int slot=0;slot<2;slot++)
            if(equipped[slot].ID==item.ID && equipped[slot].UniqueID==item.UniqueID) equipped[slot]=new Prop(-1,0);
        SecretDoorLoadout.RemoveIfOccupying(equipped,target,0);
        equipped[target]=item;
    }

    private static bool MergeSpellCards(PlayerData data,int[] indices)
    {
        if (indices.Length<2 || indices.Distinct().Count()!=indices.Length ||
            indices.Any(index=>index<0 || index>=data.CurKnapsack.Count)) return false;
        var cards=indices.Select(index=>data.CurKnapsack[index]).ToArray();
        var id=cards[0].ID;
        if (id<0 || id>=30 || cards.Any(card=>card.ID!=id)) return false;

        int times=cards.Sum(card=>card.Times);
        // Sell(Prop) removes the last copy of the ID from the bag. Remove the
        // selected instances from both lists so unselected duplicates survive.
        foreach(var card in cards)
        {
            data.CurSpellCard.Remove(card);
            HoreModeSettings.Instance.RemoveProp(card);
            for(int slot=0;slot<2;slot++)
                if(data.CurEquipSpellCards[slot]==card) data.CurEquipSpellCards[slot]=new Prop(-1,0);
        }
        var merged=Player.AddItem(id,autoEquip:false);
        SecretDoorLoadout.AutoEquip(data,merged);
        merged.Times=times;
        return true;
    }
    private void Deliver(int i,PlayerData d,int item)
    {
        delivering=true;
        try
        {
            var received=Player.AddItem(item,autoEquip:false);
            if (item<30 ? SecretDoorLoadout.CanAutoEquip(d,item) : DataMgr.PropsDic[item].type==1)
                replacement[i]=received;
        }
        finally {delivering=false;}
    }
    internal void SaveOuterLoadout()
    {
        var data=Run.Personal(Local+1);
        var slots=data.CurEquipSpellCards.Take(OuterSlots).Concat(data.CurEquipProps.Take(OuterSlots))
            .Select(item=>item.ID).ToArray();
        Request(TradeOp.SaveOuterLoadout,cards:slots);
    }

    private static HeroMeta? OuterLoadout(PlayerData data,int[] slots,out bool rejected)
    {
        rejected=true;
        var result=HeroPairSession.Native(data);
        var cards=slots.Take(OuterSlots).ToArray();
        var props=slots.Skip(OuterSlots).ToArray();
        if(cards.SequenceEqual(result.Cards) && props.SequenceEqual(result.Props)) {rejected=false;return null;}
        if(cards.Skip(result.CardSlots).Any(id=>id!=-1) || props.Skip(result.PropSlots).Any(id=>id!=-1) ||
            cards.Any(id=>id!=-1 && (!DataMgr.SpellCardDic.ContainsKey(id) || !result.Owned.Contains(id))) ||
            props.Any(id=>id!=-1 && (!DataMgr.PropsDic.ContainsKey(id) || !result.Owned.Contains(id)))) return null;
        var equippedCards=cards.Where(id=>id!=-1).ToArray();
        var equippedProps=props.Where(id=>id!=-1).ToArray();
        // The native outer bag stores two slot IDs but charges strength once.
        if(equippedCards.Contains(SecretDoorLoadout.CardId))
        {
            if(cards.Length<2 || cards[0]!=SecretDoorLoadout.CardId || cards[1]!=SecretDoorLoadout.CardId) return null;
            equippedCards=equippedCards.Skip(1).ToArray();
        }
        if(equippedCards.Distinct().Count()!=equippedCards.Length || equippedProps.Distinct().Count()!=equippedProps.Length ||
            equippedProps.Count(id=>DataMgr.PropsDic[id].type==1)>1) return null;
        var strength=equippedCards.Sum(id=>DataMgr.SpellCardDic[id].strength)+equippedProps.Sum(id=>DataMgr.PropsDic[id].strength);
        var overload=BaseSingleTon<SaveManager>.Instance.CurSave1Data.CanOverLoad?SettingMgr.Instance.MaxOverLoadCount:0;
        if(strength>result.Strength+overload) return null;
        rejected=false;
        result.Cards=cards;
        result.Props=props;
        return result;
    }

    private static HeroMeta? Purchase(TradeOp op,int arg,PlayerData d)
    {
        var settings=HoreModeSettings.Instance;
        int cost;
        if (op==TradeOp.Upgrade)
        {
            if (arg==0 && d.StrengthValue<10) cost=settings.StrengthCost[d.StrengthValue];
            else if (arg==1 && d.PropSlotCount<4) cost=settings.PropCost[d.PropSlotCount];
            else if (arg==2 && d.SpellCardSlotCount<2) cost=settings.SpellCardCost[d.SpellCardSlotCount];
            else return null;
        }
        else
        {
            var row=BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs.FirstOrDefault(r=>r.id==arg && r.id!=0 && r.type is 1 or 2 or 3);
            if (row==null || d.Knapsack.Contains(arg) || (row.hide!=0 && !ToolFun.ExecuteJudgeEvents(row.hideCondition))) return null;
            bool known=d.Unlock.Contains(arg);
            if (!known && !(d.解锁局外购买未知 || d.通关过勇者模式铃仙>0 || d.CoinOut>150)) return null;
            cost=(int)(known?row.priceOutsidUnlock:row.priceUnknown);
        }
        if (d.CoinOut<cost) return null;
        // Publish the complete new wallet only after its local pair revision is durable.
        var meta=HeroPairSession.Native(d);
        meta.Coins-=cost;
        if (op==TradeOp.Buy) meta.Owned=meta.Owned.Append(arg).ToArray();
        else if (arg==0) meta.Strength++;
        else if (arg==1) meta.PropSlots++;
        else meta.CardSlots++;
        return meta;
    }

    private sealed class ShopTip
    {
        public bool Hp,Snow,Cat;
        public int Count;
    }

    private sealed class View
    {
        public int[] Items={}, Locks={}, Sold={}, Prices={};
        // An empty native draw still offers its exchange price before the next prize.
        public int[]? Prizes;
        public int Coins,Free,Refresh,RefreshCount,FreeSlot,DiscountSlot,Offer,OtherTimes;
        public float Discount,Multiplier;
        public int Prompt,Cost;
        public int[] Contracts={},Aromas={},AromaLocks={};
        public int AromaRefresh,Spins,Bank,BankScore,Level,Fragments,HpCap,LevelCap,LevelCap1;
        public float Hp;
        public bool PermanentGem,LoadoutRejected;
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)]
        public ShopTip? Tip { get; set; }
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)]
        public InteractionView? Interaction { get; set; }
        [JsonProperty(NullValueHandling=NullValueHandling.Ignore)]
        public StationCue? Cue { get; set; }
        public float IncomeRate,RecycleRate,ExchangeRate;
        public bool Unknown;
        public List<Prop> Bag=new(),Cards=new(),Equipped=new(),Props=new(),Curses=new();
        public List<int> Unlock=new();
        public static View From(PlayerData d,bool inner,Prop? offer)=>new View {
            Items=inner?d.Items.Select(r=>r.id).ToArray():Array.Empty<int>(),Locks=inner?d.Lock1.ToArray():Array.Empty<int>(),
            Sold=inner?d.AlreadyBuy.ToArray():Array.Empty<int>(), Prices=inner?Enumerable.Range(0,d.Items.Count).Select(i=>Price(d,i)).ToArray():Array.Empty<int>(),
            Level=HeroFirstGrantBarrier.ClampHeroLevel(d.HeroLevel,d.勇者模式等级上限,d.勇者模式等级上限1),
            Hp=d.HeroHp,Fragments=d.HeroSnowflakeFragment,Coins=d.CoinInner,Free=d.FreeTimes,Refresh=d.RefreshTime,RefreshCount=d.当前刷新次数,FreeSlot=d.免费商品ID,
            HpCap=d.勇者模式血量上限,LevelCap=d.勇者模式等级上限,LevelCap1=d.勇者模式等级上限1,
            DiscountSlot=d.m_CurDisCountIndex,Discount=d.m_CurDiscount,Multiplier=d.局内商店价格倍率,Offer=offer?.ID??-1,
            IncomeRate=d.局内代币获取倍率,RecycleRate=d.通道回收倍率,ExchangeRate=d.放弃物品奖励倍率,Unknown=d.解锁局外购买未知 || d.CoinOut>150 || d.通关过勇者模式铃仙>0,OtherTimes=d.OtherTimes,
            Bag=d.CurKnapsack,Cards=d.CurSpellCard,Equipped=d.CurEquipSpellCards,Props=d.CurEquipProps,Curses=d.Zuzhou,Unlock=d.Unlock };
        public void Apply(PlayerData d,bool inner)
        {
            d.BankCoin=Bank;d.BankScore=BankScore;d.SpinTimes=Spins;
            // Restore the confirmed inventory, as on battle entry. Native setters
            // would clamp against the previous caps and update Player.Instance.
            d.勇者模式血量上限=HpCap;
            d.勇者模式等级上限=LevelCap;
            d.勇者模式等级上限1=LevelCap1;
            d.m_HeroHp=Hp;
            d.m_HeroLevel=Level;
            d.m_HeroSnowflakeFragment=Fragments;
            d.CoinInner=d.CoinInner1=Coins; d.FreeTimes=Free; d.RefreshTime=Refresh; d.当前刷新次数=RefreshCount;
            d.免费商品ID=FreeSlot; d.m_CurDisCountIndex=DiscountSlot; d.m_CurDiscount=Discount; d.局内商店价格倍率=Multiplier;
            d.局内代币获取倍率=IncomeRate; d.通道回收倍率=RecycleRate;d.放弃物品奖励倍率=ExchangeRate;d.解锁局外购买未知=Unknown; d.OtherTimes=OtherTimes;
            d.CurKnapsack=Bag; d.CurSpellCard=Cards; d.CurEquipSpellCards=Equipped.Select(p=>
                (p.ID>30?Bag:Cards).Find(item=>p.ID==item.ID && p.UniqueID==item.UniqueID)??p).ToList();
            // Starting cards may have no bag entry. JSON does not preserve object identity.
            if(Equipped.Count>=2 && Equipped[0].ID==SecretDoorLoadout.CardId &&
                Equipped[1].ID==SecretDoorLoadout.CardId && Equipped[0].UniqueID==Equipped[1].UniqueID)
                d.CurEquipSpellCards[1]=d.CurEquipSpellCards[0];
            // Native AddItem shares each timed curse/contract with the bag.
            // Keep the same counter when the guest receives a JSON snapshot.
            d.Zuzhou=Curses.Select(curse=>Bag.Find(item=>item.UniqueID==curse.UniqueID && item.ID==curse.ID)??curse).ToList();
            d.CurEquipProps=Props; d.Unlock=Unlock;
            // An empty shop roll must also replace the previous stock. Only
            // non-shop pages omit the stock, locks and prices altogether.
            if (!inner) return;
            d.Items=Items.Select(id=>BaseSingleTon<ConfigManager>.Instance.cfgShopItem[id]).ToList();
            d.Lock1=Locks.ToList(); d.Lock=Locks.Select(id=>id==0?0:1).ToList(); d.AlreadyBuy=Sold.ToList();
        }
    }

    internal void Changed(int actor,bool permanentGem=false)
    {
        revisions[actor-1]++;
        Publish(actor,permanentGem);
    }

    internal void SyncGuestInventory()
    {
        if(!guestInventorySent) Changed(2);
    }

    internal void PublishDurablePurchase(int durableRevision)
    {
        if(pendingHostPurchase==0 || pendingHostPurchase>durableRevision) return;
        pendingHostPurchase=0;
        Publish(1);
    }

    private void Publish(int actor,bool permanentGem=false,bool loadoutRejected=false)
    {
        if(actor==1 && pendingHostPurchase!=0) return;
        int i=actor-1;
        var page=pages[i];
        var v=View.From(Run.Personal(actor),page==TradePage.Inner,replacement[i]);
        v.PermanentGem=permanentGem;
        v.LoadoutRejected=loadoutRejected;
        v.Interaction=openings[i]?.View;
        v.Cue=cues[i];
        cues[i]=null;
        var d=Run.Personal(actor);
        v.Spins=d.SpinTimes;v.Bank=d.BankCoin;v.BankScore=d.BankScore;
        if(page==TradePage.Aroma)
        {
            v.Aromas=d.当前刷到的香薰.Select(r=>r.id).ToArray();
            v.AromaLocks=d.当前已锁香薰槽位.ToArray();v.AromaRefresh=d.当前香薰刷新次数;
        }
        v.Prompt=prompts[i]; v.Cost=ServiceCost(actor-1,Run.Personal(actor));
        if (page==TradePage.Contract) v.Contracts=Run.Personal(actor).当前契约.Select(c=>c.对应道具).ToArray();
        if (prizes[i].Count>0 && replacement[i]==null) v.Prizes=prizes[i].Peek();
        if (actor==1) Present(page,v);
        else
        {
            guestInventorySent=true;
            SendGuestView(page,v);
        }
    }

    // The meal cart can issue a second tip on a timer, after the receipt.
    // Send both on the ordered trade channel without consuming a transaction.
    internal void SendGuestTip(bool hp,int count,bool snow,bool cat)
    {
        if(NetworkSession.Instance is not { Connected:true, RemoteReady:true } ||
            Run.Leaving || Run.Camp.Phase!=CampPhase.Free) return;
        SendGuestView(TradePage.None,new { Tip=new ShopTip { Hp=hp, Count=count, Snow=snow, Cat=cat } });
    }

    private void SendGuestView(TradePage page,object view)
    {
        Room.Send(Message.TradeState,w=>{
            w.Put(Room.Epoch); w.Put(Run.Camp.Visit); w.Put(Run.Camp.Cycle);
            w.Put(revisions[1]); w.Put((byte)page);
            w.Put(System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(view)));
        });
    }
    internal static void Receive(NetworkSession room,Message type,NetDataReader r)
    {
        Protocol.Require(r,16);
        uint epoch=r.GetUInt(), visit=r.GetUInt(),cycle=r.GetUInt(),rev=r.GetUInt();
        if (epoch!=room.Epoch || CoopSession.HeroInFlow is not HeroRun run || visit!=run.Camp.Visit ||
            cycle!=run.Camp.Cycle || run.Leaving || Plugin.Instance.LeavingRoom || run.Camp.Phase==CampPhase.Terminal)
        { r.SkipBytes(r.AvailableBytes);return; }
        var t=run.Trade;
        if (room.Host && type==Message.TradeAction)
        {
            Protocol.Require(r,5);
            var op=(TradeOp)r.GetByte(); int arg=r.GetInt();
            int[]? cards=null;
            if(op is TradeOp.MergeCards or TradeOp.SaveOuterLoadout)
            {
                Protocol.Require(r,2);
                int count=r.GetUShort();
                if((op==TradeOp.SaveOuterLoadout?count!=2*OuterSlots:count<2) || r.AvailableBytes!=count*sizeof(int)) throw new InvalidDataException("符卡融合选择无效");
                cards=new int[count];
                for(int i=0;i<count;i++) cards[i]=r.GetInt();
            }
            if (op>TradeOp.SaveOuterLoadout || r.AvailableBytes!=0) throw new InvalidDataException("未知交易操作");
            t.Act(2,rev,op,arg,cards); return;
        }
        if (room.Host || type!=Message.TradeState) throw new InvalidDataException("交易方向错误");
        if (r.AvailableBytes==0)
        {
            if (rev==t.revisions[1])
            {
                t.pending=false;
                if(t.previewingBag)
                {
                    t.previewingBag=false;t.pages[1]=TradePage.None;
                    t.Present(TradePage.None,View.From(run.Personal(2),false,null));
                }
            }
            return;
        }
        var page=(TradePage)r.GetByte();
        if(r.AvailableBytes<2 || r.AvailableBytes>1024*1024) throw new InvalidDataException("交易回执长度错误");
        var v=JsonConvert.DeserializeObject<View>(System.Text.Encoding.UTF8.GetString(r.GetRemainingBytes()));
        if (v==null || page>TradePage.OuterBag || v.Items.Length>3 || (page==TradePage.Inner &&
            (v.Locks.Length!=3 || v.Sold.Length!=3 || v.Prices.Length!=v.Items.Length))) throw new InvalidDataException("交易页面无效");
        if (v.Tip is { } tip)
        {
            if(rev==t.revisions[1] && run.Level==-1 && run.CampEntered && run.Camp.Phase==CampPhase.Free)
                HoreModeSettings.Instance.ShopTip(tip.Hp,tip.Count,tip.Snow,tip.Cat);
            return;
        }
        if (rev<t.revisions[1] || rev==t.revisions[1] && !t.pending) return;
        if(v.Interaction is { } intro && (page!=TradePage.Service ||
            intro.Greeting is not (0 or 1477551 or 99990201 or >=99990203 and <=99990207) ||
            !float.IsFinite(intro.FocusX) || !float.IsFinite(intro.FocusY) || !float.IsFinite(intro.Size) ||
            !float.IsFinite(intro.Delay) || !float.IsFinite(intro.SpeakerX) || !float.IsFinite(intro.SpeakerY)))
            throw new InvalidDataException("营地交互镜头或对白无效");
        if(v.Cue is { } cue && (!Supported(cue.Id) || !float.IsFinite(cue.Hold) || !float.IsFinite(cue.X) ||
            !float.IsFinite(cue.Y) || !float.IsFinite(cue.Z) || cue.Name==null || cue.Pointer==null))
            throw new InvalidDataException("营地动作数据无效");
        bool initial=!t.guestInventoryReady;
        t.pending=false;t.previewingBag=false;t.guestInventoryReady=true;t.revisions[1]=rev;t.pages[1]=page;
        run.Bind(2);
        var data=run.Personal(2);
        if(page==TradePage.Bag && t.displayed==TradePage.Bag)
        {
            // The open inventory's native SlotItems hold these same objects.
            v.Bag=data.CurKnapsack;
            v.Cards=data.CurSpellCard;
        }
        var before=(data.HeroHp,data.HeroSnowflakeFragment,data.HeroLevel);
        v.Apply(data,page==TradePage.Inner);
        if(t.hudVisit!=visit)
        {
            t.hudVisit=visit;
            t.nextGuestHud=Time.time+1f;
        }
        else if(!initial && before!=(data.HeroHp,data.HeroSnowflakeFragment,data.HeroLevel))
            t.ShowGuestHud(run);
        t.Present(page,v);
        if (page==TradePage.None && run.Camp.Phase!=CampPhase.Rewards && !t.WaitingForFade()) run.Bind(1);
    }
    // Player.ShowHUD normally runs inside the local HP/fragment/level setters.
    // The guest applies a confirmed trade to the inventory, not the movement
    // actor. Match the native start delay, cooldown and competing panels here.
    private void ShowGuestHud(HeroRun run)
    {
        if(run.Level!=-1 || !run.CampEntered || run.Camp.Phase!=CampPhase.Free ||
            CoopSession.Starting || Time.time<=nextGuestHud) return;
        var ui=UIMgr.Instance;
        if(ui.TempPlayerUI3.activeInHierarchy || BattlePanel.Instance.gameObject.activeInHierarchy) return;
        nextGuestHud=Time.time+3f;
        ui.TempPlayerUI.SetActive(false);
        ui.TempPlayerUI.SetActive(true);
    }

    private bool WaitingForFade()=>guestClosing && guestClosing!.gameObject.activeInHierarchy;
    internal void FinishGuestFade()
    {
        if (guestClosing is null || WaitingForFade()) return;
        guestClosing=null;
        // A shop can finish fading after the guest has already bound P2 for combat.
        if (displayed==TradePage.None && Run.Level==-1 && !Run.Leaving) Run.Bind(1);
    }

    private static NewPanelBase? Panel(TradePage page)=>page switch {
        TradePage.Inner=>ShopInner.Instance, TradePage.Outer=>ShopOut.Instance, TradePage.Bag=>EquipPanel.Instance, TradePage.Merge=>SpellCardMerge.Instance,
        TradePage.Contract=>契约界面.Instance, TradePage.Aroma=>香薰界面.Instance, TradePage.Exchange or TradePage.Recycle or TradePage.Sacrifice=>SellAndExchangePanel.Instance, _=>null };
    private void Present(TradePage page,View v)
    {
        CloseQuiz();
        waitingPrize=null;
        if (v.Cue!=null) PresentCue(v.Cue);
        PresentInteraction(page,v.Interaction);
        if(v.PermanentGem) DynamicPanel.Instance.ShowAwardFrame(454);
        var old=displayed;
        Rendering=true;
        try
        {
            equipPrompt=0;
            if(old!=page && old==TradePage.OuterBag) CloseOuterBag();
            if (old!=page && Panel(old) is NewPanelBase closing)
            {
                if (old is TradePage.Bag or TradePage.Merge || page is TradePage.Bag or TradePage.Merge or TradePage.OuterBag)
                {
                    ClosePage(closing);
                }
                else if (closing is SellAndExchangePanel && closing.NeedReturn())
                {
                    // The acknowledged personal prize closes its parent while the native award card is still fading.
                    closing.HideInterval();
                    ClosePage(closing);
                }
                else closing.Hide();
                // Native buttons keep reading the personal slot throughout their fade.
                if (!Room.Host && closing.gameObject.activeInHierarchy) guestClosing=closing;
            }
            displayed=page;
            ShowServiceHud(page==TradePage.Service?v.Prompt:0);
            if (page==TradePage.None)
            {
                if (prizeVisible) {AwardPanel1.Instance.Hide();prizeVisible=false;}
                return;
            }
            var panel=Panel(page);
            if(page==TradePage.Aroma)
            {
                var data=Run.Personal(Local+1);
                if(!Room.Host)
                {
                    data.已刷新过香薰=true;
                    data.当前刷到的香薰=v.Aromas.Select(id=>BaseSingleTon<ConfigManager>.Instance.cfgAromaTherapy[id]).ToList();
                    data.当前已锁香薰槽位=v.AromaLocks.ToList();
                    data.当前已锁香薰=v.AromaLocks.Select(slot=>data.当前刷到的香薰[slot]).ToList();
                    data.当前香薰刷新次数=v.AromaRefresh;
                }
                if(old==page) 香薰界面.Instance.刷新显示(data.当前刷到的香薰.Where((_,slot)=>!data.当前已锁香薰槽位.Contains(slot)).ToList(),true);
            }
            if (page==TradePage.Contract && !Room.Host)
                Run.Personal(2).当前契约=v.Contracts.Select(id=>契约界面.Instance.契约配置.First(c=>c.对应道具==id)).ToList();
            if (old!=page && page is (TradePage.Exchange or TradePage.Recycle or TradePage.Sacrifice))
            {
                var sale=SellAndExchangePanel.Instance;
                sale.Tools.Clear();
                sale.XJ=page==TradePage.Sacrifice;
                sale.SellPage=page!=TradePage.Exchange;
                sale.InitItem();
            }
            if (old!=page)
            {
                if(page==TradePage.OuterBag)
                {
                    Run.Bind(Local+1);
                    var data=Run.Personal(Local+1);
                    var outerBag=FuKaDaoJuPanel.Instance;
                    beforeOuterBag=(outerBag,data,data.CurEquipSpellCards.ToList(),data.CurEquipProps.ToList());
                    var manager=BaseMonoSingleTon<GameManager>.Instance;
                    var operable=manager.CanOparte;
                    var timeScale=Time.timeScale;
                    try {outerBag.Show();}
                    finally {manager.CanOparte=operable;Time.timeScale=timeScale;}
                }
                else panel?.RealShow();
                if (panel is EquipPanel bag)
                {
                    foreach(var tool in bag.Tools) tool.UnSelected();
                    bag.CurTool=bag.StartTool;
                    bag.CurTool.Selected();
                }
                if (Room.Host) ActorContexts.Actors[0].Capture();
            }
            else if (panel is SpellCardMerge merge) merge.InitItem();
            else if (panel is EquipPanel bag)
            {
                bag.RenewSlot();
                EventMgr.ExecuteEvent("刷新中途装配右侧UI");
            }
            if (page==TradePage.Outer && old==page)
            { ShopOut.Instance.RenewTop();ShopOut.Instance.RenewBottom(false); }
            if (page==TradePage.Inner)
            {
                var d=Run.Personal(Local+1); var shop=ShopInner.Instance;
                // The native redraw clears an unlocked free slot even in display-only mode.
                var free=d.免费商品ID;
                try {shop.RenewUI(d.Items,true,true);}
                finally {d.免费商品ID=free;}
                for(int i=0;i<d.Items.Count;i++)
                {
                    var slot=shop.ItemParent.GetChild(i);
                    slot.Find("购买未打折/Text").GetComponent<TextMeshProUGUI>().text=v.Prices[i].ToString();
                    slot.Find("购买打折/新价格/Text").GetComponent<TextMeshProUGUI>().text=v.Prices[i].ToString();
                }
                shop.Coin.text=d.CoinInner.ToString();
            }
            if (v.Prizes!=null)
            {
                if(Time.time<holdUntil && !prizeVisible) waitingPrize=v.Prizes;
                else ShowTradePrize(v.Prizes);
            }
            else if (prizeVisible) {AwardPanel1.Instance.Hide();prizeVisible=false;}
            if (v.Offer>=0 && !prizeVisible)
            {
                equipPrompt=v.Offer<30?110401:Run.Personal(Local+1).CurEquipSpellCards[2].ID==0?110402:110403;
                equipRevision=revisions[Local];
            }
            if (page==TradePage.Service && v.Prompt!=0 && v.Prizes==null && v.Offer<0)
                QueuePrompt(v.Prompt,v.Cost,v.Spins,v.Bank,v.BankScore);
        }
        finally {Rendering=false;}
        if(v.LoadoutRejected)
            DynamicPanel.Instance.ShowTipFrame(CoopText.Get("trade.loadoutRejected"),()=>{});
        TickPrompt();
    }
    private void ShowServiceHud(int prompt)
    {
        static void Set(ref GameObject? current,GameObject? next)
        {
            if(current==next) return;
            if(current) current!.SetActive(false);
            current=next;
            if(!current) return;
            current!.SetActive(true);
            current.GetComponent<CanvasGroup>().alpha=1f;
        }
        bool ice=prompt is 1490301 or 1490303;
        Set(ref serviceHealth,ice?UIMgr.Instance.TempPlayerUI3:null);
        Set(ref serviceWallet,prompt switch
        {
            8880201=>UIMgr.Instance.TempPlayerUI5,
            1477351 or 1477851 or 1477852 or 1477853 or 8880301=>UIMgr.Instance.TempPlayerUI2,
            _=>ice?UIMgr.Instance.TempPlayerUI2:null
        });
    }

    private void ShowTradePrize(int[] ids)
    {
        var award=AwardPanel1.Instance;
        award.InitItem(1,ids.Length,ids.Select(id=>BaseSingleTon<ConfigManager>.Instance.cfgShopItem[id]).ToList());
        if(!prizeVisible) award.RealShow();
        prizeVisible=true;
    }

    private void CloseOuterBag()
    {
        if(beforeOuterBag is not {} equipped) return;
        // The transport may already be disposed when an open panel is closed on leave.
        beforeOuterBag=null;
        if(equipped.Panel) CoopPauseTasks.HideImmediately(equipped.Panel);
        equipped.Data.CurEquipSpellCards=equipped.Cards;
        equipped.Data.CurEquipProps=equipped.Props;
    }

    internal void NewVisit()
    {
        CloseQuiz();
        ShowServiceHud(0);
        ResetInteraction();
        CloseOuterBag();
        introShop = false;
        guestStation=null;
        guestClips=Array.Empty<Spine.Animation>();
        pendingHostPurchase=0;
        if(previewingBag)
        {
            ClosePage(EquipPanel.Instance);
            displayed=TradePage.None;
            Run.Bind(1);
        }
        guestInventorySent=guestInventoryReady=previewingBag=false;
        pending=false; equipPrompt=nextPrompt=0;
        for (int i=0;i<2;i++)
        {
            pages[i]=parents[i]=TradePage.None;
            services[i]=null; replacement[i]=null; prompts[i]=0; prizes[i].Clear(); questions[i].Clear();
        }
    }
    internal void Exit()
    {
        // Closing during a fade cancels the native CloseAction callback.
        if (ShopOut.m_Instance && ShopOut.m_Instance.Next && ShopOut.m_Instance.Queue)
            ShopOut.m_Instance.Next = ShopOut.m_Instance.Queue = false;
        CloseOuterBag();
        HeroConfirmation.Close();
        CloseQuiz();
        var ui=UIMgr.Instance;
        // An open child can veto Hide(), and a fading parent still polls its owner's wallet.
        // Stop these live views before ReturnToMenu destroys either actor or switches slots.
        foreach(var page in ui.GetComponentsInChildren<NewPanelBase>())
        {
            if(page is not (ShopInner or ShopOut or EquipPanel or SpellCardMerge or AwardPanel1 or 契约界面 or SellAndExchangePanel or 香薰界面)) continue;
            ClosePage(page);
        }
        foreach(var hud in ui.GetComponentsInChildren<TempPlayerUI>(true))
            if(hud.gameObject.activeSelf) hud.gameObject.SetActive(false);
        guestClosing=null;displayed=TradePage.None; prizeVisible=false; NewVisit();
    }
    internal static void ClosePage(NewPanelBase page)
    {
        var events=EventSystem.current;
        var selected=events?.currentSelectedGameObject;
        if(selected && selected.transform.IsChildOf(page.transform)) events!.SetSelectedGameObject(null);
        page.CloseAction=null;
        panelTween(page).Kill();
        panelShowing(page)=false;
        page.CantOprate=page.HideDuration=false;
        page.gameObject.SetActive(false);
    }
    private static readonly AccessTools.FieldRef<NewPanelBase,Tween> panelTween=AccessTools.FieldRefAccess<NewPanelBase,Tween>("m_Tween");
    private static readonly AccessTools.FieldRef<NewPanelBase,bool> panelShowing=AccessTools.FieldRefAccess<NewPanelBase,bool>("m_Show");
}
