#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private static readonly bool WindEnabled=Environment.GetEnvironmentVariable("THOIFNET_AYA_WIND")=="1";
    private static readonly bool WindProbe=Environment.GetEnvironmentVariable("THOIFNET_WIND_PROBE")=="1";
    private bool WindTrial=>ClownpiecePattern && WindEnabled;
    private Harmony? windHooks;
    private static MovementPilotTest? wind;
    private sealed class Leaf
    {
        internal int Type,Start;
        internal float Angle;
        internal bool Captured;
    }
    private readonly Dictionary<Bullet,Leaf> leaves=new();
    private readonly Dictionary<Bullet,int> spawnSteps=new();
    private int coreStep,hitCalls,spawnBatch,spawnFrame,spawnPeak;
    private Collider2D? coreNode;
    private Vector2 entryVelocity;
    private readonly int[] leafBirths=new int[6],turns=new int[6],samples=new int[6];
    private readonly GameObject?[] leafViews=new GameObject?[6];
    private readonly Bullet?[] sentLeaf=new Bullet?[6];
    private int slashTasks,wallCount,captures,releases,retiredCaptured,contacts,wallTouch,peakBatch,batchFrame,batchSize;
    private int firstCapture,firstRelease,firstVisible,windStart;
    private float maxLag;
    private Bullet? capturedLeaf;
    private readonly bool[] visibleLeaf=new bool[6];
    private int probeStep,wallStep,windLast,firstContact;
    private FengQiang2? probeWall;
    private Bullet? probeLeaf,contactLeaf;
    private Vector2 priorVelocity;
    private float peakVelocityChange;

    private static void ScheduleLeaf(Action<int> __0)
    {
        if(!__0.Method.Name.StartsWith("<Slash>") || __0.Method.DeclaringType?.DeclaringType!=typeof(BossPerformance_Aya)) return;
        var p=wind!;
        if(++p.slashTasks==1) Plugin.Log.LogInfo($"PILOT verify slash scheduled step={p.StartedSteps} frame={Time.frameCount}");
    }

    private static void WindSpawn(Bullet __instance)
    {
        var p=wind!;
        p.spawnSteps[__instance]=p.StartedSteps;
        if(p.spawnFrame!=Time.frameCount)
        {
            p.spawnFrame=Time.frameCount;
            p.spawnBatch=0;
        }
        p.spawnPeak=Math.Max(p.spawnPeak,++p.spawnBatch);
    }

    private static void WindHit(Collider2D __0,int __1)
    {
        var p=wind!;
        var bullet=__0 ? __0.GetComponentInParent<Bullet>() : null;
        if(++p.hitCalls<=5)
            Plugin.Log.LogInfo($"PILOT verify player hit step={p.StartedSteps} source={__0?.name} type={bullet?.BulletType} damage={__1} hp={p.actor.Player.CurHP} velocity={Player.Rigidbody2D.linearVelocity}");
    }

    private static void WindBullet(Bullet __instance)
    {
        int id=(int)__instance.BulletType;
        if(id is not (60001 or 60003 or 60005)) return;
        var p=wind!;
        int slot=id-60000;
        var angle=__instance.transform.eulerAngles.z;
        if(!p.leaves.TryGetValue(__instance,out var leaf))
        {
            leaf=new Leaf {Type=slot,Start=p.StartedSteps,Angle=angle};
            p.leaves.Add(__instance,leaf);
            if(++p.leafBirths[slot]==1)
                Plugin.Log.LogInfo($"PILOT verify leaf type={id} spawn={p.spawnSteps.GetValueOrDefault(__instance,-1)} firstFixed={p.StartedSteps} frame={Time.frameCount} pos={__instance.transform.position}");
            if(p.batchFrame!=Time.frameCount) {p.batchFrame=Time.frameCount;p.batchSize=0;}
            p.peakBatch=Math.Max(p.peakBatch,++p.batchSize);
            if(!p.sentLeaf[slot]) p.sentLeaf[slot]=__instance;
        }
        if(Mathf.Abs(Mathf.DeltaAngle(leaf.Angle,angle))>0.1f) p.turns[slot]++;
        leaf.Angle=angle;
    }

    private static void WindCapture(Bullet __instance,bool __0)
    {
        var p=wind!;
        if(!p.leaves.TryGetValue(__instance,out var leaf) || leaf.Captured==__0) return;
        leaf.Captured=__0;
        if(__0)
        {
            p.captures++;
            if(leaf.Type==1 && p.firstCapture==0)
            {
                p.probeWall=__instance.transform.GetComponentInParent<FengQiang2>() ?? p.probeWall;
                p.capturedLeaf=__instance;
                p.firstCapture=p.StartedSteps;
                Plugin.Log.LogInfo($"PILOT verify capture 60001 birth={leaf.Start} step={p.firstCapture} pos={__instance.transform.position}");
            }
        }
        else
        {
            p.releases++;
            if(__instance==p.capturedLeaf)
            {
                p.firstRelease=p.StartedSteps;
                Plugin.Log.LogInfo($"PILOT verify release 60001 step={p.firstRelease} pos={__instance.transform.position}");
            }
        }
    }

    private static void WindRecycle(Bullet __instance)
    {
        var p=wind!;
        p.spawnSteps.Remove(__instance);
        if(!p.leaves.Remove(__instance,out var leaf)) return;
        if(leaf.Captured) p.retiredCaptured++;
        if(p.sentLeaf[leaf.Type]==__instance) p.sentLeaf[leaf.Type]=null;
        if(p.capturedLeaf==__instance)
        {
            Plugin.Log.LogInfo($"PILOT verify recycle tracked step={p.StartedSteps} captured={leaf.Captured}");
            p.capturedLeaf=null;
        }
    }

    private static void WindWall(FengQiang2 __instance)
    {
        var p=wind!;
        if(++p.wallCount==1)
            Plugin.Log.LogInfo($"PILOT verify wall step={p.StartedSteps} name={__instance.name} nodes={(__instance.GetComponentsInChildren<global::Node>().Length)}");
    }

    private static void WindStay(global::Node __instance,Collider2D __0)
    {
        var p=wind!;
        if(p.probeLeaf && p.firstCapture==0 && __0.GetComponentInParent<Bullet>()==p.probeLeaf)
            p.probeWall=__instance.GetComponentInParent<FengQiang2>() ?? p.probeWall;
        if(!__0.CompareTag("PlayerCore")) return;
        if(++p.wallTouch==1)
            Plugin.Log.LogInfo($"PILOT verify core in wall step={p.StartedSteps} velocity={Player.Rigidbody2D.linearVelocity}");
    }

    private static void WindContact(Bullet __instance)
    {
        var p=wind!;
        if(!p.leaves.TryGetValue(__instance,out var leaf)) return;
        if(p.firstContact==0) p.firstContact=p.StartedSteps;
        if(++p.contacts<=2) Plugin.Log.LogInfo($"PILOT verify contact type={60000+leaf.Type} step={p.StartedSteps} captured={leaf.Captured} velocity={Player.Rigidbody2D.linearVelocity}");
    }

    private void SampleWind()
    {
        if(WindProbe)
        {
            var velocity=Player.Rigidbody2D.linearVelocity;
            if(coreStep!=0 && StartedSteps-coreStep is >0 and <=10)
            {
                peakVelocityChange=Mathf.Max(peakVelocityChange,Vector2.Distance(priorVelocity,velocity));
                if(StartedSteps-coreStep is 1 or 5 or 10)
                    Plugin.Log.LogInfo($"PILOT verify wall overlap step={StartedSteps} inside={coreNode && coreNode!.OverlapPoint(Player.Heart.position)} heart={Player.Heart.position} entry={entryVelocity} velocity={velocity} hp={actor.Player.CurHP}");
            }
            priorVelocity=velocity;
        }
        foreach(int slot in windSlots)
        {
            var b=sentLeaf[slot];
            if(!b || samples[slot]>=120) continue;
            var tr=b!.transform;
            Send(Control.WindPose,w=>{
                w.Put(slot);w.Put(StartedSteps);w.Put(tr.position.x);w.Put(tr.position.y);w.Put(tr.eulerAngles.z);
                w.Put(b.JuanRu);
            });
            samples[slot]++;
        }
    }

    private static readonly int[] windSlots={1,3,5};
    private void ReadWind(NetDataReader r)
    {
        Protocol.Require(r,21);
        int slot=r.GetInt(),step=r.GetInt();
        if(slot is not (1 or 3 or 5)) throw new InvalidDataException("Unknown leaf type");
        maxLag=Mathf.Max(maxLag,StartedSteps-step);
        var pos=new Vector3(Protocol.Float(r),Protocol.Float(r),0);
        var angle=Protocol.Float(r);
        bool captured=r.GetBool();
        if(slot==1 && captured && firstCapture==0) firstCapture=step;
        if(slot==1 && !captured && firstCapture!=0 && firstRelease==0) firstRelease=step;
        var view=leafViews[slot]??=Object.Instantiate(room.World.PilotTemplate(room.World.PilotBulletPrefab(60000+slot)!));
        view.transform.SetPositionAndRotation(pos,Quaternion.Euler(0,0,angle));
        view.SetActive(true);
        samples[slot]++;
    }

    private void PlaceWindProbes()
    {
        if(windLast==steps) return;
        windLast=steps;
        if(probeStep==0 && steps-windStart>200 && !actor.Player.Invincible)
        {
            var prefab=room.World.PilotBulletPrefab(60005)!;
            contactLeaf=AssetUtil.SpawnPooled<Bullet>(prefab);
            contactLeaf.BulletType=(EnumBullet)60005;
            contactLeaf.transform.position=Player.Heart.position+Vector3.up*2;
            contactLeaf.InitFinish(actor.Player.transform);
            contactLeaf.Velocity=0;
            contactLeaf.RecycleTime=5;
            probeStep=steps;
            Plugin.Log.LogInfo($"PILOT verify contact fixture={prefab.name} type={(int)contactLeaf.BulletType} hp={actor.Player.CurHP}");
        }
        if(probeStep!=0 && steps-probeStep is >=5 and <=10 && contactLeaf && contactLeaf!.gameObject.activeInHierarchy)
        {
            contactLeaf.transform.position=Player.Heart.position;
            Physics2D.SyncTransforms();
        }
        if(probeStep!=0 && steps-probeStep==25)
            Plugin.Log.LogInfo($"PILOT verify contact result hp={actor.Player.CurHP} first={firstContact} velocity={Player.Rigidbody2D.linearVelocity}");
        if(wallCount==0 || steps%2!=0 || coreStep!=0 && steps-coreStep<16 || wallStep!=0) return;
        foreach(var node in Object.FindObjectsByType<global::Node>(FindObjectsSortMode.None))
        {
            var pos=node.transform.position;
            if(Mathf.Abs(pos.x)>7 || pos.y<2 || pos.y>7) continue;
            probeWall=node.GetComponentInParent<FengQiang2>();
            if(!probeWall || probeWall.m_Die) continue;
            if(coreStep==0)
            {
                coreNode=node.GetComponent<Collider2D>() ?? node.GetComponentInChildren<Collider2D>();
                if(!coreNode) continue;
                HeroPlaytestTest.At(actor,actor.Player.transform.position+coreNode!.bounds.center-Player.Heart.position);
                Physics2D.SyncTransforms();
                entryVelocity=priorVelocity=Player.Rigidbody2D.linearVelocity;
                coreStep=steps;
                Plugin.Log.LogInfo($"PILOT verify wall entry step={steps} inside={coreNode.OverlapPoint(Player.Heart.position)} hp={actor.Player.CurHP} name={probeWall.name}");
                break;
            }
            var prefab=room.World.PilotBulletPrefab(60001)!;
            probeLeaf=AssetUtil.SpawnPooled<Bullet>(prefab);
            probeLeaf.BulletType=(EnumBullet)60001;
            probeLeaf.transform.position=pos;
            probeLeaf.InitFinish(actor.Player.transform);
            probeLeaf.Velocity=1;
            probeLeaf.RecycleTime=6;
            wallStep=steps;
            Plugin.Log.LogInfo($"PILOT verify wall fixture={prefab.name} type={(int)probeLeaf.BulletType} step={steps} node={pos} hp={actor.Player.CurHP} velocity={Player.Rigidbody2D.linearVelocity}");
            break;
        }
    }

    private void TickWind()
    {
        if(room.Host)
        {
            if(!patternLaunched)
            {
                wind=this;
                windStart=steps;
                windHooks=new Harmony("org.dongfang.thoifnet.aya-wind");
                void Watch(Type type,string name,string handler)=>windHooks.Patch(AccessTools.Method(type,name),
                    prefix:new HarmonyMethod(typeof(MovementPilotTest),handler));
                Watch(typeof(PETimer),"AddTimeTask",nameof(ScheduleLeaf));
                Watch(typeof(Bullet),"OnSpawn",nameof(WindSpawn));
                Watch(typeof(Player),"Hit",nameof(WindHit));
                Watch(typeof(Player),"NewHit",nameof(WindHit));
                Watch(typeof(Bullet),"FixedUpdate",nameof(WindBullet));
                Watch(typeof(Bullet),"set_JuanRu",nameof(WindCapture));
                Watch(typeof(Bullet),"OnRecycle",nameof(WindRecycle));
                Watch(typeof(Bullet),"OnHitPlayer",nameof(WindContact));
                Watch(typeof(global::Node),"OnTriggerStay2D",nameof(WindStay));
                windHooks.Patch(AccessTools.Method(typeof(FengQiang2),"CreateAllNode"),
                    postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(WindWall)));
                if(!WindProbe) actor.Player.InvincibleTime=50;
                patternLaunched=true;
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
            }
            if(WindProbe)
            {
                PlaceWindProbes();
                if(firstCapture!=0 && steps-firstCapture>=4 && probeWall && !probeWall!.m_Die && firstRelease==0)
                {
                    Plugin.Log.LogInfo($"PILOT verify controlled wall retirement step={steps}");
                    probeWall.Die(false,0.3f,true);
                }
                if(actor.Player.CurHP<=3) actor.Player.InvincibleTime=50;
            }
            if(steps-windStart<1250 && (firstRelease==0 || steps-firstRelease<15 || slashTasks==0 || contacts==0 || leafBirths[3]==0 || leafBirths[5]==0)) return;
            Plugin.Log.LogInfo($"PILOT verify wall result step={wallStep} hp={actor.Player.CurHP} peakVelocityDelta={peakVelocityChange} capture={firstCapture} release={firstRelease} hitCalls={hitCalls} allBulletSpawnPeak={spawnPeak}");
            Plugin.Log.LogInfo($"PILOT verify wind tasks={slashTasks} walls={wallCount} captures={captures} releases={releases} retiredInside={retiredCaptured} touch={wallTouch} contacts={contacts} peakBatch={peakBatch}");
            foreach(int slot in windSlots) Plugin.Log.LogInfo($"PILOT verify host type={60000+slot} leafBirths={leafBirths[slot]} turns={turns[slot]} sent={samples[slot]}");
        }
        else
        {
            foreach(int slot in windSlots)
            {
                var view=leafViews[slot];
                if(!visibleLeaf[slot] && view && view!.GetComponentsInChildren<Renderer>().Any(r=>r.isVisible))
                {
                    visibleLeaf[slot]=true;
                    if(firstVisible==0) firstVisible=StartedSteps;
                    Plugin.Log.LogInfo($"PILOT verify visible type={60000+slot} step={StartedSteps} frame={Time.frameCount}");
                }
            }
            if(!peerDone) return;
            Plugin.Log.LogInfo($"PILOT verify guest received={samples[1]},{samples[3]},{samples[5]} maxStepLag={maxLag} firstVisible={firstVisible} capture={firstCapture} release={firstRelease}");
        }
        done=true;
        Send(Control.Done);
    }

    private void StopWind()
    {
        windHooks?.UnpatchSelf();
        wind=null;
        foreach(var view in leafViews) if(view) Object.Destroy(view);
    }
}
#endif
