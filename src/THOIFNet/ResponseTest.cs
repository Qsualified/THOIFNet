using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

internal static class ResponseTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetCommandLineArgs().Contains("--thoifnet-responsetest");
    internal static readonly bool RedundantOnly=Enabled && Environment.GetEnvironmentVariable("THOIFNET_RESPONSE_REDUNDANT_ONLY")=="1";
    internal static readonly int Taps=int.Parse(Environment.GetEnvironmentVariable("THOIFNET_RESPONSE_TAPS")??"100");
    private static Spine.Skeleton? expected;
    private static readonly List<object> poses=new List<object>();
    internal static void VerifyPose(Spine.Unity.SkeletonAnimation rig,string animation,float time,uint edge)
    {
        expected ??= new Spine.Skeleton(rig.Skeleton.Data);
        expected.SetToSetupPose();var clip=rig.Skeleton.Data.FindAnimation(animation);
        clip.Apply(expected,0,time,true,null,1,Spine.MixBlend.Setup,Spine.MixDirection.In);
        float error=0;var checkedBones=0;
        foreach(var timeline in clip.Timelines)
            if(timeline is Spine.RotateTimeline rotation)
            {var i=rotation.BoneIndex;error=Mathf.Max(error,Mathf.Abs(Mathf.DeltaAngle(expected.Bones.Items[i].Rotation,rig.Skeleton.Bones.Items[i].Rotation)));checkedBones++;}
        var mesh=rig.GetComponent<MeshFilter>().sharedMesh;var renderer=rig.GetComponent<Renderer>();
        var center=Camera.main.WorldToViewportPoint(renderer.bounds.center);
        if(checkedBones==0 || error>1 || mesh==null || mesh.vertexCount==0 || rig.Skeleton.A<=0 || !renderer.enabled || !rig.gameObject.activeInHierarchy || center.z<=0 || center.x<0 || center.x>1 || center.y<0 || center.y>1)
            throw new InvalidOperationException("Dash was submitted without its actual visible bone pose: "+animation+" error="+error+" bones="+checkedBones+" viewport="+center);
        poses.Add(new {Tap=sent,Edge=edge,Animation=animation,Time=time,RotationError=error,CheckedBones=checkedBones,Vertices=mesh.vertexCount,Viewport=center.ToString()});
    }
    private static int sent,prelude;
    private static float preludeStart=-1,longStart;
    private static bool airCaptured;
    private static float nextProgress;
    private static float nextTap,moveUntil;
    internal static GameInput Input(NetworkSession session)
    {
        var input=new GameInput {MouseAim=true,MouseWorld=session.World.BossPosition};
        if(Time.realtimeSinceStartup>=nextProgress) {nextProgress=Time.realtimeSinceStartup+10;Plugin.Log.LogInfo("RESPONSETEST client progress prelude="+prelude+" sent="+sent+" "+JsonConvert.SerializeObject(session.Prediction.Diagnostics));}
        if(!session.Prediction.Ready || session.World.ReceivedSnapshots<250) return input;
        if(preludeStart<0) preludeStart=Time.realtimeSinceStartup;
        var elapsed=Time.realtimeSinceStartup-preludeStart;
        if(elapsed<2)
        {
            input.Jump=elapsed<.06f?1:0;input.Sprint=elapsed>=.18f && elapsed<.7f?1:0;
            if(elapsed>=.18f && !airCaptured) {airCaptured=true;Plugin.Instance.StartCoroutine(CaptureAir());}
            GameInput.Apply(input);return input;
        }
        if(prelude==0 && session.Prediction.CanSprint) {prelude=1;longStart=Time.realtimeSinceStartup;}
        if(prelude<2)
        {
            input.Right=1;input.Sprint=prelude==1 && Time.realtimeSinceStartup-longStart<.45f?1:0;
            GameInput.Apply(input);
            if(prelude==1 && Time.realtimeSinceStartup-longStart>1 && session.Prediction.CanSprint) prelude=2;
            return input;
        }
        input.Shoot=sent<Taps?1:0;
        if(sent<Taps && session.Prediction.CanSprint && Time.realtimeSinceStartup>=nextTap)
        {
            var right=sent%2==0;
            input.Left=right?0:1;input.Right=right?1:0;
            GameInput.Apply(input);session.Inputs.TestTap(input);
            sent++;nextTap=Time.realtimeSinceStartup+1.1f;moveUntil=Time.realtimeSinceStartup+.25f;
            if(sent==1 || sent==50 || sent==100) Plugin.Instance.StartCoroutine(Capture(sent));
        }
        if(Time.realtimeSinceStartup<moveUntil) {input.Left=(sent-1)%2==0?0:1;input.Right=1-input.Left;}
        GameInput.Apply(input);
        return input;
    }
    private static IEnumerator CaptureAir()
    {
        yield return new WaitForSecondsRealtime(.18f);
        for(var i=0;i<6;i++)
        {
            yield return new WaitForEndOfFrame();ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"air-"+i+".png"));
            yield return new WaitForSecondsRealtime(.08f);
        }
        for(var i=0;i<3;i++)
        {
            yield return new WaitForSecondsRealtime(.4f);yield return new WaitForEndOfFrame();
            Diagnostics.Capture("air-exit-"+i+".json");ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"air-exit-"+i+".png"));
        }
    }
    private static IEnumerator Capture(int tap)
    {
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"dash-"+tap+".png"));
        for(var frame=1;frame<=6;frame++)
        {
            yield return new WaitForSecondsRealtime(.02f);yield return new WaitForEndOfFrame();
            ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"dash-"+tap+"-"+(frame*20)+"ms.png"));
        }
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
        var until=Time.realtimeSinceStartup+(Taps<100?35:170);var nextProgressAt=0f;var capturedAir=false;
        while((session.AcceptedSprints<Taps+1 || session.AcceptedFlights<1) && Time.realtimeSinceStartup<until && session.Connected)
        {
            foreach(var actor in ActorContexts.Actors) using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.Energy=actor.Player.MaxEnergy;}
            Boss.Instance.InvincibleTime=99999;
            if(session.AcceptedFlights>0 && !capturedAir) {capturedAir=true;Plugin.Instance.StartCoroutine(CaptureAir());}
            if(Time.realtimeSinceStartup>=nextProgressAt) {nextProgressAt=Time.realtimeSinceStartup+10;Plugin.Log.LogInfo("RESPONSETEST host progress sprint="+session.AcceptedSprints+" fly="+session.AcceptedFlights+" "+JsonConvert.SerializeObject(ActionDiagnostics.Current));}
            yield return null;
        }
        yield return new WaitForSecondsRealtime(2);
        if(session.AcceptedSprints!=Taps+1 || session.AcceptedFlights!=1 || session.RejectedSprints!=0 || session.AppliedEdges!=Taps*2+8)
            throw new InvalidOperationException("RESPONSETEST host missed or duplicated a short press: "+JsonConvert.SerializeObject(session.Report));
        ConcurrentSprintTest.Verify();
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"response.json"),JsonConvert.SerializeObject(session.Report,Formatting.Indented));
        Plugin.Log.LogInfo("RESPONSETEST HOST PASS accepted="+session.AcceptedSprints+" flights="+session.AcceptedFlights+" rejected="+session.RejectedSprints+" edges="+session.AppliedEdges+" redundantOnly="+RedundantOnly);
        CoopSession.Complete(true);
    }
    internal static void Verify(NetworkSession session)
    {
        var prediction=session.Prediction;
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"dash-poses.json"),JsonConvert.SerializeObject(poses,Formatting.Indented));
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"response.json"),JsonConvert.SerializeObject(session.Report,Formatting.Indented));
        if(poses.Count!=Taps+1) throw new InvalidOperationException("Dash bone/mesh proof is incomplete");
        if(sent!=Taps || prediction.PredictedSprints!=Taps+1 || prediction.RenderedSprints!=Taps+1 || prediction.RejectedSprints!=0 || session.Inputs.AcknowledgedEdges!=Taps*2+8 || prediction.FeedbackP95Ms>50)
            throw new InvalidOperationException("RESPONSETEST guest feedback failed: "+JsonConvert.SerializeObject(session.Report));
        Plugin.Log.LogInfo("RESPONSETEST CLIENT PASS taps="+sent+" feedbackP95Ms="+prediction.FeedbackP95Ms);
    }
}

[HarmonyLib.HarmonyPatch(typeof(PlayerNormal),"SprintD")]
internal static class ConcurrentSprintTest
{
    private static bool injected;
    internal static readonly bool Requested=Environment.GetEnvironmentVariable("THOIFNET_RESPONSE_CONCURRENT")=="1";
    private static bool primaryEntered, buffered;
    internal static void Capture(CoopActor actor)
    {
        if(!ResponseTest.Enabled || !Requested || !injected || actor.Id!=1 || Player.CurrentState.State!=State.Sprint) return;
        primaryEntered=true;Plugin.Log.LogInfo("RESPONSETEST concurrent P1 entered actual Sprint state");
    }
    internal static void Verify()
    {
        if(Requested && (!injected || !primaryEntered)) throw new InvalidOperationException("Concurrent P1 sprint never entered its actual state");
        if(Requested && !buffered) throw new InvalidOperationException("Missing P2 sprint during cooldown");
    }
    private static void Prefix(PlayerSprint ___m_Sprint)
    {
        if(!ResponseTest.Enabled || !Requested || !CoopSession.Host || ActorContexts.Current?.Id!=2 || !Player.IsGround || InputMgr.JumpDown) return;
        if(injected)
        {
            if(buffered) return;
            buffered=true;
            // The next ground tap must survive a cooldown shorter than the native buffer.
            ___m_Sprint.SprintCD=___m_Sprint.SprintDataSetting.InputBufferTime/3;
            Plugin.Log.LogInfo($"RESPONSETEST P2 tap with {___m_Sprint.SprintCD:F3}s cooldown left");
            return;
        }
        injected=true;
        var first=ActorContexts.Actors[0];
        using(first.Enter())
        {
            var block=SprintRules.Block(first);
            if(block!=InputBlock.None) throw new InvalidOperationException("Concurrent P1 input fixture is blocked: "+block);
            GameInput.Apply(new GameInput {Right=1,Sprint=1});
            GameInput.Apply(default);
        }
        Plugin.Log.LogInfo("RESPONSETEST concurrent P1/P2 sprint, shared debounce="+BaseMonoSingleTon<GameManager>.Instance.CantOpen);

    }
}
#endif
