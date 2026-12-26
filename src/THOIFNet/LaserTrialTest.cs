#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private readonly bool laserEnabled=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_LASER_TRIAL")=="1";
    private bool LaserTrial=>ClownpiecePattern && laserEnabled;
    private static readonly LoadoutSelection LaserLoadout=new(new[]{103,-1,-1,-1,-1},new[]{2,-1,-1,-1});

    private enum LaserStep : byte { Idle, Dual, Blocked, OffTarget, Reentry, FastRate, AfterStop, Big, BigAfterStop, Complete }
    private static MovementPilotTest? laserProbe;
    private Harmony? laserHooks;
    private Coroutine? laserRun;
    private string? laserFailure;
    private LaserStep laserStep,laserAck,p2PhaseTag;
    private Collider2D? laserCore;
    private Vector2 bossCenter,guestOrigin;
    private bool laserFiring,guestBeamActive,guestBeamBig,guestLocalBeamActive;
    private float guestBeamAngle,guestShootIntervalRate,guestDamageRate,guestIcelaserDamageRate;
    private float ordinaryDistance,ordinaryOffset;
    private GameObject? hostGuestOrdinaryRoot,hostGuestBigRoot,shieldBlockGo;
    private PlayerJG? hostGuestOrdinaryBeam,hostGuestBigBeam;
    private PlayerLaserEmitter? localBig;
    private int guestLocalTriggerHits;
    private float guestCreditedExp,p1Damage,p2Damage,p2LastHitIntervalArg;
    private readonly List<float> p1HitTimes=new(),p2HitTimes=new(),p2FastHitTimes=new();
    private readonly int[] laserHits=new int[(int)LaserStep.Complete+1];

    private static void RequireLaser(bool ok,string reason)
    {
        if(!ok) throw new InvalidOperationException("Laser trial: "+reason);
    }

    private IEnumerator WaitLaser(Func<bool> cond,float timeoutSec,string label)
    {
        double deadline=Time.realtimeSinceStartupAsDouble+timeoutSec;
        while(true)
        {
            if(laserFailure!=null) throw new InvalidOperationException($"Laser P{actor.Id} {label}: {laserFailure}");
            if(cond()) yield break;
            if(Time.realtimeSinceStartupAsDouble>=deadline)
                throw new TimeoutException($"Laser P{actor.Id} {label} after {timeoutSec}s");
            yield return null;
        }
    }

    private IEnumerator HoldLaser(float seconds)
    {
        float end=Time.time+seconds;
        return WaitLaser(()=>Time.time>=end,seconds+3,laserStep.ToString());
    }

    private void LaserException(string message,string trace,LogType type)
    {
        if(type==LogType.Exception) laserFailure??=message;
    }

    private void PrepareLaser()
    {
        laserProbe=this;
        Application.logMessageReceived+=LaserException;
        laserHooks=new Harmony("org.dongfang.thoifnet.laser-trial");
        HarmonyMethod Hook(string name)=>new(typeof(MovementPilotTest),name);
        var trigger=AccessTools.Method(typeof(PlayerJG),"OnTriggerStay2D");
        if(!room.Host)
        {
            laserHooks.Patch(trigger,prefix:Hook(nameof(GuestLaserTrigger)));
            laserHooks.Patch(AccessTools.Method(typeof(Player),nameof(Player.GetAngle)),postfix:Hook(nameof(LaserSkillAngle)));
            return;
        }
        foreach(var method in new[]{trigger,AccessTools.Method(typeof(PlayerJG),"Update")})
            laserHooks.Patch(method,prefix:Hook(nameof(EnterLaser)),finalizer:Hook(nameof(LeaveLaser)));
        laserHooks.Patch(AccessTools.Method(typeof(PlayerJG),"Start"),postfix:Hook(nameof(DetachLaser)));
        laserHooks.Patch(AccessTools.PropertyGetter(typeof(Player),nameof(Player.ShootIntervalRate)),postfix:Hook(nameof(LaserInterval)));
        laserHooks.Patch(AccessTools.PropertyGetter(typeof(Player),nameof(Player.DamageRate)),postfix:Hook(nameof(LaserDamage)));
        laserHooks.Patch(AccessTools.PropertyGetter(typeof(Player),nameof(Player.IcelaserDamageRate)),postfix:Hook(nameof(LaserIce)));
        laserHooks.Patch(AccessTools.Method(typeof(Boss),"Hit"),prefix:Hook(nameof(BeforeLaserHit)),postfix:Hook(nameof(AfterLaserHit)));
    }

    private void OpenLaser()
    {
        BaseSingleTon<BattleManager>.Instance.m_Enter=0;
        skillPanel=BattlePanel.Instance;
        priorShow=skillPanel.ShowUI;
        priorActive=skillPanel.gameObject.activeSelf;
        priorEnabled=skillPanel.SpellChange.enabled;
        skillPanel.ShowUI=true;
        skillPanel.gameObject.SetActive(true);
        skillPanel.SpellChange.enabled=true;
        var spell=SpellChange.Instance;
        if(spell.PlayerNormal!=actor.Player.PlayerNormal || spell.QTimes<=0) spell.Init();
        laserRun=Plugin.Instance.StartCoroutine(RunLaser());
    }

    private static bool GuestLaserTrigger(Collider2D __0)
    {
        if(__0.CompareTag("BossCore") || __0.CompareTag("EnemyClone") || __0.CompareTag("EnemyClone1"))
            laserProbe!.guestLocalTriggerHits++;
        return false;
    }

    // Native spell aim otherwise reads the physical mouse when Shoot is released.
    private static void LaserSkillAngle(Player __instance,ref float __result)
    {
        if(laserProbe is {laserStep:LaserStep.Big} trial)
            __result=Vector2.SignedAngle(Vector2.right,trial.bossCenter-(Vector2)__instance.ShootPoint.position);
    }

    private struct LaserScope
    {
        internal bool Proxy;
        internal float Angle,Follow,Exp;
        internal int Level;
    }

    private static void EnterLaser(PlayerJG __instance,out LaserScope __state)
    {
        __state=default;
        var trial=laserProbe!;
        if(__instance!=trial.hostGuestOrdinaryBeam && __instance!=trial.hostGuestBigBeam) return;
        var p=trial.actor.Player;
        var shoot=p.PlayerShoot;
        __state=new LaserScope {Proxy=true,Angle=shoot.m_ShootAngle,Follow=shoot.ShootDataSetting.ShootAngleFollowSpeed,
            Exp=p.CurExp,Level=p.CurLevel};
        GuestHitCooldown.GuestAttackerOverride=true;
        shoot.m_ShootAngle=trial.guestBeamAngle;
    }

    private static void LeaveLaser(LaserScope __state)
    {
        if(!__state.Proxy) return;
        GuestHitCooldown.GuestAttackerOverride=false;
        var trial=laserProbe!;
        var p=trial.actor.Player;
        p.PlayerShoot.m_ShootAngle=__state.Angle;
        p.PlayerShoot.ShootDataSetting.ShootAngleFollowSpeed=__state.Follow;
        if(p.CurLevel!=__state.Level || p.CurExp!=__state.Exp)
            trial.laserFailure??="P2 modified P1 EXP or level";
    }

    private static void LaserInterval(ref float __result)
    {
        if(GuestHitCooldown.GuestAttackerOverride) __result=laserProbe!.guestShootIntervalRate;
    }

    private static void LaserDamage(ref float __result)
    {
        if(GuestHitCooldown.GuestAttackerOverride) __result=laserProbe!.guestDamageRate;
    }

    private static void LaserIce(ref float __result)
    {
        if(GuestHitCooldown.GuestAttackerOverride) __result=laserProbe!.guestIcelaserDamageRate;
    }

    private struct LaserHit
    {
        internal bool Guest;
        internal float Hp,ExpArg,Interval;
    }

    private static void BeforeLaserHit(Boss __instance,ref float exp,float hitInterval,out LaserHit __state)
    {
        __state=new LaserHit {Guest=GuestHitCooldown.GuestAttackerOverride,Hp=__instance.CurHP,
            ExpArg=exp,Interval=hitInterval};
        // Boss.Hit uses the same argument for both EXP and mood.
        if(__state.Guest) exp=0f;
    }

    private static void AfterLaserHit(Boss __instance,LaserHit __state)
    {
        var trial=laserProbe!;
        float damage=__state.Hp-__instance.CurHP;
        if(damage<=0) return;
        if(!__state.Guest)
        {
            trial.p1HitTimes.Add(Time.time);
            trial.p1Damage+=damage;
            return;
        }
        trial.p2HitTimes.Add(Time.time);
        trial.p2Damage+=damage;
        trial.p2LastHitIntervalArg=__state.Interval;
        trial.laserHits[(int)trial.p2PhaseTag]++;
        if(trial.p2PhaseTag==LaserStep.FastRate) trial.p2FastHitTimes.Add(Time.time);
        // Credit the native argument even when P1 is already at the level cap.
        if(__state.ExpArg>0) trial.Send(Control.LaserCredit,w=>w.Put(__state.ExpArg));
    }

    private PlayerLaserEmitter OrdinaryLaser(int level)=>
        actor.Player.PlayerShoot.LevelEmitterGroupDic[EnumAttackType.A4].Emitters[level].OfType<PlayerLaserEmitter>().First();

    private PlayerLaserEmitter BigLaser()=>
        actor.Player.PlayerShoot.EmitterGroupDic[DataMgr.AttackTypeDic["迟缓激光"]].Emitters.OfType<PlayerLaserEmitter>().First();

    private static void DetachLaser(PlayerJG __instance)
    {
        var trial=laserProbe!;
        // Start reads Offset from the parent emitter. Keep that link only through Start.
        if(__instance==trial.hostGuestOrdinaryBeam) trial.hostGuestOrdinaryRoot!.transform.SetParent(null);
        if(__instance==trial.hostGuestBigBeam) trial.hostGuestBigRoot!.transform.SetParent(null);
    }

    private void PlaceLaser(int level)
    {
        if(!guestBeamActive)
        {
            (guestBeamBig?hostGuestBigRoot:hostGuestOrdinaryRoot)!.SetActive(false);
            Physics2D.SyncTransforms();
            return;
        }
        if(guestBeamBig && !hostGuestBigRoot)
        {
            var emitter=BigLaser();
            hostGuestBigRoot=Object.Instantiate(emitter.BigLaserData.Duration,emitter.transform);
            hostGuestBigRoot.SetActive(false);
            hostGuestBigBeam=hostGuestBigRoot.GetComponentInChildren<PlayerJG>(true);
            RequireLaser(emitter.AllShow && hostGuestBigBeam.Big,"big proxy");
            hostGuestBigBeam.Smooth=emitter.Smooth;
        }
        if(!guestBeamBig && !hostGuestOrdinaryRoot)
        {
            var emitter=OrdinaryLaser(level);
            ordinaryDistance=emitter.Distance;
            ordinaryOffset=emitter.Offset;
            hostGuestOrdinaryRoot=Object.Instantiate(emitter.Prefab,emitter.transform);
            hostGuestOrdinaryRoot.SetActive(false);
            hostGuestOrdinaryBeam=hostGuestOrdinaryRoot.GetComponentInChildren<PlayerJG>(true);
            RequireLaser(!hostGuestOrdinaryBeam.Big,"ordinary proxy");
            hostGuestOrdinaryBeam.Smooth=emitter.Smooth;
        }
        var root=(guestBeamBig?hostGuestBigRoot:hostGuestOrdinaryRoot)!;
        float radians=guestBeamAngle*Mathf.Deg2Rad;
        var dir=new Vector2(Mathf.Cos(radians),Mathf.Sin(radians));
        root.transform.SetPositionAndRotation(guestBeamBig?guestOrigin:guestOrigin+dir*ordinaryDistance,
            Quaternion.Euler(0,0,guestBeamAngle-180+(guestBeamBig?0:ordinaryOffset)));
        if(guestBeamBig && !shieldBlockGo) BlockLaser();
        root.SetActive(true);
        if(shieldBlockGo) shieldBlockGo!.transform.position=(guestOrigin+bossCenter)*.5f;
        Physics2D.SyncTransforms();
    }

    private void BlockLaser()
    {
        shieldBlockGo=new GameObject("LaserTrial-ShieldBlock"){tag="格挡",layer=0};
        shieldBlockGo.transform.position=(guestOrigin+bossCenter)*.5f;
        var shield=shieldBlockGo.AddComponent<BoxCollider2D>();
        shield.isTrigger=false;
        shield.size=new Vector2(.5f,.5f);
        Physics2D.SyncTransforms();
    }

    private void UnblockLaser()
    {
        shieldBlockGo!.SetActive(false);
        Object.Destroy(shieldBlockGo);
        shieldBlockGo=null;
        Physics2D.SyncTransforms();
    }

    private void ReceiveLaser(Control kind,NetDataReader r)
    {
        if(kind==Control.LaserSync)
        {
            Protocol.Require(r,room.Host?1:9);
            var step=(LaserStep)r.GetByte();
            if(room.Host) laserAck=step;
            else
            {
                laserStep=step;
                bossCenter=new Vector2(Protocol.Float(r),Protocol.Float(r));
            }
            return;
        }
        if(kind==Control.LaserCredit && !room.Host)
        {
            Protocol.Require(r,4);
            float exp=Protocol.Float(r);
            RequireLaser(exp>0,"invalid credit");
            actor.Player.CurExp+=exp;
            guestCreditedExp+=exp;
            return;
        }
        RequireLaser(kind==Control.LaserBeam && room.Host,"unexpected laser direction");
        Protocol.Require(r,30);
        bool active=r.GetBool(),big=r.GetBool();
        RequireLaser(guestBeamActive?big==guestBeamBig:active,"unpaired beam start/end");
        guestBeamActive=active;
        guestBeamBig=big;
        int level=r.GetInt();
        guestOrigin=new Vector2(Protocol.Float(r),Protocol.Float(r));
        guestBeamAngle=Protocol.Float(r);
        guestShootIntervalRate=Protocol.Float(r);
        guestDamageRate=Protocol.Float(r);
        guestIcelaserDamageRate=Protocol.Float(r);
        // Aim updates can still be in flight when Host requests cancellation.
        // Only End starts the post-stop damage window.
        if(!active) p2PhaseTag=laserStep;
        else if(big) p2PhaseTag=LaserStep.Big;
        PlaceLaser(level);
    }

    private void PublishLaser(bool active,bool big)
    {
        var p=actor.Player;
        var origin=big?localBig!.BigLaserData.Parent.position:OrdinaryLaser(p.CurLevel).transform.position;
        guestBeamActive=active;
        guestBeamBig=big;
        Send(Control.LaserBeam,w=>{
            w.Put(active);w.Put(big);w.Put(p.CurLevel);
            w.Put(origin.x);w.Put(origin.y);w.Put(p.PlayerShoot.m_ShootAngle);
            w.Put(p.ShootIntervalRate);w.Put(p.DamageRate);w.Put(p.IcelaserDamageRate);
        });
    }

    private void SendLaserStep()=>Send(Control.LaserSync,w=>{
        w.Put((byte)laserStep);w.Put(bossCenter.x);w.Put(bossCenter.y);
    });

    private IEnumerator RequestLaser(LaserStep step)
    {
        p2PhaseTag=LaserStep.Idle;
        laserStep=step;
        SendLaserStep();
        yield return WaitLaser(()=>laserAck==step,8,step+" acknowledgement");
        p2PhaseTag=step;
    }

    private void AckLaser()
    {
        Send(Control.LaserSync,w=>w.Put((byte)laserStep));
        Plugin.Log.LogInfo($"PILOT verify laser-{laserStep} P2 active={guestBeamActive} big={guestBeamBig} exp={guestCreditedExp}");
    }

    private void AimLaser(bool fire,int change=0)
    {
        var center=(Vector2)actor.Player.PlayerShoot.ShootDataSetting.ShootCenter.position;
        var target=!room.Host && laserStep==LaserStep.OffTarget?2*center-bossCenter:bossCenter;
        GameInput.Apply(new GameInput {MouseAim=true,MouseWorld=target,Shoot=fire?1:0,Change=change,
            Aim=fire?(target-center).normalized:Vector2.zero});
    }

    private void TapLaserSkill()
    {
        AimLaser(false,1);
        AimLaser(false);
    }

    private void TickLaser()
    {
        if(room.Host && laserCore)
        {
            var boss=Boss.Instance;
            if(boss.CurrentDurationTime<10) boss.CurrentDurationTime=30;
            Vector2 center=laserCore!.bounds.center;
            if(center!=bossCenter)
            {
                bossCenter=center;
                SendLaserStep();
            }
        }
        if(laserFiring) AimLaser(true);
        if(room.Host || !guestBeamActive) return;
        if(guestBeamBig && !localBig!.BigLaserData.Duration.activeInHierarchy)
            laserFailure??="big duration expired before cancellation";
        if(!guestBeamBig && laserFiring && !LocalLaserVisible())
            laserFailure??="ordinary display interrupted";
        PublishLaser(true,guestBeamBig);
    }

    private bool LocalLaserVisible()=>
        AccessTools.Field(typeof(PlayerLaserEmitter),"Laser").GetValue(OrdinaryLaser(actor.Player.CurLevel))
            is GameObject go && go && go.activeInHierarchy;

    private IEnumerator RunLaser()
    {
        yield return WaitLaser(()=>peerStep>0,5,"peer start");
        var p=actor.Player;
        if(room.Host)
        {
            p.InvincibleTime=999;
            UIMgr.Instance.SceneMask.gameObject.SetActive(true);
            EncounterArenaEntry.StartPractice();
            yield return WaitLaser(()=>Boss.Instance!=null && Player.CurrentState.State==State.Normal &&
                !p.禁止移动 && Player.PlayerCantOprate<=0 && p.CantOparate<=0,20,"Suika intro");
            var boss=Boss.Instance;
            boss.MaxHP=boss.CurHP=2000f;
            laserCore=boss.GetComponentsInChildren<Collider2D>().First(c=>c.CompareTag("BossCore"));
            bossCenter=laserCore.bounds.center;
        }
        p.InvincibleTime=999;
        p.CurLevel=4;
        RequireLaser(p.CurLevel==4 && Mathf.Approximately(p.ShootIntervalRate,1),"initial level/rate");
        Player.CanShoot=Player.CanLevelShoot=Player.CanFukaShoot=true;
        if(room.Host) yield return HostLaser();
        else yield return GuestLaser();
        RequireLaser(laserFailure==null,laserFailure??"exception");
        Plugin.Log.LogInfo($"PILOT verify laser-complete P{actor.Id} hits={p1HitTimes.Count}/{p2HitTimes.Count} damage={p1Damage}/{p2Damage} credit={guestCreditedExp} triggers={guestLocalTriggerHits}");
        done=true;
        Send(Control.Done);
    }

    private static float LaserAverage(List<float> times,int first)=>
        (times[times.Count-1]-times[first])/(times.Count-first-1);

    private IEnumerator HostLaser()
    {
        var p=actor.Player;
        var shoot=p.PlayerShoot;
        laserFiring=true;
        yield return RequestLaser(LaserStep.Dual);
        yield return WaitLaser(()=>LocalLaserVisible() && guestBeamActive && hostGuestOrdinaryBeam!.isActiveAndEnabled,4,"dual activation");
        RequireLaser(!guestBeamBig && Mathf.Approximately(guestShootIntervalRate,1),"ordinary rate");
        int first1=p1HitTimes.Count,first2=p2HitTimes.Count;
        yield return HoldLaser(1.5f);
        int dual1=p1HitTimes.Count-first1,dual2=p2HitTimes.Count-first2;
        RequireLaser(dual1>=3 && dual2>=3 && p1Damage>0 && p2Damage>0,"dual starvation");
        float avgIntervalRate1=LaserAverage(p2HitTimes,first2);
        float baseInterval=p2LastHitIntervalArg;
        Plugin.Log.LogInfo($"PILOT verify laser-dual hits={dual1}/{dual2} damage={p1Damage}/{p2Damage} intervals={LaserAverage(p1HitTimes,first1)}/{avgIntervalRate1}");

        BlockLaser();
        yield return RequestLaser(LaserStep.Blocked);
        yield return HoldLaser(.55f);
        RequireLaser(guestBeamActive && laserHits[(int)LaserStep.Blocked]==0,"shield penetration");
        UnblockLaser();
        Plugin.Log.LogInfo("PILOT verify laser-blocked hits=0");

        yield return RequestLaser(LaserStep.OffTarget);
        yield return HoldLaser(.5f);
        RequireLaser(guestBeamActive && laserHits[(int)LaserStep.OffTarget]==0,"off-target hit");
        yield return RequestLaser(LaserStep.Reentry);
        yield return WaitLaser(()=>laserHits[(int)LaserStep.Reentry]>=2,5,"reentry");
        Plugin.Log.LogInfo($"PILOT verify laser-reentry offTarget=0 hits={laserHits[(int)LaserStep.Reentry]}");

        yield return RequestLaser(LaserStep.FastRate);
        RequireLaser(guestShootIntervalRate>=1.99f,"missing rate update");
        yield return WaitLaser(()=>p2FastHitTimes.Count>=4,5,"fast rate");
        float avgIntervalRate2=LaserAverage(p2FastHitTimes,0);
        RequireLaser(avgIntervalRate2>0 && avgIntervalRate2<avgIntervalRate1*.72f &&
            Mathf.Approximately(p.ShootIntervalRate,1) && Mathf.Approximately(p2LastHitIntervalArg*2,baseInterval),"independent rate");
        Plugin.Log.LogInfo($"PILOT verify laser-rate avg={avgIntervalRate1}/{avgIntervalRate2} args={baseInterval}/{p2LastHitIntervalArg} P1={p.ShootIntervalRate}");

        yield return RequestLaser(LaserStep.AfterStop);
        RequireLaser(!guestBeamActive && !hostGuestOrdinaryRoot!.activeSelf &&
            Mathf.Approximately(guestShootIntervalRate,1),"ordinary stop and rate reset");
        var activeLaserCount=AccessTools.Field(typeof(PlayerJG),"_activeLaserCount");
        var disableResetTask=AccessTools.Field(typeof(PlayerJG),"_disableResetTask");
        int before=p1HitTimes.Count;
        float until=Time.time+.65f;
        yield return WaitLaser(()=>{
            var expectedSmooth=OrdinaryLaser(p.CurLevel).Smooth;
            int live=(int)activeLaserCount.GetValue(null);
            RequireLaser(LocalLaserVisible() && live>=1 &&
                Mathf.Approximately(shoot.ShootDataSetting.ShootAngleFollowSpeed,expectedSmooth),
                $"P1 state clobbered visible={LocalLaserVisible()} live={live} follow={shoot.ShootDataSetting.ShootAngleFollowSpeed}/{expectedSmooth}");
            return Time.time>=until;
        },4,"P2 disable timer");
        float p1Smooth=OrdinaryLaser(p.CurLevel).Smooth;
        RequireLaser(laserHits[(int)LaserStep.AfterStop]==0 && p1HitTimes.Count>before,"post-stop ownership");
        laserFiring=false;
        AimLaser(false);
        yield return WaitLaser(()=>(int)activeLaserCount.GetValue(null)==0 &&
            shoot.ShootDataSetting.ShootAngleFollowSpeed==0f,2.5f,"final disable timer");
        RequireLaser(laserHits[(int)LaserStep.AfterStop]==0,"late ordinary damage");
        Plugin.Log.LogInfo($"PILOT verify laser-stop P1Hits={p1HitTimes.Count-before} P2Hits=0 p1Smooth={p1Smooth} p2Task={(int)disableResetTask.GetValue(hostGuestOrdinaryBeam)} active=0 follow=0");

        yield return RequestLaser(LaserStep.Big);
        RequireLaser(guestBeamActive && guestBeamBig && shieldBlockGo && hostGuestBigBeam!.isActiveAndEnabled,"big startup");
        yield return WaitLaser(()=>laserHits[(int)LaserStep.Big]>=2,6,"big through shield");
        yield return RequestLaser(LaserStep.BigAfterStop);
        RequireLaser(!guestBeamActive && !hostGuestBigRoot!.activeSelf,"big stop");
        UnblockLaser();
        yield return HoldLaser(.65f);
        RequireLaser(laserHits[(int)LaserStep.BigAfterStop]==0,"late big damage");
        Plugin.Log.LogInfo($"PILOT verify laser-big shieldHits={laserHits[(int)LaserStep.Big]} afterStop=0");
        yield return RequestLaser(LaserStep.Complete);
    }

    private IEnumerator GuestLaser()
    {
        var p=actor.Player;
        var normal=p.PlayerNormal;
        var rate=AccessTools.Field(typeof(Player),"m_ShootIntervalRate");
        yield return WaitLaser(()=>laserStep==LaserStep.Dual,25,"host arena");
        laserFiring=true;
        AimLaser(true);
        yield return WaitLaser(LocalLaserVisible,4,"ordinary display");
        guestLocalBeamActive=LocalLaserVisible();
        RequireLaser(guestLocalBeamActive && Boss.Instance==null && guestLocalTriggerHits==0,"guest authority");
        PublishLaser(true,false);
        AckLaser();

        yield return WaitLaser(()=>laserStep==LaserStep.Blocked,8,"shield");
        RequireLaser(guestCreditedExp>0 && (p.CurExp>0 || p.CurLevel>4),"missing EXP");
        AckLaser();
        foreach(var step in new[]{LaserStep.OffTarget,LaserStep.Reentry})
        {
            yield return WaitLaser(()=>laserStep==step,6,step.ToString());
            AimLaser(true);
            yield return WaitLaser(()=>{
                var direction=bossCenter-(Vector2)p.PlayerShoot.ShootDataSetting.ShootCenter.position;
                float target=Vector2.SignedAngle(Vector2.right,direction)+(step==LaserStep.OffTarget?180:0);
                return Mathf.Abs(Mathf.DeltaAngle(p.PlayerShoot.m_ShootAngle,target))<8;
            },5,"native aim "+step);
            PublishLaser(true,false);
            AckLaser();
        }

        yield return WaitLaser(()=>laserStep==LaserStep.FastRate,7,"rate command");
        rate.SetValue(p,2f);
        RequireLaser(p.ShootIntervalRate>=1.99f,"guest rate");
        PublishLaser(true,false);
        AckLaser();
        yield return WaitLaser(()=>laserStep==LaserStep.AfterStop,7,"stop command");
        rate.SetValue(p,1f);
        laserFiring=false;
        AimLaser(false);
        yield return WaitLaser(()=>!LocalLaserVisible(),3,"ordinary shrink");
        guestLocalBeamActive=false;
        PublishLaser(false,false);
        AckLaser();

        yield return WaitLaser(()=>laserStep==LaserStep.Big,7,"spell command");
        p.CurLevel=p.MaxLevel;
        localBig=BigLaser();
        RequireLaser(localBig.AllShow,"missing multi-stage laser");
        yield return WaitLaser(()=>normal.SkillReady(0),5,"Q readiness");
        TapLaserSkill();
        yield return WaitLaser(()=>localBig.BigLaserData.Start.activeInHierarchy,3,"spell start");
        yield return WaitLaser(()=>localBig.BigLaserData.Duration.activeInHierarchy,4,"spell duration");
        PublishLaser(true,true);
        AckLaser();
        yield return WaitLaser(()=>laserStep==LaserStep.BigAfterStop,7,"cancel command");
        RequireLaser(localBig.BigLaserData.Duration.activeInHierarchy,"late cancel");
        normal.Clear();
        PublishLaser(false,true);
        AckLaser();
        var data=localBig.BigLaserData;
        float end=Time.time+.65f;
        yield return WaitLaser(()=>{
            RequireLaser(!data.Start.activeInHierarchy && !data.Duration.activeInHierarchy &&
                !data.End.activeInHierarchy,"late spell stage");
            return Time.time>=end && laserStep==LaserStep.Complete;
        },6,"spell cancellation");
        RequireLaser(Boss.Instance==null && guestLocalTriggerHits==0,"guest damage authority");
        AckLaser();
    }

    private void StopLaser()
    {
        if(laserRun!=null) Plugin.Instance.StopCoroutine(laserRun);
        laserRun=null;
        Application.logMessageReceived-=LaserException;
        GuestHitCooldown.GuestAttackerOverride=false;
        GuestHitCooldown.Reset();
        laserHooks?.UnpatchSelf();
        laserHooks=null;
        laserProbe=null;
        foreach(var root in new[]{hostGuestOrdinaryRoot,hostGuestBigRoot,shieldBlockGo})
            if(root)
            {
                root!.SetActive(false);
                Object.Destroy(root);
            }
        if(skillPanel)
        {
            skillPanel!.ShowUI=priorShow;
            skillPanel.SpellChange.enabled=priorEnabled;
            skillPanel.gameObject.SetActive(priorActive);
        }
        skillPanel=null;
        if(!room.Host && actor?.Player && laserStep is LaserStep.FastRate or LaserStep.AfterStop)
            AccessTools.Field(typeof(Player),"m_ShootIntervalRate").SetValue(actor.Player,1f);
        hostGuestOrdinaryRoot=hostGuestBigRoot=shieldBlockGo=null;
        hostGuestOrdinaryBeam=hostGuestBigBeam=null;
        laserCore=null;
        localBig=null;
        laserStep=laserAck=p2PhaseTag=LaserStep.Idle;
        bossCenter=guestOrigin=default;
        laserFiring=guestBeamActive=guestBeamBig=guestLocalBeamActive=false;
        guestBeamAngle=guestShootIntervalRate=guestDamageRate=guestIcelaserDamageRate=0;
        ordinaryDistance=ordinaryOffset=guestCreditedExp=p1Damage=p2Damage=p2LastHitIntervalArg=0;
        guestLocalTriggerHits=0;
        laserFailure=null;
        p1HitTimes.Clear();
        p2HitTimes.Clear();
        p2FastHitTimes.Clear();
        Array.Clear(laserHits,0,laserHits.Length);
    }
}
#endif
