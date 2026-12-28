using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Rabi;
using Spine.Unity;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class HeroTrade
{
    // The ordered, personal trade receipt carries just the accepted effect.
    // No reward, dialogue or save callbacks run on the receiving peer.
    private sealed class StationCue
    {
        public int Id;
        public string Name="", Pointer="";
        public bool Heal;
        public float Hold, X, Y, Z;

        public StationCue() { }
        internal StationCue(InteractableObject npc,string name)
        {
            Id=NpcId(npc);Name=name;
            var pos=npc.transform.position;
            X=pos.x;Y=pos.y;Z=pos.z;
        }
    }

    private readonly StationCue?[] cues=new StationCue?[2];
    private readonly float[] wheelEnds=new float[2];
    private StationCue? currentCue;
    private float cueStarted,holdUntil;
    private bool soundPlayed,effectPlayed;
    private int[]? waitingPrize;

    private void ResetStation()
    {
        cues[0]=cues[1]=currentCue=null;
        wheelEnds[0]=wheelEnds[1]=0;
        waitingPrize=null;
        holdUntil=0;
        hostStation=guestStationOwner=null;guestIdle=null;
    }

    internal bool CaptureGuestHeal()
    {
        if(cues[1] is not {Id:3010 or 4000} meal) return false;
        meal.Heal=true;
        return true;
    }

    private void PresentCue(StationCue cue)
    {
        currentCue=cue;
        cueStarted=Time.time;
        holdUntil=cueStarted+Mathf.Clamp(cue.Hold,0f,8f);
        soundPlayed=effectPlayed=false;
        TickEffect(cue);
    }

    private void TickStation()
    {
        if(currentCue is { } cue && (!soundPlayed || !effectPlayed)) TickEffect(cue);
        if(Time.time<holdUntil) return;
        if(effectPlayed || Time.time>holdUntil+.3f) currentCue=null;
        if (waitingPrize==null) return;
        var prize=waitingPrize;
        waitingPrize=null;
        Rendering=true;
        try { ShowTradePrize(prize); }
        finally { Rendering=false; }
    }

    private void TickEffect(StationCue cue)
    {
        var s=HoreModeSettings.Instance;
        var elapsed=Time.time-cueStarted;
        bool failed=cue.Name=="缺钱";
        float soundDelay=cue.Id switch {4020 when !failed=>.3f,>=3040 and <=3042=>2f,>=3100 and <=3102=>.4f,_=>0};
        if(!soundPlayed && elapsed>=soundDelay)
        {
            soundPlayed=true;
            string? clip=cue.Id switch
            {
                3010 when cue.Name=="餐盘起飞"=>s.餐车音效,
                >=3020 and <=3032 when cue.Name.StartsWith("包裹爆炸",StringComparison.Ordinal)=>s.包裹音效,
                >=3040 and <=3042=>cue.Name switch {"红色_灯"=>s.二等奖音效,"彩色_灯"=>s.大奖音效,_=>null},
                >=3060 and <=3062=>cue.Name=="开门"?s.通道打开音效:s.通道关闭音效,
                >=3070 and <=3072=>s.燃烧音效,
                >=3080 and <=3082=>cue.Name switch
                {
                    "开屏"=>s.开屏音效,"答错"=>s.答错音效,"答对"=>s.答对音效,"全对"=>s.全对音效,_=>s.关屏音效
                },
                >=3100 and <=3102=>s.压制冰块音效,
                4000=>s.医疗箱_打开音效,
                4010=>failed?s.上锁箱_打不开音效:s.上锁箱_打开音效,
                4020=>failed?s.紫币箱_打不开音效:s.紫币箱_打开音效,
                4030=>failed?s.抽奖箱_打不开音效:cue.Name=="未中奖"?s.抽奖箱_未中奖音效:s.抽奖箱_中奖音效,
                _=>null
            };
            if(!string.IsNullOrEmpty(clip)) AudioMgr.PlaySoundGP(s.GetAudioClip(clip));
            if(cue.Heal && !Room.Host) AudioMgr.PlaySound(EnumBind.GetSnowflake);
            if(cue.Id is >=3110 and <=3112) AudioMgr.PlaySound(s.GetAudioClip(契约界面.Instance.领取契约音效));
        }
        if(effectPlayed) return;
        float delay=cue.Id switch { >=3040 and <=3042=>2f,>=3100 and <=3102=>.4f,4010=>1f,4020=>.7f,4030=>3f,_=>0 };
        if(elapsed<delay) return;
        effectPlayed=true;
        if(failed || cue.Name=="未中奖") return;
        void Spawn(GameObject prefab,Vector3 offset)
        {
            if(!prefab) return;
            var parent=Room.World.StationParent(cue.Id);
            if(!parent) {effectPlayed=elapsed>=delay+.3f;return;}
            var at=new Vector3(cue.X,cue.Y,cue.Z);
            s.ShowEffect(prefab,parent!,parent!.InverseTransformPoint(at)+offset);
        }
        switch(cue.Id)
        {
            case 3010 when cue.Name=="餐盘起飞": Spawn(s.餐车特效,s.餐车特效偏移);break;
            case >=3020 and <=3032 when cue.Name.StartsWith("包裹爆炸",StringComparison.Ordinal):
                Spawn(s.包裹特效,s.包裹特效偏移);break;
            case >=3040 and <=3042 when cue.Name is "红色_灯" or "彩色_灯":
                Spawn(s.大奖特效,cue.Name=="红色_灯"?s.二等奖特效偏移:s.大奖特效偏移);break;
            case >=3100 and <=3102: Spawn(s.压制特效,s.压制特效偏移);break;
            case 4000: Spawn(s.医疗箱特效,s.医疗箱特效偏移);break;
            case 4010: Spawn(s.上锁箱特效,s.上锁箱特效偏移);break;
            case 4020: Spawn(s.紫币箱特效,s.紫币箱特效偏移);break;
            case 4030: Spawn(s.抽奖箱特效,s.抽奖箱特效偏移);break;
        }
    }

    internal void SpinWheel(string lamp,string pointer)
    {
        // The reward is delivered by the caller even when the old station
        // can no longer play its animation.
        if (ActorContexts.Current is not { } actor) return;
        int i=actor.Id-1;
        var npc=services[i]!;
        if(!npc || !npc.TryGetComponent<HeroModeEvent4>(out var wheel)) return;
        var rig=wheel.Anim;
        if(!rig || !rig.skeletonDataAsset || rig.Skeleton==null || rig.AnimationState==null) return;
        var data=rig.Skeleton.Data;
        var end=data.FindAnimation(pointer);
        if(end==null || data.FindAnimation(lamp)==null || data.FindAnimation("旋转_灯")==null ||
            data.FindAnimation("旋转_转盘")==null || data.FindAnimation("待机_灯")==null) return;
        var cue=cues[i]=new StationCue(npc,lamp) {Pointer=pointer,Hold=2f+end.Duration};
        if(i!=0) return;
        hostStation=npc;
        hostClipEnd=Time.time+cue.Hold;
        var state=rig.AnimationState;
        state.SetAnimation(0,"旋转_灯",true);
        state.SetAnimation(1,"旋转_转盘",true);
        state.AddAnimation(0,lamp,true,2f);
        state.AddAnimation(1,pointer,false,2f);
        state.AddAnimation(0,"待机_灯",true,end.Duration);
    }

    // Snapshots describe track 0. The wheel also uses track 1 for the pointer.
    internal string? GuestWheel(int id,SkeletonAnimation rig,SkeletonAnimationIndex animations,ref RenderPose pose)
    {
        if(currentCue is not { } cue || cue.Id!=id || cue.Pointer.Length==0) return null;
        float elapsed=Time.time-cueStarted;
        bool spinning=elapsed<2f;
        if(!animations.TryGetValue(spinning?"旋转_灯":cue.Name,out var lamp)) return null;
        string pointer=spinning?"旋转_转盘":cue.Pointer;
        if(!rig || !rig.skeletonDataAsset || rig.Skeleton?.Data.FindAnimation(pointer)==null) return null;
        pose.AnimationId=lamp;
        pose.AnimationTime=spinning?elapsed:elapsed-2f;
        pose.Loop=true;
        return pointer;
    }
}

// Only replace the two native chime call sites. AddHp still decides whether
// the player actually healed, earned coins instead, or could not be healed.
[HarmonyPatch]
internal static class PersonalMealChime
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(HeroModeEvent1),nameof(HeroModeEvent1.AddHp));
        yield return AccessTools.Method(typeof(HeroModeEvent11),nameof(HeroModeEvent11.AddHp));
    }

    private static AudioSource? Play(EnumAudioClip clip,AudioMgr.AudioType type,bool recycle,bool gp)
    {
        if (clip==EnumBind.GetSnowflake && CoopSession.Host && ActorContexts.Current?.Id==2 &&
            CoopSession.HeroInFlow is { Level:-1 } run && run.Trade.CaptureGuestHeal()) return null;
        return AudioMgr.PlaySound(clip,type,recycle,gp);
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)=>
        Transpilers.MethodReplacer(code,AccessTools.Method(typeof(AudioMgr),nameof(AudioMgr.PlaySound)),
            AccessTools.Method(typeof(PersonalMealChime),nameof(Play)));
}

// Spin schedules the prize effects separately from the actual award callback.
// During a personal spin they run from the receipt when the wheel slows down.
[HarmonyPatch(typeof(SpinPanel),nameof(SpinPanel.Spin))]
internal static class PersonalWheelEffects
{
    private static int Schedule(PETimer timer,Action<int> callback,double delay,TimeUnit unit,int count)=>
        HeroTrade.DrawingWheel && delay==0 ? 0 : timer.AddTimeTask(callback,delay,unit,count);

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)=>
        Transpilers.MethodReplacer(code,AccessTools.Method(typeof(PETimer),nameof(PETimer.AddTimeTask)),
            AccessTools.Method(typeof(PersonalWheelEffects),nameof(Schedule)));
}
