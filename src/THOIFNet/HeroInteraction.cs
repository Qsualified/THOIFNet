using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Rabi;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

// Only the host moves the real actors. Each peer draws its own dialogue and
// camera after the ordinary world snapshot, without starting a story queue.
internal sealed partial class HeroTrade
{
    private static readonly AccessTools.FieldRef<InteractableObject,List<RowCfgPatrol>> patrols =
        AccessTools.FieldRefAccess<InteractableObject,List<RowCfgPatrol>>("m_PatrolCfgs");
    private static readonly AccessTools.FieldRef<InteractableObject,bool> exitingPatrol =
        AccessTools.FieldRefAccess<InteractableObject,bool>("m_ExitPatroling");
    private static readonly Func<InteractableObject,string,bool,bool,IEnumerator> exitAnimation =
        AccessTools.MethodDelegate<Func<InteractableObject,string,bool,bool,IEnumerator>>(
            AccessTools.Method(typeof(InteractableObject),"ExitAnim"));
    private static readonly Action<PlayerJump> consumeJump =
        AccessTools.MethodDelegate<Action<PlayerJump>>(AccessTools.Method(typeof(PlayerJump),"ConsumeInteractionJumpInput"));
    private readonly System.Random greetings = new();
    private readonly Opening?[] openings = new Opening?[2];
    private readonly InteractableObject?[] customers = new InteractableObject?[2];

    private sealed class InteractionView
    {
        public int Greeting;
        public float SpeakerX, SpeakerY, FocusX, FocusY, Size, Delay;
    }

    private sealed class Opening
    {
        internal readonly InteractableObject Npc;
        internal readonly int Id;
        internal readonly Transform Parent;
        internal float Start=Time.time, From, To, Walk;
        internal bool Facing, StartedAction, Advance;
        internal InteractionView? View;
        internal bool CanAdvance => View is { Greeting:>0 } && Time.time-Start>=View.Delay+.2f;
        internal Opening(InteractableObject npc)
        {
            Npc=npc;
            Parent=npc.transform.Find("Parent");
            Id=NpcId(npc);
        }
    }

    internal static bool CanApproach(CoopActor actor) => Player.CurrentState?.State==State.Normal &&
        !Player.IsPerformancing && !Player.InTheInteraction && !actor.Player.IsMovementControlled && actor.Player.StaticTime<=0;

    private void BeginOpening(int i,InteractableObject npc)
    {
        // Keep this player busy even when no panel is open yet. The entry
        // reservation also prevents the lift and inventory from racing a meal.
        pages[i]=TradePage.Service;
        var opening=openings[i]=new Opening(npc);
        customers[i]=npc;
        Player.Instance.CanOpenPauseTime=.1f;
        if(Player.Instance.PlayerJump!=null) consumeJump(Player.Instance.PlayerJump);
        Player.InTheInteraction=true;
        Player.StateDic[State.Static].OnEnter();
        if(Player.IsGround) Approach(i,opening);
    }

    private void Approach(int i,Opening opening)
    {
        var npc=opening.Npc;
        var pos=npc.transform.position;
        var settings=SettingMgr.Instance;
        var routes=patrols(npc);
        var patrol=routes is {Count:>0}?routes[0]:null;
        var offsets=patrol?.dialoguePosOffset;
        opening.Start=Time.time;
        opening.From=Player.Instance.transform.position.x;
        float offset=offsets is {Count:>0}?offsets[offsets.Count>1 && pos.x<=opening.From?1:0]:999f;
        if(offset!=999f)
        {
            // A single-player counter only defines one standing spot per side.
            // Reserve the first customer's destination even while still walking.
            var partner=ActorContexts.Actors[1-i].Player.transform.position;
            var reserved=openings[1-i];
            float occupied=reserved?.View!=null?reserved.To:partner.x;
            float reach=npc.InteractableRangeRadius;
            const float spacing=1.2f;
            if(!Merchant(opening.Id)) offset=Mathf.Clamp(offset,-reach,reach);
            if(Mathf.Abs(partner.y-Player.Instance.transform.position.y)<1f &&
                Mathf.Abs(pos.x+offset-occupied)<.95f)
            {
                float toward=occupied-pos.x+Mathf.Sign(pos.x-occupied)*spacing;
                float away=occupied-pos.x-Mathf.Sign(pos.x-occupied)*spacing;
                if(Mathf.Abs(toward)>=.6f && Mathf.Abs(toward)<=reach) offset=toward;
                else if(Mathf.Abs(away)<=reach) offset=away;
            }
        }
        opening.To=offset==999f?opening.From:pos.x+offset;
        float dx=opening.To-opening.From;
        if (Mathf.Abs(dx)>.01f)
        {
            opening.Walk=Mathf.Abs(dx)/Mathf.Max(.1f,settings.BubbleDialogueMoveSpeed);
            FacePlayer(dx>0);
            Player.Spine.SetAnimForce(Player.Spine.普通移动);
        }
        var view=opening.View=new InteractionView {Delay=Mathf.Max(.5f,opening.Walk)};
        var shot=pos.x>opening.To?patrol?.c_L:patrol?.c_R;
        if(shot is {Count:>=3})
        {
            view.Size=shot[0];view.FocusX=shot[1];view.FocusY=shot[2];
        }
        else if(offset!=999f)
        {
            var fields=settings.BubbleDialogueCameraSizeEventStr?.Split('，');
            if(fields is {Length:>1}) float.TryParse(fields[1],NumberStyles.Float,CultureInfo.InvariantCulture,out view.Size);
            view.FocusX=(opening.To+pos.x)*.5f;
            view.FocusY=CameraFollow.Instance.transform.position.y>20f?settings.BubbleDialogueCameraY1:settings.BubbleDialogueCameraY;
        }

        // GetLogicParams would pop one-time story and reward patches. Reuse
        // the native shop's personal set of lines without consuming them.
        if(opening.Id==3000)
            view.Greeting=Player.Data.Out.Count==0?greetings.Next(99990206,99990208):
                greetings.Next(4) switch {0=>99990201,1=>99990203,2=>99990204,_=>99990205};
        else if(opening.Id is >=3060 and <=3062) view.Greeting=1477551;
        if(view.Greeting==0) return;
        var row=BaseSingleTon<ConfigManager>.Instance.cfgDialogueBubble[view.Greeting];
        var anchor=opening.Id==3000?pos:Player.Instance.transform.position;
        if(DataMgr.TargetIdDic.TryGetValue(row.speakerName,out var target) &&
            TargetBuffer.TargetTransStack.TryGetValue(target,out var stack) && stack.Count>0 && stack.Peek())
            anchor=stack.Peek().position;
        // The global Cirno anchor belongs to P1. A recycler line is spoken by
        // the customer at the destination, even when P1 is on the other floor.
        view.SpeakerX=opening.Id==3000?anchor.x:opening.To;
        view.SpeakerY=opening.Id==3000?anchor.y:Player.Instance.transform.position.y+1.6f;
    }

    private static void FacePlayer(bool right)
    {
        var transform=Player.Instance.transform;
        var angles=transform.eulerAngles;
        angles.y=right?180:0;
        transform.eulerAngles=angles;
    }

    private static void MoveToStation(Opening opening,float elapsed)
    {
        if(opening.Facing) return;
        if(opening.Walk>0)
        {
            var player=Player.Instance.transform;
            var pos=player.position;
            pos.x=Mathf.Lerp(opening.From,opening.To,elapsed/opening.Walk);
            player.position=pos;
            Player.Rigidbody2D.position=pos;
            if(elapsed<opening.Walk) return;
        }
        FacePlayer(opening.To<=opening.Npc.transform.position.x);
        Player.Spine.SetAnimForce(Player.Spine.普通呼吸);
        opening.Facing=true;
    }

    private void StartStation(int i,Opening opening)
    {
        var npc=opening.Npc;
        opening.StartedAction=true;
        if(npc.InteractionAnimNames is {Count:>0} && npc.NPCSpine && !exitingPatrol(npc) &&
            (customers[1-i]!=npc || openings[1-i] is {StartedAction:false}))
        {
            if(BaseSingleTon<ConfigManager>.Instance.cfgInteractableObject[opening.Id].needTurnBack==1)
            {
                float facing=opening.To>npc.transform.position.x?180f:0f;
                if(Mathf.Abs(Mathf.DeltaAngle(npc.transform.eulerAngles.y,facing))>1f)
                {
                    if(npc.TryGetComponent<Animator>(out var animator)) animator.Play("NPC转身");
                    npc.transform.eulerAngles=new Vector3(0,facing,0);
                }
            }
            var action=npc.InteractionAnimNames[0];
            if(npc.m_CurAnimCfg!=action) npc.StartCoroutine(exitAnimation(npc,action,true,true));
        }
        if(opening.Id==3010)
            PlayServiceAnimation(i,npc.GetComponent<HeroModeEvent1>().Anim,"餐盘震动");
        else if(opening.Id is >=3020 and <=3022)
            PlayServiceAnimation(i,npc.GetComponent<HeroModeEvent2>().Anim,"包裹震动_问号");
        else if(opening.Id is >=3030 and <=3032)
            PlayServiceAnimation(i,npc.GetComponent<HeroModeEvent3>().Anim,"包裹震动_硬币");
        else if(opening.Id is >=3060 and <=3062)
        {
            PlayServiceAnimation(i,npc.GetComponent<HeroModeEvent6>().Anim,"开门待机","开门");
            Changed(i+1);
        }
    }

    private void TickOpening(int i,Opening opening)
    {
        var actor=ActorContexts.Actors[i];
        var npc=opening.Npc;
        if (!actor.Initialized || !ActorContexts.Actors[1].Ready || actor.Dead) return;
        var op=TradeOp.Close;
        if(npc && npc.isActiveAndEnabled && opening.Parent && opening.Parent.gameObject.activeInHierarchy)
        {
            using(actor.Enter())
            {
                if(opening.View==null)
                {
                    if(Player.IsGround)
                    {
                        Approach(i,opening);
                        Changed(i+1);
                        return;
                    }
                    if(Time.time-opening.Start<2f) return;
                }
                else
                {
                    float elapsed=Time.time-opening.Start;
                    MoveToStation(opening,elapsed);
                    float active=elapsed-opening.View.Delay;
                    if(active<0) return;
                    if(!opening.StartedAction) StartStation(i,opening);
                    if(opening.Id is 3010 or >=3020 and <=3032 && active<.5f) return;
                    if(opening.View.Greeting!=0 && !opening.Advance && active<2.4f) return;
                    if(npc.HaveLogicParams) op=TradeOp.Open;
                }
            }
        }
        ApplyTrade(i+1,revisions[i],op,opening.Id,null,opening);
    }

    internal void TickInteraction(NetworkSession room)
    {
        if(room.Host && ActorContexts.Actors.Count==2)
            for(int i=0;i<2;i++)
            {
                if(openings[i] is { } opening) TickOpening(i,opening);
                if(wheelEnds[i]>0 && Time.time>=wheelEnds[i])
                    Act(i+1,revisions[i],TradeOp.Close,0);
            }
        TickStation();
    }

    private void ReleaseInteraction(int i)
    {
        Player.InTheInteraction=false;
        customers[i]=null;
    }

    private InteractionView? localOpening, focus;
    private float focusStart, returnAt, greetingStarted, greetingEnded;
    private bool greetingOnRight;
    private GameObject? greeting;
    private RectTransform? greetingBox;
    private TransMeshPro? greetingText;
    private Camera? zoomedCamera;
    private Vector3 cameraPosition;
    private float cameraSize;
    internal bool AdvanceGreeting()
    {
        if(!greeting || Plugin.Instance.Paused) return false;
        if(!pending && Time.time>=greetingStarted+.25f) Request(TradeOp.Use);
        return true;
    }

    private void PresentInteraction(TradePage page,InteractionView? view)
    {
        if (view!=null)
        {
            if (localOpening!=null) return;
            localOpening=focus=view;
            focusStart=Time.time;
            returnAt=float.PositiveInfinity;
            return;
        }
        if(localOpening!=null) greetingEnded=Time.time;
        localOpening=null;
        if(greeting)
        {
            greeting!.SetActive(false);
            Object.Destroy(greeting);
            greeting=null;greetingBox=null;greetingText=null;
        }
        if(page==TradePage.None && float.IsPositiveInfinity(returnAt))
            returnAt=Mathf.Max(Time.time,holdUntil);
    }

    private void ShowGreeting(InteractionView view)
    {
        var row=BaseSingleTon<ConfigManager>.Instance.cfgDialogueBubble[view.Greeting];
        int lang=(int)BaseMonoSingleTon<GameManager>.Instance.LanguageId;
        string line=row.contents[lang];
        if(string.IsNullOrEmpty(line)) line=row.contents[0];
        var page=DialoguePanel.Instance;
        greetingOnRight=Camera.main.WorldToViewportPoint(new Vector3(view.SpeakerX,view.SpeakerY)).x>.5f;
        // Clone the original balloon outside DialoguePanel. Activating the panel
        // itself starts native input handling and blocks the other player's camp.
        greeting=Object.Instantiate(greetingOnRight?page.Right:page.Left,page.transform.parent,false);
        greeting.GetComponent<FollowWorldPos>().enabled=false;
        greeting.SetActive(true);
        greetingBox=FillBubble(greeting,row,lang,line);
        greetingText=greetingBox.Find("Text").GetComponent<TransMeshPro>();
        greetingStarted=Time.time;
    }

    private void PositionGreeting(Camera camera,InteractionView view)
    {
        var bubble=(RectTransform)greeting!.transform;
        var at=camera.WorldToViewportPoint(new Vector3(view.SpeakerX,view.SpeakerY));
        float age=Time.time-greetingStarted;
        var manager=DialogueMgr.Instance;
        var size=manager.FrameSize+(camera.orthographicSize-6f)*manager.RateScale;
        size=Vector2.Min(manager.Max,Vector2.Max(manager.Min,size));
        bool right=greetingOnRight;
        var box=greetingBox!;
        float height=1920f*Screen.height/Screen.width;
        float width=box.sizeDelta.x*size.x;
        var x=right?Mathf.Max(at.x*1920f,width+32f):Mathf.Min(at.x*1920f,1920f-width-32f);
        bubble.anchoredPosition=new Vector2(Mathf.Clamp(x,32f,1888f),
            Mathf.Clamp(at.y*height,100f,Mathf.Max(100f,height-box.sizeDelta.y*size.y-30f)));
        float scale=Mathf.SmoothStep(0,1,age/.15f);
        box.localScale=new Vector3((right?-1:1)*size.x*scale,size.y*scale,1);
        greetingText!.maxVisibleCharacters=Mathf.CeilToInt(age*45f);
    }

    // Restore before the next network poll and native camera update. The
    // outgoing camera sample must never include a customer's private zoom.
    internal void RestoreInteractionCamera()
    {
        if (!zoomedCamera) return;
        zoomedCamera!.transform.position=cameraPosition;
        zoomedCamera.orthographicSize=cameraSize;
        zoomedCamera=null;
    }

    internal void PresentInteractionCamera()
    {
        if (focus==null) return;
        float elapsed=Time.time-focusStart;
        float back=Time.time-returnAt;
        if(back>=.35f || Run.Level!=-1 || Run.Camp.Phase!=CampPhase.Free || Run.Leaving)
        {
            focus=null;
            return;
        }
        var camera=Camera.main;
        if (!camera) return;
        if (focus.Size>0)
        {
            zoomedCamera=camera;
            cameraPosition=camera!.transform.position;
            cameraSize=camera.orthographicSize;
            float fade=1-Mathf.SmoothStep(0,1,back/.35f);
            var destination=new Vector3(focus.FocusX,focus.FocusY,cameraPosition.z);
            if(localOpening==null && focus.Greeting is >=99990201 and <=99990205)
                destination=Vector3.Lerp(destination,new Vector3(-1.77f,2.6f,cameraPosition.z),
                    Mathf.SmoothStep(0,1,(Time.time-greetingEnded)/.4f));
            float duration=Mathf.Max(.01f,SettingMgr.Instance.BubbleDialogueCameraMoveTime);
            camera.transform.position=Vector3.Lerp(cameraPosition,destination,fade*Mathf.SmoothStep(0,1,elapsed/duration));
            camera.orthographicSize=Mathf.Lerp(cameraSize,focus.Size,fade*Mathf.SmoothStep(0,1,elapsed/.25f));
        }
        if(localOpening is {Greeting:>0} view && elapsed>=view.Delay && !greeting) ShowGreeting(view);
        if(greeting && localOpening!=null) PositionGreeting(camera!,localOpening);
    }

    private void ResetInteraction()
    {
        RestoreInteractionCamera();
        PresentInteraction(TradePage.None,null);
        focus=null;
        ResetStation();
        for(int i=0;i<2;i++)
        {
            openings[i]=null;
            if(customers[i] is not null && i<ActorContexts.Actors.Count && ActorContexts.Actors[i].Player)
                using(ActorContexts.Actors[i].Enter()) ReleaseInteraction(i);
            customers[i]=null;
        }
    }
}
