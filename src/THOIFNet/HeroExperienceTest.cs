using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

// Drive ordinary movement, weapon input and native menu actions. The scenario
// reads positions and HUD state without changing actors, inventory or the draw.
internal static class HeroExperienceTest
{
    [HarmonyLib.HarmonyPatch(typeof(BattleManager),nameof(BattleManager.ClearEnemy))]
    private static class ExitTargets
    {
        private static void Prefix(BattleManager __instance)
        {
            if(!Enabled || CoopSession.Hero?.Leaving!=true || !CoopSession.Host || __instance.EnemyDict.Count==0) return;
            int tracking=UnityEngine.Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None)
                .Count(b=>!b.isFromEnemy && b.TryGetComp<BulletPropertyTrackingComp>()!=null);
            Plugin.Log.LogInfo($"S8 native target cleanup enemies={__instance.EnemyDict.Count} activePlayerTrackingBullets={tracking} frame={Time.frameCount}");
        }
    }

    private static void Drive(NetworkSession room, GameInput input)
    {
        if (room.Host)
        {
            using (ActorContexts.Actors[0].Enter()) GameInput.Apply(input);
        }
        else HeroCampTest.Input=input;
    }

    // Only the host has native camp colliders. The guest sends its own movement
    // through the network until the host observes it inside the interaction radius.
    internal static IEnumerator Walk(NetworkSession room,string step,bool merchant)
    {
        var left=step+"-left";
        var stop=step+"-stop";
        if(room.Host)
        {
            var target=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None)
                .First(n=>merchant ? HeroTrade.Merchant(HeroTrade.NpcId(n)) : (int)n.enumInteractableObject==4003);
            float x=target.transform.position.x;
            var actors=ActorContexts.Actors;
            if(actors[1].Player.transform.position.x>x) Mark(left);
            Mark(step+"-go");
            bool guestArrived=false;
            yield return Wait(step+" walk",()=>{
                float a=x-actors[0].Player.transform.position.x, b=x-actors[1].Player.transform.position.x;
                if(!guestArrived && Mathf.Abs(b)<.35f)
                {
                    Mark(stop);
                    guestArrived=true;
                }
                bool arrived=Mathf.Abs(a)<.35f;
                Drive(room,new GameInput{Left=!arrived && a<0?1:0,Right=!arrived && a>0?1:0,MouseAim=true});
                return arrived && guestArrived;
            },45);
            yield return Wait(step+" guest stopped",()=>Seen(step+"-still"));
            Plugin.Log.LogInfo($"S8 walk {step} target={x:F2} radius={target.InteractableRangeRadius} players={actors[0].Player.transform.position.x:F2}/{actors[1].Player.transform.position.x:F2}");
        }
        else
        {
            yield return Wait(step+" direction",()=>Seen(step+"-go"));
            bool goLeft=Seen(left);
            Drive(room,new GameInput{Left=goLeft?1:0,Right=goLeft?0:1,MouseAim=true});
            yield return Wait(step+" radius",()=>Seen(stop),45);
            Drive(room,default);
            Mark(step+"-still");
        }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        var pair=room.Pair!;
        var modal=DynamicPanel.Instance;
        if(room.Host)
        {
            var settings=BaseSingleTon<SaveManager>.Instance.SettingData;
            settings.更新提示教学=true;
            settings.UnlockHeroMode=true;
        }
        yield return Wait("ready for hero",()=>room.CanToggleLobbyReady && !modal.ExistFrame && modal.BtnClickCD<=0);
        room.ToggleLobbyReady();
        yield return Wait("personal entry",()=>CoopSession.Hero!=null || modal.Comfirm.activeInHierarchy && modal.Comfirm.transform.localScale.x>=.99f);
        if(CoopSession.Hero==null) modal.ComfrimYesBtn.onClick.Invoke();
        for(int fight=1;;fight++)
        {
            yield return Wait("actors",()=>CoopSession.Hero?.CampEntered==true && CoopSession.Hero.Camp.Phase==CampPhase.Free &&
                !CoopSession.Starting && !LoadingPanel.Instance.gameObject.activeInHierarchy &&
                (!room.Host || room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready),240);
            var run=CoopSession.Hero!;
            var camp=run.Camp;
            if(fight==1)
            {
                yield return Walk(room,"merchant",true);
                var t=run.Trade;
                t.Request(TradeOp.Open);
                yield return Wait("personal shop",()=>t.LocalPage==TradePage.Outer && !ShopOut.Instance.CantOprate && !modal.ExistTC);
                yield return HeroTwoBattlesTest.Views(room,"starting-wallet");
                var d=run.Personal(room.Host?1:2);
                var old=d.CoinOut;
                var strength=d.StrengthValue;
                var slots=d.PropSlotCount;
                if(room.Host) ShopOut.Instance.LevelUp(0);
                else
                {
                    yield return Wait("host purchase",()=>Seen("host-bought") && pair.Ready);
                    Check(d.CoinOut==old && d.StrengthValue==strength,"guest wallet unaffected by host upgrade");
                    ShopOut.Instance.LevelUp(1);
                }
                yield return Wait("paid upgrade",()=>d.CoinOut<old && d.StrengthValue==strength+(room.Host?1:0) && d.PropSlotCount==slots+(room.Host?0:1) && pair.Ready);
                if(room.Host) Mark("host-bought");
                Plugin.Log.LogInfo($"S8 purchase P{(room.Host?1:2)} coins={old}->{d.CoinOut} strength={strength}->{d.StrengthValue} slots={slots}->{d.PropSlotCount} head={pair.Store.Head}");
                yield return HeroTwoBattlesTest.Views(room,"paid-wallet");
                ShopOut.Instance.Hide();
                yield return Wait("left shop",()=>t.LocalPage==TradePage.None && !ShopOut.Instance.gameObject.activeInHierarchy);
            }
            yield return Walk(room,"lift-"+fight,false);
            if(!room.Host) yield return Wait("host alone waiting",()=>camp.Waiting==1);
            camp.Local(CampAction.Wait);
            var page=fight==1?(NewPanelBase)LevelSelected.Instance:RoomSelected.Instance;
            yield return Wait("select",()=>camp.Selecting && (!room.Host || page.gameObject.activeInHierarchy && !page.HideDuration &&
                !page.CantOprate && !modal.ExistTeaching && !modal.ExistTC && page.GetComponent<CanvasGroup>().alpha>.95f));
            yield return HeroTwoBattlesTest.Views(room,"choice-"+fight);
            if(room.Host && fight==1)
            {
                LevelSelected.Instance.Depart();
                int answered=0;
                while(modal.ExistFrame && camp.Selecting)
                {
                    if(modal.Comfirm.activeInHierarchy && modal.Comfirm.transform.localScale.x>=.99f && modal.ComfirmTip.transId!=answered)
                    {
                        answered=modal.ComfirmTip.transId;
                        if(answered==100040) modal.ComfrimYesBtn.onClick.Invoke();
                        else if(answered==100042) modal.ComfirmNoBtn.onClick.Invoke();
                    }
                    yield return null;
                }
            }
            else if(room.Host) RoomSelected.Instance.出发(1);
            yield return Wait("battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0);
            yield return HeroTwoBattlesTest.Views(room,"battle-"+fight);
            float start=Time.realtimeSinceStartup, next=0;
            int downMask=-1;
            uint observedEpoch=room.Epoch;
            bool captureSettled=false;
            float settledAt=0;
            float direction=room.Host?-1:1, nextDodge=0, dodgeUntil=0;
            yield return Wait("battle result",()=>{
                if(camp.Phase==CampPhase.Rewards || camp.Phase==CampPhase.Terminal) return true;
                if(camp.Phase!=CampPhase.Fighting || !room.World.Hud.Ready) return false;
                var hud=room.World.Hud;
                var battle=BattlePanel.Instance;
                if(battle.gameObject.activeInHierarchy && (room.Epoch!=observedEpoch || captureSettled && Time.realtimeSinceStartup>=settledAt))
                {
                    string frame=captureSettled?"steady":"start";
                    float alpha=battle.GetComponents<CanvasGroup>().Min(group=>group.alpha);
                    Plugin.Log.LogInfo($"S8 retry HUD {frame} epoch={room.Epoch} alpha={alpha:F2} nativeFade={battle.FadeInTime:F2}");
                    ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,$"retry-{room.Epoch}-{frame}.png"));
                    captureSettled=room.Epoch!=observedEpoch;
                    if(captureSettled) downMask=-1; // A new attempt is not a timed revival.
                    observedEpoch=room.Epoch;
                    settledAt=Time.realtimeSinceStartup+battle.FadeInTime+.1f;
                }
                var slot=room.Host?0:1;
                Vector2 pos=room.Host ? ActorContexts.Actors[0].Player.transform.position : room.World.PlayerPositions[1];
                Vector2 boss=room.Host && Boss.Instance ? Boss.Instance.transform.position : room.World.BossPosition;
                var elapsed=Time.realtimeSinceStartup-start;
                var view=Camera.main.WorldToViewportPoint(pos);
                if(view.x<.1f) direction=1;
                if(view.x>.9f) direction=-1;
                float cycle=elapsed+(room.Host?0:1.4f);
                bool jump=cycle%2.8f<.65f;
                if(room.Host && elapsed>=nextDodge)
                {
                    // Trigger the ordinary dodge when a visible attack reaches P1.
                    nextDodge=elapsed+.16f;
                    if(Physics2D.OverlapCircleAll(pos,2.6f).Any(c=>c.CompareTag("EnemyAttack") || c.CompareTag("EnemyLaser") || c.CompareTag("BossCore")))
                        dodgeUntil=elapsed+.12f;
                }
                var input=new GameInput{MouseAim=false,Aim=(boss-pos).normalized,Shoot=1,MoveStick=new Vector2(direction,jump?1:0),
                    Sprint=room.Host?(elapsed<dodgeUntil?1:0):(cycle%2.1f<.15f?1:0),Skill=cycle%2.7f<.25f?1:0,Jump=jump?1:0};
                Drive(room,hud.Players[slot].Dead?default:input);
                var mask=(hud.Players[0].Dead?1:0)|(hud.Players[1].Dead?2:0);
                if(mask!=downMask || Time.realtimeSinceStartup>=next)
                {
                    Plugin.Log.LogInfo($"S8 combat {fight} epoch={room.Epoch} boss={hud.BossHp}/{hud.BossMax} hp={hud.Players[0].Hp}/{hud.Players[1].Hp} down={mask} pos={pos} stage={hud.Stage}/{hud.StageCount} frame={Time.frameCount}");
                    if(mask!=downMask && downMask>=0)
                        ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,$"life-{fight}-{room.Epoch}-{downMask}-{mask}-{Time.frameCount}.png"));
                    downMask=mask; next=Time.realtimeSinceStartup+10;
                }
                return false;
            },420);
            if(!room.Host) HeroCampTest.Input=default;
            if(camp.Phase==CampPhase.Terminal) break;
            yield return Wait("personal reward",()=>pair.Store.Current!.Open?.Phase=="reward" && JieSuan_Temp.Instance.gameObject.activeInHierarchy && !JieSuan_Temp.Instance.CantOprate);
            if(room.Host) Check(ActorContexts.Actors.All(a=>!a.Dead && a.Revival==null),"victory released both revive timers");
            var offer=pair.Store.Current!.Open!.Rewards![pair.Store.Index(pair.Local)];
            Check(JieSuan_Temp.Instance.Coins.Select(v=>int.Parse(v.text)).SequenceEqual(offer.Breakdown),"personal earned reward");
            yield return HeroTwoBattlesTest.Views(room,"earned-"+fight);
            JieSuan_Temp.Instance.Close(1);
            if(offer.Items.Length>0)
            {
                var award=AwardPanel1.Instance;
                yield return Wait("select personal item",()=>award.gameObject.activeInHierarchy && !award.CantOprate && PersonalBonusChoice.ArtReady(award) && !modal.ExistTC);
                award.Take(0);
                yield return HeroPostBattleTest.DrainChoices(room,run,sellExtras:true);
            }
        }
        yield return Wait("final page",()=>pair.Store.Current!.Final!=null && JieSuan_Final.Instance.gameObject.activeInHierarchy &&
            JieSuan_Final.Instance.GetComponent<CanvasGroup>().alpha>.95f);
        var final=pair.Store.Current!.Final!;
        Check(JieSuan_Final.Instance.TotalCoin.text==final.Credits[pair.Store.Index(pair.Local)].ToString(),"personal terminal credit");
        yield return HeroTwoBattlesTest.Views(room,"experience-final");
        var economy=pair.Store.Current!.EconomyRevision;
        yield return ConfirmFinal();
        yield return Wait("returned to room",()=>CoopSession.Hero==null && !CoopSession.Starting && pair.Ready);
        Check(room.Connected && pair.Store.Current!.Final?.Basis.Run==final.Basis.Run && pair.Store.Current.EconomyRevision==economy,
            "same room after terminal close with one payout");
        Mark("finished"+room.Host);
        yield return Wait("both returned",()=>Seen("finished"+!room.Host));
        Plugin.Log.LogInfo($"HERO CAMP PASS Experience {final.Reason} head={pair.Store.Head}");
        Application.Quit();
    }
}
