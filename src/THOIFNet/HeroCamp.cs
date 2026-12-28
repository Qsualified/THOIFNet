using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using System.Threading.Tasks;
using DG.Tweening;
using HarmonyLib;
using LiteNetLib.Utils;
using Rabi;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.InputSystem;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace THOIFNet;

[HarmonyPatch]
internal static class HeroMenuEntry
{
    private static bool enteringSolo;

    internal static void StartSolo(MainMenuPanel menu)
    {
        CoopLobbyPage.Hide(true);
        enteringSolo=true;
        try {menu.StartHeroMode();}
        finally {enteringSolo=false;}
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MainMenuPanel),nameof(MainMenuPanel.StartHeroMode))]
    private static bool OpenLobby(MainMenuPanel __instance)
    {
        if(enteringSolo) return true;
        Plugin.Instance.OpenHeroLobby(__instance);
        return false;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(MainMenuPanel),nameof(MainMenuPanel.InitButtonEvent))]
    private static void InitializeMenu(MainMenuPanel __instance, List<SoraButton> ___SettingBtnList)
    {
        var last=___SettingBtnList[7];
        var enter=last.EnterAction;
        last.EnterAction=mode=>{
            enter(mode);
            if(__instance.m_Step==5) __instance.m_CurIndex_Y=__instance.m_CurBtnListY.IndexOf(last);
        };
    }
}

[HarmonyPatch]
internal static class HeroMenuVisibility
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(MainMenuPanel),nameof(MainMenuPanel.Step0_1));
        yield return AccessTools.Method(typeof(MainMenuPanel),nameof(MainMenuPanel.Step2_1));
        yield return AccessTools.Method(typeof(MainMenuPanel),nameof(MainMenuPanel.Step3_1));
    }

    // Load the book while the mode buttons open. Reaching the main menu
    // alone no longer brings the full scrapbook into memory.
    private static void Postfix(MainMenuPanel __instance)=>CoopLobbyPage.Prewarm(__instance);

    private static bool ShowHeroButton() => true;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var unlock=AccessTools.Method(typeof(DataMgr),nameof(DataMgr.UnlockHeroMode));
        var show=AccessTools.Method(typeof(HeroMenuVisibility),nameof(ShowHeroButton));
        int checks=0;
        foreach(var instruction in instructions)
        {
            // Visibility and list selection use the same condition. The later
            // check in Step0_1 still gates the original story tutorial.
            if(instruction.Calls(unlock) && ++checks<=4) instruction.operand=show;
            yield return instruction;
        }
    }
}

// Join the native scene load after both operations have started, before native battle entry.
[HarmonyPatch(typeof(SceneManager),nameof(SceneManager.ChangeSceneAsync))]
internal static class HeroBattleSceneResources
{
    private static void Postfix(string scenePath,ref Task __result)
    {
        if(CoopSession.HeroInFlow is not {Leaving:false} run) return;
        if(run.Level>=0 && run.Camp.Phase==CampPhase.Loading && scenePath==ToolFun.Get1K2K4KPath(DataMgr.AssetPathDic[run.Row.sceneId]))
            __result=Task.WhenAll(__result,run.Camp.BattleResources);
        else if(run.Level==-1 && scenePath==ToolFun.Get1K2K4KPath(HeroCampPreload.ScenePath))
            __result=FinishCampLoad(__result,run,NetworkSession.Instance?.TakeCampPreload());
    }

    private static async Task FinishCampLoad(Task scene,HeroRun run,HeroCampPreload? preload)
    {
        using(preload)
            await Task.WhenAll(scene,CombatTips.LoadCampPlayerVisuals(DataMgr.AssetPathDic[run.Row.playerId]),
                CoopSession.Host?WarmCampEncyclopedia():Task.CompletedTask);
    }

    // Tool035 refreshes the encyclopedia when the first NPC hint appears. The native
    // singleton would otherwise wait for its prefab while Player.Free is running.
    private static async Task WarmCampEncyclopedia()
    {
        if(TuJianTongJiPanel.m_Instance) return;
        var kind=PanelEnum.图鉴统计界面;
        var prefabPath=HeroCampPreload.EncyclopediaPath;
        var asset=await BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<GameObject>(prefabPath);
        if(TuJianTongJiPanel.m_Instance) return;
        var parent=UIMgr.Instance.获取挂载点和资源路径(kind).Parent;
        var panel=UnityEngine.Object.Instantiate(asset.Result,parent).GetComponent<TuJianTongJiPanel>();
        TuJianTongJiPanel.m_Instance=panel;
        panel.Init();
        panel.gameObject.SetActive(false);
        BaseMonoSingleTon<GameManager>.Instance.PanelStateDic[kind]=true;
    }
}

// One lobby countdown owns the player prefab, the host's encyclopedia prefab and
// A999's bundle dependencies. The native scene and UI loaders still own entry.
internal sealed class HeroCampPreload : IDisposable
{
    internal static string ScenePath=>BaseSingleTon<ConfigManager>.Instance.cfgScene[EnumScene.A999].path;
    internal static string EncyclopediaPath=>UIMgr.Instance.获取挂载点和资源路径(PanelEnum.图鉴统计界面).Path;
    private readonly List<AsyncOperationHandle> assets=new();
    private readonly IEnumerator<object?> pending;

    internal HeroCampPreload(bool host)
    {
        pending=Preload(host);
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A08")!=null)
            Plugin.Log.LogInfo($"A08 preload started prefabs={(host?2:1)}");
#endif
    }

    internal void Tick()=>pending.MoveNext();

    private IEnumerator<object?> Preload(bool host)
    {
        // Starting an async prefab request can synchronously open all its local
        // bundles. Ask the same provider for those dependencies in small batches.
        var player=DataMgr.AssetPathDic[BaseSingleTon<ConfigManager>.Instance.cfgLevel[-1].playerId];
        var paths=host?new[]{player,EncyclopediaPath,ScenePath}:new[]{player,ScenePath};
        var bundles=new HashSet<IResourceLocation>();
        var start=Time.realtimeSinceStartupAsDouble;
        foreach(var path in paths)
        {
            var key=ChangeScenePrucedure.GetPath(path);
            var locations=Addressables.LoadResourceLocationsAsync(key);
            assets.Add(locations);
            while(!locations.IsDone) yield return null;
            if(locations.Status!=AsyncOperationStatus.Succeeded)
            {
                Plugin.Log.LogWarning($"Camp preload could not resolve {key}: {locations.OperationException}");
                continue;
            }
            foreach(var location in locations.Result)
            // Start the largest local bundle just after the visible countdown
            // tick instead of blocking the following tick with it.
            foreach(var dependency in location.Dependencies.OrderByDescending(item=>
                item.Data is AssetBundleRequestOptions options?options.BundleSize:0))
            {
                if(!bundles.Add(dependency)) continue;
                assets.Add(Addressables.ResourceManager.ProvideResource<IAssetBundleResource>(dependency));
                if(Time.realtimeSinceStartupAsDouble-start<.004) continue;
                yield return null;
                start=Time.realtimeSinceStartupAsDouble;
            }
            if(path!=ScenePath)
            {
                assets.Add(Addressables.LoadAssetAsync<GameObject>(key));
                yield return null;
                start=Time.realtimeSinceStartupAsDouble;
            }
        }
    }

    public void Dispose()
    {
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A08")!=null)
            Plugin.Log.LogInfo($"A08 preload released assets={assets.Count} ready={assets.Count(asset=>asset.IsDone)}");
#endif
        pending.Dispose();
        foreach(var asset in assets) Addressables.Release(asset);
        assets.Clear();
    }
}

internal enum CampAction : byte { Wait, Cancel, Bag, CloseBag, CompassInvite, CompassCancel }
internal enum CampPhase : byte { Free, Selecting, Departing, Loading, Fighting, Rewards, Retrying, Terminal, Compass }

internal sealed partial class HeroCamp
{
    internal CampPhase Phase { get; private set; }
    internal void AbortDeparture()
    {
        // No terminal settlement exists. Stop local departure while LeaveRoom tears down both peers.
        if (Phase==CampPhase.Departing) Phase=CampPhase.Free;
    }
    internal uint Visit { get; private set; }
    internal uint Cycle { get; private set; }
    internal int Waiting { get; private set; }
    internal int Bags { get; private set; }
    internal int[] Selection { get; private set; } = Array.Empty<int>();
    internal NewPanelBase? GuestSelection { get; private set; }
    private float nextSelectionUpdate;
    private static readonly AccessTools.FieldRef<CameraFollow,Vector4> airWallBounds =
        AccessTools.FieldRefAccess<CameraFollow,Vector4>("m_AirWallPos");
    internal static Vector4 Walls => airWallBounds(CameraFollow.Instance);
    // IntermissionManager preloads only P1. Apply its flight and jump rules
    // to each additional camp player without replaying the scene preload.
    internal static readonly Action<Player, Vector3> ConfigurePlayerOnSpawn =
        AccessTools.MethodDelegate<Action<Player, Vector3>>(
            AccessTools.Method(typeof(IntermissionManager), "ConfigurePlayerOnSpawn"));
    private bool submitting;
    private bool cancelSent;
    private GameObject? cancelTip;
    private UnityEngine.UI.Text? cancelTipLabel;
    internal bool CancelTipVisible => cancelTip && cancelTip!.activeInHierarchy;
    internal void SetEndingPhase(CampPhase phase)
    {
        CloseIntro();
        Phase=phase;
        if(CoopSession.Host) Publish();
    }
    internal void ShowRewards() { CloseIntro(); Phase=CampPhase.Rewards; Publish(); }
    internal bool IntroSeen { get; private set; }
    internal GameObject? EncounterWarning;
    private GameObject? intro;
    private uint? introEpoch;
    internal Task BattleResources {get;private set;}=Task.CompletedTask;
    private InteractableObject? elevator;
    private int guestTarget=-1, guestTip=-1, presentedTip=-1;
    private TransText? guestBagKeyboard,guestBagGamepad;
    private Color guestBagKeyboardColor,guestBagGamepadColor;
    internal int GuestOutline { get; private set; } = -1;
    internal bool GuestBagHint { get; private set; }
    internal int[] GuestProps = Array.Empty<int>();
    internal bool Committing => submitting && Phase==CampPhase.Selecting;
    internal bool GuestNearLift=>guestTarget==4003;
    internal bool Selecting => Phase == CampPhase.Selecting && !submitting;
    // The 5202 opening releases the players before the boss appears. Walking
    // into the native trigger starts the light and dialogue sequence.
    internal bool Blocks(int actor) => Phase != CampPhase.Fighting &&
        !(Phase==CampPhase.Loading && CoopSession.RequireHeroFlow().Level==5202 && !CoopSession.Starting) &&
        (Phase != CampPhase.Free || CompassPending || ((Waiting | Bags | CoopSession.RequireHeroFlow().Trade.BusyMask) & (1 << (actor-1))) != 0);

    internal bool RestoreDispatched;
    private (int State,float Time,Vector3 Position) liftPose;

    internal void StashLift()
    {
        if (!CoopSession.Host) return;
        var lift = UnityEngine.Object.FindFirstObjectByType<HeroModePerformance>();
        var state = lift.m_Anim.GetCurrentAnimatorStateInfo(0);
        liftPose = (state.fullPathHash,state.normalizedTime,lift.transform.position);
    }

    internal void RestoreCamp(HeroRun run)
    {
        run.Scene++;
        run.CampEntered = false;
        run.CampWork = Task.CompletedTask;
        RestoreDispatched = false;
        elevator = null;
        ResumeCamp();
        IntroSeen = true;
        HeroModePerformance.P = HeroModePerformance.Performance = false;
        if (CoopSession.Host) BaseSingleTon<IntermissionManager>.Instance.NeedRandomNPCPatch = false;
    }

    internal void ResumeCamp()
    {
        Phase = CampPhase.Free;
        Waiting = Bags = 0;
        guestTarget = guestTip = presentedTip = GuestOutline = -1;
    }

    internal void PlaceRestoredPlayers()
    {
        var lift = UnityEngine.Object.FindFirstObjectByType<HeroModePerformance>();
        lift.transform.position = liftPose.Position;
        lift.m_Anim.Play(liftPose.State,0,liftPose.Time);
        lift.m_Anim.Update(0);
        var npc = CampCompass.Find()!;
        var floor = ActorContexts.Primary!.Player.transform.position.y;
        foreach (var actor in ActorContexts.Actors)
        using (actor.Enter())
        {
            var position = npc.transform.position;
            position.x += actor.Id == 1 ? -1f : .6f;
            position.y = floor;
            ConfigurePlayerOnSpawn(actor.Player, position);
            Player.PlayerCantOprate = 0;
            Player.Instance.Free();
            actor.Ready = true;
        }
        CoopCamera.SnapCamp();
        UIMgr.Instance.SceneMask.gameObject.SetActive(false);
        DynamicPanel.Instance.ShowNPCTip = true;
    }

    internal void NewVisit()
    {
        HeroDualCombatBridge.Reset();
        var run=CoopSession.RequireHeroFlow();
        run.FirstGrants.Reset();
        run.PairBoundary.Reset();
        run.BattleFacts[0]=run.BattleFacts[1]=null;
        // A last-frame team down must not trigger a retry in the next battle.
        run.Endgame.TeamDown=false;
        ResetCompass();
        run.Trade.NewVisit();
        run.Rewards.Close();
        Visit++; Cycle=1; Waiting=Bags=0; Selection=Array.Empty<int>(); Phase=CampPhase.Free; IntroSeen=false;
        submitting=cancelSent=false; elevator=null; guestTarget=guestTip=-1;
    }

    internal static InteractableObject? Target(CoopActor actor,int id=0,bool tradeOnly=false)
    {
        if(!actor.CanSample) return null;
        var position=actor.Player.transform.position;
        float best=float.PositiveInfinity;
        InteractableObject? selected=null;
        foreach(var npc in BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict.Values)
        {
            // NPCRemove can leave a destroyed entry until the next preload.
            // The native getter refreshes its cached child when Parent is replaced.
            if(!npc || !npc.isActiveAndEnabled || npc.CanInteractInMove && npc.Moving) continue;
            var parent=npc.ParentTransform;
            if(!parent || !parent.gameObject.activeInHierarchy) continue;
            if(!CampCompass.IsLocal(npc) && !npc.HaveLogicParams) continue;
            if(tradeOnly)
            {
                int row=HeroTrade.NpcId(npc);
                if(!HeroTrade.Supported(row) || id!=0 && id!=row) continue;
            }
            var delta=npc.transform.position-position;
            float distance=Mathf.Abs(delta.x);
            if(distance>npc.InteractableRangeRadius || distance>=best || Mathf.Abs(delta.y)>20f) continue;
            selected=npc;
            best=distance;
        }
        return selected;
    }

    internal bool FreeToInteract(HeroRun run,int actor)
    {
        var modal=DynamicPanel.Instance;
        bool hostTrading=actor==2 && CoopSession.Host && run.Trade.LocalPage!=TradePage.None;
        return run.CampEntered && run.Level==-1 && !run.Leaving && !CoopSession.Starting &&
            !Blocks(actor) && !Plugin.Instance.Paused && Time.timeScale!=0 &&
            !PausePanel.Instance.gameObject.activeInHierarchy && !modal.ExistTeaching &&
            (hostTrading || !DialoguePanel.Instance.gameObject.activeInHierarchy && !modal.ExistFrame && !modal.ExistTC);
    }

    private bool CanCancelWait(HeroRun run) =>
        run is {CampEntered:true,Level:-1,Leaving:false} && !CoopSession.Starting && Phase==CampPhase.Free &&
        !cancelSent && (Waiting & (CoopSession.Host?1:2))!=0 && run.Trade.LocalPage==TradePage.None &&
        !Plugin.Instance.Paused && Time.timeScale!=0 &&
        !PausePanel.Instance.gameObject.activeInHierarchy && !DialoguePanel.Instance.gameObject.activeInHierarchy &&
        !DynamicPanel.Instance.ExistFrame && !DynamicPanel.Instance.ExistTC && !DynamicPanel.Instance.ExistTeaching;

    internal bool CancelWait(HeroRun run)
    {
        if(!CanCancelWait(run)) return false;
        cancelSent=!CoopSession.Host;
        Local(CompassPending ? CampAction.CompassCancel : CampAction.Cancel);
        HideCancelTip();
        return true;
    }

    private void HideCancelTip()
    {
        if(cancelTip) cancelTip!.SetActive(false);
    }

    internal void PresentCancelTip(HeroRun run)
    {
        if(!CanCancelWait(run))
        {
            HideCancelTip();
            return;
        }
        var panel=DynamicPanel.Instance;
        if(!cancelTip)
        {
            Font font=panel.NpcTip.font;
            string text=CoopText.Get("compass.withdraw");
            if(!font || !text.All(font.HasCharacter)) return;

            // Clone the native layout, glyph and underline beside NPCTip.
            var source=panel.NPCTip.transform;
            cancelTip=new GameObject("HeroElevatorCancelTip",typeof(RectTransform));
            cancelTip.SetActive(false);
            var root=(RectTransform)cancelTip.transform;
            root.SetParent(source.parent,false);
            root.anchorMin=Vector2.zero;
            root.anchorMax=Vector2.one;
            root.offsetMin=root.offsetMax=Vector2.zero;
            var bar=new GameObject("Background",typeof(RectTransform),typeof(UnityEngine.UI.Image));
            var background=bar.GetComponent<UnityEngine.UI.Image>();
            background.color=Color.black;
            background.raycastTarget=false;
            var strip=background.rectTransform;
            strip.SetParent(root,false);
            strip.anchorMin=Vector2.zero;
            strip.anchorMax=Vector2.right;
            strip.offsetMin=Vector2.zero;
            strip.offsetMax=new Vector2(0,115);
            var clone=UnityEngine.Object.Instantiate(source.gameObject,root,false);
            clone.SetActive(true);
            // Use the settled native appearance even when the source was cloned during a fade.
            UnityEngine.Object.DestroyImmediate(clone.GetComponent<Animator>());
            var marker=clone.GetComponentInChildren<Tool035>(true);
            marker.Tip.SetActive(false);
            UnityEngine.Object.DestroyImmediate(marker);
            var key=clone.GetComponent<KeyTip>();
            key.Keyborad=SoraKey.AEsc;
            key.Gamepad=SoraKey.AEast;
            var label=NativeLobbyPage.PlainText(clone.GetComponentInChildren<TransText>(true),text,font);
            cancelTipLabel=label;
            label.color=Color.white;
            clone.GetComponent<AdjustTipPos>().TargetText=label;
            clone.GetComponentInChildren<AutoAdjustSize>(true).TargetText=label;
            foreach(var graphic in clone.GetComponentsInChildren<UnityEngine.UI.Graphic>(true))
            {
                graphic.raycastTarget=false;
                var color=graphic.color;
                color.a=1;
                graphic.color=color;
            }
        }
        panel.NPCTip.SetActive(false);
        cancelTipLabel!.text=CompassPending
            ? CoopText.Get("compass.withdraw") : CoopText.Get("lobby.unready");
        cancelTip!.SetActive(true);
    }

    private bool PresentGuestHints(HeroRun run)
    {
        bool free=Phase==CampPhase.Free && FreeToInteract(run,2) && !run.FixedView.CampCameraLocked &&
            run.Trade.LocalPage==TradePage.None;
        int tip=free?guestTip:-1;
        if(free && guestBagKeyboard==null)
        {
            var bag=UIMgr.Instance.OpenBagTip;
            var input=bag.GetComponent<InputTipTool>();
            guestBagKeyboard=input.KeyBoard[0].GetComponent<TransText>();
            guestBagKeyboardColor=guestBagKeyboard.color;
            guestBagGamepad=input.Gamepad.SelectMany(go=>go.GetComponentsInChildren<TransText>(true)).Single();
            guestBagGamepadColor=guestBagGamepad.color;
        }
        GuestBagHint=free;
        GuestOutline=free?guestTarget:-1;
        var panel=DynamicPanel.Instance;
        if(tip>=0)
        {
            panel.NPCTip.SetActive(true);
            if(tip!=presentedTip || !panel.NpcTipGo.activeSelf || panel.NpcTip.transId!=tip)
            {
                if(guestTarget==CampCompass.Id) CampCompass.ShowHint();
                else panel.ShowNpcTip(tip);
            }
        }
        else if(presentedTip>=0)
        {
            panel.HideNpcTip();
            panel.NPCTip.SetActive(false);
        }
        presentedTip=tip;
        return free;
    }

    internal void PresentGuestBagText()
    {
        // The native animation can leave either device's label fully transparent on the guest.
        if(GuestBagHint) (InputMgr.IsKeyboard?guestBagKeyboard:guestBagGamepad)!.color=Color.white;
    }

    internal void HideHints()
    {
        ResetCompass();
        if(cancelTip)
        {
            HideCancelTip();
            UnityEngine.Object.Destroy(cancelTip);
            cancelTip=null;
            cancelTipLabel=null;
        }
        guestTarget=guestTip=presentedTip=GuestOutline=-1;
        GuestBagHint=false;
        if(guestBagKeyboard) guestBagKeyboard!.color=guestBagKeyboardColor;
        if(guestBagGamepad) guestBagGamepad!.color=guestBagGamepadColor;
        guestBagKeyboard=guestBagGamepad=null;
        if(CoopSession.Host)
        {
            var manager=BaseSingleTon<IntermissionManager>.Instance;
            manager._selectedObjId=-1;
            foreach(var npc in manager._interactableObjectDict.Values)
                if(npc) npc.HideOutLine();
        }
        DynamicPanel.Instance.HideNpcTip();
        DynamicPanel.Instance.NPCTip.SetActive(false);
        UIMgr.Instance.OpenBagTip.SetActive(false);
    }
    internal void Local(CampAction action)
    {
        if(NetworkSession.Instance is not { Connected:true } room || Plugin.Instance.LeavingRoom ||
            CoopSession.HeroInFlow is not { Leaving:false } run || run.Camp!=this) return;
        if(action==CampAction.CompassInvite) { RequestCompass(room); return; }
        if(action==CampAction.CompassCancel) { ReplyToCompass(room,CompassReply.Withdrawn); return; }
        if (action is CampAction.Bag or CampAction.CloseBag)
        {
            run.Trade.Request(action==CampAction.Bag?TradeOp.Bag:TradeOp.Close);
            return;
        }
        if (room.Host) Act(1, action);
        else room.Send(Message.CampAction,w=>{w.Put(room.Epoch);w.Put(Visit);w.Put(Cycle);w.Put((byte)action);});
    }
    internal void Act(int actor, CampAction action)
    {
        if (Plugin.Instance.LeavingRoom || NetworkSession.Instance is not { Connected:true, RemoteReady:true } ||
            Phase!=CampPhase.Free || CompassPending || CoopSession.Starting ||
            CoopSession.HeroInFlow is not { CampEntered:true, Leaving:false } run || run.Camp!=this ||
            !ActorContexts.HasPlayerPair || !ActorContexts.Actors[1].Ready) return;
        int bit=1<<(actor-1);
        var owner=ActorContexts.Actors[actor-1];
        if (owner.Dead) return;
        if (action is CampAction.Bag or CampAction.CloseBag) return;
        int before=Waiting|Bags;
        switch(action)
        {
            case CampAction.Wait:
                if (((Bags | run.Trade.BusyMask) & bit)!=0 || !Near(owner)) return;
                Waiting|=bit; break;
            case CampAction.Cancel: Waiting &= ~bit; break;
        }
        if (((before ^ (Waiting|Bags)) & bit)!=0)
            using(owner.Enter()) Player.StateDic[((Waiting|Bags)&bit)!=0 ? State.Static : State.Normal].OnEnter();
        if (Waiting==3) OpenSelection();
        Publish();
    }
    private void OpenSelection()
    {
        var modal=DynamicPanel.Instance;
        if (modal.ExistTC || modal.ExistTeaching || modal.ExistFrame) return;
        var page=CoopSession.RequireHeroFlow().Shared.Out.Count==0 ? (NewPanelBase)LevelSelected.Instance : RoomSelected.Instance;
        if (page.gameObject.activeInHierarchy || page.NeedReturn()) return;
        Phase=CampPhase.Selecting;
        HideCancelTip();
        using (ActorContexts.Actors[0].Enter()) page.Show();
        if (page.gameObject.activeInHierarchy)
        {
            HeroSelectionView.Capture(selectionBuffer);
            Selection=selectionBuffer.ToArray();
        }
        else Phase=CampPhase.Free;
    }
    internal bool Near(CoopActor actor)
    {
        if (!actor.CanSample) return false;
        if (!elevator) elevator=UnityEngine.Object.FindObjectsByType<InteractableObject>(FindObjectsSortMode.None)
            .FirstOrDefault(n=>(int)n.enumInteractableObject==4003);
        if (!elevator) return false;
        var delta=actor.Player.transform.position-elevator!.transform.position;
        return Mathf.Abs(delta.x)<=elevator.InteractableRangeRadius && Mathf.Abs(delta.y)<=20;
    }
    internal void CancelSelection()
    {
        if (!Selecting) return;
        CoopSession.RequireHeroFlow().Trade.NewVisit();
        Cycle++; Phase=CampPhase.Free; Waiting=0; Selection=Array.Empty<int>();
        foreach (var actor in ActorContexts.Actors)
            if (actor.CanSample) using(actor.Enter()) Player.StateDic[State.Normal].OnEnter();
        Publish();
    }
    internal void SetBag(int actor,bool opened)
    {
        int bit=1<<(actor-1);
        int before=Bags, waiting=Waiting;
        if (opened)
        {
            Waiting&=~bit;Bags|=bit;
            if(actor==(CoopSession.Host?1:2)) HideCancelTip();
        }
        else Bags&=~bit;
        if(Bags!=before || Waiting!=waiting) Publish();
    }
    internal void Publish()
    {
        var room=NetworkSession.Instance!;
        bool targetVisible=Phase==CampPhase.Free && !Blocks(2);
        room.Send(Message.CampState,w=>{
            w.Put(room.Epoch);w.Put(Visit);w.Put(Cycle);w.Put((byte)Phase);
            w.Put((byte)Waiting);w.Put((byte)Bags);w.Put(targetVisible?guestTarget:-1);w.Put(targetVisible?guestTip:-1);
            w.Put(CoopSession.RequireHeroFlow().Shared.重开次数);w.PutArray(Selection);w.PutArray(GuestProps);
        });
    }
    private readonly System.Collections.Generic.List<int> selectionBuffer=new();
    internal void Tick(NetworkSession room)
    {
        var run=CoopSession.RequireHeroFlow();
        if (HeroDualCombatBridge.DualActive) HeroDualCombatBridge.Tick(room,run);
        // ActorMethodPatch blocks TryAddBuff while down. Keep the one-shot
        // grant pending until this round's local player can actually take it.
        if (pendingBuffEpoch==room.Epoch && Phase==CampPhase.Fighting && room.Connected &&
            !run.Leaving && !Plugin.Instance.LeavingRoom && HeroDualCombatBridge.GuestLocalCombatActive &&
            ActorContexts.Primary is {Id:2, Ready:true, CanSample:true, Dead:false} local && local.Player==Player.Instance)
        {
            pendingBuffEpoch=null;
            if (pendingBuffRow==run.Personal(2).CurData3)
            {
                var entries=HoreModeSettings.Instance.Data3s;
                if (pendingBuffRow>=0 && pendingBuffRow<entries.Count && entries[pendingBuffRow].EventPrefab)
                {
                    var effect=entries[pendingBuffRow].EventPrefab.GetComponentInChildren<BattleEvent1>(true);
                    if (effect) HeroEncounterBuff.Apply(effect,local);
                }
            }
        }
        if (Phase==CampPhase.Rewards) run.Rewards.Present(room);
        if (!room.Host) run.Trade.FinishGuestFade();
        bool guestFree=!room.Host && PresentGuestHints(run);
        if(!room.Host && introEpoch==room.Epoch && CombatTips.HeroPrefab(run.BossPath) is GameObject prefab)
        {
            introEpoch=null;
            var boss=prefab.GetComponent<Boss>();
            intro=UnityEngine.Object.Instantiate(boss.StartSpine,UIMgr.Instance.transform);
            intro.GetComponent<RectTransform>().anchoredPosition=boss.StartSpinePos;
            UnityEngine.Object.Destroy(intro,3f);
            IntroSeen=true;
            Plugin.Log.LogInfo("HERO guest opening "+intro.name);
        }
        if (room.Host && Phase==CampPhase.Loading && Boss.Instance && Boss.Instance.StartSpine && !IntroSeen)
        {
            var title=UIMgr.Instance.transform.Find(Boss.Instance.StartSpine.name+"(Clone)");
            if (title)
            {
                IntroSeen=true;
                room.Send(Message.HeroIntro,w=>w.Put(room.Epoch));
                Plugin.Log.LogInfo("HERO native opening "+title.name);
            }
        }
        if (room.Host && (Phase==CampPhase.Retrying || Phase==CampPhase.Loading && (IntroSeen || run.Level==5202 && Boss.Instance && Boss.Instance.InCombat)) && room.RemoteReady && !CoopSession.Starting &&
            ActorContexts.Actors.Count == HeroDualLifeState.ExpectedHostActorCount(HeroDualCombatBridge.DualActive, run.Level) &&
            ActorContexts.Actors[ActorContexts.Actors.Count - 1].Ready &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy &&
            (!HeroDualCombatBridge.DualActive || HeroDualCombatBridge.GuestInitReady) &&
            Boss.Instance && CoopSession.NativeBattleControlsOpen)
        {
            if (Phase==CampPhase.Loading) run.Endgame.Snapshot();
            run.Personal(2).重开次数=run.Shared.重开次数;
            Phase=CampPhase.Fighting;
            HeroDualCombatSync.SendArenaWalls(room);
            GameInput.RefreshMovement();
            Plugin.Log.LogInfo($"HERO battle ready level={run.Level} owners={string.Join(",",ActorContexts.Actors.Select(a=>a.Data.QUniID1))}");
            Publish();
        }
        if (room.Host && Phase==CampPhase.Terminal) run.Endgame.Settle(run);
        if (Phase==CampPhase.Terminal) {run.Endgame.HoldClock();return;}
        if (room.Host && Phase==CampPhase.Fighting && run.Endgame.TeamDown)
            run.Endgame.ResolveDown(run);
        if (!run.CampEntered || run.Level!=-1 || CoopSession.Starting) return;
        if (!room.Host) HeroDualCamp.Tick(room, run);
        TickCompass(room,run);
        if (room.Host && room.RemoteReady && ActorContexts.HasPlayerPair && Phase==CampPhase.Free)
        {
            if(ActorContexts.Actors[1].Ready) run.Trade.SyncGuestInventory();
            if (Waiting==3)
            {
                OpenSelection();
                if (Selecting) { Publish(); return; }
            }
            var actor=ActorContexts.Actors[1];
            InteractableObject? selected=null;
            if(actor.Ready && FreeToInteract(run,2) && BaseSingleTon<BattleManager>.Instance.IsIntermission &&
                (DynamicPanel.Instance.ShowNPCTip || run.Trade.LocalPage!=TradePage.None) && CameraFollow.Instance && !CameraFollow.Instance.Performance)
            {
                using(actor.Enter())
                if(HeroTrade.CanApproach(actor))
                        selected=Target(actor);
            }
            int target=selected ? (CampCompass.IsLocal(selected!)?CampCompass.Id:HeroTrade.NpcId(selected!)) : -1;
            int tip=selected ? selected!.GetInteractTipId() : -1;
            if(selected && HeroTrade.Supported(target) && target!=(int)selected!.enumInteractableObject)
                tip=BaseSingleTon<ConfigManager>.Instance.cfgInteractableObject[target].interactTip;
            if (guestTarget!=target || guestTip!=tip)
            {
                guestTarget=target; guestTip=tip; Publish();
            }
        }
        if (room.Host && Selecting && Time.unscaledTime>=nextSelectionUpdate)
        {
            nextSelectionUpdate=Time.unscaledTime+.08f;
            HeroSelectionView.Capture(selectionBuffer);
            if (!selectionBuffer.SequenceEqual(Selection)) {Selection=selectionBuffer.ToArray(); Publish();}
        }
        if(!CompassPending)
        {
            if(Phase==CampPhase.Free) run.Trade.TickInteraction(room);
            run.Trade.OfferDeferredMerge();
            run.Trade.TickPrompt();
        }
        if (!Application.isFocused || Phase!=CampPhase.Free) return;
        if (!room.Host && guestFree && GuestOutline==CampCompass.Id && HeroTrade.InteractPressed)
        {
            Local(CampAction.CompassInvite);
            return;
        }
        if (run.Trade.Input(room)) return;
        // Keep physical Escape available if it is no longer bound to a native action.
        if (InputMgr.m_Focus && Keyboard.current?.escapeKey.wasPressedThisFrame==true && CancelWait(run)) return;
        if (!room.Host && guestFree && HeroTrade.InteractPressed && GuestNearLift) Local(CampAction.Wait);
    }
    private uint lastTipEpoch;
    private uint? pendingBuffEpoch, lastBuffEpoch;
    private int pendingBuffRow;
    internal void CloseSelection(bool leaving=false)
    {
        if(GuestSelection)
        {
            GuestSelection!.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(GuestSelection.gameObject);
        }
        GuestSelection=null;
        if(leaving)
        {
            var level=LevelSelected.Instance;
            var room=RoomSelected.Instance;
            level.Queue=room.Queue=false;
            room.扳手Trans.DOKill();
            foreach(var page in new NewPanelBase[]{level,room})
            {
                HeroTrade.ClosePage(page);
                page.HideDuration=page.CantOprate=false;
                var group=page.GetComponent<CanvasGroup>();
                group.alpha=0;
                group.interactable=true;
            }
            Selection=Array.Empty<int>();
        }
    }
    internal void CloseIntro()
    {
        if (intro && !CoopSession.Host) UnityEngine.Object.Destroy(intro);
        // The native three-second timer is scaled and can be paused by
        // defeat or rewards. The warning lives under the persistent UI.
        if (EncounterWarning) UnityEngine.Object.Destroy(EncounterWarning);
        EncounterWarning=null;
        pendingBuffEpoch=null;
        intro=null;introEpoch=null;
    }
    internal bool BeginSubmission()
    {
        if (!CoopSession.Host || !Selecting) return false;
        submitting=true; return true;
    }
    internal void Commit()
    {
        var run=CoopSession.RequireHeroFlow();
        if (!NetworkSession.Instance!.CaptureHero(run,run.Shared.CurDataIndex)) return;
        Phase=CampPhase.Departing;
        Plugin.Log.LogInfo($"HERO departure committed visit={Visit} cycle={Cycle} task={run.Shared.CurTaskID} levelAward={run.Shared.CurDataIndex}");
        Publish();
    }
    internal void StartBattleScene(HeroRun run, RowCfgLevel row)
    {
        var room=NetworkSession.Instance!;
        // RoomSelected can dispatch the scene synchronously, before its postfix commits.
        // Commit changes the phase, so the postfix cannot commit this departure twice.
        if (run.Shared.Out.Count > 0 && Committing) Commit();
        if (Phase!=CampPhase.Departing) throw new InvalidOperationException("战斗场景缺少已提交的电梯出发");
        if (!run.FirstGrants.NoteSceneTransition(row.id))
        {
            Plugin.Log.LogInfo($"HERO first-battle scene transition deferred pending grants level={row.id} epoch={room.Epoch}");
            return;
        }
        ConfirmBattleScene(run,row);
    }

    internal void ConfirmBattleScene(HeroRun run, RowCfgLevel row)
    {
        var room=NetworkSession.Instance!;
        if (Phase!=CampPhase.Departing || !run.FirstGrants.CanAssembleCombatActor)
            throw new InvalidOperationException("首战发放尚未完成或出发已失效");
        var guest=run.Personal(2);
        guest.CurTaskID=run.Shared.CurTaskID;
        guest.CurDataIndex=run.Shared.CurDataIndex;
        guest.CurData3=run.Shared.CurData3;
        guest.CurLevel=run.Shared.CurLevel;
        uint epoch=room.Epoch+1;
        room.Send(Message.HeroScene,w=>{w.Put(room.Epoch);w.Put(epoch);w.Put(row.id);w.Put(run.Shared.CurTaskID);});
        room.FlushLatencySensitive();
        run.Scene++; run.Level=row.id; run.CampEntered=false; Phase=CampPhase.Loading; IntroSeen=false; CoopSession.Starting=true;
        HideHints();
        HeroRun.StopTracking(); room.ResetScene(epoch);
        HeroDualCombatBridge.Begin(room,run);
        BattleResources=Task.WhenAll(EquipmentVisuals.LoadHeroAuxiliaries(),CombatTips.LoadHeroDeclarations(row,run.BossPath));
    }
    internal static void Receive(NetworkSession room,Message type,NetDataReader r)
    {
        var run=CoopSession.HeroInFlow;
        uint epoch=r.GetUInt();
        if (epoch!=room.Epoch || run==null || run.Leaving) {r.SkipBytes(r.AvailableBytes);return;}
        var camp=run.Camp;
        if(type==Message.HeroEncounterTip && !room.Host)
        {
            Protocol.Require(r,5);
            int row=r.GetInt();
            byte grant=r.GetByte();
            if (run.Level<0 || !room.Connected || Plugin.Instance.LeavingRoom ||
                camp.Phase is not (CampPhase.Loading or CampPhase.Retrying or CampPhase.Fighting)) return;
            var settings=HoreModeSettings.Instance;
            if(grant>1 || row<0 || row>=settings.Data3s.Count) throw new InvalidDataException("未知勇者危险遭遇");
            if(grant==1)
            {
                if(camp.lastBuffEpoch==epoch) return;
                camp.lastBuffEpoch=camp.pendingBuffEpoch=epoch;
                camp.pendingBuffRow=row;
                return;
            }
            if(HeroDualCombatBridge.DualActive && run.Personal(2).CurData3!=row)
                throw new InvalidDataException("勇者遭遇与战斗初始化不匹配");
            if(camp.lastTipEpoch==epoch) return;
            camp.lastTipEpoch=epoch;
            run.Shared.CurData3=run.Personal(2).CurData3=row;
            if(!settings.EventTip || !UIMgr.Instance) return;
            camp.EncounterWarning=UnityEngine.Object.Instantiate(settings.EventTip,UIMgr.Instance.transform);
            UnityEngine.Object.Destroy(camp.EncounterWarning,3f);
            return;
        }
        if (type==Message.HeroIntro && !room.Host)
        {
            if (camp.Phase!=CampPhase.Loading || camp.IntroSeen) return;
            camp.introEpoch=epoch;
            return;
        }
        if (type==Message.HeroScene && !room.Host)
        {
            uint next=r.GetUInt(); int level=r.GetInt(), task=r.GetInt();
            var cfg=BaseSingleTon<ConfigManager>.Instance;
            if (level==-1 && next==epoch+1 && camp.Phase==CampPhase.Rewards)
            {
                if (HeroDualCombatBridge.DualActive)
                {
                    CoopSession.Starting = true;
                    run.Rewards.Close();
                    HeroDualCombatBridge.StopGuestPlayer();
                    room.ResetScene(next);
                    run.Shared.CurTaskID = task;
                    HeroDualCombatBridge.AfterGuestCleanup(room, run, () =>
                    {
                        run.Bind(1);
                        BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure", true, cfg.cfgLevel[-1]);
                    });
                    return;
                }
                run.Rewards.Close(); run.Bind(1);
                room.ResetScene(next);
                run.Shared.CurTaskID=task;
                BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,cfg.cfgLevel[-1]);
                return;
            }
            if (next!=epoch+1 || camp.Phase!=CampPhase.Departing || !cfg.cfgTask[task].levels.Contains(level))
                throw new InvalidDataException("勇者战斗目标不匹配");
            bool localCamp = HeroDualCamp.Guest != null;
            if (localCamp)
            {
                HeroDualCamp.Suspend();
                HeroDualCombatBridge.StopGuestPlayer();
            }
            run.Level=level; run.Scene++; run.CampEntered=false; camp.Phase=CampPhase.Loading; camp.IntroSeen=false;
            camp.HideHints();
            run.Shared.CurData3=run.Personal(2).CurData3=-1;
            run.Shared.CurTaskID=task; CoopSession.Starting=true; room.ResetScene(next);
            camp.BattleResources=Task.WhenAll(EquipmentVisuals.LoadHeroAuxiliaries(),CombatTips.LoadHeroDeclarations(run.Row,run.BossPath));
            var gm=BaseMonoSingleTon<GameManager>.Instance;
            gm.CurTaskId=task; gm.CurLevelIndex=gm.CurTaskLevels.IndexOf(level);
            void EnterBattle() => BaseSingleTon<FsmManager>.Instance.ChangeState<ChangeScenePrucedure>("GamePrucedure",true,cfg.cfgLevel[level]);
            if (localCamp) HeroDualCombatBridge.AfterGuestCleanup(room, run, EnterBattle);
            else EnterBattle();
            return;
        }
        uint visit=r.GetUInt(), cycle=r.GetUInt();
        if(type is Message.CompassInvite or Message.CompassAnswer)
        {
            camp.ReadCompass(room,type,r,visit,cycle);
            return;
        }
        if (type==Message.CampAction && room.Host)
        {
            var action=(CampAction)r.GetByte();
            if (action>CampAction.CloseBag) throw new InvalidDataException("未知营地操作");
            if (visit==camp.Visit && cycle==camp.Cycle) camp.Act(2,action);
#if THOIFNET_TEST
            else if (HeroCampTest.Enabled) HeroCampTest.StaleReceived++;
#endif
            return;
        }
        if (type!=Message.CampState || room.Host) throw new InvalidDataException("营地消息方向错误");
        Protocol.Require(r,17);
        var phase=(CampPhase)r.GetByte(); int waiting=r.GetByte(), bags=r.GetByte();
        var (target,tip)=Protocol.ReadCampTarget(r);
        int retries=r.GetInt();
        int words=r.GetUShort();
        if(words>256) throw new InvalidDataException("营地选房状态过长");
        Protocol.Require(r,words*4+2);
        var selection=new int[words];
        for(int i=0;i<words;i++) selection[i]=r.GetInt();
        int count=r.GetUShort();
        if (count*4!=r.AvailableBytes) throw new InvalidDataException("营地装备列表长度错误");
        var props=new int[count];
        for(int i=0;i<count;i++)
        {
            props[i]=r.GetInt();
            if (!DataMgr.PropsDic.ContainsKey(props[i])) throw new InvalidDataException("未知 HUD 道具");
        }
        if (phase>CampPhase.Compass || waiting>3 || bags>3 || (bags&waiting)!=0)
            throw new InvalidDataException("营地状态错误");
        if (visit<camp.Visit || visit==camp.Visit && cycle<camp.Cycle) return;
        if (phase is CampPhase.Rewards or CampPhase.Terminal) camp.CloseIntro();
        if(phase==CampPhase.Retrying && run.Level==5202 && run.Shared.重开次数==0 && retries==-1)
            run.Endgame.ShowHotelNotice();
        run.Shared.重开次数=retries; run.Personal(2).重开次数=retries;
        bool propsChanged=!camp.GuestProps.SequenceEqual(props);
        camp.GuestProps=props;
        if (phase==CampPhase.Fighting)
        {
            run.Endgame.CloseRetry();
            if(camp.Phase!=CampPhase.Fighting) GameInput.RefreshMovement();
            if(propsChanged) CoopHud.HeroPropsReady(props);
        }
        if(camp.Visit!=visit || camp.Cycle!=cycle)
        {
            camp.ResetCompass();
            run.Trade.NewVisit();
        }
        if(phase!=CampPhase.Free || (waiting&2)==0)
        {
            camp.cancelSent=false;
            camp.HideCancelTip();
        }
        camp.Visit=visit; camp.Cycle=cycle; camp.Phase=phase; camp.Waiting=waiting; camp.Bags=bags;
        camp.guestTarget=target; camp.guestTip=tip;
        if(phase==CampPhase.Selecting)
        {
            if(selection.Length==0 || selection[0] is not (1 or 2)) throw new InvalidDataException("未知的营地选房面板");
            if(camp.GuestSelection==null || !selection.SequenceEqual(camp.Selection))
            {
                if(camp.GuestSelection==null || (camp.GuestSelection is LevelSelected)!=(selection[0]==1))
                {
                    camp.CloseSelection();
                    camp.Selection=Array.Empty<int>();
                    camp.GuestSelection=HeroSelectionView.Create(selection[0]);
                }
                HeroSelectionView.Apply(camp.GuestSelection,selection,camp.Selection);
            }
        }
        // The host's native Hide tween continues into departure or cancellation.
        else if(phase is not (CampPhase.Free or CampPhase.Departing)) camp.CloseSelection();
        camp.Selection=selection;
    }
}

[HarmonyPatch(typeof(IntermissionManager),"OnPlayerPositionChanged")]
internal static class HeroHostCampTarget
{
    private static bool Prefix() => !CoopSession.HeroHooksActive ||
        CoopSession.Host && !CoopSession.RequireHeroFlow().Leaving && ActorContexts.Primary is CoopActor first && Player.Instance==first.Player;
}

[HarmonyPatch(typeof(ActionManager),nameof(ActionManager.TryExecuteAction))]
internal static class HeroSharedReisenNotice
{
    private static void Prefix(ActionManager __instance,int __0)
    {
        if(__0==660601 && !__instance.Playing && CoopSession.Host && CoopSession.HeroInFlow is {Level:-1} run)
            run.Personal(2).看过通关铃仙的弹窗=true;
    }
}

[HarmonyPatch]
internal static class HeroCampPageTasks
{
    private static void Postfix(NewPanelBase __instance)
    {
        // The first return after a win or a defeat opens this panel from
        // the intro sequence, without going through a merchant interaction.
        if (__instance is ShopOut { Next: true, Queue: true } && CoopSession.Host &&
            CoopSession.HeroInFlow is { Level: -1, CampEntered: true, Leaving: false } run)
            run.Trade.AdoptIntroShop();
    }

    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(ShopOut),nameof(ShopOut.ShowInterval));
        yield return AccessTools.DeclaredMethod(typeof(ShopInner),nameof(ShopInner.ShowInterval));
        yield return AccessTools.DeclaredMethod(typeof(LevelSelected),nameof(LevelSelected.ShowInterval));
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach(var instruction in code)
        {
            yield return instruction;
            if(instruction.opcode==OpCodes.Newobj && instruction.operand is System.Reflection.ConstructorInfo constructor &&
                constructor.DeclaringType==typeof(Action<int>))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(HeroCampPageTasks),nameof(Guard)));
            }
        }
    }

    private static Action<int> Guard(Action<int> callback,NewPanelBase page)
    {
        var run=CoopSession.HeroInFlow;
        if(run==null) return callback;
        var scene=run.Scene;
        var cycle=run.Camp.Cycle;
        return frame=>{
            if(CoopSession.HeroInFlow==run && !run.Leaving && run.Scene==scene && run.Camp.Cycle==cycle &&
                run.Camp.Phase!=CampPhase.Terminal && page && page.gameObject.activeInHierarchy)
                callback(frame);
        };
    }
}

[HarmonyPatch]
internal static class HeroGuestCampTips
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(DynamicPanel),"Update");
        yield return AccessTools.DeclaredMethod(typeof(UIMgr),"Update");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,System.Reflection.MethodBase original)
    {
        bool bag=original.DeclaringType==typeof(UIMgr);
        var field=bag?AccessTools.Field(typeof(UIMgr),nameof(UIMgr.OpenBagTip)):
            AccessTools.Field(typeof(DynamicPanel),nameof(DynamicPanel.NPCTip));
        var setActive=AccessTools.Method(typeof(GameObject),nameof(GameObject.SetActive));
        var replacement=AccessTools.Method(typeof(HeroGuestCampTips),bag?nameof(SetBagTip):nameof(SetNpcTip));
        bool tip=false;
        int calls=0;
        foreach(var instruction in code)
        {
            if(instruction.LoadsField(field)) tip=true;
            if(tip && instruction.Calls(setActive))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=replacement;
                tip=false;
                calls++;
            }
            yield return instruction;
        }
        if(calls!=(bag?2:1)) throw new InvalidOperationException($"Unexpected camp tip calls in {original.DeclaringType}.{original.Name}: {calls}");
    }

    private static void SetBagTip(GameObject tip,bool visible) =>
        tip.SetActive(!CoopSession.Host && CoopSession.HeroInFlow is HeroRun run ? run.Camp.GuestBagHint : visible);

    private static void SetNpcTip(GameObject tip,bool visible)
    {
        tip.SetActive(CoopSession.HeroInFlow is HeroRun run
            ? !run.Camp.CancelTipVisible && (CoopSession.Host?visible || run.Camp.HostCompassHint:
                run.Camp.GuestOutline>=0 && DynamicPanel.Instance.NpcTipGo.activeSelf)
            : visible);
    }
}

[HarmonyPatch(typeof(InputMgr),"Event",new[]{typeof(UnityEngine.InputSystem.InputAction.CallbackContext)})]
internal static class HeroOwnerInput
{
    private static bool Prefix(UnityEngine.InputSystem.InputAction.CallbackContext __0)
    {
        if (!__0.performed) return true;
        var name=__0.action.name;
        if (InputMgr.m_Focus && HeroConfirmation.HandleInput(name)) return false;
        var run=CoopSession.HeroInFlow;
        if (run==null) return true;
        if (name is "South" or "East" or "Mouse0" or "Mouse1" && InputMgr.m_Focus && run.Trade.AdvanceGreeting()) return false;
        if (name is "Start" or "East" && InputMgr.m_Focus && run.Trade.CancelQuestion()) return false;
        if(run.Trade.LocalPage==TradePage.OuterBag && name is "Start" or "East" && InputMgr.m_Focus &&
            !DynamicPanel.Instance.ExistFrame && !DynamicPanel.Instance.ExistTC)
        {
            FuKaDaoJuPanel.Instance.ClosePanel();
            return false;
        }
        // Player.Update reads Startt to open pause. Intercept before Event sets it
        // or invokes the native StartD/EastD callbacks.
        if (InputMgr.m_Focus && (__0.control is UnityEngine.InputSystem.Controls.KeyControl {keyCode:Key.Escape} ||
            name=="East" && __0.control.device is Gamepad) && run.Camp.CancelWait(run)) return false;
        if (run is {CampEntered:true,Level:-1} && name=="Select")
        {
            // Consume the rebound bag action before Player.OpenBag freezes the actor.
            // Leave Select available to the native cutscenes outside free camp.
            if (run.Camp.Phase!=CampPhase.Free) return true;
            if (InputMgr.m_Focus)
            {
                if(Plugin.Instance.Paused) PausePanel.Instance.OpenFukaDaoJuPage(0);
                else run.Trade.ToggleBag();
            }
            return false;
        }
        if (run.Trade.LocalPage is TradePage.Bag or TradePage.Merge && name is "Start" or "East" or "Mouse1" &&
            InputMgr.m_Focus && !DynamicPanel.Instance.ExistFrame && !DynamicPanel.Instance.ExistTC && !DynamicPanel.Instance.ExistTeaching)
        {
            run.Trade.Request(run.Trade.LocalPage==TradePage.Merge && name!="Start"?TradeOp.Back:TradeOp.Close);
            return false;
        }
        if (InputMgr.m_Focus && run.Trade.LocalPage==TradePage.Inner && name is "LB" or "RB")
        {
            ShopInner.Instance.OpenMerge();
            return false;
        }
        if (InputMgr.m_Focus && run.Trade.LocalPage==TradePage.Merge && name is "South" or "West" or "North")
        {
            var merge=SpellCardMerge.Instance;
            if (!merge.NeedReturn1())
            {
                if (name=="South") merge.Comfirm();
                else if (merge.CurTool) merge.Click(merge.CurTool.gameObject);
            }
            return false;
        }
        if (!run.Camp.Blocks(CoopSession.Host?1:2)) return true;
        return !(name.StartsWith("Player",StringComparison.Ordinal) || name is "Jump" or "Sprint" or "ShootKeyboard" or "ShootGamepad" or "ReleaseSkill" or "ChangeSkill");
    }
}

[HarmonyPatch(typeof(InteractableObject),"OnEnable")]
internal static class HeroCampObjectEnabled
{
    private static void Postfix(InteractableObject __instance)
    {
        if (CoopSession.Host && CoopSession.HeroInFlow?.Level==-1)
            NetworkSession.Instance?.World.Spawned(__instance.gameObject);
    }
}

// Native elevator events move and layer only the ambient player.
[HarmonyPatch(typeof(HeroModePerformance),"LateUpdate")]
internal static class HeroLiftPassengers
{
    private static bool Prefix()=>CoopSession.Host || !CoopSession.HeroHooksActive;
    private static void Postfix()
    {
        if(!CoopSession.Host || CoopSession.HeroInFlow is not {Level:-1, Leaving:false} || CoopSession.Starting ||
            !ActorContexts.HasPlayerPair) return;
        var first=ActorContexts.Actors[0].Player;
        var second=ActorContexts.Actors[1];
        if(!HeroModePerformance.Performance && second.Ready) return;
        second.Player.transform.position=first.transform.position+Vector3.left*.6f;
        if(!Player.Spine || !Player.Spine.Anim || !Player.Spine.Anim.TryGetComponent<Renderer>(out var front)) return;
        using(second.Enter())
            if(Player.Spine && Player.Spine.Anim && Player.Spine.Anim.TryGetComponent<Renderer>(out var back))
                back.sortingOrder=front.sortingOrder;
    }
}

[HarmonyPatch(typeof(HeroModePerformance),nameof(HeroModePerformance.离场演出结束))]
internal static class HeroLiftAnimationEnd
{
    private static bool Prefix() => CoopSession.HeroInFlow is not HeroRun run ||
        CoopSession.Host && !Plugin.Instance.LeavingRoom && !run.Leaving && run.Camp.Phase==CampPhase.Departing;
}

[HarmonyPatch(typeof(InteractableObject),nameof(InteractableObject.HaveLogicParams),MethodType.Getter)]
internal static class CampServiceAvailability
{
    private static void Postfix(InteractableObject __instance,ref bool __result)
    {
        if(!__result || !CoopSession.Host || CoopSession.HeroInFlow is not {CampEntered:true,Level:-1} run) return;
        int id=HeroTrade.NpcId(__instance);
        if(!HeroTrade.Supported(id)) return;
        var d=run.Personal(ActorContexts.Current?.Id??1);
        __result=id switch {
            3010=>d.EatTimes>0,
            >=3020 and <=3022=>d.PropTimes>0,
            >=3030 and <=3032=>d.CoinTimes>0,
            >=3040 and <=3042=>d.SpinTimes>0 && d.当前转盘次数<SpinPanel.Instance.Cost.Count,
            >=3050 and <=3052=>d.ExchangeTimes>0,
            >=3060 and <=3062=>d.SellTimes>0,
            >=3070 and <=3072=>d.XJTimes>0,
            >=3080 and <=3082=>d.WDTimes>0,
            >=3090 and <=3092=>d.YHTimes存>0 || d.YHTimes取>0,
            >=3100 and <=3102=>HeroTrade.CanSellHp(d),
            >=3110 and <=3112=>d.契约次数>0,
            4000=>d.壁挂零食箱次数>0,
            4010=>d.上锁的箱子次数>0,
            4020=>d.投币的箱子次数>0,
            4030=>d.抽奖的箱子次数>0,
            _=>true
        };
    }
}

[HarmonyPatch(typeof(InteractableObject),nameof(InteractableObject.OnInteract))]
internal static class HeroCampInteraction
{
    private static bool Prefix(InteractableObject __instance)
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        if (CoopSession.Host && (int)__instance.enumInteractableObject==4003)
            run.Camp.Act(ActorContexts.Current?.Id??1,CampAction.Wait);
        else if (CoopSession.Host && ActorContexts.Current?.Id!=2 && HeroTrade.Supported(HeroTrade.NpcId(__instance)))
            run.Trade.Request(TradeOp.Open,HeroTrade.NpcId(__instance));
        return false;
    }
}

[HarmonyPatch(typeof(NewPanelBase),nameof(NewPanelBase.Show))]
internal static class HeroCampPage
{
    private static bool Prefix(NewPanelBase __instance)
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        if (__instance is AwardPanel1 && (HeroTrade.Delivering || run.Rewards.DrawingBonus)) return false;
        if (!run.CampEntered) return true;
        if (__instance is LevelSelected || __instance is RoomSelected) return CoopSession.Host && run.Camp.Selecting;
        return __instance is not EquipPanel;
    }
}
[HarmonyPatch(typeof(FuKaDaoJuPanel),nameof(FuKaDaoJuPanel.Show))]
internal static class HeroPersonalBag
{
    private static bool Prefix()
    {
        if (CoopSession.HeroInFlow is not HeroRun run || !run.CampEntered) return true;
        return run.Trade.Rendering && run.Trade.LocalPage==TradePage.OuterBag;
    }
}

[HarmonyPatch(typeof(PausePanel),nameof(PausePanel.OpenFukaDaoJuPage))]
internal static class HeroPauseBag
{
    private static bool Prefix(PausePanel __instance)
    {
        if(CoopSession.HeroInFlow is not {Level:-1,CampEntered:true} run) return true;
        if(__instance.m_PageIndex==1 && !UIMgr.NeedReturn(__instance.gameObject) &&
            !CoopLobbyPage.NativeModalOpen && run.Camp.Phase==CampPhase.Free && run.Trade.LocalPage==TradePage.None)
            run.Trade.Request(TradeOp.Bag);
        return false;
    }
}
[HarmonyPatch(typeof(NewPanelBase),nameof(NewPanelBase.Hide))]
internal static class HeroSelectionClosed
{
    private static void Postfix(NewPanelBase __instance)
    {
        if (CoopSession.Host && CoopSession.HeroInFlow is {Leaving:false} run && __instance.HideDuration &&
            (__instance is LevelSelected || __instance is RoomSelected)) run.Camp.CancelSelection();
    }
}
[HarmonyPatch(typeof(LevelSelected),nameof(LevelSelected.BBB))]
internal static class HeroFirstDepart
{
    private static bool Prefix()
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return true;
        if (!run.Camp.BeginSubmission()) return false;
        var second=ActorContexts.Actors[1];
        using(second.Enter())
        {
            second.Data.CurLevelIndex=run.Shared.CurLevelIndex; second.Data.Continue=false;
            // The native initializer samples the shared route even for a fresh personal slot.
            // Let the host's following native call consume that draw once for the actual world.
            var random=UnityEngine.Random.state;
            try { DataMgr.InitHeroMode(second.Data.CurLevelIndex); }
            finally { UnityEngine.Random.state=random; }
        }
        return true;
    }
}
[HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
internal static class HeroTargetSelected
{
    private static void Postfix()
    {
        if (CoopSession.HeroInFlow is not HeroRun run) return;
        // Reimu is picked directly from the difficulty, outside the six random slots.
        // Commit the challenge row before the pair snapshot, without raising the run difficulty.
        if (HeroBaseRoute.AllChallenge && run.Shared.CurTaskID==10006)
        {
            var challenge=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[14];
            run.Shared.CurDataIndex=challenge.id;
            run.Shared.CurTaskID=challenge.taskID;
        }
        if (run.Camp.Committing) run.Camp.Commit();
    }
}
[HarmonyPatch(typeof(RoomSelected),nameof(RoomSelected.出发))]
internal static class HeroRoomDepart
{
    private static bool Prefix() => !CoopSession.InHeroFlow || CoopSession.RequireHeroFlow().Camp.BeginSubmission();
    private static void Postfix()
    {
        if (CoopSession.HeroInFlow is HeroRun run && run.Camp.Committing) run.Camp.Commit();
    }
}

// AAA performs one shared scene change, then applies grants and writes a snapshot.
// Reuse the game's actual personal tail for P2, including effects and unique item references.
[HarmonyPatch(typeof(LevelSelected),nameof(LevelSelected.AAA),new Type[]{})]
internal static class HeroFirstGrants
{
    private static bool personal;
    private static bool Prefix(out HeroRun? __state)
    {
        __state=null;
        if (!CoopSession.HeroHooksActive) return true;
        if (!CoopSession.Host || Plugin.Instance.LeavingRoom) return false;
        var run=CoopSession.RequireHeroFlow();
        if (run.Leaving) return false;
        if (!personal) __state=run;
        if (!personal && run.Shared.Out.Count==0 && NetworkSession.Instance is NetworkSession room)
            run.FirstGrants.BeginFirstBattle(room.Epoch);
        return true;
    }
    private static void ClampPostGrantLevel(PlayerData d)
    {
        int clamped=HeroFirstGrantBarrier.ClampHeroLevel(d.HeroLevel,d.勇者模式等级上限,d.勇者模式等级上限1);
        if (d.HeroLevel!=clamped) d.HeroLevel=clamped;
        d.CurLevelSave1=d.HeroLevel;
    }
    private static void Next() { if (!personal) DataMgr.RealNextLevel(); }
    private static void Hide(LevelSelected panel) { if (!personal) panel.Hide(); }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach (var c in code)
        {
            if (c.Calls(AccessTools.Method(typeof(DataMgr),nameof(DataMgr.RealNextLevel))))
                c.operand=AccessTools.Method(typeof(HeroFirstGrants),nameof(Next));
            else if (c.Calls(AccessTools.Method(typeof(NewPanelBase),nameof(NewPanelBase.Hide))))
            { c.opcode=OpCodes.Call; c.operand=AccessTools.Method(typeof(HeroFirstGrants),nameof(Hide)); }
            yield return c;
        }
    }
    private static void Postfix(LevelSelected __instance, HeroRun? __state)
    {
        if (__state is not HeroRun run || CoopSession.HeroInFlow!=run || run.Leaving || Plugin.Instance.LeavingRoom) return;
        ClampPostGrantLevel(run.Shared);
        run.FirstGrants.CompleteHostGrant();
        var second=ActorContexts.Actors[1];
        using(second.Enter())
        {
            second.Data.CurHots=run.Shared.CurHots.ToList();
            personal=true;
            try {__instance.AAA();} finally {personal=false;}
            ClampPostGrantLevel(second.Data);
            second.Data.CurTaskID=run.Shared.CurTaskID;
            second.Data.CurDataIndex=run.Shared.CurDataIndex;
            second.Data.CurData3=run.Shared.CurData3;
            second.Data.CurLevel=run.Shared.CurLevel;
        }
        bool readyAfterDefer=run.FirstGrants.CompleteGuestGrant();
        if (readyAfterDefer && run.FirstGrants.DeferredBattleLevel is int level)
            run.Camp.ConfirmBattleScene(run,BaseSingleTon<ConfigManager>.Instance.cfgLevel[level]);
        Plugin.Log.LogInfo($"HERO first grants task={run.Shared.CurTaskID} snapshot Q={run.Shared.QUniID1}/{second.Data.QUniID1} deferredReady={readyAfterDefer}");
    }

    // Harmony protects the original AAA and the entire postfix. Only the outer call owns teardown.
    private static Exception? Finalizer(Exception? __exception, HeroRun? __state)
    {
        if (__exception!=null && __state is HeroRun run)
        {
            run.FirstGrants.Reset();
            run.Camp.AbortDeparture();
            CoopSession.Starting=false;
            if (!Plugin.Instance.LeavingRoom && !run.Leaving) Plugin.Instance.LeaveRoom();
        }
        return __exception;
    }
}
