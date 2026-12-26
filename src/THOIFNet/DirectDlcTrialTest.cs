#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DG.Tweening;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed class DirectDlcOwner : MonoBehaviour
{
    internal void Created(Bullet value)=>throw new InvalidOperationException("Destroyed owner callback ran");
}

internal sealed partial class MovementPilotTest
{
    private readonly bool directEnabled=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_DIRECT_DLC_TRIAL")=="1";
    private bool DirectDlcTrial=>ClownpiecePattern && directEnabled;
    private static MovementPilotTest? directProbe;
    private Harmony? directDlcHooks;
    private Coroutine? directRun;
    private DirectState direct=null!;
    private enum DirectAction : byte { Spawn=1, Pose, Retire }
    private static readonly EnumBullet[] directTypes={EnumBullet.A30035,EnumBullet.A6,EnumBullet.A75,EnumBullet.A30035};

    private sealed class DirectState
    {
        internal uint epoch;
        internal Exception? failure;
        internal Tool022? single;
        internal Tool060? chain;
        internal GameObject? dummy;
        internal readonly List<DirectShot> shots=new();
        internal int nullGuard,epochGuard,ownerGuard,peerBarrier,packet,active;
        internal Vector2 start;
        internal float travel;
        internal bool destroying,probingCompletion;
        internal int probeCompleteCalls;
    }

    private static void RequireDirect(bool ok,string label)
    {
        if(!ok) throw new InvalidOperationException("Direct/DLC trial: "+label);
    }

    private void PrepareDirectDlc()
    {
        direct=new DirectState {epoch=room.Epoch};
        if(!room.Host) return;
        directProbe=this;
        directDlcHooks=new Harmony("org.dongfang.thoifnet.direct-dlc-trial");
        directDlcHooks.Patch(AccessTools.Method(typeof(ReplicatedDirectBullet),"Spawn"),
            prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(DirectSpawn)));
        directDlcHooks.Patch(AccessTools.Method(typeof(WorldReplication),"BindDirectBullet"),
            postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(GuardDirectRegistration)));
        directDlcHooks.Patch(AccessTools.Method(typeof(Bullet),nameof(Bullet.OnHit),new[]{typeof(Vector3),typeof(string)}),
            prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(DirectHit)));
        directDlcHooks.Patch(AccessTools.Method(typeof(CoopSession),nameof(CoopSession.Complete),new[]{typeof(bool)}),
            prefix:new HarmonyMethod(typeof(MovementPilotTest),nameof(DirectComplete)));
    }

    private sealed class DirectShot
    {
        internal readonly MovementPilotTest pilot;
        internal readonly DirectState state;
        internal readonly int id;
        internal readonly EnumBullet type;
        internal readonly MonoBehaviour owner;
        internal readonly GameObject? follower;
        internal readonly Action<Bullet> native;
        internal Bullet? bullet;
        internal uint life;
        internal int hits,tweens;
        internal Vector2 start;
        internal bool parentBound;
        internal bool Live=>bullet!=null && bullet.IsCurrentLifetime(life);

        internal DirectShot(MovementPilotTest pilot,EnumBullet type,MonoBehaviour owner,GameObject? follower,Action<Bullet> native)
        {
            this.pilot=pilot;
            state=pilot.direct;
            id=state.shots.Count+1;
            this.type=type;
            this.owner=owner;
            this.follower=follower;
            this.native=native;
        }

        internal void Created(Bullet value)
        {
            if(!Valid(value,state.epoch,owner)) return;
            try
            {
                RequireDirect(ReferenceEquals(bullet,null),"duplicate callback");
                bullet=value;
                life=value.LifecycleVersion;
                var parent=value.transform.parent;
                int before=value.Tweens.Count;
                native(value);
                RequireDirect(Live && pilot.room.Epoch==state.epoch && pilot.room.InBattle,"invalid binding "+id);
                start=value.transform.position;
                if(id==1)
                {
                    tweens=value.Tweens.Count;
                    RequireDirect(value.transform.parent==parent && Mathf.Approximately(value.RecycleTime,2.5f) &&
                        tweens>before && start==(Vector2)owner.transform.position,"Tool022 trajectory setup");
                }
                else
                {
                    parentBound=follower!=null && value.transform.parent==follower.transform &&
                        value.transform.localPosition==Vector3.zero;
                    RequireDirect(parentBound,"Tool060 binding "+id);
                }
            }
            catch(Exception ex) { state.failure??=ex; }
        }

        internal bool Valid(Bullet value,uint epoch,MonoBehaviour source)
        {
            if(value==null) { state.nullGuard++; return false; }
            if(directProbe!=pilot || pilot.direct!=state || pilot.room.Epoch!=epoch || !pilot.room.InBattle)
            {
                state.epochGuard++;
                return false;
            }
            if(source==null || !source.isActiveAndEnabled || id>1 && (follower==null || !follower.activeInHierarchy))
            {
                state.ownerGuard++;
                return false;
            }
            return true;
        }

        internal Action<Bullet> Guard(Action<Bullet> callback,uint epoch)
        {
            var source=callback.Target is MonoBehaviour component?component:owner;
            return value=>{
                if(Valid(value,epoch,source)) callback(value);
            };
        }

        internal void Recycle()
        {
            if(Live) AssetUtil.RecycleBySwitch(bullet!,SettingMgr.UsePoolBullets);
        }
    }

    private static List<GameObject> DirectFollowers(Tool060 tool)=>
        (List<GameObject>)AccessTools.Field(typeof(Tool060),"items").GetValue(tool);

    private static void DirectSpawn(EnumBullet type,ref Action<Bullet> created,ref Func<bool>? canCreate)
    {
        if(directProbe is not {} pilot || created.Target==null) return;
        var d=pilot.direct;
        // The two native closures capture Tool022 itself and the individual Tool060 follower respectively.
        var target=created.Target;
        var fields=AccessTools.GetDeclaredFields(target.GetType());
        MonoBehaviour owner;
        GameObject? follower=null;
        if(d.single!=null && fields.Any(f=>f.FieldType==typeof(Tool022) && ReferenceEquals(f.GetValue(target),d.single)))
            owner=d.single;
        else if(d.chain!=null && fields.FirstOrDefault(f=>f.FieldType==typeof(GameObject))?.GetValue(target) is GameObject go &&
            DirectFollowers(d.chain).Contains(go))
        {
            owner=d.chain;
            follower=go;
        }
        else return;
        var shot=new DirectShot(pilot,type,owner,follower,created);
        d.shots.Add(shot);
        created=shot.Created;
        // Cancel a cold instantiate if teardown wins the race with the asset load.
        var original=canCreate;
        canCreate=()=>directProbe==pilot && pilot.direct==d && pilot.room.Epoch==d.epoch &&
            pilot.room.InBattle && owner!=null && owner.isActiveAndEnabled &&
            (owner is Tool022 || follower!=null && follower.activeInHierarchy) && (original?.Invoke()??true);
        if(shot.id>4 || type!=directTypes[shot.id-1] || (shot.id==1)!=(owner is Tool022) ||
            owner is Tool060 chain && DirectFollowers(chain).IndexOf(follower!)!=shot.id-2)
            d.failure??=new InvalidOperationException("Unexpected direct spawn "+shot.id+" "+type);
    }

    // BindDirectBullet registers after calling created. Guard the entire registration as well.
    private static void GuardDirectRegistration(Action<Bullet> created,ref Action<Bullet> __result)
    {
        if(created.Target is DirectShot shot) __result=shot.Guard(__result,shot.state.epoch);
    }

    private static void DirectHit(Bullet __instance)
    {
        if(directProbe?.direct is not {destroying:true} d) return;
        foreach(var shot in d.shots)
            if(shot.id>1 && shot.bullet==__instance && shot.Live) shot.hits++;
    }

    private void CheckDirectGuards(DirectShot shot)
    {
        var d=direct;
        int calls=0;
        void Unexpected(Bullet value)=>calls++;
        shot.Guard(Unexpected,d.epoch)(null!);
        shot.Guard(Unexpected,unchecked(d.epoch-1))(shot.bullet!);
        d.dummy=new GameObject("TrialCancelledOwner");
        var owner=d.dummy.AddComponent<DirectDlcOwner>();
        var cancelled=shot.Guard(owner.Created,d.epoch);
        Object.DestroyImmediate(d.dummy);
        cancelled(shot.bullet!);
        RequireDirect(calls==0 && d.shots.Count==1 && d.nullGuard==1 && d.epochGuard==1 && d.ownerGuard==1,
            "cancellation guards");
    }

    private void SendDirect(DirectShot shot,DirectAction action,Vector2 point)
    {
        Send(Control.DirectBullet,w=>{
            w.Put((byte)action);
            w.Put((byte)(shot.id==1?1:2));
            w.Put((byte)(shot.id-1));
            w.Put((byte)(shot.parentBound?1:0));
            w.Put(shot.id);
            w.Put((int)shot.type);
            w.Put(point.x);
            w.Put(point.y);
        });
    }

    private void ReceiveDirectDlc(Control kind,NetDataReader r)
    {
        var d=direct;
        if(kind==Control.DirectSync)
        {
            if(r.AvailableBytes!=1) throw new InvalidDataException("DirectSync size");
            byte barrier=r.GetByte();
            if(r.AvailableBytes!=0 || barrier!=d.peerBarrier+1 || barrier>5)
                throw new InvalidDataException("DirectSync sequence");
            d.peerBarrier=barrier;
            return;
        }
        if(room.Host || r.AvailableBytes!=20) throw new InvalidDataException("DirectBullet direction/size");
        var action=(DirectAction)r.GetByte();
        int source=r.GetByte(),role=r.GetByte(),flags=r.GetByte(),id=r.GetInt(),type=r.GetInt();
        var point=new Vector2(Protocol.Float(r),Protocol.Float(r));
        // One spawn/pose/retire, then three ordered spawns followed by their three retires.
        int expectedId=d.packet<3?1:d.packet<6?d.packet-1:d.packet-4;
        var expectedAction=d.packet switch {
            0 or 3 or 4 or 5=>DirectAction.Spawn, 1=>DirectAction.Pose, _=>DirectAction.Retire };
        if(r.AvailableBytes!=0 || d.packet>=9 || id!=expectedId || action!=expectedAction ||
            type!=(int)directTypes[id-1] || role!=id-1 || source!=(id==1?1:2) || flags!=(id==1?0:1) ||
            d.peerBarrier!=(d.packet<3?1:d.packet<6?2:3))
            throw new InvalidDataException("DirectBullet sequence/metadata "+d.packet);
        if(action==DirectAction.Spawn)
        {
            d.active++;
            if(id==1) d.start=point;
        }
        else if(action==DirectAction.Pose)
        {
            d.travel=Vector2.Distance(point,d.start);
            RequireDirect(d.travel>.5f && Vector2.Distance(point-d.start,new Vector2(1.5f,.5f))<.1f,"guest travel");
        }
        else d.active--;
        d.packet++;
    }

    private static bool DirectComplete(bool won)
    {
        if(directProbe?.direct is not {probingCompletion:true} d) return true;
        d.probeCompleteCalls++;
        if(!won) d.failure??=new InvalidOperationException("Unexpected loss probe");
        return false;
    }

    private void AuditDirectDlc()
    {
        var gm=BaseMonoSingleTon<GameManager>.Instance;
        var available=AccessTools.Method(typeof(HeroBaseRoute),"Available",new[]{typeof(bool),typeof(HeroDlc)})
            ?? throw new MissingMethodException("HeroBaseRoute.Available");
        int cases=0;
        foreach(var pack in new[]{HeroDlc.Koishi,HeroDlc.MokouKaguya,HeroDlc.Third})
        {
            RequireDirect(available.Invoke(null,new object[]{false,pack}) is false,"uninstalled "+pack);
            for(int mask=0;mask<8;mask++)
            {
                bool installed=(mask&1)!=0;
                var rules=(mask&2)!=0?HeroRules.Challenge|HeroRules.Dlc:HeroRules.Challenge;
                var shared=HeroDlc.Koishi|HeroDlc.MokouKaguya|HeroDlc.Third;
                if((mask&4)==0) shared&=~pack;
                bool allowed=installed && (rules&HeroRules.Dlc)!=0 && (shared&pack)!=0;
                RequireDirect(allowed==(mask==7),"DLC intersection "+pack+" "+mask);
                cases++;
            }
        }
        if(room.Host) ProbeDirectCompletion();
        string audit=room.Host?"mainComplete=1 secondaryIgnored=True sameNameAudit=ignored":
            "mainComplete=host-only secondaryIgnored=host-only sameNameAudit=host-only";
        Plugin.Log.LogInfo($"PILOT verify direct-dlc host={room.Host} machineDlc={gm.恋恋DLC}/{gm.妹红辉夜DLC}/{gm.未确定DLC} truthTableOk={cases}/24 {audit}");
    }

    private void ProbeDirectCompletion()
    {
        var d=direct;
        var previous=CoopSession.MainBoss;
        var main=Boss.Instance;
        RequireDirect(main!=null && main.name.Replace("(Clone)","").Trim()=="萃香A" &&
            EncounterCatalog.Level.bossId=="萃香A","Suika main boss");
        BossPerformance_Suika? perf=null;
        try
        {
            CoopSession.MainBoss=main;
            d.probingCompletion=true;
            d.dummy=new GameObject("哆来分身(Clone)");
            d.dummy.SetActive(false);
            var secondary=d.dummy.AddComponent<Boss>();
            secondary.Colliders=new List<Collider2D>();
            // BossPerformanceBase is abstract. Suika inherits its BattleAfter iterator.
            perf=d.dummy.AddComponent<BossPerformance_Suika>();
            perf.Instance=secondary;
            RequireDirect(Boss.Instance==main && secondary!=main,"dummy boss isolation");
            // Never advance the native pass-through iterator.
            RequireDirect(perf.BattleAfter()!=null && d.probeCompleteCalls==0,"secondary intercepted");
            var result=main!.Performance.BattleAfter();
            RequireDirect(d.probeCompleteCalls==1 && !result.MoveNext(),"main completion");
            RequireDirect(perf.BattleAfter()!=null && d.probeCompleteCalls==1,"secondary after main");
            d.dummy.name=main.name;
            RequireDirect(perf.BattleAfter()!=null && d.probeCompleteCalls==1,"same-name secondary intercepted");
        }
        finally
        {
            d.probingCompletion=false;
            CoopSession.MainBoss=previous;
            if(perf!=null) perf.Instance=null;
            if(d.dummy!=null) Object.DestroyImmediate(d.dummy);
        }
    }

    private void OpenDirectDlc()=>directRun=Plugin.Instance.StartCoroutine(GuardDirectDlc());

    private void TickDirectDlc()
    {
        RequireDirect(room.Connected && room.InBattle && room.Epoch==direct.epoch && !Plugin.Instance.LeavingRoom,"room changed");
        if(direct.failure!=null) throw new InvalidOperationException("Direct/DLC failed",direct.failure);
    }

    private IEnumerator GuardDirectDlc()
    {
        var stack=new Stack<IEnumerator>();
        stack.Push(RunDirectDlc());
        while(stack.Count>0)
        {
            try
            {
                TickDirectDlc();
                var current=stack.Peek();
                if(!current.MoveNext()) { stack.Pop(); continue; }
                if(current.Current is IEnumerator child) { stack.Push(child); continue; }
            }
            catch(Exception ex)
            {
                direct.failure??=ex;
                break;
            }
            yield return null;
        }
        directRun=null;
    }

    private static IEnumerator WaitDirectDlc(string label,Func<bool> ready,float timeout=5)
    {
        double deadline=Time.realtimeSinceStartupAsDouble+timeout;
        while(!ready())
        {
            if(Time.realtimeSinceStartupAsDouble>=deadline) throw new TimeoutException("Direct/DLC "+label);
            yield return null;
        }
    }

    private IEnumerator DirectBarrier(byte id)
    {
        if(room.Host) Send(Control.DirectSync,w=>w.Put(id));
        yield return WaitDirectDlc("barrier "+id,()=>direct.peerBarrier>=id,id==1?45:12);
        if(room.Host) yield break;
        int expected=id switch {1=>0,2=>3,3=>6,_=>9};
        RequireDirect(direct.packet==expected && direct.active==(id==3?3:0),"guest barrier "+id);
        Send(Control.DirectSync,w=>w.Put(id));
    }

    private IEnumerator DirectArena()
    {
        var p=actor.Player;
        UIMgr.Instance.SceneMask.gameObject.SetActive(true);
        EncounterArenaEntry.StartPractice();
        yield return WaitDirectDlc("Suika intro",()=>StageActive(0) && Player.CurrentState.State==State.Normal &&
            !p.禁止移动 && Player.PlayerCantOprate<=0 && p.CantOparate<=0,25);
        p.InvincibleTime=99;
        var boss=Boss.Instance;
        boss.Stages[boss.CurrentStageIndex].StopAllCoroutines();
        boss.Performance.Close(true);
        EventMgr.ExecuteEvent(EventName.DesAllEnemyBullets);
        var d=direct;
        int warmed=0;
        foreach(var type in directTypes.Distinct())
        {
            AssetUtil.SpawnBulletSync(type,b=>{
                if(b==null) { d.failure??=new InvalidOperationException("Cold spawn "+type); return; }
                AssetUtil.RecycleBySwitch(b,SettingMgr.UsePoolBullets);
                warmed++;
            },canCreate:()=>directProbe==this && direct==d && room.Epoch==d.epoch && room.InBattle);
        }
        yield return WaitDirectDlc("prewarm",()=>warmed==3);
    }

    private IEnumerator RunDirectSingle(Vector3 position)
    {
        var d=direct;
        var root=new GameObject("TrialTool022");
        root.SetActive(false);
        root.transform.position=position;
        var tool=d.single=root.AddComponent<Tool022>();
        tool.Bullet=EnumBullet.A30035;
        tool.子弹回收时长=2.5f;
        tool.中心点偏移=0;
        tool.测试模式=false;
        tool.平滑度=1;
        tool.最小间距=999;
        tool.运动轨迹=new List<Tool022.Data> {new() {起始比例=0,目标比例=1,用时=.3f,曲线=Ease.Linear}};
        root.SetActive(true);
        yield return null;
        RequireDirect(d.shots.Count==0,"Tool022 auto-spawn");
        var offset=new Vector3(1.5f,.5f,0);
        tool.CreateItem(offset);
        RequireDirect(d.shots.Count==1,"Tool022 transpiler");
        var shot=d.shots[0];
        yield return WaitDirectDlc("Tool022 callback",()=>shot.Live);
        CheckDirectGuards(shot);
        SendDirect(shot,DirectAction.Spawn,shot.start);
        var bullet=shot.bullet!;
        yield return WaitDirectDlc("Tool022 movement",()=>shot.Live && Vector3.Distance(bullet.transform.position,position+offset)<.05f);
        Vector2 point=bullet.transform.position;
        d.travel=Vector2.Distance(shot.start,point);
        RequireDirect(d.travel>.5f,"Tool022 travel");
        SendDirect(shot,DirectAction.Pose,point);
        shot.Recycle();
        SendDirect(shot,DirectAction.Retire,point);
        Object.Destroy(root);
    }

    private IEnumerator RunDirectChain(Vector3 position)
    {
        var d=direct;
        var root=new GameObject("TrialTool060");
        root.SetActive(false);
        root.transform.position=position;
        var follow=root.AddComponent<TransformFollow>();
        follow.Target=null;
        follow.Position.Smooth=follow.Rotation.Smooth=5;
        var tool=d.chain=root.AddComponent<Tool060>();
        tool.FirstItem=true;
        tool.MaxCount=3;
        tool.StartBullet=EnumBullet.A6;
        tool.Bullet=EnumBullet.A75;
        tool.EndBullet=EnumBullet.A30035;
        root.SetActive(true);
        yield return WaitDirectDlc("Tool060 callbacks",()=>d.shots.Count==4 && d.shots.Skip(1).All(s=>s.Live));
        var followers=DirectFollowers(tool).ToArray();
        RequireDirect(followers.Length==3 && followers.Distinct().Count()==3,"distinct followers");
        foreach(var shot in d.shots.Skip(1))
        {
            RequireDirect(shot.follower==followers[shot.id-2] && shot.bullet!.transform.parent==shot.follower!.transform &&
                shot.bullet.transform.localPosition==Vector3.zero,"follower "+shot.id);
            SendDirect(shot,DirectAction.Spawn,shot.start);
        }
        yield return DirectBarrier(3);
        RequireDirect(d.shots.Skip(1).All(s=>s.Live),"early retirement");
        d.destroying=true;
        Object.Destroy(root);
        yield return null;
        yield return null;
        d.destroying=false;
        RequireDirect(d.shots.Count==4 && followers.All(go=>go==null) && d.shots.All(s=>!s.Live) &&
            d.shots.Skip(1).All(s=>s.hits==1),"OnDestroy hits or retirement");
        foreach(var shot in d.shots.Skip(1)) SendDirect(shot,DirectAction.Retire,shot.start);
    }

    private IEnumerator RunDirectDlc()
    {
        var d=direct;
        actor.Player.InvincibleTime=99;
        if(room.Host) yield return DirectArena();
        yield return DirectBarrier(1);
        var position=new Vector3(origin.x,landed.y+3,0);
        if(room.Host) yield return RunDirectSingle(position);
        yield return DirectBarrier(2);
        var details=room.Host?$"recycle=2.5 tweens={d.shots[0].tweens} nullGuard={d.nullGuard} epochGuard={d.epochGuard} ownerGuard={d.ownerGuard}":
            "recycle=host-only tweens=host-only nullGuard=host-only epochGuard=host-only ownerGuard=host-only";
        Plugin.Log.LogInfo($"PILOT verify direct-tool022 host={room.Host} type=30035 travel={d.travel:F3} {details}");
        if(room.Host) yield return RunDirectChain(position);
        else yield return DirectBarrier(3);
        yield return DirectBarrier(4);
        string teardown=room.Host
            ?$"parentBound={d.shots.Skip(1).Count(s=>s.parentBound)} onHitCount={d.shots.Skip(1).Sum(s=>s.hits)} followersDestroyed={d.shots.Skip(1).Count(s=>s.follower==null)} activeLeft={d.shots.Skip(1).Count(s=>s.Live)}"
            :$"parentBound=3 onHitCount=host-only followersDestroyed=host-only activeLeft={d.active}";
        Plugin.Log.LogInfo($"PILOT verify direct-tool060 host={room.Host} types={(room.Host?string.Join("/",d.shots.Skip(1).Select(s=>(int)s.type)):"6/75/30035")} {teardown}");
        AuditDirectDlc();
        yield return DirectBarrier(5);
        Plugin.Log.LogInfo($"PILOT verify direct-dlc-done host={room.Host} ok=True");
        Send(Control.Done);
        done=true;
    }

    private void StopDirectDlc()
    {
        if(directRun!=null) Plugin.Instance.StopCoroutine(directRun);
        directRun=null;
        if(directProbe==this) directProbe=null;
        directDlcHooks?.UnpatchSelf();
        directDlcHooks=null;
        if(direct==null) return;
        var d=direct;
        direct=null!;
        if(d.dummy!=null) Object.DestroyImmediate(d.dummy);
        if(d.single!=null) Object.DestroyImmediate(d.single.gameObject);
        if(d.chain!=null) Object.DestroyImmediate(d.chain.gameObject);
        foreach(var shot in d.shots)
        {
            shot.Recycle();
            if(shot.follower!=null) Object.Destroy(shot.follower);
        }
        d.shots.Clear();
    }
}
#endif
