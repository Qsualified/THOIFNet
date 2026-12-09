using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace THOIFNet;

[HarmonyPatch]
internal sealed class CoopPauseMenu : MonoBehaviour
{
    private const int SettingsPage=5;
    private static readonly AccessTools.FieldRef<PausePanel,List<SoraButton>> current=AccessTools.FieldRefAccess<PausePanel,List<SoraButton>>("m_CurBtns");
    private static readonly AccessTools.FieldRef<PausePanel,int> cursor=AccessTools.FieldRefAccess<PausePanel,int>("m_CurIndexY");
    private static readonly Action<PausePanel,int> move=AccessTools.MethodDelegate<Action<PausePanel,int>>(AccessTools.Method(typeof(PausePanel),"MoveV"));
    private static Sprite? normalArt, selectedArt, pressedArt;
    private static bool preparing;
    private PausePanel panel=null!;
    private SoraButton template=null!, resolution=null!, tab=null!, returnCamp=null!;
    private Image tabImage=null!;
    private TransText tabLabel=null!;
    private Action<CallMode> resolutionEnter=null!;
    private Vector2 keyPosition, resolutionPosition;
    private RectTransform settings=null!;
    private TransText status=null!;
    private readonly TransText[] visualLabels=new TransText[PlayerMarkers.SettingKeys.Length];
    private readonly List<SoraButton> choices=new();
    private GameObject[] hidden=Array.Empty<GameObject>();

    internal static void PrepareWhileLoading()
    {
        if(preparing || Plugin.Instance.Room is not {} room || Plugin.Instance.LeavingRoom ||
            !LoadingPanel.Instance.gameObject.activeInHierarchy ||
            PausePanel.m_Instance && PausePanel.m_Instance.GetComponent<CoopPauseMenu>()) return;
        Plugin.Instance.StartCoroutine(WarmPauseMenu(room));
    }

    private static IEnumerator WarmPauseMenu(NetworkSession room)
    {
        bool Loading()=>CoopSession.Active && ReferenceEquals(Plugin.Instance.Room,room) &&
            !Plugin.Instance.LeavingRoom && LoadingPanel.Instance.gameObject.activeInHierarchy;

        preparing=true;
        try
        {
            // Keep Unity texture decoding and UI cloning on the main thread, on separate loading frames.
            yield return null;
            if(!Loading()) yield break;
            if(!normalArt)
            {
                normalArt=LoadTabSprite("CoopSettings");
                yield return null;
                if(!Loading()) yield break;
            }
            if(!selectedArt)
            {
                selectedArt=LoadTabSprite("CoopSettingsSelected");
                yield return null;
                if(!Loading()) yield break;
            }
            if(!pressedArt)
            {
                pressedArt=LoadTabSprite("CoopSettingsPressed");
                yield return null;
                if(!Loading()) yield break;
            }
            // Do not force native Init and subscribe its input handlers earlier than the game does.
            var owner=PausePanel.m_Instance;
            if(owner && !owner.gameObject.activeInHierarchy) GetOrBuild(owner);
        }
        finally { preparing=false; }
    }

#if THOIFNET_TEST
    internal static bool TabArtPrepared=>normalArt && selectedArt && pressedArt;
#endif

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PausePanel),nameof(PausePanel.ShowPageTwo))]
    private static void AddSettingsTab(PausePanel __instance)
    {
        if(!CoopSession.Active || Plugin.Instance.Room==null) return;
        var menu=GetOrBuild(__instance);
        bool english=BaseSingleTon<SaveManager>.Instance.SettingData.CurrentLanguageId==LanguageId.English;
        menu.tabImage.color=english?Color.clear:Color.white;
        menu.tabLabel.gameObject.SetActive(english);
        menu.tabLabel.text=CoopText.Get("pause.coop");
        menu.ShowTab();
    }

    private static CoopPauseMenu GetOrBuild(PausePanel owner)
    {
        var menu=owner.GetComponent<CoopPauseMenu>();
        if(menu) return menu;
        menu=owner.gameObject.AddComponent<CoopPauseMenu>();
        menu.Build(owner);
        return menu;
    }

    private void Build(PausePanel owner)
    {
        panel=owner;
        template=panel.Page2Btns[3];
        resolution=panel.Page2Btns[4];
        resolutionEnter=resolution.EnterAction;
        var page=template.transform.parent;
        var art=(Normal:normalArt??=LoadTabSprite("CoopSettings"),Selected:selectedArt??=LoadTabSprite("CoopSettingsSelected"),
            Pressed:pressedArt??=LoadTabSprite("CoopSettingsPressed"));
        tab=Instantiate(template,page,false);
        tab.name="pause.coop";
        tab.gameObject.SetActive(false);
        DestroyImmediate(tab.Image);
        tab.Image=null;
        tab.RectTrans.anchorMin=tab.RectTrans.anchorMax=tab.RectTrans.pivot=new Vector2(.5f,.5f);
        tab.RectTrans.sizeDelta=art.Normal.rect.size;
        tab.gameObject.AddComponent<LayoutElement>().ignoreLayout=true;
        tabImage=tab.gameObject.AddComponent<Image>();
        tabImage.sprite=art.Normal;
        var pointer=(RectTransform)tab.Other.EnterIcon.transform;
        pointer.anchorMin=pointer.anchorMax=new Vector2(0,.5f);
        pointer.anchoredPosition=new Vector2(-14,0);
        pointer.GetComponent<Graphic>().raycastTarget=false;
        tab.EnterAction=mode=>{
            if(panel.m_PageIndex!=2 || CoopLobbyPage.NativeModalOpen) return;
            cursor(panel)=panel.Page2Btns.IndexOf(tab);
            tabImage.sprite=art.Selected;
            if(mode==CallMode.Mouse) move(panel,0);
        };
        tab.ExitAction=_=>tabImage.sprite=art.Normal;
        tab.DownAction=_=>tabImage.sprite=art.Pressed;
        tab.ClickAction=_=>{
            if(panel.m_PageIndex!=2 || UIMgr.NeedReturn(panel.gameObject) ||
                CoopLobbyPage.NativeModalOpen || Plugin.Instance.LeavingRoom || Plugin.Instance.LeaveFailed) return;
            AudioMgr.PlaySound(panel.ClickClip);
            Open();
        };

        tabLabel=Label(tab.transform);
        tabLabel.color=Color.white;
        tabLabel.fontStyle=FontStyle.Bold;
        tabLabel.alignment=TextAnchor.MiddleCenter;
        tabLabel.resizeTextForBestFit=true;
        tabLabel.resizeTextMinSize=24;
        tabLabel.resizeTextMaxSize=51;
        tabLabel.rectTransform.localScale=new Vector3(2,2,1);
        tabLabel.rectTransform.sizeDelta=new Vector2(248,76);
        var ink=tabLabel.GetComponent<Outline>();
        ink.effectColor=new Color32(33,47,73,255);
        ink.effectDistance=new Vector2(3.5f,-3.5f);
        var rim=tabLabel.gameObject.AddComponent<Outline>();
        rim.effectColor=Color.white;
        rim.effectDistance=new Vector2(1.5f,-1.5f);

        settings=new GameObject("CoopPauseSettings",typeof(RectTransform),typeof(LayoutElement)).GetComponent<RectTransform>();
        settings.SetParent(page,false);
        settings.GetComponent<LayoutElement>().ignoreLayout=true;
        settings.anchorMin=settings.anchorMax=settings.pivot=Vector2.zero;
        settings.anchoredPosition=Vector2.zero;
        settings.gameObject.SetActive(false);
        for(int i=0;i<visualLabels.Length;i++)
        {
            int index=i;
            var row=Row(settings,PlayerMarkers.SettingKeys[i],new Vector2(173,267-i*66),()=>{
                PlayerMarkers.ChangeSetting(index);
                RefreshVisuals();
            });
            visualLabels[i]=row.GetComponentInChildren<TransText>();
            choices.Add(row);
        }
        choices.Add(Row(settings,"lobby.savePerformance",new Vector2(173,3),()=>Performance.Save(true)));
        returnCamp=Row(settings,"pause.returnCamp",new Vector2(173,-63),()=>Plugin.Instance.Room!.RequestCampReturn());
        choices.Add(Row(settings,"lobby.leave",new Vector2(173,-129),()=>Plugin.Instance.ConfirmLeaveRoom()));
        choices.Add(Row(settings,"lobby.return",new Vector2(173,-195),Close));
        status=Label(settings);
        status.rectTransform.anchoredPosition=new Vector2(475,-195);
        status.rectTransform.sizeDelta=new Vector2(380,54);
        status.alignment=TextAnchor.MiddleRight;
        status.resizeTextForBestFit=true;
        status.resizeTextMinSize=16;
        status.resizeTextMaxSize=status.fontSize;
    }

    private static Sprite LoadTabSprite(string name)
    {
        var resource="THOIFNet.Art."+name+".png";
        using var stream=typeof(CoopPauseMenu).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException("Missing embedded resource "+resource);
        using var bytes=new MemoryStream();
        stream.CopyTo(bytes);
        var texture=new Texture2D(2,2,TextureFormat.RGBA32,false){wrapMode=TextureWrapMode.Clamp};
        if(!texture.LoadImage(bytes.ToArray(),true)) throw new InvalidDataException("Invalid PNG resource "+resource);
        var sprite=Sprite.Create(texture,new Rect(0,0,texture.width,texture.height),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect);
        sprite.name=name;
        return sprite;
    }

    private void ShowTab()
    {
        if(panel.Page2Btns.Contains(tab)) return;
        var left=template.RectTrans;
        var right=resolution.RectTrans;
        var page=left.parent;
        keyPosition=left.anchoredPosition;
        resolutionPosition=right.anchoredPosition;
        // Leave room for the native focus arrow between the illustrated buttons.
        left.anchoredPosition-=new Vector2(150,0);
        right.anchoredPosition+=new Vector2(88,0);
        var leftEdge=left.TransformPoint(new Vector2(left.rect.xMax,left.rect.center.y));
        var rightEdge=right.TransformPoint(new Vector2(right.rect.xMin,right.rect.center.y));
        tab.RectTrans.localPosition=page.InverseTransformPoint(
            (leftEdge+rightEdge)*.5f);
        tab.RectTrans.localRotation=left.localRotation;
        panel.Page2Btns.Insert(4,tab);
        // The native mouse callback captures the original slot number at initialization.
        resolution.EnterAction=mode=>{
            cursor(panel)=panel.Page2Btns.IndexOf(resolution);
            if(mode==CallMode.Mouse) move(panel,0);
        };
        tab.gameObject.SetActive(true);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PausePanel),"MoveH")]
    private static bool MoveSettingsRow(PausePanel __instance,int dir)
    {
        if(__instance.m_PageIndex!=2 || __instance.Page2Btns.Count!=6 || cursor(__instance)<3) return true;
        var game=BaseMonoSingleTon<GameManager>.Instance;
        if(UIMgr.NeedReturn(__instance.gameObject) || CoopLobbyPage.NativeModalOpen ||
            game.IsShow(PanelEnum.符卡配置界面) || game.IsShow(PanelEnum.局内装配界面) ||
            game.IsShow(PanelEnum.按键设置界面) || game.IsShow(PanelEnum.分辨率设置界面) || game.IsShow(PanelEnum.其他设置界面)) return false;
        cursor(__instance)=Mathf.Clamp(cursor(__instance)+dir,3,game.Switch?4:5);
        move(__instance,0);
        return false;
    }

    private TransText Label(Transform parent)
    {
        var prototype=DynamicPanel.Instance.ComfirmTip;
        var nativeOutline=panel.Name.GetComponent<Outline>();
        var label=Instantiate(prototype,parent,false);
        label.transId=0;
        label.UpdateTrans(Array.Empty<TransContent>());
        label.color=panel.Name.color;
        var outline=label.gameObject.AddComponent<Outline>();
        outline.effectColor=nativeOutline.effectColor;
        outline.effectDistance=nativeOutline.effectDistance;
        outline.useGraphicAlpha=nativeOutline.useGraphicAlpha;
        label.raycastTarget=false;
        label.alignment=TextAnchor.MiddleLeft;
        label.rectTransform.anchorMin=label.rectTransform.anchorMax=new Vector2(.5f,.5f);
        label.rectTransform.pivot=new Vector2(.5f,.5f);
        label.rectTransform.anchoredPosition=Vector2.zero;
        label.rectTransform.localScale=Vector3.one;
        label.gameObject.SetActive(true);
        return label;
    }

    private SoraButton Row(Transform parent,string key,Vector2 position,Action action)
    {
        var row=Instantiate(template,parent,false);
        row.name=key;
        row.RectTrans.pivot=new Vector2(.5f,.5f);
        row.RectTrans.anchorMin=row.RectTrans.anchorMax=new Vector2(.5f,.5f);
        row.RectTrans.anchoredPosition=position;
        row.RectTrans.localScale=Vector3.one;
        row.RectTrans.sizeDelta=new Vector2(590,63);
        row.gameObject.AddComponent<LayoutElement>().ignoreLayout=true;
        DestroyImmediate(row.GetComponent<EventTrigger>());
        // The native button uses an illustrated label. Keep its selection arrow and replace the label.
        row.GetComponent<Graphic>().color=Color.clear;
        row.Image=null;
        var pointer=(RectTransform)row.Other.EnterIcon.transform;
        pointer.anchorMin=pointer.anchorMax=new Vector2(0,.5f);
        pointer.anchoredPosition=new Vector2(-10,0);
        pointer.localScale=new Vector3(-.38f,.38f,1);
        var label=Label(row.transform);
        label.rectTransform.sizeDelta=row.RectTrans.sizeDelta;
        row.ClickAction=_=>{
            if(panel.m_PageIndex!=SettingsPage || UIMgr.NeedReturn(panel.gameObject) ||
                CoopLobbyPage.NativeModalOpen || Plugin.Instance.LeavingRoom || Plugin.Instance.LeaveFailed) return;
            AudioMgr.PlaySound(panel.ClickClip);
            action();
        };
        NativeLobbyPage.Bind(row.gameObject,()=>{},()=>{
            if(panel.m_PageIndex!=SettingsPage || CoopLobbyPage.NativeModalOpen) return;
            cursor(panel)=current(panel).IndexOf(row);
            move(panel,0);
        });
        // Native sprite loading can resize the original button image beyond the row.
        foreach(var graphic in row.GetComponentsInChildren<Graphic>(true))
            graphic.raycastTarget=graphic==label;
        return row;
    }

    private void RefreshVisuals()
    {
        for(int i=0;i<visualLabels.Length;i++) visualLabels[i].text=PlayerMarkers.SettingLabel(i);
    }

    private void Open()
    {
        status.text="";
        var page=tab.transform.parent;
        hidden=page.Cast<Transform>().Where(child=>child.gameObject.activeSelf).Select(child=>child.gameObject).ToArray();
        foreach(var child in hidden) child.SetActive(false);
        bool expedition=CoopSession.Hero is {Suspended:true};
        returnCamp.gameObject.SetActive(expedition);
        choices.Remove(returnCamp);
        // The game language may have changed since the controls were prepared.
        returnCamp.GetComponentInChildren<TransText>(true).text=CoopText.Get(returnCamp.name, "");
        for(int i=visualLabels.Length;i<choices.Count;i++)
        {
            var row=choices[i];
            row.GetComponentInChildren<TransText>(true).text=CoopText.Get(row.name, "");
        }
        if(expedition) choices.Insert(5,returnCamp);
        choices.Single(button=>button.name=="lobby.leave").RectTrans.anchoredPosition=new Vector2(173,expedition?-129:-63);
        choices[^1].RectTrans.anchoredPosition=new Vector2(173,expedition?-195:-129);
        panel.m_PageIndex=SettingsPage;
        current(panel)=choices;
        cursor(panel)=0;
        settings.gameObject.SetActive(true);
        RefreshVisuals();
        move(panel,0);
    }

    private void Close()
    {
        settings.gameObject.SetActive(false);
        foreach(var child in hidden) child.SetActive(true);
        hidden=Array.Empty<GameObject>();
        panel.m_PageIndex=2;
        current(panel)=panel.Page2Btns;
        cursor(panel)=panel.Page2Btns.IndexOf(tab);
        move(panel,0);
    }

    internal static void CloseSettings(PausePanel panel)
    {
        if(panel.m_PageIndex==SettingsPage) panel.GetComponent<CoopPauseMenu>().Close();
    }

    internal static void ReportSaved(string message)
    {
        if(PausePanel.m_Instance is {} panel && panel && panel.m_PageIndex==SettingsPage)
            panel.GetComponent<CoopPauseMenu>().status.text=message.StartsWith(CoopText.Get("performance.saved",""),StringComparison.Ordinal)
                ?CoopText.Get("lobby.diagnosticsSaved"):message;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PausePanel),"Back")]
    private static bool Back(PausePanel __instance)
    {
        if(__instance.m_PageIndex!=SettingsPage) return true;
        if(!CoopLobbyPage.NativeModalOpen) CloseSettings(__instance);
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PausePanel),"XDown")]
    private static bool NoAbandonOnSettings(PausePanel __instance)=>__instance.m_PageIndex!=SettingsPage;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PausePanel),"HidePageTwo")]
    private static void HideSettingsTab(PausePanel __instance)
    {
        if(__instance.GetComponent<CoopPauseMenu>() is {} menu && menu) menu.RemoveTab();
    }

    private void RemoveTab()
    {
        if(!panel.Page2Btns.Remove(tab)) return;
        template.RectTrans.anchoredPosition=keyPosition;
        resolution.RectTrans.anchoredPosition=resolutionPosition;
        resolution.EnterAction=resolutionEnter;
        tab.gameObject.SetActive(false);
    }

    private void OnDisable()
    {
        if(panel.m_PageIndex==SettingsPage) Close();
        RemoveTab();
    }
}
