using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Scenes = UnityEngine.SceneManagement.SceneManager;
using static THOIFNet.HeroPhase6ObsTest;

namespace THOIFNet;

internal static class HeroLoadingObservationTest
{
    private static readonly AccessTools.FieldRef<LoadingPanel,bool> waiting =
        AccessTools.FieldRefAccess<LoadingPanel,bool>("m_WaitingForActivation");

    internal static bool DeclarationVisible => PausePanel.m_Instance && PausePanel.m_Instance.XuanYan &&
        PausePanel.m_Instance.XuanYan.activeInHierarchy;
    internal static int ReturnFrames { get; private set; }
    internal static int OverlapFrames { get; private set; }

    internal static void Start()
    {
        if (Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_PARITY") is "camp" or "marisa")
            Plugin.Instance.StartCoroutine(Observe());
    }

    // Inspect completed frames only. A queued Show can survive a scene change
    // without ever activating the panel, so a swap is also evidence of a load.
    private static IEnumerator Observe()
    {
        var end = new WaitForEndOfFrame();
        var scene = Scenes.GetActiveScene().handle;
        int index = 0, visible = 0;
        bool watching = false, pending = false, entered = false, exiting = false, ready = false, host = false;
        float start = 0, swap = 0, hide = 0, closed = 0;
        while (true)
        {
            yield return end;
            var next = Scenes.GetActiveScene();
            bool changed = scene != next.handle;
            scene = next.handle;
            if (!CoopSession.Active && !watching)
            {
                if (index != 0) yield break;
                continue;
            }
            var panel = LoadingPanel.Instance;
            if (!panel) continue;
            bool shown = panel.gameObject.activeInHierarchy;
            bool begin = !pending && (shown || waiting(panel));
            pending = shown || waiting(panel);
            float now = Time.realtimeSinceStartup;
            if (closed > 0 && (begin || !UIMgr.Instance.SceneMask.isActiveAndEnabled &&
                !UIMgr.Instance.PanelFadeMask.isActiveAndEnabled || now - closed > 2))
            {
                Sample("uncovered", !begin);
                closed = 0;
            }
            if (!watching)
            {
                if (!begin && !changed) continue;
                if (++index > 3) yield break;
                watching = true;
                host = CoopSession.Host;
                visible = 0;
                entered = exiting = ready = false;
                start = now;
                hide = swap = 0;
                Sample("begin", false);
            }
            if (shown) visible++;
            if (index == 3 && shown)
            {
                ReturnFrames++;
                if (DeclarationVisible) OverlapFrames++;
            }
            if (changed)
            {
                swap = now;
                Sample("swap", true);
            }
            if (!entered && shown && swap == 0 && now - start >= .25f)
            {
                entered = true;
                Sample("enter", true);
            }
            if (!ready && swap > 0 && !CoopSession.Starting)
            {
                ready = true;
                Sample("ready", false);
            }
            if (shown && panel.HideDuration && hide == 0) hide = now;
            if (!exiting && shown && hide > 0 && now - hide >= .08f)
            {
                exiting = true;
                Sample("exit", true);
            }
            if (!CoopSession.Active || !shown && (visible > 0 || swap > 0 && now - swap >= 1))
            {
                Sample("closed", false);
                closed = now;
                watching = false;
            }

            void Sample(string step, bool capture)
            {
                var canvas = panel.GetComponentInParent<Canvas>(true)?.rootCanvas;
                var actor = panel.Type >= 0 && panel.Type < panel.transform.childCount
                    ? panel.transform.GetChild(panel.Type) : null;
                var anim = actor ? actor!.GetComponent<Animator>() : null;
                var state = anim && anim!.isActiveAndEnabled && anim.runtimeAnimatorController && anim.layerCount > 0
                    ? anim.GetCurrentAnimatorStateInfo(0) : default;
                var main = Camera.main;
                var ui = UIMgr.Instance;
                bool stacked = main && main.TryGetComponent<UniversalAdditionalCameraData>(out var camera) &&
                    camera.renderType == CameraRenderType.Base &&
                    camera.cameraStack?.Contains(BaseMonoSingleTon<GameManager>.Instance.UiCamera) == true;
                var run = CoopSession.Hero;
                Record("loadFrame", new {
                    index, host, step, next.name, elapsed = now - start, visible, shown, panel.Type, DeclarationVisible,
                    queued = waiting(panel), panel.HideDuration, canvas = canvas?.renderMode.ToString(), order = canvas?.sortingOrder,
                    alpha = panel.GetComponent<CanvasGroup>()?.alpha, child = actor?.gameObject.activeInHierarchy,
                    state.fullPathHash, state.normalizedTime, main = main ? main.gameObject.scene.name : null,
                    stacked, mask = ui.SceneMask.isActiveAndEnabled ? ui.SceneMask.color.a : 0,
                    fade = ui.PanelFadeMask.isActiveAndEnabled ? ui.PanelFadeMask.color.a : 0, Time.timeScale,
                    CoopSession.Starting, level = run?.Level, camp = run?.CampEntered, work = run?.CampWork.IsCompleted
                });
                if (capture && (host || index == 3 && step == "swap")) Preview($"load-{index:00}-{step}.jpg");
            }
        }
    }

    private static void Preview(string name)
    {
        var frame = ScreenCapture.CaptureScreenshotAsTexture();
        var previous = RenderTexture.active;
        var target = RenderTexture.GetTemporary(480, 270);
        var small = new Texture2D(480, 270, TextureFormat.RGB24, false);
        try
        {
            Graphics.Blit(frame, target);
            RenderTexture.active = target;
            small.ReadPixels(new Rect(0, 0, 480, 270), 0, 0);
            small.Apply();
            File.WriteAllBytes(Path.Combine(Plugin.SaveDirectory, name), small.EncodeToJPG(84));
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            UnityEngine.Object.Destroy(small);
            UnityEngine.Object.Destroy(frame);
        }
    }
}
