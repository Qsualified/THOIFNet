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

// Replace only the stage initializer's assignments. The native difficulty branches
// (including Reisen) have already computed the base, and the setter fills HP once.
[HarmonyPatch(typeof(BossStageBase),nameof(BossStageBase.ReFreshUI))]
internal static class RoomBossHealth
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
        Transpilers.MethodReplacer(instructions,AccessTools.PropertySetter(typeof(Boss),nameof(Boss.MaxHP)),
            AccessTools.Method(typeof(RoomBossHealth),nameof(SetStageHealth)));

    private static void SetStageHealth(Boss boss,float health)
    {
        float factor=CoopSession.Active && NetworkSession.Instance is {Host:true} room ? room.BossHp/10f : 1f;
        boss.MaxHP=health*factor;
#if THOIFNET_TEST
        if(Plugin.Isolated)
            Plugin.Log.LogInfo($"STAGE HP boss={boss.name} stage={boss.CurrentStageIndex} native={health} factor={factor} max={boss.MaxHP} current={boss.CurHP}");
#endif
    }
}

internal struct PlayerHud
{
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
    private uint epoch,tick,lastTick,appearanceVersion,expectedAppearance;
    private HudAppearance sentAppearance,receivedAppearance;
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
        sentAppearance=receivedAppearance=default;
        expectedAppearance=0;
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
    internal bool ShowBoss(bool host)=>host?BossMax>0:receivedAppearance.ShowBoss(BossMax,epoch,expectedAppearance);
    private void CapturePlayers()
    {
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
            if (HeroDualCombatBridge.HostSingleP1Active && i >= ActorContexts.Actors.Count)
            {
                Players[i] = HeroDualCombatSync.RemoteHud;
                continue;
            }
            var actor=ActorContexts.Actors[i];
            using(actor.Enter())
            {
                var p=actor.Player;var normal=p.PlayerNormal;
                bool hero=CoopSession.InHeroFlow;
                bool downed=hero && actor.Dead;
                Players[i]=new PlayerHud {
                    Hp=downed?0:p.CurHP, MaxHp=hero?actor.Data.勇者模式血量上限:p.MaxHP, Dead=actor.Dead,
                    Energy=p.Energy, MaxEnergy=p.MaxEnergy, Level=p.CurLevel, Coins=actor.Data.CoinInner,
                    Experience=p.CurLevel>=p.MaxLevel || p.CurLevel>=Player.NeedExp.Count?1:p.CurExp/Player.NeedExp[p.CurLevel],
                    // DoubleCure can briefly increment the raw fragment field past the last HUD sprite.
                    Fragments=downed?0:Mathf.Min(2,p.SnowflakeFragment),
                    Q=actor.Data.Q, E=actor.Data.E, QTimes=SpellChange.Instance.QTimes, ETimes=SpellChange.Instance.ETimes,
                    CdQ=normal.FukaCdQ, CdE=normal.FukaCdE, FullCdQ=normal.FullCDQ, FullCdE=normal.FullCDE,
                    ReadyQ=!actor.Dead && normal.SkillReady(), ReadyE=!actor.Dead && normal.SkillReady(1)
                };
                drawCosts(costView);
                var hud=Players[i];hud.CostQ=costQ(costView)??"";hud.CostE=costE(costView)??"";
                var rowQ=actor.Data.Q<0?null:(actor.Data.Q==13 || actor.Data.Q==23) && !normal.First?normal.Row:DataMgr.SpellCardDic[actor.Data.Q];
                var rowE=actor.Data.E<0?null:(actor.Data.E==13 || actor.Data.E==23) && !normal.First?normal.Row:DataMgr.SpellCardDic[actor.Data.E];
                if(rowQ?.costType==1) hud.CostQ=(costView.LD.activeSelf?"100":"")+costView.Numbs[0];
                if(rowE?.costType==1) hud.CostE=(costView.RD.activeSelf?"100":"")+costView.Numbs[0];
                hud.MarksQ=Marks(costView.L);hud.MarksE=Marks(costView.R);hud.DangerQ=costView.LD.activeSelf;hud.DangerE=costView.RD.activeSelf;Players[i]=hud;
            }
        }
    }
    internal bool TryCapture(WorldReplication world)
    {
        // PlayerNormal is a GetComponent call. A destroyed Player can remain
        // in the actor list while the next scene finishes binding its actors.
        if (!CoopSession.Movement)
        {
            int localCount = HeroDualCombatBridge.HostSingleP1Active ? 1 : 2;
            if (ActorContexts.Actors.Count < localCount) return false;
            for (int i = 0; i < localCount; i++)
            {
                var actor = ActorContexts.Actors[i];
                if (!actor.CanSample) return false;
            }
        }
        epoch=NetworkSession.Instance!.Epoch;tick++;Phase=Performance.Phase;
#if THOIFNET_TEST
        // Each movement peer owns one native player. Keep the two wire slots empty.
        if(CoopSession.Movement) Array.Clear(Players,0,Players.Length);
        else
#endif
        CapturePlayers();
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
        return true;
    }
    private void Copy(WorldReplication world)
    {
        for(var i=0;i<2;i++)
        {
            var p=Players[i];world.Health[i]=p.Hp;world.MaxHealth[i]=p.MaxHp;world.Dead[i]=p.Dead;world.Energy[i]=p.Energy;world.MaxEnergy[i]=p.MaxEnergy;world.Levels[i]=p.Level;world.Cooldown[i]=p.CdQ;world.SkillReady[i]=p.ReadyQ;
        }
        world.BossHealth=BossHp;world.BossMaxHealth=BossMax;world.BossStage=Stage;world.BossStageCount=StageCount;
    }
    private void Write(NetDataWriter w)
    {
        w.Put(epoch);w.Put(tick);w.Put(appearanceVersion);w.Put(Phase);
        foreach(var p in Players)
        {
            w.Put(p.Hp);w.Put(p.MaxHp);w.Put(p.Energy);w.Put(p.MaxEnergy);w.Put(p.Experience);w.Put(p.CdQ);w.Put(p.CdE);w.Put(p.FullCdQ);w.Put(p.FullCdE);
            w.Put(p.Coins);w.Put(p.Level);w.Put(p.Fragments);w.Put(p.Q);w.Put(p.E);w.Put(p.QTimes);w.Put(p.ETimes);w.Put(p.Dead);w.Put(p.ReadyQ);w.Put(p.ReadyE);
            w.Put(p.CostQ);w.Put(p.CostE);w.Put(p.MarksQ);w.Put(p.MarksE);w.Put(p.DangerQ);w.Put(p.DangerE);
        }
        w.Put(BossHp);w.Put(BossMax);w.Put(Stage);w.Put(StageCount);w.Put(Countdown);w.Put(Invincible);w.Put(CountdownVisible);
        w.Put(WarningLeft);w.Put(WarningRight);
        w.Put(BattleTimeVisible);w.Put(BattleTime);
        w.Put(EncounterDark);w.Put(IndicatorsVisible);w.Put(Directions);w.Put(Up.x);w.Put(Up.y);w.Put(Left.x);w.Put(Left.y);w.Put(Right.x);w.Put(Right.y);
    }
    internal void Send(NetworkSession session,float now)
    {
        if(!session.Connected) return;
        var assets=(BossName,BossBackground,Portrait,StageName,StageIcon,StageCountIcon);
        if(sentAppearance.Version==0 || sentAppearance.Epoch!=epoch || sentAppearance.Assets!=assets)
        {
            if(++appearanceVersion==0) appearanceVersion=1;
            sentAppearance=new HudAppearance(epoch,appearanceVersion,assets);
            var appearance=session.BeginMessage(Message.HudAppearance);
            Protocol.WriteHudAppearance(appearance,sentAppearance);
            session.SendWritten(Message.HudAppearance);
        }
#if THOIFNET_TEST
        if(!CoopSession.Movement && !HeroDualCombatBridge.HostSingleP1Active) HudPositionTest.Send(session,tick);
#endif
        sample.Reset();
        Write(sample);
        // The epoch and sequence are framing. Compare only what the HUD displays.
        if(now-lastSentAt<.5f && sample.Length==lastSent.Length &&
            sample.Data.AsSpan(8,sample.Length-8).SequenceEqual(lastSent.Data.AsSpan(8,lastSent.Length-8))) return;
        var w=session.BeginMessage(Message.HudValues);
        w.Put(sample.Data,0,sample.Length);
        session.SendLatestWritten(Message.HudValues);
        (sample,lastSent)=(lastSent,sample);
        lastSentAt=now;
    }
    internal void Read(NetDataReader r,WorldReplication world,uint currentEpoch)
    {
        var (incomingEpoch,incomingTick,appearance,phase)=Protocol.ReadHudValuesHeader(r);
        var accept=incomingEpoch==currentEpoch && (!Ready || Protocol.Newer(incomingTick,lastTick));
        for(var i=0;i<2;i++)
        {
            Protocol.Require(r,67);
            var p=new PlayerHud {Hp=Protocol.Float(r),MaxHp=Protocol.Float(r),Energy=Protocol.Float(r),MaxEnergy=Protocol.Float(r),Experience=Protocol.Float(r),CdQ=Protocol.Float(r),CdE=Protocol.Float(r),FullCdQ=Protocol.Float(r),FullCdE=Protocol.Float(r)};
            p.Coins=r.GetInt();p.Level=r.GetInt();p.Fragments=r.GetInt();p.Q=r.GetInt();p.E=r.GetInt();p.QTimes=r.GetInt();p.ETimes=r.GetInt();p.Dead=r.GetBool();p.ReadyQ=r.GetBool();p.ReadyE=r.GetBool();
            p.CostQ=Protocol.ReadString(r,128);p.CostE=Protocol.ReadString(r,128);Protocol.Require(r,6);p.MarksQ=r.GetUShort();p.MarksE=r.GetUShort();p.DangerQ=r.GetBool();p.DangerE=r.GetBool();
            if(p.Level<0 || p.Level>100 || p.MaxHp<0 || p.MaxHp>100 || p.MaxEnergy<0 || p.Fragments< -1 || p.Fragments>2) throw new InvalidDataException("HUD 玩家数据无效");
            if(accept) Players[i]=p;
        }
        Protocol.Require(r,25);
        var hp=Protocol.Float(r);var max=Protocol.Float(r);var stage=r.GetInt();var stages=r.GetInt();var countdown=Protocol.Float(r);var invincible=r.GetBool();var visible=r.GetBool();
        var warningLeft=r.GetBool();var warningRight=r.GetBool();
        var battleTimeVisible=r.GetBool();var battleTime=Protocol.ReadString(r,128);
        Protocol.Require(r,27);var dark=r.GetBool();var indicatorsVisible=r.GetBool();var directions=r.GetByte();
        var up=new Vector2(Protocol.Float(r),Protocol.Float(r));var left=new Vector2(Protocol.Float(r),Protocol.Float(r));var right=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(directions>7) throw new InvalidDataException("HUD 方向指示无效");
        if(accept)
        {
            epoch=currentEpoch;Phase=phase;
            EncounterDark=dark;IndicatorsVisible=indicatorsVisible;Directions=directions;Up=up;Left=left;Right=right;
            BattleTimeVisible=battleTimeVisible;BattleTime=battleTime;WarningLeft=warningLeft;WarningRight=warningRight;BossHp=hp;BossMax=max;Stage=stage;StageCount=stages;Countdown=countdown;Invincible=invincible;CountdownVisible=visible;lastTick=incomingTick;Ready=true;expectedAppearance=appearance;ApplyAppearance(currentEpoch);Copy(world);
        }
    }

    internal void ReadAppearance(NetDataReader r,uint currentEpoch)
    {
        var appearance=Protocol.ReadHudAppearance(r);
        if(!appearance.NewerThan(currentEpoch,receivedAppearance)) return;
        receivedAppearance=appearance;
        ApplyAppearance(currentEpoch);
    }

    private void ApplyAppearance(uint currentEpoch)
    {
        if(!receivedAppearance.Matches(currentEpoch,expectedAppearance)) return;
        (BossName,BossBackground,Portrait,StageName,StageIcon,StageCountIcon)=receivedAppearance.Assets;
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
    private static SpellChange? boundSpell;
    private static Player? hostPlayer;
    private static (bool Panel,bool Health,bool Wallet,bool Dark,bool WalletWanted) lastHostDisplay;
    private static readonly HashSet<Task<Sprite>> pendingHostSprites=new();
    private static Image[] nativeHealthImages=Array.Empty<Image>();
    private static bool[] nativeHealthEnabled=Array.Empty<bool>();
    private static readonly List<HealthCell> healthCells=new();
    private static readonly Vector2 healthCellSize=new(64,70);
    private static (float Hp,float MaxHp,int Fragments)? lastHealth;
    private static (bool Dead,int Hp,int MaxHp)? lastHealthStatus;
    private static bool healthSpritesPending;
    private static NumericText walletCount,skillCountdown,bossCountdown;
    private static int? level;
    private static string levelImageKey="";
    private static readonly Dictionary<int,string> spellIconPaths=new();
    private static readonly int expValue=Shader.PropertyToID("Value");

    private readonly struct HealthCell
    {
        internal readonly GameObject Root;
        internal readonly Image Icon;
        internal readonly RectTransform Rect;
        internal readonly CanvasRenderer Renderer;
        internal readonly Tool036? Animation;

        internal HealthCell(Image icon)
        {
            Icon=icon;Root=icon.gameObject;Rect=icon.rectTransform;Renderer=icon.canvasRenderer;
            icon.TryGetComponent<Tool036>(out var animation);Animation=animation;
        }
    }

    private struct NumericText
    {
        private int? number;
        private string? formatted;

        internal void Draw(Text text,int? value)
        {
            if(formatted==null || number!=value)
            {
                number=value;
                formatted=value?.ToString()??"";
            }
            SetText(text,formatted);
        }
    }

#if THOIFNET_TEST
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
#endif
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
            foreach(Transform child in HealthRoot) healthCells.Add(new HealthCell(child.GetComponent<Image>()));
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
        var cell=new HealthCell(icon);var rect=cell.Rect;rect.anchorMin=rect.anchorMax=new Vector2(0,1);rect.pivot=new Vector2(.5f,.5f);rect.sizeDelta=healthCellSize;rect.anchoredPosition=new Vector2(32,-35);
        healthCells.Add(cell);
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
    private static void SetActive(GameObject go,bool value) {if(go.activeSelf!=value) go.SetActive(value);}
    private static void SetEnabled(Behaviour component,bool value) {if(component.enabled!=value) component.enabled=value;}
    private static void SetText(Text text,string value) {if(text.text!=value) text.text=value;}
    private static void SetFill(Image image,float value)
    {
        value=Mathf.Clamp01(value);
        if(image.fillAmount!=value) image.fillAmount=value;
    }
    private static void SetPosition(RectTransform rect,Vector2 value) {if(!rect.anchoredPosition.Equals(value)) rect.anchoredPosition=value;}
    private static void Visible(GameObject go,bool value) {visibility.Add(go,go.activeSelf);SetActive(go,value);}
    internal static void Clear()
    {
        if(HeroWallet) UnityEngine.Object.Destroy(HeroWallet!.gameObject);
        HeroWallet=null;
        if(nativeHealthRoot!=null) nativeHealthRoot.localScale=nativeHealthScale;
        if(panel!=null) {panel.enabled=true;panel.PropItem.enabled=true;}
        if(boundSpell!=null) boundSpell.enabled=true;
        nativeHealthRoot=null;hostPlayer=null;boundSpell=null;pendingHostSprites.Clear();
        foreach(var pair in visibility) if(pair.Key!=null) SetActive(pair.Key,pair.Value);
        for(var i=0;i<nativeHealthImages.Length;i++) if(nativeHealthImages[i]!=null) nativeHealthImages[i].enabled=nativeHealthEnabled[i];
        nativeHealthImages=Array.Empty<Image>();nativeHealthEnabled=Array.Empty<bool>();
        visibility.Clear();if(healthCanvas!=null) UnityEngine.Object.Destroy(healthCanvas);healthCanvas=null;HealthRoot=null;ownStatus=null;panel=null;sprites.Clear();nextUpdate=0;
        healthCells.Clear();lastHealth=null;lastHealthStatus=null;healthSpritesPending=false;
        walletCount=skillCountdown=bossCountdown=default;level=null;levelImageKey="";spellIconPaths.Clear();
        foreach(var icon in propIcons) if(icon.Image!=null) UnityEngine.Object.Destroy(icon.Image.gameObject);propIcons.Clear();
    }
    private static bool Image(Image image,string key,bool full=false,bool hideWhileLoading=false)
    {
        if(key.Length==0) return true;
        if(!sprites.TryGetValue(key,out var task))
        {
            var path=full?key:DataMgr.AssetPathDic[key];
            task=AssetUtil.LoadSpriteAsync(path.Contains("4K")?ToolFun.Get1K2K4KPath(path):path);sprites.Add(key,task);
        }
        if(!task.IsCompleted)
        {
            if(CoopSession.Host) pendingHostSprites.Add(task);
            if(hideWhileLoading) SetEnabled(image,false);
            return false;
        }
        if(hideWhileLoading) SetEnabled(image,true);
        var sprite=task.GetAwaiter().GetResult();
        if(image.sprite==sprite) return true;
        image.sprite=sprite;
        if((image.type==UnityEngine.UI.Image.Type.Simple || image.type==UnityEngine.UI.Image.Type.Filled) && image.rectTransform.anchorMax-image.rectTransform.anchorMin==Vector2.zero) image.SetNativeSize();
        return true;
    }
    private static void DrawOwnHealth(PlayerHud own)
    {
        var state=(own.Hp,own.MaxHp,own.Fragments);
        var custom=ownStatus!=null;var parent=HealthRoot!;
        // Hero cells retain TransImage; a deferred native load can replace a sprite after our write.
        if(custom && lastHealth==state && !healthSpritesPending) return;
        var needed=Mathf.CeilToInt(own.MaxHp);
        while(healthCells.Count<needed)
        {
            var icon=UnityEngine.Object.Instantiate(healthCells[0].Icon,parent);
            var cell=new HealthCell(icon);
            cell.Rect.SetSiblingIndex(healthCells.Count);
            if(custom) cell.Rect.anchoredPosition=new Vector2(32+66*healthCells.Count,-35);
            healthCells.Add(cell);
        }

        bool pending=false;
        for(var i=0;i<healthCells.Count;i++)
        {
            var cell=healthCells[i];
            SetActive(cell.Root,own.Hp>i || (own.Hp==i && own.Fragments>0));
            if(i>=own.MaxHp) continue;
            var resource=own.Hp>i?EnumBind.HP3:own.Hp==i && own.Fragments>0?(own.Fragments==1?EnumBind.HP1:EnumBind.HP2):EnumBind.HPNone;
            if(!cell.Icon.color.Equals(Color.white)) cell.Icon.color=Color.white;
            if(cell.Renderer.GetAlpha()!=1f) cell.Renderer.SetAlpha(1f);
            if(!Image(cell.Icon,DataMgr.SpritePathDic[resource],true)) pending=true;
            if(cell.Animation!=null && cell.Icon.sprite) SetEnabled(cell.Animation,true);
            if(custom && !cell.Rect.sizeDelta.Equals(healthCellSize)) cell.Rect.sizeDelta=healthCellSize;
        }
        lastHealth=state;healthSpritesPending=pending;
    }
    internal static void Update()
    {
        if(CoopSession.HeroInFlow?.Camp.Phase is CampPhase.Terminal or CampPhase.Rewards ||
            !CoopSession.Host && (Plugin.Instance.LeavingRoom || HeroDualCombatBridge.GuestPlayerStopped))
        {
            hostPlayer=null;
            if(!CoopSession.Host && panel) panel!.gameObject.SetActive(false);
            if(!CoopSession.Host && ActorContexts.Primary is { Id:2 } && BattlePanel.m_Instance)
                SetActive(BattlePanel.m_Instance.gameObject,false);
            if(healthCanvas!=null && healthCanvas.activeSelf) healthCanvas.SetActive(false);
            if(HeroWallet!=null && HeroWallet.gameObject.activeSelf) HeroWallet.gameObject.SetActive(false);
            return;
        }
        var world=NetworkSession.Instance?.World;
        if(!CoopSession.Active || CoopSession.Starting || world==null || !world.Hud.Ready) return;
        if(world.LocalBossCenter is Vector2 center && BattlePanel.m_Instance && Camera.main)
            LocalBossMarker(BattlePanel.m_Instance,Camera.main.WorldToViewportPoint(center));
        if(!CoopSession.Host)
        {
            var ui=UIMgr.Instance;var current=world.Hud;
            var visible=current.BattleTimeVisible;var tipVisible=visible && current.BattleTime.Length>0;
            SetActive(ui.BattleTime.gameObject,visible);SetEnabled(ui.BattleTime,visible);SetText(ui.BattleTime,current.BattleTime);
            SetActive(ui.BattleTimeTip.gameObject,tipVisible);SetEnabled(ui.BattleTimeTip,tipVisible);
        }
        var host=CoopSession.Host;var hud=world.Hud;
        if (!host && HeroDualCombatBridge.ArenaActive)
        {
            // Player.Start bound P2's real spells, props and health. Only the
            // Boss panel belongs to the host and needs to be drawn from HUD data.
            if (HeroDualCombatBridge.ArenaFighting)
                DrawBoss(BattlePanel.Instance,hud,hud.ShowBoss(false));
            return;
        }
        if (CoopSession.HeroInFlow is HeroRun run &&
            HeroDualLifeState.BossHudOnly(host, HeroDualCombatBridge.DualActive, run.Level))
        {
            var native = BattlePanel.Instance;
            SetActive(native.gameObject, !hud.EncounterDark && run.FixedView.HudVisible);
            if (!hud.EncounterDark) DrawBoss(native, hud, hud.ShowBoss(false) && run.FixedView.BossHudVisible);
            return;
        }
#if THOIFNET_TEST
        if(CoopSession.Movement)
        {
            // BattlePanel.DelayShow can hide BossFade without a native boss.
            // Keep the local player panel intact and restore only the host-owned UI.
            if(!host) DrawBoss(BattlePanel.Instance,hud,hud.ShowBoss(false));
            return;
        }
#endif
        var own=hud.Players[host?0:1];
        if(!host)
        {
            if(Time.realtimeSinceStartup<nextUpdate && lastUpdateRevision==hud.Revision) return;
            nextUpdate=Time.realtimeSinceStartup+.05f;lastUpdateRevision=hud.Revision;
        }

        var currentPanel=BattlePanel.Instance;
        var heroFlow=CoopSession.InHeroFlow;
        var hero=CoopSession.HeroInFlow;
        if(!ReferenceEquals(panel,null) && (panel!=currentPanel || nativeHealthRoot!=currentPanel.PlayerHPParent ||
            boundSpell!=currentPanel.SpellChange || HealthRoot==null || heroFlow!=(ownStatus==null) ||
            heroFlow && (HeroWallet==null || HealthRoot.parent!=currentPanel.PlayerHPParent.parent))) Clear();
        if(panel==null)
        {
            panel=currentPanel;
            boundSpell=panel.SpellChange;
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
            SetActive(healthCanvas!,!hud.EncounterDark);
            if(!host) SetActive(panel.gameObject,!hud.EncounterDark && hero!.FixedView.HudVisible);
            if(hud.EncounterDark)
            {
                SetActive(HeroWallet!.gameObject,false);
                if(host) {hostPlayer=player;lastUpdateRevision=hud.Revision;}
                return;
            }
        }
        var energy=own.MaxEnergy>0?own.Energy/own.MaxEnergy:0;
        SetFill(panel.PlayerEnergyImage,energy);SetFill(panel.PlayerEnergyDelayImage,energy);
        var experience=-2.52f+3.82f*Mathf.Clamp01(own.Experience);
        if(panel.ExpMaterial.GetFloat(expValue)!=experience) panel.ExpMaterial.SetFloat(expValue,experience);
        if(level!=own.Level) {level=own.Level;levelImageKey="主角等级数字图片"+own.Level;}
        Image(panel.PlayerLevelNum,levelImageKey);Image(panel.PlayerLevelIcon,"主角等级水晶图片");
        SetActive(panel.PlayerHPParent.gameObject,false);
        if(ownStatus!=null)
        {
            var status=(Dead:own.Dead,Hp:own.Dead?0:Mathf.CeilToInt(own.Hp),MaxHp:own.Dead?0:Mathf.CeilToInt(own.MaxHp));
            if(lastHealthStatus!=status)
            {
                ownStatus.text=status.Dead?"阵亡 · 正在观战":status.Hp+" / "+status.MaxHp;
                lastHealthStatus=status;
            }
        }
        else
        {
            SetActive(HeroWallet!.gameObject,walletWanted);
            walletCount.Draw(HeroWallet.Count,own.Coins);
        }
        DrawOwnHealth(own);
        SetActive(panel.UniqueSkillReady,own.ReadyQ);SetActive(panel.UniqueSkillReady1,own.ReadyE);
        skillCountdown.Draw(panel.UniqueSkillCountDown,own.CdE>0?Mathf.CeilToInt(own.CdE):null);
        var spell=panel.SpellChange;
        Slot(spell,true,own.Q,own.QTimes,own.CdQ,own.FullCdQ,own.ReadyQ);
        Slot(spell,false,own.E,own.ETimes,own.CdE,own.FullCdE,own.ReadyE);
        if(!host)
        {
            foreach(var icon in propIcons)
            {
                Image(icon.Image,icon.Path,true);
                SetEnabled(icon.Image,icon.Image.sprite!=null);
            }
            SetActive(spell.CostQ.gameObject,own.Q>=0);SetActive(spell.CostE.gameObject,own.E>=0);
            if(own.Q>=0) Image(spell.CostQ,own.CostQ);if(own.E>=0) Image(spell.CostE,own.CostE);
            for(var i=0;i<spell.L.Count;i++) SetActive(spell.L[i],own.Q>=0 && (own.MarksQ&(1<<i))!=0);
            for(var i=0;i<spell.R.Count;i++) SetActive(spell.R[i],own.E>=0 && (own.MarksE&(1<<i))!=0);
            SetActive(spell.LD,own.Q>=0 && own.DangerQ);SetActive(spell.RD,own.E>=0 && own.DangerE);

            DrawBoss(panel,hud,hud.ShowBoss(host) && (hero?.FixedView.BossHudVisible??true));
        }
        if(host) {hostPlayer=player;lastUpdateRevision=hud.Revision;}
    }
    private static void LocalBossMarker(BattlePanel panel,Vector3 point)
    {
        var marker=BattleCamera.Marker(point.x,point.y);
        SetActive(panel.Up.gameObject,marker.Direction==1);
        SetActive(panel.Left.gameObject,marker.Direction==2);
        SetActive(panel.Right.gameObject,marker.Direction==4);
        if(marker.Direction==0) return;
        var size=BaseMonoSingleTon<GameManager>.Instance.CanvasScaler.referenceResolution;
        var arrow=marker.Direction==1?panel.Up:marker.Direction==2?panel.Left:panel.Right;
        SetPosition(arrow,new Vector2(marker.X*size.x,marker.Y*size.y));
    }

    private static void DrawBoss(BattlePanel panel,BattleHud hud,bool hasBoss)
    {
        if(panel.BossFade.gameObject.activeSelf!=hasBoss)
        {
            panel.BossFade.gameObject.SetActive(hasBoss);
            if(hasBoss) panel.BossFade.FadeIn(0,true);
        }
        if(hasBoss)
        {
            var fill=hud.BossHp/hud.BossMax;
            SetFill(panel.BossHPImage,fill);SetFill(panel.BossHPDelayImage,fill);SetFill(panel.BossHPImage1,fill);SetFill(panel.BossHPDelayImage1,fill);
            Image(panel.BossName,hud.BossName,hideWhileLoading:true);Image(panel.BossNameBG,hud.BossBackground,hideWhileLoading:true);Image(panel.BossPortrait,hud.Portrait,hideWhileLoading:true);
            if(panel.CurrentStageNum.transId!=hud.StageIcon) panel.CurrentStageNum.UpdateTrans(hud.StageIcon);
            if(panel.TotalStageNum.transId!=hud.StageCountIcon) panel.TotalStageNum.UpdateTrans(hud.StageCountIcon);
            SetText(panel.StageName,hud.StageName);bossCountdown.Draw(panel.CountDownText,Mathf.CeilToInt(hud.Countdown));SetActive(panel.CountDownText.gameObject,hud.CountdownVisible);
            Image(panel.BossHPImage,hud.Invincible?panel.InvincibleHP:panel.NormalHP);
            SetEnabled(panel.Chain,hud.Invincible);SetActive(panel.Chain.gameObject,hud.Invincible);
        }
        SetActive(panel.Parent,hud.IndicatorsVisible);SetActive(panel.WarningL,hud.WarningLeft);SetActive(panel.WarningR,hud.WarningRight);
        if(NetworkSession.Instance?.World.LocalBossCenter!=null) return;
        SetPosition(panel.Up,hud.Up);SetPosition(panel.Left,hud.Left);SetPosition(panel.Right,hud.Right);
        SetActive(panel.Up.gameObject,(hud.Directions&1)!=0);SetActive(panel.Left.gameObject,(hud.Directions&2)!=0);SetActive(panel.Right.gameObject,(hud.Directions&4)!=0);
    }
    private static void Slot(SpellChange spell,bool q,int id,int times,float cd,float full,bool ready)
    {
        var root=q?spell.Q:spell.E;SetActive(root,id>=0);if(id<0) return;
        if(!spellIconPaths.TryGetValue(id,out var path))
        {
            path=ToolFun.PathAdd(DataMgr.AssetPathDic[DataMgr.SpellCardDic[id].iconNormal],"小");
            spellIconPaths.Add(id,path);
        }
        Image(q?spell.QIcon:spell.EIcon,path,true);
        var count=q?spell.TimesQ:spell.TimesE;SetActive(count.gameObject,times<10000);Image(count,spell.Numbs1[Mathf.Clamp(times,0,10)]);
        SetFill(q?spell.FillQ:spell.FillE,times==0?1:full>0?cd/full:0);
        SetActive(q?spell.QReady:spell.EReady,ready);
    }
}
