using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using Rabi;
using UnityEngine;
using UnityEngine.UI;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroPlaytestTest
{
    internal static bool Enabled => HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP") is "Playtest" or "Interactions";
    private static readonly List<int> openings=new();
    private static string Evidence=>Path.GetDirectoryName(Application.consoleLogPath)!;
    private static readonly AccessTools.FieldRef<InteractableObject,Transform> outline=
        AccessTools.FieldRefAccess<InteractableObject,Transform>("m_Outline");
    private static readonly System.Reflection.MethodInfo nativeTarget=
        AccessTools.Method(typeof(IntermissionManager),"OnPlayerPositionChanged");

    [HarmonyPatch(typeof(ActionManager),nameof(ActionManager.TryExecuteAction))]
    private static class CampActions
    {
        private static void Prefix(int __0)
        {
            if(Enabled && CoopSession.Hero is {Level:-1} && __0 is 660101 or 184560001 or 660201)
            {
                openings.Add(__0);
                Plugin.Log.LogInfo($"PLAYTEST opening {__0}");
            }
        }
    }

    internal static void At(CoopActor actor,Vector3 position)
    {
        actor.Player.transform.position=position;
        using(actor.Enter()) Player.Rigidbody2D.position=position;
    }

    private sealed class RendererSample
    {
        public string Path="", Sprite="";
        public bool Visible;
        public float X,Y,Z;
    }
    private static RendererSample[] Renderers() => SceneEnvironment.CampRenderers.Select(r=>{
        var pos=r.transform.position;
        var sprite=(r as SpriteRenderer)?.sprite;
        return new RendererSample {Path=NodePath(r.transform),Visible=r.enabled && r.gameObject.activeInHierarchy,
            Sprite=sprite?sprite!.name:"",X=pos.x,Y=pos.y,Z=pos.z};
    }).ToArray();

    private static string NodePath(Transform node) => node.parent
        ? NodePath(node.parent)+"/"+node.name+"["+node.GetSiblingIndex()+"]"
        : node.name;

    private static IEnumerator CompareCamp(NetworkSession room,string visit,int wins)
    {
        string own=Path.Combine(Evidence,visit+"-renderers.json");
        string peer=Path.GetFullPath(Path.Combine(Evidence,"../host",visit+"-renderers.json"));
        Check(SceneEnvironment.CampRenderers.Length==80,"80 scene renderers "+visit);
        if(room.Host) File.WriteAllText(own,JsonConvert.SerializeObject(Renderers(),Formatting.Indented));
        else
        {
            yield return Wait("host renderer reference "+visit,()=>File.Exists(peer) && Seen(visit+"-reference"));
            var expected=JsonConvert.DeserializeObject<RendererSample[]>(File.ReadAllText(peer))!;
            string[] differences=Array.Empty<string>();
            yield return Wait("matching camp renderers "+visit,()=>{
                var actual=Renderers();
                differences=actual.Zip(expected,(a,b)=>a.Path==b.Path && a.Visible==b.Visible && a.Sprite==b.Sprite &&
                    Vector3.Distance(new Vector3(a.X,a.Y,a.Z),new Vector3(b.X,b.Y,b.Z))<.03f
                    ? "" : $"{b.Path} host={JsonConvert.SerializeObject(b)} guest={JsonConvert.SerializeObject(a)}").Where(s=>s.Length>0).ToArray();
                File.WriteAllText(own,JsonConvert.SerializeObject(actual,Formatting.Indented));
                File.WriteAllLines(Path.Combine(Evidence,visit+"-differences.txt"),differences);
                return differences.Length==0;
            },20);
            Check(differences.Length==0,"80 renderers visibility, sprite and position "+visit);
        }
        if(room.Host) Mark(visit+"-reference");
        var nodes=SceneEnvironment.CampNodes;
        var portraits=nodes.Select(n=>n.GetComponent<PCC>()).Where(p=>p).ToArray();
        var toggles=nodes.Select(n=>n.GetComponent<ShowHideTool>()).Where(s=>s).ToArray();
        Check(portraits.Length>0 && toggles.Length>0,"camp native portrait and decor components present "+visit);
        if(!room.Host)
            Check(portraits.All(p=>!p.enabled) && toggles.All(t=>!t.enabled),"camp decor scripts are inert on guest "+visit);
        if(wins>0)
        {
            var portrait=portraits.First(p=>p.renderer.enabled && p.renderer.gameObject.activeInHierarchy && p.renderer.sprite &&
                HoreModeSettings.Instance.PDatas.Any(painting=>painting.Sp==p.renderer.sprite)).renderer;
            if(room.Host)
            {
                foreach(var owner in ActorContexts.Actors)
                {
                    var position=owner.Player.transform.position;
                    position.x=portrait.bounds.center.x;
                    At(owner,position);
                }
                Mark("return-portrait-positions");
            }
            yield return Wait("native boss portrait in frame",()=>{
                var point=Camera.main.WorldToViewportPoint(portrait.bounds.center);
                return Seen("return-portrait-positions") && point.z>0 && point.x>.1f && point.x<.9f && point.y>.1f && point.y<.9f;
            });
            Check(portrait.isVisible,"visible native boss portrait sprite "+visit);
        }
        var inventory=nodes.Select(n=>new {
            Path=NodePath(n), LocalActive=n.gameObject.activeSelf, Visible=n.gameObject.activeInHierarchy,
            Scripts=n.GetComponents<MonoBehaviour>().Where(s=>s).Select(s=>new {
                Type=s.GetType().FullName,s.enabled,
                Callbacks=AccessTools.GetDeclaredMethods(s.GetType()).Where(m=>m.Name is "Awake" or "OnEnable" or "Start" or "Update" or "LateUpdate" or "FixedUpdate").Select(m=>m.Name),
                Condition=s is ShowHideTool t?t.Condition:""
            }),
            Text=n.GetComponents<TMPro.TMP_Text>().Select(t=>t.text).Concat(n.GetComponents<Text>().Select(t=>t.text)),
            Canvas=n.GetComponent<Canvas>()!=null,
            Mask=n.GetComponent<Mask>()!=null || n.GetComponent<RectMask2D>()!=null
        });
        File.WriteAllText(Path.Combine(Evidence,visit+"-nodes.json"),JsonConvert.SerializeObject(inventory,Formatting.Indented));
    }

    private static IEnumerator CheckHints(NetworkSession room,string step,int hostId,int guestId)
    {
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        var modal=DynamicPanel.Instance;
        var bag=UIMgr.Instance.OpenBagTip;
        var bagText=bag.GetComponent<InputTipTool>();
        string file=Path.Combine(Evidence,step+"-tips.txt");
        if(room.Host)
        {
            var first=manager._interactableObjectDict[hostId];
            var second=manager._interactableObjectDict[guestId];
            yield return Wait("native stations ready "+step,()=>first.InitFinish && second.InitFinish);
            Check(first.HaveLogicParams && second.HaveLogicParams,"native interaction logic "+step);
            At(ActorContexts.Actors[0],first.transform.position);
            At(ActorContexts.Actors[1],second.transform.position);
            using(ActorContexts.Actors[1].Enter())
                Check(!Player.InTheInteraction && !Player.IsPerformancing && Player.CurrentState.State!=State.Static,
                    "P2 released for native interaction "+step);
            foreach(var owner in ActorContexts.Actors)
                using(owner.Enter()) nativeTarget.Invoke(manager,null);
            Check(outline(second) && (hostId==4003 || outline(first)),"native outlines available "+step);
            File.WriteAllText(file,$"{first.GetInteractTipId()},{second.GetInteractTipId()},{(bool)outline(first)}");
            Mark(step+"-stations");
        }
        yield return Wait("stations "+step,()=>Seen(step+"-stations"));
        int target=room.Host?hostId:guestId;
        var tips=File.ReadAllText(Path.Combine(Evidence,"../host",step+"-tips.txt")).Split(',');
        int textId=int.Parse(tips[room.Host?0:1]);
        var expectedOutlines=!room.Host || bool.Parse(tips[2])?new[]{target}:Array.Empty<int>();
        bool HintsMatch(out string state)
        {
            bool visible=modal.NPCTip.activeInHierarchy && modal.NpcTipGo.activeInHierarchy && modal.NpcTip.transId==textId;
            state=$"tip={modal.NpcTip.transId} npc={modal.NPCTip.activeInHierarchy}/{modal.NpcTipGo.activeInHierarchy}";
            if(room.Host)
            {
                var yellow=manager._interactableObjectDict.Values.Where(n=>outline(n) && outline(n).gameObject.activeInHierarchy);
                var visibleIds=yellow.Select(HeroTrade.NpcId).ToArray();
                state+=$" target={manager._selectedObjId} outline=[{string.Join(",",visibleIds)}]";
                return visible && manager._selectedObjId==target && visibleIds.SequenceEqual(expectedOutlines);
            }
            var labels=InputMgr.IsKeyboard?bagText.KeyBoard:bagText.Gamepad;
            var outlines=room.World.VisibleCampOutlines;
            bool labelsVisible=labels.All(label=>label.activeInHierarchy) && labels.SelectMany(label=>label.GetComponentsInChildren<TransText>())
                .Any(text=>text.isActiveAndEnabled && text.text.Length>0 && text.color.a>0 &&
                    text.canvasRenderer.GetInheritedAlpha()>0 && !text.canvasRenderer.cull);
            var camp=CoopSession.Hero!.Camp;
            state+=$" target={camp.GuestOutline} outline=[{string.Join(",",outlines)}] bag={camp.GuestBagHint}/{bag.activeInHierarchy}/{labelsVisible}";
            return visible && outlines.SequenceEqual(expectedOutlines) && bag.activeInHierarchy && labelsVisible;
        }
        float deadline=Time.realtimeSinceStartup+20;
        string actual;
        do
        {
            yield return new WaitForEndOfFrame();
            if(HintsMatch(out actual)) break;
            if(Time.realtimeSinceStartup>=deadline)
                Check(false,$"{step} expected target={target} tip={textId}, got {actual}");
        } while(true);
        for(int frame=0;frame<45;frame++)
        {
            yield return new WaitForEndOfFrame();
            if(!HintsMatch(out actual)) Check(false,$"{step} prompt or outline flickered at frame {frame}: {actual}");
        }
        Check(true,$"45 frames {step} target={target} tip={textId}, text={modal.NpcTip.text}");
        if(!room.Host)
        {
            var label=bagText.KeyBoard[0].GetComponent<TransText>();
            float alpha=label.canvasRenderer.GetAlpha();
            Check(label.color==Color.white && alpha>.95f,$"opaque keyboard bag text {step}: color={label.color} renderer alpha={alpha}");
        }
        yield return HeroTwoBattlesTest.Views(room,step);
        if(!room.Host && step=="split-hints")
        {
            Check(InputMgr.IsKeyboard,"keyboard input for prompt screenshots");
            InputMgr.IsKeyboard=false;
            yield return Wait("guest gamepad bag text rendered",()=>!InputMgr.IsKeyboard && HintsMatch(out _) &&
                bagText.KeyBoard.All(label=>!label.activeInHierarchy),5);
            for(int frame=0;frame<45;frame++)
            {
                yield return new WaitForEndOfFrame();
                if(!HintsMatch(out var state)) Check(false,"gamepad bag text flickered "+state);
            }
            Check(true,"guest gamepad bag label replaces keyboard label");
            InputMgr.IsKeyboard=true;
            yield return Wait("guest keyboard bag text rendered",()=>InputMgr.IsKeyboard && HintsMatch(out _) &&
                bagText.Gamepad.All(label=>!label.activeInHierarchy),5);
            Check(true,"guest keyboard bag label restored after device switch");
            Mark("device-hints-checked");
        }
        if(room.Host && step=="split-hints")
            yield return Wait("guest finished checking hints before opening the shop tutorial",()=>Seen("device-hints-checked"));
    }

    internal static IEnumerator CloseTutorials(string step)
    {
        var modal=DynamicPanel.Instance;
        yield return Wait(step,()=>{
            foreach(var tc in modal.GetComponentsInChildren<TC>())
            {
                if(!tc.enabled) continue;
                if(tc.CloseBtn==null || tc.CloseBtn.gameObject.activeInHierarchy) tc.CloseInternal(1);
                else tc.PageDownOrUpInternal(1);
            }
            if(modal.ExistTeaching && modal.TeachingCloseDelay<=0) modal.CloseTeaching();
            return !modal.ExistTeaching && !modal.ExistTC;
        });
    }

    internal static IEnumerator WinBattle(HeroRun hero)
    {
        float next=0, end=Time.realtimeSinceStartup+100;
        while(hero.Camp.Phase==CampPhase.Fighting)
        {
            if(Time.realtimeSinceStartup>end) Check(false,"controlled battle timeout");
            foreach(var owner in ActorContexts.Actors)
                using(owner.Enter()) owner.Player.InvincibleTime=3;
            var boss=Boss.Instance;
            if(boss && boss.InCombat && !boss.Invincible && !boss.InvincibleStage && boss.CurHP>0 &&
                Time.timeScale>0 && Time.realtimeSinceStartup>next && !AudioMgr.m_EnemyAttackAudios.Any(a=>a && !a.clip))
            {
                next=Time.realtimeSinceStartup+2;
                boss.Hit(boss.CurHP*3+100,0,999,false,type:DamageType.None);
            }
            yield return null;
        }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        if(Wp6PresentationTest.Enabled) Plugin.Instance.StartCoroutine(Wp6PresentationTest.Record(room));
        if(HeroInteractionTest.Enabled) yield return HeroInteractionTest.Start();
        var pair=room.Pair!;
        var saves=BaseSingleTon<SaveManager>.Instance;
        var original=saves.CurSave1Data;
        var originalThree=saves.CurSave3Data;
        var originalFour=saves.CurSave4Data;
        var modal=DynamicPanel.Instance;
        int actor=room.Host?1:2;
        int wallet=0, strength=0;
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        Check(pair.Store.Current==null,"fresh isolated pair");

        for(int attempt=1;attempt<=2;attempt++)
        {
            if(room.Host)
            {
                yield return Wait("same connection can begin "+attempt,()=>room.CanBeginHero);
                room.BeginHero();
            }
            yield return Wait("actors",()=>CoopSession.Hero is {CampEntered:true} run && !CoopSession.Starting &&
                !LoadingPanel.Instance.gameObject.activeInHierarchy && (room.Host
                    ? room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready &&
                        openings.Contains(attempt==1?660101:184560001) && !HeroModePerformance.Performance &&
                        !Player.IsPerformancing && Player.CurrentState.State==State.Normal && modal.ShowNPCTip && !modal.ExistTC
                    : !run.FixedView.CampCameraLocked && room.World.VisibleCampNpc && SceneEnvironment.Synchronized));
            var hero=CoopSession.Hero!;
            var data=hero.Personal(actor);
            string camp=attempt==1?"first-camp":"same-pair";
            if(room.Host)
            {
                Check(openings.Count(id=>id==660101)==1 && openings.Contains(attempt==1?660101:184560001),"native entrance "+camp);
                Check(hero.CampProgress().Performances.ContainsKey("勇者模式演出AA"),"660101 completion flag "+camp);
            }
            if(attempt==1)
            {
                yield return CompareCamp(room,camp,0);
                yield return HeroTwoBattlesTest.Views(room,camp);
            }
            else
            {
                Check(data.局外商店教学 && data.最终结算教学 && data.CoinOut==wallet && data.StrengthValue==strength,
                    "reentered with both personal tutorials and purchased growth");
            }

            if(attempt==1)
            {
                if(HeroInteractionTest.Enabled) yield return HeroInteractionTest.Camp(room,hero);
                yield return CheckHints(room,"split-hints",4003,3000);
                if(room.Host)
                {
                    At(ActorContexts.Actors[0],manager._interactableObjectDict[3000].transform.position);
                    hero.Trade.Request(TradeOp.Open);
                    yield return Wait("host outer teaching",()=>modal.ExistTeaching && data.局外商店教学);
                    yield return CloseTutorials("host outer teaching dismissed");
                    int oldStrength=data.StrengthValue;
                    ShopOut.Instance.LevelUp(0);
                    yield return Wait("host upgrade persisted",()=>data.StrengthValue>oldStrength && pair.Ready);
                    ShopOut.Instance.Hide();
                    yield return Wait("host shop fully closed",()=>hero.Trade.LocalPage==TradePage.None && !ShopOut.Instance.gameObject.activeInHierarchy);
                    Mark("guest-merchant");
                }
                else
                {
                    yield return Wait("guest at merchant",()=>Seen("guest-merchant") && hero.Camp.GuestOutline==3000);
                    hero.Trade.Request(TradeOp.Open);
                    yield return Wait("guest sees original outer teaching",()=>modal.ExistTeaching && data.局外商店教学);
                    Mark("guest-shop-with-tutorial");
                }
                if(room.Host)
                {
                    yield return Wait("guest outer shop ready for host exit",()=>Seen("guest-shop-with-tutorial") && hero.Personal(2).局外商店教学);
                    yield return Wait("pause opens from native camp",()=>Player.CanOpenPause && Player.Instance.CanOpenPauseTime<0 &&
                        Player.Instance.CanOpenPausePanel() && Player.CurrentState.State==State.Normal &&
                        modal.CantOpenOther<=0 && !modal.ExistFrame && HoreModeSettings.Instance.Delay<=0);
                    PausePanel.Instance.Show();
                    yield return Wait("host pause can exit",()=>PausePanel.Instance.gameObject.activeInHierarchy &&
                        CoopHostPauseDelayShow.ContinueOperable(PausePanel.Instance));
                    PausePanel.Instance.Page1Btns[3].OnClick();
                }
            }
            else
            {
                if(room.Host)
                {
                    foreach(var owner in ActorContexts.Actors) At(owner,manager._interactableObjectDict[3000].transform.position);
                    Mark("shop-second");
                }
                yield return Wait("second run merchant ready",()=>Seen("shop-second"));
                hero.Trade.Request(TradeOp.Open);
                yield return Wait("outer shop reopens",()=>ShopOut.Instance.gameObject.activeInHierarchy && !ShopOut.Instance.CantOprate);
                Check(!modal.ExistTeaching && !modal.ExistTC,"outer shop teaching not repeated");
                ShopOut.Instance.Hide();
                yield return Wait("second shop closed",()=>hero.Trade.LocalPage==TradePage.None && !ShopOut.Instance.gameObject.activeInHierarchy);
                Mark("second-shop-closed-"+actor);
                if(room.Host)
                {
                    yield return Wait("guest second shop closed",()=>Seen("second-shop-closed-2"));
                    foreach(var owner in ActorContexts.Actors) At(owner,manager._interactableObjectDict[4003].transform.position);
                    Mark("both at elevator");
                }
                yield return Wait("second run elevator",()=>Seen("both at elevator"));
                if(HeroInteractionTest.Enabled) yield return HeroInteractionTest.Elevator(room,hero);
                hero.Camp.Local(CampAction.Wait);
                yield return Wait("select",()=>hero.Camp.Selecting && (!room.Host ||
                    LevelSelected.Instance.gameObject.activeInHierarchy && !LevelSelected.Instance.CantOprate &&
                    !modal.ExistTC && !modal.ExistTeaching && LevelSelected.Instance.GetComponent<CanvasGroup>().alpha>.95f));
                if(HeroInteractionTest.Enabled)
                {
                    Check(!hero.Camp.CancelTipVisible,"elevator tip hidden on both-ready selection");
                    yield return HeroInteractionTest.MarkersHidden("room selection");
                }
                if(room.Host) LevelSelected.Instance.Depart();
                yield return Wait("first battle playable",()=>hero.Camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0);
                if(HeroInteractionTest.Enabled) yield return HeroInteractionTest.Battle(room,hero);
                if(room.Host) yield return WinBattle(hero);
                yield return Wait("first victory committed",()=>pair.Store.Current!.Open?.Phase=="reward");
                Check(pair.Store.Current!.Open!.Scores.All(s=>s.History.Length==1),"first native battle victory recorded for both");
                yield return Wait("reward summary can close",()=>JieSuan_Temp.Instance.gameObject.activeInHierarchy && !JieSuan_Temp.Instance.CantOprate);
                JieSuan_Temp.Instance.Close(1);
                if(pair.Store.Current.Open.Rewards![pair.Owner(actor)].Items.Length>0)
                {
                    yield return Wait("native reward options",()=>AwardPanel1.Instance.gameObject.activeInHierarchy && !AwardPanel1.Instance.CantOprate);
                    yield return CloseTutorials("native reward teaching dismissed");
                    if(HeroInteractionTest.Enabled) yield return HeroInteractionTest.Rewards(room,hero);
                    else
                    {
                        AwardPanel1.Instance.Sell();
                        yield return HeroPostBattleTest.DrainChoices(room,hero,sellExtras:true);
                    }
                }
                yield return Wait("actors",()=>hero.CampEntered && hero.Level==-1 && !CoopSession.Starting &&
                    !LoadingPanel.Instance.gameObject.activeInHierarchy && (room.Host
                        ? room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready &&
                            openings.Contains(660201) && !HeroModePerformance.Performance && !Player.IsPerformancing &&
                            Player.CurrentState.State==State.Normal && !modal.ExistTC
                        : !hero.FixedView.CampCameraLocked && room.World.VisibleCampNpc && SceneEnvironment.Synchronized));
                yield return CompareCamp(room,"return-camp",1);
                yield return HeroTwoBattlesTest.Views(room,"return-camp");
                yield return CheckHints(room,"return-hints",3000,3010);
                if(HeroInteractionTest.Enabled)
                {
                    yield return HeroInteractionTest.Shop(room,hero);
                    yield return HeroInteractionTest.Services(room,hero);
                    yield return HeroInteractionTest.MoreRewards(room,hero);
                }
                if(room.Host)
                {
                    var merchant=manager._interactableObjectDict.Values.First(n=>HeroTrade.Merchant(HeroTrade.NpcId(n)));
                    At(ActorContexts.Actors[0],merchant.transform.position);
                    hero.Trade.Request(TradeOp.Open);
                    if(HeroInteractionTest.Enabled)
                    {
                        yield return Wait("host shop open before terminal",()=>hero.Trade.LocalPage==TradePage.Inner && !ShopInner.Instance.CantOprate);
                        ShopInner.Instance.OpenMerge();
                        yield return Wait("host fusion open before terminal",()=>hero.Trade.LocalPage==TradePage.Merge &&
                            SpellCardMerge.Instance.gameObject.activeInHierarchy);
                    }
                    else
                        yield return Wait("host native return shop teaching",()=>ShopInner.Instance.gameObject.activeInHierarchy &&
                            modal.ExistTeaching && data.局内商店教学);
                    Mark("host-shop-with-teaching");
                }
                else
                {
                    yield return Wait("guest may settle with host shop open",()=>Seen("host-shop-with-teaching"));
                    PausePanel.Instance.立即结算();
                    yield return Wait("guest original settlement confirmation",()=>modal.ComfrimYesBtn.isActiveAndEnabled);
                    modal.ComfrimYesBtn.onClick.Invoke();
                }
            }

            yield return Wait("both terminal views opened "+attempt,()=>JieSuan_Final.Instance.gameObject.activeInHierarchy &&
                !JieSuan_Final.Instance.CantOprate && Time.timeScale==0);
            if(HeroInteractionTest.Enabled) yield return HeroInteractionTest.MarkersHidden("settlement");
            Check(!ShopOut.Instance.gameObject.activeInHierarchy && !ShopInner.Instance.gameObject.activeInHierarchy &&
                !EquipPanel.Instance.gameObject.activeInHierarchy && !SpellCardMerge.Instance.gameObject.activeInHierarchy &&
                !modal.ExistTeaching && !modal.ExistFrame &&
                !modal.Alert.activeInHierarchy && !modal.Comfirm.activeInHierarchy && !modal.TipFrameGo.activeInHierarchy &&
                !modal.NPCTip.activeInHierarchy && !UIMgr.Instance.OpenBagTip.activeInHierarchy,"terminal clears trading and hint overlays "+attempt);
            yield return CloseTutorials("settlement tutorial closed "+attempt);
            Check(Time.timeScale==0 && data.最终结算教学,"settlement operable on frozen clock "+attempt);
            yield return HeroTwoBattlesTest.Views(room,"settlement-"+attempt);
            JieSuan_Final.Instance.Close(1);
            yield return Wait("back at same room main menu "+attempt,()=>CoopSession.Hero==null && !CoopSession.Starting &&
                MainMenuPanel.Instance.gameObject.activeInHierarchy && room.Connected && pair.Ready);
            var saved=pair.Store.Current!.Players[pair.Owner(actor)];
            Check((saved.Teaching&(HeroTeaching.OuterShop|HeroTeaching.Settlement))==(HeroTeaching.OuterShop|HeroTeaching.Settlement) &&
                saves.CurSave1Data==original && saves.CurSave3Data==originalThree && saves.CurSave4Data==originalFour &&
                Time.timeScale==1 && !modal.NpcTipGo.activeInHierarchy && !UIMgr.Instance.OpenBagTip.activeInHierarchy,
                "pair and original solo save after terminal "+attempt);
            wallet=saved.Coins;
            strength=saved.Strength;
            Mark("returned-"+actor+"-"+attempt);
            yield return Wait("both main menus "+attempt,()=>Seen("returned-"+(3-actor)+"-"+attempt));
        }
        string scenario=HeroInteractionTest.Enabled?"Interactions":"Playtest";
        Plugin.Log.LogInfo($"HERO CAMP PASS {scenario} pid={System.Diagnostics.Process.GetCurrentProcess().Id} head={pair.Store.Head}");
        Application.Quit();
    }
}
