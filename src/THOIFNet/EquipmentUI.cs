using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed class EquipmentUI : MonoBehaviour
{
    internal static EquipmentUI? Instance;
    private static int generation;
    private static EquipmentUI? cached;
    private static AsyncOperationHandle<GameObject> pendingBook;
    private GameObject itemsPage=null!,spellsPage=null!;
    private AsyncOperationHandle<GameObject> prefabLoad;
    private AsyncOperationHandle<Sprite> helpLoad;
    private static readonly Action<FuKaDaoJuPanel> initialize=AccessTools.MethodDelegate<Action<FuKaDaoJuPanel>>(AccessTools.Method(typeof(FuKaDaoJuPanel),"InitItem"));
    private NetworkSession session=null!;
    private FuKaDaoJuPanel book=null!;
    internal PlayerData Data=null!;
    private readonly List<EquipmentCard> cards=new List<EquipmentCard>();
    private uint revision;
    private int focus;
    private EquipmentCard? hovered;
    private bool subscribed,propsPage=true,lastReady,modal;
    private static bool loading;
    private int footer=-1;
    private NativeLobbyClick confirmButton=null!;
    private GameObject? help;
    internal bool HelpOpen=>help!=null;
    private TransImage confirmImage=null!;
    private Text cancelLabel=null!;
    internal bool ReadOnly=>session.Editing?session.Submitted:session.Lobby.Ready[session.Lobby.Local];
    internal bool Built;
    internal bool CanInteract=>this && Built && Instance==this && NetworkSession.Instance==session &&
        (session.Editing || !session.InBattle && !session.Lobby.Selecting) && !CoopLobbyPage.NativeModalOpen;
    internal static void Prewarm()
    {
        if(cached || loading || pendingBook.IsValid()) return;
        var location=UIMgr.Instance.获取挂载点和资源路径(PanelEnum.符卡配置界面);
        pendingBook=EquipmentVisuals.BeginPrefabLoad(location.Path);
    }
    internal static void Show(NetworkSession network)
    {
        if(Instance!=null || loading) return;
        EncounterUI.Hide();
        if(cached && cached!.session==network)
        {
            Instance=cached;
            cached.Open();
            return;
        }
        if(cached) Release();
        loading=true;Plugin.Instance.StartCoroutine(Create(network,++generation));
    }
    // Same early-exit trap as the encounter page: aborting left loading set, so the book could never
    // be opened again and the main menu stayed hidden.
    private static void Abort(int token)
    {
        if(token!=generation) return;
        loading=false;
    }
    internal static void Hide()
    {
        generation++;loading=false;
        var page=Instance;Instance=null;
        if(!page) return;
        EquipmentCard.ResetDrag();
        page!.Unsubscribe();page.CloseHelp();
        page.book.FollowImage.gameObject.SetActive(false);
        if(EventSystem.current && EventSystem.current.currentSelectedGameObject is GameObject selected && selected && selected.transform.IsChildOf(page.transform))
            EventSystem.current.SetSelectedGameObject(null);
        page.gameObject.SetActive(false);
        if(!page.Built) Object.Destroy(page.gameObject);
        else page.Built=false;
    }
    internal static void Release()
    {
        Hide();
        if(pendingBook.IsValid()) Addressables.Release(pendingBook);
        pendingBook=default;
        if(cached) Object.Destroy(cached!.gameObject);
        cached=null;
    }
    private void OnDestroy()
    {
        Unsubscribe();
        if(helpLoad.IsValid()) Addressables.Release(helpLoad);
        Object.Destroy(Data);
        if(prefabLoad.IsValid()) Addressables.Release(prefabLoad);
    }
    private void Open()
    {
        gameObject.SetActive(true);
        cancelLabel.text=session.Editing?"等待队友":"取消确认";
        if(hovered!=null && hovered.Slot<0)
        {
            var old=hovered.Id;
            var key=old<30?DataMgr.SpellCardDic[old].iconNormal:DataMgr.PropsDic[old].iconNormal;
            hovered.GetComponentInChildren<TransImage>(true).SetSpriteAsync(ToolFun.PathAdd(DataMgr.AssetPathDic[key],"大0"),true);
        }
        hovered=null;focus=0;
        foreach(var slot in book.m_Line1.Concat(book.m_Line2)) slot.transform.GetChild(0).GetChild(0).gameObject.SetActive(false);
        book.InfoParent.SetActive(false);
        Page(true);Refresh();RefreshReady();FocusFooter(-1);
        foreach(var scroll in book.GetComponentsInChildren<ScrollRect>(true))
        {
            scroll.StopMovement();scroll.verticalNormalizedPosition=1;
        }
        Subscribe();Built=true;
    }
    private static IEnumerator Create(NetworkSession network,int token)
    {
        var location=UIMgr.Instance.获取挂载点和资源路径(PanelEnum.符卡配置界面);
        var load=pendingBook.IsValid()?pendingBook:EquipmentVisuals.BeginPrefabLoad(location.Path);
        pendingBook=default;
        while(token==generation && !load.IsDone) yield return null;
        if(token!=generation || network.InBattle && !network.Editing || NetworkSession.Instance!=network)
        {Addressables.Release(load);Abort(token);yield break;}
        if(load.Status!=AsyncOperationStatus.Succeeded)
        {
            Plugin.Log.LogError("Equipment page asset failed: "+load.OperationException);
            Addressables.Release(load);
            Abort(token);
            if(network.Editing) network.CancelBattleBook();
            else network.SelectionLoadFailed();
            yield break;
        }
        var prefab=load.Result;
        var root=NativeLobbyPage.Root("THOIFNet-Equipment",location.Parent);
        var controller=root.AddComponent<EquipmentUI>();Instance=controller;controller.session=network;controller.prefabLoad=load;
        var clone=Object.Instantiate(prefab,root.transform);clone.name="NativeEquipmentBook";clone.SetActive(true);
        controller.book=clone.GetComponent<FuKaDaoJuPanel>();
        controller.itemsPage=clone.transform.Find("右侧页面/右侧UI道具页").gameObject;
        controller.spellsPage=clone.transform.Find("右侧页面/右侧UI符卡页").gameObject;
        controller.Data=Object.Instantiate(BaseMonoSingleTon<GameManager>.Instance.InitData);controller.book.Data=controller.Data;
        controller.SetData();controller.book.UnloackedBadge=true;
        controller.book.transform.Find("教学").gameObject.SetActive(true);controller.book.Mask.SetActive(false);controller.book.FollowImage.gameObject.SetActive(false);
        controller.book.标题.anchoredPosition=new Vector2(controller.book.解锁吧唧后的符卡标题的X坐标,controller.book.标题.anchoredPosition.y);
        controller.book.标题背景.anchoredPosition=new Vector2(controller.book.解锁吧唧后的符卡标题的X坐标,controller.book.标题背景.anchoredPosition.y);
        AccessTools.Field(typeof(FuKaDaoJuPanel),"m_StartPosY").SetValue(controller.book,NativeLobbyPage.Field<RectTransform>(controller.book,"m_NormalKnapsackParant").anchoredPosition.y);
        AccessTools.Field(typeof(FuKaDaoJuPanel),"m_StartPosY1").SetValue(controller.book,NativeLobbyPage.Field<RectTransform>(controller.book,"m_BadgeKnapsackParant").anchoredPosition.y);
        initialize(controller.book);
        // Fit twelve native markers into the space occupied by the original ten.
        foreach(var field in new[]{"m_MaxStrengthParent","m_CurrentStrengthParent"})
        {
            var row=NativeLobbyPage.Field<RectTransform>(controller.book,field);
            float scale=(float)row.childCount/EquipmentCatalog.StrengthLimit;
            row.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,row.rect.width/scale);
            row.localScale*=scale;
            while(row.childCount<EquipmentCatalog.StrengthLimit)
                Object.Instantiate(row.GetChild(0),row);
        }
        var propContent=NativeLobbyPage.Field<RectTransform>(controller.book,"m_DaoJuRect");var spellContent=NativeLobbyPage.Field<RectTransform>(controller.book,"m_FukaRect");
        propContent.sizeDelta=new Vector2(propContent.sizeDelta.x,(Mathf.CeilToInt(EquipmentCatalog.Weapons.Length/4f)+Mathf.CeilToInt(EquipmentCatalog.Items.Length/4f))*controller.book.Line+controller.book.Offset111);
        spellContent.sizeDelta=new Vector2(spellContent.sizeDelta.x,(Mathf.CeilToInt(EquipmentCatalog.Spells.Length/4f)+Mathf.CeilToInt(EquipmentCatalog.Badges.Length/4f))*controller.book.Line+controller.book.Offset111);
        controller.BindCards();controller.BindControls();NativeLobbyPage.Strip(clone);
        root.SetActive(true);
        yield return null;
        // Second async boundary: this frame can be pending when a host return/leave tears the page
        // down (Hide destroys the root that owns `clone`). Reveal walks the clone's hierarchy, so a
        // superseded build must stop here instead of dereferencing the destroyed copy. Abort is
        // already token-guarded, so cancelling here never clears the current generation's loading
        // flag or restores the menu over a page that now belongs to someone else.
        if(token!=generation || Instance!=controller) {Abort(token);yield break;}
        if(!controller)
        {
            Abort(token);
            if(NetworkSession.Instance==network)
            {
                if(network.Editing) network.CancelBattleBook();
                else network.SelectionLoadFailed();
            }
            yield break;
        }
        NativeLobbyPage.Reveal(clone);cached=controller;controller.Open();loading=false;
#if THOIFNET_TEST
        if(Plugin.Isolated) DiagnosticsView(root,"equipment-hierarchy.json");
#endif
    }
#if THOIFNET_TEST
    internal static void DiagnosticsView(GameObject root,string name)
    {
        System.IO.File.WriteAllText(System.IO.Path.Combine(Plugin.SaveDirectory,name),Newtonsoft.Json.JsonConvert.SerializeObject(root.GetComponentsInChildren<Transform>(true).Select(t=>new {t.name,Path=Path(t,root.transform),t.gameObject.activeSelf,t.gameObject.activeInHierarchy,Position=t.position.ToString(),LocalPosition=t.localPosition.ToString(),Scale=t.localScale.ToString(),Rect=t is RectTransform r?r.rect.ToString():"",Graphics=t.GetComponents<Graphic>().Select(g=>new {g.raycastTarget,g.canvasRenderer.cull,Color=g.color.ToString()}).ToArray(),Animations=t.GetComponents<Animator>().Select(a=>new{Clips=a.runtimeAnimatorController.animationClips.Select(c=>c.name).ToArray(),State=a.GetCurrentAnimatorStateInfo(0).normalizedTime}).ToArray(),Components=t.GetComponents<Component>().Where(c=>c!=null).Select(c=>c.GetType().Name).ToArray()}),Newtonsoft.Json.Formatting.Indented));
    }
    private static string Path(Transform t,Transform root) {var path=t.name;while(t!=root) {t=t.parent;path=t.name+"/"+path;}return path;}
#endif
    // Only the equipped slots change while this book is open.
    private readonly List<Prop> inventory=EquipmentCatalog.Weapons.Concat(EquipmentCatalog.Items)
        .Concat(EquipmentCatalog.Badges).Select(r=>r.id).Concat(EquipmentCatalog.Spells.Select(r=>r.id))
        .Select((id,i)=>new Prop(id,-50000-i)).ToList();

    private void SetData()
    {
        EquipmentCatalog.Apply(Data,session.Lobby.LocalChoice,session.Lobby.Local+1,inventory);
        if(CoopSession.CampOverlay)
        {
            // The book reads the native HeroMode flag while its camp backdrop is live.
            Data.PropSlotCountHero=Data.PropSlotCountMain;
            Data.SpellCardSlotCountHero=Data.SpellCardSlotCountMain;
            Data.CurEquipPropsHero=Data.CurEquipPropsMain;
            Data.CurEquipSpellCardsHero=Data.CurEquipSpellCardsMain;
            Data.m_PropsAndSpellCardsHero=Data.m_PropsAndSpellCardsMain;
        }
    }
    private void BindCards()
    {
        for(var i=0;i<book.m_Line1.Count;i++) BindCard(book.m_Line1[i],i,-1);
        for(var i=0;i<book.m_Line2.Count;i++) BindCard(book.m_Line2[i],10+i,-1);
        foreach(var name in new[]{"m_ShengJiItemParent","m_PropItemParent","m_SpellCardItemParent","m_BadgeItemParent"})
            foreach(Transform t in NativeLobbyPage.Field<RectTransform>(book,name)) BindCard(t.gameObject,-1,int.Parse(t.name));
    }
    private void BindCard(GameObject target,int slot,int id)
    {
        var card=target.AddComponent<EquipmentCard>();card.UI=this;card.Slot=slot;card.Id=id;cards.Add(card);
        if(slot<0) {foreach(Transform child in target.transform) if(child.name!="item") child.gameObject.SetActive(false);foreach(Transform child in target.transform.Find("item")) child.gameObject.SetActive(false);}
        var button=target.GetComponentInChildren<Button>(true);if(button!=null) button.onClick=new Button.ButtonClickedEvent();
    }
    private void BindControls()
    {
        var confirm=book.transform.Find("书/确认按钮").gameObject;
        confirmButton=NativeLobbyPage.Bind(confirm,Confirm,()=>FocusFooter(0));
        confirmImage=confirm.GetComponent<TransImage>();
        var cancel=new GameObject("CancelConfirmation",typeof(RectTransform),typeof(Text),typeof(Outline));cancel.transform.SetParent(confirm.transform,false);
        cancelLabel=cancel.GetComponent<Text>();cancelLabel.font=NativeLobbyPage.Field<TransText>(book,"m_EffectIntroduce").font;cancelLabel.fontSize=72;cancelLabel.alignment=TextAnchor.MiddleCenter;cancelLabel.color=new Color(.08f,.19f,.30f);cancelLabel.raycastTarget=false;
        var labelRect=cancelLabel.rectTransform;labelRect.anchorMin=Vector2.zero;labelRect.anchorMax=Vector2.one;labelRect.offsetMin=labelRect.offsetMax=Vector2.zero;
        var outline=cancel.GetComponent<Outline>();outline.effectColor=Color.white;outline.effectDistance=new Vector2(5,-5);cancel.SetActive(false);
        var teaching=book.transform.Find("教学");
        var devices=teaching.gameObject.AddComponent<InputTipTool>();
        foreach(var name in new[]{"键鼠","手柄"})
        {
            var icon=teaching.Find("GameObject/"+name).gameObject;
            NativeLobbyPage.Bind(icon,OpenHelp);
            (name=="键鼠"?devices.KeyBoard:devices.Gamepad).Add(icon);
        }
        NativeLobbyPage.Bind(book.Prop.gameObject,()=>Page(true));NativeLobbyPage.Bind(book.SpellCard.gameObject,()=>Page(false));
    }
    private void Page(bool props) {propsPage=props;book.Prop.gameObject.SetActive(true);book.SpellCard.gameObject.SetActive(true);book.Order(props?1:0);book.ChangeRightPage(props,false);ApplyPage();}
    private void ApplyPage()
    {
        if(itemsPage.activeSelf!=propsPage) itemsPage.SetActive(propsPage);
        if(spellsPage.activeSelf==propsPage) spellsPage.SetActive(!propsPage);
    }
    private void Confirm()
    {
        if(!CanInteract) return;
        if(HelpOpen) {CloseHelp();return;}
        if(session.Submitted) return;
        AudioMgr.PlaySoundGP(book.ClickClip);
        if(session.Editing) session.SubmitBattleBook();
        else session.Lobby.ToggleReady();
        if(Built) {FocusFooter(0);RefreshReady();}
    }
    private void BackToBoss()
    {
        if(!CanInteract) return;
        if(HelpOpen) {CloseHelp();return;}
        if(session.Editing) {Confirm();return;}
        AudioMgr.PlaySoundGP(book.ClickClip);
        session.Lobby.ReturnSelection();
    }
    private void RefreshReady()
    {
        var value=ReadOnly;if(value!=lastReady) {lastReady=value;confirmImage.color=value?Color.clear:Color.white;cancelLabel.gameObject.SetActive(value);}
    }
    private void Subscribe()
    {
        InputMgr.SelectD+=HelpKey;InputMgr.EastD+=Back;InputMgr.StartD+=KeyboardBack;InputMgr.SouthD+=Equip;InputMgr.NorthD+=Unload;
        InputMgr.HAction+=MoveH;InputMgr.VAction+=MoveV;InputMgr.HActionLong+=MoveH;InputMgr.VActionLong+=MoveV;subscribed=true;
    }
    private void Unsubscribe()
    {
        if(!subscribed) return;subscribed=false;InputMgr.SelectD-=HelpKey;InputMgr.EastD-=Back;InputMgr.StartD-=KeyboardBack;InputMgr.SouthD-=Equip;InputMgr.NorthD-=Unload;
        InputMgr.HAction-=MoveH;InputMgr.VAction-=MoveV;InputMgr.HActionLong-=MoveH;InputMgr.VActionLong-=MoveV;
    }
    private void Back(float value)=>BackToBoss();
    private void KeyboardBack(float value) {if(InputMgr.IsKeyboard) BackToBoss();}
    private void Equip(float value) {if(!CanInteract) return;if(HelpOpen) {CloseHelp();return;}if(footer==0) Confirm();else if(cards.Count>0) Click(cards[focus]);}
    private void Unload(float value) {if(CanInteract && !HelpOpen && !ReadOnly && footer<0 && cards.Count>0) Remove(cards[focus]);}
    private void FocusFooter(int value)
    {
        footer=value;
        confirmImage.color=ReadOnly?Color.clear:value==0?new Color(1,.90f,.65f):Color.white;
        cancelLabel.color=value==0?new Color(.36f,.19f,.06f):new Color(.08f,.19f,.30f);
    }
    private void MoveH(int dir) {if(!CanInteract || HelpOpen || dir==0 || footer>=0) return;Move(dir);}
    private void HelpKey(float value) {if(!CanInteract) return;if(HelpOpen) CloseHelp();else OpenHelp();}
    internal void OpenHelp() {if(!HelpOpen) StartCoroutine(LoadHelp());}
    private IEnumerator LoadHelp()
    {
        var overlay=new GameObject("CoopEquipmentHelp",typeof(RectTransform),typeof(Image));help=overlay;overlay.transform.SetParent(transform,false);
        var rect=(RectTransform)overlay.transform;rect.anchorMin=Vector2.zero;rect.anchorMax=Vector2.one;rect.offsetMin=rect.offsetMax=Vector2.zero;
        var image=overlay.GetComponent<Image>();image.color=new Color(0,0,0,.8f);image.preserveAspect=true;NativeLobbyPage.Bind(overlay,CloseHelp);
        var path=ChangeScenePrucedure.GetPath(DataMgr.AssetPathDic[DynamicPanel.Instance.TeachPictures[1]]);
        var load=helpLoad=Addressables.LoadAssetAsync<Sprite>(path);
        var token=generation;
        while(token==generation && overlay==help && !load.IsDone) yield return null;
        if(token!=generation || overlay!=help) yield break;
        if(load.Status!=AsyncOperationStatus.Succeeded)
        {
            Plugin.Log.LogError("Equipment help asset failed: "+load.OperationException);
            CloseHelp();yield break;
        }
        image.sprite=load.Result;image.color=Color.white;
    }
    internal void CloseHelp()
    {
        if(help!=null) {help.SetActive(false);Object.Destroy(help);}
        help=null;
        if(helpLoad.IsValid()) Addressables.Release(helpLoad);
        helpLoad=default;
    }
    private void MoveV(int dir)
    {
        if(!CanInteract || HelpOpen || dir==0) return;
        if(ReadOnly || footer<0 && dir<0 && cards.Where(c=>c.gameObject.activeInHierarchy).ToList().IndexOf(cards[focus])>=cards.Count(c=>c.gameObject.activeInHierarchy)-4) {FocusFooter(0);return;}
        if(footer>=0) {FocusFooter(-1);var visible=cards.Where(c=>c.gameObject.activeInHierarchy).ToArray();if(visible.Length>0) Hover(visible[visible.Length-1]);return;}
        Move(-dir*4);
    }
    private void Move(int delta)
    {
        var visible=cards.Where(c=>c.gameObject.activeInHierarchy).ToArray();if(visible.Length==0) return;
        var index=Array.IndexOf(visible,cards[focus]);var next=visible[(Math.Max(0,index)+delta+visible.Length*4)%visible.Length];Hover(next);
        var scroll=next.GetComponentInParent<ScrollRect>();
        if(scroll!=null)
        {
            Canvas.ForceUpdateCanvases();var bounds=RectTransformUtility.CalculateRelativeRectTransformBounds(scroll.viewport,next.transform);var offset=bounds.min.y<scroll.viewport.rect.yMin?scroll.viewport.rect.yMin-bounds.min.y:bounds.max.y>scroll.viewport.rect.yMax?scroll.viewport.rect.yMax-bounds.max.y:0;
            scroll.content.anchoredPosition+=new Vector2(0,offset);
        }
    }
    internal void Hover(EquipmentCard card)
    {
        if(!CanInteract || HelpOpen || !card || !card.gameObject.activeInHierarchy) return;
        FocusFooter(-1);
        if(hovered!=null && hovered!=card && hovered.Slot<0)
        {
            var old=hovered.Id;var key=old<30?DataMgr.SpellCardDic[old].iconNormal:DataMgr.PropsDic[old].iconNormal;
            // Switching between items and spells deactivates the previous card's icon child.
            hovered.GetComponentInChildren<TransImage>(true).SetSpriteAsync(ToolFun.PathAdd(DataMgr.AssetPathDic[key],"大0"),true);
        }
        if(hovered!=card) AudioMgr.PlaySound(book.SelectClip);hovered=card;focus=cards.IndexOf(card);
        foreach(var slot in book.m_Line1.Concat(book.m_Line2)) slot.transform.GetChild(0).GetChild(0).gameObject.SetActive(false);
        if(card.Slot>=0) card.transform.GetChild(0).GetChild(0).gameObject.SetActive(true);
        var id=Id(card);if(id<0) {book.InfoParent.SetActive(false);return;}
        book.InfoParent.SetActive(true);var spell=id<30;var prop=spell?null:DataMgr.PropsDic[id];var row=spell?DataMgr.SpellCardDic[id]:null;
        NativeLobbyPage.Field<TransImage>(book,"m_ItemName").UpdateTrans(spell?row!.nameIcon:prop!.nameIcon);
        NativeLobbyPage.Field<TransText>(book,"m_EffectIntroduce").UpdateTrans(spell?row!.effectIntroduce:prop!.effectIntroduce);
        NativeLobbyPage.Field<TransText>(book,"m_FunIntroduce").UpdateTrans(spell?row!.funIntroduce:prop!.funIntroduce);
        NativeLobbyPage.Field<TransImage>(book,"m_Type").UpdateTrans(NativeLobbyPage.Field<string>(book,spell?"m_Fuka":id<100?"m_Baji":"m_DaoJu"));
        var cost=NativeLobbyPage.Field<Transform>(book,"m_Cost");var strength=spell?row!.strength:prop!.strength;
        for(var i=0;i<cost.childCount;i++) cost.GetChild(i).gameObject.SetActive(i==strength);
        book.选中元素(strength,session.Lobby.LocalChoice.Props.Concat(session.Lobby.LocalChoice.Spells).Contains(id),id);
        if(card.Slot<0) card.GetComponentInChildren<TransImage>().SetSpriteAsync(ToolFun.PathAdd(DataMgr.AssetPathDic[spell?row!.iconNormal:prop!.iconNormal],"大1"),true);
    }
    internal int Id(EquipmentCard card)=>card.Slot<0?card.Id:card.Slot>=10?session.Lobby.LocalChoice.Props[card.Slot-10]:session.Lobby.LocalChoice.Spells[card.Slot];
    internal void Click(EquipmentCard card)
    {
        if(!CanInteract || HelpOpen || ReadOnly || !card || !card.gameObject.activeInHierarchy) return;
        Hover(card);if(card.Slot>=0) {Page(card.Slot>=10);return;}Put(card.Id,-1,-1);
    }
    internal void Remove(EquipmentCard card)
    {
        if(!CanInteract || HelpOpen || ReadOnly || !card || !card.gameObject.activeInHierarchy) return;
        var value=session.Lobby.LocalChoice;var id=Id(card);if(id<0) return;AudioMgr.PlaySound(book.UnloadClip);
        if(card.Slot>=0) value=value.With(card.Slot,-1);
        else
        {
            for(var i=0;i<5;i++) if(value.Props[i]==id) value=value.With(10+i,-1);
            for(var i=0;i<4;i++) if(value.Spells[i]==id) value=value.With(i,-1);
        }
        session.Lobby.SetLocal(value);Refresh();
    }
    internal void Put(int id,int target,int source)
    {
        if(!CanInteract || HelpOpen || ReadOnly || id<0) return;var value=session.Lobby.LocalChoice;var isProp=id>=100;var badge=id>=30 && id<100;
        if(target<0)
        {
            if(value.Props.Concat(value.Spells).Contains(id)) return;
            if(isProp && DataMgr.PropsDic[id].type==1) {var weapon=Array.FindIndex(value.Props,p=>p>=0 && DataMgr.PropsDic[p].type==1);if(weapon>=0) target=weapon+10;}
            if(target<0) {var candidates=isProp?Enumerable.Range(10,EquipmentCatalog.PropSlots):badge?Enumerable.Range(2,2):Enumerable.Range(0,2);target=candidates.Where(i=>(i>=10?value.Props[i-10]:value.Spells[i])<0).DefaultIfEmpty(-1).First();}
        }
        if(target<0 || isProp!=(target>=10) || !isProp && badge!=(target>=2) || target>=10 && target-10>=EquipmentCatalog.PropSlots) {Plugin.Instance.Status="请放入对应的可用装备槽";return;}
        var displaced=target>=10?value.Props[target-10]:value.Spells[target];
        if(source>=0) value=value.With(source,displaced);
        else
        {
            for(var i=0;i<5;i++) if(value.Props[i]==id || isProp && DataMgr.PropsDic[id].type==1 && value.Props[i]>=0 && DataMgr.PropsDic[value.Props[i]].type==1) value=value.With(10+i,-1);
            for(var i=0;i<4;i++) if(value.Spells[i]==id) value=value.With(i,-1);
        }
        value=value.With(target,id);
        var error=EquipmentCatalog.Validate(value);
        if(error.Length>0)
        {
            AudioMgr.PlaySound(book.EquipFailClip);
            Plugin.Instance.Status=error;
            if(error==EquipmentCatalog.StrengthOverflow)
                DynamicPanel.Instance.ShowAlert(EnumBind.StrengthOverflow,null,pause:true);
            return;
        }
        AudioMgr.PlaySound(book.EquipSucceedClip);
        session.Lobby.SetLocal(value);
        Refresh();
    }
    internal void Drag(EquipmentCard card,PointerEventData e,bool active)
    {
        if(!this || !Built || Instance!=this) return;
        var image=book.FollowImage;
        if(!active || !CanInteract || HelpOpen || ReadOnly)
        {
            image.gameObject.SetActive(false);
            return;
        }
        if(!image.gameObject.activeSelf)
        {
            var id=Id(card);
            if(id<0) return;
            var key=id<30?DataMgr.SpellCardDic[id].iconNormal:DataMgr.PropsDic[id].iconNormal;
            image.gameObject.SetActive(true);
            image.GetComponent<TransImage>().SetSpriteAsync(ToolFun.PathAdd(DataMgr.AssetPathDic[key],"大0"),true);
            var group=image.GetComponent<CanvasGroup>()??image.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts=false;
        }
        // This book uses a screen-space overlay. The native drag icon is anchored
        // at the lower left, while the book's own pivot is at its centre.
        image.position=e.position;
    }
    private void Refresh()
    {
        revision=session.Lobby.Revision;SetData();book.ShowLeftPropAndSpellCard();book.CalcCurStrength();book.SetLevelPropCountTip();
        var own=session.Lobby.LocalChoice;
        for(var i=0;i<4;i++) book.m_Line1[i].SetActive(true);
        for(var i=0;i<5;i++) book.m_Line2[i].SetActive(i<EquipmentCatalog.PropSlots || own.Props[i]>=0);
        var max=NativeLobbyPage.Field<Transform>(book,"m_MaxStrengthParent");for(var i=0;i<max.childCount;i++) max.GetChild(i).gameObject.SetActive(i<EquipmentCatalog.StrengthLimit);
    }
    private void Update()
    {
        if(session.InBattle && !session.Editing || NetworkSession.Instance!=session) {Hide();return;}
        if(!Built) return;
        if(modal!=CoopLobbyPage.NativeModalOpen)
        {
            modal=CoopLobbyPage.NativeModalOpen;
            NativeLobbyPage.SetModalLayer(GetComponent<Canvas>(),modal);
            GetComponent<GraphicRaycaster>().enabled=!modal;
            if(modal) Unsubscribe();
            else Subscribe();
        }
        RefreshReady();
        if(revision!=session.Lobby.Revision) Refresh();
    }
    private void LateUpdate() {if(Built) ApplyPage();}
    internal void TestSelect(int slot,int id)
    {
        var native=slot==0?10:slot-1;Page(slot==0);Put(id,native,-1);
    }
    internal bool IconsVisible=>book.m_Line1.Concat(book.m_Line2).Where(g=>g.activeInHierarchy && g.transform.GetChild(1).gameObject.activeSelf).All(g=>g.transform.GetChild(1).GetChild(0).GetComponent<Image>().sprite!=null);
}
// Both the native counter and its delayed hover animation wrap at ten.
// Only the co-op book has twelve markers. Keep the original animations.
[HarmonyPatch]
internal static class EquipmentStrengthDisplay
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(FuKaDaoJuPanel),nameof(FuKaDaoJuPanel.CalcCurStrength));
        yield return typeof(FuKaDaoJuPanel).GetNestedTypes(BindingFlags.NonPublic)
            .SelectMany(t=>AccessTools.GetDeclaredMethods(t)).Single(m=>m.Name=="<选中元素>b__0");
    }

    private static int Capacity()=>EquipmentUI.Instance!=null?EquipmentCatalog.StrengthLimit:10;
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach(var instruction in instructions)
        {
            if(instruction.LoadsConstant(10))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=AccessTools.Method(typeof(EquipmentStrengthDisplay),nameof(Capacity));
            }
            yield return instruction;
        }
    }
}

internal sealed class EquipmentCard : MonoBehaviour,IPointerEnterHandler,IPointerClickHandler,IBeginDragHandler,IDragHandler,IEndDragHandler,IDropHandler
{
    internal EquipmentUI UI=null!;
    internal int Slot,Id;
    private static EquipmentCard? dragging;
    private static bool dropped;
    public void OnPointerEnter(PointerEventData e)=>UI.Hover(this);
    public void OnPointerClick(PointerEventData e) {if(e.button==PointerEventData.InputButton.Right) UI.Remove(this);else if(e.button==PointerEventData.InputButton.Left) UI.Click(this);}
    public void OnBeginDrag(PointerEventData e)
    {
        if(!UI.CanInteract || UI.HelpOpen || UI.ReadOnly || UI.Id(this)<0) return;
        dragging=this;dropped=false;UI.Drag(this,e,true);
    }
    public void OnDrag(PointerEventData e) {if(dragging==this) UI.Drag(this,e,true);}
    public void OnDrop(PointerEventData e)
    {
        if(!UI.CanInteract || UI.HelpOpen || UI.ReadOnly || dragging==null || dragging.UI!=UI || Slot<0) return;
        UI.Put(UI.Id(dragging),Slot,dragging.Slot);dropped=true;
    }
    public void OnEndDrag(PointerEventData e) {if(dragging!=this) return;UI.Drag(this,e,false);if(!dropped && Slot>=0) UI.Remove(this);dragging=null;}
    internal static void ResetDrag() {dragging=null;dropped=false;}
}
[HarmonyPatch]
internal static class CoopEquipmentSlots
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.PropertyGetter(typeof(PlayerData),nameof(PlayerData.PropSlotCount));yield return AccessTools.PropertyGetter(typeof(PlayerData),nameof(PlayerData.SpellCardSlotCount));
    }
    private static bool Prefix(PlayerData __instance,System.Reflection.MethodBase __originalMethod,ref int __result)
    {
        if(!CoopSession.InBossFlow) return true;
        if(CoopSession.Active) {__result=__originalMethod.Name=="get_PropSlotCount"?EquipmentCatalog.PropSlots:4;return false;}
        if(EquipmentUI.Instance==null || !ReferenceEquals(__instance,EquipmentUI.Instance.Data)) return true;
        __result=__originalMethod.Name=="get_PropSlotCount"?5:4;return false;
    }
}
