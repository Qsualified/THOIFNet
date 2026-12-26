#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private readonly bool dropEnabled=Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_PILOT")=="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_DROP_TRIAL")=="1";
    internal bool DropTrial=>ClownpiecePattern && dropEnabled;
    private static readonly LoadoutSelection DropLoadout=new(new[]{-1,-1,-1,-1,-1},new[]{10,-1,-1,-1});
    private enum DropMode : byte { Unique, PerPlayer, PersonalOnly }
    private enum DropOutcome : byte { Grant, DenyAlreadyClaimed, DenyIneligible, DenyNotOwner, DenyRetired }

    private sealed class DropRecord
    {
        internal readonly int Id;
        internal readonly DropMode Mode;
        internal readonly byte Owner;
        internal Reward? Native;
        internal string Effect="",PrefabName="";
        internal Vector2 Position;
        internal int ClaimedMask,Winner;
        internal bool Active,Retired,AllowTouch;
        internal DropRecord(int id)
        {
            Id=id;
            Mode=id switch {4=>DropMode.PerPlayer,5=>DropMode.PersonalOnly,_=>DropMode.Unique};
            Owner=(byte)(id is 1 or 5?2:0);
        }
    }

    private static MovementPilotTest? dropProbe;
    private Harmony? dropHooks;
    private Coroutine? dropRun;
    private string? dropFailure,applyingEffect;
    private DropRecord drop=new(1);
    private readonly List<GameObject> dropObjects=new();
    private readonly HashSet<int> seenGuestCasts=new(),grantedDrops=new();
    private readonly List<(string Effect,string Prefab)> dropRewards=new();
    private readonly Queue<bool> dropClaims=new();
    private readonly Queue<DropOutcome> expectedDecisions=new();
    private readonly int[] guestDenials=new int[5];
    private GameObject? dropView;
    private int dropStep,supplyCasts,duplicateCastsRejected,hostRolls,nativeStarts;
    private int guestLocalRewardRolls,guestLocalRewardEats,guestEffectExecutions;
    private int p1NativeEats,p1Grants,p1NotOwnerDenied,hostRetiredDenials;
    private float priorDropEnter,supplyX;

    private static void RequireDrop(bool ok,string label)
    {
        if(!ok) throw new InvalidOperationException("Drop trial: "+label);
    }

    private IEnumerator WaitDrop(Func<bool> cond,float timeoutSec,string label)
    {
        double deadline=Time.realtimeSinceStartupAsDouble+timeoutSec;
        while(true)
        {
            if(dropFailure!=null) throw new InvalidOperationException($"Drop P{actor.Id} {label}: {dropFailure}");
            if(cond()) yield break;
            if(Time.realtimeSinceStartupAsDouble>=deadline)
                throw new TimeoutException($"Drop P{actor.Id} #{drop.Id} {label} after {timeoutSec}s");
            yield return null;
        }
    }

    private void DropException(string message,string trace,LogType type)
    {
        if(type==LogType.Exception) dropFailure??=message;
    }

    private void PrepareDrop()
    {
        dropProbe=this;
        Application.logMessageReceived+=DropException;
        dropHooks=new Harmony("org.dongfang.thoifnet.drop-trial");
        HarmonyMethod Hook(string name)=>new(typeof(MovementPilotTest),name);
        dropHooks.Patch(AccessTools.Method(typeof(RewardTool),"CreateReward"),prefix:Hook(nameof(BeforeRewardRoll)));
        dropHooks.Patch(AccessTools.Method(typeof(Reward),"Eat"),prefix:Hook(nameof(BeforeDropEat)));
        if(room.Host)
        {
            dropHooks.Patch(AccessTools.Method(typeof(Reward),"Start"),postfix:Hook(nameof(BindDrop)));
            dropHooks.Patch(AccessTools.Method(typeof(Reward),"Des"),prefix:Hook(nameof(BeforeDropDes)));
        }
        else
            dropHooks.Patch(AccessTools.Method(typeof(ToolFun),"ExecuteEvents",new[]{typeof(string),typeof(List<int>),typeof(bool)}),
                prefix:Hook(nameof(CountGuestEffect)));

        var tool=EquipmentVisuals.Prefab("物资预制体/Reward").GetComponent<RewardTool>();
        foreach(int id in tool.RewardCfgIds)
        {
            var cfg=BaseSingleTon<ConfigManager>.Instance.cfgReward[id];
            dropRewards.Add((cfg.effect,cfg.prefab));
        }
    }

    private void OpenDrop()
    {
        var battle=BaseSingleTon<BattleManager>.Instance;
        priorDropEnter=battle.m_Enter;
        battle.m_Enter=0;
        skillPanel=BattlePanel.Instance;
        priorShow=skillPanel.ShowUI;
        priorActive=skillPanel.gameObject.activeSelf;
        priorEnabled=skillPanel.SpellChange.enabled;
        skillPanel.ShowUI=true;
        skillPanel.gameObject.SetActive(true);
        skillPanel.SpellChange.enabled=true;
        skillPanel.SpellChange.Init();
        dropRun=Plugin.Instance.StartCoroutine(RunDrop());
    }

    private static bool BeforeRewardRoll(RewardTool __instance)
    {
        var trial=dropProbe!;
        if(!trial.room.Host)
        {
            trial.guestLocalRewardRolls++;
            trial.dropFailure??="Guest rolled a reward";
            return false;
        }
        trial.dropObjects.Add(__instance.gameObject);
        if(++trial.hostRolls!=trial.drop.Id || trial.hostRolls>2)
        {
            trial.dropFailure??="unexpected Host roll";
            return false;
        }
        float weight=GameManager.Instance.Weight;
        Plugin.Log.LogInfo($"PILOT verify drop-roll id={trial.drop.Id} probability={__instance.Probability} weight={weight}");
        if(__instance.Probability*weight<1f) __instance.Probability=100f;
        if(trial.hostRolls==1)
            foreach(int id in __instance.RewardCfgIds)
            {
                var cfg=BaseSingleTon<ConfigManager>.Instance.cfgReward[id];
                Plugin.Log.LogInfo($"PILOT verify drop-cfg id={id} prefab={cfg.prefab} effect={cfg.effect} conditions={cfg.conditions} weights={string.Join(",",cfg.weights)}");
            }
        return true;
    }

    private static void BindDrop(Reward __instance)
    {
        var trial=dropProbe!;
        var record=trial.drop;
        if(record.Id<=2) trial.dropObjects.Add(__instance.gameObject);
        var key=trial.dropRewards.FirstOrDefault(row=>row.Effect==__instance.Effect &&
            __instance.name==EquipmentVisuals.Prefab(row.Prefab).name+"(Clone)").Prefab;
        if(++trial.nativeStarts!=record.Id || record.Retired || string.IsNullOrWhiteSpace(__instance.Effect) ||
            key==null || record.Id>=3 && record.Native!=__instance)
        {
            trial.dropFailure??="unexpected native reward "+__instance.name;
            return;
        }
        record.Effect=__instance.Effect;
        record.PrefabName=key;
        record.Native=__instance;
    }

    private static bool BeforeDropEat(Reward __instance,bool ___m_Enable)
    {
        var trial=dropProbe!;
        if(!trial.room.Host)
        {
            trial.guestLocalRewardEats++;
            trial.dropFailure??="Guest ate a native reward";
            return false;
        }
        var record=trial.drop;
        if(record.Native!=__instance || !record.AllowTouch || !___m_Enable ||
            trial.Arbitrate(1,false)!=DropOutcome.Grant) return false;
        trial.p1NativeEats++;
        return true;
    }

    private static void BeforeDropDes(Reward __instance)
    {
        var trial=dropProbe!;
        if(trial.drop.Native==__instance && !trial.drop.Retired) trial.PublishDrop(false);
    }

    private static void CountGuestEffect(string __0)
    {
        var trial=dropProbe!;
        if(trial.applyingEffect!=null && trial.applyingEffect==__0) trial.guestEffectExecutions++;
    }

    internal void OnSupplyCast()
    {
        // AA1 can run inside ReleaseSkill before the level deduction. Only capture intent here.
        RequireDrop(++supplyCasts==1 && drop.Id==(room.Host?2:1),"unexpected supply cast");
        supplyX=Player.Heart.position.x;
    }

    private void SpawnSupply(float x)
    {
        var prefab=EquipmentVisuals.Prefab("物资预制体");
        var position=new Vector3(x,prefab.transform.position.y,0);
        RequireDrop(Physics2D.RaycastAll(position,Vector2.down).Any(hit=>hit.collider.CompareTag("Ground")),"missing Ground");
        var supply=Object.Instantiate(prefab,position,prefab.transform.rotation);
        dropObjects.Add(supply);
        RequireDrop(supply.GetComponent<WuZi>()!=null,"supply missing WuZi");
        Plugin.Log.LogInfo($"PILOT verify drop-supply id={drop.Id} ground=true pos={position}");
    }

    private IEnumerator CastSupply()
    {
        var p=actor.Player;
        var card=DataMgr.SpellCardDic[10];
        Plugin.Log.LogInfo($"PILOT verify drop-card id=10 costType={card.costType} cost=[{string.Join(",",card.cost)}] times={card.times} cd=[{string.Join(",",card.cD)}] durations=[{string.Join(",",card.durations)}] lv1Event={card.lv1Event}");
        p.CurLevel=p.MaxLevel;
        yield return WaitDrop(()=>p.PlayerNormal.SkillReady(0),5,"Q ready");
        var spell=SpellChange.Instance;
        int charges=spell.QTimes,levelBefore=p.CurLevel;
        float hpBefore=p.CurHP;
        RequireDrop(PlayerNormal.Q==0 && spell.PlayerNormal==p.PlayerNormal,"initial Q");
        TapSkill(true);
        bool CostPaid()=>
            (card.times==0 || spell.QTimes==charges-1) &&
            (card.costType==0
                ? p.CurLevel==levelBefore-p.LevelCost && (card.cost.Count==0 || card.cost[0]==0 || p.LevelCost>0)
                : p.CurHP<hpBefore || p.LevelCost>0) &&
            (p.CurLevel<levelBefore || p.CurHP<hpBefore || spell.QTimes<charges);
        yield return WaitDrop(()=>supplyCasts==1 && PlayerNormal.Q==1 && CostPaid(),
            5,$"AA1 and irreversible supply cost casts={supplyCasts} Q={PlayerNormal.Q} lvl={levelBefore}->{p.CurLevel} cost={p.LevelCost} hp={hpBefore}->{p.CurHP} times={charges}->{spell.QTimes}");
        Plugin.Log.LogInfo($"PILOT verify drop-cost P{actor.Id} Q={PlayerNormal.Q} level={levelBefore}->{p.CurLevel} levelCost={p.LevelCost} hp={hpBefore}->{p.CurHP} QTimes={charges}->{spell.QTimes}");
        if(room.Host) SpawnSupply(supplyX);
        else
        {
            void SendCast()=>Send(Control.DropSpawn,w=>{w.Put(supplyCasts);w.Put(supplyX);});
            SendCast();
            SendCast();
        }
    }

    private void PublishDrop(bool active)
    {
        var record=drop;
        record.Active=active;
        record.Retired=!active;
        record.Position=record.Native!.transform.position;
        Send(Control.DropState,w=>{
            w.Put(record.Id);w.Put((byte)record.Mode);w.Put(record.Owner);w.Put(active);
            w.Put(record.Position.x);w.Put(record.Position.y);w.Put(record.Effect);
        });
    }

    private void RemoveDropView()
    {
        if(dropView) Object.Destroy(dropView);
        dropView=null;
    }

    private void ReadDropState(NetDataReader r)
    {
        Protocol.Require(r,15);
        RequireDrop(r.GetInt()==drop.Id && r.GetByte()==(byte)drop.Mode && r.GetByte()==drop.Owner,"state identity");
        bool active=r.GetBool();
        drop.Position=new Vector2(Protocol.Float(r),Protocol.Float(r));
        string effect=Protocol.ReadString(r,256);
        string key=dropRewards.FirstOrDefault(row=>row.Effect==effect).Prefab;
        RequireDrop(!drop.Retired && !string.IsNullOrWhiteSpace(effect) && key!=null &&
            (!drop.Active || drop.Effect==effect),"invalid reward state");
        if(active)
        {
            drop.Effect=effect;
            if(!dropView)
            {
                dropView=new GameObject("Drop "+drop.Id);
                var marker=dropView.AddComponent<SpriteRenderer>();
                var source=EquipmentVisuals.Prefab(key!).GetComponentsInChildren<SpriteRenderer>(true)
                    .FirstOrDefault(renderer=>renderer.sprite);
                marker.sprite=source?source!.sprite:EquipmentVisuals.Sprites.Values.First(sprite=>sprite);
                marker.sortingOrder=100;
            }
            dropView!.transform.position=drop.Position;
        }
        else
        {
            RequireDrop(drop.Active,"retirement without spawn");
            RemoveDropView();
            drop.Retired=true;
        }
        drop.Active=active;
    }

    private string DropStats()
    {
        var p=actor.Player;
        return $"hp={p.CurHP} frag={p.SnowflakeFragment} level={p.CurLevel} exp={p.CurExp} energy={p.Energy}";
    }

    private void ReadDropDecision(NetDataReader r)
    {
        Protocol.Require(r,5);
        RequireDrop(r.GetInt()==drop.Id,"decision id");
        var outcome=(DropOutcome)r.GetByte();
        string effect=Protocol.ReadString(r,256);
        RequireDrop(expectedDecisions.Count>0 && expectedDecisions.Dequeue()==outcome,"unexpected decision "+outcome);
        if(outcome==DropOutcome.Grant)
        {
            RequireDrop(drop.Active && effect==drop.Effect && effect.Length>0 && grantedDrops.Add(drop.Id),"invalid grant");
            string before=DropStats();
            applyingEffect=effect;
            try { ToolFun.ExecuteEvents(effect); }
            finally { applyingEffect=null; }
            RequireDrop(guestEffectExecutions==grantedDrops.Count,"guest invocation count");
            Plugin.Log.LogInfo($"PILOT verify drop-effect id={drop.Id} effect={effect} before={before} after={DropStats()}");
        }
        else
        {
            RequireDrop(effect=="" && guestEffectExecutions==grantedDrops.Count,"denial effect");
            guestDenials[(int)outcome]++;
            if(outcome is DropOutcome.DenyAlreadyClaimed or DropOutcome.DenyRetired) RemoveDropView();
        }
        Plugin.Log.LogInfo($"PILOT verify drop-decision id={drop.Id} outcome={outcome} executions={guestEffectExecutions}");
    }

    private void ReceiveDrop(Control kind,NetDataReader r)
    {
        switch(kind)
        {
            case Control.DropSpawn when room.Host:
                Protocol.Require(r,8);
                int seq=r.GetInt();
                float x=Protocol.Float(r);
                RequireDrop(seq==1 && drop.Id==1,"cast sequence");
                if(seenGuestCasts.Add(seq)) SpawnSupply(x);
                else duplicateCastsRejected++;
                break;
            case Control.DropState when !room.Host:
                ReadDropState(r);
                break;
            case Control.DropClaim when room.Host:
                Protocol.Require(r,5);
                RequireDrop(r.GetInt()==drop.Id && dropClaims.Count<2,"claim id or count");
                dropClaims.Enqueue(r.GetBool());
                break;
            case Control.DropDecision when !room.Host:
                ReadDropDecision(r);
                break;
            case Control.DropSync:
                Protocol.Require(r,1);
                int step=r.GetByte();
                RequireDrop(step==dropStep+1,"sync order");
                dropStep=step;
                break;
            default: throw new InvalidOperationException("Wrong drop message direction");
        }
    }

    private DropOutcome Arbitrate(int player,bool ineligible)
    {
        if(drop.Mode==DropMode.PersonalOnly && player!=drop.Owner) return DropOutcome.DenyNotOwner;
        int bit=1<<(player-1);
        if((drop.ClaimedMask&bit)!=0 || drop.Mode==DropMode.Unique && drop.Winner!=0)
            return DropOutcome.DenyAlreadyClaimed;
        if(drop.Retired || !drop.Active || !drop.Native) return DropOutcome.DenyRetired;
        if(ineligible) return DropOutcome.DenyIneligible;
        drop.ClaimedMask|=bit;
        if(drop.Mode==DropMode.Unique) drop.Winner=player;
        return DropOutcome.Grant;
    }

    private IEnumerator DecideClaim(DropOutcome expected)
    {
        yield return WaitDrop(()=>dropClaims.Count>0,5,"Guest claim");
        var result=Arbitrate(2,dropClaims.Dequeue());
        RequireDrop(result==expected,$"expected {expected}, got {result}");
        if(drop.Id==1 && result==DropOutcome.Grant)
            RequireDrop(drop.Native && Arbitrate(1,false)==DropOutcome.DenyAlreadyClaimed && p1NativeEats==0,
                "P1 lost contested touch");
        Send(Control.DropDecision,w=>{
            w.Put(drop.Id);w.Put((byte)result);w.Put(result==DropOutcome.Grant?drop.Effect:"");
        });
        if(result==DropOutcome.DenyRetired) hostRetiredDenials++;
        if(result==DropOutcome.Grant && (drop.Mode!=DropMode.PerPlayer || drop.ClaimedMask==3))
        {
            PublishDrop(false);
            Object.Destroy(drop.Native!.gameObject);
        }
        Plugin.Log.LogInfo($"PILOT verify drop-claim id={drop.Id} result={result} mask={drop.ClaimedMask} winner={drop.Winner} retired={drop.Retired}");
    }

    private void SyncDrop(int step)=>Send(Control.DropSync,w=>w.Put((byte)step));

    private IEnumerator HostDrops()
    {
        for(int id=1;id<=6;id++)
        {
            if(id==2) yield return CastSupply();
            if(id>=3)
            {
                var prefab=EquipmentVisuals.Prefab(drop.PrefabName);
                var clone=Object.Instantiate(prefab,drop.Position,Quaternion.identity);
                dropObjects.Add(clone);
                drop.Native=clone.GetComponent<Reward>();
                drop.Native.Effect=drop.Effect;
            }
            yield return WaitDrop(()=>nativeStarts==id && drop.Native!=null,12,"native Reward.Start");
            if(id<=2)
            {
                RequireDrop(hostRolls==id && seenGuestCasts.Count==1 && duplicateCastsRejected==1,"cast dedup or RNG");
                var landed=AccessTools.FieldRefAccess<Reward,bool>("m_CanOtherMove");
                yield return WaitDrop(()=>drop.Native && landed(drop.Native!),6,"native Ground collision");
            }
            RequireDrop(!drop.Retired,"premature expiry");
            PublishDrop(true);
            yield return WaitDrop(()=>dropStep==2*id,5,"Guest saw drop");
            switch(id)
            {
                case 1:
                    yield return DecideClaim(DropOutcome.Grant);
                    yield return DecideClaim(DropOutcome.DenyAlreadyClaimed);
                    break;
                case 2:
                    // Hold the racing claim until the real PlayerCore trigger has run Eat -> Des.
                    var body=drop.Native!.GetComponentInChildren<Rigidbody2D>();
                    var core=actor.Root.GetComponentsInChildren<CircleCollider2D>(true).Single(c=>c.CompareTag("PlayerCore"));
                    var trigger=drop.Native.GetComponentsInChildren<Collider2D>().First(c=>c.enabled && c.isTrigger);
                    body.position=(Vector2)core.bounds.center+Vector2.up*4;
                    yield return new WaitForFixedUpdate();
                    yield return new WaitForFixedUpdate();
                    drop.AllowTouch=true;
                    body.position+=(Vector2)(core.bounds.center-trigger.bounds.center);
                    yield return WaitDrop(()=>drop.Retired && p1NativeEats==1,4,"native P1 pickup");
                    RequireDrop(drop.Winner==1,"P1 winner");
                    yield return DecideClaim(DropOutcome.DenyAlreadyClaimed);
                    break;
                case 3:
                    yield return DecideClaim(DropOutcome.DenyIneligible);
                    RequireDrop(drop.Active && drop.Native && drop.ClaimedMask==0,"full inventory consumed reward");
                    yield return DecideClaim(DropOutcome.Grant);
                    break;
                case 4:
                    RequireDrop(Arbitrate(1,false)==DropOutcome.Grant,"P1 per-player grant");
                    ToolFun.ExecuteEvents(drop.Effect);
                    p1Grants++;
                    RequireDrop(Arbitrate(1,false)==DropOutcome.DenyAlreadyClaimed && drop.ClaimedMask==1 &&
                        drop.Active && drop.Native,"duplicate P1 or retired too early");
                    yield return DecideClaim(DropOutcome.Grant);
                    yield return DecideClaim(DropOutcome.DenyAlreadyClaimed);
                    break;
                case 5:
                    RequireDrop(Arbitrate(1,false)==DropOutcome.DenyNotOwner && drop.ClaimedMask==0 &&
                        drop.Active && drop.Native,"personal ownership");
                    p1NotOwnerDenied++;
                    yield return DecideClaim(DropOutcome.Grant);
                    break;
                case 6:
                    RequireDrop(drop.Native && drop.Active && !drop.Retired,"missing reward before clear");
                    EventMgr.ExecuteEvent("清理战场");
                    RequireDrop(drop.Retired && drop.ClaimedMask==0,"native Des on clear");
                    yield return DecideClaim(DropOutcome.DenyRetired);
                    break;
            }
            int mask=id switch {2=>1,4=>3,6=>0,_=>2};
            RequireDrop(drop.Retired && drop.ClaimedMask==mask && p1NativeEats==(id==1?0:1),"final ownership");
            yield return WaitDrop(()=>dropStep==2*id+1 && !drop.Native,5,"retirement confirmed");
            RequireDrop(dropClaims.Count==0,"extra claims");
            Plugin.Log.LogInfo($"PILOT verify drop-host id={id} mode={drop.Mode} owner={drop.Owner} mask={mask} nativeEats={p1NativeEats} rolls={hostRolls}");
            if(id<6)
            {
                drop=new DropRecord(id+1){Effect=drop.Effect,PrefabName=drop.PrefabName,Position=drop.Position};
                SyncDrop(id+1);
            }
        }
        RequireDrop(p1Grants==1 && p1NotOwnerDenied==1 && hostRetiredDenials==1 && nativeStarts==6 &&
            hostRolls==2 && duplicateCastsRejected==1,"Host totals");
        Plugin.Log.LogInfo($"PILOT verify drop-arbitration duplicateCasts={duplicateCastsRejected} perPlayerP1={p1Grants} notOwner={p1NotOwnerDenied} retiredDenied={hostRetiredDenials} rewards={nativeStarts}");
        SyncDrop(7);
    }

    private void ClaimDrop(DropOutcome expected,bool ineligible=false)
    {
        expectedDecisions.Enqueue(expected);
        Send(Control.DropClaim,w=>{w.Put(drop.Id);w.Put(ineligible);});
    }

    private IEnumerator GuestDrops()
    {
        yield return CastSupply();
        for(int id=1;id<=6;id++)
        {
            yield return WaitDrop(()=>dropStep==id && drop.Active && dropView,20,"display marker");
            RequireDrop(guestLocalRewardRolls==0 && guestLocalRewardEats==0,"Guest native reward");
            SyncDrop(2*id);
            if(id==3)
            {
                ClaimDrop(DropOutcome.DenyIneligible,true);
                yield return WaitDrop(()=>expectedDecisions.Count==0,5,"ineligible denial");
                RequireDrop(drop.Active && dropView && guestEffectExecutions==1,"ineligible consumption");
            }
            ClaimDrop(id switch {2=>DropOutcome.DenyAlreadyClaimed,6=>DropOutcome.DenyRetired,_=>DropOutcome.Grant});
            if(id is 1 or 4) ClaimDrop(DropOutcome.DenyAlreadyClaimed);
            yield return WaitDrop(()=>drop.Retired && !dropView && expectedDecisions.Count==0,8,"decisions and retirement");
            int executions=id switch {1 or 2=>1,3=>2,4=>3,_=>4};
            RequireDrop(guestEffectExecutions==executions,"Guest effect total");
            Plugin.Log.LogInfo($"PILOT verify drop-guest id={id} mode={drop.Mode} executions={executions} markerRemoved=true");
            if(id<6) drop=new DropRecord(id+1);
            SyncDrop(2*id+1);
        }
        yield return WaitDrop(()=>dropStep==7,5,"Host totals");
        RequireDrop(guestDenials[(int)DropOutcome.DenyAlreadyClaimed]==3 && guestDenials[(int)DropOutcome.DenyIneligible]==1 &&
            guestDenials[(int)DropOutcome.DenyRetired]==1 && grantedDrops.Count==4,"Guest totals");
    }

    private IEnumerator RunDrop()
    {
        yield return WaitDrop(()=>peerStep>0,5,"peer start");
        actor.Player.CurHP=3;
        SyncDrop(1);
        yield return WaitDrop(()=>dropStep==1,5,"ready");
        if(room.Host) yield return HostDrops();
        else yield return GuestDrops();
        RequireDrop(dropFailure==null && supplyCasts==1 && guestLocalRewardRolls==0 && guestLocalRewardEats==0,
            dropFailure??"unexpected cast or Guest native chain");
        Plugin.Log.LogInfo($"PILOT verify drop-complete P{actor.Id} casts={supplyCasts} rolls={hostRolls} guestRolls={guestLocalRewardRolls} guestEats={guestLocalRewardEats} guestEffects={guestEffectExecutions}");
        done=true;
        Send(Control.Done);
    }

    private void StopDrop()
    {
        if(dropRun!=null) Plugin.Instance.StopCoroutine(dropRun);
        dropRun=null;
        Application.logMessageReceived-=DropException;
        dropHooks?.UnpatchSelf();
        dropHooks=null;
        dropProbe=null;
        RemoveDropView();
        foreach(var root in dropObjects)
            if(root)
            {
                root.SetActive(false);
                Object.Destroy(root);
            }
        dropObjects.Clear();
        if(skillPanel)
        {
            BaseSingleTon<BattleManager>.Instance.m_Enter=priorDropEnter;
            skillPanel!.ShowUI=priorShow;
            skillPanel.SpellChange.enabled=priorEnabled;
            skillPanel.gameObject.SetActive(priorActive);
        }
        skillPanel=null;
        drop=new DropRecord(1);
        seenGuestCasts.Clear();
        grantedDrops.Clear();
        dropRewards.Clear();
        dropClaims.Clear();
        expectedDecisions.Clear();
        Array.Clear(guestDenials,0,guestDenials.Length);
        dropStep=supplyCasts=duplicateCastsRejected=hostRolls=nativeStarts=0;
        priorDropEnter=supplyX=0;
        guestLocalRewardRolls=guestLocalRewardEats=guestEffectExecutions=0;
        p1NativeEats=p1Grants=p1NotOwnerDenied=hostRetiredDenials=0;
        dropFailure=applyingEffect=null;
    }
}
#endif
