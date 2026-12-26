#if THOIFNET_TEST
using System;
using System.IO;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private static readonly bool NaturalEnabled=Environment.GetEnvironmentVariable("THOIFNET_NATURAL_SUMMON")=="1";
    private bool NaturalTrial=>ClownpiecePattern && NaturalEnabled;
    private Transform? naturalTarget;
    private int naturalId,naturalStep,naturalSamples;
    private Vector2 naturalLast;
    private float naturalDistance;
    private Harmony? naturalHooks;
    private Bullet? naturalShot;
    private GameObject? naturalShotView;
    private int naturalEnd,attackEnd,attackSamples;
    private Vector2 attackLast;
    private float attackTravel;

    private static void ObserveNaturalShot(Bullet __instance,Transform __0)
    {
        var pilot=NetworkSession.Instance!.Pilot!;
        if(!__0 || pilot.naturalId!=0) return;
        var owner=__0.GetComponentInParent<Patrol>();
        if(!owner || !owner.name.StartsWith("魔理沙分身")) return;
        pilot.naturalShot=__instance;
        pilot.naturalTarget=owner.transform;
        pilot.naturalId=1;
        Plugin.Log.LogInfo($"PILOT contact natural fire step={pilot.StartedSteps} owner={owner.name} emitter={__0.name} type={(int)__instance.BulletType}");
    }

    private static void ObserveNaturalRecycle(Bullet __instance)
    {
        var pilot=NetworkSession.Instance!.Pilot!;
        if(__instance==pilot.naturalShot)
        {
            Plugin.Log.LogInfo($"PILOT contact natural recycle step={pilot.StartedSteps} type={(int)__instance.BulletType}");
            pilot.naturalShot=null;
        }
    }

    private void ReceiveNaturalAttack(NetDataReader r)
    {
        Protocol.Require(r,13);
        byte kind=r.GetByte();
        int step=r.GetInt();
        var pos=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(kind==0)
        {
            naturalShotView??=new GameObject("Natural attack pose");
            naturalShotView.transform.position=pos;
            RecordAttack(naturalShotView.transform.position);
        }
        else if(kind==1)
        {
            naturalEnd=step;
            naturalTarget!.gameObject.SetActive(false);
        }
        else if(kind==2)
        {
            attackEnd=step;
            naturalShotView!.SetActive(false);
        }
        else throw new InvalidDataException("Invalid attack marker");
    }

    private void RecordAttack(Vector2 pos)
    {
        if(attackSamples++>0) attackTravel+=Vector2.Distance(attackLast,pos);
        attackLast=pos;
    }

    private void SampleNatural()
    {
        void Notify(byte kind,Vector2 pos)=>Send(Control.NaturalAttack,w=>{
            w.Put(kind);w.Put(StartedSteps);w.Put(pos.x);w.Put(pos.y);
        });
        if(naturalShot && naturalShot!.gameObject.activeInHierarchy && !naturalShot.isDestoryed)
        {
            RecordAttack(naturalShot.transform.position);
            Notify(0,attackLast);
        }
        else if(attackSamples>0 && attackEnd==0)
        {
            attackEnd=StartedSteps;
            Notify(2,attackLast);
        }
        if(naturalId==0) return;
        if(naturalEnd!=0) return;
        if(!naturalTarget || !naturalTarget!.gameObject.activeInHierarchy)
        {
            naturalEnd=StartedSteps;
            Notify(1,naturalLast);
            return;
        }
        Vector2 pos=naturalTarget.position;
        Send(Control.NaturalPose,w=>{
            w.Put(naturalId);w.Put(StartedSteps);w.Put(pos.x);w.Put(pos.y);w.Put(naturalTarget.eulerAngles.z);
        });
        RecordNatural(StartedSteps,pos);
        if(naturalSamples==180)
        {
            var owner=naturalTarget.GetComponent<Patrol>();
            Plugin.Log.LogInfo($"PILOT contact natural controlled retirement step={StartedSteps} auto={owner.AutoDesTime}");
            owner.Die(false,0.3f,true);
        }
    }

    private void ReceiveNatural(NetDataReader r)
    {
        Protocol.Require(r,20);
        int id=r.GetInt(),step=r.GetInt();
        if(naturalSamples==0)
        {
            naturalId=id;
            naturalTarget=new GameObject("Natural summon pose").transform;
        }
        if(id!=naturalId) throw new InvalidDataException("Unexpected summon");
        naturalTarget!.SetPositionAndRotation(new Vector3(Protocol.Float(r),Protocol.Float(r),0),
            Quaternion.Euler(0,0,Protocol.Float(r)));
        RecordNatural(step,naturalTarget.position);
    }

    private void RecordNatural(int step,Vector2 position)
    {
        if(naturalSamples>0)
        {
            if(step!=naturalStep+1) throw new InvalidDataException("Missing summon pose");
            naturalDistance+=Vector2.Distance(position,naturalLast);
        }
        naturalStep=step;
        naturalLast=position;
        naturalSamples++;
    }

    private void TickNatural()
    {
        if(room.Host)
        {
            if(!patternLaunched)
            {
                naturalHooks=new Harmony("org.dongfang.thoifnet.natural-summon");
                naturalHooks.Patch(AccessTools.Method(typeof(Bullet),"InitFinish"),
                    postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveNaturalShot)));
                naturalHooks.Patch(AccessTools.Method(typeof(Bullet),"OnRecycle"),
                    prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveNaturalRecycle)));
                actor.Player.InvincibleTime=60;
                patternLaunched=true;
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
            }
            if(steps>1300) throw new InvalidOperationException($"Missing natural samples ownerEnd={naturalEnd} shotEnd={attackEnd} shots={attackSamples}");
            if(naturalEnd==0 || attackEnd==0 || steps<Math.Max(naturalEnd,attackEnd)+10) return;
        }
        else if(!peerDone) return;
        Plugin.Log.LogInfo($"PILOT contact natural host={room.Host} id={naturalId} samples={naturalSamples} last={naturalStep} pos={naturalLast} travel={naturalDistance:F5}");
        Plugin.Log.LogInfo($"PILOT contact natural ownerEnd={naturalEnd} attackEnd={attackEnd} samples={attackSamples} distance={attackTravel:F5}");
        if(naturalEnd==0 || attackEnd==0 || attackTravel<0.1f) throw new InvalidOperationException("Missing natural attack");
        if(naturalSamples<10 || naturalDistance<0.1f) throw new InvalidOperationException("Insufficient natural motion");
        done=true;
        Send(Control.Done);
    }

    // Scene unload can destroy the orbit manager before its delayed transform tween starts.
    [HarmonyPatch(typeof(Patrol),"OnDestroy")]
    private static class OrbitManagerExit
    {
        private static bool Prepare()=>NaturalEnabled && Plugin.Isolated && Plugin.LoopbackTest;
        private static void Postfix(Patrol __instance)
        {
            if(!__instance.name.StartsWith("魔理沙三阶段环绕管理器")) return;
            int count=DG.Tweening.DOTween.Kill(__instance.transform,complete:false);
            Plugin.Log.LogInfo($"PILOT verify orbit exit name={__instance.name} tweens={count}");
        }
    }
}
#endif
