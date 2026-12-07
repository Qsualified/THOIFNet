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
    internal static EncounterSelection Selection=>new EncounterSelection(int.Parse(Environment.GetEnvironmentVariable("THOIFNET_CONTENT_BOSS")??"1"),Environment.GetEnvironmentVariable("THOIFNET_CONTENT_HARD")=="1",int.Parse(Environment.GetEnvironmentVariable("THOIFNET_CONTENT_STAGE")??"-1"));
    private static readonly AccessTools.FieldRef<Player,BuffContainer> container=AccessTools.FieldRefAccess<Player,BuffContainer>("_buffContainer");
    private static readonly AccessTools.FieldRef<BuffContainer,Dictionary<int,List<BaseBuff>>> buffs=AccessTools.FieldRefAccess<BuffContainer,Dictionary<int,List<BaseBuff>>>("_buffDict");
    internal static bool Complete;
    internal static bool Dynamic=>Environment.GetEnvironmentVariable("THOIFNET_CONTENT_DYNAMIC")=="1";
    internal static LoadoutSelection Choice(int actor)=>actor==0?new LoadoutSelection(new[]{103,124,126,174,110},new[]{4,14,30,38}):new LoadoutSelection(new[]{102,108,172,120,175},new[]{1,4,33,41});
    internal static GameInput Input(float elapsed,Vector2 target)
    {
        var phase=elapsed%6;
        return new GameInput {Shoot=1,MouseAim=true,MouseWorld=target,Sprint=phase>.5f && phase<.6f || phase>1.5f && phase<1.6f?1:0,Jump=phase>1 && phase<1.1f?1:0,Skill=phase>2.5f && phase<2.6f?1:0,Change=phase>4 && phase<4.1f?1:0};
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        var deadline=Time.realtimeSinceStartup+100;
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat)
        {if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("CONTENTTEST encounter did not become playable");yield return null;}
        foreach(var actor in ActorContexts.Actors) using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.CurHP=actor.Player.MaxHP;}
        if(Environment.GetEnvironmentVariable("THOIFNET_CONTENT_EQUIPMENT")=="1") ProbeEquipment();
        var inputStart=Time.realtimeSinceStartup;var stages=new List<object>();var stage=-1;var source="";var finishAt=0f;deadline=Time.realtimeSinceStartup+150;
        while(!CoopSession.Finished)
        {
            if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("CONTENTTEST battle stages did not finish");
            var boss=Boss.Instance;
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
                if(Time.realtimeSinceStartup>finishAt && !boss.Performancing) boss.CurHP=0;
            }
            using(ActorContexts.Actors[0].Enter()) GameInput.Apply(Dynamic?Input(Time.realtimeSinceStartup-inputStart,boss!=null?boss.transform.position:Vector3.zero):new GameInput {Shoot=1,MouseAim=true,MouseWorld=boss!=null?boss.transform.position:Vector3.zero});
            yield return null;
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"content-result.json"),JsonConvert.SerializeObject(new {Version=Plugin.Version,Protocol=Protocol.Version,ModSha256=NetworkSession.ModHash,Selection=EncounterCatalog.Caption(Selection),Stages=stages,Won=CoopSession.Result.Contains("成功"),Visuals=BattleVisuals.Report,Equipment=EquipmentVisuals.Report,Loadouts=session.Lobby.Choices.Select(c=>new {c.Props,c.Spells}).ToArray(),Music=BattleMusic.Report},Formatting.Indented));
        if(!CoopSession.Result.Contains("成功")) throw new InvalidOperationException("CONTENTTEST did not reach victory");
        Complete=true;Plugin.Log.LogInfo("CONTENTTEST COMPLETE "+EncounterCatalog.Caption(Selection));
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
