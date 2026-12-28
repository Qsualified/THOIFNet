using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Original prefab hierarchy and graphics; cooperative callbacks own interaction.
internal static class NativeLobbyPage
{
    internal static T Field<T>(object target,string name)=>(T)AccessTools.Field(target.GetType(),name).GetValue(target);
    internal static GameObject Root(string name,Transform parent)
    {
        var root=new GameObject(name,typeof(RectTransform),typeof(Canvas),typeof(CanvasScaler),typeof(GraphicRaycaster),typeof(Image));root.SetActive(false);root.transform.SetParent(Plugin.Instance.transform,false);
        var rect=(RectTransform)root.transform;rect.anchorMin=Vector2.zero;rect.anchorMax=Vector2.one;rect.offsetMin=rect.offsetMax=Vector2.zero;
        root.GetComponent<Image>().color=Color.clear;var canvas=root.GetComponent<Canvas>();canvas.renderMode=RenderMode.ScreenSpaceOverlay;canvas.sortingOrder=300;var scaler=root.GetComponent<CanvasScaler>();scaler.uiScaleMode=CanvasScaler.ScaleMode.ScaleWithScreenSize;scaler.referenceResolution=new Vector2(1920,1080);scaler.matchWidthOrHeight=.5f;return root;
    }
    internal static void SetModalLayer(Canvas canvas,bool modal)
    {
        if(modal)
        {
            var native=DynamicPanel.Instance.GetComponentInParent<Canvas>().rootCanvas;
            canvas.renderMode=native.renderMode;
            canvas.worldCamera=native.worldCamera;
            canvas.sortingOrder=native.sortingOrder-1;
        }
        else
        {
            canvas.renderMode=RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder=300;
        }
    }
    internal static void Strip(GameObject root)
    {
        foreach(var button in root.GetComponentsInChildren<Button>(true)) {button.onClick=new Button.ButtonClickedEvent();button.enabled=false;}
        foreach(var trigger in root.GetComponentsInChildren<EventTrigger>(true)) Object.DestroyImmediate(trigger);
        foreach(var script in root.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if(script==null || script.GetType().Assembly!=typeof(Player).Assembly || script is TransImage || script is TransText || script is KeyTip || script is InputTipTool) continue;
            if(script is FuKaDaoJuPanel || script is CompassPanel || script is SoraButton || script is SoraViewScoree) script.enabled=false;
            else Object.DestroyImmediate(script);
        }
        foreach(var group in root.GetComponentsInChildren<CanvasGroup>(true)) {group.alpha=1;group.interactable=true;group.blocksRaycasts=true;}
        foreach(var animator in root.GetComponentsInChildren<Animator>(true)) animator.updateMode=AnimatorUpdateMode.UnscaledTime;
    }
    internal static NativeLobbyClick Bind(GameObject target,Action click,Action? hover=null)
    {
        var graphic=target.GetComponent<Graphic>();if(graphic!=null) graphic.raycastTarget=true;
        foreach(var label in target.GetComponentsInChildren<Text>(true)) label.raycastTarget=true;
        var ui=target.GetComponent<NativeLobbyClick>()??target.AddComponent<NativeLobbyClick>();ui.Click=click;ui.Hover=hover;ui.Native=target.GetComponent<SoraButton>();
        var button=target.GetComponent<Button>();if(button!=null) {button.onClick=new Button.ButtonClickedEvent();button.enabled=false;}
        return ui;
    }
    internal static void Reveal(GameObject root)
    {
        foreach(var group in root.GetComponentsInChildren<CanvasGroup>(true)) group.alpha=1;
    }
    internal static Text PlainText(TransText original,string text,Font font)
    {
        var target=original.gameObject;var size=original.fontSize;var alignment=original.alignment;var color=original.color;
        Object.DestroyImmediate(original);var label=target.AddComponent<Text>();label.font=font;label.fontSize=size;label.alignment=alignment;label.color=color;label.text=text;label.raycastTarget=false;return label;
    }
    internal static void Clear(Transform parent) {for(var i=parent.childCount-1;i>=0;i--) Object.DestroyImmediate(parent.GetChild(i).gameObject);}
}
internal sealed class NativeLobbyClick : MonoBehaviour,IPointerClickHandler,IPointerEnterHandler,IPointerExitHandler,ISubmitHandler,ISelectHandler
{
    internal Action Click=null!;
    internal Action? Hover;
    internal SoraButton? Native;
    internal void Activate() {Native?.Down();Native?.Click();Click();}
    public void OnPointerClick(PointerEventData e) {if(e.button==PointerEventData.InputButton.Left) Activate();}
    public void OnPointerEnter(PointerEventData e) {Native?.Enter();Hover?.Invoke();}
    public void OnPointerExit(PointerEventData e)=>Native?.Exit();
    public void OnSubmit(BaseEventData e)=>Activate();
    public void OnSelect(BaseEventData e)=>Hover?.Invoke();
}

internal sealed class NativeLobbyScroll : MonoBehaviour,IScrollHandler,IBeginDragHandler,IDragHandler
{
    private SoraViewScoree view=null!;
    private float start,mouse;
    private int count;
    private bool dragging;
    internal static NativeLobbyScroll Bind(SoraViewScoree source)
    {
        var controller=source.DragRange.GetComponent<NativeLobbyScroll>()??source.DragRange.AddComponent<NativeLobbyScroll>();controller.view=source;
        source.Slider.onValueChanged=new Slider.SliderEvent();source.Slider.onValueChanged.AddListener(_=>source.OnValueChanged());controller.Refresh();return controller;
    }
    internal void Refresh() => Refresh(view.TargetTrans.childCount);
    internal void Refresh(int activeCount)
    {
        dragging=false;count=activeCount;view.Range=new Vector2(view.InitialY,Mathf.Max(view.InitialY,view.InitialY+(count-view.StartMoveIndex)*view.RangeYPerItem));
        view.Value=0;view.Slider.interactable=count>view.ShowCount;foreach(var item in view.NeedHide) item.SetActive(count>view.ShowCount);
    }
    internal void Select(int index)=>view.Value=Mathf.Clamp01((index-view.StartMoveIndex+1f)/Mathf.Max(1,count-view.StartMoveIndex));
    public void OnScroll(PointerEventData e)=>view.Value=Mathf.Clamp01(view.Value-e.scrollDelta.y*view.ScrollSensitivity);
    public void OnBeginDrag(PointerEventData e) {dragging=true;start=view.Value;mouse=e.position.y;}
    public void OnDrag(PointerEventData e)
    {if(dragging) view.Value=Mathf.Clamp01(start+(e.position.y-mouse)*view.DragSensitivity);}
}

// Original ImageEx is async void and writes after its target is destroyed. Cooperative
// pages cancel superseded/closed image requests, while preserving native sizing/localization.
[HarmonyPatch(typeof(ImageEx),nameof(ImageEx.SetSpriteAsync))]
internal static class NativeLobbyImages
{
    private static bool Prefix(Image image,string spritePath,bool fullPath,AssetLoadType loadType)
    {
        if(image==null) return true;
        // Scene and reward pages can disappear before their original sprite loads.
        bool heroView=CoopSession.HeroHooksActive && (fullPath || DataMgr.AssetPathDic.ContainsKey(spritePath));
        bool bossView=image.GetComponentInParent<EquipmentUI>(true)!=null ||
            image.GetComponentInParent<EncounterUI>(true)!=null;
        if(!heroView && !bossView && image.GetComponentInParent<CoopLobbyPage>(true)==null) return true;
        var request=image.GetComponent<NativeLobbyImage>()??image.gameObject.AddComponent<NativeLobbyImage>();
        if(bossView) request.LoadPinned(image,spritePath,fullPath);
        else request.Load(image,spritePath,fullPath,loadType);
        return false;
    }
}
internal sealed class NativeLobbyImage : MonoBehaviour
{
    private uint revision;
    private AsyncOperationHandle<Sprite> displayed,pending;
    private string? requestedPath,displayedPath;

    internal async void LoadPinned(Image image,string key,bool full)
    {
        var path=full?key:DataMgr.AssetPathDic[key];
        if(path.Contains("4K")) path=ToolFun.Get1K2K4KPath(path);
        path=ToolFun.GetCurLanguagePath(ToolFun.Get1K2K4KPath(path.GetTransSpritePath()));
        if(pending.IsValid() && requestedPath==path) return;
        var current=++revision;
        if(pending.IsValid()) Addressables.Release(pending);
        pending=default;
        if(displayedPath==path && displayed.IsValid() && image.sprite && image.sprite==displayed.Result) return;
        requestedPath=path;
        var load=pending=Addressables.LoadAssetAsync<Sprite>(path);
        if(!load.IsDone) await load.Task;
        if(this==null || image==null || current!=revision) return;
        pending=default;
        if(!load.IsValid()) return;
        if(load.Status!=AsyncOperationStatus.Succeeded)
        {
            Plugin.Log.LogError("Lobby image load failed: "+path+" "+load.OperationException);
            Addressables.Release(load);
            return;
        }
        image.sprite=load.Result;
        if(displayed.IsValid()) Addressables.Release(displayed);
        displayed=load;displayedPath=path;
        if((image.type==Image.Type.Simple || image.type==Image.Type.Filled) && image.rectTransform.anchorMax-image.rectTransform.anchorMin==Vector2.zero)
            image.SetNativeSize();
    }

    private void OnDestroy()
    {
        revision++;
        if(pending.IsValid()) Addressables.Release(pending);
        if(displayed.IsValid()) Addressables.Release(displayed);
    }

    private bool waitingCardArt,wasEnabled;
    internal async void Load(Image image,string key,bool full,AssetLoadType type)
    {
        var current=++revision;var path=full?key:DataMgr.AssetPathDic[key];
        var load=AssetUtil.LoadSpriteAsync(path.Contains("4K")?ToolFun.Get1K2K4KPath(path):path,type);
        if(!load.IsCompleted && !waitingCardArt && CoopSession.HeroHooksActive &&
            (image.name=="名字" || image.name=="图标") && image.GetComponentInParent<AwardPanel1>(true))
        {
            wasEnabled=image.enabled;
            waitingCardArt=true;
            image.enabled=false;
        }
        try
        {
            var sprite=await load;
            if(!this || !image || current!=revision) return;
            image.sprite=sprite;
            if(sprite && (image.type==Image.Type.Simple || image.type==Image.Type.Filled) &&
                image.rectTransform.anchorMax-image.rectTransform.anchorMin==Vector2.zero) image.SetNativeSize();
        }
        catch(Exception error)
        {
            if(!this || !image || current!=revision) return;
            image.sprite=null;
            if(error is not OperationCanceledException)
                Plugin.Log.LogWarning("Lobby image load failed: "+path+" "+error.Message);
        }
        finally
        {
            // ArtReady gates all reward choices. Only the latest load may
            // unlock this image, even when a scene change cancels its request.
            if(this && image && current==revision && waitingCardArt)
            {
                image.enabled=wasEnabled;
                waitingCardArt=false;
            }
        }
    }
}

