using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

internal static class EquipmentTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetCommandLineArgs().Contains("--thoifnet-equipmenttest");
    internal static readonly int StartRound=Enabled?int.Parse(Environment.GetEnvironmentVariable("THOIFNET_TEST_EQUIPMENT_START")??"0"):0;
    internal static readonly float[] Damage=new float[2];
    internal static int Rounds=>EquipmentCatalog.Spells.Length+2;
    internal static LoadoutSelection Choice(int round,int player)
    {
        if(round==EquipmentCatalog.Spells.Length+1) return player==0?new LoadoutSelection(102,1,-1):new LoadoutSelection(103,-1,5);
        if(round==EquipmentCatalog.Spells.Length) return player==0?new LoadoutSelection(118,4,14):new LoadoutSelection(118,14,4);
        var card=EquipmentCatalog.Spells[round];
        var weapon=card.strength>=3?-1:EquipmentCatalog.Weapons[(round+player)%EquipmentCatalog.Weapons.Length].id;
        return player==0?new LoadoutSelection(weapon,card.id,-1):new LoadoutSelection(weapon,-1,card.id);
    }
    private static readonly Dictionary<int,EnumAttackType> expected=new Dictionary<int,EnumAttackType> {
        {-1,EnumAttackType.Default},{102,EnumAttackType.A1},{103,EnumAttackType.A4},{104,EnumAttackType.A5},{118,EnumAttackType.A3},{119,EnumAttackType.A7},{142,EnumAttackType.A16},{171,EnumAttackType.A17}
    };
    private static void Check(bool value,string message)
    {
        if(!value) throw new InvalidOperationException("EQUIPMENTTEST failed: "+message);
        Plugin.Log.LogInfo("EQUIPMENTTEST PASS "+message);
    }
    private static IEnumerator Ready(NetworkSession session)
    {
        var until=Time.realtimeSinceStartup+50;
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors.All(a=>a.Ready || a.Id==1) || Boss.Instance==null || !Boss.Instance.InCombat || Boss.Instance.Nexting)
        {if(Time.realtimeSinceStartup>until) throw new TimeoutException("Equipment round did not become ready");yield return null;}
        yield return new WaitForSecondsRealtime(.5f);
    }
    private static readonly HashSet<CoopActor> grenadeFixture=new HashSet<CoopActor>();
    internal static void Grenade(Bullet bullet)
    {
        if(!Enabled || ActorContexts.Current==null || ActorContexts.Current.Player.PlayerShoot.CurLevel!=EnumAttackType.A16 || !grenadeFixture.Add(ActorContexts.Current)) return;
        Plugin.Instance.StartCoroutine(GrenadeCollision(bullet));
    }
    private static IEnumerator GrenadeCollision(Bullet bullet)
    {
        yield return null;
        var core=Boss.Instance.GetComponentsInChildren<Collider2D>().First(c=>c.CompareTag("BossCore"));
        Plugin.Log.LogInfo("EQUIPMENTTEST grenade fixture "+JsonConvert.SerializeObject(new {bullet.name,Owner=ActorContexts.Resolve(bullet)?.Id,bullet.isDestoryed,Sub=bullet.bulletPropertySubData.SubObjAsset!=null?bullet.bulletPropertySubData.SubObjAsset.name:"",bullet.bulletPropertySubData.AutoDesCreateChild,Tags=bullet.bulletPropertySubData.Tags,Comps=bullet.compDict.Keys.Select(t=>t.Name).ToArray()}));
        bullet.transform.position=core.bounds.center;
        bullet.OnHit(core.bounds.center,core.tag);
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        var results=new List<object>();
        var shoot=(Action<PlayerShoot,float>)Delegate.CreateDelegate(typeof(Action<PlayerShoot,float>),AccessTools.Method(typeof(PlayerShoot),"ReallyShoot",new[]{typeof(float)}));
        var release=AccessTools.Method(typeof(PlayerNormal),"ReleaseSkill",new[]{typeof(int),typeof(bool)});
        for(var round=StartRound;round<Rounds;round++)
        {
            if(round>StartRound)
            {
                session.InBattle=false;session.Lobby.SetLocal(Choice(round,0));session.Lobby.ToggleReady();
                var until=Time.realtimeSinceStartup+20;
                while(!session.Lobby.BothReady) {if(Time.realtimeSinceStartup>until) throw new TimeoutException("Equipment readiness handshake timed out");yield return null;}
                session.Begin();
            }
            yield return Ready(session);
            var actors=ActorContexts.Actors.ToArray();Array.Clear(Damage,0,2);
            for(var i=0;i<2;i++)
                using(actors[i].Enter())
                {
                    var selection=Choice(round,i);var actor=actors[i];actor.Player.InvincibleTime=99999;actor.Player.CurLevel=actor.Player.MaxLevel;actor.Player.CurHP=round<EquipmentCatalog.Spells.Length && EquipmentCatalog.Spells[round].id==6?3:actor.Player.MaxHP;
                    Check(actor.Data.Q==selection.Q && actor.Data.E==selection.E,"round "+round+" P"+(i+1)+" card selection");
                    Check(actor.Player.PlayerShoot.CurLevel==expected[selection.Weapon],"round "+round+" P"+(i+1)+" weapon "+selection.Weapon);
                }
            var stop=Time.realtimeSinceStartup+1.5f;
            while(Time.realtimeSinceStartup<stop)
            {
                foreach(var actor in actors)
                    using(actor.Enter())
                    {
                        var direction=(Vector2)(Boss.Instance.transform.position-actor.Player.transform.position);
                        GameInput.Apply(new GameInput {Shoot=1,MouseAim=true,MouseWorld=Boss.Instance.transform.position});
                    actor.Player.PlayerShoot.m_ShootAngle=(Vector2.SignedAngle(Vector2.right,direction)+360)%360;
                    shoot(actor.Player.PlayerShoot,actor.Player.PlayerShoot.m_ShootAngle);
                    }
                yield return new WaitForSecondsRealtime(.15f);
            }
            foreach(var actor in actors) using(actor.Enter()) GameInput.Apply(new GameInput {MouseAim=true,MouseWorld=Boss.Instance.transform.position});
            var core=Boss.Instance.GetComponentsInChildren<Collider2D>().First(c=>c.CompareTag("BossCore"));
            for(var i=0;i<2;i++)
            {
                var actor=actors[i];
                if(Damage[i]>0) {Check(true,"P"+(i+1)+" native weapon hit damage belongs to its owner");continue;}
                var previous=Damage[i];
                var hp=Boss.Instance.CurHP;
                AccessTools.Field(typeof(Boss),"m_HitCD").SetValue(Boss.Instance,0f);
                PlayerJG? beam=null;
                if(Choice(round,i).Weapon==103)
                {
                    var emitter=((List<List<Emitter>>)AccessTools.Field(typeof(PlayerShoot),"LevelEmitter").GetValue(actor.Player.PlayerShoot))[actor.Player.CurLevel].OfType<PlayerLaserEmitter>().First();
                    var laser=(GameObject)AccessTools.Field(typeof(PlayerLaserEmitter),"Laser").GetValue(emitter);
                    beam=laser.GetComponentInChildren<PlayerJG>(true);
                }
                if(Choice(round,i).Weapon==103 && beam!=null)
                {
                    using(actor.Enter()) {
                        var parent=beam.transform.parent;var local=beam.transform.localPosition;var scale=beam.transform.localScale;var rotation=beam.transform.localRotation;var active=beam.gameObject.activeSelf;
                        beam.transform.SetParent(null,false);beam.transform.localScale=Vector3.one;beam.gameObject.SetActive(true);
                        beam.transform.position=new Vector3(core.bounds.min.x-1,core.bounds.center.y,0);actor.Player.PlayerShoot.m_ShootAngle=0;Physics2D.SyncTransforms();beam.OnTriggerStay2D(core);
                        Plugin.Log.LogInfo("EQUIPMENTTEST laser collision "+JsonConvert.SerializeObject(new {beam.name,beam.伤害,beam.DamageType,beam.Big,HitPrefab=beam.HitEffectPrefab!=null?beam.HitEffectPrefab.name:"",BossHp=Boss.Instance.CurHP,Boss.Instance.Invincible,CoreLayer=core.gameObject.layer,Hits=Physics2D.RaycastAll(beam.transform.position,Vector2.right,40,-16385).Select(h=>h.collider.tag+":"+h.collider.name).ToArray(),Position=beam.transform.position.ToString(),BossPosition=core.bounds.center.ToString(),Owner=ActorContexts.Resolve(beam)?.Id,Damage=Damage[i],previous}));
                        beam.transform.SetParent(parent,false);beam.transform.localPosition=local;beam.transform.localRotation=rotation;beam.transform.localScale=scale;beam.gameObject.SetActive(active);
                    }
                }
                else
                {
                    Bullet? projectile=null;var spawnUntil=Time.realtimeSinceStartup+5;
                    while(projectile==null && Damage[i]<=previous && Time.realtimeSinceStartup<spawnUntil)
                    {
                        projectile=UnityEngine.Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None).FirstOrDefault(b=>!b.isFromEnemy && !b.isDestoryed && ProjectileOwners.Owners.TryGetValue(b.GetInstanceID(),out var owner) && owner==actor);
                        if(projectile==null) yield return new WaitForSecondsRealtime(.05f);
                    }
                    if(Damage[i]>previous) {Check(true,"P"+(i+1)+" native weapon delayed hit belongs to its owner");continue;}
                    if(projectile==null) throw new InvalidOperationException("No native projectile for weapon "+Choice(round,i).Weapon+" owned="+JsonConvert.SerializeObject(UnityEngine.Object.FindObjectsByType<Bullet>(FindObjectsInactive.Include,FindObjectsSortMode.None).Where(b=>ProjectileOwners.Owners.TryGetValue(b.GetInstanceID(),out var owner) && owner==actor).Select(b=>new{b.name,b.BulletType,b.Damage,b.isDestoryed,b.gameObject.activeInHierarchy,Components=b.GetComponents<Component>().Select(c=>c.GetType().Name).ToArray()})));
                    projectile.transform.position=core.bounds.center;
                    AccessTools.Method(typeof(Bullet),"OnTriggerEnter2D").Invoke(projectile,new object[]{core});
                }
                var hitUntil=Time.realtimeSinceStartup+3;
                while(Damage[i]<=previous && Time.realtimeSinceStartup<hitUntil) yield return null;
                Check(Damage[i]>previous,"P"+(i+1)+" native weapon collision damage belongs to its owner");
                Boss.Instance.CurHP=hp;
            }
            yield return Ready(session);
            var usage=new int[2];
            for(var i=0;i<2;i++) using(actors[i].Enter()) usage[i]=i==0?PlayerNormal.Q:PlayerNormal.E;
            for(var i=0;i<2;i++)
                using(actors[i].Enter())
                {
                    var slot=i==0?0:1;
                    Check(actors[i].Player.PlayerNormal.SkillReady(slot),"round "+round+" P"+(i+1)+" skill ready");
                    release.Invoke(actors[i].Player.PlayerNormal,new object[]{slot,false});
                }
            yield return new WaitForSecondsRealtime(2);
            for(var i=0;i<2;i++)
                using(actors[i].Enter())
                {
                    var count=i==0?PlayerNormal.Q:PlayerNormal.E;
                    Check(count==usage[i]+1,"round "+round+" P"+(i+1)+" skill accepted once");
                    if(round<EquipmentCatalog.Spells.Length && EquipmentCatalog.Spells[round].id==13)
                    {
                        var normal=actors[i].Player.PlayerNormal;
                        Check(EquipmentCatalog.Spells.Any(r=>r.id==normal.Row.id),"dream diary selects a base-game card");
                        normal.MRJ=0;normal.FukaCdQ=-1;normal.FukaCdE=-1;actors[i].Player.CurLevel=actors[i].Player.MaxLevel;
                        release.Invoke(normal,new object[]{i==0?0:1,false});
                    }
                }
            var cardId=round<EquipmentCatalog.Spells.Length?EquipmentCatalog.Spells[round].id:round==EquipmentCatalog.Spells.Length?4:-1;
            if(cardId==5 || round==EquipmentCatalog.Spells.Length+1) Check(Player.Instance.EnemyBulletSpeedRate<1,"P2 world slow reaches enemy simulation");
            if(cardId==9) Check(Player.Instance.JiaoXie>0,"absolute zero reaches enemy simulation");
            if(cardId==4)
            {
                using(actors[0].Enter()) Check(BEIceShield.IsQ && !BEIceShield.IsE,"P1 shield slot is isolated");
                using(actors[1].Enter()) Check(BEIceShield.IsE && !BEIceShield.IsQ,"P2 shield slot is isolated");
                using(actors[0].Enter()) EventMgr.ExecuteEvent(EventName.DesShield,new object[]{ShieldType.SpellCardShield});
                using(actors[0].Enter()) Check(!BEIceShield.IsQ && actors[0].Player.PlayerNormal.FukaCdQ>0,"P1 shield removal starts only Q cooldown");
                using(actors[1].Enter()) Check(BEIceShield.IsE && actors[1].Player.PlayerNormal.FukaCdE>1000,"P1 shield removal leaves P2 shield active");
            }
            if(cardId==13)
            {
                yield return new WaitForSecondsRealtime(2);
                for(var i=0;i<2;i++) using(actors[i].Enter()) Check((i==0?PlayerNormal.Q:PlayerNormal.E)==usage[i]+2,"dream diary executes the selected card on its own actor");
            }
            yield return new WaitForSecondsRealtime(cardId==6?17:5);
            if(cardId==6)
                foreach(var actor in actors) using(actor.Enter()) Check(actor.Player.CurHP>3,"healing timer updates its owner");

            yield return new WaitForEndOfFrame();
            IntegrationTest.Presentation(session);Diagnostics.Capture("equipment-"+(round+1)+".json");
            if(round==0 || round==3 || round==6 || round==9 || round==Rounds-1) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"equipment-"+(round+1)+".png"));
            var row=new {Round=round+1,Epoch=session.Epoch,P1=new{Choice(round,0).Weapon,Choice(round,0).Q,Choice(round,0).E},P2=new{Choice(round,1).Weapon,Choice(round,1).Q,Choice(round,1).E},Entities=session.World.EntityCount,OwnerP1=ProjectileOwners.Owners.Count(p=>p.Value==actors[0]),OwnerP2=ProjectileOwners.Owners.Count(p=>p.Value==actors[1]),DamageP1=Damage[0],DamageP2=Damage[1],Music=BattleMusic.Report};
            results.Add(row);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"equipment-validation.json"),JsonConvert.SerializeObject(results,Formatting.Indented));
            CoopSession.Complete(false);
            yield return new WaitForSecondsRealtime(.4f);
        }
        Plugin.Log.LogInfo("EQUIPMENTTEST COMPLETE rounds="+Rounds);
    }
}

[HarmonyPatch]
internal static class EquipmentDamageTrace
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Boss),nameof(Boss.Hit));
        yield return AccessTools.Method(typeof(BossHeart),"OnTriggerStay2D");
    }
    private static void Prefix(out float __state)=>__state=Boss.Instance.CurHP;
    private static void Postfix(float __state)
    {
        if(!EquipmentTest.Enabled || !CoopSession.Active || !CoopSession.Host) return;
        var damage=__state-Boss.Instance.CurHP;if(damage<=0) return;
        var actor=ActorContexts.Current;
        if(actor==null) throw new InvalidOperationException("Equipment damage has no actor context");
        EquipmentTest.Damage[actor.Id-1]+=damage;
    }
}
#endif
