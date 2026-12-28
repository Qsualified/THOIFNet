using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LiteNetLib.Utils;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Pose=(UnityEngine.Vector2 Position,UnityEngine.Vector3 Scale,float Angle,float Alpha);

namespace THOIFNet;

// TargetTool unregisters on disable. An event queued before a retry can run
// later, after the old speaker has gone but before its replacement registers.
[HarmonyPatch]
internal static class SceneTargetCommands
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(CameraFollow),"CameraFocus");
        yield return AccessTools.Method(typeof(GameManager),"TargetRoleMoveEvent");
        yield return AccessTools.Method(typeof(GameManager),"DesObj");
    }

    private static bool Prefix(MethodBase __originalMethod,object[] __0)
    {
        if(!CoopSession.Active) return true;
        if(__0.Length<2 || __0[1]?.ToString() is not string name) return false;
        if(__originalMethod.Name=="TargetRoleMoveEvent" && __0.Length<5) return false;
        // CameraFocus sets Performance before looking up the target. Skip the
        // command before that write, leaving any current tween undisturbed.
        EnumTargetId id=default;
        bool found=__originalMethod.DeclaringType==typeof(CameraFollow)
            ? __0.Length>=3 && DataMgr.TargetIdDic.TryGetValue(name,out id)
            : Enum.TryParse(name,out id);
        return found && EncounterTrackingTargets.CanTrack(TargetBuffer.TargetTransStack,id);
    }
}

// The game animates these same serialized portrait, bubble and option branches. The
// ordinary text box is the one extra prefab that DialogueMgr attaches to a speaker.
internal static partial class HeroDialogueView
{
    private static readonly ConditionalWeakTable<GameObject,string> frameKeys=new();

    private static bool CanShowExpression(string[] args,bool clear,bool followUp)
    {
        if(!CoopSession.Active) return true;
        if(args.Length<3 || !DataMgr.TargetIdDic.TryGetValue(args[1],out var id)) return false;
        bool live=EncounterTrackingTargets.CanTrack(TargetBuffer.TargetTransStack,id);
        if(args[2]=="0")
        {
            if(!DialoguePanel.Instance) return false;
            if(!clear) return live && Camera.main && args.Length>=7 && DataMgr.AssetPathDic.ContainsKey(args[3]);
            var icons=DialoguePanel.Instance.Emojs;
            icons.RemoveAll(icon=>!icon);
            // Native clear looks up the speaker even for screen-space icons.
            if(!live)
                foreach(var icon in icons)
                    if(icon.name==args[1]) icon.transform.localScale=Vector3.zero;
            return live;
        }
        if(!live || !TargetBuffer.TargetTransStack[id].Peek().TryGetComponent<TargetTool>(out var tool)) return false;
        var rig=tool.SpineAnim;
        if(!rig || !rig.skeletonDataAsset || rig.Skeleton==null || rig.state==null) return false;
        if(clear) return true;
        // Both managers set the player's eye attachment even for an NPC.
        var player=Player.Spine ? Player.Spine.Anim : null;
        return player && player!.skeletonDataAsset && player.Skeleton!=null &&
            args.Length>3 && rig.Skeleton.Data.FindAnimation(args[3])!=null &&
            (!followUp || args.Length<=4 || rig.Skeleton.Data.FindAnimation(args[4])!=null);
    }

    [HarmonyPatch(typeof(DialogueMgr),"ShowExpressionBubble")]
    private static class DialogueExpression
    {
        // default(UniTask) completes immediately, so the sentence can proceed.
        private static bool Prefix(string[] __0)=>CanShowExpression(__0,clear:false,followUp:true);
    }

    [HarmonyPatch]
    private static class CoroutineExpression
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(SayMgr),"ShowExpressionBubble");
            yield return AccessTools.Method(typeof(SayMgr),"ClearExpressionBubble");
            yield return AccessTools.Method(typeof(DialogueMgr),"ClearExpressionBubble");
        }

        private static bool Prefix(MethodBase __originalMethod,string[] __0,ref IEnumerator __result)
        {
            if(CanShowExpression(__0,__originalMethod.Name=="ClearExpressionBubble",followUp:false)) return true;
            __result=Array.Empty<object>().GetEnumerator();
            return false;
        }
    }

    [HarmonyPatch]
    private static class BubbleSpeaker
    {
        private static MethodBase TargetMethod()=>AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(DialogueMgr),"SayBubble"));

        private static bool Available(RowCfgDialogueBubble line)
        {
            if(!Camera.main || !DataMgr.TargetIdDic.TryGetValue(line.speakerName,out var id) ||
                !EncounterTrackingTargets.CanTrack(TargetBuffer.TargetTransStack,id) ||
                !DataMgr.TargetDataDic.ContainsKey(line.speakerName)) return false;
            if(!string.IsNullOrEmpty(line.frameName)) return line.frameName!="反" || Player.Instance;
            if(!Player.Instance) return false;
            if(id!=EnumTargetId.琪露诺) return true;
            var camp=BaseSingleTon<Rabi.IntermissionManager>.Instance;
            return camp._interactableObjectDict.TryGetValue(camp.CurInteractionNpc,out var npc) && npc;
        }

        private static bool Advance(bool skip,DialogueMgr manager,RowCfgDialogueBubble line)
        {
            if(!CoopSession.Active || !skip && Available(line)) return false;
            if(!manager || !manager.isActiveAndEnabled || !DialoguePanel.Instance ||
                !DialoguePanel.Instance.gameObject.activeInHierarchy) return true;
            // SayBubble hides a preceding regular frame and destroys it three
            // seconds later. Without CreateFrameBubble, NextScentence would
            // otherwise try to animate a bubble child on that regular frame.
            var frame=manager.DialogueFrame;
            if(!frame || !frame.transform.Find("对话框父物体/对话框")) manager.DialogueFrame=null;
            if(skip) return false;
            manager.StartCoroutine(manager.HandleEndEvents(line.endEvents,line.nextID,line));
            return true;
        }

        // Start events may retire the speaker. Check after those events and
        // before CreateFrameBubble. Skipping just the frame would leave the
        // typewriter reading a missing text node. Keep native choices and exits.
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,ILGenerator generator,MethodBase __originalMethod)
        {
            var skip=AccessTools.PropertyGetter(typeof(DialogueMgr),"m_Skip");
            var owner=AccessTools.Field(__originalMethod.DeclaringType,"<>4__this");
            var line=AccessTools.Field(__originalMethod.DeclaringType,"<currentSentence>5__2");
            foreach(var op in code)
            {
                yield return op;
                if(!op.Calls(skip)) continue;
                var resume=generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Dup);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld,owner);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld,line);
                yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(BubbleSpeaker),nameof(Advance)));
                yield return new CodeInstruction(OpCodes.Brfalse,resume);
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                yield return new CodeInstruction(OpCodes.Ret);
                var next=new CodeInstruction(OpCodes.Nop);
                ((IList)AccessTools.Field(typeof(CodeInstruction),"labels").GetValue(next)).Add(resume);
                yield return next;
            }
        }
    }

    [HarmonyPatch]
    private static class NativeFrameKey
    {
        private static MethodBase TargetMethod()=>AccessTools.Method(AccessTools.Method(typeof(DialogueMgr),"CreateFrame")
            .GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType,"MoveNext");

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code,MethodBase __originalMethod)
        {
            var frameName=AccessTools.Field(__originalMethod.DeclaringType,"<frameName>5__5");
            foreach(var instruction in code)
            {
                yield return instruction;
                if(instruction.operand is MethodInfo method && method.DeclaringType==typeof(UnityEngine.Object) &&
                    method.Name==nameof(UnityEngine.Object.Instantiate) && method.ReturnType==typeof(GameObject))
                {
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldfld,frameName);
                    yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(NativeFrameKey),nameof(Remember)));
                }
            }
        }

        private static void Remember(GameObject frame,string key)
        {
            if(CoopSession.Host && CoopSession.HeroInFlow!=null) frameKeys.Add(frame,key);
        }
    }
    // Different expression sheets contain sub-assets all named "2". Keep the lookup
    // key used by the native artist-authored row, independently of the sprite name.
    [HarmonyPatch(typeof(ImageEx),nameof(ImageEx.SetSpriteAsync))]
    private static class DialogueSpriteKey
    {
        private static void Prefix(Image image,string spritePath,bool fullPath)
        {
            if(!fullPath && image && CoopSession.Host && CoopSession.HeroInFlow is HeroRun run && DialoguePanel.Instance &&
                image.transform.IsChildOf(DialoguePanel.Instance.transform)) run.FixedView.DialogueAssets[image]=spritePath;
        }
    }
    private static readonly List<CanvasGroup> groups=new();
    // The mirrored panel, balloons and tutorial bodies have distinct lifetimes.
    // Weak per-transform entries avoid retaining any of them after replacement.
    private static readonly ConditionalWeakTable<Transform,PresentationNode> nodes=new();
    private static readonly Dictionary<RectTransform,(Pose From,Pose To,float Start)> motions=new();
    private static readonly List<RectTransform> settled=new();
    private const int PartCount=8;
    private static GameObject Part(DialoguePanel p,int i)=>i switch
    {
        0=>p.Mask.gameObject,1=>p.SpriteParent1,2=>p.SpriteParent2,3=>p.SpriteParent3,
        4=>p.Left,5=>p.Right,6=>p.SelectPanel.gameObject,_=>p.Tip
    };
    private static bool NativeChild(Transform t)=>t is RectTransform && !t.name.EndsWith("(Clone)",StringComparison.Ordinal) &&
        !t.TryGetComponent<TMP_SubMeshUI>(out _);

    private sealed partial class PresentationNode
    {
        internal readonly GameObject View;
        internal readonly List<CanvasGroup> Groups=new();
        internal Graphic? Graphic;
        private int componentCount=-1,childCount=-1;
        private HeroDialogueChildren? childrenChanged;
        private readonly List<RectTransform> children=new();

        internal PresentationNode(Transform node)=>View=node.gameObject;

        internal void RefreshComponents()
        {
            int count=View.GetComponentCount();
            if(count==componentCount && (ReferenceEquals(Graphic,null) || Graphic))
            {
                int i=0;
                while(i<Groups.Count && Groups[i]) i++;
                if(i==Groups.Count) return;
            }
            componentCount=count;
            View.TryGetComponent(out Graphic);
            View.GetComponents(Groups);
        }

        internal CanvasGroup AddGroup()
        {
            var group=View.AddComponent<CanvasGroup>();
            Groups.Add(group);
            componentCount++;
            return group;
        }

        internal int ChildrenVersion { get; private set; }

        internal List<RectTransform> Children(RectTransform parent)
        {
            // After cloning, only hierarchy edits (including TMP's generated nodes) alter child membership.
            int count=parent.childCount;
            if(count!=0 && !childrenChanged)
                childrenChanged=View.AddComponent<HeroDialogueChildren>();
            if(count==childCount && (!childrenChanged || !childrenChanged!.Changed)) return children;
            childCount=count;
            if(childrenChanged) childrenChanged!.Changed=false;
            int next=0;
            bool changed=false;
            for(int i=0;i<count;i++)
            {
                var child=parent.GetChild(i);
                if(!NativeChild(child)) continue;
                if(next==children.Count) {children.Add((RectTransform)child);changed=true;}
                else if(children[next]!=child) {children[next]=(RectTransform)child;changed=true;}
                next++;
            }
            if(next<children.Count) {children.RemoveRange(next,children.Count-next);changed=true;}
            if(changed) ChildrenVersion++;
            return children;
        }
    }

    internal static (GameObject? Frame,int Speaker) NativeBalloon(DialoguePanel page)
    {
        var balloon=DialogueMgr.Instance.DialogueFrame;
        var parent=balloon && balloon.activeInHierarchy?balloon.transform.parent:null;
        int speaker=parent==null?-1:parent==page.FrameParent1?0:parent==page.FrameParent2?1:parent==page.FrameParent3?2:-1;
        return speaker<0?(null,-1):(balloon,speaker);
    }

    internal static string BalloonKey(GameObject balloon)=>frameKeys.TryGetValue(balloon,out var key)
        ? key : throw new InvalidOperationException("原生对话框缺少资源键");

    internal static bool ReadBalloon(NetDataReader r,DialoguePanel page,ref GameObject? balloon)
    {
        Protocol.Require(r,1);
        int speaker=r.GetByte()-1;
        if(speaker<0) {HeroFixedView.Remove(balloon);balloon=null;return true;}
        if(speaker>2) throw new InvalidDataException("未知对话角色");
        string key=Protocol.ReadString(r,64);
        var parent=speaker==0?page.FrameParent1:speaker==1?page.FrameParent2:page.FrameParent3;
        if(!balloon || balloon!.name!=key+"(Clone)" || balloon.transform.parent!=parent)
        {
            if(!DataMgr.DialogueDatasDic.Values.Any(row=>!string.IsNullOrEmpty(row.frameName) && key.StartsWith(row.frameName,StringComparison.Ordinal) &&
                (key.Substring(row.frameName.Length) is "单行左" or "单行右" or "双行左" or "双行右")))
                throw new InvalidDataException("未知原生对话框 "+key);
            if(!CoopSession.RequireHeroFlow().FixedView.TryPrefab(key,out var prefab)) return false;
            HeroFixedView.Remove(balloon);
            balloon=CoopSession.RequireHeroFlow().FixedView.CreateTemplate(prefab,parent);
            balloon.name=key+"(Clone)";
        }
        return true;
    }

    internal sealed class Layout
    {
        private readonly List<(RectTransform Transform,PresentationNode View,int ChildrenVersion)> entries=new();
        private RectTransform? root;
        private GameObject? balloon;

        internal bool Refresh(DialoguePanel page,GameObject? frame)
        {
            var panel=(RectTransform)page.transform;
            if(panel==root && frame==balloon && !HierarchyChanged()) return false;
            Clear();
            root=panel;balloon=frame;
            for(int i=0;i<PartCount;i++) Add((RectTransform)Part(page,i).transform);
            if(frame) Add((RectTransform)frame!.transform);
            return true;
        }

        internal void Refresh(RectTransform singleRoot)
        {
            if(singleRoot==root && !HierarchyChanged()) return;
            Clear();root=singleRoot;Add(singleRoot);
        }

        private bool HierarchyChanged()
        {
            foreach(var (transform,view,version) in entries)
            {
                if(!transform) return true;
                view.Children(transform);
                if(view.ChildrenVersion!=version) return true;
            }
            return false;
        }

        private void Add(RectTransform transform)
        {
            var view=nodes.GetValue(transform,static t=>new PresentationNode(t));
            var children=view.Children(transform);
            if(entries.Count==BalloonPosition) throw new InvalidOperationException("对话节点超出协议上限");
            entries.Add((transform,view,view.ChildrenVersion));
            foreach(var child in children) Add(child);
        }

        internal void Clear()
        {
            entries.Clear();root=null;balloon=null;lastBalloonMotion=null;balloonMotion=default;
        }

        internal void WriteChanges(NetDataWriter w,bool baseline,Dictionary<Image,string> assets)
        {
            for(int i=0;i<entries.Count;i++)
            {
                var (transform,view,_)=entries[i];
                view.WriteChanges(w,transform,(ushort)i,baseline,assets);
            }
        }

        private (Vector2 Position,int Repeats) balloonMotion;
        private const ushort BalloonPosition=ushort.MaxValue-1;
        internal void ReadChanges(NetDataReader r)
        {
            while(r.AvailableBytes!=0)
            {
                Protocol.Require(r,2);
                int index=r.GetUShort();
                if(index>=entries.Count) throw new InvalidDataException("未知对话节点");
                var (transform,view,_)=entries[index];
                view.ReadChanges(r,transform);
            }
        }

        internal int WriteMotion(NetDataWriter w,int start,int limit,bool refresh)
        {
            // A chunk boundary has no effect on sampling or ordering of individual nodes.
            int i=start;
            for(;i<entries.Count && w.Length+Protocol.HeroNodeMotionSize<=limit;i++)
            {
                var (transform,view,_)=entries[i];
                if(!transform.gameObject.activeInHierarchy || !view.SampleMotion(transform,refresh)) continue;
                view.WriteMotion(w,(ushort)i);
            }
            if(i==entries.Count && balloon)
            {
                if(w.Length+Protocol.HeroNodeMotionSize>limit) return i;
                var position=(Vector2)root!.InverseTransformPoint(balloon!.transform.position);
                if(!position.Equals(balloonMotion.Position)) balloonMotion=(position,4);
                if(refresh || balloonMotion.Repeats>0)
                {
                    Protocol.WriteHeroNodeMotion(w,BalloonPosition,position.x,position.y,1,1,0,255,0);
                    if(balloonMotion.Repeats>0) balloonMotion.Repeats--;
                }
            }
            return i==entries.Count?-1:i;
        }

        private uint? lastBalloonMotion;
        internal void ReadMotion(NetDataReader r,uint layout,uint appliedLayout,uint sequence)
        {
            if(layout!=appliedLayout || appliedLayout==0)
            {
                r.SkipBytes(r.AvailableBytes);
                return;
            }
            while(r.AvailableBytes!=0)
            {
                var sample=Protocol.ReadHeroNodeMotion(r);
                if(sample.Index==BalloonPosition && balloon)
                {
                    if(!Protocol.AcceptHeroNodeMotion(layout,appliedLayout,sequence,lastBalloonMotion)) continue;
                    lastBalloonMotion=sequence;
                    var position=root!.TransformPoint(new Vector3(sample.X,sample.Y,0));
                    if(!balloon!.transform.position.Equals(position)) balloon.transform.position=position;
                    continue;
                }
                if(sample.Index>=entries.Count) throw new InvalidDataException("未知对话动画节点");
                var (transform,view,_)=entries[sample.Index];
                if(!Protocol.AcceptHeroNodeMotion(layout,appliedLayout,sequence,view.LastMotion)) continue;
                bool balloonRoot=balloon && transform==balloon!.transform;
                bool animate=view.LastMotion!=null && transform.gameObject.activeInHierarchy && !balloonRoot;
                var anchoredPosition=balloonRoot?transform.anchoredPosition:new Vector2(sample.X,sample.Y);
                view.LastMotion=sequence;
                view.ApplyMotion(transform,(anchoredPosition,new Vector3(sample.ScaleX,sample.ScaleY,1),
                    sample.Angle,sample.Alpha/255f),sample.Color,animate);
            }
        }
    }

    internal static byte Opacity(Transform t)
    {
        if(nodes.TryGetValue(t,out var node))
        {
            node.RefreshComponents();
            return Opacity(node.Groups);
        }
        t.GetComponents(groups);
        byte value=Opacity(groups);
        groups.Clear();
        return value;
    }
    private static byte Opacity(List<CanvasGroup> source)
    {
        float value=1;
        foreach(var group in source) value*=group.alpha;
        return (byte)Mathf.RoundToInt(value*255);
    }
    internal static void Alpha(Transform t,byte alpha)=>Alpha(t,alpha/255f);
    internal static void Alpha(Transform t,float alpha)
    {
        var node=nodes.GetValue(t,static transform=>new PresentationNode(transform));
        node.RefreshComponents();
        SetAlpha(node,alpha);
    }
    private static void SetAlpha(PresentationNode node,float alpha)
    {
        var source=node.Groups;
        if(source.Count==0)
        {
            if(alpha!=1) node.AddGroup().alpha=alpha;
        }
        else
        {
            if(source[0].alpha!=alpha) source[0].alpha=alpha;
            for(int i=1;i<source.Count;i++) if(source[i].alpha!=1) source[i].alpha=1;
        }
    }
    [Flags]
    private enum Property : byte { Active=1, Rect=2, Graphic=8, Content=16 }

    private sealed partial class PresentationNode
    {
        private bool active,captured;
        private (Vector2 Min,Vector2 Max,Vector2 Pivot,Vector2 Size) rect;
        private Pose pose;
        private bool graphicEnabled;
        private uint color;
        private int motionRepeats;
        internal uint? LastMotion;
        private (string Name,string Texture,string Key) content;
        private Sprite? sprite;

        internal void WriteChanges(NetDataWriter w,RectTransform t,ushort index,bool baseline,Dictionary<Image,string> assets)
        {
            bool on=t.gameObject.activeSelf;
            var changes=baseline || active!=on?Property.Active:0;
            active=on;
            if(t.gameObject.activeInHierarchy)
            {
                baseline|=!captured;
                captured=true;
                RefreshComponents();
                var nextRect=(t.anchorMin,t.anchorMax,t.pivot,t.sizeDelta);
                if(baseline || !rect.Equals(nextRect)) {rect=nextRect;changes|=Property.Rect;}
                if(Graphic is Graphic g)
                {
                    if(baseline || graphicEnabled!=g.enabled) {graphicEnabled=g.enabled;changes|=Property.Graphic;}
                    var nextContent=content;
                    if(g is Image img)
                    {
                        var nextSprite=img.sprite;
                        if(baseline || nextSprite!=sprite)
                        {
                            sprite=nextSprite;
                            nextContent.Name=sprite?sprite!.name:"";
                            nextContent.Texture=sprite?sprite!.texture.name:"";
                        }
                        nextContent.Key=assets.TryGetValue(img,out var source)?source:"";
                    }
                    else if(g is TMP_Text tmp) nextContent=(tmp.text??"","","");
                    else if(g is Text txt) nextContent=(txt.text??"","","");
                    if((g is Image or TMP_Text or Text) && (baseline || content!=nextContent))
                    {content=nextContent;changes|=Property.Content;}
                }
            }
            else captured=false;
            if(changes==0) return;
            w.Put(index);w.Put((byte)changes);
            if(changes.HasFlag(Property.Active)) w.Put(on);
            if(changes.HasFlag(Property.Rect))
            {
                w.Put(rect.Min.x);w.Put(rect.Min.y);w.Put(rect.Max.x);w.Put(rect.Max.y);
                w.Put(rect.Pivot.x);w.Put(rect.Pivot.y);w.Put(rect.Size.x);w.Put(rect.Size.y);
            }
            if(changes.HasFlag(Property.Graphic)) w.Put(graphicEnabled);
            if(changes.HasFlag(Property.Content))
            {
                w.Put(content.Name);
                if(Graphic is Image) {w.Put(content.Texture);w.Put(content.Key);}
            }
        }

        internal void ReadChanges(NetDataReader r,RectTransform t)
        {
            Protocol.Require(r,1);
            var changes=(Property)r.GetByte();
            if(changes==0 || (changes&~(Property.Active|Property.Rect|Property.Graphic|Property.Content))!=0)
                throw new InvalidDataException("未知对话属性");
            if(changes.HasFlag(Property.Active))
            {
                Protocol.Require(r,1);
                bool on=r.GetBool();
                if(on!=t.gameObject.activeSelf) t.gameObject.SetActive(on);
            }
            RefreshComponents();
            if(changes.HasFlag(Property.Rect))
            {
                var min=new Vector2(Protocol.Float(r),Protocol.Float(r));
                var max=new Vector2(Protocol.Float(r),Protocol.Float(r));
                var pivot=new Vector2(Protocol.Float(r),Protocol.Float(r));
                var size=new Vector2(Protocol.Float(r),Protocol.Float(r));
                if(!t.anchorMin.Equals(min)) t.anchorMin=min;
                if(!t.anchorMax.Equals(max)) t.anchorMax=max;
                if(!t.pivot.Equals(pivot)) t.pivot=pivot;
                if(!t.sizeDelta.Equals(size)) t.sizeDelta=size;
            }
            if(changes.HasFlag(Property.Graphic))
            {
                if(Graphic is not Graphic g) throw new InvalidDataException("未知对话图形");
                Protocol.Require(r,1);
                bool enabled=r.GetBool();
                if(g.enabled!=enabled) g.enabled=enabled;
            }
            if(changes.HasFlag(Property.Content)) ReadContent(r);
        }

        internal bool SampleMotion(RectTransform t,bool refresh)
        {
            Pose next=(t.anchoredPosition,t.localScale,t.localEulerAngles.z,Opacity(Groups)/255f);
            Color32 c=Graphic is Graphic g?g.color:default;
            uint nextColor=((uint)c.r<<24)|((uint)c.g<<16)|((uint)c.b<<8)|c.a;
            if(!pose.Equals(next) || color!=nextColor)
            {
                pose=next;color=nextColor;motionRepeats=4;
            }
            if(motionRepeats==0) return refresh;
            motionRepeats--;
            return true;
        }

        internal void WriteMotion(NetDataWriter w,ushort index)=>
            Protocol.WriteHeroNodeMotion(w,index,pose.Position.x,pose.Position.y,pose.Scale.x,pose.Scale.y,pose.Angle,
                (byte)Mathf.RoundToInt(pose.Alpha*255),color);

        internal void ApplyMotion(RectTransform t,Pose target,uint rgba,bool animate)
        {
            if(Graphic is Graphic g)
            {
                Color c=new Color32((byte)(rgba>>24),(byte)(rgba>>16),(byte)(rgba>>8),(byte)rgba);
                if(!g.color.Equals(c)) g.color=c;
            }
            if(!animate)
            {
                motions.Remove(t);
                SetPose(t,this,target);
            }
            else if(!motions.TryGetValue(t,out var motion) || motion.To!=target)
            {
                Pose current=(t.anchoredPosition,t.localScale,t.localEulerAngles.z,Opacity(Groups)/255f);
                if(current!=target) motions[t]=(current,target,Time.unscaledTime);
            }
        }

        private void ReadContent(NetDataReader r)
        {
            if(Graphic is Image img)
            {
                string sprite=Protocol.ReadString(r,128),texture=Protocol.ReadString(r,128),key=Protocol.ReadString(r,128);
                var keys=CoopSession.RequireHeroFlow().FixedView.DialogueAssets;
                if(sprite.Length==0) {keys.Remove(img);if(img.sprite) img.sprite=null;}
                else if(!img.sprite || img.sprite.name!=sprite || img.sprite.texture.name!=texture || key.Length!=0 && (!keys.TryGetValue(img,out var last) || last!=key))
                {
                    if(DataMgr.AssetPathDic.TryGetValue(key.Length!=0?key:sprite,out var path))
                    {
                        var assetKey=key.Length!=0?key:sprite;
                        if(!keys.TryGetValue(img,out var pending) || pending!=assetKey)
                        {
                            keys[img]=assetKey;
                            CoopSession.RequireHeroFlow().FixedView.SetSprite(img,path,assetKey);
                        }
                    }
                    else
                    {
                        // Some native frames select a numbered sub-sprite embedded in a texture.
                        keys.Remove(img);
                        var embedded=CoopSession.RequireHeroFlow().FixedView.EmbeddedSprite(sprite,texture);
                        if(img.sprite!=embedded) img.sprite=embedded;
                    }
                }
            }
            else if(Graphic is TMP_Text tmp)
            {
                var value=Protocol.ReadString(r,2048);
                if(tmp.text!=value) tmp.text=value;
            }
            else if(Graphic is Text txt)
            {
                var value=Protocol.ReadString(r,2048);
                if(txt.text!=value) txt.text=value;
            }
            else throw new InvalidDataException("未知对话素材");
        }
    }

    private static void SetPose(RectTransform t,PresentationNode node,Pose pose)
    {
        if(!t.anchoredPosition.Equals(pose.Position)) t.anchoredPosition=pose.Position;
        if(!t.localScale.Equals(pose.Scale)) t.localScale=pose.Scale;
        var orientation=Quaternion.Euler(0,0,pose.Angle);
        if(!t.localRotation.Equals(orientation)) t.localRotation=orientation;
        SetAlpha(node,pose.Alpha);
    }

    internal static void Present()=>PresentAt(Time.unscaledTime);

    private static void PresentAt(float now)
    {
        foreach(var (node,motion) in motions)
        {
            if(!node || !node.gameObject.activeInHierarchy) {settled.Add(node!);continue;}
            var view=nodes.GetValue(node,static transform=>new PresentationNode(transform));
            view.RefreshComponents();
            float t=Mathf.Clamp01((now-motion.Start)/HeroFixedView.SampleInterval);
            SetPose(node,view,(Vector2.Lerp(motion.From.Position,motion.To.Position,t),
                Vector3.Lerp(motion.From.Scale,motion.To.Scale,t),Mathf.LerpAngle(motion.From.Angle,motion.To.Angle,t),
                Mathf.Lerp(motion.From.Alpha,motion.To.Alpha,t)));
            if(t>=1f) settled.Add(node);
        }
        foreach(var node in settled) motions.Remove(node);
        settled.Clear();
    }

    internal static void ClearMotion()=>motions.Clear();
}

internal sealed class HeroDialogueChildren : MonoBehaviour
{
    internal bool Changed=true;
    private void OnEnable()=>Changed=true;
    private void OnTransformChildrenChanged()=>Changed=true;
}
