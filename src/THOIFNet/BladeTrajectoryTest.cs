#if THOIFNET_TEST
using System;
using System.IO;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private static readonly bool BladeEnabled=Environment.GetEnvironmentVariable("THOIFNET_BLADE_TRIAL")=="1";
    internal bool BladeTrial=>ClownpiecePattern && BladeEnabled;
    private int pendingDashTimers;

    // The hitbox closes before Youmu restores CanContinue and the idle animation.
    internal Action<int> TrackDashRecovery(Action<int> callback)
    {
        pendingDashTimers++;
        return id=>{
            callback(id);
            pendingDashTimers--;
        };
    }
    private sealed class BladeTrack
    {
        internal Collider2D? Collider;
        internal int Frames,Last;
        internal Vector2 Center;
        internal float Travel;
        internal bool Ended;
    }
    private readonly BladeTrack[] blades={new(),new()};
    private readonly PhysicsShapeGroup2D bladeGeometry=new();
    private int bladeStart;

    private void SampleBlade()
    {
        if(!patternLaunched || done) return;
        if(!blades[0].Ended && !blades[0].Collider || !blades[1].Ended && !blades[1].Collider)
        {
            foreach(var c in Object.FindObjectsByType<Collider2D>(FindObjectsSortMode.None))
            {
                if(!c.isActiveAndEnabled) continue;
                int slot=c is CircleCollider2D && c.CompareTag("Bullet") && c.name.StartsWith("弧形剑气")?0:
                    c is BoxCollider2D && c.CompareTag("BossCore") && c.name=="冲刺斩碰撞器"?1:-1;
                if(slot<0) continue;
                var track=blades[slot];
                if(track.Ended || track.Frames!=0 || track.Collider) continue;
                track.Collider=c;
                Plugin.Log.LogInfo($"PILOT blade track slot={slot} step={StartedSteps} id={c.GetInstanceID()} name={c.name} tag={c.tag} shape={c.GetType().Name}");
            }
        }
        for(int slot=0;slot<blades.Length;slot++)
        {
            var track=blades[slot];
            if(track.Ended) continue;
            var c=track.Collider;
            if(!c || !c!.isActiveAndEnabled)
            {
                if(track.Frames==0) continue;
                Plugin.Log.LogInfo($"PILOT blade end slot={slot} step={StartedSteps} samples={track.Frames} center={track.Center} travel={track.Travel}");
                track.Ended=true;
                continue;
            }
            shapeIndex=slot+1;
            SendShape(c);
            Vector2 center=c.bounds.center;
            if(track.Frames>0) track.Travel+=Vector2.Distance(center,track.Center);
            track.Center=center;
            if(track.Frames++%5==0)
                Plugin.Log.LogInfo($"PILOT blade point slot={slot} step={StartedSteps} center={center} size={c.bounds.size} angle={c.transform.eulerAngles.z}");
        }
    }

    private void TickBlade()
    {
        if(room.Host)
        {
            if(!patternLaunched)
            {
                bladeStart=steps;
                patternLaunched=true;
                actor.Player.InvincibleTime=60;
                UIMgr.Instance.SceneMask.gameObject.SetActive(true);
                EncounterArenaEntry.StartPractice();
            }
            if(steps-bladeStart>1300) throw new InvalidOperationException("Missing blade window");
            if(!blades[0].Ended || !blades[1].Ended || pendingDashTimers!=0) return;
        }
        else if(!peerDone) return;
        Plugin.Log.LogInfo($"PILOT blade host={room.Host} arc={blades[0].Frames} dash={blades[1].Frames} arcTravel={blades[0].Travel} dashTravel={blades[1].Travel} centerError={maxCenterError:F6} sizeError={maxSizeError:F6}");
        foreach(var track in blades)
            if(track.Frames<2 || track.Travel<=0.01f || maxCenterError>0.001f || maxSizeError>0.001f)
                throw new InvalidDataException("Blade trajectory mismatch");
        done=true;
        Send(Control.Done);
    }
}
#endif
