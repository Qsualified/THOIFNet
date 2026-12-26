#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private static readonly bool SummonEnabled=Environment.GetEnvironmentVariable("THOIFNET_SUMMON_TRIAL")=="1";
    private bool SummonTrial=>ClownpiecePattern && SummonEnabled;
    private static readonly bool FlightInput=Environment.GetEnvironmentVariable("THOIFNET_FLIGHT_INPUT")=="1";
    private static readonly bool SprintTrial=FlightInput && Environment.GetEnvironmentVariable("THOIFNET_SPRINT_CONTACT")=="1";
    private static int impactCalls,impactAccepted,bodyCalls,impactStep;
    private CircleCollider2D? secondBody;

    private static void SprintDamage(ref float __result)=>__result=5;

    private static void ObserveImpact(Component __0,bool __result)
    {
        if(__0.name!="Flight target") return;
        impactCalls++;
        if(__result) impactAccepted++;
    }

    private static void ObserveBody(Collider2D __0)
    {
        if(__0 && __0.name=="Flight target") bodyCalls++;
    }
    private static readonly bool FreeFlight=FlightInput && Environment.GetEnvironmentVariable("THOIFNET_FREE_FLIGHT")=="1";
    private static readonly bool MovingClone=FreeFlight && Environment.GetEnvironmentVariable("THOIFNET_MOVING_CLONE")=="1";
    private static readonly bool LifetimeTrial=MovingClone && Environment.GetEnvironmentVariable("THOIFNET_ATTACK_LIFETIME")=="1";
    private Bullet? looseShot;
    private GameObject? looseView,beamView;
    private int shotStep,postKillSamples;
    private Vector2 shotAtDeath;
    private static Component? firingEmitter;
    private static readonly bool MultiBeam=LifetimeTrial && Environment.GetEnvironmentVariable("THOIFNET_MULTI_BEAM")=="1";
    private static Component? otherEmitter;
    private Collider2D? otherDamage;
    private GameObject? otherView;
    private bool otherRetired;
    private Collider2D? firedBeam;
    private int motionStep,killStep,beamOffStep;
    private Vector2 motionOrigin;
    private static int stays;
    private static float lastStay,firstHitTime;
    private int pressStep,flyStep,flightHits;
    private float oldFlyDamage,oldFlyCooldown;
    private static bool physicsHit;
    private Harmony? summonHooks;
    private static Patrol? targetClone;
    private static bool fired;
    private static float requestedDamage;
    private CircleCollider2D? cloneProxy;
    private int cloneId,birthStep,poseStep,accepted,duplicates;
    private float cloneHp;
    private bool killed;

    private static void ObserveSummon(Component __instance)
    {
        var owner=__instance.GetComponentInParent<Patrol>();
        if(!owner || !owner.name.StartsWith("皮丝分身")) return;
        if(fired)
        {
            if(MultiBeam && owner!=targetClone && !otherEmitter) otherEmitter=__instance;
            return;
        }
        targetClone=owner;
        firingEmitter=__instance;
        fired=true;
        Plugin.Log.LogInfo($"PILOT contact AI Shoot emitter={__instance.name} owner={owner.GetInstanceID()} AI={owner.AI.Count}");
    }

    private static bool CaptureFlight(Patrol __instance,float __1)
    {
        if(__instance.name!="Flight target") return true;
        physicsHit=Time.inFixedTimeStep && Player.CurrentState.State==(SprintTrial?State.Sprint:State.Fly);
        requestedDamage=__1;
        if(FreeFlight)
        {
            // Enter dispatches its first hit before creating the stay timer.
            if(firstHitTime==0)
            {
                firstHitTime=Time.fixedTime;
                Plugin.Log.LogInfo($"PILOT contact free enter stays={stays} center={Player.Heart.position}");
                return false;
            }
            var heart=Player.Heart.GetComponent<PlayerHeart>();
            var timers=(Dictionary<int,float>)AccessTools.Field(typeof(PlayerHeart),"TargetDic2").GetValue(heart);
            float timer=timers[__instance.gameObject.GetInstanceID()];
            float gap=Time.fixedTime-firstHitTime;
            Plugin.Log.LogInfo($"PILOT contact free stay={stays} elapsed={timer:F4} gap={gap:F4} center={Player.Heart.position}");
            if(stays==0 || timer<=Player.Instance.FlyDamageCD || Mathf.Abs(gap-stays*Time.fixedDeltaTime)>0.001f)
                throw new InvalidOperationException("Discontinuous flight contact or early counter");
        }
        return false;
    }

    private static void ObserveStay(Collider2D __0)
    {
        if(__0.name!="Flight target" || Time.fixedTime==lastStay) return;
        lastStay=Time.fixedTime;
        stays++;
    }

    private void TickSummon()
    {
        if(summonHooks==null)
        {
            summonHooks=new Harmony("org.dongfang.thoifnet.summon-trial");
            if(room.Host || !SprintTrial) actor.Player.InvincibleTime=60;
            if(room.Host)
            {
                summonHooks.Patch(AccessTools.Method(typeof(LaserEmitter),"Shoot"),
                    postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveSummon)));
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
            }
            else
            {
                summonHooks.Patch(AccessTools.Method(typeof(Patrol),"HitWithDirection"),
                    prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(CaptureFlight)));
                if(SprintTrial)
                {
                    summonHooks.Patch(AccessTools.PropertyGetter(typeof(BuffContainer),"SprintImpactDamage"),
                        postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(SprintDamage)));
                    summonHooks.Patch(AccessTools.Method(typeof(PlayerSprint),"TryRegisterImpactTarget"),
                        postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveImpact)));
                    summonHooks.Patch(AccessTools.Method(typeof(Player),"NewHit"),
                        prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveBody)));
                }
                if(FreeFlight)
                    summonHooks.Patch(AccessTools.Method(typeof(PlayerHeart),"OnTriggerStay2D"),
                        prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveStay)));
            }
        }
        if(!room.Host)
        {
            if(FlightInput && cloneProxy!=null) TickInputFlight();
            return;
        }
        if(birthStep==0 && steps%2==0)
        {
            foreach(var clone in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None))
                if(clone.name.StartsWith("皮丝分身")) birthStep=steps;
        }
        if(!fired) return;
        if(killed)
        {
            if(MovingClone)
            {
                if(beamOffStep==0 && (!firedBeam || !firedBeam!.isActiveAndEnabled)) beamOffStep=steps;
                if(steps-killStep<15 || beamOffStep==0 || targetClone || !peerDone) return;
                Plugin.Log.LogInfo($"PILOT contact retired kill={killStep} beamOff={beamOffStep} checked={steps} emitterGone={!firingEmitter} active={firedBeam && firedBeam!.isActiveAndEnabled}");
                if(firedBeam && firedBeam!.isActiveAndEnabled) throw new InvalidOperationException("Beam still active");
            }
            if(!peerDone || targetClone) return;
            Plugin.Log.LogInfo($"PILOT contact summon host firstSpawn={birthStep} accepted={accepted} duplicates={duplicates} killed={killed} removed={!targetClone}");
            if(duplicates!=accepted) throw new InvalidDataException("Duplicate flight requests");
            done=true;
            Send(Control.Done);
            return;
        }
        var patrol=targetClone!;
        if(!patrol || patrol.m_Die) throw new InvalidOperationException("Clone expired before flight");
        if(cloneId==0)
        {
            cloneId=1;
            if(SprintTrial) patrol.transform.position=Spawn(2)+new Vector2(2,1);
            if(FreeFlight) patrol.transform.position=Spawn(2)+new Vector2(MovingClone?2.3f:3,4);
            if(MovingClone)
            {
                var ai=patrol.GetComponentInChildren<SummonMoveAI>(true);
                Plugin.Log.LogInfo($"PILOT contact move ai={ai.name} active={ai.isActiveAndEnabled} circle={ai.Circle.Open} common={ai.CircleCommon.Open} start={patrol.transform.position}");
                ai.AutoPlay=false;
                // FixedUpdate evaluates both circular modes before linear motion.
                ai.Circle.Open=false;
                ai.CircleCommon.Open=false;
                ai.Normal.Open=true;
                ai.enabled=true;
                AccessTools.Field(typeof(SummonMoveAI),"m_NormalDir").SetValue(ai,Vector3.right);
                AccessTools.Field(typeof(SummonMoveAI),"m_NormalSpeed").SetValue(ai,0.7f);
                AccessTools.Field(typeof(SummonMoveAI),"m_Duration").SetValue(ai,true);
            }
            if(birthStep==0) birthStep=steps;
            Plugin.Log.LogInfo($"PILOT contact summon native name={patrol.name} id={cloneId} step={steps} HP={patrol.HP} hittable={patrol.CanHit} lifetime={patrol.AutoDesTime}");
        }
        if(FlightInput && steps-birthStep<36) return;
        if(FreeFlight && poseStep!=0) return;
        if(MovingClone)
        {
            if(MultiBeam)
            {
                if(!otherEmitter) return;
                var other=(GameObject)AccessTools.Field(typeof(LaserEmitter),"_durationEffect").GetValue(otherEmitter);
                if(!other) return;
                otherDamage=Array.Find(other.GetComponentsInChildren<Collider2D>(true),c=>c.CompareTag("EnemyLaser"));
                if(!otherDamage || !otherDamage!.isActiveAndEnabled) return;
            }
            var body=(GameObject)AccessTools.Field(typeof(LaserEmitter),"_durationEffect").GetValue(firingEmitter);
            if(!body) return;
            firedBeam=Array.Find(body.GetComponentsInChildren<Collider2D>(true),c=>c.CompareTag("EnemyLaser"));
            if(!firedBeam || !firedBeam!.isActiveAndEnabled) return;
            Plugin.Log.LogInfo($"PILOT contact moving beam={firedBeam.GetInstanceID()} enabled step={steps} center={patrol.transform.position}");
        }
        if(poseStep!=lastFlightStep || poseStep!=0 && steps-poseStep<12) return;
        if(poseStep==0)
        {
            patrol.CanHit=true;
            AccessTools.Field(typeof(Patrol),"扣血").SetValue(patrol,true);
            patrol.HP=SprintTrial?4:8;
        }
        poseStep=steps;
        var circle=patrol.GetComponentInChildren<CircleCollider2D>(true);
        var center=circle.transform.TransformPoint(circle.offset);
        motionOrigin=center;
        if(LifetimeTrial)
        {
            looseShot=AssetUtil.SpawnPooled<Bullet>(room.World.PilotBulletPrefab(50)!);
            looseShot.transform.SetPositionAndRotation(center,Quaternion.identity);
            looseShot.InitFinish(patrol.transform);
            looseShot.Velocity=3;
            Plugin.Log.LogInfo($"PILOT contact independent shot={looseShot.GetInstanceID()} parented={looseShot.transform.IsChildOf(patrol.transform)}");
        }
        var radius=circle.radius*Mathf.Abs(circle.transform.lossyScale.x);
        Plugin.Log.LogInfo($"PILOT contact pose step={steps} center={center} radius={radius} hp={patrol.HP}");
        Send(Control.SummonPose,w=>{
            w.Put(cloneId);w.Put(poseStep);w.Put(center.x);w.Put(center.y);w.Put(radius);w.Put(patrol.HP);
            if(LifetimeTrial)
            {
                var beam=firedBeam!.transform;
                w.Put(beam.position.x);w.Put(beam.position.y);w.Put(beam.eulerAngles.z);
                if(MultiBeam)
                {
                    var other=otherDamage!.transform;
                    w.Put(other.position.x);w.Put(other.position.y);w.Put(other.eulerAngles.z);
                    Plugin.Log.LogInfo($"PILOT verify beams owners=1,2 shapes={firedBeam.GetInstanceID()},{otherDamage.GetInstanceID()}");
                }
            }
        });
    }

    private void ReceiveSummon(Control kind,NetDataReader r)
    {
        Protocol.Require(r,8);
        int id=r.GetInt(),step=r.GetInt();
        if(kind==Control.SummonPose && !room.Host)
        {
            Protocol.Require(r,16);
            var center=new Vector2(Protocol.Float(r),Protocol.Float(r));
            float radius=Protocol.Float(r),hp=Protocol.Float(r);
            if(cloneProxy==null)
            {
                var root=new GameObject("Flight target"){tag="EnemyClone"};
                root.SetActive(false);
                root.AddComponent<Patrol>().enabled=false;
                cloneProxy=root.AddComponent<CircleCollider2D>();
                cloneProxy.enabled=false;
                if(FlightInput)
                {
                    cloneProxy.isTrigger=true;
                    int heartLayer=Player.Heart.gameObject.layer;
                    cloneProxy.includeLayers=1<<heartLayer;
                    if(SprintTrial)
                    {
                        secondBody=root.AddComponent<CircleCollider2D>();
                        secondBody.enabled=false;
                        secondBody.isTrigger=true;
                        secondBody.includeLayers=cloneProxy.includeLayers;
                        secondBody.radius=radius;
                        secondBody.offset=new Vector2(0.05f,0);
                    }
                    var flyDamage=AccessTools.Field(typeof(Player),"m_FlyDamage");
                    var flyCooldown=AccessTools.Field(typeof(Player),"m_FlyDamageCD");
                    oldFlyDamage=(float)flyDamage.GetValue(actor.Player);
                    oldFlyCooldown=(float)flyCooldown.GetValue(actor.Player);
                    flyDamage.SetValue(actor.Player,5f);
                    flyCooldown.SetValue(actor.Player,FreeFlight?0.04f:0.08f);
                    pressStep=steps;
                    Plugin.Log.LogInfo($"PILOT contact input step={steps} state={Player.CurrentState.State} energy={actor.Player.Energy} cd={actor.Player.FlyDamageCD} layer={heartLayer}");
                }
                root.SetActive(true);
                cloneId=id;
                cloneHp=hp;
            }
            if(id!=cloneId || step<=poseStep || hp!=cloneHp || radius<=0 || killed)
                throw new InvalidDataException("Unexpected summon pose");
            poseStep=step;
            motionStep=step;
            motionOrigin=center;
            cloneProxy.transform.position=center;
            cloneProxy.radius=radius;
            if(LifetimeTrial)
            {
                Protocol.Require(r,12);
                beamView=ClownpieceDerivedTest.ReceiveTrialBeam(new DerivedPacket(room.Epoch,DerivedEventKind.LaserBody,
                    (uint)id,step,0,0,Protocol.Float(r),Protocol.Float(r),Protocol.Float(r)));
                looseView!.transform.position=center;
                if(MultiBeam)
                {
                    Protocol.Require(r,12);
                    otherView=ClownpieceDerivedTest.ReceiveTrialBeam(new DerivedPacket(room.Epoch,DerivedEventKind.LaserBody,
                        2,step,0,0,Protocol.Float(r),Protocol.Float(r),Protocol.Float(r)));
                }
                looseView.SetActive(true);
                shotStep=step;
                Plugin.Log.LogInfo($"PILOT contact guest beam={beamView.GetInstanceID()} active={beamView.activeInHierarchy} shot={looseView.GetInstanceID()}");
            }
            if(FlightInput)
            {
                requestedDamage=0;
                if(FreeFlight)
                {
                    cloneProxy.enabled=true;
                    Plugin.Log.LogInfo($"PILOT contact free origin={Player.Heart.position} target={center} radius={radius}");
                }
                return;
            }
            var player=actor.Player;
            var origin=player.transform.position;
            var stateObject=Player.CurrentState;
            var oldState=stateObject.State;
            var damage=AccessTools.Field(typeof(Player),"m_FlyDamage");
            var oldDamage=damage.GetValue(player);
            requestedDamage=0;
            try
            {
                HeroPlaytestTest.At(actor,origin+(Vector3)center-Player.Heart.position);
                if(Vector2.Distance(Player.Heart.position,center)>radius) throw new InvalidOperationException("P2 missed clone");
                stateObject.State=State.Fly;
                damage.SetValue(player,5f);
                var heart=Player.Heart.GetComponent<PlayerHeart>();
                var timers=(Dictionary<int,float>)AccessTools.Field(typeof(PlayerHeart),"TargetDic2").GetValue(heart);
                timers[cloneProxy.gameObject.GetInstanceID()]=player.FlyDamageCD+Time.fixedDeltaTime;
                AccessTools.Method(typeof(PlayerHeart),"OnTriggerStay2D").Invoke(heart,new object[]{cloneProxy});
            }
            finally
            {
                damage.SetValue(player,oldDamage);
                stateObject.State=oldState;
                HeroPlaytestTest.At(actor,origin);
            }
            Plugin.Log.LogInfo($"PILOT contact P2 flight id={id} step={step} damage={requestedDamage}");
            if(requestedDamage<=0) throw new InvalidOperationException("Missing P2 counter");
            for(int i=0;i<2;i++)
                Send(Control.FlightRequest,w=>{w.Put(id);w.Put(step);w.Put(requestedDamage);});
            return;
        }
        if(id!=cloneId || step!=poseStep) throw new InvalidDataException("Flight target mismatch");
        if(kind==Control.FlightRequest && room.Host)
        {
            Protocol.Require(r,4);
            var amount=Protocol.Float(r);
            if(amount!=5) throw new InvalidDataException("Flight damage mismatch");
            int sequence=step;
            if(FreeFlight)
            {
                Protocol.Require(r,4);
                sequence=r.GetInt();
                if(sequence<1 || sequence>accepted+1) throw new InvalidDataException("Unexpected counter sequence");
            }
            if(lastFlightStep>=sequence) {duplicates++;return;}
            lastFlightStep=sequence;
            var patrol=targetClone!;
            if(killed || !patrol || patrol.m_Die) throw new InvalidOperationException("Flight after death");
            var hp=patrol.HP;
            if(MovingClone)
            {
                var distance=Vector2.Distance(motionOrigin,patrol.transform.position);
                Plugin.Log.LogInfo($"PILOT contact moving host step={motionStep} travel={distance:F5} beamActive={firedBeam && firedBeam!.isActiveAndEnabled}");
                if(distance<0.01f || !firedBeam || !firedBeam!.isActiveAndEnabled)
                    throw new InvalidOperationException("Missing moving target or live beam");
            }
            AccessTools.Method(typeof(Patrol),"HitWithDirection").Invoke(patrol,
                new object[]{Vector2.zero,amount,0f,0f,true,0f,(DamageType)1,false,false,true});
            killed=patrol.m_Die;
            if(MovingClone && killed)
            {
                killStep=steps;
                if(!firedBeam || !firedBeam!.isActiveAndEnabled) beamOffStep=steps;
                Plugin.Log.LogInfo($"PILOT contact lethal step={steps} beamActiveAfter={beamOffStep==0}");
            }
            accepted++;
            var age=(steps-birthStep)*Time.fixedDeltaTime;
            Plugin.Log.LogInfo($"PILOT contact host hit step={step} applied={steps} hp={hp}->{patrol.HP} dead={killed} age={age}");
            if(patrol.HP>=hp || killed!=(patrol.HP<=0) || age>=patrol.AutoDesTime)
                throw new InvalidOperationException("Invalid native damage or lifetime");
            Send(Control.FlightResult,w=>{
                w.Put(id);w.Put(step);w.Put(patrol.HP);w.Put(killed);
                if(LifetimeTrial && killed)
                {
                    if(beamOffStep!=steps) throw new InvalidOperationException("Beam not retired on lethal hit");
                    w.Put(beamOffStep);
                    shotAtDeath=looseShot!.transform.position;
                }
            });
            return;
        }
        if(kind!=Control.FlightResult || room.Host) throw new InvalidDataException("Unexpected flight message");
        Protocol.Require(r,5);
        var remaining=Protocol.Float(r);
        killed=r.GetBool();
        if(remaining>=cloneHp || killed!=(remaining<=0)) throw new InvalidDataException("Invalid flight result");
        cloneHp=remaining;
        Plugin.Log.LogInfo($"PILOT contact P2 confirmed step={step} hp={cloneHp} dead={killed}");
        if(!killed) return;
        if(LifetimeTrial)
        {
            Protocol.Require(r,4);
            killStep=r.GetInt();
            if(!beamView!.activeInHierarchy || !looseView!.activeInHierarchy) throw new InvalidDataException("Missing live attacks");
            ClownpieceDerivedTest.ReceiveLaserEnd(new DerivedPacket(room.Epoch,DerivedEventKind.LaserEnd,(uint)id,killStep));
            shotAtDeath=looseView.transform.position;
            Plugin.Log.LogInfo($"PILOT contact guest revoke hostStep={killStep} localStep={steps} beam={beamView.activeSelf} shot={looseView.activeInHierarchy}");
            if(beamView.activeSelf) throw new InvalidDataException("Guest beam retained");
            if(MultiBeam)
            {
                if(!otherView!.activeInHierarchy) throw new InvalidDataException("Unrelated beam retired");
                Plugin.Log.LogInfo($"PILOT verify guest kill={killStep} first=off second=on");
            }
        }
        if(MovingClone)
        {
            float distance=Vector2.Distance(motionOrigin,cloneProxy!.transform.position);
            Plugin.Log.LogInfo($"PILOT contact moving guest step={motionStep} samples={motionStep-poseStep} travel={distance:F5}");
            if(Mathf.Abs(distance-0.7f*Time.fixedDeltaTime*(motionStep-poseStep))>0.002f)
                throw new InvalidDataException("Clone motion mismatch");
        }
        cloneProxy!.gameObject.SetActive(false);
        if(FlightInput)
        {
            GameInput.Apply(new GameInput {MouseAim=true});
            return;
        }
        done=true;
        Send(Control.Done);
    }

    private void SampleLooseShot()
    {
        if(!looseShot || looseShot!.isDestoryed || !looseShot.gameObject.activeInHierarchy)
            throw new InvalidOperationException("Independent shot retired early");
        var pos=looseShot.transform.position;
        if(killed && StartedSteps==killStep+15)
            Plugin.Log.LogInfo($"PILOT contact host independent step={StartedSteps} travel={Vector2.Distance(shotAtDeath,pos):F5}");
        Send(Control.LooseShot,w=>{
            w.Put(cloneId);w.Put(StartedSteps);w.Put(pos.x);w.Put(pos.y);
            if(MultiBeam) w.Put(otherDamage && otherDamage!.isActiveAndEnabled);
        });
    }

    private void ReadLooseShot(NetDataReader r)
    {
        Protocol.Require(r,16);
        if(r.GetInt()!=cloneId || r.GetInt()!=++shotStep || !looseView!.activeInHierarchy)
            throw new InvalidDataException("Independent shot continuity");
        looseView.transform.position=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(MultiBeam)
        {
            Protocol.Require(r,1);
            if(!r.GetBool() && !otherRetired)
            {
                if(!killed || shotStep<=killStep) throw new InvalidDataException("Second beam ended too early");
                ClownpieceDerivedTest.ReceiveLaserEnd(new DerivedPacket(room.Epoch,DerivedEventKind.LaserEnd,2,shotStep));
                otherRetired=!otherView!.activeSelf;
                Plugin.Log.LogInfo($"PILOT verify guest second end={shotStep} firstOff={!beamView!.activeSelf} secondOff={otherRetired}");
            }
        }
        if(!killed) return;
        if(beamView!.activeSelf) throw new InvalidDataException("Guest beam reappeared");
        if(++postKillSamples!=15) return;
        float distance=Vector2.Distance(shotAtDeath,looseView.transform.position);
        Plugin.Log.LogInfo($"PILOT contact guest independent step={shotStep} post={postKillSamples} travel={distance:F5} beam={beamView.activeSelf}");
        if(distance<0.01f) throw new InvalidDataException("Frozen independent projectile");
    }

    private void TickInputFlight()
    {
        var current=Player.CurrentState.State;
        if(SprintTrial)
        {
            if(steps-pressStep>55) throw new InvalidOperationException($"Sprint timeout state={current} calls={impactCalls} body={bodyCalls} starts={sprintStarts}");
            if(killed)
            {
                if(current!=State.Normal || steps-impactStep<18) return;
                Plugin.Log.LogInfo($"PILOT verify sprint resolved step={steps} calls={impactCalls} accepted={impactAccepted} body={bodyCalls} hp={health}->{actor.Player.CurHP} starts={sprintStarts}");
                if(impactCalls<2 || impactAccepted!=1 || bodyCalls!=0 || actor.Player.CurHP!=health || sprintStarts!=1)
                    throw new InvalidOperationException("Sprint contact mismatch");
                done=true;
                Send(Control.Done);
                return;
            }
            GameInput.Apply(new GameInput {MouseAim=true,Right=1,Sprint=1});
            if(current==State.Sprint && !cloneProxy!.enabled)
            {
                cloneProxy.enabled=secondBody!.enabled=true;
                Plugin.Log.LogInfo($"PILOT verify sprint armed step={steps} heart={Player.Heart.position} target={cloneProxy.transform.position} radius={cloneProxy.radius}");
            }
            if(requestedDamage==0 || impactStep!=0) return;
            impactStep=steps;
            Plugin.Log.LogInfo($"PILOT verify sprint impact step={steps} physics={physicsHit} damage={requestedDamage} hp={actor.Player.CurHP} invincible={actor.Player.Invincible}");
            if(!physicsHit) throw new InvalidOperationException("Impact outside sprint");
            for(int i=0;i<2;i++)
                Send(Control.FlightRequest,w=>{w.Put(cloneId);w.Put(poseStep);w.Put(requestedDamage);});
            return;
        }
        if(killed)
        {
            if(current==State.Fly || LifetimeTrial && postKillSamples<15 || MultiBeam && !otherRetired) return;
            Plugin.Log.LogInfo($"PILOT contact released step={steps} state={current} starts={flightStarts} hits={flightHits} energy={actor.Player.Energy}");
            if(flightStarts!=1 || flightHits!=2) throw new InvalidOperationException("Unexpected input flight counts");
            done=true;
            Send(Control.Done);
            return;
        }
        if(steps-pressStep>45)
            throw new InvalidOperationException($"Flight input timeout state={current} fly={flyStep} hits={flightHits} heart={Player.Heart.position} proxy={cloneProxy!.transform.position}");
        var proxy=cloneProxy!;
        var delta=proxy.transform.position-Player.Heart.position;
        var input=new GameInput {MouseAim=true,Sprint=1,Up=1};
        if(FreeFlight)
        {
            input.Right=delta.x>0.3f?1:0;
            input.Left=delta.x< -0.3f?1:0;
            input.Up=delta.y>0.3f?1:0;
            input.Down=delta.y< -0.3f?1:0;
        }
        GameInput.Apply(input);
        if(current!=State.Fly) return;
        if(flyStep==0)
        {
            flyStep=steps;
            Plugin.Log.LogInfo($"PILOT contact entered Fly step={steps} energy={actor.Player.Energy}");
        }
        if(lastFlightStep==poseStep) return;
        if(requestedDamage==0)
        {
            if(FreeFlight) return;
            // Control position only. Unity dispatches the trigger and PlayerHeart advances its own timer.
            HeroPlaytestTest.At(actor,actor.Player.transform.position+proxy.transform.position-Player.Heart.position);
            proxy.enabled=true;
            return;
        }
        if(!FreeFlight) proxy.enabled=false;
        if(!physicsHit) throw new InvalidOperationException("Counter outside flying physics step");
        if(!FreeFlight || flightHits==1) lastFlightStep=poseStep;
        flightHits++;
        Plugin.Log.LogInfo($"PILOT contact physical P2 hit={flightHits} step={steps} pose={poseStep} damage={requestedDamage} fixed={physicsHit}");
        for(int i=0;i<2;i++)
            Send(Control.FlightRequest,w=>{
                w.Put(cloneId);w.Put(poseStep);w.Put(requestedDamage);
                if(FreeFlight) w.Put(flightHits);
            });
        requestedDamage=0;
    }

    private int lastFlightStep;
    private void StopSummon()
    {
        if(LifetimeTrial)
        {
            if(looseShot && looseShot!.gameObject.activeSelf && !looseShot.isDestoryed) AssetUtil.Recycle(looseShot);
            if(looseView) Object.Destroy(looseView);
            if(!room.Host) ClownpieceDerivedTest.ResetSession();
            shotStep=postKillSamples=0;
        }
        summonHooks?.UnpatchSelf();
        summonHooks=null;
        if(FlightInput && pressStep!=0 && actor.Player)
        {
            AccessTools.Field(typeof(Player),"m_FlyDamage").SetValue(actor.Player,oldFlyDamage);
            AccessTools.Field(typeof(Player),"m_FlyDamageCD").SetValue(actor.Player,oldFlyCooldown);
        }
        pressStep=flyStep=flightHits=0;
        impactCalls=impactAccepted=bodyCalls=impactStep=0;
        stays=0;
        lastStay=firstHitTime=0;
        if(cloneProxy) Object.Destroy(cloneProxy!.gameObject);
        targetClone=null;
        firingEmitter=null;
        otherEmitter=null;
        otherDamage=null;
        otherView=null;
        otherRetired=false;
        firedBeam=null;
        motionStep=killStep=beamOffStep=0;
        fired=false;
        cloneId=birthStep=poseStep=lastFlightStep=accepted=duplicates=0;
        killed=false;
    }
}
#endif
