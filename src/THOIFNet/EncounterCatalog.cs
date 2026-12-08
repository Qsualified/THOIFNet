using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal readonly struct EncounterSelection
{
    internal readonly int Boss,Stage;
    internal readonly bool Challenge;
    internal EncounterSelection(int boss,bool challenge=false,int stage=-1) {Boss=boss;Challenge=challenge;Stage=stage;}
    internal void Write(NetDataWriter w) {w.Put(Boss);w.Put(Challenge);w.Put(Stage);}
    internal static EncounterSelection Read(NetDataReader r)
    {
        Protocol.Require(r,9);var value=new EncounterSelection(r.GetInt(),r.GetBool(),r.GetInt());
        var error=EncounterCatalog.Validate(value);if(error.Length>0) throw new InvalidDataException(error);return value;
    }
}
internal sealed class EncounterDefinition
{
    internal RowCfgBoss Boss=null!;
    internal RowCfgPracticeGroup Group=null!;
    internal RowCfgPracticeMode Normal=null!;
    internal RowCfgPracticeMode? Hard;
    internal string Name=>EncounterCatalog.Text(Group.name);
    internal RowCfgPracticeMode Mode(bool challenge)=>challenge?Hard!:Normal;
}
internal static class EncounterCatalog
{
    internal static EncounterDefinition[] Bosses=Array.Empty<EncounterDefinition>();
    internal static readonly HashSet<string> BossAssets=new HashSet<string>(StringComparer.Ordinal);
    internal static EncounterSelection Current=>NetworkSession.Instance?.Lobby.Encounter??new EncounterSelection(1);
    internal static RowCfgLevel Level=>BaseSingleTon<ConfigManager>.Instance.cfgLevel[Definition(Current).Mode(Current.Challenge).level];
    internal static string Text(int id)=>BaseSingleTon<ConfigManager>.Instance.cfgText[id].contents[(int)BaseSingleTon<SaveManager>.Instance.SettingData.CurrentLanguageId];
    internal static void Initialize()
    {
        var config=BaseSingleTon<ConfigManager>.Instance;var result=new List<EncounterDefinition>();BossAssets.Clear();
        foreach(var boss in config.cfgBoss.AllConfigs.Where(b=>b.id>=1 && b.id<=9 && b.id!=8))
        {
            var level=boss.id==9?201:boss.normalTaskID;
            var group=config.cfgPracticeGroup.AllConfigs.Single(g=>g.id!=0 && config.cfgPracticeMode[g.normal].level==level);
            var normal=config.cfgPracticeMode[group.normal];
            var hard=group.challenge>0?config.cfgPracticeMode[group.challenge]:null;
            if(hard!=null && (hard.level==normal.level || hard.level<101 || hard.level>107)) hard=null;
            result.Add(new EncounterDefinition {Boss=boss,Group=group,Normal=normal,Hard=hard});
            BossAssets.Add(config.cfgLevel[normal.level].bossId);
            if(hard!=null) BossAssets.Add(config.cfgLevel[hard.level].bossId);
        }
        Bosses=result.ToArray();
    }
    internal static EncounterDefinition Definition(EncounterSelection value)=>Bosses.Single(b=>b.Boss.id==value.Boss);
    internal static string Validate(EncounterSelection value)
    {
        var boss=Bosses.FirstOrDefault(b=>b.Boss.id==value.Boss);
        if(boss==null || value.Challenge && boss.Hard==null) return "该本体 Boss 或挑战形态不可用";
        if(value.Stage< -1 || value.Stage>=0 && !boss.Mode(value.Challenge).stageIndex.Take(boss.Mode(value.Challenge).stageNames.Count).Contains(value.Stage)) return "练习阶段无效";
        return "";
    }
    internal static (int Strength,int Props) Budget(EncounterSelection value)
    {
        if(value.Challenge || value.Stage>=0 || value.Boss==9) return (12,5);
        var initial=BaseMonoSingleTon<GameManager>.Instance.InitData;
        var strength=initial.StrengthValue;var slots=initial.PropSlotCountMain;
        for(var task=1;task<value.Boss;task++)
        {
            var row=BaseSingleTon<ConfigManager>.Instance.cfgTask[task];
            strength=Math.Max(strength,row.power);slots=Math.Max(slots,row.propSlotCount);
        }
        return (strength,slots);
    }
    internal static string Caption(EncounterSelection value)
    {
        var d=Definition(value);var mode=d.Mode(value.Challenge);
        return d.Name+" · "+(value.Challenge?"挑战":"普通")+" · "+(value.Stage<0?"整场战斗":Text(mode.stageNames[mode.stageIndex.IndexOf(value.Stage)]));
    }
    internal static void Configure()
    {
        var gm=BaseMonoSingleTon<GameManager>.Instance;var value=Current;var d=Definition(value);var mode=d.Mode(value.Challenge);
        gm.HeroMode=false;gm.BossMake=false;gm.Challenge=value.Challenge;gm.PracticeMode=value.Stage>=0;
        gm.CurPracticeGroupIndex=d.Group.id;gm.CurPracticeStageIndex=Math.Max(0,value.Stage);gm.CurIndex=value.Stage<0?0:mode.stageIndex.IndexOf(value.Stage);gm.Cur=mode;
        gm.CurTaskId=value.Stage>=0?333:value.Challenge?d.Boss.hardTaskID:d.Boss.normalTaskID;
        gm.CurTaskLevels=new List<int>{mode.level};gm.CurLevelIndex=0;
    }
    internal static bool BattleScene(UnityEngine.SceneManagement.Scene scene)
    {
        if(!CoopSession.Active) return false;
        if((CoopSession.CampScene ?? CoopSession.HeroInFlow) is not HeroRun hero) return scene.name==Level.sceneId;
        var path=hero.Level==-1 ? BaseSingleTon<ConfigManager>.Instance.cfgScene[EnumScene.A999].path :
            DataMgr.AssetPathDic[hero.Row.sceneId];
        return scene.name==System.IO.Path.GetFileNameWithoutExtension(ToolFun.Get1K2K4KPath(path));
    }
}
