using System;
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

// The game animates these same serialized portrait, bubble and option branches. The
// ordinary text box is the one extra prefab that DialogueMgr attaches to a speaker.
internal static partial class HeroDialogueView
{
    private static readonly ConditionalWeakTable<GameObject,string> frameKeys=new();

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

    private sealed class PresentationNode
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

        internal List<RectTransform> Children(RectTransform parent)
        {
            // After cloning, only hierarchy edits (including TMP's generated nodes) alter child membership.
            int count=parent.childCount;
            if(count!=0 && !childrenChanged)
                childrenChanged=View.AddComponent<HeroDialogueChildren>();
            if(count==childCount && (!childrenChanged || !childrenChanged!.Changed)) return children;
            childCount=count;
            if(childrenChanged) childrenChanged!.Changed=false;
            children.Clear();
            for(int i=0;i<count;i++)
            {
                var child=parent.GetChild(i);
                if(NativeChild(child)) children.Add((RectTransform)child);
            }
            return children;
        }
    }

    internal static void Write(NetDataWriter w,DialoguePanel page)
    {
        for(var i=0;i<PartCount;i++) WriteNode(w,(RectTransform)Part(page,i).transform);
        var balloon=DialogueMgr.Instance.DialogueFrame;
        var parent=balloon && balloon.activeInHierarchy?balloon.transform.parent:null;
        int speaker=parent==null?-1:parent==page.FrameParent1?0:parent==page.FrameParent2?1:parent==page.FrameParent3?2:-1;
        w.Put((byte)(speaker+1));
        if(speaker<0) return;
        w.Put(frameKeys.TryGetValue(balloon!,out var key)?key:throw new InvalidOperationException("原生对话框缺少资源键"));
        WriteNode(w,(RectTransform)balloon!.transform);
        // The native speaker socket follows the portrait outside the balloon hierarchy.
        var position=page.transform.InverseTransformPoint(balloon.transform.position);
        w.Put(position.x);w.Put(position.y);
    }
    internal static bool Read(NetDataReader r,DialoguePanel page,ref GameObject? balloon)
    {
        for(var i=0;i<PartCount;i++) ReadNode(r,(RectTransform)Part(page,i).transform);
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
            balloon=UnityEngine.Object.Instantiate(prefab,parent,false);
            balloon.name=key+"(Clone)";
            HeroFixedView.Inert(balloon);
        }
        ReadNode(r,(RectTransform)balloon!.transform,animate:false);
        var transform=balloon.transform;
        var position=page.transform.TransformPoint(new Vector3(Protocol.Float(r),Protocol.Float(r),0));
        if(!transform.position.Equals(position)) transform.position=position;
        return true;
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
    private static void WriteNode(NetDataWriter w,RectTransform t)
    {
        w.Put(t.gameObject.activeSelf);
        if(!t.gameObject.activeSelf) return;
        w.Put(t.anchorMin.x);w.Put(t.anchorMin.y);w.Put(t.anchorMax.x);w.Put(t.anchorMax.y);
        w.Put(t.pivot.x);w.Put(t.pivot.y);w.Put(t.anchoredPosition.x);w.Put(t.anchoredPosition.y);w.Put(t.sizeDelta.x);w.Put(t.sizeDelta.y);
        w.Put(t.localScale.x);w.Put(t.localScale.y);w.Put(t.localEulerAngles.z);w.Put(Opacity(t));
        if(t.TryGetComponent<Graphic>(out var g))
        {
            w.Put(g.enabled);Color32 c=g.color;w.Put(c.r);w.Put(c.g);w.Put(c.b);w.Put(c.a);
            if(g is Image img)
            {
                w.Put(img.sprite ? img.sprite.name : "");w.Put(img.sprite ? img.sprite.texture.name : "");
                w.Put(CoopSession.RequireHeroFlow().FixedView.DialogueAssets.TryGetValue(img,out var source)?source:"");
            }
            else if(g is TMP_Text tmp) w.Put(tmp.text??"");
            else if(g is Text txt) w.Put(txt.text??"");
        }
        for(var i=0;i<t.childCount;i++) {var child=t.GetChild(i);if(NativeChild(child)) WriteNode(w,(RectTransform)child);}
    }
    private static void ReadNode(NetDataReader r,RectTransform t,bool animate=true)
    {
        Protocol.Require(r,1);
        bool visible=t.gameObject.activeInHierarchy;
        bool on=r.GetBool();
        if(on!=t.gameObject.activeSelf) t.gameObject.SetActive(on);
        if(!on) return;
        var node=nodes.GetValue(t,static transform=>new PresentationNode(transform));
        node.RefreshComponents();
        var min=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(!t.anchorMin.Equals(min)) t.anchorMin=min;
        var max=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(!t.anchorMax.Equals(max)) t.anchorMax=max;
        var pivot=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(!t.pivot.Equals(pivot)) t.pivot=pivot;
        var position=new Vector2(Protocol.Float(r),Protocol.Float(r));
        var size=new Vector2(Protocol.Float(r),Protocol.Float(r));
        if(!t.sizeDelta.Equals(size)) t.sizeDelta=size;
        Pose target=(position,new Vector3(Protocol.Float(r),Protocol.Float(r),1),Protocol.Float(r),r.GetByte()/255f);
        if(!visible || !animate)
        {
            motions.Remove(t);
            SetPose(t,node,target);
        }
        else if(!motions.TryGetValue(t,out var motion) || motion.To!=target)
        {
            Pose current=(t.anchoredPosition,t.localScale,t.localEulerAngles.z,Opacity(node.Groups)/255f);
            if(current!=target) motions[t]=(current,target,Time.unscaledTime);
        }
        if(node.Graphic is Graphic g)
        {
            Protocol.Require(r,5);
            bool enabled=r.GetBool();
            Color color=new Color32(r.GetByte(),r.GetByte(),r.GetByte(),r.GetByte());
            if(g.enabled!=enabled) g.enabled=enabled;
            if(!g.color.Equals(color)) g.color=color;
            if(g is Image img)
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
            else if(g is TMP_Text tmp)
            {
                var value=Protocol.ReadString(r,2048);
                if(tmp.text!=value) tmp.text=value;
            }
            else if(g is Text txt)
            {
                var value=Protocol.ReadString(r,2048);
                if(txt.text!=value) txt.text=value;
            }
        }
        foreach(var child in node.Children(t)) ReadNode(r,child);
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
