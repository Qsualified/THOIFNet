#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal static class Wp3ProjectileTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_WP3_AUDIT")=="1";
    private record struct Registration(uint Epoch,uint Id,EntityKind Kind,int Variant,string Key,int Nodes,int Beams);
    private static readonly List<Registration> registrations=new();
    private static readonly Dictionary<uint,object?> pools=new();
    private static int assertions,clearedParticles,clearedTrails,retired,presented;
    private static object? metadata,bindings;

    internal static void Start()
    {
        if(!Enabled) return;
        registrations.Capacity=16384;
        using(var session=new NetworkSession(true)) session.World.CheckProjectileHotPathTest();
        Application.quitting+=() => File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"wp3-projectiles.json"),
            JsonConvert.SerializeObject(new {TestModSha256=NetworkSession.ModHash,Assertions=assertions,Metadata=metadata,
                Bindings=bindings,Pools=pools,ClearedParticles=clearedParticles,ClearedTrails=clearedTrails,
                Retired=retired,Presented=presented,Registrations=registrations}));
    }

    internal static void Check(bool condition,string message)
    {
        if(!condition) throw new InvalidOperationException("WP3 assertion failed: "+message);
        assertions++;
    }

    internal static void Register(uint epoch,uint id,EntityKind kind,int variant,string key,int nodes,int beams)
        =>registrations.Add(new Registration(epoch,id,kind,variant,key,nodes,beams));

    internal static void Released(ParticleSystem? particle,Renderer renderer)
    {
        if(particle!=null)
        {
            Check(particle.particleCount==0 && !particle.isPlaying,"retired guest replica retained particles");
            clearedParticles++;
        }
        if(renderer is TrailRenderer trail)
        {
            Check(trail.positionCount==0,"retired guest replica retained a trail");
            clearedTrails++;
        }
    }

    internal static void Retired(bool displayed) {retired++;if(displayed) presented++;}

    internal static void Capture(WorldReplication world,bool host,uint epoch)
    {
        if(host) {metadata=world.ProjectileMetadataAudit;bindings=BattleVisuals.BindingAudit;}
        else pools[epoch]=world.PoolReport;
    }
}
#endif
