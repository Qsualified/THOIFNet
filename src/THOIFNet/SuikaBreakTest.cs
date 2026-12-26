#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class MovementPilotTest
{
    private sealed partial class StageRun
    {
        private readonly float[,] bornAt=new float[2,3];
        private readonly List<object> probes=new();
        private int probeCount,finisher;
        private float probeAge,probeDamage,probeExp;

        // Controlled muzzle and speeds keep the three flight times inside the arena.
        // The native A75 property owns both tween clocks and their pooled cleanup.
        private static EmitterBulletData ProbeData(int id)=>new()
        {
            bulletIdList=new List<EnumBullet>{EnumBullet.A75},
            damage=1,exp=1,velocity=id==1?40:id==2?14:8
        };

        private void FireBreak()
        {
            if(pilot.Play)
            {
                PlayInput();
                return;
            }
            if(pilot.GuestDeadline) return;
            if(pilot.OutputTerminal) {RunTerminal();return;}
            if(pilot.OutputRace) {FireRace();return;}
            if(finisher!=0)
            {
                if(held) GameInput.Apply(new GameInput {MouseAim=true});
                held=false;
                return;
            }
            int age=Step-firstStep;
            if(probeCount<3)
            {
                if(age<10+probeCount*45) return;
                var source=(PlayerEmitter)Emitters(initialLevel)[0];
                var position=aimPoint-new Vector2(4,4);
                spawnRegular(source,ProbeData(++probeCount),0,bullet=>{
                    bullet.transform.SetPositionAndRotation(position,Quaternion.Euler(0,0,-45));
                    bullet.ClearToil();
                    bullet.InitFinish(source.transform);
                });
                return;
            }
            if(age<150) return;
            if(presses==0 && (room.Host?probes.Count!=6:credited.Count!=3))
                throw new InvalidOperationException($"Incomplete native probes {probes.Count}/{credited.Count}");
            // Both hold for the opening. Let the selected player finish with individual
            // presses, leaving time for the last pair and its result before pressing again.
            const int burst=60;
            if(held && releases>=presses+burst-1)
            {
                GameInput.Apply(new GameInput {MouseAim=true});
                held=false;
                nextPress=Step+13;
            }
            if(!held)
            {
                if(presses>0 && (pilot.actor.Id!=epoch || Step<nextPress)) return;
                presses++;
                held=true;
            }
            GameInput.Apply(new GameInput {MouseAim=true,MouseWorld=aimPoint,Shoot=1});
        }

        private void CheckProbe(int owner,float loss,float xp)
        {
            var sample=new {owner,contactId,probeAge,probeDamage,probeExp,loss,xp};
            probes.Add(sample);
            Plugin.Log.LogInfo("BREAK A75 "+JsonConvert.SerializeObject(sample));
            bool phase=contactId switch
            {
                1=>probeAge<.25f && probeDamage==1,
                2=>probeDamage>.8f && probeDamage<1,
                3=>probeAge>.35f && Mathf.Approximately(probeDamage,.8f),
                _=>false
            };
            if(!phase || Mathf.Abs(loss-probeDamage)>.0001f || Mathf.Abs(xp-probeExp)>.0001f ||
                Mathf.Abs(probeDamage-probeExp)>.0001f)
                throw new InvalidOperationException("Native A75 hit diverged from contact");
        }

        internal void ReceiveBreak(NetDataReader r)
        {
            Protocol.Require(r,8);
            int owner=r.GetInt();
            endTime=Protocol.Float(r);
            if(finisher!=0 || (pilot.OutputRace?owner is not (1 or 2):owner!=epoch) || endTime<=0 || endTime>36)
                throw new InvalidDataException("Invalid stage break");
            finisher=owner;
            Player.AllStageNoKill=0;
            if(pilot.OutputLife) ProbeTerminal();
        }

        private void VerifyBreak(int stale)
        {
            var p=pilot.actor.Player;
            float earned=room.Host?experience[0]:receivedExp;
            float expected=earned+awardExp;
            for(int i=initialLevel;i<p.CurLevel;i++) expected-=Player.NeedExp[i];
            var report=new {epoch,room.Host,finisher,endTime,endHP,endEvents,probes,stale,presses,releases,
                localIce,guestIce,iceEnded,hits,damage,experience,credits=credited.Count,receivedExp,
                shown,sameFrame,viewEnds,activeViews=views.Count,room.World.IceRegistrations,
                Player.AllStageNoKill,Player.AllStageNoHit,awardExp,beforeReward,p.CurLevel,p.CurExp,expected,CoopSession.Result};
            var json=JsonConvert.SerializeObject(report);
            File.WriteAllText(Path.Combine(Plugin.SaveDirectory,$"break-{epoch}.json"),json);
            Plugin.Log.LogInfo("BREAK report "+json);
            if(stale!=0 || finisher!=epoch || (pilot.actor.Id==finisher?releases<=60:releases!=60) || endTime<=0 || Player.AllStageNoKill!=0 || Player.AllStageNoHit!=1 ||
                releases<60 || held || beforeReward==null || awardExp!=5 || Mathf.Abs(p.CurExp-expected)>.002f ||
                !CoopSession.Finished || CoopSession.Result!=CoopText.Get("boss.win") ||
                (room.Host ? endEvents!=1 || iceEnded!=localIce+guestIce || ice.Count!=0 ||
                    probes.Count!=6 || hits[0]!=localIce || hits[1]!=guestIce || Mathf.Abs(130-damage[0]-damage[1])>.002f :
                    credited.Count!=localIce || viewEnds!=localIce || views.Count!=0 || sameFrame!=localIce))
                throw new InvalidOperationException("Incomplete early victory");
        }
    }
}
#endif
