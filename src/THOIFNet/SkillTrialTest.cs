#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private readonly bool skillEnabled=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_SKILL_TRIAL")=="1";
    private readonly bool worldEnabled=Environment.GetEnvironmentVariable("THOIFNET_SKILL_WORLD")=="1";
    private bool SkillTrial=>ClownpiecePattern && skillEnabled;
    private bool SkillWorld=>SkillTrial && worldEnabled;
    private LoadoutSelection SkillLoadout(int slot)=>new(empty.Props,
        SkillWorld?new[]{13,slot==0?9:5,-1,-1}:new[]{6,4,-1,-1});

    private static MovementPilotTest? skillProbe;
    private Harmony? skillHooks;
    private Coroutine? skillRun;
    private string? skillFailure;
    private BattlePanel? skillPanel;
    private bool priorShow,priorActive,priorEnabled;
    private int skillEnterTaskId=-1,staleEnterTimerFired;
    private int releaseRequests,spellClearEvents,radiusClearEvents,freezeEvents,peerSignals,worldReports;
    private bool breakingShield,clearSent,clearReceived;
    private Vector2 clearOrigin;
    private float clearRadius;
    private int hostGuestClearCount,jueDuiLingDuCount;
    private float guestSpeed=1,guestDisarm,rawSpeed=1,rawDisarm;
    private bool guestAlive,measureSteps;
    private float baselineStepDist,slowedStepDist;
    private readonly Dictionary<Bullet,Vector2> lastFireballs=new();

    private static void RequireSkill(bool ok,string reason)
    {
        if(!ok) throw new InvalidOperationException("Skill trial: "+reason);
    }

    private IEnumerator WaitSkill(Func<bool> cond,float timeoutSec,string label)
    {
        double deadline=Time.realtimeSinceStartupAsDouble+timeoutSec;
        while(true)
        {
            if(skillFailure!=null) throw new InvalidOperationException($"Skill trial P{actor.Id} {label}: {skillFailure}");
            if(cond()) yield break;
            if(Time.realtimeSinceStartupAsDouble>=deadline)
                throw new TimeoutException($"Skill trial P{actor.Id} epoch {room.Epoch}: {label} after {timeoutSec}s");
            yield return null;
        }
    }

    private void PrepareSkill()
    {
        skillPanel=BattlePanel.Instance;
        priorShow=skillPanel.ShowUI;
        priorActive=skillPanel.gameObject.activeSelf;
        priorEnabled=skillPanel.SpellChange.enabled;
        skillProbe=this;
        skillHooks=new Harmony("org.dongfang.thoifnet.skill-trial");
        skillHooks.Patch(AccessTools.Method(typeof(EventMgr),"ExecuteEvent",new[]{typeof(string),typeof(object[]),typeof(int)}),
            prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(SkillEvent)));
        skillHooks.Patch(AccessTools.Method(typeof(PlayerNormal),"ReleaseSkill"),
            prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(SkillRequest)));
        if(SkillWorld && room.Host)
            skillHooks.Patch(AccessTools.Method(typeof(Bullet),"JueDuiLingDu"),
                prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(SkillFreeze)));
    }

    private void OpenSkill()
    {
        var battle=BaseSingleTon<BattleManager>.Instance;
        var epoch=room.Epoch;
        battle.m_Enter=.5f;
        skillEnterTaskId=TimeManager.Timer.AddTimeTask(id=>{
            if(room.Epoch!=epoch || id!=skillEnterTaskId || skillProbe!=this)
            {
                staleEnterTimerFired++;
                return;
            }
            skillEnterTaskId=-1;
            battle.m_Enter=0;
        },1000);
        var panel=BattlePanel.Instance;
        panel.ShowUI=true;
        panel.gameObject.SetActive(true);
        panel.SpellChange.enabled=true;
        var spell=SpellChange.Instance;
        if(spell.PlayerNormal!=actor.Player.PlayerNormal || spell.QTimes<=0 || spell.ETimes<=0) spell.Init();
        RequireSkill(spell==panel.SpellChange && spell.PlayerNormal==actor.Player.PlayerNormal &&
            spell.QTimes>0 && spell.ETimes>0 && battle.m_Enter>0 && staleEnterTimerFired==0,"opening state");
        skillRun=Plugin.Instance.StartCoroutine(RunSkill());
    }

    private static void SkillRequest(PlayerNormal __instance)
    {
        if(skillProbe is {} pilot && __instance==pilot.actor.Player.PlayerNormal) pilot.releaseRequests++;
    }

    private static bool SkillEvent(string __0,object[]? __1)
    {
        if(skillProbe is not {} pilot) return true;
        if(__0==EventName.SpellCardDesBullet) pilot.spellClearEvents++;
        else if(__0==EventName.DesPlayerRadiusEnemyBullets) pilot.radiusClearEvents++;
        else if(__0==EventName.JueDuiLingDu) pilot.freezeEvents++;
        if(__0!=EventName.DesPlayerRadiusEnemyBullets || pilot.room.Host || !pilot.breakingShield) return true;
        if(__1==null || __1.Length==0 || pilot.clearSent)
        {
            pilot.skillFailure??="missing or duplicate shield shockwave";
            return false;
        }
        try
        {
            float radius=Convert.ToSingle(__1[__1.Length>1?1:0]);
            if(!Mathf.Approximately(radius,10f))
            {
                pilot.skillFailure??=$"unexpected shield radius {radius}";
                return false;
            }
            var point=Player.Heart.position;
            pilot.Send(Control.SkillClear,w=>{w.Put(point.x);w.Put(point.y);w.Put(radius);});
            pilot.clearSent=true;
        }
        catch(Exception ex)
        {
            pilot.skillFailure??="shield shockwave forwarding failed: "+ex.Message;
        }
        return false;
    }

    private static bool ActiveFireball(Bullet b)=>b && (int)b.BulletType==SuikaPatternTest.Fireball &&
        b.isFromEnemy && b.gameObject.activeInHierarchy && !b.isDestoryed;

    private static void SkillFreeze(Bullet __instance)
    {
        if(skillProbe is {} pilot && PlayerNormal.E==1 && ActiveFireball(__instance)) pilot.jueDuiLingDuCount++;
    }

    private static void TapSkill(bool q)
    {
        GameInput.Apply(new GameInput{MouseAim=true,Change=q?1:0,Skill=q?0:1});
        GameInput.Apply(new GameInput{MouseAim=true});
    }

    private IEnumerator RunSkill()
    {
        var player=actor.Player;
        var normal=player.PlayerNormal;
        var spell=SpellChange.Instance;
        var battle=BaseSingleTon<BattleManager>.Instance;
        player.CurLevel=player.MaxLevel;
        if(!SkillWorld && room.Epoch==1)
        {
            int charges=spell.QTimes;
            RequireSkill(battle.m_Enter>0 && normal.CostEnough(6,DataMgr.SpellCardDic[6].cost[0]) &&
                !normal.SkillReady(0),"opening readiness");
            TapSkill(true);
            RequireSkill(releaseRequests>0 && PlayerNormal.Q==0 && charges==spell.QTimes &&
                player.CurLevel==player.MaxLevel && battle.m_Enter>0,"opening Q");
            Plugin.Log.LogInfo($"PILOT verify skill-open-gate P{actor.Id} enter={battle.m_Enter} QTimes={charges}");
            // Done stops Tick, so both sides must have emitted Started first.
            yield return WaitSkill(()=>sent>0 && peerStep>0,1,"opening step exchange");
        }
        else
        {
            yield return WaitSkill(()=>battle.m_Enter<=0,3,"opening gate clear");
            yield return WaitSkill(()=>peerStep>0,5,"peer step before skill barriers");
            RequireSkill(staleEnterTimerFired==0,"stale opening callback");
            if(SkillWorld) yield return RunSkillWorld();
            else yield return RunSkillPersonal();
        }
        RequireSkill(staleEnterTimerFired==0,"cross-epoch timer");
        done=true;
        Send(Control.Done);
    }

    private IEnumerator RunSkillPersonal()
    {
        var p=actor.Player;
        var normal=p.PlayerNormal;
        var spell=SpellChange.Instance;
        var panel=BattlePanel.Instance;
        int charges=spell.QTimes;
        yield return WaitSkill(()=>normal.SkillReady(0),5,"hidden panel Q readiness");
        RequireSkill(InputMgr.AcceptsBackgroundInput,"hidden panel input unavailable");
        int requestsBefore=releaseRequests;
        panel.ShowUI=true;
        panel.gameObject.SetActive(false);
        TapSkill(true);
        RequireSkill(releaseRequests==requestsBefore && PlayerNormal.Q==0 && charges==spell.QTimes &&
            p.CurLevel==p.MaxLevel,"hidden panel accepted Q");
        p.CurLevel=0;
        panel.ShowUI=false;
        RequireSkill(!normal.CostEnough(6,DataMgr.SpellCardDic[6].cost[0]),"hidden courage setup");
        TapSkill(true);
        RequireSkill(releaseRequests==requestsBefore+1 && PlayerNormal.Q==0 && charges==spell.QTimes &&
            p.CurLevel==0,"hidden courage rejection");
        panel.gameObject.SetActive(true);
        panel.ShowUI=true;
        normal.CancelPendingResourceFeedback();
        p.CurLevel=p.MaxLevel;
        if(room.Host)
        {
            yield return WaitSkill(()=>peerSignals>=1,5,"guest ready for pause");
            Plugin.Instance.OpenPause();
        }
        else Send(Control.PauseReached);
        yield return WaitSkill(()=>Time.timeScale==0,5,"pause start");
        var battle=BaseSingleTon<BattleManager>.Instance;
        float enter=battle.m_Enter,q=normal.FukaCdQ,e=normal.FukaCdE;
        TapSkill(true);
        yield return new WaitForSecondsRealtime(.25f);
        RequireSkill(Time.timeScale==0 && enter==battle.m_Enter && q==normal.FukaCdQ && e==normal.FukaCdE &&
            PlayerNormal.Q==0 && charges==spell.QTimes && p.CurLevel==p.MaxLevel,"pause advanced skill");
        if(room.Host)
        {
            yield return WaitSkill(()=>peerSignals>=2,5,"guest pause verification");
            Plugin.Instance.ClosePause();
        }
        else Send(Control.PauseReached);
        yield return WaitSkill(()=>Time.timeScale>0 && !p.PauseOpen,5,"pause end");
        Plugin.Log.LogInfo($"PILOT verify skill-hidden-pause P{actor.Id} stale={staleEnterTimerFired}");

        foreach(int id in new[]{6,4})
        {
            var card=DataMgr.SpellCardDic[id];
            Plugin.Log.LogInfo("PILOT verify skill-card "+JsonConvert.SerializeObject(new {
                card.id,card.cost,card.costType,card.cD,card.durations,card.times,card.lv1Buff,card.lv2Buff,
                card.lv3Buff,card.lv1Event,card.lv2Event,card.lv3Event}));
        }
        static int HealthUnits(Player player)=>Mathf.RoundToInt(player.CurHP)*3+player.SnowflakeFragment;
        p.CurHP=3;
        p.SnowflakeFragment=1;
        int startUnits=HealthUnits(p);
        p.CurLevel=p.MaxLevel;
        RequireSkill(p.FKSFBKDJGL==0 && p.FreeSpellCardTimes<=0 &&
            BaseSingleTon<SaveManager>.Instance.CurSave1Data.Data.不消耗符卡概率==0,"heal cost exemptions active");
        RequireSkill(normal.SkillReady(0),"heal readiness");
        int spellClearBefore=spellClearEvents,radiusClearBefore=radiusClearEvents,freezeBefore=freezeEvents;
        float start=Time.time;
        TapSkill(true);
        var heal=DataMgr.SpellCardDic[6];
        RequireSkill(PlayerNormal.Q==1 && p.LevelCost>0 && p.CurLevel==p.MaxLevel-p.LevelCost &&
            (heal.times==0 || spell.QTimes==charges-1),"heal cost");
        yield return WaitSkill(()=>HealthUnits(p)>startUnits,1.5f,"immediate heal");
        int firstUnits=HealthUnits(p);
        float firstHp=p.CurHP;
        int firstFrag=p.SnowflakeFragment;
        yield return WaitSkill(()=>Time.time-start>=7.8f || HealthUnits(p)!=firstUnits,12,"second heal window");
        RequireSkill(Time.time-start>=7.8f,$"early second heal hp={p.CurHP} frag={p.SnowflakeFragment}");
        yield return WaitSkill(()=>Time.time-start>=8.5f && HealthUnits(p)>firstUnits,3,"delayed heal");
        int healSpellClears=spellClearEvents-spellClearBefore;
        int healRadiusClears=radiusClearEvents-radiusClearBefore;
        int healFreezes=freezeEvents-freezeBefore;
        RequireSkill(HealthUnits(p)>firstUnits && healSpellClears==1 && healRadiusClears==1 && healFreezes==0 &&
            p.EnemyBulletSpeedRate==1 && p.JiaoXie==0,
            $"delayed heal or boundary mismatch spellClears={healSpellClears} radiusClears={healRadiusClears} freezes={healFreezes}");
        Plugin.Log.LogInfo($"PILOT verify skill-heal P{actor.Id} units={startUnits}/{firstUnits}/{HealthUnits(p)} hp=3/{firstHp}/{p.CurHP} frag=1/{firstFrag}/{p.SnowflakeFragment} cost={p.LevelCost} QTimes={spell.QTimes} spellClears={healSpellClears} radiusClears={healRadiusClears}");

        var skillDuration=AccessTools.FieldRefAccess<PlayerNormal,bool>("m_SkillDuration");
        yield return WaitSkill(()=>!skillDuration(normal),25,"heal duration");
        normal.Clear(); // Cancel the 16s heal before checking shield absorption.
        if(room.Host) yield return StartSkillArena();
        p.CurLevel=p.MaxLevel;
        yield return WaitSkill(()=>normal.SkillReady(1),10,"shield readiness");
        TapSkill(false);
        RequireSkill(PlayerNormal.E==1,"shield cast");
        yield return WaitSkill(()=>BEIceShield.IsE && normal.FukaCdE>1000 && p.护盾数量>=1,5,"E shield activation");
        RequireSkill(!BEIceShield.IsQ,"shield bound to Q");
        if(room.Host)
        {
            yield return WaitSkill(()=>Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None).Any(ActiveFireball),
                15,"active shield targets");
            Send(Control.Resume);
            yield return WaitSkill(()=>clearReceived,10,"guest shockwave");
            yield return WaitSkill(()=>
            {
                if(hostGuestClearCount==0) ClearSkillBullets();
                return hostGuestClearCount>0;
            },10,"fireballs inside guest radius");
            RequireSkill(hostGuestClearCount>0 && BEIceShield.IsE && p.护盾数量>=1,"host shield or clear");
            Plugin.Log.LogInfo($"PILOT verify skill-shield P1 intact radius={clearRadius} origin={clearOrigin} hostGuestClearCount={hostGuestClearCount}");
        }
        else
        {
            yield return WaitSkill(()=>peerSignals>=1,35,"host shield and targets");
            float hp=p.CurHP;
            p.Invincible=false;
            p.SpecialInvincibleTime=p.InvincibleTime=0;
            RequireSkill(!p.Invincible && p.InvincibleTime<=0,"shield hit invincibility");
            breakingShield=true;
            p.Hit(null,1);
            yield return WaitSkill(()=>clearSent && !BEIceShield.IsE && normal.FukaCdE<=DataMgr.SpellCardDic[4].cD[0],
                5,"guest shield break and cooldown");
            breakingShield=false;
            RequireSkill(p.CurHP==hp && normal.FukaCdE>0,"shield absorption or cooldown");
            Plugin.Log.LogInfo($"PILOT verify skill-shield P2 hp={hp} cd={normal.FukaCdE} forwarded=10");
            yield return WaitSkill(()=>peerDone,15,"host clear confirmation");
        }
    }

    private IEnumerator StartSkillArena()
    {
        var p=actor.Player;
        p.InvincibleTime=99;
        var mask=UIMgr.Instance.SceneMask;
        mask.color=Color.clear;
        mask.gameObject.SetActive(true);
        EncounterArenaEntry.StartPractice();
        yield return WaitSkill(()=>Boss.Instance!=null && Player.CurrentState.State==State.Normal &&
            !p.禁止移动 && Player.PlayerCantOprate<=0 && p.CantOparate<=0,20,"Suika intro Player.Free");
        p.InvincibleTime=99;
    }

    private void ClearSkillBullets()
    {
        var bullets=Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None);
        bool InRadius(Bullet b)=>Vector2.Distance(b.transform.position,clearOrigin)<clearRadius;
        if(!bullets.Any(b=>ActiveFireball(b) && InRadius(b))) return;
        var clear=AccessTools.MethodDelegate<Action<Bullet>>(AccessTools.Method(typeof(Bullet),"ClearByStages"));
        foreach(var b in bullets)
        {
            if(!(b.isFromEnemy || b.JuanRu) || !b.gameObject.activeInHierarchy || b.isDestoryed || !InRadius(b)) continue;
            clear(b);
            if(b.isDestoryed) hostGuestClearCount++;
        }
        RequireSkill(hostGuestClearCount>0,"no native clear");
    }

    // Ordered barriers keep the Guest's slow active until the Host has sampled it.
    private void ReceiveSkill(Control kind,NetDataReader r)
    {
        if(kind==Control.PauseReached || kind==Control.Resume)
        {
            RequireSkill(kind==Control.PauseReached?room.Host:!room.Host,"barrier direction");
            peerSignals++;
            return;
        }
        RequireSkill(room.Host,"effect direction");
        if(kind==Control.SkillClear)
        {
            Protocol.Require(r,12);
            clearOrigin=new Vector2(Protocol.Float(r),Protocol.Float(r));
            clearRadius=Protocol.Float(r);
            RequireSkill(!SkillWorld && !clearReceived && Mathf.Approximately(clearRadius,10f),"clear payload");
            clearReceived=true;
            ClearSkillBullets();
            Plugin.Log.LogInfo($"PILOT verify skill-clear on receipt count={hostGuestClearCount}");
            return;
        }
        Protocol.Require(r,9);
        guestSpeed=Protocol.Float(r);
        guestDisarm=Protocol.Float(r);
        guestAlive=r.GetBool();
        RequireSkill(SkillWorld && guestSpeed>=0 && guestSpeed<=1 && guestDisarm>=0,"world payload");
        AggregateSkillWorld();
        worldReports++;
        if(worldReports==1)
        {
            RequireSkill(guestAlive && guestSpeed<1 && rawSpeed==1 && CoopSession.WorldBulletSpeed==guestSpeed,"guest slow");
            lastFireballs.Clear();
            measureSteps=true;
        }
        else if(worldReports==2)
        {
            RequireSkill(!guestAlive && guestSpeed<1 && CoopSession.WorldBulletSpeed==1,"down retained slow");
            Plugin.Log.LogInfo("PILOT verify skill-world down speed=1");
            Send(Control.Resume);
        }
        else RequireSkill(worldReports==3 && guestAlive && guestSpeed==1 && guestDisarm==0,"world reset");
    }

    private void SendSkillWorld(float speed,float disarm,bool alive)=>
        Send(Control.SkillWorld,w=>{w.Put(speed);w.Put(disarm);w.Put(alive);});

    private void AggregateSkillWorld()
    {
        var p=actor.Player;
        WorldSpellStatus.BypassRawRead=true;
        try
        {
            rawSpeed=p.EnemyBulletSpeedRate;
            rawDisarm=p.JiaoXie;
        }
        finally { WorldSpellStatus.BypassRawRead=false; }
        bool alive=!actor.Dead && p.CurHP>0;
        CoopSession.WorldBulletSpeed=Mathf.Min(1,Mathf.Min(alive?rawSpeed:1,guestAlive?guestSpeed:1));
        CoopSession.WorldDisarm=Mathf.Max(0,Mathf.Max(alive?rawDisarm:0,guestAlive?guestDisarm:0));
    }

    private void SampleSkill()
    {
        if(!SkillWorld || !room.Host) return;
        AggregateSkillWorld();
        if(!measureSteps) return;
        var bullets=Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None);
        float total=0;
        int count=0;
        foreach(var b in bullets)
        {
            if(!ActiveFireball(b) || !lastFireballs.TryGetValue(b,out var previous)) continue;
            total+=Vector2.Distance(previous,b.transform.position);
            count++;
        }
        lastFireballs.Clear();
        if(count==0 || baselineStepDist==0 && total==0)
        {
            foreach(var b in bullets) if(ActiveFireball(b)) lastFireballs[b]=b.transform.position;
            return;
        }
        if(worldReports==0)
        {
            RequireSkill(CoopSession.WorldBulletSpeed==1,"baseline speed");
            baselineStepDist=total/count;
        }
        else
        {
            slowedStepDist=total/count;
            RequireSkill(CoopSession.WorldBulletSpeed<1 && slowedStepDist<baselineStepDist*.95f,
                $"step distance {baselineStepDist} -> {slowedStepDist}");
        }
        measureSteps=false;
    }

    private IEnumerator RunSkillWorld()
    {
        var skillDuration=AccessTools.FieldRefAccess<PlayerNormal,bool>("m_SkillDuration");
        var p=actor.Player;
        var normal=p.PlayerNormal;
        RequireSkill(normal.First,"diary first");
        yield return WaitSkill(()=>normal.SkillReady(0),5,"diary readiness");
        TapSkill(true);
        RequireSkill(PlayerNormal.Q==1,"diary first cast");
        yield return WaitSkill(()=>!normal.First && normal.MRJ>0 && !skillDuration(normal),15,"diary roll");
        int rolled=normal.Row.id;
        RequireSkill(EquipmentCatalog.Spells.Any(s=>s.id==rolled),"diary roll "+rolled);
        Plugin.Log.LogInfo($"PILOT verify skill-diary P{actor.Id} first={normal.First} row={rolled} MRJ={normal.MRJ}");
        normal.MRJ=0;
        normal.FukaCdQ=-1;
        p.CurLevel=p.MaxLevel;
        TapSkill(true);
        RequireSkill(PlayerNormal.Q==2,"diary second cast");
        yield return WaitSkill(()=>!skillDuration(normal),30,"diary second cast duration");
        if(rolled==4 && BEIceShield.IsQ) EventMgr.ExecuteEvent(EventName.DesShield,new object[]{ShieldType.SpellCardShield});
        normal.Clear();
        yield return null;
        if(room.Host) AggregateSkillWorld();
        RequireSkill(p.EnemyBulletSpeedRate==1 && p.JiaoXie==0 &&
            (!room.Host || rawSpeed==1 && rawDisarm==0),"diary buffs survived clear");
        Plugin.Log.LogInfo($"PILOT verify skill-diary P{actor.Id} second={rolled} Q={PlayerNormal.Q} baseline=1/0");
        p.CurLevel=p.MaxLevel;
        if(!room.Host)
        {
            yield return WaitSkill(()=>peerSignals>=1 && normal.SkillReady(1),45,"host baseline and storm readiness");
            TapSkill(false);
            RequireSkill(PlayerNormal.E==1,"storm cast");
            yield return WaitSkill(()=>p.EnemyBulletSpeedRate<1,5,"guest storm slow");
            float speed=p.EnemyBulletSpeedRate,disarm=p.JiaoXie;
            SendSkillWorld(speed,disarm,true);
            yield return WaitSkill(()=>peerSignals>=2,15,"host slow sample");
            SendSkillWorld(speed,disarm,false);
            yield return WaitSkill(()=>peerSignals>=3,5,"host down acknowledgment");
            normal.Clear();
            SendSkillWorld(1,0,true);
            Plugin.Log.LogInfo($"PILOT verify skill-world P2 storm={speed} down/reset sent");
            yield return WaitSkill(()=>peerDone,35,"host absolute zero confirmation");
            yield break;
        }

        yield return StartSkillArena();
        measureSteps=true;
        yield return WaitSkill(()=>!measureSteps,15,"baseline fireball displacement");
        Send(Control.Resume);
        yield return WaitSkill(()=>worldReports>=1 && !measureSteps,35,"slowed fireball displacement");
        Plugin.Log.LogInfo($"PILOT verify skill-world P1 speed={CoopSession.WorldBulletSpeed} baselineStepDist={baselineStepDist} slowedStepDist={slowedStepDist}");
        Send(Control.Resume);
        yield return WaitSkill(()=>worldReports>=3 && normal.SkillReady(1) &&
            Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None).Any(ActiveFireball),15,"absolute zero targets");
        TapSkill(false);
        RequireSkill(PlayerNormal.E==1,"absolute zero cast");
        AggregateSkillWorld();
        yield return WaitSkill(()=>rawDisarm>0 && jueDuiLingDuCount>0,5,"native absolute zero");
        RequireSkill(CoopSession.WorldDisarm>0,"missing host disarm");
        Plugin.Log.LogInfo($"PILOT verify skill-world P1 raw={rawDisarm} disarm={CoopSession.WorldDisarm} jueDuiLingDuCount={jueDuiLingDuCount}");
        yield return WaitSkill(()=>!skillDuration(normal),20,"absolute zero duration");
        normal.Clear();
        yield return null;
        AggregateSkillWorld();
        RequireSkill(CoopSession.WorldDisarm==0 && CoopSession.WorldBulletSpeed==1,"world cleanup");
    }

    private void StopSkill()
    {
        if(skillRun!=null) Plugin.Instance.StopCoroutine(skillRun);
        skillRun=null;
        skillFailure=null;
        if(skillEnterTaskId>=0) TimeManager.Timer.DeleteTimeTask(skillEnterTaskId);
        skillEnterTaskId=-1;
        skillHooks?.UnpatchSelf();
        skillHooks=null;
        skillProbe=null;
        if(skillPanel)
        {
            skillPanel!.ShowUI=priorShow;
            skillPanel.SpellChange.enabled=priorEnabled;
            skillPanel.gameObject.SetActive(priorActive);
            BaseSingleTon<BattleManager>.Instance.m_Enter=0;
        }
        skillPanel=null;
        WorldSpellStatus.BypassRawRead=false;
        CoopSession.WorldBulletSpeed=rawSpeed=guestSpeed=1;
        CoopSession.WorldDisarm=rawDisarm=guestDisarm=0;
        releaseRequests=spellClearEvents=radiusClearEvents=freezeEvents=peerSignals=worldReports=hostGuestClearCount=jueDuiLingDuCount=0;
        breakingShield=clearSent=clearReceived=guestAlive=measureSteps=false;
        clearOrigin=default;
        clearRadius=baselineStepDist=slowedStepDist=0;
        lastFireballs.Clear();
        // Keep staleEnterTimerFired across retry so a late callback cannot be hidden.
    }
}
#endif
