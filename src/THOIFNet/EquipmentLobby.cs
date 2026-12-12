using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace THOIFNet;

internal readonly struct LoadoutSelection
{
    internal readonly int[] Props,Spells;
    internal int Weapon {get {foreach(var id in Props) if(id>=0 && DataMgr.PropsDic[id].type==1) return id;return -1;}}
    internal int Q=>Spells[0];
    internal int E=>Spells[1];
    internal LoadoutSelection(int[] props,int[] spells) {Props=(int[])props.Clone();Spells=(int[])spells.Clone();}
    internal LoadoutSelection(int weapon,int q,int e)
    {
        Props=(int[])EquipmentCatalog.BaseProps.Clone();Spells=new[]{q,e,-1,-1};
        var slot=Array.FindIndex(Props,id=>id>=0 && DataMgr.PropsDic[id].type==1);Props[slot<0?0:slot]=weapon;
    }
    internal bool SameEquipment(LoadoutSelection other) =>
        Spells.SequenceEqual(other.Spells) && Props.OrderBy(id=>id).SequenceEqual(other.Props.OrderBy(id=>id));
    internal LoadoutSelection With(int slot,int id)
    {
        var props=(int[])Props.Clone();var spells=(int[])Spells.Clone();
        if(slot>=10) props[slot-10]=id;else spells[slot]=id;
        return new LoadoutSelection(props,spells);
    }
    internal void Write(NetDataWriter w) {foreach(var id in Props) w.Put(id);foreach(var id in Spells) w.Put(id);}
    internal static LoadoutSelection Read(NetDataReader r)
    {
        Protocol.Require(r,36);var props=new int[5];var spells=new int[4];for(var i=0;i<5;i++) props[i]=r.GetInt();for(var i=0;i<4;i++) spells[i]=r.GetInt();return new LoadoutSelection(props,spells);
    }
}
internal static class EquipmentCatalog
{
    internal static RowCfgProps[] Weapons=Array.Empty<RowCfgProps>(),Items=Array.Empty<RowCfgProps>(),Badges=Array.Empty<RowCfgProps>();
    internal static RowCfgSpellCard[] Spells=Array.Empty<RowCfgSpellCard>();
    internal static int[] BaseProps=Enumerable.Repeat(-1,5).ToArray();
    internal const int StrengthLimit=12, PropSlots=5;
    internal static int MaxCost=>StrengthLimit+SettingMgr.Instance.MaxOverLoadCount;
    internal const string StrengthOverflow="超过最大过载点数";
    internal static LoadoutSelection Default;
    internal static void Initialize()
    {
        var config=BaseSingleTon<ConfigManager>.Instance;var data=BaseMonoSingleTon<GameManager>.Instance.InitData;EncounterCatalog.Initialize();
        var props=config.cfgProps.AllConfigs.Where(r=>r.tuJian==1 && !r.condition.Contains("DLC")).OrderBy(r=>r.order).ToArray();
        Weapons=props.Where(r=>r.type==1).ToArray();Items=props.Where(r=>r.type==0 && r.id>=100).ToArray();Badges=props.Where(r=>r.id>=30 && r.id<100).ToArray();
        Spells=config.cfgSpellCard.AllConfigs.Where(r=>r.id>0 && r.id<30 && r.tuJian==1 && !r.condition.Contains("DLC")).OrderBy(r=>r.order).ToArray();
        for(var i=0;i<data.CurEquipPropsMain.Count;i++) BaseProps[i]=data.CurEquipPropsMain[i].ID;
        Default=new LoadoutSelection(BaseProps,data.CurEquipSpellCardsMain.Take(4).Select(p=>p.ID).ToArray());
    }
    internal static int Cost(LoadoutSelection value)=>value.Props.Where(id=>id>=0).Sum(id=>DataMgr.PropsDic[id].strength)+value.Spells.Where(id=>id>=0).Sum(id=>id<30?DataMgr.SpellCardDic[id].strength:DataMgr.PropsDic[id].strength);
    internal static string Validate(LoadoutSelection value)
    {
        if(value.Props.Length!=5 || value.Spells.Length!=4) return "装备槽数量无效";
        if(value.Props.Any(id=>id!= -1 && !Weapons.Any(r=>r.id==id) && !Items.Any(r=>r.id==id))) return "请选择本体武器或道具";
        for(var i=0;i<4;i++) if(value.Spells[i]!= -1 && !(i<2?Spells.Any(r=>r.id==value.Spells[i]):Badges.Any(r=>r.id==value.Spells[i]))) return "符卡或徽章槽类型错误";
        if(value.Props.Count(id=>id>=0 && DataMgr.PropsDic[id].type==1)>1) return "同一玩家只能装备一把武器";
        var all=value.Props.Concat(value.Spells).Where(id=>id>=0).ToArray();if(all.Distinct().Count()!=all.Length) return "同一玩家不能重复装备相同物品";
        if(Cost(value)>MaxCost) return StrengthOverflow;
        return "";
    }
    internal static void Apply(PlayerData data,LoadoutSelection value,int actor)
    {
        data.StrengthValue=StrengthLimit;data.PropSlotCountMain=PropSlots;data.SpellCardSlotCountMain=2;
        data.CurEquipPropsMain=value.Props.Select((id,i)=>new Prop(id,-actor*10000-i-10)).ToList();
        data.CurEquipSpellCardsMain=value.Spells.Select((id,i)=>new Prop(id,-actor*10000-i-1)).ToList();
        data.CurSp1=value.Spells.ToList();data.CurProp1=value.Props.ToList();data.Q=value.Q;data.E=value.E;
        data.m_PropsAndSpellCardsMain=data.CurEquipPropsMain.Concat(data.CurEquipSpellCardsMain).Where(p=>p.ID>=0).ToList();
    }
}
internal sealed class EquipmentLobby
{
    private readonly NetworkSession session;
    internal readonly LoadoutSelection[] Choices={EquipmentCatalog.Default,EquipmentCatalog.Default};
    internal readonly bool[] Ready=new bool[2];
    internal readonly uint[] Warmed=new uint[2];
    internal EncounterSelection Encounter=new EncounterSelection(1);
    internal uint Revision=1;
    internal bool Selecting=true;
    private readonly uint[] revisions=new uint[2];
    private bool warming;
    private const int SpeculativeLimit=16;
    private const long SpeculativeBytes=48L*1024*1024;
    private readonly Dictionary<string,AsyncOperationHandle<GameObject>> basePreloads=new(StringComparer.Ordinal);
    private readonly Dictionary<string,long> preloadSizes=new(StringComparer.Ordinal);
    private string? sceneDependency;
    private AsyncOperationHandle scenePreload;
    internal bool ConfigurationReceived;
    internal int Local=>session.Host?0:1;
    internal bool BothReady=>!Selecting && Ready[0] && Ready[1] && Warmed[0]==Revision && Warmed[1]==Revision && Choices.All(c=>EquipmentCatalog.Validate(c).Length==0);
    internal EquipmentLobby(NetworkSession session) {this.session=session;}
    internal void Broadcast()
    {
        if(!session.Connected) return;
        CoopSession.OpenBossLobby();
        ConfigurationReceived=true;
        session.Send(Message.Lobby,w=>{w.Put(Revision);w.Put(Selecting);Encounter.Write(w);for(var i=0;i<2;i++) {Choices[i].Write(w);w.Put(revisions[i]);w.Put(Ready[i]);w.Put(Warmed[i]);}});
    }
    private void Changed()
    {
        Revision++;Warmed[0]=Warmed[1]=0;
        if(!Selecting || sceneDependency!=null) BeginBasePreload();
        Broadcast();EnsureWarm();
    }
    internal void SelectEncounter(EncounterSelection value)
    {
        if(!session.Host || session.InBattle || !Selecting) throw new InvalidOperationException("Only the host can select on the encounter page");
        var error=EncounterCatalog.Validate(value);if(error.Length>0) {Plugin.Instance.Status=error;return;}
        if(value.Boss==Encounter.Boss && value.Challenge==Encounter.Challenge && value.Stage==Encounter.Stage) return;
        Encounter=value;Ready[0]=Ready[1]=false;Changed();
    }
    internal void EnterEquipment()
    {
        if(!session.Host || session.InBattle || !Selecting) return;
        Selecting=false;Ready[0]=Ready[1]=false;Changed();
    }
    internal void ReturnSelection()
    {
        if(session.InBattle || Selecting) return;
        if(session.Host) {Selecting=true;Ready[0]=Ready[1]=false;EquipmentVisuals.Clear();Changed();}
        else session.Send(Message.PreparationBack,w=>w.Put(Revision));
    }
    // Publish selection before Prepare on ordered channel 0. The expedition
    // returns to A999 after the old battle exits. The isolated legacy entry
    // still returns through the menu.
    private bool returningFromBattle;
    internal bool ReturningFromBattle=>returningFromBattle;
    internal void ReturnSelectionFromBattle()
    {
        if(Selecting || returningFromBattle || !session.InBattle) return;
        // A guest only asks. Its own teardown starts from the host's Prepare, which is also why a
        // rejected or stale request leaves the room exactly as it was.
        if(!session.Host) {session.Send(Message.PreparationBack,w=>w.Put(Revision));return;}
        // The host closes the round exactly once; a second request in the same round (an exit click
        // racing the automatic return after a result) must not start a second Leave.
        if(!session.CanTeardown) return;
        returningFromBattle=true;
        // Keep the addressables alive while the old battle can still report CombatTips.
        Selecting=true;Ready[0]=Ready[1]=false;
        Broadcast();
#if THOIFNET_TEST
        BattleExitTraceTest.Trace("host published selection before Prepare");
#endif
        session.CommitTeardown();
        // The host owns the clock and the panel. Closing them here is what un-freezes the guest too:
        // Message.Pause(false) is what hides the guest's menu.
        Plugin.Instance.ClosePause();
        if(PausePanel.Instance!=null && PausePanel.Instance.gameObject.activeInHierarchy) PausePanel.Instance.Hide();
        Plugin.Instance.StartCoroutine(ReturnSelectionAfterLeave());
    }
    private System.Collections.IEnumerator ReturnSelectionAfterLeave()
    {
        try
        {
            if (CoopSession.Hero is {Suspended:true})
            {
                yield return CoopSession.GuardedBossReturn(session);
                yield break;
            }
            yield return CoopSession.Leave();
            // A leave that failed keeps the session active; showing selection over the still live
            // battle scene is exactly the half-state this path exists to avoid.
            if(CoopSession.Active || !session.Connected) yield break;
            // The destination was already published before Prepare; this side only needs the page
            // to be evaluated now that the battle scene is gone.
            session.ResetDisplayedPage();
        }
        finally {returningFromBattle=false;}
    }
    internal void ReadReturn(NetDataReader r)
    {
        Protocol.Require(r,4);var revision=r.GetUInt();
        // Revision is issued by the host at Begin and changes with every round, so a request
        // belonging to an earlier round cannot open selection in this one.
        if(revision!=Revision) return;
        if(session.InBattle) ReturnSelectionFromBattle();
        else ReturnSelection();
    }
    internal void Tick()
    {
        var sceneFailed=scenePreload.IsValid() && scenePreload.IsDone && scenePreload.Status==AsyncOperationStatus.Failed;
        var failed=basePreloads.Values.FirstOrDefault(load=>load.IsDone && load.Status==AsyncOperationStatus.Failed);
        if(sceneFailed || failed.IsValid())
        {
            Plugin.Log.LogError("Boss base preload failed: "+(sceneFailed?scenePreload.OperationException:failed.OperationException));
            Plugin.Instance.Status="关卡基础资源预热失败，请检查日志";
            ReleaseBasePreload();
        }
        else if(basePreloads.Any(entry=>entry.Value.IsDone && !preloadSizes.ContainsKey(entry.Key)))
        {
            long remaining=SpeculativeBytes;
            foreach(var entry in basePreloads.ToArray())
            {
                var load=entry.Value;
                if(!load.IsDone) continue;
                if(!preloadSizes.TryGetValue(entry.Key,out var bytes))
                    preloadSizes.Add(entry.Key,bytes=EquipmentVisuals.EstimatePrefabBytes(load.Result));
                if(bytes<=remaining) remaining-=bytes;
                else
                {
                    Addressables.Release(load);basePreloads.Remove(entry.Key);
                }
            }
        }
        EnsureWarm();
        if(session.Host && BothReady && !session.InBattle && RoundPresentation.Enabled) session.Begin();
    }
    internal void ResetExpedition()
    {
        ConfigurationReceived = false;
        Selecting = true;
        Ready[0] = Ready[1] = false;
        Warmed[0] = Warmed[1] = 0;
        ReleaseBasePreload();
    }
    internal void PreparePractice(EncounterSelection target,LoadoutSelection first,LoadoutSelection second)
    {
        Encounter=target;
        Choices[0]=first;
        Choices[1]=second;
        Revision++;
        Ready[0]=Ready[1]=true;
        Warmed[0]=Warmed[1]=0;
        BeginBasePreload();
        EnsureWarm();
    }

    internal LoadoutSelection LocalChoice=>session.Draft??Choices[Local];
    internal void SetLocal(LoadoutSelection value)
    {
        if(session.InBattle && !session.Editing && !CoopSession.Finished) throw new InvalidOperationException("Loadout is locked during battle");
        var error=EquipmentCatalog.Validate(value);if(error.Length>0) {Plugin.Instance.Status=error;return;}
        if(session.Editing)
        {
            if(!session.Submitted) session.Draft=value;
            return;
        }
        if(value.Props.SequenceEqual(Choices[Local].Props) && value.Spells.SequenceEqual(Choices[Local].Spells)) return;
        Choices[Local]=value;revisions[Local]++;Ready[Local]=false;Warmed[Local]=0;
        if(session.Host) Changed();
        else
        {
            BeginBasePreload();
            session.Send(Message.Loadout,w=>{w.Put(revisions[1]);value.Write(w);});
        }
    }
    internal void ReadLoadout(NetDataReader r)
    {
        if(session.InBattle && !CoopSession.Finished) throw new InvalidDataException("Loadout changed during battle");
        Protocol.Require(r,4);var revision=r.GetUInt();var value=LoadoutSelection.Read(r);
        var error=EquipmentCatalog.Validate(value);if(error.Length>0) throw new InvalidDataException(error);
        if(!Protocol.Newer(revision,revisions[1])) return;
        Choices[1]=value;revisions[1]=revision;Ready[1]=false;Changed();
    }
    internal void Read(NetDataReader r)
    {
        Protocol.Require(r,5);var revision=r.GetUInt();var selecting=r.GetBool();var encounter=EncounterSelection.Read(r);
        var current=revision==Revision || Protocol.Newer(revision,Revision);var changed=current && revision!=Revision;
        var phaseChanged=current && selecting!=Selecting;
        var encounterChanged=current && (Encounter.Boss!=encounter.Boss || Encounter.Challenge!=encounter.Challenge || Encounter.Stage!=encounter.Stage);
        var otherWasReady=Ready[1-Local];
        // A selection destination read while this peer is still in battle is the coordinated return
        // that CoopSession.Leave is about to close; releasing the battle resources now would drop the
        // addressables the live scene still reports. Only ordinary preparation navigation clears here.
        if(phaseChanged && selecting && !session.InBattle) EquipmentVisuals.Clear();
        if(current) {Revision=revision;Encounter=encounter;Selecting=selecting;if(changed) Warmed[Local]=0;if(encounterChanged || phaseChanged) Ready[Local]=false;}
        for(var i=0;i<2;i++)
        {
            var value=LoadoutSelection.Read(r);Protocol.Require(r,9);var choiceRevision=r.GetUInt();var ready=r.GetBool();var warmed=r.GetUInt();
            if(EquipmentCatalog.Validate(value).Length>0) throw new InvalidDataException("Invalid room loadout");
            if(!current || i==Local && Protocol.Newer(revisions[i],choiceRevision)) continue;
            // Only this peer changes its ready intent. An old loadout/ready echo may arrive
            // after a newer local click; a new encounter cancels it explicitly above.
            Choices[i]=value;revisions[i]=choiceRevision;if(i!=Local) {Ready[i]=ready;Warmed[i]=warmed;}
        }
        if(!session.InBattle && (changed || phaseChanged || otherWasReady && !Ready[1-Local]))
        {
            if((changed || phaseChanged) && (!Selecting || sceneDependency!=null)) BeginBasePreload();
        }
        CoopSession.OpenBossLobby();
        ConfigurationReceived=true;if(changed && !Selecting) MarkReady(Ready[Local],Warmed[Local]);EnsureWarm();
    }
    internal void ToggleReady()
    {
        if(session.InBattle && !CoopSession.Finished || Selecting) return;
        if(!ConfigurationReceived) {Plugin.Instance.Status="正在接收房间配置，请稍候";return;}
        if(Ready[Local]) {MarkReady(false,0);return;}
        var error=EquipmentCatalog.Validate(Choices[Local]);if(error.Length>0) {Plugin.Instance.Status=error;return;}
        BeginBasePreload();
        MarkReady(true,0);EnsureWarm();
    }
    private void BeginBasePreload()
    {
        if(session.InBattle || !session.Connected) return;
        var level=BaseSingleTon<ConfigManager>.Instance.cfgLevel[EncounterCatalog.Definition(Encounter).Mode(Encounter.Challenge).level];
        var paths=new[]{DataMgr.AssetPathDic[level.playerId],DataMgr.AssetPathDic[level.bossId]}
            .Concat(EquipmentDependencies(Choices).Select(key=>DataMgr.AssetPathDic[key]))
            .Select(ChangeScenePrucedure.GetPath).Distinct(StringComparer.Ordinal).Take(SpeculativeLimit).ToArray();
        var wanted=paths.ToHashSet(StringComparer.Ordinal);
        foreach(var entry in basePreloads.ToArray())
            if(!wanted.Contains(entry.Key)) {Addressables.Release(entry.Value);basePreloads.Remove(entry.Key);}
        foreach(var path in preloadSizes.Keys.ToArray())
            if(!wanted.Contains(path)) preloadSizes.Remove(path);
        var remaining=SpeculativeBytes-preloadSizes.Where(entry=>basePreloads.ContainsKey(entry.Key)).Sum(entry=>entry.Value);
        foreach(var path in paths)
        {
            if(basePreloads.ContainsKey(path)) continue;
            if(preloadSizes.TryGetValue(path,out var bytes) && bytes>remaining) continue;
            basePreloads.Add(path,Addressables.LoadAssetAsync<GameObject>(path));
            remaining-=bytes;
        }
        // The scene operation owns dependencies only. The room revision remains the readiness token.
        var dependency=ToolFun.Get1K2K4KPath(DataMgr.AssetPathDic[level.sceneId]);
        if(sceneDependency==dependency) return;
        if(scenePreload.IsValid()) Addressables.Release(scenePreload);
        sceneDependency=dependency;
        scenePreload=Addressables.DownloadDependenciesAsync(dependency,false);
    }

    internal void ReleaseBasePreload()
    {
        foreach(var load in basePreloads.Values) Addressables.Release(load);
        basePreloads.Clear();preloadSizes.Clear();
        if(scenePreload.IsValid()) Addressables.Release(scenePreload);
        scenePreload=default;sceneDependency=null;
    }

    private void EnsureWarm()
    {
        if(!warming && !Selecting && Ready.All(v=>v) && Warmed[Local]!=Revision && !session.InBattle) Plugin.Instance.StartCoroutine(Warm());
    }
    private IEnumerator Warm()
    {
        warming=true;
        var revision=Revision;
        var pending=new Stack<IEnumerator>();
        var completed=false;
        Exception? failure=null;
        try
        {
            pending.Push(WarmResources(Choices.ToArray(),Encounter));
            var slice=Stopwatch.GetTimestamp();
            while(NetworkSession.Instance==session && !session.InBattle && !Selecting && Ready.All(v=>v) && revision==Revision)
            {
                // Already loaded assets can complete several registration steps
                // synchronously. Preserve their order while yielding between slices.
                if(Stopwatch.GetTimestamp()-slice>=Stopwatch.Frequency/500)
                {
                    yield return null;
                    slice=Stopwatch.GetTimestamp();
                    continue;
                }
                object? current;
                try
                {
                    var step=pending.Peek();
                    if(!step.MoveNext())
                    {
                        (pending.Pop() as IDisposable)?.Dispose();
                        if(pending.Count!=0) continue;
                        completed=true;
                        break;
                    }
                    current=step.Current;
                    if(current is IEnumerator child && current is not CustomYieldInstruction)
                    {
                        pending.Push(child);
                        continue;
                    }
                }
                catch(Exception exception)
                {
                    failure=exception;
                    break;
                }
                yield return current;
                slice=Stopwatch.GetTimestamp();
            }
        }
        finally
        {
            try
            {
                while(pending.Count!=0)
                {
                    try {(pending.Pop() as IDisposable)?.Dispose();}
                    catch(Exception exception) {failure=failure==null ? exception : new AggregateException(failure,exception);}
                }
            }
            finally {warming=false;}
            if(failure!=null) Plugin.Log.LogError("Equipment warmup failed: "+failure);
        }
        if(NetworkSession.Instance!=session) yield break;
        if(failure!=null && revision==Revision && !Selecting && !session.InBattle)
        {
            MarkReady(false,0);
            ReleaseBasePreload();
            BattleVisuals.Clear();
            CombatTips.Release();
            EquipmentVisuals.Clear();
            if(CoopSession.Mode==CoopMode.BossBattle)
            {
                Plugin.Instance.RoomError("练习资源预热失败，正在退出房间");
                Plugin.Instance.LeaveRoom();
                yield break;
            }
            Plugin.Instance.Status="装备资源预热失败，请重新准备";
            DynamicPanel.Instance.ShowTipFrame(Plugin.Instance.Status,()=>{},stayTime:4f);
            yield break;
        }
        if(completed) MarkReady(true,revision);
        else EquipmentVisuals.FinishPreparation();
        EnsureWarm();
    }
#if THOIFNET_TEST
    internal bool WarmingForTest=>warming;
#endif
    private IEnumerator WarmResources(LoadoutSelection[] choices,EncounterSelection encounter)
    {
        if (!CoopSession.CampOverlay) session.World.Clear();
        BattleVisuals.Clear();CombatTips.Release();EquipmentVisuals.BeginPreparation();
        var config=BaseSingleTon<ConfigManager>.Instance;var level=config.cfgLevel[EncounterCatalog.Definition(encounter).Mode(encounter.Challenge).level];
        var equipment=EquipmentDependencies(choices);
        EquipmentVisuals.BeginPreload(DataMgr.AssetPathDic[level.playerId]);
        EquipmentVisuals.BeginPreload(DataMgr.AssetPathDic[level.bossId]);
        if(RoundPresentation.Enabled) EquipmentVisuals.BeginPreload(DataMgr.AssetPathDic["决着"]);
        foreach(var path in BattleVisuals.ConfiguredBulletAssets(level).Distinct(StringComparer.Ordinal).OrderBy(path=>path,StringComparer.Ordinal))
            EquipmentVisuals.BeginPreload(path);
        foreach(var key in EquipmentVisuals.Keys.Concat(equipment)) EquipmentVisuals.BeginPreload(DataMgr.AssetPathDic[key]);
        yield return EquipmentVisuals.Preload("player",DataMgr.AssetPathDic[level.playerId]);
        var playerPrefab=EquipmentVisuals.Prefab("player");BattleVisuals.Register("player",playerPrefab);
        var markers=PlayerMarkers.Prewarm(playerPrefab);
        yield return EquipmentVisuals.Preload("battle/"+level.bossId,DataMgr.AssetPathDic[level.bossId]);
        if(RoundPresentation.Enabled) yield return EquipmentVisuals.Preload("presentation/win",DataMgr.AssetPathDic["决着"]);
        var bossPrefab=EquipmentVisuals.Prefab("battle/"+level.bossId);BattleVisuals.Register(level.bossId,bossPrefab);
        foreach(var path in BattleVisuals.BulletAssets(level))
        {
            yield return EquipmentVisuals.Preload(path,path);BattleVisuals.Register(path,EquipmentVisuals.Prefab(path));
        }
        var announcements=BattleVisuals.Prefabs.SelectMany(p=>p.GetComponentsInChildren<BossStageBase>(true))
            .Select(s=>s.XuanYanPath).Where(p=>!string.IsNullOrEmpty(p)).Distinct().OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        foreach(var path in announcements) EquipmentVisuals.BeginPreload(DataMgr.AssetPathDic[path]);
        foreach(var path in announcements)
        {
            yield return EquipmentVisuals.Preload("announcement/"+path,DataMgr.AssetPathDic[path]);CombatTips.Cache(path,EquipmentVisuals.Prefab("announcement/"+path));
        }
        EquipmentVisuals.RegisterPlayerLasers(playerPrefab);
        foreach(var key in EquipmentVisuals.Keys) yield return EquipmentVisuals.Preload(key,DataMgr.AssetPathDic[key]);
        while(!markers.IsCompleted) yield return null;
        markers.GetAwaiter().GetResult();
        foreach(var key in equipment) {yield return EquipmentVisuals.Preload(key,DataMgr.AssetPathDic[key]);BattleVisuals.Register("equipment/"+key,EquipmentVisuals.Prefab(key));}
        var rewards=new HashSet<string>(StringComparer.Ordinal);
        while(true)
        {
            var batch=EquipmentVisuals.RewardKeys.Where(key=>rewards.Add(key)).OrderBy(key=>key,StringComparer.Ordinal).ToArray();
            if(batch.Length==0) break;
            foreach(var key in batch) EquipmentVisuals.BeginPreload(DataMgr.AssetPathDic[key]);
            foreach(var key in batch) yield return EquipmentVisuals.Preload(key,DataMgr.AssetPathDic[key]);
        }
        EquipmentVisuals.FinishPreparation();
    }

    private static string? buffGraphVersion;
    private static ConfigManager? buffGraphConfig;
    private static Dictionary<int,(int[] Buffs,string[] Assets)> buffGraph=new();
    private static readonly Dictionary<int,string[]> buffClosures=new();
    private static readonly Regex linkedBuffs=new(@"Buff[，,][^】]*");
    private static readonly Regex buffNumbers=new(@"\d+");
    private static readonly Regex effectTokens=new(@"[【】\[\]，,。]");

    private static string[] EquipmentDependencies(IEnumerable<LoadoutSelection> choices)
    {
        var config=BaseSingleTon<ConfigManager>.Instance;
        if(buffGraphConfig!=config || buffGraphVersion!=Application.version)
        {
            var rows=config.cfgBuff.AllConfigs.ToDictionary(row=>row.id);
            buffGraph=rows.ToDictionary(entry=>entry.Key,entry=>
            {
                var row=entry.Value;
                var text=row.buffEffect+row.triggerEffect+row.removeEvent+row.timesChangeEffect+row.timesChangeEffect1;
                var children=linkedBuffs.Matches(text).Cast<Match>().SelectMany(match=>buffNumbers.Matches(match.Value).Cast<Match>())
                    .Select(number=>int.Parse(number.Value)).Where(rows.ContainsKey).Distinct().ToArray();
                var assets=effectTokens.Split(text).Where(token=>DataMgr.AssetPathDic.TryGetValue(token,out var path) &&
                    path.EndsWith(".prefab",StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).ToArray();
                return (children,assets);
            });
            buffClosures.Clear();buffGraphConfig=config;buffGraphVersion=Application.version;
        }
        var keys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var id in choices.SelectMany(choice=>choice.Props.Concat(choice.Spells)).Where(id=>id>=0).Distinct())
        {
            var effects=id<30?DataMgr.SpellCardDic[id].lv1Buff.Concat(DataMgr.SpellCardDic[id].lv2Buff).Concat(DataMgr.SpellCardDic[id].lv3Buff):DataMgr.PropsDic[id].effect;
            foreach(var effect in effects)
            {
                if(!buffClosures.TryGetValue(effect,out var assets))
                {
                    var collected=new HashSet<string>(StringComparer.Ordinal);
                    var visited=new HashSet<int>();
                    var pending=new Stack<int>();
                    pending.Push(effect);
                    while(pending.Count>0)
                    {
                        var next=pending.Pop();
                        if(!visited.Add(next)) continue;
                        var node=buffGraph[next];
                        collected.UnionWith(node.Assets);
                        foreach(var child in node.Buffs) pending.Push(child);
                    }
                    buffClosures.Add(effect,assets=collected.ToArray());
                }
                keys.UnionWith(assets);
            }
        }
        return keys.OrderBy(key=>key,StringComparer.Ordinal).ToArray();
    }
    private void MarkReady(bool ready,uint warmed)
    {
        Ready[Local]=ready;Warmed[Local]=warmed;
        if(session.Host) Broadcast();else session.Send(Message.EquipmentReady,w=>{w.Put(revisions[1]);w.Put(Revision);w.Put(ready);w.Put(warmed);});
    }
    internal void ReadReady(NetDataReader r)
    {
        if(session.InBattle && !CoopSession.Finished) throw new InvalidDataException("Readiness changed during battle");
        Protocol.Require(r,13);var revision=r.GetUInt();var roomRevision=r.GetUInt();var value=r.GetBool();var warmed=r.GetUInt();
        if(Selecting || revision!=revisions[1] || roomRevision!=Revision || warmed!=0 && warmed!=Revision) return;
        if(value && EquipmentCatalog.Validate(Choices[1]).Length>0) throw new InvalidDataException("Invalid ready loadout");
        Ready[1]=value;Warmed[1]=warmed;Broadcast();
    }
    internal void ResetReady() {ReleaseBasePreload();Ready[0]=Ready[1]=false;Warmed[0]=Warmed[1]=0;if(session.Host) Broadcast();}
    // The revision is the room's round token, not only a lobby-page counter: the host bumps it when
    // it opens a round, and every guest request that names a revision is compared against it. A
    // request captured in an earlier round (an exit click, a ready report) can therefore never
    // act on the current one, in either direction.
    //
    // Opening a round adopts the new token as warmed on both peers. Begin/BothReady already proved
    // the room warmed the previous revision for these exact choices, and the resources do not
    // change between the two tokens, so leaving Warmed on the old revision made the *next* round's
    // own "was this prepared" check fail: the first restart after any battle threw
    // "Battle configuration was not prepared". The check itself is unchanged below.
    internal void NewRound() {ReleaseBasePreload();Revision++;Warmed[0]=Warmed[1]=Revision;}
    internal void BeginWrite(NetDataWriter w) {w.Put(Revision);Encounter.Write(w);Choices[0].Write(w);Choices[1].Write(w);}
    internal void BeginRead(NetDataReader r)
    {
        Protocol.Require(r,4);var revision=r.GetUInt();var encounter=EncounterSelection.Read(r);
        // The guest already proved it warmed the revision the host opened this round under, and the
        // token must be exactly one newer than the one it knows: anything else is a stale or
        // replayed Begin, which used to be accepted because the check compared the token to itself.
        if(revision!=Revision+1 || encounter.Boss!=Encounter.Boss || encounter.Challenge!=Encounter.Challenge || encounter.Stage!=Encounter.Stage || Warmed[Local]!=Revision) throw new InvalidDataException("Battle configuration was not prepared");
        ReleaseBasePreload();
        Revision=revision;Warmed[0]=Warmed[1]=revision;
        for(var i=0;i<2;i++) {var value=LoadoutSelection.Read(r);if(EquipmentCatalog.Validate(value).Length>0) throw new InvalidDataException("Invalid battle loadout");Choices[i]=value;}
    }
}
