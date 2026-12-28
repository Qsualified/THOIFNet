using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroTwoBattlesTest
{
    private static bool holdVictory;
    private static float diedAt, survivorHp;
    internal static readonly (int Instance, float Input, float Rate, bool Capped)[] InitialExperience =
        new (int, float, float, bool)[2];
    private static int down;
    private static string Mode=>Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP");

    private static void Down(int id)
    {
        var actor=ActorContexts.Actors[id-1];
        var mate=ActorContexts.Actors[2-id];
        using(mate.Enter())
        {
            mate.Player.设置血量=true; mate.Player.CurHP=Mathf.Max(1,mate.Player.CurHP-1); mate.Player.设置血量=false;
            survivorHp=mate.Player.CurHP;
        }
        actor.Player.DieFun();
        diedAt=Time.realtimeSinceStartup; down=id;
    }

    [HarmonyPatch(typeof(HeroBattleRewards),nameof(HeroBattleRewards.Complete))]
    private static class VictoryBoundary
    {
        private static bool Prefix(HeroBattleRewards __instance,HeroRun run)
        {
            if(Enabled && CoopSession.Host && Mode=="Experience")
                Plugin.Log.LogInfo("S8 native victory boundary "+string.Join(" / ",ActorContexts.Actors.Select(a=>$"P{a.Id} hp={a.Player.CurHP} timer={a.Revival!=null}")));
            if (!Enabled || !CoopSession.Host || Mode is not ("TwoBattles" or "CampCut" or "RewardCut")) return true;
            holdVictory=Mode=="RewardCut";
            if (down==0)
            {
                Down(2);
                if (CoopSession.Hero!.Shared.Out.Count==1)
                {
                    // Deliver the real second victory at a controlled point in the real revive timer.
                    Plugin.Instance.StartCoroutine(DeliverNearDeadline(__instance,run));
                    return false;
                }
            }
            Check(ActorContexts.Actors[down-1].Dead && ActorContexts.Actors[down-1].Revival!=null,"down timer active at victory");
            float remaining=15-(Time.realtimeSinceStartup-diedAt);
            if (run.Shared.Out.Count==1) Check(remaining>0 && remaining<=.51f,"victory delivered before original revive deadline");
            Plugin.Log.LogInfo($"S4 victory boundary dead={down} remaining={remaining:F2} survivor={survivorHp}");
            return true;
        }
        private static IEnumerator DeliverNearDeadline(HeroBattleRewards rewards,HeroRun run)
        {
            yield return Wait("deliver real victory near revive deadline",()=>Time.realtimeSinceStartup-diedAt>=14.5f);
            rewards.Complete(run);
        }
    }

    [HarmonyPatch(typeof(NetworkSession),nameof(NetworkSession.Send))]
    private static class HoldVictoryMessages
    {
        private static bool Prefix(Message type)=>!holdVictory || type is not (Message.PairRecord or Message.PairEnd or Message.CampState);
    }

    internal static IEnumerator Views(NetworkSession room,string step)
    {
        Check(AudioListener.volume==0,"isolated audio muted");
        bool battleView=step.StartsWith("fight",StringComparison.Ordinal) || step.StartsWith("battle-",StringComparison.Ordinal) ||
            step.StartsWith("route-",StringComparison.Ordinal) && CoopSession.Hero?.Camp.Phase==CampPhase.Fighting;
        bool dark=false;
        if(Mode=="Route" && (battleView || step.StartsWith("retry-",StringComparison.Ordinal)))
        {
            // On retry the guest need not receive a second encounter tip. Compare its
            // replicated state to the native controller selected by the host.
            string tag="hud-"+room.Epoch;
            if(room.Host)
            {
                int row=CoopSession.Hero!.Shared.CurData3;
                var rows=HoreModeSettings.Instance.Data3s;
                if(row>=0 && row<rows.Count && rows[row].EventPrefab &&
                    rows[row].EventPrefab.GetComponent<BattleEvent2>()) Mark(tag+"-dark");
                Mark(tag+"-ready");
            }
            else yield return Wait("host encounter type",()=>Seen(tag+"-ready"),15);
            dark=Seen(tag+"-dark");
        }
        if(dark)
        {
            var battle=BattlePanel.Instance;
            var groups=battle.GetComponents<CanvasGroup>();
            yield return Wait("dark encounter hides HUD",()=>room.World.Hud.EncounterDark &&
                (!battle.gameObject.activeInHierarchy || groups.Any(g=>g.alpha<.01f)) &&
                (!CoopHud.HealthRoot || !CoopHud.HealthRoot!.gameObject.activeInHierarchy) &&
                (!CoopHud.HeroWallet || !CoopHud.HeroWallet!.gameObject.activeInHierarchy),15);
            Check(!room.Host || BattleEvent2.m_Go && !battle.ShowUI,"dark encounter hid battle HUD "+step);
        }
        else if(battleView)
        {
            var nativeGroups=BattlePanel.Instance.GetComponents<CanvasGroup>();
            yield return Wait("native HUD fade complete",()=>!room.World.Hud.EncounterDark &&
                nativeGroups.All(g=>g.alpha>.99f));
        }
        if (!room.Host && battleView && !dark)
        {
            var panel=BattlePanel.Instance.PropItem.transform;
            yield return Wait("visible guest item icons",()=>panel.GetComponentsInChildren<UnityEngine.UI.Image>()
                .Count(icon=>icon.enabled && icon.sprite && icon.canvasRenderer.GetAlpha()>.99f)==CoopSession.Hero!.Camp.GuestProps.Length);
            Plugin.Log.LogInfo("Hero native guest items "+step+" "+string.Join(",",panel.GetComponentsInChildren<TransImage>().Where(i=>i.sprite).Select(i=>i.sprite.name)));
        }
        var camp=CoopSession.Hero?.Camp;
        if(camp?.Selecting==true)
        {
            NewPanelBase page=room.Host ? (camp.Selection[0]==1 ? (NewPanelBase)LevelSelected.Instance : RoomSelected.Instance) : camp.GuestSelection!;
            string VisibleChoices()
            {
                if(page is LevelSelected floor)
                {
                    var title=floor.CurLevel.gameObject.activeInHierarchy ? floor.CurLevel : floor.CurLevel1;
                    var label=floor.LevelInfo.gameObject.activeInHierarchy ? floor.LevelInfo : floor.LevelInfo1;
                    if(!title.sprite || label.text.Length==0) return "";
                    string heat=string.Join(",",floor.ItemParent.GetComponentsInChildren<UnityEngine.UI.Toggle>().Select(t=>t.isOn?1:0));
                    return title.sprite.name+" / "+label.text+" / "+heat;
                }
                var rooms=(RoomSelected)page;
                string Lines(GameObject full,GameObject empty,GameObject alternate)
                {
                    var side=full.activeSelf ? full : empty.activeSelf ? empty : alternate;
                    return string.Join(" / ",side.GetComponentsInChildren<TransText>().Select(t=>t.text));
                }
                var layout=string.Join(",",rooms.GetComponentsInChildren<Tool014>().Select(v=>
                    v.GetComponent<UnityEngine.UI.VerticalLayoutGroup>().spacing+"/"+v.transform.localScale.x));
                return Lines(rooms.左侧有内容,rooms.左侧无内容,rooms.左侧无内容1)+" | "+Lines(rooms.右侧有内容,rooms.右侧无内容,rooms.右侧无内容1)+" | "+layout;
            }
            var proof=Path.Combine(Path.GetTempPath(),"thoif-selection-"+room.Pair!.Store.Current!.Open!.Run+"-"+step);
            yield return Wait("visible native selection "+step,()=>page.gameObject.activeInHierarchy && page.GetComponent<CanvasGroup>().alpha>.99f &&
                VisibleChoices().Length>0 && !DynamicPanel.Instance.ExistTeaching && !DynamicPanel.Instance.ExistTC);
            if(room.Host) File.WriteAllText(proof,VisibleChoices());
            else
            {
                yield return Wait("matching host selection "+step,()=>File.Exists(proof) && File.ReadAllText(proof)==VisibleChoices());
                Check(!page.enabled && !page.GetComponent<CanvasGroup>().blocksRaycasts &&
                    page.GetComponentsInChildren<UnityEngine.UI.Graphic>(true).All(g=>!g.raycastTarget),"spectator controls inert "+step);
                var head=room.Pair.Store.Head;
                InputMgr.SouthD?.Invoke(1); InputMgr.EastD?.Invoke(1);
                yield return null;
                Check(camp.Selecting && page.gameObject.activeInHierarchy && room.Pair.Store.Head==head &&
                    !DynamicPanel.Instance.ExistFrame,"guest confirm and back preserve host selection "+step);
            }
            Plugin.Log.LogInfo($"HERO native spectator {step} {page.GetType().Name} {VisibleChoices()}");
        }
        var role=room.Host?"host":"guest";
        var peer=room.Host?"guest":"host";
        if(Mode=="Route" && camp?.Phase==CampPhase.Fighting && step.StartsWith("route-",StringComparison.Ordinal) && !room.World.Hud.EncounterDark && room.World.Hud.BossMax>0)
        {
            var battle=BattlePanel.Instance;
            // Doremy displays a question mark and challenge Reimu initially caps the total at six.
            // Compare the sprites chosen by the native HUD, including those exceptions.
            var nativeSprites=new Dictionary<string,System.Threading.Tasks.Task<Sprite>>();
            bool Matches(TransImage slot,string key)
            {
                if(!slot.isActiveAndEnabled) return true;
                if(string.IsNullOrEmpty(key)) return false;
                if(!nativeSprites.TryGetValue(key,out var expected))
                {
                    var spritePath=DataMgr.AssetPathDic[key];
                    expected=AssetUtil.LoadSpriteAsync(spritePath.Contains("4K")?ToolFun.Get1K2K4KPath(spritePath):spritePath);
                    nativeSprites.Add(key,expected);
                }
                return expected.IsCompleted && slot.sprite==expected.GetAwaiter().GetResult();
            }
            var deadline=Time.realtimeSinceStartup+3;
            while(!Matches(battle.CurrentStageNum,room.World.Hud.StageIcon) || !Matches(battle.TotalStageNum,room.World.Hud.StageCountIcon))
            {
                if(Time.realtimeSinceStartup>=deadline)
                {
                    Plugin.Log.LogWarning($"S7 stage visual mismatch {step} {role} requested={room.World.Hud.StageIcon}/{room.World.Hud.StageCountIcon} visible={battle.CurrentStageNum.sprite?.name}/{battle.TotalStageNum.sprite?.name}");
                    break;
                }
                yield return null;
            }
        }
        Mark(step+role+"-ready");
        yield return Wait("both views ready "+step,()=>Seen(step+peer+"-ready"));
        // A read-only native tutorial can still cover the spectator board after the host closes it.
        if(camp?.Selecting==true) yield return Wait("uncovered selection "+step,()=>!DynamicPanel.Instance.GetComponentInChildren<TC>());
        yield return new WaitForEndOfFrame();
        var path=Path.Combine(Plugin.SaveDirectory,step+"-"+role+".png");
        ScreenCapture.CaptureScreenshot(path);
        yield return Wait("screenshot "+step,()=>File.Exists(path) && new FileInfo(path).Length>0);
        Mark(step+role);
        yield return Wait("paired screenshot "+step,()=>Seen(step+(room.Host?"guest":"host")));
        var hud=room.World.Hud;
        if (!hud.Ready || camp==null)
        {
            Plugin.Log.LogInfo($"S4 HUD {step} role={role} epoch={room.Epoch} phase={camp?.Phase} UI only");
            yield break;
        }
        if(Mode=="Route" && step.StartsWith("route-",StringComparison.Ordinal))
        {
            var playing=UnityEngine.Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None)
                .Where(a=>a.isPlaying && a.clip).Select(a=>a.clip.name).Distinct();
            Plugin.Log.LogInfo($"S7 muted audio {step} {role}: {string.Join(",",playing)}");
        }
        var native=BattlePanel.Instance;
        if(native.gameObject.activeInHierarchy && !hud.EncounterDark && hud.BossMax>0 && native.CurrentStageNum.sprite && native.TotalStageNum.sprite)
            Plugin.Log.LogInfo($"S7 stage HUD {step} {role} snapshot={hud.StageIcon}/{hud.StageCountIcon} sprites={native.CurrentStageNum.sprite.name}/{native.TotalStageNum.sprite.name} enabled={native.CurrentStageNum.isActiveAndEnabled}/{native.TotalStageNum.isActiveAndEnabled}");
        if(CoopHud.HealthRoot && step is "down" or "revived" or "retry" or "route-1")
        {
            var icons=CoopHud.HealthRoot!.GetComponentsInChildren<UnityEngine.UI.Image>()
                .Where(icon=>icon.enabled).Select(icon=>icon.sprite?icon.sprite.name:"(pending)");
            Plugin.Log.LogInfo($"S7 native HP {step} {role}: {string.Join(",",icons)}");
        }
        Plugin.Log.LogInfo($"S4 HUD {step} role={role} epoch={room.Epoch} phase={camp.Phase} hp={hud.Players[0].Hp}/{hud.Players[1].Hp} Q={hud.Players[0].Q}/{hud.Players[1].Q} coins={hud.Players[0].Coins}/{hud.Players[1].Coins} boss={hud.Stage}/{hud.StageCount} max={hud.BossMax} props={string.Join(",",camp.GuestProps)} ping={room.Ping} snapshots={room.World.ReceivedSnapshots}");
    }

    [HarmonyPatch(typeof(Player),nameof(Player.Init))]
    private static class ExperienceTrace
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            foreach (var op in code)
            {
                if (op.Calls(AccessTools.PropertySetter(typeof(Player),nameof(Player.CurExp))))
                {
                    op.opcode=OpCodes.Call;
                    op.operand=AccessTools.Method(typeof(ExperienceTrace),nameof(RestoreExp));
                }
                yield return op;
            }
        }
        private static void RestoreExp(Player player,float value)
        {
            // Passives may change ExpRate after Player.Init, before the playable HUD frame.
            if (Enabled && ActorContexts.Resolve(player) is { Id: 1 or 2 } actor)
            {
                var rate=player.ExpRate;
                InitialExperience[actor.Id-1]=(player.GetInstanceID(),value,rate,player.CurLevel>=player.MaxLevel);
                Plugin.Log.LogInfo($"S4 native experience setter P{actor.Id} input={value} rate={rate}");
            }
            player.CurExp=value;
        }
        private static void Prefix(Player __instance)
        {
            var actor=ActorContexts.Resolve(__instance);
            if (Enabled && CoopSession.Hero!=null && actor!=null)
                Plugin.Log.LogInfo($"S4 init input P{actor.Id} level={actor.Data.HeroLevel} saved={actor.Data.HeroExp} instance={__instance.CurExp} camp={BaseSingleTon<BattleManager>.Instance.IsIntermission}");
        }
    }

    private static void Growth(string step)
    {
        foreach (var a in ActorContexts.Actors)
            using(a.Enter())
                Plugin.Log.LogInfo($"S4 growth {step} P{a.Id} level={a.Player.CurLevel} HeroExp={a.Data.HeroExp} CurExp={a.Player.CurExp} rate={a.Player.ExpRate} hp={a.Player.CurHP} coins={a.Data.CoinInner}/{a.Data.CoinTotal} Q={a.Data.Q}/{a.Data.QUniID1}/{SpellChange.Instance.QTimes} E={a.Data.E}/{a.Data.EUniID1}/{SpellChange.Instance.ETimes}");
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        if (room.Host) { yield return Wait("hero entry ready",()=>room.CanBeginHero); room.BeginHero(); }
        var pair=room.Pair!;
        string firstAttempt="", runId=""; int lastHistory=0, itemOwner=Mode=="CampCut"?2:1, selectedItem=-1;
        float beforeCamp=0, campExp=0;
        for (int fight=1;fight<=2;fight++)
        {
            yield return Wait("actors",()=>CoopSession.Hero?.CampEntered==true && !CoopSession.Starting &&
                !LoadingPanel.Instance.gameObject.activeInHierarchy && (!room.Host || room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready));
            var run=CoopSession.Hero!;
            var camp=run.Camp;
            if (room.Host)
            {
                if (fight==1)
                {
                    run.Personal(2).CurSp1[0]=20;
                    // A native post-victory draw of 172 failed during the next player build.
                    if (Mode=="TwoBattles")
                    {
                        run.Personal(2).PropSlotCountHero=2;
                        run.Personal(2).CurProp1[1]=172;
                    }
                }
                if (fight==2)
                {
                    Growth("return-camp");
                    var first=ActorContexts.Actors[0]; var second=ActorContexts.Actors[1];
                    campExp=first.Player.CurExp;
                    var (_,initializationInput,initializationRate,_)=InitialExperience[0];
                    Check(Mathf.Approximately(initializationInput,beforeCamp) && Mathf.Approximately(campExp,beforeCamp*initializationRate) && second.Player.CurExp==0 && second.Data.HeroExp==19,"native camp experience per owner");
                    Check(run.Shared.Out.Count==1 && run.Personal(2).Out.Count==1,"return history once");
                }
            }
            if (fight==2)
            {
                Check(pair.Store.Current!.Open!.Phase=="camp","replicated return camp");
                yield return Views(room,"return-camp");
                camp.Local(CampAction.Bag);
                yield return Wait("both return bags",()=>camp.Bags==3);
                yield return Views(room,"return-bags");
                camp.Local(CampAction.CloseBag);
                yield return Wait("return bags closed",()=>camp.Bags==0);
                if(Mode=="TwoBattles") yield return HeroTradeTest.ReturnShop(room,run);
            }
            if (room.Host)
            {
                var lift=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
                foreach(var a in ActorContexts.Actors) a.Player.transform.position=lift.transform.position;
                Mark("lift"+fight);
            }
            yield return Wait("lift",()=>Seen("lift"+fight));
            camp.Local(CampAction.Wait);
            var page=fight==1?(NewPanelBase)LevelSelected.Instance:RoomSelected.Instance;
            yield return Wait("select",()=>camp.Selecting && (!room.Host || page.gameObject.activeInHierarchy &&
                !page.HideDuration && !page.CantOprate && !DynamicPanel.Instance.ExistTC &&
                !DynamicPanel.Instance.ExistTeaching && page.GetComponent<CanvasGroup>().alpha>.95f));
            yield return Views(room,"select"+fight);
            if (room.Host)
            {
                if (fight==1)
                {
                    LevelSelected.Instance.Depart();
                    if (DynamicPanel.Instance.ExistFrame && camp.Selecting) DynamicPanel.Instance.ComfirmNoBtn.onClick.Invoke();
                }
                else RoomSelected.Instance.出发(1);
            }
            yield return Wait("first battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0);
            var basis=pair.Store.Current!.Open!;
            Check(basis.Phase=="battle" && basis.Attempt!=firstAttempt,"new battle attempt "+fight);
            firstAttempt=basis.Attempt; runId=basis.Run;
            Check(camp.IntroSeen && SceneAdvances==(room.Host?fight:0),"both openings shown and world advances once per departure");
            if (room.Host && fight==1)
                using(ActorContexts.Actors[0].Enter()) ActorContexts.Actors[0].Player.InvincibleTime=30;
            if (room.Host)
                File.WriteAllText(Path.Combine(Path.GetTempPath(),"thoif-hud-"+runId+fight),
                    string.Join("/",ActorContexts.Actors.Select(a=>a.Data.Q+":"+a.Data.QP.Times1)));
            var charges=Path.Combine(Path.GetTempPath(),"thoif-hud-"+runId+fight);
            yield return Wait("native card counts",()=>File.Exists(charges));
            var displayed=string.Join("/",room.World.Hud.Players.Select(p=>p.Q+":"+p.QTimes));
            var actual=File.ReadAllText(charges);
            Check(displayed==actual && (fight!=1 || actual=="15:6/20:2"),"actual HUD charges "+displayed+" native="+actual);
            if(Mode=="TwoBattles")
            {
                yield return Wait("P2 native attack orb",()=>GameObject.Find("攻击阴阳玉(Clone)") is GameObject orb &&
                    orb.GetComponentsInChildren<Renderer>().Any(r=>r.enabled));
                Check(run.Camp.GuestProps.Contains(172),"P2 equipped attack orb");
            }
            yield return Views(room,"fight"+fight);
            if (room.Host)
            {
                Growth("start"+fight);
                if (fight==1)
                {
                    var second=ActorContexts.Actors[1];
                    yield return Wait("P2 vulnerable",()=>{using(second.Enter()) return !second.Player.Invincible && !BaseSingleTon<BattleManager>.Instance.Invincible();});
                    using(second.Enter())
                    {
                        Check(Player.AllStageNoHit==1 && Player.AllStageNoKill==1,"P2 begins with native clean grade");
                        second.Player.Hit(null,1,true);
                    }
                    yield return Wait("P2 native damage",()=>{using(second.Enter()) return Player.HitTimes>0;});
                }
                if (fight==2)
                {
                    var first=ActorContexts.Actors[0]; var second=ActorContexts.Actors[1];
                    // The playable-frame retry snapshot contains the post-initialization value.
                    var (_,initializationInput,initializationRate,_)=InitialExperience[0];
                    var expectedExp=campExp*initializationRate;
                    Plugin.Log.LogInfo($"S8 second battle exp input={initializationInput} rate={initializationRate} retry={first.Data.CurExp1}/{second.Data.CurExp1} live={first.Player.CurExp}/{second.Player.CurExp}");
                    Check(Mathf.Approximately(first.Data.CurExp1,expectedExp) && Mathf.Approximately(initializationInput,campExp) && Mathf.Approximately(first.Player.CurExp,expectedExp) &&
                        second.Player.CurExp==0 && second.Data.CurExp1==19 && second.Data.HeroExp==19,"native second battle experience per owner");
                    Check(run.Personal(itemOwner).CurKnapsack.Any(p=>p.ID==selectedItem),"claimed item still belongs to buyer");
                    var d=run.Personal(2);
                    Check(d.QUniID1==d.CurEquipSpellCards[0].UniqueID && d.QTimes1==d.CurEquipSpellCards[0].Times && d.CurTotalCoin1==d.CoinTotal && d.CurCoin1==d.CoinInner,"second battle owner snapshot");
                }
                float limit=Time.realtimeSinceStartup+180, hitAt=Time.realtimeSinceStartup+2;
                down=0;
                while(camp.Phase==CampPhase.Fighting)
                {
                    foreach(var a in ActorContexts.Actors)
                        if (!a.Dead) using(a.Enter()) a.Player.InvincibleTime=3;
                    var boss=Boss.Instance;
                    if (Time.realtimeSinceStartup>limit) throw new TimeoutException("native victory");
                    if (boss && boss.InCombat && !boss.Invincible && !boss.InvincibleStage && boss.CurHP>0 && Time.timeScale>0 && Time.realtimeSinceStartup>hitAt)
                    {
                        // Let native attack sounds finish loading before this controlled hit ends the stage.
                        if (AudioMgr.m_EnemyAttackAudios.Any(source=>source && !source.clip)) { yield return null; continue; }
                        hitAt=Time.realtimeSinceStartup+2;
                        Plugin.Log.LogInfo($"S4 native hit fight={fight} stage={boss.CurrentStageIndex} hp={boss.CurHP}");
                        boss.Hit(boss.CurHP*3+100,0,999,false,type:DamageType.None);
                    }
                    yield return null;
                }
                Check(!ActorContexts.Actors[down-1].Dead && ActorContexts.Actors[down-1].Revival==null &&
                    Mathf.Approximately(ActorContexts.Actors[2-down].Player.CurHP,survivorHp),"immediate revive only downed owner");
                Growth("win"+fight);
            }
            if (Mode=="RewardCut")
            {
                if (room.Host)
                {
                    Check(pair.Store.Current!.Open!.Phase=="reward","D07 host durable victory before send");
                    Mark("victory-held");
                }
                else
                {
                    yield return Wait("host durable victory",()=>Seen("victory-held"),190);
                    Check(pair.Store.Current!.Open!.Phase=="battle" && camp.Phase==CampPhase.Fighting,"D07 guest still sees battle");
                }
                lastHistory=fight;
                yield return Views(room,"stale-reward");
                break;
            }
            yield return Wait("reward",()=>camp.Phase==CampPhase.Rewards && pair.Store.Current!.Open?.Phase=="reward",190);
            var win=pair.Store.Current!.Open!;
            lastHistory=fight;
            Check(win.Scores.All(p=>p.History.Length==fight) && win.Rewards!.All(o=>o.Choice==-2) &&
                pair.Store.Applied("win/"+win.Attempt),"winner row and both unchosen offers");
            if (fight==1)
                Check(win.Scores[pair.Owner(1)].History[0].First && !win.Scores[pair.Owner(2)].History[0].First &&
                    win.Rewards![pair.Owner(1)].Coins!=win.Rewards[pair.Owner(2)].Coins,"personal grade and native payout differ");
            yield return Views(room,"reward"+fight);
            if (fight==2)
            {
                if (Mode=="CampCut")
                {
                    run.Rewards.Local(-1);
                    yield return Wait("second return",()=>run.CampEntered && !CoopSession.Starting && !LoadingPanel.Instance.gameObject.activeInHierarchy && pair.Store.Current!.Open?.Phase=="camp");
                    yield return Views(room,"second-return");
                }
                break;
            }
            if ((room.Host?1:2)==itemOwner)
            {
                var offer=win.Rewards![pair.Owner(itemOwner)];
                Check(offer.Items.Length>0,"native optional items");
                selectedItem=offer.Items.FirstOrDefault(id=>id>=100);
                if (selectedItem==0) selectedItem=offer.Items[0];
                run.Rewards.Local(selectedItem); run.Rewards.Local(selectedItem);
                yield return HeroPostBattleTest.DrainChoices(room,run,sellExtras:true);
            }
            yield return Wait("first choice only",()=>pair.Store.Current!.Open!.Rewards![pair.Owner(itemOwner)].Choice>=0);
            selectedItem=pair.Store.Current!.Open!.Rewards![pair.Owner(itemOwner)].Choice;
            Check(pair.Store.Current!.Open!.Rewards![pair.Owner(3-itemOwner)].Choice==-2,"other choice stays open");
            yield return Views(room,"choice"+fight);
            if (room.Host)
            {
                var a=ActorContexts.Actors[1];
                using(a.Enter()) {a.Player.设置血量=true; a.Player.CurHP=2; a.Player.设置血量=false;}
                float rewardClock=Time.timeScale;
                yield return Wait("original deadline",()=>Time.realtimeSinceStartup>diedAt+15.2f);
                Check(a.Player.CurHP==2 && !a.Dead && a.Revival==null && Time.timeScale==rewardClock,"old timer preserved HP and clock");
                foreach (var owner in ActorContexts.Actors)
                    using(owner.Enter())
                    {
                        if (owner.Id==1)
                        {
                            owner.Player.CurLevel=1;
                            owner.Player.CurExp=15;
                        }
                        else
                        {
                            owner.Player.CurLevel=owner.Player.MaxLevel;
                            owner.Data.HeroExp=19; // Native max-level save with a non-zero remainder (R19).
                        }
                    }
                beforeCamp=run.Shared.HeroExp;
                Growth("before-return");
                Mark("exchange");
            }
            yield return Wait("exchange",()=>Seen("exchange"));
            if ((room.Host?1:2)!=itemOwner) { run.Rewards.Local(-1); run.Rewards.Local(-1); }
        }
        Mark(room.Host?"end-host":"end-guest"); yield return Wait("both settled",()=>Seen(room.Host?"end-guest":"end-host"));
        if (Mode=="TwoBattles")
        {
            if (room.Host) room.EndHero();
            yield return Wait("normal return",()=>CoopSession.Hero==null && pair.Store.Current?.Final!=null);
            Check(pair.Store.Current!.Final!.Reason=="abandon" && pair.Store.Current.Final.Basis.Scores.All(s=>s.History.Length==2),"ordinary win then abandon after two battles");
            if (room.Host) Plugin.Instance.LeaveRoom();
            yield return Wait("disconnect after normal return",()=>NetworkSession.Instance==null && !Plugin.Instance.LeavingRoom);
            Check(!Plugin.Instance.LeaveFailed && MainMenuPanel.Instance.gameObject.activeInHierarchy,"both menus usable after immediate disconnect");
        }
        else
        {
            if (!room.Host) Plugin.Instance.LeaveRoom();
            yield return Wait("disconnect return",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
            if (room.Host)
            {
                var final=pair.Store.Current!.Final!;
                Check(final.Reason=="abandon" && final.Basis.Scores.All(s=>s.History.Length==lastHistory) &&
                    final.Credits.SequenceEqual(final.Basis.Scores.Select(s=>s.Reward)),"disconnect uses each owner's committed score and coins");
                Plugin.Log.LogInfo($"S4 disconnect {Mode} credits={string.Join("/",final.Credits)} totals={string.Join("/",final.Basis.Scores.Select(s=>s.CoinTotal))}");
            }
            else Check(pair.Store.Current!.Pending!.Reason==(Mode=="RewardCut"?"failure":"abandon"),"peer retains last received basis");
            holdVictory=false;
            yield return Reconcile(room,runId,"abandon");
        }
        Plugin.Log.LogInfo("HERO CAMP PASS S4 "+Mode);
        Application.Quit();
    }
}
