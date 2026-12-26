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
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal readonly bool TerrainTrial=Environment.GetEnvironmentVariable("THOIFNET_TERRAIN_TRIAL")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_PATTERN")=="1" && Plugin.Isolated && Plugin.LoopbackTest;

    private enum TerrainEvent : byte { PersonalRelocate=1, SceneReset=2 }
    private static MovementPilotTest? terrainProbe;
    private Harmony? terrainHooks;
    private Coroutine? terrainRun;
    private string? terrainFailure;

    private sealed class TerrainState
    {
        internal Collider2D ground=null!;
        internal ConveyorManager conveyor=null!;
        internal GameObject? createdConveyor,oneTimePlatformObj;
        internal (float time1,float time2,float acceleration,float stop) original;
        internal MovingPlatform platform=null!;
        internal BoxCollider2D platformCol=null!,body=null!;
        internal GameObject? movingPlatformObj;
        internal Vector2 remoteBody;
        internal int remoteStep,peerBarrier;
        internal bool riding,watchHostSupport,watchWalk,watchSprint,watchDrift,sawSprint,sprintCrossed;
        internal float p2StartX,peerDrift;
        internal float targetX,platformSpeed;
        internal int movingResetCalls,oneTimeResetCalls,elevatorResetCalls;
        internal int movingResumeCalls,oneTimeResumeCalls,elevatorResumeCalls;
        internal int unauthorizedResetCalls,personalRelocatesReceived,duplicateSceneResetsIgnored;
        internal int pendingResetId,effectiveStep,lastAppliedSceneResetId;
        internal bool sawPlatformActive,allowScenePlatformReset;
    }

    private TerrainState terrain=new();
    private Vector3 PlatformStart=>new(origin.x,landed.y+1.8f,0);
    private Vector2 TerrainBody=>Player.Rigidbody2D.position;
    private bool OnSceneGround=>Player.IsGround && support(actor.Player) is { } s && s!=terrain.platformCol &&
        (s==terrain.ground || s.CompareTag("Ground") || s.gameObject.layer==terrain.ground.gameObject.layer);
    private bool OnTrialPlatform=>Player.IsGround && support(actor.Player)==terrain.platformCol &&
        actor.Player.GetComponent<PlatformAttachment>()?.currentPlatform==terrain.platform;

    private void FailTerrain(string reason)=>terrainFailure??=reason;

    private void RequireTerrain(bool condition,string label)
    {
        if(condition) return;
        FailTerrain(label);
        throw new InvalidOperationException("Terrain trial failed: "+label);
    }

    private IEnumerator WaitTerrain(string label,Func<bool> ready,float seconds=4)
    {
        double deadline=Time.realtimeSinceStartupAsDouble+seconds;
        while(true)
        {
            TickTerrain();
            if(ready()) yield break;
            if(Time.realtimeSinceStartupAsDouble>=deadline)
                throw new TimeoutException($"Terrain P{actor.Id} {label} after {seconds}s");
            yield return null;
        }
    }

    private void TickTerrain()
    {
        if(!room.Connected || Plugin.Instance.LeavingRoom) FailTerrain("lost room");
        if(terrainFailure!=null) throw new InvalidOperationException("Terrain trial failed: "+terrainFailure);
    }

    private IEnumerator TerrainDelay(float seconds)
    {
        double end=Time.realtimeSinceStartupAsDouble+seconds;
        return WaitTerrain("timed input",()=>Time.realtimeSinceStartupAsDouble>=end,seconds+1);
    }

    private IEnumerator TerrainBarrier(byte id)
    {
        Send(Control.TerrainSync,w=>w.Put(id));
        return WaitTerrain("barrier "+id,()=>terrain.peerBarrier>=id,8);
    }

    private void PrepareTerrain()
    {
        terrainProbe=this;
        terrainHooks=new Harmony("org.dongfang.thoifnet.terrain-trial");
        var prefix=new HarmonyMethod(typeof(MovementPilotTest),nameof(CountPlatformCall));
        foreach(var type in new[]{typeof(MovingPlatform),typeof(OneTimePlatform),typeof(DLC3Elevator)})
        {
            terrainHooks.Patch(AccessTools.Method(type,"ResetAllForPlayerRespawn"),prefix:prefix);
            terrainHooks.Patch(AccessTools.Method(type,"ResumeAllAfterPlayerRespawn"),prefix:prefix);
        }
    }

    private static void CountPlatformCall(MethodBase __originalMethod)
    {
        var pilot=terrainProbe!;
        var t=pilot.terrain;
        var type=__originalMethod.DeclaringType;
        if(__originalMethod.Name=="ResetAllForPlayerRespawn")
        {
            if(!t.allowScenePlatformReset)
            {
                t.unauthorizedResetCalls++;
                pilot.FailTerrain("unauthorized reset "+type);
            }
            if(type==typeof(MovingPlatform)) t.movingResetCalls++;
            else if(type==typeof(OneTimePlatform)) t.oneTimeResetCalls++;
            else t.elevatorResetCalls++;
        }
        else if(type==typeof(MovingPlatform)) t.movingResumeCalls++;
        else if(type==typeof(OneTimePlatform)) t.oneTimeResumeCalls++;
        else t.elevatorResumeCalls++;
    }

    private void ReceiveTerrain(Control kind,NetDataReader r)
    {
        var t=terrain;
        int expected=kind switch { Control.TerrainSync=>1,Control.TerrainEvent=>9,Control.TerrainState when !room.Host=>17,_=>throw new InvalidDataException("Unexpected terrain state direction") };
        Protocol.Require(r,expected);
        if(r.AvailableBytes!=expected) throw new InvalidDataException("Invalid terrain packet size");
        if(kind==Control.TerrainSync)
        {
            int id=r.GetByte();
            if(id!=t.peerBarrier+1 || id>14) throw new InvalidDataException("Terrain barrier order");
            t.peerBarrier=id;
        }
        else if(kind==Control.TerrainEvent)
        {
            var action=(TerrainEvent)r.GetByte();
            int id=r.GetInt(),effectiveStep=r.GetInt();
            if(id!=1 || effectiveStep<=0) throw new InvalidDataException("Invalid terrain event");
            if(room.Host && action==TerrainEvent.PersonalRelocate) t.personalRelocatesReceived++;
            else if(!room.Host && action==TerrainEvent.SceneReset) QueueSceneReset(id,effectiveStep);
            else throw new InvalidDataException("Unexpected terrain event direction");
        }
        else
        {
            int step=r.GetInt();
            if(step<=t.remoteStep) throw new InvalidDataException("Terrain state order");
            float speed=Protocol.Float(r);
            bool active=r.GetBool();
            var position=new Vector3(Protocol.Float(r),Protocol.Float(r),0);
            t.remoteStep=step;
            if(t.conveyor) t.conveyor.CurSpeed=speed;
            if(active && !t.sawPlatformActive)
            {
                RequireTerrain(Mathf.Abs(position.y-PlatformStart.y)<.05f,
                    $"floor heights differ: host platform Y={position.y:F3}, guest expected Y={PlatformStart.y:F3}");
                t.sawPlatformActive=true;
            }
            // Ignore pre-creation inactive samples and never mask a failed native reset.
            if(t.sawPlatformActive && t.platform && t.pendingResetId==0 && t.lastAppliedSceneResetId==0)
            {
                if(active) t.platform.transform.position=position;
                t.platform.gameObject.SetActive(active);
            }
        }
        if(r.AvailableBytes!=0) throw new InvalidDataException("Trailing terrain bytes");
    }

    private void ObserveTerrainRemoteBody(Vector2 body)=>terrain.remoteBody=body;

    private void QueueSceneReset(int id,int effectiveStep)
    {
        var t=terrain;
        if(id<=t.lastAppliedSceneResetId || id==t.pendingResetId)
        {
            t.duplicateSceneResetsIgnored++;
            return;
        }
        t.pendingResetId=id;
        t.effectiveStep=effectiveStep;
    }

    private void ApplySceneReset()
    {
        var t=terrain;
        t.allowScenePlatformReset=true;
        try
        {
            OneTimePlatform.ResetAllForPlayerRespawn();
            MovingPlatform.ResetAllForPlayerRespawn();
            DLC3Elevator.ResetAllForPlayerRespawn();
            Physics2D.SyncTransforms();
            OneTimePlatform.ResumeAllAfterPlayerRespawn();
            MovingPlatform.ResumeAllAfterPlayerRespawn();
            DLC3Elevator.ResumeAllAfterPlayerRespawn();
            t.lastAppliedSceneResetId=t.pendingResetId;
            t.pendingResetId=0;
        }
        finally { t.allowScenePlatformReset=false; }
    }

    private void SampleTerrainPhysics()
    {
        var t=terrain;
        if(terrainFailure!=null) return;
        try
        {
            if(t.pendingResetId!=0 && steps>=t.effectiveStep) ApplySceneReset();
            if(room.Host && t.platformSpeed>0)
            {
                var pos=t.platform.transform.position;
                pos.x=Mathf.MoveTowards(pos.x,t.targetX,t.platformSpeed*Time.fixedDeltaTime);
                t.platform.transform.position=pos;
                if(pos.x==t.targetX) t.platformSpeed=0;
            }
            if(room.Host)
            {
                Send(Control.TerrainState,w=>{
                    w.Put(steps);
                    w.Put(t.conveyor.CurSpeed);
                    w.Put(t.platform && t.platform.gameObject.activeSelf);
                    var pos=t.platform?t.platform.transform.position:Vector3.zero;
                    w.Put(pos.x);
                    w.Put(pos.y);
                });
                if(t.watchWalk && Player.CurrentState?.State!=State.Normal) FailTerrain("walk left Normal");
                if(t.watchSprint && Player.CurrentState?.State==State.Sprint)
                {
                    t.sawSprint=true;
                    if(actor.Player.transform.position.x<origin.x+.2f) t.sprintCrossed=true;
                }
            }
            else if(t.watchDrift)
            {
                t.peerDrift=Mathf.Max(t.peerDrift,Mathf.Abs(actor.Player.transform.position.x-t.p2StartX));
                if(t.peerDrift>=.08f) FailTerrain("stationary P2 drifted");
            }
            if(t.watchHostSupport && !OnTrialPlatform) FailTerrain("host lost platform support");
            if(t.riding)
            {
                RequireTerrain(OnSceneGround,"lost conveyor ground support");
                if(Mathf.Abs(t.conveyor.CurSpeed)>=3.9f)
                {
                    float expected=t.conveyor.CurSpeed+OtherMoveManager.Instance.Speed;
                    float actual=Player.Rigidbody2D.linearVelocity.x;
                    RequireTerrain(Mathf.Abs(actual-expected)<.5f,
                        $"conveyor velocity mismatch: actual={actual:F3}, expected={expected:F3}");
                }
            }
        }
        catch(Exception ex) { FailTerrain(ex.ToString()); }
    }

    private void OpenTerrain()
    {
        terrainRun=Plugin.Instance.StartCoroutine(GuardTerrain(RunTerrain()));
    }

    // Drive nested waits here so Unity cannot swallow an exception in a child iterator.
    private IEnumerator GuardTerrain(IEnumerator run)
    {
        var stack=new Stack<IEnumerator>();
        stack.Push(run);
        while(stack.Count>0)
        {
            try
            {
                TickTerrain();
                var current=stack.Peek();
                if(!current.MoveNext()) { stack.Pop(); continue; }
                if(current.Current is IEnumerator child) { stack.Push(child); continue; }
            }
            catch(Exception ex)
            {
                FailTerrain(ex.ToString());
                throw;
            }
            yield return null;
        }
        terrainRun=null;
    }

    private IEnumerator RunTerrain()
    {
        var t=terrain;
        var c=ConveyorManager.Instance;
        var other=OtherMoveManager.Instance;
        t.ground=support(actor.Player);
        int layer=t.ground.gameObject.layer;
        int Count<T>() where T:Component=>Object.FindObjectsByType<T>(FindObjectsSortMode.None).Length;
        Plugin.Log.LogInfo($"PILOT verify terrain-audit host={room.Host} conveyor={c!=null} DefaultAcce={c?.DefaultAcce} StopAcce={c?.StopAcce} Time1={c?.Time1} Time2={c?.Time2} CurSpeed={c?.CurSpeed} "+
            $"otherMove={other!=null} Speed={other?.Speed} moving={Count<MovingPlatform>()} oneTime={Count<OneTimePlatform>()} elevators={Count<DLC3Elevator>()} effectors={Count<PlatformEffector2D>()} "+
            $"ground={t.ground.name} tag={t.ground.tag} layer={layer}/{LayerMask.LayerToName(layer)} top={t.ground.bounds.max.y} dlc3Test={DLC3.Instance?.DLC3Test==true}");
        RequireTerrain(other!=null,"missing scene movement manager");
        if(!c)
        {
            t.createdConveyor=new GameObject("TerrainTrialConveyor");
            c=t.createdConveyor.AddComponent<ConveyorManager>();
        }
        t.conveyor=c!;
        t.original=(c!.Time1,c.Time2,c.DefaultAcce,c.StopAcce);
        if(t.createdConveyor || c.DefaultAcce<5f) c.DefaultAcce=20f;
        if(t.createdConveyor || c.StopAcce<5f) c.StopAcce=40f;
        // A long warning would keep carrying the player right during the reversal measurement.
        if(t.createdConveyor || c.Time1<=0 || c.Time1>.25f) c.Time1=.05f;
        if(t.createdConveyor || c.Time2<=0 || c.Time2>.25f) c.Time2=.05f;
        t.body=actor.Root.GetComponentsInChildren<BoxCollider2D>()
            .Where(col=>col.enabled && !col.isTrigger && col.attachedRigidbody==Player.Rigidbody2D)
            .OrderBy(col=>col.bounds.min.y).First();
        yield return TerrainBarrier(1);
        yield return RideConveyor();
        yield return RidePlatform();
        yield return CheckTerrainNonBlocking();
        yield return CheckTerrainRespawn();
        yield return TerrainBarrier(14);
        Plugin.Log.LogInfo($"PILOT verify terrain-done host={room.Host} ok=True");
        Send(Control.Done);
        done=true;
    }

    private void PlaceTerrain(float x,float y)
    {
        GameInput.Apply(new GameInput {MouseAim=true});
        place(actor.Player,new Vector3(x,y,0));
        clearGround(actor.Player,0);
        Player.Rigidbody2D.linearVelocity=Vector2.zero;
        actor.Player.PlayerMove.CurrentSpeed=0;
        Physics2D.SyncTransforms();
    }

    private IEnumerator RideConveyor()
    {
        var t=terrain;
        var c=t.conveyor;
        PlaceTerrain(origin.x+(room.Host?-1.5f:.5f),landed.y);
        yield return WaitTerrain("belt placement",()=>OnSceneGround && Mathf.Abs(Player.Rigidbody2D.linearVelocity.x)<.1f &&
            Mathf.Abs(t.remoteBody.x-origin.x-(room.Host ? .5f : -1.5f))<.15f && lastRemote>0);
        t.riding=true;
        float x0=TerrainBody.x;
        if(room.Host) ToolFun.ExecuteEvents("【传送带速度，4，20】");
        yield return WaitTerrain("conveyor right",()=>c.CurSpeed>=3.9f);
        yield return TerrainDelay(.45f);
        float xRight=TerrainBody.x;
        if(room.Host) ToolFun.ExecuteEvents("【传送带反转】");
        yield return WaitTerrain("conveyor reverse",()=>c.CurSpeed<=-3.9f);
        yield return TerrainDelay(.45f);
        float dxLeft=TerrainBody.x-xRight,dxRight=xRight-x0;
        if(room.Host) ToolFun.ExecuteEvents("【停止传送带】");
        yield return WaitTerrain("conveyor stop",()=>Mathf.Abs(c.CurSpeed)<.01f,3);
        t.riding=false;
        RequireTerrain(dxRight>.4f && dxLeft<-.4f && Mathf.Abs(c.CurSpeed)<.01f,"conveyor travel");
        Plugin.Log.LogInfo($"PILOT verify terrain-conveyor host={room.Host} nativeConveyor={!t.createdConveyor} dxRight={dxRight:F3} dxLeft={dxLeft:F3} endSpeed={c.CurSpeed:F3}");
    }

    private void CreateTerrainPlatform()
    {
        var t=terrain;
        var obj=t.movingPlatformObj=new GameObject("TerrainTrialMovingPlatform"){layer=t.ground.gameObject.layer,tag="Untagged"};
        obj.SetActive(false);
        obj.transform.position=PlatformStart;
        var col=t.platformCol=obj.AddComponent<BoxCollider2D>();
        col.size=new Vector2(5.5f,.4f);
        col.isTrigger=false;
        col.usedByEffector=true;
        var effector=obj.AddComponent<PlatformEffector2D>();
        effector.useOneWay=true;
        effector.surfaceArc=160;
        effector.useColliderMask=false;
        var platform=t.platform=obj.AddComponent<MovingPlatform>();
        platform.visualPart=obj.transform;
        platform.moveOnlyWhenPlayerOn=true;
        platform.startOnRoomEnter=true;
        // Native externally driven mode skips waypoint motion and detaches on disable.
        AccessTools.PropertySetter(typeof(MovingPlatform),"DrivenByParent").Invoke(platform,new object[]{true});
        obj.SetActive(true);
        Physics2D.SyncTransforms();
        bool dropSurface=(bool)AccessTools.Method(typeof(PlayerFallThrough),"IsDropSurface").Invoke(null,new object[]{col});
        Plugin.Log.LogInfo($"PILOT verify terrain-drop host={room.Host} isDropSurface={dropSurface} dlc3Test={DLC3.Instance?.DLC3Test==true}");
        RequireTerrain(dropSurface,"one-way drop surface");
    }

    private void PlaceOnPlatform(float offset)
    {
        var pos=terrain.platform.transform.position;
        float footToTransformY=actor.Player.transform.position.y-terrain.body.bounds.min.y;
        PlaceTerrain(pos.x+offset,pos.y+.2f+footToTransformY+.15f);
    }

    private IEnumerator MoveTerrainPlatform(float offset,float duration)
    {
        var t=terrain;
        float target=PlatformStart.x+offset;
        if(room.Host)
        {
            t.targetX=target;
            t.platformSpeed=Mathf.Abs(target-t.platform.transform.position.x)/duration;
        }
        yield return WaitTerrain("platform target",()=>Mathf.Abs(t.platform.transform.position.x-target)<.001f);
        int arrived=steps;
        yield return WaitTerrain("native carry",()=>steps>arrived);
    }

    private IEnumerator RidePlatform()
    {
        var t=terrain;
        CreateTerrainPlatform();
        var platform=t.platform.gameObject;
        yield return TerrainBarrier(2);
        if(!room.Host) yield return WaitTerrain("active platform",()=>t.sawPlatformActive && platform.activeSelf);
        PlaceOnPlatform(room.Host?-1.3f:1.3f);
        yield return WaitTerrain("attached",()=>OnTrialPlatform && actor.Player.transform.position.y>=PlatformStart.y+.2f);
        float p0=TerrainBody.x,x0=platform.transform.position.x;
        t.watchHostSupport=room.Host;
        yield return TerrainBarrier(3);
        yield return MoveTerrainPlatform(2,.6f);
        float p1=TerrainBody.x,x1=platform.transform.position.x;
        float forward=p1-p0,platForward=x1-x0;
        RequireTerrain(platForward>=1.95f && Mathf.Abs(forward-platForward)<.25f && OnTrialPlatform,"forward carry");
        yield return TerrainBarrier(4);
        yield return MoveTerrainPlatform(.8f,.4f);
        float reverse=TerrainBody.x-p1,platReverse=platform.transform.position.x-x1;
        RequireTerrain(platReverse<=-1.15f && Mathf.Abs(reverse-platReverse)<.25f && OnTrialPlatform,"reverse carry");
        yield return TerrainBarrier(5);
        if(!room.Host)
        {
            var fall=actor.Player.GetComponent<PlayerFallThrough>();
            var drop=AccessTools.Method(typeof(PlayerFallThrough),"TryDrop");
            RequireTerrain((bool)drop.Invoke(fall,new object?[]{t.platformCol,null}),"TryDrop rejected");
            yield return WaitTerrain("drop to ground",()=>OnSceneGround && TerrainBody.y<PlatformStart.y-.3f);
        }
        yield return TerrainBarrier(6);
        if(room.Host)
        {
            RequireTerrain(OnTrialPlatform,"host dropped with guest");
            t.watchHostSupport=false;
            platform.SetActive(false);
        }
        yield return WaitTerrain("platform deactivation",()=>!platform.activeSelf && OnSceneGround && support(actor.Player)!=t.platformCol);
        Plugin.Log.LogInfo($"PILOT verify terrain-platform host={room.Host} fwd={forward:F3}/{platForward:F3} rev={reverse:F3}/{platReverse:F3} dropOk=True deactivateOk=True dlc3Test={DLC3.Instance?.DLC3Test==true}");
    }

    private IEnumerator CheckTerrainNonBlocking()
    {
        var t=terrain;
        RequireTerrain(mirror!=null && !mirror.GetComponentInChildren<Collider2D>(true),"peer mirror has colliders");
        yield return TerrainBarrier(7);
        int before=lastRemote;
        float p1=origin.x-1.6f,p2TargetX=origin.x+.2f;
        PlaceTerrain(room.Host?p1:p2TargetX,landed.y);
        yield return WaitTerrain("fresh teammate placement",()=>OnSceneGround && Player.CurrentState.State==State.Normal &&
            lastRemote>before && Mathf.Abs(t.remoteBody.x-(room.Host?p2TargetX:p1))<.25f);

        float P1X()=>room.Host?actor.Player.transform.position.x:t.remoteBody.x;
        if(!room.Host)
        {
            t.p2StartX=actor.Player.transform.position.x;
            t.watchDrift=true;
        }
        yield return TerrainBarrier(8);
        if(room.Host)
        {
            t.watchWalk=true;
            GameInput.Apply(new GameInput {MouseAim=true,Right=1});
        }
        yield return WaitTerrain("normal walk through P2",()=>P1X()>p2TargetX+.6f,3);
        GameInput.Apply(new GameInput {MouseAim=true});
        t.watchWalk=false;
        bool normalCrossed=P1X()>p2TargetX+.6f && Player.CurrentState.State==State.Normal;
        RequireTerrain(normalCrossed && t.peerDrift<.08f,"normal pass-through or P2 drift");
        if(room.Host)
        {
            actor.Player.Energy=actor.Player.MaxEnergy;
            yield return WaitTerrain("sprint ready",()=>actor.Player.PlayerSprint.SprintCD<=0 && OnSceneGround &&
                Mathf.Abs(Player.Rigidbody2D.linearVelocity.x)<.1f);
        }
        yield return TerrainBarrier(9);
        if(room.Host)
        {
            t.watchSprint=true;
            GameInput.Apply(new GameInput {MouseAim=true,Left=1,Sprint=1});
            yield return WaitTerrain("sprint entry",()=>t.sawSprint);
            GameInput.Apply(new GameInput {MouseAim=true,Left=1});
        }
        yield return WaitTerrain("sprint back through P2",()=>P1X()<p2TargetX-.6f &&
            (!room.Host || Player.CurrentState.State==State.Normal));
        GameInput.Apply(new GameInput {MouseAim=true});
        t.watchSprint=false;
        bool sprintCrossed=P1X()<p2TargetX-.6f && (!room.Host || t.sawSprint && t.sprintCrossed);
        RequireTerrain(sprintCrossed,"P1 did not cross P2 during Sprint");
        yield return TerrainBarrier(10);
        t.watchDrift=false;
        RequireTerrain(t.peerDrift<.08f && (room.Host || Mathf.Abs(actor.Player.transform.position.x-t.p2StartX)<.08f),
            "P2 drift after sprint");
        Plugin.Log.LogInfo($"PILOT verify terrain-nonblock host={room.Host} mirrorColliders=0 normalCrossed={normalCrossed} sprintCrossed={sprintCrossed} peerDrift={t.peerDrift:F3}");
    }

    private void SendTerrainEvent(TerrainEvent action,int effectiveStep)
    {
        Send(Control.TerrainEvent,w=>{
            w.Put((byte)action);
            w.Put(1);
            w.Put(effectiveStep);
        });
        if(action==TerrainEvent.SceneReset) QueueSceneReset(1,effectiveStep);
    }

    private IEnumerator CheckTerrainRespawn()
    {
        var t=terrain;
        var displaced=PlatformStart+Vector3.right*.8f;
        if(room.Host)
        {
            t.platform.transform.position=displaced;
            t.platform.gameObject.SetActive(true);
        }
        yield return WaitTerrain("displaced platform",()=>t.platform.gameObject.activeSelf &&
            Vector3.Distance(t.platform.transform.position,displaced)<.05f);
        var one=t.oneTimePlatformObj=new GameObject("TerrainTrialOneTimePlatform");
        one.transform.position=new Vector3(origin.x-4,landed.y+3,0);
        one.AddComponent<SpriteRenderer>();
        one.AddComponent<BoxCollider2D>();
        one.AddComponent<OneTimePlatform>();
        yield return TerrainBarrier(11);
        if(room.Host) PlaceOnPlatform(0);
        else PlaceTerrain(origin.x+2.5f,landed.y);
        yield return WaitTerrain("personal relocation setup",()=>room.Host?OnTrialPlatform:OnSceneGround);
        t.watchHostSupport=room.Host;
        yield return TerrainBarrier(12);
        var respawn=new Vector2(origin.x-2.5f,landed.y);
        if(!room.Host)
        {
            PlaceTerrain(respawn.x,respawn.y);
            SendTerrainEvent(TerrainEvent.PersonalRelocate,steps);
            yield return WaitTerrain("personal landing",()=>OnSceneGround);
        }
        else yield return WaitTerrain("personal relocation event",()=>t.personalRelocatesReceived==1);
        yield return TerrainDelay(.25f);
        RequireTerrain(t.movingResetCalls==0 && t.oneTimeResetCalls==0 && t.elevatorResetCalls==0 &&
            t.unauthorizedResetCalls==0 && Vector3.Distance(t.platform.transform.position,displaced)<.05f &&
            (room.Host?OnTrialPlatform && t.personalRelocatesReceived==1:Vector2.Distance(TerrainBody,respawn)<.3f),
            "personal relocation isolation");
        t.watchHostSupport=false;
        yield return TerrainBarrier(13);
        if(room.Host)
        {
            int effectiveStep=steps+3;
            SendTerrainEvent(TerrainEvent.SceneReset,effectiveStep);
            SendTerrainEvent(TerrainEvent.SceneReset,effectiveStep);
        }
        yield return WaitTerrain("scene reset and duplicate",()=>t.lastAppliedSceneResetId==1 &&
            t.duplicateSceneResetsIgnored==1 && (!room.Host || actor.Player.GetComponent<PlatformAttachment>()?.currentPlatform==null &&
            Player.IsGround && Mathf.Abs(Player.Rigidbody2D.linearVelocity.y)<.1f));
        bool returned=Vector3.Distance(t.platform.transform.position,PlatformStart)<.05f;
        RequireTerrain(returned && t.unauthorizedResetCalls==0 && t.movingResetCalls==1 && t.oneTimeResetCalls==1 &&
            t.elevatorResetCalls==1 && t.movingResumeCalls==1 && t.oneTimeResumeCalls==1 && t.elevatorResumeCalls==1,
            "native platform reset and resume counts or position");
        Plugin.Log.LogInfo($"PILOT verify terrain-respawn host={room.Host} personalRelocateIsolated=True resets={t.movingResetCalls}/{t.oneTimeResetCalls}/{t.elevatorResetCalls} "+
            $"resumes={t.movingResumeCalls}/{t.oneTimeResumeCalls}/{t.elevatorResumeCalls} dupIgnored={t.duplicateSceneResetsIgnored} platReturned={returned}");
    }

    private void StopTerrain()
    {
        if(terrainRun!=null) Plugin.Instance.StopCoroutine(terrainRun);
        terrainRun=null;
        terrainHooks?.UnpatchSelf();
        terrainHooks=null;
        terrainProbe=null;
        var t=terrain;
        if(t.platform && actor.Player)
        {
            t.platform.DetachForScriptedMovement(actor.Player.transform);
            var attachment=actor.Player.GetComponent<PlatformAttachment>();
            if(attachment && attachment.currentPlatform==t.platform) attachment.currentPlatform=null;
        }
        if(t.movingPlatformObj) Object.Destroy(t.movingPlatformObj);
        if(t.oneTimePlatformObj) Object.Destroy(t.oneTimePlatformObj);
        var c=t.conveyor;
        if(c)
        {
            foreach(int task in c.Tasks) TimeManager.Timer.DeleteTimeTask(task);
            c.Tasks.Clear();
            var tween=AccessTools.Field(typeof(ConveyorManager),"m_SpeedTween");
            if(tween.GetValue(c) is Tween speedTween) speedTween.Kill(false);
            tween.SetValue(c,null);
            c.CurSpeed=0;
            (c.Time1,c.Time2,c.DefaultAcce,c.StopAcce)=t.original;
        }
        if(t.createdConveyor)
        {
            // Start registers four static event handlers. Destroying the component leaves those delegates alive.
            void RemoveHandler(string name,string method)
            {
                var callback=AccessTools.MethodDelegate<Func<object[],object>>(AccessTools.Method(typeof(ConveyorManager),method),c);
                EventMgr.UnRegisterEvent(name,callback);
            }
            RemoveHandler("传送带速度","Speed");
            RemoveHandler("传送带反转","Turn");
            RemoveHandler("停止传送带","Close");
            RemoveHandler("当前传送带速度","CurSpeedEvent");
            if(ConveyorManager.Instance==c) ConveyorManager.Instance=null;
            Object.Destroy(t.createdConveyor);
        }
        GameInput.Apply(new GameInput {MouseAim=true});
        terrain=new();
        terrainFailure=null;
    }
}
#endif
