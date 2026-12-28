using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;

namespace THOIFNet;

internal static partial class HeroDualCombatBridge
{
    private static ConfigEntry<bool> configEnabled = null!;
    internal static bool EnabledAtStartup { get; private set; }

    internal static void Configure(ConfigFile config)
    {
        configEnabled = config.Bind("Coop", "HeroDualCombat", true,
            "Run P2 locally in camp and battles when both peers enable it. Reconnect to apply changes. Restart if disabled at startup.");
        EnabledAtStartup = ReadSetting();
    }

    // ProxySpeed is installed once. Bind the advertised capability to this
    // connection so a config reload cannot switch actor layouts mid-battle.
    internal static bool CanEnable => EnabledAtStartup && ReadSetting();
    internal static bool Enabled => NetworkSession.Instance?.Pair?.LocalDualCombat ?? CanEnable;

    private static bool ReadSetting()
    {
#if THOIFNET_TEST
        if (Environment.GetEnvironmentVariable("THOIFNET_HERO_DUAL") is string value)
            return value == "1";
        if (Plugin.Isolated) return false;
#endif
        return configEnabled.Value;
    }

    private static readonly HeroResultHandoverLatch latch = new();
    private static HeroChunkAssembler? assembler;
    private static HeroBattleResultPacket? staged;
    private static HeroBattleResultPacket? hostSnapshot;
    private static bool resultRequested, reportedDown;
    private static HeroVictoryKind pendingSettlement;
    private static float hostWait;
    private static readonly HeroRetryCoordinator retryCoordinator = new();
    private static readonly HeroGuestCombatGate guestGate = new();
    private static readonly HeroDualLifeState life = new();
    internal static bool HostSingleP1Active => CoopSession.Host && DualActive &&
        (ArenaActive || CoopSession.HeroInFlow is HeroRun run && HeroDualLifeState.ExpectedHostActorCount(DualActive, run.Level) == 1);
    internal static bool GuestLocalCombatActive => !CoopSession.Host && DualActive &&
        (ArenaActive ? ArenaGuestActive : CoopSession.HeroInFlow is HeroRun run &&
            HeroDualLifeState.GuestLocalSimulationAllowed(DualActive, run.Level, guestGate.State));

    // The scene can be active before the first init chunk, including on the fallback path.
    internal static bool GuestBattle => !CoopSession.Host && (ArenaActive ||
        !CoopSession.Movement && CoopSession.Mode == CoopMode.BossBattle && ActorContexts.Primary is { Id:2 } ||
        CoopSession.HeroInFlow is {Level: >= 0} && Enabled);

    internal static bool GuestPlayerStopped => GuestBattle && !GuestLocalCombatActive &&
        ActorContexts.Primary is { Id: 2 } guest && guest.Player == Player.Instance;

    internal static bool TeamDown => life.TeamDown;

    internal static void RecordDeath(HeroRun? run, bool host)
    {
        life.RecordDeath(host);
        if (!CoopSession.Host) HeroDualCombatSync.PushDeath();
        if (!CoopSession.Host || !life.TeamDown) return;
        if (ArenaActive)
        {
            CoopSession.Complete(false);
            return;
        }
        if (run == null || run.Endgame.TeamDown) return;
        run.Endgame.TeamDown = true;
        run.Endgame.TeamDownFrame = UnityEngine.Time.frameCount;
    }

    internal static bool DownedGuestSubmitted => ArenaActive ? life.GuestDead :
        staged is { Provisional:true } && latch.P2Ready;

    private static bool RetireDeathReport(HeroRun run)
    {
        if (!latch.ReleaseDeadGuest(staged, run.PairBoundary)) return false;
        staged = null;
        run.BattleFacts[1] = null;
        return true;
    }

    internal static bool BeginGuestRevive(HeroRun? run)
    {
        if (!HostSingleP1Active || life.TeamDown || !life.GuestDead ||
            !ArenaActive && (run == null || !RetireDeathReport(run)))
            return false;
        life.Revive(host:false);
        return true;
    }

    internal static bool ResumeGuest(uint epoch, ref uint current, uint next)
    {
        if (ArenaActive)
            return !CoopSession.Host && ArenaFighting && epoch == arenaEpoch && life.AdoptGuestRevive(ref current, next);
        if (!GuestBattle || !DualActive || TerminalDecided ||
            CoopSession.HeroInFlow?.Camp.Phase != CampPhase.Fighting ||
            !guestGate.ResumeGuestLife(epoch, latch.Attempt, life, ref current, next)) return false;
        reportedDown = resultRequested = false;
        return true;
    }

    private static bool sceneEntered, sceneReady;
    private static Player? localPlayer;
    private static bool? pendingLifeline;
    internal static bool DualActive => ArenaActive || latch.Attempt != Guid.Empty;
    internal static bool TerminalDecided => latch.Decided;
    internal static bool WaitingForResult => DualActive && CoopSession.HeroInFlow?.Camp.Phase == CampPhase.Fighting &&
        (latch.P1Ready || resultRequested || guestGate.State == GuestCombatState.ResultSent);
    internal static bool GuestInitReady => ArenaActive ? NetworkSession.Instance?.RemoteReady == true :
        retryCoordinator.GuestReady(latch.Epoch, latch.Attempt);

    internal static void Reset()
    {
        if (arenaGuest is GuestCombatState.InitApplied or GuestCombatState.LocalP2Prepared)
        {
            // Leave can cancel the scene while P2 still owns the opening lock.
            BaseMonoSingleTon<GameManager>.Instance.CanOparte = true;
            BaseSingleTon<BattleManager>.Instance.BattleBefore = false;
        }
        arenaEpoch = 0;
        arenaGuest = GuestCombatState.None;
        latch.Reset();
        retryCoordinator.Reset();
        guestGate.Reset();
        sceneEntered = false;
        ClearRound();
    }

    internal static bool TryDecide()
    {
        if (!latch.TryDecide()) return false;
        retryCoordinator.Terminal();
        guestGate.Reset();
        sceneEntered = false;
        ClearRound();
        return true;
    }

    internal static void Disconnect()
    {
        // BattlePanel reads the live player's buffs in Update. Once Reset
        // closes the actor gate those getters are unavailable until teardown.
        if (GuestBattle && ActorContexts.Primary is { Id:2 }) CoopSession.CloseBattlePanel();
        // A guest waiting for a retry init or a deferred spawn cannot finish
        // Starting once the connection is gone. Native loading still owns its panel.
        if (Enabled && !CoopSession.Host && CoopSession.InHeroFlow && CoopSession.Starting &&
            CoopSession.Hero is { Level: >= 0, Leaving: false } run &&
            (sceneEntered || guestGate.Waiting || run.Camp.Phase == CampPhase.Rewards))
            CoopSession.Starting = false;
        Reset();
    }

    internal static bool RequestRetry(NetworkSession room, HeroRun run) =>
        retryCoordinator.Request(room.Epoch, latch.Attempt,
            run.Endgame.TeamDown ? HeroRetryCause.TeamDown : HeroRetryCause.Voluntary,
            Plugin.Instance.Paused, UnityEngine.Time.frameCount, run.Endgame.TeamDownFrame,
            run.Shared.重开次数, run.Level) == HeroRetryDecision.Accepted;

    internal static void ResetRound(uint epoch, bool host)
    {
        bool valid = host ? retryCoordinator.Restore(epoch) : guestGate.Retry(epoch);
        if (!valid) throw new InvalidOperationException("Unexpected Hero retry epoch");
        if (!host) StopGuestPlayer();
        latch.Reset();
        ClearRound();
    }

    internal static void StopGuestPlayer()
    {
        CoopSession.CloseBattlePanel();
        if (ActorContexts.Primary is { Id: 2 } old)
        {
            CoopSession.StopActors();
            if (old.Root) UnityEngine.Object.Destroy(old.Root);
        }
        ClientSceneLogic.ClearGuestEnemies();
    }

    // Unity invokes OnDestroy at frame end. Keep the old actor and its save
    // registered until UnRegisterEvent and the buff container have finished.
    internal static void AfterGuestCleanup(NetworkSession room, HeroRun run, Action resume)
    {
        uint epoch = room.Epoch;
        Plugin.Instance.StartCoroutine(TransitionCoroutine.Run(Wait(), room.FailHeroExit).GetEnumerator());

        System.Collections.IEnumerator Wait()
        {
            while (NetworkSession.Instance == room && room.Connected && room.Epoch == epoch &&
                CoopSession.HeroInFlow == run && !run.Leaving && !Plugin.Instance.LeavingRoom)
            {
                if (ActorContexts.Primary is { Id: 2 } old)
                {
                    if (old.Player || old.Root)
                    {
                        yield return null;
                        continue;
                    }
                    ActorContexts.Reset();
                }
                resume();
                yield break;
            }
            // Leaving before the old P2's OnDestroy cancels the deferred scene
            // change. No native loader has started that could clear Starting.
            if (room.Epoch == epoch && CoopSession.HeroInFlow == run && run.Level >= 0 &&
                (!room.Connected || Plugin.Instance.LeavingRoom))
                CoopSession.Starting = false;
        }
    }

    private static void ClearRound()
    {
        HeroDualCombatSync.Reset();
        life.Reset();
        localPlayer = null;
        sceneReady = false;
        assembler = null;
        staged = null;
        hostSnapshot = null;
        reportedDown = resultRequested = false;
        pendingSettlement = HeroVictoryKind.None;
        hostWait = 0;
        pendingLifeline = null;
    }

    private static HashSet<(int,int,int,int)>? TestRouteLimit()
    {
#if THOIFNET_TEST
        var value = Environment.GetEnvironmentVariable("THOIFNET_HERO_DUAL_ROUTES");
        if (value == null) return null;
        var routes = new HashSet<(int,int,int,int)>();
        foreach (var route in value.Split(';'))
        {
            var fields = route.Split(',');
            if (fields.Length == 4 && int.TryParse(fields[0], out int level) && int.TryParse(fields[1], out int task) &&
                int.TryParse(fields[2], out int award) && int.TryParse(fields[3], out int encounter))
                routes.Add((level, task, award, encounter));
        }
        return routes;
#else
        return null;
#endif
    }

    private static HeroDlc EnabledDlc(NetworkSession room) =>
        (room.Rules & HeroRules.Dlc) != 0 && room.Pair != null ? room.Pair.SharedDlc : HeroDlc.None;

    private static int? ConfiguredTask(int award) => award is 21 or 22
        ? BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward.AllConfigs.FirstOrDefault(row => row.id == award)?.taskID
        : null;

    private static bool SupportedEncounter(int row, int task)
    {
        if (row == -1) return true;
        var entries = HoreModeSettings.Instance.Data3s;
        if (row < 0 || row >= entries.Count) return false;
        var entry = entries[row];
        return HeroCombatModeGate.MatchesEncounter(row, (int)entry.Type) && entry.EventPrefab &&
            !entry.Levels.Contains(task);
    }

    private static CoopActor? GuestActor => ActorContexts.Actors.Find(actor => actor.Id == 2);

    private static bool RequiresHostSimulation(PlayerData guest)
    {
        var slots = guest.CurEquipSpellCards;
        if (guest.CurEquipProps.Count != 4 || slots.Count != 4) return true;
        return HeroCombatModeGate.RequiresHostSimulation(slots[2].ID, slots[0].ID, slots[1].ID,
            lasersReady:DataMgr.AttackTypeDic.ContainsKey("迟缓激光"),
            suppliesReady:DataMgr.AssetPathDic.ContainsKey("物资预制体"));
    }

    private static void Fallback(HeroRun run, string reason)
    {
        Reset();
        run.PairBoundary.Reset();
        Plugin.Log.LogInfo("HERO dual fallback " + reason);
    }

    internal static void Begin(NetworkSession room, HeroRun run, bool retry = false)
    {
        if (!Enabled || !room.Host) return;
        var store = room.Pair?.Store;
        var open = store?.Current?.Open;
        if (store == null || open == null || open.Phase != "battle" || open.Ending != null ||
            !Guid.TryParseExact(open.Attempt, "N", out var attempt) || attempt == Guid.Empty)
        {
            if (retry) Plugin.Instance.LeaveRoom();
            else Fallback(run, "missing battle or invalid attempt");
            return;
        }
        var d = run.Personal(2);
        if (!retry)
        {
            var reason = HeroCombatModeGate.Evaluate(run.Level, d.CurTaskID, open.Level, d.CurData3,
                run.Shared.Out.Count == 0, run.FirstGrants.CanAssembleCombatActor, Enabled,
                room.Pair!.PeerDualCombat, TestRouteLimit(),
                !SupportedEncounter(d.CurData3, d.CurTaskID), RequiresHostSimulation(d), EnabledDlc(room), ConfiguredTask(open.Level));
            if (reason != HeroFallbackReason.None)
            {
                Fallback(run, reason.ToString());
                return;
            }
        }

        byte[][] chunks;
        try
        {
            HeroCombatInitPayload? payload;
            if (retry)
            {
                if (!retryCoordinator.Restart(room.Epoch, attempt, store.Lines.Count, out payload) || payload == null)
                    throw new InvalidDataException("Invalid dual retry");
                // Native Again increments this after sending init, before P1 spawns.
                payload.StageDeaths = run.Shared.本关死亡次数 + 1;
            }
            else
            {
                payload = Extract(run, room.Epoch, attempt, store.Lines.Count, open.Level);
                if (!retryCoordinator.Begin(room.Epoch, attempt, payload))
                    throw new InvalidDataException("Duplicate Hero battle");
            }
            chunks = HeroChunkAssembler.Split(HeroCombatInitCodec.Encode(payload));
        }
        catch (InvalidDataException ex)
        {
            if (retry)
            {
                Plugin.Log.LogError(ex.Message);
                Plugin.Instance.LeaveRoom();
                return;
            }
            Fallback(run, HeroFallbackReason.UnverifiedLifelineOrLoadout + ": " + ex.Message);
            return;
        }
        run.PairBoundary.BeginDualClientBattle(open.Attempt);
        latch.Reset(room.Epoch, attempt);
        HeroDualCombatSync.Begin(room.Epoch, life);
        for (ushort i = 0; i < chunks.Length; i++)
        {
            var bytes = HeroCombatWire.WriteInitChunk(room.Epoch, attempt, i, (ushort)chunks.Length, chunks[i]);
            room.Send(Message.HeroCombatInit, writer => writer.Put(bytes));
        }
#if THOIFNET_TEST
        HeroPhase6ObsTest.InitSnapshot(run, "HeroCombatInit.sent", room.Epoch, attempt, chunks.Length);
#endif
    }

    private static HeroCombatInitPayload Extract(HeroRun run, uint epoch, Guid attempt, int revision, int award)
    {
        var d = run.Personal(2);
        static HeroPropRecord Record(Prop p) => new() {
            Id=p.ID, UniqueId=p.UniqueID, Times=p.Times, Times1=p.Times1, MaxTimes=p.MaxTimes
        };
        static int Id(Prop p) => p == null || p.ID < 0 ? -1 : p.UniqueID;
        var known = new HashSet<int>(d.CurKnapsack.Select(p => p.UniqueID));
        var starting = d.CurEquipProps.Concat(d.CurEquipSpellCards)
            .Where(p => Id(p) > 0 && known.Add(p.UniqueID)).Select(Record).ToArray();
        return new HeroCombatInitPayload {
            Epoch=epoch, Attempt=attempt, PairRevision=revision, Level=run.Level, TaskId=d.CurTaskID,
            AwardIndex=award, CurData3=d.CurData3, Hp=d.HeroHp, HeroExp=d.HeroExp,
            SnowflakeFragment=d.HeroSnowflakeFragment, HeroLevel=d.HeroLevel, CoinInner=d.CoinInner,
            HeroHpCap=d.勇者模式血量上限, HeroLevelCap=d.勇者模式等级上限, HeroLevelCap1=d.勇者模式等级上限1,
            CoinTotal=d.CoinTotal, UniqueIdIndex=run.OwnerUniqueIdIndex(2),
            Knapsack=d.CurKnapsack.Select(Record).ToArray(), StartingSlots=starting,
            SpellCardUniqueIds=d.CurSpellCard.Select(Id).ToArray(), CurseUniqueIds=d.Zuzhou.Select(Id).ToArray(),
            CurEquipPropUniqueIds=d.CurEquipProps.Select(Id).ToArray(),
            CurEquipSpellUniqueIds=d.CurEquipSpellCards.Select(Id).ToArray(),
            HotIds=d.CurHots.Select(h => h.id).ToArray(), AromaIds=d.当前香薰.ToArray(),
            HotPropIds=d.HotProp.ToArray(), LockedAromaIds=d.当前已锁香薰.Select(row => row.id).ToArray(),
            HealingDisabled=d.勇者模式禁疗 == 1, MinimumLevelThree=d.战前等级不低于3 == 1,
            CoinRate=d.局内代币获取倍率, FreeSpellChance=d.不消耗符卡概率, StageDeaths=run.Shared.本关死亡次数,
            LifelineAvailable=GuestActor?.LifelineAvailable ?? true
        };
    }

    internal static void Receive(NetworkSession room, Message type, int revision, byte[] bytes)
    {
        if (!Enabled || TerminalDecided || !room.Connected || CoopSession.HeroInFlow is not HeroRun run ||
            run.Leaving || Plugin.Instance.LeavingRoom) return;
        var open = room.Pair?.Store.Current?.Open;
        if (open == null || open.Phase != "battle" || open.Ending != null ||
            !Guid.TryParseExact(open.Attempt, "N", out var attempt)) return;
        if (!room.Host)
        {
            // Host requests facts with just the epoch/attempt header. Only the guest sends a result body.
            if (type == Message.HeroCombatResult && DualActive && latch.Attempt == attempt &&
                latch.Epoch == room.Epoch && HeroCombatWire.ReadReady(bytes) == (room.Epoch, attempt))
            {
                resultRequested = guestGate.State != GuestCombatState.ResultSent;
#if THOIFNET_TEST
                if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("HeroCombatResult.requestReceived", new { attempt, resultRequested });
#endif
                return;
            }
            if (type != Message.HeroCombatInit || DualActive ||
                run.Camp.Phase is not (CampPhase.Loading or CampPhase.Retrying)) return;
            var chunk = HeroCombatWire.ReadInitChunk(bytes);
            if (chunk.Epoch != room.Epoch || chunk.Attempt != attempt || !guestGate.CanApply(chunk.Epoch, attempt)) return;
            assembler ??= new HeroChunkAssembler(room.Epoch, attempt);
            var payload = assembler.Add(chunk.Epoch, attempt, chunk.Index, chunk.Total, chunk.Data);
            if (payload == null) return;
            HeroPacketFields.Require(payload.PairRevision == revision && payload.Level == run.Level &&
                payload.TaskId == run.Shared.CurTaskID && payload.AwardIndex == open.Level &&
                room.Pair!.PeerDualCombat && SupportedEncounter(payload.CurData3, payload.TaskId) &&
                HeroCombatModeGate.RouteStatus(payload.Level, payload.TaskId, payload.AwardIndex,
                    payload.CurData3, EnabledDlc(room), ConfiguredTask(open.Level)) == HeroFallbackReason.None);
            if (run.Camp.Phase == CampPhase.Retrying)
            {
                if (!guestGate.Waiting) throw new InvalidDataException("Unexpected Hero retry init");
                AfterGuestCleanup(room, run, () =>
                {
                    if (!guestGate.Waiting || run.Camp.Phase != CampPhase.Retrying) return;
                    run.Bind(2);
                    ApplyInit(run, payload, chunk.Total);
                    SpawnGuest(run, retry: true);
                    room.SceneReady();
                    sceneReady = true;
                });
                return;
            }
            ApplyInit(run, payload, chunk.Total);
            if (sceneEntered) BaseSingleTon<BattleManager>.Instance.OnEnter();
            return;
        }
        if (!DualActive || latch.Epoch != room.Epoch || latch.Attempt != attempt) return;
        if (type == Message.HeroCombatReady)
        {
            if (HeroCombatWire.ReadReady(bytes) == (room.Epoch, attempt))
            {
                if (!retryCoordinator.Ready(room.Epoch, attempt)) return;
#if THOIFNET_TEST
                if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("HeroCombatReady", new { attempt, GuestInitReady });
#endif
            }
            return;
        }
        if (type != Message.HeroCombatResult || !GuestInitReady || run.Camp.Phase != CampPhase.Fighting) return;
        AcceptResult(run, HeroCombatWire.ReadResult(bytes));
    }

    private static void AcceptResult(HeroRun run, HeroBattleResultPacket packet)
    {
        if (packet.Epoch != latch.Epoch || packet.Attempt != latch.Attempt || latch.P2Ready) return;
        var d = run.Personal(2);
        HeroPacketFields.Require(packet.ValidWallet(d.CurCoin1, d.CurTotalCoin1));
        var (status, kind) = latch.Receive(packet);
#if THOIFNET_TEST
        if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("latch.Receive", new {
            packet.Attempt, status = status.ToString(), kind = kind.ToString(), source = packet == hostSnapshot ? "host" : "guest" });
#endif
        if (status == HeroHandoverStatus.Ignored) return;
        hostSnapshot = null;
        staged = packet;
        if (packet.Dead) HeroDualCombatSync.ReturnUnclaimedPickups();
        if (packet.Dead && !life.GuestDead) RecordDeath(run, host:false);
        run.BattleFacts[1] = packet.Facts;
        run.PairBoundary.RecordPeerResult(2, packet.Attempt.ToString("N"));
        if (status == HeroHandoverStatus.ReadyToSettle) Settle(run, kind);
    }

    private static void ApplyInit(HeroRun run, HeroCombatInitPayload p, int chunks)
    {
        var items = p.Knapsack.Concat(p.StartingSlots).ToDictionary(x => x.UniqueId,
            x => new Prop(x.Id, x.UniqueId) { Times=x.Times, Times1=x.Times1, MaxTimes=x.MaxTimes });
        Prop Resolve(int id) => id > 0 ? items[id] : new Prop(-1, 0);
        var cfg = BaseSingleTon<ConfigManager>.Instance;
        var hots = p.HotIds.Select(id => cfg.cfgHot[id]).ToList();
        var lockedAromas = p.LockedAromaIds.Select(id => cfg.cfgAromaTherapy[id]).ToList();
        var d = run.Personal(2);
        d.CurTaskID = p.TaskId;
        d.CurDataIndex = p.AwardIndex;
        run.Shared.CurData3 = d.CurData3 = p.CurData3;
        // Native setters also update Player.Instance, which may still be the
        // previous scene's player. Player.Init consumes the snapshot below.
        d.勇者模式血量上限 = p.HeroHpCap;
        d.m_HeroHp = p.Hp;
        d.HeroExp = p.HeroExp;
        d.勇者模式等级上限 = p.HeroLevelCap;
        d.勇者模式等级上限1 = p.HeroLevelCap1;
        d.m_HeroLevel = p.HeroLevel;
        d.m_HeroSnowflakeFragment = p.SnowflakeFragment;
        d.CoinInner = d.CoinInner1 = p.CoinInner;
        d.CoinTotal = p.CoinTotal;
        d.CurKnapsack = p.Knapsack.Select(x => items[x.UniqueId]).ToList();
        d.CurSpellCard = p.SpellCardUniqueIds.Select(Resolve).ToList();
        d.Zuzhou = p.CurseUniqueIds.Select(Resolve).ToList();
        d.CurEquipProps = p.CurEquipPropUniqueIds.Select(Resolve).ToList();
        d.CurEquipSpellCards = p.CurEquipSpellUniqueIds.Select(Resolve).ToList();
        d.CurHots = hots;
        d.当前香薰 = p.AromaIds.ToList();
        // Player.Init reads the applied effects separately from the menu lists.
        // Replaying the departure routine here would grant starting items twice.
        d.HotProp = p.HotPropIds.ToList();
        d.当前已锁香薰 = lockedAromas;
        d.勇者模式禁疗 = p.HealingDisabled ? 1 : 0;
        d.战前等级不低于3 = p.MinimumLevelThree ? 1 : 0;
        d.局内代币获取倍率 = p.CoinRate;
        d.不消耗符卡概率 = p.FreeSpellChance;
        d.本关死亡次数 = p.StageDeaths;
        run.OwnerUniqueIdIndex(2) = p.UniqueIdIndex;
        HeroEndgame.SavePersonalSnapshot(d);
        // Scene and init may arrive in the same poll while the camp P2 still
        // awaits OnDestroy. Apply the battle's GZZY flag only after the new Player.Start.
        pendingLifeline = p.LifelineAvailable;
#if THOIFNET_TEST
        HeroPhase6ObsTest.InitSnapshot(run, "HeroCombatInit.applied", p.Epoch, p.Attempt, chunks);
#endif
        assembler = null;
        latch.Reset(p.Epoch, p.Attempt);
        guestGate.Apply(p.Epoch, p.Attempt);
        HeroDualCombatSync.Begin(p.Epoch, life);
    }

    internal static bool GuestNeedsInitGate(HeroRun run) =>
        Enabled && !CoopSession.Host && run.Level >= 0 && (guestGate.Waiting || assembler != null);

    internal static bool EnterGuestScene(HeroRun run)
    {
        sceneEntered = true;
        if (!DualActive || guestGate.State != GuestCombatState.InitApplied)
        {
            if (!GuestNeedsInitGate(run)) sceneReady = true;
            return false;
        }
        if (!sceneReady) NetworkSession.Instance!.SceneReady();
        sceneReady = true;
        run.Bind(2);
        return true;
    }

    // Native OnEnter runs the encounter action list and Again instantiates one or two bosses.
    // Activate only the player after registering its entire hierarchy.
    internal static void SpawnGuest(HeroRun run, bool retry)
    {
        // A scene-first fallback frame may already have disabled the native panel and spell controls.
        CoopHud.Clear();
        var attempt = latch.Attempt;
        uint epoch = latch.Epoch;
        // An exception after the first yield otherwise leaves the host waiting
        // forever for a HeroCombatReady that the guest cannot send.
        Plugin.Instance.StartCoroutine(TransitionCoroutine.Run(SpawnAfterCleanup(run, epoch, attempt, retry), error =>
        {
            if (epoch != latch.Epoch || attempt != latch.Attempt || CoopSession.HeroInFlow != run || run.Leaving) return;
            Plugin.Log.LogError("HERO local P2 initialization failed: " + error);
            CoopSession.Starting = false;
            Plugin.Instance.LeaveRoom();
        }).GetEnumerator());
    }

    private static System.Collections.IEnumerator SpawnAfterCleanup(HeroRun run, uint epoch, Guid attempt, bool retry)
    {
        var room = NetworkSession.Instance!;
        bool Current() => PreparingGuest && !ArenaActive && attempt == latch.Attempt && epoch == latch.Epoch &&
            !run.Leaving && !Plugin.Instance.LeavingRoom && CoopSession.HeroInFlow == run &&
            NetworkSession.Instance == room && room.Connected && room.Epoch == epoch;
        // OnEnter can run inside Addressables.Update. Leave its callback before
        // LoadAssetSync calls WaitForCompletion and pumps the resource manager.
        yield return null;
        if (!Current()) yield break;
        if (ActorContexts.Primary != null && !ActorContexts.Primary.Player) ActorContexts.Reset();
        if (ActorContexts.Primary is { Id:2 }) yield break; // Duplicate OnEnter before Player.Start.
        if (ActorContexts.Primary != null) throw new InvalidOperationException("Unexpected actor before Hero P2 spawn");
        run.Bind(2);
        // ClientBattlePatch skips the host encounter and intro. Player.Start
        // and PlayerNormal must already see a battle when P2 is activated.
        var battle = BaseSingleTon<BattleManager>.Instance;
        battle.IsIntermission = false;
        battle._currentLevelId = run.Level;
        battle.BattleAfter = false;
        var row = run.Row;
        var prefab = BaseSingleTon<AssetManager>.Instance.LoadAssetSync<UnityEngine.GameObject>(
            DataMgr.AssetPathDic[row.playerId]).Result;
        // WaitForCompletion can run callbacks which cancel this attempt.
        if (!Current()) yield break;
        SpawnLocalPlayer(prefab, retry ? row.playerRestartPos : row.playerInitPos, run.Personal(2));

        // Init runs inside Start, before the weapon and skill slots are ready.
        // Unity invokes Start separately, outside this guarded coroutine.
        var actor = ActorContexts.Primary!;
        float deadline = UnityEngine.Time.realtimeSinceStartup + 10;
        while (Current())
        {
            if (!actor.Player || actor != ActorContexts.Primary)
                throw new InvalidOperationException("Lost local Hero P2 during initialization");
            if (actor.Initialized && actor.Ready) break;
            if (UnityEngine.Time.realtimeSinceStartup >= deadline)
                throw new TimeoutException("Hero P2 Player.Start");
            yield return null;
        }
        if (!Current()) yield break;
        if (actor.Player != Player.Instance || !HeroDualCombatSync.Prepare(actor.Player))
            throw new InvalidOperationException("Invalid local Hero P2 bindings or PlayerCore");
        if (!guestGate.Advance(epoch, attempt, GuestCombatState.LocalP2Prepared))
            throw new InvalidOperationException("Unexpected Hero P2 ready transition");
        localPlayer = actor.Player;
        if (pendingLifeline is bool available) battle.GZZY = available;
        pendingLifeline = null;
        var ready = HeroCombatWire.WriteReady(epoch, attempt);
        room.Send(Message.HeroCombatReady, writer => writer.Put(ready));
    }

    private static void SpawnLocalPlayer(UnityEngine.GameObject prefab, string position, PlayerData? personal)
    {
        var container = new UnityEngine.GameObject("THOIFNet-Spawn");
        container.SetActive(false);
        try
        {
            var root = UnityEngine.Object.Instantiate(prefab, container.transform);
            var player = root.GetComponentInChildren<Player>(true);
            var actor = ActorContexts.Register(player, 2);
            if (personal != null) actor.Data = personal;
            // The sole actor takes Enter's ambient fast path. Install P2's
            // clean player state (including shield slots) before activation,
            // without overwriting this machine's focus or input state.
            ActorFields.ApplyPlayer(actor.State);
            if (!string.IsNullOrEmpty(position)) player.transform.position = ToolFun.StringToV2(position);
            using (actor.Enter()) root.transform.SetParent(null, true);
        }
        finally { UnityEngine.Object.Destroy(container); }
    }

    internal static bool PreparingGuest => Enabled && !CoopSession.Host && DualActive &&
        (ArenaActive ? arenaGuest : guestGate.State) == GuestCombatState.InitApplied;

    private static HeroBattleFacts Facts(CoopActor actor) => new() {
        HitTimes=Player.HitTimes, AllStageNoHit=Player.AllStageNoHit, AllStageNoKill=Player.AllStageNoKill,
        HeroPropAward=actor.HeroPropAward, UsedDreamDiary=actor.UsedDreamDiary, DelItemID=Player.DelItemID.ToArray()
    };

    private static HeroBattleResultPacket CaptureResult(HeroRun run, CoopActor guest)
    {
        using var scope = guest.Enter();
        var player = guest.Player;
        var d = run.Personal(2);
        bool dead = guest.Dead || !CoopSession.Host && (life.GuestDead || player.IsDie);
        // HeroLifeline swaps the native flag for host actors only.
        bool lifeline = CoopSession.Host ? guest.LifelineAvailable : BaseSingleTon<BattleManager>.Instance.GZZY;
        return new HeroBattleResultPacket {
            Epoch=latch.Epoch, Attempt=latch.Attempt, Facts=Facts(guest), Dead=dead,
            FinalHp=dead ? 0 : player.CurHP, FinalLevel=player.CurLevel, FinalExp=player.CurExp,
            FinalFragment=Math.Max(0, player.SnowflakeFragment), LifelineAvailable=lifeline,
            FinalCoinInner=Math.Max(0, d.CoinInner), FinalCoinTotal=d.CoinTotal,
            EquipSpellTimes1=d.CurEquipSpellCards.Take(4).Select(p => Math.Max(0, p.Times1)).ToArray()
        };
    }

    internal static bool SendGuestResult(NetworkSession room, HeroRun run)
    {
        if (!Enabled || room.Host || !DualActive || guestGate.State == GuestCombatState.ResultSent ||
            !resultRequested && (!life.GuestDead || reportedDown) ||
            room.Epoch != latch.Epoch || run.Camp.Phase != CampPhase.Fighting || !room.Connected) return false;
        if (!localPlayer || localPlayer != Player.Instance || guestGate.State < GuestCombatState.LocalP2Prepared ||
            GuestActor is not { CanSample:true } guest || guest.Player != localPlayer)
        {
            Plugin.Log.LogInfo("HERO dual fallback: replica-only guest has no local P2 facts");
            return false;
        }
        // ResolveHitAsync waits before applying damage and HitTimes. A result
        // request can follow the hit in the same network poll. Freeze P2 only
        // after that hit or its native lifeline has actually settled.
        if (!life.GuestDead && (guest.Player.m_Hiting || guest.Player.复活中))
        {
            resultRequested = true;
            return false;
        }
        if (guestGate.State == GuestCombatState.LocalP2Prepared)
            guestGate.Advance(room.Epoch, latch.Attempt, GuestCombatState.Fighting);
        // A downed player still earns XP from a stage break and shots in flight.
        // Keep the actor's property setters available until the ordered victory request.
        var packet = CaptureResult(run, guest);
        packet.Provisional = !resultRequested;
        var bytes = HeroCombatWire.WriteResult(packet);
        room.Send(Message.HeroCombatResult, writer => writer.Put(bytes));
        resultRequested = false;
        if (packet.Provisional) reportedDown = true;
        else
        {
            guestGate.Advance(room.Epoch, latch.Attempt, GuestCombatState.ResultSent);
            HeroDualCombatSync.Reset();
        }
#if THOIFNET_TEST
        if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("HeroCombatResult.sent", new { latch.Attempt, dead = packet.Dead });
#endif
        return true;
    }

    internal static void Tick(NetworkSession room, HeroRun run)
    {
        if (run.Leaving || Plugin.Instance.LeavingRoom || room.Epoch != latch.Epoch || !room.Connected) return;
        if (!room.Host)
        {
            if (run.Camp.Phase == CampPhase.Fighting && guestGate.State == GuestCombatState.LocalP2Prepared &&
                localPlayer && !life.GuestDead && room.World.CampViewReady &&
                guestGate.Advance(room.Epoch, latch.Attempt, GuestCombatState.Fighting))
            {
                var battle = BaseSingleTon<BattleManager>.Instance;
                battle.IsIntermission = battle.BattleBefore = battle.BattleAfter = false;
                Player.PlayerCantOprate = localPlayer!.CantOparate = localPlayer.StaticTime = 0;
                Player.CanShoot = Player.CanLevelShoot = Player.CanFukaShoot = true;
                localPlayer.CanFly = 1;
                // P2 skips the intro transport. Use P1's arrival point, with
                // the same separation as a locally simulated pair.
                var at = room.World.Reference(1, room.Timing.RenderTime);
                const float spacing = 1.5f;
                var camera = CameraFollow.Instance;
                if (camera && camera.m_TempAirWall && camera.m_TempAirWall.activeInHierarchy)
                {
                    var walls = HeroCamp.Walls;
                    float left = at.x - walls.z - .5f;
                    float right = walls.w - at.x - .5f;
                    if (left >= spacing || left >= right) at.x -= Math.Max(0, Math.Min(left, spacing));
                    else at.x += Math.Max(0, Math.Min(right, spacing));
                }
                else at.x -= spacing;
                PlaceArenaPlayer(localPlayer, at);
                localPlayer.Free(true, false);
                BattlePanel.Instance.Show();
            }
            // The host must never use P2's pre-intro spawn as a collision target.
            if (guestGate.State >= GuestCombatState.Fighting) HeroDualCombatSync.Tick(room, run);
            // Send the downed life reliably even if its last pose was lost.
            if ((resultRequested || life.GuestDead && !reportedDown && guestGate.State == GuestCombatState.Fighting) &&
                run.Camp.Phase == CampPhase.Fighting)
                SendGuestResult(room, run);
            return;
        }
        HeroDualCombatSync.Tick(room, run);
        if (pendingSettlement != HeroVictoryKind.None)
        {
            if (!Plugin.Instance.Paused && run.Camp.Phase == CampPhase.Fighting)
            {
                hostWait += UnityEngine.Time.unscaledDeltaTime;
                Settle(run, pendingSettlement);
            }
            return;
        }
        if (run.Camp.Phase != CampPhase.Fighting ||
            !latch.TakeTimeout(UnityEngine.Time.realtimeSinceStartupAsDouble, Plugin.Instance.Paused)) return;
        if (hostSnapshot == null)
        {
            Plugin.Log.LogError("HERO dual result timeout: neither peer supplied P2 facts, closing without live capture");
            Plugin.Instance.LeaveRoom();
            return;
        }
        Plugin.Log.LogInfo($"HERO dual result timeout after {HeroResultHandoverLatch.PeerWaitSeconds}s: using host P2 facts");
        AcceptResult(run, hostSnapshot);
    }

    internal static bool TryHandleVictory(HeroRun run, bool isFinal)
    {
        if (!DualActive) return false;
        var room = NetworkSession.Instance!;
        if (!room.Host) return SendGuestResult(room, run);
        if (run.Camp.Phase != CampPhase.Fighting || room.Epoch != latch.Epoch ||
            run.PairBoundary.ActiveAttempt != latch.Attempt.ToString("N")) return false;
        if (latch.P1Ready) return true;
        HeroDualCombatSync.Reset();
        // Even a downed peer must report again after the last XP credit.
        // A late provisional result cannot satisfy the victory latch.
        if (DownedGuestSubmitted && !RetireDeathReport(run))
        {
            Plugin.Log.LogError("HERO stale death report at victory");
            Plugin.Instance.LeaveRoom();
            return true;
        }
        run.PairBoundary.RecordPeerResult(1, run.PairBoundary.ActiveAttempt);
        var (status, kind) = latch.Victory(room.Epoch, latch.Attempt,
            isFinal ? HeroVictoryKind.Final : HeroVictoryKind.Ordinary);
#if THOIFNET_TEST
        if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("TryHandleVictory", new { isFinal, status = status.ToString() });
#endif
        if (status == HeroHandoverStatus.WaitingForPeer)
        {
            if (GuestActor is { CanSample:true } guest) hostSnapshot = CaptureResult(run, guest);
            latch.WaitForResult(UnityEngine.Time.realtimeSinceStartupAsDouble);
            var request = HeroCombatWire.WriteReady(room.Epoch, latch.Attempt);
            room.Send(Message.HeroCombatResult, writer => writer.Put(request));
#if THOIFNET_TEST
            if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("HeroCombatResult.request", new { latch.Attempt });
#endif
        }
        if (status == HeroHandoverStatus.ReadyToSettle) Settle(run, kind);
        return true;
    }

    private static void Settle(HeroRun run, HeroVictoryKind kind)
    {
        // The host can disappear while the last hit or P2's report is pending.
        // Keep the pair boundary closed until both results can be committed.
        if (ActorContexts.Primary is not { Id:1, CanSample:true } host ||
            !host.Root || staged is not { } packet)
        {
            pendingSettlement = HeroVictoryKind.None;
            Plugin.Log.LogError("HERO dual victory lost its host actor or peer report, closing without live capture");
            Plugin.Instance.LeaveRoom();
            return;
        }
        // The last projectile and the boss defeat may share a frame. Let
        // ResolveHitAsync finish and account for any native revival before payout.
        if (!host.Dead && (host.Player.复活中 || host.Player.m_Hiting && host.Player.CurHP > 0) &&
            hostWait < HeroResultHandoverLatch.PeerWaitSeconds)
        {
            pendingSettlement = kind;
            return;
        }
        pendingSettlement = HeroVictoryKind.None;
        using (host.Enter()) run.BattleFacts[0] = Facts(host);
        var d = run.Personal(2);
        // Only the host runs Boss. A broken stage rules out a no-attack
        // bonus for both players, even if P2 submitted before the break.
        if (run.BattleFacts[0]?.AllStageNoKill == 0) packet.Facts.AllStageNoKill = 0;
        // After the first battle, native setters also change Player.Instance
        // (P1) and clamp against the ambient save. Keep P2's caps and match
        // RestoreActor's one HP when a downed player survives a normal victory.
        float hp = packet.Dead && kind == HeroVictoryKind.Ordinary ? 1 : packet.FinalHp;
        d.m_HeroHp = UnityEngine.Mathf.Clamp(hp, 0, d.勇者模式血量上限);
        d.HeroExp = packet.FinalExp;
        d.m_HeroSnowflakeFragment = packet.FinalFragment;
        d.m_HeroLevel = UnityEngine.Mathf.Clamp(packet.FinalLevel, 0, Math.Min(d.勇者模式等级上限, d.勇者模式等级上限1));
        d.CoinInner = d.CoinInner1 = packet.FinalCoinInner;
        d.CoinTotal = packet.FinalCoinTotal;
        for (int i = 0; i < 4; i++) d.CurEquipSpellCards[i].Times1 = packet.EquipSpellTimes1[i];
        if (GuestActor is CoopActor guest)
        {
            guest.LifelineAvailable = packet.LifelineAvailable;
            guest.Dead = packet.Dead;
        }
        staged = null;
        if (kind == HeroVictoryKind.Final) run.Endgame.Conclude(run, "victory");
        else run.Rewards.Complete(run);
    }
}

// A queued panel fade can enable the HUD after the old P2 was stopped.
[HarmonyLib.HarmonyPatch(typeof(BattlePanel), "Update")]
internal static class GuestBattlePanelGuard
{
    private static bool Prefix(BattlePanel __instance)
    {
        if (!CoopSession.Active || CoopSession.Movement) return true;
        if (HeroDualCombatBridge.GuestPlayerStopped || !__instance.嗨到爆) return false;
        // The cheer-stick gauge reads Player.Instance and its buff container.
        // A delayed fade can reactivate it between the old and new Player.Start.
        if (!__instance.嗨到爆.activeInHierarchy) return true;
        if (!Player.Instance) return false;
        return CoopSession.Host || ActorContexts.LocalGuestActive &&
            ActorContexts.Primary is { Id:2, CanSample:true } guest &&
            guest.Player == Player.Instance;
    }
}

// Tool064 outlives local control during camp interactions as well as after
// ResultSent. Its Update reads BuffContainer even when the actor gate blocks it.
[HarmonyLib.HarmonyPatch(typeof(Tool064), "Update")]
internal static class HeroDualTool064Guard
{
    private static bool Prefix(UnityEngine.GameObject ___child)
    {
        if (!CoopSession.Active || CoopSession.Host) return true;
        if (___child && ActorContexts.LocalGuestActive &&
            ActorContexts.Primary is { Id: 2, Destroying: false } guest &&
            guest.Player && guest.Player == Player.Instance) return true;

        if (___child) UnityExtensions.SetActiveSafe(___child, false);
        return false;
    }
}

// SecretDoorSpell is outside ActorMethodPatch. A readable PlayerJump must
// not let an outstanding passage advance while the old P2 is stopped.
[HarmonyLib.HarmonyPatch(typeof(SecretDoorSpell), "FixedUpdate")]
internal static class HeroDualPassageGuard
{
    private static bool Prefix() => !HeroDualCombatBridge.GuestPlayerStopped;
}

// Terminal resets the latch before all guest projectile visuals have stopped.
// Update and Show both index the selected scale list by Player.CurLevel.
[HarmonyLib.HarmonyPatch(typeof(AdjustScaleJ))]
internal static class HeroDualScaleGuard
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return HarmonyLib.AccessTools.Method(typeof(AdjustScaleJ), "Update");
        yield return HarmonyLib.AccessTools.Method(typeof(AdjustScaleJ), nameof(AdjustScaleJ.Show));
    }

    private static bool Prefix(List<float> ___LevelScaleRate1, List<float> ___LevelScaleRate2)
    {
        if (!HeroDualCombatBridge.GuestBattle ||
            (!HeroDualCombatBridge.DualActive && ActorContexts.Primary?.Id != 2))
            return true;

        // PlayerShoot stays readable during teardown, but the scale rate
        // is gated and Show must not start another tween on the retiring P2.
        if (HeroDualCombatBridge.GuestPlayerStopped) return false;

        var player = Player.Instance;
        if (!player || !player.PlayerShoot) return false;
        var rates = player.PlayerShoot.CurLevel == EnumAttackType.A4 ? ___LevelScaleRate1 : ___LevelScaleRate2;
        return (uint)player.CurLevel < (uint)rates.Count;
    }
}
