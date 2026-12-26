#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private string? disconnectEvidence;
    private double armedAt;
    private bool timeoutObserved;

    // Drop before LiteNetLib processes either payloads or heartbeats. Its own timeout stays active.
    internal sealed class SilenceLayer : LiteNetLib.Layers.PacketLayerBase
    {
        internal volatile bool Muted;
        internal int Dropped;
        internal SilenceLayer():base(0) {}
        public override void ProcessInboundPacket(ref System.Net.IPEndPoint endpoint,ref byte[] data,ref int length)
        {
            if(!Muted) return;
            System.Threading.Interlocked.Increment(ref Dropped);
            length=0;
        }
        public override void ProcessOutBoundPacket(ref System.Net.IPEndPoint endpoint,ref byte[] data,ref int offset,ref int length) {}
    }

    internal void RecordPausedLoss(LiteNetLib.DisconnectReason reason)
    {
        double elapsed=Time.realtimeSinceStartupAsDouble-armedAt;
        int dropped=room.Silence?.Dropped ?? 0;
        timeoutObserved=reason==LiteNetLib.DisconnectReason.Timeout && armedAt>0 &&
            (room.Silence==null || dropped>0) && steps==pausedSteps;
        Plugin.Log.LogInfo($"MENU loss reason={reason} elapsed={elapsed:F3} dropped={dropped} step={steps}/{pausedSteps}");
    }
    internal void RequestMenu()=>stage!.RequestMenu();

    private sealed partial class StageRun
    {
        private readonly List<object> menus=new();
        private int requestedAt,offer,lastMenu,lateTarget,lateAt,staleOffers,readyStep;
        private bool initiator,menuOpened,clicked;
        private double readyAt,heldAt,releaseAt,commitDelay;
        private bool sentRequest,committed,joined,hitSettled;
        private int overlapStep,pendingAtFreeze,settledAt;

        private bool DelayCommit=>pilot.MenuRace && menus.Count==1;
        private const int MaxRetries=3;
        private const double RetryInterval=.35;
        private int skippedCommits;
        private bool LocalVictim=>room.Host==pilot.MenuRecovery;
        private bool DeathMenu=>pilot.MenuFault && (menus.Count==3 || pilot.MenuLink && menus.Count==4);
        private bool ContinueHere=>pilot.MenuLink && DeathMenu ? pilot.actor.Dead
            : !pilot.actor.Dead && (PeerDown || initiator && (!joined || room.Host));
        private bool CrossHit=>pilot.MenuFault ? DeathMenu && (menus.Count==3 ? LocalVictim : !LocalVictim)
            : pilot.MenuRace && menus.Count==2;
        private int cancelAttempts;
        private double nextCancel;
        private bool cancelSkipped,downClick,releaseRequested;
        private bool SilenceTest=>pilot.MenuLoss && room.Silence!=null;
        private PausePanel? downPanel;
        private int acceptedAt,missedTarget,replyAt,retries;
        private bool replacing,refused,dropped;
        private double openedAt;

        internal void RequestMenu()
        {
            if(requestedAt!=0 || offer!=0 || pauseTarget!=0) return;
            requestedAt=Step;
            initiator=true;
            // In the simultaneous case hold both outgoing requests for the same seven steps.
            if(pilot.MenuRace && menus.Count==0) return;
            SendRequest();
        }

        private void SendRequest()
        {
            if(room.Host) OfferMenu();
            else pilot.Send(Control.MenuRequest,w=>w.Put(requestedAt));
        }

        private void OfferMenu()
        {
            offer=Step+15;
            // Hold just the third proposal past its deadline. The clock keeps running.
            if(!pilot.MenuFault && !pilot.MenuLoss && menus.Count==2 && lateTarget==0)
            {
                lateTarget=offer;
                return;
            }
            pilot.Send(Control.MenuOffer,w=>w.Put(offer));
        }

        internal void ReceiveMenu(Control kind,NetDataReader r)
        {
            Protocol.Require(r,4);
            int value=r.GetInt();
            if(value<=0) throw new InvalidOperationException("Invalid menu step");
            if(value<=lastMenu || kind==Control.MenuOffer && value==pauseTarget)
            {
                staleOffers++;
                return;
            }
            switch(kind)
            {
                case Control.MenuRequest when room.Host && initiator:
                    overlapStep=value;
                    joined=true;
                    break;
                case Control.MenuRequest when room.Host && offer==0 && requestedAt==0:
                    requestedAt=value;
                    OfferMenu();
                    break;
                case Control.MenuOffer when !room.Host && !committed && value>offer && value<=Step+60:
                    // A newer proposal supersedes the uncommitted reservation. Never rewind physics.
                    if(pauseTarget!=0)
                    {
                        missedTarget=pauseTarget;
                        if(commitPaused)
                        {
                            replacing=true;
                            Plugin.Instance.ApplyPauseState(false);
                            replacing=commitPaused=commitResumed=false;
                        }
                        pauseTarget=0;
                    }
                    offer=value;
                    if(value<=Step)
                    {
                        lateTarget=value;
                        lateAt=Step;
                    }
                    else
                    {
                        // Reserve a hard stop. The guest must never simulate past an accepted
                        // step while waiting for the final ordered commit.
                        pauseTarget=value;
                        if(initiator && pilot.MenuRace && menus.Count==0)
                        {
                            joined=true;
                            overlapStep=requestedAt;
                        }
                    }
                    if(pilot.MenuFault && !pilot.MenuRecovery && menus.Count==0 && missedTarget==0 && value>Step)
                    {
                        acceptedAt=Step;
                        return;
                    }
                    pilot.Send(Control.MenuReply,w=>{w.Put(value);w.Put(Step);});
                    break;
                case Control.MenuReply when room.Host && offer==value && pauseTarget==0:
                    Protocol.Require(r,4);
                    int peerStep=r.GetInt();
                    if(value<=peerStep)
                    {
                        lateAt=peerStep;
                        OfferMenu();
                        return;
                    }
                    if(value<=Step)
                    {
                        missedTarget=value;
                        acceptedAt=peerStep;
                        replyAt=Step;
                        OfferMenu();
                        return;
                    }
                    pauseTarget=value;
                    if(!DelayCommit) CommitMenu();
                    break;
                case Control.MenuHeld when room.Host && committed && value==pauseTarget && retries<MaxRetries:
                    retries++;
                    CommitMenu();
                    break;
                case Control.MenuHeld when room.Host && DelayCommit && value==pauseTarget:
                    releaseAt=Time.realtimeSinceStartupAsDouble+.20;
                    break;
                case Control.MenuCommit when !room.Host && value==pauseTarget:
                    if(committed || refused) return;
                    committed=true;
                    if(retries>0) commitDelay=Time.realtimeSinceStartupAsDouble-heldAt;
                    if(DelayCommit)
                    {
                        if(!commitPaused || Step!=value || menuOpened) throw new InvalidOperationException("Missing late commit hold");
                        commitDelay=Time.realtimeSinceStartupAsDouble-heldAt;
                    }
                    break;
                case Control.MenuRefused when value==pauseTarget && (committed || refused):
                    if(commitResumed) return;
                    if(room.Host)
                    {
                        refused=true;
                        Plugin.Instance.SetPauseFromGuest(false);
                    }
                    else RefuseMenu();
                    break;
                case Control.MenuReady when value==pauseTarget:
                    peerPausedStep=value;
                    break;
                default: throw new InvalidOperationException($"Unexpected menu {kind} {value} at {Step}");
            }
        }

        private void CommitMenu()
        {
            committed=true;
            int skip=pilot.MenuRecovery ? menus.Count switch {0=>MaxRetries,1=>MaxRetries+1,_=>0}
                : pilot.MenuFault && menus.Count==1 ? 1 : 0;
            if(skippedCommits<skip)
            {
                skippedCommits++;
                dropped=true;
                return;
            }
            pilot.Send(Control.MenuCommit,w=>w.Put(pauseTarget));
        }

        private void RefuseMenu()
        {
            // The guest echoes a host cancellation. Only the host releases the clocks.
            refused=true;
            nextCancel=Time.realtimeSinceStartupAsDouble+RetryInterval;
            cancelAttempts++;
            if(SilenceTest || pilot.MenuLink && cancelAttempts==1 && (room.Host ? menus.Count==2 : menus.Count==1))
            {
                cancelSkipped=true;
                return;
            }
            pilot.Send(Control.MenuRefused,w=>w.Put(pauseTarget));
        }

        internal void RecordMenuPause(bool opening)
        {
            if(Step!=pauseTarget || Step!=pilot.steps || pendingDamage.Count!=(opening && CrossHit?1:0))
                throw new InvalidOperationException($"Missed menu target {Step}/{pauseTarget}");
            if(opening)
            {
                frozenAt=Time.fixedTimeAsDouble;
                commitPaused=true;
                heldAt=Time.realtimeSinceStartupAsDouble;
                if(!room.Host && DelayCommit) pilot.Send(Control.MenuHeld,w=>w.Put(Step));
                if(CrossHit)
                {
                    pendingAtFreeze=pendingDamage.Count;
                    if(pendingDamage[0].IsCompleted || events!=1 || pilot.actor.Player.CurHP!=(pilot.MenuFault?1:pilot.health))
                        throw new InvalidOperationException("Missing asynchronous hit at freeze");
                }
            }
            else
            {
                // Reliable pause-off can also cancel an unfinished menu if the other side
                // exhausted its application-level cancellation retries.
                if(!replacing && readyStep==Step && peerPausedStep==0 && !clicked) refused=true;
                if(Time.fixedTimeAsDouble!=frozenAt || !refused && !replacing && (readyStep!=Step || peerPausedStep!=Step))
                    throw new InvalidOperationException($"Menu resume mismatch {Step}/{readyStep}/{peerPausedStep}");
                ReleaseContinue();
                commitResumed=true;
            }
        }

        internal void TickMenu()
        {
            if(batches==0 || closed) return;
            var panel=PausePanel.Instance;
            if(!commitPaused)
            {
                if(pilot.MenuRace && menus.Count==0)
                {
                    if(requestedAt!=0 && Step>=requestedAt+7 && !sentRequest)
                    {
                        sentRequest=true;
                        SendRequest();
                    }
                    return;
                }
                if(room.Host && lateTarget!=0 && offer==lateTarget && lateAt==0 && Step>=lateTarget+10)
                {
                    lateAt=Step;
                    pilot.Send(Control.MenuOffer,w=>w.Put(offer));
                }
                if(pilot.MenuLoss)
                {
                    if(room.Host && requestedAt==0 && Step>=300+menus.Count*150) panel.Show();
                    return;
                }
                if(pilot.MenuFault)
                {
                    int trigger=menus.Count switch {4=>1630,5=>1780,_=>300+menus.Count*160};
                    if(menus.Count<(pilot.MenuLink?6:4) && room.Host && requestedAt==0 && Step>=trigger)
                        panel.Show();
                    return;
                }
                if(menus.Count<3 && room.Host==(menus.Count!=1) && requestedAt==0 &&
                    Step>= (menus.Count switch {0=>383,1=>831,_=>1357}))
                    panel.Show();
                return;
            }
            if(commitResumed) return;
            if(pilot.disconnectEvidence!=null)
            {
                if(!pilot.MenuLoss && !room.Host && room.Connected && Time.realtimeSinceStartupAsDouble-readyAt>.65)
                    NativeLobbyPage.Field<LiteNetLib.NetPeer>(room,"peer").Disconnect();
                return;
            }
            if(Time.realtimeSinceStartupAsDouble-heldAt>5)
                throw new InvalidOperationException($"Menu stalled at {Step} commit={committed} ready={readyStep}/{peerPausedStep}");
            if(refused)
            {
                if(releaseRequested || Time.realtimeSinceStartupAsDouble<nextCancel) return;
                if(cancelAttempts<=MaxRetries) RefuseMenu();
                else
                {
                    releaseRequested=true;
                    if(room.Host) Plugin.Instance.ClosePause();
                    else room.RequestPause(false);
                }
                return;
            }
            if(!committed)
            {
                double waiting=Time.realtimeSinceStartupAsDouble-heldAt;
                if(!room.Host && acceptedAt!=0 && missedTarget==0 && replyAt==0 && waiting>=.16)
                {
                    replyAt=Step;
                    pilot.Send(Control.MenuReply,w=>{w.Put(pauseTarget);w.Put(acceptedAt);});
                }
                else if(!room.Host && !DelayCommit && waiting>=RetryInterval*(retries+1))
                {
                    if(retries==MaxRetries)
                    {
                        commitDelay=waiting;
                        RefuseMenu();
                        return;
                    }
                    retries++;
                    pilot.Send(Control.MenuHeld,w=>w.Put(pauseTarget));
                }
                if(room.Host && releaseAt>0 && Time.realtimeSinceStartupAsDouble>=releaseAt)
                {
                    commitDelay=Time.realtimeSinceStartupAsDouble-heldAt;
                    CommitMenu();
                }
                return;
            }
            if(CrossHit && !hitSettled)
            {
                if(!pendingDamage[0].IsCompleted) return;
                int age=Step-opening[0].Born;
                if(pilot.MenuFault) CheckRescue(age);
                else CheckStageDamage(age);
                var player=pilot.actor.Player;
                if(losses!=1 || player.PauseOpen || Step!=pauseTarget ||
                    (pilot.MenuFault ? events!=4 || !pilot.actor.Dead || downStep!=Step : events!=3 || !player.Invincible))
                    throw new InvalidOperationException("Hit failed to settle before menu");
                // The hit establishes the protected state to preserve through the menu.
                pilot.pauseInvincible=player.InvincibleTime;
                pilot.pauseEnergy=player.Energy;
                hitSettled=true;
                settledAt=Step;
            }
            if(DeathMenu && !CrossHit && !PeerDown) return;
            if(!menuOpened)
            {
                menuOpened=true;
                openedAt=Time.realtimeSinceStartupAsDouble;
                if(SilenceTest && menus.Count==(room.Host?1:0) ||
                    (pilot.MenuLink ? room.Host : !LocalVictim) && pilot.MenuFault && menus.Count==2)
                    DynamicPanel.Instance.CantOpenOther=.5f;
                if(room.Host) panel.Show();
                else CoopPausePanel.TryOpenGuest(panel,null);
            }
            if(!ConsolidationTest.Operable(panel))
            {
                if(!clicked && !panel.ShowDuration && !panel.gameObject.activeInHierarchy &&
                    Time.realtimeSinceStartupAsDouble-openedAt>.5)
                    RefuseMenu();
                return;
            }
            if(readyStep==0)
            {
                if(pilot.actor.Dead)
                {
                    downPanel=panel;
                    panel.Page1Btns[0].ClickAction+=ContinueDown;
                }
                readyStep=Step;
                readyAt=Time.realtimeSinceStartupAsDouble;
                pilot.Send(Control.MenuReady,w=>w.Put(Step));
            }
            if(pilot.MenuLoss)
            {
                if(peerPausedStep!=Step || Time.realtimeSinceStartupAsDouble-readyAt<.4) return;
                if(menus.Count!=(SilenceTest?2:0) || !Plugin.Instance.Paused || Time.timeScale!=0 ||
                    Step!=pauseTarget || pendingDamage.Count!=0 || events!=0 || pilot.pauses!=menus.Count+1)
                    throw new InvalidOperationException("Invalid paused loss boundary");
                pilot.disconnectEvidence=Newtonsoft.Json.JsonConvert.SerializeObject(new {
                    room.Host,menus,Step,peerPausedStep,pilot.pauses,Time.timeScale,pending=pendingDamage.Count});
                pilot.armedAt=Time.realtimeSinceStartupAsDouble;
                if(SilenceTest) room.Silence!.Muted=true;
                else Plugin.Log.LogInfo("CONSOLIDATION DISCONNECT ARMED "+(room.Host?"host":"client"));
                Plugin.Log.LogInfo($"MENU loss armed step={Step} mode={pilot.WaveMode}");
                return;
            }
            if(pilot.MenuLink && menus.Count==5)
            {
                if(peerPausedStep!=Step || pilot.disconnectEvidence!=null) return;
                if(!Plugin.Instance.Paused || Time.timeScale!=0 || Step!=pauseTarget ||
                    pendingDamage.Count!=0 || invalidEvent || losses!=1 || dying!=1 || events!=4 ||
                    cancelAttempts!=0 || pilot.pauses!=6 || !survivorReady || cutoff<=0 ||
                    (room.Host ? Life!=2 || !handshake || !PeerDown || downSeconds<CoopSession.ReviveDelay
                        : !pilot.actor.Dead || !peerRestored || PeerLife!=2))
                    throw new InvalidOperationException("Incomplete pause disconnect boundary");
                pilot.disconnectEvidence=Newtonsoft.Json.JsonConvert.SerializeObject(new {
                    room.Host,menus,Step,peerPausedStep,pilot.pauses,Time.timeScale,Life,PeerLife,
                    pilot.actor.Dead,PeerDown,downStep,restoredStep,downSeconds,cutoff,survivorReady,
                    losses,dying,hitEvents,pending=pendingDamage.Count,staleOffers});
                Plugin.Log.LogInfo($"MENU disconnect armed step={Step} host={room.Host}");
                return;
            }
            if(ContinueHere && !clicked && peerPausedStep==Step && Time.realtimeSinceStartupAsDouble-readyAt>.65)
            {
                clicked=true;
                Plugin.Log.LogInfo($"MENU continue P{pilot.actor.Id} step={Step} peerDown={PeerDown} blocked={UIMgr.NeedReturn(panel.gameObject)}");
                panel.Page1Btns[0].OnClick();
            }
        }

        // The original Continue callback can decline input while the actor is incapacitated.
        // Keep its navigation and cooldown checks; never unlock character controls.
        private void ContinueDown(CallMode mode)
        {
            var panel=downPanel!;
            downClick=true;
            if(!pilot.actor.Dead || !Plugin.Instance.Paused || panel.m_PageIndex!=1 ||
                panel.HideDuration || panel.ShowDuration || CoopLobbyPage.NativeModalOpen ||
                DynamicPanel.Instance.BtnClickCD>0 || !ConsolidationTest.Operable(panel)) return;
            panel.HidePageOne();
        }

        internal void ReleaseContinue()
        {
            if(downPanel) downPanel.Page1Btns[0].ClickAction-=ContinueDown;
            downPanel=null;
        }

        private void FinishMenu()
        {
            if((!refused && ContinueHere)!=clicked || !commitPaused || !commitResumed)
                throw new InvalidOperationException("Missing menu interaction");
            lastMenu=pauseTarget;
            menus.Add(new {initiator,requestedAt,pauseTarget,readyStep,peerPausedStep,clicked,resumedStep,
                joined,overlapStep,commitDelay,pendingAtFreeze,settledAt,hp=pilot.actor.Player.CurHP,
                missedTarget,acceptedAt,replyAt,dropped,skippedCommits,retries,refused,
                cancelAttempts,cancelSkipped,releaseRequested,downClick,dead=pilot.actor.Dead,PeerDown});
            if(SilenceTest)
            {
                bool sender=room.Host==(menus.Count==2);
                if(!refused || clicked || cancelSkipped!=sender || releaseRequested!=sender ||
                    cancelAttempts!=(sender?MaxRetries+1:0) || (sender ? readyStep!=0 || peerPausedStep!=pauseTarget
                        : readyStep!=pauseTarget || peerPausedStep!=0))
                    throw new InvalidOperationException($"Incomplete cancellation loss {menus.Count}/{cancelAttempts}");
            }
            if(pilot.MenuLink && (menus.Count switch
            {
                2 or 3=>!refused || clicked || ((menus.Count==3)==room.Host
                    ? !cancelSkipped || cancelAttempts!=2 : cancelSkipped),
                4 or 5=>refused || clicked!=pilot.actor.Dead || downClick!=clicked ||
                    pilot.actor.Dead==PeerDown || (clicked && (!hitSettled || settledAt!=pauseTarget)),
                _=>false
            })) throw new InvalidOperationException($"Missing link evidence {menus.Count}");
            if(pilot.MenuRecovery && (menus.Count switch
            {
                1=>refused || retries!=MaxRetries || (room.Host ? skippedCommits!=MaxRetries : commitDelay<MaxRetries*RetryInterval),
                2=>!refused || retries!=MaxRetries || (room.Host ? skippedCommits!=MaxRetries+1 : menuOpened || commitDelay<(MaxRetries+1)*RetryInterval),
                3=>!refused || (room.Host!=pilot.MenuLink ? readyStep!=pauseTarget || peerPausedStep!=0 : readyStep!=0 || peerPausedStep!=pauseTarget),
                4=>refused || (LocalVictim ? !hitSettled || !pilot.actor.Dead : !PeerDown),
                5=>!pilot.MenuLink,
                _=>true
            })) throw new InvalidOperationException($"Missing reverse fault evidence {menus.Count}");
            if(pilot.MenuFault && !pilot.MenuRecovery && (menus.Count switch
            {
                1=>missedTarget<=acceptedAt || acceptedAt==0 || (room.Host ? replyAt<=missedTarget : replyAt!=missedTarget),
                2=>retries!=1 || (room.Host ? !dropped : commitDelay<.35),
                3=>!refused || clicked || (room.Host ? readyStep!=0 || peerPausedStep!=Step-1 : readyStep!=Step-1),
                4=>room.Host ? !PeerDown : !hitSettled || !pilot.actor.Dead,
                _=>true
            })) throw new InvalidOperationException($"Missing menu fault evidence {menus.Count}");
            if(pilot.MenuRace && (menus.Count==1 && (!joined || overlapStep!=383 || requestedAt!=383) ||
                menus.Count==2 && commitDelay<.19 || menus.Count==3 && !hitSettled))
                throw new InvalidOperationException("Missing menu race evidence");
            Plugin.Log.LogInfo($"MENU {menus.Count} requested={requestedAt} paused={pauseTarget} resumed={resumedStep}");
            if(room.Host) pilot.Send(Control.MenuOffer,w=>w.Put(lastMenu));
            offer=requestedAt=pauseTarget=readyStep=peerPausedStep=0;
            initiator=clicked=menuOpened=commitPaused=commitResumed=committed=joined=false;
            overlapStep=missedTarget=acceptedAt=replyAt=retries=skippedCommits=0;
            dropped=refused=cancelSkipped=releaseRequested=downClick=hitSettled=false;
            cancelAttempts=pendingAtFreeze=settledAt=0;
            releaseAt=commitDelay=0;
        }

        private void VerifyMenus()
        {
            if(pilot.MenuFault)
            {
                if(menus.Count!=4 || pilot.pauses!=(!room.Host && !pilot.MenuRecovery?5:4) || staleOffers!=(room.Host?0:4) ||
                    Plugin.Instance.Paused || PausePanel.Instance.gameObject.activeInHierarchy || invalidEvent ||
                    pilot.actor.Dead || PeerDown || awaitingResume || revivals.Count!=1 || revivals[0]<CoopSession.ReviveDelay ||
                    Player.HitTimes-hitBaseline!=losses || GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=losses ||
                    !room.Host && Won!=true || pilot.MenuRecovery && (cutoff<=0 || !survivorReady) ||
                    (!LocalVictim ? Life!=1 || PeerLife!=2 || !peerRestored || peerVisibleSteps==0 || events!=0 || losses!=0
                        : Life!=2 || PeerLife!=1 || !handshake || events!=4 || losses!=1 || dying!=1))
                    throw new InvalidOperationException($"Incomplete menu recovery {menus.Count}/{pilot.pauses} revivals={revivals.Count}");
                return;
            }
            if(menus.Count!=3 || pilot.pauses!=3 || lateTarget==0 || lateAt<=lateTarget ||
                staleOffers!=(room.Host?0:3) || Plugin.Instance.Paused || PausePanel.Instance.gameObject.activeInHierarchy ||
                losses!=(pilot.MenuRace?1:0) || events!=3*losses || invalidEvent ||
                Player.HitTimes-hitBaseline!=losses || GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=losses ||
                !room.Host && Won!=true)
                throw new InvalidOperationException($"Menu verification {menus.Count}/{pilot.pauses} late={lateTarget}/{lateAt} stale={staleOffers}");
        }
    }
}
#endif
