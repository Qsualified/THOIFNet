using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Net;
using BepInEx;
using HarmonyLib;
using Stopwatch=System.Diagnostics.Stopwatch;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class NetworkSession : IDisposable
{
    internal static NetworkSession? Instance;
    internal HeroPairSession? Pair { get; private set; }
    private bool pairSaveFailed;
    private readonly Queue<byte[]> historyIncoming=new();
    private readonly Queue<(int Revision,byte[] Data)> revisionIncoming=new();
    private readonly Queue<(int Revision,byte[] Data,long QueuedAt)> revisionOutgoing=new();
    private (uint Epoch,bool Paused,bool Rejected)? futurePause;
    private readonly Queue<(NetPeer? Source,byte[]? Data,int Length,byte Channel,DeliveryMethod Delivery,long SocketAt,long EventAt,Action? Callback)> deferred=new();
    private bool pollingBeforePhysics;
    private bool deferredControl,receivingAuthorityBatch;
    private readonly NetDataReader deferredReader=new();
    private readonly long clockOriginTicks=Stopwatch.GetTimestamp();
    private readonly double clockOriginSeconds=Time.realtimeSinceStartupAsDouble;
    private int pairIncomingBytes;
    internal readonly bool Host;
    internal bool Connected => peer!=null && peer.ConnectionState==ConnectionState.Connected;
    internal bool RemoteReady;
    internal bool InBattle;
    internal bool WorldActive => CoopSession.Mode switch
    {
        CoopMode.Hero => CoopSession.RequireHeroFlow() is { Leaving: false } run && (run.CampEntered || run.Level >= 0),
        CoopMode.BossLobby => CoopSession.CampScene is { CampEntered:true, Leaving:false },
        CoopMode.BossBattle => InBattle,
        _ => false
    };
    internal int LocalPort => manager.LocalPort;
    internal int Ping => peer?.RoundTripTime ?? 0;
    internal uint Epoch;
    internal long SentBytes => manager.Statistics.BytesSent;
    internal long ReceivedBytes => manager.Statistics.BytesReceived;
    internal int MaxSnapshotSize => Math.Min(Protocol.MaxDatagram,peer!.GetMaxSinglePacketSize(DeliveryMethod.Unreliable));
    internal int MaxReliableDatagram => Math.Min(Protocol.MaxDatagram,peer!.GetMaxSinglePacketSize(DeliveryMethod.ReliableOrdered));
    internal readonly WorldReplication World;
    internal readonly NetworkTiming Timing=new NetworkTiming();
    internal readonly ClientPrediction Prediction;
    internal readonly ClientInputs Inputs;
    internal readonly ActorActions Actions;
    internal readonly EquipmentLobby Lobby;
    internal uint AppliedInputSequence;
    private float appliedInputFixedTime;
    private double physicsClockOffset=double.PositiveInfinity;
    private int appliedInputDirection;
    private sealed class SprintResult {internal long DecodedAt;internal bool Started;internal InputBlock Block;}
    private readonly Dictionary<uint,SprintResult> sprintResults=new Dictionary<uint,SprintResult>();
    private ActionResult activeSprint,activeShoot;
    private uint jumpIntent,shootIntent,spellIntent;
    private bool defaultShootIntent;
    internal readonly FireStartupFeedback FireStartup=new();
    private ushort spellButton;
    internal static readonly HarmonyLib.AccessTools.FieldRef<PlayerJump,float> JumpBuffer=
        HarmonyLib.AccessTools.FieldRefAccess<PlayerJump,float>("按下跳跃了");

    internal bool StartSprint(uint edge)
    {
        var actor=ActorContexts.Actors[1];
        if(!sprintResults.TryGetValue(edge,out var result) || actor.StartedSprintInput==edge) return false;
        actor.StartedSprintInput=edge;actor.ActionInput=edge;
        result.Started=true;
        ActionDiagnostics.Record(InputEventKind.SprintAsyncStart,actor,edge);
        return true;
    }
    internal ActionResult? SprintTransition(CoopActor actor,State state,uint edge)
    {
        if(state is State.Sprint or State.Fly)
        {
            if(!sprintResults.TryGetValue(edge,out var pending)) return null;
            if(activeSprint.Edge!=0) SendActionResult(activeSprint.End(ActionStatus.Cancelled));
            sprintResults.Remove(edge);
            var mode=state==State.Sprint?ActionMode.Sprint:ActionMode.Fly;
            RecordSprint(actor,edge,pending,state==State.Sprint?InputOutcome.Sprint:InputOutcome.Fly);
            activeSprint=new ActionResult(edge,32,ActionStatus.Accepted,mode,Time.realtimeSinceStartup);
            return activeSprint;
        }
        if(activeSprint.Edge==0) return null;
        var ended=activeSprint.End(state==State.Normal && !actor.Dead?ActionStatus.Completed:ActionStatus.Cancelled);
        activeSprint=default;
        return ended;
    }
    internal void FinishSprint(uint edge,ActionStatus status)
    {
        if(!sprintResults.Remove(edge,out var result)) return;
        var actor=ActorContexts.Actors[1];using(actor.Enter()) RecordSprint(actor,edge,result,InputOutcome.Rejected);
        SendActionResult(new ActionResult(edge,32,status));
    }
    private void RecordSprint(CoopActor actor,uint edge,SprintResult result,InputOutcome outcome)
    {
        if(outcome==InputOutcome.Sprint) AcceptedSprints++;
        else if(outcome==InputOutcome.Fly) AcceptedFlights++;
        else RejectedSprints++;
        sprintTransitions[(int)outcome].Record((float)((Stopwatch.GetTimestamp()-result.DecodedAt)*1000.0/Stopwatch.Frequency));
        var block=outcome!=InputOutcome.Rejected?InputBlock.None:result.Block==InputBlock.None?InputBlock.NoTransition:result.Block;
        ActionDiagnostics.Record(InputEventKind.Result,actor,edge,block,outcome:outcome);
    }
    internal void SendActionResult(ActionResult result)
    {
        if(!Connected) return;
#if THOIFNET_TEST
        if(FireStartupTest.Enabled) FireStartupTest.HostDecision(Epoch,result);
#endif
        var w=BeginMessage(Message.ActionResult);
        w.Put(Epoch);Protocol.WriteActionResult(w,result);
        SendWritten(Message.ActionResult);
    }
    internal void AcceptJump()
    {
        if(jumpIntent==0) return;
        SendActionResult(new ActionResult(jumpIntent,16,ActionStatus.Accepted,ActionMode.Jump,Time.realtimeSinceStartup));
        jumpIntent=0;
    }
    internal void AcceptShot(CoopActor actor,bool eligibleDefault)
    {
        if(shootIntent==0) return;
        bool defaultWeapon=DefaultFireRules.Equipped(actor.Player);
        if(defaultShootIntent && !eligibleDefault)
        {
            RejectUnstartedDefaultFire();
            return;
        }
        activeShoot=new ActionResult(shootIntent,64,ActionStatus.Accepted,
            defaultWeapon && eligibleDefault?ActionMode.DefaultShoot:ActionMode.Shoot,Time.realtimeSinceStartup);
        SendActionResult(activeShoot);shootIntent=0;defaultShootIntent=false;
    }
    internal void RejectUnstartedDefaultFire()
    {
        if(!defaultShootIntent || shootIntent==0) return;
        SendActionResult(new ActionResult(shootIntent,64,ActionStatus.Rejected));
        shootIntent=0;defaultShootIntent=false;
    }
    internal void AcceptSpell()
    {
        if(spellIntent==0) return;
        SendActionResult(new ActionResult(spellIntent,spellButton,ActionStatus.Accepted,
            spellButton==128?ActionMode.SpellE:ActionMode.SpellQ,Time.realtimeSinceStartup));
        spellIntent=0;
    }
    private void EndShooting(ActionStatus status)
    {
        if(shootIntent!=0) SendActionResult(new ActionResult(shootIntent,64,
            defaultShootIntent && status==ActionStatus.Completed?ActionStatus.Rejected:ActionStatus.Cancelled));
        if(activeShoot.Edge!=0) SendActionResult(activeShoot.End(status));
        shootIntent=0;defaultShootIntent=false;activeShoot=default;
    }
    private void Ack(uint edge,uint sequence)
    {
        if(!Connected) return;
        var w=BeginMessage(Message.InputAck);
        Protocol.WriteInputAck(w,Epoch,edge,sequence);
        SendWritten(Message.InputAck);
    }
    private uint lastEdge,playerStateSequence;
    private uint? lastPlayerState;
    private uint lastPreparedEpoch;
    private readonly RemoteInputState remoteInput=new();
    internal int AppliedEdges,AcceptedSprints,AcceptedFlights,RejectedSprints;
    private readonly Metric[] sprintTransitions=new Metric[(int)InputOutcome.Fly+1];
    private long edgesConsumed,edgesExpired,edgesCancelled,edgesAppliedToGameInput,edgesProcessedWithoutApply;
    internal int ReliableBacklog
    {
        get
        {
            int total=revisionOutgoing.Count;
            if(peer!=null)
                for(byte channel=0;channel<Protocol.ChannelsCount;channel++)
                {
                    var stats=peer.GetReliableQueueCounts(channel,true);
                    total+=stats.InFlight+stats.Queued;
                }
            return total;
        }
    }

    private int priorityFrame=-1,priorityBytes;
    private void CountPriority(int bytes)
    {
        if(priorityFrame!=Time.frameCount) {priorityFrame=Time.frameCount;priorityBytes=0;}
        priorityBytes+=bytes;
    }
    internal int RegularSnapshotBudget => Protocol.RegularSnapshotBudget(priorityFrame==Time.frameCount?priorityBytes:0,ReliableBacklog,MaxSnapshotSize);
    internal int PairSendBudget
    {
        get
        {
            var stats=peer!.GetReliableQueueCounts(Protocol.PairChannel,true);
            return Protocol.PairFrameBudget(stats.InFlight,stats.Queued,MaxReliableDatagram);
        }
    }
    internal bool PairIdle
    {
        get
        {
            var stats=peer!.GetReliableQueueCounts(Protocol.PairChannel,true);
            return stats.InFlight==0 && stats.Queued==0;
        }
    }
    internal object Report=>new {Preparation=new {Lobby.Selecting,Lobby.Revision,Ready=(bool[])Lobby.Ready.Clone(),Warmed=(uint[])Lobby.Warmed.Clone()},Presentation=RoundPresentation.Report,InBattle,Paused=Plugin.Instance.Paused,Finished=CoopSession.Finished,Timing.CameraSamples,Timing.PredictionSamples,BufferMs=Timing.BufferSeconds*1000,SnapshotAgeMs=Timing.SnapshotAge*1000,JitterMs=Timing.JitterSeconds*1000,MaxArrivalGapMs=Timing.MaxGapSeconds*1000,SnapshotLossEstimatePercent=Timing.EstimatedLoss,ReliableBacklog,ReliableChannels=ReliableChannelReport(),Traffic=TrafficReport(),ClientInputAck=Host?null:Inputs.AckReport,HostInput=Host?HostInputReport:null,Latency=LatencyReport,PendingSprints=sprintResults.Count,AppliedEdges,AcceptedSprints,AcceptedFlights,RejectedSprints,InputTrace=ActionDiagnostics.Report,Visuals=BattleVisuals.Report,Tips=CombatTips.Report,ClientSentEdges=Inputs.SentEdges,ClientAcknowledgedEdges=Inputs.AcknowledgedEdges,InputAckAverageMs=Inputs.AckAverageMs,InputResults=Inputs.ResultTrace,FireStartup=Host?null:FireStartup.Report,Prediction=Prediction.Report,ActionsReceived=Actions.Received,LateActions=Actions.Late};

    private object HostInputReport=>new {
        Scope="Consumed advances the edge waterline. AppliedToGameInput calls the native input path. Expired and Cancelled edges are consumed without reactivation. Sprint outcomes measure local host decode to native transition or rejection.",
        Consumed=edgesConsumed,Expired=edgesExpired,Cancelled=edgesCancelled,AppliedToGameInput=edgesAppliedToGameInput,
        ProcessedWithoutApply=edgesProcessedWithoutApply,NotProcessed=edgesConsumed-edgesAppliedToGameInput-edgesProcessedWithoutApply,
        SprintDecodeToTransitionMs=new {Sprint=sprintTransitions[(int)InputOutcome.Sprint].Report,
            Fly=sprintTransitions[(int)InputOutcome.Fly].Report,Rejected=sprintTransitions[(int)InputOutcome.Rejected].Report}
    };

    // Index 0 is the unreliable stream; 1–5 are the five reliable channels.
    private struct TrafficCount
    {
        internal long SentBytes,ReceivedBytes,SentPackets,ReceivedPackets;
        internal object Report(double seconds)=>new {SentBytes,ReceivedBytes,SentPackets,ReceivedPackets,
            SendBytesPerSecond=SentBytes/seconds,ReceiveBytesPerSecond=ReceivedBytes/seconds,
            SendPacketsPerSecond=SentPackets/seconds,ReceivePacketsPerSecond=ReceivedPackets/seconds};
    }
    private const int MessageCount=(int)Message.Practice+1;
    private readonly TrafficCount[,] traffic=new TrafficCount[Protocol.ChannelsCount+1,MessageCount];
    private readonly TrafficCount[] channelTraffic=new TrafficCount[Protocol.ChannelsCount+1];
#if THOIFNET_TEST
    internal long[] Wp0Traffic()
    {
        var bytes=new long[channelTraffic.Length*2];
        for(int i=0;i<channelTraffic.Length;i++)
        {
            bytes[i*2]=channelTraffic[i].SentBytes;
            bytes[i*2+1]=channelTraffic[i].ReceivedBytes;
        }
        return bytes;
    }
#endif
    private void CountTraffic(Message type,byte channel,bool reliable,int bytes,bool send)
    {
        int stream=reliable?channel+1:0;
        ref var message=ref traffic[stream,(int)type];
        ref var total=ref channelTraffic[stream];
        if(send) {message.SentBytes+=bytes;message.SentPackets++;total.SentBytes+=bytes;total.SentPackets++;}
        else {message.ReceivedBytes+=bytes;message.ReceivedPackets++;total.ReceivedBytes+=bytes;total.ReceivedPackets++;}
    }

    private object TrafficReport()
    {
        var seconds=Math.Max(.001,(Stopwatch.GetTimestamp()-clockOriginTicks)/(double)Stopwatch.Frequency);
        var wire=new TrafficCount {SentBytes=SentBytes,ReceivedBytes=ReceivedBytes,SentPackets=manager.Statistics.PacketsSent,
            ReceivedPackets=manager.Statistics.PacketsReceived};
        return new {Scope="Average since session construction. App messages count payload bytes, with one packet per message at the LiteNetLib boundary. UDP includes framing, fragmentation, merging, ACKs and resends.",
            Seconds=seconds,Udp=wire.Report(seconds),Channels=Enumerable.Range(0,channelTraffic.Length).Select(stream=>new {
                Channel=Math.Max(0,stream-1),Delivery=stream==0?"Unreliable":"ReliableOrdered",Total=channelTraffic[stream].Report(seconds),
                Messages=Enumerable.Range(1,MessageCount-1).Where(type=>traffic[stream,type].SentPackets+traffic[stream,type].ReceivedPackets>0)
                    .Select(type=>new {Message=((Message)type).ToString(),Traffic=traffic[stream,type].Report(seconds)}).ToArray()
            }).ToArray()};
    }

    private readonly (int InFlight,int Queued,double OldestUnacknowledgedMs,double OldestQueuedMs,long Retransmissions)[] reliablePeaks=
        new (int,int,double,double,long)[Protocol.ChannelsCount];
    private int peakReliableBacklog,peakRevisionWaiting;
    private double peakRevisionWaitingMs;

    internal void ObserveReliableQueues()
    {
        int backlog=revisionOutgoing.Count;
        peakRevisionWaiting=Math.Max(peakRevisionWaiting,backlog);
        peakRevisionWaitingMs=Math.Max(peakRevisionWaitingMs,RevisionWaitingMs);
        if(peer!=null)
            for(byte channel=0;channel<Protocol.ChannelsCount;channel++)
            {
                var stats=peer.GetReliableQueueStats(channel,true);
                ref var peak=ref reliablePeaks[channel];
                peak=(Math.Max(peak.InFlight,stats.InFlight),Math.Max(peak.Queued,stats.Queued),
                    Math.Max(peak.OldestUnacknowledgedMs,stats.OldestUnacknowledgedMs),Math.Max(peak.OldestQueuedMs,stats.OldestQueuedMs),
                    peer.GetReliableRetransmissions(channel,true));
                backlog+=stats.InFlight+stats.Queued;
            }
        peakReliableBacklog=Math.Max(peakReliableBacklog,backlog);
    }

    private double RevisionWaitingMs=>revisionOutgoing.TryPeek(out var packet)?
        (Stopwatch.GetTimestamp()-packet.QueuedAt)*1000.0/Stopwatch.Frequency:0;

    private object ReliableChannelReport()
    {
        ObserveReliableQueues();
        var channels=new object[Protocol.ChannelsCount];
        for(byte channel=0;channel<channels.Length;channel++)
        {
            var stats=peer?.GetReliableQueueStats(channel,true)??default;
            var peak=reliablePeaks[channel];
            channels[channel]=new {Channel=channel,stats.InFlight,stats.Queued,stats.OldestUnacknowledgedMs,stats.OldestQueuedMs,
                Retransmissions=peak.Retransmissions,PeakInFlight=peak.InFlight,PeakQueued=peak.Queued,
                PeakOldestUnacknowledgedMs=peak.OldestUnacknowledgedMs,PeakOldestQueuedMs=peak.OldestQueuedMs};
        }
        return new {Scope="ReliableOrdered. Counts and ages include a point-in-time reading and peaks sampled every 250 ms. Retransmissions count send-window attempts after merging.",
            PeakBacklog=peakReliableBacklog,HistoryWaiting=historyIncoming.Count,RevisionWaitingToReceive=revisionIncoming.Count,
            RevisionWaitingToSend=revisionOutgoing.Count,RevisionWaitingMs,PeakRevisionWaiting=peakRevisionWaiting,PeakRevisionWaitingMs=peakRevisionWaitingMs,Channels=channels};
    }

    private readonly Performance.ReceiveLatency inputReceive=new(),edgeReceive=new(),snapshotReceive=new(),stateReceive=new(),beamReceive=new();
    private readonly Performance.LatencySamples decodeToApply=new(),socketToApply=new(),edgeDecodeToApply=new(),applyToFixed=new(),fixedToSnapshot=new(),fixedToPlayerState=new();
    private long decodedInputAt,decodedInputSocketAt,appliedInputAt,snapshotFixedAt,playerStateFixedAt;
    private uint latencyAppliedSequence,latencyFixedSequence;
    private object LatencyReport=>new {
        Scope="Local Stopwatch durations for this session. Receive timings end at main-thread decode, including any pre-physics deferral, and include stale packets. Host stages sample the first non-blocked Apply and native P2 movement FixedUpdate for the sequence that reaches each stage. Recent distributions retain 4096 samples.",
        Input=inputReceive.Report,InputEdges=edgeReceive.Report,Snapshot=snapshotReceive.Report,PlayerState=stateReceive.Report,PlayerBeam=beamReceive.Report,
        Host=new {DecodeToApplyMs=decodeToApply.Report,SocketToApplyMs=socketToApply.Report,EdgeDecodeToApplyMs=edgeDecodeToApply.Report,ApplyToFixedUpdateMs=applyToFixed.Report,FixedUpdateToCriticalBatchMs=fixedToSnapshot.Report,FixedUpdateToPlayerStateMs=fixedToPlayerState.Report}
    };
    internal void ResetInputLatency() => decodedInputAt=decodedInputSocketAt=appliedInputAt=snapshotFixedAt=playerStateFixedAt=0;

    private void MarkInputApplied(long appliedAt)
    {
        if(decodedInputAt==0) return;
        decodeToApply.Record(appliedAt-decodedInputAt);
        if(decodedInputSocketAt!=0) socketToApply.Record(appliedAt-decodedInputSocketAt);
        decodedInputAt=0;
        appliedInputAt=appliedAt;
        latencyAppliedSequence=remoteInput.Sequence;
    }

    internal void ObserveMovementFixedUpdate(PlayerMove movement)
    {
        if(appliedInputAt==0 || latencyAppliedSequence!=AppliedInputSequence ||
            ActorContexts.Current is not {Id:2,Ready:true} actor || actor.Player.PlayerMove!=movement) return;
        var now=Stopwatch.GetTimestamp();
        applyToFixed.Record(now-appliedInputAt);
        appliedInputAt=0;
        snapshotFixedAt=playerStateFixedAt=now;
        latencyFixedSequence=latencyAppliedSequence;
    }

    internal bool HasUnsentMovementStep => playerStateFixedAt!=0 && latencyFixedSequence==AppliedInputSequence;

    internal void ObserveClock(float sampleTime,long socketAt) =>
        Timing.ObserveClock(sampleTime,NetworkTiming.SocketTime(socketAt,clockOriginTicks,clockOriginSeconds),Ping);

    internal void CriticalSnapshotsQueued()
    {
        if(snapshotFixedAt==0) return;
        fixedToSnapshot.Record(Stopwatch.GetTimestamp()-snapshotFixedAt);
        snapshotFixedAt=0;
    }

    private readonly NetManager manager;
    private NetPeer? peer;
    private readonly NetDataWriter writer=new NetDataWriter();
    private int writingRevision;
    private bool drainingPairExit;
    private float nextInput;
    private uint inputSequence;
    private uint? lastContinuousInput;
    private bool disposed;
    private bool? displayedSelection;
    private float nextSelectionAttempt;
    // A page that failed to load released its mask but left displayedSelection at the value it
    // wanted, so nothing ever retried and the room stayed on the main menu. Clearing it and waiting
    // a bounded interval lets the normal selection tick try again.
    internal void SelectionLoadFailed()
    {
        if(InBattle || !Connected) return;
        displayedSelection=null;nextSelectionAttempt=Time.realtimeSinceStartup+2f;
    }
    private static readonly Lazy<Task<(string Game,string Mod)>> fingerprints=new(() => Task.Run(() =>
        (Fingerprint(typeof(Player).Assembly.Location),Fingerprint(typeof(Plugin).Assembly.Location))));
    internal static Task<(string Game,string Mod)> Fingerprints=>fingerprints.Value;
    internal static string ModHash=>Fingerprints.GetAwaiter().GetResult().Mod;
    internal string Key
    {
        get
        {
            var (game,mod)=Fingerprints.GetAwaiter().GetResult();
            return Protocol.Key(Protocol.Version,game,mod);
        }
    }

#if THOIFNET_TEST
    internal uint FirstTestBossEpoch;
    internal NetworkSession(bool host):this(host,null) {}
#endif
    internal NetworkSession(bool host,(string Directory,string Id)? identity)
    {
        Performance.NewSession();
        Host=host; Instance=this;
        Prediction=new ClientPrediction(this);Inputs=new ClientInputs(this);Actions=new ActorActions(this);Lobby=new EquipmentLobby(this);World=new WorldReplication(this);
        var listener=new EventBasedNetListener();
        manager=new NetManager(listener) {
            AutoRecycle=true, ChannelsCount=Protocol.ChannelsCount, DisconnectTimeout=6000,
            EnableStatistics=true, UpdateTime=2, PingInterval=250
        };
        listener.ConnectionRequestEvent += request => RunAfterPhysics(() => {
            if(!Host) { request.Reject(); return; }
            if(kickedAddresses.Contains(LobbyAddress(request.RemoteEndPoint.Address)))
                request.Reject(new[]{(byte)LobbyDisconnect.Kicked});
            else if(peer!=null || Pair!=null || InBattle || Plugin.Instance.LeavingRoom)
                request.Reject(new[]{(byte)LobbyDisconnect.Full});
            else if(!request.Data.GetRemainingBytesSpan().SequenceEqual(NetDataWriter.FromString(Key).AsReadOnlySpan()))
                request.Reject(new[]{(byte)LobbyDisconnect.Version});
            else peer=request.Accept();
        });
        listener.PeerConnectedEvent += value => RunAfterPhysics(() => {
            peer=value;
            Plugin.Instance.SupersedeStartupPairNotice();
            Plugin.Instance.Status=CoopText.Get(Host?"network.guestConnected":"network.connected");
            Plugin.Log.LogInfo("Peer connected: "+(Host ? "host":"client"));
            try
            {
#if THOIFNET_TEST
                if(identity==null)
                {
                    var directory=HeroPairSession.ProfileDirectory();
                    identity=(directory,HeroPairStore.Identity(directory));
                }
#endif
                var local=identity!.Value;
                Pair=new HeroPairSession(this,local.Directory,local.Id);
                Pair.Hello();
                if(!Host) Plugin.Instance.RememberConnection();
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                Plugin.Instance.PairNotice="勇者身份无法读取："+ex.Message;
                Plugin.Log.LogError(Plugin.Instance.PairNotice); value.Disconnect();
            }
        });
        listener.PeerDisconnectedEvent += (source,info) => {
            if(Host && source!=peer) return;
            var reason=info.Reason;
            byte detail=info.AdditionalData?.AvailableBytes==1?info.AdditionalData.GetByte():(byte)0;
            RunAfterPhysics(()=>OnLobbyPeerLost(source,reason,(LobbyDisconnect)detail));
        };
        listener.NetworkReceiveEvent += Receive;
        listener.NetworkErrorEvent += (_,error) => RunAfterPhysics(() => {
            Plugin.Instance.Status="网络错误："+error;
            Plugin.Log.LogError("UDP network error: "+error);
        });
    }

    internal bool Listen(int port,System.Net.IPAddress? address=null)
    {
#if THOIFNET_TEST
        if (Plugin.LoopbackTest)
        {
            var local=address ?? System.Net.IPAddress.Loopback;
            if (!System.Net.IPAddress.IsLoopback(local)) throw new ArgumentException("测试监听地址必须是回环地址",nameof(address));
            manager.IPv6Enabled=false;
            return manager.Start(local,System.Net.IPAddress.IPv6Loopback,port);
        }
#endif
        return manager.Start(address ?? System.Net.IPAddress.Any,System.Net.IPAddress.IPv6Any,port);
    }
#if THOIFNET_TEST
    internal bool Connect(string address,int port)=>Connect(new IPEndPoint(NetUtils.ResolveAddress(address),port));
#endif
    internal bool Connect(IPEndPoint target)
    {
#if THOIFNET_TEST
        if(Plugin.LoopbackTest)
        {
            if(!IPAddress.IsLoopback(target.Address) || !Listen(0)) return false;
        }
        else
#endif
        if(!manager.Start()) return false;
        peer=manager.Connect(target,Key);
        return peer!=null;
    }

    internal void Begin()=>StartRound(false);

    private bool waitingHeroReturn;
    internal bool CanBeginHero => Host && Connected && !InBattle && !CoopSession.Active &&
        !Lobby.ConfigurationReceived && !waitingHeroReturn && !pairSaveFailed && Pair?.Ready == true &&
        Pair.Store.Current?.Open == null && !Plugin.Instance.LeavingRoom && !Plugin.Instance.LeaveFailed;

    private void EntryPrompt(Action<bool> answer)
    {
        if (File.Exists(Pair!.EntryTip)) { answer(true); return; }
        // Native alert 100039 consumes the local player's first click even on cancel.
        try { File.WriteAllText(Pair.EntryTip, Pair.Local); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Plugin.Instance.PairNotice=CoopText.Get("network.entrySave",ex.Message);
            Plugin.Log.LogError(Plugin.Instance.PairNotice);
            Plugin.Instance.RoomError(Plugin.Instance.PairNotice);
            answer(false);
            return;
        }
        DynamicPanel.Instance.ShowComfirm(100039, () => answer(true), pause:false, () => answer(false));
    }

    internal void BeginHero()
    {
        if (!CanBeginHero) return;
        Epoch++;
        EnterHero();
        waitingHeroReturn = true;
        Send(Message.BeginHero, w => {w.Put(Epoch); w.Put(Pair!.Store.Current!.Open!.Run);});
    }

    internal void ResetScene(uint epoch,bool sameScene=false)
    {
        if(!sameScene) {CombatTips.Release();BattleVisuals.Clear();}
        Plugin.Instance.ResetPauseForRound();
        BattleMusic.Clear();
        if (CoopSession.InHeroFlow) ResetHeroScene();
        Inputs.Dispose();Epoch=epoch; RemoteReady=false; ResetRemoteInput();
        AppliedInputSequence=0;lastPlayerState=null; Timing.Reset(); World.Clear(sameScene);
        ClientSceneLogic.Clear(); EncounterFlow.Clear(); PlayerCollision.Restore();
    }
    private static void ResetHeroScene() => CoopSession.RequireHeroFlow().FixedView.Clear();

    private void EnterHero()
    {
        ResetLobbyStart(entering:true);
        CoopLobbyPage.Hide(false);
        EquipmentUI.Hide(); EncounterUI.Hide(); RoundPresentation.Reset();
        RemoteReady = false;
        CoopSession.Begin(Host, hero: true);
        InBattle = true;
    }

    private bool endingHero;
    internal void EndHero()
    {
        if (!CoopSession.InHeroFlow) return;
        if (!Host) { Send(Message.EndHero, w => w.Put(Epoch)); return; }
        if (!CanTeardown || endingHero || Plugin.Instance.LeavingRoom) return;
        Plugin.Instance.StartCoroutine(TransitionCoroutine.Run(EndHeroBody(),FailHeroExit).GetEnumerator());
    }

    private IEnumerator EndHeroBody()
    {
        endingHero=true;
        try
        {
            if(!QueueHeroExit(CoopSession.RequireHeroFlow())) yield break;
            foreach(var frame in WaitForPairWrites()) yield return frame;
            if(disposed || Plugin.Instance.LeavingRoom) yield break;
            CommitTeardown();
            Plugin.Instance.StartCoroutine(Prepare());
        }
        finally {endingHero=false;}
    }
    internal bool CaptureHero(HeroRun run, int? departingLevel=null, string? phase=null, BattleReward[]? rewards=null, string? operation=null, HeroEnding? ending=null, HeroMeta[]? players=null)
    {
        CoopSession.AssertHeroFlow();
        if (pairSaveFailed || Plugin.Instance.LeavingRoom || run.Leaving) return false;
        try { Pair!.Capture(run,departingLevel,phase,rewards,operation,ending,players); return true; }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            pairSaveFailed=true;
            Plugin.Instance.PairNotice="无法保存结算依据，正在离房："+ex.Message;
            Plugin.Log.LogError(Plugin.Instance.PairNotice);
            Plugin.Instance.LeaveRoom();
            return false;
        }
    }
    internal bool SaveHeroPurchase(int actor,uint revision,HeroMeta result)
    {
        if (pairSaveFailed) return false;
        var pair=Pair!;
        var run=CoopSession.RequireHeroFlow();
        try
        {
            pair.SavePurchase($"{pair.Store.Current!.Open!.Run}/{run.Camp.Visit}/{pair.Owner(actor)}/{revision}",actor,result);
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            pairSaveFailed=true;
            Plugin.Instance.PairNotice="交易保存失败，已保留上次提交："+ex.Message;
            Plugin.Log.LogError(Plugin.Instance.PairNotice);
            Plugin.Instance.LeaveRoom();
            return false;
        }
    }
    internal bool QueueHeroExit(HeroRun hero, string? reason = null)
    {
        if (!hero.Suspended) CoopSession.AssertHeroFlow();
        if (pairSaveFailed) return false;
        if (hero.Suspended)
        {
            CheckExpeditionBasis();
            var store = Pair!.Store;
            var open = store.Current!.Open!;
            string phase = CoopSession.Starting ? "loading" : InBattle ? "battle" : Lobby.Selecting ? "compass" : "equipment";
            store.Finish(open.Run,new ExpeditionExit {Epoch=Epoch,Phase=phase,Reason=reason!});
            Plugin.Log.LogInfo($"HERO expedition abandon epoch={Epoch} phase={phase} reason={reason} run={open.Run} head={store.Head}");
        }
        else Pair!.QueueClose(hero);
        return true;
    }

    internal IEnumerable<object?> WaitForPairWrites()
    {
        if(Pair is not { } pair) yield break;
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Pair.WaitForWrites");
#endif
        foreach(var frame in pair.WaitForWrites())
        {
            if(Plugin.Instance.LeavingRoom)
            {
                manager.PollEvents();
                FlushLatencySensitive();
            }
            yield return frame;
        }
        SendDurablePackets();
        pair.SendHistory();
        FlushLatencySensitive();
    }

    internal IEnumerable<object?> SyncHeroExit(float timeoutSeconds=4.5f)
    {
        if(!Host || !Connected || pairSaveFailed || disposed || Pair is not {Reconciled:true} pair || pair.Ready)
            yield break;
        drainingPairExit=true;
        try
        {
            var deadline=Time.realtimeSinceStartup+timeoutSeconds;
            while(Connected && !pairSaveFailed && !disposed && !pair.Ready)
            {
                manager.PollEvents();
                if(!PollPair(sendHistory:true)) break;
                pair.RetryAcknowledgement();
                FlushLatencySensitive();
                if(pair.Ready || !Connected || pairSaveFailed || disposed || Time.realtimeSinceStartup>=deadline) break;
                yield return null;
            }
            if(pair.Ready)
                Plugin.Log.LogInfo($"HERO pair exit synced revision={pair.DurableRevision} head={pair.Store.Head}");
            else if(!pairSaveFailed)
            {
                Plugin.Instance.PairNotice="本机配对档已保存，但对方尚未确认最后一条记录；下次同组连接时会自动补齐。";
                Plugin.Log.LogWarning($"HERO pair exit local-only revision={pair.DurableRevision} confirmed={pair.ConfirmedRevision} connected={Connected}");
            }
        }
        finally {drainingPairExit=false;}
    }

    private void FailPair(Exception exception)
    {
        pairSaveFailed=true;
        revisionOutgoing.Clear();revisionIncoming.Clear();historyIncoming.Clear();pairIncomingBytes=0;
        Plugin.Instance.PairNotice="配对档读写失败。下次同组连接时核对："+exception.Message;
        Plugin.Log.LogError(Plugin.Instance.PairNotice);
        Plugin.Instance.LeaveRoom();
    }

    internal void FailHeroExit(Exception exception)
    {
        pairSaveFailed=true;
        Plugin.Instance.PairNotice="配对档收尾失败，下次同组连接时核对："+exception.Message;
        Plugin.Log.LogError("Hero exit failed: "+exception);
        Plugin.Instance.RequireRestart();
        StopTransport();
    }

    private void SendDurablePackets()
    {
        if(!Connected) return;
        while(revisionOutgoing.TryPeek(out var packet) && packet.Revision<=(Pair?.DurableRevision??0))
        {
            revisionOutgoing.Dequeue();
            peer!.Send(packet.Data,Protocol.ControlChannel,DeliveryMethod.ReliableOrdered);
            CountTraffic((Message)packet.Data[0],Protocol.ControlChannel,true,packet.Data.Length,true);
            CountPriority(packet.Data.Length);needsSend=true;
        }
    }

    private bool PollPair(bool sendHistory=false)
    {
        if(pairSaveFailed) return false;
        try
        {
            Pair?.Poll();
            if(Pair?.PendingWrite is {IsFaulted:true} failed) failed.GetAwaiter().GetResult();
            SendDurablePackets();
            if(Host && Pair!=null && !Plugin.Instance.LeavingRoom && CoopSession.HeroInFlow is {Leaving:false} run)
                run.Trade.PublishDurablePurchase(Pair.DurableRevision);
            while(revisionIncoming.TryPeek(out var pending) && pending.Revision<=(Pair?.DurableRevision??0) && Connected && !Plugin.Instance.LeavingRoom)
            {
                revisionIncoming.Dequeue();pairIncomingBytes-=pending.Data.Length;
                ReceivePacket(peer!,new NetDataReader(pending.Data),Protocol.ControlChannel,DeliveryMethod.ReliableOrdered,released:true);
            }
            while(historyIncoming.Count!=0 && !Pair!.BlocksHistory && Connected && (!Plugin.Instance.LeavingRoom || drainingPairExit))
            {
                var data=historyIncoming.Dequeue();pairIncomingBytes-=data.Length;
                ReceivePacket(peer!,new NetDataReader(data),Protocol.PairChannel,DeliveryMethod.ReliableOrdered,released:true);
            }
            if(sendHistory) Pair?.SendHistory();
            return !pairSaveFailed;
        }
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
        {
            FailPair(ex);
            return false;
        }
    }

    // A restart, like the first round, must be one shared round on both peers: a new Epoch, a
    // cleared world and reset input/timing state. Starting a restart with CoopSession.StartStage
    // reloaded the host encounter while Epoch and the guest's stale input history stayed behind,
    // so the two sides no longer agreed on which round the packets belonged to.
    private void StartRound(bool restart)
    {
        if(!Host || !Connected || Plugin.Instance.LeavingRoom || !CoopSession.InBossFlow ||
            waitingHeroReturn && CoopSession.Hero is not {Suspended:true}) return;
        // A fail-stopped leave still owns the battle scene and the real save references. Starting
        // another round on top of it would write into that half-state, so it is refused outright.
        if(Plugin.Instance.LeaveFailed || CoopSession.Unsafe) return;
        if(restart)
        {
            // Leave owns the teardown; a restart must not race it.
            if(!InBattle || CoopSession.Starting || Lobby.ReturningFromBattle) return;
        }
        else
        {
            if(InBattle) return;
            if(!Lobby.BothReady) {Plugin.Instance.Status="双方准备后才能开始";return;}
        }
        EquipmentUI.Hide();EncounterUI.Hide();
        // A pause that belonged to the previous round must not carry into this one: the panel and the
        // pending peer-open are dropped through the normal close path, which also publishes the resume.
        Plugin.Instance.ClosePause();
        Epoch++;BattleVisuals.ResetCounters();CombatTips.ResetCounters();ActionDiagnostics.Clear();ResetRemoteInput();AppliedInputSequence=0;lastPlayerState=null;latestDropped=0;Timing.Reset();
        Lobby.NewRound();
        lastPreparedEpoch=0;
        Inputs.Dispose();World.Clear();
        RemoteReady=false;displayedSelection=null;RoundPresentation.Reset();
        InBattle=true;
        Send(Message.Begin,w=>{w.Put(Epoch);Lobby.BeginWrite(w);});
        CoopSession.Begin(true);
    }

    internal void SendPause(bool pause,bool rejected=false) =>
        Send(Message.Pause,w=>Protocol.WritePause(w,Epoch,pause,rejected));
    internal void RequestPause(bool pause) =>
        Send(Message.PauseRequest,w=>Protocol.WritePause(w,Epoch,pause));

    private bool needsSend;
    internal void FlushLatencySensitive()
    {
        if(!needsSend) return;
        needsSend=false;
        manager.TriggerUpdate();
    }

    internal void Send(Message type,Action<NetDataWriter>? body=null)
    {
        if(!Connected) return;
        var w=BeginMessage(type);
        body?.Invoke(w);
        SendWritten(type);
    }

    // The shared writer is used synchronously on the Unity thread, up to the matching send.
    internal NetDataWriter BeginMessage(Message type)
    {
        writer.Reset();writer.Put((byte)type);
        if(Protocol.CarriesRevision(type))
        {
            writingRevision=CoopSession.InHeroFlow || type==Message.HeroReturned ? Pair!.Store.Lines.Count : 0;
            writer.Put(writingRevision);
        }
        return writer;
    }

    internal void SendWritten(Message type)
    {
        if(Protocol.WaitForRevision(type,writingRevision,Pair?.DurableRevision??0,revisionOutgoing.Count!=0))
        {
            revisionOutgoing.Enqueue((writingRevision,writer.CopyData(),Stopwatch.GetTimestamp()));
            return;
        }
        byte channel=Protocol.ReliableChannel(type);
        peer!.Send(writer,channel,DeliveryMethod.ReliableOrdered);
        CountTraffic(type,channel,true,writer.Length,true);
        CountPriority(writer.Length);
        if(channel is Protocol.InputChannel or Protocol.ActionChannel or Protocol.PairChannel ||
            type is Message.Pause or Message.PauseRequest or Message.HeroScene or Message.Leave) needsSend=true;
    }

    // Latest-state packets are best effort. Throwing here used to abort the whole frame from inside
    // LateUpdate, so every later stage was skipped and the same throw repeated next frame; the peer
    // simply receives one stale value until the packet fits again.
    private int latestDropped;
    internal bool SendLatestWritten(Message type)
    {
        if(writer.Length>MaxSnapshotSize)
        {
            if(latestDropped++==0) Plugin.Log.LogWarning("Latest-state packet exceeds MTU, dropped: "+type+" size="+writer.Length+" max="+MaxSnapshotSize);
            return false;
        }
        latestDropped=0;
        peer!.Send(writer,0,DeliveryMethod.Unreliable);
        CountTraffic(type,0,false,writer.Length,true);
        if(type==Message.PlayerState) {needsSend=true;CountPriority(writer.Length);}
        return true;
    }

    internal void Snapshot(NetDataWriter packet,bool critical)
    {
        if(!Connected) return;
        peer!.Send(packet,0,DeliveryMethod.Unreliable);needsSend=true;
        CountTraffic(Message.Snapshot,0,false,packet.Length,true);
        if(critical) CountPriority(packet.Length);
    }
    internal void Beam(NetDataWriter packet,bool reliable)
    {
        if(!Connected) return;
        peer!.Send(packet,reliable?Protocol.WorldChannel:(byte)0,reliable?DeliveryMethod.ReliableOrdered:DeliveryMethod.Unreliable);
        CountTraffic(Message.PlayerBeam,reliable?Protocol.WorldChannel:(byte)0,reliable,packet.Length,true);
        CountPriority(packet.Length);
    }

    private void RunAfterPhysics(Action callback)
    {
        if(pollingBeforePhysics) {deferredControl=true;deferred.Enqueue((null,null,0,0,default,0,0,callback));}
        else if(!disposed) callback();
    }

    private void Receive(NetPeer source,NetPacketReader reader,byte channel,DeliveryMethod delivery)
    {
        if(disposed || pairSaveFailed) return;
        if(Plugin.Instance.LeavingRoom && !(drainingPairExit && channel==Protocol.PairChannel && delivery==DeliveryMethod.ReliableOrdered)) return;
        var socketAt=reader.SocketReceiveTimestamp;
        var eventAt=reader.ReceiveEventTimestamp;
        // Inputs wait behind deferred gameplay controls. History cannot change their frame gate.
        if(pollingBeforePhysics && (deferredControl || source!=peer || !Connected || reader.AvailableBytes==0 ||
            !((channel==0 && delivery==DeliveryMethod.Unreliable && reader.PeekByte()==(byte)Message.Input) ||
              (channel==Protocol.InputChannel && delivery==DeliveryMethod.ReliableOrdered && reader.PeekByte()==(byte)Message.InputEdges))))
        {
            if(channel!=Protocol.PairChannel || delivery!=DeliveryMethod.ReliableOrdered) deferredControl=true;
            var length=reader.AvailableBytes;
            var data=ArrayPool<byte>.Shared.Rent(length);
            reader.GetRemainingBytesSpan().CopyTo(data);
            deferred.Enqueue((source,data,length,channel,delivery,socketAt,eventAt,null));
            return;
        }
        ReceivePacket(source,reader,channel,delivery,socketAt,eventAt);
    }

    private void DrainDeferred()
    {
        while(deferred.Count!=0)
        {
            var item=deferred.Dequeue();
            if(item.Data is not byte[] data)
            {
                Prediction.EndAuthorityBatch();
                if(!disposed && !Plugin.Instance.LeavingRoom) item.Callback!();
                continue;
            }
            try
            {
                if(!disposed && !Plugin.Instance.LeavingRoom && !pairSaveFailed)
                {
                    deferredReader.SetSource(data,0,item.Length);
                    ReceivePacket(item.Source!,deferredReader,item.Channel,item.Delivery,item.SocketAt,item.EventAt);
                }
            }
            finally {deferredReader.Clear();ArrayPool<byte>.Shared.Return(data);}
        }
        deferredControl=false;
    }

    private byte[] HoldPairPacket(NetDataReader reader,int start)
    {
        reader.SetPosition(start);
        if(reader.AvailableBytes>32*1024*1024-pairIncomingBytes ||
            revisionIncoming.Count>=1024 || historyIncoming.Count>=32768)
            throw new InvalidDataException("配对档等待处理的数据量超出上限");
        pairIncomingBytes+=reader.AvailableBytes;
        return reader.GetRemainingBytes();
    }

    private void ReceivePacket(NetPeer source,NetDataReader reader,byte channel,DeliveryMethod delivery,long socketAt=0,long eventAt=0,bool released=false)
    {
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        // This is the external data boundary; malformed packets end the session.
        try
        {
            Protocol.Require(reader,1);
            var start=reader.Position;
            var type=(Message)reader.GetByte();
            // Snapshot and HUD samples only update presentation buffers and numeric fields.
            if(receivingAuthorityBatch && type is not (Message.PlayerState or Message.Snapshot or Message.HudValues))
                Prediction.EndAuthorityBatch();
            if(source!=peer || !Protocol.ValidDelivery(type,channel,delivery))
                throw new InvalidDataException("联机消息通道无效");
            if(!released && type is >=Message.Begin and <=Message.Practice) CountTraffic(type,channel,delivery==DeliveryMethod.ReliableOrdered,reader.AvailableBytes+1,false);
            int revision=Protocol.CarriesRevision(type)?Protocol.ReadRequiredRevision(reader):0;
            if(Protocol.CarriesRevision(type) && revision==0 && type is not (Message.Prepare or Message.RestartRequest))
                throw new InvalidDataException("勇者消息缺少配对档依赖版本");
            if(!released && Protocol.WaitForRevision(type,revision,Pair?.DurableRevision??0,revisionIncoming.Count!=0))
            {
                if(Host && revision>(Pair?.Store?.Lines.Count??0)) throw new InvalidDataException("客机要求了未知的配对档版本");
                revisionIncoming.Enqueue((revision,HoldPairPacket(reader,start)));
                return;
            }
            var receive=type switch {
                Message.Input=>inputReceive,Message.InputEdges=>edgeReceive,Message.Snapshot=>snapshotReceive,
                Message.PlayerState=>stateReceive,Message.PlayerBeam=>beamReceive,_=>null
            };
            if(eventAt!=0) receive?.Record(socketAt,eventAt,started);
            if (channel==Protocol.PairChannel)
            {
                if (Pair==null) throw new InvalidDataException("勇者配对档未启用");
                if(!released && (Pair.BlocksHistory || historyIncoming.Count!=0))
                {
                    historyIncoming.Enqueue(HoldPairPacket(reader,start));
                    return;
                }
                Pair.Read(type,reader);
            }
            else if (type==Message.TradeAction || type==Message.TradeState)
                HeroTrade.Receive(this,type,reader);
            else if (type is Message.HeroRetry or Message.HeroTerminal)
                HeroEndgame.Receive(this,type,reader);
            else if (type==Message.HeroTeaching && Pair!=null)
                Pair.ReceiveTeaching(reader);
            else if (type==Message.RewardChoice && Host)
            {
                Protocol.Require(reader,13);
                uint epoch=reader.GetUInt(); int step=reader.GetInt(), choice=reader.GetInt(); bool equip=reader.GetBool();
                if (epoch==Epoch) CoopSession.HeroInFlow?.Rewards.Choose(2,step,choice,equip);
            }
            else if (type is Message.HeroViewDelta or Message.HeroViewMotion && !Host)
            {
                Protocol.Require(reader,4);
                uint epoch=reader.GetUInt();
                if(epoch==Epoch && CoopSession.HeroInFlow is HeroRun run && !run.Leaving)
                {
                    if(type==Message.HeroViewDelta) run.FixedView.Read(reader,epoch);
                    else run.FixedView.ReadMotion(reader,epoch);
                }
                else reader.SkipBytes(reader.AvailableBytes);
            }
            else if (type is Message.CampState or Message.CampAction or Message.HeroScene or Message.HeroIntro or Message.HeroEncounterTip or
                Message.CompassInvite or Message.CompassAnswer)
                HeroCamp.Receive(this, type, reader);
            else if(type==Message.Practice) ReadPractice(reader);
            else if (type is Message.HeroToBoss or Message.BossToHero) ReadExpedition(type,reader);
            else if(type==Message.LobbyReady && Host) ReadLobbyReady(reader);
            else if(type==Message.LobbyState) ReadLobbyState(reader);
            else if(Host)
            {
                if(type==Message.Ready)
                {
                    Protocol.Require(reader,4);
                    if(reader.GetUInt()==Epoch)
                    {
                        RemoteReady=true;
                        if(CoopSession.CampOverlay && !Lobby.ConfigurationReceived) Lobby.Broadcast();
                    }
                }
                else if(type==Message.Input) ReadInputs(reader,socketAt);
                else if(type==Message.InputEdges) ReadEdges(reader,socketAt);
                else if(CoopSession.InHeroFlow && type is Message.Loadout or Message.EquipmentReady or Message.PreparationBack)
                    reader.SkipBytes(reader.AvailableBytes);
                else if(type==Message.Loadout) Lobby.ReadLoadout(reader);
                else if(type==Message.EquipmentReady) Lobby.ReadReady(reader);
                else if(type==Message.PreparationBack) Lobby.ReadReturn(reader);
                else if(type==Message.PresentationDone) RoundPresentation.ReadDone(reader,this);
                else if(type==Message.PauseRequest)
                {
                    var request=Protocol.ReadPause(reader,true);
                    if(request.Epoch!=Epoch) return;
                    if(MustRejectGuestPause()) SendPause(Plugin.Instance.Paused,rejected:true);
                    else Plugin.Instance.SetPauseFromGuest(request.Paused);
                }
                // A restart is only meaningful for the round the guest is actually in, and only
                // once per round: unguarded, any guest could reload the host encounter at will.
                else if(type==Message.RestartRequest)
                {
                    Protocol.Require(reader,4);
                    if(reader.GetUInt()!=Epoch || !InBattle || CoopSession.Starting || CoopSession.Finished || Editing) Plugin.Log.LogWarning("Ignored restart request outside the current round");
                    else RequestRestart();
                }
                else if(type==Message.EndHero)
                {
                    Protocol.Require(reader,4);
                    if (reader.GetUInt() == Epoch) EndHero();
                }
                else if(type==Message.HeroReturned)
                {
                    Protocol.Require(reader,4);
                    if (reader.GetUInt() == Epoch && lastPreparedEpoch == Epoch) waitingHeroReturn = false;
                }
                else if(type==Message.Leave)
                {
                    if(LobbyRoomIdle) source.Disconnect();
                    else Plugin.Instance.LeaveRoom(false);
                }
                else throw new InvalidDataException("客机发送了未授权的消息");
            }
            else
            {
                switch(type)
                {
                    case Message.BeginHero:
                        Protocol.Require(reader,4);
                        var run = reader.GetUInt();
                        var runId = Protocol.ReadString(reader,32);
                        if (!Protocol.Newer(run, Epoch) || CoopSession.Active || InBattle || Plugin.Instance.LeavingRoom || Plugin.Instance.LeaveFailed) break;
                        if (Lobby.ConfigurationReceived || Pair?.Reconciled!=true || Pair.Store.Current?.Open?.Run!=runId)
                            throw new InvalidDataException("勇者新局与已核对的配对档基线不符");
                        Epoch = run;
                        EnterHero();
                        break;
                    case Message.Ready:
                        Protocol.Require(reader,4);
                        if(reader.GetUInt()==Epoch && CoopSession.CampOverlay) RemoteReady=true;
                        break;
                    case Message.Begin:
                        if(CoopSession.InHeroFlow) throw new InvalidDataException(CoopText.Get("boss.expeditionOrder"));
                        Protocol.Require(reader,4);
                        var beginEpoch=reader.GetUInt();
                        if(beginEpoch!=Epoch+1) throw new InvalidDataException("Unexpected Boss round epoch");
                        RoundPresentation.Reset();displayedSelection=null;lastPreparedEpoch=0;
                        Inputs.Dispose();Epoch=beginEpoch;BattleVisuals.ResetCounters();CombatTips.ResetCounters();Lobby.BeginRead(reader);EquipmentUI.Hide();EncounterUI.Hide();InBattle=true;nextInput=0;lastPlayerState=null;Timing.Reset();World.Clear();
                        CoopSession.Begin(false);
                        break;
                    case Message.Lobby:
                        if(CoopSession.InHeroFlow) throw new InvalidDataException(CoopText.Get("boss.expeditionOrder"));
                        Lobby.Read(reader);
#if THOIFNET_TEST
                        BattleExitTraceTest.Trace("guest Lobby after read");
#endif
                        break;
                    case Message.Presentation:RoundPresentation.Read(reader,this);break;
                    case Message.InputAck:Inputs.ReadAck(reader);break;
                    case Message.ActionResult:
                        Protocol.Require(reader,4);Inputs.ReadActionResult(reader.GetUInt(),reader);break;
                    case Message.Action:Actions.Read(reader);break;
                    case Message.PlayerState:ReadPlayerState(reader,socketAt);break;
                    case Message.CombatTip:CombatTips.Read(reader,Epoch);break;
                    case Message.Music:BattleMusic.Read(reader,Epoch);break;
                    case Message.Prepare:
                        Protocol.Require(reader,4);
                        // One teardown per round: the host can order the exit and the automatic
                        // result return in the same round, and a duplicate used to start a second
                        // Leave after the first had already released the save references.
                        var prepareEpoch=reader.GetUInt();
#if THOIFNET_TEST
                        BattleExitTraceTest.Trace("guest Prepare received epoch="+prepareEpoch+" current="+Epoch+" last="+lastPreparedEpoch);
#endif
                        if(prepareEpoch==Epoch && lastPreparedEpoch!=prepareEpoch) {lastPreparedEpoch=prepareEpoch;Lobby.ResetReady();Plugin.Instance.StartCoroutine(Prepare());}
                        break;
                    case Message.Spawn: World.ReadSpawn(reader); break;
                    case Message.Despawn: World.ReadDespawn(reader); break;
                    case Message.Snapshot: World.ReadSnapshot(reader,socketAt); break;
                    case Message.PlayerBeam: World.ReadBeam(reader); break;
                    case Message.Visual: World.ReadVisual(reader); break;
                    case Message.EffectState: World.ReadEffectState(reader); break;
#if THOIFNET_TEST
                    case Message.TestCue: VisualTest.Read(reader,this);break;
                    case Message.TestHudPositions: HudPositionTest.Read(reader,this);break;
#else
                    case Message.TestCue: throw new InvalidDataException("测试消息不在发布版本中");
#endif
                    case Message.HudValues: World.Hud.Read(reader,World,Epoch); break;
                    case Message.HudAppearance: World.Hud.ReadAppearance(reader,Epoch); break;
                    case Message.Environment: SceneEnvironment.Read(reader,Epoch); break;
                    case Message.EnvironmentSprite: SceneEnvironment.ReadSprite(reader,Epoch);break;
                    case Message.CampSceneNodes: SceneEnvironment.ReadCampNodes(reader,Epoch);break;
                    case Message.Result:
                        Protocol.Require(reader,5);var resultEpoch=reader.GetUInt();var won=reader.GetBool();if(resultEpoch==Epoch) CoopSession.Complete(won);break;
                    case Message.Pause:
                        var state=Protocol.ReadPause(reader,false);
                        if(state.Epoch!=Epoch)
                        {
                            if(Protocol.Newer(state.Epoch,Epoch)) futurePause=state;
                            break;
                        }
                        var pause=state.Paused;
                        // A pause from the round that just ended used to freeze a guest that was already
                        // back on the menu: no battle scene, no panel, timeScale=0, so the native page
                        // timer never fired and the wait timed out. Outside a round only a resume is
                        // honoured, so a stale "pause" cannot own a round it never belonged to.
                        if(!InBattle && pause && !state.Rejected)
                        {
#if THOIFNET_TEST
                            // The ignore is logged with the received bool and the clock that is kept.
                            BattleExitTraceTest.Trace("guest Pause outside battle paused="+(pause?"true":"false")+" timeScale="+Time.timeScale.ToString("F2"));
#endif
                            break;
                        }
                        Plugin.Instance.ReceivePauseState(this,pause,state.Rejected);
                        break;
                    case Message.Leave:
                        Plugin.Instance.RoomError(CoopText.Get("network.hostLeft"));
                        Plugin.Instance.LeaveRoom(false);
                        break;
                    default: throw new InvalidDataException("房主消息类型无效");
                }
            }
            if(reader.AvailableBytes!=0) throw new InvalidDataException("数据包长度不匹配");
            if(futurePause is { } waiting && !Protocol.Newer(waiting.Epoch,Epoch))
            {
                futurePause=null;
                if(waiting.Epoch==Epoch && InBattle) Plugin.Instance.ReceivePauseState(this,waiting.Paused,waiting.Rejected);
            }
        }
        catch(InvalidDataException exception)
        {
            RejectPacket(source,exception);
        }
        catch(Exception exception)
        {
            // Anything else escaping here used to propagate through manager.PollEvents() into
            // Plugin.Update, leaving the session neither disconnected nor healthy: the peer stayed
            // connected while the same packet kept failing. The boundary ends the session instead.
            if (Pair!=null) Plugin.Instance.PairNotice=exception.Message;
            Plugin.Log.LogError("Network handler failed: "+exception);
            Plugin.Instance.Status="联机处理异常，已断开："+exception.Message;
            source.Disconnect();
        }
        finally {Performance.DecodeTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-started;}
    }

    internal void RejectViewPacket(InvalidDataException exception)=>RejectPacket(peer!,exception);

    private void RejectPacket(NetPeer source,InvalidDataException exception)
    {
        if(Pair!=null) Plugin.Instance.PairNotice=exception.Message;
        Plugin.Log.LogError("Rejected network packet: "+exception.Message);
        Plugin.Instance.Status="联机协议错误："+exception.Message;
        source.Disconnect();
    }

    // A peer pause only makes sense for a round that is actually running: a reload or leave owns the
    // teardown, a finished round is already frozen, and before RemoteReady the guest is not in the
    // round the host is starting.
    private bool MustRejectGuestPause() =>
        Editing || !InBattle || CoopSession.Starting || CoopSession.Finished || !RemoteReady ||
        Plugin.Instance.LeavingRoom || Plugin.Instance.LeaveFailed || RoundPresentation.Blocked;

    private void ResetRemoteInput()
    {
        lastContinuousInput=null;remoteInput.Clear();lastEdge=0;
        sprintResults.Clear();jumpIntent=shootIntent=spellIntent=0;defaultShootIntent=false;activeSprint=activeShoot=default;
    }

    private void ReadInputs(NetDataReader reader,long socketAt)
    {
        Protocol.Require(reader,6);
        if(reader.GetUInt()!=Epoch) { reader.SkipBytes(reader.AvailableBytes); return; }
        var count=Protocol.ReadInputCount(reader);
        InputSample latest=default;
        for(var i=0;i<count;i++)
        {
            var input=Protocol.ReadInput(reader);
            if(i==0 || Protocol.Newer(input.Sequence,latest.Sequence)) latest=input;
        }
        var sampled=Protocol.Float(reader);
        Span<uint> transitions=stackalloc uint[5];
        for(var i=0;i<transitions.Length;i++)
        {
            transitions[i]=reader.GetUInt();
            if(Protocol.Newer(transitions[i],latest.Sequence) && transitions[i]!=0)
                throw new InvalidDataException("Input hold transition follows its sample");
        }
        var arrival=NetworkTiming.SocketTime(socketAt,clockOriginTicks,clockOriginSeconds);
        var now=Time.realtimeSinceStartup;
        if(lastContinuousInput is not uint previous || Protocol.Newer(latest.Sequence,previous))
        {
            lastContinuousInput=latest.Sequence;
            var age=Timing.GuestAgeLowerBound(sampled,arrival,now);
            Timing.ObserveGuestClock(sampled,arrival);
            if(age<=InputEdgeDelivery.HoldTimeout && remoteInput.ReceiveContinuous(latest,now,transitions))
            {
                decodedInputAt=Stopwatch.GetTimestamp();decodedInputSocketAt=socketAt;
            }
        }
        ReadEdgeBatch(reader,Epoch,Protocol.RedundantEdges,true,socketAt);
    }

    internal uint NextInputSequence()=>++inputSequence;
    private void ReadEdges(NetDataReader reader,long socketAt)
    {
        Protocol.Require(reader,5);var epoch=reader.GetUInt();
        ReadEdgeBatch(reader,epoch,16,false,socketAt);
    }
    private void ReadEdgeBatch(NetDataReader reader,uint epoch,int limit,bool redundant,long socketAt)
    {
        var count=Protocol.ReadEdgeCount(reader,limit,redundant);
        var arrival=NetworkTiming.SocketTime(socketAt,clockOriginTicks,clockOriginSeconds);
        uint previousEdge=0;
        for(var i=0;i<count;i++)
        {
            var (edge,changed,sample,sampled)=Protocol.ReadEdge(reader);
            if(i>0 && !Protocol.Newer(edge,previousEdge)) throw new InvalidDataException("Input edges out of order");
            previousEdge=edge;
            var down=(sample.Buttons&changed)!=0;
            var now=Time.realtimeSinceStartup;
            var age=Timing.GuestAgeLowerBound(sampled,arrival,now);
            var holds=remoteInput.Holds;
            var disposition=InputEdgeDelivery.Classify(epoch,Epoch,edge,lastEdge,redundant,down,
                age,holds.Superseded(changed,sample.Sequence,down));
            if(disposition==EdgeDisposition.Ignore) continue;
            edgesConsumed++;lastEdge=edge;
            Ack(edge,sample.Sequence);
            if(disposition is EdgeDisposition.Expired or EdgeDisposition.Cancelled)
            {
                holds.Consume(changed,sample.Sequence,false);
                if(disposition==EdgeDisposition.Expired) edgesExpired++;else edgesCancelled++;
                if(down) SendActionResult(new ActionResult(edge,changed,
                    disposition==EdgeDisposition.Expired?ActionStatus.Expired:ActionStatus.Cancelled));
                continue;
            }

            // A destroyed actor can still occupy the previous round's slot during teardown.
            if(ActorContexts.Actors.Count!=2 || ActorContexts.Actors[1].Player==null)
            {
                holds.Consume(changed,sample.Sequence,false);
                if(down) SendActionResult(new ActionResult(edge,changed,ActionStatus.Rejected));
                continue;
            }

            var actor=ActorContexts.Actors[1];
            using var scope=actor.Enter();
#if THOIFNET_TEST
            if(FireStartupTest.Enabled && changed==InputHolds.Shoot && down) FireStartupTest.HostEdge(this,actor,edge);
#endif
            var allowed=!CoopSession.HeroBlocksInput(2) && !actor.Dead && actor.Ready &&
                !CoopSession.Finished && !Plugin.Instance.Paused && !RoundPresentation.Blocked;
            var retain=allowed || changed==InputHolds.Shoot && !actor.Dead && !CoopSession.Finished;
            remoteInput.Expire(now);
            var previousHeld=remoteInput.Held;
            holds.Consume(changed,sample.Sequence,down && retain);
            if(!allowed && down)
            {
                if(retain) edgesProcessedWithoutApply++;
                SendActionResult(new ActionResult(edge,changed,ActionStatus.Rejected));
                continue;
            }
            var shotEnd=!down && changed==InputHolds.Shoot?remoteInput.ShotEnd(false):null;
            if(Plugin.Instance.Paused)
            {
                if(shotEnd is ActionStatus pausedShotEnd) EndShooting(pausedShotEnd);
                edgesProcessedWithoutApply++;continue;
            }

            var edgeDecodedAt=Stopwatch.GetTimestamp();
            if(remoteInput.ReceiveEdgeSample(sample,changed,down,age,now))
            {
                decodedInputAt=edgeDecodedAt;decodedInputSocketAt=socketAt;
            }
            var block=changed==32?SprintRules.Block(actor):InputBlock.None;
            if(down)
                switch(changed)
                {
                    case 16:
                        if(jumpIntent!=0) SendActionResult(new ActionResult(jumpIntent,16,ActionStatus.Cancelled));
                        jumpIntent=edge;
                        break;
                    case 32:
                        actor.SprintInput=edge;
                        sprintResults.Add(edge,new SprintResult {Block=block,DecodedAt=edgeDecodedAt});
                        break;
                    case 64:
                        EndShooting(ActionStatus.Completed);shootIntent=edge;
                        defaultShootIntent=DefaultFireRules.Equipped(actor.Player);
                        break;
                    case 128:case 256:
                        spellIntent=edge;spellButton=changed;
                        break;
                }
            ActionDiagnostics.Record(InputEventKind.Edge,actor,edge,block,changed:changed,down:down);
            var previous=InputIntent.Edge.Value;var previousEpoch=InputIntent.Epoch.Value;
            InputIntent.Edge.Value=edge;InputIntent.Epoch.Value=Epoch;
            try
            {
                remoteInput.ApplyEdge(changed,down,previousHeld,actor.Input.ToWire(0).Buttons,
                    static (input,actions)=>GameInput.Apply(GameInput.FromWire(input),actions));
                edgesAppliedToGameInput++;AppliedEdges++;
                var appliedAt=Stopwatch.GetTimestamp();
                edgeDecodeToApply.Record(appliedAt-edgeDecodedAt);
                if(allowed && !remoteInput.Expired) MarkInputApplied(appliedAt);
            }
            finally {InputIntent.Edge.Value=previous;InputIntent.Epoch.Value=previousEpoch;}

            if(shotEnd is ActionStatus releasedShotEnd) EndShooting(releasedShotEnd);
            if(changed==32 && down && sprintResults.TryGetValue(edge,out var sprint) && !sprint.Started)
                FinishSprint(edge,ActionStatus.Rejected);
            if(spellIntent==edge)
            {
                SendActionResult(new ActionResult(edge,changed,ActionStatus.Rejected));spellIntent=0;
            }
        }
    }
    internal void SendPlayerState(float time)
    {
        if(!Connected || ActorContexts.Actors.Count!=2) return;
        var w=BeginMessage(Message.PlayerState);
            w.Put(Epoch);w.Put(++playerStateSequence);w.Put(time);w.Put(AppliedInputSequence);
            foreach(var actor in ActorContexts.Actors)
                using(actor.Enter())
                {
                    var p=actor.Player;var position=p.transform.position;w.Put(position.x);w.Put(position.y);w.Put(position.z);w.Put(actor.Dead);
                    w.Put(!actor.Dead && (actor.Id==1 || actor.Ready) && Player.PlayerCantOprate<=0 && p.CantOparate<=0 &&
                        !Player.IsPerformancing && !RoundPresentation.Blocked && !CoopSession.HeroBlocksInput(actor.Id));
                    w.Put(Mathf.Abs(Mathf.DeltaAngle(p.transform.eulerAngles.y,180))<1?1:-1);w.Put(p.PlayerSprint.SprintCD);w.Put(p.Energy);
                    float maxSpeed=p.MoveSpeed*p.MoveSpeedRate;
                    w.Put(maxSpeed);w.Put(p.SprintDistanceRate);w.Put(Player.IsGround);w.Put(SprintRules.Block(actor)==InputBlock.None);
                    if(actor.Id==2)
                    {
                        var body=Player.Rigidbody2D;
                        w.Put((float)(physicsClockOffset+Time.fixedUnscaledTimeAsDouble));
                        w.Put((float)(physicsClockOffset+appliedInputFixedTime));w.Put((sbyte)appliedInputDirection);
                        w.Put(body.position.x);w.Put(p.PlayerMove.CurrentSpeed);w.Put(body.linearVelocity.x);
                        w.Put(maxSpeed/p.SpeedUpTime);w.Put(maxSpeed/p.TurnDirSpeedDownTime);
                        w.Put(maxSpeed/(Mathf.Abs(body.linearVelocity.y)<.05f?p.SpeedDownTime:p.SpeedDownTimeAir));
                        w.Put(body.linearDamping);w.Put(Time.fixedDeltaTime);w.Put(Time.fixedUnscaledDeltaTime);
                        byte capabilities=Player.CurrentState is PlayerNormal && !p.禁止移动?Protocol.WalkingFlag:(byte)0;
                        if(DefaultFireRules.Equipped(p))
                        {
                            capabilities|=Protocol.DefaultFireFlag;
                            if(DefaultFireRules.Eligible(actor)) capabilities|=Protocol.FireEligibleFlag;
                        }
                        w.Put(capabilities);
                    }
                }
        if(SendLatestWritten(Message.PlayerState) && playerStateFixedAt!=0 && latencyFixedSequence==AppliedInputSequence)
        {
            fixedToPlayerState.Record(Stopwatch.GetTimestamp()-playerStateFixedAt);
            playerStateFixedAt=0;
        }
    }
    private void ReadPlayerState(NetDataReader r,long socketAt)
    {
        Protocol.Require(r,134);var epoch=r.GetUInt();var sequence=r.GetUInt();var time=Protocol.Float(r);var ack=r.GetUInt();
        var accept=epoch==Epoch && (lastPlayerState is not uint previous || Protocol.Newer(sequence,previous));
        for(var i=0;i<2;i++)
        {
            var position=new Vector3(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r));var dead=r.GetBool();var movable=r.GetBool();var direction=r.GetInt();var cd=Protocol.Float(r);var energy=Protocol.Float(r);var speed=Protocol.Float(r);var dashRate=Protocol.Float(r);var ground=r.GetBool();var dashEligible=r.GetBool();
            if(direction!=1 && direction!=-1) throw new InvalidDataException("Invalid player direction");
            if(accept) World.BeamActorStatus[i]=(direction,dead,movable);
            if(i==1)
            {
                var movement=new ClientPrediction.Movement {MaxSpeed=speed,Ack=ack,Stamp=Protocol.Float(r),AppliedAt=Protocol.Float(r),
                    Direction=r.GetSByte(),X=Protocol.Float(r),Speed=Protocol.Float(r),
                    BodySpeed=Protocol.Float(r),Acceleration=Protocol.Float(r),TurnBrake=Protocol.Float(r),ReleaseBrake=Protocol.Float(r),
                    Damping=Protocol.Float(r),Step=Protocol.Float(r),WallStep=Protocol.Float(r)};
                byte capabilities=Protocol.ReadPlayerCapabilities(r);
                movement.Walking=(capabilities&Protocol.WalkingFlag)!=0;
                if(movement.Direction is < -1 or > 1 || movement.Step<=0 || movement.WallStep<.001f)
                    throw new InvalidDataException("Invalid player physics state");
                if(!accept) continue;
                FireStartup.Capabilities(capabilities);
                Prediction.Authoritative(position,dead,movable,direction,cd,energy,dashRate,ground,dashEligible,movement,receivingAuthorityBatch);
#if THOIFNET_TEST
                ReviveAuditTest.Eligibility(dead,movable,dashEligible,ack);
                BattleOpeningTest.GuestReady(this,movable);
#endif
            }
        }
        if(accept)
        {
            lastPlayerState=sequence;
            Timing.ObservePrediction(time,NetworkTiming.SocketTime(socketAt,clockOriginTicks,clockOriginSeconds),Ping);
        }
    }

    internal void Update()
    {
        if(Plugin.Instance.LeavingRoom) return; // The exit coroutine owns pair and transport polling.
        var perfStart=System.Diagnostics.Stopwatch.GetTimestamp();
        // Translate Unity's fixed clock to the network clock using the earliest observed frame
        // boundary. Sampling the offset in LateUpdate adds variable frame work to every snapshot.
        if(Host) physicsClockOffset=Math.Min(physicsClockOffset,Time.realtimeSinceStartupAsDouble-Time.unscaledTimeAsDouble);
        var pairHealthy=PollPair();
        receivingAuthorityBatch=!Host;
        try
        {
            DrainDeferred();
            if(disposed || !pairHealthy || Plugin.Instance.LeavingRoom) return;
            manager.PollEvents();
        }
        finally
        {
            if(receivingAuthorityBatch) Prediction.EndAuthorityBatch();
            receivingAuthorityBatch=false;
        }
        if(disposed || Plugin.Instance.LeavingRoom || !PollPair(sendHistory:true)) return;
        if(CanDeliverBeforePhysics && HasUnsentMovementStep) World.SendMovementStateEarly();
        Pair?.RetryAcknowledgement();
        if(!Host) Inputs.Tick();
        Timing.Advance(Time.realtimeSinceStartup);
        if (CoopSession.InHeroFlow)
        {
            var hero=CoopSession.RequireHeroFlow();
            if(!Host && !hero.Leaving) Pair!.SyncGuestTeaching(hero);
            // The active attempt's running coins are captured at the next
            // result, retry or authoritative exit. Keep disk writes out of combat updates.
            if (Host && !CoopSession.Starting && hero.Camp.Phase!=CampPhase.Fighting && !CaptureHero(hero)) return;
            hero.Camp.Tick(this);
            if(Host && RemoteReady && !CoopSession.Starting && hero.Camp.Phase!=CampPhase.Terminal) hero.FixedView.Publish(this,hero);
            if (!WorldActive || CoopSession.Starting) return;
        }
        if(!InBattle)
        {
            if(Connected && LobbyRoomIdle)
            {
                TickLobbyStart();
                campPreload?.Tick();
            }
            if(Connected && CoopSession.InBossFlow && Lobby.ConfigurationReceived)
            {
                CoopLobbyPage.Hide(false);
                if(returnToFreeCamp)
                {
                    if(Host && CoopSession.CampOverlay && !CoopSession.Starting && RemoteReady) RequestCampReturn();
                    return;
                }
                if (!CoopSession.Starting) Lobby.Tick();
                if(RoundPresentation.Enabled && (!CoopSession.Active ||
                    CoopSession.CampOverlay && !CoopSession.Starting && RemoteReady && (Host || World.CampViewReady)) &&
                    displayedSelection!=Lobby.Selecting && Time.realtimeSinceStartup>=nextSelectionAttempt)
                {
                    displayedSelection=Lobby.Selecting;
#if THOIFNET_TEST
                    if(!CoopSession.Active) MainMenuPanel.Instance.gameObject.SetActive(false);
#endif
                    if(Lobby.Selecting) EncounterUI.Show(this);else EquipmentUI.Show(this);
                }
            }
            return;
        }
        if(Host)
        {
            ApplyRemoteInput();
            if(CoopSession.InHeroFlow) return; // Native Hero intro and elevator own their clock.
            if(CoopSession.Finished || Plugin.Instance.Paused || RoundPresentation.Frozen || (!CoopSession.Starting && !RemoteReady)) Time.timeScale=0;
            else if(RemoteReady && !CoopSession.Starting && !CoopSession.Finished && !Plugin.Instance.Paused) Time.timeScale=1;
        }
        else if(Connected && !CoopSession.Starting && !RoundPresentation.Blocked)
        {
#if THOIFNET_TEST
            if(InputTest.Enabled) InputTest.Inject(this);
#endif
            var input=ClientInputs.CanReadLocal ? GameInput.Read() : default;
#if THOIFNET_TEST
            if(Plugin.Isolated && Plugin.ClientTest && CoopSession.InBossFlow && !EquipmentTest.Enabled && !ResponseTest.Enabled && !InputTest.Enabled && !VisualTest.Enabled && !LaserTest.Enabled)
            {
                var frames=World.ReceivedSnapshots/2; // The existing fixture's thresholds use the old 30 Hz cadence.
                input=new GameInput {Left=frames>=80 && frames<100?1:0,Right=frames>=100 && frames<120?1:0,Shoot=frames>=120?1:0,MouseAim=true,MouseWorld=World.BossPosition,Jump=frames>=130 && frames<133?1:0};
            }
            if(ContentTest.Enabled && ContentTest.Dynamic) input=ContentTest.Input(World.ReceivedSnapshots/60f,World.BossPosition);
            if(ResponseTest.Enabled) input=ResponseTest.Input(this);
            if(MotionShadowTest.Enabled) input=MotionShadowTest.GuestInput(this);
            if(FireStartupTest.Enabled) input=FireStartupTest.Input(this);
            if(HeroCampTest.Enabled) input=HeroCampTest.Input;
            if((VisualTest.Enabled || LaserTest.Enabled) && (!VisualTest.HeroRepair || CoopSession.HeroInFlow?.Camp.Phase==CampPhase.Fighting)) input=VisualTest.Input(this);
            if(FrontendTest.Enabled) input=FrontendTest.Input(this);
            if(ConsolidationTest.MoveAfterRejection) input=new GameInput {Right=1};
            if(ReviveAuditTest.Enabled) input=ReviveAuditTest.GuestInput(this);
            BattleOpeningTest.Input(this,ref input);
#endif
            if(Plugin.Instance.GuestPausePreview || CoopSession.HeroBlocksInput(2))
                input=new GameInput {MouseAim=input.MouseAim,MouseWorld=input.MouseWorld};
            if(FireStartup.DefaultWeapon && !input.MouseAim && input.Aim.sqrMagnitude>InputMgr.Shoot*InputMgr.Shoot)
                input.Shoot=1;
            var now=Time.realtimeSinceStartup;
            Prediction.CaptureIntent(input,now);
            Inputs.Capture(input);Inputs.Flush();
            if(now>=nextInput)
            {
                nextInput=Protocol.NextTick(nextInput,now,1f/60);
#if THOIFNET_TEST
                if(!InputTest.Blackout)
#endif
                {
                    var current=input.ToWire(NextInputSequence());
                    Prediction.Sent(current.Sequence,now);
                    writer.Reset();Protocol.WriteLatestInput(writer,Epoch,current,now,Inputs.Transitions);
                    Inputs.WriteRedundant(writer);
                    peer!.Send(writer,0,DeliveryMethod.Unreliable);
                    CountTraffic(Message.Input,0,false,writer.Length,true);
#if THOIFNET_TEST
                    BattleOpeningTest.GuestInputSent(this,input);
                    if(MotionShadowTest.Enabled) MotionShadowTest.GuestSent(current.Sequence);
#endif
                    needsSend=true;
                }
            }
            FlushLatencySensitive();
            Prediction.Advance(Time.unscaledDeltaTime);
        }
        Performance.SyncTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-perfStart;
    }

    private bool CanApplyMovement =>
        Host && Connected && WorldActive && !disposed && !pairSaveFailed &&
        !Plugin.Instance.LeavingRoom && !Plugin.Instance.Paused && !CoopSession.Starting &&
        !CoopSession.Finished && !RoundPresentation.Blocked && !CoopSession.HeroBlocksInput(2) &&
        ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Player!=null &&
        ActorContexts.Actors[1].Ready && !ActorContexts.Actors[1].Dead;

    private bool CanDeliverBeforePhysics => CanApplyMovement && RemoteReady &&
        (!CoopSession.InHeroFlow || CoopSession.RequireHeroFlow().Camp.Phase is CampPhase.Free or CampPhase.Fighting);

    private void ApplyRemoteInput()
    {
        if(ActorContexts.Actors.Count!=2 || ActorContexts.Actors[1].Player==null) return;
        remoteInput.Expire(Time.realtimeSinceStartup);
        var stale=remoteInput.Expired;
        var actor=ActorContexts.Actors[1];
        if(actor.Dead || CoopSession.Finished)
        {
            if(activeSprint.Edge!=0) SendActionResult(activeSprint.End(ActionStatus.Cancelled));
            activeSprint=default;
            EndShooting(ActionStatus.Cancelled);
            if(jumpIntent!=0) SendActionResult(new ActionResult(jumpIntent,16,ActionStatus.Cancelled));
            jumpIntent=0;
        }
        if(Plugin.Instance.Paused || !actor.Ready)
        {
            RejectUnstartedDefaultFire();
            return;
        }
        using(actor.Enter())
        {
            var blocked=CoopSession.HeroBlocksInput(2) || RoundPresentation.Blocked;
            GameInput.Apply(blocked ? default : GameInput.FromWire(remoteInput.ForApply(remoteInput.Held)),InputHolds.Shoot);
            if(remoteInput.ShotEnd(blocked) is ActionStatus shotEnd) EndShooting(shotEnd);
            if(jumpIntent!=0 && remoteInput.JumpEnd(blocked,ref JumpBuffer(actor.Player.PlayerJump)) is ActionStatus jumpEnd)
            {
                SendActionResult(new ActionResult(jumpIntent,16,jumpEnd));
                jumpIntent=0;
            }
            if(stale) decodedInputAt=0;
            if(stale || blocked) appliedInputAt=0;
            else if(decodedInputAt!=0) MarkInputApplied(Stopwatch.GetTimestamp());
        }
    }

    internal void BeforePhysics()
    {
        if(!CanApplyMovement) return;
        if(CanDeliverBeforePhysics && !deferredControl)
        {
            pollingBeforePhysics=true;
            try {manager.PollEvents();}
            finally {pollingBeforePhysics=false;}
        }
        if(!CanApplyMovement) return;
        // A continuous sample used to be applied only after the whole poll. Keep
        // that rule when a deferred control packet could change its gameplay gate.
        if(!deferredControl && CanDeliverBeforePhysics &&
            (decodedInputAt!=0 || remoteInput.Expired || remoteInput.TimeoutDue(Time.realtimeSinceStartup)))
            ApplyRemoteInput();
        appliedInputDirection=ClientPrediction.Direction(ActorContexts.Actors[1].Input,appliedInputDirection);
        if(appliedInputAt!=0 && latencyAppliedSequence==remoteInput.Sequence && remoteInput.Sequence!=AppliedInputSequence)
        {
            AppliedInputSequence=remoteInput.Sequence;
            appliedInputFixedTime=Time.fixedUnscaledTime;
        }
    }

    internal void SceneReady()
    {
        if(!Host) {Inputs.Attach();Send(Message.Ready,w=>w.Put(Epoch));}
    }

    // Restart = reload the same encounter for both peers. The host owns the reload; a guest
    // simply forwards the request.
    internal void RequestRestart()
    {
        if(!CoopSession.Active || Editing) return;
        if(!Host) Send(Message.RestartRequest,w=>w.Put(Epoch));
        else if(CoopSession.InHeroFlow)
        {
            var hero=CoopSession.RequireHeroFlow();
            hero.Endgame.Retry(hero);
        }
        else if(CoopSession.InBossFlow) StartRound(true);
    }

    // One teardown per round, whichever side asks for it. The pause exit, the automatic return
    // after a result and a guest request all end the same round, and a second Prepare used to
    // start a concurrent Leave after the first had already released the save references.
    internal bool CanTeardown => Host && lastPreparedEpoch!=Epoch;
    // The destination page must already be in the ordered Lobby stream before the guest is told to
    // tear down: both travel on channel 0, so the page is adopted first and the later tick can never
    // paint the previous page (equipment) during a selection exit. Callers that change the page
    // broadcast it themselves before calling this.
    internal void CommitTeardown()
    {
        lastPreparedEpoch=Epoch;
        Send(Message.Prepare,w=>w.Put(Epoch));
#if THOIFNET_TEST
        BattleExitTraceTest.Trace("host Prepare sent epoch="+Epoch);
        // The captured guest log had one Pause(true) arriving immediately behind the Prepare of the
        // same round, while the guest was already leaving. That old order is replayed here only in an
        // isolated, trace-armed run and only for the epoch the log shows, so the ignore path above is
        // exercised against real wire order instead of a synthetic call.
        if(BattleExitTraceTest.LatePause && Host && Epoch==FirstTestBossEpoch+4 && Lobby.Selecting)
        {
            SendPause(true);
            BattleExitTraceTest.Trace("host injected late Pause(true) epoch="+Epoch+" selecting="+Lobby.Selecting);
        }
#endif
    }
    internal void ResetDisplayedPage()=>displayedSelection=null;
    private IEnumerator Prepare()
    {
        if(CoopSession.Hero is {Suspended:true})
        {
            yield return CoopSession.GuardedBossReturn(this);
            yield break;
        }
        bool hero = CoopSession.InHeroFlow;
        yield return CoopSession.Leave();
        if(CoopSession.Active) yield break;
        if (hero && !Host) Send(Message.HeroReturned, w => w.Put(Epoch));
        Plugin.Instance.Paused=false;
        // The destination page is whatever the host already published in the ordered Lobby; this
        // only forces the tick to evaluate it now that the battle scene is gone.
        displayedSelection=null;
    }

    internal void StopTransport()
    {
        // Keep the scene and temporary save bindings alive until shutdown after a failed transition.
        manager.Stop();
        peer=null;
    }

    public void Dispose()
    {
        if(disposed) return;
        try {Pair?.FlushWrites();SendDurablePackets();}
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
        {
            if(!pairSaveFailed)
            {
                pairSaveFailed=true;
                Plugin.Instance.PairNotice="配对档收尾失败："+ex.Message;
                Plugin.Log.LogError(Plugin.Instance.PairNotice);
            }
        }
        DisposeAfterPairWrites();
    }

    internal void DisposeAfterPairWrites()
    {
        if(disposed) return;
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Leave.DisposeNetwork");
#endif
        disposed=true;
        ReleaseCampPreload();
        DrainDeferred();
        FlushLatencySensitive();
#if THOIFNET_TEST
        using(new Wp0MeasurementTest.Segment("Leave.QueuePerformanceReport"))
#endif
        Performance.Save();
        EquipmentUI.Release();EncounterUI.Release();Inputs.Dispose();World.Clear();PlayerMarkers.Release();BattleMusic.Clear();CombatTips.Release();BattleVisuals.Clear();EquipmentVisuals.Clear();
        RoundPresentation.Reset();manager.Stop();
        if(Instance==this) { CoopSession.CloseBossLobby(); Instance=null; }
    }

    private static string Fingerprint(string path)
    {
        using var file=File.OpenRead(path);
        using var hash=SHA256.Create();
        return string.Concat(hash.ComputeHash(file).Select(b=>b.ToString("x2",CultureInfo.InvariantCulture)));
    }
}

[HarmonyPatch(typeof(PlayerMove),"OnFixedUpdate")]
internal static class ObserveRemoteMovementStep
{
    private static void Postfix(PlayerMove __instance,bool __runOriginal)
    {
        if(__runOriginal && NetworkSession.Instance is {Host:true} session)
            session.ObserveMovementFixedUpdate(__instance);
    }
}
