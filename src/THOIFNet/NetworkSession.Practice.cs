using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class NetworkSession
{
    private enum PracticeAction : byte { Preview, Edit, Submit, Dismiss, Launch, CancelEdit }

    internal EncounterSelection Preview;
    internal LoadoutSelection? Draft;
    internal bool Editing=>Draft.HasValue;
    internal bool Submitted { get; private set; }
    private LoadoutSelection? guestDraft;
    private bool confirmingEquipment;
    private uint editId;

    internal bool PracticePaused=>Instance==this && Connected && CoopSession.Mode==CoopMode.BossBattle && InBattle && Plugin.Instance.Paused &&
        !CoopSession.Starting && !CoopSession.Finished && !Plugin.Instance.LeavingRoom && !Lobby.ReturningFromBattle;

    private void SendPractice(PracticeAction action,Action<NetDataWriter>? payload=null)
    {
        Send(Message.Practice,w=>{
            w.Put(Epoch);
            w.Put((byte)action);
            payload?.Invoke(w);
        });
    }

    internal void PreviewEncounter(EncounterSelection value)
    {
        if(!Host || !PracticePaused || Editing || Preview.Equals(value)) return;
        Preview=value;
        CoopPractice.Refresh(PausePanel.Instance,value);
        SendPractice(PracticeAction.Preview,value.Write);
    }

    internal void StartPractice()
    {
        if(!Host || !PracticePaused || Editing) return;
        if(Preview.Equals(Lobby.Encounter)) RequestRestart();
        else LaunchPractice(Preview,Lobby.Choices[0],Lobby.Choices[1]);
    }

    internal void OpenBattleBook()
    {
        if(!PracticePaused || Editing || CoopLobbyPage.NativeModalOpen || DynamicPanel.Instance.BtnClickCD>0) return;
        if(!Host) { SendPractice(PracticeAction.Edit); return; }
        editId++;
        SendPractice(PracticeAction.Edit,w=>w.Put(editId));
        EditBattleBook();
    }

    private void EditBattleBook()
    {
        Draft=Lobby.Choices[Lobby.Local];
        var panel=PausePanel.Instance;
        CoopPauseTasks.CloseSettingsPage(panel);
        panel.gameObject.SetActive(false);
        EquipmentUI.Show(this);
    }

    internal void SubmitBattleBook()
    {
        if(!PracticePaused || !Editing || Submitted || CoopLobbyPage.NativeModalOpen || DynamicPanel.Instance.BtnClickCD>0) return;
        Submitted=true;
        if(Host) DecideBattleBook();
        else SendPractice(PracticeAction.Submit,w=>{w.Put(editId);Draft!.Value.Write(w);});
    }

    private void DecideBattleBook()
    {
        if(!Submitted || !guestDraft.HasValue) return;
        var first=Draft!.Value;
        var second=guestDraft.Value;
        if(first.SameEquipment(Lobby.Choices[0]) && second.SameEquipment(Lobby.Choices[1]))
        {
            DismissBattleBook();
            return;
        }
        EquipmentUI.Hide();
        confirmingEquipment=true;
        var pendingEdit=editId;
        HeroConfirmation.Show(100032,apply=>{
            if(!PracticePaused || !confirmingEquipment || pendingEdit!=editId) return;
            confirmingEquipment=false;
            if(apply) LaunchPractice(Lobby.Encounter,first,second);
            else DismissBattleBook();
        });
    }

    internal void CancelBattleBook()
    {
        if(!PracticePaused || !Editing) return;
        if(Host) DismissBattleBook();
        else SendPractice(PracticeAction.CancelEdit,w=>w.Put(editId));
    }

    internal void ResetBattleBook()
    {
        if(!Editing) return;
        if(confirmingEquipment) HeroConfirmation.Close();
        EquipmentUI.Hide();
        confirmingEquipment=false;
        Draft=guestDraft=null;
        Submitted=false;
        if(PausePanel.m_Instance) PausePanel.m_Instance.gameObject.SetActive(true);
    }

    private void DismissBattleBook()
    {
        if(Host) SendPractice(PracticeAction.Dismiss);
        ResetBattleBook();
        if(PausePanel.m_Instance) CoopPractice.Refresh(PausePanel.m_Instance,Preview);
    }

    private void LaunchPractice(EncounterSelection target,LoadoutSelection first,LoadoutSelection second)
    {
        if(Host)
            SendPractice(PracticeAction.Launch,w=>{
                target.Write(w);
                first.Write(w);
                second.Write(w);
            });
        ResetBattleBook();
        // Keep the battle clock frozen while the existing preparation handshake loads
        // the new assets. A normal Begin follows only when both peers warmed this revision.
        Plugin.Instance.ResetPauseForRound();
        Time.timeScale=0;
        InBattle=false;
        Lobby.PreparePractice(target,first,second);
    }

    private void ReadPractice(NetDataReader reader)
    {
        Protocol.Require(reader,5);
        uint epoch=reader.GetUInt();
        var action=(PracticeAction)reader.GetByte();
        if(epoch!=Epoch || !PracticePaused) {reader.SkipBytes(reader.AvailableBytes);return;}
        // A pending cancel applies the host's pause to the clock without
        // opening the panel. Its native practice rows may not exist yet.
        var panel=PausePanel.m_Instance;
        bool visible=panel && panel.gameObject.activeInHierarchy && !panel.HideDuration;
        switch(action)
        {
            case PracticeAction.Preview when !Host:
                Preview=EncounterSelection.Read(reader);
                if(visible) CoopPractice.Refresh(panel!,Preview);
                break;
            case PracticeAction.Edit when Host:
                OpenBattleBook();
                break;
            case PracticeAction.Edit:
                Protocol.Require(reader,4);
                editId=reader.GetUInt();
                // Don't put an equipment page over an unfinished hide. The
                // panel's fade could otherwise close the menu after dismissal.
                if(!visible || !Plugin.Instance.GuestWantsPause)
                {
                    SendPractice(PracticeAction.CancelEdit,w=>w.Put(editId));
                    break;
                }
                EditBattleBook();
                break;
            case PracticeAction.Submit when Host:
                Protocol.Require(reader,4);
                var id=reader.GetUInt();
                var value=LoadoutSelection.Read(reader);
                if(!Editing || id!=editId || guestDraft.HasValue) break;
                if(EquipmentCatalog.Validate(value).Length>0) throw new InvalidDataException("无效的客机战斗配置");
                guestDraft=value;
                DecideBattleBook();
                break;
            case PracticeAction.CancelEdit when Host:
                Protocol.Require(reader,4);
                if(reader.GetUInt()==editId && Editing) DismissBattleBook();
                break;
            case PracticeAction.Dismiss when !Host:
                if(Editing) DismissBattleBook();
                break;
            case PracticeAction.Launch when !Host:
                var target=EncounterSelection.Read(reader);
                var first=LoadoutSelection.Read(reader);
                var second=LoadoutSelection.Read(reader);
                if(EquipmentCatalog.Validate(first).Length>0 || EquipmentCatalog.Validate(second).Length>0)
                    throw new InvalidDataException("无效的练习战斗配置");
                LaunchPractice(target,first,second);
                break;
            default: throw new InvalidDataException("无效的暂停练习操作");
        }
    }
}
