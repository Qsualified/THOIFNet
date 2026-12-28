using System;
using System.Collections;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using Spine.Unity;
using UnityEngine;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal enum RoundDisplay : byte { Loading,Intro,Combat,Win,Defeat }

// Only the original visual prefabs are played. Native BattleAfter/ReStart never run.
internal static class RoundPresentation
{
#if THOIFNET_TEST
    internal static bool Enabled=>NetworkSession.Instance?.Pilot is {MovingPlay:true} || !Plugin.Isolated || FrontendTest.Enabled || HeroExpeditionTest.Enabled || ArenaDualTest.Enabled ||
        Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="Compass" || DeveloperOverlayTest.Manual;
#else
    internal static bool Enabled=>true;
#endif
    internal static RoundDisplay Phase;
    internal static bool Blocked=>CoopSession.InBossFlow && Enabled && NetworkSession.Instance?.InBattle==true && Phase!=RoundDisplay.Combat;
    internal static bool Frozen=>Blocked && Phase is RoundDisplay.Win or RoundDisplay.Defeat;
    internal static int Intros,Wins,Defeats;
    internal static bool LocalDone,RemoteDone;
    private static uint serial;
    private static int generation;
    private static GameObject? visual;
#if THOIFNET_TEST
    internal static Text? DefeatWait => Phase == RoundDisplay.Defeat && visual ? visual!.GetComponent<Text>() : null;
#endif
    private static bool introStarted;
    private static bool retryPrompt;
    // A step that ended without playing its choreography to the end is not a completed step. The
    // reason and the flags it left behind are kept until the next phase so diagnostics and test
    // evidence can tell it apart from a normal finish.
    private static string incomplete="";
    private static readonly System.Collections.Generic.List<object> records=new System.Collections.Generic.List<object>();
    internal static object Report=>new {Phase=Phase.ToString(),LocalDone,RemoteDone,Intros,Wins,Defeats,Incomplete=incomplete,Events=records.ToArray()};
    internal static void Reset()
    {
        Plugin.Instance.ResetPauseForRound();
        if(retryPrompt) {HeroConfirmation.Close();retryPrompt=false;}
        generation++;
        ClearVisual();
        if(UIMgr.Instance!=null) UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
        Phase=RoundDisplay.Loading;LocalDone=RemoteDone=introStarted=false;serial=0;incomplete="";
    }
    internal static void Update()
    {
        var session=NetworkSession.Instance;if(!CoopSession.InBossFlow || session==null || !session.InBattle || CoopSession.Starting || Plugin.Instance.LeavingRoom) return;
        if(!session.Host) return;
        if (!Enabled)
        {
            // Isolated runs can skip the visual intro. Both native actors still need the release.
            if (HeroDualCombatBridge.ArenaActive && Phase == RoundDisplay.Loading && session.RemoteReady &&
                CoopSession.NativeBattleControlsOpen) Change(session, RoundDisplay.Combat);
            return;
        }
        if(Phase==RoundDisplay.Loading && session.RemoteReady &&
            (!LoadingPanel.Instance || !LoadingPanel.Instance.gameObject.activeInHierarchy))
            Change(session,RoundDisplay.Intro);
        if(Phase==RoundDisplay.Intro && introStarted)
        {
#if THOIFNET_TEST
            if(session.Pilot is {MovingPlay:true} pilot)
            {
                if(pilot.Open && Boss.Instance && Boss.Instance.InCombat) Change(session,RoundDisplay.Combat);
            }
            else
#endif
            if ((HeroDualCombatBridge.ArenaActive ? ActorContexts.Primary?.Ready == true :
                ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1].Ready) && CoopSession.NativeBattleControlsOpen)
                Change(session,RoundDisplay.Combat);
        }
        if(Phase is RoundDisplay.Win or RoundDisplay.Defeat && LocalDone && RemoteDone)
        {
            LocalDone=RemoteDone=false;
            if(Phase==RoundDisplay.Defeat && CoopSession.Hero is {Suspended:true})
            {
                // Only the host owns the buttons. P2 stays on the failure screen until Begin or camp reset.
                ClearVisual();
                UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
                int token=generation;
                retryPrompt=true;
                HeroConfirmation.Show("boss.retryPrompt",retry=>{
                    if(!retryPrompt || token!=generation || session!=NetworkSession.Instance) return;
                    retryPrompt=false;
                    if(retry) session.RequestRestart();
                    else session.Lobby.ReturnSelectionFromBattle();
                },CoopSession.Result);
            }
            else session.Lobby.ReturnSelectionFromBattle();
        }
    }
    internal static void Finish(bool won)=>Change(NetworkSession.Instance!,won?RoundDisplay.Win:RoundDisplay.Defeat);
    private static void Change(NetworkSession session,RoundDisplay phase)
    {
        serial++;
        if (phase == RoundDisplay.Combat && HeroDualCombatBridge.ArenaActive)
            HeroDualCombatSync.SendArenaWalls(session);
        session.Send(Message.Presentation,w=>{
            w.Put(session.Epoch);w.Put(serial);w.Put((byte)phase);
            // A sequenced snapshot can lag or be lost. Release the guest at
            // P1's actual end-of-intro location on the ordered channel.
            if (phase == RoundDisplay.Combat && HeroDualCombatBridge.ArenaActive)
            {
                var at = ActorContexts.Primary!.Player.transform.position;
                w.Put(at.x);w.Put(at.y);
            }
        });
        Apply(session,phase);
    }
    internal static void Read(NetDataReader reader,NetworkSession session)
    {
        Protocol.Require(reader,9);var epoch=reader.GetUInt();var next=reader.GetUInt();var phase=(RoundDisplay)reader.GetByte();
        if(phase<RoundDisplay.Intro || phase>RoundDisplay.Defeat) throw new InvalidDataException("Invalid presentation phase");
        bool hasPosition = phase == RoundDisplay.Combat && reader.AvailableBytes == 8;
        Vector2 at = hasPosition ? new Vector2(Protocol.Float(reader),Protocol.Float(reader)) : default;
        if (reader.AvailableBytes != 0 || Mathf.Abs(at.x)>1000000 || Mathf.Abs(at.y)>1000000)
            throw new InvalidDataException("Invalid Boss opening position");
        if(!session.InBattle || epoch!=session.Epoch || !Protocol.Newer(next,serial) ||
            Phase is RoundDisplay.Win or RoundDisplay.Defeat) return;
        if (phase == RoundDisplay.Combat)
        {
            if (hasPosition != HeroDualCombatBridge.ArenaActive)
                throw new InvalidDataException("Unexpected Boss combat mode");
            if (hasPosition) HeroDualCombatBridge.OpenArenaGuest(at);
        }
        serial=next;Apply(session,phase);
    }
    internal static void ReadDone(NetDataReader reader,NetworkSession session)
    {
        Protocol.Require(reader,8);var epoch=reader.GetUInt();var next=reader.GetUInt();
        if(session.InBattle && epoch==session.Epoch && next==serial) RemoteDone=true;
    }
    private static void Apply(NetworkSession session,RoundDisplay phase)
    {
        Phase=phase;LocalDone=RemoteDone=false;incomplete="";
        Plugin.Log.LogInfo("ROUND PRESENTATION r"+session.Epoch+" "+phase);
        if(phase==RoundDisplay.Combat)
        {
            UIMgr.Instance.DefeatMask.gameObject.SetActive(false);Time.timeScale=1;BattleMusic.SetPaused(false);
            return;
        }
        generation++;
        ClearVisual();
        if(phase is RoundDisplay.Win or RoundDisplay.Defeat) Plugin.Instance.ResetPauseForRound();
        if(phase==RoundDisplay.Intro) Intros++;else if(phase==RoundDisplay.Win) Wins++;else Defeats++;
        Plugin.Instance.StartCoroutine(Play(session,phase,session.Epoch,serial,generation));
    }
    // A throw inside a Unity coroutine is swallowed by the engine, so nothing ran and the host waited
    // forever on a frozen frame with the pause menu disabled - no error, no way out except restarting
    // the game. The successful path is unchanged; only the failure exits below are new.
    private static void Release(NetworkSession session,uint epoch,uint id)
    {
        LocalDone=true;if(!session.Host) session.Send(Message.PresentationDone,w=>{w.Put(epoch);w.Put(id);});
    }
    // The step could not be played to its end. It must NOT be reported as done: sending
    // PresentationDone or setting LocalDone would tell both peers this choreography finished and let
    // the round advance into a battle whose opening was never shown. Instead the failure is recorded
    // once with the state it left behind, the visual is stopped, and the existing coordinated leave
    // runs so the peer cannot stay frozen on a step nobody will finish.
    private static void Incomplete(NetworkSession session,uint epoch,RoundDisplay phase,string reason,Exception? exception)
    {
        incomplete="r"+epoch+" "+phase+" "+reason+(exception==null?"":" ["+exception.Message+"]");
        ClearVisual();
        if(UIMgr.Instance!=null) UIMgr.Instance.DefeatMask.gameObject.SetActive(false);
        // Both flags are reported as they actually are, so a failure is never recorded as a finish.
        Plugin.Log.LogError("ROUND PRESENTATION incomplete "+incomplete
            +" localDone="+LocalDone+" remoteDone="+RemoteDone+" timeScale="+Time.timeScale
            +" inBattle="+session.InBattle+" epoch="+session.Epoch+" serial="+serial
            +(exception==null?"":" "+exception));
        // LeaveRoom performs the coordinated teardown (notify peer, dispose session, restore menu and
        // clock) and is safe to call once; it is the same path a user-initiated leave uses.
        var plugin=Plugin.Instance;
        plugin.LeaveRoom();
        // LeaveRoom declines when there is no live session to notify. That case must not leave the
        // local frame frozen with no menu and no peer to finish the step: release the clock itself.
        if(!plugin.LeavingRoom)
        {
            if(Time.timeScale==0) Time.timeScale=1;
            BattleMusic.SetPaused(false);
        }
    }
    private static IEnumerator Play(NetworkSession session,RoundDisplay phase,uint epoch,uint id,int token)
    {
        var ui=UIMgr.Instance;GameObject? prefab=null;GameObject? clone=null;Vector3? position=null;SkeletonGraphic? graphicMain=null;
        Animator[] animators=Array.Empty<Animator>();
        try
        {
            if(phase==RoundDisplay.Intro)
            {
                var boss=EquipmentVisuals.Prefab("battle/"+EncounterCatalog.Level.bossId).GetComponent<Boss>();prefab=boss.StartSpine;position=boss.StartSpinePos;
            }
            else if(phase==RoundDisplay.Win) {prefab=EquipmentVisuals.Prefab("presentation/win");AudioMgr.PlaySound(EnumBind.JueZhuo);}
            else prefab=ui.Die.GetComponent<DieAnim>().Prefab;
            var holder=new GameObject("THOIFNet-"+phase,typeof(RectTransform));holder.SetActive(false);holder.transform.SetParent(ui.transform,false);
            visual=holder;clone=Object.Instantiate(prefab,holder.transform);clone.SetActive(true);
            if(position.HasValue) ((RectTransform)clone.transform).anchoredPosition=position.Value;
            // These UI skeletons have no gameplay events. Progress is driven with unscaled time.
            var graphics=clone.GetComponentsInChildren<SkeletonGraphic>(true);
            foreach(var graphic in graphics) {graphic.UnscaledTime=true;graphic.Initialize(false);}
            animators=clone.GetComponentsInChildren<Animator>(true);
            foreach(var animator in animators) animator.updateMode=AnimatorUpdateMode.UnscaledTime;
            foreach(var delay in clone.GetComponentsInChildren<DelayShowChildrensRandom>(true)) delay.Unscaled=true;
            holder.SetActive(true);
            if(phase!=RoundDisplay.Intro)
            {
                Time.timeScale=0;
                ui.DefeatMask.gameObject.SetActive(true);ui.DefeatMask.color=new Color(0,0,0,phase==RoundDisplay.Win?.6f:.5f);
            }
            graphicMain=graphics.First();
        }
        catch(Exception exception)
        {
            // Setup never reached the animation, so this step did not play at all.
            Incomplete(session,epoch,phase,"setup",exception);
            yield break;
        }
        yield return null;
        if(token!=generation || session!=NetworkSession.Instance || epoch!=session.Epoch) yield break;
        // Inspecting the choreography is itself fallible: reading the current track or subscribing to
        // its completion can throw, and an unreadable track means the step cannot be judged finished.
        Spine.TrackEntry? entry;
        try {entry=graphicMain!.AnimationState.GetCurrent(0);}
        catch(Exception exception) {Incomplete(session,epoch,phase,"animation inspection",exception);yield break;}
        if(entry==null) {Incomplete(session,epoch,phase,"no active animation on "+prefab!.name,null);yield break;}
        if(phase==RoundDisplay.Intro) introStarted=true;
        var completed=entry.IsComplete;
        try {entry.Complete+=_=>completed=true;}
        catch(Exception exception) {Incomplete(session,epoch,phase,"animation completion hook",exception);yield break;}
#if THOIFNET_TEST
        if(FrontendTest.Enabled) records.Add(new {Epoch=epoch,Phase=phase.ToString(),Prefab=prefab.name,Animation=entry.Animation.Name,Duration=entry.Animation.Duration,Components=clone!.GetComponentsInChildren<MonoBehaviour>(true).Select(c=>c.GetType().Name).Distinct().ToArray()});
#endif
        // A track that never reports completion, or an Animator that never reaches the end, used to
        // wait forever: the host stayed on a frozen frame with the pause menu disabled. The wait is
        // bounded, and running out of it is reported as incomplete rather than as a finish.
        var deadline=Time.realtimeSinceStartup+30f;
        while(token==generation && session==NetworkSession.Instance && epoch==session.Epoch && Time.realtimeSinceStartup<deadline)
        {
            var running=AnimatorsRunning(animators,out var animatorFailure);
            // An Animator whose state cannot be read leaves the end of the step unprovable. That is a
            // failure of this exit, not a reason to treat the step as finished or to keep waiting.
            if(animatorFailure!=null) {Incomplete(session,epoch,phase,"animator inspection",animatorFailure);yield break;}
            if(completed && !running) break;
            yield return null;
        }
        if(token!=generation || session!=NetworkSession.Instance || epoch!=session.Epoch) yield break;
        var stillRunning=AnimatorsRunning(animators,out var finalFailure);
        if(finalFailure!=null) {Incomplete(session,epoch,phase,"animator inspection",finalFailure);yield break;}
        if(!completed || stillRunning)
        {
            Incomplete(session,epoch,phase,"timed out after 30s (spineComplete="+completed+" animatorRunning="+stillRunning+")",null);
            yield break;
        }
        if(phase!=RoundDisplay.Win) ClearVisual();
        if(phase==RoundDisplay.Defeat)
        {
            if(CoopSession.Hero is {Suspended:true})
            {
                try {ShowDefeatWait(ui,session.Host);}
                catch(Exception exception) {Incomplete(session,epoch,phase,"retry wait",exception);yield break;}
            }
            else ui.DefeatMask.gameObject.SetActive(false);
            // Unity destroys the final frame at end of frame. Acknowledge only after that.
            yield return null;
            if(token!=generation || session!=NetworkSession.Instance || epoch!=session.Epoch) yield break;
        }
        if(phase!=RoundDisplay.Intro) Release(session,epoch,id);
        Plugin.Log.LogInfo("ROUND PRESENTATION completed r"+epoch+" "+phase);
    }

    private static void ClearVisual()
    {
        if(visual!=null)
        {
            visual.SetActive(false);
            Object.Destroy(visual);
        }
        visual=null;
    }

    private static void ShowDefeatWait(UIMgr ui, bool host)
    {
        // The animation is temporary. Keep the result visible even if the host takes a long time to decide.
        ui.DefeatMask.color=new Color(0,0,0,.75f);
        visual=new GameObject("THOIFNet-DefeatWait",typeof(RectTransform),typeof(Text));
        var rect=(RectTransform)visual.transform;
        rect.SetParent(ui.transform,false);
        rect.SetSiblingIndex(Mathf.Max(ui.DefeatMask.transform.GetSiblingIndex(),ui.SceneMask.transform.GetSiblingIndex())+1);
        rect.sizeDelta=new Vector2(1500,240);
        var label=visual.GetComponent<Text>();
        label.font=DynamicPanel.Instance.NpcTip.font;
        label.fontSize=44;
        label.alignment=TextAnchor.MiddleCenter;
        label.raycastTarget=false;
        label.color=Color.white;
        string hint=CoopText.Get(host ? "boss.waitForPeer" : "boss.waitForHost");
        label.text=$"<size=64>{CoopSession.Result}</size>\n{hint}";
    }
    // Querying an Animator outside its playable window throws. Swallowing that and answering "not
    // running" would let a broken check masquerade as a finished animation, so the failure is
    // returned to the caller, which exits through the same incomplete path as any other failure.
    private static bool AnimatorsRunning(Animator[] animators,out Exception? failure)
    {
        failure=null;
        foreach(var animator in animators)
        {
            if(animator==null) continue;
            try
            {
                if(animator.enabled && animator.gameObject.activeInHierarchy && animator.GetCurrentAnimatorStateInfo(0).normalizedTime<1) return true;
            }
            catch(Exception exception) {failure=exception;return false;}
        }
        return false;
    }
}
