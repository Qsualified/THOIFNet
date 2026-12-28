using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using HarmonyLib;

#if THOIFNET_TEST

namespace THOIFNet;

// Explicit developer test flags are used only with an isolated save directory.
internal static class IntegrationTest
{
    internal static readonly bool Benchmark=Environment.GetCommandLineArgs().Contains("--thoifnet-benchmark");
    internal static readonly bool Flow=Environment.GetCommandLineArgs().Contains("--thoifnet-flowtest");
    private static readonly bool warningCaptureProbe=Environment.GetEnvironmentVariable("THOIFNET_WP0_WARNING_CAPTURE")=="1";

    internal static bool AutomaticCapture(string name,bool warning=false)
    {
        bool allowed=!(Benchmark || Wp0MeasurementTest.Enabled) ||
            (warning && Wp0MeasurementTest.Enabled && warningCaptureProbe);
        Wp0MeasurementTest.Event((allowed?"Capture.Scheduled:":"Capture.Suppressed:")+name);
        return allowed;
    }
    internal static void Check(bool condition,string message)
    {
        if(!condition) throw new InvalidOperationException("FLOWTEST failed: "+message);
        Plugin.Log.LogInfo("FLOWTEST PASS "+message);
    }

    internal static IEnumerator HostFlow(NetworkSession network)
    {
        yield return Ready();
        var first=ActorContexts.Actors[0];
        var second=ActorContexts.Actors[1];
        using(second.Enter()) second.Player.InvincibleTime=99999;
        // Stage changes can destroy the summon before its delayed animation starts.
        var skill=new GameObject("Delayed summon test").AddComponent<SummonSkillBase>();
        bool stale=false,control=false;
        skill.DelayTask.Add(TimeManager.Timer.AddTimeTask(_=>stale=true,500));
        TimeManager.Timer.AddTimeTask(_=>control=true,500);
        UnityEngine.Object.Destroy(skill.gameObject);
        yield return new WaitForSecondsRealtime(10);
        Check(control && !stale,"destroyed summon cancels only its own delayed animation");
        using(first.Enter()) first.Player.DieFun();
        Check(first.Dead && !second.Dead && !CoopSession.Finished,"one death leaves teammate alive");
        Check(Player.Instance==second.Player && TargetBuffer.GetTarget(EnumTargetId.Player)==second.Player.transform,"AI targets living teammate after P1 dies");
        var before=Boss.Instance.CurrentDurationTime;
        var hpBefore=Boss.Instance.CurHP;
        yield return new WaitForSecondsRealtime(2);
        Check(Boss.Instance.CurHP<hpBefore,"remote P2 still damages boss after P1 dies");
        Check(Time.timeScale>0 && Boss.Instance.CurrentDurationTime<before,"boss continues after P1 death");
        using(second.Enter()) second.Player.DieFun();
        Check(CoopSession.Finished && Time.timeScale==0,"all dead pauses with defeat");
        yield return new WaitForSecondsRealtime(.9f);

        network.RequestRestart();
        yield return Ready();
        Check(ActorContexts.Actors.Count==2 && ActorContexts.Actors.All(a=>!a.Dead && a.Player.CurHP>0),"retry creates two healthy actors");
        var activeFirst=ActorContexts.Actors[0];var activeSecond=ActorContexts.Actors[1];
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) actor.Player.InvincibleTime=99999;
        int charges1,charges2;
        var level1=activeFirst.Player.CurLevel;var level2=activeSecond.Player.CurLevel;var health2=activeSecond.Player.CurHP;
        using(activeFirst.Enter()) charges1=SpellChange.Instance.QTimes;
        using(activeSecond.Enter()) charges2=SpellChange.Instance.QTimes;
        using(activeSecond.Enter()) GameInput.Apply(new GameInput { Change=1 });
        yield return new WaitForSecondsRealtime(1);
        int remaining1,remaining2;
        using(activeFirst.Enter()) remaining1=SpellChange.Instance.QTimes;
        using(activeSecond.Enter()) remaining2=SpellChange.Instance.QTimes;
        Plugin.Log.LogInfo("FLOWTEST skill charges P1="+charges1+"->"+remaining1+" P2="+charges2+"->"+remaining2);
        Check(activeFirst.Player.CurLevel>=level1 && (activeSecond.Player.CurLevel<level2 || activeSecond.Player.CurHP<health2),"async spell cost stays on P2");
        Check(remaining1==charges1 && remaining2<charges2,"P2 spell consumes only P2 charge");
        Check(ActorContexts.Actors[0]!=first && ActorContexts.Actors[1]!=second,"retry replaces old actor contexts");
        foreach(var actor in ActorContexts.Actors)
            using(actor.Enter()) actor.Player.InvincibleTime=99999;
        Plugin.Instance.OpenPause();
        Check(Time.timeScale==0 && Plugin.Instance.Paused,"host pause");
        Time.timeScale=1;
        yield return null;
        Check(Time.timeScale==0,"native time-scale changes cannot cancel room pause");
        yield return new WaitForSecondsRealtime(.9f);
        Plugin.Instance.Paused=false;BattleMusic.SetPaused(false);
        Time.timeScale=1;
        network.SendPause(false);
        using(activeFirst.Enter()) {activeFirst.Player.CurHP=6;activeFirst.Player.SnowflakeFragment=1;}
        using(activeSecond.Enter()) {activeSecond.Player.CurHP=4;activeSecond.Player.SnowflakeFragment=2;}
        yield return new WaitForSecondsRealtime(.25f);
        yield return new WaitForEndOfFrame();
        Presentation(network);
        var seen=0;
        var stage=-1;
        var killAt=0f;
        var deadline=Time.realtimeSinceStartup+150;
        while(!CoopSession.Finished)
        {
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("FLOWTEST full boss flow timed out");
            var boss=Boss.Instance;
            if(boss!=null && boss.InCombat && !boss.Nexting && boss.CurHP>0)
            {
                if(stage!=boss.CurrentStageIndex)
                {
                    stage=boss.CurrentStageIndex;
                    seen++;
                    killAt=Time.realtimeSinceStartup+(stage==4?24:10);
                    Plugin.Log.LogInfo("FLOWTEST stage="+(stage+1)+"/"+boss.Stages.Count);
                    if(AutomaticCapture("host-stage")) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"host-stage-"+(stage+1)+".png"));
                }
                // Accelerate each phase through the original HP setter; do not bypass phase scripts.
                if(Time.realtimeSinceStartup>killAt)
                {
                    Diagnostics.Capture();
                    if(AutomaticCapture("host-stage-attack")) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"host-stage-"+(stage+1)+"-attack.png"));
                    boss.CurHP=0;
                }
            }
            yield return null;
        }
        Check(CombatTips.VisibleWarnings>0,"native invincibility declaration actually visible");
        Check(seen==5 && stage==4 && CoopSession.Result.Contains("成功"),"five native phases reach cooperative victory");
        Check(network.World.InitialScans==2,"one initial entity scan per battle round");
        Plugin.Log.LogInfo("FLOWTEST COMPLETE");
    }

    internal static IEnumerator HealthResolutions(NetworkSession network)
    {
        foreach(var width in new[]{1280,1920,2560})
        {
            Screen.SetResolution(width,width*9/16,FullScreenMode.Windowed);
            yield return new WaitForSecondsRealtime(.5f);
            yield return new WaitForEndOfFrame();
            Presentation(network);
            Diagnostics.Capture("health-"+width+".json");
            if(AutomaticCapture("health")) ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"health-"+width+".png"));
            yield return null;
        }
    }

    internal static IEnumerator AudioPause()
    {
        yield return new WaitForSecondsRealtime(.25f);
        var before=BattleMusic.PlaybackSamples;
        Check(BattleMusic.PlayingSources==0,"music source is paused");
        yield return new WaitForSecondsRealtime(.25f);
        Check(Math.Abs(BattleMusic.PlaybackSamples-before)<2048,"paused music samples remain stationary");
        var deadline=Time.realtimeSinceStartup+5;
        while(Plugin.Instance.Paused) {if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Music resume timed out");yield return null;}
        yield return new WaitForSecondsRealtime(.8f);
        Check(BattleMusic.PlayingSources>0 && BattleMusic.PlaybackSamples>before,"music resumes with advancing source samples");
        var output=new float[256];
        AudioListener.GetOutputData(output,0);
        Check(AudioListener.volume==0 && output.All(sample=>sample==0f),"isolated listener stays silent while music plays");
    }

    internal static void Presentation(NetworkSession network)
    {
        var world=network.World;var panel=BattlePanel.Instance;var own=world.Hud.Players[network.Host?0:1];
        Check(panel.gameObject.activeInHierarchy && CoopHud.HealthVisible,"native HUD shows the local player and health icons");
        var hearts=0;for(var i=0;i<CoopHud.HealthRoot!.childCount-1;i++) if(CoopHud.HealthRoot.GetChild(i).gameObject.activeSelf) hearts++;
        Check(hearts==Mathf.CeilToInt(own.Hp)+(own.Hp==Mathf.Floor(own.Hp) && own.Fragments>0?1:0),"native HUD binds own health");
        Check(Mathf.Abs(panel.PlayerEnergyImage.fillAmount-(own.MaxEnergy>0?own.Energy/own.MaxEnergy:0))<.001f,"native HUD binds own energy");
        if(!network.Host)
        {
            Check(world.CameraError<.03f && SceneEnvironment.PositionError<.03f,"camera and background interpolation camera="+world.CameraError+" background="+SceneEnvironment.PositionError);
            foreach(var water in UnityEngine.Object.FindObjectsByType<FusionWater2D>(FindObjectsSortMode.None))
            {
                var camera=water.m_targetCamera;
                if(!water.isActiveAndEnabled || camera!=Camera.main) continue;
                var expected=camera.transform.position;
                expected.y=water.m_yPosition;
                expected.z+=camera.nearClipPlane+water.m_zOffset;
                Check(!SceneEnvironment.Contains(water.GeneratedRenderer) &&
                    Vector3.Distance(water.GeneratedRenderer.transform.position,expected)<.03f,"water plane follows the rendered guest camera");
            }
            Check(!panel.BE.activeInHierarchy && !panel.Fever.activeInHierarchy,"unrelated HUD elements stay hidden");
            Check(Mathf.Abs(panel.BossHPImage.fillAmount-Mathf.Clamp01(world.Hud.BossHp/world.Hud.BossMax))<.001f,"native boss health matches host");
        }
    }

    private static IEnumerator Ready()
    {
        var deadline=Time.realtimeSinceStartup+45;
        while(CoopSession.Starting || ActorContexts.Actors.Count!=2 ||
            !ActorContexts.Actors.All(a=>a.Initialized) || Boss.Instance==null ||
            Player.CurrentState.State!=State.Normal || Time.timeScale==0)
        {
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("FLOWTEST stage initialization timed out");
            yield return null;
        }
        yield return new WaitForSecondsRealtime(.5f);
    }
}

internal static class CoopModeTest
{
    internal static void Run()
    {
        // Both processes reach this hook before a room exists. The mode guard has no peer state.
        if (Environment.GetCommandLineArgs().Contains("--thoifnet-clienttest")) return;
        var setMode = (Action<CoopMode>)AccessTools.PropertySetter(typeof(CoopSession),nameof(CoopSession.Mode))
            .CreateDelegate(typeof(Action<CoopMode>));
        var allowNativeLoad = (Func<bool>)AccessTools.Method(typeof(HeroLoadGuard),"Prefix").CreateDelegate(typeof(Func<bool>));
        IntegrationTest.Check(CoopSession.Mode==CoopMode.None && CoopSession.Hero==null,"initial state");
        var run = new HeroRun();
        CoopSession.Hero = run;
        try
        {
            foreach (var mode in new[] { CoopMode.BossLobby, CoopMode.BossBattle })
            {
                setMode(mode);
                foreach (var suspended in new[] { false, true })
                {
                    run.Suspended = suspended;
                    IntegrationTest.Check(CoopSession.InBossFlow && !CoopSession.InHeroFlow && CoopSession.Hero==run &&
                        CoopSession.HeroInFlow==null && allowNativeLoad(),
                        mode+" skips Hero input and the Hero load patch with a retained run");
                    IntegrationTest.Check(CoopSession.HeroBlocksInput(2)==(mode==CoopMode.BossLobby && suspended),
                        mode+" only blocks Hero input for a suspended camp overlay");
                    Reject(() => run.Camp.Tick(null!),mode+" rejects a direct Hero update");
                }
            }
            setMode(CoopMode.Hero);
            IntegrationTest.Check(CoopSession.InHeroFlow && !CoopSession.InBossFlow,"Hero mode classification");
            Reject(() => allowNativeLoad(),"suspended Hero load patch");
            Reject(() => run.Camp.Tick(null!),"suspended Hero update");
            run.Suspended = false;
            IntegrationTest.Check(CoopSession.HeroInFlow==run && !allowNativeLoad(),"running Hero owns the load patch");
        }
        finally
        {
            CoopSession.Hero = null;
            setMode(CoopMode.None);
        }
        Plugin.Log.LogInfo("COOP MODE TEST PASS");
    }

    private static void Reject(Action action,string scenario)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Hero gameplay executed",StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("COOP MODE TEST accepted: "+scenario);
    }
}
#endif
