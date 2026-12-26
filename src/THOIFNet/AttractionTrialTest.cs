#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal readonly bool AttractionTrial=Environment.GetEnvironmentVariable("THOIFNET_ATTRACTION_TRIAL")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PATTERN")=="1" && Plugin.Isolated && Plugin.LoopbackTest;

    private static MovementPilotTest? attractionProbe;
    private Harmony? attractionHooks;
    private Coroutine? attractionRun;
    private AttractionSamples attraction=new();

    private sealed class AttractionSamples
    {
        internal FieldInfo owner=null!,x1=null!,duration=null!,tween=null!;
        internal BossPerformance_Suika perf=null!;
        internal IEnumerator? pulse;
        internal float originalTime;
        internal GameInput input;
        internal bool hasInput;
        internal Exception? failure;
        internal int peerBarrier,sequence,activeTicks,ends,applyCalls,appliedSeq;
        internal float strength,minDist,bossX,interval,minX1=float.PositiveInfinity,maxX1=float.NegativeInfinity;
        internal bool active,guard,deadZone;
        internal int suppressedSeq,resumedSeq;
        internal Vector2 lastApplied;
    }

    private void PrepareAttraction()
    {
        attraction.input=GameInput.Read();
        attraction.hasInput=true;
        attractionProbe=this;
        attractionHooks=new Harmony("org.dongfang.thoifnet.attraction-trial");
        attractionHooks.Patch(AccessTools.Method(typeof(Player),"ApplyAttraction"),
            postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveAppliedAttraction)));
        if(!room.Host) return;
        var type=typeof(BossPerformance_Suika);
        var iterator=type.GetNestedTypes(BindingFlags.NonPublic|BindingFlags.Public)
            .Single(t=>t.Name.StartsWith("<Attraction1>",StringComparison.Ordinal));
        attraction.owner=AccessTools.Field(iterator,"<>4__this");
        attraction.x1=AccessTools.Field(type,"X1");
        attraction.duration=AccessTools.Field(type,"duration");
        attraction.tween=AccessTools.Field(type,"AttractionTween");
        attractionHooks.Patch(AccessTools.Method(iterator,"MoveNext"),
            postfix:new HarmonyMethod(typeof(MovementPilotTest),nameof(ObserveAttractionTick)));
    }

    private static void ObserveAppliedAttraction(Player __instance)
    {
        var pilot=attractionProbe;
        if(pilot==null || __instance!=pilot.actor.Player) return;
        var a=pilot.attraction;
        a.applyCalls++;
        a.appliedSeq=a.sequence;
        a.lastApplied=__instance.Attraction;
        if(!a.active) return;
        if(a.deadZone && !pilot.room.Host && a.lastApplied!=Vector2.zero)
            a.failure??=new InvalidOperationException("Guest pulled inside dead zone");
        if(a.guard && pilot.room.Host && a.lastApplied.x<=0)
            a.failure??=new InvalidOperationException("Host lost pull during guest guard");
        // ApplyAttraction decrements the timer after testing it. Only count a
        // guarded tick when a nonzero incoming pull was actually suppressed.
        if(a.guard && !pilot.room.Host && __instance.御守>0 && a.strength>0 && a.suppressedSeq!=a.sequence)
        {
            if(a.lastApplied!=Vector2.zero) a.failure??=new InvalidOperationException("Guard failed");
            a.suppressedSeq=a.sequence;
        }
        if(a.guard && a.resumedSeq==a.sequence && a.lastApplied.x>=-.1f)
            a.failure??=new InvalidOperationException("First unguarded tick lost pull");
    }

    private static void ObserveAttractionTick(object __instance,bool __result)
    {
        var pilot=attractionProbe;
        if(pilot==null || !ReferenceEquals(pilot.attraction.pulse,__instance)) return;
        var a=pilot.attraction;
        var perf=(BossPerformance_Suika)a.owner.GetValue(__instance);
        float strength=__result?(float)a.x1.GetValue(perf):0f;
        float bossX=perf.Instance!=null?perf.Instance.transform.position.x:a.bossX;
        pilot.RecordAttraction(__result,a.sequence+1,perf.Interval,strength,perf.MinDistance,bossX);
        pilot.Send(Control.AttractionState,w=>{
            w.Put(a.active);
            w.Put(a.sequence);
            w.Put(a.interval);
            w.Put(a.strength);
            w.Put(a.minDist);
            w.Put(a.bossX);
        });
        if(!__result) a.pulse=null;
    }

    private void RecordAttraction(bool active,int sequence,float interval,float strength,float minDist,float bossX)
    {
        var a=attraction;
        var p=actor.Player;
        a.sequence=sequence;
        a.active=active;
        a.interval=interval;
        a.strength=strength;
        a.minDist=minDist;
        a.bossX=bossX;
        float dx=p.transform.position.x-bossX;
        var pull=active && Mathf.Abs(dx)>minDist
            ?new Vector2(dx>0?-strength:strength,0):Vector2.zero;
        // The host iterator has already written its own native result.
        if(!room.Host) p.Attraction=pull;
        if(p.Attraction!=pull || Mathf.Abs(bossX-origin.x)>.001f)
            a.failure??=new InvalidOperationException("Unexpected native attraction or boss position");
        if(!active)
        {
            a.ends++;
            return;
        }
        a.activeTicks++;
        a.minX1=Mathf.Min(a.minX1,strength);
        a.maxX1=Mathf.Max(a.maxX1,strength);
        if(a.deadZone && (room.Host?pull.x<=.1f:pull!=Vector2.zero))
            a.failure??=new InvalidOperationException("Dead zone tick mismatch");
        if(a.guard && !room.Host)
        {
            if(pull.x>=-.1f) a.failure??=new InvalidOperationException("Missing incoming guard pull");
            if(p.御守<=0 && a.resumedSeq==0) a.resumedSeq=sequence;
        }
    }

    private void ReceiveAttraction(Control kind,NetDataReader r)
    {
        var a=attraction;
        if(kind==Control.AttractionSync)
        {
            if(r.AvailableBytes!=1) throw new InvalidDataException("Invalid attraction sync size");
            int id=r.GetByte();
            if(id!=a.peerBarrier+1 || id>7) throw new InvalidDataException("Invalid attraction barrier");
            a.peerBarrier=id;
        }
        else
        {
            if(room.Host || r.AvailableBytes!=21) throw new InvalidDataException("Invalid attraction state frame");
            byte flag=r.GetByte();
            int seq=r.GetInt();
            float interval=Protocol.Float(r),strength=Protocol.Float(r),minDist=Protocol.Float(r),bossX=Protocol.Float(r);
            if(flag>1 || seq<=a.sequence || interval<=0 || minDist<0 || strength<0 ||
                flag==0 && (!a.active || strength!=0) || a.ends>=2)
                throw new InvalidDataException("Invalid attraction state");
            RecordAttraction(flag==1,seq,interval,strength,minDist,bossX);
        }
        if(r.AvailableBytes!=0) throw new InvalidDataException("Trailing attraction data");
    }

    private void TickAttraction()
    {
        if(!room.Connected || Plugin.Instance.LeavingRoom) throw new InvalidOperationException("Attraction lost room");
        if(attraction.failure!=null) throw new InvalidOperationException("Attraction trial failed",attraction.failure);
    }

    private void OpenAttraction()=>attractionRun=Plugin.Instance.StartCoroutine(GuardAttraction());

    private IEnumerator GuardAttraction()
    {
        // Surface nested iterator failures through the pilot tick.
        var stack=new Stack<IEnumerator>();
        stack.Push(RunAttraction());
        while(stack.Count>0)
        {
            try
            {
                TickAttraction();
                var current=stack.Peek();
                if(!current.MoveNext()) { stack.Pop(); continue; }
                if(current.Current is IEnumerator child) { stack.Push(child); continue; }
            }
            catch(Exception ex)
            {
                attraction.failure??=ex;
                throw;
            }
            yield return null;
        }
        attractionRun=null;
    }

    private static IEnumerator WaitAttraction(string label,Func<bool> ready,float timeout=5)
    {
        double limit=Time.realtimeSinceStartupAsDouble+timeout;
        while(!ready())
        {
            if(Time.realtimeSinceStartupAsDouble>=limit) throw new TimeoutException("Attraction "+label);
            yield return null;
        }
    }

    private IEnumerator AttractionBarrier(byte id)
    {
        Send(Control.AttractionSync,w=>w.Put(id));
        return WaitAttraction("barrier "+id,()=>attraction.peerBarrier>=id,id==1?32:8);
    }

    private static void RequireAttraction(bool ok,string label)
    {
        if(!ok) throw new InvalidOperationException("Attraction "+label);
    }

    private IEnumerator StartAttractionArena()
    {
        var p=actor.Player;
        p.InvincibleTime=99;
        UIMgr.Instance.SceneMask.gameObject.SetActive(true);
        EncounterArenaEntry.StartPractice();
        yield return WaitAttraction("Suika intro",()=>StageActive(0) && Player.CurrentState.State==State.Normal &&
            !p.禁止移动 && Player.PlayerCantOprate<=0 && p.CantOparate<=0,25);
        p.InvincibleTime=99;
        var boss=Boss.Instance;
        var perf=(BossPerformance_Suika)boss.Performance;
        attraction.perf=perf;
        attraction.originalTime=perf.AttractionTime1;
        Plugin.Log.LogInfo($"PILOT verify attraction-audit host=True attr1={perf.Attraction_1.ToString("R")} time1={perf.Time1} dur1={perf.AttractionTime1} interval={perf.Interval} minDist={perf.MinDistance} "+
            $"attr2={perf.Attraction_2.ToString("R")} time2={perf.Time2} dur2={perf.AttractionTime2} attr3={perf.Attraction_3.ToString("R")} time3={perf.Time3} dur3={perf.AttractionTime3}");
        RequireAttraction(perf.Interval>0 && perf.MinDistance>=0 && perf.MinDistance<4 &&
            perf.Attraction_1.x>.5f && perf.Attraction_1.y>.5f,"native parameters");
        boss.Stages[boss.CurrentStageIndex].StopAllCoroutines();
        perf.Close(true);
        EventMgr.ExecuteEvent(EventName.DesAllEnemyBullets);
        boss.transform.position=new Vector3(origin.x,boss.transform.position.y,0);
        perf.AttractionTime1=4f;
    }

    private void StartAttractionPulse()
    {
        var a=attraction;
        a.pulse=a.perf.Attraction1();
        a.perf.StartCoroutine(a.pulse);
    }

    private bool AttractionGrounded=>Player.IsGround && support(actor.Player) is { } ground && ground.CompareTag("Ground");

    private IEnumerator PlaceAttraction(bool inside=false)
    {
        float x=room.Host?origin.x-7:inside?attraction.bossX+attraction.minDist*.25f:origin.x+7;
        actor.Player.Attraction=Vector2.zero;
        PlaceTerrain(x,landed.y);
        int step0=steps;
        yield return WaitAttraction("ground",()=>steps>step0 && AttractionGrounded && (attraction.active || Mathf.Abs(Player.Rigidbody2D.linearVelocity.x)<.1f));
    }

    private IEnumerator RunAttraction()
    {
        var a=attraction;
        var p=actor.Player;
        GameInput.Apply(new GameInput {MouseAim=true});
        if(room.Host) yield return StartAttractionArena();
        yield return WaitAttraction("initial ground",()=>AttractionGrounded);
        yield return AttractionBarrier(1);
        yield return PlaceAttraction();
        float x0=TerrainBody.x;
        yield return AttractionBarrier(2);
        if(room.Host) StartAttractionPulse();
        yield return WaitAttraction("first pull",()=>a.activeTicks>=3 && Mathf.Abs(p.Attraction.x)>.1f);
        int calls=a.applyCalls;
        double start=Time.realtimeSinceStartupAsDouble;
        yield return WaitAttraction("opposite motion",()=>Time.realtimeSinceStartupAsDouble-start>=.45);
        float dx=TerrainBody.x-x0;
        RequireAttraction(a.active && a.applyCalls>calls && a.minX1>0 && (room.Host
            ?dx>.25f && p.Attraction.x>0 && a.lastApplied.x>0
            :dx<-.25f && p.Attraction.x<0 && a.lastApplied.x<0),"opposite motion");
        if(room.Host)
        {
            var range=a.perf.Attraction_1;
            RequireAttraction(range.x==range.y?a.minX1==range.x && a.maxX1==range.x:
                range.y>range.x?a.maxX1>range.x:a.minX1<range.x,"X1 ramp");
        }
        Plugin.Log.LogInfo($"PILOT verify attraction-opposite host={room.Host} dx={dx:F3} attrX={a.lastApplied.x:F3} ticks={a.activeTicks} minX1={a.minX1} maxX1={a.maxX1} applyCalls={a.applyCalls}");

        yield return AttractionBarrier(3);
        a.deadZone=true;
        yield return PlaceAttraction(inside:true);
        x0=TerrainBody.x;
        int before=a.activeTicks;
        start=Time.realtimeSinceStartupAsDouble;
        yield return WaitAttraction("dead zone",()=>a.activeTicks>=before+3 && Time.realtimeSinceStartupAsDouble-start>=.35);
        dx=TerrainBody.x-x0;
        RequireAttraction(a.active && (room.Host?dx>.15f && p.Attraction.x>.1f:
            Mathf.Abs(dx)<.1f && p.Attraction==Vector2.zero),"dead zone isolation");
        a.deadZone=false;
        Plugin.Log.LogInfo($"PILOT verify attraction-deadzone host={room.Host} dx={dx:F3} attrX={p.Attraction.x:F3}");

        if(room.Host) a.duration.SetValue(a.perf,Mathf.Max(2.5f,(float)a.duration.GetValue(a.perf)));
        yield return AttractionBarrier(4);
        yield return PlaceAttraction();
        before=a.sequence;
        calls=a.applyCalls;
        if(!room.Host) p.御守=.55f;
        else yield return WaitAttraction("host guard pull",()=>a.sequence>before && p.Attraction.x>.1f);
        a.guard=true;
        start=Time.realtimeSinceStartupAsDouble;
        yield return WaitAttraction("guard",()=>Time.realtimeSinceStartupAsDouble-start>=.2 && a.applyCalls>=calls+2 &&
            (room.Host || a.suppressedSeq>before));
        if(!room.Host)
        {
            RequireAttraction(a.suppressedSeq>before && (p.御守<=0 || a.lastApplied==Vector2.zero),"guest suppression");
            yield return WaitAttraction("resume",()=>p.御守<=0 && a.resumedSeq>0 && a.appliedSeq>=a.resumedSeq);
            RequireAttraction(a.lastApplied.x<-.1f,"guest resume");
        }
        RequireAttraction(a.active && (!room.Host || p.Attraction.x>.1f),"guard continuity");
        Plugin.Log.LogInfo($"PILOT verify attraction-guard host={room.Host} suppressedOk=True resumedAttrX={a.lastApplied.x:F3}");
        yield return AttractionBarrier(5);
        a.guard=false;
        if(room.Host)
        {
            float remaining=(float)a.duration.GetValue(a.perf);
            RequireAttraction(remaining>0,"pulse expired before natural release");
            a.duration.SetValue(a.perf,Mathf.Min(remaining,.35f));
        }
        yield return WaitAttractionRelease(1);
        yield return PlaceAttraction();
        before=a.activeTicks;
        yield return AttractionBarrier(6);
        if(room.Host) StartAttractionPulse();
        yield return WaitAttraction("second pulse",()=>a.active && a.activeTicks>=before+2 &&
            (room.Host?p.Attraction.x>0:p.Attraction.x<0));

        // Split barrier 7 so cancellation cannot outrun the guest's second tick.
        if(room.Host)
        {
            yield return WaitAttraction("guest second tick",()=>a.peerBarrier==7);
            RequireAttraction(a.active && (float)a.duration.GetValue(a.perf)>0,"late cancellation");
            a.duration.SetValue(a.perf,0f);
        }
        else Send(Control.AttractionSync,w=>w.Put((byte)7));
        yield return WaitAttractionRelease(2);
        if(room.Host) Send(Control.AttractionSync,w=>w.Put((byte)7));
        else yield return WaitAttraction("host release",()=>a.peerBarrier==7);
        Plugin.Log.LogInfo($"PILOT verify attraction-release host={room.Host} ends={a.ends} finalAttrX={p.Attraction.x:F3} finalVx={Player.Rigidbody2D.linearVelocity.x:F3}");
        Plugin.Log.LogInfo($"PILOT verify attraction-done host={room.Host} ok=True");
        Send(Control.Done);
        done=true;
    }

    private IEnumerator WaitAttractionRelease(int ends)
    {
        var a=attraction;
        yield return WaitAttraction("release "+ends,()=>a.ends==ends && !a.active,
            (ends==1?1.5f:.75f)+a.interval);
        RequireAttraction(actor.Player.Attraction==Vector2.zero,"immediate release");
        yield return WaitAttraction("settle",()=>actor.Player.Attraction==Vector2.zero &&
            Mathf.Abs(Player.Rigidbody2D.linearVelocity.x)<.1f,2);
    }

    private void StopAttraction()
    {
        if(attractionRun!=null) Plugin.Instance.StopCoroutine(attractionRun);
        attractionRun=null;
        attractionHooks?.UnpatchSelf();
        attractionHooks=null;
        attractionProbe=null;
        var a=attraction;
        if(room.Host && a.perf!=null)
        {
            if(a.pulse!=null) a.perf.StopCoroutine(a.pulse);
            (a.tween.GetValue(a.perf) as Tween)?.Kill();
            a.duration.SetValue(a.perf,0f);
            a.perf.AttractionTime1=a.originalTime;
        }
        if(actor?.Player)
        {
            actor.Player.Attraction=Vector2.zero;
            actor.Player.御守=0f;
            if(a.hasInput) GameInput.Apply(a.input);
        }
        attraction=new();
    }
}
#endif
