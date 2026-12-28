using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroRouteTest
{
    private static bool Active => Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Route";

    private static string Variant => Environment.GetEnvironmentVariable("THOIFNET_ROUTE")??"Normal";
    internal static bool ReleaseAudit => Active && Variant=="Normal" && Environment.GetEnvironmentVariable("THOIFNET_RELEASE_AUDIT")=="1";
    private static bool MenuAudit => ReleaseAudit || HeroPostBattleTest.Enabled;
    // Native PETimer can route an exception to its private log without surfacing it in the Unity log.
    [HarmonyPatch(typeof(PETimer),"LogInfo")]
    private static class RouteTimerFailure
    {
        private static void Prefix(string __0)
        {
            if(Active && __0.Contains("Exception"))
                Plugin.Log.LogError("S7 original timer failure "+__0.Replace('\r',' ').Replace('\n',' '));
        }
    }

    [HarmonyPatch(typeof(PETimer),nameof(PETimer.AddUnscaledTimeTask))]
    private static class RouteIntroTimer
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix(Action<int> __0,double __1)
        {
            if(Active && CoopSession.Host && CoopSession.Hero is { Level:5002 or 5102 } run &&
                __0.Method.Name.Contains("BattleBefore"))
                Plugin.Log.LogInfo($"S7 opening timer {__0.Method.Name} delay={__1} scene={run.Scene} epoch={NetworkSession.Instance?.Epoch} clock={Time.timeScale} t={Time.realtimeSinceStartup:F2}");
        }
    }

    private static readonly System.Collections.Generic.HashSet<int> forced=new();
    private static int[]? dlcAwards;
    [HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.GetWBCAward))]
    private static class HammerFixture
    {
        private static void Postfix(ref HoreModeSettings.万宝槌奖池 __result)
        {
            if(ReleaseAudit && ActorContexts.Current?.Id==2 && Player.Data.Out.Count==1)
                __result=new HoreModeSettings.万宝槌奖池 {Type=HoreModeSettings.万宝槌奖励类型.局内代币,Count=7};
        }
    }
    [HarmonyPatch(typeof(AssetUtil),nameof(AssetUtil.SpawnBulletSync))]
    private static class KappaCannonProbe
    {
        private static void Prefix(EnumBullet __0,ref Action<Bullet> __1)
        {
            if(NetworkSession.Instance?.Pilot is {OutputPilot:true,Open:true} output && __0 is EnumBullet.A6 or EnumBullet.A75)
                __1=output.CaptureIce(__0,__1);
            if(CoopSession.Host && NetworkSession.Instance?.Pilot is {WavePilot:true} pilot)
                __1=pilot.WaveCreation(__0,__1);
            if(SuikaPatternTest.Enabled && CoopSession.Host && (int)__0==SuikaPatternTest.Fireball)
                __1=SuikaPatternTest.ObserveCreation(__1);
            if(!Active || !CoopSession.Host || CoopSession.Hero?.Level is not (5005 or 5105) ||
                Boss.Instance is not {CurrentStageIndex:3} || __1.Target?.GetType().DeclaringType!=typeof(BulletEmitter)) return;
            var callback=__1;
            var nested=(Delegate?)AccessTools.Field(callback.Target.GetType(),"ac")?.GetValue(callback.Target);
            __1=bullet=>
            {
                bool completed=false;
                try {callback(bullet);completed=true;}
                finally
                {
                    if(!completed)
                        Plugin.Log.LogError($"S7 cannon callback failed bullet={__0} managedNull={ReferenceEquals(bullet,null)} unityNull={!bullet} callback={callback.Method.Name} inner={nested?.Method.Name} target={nested?.Target?.GetType()} frame={Time.frameCount}");
                }
            };
        }
    }
    [HarmonyPatch(typeof(HeroTrade),nameof(HeroTrade.AddPrize))]
    private static class EmptyQuizPrize
    {
        private static void Prefix(HeroTrade __instance,System.Collections.Generic.IEnumerable<RowCfgShopItem> rows)
        {
            if(Active && Variant=="Sources" && rows is RowCfgShopItem[] batch && batch.Length==1 && batch[0].id==453)
                __instance.AddPrize(Array.Empty<RowCfgShopItem>());
        }
    }
    [HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
    private static class DlcDeparture
    {
        // The first draw commits in HeroTargetSelected. Later draws precede
        // GotoIntermission and the next room's event choices.
        [HarmonyPriority(Priority.First)]
        private static void Postfix()
        {
            if(dlcAwards==null || !Active || !CoopSession.Host || CoopSession.HeroInFlow is not HeroRun run) return;
            var data=run.Shared;
            int wins=data.Out.Count;
            if(wins>=dlcAwards.Length) return;
            var awards=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward;
            var original=awards[data.CurDataIndex];
            var award=awards[dlcAwards[wins]];
            Check(data.History.Count==wins+1 && data.History[wins]==original.id && data.CurTaskID==original.taskID &&
                original.challenge==award.challenge,"native draw completed before controlled DLC selection");
            data.History[wins]=award.id;
            data.CurDataIndex=award.id;
            data.CurTaskID=award.taskID;
            Plugin.Log.LogInfo($"S7 controlled DLC departure wins={wins} originalRow={original.id} originalTask={original.taskID} row={award.id} task={award.taskID}");
        }
    }
    [HarmonyPatch(typeof(HeroCamp),nameof(HeroCamp.Commit))]
    private static class EndpointFixture
    {
        private static void Prefix()
        {
            if(!Active || Variant is not ("ExtraEnd" or "HiddenEnd")) return;
            var d=CoopSession.Hero!.Shared;
            d.CurGroupIndex=4;d.CurLevelIndex5=2;d.CurLevel=3;
            d.HasReiSen=Variant=="HiddenEnd";
            d.CurDataIndex=d.HasReiSen?16:15;
            d.CurTaskID=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[d.CurDataIndex].taskID;
            Plugin.Log.LogInfo($"S7 controlled endpoint row={d.CurDataIndex}; no previous wins inserted");
        }
    }
    [HarmonyPatch(typeof(HeroCamp),nameof(HeroCamp.StartBattleScene))]
    private static class EncounterFixture
    {
        private static void Prefix(HeroRun run)
        {
            if(!Active) return;
            if((Variant=="Hidden" || ReleaseAudit) && run.Shared.Out.Count==0)
            {
                run.Shared.CurData3=4;
                Plugin.Log.LogInfo("S7 controlled encounter row=4 type=60 on first battle");
                return;
            }
            if(Variant!="Six") return;
            var d=run.Shared;
            var rows=HoreModeSettings.Instance.Data3s;
            // Use the narrowest eligible event first. Keep the route and its draws intact.
            var choice=Enumerable.Range(0,rows.Count).Where(i=>!forced.Contains(i) && !rows[i].Levels.Contains(d.CurTaskID))
                .OrderByDescending(i=>rows[i].Levels.Count).DefaultIfEmpty(-1).First();
            if(choice<0) return;
            forced.Add(choice); d.CurData3=choice;
            Plugin.Log.LogInfo($"S7 controlled encounter row={choice} type={(int)rows[choice].Type} task={d.CurTaskID}");
        }
    }
    [HarmonyPatch(typeof(HeroCamp),nameof(HeroCamp.Tick))]
    private static class RouteProtection
    {
        private static void Postfix(HeroCamp __instance)
        {
            if(!Active || !CoopSession.Host || __instance.Phase!=CampPhase.Fighting) return;
            foreach(var actor in ActorContexts.Actors)
                using(actor.Enter()) actor.Player.InvincibleTime=3;
        }
    }
    [HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.GetBattleEvent))]
    private static class Draw
    {
        private static void Prefix(out (int Budget,HoreModeSettings.BattleEventType[] Old) __state) =>
            __state=Active?(Player.Data.BattleEventCount,Player.Data.Old.ToArray()):default;
        private static void Postfix((int Budget,HoreModeSettings.BattleEventType[] Old) __state,HoreModeSettings.Data3 __result)
        {
            if(!Active) return;
            var d=Player.Data;
            if(__result.Type!=HoreModeSettings.BattleEventType.None)
                Check(d.BattleEventCount==__state.Budget-1 && !__state.Old.Contains(__result.Type) &&
                    d.Old.Last()==__result.Type && !__result.Levels.Contains(d.CurTaskID),"native draw consumed one eligible new type");
            Plugin.Log.LogInfo($"S7 draw task={d.CurTaskID} wins={d.Out.Count} budget={__state.Budget}/{d.BattleEventCount} type={(int)__result.Type} excluded={string.Join(",",d.Old.Select(t=>(int)t))}");
        }
    }

    [HarmonyPatch]
    private static class HazardContact
    {
        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PlayerHeart),"OnTriggerEnter2D");
            yield return AccessTools.Method(typeof(PlayerHeart),"OnTriggerExit2D");
        }
        private static void Prefix(PlayerHeart __instance,Collider2D __0,System.Reflection.MethodBase __originalMethod)
        {
            if(Active && CoopSession.Host && __0.CompareTag("秒杀"))
                Plugin.Log.LogInfo($"S7 natural contact {__originalMethod.Name} actor={ActorContexts.Resolve(__instance.transform)?.Id} object={__0.name} level={CoopSession.Hero?.Level} frame={Time.frameCount}");
        }
    }

    [HarmonyPatch(typeof(JieSuan_Temp),nameof(JieSuan_Temp.Calc))]
    private static class Payout
    {
        private static void Postfix(System.Collections.Generic.List<int> __result)
        {
            if(Active && ActorContexts.Current is CoopActor a)
                Plugin.Log.LogInfo($"S7 payout P{a.Id} task={Player.Data.CurTaskID} index={Player.Data.CurData3} components={string.Join(",",__result)}");
        }
    }

    private static IEnumerator SharedContract(NetworkSession room,HeroRun run)
    {
        var trade=run.Trade;
        if(room.Host)
        {
            var npc=HeroTradeTest.Fixture(3110);
            yield return Wait("contract NPC ready",()=>npc.InitFinish);
            foreach(var actor in ActorContexts.Actors)
            {
                actor.Player.transform.position=npc.transform.position;
                actor.Data.契约次数=1;
                actor.Data.当前契约=契约界面.Instance.契约配置.OrderByDescending(c=>c.对应道具==348).Take(3).ToList();
            }
            Mark("contract-ready");
        }
        yield return Wait("both contract offers",()=>Seen("contract-ready"));
        trade.Request(TradeOp.Open,3110);
        var page=契约界面.Instance;
        yield return Wait("contract displayed",()=>trade.LocalPage==TradePage.Contract && !page.CantOprate);
        if(room.Host) yield return Wait("guest signed first",()=>Seen("guest-signed") && run.Personal(2).Zuzhou.Any(p=>p.ID==348));
        if(room.Host) Check(DataMgr.Instance.战斗事件出现概率==999,"guest world effect visible before host contracts");
        uint revision=trade.LocalRevision;
        page.Take(0);
        yield return Wait("contract granted",()=>!trade.Awaiting && trade.LocalPage==TradePage.None);
        if(!room.Host)
        {
            room.Send(Message.TradeAction,w=>{w.Put(room.Epoch);w.Put(run.Camp.Visit);w.Put(run.Camp.Cycle);w.Put(revision);w.Put((byte)TradeOp.Use);w.Put(0);});
            Mark("guest-signed");
        }
        if(room.Host)
        {
            Check(ActorContexts.Actors.All(a=>a.Data.Zuzhou.Count(p=>p.ID==348)==1) && DataMgr.Instance.战斗事件出现概率==1998,
                "two legitimate world sources, replay did not add another");
            Plugin.Log.LogInfo("S7 F06 guest 999, both 1998, unique contracts per owner 1/1");
            Mark("both-signed");
        }
        yield return Wait("both contracts applied",()=>Seen("both-signed"));
    }

    private static IEnumerator OpenChest(HeroRun run,int owner)
    {
        var trade=run.Trade;
        var d=run.Personal(owner);
        trade.Request(TradeOp.Open,4010);
        var modal=DynamicPanel.Instance;
        yield return Wait("locked chest",()=>HeroTradeTest.ServiceOptions);
        // The Open receipt carries the guest's authoritative inventory, including this visit's rewards.
        int before=d.CurKnapsack.Count(p=>p.ID==451);
        Check(before>0,"original chest shows the key before spending it");
        DialoguePanel.Instance.SelectIndex(0);
        for(int gift=0;gift<2;gift++)
        {
            yield return Wait("chest prize "+gift,()=>!trade.Awaiting && AwardPanel1.Instance.gameObject.activeInHierarchy && !AwardPanel1.Instance.CantOprate && PersonalBonusChoice.ArtReady(AwardPanel1.Instance) && !modal.ExistTC);
            AwardPanel1.Instance.Sell();
            yield return Wait("chest request",()=>!trade.Awaiting);
        }
        yield return Wait("key spent",()=>trade.LocalPage==TradePage.None && d.CurKnapsack.Count(p=>p.ID==451)==before-1);
    }

    private static IEnumerator NaturalChest(NetworkSession room,HeroRun run,int visit)
    {
        var mark="native-chest-"+visit+"-";
        if(room.Host)
        {
            var chest=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None)
                .FirstOrDefault(n=>HeroTrade.NpcId(n)==4010 && n.InitFinish);
            var owner=ActorContexts.Actors.FirstOrDefault(a=>a.Data.上锁的箱子次数>0 && a.Data.CurKnapsack.Any(p=>p.ID==451));
            if(chest && owner!=null)
            {
                owner.Player.transform.position=chest.transform.position;
                Mark(mark+owner.Id);
            }
            Mark(mark+"checked");
        }
        yield return Wait("native chest survey",()=>Seen(mark+"checked"));
        int id=Seen(mark+"1")?1:Seen(mark+"2")?2:0;
        if(id==0) yield break;
        if(room.Host==(id==1))
        {
            yield return OpenChest(run,id);
            Plugin.Log.LogInfo($"S7 natural chest P{id} consumed reward key 451 at camp {visit}; two awards");
            Mark(mark+"opened");
        }
        yield return Wait("native chest opened",()=>Seen(mark+"opened"));
    }

    private static IEnumerator GuestSources(NetworkSession room,HeroRun run)
    {
        var trade=run.Trade;var d=run.Personal(2);
        if(room.Host)
        {
            var guest=ActorContexts.Actors[1];
            using(guest.Enter())
            {
                if(!d.CurKnapsack.Any(p=>p.ID==122)) Player.AddItem(122,autoEquip:false);
                if(!d.CurKnapsack.Any(p=>p.ID==451))
                {
                    Player.AddItem(451,autoEquip:false);
                    Plugin.Log.LogInfo("S7 controlled chest key 451");
                }
            }
            var present=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None);
            foreach(int id in new[]{3070,3080,4010})
            {
                var npc=present.FirstOrDefault(n=>HeroTrade.NpcId(n)==id)??HeroTradeTest.Fixture(id);
                yield return Wait("NPC loaded "+id,()=>npc.InitFinish);
                HeroTradeTest.PlaceFixture(npc,guest.Player.transform.position);
            }
            d.XJTimes=d.WDTimes=d.上锁的箱子次数=1;
            Plugin.Log.LogInfo("S7 controlled NPC placement and tagged item 122; guest acts through original pages");
            Mark("services-ready");
        }
        yield return Wait("hidden route NPCs",()=>Seen("services-ready"));
        if(!room.Host)
        {
            yield return OpenChest(run,2);
            var modal=DynamicPanel.Instance;
            trade.Request(TradeOp.Open,3070);
            var sale=SellAndExchangePanel.Instance;
            yield return Wait("sacrifice native list",()=>trade.LocalPage==TradePage.Sacrifice && !sale.CantOprate);
            var source=sale.ItemParent.Find("122").gameObject;
            sale.Selected(source);sale.Click(source);sale.Comfirm();
            yield return Wait("fragment A",()=>!trade.Awaiting && AwardPanel1.Instance.gameObject.activeInHierarchy && AwardPanel1.Instance.ItemParent.GetChild(0).name=="452" && !AwardPanel1.Instance.CantOprate && PersonalBonusChoice.ArtReady(AwardPanel1.Instance));
            AwardPanel1.Instance.Take(0);
            yield return Wait("fragment A in own bag",()=>trade.LocalPage==TradePage.None && d.CurKnapsack.Any(p=>p.ID==452));
            trade.Request(TradeOp.Open,3080);
            yield return Wait("TV welcome",()=>!trade.Awaiting && HeroTradeTest.ServiceOptions);
            var dialogue=DialoguePanel.Instance;
            dialogue.SelectIndex(0);
            for(int q=0;q<3;q++)
            {
                yield return Wait("TV answers "+q,()=>!trade.Awaiting && HeroTradeTest.ServiceOptions);
                if(q==0)
                {
                    Mark("native-TV-visible");
                    yield return HeroTwoBattlesTest.Views(room,"tv-question");
                }
                dialogue.SelectIndex(0);
            }
            bool emptyExchanged=false;
            int emptyBalance=0;
            foreach(int item in new[]{453,454})
            {
                yield return Wait("guest prize "+item,()=>
                {
                    var a=AwardPanel1.Instance;
                    if(trade.Awaiting || !a.gameObject.activeInHierarchy || a.CantOprate || !PersonalBonusChoice.ArtReady(a) || modal.ExistTC) return false;
                    if(emptyExchanged) Check(d.CoinInner==emptyBalance,"empty award exchanged at the displayed native price");
                    var first=a.ItemParent.GetChild(0);
                    if(!first.gameObject.activeInHierarchy)
                    {
                        emptyBalance=d.CoinInner+int.Parse(a.Number.text);
                        emptyExchanged=true;
                        Plugin.Log.LogInfo($"S7 empty native award P2 quote={a.Number.text} wallet={d.CoinInner}");
                    }
                    if(first.gameObject.activeInHierarchy && first.name==item.ToString()) return true;
                    a.Sell();return false;
                });
                if(item==454)
                {
                    var cfg=BaseSingleTon<ConfigManager>.Instance.cfgProps[item];
                    var titlePath=DataMgr.AssetPathDic[cfg.nameIcon];
                    var expected=AssetUtil.LoadSpriteAsync(titlePath.Contains("4K")?ToolFun.Get1K2K4KPath(titlePath):titlePath);
                    var title=AwardPanel1.Instance.ItemParent.GetChild(0).Find("名字").GetComponent<UnityEngine.UI.Image>();
                    yield return Wait("native gem card title",()=>expected.IsCompleted && title.enabled && title.sprite==expected.GetAwaiter().GetResult());
                    Plugin.Log.LogInfo("S7 native gem card title "+title.sprite.name);
                    Mark("native-gem-visible");
                    yield return HeroTwoBattlesTest.Views(room,"gem-award");
                }
                if(item==453 && Variant=="Sources") Check(emptyExchanged,"empty award before the fragment settled");
                emptyExchanged=false;
                AwardPanel1.Instance.Take(0);
            }
            yield return Wait("gem in guest bag",()=>trade.LocalPage==TradePage.None && d.CurKnapsack.Any(p=>p.ID==454));
            Check(!sale.gameObject.activeInHierarchy,"sacrifice page closed after personal award");
            Mark("gem-ready");
        }
        else
        {
            yield return Wait("guest in native TV dialogue",()=>Seen("native-TV-visible"));
            yield return HeroTwoBattlesTest.Views(room,"tv-question");
            yield return Wait("guest in native gem award",()=>Seen("native-gem-visible"));
            yield return HeroTwoBattlesTest.Views(room,"gem-award");
        }
        yield return Wait("host sees guest gem",()=>Seen("gem-ready"),200);
        if(room.Host)
        {
            Check(d.CurKnapsack.Any(p=>p.ID==454) && !d.CurKnapsack.Any(p=>p.ID is 451 or 452 or 453) &&
                !run.Shared.CurKnapsack.Any(p=>p.ID is 452 or 453 or 454),"guest-only NPC payments and fusion");
            Plugin.Log.LogInfo("S7 guest chest two awards; 122 sacrificed for 452; TV 453 merged after two victories");
        }
    }

    // Exercise the game's selector itself, without starting a scene or consuming a real draw.
    private static void CheckDraws(PlayerData d,HeroRules rules,HeroDlc shared)
    {
        static void Verify(bool ok,string message)
        {
            if(!ok) throw new InvalidOperationException("Hero route "+message);
        }
        var state=UnityEngine.Random.state;
        var original=(d.CurGroupIndex,d.CurLevelIndex5,d.CurLevel,d.CurDataIndex,d.CurTaskID,d.Hard,d.History,d.Out);
        var counts=new int[31];
        bool challenge=(rules & HeroRules.Challenge)!=0;
        bool dlc=(rules & HeroRules.Dlc)!=0;
        try
        {
            d.Hard=new() {false,false,false,false,false,false};
            d.History=new();
            d.Out=new();
            d.CurLevel=0;
            for(int trial=0;trial<64;trial++)
            {
                d.CurGroupIndex=d.CurLevelIndex5=0;
                d.History.Clear();
                d.Out.Clear();
                for(int floor=1;floor<=7;floor++)
                {
                    DataMgr.NextLevel();
                    var row=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[d.CurDataIndex];
                    Verify(row.taskID==d.CurTaskID && (row.challenge==1)==challenge && d.CurLevel==0,"native stage difficulty");
                    Verify(!d.Out.Any(x=>x.Item1==row.id),"native stage exclusion");
                    if(floor==7) Verify(row.id==(challenge?14:7),"Reimu has the selected variant");
                    if(row.id is 20 or 27) Verify(dlc && (shared & HeroDlc.Koishi)!=0 && floor is 5 or 6,"Koishi eligibility");
                    if(row.id is 21 or 28) Verify(dlc && (shared & HeroDlc.MokouKaguya)!=0 && floor==6,"Mokou eligibility");
                    if(row.id is 22 or 29) Verify(dlc && (shared & HeroDlc.MokouKaguya)!=0 && floor==5,"Kaguya eligibility");
                    counts[row.id]++;
                    d.Out.Add((row.id,false,false));
                }
            }
        }
        finally
        {
            (d.CurGroupIndex,d.CurLevelIndex5,d.CurLevel,d.CurDataIndex,d.CurTaskID,d.Hard,d.History,d.Out)=original;
            UnityEngine.Random.state=state;
        }
        int offset=challenge?7:0;
        Check((counts[20+offset]>0)==(dlc && (shared & HeroDlc.Koishi)!=0),"native Koishi draw");
        foreach(int id in new[]{21,22})
            Check((counts[id+offset]>0)==(dlc && (shared & HeroDlc.MokouKaguya)!=0),"native Mokou/Kaguya draw");
        Plugin.Log.LogInfo($"ROUTE SAMPLE rules={rules} shared={shared} runs=64 counts={string.Join(",",counts)}");
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        var saves=BaseSingleTon<SaveManager>.Instance;
        var rules=Variant switch
        {
            "Challenge"=>HeroRules.Challenge,"Dlc"=>HeroRules.Dlc,
            "ChallengeDlc"=>HeroRules.Challenge|HeroRules.Dlc,_=>HeroRules.None
        };
        bool directDlc=Plugin.Isolated && Plugin.LoopbackTest && Environment.GetEnvironmentVariable("THOIFNET_ROUTE_DLC_DRAW")=="all";
        if(directDlc)
        {
            const HeroDlc required=HeroDlc.Koishi|HeroDlc.MokouKaguya;
            Check((rules & HeroRules.Dlc)!=0 && (room.Pair!.SharedDlc & required)==required,
                "DLC route requires both shared DLC packs and a Dlc or ChallengeDlc route");
        }
        if(rules!=HeroRules.None)
        {
            if(room.Host) room.ToggleRule(rules);
            yield return Wait("route settings",()=>room.Rules==rules);
            Mark("rules"+room.Host);
            yield return Wait("both settings",()=>Seen("rules"+!room.Host));
        }
        if(MenuAudit)
        {
            var settings=saves.SettingData;
            var menu=MainMenuPanel.Instance;
            Check(!DataMgr.UnlockHeroMode(),"empty isolated slot has no story unlock");
            saves.SetCurSaveData(1);
            GameManager.StatisticsMgr=saves.CurSave2Data.StatisticsMgr;
            saves.CurSave1Data.Coin=73;
            saves.CurSave1Data.Progress=3;
            saves.SavePlayerData(true,true,true);
            if(room.Host)
            {
                settings.更新提示教学=true;
                settings.UnlockHeroMode=true;
            }
            var transition=AccessTools.FieldRefAccess<MainMenuPanel,float>("m_ChangeCD");
            yield return Wait("native menu ready to enter",()=>transition(menu)<=0f);
            menu.Step0_1();
            var button=menu.MainBtnList2[2];
            yield return Wait("native room entry visible",()=>button.gameObject.activeInHierarchy);
            if(HeroPostBattleTest.Enabled)
            {
                yield return Wait("native menu settled",()=>button.gameObject.activeInHierarchy &&
                    button.GetComponentsInChildren<TransImage>()
                    .Any(i=>i.sprite && i.canvasRenderer.GetInheritedAlpha()>.99f) &&
                    (!UIMgr.Instance.SceneMask.gameObject.activeInHierarchy || UIMgr.Instance.SceneMask.color.a<=.01f));
                Plugin.Log.LogInfo("S7 LOCKED MENU "+string.Join(" / ",menu.MainBtnList2.Where(b=>b.gameObject.activeInHierarchy)
                    .Select(b=>b.name+"="+string.Join("|",b.GetComponentsInChildren<TransImage>().Where(i=>i.sprite).Select(i=>i.sprite.name)))));
            }
            yield return HeroTwoBattlesTest.Views(room,"release-menu");
            var modal=DynamicPanel.Instance;
            yield return Wait("native room entry ready",()=>CoopLobbyTest.HeroButtonReady(menu));
            button.Click();
            yield return Wait("room page ready",()=>CoopLobbyPage.Instance?.Built==true && room.CanToggleLobbyReady && modal.BtnClickCD<=0);
            room.ToggleLobbyReady();
            yield return Wait("personal entry notice",()=>modal.Comfirm.activeInHierarchy && modal.Comfirm.transform.localScale.x>=.99f);
            Check(modal.ComfirmTip.transId==100039 && !settings.HeroModeJuTouTip,"native entry prompt owned by the local player");
            string entry=System.IO.Path.Combine(Plugin.SaveDirectory,"release-entry-"+(room.Host?"host":"guest")+".png");
            ScreenCapture.CaptureScreenshot(entry);
            yield return Wait("personal notice captured",()=>System.IO.File.Exists(entry) && new System.IO.FileInfo(entry).Length>0);
            modal.ComfrimYesBtn.onClick.Invoke();
        }
        else if(room.Host) {yield return Wait("start route",()=>room.CanBeginHero);room.BeginHero();}
        var pair=room.Pair!;
        var previousEncounterObjects=new System.Collections.Generic.HashSet<GameObject>();
        for(int fight=1; ;fight++)
        {
            yield return Wait("actors",()=>CoopSession.Hero?.CampEntered==true && CoopSession.Hero.Camp.Phase==CampPhase.Free &&
                !CoopSession.Starting && !LoadingPanel.Instance.gameObject.activeInHierarchy &&
                (!room.Host || room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready),240);
            var run=CoopSession.Hero!;
            var camp=run.Camp;
            if(fight==1 && room.Host && Variant is "Normal" or "Challenge" or "Dlc" or "ChallengeDlc")
                using(ActorContexts.Actors[0].Enter()) CheckDraws(run.Shared,rules,pair.SharedDlc);
            // Keep all 64 native samples unmodified. CheckDraws requires that
            // every requested DLC row appeared before we can select it.
            if(fight==1 && directDlc)
                dlcAwards=Variant=="ChallengeDlc" ? new[]{29,28,27} : new[]{22,21,20};
            if(HeroPostBattleTest.Enabled && fight==5)
            {
                yield return HeroPostBattleTest.End(room,run);
                yield break;
            }
            if(ReleaseAudit && fight<=2)
            {
                var trade=run.Trade;
                if(room.Host) Mark("release-camp-ready-"+fight);
                yield return Wait("both release camp actors ready",()=>Seen("release-camp-ready-"+fight));
                yield return Wait("local camp presentation finished",()=>
                    (room.Host ? !HeroModePerformance.Performance : !run.FixedView.CampCameraLocked) &&
                    !DynamicPanel.Instance.ExistTC && !DynamicPanel.Instance.ExistTeaching && !DynamicPanel.Instance.ExistFrame);
                trade.Request(TradeOp.Bag);
                yield return Wait("audit bag",()=>trade.LocalPage==TradePage.Bag && !EquipPanel.Instance.CantOprate);
                yield return HeroTwoBattlesTest.Views(room,"release-bag-"+fight);
                trade.Request(TradeOp.Close);
                yield return Wait("audit bag closed",()=>trade.LocalPage==TradePage.None && !EquipPanel.Instance.gameObject.activeInHierarchy);
                yield return HeroExperienceTest.Walk(room,"release-merchant-"+fight,true);
                trade.Request(TradeOp.Open);
                var shop=fight==1?(NewPanelBase)ShopOut.Instance:ShopInner.Instance;
                yield return Wait("audit shop",()=>shop.gameObject.activeInHierarchy && !shop.CantOprate && !DynamicPanel.Instance.ExistTC);
                yield return HeroTwoBattlesTest.Views(room,"release-shop-"+fight);
                if(fight==1)
                {
                    var d=run.Personal(room.Host?1:2);
                    int before=d.CoinOut;
                    ShopOut.Instance.LevelUp(room.Host?0:1);
                    yield return Wait("audit permanent upgrade",()=>d.CoinOut<before && pair.Ready);
                    yield return HeroTwoBattlesTest.Views(room,"release-upgrade");
                }
                shop.Hide();
                yield return Wait("audit shop closed",()=>trade.LocalPage==TradePage.None && !shop.gameObject.activeInHierarchy);
            }
            bool finishedDlc=dlcAwards!=null && fight==dlcAwards.Length+1;
            if(Variant=="Sources" || finishedDlc)
            {
                if(!finishedDlc && room.Host)
                {
                    foreach(var actor in ActorContexts.Actors)
                        actor.Data.Out.AddRange(new[]{(1,true,false),(2,true,false)});
                    Plugin.Log.LogInfo("S7 controlled two-win history for isolated NPC source regression");
                }
                if(!finishedDlc) yield return GuestSources(room,run);
                else
                {
                    Mark("dlc-camp-"+room.Host);
                    yield return Wait("both DLC players back at camp",()=>Seen("dlc-camp-"+!room.Host) && pair.Ready);
                }
                if(room.Host) run.Endgame.Abandon(run);
                yield return Wait("source test terminal",()=>pair.Store.Current!.Final?.Reason=="abandon");
                if(finishedDlc)
                    Check(pair.Store.Current!.Final!.Basis.Scores.All(s=>s.History.Select(g=>g.Level).SequenceEqual(dlcAwards!)),
                        "both DLC histories preserve all three native victory rows");
                yield return Wait("native abandon page",()=>JieSuan_Final.Instance.gameObject.activeInHierarchy && !JieSuan_Final.Instance.CantOprate);
                yield return ConfirmFinal();
                yield return Wait("source test room",()=>CoopSession.Hero==null && !CoopSession.Starting);
                Mark("sources-done"+room.Host);
                yield return Wait("both source exits",()=>Seen("sources-done"+!room.Host));
                Plugin.Log.LogInfo(finishedDlc ? $"HERO CAMP PASS Route {Variant} rows={string.Join(",",dlcAwards!)} head={pair.Store.Head}" : "HERO CAMP PASS Sources");
                Application.Quit();yield break;
            }
            if(room.Host && fight>1)
            {
                Check(previousEncounterObjects.All(go=>!go) && !run.Encounter && run.EncounterEffects.Count==0 &&
                    !BattleEvent2.m_Go && !UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>() &&
                    !UnityEngine.Object.FindFirstObjectByType<BattleEvent1>() && !UnityEngine.Object.FindFirstObjectByType<BattleEvent2>() &&
                    !UnityEngine.Object.FindFirstObjectByType<BattleEvent3>() && !UnityEngine.Object.FindFirstObjectByType<BattleEvent4>(),
                    "previous encounter cleared at camp "+fight);
                previousEncounterObjects.Clear();
            }
            if(Variant is "Normal" or "Extra" && fight>1) yield return NaturalChest(room,run,fight);
            if(Variant=="Extra" && fight==2) yield return SharedContract(room,run);
            if(Variant=="Extra" && room.Host && fight>2)
                Plugin.Log.LogInfo($"S7 contract after {fight-1} wins: sources={run.Shared.PP16.Count}/{run.Personal(2).PP16.Count} chance={DataMgr.Instance.战斗事件出现概率}");
            if(Variant=="Hidden" && fight==3) yield return GuestSources(room,run);
            if(room.Host)
            {
                if(fight==1)
                {
                    foreach(var row in HoreModeSettings.Instance.Data3s)
                        Plugin.Log.LogInfo($"S7 prefab {row.Type} {row.EventPrefab.name} components={string.Join(",",row.EventPrefab.GetComponentsInChildren<MonoBehaviour>(true).Where(c=>c).Select(c=>c.GetType().Name).Distinct())} renderers={row.EventPrefab.GetComponentsInChildren<Renderer>(true).Length}");
                    if(Variant is "Extra" or "Hidden")
                    {
                        run.Shared.MaxLevel=3; run.Shared.CurLevelIndex=3;
                        run.Shared.结束过一轮转斗=true;
                        Plugin.Log.LogInfo("S7 controlled prior victory and unlocked difficulty 3; native event sampler unmodified");
                    }
                }
                var npcs=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None);
                Plugin.Log.LogInfo($"S7 camp {fight} native NPCs={string.Join(",",npcs.Select(n=>(int)n.enumInteractableObject))}");
                var lift=npcs.Single(n=>(int)n.enumInteractableObject==4003);
                foreach(var a in ActorContexts.Actors) a.Player.transform.position=lift.transform.position;
                Mark("lift"+fight);
            }
            yield return Wait("lift",()=>Seen("lift"+fight),240);
            camp.Local(CampAction.Wait);
            var page=fight==1?(NewPanelBase)LevelSelected.Instance:RoomSelected.Instance;
            yield return Wait("select",()=>camp.Selecting && (!room.Host || page.gameObject.activeInHierarchy && !page.HideDuration && !page.CantOprate &&
                !DynamicPanel.Instance.ExistTeaching && !DynamicPanel.Instance.ExistTC && page.GetComponent<CanvasGroup>().alpha>.95f));
            if(fight<=2) yield return HeroTwoBattlesTest.Views(room,"select-"+fight);
            if(room.Host)
            {
                if(fight==1)
                {
                    LevelSelected.Instance.Depart();
                    int answered=0;
                    while(DynamicPanel.Instance.ExistFrame && camp.Selecting)
                    {
                        var prompt=DynamicPanel.Instance;
                        if(prompt.Comfirm.activeInHierarchy && prompt.Comfirm.transform.localScale.x>=.99f && prompt.ComfirmTip.transId!=answered)
                        {
                            answered=prompt.ComfirmTip.transId;
                            if(answered==100040) prompt.ComfrimYesBtn.onClick.Invoke();
                            else if(prompt.ComfirmTip.transId==100042) prompt.ComfirmNoBtn.onClick.Invoke();
                        }
                        yield return null;
                    }
                }
                else
                {
                    var rooms=RoomSelected.Instance;
                    if(Variant=="Hidden" && fight==3)
                    {
                        Check(rooms.镶嵌按钮.activeInHierarchy,"guest gem available on host page");
                        rooms.镶嵌宝石();
                        yield return Wait("socket confirmation",()=>DynamicPanel.Instance.Comfirm.activeInHierarchy && DynamicPanel.Instance.Comfirm.transform.localScale.x>=.99f);
                        DynamicPanel.Instance.ComfrimYesBtn.onClick.Invoke();
                        yield return Wait("socket receipt",()=>pair.Store.Current!.Open!.GemOwner==pair.Remote);
                        Check(!run.Personal(2).CurKnapsack.Any(p=>p.ID==454) && run.Shared.镶嵌了宝石,"socket spent guest gem");
                        yield return Wait("socket alert",()=>DynamicPanel.Instance.Alert.activeInHierarchy && DynamicPanel.Instance.Alert.transform.localScale.x>=.99f);
                        yield return HeroTwoBattlesTest.Views(room,"socket");
                        DynamicPanel.Instance.AlertYesBtn.onClick.Invoke();
                        yield return Wait("socket cleared",()=>!DynamicPanel.Instance.ExistFrame && !(bool)AccessTools.Property(typeof(RoomSelected),"禁止交互").GetValue(rooms));
                        Plugin.Log.LogInfo("S7 socket P2 spent 454 receipt="+pair.Store.Head);
                    }
                    if(Variant=="Hidden" && fight==8)
                        yield return Wait("native hidden gate",()=>run.Shared.HasReiSen && !(bool)AccessTools.Property(typeof(RoomSelected),"禁止交互").GetValue(rooms));
                    int side=run.Shared.CurData3_2!=0?2:1;
                    if(run.Shared.Out.Count<7 && ActorContexts.Actors.Any(a=>a.Data.CurKnapsack.Any(p=>p.ID==451)))
                    {
                        if(run.Shared.HeroModeEventTypes1_1.Contains(HoreModeSettings.HeroModeEventType.上锁的箱子)) side=1;
                        else if(run.Shared.HeroModeEventTypes2_1.Contains(HoreModeSettings.HeroModeEventType.上锁的箱子)) side=2;
                    }
                    rooms.出发(side);
                }
            }
            else if(Variant=="Hidden" && fight==3)
            {
                yield return Wait("guest sees socket payment",()=>pair.Store.Current!.Open!.GemOwner==pair.Local &&
                    !run.Personal(2).CurKnapsack.Any(p=>p.ID==454));
                yield return HeroTwoBattlesTest.Views(room,"socket");
            }
            yield return Wait("battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0,run.Level==5202?220:100);
            uint battleEpoch=room.Epoch;
            if(dlcAwards!=null)
            {
                var award=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[dlcAwards[fight-1]];
                Check(run.Shared.CurTaskID==award.taskID && (!room.Host || run.Shared.CurDataIndex==award.id) &&
                    HeroCombatModeGate.MatchesRoute(run.Level,run.Shared.CurTaskID,award.id,award.taskID),
                    $"DLC battle {fight} row={award.id} task={award.taskID} level={run.Level}");
            }
            var tag="route-"+fight;
            if(room.Host && run.Shared.CurData3>=0)
            {
                yield return Wait("native encounter instance",()=>run.Encounter);
                Plugin.Log.LogInfo($"S7 running event row={run.Shared.CurData3} instance={run.Encounter!.GetInstanceID()}");
            }
            yield return HeroTwoBattlesTest.Views(room,tag);
            if((Variant is "Dlc" or "ChallengeDlc" or "Challenge") && fight is 1 or 5 or 6)
            {
                // Exercise the actual guest input channel and presentation in Hero scenes.
                float Height()=>room.Host ? ActorContexts.Actors[1].Player.transform.position.y : room.World.CampViewer.y;
                var floor=Height();
                var initial=room.Host?ActorContexts.Actors[1].Player.PlayerJump.TakeoffSequence:0;
                float previous=0;
                for(int press=0;press<2;press++)
                {
                    // The guest must not start the next press while the host is sampling landing.
                    var ready=tag+"-jump-"+press+"-";
                    Mark(ready+room.Host);
                    yield return Wait("paired jump",()=>Seen(ready+!room.Host));
                    float hold=press==0?.08f:.34f;
                    var start=Time.time;
                    float rise=0;
                    while(Time.time-start<1.6f)
                    {
                        if(!room.Host) HeroCampTest.Input=new GameInput {Jump=Time.time-start<hold?1:0,MouseAim=true};
                        rise=Mathf.Max(rise,Height()-floor);
                        yield return null;
                    }
                    Plugin.Log.LogInfo($"HERO JUMP fight={fight} epoch={battleEpoch} hold={hold} floor={floor} rise={rise} end={Height()}");
                    Check(rise>previous && Mathf.Abs(Height()-floor)<.1f,"P2 jumps and lands, long press rises higher");
                    previous=rise;
                }
                if(room.Host) Check(ActorContexts.Actors[1].Player.PlayerJump.TakeoffSequence-initial==2,"P2 took off exactly twice");
                else HeroCampTest.Input=default;
            }
            if(ReleaseAudit && fight==1)
            {
                if(room.Host)
                {
                    yield return Wait("native pause eligible",()=>Player.CanOpenPause && Player.Instance.CanOpenPauseTime<0 &&
                        Player.Instance.CanOpenPausePanel() && DynamicPanel.Instance.EnterCD<=0);
                    run.Shared.重开次数=1;
                    camp.Publish();
                    Mark("release-pause-eligible");
                }
                else
                {
                    yield return Wait("host can open native pause",()=>Seen("release-pause-eligible") && run.Personal(2).重开次数==1);
                    Plugin.Instance.OpenPause();
                }
                yield return Wait("audit pause",()=>Plugin.Instance.Paused && PausePanel.Instance.gameObject.activeInHierarchy &&
                    CoopHostPauseDelayShow.ContinueOperable(PausePanel.Instance));
                var paused=PausePanel.Instance;
                Check(paused.结束按钮.activeInHierarchy && paused.ReStartTimes.enabled &&
                    paused.TipParent.GetChild(0).gameObject.activeInHierarchy &&
                    paused.背包按钮.anchoredPosition==(Vector2)paused.背包按钮勇者模式坐标 && paused.Page1Btns[3].Type==2,
                    "native pause danger tip, settlement, retry and Hero layout");
                yield return Wait("native pause artwork",()=>paused.ReStartTimes.sprite && paused.ReStartTimes.sprite.name=="A数字1" &&
                    AccessTools.FieldRefAccess<PausePanel,float>("m_HideCd")(paused)<=0f);
                Check(paused.ReStartTimes.color==Color.white,"native pause enabled retry number uses the original white tint");
                yield return HeroTwoBattlesTest.Views(room,"release-pause");
                if(room.Host)
                {
                    var panel=PausePanel.Instance;
                    var hideDelay=AccessTools.FieldRefAccess<PausePanel,float>("m_HideCd");
                    yield return Wait("native pause close eligible",()=>hideDelay(panel)<=0f);
                    // The two test windows are hidden, so the original button's focus guard
                    // rejects synthetic clicks. Use the native close path it would call.
                    panel.HidePageOne();
                }
                yield return Wait("audit resumed",()=>!Plugin.Instance.Paused && !PausePanel.Instance.gameObject.activeInHierarchy);
            }
            if((Variant=="Six" && fight<=6) || ((Variant=="Hidden" || ReleaseAudit) && fight==1))
            {
                var old=run.Encounter;
                int budget=run.Shared.BattleEventCount, row=run.Shared.CurData3;
                if(room.Host)
                {
                    run.Shared.重开次数=1;
                    run.Endgame.Retry(run);
                }
                yield return Wait("retry playable",()=>room.Epoch>battleEpoch && camp.Phase==CampPhase.Fighting &&
                    (!room.Host || run.Encounter && run.Encounter!=old) && room.World.Hud.Ready);
                if(room.Host)
                {
                    Check(!old && run.Shared.BattleEventCount==budget && run.Shared.CurData3==row && run.Shared.重开次数==0,"same event rebuilt and no extra draw "+row);
                    Plugin.Log.LogInfo($"S7 retry row={row} budget={budget} new={run.Encounter!.GetInstanceID()}");
                }
                yield return HeroTwoBattlesTest.Views(room,"retry-"+fight);
            }
            if(room.Host)
            {
                if(HeroPostBattleTest.Enabled) HeroPostBattleTest.BeforeVictory(fight);
                if(HeroPostBattleTest.WaitingEnabled) HeroPostBattleTest.PrepareWaiting(fight);
                var hazards=new System.Collections.Generic.HashSet<int>();
                var d=run.Shared;
                if(ReleaseAudit && fight==1)
                {
                    d.NotAll=true;
                    d.全都要次数=0;
                    run.Personal(2).NotAll=false;
                    run.Personal(2).全都要次数=0;
                    run.Personal(2).战后诅咒剩余次数=1;
                    run.Personal(2).战后获得诅咒概率=1f;
                    Plugin.Log.LogInfo("S8 controlled first result: P1 all, P2 post-battle curse and seven-coin hammer");
                }
                var award=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[d.CurDataIndex];
                Check(d.CurDataIndex is >=1 and <=16 || (rules & HeroRules.Dlc)!=0 && d.CurDataIndex is 20 or 21 or 22 or 27 or 28 or 29,"eligible award row");
                if((rules & HeroRules.Challenge)!=0) Check(award.challenge==1 && d.CurLevel==0,"challenge stage at original difficulty");
                Check(award.taskID==d.CurTaskID,"battle matches committed task");
                Plugin.Log.LogInfo($"S7 battle {fight} task={d.CurTaskID} level={run.Level} scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name} boss={Boss.Instance.name} event={d.CurData3} budget={d.BattleEventCount}");
                var deadline=Time.realtimeSinceStartup+200;
                float nextHit=Time.realtimeSinceStartup+3, nextScan=0, nextReport=Time.realtimeSinceStartup+12;
                while(camp.Phase==CampPhase.Fighting)
                {
                    if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("route boss "+run.Level);
                    // Reisen's defeat continues through the hotel's native dialogue before awarding victory.
                    if(run.Level==5202 && ActionManager.Instance.CurBaseAction?._rowCfgPerformances.id is >=9900128 and <=9900140 &&
                        DialogueMgr.Instance.isActiveAndEnabled && DialogueMgr.Instance.InitFinish)
                    {
                        var dialogue=DialoguePanel.Instance;
                        if(dialogue.InTheOptionsDisplay) dialogue.SelectIndex(dialogue.CurSelectIndex);
                        else DialogueMgr.Instance.Next();
                    }
                    if(Time.realtimeSinceStartup>=nextScan)
                    {
                        nextScan=Time.realtimeSinceStartup+.25f;
                        if(run.Encounter) previousEncounterObjects.Add(run.Encounter!);
                        foreach(var effect in run.EncounterEffects) previousEncounterObjects.Add(effect);
                        if(run.Level is 5005 or 5105)
                            foreach(var robot in UnityEngine.Object.FindObjectsByType<Robot4>(FindObjectsSortMode.None))
                                if(robot.CanHit && robot.HP>0) robot.Hit(robot.HP+100,sound:false);
                        foreach(var hazard in GameObject.FindGameObjectsWithTag("秒杀"))
                            if(hazard.GetComponents<Collider2D>().Any(c=>c.isActiveAndEnabled) && hazards.Add(hazard.GetInstanceID()))
                                Plugin.Log.LogInfo($"S7 natural hazard {run.Level} {hazard.name} frame={Time.frameCount}");
                    }
                    var boss=Boss.Instance;
                    if(boss && Time.realtimeSinceStartup>=nextReport)
                    {
                        nextReport=Time.realtimeSinceStartup+20;
                        Plugin.Log.LogInfo($"S7 stage progress level={run.Level} stage={boss.CurrentStageIndex} active={boss.InCombat} inv={boss.Invincible}/{boss.InvincibleStage} hp={boss.CurHP} clock={Time.timeScale} duration={boss.CurrentDurationTime}");
                    }
                    if(boss && boss.InCombat && !boss.Invincible && !boss.InvincibleStage && boss.CurHP>0 && Time.timeScale>0 &&
                        RouteHitReady(nextHit))
                    {
                        Plugin.Log.LogInfo($"S7 hit {fight} stage={boss.CurrentStageIndex} hp={boss.CurHP}");
                        nextHit=Time.realtimeSinceStartup+2;
                        // Sample the native non-perfect title as well as the perfect title.
                        if(ReleaseAudit && fight==6) Player.AllStageNoHit=0;
                        boss.Hit(boss.CurHP*3+100,0,999,false,type:DamageType.None);
                    }
                    yield return null;
                }
                Plugin.Log.LogInfo($"S7 hazards level={run.Level} tagged={hazards.Count}");
            }
            yield return Wait("native result",()=>camp.Phase==CampPhase.Rewards || pair.Store.Current!.Final!=null,220);
            if(camp.Phase!=CampPhase.Rewards)
            {
                yield return Wait("native final",()=>JieSuan_Final.m_Instance && JieSuan_Final.Instance.gameObject.activeInHierarchy && JieSuan_Final.Instance.GetComponent<CanvasGroup>().alpha>.95f);
                var final=pair.Store.Current!.Final!;
                int endRow=Variant is "Hidden" or "HiddenEnd"?16:Variant is "Extra" or "ExtraEnd"?15:(rules & HeroRules.Challenge)!=0?14:7;
                Check(final.Reason=="victory" && final.Basis.Level==endRow && final.Basis.Scores.All(s=>s.History.Length==fight &&
                    s.History.Last().Level==endRow),"native final route and both personal histories");
                Check(pair.Store.Current.Players.All(player=>player.Clears==(endRow==16?1:0)),"native hidden clear belongs to both finishers only on row 16");
                Plugin.Log.LogInfo($"S7 terminal row={endRow} fights={fight} hiddenClears={string.Join(",",pair.Store.Current.Players.Select(player=>player.Clears))}");
                if(!room.Host) Check(UIMgr.Instance.DefeatMask.gameObject.activeInHierarchy && UIMgr.Instance.DefeatMask.color==Color.black,
                    "guest victory uses native black backdrop");
                yield return HeroTwoBattlesTest.Views(room,"route-final");
                yield return ConfirmFinal();
                yield return Wait("route room",()=>CoopSession.Hero==null && !CoopSession.Starting);
                Mark("done"+room.Host);
                yield return Wait("both route exits",()=>Seen("done"+!room.Host));
                if(ReleaseAudit)
                {
                    yield return Wait("visible room",()=>MainMenuPanel.Instance.gameObject.activeInHierarchy &&
                        (!UIMgr.Instance.SceneMask.gameObject.activeInHierarchy || UIMgr.Instance.SceneMask.color.a<=.01f));
                    yield return HeroTwoBattlesTest.Views(room,"release-room");
                    if(room.Host) Plugin.Instance.LeaveRoom();
                    yield return Wait("leave room",()=>NetworkSession.Instance==null && !Plugin.Instance.LeavingRoom &&
                        MainMenuPanel.Instance.gameObject.activeInHierarchy);
                    Check(saves.Save2.CurIndex==1 && saves.CurSave1Data.Coin==73,"save restored after leaving room");
                }
                Plugin.Log.LogInfo($"HERO CAMP PASS Route fights={fight} head={pair.Store.Head}");Application.Quit();yield break;
            }
            yield return Wait("committed victory",()=>pair.Store.Current!.Open?.Phase=="reward");
            Check(pair.Store.Current!.Open!.Scores.All(s=>s.History.Length==fight),"both victory histories "+fight);
            if(dlcAwards!=null)
                Check(pair.Store.Current.Open.Scores.All(s=>s.History.Last().Level==dlcAwards[fight-1]),
                    $"DLC victory {fight} committed to both players row={dlcAwards[fight-1]}");
            var offer=pair.Store.Current.Open.Rewards![pair.Store.Index(pair.Local)];
            var summary=JieSuan_Temp.Instance;
            yield return Wait("native breakdown ready",()=>summary.gameObject.activeInHierarchy && !summary.CantOprate);
            Check(summary.Coins.Select(t=>int.Parse(t.text)).SequenceEqual(offer.Breakdown),"native reward rows "+fight);
            if(HeroPostBattleTest.WaitingEnabled)
            {
                yield return HeroPostBattleTest.VerifyWaiting(room,run,fight);
                if(fight==3) yield break;
                continue;
            }
            int retriesBefore=run.Shared.重开次数;
            if(fight==1 || offer.Breakdown.Last()>0) yield return HeroTwoBattlesTest.Views(room,"summary-"+fight);
            summary.Close(1);
            if(offer.Items.Length>0)
            {
                var award=AwardPanel1.Instance;
                yield return Wait("native items ready",()=>
                {
                    foreach(var tc in UnityEngine.Object.FindObjectsByType<TC>(FindObjectsSortMode.None))
                        if(tc.CloseBtn==null || tc.CloseBtn.gameObject.activeInHierarchy) tc.CloseInternal(1);
                        else tc.PageDownOrUpInternal(1);
                    return award.gameObject.activeInHierarchy && !award.CantOprate && PersonalBonusChoice.ArtReady(award) && !DynamicPanel.Instance.ExistTC;
                });
                if(fight==1) yield return HeroTwoBattlesTest.Views(room,"offers-"+fight);
                var key=Array.IndexOf(offer.Items,451);
                if(HeroPostBattleTest.Enabled)
                {
                    if(!room.Host && fight==1) award.All();
                    else if(room.Host && fight==3) award.Take(0);
                    else award.Sell();
                }
                else if(ReleaseAudit && fight==1)
                {
                    Check(award.AllButtom.activeInHierarchy==room.Host && offer.HasAll==room.Host,"all button only for its owner");
                    if(room.Host) award.All(); else award.Sell();
                    yield return HeroPostBattleTest.DrainChoices(room,run,sellExtras:true);
                    var modal=DynamicPanel.Instance;
                    yield return Wait("personal curse",()=>modal.Alert.activeInHierarchy && modal.Alert.transform.localScale.x>=.99f);
                    yield return HeroTwoBattlesTest.Views(room,"release-curse");
                    var committed=pair.Store.Current!.Open!.Rewards![pair.Store.Index(pair.Local)];
                    Check(committed.Notices[0].Text==56353025 && committed.Choice==(room.Host?BattleReward.TakeAll:-1),"durable personal curse and choice");
                    modal.AlertYesBtn.onClick.Invoke();
                    if(!room.Host)
                    {
                        yield return Wait("personal hammer",()=>modal.TipFrameGo.activeInHierarchy && modal.TipFrameCloseCD<0);
                        Check(committed.Notices.Length==2 && committed.Notices[1].Text==30011,"hammer to P2 only");
                        Mark("release-hammer");
                        yield return HeroTwoBattlesTest.Views(room,"release-hammer");
                        AccessTools.Method(typeof(DynamicPanel),"CloseTipFrame").Invoke(modal,null);
                    }
                    else
                    {
                        var unlocked=pair.Store.Current!.Players[pair.Owner(1)].Unlocked;
                        Check(committed.Notices.Length==1 && run.Shared.全都要次数==0 && offer.Items.All(unlocked.Contains),
                            "all items and one use on P1");
                        yield return Wait("guest hammer showing",()=>Seen("release-hammer"));
                        yield return HeroTwoBattlesTest.Views(room,"release-hammer");
                    }
                }
                else yield return SubmitRouteReward(room,run,key);
            }
            if(HeroPostBattleTest.Enabled) yield return HeroPostBattleTest.Verify(room,run,fight,offer,retriesBefore);
        }
    }
}
