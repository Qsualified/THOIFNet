using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed class EncounterUI : MonoBehaviour
{
    internal static EncounterUI? Instance;
    private static int generation;
    private static EncounterUI? cached;
    private AsyncOperationHandle<GameObject> prefabLoad;
    private NetworkSession session=null!;
    private CompassPanel view=null!;
    private GameObject backButton=null!;
    private uint revision;
    private (int Boss,bool Challenge)? stageList;
    private NativeLobbyScroll bossScroll=null!,stageScroll=null!;
    private int column=1,index;
    private bool subscribed,departFocus;
    private static bool loading;
    private readonly List<(GameObject Root,GameObject Bg,GameObject Arrow,int Value)> bosses=new List<(GameObject,GameObject,GameObject,int)>();
    private readonly List<(GameObject Root,GameObject Bg,GameObject Arrow,TransText Text,int Value)> stages=new();
    private int stageCount;
    internal bool Built;
    private bool CanInteract=>this && Built && Instance==this && NetworkSession.Instance==session &&
        !session.InBattle && session.Lobby.Selecting;
    private static GameObject? cover;
    // The clipboard loads asynchronously; without a cover the original UI shows through for a
    // few frames (a green copy of the Boss page), which reads as a stray window.
    private static void Cover()
    {
        if(cover!=null) return;
        cover=new GameObject("THOIFNet-Cover",typeof(RectTransform),typeof(Canvas),typeof(UnityEngine.UI.Image));
        cover.transform.SetParent(Plugin.Instance.transform,false);
        var rect=(RectTransform)cover.transform;rect.anchorMin=Vector2.zero;rect.anchorMax=Vector2.one;rect.offsetMin=rect.offsetMax=Vector2.zero;
        var canvas=cover.GetComponent<Canvas>();canvas.renderMode=RenderMode.ScreenSpaceOverlay;canvas.sortingOrder=299;
        cover.GetComponent<UnityEngine.UI.Image>().color=Color.black;
    }
    private static void Uncover()
    {
        if(cover==null) return;Object.Destroy(cover);cover=null;
    }
    internal static void Show(NetworkSession network)
    {
        if(Instance!=null || loading) return;
        EquipmentUI.Hide();
        if(cached && cached!.session==network)
        {
            Instance=cached;
            cached.Open();
            return;
        }
        Release();
        loading=true;if(!CoopSession.CampOverlay) Cover();
        Plugin.Instance.StartCoroutine(Create(network,++generation));
    }
    // The clipboard loads asynchronously and the room can enter battle, or the page can be replaced,
    // while it is still loading. Leaving through yield break kept loading=true with the black cover
    // still on screen and the main menu switched off - a full black screen that nothing could reopen
    // because Show() returned early while loading stayed set. Only the owning generation may release it.
    private static void Abort(int token)
    {
        if(token!=generation) return;
        loading=false;Uncover();
    }
    internal static void Hide()
    {
        generation++;loading=false;Uncover();
        var page=Instance;Instance=null;
        if(!page) return;
        page!.Unsubscribe();
        if(EventSystem.current && EventSystem.current.currentSelectedGameObject is GameObject selected && selected && selected.transform.IsChildOf(page.transform))
            EventSystem.current.SetSelectedGameObject(null);
        page.gameObject.SetActive(false);
        if(!page.Built) Object.Destroy(page.gameObject);
        else page.Built=false;
    }
    internal static void Release()
    {
        Hide();
        if(cached) Object.Destroy(cached!.gameObject);
        cached=null;
    }
    private void OnDestroy()
    {
        Unsubscribe();
        if(prefabLoad.IsValid()) Addressables.Release(prefabLoad);
    }
    private void Open()
    {
        column=1;index=0;departFocus=false;
        backButton.SetActive(CoopSession.CampOverlay);
        gameObject.SetActive(true);
        view.Anim.Play("打开罗盘",0,0);
        Refresh();bossScroll.Refresh();stageScroll.Refresh(stageCount);
        Subscribe();Built=true;
        EquipmentUI.Prewarm();
    }
    // Only the session that owns this attempt may be asked to retry. After a leave or a new room
    // NetworkSession.Instance is a different object, and notifying it would schedule a retry for a
    // page this attempt no longer belongs to.
    private static void AbortLoad(NetworkSession network,int token)
    {
        if(token!=generation) return;
        Abort(token);
        if(NetworkSession.Instance==network) network.SelectionLoadFailed();
    }
    private static IEnumerator Create(NetworkSession network,int token)
    {
        var location=UIMgr.Instance.获取挂载点和资源路径(PanelEnum.时空罗盘界面);
        var load=EquipmentVisuals.BeginPrefabLoad(location.Path);
        while(token==generation && !load.IsDone) yield return null;
        if(token!=generation || network.InBattle || NetworkSession.Instance!=network)
        {Addressables.Release(load);Abort(token);yield break;}
        if(load.Status!=AsyncOperationStatus.Succeeded)
        {
            Plugin.Log.LogError("Encounter page asset failed: "+load.OperationException);
            Addressables.Release(load);AbortLoad(network,token);yield break;
        }
        var prefab=load.Result;
        var root=NativeLobbyPage.Root("THOIFNet-Encounter",location.Parent);var controller=root.AddComponent<EncounterUI>();Instance=controller;controller.session=network;controller.prefabLoad=load;
        var clone=Object.Instantiate(prefab,root.transform);clone.name="NativeEncounterClipboard";clone.SetActive(true);controller.view=clone.GetComponent<CompassPanel>();
        controller.Build();NativeLobbyPage.Strip(clone);controller.ShowPractice();
        root.SetActive(true);yield return null;
        // Same second async boundary as the equipment book: the page can be replaced while this frame
        // is pending, and every call below touches the now-destroyed clone. Abort is token-guarded, so
        // a superseded build cannot clear the current generation's loading flag or reveal a stale page.
        if(token!=generation || Instance!=controller || !controller) {AbortLoad(network,token);yield break;}
        NativeLobbyPage.Reveal(root);cached=controller;controller.Open();loading=false;Uncover();
#if THOIFNET_TEST
        if(Plugin.Isolated) EquipmentUI.DiagnosticsView(root,"encounter-hierarchy.json");
#endif
    }
    private void Build()
    {
        view.Parent1.GetComponent<VerticalLayoutGroup>().childAlignment=TextAnchor.UpperCenter;view.Parent.GetComponent<VerticalLayoutGroup>().childAlignment=TextAnchor.UpperCenter;
        bossScroll=NativeLobbyScroll.Bind(view.Page2);stageScroll=NativeLobbyScroll.Bind(view.Page1);
        view.TipBtn.SetActive(false);view.箭头左.gameObject.SetActive(false);view.箭头右.gameObject.SetActive(false);
        backButton=view.BackBtn.gameObject;
        backButton.SetActive(CoopSession.CampOverlay);
        NativeLobbyPage.Bind(backButton,session.RequestCampReturn);
        var challengeTip=view.Main_Review_TeachTaskDepartPage.Find("练习模式/背景/二级界面/按键提示/GameObject");
        NativeLobbyPage.Clear(challengeTip);
        challengeTip.GetComponent<KeyTip>().Keyborad=SoraKey.AMouse0;
        challengeTip.GetComponent<TransImage>().enabled=true;
        NativeLobbyPage.Bind(view.Depart.gameObject,Confirm);
        NativeLobbyPage.Bind(view.Depart1.gameObject,Confirm);NativeLobbyPage.Bind(view.Depart2.gameObject,Confirm);
        foreach(var button in view.MenuBtns) button.gameObject.SetActive(false);
        foreach(var tip in view.GetComponentsInChildren<KeyTip>(true).Where(t=>t.Keyborad==SoraKey.BLT || t.Keyborad==SoraKey.BRT)) tip.gameObject.SetActive(false);
        view.ChallengeMode.onValueChanged=new Toggle.ToggleEvent();view.ChallengeMode.onValueChanged.AddListener(ToggleChallenge);
        NativeLobbyPage.Clear(view.Parent);NativeLobbyPage.Clear(view.Parent1);NativeLobbyPage.Clear(view.ChallengeTaskList);NativeLobbyPage.Clear(view.ReviewTaskList);
        foreach(var d in EncounterCatalog.Bosses)
        {
            var id=d.Boss.id;var root=Object.Instantiate(view.Prefab1,view.Parent1);root.name="CoopBoss-"+id;
            var original=root.GetComponent<PracticeButton>();original.Text.UpdateTrans(d.Group.name);bosses.Add((root,original.Bg,original.Arrow,id));
            NativeLobbyPage.Bind(root,()=>ChooseBoss(id),()=>Focus(root));
        }
    }
    private void ShowPractice()
    {
        view.m_CurMenuIndex=5;view.TaskPage.gameObject.SetActive(false);
        view.ChallengeTaskDepartPage.gameObject.SetActive(false);view.Main_Review_TeachTaskDepartPage.gameObject.SetActive(true);
        var page=view.Main_Review_TeachTaskDepartPage;page.Find("中间的一张大图").gameObject.SetActive(false);page.Find("框").gameObject.SetActive(false);page.Find("练习模式").gameObject.SetActive(true);
        page.Find("介绍文本").gameObject.SetActive(false);page.Find("任务名").GetComponent<TransImage>().SetSpriteAsync("练习横幅");
        page.Find("右上角头像背景").Find("右上角头像").GetComponent<TransImage>().SetSpriteAsync("罗盘界面笨蛋小头");
        view.Line.anchoredPosition=new Vector2(-13,377);view.Portrait.anchoredPosition=new Vector2(-61,221);view.bg1.anchoredPosition=view.bg2.anchoredPosition=new Vector2(-51,147);
        view.bg1_1.SetActive(true);view.bg1_2.SetActive(false);
    }
    private void ChooseBoss(int id)
    {
        var old=session.Lobby.Encounter;var definition=EncounterCatalog.Bosses.Single(d=>d.Boss.id==id);Choose(new EncounterSelection(id,old.Challenge && definition.Hard!=null));
    }
    private void Choose(EncounterSelection value)
    {
        // Depart changes Selecting before the next tick hides this page.
        if(!CanInteract) return;
        if(!session.Host) {Plugin.Instance.Status="关卡由房主选择";return;}
        session.Lobby.SelectEncounter(value);
        if(revision!=session.Lobby.Revision) Refresh();
    }
    private void ToggleChallenge(bool value)
    {
        if(!session.Host) return;var current=session.Lobby.Encounter;Choose(new EncounterSelection(current.Boss,value));
    }
    private void Refresh()
    {
        revision=session.Lobby.Revision;var selected=session.Lobby.Encounter;var definition=EncounterCatalog.Definition(selected);
        view.ChallengeMode.SetIsOnWithoutNotify(selected.Challenge);view.ChallengeMode.interactable=session.Host && definition.Hard!=null;
        view.ChallengeMode1.color=definition.Hard!=null?Color.white:view.Grey;
        foreach(var entry in bosses) {entry.Bg.SetActive(entry.Value==selected.Boss);entry.Arrow.SetActive(entry.Value==selected.Boss);}
        if(stageList!=(selected.Boss,selected.Challenge))
        {
            stageList=(selected.Boss,selected.Challenge);
            var mode=definition.Mode(selected.Challenge);
            stageCount=mode.stageNames.Count+1;
            SetStage(0,-1,"整场战斗");
            for(var i=0;i<mode.stageNames.Count;i++) SetStage(i+1,mode.stageIndex[i],null,mode.stageNames[i]);
            for(var i=stageCount;i<stages.Count;i++)
            {stages[i].Root.name="CoopStageIdle-"+i;stages[i].Root.SetActive(false);}
            stageScroll.Refresh(stageCount);
            if(column==0) index=Math.Min(index,stageCount-1);
        }
        foreach(var entry in stages) {entry.Bg.SetActive(entry.Value==selected.Stage);entry.Arrow.SetActive(entry.Value==selected.Stage);}
    }
    private void SetStage(int index,int stage,string? caption,int text=0)
    {
        if(index==stages.Count)
        {
            var root=Object.Instantiate(view.Prefab,view.Parent);
            var original=root.GetComponent<PracticeButton>();
            stages.Add((root,original.Bg,original.Arrow,original.Text,stage));
            NativeLobbyPage.Bind(root,()=>
            {
                if(!CanInteract || index>=stageCount) return;
                var old=session.Lobby.Encounter;
                Choose(new EncounterSelection(old.Boss,old.Challenge,stages[index].Value));
            },()=>Focus(root));
            NativeLobbyPage.Strip(root);NativeLobbyPage.Reveal(root);
        }
        var entry=stages[index];
        entry.Value=stage;stages[index]=entry;
        entry.Root.name="CoopStage-"+stage;entry.Root.SetActive(true);
        if(caption==null) entry.Text.UpdateTrans(text);
        else
        {
            entry.Text.transId=0;
            entry.Text.UpdateTrans(Array.Empty<TransContent>());
            entry.Text.text=caption;
        }
    }
    private void Focus(GameObject target)
    {
        if(!CanInteract || !target || !target.activeInHierarchy) return;
        var boss=bosses.FindIndex(e=>e.Root==target);column=boss>=0?1:0;index=boss>=0?boss:stages.FindIndex(e=>e.Root==target);
        departFocus=false;
        foreach(var entry in bosses) entry.Arrow.SetActive(entry.Root==target);
        foreach(var entry in stages) entry.Arrow.SetActive(entry.Root==target);
    }
    private void Confirm() {if(CanInteract && session.Host) session.Lobby.EnterEquipment();}
    private void Subscribe()
    {
        InputMgr.StartD+=KeyboardBack;InputMgr.EastD+=Back;InputMgr.SouthD+=Activate;InputMgr.WestD+=Challenge;InputMgr.HAction+=Horizontal;InputMgr.VAction+=Vertical;InputMgr.HActionLong+=Horizontal;InputMgr.VActionLong+=Vertical;subscribed=true;
    }
    private void Unsubscribe()
    {
        if(!subscribed) return;subscribed=false;InputMgr.StartD-=KeyboardBack;InputMgr.EastD-=Back;InputMgr.SouthD-=Activate;InputMgr.WestD-=Challenge;InputMgr.HAction-=Horizontal;InputMgr.VAction-=Vertical;InputMgr.HActionLong-=Horizontal;InputMgr.VActionLong-=Vertical;
    }
    private void Back(float value) {if(CanInteract && CoopSession.CampOverlay) session.RequestCampReturn();}
    private void KeyboardBack(float value) {if(InputMgr.IsKeyboard) Back(value);}
    private void Challenge(float value) {if(CanInteract && view.ChallengeMode.interactable) ToggleChallenge(!session.Lobby.Encounter.Challenge);}
    private void Horizontal(int dir) {if(CanInteract && dir!=0) {column=dir>0?1:0;index=0;departFocus=false;}}
    private void Vertical(int dir)
    {
        if(!CanInteract || dir==0) return;
        var count=column==1?bosses.Count:stageCount;
        if(count==0) return;
        if(departFocus) {departFocus=false;index=Math.Max(0,count-1);return;}
        if(dir<0 && index>=count-1) {departFocus=true;view.Depart.GetComponent<NativeLobbyClick>().OnPointerEnter(null!);return;}
        index=(index-dir+count)%count;
        {var row=column==1?bosses[index].Root:stages[index].Root;(column==1?bossScroll:stageScroll).Select(index);row.GetComponent<NativeLobbyClick>().Hover?.Invoke();}
    }
    private void Activate(float value)
    {
        // InputMgr delegates can still fire after the page was torn down (leaving a battle rebuilds
        // the room and the old rows are destroyed first). Touching a destroyed row threw a
        // NullReferenceException from inside the input callback.
        if(!CanInteract) return;
        if(departFocus) {Confirm();return;}
        if(index<0 || index>=(column==1?bosses.Count:stageCount)) return;
        var row=column==1?bosses[index].Root:stages[index].Root;
        if(row==null) return;
        var click=row.GetComponent<NativeLobbyClick>();
        if(click!=null) click.Activate();
    }
    private void Update() {if(session.InBattle || NetworkSession.Instance!=session) {Hide();return;}if(Built && revision!=session.Lobby.Revision) Refresh();}
}
