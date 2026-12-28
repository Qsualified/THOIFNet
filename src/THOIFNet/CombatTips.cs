using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Native stage declarations (including the invincibility warning), with UI-only playback.
internal static class CombatTips
{
    private sealed class Tip
    {
        internal uint Id,Epoch;internal string Key="";internal GameObject? Root;
        internal bool Seen;internal float NextInspect;
        internal Vector2 Position;internal float Start,End=float.PositiveInfinity;internal bool Sent;
    }
    private static readonly Dictionary<string,GameObject> prefabs=new Dictionary<string,GameObject>();
    private static readonly GuestViewTemplates templates=new(16);
    private static readonly Dictionary<string,AsyncOperationHandle<GameObject>> heroHandles=new(StringComparer.Ordinal);
    private static uint heroGeneration;
    private static readonly ConditionalWeakTable<BossStageBase,object> declarations=new();
    private static object batch=new();
    private static readonly Dictionary<uint,Tip> tips=new Dictionary<uint,Tip>();
    private static readonly List<uint> retired=new List<uint>();
    private static readonly List<string> history=new List<string>();
    private static uint sequence,lastSequence,nextId;
    internal static int Received,Visible,VisibleWarnings;
    internal static void Cache(string key,GameObject prefab)
    {
        prefabs[key]=prefab;
        if(!CoopSession.Host) templates.Prepare(prefab,Inert);
    }
    internal static AsyncOperationHandle<GameObject> BeginHeroPrefab(string path)
    {
        if(!heroHandles.TryGetValue(path,out var handle)) heroHandles.Add(path,handle=EquipmentVisuals.BeginPrefabLoad(path));
        return handle;
    }

    internal static bool TryHeroLoad(string path,out AsyncOperationHandle<GameObject> handle) =>
        heroHandles.TryGetValue(path,out handle);

    internal static GameObject? HeroPrefab(string path)
    {
        var handle=heroHandles[path];
        return handle.IsDone?EquipmentVisuals.LoadedPrefab(path,handle):null;
    }

    internal static async Task LoadCampPlayerVisuals(string path)
    {
        var generation=heroGeneration;
        var player=BeginHeroPrefab(path);
        await player.Task;
        if(generation!=heroGeneration) return;
        var prefab=EquipmentVisuals.LoadedPrefab(path,player);
        BattleVisuals.RegisterCampMovement(prefab);
        if(CoopSession.Host) await PlayerMarkers.Prewarm(prefab);
    }

    internal static async Task LoadHeroDeclarations(RowCfgLevel level,string bossPath)
    {
        var generation=heroGeneration;
        var playerPath=DataMgr.AssetPathDic[level.playerId];
        var player=BeginHeroPrefab(playerPath);
        var boss=BeginHeroPrefab(bossPath);
        foreach(var path in BattleVisuals.ConfiguredBulletAssets(level)) BeginHeroPrefab(path);
        await player.Task;
        if(generation!=heroGeneration) return;
        await Task.WhenAll(boss.Task,PlayerMarkers.Prewarm(EquipmentVisuals.LoadedPrefab(playerPath,player)));
        if(generation!=heroGeneration) return;

        // The first registered path determines the wire key, even when two assets share a reference.
        var playerPrefab=EquipmentVisuals.LoadedPrefab(playerPath,player);
        EquipmentVisuals.RegisterPlayerLasers(playerPrefab);
        BattleVisuals.Register("player",playerPrefab);
        BattleVisuals.Register(level.bossId,EquipmentVisuals.LoadedPrefab(bossPath,boss));
        foreach(var path in BattleVisuals.BulletAssets(level))
        {
            var bullet=BeginHeroPrefab(path);
            await bullet.Task;
            if(generation!=heroGeneration) return;
            BattleVisuals.Register(path,EquipmentVisuals.LoadedPrefab(path,bullet));
        }
        var declarations=BattleVisuals.Prefabs.SelectMany(p=>p.GetComponentsInChildren<BossStageBase>(true))
            .Select(stage=>stage.XuanYanPath).Where(key=>!string.IsNullOrEmpty(key)).Distinct()
            .Select(key=>(Key:key,Load:BeginHeroPrefab(DataMgr.AssetPathDic[key]))).ToArray();
        await Task.WhenAll(declarations.Select(d=>d.Load.Task));
        if(generation!=heroGeneration) return;
        foreach(var declaration in declarations)
            Cache(declaration.Key,EquipmentVisuals.LoadedPrefab(DataMgr.AssetPathDic[declaration.Key],declaration.Load));
    }
    internal static object Report=>new {Received,Visible,VisibleWarnings,Declarations=history.ToArray(),Active=tips.Count,Resources=prefabs.Select(p=>new {p.Key,Scripts=p.Value.GetComponentsInChildren<MonoBehaviour>(true).Select(m=>m.GetType().Name).ToArray()}).ToArray()};
    // A stage declares only once. Keep the original batch across the asset await
    // without retaining unloaded stages or tying a warning to the current player.
    internal static void Track(BossStageBase stage) => declarations.GetValue(stage, _=>batch);

    internal static bool CanShow(BossStageBase stage)
    {
        if(!declarations.TryGetValue(stage,out var origin)) return true;
        if(origin!=batch || !stage || !CoopSession.Active || !CoopSession.Host ||
            CoopSession.Unsafe || CoopSession.Finished) return false;
        var boss=stage.Instance;
        if(!boss) return false;
        // Practice replaces Stages with a one-element list. Match the actual
        // component on its own boss. Reisen can request a declaration separately
        // from OnEnter, and Doremy's clones have their own stage lists.
        int index=boss.CurrentStageIndex;
        return boss.Stages!=null && index>=0 && index<boss.Stages.Count && boss.Stages[index]==stage;
    }

    internal static GameObject Spawn(GameObject prefab,Transform parent,string declaration)
    {
        var clone=Object.Instantiate(prefab,parent);
        if(!CoopSession.Active || !CoopSession.Host || NetworkSession.Instance is not { InBattle:true } session) return clone;
        var tip=new Tip {Id=++nextId,Epoch=session.Epoch,Key=declaration,Root=clone,Start=Time.realtimeSinceStartup};
        tips.Add(tip.Id,tip);var life=clone.AddComponent<AnnouncementLifetime>();life.Id=tip.Id;life.Epoch=session.Epoch;
        return clone;
    }
    internal static void Destroyed(uint id,uint epoch)
    {
        var session=NetworkSession.Instance;
        if(session==null || !session.Host || session.Epoch!=epoch || !tips.TryGetValue(id,out var tip)) return;
        if(tip.Sent) session.Send(Message.CombatTip,w=>{w.Put(epoch);w.Put(++sequence);w.Put(false);w.Put(id);w.Put(Time.realtimeSinceStartup);});
        tips.Remove(id);
    }
    internal static void Read(NetDataReader r,uint epoch)
    {
        Protocol.Require(r,17);var round=r.GetUInt();var serial=r.GetUInt();var spawn=r.GetBool();var id=r.GetUInt();var time=Protocol.Float(r);
        var key=spawn?Protocol.ReadString(r,128):"";var position=spawn?new Vector2(Protocol.Float(r),Protocol.Float(r)):Vector2.zero;
        if(round!=epoch || !Protocol.Newer(serial,lastSequence)) return;
        if(spawn && !prefabs.ContainsKey(key)) throw new InvalidDataException("Unregistered stage declaration: "+key);
        lastSequence=serial;
        if(spawn && (id==0 || tips.ContainsKey(id) || tips.Count>=16)) throw new InvalidDataException("Invalid declaration lifecycle");
        if(spawn) {tips.Add(id,new Tip {Id=id,Epoch=round,Key=key,Position=position,Start=time});Received++;history.Add(key);}
        else if(tips.TryGetValue(id,out var tip)) tip.End=time;
    }
    internal static void Update()
    {
        // A declaration prefab can finish loading after battle teardown.
        if (Plugin.Instance.LeavingRoom || CoopSession.Hero is { RestoringCamp:true })
        {
            if (tips.Count != 0) Clear();
            return;
        }
        var session=NetworkSession.Instance;if(session==null || !session.InBattle) return;
        if(session.Host)
        {
            foreach(var tip in tips.Values)
            {
                if(!tip.Root || tip.Epoch!=session.Epoch) continue;
                Inspect(tip);if(tip.Sent) continue;
                tip.Position=tip.Root!.GetComponent<RectTransform>().anchoredPosition;tip.Sent=true;history.Add(tip.Key);
                session.Send(Message.CombatTip,w=>{w.Put(tip.Epoch);w.Put(++sequence);w.Put(true);w.Put(tip.Id);w.Put(tip.Start);w.Put(tip.Key);w.Put(tip.Position.x);w.Put(tip.Position.y);});
            }
            return;
        }
        retired.Clear();foreach(var pair in tips) if(session.Timing.RenderTime>=pair.Value.End) retired.Add(pair.Key);
        foreach(var id in retired) {var tip=tips[id];if(tip.Root!=null) Object.Destroy(tip.Root);tips.Remove(id);}
        foreach(var tip in tips.Values)
        {
            if(tip.Root!=null) {Inspect(tip);continue;}
            if(session.Timing.RenderTime<tip.Start) continue;
            var container=new GameObject("THOIFNet-Declaration",typeof(RectTransform));container.SetActive(false);container.transform.SetParent(DynamicPanel.Instance.transform,false);
            var rect=container.GetComponent<RectTransform>();rect.anchorMin=Vector2.zero;rect.anchorMax=Vector2.one;rect.offsetMin=Vector2.zero;rect.offsetMax=Vector2.zero;
            var clone=templates.Create(prefabs[tip.Key],container.transform,Inert);
            templates.Prepare(prefabs[tip.Key],Inert);
            clone.GetComponent<RectTransform>().anchoredPosition=tip.Position;
            tip.Root=container;container.SetActive(true);Visible++;
            PausePanel.Instance.XuanYan=container;
        }
    }

    private static void Inert(GameObject clone)
    {
        foreach(var script in clone.GetComponentsInChildren<MonoBehaviour>(true))
            if(script.GetType().Assembly==typeof(Player).Assembly && !(script is TransImage) && !(script is TransText) && !(script is PanelFade)) Object.DestroyImmediate(script);
        foreach(var animator in clone.GetComponentsInChildren<Animator>(true)) animator.fireEvents=false;
    }

    internal static void InvalidateTemplates()=>templates.Clear();

    internal static void PrewarmGuest()
    {
        foreach(var prefab in prefabs.Values) templates.Prepare(prefab,Inert);
    }
    private static void Inspect(Tip tip)
    {
        if(tip.Key!="无敌宣言" || tip.Seen || tip.Root==null || Time.realtimeSinceStartup<tip.NextInspect) return;
        tip.NextInspect=Time.realtimeSinceStartup+.1f;
        foreach(var image in tip.Root.GetComponentsInChildren<UnityEngine.UI.Image>())
        {
            if(image.sprite==null || !image.sprite.name.Contains("无敌") || !image.enabled || image.canvasRenderer.cull || image.color.a<=.05f || image.canvasRenderer.GetAlpha()<=.05f) continue;
            if(image.GetComponentsInParent<CanvasGroup>().Any(g=>g.alpha<=.05f)) continue;
            var canvas=image.canvas;
            if(!canvas) continue;
            var center=RectTransformUtility.WorldToScreenPoint(canvas.renderMode==RenderMode.ScreenSpaceOverlay?null:canvas.worldCamera,image.rectTransform.position);
            if(center.x<0 || center.x>Screen.width || center.y<0 || center.y>Screen.height) continue;
            tip.Seen=true;VisibleWarnings++;
#if THOIFNET_TEST
            if(Plugin.Isolated && IntegrationTest.AutomaticCapture("invincibility-warning",warning:true))
                Plugin.Instance.StartCoroutine(CaptureWarning());
#endif
            break;
        }
    }
#if THOIFNET_TEST
    private static System.Collections.IEnumerator CaptureWarning()
    {
        yield return new WaitForSecondsRealtime(.3f);
        yield return new WaitForEndOfFrame();
        using var capture=new Wp0MeasurementTest.Segment("Capture.Warning");
        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"invincibility-warning.png"));
    }
#endif
    internal static void Clear()
    {
        batch=new object();
        // The original declaration lives under DynamicPanel, outside the
        // battle panel. Its timed Destroy can outlast a return to camp.
        foreach (var tip in tips.Values)
        {
            var root = tip.Root;
            if (!root) continue;
            if (PausePanel.m_Instance && PausePanel.m_Instance.XuanYan == root)
                PausePanel.m_Instance.XuanYan = null!;
            root!.SetActive(false);
            Object.Destroy(root);
        }
        tips.Clear();lastSequence=0;
    }
    internal static void ResetCounters() {history.Clear();Received=0;Visible=0;VisibleWarnings=0;}
    internal static void Release()
    {
        Clear(); InvalidateTemplates();prefabs.Clear();heroGeneration++;
        foreach(var handle in heroHandles.Values) Addressables.Release(handle);
        heroHandles.Clear();
    }
}
internal sealed class AnnouncementLifetime : MonoBehaviour
{
    internal uint Id,Epoch;
    private void OnDestroy()=>CombatTips.Destroyed(Id,Epoch);
}
[HarmonyPatch]
internal static class CaptureStageDeclaration
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach(var type in typeof(BossStageBase).GetNestedTypes(BindingFlags.Public|BindingFlags.NonPublic))
            if(type.Name.StartsWith("<FuKaXuanYan>",StringComparison.Ordinal)) yield return AccessTools.Method(type,"MoveNext");
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod,ILGenerator generator)
    {
        // In 1.0.99 FuKaXuanYan checks the attempt only for DLC3. Branch to
        // its normal early exit after storing the awaited handle and before
        // touching DynamicPanel or replacing the next round's XuanYan.
        var code=instructions.ToList();
        var owner=AccessTools.Field(__originalMethod.DeclaringType,"<>4__this");
        int result=code.FindIndex(op=>op.operand is MethodInfo {Name:"GetResult"});
        int finish=code.FindIndex(result+1,op=>op.opcode==OpCodes.Leave || op.opcode==OpCodes.Leave_S);
        if(result<0 || finish<=result+1 || code[result+1].opcode.Name?.StartsWith("stloc",StringComparison.Ordinal)!=true)
            throw new InvalidOperationException("Unexpected stage declaration load");
        var done=generator.DefineLabel();
        var labels=AccessTools.Field(typeof(CodeInstruction),"labels");
        ((System.Collections.IList)labels.GetValue(code[finish])).Add(done);
        code.InsertRange(result+2,new[] {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld,owner),
            new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(CombatTips),nameof(CombatTips.CanShow))),
            new CodeInstruction(OpCodes.Brfalse,done)
        });
        foreach(var instruction in code)
        {
            if(instruction.operand is MethodInfo method && method.DeclaringType==typeof(Object) && method.Name=="Instantiate" && method.IsGenericMethod && method.GetGenericArguments()[0]==typeof(GameObject))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld,owner);
                yield return new CodeInstruction(OpCodes.Ldfld,AccessTools.Field(typeof(BossStageBase),nameof(BossStageBase.XuanYanPath)));
                instruction.operand=AccessTools.Method(typeof(CombatTips),nameof(CombatTips.Spawn));
            }
            yield return instruction;
        }
    }
}

[HarmonyPatch(typeof(BossStageBase),nameof(BossStageBase.FuKaXuanYan))]
internal static class ClientStageDeclarationGate
{
    private static bool Prefix(BossStageBase __instance)
    {
        if(!CoopSession.Active) return true;
        if(!CoopSession.Host || !__instance) return false;
        CombatTips.Track(__instance);
        return true;
    }
}
