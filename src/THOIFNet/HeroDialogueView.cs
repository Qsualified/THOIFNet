using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using LiteNetLib.Utils;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace THOIFNet;

// The game animates these same serialized portrait, bubble and option branches. The
// ordinary text box is the one extra prefab that DialogueMgr attaches to a speaker.
internal static class HeroDialogueView
{
    // Different expression sheets contain sub-assets all named "2". Keep the lookup
    // key used by the native artist-authored row, independently of the sprite name.
    [HarmonyPatch(typeof(ImageEx),nameof(ImageEx.SetSpriteAsync))]
    private static class DialogueSpriteKey
    {
        private static void Prefix(Image image,string spritePath,bool fullPath)
        {
            if(!fullPath && image && CoopSession.Host && CoopSession.Hero is HeroRun run && DialoguePanel.Instance &&
                image.transform.IsChildOf(DialoguePanel.Instance.transform)) run.FixedView.DialogueAssets[image]=spritePath;
        }
    }
    private static readonly List<CanvasGroup> groups=new();
    private const int PartCount=8;
    private static GameObject Part(DialoguePanel p,int i)=>i switch
    {
        0=>p.Mask.gameObject,1=>p.SpriteParent1,2=>p.SpriteParent2,3=>p.SpriteParent3,
        4=>p.Left,5=>p.Right,6=>p.SelectPanel.gameObject,_=>p.Tip
    };
    private static bool NativeChild(Transform t)=>t is RectTransform && !t.name.EndsWith("(Clone)",StringComparison.Ordinal) &&
        !t.TryGetComponent<TMP_SubMeshUI>(out _);
    internal static void Write(NetDataWriter w,DialoguePanel page)
    {
        for(var i=0;i<PartCount;i++) WriteNode(w,(RectTransform)Part(page,i).transform);
        var balloon=DialogueMgr.Instance.DialogueFrame;
        var parent=balloon && balloon.activeInHierarchy?balloon.transform.parent:null;
        int speaker=parent==null?-1:parent==page.FrameParent1?0:parent==page.FrameParent2?1:parent==page.FrameParent3?2:-1;
        w.Put((byte)(speaker+1));
        if(speaker<0) return;
        var fixedView=CoopSession.Hero!.FixedView;
        var instanceName=balloon!.name;
        if(!fixedView.FrameKeys.TryGetValue(instanceName,out var key))
        {
            var candidates=DataMgr.DialogueDatasDic.Values.Select(row=>row.frameName).Where(n=>!string.IsNullOrEmpty(n)).Distinct()
                .SelectMany(n=>new[]{n+"单行左",n+"单行右",n+"双行左",n+"双行右"}).Where(DataMgr.AssetPathDic.ContainsKey);
            key=candidates.First(candidate=>fixedView.Prefab(candidate).name+"(Clone)"==instanceName);
            fixedView.FrameKeys[instanceName]=key;
        }
        w.Put(key);
        WriteNode(w,(RectTransform)balloon.transform);
        // The native speaker socket follows the portrait outside the balloon hierarchy.
        var position=page.transform.InverseTransformPoint(balloon.transform.position);
        w.Put(position.x);w.Put(position.y);
    }
    internal static void Read(NetDataReader r,DialoguePanel page,ref GameObject? balloon)
    {
        for(var i=0;i<PartCount;i++) ReadNode(r,(RectTransform)Part(page,i).transform);
        int speaker=r.GetByte()-1;
        if(speaker<0) {HeroFixedView.Remove(balloon);balloon=null;return;}
        if(speaker>2) throw new InvalidDataException("未知对话角色");
        string key=Protocol.ReadString(r,64);
        var parent=speaker==0?page.FrameParent1:speaker==1?page.FrameParent2:page.FrameParent3;
        if(!balloon || balloon!.name!=key+"(Clone)" || balloon.transform.parent!=parent)
        {
            if(!DataMgr.DialogueDatasDic.Values.Any(row=>!string.IsNullOrEmpty(row.frameName) && key.StartsWith(row.frameName,StringComparison.Ordinal) &&
                (key.Substring(row.frameName.Length) is "单行左" or "单行右" or "双行左" or "双行右")))
                throw new InvalidDataException("未知原生对话框 "+key);
            HeroFixedView.Remove(balloon);
            balloon=UnityEngine.Object.Instantiate(CoopSession.Hero!.FixedView.Prefab(key),parent,false);
            balloon.name=key+"(Clone)";
            HeroFixedView.Inert(balloon);
        }
        ReadNode(r,(RectTransform)balloon!.transform);
        balloon.transform.position=page.transform.TransformPoint(new Vector3(Protocol.Float(r),Protocol.Float(r),0));
    }

    internal static byte Opacity(Transform t)
    {
        float value=1;
        t.GetComponents(groups);
        foreach(var group in groups) value*=group.alpha;
        groups.Clear();
        return (byte)Mathf.RoundToInt(value*255);
    }
    internal static void Alpha(Transform t,byte alpha)
    {
        t.GetComponents(groups);
        if(groups.Count==0)
        {
            if(alpha!=255) t.gameObject.AddComponent<CanvasGroup>().alpha=alpha/255f;
        }
        else
        {
            groups[0].alpha=alpha/255f;
            for(int i=1;i<groups.Count;i++) groups[i].alpha=1;
        }
        groups.Clear();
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
                w.Put(CoopSession.Hero!.FixedView.DialogueAssets.TryGetValue(img,out var source)?source:"");
            }
            else if(g is TMP_Text tmp) w.Put(tmp.text??"");
            else if(g is Text txt) w.Put(txt.text??"");
        }
        for(var i=0;i<t.childCount;i++) {var child=t.GetChild(i);if(NativeChild(child)) WriteNode(w,(RectTransform)child);}
    }
    private static void ReadNode(NetDataReader r,RectTransform t)
    {
        Protocol.Require(r,1);
        bool on=r.GetBool();
        if(on!=t.gameObject.activeSelf) t.gameObject.SetActive(on);
        if(!on) return;
        t.anchorMin=new Vector2(Protocol.Float(r),Protocol.Float(r));
        t.anchorMax=new Vector2(Protocol.Float(r),Protocol.Float(r));
        t.pivot=new Vector2(Protocol.Float(r),Protocol.Float(r));
        t.anchoredPosition=new Vector2(Protocol.Float(r),Protocol.Float(r));
        t.sizeDelta=new Vector2(Protocol.Float(r),Protocol.Float(r));
        t.localScale=new Vector3(Protocol.Float(r),Protocol.Float(r),1);
        t.localRotation=Quaternion.Euler(0,0,Protocol.Float(r));Alpha(t,r.GetByte());
        if(t.TryGetComponent<Graphic>(out var g))
        {
            Protocol.Require(r,5);
            g.enabled=r.GetBool();g.color=new Color32(r.GetByte(),r.GetByte(),r.GetByte(),r.GetByte());
            if(g is Image img)
            {
                string sprite=Protocol.ReadString(r,128),texture=Protocol.ReadString(r,128),key=Protocol.ReadString(r,128);
                var keys=CoopSession.Hero!.FixedView.DialogueAssets;
                if(sprite.Length==0) img.sprite=null;
                else if(!img.sprite || img.sprite.name!=sprite || img.sprite.texture.name!=texture || key.Length!=0 && (!keys.TryGetValue(img,out var last) || last!=key))
                {
                    keys[img]=key;
                    if(DataMgr.AssetPathDic.TryGetValue(key.Length!=0?key:sprite,out var path))
                    {
                        img.sprite=CoopSession.Hero.FixedView.Sprite(path);
                    }
                    else
                    {
                        // Some native frames select a numbered sub-sprite embedded in a texture.
                        img.sprite=CoopSession.Hero.FixedView.EmbeddedSprite(sprite,texture);
                    }
                }
            }
            else if(g is TMP_Text tmp) tmp.text=Protocol.ReadString(r,2048);
            else if(g is Text txt) txt.text=Protocol.ReadString(r,2048);
        }
        for(var i=0;i<t.childCount;i++) {var child=t.GetChild(i);if(NativeChild(child)) ReadNode(r,(RectTransform)child);}
    }
}
