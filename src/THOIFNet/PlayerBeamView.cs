using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

// Native raycasts and damage run only on the host. The replica keeps the original
// particle hierarchy and applies root/world and child/local transforms separately.
internal sealed class PlayerBeamView
{
    private static readonly AccessTools.FieldRef<PlayerJG,GameObject> hit=AccessTools.FieldRefAccess<PlayerJG,GameObject>("hitEffect");
    private readonly Transform?[] roots,controls;
    private readonly bool[] world;
    private readonly PlayerJG?[] beams;
    private readonly int owner;
    private readonly float[] lengthRates;
    private readonly AppliedControl[] applied;
    private struct AppliedControl
    {
        internal bool Valid,ActiveInHierarchy;
        internal Transform? Parent;
        internal Matrix4x4 ParentMatrix;
        internal RenderPose Pose;
        internal (Vector3 Position,int Direction,bool Dead,bool Movable) Anchor;
        internal Vector3 Offset,LocalPosition,LocalScale;
        internal Quaternion LocalRotation;
    }
    internal bool Controls(Transform node)=>Array.IndexOf(controls,node)>=0;
    internal int Count=>controls.Length;
    internal bool Active
    {
        get {foreach(var root in roots) if(root!=null && root.gameObject.activeInHierarchy) return true;return false;}
    }
    internal bool Local(Transform node)
    {
        foreach(var root in roots) if(root!=null && node!=root && node.IsChildOf(root)) return true;
        return false;
    }
    private PlayerBeamView(Transform?[] roots,Transform?[] controls,bool[] world,PlayerJG?[] beams,int owner) {this.roots=roots;this.controls=controls;this.world=world;this.beams=beams;this.owner=owner;lengthRates=beams.Select(b=>b!=null?b.ScaleRate:1).ToArray();applied=new AppliedControl[controls.Length];}
    internal static PlayerBeamView? Create(GameObject prefab,GameObject runtime,EntityKind kind,int owner,bool visualOnly=false)
    {
        if(kind!=EntityKind.Player && kind!=EntityKind.Equipment) return null;
        var beams=prefab.GetComponentsInChildren<PlayerJG>(true);
        if(beams.Length==0) return null;
        var roots=kind==EntityKind.Equipment?new[]{prefab.transform}:prefab.GetComponentsInChildren<PlayerLaserEmitter>(true).Where(e=>e.AllShow && e.BigLaserData.Parent!=null).Select(e=>e.BigLaserData.Parent).Distinct().ToArray();
        if(roots.Length==0) return null;
        var selected=new HashSet<Transform>(roots);
        foreach(var beam in beams)
        {
            var node=beam.transform;
            var root=Array.Find(roots,r=>node==r || node.IsChildOf(r));
            if(root==null) continue;
            while(node!=root) {selected.Add(node);node=node.parent;}
        }
        var controls=prefab.GetComponentsInChildren<Transform>(true).Where(selected.Contains).ToArray();
        // Native equipment can already have retired a branch before its first
        // snapshot. Keep the original slots instead of shifting sibling beams.
        Transform? Bind(Transform source) =>
            WorldReplication.TryCorresponding(source,prefab.transform,runtime.transform,out var target) ? target : null;
        var runtimeControls=controls.Select(Bind).ToArray();
        return new PlayerBeamView(roots.Select(Bind).ToArray(),runtimeControls,
            controls.Select(r=>Array.IndexOf(roots,r)>=0).ToArray(),(visualOnly?controls:runtimeControls).Select(r=>r!=null?r.GetComponent<PlayerJG>():null).ToArray(),owner);
    }
    internal BeamState Capture(int i)
    {
        var t=controls[i];
        // A wide beam can lose an individual child before its player is retired.
        // Keep the wire slot and explicitly turn it off on the guest.
        if(t==null) return new BeamState {Pose=Protocol.DefaultPose};
        var p=world[i]?t.position:t.localPosition;var r=world[i]?t.rotation:t.localRotation;var s=world[i]?t.lossyScale:t.localScale;
        var result=new BeamState {Pose=new SnapshotPose {X=p.x,Y=p.y,Z=p.z,Qx=r.x,Qy=r.y,Qz=r.z,Qw=r.w,ScaleX=s.x,ScaleY=s.y,ScaleZ=s.z,Color=uint.MaxValue,Flags=(byte)(t.gameObject.activeSelf?16:0)}};
        if(world[i] && owner==2 && ActorContexts.Actors.Count==2)
        {
            var actor=ActorContexts.Actors[1];
            if(actor.Root && actor.Player && t.IsChildOf(actor.Root.transform))
            {
                var origin=actor.Player.transform.position;
                result.Pose.X-=origin.x;
                result.Pose.Y-=origin.y;
                result.Pose.Z-=origin.z;
                result.Phase|=16;
            }
        }
        var beam=beams[i];
        if(beam!=null)
        {
            var effect=hit(beam);result.Phase|=(byte)((beam.ShowEffectSelf?1:0)|(beam.ShowEffectFZ?2:0)|(effect!=null?4:0)|(beam.Big?8:0));
            if(effect!=null) {var end=effect.transform.position;result.HitX=end.x;result.HitY=end.y;result.HitZ=end.z;}
        }
        return result;
    }
    internal void Invalidate()=>Array.Clear(applied,0,applied.Length);
    internal void Apply(int i,RenderPose pose,Vector3 offset,(Vector3 Position,int Direction,bool Dead,bool Movable) anchor)
    {
        var t=controls[i];
        if(t==null) return;
        var go=t.gameObject;var parent=t.parent;
        var parentMatrix=parent!=null?parent.localToWorldMatrix:Matrix4x4.identity;
        ref var last=ref applied[i];
        if(last.Valid && last.Parent==parent && last.ParentMatrix.Equals(parentMatrix) &&
           last.Pose.Position.Equals(pose.Position) && last.Pose.Rotation.Equals(pose.Rotation) &&
           last.Pose.Scale.Equals(pose.Scale) && last.Pose.ExtraPosition.Equals(pose.ExtraPosition) &&
           last.Pose.AnimationId==pose.AnimationId && last.Pose.Active==pose.Active &&
           last.Offset.Equals(offset) && last.Anchor.Position.Equals(anchor.Position) &&
           last.Anchor.Direction==anchor.Direction && last.Anchor.Dead==anchor.Dead && last.Anchor.Movable==anchor.Movable &&
           go.activeSelf==pose.Active && last.ActiveInHierarchy==go.activeInHierarchy)
        {
            t.GetLocalPositionAndRotation(out var position,out var rotation);
            if(last.LocalPosition.Equals(position) && last.LocalRotation.Equals(rotation) && last.LocalScale.Equals(t.localScale)) return;
        }

        if(world[i]) t.SetPositionAndRotation(pose.Position+offset+((pose.AnimationId&16)!=0?anchor.Position:Vector3.zero),pose.Rotation);
        else t.SetLocalPositionAndRotation(pose.Position,pose.Rotation);
        t.localScale=pose.Scale;
        if(!world[i] && owner==2 && (pose.AnimationId&4)!=0 && offset.sqrMagnitude>0)
        {
            var direction=pose.ExtraPosition-t.position;
            t.rotation=Quaternion.FromToRotation(t.TransformDirection(Vector3.left),direction)*t.rotation;
            var scale=t.localScale;scale.x=direction.magnitude*lengthRates[i];t.localScale=scale;
        }
        t.GetLocalPositionAndRotation(out var localPosition,out var localRotation);
        last=new AppliedControl {Valid=true,Parent=parent,ParentMatrix=parentMatrix,Pose=pose,Anchor=anchor,Offset=offset,
            LocalPosition=localPosition,LocalRotation=localRotation,LocalScale=t.localScale};
        if(go.activeSelf!=pose.Active) go.SetActive(pose.Active);
        last.ActiveInHierarchy=go.activeInHierarchy;
    }
    internal object Report(PoseBuffer[]? buffers,float time,Vector3 offset,Vector3 reference)=>controls.Select((t,i)=>
    {
        if(t==null) return (object)new {Index=i,Missing=true};
        var actual=world[i]?t.position:t.localPosition;
        var expected=buffers!=null?buffers[i].Sample(time):default;
        if(world[i]) expected.Position+=offset+((expected.AnimationId&16)!=0?reference:Vector3.zero);
        return new {Index=i,t.name,World=world[i],Owner=owner,Reference=reference.ToString("F5"),Prediction=offset.ToString("F5"),Bound=(expected.AnimationId&16)!=0,t.gameObject.activeInHierarchy,Position=actual.ToString("F5"),Rotation=(world[i]?t.eulerAngles:t.localEulerAngles).ToString("F5"),Scale=(world[i]?t.lossyScale:t.localScale).ToString("F5"),ExpectedPosition=buffers!=null?expected.Position.ToString("F5"):null,PositionError=buffers!=null?Vector3.Distance(actual,expected.Position):0,RotationError=buffers!=null?Quaternion.Angle(world[i]?t.rotation:t.localRotation,expected.Rotation):0,Phase=buffers!=null?expected.AnimationId:Capture(i).Phase,HitPoint=buffers!=null?expected.ExtraPosition.ToString("F5"):new Vector3(Capture(i).HitX,Capture(i).HitY,Capture(i).HitZ).ToString("F5"),Particles=t.GetComponents<ParticleSystem>().Select(p=>new{p.name,p.isPlaying,p.isEmitting,p.particleCount}).ToArray()};
    }).ToArray();
}
