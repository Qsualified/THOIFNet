#if THOIFNET_TEST
using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using Rabi;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;
using static THOIFNet.HeroCampTest;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal static class HeroInteractionTest
{
    internal static readonly bool Enabled=HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Interactions";
    private static readonly string? markerEvidence=Environment.GetEnvironmentVariable("THOIFNET_MARKER_EVIDENCE");
    internal const string MarkerCanvasName="THOIFNet-PlayerMarkers";
    private static Gamepad pad=null!;
    internal static bool CheckingElevator { get; private set; }
    private static DynamicPanel Modal=>DynamicPanel.Instance;
    private static bool ModalClear=>!Modal.ExistFrame && !Modal.ExistTC && !Modal.ExistTeaching;
    private static InputActionAsset Actions=>((PlayerInput)AccessTools.Field(typeof(InputMgr),"m_PlayerInput").GetValue(null)).actions;
    private static readonly System.Reflection.MethodInfo closeTip=
        AccessTools.Method(typeof(DynamicPanel),"CloseTipFrame");

    internal static IEnumerator Start()
    {
        pad=InputSystem.AddDevice<Gamepad>();
        yield return Wait("virtual gamepad and native bindings ready",()=>Actions["Select"].controls.Any(control=>control.device==pad),15);
        Plugin.Log.LogInfo("INTERACTION bindings Select="+string.Join(",",Actions["Select"].controls.Select(control=>control.path)));
    }

    private static IEnumerator Press(Key key)
    {
        InputMgr.m_Focus=true;
        InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState(key));
        yield return null;
        InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState());
        yield return null;
    }
    private static IEnumerator Press(GamepadButton button)
    {
        InputMgr.m_Focus=true;
        InputSystem.QueueStateEvent(pad,new GamepadState().WithButton(button));
        yield return null;
        InputSystem.QueueStateEvent(pad,new GamepadState());
        yield return null;
    }
    private static Key KeyboardBinding(string action)=>Actions[action].controls.OfType<KeyControl>().First().keyCode;
    private static bool Open(HeroRun run,TradePage page)=>run.Trade.LocalPage==page && !run.Trade.Awaiting;

    private static IEnumerator Picture(NetworkSession room,string scene,string? directory=null)
    {
        yield return new WaitForEndOfFrame();
        var frame=ScreenCapture.CaptureScreenshotAsTexture();
        try
        {
            directory??=Environment.GetEnvironmentVariable("THOIFNET_INTERACTION_EVIDENCE")!;
            Directory.CreateDirectory(directory);
            var path=Path.Combine(directory,(room.Host?"host":"guest")+"-"+scene+".png");
            File.WriteAllBytes(path,frame.EncodeToPNG());
            Check(frame.width>0 && frame.height>0 && new FileInfo(path).Length>10000,"render screenshot "+scene);
        }
        finally {Object.Destroy(frame);}
    }

    private static IEnumerator MarkerPicture(NetworkSession room,string scene,int width,FullScreenMode mode)
    {
        int height=width*9/16;
        Screen.SetResolution(width,height,mode);
        yield return Wait($"marker render size {width}x{height} {mode}",()=>
            Screen.width==width && Screen.height==height && Screen.fullScreenMode==mode);
        yield return new WaitForEndOfFrame();
        var overlay=GameObject.Find(MarkerCanvasName).GetComponent<Canvas>();
        Check(overlay.enabled && overlay.sortingOrder<0 && overlay.transform.Cast<Transform>().All(child=>
            child.gameObject.activeInHierarchy && child.GetComponentInChildren<UnityEngine.UI.Text>().canvasRenderer.GetInheritedAlpha()>.8f),
            $"both markers rendered at {width}x{height} {mode}");
        yield return Picture(room,scene,markerEvidence);
    }

    internal static IEnumerator MarkersHidden(string page)
    {
        if(markerEvidence==null) yield break;
        yield return new WaitForEndOfFrame();
        var overlay=GameObject.Find(MarkerCanvasName);
        Check(!overlay || !overlay.GetComponent<Canvas>().enabled,"markers hidden "+page);
    }

    internal static IEnumerator Camp(NetworkSession room,HeroRun run)
    {
        var manager=BaseSingleTon<IntermissionManager>.Instance;
        int me=room.Host?1:2;
        if(room.Host)
        {
            var center=manager._interactableObjectDict[4003].transform.position;
            foreach(var actor in ActorContexts.Actors)
                HeroPlaytestTest.At(actor,center+Vector3.right*(actor.Id==1?-1.05f:1.05f));
            Mark("visual-camp-positions");
        }
        yield return Wait("visual camp actors in view",()=>Seen("visual-camp-positions"));
        yield return new WaitForSecondsRealtime(.5f);
        if(markerEvidence!=null)
        {
            yield return MarkerPicture(room,"camp",2560,FullScreenMode.FullScreenWindow);
            Screen.SetResolution(2560,1440,FullScreenMode.Windowed);
        }
        else yield return Picture(room,"camp");
        yield return BattleOpeningTest.Closeup(room,"camp");
        yield return Wait("original confirm can open",()=>ModalClear && Modal.BtnClickCD<=0);
        bool declined=false;
        Modal.ShowComfirm(110401,()=>{},false,()=>declined=true);
        yield return Wait("original comparison frame visible",()=>Modal.Comfirm.transform.localScale.x>=.98f);
        yield return MarkersHidden("confirmation");
        Time.timeScale=0;
        Modal.ComfirmNoBtn.onClick.Invoke();
        yield return new WaitForSecondsRealtime(.35f);
        Check(declined && Modal.ExistFrame && Modal.B==null,"original decline callback runs but the scaled fade leaves ExistFrame set");
        Time.timeScale=1;
        yield return Wait("original comparison frame released",()=>ModalClear && Modal.BtnClickCD<=0);
        var select=Actions["Select"];
        var keyboard=KeyboardBinding("Select");
        int binding=Enumerable.Range(0,select.bindings.Count).First(i=>select.bindings[i].effectivePath.StartsWith("<Keyboard>",StringComparison.OrdinalIgnoreCase));
        int gamepadBinding=Enumerable.Range(0,select.bindings.Count).First(i=>select.bindings[i].effectivePath.StartsWith("<Gamepad>",StringComparison.OrdinalIgnoreCase));
        for(int context=0;context<3;context++)
        {
            if(room.Host)
            {
                var pos=manager._interactableObjectDict[context==2?3000:4003].transform.position;
                foreach(var actor in ActorContexts.Actors) HeroPlaytestTest.At(actor,pos);
                Mark("bag-position-"+context);
            }
            yield return Wait("bag position "+context,()=>Seen("bag-position-"+context));
            if(context==2)
            {
                select.ApplyBindingOverride(binding,"<Keyboard>/f7");
                select.ApplyBindingOverride(gamepadBinding,"<Gamepad>/rightStickPress");
            }
            for(int cycle=0;cycle<6;cycle++)
            {
                if(context==1)
                {
                    int owner=1+(cycle/2)%2;
                    if(me==owner)
                    {
                        run.Camp.Local(CampAction.Wait);
                        yield return Wait("local wait before bag",()=>run.Camp.Waiting==(1<<(me-1)));
                    }
                    else
                    {
                        yield return Wait("other actor clears wait and bag",()=>Seen("bag-wait-closed-"+cycle));
                        continue;
                    }
                }
                yield return cycle%2==0?Press(context==2?Key.F7:keyboard):
                    Press(context==2?GamepadButton.RightStick:GamepadButton.Select);
                var bag=FuKaDaoJuPanel.Instance;
                yield return Wait("native bag visible P"+me+" / "+context+"/"+cycle,()=>Open(run,TradePage.OuterBag) &&
                    bag.gameObject.activeInHierarchy && !bag.ShowDuration && !bag.Mask.activeSelf && bag.RewardFinish &&
                    NativeLobbyPage.Field<float>(bag,"m_CanHide")<=0 && !UIMgr.NeedReturn(bag.gameObject),8);
                Check(bag.Data==run.Personal(me) && ModalClear && !EquipPanel.Instance.gameObject.activeInHierarchy,
                    "camp shortcut has the personal outer loadout P"+me);
                if(context==0 && cycle==0)
                {
                    yield return MarkersHidden("camp bag");
                    yield return Picture(room,"camp-personal-loadout");
                }
                yield return (cycle%3) switch
                {
                    0=>Press(context==2?Key.F7:keyboard),
                    1=>Press(GamepadButton.East),
                    _=>Press(KeyboardBinding("Start"))
                };
                yield return Wait("bag released P"+me,()=>Open(run,TradePage.None) && !bag.gameObject.activeInHierarchy &&
                    !bag.HideDuration && !run.Camp.Blocks(me),8);
                if(context==1) Mark("bag-wait-closed-"+cycle);
            }
            if(context==2)
            {
                select.RemoveBindingOverride(binding);
                select.RemoveBindingOverride(gamepadBinding);
            }
            Mark("bag-context-"+context+"-"+me);
            yield return Wait("both finished bag context "+context,()=>Seen("bag-context-"+context+"-"+(3-me)));
        }
        float LocalX()=>room.Host?ActorContexts.Actors[0].Player.transform.position.x:room.World.CampViewer.x;
        float from=LocalX();
        var move=new GameInput {Left=1,MouseAim=true};
        if(room.Host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(move);}
        else HeroCampTest.Input=move;
        yield return Wait("native movement resumes after bag",()=>Mathf.Abs(LocalX()-from)>.15f,8);
        if(room.Host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);}
        else HeroCampTest.Input=default;
        yield return null;
        Check(ModalClear && !run.Trade.Awaiting,"input cycles across camp contexts P"+me);
        InputMgr.m_Focus=true;
        for(int i=0;i<5;i++)
        {
            InputSystem.QueueStateEvent(pad,new GamepadState().WithButton(GamepadButton.Select));
            InputSystem.QueueStateEvent(pad,new GamepadState());
        }
        yield return null;
        yield return Wait("rapid bag input settles",()=>!run.Trade.Awaiting,8);
        if(run.Trade.LocalPage==TradePage.OuterBag)
        {
            yield return Wait("rapid shortcut opened",()=>!FuKaDaoJuPanel.Instance.ShowDuration && !FuKaDaoJuPanel.Instance.Mask.activeSelf && FuKaDaoJuPanel.Instance.RewardFinish);
            yield return Press(GamepadButton.Select);
        }
        yield return Wait("rapid bag input releases player",()=>Open(run,TradePage.None) && !run.Camp.Blocks(me) &&
            !FuKaDaoJuPanel.Instance.gameObject.activeInHierarchy && ModalClear,8);
        InputMgr.IsKeyboard=true;
        InputMgr.ControllerChange?.Invoke(1);
    }

    internal static IEnumerator Elevator(NetworkSession room,HeroRun run)
    {
        var camp=run.Camp;
        int me=room.Host?1:2, bit=1<<(me-1);
        var elevatorPosition=room.Host
            ? BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict[4003].transform.position
            : default;
        var pause=PausePanel.Instance;
        var source=Modal.NPCTip.transform;
        var nativeFont=Modal.NpcTip.font;
        CheckingElevator=true;
        Check(KeyboardBinding("Start")==Key.Escape,"native Start uses keyboard Escape");
        for(int actor=1;actor<=2;actor++)
        {
            for(int device=0;device<=1;device++)
            {
                string label=$"elevator-P{actor}-{(device==0?"keyboard":"gamepad")}";
                if(room.Host)
                {
                    HeroPlaytestTest.At(ActorContexts.Actors[actor-1],elevatorPosition);
                    Mark(label+"-placed");
                }
                yield return Wait(label+" placed at elevator",()=>Seen(label+"-placed"),10);
                if(actor==me)
                {
                    // A harmless native input switches the glyph before the cancel press.
                    if(device==0) yield return Press(Key.E);
                    else yield return Press(GamepadButton.North);
                    camp.Local(CampAction.Wait);
                    yield return Wait(label+" waiting with native glyph",()=>{
                        var hint=source.parent.Find("HeroElevatorCancelTip");
                        if(!camp.CancelTipVisible || !hint || Modal.NPCTip.activeInHierarchy) return false;
                        var key=hint.GetComponentInChildren<KeyTip>();
                        var image=key.GetComponent<TransImage>();
                        var glyph=DataMgr.KeyAssetName[device==0?"escape":"buttonEast"];
                        return camp.Waiting==bit && image.transId==glyph && image.sprite &&
                            hint.GetComponentInChildren<UnityEngine.UI.Text>().font==nativeFont;
                    },12);
                    if(room.Host && device==0 || !room.Host && device==1)
                    {
                        yield return new WaitForSecondsRealtime(.4f);
                        yield return Picture(room,device==0?"elevator-keyboard":"elevator-gamepad");
                    }
                    if(device==0) yield return Press(Key.Escape);
                    else yield return Press(GamepadButton.East);
                    yield return Wait(label+" canceled",()=>camp.Waiting==0 && !camp.Blocks(me),8);
                    float from=room.Host?ActorContexts.Actors[0].Player.transform.position.x:room.World.CampViewer.x;
                    var move=new GameInput{Left=1,MouseAim=true};
                    if(room.Host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(move);}
                    else HeroCampTest.Input=move;
                    yield return Wait(label+" moves freely",()=>{
                        Check(!pause.gameObject.activeInHierarchy && Time.timeScale==1 && InputMgr.Startt==0,
                            label+" cancel does not trigger native pause");
                        float x=room.Host?ActorContexts.Actors[0].Player.transform.position.x:room.World.CampViewer.x;
                        return Mathf.Abs(x-from)>.15f && !camp.CancelTipVisible;
                    },8);
                    if(room.Host) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);}
                    else HeroCampTest.Input=default;
                    Check(camp.FreeToInteract(run,me),label+" interaction resumes");
                    if(device==0)
                    {
                        yield return Wait(label+" normal pause available",()=>Modal.CantOpenOther<=0 && ModalClear &&
                            (!room.Host || Player.CanOpenPause && Player.Instance.CanOpenPauseTime<0 &&
                                Player.Instance.CanOpenPausePanel() && HoreModeSettings.Instance.Delay<=0),10);
                        MonoSingleton<InputMgr>.Instance.ResetValue(true);
                        InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState(Key.Escape));
                        yield return Wait(label+" next ESC reaches native Start",()=>InputMgr.Startt>.1f ||
                            pause.gameObject.activeInHierarchy,3);
                        yield return Wait(label+" next ESC opens native pause",()=>pause.gameObject.activeInHierarchy &&
                            CoopHostPauseDelayShow.ContinueOperable(pause),10);
                        InputSystem.QueueStateEvent(Keyboard.current,new KeyboardState());
                        yield return null;
                        yield return MarkersHidden("pause");
                        pause.Hide();
                        yield return Wait(label+" pause closed",()=>!pause.gameObject.activeInHierarchy && Time.timeScale==1,10);
                    }
                    Plugin.Log.LogInfo("ELEVATOR PASS "+label);
                    Mark(label+"-done");
                }
                yield return Wait(label+" completed",()=>Seen(label+"-done"),40);
            }
        }
        CheckingElevator=false;
        if(room.Host)
        {
            foreach(var actor in ActorContexts.Actors) HeroPlaytestTest.At(actor,elevatorPosition);
            Mark("elevator-reassembled");
        }
        yield return Wait("elevator reapproached",()=>Seen("elevator-reassembled"));
    }

    private static int Weapon=>BaseSingleTon<ConfigManager>.Instance.cfgShopItem.AllConfigs.First(row=>row.type==1 && row.itemID>0 && row.hide==0).id;

    [HarmonyPatch(typeof(AwardPanel1),nameof(AwardPanel1.GetItems),new[]{typeof(System.Collections.Generic.List<int>)})]
    private static class RewardFixture
    {
        private static bool Prefix(ref System.Collections.Generic.List<RowCfgShopItem> __result)
        {
            if(!Enabled || CoopSession.Hero?.Camp.Phase!=CampPhase.Fighting || ActorContexts.Current==null) return true;
            var rows=BaseSingleTon<ConfigManager>.Instance.cfgShopItem;
            __result=new() {rows[15],rows[18],rows[Weapon]};
            return false;
        }
    }

    [HarmonyPatch(typeof(AwardPanel1),nameof(AwardPanel1.GetItems),
        new[]{typeof(System.Collections.Generic.List<int>),typeof(bool),typeof(System.Collections.Generic.List<int>),
            typeof(System.Collections.Generic.List<float>),typeof(System.Collections.Generic.List<int>)})]
    private static class ShopFixture
    {
        private static bool Prefix(bool shop,ref System.Collections.Generic.List<RowCfgShopItem> __result)
        {
            if(!Enabled || !shop) return true;
            var rows=BaseSingleTon<ConfigManager>.Instance.cfgShopItem;
            __result=new() {rows[15],rows[18],rows[Weapon]};
            return false;
        }
    }
    internal static IEnumerator Battle(NetworkSession room,HeroRun run)
    {
        if(Environment.GetEnvironmentVariable("THOIFNET_FINAL_EVIDENCE")!=null)
        {
            yield return Wait("opening movement recorded",()=>BattleOpeningTest.Complete);
            Mark(room.Host?"opening-host":"opening-guest");
            yield return Wait("peer opening movement recorded",()=>Seen(room.Host?"opening-guest":"opening-host"));
        }
        if(room.Host)
        {
            var center=ActorContexts.Actors[0].Player.transform.position;
            HeroPlaytestTest.At(ActorContexts.Actors[1],center+Vector3.right*1.6f);
            foreach(var actor in ActorContexts.Actors)
            using(actor.Enter())
            {
                actor.Player.InvincibleTime=30;
                var d=actor.Data;
                d.全都要次数=1;
                d.战后诅咒剩余次数=0;
                d.万宝槌=0;
                d.CurEquipSpellCards[0]=new Prop(-1,0);
                d.CurEquipSpellCards[1]=new Prop(-1,0);
            }
            Mark("visual-battle-positions");
        }
        yield return Wait("battle positions replicated",()=>Seen("visual-battle-positions"));
        yield return new WaitForSecondsRealtime(.65f);
        if(markerEvidence!=null)
        {
            yield return new WaitForSecondsRealtime(3);
            yield return MarkerPicture(room,"battle",2560,FullScreenMode.FullScreenWindow);
            yield return MarkerPicture(room,"battle-1080p",1920,FullScreenMode.FullScreenWindow);
            Screen.SetResolution(3840,2160,FullScreenMode.FullScreenWindow);
            yield return new WaitForSecondsRealtime(.5f);
            if(Screen.width==3840 && Screen.height==2160)
                yield return MarkerPicture(room,"battle-4k",3840,FullScreenMode.FullScreenWindow);
            else
                Plugin.Log.LogWarning($"4K marker capture unavailable: Unity returned {Screen.width}x{Screen.height}.");
            Screen.SetResolution(2560,1440,FullScreenMode.Windowed);
        }
        else yield return Picture(room,"battle");
        yield return BattleOpeningTest.Closeup(room,"battle");
    }
    internal static IEnumerator Rewards(NetworkSession room,HeroRun run)
    {
        var pair=room.Pair!;
        var award=AwardPanel1.Instance;
        int me=room.Host?1:2, owner=pair.Owner(me);
        BattleReward Offer()=>pair.Store.Current!.Open!.Rewards![owner];
        yield return Wait("reward art ready",()=>PersonalBonusChoice.ArtReady(award) && !award.CantOprate && ModalClear);
        Check(Offer().HasAll && Offer().Items.SequenceEqual(new[]{15,18,Weapon}),"native reward pressure fixture");
        if(!room.Host) yield return Wait("host chooses first",()=>Seen("pressure-reward-1"));
        award.All();
        award.All();
        Mark("pressure-reward-"+me);
        int confirmations=0;
        while(run.Camp.Phase==CampPhase.Rewards)
        {
            var offer=Offer();
            if(offer.Finished) break;
            if(offer.EquipPrompt!=0)
            {
                var step=offer.Step;
                yield return Wait("visible reward confirmation "+step,()=>Modal.Comfirm.activeInHierarchy &&
                    Modal.Comfirm.transform.localScale.x>=.98f && Modal.A!=null && Modal.B!=null,10);
                var callback=Modal.B;
                bool accept=me==1?step==1:step!=1;
                float clock=Time.timeScale;
                // A native close must complete even if the presentation stops the game clock.
                if(step==1) Time.timeScale=0;
                if(accept)
                {
                    Modal.ComfrimYesBtn.onClick.Invoke();
                    Modal.ComfrimYesBtn.onClick.Invoke();
                }
                else if(me==1)
                {
                    Modal.ComfirmNoBtn.onClick.Invoke();
                    Modal.ComfirmNoBtn.onClick.Invoke();
                }
                else yield return Press(GamepadButton.East);
                yield return Wait("reward commit and modal release "+step,()=>!ReferenceEquals(Modal.B,callback) &&
                    (run.Camp.Phase!=CampPhase.Rewards || Offer().Step==step+1),12);
                if(step==1) Time.timeScale=clock;
                Check(!award.CantOprate && !run.Trade.Awaiting &&
                    (!Modal.Comfirm.activeInHierarchy || run.Camp.Phase==CampPhase.Rewards && Offer().EquipPrompt!=0),
                    $"reward P{me} prompt={offer.EquipPrompt} answer={accept} step={step}");
                confirmations++;
            }
            else yield return null;
        }
        Check(confirmations==3,"both spell slots and weapon confirmed once");
        yield return DrainRewardNotices(run);
    }

    private static IEnumerator DrainRewardNotices(HeroRun run)=>Wait("native reward notices acknowledged",()=>
    {
        if(run.Camp.Phase!=CampPhase.Rewards) return true;
        if(Modal.Alert.activeInHierarchy && Modal.Alert.transform.localScale.x>=.98f && Modal.A!=null)
            Modal.AlertYesBtn.onClick.Invoke();
        else if(Modal.TipFrameGo.activeInHierarchy && Modal.TipFrameGo.transform.localScale.x>=.98f &&
            Modal.TipFrameAction!=null)
            closeTip.Invoke(Modal,Array.Empty<object>());
        return false;
    },25);

    internal static IEnumerator Shop(NetworkSession room,HeroRun run)
    {
        int me=room.Host?1:2;
        int id=me==1?15:18;
        var trade=run.Trade;
        var data=run.Personal(me);
        if(room.Host)
        {
            var merchant=BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict.Values.First(n=>HeroTrade.Merchant(HeroTrade.NpcId(n)));
            foreach(var actor in ActorContexts.Actors)
            using(actor.Enter())
            {
                HeroPlaytestTest.At(actor,merchant.transform.position);
                actor.Data.局内商店教学=true;
                actor.Data.提示过符卡融合=true;
                int spell=actor.Id==1?15:18;
                foreach(var card in actor.Data.CurKnapsack.Where(p=>p.ID==spell).ToArray())
                {
                    actor.Data.CurSpellCard.Remove(card);
                    HoreModeSettings.Instance.RemoveProp(card);
                    for(int slot=0;slot<2;slot++)
                        if(actor.Data.CurEquipSpellCards[slot]==card) actor.Data.CurEquipSpellCards[slot]=new Prop(-1,0);
                }
                foreach(int times in new[]{5,7,11}) Player.AddItem(spell,autoEquip:false).Times=times;
                actor.Data.CoinInner=actor.Data.CoinInner1=500;
                trade.Changed(actor.Id);
            }
            Mark("shop-pressure-ready");
        }
        yield return Wait("shop pressure inventory ready",()=>Seen("shop-pressure-ready") &&
            data.CurKnapsack.Count(p=>p.ID==id)==3 && (room.Host || run.Camp.GuestOutline>=0));
        data.局内商店教学=data.提示过符卡融合=true;
        trade.Request(TradeOp.Open);
        yield return Wait("shop available both peers",()=>Open(run,TradePage.Inner) && !ShopInner.Instance.CantOprate && ModalClear);
        yield return MarkersHidden("shop");
        yield return Press(GamepadButton.Select);
        yield return Wait("shop bag in gamepad",()=>Open(run,TradePage.Bag));
        yield return Press(GamepadButton.East);
        yield return Wait("shop bag returns to shop",()=>Open(run,TradePage.Inner) && !ShopInner.Instance.CantOprate);
        yield return Press(KeyboardBinding("Select"));
        yield return Wait("shop bag from keyboard",()=>Open(run,TradePage.Bag));
        yield return Press(KeyboardBinding("Start"));
        yield return Wait("shop keyboard bag returns to shop",()=>Open(run,TradePage.Inner) && !ShopInner.Instance.CantOprate);
        var shop=ShopInner.Instance;
        var merge=SpellCardMerge.Instance;
        if(room.Host) shop.OpenMerge();
        else yield return Press(GamepadButton.RightShoulder);
        yield return Wait("personal spell merge page",()=>Open(run,TradePage.Merge) && !merge.CantOprate && ModalClear);
        int wallet=data.CoinInner;
        var same=merge.Tools.Where(tool=>tool.Prop.ID==id).ToArray();
        Check(same.Length==3 && merge.Tools.Count==data.CurKnapsack.Count(p=>p.ID<30),"personal cards only");
        merge.Click(same[0].gameObject);
        merge.Selected(same[1].gameObject);
        yield return Press(GamepadButton.North);
        Check(merge.已选元素.Count==2,"native controller selects second fusion source");
        merge.Click(same[1].gameObject);
        Check(merge.已选元素.Count==1,"merge card deselection updates selection");
        merge.Click(same[1].gameObject);
        if(room.Host) merge.Comfirm();
        else yield return Press(GamepadButton.South);
        yield return Wait("authoritative merge result",()=>Open(run,TradePage.Merge) && data.CurKnapsack.Count(p=>p.ID==id)==2);
        Check(data.CurKnapsack.Where(p=>p.ID==id).Select(p=>p.Times).OrderBy(times=>times).SequenceEqual(new[]{11,12}) &&
            data.CurSpellCard.Count(p=>p.ID==id)==2 && data.CoinInner==wallet,"merge sums selected uses, keeps third card and wallet");
        yield return Picture(room,"merge");
        yield return Press(GamepadButton.East);
        yield return Wait("merge cancellation returns to shop",()=>Open(run,TradePage.Inner) && !shop.CantOprate);
        uint revision=trade.LocalRevision;
        shop.Lock1_1();
        yield return Wait("lock receipt after merge",()=>trade.LocalRevision>revision && !trade.Awaiting);
        Check(data.Lock1[0]==data.Items[0].id,"shop slot locked");
        revision=trade.LocalRevision;
        shop.Refresh();
        yield return Wait("refresh receipt after merge",()=>trade.LocalRevision>revision && !trade.Awaiting);
        for(int purchase=0;purchase<2;purchase++)
        {
            int slot=data.Items.FindIndex(item=>item.id==Weapon);
            int itemId=data.Items[slot].itemID, price=HeroTrade.Price(data,slot);
            int previous=data.CurKnapsack.Count(item=>item.ID==itemId), balance=data.CoinInner;
            shop.Buy(slot);
            yield return Wait("shop weapon replacement confirmation",()=>Modal.ExistFrame && Modal.Comfirm.transform.localScale.x>=.98f);
            revision=trade.LocalRevision;
            if(purchase==0) yield return Press(GamepadButton.East);
            else Modal.ComfrimYesBtn.onClick.Invoke();
            yield return Wait("shop replacement acknowledgement",()=>ModalClear && Open(run,TradePage.Inner) && trade.LocalRevision>revision);
            Check(data.CurKnapsack.Count(item=>item.ID==itemId)==previous+1 && data.CoinInner==balance-price &&
                (purchase==0 || data.CurEquipSpellCards[2].ID==itemId),"shop replacement paid once, answer="+(purchase==1));
            if(purchase==0)
            {
                revision=trade.LocalRevision;
                shop.Refresh();
                yield return Wait("refresh after declined weapon",()=>trade.LocalRevision>revision && !trade.Awaiting);
            }
        }
        shop.OpenMerge();
        yield return Wait("merge reopened",()=>Open(run,TradePage.Merge) && !merge.CantOprate);
        yield return Press(KeyboardBinding("Start"));
        yield return Wait("Esc directly closes fusion",()=>Open(run,TradePage.None) && !merge.gameObject.activeInHierarchy &&
            !merge.CantOprate && !run.Camp.Blocks(me));
        Mark("shop-complete-"+me);
        yield return Wait("both finished shop pressure",()=>Seen("shop-complete-"+(3-me)));
    }

    internal static IEnumerator Services(NetworkSession room,HeroRun run)
    {
        var trade=run.Trade;
        var data=run.Personal(room.Host?1:2);
        var fixtures=new[]{3090,3040,3080};
        var anchor=Vector3.zero;
        if(room.Host)
        {
            anchor=ActorContexts.Actors[0].Player.transform.position;
            var natives=fixtures.Select(HeroTradeTest.Fixture).ToArray();
            yield return Wait("bank, wheel and quiz original assets",()=>natives.All(npc=>npc.InitFinish));
            foreach(var npc in natives) HeroTradeTest.PlaceFixture(npc,anchor);
            foreach(var actor in ActorContexts.Actors)
            {
                HeroPlaytestTest.At(actor,anchor);
                actor.Data.YHTimes存=1;
                actor.Data.YHTimes取=1;
                actor.Data.BankCoin=0;
                actor.Data.SpinTimes=actor.Data.WDTimes=1;
                actor.Data.当前转盘次数=0;
                actor.Data.CoinInner=actor.Data.CoinInner1=150;
                trade.Changed(actor.Id);
            }
            Mark("service-pressure-ready");
        }
        yield return Wait("personal service wallet ready",()=>Seen("service-pressure-ready") && data.CoinInner==150);
        for(int i=0;i<2;i++)
        {
            int npc=fixtures[i], wallet=data.CoinInner;
            trade.Request(TradeOp.Open,npc);
            yield return Wait("bank or wheel prompt "+npc,()=>Open(run,TradePage.Service) &&
                HeroTradeTest.ServiceOptions);
            if(i==0) DialoguePanel.Instance.SelectIndex(2);
            else yield return Press(GamepadButton.East);
            yield return Wait("service decline returned "+npc,()=>Open(run,TradePage.None) && ModalClear);
            Check(data.CoinInner==wallet,"service cancellation did not spend "+npc);
        }
        trade.Request(TradeOp.Open,3090);
        yield return Wait("bank accept prompt",()=>Open(run,TradePage.Service) &&
            HeroTradeTest.ServiceOptions);
        DialoguePanel.Instance.SelectIndex(0);
        yield return Wait("bank accept returned",()=>Open(run,TradePage.None) && ModalClear);
        Check(data.CoinInner==120,"bank deposits once");

        trade.Request(TradeOp.Open,3080);
        yield return Wait("quiz prompt",()=>Open(run,TradePage.Service) && HeroTradeTest.ServiceOptions);
        DialoguePanel.Instance.SelectIndex(0);
        yield return Wait("quiz options",()=>!trade.Awaiting && HeroTradeTest.ServiceOptions);
        yield return MarkersHidden("dialogue");
        yield return Press(GamepadButton.East);
        yield return Wait("quiz cancel released player",()=>Open(run,TradePage.None) && ModalClear &&
            !DialoguePanel.Instance.gameObject.activeInHierarchy);
        Check(data.CoinInner==120,"quiz cancellation did not spend");
        int me=room.Host?1:2;
        Mark("services-complete-"+me);
        yield return Wait("both service checks complete",()=>Seen("services-complete-"+(3-me)));
    }

    internal static IEnumerator MoreRewards(NetworkSession room,HeroRun run)
    {
        int me=room.Host?1:2, owner=room.Pair!.Owner(me);
        var camp=run.Camp;
        for(int round=2;round<=3;round++)
        {
            if(room.Host)
            {
                var lift=BaseSingleTon<IntermissionManager>.Instance._interactableObjectDict[4003];
                foreach(var actor in ActorContexts.Actors) HeroPlaytestTest.At(actor,lift.transform.position);
                Mark("more-rewards-lift-"+round);
            }
            yield return Wait("controlled return lift "+round,()=>Seen("more-rewards-lift-"+round));
            camp.Local(CampAction.Wait);
            yield return Wait("select",()=>camp.Selecting && (!room.Host ||
                RoomSelected.Instance.gameObject.activeInHierarchy && !RoomSelected.Instance.CantOprate && ModalClear));
            if(room.Host) RoomSelected.Instance.出发(1);
            yield return Wait("additional battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0);
            if(room.Host)
            {
                foreach(var actor in ActorContexts.Actors) actor.Data.CurEquipSpellCards[1]=new Prop(-1,0);
                yield return HeroPlaytestTest.WinBattle(run);
            }
            yield return Wait("additional reward summary",()=>camp.Phase==CampPhase.Rewards && room.Pair.Store.Current!.Open?.Phase=="reward" &&
                JieSuan_Temp.Instance.gameObject.activeInHierarchy && !JieSuan_Temp.Instance.CantOprate);
            JieSuan_Temp.Instance.Close(1);
            var award=AwardPanel1.Instance;
            yield return Wait("additional native reward art",()=>award.gameObject.activeInHierarchy && !award.CantOprate &&
                ModalClear && PersonalBonusChoice.ArtReady(award));
            if(room.Host) yield return Wait("guest chooses first",()=>Seen("extra-picked-"+round));
            if(round==3 && room.Host) award.Sell();
            else
            {
                award.Take(round==2?0:2);
                if(!room.Host) Mark("extra-picked-"+round);
                yield return Wait("single reward confirmation",()=>Modal.Comfirm.activeInHierarchy && Modal.Comfirm.transform.localScale.x>=.98f);
                if(room.Host) Modal.ComfirmNoBtn.onClick.Invoke();
                else yield return Press(GamepadButton.South);
                yield return Wait("single reward confirmation cleared",()=>ModalClear && !Modal.Comfirm.activeInHierarchy && Modal.A==null && Modal.B==null);
                int item=round==2?15:Weapon;
                yield return Wait("single reward choice persisted",()=>camp.Phase!=CampPhase.Rewards ||
                    room.Pair.Store.Current!.Open!.Rewards![owner].Choice==item && room.Pair.Store.Current.Open.Rewards![owner].Finished);
            }
            yield return DrainRewardNotices(run);
            yield return Wait("actors",()=>run.Level==-1 && run.CampEntered && !CoopSession.Starting &&
                !LoadingPanel.Instance.gameObject.activeInHierarchy && ModalClear &&
                (room.Host?room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready &&
                    !HeroModePerformance.Performance && !Player.IsPerformancing && Player.CurrentState.State==State.Normal
                    :!run.FixedView.CampCameraLocked && room.World.VisibleCampNpc));
            Check(!award.CantOprate && !run.Trade.Awaiting,"additional reward round returned to camp "+round);
        }
    }
}
#endif
