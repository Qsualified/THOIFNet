using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal static class BattleMusic
{
    private sealed class Track
    {
        internal ushort Id;
        internal string Key="";
        internal AudioSource? Source;
        internal Task<AudioClip>? Loading;
        internal int Samples;
        internal float Stamp,Volume,Pitch;
        internal bool Playing,Loop,Mute,BeforePause,WasPaused;
    }
    private static readonly List<Track> host=new List<Track>();
    private static readonly Dictionary<ushort,Track> remote=new Dictionary<ushort,Track>();
    private static readonly Dictionary<string,Task<AudioClip>> clips=new Dictionary<string,Task<AudioClip>>();
    private static readonly HashSet<ushort> seen=new HashSet<ushort>();
    private static readonly List<ushort> removed=new List<ushort>();
    private static GameObject? root;
    private static float nextSend;
#if THOIFNET_TEST
    private static readonly float[] probe=new float[256];
    private static float nextProbe;
#endif
    private static uint revision,lastRevision;
    private static ushort nextId;
    private static bool paused,dirty;
    internal static float OutputRms;
    internal static int PlayingSources=>remote.Values.Count(t=>t.Source!=null && t.Source.isPlaying && !t.Source.mute);
    internal static int RegisteredSources=>host.Count;
    internal static long PlaybackSamples=>remote.Values.Sum(t=>t.Source!=null?(long)t.Source.timeSamples:0);
    internal static void Register(AudioSource source,string key)
    {
        if(!CoopSession.Active || !CoopSession.Host) return;
        host.Add(new Track {Id=++nextId,Source=source,Key=key});dirty=true;
    }
    internal static void SetPaused(bool value)
    {
        if(paused==value) return;paused=value;dirty=true;
        foreach(var track in CoopSession.Host?(IEnumerable<Track>)host:remote.Values)
        {
            var source=track.Source;if(source==null) continue;
            if(value) {track.BeforePause=source.isPlaying;source.Pause();}
            else if(track.BeforePause) {source.UnPause();track.BeforePause=false;}
        }
    }
    internal static void Update()
    {
        var session=NetworkSession.Instance;
        if(!CoopSession.Active || session==null || !session.InBattle && !CoopSession.CampOverlay) return;
        if(session.Host)
        {
            var removedCount=host.RemoveAll(t=>t.Source==null);if(removedCount>0) dirty=true;
            foreach(var track in host)
            {
                var source=track.Source!;
                if(source.clip!=null && (track.Playing!=(source.isPlaying || (paused && track.BeforePause)) || track.Mute!=source.mute || track.Loop!=source.loop)) dirty=true;
            }
            if(!session.RemoteReady || (!dirty && Time.realtimeSinceStartup<nextSend)) return;
            nextSend=Time.realtimeSinceStartup+1;dirty=false;
            session.Send(Message.Music,w=>{
                w.Put(session.Epoch);w.Put(++revision);w.Put(Time.realtimeSinceStartup);w.Put(paused);
                w.Put((ushort)host.Count(t=>t.Source!.clip!=null));
                foreach(var t in host)
                {
                    var source=t.Source!;if(source.clip==null) continue;
                    t.Playing=source.isPlaying || (paused && t.BeforePause);t.Mute=source.mute;t.Loop=source.loop;
                    w.Put(t.Id);w.Put(t.Key);w.Put(source.timeSamples);w.Put(t.Playing);w.Put(source.volume);w.Put(source.pitch);w.Put(t.Loop);w.Put(t.Mute);
                }
            });
        }
        else
        {
            foreach(var track in remote.Values)
            {
                if(track.Source==null)
                {
                    if(!track.Loading!.IsCompleted) continue;
                    var clip=track.Loading.GetAwaiter().GetResult();
                    if(root==null) {root=new GameObject("THOIFNet-Music");Object.DontDestroyOnLoad(root);}
                    var source=root.AddComponent<AudioSource>();source.clip=clip;source.outputAudioMixerGroup=BaseMonoSingleTon<GameManager>.Instance.音乐;source.playOnAwake=false;
                    track.Source=source;Apply(track,true);
                }
            }
#if THOIFNET_TEST
            if(Plugin.Isolated && Time.realtimeSinceStartup>=nextProbe)
            {
                nextProbe=Time.realtimeSinceStartup+.5f;OutputRms=0;
                foreach(var t in remote.Values) if(t.Source!=null && t.Source.isPlaying)
                {
                    t.Source.GetOutputData(probe,0);double power=0;foreach(var value in probe) power+=value*value;
                    OutputRms=Mathf.Max(OutputRms,(float)Math.Sqrt(power/probe.Length));
                }
            }
#endif
        }
    }
    private static async Task<AudioClip> Load(string key)=>(await BaseSingleTon<AssetManager>.Instance.LoadAssetAsync<AudioClip>(DataMgr.AssetPathDic[key])).Result;
    internal static void Read(NetDataReader r,uint epoch)
    {
        Protocol.Require(r,15);var incomingEpoch=r.GetUInt();var serial=r.GetUInt();var stamp=Protocol.Float(r);var isPaused=r.GetBool();var count=r.GetUShort();
        if(count>64) throw new InvalidDataException("Too many music sources");
        var accept=incomingEpoch==epoch && (lastRevision==0 || Protocol.Newer(serial,lastRevision));seen.Clear();
        for(var i=0;i<count;i++)
        {
            Protocol.Require(r,2);var id=r.GetUShort();var key=Protocol.ReadString(r,128);
            Protocol.Require(r,15);var samples=r.GetInt();var playing=r.GetBool();var volume=Protocol.Float(r);var pitch=Protocol.Float(r);var loop=r.GetBool();var mute=r.GetBool();
            if(samples<0 || volume<0 || volume>1 || pitch<0 || pitch>3 || !DataMgr.AssetPathDic.ContainsKey(key)) throw new InvalidDataException("Invalid music state");
            if(!accept) continue;
            if(!seen.Add(id)) throw new InvalidDataException("Duplicate music source");
            if(!remote.TryGetValue(id,out var track))
            {
                if(!clips.TryGetValue(key,out var task)) {task=Load(key);clips.Add(key,task);}
                track=new Track {Id=id,Key=key,Loading=task};remote.Add(id,track);
            }
            if(track.Key!=key) throw new InvalidDataException("Music source changed resource");
            track.Samples=samples;track.Stamp=stamp;track.Playing=playing;track.Volume=volume;track.Pitch=pitch;track.Loop=loop;track.Mute=mute;track.BeforePause=isPaused && playing;
            paused=isPaused;
            if(track.Source!=null) Apply(track,false);
        }
        if(!accept) return;
        lastRevision=serial;paused=isPaused;removed.Clear();
        foreach(var pair in remote) if(!seen.Contains(pair.Key)) removed.Add(pair.Key);
        foreach(var id in removed) {var source=remote[id].Source;if(source!=null) Object.Destroy(source);remote.Remove(id);}
    }
    private static void Apply(Track track,bool initial)
    {
        var source=track.Source!;var clip=source.clip;
        source.volume=track.Volume;source.pitch=track.Pitch;source.loop=track.Loop;source.mute=track.Mute;
        var elapsed=paused || !track.Playing?0:Mathf.Max(0,NetworkSession.Instance!.Timing.HostNow(Time.realtimeSinceStartup)-track.Stamp);
        var samples=track.Samples+(int)(elapsed*clip.frequency*track.Pitch);
        if(track.Loop) samples%=clip.samples;else samples=Mathf.Min(samples,clip.samples-1);
        var difference=Math.Abs(source.timeSamples-samples)/(float)clip.frequency;
        if(initial || difference>.2f) source.timeSamples=samples;
        if(track.Playing && !paused) {if(track.WasPaused) source.UnPause();else if(!source.isPlaying) source.Play();}
        else if(paused) {if(track.Playing && initial) source.Play();source.Pause();}
        else source.Stop();
        track.WasPaused=paused && track.Playing;
    }
    internal static object Report=>new {Registered=host.Count,Remote=remote.Count,Playing=PlayingSources,OutputRms,paused,Tracks=remote.Values.Select(t=>new{t.Key,t.Playing,t.Mute,Loaded=t.Source!=null,TimeSamples=t.Source!=null?t.Source.timeSamples:0}).ToArray()};
    internal static void Clear()
    {
        SetPaused(false);
        if(root!=null) Object.Destroy(root);
        root=null;host.Clear();remote.Clear();clips.Clear();seen.Clear();revision=0;lastRevision=0;nextSend=0;dirty=true;OutputRms=0;
    }
}

[HarmonyPatch]
internal static class MusicSourceCapture
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(BGM),nameof(BGM.PlayClip));
        yield return AccessTools.Method(typeof(BGM),nameof(BGM.PlayClip1));
        yield return AccessTools.Method(typeof(BGM),nameof(BGM.PlayClip2));
    }
    private static List<AudioSource> Sources(BGM owner,string method)=>(List<AudioSource>)AccessTools.Field(typeof(BGM),method==nameof(BGM.PlayClip)?"m_Audios":method==nameof(BGM.PlayClip1)?"m_Audios1":"m_Audios2").GetValue(owner);
    private static void Prefix(BGM __instance,MethodBase __originalMethod,out int __state)=>__state=Sources(__instance,__originalMethod.Name).Count;
    private static void Postfix(BGM __instance,MethodBase __originalMethod,string id,int __state)
    {
        if(!CoopSession.Active || !CoopSession.Host) return;
        var list=Sources(__instance,__originalMethod.Name);
        if(list.Count>__state) BattleMusic.Register(list[list.Count-1],id);
    }
}
