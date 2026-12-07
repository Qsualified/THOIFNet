using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal static class CoopSession
{
    internal static HeroRun? Hero;
    internal static bool Active;
    internal static bool Host;
    internal static bool Starting;
    internal static bool Finished;
    internal static string Result = "";
    internal static PlayerData Template = null!;
    internal static float WorldBulletSpeed=1,WorldDisarm;
    internal static Boss? MainBoss;
    private static bool leaving;
    private static object[] originalSaves = Array.Empty<object>();
    private static StatisticsMgr? originalStatistics;
    private static readonly AccessTools.FieldRef<GameManager,int> taskId=AccessTools.FieldRefAccess<GameManager,int>("m_CurTaskId");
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
            if (Hero != null || hero) throw new InvalidOperationException("Another run owns the save containers");
            StartStage();
            return;
        }
        Active = true;
#if THOIFNET_TEST
        if(Plugin.Isolated) Plugin.Instance.TestRunning=true;
#endif
        Host = host;
        Plugin.Instance.HidePanel();
        var sm = BaseSingleTon<SaveManager>.Instance;
        var gm = BaseMonoSingleTon<GameManager>.Instance;
        originalSaves = new object[] { sm.CurSave1Data, sm.CurSave2Data, sm.CurSave3Data, sm.CurSave4Data };
        originalStatistics = GameManager.StatisticsMgr;
        originalPractice=gm.PracticeMode;originalHero=gm.HeroMode;originalBossMake=gm.BossMake;originalChallenge=gm.Challenge;originalDrm=sm.SettingData.DRM;
        originalBattleStep=BaseSingleTon<BattleManager>.Instance.Step;originalTask=gm.CurTaskId;originalLevel=gm.CurLevelIndex;originalLevels=gm.CurTaskLevels;originalGroup=gm.CurPracticeGroupIndex;originalStage=gm.CurPracticeStageIndex;originalIndex=gm.CurIndex;originalPracticeConfig=gm.Cur;
        if (hero)
        {
            Hero = new HeroRun();
            try
            {
                gm.PracticeMode = false; gm.BossMake = false; gm.Challenge = false;
                Hero.Initialize(gm);
                NetworkSession.Instance!.Pair!.Open(Hero);
            }
            catch
            {
                Hero.Restore(); Hero = null; Active = false;
                gm.HeroMode = originalHero; gm.PracticeMode = originalPractice;
                gm.BossMake = originalBossMake; gm.Challenge = originalChallenge;
                throw;
            }
            Starting = true;
            Template = Hero.Shared;
            MainMenuPanel.Instance.Hide();
            MainMenuPanel.Instance.gameObject.SetActive(false);
            BaseSingleTon<BattleManager>.Instance.GotoIntermission();
            return;
        }
        Template = UnityEngine.Object.Instantiate(gm.InitData);
        sm.CurSave1Data = new Save1Data { Data = UnityEngine.Object.Instantiate(Template), Index = 3 };
        sm.CurSave2Data = new Save2Data { Index = 3 };
        sm.CurSave3Data = new Save3Data { Index = 3 };
        sm.CurSave4Data = new Save4Data { Index = 3 };
        GameManager.StatisticsMgr = sm.CurSave2Data.StatisticsMgr;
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

    internal static void StopActors()
    {
        if (Hero != null) HeroRun.StopTracking();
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

    internal static void StartStage() => Plugin.Instance.StartCoroutine(Reload());

    private static IEnumerator Reload()
    {
        Starting=true;
        Finished=false;MainBoss=null;WorldBulletSpeed=1;WorldDisarm=0;
        Result="";
        if(Host && ActorContexts.Actors.Count>0)
        {
            StopActors();
            foreach(var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsInactive.Include,FindObjectsSortMode.None)) {PresentationBossCleanup.Close(boss.Performance);UnityEngine.Object.Destroy(boss.gameObject);}
            yield return new WaitForEndOfFrame();
            // Leaving during this frame used to let Reload carry on: it re-configured the encounter
            // and drove a native scene change back into the battle after Leave had already cleaned
            // up and restored the menu. A session that is no longer active must not resume.
            if(!Active || leaving) {Starting=false;yield break;}
        }
        // A guest has no native actors to destroy; its characters are World replicas. Reload used to
        // run the host teardown unconditionally and then change scene, which left the guest with an
        // empty world and no path back: both players disappeared and nothing rebuilt them. The guest
        // therefore resets its own presentation state and lets the host Spawn stream recreate the
        // replicas once the new scene is up.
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
        foreach(var actor in oldActors) if(actor.Root!=null) UnityEngine.Object.Destroy(actor.Root);
        EncounterCatalog.Configure();
        BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data=UnityEngine.Object.Instantiate(Template);
        EquipmentCatalog.Apply(BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data,NetworkSession.Instance?.Lobby.Choices[0]??EquipmentCatalog.Default,1);
        Time.timeScale=1;BattleMusic.Clear();EncounterFlow.Clear();
        BaseSingleTon<BattleManager>.Instance.Skip=true;BaseSingleTon<BattleManager>.Instance.Step=1;
        LoadingPanel.Instance.Type=0;
        BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,EncounterCatalog.Level);
        yield return new WaitForEndOfFrame();
        if(ActorContexts.Primary!=null && ActorContexts.Primary.Player==null) ActorContexts.Reset();
    }

    internal static void Complete(bool won)
    {
        if (Finished) return;
        Finished = true;
        Result = won ? "合作通关成功" : "全员阵亡";
        Time.timeScale = 0;BattleMusic.SetPaused(true);
        if(Host && won)
            foreach(var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsSortMode.None))
            {boss.StopAllCoroutines();boss.Performance.StopAllCoroutines();}
        if (Host) {NetworkSession.Instance?.Send(Message.Result,w=>{w.Put(NetworkSession.Instance.Epoch);w.Put(won);});if(RoundPresentation.Enabled) RoundPresentation.Finish(won);}
        Plugin.Log.LogInfo("Cooperative result: " + (won ? "WIN" : "DEFEAT"));
        Plugin.Instance.Status = Result;
    }

    internal static void PlayerStarted(Player player)
    {
        var actor = ActorContexts.Resolve(player)!;
        actor.Initialized = true;
        PlayerMarkers.Bind(actor.Id,Player.Spine.Anim);
        Plugin.Log.LogInfo("Actor " + actor.Id + " started: HP=" + player.CurHP);
        if (actor.Id == 1)
        {
            var level = Hero?.Row ?? EncounterCatalog.Level;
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
            player.transform.position = ActorContexts.Primary!.Player.transform.position + Vector3.left * 1.5f;
            Starting = false;
            Plugin.Instance.Status = Hero == null ? "双角色已生成："+EncounterCatalog.Caption(EncounterCatalog.Current) : "勇者初始营地";
        }
    }

    private const float ReviveDelay=15f;
    private static readonly AccessTools.FieldRef<PlayerHeart,bool> lethalContact=AccessTools.FieldRefAccess<PlayerHeart,bool>("die");

    internal static void Die(Player player)
    {
        var actor = ActorContexts.Resolve(player)!;
        if (actor.Dead || Hero?.Camp.Phase is CampPhase.Retrying or CampPhase.Terminal) return;
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"die-entry");
#endif
        // Enter before changing which living actor owns the ambient statics. This also
        // covers DieFun calls where our death prefix runs before the actor prefix.
        using (actor.Enter())
        {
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
        foreach (var behaviour in actor.Root.GetComponentsInChildren<MonoBehaviour>()) behaviour.StopAllCoroutines();
        Plugin.Log.LogInfo("Actor " + actor.Id + " died; reviving in " + ReviveDelay + "s unless both are down");
        // A simultaneous knock-out still ends the round; a lone death now only costs ReviveDelay.
        if (ActorContexts.Actors.All(a => a.Dead))
        {
            if(Hero!=null)
            {
                Hero.Endgame.TeamDown=true;
                Hero.Endgame.TeamDownFrame=Time.frameCount;
            }
            else Complete(false);
        }
        else if (Host)
        {
            if(Hero!=null) BaseMonoSingleTon<GameManager>.Instance.CanOparte=true;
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
            if(!Active || Starting || leaving || Finished || Hero?.Camp.Phase==CampPhase.Terminal || Hero?.Endgame.TeamDown==true || !actor.Dead || actor.Root==null || actor.Player==null ||
                !ActorContexts.Actors.Contains(actor) || session!=NetworkSession.Instance ||
                (session!=null && (!session.InBattle || session.Epoch!=epoch))) yield break;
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
        // PROTO B (evaluated): the native revive is Player.GZZY(), a private async void driven by the
        // GZZY item and 蓬莱之药. Calling it by reflection was tried here. It is not a drop-in: it
        // assumes the death path already ran (Die set, CanOparte false, shoot state exited), reads
        // Data.复活次数, plays the native resurgence effect and waits on Task.Delay, and the two
        // callers gate it on item state the co-op session does not set. Driving it would mean
        // synthesising that whole precondition set, which is more coupling than the explicit list
        // below. See docs/NATIVE-REUSE-0.5.3.md for the measured details.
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
            if(Hero!=null) lethalContact(Player.Heart.GetComponent<PlayerHeart>())=false;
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
            player.KeyboardDizzy.SetActive(false);
            player.GamepadDizzy.SetActive(false);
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
            var previousGravity=Player.Rigidbody2D.gravityScale;
            player.复活中=true;
            Player.Rigidbody2D.gravityScale=0f;
            player.设置血量 = true;
            player.CurHP = Hero==null ? player.MaxHP : 1;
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
            if (teammate != null) player.transform.position = teammate.Player.transform.position + Vector3.left * 1.5f;
        }
#if THOIFNET_TEST
        ReviveAuditTest.Trace(actor,"revive-after-scope");
#endif
        foreach (var collider in actor.DeathColliders) if (collider != null) collider.enabled = true;
        foreach (var renderer in actor.DeathRenderers) if (renderer != null) renderer.enabled = true;
        actor.DeathColliders = System.Array.Empty<Collider2D>();
        actor.DeathRenderers = System.Array.Empty<Renderer>();
        Plugin.Log.LogInfo("Actor " + actor.Id + " revived next to its teammate");
    }

    internal static bool NativeBattleControlsOpen=>!BaseSingleTon<BattleManager>.Instance.BattleBefore &&
        BaseMonoSingleTon<GameManager>.Instance.CanOparte && !Player.IsPerformancing &&
        Player.CurrentState?.State==State.Normal && Player.PlayerCantOprate<=0 && Player.Instance.CantOparate<=0;

    internal static void Update()
    {
        if (!Active || !Host || Starting || Finished || ActorContexts.Actors.Count != 2) return;
        if(!RoundPresentation.Blocked) EncounterFlow.Update();
        WorldBulletSpeed=1;WorldDisarm=0;
        // Sprint and fly are read here because the state machine is static and only valid
        // inside an actor scope; this loop already has each actor entered.
        var displacing=false;
        foreach(var actor in ActorContexts.Actors)
            if(!actor.Dead) using(actor.Enter())
            {
                WorldBulletSpeed=Mathf.Min(WorldBulletSpeed,actor.Player.EnemyBulletSpeedRate);WorldDisarm=Mathf.Max(WorldDisarm,actor.Player.JiaoXie);
                var state=Player.CurrentState;
                if(state!=null && (state.State==State.Sprint || state.State==State.Fly)) displacing=true;
            }
        PlayerCollision.Set(displacing,ActorContexts.Actors[0],ActorContexts.Actors[1]);
        if(Hero==null && MainBoss==null && Boss.Instance!=null && Boss.Instance.name.Replace("(Clone)","").Trim()==EncounterCatalog.Level.bossId) MainBoss=Boss.Instance;
        var first=ActorContexts.Actors[0];
        var second=ActorContexts.Actors[1];
        if (!second.Ready && first.Initialized && second.Initialized && Time.timeScale>0 && Player.CurrentState.State==State.Normal &&
            ((Hero?.Level is -1 or 5202) || NativeBattleControlsOpen))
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
                second.Player.CanFly=1;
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
        if (Hero != null)
        {
            // OnPreload and ChangeScene are native async methods. Let the
            // requested transition finish under the temporary save bindings.
            var deadline = Time.realtimeSinceStartup + 60;
            // A fully entered camp can retain its loading overlay after native work completes.
            var campLoaded = Hero.Level == -1 && Hero.CampEntered && !Starting;
            while ((!Hero.CampEntered && (Hero.Level == -1 || Starting)) || !Hero.CampWork.IsCompleted ||
                (!campLoaded && LoadingPanel.Instance.gameObject.activeInHierarchy))
            {
                if (Time.realtimeSinceStartup >= deadline)
                    throw new TimeoutException("Hero camp did not finish loading before leave");
                yield return null;
            }
            Hero.CampWork.GetAwaiter().GetResult();
        }
        if (Hero != null)
        {
            Hero.Leaving = true;
            Hero.Camp.HideHints();
            // The native pause exit invalidates pending BaseAction.Start and Finish the same way.
            if(Host) BaseMonoSingleTon<GameManager>.Instance.StepIndex++;
            Hero.FixedView.Clear(handOffSceneMask:Hero.Camp.Phase==CampPhase.Terminal);
            Hero.Camp.CloseSelection(leaving:true);
            HeroFixedView.CloseNativePanels();
            Hero.Rewards.Close();
            Hero.Endgame.CloseView();
            Hero.Trade.Exit();
            if(Host && Hero.Level>=0)
            {
                // Reisen's stage leaves aimed emitters outside the boss root. OnDisable stops
                // their schedules while the Player target still exists; scene unload owns destruction.
                var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                foreach(var emitter in UnityEngine.Object.FindObjectsByType<Emitter>(FindObjectsSortMode.None))
                    if(emitter.gameObject.scene==scene && emitter.朝向目标方向) emitter.enabled=false;
            }
            if (Hero.Level==-1)
            {
                // Elevator animation events and NPC turning still dereference the camp Player.
                foreach (var lift in UnityEngine.Object.FindObjectsByType<HeroModePerformance>(FindObjectsSortMode.None))
                    lift.gameObject.SetActive(false);
                foreach (var npc in UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None))
                    npc.gameObject.SetActive(false);
            }
        }
        RoundPresentation.Reset();Performance.Save();
        // Leave can arrive while Reload is mid-flight; Starting is what tells every coroutine and
        // the network tick to stand down, and it must be set before the first yield below.
        Starting=true;
        BattlePanel.Instance.Hide();
        BattlePanel.Instance.gameObject.SetActive(false);
        ClientSceneLogic.Clear();BattleMusic.Clear();EncounterFlow.Clear();PlayerCollision.Restore();
        var network=NetworkSession.Instance;
        if(network!=null) {network.Inputs.Dispose();network.InBattle=false;network.RemoteReady=false;network.World.Clear();}
        if(Host)
        {
            StopActors();
            // Homing bullets may update until scene unload. Retire the native enemy
            // registry before destroying the Boss objects referenced by its IEnemy entries.
            if (Hero?.Level>=0) BaseSingleTon<BattleManager>.Instance.ClearEnemy();
            // Native Boss cleanup (e.g. Suika attraction) still accesses the living Player singleton.
            foreach(var boss in UnityEngine.Object.FindObjectsByType<Boss>(FindObjectsInactive.Include,FindObjectsSortMode.None)) {PresentationBossCleanup.Close(boss.Performance);UnityEngine.Object.Destroy(boss.gameObject);}
            yield return new WaitForEndOfFrame();
        }
        if(Host)
            foreach(var actor in ActorContexts.Actors) if(actor.Root!=null) UnityEngine.Object.Destroy(actor.Root);
        if (Hero != null)
        {
            // Player.OnDestroy runs in its owner's scope and rebinds that
            // slot. Finish it before reselecting the temporary return slot.
            if (Host) yield return new WaitForEndOfFrame();
            Hero.Bind(1);
            var game = BaseMonoSingleTon<GameManager>.Instance;
            game.HeroMode = false;
            Player.FirstHero = false; Player.m_FirstHeroMode = false;
            var saves = BaseSingleTon<SaveManager>.Instance;
            saves.SetCurSaveData(saves.OldIndex);
            Player.Data = saves.CurSave1Data.Data;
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
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy || (Hero == null ? BattleSceneActive() : UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "MainPanel" || LoadingPanel.Instance.gameObject.activeInHierarchy))
        {
            if(Time.realtimeSinceStartup>=menuDeadline)
            {
                // `leaving` stays set on purpose: Unsafe latches on it, so no new room or round can
                // start on this half-state, and the teardown is never re-entered.
#if THOIFNET_TEST
                BattleExitTraceTest.Trace("CoopSession.Leave menu wait TIMEOUT lastState="+lastWait);
#endif
                Plugin.Instance.Status="返回主菜单超时，合作状态未安全结束，请退出游戏后重新启动";
                Plugin.Log.LogError("Cooperative leave timed out; original save references retained (battle scene active="+BattleSceneActive()+")");
                Plugin.Instance.ShowPanel();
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
        var sm=BaseSingleTon<SaveManager>.Instance;
        sm.CurSave1Data=(Save1Data)originalSaves[0];
        sm.CurSave2Data=(Save2Data)originalSaves[1];
        sm.CurSave3Data=(Save3Data)originalSaves[2];
        sm.CurSave4Data=(Save4Data)originalSaves[3];
        GameManager.StatisticsMgr=originalStatistics!;
        var gm=BaseMonoSingleTon<GameManager>.Instance;gm.PracticeMode=originalPractice;gm.HeroMode=originalHero;gm.BossMake=originalBossMake;gm.Challenge=originalChallenge;
        BaseSingleTon<BattleManager>.Instance.Step=originalBattleStep;taskId(gm)=originalTask;gm.CurTaskLevels=originalLevels;gm.CurLevelIndex=originalLevel;gm.CurPracticeGroupIndex=originalGroup;gm.CurPracticeStageIndex=originalStage;gm.CurIndex=originalIndex;gm.Cur=originalPracticeConfig;sm.SettingData.DRM=originalDrm;
        if (Hero != null)
        {
            Hero.Restore(); Hero = null; Template = null!;
        }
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
        if (!CoopSession.Active || !CoopSession.Host) return;
        if(ActorContexts.Primary!=null && ActorContexts.Primary.Player==null) ActorContexts.Reset();
        var actor = ActorContexts.Resolve(__instance) ?? ActorContexts.Register(__instance, 1);
        __state = actor.Enter();
        if (CoopSession.Hero != null)
        {
            // Native Player.Start copies these battle-wide counters into the
            // equipped cards before initializing the spell HUD.
            var battle = BaseSingleTon<BattleManager>.Instance;
            var d=actor.Data;
            battle.QTimes = CoopSession.Hero.Level<0 ? d.CurEquipSpellCards[0].Times1 : d.QTimes1;
            battle.ETimes = CoopSession.Hero.Level<0 ? d.CurEquipSpellCards[1].Times1 : d.ETimes1;
        }
    }
    private static void Postfix(Player __instance)
    {
        if (CoopSession.Active && CoopSession.Host) CoopSession.PlayerStarted(__instance);
    }
    private static Exception? Finalizer(Exception? __exception, ActorScope __state)
    {
        __state.Dispose();
        return __exception;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.DieFun))]
internal static class PlayerDeathPatch
{
    private static bool Prefix(Player __instance, ref bool __result)
    {
        if (!CoopSession.Active) return true;
        CoopSession.Die(__instance);
        __result = true;
        return false;
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SavePlayerData))]
internal static class SessionSaveGuard { private static bool Prefix() => !CoopSession.Active; }

[HarmonyPatch(typeof(ChangeScenePrucedure), nameof(ChangeScenePrucedure.OnEnter))]
internal static class StageCompletionPatch
{
    private static bool Prefix(object[] args)
    {
        if (!CoopSession.Active) return true;
        var row = (RowCfgLevel)args[0];
        if (CoopSession.Hero is HeroRun run)
        {
            if (row.id >= 0 && CoopSession.Host) run.Camp.StartBattleScene(run, row);
            if (row.id == -1 || row.id == -2)
            {
                if (row.id==-1 && run.Level>=0 && CoopSession.Host)
                {
                    var room=NetworkSession.Instance!;
                    if (!room.CaptureHero(run,phase:"camp")) return false;
                    uint next=room.Epoch+1;
                    room.Send(Message.HeroScene,w=>{w.Put(room.Epoch);w.Put(next);w.Put(-1);w.Put(run.Shared.CurTaskID);});
                    room.ResetHeroScene(next);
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
    private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertyGetter(typeof(Player),nameof(Player.EnemyBulletSpeedRate));
        yield return AccessTools.PropertyGetter(typeof(Player),nameof(Player.JiaoXie));
    }
    [HarmonyPriority(Priority.First)]
    private static void Prefix(out bool __state)=>__state=CoopSession.Active && CoopSession.Host && ActorContexts.Current==null;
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
        if(!CoopSession.Active || !CoopSession.Host || CoopSession.Hero != null) return true;
        var boss=__instance.Instance;
        if(boss!=CoopSession.MainBoss && boss.name.Replace("(Clone)","").Trim()!=EncounterCatalog.Level.bossId) return true;
        CoopSession.Complete(true);__result=Array.Empty<object>().GetEnumerator();return false;
    }
}

[HarmonyPatch(typeof(BossPerformanceBase),nameof(BossPerformanceBase.OnDestroy))]
internal static class PresentationBossCleanup
{
    private static readonly System.Collections.Generic.HashSet<int> closed=new System.Collections.Generic.HashSet<int>();
    internal static void Close(BossPerformanceBase performance) {performance.Close(true);closed.Add(performance.GetInstanceID());}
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


// Reuse the native arena initializer without running task/story introduction actions.
// PracticeMode itself remains false for a whole encounter so native stages keep advancing.
[HarmonyPatch]
internal static class EncounterArenaEntry
{
    private static System.Reflection.MethodBase TargetMethod()=>AccessTools.Method(typeof(BattleManager),"<OnEnter>b__74_2");
    private static bool Prefix()
    {
        if(!CoopSession.Active || !CoopSession.Host || CoopSession.Hero != null) return true;
        BaseMonoSingleTon<GameManager>.Instance.InitPractice();return false;
    }
}

