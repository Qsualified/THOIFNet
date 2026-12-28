#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

// Use the native first-grant path and the real battle actors. Paired sets swap
// personal effects between the two slots without changing the shared heat.
internal static class HeroEffectMatrixTest
{
    internal static bool Active => Enabled && Plugin.Isolated && Plugin.LoopbackTest && CoopSession.Host &&
        Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP") == "EndRetry" &&
        Environment.GetEnvironmentVariable("THOIFNET_EFFECT_MATRIX") == "1";

    private static readonly AccessTools.FieldRef<BuffContainer,Dictionary<int,List<BaseBuff>>> activeBuffs =
        AccessTools.FieldRefAccess<BuffContainer,Dictionary<int,List<BaseBuff>>>("_buffDict");
    private static readonly AccessTools.FieldRef<Player,BuffContainer> playerBuffs =
        AccessTools.FieldRefAccess<Player,BuffContainer>("_buffContainer");
    private static readonly Dictionary<string,Func<PlayerData,float>> values = new()
    {
        ["诅咒回合减一概率"] = d => d.诅咒回合减一概率,
        ["餐车额外奖励"] = d => d.餐车额外奖励,
        ["刨冰机不扣血概率"] = d => d.刨冰机不扣血概率,
        ["信箱概率出更高稀有"] = d => d.信箱概率出更高稀有,
        ["结算金币倍率"] = d => d.MultiplyingPower,
        ["放弃物品奖励倍率"] = d => d.放弃物品奖励倍率,
        ["最低折扣权重系数"] = d => d.最低折扣权重系数,
        ["遭遇的的金币奖励倍率"] = d => d.遭遇的的金币奖励倍率,
        ["战后等级换代币"] = d => d.战后等级换代币比例,
        ["通道回收倍率"] = d => d.通道回收倍率
    };
    private static readonly List<(int Owner,RowCfgAromaTherapy Row,string Key,float Before,float Other)> aromas = new();
    private static readonly List<(int Owner,int Id,int Unique,int Max)> curses = new();
    private static int heat;
    private static int set;
    private static int[] heatProps = Array.Empty<int>();
    private static float[] applied = Array.Empty<float>();

    private static void Record(string stage,object data) =>
        Plugin.Log.LogInfo("HERO MATRIX "+stage+" "+JsonConvert.SerializeObject(data));

    private static IEnumerable<int> Permanent(int item)
    {
        var row = BaseSingleTon<ConfigManager>.Instance.cfgProps[item];
        var ids = row.effect1 is {Count: >0} ? row.effect1 : row.effect;
        if (ids == null || row.type == 1) yield break;
        foreach (var id in ids)
            if (BaseSingleTon<ConfigManager>.Instance.cfgBuff[id].duration == 0) yield return id;
    }

    // HeroCamp.Commit runs after both native InitHeroMode calls have cleared
    // the bags, but before LevelSelected.AAA executes the owners' grants.
    internal static void Prepare(HeroRun run)
    {
        set = int.Parse(Environment.GetEnvironmentVariable("THOIFNET_EFFECT_SET") ?? "0");
        Check(set >= 0 && ActorContexts.HasPlayerPair && run.Shared.Out.Count == 0,"effect matrix first departure");
        var cfg = BaseSingleTon<ConfigManager>.Instance;
        var catalog = cfg.cfgAromaTherapy.AllConfigs.OrderBy(row => row.id).ToArray();
        var contracts = 契约界面.Instance.契约配置.Select(c => c.对应道具).Distinct().OrderBy(id => id).ToArray();
        var penalties = HoreModeSettings.Instance.诅咒道具ID数组.OrderBy(c => c.ID).ToArray();
        var hots = cfg.cfgHot.AllConfigs.OrderBy(h => h.id).ToArray();
        Record("CATALOG",new { set, aroma = catalog.Select(a => a.id), contracts,
            curses = penalties.Select(c => c.ID), heat = hots.Select(h => h.id) });
        if (Environment.GetEnvironmentVariable("THOIFNET_EFFECT_CATALOG") == "1")
        {
            CheckCatalog(contracts,penalties.Select(p => p.ID).ToArray(),catalog,hots);
        }

        var heatRows = hots.Where(h => h.effect?.Contains("添加热度效果道具") == true).ToArray();
        var choices = catalog.Select(a => (Row:a,Key:values.Keys.FirstOrDefault(k => a.effect?.Contains(k) == true)))
            .Where(a => a.Key != null).GroupBy(a => a.Key).Select(g => g.First()).ToArray();
        var passive = penalties.Where(c => Permanent(c.ID).Any()).OrderBy(c =>
            !string.IsNullOrEmpty(cfg.cfgProps[c.ID].getEffect)).ToArray();
        Check(contracts.Contains(348),"native contract 348 available");
        var plan = new HeroScenarioTest.EffectSet(set, heatRows.Length, passive.Length, choices.Length);
        var selected = heatRows[plan.HeatIndex];
        heat = selected.id;
        run.Shared.CurHots = new List<RowCfgHot> { selected };
        int contractOwner = plan.ContractOwner;
        var penalty = passive[plan.CurseIndex];
        float probability = DataMgr.Instance.战斗事件出现概率;
        foreach (var actor in ActorContexts.Actors)
        using (actor.Enter())
        {
            bool contract = actor.Id == contractOwner;
            var item = Player.AddItem(contract ? 348 : penalty.ID,autoEquip:true,maxTimes:contract ? 2 : penalty.MaxTimes);
            actor.Data.Zuzhou.Add(item);
            curses.Add((actor.Id,item.ID,item.UniqueID,item.MaxTimes));
            Check(actor.Data.CurKnapsack.Contains(item) && !run.Personal(3-actor.Id).CurKnapsack.Any(p => p.ID == item.ID),
                "only the intended player received item "+item.ID);
        }
        Check(DataMgr.Instance.战斗事件出现概率 == probability+999,"one world contract source");
        CheckExhaustedPools(ActorContexts.Actors[1]);

        for (int i = 0; i < plan.Count; i++)
        {
            var (owner, slot, index) = plan.Aroma(i);
            var choice = choices[index];
            var data = run.Personal(owner);
            string key = choice.Key!;
            data.当前已锁香薰槽位.Add(slot);
            data.当前已锁香薰.Add(choice.Row);
            aromas.Add((owner,choice.Row,key,values[key](data),values[key](run.Personal(3-owner))));
        }
        Record("SELECTED",new { set, heat, contractOwner, contract = 348, curse = penalty.ID,
            aromas = aromas.Select(a => new { a.Owner, a.Row.id, a.Key }) });
    }

    private static Delegate[] Listeners()
    {
        var events = BaseSingleTon<EventManager>.Instance;
        var handlers = (Dictionary<EventId,Action<object[]>>)AccessTools.Field(typeof(EventManager),"_eventDict").GetValue(events);
        return handlers.Values.Where(handler => handler != null).SelectMany(handler => handler.GetInvocationList()).ToArray();
    }

    // Synchronous only. A fresh data slot and container prevent one item's
    // effects, reward or unique-ID allocation from becoming the next input.
    private static void InTemporarySlot(CoopActor actor,Action<PlayerData,BuffContainer> exercise)
    {
        using var scope = actor.Enter();
        var saves = BaseSingleTon<SaveManager>.Instance;
        var slot = saves.CurSave1Data;
        var original = slot.Data;
        var ids = saves.CurSave3Data;
        var rng = UnityEngine.Random.state;
        var before = Listeners();
        var timerField = AccessTools.Field(typeof(TimeManager),"m_Timer");
        var nativeTimer = TimeManager.Timer;
        var timer = new PETimer();
        var container = new BuffContainer();
        var live = playerBuffs(actor.Player);
        var copy = UnityEngine.Object.Instantiate(original);
        try
        {
            // AA325 schedules a level clamp against the currently bound slot.
            // Dispatch its one-frame work here, never on the live game timer.
            timerField.SetValue(null,timer);
            saves.CurSave3Data = new Save3Data { m_UniqueIDIndex = ids.m_UniqueIDIndex };
            slot.Data = actor.Data = Player.Data = copy;
            copy.CurKnapsack = new List<Prop>();
            copy.Zuzhou = new List<Prop>();
            copy.HotProp = new List<int>();
            copy.诅咒回合减一概率 = 0;
            playerBuffs(actor.Player) = container;
            container.Attach(actor.Player);
            try
            {
                exercise(copy,container);
                timer.Update();
                timer.Update();
            }
            finally { container.Dettach(); }
            var after = Listeners();
            if (activeBuffs(container).Count != 0 || before.Length != after.Length || after.Except(before).Any())
                throw new InvalidOperationException("Catalog left a buff or listener in P"+actor.Id);
        }
        finally
        {
            timerField.SetValue(null,nativeTimer);
            playerBuffs(actor.Player) = live;
            slot.Data = actor.Data = Player.Data = original;
            saves.CurSave3Data = ids;
            UnityEngine.Random.state = rng;
            UnityEngine.Object.Destroy(copy);
        }
    }

    private static bool CanMount(int id)
    {
        var cfg = BaseSingleTon<ConfigManager>.Instance.cfgBuff[id];
        string key = cfg.buffEffect.Trim('【','】').Split('，',',')[0];
        return cfg.duration == 0 && (key == "触发" || DataMgr.PropertyIdDic.TryGetValue(key,out int field) && field >= 100);
    }

    private static BaseBuff Mount(BuffContainer container,CoopActor actor,int id,Prop? prop)
    {
        if (!CanMount(id)) throw new InvalidOperationException("Expected a permanent property or trigger for "+id);
        int unique = container.TryAddBuff(id,actor.Player,prop);
        var entry = activeBuffs(container)[id].Single(b => b.UniqueId == unique);
        if (!ReferenceEquals(entry.Owner,actor.Player) || !ReferenceEquals(entry.Prop,prop))
            throw new InvalidOperationException("Catalog effect owner mismatch "+id);
        return entry;
    }

    private static void CheckCatalog(int[] contracts,int[] penalties,RowCfgAromaTherapy[] catalog,RowCfgHot[] hots)
    {
        Check(!Boss.Instance && !ZZZMgr.Instance && !LLMgr.Instance &&
            contracts.SequenceEqual(Enumerable.Range(340,12)) && penalties.SequenceEqual(Enumerable.Range(320,9)),
            "isolated catalog before combat with all contracts and curses");
        var cfg = BaseSingleTon<ConfigManager>.Instance;
        var grants = new List<int>();
        int mounted = 0;
        foreach (int id in contracts.Concat(penalties))
        {
            var actor = ActorContexts.Actors[(id+set%2)%2];
            var other = ActorContexts.Actors[2-actor.Id].Data;
            var peerItems = other.CurKnapsack.ToArray();
            var peerCurses = other.Zuzhou.ToArray();
            InTemporarySlot(actor,(d,container) =>
            {
                var item = Player.AddItem(id,autoEquip:false,maxTimes:2);
                d.Zuzhou.Add(item);
                if (item.Times != 0 || !ReferenceEquals(d.CurKnapsack.Single(p => p.ID == id),item))
                    throw new InvalidOperationException("Invalid initial item "+id);
                var attacks = Permanent(id).Select(buff => Mount(container,actor,buff,item)).ToArray();
                mounted += attacks.Length;
                var counter = attacks.Single(b => cfg.cfgBuff[b.BuffId].buffEffect.Contains("击败Boss时"));
                var trigger = (BuffEffectTrigger)AccessTools.Field(typeof(BaseBuff),"BuffEffect").GetValue(counter);
                // Invoke just this item's native counter twice. A global victory
                // event would also affect the live room and unrelated items.
                trigger.OnTrigger(actor.Player);
                if (item.Times != 1 || !d.CurKnapsack.Contains(item) || !d.Zuzhou.Contains(item))
                    throw new InvalidOperationException("Premature item expiry "+id);
                trigger.OnTrigger(actor.Player);
                if (item.Times != 2 || d.CurKnapsack.Contains(item) || d.Zuzhou.Contains(item) ||
                    HeroEventItemRemoval.Consume(id))
                    throw new InvalidOperationException("Missing or duplicate item expiry "+id);
                int reward = id is >= 340 and <= 350 ? id+180 : -1;
                if (d.CurKnapsack.Count != (reward < 0 ? 0 : 1) || reward >= 0 && d.CurKnapsack[0].ID != reward)
                    throw new InvalidOperationException("Incorrect contract payout "+id);
                if (reward >= 0) grants.Add(reward);
            });
            if (!other.CurKnapsack.SequenceEqual(peerItems) || !other.Zuzhou.SequenceEqual(peerCurses))
                throw new InvalidOperationException("Cross-owner inventory change "+id);
        }
        Record("CATALOG_ITEMS",new { contracts, penalties, mounted, grants, directTriggersPerItem = 2,
            checkedDuplicateRemoval = true, detachedListeners = true });
        CheckCatalogGrants(catalog,hots);
        Plugin.Log.LogInfo("HERO MATRIX CATALOG PASS");
    }

    // AA158's type-2 draw retries capped items without a bound. Keep the
    // native draw but restrict both attempts to unused, passive items.
    private static (PlayerData Data,HashSet<int> Eligible)? aromaDraw;

    private static void LimitAromaDraw(bool shop,ref List<int> conflictID)
    {
        if (aromaDraw is not {} draw || !shop || !ReferenceEquals(draw.Data,Player.Data)) return;
        conflictID = (conflictID ?? new List<int>()).ToList();
        foreach (var row in BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs)
            if (!draw.Eligible.Contains(row.id) || DataMgr.GetItemCount(row.itemID) > 0)
                conflictID.Add(row.id);
    }

    private static void DrawAromaItems(PlayerData data,PlayerData peer,string script)
    {
        var cfg = BaseSingleTon<ConfigManager>.Instance;
        var passive = new HashSet<int>(cfg.cfgProps.AllConfigs.Where(p => p.id >= 100 &&
            p.id != 454 && p.id != 457 && string.IsNullOrEmpty(p.getEffect)).Select(p => p.id));
        var eligible = new HashSet<int>(cfg.cfgShopItem.AllConfigs.Where(r => r.type == 2 &&
            r.itemID == r.id && r.maxCount >= 0 && passive.Contains(r.id)).Select(r => r.id));
        if (eligible.Count < 2 || !ReferenceEquals(data,Player.Data) || data.CurKnapsack.Count != 0)
            throw new InvalidOperationException("Aroma 18 needs an empty temporary bag and two safe items");
        var level = LevelSelected.Instance;
        var priorStart = level.StartStep;
        var priorItems = peer.CurKnapsack.ToArray();
        var priorUnlock = peer.Unlock.ToArray();
        data.OldItems = new List<int>();
        data.Unlock = data.Unlock.ToList();
        var draw = AccessTools.Method(typeof(AwardPanel1),nameof(AwardPanel1.GetItems),
            new[]{typeof(List<int>),typeof(bool),typeof(List<int>),typeof(List<float>),typeof(List<int>)});
        var filter = AccessTools.Method(typeof(HeroEffectMatrixTest),nameof(LimitAromaDraw));
        var hooks = new Harmony("org.dongfang.thoifnet.test.aromadraw");
        try
        {
            hooks.Patch(draw,prefix:new HarmonyMethod(filter));
            aromaDraw = (data,eligible);
            level.StartStep = true;
            ToolFun.ExecuteEvents(script);
        }
        finally
        {
            aromaDraw = null;
            level.StartStep = priorStart;
            hooks.Unpatch(draw,filter);
        }
        var ids = data.CurKnapsack.Select(p => p.ID).ToArray();
        if (ids.Length != 2 || ids[0] == ids[1] || !ids.All(eligible.Contains) ||
            !ids.All(data.Unlock.Contains) || !peer.CurKnapsack.SequenceEqual(priorItems) ||
            !peer.Unlock.SequenceEqual(priorUnlock))
            throw new InvalidOperationException("Aroma 18 expected two isolated item draws");
        VerifyItemDrawLimit(data,ids[0]);
        Record("CATALOG_AROMA_DRAW",new { id = 18, filteredPool = true, ids });
    }

    private static void VerifyItemDrawLimit(PlayerData data,int id)
    {
        if (!CoopSession.HeroHooksActive) throw new InvalidOperationException("Expected cooperative reward draw");
        var shop=BaseSingleTon<ConfigManager>.Instance.cfgShopItem;
        var excluded=shop.AllConfigs.Where(row=>row.id!=id).Select(row=>row.id).ToList();
        data.CurKnapsack=new List<Prop>();
        data.OldItems=new List<int>();
        var panel=AwardPanel1.Instance;
        var offer=panel.GetItems(new List<int>{2,0,0},true,null,null,excluded);
        if (offer.Count!=1 || offer[0].id!=id)
            throw new InvalidOperationException("One eligible item must survive a two-item draw");
        int cap=shop[id].maxCount==0 ? 99 : shop[id].maxCount;
        if (cap is <1 or >1000) throw new InvalidOperationException("Invalid item limit "+cap);
        for(int i=0;i<cap;i++) data.CurKnapsack.Add(new Prop(id,-2-i));
        var full=panel.GetItems(new List<int>{1,0,0},true,null,null,excluded);
        if (full.Count!=0) throw new InvalidOperationException("Capped reward was drawn again");
        Record("CATALOG_POOL_LIMIT",new { id, requested=2, offered=offer.Count, cap, afterCap=full.Count });
    }

    private static void CheckCatalogGrants(RowCfgAromaTherapy[] catalog, RowCfgHot[] hots)
    {
        Record("CATALOG_HEAT_CONFIG",hots.Select(h => new { h.id, h.effect }));
        var modifiers = new Dictionary<string,(Func<PlayerData,List<string>> Terms,Func<float> Value)>
        {
            ["奖励界面稀有倍率"] = (d => d.PP1, () => DataMgr.Instance.奖励界面稀有倍率),
            ["奖励界面罕见倍率"] = (d => d.PP2, () => DataMgr.Instance.奖励界面罕见倍率),
            ["商店界面稀有倍率"] = (d => d.PP3, () => DataMgr.Instance.商店界面稀有倍率),
            ["商店界面罕见倍率"] = (d => d.PP4, () => DataMgr.Instance.商店界面罕见倍率),
            ["打折概率倍率"] = (d => d.PP5, () => DataMgr.Instance.打折概率倍率),
            ["餐车三血倍率"] = (d => d.PP6, () => DataMgr.Instance.餐车三血倍率),
            ["餐车二血倍率"] = (d => d.PP7, () => DataMgr.Instance.餐车二血倍率),
            ["谢谢惠顾倍率"] = (d => d.PP8, () => DataMgr.Instance.谢谢惠顾倍率),
            ["兑换卷倍率"] = (d => d.PP9, () => DataMgr.Instance.兑换卷倍率),
            ["随机物品倍率"] = (d => d.PP10, () => DataMgr.Instance.随机物品倍率),
            ["信箱筒稀有倍率"] = (d => d.PP11, () => DataMgr.Instance.信箱筒稀有倍率),
            ["信箱筒罕见倍率"] = (d => d.PP12, () => DataMgr.Instance.信箱筒罕见倍率),
            ["战斗事件出现概率"] = (d => d.PP16, () => DataMgr.Instance.战斗事件出现概率)
        };
        // Only synchronous, owner-local event handlers. Report unrecognized
        // scripts instead of running queues or starting UI in a temporary slot.
        var fields = new Dictionary<string,Func<PlayerData,float>>(values)
        {
            ["局内代币"] = d => d.CoinInner,
            ["打折概率"] = d => d.Discount,
            ["商店刷新次数"] = d => d.RefreshTime,
            ["勇者模式血量"] = d => d.HeroHp,
            ["全都要次数"] = d => d.全都要次数,
            ["随机三张符卡次数加1"] = d => d.随机三张符卡次数加1,
            ["战前等级不低于3"] = d => d.战前等级不低于3,
            ["战后奖励开关"] = d => d.战后奖励开关,
            ["商人开关"] = d => d.商人开关,
            ["不出现商人概率"] = d => d.不出现商人概率,
            ["特殊事件开关"] = d => d.特殊事件开关,
            ["战斗特殊事件开关"] = d => d.战斗特殊事件开关,
            ["倒计时结束疮痍"] = d => d.倒计时结束疮痍,
            ["热度诅咒"] = d => d.战后获得诅咒概率,
            ["局内商店价格倍率"] = d => d.局内商店价格倍率,
            ["局内代币获取倍率"] = d => d.局内代币获取倍率,
            ["勇者模式禁疗"] = d => d.勇者模式禁疗,
            ["勇者模式等级上限"] = d => d.勇者模式等级上限,
            ["勇者模式等级上限1"] = d => d.勇者模式等级上限1,
            ["勇者模式血量上限"] = d => d.勇者模式血量上限,
            ["符卡使用次数"] = d => d.OtherTimes,
            ["条目数"] = d => d.ExtraItemCount,
            ["不消耗符卡概率"] = d => d.不消耗符卡概率,
            ["复活次数"] = d => d.重开次数
        };
        var mismatched=new List<string>();
        void RunRows(string stage,IEnumerable<(int Id,string Script,int[] Buffs)> rows)
        {
            var passed = new List<int>();
            var empty = new List<int>();
            var skipped = new List<object>();
            var mounted = new List<int>();
            foreach (var row in rows)
            {
                var entries = (row.Script ?? "").Split('。').Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim().Trim('【','】').Split('，',',')).ToArray();
                if (entries.Length == 0 && row.Buffs.Length == 0) { empty.Add(row.Id); continue; }
                bool aroma = stage == "CATALOG_AROMAS";
                bool draw = aroma && row.Id == 18 && entries.Length == 2 &&
                    entries.All(e => e.Length == 3 && e[0] == "随机获得道具" && e[1] == "道具" && e[2] == "1");
                if (!draw && entries.Any(e => !(e.Length == 2 && (e[0] == "添加热度效果道具" || fields.ContainsKey(e[0]))) &&
                    !(e.Length == 3 && e[1] == "+" && modifiers.ContainsKey(e[0]))))
                {
                    skipped.Add(new { row.Id, row.Script });
                    continue;
                }
                var props = entries.Where(e => e[0] == "添加热度效果道具").Select(e => int.Parse(e[1])).ToArray();
                var ids = row.Buffs.Concat(props.Where(p => p >= 100).SelectMany(Permanent)).ToArray();
                if (!ids.All(CanMount)) { skipped.Add(new { row.Id, ids }); continue; }
                var actor = ActorContexts.Actors[(row.Id+set%2)%2];
                var other = ActorContexts.Actors[2-actor.Id].Data;
                InTemporarySlot(actor,(data,container) =>
                {
                    if (aroma && row.Id == 13)
                    {
                        // The native HP setter also updates the live player in a battle.
                        data.Out = new();
                        data.勇者模式禁疗 = 0;
                        data.m_HeroHp = data.勇者模式血量上限 - 3;
                    }
                    if (aroma && row.Id == 2)
                    {
                        if (!CoopSession.HeroHooksActive) throw new InvalidOperationException("Wallet display not isolated");
                        data.局内代币获取倍率 = 1;
                    }
                    int priorTotal = data.CoinTotal;
                    var changes = entries.Where(e => modifiers.ContainsKey(e[0])).Select(e =>
                    {
                        var key = e[0];
                        var field = modifiers[key];
                        var terms = field.Terms(data).ToList();
                        terms.Add(e[2]);
                        return (key,field,terms,peerTerms:field.Terms(other).ToArray());
                    }).ToArray();
                    var initial=fields.ToDictionary(v=>v.Key,v=>v.Value(data));
                    var expected = new Dictionary<string,float>();
                    var peer = fields.ToDictionary(v => v.Key,v => v.Value(other));
                    var priorHot = other.HotProp.ToArray();
                    foreach (var e in entries.Where(e => fields.ContainsKey(e[0])))
                    {
                        if (!expected.TryGetValue(e[0],out float old)) old = fields[e[0]](data);
                        // EventTemplate converts its double through the native four-place decimal parser.
                        expected[e[0]] = (float)ToolFun.ChangeType<float>(ToolFun.Calc(old,e[1]));
                    }
                    if (draw) DrawAromaItems(data,other,row.Script!);
                    else if (entries.Length > 0) ToolFun.ExecuteEvents(row.Script);
                    if (aroma && row.Id == 2 && (data.CoinTotal != priorTotal + 100 || data.CoinInner1 != data.CoinInner))
                        throw new InvalidOperationException("Aroma 2 wallet total or display mismatch");
                    foreach (var (key,field,terms,peerTerms) in changes)
                    {
                        float target = DataMgr.CalcTool(key == "战斗事件出现概率" ? 0f : 1f,terms);
                        if (!field.Terms(data).SequenceEqual(terms) || !field.Terms(other).SequenceEqual(peerTerms) ||
                            !Mathf.Approximately(field.Value(),target))
                            throw new InvalidOperationException("Aroma "+row.Id+" modifier mismatch "+key);
                    }
                    foreach (int id in ids) Mount(container,actor,id,null);
                    if (aroma && row.Id == 3 || !aroma && row.Id is 4 or 8)
                        Record("CATALOG_DECIMALS",new { stage, row.Id, expected,
                            actual=expected.Keys.ToDictionary(key=>key,key=>fields[key](data)) });
                    if (!data.HotProp.SequenceEqual(props) || !other.HotProp.SequenceEqual(priorHot) ||
                        expected.Any(e => !Mathf.Approximately(fields[e.Key](data),e.Value)) ||
                        peer.Any(e => !Mathf.Approximately(fields[e.Key](other),e.Value)))
                    {
                        var scalarChanges=expected.Select(e=>new { key=e.Key, before=initial[e.Key], expected=e.Value, actual=fields[e.Key](data) });
                        var peerChanges=peer.Where(e=>!Mathf.Approximately(fields[e.Key](other),e.Value))
                            .Select(e=>new { key=e.Key, before=e.Value, after=fields[e.Key](other) });
                        Record("CATALOG_DIFFERENCE",new { stage, row.Id, row.Script, actor=actor.Id, scalarChanges, peerChanges,
                            hot=data.HotProp, expectedHot=props, other=other.HotProp, priorHot,
                            bound=ReferenceEquals(data,BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data) });
                        mismatched.Add(stage+" "+row.Id);
                    }
                });
                mounted.AddRange(ids);
                if (!mismatched.Contains(stage+" "+row.Id)) passed.Add(row.Id);
            }
            Record(stage,new { passed, empty, skipped, mounted });
            if (mismatched.Count == 0 && !HeroScenarioTest.CatalogComplete(stage == "CATALOG_HEAT",
                rows.Select(row => row.Id), passed, empty, skipped.Count))
                throw new InvalidOperationException("Incomplete or duplicate effect catalog records: " + stage);
        }
        RunRows("CATALOG_AROMAS",catalog.Select(a => (a.id,a.effect,a.buff?.ToArray() ?? Array.Empty<int>())));
        RunRows("CATALOG_HEAT",hots.Select(h => (h.id,h.effect,Array.Empty<int>())));
        if (mismatched.Count>0)
            throw new InvalidOperationException("Catalog grant mismatch "+string.Join(", ",mismatched));
    }

    private static void CheckExhaustedPools(CoopActor actor)
    {
        using var scope = actor.Enter();
        var d = actor.Data;
        var bag = d.CurKnapsack;
        var owned = d.Zuzhou;
        var curseIds = HoreModeSettings.Instance.诅咒道具ID数组.Select(c => c.ID).Distinct().ToArray();
        var medicines = new[] {429,430,449,442};
        try
        {
            d.CurKnapsack = bag.ToList();
            d.Zuzhou = owned.ToList();
            int marker = -2;
            foreach (int id in curseIds)
                if (!d.CurKnapsack.Any(p => p.ID == id)) d.CurKnapsack.Add(new Prop(id,marker--));
            var full = d.CurKnapsack.ToArray();
            var notices = new List<BattleNotice>();
            AccessTools.Method(typeof(HeroBattleRewards),"AddCurse").Invoke(null,new object[]{notices,56353025});
            Check(curseIds.Length > 0 && notices.Count == 0 && d.CurKnapsack.SequenceEqual(full) && d.Zuzhou.SequenceEqual(owned),
                "exhausted personal curse pool gives no duplicate item or notice");

            // Never call the native AA158 rejection loop with a full inventory.
            // Exercise the patched entry guard and its last available slot.
            var prefix = AccessTools.Method(typeof(PersonalBonusDraw),"Prefix");
            bool CanRoll() => (bool)prefix.Invoke(null,new object[]{new object[]{"随机获得道具","药品"}})!;
            var shop = BaseSingleTon<ConfigManager>.Instance.cfgShopItem;
            Prop? last = null;
            foreach (int id in medicines)
            {
                int missing = shop[id].maxCount - DataMgr.GetItemCount(id);
                if (missing > 100000) throw new InvalidOperationException("Unbounded medicine fixture "+id);
                for (int i=0;i<missing;i++)
                {
                    last = new Prop(id,marker--);
                    d.CurKnapsack.Add(last);
                }
            }
            if (last == null) throw new InvalidOperationException("No medicine slot to refill");
            Check(!CanRoll(),"all capped medicines prevent the native random draw");
            d.CurKnapsack.Remove(last);
            Check(DataMgr.GetItemCount(last.ID)+1 == shop[last.ID].maxCount && CanRoll(),"last medicine slot permits a draw");
            Record("CONTROLLED_POOLS",new { actor.Id, exhaustedCurses = curseIds.Length, medicines, unlocked = last.ID });
        }
        finally
        {
            d.CurKnapsack = bag;
            d.Zuzhou = owned;
        }
    }

    internal static void Verify(HeroRun run,string stage)
    {
        var now = aromas.Select(a => values[a.Key](run.Personal(a.Owner))).ToArray();
        if (stage == "battle")
        {
            applied = now;
            heatProps = run.Shared.HotProp.ToArray();
        }
        Check(heatProps.Length > 0 && now.Length > 0 && now.SequenceEqual(applied),"personal effects persisted "+stage);
        for (int i=0;i<aromas.Count;i++)
        {
            var a = aromas[i];
            Check(!Mathf.Approximately(now[i],a.Before) &&
                Mathf.Approximately(values[a.Key](run.Personal(3-a.Owner)),a.Other),
                "aroma "+a.Row.id+" applies only to P"+a.Owner+" "+stage);
        }
        foreach (var c in curses)
        {
            var actor = ActorContexts.Actors.Single(a => a.Id == c.Owner);
            using var scope = actor.Enter();
            var d = actor.Data;
            var item = d.Zuzhou.Single(p => p.ID == c.Id);
            Check(item.UniqueID == c.Unique && item.MaxTimes == c.Max &&
                d.CurKnapsack.Count(p => p.ID == c.Id) == 1 && d.CurKnapsack.Any(p => ReferenceEquals(p,item)) &&
                !run.Personal(3-c.Owner).CurKnapsack.Any(p => p.ID == c.Id),"personal curse binding P"+c.Owner+" "+stage);
            Check(d.CurHots.Count == 1 && d.CurHots[0].id == heat && d.HotProp.SequenceEqual(heatProps),
                "shared heat granted once per player P"+c.Owner+" "+stage);
            var buffs = activeBuffs(actor.Player.BuffContainer).Values.SelectMany(list => list).ToArray();
            var owned = Permanent(c.Id).ToArray();
            var hot = heatProps.Where(id => id >= 100).SelectMany(Permanent).ToArray();
            Check(owned.All(id => buffs.Any(b => b.BuffId == id && ReferenceEquals(b.Prop,item) && ReferenceEquals(b.Owner,actor.Player))) &&
                hot.All(id => buffs.Any(b => b.BuffId == id && ReferenceEquals(b.Owner,actor.Player))),
                "native buff owners P"+c.Owner+" "+stage);
            Record(stage,new { set, actor.Id, c.Unique, item = c.Id, owned, heat, heatProps, hot,
                aromas = aromas.Where(a => a.Owner == c.Owner).Select(a => new { a.Row.id, a.Before, after = values[a.Key](d) }) });
        }
        if (stage == "battle") CheckArea();
        CheckTimedOverlap(stage);
        if (stage == "retry") Plugin.Log.LogInfo("HERO MATRIX PASS set="+set);
    }

    // The native timer broadcasts only a numeric ID. Force the two independent
    // player slots to collide, without modifying either save counter or config.
    private const int TimedId = int.MaxValue-1209;
    private const int SharedUniqueId = int.MaxValue-209;
    private sealed class TimedProbe : CommonBuff
    {
        internal TimedProbe(Player player,string property,float seconds) : base(new RowCfgBuff
        {
            id = TimedId, duration = seconds, buffEffect = "【"+property+"，+0】"
        },player)
        {
            UniqueId = SharedUniqueId;
        }

        // Keep CommonBuff.OnAdd and its real scaled timer. A test-only status
        // must not contribute a modifier when BuffContainer recalculates stats.
        public override void OnCalc(IBuffOwner owner,ref BuffData buffData) { }
    }

    private static void CheckTimedOverlap(string stage)
    {
        var players = ActorContexts.Actors;
        BaseBuff? Find(CoopActor actor) => activeBuffs(actor.Player.BuffContainer).Values
            .SelectMany(list => list).SingleOrDefault(b => b.UniqueId == SharedUniqueId);
        var first = players[0];
        var second = players[1];
        if (stage == "battle")
        {
            var property = DataMgr.PropertyIdDic.First(p => p.Value >= 100 && DataMgr.PropertyDic.ContainsKey(p.Key)).Key;
            Check(players.All(a => Find(a) == null && !a.Player.BuffContainer.BuffDictContainsKey(TimedId)),
                "controlled timed effect IDs available");
            foreach (var actor in players)
            using (actor.Enter())
            {
                // The native constructor leaves durations at or above 900
                // unscaled. Remove P1's marker explicitly after P2 revives.
                var probe = new TimedProbe(actor.Player,property,actor.Id == 1 ? 900f : .2f);
                actor.Player.BuffContainer.TryAddBuff(probe);
                Check(ReferenceEquals(Find(actor),probe),"controlled same-ID timer entered P"+actor.Id);
            }
        }
        if (stage == "revived")
        {
            var survivor = Find(first);
            Check(Find(second) == null && survivor is TimedProbe && ReferenceEquals(survivor.Owner,first.Player),
                "P2 expiry during knockdown preserved P1 same-ID timer");
            using (first.Enter()) first.Player.BuffContainer.TryRemoveBuff(survivor!);
        }
        if (stage != "battle")
            Check(Find(first) == null && Find(second) == null,"controlled timers cleared "+stage);
        Record("CONTROLLED_TIMERS",new { stage, id = TimedId, uniqueId = SharedUniqueId,
            p1Seconds = 900, p2BaseSeconds = .2f, removedP1ByHand = stage == "revived" });
    }

    // Drive the patched native contact callbacks directly on the live player
    // cores. Keep the lifetime entirely within one frame and one isolated run.
    private static void CheckArea()
    {
        var players = ActorContexts.Actors;
        var cores = players.Select(a => a.Root.GetComponentsInChildren<CircleCollider2D>(true)
            .Single(c => c.CompareTag("PlayerCore"))).ToArray();
        Check(cores.Select((c,i) => c.isActiveAndEnabled && ActorContexts.Resolve(c) == players[i]).All(ok => ok),
            "active area contact cores belong to their owners");
        var zone = new GameObject("THOIFNet isolated area contact");
        try
        {
            var tool = zone.AddComponent<BuffTool1>();
            const int buff = 40;
            tool.BuffID.Add(buff);
            int Count(int i) => activeBuffs(players[i].Player.BuffContainer).TryGetValue(buff,out var list) ? list.Count : 0;
            int first = Count(0), second = Count(1);
            var enter = AccessTools.Method(typeof(BuffTool1),"OnTriggerEnter2D");
            var exit = AccessTools.Method(typeof(BuffTool1),"OnTriggerExit2D");
            enter.Invoke(tool,new object[]{cores[1]});
            enter.Invoke(tool,new object[]{cores[1]});
            Check(Count(0) == first && Count(1) == second+1,"duplicate area enter affects only P2 once");
            enter.Invoke(tool,new object[]{cores[0]});
            Check(Count(0) == first+1 && Count(1) == second+1,"both area contacts active");
            exit.Invoke(tool,new object[]{cores[1]});
            Check(Count(0) == first+1 && Count(1) == second,"P2 exit preserves P1 area effect");
            zone.SetActive(false);
            Check(Count(0) == first && Count(1) == second,"disabled zone removed all remaining contacts");
            Record("AREA",new { buff, duplicateEnter = true, overlap = true, independentExit = true, disabled = true });
        }
        finally { UnityEngine.Object.Destroy(zone); }
    }
}
#endif
