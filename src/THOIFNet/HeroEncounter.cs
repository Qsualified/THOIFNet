using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// CreateTip schedules a callback and instantiates the warning and encounter there.
// The warning uses the two-argument overload. Only the host starts event logic.
[HarmonyPatch]
internal static class HeroEncounter
{
    private static MethodBase TargetMethod()=>typeof(HoreModeSettings).GetNestedTypes(BindingFlags.NonPublic)
        .SelectMany(t=>AccessTools.GetDeclaredMethods(t)).Single(m=>m.Name.StartsWith("<CreateTip>b__",System.StringComparison.Ordinal));
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach(var i in code)
        {
            if(i.operand is MethodInfo m && m.DeclaringType==typeof(Object) && m.Name==nameof(Object.Instantiate) &&
                m.ReturnType==typeof(GameObject))
                i.operand=AccessTools.Method(typeof(HeroEncounter),m.GetParameters().Length==1?nameof(Spawn):nameof(Warning));
            yield return i;
        }
    }
    private static GameObject Warning(GameObject prefab,Transform parent)
    {
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run)
        {
            var room=NetworkSession.Instance!;
            room.Send(Message.HeroEncounterTip,w=>{w.Put(room.Epoch);w.Put(run.Shared.CurData3);});
        }
        return Object.Instantiate(prefab,parent);
    }
    private static GameObject Spawn(GameObject prefab)
    {
        var go=Object.Instantiate(prefab);
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run)
            run.Encounter=go;
        return go;
    }
}

[HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.CreateTip))]
internal static class HostEncounterController
{
    private static bool Prefix()=>!CoopSession.HeroHooksActive || CoopSession.Host;
}

// Native controllers instantiate these outside their own transform hierarchy.
[HarmonyPatch]
internal static class HeroEncounterEffects
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(BattleEvent2),"Start");
        yield return AccessTools.Method(typeof(BattleEvent3),"AAA");
        yield return AccessTools.GetDeclaredMethods(typeof(BattleEvent4)).Single(m=>m.Name.StartsWith("<AAA>b__",System.StringComparison.Ordinal));
    }
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach(var instruction in instructions)
        {
            if(instruction.operand is MethodInfo m && m.DeclaringType==typeof(Object) && m.Name==nameof(Object.Instantiate) &&
                m.ReturnType==typeof(GameObject) && m.GetParameters().Length==1)
                instruction.operand=AccessTools.Method(typeof(HeroEncounterEffects),nameof(Spawn));
            yield return instruction;
        }
    }
    private static GameObject Spawn(GameObject prefab)
    {
        var go=Object.Instantiate(prefab);
        if(CoopSession.Host && CoopSession.HeroInFlow is HeroRun run)
        {
            run.EncounterEffects.Add(go);
            NetworkSession.Instance!.World.SpawnEncounter(go,run.Shared.CurData3,prefab.name);
        }
        return go;
    }
    internal static GameObject Prefab(int row,string key)
    {
        var controller=HoreModeSettings.Instance.Data3s[row].EventPrefab;
        if(controller.TryGetComponent<BattleEvent2>(out var dark) && dark.黑瞳.name==key) return dark.黑瞳;
        if(controller.TryGetComponent<BattleEvent3>(out var single) && single.Prefab.name==key) return single.Prefab;
        if(controller.TryGetComponent<BattleEvent4>(out var drones))
        {
            if(drones.PrefabL.name==key) return drones.PrefabL;
            if(drones.PrefabR.name==key) return drones.PrefabR;
        }
        throw new System.IO.InvalidDataException("Unknown encounter effect: "+row+"/"+key);
    }
}

[HarmonyPatch(typeof(BattleEvent1),"Start")]
internal static class HeroEncounterBuff
{
    private static void Postfix(BattleEvent1 __instance)
    {
        if(!CoopSession.Host || !CoopSession.HeroHooksActive) return;
        var guest=ActorContexts.Actors[1];
        using(guest.Enter())
            foreach(var buff in __instance.BuffList) guest.Player.BuffContainer.TryAddBuff(buff,guest.Player);
    }
}

// A failed arena objective (e.g. the factory robots) can request ReStart(true)
// directly, without either Player.DieFun. Let the team own that failure too.
[HarmonyPatch(typeof(BattleManager),nameof(BattleManager.ReStart))]
internal static class HeroArenaFailure
{
    private static bool Prefix(bool playerIsDie,ref System.Collections.IEnumerator __result)
    {
        if(!playerIsDie || CoopSession.HeroInFlow is not HeroRun run || run.Endgame.StartingNativeRetry) return true;
        if(CoopSession.Host && run.Camp.Phase==CampPhase.Fighting && !run.Endgame.TeamDown)
        {
            run.Endgame.TeamDown=true;
            run.Endgame.TeamDownFrame=Time.frameCount;
            Plugin.Log.LogInfo("HERO native arena defeat level="+run.Level);
        }
        __result=System.Array.Empty<object>().GetEnumerator();
        return false;
    }
}

// Again clears summons and destroys their transforms in the same frame.
[HarmonyPatch(typeof(Patrol),nameof(Patrol.Die))]
internal static class HeroRetrySummonDeath
{
    private static void Prefix(Patrol __instance,bool killDie,out bool __state)
    {
        __state=__instance.DontScale;
        if(!killDie && CoopSession.Host && CoopSession.HeroInFlow?.Camp.Phase==CampPhase.Retrying)
            __instance.DontScale=true;
    }
    private static void Postfix(Patrol __instance,bool __state)=>__instance.DontScale=__state;
}

// DataMgr.NextLevel still owns difficulty, groups, exclusion and route ends.
// The installed game's three DLC eligibility reads only gate optional rows.
[HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
internal static class HeroBaseRoute
{
    private static bool Available(bool installed)=>!CoopSession.HeroHooksActive && installed;
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var gates=new[]{nameof(GameManager.恋恋DLC),nameof(GameManager.妹红辉夜DLC),nameof(GameManager.未确定DLC)}
            .Select(name=>AccessTools.PropertyGetter(typeof(GameManager),name)).ToArray();
        foreach(var instruction in code)
        {
            yield return instruction;
            if(gates.Any(method=>instruction.Calls(method)))
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,AccessTools.Method(typeof(HeroBaseRoute),nameof(Available)));
        }
    }
}
