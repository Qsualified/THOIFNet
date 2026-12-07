using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroPostBattleTest
{
    internal static bool Enabled => HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_POST_BATTLE") == "1";
    private static readonly string? waitingEvidence=Environment.GetEnvironmentVariable("THOIFNET_REWARD_WAIT_EVIDENCE");
    internal static bool WaitingEnabled => HeroCampTest.Enabled && waitingEvidence!=null;
    private static Text? WaitingPrompt => GameObject.Find("HeroRewardWaitingPrompt")?.GetComponent<Text>();
    private static bool lastToChoose;

    [HarmonyPatch(typeof(HeroBattleRewards),nameof(HeroBattleRewards.PresentWaitingPrompt))]
    private static class WaitingFrame
    {
        private static void Postfix(HeroRun run)
        {
            if(!WaitingEnabled || !WaitingPrompt) return;
            var modal=DynamicPanel.Instance;
            if(run.Camp.Phase!=CampPhase.Rewards || lastToChoose || modal.ExistFrame || modal.ExistTC || modal.ExistTeaching ||
                JieSuan_Temp.Instance.gameObject.activeInHierarchy || AwardPanel1.Instance.gameObject.activeInHierarchy ||
                LoadingPanel.Instance.gameObject.activeInHierarchy ||
                modal.TipFrameGo.activeInHierarchy && modal.TipFrameGo.transform.localScale.x>0f)
                throw new InvalidOperationException("Reward waiting prompt overlapped a native page or flashed on the last chooser");
        }
    }

    internal static void PrepareWaiting(int fight)
    {
        foreach(var actor in ActorContexts.Actors)
        {
            var data=actor.Data;
            data.战后奖励开关=1;
            data.万宝槌=0;
            data.战后诅咒剩余次数=0;
            data.战后等级换代币比例=fight==1 && actor.Id==1?1:0;
            if(data.战后等级换代币比例>0) data.HeroLevel=1;
        }
    }

    internal static IEnumerator VerifyWaiting(NetworkSession room,HeroRun run,int fight)
    {
        bool first=room.Host==(fight!=2);
        lastToChoose=!first;
        var summary=JieSuan_Temp.Instance;
        var award=AwardPanel1.Instance;
        var modal=DynamicPanel.Instance;
        var role=room.Host?"host":"guest";
        Check(!WaitingPrompt && Offer(room).Items.Length>0,"no wait on native summary; both have items");
        summary.Close(1);
        yield return Wait("native waiting-test item panel ready",()=>
        {
            foreach(var tc in UnityEngine.Object.FindObjectsByType<TC>(FindObjectsSortMode.None))
                if(tc.CloseBtn==null || tc.CloseBtn.gameObject.activeInHierarchy) tc.CloseInternal(1);
                else tc.PageDownOrUpInternal(1);
            return award.gameObject.activeInHierarchy && !award.CantOprate && PersonalBonusChoice.ArtReady(award) &&
                !modal.ExistFrame && !modal.ExistTC && !modal.ExistTeaching;
        });
        Mark("reward-picking-"+fight+"-"+room.Host);
        yield return Wait("both choosing",()=>Seen("reward-picking-"+fight+"-"+!room.Host));
        Text? prompt=null;
        if(first)
        {
            award.Sell();
            if(fight==1)
            {
                yield return Wait("native level conversion notice",()=>modal.ExistFrame && modal.TipFrameGo.activeInHierarchy &&
                    modal.TipFrameText.transId==110510 && modal.TipFrameCloseCD<0);
                Check(!WaitingPrompt,"no wait during native reward notice");
                AccessTools.Method(typeof(DynamicPanel),"CloseTipFrame").Invoke(modal,null);
            }
            yield return Wait("reward waiting prompt",()=>WaitingPrompt);
            prompt=WaitingPrompt!;
            Mark("reward-waiting-"+fight);
        }
        else yield return Wait("other client is now waiting",()=>Seen("reward-waiting-"+fight));

        string shot=role+(first?"-waiting":"-picking")+(fight==3?"-before-leave":"");
        foreach(int width in fight==3?new[]{1920}:new[]{1920,2560,3840})
        {
            int height=width*9/16;
            Screen.SetResolution(width,height,FullScreenMode.Windowed);
            float deadline=Time.realtimeSinceStartup+8f;
            while((Screen.width!=width || Screen.height!=height) && Time.realtimeSinceStartup<deadline) yield return null;
            if(Screen.width!=width || Screen.height!=height)
            {
                Check(width==3840,"at least 1080p and 1440p supported by the test display");
                Plugin.Log.LogWarning($"REWARD WAIT {role} requested {width}x{height} windowed, got {Screen.width}x{Screen.height}");
                continue;
            }
            yield return new WaitForEndOfFrame();
            if(first) CheckWaitingPrompt(prompt!);
            else Check(!WaitingPrompt && award.gameObject.activeInHierarchy && Offer(room).Choice==-2,"other client remains on the native choice page");
            CaptureWaitingFrame(shot+(width==1920?"":$"-{height}p"));
            if(first && fight==1 && width==1920)
            {
                var window=AccessTools.FieldRefAccess<Plugin,Rect>("window");
                var saved=window(Plugin.Instance);
                window(Plugin.Instance)=new Rect(width/2f-220,height/2f-80,saved.width,saved.height);
                Plugin.Instance.ShowPanel();
                yield return null;
                yield return new WaitForEndOfFrame();
                CaptureWaitingFrame("host-waiting-f8");
                Plugin.Instance.HidePanel();
                window(Plugin.Instance)=saved;

                HeroConfirmation.Show(110401,_=>{});
                yield return Wait("native confirmation above waiting layer",()=>modal.ExistFrame && modal.Comfirm.activeInHierarchy &&
                    modal.Comfirm.transform.localScale.x>=.99f);
                Check(!WaitingPrompt,"no wait while HeroConfirmation is open");
                modal.ComfrimYesBtn.onClick.Invoke();
                yield return Wait("wait restored after confirmation",()=>WaitingPrompt);
                Check(WaitingPrompt==prompt,"the same waiting label is reused after the modal");
            }
        }
        Mark("reward-shot-"+fight+"-"+room.Host);
        yield return Wait("both waiting-state screenshots",()=>Seen("reward-shot-"+fight+"-"+!room.Host));

        if(fight==3)
        {
            // Close the local room through the transport so the waiting peer exercises PeerDisconnectedEvent.
            if(!first) Plugin.Instance.LeaveRoom(notify:false);
            yield return Wait("leave and peer disconnect cleanup",()=>NetworkSession.Instance==null && CoopSession.Hero==null &&
                !Plugin.Instance.LeavingRoom);
            Check(!Plugin.Instance.LeaveFailed && !WaitingPrompt && !prompt,"reward waiting prompt destroyed after leave/disconnect");
            Plugin.Log.LogInfo("HERO CAMP PASS RewardWait "+role+" (leave/disconnect cleared)");
            Application.Quit();
            yield break;
        }
        if(!first) award.Sell();
        yield return Wait("reward return to camp",()=>run.CampEntered && run.Camp.Phase==CampPhase.Free && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy);
        Check(!WaitingPrompt && !prompt,"reward waiting prompt destroyed on camp return");
        var sceneMask=UIMgr.Instance.SceneMask;
        yield return Wait("native return-to-camp fade cleared",()=>!sceneMask.isActiveAndEnabled || sceneMask.color.a<=.01f);
        yield return new WaitForEndOfFrame();
        CaptureWaitingFrame("camp-cleared-"+fight+"-"+role);
        Plugin.Log.LogInfo($"REWARD WAIT pass fight={fight} role={role} first={first} campCleared=true");
        lastToChoose=false;
    }

    private static void CheckWaitingPrompt(Text prompt)
    {
        var ui=UIMgr.Instance;
        var modal=DynamicPanel.Instance;
        var font=modal.NpcTip.font;
        const string text="等待另一名玩家选择道具…";
        var canvas=prompt.canvas;
        var scaler=canvas.GetComponent<CanvasScaler>();
        Check(prompt.gameObject.activeInHierarchy && prompt.font==font && !prompt.raycastTarget &&
            prompt.text==(font.HasCharacter('…')?text:"等待另一名玩家选择道具...") && prompt.text.All(font.HasCharacter),
            "native waiting font, exact text and no raycast");
        var vertices=new Vector3[4];
        prompt.rectTransform.GetWorldCorners(vertices);
        var camera=canvas.renderMode==RenderMode.ScreenSpaceOverlay?null:canvas.worldCamera;
        var lower=RectTransformUtility.WorldToScreenPoint(camera,vertices[0]);
        var upper=RectTransformUtility.WorldToScreenPoint(camera,vertices[2]);
        Check(lower.x>=0 && lower.y>=0 && upper.x<=Screen.width && upper.y<=Screen.height &&
            Mathf.Abs((lower.x+upper.x)-Screen.width)<=2f && Mathf.Abs((lower.y+upper.y)-Screen.height)<=2f,
            "reward prompt centered within screen bounds");
        Check(canvas==ui.GetComponent<Canvas>() && scaler.enabled && prompt.depth>=0,"prompt uses active native CanvasScaler");
        foreach(var backdrop in new[]{ui.DefeatMask,ui.SceneMask})
            if(backdrop.isActiveAndEnabled)
                Check(prompt.depth>backdrop.depth,"reward prompt draws above "+backdrop.name);
        var pages=new[]{modal.transform,AwardPanel1.Instance.transform,JieSuan_Temp.Instance.transform,LoadingPanel.Instance.transform};
        foreach(var page in pages)
            Check(prompt.transform.GetSiblingIndex()<Parents(page).Single(parent=>parent.parent==ui.transform).GetSiblingIndex(),
                "reward prompt draws below "+page.name);
        foreach(var node in new[]{ui.transform,ui.DefeatMask.transform,ui.SceneMask.transform,prompt.transform}.Concat(pages))
        {
            var order=string.Join("/",Parents(node).Select(parent=>$"{parent.name}[{parent.GetSiblingIndex()}]"));
            var canvases=string.Join(" / ",node.GetComponentsInParent<Canvas>(true).Select(c=>$"{c.name}:{c.renderMode}:{c.sortingOrder}:{c.overrideSorting}"));
            var graphic=node.GetComponent<Graphic>();
            Plugin.Log.LogInfo($"REWARD WAIT UI {order} active={node.gameObject.activeInHierarchy} canvas={canvases} " +
                $"depth={graphic?.depth} alpha={graphic?.color.a}");
        }
        Plugin.Log.LogInfo($"REWARD WAIT render {Screen.width}x{Screen.height} text='{prompt.text}' font='{font.name}' " +
            $"bounds={lower}..{upper} scaler={scaler.uiScaleMode}:{scaler.referenceResolution} scale={canvas.scaleFactor}");
    }

    private static System.Collections.Generic.IEnumerable<Transform> Parents(Transform node)
    {
        for(var parent=node;parent;parent=parent.parent) yield return parent;
    }

    private static void CaptureWaitingFrame(string name)
    {
        var frame=ScreenCapture.CaptureScreenshotAsTexture();
        try
        {
            Directory.CreateDirectory(waitingEvidence!);
            var path=Path.Combine(waitingEvidence!,name+".png");
            File.WriteAllBytes(path,frame.EncodeToPNG());
            Check(frame.width==Screen.width && frame.height==Screen.height,"captured native game frame "+name);
            Plugin.Log.LogInfo($"REWARD WAIT screenshot {name} {frame.width}x{frame.height} {Screen.fullScreenMode}");
        }
        finally {UnityEngine.Object.Destroy(frame);}
    }

    private static int[] candidates=Array.Empty<int>();
    private static (Prop Card,int Uses)[] fourthBattleCards=Array.Empty<(Prop,int)>();
    private static readonly int[][] notices={new[]{30012,56353025,30013,110510},new[]{30014,30015},new[]{30016,30002},new[]{30017,30011}};
    private static BattleReward Offer(NetworkSession room) => room.Pair!.Store.Current!.Open!.Rewards![room.Pair.Store.Index(room.Pair.Local)];

    [HarmonyPatch(typeof(AwardPanel1),nameof(AwardPanel1.GetItems),new[]{typeof(System.Collections.Generic.List<int>)})]
    private static class FirstCandidates
    {
        private static bool Prefix(ref System.Collections.Generic.List<RowCfgShopItem> __result)
        {
            if(!Enabled || ActorContexts.Current is not CoopActor actor || CoopSession.Hero?.Camp.Phase!=CampPhase.Fighting) return true;
            var items=(actor.Id,actor.Data.Out.Count) switch {(2,1)=>candidates,(1,3)=>new[]{450},_=>null};
            if(items==null) return true;
            var cfg=BaseSingleTon<ConfigManager>.Instance;
            __result=items.Select(id=>cfg.cfgShopItem[id]).ToList();
            return false;
        }
    }

    [HarmonyPatch(typeof(HoreModeSettings),nameof(HoreModeSettings.GetWBCAward))]
    private static class Hammer
    {
        private static void Prefix(out System.Collections.Generic.List<HoreModeSettings.万宝槌奖池>? __state)
        {
            __state=null;
            if(!Enabled || ActorContexts.Current is not CoopActor actor || CoopSession.Hero?.Camp.Phase!=CampPhase.Fighting) return;
            int fight=actor.Data.Out.Count;
            var types=new[]{2,3,4,5,6,7,8,1};
            var settings=HoreModeSettings.Instance;
            __state=settings.WBCDatas;
            int type=types[2*(fight-1)+actor.Id-1];
            settings.WBCDatas=__state.Where(w=>(int)w.Type==type).ToList();
            Check(settings.WBCDatas.Count>0,"native hammer pool contains result "+type);
            Plugin.Log.LogInfo($"POST BATTLE P{actor.Id} fight={fight} native hammer variant={type}, counts={string.Join(",",settings.WBCDatas.Select(w=>w.Count))}");
        }
        private static void Postfix(System.Collections.Generic.List<HoreModeSettings.万宝槌奖池>? __state,HoreModeSettings.万宝槌奖池 __result)
        {
            if(__state==null) return;
            HoreModeSettings.Instance.WBCDatas=__state;
            Plugin.Log.LogInfo($"POST BATTLE P{ActorContexts.Current!.Id} native draw={(int)__result.Type}:{__result.Count}");
        }
    }

    internal static void BeforeVictory(int fight)
    {
        var cfg=BaseSingleTon<ConfigManager>.Instance;
        foreach(var actor in ActorContexts.Actors)
        using(actor.Enter())
        {
            var d=actor.Data;
            d.万宝槌=1;
            d.战后诅咒剩余次数=0;
            d.战后等级换代币比例=0;
            d.全都要次数=0;d.NotAll=false;
            if(fight==1)
            {
                d.CurEquipSpellCards[0]=Player.AddItem(23,autoEquip:false);
                d.CurEquipSpellCards[1]=new Prop(-1,0);
                d.Q=23;
                d.QP.Times=d.QP.Times1=5;
                if(actor.Id==1) actor.Player.CurHP=1;
                else
                {
                    d.全都要次数=1;
                    d.战后等级换代币比例=3;
                    actor.Player.CurLevel=actor.Player.MaxLevel;
                    var weapon=cfg.cfgShopItem.AllConfigs.First(i=>i.type==1 && i.id!=0 && i.id!=d.CurEquipSpellCards[2].ID);
                    var prop=cfg.cfgShopItem.AllConfigs.First(i=>i.type==2 && cfg.cfgProps[i.id].getEffect?.Contains("随机获得道具")==true);
                    candidates=new[]{15,weapon.id,prop.id};
                    Plugin.Log.LogInfo($"POST BATTLE first candidates={string.Join(",",candidates)} native get-effect={cfg.cfgProps[prop.id].getEffect}");
                    var normal=actor.Player.PlayerNormal;
                    normal.FukaCdQ=-1;
                    SpellChange.Instance.QTimes=5;
                    actor.Player.FreeSpellCardTimes=1;
                    Check(normal.SkillReady(0),"dream diary cast ready");
                    AccessTools.Method(typeof(PlayerNormal),"ReleaseSkill").Invoke(normal,new object[]{0});
                    Check(actor.UsedDreamDiary && d.QP.Times1>0,"native dream diary cast sets owner marker with uses left");
                }
            }
            if(fight==2)
            {
                d.Zuzhou.Add(Player.AddItem(320,autoEquip:false,maxTimes:5));
                if(actor.Id==2) d.战后奖励开关=0;
            }
            if(fight==3) d.战后奖励开关=1;
            if(fight==4 && actor.Id==1)
            {
                d.随机三张符卡次数加1=1;
                foreach(int id in new[]{15,18,21}) Player.AddItem(id,autoEquip:false);
                fourthBattleCards=d.CurKnapsack.Where(p=>p.ID<30).Select(p=>(p,p.Times)).ToArray();
            }
        }
    }

    internal static IEnumerator DrainChoices(NetworkSession room,HeroRun run,bool sellExtras=false)
    {
        var modal=DynamicPanel.Instance;
        while(run.Camp.Phase==CampPhase.Rewards)
        {
            yield return Wait("next reward action",()=>run.Camp.Phase!=CampPhase.Rewards || Offer(room).Choice!=-2);
            if(run.Camp.Phase!=CampPhase.Rewards) yield break;
            var offer=Offer(room);
            if(offer.EquipPrompt!=0)
            {
                yield return Wait("personal native equip prompt",()=>modal.Comfirm.activeInHierarchy && modal.ComfirmTip.transId==offer.EquipPrompt &&
                    modal.Comfirm.transform.localScale.x>=.99f);
                if(Enabled) yield return Shot("post-equip-"+offer.Step);
                modal.ComfrimYesBtn.onClick.Invoke();
            }
            else if(sellExtras && offer.ExtraItem>=0)
            {
                var award=AwardPanel1.Instance;
                yield return Wait("personal extra award",()=>award.gameObject.activeInHierarchy && !award.CantOprate &&
                    !modal.ExistTC && PersonalBonusChoice.ArtReady(award));
                award.Sell();
            }
            else yield break;
            yield return Wait("personal reward acknowledgement",()=>run.Camp.Phase!=CampPhase.Rewards || Offer(room).Step>offer.Step);
        }
    }

    internal static IEnumerator Verify(NetworkSession room,HeroRun run,int fight,BattleReward initial,int retriesBefore)
    {
        var pair=room.Pair!;
        var d=run.Personal(room.Host?1:2);
        var modal=DynamicPanel.Instance;
        bool sellingMain=room.Host?fight!=3:fight!=1;
        int expectedWallet=initial.Wallet+(sellingMain?(int)(initial.Exchange*d.局内代币获取倍率):0);
        int[] expected=fight==1 ? (room.Host?notices[0].Take(1):notices[0].Skip(1)).ToArray() : new[]{notices[fight-1][room.Host?0:1]};
        yield return DrainChoices(room,run);
        if(!room.Host && fight==1)
        {
            Check(Offer(room).Step==3 && d.QP.ID==initial.Items[0] && d.CurEquipSpellCards[2].ID==initial.Items[1] &&
                d.CurKnapsack.All(p=>p.ID!=23),"only the used guest dream diary was removed and both replacements equipped in order");
            var panel=AwardPanel1.Instance;
            yield return Wait("native bonus prize",()=>Offer(room).ExtraItem>=0 && panel.gameObject.activeInHierarchy &&
                !panel.CantOprate && PersonalBonusChoice.ArtReady(panel));
            int bonus=Offer(room).ExtraItem;
            int previous=d.CurKnapsack.Count(p=>p.ID==bonus);
            Check(panel.ItemParent.GetChild(0).name==bonus.ToString() && !panel.AllButtom.activeInHierarchy,"one native extra award");
            yield return Shot("post-bonus");
            int step=Offer(room).Step;
            panel.Take(0);
            yield return Wait("bonus action received",()=>Offer(room).Step>step);
            yield return DrainChoices(room,run);
            yield return Wait("bonus commit",()=>Offer(room).Finished && d.CurKnapsack.Count(p=>p.ID==bonus)==previous+1);
            Check(pair.Store.Current!.Players[pair.Store.Index(pair.Local)].Unlocked.Contains(bonus),"guest bonus unlock committed");
        }
        if(room.Host && fight==3)
        {
            var panel=AwardPanel1.Instance;
            yield return Wait("native medicine prize",()=>Offer(room).ExtraItem>=0 && panel.gameObject.activeInHierarchy &&
                !panel.CantOprate && PersonalBonusChoice.ArtReady(panel));
            int medicine=Offer(room).ExtraItem;
            int previous=d.CurKnapsack.Count(p=>p.ID==medicine);
            expectedWallet+=(int)(Offer(room).ExtraExchange*d.局内代币获取倍率);
            Check(medicine is 429 or 430 or 442 or 449 && d.CurKnapsack.Any(p=>p.ID==450),"native medicine draw follows rabbit medicine chest");
            yield return Shot("post-medicine");
            panel.Sell();
            yield return Wait("medicine exchange committed",()=>Offer(room).Finished);
            Check(d.CurKnapsack.Count(p=>p.ID==medicine)==previous,"exchanged medicine stayed out of the bag");
        }
        yield return Wait("personal committed result",()=>Offer(room).Finished && pair.Ready);
        var result=Offer(room);
        Check(result.Notices.Select(n=>n.Text).SequenceEqual(expected),"native notice order claim "+fight);
        if(fight==1 && !room.Host)
        {
            var conversion=result.Notices.Last();
            Check(conversion.Value>0 && conversion.Extra==conversion.Value*3 && d.HeroLevel==0,"max-level conversion, after hammer cap");
            expectedWallet+=conversion.Extra;
        }
        if(fight==4 && !room.Host)
        {
            int added=result.Wallet-expectedWallet;
            Check(HoreModeSettings.Instance.WBCDatas.Any(w=>w.Type==HoreModeSettings.万宝槌奖励类型.局内代币 && w.Count==added),"guest wallet contains the native hammer payout");
            expectedWallet+=added;
        }
        yield return Wait("reward inventory synchronized",()=>d.CoinInner==result.Wallet);
        Check(result.Wallet==expectedWallet,"reward wallet "+fight);
        if(fight==1 && room.Host) Check(d.CurKnapsack.Any(p=>p.ID==23) && d.HeroHp>1 && d.CurKnapsack.All(p=>p.ID!=candidates[2]),"unused diary, personal heal, no guest bonus on P1");
        if(fight==2) Check(room.Host?d.RefreshTime>0 && d.Zuzhou.Count>0:d.Zuzhou.Count==0 && d.CurKnapsack.All(p=>p.ID!=320),"refresh and purge stay personal");
        if(fight==3 && !room.Host) Check(d.Zuzhou.Any(p=>p.ID==result.Notices[0].Value),"guest random hammer curse enters bag");
        if(fight==3) yield return Wait("shared retry increment",()=>run.Personal(2).重开次数==run.Shared.重开次数 &&
            HoreModeSettings.Instance.WBCDatas.Any(w=>w.Type==HoreModeSettings.万宝槌奖励类型.重生次数 && w.Count==run.Shared.重开次数-retriesBefore));
        if(fight==4 && room.Host)
        {
            var changes=fourthBattleCards.Select(old=>old.Card.Times-old.Uses).ToArray();
            Check(changes.Length>3 && changes.All(delta=>delta is 1 or 2) && changes.Count(delta=>delta==2)==3,
                "hammer adds one use to every card, then exactly three cards gain one more");
            Plugin.Log.LogInfo("POST BATTLE spell uses deltas="+string.Join(",",changes));
        }
        string head=pair.Store.Head;
        foreach(int message in expected)
        {
            bool alert=message is 56353025 or 30002;
            yield return Wait("native notice "+message,()=>modal.ExistFrame && (alert
                ? modal.Alert.activeInHierarchy && modal.AlertTip.transId==message && modal.Alert.transform.localScale.x>=.99f
                : modal.TipFrameGo.activeInHierarchy && modal.TipFrameGo.transform.localScale.x>=.99f && modal.TipFrameCloseCD<0 &&
                    modal.TipFrameText.transId==(message==110510?110510:30001)));
            yield return Shot("post-notice-"+message);
            if(alert) modal.AlertYesBtn.onClick.Invoke();
            else AccessTools.Method(typeof(DynamicPanel),"CloseTipFrame").Invoke(modal,null);
            yield return Wait("notice closes",()=>!modal.ExistFrame || (alert?!modal.Alert.activeInHierarchy:!modal.TipFrameGo.activeInHierarchy));
        }
        Plugin.Log.LogInfo($"POST BATTLE PASS fight={fight} actor={(room.Host?1:2)} notices={string.Join(",",expected)} wallet={initial.Wallet}->{d.CoinInner} " +
            $"hp={d.HeroHp} level={d.HeroLevel} refresh={d.RefreshTime} curse={string.Join(",",d.Zuzhou.Select(p=>p.ID))} retry={d.重开次数} " +
            $"equipped={string.Join(",",d.CurEquipSpellCards.Select(p=>p.ID))} bag={string.Join(",",d.CurKnapsack.Select(p=>$"{p.ID}:{p.Times}"))} head={head}");
    }

    private static IEnumerator Shot(string name)
    {
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(Plugin.SaveDirectory,name+".png"));
    }

    internal static IEnumerator End(NetworkSession room,HeroRun run)
    {
        if(room.Host) run.Endgame.Abandon(run);
        var pair=room.Pair!;
        yield return Wait("post-battle test terminal",()=>pair.Store.Current!.Final?.Reason=="abandon" && pair.Ready &&
            JieSuan_Final.Instance.gameObject.activeInHierarchy && !JieSuan_Final.Instance.CantOprate);
        Check(pair.Store.Current!.Final!.Basis.Scores.All(score=>score.History.Length==4),"four wins committed to both players");
        JieSuan_Final.Instance.Close(1);
        yield return Wait("post-battle test room",()=>CoopSession.Hero==null && !CoopSession.Starting);
        Mark("post-complete-"+room.Host);
        yield return Wait("both post-battle exits",()=>Seen("post-complete-"+!room.Host));
        Plugin.Log.LogInfo("HERO CAMP PASS PostBattle head="+pair.Store.Head);
        Application.Quit();
    }
}
