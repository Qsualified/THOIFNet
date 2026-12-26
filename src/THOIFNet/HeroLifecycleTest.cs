using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityScenes = UnityEngine.SceneManagement.SceneManager;

namespace THOIFNet;

internal static class HeroLifecycleTest
{
    internal static bool FailAfterOwner;
    private static int finalPageOpens;

    [HarmonyLib.HarmonyPatch(typeof(JieSuan_Final), nameof(JieSuan_Final.InitItem))]
    private static class FinalPage
    {
        private static void Prefix()
        {
            if (CoopSession.Hero != null) finalPageOpens++;
        }
    }
    internal static bool Enabled => Environment.GetCommandLineArgs().Contains("--thoifnet-hero-lifecycle");

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("HERO lifecycle: " + label);
    }

    internal static IEnumerator Run(NetworkSession session)
    {
        Plugin.Instance.TestRunning = true;
        var sm = BaseSingleTon<SaveManager>.Instance;
        sm.SetCurSaveData(4);
        sm.CurSave1Data.Data.CoinInner = 913;
        sm.CurSave2Data.StatisticsMgr.JumpTimes = 27;
        sm.CurSave3Data.NewRoles.Add(912);
        sm.CurSave4Data.Dic["hero-test"] = "original";
        sm.SavePlayerData(true, true, true);
        sm.SetCurSaveData(1);
        GameManager.StatisticsMgr = sm.CurSave2Data.StatisticsMgr;
        sm.CurSave1Data.Coin = 73;
        sm.CurSave1Data.Progress = 3;
        sm.SavePlayerData(true, true, true);
        object[] References() => new object[] {sm.Save1, sm.Save2, sm.Save3, sm.Save4, sm.CurSave1Data,
            sm.CurSave2Data, sm.CurSave3Data, sm.CurSave4Data, sm.SettingData, sm.SettingData.Current,
            sm.CurSave1Data.Data, GameManager.StatisticsMgr, Player.Data};
        var originals = References();
        var old = sm.OldIndex;
        var previousSlot = sm.Save2.Old;
        FailAfterOwner = true;
        try
        {
            CoopSession.Begin(session.Host, hero: true);
            throw new InvalidOperationException("Hero initialization fault was not exercised");
        }
        catch (InvalidOperationException e) when (e.Message == "Injected hero owner initialization failure") { }
        finally { FailAfterOwner = false; }
        Check(!CoopSession.Active && References().Zip(originals, ReferenceEquals).All(x => x), "partial entry rollback");
        Plugin.Log.LogInfo("HERO partial initialization restored");
        var listen = Path.Combine(Path.GetTempPath(), "thoifnet-hero-" + Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN"));
        if (session.Host)
        {
            Check(session.Listen(17777), "listen");
            File.WriteAllText(listen, "");
        }
        else
        {
            while (!File.Exists(listen)) yield return null;
            Check(session.Connect("127.0.0.1", 17777), "connect");
        }
        while (!session.Connected) yield return null;
        if (session.Host) File.Delete(listen);
        HeroRun? last = null;
        for (uint attempt = 1; attempt <= 3; ++attempt)
        {
            if (session.Host)
            {
                while (!session.CanBeginHero) yield return null;
                session.BeginHero();
            }
            while (CoopSession.Hero == null || session.Epoch != attempt) yield return null;
            var run = CoopSession.Hero!;
            Check(run != last && session.Connected, "fresh run on existing connection");
            last = run;
            Check(sm.Save2.CurIndex == 4 && sm.Save2.Old == 1 && sm.OldIndex == 1 &&
                sm.Save1.Save1Datas.Contains(sm.CurSave1Data) && sm.Save2.Save2Datas.Contains(sm.CurSave2Data) &&
                sm.Save3.Save3Datas.Contains(sm.CurSave3Data) && sm.Save4.Save4Datas.Contains(sm.CurSave4Data) &&
                !References().Take(12).Any(x => originals.Take(12).Any(y => ReferenceEquals(x,y))), "slot 4 ownership");

            if (attempt == 1)
            {
                var paths=Enumerable.Range(1,4).Select(slot=>Path.Combine(Plugin.SaveDirectory,$"Save{slot}.xml")).ToArray();
                var before=paths.Select(File.ReadAllBytes).ToArray();
                Check(sm.TrySavePlayerData(true,true,true) && sm.SaveUserSettings(),"co-op save requests can continue");
                Check(paths.Select((path,i)=>File.ReadAllBytes(path).SequenceEqual(before[i])).All(same=>same),
                    "scene and settings commits leave solo files unchanged");
            }

            if (attempt == 3 && session.Host)
            {
                // Let the guest adopt the opening record before sending the exit while loading.
                while (!session.Pair!.Ready) yield return null;
                Check(CoopSession.Starting, "third run exits during native loading");
                session.EndHero();
            }
            if (attempt < 3)
            {
                while (!run.CampEntered || CoopSession.Starting || LoadingPanel.Instance.gameObject.activeInHierarchy) yield return null;
                Check(UnityScenes.GetActiveScene().name == "营地", "native initial camp");
                if (session.Host)
                {
                    while (!File.Exists(listen + attempt)) yield return null;
                    File.Delete(listen + attempt);
                    var actors = ActorContexts.Actors;
                    var first = actors[0]; var second = actors[1];
                    Check(first.Data != second.Data && first.Data.CoinInner != 404, "fresh owners");
                    for (int i = 0; i < 2; ++i)
                        using (actors[i].Enter())
                        {
                            actors[i].Data.HeroHp = i + 1;
                            actors[i].Data.CoinInner = 404 + i;
                            // Equip actual native items with different identities.
                            actors[i].Data.CurEquipSpellCards[1] = Player.AddItem(20+i, autoEquip:false);
                            actors[i].Data.QTimes = 4 + i;
                            actors[i].Data.CurEquipSpellCards[0].Times1 = 2 + i;
                        }
                    for (int i = 0; i < 2; ++i)
                        using (actors[i].Enter())
                            Check(Player.Data == run.Personal(i+1) && Player.Data == sm.CurSave1Data.Data &&
                                Player.Data.CoinInner == 404+i && Player.Data.HeroHp == i+1 &&
                                Player.Data.QTimes == 4+i && Player.Data.CurEquipSpellCards[0].Times1 == 2+i, "personal context");
                    if (attempt == 1)
                    {
                        var target = TargetBuffer.TargetTransStack[EnumTargetId.Player].Peek();
                        var targetId = target.GetInstanceID();
                        var tracker = new GameObject("Hero lifecycle old tracker").AddComponent<PatrolMoveAI>();
                        tracker.Target = EnumTargetId.Player;
                        tracker.FixedUpdate();
                        int pending = 0;
                        TimeManager.Timer.AddTimeTask(_ => pending++, 1500);
                        var p1Data = first.Data; var p2Data = second.Data;
                        var p1Item = p1Data.CurEquipSpellCards[1]; var p2Item = p2Data.CurEquipSpellCards[1];
                        var priorScene = run.Scene;
                        BaseSingleTon<BattleManager>.Instance.GotoIntermission();
                        Check(!tracker.gameObject.activeInHierarchy && target && run.Scene != priorScene, "AI retired before target");
                        Plugin.Log.LogInfo($"HERO old AI inactive frame={Time.frameCount} target={targetId} scene={priorScene}");
                        while (CoopSession.Starting || !run.CampEntered || LoadingPanel.Instance.gameObject.activeInHierarchy) yield return null;
                        Check(!target && !tracker && pending == 0, "old objects and old scene timer");
                        first = actors[0]; second = actors[1];
                        Check(first.Data == p1Data && second.Data == p2Data && first.Data.CoinInner == 404 && second.Data.CoinInner == 405 &&
                            first.Player.CurHP == 1 && second.Player.CurHP == 2 &&
                            ReferenceEquals(first.Data.CurEquipSpellCards[1], p1Item) && ReferenceEquals(second.Data.CurEquipSpellCards[1], p2Item) &&
                            first.Data.CurEquipSpellCards[0].Times1 == 2 && second.Data.CurEquipSpellCards[0].Times1 == 3, "native actor rebuild");
                        Plugin.Log.LogInfo($"HERO rebuilt frame={Time.frameCount} target={first.Player.transform.GetInstanceID()} retained HP 1/2, equipment {p1Item.ID}/{p2Item.ID}, counts 2/3");
                    }
                    first.Player.DieFun();
                    Check(Player.Instance == second.Player && Player.Data == run.Shared &&
                        sm.CurSave1Data.Data == run.Shared, "shared camp authority");
                    using (second.Enter())
                        Check(Player.Data == second.Data && Player.Data.CoinInner == 405, "living owner after P1 death");
                    Check(Player.Data == run.Shared && Player.Data.CoinInner == 404, "world restored after P2 callback");
                    Check(first.Dead && !second.Dead, "owner death");
                    Plugin.Log.LogInfo($"HERO camp actors={actors.Count} owner-coins=404,405 epoch={attempt}");
                    if (attempt == 1) session.EndHero();
                }
                else
                {
                    while (session.World.CreatedReplicas < 2 || session.World.ReceivedSnapshots == 0 || !session.World.ReviveAuditRig) yield return null;
                    File.WriteAllText(listen + attempt, "");
                    Plugin.Log.LogInfo($"HERO guest camp replicas={session.World.CreatedReplicas} snapshots={session.World.ReceivedSnapshots}");
                    if (attempt == 2)
                    {
                        while (File.Exists(listen + attempt)) yield return null;
                        session.EndHero();
                    }
                }
            }
            while (CoopSession.Active) yield return null;
            Check(References().Zip(originals, ReferenceEquals).All(x => x) &&
                sm.Save2.CurIndex == 1 && sm.Save2.Old == previousSlot && sm.OldIndex == old &&
                sm.CurSave1Data.Coin == 73 && sm.Save1.Save1Datas.Single(x => x.Index == 4).Data.CoinInner == 913, "restore graph");
            Check(finalPageOpens == 0, "empty camp opened final settlement");
            Plugin.Log.LogInfo($"HERO restore epoch={attempt} connected={session.Connected} scene={UnityScenes.GetActiveScene().name}");
        }
        if (session.Host)
        {
            while (!session.CanBeginHero) yield return null;
            Plugin.Instance.LeaveRoom();
        }
        while (NetworkSession.Instance != null || Plugin.Instance.LeavingRoom) yield return null;
        Check(MainMenuPanel.Instance.gameObject.activeInHierarchy && Time.timeScale == 1, "single-player menu and clock");
        sm.CurSave1Data.Coin++;
        GameManager.StatisticsMgr.JumpTimes = 81;
        sm.CurSave3Data.NewRoles.Add(83);
        sm.CurSave4Data.Dic["hero-test"] = "single";
        sm.SavePlayerData(true, true, true);
        sm.LoadPlayerData();
        Check(sm.Save2.CurIndex == 1 && sm.Save1.Save1Datas.Single(x => x.Index == 1).Coin == 74 &&
            sm.Save1.Save1Datas.Single(x => x.Index == 4).Data.CoinInner == 913 &&
            sm.Save2.Save2Datas.Single(x => x.Index == 4).StatisticsMgr.JumpTimes == 27 &&
            sm.Save3.Save3Datas.Single(x => x.Index == 4).NewRoles.Contains(912) &&
            sm.Save4.Save4Datas.Single(x => x.Index == 4).Dic["hero-test"] == "original" &&
            sm.Save2.Save2Datas.Single(x => x.Index == 1).StatisticsMgr.JumpTimes == 81 &&
            sm.Save3.Save3Datas.Single(x => x.Index == 1).NewRoles.Contains(83) &&
            sm.Save4.Save4Datas.Single(x => x.Index == 1).Dic["hero-test"] == "single", "save round trip after leaving room");
        Plugin.Log.LogInfo("HERO LIFECYCLE PASS save isolation and restore");
        Application.Quit();
    }
}
