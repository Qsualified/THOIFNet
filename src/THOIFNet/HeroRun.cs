using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using HarmonyLib;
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
    internal uint Scene;
    internal readonly HeroBattleRewards Rewards = new HeroBattleRewards();
    internal readonly HeroEndgame Endgame = new HeroEndgame();
    internal readonly HeroTrade Trade = new HeroTrade();
    internal readonly HeroFixedView FixedView = new();
    internal readonly HeroCamp Camp = new HeroCamp();
    internal HeroTeaching SentTeaching;
    internal readonly System.Collections.Generic.HashSet<string> SentPopups=new();
    internal string GemOwner="";
    internal GameObject? Encounter;
    internal readonly System.Collections.Generic.List<GameObject> EncounterEffects=new();
    internal int Level = -1;
    internal RowCfgLevel Row => BaseSingleTon<ConfigManager>.Instance.cfgLevel[Level];
    // In 5202 the opening performance spawns the native Reisen prefab.
    internal string BossKey => Level==5202 ? "铃仙" : Row.bossId;
    internal string BossPath => Level==5202 ? "Assets/AddressableAssets/Mix/Boss/9/铃仙.prefab" : DataMgr.AssetPathDic[Row.bossId];
    internal bool Leaving;
    internal bool CampEntered;
    internal System.Threading.Tasks.Task CampWork=System.Threading.Tasks.Task.CompletedTask;
    internal PlayerData Shared => owners[0].Slot.Data;

    private readonly System.Collections.Generic.List<PlayerData> created = new System.Collections.Generic.List<PlayerData>();
    internal HeroRun() => original = new HeroSaveBindings(sm);

    internal void Initialize(GameManager gm)
    {
        var index = sm.Save2.CurIndex == 4 ? sm.Save2.Old : sm.Save2.CurIndex;
        var previous = sm.OldIndex;
        var settings = sm.SettingData;
        var serializer = new XmlSerializer(typeof(SettingData));
        using var buffer = new MemoryStream();
        serializer.Serialize(buffer, settings);
        // Initialize the guest owner first. Leave the host's graph bound for
        // native world progression and for the first camp preload.
        for (var i = 1; i >= 0; --i)
        {
            buffer.Position = 0;
            var copy = (SettingData)serializer.Deserialize(buffer);
            if (ReferenceEquals(settings.Current, settings.Default)) copy.Current = copy.Default;
            if (settings.m_Dic != null) copy.m_Dic = new System.Collections.Generic.Dictionary<string,string>(settings.m_Dic);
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

    internal PlayerData Personal(int owner) => owners[owner - 1].Slot.Data;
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
        var bindings = owners[owner - 1];
        bindings.Bind(sm);
        Player.Data = bindings.Slot.Data;
    }

    internal void Restore()
    {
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
        if(CoopSession.Hero is HeroRun run)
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

// Only the host's jointly opened native selection may start the departure.
[HarmonyPatch(typeof(LevelSelected), nameof(LevelSelected.Depart), new Type[] { })]
internal static class HeroCampDeparture
{
    private static bool Prefix()
    {
        return CoopSession.Hero == null || CoopSession.Host && CoopSession.Hero.Camp.Selecting;
    }
}

// Native camp preload ordinarily reloads Save4.xml from disk.
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.LoadPlayerData))]
internal static class HeroLoadGuard
{
    private static bool Prefix() => CoopSession.Hero == null;
}

// The native chasing-spirit encounter contains a vacant scale target. BanLing
// builds parallel scale/transform lists at Start and indexes both on each fade.
[HarmonyPatch(typeof(BanLing), "Start")]
internal static class HeroChasingSpiritScaleTargets
{
    private static void Prefix(BanLing __instance)
    {
        if(CoopSession.Host && CoopSession.Hero?.Shared.CurData3==1)
            __instance.Items.RemoveAll(item=>!item);
    }
}

// BossDes is broadcast in the same frame as retirement. The old BanLing is
// still subscribed until OnDestroy and would schedule fades on its dead trail.
[HarmonyPatch(typeof(BanLing), "BossDes")]
internal static class HeroRetiredSpiritFade
{
    private static bool Prefix(BanLing __instance) => CoopSession.Hero==null || __instance.isActiveAndEnabled;
}

// Again clears native targets before the hidden boss dialogue and rebuilds
// them after it. Facing emitters read the target stack directly each frame.
[HarmonyPatch(typeof(Emitter), "Update")]
internal static class HeroRetryEmitterTarget
{
    private static bool Prefix(Emitter __instance) =>
        CoopSession.Hero?.Camp.Phase!=CampPhase.Retrying || !__instance.朝向目标方向 ||
        TargetBuffer.TargetTransStack.TryGetValue(__instance.目标枚举,out var targets) && targets.Count>0;
}

[HarmonyPatch(typeof(BattleManager), "Again")]
internal static class HeroRetryCleanup
{
    private static void Prefix()
    {
        if (CoopSession.Hero is HeroRun run)
        {
            run.Scene++;
            if(run.Camp.Phase==CampPhase.Retrying && ActorContexts.Actors.Count==2)
            {
                var guest=ActorContexts.Actors[1].Root;
                CoopSession.StopActors();
                UnityEngine.Object.Destroy(guest);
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
    private static bool Prefix(ref System.Threading.Tasks.Task __result)
    {
        if (CoopSession.Hero == null || CoopSession.Host) return true;
        __result = CoopSession.Hero.Level==-1 ? NetworkSession.Instance!.World.PrewarmCamp() : System.Threading.Tasks.Task.CompletedTask;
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
        if(CoopSession.Host && CoopSession.Hero is HeroRun run && run.Level==-1)
            run.CampWork=run.CampWork.IsCompleted ? __result : System.Threading.Tasks.Task.WhenAll(run.CampWork,__result);
    }
}

[HarmonyPatch(typeof(Rabi.IntermissionManager), nameof(Rabi.IntermissionManager.OnEnter))]
internal static class HeroCampEntry
{
    private static bool Prefix()
    {
        if (CoopSession.Hero == null) return true;
        CoopSession.Hero.CampEntered = true;
        if (CoopSession.Host) return true;
        CoopSession.Starting = false;
        MainMenuPanel.Instance.gameObject.SetActive(false);
        NetworkSession.Instance!.SceneReady();
        return false;
    }
}

[HarmonyPatch(typeof(Rabi.IntermissionManager), nameof(Rabi.IntermissionManager.OnExit))]
internal static class HeroGuestExit
{
    private static bool Prefix() => CoopSession.Hero == null || CoopSession.Host;
}
