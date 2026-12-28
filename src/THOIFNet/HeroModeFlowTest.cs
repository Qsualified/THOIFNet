#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace THOIFNet;

internal static class HeroModeFlowTest
{
    internal static bool TryStart(Plugin plugin)
    {
        if (Environment.GetEnvironmentVariable("THOIFNET_HERO_FLOW") != "1") return false;

        // Enter before the ordinary mod initialization, which installs gameplay patches.
        plugin.enabled = false;
        try
        {
            if (!Plugin.Isolated || !Environment.GetCommandLineArgs().Contains("--thoifnet-vanilla-test"))
                throw new InvalidOperationException("Hero observation needs --thoifnet-isolated and --thoifnet-vanilla-test.");
            var seed = Environment.GetEnvironmentVariable("THOIFNET_HERO_SEED");
            Directory.CreateDirectory(Plugin.SaveDirectory);
            var harmony = new Harmony("org.dongfang.thoifnet.hero-flow-test");
            harmony.Patch(AccessTools.PropertyGetter(typeof(CrossPlatformFileManager), "SaveRoot"),
                prefix: new HarmonyMethod(typeof(IsolatedSavePath), nameof(IsolatedSavePath.Root)));
            harmony.Patch(AccessTools.Method(typeof(CrossPlatformFileManager), nameof(CrossPlatformFileManager.GetSaveFilePath)),
                prefix: new HarmonyMethod(typeof(IsolatedSavePath), nameof(IsolatedSavePath.Prefix)));
            harmony.Patch(Required(typeof(BackupManager), "InitializeBackupPath"),
                prefix: new HarmonyMethod(typeof(IsolatedSavePath), nameof(IsolatedSavePath.Backup)));
            if (!string.IsNullOrEmpty(seed))
                for (int slot = 1; slot <= 4; slot++)
                {
                    var name = $"Save{slot}.xml";
                    File.Copy(Path.Combine(seed, name), Path.Combine(Plugin.SaveDirectory, name));
                }

            // Steam account state lies outside the isolated save directory.
            var suppress = new HarmonyMethod(typeof(HeroModeFlowTest), nameof(SuppressAccountWrite));
            harmony.Patch(Required(typeof(GameManager), "UnlockedAchievement"), prefix: suppress);
            harmony.Patch(Required(typeof(GameManager), "SetStat"), prefix: suppress);

            harmony.Patch(Required(typeof(ConfigManager), "OnLoadComplete"),
                postfix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(CaptureConfig)));
            if (Environment.GetEnvironmentVariable("THOIFNET_HERO_MENU_CONTROL") == "1")
            {
                harmony.Patch(Required(typeof(SaveManager),nameof(SaveManager.LoadPlayerData)),
                    postfix: new HarmonyMethod(typeof(IsolatedFirstRun),nameof(IsolatedFirstRun.Loaded)));
                plugin.StartCoroutine(CaptureLockedMenu());
                Plugin.Log.LogInfo("HERO isolation=" + Plugin.SaveDirectory + " patches=save-path,backup-path,Steam-account-write-block,first-run-skip");
                return true;
            }

            foreach (var (type, methods) in new (Type, string[])[]
            {
                (typeof(MainMenuPanel), new[] { "StartHeroMode" }),
                (typeof(HoreModeSettings), new[] { "CreateTip", "GoToInitialCamp" }),
                (typeof(GameManager), new[] { "HeroModeSetting", "ExitHeroMode", "Back" }),
                (typeof(DataMgr), new[] { "InitHeroMode", "NextLevel", "RealNextLevel" }),
                (typeof(LevelSelected), new[] { "Check", "BBB", "AAA" }),
                (typeof(Rabi.IntermissionManager), new[] { "OnEnter", "OnExit" }),
                (typeof(RoomSelected), new[] { "GetNewData", "出发" }),
                (typeof(AwardPanel1), new[] { "InitItem" }),
                (typeof(JieSuan_Temp), new[] { "InitItem", "Close" }),
                (typeof(BattleManager), new[] { "OnInit", "OnEnter", "OnActionComplete", "HeroModeBattleAfter",
                    "GotoIntermission", "SaveBattleData", "SetData", "ResetData", "重置数据", "ReStart", "Again" }),
                (typeof(ShopInner), new[] { "Buy", "Refresh", "Lock1", "Lock2", "Lock3" }),
                (typeof(PausePanel), new[] { "Show", "DelayShow", "DelayHide", "ReStartBattle" }),
                (typeof(Player), new[] { "DieFun", "ReviveAsync" }),
                (typeof(JieSuan_Final), new[] { "InitItem", "HideInterval" }),
                (typeof(SaveManager), new[] { "SetCurSaveData", "SavePlayerData" })
            })
                foreach (var name in methods)
                    harmony.Patch(Required(type, name),
                        prefix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(Trace)));

            harmony.Patch(AccessTools.Method(typeof(LevelSelected), "Depart", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(Trace)));
            harmony.Patch(Required(typeof(HoreModeSettings), "Start"),
                postfix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(CaptureSettings)));
            if (Environment.GetEnvironmentVariable("THOIFNET_HERO_CONTROLLED_DAMAGE") == "1")
            {
                harmony.Patch(Required(typeof(Boss), "Update"),
                    postfix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(ControlledHit)));
                Plugin.Log.LogInfo("HERO CONTROLLED F7 can toggle native Boss.Hit input on the current scene.");
            }
            commandFile = Environment.GetEnvironmentVariable("THOIFNET_HERO_COMMAND");
            if (!string.IsNullOrEmpty(commandFile))
            {
                harmony.Patch(Required(typeof(InputMgr), "Update"),
                    postfix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(ReadCommand)));
                foreach (var (type, names) in new[]
                {
                    (typeof(ShopInner), new[] { "Buy", "Refresh", "Lock1", "Lock2", "Lock3" }),
                    (typeof(BattleManager), new[] { "SaveBattleData", "SetData", "OnEnter", "重置数据" }),
                    (typeof(Rabi.IntermissionManager), new[] { "OnEnter" }),
                    (typeof(JieSuan_Temp), new[] { "InitItem", "Close" }),
                    (typeof(JieSuan_Final), new[] { "InitItem" }),
                    (typeof(Player), new[] { "ReviveAsync", "Init" }),
                    (typeof(SaveManager), new[] { "SavePlayerData" })
                })
                    foreach (var name in names)
                        harmony.Patch(Required(type, name),
                            postfix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(TraceAfter)));
                harmony.Patch(Required(typeof(HoreModeSettings), "GetBattleEvent"),
                    postfix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(TraceBattleEvent)));
                harmony.Patch(Required(typeof(Player), "set_CurExp"),
                    prefix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(TraceCampExperience)));
                harmony.Patch(Required(typeof(SpinPanel), "Spin"),
                    prefix: new HarmonyMethod(typeof(HeroModeFlowTest), nameof(SeedWheelDraw)));
                Plugin.Log.LogInfo("HERO CONTROLLED command file=" + commandFile);
            }
            if (Environment.GetEnvironmentVariable("THOIFNET_HERO_RETRY_ORDER") == "1")
            {
                harmony.Patch(Required(typeof(BattleManager), "Again"),
                    prefix: new HarmonyMethod(typeof(RetryOrder), nameof(RetryOrder.Retire)));
                plugin.StartCoroutine(RetryOrder.Observe());
            }
            Application.quitting += () => StopAim("quit");
            UnitySceneManager.sceneLoaded += (scene, _) =>
            {
                controlledDamage = false;
                protectedUntil = 0f;
                StopAim("scene-loaded");
                Plugin.Log.LogInfo($"HERO scene={scene.name} frame={Time.frameCount}");
            };
            Plugin.Log.LogInfo($"HERO isolation={Plugin.SaveDirectory} seed={(string.IsNullOrEmpty(seed) ? "fresh" : "copy")} " +
                "patches=save-path,backup-path,Steam-account-write-block,config-export,method-trace");
            return true;
        }
        catch
        {
            Application.Quit(1);
            throw;
        }
    }

    private static IEnumerator WaitFor(string step, Func<bool> ready) =>
        TrialDriverTest.Wait(ready, 180, () => Time.realtimeSinceStartupAsDouble, () => "Hero flow: " + step);

    // Replays the R19 transition against a completed, isolated second-task save.
    // The native observation mode installs only this explicitly requested cleanup.
    private static class RetryOrder
    {
        private static PatrolMoveAI[] tracking = Array.Empty<PatrolMoveAI>();
        private static Player previous = null!;
        private static int retired;

        internal static void Retire()
        {
            if (tracking.Length == 0) throw new InvalidOperationException("No old patrol in retry sample");
            foreach (var ai in tracking)
            {
                var target = TargetBuffer.TargetTransStack[ai.Target].Peek();
                Plugin.Log.LogInfo($"HERO retry AI frame={Time.frameCount} id={ai.GetInstanceID()} name={ai.name} target={ai.Target} top={target.GetInstanceID()} oldPlayer={previous.GetInstanceID()}");
            }
            HeroRun.StopTracking();
            if (tracking.Any(ai => ai.isActiveAndEnabled)) throw new InvalidOperationException("Old AI still running");
            retired = Time.frameCount;
        }

        internal static IEnumerator Observe()
        {
            yield return WaitFor("main menu", () => UnitySceneManager.GetActiveScene().name == "MainPanel" &&
                MainMenuPanel.Instance.gameObject.activeInHierarchy && !LoadingPanel.Instance.gameObject.activeInHierarchy);
            var gm = BaseMonoSingleTon<GameManager>.Instance;
            gm.HeroModeSetting(-1, false);
            if (!Player.Data.Continue || Player.Data.CurTaskID != 10001)
                throw new InvalidOperationException("Expected a second-task Hero save (R03)");
            Player.Data.CurData3 = 1;
            MainMenuPanel.Instance.Hide();
            DataMgr.RealNextLevel();
            yield return WaitFor("original patrol", () => Player.Instance && Boss.Instance &&
                Player.CurrentState?.State == State.Normal &&
                UnityEngine.Object.FindObjectsByType<PatrolMoveAI>(FindObjectsSortMode.None).Any());
            tracking = UnityEngine.Object.FindObjectsByType<PatrolMoveAI>(FindObjectsSortMode.None);
            previous = Player.Instance;
            SetAim(220);
            yield return null;
            yield return null;
            SetAim(0);
            SetAim(1);
            yield return WaitFor("timed aim release", () => !Aiming);
            SetAim(180);
            Player.Data.CurData3 = 2;
            Player.Data.重开次数 = 1;
            gm.StartCoroutine(BaseSingleTon<BattleManager>.Instance.ReStart());
            yield return WaitFor("rebuilt player and event", () => !previous && Player.Instance &&
                Player.CurrentState?.State == State.Normal &&
                GameObject.Find(HoreModeSettings.Instance.Data3s[2].EventPrefab.name + "(Clone)") != null);
            if (Aiming) throw new InvalidOperationException("Input still attached to rebuilt target");
            if (retired == 0 || tracking.Any(ai => ai))
                throw new InvalidOperationException("Old AI active after rebuild");
            Plugin.Log.LogInfo($"HERO RETRY ORDER PASS retired={retired} newFrame={Time.frameCount} newPlayer={Player.Instance.GetInstanceID()}");
            Application.Quit();
        }
    }

    private static IEnumerator CaptureLockedMenu()
    {
        var instance = AccessTools.Field(typeof(MainMenuPanel), "m_Instance");
        yield return WaitFor("menu ready", () => instance.GetValue(null) is MainMenuPanel menu && menu &&
            menu.gameObject.activeInHierarchy && BaseMonoSingleTon<GameManager>.Instance.CanOparte);
        var save = BaseSingleTon<SaveManager>.Instance;
        var menu = MainMenuPanel.Instance;
        var transition=AccessTools.FieldRefAccess<MainMenuPanel,float>("m_ChangeCD");
        yield return WaitFor("menu transition", () => transition(menu)<=0f);
        save.SetCurSaveData(1);
        GameManager.StatisticsMgr=save.CurSave2Data.StatisticsMgr;
        save.CurSave1Data.Coin=73;
        save.CurSave1Data.Progress=3;
        save.SavePlayerData(true,true,true);
        if (DataMgr.UnlockHeroMode()) throw new InvalidOperationException("Menu control must be locked");
        menu.Step0_1();
        var buttons=menu.MainBtnList2;
        yield return WaitFor("locked menu rendering", () => !buttons[2].gameObject.activeInHierarchy && buttons[4].gameObject.activeInHierarchy &&
            buttons[4].GetComponentsInChildren<TransImage>().Any(i=>i.sprite && i.canvasRenderer.GetInheritedAlpha()>.99f) &&
            (!UIMgr.Instance.SceneMask.gameObject.activeInHierarchy || UIMgr.Instance.SceneMask.color.a<=.01f));
        yield return new WaitForEndOfFrame();
        string path=Path.Combine(Path.GetDirectoryName(Application.consoleLogPath),"locked-menu.png");
        var image=ScreenCapture.CaptureScreenshotAsTexture();
        try {File.WriteAllBytes(path,image.EncodeToPNG());}
        finally {UnityEngine.Object.Destroy(image);}
        Plugin.Log.LogInfo("HERO VANILLA LOCKED MENU "+string.Join(" / ", buttons.Where(b=>b.gameObject.activeInHierarchy)
            .Select(b=>b.name+"="+string.Join("|",b.GetComponentsInChildren<TransImage>().Where(i=>i.sprite).Select(i=>i.sprite.name)))));
        Application.Quit();
    }

    private static MethodInfo Required(Type type, string name) =>
        AccessTools.Method(type, name) ?? throw new MissingMethodException(type.FullName, name);

    private static bool SuppressAccountWrite(MethodBase __originalMethod)
    {
        Plugin.Log.LogInfo($"HERO suppressed account write {__originalMethod.Name}");
        return false;
    }

    private static void CaptureConfig(TextAsset __0)
    {
        if (__0.name is "CfgLevel" or "CfgStep" or "CfgBoss" or "CfgIntermission" or "CfgInteractableObject"
            or "CfgInteractPatch" or "CfgHeroModeLevelAward" or "CfgShopItem" or "CfgReward" or "CfgPerformances"
            or "CfgEvents" or "CfgTask" or "CfgProps" or "CfgSpellCard" or "CfgScene" or "CfgPrefab"
            or "CfgZZZEvents" or "CfgDialogueBubble")
        {
            var directory = Path.Combine(Plugin.SaveDirectory, "config");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, __0.name + ".csv"), __0.bytes);
        }
    }

    private static string? commandFile;
    private static float nextCommandCheck;
    private static float releaseKeysAt;
    private static float protectedUntil;
    private static Keyboard? keyboard;
    private static Gamepad? aimPad;
    private static float aimUntil;
    private static int aimPlayer, aimBoss;

    private static bool Aiming => aimPad != null;
    private static void SetAim(int requested)
    {
        int seconds = Math.Clamp(requested, 0, 180);
        if (seconds == 0) { StopAim("command"); return; }
        aimPlayer = 0; aimBoss = 0;
        aimPad ??= InputSystem.AddDevice<Gamepad>();
        aimUntil = Time.realtimeSinceStartup + seconds;
        Plugin.Log.LogInfo($"HERO aim start seconds={seconds} device={aimPad.deviceId}");
    }

    private static void StopAim(string reason)
    {
        if (aimPad == null) return;
        var device = aimPad.deviceId;
        InputSystem.ResetDevice(aimPad);
        var stick = aimPad.rightStick.ReadValue();
        InputSystem.RemoveDevice(aimPad);
        aimPad = null;
        aimUntil = 0;
        Plugin.Log.LogInfo($"HERO aim stop device={device} reason={reason} stick={stick} removed=true");
    }

    private static void ReadCommand()
    {
        var now = Time.realtimeSinceStartup;
        var player = Player.Instance;
        if (now < protectedUntil && player != null && player && !player.IsDie)
            player.InvincibleTime = 2f;
        if (aimPad != null)
        {
            var boss = Boss.Instance;
            if (now < aimUntil && boss && boss.Self && player && !player.IsDie)
            {
                if (aimPlayer != 0 && (aimPlayer != player.GetInstanceID() || aimBoss != boss.GetInstanceID()))
                    StopAim("target-replaced");
                else
                {
                    aimPlayer = player.GetInstanceID(); aimBoss = boss.GetInstanceID();
                    Vector2 direction = (boss.Self.transform.position - player.transform.position).normalized;
                    InputSystem.QueueStateEvent(aimPad, new GamepadState { rightStick = direction });
                }
            }
            else StopAim(now >= aimUntil ? "timeout" : "target-lost");
        }
        if (keyboard != null && now >= releaseKeysAt)
        {
            InputSystem.QueueStateEvent(keyboard, new KeyboardState());
            keyboard = null;
        }
        if (now < nextCommandCheck || keyboard != null) return;
        nextCommandCheck = now + 0.10f;
        if (!File.Exists(commandFile)) return;

        var command = File.ReadAllText(commandFile!).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        File.Delete(commandFile!);
        Plugin.Log.LogInfo("HERO CONTROLLED command=" + string.Join(" ", command));
        switch (command[0])
        {
            case "keys":
                keyboard = Keyboard.current;
                releaseKeysAt = now + int.Parse(command[1]) / 1000f;
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(command.Skip(2).Select(Enum.Parse<Key>).ToArray()));
                break;
            case "boss-hit" when Environment.GetEnvironmentVariable("THOIFNET_HERO_CONTROLLED_DAMAGE") == "1":
                controlledDamage = !controlledDamage;
                Plugin.Log.LogInfo($"HERO CONTROLLED boss-hit enabled={controlledDamage}");
                break;
            case "give-revival-item":
                Player.AddItem(114);
                Snapshot("give-revival-item");
                break;
            case "lethal-hit" when Environment.GetEnvironmentVariable("THOIFNET_HERO_CONTROLLED_DAMAGE") == "1":
                Snapshot("before-lethal-hit");
                Player.Instance.Hit(damage: 99);
                break;
            case "protect-player" when Environment.GetEnvironmentVariable("THOIFNET_HERO_CONTROLLED_DAMAGE") == "1":
                protectedUntil = now + 180f;
                break;
            case "aim":
                SetAim(int.Parse(command[1]));
                break;
            case "seed-endgame":
                SeedEndgame(command[1]);
                break;
            case "give-gem":
                Player.AddItem(454);
                Snapshot("give-gem");
                break;
            case "give-shop-coupon":
                Player.AddItem(417);
                Snapshot("give-shop-coupon");
                break;
            case "replay-encounter":
                int index = int.Parse(command[1]);
                var encounter = HoreModeSettings.Instance.Data3s[index];
                Player.Data.CurData3 = index;
                Player.Data.重开次数 = 1;
                Plugin.Log.LogInfo($"HERO encounter replay index={index} type={(int)encounter.Type} tip={encounter.InfoID} prefab={encounter.EventPrefab.name}");
                BaseMonoSingleTon<GameManager>.Instance.StartCoroutine(BaseSingleTon<BattleManager>.Instance.ReStart());
                break;
            case "sample-events":
                SampleEvents(int.Parse(command[1]));
                break;
            case "give-fragment":
                Player.AddItem(int.Parse(command[1]));
                Snapshot("give-fragment");
                break;
            case "seed-retry":
                Player.Data.CurEquipSpellCards[1] = Player.AddItem(21, autoEquip: false);
                Player.Instance.CurLevel = 3;
                Player.Instance.SnowflakeFragment = 2;
                Player.Data.勇者模式禁疗 = 1;
                Snapshot("seed-retry");
                break;
            case "test-fragments":
                Player.Instance.SnowflakeFragment++;
                Snapshot("gain-fragment-with-negation");
                Player.Data.勇者模式禁疗 = 0;
                Player.Instance.SnowflakeFragment++;
                Snapshot("gain-fragment-without-negation");
                Player.Data.勇者模式禁疗 = 1;
                break;
            case "spend-health":
                ToolFun.ExecuteEvents("【消耗血量，99】");
                break;
            case "instant-collision":
                var hit = new GameObject("Hero observation collision") { tag = "秒杀" };
                var collider = hit.AddComponent<BoxCollider2D>();
                Player.Instance.InvincibleTime = 0f;
                Required(typeof(PlayerHeart), "OnTriggerEnter2D").Invoke(Player.Heart.GetComponent<PlayerHeart>(), new object[] { collider });
                UnityEngine.Object.Destroy(hit);
                break;
            case "seed-event":
                Snapshot("before-seed-event");
                UnityEngine.Random.InitState(int.Parse(command[1]));
                Player.Data.m_OtherWeight = 1f;
                break;
            case "wheel-room":
                var options = Player.Data.HeroModeEventTypes1;
                if (options.Count == 0) throw new InvalidOperationException("Open and close room selection first.");
                if (!options.Contains(HoreModeSettings.HeroModeEventType.幸运抽奖))
                    options.Add(HoreModeSettings.HeroModeEventType.幸运抽奖);
                break;
            case "wheel-seed":
                seedCoupon = true;
                break;
            case "merge-fragments":
                if (Player.Data.Out.Count <= 1 || DataMgr.GetItemCount(452) == 0 || DataMgr.GetItemCount(453) == 0)
                    throw new InvalidOperationException("Merge from a camp with two wins and both fragments.");
                Player.Instance.合成 = false;
                break;
            case "seed-shop":
                var shop = Player.Data;
                shop.FreeTimes = 1;
                shop.RefreshTime = 1;
                shop.局内商店价格倍率 = 1.5f;
                Snapshot("seed-shop");
                break;
            case "seed-discount":
                var shopPanel = ShopInner.m_Instance;
                if (!shopPanel || !shopPanel.gameObject.activeInHierarchy)
                    throw new InvalidOperationException("Open the camp shop before seeding a discount.");
                var discount = Player.Data;
                discount.局内商店价格倍率 = 1.5f;
                discount.m_CurDiscount = 0.5f;
                discount.m_CurDisCountIndex = 0;
                shopPanel.RenewUI(discount.Items, dontRe: true, dontRenew: true);
                Snapshot("seed-discount");
                break;
            case "raise-san":
                Player.Instance.San值 = 100f;
                break;
            case "snapshot":
                Snapshot("requested");
                break;
            default:
                throw new InvalidDataException("Unknown hero observation command: " + command[0]);
        }
    }

    private static void SeedEndgame(string route)
    {
        var game = BaseMonoSingleTon<GameManager>.Instance;
        var battle = BaseSingleTon<BattleManager>.Instance;
        var data = Player.Data;
        if (!game.HeroMode || !battle.IsIntermission || !data.Continue || data.Out.Count == 0)
            throw new InvalidOperationException("Seed endgame from a camp after a win.");

        Snapshot("before-seed-endgame");
        data.CurLevel = route switch
        {
            "normal" => 0,
            "second" => 1,
            "challenge" => 2,
            "extra" => 3,
            _ => throw new InvalidDataException("Unknown endgame route: " + route)
        };
        data.Out.Clear();
        data.History.Clear();
        for (int i = 0; i < 6; i++)
        {
            bool challenge = data.CurLevel switch
            {
                1 => i == 0 || i == 2,
                2 => i < 5,
                3 => true,
                _ => false
            };
            int id = i + 1 + (challenge ? 7 : 0);
            data.Out.Add((id, false, false));
            data.History.Add(id);
            data.Hard[i] = id > 7;
        }

        data.CurGroupIndex = 2;
        data.CurLevelIndex5 = 2;
        data.HasReiSen = false;
        data.CurData3 = -1;
        DataMgr.NextLevel();
        Snapshot("seed-endgame-" + route);
    }

    private static bool samplingEvents;

    private static void SampleEvents(int seed)
    {
        var data = Player.Data;
        if (!BaseMonoSingleTon<GameManager>.Instance.HeroMode || data.CurLevel == 0 || !data.结束过一轮转斗)
            throw new InvalidOperationException("Sample encounters in an unlocked challenge run.");
        var originalHistory = data.Out;
        var originalEvents = data.Old;
        var originalBudget = data.BattleEventCount;
        var originalWeight = data.m_OtherWeight;
        var originalState = UnityEngine.Random.state;
        samplingEvents = true;
        try
        {
            UnityEngine.Random.InitState(seed);
            data.Out = new List<(int, bool, bool)>();
            data.Old = new List<HoreModeSettings.BattleEventType>();
            foreach (int history in new[] { 1, 2, 4 })
            {
                while (data.Out.Count < history) data.Out.Add((0, false, false));
                var counts = new SortedDictionary<int, int>();
                for (int sample = 0; sample < 2000; sample++)
                {
                    data.Old.Clear();
                    data.BattleEventCount = 3;
                    data.m_OtherWeight = 0f;
                    int type = (int)HoreModeSettings.Instance.GetBattleEvent().Type;
                    counts.TryGetValue(type, out int count);
                    counts[type] = count + 1;
                }
                Plugin.Log.LogInfo($"HERO draw sample seed={seed} task={data.CurTaskID} history={history} extra={DataMgr.Instance.战斗事件出现概率} " +
                    string.Join(",", counts.Select(pair => $"{pair.Key}={pair.Value}")));
            }
        }
        finally
        {
            data.Out = originalHistory;
            data.Old = originalEvents;
            data.BattleEventCount = originalBudget;
            data.m_OtherWeight = originalWeight;
            UnityEngine.Random.state = originalState;
            samplingEvents = false;
        }
    }

    private static void TraceBattleEvent(HoreModeSettings.Data3 __result)
    {
        if (samplingEvents) return;
        var data = Player.Data;
        Plugin.Log.LogInfo($"HERO event draw type={(int)__result.Type} tip={__result.InfoID} " +
            $"task={data.CurTaskID} history={data.Out.Count} budget={data.BattleEventCount} frame={Time.frameCount}");
    }

    private static bool seedCoupon;

    private static void SeedWheelDraw(SpinPanel __instance)
    {
        if (!seedCoupon) return;
        seedCoupon = false;
        var weights = (Dictionary<SpinPanel.AwardType, float>)AccessTools.Field(typeof(SpinPanel), "m_TempWeight").GetValue(__instance);
        var baseline = weights.ToArray();
        var original = UnityEngine.Random.state;
        int found = -1;
        try
        {
            for (int seed = 0; seed < 1000; seed++)
            {
                UnityEngine.Random.InitState(seed);
                var award = __instance.RandomAward();
                foreach (var pair in baseline) weights[pair.Key] = pair.Value;
                if (award != SpinPanel.AwardType.兑换券) continue;
                found = seed;
                break;
            }
        }
        finally
        {
            foreach (var pair in baseline) weights[pair.Key] = pair.Value;
            UnityEngine.Random.state = original;
        }
        if (found < 0) throw new InvalidOperationException("No native coupon draw found for this wheel.");
        UnityEngine.Random.InitState(found);
        Plugin.Log.LogInfo($"HERO wheel coupon seed={found} frame={Time.frameCount}");
    }

    private static void TraceCampExperience(Player __instance, float __0)
    {
        if (BaseMonoSingleTon<GameManager>.Instance.HeroMode && BaseSingleTon<BattleManager>.Instance.IsIntermission &&
            __0 > __instance.CurExp && __instance.CurLevel < __instance.MaxLevel)
            Plugin.Log.LogInfo($"HERO camp exp before={__instance.CurExp} requested={__0} rate={__instance.ExpRate} frame={Time.frameCount}");
    }

    private static void TraceAfter(MethodBase __originalMethod, object? __instance)
    {
        if (!BaseMonoSingleTon<GameManager>.Instance.HeroMode) return;
        if (__instance is JieSuan_Final result)
            Plugin.Log.LogInfo($"HERO final victory={result.Vectory} frame={Time.frameCount}");
        Snapshot(__originalMethod.DeclaringType!.Name + "." + __originalMethod.Name);
    }

    private static void Snapshot(string reason)
    {
        var save = BaseSingleTon<SaveManager>.Instance.CurSave1Data;
        if (save == null) return;
        var data = save.Data;
        var player = Player.Instance;
        var panel = BattlePanel.m_Instance;
        var battle = BaseSingleTon<BattleManager>.Instance;
        var manager = BaseMonoSingleTon<GameManager>.Instance;
        Plugin.Log.LogInfo($"HERO after={reason} frame={Time.frameCount} task={data.CurTaskID} history={data.Out.Count} " +
            $"hp={(player ? player.CurHP : data.HeroHp)} fragments={(player ? player.SnowflakeFragment : data.HeroSnowflakeFragment)} " +
            $"level={(player ? player.CurLevel : data.HeroLevel)} exp={(player ? player.CurExp : data.HeroExp)} savedExp={data.HeroExp} noHealing={data.勇者模式禁疗} " +
            $"coins={data.CoinInner}/{data.CoinTotal}/{data.CoinOut} savedCoins={data.CurCoin}/{data.CurTotalCoin} " +
            $"bag={string.Join(",", data.CurKnapsack.Select(p => p.ID + ":" + p.UniqueID))} " +
            $"items={(data.Items == null ? "uninitialized" : string.Join(",", data.Items.Select(i => i.id)))} " +
            $"sold={(data.AlreadyBuy == null ? "uninitialized" : string.Join(",", data.AlreadyBuy))} " +
            $"energy={(player ? player.Energy : null)}/{(player ? player.MaxEnergy : null)} scale={Time.timeScale} " +
            $"death={(player ? player.IsDie : null)} reversibleGZZY={battle.GZZY} " +
            $"locks={string.Join(",", data.Lock1)} freeRefresh={data.RefreshTime} freePurchase={data.FreeTimes} " +
            $"difficulty={data.CurLevel} group={data.CurGroupIndex}/{data.CurLevelIndex5} award={data.CurDataIndex} " +
            $"clears={data.通关次数} event={data.CurData3} " +
            $"hero={manager.HeroMode} finished={battle.BattleFinish} combatClock={(panel ? panel.TimeStart : null)} " +
            $"elapsed={(panel ? panel.UsedTime : null):F3} storedElapsed={data.UsedTime:F3} " +
            $"retry={data.CurHp1}/{data.CurHpClip1}/{data.CurLevelSave1}/{data.CurExp1}/{data.CurCoin1}/{data.CurTotalCoin1} " +
            $"cards={string.Join(",", data.CurEquipSpellCards.Select(p => p == null ? "-" : $"{p.ID}:{p.UniqueID}:{p.Times1}"))} " +
            $"retryCards={data.QUniID1}:{data.QTimes1},{data.EUniID1}:{data.ETimes1},{data.ShootUniID1} " +
            $"shopPrice={data.局内商店价格倍率:F2} discount={data.m_CurDiscount:F2} discountSlot={data.m_CurDisCountIndex} " +
            $"eventOptions={data.CurData3_1}/{data.CurData3_2} eventBudget={data.BattleEventCount} retries={data.重开次数}");
    }

    private static bool controlledDamage;
    private static float nextHitAt;

    private static void ControlledHit(Boss __instance)
    {
        if (__instance != Boss.Instance) return;
        if (Input.GetKeyDown(KeyCode.F7))
        {
            controlledDamage = !controlledDamage;
            Plugin.Log.LogInfo($"HERO CONTROLLED boss-hit enabled={controlledDamage} frame={Time.frameCount}");
        }
        if (!controlledDamage || Time.timeScale == 0 || !BaseMonoSingleTon<GameManager>.Instance.HeroMode ||
            !__instance.InCombat || __instance.Invincible || __instance.InvincibleStage || __instance.CurHP <= 0 ||
            !Player.Instance || Player.Instance.IsDie || Time.realtimeSinceStartup < nextHitAt) return;
        nextHitAt = Time.realtimeSinceStartup + 0.8f;
        var previousHp = __instance.CurHP;
        __instance.Hit(previousHp * 2f, 0f, 999f, sound: false, type: DamageType.None);
        Plugin.Log.LogInfo($"HERO CONTROLLED boss-hit task={BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data.CurTaskID} " +
            $"stage={__instance.CurrentStageIndex} before={previousHp:F2} after={__instance.CurHP:F2} frame={Time.frameCount}");
    }

    private static void CaptureSettings(HoreModeSettings __instance)
    {
        var config = new
        {
            RefreshCosts = __instance.刷新消耗,
            Events = __instance.Data3s.Select(row => new
            {
                Type = (int)row.Type,
                Name = row.Type.ToString(),
                row.Debuff,
                row.Weight,
                ExcludedTasks = row.Levels,
                row.Award,
                row.InfoID,
                Prefab = row.EventPrefab ? row.EventPrefab.name : null
            }).ToArray()
        };
        var directory = Path.Combine(Plugin.SaveDirectory, "config");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "hero-settings.json"), Newtonsoft.Json.JsonConvert.SerializeObject(
            config, Newtonsoft.Json.Formatting.Indented));
    }

    private static void Trace(MethodBase __originalMethod)
    {
        var gm = BaseMonoSingleTon<GameManager>.Instance;
        var save = BaseSingleTon<SaveManager>.Instance.CurSave1Data;
        var data = save?.Data;
        Plugin.Log.LogInfo($"HERO {__originalMethod.DeclaringType!.Name}.{__originalMethod.Name} " +
            $"frame={Time.frameCount} rt={Time.realtimeSinceStartup:F3} scale={Time.timeScale} " +
            $"hero={gm?.HeroMode} gate={gm?.CanOparte} slot={save?.Index} " +
            $"run={data?.Continue} battle={data?.Battle} task={data?.CurTaskID} history={data?.Out?.Count}");
    }
}
#endif
