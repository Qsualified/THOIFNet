using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed class EncounterUI : MonoBehaviour
{
    internal static EncounterUI? Instance;
    private static int generation;
    private NetworkSession session=null!;
    private CompassPanel view=null!;
    private GameObject? menu;
    private uint revision;
    private Font font=null!;
    private Text status=null!;
    private NativeLobbyScroll bossScroll=null!,stageScroll=null!;
    private int column=1,index;
    private bool subscribed,departFocus;
    private static bool loading;
    private readonly List<(GameObject Root,GameObject Bg,GameObject Arrow,int Value)> bosses=new List<(GameObject,GameObject,GameObject,int)>();
    private readonly List<(GameObject Root,GameObject Bg,GameObject Arrow,int Value)> stages=new List<(GameObject,GameObject,GameObject,int)>();
    internal bool Built;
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
        if(Instance!=null || loading) return;EquipmentUI.Hide();loading=true;Cover();MainMenuPanel.Instance.gameObject.SetActive(false);Plugin.Instance.StartCoroutine(Create(network,++generation));
    }
    // The clipboard loads asynchronously and the room can enter battle, or the page can be replaced,
    // while it is still loading. Leaving through yield break kept loading=true with the black cover
    // still on screen and the main menu switched off - a full black screen that nothing could reopen
    // because Show() returned early while loading stayed set. Only the owning generation may release it.
    private static void Abort(int token)
    {
        if(token!=generation) return;
        loading=false;Uncover();
        if(Instance==null && MainMenuPanel.Instance!=null) MainMenuPanel.Instance.gameObject.SetActive(true);
    }
    internal static void Hide()
    {
        generation++;loading=false;Uncover();if(Instance==null) return;Instance.Unsubscribe();Object.Destroy(Instance.gameObject);Instance=null;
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
        var load=BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<GameObject>(location.Path);
        while(!load.GetAwaiter().IsCompleted) yield return null;
        GameObject prefab;
        try {prefab=load.GetAwaiter().GetResult().Result;}
        catch(Exception exception) {Plugin.Log.LogError("Encounter page asset failed: "+exception);AbortLoad(network,token);yield break;}
        var sample=prefab.GetComponentsInChildren<TransText>(true).First(t=>t.font!=null);var config=BaseSingleTon<ConfigManager>.Instance;
        var fontId=LanguageDef.FindFontId(sample.font.name);var language=(int)BaseSingleTon<SaveManager>.Instance.SettingData.CurrentLanguageId;
        var fontLoad=BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<Font>(config.cfgFont[config.cfgFontMap[fontId].fontIds[language]].path);
        while(!fontLoad.GetAwaiter().IsCompleted) yield return null;
        // A failed font load used to escape through the coroutine with the black cover still up and
        // loading==true, so the page could never be reopened. Release the mask here and let the
        // session retry the page after a bounded delay.
        Font font;
        try {font=fontLoad.GetAwaiter().GetResult().Result;}
        catch(Exception exception)
        {
            Plugin.Log.LogError("Encounter page font failed: "+exception);
            AbortLoad(network,token);
            yield break;
        }
        if(token!=generation || network.InBattle || NetworkSession.Instance!=network) {Abort(token);yield break;}
        var root=NativeLobbyPage.Root("THOIFNet-Encounter",location.Parent);var controller=root.AddComponent<EncounterUI>();Instance=controller;controller.session=network;controller.font=font;
        var clone=Object.Instantiate(prefab,root.transform);clone.name="NativeEncounterClipboard";clone.SetActive(true);controller.view=clone.GetComponent<CompassPanel>();
        controller.Build();NativeLobbyPage.Strip(clone);controller.status=NativeLobbyPage.Status(root);controller.status.font=font;controller.menu=MainMenuPanel.Instance.gameObject;controller.menu.SetActive(false);
        root.SetActive(true);Plugin.Instance.HidePanel();yield return null;
        // Same second async boundary as the equipment book: the page can be replaced while this frame
        // is pending, and every call below touches the now-destroyed clone. Abort is token-guarded, so
        // a superseded build cannot clear the current generation's loading flag or reveal a stale page.
        if(token!=generation || Instance!=controller) {Abort(token);yield break;}
        controller.view.Anim.Play("打开罗盘",0,0);controller.ShowPractice();NativeLobbyPage.Reveal(root);controller.Subscribe();controller.Built=true;loading=false;Uncover();
#if THOIFNET_TEST
        if(Plugin.Isolated) EquipmentUI.DiagnosticsView(root,"encounter-hierarchy.json");
#endif
    }
    private void Build()
    {
        view.Parent1.GetComponent<VerticalLayoutGroup>().childAlignment=TextAnchor.UpperCenter;view.Parent.GetComponent<VerticalLayoutGroup>().childAlignment=TextAnchor.UpperCenter;
        bossScroll=NativeLobbyScroll.Bind(view.Page2);stageScroll=NativeLobbyScroll.Bind(view.Page1);
        view.TipBtn.SetActive(false);view.箭头左.gameObject.SetActive(false);view.箭头右.gameObject.SetActive(false);
        view.BackBtn.gameObject.SetActive(false);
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
        view.bg1_1.SetActive(true);view.bg1_2.SetActive(false);Refresh();
    }
    private void ChooseBoss(int id)
    {
        var old=session.Lobby.Encounter;var definition=EncounterCatalog.Bosses.Single(d=>d.Boss.id==id);Choose(new EncounterSelection(id,old.Challenge && definition.Hard!=null));
    }
    private void Choose(EncounterSelection value)
    {
        if(!session.Host) {Plugin.Instance.Status="关卡由房主选择";return;}session.Lobby.SelectEncounter(value);
    }
    private void ToggleChallenge(bool value)
    {
        if(!session.Host) return;var current=session.Lobby.Encounter;Choose(new EncounterSelection(current.Boss,value));
    }
    private void Refresh()
    {
        revision=session.Lobby.Revision;bossScroll.Refresh();var selected=session.Lobby.Encounter;var definition=EncounterCatalog.Definition(selected);var mode=definition.Mode(selected.Challenge);
        view.ChallengeMode.SetIsOnWithoutNotify(selected.Challenge);view.ChallengeMode.interactable=session.Host && definition.Hard!=null;
        view.ChallengeMode1.color=definition.Hard!=null?Color.white:view.Grey;
        foreach(var entry in bosses) {entry.Bg.SetActive(entry.Value==selected.Boss);entry.Arrow.SetActive(entry.Value==selected.Boss);}
        NativeLobbyPage.Clear(view.Parent);stages.Clear();
        AddStage(-1,"整场战斗");
        for(var i=0;i<mode.stageNames.Count;i++) AddStage(mode.stageIndex[i],null,mode.stageNames[i]);
        NativeLobbyPage.Strip(view.Parent.gameObject);NativeLobbyPage.Reveal(view.Parent.gameObject);stageScroll.Refresh();
        foreach(var entry in stages) {entry.Bg.SetActive(entry.Value==selected.Stage);entry.Arrow.SetActive(entry.Value==selected.Stage);}
        Plugin.Instance.Status=EncounterCatalog.Caption(selected)+(session.Host?" · 立即启程进入配装":" · 由房主选择");
    }
    private void AddStage(int stage,string? caption,int text=0)
    {
        var root=Object.Instantiate(view.Prefab,view.Parent);root.name="CoopStage-"+stage;var original=root.GetComponent<PracticeButton>();
        if(caption==null) original.Text.UpdateTrans(text);else NativeLobbyPage.PlainText(original.Text,caption,font);
        stages.Add((root,original.Bg,original.Arrow,stage));NativeLobbyPage.Bind(root,()=>{var old=session.Lobby.Encounter;Choose(new EncounterSelection(old.Boss,old.Challenge,stage));},()=>Focus(root));
    }
    private void Focus(GameObject target)
    {
        var boss=bosses.FindIndex(e=>e.Root==target);column=boss>=0?1:0;index=boss>=0?boss:stages.FindIndex(e=>e.Root==target);
        foreach(var entry in bosses.Concat(stages)) entry.Arrow.SetActive(entry.Root==target);
    }
    private void Confirm() {if(session.Host) session.Lobby.EnterEquipment();}
    private void Subscribe()
    {
        InputMgr.SouthD+=Activate;InputMgr.WestD+=Challenge;InputMgr.HAction+=Horizontal;InputMgr.VAction+=Vertical;InputMgr.HActionLong+=Horizontal;InputMgr.VActionLong+=Vertical;subscribed=true;
    }
    private void Unsubscribe()
    {
        if(!subscribed) return;subscribed=false;InputMgr.SouthD-=Activate;InputMgr.WestD-=Challenge;InputMgr.HAction-=Horizontal;InputMgr.VAction-=Vertical;InputMgr.HActionLong-=Horizontal;InputMgr.VActionLong-=Vertical;
    }
    private void Challenge(float value) {if(view.ChallengeMode.interactable) ToggleChallenge(!session.Lobby.Encounter.Challenge);}
    private void Horizontal(int dir) {if(dir!=0) {column=dir>0?1:0;index=0;departFocus=false;}}
    private void Vertical(int dir)
    {
        if(dir==0) return;var count=column==1?bosses.Count:stages.Count;
        if(departFocus) {departFocus=false;index=Math.Max(0,count-1);return;}
        if(dir<0 && index>=count-1) {departFocus=true;view.Depart.GetComponent<NativeLobbyClick>().OnPointerEnter(null!);return;}
        index=(index-dir+count)%count;
        {var item=column==1?bosses[index]:stages[index];(column==1?bossScroll:stageScroll).Select(index);item.Root.GetComponent<NativeLobbyClick>().Hover?.Invoke();}
    }
    private void Activate(float value)
    {
        // InputMgr delegates can still fire after the page was torn down (leaving a battle rebuilds
        // the room and the old rows are destroyed first). Touching a destroyed row threw a
        // NullReferenceException from inside the input callback.
        if(this==null || !Built) return;
        if(departFocus) {Confirm();return;}
        var list=column==1?bosses:stages;
        if(index>=list.Count) return;
        var row=list[index].Root;
        if(row==null) return;
        var click=row.GetComponent<NativeLobbyClick>();
        if(click!=null) click.Activate();
    }
    private void Update() {if(session.InBattle || NetworkSession.Instance!=session) {Hide();return;}if(Built) {status.text=Plugin.Instance.Status;if(revision!=session.Lobby.Revision) Refresh();}}
}
