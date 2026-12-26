#if THOIFNET_TEST
using System;
using System.Linq;
using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    internal bool PeerDown=>Rescue && stage?.PeerDown==true;
    internal bool DeferRevivePause(bool guest=false)=>Rescue && Open && stage!.DeferPause(guest);
    internal Transform Survivor=>mirror.transform;

    internal Action<int> BindHitTimer(Action<int> callback)
    {
        var run=stage!;
        int life=run.Life;
        return id=>
        {
            if(!Open || stage!=run || run.Life!=life || actor.Dead) return;
            callback(id);
        };
    }

    private sealed partial class StageRun
    {
        private bool LethalLife=>Life==1 || pilot.RepeatRescue && Life==2;
        private int FinalLife=>pilot.RepeatRescue?3:2;
        private static readonly EventId[] rescueOrder={EventId.PlayerHit,EventId.PlayerHit1,
            EventId.PlayerHitAndMinusHP,EventId.PlayerDying};
        internal int Life=1,PeerLife=1;
        internal bool PeerDown;
        private int dying,armedShot=-1,downStep,restoredStep,downSamples,protectedEntries,protectionEnded,postHit;
        private int peerHiddenSteps,peerVisibleSteps;
        private bool awaitingResume,peerRestored,handshake,commandSent,probePlaced;
        private double peerDownAt,downAt,confirmedAt,downSeconds,hostWait,remoteWait;
        private Vector3 spawn;
        private float restoredHP,restoredEnergy;

        // The host does not need a network cutoff for its own physics. Wait for the
        // first solver step at or after expiry, then drain hits before granting P2.
        private int localCutoff,localPending;
        private double localWait,pauseStart,pauseEnd;
        private bool heldAtExpiry;
        private bool ReverseConflict=>pilot.ReviveTiming && epoch==1;
        private bool LastAtCutoff=>ReverseConflict?room.Host:!room.Host && (epoch!=1 || !pilot.Wipe);
        private int LethalTick=>ReverseConflict && room.Host?localCutoff:!room.Host && epoch==2?cutoff:34;

        private bool pauseQueued,commitPaused,commitResumed;
        private bool guestPause;
        private readonly List<double> revivals=new();
        internal bool DeferPause(bool guest)
        {
            if(!awaitingResume && !(commandSent && PeerDown)) return false;
            guestPause=guest;
            pauseQueued=true;
            return true;
        }

        internal void CheckRevivePause()
        {
            if(room.Host && PeerDown && pauseStart==0 && Time.realtimeSinceStartupAsDouble-confirmedAt>=(pilot.OutputLife?.06:14.5))
            {
                Plugin.Instance.OpenPause();
                pilot.pauseUntil=(float)(confirmedAt+CoopSession.ReviveDelay+.5);
            }
            if(!Plugin.Instance.Paused || pauseStart==0 || commitPaused) return;
            if(Step!=pilot.pausedSteps || commandSent || (room.Host ? !PeerDown : !pilot.actor.Dead))
                throw new InvalidOperationException("Revival advanced during pause");
            if(Time.realtimeSinceStartupAsDouble-(room.Host?confirmedAt:downAt)>=CoopSession.ReviveDelay)
                heldAtExpiry=true;
        }

        internal void RecordRevivePause(bool opening)
        {
            if(pilot.RepeatRescue)
            {
                if(pilot.HostRepeat)
                {
                    if(Step!=pauseTarget || pilot.steps!=Step || pendingDamage.Count!=0 ||
                        (room.Host ? !handshake || Life!=2 : !peerRestored || PeerLife!=2))
                        throw new InvalidOperationException($"Missed strict pause {Step}/{pauseTarget}");
                    if(opening)
                    {
                        commitPaused=true;
                        frozenAt=Time.fixedTimeAsDouble;
                        pilot.Send(Control.PauseReached,w=>w.Put(Step));
                    }
                    else
                    {
                        if(peerPausedStep!=Step || Time.fixedTimeAsDouble!=frozenAt)
                            throw new InvalidOperationException($"Physics moved during pause {Step}/{peerPausedStep} delta={Time.fixedTimeAsDouble-frozenAt}");
                        commitResumed=true;
                    }
                    return;
                }
                if(!guestPause || (room.Host ? !peerRestored || PeerLife!=2 : !handshake || Life!=2))
                    throw new InvalidOperationException("Guest pause overtook first revival");
                if(opening)
                {
                    commitPaused=true;
                    if(!room.Host) pilot.pauseUntil=Time.realtimeSinceStartup+.5f;
                }
                else commitResumed=true;
                return;
            }
            if(pauseEnd>0)
            {
                if(!peerRestored || !handshake || awaitingResume || PeerDown || pilot.actor.Dead)
                    throw new InvalidOperationException("Pause overtook revival acknowledgement");
                if(opening) commitPaused=true;
                else
                {
                    commitResumed=true;
                    ReplayFirstLife();
                }
                return;
            }
            double elapsed=Time.realtimeSinceStartupAsDouble-(room.Host?confirmedAt:downAt);
            if(opening) pauseStart=elapsed;
            else pauseEnd=elapsed;
            Plugin.Log.LogInfo($"RESCUE pause={opening} elapsed={elapsed:F3} step={Step} held={heldAtExpiry}");
        }

        private void PlaceRescue(int age)
        {
            armedShot=-1;
            if(pilot.actor.Dead || awaitingResume || age<34) return;
            var p=pilot.actor.Player;
            if(room.Host && PeerDown && !commandSent && localCutoff==0)
            {
                double elapsed=Time.realtimeSinceStartupAsDouble-confirmedAt;
                if(elapsed>=CoopSession.ReviveDelay)
                {
                    localCutoff=age;
                    localWait=elapsed;
                }
            }
            if(pilot.MenuFault)
            {
                if(CrossHit && Step==pauseTarget) PlaceContact(p,true);
                return;
            }
            if(pilot.RepeatRescue && room.Host!=pilot.HostRepeat) return;
            // The second host restore is near stage exit. Probe protection without arming another hit.
            if(requests.Count>=Life || pilot.HostRepeat && Life==FinalLife && !p.Invincible) return;
            if(ReverseConflict && room.Host && age!=localCutoff) return;
            if(!room.Host && Life==1)
            {
                if(pilot.Wipe)
                {
                    if(epoch==2 && age!=cutoff) return;
                }
                else if(!pilot.RepeatRescue && !peerRestored) return;
            }
            if(Life>=2 && p.Invincible && (probePlaced || Step-restoredStep<8)) return;

            PlaceContact(p,false);
        }

        // Use live fireballs and Unity collision callbacks for both rescue and menu tests.
        private void PlaceContact(Player p,bool menu)
        {
            Shot? chosen=null;
            if(!menu && Life==1 && (pilot.RepeatRescue || !LastAtCutoff || pilot.OutputRace && !room.Host)) chosen=opening[0];
            else
            {
                System.Collections.Generic.IEnumerable<Shot> shots=room.Host?native.Values:local.Values;
                foreach(var shot in shots)
                {
                    int n=Step-shot.Born;
                    if(n<38 || n>96 || pilot.OutputRace && room.Host && shot.Born<=racerBorn) continue;
                    var pos=shot.Position(n);
                    if(Mathf.Abs(pos.x)<4 || Mathf.Abs(pos.x)>8 || pos.y<1 || pos.y>8) continue;
                    if((menu || pilot.Wipe) && Vector2.Distance(pos,SuikaPatternTest.Center(pilot.heart))<1.5f) continue;
                    chosen=shot;
                    break;
                }
            }
            if(chosen==null) return;
            if((!menu || pilot.MenuFault) && LethalLife && !p.Invincible) p.CurHP=1;
            if(p.Invincible) probePlaced=true;
            else armedShot=chosen.Id;
            var target=chosen.Position(Step-chosen.Born);
            Player.Rigidbody2D.linearVelocity=Vector2.zero;
            HeroPlaytestTest.At(pilot.actor,p.transform.position+(Vector3)(target-SuikaPatternTest.Center(pilot.heart)));
        }

        private void CheckRescue(int age)
        {
            if(!room.Host && cutoff>0 && age==cutoff) cutoffPending=pendingDamage.Count;
            if(room.Host && localCutoff>0 && age==localCutoff)
            {
                localPending=pendingDamage.Count;
                Plugin.Log.LogInfo($"RESCUE local cutoff {age} elapsed={localWait:F4} pending={localPending}");
            }
            DrainDamage();
            var actor=pilot.actor;
            var p=actor.Player;
            if(RepeatVictim && firstRecovery==0 && dying==1)
            {
                if(p.复活中) sawRevival=true;
                else if(sawRevival)
                {
                    CheckItemRecovery();
                    firstRecovery=age;
                    sawRevival=false;
                }
            }
            if(invalidEvent || dying>(RepeatVictim?2:FinalLife-1) || peerRestored && PeerDown)
                throw new InvalidOperationException($"Rescue state P{actor.Id} events={events} dying={dying}");
            if(PeerDown)
            {
                if(pilot.remoteRenderer.enabled || pilot.flight.activeSelf)
                    throw new InvalidOperationException("Downed teammate still active");
                peerHiddenSteps++;
            }
            if(peerRestored && pilot.poses.Ready && pilot.remoteRenderer.enabled && pilot.remoteRenderer.gameObject.activeInHierarchy) peerVisibleSteps++;
            if(actor.Dead)
            {
                if(!p.Die || !p.IsDie || p.CurHP!=0 || Player.Rigidbody2D.simulated ||
                    pilot.heart.enabled || pilot.localRenderer.enabled || dying!=(RepeatVictim?2:Life))
                    throw new InvalidOperationException($"Failed down isolation P{actor.Id} HP={p.CurHP} sim={Player.Rigidbody2D.simulated} core={pilot.heart.enabled} renderer={pilot.localRenderer.enabled}");
                if(downStep==0 && pendingDamage.Count==0)
                {
                    losses++;
                    damageSteps.Add(age);
                    downStep=Step;
                    downAt=Time.realtimeSinceStartupAsDouble;
                    if(room.Host && !PeerDown)
                    {
                        confirmedAt=downAt;
                        commandSent=false;
                        cutoff=0;
                        survivorReady=false;
                    }
                    pilot.Send(Control.Down,w=>w.Put(Life));
                    Plugin.Log.LogInfo($"RESCUE down P{actor.Id} tick={age}");
                }
                downSamples++;
            }
            else if(Life==FinalLife)
            {
                if(!p.Invincible && protectionEnded==0) protectionEnded=Step-restoredStep;
                if(p.CurHP==restoredHP-1 && postHit==0 && pendingDamage.Count==0)
                {
                    if(!p.Invincible || protectionEnded==0 || events!=4*(Life-1)+3)
                        throw new InvalidOperationException("Invalid post-revival hit");
                    losses++;
                    damageSteps.Add(age);
                    postHit=Step-restoredStep;
                    Plugin.Log.LogInfo($"RESCUE post-hit P{actor.Id} after={postHit} protection={protectionEnded}");
                }
            }
        }

        // StageRun scopes the epoch. Each command is unique within the affected life.
        private readonly Dictionary<(Control kind,int life),byte[]> received=new();
        internal readonly Dictionary<Control,byte[]> Sent=new();
        private int duplicates;
        private void ReplayFirstLife()
        {
            foreach(var pair in Sent) pilot.Send(pair.Key,w=>w.Put(pair.Value));
        }

        internal void ReceiveRescue(Control kind,NetDataReader r)
        {
            var payload=r.GetRemainingBytes();
            r=new NetDataReader(payload);
            Protocol.Require(r,4);
            int life=r.GetInt();
            // Test-only application loss before deduplication, after reliable delivery.
            if(FreeGuest && kind==Control.Cutoff && ++cutoffAttempts<=LostRequests) return;
            if(pilot.FreeTrial && room.Host && kind==Control.SurvivorReady && ++receipts<=LostReceipts) return;
            if(RepeatVictim && kind==Control.Cutoff && ++cutoffAttempts<=epoch) return;
            if(!pilot.RepeatItems && pilot.ItemTrial && room.Host && kind==Control.SurvivorReady && ++receipts<=epoch) return;
            if(received.TryGetValue((kind,life),out var prior))
            {
                if(!payload.SequenceEqual(prior)) throw new InvalidOperationException($"Conflicting rescue {kind}");
                duplicates++;
                if(pilot.GuestDeadline && kind==Control.Cutoff && survivorReady) SendSurvivor();
                return;
            }
            received.Add((kind,life),payload);
            switch(kind)
            {
                case Control.Down when life==PeerLife && !PeerDown:
                    PeerDown=true;
                    peerDownAt=Time.realtimeSinceStartupAsDouble;
                    peerRestored=false;
                    localCutoff=0;
                    if(!room.Host)
                    {
                        cutoff=0;
                        survivorReady=false;
                    }
                    pilot.poses.Clear();
                    pilot.remoteRenderer.enabled=false;
                    if(pilot.flight.activeSelf) pilot.flightEffects.Release(pilot.flight);
                    if(room.Host && !pilot.actor.Dead)
                    {
                        confirmedAt=Time.realtimeSinceStartupAsDouble;
                        commandSent=false;
                    }
                    break;
                case Control.Cutoff when !room.Host && life==PeerLife && PeerDown && cutoff==0:
                    Protocol.Require(r,4);
                    cutoff=r.GetInt();
                    if(FreeGuest ? cutoff<=0 || cutoff!=damageThrough :
                        cutoff<=Step-playbackStart || cutoff>confirmed || confirmed-cutoff>(RepeatVictim?1:0))
                        throw new InvalidOperationException($"Invalid revive cutoff {cutoff} at {Step-playbackStart} confirmed={confirmed}");
                    break;
                case Control.SurvivorReady when room.Host && life==Life && pilot.actor.Dead && !PeerDown && cutoff>0:
                    Protocol.Require(r,12);
                    if(r.GetInt()!=cutoff || survivorReady) throw new InvalidOperationException("Unexpected survivor acknowledgement");
                    survivorPosition=new Vector3(Protocol.Float(r),Protocol.Float(r),0);
                    survivorReady=true;
                    break;
                case Control.Revive when !room.Host && life==Life && pilot.actor.Dead && !PeerDown:
                    Protocol.Require(r,8);
                    if(pilot.RepeatRescue && Life==1)
                    {
                        guestPause=true;
                        Plugin.Instance.OpenPause();
                    }
                    RestoreLocal(new Vector3(Protocol.Float(r),Protocol.Float(r),0));
                    break;
                case Control.Restored when PeerDown && life==PeerLife+1:
                    PeerLife=life;
                    PeerDown=false;
                    peerRestored=true;
                    pilot.Send(Control.Resume,w=>w.Put(life));
                    if(pilot.RepeatRescue && PeerLife==3) ReplayFirstLife();
                    break;
                case Control.Resume when awaitingResume && life==Life:
                    awaitingResume=false;
                    handshake=true;
                    if(pilot.HostRepeat && Life==2)
                    {
                        pauseTarget=Step+25;
                        pilot.Send(Control.PauseTarget,w=>w.Put(pauseTarget));
                    }
                    if(pilot.RepeatRescue && Life==3) ReplayFirstLife();
                    break;
                default: throw new InvalidOperationException($"Unexpected rescue {kind} life={life}");
            }
            if(r.AvailableBytes!=0) throw new InvalidOperationException($"Trailing rescue data {kind}");
        }

        private int pauseTarget,peerPausedStep;
        private double frozenAt;

        internal void ReceivePauseStep(Control kind,NetDataReader r)
        {
            Protocol.Require(r,4);
            int value=r.GetInt();
            if(kind==Control.PauseTarget && !room.Host && pauseTarget==0 && value>Step && value<=Step+60)
                pauseTarget=value;
            else if(kind==Control.PauseReached && value>0 && value==pauseTarget && peerPausedStep==0)
                peerPausedStep=value;
            else throw new InvalidOperationException($"Unexpected pause step {kind} {value} at {Step}");
        }

        internal void FinishPauseStep()
        {
            if(pilot.MenuRace && Step==383) PausePanel.Instance.Show();
            if(Step==pauseTarget) Plugin.Instance.ApplyPauseState(true);
            else if(commitResumed && Step==pauseTarget+1)
            {
                resumedStep=Step;
                if(pilot.MenuPilot) FinishMenu();
            }
        }

        private int resumedStep;
        internal void CheckPauseBarrier()
        {
            if(room.Host && commitPaused && !commitResumed && peerPausedStep==pauseTarget && pilot.pauseUntil==0)
                pilot.pauseUntil=Time.realtimeSinceStartup+.5f;
        }

        private int cutoff,cutoffPending,decisionTick;
        private bool survivorReady,teamDown;
        private Vector3 survivorPosition;

        private void TickRescue()
        {
            if(Plugin.Instance.Paused || Time.timeScale<=0 || CoopSession.Finished || pendingDamage.Count!=0) return;
            if(!room.Host)
            {
                // The guest follows a delayed timeline. No grant until the cutoff step has
                // actually run and its async hits have finished. Down supersedes Ready.
                if(cutoff==0 || survivorReady || pilot.actor.Dead || Step-playbackStart<cutoff) return;
                if(pilot.GuestDeadline && !GuestSurvived()) return;
                survivorReady=true;
                if(pilot.HostRepeat || pilot.MenuRecovery) revivals.Add(Time.realtimeSinceStartupAsDouble-peerDownAt);
                survivorPosition=Player.Rigidbody2D.position;
                SendSurvivor();
                return;
            }
            if(pauseQueued && !awaitingResume && !PeerDown)
            {
                pauseQueued=false;
                if(guestPause) Plugin.Instance.SetPauseFromGuest(true);
                else Plugin.Instance.OpenPause();
                if(pilot.ReviveTiming) pilot.pauseUntil=Time.realtimeSinceStartup+.45f;
                return;
            }
            if(PeerDown && pilot.actor.Dead)
            {
                if(downStep==0 || teamDown) return;
                teamDown=true;
                decisionTick=Step-firstStep;
                Plugin.Log.LogInfo($"RESCUE team down epoch={epoch} tick={decisionTick} cutoff={cutoff}");
                return;
            }
            if(pilot.GuestDeadline)
            {
                if(cutoff>0 && !survivorReady && Time.realtimeSinceStartupAsDouble>=receiptDeadline)
                {
                    if(deadlineSends<(pilot.FreeTrial?5:3)) SendDeadline();
                    else deadlineAborted=true;
                }
                if(survivorReady && endEvents==0)
                {
                    var boss=Boss.Instance;
                    if(boss.CurrentDurationTime!=1 || boss.StageDuration || !pilot.actor.Dead)
                        throw new InvalidOperationException("Unexpected timeout release");
                    boss.StageDuration=true;
                    boss.CurrentDurationTime--;
                    if(endEvents!=1) throw new InvalidOperationException("Timeout did not end stage");
                }
                return;
            }
            if(confirmedAt==0 || commandSent) return;
            double elapsed=Time.realtimeSinceStartupAsDouble-confirmedAt;
            if(elapsed<CoopSession.ReviveDelay || PeerDown && localCutoff==0) return;
            if(pilot.actor.Dead && !survivorReady)
            {
                if(cutoff==0)
                {
                    cutoff=Step-firstStep;
                    hostWait=elapsed;
                    pilot.Send(Control.Cutoff,w=>{w.Put(Life);w.Put(cutoff);});
                    Plugin.Log.LogInfo($"RESCUE cutoff {cutoff} after={hostWait:F4}");
                }
                return;
            }
            if(!PeerDown && !pilot.actor.Dead) throw new InvalidOperationException("Missing downed actor");
            if(PeerDown)
            {
                remoteWait=elapsed;
                revivals.Add(elapsed);
            }
            else hostWait=elapsed;
            commandSent=true;
            var point=(PeerDown?pilot.actor.Player.transform.position:survivorPosition)+Vector3.left*1.5f;
            Plugin.Log.LogInfo($"RESCUE grant P{(PeerDown?2:1)} after={elapsed:F3} at={point}");
            if(PeerDown)
            {
                pilot.Send(Control.Revive,w=>{w.Put(PeerLife);w.Put(point.x);w.Put(point.y);});
                if(pilot.ReviveTiming)
                {
                    Plugin.Instance.OpenPause();
                    if(!pauseQueued || Plugin.Instance.Paused) throw new InvalidOperationException("Pause not queued");
                }
            }
            else RestoreLocal(point);
        }

        private void RestoreLocal(Vector3 point)
        {
            var actor=pilot.actor;
            var p=actor.Player;
            downSeconds=Time.realtimeSinceStartupAsDouble-downAt;
            if(Plugin.Instance.Paused || Time.timeScale<=0 || downStep==0 || downSeconds<CoopSession.ReviveDelay || pendingDamage.Count!=0 || Life>=FinalLife)
                throw new InvalidOperationException($"Premature restore {downSeconds}");
            var colliders=actor.DeathColliders;
            var renderers=actor.DeathRenderers;
            CoopSession.RestoreActor(actor);
            BaseMonoSingleTon<GameManager>.Instance.CanOparte=true;
            Player.CanShoot=Player.CanLevelShoot=false;
            spawn=new Vector3(point.x,point.y,p.transform.position.z);
            HeroPlaytestTest.At(actor,spawn);
            restoredStep=Step;
            restoredHP=p.CurHP;
            restoredEnergy=p.Energy;
            if(actor.Dead || p.Die || p.IsDie || p.CurHP!=p.MaxHP || p.Energy!=p.MaxEnergy ||
                !Player.Rigidbody2D.simulated || !pilot.heart.enabled || !p.Invincible ||
                Player.CurrentState.State!=State.Normal || Player.PlayerCantOprate>0 || p.m_Hiting ||
                colliders.Any(c=>c && !c.enabled) || renderers.Any(r=>r && !r.enabled) ||
                p.StageNoHit!=0 || Player.AllStageNoHit!=0)
                throw new InvalidOperationException($"Restore failed P{actor.Id} hp={p.CurHP}/{p.MaxHP} energy={p.Energy}/{p.MaxEnergy} normal={Player.CurrentState.State} core={pilot.heart.enabled} protection={p.Invincible} grade={p.StageNoHit}/{Player.AllStageNoHit}");
            revivals.Add(downSeconds);
            Life++;
            if(Life<FinalLife) downStep=0;
            probePlaced=false;
            handshake=false;
            awaitingResume=true;
            pilot.actionStep=Step;
            pilot.sample=Player.Rigidbody2D.position;
            pilot.Send(Control.Restored,w=>w.Put(Life));
            Plugin.Log.LogInfo($"RESCUE restored P{actor.Id} after={downSeconds:F3} at={spawn}");
        }

        private void VerifyRescue()
        {
            if(pilot.RepeatRescue)
            {
                int perLife=pilot.HostRepeat && !room.Host?3:2;
                if(revivals.Count!=2 || revivals.Any(t=>t<CoopSession.ReviveDelay) || duplicates!=perLife ||
                    received.Count!=2*perLife || !commitPaused || !commitResumed || pilot.pauses!=1 ||
                    pilot.HostRepeat && (resumedStep!=pauseTarget+1 || !survivorReady || cutoff<=0) ||
                    !room.Host && Won!=true ||
                    PeerDown || pilot.actor.Dead || awaitingResume || invalidEvent ||
                    Player.HitTimes-hitBaseline!=losses || GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=losses ||
                    (room.Host!=pilot.HostRepeat ? Life!=1 || PeerLife!=3 || !peerRestored || events!=0 || peerHiddenSteps==0 || peerVisibleSteps==0
                        : Life!=3 || PeerLife!=1 || !handshake || dying!=2 || protectedEntries<2 ||
                          (pilot.HostRepeat ? losses!=2 || events!=8 || !probePlaced || pilot.actor.Player.CurHP!=restoredHP
                              : losses!=3 || events!=11 || postHit<=protectionEnded || protectionEnded==0)))
                    throw new InvalidOperationException("Incomplete repeated rescue");
                return;
            }
            if(pilot.Wipe)
            {
                int expected=LethalTick;
                if(ReverseConflict && room.Host && (localWait<CoopSession.ReviveDelay ||
                    localPending!=1 || damageSteps.Count!=1 || damageSteps[0]<=localCutoff || decisionTick<=localCutoff))
                    throw new InvalidOperationException("Missing last-host lethal conflict");
                if(!PeerDown || !pilot.actor.Dead || downStep==0 || !CoopSession.Finished ||
                    Life!=1 || PeerLife!=1 || commandSent || awaitingResume || peerRestored || handshake ||
                    survivorReady || restoredStep!=0 || pilot.actor.Player.CurHP!=0 || invalidEvent ||
                    events!=4 || dying!=1 || requests.Count!=1 || losses!=1 || damageSteps[0]<expected ||
                    Player.HitTimes-hitBaseline!=1 || GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=1 ||
                    room.Host && (!teamDown || decisionTick<damageSteps[0]) || !room.Host && Won!=false ||
                    epoch==1 && cutoff!=0 || epoch==2 && (cutoff<=34 ||
                        (room.Host ? hostWait<CoopSession.ReviveDelay || decisionTick<=cutoff : cutoffPending!=1)))
                    throw new InvalidOperationException($"Team defeat mismatch epoch={epoch} cutoff={cutoff} pending={cutoffPending} decision={decisionTick}");
                return;
            }
            if(pilot.ReviveTiming && (!heldAtExpiry || pilot.pauses!=2 ||
                !commitPaused || !commitResumed || duplicates!=received.Count || duplicates!=(room.Host?4:5) || pauseStart<=0 ||
                pauseStart>=CoopSession.ReviveDelay || pauseEnd<=CoopSession.ReviveDelay ||
                cutoff<=0 || !survivorReady || (room.Host
                    ? localCutoff<=0 || localPending!=0 || remoteWait<pauseEnd || hostWait<CoopSession.ReviveDelay
                    : downSeconds<pauseEnd)))
                throw new InvalidOperationException($"Missing timing coverage {pauseStart}/{pauseEnd} at {cutoff}");
            if(losses!=2 || Life!=2 || PeerLife!=2 || !peerRestored || !handshake || downSamples==0 ||
                peerHiddenSteps==0 || peerVisibleSteps==0 || protectedEntries==0 || protectionEnded<=0 ||
                postHit<=protectionEnded || events!=7 || dying!=1 || requests.Count!=2 || invalidEvent ||
                Player.HitTimes-hitBaseline!=2 || GameManager.StatisticsMgr.HitTimes-statisticsBaseline!=2 ||
                pilot.actor.Player.CurHP!=restoredHP-1 || !room.Host && Won!=true)
                throw new InvalidOperationException($"Incomplete rescue P{pilot.actor.Id} local={Life} remote={PeerLife} post={postHit}");
        }
    }
}
#endif
