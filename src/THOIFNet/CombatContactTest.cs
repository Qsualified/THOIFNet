#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private static readonly bool ContactEnabled=Environment.GetEnvironmentVariable("THOIFNET_CONTACT_TRIAL")=="1";
    private bool ContactTrial=>ClownpiecePattern && ContactEnabled && !ShapeTrial;
    private Coroutine? contactRun;
    private readonly List<GameObject> contactFixtures=new();
    private static int counterBoss,counterPatrol;
    private static readonly bool NativeOrder=Environment.GetEnvironmentVariable("THOIFNET_NATIVE_ORDER")=="1";
    private static float bulletTime,beamTime;
    private static string hitOrder="";

    private static void ObserveDamageOrder(Collider2D __0,int __1)
    {
        if(__0 && __0.CompareTag("EnemyLaser")) beamTime=Time.fixedTime;
        else bulletTime=Time.fixedTime;
        hitOrder+=__1.ToString();
        Plugin.Log.LogInfo($"PILOT verify damage order={hitOrder} fixed={Time.fixedTime:F4} invincible={Player.Instance.Invincible} state={Player.CurrentState.State}");
    }

    // Observe the native dispatch without running AI, combat effects or death on inactive fixtures.
    private static bool CountBossCounter(float __0)
    {
        if(__0>0) counterBoss++;
        return false;
    }

    private static bool CountPatrolCounter(float __1)
    {
        if(__1>0) counterPatrol++;
        return false;
    }

    private IEnumerator RunContacts()
    {
        var player=actor.Player;
        if(NativeOrder)
        {
            yield return HeroCampTest.Wait("native order ready",()=>!player.Invincible && room.World.PilotBulletPrefab(50),8);
            var hooks=new Harmony("org.dongfang.thoifnet.damage-order");
            var beam=new GameObject("TestOnly-哆来咪高伤害激光"){tag="EnemyLaser"};
            contactFixtures.Add(beam);
            beam.transform.position=Player.Heart.position;
            beam.AddComponent<Rigidbody2D>().bodyType=RigidbodyType2D.Kinematic;
            var box=beam.AddComponent<BoxCollider2D>();
            box.isTrigger=true;
            box.includeLayers=1<<Player.Heart.gameObject.layer;
            hitOrder="";
            beamTime=bulletTime=-1;
            var bullet=AssetUtil.SpawnPooled<Bullet>(room.World.PilotBulletPrefab(50)!);
            try
            {
                hooks.Patch(AccessTools.Method(typeof(Player),"Hit"),prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveDamageOrder)));
                bullet.transform.position=Player.Heart.position+Vector3.up*3;
                bullet.InitFinish(player.transform);
                bullet.Velocity=0;
                bullet.RecycleTime=5;
                yield return new WaitForFixedUpdate();
                bullet.transform.position=Player.Heart.position;
                Physics2D.SyncTransforms();
                yield return new WaitForFixedUpdate();
                beam.SetActive(false);
                yield return new WaitForSeconds(0.35f);
                Plugin.Log.LogInfo($"PILOT verify native order={hitOrder} beam={beamTime:F4} bullet={bulletTime:F4} hp={health}->{player.CurHP} recycled={!bullet || !bullet.gameObject.activeInHierarchy}");
                if(beamTime<0 || beamTime!=bulletTime || hitOrder is not ("12" or "21") || player.CurHP!=health-(hitOrder[0]-'0'))
                    throw new InvalidOperationException("Native mixed order mismatch");
            }
            finally
            {
                hooks.UnpatchSelf();
                if(bullet && bullet.gameObject.activeSelf && !bullet.isDestoryed) AssetUtil.Recycle(bullet);
            }
            done=true;
            Send(Control.Done);
            yield break;
        }
        var heart=Player.Heart.GetComponent<PlayerHeart>();
        var stay=AccessTools.Method(typeof(PlayerHeart),"OnTriggerStay2D");
        Collider2D Fixture(string tag)
        {
            var go=new GameObject(tag){tag=tag};
            contactFixtures.Add(go);
            go.SetActive(false);
            go.transform.position=heart.transform.position;
            return go.AddComponent<BoxCollider2D>();
        }
        var body=Fixture("BossCore");
        var boss=body.gameObject.AddComponent<Boss>();
        var second=body.gameObject.AddComponent<CircleCollider2D>();
        var summon=Fixture("EnemyClone");
        var patrol=summon.gameObject.AddComponent<Patrol>();
        patrol.enabled=false;
        summon.enabled=false;
        var blade=Fixture("EnemyAttack");
        void Contact(Collider2D shape)
        {
            var previous=Boss.Instance;
            Boss.Instance=boss;
            try { stay.Invoke(heart,new object[]{shape}); }
            finally { Boss.Instance=previous; }
        }

        yield return HeroCampTest.Wait("contact ready",()=>Player.CurrentState.State==State.Normal && !player.Invincible,6);
        boss.CantHitPlayer=true;
        Contact(body);
        boss.CantHitPlayer=false;
        summon.name="不对主角造成伤害";
        Contact(summon);
        summon.name="EnemyClone";
        var cd=player.当前持续伤害CD;
        player.当前持续伤害CD=1;
        try { Contact(body); Contact(summon); }
        finally { player.当前持续伤害CD=cd; }
        yield return new WaitForSeconds(0.2f);
        Plugin.Log.LogInfo($"PILOT contact blocked boss/name/cd HP={health}->{player.CurHP}");
        if(player.CurHP!=health) throw new InvalidOperationException("Suppressed contact damaged player");

        foreach(var shape in new[]{summon,body,blade,room.Host?body:blade})
        {
            yield return HeroCampTest.Wait("contact recovery",()=>Player.CurrentState.State==State.Normal &&
                !player.Invincible && player.当前持续伤害CD<=0,8);
            var hp=player.CurHP;
            var mixed=hp==health-3;
            Contact(shape);
            if(mixed) Contact(room.Host?blade:body);
            yield return new WaitForSeconds(0.35f);
            Plugin.Log.LogInfo($"PILOT contact first={shape.tag} mixed={mixed} HP={hp}->{player.CurHP}");
            if(player.CurHP!=hp-1) throw new InvalidOperationException("Unexpected contact HP");
        }

        yield return HeroCampTest.Wait("flight ready",()=>Player.CurrentState.State==State.Normal && !player.Invincible,8);
        var timers=(Dictionary<int,float>)AccessTools.Field(typeof(PlayerHeart),"TargetDic2").GetValue(heart);
        var damage=AccessTools.Field(typeof(Player),"m_FlyDamage");
        var oldDamage=damage.GetValue(player);
        var cooldown=AccessTools.Field(typeof(Player),"m_FlyDamageCD");
        var oldCooldown=cooldown.GetValue(player);
        var stateObject=Player.CurrentState;
        var oldState=stateObject.State;
        var harmony=new Harmony("org.dongfang.thoifnet.contact-test");
        var battle=BaseSingleTon<BattleManager>.Instance;
        var tag=battle.CurDamageTag;
        counterBoss=counterPatrol=0;
        try
        {
            harmony.Patch(AccessTools.Method(typeof(Boss),"Hit"),prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(CountBossCounter)));
            harmony.Patch(AccessTools.Method(typeof(Patrol),"HitWithDirection"),prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(CountPatrolCounter)));
            damage.SetValue(player,5f);
            cooldown.SetValue(player,0.2f);
            stateObject.State=State.Fly;
            var limit=player.FlyDamageCD;
            var key=body.gameObject.GetInstanceID();
            Contact(body);
            timers[key]=limit;
            Contact(body);
            var boundary=counterBoss;
            timers[key]=limit+Time.fixedDeltaTime;
            Contact(body);
            Contact(second);
            var shared=counterBoss;
            // GetComponentInParent<Patrol>() skips inactive objects. Keep AI and physics disabled.
            summon.gameObject.SetActive(true);
            if(summon.GetComponentInParent<Patrol>()!=patrol)
                throw new InvalidOperationException("Missing summon contact owner");
            timers[summon.gameObject.GetInstanceID()]=limit+Time.fixedDeltaTime;
            Contact(summon);
            summon.gameObject.SetActive(false);
            stateObject.State=oldState;
            timers[key]=limit+Time.fixedDeltaTime;
            boss.CantHitPlayer=true;
            Contact(body);
            Plugin.Log.LogInfo($"PILOT contact flight cd={limit} boundary={boundary} shared={shared} afterExit={counterBoss} patrol={counterPatrol}");
            if(boundary!=0 || shared!=1 || counterBoss!=1 || counterPatrol!=1)
                throw new InvalidOperationException("Unexpected flight counter dispatch");
        }
        finally
        {
            stateObject.State=oldState;
            damage.SetValue(player,oldDamage);
            cooldown.SetValue(player,oldCooldown);
            battle.CurDamageTag=tag;
            foreach(var fixture in contactFixtures) timers.Remove(fixture.GetInstanceID());
            harmony.UnpatchSelf();
        }
        done=true;
        Send(Control.Done);
    }
}
#endif
