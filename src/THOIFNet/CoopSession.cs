using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal enum CoopMode : byte { None, Hero, BossLobby, BossBattle }

internal static class CoopSession
{
    internal static HeroRun? Hero;
    internal static CoopMode Mode { get; private set; }
    internal static bool InHeroFlow => Mode == CoopMode.Hero;
    internal static bool InBossFlow => Mode is CoopMode.BossLobby or CoopMode.BossBattle;

    // Runtime hooks use the current flow. The retained run still owns its save bindings.
    internal static HeroRun? HeroInFlow => InHeroFlow ? RequireHeroFlow() : null;
    // Hooks that only change native behavior still check the same invariant as data access.
    internal static bool HeroHooksActive
    {
        get
        {
            if (!InHeroFlow) return false;
            AssertHeroFlow();
            return true;
        }
    }
    internal static HeroRun RequireHeroFlow()
    {
        AssertHeroFlow();
        return Hero!;
    }

    [System.Diagnostics.Conditional("THOIFNET_TEST")]
    internal static void AssertHeroFlow()
    {
        if (!InHeroFlow || Hero!.Suspended)
            throw new InvalidOperationException("Hero gameplay executed outside the active Hero flow: " + Mode);
    }

    internal static bool CampOverlay => Mode == CoopMode.BossLobby && Hero is {Suspended:true};
    internal static HeroRun? CampScene => CampOverlay ? Hero : HeroInFlow is {Level:-1} run ? run : null;
    internal static bool HeroBlocksInput(int actor) => CampOverlay || InHeroFlow && RequireHeroFlow().Camp.Blocks(actor);
    private static HeroSaveBindings? bossSaves;
    private static PlayerData? bossData;
    private static Action? sceneBindings;

    internal static void EnterBoss()
    {
        var run = RequireHeroFlow();
        HeroDualCamp.Suspend();
        run.StashBindings();
        run.Suspend();
        Mode = CoopMode.BossLobby;
        CreateBossBindings();
    }

    internal static void BindBoss()
    {
        var sm = BaseSingleTon<SaveManager>.Instance;
        bossSaves!.Bind(sm);
        Player.Data = sm.CurSave1Data.Data;
        if (FuKaDaoJuPanel.m_Instance) FuKaDaoJuPanel.m_Instance.Data = Player.Data;
    }

    private static void CreateBossBindings()
    {
        var sm = BaseSingleTon<SaveManager>.Instance;
        var settings = HeroSaveBindings.CopySettings(sm.SettingData);
        sm.Save1 = new Save1();
        sm.Save2 = new Save2 { SettingData=settings, CurIndex=3, Old=3 };
        sm.Save3 = new Save3();
        sm.Save4 = new Save4();
        sm.SettingData = settings;
        sm.OldIndex = 3;
        sm.SetCurSaveData(3);
        bossData = sm.CurSave1Data.Data;
        bossSaves = new HeroSaveBindings(sm);
        Template = BaseMonoSingleTon<GameManager>.Instance.InitData;
        BindBoss();
    }

    private static void ReleaseBossBindings()
    {
        if (bossSaves == null) return;
        UnityEngine.Object.Destroy(bossData);
        bossData = null;
        bossSaves = null;
    }

    internal static void ExitBoss()
    {
        var run = Hero!;
        run.CheckBindings();
        CombatTips.Release();
        BattleVisuals.Clear();
        EquipmentVisuals.Clear();
        run.RestoreBindings();
        ReleaseBossBindings();
        Template = run.Shared;
        Mode = CoopMode.Hero;
        run.Resume();
        NetworkSession.Instance?.World.RestoreCampMovement();
    }

    internal static bool BossReturnFailed { get; private set; }

    internal static IEnumerator GuardedBossReturn(NetworkSession room) =>
        TransitionCoroutine.Run(ReturnBossToCamp(room),exception=>{
            Plugin.Log.LogError("Boss return to camp failed: " + exception);
            BossReturnFailed = true;
            sceneBindings = null;
            Starting = true;
            Time.timeScale = 0;
            Plugin.Instance.RequireRestart();
            room.StopTransport();
        }).GetEnumerator();

    private static IEnumerator ReturnBossToCamp(NetworkSession room)
    {
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Scene.BossToCamp");
#endif
        var run = Hero!;
        run.RestoringCamp = true;
        Starting = true;
        HeroDualCombatBridge.EndArena();
        EncounterFlow.Clear();
        RoundPresentation.Reset();
        Plugin.Instance.ResetPauseForRound();
        CloseBattlePanel();
        if (Host)
        {
            EventMgr.ExecuteEvent(EventName.BGMClose, new object[] { .5f });
            StopActors();
            BaseSingleTon<BattleManager>.Instance.ClearEnemy();
            foreach (var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsInactive.Include,FindObjectsSortMode.None))
                PresentationBossCleanup.Destroy(boss);
            yield return new WaitForEndOfFrame();
            foreach (var actor in ActorContexts.Actors)
            {
                if (actor.Id == 2) UnityEngine.Object.Destroy(actor.Data);
                if (actor.Root != null) UnityEngine.Object.Destroy(actor.Root);
            }
            yield return new WaitForEndOfFrame();
            ActorContexts.Reset();
        }
        else if (ActorContexts.Primary is {Id:2} guest)
        {
            // P2's OnDestroy still needs the temporary Boss save and owner.
            StopActors();
            if (guest.Root) UnityEngine.Object.Destroy(guest.Root);
            yield return new WaitForEndOfFrame();
            ActorContexts.Reset();
        }
        BindBoss();
        room.InBattle = false;
        sceneBindings = () => {
            room.ResetScene(room.Epoch+1);
            EquipmentVisuals.Clear();
            Mode = CoopMode.BossLobby;
            run.BindCampCopy();
            run.Camp.RestoreCamp(run);
        };
        Finished = false; Result = ""; MainBoss = null;
        Time.timeScale = 1;
        BaseSingleTon<BattleManager>.Instance.Skip = true;
        LoadingPanel.Instance.Type = 0;
        BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,
            BaseSingleTon<ConfigManager>.Instance.cfgLevel[-1]);
        var deadline = Time.realtimeSinceStartup + 45;
#if THOIFNET_TEST
        if (HeroExpeditionTest.BossReturnFault=="timeout") deadline=Time.realtimeSinceStartup;
#endif
        while (!run.CampEntered || !run.CampWork.IsCompleted || LoadingPanel.Instance.gameObject.activeInHierarchy ||
            Host && (!run.Camp.RestoreDispatched || !ActorContexts.HasPlayerPair))
        {
            if (run.CampWork.IsCompleted && !run.CampWork.IsCompletedSuccessfully)
                run.CampWork.GetAwaiter().GetResult();
            if (Time.realtimeSinceStartup >= deadline)
                throw new TimeoutException("Expedition return did not finish loading A999");
            yield return null;
        }
        run.CampWork.GetAwaiter().GetResult();
        if (Host) run.Camp.PlaceRestoredPlayers();
        run.CheckBindings();
        if (!Plugin.Instance.LeavingRoom) room.CheckExpeditionBasis();
        BindBoss();
        run.ReleaseCampCopy();
        Time.timeScale = 0;
        Starting = false;
        run.RestoringCamp = false;
        if (room.Connected && !Plugin.Instance.LeavingRoom)
        {
            if (Host) room.Send(Message.Ready,w=>w.Put(room.Epoch));
            else room.SceneReady();
            room.ResetDisplayedPage();
        }
    }

    internal static void ApplySceneBindings()
    {
        var bind = sceneBindings;
        sceneBindings = null;
        bind?.Invoke();
    }

    internal static void OpenBossLobby()
    {
        if (Mode == CoopMode.None) Mode = CoopMode.BossLobby;
    }

    internal static void CloseBossLobby()
    {
        if (Mode == CoopMode.BossLobby) Mode = CoopMode.None;
    }

    internal static bool Active;
    internal static bool Movement =>
#if THOIFNET_TEST
        NetworkSession.Instance?.Pilot!=null;
#else
        false;
#endif
    internal static bool Host;
    internal static bool Starting;
    internal static bool Finished;
    internal static string Result = "";
    internal static PlayerData Template = null!;
    internal static float WorldBulletSpeed=1,WorldDisarm;
    internal static Boss? MainBoss;
    private static bool leaving;
    private static HeroSaveBindings? originalSaves;
    private static PlayerData? originalPlayer, originalPanel;
    internal static readonly AccessTools.FieldRef<GameManager,int> TaskId=AccessTools.FieldRefAccess<GameManager,int>("m_CurTaskId");
    private static bool originalPractice,originalHero,originalBossMake,originalChallenge,originalDrm;
    private static int originalTask,originalLevel,originalGroup,originalStage,originalIndex,originalBattleStep;
    private static RowCfgPracticeMode originalPracticeConfig=null!;
    private static System.Collections.Generic.List<int> originalLevels=null!;

#if THOIFNET_TEST
    internal static void BeginLocal() => Begin(true);
#endif

    // A leave that stopped while still tearing down owns the battle scene. Nothing may start a new
    // room or round in that state. This is keyed on `leaving`, not on save restoration, so an
    // ordinary finished leave still permits the next round.
    internal static bool Unsafe=>Active && leaving;
    private static bool BattleSceneActive()
    {
        var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        return scene.IsValid() && scene.name==EncounterCatalog.Level.sceneId;
    }

    internal static void Begin(bool host, bool hero = false)
    {
        if (Active)
        {
            if (!InBossFlow || hero) throw new InvalidOperationException("Another run owns the save containers");
            StartStage();
            return;
        }
        Active = true;
#if THOIFNET_TEST
        if(Plugin.Isolated) Plugin.Instance.TestRunning=true;
#endif
        Host = host;
        var sm = BaseSingleTon<SaveManager>.Instance;
        var gm = BaseMonoSingleTon<GameManager>.Instance;
        originalSaves = new HeroSaveBindings(sm);
        originalPlayer = Player.Data;
        originalPanel = FuKaDaoJuPanel.m_Instance ? FuKaDaoJuPanel.m_Instance.Data : null;
        originalPractice=gm.PracticeMode;originalHero=gm.HeroMode;originalBossMake=gm.BossMake;originalChallenge=gm.Challenge;originalDrm=sm.SettingData.DRM;
        originalBattleStep=BaseSingleTon<BattleManager>.Instance.Step;originalTask=gm.CurTaskId;originalLevel=gm.CurLevelIndex;originalLevels=gm.CurTaskLevels;originalGroup=gm.CurPracticeGroupIndex;originalStage=gm.CurPracticeStageIndex;originalIndex=gm.CurIndex;originalPracticeConfig=gm.Cur;
        if (hero)
        {
            Hero = new HeroRun();
            Mode = CoopMode.Hero;
            try
            {
                gm.PracticeMode = false; gm.BossMake = false; gm.Challenge = false;
                Hero.Initialize(gm);
                NetworkSession.Instance!.Pair!.Open(Hero);
            }
            catch
            {
                Hero.Restore(); Hero = null; Active = false; Mode = CoopMode.None;
                gm.HeroMode = originalHero; gm.PracticeMode = originalPractice;
                gm.BossMake = originalBossMake; gm.Challenge = originalChallenge;
                throw;
            }
            Starting = true;
            Template = Hero.Shared;
            MainMenuPanel.Instance.Hide();
            MainMenuPanel.Instance.gameObject.SetActive(false);
            // The lobby already hid the menu, so DelayHide never closes its music.
            // Cancel pending loads too, before the camp can request its own track.
            EventMgr.ExecuteEvent(EventName.BGMClose);
            BaseSingleTon<BattleManager>.Instance.GotoIntermission();
            return;
        }
        Mode = CoopMode.BossBattle;
        CreateBossBindings();
        gm.HeroMode = false;
        gm.PracticeMode = false;
        gm.BossMake = false;
        EncounterCatalog.Configure();
        gm.CanOparte = true;
        MainMenuPanel.Instance.Hide();
        MainMenuPanel.Instance.gameObject.SetActive(false);
        LanguageSelectPanel.Instance.gameObject.SetActive(false);
        ResolutionPanel.Instance.gameObject.SetActive(false);
        Plugin.Log.LogInfo("Starting isolated cooperative "+EncounterCatalog.Caption(EncounterCatalog.Current));
        StartStage();
    }

    internal static void RestorePlayerBindings(SaveManager saves)
    {
        originalSaves!.Bind(saves);
        Player.Data = originalPlayer!;
        if (FuKaDaoJuPanel.m_Instance) FuKaDaoJuPanel.m_Instance.Data = originalPanel!;
    }

    internal static void CloseBattlePanel()
    {
        CombatTips.Clear();
        // Hide can wait for its cooldown or fade. The native status HUD must
        // stop updating before Player.Instance changes and Start binds the new player.
        var panel = BattlePanel.m_Instance;
        if (!panel) return;
        panel.Hide();
        panel.gameObject.SetActive(false);
    }

    internal static void StopActors()
    {
        PlayerCollision.Restore();
        if (InHeroFlow) HeroRun.StopTracking();
        ActorTweenContext.KillPlayers();
        // Native summons keep targeting Boss/Player from FixedUpdate. Stop them before
        // those owners are destroyed and time resumes for the scene transition.
        if(Host) foreach(var summon in UnityEngine.Object.FindObjectsByType<Summon>(FindObjectsInactive.Include,FindObjectsSortMode.None))
        {summon.gameObject.SetActive(false);UnityEngine.Object.Destroy(summon.gameObject);}
        foreach(var actor in ActorContexts.Actors)
            if(actor.Root!=null)
                using(actor.Enter())
                {
                    foreach(var emitter in actor.Root.GetComponentsInChildren<Emitter>()) emitter.StopShoot();
                    actor.Root.SetActive(false);
                }
    }

    internal static void StopBeforeNativeClear()
    {
        StopActors();
        // BattleManager.ClearAll destroys only Player.Instance. If P1 is
        // down, that can be P2, so a fixed second-slot cleanup leaves P1
        // registered across a same-scene retry.
        var current=Player.Instance;
        foreach(var actor in ActorContexts.Actors)
            if(actor.Root && (!current || actor.Player!=current))
                UnityEngine.Object.Destroy(actor.Root);
    }

    internal static void StartStage() => Plugin.Instance.StartCoroutine(Reload());

    private static IEnumerator Reload()
    {
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Scene.BossLoadOrRetry");
#endif
        bool fromCamp = CampOverlay;
        Starting=true;
        if (!fromCamp) CloseBattlePanel();
        EncounterArenaEntry.Started=false;
        Finished=false;MainBoss=null;WorldBulletSpeed=1;WorldDisarm=0;
        Result="";
        if(fromCamp && Host)
        {
            foreach (var lift in UnityEngine.Object.FindObjectsByType<HeroModePerformance>(FindObjectsSortMode.None))
                lift.gameObject.SetActive(false);
            foreach (var npc in UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None))
                npc.gameObject.SetActive(false);
        }
        if(Host && ActorContexts.Actors.Count>0)
        {
            StopActors();
            // As on return to camp, homing shots can outlive their target by
            // one frame. The registry uses IEnemy and cannot detect Unity nulls.
            if(!fromCamp) BaseSingleTon<BattleManager>.Instance.ClearEnemy();
            foreach(var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsInactive.Include,FindObjectsSortMode.None))
                PresentationBossCleanup.Destroy(boss);
            yield return new WaitForEndOfFrame();
            // Leaving during this frame used to let Reload carry on: it re-configured the encounter
            // and drove a native scene change back into the battle after Leave had already cleaned
            // up and restored the menu. A session that is no longer active must not resume.
            if(!Active || leaving || Plugin.Instance.LeavingRoom) {Starting=false;yield break;}
        }
        // Both kinds of guest have replicated visuals. A local P2 also goes
        // through the actor teardown below before its Boss slot is replaced.
        if(!Host)
        {
            var network=NetworkSession.Instance;
            ClientSceneLogic.Clear();BattleMusic.Clear();EncounterFlow.Clear();PlayerCollision.Restore();
            if(network!=null)
            {
                network.Inputs.Dispose();network.World.Clear();network.RemoteReady=false;
                network.InBattle=true;
            }
        }
        StopActors();
        var oldActors=ActorContexts.Actors.ToArray();
        foreach(var actor in oldActors)
        {
            if(Host && !fromCamp && actor.Id==2 && !Movement) UnityEngine.Object.Destroy(actor.Data);
            if(actor.Root!=null) UnityEngine.Object.Destroy(actor.Root);
        }
        // Old player callbacks bind their save on exit. Finish destruction before
        // swapping the slot to the next battle's PlayerData.
        if(fromCamp || oldActors.Length!=0)
        {
            yield return new WaitForEndOfFrame();
            if(!Active || leaving || Plugin.Instance.LeavingRoom) {Starting=false;yield break;}
            ActorContexts.Reset();
        }
        if(fromCamp)
        {
            Hero!.CampEntered = false;
            Hero.RestoreBindings();
        }
        sceneBindings = () => {
            Mode = CoopMode.BossBattle;
            BindBoss();
            EncounterCatalog.Configure();
            var sm = BaseSingleTon<SaveManager>.Instance;
            var previous = bossData;
            bossData = UnityEngine.Object.Instantiate(Template);
            sm.CurSave1Data.Data = bossData;
            Player.Data = bossData;
            if(FuKaDaoJuPanel.m_Instance) FuKaDaoJuPanel.m_Instance.Data = bossData;
            int slot=!Host && (Movement || HeroDualCombatBridge.ArenaActive) ? 1 : 0;
            EquipmentCatalog.Apply(bossData,NetworkSession.Instance?.Lobby.Choices[slot]??EquipmentCatalog.Default,slot+1);
            UnityEngine.Object.Destroy(previous);
        };
        Time.timeScale=1;BattleMusic.Clear();EncounterFlow.Clear();
        BaseSingleTon<BattleManager>.Instance.Skip=true;BaseSingleTon<BattleManager>.Instance.Step=1;
        LoadingPanel.Instance.Type=0;
        BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,EncounterCatalog.Level);
        yield return new WaitForEndOfFrame();
        if(ActorContexts.Primary!=null && ActorContexts.Primary.Player==null) ActorContexts.Reset();
    }

    internal static void Complete(bool won) => Complete(won ? BossOutcome.Victory : BossOutcome.TeamDown);

    internal static void Complete(BossOutcome outcome)
    {
        if (Finished) return;
        bool won = outcome == BossOutcome.Victory;
        Finished = true;
        Result = CoopText.Get(outcome switch {
            BossOutcome.Victory => "boss.win",
            BossOutcome.TeamDown => "boss.defeat",
            BossOutcome.FactoryBomb => "boss.factoryBomb",
            _ => "boss.objectiveFailed"
        });
        Time.timeScale = 0;BattleMusic.SetPaused(true);
        if(Host && won)
            foreach(var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsSortMode.None))
            {
                boss.StopAllCoroutines();
                if(boss.Performance) boss.Performance.StopAllCoroutines();
            }
        if (Host && NetworkSession.Instance is {} room)
        {
            room.Send(Message.Result,w=>Protocol.WriteBossResult(w,room.Epoch,outcome));
            // The movement pilot drains guest physics before starting the result animation.
            if(RoundPresentation.Enabled && !Movement) RoundPresentation.Finish(won);
        }
        Plugin.Log.LogInfo($"Cooperative result: {(won ? "WIN" : "DEFEAT")} outcome={outcome}");
        Plugin.Instance.Status = Result;
    }

    internal static void PlayerStarted(Player player)
    {
        var actor = ActorContexts.Resolve(player);
        if(actor==null || actor.Destroying) return;
        actor.Initialized = true;
        if(Movement) return;
        if (actor == HeroDualCamp.Guest)
        {
            HeroDualCamp.Started(actor);
            return;
        }
        PlayerMarkers.Bind(actor.Id,Player.Spine.Anim);
        Plugin.Log.LogInfo("Actor " + actor.Id + " started: HP=" + player.CurHP);
        if (HeroDualCombatBridge.HostSingleP1Active || HeroDualCombatBridge.GuestLocalCombatActive)
        {
            if (actor.Id == 2)
            {
                // The guest skips Boss.Start and the opening BossStageBase.Enter.
                // Start a clean grade once per attempt, never on cooperative revive.
                Player.AllStageNoHit = Player.AllStageNoKill = 1;
                player.StageNoHit = 1;
            }
            // Boss P2 is released only after delayed HP initialization and the
            // host's ordered combat phase. P1 still runs the native opening.
            if (!Host && HeroDualCombatBridge.ArenaActive) return;
            actor.Ready = true;
            if (Hero is not {RestoringCamp:true}) Starting = false;
            Plugin.Instance.Status = (InHeroFlow ? "勇者战斗 P" : "Boss 战斗 P") + actor.Id;
            return;
        }
        if (actor.Id == 1)
        {
            var level = (CampScene ?? HeroInFlow)?.Row ?? EncounterCatalog.Level;
            var prefab = BaseSingleTon<AssetManager>.Instance.LoadAssetSync<GameObject>(DataMgr.AssetPathDic[level.playerId]).Result;
            var container=new GameObject("THOIFNet-Spawn");
            container.SetActive(false);
            var root=UnityEngine.Object.Instantiate(prefab,container.transform);
            root.name="THOIFNet-Player2";
            var second=ActorContexts.Register(root.GetComponentInChildren<Player>(true),2);
            using(second.Enter()) root.transform.SetParent(null,true);
            UnityEngine.Object.Destroy(container);
        }
        else
        {
            var primary=ActorContexts.Primary;
            if(primary==null || primary.Destroying || !primary.Player) return;
            var position = primary.Player.transform.position + Vector3.left * 1.5f;
            if (CampScene != null) HeroCamp.ConfigurePlayerOnSpawn(player, position);
            else player.transform.position = position;
            PlayerCollision.Refresh();
            // The return coroutine still has to restore bindings and verify the pair record.
            if(Hero is not {RestoringCamp:true}) Starting = false;
            Plugin.Instance.Status = InHeroFlow ? "勇者初始营地" : "双角色已生成："+EncounterCatalog.Caption(EncounterCatalog.Current);
        }
    }

    internal const float ReviveDelay=15f;
    private static readonly AccessTools.FieldRef<Player,Coroutine?> postPhysics=AccessTools.FieldRefAccess<Player,Coroutine?>("postPhysics");
    private static readonly AccessTools.FieldRef<PlayerHeart,bool> lethalContact=AccessTools.FieldRefAccess<PlayerHeart,bool>("die");
    private static readonly Action<Player,bool> finishKnockback=AccessTools.MethodDelegate<Action<Player,bool>>(
        AccessTools.Method(typeof(Player),"FinishProtectedKnockback"));
    private static readonly Action<PlayerSprint> cancelSprintExit=AccessTools.MethodDelegate<Action<PlayerSprint>>(
        AccessTools.Method(typeof(PlayerSprint),"CancelExitMotion"));
    private static readonly Func<Player,float?> blackHoleGravity=AccessTools.MethodDelegate<Func<Player,float?>>(
        AccessTools.PropertyGetter(typeof(Player),"BlackHoleGravity"));
    private static readonly Action<Player> clearAttraction=AccessTools.MethodDelegate<Action<Player>>(
        AccessTools.Method(typeof(Player),"ClearAttraction"));

    internal static void Die(Player player)
    {
        var actor = ActorContexts.Resolve(player)!;
        if (actor == null) return;
        var hero = HeroInFlow;
        if (actor.Dead || InBossFlow && Finished || hero?.Camp.Phase is CampPhase.Retrying or CampPhase.Terminal) return;
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"die-entry");
#endif
#if THOIFNET_TEST
        // ResolveHitAsync queues a static Animator callback. End it while this life still owns the rig.
        if(NetworkSession.Instance?.Pilot is {Rescue:true}) player.重置受击动画();
#endif
        // Enter before changing which living actor owns the ambient statics. This also
        // covers DieFunAtOrigin calls where our death prefix runs before the actor prefix.
        using (actor.Enter())
        {
            // Retire the native beam before recording enabled renderers and
            // colliders, including when this host simulates both players.
            HeroDualCombatSync.StopActorLasers(actor);
            actor.Dead = true;
            player.Die = true;
            player.IsDie = true;
#if THOIFNET_TEST
            ReviveAuditTest.Trace(actor,"die-inside");
#endif
            Player.CanShoot = false;
            Player.PlayerCantOprate = float.PositiveInfinity;
            Player.Rigidbody2D.simulated = false;
        }
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"die-exit");
#endif
        PlayerCollision.Restore();
        // Only what was live before death may come back. Re-enabling every renderer also restored
        // overlays the game keeps switched off (the dizzy marker, the invincibility effect), which
        // left a stray sprite on the revived actor; the collider set is snapshotted the same way so
        // the revived body keeps exactly the hitbox it had.
        actor.DeathColliders = actor.Root.GetComponentsInChildren<Collider2D>().Where(c => c.enabled).ToArray();
        actor.DeathRenderers = actor.Root.GetComponentsInChildren<Renderer>().Where(r => r.enabled).ToArray();
        foreach (var collider in actor.DeathColliders) collider.enabled = false;
        foreach (var renderer in actor.DeathRenderers) renderer.enabled = false;
        // PlayerRenderPose records the physics endpoint in a coroutine started
        // by OnEnable. Revival restores renderers without re-enabling the player.
        foreach (var behaviour in actor.Root.GetComponentsInChildren<MonoBehaviour>())
            if (behaviour && behaviour is not PlayerRenderPose) behaviour.StopAllCoroutines();
        // Like Player.OnDisable, release the stopped coroutine. BeginSupportStep
        // starts AfterPlayerPhysics again on the first fixed step after revival.
        postPhysics(player)=null;
        Plugin.Log.LogInfo("Actor " + actor.Id + " died; reviving in " + ReviveDelay + "s unless both are down");
        if (HeroDualCombatBridge.DualActive && (HeroDualCombatBridge.ArenaActive || hero is {Level: >= 0}) &&
            ActorContexts.Actors.Count == 1)
        {
            HeroDualCombatBridge.RecordDeath(hero, Host);
            BaseMonoSingleTon<GameManager>.Instance.CanOparte = true;
            return;
        }
#if THOIFNET_TEST
        // This process owns only one actor. The host waits for the completed hit before deciding.
        if(NetworkSession.Instance?.Pilot is {Rescue:true}) return;
        if(Host && ClownpiecePatternTest.LiveGuestTarget!=null) return;
#endif
        // A simultaneous knock-out still ends the round; a lone death now only costs ReviveDelay.
        if (ActorContexts.Actors.All(a => a.Dead))
        {
            if(InHeroFlow)
            {
                hero!.Endgame.TeamDown=true;
                hero.Endgame.TeamDownFrame=Time.frameCount;
            }
            else Complete(false);
        }
        else if (Host)
        {
            // BeginLethalDamage closes the shared gate in both modes. Only the fallen actor stays locked.
            BaseMonoSingleTon<GameManager>.Instance.CanOparte=true;
            actor.Revival=Plugin.Instance.StartCoroutine(Revive(actor));
        }
    }

    // Mirrors the actor-2 release sequence in Update(): the teardown in Die() only undoes what the
    // game would have restored itself, so reviving re-runs the same activation the intro path proves.
    private static IEnumerator Revive(CoopActor actor)
    {
        var deadline = Time.realtimeSinceStartup + ReviveDelay;
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"waiting");
#endif
        var session=NetworkSession.Instance;
        var epoch=session?.Epoch;
        for(;;)
        {
            var hero=HeroInFlow;
            if(!Active || Starting || leaving || Finished || Plugin.Instance.LeavingRoom ||
                hero?.Camp.Phase==CampPhase.Terminal || hero?.Endgame.TeamDown==true ||
                !actor.Dead || !actor.Root || !actor.CanSample || !ActorContexts.Actors.Contains(actor) ||
                session!=NetworkSession.Instance || session!=null && (!session.Connected || !session.InBattle || session.Epoch!=epoch))
                yield break;
            // The rule is fifteen seconds of wall time. A pause holds the completed
            // revival until combat can resume and keeps the room's clock untouched.
            if(Time.realtimeSinceStartup>=deadline && !Plugin.Instance.Paused &&
                !RoundPresentation.Blocked && Time.timeScale>0) break;
            yield return null;
        }
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"revive-due");
#endif
        actor.Revival=null;
        RestoreActor(actor);
    }

    internal static void RestoreActor(CoopActor actor)
    {
        if (actor.Revival!=null)
        {
            Plugin.Instance.StopCoroutine(actor.Revival);
            actor.Revival=null;
        }
        // Player.ReviveAsync consumes the victim's native revival source. The
        // 15-second cooperative revival must leave both players' items and counters intact.
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"revive-before-scope");
#endif
        using (actor.Enter())
        {
            // Player methods are allowed again only after the actor's fields are applied.
            actor.Dead = false;
#if THOIFNET_TEST
            ReviveAuditTest.Trace(actor,"revive-inside");
#endif
            var player = actor.Player;
            player.Die = false;
            player.IsDie = false;
            // Restore the snapshot before removal hooks and OnExit. A sprint
            // or flight ending here must be able to turn its bullet eraser off.
            var root=actor.Root.transform;
            foreach (var collider in actor.DeathColliders)
                if (collider && collider.transform.IsChildOf(root)) collider.enabled = true;
            foreach (var renderer in actor.DeathRenderers)
                if (renderer && renderer.transform.IsChildOf(root)) renderer.enabled = true;
            actor.DeathColliders = System.Array.Empty<Collider2D>();
            actor.DeathRenderers = System.Array.Empty<Renderer>();
            var finishEffects = actor.FinishEffectsOnRevive;
            actor.FinishEffectsOnRevive = null;
            finishEffects?.Invoke();
            if (actor.Dead || actor.Destroying || !player) return;
            if ((InHeroFlow || HeroDualCombatBridge.ArenaActive) && Player.Heart &&
                Player.Heart.TryGetComponent<PlayerHeart>(out var heart)) lethalContact(heart)=false;
            // Player.Update does not run while down. A stale fog contact at
            // 100 SAN would immediately call DieFun, even during invincibility.
            player.处于黑雾 = 0f;
            player.San值 = 0f;
            player.处于烧伤区域 = 0f;
            player.烧伤值 = 0f;
            player.Target = null;
            player.被擒拿 = 0f;
            finishKnockback(player, false);
            if (player.TryGetComponent<PlayerSprint>(out var sprint)) cancelSprintExit(sprint);
            // Like PrepareRevival, discard queued pulls as well as the current
            // vector. Zero gravity from flight or an interrupted revive is temporary.
            var previousGravity=blackHoleGravity(player).HasValue || player.Flying || player.复活中
                ? player.initG : Player.Rigidbody2D.gravityScale;
            clearAttraction(player);
            player.黑洞CD = 0f;
            Player.Rigidbody2D.simulated = true;
            Player.Rigidbody2D.linearVelocity = Vector2.zero;
            // 踢飞() saves the real drag in 历史阻力 before it applies its knock-back drag, so that
            // field is the value to restore. A snapshot taken at death time already held the knock-back
            // drag, and writing it back (and into 历史阻力) left the actor permanently heavy: the
            // reported sticky control. Every gate the movement, jump and dash states read is cleared
            // here instead of only the ones Die() happened to touch.
            Player.Rigidbody2D.linearDamping = player.历史阻力;
            player.禁止移动 = false;
            player.DDDDD = false;
            player.Dizzy = 0f;
            if (player.KeyboardDizzy) player.KeyboardDizzy.SetActive(false);
            if (player.GamepadDizzy) player.GamepadDizzy.SetActive(false);
            player.CantOparate = 0f;
            player.PauseOpen = false;
            player.m_Hiting = false;
            Player.CanShoot = true;
            Player.PlayerCantOprate = 0f;
            Player.IsPerformancing = false;
            Player.CanOpenPause = true;
            // The native revive records gravityScale, zeroes it while the body is inert and restores
            // it at the end (Player.cs GZZY). PlayerStatic.OnEnter only forces gravityScale back to 1
            // when 复活中 is false, so a revive that never sets that flag leaves the body with the
            // wrong gravity and the movement states keep reading it. Reproduce the native sequence.
            player.复活中=true;
            Player.Rigidbody2D.gravityScale=0f;
            player.设置血量 = true;
            player.CurHP = InHeroFlow ? 1 : player.MaxHP;
            player.设置血量 = false;
            player.Energy = player.MaxEnergy;
            player.InvincibleTime = 2f;
            player.SpecialInvincibleTime = 2f;
            // PlayerNormal.OnEnter returns immediately when CurrentState is already Normal, which is
            // exactly the state a death in combat leaves behind, so the move state never ran EnterFree
            // and input stayed unarmed. Static -> Normal is the re-entry the game itself uses.
            player.StaticTime = 0f;
            // The native revive enters Static repeatedly (five times plus frame tasks) to settle the
            // state machine before returning to Normal; one call left it half-entered.
            for(var i=0;i<5;i++) Player.StateDic[State.Static].OnEnter();
            Player.StateDic[State.Normal].OnEnter();
            Player.Rigidbody2D.gravityScale=previousGravity;
            player.复活中=false;
            var teammate = ActorContexts.Actors.FirstOrDefault(a => a != actor);
            if (teammate is {Destroying:false} && teammate.Player)
                player.transform.position = teammate.Player.transform.position + Vector3.left * 1.5f;
        }
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"revive-after-scope");
#endif
        PlayerCollision.Refresh();
        Plugin.Log.LogInfo("Actor " + actor.Id + " revived next to its teammate");
    }

    internal static bool NativeBattleControlsOpen=>!BaseSingleTon<BattleManager>.Instance.BattleBefore &&
        BaseMonoSingleTon<GameManager>.Instance.CanOparte && !Player.IsPerformancing &&
        Player.Instance && Player.CurrentState && Player.CurrentState.State==State.Normal &&
        Player.PlayerCantOprate<=0 && Player.Instance.CantOparate<=0;

    internal static void Update()
    {
        if (!Active || !Host || Starting || Finished || CampOverlay) return;
        HeroDualCombatSync.ExpirePull();
        bool single = HeroDualCombatBridge.HostSingleP1Active;
        if (ActorContexts.Actors.Count != (single ? 1 : 2)) return;
        foreach(var actor in ActorContexts.Actors)
            if(actor.Destroying || !actor.Player) return;
        if(!RoundPresentation.Blocked) EncounterFlow.Update();
        WorldBulletSpeed=1;WorldDisarm=0;
        foreach(var actor in ActorContexts.Actors)
            if(!actor.Dead) using(actor.Enter())
            {
                WorldBulletSpeed=Mathf.Min(WorldBulletSpeed,actor.Player.EnemyBulletSpeedRate);WorldDisarm=Mathf.Max(WorldDisarm,actor.Player.JiaoXie);
            }
        if(InBossFlow && MainBoss==null && Boss.Instance!=null && Boss.Instance.name.Replace("(Clone)","").Trim()==EncounterCatalog.Level.bossId) MainBoss=Boss.Instance;
        if (single)
        {
            HeroDualCombatSync.MergeGuestEffects(ref WorldBulletSpeed, ref WorldDisarm);
            return;
        }
        var first=ActorContexts.Actors[0];
        var second=ActorContexts.Actors[1];
        if (!second.Ready && first.Initialized && second.Initialized && Time.timeScale>0 && Player.CurrentState && Player.CurrentState.State==State.Normal &&
            ((HeroInFlow?.Level is -1 or 5202) || NativeBattleControlsOpen))
        {
            using(second.Enter())
            {
                Player.PlayerCantOprate=0;
                Player.InTheInteraction=false;
                Player.IsPerformancing=false;
                Player.CanShoot=true;
                // This actor is already in control. Native Player.Free normally
                // releases the pause gate along with movement after the intro.
                Player.CanOpenPause=true;
                if (CampScene == null) second.Player.CanFly = 1;
                Player.StateDic[State.Normal].OnEnter();
                second.Player.transform.position=first.Player.transform.position+Vector3.left*1.5f;
            }
            second.Ready=true;
            Plugin.Log.LogInfo("Actor 2 released from intro independently");
        }
    }

    private static bool returningToMenu;
    internal static IEnumerator Leave()
    {
        // A peer can disconnect while the existing EndHero return still owns the scene.
        if (leaving)
        {
            while (returningToMenu) yield return null;
            yield break;
        }
        if (!Active) yield break;
        leaving=true; returningToMenu=true;
        var transition=ReturnToMenu();
        try { while (transition.MoveNext()) yield return transition.Current; }
        finally { returningToMenu=false; }
    }
    private static IEnumerator ReturnToMenu()
    {
        var hero=Hero;
        if (hero?.Suspended == true)
        {
            var deadline = Time.realtimeSinceStartup + 60;
            while (hero.RestoringCamp || LoadingPanel.Instance.gameObject.activeInHierarchy || EncounterArenaEntry.Initializing)
            {
                if (Time.realtimeSinceStartup >= deadline)
                    throw new TimeoutException("Expedition scene did not finish loading before leave");
                yield return null;
            }
            hero.CheckBindings();
            if(CampOverlay) hero.RestoreBindings();
        }
        if (hero!=null && (InHeroFlow || CampOverlay))
        {
            // OnPreload and ChangeScene are native async methods. Let the
            // requested transition finish under the temporary save bindings.
            var deadline = Time.realtimeSinceStartup + 60;
            // Starting can clear before the previous native Hide finishes.
            // A new Show would then be ignored. Keep the stuck-camp fallback.
            float campDeadline = 0;
            while ((!hero!.CampEntered && (hero.Level == -1 || Starting)) || !hero.CampWork.IsCompleted ||
                LoadingPanel.Instance.ShowDuration || LoadingPanel.Instance.gameObject.activeInHierarchy)
            {
                if (hero.Level == -1 && hero.CampEntered && !Starting && hero.CampWork.IsCompleted)
                {
                    if (campDeadline == 0) campDeadline = Time.realtimeSinceStartup + 5;
                    if (Time.realtimeSinceStartup >= campDeadline) break;
                }
                if (Time.realtimeSinceStartup >= deadline)
                    throw new TimeoutException("Hero camp did not finish loading before leave");
                yield return null;
            }
            hero.CampWork.GetAwaiter().GetResult();
            hero.Leaving = true;
            hero.Camp.HideHints();
            // The native pause exit invalidates pending BaseAction.Start and Finish the same way.
            if(Host) BaseMonoSingleTon<GameManager>.Instance.StepIndex++;
            hero.FixedView.Clear(handOffSceneMask:hero.Camp.Phase==CampPhase.Terminal);
            hero.Camp.CloseSelection(leaving:true);
            HeroFixedView.CloseNativePanels();
            hero.Rewards.Close();
            hero.Endgame.CloseView();
            hero.Trade.Exit();
            if(Host && hero.Level>=0)
            {
                // Reisen's stage leaves aimed emitters outside the boss root. OnDisable stops
                // their schedules while the Player target still exists; scene unload owns destruction.
                var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                foreach(var emitter in UnityEngine.Object.FindObjectsByType<Emitter>(FindObjectsSortMode.None))
                    if(emitter.gameObject.scene==scene && emitter.朝向目标方向) emitter.enabled=false;
                // Eientei's robots still aim in LateUpdate after the Player target is retired.
                foreach(var robot in UnityEngine.Object.FindObjectsByType<Robot2>(FindObjectsSortMode.None))
                    if(robot.gameObject.scene==scene) robot.enabled=false;
            }
            if (hero.Level==-1)
            {
                // Elevator animation events and NPC turning still dereference the camp Player.
                foreach (var lift in UnityEngine.Object.FindObjectsByType<HeroModePerformance>(FindObjectsSortMode.None))
                    lift.gameObject.SetActive(false);
                foreach (var npc in UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None))
                    npc.gameObject.SetActive(false);
            }
        }
        HeroDualCombatBridge.EndArena();
        RoundPresentation.Reset();Performance.Save();
        // Leave can arrive while Reload is mid-flight; Starting is what tells every coroutine and
        // the network tick to stand down, and it must be set before the first yield below.
        Starting=true;
        CloseBattlePanel();
        ClientSceneLogic.Clear();BattleMusic.Clear();EncounterFlow.Clear();PlayerCollision.Restore();
        var network=NetworkSession.Instance;
#if THOIFNET_TEST
        if(network?.Pilot is {MovingPlay:true} pilot) pilot.Stop();
#endif
        // Finish P2 cleanup while the personal save and actor mappings are still available.
        if (!Host && !Movement && ActorContexts.Primary is {Id: 2} guest)
        {
            HeroDualCamp.Suspend();
            StopActors();
            if (guest.Root) UnityEngine.Object.Destroy(guest.Root);
            while (guest.Player) yield return null;
        }
        if(network!=null) {network.Inputs.Dispose();network.InBattle=false;network.RemoteReady=false;network.World.Clear();}
        if(Host || Movement)
        {
            StopActors();
            // Homing bullets may update until scene unload. Retire the native enemy
            // registry before destroying the Boss objects referenced by its IEnemy entries.
            if (Mode==CoopMode.BossBattle || hero?.Level>=0) BaseSingleTon<BattleManager>.Instance.ClearEnemy();
            // Native Boss cleanup (e.g. Suika attraction) still accesses the living Player singleton.
            foreach(var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsInactive.Include,FindObjectsSortMode.None))
                PresentationBossCleanup.Destroy(boss);
            yield return new WaitForEndOfFrame();
        }
        if(Host || Movement)
            foreach(var actor in ActorContexts.Actors) if(actor.Root!=null) UnityEngine.Object.Destroy(actor.Root);
        if(Movement) yield return new WaitForEndOfFrame();
        if (hero != null)
        {
            // Player.OnDestroy runs in its owner's scope and rebinds that
            // slot. Finish it before reselecting the temporary return slot.
            if (Host) yield return new WaitForEndOfFrame();
            if (!hero.Suspended) hero.Bind(1);
            var game = BaseMonoSingleTon<GameManager>.Instance;
            game.HeroMode = false;
            Player.FirstHero = false; Player.m_FirstHeroMode = false;
            var saves = BaseSingleTon<SaveManager>.Instance;
            if (!hero.Suspended)
            {
                saves.SetCurSaveData(saves.OldIndex);
                Player.Data = saves.CurSave1Data.Data;
            }
        }
        Time.timeScale=1;
#if THOIFNET_TEST
        BattleExitTraceTest.Trace("CoopSession.Leave before scene switch role="+(Host?"host":"guest"));
#endif
        BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,BaseSingleTon<ConfigManager>.Instance.cfgLevel[-2]);
        yield return new WaitForEndOfFrame();
        ActorContexts.Reset();BattleVisuals.Clear();CombatTips.Release();EquipmentVisuals.Clear();
        var menuDeadline=Time.realtimeSinceStartup+30f;
#if THOIFNET_TEST
        var lastWait=string.Empty;
#endif
        // The real save objects may only be restored once the main menu is actually up AND the
        // battle scene is no longer the active scene. Either alone can be true while the battle
        // scene is still running, and writing the original saves into that state is what the
        // bounded wait exists to prevent.
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy || (hero!=null ? UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "MainPanel" || LoadingPanel.Instance.gameObject.activeInHierarchy : BattleSceneActive()))
        {
            if(Time.realtimeSinceStartup>=menuDeadline)
            {
                // `leaving` stays set on purpose: Unsafe latches on it, so no new room or round can
                // start on this half-state, and the teardown is never re-entered.
#if THOIFNET_TEST
                BattleExitTraceTest.Trace("CoopSession.Leave menu wait TIMEOUT lastState="+lastWait);
#endif
                Plugin.Log.LogError("Cooperative leave timed out; original save references retained (battle scene active="+BattleSceneActive()+")");
                Plugin.Instance.RequireRestart();
                yield break;
            }
#if THOIFNET_TEST
            // Only transitions are logged, so a 30 s wait cannot flood the log.
            var wait=BattleExitTraceTest.MenuWaitState();
            if(wait!=lastWait) {lastWait=wait;BattleExitTraceTest.Trace("CoopSession.Leave menu wait "+wait);}
#endif
            yield return null;
        }
#if THOIFNET_TEST
        // Both gates (menu usable, battle scene inactive) have passed here: this line separates a
        // wait that really finished from a restore reached on the timeout path.
        BattleExitTraceTest.Trace("CoopSession.Leave gates passed before save restore lastState="+lastWait);
#endif
        // A late native loading animation can still have reactivated the scene
        // curtain. At this point MainPanel is active and its loader has closed.
        if (hero != null && UIMgr.Instance.SceneMask.isActiveAndEnabled)
            UIMgr.Instance.SceneMask.gameObject.SetActive(false);
        var sm=BaseSingleTon<SaveManager>.Instance;
        RestorePlayerBindings(sm);
        var gm=BaseMonoSingleTon<GameManager>.Instance;gm.PracticeMode=originalPractice;gm.HeroMode=originalHero;gm.BossMake=originalBossMake;gm.Challenge=originalChallenge;
        BaseSingleTon<BattleManager>.Instance.Step=originalBattleStep;TaskId(gm)=originalTask;gm.CurTaskLevels=originalLevels;gm.CurLevelIndex=originalLevel;gm.CurPracticeGroupIndex=originalGroup;gm.CurPracticeStageIndex=originalStage;gm.CurIndex=originalIndex;gm.Cur=originalPracticeConfig;sm.SettingData.DRM=originalDrm;
        if (hero != null)
        {
            hero.Restore(); Hero = null; Template = null!;
        }
        ReleaseBossBindings();
        originalSaves=null; originalPlayer=originalPanel=null;
        Mode = !Plugin.Instance.LeavingRoom && network is { Connected: true, Lobby.ConfigurationReceived: true } ? CoopMode.BossLobby : CoopMode.None;
        Active=false; Finished=false; Starting=false; leaving=false;
#if THOIFNET_TEST
        BattleExitTraceTest.Trace("CoopSession.Leave safe finish");
#endif
        Plugin.Log.LogInfo("Cooperative session returned to main menu");
    }

#if THOIFNET_TEST
    internal static IEnumerator DualTest()
    {
        while (MainMenuPanel.Instance == null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        yield return new WaitForSecondsRealtime(1);
        BeginLocal();
        var deadline = Time.realtimeSinceStartup + 45;
        while (ActorContexts.Actors.Count < 2 || !ActorContexts.Actors.All(a => a.Initialized))
        {
            if (Time.realtimeSinceStartup > deadline) throw new TimeoutException("Dual actor initialization timed out");
            yield return null;
        }
        while (Boss.Instance == null || Player.CurrentState.State != State.Normal || Time.timeScale == 0) yield return null;
        yield return new WaitForSecondsRealtime(1);
        var p1 = ActorContexts.Actors[0];
        var p2 = ActorContexts.Actors[1];
        var start1 = p1.Player.transform.position;
        var start2 = p2.Player.transform.position;
        var until = Time.realtimeSinceStartup + 1.5f;
        var i = 0;
        while (Time.realtimeSinceStartup < until)
        {
            using (p2.Enter()) GameInput.Apply(new GameInput { Right = 1, Shoot = 1, Jump = i++ < 10 ? 1 : 0 });
            yield return null;
        }
        using (p2.Enter()) GameInput.Apply(default);
        var end1 = p1.Player.transform.position;
        var end2 = p2.Player.transform.position;
        Plugin.Log.LogInfo("DUALTEST move P1=" + (end1-start1) + " P2=" + (end2-start2));
        using (p2.Enter()) { p2.Player.CurHP -= 1; }
        Plugin.Log.LogInfo("DUALTEST HP P1=" + p1.Player.CurHP + " P2=" + p2.Player.CurHP);
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory, "dual.png"));
        yield return new WaitForSecondsRealtime(2);
        Complete(false);
        yield return Leave();
        Application.Quit();
    }
#endif


    // Verifies the dash pass-through: a sprinting player must cross the other one, and the
    // pair must collide again once the sprint ends. Uses the real native sprint state so the
    // check exercises the same path a player does.
    // Verifies the pass-through wiring itself: entering a sprint or fly state must ignore the
    // player-to-player collider pairs, and returning to normal must restore them. The actual
    // crossing is physical behaviour on top of this and is covered by manual play.
#if THOIFNET_TEST
    // Drives a real sprint across the other player and captures screenshots before/after, so the
    // result can be checked visually as well as numerically. The previous version only asserted
    // that IgnoreCollision was called, which passed while a manual run still blocked.
    internal static IEnumerator PassThroughTest(CoopActor first, CoopActor second)
    {
        if (first.Dead || second.Dead) throw new InvalidOperationException("PASSTHROUGH needs both players alive");

        var frozen = second.Player.transform.position;
        // Put the runner on one side, facing the stationary player.
        var side = -1;
        using (first.Enter())
        {
            Player.Rigidbody2D.position = new Vector2(frozen.x + 3f, frozen.y);
            Player.SprintDir = side;
            Player.StateDic[State.Normal].OnEnter();
        }
        yield return new WaitForSecondsRealtime(.3f);
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory, "pass-through-before.png"));
        var beforeX = first.Player.transform.position.x;

        // Start a native sprint and let the tween carry the body across.
        using (first.Enter()) Player.StateDic[State.Sprint].OnEnter();
        var deadline = Time.realtimeSinceStartup + 2.5f;
        while (Time.realtimeSinceStartup < deadline)
        {
            yield return null;
            if (Mathf.Sign(first.Player.transform.position.x - frozen.x) == side) break;
        }
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory, "pass-through-after.png"));
        var afterX = first.Player.transform.position.x;

        Plugin.Log.LogWarning("PASSTHRU result beforeX=" + beforeX.ToString("F2") + " afterX=" + afterX.ToString("F2")
            + " otherX=" + frozen.x.ToString("F2") + " passing=" + PlayerCollision.PassingThrough);
        // Started at other+3 on the far side; crossing means ending on the sprint direction side.
        if (Mathf.Sign(afterX - frozen.x) != side)
            throw new InvalidOperationException("PASSTHROUGH failed: sprint stopped on its own side (before=" + beforeX + " after=" + afterX + " other=" + frozen.x + ")");
        Plugin.Log.LogInfo("PASSTHROUGH sprint crossed the other player");
    }
#endif


}
[HarmonyPatch(typeof(Player), "Start")]
internal static class PlayerStartPatch
{
    private static void Prefix(Player __instance, out ActorScope __state)
    {
        __state = default;
        if (!CoopSession.Active || CoopSession.Movement) return;
        int id = 1;
        if (ActorContexts.LocalGuestActive) id = 2;
        else if (!CoopSession.Host) return;
        if(ActorContexts.Primary!=null && ActorContexts.Primary.Player==null) ActorContexts.Reset();
        var actor = ActorContexts.Resolve(__instance) ?? ActorContexts.Register(__instance, id);
        if (id == 2 && actor != HeroDualCamp.Guest && CoopSession.HeroInFlow is HeroRun hero) actor.Data = hero.Personal(2);
        __state = actor.Enter();
        if (CoopSession.CampScene != null || CoopSession.InHeroFlow)
        {
            // Native Player.Start copies these battle-wide counters into the
            // equipped cards before initializing the spell HUD.
            var battle = BaseSingleTon<BattleManager>.Instance;
            var d=actor.Data;
            battle.QTimes = CoopSession.CampScene != null ? d.CurEquipSpellCards[0].Times1 : d.QTimes1;
            battle.ETimes = CoopSession.CampScene != null ? d.CurEquipSpellCards[1].Times1 : d.ETimes1;
        }
    }
    private static void Postfix(Player __instance)
    {
        if (!CoopSession.Active) return;
        if (ActorContexts.LocalGuestActive)
        {
            CoopSession.PlayerStarted(__instance);
            return;
        }
        if (CoopSession.Host || CoopSession.Movement) CoopSession.PlayerStarted(__instance);
    }
    private static Exception? Finalizer(Player __instance, Exception? __exception, ActorScope __state)
    {
        __state.Dispose();
        if (__exception != null && HeroDualCamp.Guest?.Player == __instance)
        {
            HeroDualCamp.Failed(__exception);
            return null;
        }
        return __exception;
    }
}

[HarmonyPatch(typeof(Player), "DieFunAtOrigin")]
internal static class PlayerDeathPatch
{
    private static bool Prefix(Player __instance, ref bool __result)
    {
        if (!CoopSession.Active) return true;
        if (HeroDualCamp.Guest?.Player == __instance) return false;
#if THOIFNET_TEST
        if(CoopSession.Movement && NetworkSession.Instance!.Pilot is not ({Rescue:true,Open:true} or {ClownpieceBaseline:true} or {ClownpiecePattern:true}))
            throw new InvalidOperationException("Unexpected death during movement observation");
#endif
        CoopSession.Die(__instance);
        __result = true;
        return false;
    }
}

// 1.0.96 also commits through TrySavePlayerData (scene changes) and
// SaveUserSettings (pause). All three paths must leave the solo files alone.
[HarmonyPatch(typeof(SaveManager), "TrySavePlayerDataCore")]
internal static class SessionSaveGuard
{
    private static bool Prefix(ref bool __result)
    {
        if (!CoopSession.Active) return true;
        __result = true; // The temporary graph needs no disk commit to continue.
        return false;
    }
}

// The gramophone and DLC3 retry tip can write Save3 outside TrySavePlayerDataCore.
[HarmonyPatch(typeof(SaveManager),"WriteCurrentSave3Field")]
internal static class SessionSave3Guard
{
    private static bool Prefix()=>!CoopSession.Active;
}

// The guest has no native Player.Instance to snapshot. Co-op progress is
// already committed to the pair store, not the temporary single-player slot.
[HarmonyPatch(typeof(HoreModeSettings), "OnApplicationQuit")]
internal static class HeroQuitSaveGuard
{
    private static bool Prefix() => !CoopSession.Active;
}

[HarmonyPatch(typeof(BattleManager), "SaveBattleData")]
internal static class FailedBossReturnSaveGuard
{
    // OnApplicationQuit can call this while the old actors are gone and A999 is still loading.
    private static bool Prefix() => !CoopSession.BossReturnFailed;
}

[HarmonyPatch(typeof(ChangeScenePrucedure), nameof(ChangeScenePrucedure.OnEnter))]
internal static class StageCompletionPatch
{
    private static bool Prefix(object[] args)
    {
        if (!CoopSession.Active) return true;
        if (CoopSession.BossReturnFailed) return false;
        CoopSession.ApplySceneBindings();
        var row = (RowCfgLevel)args[0];
        if (row.id == -1 && CoopSession.Hero is {RestoringCamp:true}) return true;
        if (CoopSession.HeroInFlow is HeroRun run)
        {
            if (row.id >= 0 && CoopSession.Host) run.Camp.StartBattleScene(run, row);
            if (row.id == -1 || row.id == -2)
            {
                if (row.id==-1 && run.Level>=0 && CoopSession.Host)
                {
                    if(run.Leaving || Plugin.Instance.LeavingRoom ||
                        NetworkSession.Instance is not { Host:true, Connected:true } room) return false;
                    if (!room.CaptureHero(run,phase:"camp")) return false;
                    uint next=room.Epoch+1;
                    room.Send(Message.HeroScene,w=>{w.Put(room.Epoch);w.Put(next);w.Put(-1);w.Put(run.Shared.CurTaskID);});
                    room.ResetScene(next);
                }
                run.Scene++;
                if (row.id == -1) { run.Level=-1; run.CampEntered = false; run.Camp.NewVisit(); CoopSession.Starting = true; }
                HeroRun.StopTracking();
            }
            return true;
        }
        if (!CoopSession.Host) return true;
        if (row.id == EncounterCatalog.Level.id || row.id == -2) return true;
        CoopSession.Complete(true);
        return false;
    }
}

// Enemy simulation outside an actor callback sees effects from either player.
[HarmonyPatch]
internal static class WorldSpellStatus
{
#if THOIFNET_TEST
    internal static bool BypassRawRead;
#endif
    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertyGetter(typeof(Player),nameof(Player.EnemyBulletSpeedRate));
        yield return AccessTools.PropertyGetter(typeof(Player),nameof(Player.JiaoXie));
    }
    [HarmonyPriority(Priority.First)]
    private static void Prefix(out bool __state)=>__state=CoopSession.Active && CoopSession.Host && ActorContexts.Current==null
#if THOIFNET_TEST
        && !(CoopSession.Movement && BypassRawRead)
#endif
        ;
    private static void Postfix(System.Reflection.MethodBase __originalMethod,bool __state,ref float __result)
    {
        if(__state) __result=__originalMethod.Name=="get_EnemyBulletSpeedRate"?CoopSession.WorldBulletSpeed:CoopSession.WorldDisarm;
    }
}

// Complete only the selected encounter, before native post-battle save/story/retry actions.
[HarmonyPatch]
internal static class EncounterCompletionPatch
{
    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()=>GameTypes.All(typeof(Boss).Assembly)
        .Where(t=>typeof(BossPerformanceBase).IsAssignableFrom(t)).SelectMany(t=>t.GetMethods(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.DeclaredOnly))
        .Where(m=>m.Name=="BattleAfter" && m.ReturnType==typeof(IEnumerator));
    private static bool Prefix(BossPerformanceBase __instance,ref IEnumerator __result)
    {
        if(!CoopSession.Active || !CoopSession.Host || !CoopSession.InBossFlow) return true;
        var boss=__instance.Instance;
        if(boss==null) return true;
        var main=CoopSession.MainBoss;
        if(main!=null ? boss!=main : boss.name.Replace("(Clone)","").Trim()!=EncounterCatalog.Level.bossId) return true;
        CoopSession.Complete(true);__result=Array.Empty<object>().GetEnumerator();return false;
    }
}

[HarmonyPatch(typeof(BossPerformanceBase),nameof(BossPerformanceBase.OnDestroy))]
internal static class PresentationBossCleanup
{
    private static readonly System.Collections.Generic.HashSet<int> closed=new System.Collections.Generic.HashSet<int>();
    internal static void Destroy(Boss boss)
    {
        if(!boss) return;
        // FindObjectsByType includes inactive clones whose Boss.Start has not
        // assigned Performance. They still need their transform and root retired.
        var performance=boss.Performance;
        if(performance && closed.Add(performance.GetInstanceID())) performance.Close(true);
        // An interrupted entrance skips BossStageBase.Exit, which normally
        // stops MoveToFirstPoint on the boss transform.
        DG.Tweening.ShortcutExtensions.DOKill(boss.transform);
        UnityEngine.Object.Destroy(boss.gameObject);
    }
    private static bool Prefix(BossPerformanceBase __instance)
    {
        if(closed.Remove(__instance.GetInstanceID())) return false;
        if(__instance is BossPerformance_Aya && __instance.GetComponent<Summon>()!=null) return false;
        if(NetworkSession.Instance==null && !CoopSession.Active) return true;
        // Temporary preload objects and replicas never initialized authoritative combat.
        var initialized=ActorContexts.Actors.Any(a=>a.Initialized && a.Player!=null);
#if THOIFNET_TEST
        if(Plugin.Isolated && !initialized) Plugin.Log.LogInfo("BOSS RESOURCE CLEANUP "+__instance.name+" scene="+__instance.gameObject.scene.name);
#endif
        return __instance.gameObject.scene.IsValid() && CoopSession.Host && initialized;
    }
}


// OnEnterAsync schedules a seven-second achievement check. It reads the current
// save before calling UnlockedAchievement, even if the room has already closed.
[HarmonyPatch]
internal static class CampAchievementTimer
{
    private static MethodBase TargetMethod()
    {
        var enter=AccessTools.Method(typeof(Rabi.IntermissionManager),"OnEnterAsync");
        var state=enter.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
        return AccessTools.Method(state,"MoveNext");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToList();
        var schedule=AccessTools.Method(typeof(PETimer),nameof(PETimer.AddTimeTask));
        var achievement=code.Single(i=>i.Calls(schedule));
        achievement.opcode=OpCodes.Call;
        achievement.operand=AccessTools.Method(typeof(CampAchievementTimer),nameof(Schedule));
        return code;
    }

    private static int Schedule(PETimer timer,Action<int> callback,double delay,TimeUnit unit,int count) =>
        CoopSession.Active ? 0 : timer.AddTimeTask(callback,delay,unit,count);
}

// Reuse the native arena initializer without running task/story introduction actions.
// PracticeMode itself remains false for a whole encounter so native stages keep advancing.
[HarmonyPatch]
internal static class EncounterArenaEntry
{
    internal static bool Started;
    internal static bool Initializing => Started && !BaseSingleTon<BattleManager>.Instance.AlreadyReStart;
    private static MethodBase TargetMethod()
    {
        var enter=AccessTools.Method(typeof(BattleManager),"OnEnterAsync");
        var state=enter.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
        var practice=AccessTools.Method(typeof(GameManager),nameof(GameManager.InitPractice));
        // Find the practice callback by its call site. Compiler-generated names drift across game builds.
        return PatchProcessor.ReadMethodBody(AccessTools.Method(state,"MoveNext"))
            .Where(i=>i.Key==OpCodes.Ldftn)
            .Select(i=>(MethodInfo)i.Value).Distinct()
            .Single(callback=>callback.DeclaringType==typeof(BattleManager) &&
                PatchProcessor.ReadMethodBody(callback).Any(i=>Equals(i.Value,practice)));
    }
    private static bool Prefix()
    {
        if(!CoopSession.Active || !CoopSession.Host || !CoopSession.InBossFlow) return true;
        if(Plugin.Instance.LeavingRoom) return false;
        StartPractice();
        return false;
    }
    internal static void StartPractice()
    {
        Started=true;
        // The native initializer sets this after both of its awaits have finished.
        BaseSingleTon<BattleManager>.Instance.AlreadyReStart=false;
        BaseMonoSingleTon<GameManager>.Instance.InitPractice();
    }
}

