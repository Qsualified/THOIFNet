using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

// Test-only companion: the published DLL stays byte-identical during baseline measurement.
[BepInPlugin("org.dongfang.thoifnet.validation","THOIFNet validation driver","1.0.0")]
[BepInDependency("org.dongfang.thoifnet")]
public sealed class Driver : BaseUnityPlugin
{
    private static readonly Assembly mod=AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="THOIFNet");
    private static Type T(string name)=>mod.GetType("THOIFNet."+name,true);
    private static readonly FieldInfo active=AccessTools.Field(T("CoopSession"),"Active"),starting=AccessTools.Field(T("CoopSession"),"Starting"),finished=AccessTools.Field(T("CoopSession"),"Finished"),host=AccessTools.Field(T("CoopSession"),"Host"),instance=AccessTools.Field(T("NetworkSession"),"Instance"),epoch=AccessTools.Field(T("NetworkSession"),"Epoch"),world=AccessTools.Field(T("NetworkSession"),"World"),stage=AccessTools.Field(T("WorldReplication"),"BossStage"),sync=AccessTools.Field(T("Performance"),"SyncTicks"),context=AccessTools.Field(T("Performance"),"ContextTicks");
    private static readonly PropertyInfo entities=AccessTools.Property(T("WorldReplication"),"EntityCount"),sent=AccessTools.Property(T("NetworkSession"),"SentBytes"),received=AccessTools.Property(T("NetworkSession"),"ReceivedBytes");
    private struct Frame
    {
        public uint Round;
        public int Stage,Entities,Gc0,Gc1,Gc2;
        public float Time,FrameMs,WallFrameMs,SyncMs,ContextMs;
        public float BaseX,BaseY,BaseZ,FinalX,FinalY,FinalZ;
    }
    private static readonly Frame[] frames=new Frame[60000];
    private static int count;
    private static long lastTick=Stopwatch.GetTimestamp();
    private static object? lastNetwork;
    private static bool captured;
    private static float firstBeam=-1;
    private static readonly bool capture=Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_CAPTURE")=="1";
    private static readonly int width=int.Parse(Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_WIDTH")??"1920");
    private static string Scenario=>Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_SCENARIO")??"default";
    private void Awake()
    {
        if(Environment.GetCommandLineArgs().Contains("--thoifnet-packaged-startup"))
        {
            var startup=new Harmony("org.dongfang.thoifnet.validation.startup");
            startup.Patch(AccessTools.PropertyGetter(typeof(CrossPlatformFileManager),"SaveRoot"),
                prefix:new HarmonyMethod(typeof(Driver),nameof(StartupSaveRoot)));
            startup.Patch(AccessTools.Method(typeof(CrossPlatformFileManager),nameof(CrossPlatformFileManager.GetSaveFilePath)),
                prefix:new HarmonyMethod(typeof(Driver),nameof(StartupSavePath)));
            startup.Patch(AccessTools.Method(typeof(BackupManager),"InitializeBackupPath"),
                prefix:new HarmonyMethod(typeof(Driver),nameof(StartupBackupPath)));
            startup.Patch(AccessTools.Method(typeof(MainMenuPanel),"DelayShow"),
                postfix:new HarmonyMethod(typeof(Driver),nameof(StartupMenu)));
            UnityEngine.Debug.Log("PACKAGED STARTUP save isolation ready");
            return;
        }
        if(!Environment.GetCommandLineArgs().Contains("--thoifnet-isolated")) throw new InvalidOperationException("Validation driver requires save isolation");
        var harmony=new Harmony("org.dongfang.thoifnet.validation");
        if(Scenario=="aya-slash")
        {
            AyaSlashTrace.Install(harmony);
            return;
        }
        harmony.Patch(AccessTools.Method(T("EquipmentCatalog"),"Initialize"),postfix:new HarmonyMethod(typeof(Driver),nameof(Configure)));
        harmony.Patch(AccessTools.Method(T("Performance"),"Tick"),prefix:new HarmonyMethod(typeof(Driver),nameof(Sample)));
        if(Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_COLLISION")=="1") harmony.Patch(AccessTools.Method(typeof(Bullet),"OnTriggerEnter2D"),prefix:new HarmonyMethod(typeof(Driver),nameof(CollisionBefore)),finalizer:new HarmonyMethod(typeof(Driver),nameof(CollisionFailure)));
        if(Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_HOLD")!=null) harmony.Patch(AccessTools.PropertySetter(typeof(Boss),nameof(Boss.CurHP)),prefix:new HarmonyMethod(typeof(Driver),nameof(HoldStage)));
        if(Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_EARLY_COLLISION")=="1") harmony.Patch(AccessTools.Method(T("BattleVisuals"),"TrackKnown"),postfix:new HarmonyMethod(typeof(Driver),nameof(EarlyCollision)));
        if(Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_PAUSE_INPUT")!=null) harmony.Patch(AccessTools.Method(T("ClientInputs"),"Capture"),prefix:new HarmonyMethod(typeof(Driver),nameof(PauseInput)));
        if(Scenario=="room") harmony.Patch(AccessTools.Method(T("Plugin"),"NetworkTest"),prefix:new HarmonyMethod(typeof(Driver),nameof(RoomPrefix)));
        StartCoroutine(Resolution());
    }

    private static string StartupSaves=>Path.Combine(Paths.GameRootPath,"PackagedStartupSaves");

    // The new game no longer logs the main menu transition in retail builds.
    private static void StartupMenu(MainMenuPanel __instance)
    {
        if(__instance.gameObject.activeInHierarchy && __instance.m_Step==0)
            UnityEngine.Debug.Log("PACKAGED STARTUP main menu ready");
    }

    private static bool StartupSaveRoot(ref string __result)
    {
        __result=StartupSaves;
        return false;
    }

    private static bool StartupSavePath(string fileName,ref string __result)
    {
        __result=Path.GetFullPath(Path.Combine(StartupSaves,fileName));
        if(!__result.StartsWith(StartupSaves+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Packaged startup save escaped the fixture: "+__result);
        return false;
    }

    private static void StartupBackupPath(BackupManager __instance) =>
        __instance.backupRootPath=Path.Combine(StartupSaves,"Backups");

    private static bool pauseSeen;
    private static void PauseInput(object[] __args)
    {
        if((bool)host.GetValue(null)!) return;
        var round=(uint)epoch.GetValue(instance.GetValue(null))!;
        var firstBoss=(uint)AccessTools.Field(T("NetworkSession"),"FirstTestBossEpoch").GetValue(instance.GetValue(null))!;
        if(Scenario=="room"?round!=firstBoss:round<=firstBoss) return;
        var plugin=AccessTools.Field(T("Plugin"),"Instance").GetValue(null);
        var paused=(bool)AccessTools.Field(T("Plugin"),"Paused").GetValue(plugin)!;
        pauseSeen|=paused;
        var shoot=pauseSeen && (!paused || Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_PAUSE_INPUT")=="hold");
        AccessTools.Field(__args[0].GetType(),"Shoot").SetValue(__args[0],shoot?1f:0f);
    }
    private static bool RoomPrefix(bool host,ref IEnumerator __result) {__result=RoomNetwork(host);return false;}
    private static IEnumerator RoomNetwork(bool isHost)
    {
        while(MainMenuPanel.Instance==null || !MainMenuPanel.Instance.gameObject.activeInHierarchy) yield return null;
        var original=BaseSingleTon<SaveManager>.Instance.CurSave1Data;
        var plugin=AccessTools.Field(T("Plugin"),"Instance").GetValue(null);
        var network=Activator.CreateInstance(T("NetworkSession"),BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,new object[]{isHost},null)!;
        AccessTools.Field(T("Plugin"),"network").SetValue(plugin,network);
        var lobby=AccessTools.Field(T("NetworkSession"),"Lobby").GetValue(network)!;
        var toggle=AccessTools.Method(T("EquipmentLobby"),"ToggleReady");
        if(isHost) {if(!(bool)AccessTools.Method(T("NetworkSession"),"Listen").Invoke(network,new object[]{17777,System.Net.IPAddress.Loopback})!) throw new InvalidOperationException("ROOMTEST port busy");}
        else if(!(bool)AccessTools.Method(T("NetworkSession"),"Connect",new[]{typeof(string),typeof(int)}).Invoke(network,new object[]{"127.0.0.1",17777})!) throw new InvalidOperationException("ROOMTEST connect failed");
        yield return (IEnumerator)AccessTools.Method(T("HeroExpeditionTest"),"EnterFromRoom").Invoke(null,new object[]{network,"driver"})!;
        var firstBoss=(uint)AccessTools.Field(T("NetworkSession"),"FirstTestBossEpoch").GetValue(network)!;
        var selecting=AccessTools.Field(T("EquipmentLobby"),"Selecting");
        var enterEquipment=AccessTools.Method(T("EquipmentLobby"),"EnterEquipment");
        if(isHost) enterEquipment.Invoke(lobby,null);
        while((bool)selecting.GetValue(lobby)!) yield return null;
        toggle.Invoke(lobby,null);
        if(isHost)
        {
            while(!(bool)AccessTools.PropertyGetter(T("EquipmentLobby"),"BothReady").Invoke(lobby,null)!) yield return null;
            AccessTools.Method(T("NetworkSession"),"Begin").Invoke(network,null);
            while((bool)starting.GetValue(null)! || !(bool)AccessTools.Field(T("NetworkSession"),"RemoteReady").GetValue(network)! || Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
            yield return new WaitForSecondsRealtime(.5f);
            AccessTools.Method(T("Plugin"),"OpenPause").Invoke(plugin,null);
            yield return new WaitForSecondsRealtime(.6f);
            AccessTools.Method(T("Plugin"),"ClosePause").Invoke(plugin,null);
            var shotDeadline=Time.realtimeSinceStartup+5;
            while(((int[])AccessTools.Field(T("ActionDiagnostics"),"Shots").GetValue(null)!)[1]==0)
            {if(Time.realtimeSinceStartup>shotDeadline) throw new InvalidOperationException("ROOMTEST held shot did not resume after pause");yield return null;}
            UnityEngine.Debug.Log("ROOMTEST PASS held shooting resumes after pause through native fire checks");
            AccessTools.Method(T("CoopSession"),"Complete").Invoke(null,new object[]{true});
            AccessTools.Method(T("EquipmentLobby"),"ReturnSelectionFromBattle").Invoke(lobby,null);
        }
        var campOverlay=AccessTools.PropertyGetter(T("CoopSession"),"CampOverlay");
        while(!(bool)campOverlay.Invoke(null,null)! || (bool)starting.GetValue(null)! ||
            (uint)epoch.GetValue(network)!!=firstBoss+1) yield return null;
        var ready=(bool[])AccessTools.Field(T("EquipmentLobby"),"Ready").GetValue(lobby)!;
        if(isHost?ready.Any(v=>v):ready[1])
            throw new InvalidOperationException("ROOMTEST preparation readiness was not reset");
        if(isHost)
        {
            var encounter=Activator.CreateInstance(T("EncounterSelection"),BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,new object[]{2,false,0},null)!;
            AccessTools.Method(T("EquipmentLobby"),"SelectEncounter").Invoke(lobby,new[]{encounter});
            enterEquipment.Invoke(lobby,null);
        }
        while((bool)selecting.GetValue(lobby)!) yield return null;
        while((int)AccessTools.Field(T("EncounterSelection"),"Boss").GetValue(AccessTools.Field(T("EquipmentLobby"),"Encounter").GetValue(lobby))!!=2) yield return null;
        toggle.Invoke(lobby,null);
        var verified=Path.GetFullPath(Path.Combine(Paths.GameRootPath,"..","room-second-"+Environment.GetEnvironmentVariable("THOIFNET_FRONTEND_RUN")));
        if(isHost)
        {
            while(!(bool)AccessTools.PropertyGetter(T("EquipmentLobby"),"BothReady").Invoke(lobby,null)!) yield return null;
            AccessTools.Method(T("NetworkSession"),"Begin").Invoke(network,null);
            while((bool)starting.GetValue(null)! || !(bool)AccessTools.Field(T("NetworkSession"),"RemoteReady").GetValue(network)! || Boss.Instance==null) yield return null;
            if(BaseMonoSingleTon<GameManager>.Instance.CurLevel!=2 || !BaseMonoSingleTon<GameManager>.Instance.PracticeMode) throw new InvalidOperationException("ROOMTEST wrong second encounter");
            File.WriteAllText(verified,"");
        }
        else
        {
            while((uint)epoch.GetValue(network)!<firstBoss+2 || (bool)starting.GetValue(null)! || (int)AccessTools.Field(T("WorldReplication"),"ReceivedSnapshots").GetValue(world.GetValue(network))!<70 || !File.Exists(verified)) yield return null;
            if(BaseMonoSingleTon<GameManager>.Instance.CurLevel!=2 || !BaseMonoSingleTon<GameManager>.Instance.PracticeMode) throw new InvalidOperationException("ROOMTEST client second encounter differs");
            AccessTools.Method(T("Plugin"),"LeaveRoom").Invoke(plugin,new object[]{true});
        }
        var leaving=AccessTools.Field(T("Plugin"),"LeavingRoom");
        while((bool)active.GetValue(null)! || (bool)leaving.GetValue(plugin)!) yield return null;
        // Cross the native camp achievement timer's 7 s delay after the room has closed.
        yield return new WaitForSeconds(8);
        if(!ReferenceEquals(original,BaseSingleTon<SaveManager>.Instance.CurSave1Data) || (bool)active.GetValue(null)!) throw new InvalidOperationException("ROOMTEST final save restore failed");
        var directory=(string)AccessTools.Field(T("Plugin"),"SaveDirectory").GetValue(null)!;
        File.WriteAllText(Path.Combine(directory,"room-result.json"),JsonConvert.SerializeObject(new {Passed=true,Version=(string)AccessTools.Field(T("Plugin"),"Version").GetRawConstantValue()!,ModSha256=AccessTools.PropertyGetter(T("NetworkSession"),"ModHash").Invoke(null,null),Role=isHost?"host":"client",Epoch=(uint)epoch.GetValue(network)!,OriginalSaveRestored=true,ReadyReset=true,SecondBoss=2,Practice=true},Formatting.Indented));
        UnityEngine.Debug.Log("ROOMTEST PASS return to preparation, switch Boss, new epoch, leave and restore");
        yield return new WaitForSecondsRealtime(1);Application.Quit();
    }
    private static bool earlyCollision;
    private static void EarlyCollision(GameObject clone)
    {
        if(earlyCollision || !clone.TryGetComponent<Summon>(out var summon)) return;
        var collider=summon.GetComponentsInChildren<Collider2D>().First(c=>c.CompareTag("EnemyClone") || c.CompareTag("EnemyClone1"));
        var bullet=UnityEngine.Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None).First(b=>!b.isFromEnemy && !b.isDestoryed && b.CanInteraction && b.CanHitTarget);
        earlyCollision=true;UnityEngine.Debug.Log("EARLY COLLISION FIXTURE center="+(summon.Center!=null)+" simulated="+summon.GetComponent<Rigidbody2D>().simulated);
        if(summon.GetComponent<Rigidbody2D>().simulated) AccessTools.Method(typeof(Bullet),"OnTriggerEnter2D").Invoke(bullet,new object[]{collider});
        else summon.StartCoroutine(AfterSummonStart(summon));
    }
    private static IEnumerator AfterSummonStart(Summon summon)
    {
        yield return null;
        if(!summon.GetComponent<Rigidbody2D>().simulated || summon.Center==null) throw new InvalidOperationException("Native summon physics was not restored after Start");
        UnityEngine.Debug.Log("EARLY COLLISION FIXTURE PASS native initialization precedes physics; colliders="+summon.GetComponentsInChildren<Collider2D>(true).Count(c=>c.enabled));
    }
    private static Boss? holdBoss;
    private static int holdStage=-1;
    private static float holdAt;
    private static bool HoldStage(Boss __instance,float value)
    {
        if(value>0) return true;
        if(holdBoss!=__instance || holdStage!=__instance.CurrentStageIndex) {holdBoss=__instance;holdStage=__instance.CurrentStageIndex;holdAt=Time.realtimeSinceStartup;}
        return Time.realtimeSinceStartup-holdAt>=float.Parse(Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_HOLD"));
    }
    private static void CollisionBefore(Bullet __instance,Collider2D collision)
    {
        if(__instance.isFromEnemy) return;
        var patrol=collision.GetComponentInParent<Patrol>();
        if((collision.CompareTag("EnemyClone") || collision.CompareTag("EnemyClone1")) && patrol!=null && patrol.Center==null || collision.CompareTag("BossCore") && Boss.Instance==null)
            UnityEngine.Debug.Log("COLLISION BEFORE uninitialized: "+__instance.name+" type="+__instance.BulletType+" target="+collision.name+" tag="+collision.tag+" patrol="+(patrol!=null?patrol.name:"none"));
    }
    private static Exception? CollisionFailure(Exception? __exception,Bullet __instance,Collider2D collision)
    {
        if(__exception!=null)
        {
            var boss=Boss.Instance;var patrol=collision.GetComponentInParent<Patrol>();var part=collision.GetComponentInParent<BossPart>();
            UnityEngine.Debug.Log("COLLISION FAILURE "+JsonConvert.SerializeObject(new {Bullet=__instance.name,__instance.BulletType,__instance.isFromEnemy,__instance.isDestoryed,Collision=collision.name,collision.tag,Parents=collision.GetComponentsInParent<Transform>(true).Select(t=>new{t.name,Components=t.GetComponents<Component>().Where(c=>c!=null).Select(c=>c.GetType().Name).ToArray()}).ToArray(),Boss=boss!=null?boss.name:null,BossCenter=boss!=null && boss.中心点!=null,Patrol=patrol!=null?patrol.name:null,Center=patrol!=null && patrol.Center!=null,Part=part!=null?part.name:null,Player=Player.Instance!=null?Player.Instance.name:null,MultiBoss=BaseMonoSingleTon<GameManager>.Instance.多Boss}));
        }
        return __exception;
    }
    private static void Configure()
    {
        if(Scenario!="laser") return;
        var field=AccessTools.Field(T("EquipmentCatalog"),"Default");var choice=field.GetValue(null)!;
        field.SetValue(null,Activator.CreateInstance(choice.GetType(),BindingFlags.Instance|BindingFlags.NonPublic,null,new[]{(object)103,(AccessTools.Field(choice.GetType(),"Q")?.GetValue(choice)??AccessTools.Property(choice.GetType(),"Q").GetValue(choice))!,(AccessTools.Field(choice.GetType(),"E")?.GetValue(choice)??AccessTools.Property(choice.GetType(),"E").GetValue(choice))!},null));
    }
    private IEnumerator Resolution()
    {
        for(var i=0;i<15;i++)
        {
            yield return new WaitForSecondsRealtime(1);
            if(Screen.width!=width || Screen.height!=width*9/16) Screen.SetResolution(width,width*9/16,FullScreenMode.Windowed);
        }
    }
    private static void Sample()
    {
        var tick=Stopwatch.GetTimestamp();var wall=(float)((tick-lastTick)*1000.0/Stopwatch.Frequency);lastTick=tick;
        var network=instance.GetValue(null);if(network!=null) lastNetwork=network;
        if(!(bool)active.GetValue(null)! || (bool)starting.GetValue(null)! || (bool)finished.GetValue(null)! || Time.timeScale==0 || network==null) return;
        var state=world.GetValue(network)!;var isHost=(bool)host.GetValue(null)!;
        var basis=CameraFollow.Instance.transform.position;var final=Camera.main.transform.position;
        if(count<frames.Length) frames[count++]=new Frame {Round=(uint)epoch.GetValue(network)!,Stage=isHost?(Boss.Instance!=null?Boss.Instance.CurrentStageIndex+1:0):(int)stage.GetValue(state)!,Time=Time.realtimeSinceStartup,FrameMs=Time.unscaledDeltaTime*1000,WallFrameMs=wall,SyncMs=(long)sync.GetValue(null)!*1000f/Stopwatch.Frequency,ContextMs=(long)context.GetValue(null)!*1000f/Stopwatch.Frequency,Entities=(int)entities.GetValue(state)!,Gc0=GC.CollectionCount(0),Gc1=GC.CollectionCount(1),Gc2=GC.CollectionCount(2),BaseX=basis.x,BaseY=basis.y,BaseZ=basis.z,FinalX=final.x,FinalY=final.y,FinalZ=final.z};
        if(inspectSky && !skyCaptured && (isHost?Boss.Instance!=null && Boss.Instance.CurrentStageIndex>=2:(int)stage.GetValue(state)!>=3) && count%30==0) InspectSky();
        if(capture && !captured && count>800 && count%20==0) captured=Capture();
    }
    private static bool skyCaptured;
    private static readonly bool inspectSky=Environment.GetEnvironmentVariable("THOIFNET_VALIDATION_SKY")=="1";
    private static void InspectSky()
    {
        var rigs=UnityEngine.Object.FindObjectsByType<Spine.Unity.SkeletonAnimation>(FindObjectsInactive.Include,FindObjectsSortMode.None).Where(r=>r.name.Contains("星空")).ToArray();
        if(!rigs.Any(r=>r.gameObject.activeInHierarchy)) return;
        string NodePath(Transform t) {var path=t.name;while(t.parent!=null){t=t.parent;path=t.name+"/"+path;}return path;}
        var rows=rigs.Select(r=>{
            var renderer=r.GetComponent<MeshRenderer>();var block=new MaterialPropertyBlock();renderer.GetPropertyBlock(block);
            var mesh=r.GetComponent<MeshFilter>().sharedMesh;
            return new {Path=NodePath(r.transform),r.gameObject.activeInHierarchy,renderer.enabled,renderer.sortingLayerID,renderer.sortingOrder,BlockEmpty=block.isEmpty,r.pmaVertexColors,r.tintBlack,
                VertexColors=mesh.colors32.Distinct().Select(c=>c.ToString()).ToArray(),
                Slots=r.Skeleton.Slots.Items.Take(r.Skeleton.Slots.Count).Select(v=>new {v.Data.Name,v.R,v.G,v.B,v.A}).ToArray(),
                Materials=renderer.sharedMaterials.Select(m=>new {m.name,Shader=m.shader.name,m.renderQueue,m.shaderKeywords,Properties=Enumerable.Range(0,m.shader.GetPropertyCount()).Select(i=>{
                    var n=m.shader.GetPropertyName(i);var type=m.shader.GetPropertyType(i).ToString();
                    string value=type=="Color"?m.GetColor(n).ToString("F4"):type=="Vector"?m.GetVector(n).ToString("F4"):type=="Texture"?(m.GetTexture(n)!=null?m.GetTexture(n).name:"null"):m.GetFloat(n).ToString("R");
                    var bv=type=="Color"?block.GetColor(n).ToString("F4"):type=="Vector"?block.GetVector(n).ToString("F4"):type=="Texture"?(block.GetTexture(n)!=null?block.GetTexture(n).name:"null"):block.GetFloat(n).ToString("R");
                    return new {Name=n,Type=type,Value=value,Block=bv};}).ToArray()}).ToArray()};}).ToArray();
        var directory=(string)AccessTools.Field(T("Plugin"),"SaveDirectory").GetValue(null)!;
        File.WriteAllText(Path.Combine(directory,"sky-materials.json"),JsonConvert.SerializeObject(rows,Formatting.Indented));
        skyCaptured=true;
    }
    private static bool Capture()
    {
        var directory=(string)AccessTools.Field(T("Plugin"),"SaveDirectory").GetValue(null)!;
        string PathOf(Transform t) {var path=t.name;while(t.parent!=null){t=t.parent;path=t.name+"/"+path;}return path;}
        var views=UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include,FindObjectsSortMode.None).Where(r=>PathOf(r.transform).Contains("激光") || PathOf(r.transform).Contains("Laser")).Select(r=>new {Path=PathOf(r.transform),r.enabled,r.gameObject.activeInHierarchy,Position=r.transform.position.ToString("F5"),Rotation=r.transform.eulerAngles.ToString("F5"),Scale=r.transform.lossyScale.ToString("F5"),LocalPosition=r.transform.localPosition.ToString("F5"),LocalRotation=r.transform.localEulerAngles.ToString("F5"),LocalScale=r.transform.localScale.ToString("F5"),Particle=r.GetComponent<ParticleSystem>() is ParticleSystem ps?new{ps.isPlaying,ps.isEmitting,ps.particleCount,Space=ps.main.simulationSpace.ToString(),Scaling=ps.main.scalingMode.ToString(),ps.main.playOnAwake,ps.main.prewarm,ps.main.loop,Speed=ps.main.startSpeed.constant,Lifetime=ps.main.startLifetime.constant,Emission=ps.emission.enabled,Rate=ps.emission.rateOverTime.constant,Bursts=Enumerable.Range(0,ps.emission.burstCount).Select(i=>new{ps.emission.GetBurst(i).time,Count=ps.emission.GetBurst(i).count.constant}).ToArray(),SubEmitters=Enumerable.Range(0,ps.subEmitters.subEmittersCount).Select(i=>ps.subEmitters.GetSubEmitterType(i).ToString()+":"+ps.subEmitters.GetSubEmitterSystem(i).name).ToArray(),ShapeRotation=ps.shape.rotation.ToString("F5"),ShapeScale=ps.shape.scale.ToString("F5")}:null}).ToArray();
        if(!views.Any(v=>v.activeInHierarchy && v.enabled && v.Path.Contains("主角小激光"))) return false;
        if(firstBeam<0) firstBeam=Time.realtimeSinceStartup;
        if(Time.realtimeSinceStartup-firstBeam<.4f) return false;
        File.WriteAllText(Path.Combine(directory,"laser-inspection.json"),JsonConvert.SerializeObject(views,Formatting.Indented));
        ScreenCapture.CaptureScreenshot(Path.Combine(directory,"laser-inspection.png"));
        return true;
    }
    private void OnApplicationQuit()
    {
        if(Scenario=="aya-slash")
        {
            AyaSlashTrace.Save((string)AccessTools.Field(T("Plugin"),"SaveDirectory").GetValue(null)!);
            return;
        }
        if(count==0) return;
        var rows=frames.Take(count).ToArray();
        object Aggregate(Frame[] values) {var ms=values.Select(v=>v.FrameMs).OrderBy(v=>v).ToArray();var wall=values.Select(v=>v.WallFrameMs).OrderBy(v=>v).ToArray();return new{Frames=ms.Length,WallAverageFps=1000/wall.Average(),WallP95Ms=wall[(int)((wall.Length-1)*.95)],WallP99Ms=wall[(int)((wall.Length-1)*.99)],WallMaxMs=wall.Last(),WallOver50Ms=wall.Count(v=>v>50),AverageFps=1000/ms.Average(),P95Ms=ms[(int)((ms.Length-1)*.95)],P99Ms=ms[(int)((ms.Length-1)*.99)],MaxMs=ms.Last(),Over50Ms=ms.Count(v=>v>50),SyncAverageMs=values.Average(v=>v.SyncMs),ContextAverageMs=values.Average(v=>v.ContextMs),MaxEntities=values.Max(v=>v.Entities),Gc0=values.Last().Gc0-values.First().Gc0};}
        string hash;using(var sha=SHA256.Create()) using(var file=File.OpenRead(mod.Location)) hash=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant();
        var directory=(string)AccessTools.Field(T("Plugin"),"SaveDirectory").GetValue(null)!;
        File.WriteAllText(Path.Combine(directory,"comparison.json"),JsonConvert.SerializeObject(new {ModSha256=hash,Scenario,Resolution=Screen.width+"x"+Screen.height,Quality=QualitySettings.names[QualitySettings.GetQualityLevel()],VSync=QualitySettings.vSyncCount,TargetFrameRate=Application.targetFrameRate,Role=(bool)host.GetValue(null)!?"host":"client",Summary=Aggregate(rows),Stages=rows.GroupBy(v=>new{v.Round,v.Stage}).Select(g=>new{g.Key.Round,g.Key.Stage,Statistics=Aggregate(g.ToArray())}).ToArray(),SentBytes=lastNetwork!=null?sent.GetValue(lastNetwork):null,ReceivedBytes=lastNetwork!=null?received.GetValue(lastNetwork):null,Frames=rows},Formatting.None));
    }
}
