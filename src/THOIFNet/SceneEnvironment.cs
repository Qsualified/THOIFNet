using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using Object=UnityEngine.Object;
using Spine.Unity;

namespace THOIFNet;

internal static class SceneEnvironment
{
    private static readonly int TintColor=Shader.PropertyToID("_Color");
    private const int RendererBatchLimit=16;
    private static PoseBuffer?[] tintBuffers=Array.Empty<PoseBuffer?>();
    private static MaterialPropertyBlock?[] tintBlocks=Array.Empty<MaterialPropertyBlock?>();
    private static Renderer[] renderers=Array.Empty<Renderer>();
    private static SkeletonAnimation?[] rigs=Array.Empty<SkeletonAnimation?>();
    private sealed class RigPresentation
    {
        internal RenderPose Pose;
        internal bool Culled;
        internal Color? Tint;
    }
    private static RigPresentation?[] rigPresentation=Array.Empty<RigPresentation?>();
    private static SkeletonAnimationIndex[] animations=Array.Empty<SkeletonAnimationIndex>();
    private static Light2D[] lights=Array.Empty<Light2D>();
    private static PoseBuffer[] buffers=Array.Empty<PoseBuffer>();
    private static uint[] ticks=Array.Empty<uint>();
    private static RenderPose[] presented=Array.Empty<RenderPose>();
    private static bool[] hasPresented=Array.Empty<bool>();
    private static Transform[] transforms=Array.Empty<Transform>();
    private static uint revision;
    private struct EnvironmentPose
    {
        internal bool Present,Visible,Rig,Loop,Tinted;
        internal Vector3 Position,Scale;
        internal Quaternion Rotation;
        internal uint Color,Tint;
        internal ushort Animation;
        internal float AnimationTime;

        internal bool Same(EnvironmentPose other) => Present==other.Present && Visible==other.Visible &&
            Rig==other.Rig && Loop==other.Loop && Tinted==other.Tinted && Position.Equals(other.Position) &&
            Scale.Equals(other.Scale) && Rotation.Equals(other.Rotation) && Color==other.Color &&
            Tint==other.Tint && Animation==other.Animation && AnimationTime==other.AnimationTime;
    }
    private static EnvironmentPose[] sentPoses=Array.Empty<EnvironmentPose>();
    private static readonly ushort[] dirtyIndices=new ushort[RendererBatchLimit];
    private static Vector4[] sentLamps=Array.Empty<Vector4>();
    private static uint[] lampTicks=Array.Empty<uint>();
    private static bool synchronized;
    private sealed class SentSprite
    {
        internal Sprite? Asset;
        internal string? Name;
    }
    private sealed class ReceivedSprite
    {
        internal readonly PoseBuffer Buffer=new PoseBuffer();
        internal string Applied;
        internal uint Tick;
        internal ReceivedSprite(string applied) {Applied=applied;}
    }
    private static SentSprite?[] sentSprites=Array.Empty<SentSprite?>();
    private static ReceivedSprite?[] receivedSprites=Array.Empty<ReceivedSprite?>();
    private static readonly (ushort Index,string Name)[] spriteBatch=new (ushort,string)[Protocol.EnvironmentSpriteBatchLimit];
    private static readonly Dictionary<string,Sprite> spriteAssets=new Dictionary<string,Sprite>(StringComparer.Ordinal);
    private static readonly Dictionary<(string Name,string Texture),Sprite> exactSpriteAssets=new();
    // Reported once per name and round: a scene sprite that is not in this process yet is expected
    // during a scene load and must not flood the log every frame while it stays missing.
    private static readonly HashSet<string> missingSprites=new HashSet<string>(StringComparer.Ordinal);
    private static float nextSpriteLookup;
    private static Transform[] campNodes=Array.Empty<Transform>();
    private static byte[] sentCampNodes=Array.Empty<byte>(), campNodeSample=Array.Empty<byte>();
    private static bool campNodesSent;
    private static byte[]? pendingCampNodes;
    // Scene-owned renderers have matching indices on both peers, including embedded
    // Patrol objects in Eientei. Only dynamically spawned hazards need a replica.
    internal static bool Contains(Renderer renderer)=>Array.IndexOf(renderers,renderer)>=0;

    internal static void Loaded(Scene scene)
    {
        if(!CoopSession.Active || !EncounterCatalog.BattleScene(scene)) return;
        var views=new List<Renderer>();var lamps=new List<Light2D>();
        var roots=scene.GetRootGameObjects();
        foreach(var root in roots)
        {views.AddRange(root.GetComponentsInChildren<Renderer>(true));lamps.AddRange(root.GetComponentsInChildren<Light2D>(true));}
        // FusionWater2D positions its generated quad from this camera immediately
        // before drawing. Replicating the host's older camera pose fights that update.
        views.RemoveAll(view=>view is MeshRenderer && view.GetComponentInParent<FusionWater2D>(true) is {} water &&
            water.GeneratedRenderer==view);
        if(scene.name=="营地" && CoopSession.CampScene != null)
        {
            campNodes=roots.SelectMany(root=>root.GetComponentsInChildren<Transform>(true)).ToArray();
            if(CoopSession.Host)
            {
                sentCampNodes=new byte[(campNodes.Length+7)/8];
                campNodeSample=new byte[sentCampNodes.Length];
            }
        }
        var host=CoopSession.Host;
        renderers=views.ToArray();lights=lamps.ToArray();
        var count=renderers.Length;
        transforms=new Transform[count];rigs=new SkeletonAnimation?[count];animations=new SkeletonAnimationIndex[count];
        tintBlocks=new MaterialPropertyBlock?[count];
        if(host)
        {
            sentLamps=new Vector4[lights.Length];sentPoses=new EnvironmentPose[count];sentSprites=new SentSprite?[count];
        }
        else
        {
            buffers=new PoseBuffer[count];ticks=new uint[count];presented=new RenderPose[count];hasPresented=new bool[count];
            lampTicks=new uint[lights.Length];rigPresentation=new RigPresentation?[count];tintBuffers=new PoseBuffer?[count];
            receivedSprites=new ReceivedSprite?[count];
        }
        ClearSpriteIndex();missingSprites.Clear();
        // Keep the native renderer traversal as the wire index on both peers.
        for(var i=0;i<count;i++)
        {
            var renderer=renderers[i];transforms[i]=renderer.transform;
            // Guests disable the native breakable prop. Only its host-triggered visuals
            // need a binding here. Loot remains a host action.
            if(renderer.TryGetComponent<Tool040>(out var prop))
            {
                if(prop.阶段性战损特效) BattleVisuals.Register($"scene/{scene.name}/{i}/damage",prop.阶段性战损特效);
                if(prop.死亡特效) BattleVisuals.Register($"scene/{scene.name}/{i}/break",prop.死亡特效);
            }
            var rig=renderer.GetComponent<SkeletonAnimation>();
            // 竹林1K has an inactive battle mask with no Spine asset. Keep its renderer index.
            if(rig!=null && !rig.skeletonDataAsset) rig=null;
            rigs[i]=rig;
            animations[i]=SkeletonAnimationIndex.For(rig!=null?rig.skeletonDataAsset.GetSkeletonData(false):null);
            if(rig!=null && renderer.sharedMaterial && renderer.sharedMaterial.shader &&
                renderer.sharedMaterial.shader.name=="Spine/Skeleton Tint")
            {
                tintBlocks[i]=new MaterialPropertyBlock();
                if(!host) tintBuffers[i]=new PoseBuffer();
            }
            if(host)
            {
                if(renderer is SpriteRenderer) sentSprites[i]=new SentSprite();
                continue;
            }
            buffers[i]=new PoseBuffer();
            if(rig!=null)
            {
                rig.Initialize(false);rig.enabled=false;rigPresentation[i]=new RigPresentation();
            }
            if(renderer is SpriteRenderer sprite)
            {
                var asset=sprite.sprite;
                receivedSprites[i]=new ReceivedSprite(asset!=null?asset.name:"");
                RegisterSprite(asset);
            }
        }
        if(!CoopSession.Host && campNodes.Length!=0)
            foreach(var portrait in HoreModeSettings.Instance.PDatas)
                RegisterSprite(portrait.Sp);
        revision=0;synchronized=false;
        Plugin.Log.LogInfo("Environment registered: renderers="+renderers.Length+" lights="+lights.Length+" scene="+scene.name);
    }
    internal static void Send(NetworkSession network)
    {
        if(!network.Connected || renderers.Length==0 && lights.Length==0) return;
        if(campNodes.Length!=0)
        {
            Array.Clear(campNodeSample,0,campNodeSample.Length);
            for(int i=0;i<campNodes.Length;i++)
                if(campNodes[i] && campNodes[i].gameObject.activeSelf) campNodeSample[i/8]|=(byte)(1<<(i%8));
            if(!campNodesSent || !campNodeSample.AsSpan().SequenceEqual(sentCampNodes))
            {
                (sentCampNodes,campNodeSample)=(campNodeSample,sentCampNodes);
                campNodesSent=true;
                var w=network.BeginMessage(Message.CampSceneNodes);
                w.Put(network.Epoch); w.Put(campNodes.Length); w.Put(sentCampNodes);
                network.SendWritten(Message.CampSceneNodes);
            }
        }
        var serial=++revision;var stamp=Time.realtimeSinceStartup;var initial=serial==1;
        var batchCount=0;var batchBytes=1+Protocol.EnvironmentSpriteHeaderSize;
        var batchBudget=network.MaxReliableDatagram;
#if THOIFNET_TEST
        var spritePackets=0;var spriteEntries=0;var rendererPackets=0;
#endif
        void FlushSprites()
        {
            var w=network.BeginMessage(Message.EnvironmentSprite);
            Protocol.WriteEnvironmentSprites(w,network.Epoch,serial,stamp,spriteBatch,batchCount);
            network.SendWritten(Message.EnvironmentSprite);
#if THOIFNET_TEST
            spritePackets++;spriteEntries+=batchCount;
#endif
            batchCount=0;batchBytes=1+Protocol.EnvironmentSpriteHeaderSize;
        }
        for(var i=0;i<renderers.Length;i++)
        {
            if(renderers[i]==null || !(renderers[i] is SpriteRenderer sprite)) continue;
            var asset=sprite.sprite;
            var sent=sentSprites[i]!;
            // Unity compares a released sprite equal to null. Its last name
            // still needs a clear on the guest when the asset disappears.
            if(sent.Name!=null && (asset ? sent.Asset==asset : sent.Name.Length==0)) continue;
            sent.Asset=asset;
            var name=asset!=null?asset.name:"";if(sent.Name==name) continue;
            var bytes=Protocol.EnvironmentSpriteSize(name);
            if(name.Length>128 || 1+Protocol.EnvironmentSpriteHeaderSize+bytes>batchBudget)
                throw new InvalidDataException("Environment sprite name exceeds packet limit: "+name);
            if(batchCount==spriteBatch.Length || batchBytes+bytes>batchBudget) FlushSprites();
            sent.Name=name;spriteBatch[batchCount++]=((ushort)i,name);batchBytes+=bytes;
        }
        if(batchCount!=0) FlushSprites();
        void Header(NetDataWriter w,int count)
        {
            w.Put(network.Epoch);w.Put(serial);w.Put(stamp);w.Put((ushort)renderers.Length);w.Put((ushort)count);
        }
        int dirty=0;
        void FlushPoses()
        {
            var w=network.BeginMessage(Message.Environment);
            Header(w,dirty);
            for(int entry=0;entry<dirty;entry++)
            {
                var index=dirtyIndices[entry];var pose=sentPoses[index];
                w.Put(index);w.Put(pose.Present);
                if(!pose.Present) continue;
                Put(w,pose.Position);Put(w,pose.Scale);
                w.Put(pose.Rotation.x);w.Put(pose.Rotation.y);w.Put(pose.Rotation.z);w.Put(pose.Rotation.w);
                w.Put(pose.Color);w.Put(pose.Visible);w.Put(pose.Rig);
                if(!pose.Rig) continue;
                w.Put(pose.Animation);w.Put(pose.AnimationTime);w.Put(pose.Loop);w.Put(pose.Tinted);
                if(pose.Tinted) w.Put(pose.Tint);
            }
            if(initial) network.SendWritten(Message.Environment);else network.SendLatestWritten(Message.Environment);
#if THOIFNET_TEST
            rendererPackets++;
#endif
            dirty=0;
        }
        for(int i=0;i<renderers.Length;i++)
        {
            var renderer=renderers[i];
            var pose=new EnvironmentPose {Present=renderer!=null};
            if(renderer!=null)
            {
                var transform=transforms[i];pose.Position=transform.position;pose.Scale=transform.localScale;pose.Rotation=transform.rotation;
                pose.Visible=renderer.enabled && renderer.gameObject.activeInHierarchy;
                var rig=rigs[i];var skeleton=rig!=null?rig.Skeleton:null;
                pose.Color=Packed(renderer is SpriteRenderer sprite?sprite.color:skeleton!=null?new Color(skeleton.R,skeleton.G,skeleton.B,skeleton.A):Color.white);
                pose.Rig=rig!=null;
                if(rig!=null)
                {
                    var track=rig.AnimationState?.GetCurrent(0);
                    // Spine inserts an unnumbered <empty> track while fading a scene animation.
                    if (track?.Animation != null && animations[i].TryGetValue(track.Animation.Name, out pose.Animation))
                    {
                        pose.AnimationTime = track.TrackTime;
                        pose.Loop = track.Loop;
                    }
                    var tint=tintBlocks[i];pose.Tinted=tint!=null;
                    if(tint!=null)
                    {
                        renderer.GetPropertyBlock(tint);
                        var material=renderer.sharedMaterial;
                        pose.Tint=Packed(tint.HasProperty(TintColor)?tint.GetColor(TintColor):
                            material && material.HasProperty(TintColor)?material.GetColor(TintColor):Color.white);
                    }
                }
            }
            if(!initial && (serial+(uint)i)%10!=0 && pose.Same(sentPoses[i])) continue;
            sentPoses[i]=pose;dirtyIndices[dirty++]=(ushort)i;
            if(dirty==dirtyIndices.Length) FlushPoses();
        }
        if(dirty!=0) FlushPoses();

        void FlushLamps()
        {
            var w=network.BeginMessage(Message.Environment);
            Header(w,0);w.Put((ushort)lights.Length);w.Put((ushort)dirty);
            for(int entry=0;entry<dirty;entry++)
            {
                var index=dirtyIndices[entry];var light=sentLamps[index];
                w.Put(index);w.Put(light.x);w.Put(light.y);w.Put(light.z);w.Put(light.w);
            }
            if(initial) network.SendWritten(Message.Environment);else network.SendLatestWritten(Message.Environment);
            dirty=0;
        }
        for(int i=0;i<lights.Length;i++)
        {
            // Keep the original slot when a breakable prop takes its light with it.
            var light=lights[i];
            var sample=Vector4.zero;
            if(light && light.isActiveAndEnabled)
            {
                var color=light.color;
                sample=new Vector4(color.r,color.g,color.b,light.intensity);
            }
            if(!initial && (serial+(uint)i)%10!=0 && sample.Equals(sentLamps[i])) continue;
            sentLamps[i]=sample;dirtyIndices[dirty++]=(ushort)i;
            if(dirty==dirtyIndices.Length) FlushLamps();
        }
        if(dirty!=0) FlushLamps();
#if THOIFNET_TEST
        if(Plugin.Isolated && serial==1) Plugin.Log.LogInfo($"ENVIRONMENT INITIAL sprites={spriteEntries} spritePackets={spritePackets} rendererPackets={rendererPackets}");
#endif
    }
    internal static void Read(NetDataReader r,uint epoch)
    {
        Protocol.Require(r,16);var incomingEpoch=r.GetUInt();var serial=r.GetUInt();var stamp=Protocol.Float(r);var total=r.GetUShort();var count=r.GetUShort();
        if(count>RendererBatchLimit || count>total) throw new InvalidDataException("Invalid environment count");
        var current=NetworkSession.Instance!.WorldActive && incomingEpoch==epoch;
        // The guest only enters InBattle for a round after Begin, which is gated behind SceneReady for
        // that same fresh Epoch, so a registered battle scene is always present here. The layout check
        // therefore stays a true validation of a genuine mismatch, not a race to be tolerated.
        if(current && total!=renderers.Length) throw new InvalidDataException("Environment layout differs");
        var previous=-1;
        for(var entry=0;entry<count;entry++)
        {
            Protocol.Require(r,3);var i=r.GetUShort();var present=r.GetBool();
            if(i<=previous || i>=total) throw new InvalidDataException("Invalid environment index");
            previous=i;
            var tintColor=Color.white;
            var pose=new RenderPose {Rotation=Quaternion.identity,Scale=Vector3.one,Color=Color.white,Sprite=""};
            if(present)
            {
                Protocol.Require(r,45);pose.Position=Vector(r);pose.Scale=Vector(r);pose.Rotation=new Quaternion(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r),Protocol.Float(r));
                pose.Color=(Color)new Color32(r.GetByte(),r.GetByte(),r.GetByte(),r.GetByte());pose.Visible=r.GetBool();
                Protocol.Require(r,1);if(r.GetBool())
                {
                    Protocol.Require(r,7);pose.AnimationId=r.GetUShort();pose.AnimationTime=Protocol.Float(r);pose.Loop=r.GetBool();
                    Protocol.Require(r,1);var tinted=r.GetBool();
                    if(tinted) {Protocol.Require(r,4);tintColor=(Color)new Color32(r.GetByte(),r.GetByte(),r.GetByte(),r.GetByte());}
                    // Guest enemy cleanup can destroy the component after registration.
                    // Validate the original slot even when Unity now compares it equal to null.
                    if(current && (rigs[i] is null || pose.AnimationId>animations[i].Count || tinted!=(tintBlocks[i]!=null))) throw new InvalidDataException("Scene skeleton layout differs");
                }
            }
            if(current && (ticks[i]==0 || Protocol.Newer(serial,ticks[i]))) {ticks[i]=serial;buffers[i].PushSparse(stamp,pose,.15f);tintBuffers[i]?.PushSparse(stamp,new RenderPose {Color=tintColor},.15f);}
        }
        if(count==0)
        {
            Protocol.Require(r,4);var lampTotal=r.GetUShort();var lampCount=r.GetUShort();
            if(lampCount==0 || lampCount>RendererBatchLimit || lampCount>lampTotal || current && lampTotal!=lights.Length)
                throw new InvalidDataException("Environment lighting layout differs");
            for(var entry=0;entry<lampCount;entry++)
            {
                Protocol.Require(r,18);var i=r.GetUShort();
                if(i<=previous || i>=lampTotal) throw new InvalidDataException("Invalid environment light index");
                previous=i;
                var color=new Color(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r));var intensity=Protocol.Float(r);
                if(!current || lampTicks[i]!=0 && !Protocol.Newer(serial,lampTicks[i])) continue;
                var light=lights[i];
                lampTicks[i]=serial;
                if(!light) continue;
                if(!light.color.Equals(color)) light.color=color;
                if(light.intensity!=intensity) light.intensity=intensity;
            }
        }
        if(current && count!=0) synchronized=true;
    }
    internal static void ReadSprite(NetDataReader r,uint epoch)
    {
        var batch=Protocol.ReadEnvironmentSprites(r,spriteBatch);
        if(batch.Epoch!=epoch || !NetworkSession.Instance!.WorldActive) return;
        for(var i=0;i<batch.Count;i++)
        {
            var index=spriteBatch[i].Index;
            if(index>=renderers.Length || !(renderers[index] is SpriteRenderer)) throw new InvalidDataException("Invalid scene sprite index");
        }
        for(var i=0;i<batch.Count;i++)
        {
            var (index,name)=spriteBatch[i];
            var received=receivedSprites[index]!;
            if(received.Tick!=0 && !Protocol.Newer(batch.Serial,received.Tick)) continue;
            received.Tick=batch.Serial;
            received.Buffer.Push(batch.Time,new RenderPose {Position=Vector3.zero,Rotation=Quaternion.identity,Scale=Vector3.one,Color=Color.white,Sprite=name});
        }
    }
    internal static void ReadCampNodes(NetDataReader r,uint epoch)
    {
        Protocol.Require(r,8);
        uint incoming=r.GetUInt();
        int count=r.GetInt();
        if(incoming!=epoch) {r.SkipBytes(r.AvailableBytes);return;}
        if(count==0 || count!=campNodes.Length || r.AvailableBytes!=(count+7)/8)
            throw new InvalidDataException("营地场景节点布局不同");
        pendingCampNodes=r.GetRemainingBytes();
    }

    internal static void Present()
    {
        if(!CoopSession.Active || CoopSession.Host || !synchronized) return;
        var network=NetworkSession.Instance!;
        var time=network.Timing.RenderTime;
        if(pendingCampNodes is byte[] nodes)
        {
            // Match activeSelf even on nodes without renderers. Hide siblings before
            // enabling their parents, so a parent's activation cannot reveal them.
            for(int i=0;i<campNodes.Length;i++)
                if(campNodes[i] && (nodes[i/8]&(1<<(i%8)))==0 && campNodes[i].gameObject.activeSelf)
                    campNodes[i].gameObject.SetActive(false);
            for(int i=campNodes.Length-1;i>=0;i--)
                if(campNodes[i] && (nodes[i/8]&(1<<(i%8)))!=0 && !campNodes[i].gameObject.activeSelf)
                    campNodes[i].gameObject.SetActive(true);
            pendingCampNodes=null;
        }
        for(var i=0;i<renderers.Length;i++)
        {
            var renderer=renderers[i];if(renderer==null || !buffers[i].Ready) continue;
            var pose=buffers[i].Sample(time);
            var transform=transforms[i];var first=!hasPresented[i];ref var last=ref presented[i];
            var rig=rigs[i];
            bool teleport=rig!=null && Vector3.SqrMagnitude(transform.position-pose.Position)>9;
            if(campNodes.Length==0 && pose.Visible && !renderer.gameObject.activeInHierarchy)
                for(var node=transform;node!=null && !renderer.gameObject.activeInHierarchy;node=node.parent) node.gameObject.SetActive(true);
            var poseChanged=first || !last.Position.Equals(pose.Position) || !last.Rotation.Equals(pose.Rotation);
            if(!poseChanged)
            {
                // A native parent can move independently of this renderer's last world pose.
                transform.GetPositionAndRotation(out var position,out var rotation);
                poseChanged=position!=pose.Position || !rotation.Equals(pose.Rotation) && Quaternion.Angle(rotation,pose.Rotation)>.01f;
            }
            if(poseChanged) transform.SetPositionAndRotation(pose.Position,pose.Rotation);
            bool scaleChanged=first || !last.Scale.Equals(pose.Scale) || transform.localScale!=pose.Scale;
            if(scaleChanged) transform.localScale=pose.Scale;
            if(first || last.Visible!=pose.Visible || renderer.enabled!=pose.Visible) renderer.enabled=pose.Visible;
            if(rig!=null && rig.skeletonDataAsset && rig.Skeleton!=null && rig.AnimationState!=null)
            {
                var state=rigPresentation[i]!;
                ref var applied=ref state.Pose;
                bool switched=!applied.Visible || applied.AnimationId!=pose.AnimationId;
                if(pose.Visible && (switched || teleport || network.World.InCamera(renderer)))
                {
                    var track=rig.AnimationState.GetCurrent(0);
                    // Disabling a parent can clear Spine's tracks even if
                    // the two network samples straddling it have the same clip.
                    if(pose.AnimationId!=0 && track?.Animation?.Name!=animations[i][pose.AnimationId]) switched=true;
                    if(switched)
                    {
                        rig.AnimationState.ClearTracks();
                        rig.Skeleton.SetToSetupPose();
                        track=null;
                        if(pose.AnimationId!=0)
                        {
                            track=rig.AnimationState.SetAnimation(0,animations[i][pose.AnimationId],pose.Loop);
                            track.MixDuration=0;
                        }
                    }
                    var animationTime=pose.AnimationTime;
                    var duration=track?.Animation?.Duration??0;
                    if(duration>0) animationTime=pose.Loop?animationTime%duration:Mathf.Min(animationTime,duration);
                    bool reset=teleport || state.Culled || !applied.Visible;
                    if(switched || reset || applied.Loop!=pose.Loop || applied.Color!=pose.Color || WorldReplication.FacingChanged(last,pose) ||
                        WorldReplication.AnimationFrameChanged(applied.AnimationTime,animationTime,duration,pose.Loop) ||
                        (poseChanged || scaleChanged) && WorldReplication.HasActivePhysics(rig.Skeleton))
                    {
                        rig.Skeleton.R=pose.Color.r;rig.Skeleton.G=pose.Color.g;rig.Skeleton.B=pose.Color.b;rig.Skeleton.A=pose.Color.a;
                        if(track!=null) {track.TrackTime=pose.AnimationTime;track.Loop=pose.Loop;}
                        if(reset) rig.ResetLastPositionAndRotation();
                        rig.Update(0);
                        if(reset) rig.Skeleton.UpdateWorldTransform(Spine.Skeleton.Physics.Reset);
                        rig.LateUpdateMesh();
                        applied=pose;applied.AnimationTime=animationTime;
                    }
                    state.Culled=false;
                    var tint=tintBlocks[i];
                    if(tint!=null)
                    {
                        var color=tintBuffers[i]!.Sample(time).Color;
                        renderer.GetPropertyBlock(tint);
                        if(state.Tint is not Color previous || !previous.Equals(color) || !tint.HasProperty(TintColor) || !tint.GetColor(TintColor).Equals(color))
                        {tint.SetColor(TintColor,color);renderer.SetPropertyBlock(tint);state.Tint=color;}
                    }
                }
                else if(!pose.Visible) applied.Visible=false;
                else state.Culled=true;
            }
            if(renderer is SpriteRenderer sprite)
            {
                if(first || !last.Color.Equals(pose.Color) || !sprite.color.Equals(pose.Color)) sprite.color=pose.Color;
                var received=receivedSprites[i]!;
                if(received.Buffer.Ready)
                {
                    var wanted=received.Buffer.SpriteAt(time);
                    // Two different situations used to share one branch: the host deliberately drawing
                    // nothing (empty name) and a name whose asset has not loaded into this process yet.
                    // Treating the first as "not preloaded" threw every frame; treating the second as a
                    // plain assignment kept whatever image the renderer already had. They are now
                    // handled separately and the applied name only advances once the image really is
                    // the wanted one.
                    if(wanted.Length==0)
                    {
                        if(received.Applied.Length!=0 || sprite.sprite!=null) {sprite.sprite=null;received.Applied="";}
                    }
                    else if(wanted!=received.Applied || !sprite.sprite)
                    {
                        var asset=FindSprite(wanted);
                        if(asset!=null) {missingSprites.Remove(wanted);sprite.sprite=asset;received.Applied=wanted;}
                        else if(missingSprites.Add(wanted)) Plugin.Log.LogWarning("Scene sprite not loaded yet: "+wanted);
                    }
                }
            }
            last=pose;hasPresented[i]=true;
        }
    }
    internal static void RegisterSprite(Sprite? sprite,bool registerName=true)
    {
        if(sprite==null) return;
        var name=sprite.name;
        if(registerName) spriteAssets[name]=sprite;
        var texture=sprite.texture;
        if(texture) exactSpriteAssets[(name,texture.name)]=sprite;
    }

    // Preserve the legacy name-only fallback (including its last enumerated match) for
    // replication packets that do not carry a texture identity.
    internal static Sprite? FindSprite(string name)
    {
        if(spriteAssets.TryGetValue(name,out var asset) && asset!=null) return asset;
        var now=Time.realtimeSinceStartup;
        if(now<nextSpriteLookup) return null;
        nextSpriteLookup=now+1f;
        foreach(var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
            if(sprite!=null) spriteAssets[sprite.name]=sprite;
        return spriteAssets.TryGetValue(name,out asset)?asset:null;
    }

    internal static Sprite? FindSprite(string name,string texture)
    {
        if(exactSpriteAssets.TryGetValue((name,texture),out var asset) && asset!=null) return asset;
        // An exact dialogue miss is a packet error, not a visual that can retry next frame.
        // Check on demand even during the name-only cooldown, without changing its index.
        foreach(var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
            if(sprite!=null && sprite.name==name && sprite.texture is { } source && source && source.name==texture)
            {
                exactSpriteAssets[(name,texture)]=sprite;
                return sprite;
            }
        return null;
    }

    internal static void ClearExactSpriteIndex()=>exactSpriteAssets.Clear();

    private static void ClearSpriteIndex()
    {spriteAssets.Clear();ClearExactSpriteIndex();nextSpriteLookup=0;}
    internal static float PositionError
    {
        get {var error=0f;for(var i=0;i<hasPresented.Length;i++) if(renderers[i]!=null && hasPresented[i]) error=Mathf.Max(error,Vector3.Distance(transforms[i].position,presented[i].Position));return error;}
    }
    private static uint Packed(Color32 color)=>(uint)(color.r|color.g<<8|color.b<<16|color.a<<24);
    private static void Put(NetDataWriter w,Vector3 value) {w.Put(value.x);w.Put(value.y);w.Put(value.z);}
    private static Vector3 Vector(NetDataReader r)=>new Vector3(Protocol.Float(r),Protocol.Float(r),Protocol.Float(r));
    internal static bool Synchronized=>synchronized;
#if THOIFNET_TEST
    internal static Renderer[] CampRenderers=>renderers;
    internal static Transform[] CampNodes=>campNodes;
#endif
    // Again retains the loaded scene, so sceneLoaded will not register its native renderers a second time.
    internal static void Retry()
    {
        foreach(var buffer in buffers) buffer.Clear();
        foreach(var buffer in tintBuffers) buffer?.Clear();
        for(int i=0;i<receivedSprites.Length;i++)
        {
            if(receivedSprites[i] is not { } sprite) continue;
            sprite.Buffer.Clear();
            sprite.Tick=0;
            // Again can replace the native image. Keep an existing match
            // on this renderer when several textures share a sprite name.
            var asset=renderers[i] is SpriteRenderer renderer && renderer ? renderer.sprite : null;
            sprite.Applied=asset!=null?asset.name:"";
        }
        foreach(var sprite in sentSprites)
            if(sprite!=null) {sprite.Asset=null;sprite.Name=null;}
        foreach(var rig in rigPresentation)
            if(rig!=null) {rig.Pose=default;rig.Culled=false;rig.Tint=null;}
        Array.Clear(ticks,0,ticks.Length);
        Array.Clear(hasPresented,0,hasPresented.Length);
        Array.Clear(lampTicks,0,lampTicks.Length);
        revision=0; synchronized=false;
        campNodesSent=false;pendingCampNodes=null;
    }
    internal static void Clear()
    {
        renderers=Array.Empty<Renderer>();tintBlocks=Array.Empty<MaterialPropertyBlock?>();tintBuffers=Array.Empty<PoseBuffer?>();rigs=Array.Empty<SkeletonAnimation?>();animations=Array.Empty<SkeletonAnimationIndex>();lights=Array.Empty<Light2D>();buffers=Array.Empty<PoseBuffer>();ticks=Array.Empty<uint>();presented=Array.Empty<RenderPose>();
        hasPresented=Array.Empty<bool>();transforms=Array.Empty<Transform>();Array.Clear(spriteBatch,0,spriteBatch.Length);
        rigPresentation=Array.Empty<RigPresentation?>();sentPoses=Array.Empty<EnvironmentPose>();
        // The previous round's sprite names, ticks and warn-once set say nothing about the next scene:
        // leaving them behind made the first sprite of a new round look "already applied" and kept a
        // recycled scene image on screen.
        sentSprites=Array.Empty<SentSprite?>();receivedSprites=Array.Empty<ReceivedSprite?>();
        ClearSpriteIndex();missingSprites.Clear();
        campNodes=Array.Empty<Transform>();sentCampNodes=campNodeSample=Array.Empty<byte>();
        campNodesSent=false;pendingCampNodes=null;
        sentLamps=Array.Empty<Vector4>();lampTicks=Array.Empty<uint>();
        revision=0;synchronized=false;CoopHud.Clear();
    }
}
