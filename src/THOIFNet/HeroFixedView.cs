using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using System.Linq;
using HarmonyLib;
using DG.Tweening;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Present the native scene action without dispatching its dialogue, tutorial or reward callbacks on P2.
internal sealed class HeroFixedView
{
    internal bool CampCameraLocked=true, HudVisible, BossHudVisible;
    internal short LiftOrder=11;
    internal float ParticleRate=1;
    internal readonly System.Collections.Generic.Dictionary<Image,string> DialogueAssets=new();
    private readonly Dictionary<string,AsyncOperationHandle<GameObject>> prefabs=new();
    private readonly Dictionary<string,AsyncOperationHandle<Sprite>> sprites=new();
    private byte sceneFade;
    private bool defeatVisible,sceneVisible,selectionVisible;
    private uint viewRevision,layoutRevision,motionSequence;
    private float refreshMotionAt;
    private int initialMotion;
    private uint receivedRevision;
    private readonly Queue<byte[]> pendingLayouts=new();
    private int pendingLayoutBytes;
    private uint? receivedEpoch;
    private uint publishedEpoch;
    private NetworkSession? publishedRoom;
    private readonly HeroDialogueView.Layout dialogueLayout=new();
    private readonly NetDataWriter dialogueChanges=new();
    private GameObject? publishedBalloon;
    private int publishedSpeaker;
    private bool publishedSpeaking;
    private TC? publishedTutorial;
    private AsyncOperationHandle loadingLayout;
    private uint? lastMotion;
    private (uint View,HeroViewMotion Sample)? pendingMotion;
    private (float Scale,float Background,float TutorialAlpha,float DialogueAlpha,float SelectionAlpha) fromUi,toUi;
    private float uiStarted;
    private bool animatingUi;
    internal bool SceneFading=>sceneFade!=0;
    private float next;
    private NetDataWriter state=new(), previous=new();
    private readonly List<TC> tutorials=new();
    private DialoguePanel? dialogue;
    private readonly GuestViewTemplates templates=new(12);
    private readonly Dictionary<PanelEnum,AsyncOperationHandle<GameObject>> nativePanels=new();
    private GameObject? frame, caption, tutorialVideo;
    private TC? tutorial;
    private Transform? tutorialBody;
    private Image? tutorialBackground;
    private bool ownsMask;
    private HeroVictoryChildren? victoryChildren;
    private byte victoryTitle;
    private bool victoriesResolved;
    private static readonly string[] victories={"决着","完美决着"};
    internal const float SampleInterval=.065f;
    private static readonly AccessTools.FieldRef<TC,int> tutorialPage=AccessTools.FieldRefAccess<TC,int>("m_CurIndex");
    private static readonly ConditionalWeakTable<TC,string> tutorialKeys=new();
    private static readonly HashSet<TC> mirroredTutorials=new();
    private static readonly AccessTools.FieldRef<DynamicPanel,bool> closingTeaching=AccessTools.FieldRefAccess<DynamicPanel,bool>("Closing");

#if THOIFNET_TEST
    internal (DialoguePanel? Dialogue,TC? Tutorial) EvidenceViews(bool host)=>
        host?(DialoguePanel.Instance,DynamicPanel.Instance.GetComponentsInChildren<TC>(false).LastOrDefault()):(dialogue,tutorial);
    internal GameObject? EvidenceBalloon(bool host)=>host?DialogueMgr.Instance.DialogueFrame:frame;
#endif

    [HarmonyPatch]
    private static class FinishTeachingClose
    {
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(DynamicPanel),nameof(DynamicPanel.CloseTeaching))
            .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType.GetMethod("MoveNext",BindingFlags.Instance|BindingFlags.NonPublic);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var setter=AccessTools.PropertySetter(typeof(DynamicPanel),nameof(DynamicPanel.ExistTC));
            foreach(var instruction in code)
            {
                if(instruction.Calls(setter))
                {
                    instruction.opcode=OpCodes.Call;
                    instruction.operand=AccessTools.Method(typeof(FinishTeachingClose),nameof(SetClosed));
                }
                yield return instruction;
            }
        }

        private static void SetClosed(DynamicPanel panel,bool value)
        {
            if(closingTeaching(panel)) panel.ExistTC=value;
        }
    }

    [HarmonyPatch(typeof(TC),nameof(TC.OnDestroy))]
    private static class DestroyNativeTutorial
    {
        private static bool Prefix(TC __instance) => !mirroredTutorials.Remove(__instance);
    }

    [HarmonyPatch]
    private static class NativeTutorial
    {
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(DynamicPanel),"CoShowTC")
            .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType.GetMethod("MoveNext",BindingFlags.Instance|BindingFlags.NonPublic);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,MethodBase original)
        {
            var instructions=code.ToList();
            var instantiate=instructions.Single(i=>i.operand is MethodInfo call && call.DeclaringType==typeof(Object) &&
                call.Name==nameof(Object.Instantiate) && call.ReturnType==typeof(GameObject));
            var load=new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instantiate);
            instructions.InsertRange(instructions.IndexOf(instantiate),new[]{load,
                new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(original.DeclaringType,"arg"))});
            instantiate.operand=AccessTools.Method(typeof(NativeTutorial),nameof(Create));
            return instructions;
        }

        private static GameObject Create(GameObject prefab,Transform parent,object[] args)
        {
            var instance=Object.Instantiate(prefab,parent);
            if(instance.TryGetComponent<TC>(out var window)) tutorialKeys.Add(window,args[args.Length-1].ToString());
            if(CoopSession.HeroInFlow is HeroRun run && (run.Leaving || run.Camp.Phase==CampPhase.Terminal &&
                args[args.Length-1].ToString()!="勇者模式_冒险结算"))
            {
                if(instance.TryGetComponent<TC>(out var discarded)) mirroredTutorials.Add(discarded);
                Remove(instance);
            }
            return instance;
        }
    }

    internal void Publish(NetworkSession room,HeroRun run)
    {
        if(Time.unscaledTime<next) return;
        next=Time.unscaledTime+SampleInterval;
        var ui=UIMgr.Instance;
        var native=DialoguePanel.Instance;
        bool shared=run.Trade.LocalPage==TradePage.None && (run.Camp.Phase is CampPhase.Free or CampPhase.Selecting or CampPhase.Loading or CampPhase.Fighting);
        bool speaking=shared && native.gameObject.activeInHierarchy;
        TC? tc=null;
        if(shared && DynamicPanel.Instance.ExistTC)
        {
            DynamicPanel.Instance.GetComponentsInChildren(false,tutorials);
            if(tutorials.Count!=0) tc=tutorials[tutorials.Count-1];
            tutorials.Clear();
        }
        bool locked=run.Level==-1 && (ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready ||
            HeroModePerformance.Performance || speaking || tc || run.Camp.Phase!=CampPhase.Free);
        state.Reset();
        state.Put(locked);
        var rig=run.Level==-1 && Player.Spine ? Player.Spine.Anim : null;
        state.Put((short)(rig && rig!.TryGetComponent<Renderer>(out var renderer) ? renderer.sortingOrder : 11));
        var panel=BattlePanel.Instance;
        state.Put(panel.gameObject.activeInHierarchy);
        state.Put(panel.BossFade.gameObject.activeInHierarchy);
        bool battle=run.Level>=0 && run.Camp.Phase is CampPhase.Fighting or CampPhase.Loading;
        // Native boss openings and finishes slow scaled particle effects along with the scene.
        float rate=battle && (run.Camp.Phase==CampPhase.Loading || !panel.gameObject.activeInHierarchy) ? Time.timeScale : 1f;
        byte defeat=(byte)(battle && ui.DefeatMask.isActiveAndEnabled?Mathf.RoundToInt(255*ui.DefeatMask.color.a):0);
        state.Put(defeat!=0);
        state.Put(battle?VictoryTitle(ui.transform):(byte)0);
        byte fade=(byte)(ui.SceneMask.isActiveAndEnabled ? Mathf.RoundToInt(255*ui.SceneMask.color.a) : 0);
        state.Put(fade!=0);
        state.Put(ui.BgmNameGo.activeInHierarchy ? MonoSingleton<AudioMgr>.Instance.CurBgmName+"名字" : "");
        int selectionAlpha=-1;
        if(run.Level==-1)
        {
            NewPanelBase selection=LevelSelected.Instance.gameObject.activeInHierarchy ? (NewPanelBase)LevelSelected.Instance : RoomSelected.Instance;
            if(selection.gameObject.activeInHierarchy) selectionAlpha=HeroDialogueView.Opacity(selection.transform);
        }
        state.Put(selectionAlpha>=0);
        state.Put(shared && run.Camp.Selecting && run.Shared.难度选择教学 && DynamicPanel.Instance.ExistTeaching);
        state.Put(speaking);

        // TC sets ExistTC before waiting for its dynamic page list. Preserve
        // the camera lock during that wait, then publish the initialized page.
        int index=tc ? tutorialPage(tc!) : -1;
        if(tc && (tc!.NeedInit || tc.Sprites==null || index<0 || index>=tc.Sprites.Count ||
            string.IsNullOrEmpty(tc.Sprites[index]) || tc.transform.childCount==0)) tc=null;
        state.Put(tc ? tutorialKeys.GetValue(tc!,_=>throw new InvalidOperationException("原生教学缺少资源键")) : "");
        if(tc)
        {
#if THOIFNET_TEST
            if(tc!=publishedTutorial) Plugin.Log.LogInfo($"HERO TUTORIAL host {tc!.name} mask={tc.TryGetComponent<Image>(out _)}");
#endif
            state.Put(tc!.Sprites[index]);
            state.Put(tc.Prefabs!=null && index<tc.Prefabs.Count ? tc.Prefabs[index]??"" : "");
            state.Put(tc.CloseBtn && tc.CloseBtn.gameObject.activeSelf);
            state.Put(tc.LeftArrow && tc.LeftArrow.activeSelf);
            state.Put(tc.RightArrow && tc.RightArrow.activeSelf);
        }
        var (balloon,speaker)=speaking?HeroDialogueView.NativeBalloon(native):(null,-1);
        bool baseline=publishedRoom!=room || publishedEpoch!=room.Epoch || speaking!=publishedSpeaking ||
            !ReferenceEquals(balloon,publishedBalloon) || speaker!=publishedSpeaker || !ReferenceEquals(tc,publishedTutorial);
        dialogueChanges.Reset();
        if(speaking)
        {
            baseline|=dialogueLayout.Refresh(native,balloon);
            if(baseline)
            {
                dialogueChanges.Put((byte)(speaker+1));
                if(balloon) dialogueChanges.Put(HeroDialogueView.BalloonKey(balloon!));
            }
            dialogueLayout.WriteChanges(dialogueChanges,baseline,DialogueAssets);
        }
        else dialogueLayout.Clear();
        bool control=baseline || !previous.Data.AsSpan(0,previous.Length).SequenceEqual(state.Data.AsSpan(0,state.Length));
        if(control || dialogueChanges.Length!=0)
        {
            var predecessor=baseline?0:viewRevision;
            if(control) (previous,state)=(state,previous);
            viewRevision=Protocol.NextViewRevision(viewRevision);
            if(baseline) {layoutRevision=viewRevision;initialMotion=8;}
            room.Send(Message.HeroViewDelta,w=>{
                w.Put(room.Epoch);w.Put(viewRevision);w.Put(predecessor);w.Put(control);
                if(control) w.Put(previous.Data,0,previous.Length);
                w.Put(dialogueChanges.Data,0,dialogueChanges.Length);
            });
        }
        publishedRoom=room;publishedEpoch=room.Epoch;publishedSpeaking=speaking;
        publishedBalloon=balloon;publishedSpeaker=speaker;publishedTutorial=tc;
        var body=tc?tc!.transform.GetChild(0):null;
        // TC.FadeMask only fades a root Image when the prefab has one.
        float background=tc && tc!.TryGetComponent<Image>(out var mask) ? mask.color.a : 0f;
        var sample=new HeroViewMotion(rate,defeat,fade,(byte)Math.Max(0,selectionAlpha),body?body!.localScale.x:1f,
            background,body?HeroDialogueView.Opacity(body!):(byte)255,
            speaking?HeroDialogueView.Opacity(native.transform):(byte)255);
        bool refresh=initialMotion>0 || Time.unscaledTime>=refreshMotionAt;
        if(initialMotion>0) initialMotion--;
        if(refresh) refreshMotionAt=Time.unscaledTime+1;
        // Repeat top-level state and refresh node keyframes so a dropped final sample recovers.
        motionSequence++;
        int node=0;
        do
        {
            var motion=room.BeginMessage(Message.HeroViewMotion);
            motion.Put(room.Epoch);motion.Put(layoutRevision);motion.Put(motionSequence);
            Protocol.WriteHeroMotion(motion,sample);
            node=speaking?dialogueLayout.WriteMotion(motion,node,room.MaxSnapshotSize,refresh):-1;
            room.SendLatestWritten(Message.HeroViewMotion);
        }
        while(node>=0);
    }

    internal Sprite EmbeddedSprite(string name,string texture)
    {
        var asset=SceneEnvironment.FindSprite(name,texture);
        if(asset!=null) return asset;
        throw new InvalidDataException($"未知对话图片 {texture}/{name}");
    }

    private void ReceiveEpoch(uint epoch)
    {
        if(receivedEpoch==epoch) return;
        receivedEpoch=epoch;
        viewRevision=layoutRevision=receivedRevision=0;
        pendingLayouts.Clear();pendingLayoutBytes=0;
        pendingMotion=null;
    }

    internal void Read(NetDataReader r,uint epoch)
    {
        ReceiveEpoch(epoch);
        int start=r.Position;
        var (revision,predecessor)=Protocol.ReadViewRevision(r);
        if(!Protocol.AcceptViewRevision(receivedRevision,revision,predecessor))
        {r.SkipBytes(r.AvailableBytes);return;}
        receivedRevision=revision;
        if(predecessor==0)
        {
            pendingLayouts.Clear();pendingLayoutBytes=0;
        }
        if(pendingLayouts.Count==0 && ApplyLayout(r,revision,predecessor==0)) return;
        r.SetPosition(start);
        pendingLayoutBytes+=r.AvailableBytes;
        if(pendingLayoutBytes>Protocol.PairRecordLimit) throw new InvalidDataException("勇者演出待加载数据超出上限");
        pendingLayouts.Enqueue(r.GetRemainingBytes());
    }

    private bool ApplyLayout(NetDataReader r,uint revision,bool baseline)
    {
        Protocol.Require(r,1);
        bool control=r.GetBool();
        if(baseline && !control) throw new InvalidDataException("勇者演出基线缺少控制状态");
        if(control && !ApplyControl(r)) return false;
        if(dialogue)
        {
            if(baseline && !HeroDialogueView.ReadBalloon(r,dialogue!,ref frame)) return false;
            dialogueLayout.Refresh(dialogue!,frame);
            dialogueLayout.ReadChanges(r);
        }
        if(r.AvailableBytes!=0) throw new InvalidDataException("数据包长度不匹配");
        viewRevision=revision;
        if(baseline) layoutRevision=revision;
        ApplyPendingMotion();
        return true;
    }

    private bool ApplyControl(NetDataReader r)
    {
        Protocol.Require(r,9);
        CampCameraLocked=r.GetBool(); LiftOrder=r.GetShort();
        HudVisible=r.GetBool(); BossHudVisible=r.GetBool();
        defeatVisible=r.GetBool();byte title=r.GetByte();
        if(title>victories.Length) throw new InvalidDataException("未知勇者战后演出");
        var ui=UIMgr.Instance;
        if(!defeatVisible && ownsMask)
        {
            ui.DefeatMask.gameObject.SetActive(false);ownsMask=false;
        }
        sceneVisible=r.GetBool();
        if(!sceneVisible) sceneFade=0;
        title=GuestVictoryTitle(title);
        var key=title==0?"":victories[title-1];
        if(caption && caption!.name!=key) {Remove(caption);caption=null;}
        if(title!=0 && !caption)
        {
            if(!TryPrefab(key,out var prefab)) return false;
            caption=Object.Instantiate(prefab,ui.transform);
            caption.name=key;
        }
        string bgm=Protocol.ReadString(r,128);
        if(bgm.Length!=0 && !ui.BgmNameGo.activeSelf && DataMgr.AssetPathDic.ContainsKey(bgm))
        {
            ui.BgmNameImage.SetSpriteAsync(bgm);
            ui.BgmNameGo.SetActive(true);
        }
        else if(bgm.Length==0 && ui.BgmNameGo.activeSelf) ui.BgmNameGo.SetActive(false);
        Protocol.Require(r,3);
        selectionVisible=r.GetBool();
        var run=CoopSession.RequireHeroFlow();
        var camp=run.Camp;
        if(!selectionVisible && camp.GuestSelection && !camp.Selecting) camp.CloseSelection();
        var personal=run.Personal(2);
        if(r.GetBool() && !personal.难度选择教学 && !DynamicPanel.Instance.ExistTC)
        {
            personal.难度选择教学=true;
            DynamicPanel.Instance.ShowTeaching(11);
        }
        if(r.GetBool())
        {
            if(!dialogue)
            {
                var source=DialoguePanel.Instance;
                foreach(var image in source.GetComponentsInChildren<Image>(true)) SceneEnvironment.RegisterSprite(image.sprite,registerName:false);
                dialogue=CreateTemplate(source.gameObject,source.transform.parent).GetComponent<DialoguePanel>();
                // Keep the mirrored dialogue under the same native overlays.
                dialogue.transform.SetSiblingIndex(source.transform.GetSiblingIndex()+1);
                dialogue.gameObject.SetActive(true);
                toUi=default;
            }
        }
        else if(dialogue) {Remove(dialogue!.gameObject);dialogue=null;frame=null;dialogueLayout.Clear();}
        string tutorialKey=Protocol.ReadString(r,128);
        if(tutorial && tutorial!.name!=tutorialKey)
        {Remove(tutorial.gameObject);tutorial=null;tutorialVideo=null;tutorialBody=null;tutorialBackground=null;}
        if(tutorialKey.Length==0) return true;
        string picture=Protocol.ReadString(r,128), video=Protocol.ReadString(r,128);
        if(!tutorial)
        {
            if(!TryPrefab(tutorialKey,out var prefab)) return false;
            var source=prefab.GetComponent<TC>();
            if(!source) throw new InvalidDataException("未知勇者教学面板");
            tutorial=CreateTemplate(prefab,DynamicPanel.Instance.transform).GetComponent<TC>();
            tutorial.name=tutorialKey;
            mirroredTutorials.Add(tutorial);
            tutorialBody=tutorial.transform.GetChild(0);
            tutorialBackground=tutorial.GetComponent<Image>();
#if THOIFNET_TEST
            Plugin.Log.LogInfo($"HERO TUTORIAL guest {tutorialKey} mask={tutorialBackground!=null}");
#endif
            toUi=default;
            if(tutorial.MV) tutorial.video.SetDirectAudioVolume(0,AudioMgr.GlobalVolume*AudioMgr.MusicVolume*2.5f);
        }
        var page=tutorial!;
        if(tutorialKey=="勇者模式内容提示弹窗") personal.看过难度选择界面提示=true;
        if(tutorialKey=="勇者模式_战斗重启机会") personal.战斗重开教学=true;
        if(tutorialKey=="勇者模式_符卡变化") personal.符卡次数教学=true;
        if(page.需要动态调整)
            foreach(var item in page.条件资源配置)
                if(item.图片==picture && !string.IsNullOrEmpty(item.过滤标识) && !personal.已看过弹窗.Contains(item.过滤标识))
                    personal.已看过弹窗.Add(item.过滤标识);
        if(!page.Sprites.Contains(picture) && !(page.需要动态调整 && page.条件资源配置.Any(v=>v.图片==picture)) &&
            !(page.NeedInit && DataMgr.AssetPathDic.ContainsKey(picture))) throw new InvalidDataException("未知教学图片");
        if(page.Target.transId!=picture) page.Target.UpdateTrans(picture,AssetLoadType.Temp);
        if(tutorialVideo && tutorialVideo!.name!=video) {Remove(tutorialVideo);tutorialVideo=null;}
        if(video.Length!=0 && !tutorialVideo)
        {
            if(page.Prefabs?.Contains(video)!=true && !(page.需要动态调整 && page.条件资源配置.Any(v=>v.预制体==video)) &&
                !page.NeedInit) throw new InvalidDataException("未知教学视频");
            if(!TryPrefab(video,out var prefab)) return false;
            tutorialVideo=Object.Instantiate(prefab,page.transform.GetChild(0));
            tutorialVideo.name=video;
            tutorialVideo.AddComponent<VideoCC>();
        }
        Protocol.Require(r,3);
        bool close=r.GetBool(),left=r.GetBool(),right=r.GetBool();
        if(page.CloseBtn) page.CloseBtn.gameObject.SetActive(close);
        if(page.LeftArrow) page.LeftArrow.SetActive(left);
        if(page.RightArrow) page.RightArrow.SetActive(right);
        return true;
    }

    internal void ReadMotion(NetDataReader r,uint epoch)
    {
        ReceiveEpoch(epoch);
        Protocol.Require(r,8);
        uint view=r.GetUInt(),sequence=r.GetUInt();
        var sample=Protocol.ReadHeroMotion(r);
        dialogueLayout.ReadMotion(r,view,layoutRevision,sequence);
        if(lastMotion is uint last && !Protocol.Newer(sequence,last)) return;
        lastMotion=sequence;
        if(view==layoutRevision || layoutRevision==0 || Protocol.Newer(view,layoutRevision)) pendingMotion=(view,sample);
        ApplyPendingMotion();
    }

    private void ApplyPendingMotion()
    {
        if(pendingMotion is not { } pending || pending.View!=layoutRevision) return;
        pendingMotion=null;
        var motion=pending.Sample;
        ParticleRate=motion.ParticleRate;
        sceneFade=sceneVisible?motion.SceneAlpha:(byte)0;
        var camp=CoopSession.RequireHeroFlow().Camp;
        if(defeatVisible && camp.Phase is CampPhase.Loading or CampPhase.Fighting)
        {
            var mask=UIMgr.Instance.DefeatMask;
            mask.color=new Color(0,0,0,motion.DefeatAlpha/255f);
            ownsMask=motion.DefeatAlpha!=0;
            mask.gameObject.SetActive(ownsMask);
        }
        if(selectionVisible && camp.GuestSelection || dialogue || tutorial)
        {
            var target=((float)motion.TutorialScale,motion.TutorialBackground,motion.TutorialAlpha/255f,
                motion.DialogueAlpha/255f,motion.SelectionAlpha/255f);
            if(toUi==target) return;
            var body=tutorialBody;
            fromUi=(body?body!.localScale.x:1f,tutorialBackground?tutorialBackground!.color.a:0f,
                body?HeroDialogueView.Opacity(body!)/255f:1f,dialogue?HeroDialogueView.Opacity(dialogue!.transform)/255f:1f,
                selectionVisible && camp.GuestSelection?HeroDialogueView.Opacity(camp.GuestSelection!.transform)/255f:1f);
            toUi=target;
            uiStarted=Time.unscaledTime;
            animatingUi=true;
        }
        else {animatingUi=false;toUi=default;}
    }

    private AsyncOperationHandle<GameObject> LoadPrefab(string key)
    {
        if(prefabs.TryGetValue(key,out var cached)) return cached;
        if(!DataMgr.AssetPathDic.TryGetValue(key,out var path) || !path.EndsWith(".prefab",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("未知原生演出预制体 "+key);
        var handle=Addressables.LoadAssetAsync<GameObject>(path);
        prefabs.Add(key,handle);
        return handle;
    }

    internal void PrewarmVictories()
    {
        foreach(var key in victories) LoadPrefab(key);
    }

    internal void PrewarmGuestPanels(bool camp)
    {
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A16")=="off") return;
#endif
        templates.Prepare(DialoguePanel.Instance.gameObject,Inert);
        if(camp)
        {
            WarmNativePanel(PanelEnum.热度与难度界面,HeroSelectionView.Inert);
            WarmNativePanel(PanelEnum.房间选择界面,HeroSelectionView.Inert);
        }
        foreach(var key in camp ? new[]{"勇者模式内容提示弹窗"} : new[]{"勇者模式_战斗重启机会","勇者模式_符卡变化"})
            if(DataMgr.AssetPathDic.ContainsKey(key))
                LoadPrefab(key).Completed+=asset=>{
                    if(prefabs.TryGetValue(key,out var current) && current.Equals(asset) && asset.Result)
                        templates.Prepare(asset.Result,Inert);
                };
    }

    private void WarmNativePanel(PanelEnum kind,Action<GameObject> sanitize)
    {
        if(nativePanels.ContainsKey(kind)) return;
        var location=UIMgr.Instance.获取挂载点和资源路径(kind);
        var handle=Addressables.LoadAssetAsync<GameObject>(ToolFun.GetCurLanguagePath(ToolFun.Get1K2K4KPath(location.Path)));
        nativePanels.Add(kind,handle);
        handle.Completed+=asset=>{
            if(nativePanels.TryGetValue(kind,out var current) && current.Equals(asset) && asset.Result)
                templates.Prepare(asset.Result,sanitize,stageCopy:true);
        };
    }

    internal GameObject CreateNativePanel(PanelEnum kind,Component source,Action<GameObject> sanitize)
    {
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A16")=="off")
            return templates.Create(source.gameObject,source.transform.parent,sanitize);
#endif
        WarmNativePanel(kind,sanitize);
        var asset=nativePanels[kind];
        var prefab=asset.IsDone && asset.Result?asset.Result:source.gameObject;
        var view=templates.Create(prefab,source.transform.parent,sanitize);
        templates.Prepare(prefab,sanitize);
        return view;
    }

    internal GameObject CreateTemplate(GameObject source,Transform parent)
    {
        var view=templates.Create(source,parent,Inert);
        templates.Prepare(source,Inert);
        return view;
    }

    internal void InvalidateTemplates()=>templates.Clear();

    private byte VictoryTitle(Transform ui)
    {
        if(!victoryChildren)
            victoryChildren=ui.gameObject.GetComponent<HeroVictoryChildren>() ?? ui.gameObject.AddComponent<HeroVictoryChildren>();
        if(!victoriesResolved || victoryChildren!.Changed)
        {
            victoryChildren!.Changed=false;
            victoriesResolved=true;
            victoryTitle=0;
            for(byte i=0;i<victories.Length;i++)
            {
                var key=victories[i];
                var handle=LoadPrefab(key);
                if(!handle.IsDone) {victoriesResolved=false;continue;}
                if(ui.Find(EquipmentVisuals.LoadedPrefab(key,handle).name+"(Clone)") && victoryTitle==0)
                    victoryTitle=(byte)(i+1);
            }
        }
        return GuestVictoryTitle(victoryTitle);
    }

    private static byte GuestVictoryTitle(byte nativeTitle)
    {
        // The host owns the reveal time. Only the machine simulating P2 knows
        // their grade at this point, before the final battle facts are sent.
        if (nativeTitle==0) return 0;
        var guest=ActorContexts.Actors.Find(actor=>actor.Id==2);
        if (guest==null || !guest.Player || guest.Destroying) return nativeTitle;
        using (guest.Enter())
            return Player.AllStageNoHit==1 ? (byte)2 : (byte)1;
    }

    internal bool TryPrefab(string key,out GameObject prefab)
    {
        var handle=LoadPrefab(key);
        if(!handle.IsDone) {loadingLayout=handle;prefab=null!;return false;}
        prefab=handle.Result;
        if(!prefab) throw new InvalidDataException("无法加载原生演出预制体 "+key,handle.OperationException);
        return true;
    }

    internal void SetSprite(Image target,string path,string key)
    {
        if(!sprites.TryGetValue(path,out var handle))
        {
            handle=Addressables.LoadAssetAsync<Sprite>(path);
            sprites.Add(path,handle);
        }
        if(handle.IsDone) SetLoaded(handle);
        else handle.Completed+=SetLoaded;
        void SetLoaded(AsyncOperationHandle<Sprite> asset)
        {
            if(!target || !DialogueAssets.TryGetValue(target,out var current) || current!=key) return;
            if(asset.Status!=AsyncOperationStatus.Succeeded)
                throw new InvalidOperationException("无法加载勇者对话图片 "+path,asset.OperationException);
            SceneEnvironment.RegisterSprite(asset.Result,registerName:false);
            target.sprite=asset.Result;
        }
    }
    internal static void Inert(GameObject view)
    {
        foreach(var script in view.GetComponentsInChildren<MonoBehaviour>(true))
            if(script is Graphic g) g.raycastTarget=false;
            else if(script.GetType().Assembly==typeof(Player).Assembly || script is Selectable || script is UnityEngine.EventSystems.EventTrigger)
                script.enabled=false;
        foreach(var animator in view.GetComponentsInChildren<Animator>(true)) animator.enabled=false;
    }
    internal static void Remove(GameObject? view)
    {
        if(!view) return;
        view!.SetActive(false);Object.Destroy(view);
    }
    internal static void CloseNativePanels()
    {
        HeroConfirmation.Close();
        var ui=UIMgr.Instance;
        CoopPauseTasks.HideImmediately(DialoguePanel.Instance);
        var dialogueMgr=DialogueMgr.Instance;
        dialogueMgr.StopAllCoroutines();
        if(dialogueMgr.DialogueFrame is GameObject bubble && bubble)
        {
            if(bubble.TryGetComponent<PanelFade>(out var fade)) CoopPauseTasks.CancelFade(fade);
            bubble.SetActive(false);
        }
        var dynamicPanel=DynamicPanel.Instance;
        dynamicPanel.ClearTasks();
        foreach(var tc in dynamicPanel.GetComponentsInChildren<TC>(true))
        {
            tc.ClearTasks();
            foreach(var fade in tc.GetComponentsInChildren<PanelFade>(true)) CoopPauseTasks.CancelFade(fade);
            Remove(tc.gameObject);
        }
        dynamicPanel.Image.DOKill();
        dynamicPanel.Image.gameObject.SetActive(false);
        closingTeaching(dynamicPanel)=false;
        dynamicPanel.ExistTeaching=false;
        dynamicPanel.ExistTC=false;
        dynamicPanel.ExistFrame=false;
        dynamicPanel.A=dynamicPanel.B=dynamicPanel.Any=null;
        dynamicPanel.TipFrameAction=null;
        dynamicPanel.Mask.DOKill();
        dynamicPanel.Mask.gameObject.SetActive(false);
        foreach(var overlay in new[]{dynamicPanel.Alert,dynamicPanel.Comfirm,dynamicPanel.TipFrameGo,
            dynamicPanel.Banner,dynamicPanel.AwardPanel,dynamicPanel.TipGo})
        {
            overlay.transform.DOKill();
            overlay.SetActive(false);
        }
        ui.PanelMaskTween.Kill();
        ui.PanelFadeMask.DOKill();
        ui.PanelFadeMask.gameObject.SetActive(false);
    }
    internal void PresentSceneMask()
    {
        while(pendingLayouts.Count!=0 && loadingLayout.IsDone)
        {
            var layout=pendingLayouts.Peek();
            var reader=new NetDataReader(layout);
            try
            {
                var (revision,predecessor)=Protocol.ReadViewRevision(reader);
                if(!ApplyLayout(reader,revision,predecessor==0)) break;
                pendingLayouts.Dequeue();
                pendingLayoutBytes-=layout.Length;
            }
            catch(InvalidDataException exception)
            {
                NetworkSession.Instance!.RejectViewPacket(exception);
                return;
            }
        }
        if(animatingUi)
        {
            float t=Mathf.Clamp01((Time.unscaledTime-uiStarted)/SampleInterval);
            animatingUi=t<1f;
            var camp=CoopSession.RequireHeroFlow().Camp;
            if(selectionVisible && camp.GuestSelection)
                HeroDialogueView.Alpha(camp.GuestSelection!.transform,Mathf.Lerp(fromUi.SelectionAlpha,toUi.SelectionAlpha,t));
            if(dialogue) HeroDialogueView.Alpha(dialogue!.transform,Mathf.Lerp(fromUi.DialogueAlpha,toUi.DialogueAlpha,t));
            if(tutorial)
            {
                var body=tutorialBody!;
                var scale=Vector3.one*Mathf.Lerp(fromUi.Scale,toUi.Scale,t);
                if(!body.localScale.Equals(scale)) body.localScale=scale;
                if(tutorialBackground)
                {
                    var color=tutorialBackground!.color;
                    var alpha=Mathf.Lerp(fromUi.Background,toUi.Background,t);
                    if(color.a!=alpha) {color.a=alpha;tutorialBackground.color=color;}
                }
                HeroDialogueView.Alpha(body,Mathf.Lerp(fromUi.TutorialAlpha,toUi.TutorialAlpha,t));
            }
        }
        HeroDialogueView.Present();
        if(LoadingPanel.Instance.gameObject.activeInHierarchy) return;
        var mask=UIMgr.Instance.SceneMask;
        mask.color=new Color(0,0,0,sceneFade/255f);
        if(mask.gameObject.activeSelf!=SceneFading) mask.gameObject.SetActive(SceneFading);
    }
    internal void Clear(bool handOffSceneMask=false)
    {
        if(dialogue) Remove(dialogue!.gameObject);
        if(tutorial) Remove(tutorial!.gameObject);
        Remove(caption);
        dialogue=null;frame=null;tutorial=null;tutorialVideo=null;caption=null;
        tutorialBody=null;tutorialBackground=null;
        if(ownsMask) UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
        // On terminal return the native loader takes over this same black curtain.
        if(SceneFading && !handOffSceneMask) UIMgr.Instance.SceneMask.gameObject.SetActive(false);
        sceneFade=0;ParticleRate=1;viewRevision=layoutRevision=receivedRevision=motionSequence=0;lastMotion=null;pendingMotion=null;
        pendingLayouts.Clear();pendingLayoutBytes=0;receivedEpoch=null;loadingLayout=default;animatingUi=false;toUi=default;
        publishedRoom=null;publishedTutorial=null;publishedBalloon=null;dialogueLayout.Clear();
        HeroDialogueView.ClearMotion();
        defeatVisible=sceneVisible=selectionVisible=false;
        InvalidateTemplates();
        foreach(var handle in nativePanels.Values) Addressables.Release(handle);
        nativePanels.Clear();
        foreach(var handle in prefabs.Values) Addressables.Release(handle);
        foreach(var handle in sprites.Values) Addressables.Release(handle);
        sprites.Clear();
        SceneEnvironment.ClearExactSpriteIndex();
        ownsMask=false;CampCameraLocked=true;HudVisible=BossHudVisible=false;LiftOrder=11;
        previous.Reset();DialogueAssets.Clear();prefabs.Clear();
        victoryChildren=null;victoryTitle=0;victoriesResolved=false;
    }
}


internal sealed class HeroVictoryChildren : MonoBehaviour
{
    internal bool Changed;
    private void OnTransformChildrenChanged()=>Changed=true;
}
