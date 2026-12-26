using System;
using System.Collections.Generic;
using System.Diagnostics;
#if THOIFNET_TEST
using System.Collections;
#endif
using UnityEngine;

namespace THOIFNet;

// Presentation only: this never creates a Player, collider, damage or skill-cost simulation.
internal sealed class ClientPrediction
{
    private readonly NetworkSession session;
    private readonly List<(uint Sequence,float Time,int Direction)> movementInputs=new();
    private readonly (uint Sequence,float Time)[] sentInputs=new (uint,float)[64];
    private readonly float[] feedback=new float[256];
    private int feedbackIndex,feedbackCount;
    private readonly RaycastHit2D[] hits=new RaycastHit2D[8];
    private ContactFilter2D walls;
    private Vector2 boxSize,checkOffset;
    private float bodyHalfWidth,bodyOffsetX;
    private float dashMultiplier=1;
    private float predictedX,correction,sprintSpeed,shortTime,longTime,sprintCost,cooldown,energy;
    private float dashStart=float.NegativeInfinity;
    private float schedulingDelay;
    private Movement movement;
    private float? authorityBatchTime;
    private (float Time,float X)? authorityReplay;
    private int authorityReplays,reusedAuthorityReplays;
    private Vector3 lastPosition;
    internal struct Movement
    {
        internal float Stamp,AppliedAt,X,Speed,BodySpeed,MaxSpeed,Acceleration,TurnBrake,ReleaseBrake,Damping,Step,WallStep;
        internal uint Ack;
        internal int Direction;
        internal bool Walking;
    }
    private bool ground,dashEligible;
    private bool configured,ready,canMove,held,longDash,feedbackPending,backwards;
    private int facing=1,dashDirection,localDirection;
    private float localDirectionTime;
    private bool aimLocked,hasLocalIntent;
    private int LastSentDirection=>movementInputs.Count==0?movement.Direction:movementInputs[movementInputs.Count-1].Direction;
    internal bool Moving {get;private set;}
    private float? directionChanged;
#if THOIFNET_TEST
    private readonly Performance.LatencySamples directionToSend=new(),directionToAck=new();
    private readonly Queue<(uint Sequence,long Start)> directionAcks=new();
    private int exactDirectionAcks;
    private readonly Performance.LatencySamples starts=new(),reversals=new(),releases=new();
    private (long At,Performance.LatencySamples Wait)? pendingDirection;
    private int heldDirectionPackets;
    private int supersededDirections;
#endif
    private float previousX;

    internal void Presented(float x)
    {
        if(directionChanged is float start && (x-previousX)*localDirection>0)
        {
            Performance.DirectionFeedbackMs=(Time.realtimeSinceStartup-start)*1000;
            directionChanged=null;
        }
        previousX=x;
    }

    internal int LocalFacing=>Ready && movement.Walking && !aimLocked && !Dashing &&
        Time.timeScale>0 && !CoopSession.Finished && !CoopSession.Starting && !RoundPresentation.Blocked &&
        !Plugin.Instance.Paused && !Plugin.Instance.GuestPausePreview && !CoopSession.HeroBlocksInput(2)
        ? localDirection : 0;
    private uint dashEdge;
    private long pressedTick;
#if THOIFNET_TEST
    private static readonly WaitForEndOfFrame frameEnd=new WaitForEndOfFrame();
#endif
    private string normalDash="",backDash="",backWalk="",backJump="",backFloat="",backLand="";
    internal object Diagnostics=>new {ready,canMove,ground,dashEligible,cooldown,energy,predictedX};
    internal bool Ready=>ready && canMove;
    internal bool CanSprint=>Ready && ground && dashEligible && cooldown<=0 && energy>=sprintCost && !Dashing;
    internal int PredictedSprints,RenderedSprints,RejectedSprints,Corrections;
    internal float MaxCorrection;
    internal float FeedbackP95Ms=>FeedbackPercentile(feedback.AsSpan(0,feedbackCount).ToArray());
    internal object Report=>new PredictionReport(this);

    private static float FeedbackPercentile(float[] samples)
    {
        if(samples.Length==0) return -1;
        Array.Sort(samples);
        return samples[(int)((samples.Length-1)*.95)];
    }

    private sealed class PredictionReport
    {
        private readonly float[] feedback;
        public int PredictedSprints {get;}
        public int RenderedSprints {get;}
        public int RejectedSprints {get;}
        public int Corrections {get;}
        public float MaxCorrection {get;}
        public int AuthorityReplays {get;}
        public int ReusedAuthorityReplays {get;}
#if THOIFNET_TEST
        public object DirectionToSendMs {get;}
        public object DirectionToAckMs {get;}
        public object DirectionChanges {get;}
        public int ExactDirectionAcks {get;}
        public int SupersededDirections {get;}
#endif
        public float FeedbackP95Ms=>FeedbackPercentile(feedback);
        public string FeedbackScope=>"Local predicted sprint input to rendered feedback; authority is recorded in Network.InputResults.";

        internal PredictionReport(ClientPrediction prediction)
        {
            PredictedSprints=prediction.PredictedSprints;
            RenderedSprints=prediction.RenderedSprints;
            RejectedSprints=prediction.RejectedSprints;
            Corrections=prediction.Corrections;
            MaxCorrection=prediction.MaxCorrection;
            AuthorityReplays=prediction.authorityReplays;
            ReusedAuthorityReplays=prediction.reusedAuthorityReplays;
#if THOIFNET_TEST
            DirectionToSendMs=prediction.directionToSend.Report;
            DirectionToAckMs=prediction.directionToAck.Report;
            DirectionChanges=new {
                StartMs=prediction.starts.Report,ReverseMs=prediction.reversals.Report,ReleaseMs=prediction.releases.Report,
                HeldPackets=prediction.heldDirectionPackets
            };
            ExactDirectionAcks=prediction.exactDirectionAcks;
            SupersededDirections=prediction.supersededDirections;
#endif
            feedback=prediction.feedback.AsSpan(0,prediction.feedbackCount).ToArray();
        }
    }
    internal bool IsDashClip(string name)=>name==normalDash || name==backDash;
    internal bool IsAimedMovement(string name)=>name==backWalk || name==backJump || name==backFloat || name==backLand;
    internal bool OwnAction(uint input)=>input!=0 && input==dashEdge;
    internal string DashAnimation=>backwards?backDash:normalDash;
    internal float DashElapsed=>Time.realtimeSinceStartup-dashStart;
    internal bool Dashing=>ready && canMove && Time.timeScale>0 && DashElapsed<(longDash?longTime:shortTime);
    internal float X=>predictedX+correction;
    internal ClientPrediction(NetworkSession session) {this.session=session;}
    internal void Configure(Player player)
    {
        var sprint=player.GetComponent<PlayerSprint>().SprintDataSetting;
        sprintSpeed=sprint.SprintSpeed;shortTime=sprint.ShortSprintTime;longTime=sprint.LongSprintTime;sprintCost=sprint.SprintCost;
        boxSize=player.m_CheckBoxSize;checkOffset=player.m_CheckPoint.position-player.transform.position;
        var collider=player.GetComponent<BoxCollider2D>();
        bodyHalfWidth=Mathf.Abs(player.transform.TransformVector(Vector3.right*collider.size.x*.5f).x);
        bodyOffsetX=player.transform.TransformVector(collider.offset).x;
        walls=new ContactFilter2D {useLayerMask=true,layerMask=player.m_LayerMask,useTriggers=false};
        var spine=player.GetComponentInChildren<PlayerSpine>();
        normalDash=spine.普通冲刺;backDash=spine.背身冲刺;
        backWalk=spine.背身移动;backJump=spine.背身移动跳跃;backFloat=spine.背身移动漂浮;backLand=spine.背身落地;
        configured=true;
    }
    internal void EndAuthorityBatch()
    {
        authorityBatchTime=null;
        authorityReplay=null;
    }

    internal void Authoritative(Vector3 position,bool dead,bool movable,int direction,float cd,float currentEnergy,float dashRate,
        bool onGround,bool eligible,Movement sampled,bool batching)
    {
        // A contiguous drain observes one physics scene and one input history.
        // Evaluate corrections at a single instant while applying every state in order.
        float localTime=batching?(authorityBatchTime??=Time.realtimeSinceStartup):Time.realtimeSinceStartup;
        var now=session.Timing.HostNow(localTime);
        var wasReady=Ready;
        var previous=lastPosition;
        float old=position.x;
        if(wasReady)
        {
            if(authorityReplay is { } cached && cached.Time==now)
            {
                old=cached.X;
                reusedAuthorityReplays++;
            }
            else
            {
                old=Replay(now);
                authorityReplays++;
            }
        }
        authorityReplay=null;
#if THOIFNET_TEST
        // A later sequence covers this sample but does not prove it was applied individually.
        while(directionAcks.Count!=0)
        {
            var pending=directionAcks.Peek();
            if(sampled.Ack!=pending.Sequence && !Protocol.Newer(sampled.Ack,pending.Sequence)) break;
            directionAcks.Dequeue();
            if(sampled.Ack==pending.Sequence) exactDirectionAcks++;
            directionToAck.Record(Stopwatch.GetTimestamp()-pending.Start);
        }
#endif
        var sent=sentInputs[sampled.Ack%sentInputs.Length];
        if(sampled.Ack!=0 && sampled.Ack!=movement.Ack && sampled.Ack==sent.Sequence)
        {
            float queueTime=Mathf.Clamp(sampled.AppliedAt-sent.Time-session.Ping*.0005f,0,.15f);
            schedulingDelay+=(queueTime-schedulingDelay)*.1f;
        }
        lastPosition=position;
        facing=direction;cooldown=cd;energy=currentEnergy;dashMultiplier=dashRate;
        movement=sampled;
        canMove=movable && !dead;ground=onGround;dashEligible=eligible;
        ready=configured;
        // A teleport can reach Transform before the next physics step. Replay
        // must not put P2 back at the offstage body position on the first input.
        float teleportDistance=Mathf.Max(3,sprintSpeed*dashRate*.2f);
        if(Mathf.Abs(movement.X-position.x)>teleportDistance) movement.X=position.x;
        if(!wasReady || !Ready || Vector3.Distance(position,previous)>teleportDistance)
        {
            movementInputs.Clear();
            correction=0;predictedX=position.x;dashStart=float.NegativeInfinity;
        }
        else
        {
            predictedX=Replay(now);
            authorityReplays++;
            if(batching) authorityReplay=(now,predictedX);
            var change=old-predictedX;
            correction+=change;
            if(Mathf.Abs(change)>.02f)
            {Corrections++;MaxCorrection=Mathf.Max(MaxCorrection,Mathf.Abs(change));Performance.Corrections++;Performance.Correction=Mathf.Max(Performance.Correction,Mathf.Abs(change));}
        }
        int expired=0;
        while(expired<movementInputs.Count && !Protocol.Newer(movementInputs[expired].Sequence,sampled.Ack)) expired++;
        if(expired>0)
        {
            var lastSentDirection=LastSentDirection;
            movementInputs.RemoveRange(0,expired);
            // Replay already skipped acknowledged inputs, but trimming the last entry
            // can change the direction used to decide whether local intent is pending.
            if(LastSentDirection!=lastSentDirection) authorityReplay=null;
        }
    }
    // The local start must not be gated on host-side state. dashEligible, cooldown and energy all
    // come from the PlayerState snapshot, so at the instant of the press they can describe a
    // moment when the host was still in its own sprint debounce or cooldown. Using them here dropped
    // the press silently - the edge still went to the host, which accepted it, so the dash appeared
    // a round trip later: the reported input delay on the guest. Only conditions the guest can
    // judge for itself are checked; a host rejection is rolled back by Acknowledge.
    internal void Sprint(bool down,uint edge,GameInput input)
    {
        held=down;
        if(!down || !Ready || !canMove || !ground || Dashing || Time.timeScale==0 || input.Up>.1f || input.Jump>.1f) return;
        var axis=Direction(input,facing);dashDirection=axis!=0?axis:facing;
        backwards=input.Shoot>.1f && (input.MouseWorld.x-predictedX)*dashDirection<0;
        dashStart=Time.realtimeSinceStartup;pressedTick=Stopwatch.GetTimestamp();dashEdge=edge;longDash=false;feedbackPending=true;PredictedSprints++;
    }
    internal void Resolve(ActionResult result)
    {
        if(result.Button!=32 || result.Edge!=dashEdge || result.Status==ActionStatus.Accepted && result.Mode==ActionMode.Sprint) return;
        dashStart=float.NegativeInfinity;feedbackPending=false;
        if(result.Status==ActionStatus.Rejected) RejectedSprints++;
    }
    internal bool CaptureIntent(GameInput input,float localTime)
    {
        aimLocked=input.Shoot>InputMgr.Shoot || input.Aim.sqrMagnitude>InputMgr.Shoot*InputMgr.Shoot;
        int direction=Direction(input,localDirection);
        Moving=direction!=0 || input.Jump>.1f || input.Up>.1f || Mathf.Abs(input.MoveStick.y)>InputMgr.Sensitivity2 ||
            Mathf.Abs(input.MoveDpad.y)>InputMgr.Sensitivity2 || input.Sprint>.1f;
        if(hasLocalIntent && direction==localDirection) return false;
#if THOIFNET_TEST
        if(hasLocalIntent || direction!=0)
        {
            if(pendingDirection.HasValue) supersededDirections++;
            pendingDirection=(Stopwatch.GetTimestamp(),direction==0?releases:localDirection==0?starts:reversals);
        }
#endif
        directionChanged=direction!=0 && Ready?localTime:null;
        hasLocalIntent=true;
        localDirection=direction;
        localDirectionTime=session.Timing.HostNow(localTime);
        return true;
    }

    internal void Sent(uint sequence,float localTime)
    {
#if THOIFNET_TEST
        if(pendingDirection is {} change)
        {
            var wait=Stopwatch.GetTimestamp()-change.At;
            directionToSend.Record(wait);
            change.Wait.Record(wait);
            directionAcks.Enqueue((sequence,change.At));
            pendingDirection=null;
        }
        else if(localDirection!=0) heldDirectionPackets++;
#endif
        sentInputs[sequence%sentInputs.Length]=(sequence,session.Timing.HostNow(localTime));
        if(localDirection!=LastSentDirection) movementInputs.Add((sequence,localDirectionTime,localDirection));
    }
    internal void Advance(float delta)
    {
        if(!ready) return;
        correction*=Mathf.Exp(-delta/.08f);
        if(!canMove || Time.timeScale==0 || CoopSession.Finished) return;
        if(held && DashElapsed>=shortTime && DashElapsed<shortTime+delta+.01f) longDash=true;
        predictedX=Replay(session.Timing.HostNow(Time.realtimeSinceStartup));
    }
    private float Replay(float now)
    {
        // The authoritative position is from the last completed physics step. Re-run only the
        // short window after it, with the host's rates and the local direction history.
        float horizon=Mathf.Clamp(now-movement.Stamp,0,.30f);
        float speed=movement.Speed,bodySpeed=movement.BodySpeed,displacement=0;
        int index=0,direction=movement.Direction;
        while(index<movementInputs.Count && !Protocol.Newer(movementInputs[index].Sequence,movement.Ack)) index++;
        var pendingIntent=hasLocalIntent && localDirection!=LastSentDirection;
        float elapsed=0;
        float dashStamp=session.Timing.HostNow(dashStart),dashDuration=longDash?longTime:shortTime;
        while(elapsed+movement.WallStep<=horizon)
        {
            elapsed+=movement.WallStep;
            float stamp=movement.Stamp+elapsed;
            // Estimate where a sent command will reach the host's next physical step.
            // Only scheduling time is used here. P2 still predicts across network transit.
            while(index<movementInputs.Count && movementInputs[index].Time+schedulingDelay<=stamp)
                direction=movementInputs[index++].Direction;
            if(index==movementInputs.Count && pendingIntent && localDirectionTime+schedulingDelay<=stamp)
                direction=localDirection;
            if(movement.Walking)
            {
                if(direction==0)
                {
                    float brake=movement.ReleaseBrake*movement.Step;
                    speed=Mathf.MoveTowards(speed,0,brake);
                    if(Mathf.Abs(speed)<=brake+.1f) speed=0;
                }
                else if(speed*direction<0) speed+=direction*movement.TurnBrake*movement.Step;
                else speed+=(Mathf.Abs(speed)<movement.MaxSpeed?direction:-direction)*movement.Acceleration*movement.Step;
                bodySpeed=speed/(1+movement.Damping*movement.Step);
            }
            float dashTime=stamp-dashStamp;
            if(dashTime>=0 && dashTime<dashDuration) bodySpeed=dashDirection*sprintSpeed*dashMultiplier;
            displacement+=bodySpeed*movement.Step;
        }
        displacement+=bodySpeed*((horizon-elapsed)/movement.WallStep)*movement.Step;
        if(displacement==0) return movement.X;
        var origin=new Vector2(movement.X,lastPosition.y)+checkOffset+Vector2.up*(boxSize.y*.5f+.03f);
        var count=Physics2D.BoxCast(origin,boxSize,0,new Vector2(Mathf.Sign(displacement),0),walls,hits,Mathf.Abs(displacement));
        for(var i=0;i<count;i++) if(Mathf.Abs(hits[i].normal.x)>.5f) displacement=Mathf.Sign(displacement)*Mathf.Min(Mathf.Abs(displacement),Mathf.Max(0,hits[i].distance-.01f));
        if (CoopSession.HeroInFlow?.CampEntered==true)
        {
            var bounds=HeroCamp.Walls;
            return Mathf.Clamp(movement.X+displacement,bounds.z+bodyHalfWidth-bodyOffsetX,bounds.w-bodyHalfWidth-bodyOffsetX);
        }
        return movement.X+displacement;
    }
    internal static int Direction(GameInput input,int previous)
    {
        float threshold=InputMgr.Sensitivity2;
        bool left=input.Left>threshold || input.MoveStick.x< -threshold || input.MoveDpad.x< -threshold;
        bool right=input.Right>threshold || input.MoveStick.x>threshold || input.MoveDpad.x>threshold;
        return left && right ? (previous==0?1:previous) : right?1:left?-1:0;
    }
    internal void MarkRendered(
#if THOIFNET_TEST
        Spine.Unity.SkeletonAnimation rig,float animationTime
#endif
        )
    {
        if(!feedbackPending || !Dashing) return;
        feedbackPending=false;
#if THOIFNET_TEST
        if(ResponseTest.Enabled) ResponseTest.VerifyPose(rig,DashAnimation,animationTime,dashEdge);
        Plugin.Instance.StartCoroutine(MeasureFeedback(pressedTick));
#else
        RecordFeedback(pressedTick);
#endif
    }
#if THOIFNET_TEST
    private IEnumerator MeasureFeedback(long start)
    {
        yield return frameEnd;
        RecordFeedback(start);
    }
#endif
    private void RecordFeedback(long start)
    {
        feedback[feedbackIndex]=(float)((Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency);
        feedbackIndex=(feedbackIndex+1)%feedback.Length;
        feedbackCount=Math.Min(feedbackCount+1,feedback.Length);
        RenderedSprints++;
    }
    internal void Clear()
    {
        EndAuthorityBatch();
        movementInputs.Clear();Array.Clear(sentInputs,0,sentInputs.Length);movement=default;schedulingDelay=0;
        Moving=false;directionChanged=null;
#if THOIFNET_TEST
        pendingDirection=null;
        directionAcks.Clear();
#endif
        localDirection=0;localDirectionTime=0;aimLocked=hasLocalIntent=false;
        ready=false;canMove=false;dashStart=float.NegativeInfinity;held=false;feedbackPending=false;correction=0;dashEdge=0;
    }
}
