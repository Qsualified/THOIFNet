using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class HeroEndgameTest
{
    private static string Mode=>Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP");
    private static bool SampleMarisa=>Wp0MeasurementTest.Scenario=="settlement" &&
        Environment.GetEnvironmentVariable("THOIFNET_WP3_HERO")=="1";

    [HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
    private static class FirstBattle
    {
        private static void Prefix()
        {
            if (AuditBattleWrites && CoopSession.Host && CoopSession.Hero is { Level: -1 } run && run.Shared.Out.Count == 0)
                UnityEngine.Random.InitState(6243);
        }

        private static void Postfix()
        {
            if(!SampleMarisa && !(Enabled && Mode=="EndEncounter")) return;
            if(!CoopSession.Host || CoopSession.Hero is not {Level:-1} run || run.Shared.Out.Count!=0) return;
            // The first normal group has a native Marisa route (award 2, task 10001).
            var award=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[2];
            var data=run.Shared;
            data.History[data.History.Count-1]=award.id;
            data.CurDataIndex=award.id;
            data.CurTaskID=award.taskID;
        }
    }
    private static bool AuditBattleWrites => Enabled && Mode == "EndBattleCut" &&
        Environment.GetEnvironmentVariable("THOIFNET_BATTLE_SAVE_AUDIT") == "after";

    [HarmonyPatch(typeof(HeroPairStore),"Write")]
    private static class BattleWrites
    {
        private static volatile bool observing;
        private static int writes;

        private static void Prefix()
        {
            if (observing) System.Threading.Interlocked.Increment(ref writes);
        }

        internal static IEnumerator Observe(NetworkSession room, HeroRun run)
        {
            if (room.Host)
                foreach (var actor in ActorContexts.Actors) actor.Player.InvincibleTime = 20;
            Mark("battle-writes-ready-" + room.Host);
            yield return Wait("matching battle sample", () => Seen("battle-writes-ready-" + !room.Host));
            string attempt = room.Pair!.Store.Current!.Open!.Attempt;
            System.Threading.Interlocked.Exchange(ref writes, 0);
            observing = true;
            try
            {
                // Exercise ten balance changes across several checkpoint intervals.
                for (int frame = 0; frame < 240; frame++)
                {
                    var input = new GameInput { MoveStick = new Vector2(frame % 60 < 30 ? 1 : -1, 0), MouseAim = true };
                    if (room.Host)
                    {
                        using var scope = ActorContexts.Actors[0].Enter();
                        GameInput.Apply(input);
                        if (frame % 24 == 0) HoreModeSettings.Instance.CoinInner++;
                    }
                    else HeroCampTest.Input = input;
                    yield return null;
                }
            }
            finally
            {
                observing = false;
                HeroCampTest.Input = default;
            }
            if (room.Host)
                Check(System.Threading.Volatile.Read(ref writes) == 0, "no checkpoint writes during combat");
            Check(room.World.Hud.Ready && run.Camp.Phase == CampPhase.Fighting &&
                room.Pair.Store.Current?.Open?.Attempt == attempt, "same attempt throughout combat sample");
            Mark("battle-writes-done-" + room.Host);
            yield return Wait("both battle samples", () => Seen("battle-writes-done-" + !room.Host));
        }
    }

    [HarmonyPatch(typeof(HeroEndgame),nameof(HeroEndgame.Snapshot))]
    private static class PersonalBattleCoins
    {
        private static void Prefix()
        {
            if(!Enabled || Mode is not ("EndRetry" or "EndHidden")) return;
            foreach(var a in ActorContexts.Actors)
            {
                a.Data.CoinInner=a.Id*11; a.Data.CoinTotal=a.Id*51;
                using(a.Enter())
                {
                    a.Player.SnowflakeFragment=a.Id;
                    a.Data.HeroLevel=a.Id==1?2:a.Player.MaxLevel;
                    a.Data.HeroExp=a.Id==1?5:19;
                }
            }
        }
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DG.Tweening.Tween,string> tweenOrigins=new();
    [HarmonyPatch]
    private static class TraceTweenOrigin
    {
        private static System.Reflection.MethodBase TargetMethod()=>AccessTools.Method(typeof(DG.Tweening.Tween).Assembly.GetType("DG.Tweening.Core.TweenManager"),"AddActiveTween");
        private static void Prefix(DG.Tweening.Tween t)
        {
            if(!Enabled || Mode!="EndRetry" || !CoopSession.Host || CoopSession.Hero?.Camp.Phase!=CampPhase.Retrying) return;
            var stack=new System.Diagnostics.StackTrace().GetFrames().Select(f=>f.GetMethod())
                .Where(m=>m.DeclaringType?.Assembly==typeof(Player).Assembly || m.DeclaringType?.Assembly==typeof(DG.Tweening.Tween).Assembly)
                .Take(14).Select(m=>m.DeclaringType!.Name+"."+m.Name);
            tweenOrigins.Remove(t); tweenOrigins.Add(t,string.Join(" <- ",stack));
        }
    }
    [HarmonyPatch(typeof(DG.Tweening.Core.Debugger),nameof(DG.Tweening.Core.Debugger.LogSafeModeCapturedError))]
    private static class TraceTweenWarning
    {
        private static void Prefix(DG.Tweening.Tween t)
        {
            if(!Enabled || Mode!="EndRetry" || t==null) return;
            var getter=AccessTools.Field(t.GetType(),"getter")?.GetValue(t) as Delegate;
            tweenOrigins.TryGetValue(t,out var source);
            Plugin.Log.LogInfo($"S7 tween frame={Time.frameCount} phase={CoopSession.Hero?.Camp.Phase} target={t.target?.GetType().FullName} getter={getter?.Method.DeclaringType?.FullName}.{getter?.Method.Name} created={source}");
        }
    }
    // Use the game's own pool and callback, but advance its timer only after returning to camp.
    private static PETimer DeferAudioRecycle(AudioSource source)
    {
        var method=typeof(AudioMgr).GetNestedTypes(System.Reflection.BindingFlags.NonPublic)
            .SelectMany(type=>AccessTools.GetDeclaredMethods(type))
            .Single(m=>m.Name.StartsWith("<LoadAudios>b__",StringComparison.Ordinal));
        var closure=Activator.CreateInstance(method.DeclaringType!,true);
        AccessTools.Field(method.DeclaringType,"type").SetValue(closure,AudioMgr.AudioType.EnemyAttack);
        AccessTools.Field(method.DeclaringType,"audio").SetValue(closure,source);
        var timer=new PETimer();
        timer.AddTimeTask((Action<int>)Delegate.CreateDelegate(typeof(Action<int>),closure,method),0);
        return timer;
    }

    private static PatrolMoveAI? previousAi;
    [HarmonyPatch(typeof(BattleManager),"Again")]
    private static class RetryAiOrder
    {
        [HarmonyPriority(Priority.Last)]
        private static void Prefix()
        {
            if(!Enabled || Mode!="EndRetry" || !CoopSession.Host) return;
            Check(previousAi && !previousAi!.gameObject.activeInHierarchy,"old encounter AI inactive before native Again clears targets");
            Plugin.Log.LogInfo($"S6 old AI stopped id={previousAi!.GetInstanceID()} frame={Time.frameCount}");
        }
    }
    [HarmonyPatch(typeof(HeroCamp),nameof(HeroCamp.StartBattleScene))]
    private static class RetryEncounter
    {
        private static void Prefix(HeroRun run)
        {
            if(Enabled && Mode is "EndRetry" or "EndEncounter") run.Shared.CurData3=1;
        }
    }
    [HarmonyPatch(typeof(HeroCamp),nameof(HeroCamp.Commit))]
    private static class HiddenDeparture
    {
        private static void Prefix()
        {
            if(!Enabled) return;
            if(Mode is "EndRetry" or "EndEncounter")
            {
                var d=CoopSession.Hero!.Shared;
                d.CurTaskID=10001;
                if(HeroEffectMatrixTest.Active) HeroEffectMatrixTest.Prepare(CoopSession.Hero!);
                return;
            }
            if(Mode is not ("EndHidden" or "EndHiddenCut" or "EndIntroCut")) return;
            var shared=CoopSession.Hero!.Shared;
            shared.CurTaskID=13000; shared.CurDataIndex=16; shared.HasReiSen=true;
        }
    }
    [HarmonyPatch(typeof(HeroEndgame),nameof(HeroEndgame.Settle))]
    private static class HoldDecision
    {
        private static bool Prefix()=>!Enabled || (Mode switch
        {
            "EndCrash"=>false,
            "EndHostCrash"=>NetworkSession.Instance!.Pair!.Ready,
            _=>true
        });
    }

    [HarmonyPatch(typeof(NetworkSession),nameof(NetworkSession.SendWritten))]
    private static class WithholdFinal
    {
        internal static bool Dropped;
        private static bool Prefix(NetworkSession __instance,Message type)
        {
            if(!Enabled || __instance.Pair?.Store?.Current?.Final==null) return true;
            if(Mode=="EndWin" && !Wp0MeasurementTest.Enabled && !__instance.Host && type==Message.PairAck && !Dropped)
            {
                Dropped=true;
                Plugin.Log.LogInfo("S6 deliberately dropped the guest final acknowledgement");
                return false;
            }
            return Mode!="EndHostCrash" || !__instance.Host || type is not (Message.PairRecord or Message.PairEnd or Message.HeroTerminal);
        }
    }

    internal static IEnumerator Run(NetworkSession room)
    {
        var pair=room.Pair!;
        var originalSlot=BaseSingleTon<SaveManager>.Instance.CurSave1Data;
        GameObject? beforeRetryRoot=null;
        long retryHitsBefore=0;
        if(Mode=="EndHazards")
        {
            var paths=Addressables.ResourceLocators.SelectMany(locator=>locator.Keys).OfType<string>()
                .Where(k=>k.StartsWith("Assets/",StringComparison.Ordinal) && k.EndsWith(".prefab",StringComparison.Ordinal))
                .Distinct().OrderBy(k=>k,StringComparer.Ordinal).ToArray();
            Check(paths.Length>0,"loaded native prefab catalog");
            AsyncOperationHandle<GameObject> previous=default;
            int checkedPrefabs=0, found=0;
            for(int i=room.Host?0:1;i<paths.Length;i+=2)
            {
                var handle=Addressables.LoadAssetAsync<GameObject>(paths[i]);
                yield return handle;
                if(handle.Status!=AsyncOperationStatus.Succeeded) throw handle.OperationException;
                foreach(var collider in handle.Result.GetComponentsInChildren<Collider2D>(true))
                {
                    if(!collider.CompareTag("秒杀")) continue;
                    found++;
                    Plugin.Log.LogInfo($"S6 native instant-death prefab {paths[i]} object={collider.name}");
                }
                if(previous.IsValid()) Addressables.Release(previous);
                previous=handle; checkedPrefabs++;
                if(checkedPrefabs%250==0) Plugin.Log.LogInfo($"S6 prefab scan {checkedPrefabs} / {paths.Length}");
            }
            Addressables.Release(previous);
            Plugin.Log.LogInfo($"S6 native prefab catalog total={paths.Length} inspected={checkedPrefabs} taggedColliders={found}");
            Mark("hazards-"+room.Host);
            yield return Wait("both prefab scans",()=>Seen("hazards-"+!room.Host),400);
            Plugin.Log.LogInfo("HERO CAMP PASS EndHazards"); Application.Quit(); yield break;
        }
        if(Mode=="EndRecover")
        {
            var recovered=pair.Store.Current!.Final!;
            var previous=Newtonsoft.Json.JsonConvert.DeserializeObject<HeroPairCommit>(pair.Store.Lines[pair.Store.Lines.Count-2].Substring(65))!;
            for(int i=0;i<2;i++)
            {
                var meta=pair.Store.Current!.Players[i]; var expected=recovered.Basis.Ending!;
                Check(meta.Coins==previous.Players[i].Coins+recovered.Credits[i] &&
                    expected.Heat.All(h=>meta.Hots.Count(id=>id==h.Id)==1 && (!h.First[i] || h.Items.All(id=>meta.Owned.Contains(id)))),
                    "durable personal final coins and first heat grants "+i);
            }
            Check(recovered.Reason=="victory" && recovered.Basis.Authority!=pair.Local==room.Host &&
                pair.Store.Applied("decide/"+recovered.Basis.Run) && pair.Store.Applied("end/"+recovered.Basis.Run) &&
                pair.Store.Current.Players.All(p=>p.Completions==1),"swapped host recovered decided victory exactly once");
            Mark("recovered"+room.Host);
            yield return Wait("both recovered",()=>Seen("recovered"+!room.Host));
            Plugin.Log.LogInfo("HERO CAMP PASS EndRecover "+pair.Store.Head);
            Application.Quit(); yield break;
        }
        if(Mode=="EndEmpty")
        {
            var settings=BaseSingleTon<SaveManager>.Instance.SettingData;
            var menu=MainMenuPanel.Instance;
            Check(!DataMgr.UnlockHeroMode(),"fresh isolated story has no hero unlock");
            yield return Wait("menu available",()=>Plugin.Instance.LobbyAvailable && menu.m_Step==0 &&
                NativeLobbyPage.Field<float>(menu,"m_ChangeCD")<=0);
            menu.Step0_1();
            var button=menu.MainBtnList2[2];
            var prompt=DynamicPanel.Instance;
            yield return Wait("room entry visible while locked",()=>button.gameObject.activeInHierarchy && prompt.EnterCD<=0);
            button.Click();
            yield return Wait("room visible",()=>CoopLobbyPage.Instance?.Built==true);
            Check(!prompt.ExistFrame && !CoopSession.Active,"opening the room does not start a run");
            if(room.Host)
            {
                settings.更新提示教学=true;
                settings.UnlockHeroMode=true;
            }
            yield return Wait("hero ready available",()=>room.CanToggleLobbyReady && !CoopLobbyPage.NativeModalOpen && prompt.BtnClickCD<=0);
            room.ToggleLobbyReady();
            yield return Wait("personal story warning",()=>prompt.Comfirm.activeInHierarchy && prompt.Comfirm.transform.localScale.x>=.99f);
            Check(prompt.ComfirmTip.transId==100039 && !settings.HeroModeJuTouTip,"personal pair warning preserves the solo setting");
            prompt.ComfrimYesBtn.onClick.Invoke();
        }
        else if(room.Host) { yield return Wait("hero entry ready",()=>room.CanBeginHero); room.BeginHero(); }
        yield return Wait("actors",()=>CoopSession.Hero?.CampEntered==true && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && (!room.Host || room.RemoteReady && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready));
        var run=CoopSession.Hero!;
        var camp=run.Camp;
        string runId=pair.Store.Current!.Open!.Run;
        var openingData=run.Personal(room.Host?1:2);
        var openingResult=(openingData.结束过一轮转斗,openingData.勇者模式胜利);
        Mark("camp-actors-"+room.Host);
        yield return Wait("both native camp actors ready",()=>Seen("camp-actors-"+!room.Host));
        if(Mode=="EndEmpty")
        {
            var saves=BaseSingleTon<SaveManager>.Instance;
            string savePath=Path.Combine(Plugin.SaveDirectory,"Save3.xml");
            var before=File.ReadAllBytes(savePath);
            AccessTools.Method(typeof(SaveManager),"WriteCurrentSave3Field").Invoke(saves,new object[]{"DefaultBGM","coop-save-probe"});
            Check(before.SequenceEqual(File.ReadAllBytes(savePath)),"co-op blocks standalone Save3 field writes");
            if(!room.Host)
            {
                var data=saves.CurSave1Data.Data;
                data.上一轮自杀的营地=-1;
                var openHead=pair.Store.Head;
                PausePanel.Instance.立即结算();
                yield return Wait("abandon cancel button",()=>DynamicPanel.Instance.ComfirmNoBtn.isActiveAndEnabled);
                DynamicPanel.Instance.ComfirmNoBtn.onClick.Invoke();
                yield return Wait("abandon dialog closed",()=>!DynamicPanel.Instance.ExistFrame && DynamicPanel.Instance.BtnClickCD<=0);
                Check(data.上一轮自杀的营地==-1 && pair.Store.Head==openHead && pair.Store.Current!.Open!.Ending==null,
                    "cancel leaves camp and pair progress unchanged");
                PausePanel.Instance.立即结算();
                yield return Wait("original abandon confirmation",()=>DynamicPanel.Instance.ComfrimYesBtn.isActiveAndEnabled);
                DynamicPanel.Instance.ComfrimYesBtn.onClick.Invoke();
            }
        }
        else if(Mode=="EndSettings")
        {
            var panel=PausePanel.Instance;
            if(room.Host)
            {
                AccessTools.Method(typeof(InputMgr),"ChangeAction").Invoke(MonoSingleton<InputMgr>.Instance,new object?[]{null});
                yield return Wait("camp ESC gate",()=>Player.CanOpenPause && Player.Instance.CanOpenPauseTime<0 && Player.Instance.CanOpenPausePanel() && Time.timeScale==1 && DynamicPanel.Instance.EnterCD<=0);
                yield return ConsolidationTest.Esc();
            }
            yield return Wait("native camp pause",()=>panel.gameObject.activeInHierarchy && Plugin.Instance.Paused);
            if(room.Host)
            {
                yield return Wait("native pause operable",()=>CoopHostPauseDelayShow.ContinueOperable(panel) && DynamicPanel.Instance.EnterCD<=0);
                panel.Page1Btns[2].OnClick();
                var page=AccessTools.FieldRefAccess<PausePanel,int>("m_PageIndex");
                yield return Wait("camp native settings",()=>page(panel)==2);
                yield return new WaitForSecondsRealtime(.6f);
                var tips=panel.GetComponentsInChildren<KeyTip>(true).Where(CoopPauseSettingsTip.Matches).ToList();
                Plugin.Log.LogInfo($"S6 camp settings keyboard={InputMgr.IsKeyboard} tips={tips.Count} active={string.Join(",",tips.Select(t=>t.GetComponent<TransImage>().isActiveAndEnabled))}");
                Check(InputMgr.IsKeyboard && tips.Count>0 && tips.All(t=>!t.GetComponent<TransImage>().isActiveAndEnabled),"camp keyboard unbound hint");
                InputMgr.EastD?.Invoke(1);
                yield return Wait("return from settings",()=>page(panel)==1 && CoopHostPauseDelayShow.ContinueOperable(panel));
                yield return new WaitForSecondsRealtime(.6f);
                panel.Page1Btns[0].OnClick();
            }
            yield return Wait("both clocks resumed",()=>!panel.gameObject.activeInHierarchy && !Plugin.Instance.Paused && Time.timeScale==1);
            Mark("resumed-"+room.Host);
            yield return Wait("both observed resumed clocks",()=>Seen("resumed-"+!room.Host));
            if(!room.Host) run.Endgame.Abandon(run);
        }
        else
        {
            if (AuditBattleWrites)
                yield return Wait("actors", () => !DynamicPanel.Instance.ExistTC && !DynamicPanel.Instance.ExistTeaching &&
                    !DynamicPanel.Instance.ExistFrame && !DialogueMgr.Instance.isActiveAndEnabled);
            if(room.Host)
            {
                run.Personal(2).CurSp1[0]=20;
                if(Mode=="EndDeath") run.Personal(2).CurProp1[0]=114;
                run.Personal(1).CurSp1[1]=21; run.Personal(2).CurSp1[1]=22;
                run.Shared.重开次数=1;
                var lift=UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None).Single(n=>(int)n.enumInteractableObject==4003);
                foreach(var actor in ActorContexts.Actors) actor.Player.transform.position=lift.transform.position;
                Mark("lift");
            }
            yield return Wait("lift",()=>Seen("lift"));
            camp.Local(CampAction.Wait);
            yield return Wait("select",()=>camp.Selecting && (!room.Host || LevelSelected.Instance.gameObject.activeInHierarchy &&
                !LevelSelected.Instance.HideDuration && !LevelSelected.Instance.CantOprate && !DynamicPanel.Instance.ExistTC &&
                !DynamicPanel.Instance.ExistTeaching && LevelSelected.Instance.GetComponent<CanvasGroup>().alpha>.95f));
            if(room.Host)
            {
                LevelSelected.Instance.Depart();
                if(DynamicPanel.Instance.ExistFrame && camp.Selecting) DynamicPanel.Instance.ComfirmNoBtn.onClick.Invoke();
            }
            if(Mode=="EndIntroCut")
            {
                if(room.Host)
                {
                    yield return Wait("native hidden opening action",()=>camp.Phase==CampPhase.Loading &&
                        ActionManager.Instance.CurBaseAction?._rowCfgPerformances.id is >=9900101 and <=9900127);
                    Mark("hidden-action-started");
                }
                else
                {
                    yield return Wait("host opening action",()=>Seen("hidden-action-started"));
                    Plugin.Instance.LeaveRoom();
                }
                yield return Wait("disconnect during native opening",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
                yield return Reconcile(room,runId,"failure");
                Plugin.Log.LogInfo("HERO CAMP PASS EndIntroCut"); Application.Quit(); yield break;
            }
            yield return Wait("battle playable",()=>camp.Phase==CampPhase.Fighting && room.World.Hud.Ready && room.World.Hud.BossMax>0,
                Mode is "EndHidden" or "EndHiddenCut" ? 220 : 100);
            if(SampleMarisa)
            {
                if(room.Host)
                {
                    foreach(var actor in ActorContexts.Actors) using(actor.Enter()) actor.Player.InvincibleTime=99999;
                    Plugin.Log.LogInfo($"WP3 Hero combat level={run.Level} Boss={Boss.Instance.name}");
                }
                Mark("wp3-hero-combat-"+room.Host);
                yield return Wait("both peers ready for WP3 Hero combat",()=>Seen("wp3-hero-combat-"+!room.Host));
                Wp0MeasurementTest.Mark("dense-hero.start");
                yield return new WaitForSecondsRealtime(18);
                Wp0MeasurementTest.Mark("dense-hero.ready");
                Mark("wp3-hero-sampled-"+room.Host);
                yield return Wait("both peers sampled WP3 Hero combat",()=>Seen("wp3-hero-sampled-"+!room.Host));
            }
            if(room.Host)
            {
                var hazards=UnityEngine.Object.FindObjectsByType<Collider2D>(FindObjectsInactive.Include,FindObjectsSortMode.None)
                    .Where(c=>c.CompareTag("秒杀")).ToArray();
                Plugin.Log.LogInfo($"S6 scene {run.Level} native instant-death colliders count={hazards.Length} names={string.Join(",",hazards.Select(c=>c.name))}");
                var hazard=hazards.FirstOrDefault(c=>c.isActiveAndEnabled);
                // R19 called the receiver directly. When the scene has no lethal zone,
                // exercise Unity's physical enter/stay and re-entry separately.
                CircleCollider2D? controlled=null;
                if(!hazard && Mode=="EndDeath")
                {
                    var zone=new GameObject("Test-only instant-death contact") {tag="秒杀"};
                    controlled=zone.AddComponent<CircleCollider2D>();
                    controlled.enabled=false; controlled.isTrigger=true; controlled.radius=.12f;
                    hazard=controlled;
                    ActorContexts.Actors[0].Player.InvincibleTime=120;
                }
                if(hazard && Mode is "EndDeath" or "EndHidden")
                {
                    var target=ActorContexts.Actors[1];
                    for(int contact=0;contact<2;contact++)
                    {
                        using(target.Enter())
                        {
                            target.Player.Invincible=false; target.Player.InvincibleTime=target.Player.SpecialInvincibleTime=0;
                            if(controlled)
                            {
                                controlled!.transform.position=Player.Heart.position;
                                controlled.enabled=true;
                            }
                            else Player.Rigidbody2D.MovePosition(hazard!.bounds.center);
                        }
                        yield return Wait("native physical instant-death contact",()=>target.Dead);
                        if(controlled) controlled!.enabled=false;
                        Check(!ActorContexts.Actors[0].Dead,"contact downed only P2");
                        yield return Wait("native contact recovered",()=>!target.Dead);
                    }
                    Check(target.Player.CurHP==1,controlled?"two physics contacts with test-only trigger after revival":
                        "two contacts with the original scene collider after revival");
                    if(controlled) UnityEngine.Object.Destroy(controlled!.gameObject);
                }
            }
            if(Mode=="EndEncounter")
            {
                if(room.Host)
                {
                    yield return Wait("original encounter before return",()=>(previousAi=UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>())!=null);
                    Plugin.Log.LogInfo($"S6 encounter leaving battle id={previousAi!.GetInstanceID()} frame={Time.frameCount}");
                    float nextHit=Time.realtimeSinceStartup+2, deadline=nextHit+150;
                    while(camp.Phase==CampPhase.Fighting)
                    {
                        foreach(var a in ActorContexts.Actors)
                            using(a.Enter()) a.Player.InvincibleTime=3;
                        var boss=Boss.Instance;
                        if(Time.realtimeSinceStartup>deadline) throw new TimeoutException("native encounter victory");
                        if(boss && boss.InCombat && !boss.Invincible && !boss.InvincibleStage && boss.CurHP>0 &&
                            Time.timeScale>0 && RouteHitReady(nextHit))
                        {
                            nextHit=Time.realtimeSinceStartup+2;
                            boss.Hit(boss.CurHP*3+100,0,999,false,type:DamageType.None);
                        }
                        yield return null;
                    }
                }
                yield return Wait("ordinary victory with encounter",()=>camp.Phase==CampPhase.Rewards && pair.Store.Current!.Open?.Phase=="reward",180);
                var battleScene=run.Scene;
                PETimer? recycle=null;
                AudioSource? sound=null;
                if(room.Host)
                {
                    sound=AudioMgr.PlaySound(EnumBind.BossStageFinish,AudioMgr.AudioType.EnemyAttack,false,true);
                    yield return Wait("native sound loaded before return",()=>sound && sound.clip,12);
                    Check(AudioMgr.m_EnemyAttackAudios.Contains(sound),"native battle sound in active list");
                    recycle=DeferAudioRecycle(sound);
                }
                var offer=pair.Store.Current!.Open!.Rewards![pair.Store.Index(pair.Local)];
                var summary=JieSuan_Temp.Instance;
                yield return Wait("encounter reward summary",()=>summary.gameObject.activeInHierarchy && !summary.CantOprate);
                Check(summary.Coins.Select(t=>int.Parse(t.text)).SequenceEqual(offer.Breakdown),"encounter reward matches local victory");
                summary.Close(1);
                if(offer.Items.Length>0)
                {
                    var award=AwardPanel1.Instance;
                    yield return Wait("encounter reward choices",()=>award.gameObject.activeInHierarchy &&
                        !award.CantOprate && PersonalBonusChoice.ArtReady(award));
                    yield return SubmitRouteReward(room,run,-1);
                }
                yield return Wait("actors",()=>run.Level==-1 && run.CampEntered && !CoopSession.Starting &&
                    !LoadingPanel.Instance.gameObject.activeInHierarchy && pair.Store.Current!.Open?.Phase=="camp");
                Check(pair.Store.Current!.Open!.Scores.All(s=>s.History.Length==1 && s.History[0].Level==2),
                    "one Marisa victory each after encounter");
                if(room.Host)
                {
                    Check(!previousAi && !UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>(),
                        "normal scene transition destroyed the old chasing spirit");
                    Check(run.Scene!=battleScene && sound && AudioMgr.m_EnemyAttackAudios.Contains(sound!),
                        "pending sound crossed scene boundary");
                    recycle!.Update();
                    Check(sound && sound!.mute && !sound.clip && !AudioMgr.m_EnemyAttackAudios.Contains(sound),
                        "native sound returned to pool after scene change");
                }
                Mark("encounter-camp-"+room.Host);
                yield return Wait("both returned from encounter",()=>Seen("encounter-camp-"+!room.Host));
                if(!room.Host) Plugin.Instance.LeaveRoom();
                yield return Wait("ordinary camp disconnect",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
                yield return Reconcile(room,runId,"abandon");
                Plugin.Log.LogInfo("HERO CAMP PASS EndEncounter"); Application.Quit(); yield break;
            }
            if(Mode is "EndCrash" or "EndWin" or "EndHostCrash")
            {
                if(room.Host)
                {
                    run.Shared.CurGroupIndex=4; run.Shared.CurLevelIndex5=2;
                    run.Shared.CoinTotal=49; run.Personal(2).CoinTotal=101;
                    var heat=BaseSingleTon<ConfigManager>.Instance.cfgHot.AllConfigs.Where(h=>h.firstAward2>0)
                        .OrderByDescending(h=>h.firstAward1?.Any()==true).First();
                    var veteran=HeroPairSession.Native(run.Personal(2));
                    veteran.Hots=veteran.Hots.Append(heat.id).ToArray();
                    pair.SavePurchase(runId+"/test-previous-heat",2,veteran);
                    run.Shared.CurHots.Clear(); run.Shared.CurHots.Add(heat);
                    Check(DataMgr.Finish(),"native final condition");
                    if(Mode=="EndWin")
                    {
                        foreach(var owner in ActorContexts.Actors) owner.Player.DieFun();
                        run.Endgame.ResolveDown(run);
                        Check(camp.Phase==CampPhase.Fighting && run.Endgame.TeamDown,"same-frame team defeat waits for victory");
                    }
                    Wp0MeasurementTest.Mark("settlement.start");
                    BaseSingleTon<BattleManager>.Instance.HeroModeBattleAfter();
                }
                if(Mode=="EndWin") goto Terminal;
                if(Mode=="EndHostCrash")
                {
                    yield return Wait("only original host applied victory",()=>pair.PendingWrite.IsCompletedSuccessfully &&
                        (room.Host ? pair.Store.Current!.Final?.Reason=="victory" : pair.Store.Current!.Open?.Ending?.Reason=="victory"));
                    Plugin.Log.LogInfo("S6 HOST CRASH ARMED "+pair.Store.Head);
                    if(room.Host) yield break;
                    yield return Wait("old host lost without callback",()=>!room.Connected && CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
                    Check(pair.Store.Current!.Pending?.Reason=="victory" && pair.Store.Current.Final==null,"disconnected guest kept decided amount pending");
                    Plugin.Log.LogInfo("HERO CAMP PASS pending after host crash"); Application.Quit(); yield break;
                }
                yield return Wait("decision before credit",()=>pair.PendingWrite.IsCompletedSuccessfully && pair.Store.Current!.Open?.Ending?.Reason=="victory");
                Check(pair.Store.Current!.Players.All(p=>p.Completions==0) && pair.Store.Current.Final==null,"won before payout");
                Plugin.Log.LogInfo("S6 DECISION CRASH ARMED "+pair.Store.Head);
                yield break;
            }
            bool hidden=Mode is "EndHidden" or "EndHiddenCut";
            if(hidden)
            {
                Check(run.Level==5202,"actual hidden battle");
                if(room.Host) { run.Shared.重开次数=0; camp.Publish(); }
                yield return Wait("hidden allowance",()=>run.Shared.重开次数==0);
            }
            if(Mode is "EndBattleCut" or "EndHiddenCut")
            {
                Check(run.Endgame.CanRetry(run),"retry available at battle disconnect");
                if (AuditBattleWrites) yield return BattleWrites.Observe(room,run);
                if(room.Host)
                {
                    run.Shared.CoinInner=7; run.Shared.CoinTotal=51;
                    run.Personal(2).CoinInner=3; run.Personal(2).CoinTotal=107;
                    if (!AuditBattleWrites) room.CaptureHero(run);
                    Mark("cut-live-scores");
                }
                if (AuditBattleWrites) yield return Wait("live economic basis",()=>Seen("cut-live-scores"));
                else yield return Wait("cut economic basis",()=>pair.Store.Current!.Open!.Scores[pair.Owner(2)].CoinTotal==107);
                if(!room.Host) Plugin.Instance.LeaveRoom();
                yield return Wait("cut cleanup",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
                yield return Reconcile(room,runId,"failure");
                if(room.Host) Check(pair.Store.Current!.Final!.Credits[pair.Owner(1)]==1 &&
                    pair.Store.Current.Final.Credits[pair.Owner(2)]==2,"battle cut credited personal totals once");
                Plugin.Log.LogInfo("HERO CAMP PASS "+Mode); Application.Quit(); yield break;
            }
            if(Mode=="EndPauseCut")
            {
                if(room.Host)
                {
                    var survivor=ActorContexts.Actors[0]; var down=ActorContexts.Actors[1];
                    survivor.Player.InvincibleTime=60; down.Player.DieFun();
                    yield return new WaitForSecondsRealtime(12);
                    Plugin.Instance.OpenPause();
                    yield return new WaitForSecondsRealtime(4);
                    Check(down.Dead && down.Revival!=null && Plugin.Instance.Paused,"paused outstanding revival at disconnect");
                    Mark("cut-due");
                }
                yield return Wait("cut while revival is due",()=>Seen("cut-due") && Plugin.Instance.Paused);
                if(!room.Host) Plugin.Instance.LeaveRoom();
                yield return Wait("ended while paused",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
                Check(ReferenceEquals(originalSlot,BaseSingleTon<SaveManager>.Instance.CurSave1Data) &&
                    !Plugin.Instance.Paused && Time.timeScale==1 && ActorContexts.Actors.Count==0,"pause, owner and elapsed revival released");
                yield return Reconcile(room,runId,"failure");
                Plugin.Log.LogInfo("HERO CAMP PASS EndPauseCut"); Application.Quit(); yield break;
            }
            if(Mode=="EndRetryCut")
            {
                if(room.Host)
                {
                    run.Shared.重开次数=1;
                    ActorContexts.Actors[0].Player.DieFun();
                    ActorContexts.Actors[1].Player.DieFun();
                }
                yield return Wait("same scene retry started",()=>camp.Phase==CampPhase.Retrying);
                if(!room.Host) Plugin.Instance.LeaveRoom();
                yield return Wait("disconnect during shared retry",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
                Check(ReferenceEquals(originalSlot,BaseSingleTon<SaveManager>.Instance.CurSave1Data) && ActorContexts.Actors.Count==0,
                    "no residual owner after interruption of native retry");
                yield return Reconcile(room,runId,"failure");
                Plugin.Log.LogInfo("HERO CAMP PASS EndRetryCut"); Application.Quit(); yield break;
            }
            if(Mode=="EndDeath")
            {
                if(room.Host)
                {
                    var a=ActorContexts.Actors[0]; var b=ActorContexts.Actors[1];
                    a.Player.InvincibleTime=120;
                    using(b.Enter())
                    {
                        b.Player.Invincible=false; b.Player.InvincibleTime=0; b.Player.SpecialInvincibleTime=0;
                        Plugin.Log.LogInfo($"S6 native lifeline inventory={string.Join(",",b.Data.CurKnapsack.Select(p=>p.ID))} equipped={string.Join(",",b.Data.CurEquipProps.Select(p=>p.ID))} buff40={b.Player.BuffContainer.BuffDictContainsKey(40)}");
                        Check(b.Player.BuffContainer.BuffDictContainsKey(40),"native 114 buff applied at player initialization");
                        ToolFun.ExecuteEvents("【消耗血量，99】");
                    }
                    yield return Wait("owner native lifeline",()=>b.Data.复活次数>0 && !b.Player.复活中);
                    Check(!b.Dead && !b.LifelineAvailable && a.LifelineAvailable && a.Data.复活次数==0,"native lifeline belonged only to P2");
                    using(b.Enter())
                    {
                        b.Player.Invincible=false; b.Player.InvincibleTime=0; b.Player.SpecialInvincibleTime=0;
                        b.Player.Hit(damage:99,s:true);
                    }
                    yield return Wait("ordinary native lethal hit",()=>b.Dead);
                    var survivor=a.Player.CurHP;
                    int fragments=b.Player.SnowflakeFragment;
                    int lowHpEvents=0, survivorEvents=0;
                    void OnOwnerLow(object[] args) { if((Player)args[0]==b.Player) lowHpEvents++; }
                    void OnSurvivorLow(object[] args) { if((Player)args[0]==a.Player) survivorEvents++; }
                    var events=BaseSingleTon<EventManager>.Instance;
                    using(a.Enter()) events.RegisterEvent(EventId.HpEqual1,OnSurvivorLow);
                    using(b.Enter()) events.RegisterEvent(EventId.HpEqual1,OnOwnerLow);
                    b.Data.勇者模式禁疗=1; b.Player.DoubleCure=1;
                    Plugin.Log.LogInfo($"S6 before cooperative revival hp={b.Player.CurHP} fragment={fragments}");
                    yield return new WaitForSecondsRealtime(12);
                    Plugin.Instance.OpenPause();
                    yield return new WaitForSecondsRealtime(4);
                    Check(b.Dead && b.Revival!=null && Time.timeScale==0,"deadline held during pause");
                    Plugin.Instance.ClosePause();
                    yield return Wait("revival after resume",()=>!b.Dead);
                    Check(b.Player.CurHP==1 && a.Player.CurHP==survivor && a.LifelineAvailable,"resume revived only P2");
                    Plugin.Log.LogInfo($"S6 after cooperative revival hp={b.Player.CurHP} fragments={b.Player.SnowflakeFragment} individualLifeline={b.Data.复活次数}");
                    using(a.Enter()) events.UnRegisterEvent(EventId.HpEqual1,OnSurvivorLow);
                    using(b.Enter()) events.UnRegisterEvent(EventId.HpEqual1,OnOwnerLow);
                    Check(lowHpEvents==1 && survivorEvents==0,"cooperative one-HP event only for revived owner");
                    using(a.Enter()) ToolFun.ExecuteEvents("【消耗血量，99】");
                    Check(a.Dead && !b.Dead,"direct HP cost scoped to P1");
                    run.Shared.重开次数=0; b.Player.San值=100;
                }
                goto Terminal;
            }
            if(Mode=="EndRetry" && room.Host)
            {
                yield return Wait("native encounter before same scene retry",()=>
                    (previousAi=UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>())!=null);
                Plugin.Log.LogInfo($"S6 before retry encounter={run.Shared.CurData3} ai={previousAi!.name} frame={Time.frameCount}");
            }
            var equipped=ActorContexts.Actors.Select(actor=>actor.Data.CurEquipProps.Concat(actor.Data.CurEquipSpellCards)
                .Select(p=>(p.ID,p.UniqueID,InBag:actor.Data.CurKnapsack.Contains(p))).ToArray()).ToArray();
            uint epoch=room.Epoch;
            if(room.Host)
            {
                run.Shared.重开次数=hidden?0:1;
                foreach(var actor in ActorContexts.Actors) actor.Player.InvincibleTime=120;
                if(HeroEffectMatrixTest.Active) HeroEffectMatrixTest.Verify(run,"battle");
                ActorContexts.Actors[1].Player.San值=100;
                Check(ActorContexts.Actors[1].Dead && !ActorContexts.Actors[0].Dead,"native SAN death scoped to P2");
            }
            yield return Wait("down HUD",()=>room.World.Hud.Players[1].Dead && room.World.Hud.Players[1].Hp==0);
            yield return new WaitForSecondsRealtime(.25f);
            if(!room.Host) Check(CoopHud.HealthRoot!.Cast<Transform>().All(t=>!t.gameObject.activeSelf),"native guest has zero visible health cells");
            yield return HeroTwoBattlesTest.Views(room,"down");
            yield return Wait("personal revive",()=>!room.Host || !ActorContexts.Actors[1].Dead);
            if(room.Host)
            {
                Check(ActorContexts.Actors[1].Player.CurHP==1,"personal revival one HP");
                if(HeroEffectMatrixTest.Active) HeroEffectMatrixTest.Verify(run,"revived");
                Mark("revived");
            }
            yield return Wait("revived",()=>Seen("revived"));
            yield return Wait("revived HUD",()=>!room.World.Hud.Players[1].Dead && room.World.Hud.Players[1].Hp==1);
            yield return new WaitForSecondsRealtime(.25f);
            if(!room.Host) Check(CoopHud.HealthRoot!.Cast<Transform>().Count(t=>t.gameObject.activeSelf)==(room.World.Hud.Players[1].Fragments>0?2:1),
                "native guest health cells after revive");
            yield return HeroTwoBattlesTest.Views(room,"revived");
            int permanent=0;
            if(room.Host)
            {
                yield return Wait("pair acknowledged",()=>pair.Ready);
                pair.Trade(runId+"/in-fight-grant",2,13,0,null);
                yield return Wait("income acknowledged",()=>pair.Ready);
                pair.Trade(runId+"/in-fight-spend",2,-4,1,119);
                permanent=run.Personal(2).CoinOut;
                foreach(var actor in ActorContexts.Actors) { actor.Data.CoinInner+=37; actor.Data.CoinTotal+=51; }
                var first=ActorContexts.Actors[0];
                var second=ActorContexts.Actors[1];
                second.Player.InvincibleTime=60;
                first.Player.DieFun();
                float expires=Time.realtimeSinceStartup+15;
                yield return Wait("retry just before revival deadline",()=>Time.realtimeSinceStartup>=expires-.45f);
                Check(first.Dead && first.Revival!=null && Time.realtimeSinceStartup<expires,"old personal revival pending at team retry");
                second.Player.DieFun();
                Wp0MeasurementTest.Mark("hero-retry-1.start");
                room.RequestRestart(); room.RequestRestart();
            }
            else
            {
                if(Mode=="EndRetry")
                {
                    beforeRetryRoot=room.World.ReplicaAuditRoot;
                    retryHitsBefore=room.World.ReplicaAuditRetryHits;
                    Check(beforeRetryRoot && room.World.ReplicaAuditOnlyCurrentEpoch,"replicas belong to the original battle");
                    SaveReplicaAudit(room,"before-retry");
                }
                yield return Wait("retry request sent",()=>room.Epoch!=epoch);
                room.Send(Message.RestartRequest,w=>w.Put(epoch));
            }
            yield return Wait("retry playable",()=>room.Epoch==epoch+1 && camp.Phase==CampPhase.Fighting && room.World.Hud.Ready);
            Wp0MeasurementTest.Mark("hero-retry-1.ready");
            Check(run.Shared.重开次数==(hidden?-1:0),"one shared retry debit");
            if(room.Host)
            {
                foreach(var actor in ActorContexts.Actors)
                {
                    var d=actor.Data;
                    Plugin.Log.LogInfo($"S6 playable P{actor.Id} hp={actor.Player.CurHP} dead={actor.Dead} wallet={d.CoinInner}/{d.CurCoin1} total={d.CoinTotal}/{d.CurTotalCoin1} Q={d.CurEquipSpellCards[0].UniqueID}/{d.QUniID1}:{d.CurEquipSpellCards[0].Times}/{d.QTimes1} E={d.CurEquipSpellCards[1].UniqueID}/{d.EUniID1}:{d.CurEquipSpellCards[1].Times}/{d.ETimes1} props={string.Join(",",d.CurEquipProps.Select(p=>p.UniqueID))}");
                    var init=HeroTwoBattlesTest.InitialExperience[actor.Id-1];
                    Plugin.Log.LogInfo($"S6 growth P{actor.Id} level={actor.Player.CurLevel}/{d.CurLevelSave1} exp={actor.Player.CurExp}/{d.CurExp1} initRate={init.Rate} rate={actor.Player.ExpRate} fragment={actor.Player.SnowflakeFragment}/{d.CurHpClip1}");
                    Check(actor.Player.CurLevel==d.CurLevelSave1 && actor.Player.SnowflakeFragment==d.CurHpClip1 &&
                        init.Instance==actor.Player.GetInstanceID() && Mathf.Approximately(init.Input,d.CurExp1) &&
                        Mathf.Approximately(actor.Player.CurExp,init.Capped?0:d.CurExp1*init.Rate),
                        "native retry growth and fragment restoration P"+actor.Id);
                    Check(!actor.Dead && d.CoinInner==d.CurCoin1 && d.CoinTotal==d.CurTotalCoin1 &&
                        d.CurEquipSpellCards[0].UniqueID==d.QUniID1 && d.CurEquipSpellCards[1].UniqueID==d.EUniID1 &&
                        d.CurEquipSpellCards[0].Times==d.QTimes1 && d.CurEquipSpellCards[1].Times==d.ETimes1 &&
                        d.CurEquipProps.Concat(d.CurEquipSpellCards).Select(p=>(p.ID,p.UniqueID,d.CurKnapsack.Contains(p))).SequenceEqual(equipped[actor.Id-1]),"playable personal snapshot P"+actor.Id);
                }
                if(Mode=="EndRetry")
                {
                    yield return Wait("same encounter rebuilt",()=>UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>()!=null);
                    var rebuilt=UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>();
                    Check(!previousAi && run.Shared.CurData3==1,"same native encounter rebuilt after the old tracker was destroyed");
                    if(HeroEffectMatrixTest.Active) HeroEffectMatrixTest.Verify(run,"retry");
                    Plugin.Log.LogInfo($"S6 rebuilt AI id={rebuilt.GetInstanceID()} frame={Time.frameCount}");
                }
                Check(run.Personal(2).CoinOut==permanent && run.Personal(2).Knapsack.Contains(119) &&
                    pair.Store.Applied("trade/"+runId+"/in-fight-spend"),"durable personal payment survived retry");
            }
            yield return Wait("personal cards and coins on playable HUD",()=>room.World.Hud.Players[0].Q==15 &&
                room.World.Hud.Players[0].E==21 && room.World.Hud.Players[1].Q==20 && room.World.Hud.Players[1].E==22 &&
                room.World.Hud.Players[0].Coins==11 && room.World.Hud.Players[1].Coins==22);
            if(!room.Host)
                yield return Wait("native scene background synchronized after same-scene retry",()=>SceneEnvironment.Synchronized && SceneEnvironment.PositionError<.03f);
            yield return Wait("native local wallet visible after retry",()=>CoopHud.HeroWallet &&
                CoopHud.HeroWallet!.Count.isActiveAndEnabled && CoopHud.HeroWallet.Count.text==(room.Host?"11":"22"));
            yield return new WaitForSecondsRealtime(.75f); // Let the original HUD finish fading in before capturing it.
            if(!room.Host && Mode=="EndRetry")
            {
                Check(!beforeRetryRoot && room.World.ReplicaAuditRoot && room.World.ReplicaAuditOnlyCurrentEpoch,
                    "retry destroys the old replica hierarchy and presents only the new epoch");
                Check(room.World.ReplicaAuditRetryHits>retryHitsBefore,"retry consumes retained replica templates");
                SaveReplicaAudit(room,"after-retry");
            }
            if(Mode=="EndRetry" && Environment.GetEnvironmentVariable("THOIFNET_WP4")=="hero-retry")
            {
                for(var i=2;i<=5;i++)
                {
                    var retryEpoch=room.Epoch;
                    if(room.Host)
                        foreach(var actor in ActorContexts.Actors)
                            using(actor.Enter()) actor.Player.InvincibleTime=99999;
                    yield return new WaitForSecondsRealtime(6);
                    if(room.Host)
                        yield return Wait("native encounter before repeat",()=>
                            (previousAi=UnityEngine.Object.FindFirstObjectByType<PatrolMoveAI>())!=null);
                    var label="hero-retry-"+i;
                    Mark(label+"-"+room.Host);
                    yield return Wait("both peers ready for "+label,()=>Seen(label+"-"+!room.Host));
                    if(room.Host)
                    {
                        run.Shared.重开次数=1;
                        Wp0MeasurementTest.Mark(label+".start");
                        room.RequestRestart();
                    }
                    yield return Wait(label,()=>room.Epoch==retryEpoch+1 && camp.Phase==CampPhase.Fighting &&
                        !CoopSession.Starting && room.World.Hud.Ready);
                    Wp0MeasurementTest.Mark(label+".ready");
                    if(!room.Host)
                    {
                        Check(room.World.ReplicaAuditOnlyCurrentEpoch && room.World.ReplicaAuditCapacityMismatches==0,
                            label+" has only current IDs and matching pose slots");
                        SaveReplicaAudit(room,label);
                    }
                }
                var ui=UIMgr.Instance.transform;
                foreach(var (name,noHit) in new[]{("决着",0),("完美决着",1)})
                {
                    if(room.Host)
                    {
                        var original=Player.AllStageNoHit;
                        Player.AllStageNoHit=noHit;
                        var performance=Boss.Instance.Performance;
                        var method=AccessTools.Method(typeof(BossPerformanceBase),"InstantiateGo");
                        var task=(Cysharp.Threading.Tasks.UniTask)method.Invoke(performance,new object?[]{null})!;
                        Player.AllStageNoHit=original;
                        var awaiter=task.GetAwaiter();
                        while(!awaiter.IsCompleted) yield return null;
                        awaiter.GetResult();
                    }
                    var visibleName=room.Host?name+"(Clone)":name;
                    yield return Wait("WP4 native victory caption "+name,()=>ui.Find(visibleName) is Transform title && title && title.gameObject.activeInHierarchy);
                    Mark("wp4-caption-"+name+room.Host);
                    yield return Wait("both peers saw "+name,()=>Seen("wp4-caption-"+name+!room.Host));
                    yield return Wait("native victory caption closes "+name,()=>!ui.Find(visibleName));
                    Plugin.Log.LogInfo("WP4 VICTORY CAPTION PASS "+name);
                }
            }
            yield return HeroTwoBattlesTest.Views(room,"retry");
            if(room.Host) foreach(var actor in ActorContexts.Actors) actor.Player.DieFun();
        }
        Terminal:
        yield return Wait("terminal page",()=>JieSuan_Final.m_Instance && JieSuan_Final.Instance.gameObject.activeInHierarchy && JieSuan_Final.Instance.GetComponent<CanvasGroup>().alpha>.95f && pair.Store.Current!.Final!=null);
        Wp0MeasurementTest.Mark("settlement.ready");
        var final=pair.Store.Current!.Final!;
        Check(Time.timeScale==0,"terminal native clock frozen");
        string head=pair.Store.Head;
        for(int i=0;i<10;i++)
        {
            HeroTrade.ClosePage(JieSuan_Final.Instance);
            JieSuan_Final.Instance.RealShow();
        }
        yield return Wait("native final fade in",()=>JieSuan_Final.Instance.GetComponent<CanvasGroup>().alpha>.95f);
        string reason=Mode is "EndEmpty" or "EndSettings"?"abandon":Mode=="EndWin"?"victory":"failure";
        var localData=run.Personal(room.Host?1:2);
        var expectedResult=reason=="abandon"?openingResult:(true,reason=="victory"?1:0);
        Check((localData.结束过一轮转斗,localData.勇者模式胜利)==expectedResult,
            "native final eligibility and outcome match the durable record");
        Check(final.Reason==reason && final.Basis.Scores.All(s=>s.History.Length==(reason=="abandon"?0:1)) &&
            JieSuan_Final.Instance.TotalCoin.text==final.Credits[pair.Store.Index(pair.Local)].ToString() &&
            pair.Store.Head==head && run.Personal(room.Host?1:2).CoinOut==pair.Store.Current!.Players[pair.Store.Index(pair.Local)].Coins,
            "ten native final page refreshes without a second credit");
        yield return HeroTwoBattlesTest.Views(room,"terminal");
        if(Mode=="EndWin")
        {
            var economy=pair.Store.Current!.EconomyRevision;
            yield return Wait("final acknowledgement",()=>room.Host || Wp0MeasurementTest.Enabled?pair.Ready:WithholdFinal.Dropped);
            yield return ConfirmFinal();
            yield return Wait("both dismissed",()=>CoopSession.Hero==null && !CoopSession.Starting && pair.Ready);
            // Dismissing the native tutorial can advance teaching without another payout.
            Check(room.Connected && pair.Store.Current!.Final?.Basis.Run==runId && pair.Store.Current.EconomyRevision==economy,
                "both native confirmations returned to the same room with one payout");
            Mark("terminal-room-"+room.Host);
            yield return Wait("both verified same room before process exit",()=>Seen("terminal-room-"+!room.Host));
            var ui=UIMgr.Instance;
            yield return Wait("native room fade complete",()=>!MainMenuPanel.Instance.ShowDuration &&
                (!ui.SceneMask.isActiveAndEnabled || ui.SceneMask.color.a<=.01f) &&
                (!ui.PanelFadeMask.isActiveAndEnabled || ui.PanelFadeMask.color.a<=.01f));
            yield return HeroTwoBattlesTest.Views(room,"release-room-ready");
            Plugin.Log.LogInfo("HERO CAMP PASS EndWin "+head); Application.Quit(); yield break;
        }
        if(!room.Host) Plugin.Instance.LeaveRoom();
        yield return Wait("terminal disconnect",()=>CoopSession.Hero==null && !Plugin.Instance.LeavingRoom);
        Check(ReferenceEquals(originalSlot,BaseSingleTon<SaveManager>.Instance.CurSave1Data) &&
            UnityEngine.SceneManagement.SceneManager.GetActiveScene().name=="MainPanel" && ActorContexts.Actors.Count==0 &&
            !UnityEngine.Object.FindFirstObjectByType<Boss>() && !CoopHud.HeroWallet && !JieSuan_Final.Instance.gameObject.activeInHierarchy &&
            !Plugin.Instance.Paused && Time.timeScale==1,"terminal released actors, wallet, original slot, page and clock");
        if(!room.Host && Mode=="EndRetry")
        {
            Check(room.World.ReplicaAuditReleased,"leave releases replica templates, handles and queues");
            SaveReplicaAudit(room,"after-leave");
        }
        yield return Reconcile(room,runId,reason);
        Plugin.Log.LogInfo("HERO CAMP PASS "+Mode+" "+head); Application.Quit();
    }

    private static void SaveReplicaAudit(NetworkSession room,string phase)=>
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"replica-"+phase+".json"),
            Newtonsoft.Json.JsonConvert.SerializeObject(room.World.ReplicaAudit,Newtonsoft.Json.Formatting.Indented));
}
