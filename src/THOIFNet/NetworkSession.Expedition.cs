using System;
using System.IO;
using LiteNetLib.Utils;
using Newtonsoft.Json;

namespace THOIFNet;

internal sealed partial class NetworkSession
{
    private string? expeditionHead, expeditionOpen;

    internal void BeginExpedition()
    {
        var run = CoopSession.RequireHeroFlow();
        if (!CaptureHero(run)) return;
        Send(Message.HeroToBoss, w => w.Put(Epoch));
        EnterExpedition();
    }

    private void EnterExpedition()
    {
        var store = Pair!.Store;
        var open = store.Current!.Open!;
        if (open.Phase != "camp" || open.Level != -1 || open.Ending != null || open.Rewards != null ||
            Array.Exists(open.Scores, score => score.History.Length != 0))
            throw new InvalidDataException(CoopText.Get("boss.expeditionCamp"));
        expeditionHead = store.Head;
        expeditionOpen = JsonConvert.SerializeObject(open);
        CoopSession.EnterBoss();
        InBattle = false;
        RemoteReady = false;
        Lobby.ResetExpedition();
        ResetDisplayedPage();
        ResetRemoteInput();
        if (!Host)
        {
            RemoteReady = true;
            Send(Message.Ready,w=>w.Put(Epoch));
        }
        Plugin.Log.LogInfo($"HERO expedition opened epoch={Epoch} run={open.Run} head={expeditionHead}");
    }

    internal void CheckExpeditionBasis()
    {
        var store = Pair!.Store;
        if (store.Head != expeditionHead || JsonConvert.SerializeObject(store.Current!.Open) != expeditionOpen)
            throw new InvalidOperationException("Boss expedition changed the open Hero pair record");
    }

    // The old epoch carries the requested destination. Once both scenes have loaded,
    // the normal BossToHero of the new epoch releases the camp without opening the compass.
    private bool returnToFreeCamp;

    internal void RequestCampReturn()
    {
        if (CoopSession.Hero is not {Suspended:true} || CoopSession.Starting || Plugin.Instance.LeavingRoom) return;
        if (CoopSession.Mode == CoopMode.BossBattle)
        {
            if(Editing || !InBattle || CoopSession.Finished || Lobby.ReturningFromBattle || (Host && !CanTeardown)) return;
            Send(Message.BossToHero,w=>w.Put(Epoch));
            if(Host)
            {
                returnToFreeCamp=true;
                Lobby.ReturnSelectionFromBattle();
            }
            return;
        }
        Send(Message.BossToHero, w => w.Put(Epoch));
        if (Host) ExitExpedition();
    }

    private void ExitExpedition()
    {
        returnToFreeCamp=false;
        CheckExpeditionBasis();
        EncounterUI.Hide();
        EquipmentUI.Release();
        Lobby.ResetExpedition();
        CoopSession.ExitBoss();
        InBattle = true;
        RemoteReady = Host;
        ResetRemoteInput();
        if (!Host) SceneReady();
        Plugin.Log.LogInfo($"HERO expedition closed epoch={Epoch} head={expeditionHead}");
        expeditionHead = expeditionOpen = null;
    }

    private void ReadExpedition(Message type, NetDataReader reader)
    {
        if (reader.AvailableBytes != sizeof(uint)) throw new InvalidDataException(CoopText.Get("boss.expeditionPacket"));
        var epoch = reader.GetUInt();
        if (type == Message.HeroToBoss && Host)
            throw new InvalidDataException(CoopText.Get("boss.expeditionAuthority"));
        if (epoch != Epoch) return;
        if (type == Message.HeroToBoss)
        {
            if (CoopSession.HeroInFlow is {Camp.Phase:CampPhase.Compass} run && CampCompass.FirstCamp(run))
                EnterExpedition();
        }
        else if(CoopSession.Mode==CoopMode.BossBattle && CoopSession.Hero is {Suspended:true} && InBattle && !CoopSession.Starting)
        {
            if(Host)
            {
                if(Plugin.Instance.Paused) RequestCampReturn();
            }
            else returnToFreeCamp=true;
        }
        else if (CoopSession.CampOverlay && !CoopSession.Starting)
        {
            if (Host) RequestCampReturn();
            else ExitExpedition();
        }
    }
}
