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
    internal readonly System.Collections.Generic.Dictionary<string,string> FrameKeys=new();
    private readonly Dictionary<string,AsyncOperationHandle<GameObject>> prefabs=new();
    private readonly Dictionary<string,AsyncOperationHandle<Sprite>> sprites=new();
    private readonly Dictionary<(string,string),Sprite> embeddedSprites=new();
    private byte sceneFade;
    private bool defeatVisible,sceneVisible,selectionVisible;
    private uint viewRevision,motionSequence;
    private uint? lastMotion;
    private (uint View,HeroViewMotion Sample)? pendingMotion;
    internal bool SceneFading=>sceneFade!=0;
    private float next;
    private NetDataWriter state=new(), previous=new();
    private readonly List<TC> tutorials=new();
    private DialoguePanel? dialogue;
    private GameObject? frame, caption, tutorialVideo;
    private TC? tutorial;
    private bool ownsMask;
    private static readonly string[] victories={"决着","完美决着"};
    private static readonly AccessTools.FieldRef<TC,int> tutorialPage=AccessTools.FieldRefAccess<TC,int>("m_CurIndex");
    private static readonly ConditionalWeakTable<TC,string> tutorialKeys=new();
    private static readonly HashSet<TC> mirroredTutorials=new();
    private static readonly AccessTools.FieldRef<DynamicPanel,bool> closingTeaching=AccessTools.FieldRefAccess<DynamicPanel,bool>("Closing");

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
            if(CoopSession.Hero is HeroRun run && (run.Leaving || run.Camp.Phase==CampPhase.Terminal &&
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
        next=Time.unscaledTime+.065f;
        var ui=UIMgr.Instance;
        var native=DialoguePanel.Instance;
        bool shared=run.Trade.BusyMask==0 && (run.Camp.Phase is CampPhase.Free or CampPhase.Selecting or CampPhase.Loading or CampPhase.Fighting);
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
        state.Put((short)(run.Level==-1 && Player.Spine ? Player.Spine.Anim.GetComponent<Renderer>().sortingOrder : 11));
        var panel=BattlePanel.Instance;
        state.Put(panel.gameObject.activeInHierarchy);
        state.Put(panel.BossFade.gameObject.activeInHierarchy);
        bool battle=run.Level>=0 && run.Camp.Phase is CampPhase.Fighting or CampPhase.Loading;
        // Native boss openings and finishes slow scaled particle effects along with the scene.
        float rate=battle && (run.Camp.Phase==CampPhase.Loading || !panel.gameObject.activeInHierarchy) ? Time.timeScale : 1f;
        byte defeat=(byte)(battle && ui.DefeatMask.isActiveAndEnabled?Mathf.RoundToInt(255*ui.DefeatMask.color.a):0);
        state.Put(defeat!=0);
        byte title=0;
        if(battle)
            for(byte i=0;i<victories.Length;i++)
                if(ui.transform.Find(Prefab(victories[i]).name+"(Clone)")) {title=(byte)(i+1);break;}
        state.Put(title);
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
        if(speaking) HeroDialogueView.Write(state,native);
        state.Put(tc ? tutorialKeys.GetValue(tc!,_=>throw new InvalidOperationException("原生教学缺少资源键")) : "");
        if(tc)
        {
            int index=tutorialPage(tc!);
            state.Put(tc!.Sprites[index]);
            state.Put(tc.Prefabs!=null && index<tc.Prefabs.Count ? tc.Prefabs[index]??"" : "");
            state.Put(tc.CloseBtn && tc.CloseBtn.gameObject.activeSelf);
            state.Put(tc.LeftArrow && tc.LeftArrow.activeSelf);
            state.Put(tc.RightArrow && tc.RightArrow.activeSelf);
        }
        if(!previous.Data.AsSpan(0,previous.Length).SequenceEqual(state.Data.AsSpan(0,state.Length)))
        {
            (previous,state)=(state,previous);viewRevision++;
            room.Send(Message.HeroFixedView,w=>{w.Put(room.Epoch);w.Put(viewRevision);w.Put(previous.Data,0,previous.Length);});
        }
        var body=tc?tc!.transform.GetChild(0):null;
        var sample=new HeroViewMotion(rate,defeat,fade,(byte)Math.Max(0,selectionAlpha),body?body!.localScale.x:1f,
            tc?tc!.GetComponent<Image>().color.a:0f,body?HeroDialogueView.Opacity(body!):(byte)255,
            speaking?HeroDialogueView.Opacity(native.transform):(byte)255);
        var motion=room.BeginMessage(Message.HeroFixedMotion);
        // Repeat even unchanged values so the end of a fade recovers after loss.
        motion.Put(room.Epoch);motion.Put(viewRevision);motion.Put(++motionSequence);Protocol.WriteHeroMotion(motion,sample);
        room.SendLatestWritten(Message.HeroFixedMotion);
    }

    internal Sprite EmbeddedSprite(string name,string texture)
    {
        var key=(name,texture);
        if(embeddedSprites.TryGetValue(key,out var sprite) && sprite) return sprite;
        foreach(var asset in Resources.FindObjectsOfTypeAll<Sprite>())
            if(asset && asset.texture)
            {
                var assetKey=(asset.name,asset.texture.name);
                if(!embeddedSprites.TryGetValue(assetKey,out var existing) || !existing) embeddedSprites[assetKey]=asset;
            }
        if(embeddedSprites.TryGetValue(key,out sprite) && sprite) return sprite;
        throw new InvalidDataException($"未知对话图片 {texture}/{name}");
    }
    internal void ClearEmbeddedSprites()=>embeddedSprites.Clear();

    internal void Read(NetDataReader r)
    {
        Protocol.Require(r,14);
        var revision=r.GetUInt();
        if(!Protocol.Newer(revision,viewRevision)) throw new InvalidDataException("无效的勇者演出布局版本");
        viewRevision=revision;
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
        var key=title==0?"":victories[title-1];
        if(caption && caption!.name!=key) {Remove(caption);caption=null;}
        if(title!=0 && !caption)
        {
            caption=Object.Instantiate(Prefab(key),ui.transform);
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
        var run=CoopSession.Hero!;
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
                dialogue=Object.Instantiate(source,source.transform.parent,false);
                // Keep the mirrored dialogue under the same native overlays.
                dialogue.transform.SetSiblingIndex(source.transform.GetSiblingIndex()+1);
                Inert(dialogue.gameObject);
                dialogue.gameObject.SetActive(true);
            }
            HeroDialogueView.Read(r,dialogue!,ref frame);
        }
        else if(dialogue) {Remove(dialogue!.gameObject);dialogue=null;frame=null;}
        string tutorialKey=Protocol.ReadString(r,128);
        if(tutorial && tutorial!.name!=tutorialKey) {Remove(tutorial.gameObject);tutorial=null;tutorialVideo=null;}
        if(tutorialKey.Length==0) {ApplyPendingMotion();return;}
        string picture=Protocol.ReadString(r,128), video=Protocol.ReadString(r,128);
        if(!tutorial)
        {
            var source=Prefab(tutorialKey).GetComponent<TC>();
            if(!source) throw new InvalidDataException("未知勇者教学面板");
            tutorial=Object.Instantiate(source,DynamicPanel.Instance.transform,false);
            tutorial.name=tutorialKey;
            mirroredTutorials.Add(tutorial);
            Inert(tutorial.gameObject);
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
            tutorialVideo=Object.Instantiate(Prefab(video),page.transform.GetChild(0));
            tutorialVideo.name=video;
            tutorialVideo.AddComponent<VideoCC>();
        }
        Protocol.Require(r,3);
        bool close=r.GetBool(),left=r.GetBool(),right=r.GetBool();
        if(page.CloseBtn) page.CloseBtn.gameObject.SetActive(close);
        if(page.LeftArrow) page.LeftArrow.SetActive(left);
        if(page.RightArrow) page.RightArrow.SetActive(right);
        ApplyPendingMotion();
    }

    internal void ReadMotion(NetDataReader r)
    {
        Protocol.Require(r,8);
        uint view=r.GetUInt(),sequence=r.GetUInt();
        var sample=Protocol.ReadHeroMotion(r);
        if(lastMotion is uint last && !Protocol.Newer(sequence,last)) return;
        lastMotion=sequence;
        if(view==viewRevision || Protocol.Newer(view,viewRevision)) pendingMotion=(view,sample);
        ApplyPendingMotion();
    }

    private void ApplyPendingMotion()
    {
        if(pendingMotion is not { } pending || pending.View!=viewRevision) return;
        pendingMotion=null;
        var motion=pending.Sample;
        ParticleRate=motion.ParticleRate;
        sceneFade=sceneVisible?motion.SceneAlpha:(byte)0;
        var camp=CoopSession.Hero!.Camp;
        if(defeatVisible && camp.Phase is CampPhase.Loading or CampPhase.Fighting)
        {
            var mask=UIMgr.Instance.DefeatMask;
            mask.color=new Color(0,0,0,motion.DefeatAlpha/255f);
            ownsMask=motion.DefeatAlpha!=0;
            mask.gameObject.SetActive(ownsMask);
        }
        if(selectionVisible && camp.GuestSelection) HeroDialogueView.Alpha(camp.GuestSelection!.transform,motion.SelectionAlpha);
        if(dialogue) HeroDialogueView.Alpha(dialogue!.transform,motion.DialogueAlpha);
        if(tutorial)
        {
            var body=tutorial!.transform.GetChild(0);
            body.localScale=Vector3.one*motion.TutorialScale;
            var back=tutorial.GetComponent<Image>();
            var color=back.color;color.a=motion.TutorialBackground;back.color=color;
            HeroDialogueView.Alpha(body,motion.TutorialAlpha);
        }
    }

    internal GameObject Prefab(string key)
    {
        if(prefabs.TryGetValue(key,out var cached)) return cached.Result;
        if(!DataMgr.AssetPathDic.TryGetValue(key,out var path) || !path.EndsWith(".prefab",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("未知原生演出预制体 "+key);
        var handle=BaseSingleTon<AssetManager>.Instance.LoadAssetSync<GameObject>(path,false);
        prefabs.Add(key,handle);
        return handle.Result;
    }
    internal Sprite Sprite(string path)
    {
        if(!sprites.TryGetValue(path,out var handle))
        {
            handle=BaseSingleTon<AssetManager>.Instance.LoadAssetSync<Sprite>(path,false);
            sprites.Add(path,handle);
        }
        return handle.Result;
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
        if(ownsMask) UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
        // On terminal return the native loader takes over this same black curtain.
        if(SceneFading && !handOffSceneMask) UIMgr.Instance.SceneMask.gameObject.SetActive(false);
        sceneFade=0;ParticleRate=1;viewRevision=motionSequence=0;lastMotion=null;pendingMotion=null;
        defeatVisible=sceneVisible=selectionVisible=false;
        foreach(var handle in prefabs.Values) Addressables.Release(handle);
        foreach(var handle in sprites.Values) Addressables.Release(handle);
        sprites.Clear();
        ownsMask=false;CampCameraLocked=true;HudVisible=BossHudVisible=false;LiftOrder=11;
        previous.Reset();DialogueAssets.Clear();FrameKeys.Clear();prefabs.Clear();ClearEmbeddedSprites();
    }
}
