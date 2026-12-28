using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using static THOIFNet.HeroCampTest;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace THOIFNet;

internal static partial class HeroPhase6ObsTest
{
    private static readonly ConcurrentQueue<object> writes = new();
    private static readonly Dictionary<int,(int Inner,int Total)> before = new();
    private static volatile HeroRun? observed;
    private static bool fighting;
    private static bool guestHudSeen;
    private static bool twoBattles, smoke;
    private static bool disconnect, effects, extendedRoute;
    private static bool checkSupply;
    private static bool? lifelineAtInit;
    private static int captures, captureCalls, closeCalls, scaleUpdatesSkipped, scaleShowsSkipped, scaleUnexpected;
    private static CoopActor? guestP2;

    private static void Applying(HeroCombatInitPayload p, MethodBase __originalMethod)
    {
        lifelineAtInit = p.LifelineAvailable;
        GuestCleanup(__originalMethod);
        static object PropData(HeroPropRecord item) => new { item.Id, item.UniqueId, item.Times, item.Times1, item.MaxTimes };
        Record("initPayload", new { p.Epoch, p.Attempt, p.PairRevision, snapshot = new {
            p.Level, p.TaskId, p.AwardIndex, p.CurData3, p.Hp, p.HeroExp, p.SnowflakeFragment, p.HeroLevel,
            p.CoinInner, p.CoinTotal, p.UniqueIdIndex, knapsack = p.Knapsack.Select(PropData).ToArray(),
            startingSlots = p.StartingSlots.Select(PropData).ToArray(), p.SpellCardUniqueIds,
            p.CurEquipPropUniqueIds, p.CurEquipSpellUniqueIds, p.CurseUniqueIds, p.HotIds, p.AromaIds, p.LifelineAvailable } });
    }

    private static void DeathRecorded(bool host) =>
        Record("deathLatch", new { host, HeroDualCombatBridge.TeamDown });

    private static void GuestCleanup(MethodBase __originalMethod)
    {
        if (guestP2 == null) return;
        Record("guestCleanup", new { before = __originalMethod.Name, onDestroy = guestP2.Destroying,
            playerGone = !guestP2.Player, rootGone = !guestP2.Root, unregistered = !ActorContexts.Actors.Contains(guestP2) });
        guestP2 = null;
    }

    private static void GuestState(HeroGuestCombatGate __instance, bool __result)
    {
        if (!__result) return;
        if (__instance.State == GuestCombatState.InitApplied) guestHudSeen = false;
        if (extendedRoute && __instance.State == GuestCombatState.Fighting)
        {
            var walls = HeroCamp.Walls;
            Record("dualOpeningWalls", new { NetworkSession.Instance!.Epoch, walls.x, walls.y, walls.z, walls.w });
        }
        if (disconnect && __instance.State == GuestCombatState.ResultSent)
            Record("resultGate", new { HeroDualCombatBridge.GuestPlayerStopped, HeroDualCombatBridge.GuestLocalCombatActive });
        var actors = ActorContexts.Actors;
        Record("guestState", new { guestCombatState = __instance.State.ToString(),
            guestHudSeen,
            guestResultSent = __instance.State == GuestCombatState.ResultSent,
            guestActorCount = actors.Count, ids = actors.Select(a => a.Id).ToArray(),
            localP2 = actors.Count == 1 && actors[0].Id == 2 && actors[0].Player &&
                actors[0].Player == Player.Instance });
    }

    private static void GuestHud()
    {
        if (guestHudSeen || !HeroDualCombatBridge.GuestLocalCombatActive ||
            CoopSession.Hero?.Camp.Phase != CampPhase.Fighting) return;
        var actors = ActorContexts.Actors;
        if (actors.Count != 1 || actors[0].Id != 2 || !actors[0].Player ||
            actors[0].Player != Player.Instance) return;
        guestHudSeen = true;
        Record("DrawBoss", new { localP2 = true, guestHudSeen });
    }

    private static void ResultWire(Message type, byte[] bytes)
    {
        if (smoke && CoopSession.Host && type == Message.HeroCombatResult) CombatSmoke.Result(bytes);
        if (effects && CoopSession.Host && type == Message.HeroCombatResult)
            Record("worldUses", new { HeroCombatWire.ReadResult(bytes).EquipSpellTimes1 });
        if (type == Message.HeroCombatResult)
            Record("resultWire", new { message = (int)type, length = bytes.Length });
    }
    internal static bool Active { get; private set; }

    internal static void InitSnapshot(HeroRun run, string name, uint epoch, Guid attempt, int chunks)
    {
        if (!Active) return;
        var d = run.Personal(2);
        static int Slot(Prop p) => p == null || p.ID < 0 ? -1 : p.UniqueID;
        Record(name, new { epoch, attempt, chunks, run.Level, d.CurTaskID, d.CurDataIndex, d.CurData3,
            UniqueIdIndex = run.OwnerUniqueIdIndex(2), knapsackCount = d.CurKnapsack.Count,
            Knapsack = d.CurKnapsack.Select(p => new { p.ID, p.UniqueID }).ToArray(),
            CurEquipProps = d.CurEquipProps.Select(Slot).ToArray(),
            CurEquipSpellCards = d.CurEquipSpellCards.Select(Slot).ToArray(),
            spellUses = d.CurEquipSpellCards.Select(p => p?.Times1).ToArray(),
            d.HeroHp, d.HeroLevel, d.CoinInner, d.CoinTotal });
    }

    private static void ScaleObserved(MethodBase __originalMethod, bool __runOriginal)
    {
        if (!HeroDualCombatBridge.GuestPlayerStopped) return;
        if (__runOriginal)
        {
            scaleUnexpected++;
            return;
        }
        if (__originalMethod.Name == nameof(AdjustScaleJ.Show)) scaleShowsSkipped++;
        else scaleUpdatesSkipped++;
        if (scaleUpdatesSkipped + scaleShowsSkipped == 1)
            Record("scaleGuard", new { __originalMethod.Name, skipped = true });
    }

    private static void Capturing(HeroPairSession __instance, out int __state)
    {
        __state = __instance.Store.Lines.Count;
        if (disconnect) captureCalls++;
    }

    private static void Captured(HeroPairSession __instance, int __state, string? operation, bool atomic)
    {
        if (__instance.Store.Lines.Count != __state)
        {
            if (disconnect) captures++;
            Record("Capture", new { operation, atomic, from = __state, to = __instance.Store.Lines.Count });
        }
    }

    private static void Closing(HeroPairSession __instance, HeroRun run)
    {
        closeCalls++;
        Record("queueClose", new { captureCalls, captures, closeCalls, __instance.Store.Head,
            run.PairBoundary.ActiveAttempt, shouldCapture = run.PairBoundary.ShouldCaptureOnClose() });
    }

    private static void Prepared(bool __result) => Record("PrepareBattleFacts", new { ready = __result });

    // The boss-only driver cannot clear Marisa's clone phase. Use the other
    // normal first-group route, following HeroEndgameTest.PickMarisa.
    private static void PickFirstRoute()
    {
        if (CoopSession.Hero is not { Level: -1 } run) return;
        bool second = disconnect && run.Shared.Out.Count == 1;
        if (run.Shared.Out.Count != 0 && !second) return;
        var cfg = BaseSingleTon<ConfigManager>.Instance;
        var award = cfg.cfgHeroModeLevelAward[reviewAward != 0 ? reviewAward : extendedRoute ? 3 : second ? 2 : 1];
        var data = run.Shared;
        if (extendedRoute)
        {
            var effect = HoreModeSettings.Instance.Data3s[5];
            Check(award.taskID == 10002 && cfg.cfgTask[award.taskID].levels.Contains(5003) &&
                (int)effect.Type == 70 && !effect.Levels.Contains(award.taskID), "Youmu encounter route");
        }
        if (second)
        {
            Check(award.id == 2 && award.taskID == 10001 && cfg.cfgTask[award.taskID].levels.Contains(5002),
                "6g-cut Marisa award and task");
            data.CurData3 = -1;
            Record("pinSecond", new { award.id, award.taskID, data.CurData3 });
        }
        data.History[data.History.Count - 1] = award.id;
        data.CurDataIndex = award.id;
        data.CurTaskID = award.taskID;
    }

    // LevelSelected.Depart rolls the encounter after NextLevel has committed
    // the task. Pin that roll and let the native CurData3 setter assign it.
    private static void PickFirstEncounter(ref HoreModeSettings.Data3 __result)
    {
        if (CoopSession.Hero is { Level: -1 } run && run.Shared.CurTaskID == 10002 &&
            run.Shared.Out.Count == 0)
            __result = HoreModeSettings.Instance.Data3s[5];
    }

    internal static void Record(string name, object data)
    {
        var run = CoopSession.Hero;
        if (run != null) observed = run;
        var entry = new { name, frame = Time.frameCount, ticks = Stopwatch.GetTimestamp(),
            phase = run?.Camp.Phase.ToString(), diverged = run?.PairBoundary.Diverged, data };
        Plugin.Log.LogInfo("PHASE6OBS " + JsonConvert.SerializeObject(entry));
    }

    private static object Snapshot(PlayerData d) => new
    {
        d.QUniID1, d.EUniID1, d.ShootUniID1, knapsackCount = d.CurKnapsack?.Count,
        d.HeroHp, d.HeroLevel, cap = d.勇者模式等级上限, alternateCap = d.勇者模式等级上限1,
        d.CurDataIndex, d.CurTaskID, d.CurData3
    };

    private static void Grant(MethodBase __originalMethod)
    {
        if (CoopSession.Hero is not HeroRun run) return;
        var gate = run.FirstGrants;
        string name = __originalMethod.Name switch
        {
            "Publish" => "Fighting",
            "AAA" => gate.HostGrantDone ? "AAA.P2" : "AAA.P1",
            _ => __originalMethod.Name
        };
        if (effects && name == nameof(HeroFirstGrantBarrier.CompleteGuestGrant)) WorldEffects.Equip();
        Record(name, new { gate.PendingFirstGrants, gate.HostGrantDone, gate.GuestGrantDone,
            gate.DeferredBattleLevel, P1 = Snapshot(run.Personal(1)), P2 = Snapshot(run.Personal(2)) });
    }

    private static void Publish(HeroCamp __instance)
    {
        if (__instance.Phase != CampPhase.Fighting || fighting) return;
        fighting = true;
        Grant(AccessTools.Method(typeof(HeroCamp), nameof(HeroCamp.Publish)));
    }

    private static void BeforeAdopt(HeroPairStore __instance, out int __state) => __state = __instance.Lines.Count;

    private static void Revision(HeroPairStore __instance, int __state)
    {
        for (int index = __state; index < __instance.Lines.Count; index++)
        {
            // Adopt validates the journal lines. A guest can receive several revisions in one batch.
            string line = __instance.Lines[index];
            var c = index == __instance.Lines.Count - 1 ? __instance.Current :
                JsonConvert.DeserializeObject<HeroPairCommit>(line.Substring(65));
            if (c == null) continue;
            var basis = c.Open ?? c.Final?.Basis;
            Record("adopt", new { c.Revision, c.Operation, Head = line.Substring(0, 64), __instance.DurableRevision,
                attempt = basis?.Attempt, run = basis?.Run, basisPhase = basis?.Phase, level = basis?.Level,
                ending = basis?.Ending?.Reason });
            if (twoBattles && basis?.Rewards != null && basis.Phase == "reward")
                Record("offers", new { c.Revision, c.Operation, offers = basis.Rewards.Select(r => new {
                    r.Choice, r.Step, r.Finished, r.Wallet, r.EquipPrompt, r.ExtraItem, r.Notices }).ToArray() });
        }
    }

    // Persist can run off the Unity thread. Only read managed fields and queue the result.
    private static void Persist(string end, (long ticks, CampPhase? phase) __state)
    {
        var run = observed;
        writes.Enqueue(new { end, start = __state.ticks, startPhase = __state.phase?.ToString(), finish = Stopwatch.GetTimestamp(),
            phase = run?.Camp.Phase.ToString(), diverged = run?.PairBoundary.Diverged });
    }

    private static void StartWrite(out (long ticks, CampPhase? phase) __state) =>
        __state = (Stopwatch.GetTimestamp(), observed?.Camp.Phase);

    private static void Calc(JieSuan_Temp __instance, out int __state) => __state = __instance.PropAward;

    private static void Calculated(JieSuan_Temp __instance, int __state, List<int> __result)
    {
        if (HeroOwnerScope.ActiveOwner is not { } owner || before.ContainsKey(owner.OwnerId)) return;
        int id = owner.OwnerId;
        var d = owner.Run.Personal(id);
        before.Add(id, (d.CoinInner, d.CoinTotal));
        var row = BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[d.CurDataIndex];
        var settings = HoreModeSettings.Instance;
        var input = new HeroBreakdownInput(row.id, row.levelAward, row.hitTimesAward, row.noHitAward,
            row.noAttackAward, row.timeAward, settings.HitMinus, d.局内代币获取倍率, d.遭遇的的金币奖励倍率,
            settings.CurData3.Award, BaseSingleTon<BattleManager>.Instance.UsedTime, __instance.Inv,
            __instance.TotalTime, d.MultiplyingPower);
        var facts = new HeroBattleFacts { HitTimes = Player.HitTimes, AllStageNoHit = Player.AllStageNoHit,
            AllStageNoKill = Player.AllStageNoKill, HeroPropAward = __state };
        var expected = HeroRewardMath.ComputeBreakdown(input, facts);
        // HeroBreakdownInput has internal fields, which Json.NET skips by default.
        var inputs = new
        {
            input.AwardRowId, input.LevelAward, input.HitTimesAward, input.NoHitAward,
            input.NoAttackAward, input.TimeAward, input.HitMinus, input.CoinRate,
            input.EncounterCoinRate, input.EncounterAward, input.UsedTime, input.InvTime,
            input.TotalTime, input.MultiplyingPower
        };
        if (smoke) CombatSmoke.CalcMatch(__result.Count == 7 && expected.SequenceEqual(__result) && HeroOwnerScope.ActiveFacts != null);
        Record("Calc", new { id, d.CurData3, ambientCurData3 = BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data.CurData3,
            ambientAward = settings.CurData3.Award, scope = HeroOwnerScope.ActiveFacts != null ? "facts" : "actor",
            input = inputs, facts = new { facts.HitTimes, facts.AllStageNoHit, facts.AllStageNoKill,
            facts.HeroPropAward }, native = __result, expected, equal = expected.SequenceEqual(__result),
            d.CoinInner, d.CoinTotal });
    }

    private static void BeforeComplete(out string? __state)
    {
        var basis = NetworkSession.Instance?.Pair?.Store.Current?.Open;
        __state = basis?.Phase == "battle" ? basis.Attempt : null;
    }

    private static void Paid(HeroRun run, string? __state)
    {
        var pair = NetworkSession.Instance?.Pair;
        if (__state == null || pair?.Store.Current is not { } current || current.Operation != "win/" + __state ||
            current.Open?.Attempt != __state || current.Open.Rewards is not { Length: 2 } rewards) return;
        foreach (var id in before.Keys)
        {
            var d = run.Personal(id);
            var reward = rewards[pair.Owner(id)];
            var payout = HeroRewardMath.ComputeWalletPayout(reward.Breakdown, reward.Multiplier, d.局内代币获取倍率);
            int inner = d.CoinInner - before[id].Inner;
            int total = d.CoinTotal - before[id].Total;
            if (smoke) CombatSmoke.WalletMatch(inner == payout.WalletDelta && total == payout.CoinTotalDelta &&
                reward.Coins == total && reward.Wallet == d.CoinInner);
            Record("payout", new { id, reward.Multiplier, reward.Breakdown, coinRate = d.局内代币获取倍率,
                d.CoinInner, d.CoinTotal, inner, total, payout.TotalDisplay,
                payout.WalletDelta, payout.CoinTotalDelta, reward.Coins, reward.Wallet,
                equal = inner == payout.WalletDelta && total == payout.CoinTotalDelta &&
                    reward.Coins == total && reward.Wallet == d.CoinInner });
        }
    }

    internal static class TweenTrace
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DG.Tweening.Tween, object> origins = new();
        private static readonly HeroGuestCombatGate gate =
            (HeroGuestCombatGate)AccessTools.Field(typeof(HeroDualCombatBridge), "guestGate").GetValue(null);

        private sealed class Origin
        {
            public int createdFrame = Time.frameCount;
            public string? createdPhase = CoopSession.Hero?.Camp.Phase.ToString();
            public uint? createdEpoch = NetworkSession.Instance?.Epoch;
            public string createdGuestState = gate.State.ToString();
            public bool createdStopped = HeroDualCombatBridge.GuestPlayerStopped;
            public string? targetType, targetName, targetPath;
            public int? instanceId;
            public string[] stack = Array.Empty<string>();

            public void Identify(object? target)
            {
                targetType = target?.GetType().FullName;
                if (target is not UnityEngine.Object obj || !obj) return;
                targetName = obj.name;
                instanceId = obj.GetInstanceID();
                var node = obj is Component c ? c.transform : (obj as GameObject)?.transform;
                if (!node) return;
                var names = new Stack<string>();
                for (; node; node = node!.parent) names.Push(node!.name);
                targetPath = string.Join("/", names);
            }
        }

        private static void Added(DG.Tweening.Tween t)
        {
            var origin = new Origin();
            origin.Identify(t.target);
            var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
            origin.stack = frames.Where(frame =>
            {
                var method = frame.GetMethod();
                var assembly = method?.DeclaringType?.Assembly;
                // Harmony dynamic wrappers can have no declaring type.
                return method != null && (assembly == null || assembly == typeof(Player).Assembly ||
                    assembly == typeof(TweenTrace).Assembly || assembly == typeof(DG.Tweening.Tween).Assembly);
            }).Take(20).Select(frame =>
            {
                var method = frame.GetMethod()!;
                return $"{method.DeclaringType?.FullName}.{method.Name} IL={frame.GetILOffset()} native={frame.GetNativeOffset()}";
            }).ToArray();
            origins.Remove(t); // pooled tweens can be reused
            origins.Add(t, origin);
        }

        // ShortcutExtensions sets the target after TweenManager registration.
        // Save the live hierarchy now, without retaining a Unity object.
        private static void TargetCreated(Transform __0, DG.Tweening.Tween __result)
        {
            if (__result != null && origins.TryGetValue(__result, out var value))
                ((Origin)value).Identify(__0);
        }

        private static void SafeMode(object __0, DG.Tweening.Tween? __1)
        {
            var tween = __1;
            object? value = null;
            if (tween != null) origins.TryGetValue(tween, out value);
            var created = value as Origin;
            var target = tween?.target;
            var getter = tween == null ? null : AccessTools.Field(tween.GetType(), "getter")?.GetValue(tween) as Delegate;
            Record("tweenSafeMode", new {
                message = __0?.ToString(), targetType = target?.GetType().FullName ?? created?.targetType,
                targetName = target is UnityEngine.Object obj && obj ? obj.name : created?.targetName,
                targetPath = created?.targetPath, targetDestroyed = target is UnityEngine.Object unity && !unity,
                getter = getter == null ? null : getter.Method.DeclaringType?.FullName + "." + getter.Method.Name,
                created, currentPhase = CoopSession.Hero?.Camp.Phase.ToString(), currentEpoch = NetworkSession.Instance?.Epoch,
                currentGuestState = gate.State.ToString(), guestPlayerStopped = HeroDualCombatBridge.GuestPlayerStopped
            });
        }

        internal static void Install(Harmony harmony)
        {
            var tween = typeof(DG.Tweening.Tween);
            var add = AccessTools.Method(tween.Assembly.GetType("DG.Tweening.Core.TweenManager"), "AddActiveTween", new[] { tween });
            var error = AccessTools.Method(typeof(DG.Tweening.Core.Debugger), "LogSafeModeCapturedError", new[] { typeof(object), tween });
            harmony.Patch(add, prefix: new HarmonyMethod(typeof(TweenTrace), nameof(Added)));
            harmony.Patch(error, prefix: new HarmonyMethod(typeof(TweenTrace), nameof(SafeMode)));
            foreach (var size in new[] { typeof(Vector3), typeof(float) })
                harmony.Patch(AccessTools.Method(typeof(DG.Tweening.ShortcutExtensions), "DOScale",
                    new[] { typeof(Transform), size, typeof(float) }), postfix: new HarmonyMethod(typeof(TweenTrace), nameof(TargetCreated)));
            foreach (var name in new[] { "DOMove", "DOLocalMove" })
                harmony.Patch(AccessTools.Method(typeof(DG.Tweening.ShortcutExtensions), name,
                    new[] { typeof(Transform), typeof(Vector3), typeof(float), typeof(bool) }),
                    postfix: new HarmonyMethod(typeof(TweenTrace), nameof(TargetCreated)));
            Record("tweenTraceInstalled", new { add = add.ToString(), error = error.ToString(), module = tween.Module.ModuleVersionId });
        }
    }

    // The smoke driver only controls local input, position and protection.
    // All shot, credit, contact and result observations below read the live path.
    private static class CombatSmoke
    {
        private static readonly Type sync = typeof(HeroDualCombatSync);
        private static readonly FieldInfo mirror = AccessTools.Field(sync, "mirror");
        private static readonly FieldInfo replicas = AccessTools.Field(typeof(WorldReplication), "replicas");
        private static readonly Type entity = AccessTools.Inner(typeof(WorldReplication), "Entity");
        private static readonly FieldInfo kind = AccessTools.Field(entity, "Kind");
        private static readonly FieldInfo nodes = AccessTools.Field(entity, "Nodes");
        private static readonly FieldInfo renderer = AccessTools.Field(AccessTools.Inner(typeof(WorldReplication), "VisualNode"), "Renderer");
        private static readonly FieldInfo markers = AccessTools.Field(typeof(PlayerMarkers), "markers");
        private static readonly FieldInfo windowFocus = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
        private static Spine.Unity.SkeletonAnimation? seenMirror;
        private static bool driving, seeking, shooting;
        private static int p1Shots, shotsSent, proxies, peerDamage, echoChecks, echoes, credits, hits, receivedHits, nativeHits;
        private static float damage;
        private static Bullet? contact;
        private static uint contactLife, bulletHitId;
        private static uint receivingHitId, nativeHitId;
        private static float hpBeforeHit;
        private static int countBeforeHit;
        private static bool blockable, recycled;
        private static int realGuest78HitTimes = -1, allStageNoHit = -1;
        private static int calcMatches, walletMatches;
        private static bool sightPassed, shotPassed, hitPassed;

        private static int updates, canRead, hasInput, fired, startShoot, spawnBulletSync, initialized, localShots, attempts, rejections;
        private static bool guestRevived, revivalPassed, finalAlive;
        private static double stagedAt;
        private static uint reviveSent;
        private static HeroGuestCombatGate Gate =>
            (HeroGuestCombatGate)AccessTools.Field(typeof(HeroDualCombatBridge), "guestGate").GetValue(null);

        private static void ShootUpdate(PlayerShoot __instance, bool __runOriginal)
        {
            if (!shooting || !__runOriginal) return;
            updates++;
            if (updates == 1) Gates("shootUpdate", __instance);
        }

        private static void Gates(string name, PlayerShoot shoot)
        {
            var battle = BaseSingleTon<BattleManager>.Instance;
            var p = Player.Instance;
            var target = NetworkSession.Instance!.World.BossPosition;
            Record(name, new { battle.IsIntermission, battle.BattleBefore, battle.BattleAfter,
                Player.CanShoot, Player.CanLevelShoot, Player.CanFukaShoot, Player.PlayerCantOprate,
                Player.IsPerformancing, Player.InTheInteraction, Player.IsShooting, p.CantOparate, p.CanFly, p.CanSprint,
                CanReadShootInput = (bool)AccessTools.PropertyGetter(typeof(PlayerShoot), "CanReadShootInput").Invoke(shoot, null),
                HasShootInput = (bool)AccessTools.PropertyGetter(typeof(PlayerShoot), "HasShootInput").Invoke(shoot, null),
                InputMgr.AcceptsBackgroundInput, InputMgr.IsKeyboard, InputMgr.m_Focus, InputMgr.ShootKeyboard,
                aimX = InputMgr.ShootGamepad.x, aimY = InputMgr.ShootGamepad.y, Application.isFocused,
                state = Player.CurrentState?.State.ToString(), x = p.transform.position.x, y = p.transform.position.y,
                bossX = target.x, bossY = target.y, p.CurLevel, weapon = shoot.CurLevel.ToString() });
        }

        private static void ReadInput(bool __result)
        {
            if (shooting && __result) canRead++;
        }

        private static void ShootInput(bool __result)
        {
            if (shooting && __result) hasInput++;
        }

        private static void Fired(float __0, bool __runOriginal)
        {
            if (!shooting || !__runOriginal) return;
            if (++fired == 1) Record("reallyShoot", new { angle = __0, Player.CanLevelShoot });
        }

        private static void Started(Emitter __instance, bool __runOriginal)
        {
            if (driving && __runOriginal && __instance._userType == EmitterUserType.Player) startShoot++;
        }

        private static void SpawnRequested(BulletEmitter __7, bool __runOriginal)
        {
            if (driving && __runOriginal && __7 && __7._userType == EmitterUserType.Player) spawnBulletSync++;
        }

        private static void Initialized(Bullet __instance, bool __runOriginal)
        {
            if (!driving || __instance.isFromEnemy || !__runOriginal) return;
            if (++initialized == 1) Record("bulletInit", new { __instance.name, __instance.Damage, __instance.Exp,
                __instance.Velocity, __instance.LifecycleVersion });
        }

        private static void LocalShot(Bullet bullet)
        {
            if (!driving || bullet.isFromEnemy) return;
            if (++localShots == 1) Record("localShot", new { pending = ((ICollection)Field("pendingShots")).Count,
                HeroDualCombatBridge.GuestLocalCombatActive, bullet.isDestoryed });
        }

        private static void AfterReceive()
        {
            receivingHitId = 0;
            if (!driving || guestRevived || (uint)Field("lifeSeq") != 2) return;
            guestRevived = true;
            var actor = ActorContexts.Actors.Single();
            var p = actor.Player;
            var at = p.transform.position;
            revivalPassed = !actor.Dead && !p.IsDie && p.CurHP == 1 && HeroDualCombatBridge.GuestLocalCombatActive &&
                Gate.State == GuestCombatState.Fighting && !HeroDualCombatBridge.TeamDown && Player.CanShoot;
            Record("guestRevived", new { actor.Dead, p.CurHP, at.x, at.y, lifeSeq = (uint)Field("lifeSeq"),
                gate = Gate.State.ToString(), HeroDualCombatBridge.GuestLocalCombatActive, HeroDualCombatBridge.TeamDown,
                Player.CanShoot, Player.HitTimes, Player.AllStageNoHit, revivalPassed });
        }

        private static void Staged(HeroRun run, HeroBattleResultPacket packet)
        {
            if (!driving || !packet.Dead || !HeroDualCombatBridge.DownedGuestSubmitted) return;
            stagedAt = Time.realtimeSinceStartupAsDouble;
            Record("downedHandover", new { stagedAt, run.PairBoundary.P2Submitted, HeroDualCombatBridge.TeamDown,
                hostDead = ActorContexts.Primary!.Dead, hasFacts = run.BattleFacts[1] != null });
        }

        private static IEnumerator Revival(NetworkSession room, CoopActor actor)
        {
            if (room.Host)
            {
                float until = Time.realtimeSinceStartup + 32;
                while (Time.realtimeSinceStartup < until && (reviveSent != 2 ||
                    ((HeroPeerPosePacket)Field("pose")).LifeSeq != 2 || HeroDualCombatSync.RemoteDead)) yield return null;
                var fresh = (HeroPeerPosePacket)Field("pose");
                var run = CoopSession.Hero!;
                bool cleared = !HeroDualCombatBridge.DownedGuestSubmitted &&
                    !run.PairBoundary.P2Submitted && run.BattleFacts[1] == null && run.PairBoundary.Diverged;
                revivalPassed = !actor.Dead && !HeroDualCombatBridge.TeamDown && cleared && reviveSent == 2 &&
                    fresh.LifeSeq == 2 && !fresh.Dead && fresh.Hp == 1 && !HeroDualCombatSync.RemoteDead;
                Record("revivedPose", new { fresh.LifeSeq, fresh.Dead, fresh.Hp, fresh.PosX, fresh.PosY,
                    HeroDualCombatBridge.TeamDown, hostDead = actor.Dead, cleared, revivalPassed });
                Mark("smokeResumed");
            }
            else
            {
                // Allow the native hit animation to finish before triggering a separate death.
                yield return new WaitForSecondsRealtime(2.2f);
                using (actor.Enter())
                {
                    actor.Player.InvincibleTime = actor.Player.SpecialInvincibleTime = 0;
                    actor.Player.Invincible = false;
                    actor.Player.DieFun();
                }
                Record("soloDeath", new { actor.Dead, HeroDualCombatBridge.TeamDown, Player.HitTimes });
                yield return Wait("host observed resumed P2", () => Seen("smokeResumed"), 40);
            }
        }



        internal static void Install(Harmony harmony, bool host)
        {
            HarmonyMethod Hook(string name) => new(typeof(CombatSmoke), name);
            harmony.Patch(AccessTools.Method(sync, "Send"), postfix: Hook(nameof(Sent)));
            harmony.Patch(AccessTools.Method(sync, "Tick"), prefix: Hook(nameof(Protect)));
            if (host)
            {
                harmony.Patch(AccessTools.Method(typeof(Bullet), nameof(Bullet.InitFinish)), postfix: Hook(nameof(Spawned)));
                harmony.Patch(AccessTools.Method(typeof(WorldReplication), "Track"), postfix: Hook(nameof(Tracked)));
                harmony.Patch(AccessTools.Method(typeof(HeroDualCombatBridge), "AcceptResult"), postfix: Hook(nameof(Staged)));
                harmony.Patch(AccessTools.Method(typeof(Boss), nameof(Boss.Hit)), Hook(nameof(BeforeHit)), Hook(nameof(AfterHit)));
                harmony.Patch(AccessTools.Method(typeof(HeroProxyHitFilter), "Enter"), postfix: Hook(nameof(Entered)));
                harmony.Patch(AccessTools.Method(typeof(Bullet), nameof(Bullet.OnRecycle)), prefix: Hook(nameof(Recycling)));
            }
            else
            {
                harmony.Patch(AccessTools.Method(sync, "Receive"), Hook(nameof(Receiving)), Hook(nameof(AfterReceive)));
                harmony.Patch(AccessTools.Method(typeof(PlayerShoot), "OnUpdate"), postfix: Hook(nameof(ShootUpdate)));
                harmony.Patch(AccessTools.PropertyGetter(typeof(PlayerShoot), "CanReadShootInput"), postfix: Hook(nameof(ReadInput)));
                harmony.Patch(AccessTools.PropertyGetter(typeof(PlayerShoot), "HasShootInput"), postfix: Hook(nameof(ShootInput)));
                harmony.Patch(AccessTools.Method(typeof(PlayerShoot), "ReallyShoot", new[] { typeof(float) }), postfix: Hook(nameof(Fired)));
                harmony.Patch(AccessTools.Method(typeof(Emitter), nameof(Emitter.StartShoot)), postfix: Hook(nameof(Started)));
                harmony.Patch(AccessTools.Method(typeof(AssetUtil), nameof(AssetUtil.SpawnBulletSync)), postfix: Hook(nameof(SpawnRequested)));
                harmony.Patch(AccessTools.Method(typeof(Bullet), nameof(Bullet.InitFinish)), postfix: Hook(nameof(Initialized)));
                harmony.Patch(AccessTools.Method(sync, "LocalShot"), postfix: Hook(nameof(LocalShot)));
                harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.Hit)), prefix: Hook(nameof(NativeHit)));
                harmony.Patch(AccessTools.Method(typeof(RemoteShootFocus), "Focused"), postfix: Hook(nameof(Focus)));
            }
        }

        private static void Protect(NetworkSession room, HeroRun run)
        {
            if (run.Camp.Phase != CampPhase.Fighting || ActorContexts.Primary is not { Dead:false } actor || !actor.Player) return;
            using var scope = actor.Enter();
            if (!seeking) actor.Player.InvincibleTime = room.Host ? 3 : .35f;
            if (room.Host) GameInput.Apply(new GameInput { MouseAim = true });
        }

        private static void Focus(ref bool __result)
        {
            if (shooting) __result = true;
        }

        private static void Spawned(Bullet __instance)
        {
            if (!driving || __instance.isFromEnemy) return;
            if (!HeroDualCombatSync.IsProxy(__instance.gameObject)) { p1Shots++; return; }
            proxies++;
            if (proxies == 1) Record("proxySpawn", new { type = (int)__instance.BulletType, __instance.Damage,
                __instance.Exp, __instance.Velocity, __instance.LifecycleVersion });
        }

        private static void Tracked(WorldReplication __instance, GameObject root, EntityKind kind)
        {
            if (!driving || kind != EntityKind.Bullet || !HeroDualCombatSync.IsProxy(root)) return;
            echoChecks++;
            var native = (IDictionary)AccessTools.Field(typeof(WorldReplication), "native").GetValue(__instance);
            if (native.Contains(root.GetInstanceID())) echoes++;
        }

        private static void BeforeHit(Boss __instance, out float __state) =>
            __state = driving && HeroDualCombatSync.PeerContact ? __instance.CurHP : -1;

        private static void AfterHit(Boss __instance, float __state)
        {
            if (__state <= 0 || !__instance || __instance.CurHP >= __state) return;
            peerDamage++;
            damage += __state - __instance.CurHP;
            if (peerDamage == 1) Record("proxyDamage", new { before = __state, after = __instance.CurHP,
                HeroDualCombatSync.PeerContact, p1Exp = ActorContexts.Primary!.Player.CurExp });
        }

        private static void Entered(int collider, uint lifetime, bool __result)
        {
            if (!driving || !__result) return;
            var source = ((List<Collider2D>)Field("overlaps")).First(c => c && c.GetInstanceID() == collider);
            var bullet = source.GetComponentInParent<Bullet>();
            contact = bullet && bullet.isFromEnemy && bullet.LifecycleVersion == lifetime ? bullet : null;
            if (contact)
            {
                contactLife = lifetime;
                blockable = contact!.CanBeBlockByPlayer;
                recycled = false;
            }
            var pose = (HeroPeerPosePacket)AccessTools.Field(sync, "pose").GetValue(null);
            Record("contactEdge", new { collider, source.name, source.tag, source.gameObject.layer, source.isTrigger,
                lifetime, enemyBullet = contact != null, bullet = contact?.name,
                blockable = contact && blockable, pose.CoreX, pose.CoreY, pose.CoreRadius, pose.Invincible, pose.InvincibleTime });
        }

        private static void Recycling(Bullet __instance)
        {
            if (driving && __instance == contact && __instance.LifecycleVersion == contactLife)
            {
                recycled = true;
                Record("enemyRecycled", new { bulletHitId, contactLife });
            }
        }

        private static void Sent(HeroPeerAction a, bool __result)
        {
            if (!driving) return;
            if (a.Kind == HeroCombatSyncKind.PeerShot)
            {
                attempts++;
                if (!__result && ++rejections == 1)
                    Record("shotRejected", new { a.ShotId, a.BulletType, a.Angle, a.Speed, a.Damage, a.Exp, a.DamageRate, a.Scale });
            }
            if (!__result) return;
            if (a.Kind == HeroCombatSyncKind.PeerRevive)
            {
                reviveSent = a.LifeSeq;
                var host = ActorContexts.Primary!.Player.transform.position;
                Record("peerRevive", new { a.LifeSeq, a.PosX, a.PosY, a.Hp, hostX = host.x, hostY = host.y,
                    elapsedSinceStaging = Time.realtimeSinceStartupAsDouble - stagedAt, HeroDualCombatBridge.TeamDown });
            }
            if (a.Kind == HeroCombatSyncKind.PeerShot && ++shotsSent == 1)
                Record("shotSent", new { a.Epoch, a.LifeSeq, a.ShotId, a.BulletType, a.PosX, a.PosY, a.Angle, a.Speed, a.Exp, a.Damage });
            if (a.Kind == HeroCombatSyncKind.PeerCredit && a.ShotId <= 4)
                Record("creditSent", new { a.ShotId, a.Exp });
            if (a.Kind == HeroCombatSyncKind.PeerHit)
            {
                hits++;
                if (contact)
                {
                    bulletHitId = a.HitId;
                    Mark("smokeBullet" + bulletHitId);
                }
                Record("peerHitSent", new { a.Epoch, a.LifeSeq, a.HitId, a.Amount, a.InstantKill,
                    kind = a.HitKind.ToString(), enemyBullet = contact != null });
            }
        }

        private static void Receiving(NetworkSession room, Message type, LiteNetLib.Utils.NetDataReader reader)
        {
            if (!driving || type != Message.HeroCombatSync) return;
            var copy = new byte[reader.AvailableBytes];
            Buffer.BlockCopy(reader.RawData, reader.Position, copy, 0, copy.Length);
            if (!HeroCombatSyncCodec.Read(new LiteNetLib.Utils.NetDataReader(copy), room.Epoch, (uint)Field("lifeSeq"), out var a)) return;
            if (a.Kind == HeroCombatSyncKind.PeerRevive)
                Record("reviveReceived", new { a.LifeSeq, a.PosX, a.PosY, a.Hp, beforeGate = Gate.State.ToString(),
                    HeroDualCombatBridge.GuestLocalCombatActive });
            if (a.Kind == HeroCombatSyncKind.PeerCredit && ++credits <= 4)
                Record("creditReceived", new { a.ShotId, a.Exp });
            if (a.Kind == HeroCombatSyncKind.PeerHit)
            {
                receivingHitId = a.HitId;
                nativeHitId = 0;
                receivedHits++;
                Record("peerHitReceived", new { a.HitId, a.Amount, a.InstantKill });
            }
        }

        private static void NativeHit(Collider2D collision, int damage)
        {
            if (!seeking || collision != null || receivingHitId == 0) return;
            nativeHitId = receivingHitId;
            hpBeforeHit = Player.Instance.CurHP;
            countBeforeHit = Player.HitTimes;
            nativeHits++;
            Record("nativeHit", new { nativeHitId, damage, Player.HitTimes, Player.Instance.CurHP, Player.Instance.Invincible });
        }

        internal static void Result(byte[] bytes)
        {
            var packet = HeroCombatWire.ReadResult(bytes);
            realGuest78HitTimes = packet.Facts.HitTimes;
            allStageNoHit = packet.Facts.AllStageNoHit;
            finalAlive = !packet.Dead && packet.FinalHp > 0;
            Record("guest78", new { packet.Epoch, packet.Attempt, packet.Dead, realGuest78HitTimes, allStageNoHit, packet.FinalHp, packet.FinalExp });
        }

        internal static void CalcMatch(bool match) { if (match) calcMatches++; }
        internal static void WalletMatch(bool match) { if (match) walletMatches++; }


        private static object Field(string name) => AccessTools.Field(sync, name).GetValue(null);

        private static Vector2? NearestBullet(WorldReplication world, Vector2 center)
        {
            Vector2? nearest = null;
            float distance = float.MaxValue;
            foreach (var item in ((IDictionary)replicas.GetValue(world)).Values)
            {
                if ((EntityKind)kind.GetValue(item) != EntityKind.Bullet) continue;
                foreach (var node in (Array)nodes.GetValue(item))
                {
                    if (node == null || renderer.GetValue(node) is not Renderer r ||
                        !r || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    Vector2 at = r.bounds.center;
                    float gap = (at - center).sqrMagnitude;
                    if (gap < distance && Vector2.Distance(at, world.BossPosition) > 1.5f)
                    {
                        distance = gap;
                        nearest = at;
                    }
                }
            }
            return nearest;
        }

        internal static IEnumerator Run(NetworkSession room)
        {
            if (!room.Host) yield return Wait("P2 controls", () => Gate.State == GuestCombatState.Fighting);
            driving = true;
            var actor = ActorContexts.Actors.Single();
            var player = actor.Player;
            if (room.Host)
            {
                float deadline = Time.realtimeSinceStartup + 10;
                while (Time.realtimeSinceStartup < deadline && (!HeroDualCombatSync.Anchor.HasValue ||
                    mirror.GetValue(null) == null)) yield return null;
                yield return new WaitForSecondsRealtime(.35f);
                var initial = HeroDualCombatSync.Anchor;
                Mark("smokePose");
                yield return Wait("P2 moved", () => Seen("smokeMoved"));
                yield return new WaitForSecondsRealtime(.4f);
                bool Visible()
                {
                    var group = ((CanvasGroup[])markers.GetValue(null))[1];
                    return group && group.gameObject.activeInHierarchy && group.alpha > 0 &&
                        group.GetComponentInParent<Canvas>().isActiveAndEnabled;
                }
                deadline = Time.realtimeSinceStartup + 3;
                while (!Visible() && Time.realtimeSinceStartup < deadline) yield return null;
                var anchor = HeroDualCombatSync.Anchor;
                var pose = (HeroPeerPosePacket)Field("pose");
                seenMirror = mirror.GetValue(null) as Spine.Unity.SkeletonAnimation;
                var marker = ((CanvasGroup[])markers.GetValue(null))[1];
                var hud = room.World.Hud.Players[1];
                bool hasPeerPose = pose.Epoch == room.Epoch && pose.LifeSeq == 1 && !pose.Dead;
                bool mirrorActive = seenMirror && seenMirror!.gameObject.activeInHierarchy;
                int colliders = mirrorActive ? seenMirror!.GetComponentsInChildren<Collider2D>(true).Length : -1;
                bool markerPresent = marker && mirrorActive && PlayerMarkers.TestRenderer(2) == seenMirror!.GetComponent<Renderer>();
                float error = mirrorActive && anchor.HasValue ? Vector2.Distance(seenMirror!.transform.position, anchor.Value) : -1;
                sightPassed = hasPeerPose && initial.HasValue && anchor.HasValue &&
                    Vector2.Distance(initial.Value, anchor.Value) > .1f && error >= 0 && error < .5f &&
                    colliders == 0 && markerPresent && Visible() && hud.Hp > 0 && hud.MaxHp > 0 && hud.Hp == pose.Hp && hud.MaxHp == pose.MaxHp;
                Record("mirror", new { HasPeerPose = hasPeerPose, HasPeerAnchor = anchor.HasValue,
                    initialX = initial?.x, initialY = initial?.y, anchorX = anchor?.x, anchorY = anchor?.y,
                    pose.PosX, pose.PosY, pose.Hp, pose.MaxHp, mirrorActive, colliders, error, markerPresent,
                    markerVisible = Visible(), PlayerMarkers.Arrows, hostX = player.transform.position.x, hostY = player.transform.position.y,
                    cameraX = Camera.main.transform.position.x, cameraY = Camera.main.transform.position.y,
                    hudP2Hp = hud.Hp, hudP2MaxHp = hud.MaxHp, sightPassed });

                yield return Wait("boss vulnerable", () => Boss.Instance && Boss.Instance.InCombat &&
                    !Boss.Instance.Invincible && !Boss.Instance.InvincibleStage && Boss.Instance.CurHP > 0 && Time.timeScale > 0);
                var boss = Boss.Instance;
                var bossHpBefore = boss.CurHP;
                var p1ExpBefore = player.CurExp;
                Record("fireReady", new { bossHpBefore, p1ExpBefore, player.InvincibleTime });
                Mark("smokeFire");
                var native = (IDictionary)AccessTools.Field(typeof(WorldReplication), "native").GetValue(room.World);
                var active = (IDictionary)Field("hostPeerShots");
                while (!Seen("smokeFired"))
                {
                    foreach (Bullet bullet in active.Keys)
                    {
                        if (!bullet) continue;
                        echoChecks++;
                        if (native.Contains(bullet.gameObject.GetInstanceID())) echoes++;
                    }
                    yield return null;
                }
                var bossHpAfter = boss.CurHP;
                var p1ExpAfter = player.CurExp;
                shotPassed = proxies > 0 && p1Shots == 0 && peerDamage > 0 && bossHpAfter < bossHpBefore &&
                    p1ExpAfter == p1ExpBefore && echoChecks > 0 && echoes == 0;
                Record("hostShots", new { bossHpBefore, bossHpAfter, p1ExpBefore, p1ExpAfter, p1Shots,
                    proxyShotsSpawned = proxies, peerDamage, damage, echoChecks, echoes, shotPassed });
                Mark("smokeSeek");
                yield return Wait("P2 hit probe", () => Seen("smokeHit"));
                hitPassed = hits > 0 && bulletHitId > 0 && Seen("smokeDamage" + bulletHitId) && (!blockable || recycled);
                Record("hostHit", new { proxyHitsSent = hits, bulletHitId, blockable, recycled, hitPassed });
                Mark("smokeDone");
            }
            else
            {
                yield return Wait("pose baseline", () => Seen("smokePose"));
                var start = player.transform.position;
                var direction = start.x < Camera.main.transform.position.x ? Vector3.right : Vector3.left;
                float end = Time.realtimeSinceStartup + .35f;
                while (Time.realtimeSinceStartup < end)
                {
                    HeroPlaytestTest.At(actor, Vector3.MoveTowards(player.transform.position, start + direction, 5 * Time.deltaTime));
                    yield return null;
                }
                var moved = player.transform.position;
                sightPassed = Vector2.Distance(start, moved) > .1f;
                Record("moved", new { startX = start.x, startY = start.y, moved.x, moved.y, sightPassed });
                Mark("smokeMoved");
                yield return Wait("fire signal", () => Seen("smokeFire"));
                var p2ExpBefore = player.CurExp;
                bool focus = InputMgr.m_Focus;
                var focused = windowFocus.GetValue(null);
                shooting = true;
                try
                {
                    bool sampled = false;
                    float until = Time.realtimeSinceStartup + 10;
                    while (Time.realtimeSinceStartup < until && (credits == 0 || player.CurExp <= p2ExpBefore))
                    {
                        InputMgr.m_Focus = true;
                        windowFocus.SetValue(null, true);
                        Vector2 target = room.World.BossPosition;
                        using (actor.Enter())
                        {
                            var center = (Vector2)player.PlayerShoot.ShootDataSetting.ShootCenter.position;
                            GameInput.Apply(new GameInput { MouseAim = true, MouseWorld = target,
                                Aim = (target - center).normalized, Shoot = 1 });
                            if (!sampled)
                            {
                                Gates("shootInput", player.PlayerShoot);
                                sampled = true;
                            }
                        }
                        yield return null;
                    }
                }
                finally
                {
                    shooting = false;
                    InputMgr.m_Focus = focus;
                    windowFocus.SetValue(null, focused);
                    using (actor.Enter()) GameInput.Apply(new GameInput { MouseAim = true });
                }
                var p2ExpAfter = player.CurExp;
                shotPassed = updates > 0 && fired > 0 && initialized > 0 && localShots > 0 &&
                    shotsSent > 0 && credits > 0 && p2ExpAfter > p2ExpBefore;
                Record("shootStages", new { updates, canRead, hasInput, fired, startShoot, spawnBulletSync, initialized, localShots, attempts, rejections });
                Record("guestShots", new { p2ExpBefore, p2ExpAfter, shotsSent, creditsReceived = credits, shotPassed });
                Mark("smokeFired");
                yield return Wait("seek signal", () => Seen("smokeSeek"));
                var p2HpBefore = player.CurHP;
                var p2HitTimesBefore = Player.HitTimes;
                seeking = true;
                player.InvincibleTime = player.SpecialInvincibleTime = 0;
                player.Invincible = false;
                int moves = 0;
                float begin = Time.realtimeSinceStartup;
                // An environmental hit is a real HP loss, but it proves nothing
                // about bullet contact. Keep the original time budget and leave
                // one HP for the separate death/revival probe.
                uint checkedHit = 0;
                bool bulletDamage = false;
                bool BulletDamagedP2()
                {
                    if (nativeHitId == 0) return false;
                    if (nativeHitId != checkedHit && player.CurHP < hpBeforeHit && Player.HitTimes > countBeforeHit)
                    {
                        checkedHit = nativeHitId;
                        bulletDamage = Seen("smokeBullet" + checkedHit);
                    }
                    return bulletDamage;
                }
                while (Time.realtimeSinceStartup - begin < 24 && player.CurHP > 1 && !BulletDamagedP2())
                {
                    Vector2 center = Player.Heart.position;
                    if (Time.realtimeSinceStartup - begin > .45f && NearestBullet(room.World, center) is Vector2 target)
                    {
                        if (moves++ == 0) Record("seekBullet", new { target.x, target.y });
                        var offset = Vector2.ClampMagnitude(target - center, 14 * Time.deltaTime);
                        HeroPlaytestTest.At(actor, player.transform.position + (Vector3)offset);
                    }
                    yield return null;
                }
                var p2HpAfter = player.CurHP;
                var p2HitTimesAfter = Player.HitTimes;
                hitPassed = BulletDamagedP2() && receivedHits > 0 && nativeHits > 0 && p2HpAfter < p2HpBefore &&
                    p2HitTimesAfter > p2HitTimesBefore && player.InvincibleTime > 0;
                if (hitPassed) Mark("smokeDamage" + nativeHitId);
                Record("guestHit", new { p2HpBefore, p2HpAfter, p2HitTimesBefore, p2HitTimesAfter, moves, nativeHitId,
                    receivedHits, nativeHits, player.InvincibleTime, Player.AllStageNoHit, hitPassed });
                seeking = false;
                player.InvincibleTime = 3;
                Mark("smokeHit");
                yield return Wait("contact recorded", () => Seen("smokeDone"));
            }
            yield return Revival(room, actor);
            driving = false;
        }

        private static bool settled;
        internal static void Rewards(NetworkSession room)
        {
            settled = !room.Host || finalAlive && realGuest78HitTimes > 0 && allStageNoHit == 0 && calcMatches == 2 && walletMatches == 2;
            Record("smokeRewards", new { room.Host, realGuest78HitTimes, allStageNoHit, calcMatches, walletMatches, settled });
        }

        internal static void Teardown()
        {
            bool mirrorDestroyed = mirror.GetValue(null) == null && !seenMirror;
            bool reset = Field("life") == null && (uint)Field("epoch") == 0 && (uint)Field("lifeSeq") == 0 &&
                new[] { "hostPeerShots", "guestLocalShots", "pendingShots" }.All(name => ((ICollection)Field(name)).Count == 0);
            bool passed = mirrorDestroyed && reset && sightPassed && shotPassed && hitPassed && revivalPassed && settled;
            Record("smokeTeardown", new { mirrorDestroyed, reset, sightPassed, shotPassed, hitPassed, revivalPassed, settled, passed });
            Check(passed, "6h-smoke combat checkpoints");
        }
    }

    // Exercise the live dual-client path before the normal 6g-cut transition.
    // Only the guest triggers events. Count removals inside Receive so unrelated
    // collisions, offscreen recycling and later frames cannot satisfy the probe.
    private static class WorldEffects
    {
        private static int cleared, auxiliary, freezeEvents, frozen;
        private static bool observingFreeze, passed;
        private static readonly FieldInfo focus = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");

        internal static void Equip()
        {
            var guest = ActorContexts.Actors.Single(a => a.Id == 2);
            using var scope = guest.Enter();
            // Reward generation looks up every item in the Hero shop. The
            // corresponding base-game spells (5 and 9) are not Hero items.
            const int stormId = 19, zeroId = 22;
            var shop = BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs;
            Check(shop.Any(row => row.id == stormId && row.type == 3) &&
                shop.Any(row => row.id == zeroId && row.type == 3), "Hero spell shop rows");
            var storm = Player.AddItem(stormId, autoEquip:false);
            var zero = Player.AddItem(zeroId, autoEquip:false);
            Record("worldLoadout", new { stormId, zeroId, stormUses = storm.Times1, zeroUses = zero.Times1 });
            guest.Data.CurEquipSpellCards[0] = storm;
            guest.Data.CurEquipSpellCards[1] = zero;
        }

        internal static void Observe(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(HeroDualCombatSync), "Receive"),
                new HarmonyMethod(typeof(WorldEffects), nameof(BeforeEffect)),
                new HarmonyMethod(typeof(WorldEffects), nameof(AfterEffect)));
            harmony.Patch(AccessTools.Method(typeof(Bullet), "JueDuiLingDu"),
                new HarmonyMethod(typeof(WorldEffects), nameof(BeforeFreeze)),
                new HarmonyMethod(typeof(WorldEffects), nameof(AfterFreeze)));
        }

        // A disarm pose can arrive before the freeze event. In either order,
        // require the native handler to retire an actual, eligible enemy bullet.
        private static void BeforeFreeze(Bullet __instance, out bool __state) =>
            __state = observingFreeze && __instance.isFromEnemy && __instance.CanBeDestoryByShockwave &&
                !__instance.isDestoryed && __instance.gameObject.activeInHierarchy;

        private static void AfterFreeze(Bullet __instance, bool __state)
        {
            if (__state && (!__instance || __instance.isDestoryed || !__instance.gameObject.activeInHierarchy))
                frozen++;
        }

        private static Bullet[] Targets() => UnityEngine.Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None)
            .Where(b => b && b.isFromEnemy && !b.isDestoryed && b.gameObject.activeInHierarchy).ToArray();

        private static void BeforeEffect(NetworkSession room, Message type, LiteNetLib.Utils.NetDataReader reader,
            out (HeroPeerAction action, Bullet[]? targets) __state)
        {
            __state = default;
            if (type != Message.HeroCombatSync || CoopSession.Hero?.Level != 5001) return;
            var copy = new byte[reader.AvailableBytes];
            Buffer.BlockCopy(reader.RawData, reader.Position, copy, 0, copy.Length);
            if (HeroCombatSyncCodec.Read(new LiteNetLib.Utils.NetDataReader(copy), room.Epoch, 1, out var action) &&
                action.Kind is HeroCombatSyncKind.PeerClear or HeroCombatSyncKind.PeerAuxiliaryClear or HeroCombatSyncKind.PeerFreeze)
                __state = (action, Targets());
        }

        private static void AfterEffect((HeroPeerAction action, Bullet[]? targets) __state)
        {
            var (action, targets) = __state;
            if (targets == null) return;
            int removed = targets.Count(b => !b || b.isDestoryed || !b.gameObject.activeInHierarchy);
            if (action.Kind == HeroCombatSyncKind.PeerClear && action.ClearRadius == 32) cleared += removed;
            if (action.Kind == HeroCombatSyncKind.PeerAuxiliaryClear && action.ClearRadius == 31) auxiliary += removed;
            if (action.Kind == HeroCombatSyncKind.PeerFreeze) freezeEvents++;
            Record("worldEffect", new { kind = action.Kind.ToString(), action.EffectId, action.PosX, action.PosY,
                action.ClearRadius, before = targets.Length, removed });
        }

        private static IEnumerator Cast(CoopActor actor, int slot)
        {
            var player = actor.Player;
            var normal = player.PlayerNormal;
            using (actor.Enter())
            {
                player.FreeSpellCardTimes = 1;
                normal.FukaCdQ = normal.FukaCdE = -1;
            }
            float deadline = Time.realtimeSinceStartup + 10;
            while (Time.realtimeSinceStartup < deadline)
            {
                using (actor.Enter())
                    if (normal.SkillReady(slot) && !player.IsSpellActionBlocked) break;
                yield return null;
            }
            if (slot == 1)
            {
                // Wait out the storm animation before the host looks for targets.
                Mark("freezeReady");
                yield return Wait("absolute zero targets", () => Seen("freeze"));
            }
            using var scope = actor.Enter();
            bool oldFocus = InputMgr.m_Focus;
            var oldWindow = focus.GetValue(null);
            try
            {
                InputMgr.m_Focus = true;
                focus.SetValue(null, true);
                Record("worldCast", new { slot, actor.Data.Q, actor.Data.E, ready = normal.SkillReady(slot),
                    player.IsSpellActionBlocked, InputMgr.AcceptsBackgroundInput });
                AccessTools.Method(typeof(PlayerNormal), "ReleaseSkill", new[] { typeof(int), typeof(bool) })
                    .Invoke(normal, new object[] { slot, false });
                Record("worldCastResult", new { slot, PlayerNormal.Q, PlayerNormal.E, player.EnemyBulletSpeedRate,
                    player.JiaoXie, uses = actor.Data.CurEquipSpellCards[slot].Times1 });
            }
            finally
            {
                InputMgr.m_Focus = oldFocus;
                focus.SetValue(null, oldWindow);
            }
        }

        internal static IEnumerator Run(bool host)
        {
            var actor = ActorContexts.Actors.Single();
            using (actor.Enter()) actor.Player.InvincibleTime = 100;
            if (!host)
            {
                yield return Wait("player clear targets", () => Seen("playerClear"));
                using (actor.Enter()) EventMgr.ExecuteEvent(EventName.DesPlayerRadiusEnemyBullets, new object[] { 32f });
                yield return Wait("auxiliary clear targets", () => Seen("auxiliaryClear"));
                using (actor.Enter()) EventMgr.ExecuteEvent(EventName.QLBJZD, new object[] { new Vector3(2, 1, 0), 31f });
                yield return Wait("storm", () => Seen("storm"));
                yield return Cast(actor, 0);
                yield return Cast(actor, 1);
                yield return Wait("host observed effects", () => Seen("effectsDone"));
                yield break;
            }

            IEnumerator WithTargets(string signal, Func<bool> observed)
            {
                float deadline = Time.realtimeSinceStartup + 12;
                while (Time.realtimeSinceStartup < deadline && !Targets().Any(b => b.CanBeDestoryByShockwave))
                    yield return new WaitForSecondsRealtime(.05f);
                Mark(signal);
                deadline = Time.realtimeSinceStartup + 3;
                while (!observed() && Time.realtimeSinceStartup < deadline) yield return null;
            }

            yield return WithTargets("playerClear", () => cleared > 0);
            yield return WithTargets("auxiliaryClear", () => auxiliary > 0);
            Mark("storm");
            float until = Time.realtimeSinceStartup + 14;
            while (Player.Instance.EnemyBulletSpeedRate >= 1 && Time.realtimeSinceStartup < until) yield return null;
            float speed = Player.Instance.EnemyBulletSpeedRate;
            yield return Wait("guest ready for absolute zero", () => Seen("freezeReady"));
            observingFreeze = true;
            float disarm = 0;
            yield return WithTargets("freeze", () =>
            {
                disarm = Mathf.Max(disarm, Player.Instance.JiaoXie);
                return disarm > 0 && freezeEvents > 0 && frozen > 0;
            });
            observingFreeze = false;
            float ownSpeed, ownDisarm;
            using (actor.Enter())
            {
                ownSpeed = actor.Player.EnemyBulletSpeedRate;
                ownDisarm = actor.Player.JiaoXie;
            }
            passed = cleared > 0 && auxiliary > 0 && speed < ownSpeed && disarm > ownDisarm &&
                freezeEvents == 1 && frozen > 0;
            Record("worldChecks", new { cleared, auxiliary, speed, disarm, ownSpeed, ownDisarm, freezeEvents, frozen, passed });
            Mark("effectsDone");
        }

        internal static void Verify() => Check(passed, "5001 remote clear, storm and absolute zero");
    }

    private static void Install(bool host)
    {
        Active = true;
        var harmony = new Harmony("org.dongfang.thoifnet.phase6obs");
        if ((!extendedRoute || host) && Environment.GetEnvironmentVariable("THOIFNET_PHASE6_OBS") == "1" &&
            Environment.GetEnvironmentVariable("THOIFNET_PHASE6_TRACE_TWEEN") == "1")
            TweenTrace.Install(harmony);
        if (smoke) CombatSmoke.Install(harmony, host);
        if (reviewAward == 7 && !host)
            harmony.Patch(AccessTools.Method(typeof(RemoteShootFocus), "Focused"),
                postfix: new HarmonyMethod(typeof(HeroPhase6ObsTest), nameof(ReviewFocus)));
        if (effects && host) WorldEffects.Observe(harmony);
        HarmonyMethod Hook(string name) => new(typeof(HeroPhase6ObsTest), name);
        harmony.Patch(AccessTools.Method(typeof(HeroPairStore), "Adopt"), Hook(nameof(BeforeAdopt)), Hook(nameof(Revision)));
        harmony.Patch(AccessTools.Method(typeof(HeroPairStore), "Persist"), Hook(nameof(StartWrite)), Hook(nameof(Persist)));
        if (HeroDualCombatBridge.Enabled)
            harmony.Patch(AccessTools.Method(typeof(HeroDualCombatBridge), "Receive"), prefix: Hook(nameof(ResultWire)));
        if (twoBattles || smoke || extendedRoute)
            harmony.Patch(AccessTools.Method(typeof(HeroDualCombatBridge), "RecordDeath"), postfix: Hook(nameof(DeathRecorded)));
        if (!host)
        {
            if (!HeroDualCombatBridge.Enabled) return;
            if (disconnect)
                foreach (var name in new[] { "Update", nameof(AdjustScaleJ.Show) })
                    harmony.Patch(AccessTools.Method(typeof(AdjustScaleJ), name), postfix: Hook(nameof(ScaleObserved)));
            if (twoBattles || smoke || extendedRoute)
            {
                harmony.Patch(AccessTools.Method(typeof(HeroDualCombatBridge), "ApplyInit"), prefix: Hook(nameof(Applying)));
                harmony.Patch(AccessTools.Method(typeof(HeroCamp), "NewVisit"), prefix: Hook(nameof(GuestCleanup)));
            }
            foreach (string method in new[] { "Apply", "Advance" })
                harmony.Patch(AccessTools.Method(typeof(HeroGuestCombatGate), method), postfix: Hook(nameof(GuestState)));
            harmony.Patch(AccessTools.Method(typeof(CoopHud), "DrawBoss"), postfix: Hook(nameof(GuestHud)));
            return;
        }
        // HeroTargetSelected commits inside its NextLevel postfix. Pin the route
        // before CaptureHero so the journal and the scene always use the same row.
        if (HeroDualCombatBridge.Enabled)
            harmony.Patch(AccessTools.Method(typeof(HeroCamp), nameof(HeroCamp.Commit)), prefix: Hook(nameof(PickFirstRoute)));
        if (extendedRoute)
            harmony.Patch(AccessTools.Method(typeof(HoreModeSettings), nameof(HoreModeSettings.GetBattleEvent)),
                postfix: Hook(nameof(PickFirstEncounter)));
        if (checkSupply)
            harmony.Patch(AccessTools.Method(typeof(RewardTool), nameof(RewardTool.CreateReward)),
                prefix: new HarmonyMethod(typeof(HeroDualCombatSync), nameof(HeroDualCombatSync.EnsureTestDrop)));
        harmony.Patch(AccessTools.Method(typeof(HeroPairSession), "Capture"), Hook(nameof(Capturing)), Hook(nameof(Captured)));
        if (disconnect)
            harmony.Patch(AccessTools.Method(typeof(HeroPairSession), nameof(HeroPairSession.QueueClose)), prefix: Hook(nameof(Closing)));
        harmony.Patch(AccessTools.Method(typeof(HeroRun), "PrepareBattleFacts"), postfix: Hook(nameof(Prepared)));
        var aaa = Hook(nameof(Grant));
        aaa.priority = Priority.First;
        harmony.Patch(AccessTools.Method(typeof(LevelSelected), "AAA", Type.EmptyTypes), prefix: aaa);
        foreach (string method in new[] { "BeginFirstBattle", "NoteSceneTransition", "CompleteHostGrant", "CompleteGuestGrant" })
            harmony.Patch(AccessTools.Method(typeof(HeroFirstGrantBarrier), method), postfix: Hook(nameof(Grant)));
        harmony.Patch(AccessTools.Method(typeof(HeroCamp), "ConfirmBattleScene"), prefix: Hook(nameof(Grant)));
        harmony.Patch(AccessTools.Method(typeof(BattleManager), "OnEnter"), prefix: Hook(nameof(Grant)));
        harmony.Patch(AccessTools.Method(typeof(HeroCamp), "Publish"), prefix: Hook(nameof(Publish)));
        harmony.Patch(AccessTools.Method(typeof(JieSuan_Temp), "Calc"), Hook(nameof(Calc)), Hook(nameof(Calculated)));
        harmony.Patch(AccessTools.Method(typeof(HeroBattleRewards), "Complete"), Hook(nameof(BeforeComplete)), Hook(nameof(Paid)));
    }

    private static void Checkpoint(NetworkSession room, HeroRun run, string step)
    {
        var gate = (HeroGuestCombatGate)AccessTools.Field(typeof(HeroDualCombatBridge), "guestGate").GetValue(null);
        var basis = room.Pair!.Store.Current!.Open!;
        var d = run.Personal(2);
        var actors = ActorContexts.Actors;
        var grants = run.FirstGrants;
        Record(step, new {
            room.Epoch, basis.Run, basis.Attempt, basis.Phase, level = run.Level, taskId = run.Shared.CurTaskID,
            scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle,
            awardId = basis.Level, encounterId = d.CurData3, run.Shared.重开次数, history = run.Shared.Out.Count,
            run.CampEntered, run.PairBoundary.ActiveAttempt, HeroDualCombatBridge.DualActive,
            HeroDualCombatBridge.GuestInitReady, gate = gate.State.ToString(), gate.Waiting,
            grants.PendingFirstGrants, grants.HostGrantDone, grants.GuestGrantDone, grants.DeferredBattleLevel,
            room.World.Hud.BossMax, ids = actors.Select(a => a.Id).ToArray(),
            ready = actors.Select(a => a.Ready).ToArray(), dead = actors.Select(a => a.Dead).ToArray(),
            hasP2 = GameObject.Find("THOIFNet-Player2") != null,
            bosses = UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsSortMode.None).Count(ClientSceneLogic.NativeEnemy),
            performances = UnityEngine.Object.FindObjectsByType<BossPerformanceBase>(FindObjectsSortMode.None).Count(ClientSceneLogic.NativeEnemy),
            basis.Scores, AudioListener.volume
        });
    }

    private static void RecordNativeRoutes()
    {
        var cfg = BaseSingleTon<ConfigManager>.Instance;
        var routes = cfg.cfgHeroModeLevelAward.AllConfigs
            .Where(row => row.id is >= 1 and <= 16 or 20 or 21 or 22 or 27 or 28 or 29)
            .OrderBy(row => row.id)
            .Select(row => new[] { row.id, row.taskID, cfg.cfgTask[row.taskID].levels.FirstOrDefault() })
            .ToArray();
        var events = HoreModeSettings.Instance.Data3s;
        var types = events.Select(entry => (int)entry.Type).ToArray();
        Check(routes.Length == 22 && routes.Select(row => row[0]).Distinct().Count() == 22 &&
            types.SequenceEqual(new[] { 10, 20, 40, 50, 60, 70 }) && events.All(entry => entry.EventPrefab && entry.Levels != null),
            "native Hero route and encounter tables loaded");

        // Compare the native task exclusions with the production decision without altering the live room.
        const HeroDlc bothPacks = HeroDlc.Koishi | HeroDlc.MokouKaguya;
        var excludedTasks = events.Select(_ => new List<int>()).ToArray();
        var failures = new List<string>();
        int baseline = 0, allowed = 0, excluded = 0, missingDlc = 0;
        foreach (var row in routes)
        {
            int award = row[0], task = row[1], level = row[2];
            for (int index = -1; index < events.Count; index++)
            {
                bool blocked = index >= 0 && events[index].Levels.Contains(task);
                if (blocked) excludedTasks[index].Add(task);
                var expected = blocked ? HeroFallbackReason.UnverifiedEncounter : HeroFallbackReason.None;
                var actual = HeroDualCombatBridge.TestRouteGate(level, task, award, index, bothPacks);
                if (actual != expected) failures.Add($"award={award} event={index} expected={expected} actual={actual}");
                else if (index == -1) baseline++;
                else if (blocked) excluded++;
                else allowed++;

                if (level < 5301) continue;
                var noPack = HeroDualCombatBridge.TestRouteGate(level, task, award, index, HeroDlc.None);
                if (noPack == HeroFallbackReason.MissingDlc) missingDlc++;
                else failures.Add($"award={award} event={index} missing DLC returned {noPack}");
            }
        }
        bool passed = failures.Count == 0 && baseline == 22 && allowed + excluded == 132 && missingDlc == 42;
        Record("routeMatrix", new { routes, types, baseline, allowed, excluded, excludedTasks, missingDlc, passed, failures });
        Check(passed, "native Hero route matrix including exclusions and missing DLC");
    }

    private static Delegate[] BuffCallbacks()
    {
        var events = BaseSingleTon<EventManager>.Instance;
        var listeners = (Dictionary<EventId, Action<object[]>>)AccessTools.Field(typeof(EventManager), "_eventDict").GetValue(events);
        return listeners.Values.Where(handler => handler != null).SelectMany(handler => handler.GetInvocationList()).ToArray();
    }

    private static IEnumerator VerifyCoopRevival(NetworkSession room, HeroRun run)
    {
        var actor = ActorContexts.Actors.Single();
        if (room.Host)
        {
            using (actor.Enter()) actor.Player.InvincibleTime = 45;
            Mark("survivorReady");
            yield return Wait("guest downed report", () => HeroDualCombatBridge.DownedGuestSubmitted, 12);
            yield return Wait("guest revived and reporting poses", () => !HeroDualCombatBridge.DownedGuestSubmitted &&
                !run.PairBoundary.P2Submitted && run.BattleFacts[1] == null && HeroDualCombatSync.LiveGuestTarget != null, 40);
            Record("hostRevival", new { actor.Dead, HeroDualCombatBridge.TeamDown, room.Epoch });
            Mark("hostReceivedRevival");
            yield return Wait("guest render resumed", () => Seen("renderResumed"), 10);
            yield break;
        }

        yield return Wait("P1 protected", () => Seen("survivorReady"), 10);
        float started = Time.realtimeSinceStartup;
        using (actor.Enter())
        {
            actor.Player.InvincibleTime = actor.Player.SpecialInvincibleTime = 0;
            actor.Player.Invincible = false;
            actor.Player.DieFun();
        }
        Check(actor.Dead, "solo P2 death");
        yield return Wait("P2 cooperative revival", () => !actor.Dead && !actor.Player.IsDie, 42);
        float elapsed = Time.realtimeSinceStartup - started;
        using (actor.Enter()) actor.Player.InvincibleTime = 30;
        var pose = actor.Player.GetComponent<PlayerRenderPose>();
        var stepTime = AccessTools.Field(typeof(PlayerRenderPose), "stepTime");
        double first = (double)stepTime.GetValue(pose);
        yield return Wait("new post-revival physics samples", () => (double)stepTime.GetValue(pose) > first, 5);
        yield return Wait("host received living P2", () => Seen("hostReceivedRevival"), 8);
        double advanced = (double)stepTime.GetValue(pose) - first;
        Record("guestRevival", new { elapsed, advanced, actor.Player.CurHP, actor.Dead, actor.Ready,
            Player.CanShoot, HeroDualCombatBridge.TeamDown, room.Epoch });
        Check(actor.Player.CurHP == 1 && actor.Ready && Player.CanShoot && !HeroDualCombatBridge.TeamDown,
            "P2 can fight after revival");
        Mark("renderResumed");
    }

    private static IEnumerator RetryBattle(NetworkSession room, HeroRun run)
    {
        var store = room.Pair!.Store;
        uint epoch = room.Epoch;
        string attempt = store.Current!.Open!.Attempt;
        yield return Wait("dual ready", () => room.Host ? HeroDualCombatBridge.GuestInitReady : guestHudSeen);
        var actor = ActorContexts.Actors.Single();
        if (!room.Host) guestP2 = actor;
        using (actor.Enter()) actor.Player.InvincibleTime = 30;
        Checkpoint(room, run, "beforeRetry");
        if (room.Host) yield return Wait("guest ready for team down", () => Seen("guestReady"));
        else
        {
            Mark("guestReady");
            yield return Wait("host down", () => Seen("hostDown"));
        }
        using (actor.Enter())
        {
            actor.Player.InvincibleTime = 0;
            actor.Player.DieFun();
        }
        Record("death", new { actor.Id, actor.Dead, HeroDualCombatBridge.TeamDown });
        Check(actor.Dead, "native death of local actor");
        if (room.Host) Mark("hostDown");
        yield return Wait("retry playable", () => room.Epoch == epoch + 1 && run.Camp.Phase == CampPhase.Fighting &&
            room.World.Hud.Ready && room.World.Hud.BossMax > 0 && store.Current!.Open?.Phase == "battle" &&
            store.Current.Open.Attempt != attempt && (room.Host ? HeroDualCombatBridge.GuestInitReady : guestHudSeen));
        actor = ActorContexts.Actors.Single();
        if (!room.Host) guestP2 = actor;
        using (actor.Enter()) actor.Player.InvincibleTime = 30;
        Checkpoint(room, run, "afterRetry");
        Mark("retryReady" + room.Host);
        yield return Wait("both retry ready", () => Seen("retryReady" + !room.Host));
    }

    private static IEnumerator VerifyEncounter(NetworkSession room, HeroRun run)
    {
        yield return WaitForDual(room, run, 5003, 10002, 3, 5);
        var actor = ActorContexts.Actors.Single();
        var effect = HoreModeSettings.Instance.Data3s[5].EventPrefab.GetComponentInChildren<BattleEvent1>(true);
        if (!effect || effect.BuffList.Count == 0) throw new InvalidOperationException("Missing native encounter buff");
        var buffs = effect.BuffList;
        yield return Wait("active encounter and native walls", () => CameraFollow.Instance.m_TempAirWall &&
            (room.Host ? HeroDualCombatSync.LiveGuestTarget != null && run.Encounter : !run.Encounter) &&
            buffs.All(id => actor.Player.BuffContainer.BuffDictContainsKey(id)), 15);
        var bounds = HeroCamp.Walls;
        Check(bounds.x > bounds.y && bounds.z < bounds.w, "valid play area for local actor");
        string wallKey = FormattableString.Invariant($"walls-{room.Epoch}-{bounds.x}-{bounds.y}-{bounds.z}-{bounds.w}");
        Mark(wallKey + room.Host);
        yield return Wait("matching P1 and P2 arena bounds", () => Seen(wallKey + !room.Host), 5);
        bool lifeline = BaseSingleTon<BattleManager>.Instance.GZZY;
        if (!room.Host) Check(lifelineAtInit == lifeline, "battle P2 received the lifeline from init");
        Record("dualEncounter", new { room.Host, room.Epoch, actor.Id, run.Level, run.Shared.CurData3,
            buffs, bounds.x, bounds.y, bounds.z, bounds.w, lifelineAtInit, lifeline });
        Mark("encounter" + room.Epoch + room.Host);
        yield return Wait("both encounter grants", () => Seen("encounter" + room.Epoch + !room.Host));
    }

    private static IEnumerator WaitForDual(NetworkSession room, HeroRun run, int level, int task, int award, int encounter = -1)
    {
        yield return Wait("dual ready " + level, () => room.Host ? HeroDualCombatBridge.GuestInitReady : guestHudSeen);
        var open = room.Pair!.Store.Current!.Open!;
        var actor = ActorContexts.Actors.Single();
        Check(run.Camp.Phase == CampPhase.Fighting && run.Level == level && open.Level == award &&
            run.Shared.CurTaskID == task && run.Personal(2).CurData3 == encounter &&
            HeroDualCombatBridge.DualActive && actor.Id == (room.Host ? 1 : 2) && !actor.Dead &&
            (room.Host ? run.PairBoundary.Diverged && run.PairBoundary.ActiveAttempt == open.Attempt :
                HeroDualCombatBridge.GuestLocalCombatActive),
            $"dual fighting {level} phase={run.Camp.Phase} actual={run.Level}/{run.Shared.CurTaskID}/{open.Level} " +
            $"encounter={run.Personal(2).CurData3} active={HeroDualCombatBridge.DualActive} actor={actor.Id} dead={actor.Dead}");
        using (actor.Enter()) actor.Player.InvincibleTime = smoke && !room.Host ? .35f : 30;
        if (!room.Host) guestP2 = actor;
    }

    private static void PairState(string name, HeroPairStore store, bool host, string runId)
    {
        var current = store.Current!;
        var basis = current.Open ?? current.Final!.Basis;
        Record(name, new {
            host, store.Head, current.Parent, current.Revision, store.DurableRevision, current.Operation,
            flushed = store.PendingWrite.IsCompletedSuccessfully, basis.Run, basis.Attempt, basis.Scores,
            rewards = basis.Scores.Select(s => s.Reward).ToArray(), coins = current.Players.Select(p => p.Coins).ToArray(),
            open = current.Open != null, pending = current.Pending?.Reason, reason = current.Final?.Reason,
            credits = current.Final?.Credits, endApplied = store.Applied("end/" + runId),
            captures, captureCalls, closeCalls, scaleUpdatesSkipped, scaleShowsSkipped, scaleUnexpected,
            CoopSession.Starting, Plugin.Instance.LeavingRoom, Plugin.Instance.LeaveFailed,
            heroCleared = CoopSession.Hero == null, actors = ActorContexts.Actors.Count
        });
    }

    private static IEnumerator CutAndReconcile(NetworkSession room, HeroRun run)
    {
        var pair = room.Pair!;
        var store = pair.Store;
        yield return Wait("both committed departure records", () => pair.Ready);
        var committed = store.Current!;
        var open = committed.Open!;
        var head = store.Head;
        int beforeCalls = captureCalls;
        PairState("preCut", store, room.Host, open.Run);
        Check(run.Camp.Phase == CampPhase.Fighting && HeroDualCombatBridge.DualActive &&
            open.Phase == "battle" && open.Ending == null && open.Scores.All(s => s.History.Length == 1) &&
            (!room.Host || run.PairBoundary.Diverged), "6g-cut committed battle 1 and active battle 2");
        Mark("cutReady" + room.Host);
        yield return Wait("both pre-cut records", () => Seen("cutReady" + !room.Host));
        string? timeoutMarker = Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_PHASE6_SCENARIO") == "6g-cut"
            ? Environment.GetEnvironmentVariable("THOIFNET_TEST_TIMEOUT_CUT_MARKER") : null;
        if (timeoutMarker != null)
        {
            // Let LiteNetLib detect the loss. Neither peer sends a leave packet.
            Record("timeoutCut", new { room.Host, room.Epoch, open.Attempt, store.Head });
            if (room.Host)
                System.IO.File.Open(timeoutMarker, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write).Dispose();
        }
        else if (!room.Host)
        {
            Record("guestLeave", new { room.Epoch, open.Attempt, store.Head });
            Plugin.Instance.LeaveRoom();
        }
        yield return Wait("battle disconnect", () => CoopSession.Hero == null && !Plugin.Instance.LeavingRoom);
        yield return Wait("offline journal flushed", () => store.PendingWrite.IsCompletedSuccessfully);
        PairState("offline", store, room.Host, open.Run);
        Check(!CoopSession.Starting && !Plugin.Instance.LeaveFailed && ActorContexts.Actors.Count == 0,
            "6g-cut both scenes released");
        if (room.Host)
        {
            Check(closeCalls == 1 && captureCalls == beforeCalls, "6g-cut no live capture on close");
            CheckSettlement(store);
        }
        else
        {
            Check(store.Head == head && store.Current!.Open?.Run == open.Run && store.Current.Pending?.Reason == "failure" &&
                !store.Applied("end/" + open.Run), "6g-cut offline peer retains committed pending basis");
        }

        yield return Reconcile(room, open.Run, "failure");
        // Reconcile checks the exchanged authority head in memory. Reopen the
        // isolated journal to check the same single credit after peer disposal.
        var restored = new HeroPairStore(HeroPairSession.ProfileDirectory(), pair.Local, pair.Remote);
        PairState("reconciled", restored, !room.Host, open.Run);
        CheckSettlement(restored);
        Mark("diskChecked" + room.Host);
        yield return Wait("both journals checked", () => Seen("diskChecked" + !room.Host));
        if (effects && room.Host) WorldEffects.Verify();
        Complete(restored);

        void CheckSettlement(HeroPairStore journal)
        {
            var current = journal.Current!;
            var final = current.Final!;
            Check(current.Open == null && current.Parent == head && current.Revision == committed.Revision + 1 &&
                journal.DurableRevision == current.Revision && current.Operation == "end/" + open.Run &&
                journal.Applied(current.Operation) && final.Reason == "failure" && final.Basis.Attempt == open.Attempt,
                "6g-cut single durable failure directly after committed departure");
            for (int i = 0; i < open.Scores.Length; i++)
            {
                var prior = open.Scores[i];
                var score = final.Basis.Scores[i];
                // Finish appends a zero failure grade to the committed first win.
                Check(score.CoinTotal == prior.CoinTotal && score.History.Length == 2 &&
                    JsonConvert.SerializeObject(score.History[0]) == JsonConvert.SerializeObject(prior.History[0]) &&
                    score.History[1] is { First: false, Second: true, Reward: 0 } && score.History[1].Level == open.Level &&
                    final.Credits[i] == prior.Reward && current.Players[i].Coins == committed.Players[i].Coins + prior.Reward,
                    "6g-cut preserved score and single credit for owner " + i);
            }
        }
    }

    private static IEnumerator CheckMealHud(NetworkSession room, HeroRun run)
    {
        var t = run.Trade;
        var hud = UIMgr.Instance.TempPlayerUI;
        yield return Wait("camp inventory after return", () => run.Camp.Phase == CampPhase.Free &&
            (room.Host ? room.RemoteReady : t.GuestInventoryReady && HeroDualCamp.Visible), 20);
        if (reviewAward == 6)
        {
            Mark("inventory" + room.Host);
            yield return Wait("both camp inventories", () => ReviewTutorialClosed() &&
                Seen("inventory" + !room.Host) && !t.Awaiting && Time.timeScale > 0, 20);
        }
        var p2 = run.Personal(2);
        if (room.Host)
        {
            var actor = ActorContexts.Actors[1];
            var cart = HeroTradeTest.Fixture(3010);
            yield return Wait("meal cart", () => cart.InitFinish, 12);
            HeroTradeTest.PlaceFixture(cart, actor.Player.transform.position);
            using (actor.Enter())
            {
                p2.EatTimes = 1;
                p2.餐车额外奖励 = 1;
                p2.勇者模式禁疗 = 0;
                p2.HeroSnowflakeFragment = 0;
                p2.HeroHp = 1;
            }
            t.Changed(2);
            Mark("injured");
        }
        yield return Wait("P2 has one HP", () => Seen("injured") && p2.HeroHp == 1 && !t.Awaiting, 10);
        if (reviewAward == 6)
        {
            Record("reviewInjury", new { room.Host, t.LocalRevision, p2.HeroHp, t.Awaiting, Time.timeScale });
            float hideAfter = Time.time + 3.5f;
            yield return Wait("initial HUD expired", () => ReviewTutorialClosed() && Time.time >= hideAfter, 12);
        }
        else yield return new WaitForSeconds(3.5f);
        var p1 = run.Personal(1);
        float original = p1.HeroHp;
        bool Visible() => hud.activeInHierarchy && hud.transform.childCount > 0;
        Record("mealReady", new { room.Host, original, p2.HeroHp, visible = Visible(),
            panel = BattlePanel.Instance.gameObject.activeInHierarchy, bag = UIMgr.Instance.TempPlayerUI3.activeInHierarchy });
        Check(!Visible(), "previous HUD expired");
        if (reviewAward == 6) HeroItemObservationTest.Sample("beforeMeal");
        Mark("meal" + room.Host);
        yield return Wait("meal on both sides", () => Seen("meal" + !room.Host), 8);
        if (!room.Host) t.Request(TradeOp.Open, 3010);
        if (reviewShop)
        {
            float until=Time.realtimeSinceStartup+5f;
            bool sampled=false;
            while (p2.HeroHp<=1 && Time.realtimeSinceStartup<until)
            {
                yield return new WaitForEndOfFrame();
                if(sampled || !t.ReviewMealShaking) continue;
                sampled=true;
                HeroItemObservationTest.Sample("shake");
                HeroCampPresentationTest.Preview("gesture");
            }
        }
        yield return Wait("P2 meal receipt", () => p2.HeroHp > 1 && !t.Awaiting, 12);
        if (reviewShop)
        {
            yield return new WaitForSeconds(.15f);
            yield return new WaitForEndOfFrame();
            HeroItemObservationTest.Sample("takeoff");
            Record("reviewStation",t.ReviewInteraction);
        }
        yield return new WaitForSeconds(1.35f);
        yield return new WaitForEndOfFrame();
        HeroCampPresentationTest.Preview("meal");
        if (reviewAward == 6) HeroItemObservationTest.Sample("afterMeal");
        var tips = UnityEngine.Object.FindObjectsByType<AutoAdjustAn>(FindObjectsSortMode.None);
        int hpTips = tips.Count(n => n.name == HoreModeSettings.Instance.Hp.name + "(Clone)");
        int bonusTips = tips.Count(n => n.name == HoreModeSettings.Instance.SnowflakeFragment.name + "(Clone)");
        var icons = hud.GetComponentsInChildren<TransImage>().Where(i => i.transform.parent.name == "血条父物体")
            .Select(i => i.sprite ? i.sprite.name : "-").ToArray();
        Record("mealHud", new { room.Host, before = 1, after = p2.HeroHp, original, p1 = p1.HeroHp,
            visible = Visible(), icons, children = hud.transform.childCount, hpTips, bonusTips, p2.HeroSnowflakeFragment });
        Check(Visible() == !room.Host && p1.HeroHp == original, "P2 alone sees the native meal HUD");
        if (!room.Host)
        {
            int expected = Mathf.CeilToInt(p2.HeroHp) + (p2.HeroSnowflakeFragment > 0 ? 1 : 0);
            Check(icons.Length == expected && icons.All(icon => icon != "-"), "P2 meal HUD has all health icons");
        }
        Check(hpTips == (room.Host ? 0 : 1) && bonusTips == hpTips, "P2 receives one meal and one delayed bonus tip");
        Mark("mealChecked" + room.Host);
        yield return Wait("both meal displays", () => Seen("mealChecked" + !room.Host), 8);
    }

    private static IEnumerator SecondBattle(NetworkSession room, HeroRun run, bool campOnly = false)
    {
        var pair = room.Pair!;
        var camp = run.Camp;
        int actor = room.Host ? 1 : 2;
        var offer = pair.Store.Current!.Open!.Rewards![pair.Owner(actor)];
        int choice = offer.Items.FirstOrDefault(id => id >= 100);
        if (choice == 0) choice = offer.Items.Length == 0 ? -1 : offer.Items[0];
        if (disconnect) PairState("firstWin", pair.Store, room.Host, pair.Store.Current.Open.Run);
        if (disconnect || campOnly) choice = -1;
        Record("choose", new { actor, owner = pair.Owner(actor), offer.Items, choice });
        run.Rewards.Local(choice);
        yield return HeroPostBattleTest.DrainChoices(room, run, sellExtras: true);
        // The last acknowledgement can immediately advance the scene. Read
        // notices from the committed personal offer, never from the next camp.
        if (pair.Store.Current!.Open is { Phase: "reward", Rewards: { } rewards })
        {
            var modal = DynamicPanel.Instance;
            foreach (var notice in rewards[pair.Owner(actor)].Notices)
            {
                bool alert = notice.Text is 56353025 or 30002;
                yield return Wait("notice " + notice.Text, () => modal.ExistFrame && (alert
                    ? modal.Alert.activeInHierarchy && modal.AlertTip.transId == notice.Text && modal.Alert.transform.localScale.x >= .99f
                    : modal.TipFrameGo.activeInHierarchy && modal.TipFrameGo.transform.localScale.x >= .99f &&
                        modal.TipFrameCloseCD < 0 && modal.TipFrameText.transId == (notice.Text == 110510 ? 110510 : 30001)));
                if (alert) modal.AlertYesBtn.onClick.Invoke();
                else AccessTools.Method(typeof(DynamicPanel), "CloseTipFrame").Invoke(modal, null);
                yield return Wait("notice closes", () => !modal.ExistFrame ||
                    (alert ? !modal.Alert.activeInHierarchy : !modal.TipFrameGo.activeInHierarchy));
            }
        }
        yield return Wait("actors", () => run.CampEntered && run.Level == -1 && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && pair.Store.Current!.Open?.Phase == "camp" &&
            (!room.Host || room.RemoteReady && ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1].Ready));
        Checkpoint(room, run, "returnCamp");
        Mark("returned" + room.Host);
        yield return Wait("both returned", () => Seen("returned" + !room.Host));
        if (campOnly) yield break;
        if (room.Host)
        {
            var lift = UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None)
                .Single(n => (int)n.enumInteractableObject == 4003);
            foreach (var a in ActorContexts.Actors) a.Player.transform.position = lift.transform.position;
            Mark("lift2");
        }
        yield return Wait("second lift", () => Seen("lift2"));
        camp.Local(CampAction.Wait);
        var page = RoomSelected.Instance;
        yield return Wait("select", () => camp.Selecting && (!room.Host || page.gameObject.activeInHierarchy &&
            !page.HideDuration && !page.CantOprate && !DynamicPanel.Instance.ExistTC &&
            !DynamicPanel.Instance.ExistTeaching && page.GetComponent<CanvasGroup>().alpha > .95f));
        if (room.Host)
        {
            yield return Wait("guest sees room selection", () => Seen("select2"));
            Record("depart2", new { history = run.Shared.Out.Count, run.FirstGrants.PendingFirstGrants });
            page.出发(1);
        }
        else Mark("select2");
        yield return Wait("second battle playable", () => camp.Phase == CampPhase.Fighting &&
            room.World.Hud.Ready && room.World.Hud.BossMax > 0 && pair.Store.Current!.Open?.Phase == "battle");
        if (disconnect) yield return WaitForDual(room, run, 5002, 10001, 2);
        Checkpoint(room, run, "battle2");
        Mark("battle2" + room.Host);
        yield return Wait("both second battles", () => Seen("battle2" + !room.Host));
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        var scenario = Environment.GetEnvironmentVariable("THOIFNET_PHASE6_OBS") == "1"
            ? Environment.GetEnvironmentVariable("THOIFNET_PHASE6_SCENARIO") : null;
        smoke = scenario == "6h-smoke";
        if (Plugin.Isolated && Plugin.LoopbackTest)
            reviewAward = scenario switch { "review-aya" => 6, "review-reimu" => 7, _ => 0 };
        bool checkCamp = Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_PARITY") == "camp";
        extendedRoute = scenario == "dual-route";
        bool checkRevival = extendedRoute && Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_DUAL_REVIVE_CHECK") == "1";
        checkSupply = extendedRoute && Plugin.Isolated && Plugin.LoopbackTest &&
            Environment.GetEnvironmentVariable("THOIFNET_DUAL_SUPPLY_CHECK") == "1";
        effects = scenario == "6g-effects";
        disconnect = effects || scenario == "6g-cut";
        twoBattles = disconnect || scenario == "6df";
        Install(room.Host);
        Record("start", new { Stopwatch.Frequency, AudioListener.volume, room.Host });
        if (twoBattles || smoke || extendedRoute) Check(AudioListener.volume == 0 && HeroDualCombatBridge.Enabled, "muted dual scenario");
        var pair = room.Pair!;
        if (room.Host)
        {
            yield return Wait("hero entry ready", () => room.CanBeginHero);
            room.BeginHero();
        }
        yield return Wait("actors", () => CoopSession.Hero?.CampEntered == true && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && (!room.Host || room.RemoteReady &&
            ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1].Ready));
        var run = observed = CoopSession.Hero!;
        var camp = run.Camp;
        Mark("actors" + room.Host);
        yield return Wait("both actors", () => Seen("actors" + !room.Host));
        if (extendedRoute) yield return HeroDualCamp.VerifyLocalMovement(room);
        reviewShop=checkCamp && reviewAward==6 &&
            Environment.GetEnvironmentVariable("THOIFNET_CAMP_INTERACTION")=="1";
        if (reviewShop) yield return ReviewShop(room,run);
        if (checkCamp && reviewAward == 0)
        {
            yield return Wait("P2 local controls", () => room.Host || HeroDualCamp.Visible, 20);
            yield return HeroCampMovementTest.CheckCamp(room);
        }
        if (room.Host)
        {
            if (twoBattles && !disconnect || extendedRoute) run.Shared.重开次数 = 1;
            var lift = UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None)
                .Single(n => (int)n.enumInteractableObject == 4003);
            foreach (var actor in ActorContexts.Actors) actor.Player.transform.position = lift.transform.position;
            Mark("lift");
        }
        yield return Wait("lift", () => Seen("lift"));
        camp.Local(CampAction.Wait);
        var page = LevelSelected.Instance;
        yield return Wait("select", () => camp.Selecting && (!room.Host || page.gameObject.activeInHierarchy &&
            !page.HideDuration && !page.CantOprate && !DynamicPanel.Instance.ExistTC &&
            !DynamicPanel.Instance.ExistTeaching && page.GetComponent<CanvasGroup>().alpha > .95f));
        if (room.Host)
        {
            page.Depart();
            if (DynamicPanel.Instance.ExistFrame && camp.Selecting) DynamicPanel.Instance.ComfirmNoBtn.onClick.Invoke();
        }
        yield return Wait("first battle playable", () => camp.Phase == CampPhase.Fighting &&
            room.World.Hud.Ready && room.World.Hud.BossMax > 0);
        Record("playable", new { pair.Store.DurableRevision });
        if (reviewAward != 0)
        {
            yield return ReviewBattle(room, run);
            yield break;
        }
        if (HeroDualCombatBridge.Enabled && room.Host)
            Record("hostActors", new { hostActorCount = ActorContexts.Actors.Count,
                ids = ActorContexts.Actors.Select(a => a.Id).ToArray(),
                hasP2 = GameObject.Find("THOIFNet-Player2") != null });
        if (HeroDualCombatBridge.Enabled && !room.Host)
            Record("guestEnemies", new {
                bosses = UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsSortMode.None).Count(ClientSceneLogic.NativeEnemy),
                performances = UnityEngine.Object.FindObjectsByType<BossPerformanceBase>(FindObjectsSortMode.None).Count(ClientSceneLogic.NativeEnemy) });
        if (extendedRoute)
        {
            yield return VerifyEncounter(room, run);
            if (Plugin.Isolated && Plugin.LoopbackTest) RecordNativeRoutes();
            if (checkSupply) yield return HeroDualCombatSync.VerifySingleSupply(room);
            Delegate[] prior = Array.Empty<Delegate>();
            if (checkRevival)
            {
                yield return VerifyCoopRevival(room, run);
                prior = BuffCallbacks().OfType<Action<object[]>>().Where(cb =>
                    BuffEventPatch.Inspect(cb).Owner == ActorContexts.Primary).ToArray();
            }
            yield return RetryBattle(room, run);
            yield return VerifyEncounter(room, run);
            if (checkRevival)
            {
                int remaining = BuffCallbacks().Intersect(prior).Count();
                Record("retryListeners", new { room.Epoch, previous = prior.Length, remaining });
                Check(remaining == 0, "old actor listeners released on retry");
            }
        }
        else if (disconnect || smoke)
        {
            yield return WaitForDual(room, run, 5001, 10000, 1);
            Checkpoint(room, run, "battle1");
            Mark("battle1" + room.Host);
            yield return Wait("both first battles", () => Seen("battle1" + !room.Host));
            if (smoke) yield return CombatSmoke.Run(room);
            if (effects) yield return WorldEffects.Run(room.Host);
        }
        else if (twoBattles) yield return RetryBattle(room, run);
        // Match HeroTwoBattlesTest's controlled win.
        uint battleEpoch = room.Epoch;
        float nextHit = Time.realtimeSinceStartup + 2;
        while ((room.Host || twoBattles || smoke || extendedRoute || checkCamp) && camp.Phase == CampPhase.Fighting)
        {
            foreach (var actor in ActorContexts.Actors)
                if (!actor.Dead) using (actor.Enter()) actor.Player.InvincibleTime = 3;
            var boss = Boss.Instance;
            if (room.Host && boss && boss.InCombat && !boss.Invincible && !boss.InvincibleStage && boss.CurHP > 0 &&
                Time.timeScale > 0 && Time.realtimeSinceStartup > nextHit &&
                !AudioMgr.m_EnemyAttackAudios.Any(source => source && !source.clip))
            {
                nextHit = Time.realtimeSinceStartup + 2;
                Record("Boss.Hit", new { boss.CurHP });
                boss.Hit(boss.CurHP * 3 + 100, 0, 999, false, type: DamageType.None);
            }
            yield return null;
        }
        bool Retried() => camp.Phase == CampPhase.Retrying || room.Epoch != battleEpoch;
        yield return Wait("battle outcome", () => Retried() || camp.Phase == CampPhase.Terminal ||
            camp.Phase == CampPhase.Rewards && pair.Store.Current!.Open?.Phase == "reward");
        if ((twoBattles || smoke || extendedRoute) && (Retried() || camp.Phase != CampPhase.Rewards || pair.Store.Current!.Open?.Phase != "reward"))
            throw new InvalidOperationException($"{scenario} expected first battle rewards, got {camp.Phase} at epoch {room.Epoch} (expected {battleEpoch})");
        if (Retried())
        {
            Record("retry", new { battleEpoch, room.Epoch });
            Mark("retry" + room.Host);
            yield return Wait("both retry", () => Seen("retry" + !room.Host));
        }
        else
        {
            if (camp.Phase == CampPhase.Rewards)
            {
                if (smoke) CombatSmoke.Rewards(room);
                Mark("reward" + room.Host);
                yield return Wait("both rewards", () => Seen("reward" + !room.Host));
                if (checkCamp)
                {
                    yield return SecondBattle(room, run, campOnly:true);
                    yield return CheckMealHud(room, run);
                    if (!room.Host) Plugin.Instance.LeaveRoom();
                    yield return Wait("camp disconnect", () => CoopSession.Hero == null && !Plugin.Instance.LeavingRoom);
                    yield return Wait("journal flushed", () => pair.Store.PendingWrite.IsCompletedSuccessfully);
                    Check(HeroCampMovementTest.Passed, "both camp movement chords obey native rules");
                    Complete(pair.Store);
                    yield break;
                }
                if (twoBattles)
                {
                    yield return SecondBattle(room, run);
                    Check(Seen("battle2True") && Seen("battle2False"), scenario + " both peers reached battle 2");
                    if (disconnect)
                    {
                        yield return CutAndReconcile(room, run);
                        yield break;
                    }
                }
                if (room.Host) run.Endgame.Abandon(run);
            }
            yield return Wait("terminal page", () => JieSuan_Final.m_Instance && JieSuan_Final.Instance.gameObject.activeInHierarchy &&
                JieSuan_Final.Instance.GetComponent<CanvasGroup>().alpha > .95f && pair.Store.Current!.Final != null &&
                pair.PendingWrite.IsCompletedSuccessfully);
            Record("terminal", new { pair.Store.Head, pair.Store.DurableRevision });
            if (smoke) Record("smokeEnd", new { pair.Store.Current!.Operation, pair.Store.Current.Final!.Basis.Run });
            Mark("terminal" + room.Host);
            yield return Wait("both terminal", () => Seen("terminal" + !room.Host));
        }
        if (!room.Host) Plugin.Instance.LeaveRoom();
        yield return Wait("terminal disconnect", () => CoopSession.Hero == null && !Plugin.Instance.LeavingRoom);
        yield return Wait("journal flushed", () => pair.Store.PendingWrite.IsCompletedSuccessfully);
        Complete(pair.Store);
    }

    private static void Complete(HeroPairStore store)
    {
        Record("cleanup", new { store.DurableRevision, store.Head, writes = writes.ToArray(),
            actors = ActorContexts.Actors.Count, Time.timeScale, AudioListener.volume });
        if (smoke) CombatSmoke.Teardown();
        Plugin.Log.LogInfo("HERO CAMP PASS Phase6Obs");
        Application.Quit();
    }
}

internal static partial class HeroDualCombatBridge
{
    internal static HeroFallbackReason TestRouteGate(int level, int task, int award, int encounter, HeroDlc dlc) =>
        HeroCombatModeGate.Evaluate(level, task, award, encounter, isFirstBattle: false, firstGrantsReady: true,
            hostDualClientEnabled: true, peerDualClientEnabled: true, permittedRoutes: null,
            hasUnverifiedEncounter: !SupportedEncounter(encounter, task), hasUnverifiedLifelineOrLoadout: false,
            enabledDlc: dlc, configuredTask: ConfiguredTask(award));
}

internal static partial class HeroDualCombatSync
{
    private static int testRolls;

    internal static void EnsureTestDrop(RewardTool __instance)
    {
        if (!supplies.Contains(__instance.gameObject)) return;
        testRolls++;
        __instance.Probability = 100;
    }

    internal static IEnumerator VerifySingleSupply(NetworkSession room)
    {
        const string ready = "checkSupplyReady", received = "checkSupplyReceived";
        var actor = ActorContexts.Primary!;
        if (room.Host)
        {
            yield return Wait("live P2 for drop", () => LiveGuestTarget && !EncounterFlow.Frozen, 5);
            // Separate P1 from the drop. Use the real host roll, then place its
            // reward over P2 to make the physical pickup independent of launch RNG.
            var at = actor.Player.transform.position;
            at.x = pose.CoreX > 0 ? -8f : 8f;
            using (actor.Enter()) HeroDualCombatBridge.PlaceArenaPlayer(actor.Player, at);
            Mark(ready);
            yield return Wait("native P2 supply roll", () => rewards.Count != 0 || lastPickup != 0, 16);
            int id = rewards.Count == 0 ? -1 : rewards.Values.Single();
            if (lastPickup == 0)
            {
                var reward = rewards.Keys.Single();
                yield return null;
                if (reward && lastPickup == 0)
                {
                    var body = reward.GetComponentInChildren<Rigidbody2D>();
                    body.gravityScale = 0;
                    body.linearVelocity = Vector2.zero;
                    body.position = new Vector2(pose.CoreX, pose.CoreY);
                }
            }
            yield return Wait("P2 supply receipt", () => lastPickup == 1 && pendingPickups.Count == 0 &&
                rewards.Count == 0 && Seen(received), 8);
            Check(testRolls == 1 && !RemoteDead, "one host roll and acknowledged P2 grant");
            HeroPhase6ObsTest.Record("dualSupply", new { room.Host, id, testRolls, lastPickup, pending = pendingPickups.Count });
        }
        else
        {
            yield return Wait("host ready to roll a supply", () => Seen(ready), 7);
            // Exercise the native spawn request only. The test does not spend a card.
            using (actor.Enter()) AccessTools.Method(typeof(GameManager), "AA1")
                .Invoke(BaseMonoSingleTon<GameManager>.Instance, new object[] { Supply });
            yield return Wait("P2 received one supply", () => lastPickup == 1, 22);
            Check(rewards.Count == 0 && !actor.Dead, "guest consumes only the confirmed supply");
            HeroPhase6ObsTest.Record("dualSupply", new { room.Host, lastPickup, localDrops = rewards.Count });
            Mark(received);
        }
    }
}
