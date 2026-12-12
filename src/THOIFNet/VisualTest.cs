using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using Spine.Unity;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

// One isolated regression pass: real input dispatch, both flight owners, five phase screenshots.
internal static class VisualTest
{
    internal static readonly bool Enabled=Plugin.Isolated && (Environment.GetCommandLineArgs().Contains("--thoifnet-visualtest") || HeroRepair);
    internal static bool HeroRepair=>HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Visual";
    internal static bool Repair=>Enabled && (HeroRepair || Environment.GetEnvironmentVariable("THOIFNET_VISUAL_REPAIR")=="1");
    internal static EncounterSelection Selection=>new EncounterSelection(int.Parse(Environment.GetEnvironmentVariable("THOIFNET_VISUAL_BOSS")??"1"));
    // Opt-in one-line trace of the P1 flight loop. Nothing is recorded unless the flag is set.
    private static readonly bool flightTrace=Environment.GetEnvironmentVariable("THOIFNET_VISUAL_FLIGHT_TRACE")=="1";
    private static byte pattern;
    private static float patternStart;
    private static float patternZero;
    private static bool injected;
    private static readonly HashSet<string> effects=new HashSet<string>();
    private static readonly List<object> checkpoints=new List<object>(),dashes=new List<object>();
    private static readonly float[] dashStart=new float[2],dashX=new float[2],spent=new float[2];
    private static readonly float[] lastDistance=new float[2],lastShortDistance=new float[2];
    private static readonly bool[] dashing=new bool[2];
    private static bool auditing;
    internal static bool Complete;
    private static int laserShot;
    internal static int DashCount=>dashes.Count;
    internal static float Spent(int actor)=>spent[actor-1];

    internal static void Read(NetDataReader reader,NetworkSession session)
    {
        if(!Enabled && !LaserTest.Enabled && !ContentTest.Enabled) throw new InvalidDataException("Test cue outside isolated visual audit");
        Protocol.Require(reader,1);var operation=reader.GetByte();
        if(operation==0)
        {
            Protocol.Require(reader,5);pattern=reader.GetByte();patternStart=Protocol.Float(reader);patternZero=-1;injected=false;
            if(pattern>(LaserTest.Enabled?14:5)) throw new InvalidDataException("Invalid visual input pattern");
        }
        else if(operation==1)
        {
            var name=Protocol.ReadString(reader,96);var time=Protocol.Float(reader);
            if(name.Any(c=>!char.IsLetterOrDigit(c) && c!='-')) throw new InvalidDataException("Invalid capture name");
            Plugin.Instance.StartCoroutine(Capture(session,name,time));
        }
        else if(operation==2) Complete=true;
        else throw new InvalidDataException("Invalid visual test cue");
    }
    internal static GameInput Input(NetworkSession session)
    {
        var elapsed=session.Timing.HostNow(Time.realtimeSinceStartup)-patternStart;
        if(Repair && (pattern is 1 or 2) && elapsed>=0)
        {
            if(patternZero<0) patternZero=elapsed;
            elapsed-=patternZero;
        }
        var input=Pattern(pattern,elapsed);
        if((pattern==3 || pattern==4) && elapsed>=0 && !injected)
        {
            injected=true;
            if(pattern==3)
            {
                input.Sprint=1;GameInput.Apply(input);input.Sprint=0;GameInput.Apply(input);
                session.Inputs.ReplaySprint();
            }
        }
        GameInput.Apply(input);return input;
    }
    internal static GameInput Pattern(byte value,float elapsed)
    {
        if(value>=6) return LaserTest.Pattern(value,elapsed);
        var input=new GameInput {MouseAim=true,MouseWorld=NetworkSession.Instance!.World.BossPosition};
        if(elapsed<0) return input;
        if(value==1 || value==2)
        {
            input.Jump=elapsed<(Repair?.13f:.06f)?1:0;
            input.Sprint=elapsed>=.2f && elapsed<(value==1?(Repair?.45f:.32f):.8f)?1:0;
            input.Right=elapsed>=.2f && elapsed<.9f || elapsed>=1.5f && elapsed<1.8f?1:0;
            input.Shoot=elapsed>=1.9f && elapsed<2.2f?1:0;
        }
        else if(value==4) input.Sprint=elapsed<.025f?1:0;
        else if(value==5) input.Sprint=elapsed<.5f?1:0;
        return input;
    }
    // Test-only: one log line per observed P1 flight edge, so a missing native transition can be
    // told apart from a skipped 60 ms Jump pulse without a rebuild or a debugger attach.
    private static void FlightTrace(string tag,int flight,float elapsed,in GameInput input,bool jumpEmitted,bool sprintEmitted,bool sawFlight,CoopActor actor)
    {
        var player=actor.Player;var fly=player.PlayerFly;
        Plugin.Log.LogInfo("VISUAL FLIGHT TRACE "+tag+" actor="+actor.Id+" flight="+flight+" elapsed="+elapsed.ToString("F3")+" realtime="+Time.realtimeSinceStartup.ToString("F3")+" frame="+Time.frameCount
            +" state="+Player.CurrentState.State+" ground="+Player.IsGround+" jumpIn="+input.Jump+" sprintIn="+input.Sprint+" jumpEmitted="+jumpEmitted+" sprintEmitted="+sprintEmitted+" sawFlight="+sawFlight
            +" canFly="+player.CanFly+" flyChance="+fly.FlyChance+" flyCD="+fly.FlyCD+" energy="+player.Energy+" ready="+actor.Ready
            +" jumpStartup="+player.PlayerJump.StartJumping+" paused="+Plugin.Instance.Paused+" phase="+Performance.Phase+" timeScale="+Time.timeScale
            +" vy="+Player.Rigidbody2D.linearVelocity.y.ToString("F3"));
    }
    internal static void Cue(NetworkSession session,byte value,float start)
    {
        session.Send(Message.TestCue,w=>{w.Put((byte)0);w.Put(value);w.Put(start);});
    }
    internal static void Shot(NetworkSession session,string name,float time)
    {
        if(LaserTest.Benchmark) return;
        session.Send(Message.TestCue,w=>{w.Put((byte)1);w.Put(name);w.Put(time);});
        Plugin.Instance.StartCoroutine(Capture(session,name,time));
    }
    private static IEnumerator Capture(NetworkSession session,string name,float time)
    {
        while((session.Host?Time.realtimeSinceStartup:session.Timing.RenderTime)<time) yield return null;
        yield return new WaitForEndOfFrame();
        var hud=session.World.Hud;
        var row=new {Name=name,RequestedHostTime=time,ActualHostTime=session.Host?Time.realtimeSinceStartup:session.Timing.RenderTime,
            Epoch=session.Epoch,Stage=hud.Stage,hud.StageName,hud.BossHp,hud.BossMax,hud.Countdown,hud.CountdownVisible,hud.Invincible,hud.BattleTime,hud.BattleTimeVisible,hud.WarningLeft,hud.WarningRight,
            hud.IndicatorsVisible,hud.Directions,Up=hud.Up.ToString(),Left=hud.Left.ToString(),Right=hud.Right.ToString(),
            Players=hud.Players.Select(p=>new {p.Hp,p.MaxHp,p.Energy,p.Level,p.Q,p.E,p.QTimes,p.ETimes,p.CdQ,p.CdE,p.Dead}).ToArray(),
            Music=BattleMusic.Report,Visuals=BattleVisuals.Report,Beams=session.World.BeamDiagnostics,Emitters=session.World.EmitterDiagnostics};
        checkpoints.Add(row);
        if(!name.Contains("-frame-")) Diagnostics.Capture(name+".json");
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,name+".png"));
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"visual-checkpoints.json"),JsonConvert.SerializeObject(checkpoints,Formatting.Indented));
    }
    internal static void EffectSeen(string key)
    {
        if(!Enabled || !auditing || !CoopSession.Host || Boss.Instance==null) return;
        var source=BattleVisuals.Source(key);
        if(Repair && source.EndsWith("[魔理沙魔炮]",StringComparison.Ordinal) && effects.Add(key))
            Shot(NetworkSession.Instance!,"marisa-beam",Time.realtimeSinceStartup+1.2f);
        if(!source.Contains("Laser") && !source.Contains("LineEmitter") && !source.Contains("激光") && !source.Contains("预警")) return;
        var stage=Boss.Instance.CurrentStageIndex+1;
        if(effects.Add(stage+":"+key)) Shot(NetworkSession.Instance!,"stage-"+stage+"-effect-"+(++laserShot),Time.realtimeSinceStartup+.1f);
    }
    internal static IEnumerator Audit(NetworkSession session)
    {
        var entities=new Dictionary<(uint Epoch,uint Id),AuditEntity>();
        var captures=new HashSet<(int Actor,string Source,bool Draining)>();
        var alpha=new MaterialPropertyBlock();var alphaId=Shader.PropertyToID("_MainAlpha");
        var interval=new WaitForSecondsRealtime(.033f);
        while(!Complete && session.Connected)
        {
            yield return new WaitForEndOfFrame();
            if(!session.InBattle || !Camera.main) continue;
            var planes=GeometryUtility.CalculateFrustumPlanes(Camera.main);
            foreach(var visual in session.World.VisualAudit)
            {
                var id=(session.Epoch,visual.Id);
                if(!entities.TryGetValue(id,out var entity))
                    entities.Add(id,entity=new AuditEntity {Id=visual.Id,Epoch=session.Epoch,Actor=visual.Actor,Source=visual.Source,
                        Stage=session.World.Hud.Stage,Nodes=visual.Nodes.Select(r=>r.name+" ("+r.GetType().Name+")").ToArray()});
                entity.Last=Time.realtimeSinceStartup;
                entity.Attached|=visual.Attached;entity.Draining|=visual.Draining;
                int rendered=0,particles=0,trailPoints=0,linePoints=0;
                foreach(var node in visual.Nodes)
                {
                    if(!node.enabled || !node.gameObject.activeInHierarchy || !node.isVisible || node.bounds.size.sqrMagnitude<.000001f || !GeometryUtility.TestPlanesAABB(planes,node.bounds)) continue;
                    if(node is SpriteRenderer sprite && (!sprite.sprite || sprite.color.a<=0)) continue;
                    if(node.sharedMaterial is Material material && material.HasProperty(alphaId))
                    {node.GetPropertyBlock(alpha);if((alpha.HasProperty(alphaId)?alpha.GetFloat(alphaId):material.GetFloat(alphaId))<=0) continue;}
                    if(node is ParticleSystemRenderer)
                    {int live=node.GetComponent<ParticleSystem>().particleCount;if(live==0) continue;particles+=live;}
                    if(node is TrailRenderer trail)
                    {if(trail.positionCount<2) continue;trailPoints+=trail.positionCount;}
                    if(node is LineRenderer line)
                    {if(line.positionCount<2) continue;linePoints+=line.positionCount;}
                    rendered++;
                }
                entity.VisibleNodes=Math.Max(entity.VisibleNodes,rendered);entity.Particles=Math.Max(entity.Particles,particles);
                entity.TrailPoints=Math.Max(entity.TrailPoints,trailPoints);entity.LinePoints=Math.Max(entity.LinePoints,linePoints);
                if(visual.Attached) entity.AttachedVisible|=rendered>0;
                if(visual.Draining) entity.DrainingVisible|=rendered>0;
                bool flight=visual.Source.Contains("/FlyDataSetting/FlyEffect");
                bool laser=visual.Source.Contains("/durationEffect") || visual.Source.Contains("MarisaRay") || visual.Source.Contains("魔炮") || visual.Source.Contains("激光");
                if(rendered>0 && (flight && particles>=12 || laser) && captures.Add((visual.Actor,visual.Source,visual.Draining)))
                {
                    var name=$"repair-{session.Epoch}-{visual.Id}-{(visual.Draining?"tail":"live")}.png";
                    if(visual.Draining) entity.TailScreenshot=name;else entity.LiveScreenshot=name;
                    var image=ScreenCapture.CaptureScreenshotAsTexture();
                    File.WriteAllBytes(Path.Combine(Plugin.SaveDirectory,name),image.EncodeToPNG());
                    UnityEngine.Object.Destroy(image);
                }
            }
            yield return interval;
        }
        var active=session.World.VisualAudit.Select(e=>e.Id).ToHashSet();
        foreach(var entity in entities.Values) entity.Removed=entity.Epoch!=session.Epoch || !active.Contains(entity.Id);
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"visual-repair.json"),JsonConvert.SerializeObject(new {NetworkSession.ModHash,session.Connected,
            Level=(CoopSession.Hero?.Row??EncounterCatalog.Level).id,Registry=BattleVisuals.Registry,Entities=entities.Values,ProjectileChildren=projectileChildren},Formatting.Indented));
    }
    private sealed class AuditEntity
    {
        public uint Id,Epoch;
        public int Actor,Stage,VisibleNodes,Particles,TrailPoints,LinePoints;
        public string Source="",LiveScreenshot="",TailScreenshot="";
        public string[] Nodes=Array.Empty<string>();
        public float Last;
        public bool Attached,Draining,AttachedVisible,DrainingVisible,Removed;
    }
    private static readonly HashSet<string> projectileChildren=new();
    internal static void ProjectileChild(Bullet bullet,GameObject prefab)
    {
        if(Repair) projectileChildren.Add($"{bullet.BulletType} [{bullet.name}] -> {prefab.name}");
    }
    internal static IEnumerator AuditPrefabs()
    {
        var config=BaseSingleTon<ConfigManager>.Instance;
        var assets=BaseSingleTon<AssetManager>.Instance;
        var legacy=EncounterCatalog.Bosses.SelectMany(b=>new[]{b.Normal.level,b.Hard?.level??b.Normal.level}).ToHashSet();
        var levels=config.cfgLevel.AllConfigs.Where(r=>legacy.Contains(r.id) || r.id>=5000 && r.id<=5202 && !string.IsNullOrEmpty(r.bossId)).OrderBy(r=>r.id);
        var rows=new List<object>();
        foreach(var level in levels)
        {
            BattleVisuals.Clear();
            Plugin.Log.LogInfo("SMOKETEST visual prefabs level="+level.id+" boss="+level.bossId);
            var elapsed=System.Diagnostics.Stopwatch.StartNew();
            var handles=new List<UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<GameObject>>();
            var bullets=new List<string>();
            GameObject Load(string path)
            {
                var handle=assets.LoadAssetSync<GameObject>(path,false);handles.Add(handle);return handle.Result;
            }
            var player=Load(DataMgr.AssetPathDic[level.playerId]);BattleVisuals.Register("player",player);
            var boss=Load(level.id==5202?"Assets/AddressableAssets/Mix/Boss/9/铃仙.prefab":DataMgr.AssetPathDic[level.bossId]);BattleVisuals.Register(level.bossId,boss);
            foreach(var path in BattleVisuals.BulletAssets(level)) {bullets.Add(path);BattleVisuals.Register(path,Load(path));}
            elapsed.Stop();
            var source=BattleVisuals.Prefabs.ToArray();
            rows.Add(new {level.id,level.bossId,level.bossId1,level.sceneId,level.preloadGroupId,Milliseconds=elapsed.Elapsed.TotalMilliseconds,
                BulletPaths=bullets,Registered=source.Length,Registry=BattleVisuals.Registry,
                LaserPrefabs=source.Where(p=>p.TryGetComponent<LaserEmitter>(out _) || p.TryGetComponent<MarisaMasterSpark>(out _) || p.name.Contains("激光") || p.name.Contains("光炮"))
                    .Select(p=>new {p.name,Renderers=p.GetComponentsInChildren<Renderer>(true).Select(r=>r.GetType().Name+":"+r.name).ToArray()}).ToArray(),
                PoolPaths=source.SelectMany(p=>p.GetComponentsInChildren<CreateTool>(true)).Where(c=>!string.IsNullOrEmpty(c.资源路径)).Select(c=>c.资源路径).Distinct().ToArray(),
                Flight=player.GetComponentsInChildren<PlayerFly>(true).SelectMany(p=>new[]{p.FlyDataSetting.FlyEffect,p.FlyDataSetting.FlyEffect1}).Where(p=>p)
                    .Select(p=>new {p.name,Particles=p.GetComponentsInChildren<ParticleSystem>(true).Select(s=>new {s.name,Space=s.main.simulationSpace.ToString(),s.main.loop,s.emission.rateOverDistance.constant}).ToArray(),
                        Trails=p.GetComponentsInChildren<TrailRenderer>(true).Select(t=>new {t.name,t.time,t.emitting,t.autodestruct}).ToArray()}).ToArray()});
            BattleVisuals.Clear();
            foreach(var handle in handles) UnityEngine.AddressableAssets.Addressables.Release(handle);
            yield return null;
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"visual-prefabs.json"),JsonConvert.SerializeObject(new {BulletCount=DataMgr.BulletPathDic.Count,Levels=rows},Formatting.Indented));
        Plugin.Log.LogInfo("SMOKETEST visual prefab audit " + rows.Count);
    }
    internal static void Spend(Player player,float before)
    {
        if(!Enabled || !CoopSession.Active || !CoopSession.Host) return;
        var actor=ActorContexts.Resolve(player);
        if(actor!=null && before>player.Energy) spent[actor.Id-1]+=before-player.Energy;
    }
    internal static void SprintBegin(PlayerSprint sprint)
    {
        if(!Enabled || !CoopSession.Host) return;
        var actor=ActorContexts.Resolve(sprint)!;var i=actor.Id-1;
        if(dashing[i]) return;dashing[i]=true;dashX[i]=actor.Player.transform.position.x;dashStart[i]=Time.realtimeSinceStartup;
    }
    internal static void SprintEnd(PlayerSprint sprint)
    {
        if(!Enabled || !CoopSession.Host) return;
        var actor=ActorContexts.Resolve(sprint)!;var i=actor.Id-1;
        if(!dashing[i]) return;dashing[i]=false;
        var distance=Mathf.Abs(actor.Player.transform.position.x-dashX[i]);
        var expected=sprint.SprintDataSetting.SprintSpeed*sprint.SprintDataSetting.ShortSprintTime*actor.Player.SprintDistanceRate;
        lastDistance[i]=distance;lastShortDistance[i]=expected;
        dashes.Add(new {Epoch=NetworkSession.Instance!.Epoch,Actor=actor.Id,Input=actor.ActionInput,Start=dashStart[i],Duration=Time.realtimeSinceStartup-dashStart[i],Distance=distance,ShortDistance=expected,Held=InputMgr.Sprint});
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"sprint-distances.json"),JsonConvert.SerializeObject(dashes,Formatting.Indented));
    }
    private static IEnumerator Settle(CoopActor actor)
    {
        var until=Time.realtimeSinceStartup+4;
        while(true)
        {
            using(actor.Enter())
                if(Player.CurrentState.State==State.Normal && Player.IsGround && actor.Player.PlayerSprint.SprintCD<=0 && actor.Player.PlayerFly.FlyCD<=0) break;
            if(Time.realtimeSinceStartup>until) throw new TimeoutException("Actor did not settle after input: "+actor.Id);
            yield return null;
        }
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        Plugin.Instance.TestRunning=true;
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.Energy=actor.Player.MaxEnergy;}
        Boss.Instance.InvincibleTime=99999;
        yield return new WaitForSecondsRealtime(1);
        Shot(session,"stage-1-initial",Time.realtimeSinceStartup+.15f);
        if(Repair) Plugin.Instance.StartCoroutine(Audit(session));
        yield return Flights(session);
        if(Repair)
        {
            yield return BossVisuals(session);
            yield break;
        }
        yield return RemainingChecks(session);
    }
    internal static IEnumerator Flights(NetworkSession session)
    {
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) actor.Player.InvincibleTime=99999;
        // P1 and P2, short and long flights. Input is dispatched through the native callbacks.
        foreach(var actor in ActorContexts.Actors)
            for(byte flight=1;flight<=2;flight++)
            {
                yield return Settle(actor);
                using(actor.Enter()) {actor.Player.Energy=actor.Player.MaxEnergy;actor.Player.PlayerFly.FlyChance=1;}
                var start=Time.realtimeSinceStartup+.3f;var prefix="p"+actor.Id+"-flight-"+flight;
                if(actor.Id==2) Cue(session,flight,start);
                // P1 phase zero is the first frame actually sampled at/after the scheduled start, so the
                // submitted pattern keeps its Jump window instead of starting one sampled frame late.
                var zero=start;var zeroed=actor.Id!=1;
                if(!Repair) Shot(session,prefix+"-before",start-.1f);
                if(!Repair && actor.Id==2) {Shot(session,prefix+"-during",start+.27f);Shot(session,prefix+"-after",start+1.3f);Shot(session,prefix+"-moving",start+1.7f);}
                var sawFlight=false;
                var traceScheduled=false;var traceZero=false;var traceJump=false;var traceSprint=false;var jumpEmitted=false;var sprintEmitted=false;var lastInput=default(GameInput);
                while(Time.realtimeSinceStartup<start+2.5f)
                {
                    var rebased=false;
                    using(actor.Enter())
                    {
                        if(actor.Id==1)
                        {
                            var now=Time.realtimeSinceStartup;
                            if(!zeroed && now>=start) {zeroed=true;zero=now;rebased=true;}
                            var elapsed=now-zero;
                            var input=Pattern(flight,elapsed);
                            lastInput=input;GameInput.Apply(input);
                            if(flightTrace)
                            {
                                if(!traceScheduled) {traceScheduled=true;FlightTrace("first-scheduled",flight,elapsed,input,false,false,sawFlight,actor);}
                                if(!traceZero && elapsed>=0) {traceZero=true;FlightTrace("phase-zero",flight,elapsed,input,false,false,sawFlight,actor);}
                                if(!traceJump && input.Jump>.1f) {traceJump=true;jumpEmitted=true;FlightTrace("jump-edge",flight,elapsed,input,jumpEmitted,sprintEmitted,sawFlight,actor);}
                                if(!traceSprint && input.Sprint>.1f) {traceSprint=true;sprintEmitted=true;FlightTrace("sprint-edge",flight,elapsed,input,jumpEmitted,sprintEmitted,sawFlight,actor);}
                            }
                        }
                        sawFlight|=Player.CurrentState.State==State.Fly;
                    }
                    if(rebased && !Repair) {Shot(session,prefix+"-during",zero+.27f);Shot(session,prefix+"-after",zero+1.3f);Shot(session,prefix+"-moving",zero+1.7f);}
                    yield return null;
                }
                if(flightTrace && actor.Id==1) using(actor.Enter()) FlightTrace("final",flight,Time.realtimeSinceStartup-zero,lastInput,jumpEmitted,sprintEmitted,sawFlight,actor);
                if(!sawFlight) throw new InvalidOperationException("Flight did not execute for actor "+actor.Id);
                if(actor.Id==2) Cue(session,0,Time.realtimeSinceStartup);
                else using(actor.Enter()) GameInput.Apply(default);
                yield return Settle(actor);
                var rig=actor.Player.GetComponent<PlayerSpine>().Anim;var before=rig.AnimationState.GetCurrent(0).TrackTime;var clip=rig.AnimationState.GetCurrent(0).Animation.Name;
                yield return null;
                if(rig.AnimationState.GetCurrent(0).Animation.Name==clip && rig.AnimationState.GetCurrent(0).TrackTime<=before) throw new InvalidOperationException("Host animation stopped after flight");
            }
    }
    private static IEnumerator RemainingChecks(NetworkSession session)
    {
        var second=ActorContexts.Actors[1];
        for(var tap=0;tap<11;tap++)
        {
            if(tap==5)
            {
                session.InBattle=false;session.World.Clear();session.Begin();
                while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
                foreach(var actor in ActorContexts.Actors) using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.Energy=actor.Player.MaxEnergy;}
                Boss.Instance.InvincibleTime=99999;second=ActorContexts.Actors[1];
            }
            yield return Settle(second);
            // Keep the distance fixture away from the native arena wall at x ~= 15.
            foreach(var actor in ActorContexts.Actors) using(actor.Enter())
            {
                var position=new Vector2(-4-actor.Id*1.5f,.17f);
                Player.Rigidbody2D.position=position;actor.Player.transform.position=position;
                Player.Rigidbody2D.linearVelocity=Vector2.zero;actor.Player.PlayerMove.CurrentSpeed=0;
            }
            yield return new WaitForSecondsRealtime(.25f);
            using(second.Enter()) {second.Player.Energy=second.Player.MaxEnergy;second.Player.PlayerMove.CurrentSpeed=0;}
            var costs=Spent(2);var count=DashCount;var accepted=session.AcceptedSprints;
            Cue(session,tap==10?(byte)5:tap%2==0?(byte)3:(byte)4,Time.realtimeSinceStartup+.2f);
            var until=Time.realtimeSinceStartup+3;
            while(DashCount==count)
            {
                if(Time.realtimeSinceStartup>until) throw new TimeoutException("Sprint did not finish: "+tap);
                yield return null;
            }
            Cue(session,0,Time.realtimeSinceStartup);
            yield return new WaitForSecondsRealtime(.15f);
            if(session.AcceptedSprints!=accepted+1 || DashCount!=count+1) throw new InvalidOperationException("One press started multiple sprint actions");
            var settings=second.Player.PlayerSprint.SprintDataSetting;
            if(tap<10 && Mathf.Abs(Spent(2)-costs-settings.SprintCost)>.05f) throw new InvalidOperationException("Short sprint consumed extra energy: "+(Spent(2)-costs));
            if(tap<10 && Mathf.Abs(lastDistance[1]-lastShortDistance[1])>.25f) throw new InvalidOperationException("Short sprint distance is incorrect: "+lastDistance[1]+" expected "+lastShortDistance[1]);
        }
        Shot(session,"sprint-complete",Time.realtimeSinceStartup+.1f);
        yield return new WaitForSecondsRealtime(.5f);
        auditing=true;
        for(var stage=1;stage<=5;stage++)
        {
            while(Boss.Instance.Nexting || !Boss.Instance.InCombat || Boss.Instance.CurrentStageIndex+1!=stage) yield return null;
            Boss.Instance.InvincibleTime=99999;
            var start=Time.realtimeSinceStartup;
            Shot(session,"stage-"+stage+"-entry",start+.2f);
            Shot(session,"stage-"+stage+"-attack",start+(stage==1?5:12));
            var duration=stage==1?8:24;
            if(Boss.Instance.InvincibleStage && Boss.Instance.CurrentDurationTime>0) Shot(session,"stage-"+stage+"-end",start+Mathf.Max(.3f,Boss.Instance.CurrentDurationTime-.5f));
            while(Time.realtimeSinceStartup<start+duration && Boss.Instance.CurrentStageIndex+1==stage) yield return null;
            if(Boss.Instance.CurrentStageIndex+1!=stage) continue;
            Shot(session,"stage-"+stage+"-end",Time.realtimeSinceStartup+.1f);
            yield return new WaitForSecondsRealtime(.4f);
            Boss.Instance.InvincibleTime=0;Boss.Instance.CurHP=0;
        }
        auditing=false;
        var finish=Time.realtimeSinceStartup+8;
        while(!CoopSession.Finished && Time.realtimeSinceStartup<finish) yield return null;
        if(!CoopSession.Finished) CoopSession.Complete(true);
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"visual-result.json"),JsonConvert.SerializeObject(new {Passed=true,Dashes=dashes,Effects=effects,Network=session.Report},Formatting.Indented));
        Complete=true;session.Send(Message.TestCue,w=>w.Put((byte)2));
        Plugin.Log.LogInfo("VISUALTEST COMPLETE dashes="+dashes.Count+" distinct-stage-effects="+effects.Count);
    }
    internal static IEnumerator BossVisuals(NetworkSession session)
    {
        auditing=true;
        var boss=Boss.Instance;
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) actor.Player.InvincibleTime=99999;
        for(var stage=boss.CurrentStageIndex;stage<boss.Stages.Count;stage++)
        {
            bool Ended()=>CoopSession.Finished || CoopSession.Hero?.Camp.Phase==CampPhase.Rewards;
            yield return HeroCampTest.Wait("visual stage "+stage,()=>Ended() || boss.CurrentStageIndex>=stage && !boss.Nexting && boss.InCombat,45);
            if(Ended()) break;
            stage=boss.CurrentStageIndex;
            boss.InvincibleTime=99999;
            var deadline=Time.realtimeSinceStartup+22;
            while(!Ended() && boss.CurrentStageIndex==stage && Time.realtimeSinceStartup<deadline) yield return null;
            if(Ended() || stage+1==boss.Stages.Count) break;
            if(stage==boss.CurrentStageIndex && !boss.Nexting) {boss.InvincibleTime=0;boss.CurHP=0;}
        }
        auditing=false;
        Complete=true;session.Send(Message.TestCue,w=>w.Put((byte)2));
        yield return new WaitForSecondsRealtime(.5f);
        Plugin.Log.LogInfo("VISUALTEST COMPLETE repair "+boss.name);
        if(CoopSession.InBossFlow && !CoopSession.Finished) CoopSession.Complete(true);
    }
}

[HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
internal static class VisualHeroBattleSelection
{
    private static int Choose(List<int> eligible)
    {
        if(!VisualTest.HeroRepair || !CoopSession.Host || CoopSession.Hero?.Camp.Committing!=true || !int.TryParse(Environment.GetEnvironmentVariable("THOIFNET_VISUAL_HERO_LEVEL"),out var level))
            return ToolFun.GetRandomIndex(eligible);
        var cfg=BaseSingleTon<ConfigManager>.Instance;
        var award=eligible.Single(id=>cfg.cfgTask[cfg.cfgHeroModeLevelAward[id].taskID].levels.Contains(level));
        return eligible.IndexOf(award);
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var choose=AccessTools.Method(typeof(ToolFun),nameof(ToolFun.GetRandomIndex),generics:new[]{typeof(int)});
        foreach(var instruction in instructions)
        {
            if(instruction.Calls(choose)) instruction.operand=AccessTools.Method(typeof(VisualHeroBattleSelection),nameof(Choose));
            yield return instruction;
        }
    }
}

[HarmonyPatch(typeof(PlayerSprint),nameof(PlayerSprint.OnEnter))]
internal static class AuditSprintBegin {private static void Prefix(PlayerSprint __instance)=>VisualTest.SprintBegin(__instance);}
[HarmonyPatch(typeof(PlayerSprint),nameof(PlayerSprint.OnExit))]
internal static class AuditSprintEnd {private static void Prefix(PlayerSprint __instance)=>VisualTest.SprintEnd(__instance);}
[HarmonyPatch(typeof(Player),"set_Energy")]
internal static class AuditEnergySpend
{
    private static void Prefix(Player __instance,out float __state)=>__state=VisualTest.Enabled?__instance.Energy:0;
    private static void Postfix(Player __instance,float __state)=>VisualTest.Spend(__instance,__state);
}
#endif
