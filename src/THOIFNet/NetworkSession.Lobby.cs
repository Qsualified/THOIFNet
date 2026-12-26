using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal enum LobbyDisconnect : byte { Version=1, Full, Kicked }

internal sealed partial class NetworkSession
{
    private readonly HashSet<IPAddress> kickedAddresses=new();
    private double startAt;
    private uint startToken;
    private int readyFrame;
    private bool awaitingStart;
    private HeroCampPreload? campPreload;
#if THOIFNET_TEST
    internal double LobbyEntryStarted {get;private set;}
#endif
    private (bool P1,bool P2,bool Unlocked,bool PairReady,byte Seconds,uint Commit,HeroRules Rules,byte BossHp)? sentLobbyState;

    // Room lifetime, independent of readiness, rounds and the player's pair save.
    internal byte BossHp {get;private set;}=Protocol.DefaultBossHp;
    internal HeroRules Rules {get;private set;}
    internal bool CanEditRoomSettings=>Host && LobbyRoomIdle && !P1Ready && !P2Ready && !Plugin.Instance.LeavingRoom;

    internal void ToggleRule(HeroRules rule)
    {
        if(CanEditRoomSettings) Rules^=rule;
    }

    internal void ChangeBossHp(int step)
    {
        int next=BossHp+step;
        if(CanEditRoomSettings && next>=Protocol.MinBossHp && next<=Protocol.MaxBossHp)
            BossHp=(byte)next;
    }

    internal bool P1Ready {get;private set;}
    internal bool P2Ready {get;private set;}
    internal int RemotePort=>peer!.Port;
    internal byte LobbySeconds {get;private set;}
    internal bool StartingLobby => awaitingStart;
    internal bool LobbyHostUnlocked => Host?DataMgr.UnlockHeroMode():hostUnlocked;
    private bool hostUnlocked,hostPairReady,receivedLobbyState;
    internal bool LobbyPairReady => Pair?.Ready==true && (Host?Pair.Store.Current?.Open==null:hostPairReady);
    internal bool LobbyRoomIdle => !InBattle && !CoopSession.Active && !Lobby.ConfigurationReceived && !waitingHeroReturn;
    internal bool CanToggleLobbyReady => Connected && LobbyRoomIdle && !Plugin.Instance.LeavingRoom &&
        !Plugin.Instance.LeaveFailed && (Host
            ? P1Ready || LobbyHostUnlocked && CanBeginHero
            : !awaitingStart && (P2Ready || LobbyHostUnlocked && LobbyPairReady));
    internal bool CanKick => Host && Connected && LobbyRoomIdle && !P2Ready &&
        !Plugin.Instance.LeavingRoom && !Plugin.Instance.LeaveFailed;

    internal void KickGuest()
    {
        if(!CanKick) return;
        kickedAddresses.Add(LobbyAddress(peer!.Address));
        peer.Disconnect(new[]{(byte)LobbyDisconnect.Kicked});
    }

    internal void ToggleLobbyReady()
    {
        if(!CanToggleLobbyReady || CoopLobbyPage.NativeModalOpen || DynamicPanel.Instance.BtnClickCD>0) return;
        if(Host?P1Ready:P2Ready) {SetLobbyReady(false);return;}
        var current=peer;
        EntryPrompt(ok => {
            if(ok && Instance==this && peer==current && CanToggleLobbyReady) SetLobbyReady(true);
        });
    }

    private static IPAddress LobbyAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6?address.MapToIPv4():address;

    private void SetLobbyReady(bool ready)
    {
        if(Host)
        {
            P1Ready=ready;
            TickLobbyStart();
            return;
        }
        P2Ready=ready;
        Send(Message.LobbyReady,w=>{w.Put(Epoch);w.Put(ready);});
        if(!ready)
        {
            LobbySeconds=0;
            startToken=0;
            ReleaseCampPreload();
        }
    }

    private void ReadLobbyReady(NetDataReader reader)
    {
        Protocol.Require(reader,5);
        uint epoch=reader.GetUInt();
        byte ready=reader.GetByte();
        if(ready>1) throw new InvalidDataException(CoopText.Get("network.invalidLobby"));
        if(epoch!=Epoch || !LobbyRoomIdle || !Connected) return;
        P2Ready=ready!=0 && LobbyHostUnlocked && CanBeginHero;
        if(!P2Ready)
        {
            startAt=0;
            LobbySeconds=0;
            awaitingStart=false;
            ReleaseCampPreload();
        }
    }

    private void ReadLobbyState(NetDataReader reader)
    {
        if(reader.AvailableBytes!=(Host?8:15)) throw new InvalidDataException(CoopText.Get("network.invalidLobby"));
        var epoch=reader.GetUInt();
        if(Host)
        {
            var token=reader.GetUInt();
            if(epoch!=Epoch || token!=startToken || !P1Ready || !P2Ready ||
                !Connected || !LobbyHostUnlocked || !CanBeginHero) return;
            if(awaitingStart) BeginHero();
            else if(LobbySeconds==3 && startAt==0)
            {
                startAt=Time.realtimeSinceStartupAsDouble+3;
                StartCampPreload();
            }
            return;
        }

        var p1=reader.GetByte();
        var p2=reader.GetByte();
        var unlocked=reader.GetByte();
        var pairReady=reader.GetByte();
        var seconds=reader.GetByte();
        var commit=reader.GetUInt();
        var rules=Protocol.ReadHeroRules(reader);
        var bossHp=Protocol.ReadBossHp(reader);
        if(p1>1 || p2>1 || unlocked>1 || pairReady>1 || seconds>3)
            throw new InvalidDataException(CoopText.Get("network.invalidLobby"));
        if(!LobbyRoomIdle || !Connected) return;
        // A replacement guest may join a room that has already hosted a run.
        if(!receivedLobbyState)
        {
            receivedLobbyState=true;
            Epoch=epoch;
        }
        if(epoch!=Epoch) return;
        Rules=rules;
        BossHp=bossHp;
        hostUnlocked=unlocked!=0;
        hostPairReady=pairReady!=0;
        P1Ready=p1!=0;
        if(!hostUnlocked || !hostPairReady) P2Ready=false;
        LobbySeconds=P2Ready?seconds:(byte)0;
        awaitingStart=P1Ready && P2Ready && p2!=0 && seconds==0 && commit!=0;
        startToken=LobbySeconds>0 && P1Ready && p2!=0?commit:0;
        if(startToken!=0) readyFrame=Time.frameCount;
        if(awaitingStart) Send(Message.LobbyState,w=>{w.Put(Epoch);w.Put(commit);});
        else if(LobbySeconds==0) ReleaseCampPreload();
    }

    private void TickLobbyStart()
    {
        if(!Host)
        {
            // Give the room a frame to display both badges before acknowledging
            // the countdown and starting any potentially expensive asset work.
            if(startToken==0 || Time.frameCount==readyFrame) return;
            var token=startToken;
            startToken=0;
            Send(Message.LobbyState,w=>{w.Put(Epoch);w.Put(token);});
            StartCampPreload();
            return;
        }
        bool unlocked=LobbyHostUnlocked;
        bool eligible=unlocked && CanBeginHero;
        if(!eligible) P1Ready=P2Ready=false;
        if(!P1Ready || !P2Ready)
        {
            startAt=0;
            LobbySeconds=0;
            awaitingStart=false;
            ReleaseCampPreload();
        }
        else if(!awaitingStart)
        {
            // Use distinct tokens for the displayed ready state and the final
            // start. A late reply from a cancelled countdown cannot enter camp.
            if(LobbySeconds==0)
            {
                LobbySeconds=3;
                if(++startToken==0) ++startToken;
            }
            else if(startAt>0)
            {
                var remaining=Math.Ceiling(startAt-Time.realtimeSinceStartupAsDouble);
                LobbySeconds=(byte)Math.Max(0,Math.Min(3,remaining));
                if(LobbySeconds==0)
                {
                    awaitingStart=true;
                    if(++startToken==0) ++startToken;
                }
            }
        }

        var next=(P1Ready,P2Ready,Unlocked:unlocked,PairReady:LobbyPairReady,
            Seconds:LobbySeconds,Commit:awaitingStart || LobbySeconds==3 && startAt==0?startToken:0u,Rules,BossHp);
        if(sentLobbyState==next) return;
        sentLobbyState=next;
        Send(Message.LobbyState,w=>{
            w.Put(Epoch);w.Put(next.P1Ready);w.Put(next.P2Ready);w.Put(next.Unlocked);
            w.Put(next.PairReady);w.Put(next.Seconds);w.Put(next.Commit);w.Put((byte)next.Rules);w.Put(next.BossHp);
        });
    }

    private void StartCampPreload()
    {
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A08")=="off") return;
#endif
        campPreload??=new HeroCampPreload(Host);
    }

    internal HeroCampPreload? TakeCampPreload()
    {
        var preload=campPreload;
        campPreload=null;
        return preload;
    }

    private void ReleaseCampPreload()=>TakeCampPreload()?.Dispose();

    private void ResetLobbyStart(bool entering=false)
    {
#if THOIFNET_TEST
        if(entering) LobbyEntryStarted=Time.realtimeSinceStartupAsDouble;
#endif
        if(!entering) ReleaseCampPreload();
        if(!Host) startToken=0;
        P1Ready=P2Ready=awaitingStart=hostUnlocked=hostPairReady=false;
        LobbySeconds=0;
        startAt=0;
        sentLobbyState=null;
    }

    private void OnLobbyPeerLost(NetPeer source,DisconnectReason reason,LobbyDisconnect detail)
    {
        if(source!=peer || Plugin.Instance.LeavingRoom) return;
        var plugin=Plugin.Instance;
        Plugin.Log.LogInfo("Peer disconnected: "+reason);
        if(!Host && Pair?.Store?.Current?.Open is SettlementBasis pending)
            HeroPairSession.ShowPending(Pair.Store,pending,Pair.Local);
        ObserveReliableQueues();
        peer=null;
        ResetLobbyStart();
        if(Host && LobbyRoomIdle)
        {
            plugin.StartCoroutine(TransitionCoroutine.Run(FinishLobbyPeerLoss(source),FailHeroExit).GetEnumerator());
            return;
        }

        if(CoopSession.Hero is not {Suspended:true})
        {
            Lobby.Selecting=true;
            Lobby.ResetReady();
        }
        displayedSelection=null;
        RoundPresentation.Reset();
        EquipmentUI.Hide();
        EncounterUI.Hide();
        string key=reason switch
        {
            DisconnectReason.ConnectionRejected when detail==LobbyDisconnect.Full => "network.full",
            DisconnectReason.ConnectionRejected when detail==LobbyDisconnect.Kicked => "network.kicked",
            DisconnectReason.RemoteConnectionClose when detail==LobbyDisconnect.Kicked => "network.kicked",
            DisconnectReason.InvalidProtocol or DisconnectReason.ConnectionRejected => "network.version",
            _ when Pair==null => "network.timeout",
            _ => "network.disconnected"
        };
#if THOIFNET_TEST
        if(Pilot is {MenuLoss:true} pilot) pilot.RecordPausedLoss(reason);
#endif
        plugin.RoomError(CoopText.Get(key));
        plugin.LeaveRoom(false);
    }

    private IEnumerator FinishLobbyPeerLoss(NetPeer source)
    {
        foreach(var frame in WaitForPairWrites()) yield return frame;
        if(disposed || Plugin.Instance.LeavingRoom) yield break;
        Pair=null;
        historyIncoming.Clear();
        revisionIncoming.Clear();
        revisionOutgoing.Clear();
        pairIncomingBytes=0;
        if(kickedAddresses.Contains(LobbyAddress(source.Address))) Plugin.Instance.Status=CoopText.Get("network.kickedHost");
        else Plugin.Instance.RoomError(CoopText.Get("network.guestLeft"));
    }
}
