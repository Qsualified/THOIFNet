using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed class HeroEndgame
{
    internal bool TeamDown,StartingNativeRetry;
    internal int TeamDownFrame;
    private bool shown, settling, originalUnscaled, guestDefeat;
    private bool dieVisible, hotelNotice, hotelMaskVisible;
    private Color originalHotelMask;
    private AnimatorUpdateMode originalAnimationMode;
    private int closed;
    private readonly List<List<VectorInt7>> equippedProps=new List<List<VectorInt7>>(2);
    private readonly List<List<VectorInt7>> equippedSpells=new List<List<VectorInt7>>(2);

    internal bool CanRetry(HeroRun run)=>!run.PairBoundary.P1Submitted &&
        HeroRetryCoordinator.CanRetry(run.Shared.重开次数,run.Level);

    internal static void SavePersonalSnapshot(PlayerData d)
    {
        d.CurHp1=d.HeroHp; d.CurHpClip1=d.HeroSnowflakeFragment;
        d.CurLevelSave1=d.HeroLevel; d.CurExp1=d.HeroExp;
        d.CurCoin1=d.CoinInner; d.CurTotalCoin1=d.CoinTotal;
        d.QTimes1=d.CurEquipSpellCards[0].Times; d.ETimes1=d.CurEquipSpellCards[1].Times;
        d.QUniID1=d.CurEquipSpellCards[0].UniqueID; d.EUniID1=d.CurEquipSpellCards[1].UniqueID;
        d.ShootUniID1=d.CurEquipSpellCards[2].UniqueID;
    }

    internal void Snapshot()
    {
        var run=CoopSession.RequireHeroFlow();
        if (run.Camp.Phase!=CampPhase.Loading) return;
        equippedProps.Clear(); equippedSpells.Clear();
        for (int actorId=1; actorId<=2; actorId++)
        using (actorId<=ActorContexts.Actors.Count ? HeroOwnerScope.Enter(run,actorId) : HeroOwnerScope.EnterBindOnly(run,actorId))
        {
            var d=run.Personal(actorId);

            SavePersonalSnapshot(d);
            List<VectorInt7> Copy(List<Prop> items)=>items.Select(p=>new VectorInt7(p.ID,p.UniqueID,p.Times,p.Times1,p.MaxTimes,0,0)).ToList();
            equippedProps.Add(Copy(d.CurEquipProps)); equippedSpells.Add(Copy(d.CurEquipSpellCards));
            d.CurKnapsackCopy=Copy(d.CurKnapsack); d.CurSpellCardCopy=Copy(d.CurSpellCard); d.ZuZhouCopy=Copy(d.Zuzhou);
        }
    }

    internal void ResolveDown(HeroRun run)
    {
        // A simultaneous down can arrive while the host is waiting for P2's victory result.
        if (HeroDualCombatBridge.TerminalDecided || run.PairBoundary.P1Submitted) return;
        if (Plugin.Instance.Paused || Time.frameCount==TeamDownFrame) return;
        if (CanRetry(run)) Retry(run);
        else Conclude(run,"failure");
    }

    internal void Retry(HeroRun run)
    {
        var room=NetworkSession.Instance!;
        if (!room.CanTeardown || !room.Connected || Plugin.Instance.LeavingRoom || run.Leaving ||
            run.Camp.Phase!=CampPhase.Fighting || !CanRetry(run) || !room.Host) return;
        var open=room.Pair!.Store.Current?.Open;
        if (HeroDualCombatBridge.TerminalDecided) return;
        bool dualRetry=HeroDualCombatBridge.DualActive;
        if (dualRetry!=run.PairBoundary.Diverged) return;
        if (dualRetry && open?.Attempt!=run.PairBoundary.ActiveAttempt) return;
        if (open==null || run.PairBoundary.DecideCapture(open,true,room.Host,passive:false,preserveScores:run.PairBoundary.Diverged)!=HeroCaptureDecision.Write) return;
        if (dualRetry && !HeroDualCombatBridge.RequestRetry(room,run)) return;
        uint old=room.Epoch;
        bool died=TeamDown;
        bool playDefeat=died && !BaseSingleTon<SaveManager>.Instance.SettingData.Current.SkipDieAnim;
        TeamDown=false;
        room.Send(Message.HeroRetry,w=>{w.Put(old);w.Put(old+1);w.Put(playDefeat);});
        room.ResetScene(old+1,sameScene:true);
        run.Camp.SetEndingPhase(CampPhase.Retrying);
        CoopSession.Starting=true;
        Plugin.Instance.StartCoroutine(Restart());
        IEnumerator Restart()
        {
            yield return null;
            // A delayed retry cannot release the next scene's loading lock.
            if(CoopSession.HeroInFlow!=run || room.Epoch!=old+1 || run.Camp.Phase!=CampPhase.Retrying)
                yield break;
            if(NetworkSession.Instance!=room || !room.Connected || Plugin.Instance.LeavingRoom || run.Leaving)
            {
                CoopSession.Starting=false;
                yield break;
            }
            var battle=BaseSingleTon<BattleManager>.Instance;
            for (int actorId=1; actorId<=2; actorId++)
            using (actorId<=ActorContexts.Actors.Count ? HeroOwnerScope.Enter(run,actorId) : HeroOwnerScope.EnterBindOnly(run,actorId))
            {
                var d=run.Personal(actorId);
                battle.重置数据(); battle.ShootUniID=d.ShootUniID1;
                battle.ResetData(); d.CoinTotal=d.CurTotalCoin1;
                var items=d.CurKnapsack.ToDictionary(p=>p.UniqueID);
                // Starting equipment can occupy a native slot without a knapsack entry.
                Prop Slot(VectorInt7 slot)=>items.TryGetValue(slot.B,out var item) ? item :
                    new Prop(slot.A,slot.B) { Times=slot.C, Times1=slot.D, MaxTimes=slot.E };
                d.CurEquipProps=equippedProps[actorId-1].Select(Slot).ToList();
                d.CurEquipSpellCards=equippedSpells[actorId-1].Select(Slot).ToList();
                // A starting Secret Door may not be in the knapsack dictionary.
                SecretDoorLoadout.RestorePair(d);
                room.Pair.RestoreMeta(d,actorId);
            }
            run.Bind(1);
            if(!room.CaptureHero(run,departingLevel:open.Level,operation:"retry/"+open.Attempt,atomic:true,preserveScores:run.PairBoundary.Diverged))
            {
                CoopSession.Starting=false;
                if (!Plugin.Instance.LeavingRoom && !run.Leaving) Plugin.Instance.LeaveRoom();
                yield break;
            }
            run.BattleFacts[0]=run.BattleFacts[1]=null;
            run.PairBoundary.MarkSynchronized();
            if(dualRetry)
            {
                HeroDualCombatBridge.Begin(room,run,retry:true);
                if (!HeroDualCombatBridge.DualActive)
                {
                    // No native restart will run to release the scene lock.
                    CoopSession.Starting=false;
                    yield break;
                }
            }
            Plugin.Instance.ClosePause();
            Time.timeScale=1;
            IEnumerator native;
            StartingNativeRetry=true;
            try {native=battle.ReStart(died);}
            finally {StartingNativeRetry=false;}
            yield return native;
        }
    }

    internal void Abandon(HeroRun run)
    {
        if(NetworkSession.Instance is not {Connected:true} room || CoopSession.HeroInFlow!=run ||
            run.Leaving || Plugin.Instance.LeavingRoom || CoopSession.Starting || run.PairBoundary.P1Submitted ||
            run.Camp.Phase is CampPhase.Loading or CampPhase.Retrying or CampPhase.Terminal) return;
        if(room.Host)
        {
            var open=room.Pair!.Store.Current!.Open;
            if(open!=null) Conclude(run,open.Phase=="battle"?"failure":"abandon");
        }
        else room.Send(Message.HeroTerminal,w=>{w.Put(room.Epoch);w.Put((byte)1);});
    }

    internal void Conclude(HeroRun run,string reason)
    {
        var room=NetworkSession.Instance!;
        var pair=room.Pair!;
        var basis=pair.Store.Current?.Open;
        if (!room.Host || basis==null || basis.Ending!=null || run.Leaving || Plugin.Instance.LeavingRoom) return;
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Settlement.Decision");
#endif
        if (!room.Connected || HeroDualCombatBridge.TerminalDecided) return;
        if (!run.PairBoundary.AllowExplicitCapture(true,preserveScores:reason!="victory" && run.PairBoundary.Diverged)) return;
        if (reason=="victory" && (run.Camp.Phase!=CampPhase.Fighting || !run.PrepareBattleFacts())) return;
        if (!HeroDualCombatBridge.TryDecide()) return;
        var ending=new HeroEnding { Reason=reason, Difficulty=run.Shared.CurLevel };
        if(reason=="victory")
        {
            for(int actorId=1;actorId<=2;actorId++)
            using(HeroOwnerScope.Enter(run,actorId,run.BattleFacts[actorId-1]))
            {
                BaseSingleTon<BattleManager>.Instance.战后重置数据();
                HeroBattleRewards.RemoveBattleItems();
                run.Personal(actorId).Out.Add((basis.Level,Player.AllStageNoHit==1,Player.AllStageNoHit==1 && Player.AllStageNoKill==1));
            }
            ending.Heat=run.Shared.CurHots.Select(h=>new HeroHeat { Id=h.id,FirstAward=h.firstAward2,RepeatAward=h.award,
                Items=h.firstAward1?.ToArray() ?? Array.Empty<int>(), First=pair.Store.Current!.Players.Select(p=>!p.Hots.Contains(h.id)).ToArray() }).ToArray();
        }
        if (!room.CaptureHero(run,ending:ending,operation:"decide/"+basis.Run,atomic:true,preserveScores:reason!="victory" && run.PairBoundary.Diverged)) return;
        run.PairBoundary.MarkSynchronized();
        TeamDown=false;
        run.Camp.SetEndingPhase(CampPhase.Terminal);
    }

    internal void Settle(HeroRun run)
    {
        if(shown || settling || run.Leaving || Plugin.Instance.LeavingRoom) return;
        var room=NetworkSession.Instance!;
        Plugin.Instance.StartCoroutine(TransitionCoroutine.Run(SettleBody(room,run),room.FailHeroExit).GetEnumerator());
    }

    private IEnumerator SettleBody(NetworkSession room,HeroRun run)
    {
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Settlement.PersistAndShow");
#endif
        settling=true;
        try
        {
            if(!room.QueueHeroExit(run)) yield break;
            foreach(var frame in room.WaitForPairWrites()) yield return frame;
            if(CoopSession.HeroInFlow!=run || NetworkSession.Instance!=room || !room.Connected ||
                run.Leaving || Plugin.Instance.LeavingRoom || room.Pair?.Store.Current?.Final==null) yield break;
            room.Send(Message.HeroTerminal,w=>{w.Put(room.Epoch);w.Put((byte)0);});
            Show(run);
        }
        finally {settling=false;}
    }

    private void Show(HeroRun run)
    {
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Settlement.Show");
#endif
        var room=NetworkSession.Instance!;
        var pair=room.Pair!;
        var record=pair.Store.Current!.Final!;
        if (!room.Host)
        {
            // Preserve the personal binding for JieSuan_Final. Leave destroys
            // the inactive P2 in its own scope after both players dismiss.
            HeroDualCombatBridge.TryDecide();
            if (ActorContexts.Primary is { Id: 2 }) CoopSession.StopActors();
        }
        var score=record.Basis.Scores[pair.Store.Index(pair.Local)];
        int actor=room.Host?1:2;
        Plugin.Instance.ClosePause();
        run.Rewards.Close();
        run.Trade.Exit();
        run.Camp.CloseSelection(leaving:true);
        run.Camp.HideHints();
        run.FixedView.Clear();
        CloseRetry();
        HeroFixedView.CloseNativePanels();
        CoopPauseTasks.HideImmediately(PausePanel.Instance);
        pair.RestoreMeta(run.Personal(actor),actor);
        run.Bind(actor);
        var d=run.Personal(actor);
        d.Out=score.History.Select(g=>(g.Level,g.First,g.Second)).ToList();
        d.CoinTotal=score.CoinTotal;
        shown=true;
        BattlePanel.Instance.Hide();
        CoopSession.Finished=true;
        var page=JieSuan_Final.Instance;
        page.Vectory=record.Reason=="victory";
        if(!room.Host && page.Vectory) run.Rewards.ShowGuestBackdrop();
        originalUnscaled=page.UnScaleTime; page.UnScaleTime=true;
        page.RealShow();
        Time.timeScale=0;
        if(!d.最终结算教学)
        {
            d.最终结算教学=true;
            EventMgr.ExecuteEvent(EventName.ShowTC,new object[]{"勇者模式_冒险结算"});
        }
        Plugin.Log.LogInfo($"HERO terminal {record.Reason} run={record.Basis.Run} credit={record.Credits[pair.Store.Index(pair.Local)]} head={pair.Store.Head}");
    }

    internal void Dismiss()
    {
        if(!shown || Plugin.Instance.LeavingRoom || CoopSession.HeroInFlow is not { Leaving:false } run ||
            run.Endgame!=this || NetworkSession.Instance is not { Connected:true, Pair:{ } pair } room ||
            (closed & (room.Host?1:2))!=0) return;
        UIMgr.Instance.TempPlayerUI5.gameObject.SetActive(false);
        if(room.Host) Acknowledge(1);
        else
        {
            closed|=2;
            pair.SyncGuestTeaching(run);
            room.Send(Message.HeroTerminal,w=>{w.Put(room.Epoch);w.Put((byte)2);});
        }
    }

    internal void HoldClock()
    {
        if(shown && !CoopSession.RequireHeroFlow().Leaving) Time.timeScale=0;
    }

    private void Acknowledge(int actor)
    {
        closed|=1<<(actor-1);
        if(closed==3) NetworkSession.Instance!.EndHero();
    }

    internal void ShowHotelNotice()
    {
        hotelNotice=true;
        // The host's native Reisen dialogue has already faded to black.
        var mask=UIMgr.Instance.DefeatMask;
        hotelMaskVisible=mask.gameObject.activeSelf; originalHotelMask=mask.color;
        mask.gameObject.SetActive(true); mask.color=Color.black;
        DynamicPanel.Instance.ShowAlert(110506);
    }

    internal void CloseRetry()
    {
        if(hotelNotice)
        {
            hotelNotice=false;
            var modal=DynamicPanel.Instance;
            if(modal.Alert.activeInHierarchy) modal.A?.Invoke();
            var mask=UIMgr.Instance.DefeatMask;
            mask.color=originalHotelMask; mask.gameObject.SetActive(hotelMaskVisible);
        }
        if(!guestDefeat) return;
        guestDefeat=false;
        UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
        UIMgr.Instance.Die.gameObject.SetActive(dieVisible);
        UIMgr.Instance.Anim.updateMode=originalAnimationMode;
    }

    internal void CloseView()
    {
        CloseRetry();
        if(!shown) return;
        var page=JieSuan_Final.Instance;
        page.UnScaleTime=originalUnscaled;
        HeroTrade.ClosePage(page); page.m_Close=true; page.Vectory=false;
        UIMgr.Instance.TempPlayerUI5.gameObject.SetActive(false);
        UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
    }

    internal static void Receive(NetworkSession room,Message type,NetDataReader reader)
    {
        var run=CoopSession.HeroInFlow;
        Protocol.Require(reader,type==Message.HeroRetry?9:5);
        var epoch=reader.GetUInt();
        if (epoch!=room.Epoch || run==null || run.Leaving || Plugin.Instance.LeavingRoom)
        {
            reader.SkipBytes(type==Message.HeroRetry ? 5 : 1);
            return;
        }
        if(type==Message.HeroRetry)
        {
            uint next=reader.GetUInt();
            bool playDefeat=reader.GetBool();
            if (HeroDualCombatBridge.TerminalDecided || room.Host || next!=epoch+1) return;
            room.ResetScene(next,sameScene:true); run.Scene++;
            if(playDefeat)
            {
                var ui=UIMgr.Instance;
                run.Endgame.guestDefeat=true;
                run.Endgame.dieVisible=ui.Die.gameObject.activeSelf;
                run.Endgame.originalAnimationMode=ui.Anim.updateMode;
                BattlePanel.Instance.Hide();
                ui.DefeatMask.gameObject.SetActive(true);
                ui.DefeatMask.color=new Color(0,0,0,.5f);
                ui.Die.gameObject.SetActive(true);
                ui.Anim.updateMode=AnimatorUpdateMode.UnscaledTime;
                ui.Anim.Play("战败动画");
            }
            run.Camp.SetEndingPhase(CampPhase.Retrying);
            if (HeroDualCombatBridge.GuestNeedsInitGate(run))
            {
                CoopSession.Starting = true;
                return;
            }
            room.SceneReady();
            return;
        }
        switch(reader.GetByte())
        {
            case 0 when !room.Host && !run.Endgame.shown && room.Pair!.Store.Current?.Final!=null:
                run.Endgame.Show(run); break;
            case 1 when room.Host: run.Endgame.Abandon(run); break;
            case 2 when room.Host && run.Endgame.shown: run.Endgame.Acknowledge(2); break;
        }
    }
}
