using System;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

// Test-only trace for the guest battle-exit hang (STAB-007). Enabled only in an isolated run with
// THOIFNET_EXIT_TRACE=1; it never changes game state and reads the native main menu through its
// private m_Instance field so a trace can never create the panel it is supposed to observe.
internal static class BattleExitTraceTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_EXIT_TRACE")=="1";
    // The captured guest log had a Pause(true) arrive right behind the Prepare of epoch 3. Replaying
    // that one wire fault is opt-in on top of the trace, so a plain trace run stays untouched.
    internal static readonly bool LatePause=Enabled && Environment.GetEnvironmentVariable("THOIFNET_EXIT_LATE_PAUSE")=="1";
    private static readonly AccessTools.FieldRef<MainMenuPanel,int> step=AccessTools.FieldRefAccess<MainMenuPanel,int>("m_Step");
    private static readonly AccessTools.FieldRef<PanelBase,bool> showDuration=AccessTools.FieldRefAccess<PanelBase,bool>("m_ShowDuration");
    private static readonly FieldInfo? menuInstance=AccessTools.Field(typeof(MainMenuPanel),"m_Instance");

    // Never calls MainMenuPanel.Instance: that getter instantiates the panel when it is missing,
    // which would both change the state under test and hide a genuinely missing page.
    private static MainMenuPanel? NativeMenu()=>menuInstance?.GetValue(null) as MainMenuPanel;

    internal static void Trace(string stage)
    {
        if(!Enabled) return;
        Plugin.Log.LogInfo("EXITTRACE "+stage+" | "+Snapshot());
    }

    // Sparse-wait signature for CoopSession.Leave: it must observe the same two facts the wait
    // depends on (native menu usable, battle scene still active) without creating the menu.
    internal static string MenuWaitState()
    {
        var menu=NativeMenu();
        var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        return (menu==null?"menu=missing":"menu=present")
            +(menu!=null && menu.gameObject.activeInHierarchy?"/hierarchy":"/inactive")
            +" battleScene="+BattleScene(scene);
    }

    private static bool BattleScene(UnityEngine.SceneManagement.Scene scene)=>scene.IsValid() && scene.name==EncounterCatalog.Level.sceneId;

    private static string Snapshot()
    {
        var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        var network=NetworkSession.Instance;
        var menu=NativeMenu();
        var builder=new StringBuilder(320);
        builder.Append("frame=").Append(Time.frameCount);
        builder.Append(" realtime=").Append(Time.realtimeSinceStartup.ToString("F3"));
        builder.Append(" time=").Append(Time.time.ToString("F3"));
        builder.Append(" timeScale=").Append(Time.timeScale.ToString("F2"));
        builder.Append(" role=").Append(CoopSession.Active?(CoopSession.Host?"host":"guest"):"none");
        builder.Append(" epoch=").Append(network==null?"-":network.Epoch.ToString());
        builder.Append(" scene=").Append(scene.IsValid()?"valid":"invalid").Append(scene.isLoaded?"/loaded":"/unloaded").Append(" name=").Append(scene.name);
        if(CoopSession.Active)
        {
            // The active scene can already be the menu while the configured battle scene is still
            // loaded underneath; only the by-name lookup separates those two cases. Named apart from
            // MenuWaitState's battleScene=, which asks whether the ACTIVE scene is the battle scene.
            var battle=UnityEngine.SceneManagement.SceneManager.GetSceneByName(EncounterCatalog.Level.sceneId);
            builder.Append(" battleSceneLoaded=").Append(battle.IsValid()?(battle.isLoaded?"loaded":"unloaded"):"missing");
        }
        builder.Append(" nativeMenu=").Append(menu==null?"missing":"present");
        if(menu!=null)
        {
            builder.Append(" self=").Append(menu.gameObject.activeSelf?"on":"off").Append(menu.gameObject.activeInHierarchy?"/hierarchy":"/inactive");
            builder.Append(" step=").Append(step(menu));
            builder.Append(" showDuration=").Append(showDuration(menu)?"true":"false");
            builder.Append(" path=").Append(Path(menu.transform));
            var parent=menu.transform.parent;
            builder.Append(" parent=").Append(parent==null?"none":parent.name+(parent.gameObject.activeSelf?"(on)":"(off)")+(parent.gameObject.activeInHierarchy?"/hierarchy":"/inactive"));
        }
        builder.Append(" coop=").Append(CoopSession.Active?"active":"inactive").Append(CoopSession.Starting?"/starting":"/idle").Append(CoopSession.Unsafe?"/UNSAFE":"/safe");
        builder.Append(" inBattle=").Append(network!=null && network.InBattle?"true":"false");
        builder.Append(" selecting=").Append(network!=null && network.Lobby.Selecting?"true":"false");
        builder.Append(" encounter=").Append(Page(EncounterUI.Instance!=null,EncounterUI.Instance!=null && EncounterUI.Instance.Built));
        builder.Append(" equipment=").Append(Page(EquipmentUI.Instance!=null,EquipmentUI.Instance!=null && EquipmentUI.Instance.Built));
        return builder.ToString();
    }

    private static string Page(bool exists,bool built)=>exists?(built?"present/built":"present/building"):"none";

    private static string Path(Transform transform)
    {
        var path=transform.name;
        for(var current=transform.parent;current!=null;current=current.parent) path=current.name+"/"+path;
        return path;
    }
}

// Native scene procedure: entering MainPanelScenePrucedure schedules MainMenuPanel.Show() on the
// scaled TimeManager timer (550 ms of Time.time). Logging the clock and the menu's existence here
// is what separates "the scaled timer never fired" from "the page itself is missing".
[HarmonyPatch(typeof(MainPanelScenePrucedure),nameof(MainPanelScenePrucedure.OnEnter))]
internal static class ExitTraceMainPanelEnter
{
    // Unpatched unless the trace is armed: these are native menu entry points, so an accidental
    // patch in a plain test run would change the very timing the trace is meant to observe.
    [HarmonyPrepare]
    private static bool Prepare()=>BattleExitTraceTest.Enabled;
    private static void Prefix()=>BattleExitTraceTest.Trace("native MainPanelScenePrucedure.OnEnter before schedule");
    private static void Postfix()=>BattleExitTraceTest.Trace("native MainPanelScenePrucedure.OnEnter after schedule");
}

// Show() is the step that queues DelayShow; it returns early when the object is already active or
// ShowDuration is set, so both values are logged with the same snapshot.
[HarmonyPatch(typeof(MainMenuPanel),nameof(MainMenuPanel.Show))]
internal static class ExitTraceMainMenuShow
{
    [HarmonyPrepare]
    private static bool Prepare()=>BattleExitTraceTest.Enabled;
    private static void Prefix()=>BattleExitTraceTest.Trace("native MainMenuPanel.Show entered");
    private static void Postfix()=>BattleExitTraceTest.Trace("native MainMenuPanel.Show returned");
}

// DelayShow() is where the panel really becomes visible and Step0 runs. A logged Show with no
// DelayShow is the "timer ran but the page never painted" case.
[HarmonyPatch(typeof(MainMenuPanel),"DelayShow")]
internal static class ExitTraceMainMenuDelayShow
{
    [HarmonyPrepare]
    private static bool Prepare()=>BattleExitTraceTest.Enabled;
    private static void Prefix()=>BattleExitTraceTest.Trace("native MainMenuPanel.DelayShow entered");
    private static void Postfix()=>BattleExitTraceTest.Trace("native MainMenuPanel.DelayShow returned");
}
#endif
