using System;
using System.Collections;
using System.IO;
using System.Linq;
using Rabi;
using TMPro;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroTradeTest
{
    internal static IEnumerator Run(NetworkSession room)
    {
        if(room.Host) {yield return Wait("begin trade run",()=>room.CanBeginHero);room.BeginHero();}
        yield return Wait("actors",()=>CoopSession.Hero?.CampEntered==true && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && (!room.Host || room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready));
        var run=CoopSession.Hero!;
        var pair=room.Pair!;
        int me=room.Host?1:2;
        var d=run.Personal(me);var t=run.Trade;
        bool resume=Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="TradeResume";
        var profile=Environment.GetEnvironmentVariable("THOIFNET_PAIR_PROFILE");
        string expected=profile==null?"":Path.Combine(profile,"verified-trade.txt");
        if(Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="TradeNpc")
        {
            yield return NpcPages(room,run);
            yield return End(room);
            yield break;
        }
        if (resume)
        {
            Check(File.ReadAllText(expected)==Wallet(d),"M08 restart and swap "+Wallet(d));
            yield return End(room);
            yield break;
        }
        if (room.Host)
        {
            var merchant=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None)
                .First(n=>HeroTrade.Merchant((int)n.enumInteractableObject));
            foreach(var a in ActorContexts.Actors)
            {
                a.Player.transform.position=merchant.transform.position;
                a.Data.局外商店教学=true;
                a.Data.局内商店教学=true;a.Data.奖励界面教学=true;
                yield return Wait("wallet acknowledged",()=>{
                    if(!pair.Ready) return false;
                    pair.Trade("sample-"+a.Id,a.Id,a.Id==1?180:230,0,null);
                    return true;
                });
            }
            Mark("position");
        }
        yield return Wait("funded wallets",()=>Seen("position") && d.CoinOut==(room.Host?200:250));
        d.局外商店教学=d.局内商店教学=d.奖励界面教学=true;
        t.Request(TradeOp.Open);
        yield return Wait("native outer",()=>t.LocalPage==TradePage.Outer && !ShopOut.Instance.CantOprate);
        yield return HeroTwoBattlesTest.Views(room,"outer-before");
        var old=d.CoinOut;var strength=d.StrengthValue;
        int purchase=BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs
            .Where(r=>r.id>100 && r.hide==0 && !d.Knapsack.Contains(r.id) && r.priceUnknown>0 && r.priceUnknown<200).First().id;
        bool cut=Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="TradeCut";
        if (cut)
        {
            string runId=pair.Store.Current!.Open!.Run;
            uint quote=t.LocalRevision;
            if(!room.Host) ShopOut.Instance.Buy(purchase);
            yield return Wait("cut purchase committed on both disks",()=>pair.Store.Current!.Players[pair.Owner(2)].Owned.Contains(purchase) && pair.Ready);
            if (!room.Host)
            {
                room.Send(Message.TradeAction,w=>{w.Put(room.Epoch);w.Put(run.Camp.Visit);w.Put(run.Camp.Cycle);w.Put(quote);w.Put((byte)TradeOp.Buy);w.Put(purchase);});
                ShopOut.Instance.Hide();
                yield return Wait("cut page closed",()=>!t.Awaiting && t.LocalPage==TradePage.None && !ShopOut.Instance.gameObject.activeInHierarchy);
                t.Request(TradeOp.Open);
                yield return Wait("cut page reopened",()=>!t.Awaiting && t.LocalPage==TradePage.Outer);
                Mark("reopened-shop");
            }
            yield return Wait("reopened shop",()=>Seen("reopened-shop"));
            if(room.Host)
            {
                room.Send(Message.TradeState,w=>{w.Put(room.Epoch);w.Put(run.Camp.Visit);w.Put(run.Camp.Cycle);w.Put(quote);w.Put((byte)TradePage.None);w.Put(System.Text.Encoding.UTF8.GetBytes("{}"));});
                Mark("old-reply");
            }
            yield return Wait("old reply ignored",()=>Seen("old-reply") && pair.Ready);
            if(!room.Host)
            {
                t.Request(TradeOp.Bag);
                yield return Wait("newer bag acknowledged",()=>!t.Awaiting && t.LocalPage==TradePage.OuterBag);
                Check(d.CoinOut==238 && d.Knapsack.Count(id=>id==purchase)==1 && DroppedPurchaseAck,"one item after old request and stale reply");
                Plugin.Instance.LeaveRoom();
            }
            yield return Wait("cut while shopping",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
            if(room.Host)
            {
                var record=pair.Store.Current!;
                Check(record.Final!.Reason=="abandon" && record.Final.Basis.Scores.All(x=>x.History.Length==0) &&
                    record.Players[pair.Owner(2)].Coins==238 && record.Players[pair.Owner(1)].Coins==200,"D01 real purchase before first battle survives cut");
            }
            yield return Reconcile(room,runId,"abandon");
            Plugin.Log.LogInfo("HERO CAMP PASS S5 TradeCut");Application.Quit();
            yield break;
        }
        ShopOut.Instance.Buy(purchase);
        yield return Wait("personal permanent purchase",()=>!t.Awaiting && d.CoinOut<old && d.Knapsack.Contains(purchase));
        Check(d.Knapsack.Count(id=>id==purchase)==1 && d.CurKnapsack.All(item=>item.ID!=purchase),
            "outer purchase adds one permanent item");
        int spell=BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs
            .First(row=>row.type==3 && row.hide==0 && row.priceUnknown>0 && !d.Knapsack.Contains(row.id)).id;
        ShopOut.Instance.Buy(spell);
        yield return Wait("personal spell purchased",()=>!t.Awaiting && d.Knapsack.Contains(spell));
        ShopOut.Instance.LevelUp(0);
        yield return Wait("personal strength upgrade",()=>!t.Awaiting && d.StrengthValue==strength+1);
        int props=d.PropSlotCountHero, cards=d.SpellCardSlotCountHero;
        if(props<4)
        {
            ShopOut.Instance.LevelUp(1);
            yield return Wait("personal prop slot upgrade",()=>!t.Awaiting && d.PropSlotCountHero==props+1);
        }
        if(cards<2)
        {
            ShopOut.Instance.LevelUp(2);
            yield return Wait("personal card slot upgrade",()=>!t.Awaiting && d.SpellCardSlotCountHero==cards+1);
        }
        yield return Wait("confirmed permanent transaction",()=>pair.Ready);
        yield return Wait("outer bag can open",()=>DynamicPanel.Instance.CCCCD<=0);
        ShopOut.Instance.OpenBag();
        var outerBag=FuKaDaoJuPanel.Instance;
        yield return Wait("purchased item in native outer bag",()=>t.LocalPage==TradePage.OuterBag &&
            outerBag.gameObject.activeInHierarchy && !outerBag.ShowDuration && outerBag.Data==d &&
            d.PropsAndSpellCards.Any(item=>item.ID==purchase));
        Check(Time.timeScale>0,"outer bag preserves the co-op clock");
        outerBag.Data.CurEquipProps[0]=d.PropsAndSpellCards.Single(item=>item.ID==purchase);
        outerBag.Data.CurEquipSpellCards[0]=d.PropsAndSpellCards.Single(item=>item.ID==spell);
        outerBag.ClosePanel();
        yield return Wait("returned to outer shop",()=>t.LocalPage==TradePage.Outer && !outerBag.gameObject.activeInHierarchy);
        var saved=pair.Store.Current!.Players[pair.Owner(me)];
        Check(DataMgr.PropsDic[purchase].type==1 && saved.Props[0]==purchase && d.CurProp1[0]==purchase &&
            saved.Cards[0]==spell && d.CurSp1[0]==spell,
            "outer loadout is saved to the buyer's personal configuration");
        Mark("saved-loadout"+me);
        yield return Wait("both saved loadouts",()=>Seen("saved-loadout"+(3-me)) && pair.Ready);
        int commits=pair.Store.Lines.Count;
        for(int attempt=0;attempt<3;attempt++)
        {
            var modal=DynamicPanel.Instance;
            yield return Wait("outer bag editable",()=>modal.CCCCD<=0 && !modal.ExistFrame && !ShopOut.Instance.CantOprate);
            ShopOut.Instance.OpenBag();
            yield return Wait("reopened valid loadout",()=>t.LocalPage==TradePage.OuterBag && !outerBag.ShowDuration && outerBag.gameObject.activeInHierarchy);
            Check(d.CurEquipProps[0].ID==purchase,"last accepted item restored");
            if(attempt==0) d.CurEquipProps[1]=d.CurEquipProps[0];
            if(attempt==1) (d.CurEquipProps[0],d.CurEquipProps[3])=(d.CurEquipProps[3],d.CurEquipProps[0]);
            outerBag.ClosePanel();
            yield return Wait("save reply",()=>!t.Awaiting && t.LocalPage==TradePage.Outer && !outerBag.gameObject.activeInHierarchy);
            if(attempt<2)
            {
                yield return Wait("loadout rejection visible",()=>modal.TipFrameGo.activeInHierarchy && modal.TipFrameCloseCD<0 && modal.TipFrameAction!=null);
                Check(modal.TipFrameText.text==CoopText.Get("trade.loadoutRejected"),"rejection names unsaved loadout");
                HarmonyLib.AccessTools.Method(typeof(DynamicPanel),"CloseTipFrame").Invoke(modal,null);
                yield return Wait("rejection closed",()=>!modal.ExistFrame && modal.BtnClickCD<=0 && modal.TipFrameGo.transform.localScale.x<.01f);
            }
            else Check(!modal.ExistFrame,"unchanged loadout returns silently");
            Check(pair.Store.Lines.Count==commits && pair.Store.Current!.Players[pair.Owner(me)].Props.SequenceEqual(d.CurProp1),
                "rejected or unchanged loadout keeps previous record without a purchase");
        }
        Plugin.Log.LogInfo($"S5 outer P{me} coins={old}->{d.CoinOut} strength={strength}->{d.StrengthValue} item={purchase} owned={d.Knapsack.Contains(purchase)} head={pair.Store.Head}");
        yield return HeroTwoBattlesTest.Views(room,"outer-after");
        if (profile!=null) File.WriteAllText(expected,Wallet(d));
        ShopOut.Instance.Hide();
        yield return Wait("outer closed",()=>t.LocalPage==TradePage.None && !ShopOut.Instance.gameObject.activeInHierarchy);
        Mark("closed"+me);
        yield return Wait("both closed",()=>Seen("closed"+(3-me)));
        yield return Wait("free to open personal configuration",()=>!run.Camp.Blocks(me) && !t.Awaiting && !DynamicPanel.Instance.ExistFrame);
        t.ToggleBag();
        yield return Wait("camp shortcut opens the shop loadout",()=>t.LocalPage==TradePage.OuterBag &&
            outerBag.gameObject.activeInHierarchy && !outerBag.ShowDuration && !outerBag.Mask.activeSelf && outerBag.RewardFinish);
        Check(outerBag.Data==d && d.CurEquipProps[0].ID==purchase && d.CurEquipSpellCards[0].ID==spell &&
            !EquipPanel.Instance.gameObject.activeInHierarchy,"shortcut and shop use the same personal slots");
        yield return HeroTwoBattlesTest.Views(room,"shortcut");
        t.ToggleBag();
        yield return Wait("shortcut directly returns to camp",()=>!t.Awaiting && t.LocalPage==TradePage.None &&
            !outerBag.gameObject.activeInHierarchy && !ShopOut.Instance.gameObject.activeInHierarchy && !run.Camp.Blocks(me));
        Check(pair.Store.Lines.Count==commits,"unchanged shortcut does not write the pair");
        if(Environment.GetEnvironmentVariable("THOIFNET_OUTER_SHOP_TEST")=="1")
        {
            yield return End(room,expected);
            yield break;
        }
        if (room.Host)
        {
            // Controlled return-shop sample in the real camp. The raw and locked slot differ.
            var cfg=BaseSingleTon<ConfigManager>.Instance;
            var shopNpc=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).First(n=>HeroTrade.Merchant((int)n.enumInteractableObject));
            foreach(var owner in ActorContexts.Actors)
            {
                owner.Player.transform.position=shopNpc.transform.position;
                var x=owner.Data;
                if (owner.Id==1)
                {
                    using (owner.Enter()) Player.AddItem(529,autoEquip:false);
                    Check(x.固定折扣力度==.5f && run.Personal(2).固定折扣力度==0,"native 529 discount belongs only to P1");
                }
                x.Out.Add((1,true,true));x.CoinInner=x.CoinInner1=owner.Id==1?100:151;
                x.Items=new[]{103,172,432}.Select(id=>cfg.cfgShopItem[id]).ToList();
                x.Lock=new(){0,1,0}; x.Lock1=new(){0,432,0};x.AlreadyBuy=new(){0,0,0};x.OldItems=new(){103,172,432};
                x.AreadyRefresh=true; x.m_CurDisCountIndex=owner.Id==1?0:-1;x.m_CurDiscount=owner.Id==1?x.固定折扣力度:1f;
                x.局内商店价格倍率=owner.Id==1?1.5f:1f;x.免费商品ID=-1;x.RefreshTime=owner.Id==1?1:0;
                x.FreeTimes=0;
            }
            Mark("inner-ready");
        }
        yield return Wait("inner fixture",()=>Seen("inner-ready"));
        t.Request(TradeOp.Open);
        yield return Wait("native inner",()=>t.LocalPage==TradePage.Inner && !ShopInner.Instance.CantOprate);
        int slot=room.Host?0:1;
        var shop=ShopInner.Instance;
        var row=HeroTrade.Effective(d,slot);
        int lockSlot=room.Host?2:0;
        int locked=HeroTrade.Effective(d,lockSlot).id;
        if(room.Host) shop.Lock3_1();else shop.Lock1_1();
        yield return Wait("independent lock",()=>!t.Awaiting && d.Lock1[lockSlot]==locked);
        var before=d.CoinInner;
        var cost=HeroTrade.Price(d,slot);
        var text=shop.ItemParent.GetChild(slot).Find(room.Host?"购买打折/新价格/Text":"购买未打折/Text").GetComponent<TextMeshProUGUI>();
        Check(text.text==cost.ToString() && shop.ItemParent.GetChild(slot).name==row.id.ToString(),"F05 displayed effective row and charge "+row.id+"/"+cost);
        yield return HeroTwoBattlesTest.Views(room,"inner-before");
        shop.Buy(slot);
        yield return Wait("own sale",()=>d.AlreadyBuy[slot]==1 && d.CurKnapsack.Any(p=>p.ID==row.itemID));
        Check(d.CoinInner==before-cost && d.AlreadyBuy[1-slot]==0,"own charge and sold slot only");
        if (room.Host) yield return Wait("real replacement confirmation",()=>DynamicPanel.Instance.ExistFrame);
        if (DynamicPanel.Instance.ExistFrame) DynamicPanel.Instance.ComfirmNoBtn.onClick.Invoke();
        yield return Wait("declined replacement",()=>!DynamicPanel.Instance.ExistFrame && !t.Awaiting);
        Plugin.Log.LogInfo($"S5 inner P{me} raw={d.Items[slot].id} effective={row.id} price={cost} coins={before}->{d.CoinInner} receipt={row.itemID} sold={string.Join(",",d.AlreadyBuy)}");
        yield return HeroTwoBattlesTest.Views(room,"inner-after");
        Check(AwardPanel1.Instance.gameObject.activeInHierarchy==!room.Host,"secondary prize visible only to P2");
        if (!room.Host)
        {
            var award=AwardPanel1.Instance;
            yield return Wait("bonus art",()=>PersonalBonusChoice.ArtReady(award));
            var id=int.Parse(award.ItemParent.GetChild(0).name);
            bool offersEquip=id<30 ? d.CurEquipSpellCards.Take(2).Any(p=>p.ID<0) : DataMgr.PropsDic[id].type==1;
            award.Take(0);
            yield return Wait("bonus delivered",()=>!t.Awaiting && d.CurKnapsack.Any(p=>p.ID==id));
            yield return Wait("bonus closed",()=>!t.Awaiting && !award.gameObject.activeInHierarchy);
            if (offersEquip)
            {
                var modal=DynamicPanel.Instance;
                yield return Wait("bonus equip confirmation",()=>modal.ExistFrame && modal.Comfirm.activeInHierarchy);
                modal.ComfirmNoBtn.onClick.Invoke();
                yield return Wait("bonus equip declined",()=>!modal.ExistFrame && !t.Awaiting);
            }
            Plugin.Log.LogInfo($"S5 nested prize P2={id}");
        }
        shop.OpenBag();
        yield return Wait("native owner bag",()=>t.LocalPage==TradePage.Bag && EquipPanel.Instance.gameObject.activeInHierarchy && !EquipPanel.Instance.CantOprate);
        yield return HeroTwoBattlesTest.Views(room,"bags");
        if(!room.Host) yield return Wait("P1 closed native bag",()=>Seen("host-back"));
        Check(Time.timeScale>0 && t.LocalPage==TradePage.Bag && EquipPanel.Instance.gameObject.activeInHierarchy,"other page close preserves focus and clock");
        EquipPanel.Instance.Hide();
        yield return Wait("return shop",()=>t.LocalPage==TradePage.Inner && !shop.CantOprate);
        if(room.Host) Mark("host-back");
        int refreshBefore=d.CoinInner;
        shop.Refresh();
        yield return Wait("refreshed",()=>!t.Awaiting && d.AlreadyBuy.All(v=>v==0));
        Check(room.Host?d.CoinInner==refreshBefore && d.RefreshTime==0:d.CoinInner==refreshBefore-HoreModeSettings.Instance.刷新消耗[0],"owner refresh price");
        if(room.Host) Check(d.m_CurDiscount==.5f && run.Personal(2).固定折扣力度==0,"native refresh reads owner 529");
        Check(d.Lock1[lockSlot]==locked && HeroTrade.Effective(d,lockSlot).id==locked && shop.ItemParent.GetChild(lockSlot).name==locked.ToString(),"lock retained through actual redraw");
        yield return HeroTwoBattlesTest.Views(room,"refresh");
        shop.Hide();
        yield return Wait("shop closed",()=>t.LocalPage==TradePage.None && !shop.gameObject.activeInHierarchy);
        yield return Services(room,run);
        yield return BankAndIce(room,run);
        if (room.Host) foreach(var a in ActorContexts.Actors) a.Data.Out.Clear();
        yield return End(room,expected);
    }
    private static long sentAt;
    private static TradeOp lastOp;
    [HarmonyLib.HarmonyPatch(typeof(HeroTrade),nameof(HeroTrade.Request))]
    private static class ObserveRequest
    {
        private static void Prefix(HeroTrade __instance,TradeOp op,int arg)
        {
            if(Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="TradeNpc")
                Plugin.Log.LogInfo($"S5 NPC request {op}/{arg} page={__instance.LocalPage} pending={__instance.Awaiting} connected={NetworkSession.Instance!.Connected} visit={CoopSession.Hero!.Camp.Visit}:{CoopSession.Hero.Camp.Cycle}");
            if(!Enabled || CoopSession.Host || __instance.Awaiting || __instance.Rendering) return;
            lastOp=op;sentAt=System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }
    [HarmonyLib.HarmonyPatch(typeof(HeroTrade),"Present")]
    private static class ObserveReceipt
    {
        private static void Postfix()
        {
            if(sentAt==0 || CoopSession.Host) return;
            double elapsed=(System.Diagnostics.Stopwatch.GetTimestamp()-sentAt)*1000.0/System.Diagnostics.Stopwatch.Frequency;
            Plugin.Log.LogInfo($"S5 receipt op={lastOp} ms={elapsed:F2}");
            sentAt=0;
        }
    }
    internal static bool DroppedPurchaseAck;
    internal static bool DropAck(HeroPairStore store)
    {
        if(DroppedPurchaseAck || Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")!="TradeCut" ||
            store.Current?.Open==null || !store.Current.Operation.StartsWith("trade/"+store.Current.Open.Run+"/",StringComparison.Ordinal)) return false;
        DroppedPurchaseAck=true;Plugin.Log.LogInfo("S5 D12 dropped purchase ACK "+store.Head);return true;
    }
    [HarmonyLib.HarmonyPatch(typeof(HeroTrade),nameof(HeroTrade.Act))]
    private static class ObserveNpcAction
    {
        private static void Postfix(HeroTrade __instance,int actor,uint revision,TradeOp op,int arg)
        {
            if(Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")!="TradeNpc") return;
            var owner=ActorContexts.Actors[actor-1];
            Plugin.Log.LogInfo($"S5 NPC act P{actor} {op}/{arg} rev={revision} busy={__instance.BusyMask} position={owner.Player.transform.position}");
        }
    }
    private static SpinPanel.AwardType? forceDraw;
    [HarmonyLib.HarmonyPatch(typeof(SpinPanel),nameof(SpinPanel.Spin))]
    private static class SeedActualWheel
    {
        private static void Prefix(SpinPanel __instance)
        {
            if (!forceDraw.HasValue) return;
            var target=forceDraw.Value;
            forceDraw=null;
            var weights=(System.Collections.Generic.Dictionary<SpinPanel.AwardType,float>)HarmonyLib.AccessTools.Field(typeof(SpinPanel),"m_TempWeight").GetValue(__instance);
            var initial=weights.ToArray();
            for(int seed=0;seed<1000;seed++)
            {
                UnityEngine.Random.InitState(seed);
                var draw=__instance.RandomAward();
                foreach(var v in initial) weights[v.Key]=v.Value;
                if(draw!=target) continue;
                UnityEngine.Random.InitState(seed);Plugin.Log.LogInfo($"S5 wheel owner={ActorContexts.Current!.Id} seed={seed} result={draw}");return;
            }
            throw new InvalidOperationException("no native wheel seed for "+target);
        }
    }
    internal static InteractableObject Fixture(int id)
    {
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        if(manager._interactableObjectDict.TryGetValue(id,out var existing)) return existing;
        var cfg=BaseSingleTon<ConfigManager>.Instance.cfgInteractableObject[id];
        var prefab=BaseSingleTon<AssetManager>.Instance.LoadAssetSync<GameObject>(cfg.assetPath).Result;
        var npc=UnityEngine.Object.Instantiate(prefab).GetComponent<InteractableObject>();
        npc.name=id.ToString();
        BaseSingleTon<InteractStateController>.Instance.Bind(npc);
        manager._interactableObjectDict.Add(id,npc);
        npc.transform.position=ActorContexts.Actors[1].Player.transform.position+Vector3.left*4;
        return npc;
    }
    internal static bool ServiceOptions=>DialoguePanel.Instance.InTheOptionsDisplay &&
        DialoguePanel.Instance.SelectPanel.gameObject.activeInHierarchy &&
        DialoguePanel.Instance.SelectPanel.GetComponent<CanvasGroup>().alpha>.99f &&
        DialoguePanel.Instance.SelectPanel.GetComponentInChildren<TransMeshPro>().canvasRenderer.GetInheritedAlpha()>.95f;

    internal static void PlaceFixture(InteractableObject npc,Vector3 position)
    {
        npc.transform.position=position;
        npc.transform.Find("Parent").gameObject.SetActive(true);
        npc.禁用交互=false;
        npc.Moving=npc.m_Patroling=false;
        if(!npc.HaveLogicParams)
            BaseSingleTon<InteractPatchContainerManager>.Instance.FindContainer((int)npc.enumInteractableObject).m_LogicParam1="【勇者模式，1】";
    }
    private static IEnumerator Services(NetworkSession room,HeroRun run)
    {
        var t=run.Trade;var camp=run.Camp;var pair=room.Pair!;
        var me=room.Host?1:2;var d=run.Personal(me);
        InteractableObject wheel=null!,bank=null!,merchant=null!;
        if(room.Host)
        {
            merchant=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).First(n=>HeroTrade.Merchant((int)n.enumInteractableObject));
            wheel=Fixture(3040);bank=Fixture(3090);
            yield return Wait("wheel and bank initialized",()=>wheel.InitFinish && bank.InitFinish);
            var servicePosition=ActorContexts.Actors[1].Player.transform.position+Vector3.left*4;
            PlaceFixture(wheel,servicePosition);
            PlaceFixture(bank,servicePosition);
            var lift=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
            ActorContexts.Actors[0].Player.transform.position=lift.transform.position;
            ActorContexts.Actors[1].Player.transform.position=wheel.transform.position;
            foreach(var a in ActorContexts.Actors) {a.Data.SpinTimes=3;a.Data.当前转盘次数=0;a.Data.YHTimes存=1;a.Data.BankScore=20;}
            camp.Local(CampAction.Wait);
            forceDraw=SpinPanel.AwardType.兑换券;
            Mark("wheel-ready");
        }
        yield return Wait("wheel and P1 at lift",()=>Seen("wheel-ready") && camp.Waiting==1);
        if(!room.Host)
        {
            t.Request(TradeOp.Open,3040);
            yield return Wait("native wheel confirmation",()=>ServiceOptions);
        }
        yield return HeroTwoBattlesTest.Views(room,"wheel");
        if(!room.Host)
        {
            var wallet=UIMgr.Instance.TempPlayerUI2.GetComponent<TempPlayerUI>();
            Check(wallet.gameObject.activeInHierarchy && wallet.Count.text==d.CoinInner.ToString(),"native wallet HUD matches buyer");
            string prompt=DialoguePanel.Instance.TwoText[0].text;
            Check(!prompt.Contains("抽奖所需代币") && !prompt.Contains("剩余抽奖次数"),"native wheel prompt resolved");
            Plugin.Log.LogInfo("S5 wheel text "+prompt.Replace("\n"," / "));
            DialoguePanel.Instance.SelectIndex(0);
        }
        yield return Wait("paid wheel delivered 417",()=>!t.Awaiting && d.FreeTimes==(room.Host?0:1) && (room.Host?run.Personal(2).FreeTimes==1:t.LocalPage==TradePage.None));
        if(room.Host)
        {
            var guest=run.Personal(2);
            Check(run.Personal(1).SpinTimes==3 && guest.SpinTimes==2 && guest.CurKnapsack.Count(p=>p.ID==417)==1,"wheel quota and native ticket P2 only");
            ActorContexts.Actors[1].Player.transform.position=merchant.transform.position;
            Mark("coupon-ready");
        }
        yield return Wait("return merchant with coupon",()=>Seen("coupon-ready") && !DynamicPanel.Instance.ExistFrame);
        if (!room.Host)
        {
            t.Request(TradeOp.Open,3000);
            yield return Wait("free shop",()=>t.LocalPage==TradePage.Inner && !ShopInner.Instance.CantOprate);
        }
        yield return HeroTwoBattlesTest.Views(room,"coupon-before");
        if (!room.Host)
        {
            int amount=d.CoinInner;
            int slot=d.Items.FindIndex(row=>row.itemID>30 && DataMgr.PropsDic[row.itemID].type!=1);
            if (slot<0) slot=0;
            Check(HeroTrade.Price(d,slot)==0,"coupon visible zero");
            uint old=t.LocalRevision;
            ShopInner.Instance.Buy(slot);
            yield return Wait("coupon consumed",()=>!t.Awaiting && d.FreeTimes==0 && d.AlreadyBuy[slot]==1);
            Check(d.CoinInner==amount && !d.CurKnapsack.Any(p=>p.ID==417) &&
                Enumerable.Range(0,d.Items.Count).Any(j=>j!=slot && HeroTrade.Price(d,j)>0),"free purchase other prices restored");
            room.Send(Message.TradeAction,w=>{w.Put(room.Epoch);w.Put(camp.Visit);w.Put(camp.Cycle);w.Put(old);w.Put((byte)TradeOp.Buy);w.Put(slot);});
            if(DynamicPanel.Instance.ExistFrame) DynamicPanel.Instance.ComfirmNoBtn.onClick.Invoke();
            yield return Wait("equip decision",()=>!t.Awaiting && !DynamicPanel.Instance.ExistFrame);
            if (AwardPanel1.Instance.gameObject.activeInHierarchy)
            {
                yield return Wait("coupon bonus art",()=>PersonalBonusChoice.ArtReady(AwardPanel1.Instance));
                AwardPanel1.Instance.Sell();
            }
            yield return Wait("all bonus receipts",()=>!t.Awaiting && !AwardPanel1.Instance.gameObject.activeInHierarchy);
            Plugin.Log.LogInfo($"S5 coupon P2 wallet={amount}->{d.CoinInner} slot={slot} free={d.FreeTimes} prices={string.Join(",",Enumerable.Range(0,d.Items.Count).Select(i=>HeroTrade.Price(d,i)))}");
        }
        yield return HeroTwoBattlesTest.Views(room,"coupon-after");
        if(!room.Host) ShopInner.Instance.Hide();
        yield return Wait("coupon buyer free",()=>t.LocalPage==TradePage.None);
        if(room.Host)
        {
            Check(camp.Waiting==1 && camp.Blocks(1),"host stayed waiting");
            camp.Local(CampAction.Cancel);
            var lift=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
            ActorContexts.Actors[1].Player.transform.position=lift.transform.position;
            ActorContexts.Actors[0].Player.transform.position=bank.transform.position;
            Mark("bank-ready");
        }
        yield return Wait("bank native instance",()=>Seen("bank-ready"));
        if(!room.Host) camp.Local(CampAction.Wait);
        yield return Wait("guest at lift",()=>camp.Waiting==2);
        if (room.Host)
        {
            var before=d.CoinOut;
            t.Request(TradeOp.Open,3090);
            yield return Wait("bank confirmation",()=>ServiceOptions);
            DialoguePanel.Instance.SelectIndex(0);
            yield return Wait("bank deposit durable",()=>pair.Ready && d.CoinOut==before+10);
            Check(camp.Waiting==2 && Time.timeScale>0,"F02 waiting guest, host paid bank");
            Check(d.BankCoin==25 && d.BankScore==0 && run.Personal(2).BankCoin==0,"bank quota and direct meta");
            Plugin.Log.LogInfo($"S5 direct bank P1 meta={before}->{d.CoinOut} deposit={d.BankCoin} total={d.CoinTotal}");
            ActorContexts.Actors[0].Player.transform.position=merchant.transform.position;
            yield return Wait("bank frame released",()=>!DynamicPanel.Instance.ExistFrame && t.LocalPage==TradePage.None);
            t.Request(TradeOp.Open,(int)merchant.enumInteractableObject);
            yield return Wait("host shop while P2 waiting",()=>t.LocalPage==TradePage.Inner && !ShopInner.Instance.CantOprate);
            int price=HoreModeSettings.Instance.刷新消耗[d.当前刷新次数],amount=d.CoinInner;
            ShopInner.Instance.Refresh();
            Check(d.CoinInner==amount-price && camp.Waiting==2 && Time.timeScale>0,"F02 host paid shop while P2 waited");
            ShopInner.Instance.Hide();
            yield return Wait("host shopping complete",()=>t.LocalPage==TradePage.None && !ShopInner.Instance.gameObject.activeInHierarchy);
            Mark("bank-paid");
        }
        yield return Wait("direct reward replicated",()=>Seen("bank-paid") && pair.Ready && !DynamicPanel.Instance.ExistFrame);
        if(!room.Host) camp.Local(CampAction.Cancel);
        yield return Wait("guest left lift",()=>camp.Waiting==0);
        if(room.Host)
        {
            ActorContexts.Actors[0].Player.transform.position=wheel.transform.position;
            ActorContexts.Actors[1].Player.transform.position=wheel.transform.position;
            Mark("shared-ready");
        }
        for(int actor=1;actor<=2;actor++)
        {
            yield return Wait("shared wheel "+actor,()=>Seen("shared-ready") && (actor==1 || Seen("shared-1")));
            if(room.Host) {forceDraw=SpinPanel.AwardType.重启次数;Mark("retry-seed"+actor);}
            yield return Wait("seed ready",()=>Seen("retry-seed"+actor));
            int initial=run.Shared.重开次数;
            if(me==actor)
            {
                t.Request(TradeOp.Open,3040);
                yield return Wait("repeat spin confirmation",()=>ServiceOptions);
                uint quote=t.LocalRevision;
                DialoguePanel.Instance.SelectIndex(0);
                if (!room.Host) room.Send(Message.TradeAction,w=>{w.Put(room.Epoch);w.Put(camp.Visit);w.Put(camp.Cycle);w.Put(quote);w.Put((byte)TradeOp.Use);w.Put(0);});
                yield return Wait("repeat spin accepted",()=>!t.Awaiting && t.LocalPage==TradePage.None);
            }
            if(room.Host)
            {
                yield return Wait("world received retry",()=>run.Shared.重开次数==initial+1);
                Plugin.Log.LogInfo($"S5 F06 P{actor} shared retries={initial}->{run.Shared.重开次数}");
                Mark("shared-"+actor);
            }
            yield return Wait("shared commit",()=>Seen("shared-"+actor) && run.Shared.重开次数==actor && !DynamicPanel.Instance.ExistFrame);
        }
    }
    private static IEnumerator BankAndIce(NetworkSession room,HeroRun run)
    {
        var t=run.Trade;
        int me=room.Host?1:2;
        var d=run.Personal(me);
        if(room.Host)
        {
            var bank=Fixture(3090);
            var ice=Fixture(3101);
            yield return Wait("ice machine initialized",()=>ice.InitFinish);
            var position=bank.transform.position+Vector3.right*3;
            PlaceFixture(ice,position);
            foreach(var actor in ActorContexts.Actors)
            {
                HeroPlaytestTest.At(actor,bank.transform.position);
                var data=actor.Data;
                data.YHTimes存=data.YHTimes取=1;
                data.BankCoin=10;
                data.BankScore=0;
                data.局内代币获取倍率=1;
                data.CoinInner=data.CoinInner1=100;
                data.刨冰机不扣血概率=0;
                data.当前卖血次数=0;
                data.SellHpTimes=3;
                using(actor.Enter()) actor.Player.CurHP=data.HeroHp=2;
                t.Changed(actor.Id);
            }
            Mark("bank-ice");
        }
        yield return Wait("bank and ice wallets",()=>Seen("bank-ice") && d.CoinInner==100);
        t.Request(TradeOp.Open,3090);
        yield return Wait("three native bank options",()=>ServiceOptions && DialoguePanel.Instance.ThreeParent.activeInHierarchy);
        yield return HeroTwoBattlesTest.Views(room,"bank-together");
        DialoguePanel.Instance.SelectIndex(2);
        yield return Wait("cancel bank",()=>t.LocalPage==TradePage.None && !t.Awaiting);
        Check(d.CoinInner==100 && d.BankCoin==10 && d.BankScore==0,"bank cancel preserves wallet");
        t.Request(TradeOp.Open,3090);
        yield return Wait("reopened bank",()=>ServiceOptions && DialoguePanel.Instance.ThreeParent.activeInHierarchy);
        yield return HeroTwoBattlesTest.Views(room,"bank-choices");
        DialoguePanel.Instance.SelectIndex(room.Host?0:1);
        yield return Wait("bank answer",()=>t.LocalPage==TradePage.None && !t.Awaiting);
        Check(room.Host?d.CoinInner==70 && d.BankCoin==35 && d.BankScore==10:d.CoinInner==110 && d.BankCoin==0 && d.BankScore==0,
            "simultaneous personal bank deposit and withdrawal");
        Mark("bank-done"+me);
        yield return Wait("both bank replies",()=>Seen("bank-done"+(3-me)));
        if(room.Host)
        {
            var ice=Fixture(3101);
            HeroPlaytestTest.At(ActorContexts.Actors[1],ice.transform.position);
            t.Request(TradeOp.Open,3090);
            yield return Wait("host in bank, guest has ice hint",()=>ServiceOptions && run.Camp.FreeToInteract(run,2));
            Mark("host-in-bank");
        }
        else
        {
            yield return Wait("guest outline uses ice configuration row",()=>Seen("host-in-bank") && run.Camp.GuestOutline==3101);
            t.Request(TradeOp.Open,run.Camp.GuestOutline);
            yield return Wait("ice choices",()=>ServiceOptions);
        }
        yield return HeroTwoBattlesTest.Views(room,"bank-and-ice");
        DialoguePanel.Instance.SelectIndex(0);
        yield return Wait("withdrawal or ice settled",()=>!t.Awaiting && t.LocalPage==TradePage.None);
        Check(room.Host?d.CoinInner==100 && d.BankCoin==5:d.HeroHp==1 && d.CoinInner==130,"different NPCs settle independently");
        Mark("ice-done"+me);
        yield return Wait("both ice replies",()=>Seen("ice-done"+(3-me)));
        if(room.Host)
        {
            var actor=ActorContexts.Actors[0];
            HeroPlaytestTest.At(actor,Fixture(3101).transform.position);
            t.Request(TradeOp.Open,3101);
            yield return Wait("safe ice prompt",()=>ServiceOptions);
            using(actor.Enter()) actor.Player.CurHP=d.HeroHp=1;
            DialoguePanel.Instance.SelectIndex(0);
            Check(t.LocalPage==TradePage.None && d.CoinInner==100 && d.HeroHp==1 && d.SellHpTimes==3,
                "host rechecks HP after opening");
            Mark("hp-rechecked");
        }
        yield return Wait("both actors at one HP",()=>Seen("hp-rechecked"));
        int coins=d.CoinInner;
        t.Request(TradeOp.Open,3101);
        yield return Wait("unsafe ice request answered",()=>!t.Awaiting);
        Check(t.LocalPage==TradePage.None && d.CoinInner==coins && d.HeroHp==1,"one HP blocks ice without spending");
    }

    internal static IEnumerator ReturnShop(NetworkSession room,HeroRun run)
    {
        if(room.Host)
        {
            var merchant=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).First(n=>HeroTrade.Merchant(HeroTrade.NpcId(n)));
            foreach(var a in ActorContexts.Actors) a.Player.transform.position=merchant.transform.position;
            Mark("first-win-merchant");
        }
        yield return Wait("return merchant after native victory",()=>Seen("first-win-merchant"));
        run.Trade.Request(TradeOp.Open);
        yield return Wait("original return shop",()=>run.Trade.LocalPage==TradePage.Inner && !ShopInner.Instance.CantOprate);
        if(DynamicPanel.Instance.ExistTeaching) DynamicPanel.Instance.CloseTeaching();
        yield return Wait("native shop tutorial closed",()=>!DynamicPanel.Instance.ExistTeaching);
        var d=run.Personal(room.Host?1:2);
        int before=d.CoinInner;
        int charge=d.RefreshTime>0?0:HoreModeSettings.Instance.刷新消耗[d.当前刷新次数];
        ShopInner.Instance.Refresh();
        yield return Wait("return shop receipt",()=>!run.Trade.Awaiting);
        Check(d.CoinInner==before-charge && d.Items.Count>0,"actual return merchant accepted refresh after win");
        yield return HeroTwoBattlesTest.Views(room,"first-win-shop");
        ShopInner.Instance.Hide();
        yield return Wait("return shop dismissed",()=>run.Trade.LocalPage==TradePage.None && !ShopInner.Instance.gameObject.activeInHierarchy);
    }

    private static IEnumerator NpcPages(NetworkSession room,HeroRun run)
    {
        var t=run.Trade;var camp=run.Camp;var pair=room.Pair!;
        int me=room.Host?1:2;var d=run.Personal(me);
        if(room.Host)
        {
            var lift=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
            foreach(var a in ActorContexts.Actors)
            {
                yield return Wait("wallet before services",()=>pair.Ready);
                pair.Trade("npc-fund-"+a.Id,a.Id,90,0,null);
                a.Player.transform.position=lift.transform.position;
                a.Data.契约次数=a.Data.SellTimes=a.Data.XJTimes=a.Data.壁挂零食箱次数=1;
                using(a.Enter()) Player.AddItem(103,autoEquip:false);
                if(a.Id==1) a.Data.局内代币获取倍率=1.5f;
            }
            var fixtures=new[]{4005,3110,3060,3070,4000}.Select(Fixture).ToList();
            yield return Wait("original NPC patrol initialization",()=>fixtures.All(n=>n.InitFinish));
            foreach(var npc in fixtures)
            {
                PlaceFixture(npc,lift.transform.position);
                Plugin.Log.LogInfo($"S5 NPC fixture row={npc.name} enum={(int)npc.enumInteractableObject} at={npc.transform.position} range={npc.InteractableRangeRadius} active={npc.gameObject.activeInHierarchy}");
            }
            foreach(var a in ActorContexts.Actors) a.Player.transform.position=lift.transform.position;
            Mark("npcs");
        }
        yield return Wait("funds and original assets",()=>Seen("npcs") && d.CoinOut==110);
        if(room.Host)
        {
            var aroma=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None).First(n=>HeroTrade.NpcId(n)==4005);
            foreach(var actor in ActorContexts.Actors) Plugin.Log.LogInfo($"S5 aroma P{actor.Id} distance={actor.Player.transform.position-aroma.transform.position} busy={t.BusyMask} waiting={camp.Waiting}");
        }
        Mark("npc-ready"+me);
        yield return Wait("both service clients ready",()=>Seen("npc-ready"+(3-me)) && !t.Awaiting);
        t.Request(TradeOp.Open,4005);
        yield return Wait("native aroma",()=>t.LocalPage==TradePage.Aroma && !香薰界面.Instance.CantOprate);
        camp.Local(CampAction.Wait);
        int slot=me-1,price=d.当前刷到的香薰[slot].cost,id=d.当前刷到的香薰[slot].id;
        香薰界面.Instance.选择效果(slot);
        yield return Wait("bought aroma",()=>!t.Awaiting && d.当前已锁香薰槽位.SequenceEqual(new[]{slot}) && pair.Ready);
        Check(d.CoinOut==110-price && d.当前已锁香薰[0].id==id && camp.Waiting==0,"personal aroma charge and busy elevator refusal");
        int refreshCost=香薰界面.Instance.刷新花费[d.当前香薰刷新次数];
        香薰界面.Instance.刷新();
        yield return Wait("refreshed aroma",()=>!t.Awaiting && d.当前香薰刷新次数==1 && pair.Ready);
        Check(d.当前刷到的香薰[slot].id==id && d.CoinOut==110-price-refreshCost,"personal aroma lock through refresh");
        yield return HeroTwoBattlesTest.Views(room,"aroma");
        香薰界面.Instance.Hide();
        yield return Wait("closed aroma",()=>t.LocalPage==TradePage.None && !香薰界面.Instance.gameObject.activeInHierarchy);
        t.Request(TradeOp.Open,3110);
        yield return Wait("original contract",()=>t.LocalPage==TradePage.Contract && !契约界面.Instance.CantOprate);
        int curse=d.当前契约[slot].对应道具;
        yield return HeroTwoBattlesTest.Views(room,"contracts");
        契约界面.Instance.Take(slot);
        yield return Wait("personal contract receipt",()=>!t.Awaiting && t.LocalPage==TradePage.None && d.CurKnapsack.Any(p=>p.ID==curse));
        t.Request(TradeOp.Open,room.Host?3060:3070);
        var page=SellAndExchangePanel.Instance;
        yield return Wait("original sale or sacrifice",()=>t.LocalPage==(room.Host?TradePage.Recycle:TradePage.Sacrifice) && !page.CantOprate);
        var choice=page.ItemParent.Find("103");
        page.Selected(choice.gameObject);
        page.Click(choice.gameObject);
        int saleQuote=int.Parse(page.SellPrice.text);
        var currency=room.Host?page.局内代币图标:page.局外代币图标;
        Check(page.Cur==103 && saleQuote>0 && page.代币图标右侧.sprite==currency && page.代币图标左下.sprite==currency,"native selected sale quote and both currency icons");
        yield return HeroTwoBattlesTest.Views(room,"sales");
        int old=room.Host?d.CoinInner:d.CoinOut;
        page.Comfirm();
        yield return Wait("personal sale",()=>!t.Awaiting && t.LocalPage==TradePage.None && !d.CurKnapsack.Any(p=>p.ID==103) && pair.Ready);
        int paid=room.Host?d.CoinInner:d.CoinOut;
        Check(paid==old+saleQuote,"sale pays quoted amount in correct currency");
        Plugin.Log.LogInfo($"S5 NPC P{me} aroma={id}/{price} refresh={refreshCost} curse={curse} sale={old}->{paid} quote={saleQuote}");
        Mark("sale-done"+me);
        yield return Wait("both sales paid",()=>Seen("sale-done"+(3-me)));
        if(room.Host)
        {
            var a=ActorContexts.Actors[0];var b=ActorContexts.Actors[1];
            a.Data.局内代币获取倍率=1; a.Data.HeroHp=a.Data.勇者模式血量上限;
            b.Data.HeroHp=1;b.Data.HeroSnowflakeFragment=0;
            Mark("snack-ready");
        }
        yield return Wait("full and injured snack owners",()=>Seen("snack-ready"));
        int coins=d.CoinInner;
        t.Request(TradeOp.Open,4000);
        yield return Wait("snack receipt",()=>!t.Awaiting);
        var tip=room.Host?HoreModeSettings.Instance.Coin:HoreModeSettings.Instance.SnowflakeFragment;
        var visible=UnityEngine.Object.FindObjectsByType<AutoAdjustAn>(FindObjectsSortMode.None);
        Check(visible.Count(n=>n.name==tip.name+"(Clone)")==1 && (room.Host?d.CoinInner==coins+10:d.HeroSnowflakeFragment==2 && d.CoinInner==coins),"owner sees native snack compensation or fragments");
        Plugin.Log.LogInfo($"S5 snack P{me} coins={coins}->{d.CoinInner} fragments={d.HeroSnowflakeFragment} tip={tip.name}");
    }

    private static string Wallet(PlayerData data)=>Wallet(HeroPairSession.Native(data));
    private static string Wallet(HeroMeta data)=>$"{data.Coins}/{data.Strength}/{data.PropSlots}/{data.CardSlots}/"+
        $"{string.Join(",",data.Owned.OrderBy(id=>id))}/{string.Join(",",data.Cards)}/{string.Join(",",data.Props)}";
    private static IEnumerator End(NetworkSession room,string? expected=null)
    {
        int owner=room.Pair!.Owner(room.Host?1:2);
        int before=room.Pair.Store.Current!.Players[owner].Coins;
        Mark("end"+room.Host);
        yield return Wait("both transactions finished",()=>Seen("end"+!room.Host));
        if(room.Host) room.EndHero();
        yield return Wait("return menu",()=>CoopSession.Hero==null && room.Pair!.Ready);
        var closing=room.Pair!.Store.Current!;
        var final=closing.Final!;
        Check(final.Reason=="abandon" && final.Credits[owner]==final.Basis.Scores[owner].Reward &&
            closing.Players[owner].Coins==before+final.Credits[owner],"terminal adds only formula delta");
        Plugin.Log.LogInfo($"S5 terminal meta={before} delta={final.Credits[owner]} balance={closing.Players[owner].Coins}");
        string wallet=Wallet(closing.Players[owner]);
        if(!string.IsNullOrEmpty(expected)) File.WriteAllText(expected,wallet);
        if(expected!=null)
        {
            var oldEpoch=room.Epoch;
            Mark("terminal"+room.Host);
            yield return Wait("both saw terminal",()=>Seen("terminal"+!room.Host));
            if(room.Host) {yield return Wait("same room ready",()=>room.CanBeginHero); room.BeginHero();}
            yield return Wait("actors",()=>room.Epoch!=oldEpoch && CoopSession.Hero?.CampEntered==true && !CoopSession.Starting && room.Pair.Ready);
            Check(Wallet(CoopSession.Hero!.Personal(room.Host?1:2))==wallet,"same connection reopened with personal purchase");
            Mark("reopened"+room.Host);
            yield return Wait("both saw new wallets",()=>Seen("reopened"+!room.Host));
            if(room.Host) room.EndHero();
            yield return Wait("return after same room restart",()=>CoopSession.Hero==null && room.Pair.Ready);
        }
        Mark("trade-finished"+room.Host);
        yield return Wait("both verified final wallets",()=>Seen("trade-finished"+!room.Host));
        Plugin.Log.LogInfo("HERO CAMP PASS S5 "+Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP"));
        Application.Quit();
    }
}
