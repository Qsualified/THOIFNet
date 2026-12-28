#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal void RecordRelease()=>stage!.releases++;
    internal bool IceSource(Transform source)
    {
        if(stage!.remoteSpawn) return true;
        stage.emitter=source.GetComponent<PlayerEmitter>();
        return false;
    }
    internal Action<Bullet> CaptureIce(EnumBullet type,Action<Bullet> create)=>stage!.CaptureIce(type,create);
    internal void BeginIceContact(Bullet bullet,Collider2D collider)=>stage!.BeginIceContact(bullet,collider);
    internal void EndIceContact()=>stage!.EndIceContact();

    // Boss.Hit grants both effects inside the native damage branch. Only P2's effects
    // leave the host. Stage.Exit and P1's normal setters stay on the native path.
    internal static void HitExperience(Player player,float value)
    {
        if(NetworkSession.Instance?.Pilot?.stage?.contactOwner!=2) player.CurExp=value;
    }
    internal static void HitMood(Player player,float exp,bool spell)
    {
        if(NetworkSession.Instance?.Pilot?.stage is {contactOwner:2} stage)
        {
            if(spell) throw new InvalidOperationException("Unexpected spell reward");
            stage.credit=exp;
        }
        else player.增加氛围(exp,spell);
    }

    private sealed partial class StageRun
    {
        internal int releases,contactOwner;
        internal float credit;
        internal PlayerEmitter emitter=null!;
        internal bool remoteSpawn;
        private Collider2D core=null!;
        private Vector2 aimPoint;
        private readonly Dictionary<Bullet,(int owner,int id,uint life,int shooterLife)> ice=new();
        private sealed class IceView
        {
            internal GameObject Root=null!;
            internal Renderer[] Renderers=null!;
            internal ProjectileEffects Effects;
            internal Vector3 Delta;
            internal int Frame;
            internal bool Seen;
            internal EnumBullet Type;
        }

        private readonly Dictionary<EnumBullet,UnityEngine.Pool.ObjectPool<IceView>> viewPools=new();
        private readonly Dictionary<int,IceView> views=new();
        private int shown,sameFrame,viewEnds;

        internal void PrepareIce(EnumBullet type,GameObject template)
        {
            viewPools.Add(type,new UnityEngine.Pool.ObjectPool<IceView>(()=>
            {
                var root=UnityEngine.Object.Instantiate(template,template.transform.parent);
                root.SetActive(false);
                root.transform.SetParent(null,false);
                foreach(var child in root.GetComponentsInChildren<Transform>(true))
                    if(child.name=="REDice") child.gameObject.SetActive(false);
                if(root.GetComponentInChildren<Bullet>(true) || root.GetComponentInChildren<Collider2D>(true) ||
                    root.GetComponentInChildren<Rigidbody2D>(true)) throw new InvalidOperationException("Interactive ice view");
                return new IceView {Root=root,Type=type,Renderers=root.GetComponentsInChildren<Renderer>(true),
                    Effects=new ProjectileEffects(root)};
            },actionOnRelease:v=>v.Effects.Release(v.Root),actionOnDestroy:v=>UnityEngine.Object.Destroy(v.Root)));
            var warm=viewPools[type].Get();
            viewPools[type].Release(warm);
        }

        private void ShowIce(int id,Bullet bullet)
        {
            var view=viewPools[bullet.BulletType].Get();
            var t=bullet.transform;
            view.Root.transform.SetPositionAndRotation(t.position,t.rotation);
            view.Root.transform.localScale=t.lossyScale;
            view.Delta=t.up*(bullet.Velocity*pilot.actor.Player.PlayerBulletSpeedRate*Time.fixedDeltaTime);
            view.Frame=Time.frameCount;
            view.Seen=false;
            views.Add(id,view);
            view.Effects.Activate(view.Root);
        }

        private void MoveIce()
        {
            foreach(var view in views.Values) view.Root.transform.position+=view.Delta;
        }

        private void ObserveIce()
        {
            foreach(var view in views.Values)
            {
                if(view.Seen) continue;
                foreach(var renderer in view.Renderers)
                {
                    if(!renderer.enabled || !renderer.isVisible || !renderer.gameObject.activeInHierarchy ||
                        renderer is TrailRenderer) continue;
                    view.Seen=true;
                    shown++;
                    if(Time.frameCount==view.Frame) sameFrame++;
                    break;
                }
            }
        }

        internal void EndView(int id)
        {
            if(!views.Remove(id,out var view))
            {
                if(pilot.DemoPlay) return;
                throw new InvalidDataException("Unknown ice end "+id);
            }
            viewEnds++;
            viewPools[view.Type].Release(view);
        }

        private void DisposeIce()
        {
            foreach(var v in views.Values) viewPools[v.Type].Release(v);
            views.Clear();
            foreach(var pool in viewPools.Values) pool.Dispose();
        }

        private readonly HashSet<int> credited=new();
        private int presses,localIce,guestIce,iceEnded,contactId,pressStep;
        private int endEvents;
        private float endHP;
        internal float endTime;

        private void RecordOutputEnd()
        {
            endEvents++;
            endHP=Boss.Instance.CurHP;
            endTime=Boss.Instance.CurrentDurationTime;
            if(pilot.GuestDeadline && !pilot.Play || pilot.OutputTerminal && epoch>=3) return;
            if(pilot.BreakPilot)
            {
                if(!Boss.Instance.JiPoStage || endHP!=0 || endTime<=0 || (pilot.OutputRace?contactOwner==0:contactOwner!=epoch) || endEvents!=1)
                    throw new InvalidOperationException($"Invalid break owner={contactOwner} HP={endHP} time={endTime}");
                finisher=contactOwner;
                pilot.Send(Control.Broken,w=>{w.Put(finisher);w.Put(endTime);});
                if(pilot.OutputLife) ProbeTerminal();
            }
        }
        private bool held;
        private float hpBefore,expBefore,receivedExp;
        private readonly int[] hits=new int[2];
        private readonly float[] damage=new float[2],experience=new float[2];
        private readonly List<int> hitSteps=new();
        private int initialLevel,levelBefore;
        private static readonly Action<BulletEmitter,EmitterBulletData,int,Action<Bullet>> spawnRegular=
            AccessTools.MethodDelegate<Action<BulletEmitter,EmitterBulletData,int,Action<Bullet>>>(
                AccessTools.Method(typeof(BulletEmitter),"SpawnRegularBullet"));

        private Queue<byte[]>? openingIce;

        internal void OpenDemoFire()
        {
            initialLevel=pilot.actor.Player.CurLevel;
            Player.CanShoot=Player.CanLevelShoot=true;
            // Network polling precedes Tick. A peer can reach the shared start one frame earlier.
            if(openingIce==null) return;
            while(openingIce.Count>0) ReceiveIce(new NetDataReader(openingIce.Dequeue()));
            openingIce=null;
        }

        private void BeginOutput()
        {
            var p=pilot.actor.Player;
            if(!pilot.DemoPlay) initialLevel=p.CurLevel;
            if(!pilot.DemoPlay && (initialLevel!=1 || !DefaultFireRules.Equipped(p) || p.AutoShoot || p.CurExp!=0 || p.ExpRate!=1))
                throw new InvalidOperationException($"Unsupported pilot loadout {p.CurLevel}/{p.CurExp}/{p.ExpRate} auto={p.AutoShoot}");
            if(room.Host)
            {
                var boss=Boss.Instance;
                float expectedHp=130f*room.BossHp/10f;
                if(boss.Stages.Count!=1 || boss.CurrentStageIndex!=0 || boss.MaxHP!=expectedHp ||
                    !pilot.DemoPlay && (boss.CurHP!=expectedHp || boss.Invincible))
                    throw new InvalidOperationException($"Unexpected opening HP {boss.CurHP}/{boss.MaxHP}, invincible={boss.Invincible}");
                core=boss.GetComponentsInChildren<Collider2D>(pilot.DemoPlay).First(c=>c.CompareTag("BossCore"));
            }
            Plugin.Log.LogInfo($"OUTPUT ready level={initialLevel} rate={p.DamageRate} shoot={Player.CanShoot}/{Player.CanLevelShoot}");
            Player.CanShoot=Player.CanLevelShoot=true;
        }

        private const int Releases=12;
        private int nextPress,seedLevel,levelShots,levelStep,peerLevelShots,simultaneous;
        private float seeded;
        private readonly Dictionary<int,int> hitOwners=new();

        private void FireInput()
        {
            if(pilot.BreakPilot)
            {
                FireBreak();
                return;
            }
            if(held && releases>=(presses<4?presses:Releases))
            {
                GameInput.Apply(new GameInput {MouseAim=true});
                held=false;
                nextPress=0;
            }
            if(!held)
            {
                if(presses>=4 || batches<(presses==0?(room.Host?3:15):presses==1?30:presses==2?50:70)) return;
                // The host is closer to the core. Stagger only the test input, never physics.
                if(nextPress==0) nextPress=Step+(room.Host && presses>0?(presses==2?3:2):0);
                if(Step<nextPress) return;
                var player=pilot.actor.Player;
                if(presses==3)
                {
                    if(localIce!=6 || (room.Host?hits[0]:credited.Count)!=6 || !Mathf.Approximately(player.CurExp,1.2f))
                        throw new InvalidOperationException("Missing opening pair");
                    seedLevel=player.CurLevel;
                    var target=Player.NeedExp[seedLevel]-.5f;
                    seeded=target-player.CurExp;
                    player.CurExp=target;
                }
                held=true;
                presses++;
                pressStep=Step;
                Plugin.Log.LogInfo($"OUTPUT press {presses} step={Step} level={player.CurLevel} xp={player.CurExp}");
            }
            if(Step-pressStep>(presses==4?220:35))
                throw new TimeoutException($"Stalled P{pilot.actor.Id} press={presses} releases={releases}");
            GameInput.Apply(new GameInput {MouseAim=true,MouseWorld=aimPoint,Shoot=1});
        }

        private List<Emitter> Emitters(int level)=>
            pilot.actor.Player.PlayerShoot.LevelEmitterGroupDic[EnumAttackType.Default].Emitters[level];

        internal Action<Bullet> CaptureIce(EnumBullet type,Action<Bullet> create)
        {
            int frame=Time.frameCount;
            bool remote=remoteSpawn;
            return bullet=>
            {
                if(frame!=Time.frameCount || epoch!=room.Epoch || !pilot.Open || closed || remote!=remoteSpawn)
                {
                    if(pilot.DemoPlay) { if(bullet) AssetUtil.Recycle(bullet); return; }
                    throw new InvalidOperationException("Deferred ice spawn outside pilot window");
                }
                create(bullet);
                if(!bullet || bullet.isFromEnemy || bullet.BulletType!=type || bullet.Damage<=0 || bullet.Exp<=0)
                    throw new InvalidOperationException($"Unexpected ice {type} {bullet}");
                int id=remote?++guestIce:++localIce;
                var t=bullet.transform;
                int level=pilot.actor.Player.CurLevel;
                int slot=remote?-1:Emitters(level).IndexOf(emitter);
                if(!remote && slot<0) throw new InvalidOperationException("Unexpected native emitter "+emitter);
                if(!remote && level>initialLevel) levelShots++;
                if(!remote && pilot.MovingPlay)
                {
                    highestLevel=Math.Max(highestLevel,level);
                    if(Mathf.Abs(Player.Rigidbody2D.linearVelocity.x)>1) movingShots++;
                    if(Player.IsAir) airShots++;
                }
                if(!pilot.BreakPilot || id<=3) Plugin.Log.LogInfo($"OUTPUT ice P{(remote?2:pilot.actor.Id)} #{id} {type} step={Step} level={level} slot={slot} damage={bullet.Damage} exp={bullet.Exp}");
                if(room.Host)
                {
                    ice.Add(bullet,(remote?2:1,id,bullet.LifecycleVersion,remote?PeerLife:Life));
                    if(pilot.BreakPilot && !pilot.OutputRace && id<=3)
                    {
                        if(type!=EnumBullet.A75 || bullet.Damage!=1 || bullet.Exp!=1)
                            throw new InvalidOperationException("Incorrect A75 baseline");
                        bornAt[remote?1:0,id-1]=Time.time;
                    }
                    return;
                }
                ShowIce(id,bullet);
                pilot.Send(Control.IceShot,w=>{
                    if(pilot.OutputLife) w.Put(Life);
                    w.Put(id);w.Put(level);w.Put(slot);w.Put((int)type);w.Put(t.position.x);w.Put(t.position.y);w.Put(Mathf.Repeat(t.eulerAngles.z,360f));
                    w.Put(bullet.Damage);w.Put(bullet.Exp);w.Put(bullet.Velocity);w.Put(pilot.actor.Player.DamageRate);
                });
                AssetUtil.Recycle(bullet);
            };
        }

        internal void ReceiveIce(NetDataReader r)
        {
            Protocol.Require(r,pilot.OutputLife?48:44);
            if(pilot.DemoPlay && closed)
            {
                r.SkipBytes(r.AvailableBytes);
                return;
            }
            if(pilot.DemoPlay && !pilot.Open)
            {
                (openingIce??=new Queue<byte[]>()).Enqueue(r.GetRemainingBytes());
                return;
            }
            if(pilot.OutputLife)
            {
                int life=r.GetInt();
                if(life<PeerLife) {r.SkipBytes(r.AvailableBytes);return;}
                if(life!=PeerLife || PeerDown)
                {
                    if(pilot.DemoPlay) {r.SkipBytes(r.AvailableBytes);return;}
                    throw new InvalidDataException("Unexpected shooter life");
                }
            }
            int id=r.GetInt(),level=r.GetInt(),slot=r.GetInt();
            var type=(EnumBullet)r.GetInt();
            var pos=new Vector2(Protocol.Float(r),Protocol.Float(r));
            float angle=Protocol.Float(r),power=Protocol.Float(r),xp=Protocol.Float(r),speed=Protocol.Float(r),rate=Protocol.Float(r);
            if(id<=guestIce) return;
            if(closed || id!=guestIce+1 || level<(pilot.DemoPlay?1:initialLevel) || level>(pilot.MovingPlay?pilot.actor.Player.MaxLevel:initialLevel+1) ||
                (pilot.DemoPlay?rate<=0:rate!=pilot.actor.Player.DamageRate) ||
                Vector2.Distance(pos,pilot.PeerAnchor)>(pilot.DemoPlay?20:4) || angle<0 || angle>360)
                throw new InvalidDataException($"Invalid guest ice {id}/{guestIce+1} level={level} angle={angle} at {pos} peer={pilot.PeerAnchor} rate={rate}/{pilot.actor.Player.DamageRate} emitter={emitter}");
            var group=Emitters(level);
            if((uint)slot>=group.Count || group[slot] is not PlayerEmitter source)
                throw new InvalidDataException("Invalid guest emitter");
            if(level>initialLevel) peerLevelShots++;
            var data=source.emitterBulletData;
            if(!pilot.Play && pilot.OutputRace) data=RaceData();
            else if(!pilot.OutputRace && pilot.BreakPilot && id<=3) data=ProbeData(id);
            if(data.bulletIdList.Count!=1 || data.bulletIdList[0]!=type) throw new InvalidDataException("Mismatched default emitter");
            if(!pilot.Play && pilot.OutputRace && epoch==1 && downFirst) SpawnRacer(pos,angle);
            remoteSpawn=true;
            try
            {
                spawnRegular(source,data,0,bullet=>{
                    bullet.transform.SetPositionAndRotation(pos,Quaternion.Euler(0,0,angle));
                    bullet.ClearToil();
                    bullet.InitFinish(source.transform);
                    if(!pilot.DemoPlay && (bullet.Damage!=power || bullet.Exp!=xp || bullet.Velocity!=speed))
                        throw new InvalidDataException("Mismatched native ice attributes");
                });
            }
            finally {remoteSpawn=false;}
            if(guestIce!=id) throw new InvalidOperationException("Guest ice not created synchronously");
            if(!pilot.Play && pilot.OutputRace && epoch==1 && !downFirst) SpawnRacer(pos,angle);
        }

        internal void BeginIceContact(Bullet bullet,Collider2D collider)
        {
            if(!collider.CompareTag("BossCore")) return;
            if(pilot.DemoPlay && !Boss.Instance) return;
            if(!ice.TryGetValue(bullet,out var shot) || !bullet.IsCurrentLifetime(shot.life) || contactOwner!=0)
                throw new InvalidOperationException("Unbound ice contact");
            // OnHit can recycle the bullet before Boss.Hit reads its damage.
            contactId=shot.id;
            contactLife=shot.shooterLife;
            if(!pilot.Play && pilot.OutputRace && !pilot.OutputTerminal) RecordCandidate(shot.owner);
            contactOwner=shot.owner;
            hpBefore=Boss.Instance.CurHP;
            if(pilot.BreakPilot && !pilot.OutputRace && contactId<=3)
            {
                probeAge=Time.time-bornAt[contactOwner-1,contactId-1];
                probeDamage=bullet.Damage;
                probeExp=bullet.Exp;
            }
            levelBefore=pilot.actor.Player.CurLevel;
            expBefore=pilot.actor.Player.CurExp;
            credit=0;
        }

        internal void EndIceContact()
        {
            if(contactOwner==0) return;
            int owner=contactOwner;
            contactOwner=0;
            if(pilot.DemoPlay && !Boss.Instance) return;
            float loss=hpBefore-Boss.Instance.CurHP;
            // Native Boss.Hit may consume an intro shot without dealing damage or granting EXP.
            if(pilot.DemoPlay && loss<=0) return;
            var p=pilot.actor.Player;
            float gain=p.CurExp-expBefore;
            if(p.CurLevel>levelBefore && levelStep==0) levelStep=Step;
            for(int level=levelBefore;level<p.CurLevel;level++) gain+=Player.NeedExp[level];
            if(pilot.BreakPilot)
            {
                if(hpBefore==0)
                {
                    if(loss!=0 || gain!=0 || credit!=0) throw new InvalidOperationException("Post-break reward");
                    return;
                }
                if(!pilot.OutputRace && contactId<=3) CheckProbe(owner,loss,owner==1?gain:credit);
            }
            hitOwners.TryGetValue(Step,out int mask);
            int combined=mask | owner;
            if(combined==3 && mask!=3) simultaneous++;
            hitOwners[Step]=combined;
            if(loss<=0 || (owner==2 ? gain!=0 || credit<=0 : gain<=0))
                throw new InvalidOperationException($"Ice hit P{owner} loss={loss} hostExp={gain} credit={credit}");
            hits[owner-1]++;
            damage[owner-1]+=loss;
            experience[owner-1]+=owner==1?gain:credit;
            hitSteps.Add(Step);
            if(owner==2) pilot.Send(Control.IceHit,w=>{
                if(pilot.OutputLife) w.Put(contactLife);
                w.Put(contactId);w.Put(credit);
            });
            if(!pilot.BreakPilot || contactId<=3 || finisher!=0) Plugin.Log.LogInfo($"OUTPUT hit P{owner} #{contactId} step={Step} hp={Boss.Instance.CurHP} xp={gain}/{credit}");
        }

        internal void ReceiveCredit(NetDataReader r)
        {
            Protocol.Require(r,pilot.OutputLife?12:8);
            int shooterLife=pilot.OutputLife?r.GetInt():Life;
            int id=r.GetInt();
            float xp=Protocol.Float(r);
            if(pilot.DemoPlay && closed) return;
            if(closed || id<1 || id>localIce || xp<=0) throw new InvalidDataException("Invalid guest hit credit");
            if(shooterLife<1 || shooterLife>Life) throw new InvalidDataException("Invalid hit life");
            if(shooterLife<Life)
            {
                // The host already applied world damage. This personal effect belonged
                // to the previous life, even when its packet is the first delivery.
                oldCreditStep=Step;
                retiredCredit=xp;
                return;
            }
            if(!credited.Add(id)) return;
            if(pilot.OutputRace && !pilot.OutputLife && epoch==2) oldCreditStep=Step;
            receivedExp+=xp;
            pilot.actor.Player.CurExp+=xp;
            if(pilot.actor.Player.CurLevel>initialLevel && levelStep==0) levelStep=Step;
            pilot.actor.Player.增加氛围(xp);
        }

        private void RecordOutput(string name, object report, bool detailed = false)
        {
            var json = JsonConvert.SerializeObject(report);
            var file = name == "output" ? "output.json" : $"{name}-{epoch}.json";
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory, file), json);
            Plugin.Log.LogInfo(name.ToUpperInvariant() + (detailed ? " report " : " ") + json);
        }

        private void VerifyOutput()
        {
            var p=pilot.actor.Player;
            var handlers=AccessTools.FieldRefAccess<EventManager,Dictionary<EventId,Action<object[]>>>("_eventDict")(
                BaseSingleTon<EventManager>.Instance);
            handlers.TryGetValue(EventId.DesAllBullets,out var clear);
            int stale=clear?.GetInvocationList().Count(d=>BuffEventPatch.Inspect((Action<object[]>)d).Original.Target is Bullet b &&
                (!b || !b.isActiveAndEnabled))??0;
            if(pilot.Play) {VerifyPlay(stale);return;}
            if(pilot.GuestDeadline) {VerifyDeadline(stale);return;}
            if(pilot.OutputTerminal) {VerifyBoundary(stale);return;}
            if(pilot.OutputRace) {VerifyRace(stale);return;}
            if(pilot.BreakPilot)
            {
                VerifyBreak(stale);
                return;
            }
            var report=new {room.Host,stale,shown,sameFrame,viewEnds,activeViews=views.Count,simultaneous,seeded,levelShots,peerLevelShots,levelStep,room.World.IceRegistrations,presses,releases,localIce,guestIce,iceEnded,hits,hitSteps,damage,experience,credits=credited.Count,endEvents,endHP,endTime,
                receivedExp,awardExp,beforeReward,p.CurExp,p.CurLevel,remaining,CoopSession.Result};
            RecordOutput("output", report, detailed:true);
            if(stale!=0 || Player.AllStageNoHit!=1 || Player.AllStageNoKill!=1 || p.StageNoHit!=1 ||
                presses!=4 || releases!=Releases || localIce<=6 || levelShots==0 || levelStep==0 || held || beforeReward==null || awardExp!=5 ||
                !CoopSession.Finished || CoopSession.Result!=CoopText.Get("boss.win") ||
                p.CurLevel!=initialLevel+1 || Mathf.Abs(p.CurExp-(seeded+awardExp+(room.Host?experience[0]:receivedExp)-Player.NeedExp[initialLevel]))>.001f ||
                (room.Host ? peerLevelShots==0 || simultaneous==0 || iceEnded!=localIce+guestIce || ice.Count!=0 ||
                    hits[0]!=localIce || hits[1]!=guestIce || room.World.IceRegistrations!=localIce ||
                    endEvents!=1 || endTime!=0 || endHP<=0 || Mathf.Abs(130-endHP-damage.Sum())>.001f :
                    credited.Count!=localIce || sameFrame!=localIce || viewEnds!=localIce || views.Count!=0))
                throw new InvalidOperationException("Incomplete dual output or reward");
        }
    }
}
#endif
