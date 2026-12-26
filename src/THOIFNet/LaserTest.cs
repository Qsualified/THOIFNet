using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

internal static class LaserTest
{
    internal static bool Expedition=>VisualTest.HeroRepair && Environment.GetEnvironmentVariable("THOIFNET_HERO_LASER")=="1";
    internal static readonly bool Enabled=Plugin.Isolated && (Environment.GetCommandLineArgs().Contains("--thoifnet-lasertest") || Expedition);
    internal static bool Benchmark=>Expedition && IntegrationTest.Benchmark;
    private static int owner;
    internal static GameInput Pattern(byte value,float elapsed)
    {
        if(elapsed<0 || value==10) return default;
        if(value==13) return new GameInput {Right=elapsed<.8f?1:0};
        var session=NetworkSession.Instance!;
        var origin=(Vector2)(session.Host?ActorContexts.Actors[owner-1].Player.transform.position:HudPositionTest.Players[1]);
        var target=value==9 || value==12?(Vector2)(session.Host?Boss.Instance.transform.position:session.World.BossPosition):origin+(value==6?Vector2.right*20:value==7 || value==14?new Vector2(12,12):new Vector2(Mathf.Cos(elapsed*1.5f),Mathf.Sin(elapsed*1.5f))*20);
        return new GameInput {MouseAim=!session.Host,MouseWorld=target,Aim=(target-origin).normalized,Right=value==14 && elapsed<.8f?1:0,Left=value==14 && elapsed>=.8f && elapsed<1.5f?1:0,Shoot=value==11?0:1,Sprint=value==11 && elapsed<.025f?1:0,Change=value==12 && elapsed<.06f?1:0};
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
        yield return Exercise(session);
        VisualTest.Complete=true;session.Send(Message.TestCue,w=>w.Put((byte)2));CoopSession.Complete(false);
    }

    internal static IEnumerator Exercise(NetworkSession session)
    {
        foreach(var actor in ActorContexts.Actors)
            using(actor.Enter())
            {
                actor.Player.InvincibleTime=99999;
                actor.Player.CurLevel=4;
                if(Expedition && !actor.Data.CurEquipProps.Any(item=>item.ID==103))
                    throw new InvalidOperationException("Expedition laser fixture did not equip 103 for P"+actor.Id);
            }
        Boss.Instance.InvincibleTime=99999;
        for(owner=1;owner<=2;owner++)
        {
            var actor=ActorContexts.Actors[owner-1];var step=0;
            foreach(byte value in Benchmark?new byte[]{7,8,9,12,10}:new byte[]{6,7,8,9,14,10,11,12,10})
            {
                step++;var name="p"+owner+"-beam-"+value+(value==10?"-"+step:"");var start=Time.realtimeSinceStartup+.3f;
                if(value==12) using(actor.Enter()) {actor.Player.CurHP=9;actor.Player.CurLevel=4;}
                var duration=value==12?8:value==10?1.5f:2;
                var hp=Boss.Instance.CurHP;
                var ownerChecked=false;
                Boss.Instance.InvincibleTime=value==9?0:99999;
                if(owner==2) VisualTest.Cue(session,value,start);
                VisualTest.Shot(session,name,start+(value==12?2:.7f));
                if(value==8) for(var i=0;i<8;i++) VisualTest.Shot(session,name+"-frame-"+i,start+.4f+i*.1f);
                while(Time.realtimeSinceStartup<start+duration)
                {
                    if(owner==1) using(actor.Enter()) GameInput.Apply(Pattern(value,Time.realtimeSinceStartup-start));
                    if(!ownerChecked && (value==6 || value==7 || value==8 || value==14) && Time.realtimeSinceStartup>=start+1)
                    {
                        var ordinary=JArray.FromObject(session.World.BeamDiagnostics).Where(v=>((string)v["Key"]!).StartsWith("laser/",StringComparison.Ordinal)).ToArray();
                        if(!ordinary.Any(v=>(int)v["Variant"]! == owner && (bool)v["Attached"]! && ((JArray)v["Controls"]!).Any(c=>(bool)c["World"]! && (bool)c["activeInHierarchy"]!))) throw new InvalidOperationException("Ordinary laser lost actor ownership/attachment for P"+owner);
                        ownerChecked=true;Plugin.Log.LogInfo("LASERTEST PASS ordinary beam owns P"+owner+" scenario="+value);
                    }
                    yield return null;
                }
                if(value==9 && Boss.Instance.CurHP>=hp) throw new InvalidOperationException("Native laser did not damage the legal boss target for P"+owner);
                if(owner==1) using(actor.Enter()) GameInput.Apply(default);
                else VisualTest.Cue(session,0,Time.realtimeSinceStartup);
            }
        }
        owner=1;
        var simultaneous=Time.realtimeSinceStartup+.3f;
        VisualTest.Cue(session,7,simultaneous);
        VisualTest.Shot(session,"both-beams",simultaneous+1);
        while(Time.realtimeSinceStartup<simultaneous+2)
        {
            using(ActorContexts.Actors[0].Enter()) GameInput.Apply(Pattern(7,Time.realtimeSinceStartup-simultaneous));
            yield return null;
        }
        using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);
        VisualTest.Cue(session,0,Time.realtimeSinceStartup);
        var movement=Time.realtimeSinceStartup+.3f;
        VisualTest.Cue(session,13,movement);VisualTest.Shot(session,"camera-follow-movement",movement+.6f);
        while(Time.realtimeSinceStartup<movement+1.5f) {using(ActorContexts.Actors[0].Enter()) GameInput.Apply(Pattern(13,Time.realtimeSinceStartup-movement));yield return null;}
        using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);
        VisualTest.Cue(session,0,Time.realtimeSinceStartup);
        // Collide with the same target in one frame, independent of aim and network delay.
        string Hits(params int[] order)
        {
            var landed="";
            var boss=Boss.Instance;
            foreach(var id in order)
            {
                var hp=boss.CurHP;
                using(ActorContexts.Actors[id-1].Enter())
                    boss.Hit(1,0,999,false,hitInterval:.2f);
                if(boss.CurHP<hp) landed+=id;
            }
            return landed;
        }
        var first="";
        if(!Expedition)
        {
            Boss.Instance.InvincibleTime=0;
            first=Hits(1,2,1,2);
        }
        Plugin.Instance.OpenPause();yield return new WaitForSecondsRealtime(.3f);
        VisualTest.Shot(session,"laser-paused",Time.realtimeSinceStartup+.1f);
        yield return new WaitForSecondsRealtime(.3f);
        var paused=Expedition?"":Hits(2,1);
        Plugin.Instance.Paused=false;Time.timeScale=1;BattleMusic.SetPaused(false);session.SendPause(false);
        yield return new WaitForSecondsRealtime(.5f);
        if(!Expedition)
        {
            var second=Hits(2,1,2,1);
            var evidence=$"landed 1212=[{first}] paused 21=[{paused}] 2121=[{second}]";
            if(first!="12" || paused!="" || second!="21")
                throw new InvalidOperationException("Shared damage interval: "+evidence);
            Plugin.Log.LogInfo("LASERTEST PASS independent hit intervals "+evidence);
        }
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"laser-result.json"),JsonConvert.SerializeObject(new {Passed=true,ModSha256=NetworkSession.ModHash,Camera=CameraDiagnostics.Report,Beams=session.World.BeamDiagnostics},Formatting.Indented));
        Plugin.Log.LogInfo("LASERTEST COMPLETE native input, P1/P2 aim, release, dash and big laser");
    }
}
#endif
