using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace THOIFNet;

[HarmonyPatch(typeof(BattleManager), nameof(BattleManager.OnEnter))]
internal static class ClientBattlePatch
{
    private static bool Prefix()
    {
#if THOIFNET_TEST
        if(CoopSession.Active && NetworkSession.Instance?.Pilot is {} pilot)
        {
            pilot.EnterScene();
            return false;
        }
#endif
        if(!CoopSession.Active || CoopSession.Host) return true;
        if(Plugin.Instance.LeavingRoom || NetworkSession.Instance is not {Connected:true} room)
        {
            CoopSession.Starting=false;
            return false;
        }
        if (HeroDualCombatBridge.ArenaActive)
        {
            HeroDualCombatBridge.SpawnArenaGuest(room);
            return false;
        }
        if (HeroDualCombatBridge.Enabled && CoopSession.HeroInFlow is { Level: >= 0 } run)
        {
            bool enter = HeroDualCombatBridge.EnterGuestScene(run);
            if (HeroDualCombatBridge.GuestNeedsInitGate(run)) return false;
            if (enter)
            {
                ClientSceneLogic.ClearGuestEnemies();
                HeroDualCombatBridge.SpawnGuest(run, retry: false);
                return false;
            }
        }
        CoopSession.Starting=false;
        UIMgr.Instance.SceneMask.gameObject.SetActive(false);
        UIMgr.Instance.PanelFadeMask.gameObject.SetActive(false);
        MainMenuPanel.Instance.gameObject.SetActive(false);
        room.SceneReady();
        Plugin.Instance.Status="联机已开始；你控制 P2";
        return false;
    }
}

// The guest uses one Start edge in both modes. A downed dual host has no
// surviving local Player.Update to open the menu, so use the same edge here.
[HarmonyPatch(typeof(InputMgr),"Update")]
internal static class CoopGuestPause
{
    // ESC is a held value, so polling it every frame toggled the menu open and shut while the key
    // stayed down. Only the press may act, exactly like the native handler whose CanOpenPauseTime
    // window the guest does not have.
    private static bool held;
    private static void Postfix()
    {
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {DemoPlay:true})
        {
            if(InputMgr.Startt<=.1f) held=false;
            if(!Application.isFocused || !CoopSession.Active || CoopSession.Host || InputMgr.Startt<=.1f) return;
            HandleStart();
            return;
        }
#endif
        if(!CoopSession.Active || CoopSession.Host && !HeroDualCombatBridge.HostSingleP1Active) return;
        if(InputMgr.Startt<=.1f) { held=false; return; }
        if(CoopSession.Host && ActorContexts.Primary is not { Dead:true }) return;
        // The two-process frontend test drives this handler explicitly: its windows are never
        // focused and the isolated flag would otherwise hide the real path from the test.
#if THOIFNET_TEST
        if(Plugin.Isolated && !FrontendTest.Enabled && !ConsolidationTest.Enabled && !HeroInteractionTest.CheckingElevator) return;
        if(!Application.isFocused && !FrontendTest.Enabled && !ConsolidationTest.Enabled && !HeroInteractionTest.CheckingElevator) return;
#else
        if(!Application.isFocused) return;
#endif
        HandleStart();
    }

    private static void HandleStart()
    {
        if(held) return;
        held=true;
        if(CoopSession.Starting || CoopSession.Finished || RoundPresentation.Blocked) return;
        // Only during a live battle: the Boss/equipment pages must keep ignoring ESC.
        if(NetworkSession.Instance is not {InBattle:true,Editing:false}) return;
        var plugin=Plugin.Instance;
        if(CoopSession.Host)
        {
            if(!plugin.Paused && !plugin.RemotePausePending) PausePanel.Instance.Show();
            return;
        }
        if(plugin.GuestWantsPause)
        {
            plugin.ClosePause();
            plugin.HidePausePanelIfOpen();
        }
        else PausePanel.Instance.Show();
    }

    // Native StartD also calls Back on the original page. Consume only an early
    // cancellation or a reopen during fade-out; native Back handles navigation.
    [HarmonyPatch(typeof(PausePanel),"Back")]
    private static class GuestStartBack
    {
        private static readonly AccessTools.FieldRef<PausePanel,int> page=AccessTools.FieldRefAccess<PausePanel,int>("m_PageIndex");
        private static bool Prefix(PausePanel __instance)
        {
#if THOIFNET_TEST
            if(NetworkSession.Instance?.Pilot is {DemoPlay:true} && InputMgr.Startt>.1f && __instance.gameObject.activeInHierarchy)
            {
                if(!Application.isFocused) return false;
                // StartD precedes Update. Do not let the closing press reopen the menu.
                held=true;
                if(CoopSession.Host) return true;
            }
#endif
            if(!CoopSession.Active || InputMgr.Startt<=.1f || !__instance.gameObject.activeInHierarchy)
                return true;
            if(CoopSession.Host)
            {
                if(HeroDualCombatBridge.HostSingleP1Active) held=true;
                return true;
            }
            var plugin=Plugin.Instance;
            if(__instance.HideDuration || page(__instance)==1 && (!plugin.Paused || !plugin.GuestWantsPause))
            {
                HandleStart();
                return false;
            }
            held=true;
            return true;
        }
    }
    internal static bool ConsumePlayerStart=>held || !CoopSession.Host;
}

internal static class ClientSceneLogic
{
    private static bool masksCached;
    private static UnityEngine.UI.Image[] masks=System.Array.Empty<UnityEngine.UI.Image>();
    internal static void Update()
    {
        if(!CoopSession.Active || CoopSession.Host || CoopSession.Starting) return;
        if(!masksCached)
        {
            masksCached=true;
            masks=UnityEngine.Object.FindObjectsByType<UnityEngine.UI.Image>(FindObjectsInactive.Include,FindObjectsSortMode.None)
                .Where(i=>i.name=="SceneMask" || i.name=="TeleportFadeCanvas").ToArray();
        }
        var hero=CoopSession.HeroInFlow;
        foreach(var mask in masks)
            if(mask && (mask!=UIMgr.Instance.SceneMask || !CoopSession.InHeroFlow) && mask.gameObject.activeSelf)
                mask.gameObject.SetActive(false);
        if(hero is {Leaving:false}) hero.FixedView.PresentSceneMask();
    }
    internal static bool NativeEnemy(MonoBehaviour script)
    {
        if (!script || script is not (Boss or BossPerformanceBase or Patrol or Emitter) ||
            !HeroDualCombatBridge.GuestBattle) return false;
        var scene = script.gameObject.scene;
        // WorldReplication creates templates and visuals in DontDestroyOnLoad.
        if (!HeroDualLifeState.SuppressNativeEnemy(CoopSession.Host, HeroDualCombatBridge.DualActive,
            scene.IsValid() && EncounterCatalog.BattleScene(scene))) return false;
        if (script is Emitter emitter)
            return emitter._userType != EmitterUserType.Player &&
                emitter.GetComponentInParent<Player>(true) == null && ActorContexts.Resolve(emitter)?.Id != 2;
        return true;
    }

    internal static void ClearGuestEnemies()
    {
        // Init may complete after sceneLoaded. Include inactive roots and siblings.
        foreach (var root in UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects())
            foreach (var script in root.GetComponentsInChildren<MonoBehaviour>(true))
                if (NativeEnemy(script))
                {
                    script.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(script.gameObject);
                }
    }
    internal static void Clear()
    {
        masks=System.Array.Empty<UnityEngine.UI.Image>();masksCached=false;CoopHud.Clear();
    }
    internal static void Loaded(UnityEngine.SceneManagement.Scene scene,UnityEngine.SceneManagement.LoadSceneMode mode)
    {
        SceneEnvironment.Loaded(scene);
        if(!CoopSession.Active) return;
        bool coopScene=EncounterCatalog.BattleScene(scene);
        // ChangeScenePrucedure attaches the UI camera only after scene cleanup and
        // preload. The new scene can already render while LoadingPanel is visible.
        if(coopScene && mode==UnityEngine.SceneManagement.LoadSceneMode.Single && LoadingPanel.Instance &&
            (CoopSession.Starting || LoadingPanel.Instance.gameObject.activeInHierarchy))
        {
            var main=Camera.main;
            var ui=BaseMonoSingleTon<GameManager>.Instance.UiCamera;
            if(main && main.gameObject.scene==scene && ui && ui!=main)
            {
                var stack=main.GetUniversalAdditionalCameraData().cameraStack;
                if(stack!=null && !stack.Contains(ui)) stack.Add(ui);
            }
        }
        if(coopScene) CoopPauseMenu.PrepareWhileLoading();
        if(coopScene && CoopSession.HeroInFlow is {Level:>=0} hero) hero.FixedView.PrewarmVictories();
        if(CoopSession.Host && !CoopSession.Movement) return;
        if(CoopSession.HeroInFlow is {Leaving:false} guest && (coopScene || scene.name=="营地"))
            guest.FixedView.PrewarmGuestPanels(scene.name=="营地");
        if(CoopSession.CampScene != null && scene.name=="营地")
            foreach(var root in scene.GetRootGameObjects())
                foreach(var script in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if(script is ShowHideTool or PCC) script.enabled=false;
                    if(script is HeroModePerformance lift)
                    {
                        lift.enabled=false;
                        lift.GetComponent<Animator>().enabled=false;
                    }
                }
        if(!coopScene) return;
        if(!CoopSession.Movement) CombatTips.PrewarmGuest();
        if(!CoopSession.Movement && CoopSession.CampScene == null && !Plugin.Instance.LeavingRoom &&
            NetworkSession.Instance is {Connected:true} room)
            Plugin.Instance.StartCoroutine(room.World.PrewarmBattle());
        Clear();
        foreach(var root in scene.GetRootGameObjects())
            foreach(var script in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (NativeEnemy(script))
                {
                    script.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(script.gameObject);
                    continue;
                }
                if(script!=null && (script is Player || script is Boss || script is Patrol || script is Emitter || script is SceneFollowTool || script is SceneFollowTool1 || script is SceneFollowTool2 || script.GetType().Name.StartsWith("BattleEvent",StringComparison.Ordinal))) script.enabled=false;
            }
    }
}
[HarmonyPatch]
internal static class HeroGuestCampDecor
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(ShowHideTool),"OnEnable");
        yield return AccessTools.Method(typeof(ShowHideTool),"AA");
        yield return AccessTools.Method(typeof(PCC),"OnEnable");
    }
    private static bool Prefix(MonoBehaviour __instance) =>
        CoopSession.Host || CoopSession.CampScene == null || __instance.gameObject.scene.name!="营地";
}
[HarmonyPatch]
internal static class ClientCameraLogic
{
    private static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(CameraFollow))
        .Where(method=>method.Name is "FixedUpdate" or "LateUpdate" or "ChangeSize" or "Focus" or "Focus1");
    private static bool Prefix()=>!CoopSession.Active || CoopSession.Host || CoopSession.Movement;
}

// Koishi's heart rings, Kaguya's tracking stars and Reimu's dash trail spawn directly, bypassing
// BulletEmitter's BulletType assignment. Retain the exact ID across the async load.
[HarmonyPatch]
internal static class ReplicatedDirectBullet
{
    // Tool060 changes target for every follower in a single Update. Capture the
    // individual transform at launch, before the next iteration overwrites it.
    private static readonly AccessTools.FieldRef<Tool060, Transform> follower =
        AccessTools.FieldRefAccess<Tool060, Transform>("target");

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Tool022),nameof(Tool022.CreateItem));
        yield return AccessTools.Method(typeof(Tool060),"Update");
        // DashSlash schedules the spawn inside a timer callback. Let the
        // transpiler match the exact SpawnBulletSync call in those closures.
        foreach(var closure in typeof(BossPerformance_Reimu).GetNestedTypes(BindingFlags.NonPublic))
        foreach(var method in AccessTools.GetDeclaredMethods(closure))
            if(method.Name.StartsWith("<DashSlash>b__",StringComparison.Ordinal))
                yield return method;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        var spawn = AccessTools.Method(typeof(AssetUtil), nameof(AssetUtil.SpawnBulletSync));
        var replacement = AccessTools.Method(typeof(ReplicatedDirectBullet), nameof(Spawn));
        // Tool022 starts a coroutine and Tool060 parents the shot to one of its
        // own objects. Reimu's timer closure only retains the target positions.
        bool hasOwner = original.DeclaringType == typeof(Tool022) || original.DeclaringType == typeof(Tool060);
        foreach (var instruction in code)
        {
            if (instruction.Calls(spawn))
            {
                var owner = new CodeInstruction(hasOwner ? OpCodes.Ldarg_0 : OpCodes.Ldnull);
                instruction.MoveLabelsTo(owner);
                instruction.MoveBlocksTo(owner);
                yield return owner;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
    }

    private static void Spawn(EnumBullet type,Action<Bullet> created,bool ring,uint? epoch,int scene,
        Func<bool>? canCreate,Func<bool> paused,BulletEmitter emitter,MonoBehaviour? owner)
    {
        if(CoopSession.Host && NetworkSession.Instance is {WorldActive:true} room)
        {
            var target = owner is Tool060 chain ? follower(chain) : null;
            created = room.World.BindDirectBullet(type, created, owner, target, ref canCreate);
        }
        AssetUtil.SpawnBulletSync(type,created,ring,epoch,scene,canCreate,paused,emitter);
    }
}

// Tool022.Co starts another tween after each wait. A pooled bullet can
// already belong to a different pattern by the time the wait finishes.
[HarmonyPatch(typeof(Tool022),nameof(Tool022.Co))]
internal static class DirectBulletTrajectory
{
    private static void Postfix(Tool022 __instance, GameObject bullet, ref IEnumerator __result)
    {
        if (!CoopSession.Active || NetworkSession.Instance is not { Host:true } room) return;
        if (!bullet || !bullet.TryGetComponent<Bullet>(out var shot))
        {
            __result = Array.Empty<object>().GetEnumerator();
            return;
        }
        __result = Follow(__result, __instance, shot, shot.LifecycleVersion, room, room.Epoch);
    }

    private static IEnumerator Follow(IEnumerator path, Tool022 owner, Bullet shot, uint lifetime,
        NetworkSession room, uint epoch)
    {
        using (path as IDisposable)
        {
            while (room == NetworkSession.Instance && room.Epoch == epoch && room.WorldActive &&
                owner && owner.isActiveAndEnabled && shot && shot.IsCurrentLifetime(lifetime) && path.MoveNext())
                yield return path.Current;
        }
    }
}

[HarmonyPatch(typeof(Bullet),nameof(Bullet.OnRecycle))]
internal static class ReplicatedBulletRecycle
{
    private static void Prefix(Bullet __instance)
    {
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {WavePilot:true} pilot) pilot.WaveRecycle(__instance);
        if(SuikaPatternTest.Enabled) SuikaPatternTest.Recycle(__instance);
#endif
        NetworkSession.Instance?.World.Recycled(__instance.gameObject);
    }
}

[HarmonyPatch(typeof(Thing),nameof(Thing.OnRecycle))]
internal static class ReplicatedEffectRecycle
{
    private static void Prefix(Thing __instance) => NetworkSession.Instance?.World.Recycled(__instance.gameObject);
}

[HarmonyPatch(typeof(PropItem),nameof(PropItem.Show))]
internal static class SecondaryHudPatch
{
    private static bool Prefix(List<Prop> __0)
    {
        if (!CoopSession.Host || ActorContexts.Current?.Id!=2) return true;
        if (CoopSession.HeroInFlow is HeroRun run)
            run.Camp.GuestProps=__0.Where(p=>p.ID>=0 && DataMgr.PropsDic[p.ID].type!=3).Select(p=>p.ID).ToArray();
        return false;
    }
}

[HarmonyPatch]
internal static class SecondarySpellHudPatch
{
    private static MethodBase TargetMethod() => AccessTools.Method(AccessTools.Field(typeof(BattlePanel),"SpellChange").FieldType,"Init");
    private static bool Prefix()
    {
        if (!CoopSession.Host || ActorContexts.Current?.Id!=2) return true;
        if (CoopSession.HeroHooksActive)
        {
            var d=Player.Data;
            SpellChange.Instance.PlayerNormal=Player.Instance.PlayerNormal;
            SpellChange.Instance.QTimes=d.Q<0?0:DataMgr.SpellCardDic[d.Q].times==0?9999999:d.QP.Times1;
            SpellChange.Instance.ETimes=d.E<0?0:DataMgr.SpellCardDic[d.E].times==0?9999999:d.EP.Times1;
        }
        return false;
    }
}

internal static class CoopCamera
{
    internal static void SnapCamp()
    {
        var follow=CameraFollow.Instance;
        var camera=Camera.main;
        var walls=HeroCamp.Walls;
        float center=(walls.z+walls.w)*.5f;
        float travel=Mathf.Max(0,(walls.w-walls.z)*.5f-camera.orthographicSize*camera.aspect);
        var targetX=Mathf.Clamp(ActorContexts.Primary!.Player.transform.position.x+follow.FollowOffset.x,center-travel,center+travel);
        var shift=Vector3.right*(targetX-follow.transform.position.x);
        var cameraPosition=camera.transform.position;
        follow.transform.position+=shift;
        camera.transform.position=cameraPosition+shift;
    }

    internal static readonly Func<Player,Vector3> RenderPosition=AccessTools.MethodDelegate<Func<Player,Vector3>>(
        AccessTools.PropertyGetter(typeof(Player),"RenderPosition"));
    internal static readonly Func<Player,Vector3> FollowPosition=AccessTools.MethodDelegate<Func<Player,Vector3>>(
        AccessTools.PropertyGetter(typeof(Player),"CameraFollowPosition"));
    internal static Vector3 TargetPosition(Vector3 native)
    {
        if (!CoopSession.Active || !CoopSession.Host || CoopSession.Starting || CoopSession.Movement ||
            ActorContexts.Primary is not { } host || !host.Player) return native;
        if (!host.Dead) return FollowPosition(host.Player);
        if (HeroDualCombatSync.LiveGuestTarget is Transform peer) return peer.position;
        if (ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1] is { Dead:false } other && other.Player)
            return FollowPosition(other.Player);
        return native;
    }

    internal static bool InCombat => CoopSession.Active && !CoopSession.Starting && !CoopSession.Finished &&
        !CoopSession.Movement && (CoopSession.InHeroFlow
            ? CoopSession.HeroInFlow is { Level: >= 0, Leaving:false, Camp.Phase:CampPhase.Fighting }
            : CoopSession.Mode == CoopMode.BossBattle && !RoundPresentation.Blocked);

    // CameraSize also sets Performance during a zoom-only cue. The native
    // LateUpdate skips positioning for a target tween and its completion frame.
    private static readonly AccessTools.FieldRef<CameraFollow,Tween> positionTween =
        AccessTools.FieldRefAccess<CameraFollow,Tween>("m_Tween3");
    private static readonly AccessTools.FieldRef<CameraFollow,int> positionCompletedFrame =
        AccessTools.FieldRefAccess<CameraFollow,int>("m_PositionFocusCompletedFrame");

    internal static bool ScriptedShot(CameraFollow follow)
    {
        if (!follow.IsFollow || follow.PageShow || follow.Des) return true;
        var motion = positionTween(follow);
        return positionCompletedFrame(follow) == Time.frameCount || motion.IsActive() && motion.IsPlaying();
    }

    internal static bool SweepingBoss => CoopSession.HeroInFlow is { Level: >= 0 } hero
        ? hero.BossKey.StartsWith("射命丸文", StringComparison.Ordinal)
        : EncounterCatalog.Current.Boss == 6;

    internal static bool FactoryTracks(int stage)
    {
        if (CoopSession.HeroInFlow is { Level: >= 0 } hero)
            return hero.Level == 5005 && stage == 4;
        // In single-stage practice the game replaces the stage list with
        // just the selected entry, so the HUD always reports 1/1.
        var pick = EncounterCatalog.Current;
        return pick.Boss == 5 && !pick.Challenge && (pick.Stage < 0 ? stage == 4 : pick.Stage == 3);
    }

    internal static BattleFocus Capture(CameraFollow follow, Camera camera, in BattleFocus previous)
    {
        var boss = Boss.Instance;
        // Nexting is set on every stage break. Only surrender the personal
        // camera for an actual scripted shot or the end of a battle.
        if (!InCombat || !boss || boss.Die ||
            !follow || ScriptedShot(follow) ||
            !camera || !camera.orthographic || camera.aspect <= 0 || camera.orthographicSize <= 0)
            return default;

        var center = boss.中心点 ? boss.中心点.position : boss.transform.position;
        var walls = HeroCamp.Walls;
        float left = follow.GetL(walls.z), right = follow.GetR(walls.w);
        if (left > right || walls.y > walls.x || follow.XRange.x > follow.XRange.y ||
            follow.YRange.x > follow.YRange.y) return default;
        // Hidden stage changes sometimes park the actor outside arena bounds.
        // Keep the last usable focus until the next stage has a real target.
        if (!boss.InCombat || !boss.isActiveAndEnabled ||
            walls.x > walls.y && (center.y > walls.x + camera.orthographicSize ||
                center.y < walls.y - camera.orthographicSize))
        {
            if (!previous.Active || !boss.Nexting && !boss.InCombat) return default;
            center = new Vector3(previous.BossX, previous.BossY, 0);
        }
        return new BattleFocus {
            BossX = center.x, BossY = center.y, MaxSize = Mathf.Max(camera.orthographicSize, follow.FovRange.y),
            Left = left, Right = right, Bottom = walls.y, Top = walls.x,
            MinX = follow.XRange.x, MaxX = follow.XRange.y, MinY = follow.YRange.x, MaxY = follow.YRange.y
        };
    }
}

// Keep native follow and scripted shots. WorldReplication frames each player
// with the current boss only during playable battle frames.
[HarmonyPatch(typeof(CameraFollow),"StepFollow")]
internal static class CoopCameraTarget
{
    private static void Prefix(ref Vector3 playerPosition)=>playerPosition=CoopCamera.TargetPosition(playerPosition);

    // StepFollow normally returns immediately when Player.Instance is dead.
    // In dual combat that singleton remains P1 even while P2 is alive.
    private static bool StopForDeath(bool dead) => dead &&
        !(HeroDualCombatBridge.HostSingleP1Active && HeroDualCombatSync.LiveGuestTarget);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var die=AccessTools.Field(typeof(Player),nameof(Player.Die));
        var isDie=AccessTools.Field(typeof(Player),nameof(Player.IsDie));
        var stop=AccessTools.Method(typeof(CoopCameraTarget),nameof(StopForDeath));
        foreach(var instruction in code)
        {
            yield return instruction;
            if(instruction.LoadsField(die) || instruction.LoadsField(isDie))
                yield return new CodeInstruction(OpCodes.Call,stop);
        }
    }
}

[HarmonyPatch(typeof(SpineAnimQueue),"OnEnable")]
internal static class ClientSceneAnimationQueue
{
    private static bool Prefix(SpineAnimQueue __instance) => !CoopSession.Active || CoopSession.Host;
}

// Both peers get the original pause menu. The host still owns the clock: opening the menu sends
// the pause request, and the guest mirrors whatever the host decides.
//
// The guest cannot run PausePanel.Show(): it dereferences Player.Instance.CanOpenPauseTime, and the
// guest disables its Player components, so Instance is null. Calling PanelBase.Show instead does not
// help - MethodBase.Invoke dispatches virtually, so it re-entered this patch and the panel never
// opened at all. It also must not schedule DelayShow on scaled time: the host freezes the clock as
// soon as the request arrives, and a scaled task then never fires - the frozen frame with no menu
// the player reported. The guest therefore performs Show's bookkeeping itself and runs the panel's
// own DelayShow, which is patched below to drop the Player-dependent lines.
[HarmonyPatch(typeof(PausePanel),nameof(PausePanel.Show))]
internal static class CoopPausePanel
{
    // The terminal decision clears the dual attempt before the final pair
    // write finishes. A late ESC must not reopen the menu in that interval.
    internal static bool BlocksOpen => CoopSession.HeroInFlow?.Camp.Phase==CampPhase.Terminal ||
        HeroDualCombatBridge.DualActive &&
        (HeroDualCombatBridge.WaitingForResult || HeroDualCombatBridge.TeamDown || EncounterFlow.Frozen ||
            (HeroDualCombatBridge.ArenaActive ? !HeroDualCombatBridge.ArenaFighting :
                CoopSession.HeroInFlow?.Camp.Phase != CampPhase.Fighting));
    private static readonly AccessTools.FieldRef<PanelBase,bool> showing=AccessTools.FieldRefAccess<PanelBase,bool>("m_ShowDuration");
    private static readonly AccessTools.FieldRef<PanelBase,bool> hiding=AccessTools.FieldRefAccess<PanelBase,bool>("m_HideDuration");
    private static readonly AccessTools.FieldRef<PanelBase,float> hideCd=AccessTools.FieldRefAccess<PanelBase,float>("HideCD");
    private static readonly Action<PausePanel,Action?> delayShow=AccessTools.MethodDelegate<Action<PausePanel,Action?>>(AccessTools.Method(typeof(PausePanel),"DelayShow"));
    // Opening the menu is shared by the guest's own ESC press and the host's pause, so a host-side
    // pause does not leave the guest on a frozen frame with nothing to click.
    internal static void Open(PausePanel __instance, Action? hideEvent)
    {
        if(__instance.HideDuration) CoopPauseTasks.HideImmediately(__instance);
        if(__instance.gameObject.activeInHierarchy || showing(__instance)) return;
        UIMgr.Instance.BgmNameGo.gameObject.SetActive(false);
        hideCd(__instance)=0f;
        showing(__instance)=true;
        hiding(__instance)=false;
        CoopPauseTasks.ShowNow(__instance,()=>delayShow(__instance,hideEvent));
    }
    private static bool Prefix(PausePanel __instance, Action hideEvent)
    {
        if(!CoopSession.Active) return true;
        if(CoopSession.CampOverlay || NetworkSession.Instance is {Editing:true} || CoopPractice.Active && !NetworkSession.Instance!.InBattle) return false;
        if(BlocksOpen) return false;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {MenuPilot:true,Open:true} pilot)
        {
            if(CoopSession.Host && Plugin.Instance.Paused) return true;
            pilot.RequestMenu();
            return false;
        }
        if(NetworkSession.Instance?.Pilot is {DemoPlay:true} demo)
        {
            if(!demo.Open || RoundPresentation.Blocked || CoopSession.Finished) return false;
            // A demo guest has a live Player. Open once on the host acknowledgement,
            // after GuestEffects owns the clock, instead of previewing a running battle.
            if(!CoopSession.Host)
            {
                if(Application.isFocused && !Plugin.Instance.GuestWantsPause) Plugin.Instance.OpenPause();
                return false;
            }
        }
#endif
        // A background window ignores ESC, except in the two-process test, whose windows are not
        // focused and which drives this path explicitly to cover the real chain.
        // A focus check exists to ignore local ESC on a background window; a peer-requested pause is
        // not local input, so it must open regardless of focus in every build. The test-only focus
        // bypass below stays for the two-process frontend test, whose windows are never focused.
        if(!Application.isFocused && !Plugin.Instance.RemotePausePending)
        {
#if THOIFNET_TEST
            if(!FrontendTest.Enabled && !ConsolidationTest.Enabled && !CoopLobbyTest.Enabled && !HeroInteractionTest.CheckingElevator &&
                !(ReviveAuditTest.Enabled && ReviveAuditTest.PauseMenu)) return false;
#else
            return false;
#endif
        }
        // The host must NOT freeze here. Show() can still return early (CantOpenOther, ExistFrame,
        // CanOpenPauseTime, an open sub-panel), and freezing before that left the host paused with
        // no menu; Player.Update returns while timeScale is 0, so ESC could not reopen it either -
        // the reported hang after pressing ESC repeatedly. The host therefore keeps the whole
        // native path and announces the pause from DelayShow, where the panel has really opened.
        if(CoopSession.Host) return true;
        Plugin.Instance.OpenPause();
        // A live local P2 must keep seeing the fight until the host actually pauses.
        if(!HeroDualCombatBridge.DualActive) TryOpenGuest(__instance,hideEvent);
        return false;
    }

    internal static void TryOpenGuest(PausePanel panel,Action? hideEvent)
    {
        if(DynamicPanel.Instance.CantOpenOther > 0f) return;
        DynamicPanel.Instance.CantOpenOther = 0.5f;
        if(DynamicPanel.Instance.ExistFrame) return;
        Open(panel,hideEvent);
    }
}

// The host runs the native path and only tells the session once the panel is actually open. The
// native DelayShow has already frozen the clock and paused audio by then, so this only publishes
// the state to the guest; it can no longer leave a frozen frame with nothing to click.
[HarmonyPatch(typeof(PausePanel),"DelayShow")]
internal static class CoopHostPauseDelayShow
{
    private static void Postfix(PausePanel __instance)
    {
        if(!CoopSession.Active || !CoopSession.Host) return;
        if(!__instance.gameObject.activeInHierarchy || !ContinueOperable(__instance)) return;
#if THOIFNET_TEST
        if(NetworkSession.Instance?.Pilot is {MenuPilot:true,Open:true}) return;
#endif
        // The panel has really opened now. A peer-requested pause is confirmed here and published
        // from that confirmation; the local ESC path publishes through OpenPause exactly as before.
        if(Plugin.Instance.RemotePausePending)
        {
            Plugin.Instance.ConfirmRemotePause();
            return;
        }
        // A menu the host opened because the guest asked for it is already being broadcast by
        // SetPauseFromGuest; echoing here again would double-send and could re-enter the panel.
        if(Plugin.Instance.SuppressPauseBroadcast) return;
        Plugin.Instance.OpenPause();
    }
    // The native continue button is what a paused player has to press to get back into the battle.
    // Shared with Plugin so an already-visible panel and the pending-open timeout judge operability
    // exactly the same way the DelayShow confirmation does.
    internal static bool ContinueOperable(PausePanel panel)
    {
        if(panel.HideDuration) return false;
        if(panel.Page1Btns==null || panel.Page1Btns.Count==0) return false;
        var button=panel.Page1Btns[0];
        if(button==null || !button.gameObject.activeInHierarchy) return false;
        var image=button.Image;
        return image!=null && image.raycastTarget;
    }
}

// Skipping the guard in Show() was not enough: the panel only becomes visible inside DelayShow,
// which dereferences Player.Instance three more times (CanOpenPauseTime, PauseOpen, and the
// BattlePanel it re-shows). The guest had already asked the host for the freeze by then, so the
// exception left a frozen frame with no menu - exactly the reported hang. Both halves of the
// transition are mirrored here with the Player-dependent lines dropped; the pages, buttons and
// fade still come from the native panel.
[HarmonyPatch(typeof(PausePanel),"DelayShow")]
internal static class CoopGuestPauseDelayShow
{
    private static readonly AccessTools.FieldRef<PausePanel,bool> hidden=AccessTools.FieldRefAccess<PausePanel,bool>("m_Hide");
    private static readonly AccessTools.FieldRef<PausePanel,float> hideCd=AccessTools.FieldRefAccess<PausePanel,float>("m_HideCd");
    private static readonly AccessTools.FieldRef<PausePanel,int> cursor=AccessTools.FieldRefAccess<PausePanel,int>("m_CurIndexY");
    private static readonly Action<PausePanel> showPageOne=AccessTools.MethodDelegate<Action<PausePanel>>(AccessTools.Method(typeof(PausePanel),"ShowPageOne"));
    // Native DelayShow calls this before anything else. It resets the practice page and, crucially,
    // disables the Depart button - the stray "放弃" ribbon the guest showed came from this step
    // being skipped, not from a different menu being loaded.
    private static readonly Action<PausePanel> initPracticePage=AccessTools.MethodDelegate<Action<PausePanel>>(AccessTools.Method(typeof(PausePanel),"InitPracticePage"));
    // PROTO A (evaluated, not adopted): replacing this body with the native DelayShow plus a
    // transpiler that drops the two `Player.Instance` reads was tried end to end. The transpiler
    // compiled and the menu opened, but the native DelayShow is NOT self-contained: the give-up
    // button and the X/Egg/page setup live in Show(), which the guest must skip, and the native
    // Update() then dereferences state that Show() would have initialised (ReStartBtn,
    // PracticePageAnim) and threw NullReferenceException once the session returned to the menu.
    // Reusing it would mean reimplementing Show() as well, which is the same amount of hand-written
    // code with more coupling, so the explicit copy below stays. See docs/NATIVE-REUSE-0.5.3.md.
    private static bool Prefix(PausePanel __instance)
    {
        bool unscaled=HeroDualCombatBridge.DualActive;
#if THOIFNET_TEST
        unscaled |= NetworkSession.Instance?.Pilot is {DemoPlay:true,Open:true};
#endif
        if(unscaled)
        {
            // FadeIn(true) covers the canvas, but ShowPageOne plays these separately.
            __instance.Anim.updateMode=AnimatorUpdateMode.UnscaledTime;
            __instance.LeftTopAnim.updateMode=AnimatorUpdateMode.UnscaledTime;
        }
        if(!CoopSession.Active || CoopSession.Host) return true;
        hidden(__instance)=false;
        initPracticePage(__instance);
        __instance.delay=0f;
        var saves=BaseSingleTon<SaveManager>.Instance;
        var hero=CoopSession.HeroInFlow;
        var mode=HoreModeSettings.Instance;
        bool heroActions=false;
        if(CoopSession.InHeroFlow)
        {
            var pair=NetworkSession.Instance!.Pair!;
            heroActions=hero!.Level>=0 || pair.Store.Current!.Open!.Scores[pair.Store.Index(pair.Local)].History.Length>0;
            __instance.Page1Btns[3].Type=mode.从列车进入?1:2;
            __instance.背包按钮.anchoredPosition=__instance.背包按钮勇者模式坐标;
            __instance.背包按钮提示.anchoredPosition=__instance.背包按钮提示勇者模式坐标1;
            __instance.背包按钮提示2.anchoredPosition=__instance.背包按钮提示勇者模式坐标2;
        }
        else
        {
            __instance.Page1Btns[3].Type=BaseMonoSingleTon<GameManager>.Instance.CurTaskId!=1?1:2;
            __instance.背包按钮.anchoredPosition=__instance.背包按钮普通模式坐标;
            __instance.背包按钮提示.anchoredPosition=__instance.背包按钮提示普通模式坐标1;
            __instance.背包按钮提示2.anchoredPosition=__instance.背包按钮提示普通模式坐标2;
        }
        __instance.结束按钮.SetActive(heroActions);
        if(__instance.ReStartTimes)
        {
            int retries=heroActions?hero!.Personal(2).重开次数:0;
            __instance.ReStartTimes.enabled=retries>0;
            if(retries>0) __instance.ReStartTimes.SetSpriteAsync("A数字"+retries);
        }
        __instance.X=1;
        __instance.Egg.Type=saves.CurSave3Data.OpenCap?2:1;
        var settings=saves.SettingData.Current;
        __instance.Brightness.value=settings.Brightness;
        __instance.Sound.value=settings.SoundVolume;
        __instance.BGM.value=settings.BGMVolume;
        hideCd(__instance)=0.4f;
        cursor(__instance)=0;
        __instance.FadeIn(true);
        showPageOne(__instance);
        if(heroActions)
        {
            var bindings=new HeroSaveBindings(saves);
            var player=Player.Data;
            var battle=BaseSingleTon<BattleManager>.Instance;
            bool intermission=battle.IsIntermission;
            hero!.Bind(2);
            battle.IsIntermission=hero.Level<0;
            try {mode.ShowTip();}
            finally {battle.IsIntermission=intermission; bindings.Bind(saves); Player.Data=player;}
        }
        else __instance.TipParent.gameObject.SetActive(false);
        return false;
    }
}

// ShowTip reserves child zero for the encounter and then indexes a fixed
// number of rows for both curses and contracts. Limit only the display list.
[HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.ShowTip))]
internal static class HeroPauseTips
{
    private static bool Prefix()
    {
        if (!CoopSession.HeroHooksActive) return true;
        var panel=PausePanel.m_Instance;
        return panel && panel.TipParent && panel.TipParent.childCount>0;
    }

    private static List<Prop> VisibleCurses(List<Prop> curses)
    {
        if (!CoopSession.HeroHooksActive) return curses;
        var icons=HoreModeSettings.Instance.诅咒次数图片;
        if (curses==null || icons==null || icons.Count==0) return new List<Prop>();
        int slots=PausePanel.Instance.TipParent.childCount-1;
        return curses.Where(p=>p!=null && p.MaxTimes>p.Times).Take(slots).ToList();
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var curses=AccessTools.Field(typeof(PlayerData),nameof(PlayerData.Zuzhou));
        foreach (var instruction in code)
        {
            yield return instruction;
            if (instruction.LoadsField(curses))
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroPauseTips),nameof(VisibleCurses)));
        }
    }
}

// The matching half. DelayHide resumed the clock and then threw on Player.Instance.PauseOpen, so
// FadeOut never ran and the menu stayed on screen over a running battle.
[HarmonyPatch(typeof(PausePanel),"DelayHide")]
internal static class CoopGuestPauseDelayHide
{
    private static readonly AccessTools.FieldRef<PausePanel,bool> hidden=AccessTools.FieldRefAccess<PausePanel,bool>("m_Hide");
    private static bool Prefix(PausePanel __instance)
    {
        if(!CoopSession.Active || CoopSession.Host) return true;
        hidden(__instance)=true;
        DynamicPanel.Instance.EnterCD=0.1f;
        AudioMgr.PlaySound(__instance.HideClip!=EnumAudioClip.None?__instance.HideClip:MonoSingleton<AudioMgr>.Instance.HideClip);
        __instance.PanelFade.HideTaskDelay=__instance.HideTaskDelay;
        __instance.FadeOut(true);
        return false;
    }
}

// Closing the menu must resume the clock, otherwise the battle stays frozen with no visible menu.
[HarmonyPatch(typeof(PausePanel),nameof(PausePanel.Hide))]
internal static class CoopPauseClose
{
    private static void Prefix(PausePanel __instance,out bool __state)=>__state=__instance.HideDuration;
    private static void Postfix(PausePanel __instance,bool __state)
    {
        if(CoopSession.Active && !__state && __instance.HideDuration) Plugin.Instance.ClosePause();
    }
}

[HarmonyPatch(typeof(KeyTip),"SetImage")]
internal static class CoopPauseSettingsTip
{
    private static readonly ConditionalWeakTable<KeyTip,TransImage> hiddenHints=new();

    internal static bool Matches(KeyTip tip)=>tip.transform.parent.name=="按键提示_打开其他设置" &&
        (int)tip.Keyborad==0 && tip.Gamepad==SoraKey.AWest;

    private static bool Prefix(KeyTip __instance,string key)
    {
        var panel=PausePanel.m_Instance;
        // The menu may live beyond the room. Restore only the image we hid
        // when the original KeyTip next asks for its bound controller glyph.
        if(key!="0" && hiddenHints.TryGetValue(__instance,out var hidden))
        {
            hiddenHints.Remove(__instance);
            hidden.enabled=true;
        }
        if(!CoopSession.Active || key!="0" || panel==null ||
            !__instance.transform.IsChildOf(panel.transform)) return true;
        // Pause practice has controller-only hints with no keyboard binding.
        if(!Matches(__instance) && !(CoopPractice.Active && __instance.transform.IsChildOf(panel.PracticePageAnim.transform))) return true;
        var image=__instance.GetComponent<TransImage>();
        if(image.enabled)
        {
            hiddenHints.Add(__instance,image);
            image.enabled=false;
        }
        return false;
    }
}

// The native Update() decides whether the restart button is usable from Boss.Instance.InCombat,
// BattleAfter, ZZZP1 and 恋恋Step. The guest disables the Boss script, so none of those ever turn
// true and the button stays grey with raycastTarget off - the reported "cannot restart" on the
// guest, while the host could. Both peers have the same restart right, so the button is forced
// live for the whole co-op battle; the click itself is intercepted below and never runs the
// single-player retry.
[HarmonyPatch(typeof(PausePanel),"Update")]
internal static class CoopPauseRestartButton
{
#if THOIFNET_TEST
    private static void Prefix(PausePanel __instance)
    {
        // PracticeMode refreshes the paper asynchronously after InitPracticePage hid it.
        if(NetworkSession.Instance?.Pilot is {DemoPlay:true,Open:true} &&
            __instance.PracticePageAnim && __instance.PracticePageAnim.gameObject.activeSelf)
            __instance.PracticePageAnim.gameObject.SetActive(false);
    }
#endif
    private static void Postfix(PausePanel __instance)
    {
        if(!CoopSession.Active || NetworkSession.Instance==null || !NetworkSession.Instance.InBattle) return;
        if(!__instance.gameObject.activeInHierarchy) return;
        if(CoopPractice.Active)
        {
            __instance.背包.SetActive(__instance.m_PageIndex==1);
            __instance.Depart.raycastTarget=CoopSession.Host && __instance.m_PageIndex==1;
            __instance.Depart.color=__instance.Depart.raycastTarget?Color.white:__instance.Grey;
        }
        else if(__instance.Depart!=null && __instance.Depart.raycastTarget)
        {
            __instance.Depart.raycastTarget=false;
            __instance.Depart.color=__instance.Grey;
        }
        // ReStartBtn is an inspector reference and is null on a panel that was never fully built
        // (for example the shared prefab after the session returned to the main menu). Update runs
        // on every instance, so an unguarded access threw a NullReferenceException there.
        if(__instance.ReStartBtn==null) return;
        if(CoopSession.HeroInFlow is HeroRun run)
        {
            bool available=run.Camp.Phase==CampPhase.Fighting && run.Endgame.CanRetry(run);
            __instance.ReStartBtn.raycastTarget=available;
            __instance.ReStartBtn.color=available?Color.white:__instance.Grey;
            __instance.ReStartTimes.color=available?Color.white:new Color32(191,191,191,255);
            return;
        }
        if(!__instance.ReStartBtn.raycastTarget) __instance.ReStartBtn.raycastTarget=true;
        if(__instance.ReStartBtn.color!=Color.white) __instance.ReStartBtn.color=Color.white;
    }
}

// Restarting in co-op means "reload the current encounter for both peers", never the original
// single-player retry (which would run BattleAfter/ReStart and desync the session).
[HarmonyPatch(typeof(PausePanel),nameof(PausePanel.ReStartBattle))]
internal static class CoopPauseRestart
{
    private static bool Prefix(PausePanel __instance)
    {
        if(!CoopSession.Active) return true;
        var session=NetworkSession.Instance;
        if(session==null) return false;
        if(CoopSession.HeroInFlow is HeroRun run && (run.Camp.Phase!=CampPhase.Fighting || !run.Endgame.CanRetry(run))) return false;
        Plugin.Log.LogInfo("COOPPAUSE restart requested");
        __instance.Hide();
        Plugin.Instance.ClosePause();
        session.RequestRestart();
        return false;
    }
}

[HarmonyPatch(typeof(PausePanel),"BackToMainOrIntermission")]
internal static class CoopPauseExit
{
    private static bool Prefix(PausePanel __instance)
    {
        if(!CoopSession.Active) return true;
        if(__instance.m_PageIndex!=1 || UIMgr.NeedReturn(__instance.gameObject)) return false;
        if(CoopSession.Mode==CoopMode.BossBattle && CoopSession.Hero is {Suspended:true})
        {
            NetworkSession.Instance!.RequestCampReturn();
            return false;
        }
        if(__instance.Page1Btns[3].Type==2 && CoopSession.HeroInFlow is HeroRun run)
        {
            __instance.Hide();
            Plugin.Instance.ClosePause();
            run.Endgame.Abandon(run);
        }
        else Plugin.Instance.ConfirmLeaveRoom();
        return false;
    }
}

[HarmonyPatch(typeof(EFollow2),"Update")]
internal static class CoopEnergyHudLifetime
{
    // Native EFollow2.Update dereferences Player.Instance.Energy on its first line. Leaving the room
    // makes CoopSession.Active false while the HUD object can still be alive for a frame, so the
    // lifecycle condition below let the native body run with a destroyed/null singleton and threw
    // after "returned to main menu". A local Player is required for the native body to be valid;
    // with one present the existing role/lifecycle decision is unchanged.
    private static bool Prefix()=>Player.Instance!=null && (!CoopSession.Active || ((CoopSession.Host || CoopSession.Movement) && !CoopSession.Starting));
}

[HarmonyPatch(typeof(Thing),nameof(Thing.OnSpawn))]
internal static class ReplicatedThingSpawn
{
    private static void Postfix(Thing __instance)
    {
        if(CoopSession.Active && CoopSession.Host && ActorContexts.Current!=null) ActorContexts.Bind(__instance.gameObject,ActorContexts.Current);
        NetworkSession.Instance?.World.Spawned(__instance.gameObject);
    }
}
[HarmonyPatch]
internal static class HeroGuestEnemyStart
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in GameTypes.All(typeof(Boss).Assembly))
        {
            if (!typeof(Boss).IsAssignableFrom(type) && !typeof(BossPerformanceBase).IsAssignableFrom(type) &&
                !typeof(Patrol).IsAssignableFrom(type)) continue;
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                if (!method.IsStatic && method.GetMethodBody() != null &&
                    method.Name is "Awake" or "OnEnable" or "Start" or "Update" or "FixedUpdate" or
                        "LateUpdate" or "BossEnter" or "ReopenBattleBeforePerformance")
                    yield return method;
        }
    }

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(MonoBehaviour __instance, MethodBase __originalMethod)
    {
        if (!ClientSceneLogic.NativeEnemy(__instance)) return true;
        if (__originalMethod.Name is "Awake" or "OnEnable" or "Start")
        {
            __instance.enabled = false;
            UnityEngine.Object.Destroy(__instance.gameObject);
        }
        return false;
    }
}

[HarmonyPatch(typeof(Patrol),"Start")]
internal static class ReplicatedHazardSpawn
{
    private static void Prefix(Patrol __instance)
    {
        // The blue Reimu giant orb is already detached (New), but native NewMoon.Update
        // still turns off TransformFollow on its first moving frame.
        if(CoopSession.Active && CoopSession.Host && __instance is NewMoon moon && moon.New && !moon.TryGetComponent<TransformFollow>(out _)) moon.gameObject.AddComponent<TransformFollow>().Enable=false;
    }
    private static void Postfix(Patrol __instance)=>NetworkSession.Instance?.World.Spawned(__instance.gameObject);
}
[HarmonyPatch(typeof(Patrol),"OnDestroy")]
internal static class ReplicatedHazardDestroy
{
    private static void Prefix(Patrol __instance,List<DG.Tweening.Tween> ___Tweens)
    {
        if(CoopSession.Active && CoopSession.Host)
        {
            // A stage change can call Patrol.Die after OnDisable already cleared the tweens.
            if(___Tweens.Count!=0) __instance.ClearTasks();
            // Both moon types start an untracked DOMove when they hit the ground.
            if(__instance is NewMoon or BigMoon)
                DG.Tweening.ShortcutExtensions.DOKill(__instance.transform);
        }
        NetworkSession.Instance?.World.Recycled(__instance.gameObject);
    }
}
[HarmonyPatch(typeof(SummonSkillBase),"OnDestroy")]
internal static class SummonAnimationCleanup
{
    private static void Prefix(SummonSkillBase __instance)
    {
        // A stage change can skip Clear. OnDestroy cancels Tasks but leaves
        // PointOhterLogic's delayed animations targeting the destroyed skill.
        if(CoopSession.Active && CoopSession.Host)
            foreach(var task in __instance.DelayTask) TimeManager.Timer.DeleteTimeTask(task);
    }
}
[HarmonyPatch(typeof(Boss),"Start")]
internal static class ReplicatedBossSpawn
{
    private static void Postfix(Boss __instance)=>NetworkSession.Instance?.World.Spawned(__instance.gameObject);
}

[HarmonyPatch(typeof(CameraFollow),"Start")]
internal static class ClientCameraStart
{
    private static bool Prefix()=>!CoopSession.Active || CoopSession.Host || CoopSession.Movement;
}

// Camera poses already include the host's shake; native resets must not overwrite them.
[HarmonyPatch]
internal static class ClientCameraShake
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(CameraShakeMgr),"Update");
        yield return AccessTools.Method(typeof(CameraShakeMgr),"FixedUpdate");
    }
    private static bool Prefix()=>!CoopSession.Active || CoopSession.Host || CoopSession.Movement;
}

// The scene procedure clears target registration before the old moon objects unload.
[HarmonyPatch(typeof(NewMoon),nameof(NewMoon.Update))]
internal static class CoopMoonTransition
{
    private static bool Prefix()=>!CoopSession.Active || !CoopSession.Starting;
}
