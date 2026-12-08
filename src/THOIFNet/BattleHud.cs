using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.UI;

namespace THOIFNet;

internal struct PlayerHud
{
    internal Vector3 Position;
    internal float Hp,MaxHp,Energy,MaxEnergy,Experience,CdQ,CdE,FullCdQ,FullCdE;
    internal int Level,Fragments,Q,E,QTimes,ETimes,Coins;
    internal bool Dead,ReadyQ,ReadyE;
    internal string CostQ,CostE;
    internal ushort MarksQ,MarksE;
    internal bool DangerQ,DangerE;
}
internal sealed class BattleHud
{
    internal readonly PlayerHud[] Players=new PlayerHud[2];
    internal bool Ready,Invincible,CountdownVisible,WarningLeft,WarningRight;
    internal float BossHp,BossMax,Countdown;
    internal int Stage,StageCount;
    internal byte Phase;
    internal string BossName="",BossBackground="",Portrait="",StageName="",StageIcon="",StageCountIcon="";
    internal string BattleTime="";
    internal bool BattleTimeVisible;
    internal bool IndicatorsVisible,EncounterDark;
    internal byte Directions;
    internal Vector2 Up,Left,Right;
    private uint epoch,tick,lastTick;
    private NetDataWriter sample=new(), lastSent=new();
    private float lastSentAt;
    private GameObject? costRoot;
    private SpellChange? costView;
    private static readonly Action<SpellChange> drawCosts=AccessTools.MethodDelegate<Action<SpellChange>>(AccessTools.Method(typeof(SpellChange),"SetCost"));
    private static readonly AccessTools.FieldRef<SpellChange,string> costQ=AccessTools.FieldRefAccess<SpellChange,string>("oldCostQ"),costE=AccessTools.FieldRefAccess<SpellChange,string>("oldCostE");
    private static ushort Marks(List<GameObject> list) {ushort result=0;for(var i=0;i<list.Count;i++) if(list[i].activeSelf) result|=(ushort)(1<<i);return result;}
    internal void Clear()
    {
        Ready=false;
        lastSent.Reset();
        ClearBoss();
        if(costRoot!=null) UnityEngine.Object.Destroy(costRoot);
        costRoot=null;
        costView=null;
    }

    private void ClearBoss()
    {
        BossHp=BossMax=Countdown=0;
        Stage=StageCount=0;
        BossName=BossBackground=Portrait=StageName=StageIcon=StageCountIcon="";
        Invincible=CountdownVisible=false;
    }
    internal uint Revision=>CoopSession.Host?tick:lastTick;
    internal void Capture(WorldReplication world)
    {
        epoch=NetworkSession.Instance!.Epoch;tick++;Phase=Performance.Phase;
        if(costView==null)
        {
            costRoot=new GameObject("THOIFNet-ReadonlyCosts");costRoot.SetActive(false);costRoot.transform.SetParent(Plugin.Instance.transform,false);
            costView=UnityEngine.Object.Instantiate(BattlePanel.Instance.SpellChange.gameObject,costRoot.transform).GetComponent<SpellChange>();
            costView.enabled=false;
            foreach(var script in costView.GetComponentsInChildren<MonoBehaviour>(true))
                if(script.GetType().Assembly==typeof(Player).Assembly && !(script is TransImage) && !(script is TransText)) script.enabled=false;
            foreach(var animator in costView.GetComponentsInChildren<Animator>(true)) animator.enabled=false;
            var hidden=costRoot.AddComponent<CanvasGroup>();hidden.alpha=0;hidden.interactable=false;hidden.blocksRaycasts=false;
            // Native SetActiveSafe and cost styling inspect activeInHierarchy.
            costRoot.SetActive(true);
        }
        for(var i=0;i<2;i++)
        {
            var actor=ActorContexts.Actors[i];
            using(actor.Enter())
            {
                var p=actor.Player;var normal=p.PlayerNormal;
                Players[i]=new PlayerHud {Position=p.transform.position,Hp=actor.Dead && CoopSession.InHeroFlow?0:p.CurHP,MaxHp=p.MaxHP,Dead=actor.Dead,Energy=p.Energy,MaxEnergy=p.MaxEnergy,Level=p.CurLevel,Coins=actor.Data.CoinInner,Experience=p.CurLevel>=p.MaxLevel || p.CurLevel>=Player.NeedExp.Count?1:p.CurExp/Player.NeedExp[p.CurLevel],Fragments=actor.Dead && CoopSession.InHeroFlow?0:p.SnowflakeFragment,Q=actor.Data.Q,E=actor.Data.E,QTimes=SpellChange.Instance.QTimes,ETimes=SpellChange.Instance.ETimes,CdQ=normal.FukaCdQ,CdE=normal.FukaCdE,FullCdQ=normal.FullCDQ,FullCdE=normal.FullCDE,ReadyQ=!actor.Dead && normal.SkillReady(),ReadyE=!actor.Dead && normal.SkillReady(1)};
                drawCosts(costView);
                var hud=Players[i];hud.CostQ=costQ(costView)??"";hud.CostE=costE(costView)??"";
                var rowQ=actor.Data.Q<0?null:(actor.Data.Q==13 || actor.Data.Q==23) && !normal.First?normal.Row:DataMgr.SpellCardDic[actor.Data.Q];
                var rowE=actor.Data.E<0?null:(actor.Data.E==13 || actor.Data.E==23) && !normal.First?normal.Row:DataMgr.SpellCardDic[actor.Data.E];
                if(rowQ?.costType==1) hud.CostQ=(costView.LD.activeSelf?"100":"")+costView.Numbs[0];
                if(rowE?.costType==1) hud.CostE=(costView.RD.activeSelf?"100":"")+costView.Numbs[0];
                hud.MarksQ=Marks(costView.L);hud.MarksE=Marks(costView.R);hud.DangerQ=costView.LD.activeSelf;hud.DangerE=costView.RD.activeSelf;Players[i]=hud;
                world.PlayerPositions[i]=p.transform.position;
            }
        }
        var boss=Boss.Instance;
#if THOIFNET_TEST
        if(ConsolidationTest.SkipEarlyBoss(epoch)) boss=null;
#endif
        if(boss!=null)
        {
            BossHp=boss.CurHP;BossMax=boss.MaxHP;Stage=boss.CurrentStageIndex+1;StageCount=boss.Stages.Count;
            BossName=boss.NameSprite;BossBackground=boss.NameBgSprite;Portrait=boss.Portrait;
            StageIcon=BattlePanel.Instance.CurrentStageNum.transId;StageCountIcon=BattlePanel.Instance.TotalStageNum.transId;
            StageName=BattlePanel.Instance.StageName.text;Countdown=boss.CurrentDurationTime;
            Invincible=boss.InvincibleStage;CountdownVisible=BattlePanel.Instance.CountDownText.gameObject.activeSelf;
        }
        else ClearBoss();
        BattleTime=UIMgr.Instance.BattleTime.text;BattleTimeVisible=UIMgr.Instance.BattleTime.isActiveAndEnabled;
        EncounterDark=CoopSession.InHeroFlow && BattleEvent2.m_Go;
        var panel=BattlePanel.Instance;IndicatorsVisible=panel.Parent.activeSelf;
        Directions=(byte)((panel.Up.gameObject.activeSelf?1:0)|(panel.Left.gameObject.activeSelf?2:0)|(panel.Right.gameObject.activeSelf?4:0));
        Up=panel.Up.anchoredPosition;Left=panel.Left.anchoredPosition;Right=panel.Right.anchoredPosition;
        WarningLeft=BattlePanel.Instance.WarningL.activeInHierarchy;WarningRight=BattlePanel.Instance.WarningR.activeInHierarchy;Ready=true;Copy(world);
    }
    private void Copy(WorldReplication world)
    {
        for(var i=0;i<2;i++)
        {
            var p=Players[i];world.PlayerPositions[i]=p.Position;world.Health[i]=p.Hp;world.MaxHealth[i]=p.MaxHp;world.Dead[i]=p.Dead;world.Energy[i]=p.Energy;world.MaxEnergy[i]=p.MaxEnergy;world.Levels[i]=p.Level;world.Cooldown[i]=p.CdQ;world.SkillReady[i]=p.ReadyQ;
        }
        world.BossHealth=BossHp;world.BossMaxHealth=BossMax;world.BossStage=Stage;world.BossStageCount=StageCount;
    }
    internal void Write(NetDataWriter w)
    {
        w.Put(epoch);w.Put(tick);w.Put(Phase);
        foreach(var p in Players)
        {
            w.Put(p.Position.x);w.Put(p.Position.y);w.Put(p.Position.z);w.Put(p.Hp);w.Put(p.MaxHp);w.Put(p.Energy);w.Put(p.MaxEnergy);w.Put(p.Experience);w.Put(p.CdQ);w.Put(p.CdE);w.Put(p.FullCdQ);w.Put(p.FullCdE);
            w.Put(p.Coins);w.Put(p.Level);w.Put(p.Fragments);w.Put(p.Q);w.Put(p.E);w.Put(p.QTimes);w.Put(p.ETimes);w.Put(p.Dead);w.Put(p.ReadyQ);w.Put(p.ReadyE);
            w.Put(p.CostQ);w.Put(p.CostE);w.Put(p.MarksQ);w.Put(p.MarksE);w.Put(p.DangerQ);w.Put(p.DangerE);
        }
        w.Put(BossHp);w.Put(BossMax);w.Put(Stage);w.Put(StageCount);w.Put(Countdown);w.Put(Invincible);w.Put(CountdownVisible);
        w.Put(WarningLeft);w.Put(WarningRight);w.Put(BossName);w.Put(BossBackground);w.Put(Portrait);w.Put(StageName);w.Put(StageIcon);w.Put(StageCountIcon);
        w.Put(BattleTimeVisible);w.Put(BattleTime);
        w.Put(EncounterDark);w.Put(IndicatorsVisible);w.Put(Directions);w.Put(Up.x);w.Put(Up.y);w.Put(Left.x);w.Put(Left.y);w.Put(Right.x);w.Put(Right.y);
    }
    internal void Send(NetworkSession session,float now)
    {
        sample.Reset();
        Write(sample);
        // The epoch and sequence are framing. Compare only what the HUD displays.
        if(now-lastSentAt<.5f && sample.Length==lastSent.Length &&
            sample.Data.AsSpan(8,sample.Length-8).SequenceEqual(lastSent.Data.AsSpan(8,lastSent.Length-8))) return;
        if(session.Connected)
        {
            var w=session.BeginMessage(Message.Hud);
            w.Put(sample.Data,0,sample.Length);
            session.SendLatestWritten(Message.Hud);
        }
        (sample,lastSent)=(lastSent,sample);
        lastSentAt=now;
    }
    internal void Read(NetDataReader r,WorldReplication world,uint currentEpoch)
    {
        Protocol.Require(r,181);var incomingEpoch=r.GetUInt();var incomingTick=r.GetUInt();var phase=r.GetByte();
        if(phase>5) throw new InvalidDataException("Invalid battle phase");
        var accept=incomingEpoch==currentEpoch && (!Ready || Protocol.Newer(incomingTick,lastTick));
        for(var i=0;i<2;i++)
        {
            var p=new PlayerHud {Position=new Vector3(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r)),Hp=Protocol.Float(r),MaxHp=Protocol.Float(r),Energy=Protocol.Float(r),MaxEnergy=Protocol.Float(r),Experience=Protocol.Float(r),CdQ=Protocol.Float(r),CdE=Protocol.Float(r),FullCdQ=Protocol.Float(r),FullCdE=Protocol.Float(r)};
            p.Coins=r.GetInt();p.Level=r.GetInt();p.Fragments=r.GetInt();p.Q=r.GetInt();p.E=r.GetInt();p.QTimes=r.GetInt();p.ETimes=r.GetInt();p.Dead=r.GetBool();p.ReadyQ=r.GetBool();p.ReadyE=r.GetBool();
            p.CostQ=Protocol.ReadString(r,128);p.CostE=Protocol.ReadString(r,128);Protocol.Require(r,6);p.MarksQ=r.GetUShort();p.MarksE=r.GetUShort();p.DangerQ=r.GetBool();p.DangerE=r.GetBool();
            if(p.Level<0 || p.Level>100 || p.MaxHp<0 || p.MaxHp>100 || p.MaxEnergy<0 || p.Fragments< -1 || p.Fragments>2) throw new InvalidDataException("HUD 玩家数据无效");
            if(accept) Players[i]=p;
        }
        var hp=Protocol.Float(r);var max=Protocol.Float(r);var stage=r.GetInt();var stages=r.GetInt();var countdown=Protocol.Float(r);var invincible=r.GetBool();var visible=r.GetBool();
        var warningLeft=r.GetBool();var warningRight=r.GetBool();var name=Protocol.ReadString(r,128);var background=Protocol.ReadString(r,128);var portrait=Protocol.ReadString(r,128);var stageName=Protocol.ReadString(r,128);var stageIcon=Protocol.ReadString(r,128);var stageCountIcon=Protocol.ReadString(r,128);
        Protocol.Require(r,1);var battleTimeVisible=r.GetBool();var battleTime=Protocol.ReadString(r,128);
        Protocol.Require(r,27);var dark=r.GetBool();var indicatorsVisible=r.GetBool();var directions=r.GetByte();
        var up=new Vector2(Protocol.Float(r),Protocol.Float(r));var left=new Vector2(Protocol.Float(r),Protocol.Float(r));var right=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(directions>7) throw new InvalidDataException("HUD 方向指示无效");
        if(accept)
        {
            Phase=phase;
            EncounterDark=dark;IndicatorsVisible=indicatorsVisible;Directions=directions;Up=up;Left=left;Right=right;
            BattleTimeVisible=battleTimeVisible;BattleTime=battleTime;WarningLeft=warningLeft;WarningRight=warningRight;BossHp=hp;BossMax=max;Stage=stage;StageCount=stages;Countdown=countdown;Invincible=invincible;CountdownVisible=visible;BossName=name;BossBackground=background;Portrait=portrait;StageName=stageName;StageIcon=stageIcon;StageCountIcon=stageCountIcon;lastTick=incomingTick;Ready=true;Copy(world);
        }
    }
}
internal static class CoopHud
{
    private static BattlePanel? panel;
    internal static RectTransform? HealthRoot;
    private static Text? ownStatus;
    internal static TempPlayerUI? HeroWallet;
    // Native panels all sort at 0, so anything below that renders underneath them.
    private const int HealthSortingOrder=-1;
    private static GameObject? healthCanvas;
    private static Vector3 nativeHealthScale;
    private static RectTransform? nativeHealthRoot;
    private static SpellChange? hostSpell;
    private static Player? hostPlayer;
    private static (bool Panel,bool Health,bool Wallet,bool Dark,bool WalletWanted) lastHostDisplay;
    private static readonly HashSet<Task<Sprite>> pendingHostSprites=new();
    private static Image[] nativeHealthImages=Array.Empty<Image>();
    private static bool[] nativeHealthEnabled=Array.Empty<bool>();
    internal static bool HealthVisible
    {
        get
        {
            if(HealthRoot==null || !HealthRoot.gameObject.activeInHierarchy) return false;
            var previous=new Vector2(float.NegativeInfinity,0);
            foreach(var image in HealthRoot.GetComponentsInChildren<Image>())
            {
                if(!image.isActiveAndEnabled || image.sprite==null || image.color.a<.99f || image.canvasRenderer.GetAlpha()<.99f || image.canvasRenderer.cull || image.rectTransform.rect.width<=0 || image.rectTransform.lossyScale.x==0) return false;
                foreach(var group in image.GetComponentsInParent<CanvasGroup>()) if(group.alpha<.99f) return false;
                var canvas=image.canvas;var point=RectTransformUtility.WorldToScreenPoint(canvas.renderMode==RenderMode.ScreenSpaceOverlay?null:canvas.worldCamera,image.rectTransform.position);
                if(point.x<0 || point.x>Screen.width*.5f || point.y<Screen.height*.75f || point.y>Screen.height || Vector2.Distance(previous,point)<1) return false;
                previous=point;
            }
            return true;
        }
    }
    private static void HideOriginalHealth(RectTransform source)
    {
        nativeHealthImages=source.GetComponentsInChildren<Image>(true);nativeHealthEnabled=new bool[nativeHealthImages.Length];
        for(var i=0;i<nativeHealthImages.Length;i++) {nativeHealthEnabled[i]=nativeHealthImages[i].enabled;nativeHealthImages[i].enabled=false;nativeHealthImages[i].canvasRenderer.Clear();}
        Visible(source.gameObject,false);
    }
    private static void CreateHealthRow()
    {
        var source=panel!.PlayerHPParent;nativeHealthRoot=source;nativeHealthScale=source.localScale;
        if(CoopSession.HeroHooksActive)
        {
            HealthRoot=UnityEngine.Object.Instantiate(source,source.parent,false);
            healthCanvas=HealthRoot.gameObject;
            foreach(var animation in HealthRoot.GetComponentsInChildren<Tool036>(true)) animation.enabled=false;
            HideOriginalHealth(source);
            var native=UIMgr.Instance.TempPlayerUI1;
            var wallet=UnityEngine.Object.Instantiate(native,native.transform.parent,false);
            HeroWallet=wallet.GetComponent<TempPlayerUI>();
            HeroWallet.enabled=false;
            wallet.GetComponent<CanvasGroup>().alpha=1;
            wallet.SetActive(true);
            return;
        }
        // Every native panel lives in the UIMgr root canvas, which sorts at 0. This overlay used to
        // sort at 100, so it drew over the pause menu; hiding it instead made it disappear, which is
        // not what was asked either. Sorting below the native canvas keeps the row on screen while
        // the pause menu and every other native panel draw on top of it.
        healthCanvas=new GameObject("THOIFNet-HealthHUD",typeof(RectTransform),typeof(Canvas),typeof(CanvasScaler));
        UnityEngine.Object.DontDestroyOnLoad(healthCanvas);
        var canvas=healthCanvas.GetComponent<Canvas>();canvas.renderMode=RenderMode.ScreenSpaceOverlay;canvas.sortingOrder=HealthSortingOrder;
        var scaler=healthCanvas.GetComponent<CanvasScaler>();scaler.uiScaleMode=CanvasScaler.ScaleMode.ScaleWithScreenSize;scaler.referenceResolution=new Vector2(1920,1080);scaler.matchWidthOrHeight=.5f;
        var row=new GameObject("THOIFNet-OwnHealth",typeof(RectTransform));row.transform.SetParent(healthCanvas.transform,false);
        HealthRoot=row.GetComponent<RectTransform>();HealthRoot.anchorMin=HealthRoot.anchorMax=new Vector2(0,1);HealthRoot.pivot=new Vector2(0,1);HealthRoot.anchoredPosition=new Vector2(170,-60);HealthRoot.sizeDelta=new Vector2(660,100);
        var first=new GameObject("Snowflake",typeof(RectTransform),typeof(CanvasRenderer),typeof(Image));first.transform.SetParent(row.transform,false);
        var icon=first.GetComponent<Image>();icon.preserveAspect=true;icon.raycastTarget=false;
        var rect=first.GetComponent<RectTransform>();rect.anchorMin=rect.anchorMax=new Vector2(0,1);rect.pivot=new Vector2(.5f,.5f);rect.sizeDelta=new Vector2(64,70);rect.anchoredPosition=new Vector2(32,-35);
#if THOIFNET_TEST
        if(ResponseTest.Enabled) source.localScale=Vector3.zero; // Visibility must not depend on the animated native branch.
#endif
        HideOriginalHealth(source);
        var label=new GameObject("THOIFNet-OwnHealthText",typeof(RectTransform),typeof(CanvasRenderer),typeof(Text));
        label.transform.SetParent(row.transform,false);ownStatus=label.GetComponent<Text>();ownStatus.font=panel.StageName.font;ownStatus.fontSize=16;ownStatus.alignment=TextAnchor.MiddleLeft;ownStatus.color=Color.white;ownStatus.raycastTarget=false;
        var textRect=label.GetComponent<RectTransform>();textRect.anchorMin=textRect.anchorMax=new Vector2(0,1);textRect.pivot=new Vector2(0,1);textRect.anchoredPosition=new Vector2(0,-68);textRect.sizeDelta=new Vector2(600,25);
    }
    private static readonly Dictionary<string,Task<Sprite>> sprites=new Dictionary<string,Task<Sprite>>();
    private static float nextUpdate;
    private static uint lastUpdateRevision;
    private static readonly Dictionary<GameObject,bool> visibility=new Dictionary<GameObject,bool>();
    private static readonly List<(Image Image,string Path)> propIcons=new List<(Image,string)>();
    internal static void HeroPropsReady(int[] ids)
    {
        if (panel==null || CoopSession.Host) return;
        foreach(var entry in propIcons) UnityEngine.Object.Destroy(entry.Image.gameObject);
        propIcons.Clear();
        DrawProps(ids);
    }
    private static void DrawProps(IEnumerable<int> ids)
    {
        if(CoopSession.HeroHooksActive)
        {
            panel!.PropItem.Show(ids.Select(id=>new Prop(id,0)).ToList());
            foreach(var icon in panel.PropItem.GetComponentsInChildren<TransImage>())
            {
                if(icon.sprite) continue;
                // The native row creates its Image before its addressable sprite arrives.
                // Keep that Image transparent until Unity dirties it with the original art.
                icon.canvasRenderer.SetAlpha(0);
                icon.RegisterDirtyVerticesCallback(Reveal);
                void Reveal()
                {
                    if(!icon.sprite) return;
                    icon.canvasRenderer.SetAlpha(1);
                    icon.UnregisterDirtyVerticesCallback(Reveal);
                }
            }
            return;
        }
        foreach(var id in ids)
        {
            var icon=new GameObject("THOIFNet-Prop",typeof(RectTransform),typeof(Image));
            icon.transform.SetParent(panel!.PropItem.transform,false);
            var itemImage=icon.GetComponent<Image>();
            itemImage.enabled=false;
            propIcons.Add((itemImage,ToolFun.PathAdd(DataMgr.AssetPathDic[DataMgr.PropsDic[id].iconNormal],"小")));
        }
        var native=panel!.PropItem;
        native.GetComponent<HorizontalLayoutGroup>().spacing=native.Spacing[Mathf.Clamp(propIcons.Count-1,0,native.Spacing.Count-1)];
    }
    private static void Visible(GameObject go,bool value) {visibility.Add(go,go.activeSelf);go.SetActive(value);}
    internal static void Clear()
    {
        if(HeroWallet) UnityEngine.Object.Destroy(HeroWallet!.gameObject);
        HeroWallet=null;
        if(nativeHealthRoot!=null) nativeHealthRoot.localScale=nativeHealthScale;
        if(panel!=null) {panel.enabled=true;panel.SpellChange.enabled=true;panel.PropItem.enabled=true;}
        nativeHealthRoot=null;hostPlayer=null;hostSpell=null;pendingHostSprites.Clear();
        foreach(var pair in visibility) if(pair.Key!=null) pair.Key.SetActive(pair.Value);
        for(var i=0;i<nativeHealthImages.Length;i++) if(nativeHealthImages[i]!=null) nativeHealthImages[i].enabled=nativeHealthEnabled[i];
        nativeHealthImages=Array.Empty<Image>();nativeHealthEnabled=Array.Empty<bool>();
        visibility.Clear();if(healthCanvas!=null) UnityEngine.Object.Destroy(healthCanvas);healthCanvas=null;HealthRoot=null;ownStatus=null;panel=null;sprites.Clear();nextUpdate=0;
        foreach(var icon in propIcons) if(icon.Image!=null) UnityEngine.Object.Destroy(icon.Image.gameObject);propIcons.Clear();
    }
    private static void Image(Image image,string key,bool full=false)
    {
        if(key.Length==0) return;
        if(!sprites.TryGetValue(key,out var task))
        {
            var path=full?key:DataMgr.AssetPathDic[key];
            task=AssetUtil.LoadSpriteAsync(path.Contains("4K")?ToolFun.Get1K2K4KPath(path):path);sprites.Add(key,task);
        }
        if(!task.IsCompleted)
        {
            if(CoopSession.Host) pendingHostSprites.Add(task);
            if(image==panel!.BossPortrait || image==panel.BossName || image==panel.BossNameBG) image.enabled=false;
            return;
        }
        if(image==panel!.BossPortrait || image==panel.BossName || image==panel.BossNameBG) image.enabled=true;
        var sprite=task.GetAwaiter().GetResult();
        if(image.sprite==sprite) return;
        image.sprite=sprite;
        if((image.type==UnityEngine.UI.Image.Type.Simple || image.type==UnityEngine.UI.Image.Type.Filled) && image.rectTransform.anchorMax-image.rectTransform.anchorMin==Vector2.zero) image.SetNativeSize();
    }
    internal static void Update()
    {
        if(CoopSession.HeroInFlow?.Camp.Phase is CampPhase.Terminal or CampPhase.Rewards)
        {
            hostPlayer=null;
            if(!CoopSession.Host && panel) panel!.gameObject.SetActive(false);
            if(healthCanvas!=null && healthCanvas.activeSelf) healthCanvas.SetActive(false);
            if(HeroWallet!=null && HeroWallet.gameObject.activeSelf) HeroWallet.gameObject.SetActive(false);
            return;
        }
        var world=NetworkSession.Instance?.World;
        if(!CoopSession.Active || CoopSession.Starting || world==null || !world.Hud.Ready) return;
        if(!CoopSession.Host)
        {
            var ui=UIMgr.Instance;var current=world.Hud;
            ui.BattleTime.gameObject.SetActive(current.BattleTimeVisible);ui.BattleTime.enabled=current.BattleTimeVisible;ui.BattleTime.text=current.BattleTime;
            ui.BattleTimeTip.gameObject.SetActive(current.BattleTimeVisible && current.BattleTime.Length>0);ui.BattleTimeTip.enabled=current.BattleTimeVisible && current.BattleTime.Length>0;
        }
        var host=CoopSession.Host;var hud=world.Hud;var own=hud.Players[host?0:1];
        if(!host)
        {
            if(Time.realtimeSinceStartup<nextUpdate && lastUpdateRevision==hud.Revision) return;
            nextUpdate=Time.realtimeSinceStartup+.05f;lastUpdateRevision=hud.Revision;
        }

        var currentPanel=BattlePanel.Instance;
        var heroFlow=CoopSession.InHeroFlow;
        var hero=CoopSession.HeroInFlow;
        if(host && panel!=null && (panel!=currentPanel || nativeHealthRoot!=currentPanel.PlayerHPParent ||
            hostSpell!=currentPanel.SpellChange || HealthRoot==null ||
            heroFlow && (HeroWallet==null || HealthRoot.parent!=currentPanel.PlayerHPParent.parent))) Clear();
        if(panel==null)
        {
            panel=currentPanel;
            if(host) hostSpell=panel.SpellChange;
            if(!CoopSession.Host)
            {
                panel.enabled=false;panel.SpellChange.enabled=false;panel.PropItem.enabled=false;
                Visible(panel.BE.transform.parent.gameObject,false);Visible(panel.Fever,false);Visible(panel.嗨到爆,false);
                Visible(panel.Coin.transform.parent.gameObject,false);
                foreach(var cost in panel.SpellChange.L) Visible(cost,false);foreach(var cost in panel.SpellChange.R) Visible(cost,false);
                Visible(panel.SpellChange.LD,false);Visible(panel.SpellChange.RD,false);
                Visible(panel.SpellChange.CostQ.gameObject,false);Visible(panel.SpellChange.CostE.gameObject,false);
                var data=heroFlow ? hero!.Personal(2) : UnityEngine.Object.Instantiate(CoopSession.Template);
                if (!heroFlow) EquipmentCatalog.Apply(data,NetworkSession.Instance!.Lobby.Choices[1],2);
                foreach(Transform child in panel.PropItem.transform) Visible(child.gameObject,false);
                Visible(panel.PropItem.gameObject,true);
                DrawProps(heroFlow ? hero!.Camp.GuestProps : data.CurEquipPropsMain.Select(p=>p.ID).Where(id=>id>=0 && DataMgr.PropsDic[id].type!=3));
                if (!heroFlow) UnityEngine.Object.Destroy(data);
                // Hero battles use the original panel fade on entry and same-scene retry.
                Visible(panel.gameObject,!heroFlow);Visible(panel.Old,true);Visible(panel.New,false);
                Visible(panel.Parent,false);Visible(panel.WarningL,false);Visible(panel.WarningR,false);
                Visible(panel.Up.gameObject,false);Visible(panel.Left.gameObject,false);Visible(panel.Right.gameObject,false);
                panel.PanelFade.FadeIn(heroFlow?panel.FadeInTime:0,true);
                panel.ExpGo.SetActive(true);panel.PlayerFade.gameObject.SetActive(true);panel.PlayerFade.FadeIn(0,true);Visible(panel.BossFade.gameObject,false);
                Plugin.Log.LogInfo("Native client HUD initialized for P2");
            }
            CreateHealthRow();
        }

        var player=host?ActorContexts.Actors[0].Player:null;
        var walletWanted=hero?.Camp.Phase==CampPhase.Fighting && !Plugin.Instance.Paused;
        if(host)
        {
            var display=(panel.gameObject.activeInHierarchy,HealthRoot!.gameObject.activeInHierarchy,
                HeroWallet!=null && HeroWallet.gameObject.activeInHierarchy,hud.EncounterDark,walletWanted);
            if(player==hostPlayer && lastUpdateRevision==hud.Revision && display==lastHostDisplay &&
               (hud.EncounterDark || !nativeHealthRoot!.gameObject.activeSelf))
            {
                bool spriteCompleted=false;
                foreach(var task in pendingHostSprites)
                    if(task.IsCompleted) {spriteCompleted=true;break;}
                if(!spriteCompleted) return;
            }
            lastHostDisplay=display;
            hostPlayer=null;
            pendingHostSprites.Clear();
        }

        if(heroFlow)
        {
            healthCanvas!.SetActive(!hud.EncounterDark);
            if(!host) panel.gameObject.SetActive(!hud.EncounterDark && hero!.FixedView.HudVisible);
            if(hud.EncounterDark)
            {
                HeroWallet!.gameObject.SetActive(false);
                if(host) {hostPlayer=player;lastUpdateRevision=hud.Revision;}
                return;
            }
        }
        panel.PlayerEnergyImage.fillAmount=own.MaxEnergy>0?own.Energy/own.MaxEnergy:0;
        panel.PlayerEnergyDelayImage.fillAmount=panel.PlayerEnergyImage.fillAmount;
        panel.ExpMaterial.SetFloat("Value",-2.52f+3.82f*Mathf.Clamp01(own.Experience));
        Image(panel.PlayerLevelNum,"主角等级数字图片"+own.Level);Image(panel.PlayerLevelIcon,"主角等级水晶图片");
        var parent=HealthRoot!;
        panel.PlayerHPParent.gameObject.SetActive(false);
        int statusRows=ownStatus ? 1 : 0;
        if(ownStatus) ownStatus!.text=own.Dead?"阵亡 · 正在观战":Mathf.CeilToInt(own.Hp)+" / "+Mathf.CeilToInt(own.MaxHp);
        else
        {
            HeroWallet!.gameObject.SetActive(walletWanted);
            HeroWallet.Count.text=own.Coins.ToString();
        }
        while(parent.childCount-statusRows<Mathf.CeilToInt(own.MaxHp))
        {
            var clone=UnityEngine.Object.Instantiate(parent.GetChild(0).gameObject,parent);clone.transform.SetSiblingIndex(parent.childCount-statusRows-1);
        }
        for(var i=0;i<parent.childCount-statusRows;i++)
        {
            var child=parent.GetChild(i);var cell=child.GetComponent<RectTransform>();if(ownStatus) {cell.anchoredPosition=new Vector2(32+66*i,-35);cell.sizeDelta=new Vector2(64,70);}
            child.gameObject.SetActive(own.Hp>i || (own.Hp==i && own.Fragments>0));
            if(i>=own.MaxHp) continue;
            var resource=own.Hp>i?EnumBind.HP3:own.Hp==i && own.Fragments>0?(own.Fragments==1?EnumBind.HP1:EnumBind.HP2):EnumBind.HPNone;
            var icon=child.GetComponent<Image>();icon.color=Color.white;icon.canvasRenderer.SetAlpha(1);
            Image(icon,DataMgr.SpritePathDic[resource],true);
            if(!ownStatus && icon.sprite && child.TryGetComponent<Tool036>(out var animation)) animation.enabled=true;
            if(ownStatus) cell.sizeDelta=new Vector2(64,70);
        }
        panel.UniqueSkillReady.SetActive(own.ReadyQ);panel.UniqueSkillReady1.SetActive(own.ReadyE);
        panel.UniqueSkillCountDown.text=own.CdE>0?Mathf.CeilToInt(own.CdE).ToString():"";
        var spell=panel.SpellChange;
        Slot(spell,true,own.Q,own.QTimes,own.CdQ,own.FullCdQ,own.ReadyQ);
        Slot(spell,false,own.E,own.ETimes,own.CdE,own.FullCdE,own.ReadyE);
        if(!CoopSession.Host)
        {
            foreach(var icon in propIcons)
            {
                Image(icon.Image,icon.Path,true);
                icon.Image.enabled=icon.Image.sprite!=null;
            }
            spell.CostQ.gameObject.SetActive(own.Q>=0);spell.CostE.gameObject.SetActive(own.E>=0);
            if(own.Q>=0) Image(spell.CostQ,own.CostQ);if(own.E>=0) Image(spell.CostE,own.CostE);
            for(var i=0;i<spell.L.Count;i++) spell.L[i].SetActive(own.Q>=0 && (own.MarksQ&(1<<i))!=0);
            for(var i=0;i<spell.R.Count;i++) spell.R[i].SetActive(own.E>=0 && (own.MarksE&(1<<i))!=0);
            spell.LD.SetActive(own.Q>=0 && own.DangerQ);spell.RD.SetActive(own.E>=0 && own.DangerE);
        }
        if(!CoopSession.Host)
        {
            var hasBoss=hud.BossMax>0 && (CoopSession.HeroInFlow?.FixedView.BossHudVisible??true);
            if(panel.BossFade.gameObject.activeSelf!=hasBoss)
            {
                panel.BossFade.gameObject.SetActive(hasBoss);
                if(hasBoss) panel.BossFade.FadeIn(0,true);
            }
            if(hasBoss)
            {
                var fill=Mathf.Clamp01(hud.BossHp/hud.BossMax);
                panel.BossHPImage.fillAmount=fill;panel.BossHPDelayImage.fillAmount=fill;panel.BossHPImage1.fillAmount=fill;panel.BossHPDelayImage1.fillAmount=fill;
                Image(panel.BossName,hud.BossName);Image(panel.BossNameBG,hud.BossBackground);Image(panel.BossPortrait,hud.Portrait);
                if(panel.CurrentStageNum.transId!=hud.StageIcon) panel.CurrentStageNum.UpdateTrans(hud.StageIcon);
                if(panel.TotalStageNum.transId!=hud.StageCountIcon) panel.TotalStageNum.UpdateTrans(hud.StageCountIcon);
                panel.StageName.text=hud.StageName;panel.CountDownText.text=Mathf.CeilToInt(hud.Countdown).ToString();panel.CountDownText.gameObject.SetActive(hud.CountdownVisible);
                Image(panel.BossHPImage,hud.Invincible?panel.InvincibleHP:panel.NormalHP);
                panel.Chain.enabled=hud.Invincible;panel.Chain.gameObject.SetActive(hud.Invincible);
            }
            panel.Parent.SetActive(hud.IndicatorsVisible);panel.WarningL.SetActive(hud.WarningLeft);panel.WarningR.SetActive(hud.WarningRight);
            panel.Up.anchoredPosition=hud.Up;panel.Left.anchoredPosition=hud.Left;panel.Right.anchoredPosition=hud.Right;
            panel.Up.gameObject.SetActive((hud.Directions&1)!=0);panel.Left.gameObject.SetActive((hud.Directions&2)!=0);panel.Right.gameObject.SetActive((hud.Directions&4)!=0);
        }
        if(host) {hostPlayer=player;lastUpdateRevision=hud.Revision;}
    }
    private static void Slot(SpellChange spell,bool q,int id,int times,float cd,float full,bool ready)
    {
        var root=q?spell.Q:spell.E;root.SetActive(id>=0);if(id<0) return;
        var row=DataMgr.SpellCardDic[id];
        Image(q?spell.QIcon:spell.EIcon,ToolFun.PathAdd(DataMgr.AssetPathDic[row.iconNormal],"小"),true);
        var count=q?spell.TimesQ:spell.TimesE;count.gameObject.SetActive(times<10000);Image(count,spell.Numbs1[Mathf.Clamp(times,0,10)]);
        (q?spell.FillQ:spell.FillE).fillAmount=times==0?1:full>0?Mathf.Clamp01(cd/full):0;
        (q?spell.QReady:spell.EReady).SetActive(ready);
    }
}
