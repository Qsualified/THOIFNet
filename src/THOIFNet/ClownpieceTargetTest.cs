#if THOIFNET_TEST
using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal static partial class ClownpiecePatternTest
{
    private static readonly bool LifeEnabled=Environment.GetEnvironmentVariable("THOIFNET_CLOWNPIECE_TARGET_LIFE")=="1";
    private static bool TargetLife=>TargetPilot && Normal0 && LifeEnabled;
    // GetTarget compares actor roots. Direct stack reads aim at the heart instead.
    private static Transform guestBody=null!;
    internal static Transform? LiveGuestTarget=>TargetLife && guestTarget!=null && guestTarget.activeSelf
        ?guestBody:null;
    private static TrackingTrial? trackingTrial;

    private sealed class TrackingTrial
    {
        private delegate Transform Track(Bullet bullet,BulletPropertyTrackingData data,ref bool enabled,Transform? previous);
        private static readonly Track track=AccessTools.MethodDelegate<Track>(
            AccessTools.Method(typeof(BulletPropertyTrackingComp),"TrackPlayer"));
        private readonly BulletPropertyTrackingData data=new() {Delay=0.1f,TrackLevel=5f};
        private readonly CoopActor actor=ActorContexts.Primary!;
        private readonly TargetTool heart;
        internal readonly Bullet Probe;
        private Transform? previous;
        private bool enabled,revived;
        private int side,crossings,downStep,reviveStep,soloSteps,turns,switches,afterRevive;
        private float maxError;

        internal TrackingTrial()
        {
            heart=actor.Root.GetComponentsInChildren<TargetTool>().Single(t=>t.TargetId==EnumTargetId.Player);
            // An inactive probe runs only the native steering method, without collisions or world replication.
            var root=new GameObject("THOIFNet-TrackingProbe");
            root.SetActive(false);
            root.transform.position=new Vector3(0,8,0);
            Probe=root.AddComponent<Bullet>();
        }

        internal void Sample(int step,Transform guest)
        {
            var player=actor.Player;
            if(step<180)
            {
                float x=-3f+2f*Mathf.Sin(step*0.05f);
                // Include an interval where P1 is directly below the boss before the solo window.
                if(step>=150 && Boss.Instance!=null) x=Boss.Instance.transform.position.x;
                HeroPlaytestTest.At(actor,new Vector3(x,0.17f,0));
                int next=Math.Sign(guest.position.x-heart.transform.position.x);
                if(next!=0 && side!=0 && next!=side) crossings++;
                if(next!=0) side=next;
            }
            if(step>=180 && downStep==0)
            {
                player.CurHP=0;
                CoopSession.Die(player);
                heart.enabled=false;
                downStep=step;
                Plugin.Log.LogInfo($"PILOT target down step={step} crossings={crossings} dead={actor.Dead}");
            }
            if(actor.Dead && (step-downStep)*Time.fixedDeltaTime>=CoopSession.ReviveDelay)
            {
                CoopSession.RestoreActor(actor);
                Player.CanShoot=Player.CanLevelShoot=false;
                heart.enabled=true;
                revived=true;
                reviveStep=step;
                Plugin.Log.LogInfo($"PILOT target revive step={step} hp={player.CurHP} top={TargetBuffer.TargetTransStack[EnumTargetId.Player].Peek().name}");
            }
            var stack=TargetBuffer.TargetTransStack[EnumTargetId.Player];
            if(actor.Dead)
            {
                if(stack.Count!=1 || stack.Peek()!=guest.parent || player.CurHP!=0 || CoopSession.Finished)
                    throw new InvalidOperationException("Invalid P2-only target stack");
                soloSteps++;
            }
            else if(revived)
            {
                if(stack.Count!=2 || stack.Peek()!=heart.transform || player.CurHP<=0)
                    throw new InvalidOperationException("Restored P1 missing from target stack");
                afterRevive++;
            }
            var tr=Probe.transform;
            var before=tr.up;
            var target=track(Probe,data,ref enabled,previous);
            if(!enabled) return;
            if(!target || actor.Dead && target!=guest)
                throw new InvalidOperationException("Tracker selected a downed or missing player");
            float expected=Vector2.SignedAngle(before,target.position-tr.position)*Mathf.Clamp01(Time.deltaTime*data.TrackLevel);
            float actual=Vector2.SignedAngle(before,tr.up);
            maxError=Mathf.Max(maxError,Mathf.Abs(Mathf.DeltaAngle(actual,expected)));
            if(Mathf.Abs(actual)>0.01f) turns++;
            if(previous!=null && target!=previous) switches++;
            previous=target;
            tr.position+=tr.up*(0.2f*Time.deltaTime);
        }

        internal void Report()
        {
            Plugin.Log.LogInfo($"PILOT target crossings={crossings} down={downStep} revive={reviveStep} solo={soloSteps} restored={afterRevive} turns={turns} switches={switches} maxError={maxError:F5}");
            if(crossings==0 || soloSteps==0 || afterRevive==0 || turns<2 || switches==0 || maxError>0.05f)
                throw new InvalidOperationException("Incomplete moving target trial");
        }
    }
}
#endif
