using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Spine.Unity;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal static class HeroCampStabilityTest
{
    private sealed class RigSample
    {
        internal string Name="";
        internal int Bones,Physics,Nodes,Frames,Vertices,ClipsInSetup;
        internal long Ticks,UpdateTicks,MeshTicks;
        internal float X,Y;
        internal readonly HashSet<string> Clips=new();
    }

    private static readonly Dictionary<Renderer,RigSample> rigs=new();
    private static readonly List<string> frames=new();
    internal static bool Sampling { get; private set; }
    internal static long RigUpdateTicks,RigMeshTicks;
    internal static bool NativeClipBuffers;

    internal static void MeasureRig(int variant,Renderer renderer,SkeletonAnimation rig,long ticks,long update,long mesh)
    {
        if(!rigs.TryGetValue(renderer,out var sample))
        {
            sample=new RigSample {Name=$"{variant}/{renderer.name}",Bones=rig.Skeleton.Bones.Count,
                Physics=rig.Skeleton.PhysicsConstraints.Count,Nodes=renderer.GetComponentsInChildren<Renderer>(true).Length,
                X=renderer.transform.position.x,Y=renderer.transform.position.y,
                ClipsInSetup=rig.Skeleton.Slots.Items.Take(rig.Skeleton.Slots.Count).Count(s=>s.Attachment is Spine.ClippingAttachment)};
            rigs.Add(renderer,sample);
        }
        sample.Frames++;
        sample.Ticks+=ticks;
        sample.UpdateTicks+=update;
        sample.MeshTicks+=mesh;
        sample.Vertices=Math.Max(sample.Vertices,renderer.GetComponent<MeshFilter>().sharedMesh?.vertexCount??0);
        sample.Clips.Add(rig.AnimationState.GetCurrent(0)?.Animation.Name??"");
    }

    internal static void MeasureFrame(float skeleton,int corrections,float correction,int starved)
    {
        var room=NetworkSession.Instance!;
        float p1=room.Host ? ActorContexts.Actors[0].Player.transform.position.x : 0;
        float p2=room.Host ? ActorContexts.Actors[1].Player.transform.position.x : room.World.CampViewer.x;
        var camera=Camera.main;
        var follow=CameraFollow.Instance;
        var walls=HeroCamp.Walls;
        float halfWidth=camera.orthographicSize*camera.aspect,center=(walls.z+walls.w)*.5f;
        float travel=Mathf.Max(0,(walls.w-walls.z)*.5f-halfWidth);
        float target=Mathf.Clamp(p2+follow.FollowOffset.x,center-travel,center+travel);
        float cameraError=room.Host?0:room.World.CameraError;
        float followError=room.Host?0:Mathf.Abs(target-follow.transform.position.x);
        var mask=UIMgr.Instance.SceneMask;
        float fade=mask.isActiveAndEnabled?mask.color.a:0;
        frames.Add(FormattableString.Invariant($"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\t{skeleton:R}\t{corrections}\t{correction:R}\t{starved}\t{p1:R}\t{p2:R}\t{cameraError:R}\t{room.World.EntityCount}\t{camera.transform.position.x:R}\t{halfWidth:R}\t{followError:R}\t{fade:R}"));
    }

    internal static IEnumerator Run(NetworkSession room,HeroRun run)
    {
        QualitySettings.vSyncCount=0;
        var benchmarkFps=Environment.GetEnvironmentVariable("THOIFNET_BENCHMARK_FPS");
        Application.targetFrameRate=IntegrationTest.Benchmark && benchmarkFps!=null?int.Parse(benchmarkFps):120;
        var camp=run.Camp;
        if(room.Host)
        {
            yield return HeroCampTest.Wait("actors",()=>room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready);
            HeroCampTest.Mark("stability-actors");
        }
        else yield return HeroCampTest.Wait("camp replicas",()=>HeroCampTest.Seen("stability-actors") && room.World.VisibleCampNpc && room.Prediction.Ready);
        string folder=Path.GetDirectoryName(Application.consoleLogPath)!;
        string startFile=Path.Combine(Path.GetTempPath(),"thoif-camp-start-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN"));
        if(room.Host)
        {
            yield return HeroCampTest.Wait("guest sample ready",()=>HeroCampTest.Seen("stability-guest-ready"));
            File.WriteAllText(startFile,(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+1000).ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            HeroCampTest.Mark("stability-guest-ready");
            yield return HeroCampTest.Wait("host sample ready",()=>File.Exists(startFile) && new FileInfo(startFile).Length>0);
        }
        long start=long.Parse(File.ReadAllText(startFile),CultureInfo.InvariantCulture);
        yield return new WaitUntil(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()>=start);
        Sampling=true;
        long trafficStart=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),lastTraffic=trafficStart;
        long startSent=room.SentBytes,startReceived=room.ReceivedBytes,lastSent=startSent,lastReceived=startReceived;
        int firstSnapshot=room.World.ReceivedSnapshots;
        double peakSend=0,peakReceive=0;
        var first=room.Host?ActorContexts.Actors[0]:null;
        int prior=-1;
        int duration=Environment.GetEnvironmentVariable("THOIFNET_CAMP_QUICK")=="1"?7000:70000;
        while(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-start<duration)
        {
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if(now-lastTraffic>=1000)
            {
                long sent=room.SentBytes,received=room.ReceivedBytes;
                peakSend=Math.Max(peakSend,(sent-lastSent)*.008/(now-lastTraffic));
                peakReceive=Math.Max(peakReceive,(received-lastReceived)*.008/(now-lastTraffic));
                lastSent=sent;lastReceived=received;lastTraffic=now;
            }
            int direction=(int)((now-start)/900)%2;
            if(prior!=direction)
            {
                var input=new GameInput{Left=direction,Right=1-direction,MouseAim=true};
                if(first!=null) {using(first.Enter()) GameInput.Apply(input);}
                else HeroCampTest.Input=input;
                prior=direction;
            }
            yield return null;
        }
        Sampling=false;
        var elapsed=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-trafficStart;
        Plugin.Log.LogInfo(FormattableString.Invariant($"CAMP MOVEMENT TRAFFIC windowMs={elapsed} sentMbps={(room.SentBytes-startSent)*.008/elapsed:F4} recvMbps={(room.ReceivedBytes-startReceived)*.008/elapsed:F4} peakSendMbps={peakSend:F4} peakRecvMbps={peakReceive:F4} snapshotsHz={(room.World.ReceivedSnapshots-firstSnapshot)*1000d/elapsed:F2}"));
        ActorMethodPatch.ReportProfile();
        if(first!=null) {using(first.Enter()) GameInput.Apply(default);}
        else HeroCampTest.Input=default;
        File.WriteAllLines(Path.Combine(folder,"camp-movement.tsv"),new[]{"unixMs\tskeletonMs\tcorrections\tcorrectionUnits\tstarved\tp1\tp2\tcameraError\tentities\tcameraX\tviewHalfWidth\tfollowError\tsceneFade"}.Concat(frames));
        File.WriteAllLines(Path.Combine(folder,"camp-rigs.tsv"),rigs.Values.Select(r=>
            FormattableString.Invariant($"{r.Name}\t{r.Bones}\t{r.Physics}\t{r.Nodes}\t{r.Frames}\t{Milliseconds(r.Ticks,r.Frames):F5}\t{Milliseconds(r.UpdateTicks,r.Frames):F5}\t{Milliseconds(r.MeshTicks,r.Frames):F5}\t{r.X:R}\t{r.Y:R}\t{r.Vertices}\t{r.ClipsInSetup}\t{string.Join("/",r.Clips)}")));
        if(!room.Host) VerifyClipMesh();

        if(room.Host)
        {
            var lift=Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
            foreach(var actor in ActorContexts.Actors)
            {
                actor.Player.transform.position=lift.transform.position+Vector3.right*(actor.Id==1?0:.4f);
            }
            run.Shared.看过难度选择界面提示=false;
            run.Shared.结束过一轮转斗=false;
            run.Shared.MaxLevel=0;
            camp.Act(1,CampAction.Wait);
            run.Trade.Request(TradeOp.Bag);
            HeroCampTest.Check(camp.Waiting==0 && camp.Bags==1,"opening the bag replaces own elevator readiness");
            run.Trade.Request(TradeOp.Close);
            camp.Act(1,CampAction.Wait);
            camp.Act(2,CampAction.Wait);
            HeroCampTest.Check(camp.Waiting==3,$"both use elevator (waiting={camp.Waiting}, bags={camp.Bags}, phase={camp.Phase})");
            yield return new WaitUntil(()=>LevelSelected.Instance.gameObject.activeInHierarchy && DynamicPanel.Instance.GetComponentInChildren<TC>());
            HeroCampTest.Mark("stability-host-tc");
            yield return new WaitUntil(()=>HeroCampTest.Seen("stability-guest-tc"));
            var popup=DynamicPanel.Instance.GetComponentInChildren<TC>();
            string key="勇者模式内容提示弹窗";
            Plugin.Log.LogInfo($"HERO CAMP tutorial key={key} path={DataMgr.AssetPathDic[key]} clone={popup.name}");
            while(popup)
            {
                if(!popup.CloseBtn || popup.CloseBtn.gameObject.activeInHierarchy) popup.CloseInternal(1);
                else popup.PageDownOrUpInternal(1);
                yield return null;
            }
            HeroCampTest.Check(LevelSelected.Instance.gameObject.activeInHierarchy && room.Connected,"first tutorial closed into level selection");
            yield return new WaitUntil(()=>HeroCampTest.Seen("stability-guest-tc-closed"));
            EventMgr.ExecuteEvent(EventName.ShowTC,new object[]{key});
            yield return new WaitUntil(()=>DynamicPanel.Instance.GetComponentInChildren<TC>());
            HeroCampTest.Mark("stability-disconnect");
        }
        else
        {
            yield return new WaitUntil(()=>HeroCampTest.Seen("stability-host-tc") && DynamicPanel.Instance.GetComponentInChildren<TC>() is TC tc &&
                tc.name.Contains("勇者模式内容提示",StringComparison.Ordinal) && tc.Target.sprite);
            HeroCampTest.Check(room.Connected && camp.GuestSelection is LevelSelected && camp.GuestSelection.gameObject.activeInHierarchy,
                "first elevator tutorial rendered on guest over native level selection");
            HeroCampTest.Mark("stability-guest-tc");
            yield return new WaitUntil(()=>!DynamicPanel.Instance.GetComponentInChildren<TC>());
            HeroCampTest.Mark("stability-guest-tc-closed");
            yield return new WaitUntil(()=>HeroCampTest.Seen("stability-disconnect") && DynamicPanel.Instance.GetComponentInChildren<TC>());
            Plugin.Instance.LeaveRoom();
        }
        yield return new WaitUntil(()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom && MainMenuPanel.Instance.gameObject.activeInHierarchy);
        HeroCampTest.Check(!LevelSelected.Instance.gameObject.activeInHierarchy && !RoomSelected.Instance.gameObject.activeInHierarchy &&
            !DialoguePanel.Instance.gameObject.activeInHierarchy && !DynamicPanel.Instance.GetComponentInChildren<TC>() &&
            !UIMgr.Instance.GetComponentsInChildren<NewPanelBase>().Any(p=>p is LevelSelected or RoomSelected) &&
            !UIMgr.Instance.GetComponentInChildren<DialoguePanel>(),"main menu has no level, room, dialogue or tutorial overlays");
        Plugin.Log.LogInfo("HERO CAMP PASS stability disconnect cleanup");
        Application.Quit();
    }
    private static double Milliseconds(long ticks,int frames)=>ticks*1000.0/System.Diagnostics.Stopwatch.Frequency/frames;

    private static void VerifyClipMesh()
    {
        var renderer=rigs.Single(p=>p.Value.Name=="3000/6").Key;
        var rig=renderer.GetComponent<SkeletonAnimation>();
        var filter=renderer.GetComponent<MeshFilter>();
        NativeClipBuffers=true;
        try {rig.LateUpdateMesh();}
        finally {NativeClipBuffers=false;}
        var native=filter.sharedMesh;
        var vertices=native.vertices;
        var uv=native.uv;
        var colors=native.colors32;
        var indices=Enumerable.Range(0,native.subMeshCount).Select(i=>native.GetIndices(i)).ToArray();
        var materials=renderer.sharedMaterials;
        rig.LateUpdateMesh();
        var optimized=filter.sharedMesh;
        HeroCampTest.Check(vertices.Length>0 && vertices.SequenceEqual(optimized.vertices) && uv.SequenceEqual(optimized.uv) &&
            colors.SequenceEqual(optimized.colors32) && materials.SequenceEqual(renderer.sharedMaterials) &&
            indices.Length==optimized.subMeshCount && indices.Select((index,i)=>index.SequenceEqual(optimized.GetIndices(i))).All(same=>same),
            $"merchant mesh matches native clipping ({vertices.Length} vertices, {indices.Length} submeshes)");
    }
}
