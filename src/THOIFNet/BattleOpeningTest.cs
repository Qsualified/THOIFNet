using System;
using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Spine.Unity;

namespace THOIFNet;

internal static class BattleOpeningTest
{
    private static readonly string? evidence=Environment.GetEnvironmentVariable("THOIFNET_FINAL_EVIDENCE");
    private static readonly SkeletonAnimation[] rigs=new SkeletonAnimation[2];
    private static long nativeReady;
    private static long localDisplaced;
    private static long remoteDisplaced;
    private static bool sawIntro;
    private static float inputAt;
    private static float remoteStart;
    private static float guestStart;
    private static long guestInput;
    private static bool guestSampled;
    private static bool measured;
    private static float guestRelease;
    internal static bool Complete=>evidence==null || measured;

    // Mono's Stopwatch starts from a process-local origin. Windows QPC is shared
    // by both isolated game processes on this machine.
    [DllImport("kernel32.dll")] private static extern int QueryPerformanceCounter(out long value);
    [DllImport("kernel32.dll")] private static extern int QueryPerformanceFrequency(out long value);
    private static long Timestamp() {QueryPerformanceCounter(out var value);return value;}

    internal static void Bind(int actor,SkeletonAnimation rig)
    {
        if(evidence==null) return;
        rigs[actor-1]=rig;
        if(actor!=2) return;
        guestSampled=false;
        foreach(var atlas in rig.skeletonDataAsset.atlasAssets)
        foreach(var material in atlas.Materials)
        {
            var texture=material.mainTexture;
            Plugin.Log.LogInfo($"OPENINGTEST atlas level={CoopSession.Hero?.Level} name={atlas.name} material={material.name} shader={material.shader.name} texture={texture.name} {texture.width}x{texture.height} srgb={texture.isDataSRGB}");
        }
    }

    private static bool Active(NetworkSession s)=>evidence!=null && !measured && CoopSession.Active && s.InBattle &&
        (HeroInteractionTest.Enabled && CoopSession.Hero?.Level>=0 || FrontendTest.Enabled && s.Epoch==1);

    internal static void Input(NetworkSession s,ref GameInput input)
    {
        if(Active(s) && rigs[1] || Time.realtimeSinceStartup<guestRelease) input.Right=1;
    }

    internal static void GuestReady(NetworkSession s,bool movable)
    {
        if(!Active(s) || !movable || !rigs[1] || guestSampled) return;
        guestStart=rigs[1].transform.position.x;
        guestSampled=true;
        Plugin.Log.LogInfo($"OPENINGTEST p2-ready ticks={Timestamp()}");
    }

    internal static void GuestInputSent(NetworkSession s,GameInput input)
    {
        if(!Active(s) || input.Right<=0 || guestInput!=0) return;
        guestInput=Timestamp();
        Plugin.Log.LogInfo($"OPENINGTEST p2-input ticks={guestInput}");
    }

    internal static void Tick(NetworkSession s)
    {
        if(!Active(s)) return;
        var hero=CoopSession.Hero;
        var opening=hero?.Camp.IntroSeen??RoundPresentation.Phase==RoundDisplay.Intro;
        if(opening && !sawIntro)
        {
            sawIntro=true;
            Plugin.Log.LogInfo($"OPENINGTEST intro ticks={Timestamp()}");
        }
        if(s.Host)
        {
            if(ActorContexts.Actors.Count!=2 || CoopSession.Starting) return;
            var first=ActorContexts.Actors[0];
            var second=ActorContexts.Actors[1];
            if(nativeReady==0 && CoopSession.NativeBattleControlsOpen)
            {
                nativeReady=Timestamp();
                inputAt=first.Player.transform.position.x;
                remoteStart=second.Player.transform.position.x;
                QueryPerformanceFrequency(out var frequency);
                Plugin.Log.LogInfo($"OPENINGTEST native ticks={nativeReady} frequency={frequency} intro={sawIntro} bossInCombat={Boss.Instance.InCombat} timer={BattlePanel.Instance.TimeStart}");
            }
            if(nativeReady!=0 && localDisplaced==0 && InputMgr.PlayerRight>0 && first.Player.PlayerMove.CurrentSpeed>.05f &&
                first.Player.transform.position.x>inputAt+.005f)
            {
                localDisplaced=Timestamp();
                GameInput.Apply(default);
                Plugin.Log.LogInfo($"OPENINGTEST p1 ticks={localDisplaced} dx={first.Player.transform.position.x-inputAt:F4}");
            }
            else if(localDisplaced==0)
                GameInput.Apply(new GameInput {Right=1,MouseAim=true});
            using(second.Enter())
                if(nativeReady!=0 && remoteDisplaced==0 && InputMgr.PlayerRight>0 && second.Player.PlayerMove.CurrentSpeed>.05f &&
                    Player.Rigidbody2D.linearVelocity.x>.05f && second.Player.transform.position.x>remoteStart+.005f)
                {
                    remoteDisplaced=Timestamp();
                    Plugin.Log.LogInfo($"OPENINGTEST p2-authority ticks={remoteDisplaced} dx={second.Player.transform.position.x-remoteStart:F4}");
                }
            measured=nativeReady!=0 && localDisplaced!=0 && remoteDisplaced!=0;
        }
        else if(guestSampled && rigs[1] && rigs[1].gameObject.activeInHierarchy && s.Prediction.Ready)
        {
            var x=rigs[1].transform.position.x;
            var dx=x-guestStart;
            guestStart=x;
            // The first movable snapshot can snap the replica from its loaded
            // origin to its spawn point. Count subsequent rendered movement.
            if(guestInput==0 || dx<=.005f || dx>2) return;
            localDisplaced=Timestamp();
            guestRelease=Time.realtimeSinceStartup+.12f;
            Plugin.Log.LogInfo($"OPENINGTEST p2-visible ticks={localDisplaced} dx={dx:F4}");
            measured=true;
        }
    }

    internal static IEnumerator Closeup(NetworkSession room,string scene)
    {
        if(evidence==null) yield break;
        var rig=rigs[1];
        var entry=Plugin.Instance.Config[new BepInEx.Configuration.ConfigDefinition("Visuals","PlayerMarkers")];
        var original=rig.skeletonDataAsset.atlasAssets[0].PrimaryMaterial;
        var tinted=rig.CustomMaterialOverride[original];
        bool verifyMarkers=Environment.GetEnvironmentVariable("THOIFNET_MARKER_EVIDENCE")!=null;
        var overlay=verifyMarkers?GameObject.Find(HeroInteractionTest.MarkerCanvasName).GetComponent<Canvas>():null;
        var arrows=overlay?overlay!.GetComponentsInChildren<Image>():Array.Empty<Image>();
        foreach(var mode in new[]{"Off","Arrow","Tint","ArrowAndTint"})
        {
            entry.SetSerializedValue(mode);
            var tint=mode is "Tint" or "ArrowAndTint";
            if(rig.CustomMaterialOverride.ContainsKey(original)!=tint ||
                tint && rig.CustomMaterialOverride[original]!=tinted ||
                rigs[0].CustomMaterialOverride.ContainsKey(original))
                throw new InvalidOperationException("P2 atlas override did not follow "+mode);
            if(verifyMarkers)
            {
                yield return new WaitForEndOfFrame();
                bool show=mode is "Arrow" or "ArrowAndTint";
                var current=overlay!.GetComponentsInChildren<Image>();
                HeroCampTest.Check(overlay!.enabled==show && overlay.transform.childCount==2 &&
                    current.Length==2 && arrows.Length==2 && current[0]==arrows[0] && current[1]==arrows[1],
                    "marker and atlas modes update within one frame, reusing marker graphics "+scene+" "+mode);
            }
        }
        Plugin.Log.LogInfo("OPENINGTEST atlas modes verified "+scene);
        if(verifyMarkers)
        {
            var font=DynamicPanel.Instance.NpcTip.font;
            for(int i=0;i<rigs.Length;i++)
            {
                var marker=(RectTransform)overlay!.transform.GetChild(i);
                var label=marker.GetComponentInChildren<Text>();
                var actor="P"+(i+1);
                var point=Camera.main.WorldToScreenPoint(rigs[i].transform.position);
                HeroCampTest.Check(label.text==actor && label.font==font && font.HasCharacter('P') &&
                    font.HasCharacter((char)('1'+i)) && Mathf.Abs(marker.anchoredPosition.x*overlay.scaleFactor-point.x)<.5f,
                    $"native font {font.name} and rendered anchor {actor} {scene}");
            }
            if(scene=="battle")
            {
                if(room.Host) ActorContexts.Actors[1].Dead=true;
                else room.World.Dead[1]=true;
                try
                {
                    PlayerMarkers.Present();
                    HeroCampTest.Check(overlay!.transform.GetChild(0).gameObject.activeSelf &&
                        !overlay.transform.GetChild(1).gameObject.activeSelf,"dead P2 marker hidden while P1 remains visible");
                }
                finally
                {
                    if(room.Host) ActorContexts.Actors[1].Dead=false;
                    else room.World.Dead[1]=false;
                }
                PlayerMarkers.Present();
            }
            yield break;
        }
        var camera=Camera.main;
        var position=camera.transform.position;
        var size=camera.orthographicSize;
        var renderCenter=rig.GetComponent<Renderer>().bounds.center;
        void Zoom(ScriptableRenderContext _,Camera renderingCamera)
        {
            if(renderingCamera!=camera) return;
            position=camera.transform.position;
            size=camera.orthographicSize;
            camera.transform.position=new Vector3(renderCenter.x,renderCenter.y,position.z);
            camera.orthographicSize=1.55f;
        }
        void Restore(ScriptableRenderContext _,Camera renderingCamera)
        {
            if(renderingCamera!=camera) return;
            camera.transform.position=position;
            camera.orthographicSize=size;
        }
        RenderPipelineManager.beginCameraRendering+=Zoom;
        RenderPipelineManager.endCameraRendering+=Restore;
        try
        {
            yield return new WaitForEndOfFrame();
            var frame=ScreenCapture.CaptureScreenshotAsTexture();
            try {File.WriteAllBytes(Path.Combine(evidence,(room.Host?"host":"guest")+"-"+scene+"-closeup.png"),frame.EncodeToPNG());}
            finally {UnityEngine.Object.Destroy(frame);}
        }
        finally
        {
            RenderPipelineManager.beginCameraRendering-=Zoom;
            RenderPipelineManager.endCameraRendering-=Restore;
        }
    }
}
