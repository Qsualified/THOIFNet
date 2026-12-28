using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Xml.Serialization;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

// A native slot selection traverses the outer lists and may rewrite the current
// objects. Keep the entire graph together, including settings and statistics.
internal sealed class HeroSaveBindings
{
    private readonly Save1 one;
    private readonly Save2 two;
    private readonly Save3 three;
    private readonly Save4 four;
    internal readonly Save1Data Slot;
    private readonly Save2Data current2;
    internal readonly Save3Data Current3;
    internal readonly Save4Data Current4;
    private readonly SettingData settings;
    private readonly StatisticsMgr statistics;
    private readonly int old;

    internal HeroSaveBindings(SaveManager sm)
    {
        one = sm.Save1; two = sm.Save2; three = sm.Save3; four = sm.Save4;
        Slot = sm.CurSave1Data; current2 = sm.CurSave2Data;
        Current3 = sm.CurSave3Data; Current4 = sm.CurSave4Data;
        settings = sm.SettingData; old = sm.OldIndex;
        statistics = GameManager.StatisticsMgr;
    }

    internal void Bind(SaveManager sm)
    {
        sm.Save1 = one; sm.Save2 = two; sm.Save3 = three; sm.Save4 = four;
        sm.CurSave1Data = Slot; sm.CurSave2Data = current2;
        sm.CurSave3Data = Current3; sm.CurSave4Data = Current4;
        sm.SettingData = settings; sm.OldIndex = old;
        GameManager.StatisticsMgr = statistics;
    }

    internal static SettingData CopySettings(SettingData source)
    {
        var copy = Copy(source);
        if (ReferenceEquals(source.Current, source.Default)) copy.Current = copy.Default;
        if (source.m_Dic != null) copy.m_Dic = new Dictionary<string,string>(source.m_Dic);
        return copy;
    }

    private static T Copy<T>(T value)
    {
        var serializer = new XmlSerializer(typeof(T));
        using var buffer = new MemoryStream();
        serializer.Serialize(buffer, value);
        buffer.Position = 0;
        return (T)serializer.Deserialize(buffer);
    }

    internal HeroSaveBindings CampCopy(SaveManager sm)
    {
        var slot = Copy(Slot);
        var data = ScriptableObject.CreateInstance<PlayerData>();
        foreach (var field in typeof(PlayerData).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            field.SetValue(data, field.GetValue(slot.Data));
        slot.Data = data;
        foreach (var entry in Slot.Dic) slot.Dic[entry.Key] = entry.Value;
        foreach (var entry in Slot.Dic1) slot.Dic1[entry.Key] = entry.Value;
        foreach (var entry in Slot.TempDic) slot.TempDic[entry.Key] = entry.Value;
        slot.TaskStateDic = new Dictionary<int,Save1Data.KV>(Slot.TaskStateDic);
        var second = Copy(current2);
        var third = Copy(Current3);
        var fourth = Copy(Current4);
        foreach (var entry in current2.Dic) second.Dic[entry.Key] = entry.Value;
        foreach (var entry in Current3.Dic) third.Dic[entry.Key] = entry.Value;
        foreach (var entry in Current4.Dic) fourth.Dic[entry.Key] = entry.Value;
        var setting = CopySettings(settings);
        sm.Save1 = new Save1 { Save1Datas = { slot } };
        sm.Save2 = new Save2 { Save2Datas = { second }, SettingData = setting, CurIndex = two.CurIndex, Old = two.Old };
        sm.Save3 = new Save3 { Save3Datas = { third } };
        sm.Save4 = new Save4 { Save4Datas = { fourth } };
        sm.CurSave1Data = slot; sm.CurSave2Data = second; sm.CurSave3Data = third; sm.CurSave4Data = fourth;
        sm.SettingData = setting; sm.OldIndex = old;
        GameManager.StatisticsMgr = second.StatisticsMgr;
        return new HeroSaveBindings(sm);
    }

    internal string Fingerprint()
    {
        using var buffer = new MemoryStream();
        // The native XML omits the live dictionary caches.
        foreach (var slot in one.Save1Datas)
            Append(new object[] { slot.Dic, slot.Dic1, slot.TempDic, slot.TaskStateDic });
        foreach (var slot in two.Save2Datas) Append(slot.Dic);
        foreach (var slot in three.Save3Datas) Append(slot.Dic);
        foreach (var slot in four.Save4Datas) Append(slot.Dic);
        Append(new { old, settings.m_Dic, statistics });
        new XmlSerializer(typeof(Save1)).Serialize(buffer, one);
        new XmlSerializer(typeof(Save2)).Serialize(buffer, two);
        new XmlSerializer(typeof(Save3)).Serialize(buffer, three);
        new XmlSerializer(typeof(Save4)).Serialize(buffer, four);
        using var sha = SHA256.Create();
        buffer.Position = 0;
        return BitConverter.ToString(sha.ComputeHash(buffer)).Replace("-", "");

        void Append(object value)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value));
            buffer.Write(bytes, 0, bytes.Length);
            buffer.WriteByte(0);
        }
    }

    internal (object Statistics,List<Prop> Props,List<Prop> Spells,Prop[] Gear) References()
    {
        var data = Slot.Data;
        return (current2.StatisticsMgr, data.CurEquipPropsHero, data.CurEquipSpellCardsHero,
            data.CurEquipPropsHero.Concat(data.CurEquipSpellCardsHero).ToArray());
    }
}

internal sealed class HeroRun
{
    private readonly SaveManager sm = BaseSingleTon<SaveManager>.Instance;
    private readonly HeroSaveBindings original;
    private readonly PlayerData originalPlayer = Player.Data;
    private readonly PlayerData originalPanel = FuKaDaoJuPanel.m_Instance ? FuKaDaoJuPanel.m_Instance.Data : null!;
    private readonly bool firstHero = Player.FirstHero, firstMode = Player.m_FirstHeroMode;
    private readonly int qTimes = BaseSingleTon<BattleManager>.Instance.QTimes;
    private readonly int eTimes = BaseSingleTon<BattleManager>.Instance.ETimes;
    private readonly bool liftActive = HeroModePerformance.P, liftPerformance = HeroModePerformance.Performance;
    private readonly bool heroTip = BaseMonoSingleTon<GameManager>.Instance.HeroTip;
    private readonly int firstCamp = BaseMonoSingleTon<GameManager>.Instance.FirstCampsite;
    private readonly int returnMode = HoreModeSettings.Instance.勇者模式返回;
    private readonly HeroSaveBindings[] owners = new HeroSaveBindings[2];
    private HeroSaveBindings[]? campCopies;
    private HeroSaveBindings? stashed;
    private (string Sha,PlayerData Player,object Statistics,List<Prop> Props,List<Prop> Spells,Prop[] Gear,
        (int Inner,int InnerSaved,int Total,int Outer,int OuterSaved) Coins)[]? beforeBoss;
    private PlayerData stashedPlayer = null!, stashedPanel = null!;
    private (int Task,List<int> Levels,int Level,int Group,int Stage,int Index,RowCfgPracticeMode Practice,
        int Q,int E,int Camp,bool Tip,bool First,bool FirstMode,int Return,int Random,int Merchant,bool Skip,int Step) campState;
    internal int CampMerchant => campState.Merchant;
    internal bool RestoringCamp;
    internal string CampMusic = "";
    internal uint Scene;
    internal readonly HeroBattleRewards Rewards = new HeroBattleRewards();
    internal readonly HeroEndgame Endgame = new HeroEndgame();
    internal readonly HeroTrade Trade = new HeroTrade();
    internal readonly HeroFixedView FixedView = new();
    internal readonly HeroCamp Camp = new HeroCamp();
    internal readonly HeroFirstGrantBarrier FirstGrants = new();
    internal readonly HeroPairBoundary PairBoundary = new();
    internal readonly HeroBattleFacts?[] BattleFacts = new HeroBattleFacts?[2];
    internal HeroTeaching SentTeaching;
    internal readonly System.Collections.Generic.HashSet<string> SentPopups=new();
    internal string GemOwner="";
    internal GameObject? Encounter;
    internal uint EncounterEpoch;
    internal readonly System.Collections.Generic.List<GameObject> EncounterEffects=new();
    internal int Level = -1;
    internal RowCfgLevel Row => BaseSingleTon<ConfigManager>.Instance.cfgLevel[Level];
    // In 5202 the opening performance spawns the native Reisen prefab.
    internal string BossKey => Level==5202 ? "铃仙" : Row.bossId;
    internal string BossPath => Level==5202 ? "Assets/AddressableAssets/Mix/Boss/9/铃仙.prefab" : DataMgr.AssetPathDic[Row.bossId];
    internal bool Leaving;
    internal bool Suspended { get; set; }
    internal bool CampEntered;
    internal System.Threading.Tasks.Task CampWork=System.Threading.Tasks.Task.CompletedTask;
    internal PlayerData Shared => owners[0].Slot.Data;

    private readonly System.Collections.Generic.List<PlayerData> created = new System.Collections.Generic.List<PlayerData>();
    internal HeroRun() => original = new HeroSaveBindings(sm);

    internal void Initialize(GameManager gm)
    {
        var index = sm.Save2.CurIndex == 4 ? sm.Save2.Old : sm.Save2.CurIndex;
        // 1.0.96 leaves the menu at -1 before any slot is selected. Only the
        // private co-op graph needs a valid return slot. Restore the original graph on exit.
        if (index == -1) index = 0;
        var previous = sm.OldIndex;
        var settings = sm.SettingData;
        // Initialize the guest owner first. Leave the host's graph bound for
        // native world progression and for the first camp preload.
        for (var i = 1; i >= 0; --i)
        {
            var copy = HeroSaveBindings.CopySettings(settings);
            sm.Save1 = new Save1(); sm.Save2 = new Save2 { SettingData = copy, CurIndex = index };
            sm.Save3 = new Save3(); sm.Save4 = new Save4(); sm.SettingData = copy;
            sm.CurSave1Data = null!; sm.CurSave2Data = null!; sm.CurSave3Data = null!; sm.CurSave4Data = null!;
            sm.OldIndex = previous;
            sm.SetCurSaveData(index);
            created.Add(sm.CurSave1Data.Data);
            Player.Data = sm.CurSave1Data.Data;
            gm.HeroModeSetting(-1, false);
            if (sm.CurSave1Data.Data != created[created.Count - 1]) created.Add(sm.CurSave1Data.Data);
            owners[i] = new HeroSaveBindings(sm);
#if THOIFNET_TEST
            if (HeroLifecycleTest.FailAfterOwner) throw new InvalidOperationException("Injected hero owner initialization failure");
#endif
        }
        if (FuKaDaoJuPanel.m_Instance) FuKaDaoJuPanel.m_Instance.Data = Shared;
    }

    internal bool PrepareBattleFacts()
    {
        if (CoopSession.HeroInFlow!=this || Leaving || Plugin.Instance.LeavingRoom) return false;
        // Check both owners before any settlement side effects. A remote owner needs submitted facts.
        for (int i=0; i<BattleFacts.Length; i++)
        {
            if (i<ActorContexts.Actors.Count)
            {
                var actor=ActorContexts.Actors[i];
                if (actor.Id==i+1 && actor.CanSample) continue;
            }
            else if (i==1 && BattleFacts[i]!=null) continue;
            Plugin.Log.LogError($"HERO settlement missing player or battle facts for P{i+1}");
            Plugin.Instance.LeaveRoom();
            return false;
        }
        for (int i=0; i<BattleFacts.Length; i++)
        {
            if (BattleFacts[i]!=null) continue;
            var actor=ActorContexts.Actors[i];
            using (actor.Enter())
                BattleFacts[i]=new HeroBattleFacts {
                    HitTimes=Player.HitTimes, AllStageNoHit=Player.AllStageNoHit,
                    AllStageNoKill=Player.AllStageNoKill, HeroPropAward=actor.HeroPropAward,
                    UsedDreamDiary=actor.UsedDreamDiary, DelItemID=Player.DelItemID.ToArray()
                };
        }
        return true;
    }

    internal PlayerData Personal(int owner) => owners[owner - 1].Slot.Data;

    // The guest movement actor temporarily borrows the native singletons.
    // A trade page can own the P2 slot while the surrounding world still uses P1.
    internal HeroSaveBindings BoundSave => sm.CurSave1Data == owners[0].Slot ? owners[0] :
        sm.CurSave1Data == owners[1].Slot ? owners[1] : new HeroSaveBindings(sm);

    internal HeroSaveBindings CopyGuestCampSave()
    {
        var previous = BoundSave;
        try { return owners[1].CampCopy(sm); }
        finally { previous.Bind(sm); }
    }
    internal ref int OwnerUniqueIdIndex(int owner) => ref owners[owner - 1].Current3.m_UniqueIDIndex;
    private static bool CampPerformance(string key) =>
        key.StartsWith("勇者模式演出",StringComparison.Ordinal) || key=="解锁香薰演出";

    internal HeroCampProgress CampProgress() => new HeroCampProgress {
        Performances=owners[0].Current4.Dic.Where(entry=>CampPerformance(entry.Key)).ToDictionary(entry=>entry.Key,entry=>entry.Value),
        IntermissionTcs=owners[0].Current3.IntermissionTcs.ToArray(),
        OldPatchIds=owners[0].Current3.OldPatchIds.ToArray(),
        CurCantRepeatPatchIDs=owners[0].Current3.CurCantRepeatPatchIDs.ToArray()
    };

    internal bool CampProgressChanged(HeroCampProgress saved)
    {
        var owner=owners[0];
        int count=0;
        foreach(var entry in owner.Current4.Dic)
        {
            if(!CampPerformance(entry.Key)) continue;
            if(!saved.Performances.TryGetValue(entry.Key,out var value) || value!=entry.Value) return true;
            count++;
        }
        return count!=saved.Performances.Count || !SameProgress(owner.Current3.IntermissionTcs,saved.IntermissionTcs) ||
            !SameProgress(owner.Current3.OldPatchIds,saved.OldPatchIds) ||
            !SameProgress(owner.Current3.CurCantRepeatPatchIDs,saved.CurCantRepeatPatchIDs);
    }

    private static bool SameProgress<T>(List<T> current,T[] saved)
    {
        if(current.Count!=saved.Length) return false;
        for(int i=0;i<saved.Length;i++)
            if(!EqualityComparer<T>.Default.Equals(current[i],saved[i])) return false;
        return true;
    }

    internal void RestoreCampProgress(HeroCampProgress progress)
    {
        foreach(var owner in owners)
        {
            foreach(var key in owner.Current4.Dic.Keys.Where(key=>CampPerformance(key) && !progress.Performances.ContainsKey(key)).ToArray())
                owner.Current4.Dic.Remove(key);
            foreach(var entry in progress.Performances) owner.Current4.Dic[entry.Key]=entry.Value;
            owner.Current3.IntermissionTcs=progress.IntermissionTcs.ToList();
            owner.Current3.OldPatchIds=progress.OldPatchIds.ToList();
            owner.Current3.CurCantRepeatPatchIDs=progress.CurCantRepeatPatchIDs.ToList();
        }
    }
    internal void Bind(int owner)
    {
        var bindings = (campCopies ?? owners)[owner - 1];
        bindings.Bind(sm);
        Player.Data = bindings.Slot.Data;
    }

    internal PlayerData CampPersonal(int owner) => (campCopies ?? owners)[owner - 1].Slot.Data;

    internal void Suspend()
    {
        Camp.HideHints();
        Suspended = true;
        Time.timeScale = 0;
    }

    internal void Resume()
    {
        // The return to camp bypasses BattleManager.OnInit, which normally consumes Skip.
        // Keep the expedition's intro-skip flag from selecting performance 0 on the first floor.
        var battle = BaseSingleTon<BattleManager>.Instance;
        battle.Skip = campState.Skip;
        battle.Step = campState.Step;
        Camp.ResumeCamp();
        Suspended = false;
        Time.timeScale = 1;
        GameInput.RefreshMovement();
    }

    internal void StashBindings()
    {
        stashed = new HeroSaveBindings(sm);
        stashedPlayer = Player.Data;
        stashedPanel = FuKaDaoJuPanel.m_Instance ? FuKaDaoJuPanel.m_Instance.Data : null!;
        beforeBoss = owners.Select(owner => {
            var refs = owner.References();
            var data = owner.Slot.Data;
            return (owner.Fingerprint(), data, refs.Statistics, refs.Props, refs.Spells, refs.Gear,
                (data.CoinInner,data.CoinInner1,data.CoinTotal,data.CoinOut,data.CoinOut1));
        }).ToArray();
        var gm = BaseMonoSingleTon<GameManager>.Instance;
        var battle = BaseSingleTon<BattleManager>.Instance;
        CampMusic = BaseSingleTon<Rabi.IntermissionManager>.Instance.CurTrainBGMName;
        Camp.StashLift();
        campState = (gm.CurTaskId, gm.CurTaskLevels, gm.CurLevelIndex, gm.CurPracticeGroupIndex, gm.CurPracticeStageIndex,
            gm.CurIndex, gm.Cur, battle.QTimes, battle.ETimes, gm.FirstCampsite, gm.HeroTip, Player.FirstHero,
            Player.m_FirstHeroMode, HoreModeSettings.Instance.勇者模式返回, gm.PatchRandom, Shared.商人开关,battle.Skip,battle.Step);
    }

    internal void CheckBindings()
    {
#if THOIFNET_TEST
        if (RestoringCamp && HeroExpeditionTest.BossReturnFault=="bindings")
            throw new InvalidOperationException("WP1 injected CheckBindings failure");
#endif
        for (var i=0; i<owners.Length; i++)
        {
            var before = beforeBoss![i];
            var data = owners[i].Slot.Data;
            var refs = owners[i].References();
            var sha = owners[i].Fingerprint();
            if (sha != before.Sha || !ReferenceEquals(data,before.Player) ||
                before.Coins != (data.CoinInner,data.CoinInner1,data.CoinTotal,data.CoinOut,data.CoinOut1) ||
                !ReferenceEquals(refs.Statistics, before.Statistics) ||
                !ReferenceEquals(refs.Props, before.Props) || !ReferenceEquals(refs.Spells, before.Spells) ||
                !refs.Gear.SequenceEqual(before.Gear))
                throw new InvalidOperationException($"Hero expedition changed P{i+1} save bindings: {before.Sha} -> {sha}");
            Plugin.Log.LogInfo($"Hero expedition P{i+1} SHA256 {sha}");
        }
    }

    internal void RestoreBindings()
    {
        stashed!.Bind(sm);
        Player.Data = stashedPlayer;
        if (FuKaDaoJuPanel.m_Instance) FuKaDaoJuPanel.m_Instance.Data = stashedPanel;
    }

    internal void BindCampCopy()
    {
        campCopies = new[] { owners[0].CampCopy(sm), owners[1].CampCopy(sm) };
        Bind(1);
        var gm = BaseMonoSingleTon<GameManager>.Instance;
        var battle = BaseSingleTon<BattleManager>.Instance;
        gm.HeroMode = true; gm.BossMake = gm.PracticeMode = gm.Challenge = false;
        CoopSession.TaskId(gm) = campState.Task; gm.CurTaskLevels = campState.Levels; gm.CurLevelIndex = campState.Level;
        gm.CurPracticeGroupIndex = campState.Group; gm.CurPracticeStageIndex = campState.Stage;
        gm.CurIndex = campState.Index; gm.Cur = campState.Practice; gm.FirstCampsite = campState.Camp; gm.HeroTip = campState.Tip;
        gm.PatchRandom = campState.Random;
        battle.QTimes = campState.Q; battle.ETimes = campState.E;
        Player.FirstHero = campState.First; Player.m_FirstHeroMode = campState.FirstMode;
        HoreModeSettings.Instance.勇者模式返回 = campState.Return;
    }

    internal void ReleaseCampCopy()
    {
        if (campCopies == null) return;
        foreach (var copy in campCopies) UnityEngine.Object.Destroy(copy.Slot.Data);
        campCopies = null;
        foreach (var actor in ActorContexts.Actors) actor.Data = Personal(actor.Id);
    }

    internal void Restore()
    {
        HeroDualCombatBridge.Reset();
        FirstGrants.Reset();
        PairBoundary.Reset();
        BattleFacts[0] = BattleFacts[1] = null;
        Rewards.Close();
        Camp.HideHints();
        FixedView.Clear();
        Camp.CloseIntro();
        HeroModePerformance.P = liftActive; HeroModePerformance.Performance = liftPerformance;
        original.Bind(sm);
        BaseSingleTon<BattleManager>.Instance.QTimes = qTimes;
        BaseSingleTon<BattleManager>.Instance.ETimes = eTimes;
        Player.Data = originalPlayer;
        if (FuKaDaoJuPanel.m_Instance) FuKaDaoJuPanel.m_Instance.Data = originalPanel;
        Player.FirstHero = firstHero; Player.m_FirstHeroMode = firstMode;
        BaseMonoSingleTon<GameManager>.Instance.FirstCampsite = firstCamp;
        BaseMonoSingleTon<GameManager>.Instance.HeroTip = heroTip;
        HoreModeSettings.Instance.勇者模式返回 = returnMode;
        foreach (var data in created) UnityEngine.Object.Destroy(data);
    }

    internal static void StopTracking()
    {
        if(CoopSession.HeroInFlow is HeroRun run)
        {
            foreach(var effect in run.EncounterEffects)
                if(effect) {effect.SetActive(false);UnityEngine.Object.Destroy(effect);}
            run.EncounterEffects.Clear();
            if(run.Encounter)
            {
                run.Encounter!.SetActive(false);
                UnityEngine.Object.Destroy(run.Encounter);
                run.Encounter=null;
            }
        }
        foreach (var ai in UnityEngine.Object.FindObjectsByType<PatrolMoveAI>(FindObjectsSortMode.None))
        {
            ai.gameObject.SetActive(false);
            // CreateTip instantiates these encounter roots directly (no pool).
            // Again rebuilds in the same scene, so unload cannot reclaim them.
            foreach (var encounter in HoreModeSettings.Instance.Data3s)
                if (encounter.EventPrefab && ai.gameObject.name == encounter.EventPrefab.name + "(Clone)")
                {
                    UnityEngine.Object.Destroy(ai.gameObject);
                    break;
                }
        }
    }
}

[HarmonyPatch(typeof(HoreModeSettings), nameof(HoreModeSettings.GetMusic))]
internal static class RestoredCampMusic
{
    private static bool Prefix(ref string __result)
    {
        if (CoopSession.Hero is not {RestoringCamp:true} run) return true;
        __result = run.CampMusic;
        return false;
    }
}

// Only the host's jointly opened native selection may start the departure.
[HarmonyPatch(typeof(LevelSelected), nameof(LevelSelected.Depart), new Type[] { })]
internal static class HeroCampDeparture
{
    private static bool Prefix()
    {
        return !CoopSession.HeroHooksActive || CoopSession.Host && CoopSession.RequireHeroFlow().Camp.Selecting;
    }
}

// Native camp preload ordinarily reloads Save4.xml from disk.
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.LoadPlayerData))]
internal static class HeroLoadGuard
{
    private static bool Prefix() => !CoopSession.HeroHooksActive && !CoopSession.Active;
}

// The native chasing-spirit encounter contains a vacant scale target. BanLing
// builds parallel scale/transform lists at Start and indexes both on each fade.
[HarmonyPatch]
internal static class HeroChasingSpiritScaleTargets
{
    private static readonly ConditionalWeakTable<BanLing,Action> pending=new();

    [HarmonyPrefix, HarmonyPatch(typeof(BanLing),"Start")]
    private static bool PrepareTargets(BanLing __instance)
    {
        if(!CoopSession.Active) return true;
        // Start reads the boss root and both trail colours before it registers
        // for BossDes. A spirit can reach Start after its boss is retired.
        if(!__instance || !Boss.Instance || !__instance.Trail || __instance.Items==null) return false;
        __instance.Items.RemoveAll(item=>!item);
        __instance.Systems??=new List<ParticleSystem>();
        __instance.Systems.RemoveAll(system=>!system);
        return true;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BanLing),"Start")]
    private static void Started(BanLing __instance,bool __runOriginal)
    {
        if(!pending.TryGetValue(__instance,out var fade)) return;
        pending.Remove(__instance);
        if(__runOriginal && CoopSession.Active && __instance && __instance.isActiveAndEnabled) fade();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BanLing),nameof(BanLing.Show))]
    private static bool Show(BanLing __instance,GameObject ___m_Parent,List<Vector3> ___m_OldScale) =>
        Ready(__instance,___m_Parent,___m_OldScale,true);

    [HarmonyPrefix, HarmonyPatch(typeof(BanLing),nameof(BanLing.Hide))]
    private static bool Hide(BanLing __instance,GameObject ___m_Parent,List<Vector3> ___m_OldScale) =>
        Ready(__instance,___m_Parent,___m_OldScale,false);

    private static bool Ready(BanLing spirit,GameObject parent,List<Vector3> scales,bool show)
    {
        if(!CoopSession.Active) return true;
        if(!spirit || !spirit.Trail || spirit.Items==null) return false;
        // Youmu.StageBefore can create and show a replacement in one frame.
        // Only the latest request matters until Start records the original scales.
        if(ReferenceEquals(parent,null))
        {
            pending.Remove(spirit);
            pending.Add(spirit,show ? spirit.Show : spirit.Hide);
            return false;
        }
        if(scales.Count!=spirit.Items.Count) return false;
        for(int i=spirit.Items.Count-1;i>=0;i--)
        {
            if(spirit.Items[i]) continue;
            spirit.Items.RemoveAt(i);
            scales.RemoveAt(i);
        }
        spirit.Systems.RemoveAll(system=>!system);
        return true;
    }
}

// EventMgr can dispatch these between the old spirit's destruction and
// StageBefore creating the next one. Only the visual part is optional.
[HarmonyPatch]
internal static class YoumuSpiritEvents
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(BossPerformance_Youmu),"ShowBanLingEvent");
        yield return AccessTools.Method(typeof(BossPerformance_Youmu),"HideBanLingEvent");
    }

    private static bool Prefix(BossPerformance_Youmu __instance) => !CoopSession.Active ||
        __instance && __instance.BanLingGo && __instance.BanLingGo.TryGetComponent<BanLing>(out _);
}

[HarmonyPatch(typeof(BossPerformance_Youmu),nameof(BossPerformance_Youmu.BattleAfter))]
internal static class YoumuSpiritExit
{
    private static readonly Func<BossPerformanceBase,System.Collections.IEnumerator> baseExit=
        AccessTools.MethodDelegate<Func<BossPerformanceBase,System.Collections.IEnumerator>>(
            AccessTools.Method(typeof(BossPerformanceBase),nameof(BossPerformanceBase.BattleAfter)),virtualCall:false);

    [HarmonyPriority(Priority.Last)]
    private static bool Prefix(BossPerformance_Youmu __instance,bool __runOriginal,ref System.Collections.IEnumerator __result)
    {
        if(!__runOriginal || !CoopSession.Active || __instance.BanLingGo) return true;
        __result=baseExit(__instance);
        return false;
    }
}

// Again broadcasts BossDes while Youmu's old spirit can still be active.
// Its trail and scale targets are destroyed before Hide's first tween update.
[HarmonyPatch(typeof(BanLing), "BossDes")]
internal static class HeroRetiredSpiritFade
{
    private static bool Prefix(BanLing __instance) => !CoopSession.HeroHooksActive ||
        __instance && __instance.isActiveAndEnabled && __instance.Trail &&
        CoopSession.HeroInFlow?.Camp.Phase != CampPhase.Retrying;
}

// Show restores the trail on a 250 ms timer. Both fades also use untargeted
// colour tweens that can still run after a hide, a retry or a destroyed trail.
[HarmonyPatch]
internal static class HeroSpiritTrail
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
        AccessTools.GetDeclaredMethods(typeof(BanLing)).Where(method =>
            method.Name.StartsWith("<Show>b__",StringComparison.Ordinal) ||
            method.Name.StartsWith("<Hide>b__",StringComparison.Ordinal));

    private static bool Prefix(BanLing __instance,System.Reflection.MethodBase __originalMethod) =>
        !CoopSession.Active || __instance && __instance.isActiveAndEnabled && __instance.Trail &&
        __instance.IsHide==__originalMethod.Name.StartsWith("<Hide>b__",StringComparison.Ordinal);
}

// Again clears native targets before the hidden boss dialogue and rebuilds
// them after it. Leave nonempty stacks to the native target resolver.
[HarmonyPatch(typeof(Emitter), "Update")]
internal static class HeroRetryEmitterTarget
{
    private static bool Prefix(Emitter __instance) =>
        CoopSession.HeroInFlow?.Camp.Phase!=CampPhase.Retrying || !__instance.朝向目标方向 ||
        TargetBuffer.TargetTransStack.TryGetValue(__instance.目标枚举,out var targets) && targets is { Count:>0 };
}

[HarmonyPatch(typeof(BattleManager), "Again")]
internal static class HeroRetryCleanup
{
    private static void Prefix()
    {
        if (CoopSession.HeroInFlow is HeroRun run)
        {
            run.Scene++;
            if (run.Camp.Phase == CampPhase.Retrying && HeroDualCombatBridge.DualActive &&
                ActorContexts.Actors.Count == 1)
            {
                CoopSession.StopActors();
                ActorContexts.Reset();
                return;
            }
            if(run.Camp.Phase==CampPhase.Retrying && ActorContexts.Actors.Count==2)
            {
                CoopSession.StopBeforeNativeClear();
            }
            else HeroRun.StopTracking();
        }
    }
}

// Guests load the same native scene. Spawning actors, NPCs and their shared
// interactions belongs to the host.
[HarmonyPatch(typeof(Rabi.IntermissionManager), nameof(Rabi.IntermissionManager.OnPreload))]
internal static class HeroGuestPreload
{
    private static bool Prefix(Rabi.IntermissionManager __instance,ref System.Threading.Tasks.Task __result)
    {
        if (CoopSession.Host || (CoopSession.CampScene ?? CoopSession.HeroInFlow) is not HeroRun run) return true;
        // A disconnect may dispose the transport while the native scene is still loading.
        __result = System.Threading.Tasks.Task.CompletedTask;
        if (NetworkSession.Instance is not { } room ||
            !run.RestoringCamp && (run.Leaving || Plugin.Instance.LeavingRoom || !room.Connected)) return false;
        if (run.Level==-1) __result=room.World.PrewarmCamp();
        if(CampCompass.FirstCamp(run)) __result=CampCompass.Create(__instance,run,__result);
        return false;
    }
}

// OnEnter and the loading panel can finish before native camp patching has
// finished spawning NPCs and binding their interaction HUD.
[HarmonyPatch]
internal static class HeroCampLoading
{
    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Rabi.IntermissionManager),nameof(Rabi.IntermissionManager.OnPreload));
        yield return AccessTools.Method(typeof(Rabi.InteractPatchManager),nameof(Rabi.InteractPatchManager.UpdatePatch));
    }
    private static void Postfix(System.Threading.Tasks.Task __result)
    {
        if(CoopSession.CampScene is HeroRun run && (CoopSession.Host || run.RestoringCamp))
        {
            run.CampWork=HeroCampWork.Append(run.CampWork,__result);
#if THOIFNET_TEST
            if (run.RestoringCamp && HeroExpeditionTest.BossReturnFault=="load")
                run.CampWork=HeroCampWork.Append(run.CampWork,System.Threading.Tasks.Task.FromException(
                    new IOException("WP1 injected asynchronous camp load failure")));
#endif
        }
    }
}

[HarmonyPatch(typeof(Rabi.IntermissionManager), nameof(Rabi.IntermissionManager.OnEnter))]
internal static class HeroCampEntry
{
    private static bool Prefix()
    {
        if (CoopSession.CampScene is not HeroRun run) return true;
        run.CampEntered = true;
        if (CoopSession.Host) return true;
        if (run.RestoringCamp) return false;
        CoopSession.Starting = false;
        if (run.Leaving || Plugin.Instance.LeavingRoom || NetworkSession.Instance is not { Connected:true } room)
            return false;
        MainMenuPanel.Instance.gameObject.SetActive(false);
        room.SceneReady();
        return false;
    }
}

[HarmonyPatch(typeof(Rabi.IntermissionManager), nameof(Rabi.IntermissionManager.OnExit))]
internal static class HeroGuestExit
{
    private static bool Prefix()
    {
        // Keep the clipboard when suspending camp for Boss practice. Once
        // the run leaves by elevator, later camps no longer have a compass.
        if(CoopSession.InHeroFlow) EncounterUI.Release();
        if((CoopSession.CampScene ?? CoopSession.HeroInFlow)==null || CoopSession.Host) return true;
        CampCompass.Remove();
        return false;
    }
}

[HarmonyPatch(typeof(ActionManager), nameof(ActionManager.TryExecuteAction))]
internal static class RestoredCampIntro
{
    private static bool Prefix(int actionId)
    {
        if (CoopSession.Hero is not {RestoringCamp:true} run || run.Camp.RestoreDispatched ||
            actionId.ToString() != BaseSingleTon<Rabi.IntermissionManager>.Instance.performanceID) return true;
        run.Camp.RestoreDispatched = true;
        return false;
    }
}

[HarmonyPatch(typeof(Rabi.IntermissionManager),"PreloadInteractableObject")]
internal static class RestoredCampMerchant
{
    private static void Prefix()
    {
        if (CoopSession.Hero is {RestoringCamp:true} run) run.CampPersonal(1).商人开关 = run.CampMerchant;
    }
}

[HarmonyPatch(typeof(Rabi.IntermissionManager), "Update")]
internal static class SuspendedCampUpdate
{
    private static bool Prefix() => !CoopSession.CampOverlay;
}
