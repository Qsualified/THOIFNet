using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// Use the game's persistent overlay and its own fade masks. Only the host
// needs to hold Hide while the native procedure is still creating the scene.
[HarmonyPatch]
internal sealed class CoopLoadingPanel : MonoBehaviour
{
    private LoadingPanel panel = null!;
    private Animator? animationController;
    private AnimatorUpdateMode originalMode;
    private float hideDeadline;
    private bool releasing;

    [HarmonyPatch(typeof(LoadingPanel), "DelayShow"), HarmonyPrefix]
    private static void Show(LoadingPanel __instance)
    {
        if (!CoopSession.Active || !CoopSession.Host || __instance.gameObject.activeSelf ||
            __instance.Type < 0 || __instance.Type >= __instance.transform.childCount) return;
        if (!__instance.TryGetComponent<CoopLoadingPanel>(out var view))
            view = __instance.gameObject.AddComponent<CoopLoadingPanel>();
        view.panel = __instance;
        view.enabled = true;
        if (__instance.transform.GetChild(__instance.Type).TryGetComponent<Animator>(out var animator))
        {
            view.animationController = animator;
            view.originalMode = animator.updateMode;
            animator.updateMode = AnimatorUpdateMode.UnscaledTime;
        }
    }

    // OnSceneLoadCompleteAsync requests Hide just after starting the procedure.
    // BattleManager.OnEnterAsync still has to load/spawn the player. Never wait
    // for remote readiness or the return coroutine (which waits for Hide).
    private static bool WaitingForScene()
    {
        // Leaving holds Starting until the menu is visible. Waiting on it here
        // makes DelayHide raise SceneMask *after* MainMenuPanel has cleared it.
        if (!CoopSession.Active || CoopSession.Unsafe || Plugin.Instance.LeavingRoom ||
            NetworkSession.Instance is not { Connected:true })
            return false;
        if (CoopSession.CampScene is HeroRun run)
            return !run.Leaving && (!run.CampWork.IsCompleted || !run.CampEntered ||
                (run.RestoringCamp ? ActorContexts.Actors.Count != 2 : CoopSession.Starting));
        return CoopSession.Starting || CoopSession.Mode == CoopMode.BossBattle && !Boss.Instance;
    }

    [HarmonyPatch(typeof(LoadingPanel), nameof(LoadingPanel.Hide)), HarmonyPrefix]
    private static bool Hide(LoadingPanel __instance)
    {
        if (!CoopSession.Active || !CoopSession.Host || !__instance.isActiveAndEnabled || __instance.HideDuration ||
            !__instance.TryGetComponent<CoopLoadingPanel>(out var view) || !view.enabled ||
            view.releasing || !WaitingForScene()) return true;
        if (view.hideDeadline == 0) view.hideDeadline = Time.realtimeSinceStartup + 5f;
        return false;
    }

    private void LateUpdate()
    {
        if (hideDeadline == 0 || Time.realtimeSinceStartup < hideDeadline && WaitingForScene()) return;
        hideDeadline = 0;
        releasing = true;
        panel.Hide();
    }

    private void OnDisable()
    {
        if (animationController) animationController!.updateMode = originalMode;
        animationController = null;
        hideDeadline = 0;
        releasing = false;
        enabled = false;
    }
}
