using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;

namespace THOIFNet;

internal static class HeroDualCombatBridge
{
    private static ConfigEntry<bool> configEnabled = null!;

    internal static void Configure(ConfigFile config)
    {
        configEnabled = config.Bind("Coop", "HeroDualCombat", true,
            "Enable dual-client Hero combat on verified routes. Set false on either peer before connecting to use legacy host simulation.");
    }

    internal static bool Enabled
    {
        get
        {
#if THOIFNET_TEST
            if (Environment.GetEnvironmentVariable("THOIFNET_HERO_DUAL") is string value)
                return value == "1";
            if (Plugin.Isolated) return false;
#endif
            return configEnabled.Value;
        }
    }

    private static readonly HeroResultHandoverLatch latch = new();
    private static HeroChunkAssembler? assembler;
    private static HeroBattleResultPacket? staged;
    private static HeroBattleResultPacket? hostSnapshot;
    private static bool resultRequested;
    private static readonly HeroRetryCoordinator retryCoordinator = new();
    private static readonly HeroGuestCombatGate guestGate = new();
    private static readonly HeroDualLifeState life = new();
    internal static bool HostSingleP1Active => CoopSession.Host && DualActive &&
        CoopSession.HeroInFlow is HeroRun run && HeroDualLifeState.ExpectedHostActorCount(DualActive, run.Level) == 1;
    internal static bool GuestLocalCombatActive => !CoopSession.Host && DualActive &&
        CoopSession.HeroInFlow is HeroRun run && HeroDualLifeState.GuestLocalSimulationAllowed(DualActive, run.Level, guestGate.State);

    // The scene can be active before the first init chunk, including on the fallback path.
    internal static bool GuestBattle => Enabled && !CoopSession.Host && CoopSession.HeroInFlow is {Level: >= 0};

    internal static bool GuestPlayerStopped => GuestBattle && !GuestLocalCombatActive &&
        ActorContexts.Primary is { Id: 2 } guest && guest.Player == Player.Instance;

    internal static bool TeamDown => life.TeamDown;

    internal static void RecordDeath(HeroRun run, bool host)
    {
        life.RecordDeath(host);
        if (!CoopSession.Host) HeroDualCombatSync.PushDeath();
        if (!CoopSession.Host || !life.TeamDown || run.Endgame.TeamDown) return;
        run.Endgame.TeamDown = true;
        run.Endgame.TeamDownFrame = UnityEngine.Time.frameCount;
    }

    internal static bool DownedGuestSubmitted => staged is { Dead:true } && latch.P2Ready;

    internal static bool BeginGuestRevive(HeroRun run)
    {
        if (!HostSingleP1Active || life.TeamDown || !life.GuestDead || !latch.ReleaseDeadGuest(staged, run.PairBoundary))
            return false;
        staged = null;
        run.BattleFacts[1] = null;
        life.Revive(host:false);
        return true;
    }

    internal static bool ResumeGuest(uint epoch, ref uint current, uint next)
    {
        if (!GuestBattle || !DualActive || TerminalDecided ||
            CoopSession.HeroInFlow?.Camp.Phase != CampPhase.Fighting ||
            !guestGate.ResumeGuestLife(epoch, latch.Attempt, life, ref current, next)) return false;
        resultRequested = false;
        return true;
    }

    private static bool sceneEntered, sceneReady;
    private static Player? localPlayer;
    private static bool? pendingLifeline;
    internal static bool DualActive => latch.Attempt != Guid.Empty;
    internal static bool TerminalDecided => latch.Decided;
    internal static bool GuestInitReady => retryCoordinator.GuestReady(latch.Epoch, latch.Attempt);

    internal static void Reset()
    {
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
        BattlePanel.Instance.Hide();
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
        resultRequested = false;
        pendingLifeline = null;
    }

    private static HashSet<(int,int,int,int)> VerifiedRoutes()
    {
#if THOIFNET_TEST
        var value = Environment.GetEnvironmentVariable("THOIFNET_HERO_DUAL_ROUTES");
        if (value == null) return HeroCombatModeGate.DefaultRoutes();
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
        return HeroCombatModeGate.DefaultRoutes();
#endif
    }

    private static CoopActor? GuestActor => ActorContexts.Actors.Find(actor => actor.Id == 2);

    private static void Fallback(HeroRun run, string reason)
    {
        Reset();
        run.PairBoundary.Reset();
        Plugin.Log.LogInfo("HERO dual fallback " + reason);
    }

    private static void ApplyPendingLifeline()
    {
        if (pendingLifeline is bool available && GuestActor is CoopActor guest)
        {
            guest.LifelineAvailable = available;
            pendingLifeline = null;
        }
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
                room.Pair!.PeerDualCombat, VerifiedRoutes(),
                hasUnverifiedEncounter:false, hasUnverifiedLifelineOrLoadout:
                    d.CurEquipProps.Count != 4 || d.CurEquipSpellCards.Count != 4);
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
            HeroLevelCap=d.勇者模式等级上限, HeroLevelCap1=d.勇者模式等级上限1,
            CoinTotal=d.CoinTotal, UniqueIdIndex=run.OwnerUniqueIdIndex(2),
            Knapsack=d.CurKnapsack.Select(Record).ToArray(), StartingSlots=starting,
            SpellCardUniqueIds=d.CurSpellCard.Select(Id).ToArray(), CurseUniqueIds=d.Zuzhou.Select(Id).ToArray(),
            CurEquipPropUniqueIds=d.CurEquipProps.Select(Id).ToArray(),
            CurEquipSpellUniqueIds=d.CurEquipSpellCards.Select(Id).ToArray(),
            HotIds=d.CurHots.Select(h => h.id).ToArray(), AromaIds=d.当前香薰.ToArray(),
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
                payload.TaskId == run.Shared.CurTaskID && payload.AwardIndex == open.Level);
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
        var (status, kind) = latch.Receive(packet);
#if THOIFNET_TEST
        if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("latch.Receive", new {
            packet.Attempt, status = status.ToString(), kind = kind.ToString(), source = packet == hostSnapshot ? "host" : "guest" });
#endif
        if (status == HeroHandoverStatus.Ignored) return;
        hostSnapshot = null;
        staged = packet;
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
        var d = run.Personal(2);
        d.CurTaskID = p.TaskId;
        d.CurDataIndex = p.AwardIndex;
        d.CurData3 = p.CurData3;
        d.HeroHp = p.Hp;
        d.HeroExp = p.HeroExp;
        // Player.Init applies CurLevelSave1 through the native two-cap clamp.
        // Restore both caps before activation. Avoid the ambient HeroLevel
        // setter while the previous scene may still own Player.Instance.
        d.勇者模式等级上限 = p.HeroLevelCap;
        d.勇者模式等级上限1 = p.HeroLevelCap1;
        d.m_HeroLevel = p.HeroLevel;
        d.HeroSnowflakeFragment = p.SnowflakeFragment;
        d.CoinInner = p.CoinInner;
        d.CoinTotal = p.CoinTotal;
        d.CurKnapsack = p.Knapsack.Select(x => items[x.UniqueId]).ToList();
        d.CurSpellCard = p.SpellCardUniqueIds.Select(Resolve).ToList();
        d.Zuzhou = p.CurseUniqueIds.Select(Resolve).ToList();
        d.CurEquipProps = p.CurEquipPropUniqueIds.Select(Resolve).ToList();
        d.CurEquipSpellCards = p.CurEquipSpellUniqueIds.Select(Resolve).ToList();
        d.CurHots = hots;
        d.当前香薰 = p.AromaIds.ToList();
        run.OwnerUniqueIdIndex(2) = p.UniqueIdIndex;
        HeroEndgame.SavePersonalSnapshot(d);
        pendingLifeline = p.LifelineAvailable;
        ApplyPendingLifeline();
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
        Plugin.Instance.StartCoroutine(SpawnAfterCleanup(run, latch.Attempt, retry));
    }

    private static System.Collections.IEnumerator SpawnAfterCleanup(HeroRun run, Guid attempt, bool retry)
    {
        // OnEnter can run inside Addressables.Update. Leave its callback before
        // LoadAssetSync calls WaitForCompletion and pumps the resource manager.
        yield return null;
        if (!PreparingGuest || attempt != latch.Attempt || run.Leaving || Plugin.Instance.LeavingRoom ||
            CoopSession.HeroInFlow != run || NetworkSession.Instance?.Epoch != latch.Epoch) yield break;
        if (ActorContexts.Primary != null && !ActorContexts.Primary.Player) ActorContexts.Reset();
        if (ActorContexts.Primary != null) yield break;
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
        var container = new UnityEngine.GameObject("THOIFNet-Spawn");
        container.SetActive(false);
        try
        {
            var root = UnityEngine.Object.Instantiate(prefab, container.transform);
            var player = root.GetComponentInChildren<Player>(true);
            var actor = ActorContexts.Register(player, 2);
            actor.Data = run.Personal(2);
            var position = retry ? row.playerRestartPos : row.playerInitPos;
            if (!string.IsNullOrEmpty(position)) player.transform.position = ToolFun.StringToV2(position);
            using (actor.Enter()) root.transform.SetParent(null, true);
        }
        finally { UnityEngine.Object.Destroy(container); }
    }

    internal static bool PreparingGuest => Enabled && !CoopSession.Host && DualActive &&
        guestGate.State == GuestCombatState.InitApplied;

    internal static void Prepared(Player player)
    {
        if (!PreparingGuest || player != Player.Instance ||
            !guestGate.Advance(latch.Epoch, latch.Attempt, GuestCombatState.LocalP2Prepared)) return;
        localPlayer = player;
        HeroDualCombatSync.Prepared(player);
        var ready = HeroCombatWire.WriteReady(latch.Epoch, latch.Attempt);
        NetworkSession.Instance!.Send(Message.HeroCombatReady, writer => writer.Put(ready));
        var battle = BaseSingleTon<BattleManager>.Instance;
        if (pendingLifeline is bool available) battle.GZZY = available;
        pendingLifeline = null;
    }

    private static HeroBattleFacts Facts(CoopActor actor) => new() {
        HitTimes=Player.HitTimes, AllStageNoHit=Player.AllStageNoHit, AllStageNoKill=Player.AllStageNoKill,
        HeroPropAward=actor.HeroPropAward, UsedDreamDiary=actor.UsedDreamDiary, DelItemID=Player.DelItemID.ToArray()
    };

    private static HeroBattleResultPacket CaptureResult(HeroRun run, CoopActor guest)
    {
        using var scope = guest.Enter();
        var player = guest.Player;
        return new HeroBattleResultPacket {
            Epoch=latch.Epoch, Attempt=latch.Attempt, Facts=Facts(guest), Dead=guest.Dead,
            FinalHp=guest.Dead ? 0 : player.CurHP, FinalLevel=player.CurLevel, FinalExp=player.CurExp,
            FinalFragment=player.SnowflakeFragment, LifelineAvailable=guest.LifelineAvailable,
            EquipSpellTimes1=run.Personal(2).CurEquipSpellCards.Select(p => p.Times1).ToArray()
        };
    }

    internal static bool SendGuestResult(NetworkSession room, HeroRun run)
    {
        if (!Enabled || room.Host || !DualActive || guestGate.State == GuestCombatState.ResultSent ||
            room.Epoch != latch.Epoch || run.Camp.Phase != CampPhase.Fighting || !room.Connected) return false;
        if (!localPlayer || localPlayer != Player.Instance || guestGate.State < GuestCombatState.LocalP2Prepared)
        {
            Plugin.Log.LogInfo("HERO dual fallback: replica-only guest has no local P2 facts");
            return false;
        }
        if (guestGate.State == GuestCombatState.LocalP2Prepared)
            guestGate.Advance(room.Epoch, latch.Attempt, GuestCombatState.Fighting);
        var player = localPlayer!;
        var battle = BaseSingleTon<BattleManager>.Instance;
        bool dead = life.GuestDead || player.IsDie;
        var packet = new HeroBattleResultPacket {
            Epoch = latch.Epoch, Attempt = latch.Attempt,
            Facts = new HeroBattleFacts {
                HitTimes = Player.HitTimes, AllStageNoHit = Player.AllStageNoHit, AllStageNoKill = Player.AllStageNoKill,
                HeroPropAward = JieSuan_Temp.m_Instance?.PropAward ?? 0, UsedDreamDiary = battle.用过梦日记,
                DelItemID = Player.DelItemID.ToArray()
            },
            Dead = dead, FinalHp = dead ? 0 : player.CurHP,
            FinalLevel = player.CurLevel, FinalExp = player.CurExp, FinalFragment = player.SnowflakeFragment,
            LifelineAvailable = battle.GZZY,
            EquipSpellTimes1 = run.Personal(2).CurEquipSpellCards.Take(4).Select(p => p.Times1).ToArray()
        };
        var bytes = HeroCombatWire.WriteResult(packet);
        room.Send(Message.HeroCombatResult, writer => writer.Put(bytes));
        guestGate.Advance(room.Epoch, latch.Attempt, GuestCombatState.ResultSent);
        // Preserve epoch, core and life sequence for the host's 15s revive.
        if (!dead) HeroDualCombatSync.Reset();
#if THOIFNET_TEST
        if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("HeroCombatResult.sent", new { latch.Attempt, dead });
#endif
        return true;
    }

    // WorldReplication already interpolates the host anchor for the guest.
    // The native intro transports P1 from playerInitPos into the arena, but
    // it never runs on the guest. Join P1 once when controls open.
    private static readonly Func<WorldReplication, int, float, UnityEngine.Vector3> anchor =
        HarmonyLib.AccessTools.MethodDelegate<Func<WorldReplication, int, float, UnityEngine.Vector3>>(
            HarmonyLib.AccessTools.Method(typeof(WorldReplication), "Reference"));

    internal static void Tick(NetworkSession room, HeroRun run)
    {
        if (run.Leaving || Plugin.Instance.LeavingRoom || room.Epoch != latch.Epoch || !room.Connected) return;
        HeroDualCombatSync.Tick(room, run);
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
                var at = anchor(room.World, 1, room.Timing.RenderTime);
                localPlayer.transform.position = at;
                Player.Rigidbody2D.position = at;
                Player.Rigidbody2D.linearVelocity = UnityEngine.Vector2.zero;
                localPlayer.Free(true, false);
                BattlePanel.Instance.Show();
            }
            // Send the downed life reliably even if its last pose was lost.
            if ((resultRequested || life.GuestDead && guestGate.State == GuestCombatState.Fighting) &&
                run.Camp.Phase == CampPhase.Fighting)
            {
                resultRequested = false;
                SendGuestResult(room, run);
            }
            return;
        }
        if (run.Camp.Phase != CampPhase.Fighting || !latch.TakeTimeout(UnityEngine.Time.realtimeSinceStartupAsDouble)) return;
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
        var host = ActorContexts.Actors[0];
        using (host.Enter()) run.BattleFacts[0] = Facts(host);
        run.PairBoundary.RecordPeerResult(1, run.PairBoundary.ActiveAttempt);
        var (status, kind) = latch.Victory(room.Epoch, latch.Attempt,
            isFinal ? HeroVictoryKind.Final : HeroVictoryKind.Ordinary);
#if THOIFNET_TEST
        if (HeroPhase6ObsTest.Active) HeroPhase6ObsTest.Record("TryHandleVictory", new { isFinal, status = status.ToString() });
#endif
        if (status == HeroHandoverStatus.WaitingForPeer)
        {
            if (GuestActor is CoopActor guest) hostSnapshot = CaptureResult(run, guest);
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
        var packet = staged!;
        var d = run.Personal(2);
        d.HeroHp = packet.FinalHp;
        d.HeroExp = packet.FinalExp;
        d.HeroSnowflakeFragment = packet.FinalFragment;
        d.HeroLevel = packet.FinalLevel;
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

// After ResultSent the actor gate suppresses get_BuffContainer while the old
// P2 is still registered. Treat its buff indicator as having no active player.
[HarmonyLib.HarmonyPatch(typeof(Tool064), "Update")]
internal static class HeroDualTool064Guard
{
    private static bool Prefix(UnityEngine.GameObject ___child)
    {
        if (!HeroDualCombatBridge.GuestPlayerStopped) return true;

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
