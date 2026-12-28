using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

internal static class ContentTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetCommandLineArgs().Contains("--thoifnet-contenttest");
    internal static readonly bool Baseline=Enabled && Environment.GetEnvironmentVariable("THOIFNET_CONTENT_BASELINE")=="1";
    internal static EncounterSelection Selection=>Baseline?new EncounterSelection(4,false,2):new EncounterSelection(int.Parse(Environment.GetEnvironmentVariable("THOIFNET_CONTENT_BOSS")??"1"),Environment.GetEnvironmentVariable("THOIFNET_CONTENT_HARD")=="1",int.Parse(Environment.GetEnvironmentVariable("THOIFNET_CONTENT_STAGE")??"-1"));
    private static readonly AccessTools.FieldRef<Player,BuffContainer> container=AccessTools.FieldRefAccess<Player,BuffContainer>("_buffContainer");
    private static readonly AccessTools.FieldRef<BuffContainer,Dictionary<int,List<BaseBuff>>> buffs=AccessTools.FieldRefAccess<BuffContainer,Dictionary<int,List<BaseBuff>>>("_buffDict");
    internal static bool Complete;
    private static int reimuPhantoms;

    private static void ReimuPhantomCreated()
    {
        if(++reimuPhantoms==1 && Boss.Instance)
            Plugin.Log.LogInfo($"CONTENTTEST Reimu phantom spawned stage={Boss.Instance.CurrentStageIndex}");
    }

    internal static bool Dynamic=>!Baseline && Environment.GetEnvironmentVariable("THOIFNET_CONTENT_DYNAMIC")=="1";
    internal static LoadoutSelection Choice(int actor)=>Baseline
        ?new LoadoutSelection(new[]{-1,-1,-1,-1,-1},new[]{-1,-1,-1,-1})
        :actor==0?new LoadoutSelection(new[]{103,124,126,174,110},new[]{4,14,30,38}):new LoadoutSelection(new[]{102,108,172,120,175},new[]{1,4,33,41});

    internal static void WriteBaseline(NetworkSession session)
    {
        var pick=session.Lobby.Encounter;
        var registered=session.World.RegisteredFireballs;
        if(!pick.Equals(Selection) || session.BossHp!=Protocol.DefaultBossHp ||
            !session.Lobby.Choices.All(c=>c.SameEquipment(Choice(0))) || registered<3 || !CoopSession.Finished)
            throw new InvalidOperationException($"Incomplete Suika baseline: epoch={session.Epoch} registered={registered}");
        var hashes=NetworkSession.Fingerprints.GetAwaiter().GetResult();
        var catalog=Path.Combine(Application.streamingAssetsPath,"aa","catalog.json");
        var report=new {
            Version=Plugin.Version,Protocol=Protocol.Version,ModSha256=hashes.Mod,GameSha256=hashes.Game,
            CatalogSha256=NetworkSession.Fingerprint(catalog),session.Host,session.Epoch,session.BossHp,
            pick.Boss,pick.Challenge,pick.Stage,Loadouts=session.Lobby.Choices.Select(c=>new {c.Props,c.Spells}),
            Application.targetFrameRate,Time.fixedDeltaTime,Registered30035=registered,CoopSession.Result
        };
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"suika-baseline.json"),JsonConvert.SerializeObject(report,Formatting.Indented));
        if(SuikaPatternTest.Enabled) SuikaPatternTest.Write(session);
        Plugin.Log.LogInfo($"SUIKA BASELINE epoch={session.Epoch} registered={registered}");
    }

    internal static GameInput Input(float elapsed,Vector2 target)
    {
        var phase=elapsed%6;
        return new GameInput {Shoot=1,MouseAim=true,MouseWorld=target,Sprint=phase>.5f && phase<.6f || phase>1.5f && phase<1.6f?1:0,Jump=phase>1 && phase<1.1f?1:0,Skill=phase>2.5f && phase<2.6f?1:0,Change=phase>4 && phase<4.1f?1:0};
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        if(Enabled && Plugin.LoopbackTest && Environment.GetEnvironmentVariable("THOIFNET_PHASE6_TRACE_TWEEN")=="1")
            HeroPhase6ObsTest.TweenTrace.Install(new Harmony("org.dongfang.thoifnet.contenttweentrace"));
        var deadline=Time.realtimeSinceStartup+100;
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat)
        {if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("CONTENTTEST encounter did not become playable");yield return null;}
        if(Baseline)
        {
            var gm=BaseMonoSingleTon<GameManager>.Instance;
            if(!gm.PracticeMode || gm.Challenge || gm.CurPracticeStageIndex!=Selection.Stage ||
                Boss.Instance.MaxHP!=130 || gm.Cur.level!=4 || gm.Cur.stageNames[gm.CurIndex]!=70103)
                throw new InvalidOperationException("Expected normal Suika practice 70103");
            foreach(var actor in ActorContexts.Actors)
                using(actor.Enter())
                    if(!DefaultFireRules.Equipped(actor.Player))
                        throw new InvalidOperationException($"Expected basic shot for P{actor.Id}");
            // Keep native damage, timer and outcome. The guest uses the existing network fixture.
            while(!CoopSession.Finished)
            {
                if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("Suika practice did not finish");
                var first=ActorContexts.Actors[0];
                if(!first.Dead && Boss.Instance!=null && Boss.Instance.InCombat)
                    using(first.Enter())
                        GameInput.Apply(new GameInput {Shoot=1,MouseAim=true,MouseWorld=Boss.Instance.transform.position});
                yield return null;
            }
            WriteBaseline(session);
            Complete=true;
            Plugin.Log.LogInfo("CONTENTTEST COMPLETE Suika baseline");
            yield break;
        }
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.CurHP=actor.Player.MaxHP;}
        if(Environment.GetEnvironmentVariable("THOIFNET_CONTENT_EQUIPMENT")=="1") ProbeEquipment();
        var selection=EncounterCatalog.Current;
        bool dynamicRun=Enabled && Plugin.LoopbackTest && Dynamic && selection.Equals(Selection);
        if(dynamicRun && selection.Boss==4 && selection.Challenge)
            yield return VerifyDollTimer();
        bool factory=dynamicRun && selection.Boss==5;
        bool reimu=dynamicRun && selection.Boss==7;
        bool doremy=dynamicRun && selection.Boss==9;
        if(reimu)
        {
            reimuPhantoms=0;
            new Harmony("org.dongfang.thoifnet.contentreimu").Patch(
                AccessTools.Method(typeof(ReimuConfig),nameof(ReimuConfig.CreateHuanYing)),
                postfix:new HarmonyMethod(typeof(ContentTest),nameof(ReimuPhantomCreated)));
        }
        int robotHits=0, dreamForms=0, lastBossId=0;
        float nextRobotScan=0;
        var inputStart=Time.realtimeSinceStartup;var stages=new List<object>();var stage=-1;var source="";var finishAt=0f;deadline=Time.realtimeSinceStartup+150;
        while(!CoopSession.Finished)
        {
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("CONTENTTEST battle stages did not finish");
            var boss=Boss.Instance;
            if(doremy && boss && lastBossId!=boss.GetInstanceID())
            {
                lastBossId=boss.GetInstanceID();
                if(boss.name.StartsWith("哆来分身",StringComparison.Ordinal)) dreamForms++;
                Plugin.Log.LogInfo($"CONTENTTEST Doremy active boss={boss.name} id={lastBossId} forms={dreamForms}");
            }
            if(factory && boss && boss.InCombat && !boss.Nexting && Time.timeScale>0 && Time.realtimeSinceStartup>=nextRobotScan)
            {
                nextRobotScan=Time.realtimeSinceStartup+.1f;
                foreach(var robot in UnityEngine.Object.FindObjectsByType<Robot4>(FindObjectsSortMode.None))
                {
                    if(!robot || !robot.CanHit || robot.HP<=0) continue;
                    float hp=robot.HP;
                    robot.Hit(hp+100,sound:false);
                    if(robot.HP>=hp) continue;
                    robotHits++;
                    Plugin.Log.LogInfo($"CONTENTTEST Robot4 hit stage={boss.CurrentStageIndex} hp={hp}->{robot.HP}");
                }
            }
            if(boss!=null && boss.InCombat && !boss.Nexting && boss.CurHP>0)
            {
                var key=boss.name;
                if(stage!=boss.CurrentStageIndex || source!=key)
                {
                    stage=boss.CurrentStageIndex;source=key;finishAt=Time.realtimeSinceStartup+(Dynamic?6:3);
                    var name="content-"+Selection.Boss+"-"+(Selection.Challenge?"hard":"normal")+"-"+stage+"-"+stages.Count;
                    stages.Add(new {Boss=key,Stage=stage,Count=boss.Stages.Count,Time=Time.realtimeSinceStartup});
                    VisualTest.Shot(session,name,Time.realtimeSinceStartup+1);
                    Plugin.Log.LogInfo("CONTENTTEST stage="+stage+" boss="+key);
                }
                // Only the normal factory's fourth stage guarantees a walking bomb.
                bool waitingForRobot=factory && CoopCamera.FactoryTracks(stage+1) && robotHits==0;
                if(!waitingForRobot && Time.realtimeSinceStartup>finishAt && !boss.Performancing) boss.CurHP=0;
            }
            using(ActorContexts.Actors[0].Enter()) GameInput.Apply(Dynamic?Input(Time.realtimeSinceStartup-inputStart,boss!=null?boss.transform.position:Vector3.zero):new GameInput {Shoot=1,MouseAim=true,MouseWorld=boss!=null?boss.transform.position:Vector3.zero});
            yield return null;
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"content-result.json"),JsonConvert.SerializeObject(new {Version=Plugin.Version,Protocol=Protocol.Version,ModSha256=NetworkSession.ModHash,Selection=EncounterCatalog.Caption(selection),
            selection.Boss,selection.Challenge,selection.Stage,Stages=stages,Won=CoopSession.Result.Contains("成功"),Visuals=BattleVisuals.Report,Equipment=EquipmentVisuals.Report,Loadouts=session.Lobby.Choices.Select(c=>new {c.Props,c.Spells}).ToArray(),Music=BattleMusic.Report},Formatting.Indented));
        if(factory) Plugin.Log.LogInfo($"CONTENTTEST factory Robot4 damage events={robotHits}");
        if(reimu) Plugin.Log.LogInfo($"CONTENTTEST Reimu phantom spawns={reimuPhantoms}");
        if(doremy) Plugin.Log.LogInfo($"CONTENTTEST Doremy dream forms={dreamForms}");
        if(!CoopSession.Result.Contains("成功")) throw new InvalidOperationException("CONTENTTEST did not reach victory");
        if(factory && CoopCamera.FactoryTracks(4) && robotHits==0)
            throw new InvalidOperationException("CONTENTTEST factory finished without damaging a live Robot4");
        Complete=true;Plugin.Log.LogInfo("CONTENTTEST COMPLETE "+EncounterCatalog.Caption(Selection));
    }
    private static IEnumerator VerifyDollTimer()
    {
        // Exercise the same native callback both before and after Unity destroys its target.
        var probe=new GameObject("THOIFNet-GJWO-timer-test");
        probe.SetActive(false);
        try
        {
            var follow=probe.AddComponent<TransformFollow>();
            var doll=probe.AddComponent<GJWO>();
            var resume=AccessTools.GetDeclaredMethods(typeof(GJWO)).Single(m=>
                m.Name.StartsWith("<Attack>b__",StringComparison.Ordinal) && m.Name.EndsWith("_0",StringComparison.Ordinal));
            var callback=(Action<int>)Delegate.CreateDelegate(typeof(Action<int>),doll,resume);
            int dispatched=0;
            string? error=null;
            var timer=new PETimer();
            timer.SetLog(message=>error=message);
            timer.SetHandle((task,id)=>{ dispatched++; task(id); });
            follow.Enable=false;
            timer.AddTimeTask(callback,0);
            timer.Update();
            if(dispatched!=1 || !follow.Enable || error!=null)
                throw new InvalidOperationException("Live GJWO follow did not resume "+error);
            timer.AddTimeTask(callback,0);
            UnityEngine.Object.Destroy(probe);
            yield return null;
            timer.Update();
            if(dispatched!=2 || doll || error!=null)
                throw new InvalidOperationException("Destroyed GJWO callback was not retired "+error);
            Plugin.Log.LogInfo("CONTENTTEST PROBE GJWO live resumed, destroyed callback skipped");
        }
        finally { if(probe) UnityEngine.Object.Destroy(probe); }
    }

    private static void ProbeEquipment()
    {
        var records=new List<object>();
        foreach(var actor in ActorContexts.Actors) foreach(var row in EquipmentCatalog.Items.Concat(EquipmentCatalog.Badges))
        {
            var other=ActorContexts.Actors[2-actor.Id];var otherContainer=other.Player.BuffContainer;var before=buffs(otherContainer).Count;var original=actor.Player.BuffContainer;
            using(actor.Enter())
            {
                var probe=new BuffContainer();container(actor.Player)=probe;probe.Attach(actor.Player);
                foreach(var id in row.effect) probe.TryAddBuff(id,actor.Player);
                if(row.effect.Any(id=>!probe.BuffDictContainsKey(id))) throw new InvalidOperationException("Equipment buff did not activate: "+row.id);
                if(!ReferenceEquals(other.Player.BuffContainer,otherContainer) || buffs(otherContainer).Count!=before) throw new InvalidOperationException("Equipment changed teammate buff state: "+row.id);
                records.Add(new {Actor=actor.Id,Item=row.id,row.desc,Effects=row.effect,Activated=buffs(probe).Count,OtherUnchanged=true,Scope="native activation and owner isolation; dynamic triggers require gameplay"});
                probe.Dettach();container(actor.Player)=original;
            }
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"equipment-activation.json"),JsonConvert.SerializeObject(records,Formatting.Indented));
    }
}
#endif
