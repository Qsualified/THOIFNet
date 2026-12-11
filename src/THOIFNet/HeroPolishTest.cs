#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

[HarmonyPatch]
internal static class HeroPolishTest
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("THOIFNET_EXPEDITION_SCENARIO")=="polish";
    private static readonly List<(int Frame,string Name,double Ms)> samples=new(16000);
    private static readonly List<(int Frame,string Name)> events=new();
    private static bool recording,dialogue,locked=true;
    private static long lastTick;
    private static int lastCollection;

    private static bool Prepare()=>Enabled;
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Plugin),"LateUpdate");
        yield return AccessTools.Method(typeof(HeroModePerformance),nameof(HeroModePerformance.入场演出结束));
        yield return AccessTools.Method(typeof(HeroModePerformance),nameof(HeroModePerformance.恢复行动));
        yield return AccessTools.Method(typeof(DialogueMgr),nameof(DialogueMgr.NextScentence));
        yield return AccessTools.Method(typeof(AssetManager),nameof(AssetManager.ClearUnused));
        yield return AccessTools.Method(typeof(AssetsMgr),nameof(AssetsMgr.ClearUnused));
        yield return AccessTools.PropertyGetter(typeof(TuJianTongJiPanel),nameof(TuJianTongJiPanel.Instance));
        yield return AccessTools.Method(typeof(HeroDialogueView.Layout),nameof(HeroDialogueView.Layout.WriteChanges));
        yield return AccessTools.Method(typeof(HeroDialogueView.Layout),nameof(HeroDialogueView.Layout.ReadChanges));
        yield return AccessTools.Method(typeof(HeroFixedView),nameof(HeroFixedView.Inert));
        yield return AccessTools.Method(typeof(HeroFixedView),nameof(HeroFixedView.Remove));
        yield return AccessTools.Method(typeof(HeroPairStore),"Commit");
        yield return AccessTools.Method(typeof(HeroFixedView),nameof(HeroFixedView.Publish));
        yield return AccessTools.Method(typeof(HeroFixedView),"ApplyLayout");
        yield return AccessTools.Method(typeof(HeroFixedView),nameof(HeroFixedView.EmbeddedSprite));
        yield return AccessTools.Method(typeof(WorldReplication),"Track");
        yield return AccessTools.Method(typeof(WorldReplication),"CreateReplica");
        yield return AccessTools.Method(typeof(SceneEnvironment),nameof(SceneEnvironment.Loaded));
    }

    private static void Prefix(MethodBase __originalMethod,out long __state)
    {
        __state=recording?Stopwatch.GetTimestamp():0;
        if(__state==0) return;
        if(__originalMethod.DeclaringType==typeof(HeroModePerformance) || __originalMethod.Name=="NextScentence")
            events.Add((Time.frameCount,__originalMethod.Name));
    }

    private static void Postfix(MethodBase __originalMethod,long __state)
    {
        if(__state==0) return;
        long now=Stopwatch.GetTimestamp();
        int frame=Time.frameCount;
        if(__originalMethod.DeclaringType==typeof(Plugin))
        {
            samples.Add((frame,"Frame",Time.unscaledDeltaTime*1000));
            if(lastTick!=0) samples.Add((frame,"Wall",1000.0*(now-lastTick)/Stopwatch.Frequency));
            lastTick=now;
            int collection=GC.CollectionCount(0);
            if(collection!=lastCollection) events.Add((frame,"ManagedGC"));
            lastCollection=collection;
            if(CoopSession.HeroInFlow is {CampEntered:true} run)
            {
                var speaking=DialoguePanel.Instance.gameObject.activeInHierarchy;
                if(speaking!=dialogue) events.Add((frame,speaking?"DialogueOpen":"DialogueClose"));
                dialogue=speaking;
                if(!CoopSession.Host && run.FixedView.CampCameraLocked!=locked)
                    events.Add((frame,run.FixedView.CampCameraLocked?"CampLocked":"CampUnlocked"));
                locked=run.FixedView.CampCameraLocked;
            }
        }
        var ms=1000.0*(now-__state)/Stopwatch.Frequency;
        if(ms>.15) samples.Add((frame,__originalMethod.DeclaringType!.Name+"."+__originalMethod.Name,ms));
    }

    internal static void Start()
    {
        HeroDialogueView.CheckPresentationCache();
        lastCollection=GC.CollectionCount(0);
        recording=true;
    }

    private static void CheckLateDialogueSprite()
    {
        const string name="WP5 dialogue lookup fixture";
        var firstTexture=new Texture2D(2,2) {name=name+" first"};
        var lateTexture=new Texture2D(2,2) {name=name+" late"};
        var first=Sprite.Create(firstTexture,new Rect(0,0,2,2),Vector2.one*.5f);
        first.name=name;
        Sprite? late=null;
        try
        {
            SceneEnvironment.RegisterSprite(first);
            Check(SceneEnvironment.FindSprite(name+" absent")==null,"name-only miss before late dialogue art");
            late=Sprite.Create(lateTexture,new Rect(0,0,2,2),Vector2.one*.5f);
            late.name=name;
            Check(SceneEnvironment.FindSprite(name,lateTexture.name)==late &&
                SceneEnvironment.FindSprite(name,firstTexture.name)==first && SceneEnvironment.FindSprite(name)==first,
                "late dialogue sprite matches name and texture during the legacy lookup cooldown");
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(late);
            UnityEngine.Object.DestroyImmediate(first);
            UnityEngine.Object.DestroyImmediate(firstTexture);
            UnityEngine.Object.DestroyImmediate(lateTexture);
        }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        yield return new WaitForSecondsRealtime(1);
        recording=false;
        var path=Path.GetDirectoryName(Application.consoleLogPath);
        File.WriteAllText(Path.Combine(path,"frames.json"),Newtonsoft.Json.JsonConvert.SerializeObject(new {
            Events=events.Select(e=>new {e.Frame,e.Name}), Samples=samples.Select(s=>new {s.Frame,s.Name,s.Ms})}));
        int local=room.Host?1:2;
        Mark("polish-camp-"+local);
        yield return Wait("both peers in camp",()=>Seen("polish-camp-"+(3-local)));
        if(room.Host)
        {
            var pause=PausePanel.Instance;
            CoopPausePanel.Open(pause,null);
            yield return Wait("pause",()=>pause.gameObject.activeInHierarchy && !pause.ShowDuration && Plugin.Instance.Paused);
            pause.Page1Btns[2].OnClick();
            yield return Wait("settings",()=>pause.m_PageIndex==2 && !UIMgr.NeedReturn(pause.gameObject));
            yield return new WaitForSecondsRealtime(.75f);
            foreach(var button in pause.Page2Btns)
                Plugin.Log.LogInfo($"POLISH BUTTON {button.name}: {button.RectTrans.anchoredPosition} {button.RectTrans.sizeDelta} {button.RectTrans.anchorMin} {button.RectTrans.pivot} {button.RectTrans.localEulerAngles} {button.Image?.sprite?.name} parent={button.transform.parent.name}");
            var cursor=AccessTools.FieldRefAccess<PausePanel,int>("m_CurIndexY");
            cursor(pause)=3;
            InputMgr.HAction?.Invoke(1);
            Check(pause.Page2Btns[cursor(pause)].name=="pause.coop","key settings moves right to co-op settings");
            InputMgr.HAction?.Invoke(1);
            Check(pause.Page2Btns[cursor(pause)]==pause.Page2Btns[5],"co-op settings moves right to resolution");
            InputMgr.HAction?.Invoke(-1);
            Check(pause.Page2Btns[cursor(pause)].name=="pause.coop","resolution moves left to co-op settings");
            InputMgr.HAction?.Invoke(-1);
            Check(cursor(pause)==3,"co-op settings moves left to key settings");
            yield return Capture("01-settings-button-fixed");
            pause.Hide();
        }
        Mark("polish-settings-"+local);
        yield return Wait("settings closed",()=>Seen("polish-settings-"+(3-local)) && !Plugin.Instance.Paused);
        for(int actorId=1;actorId<=2;actorId++)
        {
            yield return new WaitForSecondsRealtime(.5f);
            if(room.Host)
            {
                var actor=ActorContexts.Actors[actorId-1];
                using(actor.Enter())
                {
                    var pos=Player.Transform.position;
                    HeroPlaytestTest.At(actor,pos+new Vector3(actorId==1?-3:-1,2,0));
                    actor.Player.Energy=actor.Player.MaxEnergy;
                    actor.Player.CanFly=1;
                    actor.Player.PlayerFly.FlyChance=1;
                }
                Mark("polish-flight-"+actorId);
            }
            else yield return Wait("flight cue "+actorId,()=>Seen("polish-flight-"+actorId));
            bool sawFlight=false,captured=false;
            var start=Time.realtimeSinceStartup+.15f;
            while(Time.realtimeSinceStartup<start+1.4f)
            {
                var elapsed=Time.realtimeSinceStartup-start;
                var input=elapsed>=0 && elapsed<.95f?new GameInput {Right=1,Up=1,Sprint=1,MouseAim=true}:default;
                if(room.Host)
                {
                    using(ActorContexts.Actors[actorId-1].Enter())
                    {
                        if(actorId==1) GameInput.Apply(input);
                        if(!sawFlight && elapsed>.2f && InputMgr.Sprint>.1f && Player.CurrentState.State!=State.Fly)
                            Player.StateDic[State.Fly].OnEnter(1);
                        sawFlight|=Player.CurrentState.State==State.Fly;
                    }
                }
                else
                {
                    if(actorId==2) HeroCampTest.Input=input;
                    var visible=room.World.VisualAudit.Where(v=>v.Actor==actorId && v.Attached &&
                        v.Source.Contains("/FlyDataSetting/FlyEffect")).SelectMany(v=>v.Nodes)
                        .Where(r=>r.enabled && r.isVisible).ToArray();
                    int points=visible.OfType<TrailRenderer>().Sum(r=>r.positionCount);
                    int particles=visible.OfType<ParticleSystemRenderer>().Sum(r=>r.GetComponent<ParticleSystem>().particleCount);
                    if(!captured && (points>=8 || particles>=18))
                    {
                        Plugin.Log.LogInfo($"POLISH FLIGHT actor={actorId} trailPoints={points} particles={particles}");
                        yield return Capture(actorId==2?"02-client-flight-trail":"remote-flight");
                        captured=true;
                    }
                }
                yield return null;
            }
            if(room.Host) Check(sawFlight,"native flight from player "+actorId);
            else Check(captured,"guest renders attached flight trail for player "+actorId);
        }
        HeroCampTest.Input=default;
        Mark("polish-done-"+local);
        yield return Wait("both captured",()=>Seen("polish-done-"+(3-local)));
        if(room.Host) room.EndHero();
        yield return Wait("polish clean exit",()=>!CoopSession.Active && !Plugin.Instance.LeavingRoom,65);
        CheckLateDialogueSprite();
        Plugin.Log.LogInfo("HERO CAMP PASS Expedition polish");
        Application.Quit();
    }

    private static IEnumerator Capture(string name)
    {
        yield return new WaitForEndOfFrame();
        var texture=ScreenCapture.CaptureScreenshotAsTexture();
        try { File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(Application.consoleLogPath),name+".png"),texture.EncodeToPNG()); }
        finally { UnityEngine.Object.Destroy(texture); }
    }
}
#endif
