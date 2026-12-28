#if THOIFNET_TEST
using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal sealed partial class HeroTrade
{
    internal bool ReviewGreeting=>greeting && greeting!.activeInHierarchy;
    internal bool ReviewMealShaking=>Room.Host ? guestIdle=="餐盘震动" :
        localOpening!=null && Time.time-focusStart>=localOpening.Delay+.18f;
    internal object ReviewInteraction
    {
        get
        {
            var cam=Camera.main;
            var actor=Room.Host?ActorContexts.Primary:HeroDualCamp.Guest;
            var pos=Room.Host?actor?.Player.transform.position??Vector3.zero:Room.World.CampViewer;
            return new { host=Room.Host, page=displayed.ToString(), busy=BusyMask, pending,
                line=localOpening?.Greeting, bubble=ReviewGreeting, text=greetingText?greetingText!.text:null,
                cue=currentCue?.Name, healSound=currentCue?.Heal,soundPlayed,effectPlayed, pos.x,pos.y,
                cameraX=cam.transform.position.x,cameraY=cam.transform.position.y,size=cam.orthographicSize,
                control=Room.Host?!Player.InTheInteraction:HeroDualCamp.Visible, roomLocked=Run.FixedView.CampCameraLocked,
                stations=Room.World.CampStationAnimations() };
        }
    }
}

// The isolated driver pins a single award before departure. Damage, stage
// changes, reward pages and final dismissal still go through native methods.
internal static partial class HeroPhase6ObsTest
{
    private static int reviewAward;
    private static bool reviewShop;
    private static bool reviewShooting;
    private static void ReviewFocus(ref bool __result)
    {
        if (reviewShooting) __result = true;
    }

    private static IEnumerator ReviewShop(NetworkSession room,HeroRun run)
    {
        var t=run.Trade;
        var shop=ShopOut.Instance;
        int me=room.Host?1:2;
        yield return Wait("shop inventory",()=>ReviewTutorialClosed() && Time.timeScale>0 &&
            run.Camp.Phase==CampPhase.Free && (room.Host?room.RemoteReady:t.GuestInventoryReady && HeroDualCamp.Visible),25);
        run.Personal(me).局外商店教学=true;
        Mark("customer"+me);
        yield return Wait("both customers",()=>Seen("customer"+(3-me)),15);
        if(room.Host)
        {
            var boss=BaseSingleTon<Rabi.IntermissionManager>.Instance._interactableObjectDict.Values.First(n=>HeroTrade.NpcId(n)==3000);
            foreach(var actor in ActorContexts.Actors)
            {
                var pos=actor.Player.transform.position;
                pos.x=boss.transform.position.x-Mathf.Min(boss.InteractableRangeRadius*.4f,.45f*actor.Id);
                HeroPlaytestTest.At(actor,pos);
                actor.Data.局外商店教学=true;
            }
            yield return new WaitForSeconds(.4f);
            yield return Wait("customers can interact",()=>
            {
                foreach(var actor in ActorContexts.Actors)
                    using(actor.Enter())
                        if(!HeroTrade.CanApproach(actor) || HeroCamp.Target(actor,3000,true)!=boss) return false;
                return true;
            },10);
            Record("reviewBeforeShop",t.ReviewInteraction);
            boss.OnInteract();
        }
        else
        {
            yield return Wait("host greeting",()=>Seen("greeting1"),18);
            Record("reviewBeforeShop",t.ReviewInteraction);
            t.Request(TradeOp.Open,3000);
        }
        yield return Wait("owner shop greeting",()=>t.ReviewGreeting || t.LocalPage==TradePage.Outer ||
            t.LocalPage==TradePage.None && !t.Awaiting,12);
        if(t.ReviewGreeting) yield return new WaitForSeconds(.75f);
        yield return new WaitForEndOfFrame();
        Record("reviewGreeting",t.ReviewInteraction);
        HeroCampPresentationTest.Preview("shop");
        Check(t.ReviewGreeting,"shop greeting before opening");
        Mark("greeting"+me);
        yield return Wait("shop after greeting",()=>ReviewTutorialClosed() && t.LocalPage==TradePage.Outer &&
            shop.gameObject.activeInHierarchy && !shop.CantOprate && !DynamicPanel.Instance.ExistFrame,20);
        Mark("shopping"+me);
        yield return Wait("both shops",()=>ReviewTutorialClosed() && Seen("shopping"+(3-me)) && !shop.CantOprate,15);
        Record("reviewShop",t.ReviewInteraction);
        if(room.Host)
        {
            var p1=ActorContexts.Actors[0].Player.transform.position;
            var p2=ActorContexts.Actors[1].Player.transform.position;
            Record("reviewCustomers",new { first=p1.x,second=p2.x });
            Check(Mathf.Abs(p1.x-p2.x)>.9f,"shop customers separated");
        }
        shop.Hide();
        yield return Wait("shop closed",()=>!t.Awaiting && t.LocalPage==TradePage.None &&
            !shop.gameObject.activeInHierarchy && (room.Host || HeroDualCamp.Visible),15);
        yield return new WaitForSeconds(.55f);
        yield return new WaitForEndOfFrame();
        Record("reviewAfterShop",t.ReviewInteraction);
        Check(!t.ReviewGreeting && !run.Camp.Blocks(me),"customer released");
        Mark("released"+me);
        yield return Wait("both shops closed",()=>Seen("released"+(3-me)),10);
    }

    private static IEnumerator ReviewBattle(NetworkSession room, HeroRun run)
    {
        bool reimu = reviewAward == 7;
        var pair = room.Pair!;
        var actor = ActorContexts.Actors.Single();
        Check(run.Level == 5000 + reviewAward && HeroDualCombatBridge.DualActive &&
            actor.Id == (room.Host ? 1 : 2) && AudioListener.volume == 0, "isolated dual review");
        if (reimu && room.Host)
        {
            run.Shared.CurGroupIndex = 4;
            run.Shared.CurLevelIndex5 = 2;
            Check(DataMgr.Finish(), "Reimu final victory condition");
        }

        if (!room.Host)
            yield return Wait("local P2 active", () => HeroDualCombatBridge.GuestLocalCombatActive && actor.Ready, 15);
        var focus = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
        object previous = focus.GetValue(null);
        bool active = InputMgr.m_Focus;
        var end = new WaitForEndOfFrame();
        int stage = 0, sample = 0;
        float elapsed = 0, next = 0;
        bool hitRequested = false;
        string? title = null;
        float limit = Time.realtimeSinceStartup + 125;
        if (!reimu) HeroCameraObservationTest.Begin();
        try
        {
            while (run.Camp.Phase == CampPhase.Fighting)
            {
                if (Time.realtimeSinceStartup > limit) throw new TimeoutException($"Review stage {stage} timed out");
                var boss = room.Host ? Boss.Instance : null;
                int current = boss ? boss!.CurrentStageIndex + 1 : room.World.Hud.Stage;
                int count = boss ? boss!.Stages.Count : room.World.Hud.StageCount;
                bool live = !room.Host || boss && !boss!.Nexting && !boss.Closing && boss.StageDuration;
                if (current > stage && live)
                {
                    stage = current;
                    sample = 0;
                    elapsed = 0;
                    Record("reviewStage", new { stage, count, room.Host, run.Level,
                        player = actor.Player == null ? "-" : actor.Player.transform.position.ToString(),
                        rig = Player.Spine && Player.Spine.Anim ? Player.Spine.Anim.transform.position.ToString() : "-",
                        actor.Dead, actor.Destroying, hp = actor.Player == null ? -1 : actor.Player.CurHP,
                        primary = Player.Instance == actor.Player });
                }
                if (live) elapsed += Time.deltaTime;
                bool last = stage > 0 && stage == count;
                if (!actor.Dead && actor.Player)
                {
                    using (actor.Enter())
                    {
                        var player = actor.Player;
                        bool wantDamage = room.Host && (reimu ? last && elapsed > 4.5f : stage == 1);
                        if (wantDamage && !hitRequested)
                        {
                            player.InvincibleTime = 0;
                            if (!player.Invincible && !BaseSingleTon<BattleManager>.Instance.Invincible())
                            {
                                player.Hit(null, reimu ? 99 : 1, true);
                                hitRequested = true;
                                Record("reviewHit", new { stage, actor.Dead, player.CurHP, player.m_Hiting });
                            }
                        }
                        else if (!player.m_Hiting) player.InvincibleTime = 4;

                        if (!room.Host && reimu && stage == 1)
                        {
                            reviewShooting = elapsed >= .5f && elapsed < 2.2f;
                            InputMgr.m_Focus = true;
                            focus.SetValue(null, true);
                            Vector2 target = room.World.LocalBossCenter ?? (Vector2)room.World.BossPosition;
                            Vector2 center = player.PlayerShoot.ShootDataSetting.ShootCenter.position;
                            GameInput.Apply(new GameInput { MouseAim = true, MouseWorld = target,
                                Aim = reviewShooting ? (target - center).normalized : Vector2.zero,
                                Shoot = reviewShooting ? 1 : 0 });
                        }
                    }
                }
                if (room.Host && live && boss && Time.timeScale > 0 && !boss!.Die && boss.InCombat)
                {
                    float duration = reimu ? last ? 8f : stage == 3 ? 8.5f : 7f :
                        last || stage == 1 ? 12f : 1.8f;
                    if (elapsed >= duration && RouteHitReady(next))
                    {
                        next = Time.realtimeSinceStartup + 2;
                        if (!last || boss.InvincibleStage) boss.EnterNextStage();
                        else if (!boss.Invincible && boss.CurHP > 0)
                            boss.Hit(boss.CurHP * 3 + 100, 0, 999, false, type: DamageType.None);
                    }
                }
                yield return end;
                if (title == null && UIMgr.Instance.DefeatMask.isActiveAndEnabled)
                {
                    var ui = UIMgr.Instance.transform;
                    var visible = ui.Cast<Transform>().FirstOrDefault(t => t.gameObject.activeInHierarchy && t.name.Contains("决着"));
                    if (visible)
                    {
                        title = visible!.name;
                        Record("reviewGrade", new { title, room.Host, Player.AllStageNoHit, Player.HitTimes, actor.Dead });
                    }
                }
                if (!reimu || stage <= 0) continue;
                if (sample == 0 && elapsed > (stage == 1 ? .22f : 1.4f) ||
                    sample == 1 && elapsed > (stage == 1 ? 1.5f : 2.8f) ||
                    sample == 2 && elapsed > (stage == 1 ? 3f : last ? 5.2f : 6f))
                {
                    var label = $"s{stage}-{sample++}";
                    if (label == "s1-1" || last && sample == 3)
                    {
                        var p1 = PlayerMarkers.TestRenderer(1);
                        var p2 = PlayerMarkers.TestRenderer(2);
                        Record("reviewActors", new { label, room.Host, actor.Dead, actor.Destroying,
                            hp = actor.Player == null ? -1 : actor.Player.CurHP,
                            p1 = p1 && p1!.enabled ? p1.bounds.center.ToString() : "-",
                            p2 = p2 && p2!.enabled ? p2.bounds.center.ToString() : "-",
                            staticOwner = ActorContexts.Resolve(Player.StateDic[State.Static]) == actor });
                    }
                    if (stage == 1 || label is "s2-1" or "s3-2" or "s4-2" or "s5-2" || last && sample == 3)
                        HeroCampPresentationTest.Preview(label);
                }
            }
        }
        finally
        {
            reviewShooting = false;
            InputMgr.m_Focus = active;
            focus.SetValue(null, previous);
            if (!reimu) HeroCameraObservationTest.End();
        }
        Record("reviewOutcome", new { room.Host, title, actor.Dead, stage, phase = run.Camp.Phase.ToString() });
        if (reimu) yield return ReviewMenu(room, run);
        else yield return ReviewItems(room, run);
        if (!room.Host) Plugin.Instance.LeaveRoom();
        yield return Wait("review disconnect", () => CoopSession.Hero == null && !Plugin.Instance.LeavingRoom);
        yield return Wait("journal flushed", () => pair.Store.PendingWrite.IsCompletedSuccessfully);
        Complete(pair.Store);
    }

    private static IEnumerator ReviewItems(NetworkSession room, HeroRun run)
    {
        var award = AwardPanel1.Instance;
        var summary = JieSuan_Temp.Instance;
        yield return Wait("personal summary", () => summary.gameObject.activeInHierarchy &&
            !summary.CantOprate && !DynamicPanel.Instance.ExistTC, 25);
        summary.Close(1);
        yield return Wait("personal cards", () => award.gameObject.activeInHierarchy &&
            PersonalBonusChoice.ArtReady(award), 25);
        // The first-run reward tutorial is queued after the panel fades in.
        yield return new WaitForSecondsRealtime(.7f);
        yield return Wait("cards without tutorial", () => ReviewTutorialClosed() &&
            !award.CantOprate && !DynamicPanel.Instance.ExistFrame, 20);
        yield return new WaitForSecondsRealtime(.3f);
        yield return new WaitForEndOfFrame();
        HeroCampPresentationTest.Preview("cards");
        Mark("cards" + room.Host);
        yield return Wait("both cards", () => Seen("cards" + !room.Host) && !award.CantOprate, 15);
        yield return SecondBattle(room, run, campOnly:true);
        yield return CheckMealHud(room, run);
    }

    private static bool ReviewTutorialClosed()
    {
        var modal = DynamicPanel.Instance;
        if (modal.ExistTC)
        {
            foreach (var tc in UnityEngine.Object.FindObjectsByType<TC>(FindObjectsSortMode.None))
            {
                if (!tc.enabled) continue;
                if (!tc.CloseBtn || tc.CloseBtn.gameObject.activeInHierarchy) tc.CloseInternal(1);
                else tc.PageDownOrUpInternal(1);
            }
            return false;
        }
        if (!modal.ExistTeaching) return true;
        if (modal.TeachingCloseDelay <= 0) modal.CloseTeaching();
        return false;
    }

    private static IEnumerator ReviewMenu(NetworkSession room, HeroRun run)
    {
        var pair = room.Pair!;
        yield return Wait("final result", () => JieSuan_Final.m_Instance && JieSuan_Final.Instance.gameObject.activeInHierarchy &&
            JieSuan_Final.Instance.GetComponent<CanvasGroup>().alpha > .95f && pair.Store.Current?.Final != null, 25);
        Check(pair.Store.Current!.Final!.Reason == "victory", "Reimu terminal victory");
        Mark("settled" + room.Host);
        yield return Wait("both final results", () => Seen("settled" + !room.Host), 20);
        yield return ConfirmFinal();
        yield return Wait("return to native menu", () => CoopSession.Hero == null &&
            MainMenuPanel.Instance.gameObject.activeInHierarchy && !LoadingPanel.Instance.gameObject.activeInHierarchy, 40);
        var ui = UIMgr.Instance;
        var menu = MainMenuPanel.Instance;
        float start = Time.realtimeSinceStartup;
        for (int i = 0; i < 2; i++)
        {
            if (i == 1)
            {
                yield return Wait("title accepts input", () => menu.m_Step >= 0 &&
                    NativeLobbyPage.Field<float>(menu, "m_ChangeCD") <= 0 && !CoopLobbyPage.NativeModalOpen, 15);
                InputMgr.IdleTime = 0;
                if (menu.m_Step is 0 or 2) menu.Step0_1();
                yield return Wait("playable menu buttons", () => CoopLobbyTest.HeroButtonReady(menu), 15);
            }
            yield return new WaitForSecondsRealtime(i == 0 ? 1 : Mathf.Max(.4f, start + 6 - Time.realtimeSinceStartup));
            yield return new WaitForEndOfFrame();
            var camera = Camera.main;
            var anim = camera ? camera.GetComponent<Animator>() : null;
            Record("reviewMenu", new { room.Host, elapsed = Time.realtimeSinceStartup - start,
                scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name,
                menu.ShowDuration, menu.m_Step, Time.timeScale, visible = menu.gameObject.activeInHierarchy,
                usable = CoopLobbyTest.HeroButtonReady(menu),
                mask = ui.SceneMask.isActiveAndEnabled ? ui.SceneMask.color.a : 0,
                fade = ui.PanelFadeMask.isActiveAndEnabled ? ui.PanelFadeMask.color.a : 0,
                defeat = ui.DefeatMask.isActiveAndEnabled ? ui.DefeatMask.color.a : 0,
                animator = anim && anim!.isActiveAndEnabled, camera = camera ? camera.name : "-" });
            HeroCampPresentationTest.Preview("menu" + i);
        }
        yield return CoopLobbyTest.Open(menu);
        Mark("menu" + room.Host);
        yield return Wait("menu on both sides", () => Seen("menu" + !room.Host) && (!room.Host || room.CanBeginHero), 20);
        if (room.Host) room.BeginHero();
        // Let the same native dialogue driver handle the second camp opening.
        float nextProbe = 0;
        bool closedShop = false;
        yield return Wait("post-victory camp playable", () =>
        {
            var fresh = CoopSession.Hero;
            if (fresh == null || fresh == run || !fresh.CampEntered) return false;
            if (Time.realtimeSinceStartup >= nextProbe)
            {
                nextProbe = Time.realtimeSinceStartup + 5;
                var action = room.Host ? ActionManager.Instance.CurBaseAction : null;
                Record("reviewCamp", new { room.Host, fresh.Level, fresh.CampEntered, CoopSession.Starting,
                    CoopSession.Finished, CoopSession.CampOverlay, room.RemoteReady, Time.timeScale,
                    Player.PlayerCantOprate, performance = room.Host ? BaseSingleTon<Rabi.IntermissionManager>.Instance.performanceID : null,
                    action = action?.GetType().Name, step = action?._rowCfgPerformances.id,
                    state = Player.CurrentState?.State.ToString(), gm = BaseMonoSingleTon<GameManager>.Instance.CanOparte,
                    actors = ActorContexts.Actors.Select(a => new { a.Id, a.Ready, a.Initialized, a.Dead,
                        current = a.Player == Player.Instance }).ToArray(),
                    HeroModePerformance.P, HeroModePerformance.Performance, HeroDualCamp.Visible,
                    fresh.Trade.GuestInventoryReady, fresh.FixedView.CampCameraLocked, blocked = fresh.Camp.Blocks(2),
                    tc = DynamicPanel.Instance.ExistTC, teaching = DynamicPanel.Instance.ExistTeaching,
                    dialogue = DialoguePanel.Instance.gameObject.activeInHierarchy,
                    loading = LoadingPanel.Instance.gameObject.activeInHierarchy });
            }
            if (room.Host && DialoguePanel.Instance.InTheOptionsDisplay)
                DialoguePanel.Instance.SelectIndex(DialoguePanel.Instance.CurSelectIndex);
            var shop = ShopOut.m_Instance;
            if (room.Host && !closedShop && shop && shop.Next && shop.gameObject.activeInHierarchy &&
                !shop.CantOprate && !shop.HideDuration && !DynamicPanel.Instance.ExistFrame &&
                !DynamicPanel.Instance.ExistTC && !DynamicPanel.Instance.ExistTeaching && !fresh.Trade.Awaiting)
            {
                Check(fresh.Trade.LocalPage == TradePage.Outer, "intro shop bound to host");
                Record("reviewIntroShop", new { room.Host, shop.Next, shop.Queue,
                    action = ActionManager.Instance.CurBaseAction?._rowCfgPerformances.id,
                    ready = ActorContexts.Actors[1].Ready, page = fresh.Trade.LocalPage.ToString() });
                shop.Hide();
                closedShop = true;
            }
            return fresh.Level == -1 && !CoopSession.Starting && !LoadingPanel.Instance.gameObject.activeInHierarchy &&
                (room.Host ? room.RemoteReady && ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1].Ready :
                    HeroDualCamp.Visible);
        }, 80);
        yield return new WaitForSecondsRealtime(.8f);
        Record("reviewReentry", new { room.Host, actors = ActorContexts.Actors.Count, closedShop,
            state = Player.CurrentState?.State.ToString(), HeroDualCamp.Visible,
            page = CoopSession.Hero?.Trade.LocalPage.ToString(), Player.PlayerCantOprate,
            hp = ActorContexts.Actors.Select(a => a.Player.CurHP).ToArray(),
            mask = ui.SceneMask.isActiveAndEnabled ? ui.SceneMask.color.a : 0 });
        Mark("reentry" + room.Host);
        yield return Wait("both reentered", () => Seen("reentry" + !room.Host), 20);
    }
}
#endif
