using System;
using LobbyRefreshState = (
    (THOIFNet.NetworkSession? Session, int Page, bool Connecting, bool Leaving, bool LeaveFailed) View,
    (bool Connected, bool P1Ready, bool P2Ready, bool CanReady, bool CanKick, bool HostUnlocked, bool PairReady, bool PairStoreReady, bool Starting, byte BossHp, THOIFNet.HeroRules Rules, bool CanEdit, bool SoloUnlocked) Room,
    (int Seconds, int Ping, int LocalPort, int RemotePort, string Status, string Notice) Footer,
    (bool Tint, bool Arrows, bool Outline, int Palette) Appearance);
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.EventSystems;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

[DefaultExecutionOrder(1000)]
internal sealed class CoopLobbyPage : MonoBehaviour
{
    private enum Page { Create, Join, Settings, Room, Solo, CoopSettings }

    private static readonly Color ink=new Color32(74,53,37,255);
    private static readonly Color caramel=new Color32(188,107,46,255);
    private static readonly Color cream=new Color32(255,248,231,255);
    private static readonly Color ice=new Color32(106,216,255,255);
    private static readonly Color warning=new Color32(146,53,38,255);
    private static readonly Color focusInk=new Color32(144,68,24,255);
    private static readonly Page[] entryTabs={Page.Create,Page.Join,Page.Settings,Page.Solo};
    private static readonly Page[] roomTabs={Page.Room,Page.Settings,Page.CoopSettings};

    private static CoopLobbyPage? cached;
    internal static CoopLobbyPage? Instance {get;private set;}
    internal static bool IsOpen => Instance!=null;
    internal static bool NativeModalOpen
    {
        get
        {
            var panel=DynamicPanel.Instance;
            return panel.ExistFrame || panel.ExistTC || panel.ExistTeaching;
        }
    }
    internal bool Built {get;private set;}

    private MainMenuPanel menu=null!;
    private GameObject? oldSelection;
    private Animator[] menuAnimators=null!;
    private Canvas canvas=null!;
    private CanvasGroup group=null!;
    private Font bodyFont=null!,displayFont=null!;
    private AsyncOperationHandle<GameObject> bookHandle;
    private CoopLobbyArt art=null!;
    private RectTransform preview=null!,letter=null!;
    private Text heading=null!,status=null!,pairNotice=null!,readyLabel=null!,joinLabel=null!,paletteLabel=null!,noRecent=null!;
    private Image paletteSwatch=null!;
    private InputField address=null!,hostPort=null!,guestPort=null!;
    private Focus create=null!,join=null!,ready=null!,kick=null!;
    private Text hpValue=null!,soloLock=null!,challengeValue=null!,dlcValue=null!;
    private Focus challenge=null!,dlc=null!;
    private Focus less=null!,more=null!,solo=null!;
    private readonly Seat[] seats=new Seat[2];
    private readonly CoopLobbyArt.Portrait[] previewPlayers=new CoopLobbyArt.Portrait[2];
    private readonly RectTransform[] pages=new RectTransform[6];
    private readonly Focus[] tabs=new Focus[4];
    private readonly Text[] tabLabels=new Text[4];
    private readonly List<Focus> controls=new();
    private readonly Focus[] recent=new Focus[5];
    private readonly Text[] recentLabels=new Text[5];
    private readonly Text[] toggles=new Text[3];
    private (string Address,int Port)[] recentRooms=Array.Empty<(string,int)>();
    private Focus? focus;
    private InputField? editing;
    private IMECompositionMode previousIme;
    private int lastEditFrame=-1,inputFrame;
    private bool inRoom,modal,confirmation,released;
    private Page page=Page.Create,entryPage=Page.Create;
    private (bool Tint,bool Arrows,bool Outline,int Palette)? appearance;
    private LobbyRefreshState? lastRefresh;
#if THOIFNET_TEST
    internal int RefreshCount {get;private set;}
#endif
    private bool occupied;

    private sealed class Focus
    {
        internal readonly Image Hit,Ring;
        internal readonly Action Activate;
        internal readonly InputField? Field;
        internal bool Enabled=true;

        internal Focus(Image hit,Image ring,Action activate,InputField? field=null)
        {
            Hit=hit;
            Ring=ring;
            Activate=activate;
            Field=field;
        }
    }

    private sealed class Seat
    {
        internal readonly CoopLobbyArt.Portrait Portrait;
        internal readonly Image Plaque,Badge;
        internal readonly Text Name,Detail,Pair,Ready,Waiting;
        internal Seat(CoopLobbyArt.Portrait portrait,Image plaque,Image badge,Text name,Text detail,Text pair,Text ready,Text waiting)
        {
            Portrait=portrait;
            Plaque=plaque;
            Badge=badge;
            Name=name;
            Detail=detail;
            Pair=pair;
            Ready=ready;
            Waiting=waiting;
        }
    }

    internal static void Prewarm(MainMenuPanel owner)
    {
        if(cached) return;
        var root=NativeLobbyPage.Root("THOIFNet-CoopLobby",owner.transform);
        var page=root.AddComponent<CoopLobbyPage>();
        cached=page;
        page.canvas=root.GetComponent<Canvas>();
        page.group=root.AddComponent<CanvasGroup>();
        root.GetComponent<Image>().color=new Color(.105f,.068f,.054f,.85f);
        Plugin.Instance.StartCoroutine(page.PrewarmBuild());
    }

    internal static void Show(MainMenuPanel owner)
    {
        if(IsOpen) return;
        Prewarm(owner);
        if(!cached) return;
        var page=cached!;
        Instance=page;
        page.menu=owner;
        page.oldSelection=EventSystem.current.currentSelectedGameObject;
        EventSystem.current.SetSelectedGameObject(null);
        page.menuAnimators=owner.GetComponentsInChildren<Animator>(true).Where(animator=>!animator.keepAnimatorStateOnDisable).ToArray();
        foreach(var animator in page.menuAnimators) animator.keepAnimatorStateOnDisable=true;
        owner.gameObject.SetActive(false);
        page.gameObject.SetActive(true);
        if(page.Built)
        {
            page.address.SetTextWithoutNotify("");
            page.hostPort.SetTextWithoutNotify("7777");
            page.guestPort.SetTextWithoutNotify("7777");
            page.recentRooms=Plugin.Instance.RecentConnections;
            page.RefreshText();
        }
    }

    internal static void Hide(bool restoreMenu)
    {
        if(Instance is not { } page) return;
        Instance=null;
        if(page.confirmation) HeroConfirmation.Close();
        page.gameObject.SetActive(false);
        if(restoreMenu && page.menu)
        {
            page.menu.gameObject.SetActive(true);
            if(page.oldSelection && page.oldSelection!.activeInHierarchy)
                EventSystem.current.SetSelectedGameObject(page.oldSelection);
        }
        foreach(var animator in page.menuAnimators)
            if(animator) animator.keepAnimatorStateOnDisable=false;
        page.Select(null);
        page.entryPage=page.page=Page.Create;
        page.inRoom=page.modal=page.confirmation=false;
        page.group.blocksRaycasts=true;
        page.canvas.renderMode=RenderMode.ScreenSpaceOverlay;
        page.canvas.sortingOrder=300;
    }

    private IEnumerator PrewarmBuild()
    {
        using var build=Build().GetEnumerator();
        while(this && !released)
        {
            try
            {
                if(!build.MoveNext()) yield break;
            }
            catch(Exception ex)
            {
                Plugin.Log.LogError("Co-op lobby build failed: "+ex);
                bool open=Instance==this;
                if(open) Hide(true);
                Release();
                Object.Destroy(gameObject);
                if(open) Plugin.Instance.RoomError(CoopText.Get("lobby.unavailable"));
                yield break;
            }
            yield return null;
        }
        Release();
    }

    private IEnumerable<object?> Build()
    {
        var path=UIMgr.Instance.获取挂载点和资源路径(PanelEnum.图鉴统计界面).Path;
        // The cached page survives scene changes that clear the game's managed asset cache.
        bookHandle=Addressables.LoadAssetAsync<GameObject>(ChangeScenePrucedure.GetPath(path));
        var portraitLoad=AssetUtil.LoadSpriteAsync(DataMgr.AssetPathDic["图鉴界面_琪露诺立绘1"]);
        while(!bookHandle.IsDone || !portraitLoad.IsCompleted) yield return null;
        if(bookHandle.Status!=AsyncOperationStatus.Succeeded) throw bookHandle.OperationException;
        var book=bookHandle.Result.GetComponent<TuJianTongJiPanel>();
        var portrait=portraitLoad.GetAwaiter().GetResult();

        var role=book.Page2Page2.transform;
        bodyFont=book.Page2Page2Info.font;
        displayFont=DynamicPanel.Instance.ComfirmTip.font;
        var photograph=role.Find("立绘框").GetComponent<Image>().sprite;
        var selectedTab=book.MenuBtns[0].transform.Find("选中").GetComponent<Image>().sprite;
        {
            var work=CoopLobbyArt.Prepare(photograph,portrait,selectedTab,()=>this && !released);
            while(!work.IsCompleted) yield return null;
            art=new CoopLobbyArt(work.GetAwaiter().GetResult());
        }
        yield return null;

        var common=book.transform.Find("通用");
        var cover=Rect("Book",transform,0,0,1920,1080);
        // If the lobby is opened during prewarm, keep incomplete content hidden.
        cover.gameObject.SetActive(false);
        cover.localScale=new Vector3(.85f,.85f,1);
        CopyDecoration(common.Find("暗底"),cover);
        CopyDecoration(common.Find("照片一角"),cover);

        for(int i=0;i<tabs.Length;i++)
        {
            int index=i;
            var tab=Graphic(cover,"Tab"+i,0,452,436,100,selectedTab,Color.white);
            tabLabels[i]=Label(tab.transform,null,0,7,354,56,36,Color.white,true);
            LetterEdge(tabLabels[i],new Color32(136,77,34,255),2.6f);
            tabs[i]=Bind(tab,()=>SwitchTab(AvailableTabs[index]));
            tabs[i].Ring.rectTransform.anchoredPosition=new Vector2(0,7);
            tabs[i].Ring.rectTransform.sizeDelta=new Vector2(361,53);
        }

        CopyDecoration(common.Find("棕底"),cover);
        var ribbon=common.Find("换页/背景框").GetComponent<Image>().sprite;
        Graphic(cover,"Bookmark",0,-431,620,120,ribbon,Color.white);
        CopyDecoration(common.Find("黄底"),cover);
        foreach(Transform item in common)
            if(item.name=="左侧小装饰") CopyDecoration(item,cover);

        status=Label(cover,null,0,-454,557,36,25,ink);
        pairNotice=Label(cover,null,0,-474,557,25,17,ink);
        pairNotice.resizeTextForBestFit=true;
        pairNotice.resizeTextMinSize=14;
        pairNotice.resizeTextMaxSize=17;
        CopyHint(book.transform.Find("提示/左上角"),cover,-774);
        CopyHint(book.transform.Find("提示/右上角"),cover,758);

        preview=Rect("Preview",transform,-267,12,0,0);
        preview.gameObject.SetActive(false);
        Photo(preview,1);
        previewPlayers[0]=art.AddPortrait(preview,"P1",-109,-11,228,440,false);
        previewPlayers[1]=art.AddPortrait(preview,"P2",109,-11,228,440,true);
        Label(preview,"lobby.photo",0,-298,419,35,25,ink,true);

        letter=Rect("Letter",transform,300,0,0,0);
        letter.gameObject.SetActive(false);
        Graphic(letter,"Brush",-56,288,425,65,role.Find("名字框").GetComponent<Image>().sprite,Color.white);
        Graphic(letter,"Diamond",-228,288,23,23,role.Find("名字框/小图标").GetComponent<Image>().sprite,Color.white);
        heading=LeftLabel(letter,null,10,288,437,49,34,ink,true);
        Graphic(letter,"StarDivider",0,239,561,28,role.Find("虚线").GetComponent<Image>().sprite,Color.white);
        Graphic(letter,"RuledPaper",0,-20,579,473,role.Find("文本背景").GetComponent<Image>().sprite,Color.white);

        for(int i=0;i<pages.Length;i++)
        {
            pages[i]=Rect(((Page)i).ToString(),transform,i==(int)Page.Room?0:300,0,0,0);
            pages[i].gameObject.SetActive(false);
        }
        yield return null;
        BuildCreate(pages[(int)Page.Create]);
        yield return null;
        BuildJoin(pages[(int)Page.Join]);
        yield return null;
        BuildSettings(pages[(int)Page.Settings],role.Find("立绘框/换页按钮/R").GetComponent<Image>().sprite);
        yield return null;
        BuildRoom(pages[(int)Page.Room]);
        var coop=pages[(int)Page.CoopSettings];
        Rules(coop,101,21,-59);
        LeftLabel(coop,"lobby.bossHp",-125,139,262,44,28,ink,true);
        less=Button(coop,"lobby.less",40,139,54,46,()=>Plugin.Instance.Room!.ChangeBossHp(-1),out _);
        hpValue=Label(coop,null,139,139,130,46,30,ink,true);
        more=Button(coop,"lobby.more",238,139,54,46,()=>Plugin.Instance.Room!.ChangeBossHp(1),out _);
        LeftLabel(coop,"lobby.challenge",-125,61,262,44,28,ink,true);
        challenge=Button(coop,null,139,61,252,46,()=>Plugin.Instance.Room!.ToggleRule(HeroRules.Challenge),out challengeValue);
        challenge.Hit.name="Challenge";
        LeftLabel(coop,"lobby.dlc",-125,-19,262,44,28,ink,true);
        dlc=Button(coop,null,139,-19,252,46,()=>Plugin.Instance.Room!.ToggleRule(HeroRules.Dlc),out dlcValue);
        dlc.Hit.name="DLC";
        Label(coop,"lobby.challengeRule",0,-96,682,36,21,ink);
        Label(coop,"lobby.dlcRule",0,-132,682,36,21,ink);
        Label(coop,"lobby.hpRule",0,-187,682,40,20,ink);

        var single=pages[(int)Page.Solo];
        soloLock=Label(single,"lobby.soloLocked",0,73,530,54,24,warning);
        solo=Button(single,"lobby.solo",0,-43,330,60,StartSolo,out _,true);
        Built=true;
        cover.gameObject.SetActive(true);
        if(Instance==this)
        {
            recentRooms=Plugin.Instance.RecentConnections;
            RefreshText();
        }
    }

    private void BuildCreate(Transform form)
    {
        Rules(form,153,74,19,-36,-91,-146,-207);
        LeftLabel(form,"lobby.localPort",-152,174,225,39,26,ink);
        hostPort=Field(form,"HostPort",151,174,210,"7777",true);
        LeftLabel(form,"lobby.createHintUnlock",0,48,524,40,22,ink);
        LeftLabel(form,"lobby.createHintAddress",0,-7,524,40,22,ink);
        LeftLabel(form,"lobby.createHintCapacity",0,-62,524,40,22,ink);
        create=Button(form,"lobby.create",0,-173,330,60,()=>Plugin.Instance.ConnectRoom(true,hostPort.text),out _,true);
    }

    private void BuildJoin(Transform form)
    {
        Rules(form,154,103,-8,-61,-105,-149,-193,-237);
        LeftLabel(form,"lobby.address",-164,177,196,39,25,ink);
        address=Field(form,"Address",83,177,358,"",false);
        LeftLabel(form,"lobby.remotePort",-164,126,196,39,25,ink);
        guestPort=Field(form,"GuestPort",0,126,192,"7777",true);
        join=Button(form,null,0,59,330,53,()=>{
            if(Plugin.Instance.Connecting) Plugin.Instance.CancelRoomConnection();
            else Plugin.Instance.ConnectRoom(false,guestPort.text,address.text);
        },out joinLabel,true);
        join.Hit.name="lobby.join";
        LeftLabel(form,"lobby.recent",-155,12,213,34,22,ink);
        noRecent=LeftLabel(form,"lobby.noRecent",0,-39,524,32,20,new Color32(113,83,60,255));
        for(int i=0;i<recent.Length;i++)
        {
            int index=i;
            var row=Button(form,null,0,-40-i*44,524,36,()=>{
                var endpoint=recentRooms[index];
                address.text=endpoint.Address;
                guestPort.text=endpoint.Port.ToString(CultureInfo.InvariantCulture);
            },out recentLabels[i]);
            row.Hit.name="Recent"+i;
            row.Hit.color=Color.clear;
            recentLabels[i].alignment=TextAnchor.MiddleLeft;
            recentLabels[i].font=bodyFont;
            recentLabels[i].fontSize=20;
            recentLabels[i].resizeTextForBestFit=false;
            recentLabels[i].horizontalOverflow=HorizontalWrapMode.Overflow;
            var viewport=Rect("Viewport",row.Hit.transform,0,0,506,31);
            viewport.gameObject.AddComponent<RectMask2D>();
            recentLabels[i].rectTransform.SetParent(viewport,false);
            row.Ring.rectTransform.sizeDelta=new Vector2(526,36);
            recent[i]=row;
        }
    }

    private void BuildSettings(Transform form,Sprite pointer)
    {
        Rules(form,143,67,-9,-85,-161);
        string[] names={"lobby.tint","lobby.palette","lobby.arrows","lobby.outline","lobby.diagnostics"};
        for(int i=0;i<names.Length;i++)
        {
            float y=168-i*76;
            LeftLabel(form,names[i],-125,y,274,39,25,ink);
            if(i==1) continue;
            if(i==4)
            {
                Button(form,"lobby.savePerformance",135,y,259,48,()=>Performance.Save(true),out _);
                continue;
            }
            int setting=i;
            int toggle=i==0?0:i-1;
            var button=Button(form,null,135,y,259,47,()=>PlayerMarkers.ChangeSetting(setting),out toggles[toggle]);
            button.Hit.name=PlayerMarkers.SettingKeys[i];
        }

        Graphic(form,"Palette",135,92,259,47,art.Rounded,cream,true);
        paletteLabel=Label(form,null,142,92,107,37,23,ink,true);
        paletteSwatch=Graphic(form,"Swatch",77,92,22,22,art.Rounded,Color.white,true);
        for(int i=0;i<2;i++)
        {
            int direction=i==0?-1:1;
            float x=i==0?29:240;
            var arrow=Graphic(form,i==0?"PalettePrevious":"PaletteNext",x,92,44,45,art.Rounded,Color.clear,true);
            var image=Graphic(arrow.transform,"Pointer",0,0,34,27,pointer,Color.white);
            image.rectTransform.localScale=new Vector3(direction,1,1);
            Bind(arrow,()=>PlayerMarkers.CyclePalette(direction));
        }
    }

    private void StartSolo()
    {
        var plugin=Plugin.Instance;
        if(!DataMgr.UnlockHeroMode() || plugin.Connecting || DynamicPanel.Instance.BtnClickCD>0) return;
        if(plugin.Room==null) HeroMenuEntry.StartSolo(menu);
    }

    private void BuildRoom(Transform room)
    {
        for(int i=0;i<seats.Length;i++)
        {
            var seat=Rect(i==0?"P1":"P2",room,i==0?-267:283,45,0,0);
            Photo(seat,.84f);
            var plaque=Graphic(seat,"Nameplate",0,204,254,43,art.Rounded,Color.Lerp(ice,cream,.39f),true);
            var name=Label(plaque.transform,null,0,0,245,37,27,ink,true);
            var portrait=art.AddPortrait(seat,"Portrait",0,-18,277,353,i==1);
            var badge=Graphic(seat,"ReadyBadge",-139,-246,101,29,art.Rounded,cream,true);
            var state=Label(badge.transform,null,0,0,94,26,18,ink);
            var detail=Label(seat,null,-19,-246,133,27,17,ink);
            var pair=Label(seat,null,105,-246,140,27,16,ink);
            var waiting=Label(seat,"lobby.waiting",0,-63,335,49,29,ink,true);
            LetterEdge(waiting,cream,1.5f);
            seats[i]=new Seat(portrait,plaque,badge,name,detail,pair,state,waiting);
        }

        ready=Button(room,null,180,-298,226,55,()=>Plugin.Instance.Room?.ToggleLobbyReady(),out readyLabel,true);
        ready.Hit.name="Ready";
        Button(room,"lobby.leave",393,-298,183,53,Leave,out _);
        kick=Button(room,"lobby.kick",431,-136,83,36,()=>{
            if(Plugin.Instance.Room is { } session)
                Confirm("lobby.kickConfirm",()=>{if(Plugin.Instance.Room==session) session.KickGuest();});
        },out _);
    }

    private void Photo(Transform parent,float scale)=>
        Graphic(parent,"NativePolaroid",0,0,591*scale,706*scale,art.Photograph,Color.white);

    private void Rules(Transform paper,params float[] lines)
    {
        foreach(var y in lines) Graphic(paper,"Rule",0,y,550,2,null,new Color32(139,95,57,54));
    }

    private static void CopyDecoration(Transform source,Transform parent)
    {
        var original=source.GetComponent<Image>();
        var rect=Graphic(parent,source.name,0,0,0,0,original.sprite,original.color).rectTransform;
        var native=original.rectTransform;
        rect.anchorMin=native.anchorMin;
        rect.anchorMax=native.anchorMax;
        rect.pivot=native.pivot;
        rect.anchoredPosition=native.anchoredPosition;
        rect.sizeDelta=native.sizeDelta;
        rect.localScale=native.localScale;
    }

    private void CopyHint(Transform source,Transform parent,float x)
    {
        var hint=Object.Instantiate(source.gameObject,parent,false);
        var rect=(RectTransform)hint.transform;
        rect.anchoredPosition=new Vector2(x,452);
        rect.localScale=Vector3.one*.56f;
        hint.GetComponent<Image>().raycastTarget=false;
    }

    private Focus Button(Transform parent,string? key,float x,float y,float width,float height,Action action,out Text text,bool primary=false)
    {
        var image=Graphic(parent,key??"Action",x,y,width,height,primary?art.Primary:art.Rounded,primary?Color.white:cream,true);
        text=Label(image.transform,key,0,0,width-18,height-5,height>=52?27:22,primary?Color.white:ink,true);
        text.resizeTextForBestFit=true;
        text.resizeTextMinSize=16;
        text.resizeTextMaxSize=text.fontSize;
        if(primary) LetterEdge(text,focusInk,1.6f);
        return Bind(image,action);
    }

    private Focus Bind(Image target,Action action)
    {
        var ring=Graphic(target.transform,"Focus",0,0,target.rectTransform.sizeDelta.x+8,target.rectTransform.sizeDelta.y+6,
            art.Focus,focusInk,true);
        ring.enabled=false;
        target.gameObject.AddComponent<SoraButton>().enabled=false;
        Focus? node=null;
        var click=NativeLobbyPage.Bind(target.gameObject,()=>{
            if(node==null || !Usable(node) || NativeModalOpen) return;
            AudioMgr.PlaySound(menu.ClickClip);
            action();
        },()=>Select(node));
        foreach(var label in target.GetComponentsInChildren<Text>(true)) label.raycastTarget=false;
        node=new Focus(target,ring,click.Activate);
        controls.Add(node);
        return node;
    }

    private InputField Field(Transform parent,string name,float x,float y,float width,string initial,bool digits)
    {
        var image=Graphic(parent,name,x,y,width,41,art.Rounded,cream,true);
        image.raycastTarget=true;
        var field=image.gameObject.AddComponent<InputField>();
        field.targetGraphic=image;
        field.transition=Selectable.Transition.None;
        field.navigation=new Navigation {mode=Navigation.Mode.None};
        var viewport=Rect("Viewport",image.transform,0,0,width-22,37);
        viewport.gameObject.AddComponent<RectMask2D>();
        field.textComponent=LeftLabel(viewport,null,0,0,width-22,37,23,ink);
        field.textComponent.horizontalOverflow=HorizontalWrapMode.Overflow;
        field.text=initial;
        field.characterLimit=digits?5:253;
        field.onValidateInput=(_,_,c)=>digits?(c is >= '0' and <= '9'?c:'\0'):(c is >= ' ' and <= '~'?c:'\0');
        var ring=Graphic(image.transform,"Focus",0,0,width+3,44,art.Focus,caramel,true);
        ring.enabled=false;
        var node=new Focus(image,ring,()=>field.ActivateInputField(),field);
        controls.Add(node);
        field.onEndEdit.AddListener(_=>{
            if(editing!=field) return;
            EndEditing();
            Select(node);
        });
        return field;
    }

    private Text LeftLabel(Transform parent,string? key,float x,float y,float width,float height,int size,Color color,bool display=false)
    {
        var label=Label(parent,key,x,y,width,height,size,color,display);
        label.alignment=TextAnchor.MiddleLeft;
        return label;
    }

    private Text Label(Transform parent,string? key,float x,float y,float width,float height,int size,Color color,bool display=false)
    {
        var label=Rect(key??"Label",parent,x,y,width,height).gameObject.AddComponent<Text>();
        label.font=display?displayFont:bodyFont;
        label.fontSize=size;
        label.alignment=TextAnchor.MiddleCenter;
        label.color=color;
        label.supportRichText=false;
        label.raycastTarget=false;
        if(key!=null) label.text=Translate(key);
        return label;
    }

    private static void LetterEdge(Text text,Color color,float weight)
    {
        var edge=text.gameObject.AddComponent<Outline>();
        edge.effectColor=color;
        edge.effectDistance=new Vector2(weight,-weight);
    }

    internal static Image Graphic(Transform parent,string name,float x,float y,float width,float height,Sprite? sprite,Color color,bool sliced=false)
    {
        var image=Rect(name,parent,x,y,width,height).gameObject.AddComponent<Image>();
        image.sprite=sprite;
        image.color=color;
        image.raycastTarget=false;
        if(sliced) image.type=Image.Type.Sliced;
        return image;
    }

    private static RectTransform Rect(string name,Transform parent,float x,float y,float width,float height)
    {
        var rect=(RectTransform)new GameObject(name,typeof(RectTransform)).transform;
        rect.SetParent(parent,false);
        rect.anchorMin=rect.anchorMax=rect.pivot=new Vector2(.5f,.5f);
        rect.anchoredPosition=new Vector2(x,y);
        rect.sizeDelta=new Vector2(width,height);
        return rect;
    }

    private Page[] AvailableTabs=>inRoom?roomTabs:entryTabs;

    private void PreviousTab(float value)=>StepTab(-1);
    private void NextTab(float value)=>StepTab(1);
    private void StepTab(int direction)
    {
        if(!Built || InputOwned()) return;
        var available=AvailableTabs;
        AudioMgr.PlaySound(menu.ClickClip);
        SwitchTab(available[(Array.IndexOf(available,page)+direction+available.Length)%available.Length]);
    }

    private void SwitchTab(Page next)
    {
        if(page==next) return;
        page=next;
        if(!inRoom) entryPage=next;
        Select(null);
        Refresh();
    }

    private bool UsableOnPage(Focus node)=>Usable(node) &&
        node.Hit.transform.IsChildOf(pages[(int)page]);

    private void Update()
    {
        if(editing==null && Time.frameCount!=lastEditFrame) previousIme=Input.imeCompositionMode;
        var modalOpen=NativeModalOpen;
        if(modalOpen!=modal)
        {
            modal=modalOpen;
            group.blocksRaycasts=!modal;
            NativeLobbyPage.SetModalLayer(canvas,modal);
        }
        if(Built)
        {
            if(art.CompletePalette()) appearance=null;
            Refresh();
        }
    }

    private void Refresh()
    {
        var plugin=Plugin.Instance;
        var session=plugin.Room;
        bool connecting=plugin.Connecting;
        bool connected=session?.Connected==true;
        bool roomOpen=session is {Host:true} || connected;
        if(roomOpen!=inRoom)
        {
            inRoom=roomOpen;
            page=inRoom?Page.Room:entryPage;
            if(!inRoom) recentRooms=plugin.RecentConnections;
            Select(null);
        }

        var visual=(PlayerMarkers.Tint,PlayerMarkers.Arrows,PlayerMarkers.OutlineEnabled,PlayerMarkers.ColorIndex);
        LobbyRefreshState next=((session,(int)page,connecting,plugin.LeavingRoom,plugin.LeaveFailed),(connected,
            session?.P1Ready==true,session?.P2Ready==true,session?.CanToggleLobbyReady==true,session?.CanKick==true,
            session?.LobbyHostUnlocked==true,session?.LobbyPairReady==true,session?.Pair?.Ready==true,session?.StartingLobby==true,
            session?.BossHp??Protocol.DefaultBossHp,session?.Rules??HeroRules.None,session?.CanEditRoomSettings==true,DataMgr.UnlockHeroMode()),
            (session?.LobbySeconds??0,session?.Ping??0,session?.LocalPort??0,connected && !session!.Host?session.RemotePort:0,
            plugin.Status,plugin.PairNotice),visual);
        if(lastRefresh==next && appearance!=null) return;
        lastRefresh=next;
#if THOIFNET_TEST
        RefreshCount++;
#endif

        for(int i=0;i<pages.Length;i++) pages[i].gameObject.SetActive(i==(int)page);
        preview.gameObject.SetActive(page!=Page.Room);
        letter.gameObject.SetActive(page!=Page.Room);
        heading.text=CoopText.Get(page switch {
            Page.Create=>"lobby.createTitle",Page.Join=>"lobby.joinTitle",Page.Solo=>"lobby.solo",
            Page.CoopSettings=>"pause.coop",_=>"lobby.settingsTitle"
        });
        UpdateTabs();
        solo.Enabled=next.Room.SoloUnlocked && !connecting;
        solo.Hit.color=solo.Enabled?Color.white:new Color32(235,213,188,255);
        soloLock.gameObject.SetActive(!next.Room.SoloUnlocked);
        create.Enabled=!connecting;
        create.Hit.color=connecting?new Color32(235,213,188,255):Color.white;
        joinLabel.text=CoopText.Get(connecting?"lobby.cancel":"lobby.join");
        address.interactable=guestPort.interactable=hostPort.interactable=!connecting && !plugin.LeavingRoom;
        noRecent.gameObject.SetActive(recentRooms.Length==0);
        for(int i=0;i<recent.Length;i++)
        {
            recent[i].Hit.gameObject.SetActive(i<recentRooms.Length);
            recent[i].Enabled=!connecting;
            if(i>=recentRooms.Length) continue;
            var (host,port)=recentRooms[i];
            recentLabels[i].text=(host.Contains(':')?"["+host+"]":host)+":"+port;
        }

        status.color=ink;
        string message=plugin.Status;
        if(inRoom)
        {
            var current=session!;
            hpValue.text=(current.BossHp/10f).ToString("0.0",CultureInfo.InvariantCulture)+"×";
            less.Enabled=current.CanEditRoomSettings && current.BossHp>Protocol.MinBossHp;
            more.Enabled=current.CanEditRoomSettings && current.BossHp<Protocol.MaxBossHp;
            less.Hit.gameObject.SetActive(less.Enabled);
            more.Hit.gameObject.SetActive(more.Enabled);
            challengeValue.text=ToggleLabel((current.Rules & HeroRules.Challenge)!=0);
            dlcValue.text=ToggleLabel((current.Rules & HeroRules.Dlc)!=0);
            challenge.Enabled=dlc.Enabled=current.CanEditRoomSettings;
            challenge.Hit.color=dlc.Hit.color=challenge.Enabled?cream:new Color32(235,213,188,255);
            var localReady=current.Host?current.P1Ready:current.P2Ready;
            UpdateSeat(0,current,true,current.P1Ready);
            UpdateSeat(1,current,connected,current.P2Ready);
            readyLabel.text=CoopText.Get(localReady?"lobby.unready":"lobby.ready");
            ready.Enabled=current.CanToggleLobbyReady;
            ready.Hit.color=ready.Enabled?Color.white:new Color32(235,213,188,255);
            kick.Hit.gameObject.SetActive(current.CanKick);
            if(!current.LobbyHostUnlocked && (current.Host || current.Pair?.Ready==true))
            {
                message=CoopText.Get("lobby.unlocked");
                status.color=warning;
            }
            else if(current.LobbySeconds>0)
            {
                message=CoopText.Get("lobby.countdown",current.LobbySeconds);
                status.color=focusInk;
            }
            else if(current.StartingLobby) message=CoopText.Get("lobby.starting");
            else if(!connected) message=CoopText.Get("lobby.listening",current.LocalPort);
            else if(!current.LobbyPairReady) message=CoopText.Get("lobby.pairChecking");
            else message=CoopText.Get("lobby.readyBoth");
        }
        else if(message==CoopText.Get("lobby.open") || message==CoopText.Get("network.connected"))
            message=CoopText.Get("lobby.idle");

        var footerDetail=plugin.PairNotice;
        if(page==Page.Settings && plugin.Status.StartsWith(CoopText.Get("performance.saved",""),StringComparison.Ordinal))
        {
            footerDetail=CoopText.Get("lobby.diagnosticsSaved");
            if(!inRoom) message=CoopText.Get("lobby.idle");
        }
        status.text=message;
        status.rectTransform.anchoredPosition=new Vector2(0,footerDetail.Length==0?-454:-441);
        pairNotice.text=footerDetail;

        if(appearance!=visual || occupied!=(session?.Connected==true))
        {
            appearance=visual;
            occupied=session?.Connected==true;
            foreach(var portrait in previewPlayers) art.Present(portrait,true);
            art.Present(seats[0].Portrait,true);
            art.Present(seats[1].Portrait,occupied);
            seats[1].Plaque.color=Color.Lerp(PlayerMarkers.PaletteColor,cream,.48f);
            paletteSwatch.color=PlayerMarkers.PaletteColor;
        }
        if(page==Page.Settings)
        {
            paletteLabel.text=PlayerMarkers.PaletteName;
            toggles[0].text=ToggleLabel(visual.Tint);
            toggles[1].text=ToggleLabel(visual.Arrows);
            toggles[2].text=ToggleLabel(visual.OutlineEnabled);
        }
        if(focus==null || !Usable(focus))
            Select(controls.FirstOrDefault(UsableOnPage)??controls.FirstOrDefault(Usable));
    }

    private void UpdateTabs()
    {
        var available=AvailableTabs;
        for(int i=0;i<tabs.Length;i++)
        {
            tabs[i].Hit.gameObject.SetActive(i<available.Length);
            if(i>=available.Length) continue;
            var tab=available[i];
            float width=inRoom?436:312;
            float spacing=inRoom?15:24;
            var rect=tabs[i].Hit.rectTransform;
            rect.sizeDelta=new Vector2(width,100);
            rect.anchoredPosition=new Vector2((i-(available.Length-1)*.5f)*(width+spacing),452);
            tabLabels[i].rectTransform.sizeDelta=new Vector2(width-64,56);
            tabs[i].Ring.rectTransform.sizeDelta=new Vector2(width-75,53);
            tabs[i].Hit.color=tab==page?Color.white:new Color32(232,207,186,255);
            tabLabels[i].text=CoopText.Get(tab switch {
                Page.Create=>"lobby.create",Page.Join=>"lobby.join",Page.Room=>"lobby.title",Page.Solo=>"lobby.solo",
                Page.CoopSettings=>"pause.coop",_=>"lobby.settings"
            });
        }
    }

    private void UpdateSeat(int index,NetworkSession session,bool present,bool isReady)
    {
        var seat=seats[index];
        var title=CoopText.Get(index==0?"lobby.p1":"lobby.p2");
        seat.Name.text=(index==0)==session.Host?CoopText.Get("lobby.you",title):title;
        seat.Badge.gameObject.SetActive(present);
        seat.Detail.text=index==0?CoopText.Get(session.Host?"lobby.port":"lobby.connectedPort",session.Host?session.LocalPort:session.RemotePort):
            present?CoopText.Get("lobby.ping",session.Ping):"";
        seat.Waiting.gameObject.SetActive(!present);
        seat.Pair.text=present?CoopText.Get(session.LobbyPairReady?"lobby.pairReady":"lobby.pairChecking"):"";
        seat.Badge.color=isReady?new Color32(197,222,174,255):new Color32(244,218,174,255);
        seat.Ready.text=CoopText.Get(isReady?"lobby.readyState":"lobby.unreadyState");
    }

    private static string Translate(string key)=>key=="lobby.photo"?CoopText.Get(key,ModVersion.Value):CoopText.Get(key);

    private static string ToggleLabel(bool enabled)=>CoopText.Get(enabled?"visual.on":"visual.off");

    private bool Usable(Focus node)=>node.Hit.gameObject.activeInHierarchy && node.Enabled &&
        (node.Field==null || node.Field.interactable) && !Plugin.Instance.LeavingRoom && !Plugin.Instance.LeaveFailed;

    private void Select(Focus? next)
    {
        if(next!=null && !Usable(next)) return;
        if(focus!=null) focus.Ring.enabled=false;
        focus=next;
        if(next!=null) next.Ring.enabled=true;
    }

    private void Move(Vector2 direction)
    {
        if(!Built || focus==null || InputOwned() || direction==Vector2.zero) return;
        Vector2 origin=transform.InverseTransformPoint(focus.Hit.transform.position);
        Focus? best=null;
        float distance=float.PositiveInfinity;
        foreach(var candidate in controls)
        {
            if(!Usable(candidate) || candidate==focus) continue;
            Vector2 point=transform.InverseTransformPoint(candidate.Hit.transform.position);
            var offset=point-origin;
            float forward=Vector2.Dot(direction,offset);
            if(forward<1) continue;
            float cost=forward+3*Mathf.Abs(Vector2.Dot(new Vector2(-direction.y,direction.x),offset));
            if(cost<distance) {best=candidate;distance=cost;}
        }
        if(best!=null) Select(best);
    }

    private bool InputOwned()=>Time.frameCount<=inputFrame || NativeModalOpen || editing!=null ||
        Time.frameCount==lastEditFrame || Built && (address.isFocused || hostPort.isFocused || guestPort.isFocused);

    private void Horizontal(int value)=>Move(new Vector2(Math.Sign(value),0));
    private void Vertical(int value)=>Move(new Vector2(0,Math.Sign(value)));
    private void Accept(float value) {if(Built && !InputOwned()) focus?.Activate();}
    private void KeyboardBack(float value) {if(InputMgr.IsKeyboard) Back(value);}
    private void Back(float value)
    {
        if(editing!=null && !InputMgr.IsKeyboard) {editing.DeactivateInputField();return;}
        if(InputOwned() || Plugin.Instance.LeavingRoom) return;
        if(inRoom) Leave();
        else if(Plugin.Instance.Connecting) Plugin.Instance.CancelRoomConnection();
        else Hide(true);
    }

    private void Leave()
    {
        confirmation=true;
        Plugin.Instance.ConfirmLeaveRoom(()=>confirmation=false);
    }

    private void Confirm(string key,Action accept)
    {
        var panel=DynamicPanel.Instance;
        if(NativeModalOpen || panel.BtnClickCD>0) return;
        confirmation=true;
        HeroConfirmation.Show(key,accepted=>{
            confirmation=false;
            if(accepted) accept();
        });
    }

    private void LateUpdate()
    {
        if(!Built) return;
        var field=EventSystem.current.currentSelectedGameObject?.GetComponent<InputField>();
        if(field!=null && field.isFocused)
        {
            if(editing!=field)
            {
                editing=field;
                Select(controls.First(node=>node.Field==field));
            }
            Input.imeCompositionMode=IMECompositionMode.Off;
        }
        else if(Time.frameCount==lastEditFrame) Input.imeCompositionMode=previousIme;
    }

    private void EndEditing()
    {
        if(editing==null) return;
        editing=null;
        Input.imeCompositionMode=previousIme;
        lastEditFrame=Time.frameCount;
    }

    private void RefreshText()
    {
        lastRefresh=null;
        foreach(var label in GetComponentsInChildren<Text>(true))
            if(label.name.StartsWith("lobby.",StringComparison.Ordinal)) label.text=Translate(label.name);
        if(Built) Refresh();
    }

    private void OnEnable()
    {
        inputFrame=Time.frameCount;
        CoopText.Changed+=RefreshText;
        InputMgr.SouthD+=Accept;
        InputMgr.EastD+=Back;
        InputMgr.StartD+=KeyboardBack;
        InputMgr.LTD+=PreviousTab;
        InputMgr.RTD+=NextTab;
        InputMgr.HAction+=Horizontal;
        InputMgr.HActionLong+=Horizontal;
        InputMgr.VAction+=Vertical;
        InputMgr.VActionLong+=Vertical;
    }

    private void OnDisable()
    {
        EndEditing();
        CoopText.Changed-=RefreshText;
        InputMgr.SouthD-=Accept;
        InputMgr.EastD-=Back;
        InputMgr.StartD-=KeyboardBack;
        InputMgr.LTD-=PreviousTab;
        InputMgr.RTD-=NextTab;
        InputMgr.HAction-=Horizontal;
        InputMgr.HActionLong-=Horizontal;
        InputMgr.VAction-=Vertical;
        InputMgr.VActionLong-=Vertical;
    }

    // The plugin also releases a prewarmed page never activated by Unity.
    internal static void ReleaseCached()
    {
        if(cached is not { } page) return;
        page.Release();
        if(page) Object.Destroy(page.gameObject);
    }

    private void OnDestroy()=>Release();

    private void Release()
    {
        if(released) return;
        released=true;
        Built=false;
        if(Instance==this) Instance=null;
        if(cached==this) cached=null;
        art?.Release();
        art=null!;
        if(bookHandle.IsValid()) Addressables.Release(bookHandle);
        bookHandle=default;
    }
}
