using System;
using System.IO;
using LiteNetLib.Utils;
using Rabi;
using UnityEngine;

namespace THOIFNet;

internal enum CompassReply : byte { Accepted, Declined, Withdrawn, TimedOut, OutOfRange, Interrupted, Busy }

internal sealed partial class HeroCamp
{
    private const float CompassTimeout=15f;
    private uint nextCompassRequest, localCompassRequest;
    private (uint Request,int From) compassInvite;
    private float compassDeadline;
    private bool compassDialog, compassAnswerSent, hostCompassHint;
    private string? compassNotice;
    internal bool CompassPending => compassInvite.Request!=0;
    internal bool HostCompassHint => hostCompassHint;
    internal event Action<int>? CompassAccepted;

    private void RequestCompass(NetworkSession room)
    {
        var run=CoopSession.RequireHeroFlow();
        if(localCompassRequest!=0 || CompassPending || !CampCompass.FirstCamp(run) ||
            !FreeToInteract(run,room.Host?1:2) || run.Trade.Awaiting) return;
        uint request=++nextCompassRequest;
        if(room.Host) StartCompass(room,run,request,1);
        else
        {
            localCompassRequest=request;
            SendCompass(room,Message.CompassInvite,request,2);
        }
    }

    private void StartCompass(NetworkSession room,HeroRun run,uint request,int from)
    {
        if(CompassPending || Phase!=CampPhase.Free || !room.RemoteReady ||
            Waiting!=0 || Bags!=0 || run.Trade.BusyMask!=0 || !FreeToInteract(run,1) ||
            ActorContexts.Actors.Count!=2 || !CampCompass.FirstCamp(run) || !CampCompass.Find())
        {
            ReportCompass(room,request,from,CompassReply.Busy);
            return;
        }
        if(CompassInterruption(run) is CompassReply reason)
        {
            ReportCompass(room,request,from,reason);
            return;
        }
        compassInvite=(request,from);
        compassNotice=null;
        compassDeadline=Time.realtimeSinceStartup+CompassTimeout;
        Waiting=1<<(from-1);
        SendCompass(room,Message.CompassInvite,request,from);
        Publish();
    }

    private CompassReply? CompassInterruption(HeroRun run)
    {
        var panel=DynamicPanel.Instance;
        if(run.Leaving || Plugin.Instance.LeavingRoom || Plugin.Instance.Paused || Time.timeScale==0 ||
            CameraFollow.Instance.Performance || HeroModePerformance.Performance ||
            PausePanel.Instance.gameObject.activeInHierarchy || DialoguePanel.Instance.gameObject.activeInHierarchy ||
            panel.ExistTC || panel.ExistTeaching || panel.ExistFrame && !compassDialog)
            return CompassReply.Interrupted;

        var npc=CampCompass.Find();
        if(!npc) return CompassReply.Interrupted;
        foreach(var actor in ActorContexts.Actors)
        {
            if(!actor.CanSample || actor.Id==2 && !actor.Ready || actor.Dead ||
                !actor.Player.gameObject.activeInHierarchy) return CompassReply.Interrupted;
            using(actor.Enter())
                if(Player.InTheInteraction || Player.IsPerformancing || !Player.CurrentState || Player.CurrentState.State==State.Static)
                    return CompassReply.Interrupted;
            var delta=actor.Player.transform.position-npc!.transform.position;
            if(Mathf.Abs(delta.x)>npc.InteractableRangeRadius || Mathf.Abs(delta.y)>20f)
                return CompassReply.OutOfRange;
        }
        return null;
    }

    private void TickCompass(NetworkSession room,HeroRun run)
    {
        var panel=DynamicPanel.Instance;
        if(room.Host && CampCompass.Find() is { } npc && npc)
        {
            var first=ActorContexts.Primary;
            hostCompassHint=first!=null && first.CanSample && panel.ShowNPCTip &&
                FreeToInteract(run,1) && !CameraFollow.Instance.Performance &&
                !Player.InTheInteraction && !Player.IsPerformancing && Player.CurrentState && Player.CurrentState.State!=State.Static &&
                Target(first)==npc;
            if(hostCompassHint)
            {
                npc.ShowOutLine();
                if(!panel.NpcTipGo.activeSelf || panel.NpcTip.transId!=CampCompass.TipId) CampCompass.ShowHint();
            }
            else
            {
                npc.HideOutLine();
                if(panel.NpcTip.transId==CampCompass.TipId) panel.HideNpcTip();
            }
        }
        else if(!room.Host && CampCompass.Find() is { } local && local)
        {
            if(GuestOutline==CampCompass.Id && !CompassPending) local.ShowOutLine();
            else local.HideOutLine();
        }
        if(CompassPending)
        {
            if(room.Host && PendingCompassFailure(run) is CompassReply reason)
            {
                FinishCompass(room,reason);
                return;
            }
            if(compassInvite.From==(room.Host?1:2) || compassAnswerSent) return;
            if(Plugin.Instance.Paused || run.FixedView.CampCameraLocked && !room.Host ||
                panel.ExistTC || panel.ExistTeaching || DialoguePanel.Instance.gameObject.activeInHierarchy ||
                PausePanel.Instance.gameObject.activeInHierarchy || panel.ExistFrame && !compassDialog && !run.Trade.Awaiting ||
                compassDialog && !panel.ExistFrame)
            {
                ReplyToCompass(room,CompassReply.Interrupted);
                return;
            }
            if(!compassDialog && !run.Trade.Awaiting && panel.BtnClickCD<=0)
            {
                compassDialog=true;
                var pending=compassInvite;
                HeroConfirmation.Show("compass.confirm",accepted=>{
                    if(compassInvite!=pending || NetworkSession.Instance!=room || !room.Connected ||
                        CoopSession.HeroInFlow!=run || run.Leaving || Plugin.Instance.LeavingRoom) return;
                    compassDialog=false;
                    ReplyToCompass(room,accepted?CompassReply.Accepted:CompassReply.Declined);
                },$"P{compassInvite.From}");
            }
            return;
        }
        if(compassNotice!=null && run.Trade.LocalPage==TradePage.None && !panel.ExistFrame &&
            !panel.ExistTC && !panel.ExistTeaching && panel.BtnClickCD<=0)
        {
            panel.ShowTipFrame(CoopText.Get(compassNotice),()=>{},stayTime:2.5f);
            compassNotice=null;
        }
    }

    private CompassReply? PendingCompassFailure(HeroRun run) =>
        Time.realtimeSinceStartup>=compassDeadline ? CompassReply.TimedOut : CompassInterruption(run);

    private void ReplyToCompass(NetworkSession room,CompassReply reply)
    {
        if(!CompassPending || compassAnswerSent) return;
        if(room.Host)
        {
            if(reply==CompassReply.Accepted) reply=PendingCompassFailure(CoopSession.RequireHeroFlow())??reply;
            FinishCompass(room,reply);
        }
        else
        {
            compassAnswerSent=true;
            SendCompass(room,Message.CompassAnswer,compassInvite.Request,compassInvite.From,reply);
        }
    }

    private void FinishCompass(NetworkSession room,CompassReply reply)
    {
        var (request,from)=compassInvite;
        ResetCompass();
        Waiting=0;
        if(reply==CompassReply.Accepted)
        {
            Phase=CampPhase.Compass;
            Publish();
            CompassAccepted?.Invoke(from);
            SendCompass(room,Message.CompassAnswer,request,from,reply);
            PresentCompassReply(from,reply,1);
            room.BeginExpedition();
            return;
        }
        SendCompass(room,Message.CompassAnswer,request,from,reply);
        Publish();
        PresentCompassReply(from,reply,1);
    }

    private void ReportCompass(NetworkSession room,uint request,int from,CompassReply reply)
    {
        if(from==2) SendCompass(room,Message.CompassAnswer,request,from,reply);
        else PresentCompassReply(from,reply,1);
    }

    private void PresentCompassReply(int from,CompassReply reply,int local)
    {
        Plugin.Log.LogInfo($"HERO compass result {reply} from=P{from}");
        compassNotice=reply switch
        {
            CompassReply.Declined when from==local => "compass.declined",
            CompassReply.Withdrawn when from!=local => "compass.withdrawn",
            CompassReply.TimedOut => "compass.timeout",
            CompassReply.OutOfRange => "compass.range",
            CompassReply.Interrupted => "compass.interrupted",
            CompassReply.Busy => "compass.busy",
            _ => null
        };
    }

    private void SendCompass(NetworkSession room,Message type,uint request,int from,CompassReply reply=default) =>
        room.Send(type,w=>{
            w.Put(room.Epoch);w.Put(Visit);w.Put(Cycle);w.Put(request);w.Put((byte)from);
            if(type==Message.CompassAnswer) w.Put((byte)reply);
        });

    private void ReadCompass(NetworkSession room,Message type,NetDataReader r,uint visit,uint cycle)
    {
        bool answer=type==Message.CompassAnswer;
        if(r.AvailableBytes!=(answer?6:5)) throw new InvalidDataException("地图仪邀请消息长度错误");
        uint request=r.GetUInt();
        int from=r.GetByte();
        CompassReply reply=answer?(CompassReply)r.GetByte():default;
        if(request==0 || from is not (1 or 2) || reply>CompassReply.Busy ||
            room.Host && (!answer && from!=2 ||
            answer && !(from==2?reply==CompassReply.Withdrawn:reply is CompassReply.Accepted or CompassReply.Declined or CompassReply.Interrupted)))
            throw new InvalidDataException("地图仪邀请消息无效");
        if(visit!=Visit || cycle!=Cycle) return;
        var invite=(request,from);
        var run=CoopSession.RequireHeroFlow();
        if(room.Host)
        {
            if(!answer) StartCompass(room,run,request,from);
            else if(compassInvite==invite) FinishCompass(room,PendingCompassFailure(run)??reply);
        }
        else if(!answer)
        {
            compassInvite=invite;
            compassNotice=null;
        }
        else if(compassInvite==invite)
        {
            ResetCompass();
            if(reply==CompassReply.Accepted) CompassAccepted?.Invoke(from);
            PresentCompassReply(from,reply,2);
        }
        else if(from==2 && localCompassRequest==request)
        {
            localCompassRequest=0;
            if(!CompassPending) PresentCompassReply(from,reply,2);
        }
    }

    private void ResetCompass()
    {
        if(compassDialog) HeroConfirmation.Close();
        compassInvite=default;
        localCompassRequest=0;
        compassDialog=compassAnswerSent=cancelSent=hostCompassHint=false;
        compassNotice=null;
        HideCancelTip();
    }
}
