using System;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;

namespace THOIFNet;

internal static class HeroConfirmation
{
    private static readonly AccessTools.FieldRef<DynamicPanel,Tween> frameTween=
        AccessTools.FieldRefAccess<DynamicPanel,Tween>("FrameTween");
    private static readonly AccessTools.FieldRef<DynamicPanel,Tween> maskTween=
        AccessTools.FieldRefAccess<DynamicPanel,Tween>("MaskTween");
    private static readonly AccessTools.FieldRef<DynamicPanel,float> oldTimeScale=
        AccessTools.FieldRefAccess<DynamicPanel,float>("OldTimeScale");
    private static DynamicPanel? owner;

    internal static void Show(string key,Action<bool> reply,params object[] args)
    {
        Show(100039,reply);
        var label=DynamicPanel.Instance.ComfirmTip;
        label.transId=0;
        label.UpdateTrans(Array.Empty<TransContent>());
        label.text=CoopText.Get(key,args);
    }

    internal static void Show(int text,Action<bool> reply)
    {
        var panel=DynamicPanel.Instance;
        panel.ShowComfirm(text,()=>{});
        owner=panel;
        frameTween(panel).SetUpdate(true);
        maskTween(panel).SetUpdate(true);

        var nativeYes=panel.A;
        var nativeNo=panel.B;
        bool closing=false;
        void Answer(bool accepted,UnityAction dismiss)
        {
            if(closing) return;
            closing=true;
            oldTimeScale(panel)=Time.timeScale;
            dismiss();
            maskTween(panel).SetUpdate(true);
            var fade=frameTween(panel).SetUpdate(true);
            // The native completion releases ExistFrame. Capture and publish the
            // choice after that, including when it closes the shop or changes scene.
            fade.onComplete+=()=>
            {
                owner=null;
                panel.ComfrimYesBtn.onClick.RemoveAllListeners();
                panel.ComfirmNoBtn.onClick.RemoveAllListeners();
                reply(accepted);
            };
        }
        panel.A=()=>Answer(true,nativeYes);
        panel.B=()=>Answer(false,nativeNo);
        panel.ComfrimYesBtn.onClick.RemoveAllListeners();
        panel.ComfirmNoBtn.onClick.RemoveAllListeners();
        panel.ComfrimYesBtn.onClick.AddListener(panel.A);
        panel.ComfirmNoBtn.onClick.AddListener(panel.B);
    }

    internal static bool HandleInput(string action)
    {
        var panel=owner;
        if (!panel || action is not ("South" or "East" or "Start")) return false;
        // Keep the bound action with this frame, including when a second input
        // arrives while the first confirmation is fading out.
        if (panel!.BtnClickCD<99999f)
        {
            var answer=action=="South"?panel.A:panel.B;
            answer?.Invoke();
        }
        return true;
    }

    internal static void Close()
    {
        if(owner is not DynamicPanel panel || !panel) return;
        owner=null;
        panel.ClearTasks();
        panel.A=panel.B=null;
        panel.ComfrimYesBtn.onClick.RemoveAllListeners();
        panel.ComfirmNoBtn.onClick.RemoveAllListeners();
        frameTween(panel).Kill();
        maskTween(panel).Kill();
        panel.Comfirm.SetActive(false);
        panel.Mask.gameObject.SetActive(false);
        panel.ExistFrame=false;
        panel.BtnClickCD=0;
    }
}
