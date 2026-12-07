#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace THOIFNet;

internal static class FireStartupTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetCommandLineArgs().Contains("--thoifnet-fire-startup-test");
    private const int Shots=16,RetryPress=Shots+5,TotalPresses=RetryPress+1,BulletsPerShot=2;
    private static readonly HashSet<(uint Epoch,uint Edge)> rendered=new();
    private static readonly List<object> decisions=new(), bulletProof=new();
    private static readonly List<double> feedback=new();
    private static readonly Dictionary<(uint,uint),int> hostEdges=new();
    private static readonly AccessTools.FieldRef<PlayerShoot,float> cooldown=
        AccessTools.FieldRefAccess<PlayerShoot,float>("m_AttackCDTime");
    private static int presses,hostPresses,nativeBullets,cleanChecks;
    private static float next,release;
    private static bool auditingAssets,paused,needsRetry,postRetryReady;
    private static uint initialEpoch;
    private static float restoreAt,oldCooldown,energyBefore;
    private static float maxAnchorError;

    internal static GameInput Input(NetworkSession session)
    {
        var input=new GameInput {MouseAim=true,MouseWorld=session.World.BossPosition};
        if(!session.Prediction.Ready || session.World.ReceivedSnapshots<200 || !session.FireStartup.Eligible) return input;
        if(initialEpoch==0) initialEpoch=session.Epoch;
        if(presses==RetryPress && session.Epoch==initialEpoch) return input;
        float now=Time.realtimeSinceStartup;
        if(presses<TotalPresses && now>=next)
        {
            if(presses>=Shots)
            {
                if(session.World.FireStartupVisualActive) throw new InvalidOperationException("Previous fire aim or circle survived its cleanup");
                cleanChecks++;
            }
            presses++;
            release=now+.105f;
            next=now+.70f;
        }
        input.Shoot=now<release?1:0;
        return input;
    }

    internal static IEnumerator Host(NetworkSession session)
    {
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready ||
            Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
        var actor=ActorContexts.Actors[1];
        using(actor.Enter())
        {
            var player=actor.Player;
            if(!DefaultFireRules.Equipped(player)) throw new InvalidOperationException("Fire startup fixture did not equip the original default weapon");
            var emitters=player.PlayerShoot.LevelEmitterGroupDic[EnumAttackType.Default].Emitters[player.CurLevel];
            Plugin.Log.LogInfo("FIRE STARTUP native default emitters="+string.Join(",",emitters.ConvertAll(e=>e.GetType().Name+":"+e.name))+
                " sound="+EnumBind.PlayerShoot+" asset="+DataMgr.AudioClipPathDic[EnumBind.PlayerShoot].path+
                " FZ="+player.PlayerShoot.ShootDataSetting.FZ.name);
        }
        uint firstEpoch=session.Epoch;
        float until=Time.realtimeSinceStartup+50;
        while(Time.realtimeSinceStartup<until)
        {
            foreach(var player in ActorContexts.Actors) player.Player.InvincibleTime=99999;
            if(Boss.Instance!=null) Boss.Instance.InvincibleTime=99999;
            if(restoreAt!=0 && Time.realtimeSinceStartup>=restoreAt)
            {
                restoreAt=0;
                using(actor.Enter())
                {
                    if(hostPresses==Shots+1 || hostPresses==RetryPress) cooldown(actor.Player.PlayerShoot)=oldCooldown;
                    if(hostPresses==Shots+2) Player.CanLevelShoot=true;
                    if(hostPresses==Shots+3) {Player.CanShoot=true;actor.Player.m_Hiting=false;}
                    if(actor.Player.Energy<energyBefore) throw new InvalidOperationException("Rejected default shot consumed energy");
                    if(nativeBullets!=Shots*BulletsPerShot) throw new InvalidOperationException("Blocked default shot spawned a bullet");
                    bulletProof.Add(new {Press=hostPresses,EnergyBefore=energyBefore,EnergyAfter=actor.Player.Energy,NativeBullets=nativeBullets});
                }
                if(paused)
                {
                    paused=false;Plugin.Instance.Paused=false;Time.timeScale=1;session.SendPause(false);
                }
                if(needsRetry)
                {
                    needsRetry=false;
                    session.RequestRestart();
                }
            }
            if(session.Epoch!=firstEpoch && !CoopSession.Starting && ActorContexts.Actors.Count==2 && ActorContexts.Actors[1].Ready)
                postRetryReady=true;
            if(postRetryReady && hostPresses==TotalPresses && nativeBullets>=(Shots+1)*BulletsPerShot) break;
            yield return null;
        }
        yield return new WaitForSecondsRealtime(1);
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"fire-startup.json"),
            JsonConvert.SerializeObject(new {NativeBullets=nativeBullets,HostPresses=hostPresses,FirstEpoch=firstEpoch,
                LastEpoch=session.Epoch,Decisions=decisions,GateProof=bulletProof,Network=session.Report},Formatting.Indented));
        if(nativeBullets!=(Shots+1)*BulletsPerShot || hostPresses!=TotalPresses || !postRetryReady || bulletProof.Count!=5)
            throw new InvalidOperationException($"Fire startup host expected {(Shots+1)*BulletsPerShot} P2 bullets and five blocked presses. Actual bullets={nativeBullets} presses={hostPresses} gateProof={bulletProof.Count}");
        Plugin.Log.LogInfo("FIRE STARTUP HOST PASS bullets="+nativeBullets+" rejected/blocked=5");
        CoopSession.Complete(true);
    }

    internal static void HostEdge(NetworkSession session,CoopActor actor,uint edge)
    {
        hostEdges.Add((session.Epoch,edge),++hostPresses);
        if(hostPresses<=Shots || hostPresses>RetryPress) return;
        energyBefore=actor.Player.Energy;
        restoreAt=Time.realtimeSinceStartup+.30f;
        switch(hostPresses-Shots)
        {
            case 1:case 5:
                oldCooldown=cooldown(actor.Player.PlayerShoot);cooldown(actor.Player.PlayerShoot)=-5;
                needsRetry=hostPresses==RetryPress;
                break;
            case 2:Player.CanLevelShoot=false;break;
            case 3:Player.CanShoot=false;actor.Player.m_Hiting=true;break;
            case 4:paused=true;Plugin.Instance.Paused=true;Time.timeScale=0;session.SendPause(true);break;
        }
    }

    internal static void HostDecision(uint epoch,ActionResult result)
    {
        if(result.Button!=InputHolds.Shoot || result.Version!=1) return;
        var press=hostEdges[(epoch,result.Edge)];
        var expected=press<=Shots || press==TotalPresses?ActionStatus.Accepted:ActionStatus.Rejected;
        if(result.Status!=expected || expected==ActionStatus.Accepted && result.Mode!=ActionMode.DefaultShoot)
            throw new InvalidOperationException($"Native fire decision for press {press}: wanted {expected}, got {result.Status}/{result.Mode}");
        decisions.Add(new {Epoch=epoch,result.Edge,Press=press,Status=result.Status.ToString(),Mode=result.Mode.ToString()});
    }

    internal static void NativeBullet(Bullet bullet)
    {
        if(Enabled && CoopSession.Host && ProjectileOwners.Owners.TryGetValue(bullet.GetInstanceID(),out var owner) && owner.Id==2)
            nativeBullets++;
    }

    internal static void Rendered(uint edge)
    {
        if(Enabled && !rendered.Add((NetworkSession.Instance!.Epoch,edge))) throw new InvalidOperationException("Duplicate opening presentation: "+edge);
    }
    internal static void Feedback(uint edge,double milliseconds)
    {
        if(Enabled) feedback.Add(milliseconds);
    }
    internal static void Audio(AudioSource? source)
    {
        if(Enabled && (source==null || source.loop)) throw new InvalidOperationException("Default firing cue must be a one-shot audio source");
    }
    internal static void Visual(Transform circle,Vector3 anchor)
    {
        if(!Enabled) return;
        maxAnchorError=Mathf.Max(maxAnchorError,Vector3.Distance(circle.position,anchor));
        if(maxAnchorError>.001f) throw new InvalidOperationException("Fire circle disagrees with final P2 anchor");
    }

    internal static void Assets(PlayerShoot.ShootData settings,Spine.Bone? hand,Spine.Bone? head,int muzzleNodes)
    {
        if(!Enabled || auditingAssets) return;
        auditingAssets=true;
        Plugin.Log.LogInfo($"FIRE STARTUP visual assets FZ={settings.FZ.name} child={settings.FZ.transform.GetChild(0).name} " +
            $"renderers={muzzleNodes} hand={hand?.Data.Name} head={head?.Data.Name} grow={settings.FZShowTime} shrink={settings.FZHideTime}");
        foreach(var cue in settings.FZ.GetComponentsInChildren<Renderer>(true))
            Plugin.Log.LogInfo($"FIRE STARTUP native renderer {cue.GetType().Name}:{cue.name} parent={cue.transform.parent.name} material={cue.sharedMaterial?.name} active={cue.gameObject.activeSelf}");
        if(hand==null || head==null || muzzleNodes!=2) throw new InvalidOperationException("Unexpected original fire startup visual assets");
    }

    internal static void Verify(NetworkSession session)
    {
        var report=JObject.FromObject(session.FireStartup.Report);
        report["SamplesMs"]=JArray.FromObject(feedback);
        report["DistinctVisuals"]=rendered.Count;
        report["DuplicateVisuals"]=0;
        report["DuplicateSounds"]=0;
        report["CleanChecks"]=cleanChecks;
        report["MaxAnchorError"]=maxAnchorError;
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"fire-startup.json"),report.ToString());
        string mode=FireStartupFeedback.Enabled?"Enabled":"Disabled";
        if(presses!=TotalPresses || (int?)report["Sounds"]!=rendered.Count || cleanChecks!=6 ||
            (int?)report["LocalFeedbackMs"]![mode]!["Frames"]!=Shots+1 ||
            (int?)report["ActionConfirmMs"]!["Rejected"]!["Frames"]!=5 || (int?)report["Pending"]!=0 ||
            (bool?)report["Active"]!=false || session.World.FireStartupVisualActive || ProjectileOwners.Owners.Count!=0 ||
            session.Epoch==initialEpoch)
            throw new InvalidOperationException("Fire startup counts did not match: presses="+presses+" distinct="+rendered.Count+" "+report);
        Plugin.Log.LogInfo("FIRE STARTUP CLIENT PASS mode="+mode+" shots="+rendered.Count);
    }
}
#endif
