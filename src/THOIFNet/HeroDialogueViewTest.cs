#if THOIFNET_TEST
using System;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal static partial class HeroDialogueView
{
    internal static void CheckPresentationCache()
    {
        static void Check(bool ok,string label)
        {
            if(!ok) throw new InvalidOperationException("B10: "+label);
        }
        static RectTransform Rect(string name,RectTransform? parent=null)
        {
            var node=(RectTransform)new GameObject(name,typeof(RectTransform)).transform;
            if(parent) node.SetParent(parent,false);
            return node;
        }

        var source=Rect("Source");
        var mirror=Rect("Mirror");
        try
        {
            var left=Rect("Left",source).gameObject.AddComponent<Text>();
            var right=Rect("Right",source).gameObject.AddComponent<Text>();
            var first=Rect("First",mirror).gameObject.AddComponent<Text>();
            var second=Rect("Second",mirror).gameObject.AddComponent<Text>();
            var clone=Rect("Socket(Clone)",mirror).gameObject.AddComponent<Text>();
            left.text="左";left.enabled=false;left.color=new Color32(30,40,50,60);
            right.text="右";clone.text="本地";

            var hostLayout=new Layout();
            var guestLayout=new Layout();
            var assets=new System.Collections.Generic.Dictionary<Image,string>();
            uint sequence=0;
            int Apply(bool animate=false,bool baseline=true)
            {
                var bytes=new NetDataWriter();
                hostLayout.Refresh(source);
                hostLayout.WriteChanges(bytes,baseline,assets);
                var reader=new NetDataReader(bytes.CopyData());
                guestLayout.Refresh(mirror);
                guestLayout.ReadChanges(reader);
                Check(reader.AvailableBytes==0,"layout consumes exactly the native nodes");
                var length=bytes.Length;
                bytes.Reset();
                hostLayout.WriteMotion(bytes,0,int.MaxValue,refresh:true);
                if(!animate)
                    foreach(var node in mirror.GetComponentsInChildren<RectTransform>(true))
                        if(nodes.TryGetValue(node,out var view)) view.LastMotion=null;
                guestLayout.ReadMotion(new NetDataReader(bytes.CopyData()),1,1,++sequence);
                return length;
            }

            Apply();
            Check(first.text=="左" && !first.enabled && first.color.Equals(left.color) &&
                second.text=="右" && clone.text=="本地","native graphics are mirrored and local clones excluded");
            Check(Apply(baseline:false)==0,"unchanged dialogue emits no node properties");
            var original=left.text;
            left.text="差量";
            Check(Apply(baseline:false)>0 && first.text==left.text && second.text==right.text,
                "only the changed text needs a delta");
            left.text=original;
            Apply(baseline:false);
            mirror.hasChanged=false;
            Apply();
            Check(!mirror.hasChanged,"unchanged layout does not rewrite the transform");

            second.transform.SetSiblingIndex(0);
            Apply();
            Check(second.text=="左" && first.text=="右","cache refreshes for a same-count sibling reorder");
            mirror.gameObject.SetActive(false);
            Object.DestroyImmediate(second.gameObject);
            var replacement=Rect("Replacement",mirror).gameObject.AddComponent<Text>();
            replacement.transform.SetSiblingIndex(0);
            Apply();
            Check(replacement.text=="左" && first.text=="右","reactivation refreshes replaced children");

            var sourceLabel=source.gameObject.AddComponent<Text>();
            var mirrorLabel=mirror.gameObject.AddComponent<Text>();
            sourceLabel.text="替换结构";
            Apply();
            Check(mirrorLabel.text==sourceLabel.text,"adding a Graphic invalidates the component cache");

            var sourceGroup=source.gameObject.AddComponent<CanvasGroup>();
            sourceGroup.alpha=0;
            source.anchoredPosition=new Vector2(100,-60);
            source.localScale=new Vector3(2,2,1);
            source.localEulerAngles=new Vector3(0,0,40);
            Apply(animate:true);
            Check(mirror.anchoredPosition.Equals(Vector2.zero) && Opacity(mirror)==255,
                "visible nodes start motion without snapping");
            var start=motions[mirror].Start;
            PresentAt(start+HeroFixedView.SampleInterval*.5f);
            Check(Vector2.Distance(mirror.anchoredPosition,new Vector2(50,-30))<.01f &&
                Mathf.Abs(mirror.localScale.x-1.5f)<.001f && Mathf.Abs(mirror.localEulerAngles.z-20)<.01f &&
                Math.Abs(Opacity(mirror)-128)<=1,"position, scale, rotation and opacity interpolate");
            Apply(animate:true);
            Check(motions[mirror].Start==start,"repeating a motion target preserves interpolation");
            PresentAt(start+HeroFixedView.SampleInterval*2);
            Check(!motions.ContainsKey(mirror) && mirror.anchoredPosition.Equals(source.anchoredPosition) && Opacity(mirror)==0,
                "motion reaches the exact destination and settles");
            sourceGroup.alpha=1;
            Apply(animate:true);
            start=motions[mirror].Start;
            PresentAt(start+HeroFixedView.SampleInterval*.5f);
            Check(Math.Abs(Opacity(mirror)-128)<=1,"the same cached group also fades in");
            PresentAt(start+HeroFixedView.SampleInterval*2);
            Check(Opacity(mirror)==255,"fade-in restores full opacity");

            Object.DestroyImmediate(mirror.GetComponent<CanvasGroup>());
            var group=mirror.gameObject.AddComponent<CanvasGroup>();
            Alpha(mirror,.25f);
            Check(group.alpha==.25f && Opacity(mirror)==64,"replacing a CanvasGroup refreshes the alpha cache");
        }
        finally
        {
            motions.Remove(mirror);
            Object.Destroy(source.gameObject);
            Object.Destroy(mirror.gameObject);
        }
    }
}
#endif
