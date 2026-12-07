using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace THOIFNet;

// Replays the R19 transition against a completed, isolated second-task save.
// The native observation mode installs only this explicitly requested cleanup.
internal static class HeroRetryOrderTest
{
    private static PatrolMoveAI[] tracking = Array.Empty<PatrolMoveAI>();
    private static Player previous = null!;
    private static int retired;

    internal static void Retire()
    {
        if (tracking.Length == 0) throw new InvalidOperationException("No old patrol in retry sample");
        foreach (var ai in tracking)
        {
            var target = TargetBuffer.TargetTransStack[ai.Target].Peek();
            Plugin.Log.LogInfo($"HERO retry AI frame={Time.frameCount} id={ai.GetInstanceID()} name={ai.name} target={ai.Target} top={target.GetInstanceID()} oldPlayer={previous.GetInstanceID()}");
        }
        HeroRun.StopTracking();
        if (tracking.Any(ai => ai.isActiveAndEnabled)) throw new InvalidOperationException("Old AI still running");
        retired = Time.frameCount;
    }

    internal static IEnumerator Observe()
    {
        while (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "MainPanel" ||
               !MainMenuPanel.Instance.gameObject.activeInHierarchy || LoadingPanel.Instance.gameObject.activeInHierarchy) yield return null;
        var gm = BaseMonoSingleTon<GameManager>.Instance;
        gm.HeroModeSetting(-1, false);
        if (!Player.Data.Continue || Player.Data.CurTaskID != 10001)
            throw new InvalidOperationException("Expected a second-task Hero save (R03)");
        Player.Data.CurData3 = 1;
        MainMenuPanel.Instance.Hide();
        DataMgr.RealNextLevel();
        while (!Player.Instance || !Boss.Instance || Player.CurrentState?.State != State.Normal ||
               !UnityEngine.Object.FindObjectsByType<PatrolMoveAI>(FindObjectsSortMode.None).Any())
            yield return null;
        tracking = UnityEngine.Object.FindObjectsByType<PatrolMoveAI>(FindObjectsSortMode.None);
        previous = Player.Instance;
        HeroModeFlowTest.SetAim(220);
        yield return null;
        yield return null;
        HeroModeFlowTest.SetAim(0);
        HeroModeFlowTest.SetAim(1);
        while (HeroModeFlowTest.Aiming) yield return null;
        HeroModeFlowTest.SetAim(180);
        Player.Data.CurData3 = 2;
        Player.Data.重开次数 = 1;
        gm.StartCoroutine(BaseSingleTon<BattleManager>.Instance.ReStart());
        while (previous || !Player.Instance || Player.CurrentState?.State != State.Normal ||
               GameObject.Find(HoreModeSettings.Instance.Data3s[2].EventPrefab.name + "(Clone)") == null)
            yield return null;
        if (HeroModeFlowTest.Aiming) throw new InvalidOperationException("Input still attached to rebuilt target");
        if (retired == 0 || tracking.Any(ai => ai))
            throw new InvalidOperationException("Old AI active after rebuild");
        Plugin.Log.LogInfo($"HERO RETRY ORDER PASS retired={retired} newFrame={Time.frameCount} newPlayer={Player.Instance.GetInstanceID()}");
        Application.Quit();
    }
}
