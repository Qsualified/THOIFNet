using System;
using BepInEx.Configuration;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Spine.Unity;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.UI;

namespace THOIFNet;

internal static class PlayerMarkers
{
    private enum Markers { Off, Arrow, Tint, ArrowAndTint }
    private static ConfigEntry<Markers> mode=null!;
    private static readonly SkeletonAnimation?[] rigs=new SkeletonAnimation?[2];
    private static readonly Renderer?[] renderers=new Renderer?[2];
    private static readonly CanvasGroup[] markers=new CanvasGroup[2];
    private static readonly Sprite[] crystals=new Sprite[2];
    private static Canvas? overlay;
    private const float ArrowWidth=48;
    private const float ArrowHeight=28;
    private const float MarkerHeight=56;
    private static readonly string[] choices={"关闭","仅指示箭头","仅角色换色","箭头 + 换色"};
    private static readonly Dictionary<Texture,Task<Texture2D?>> tintedAtlases=new();
    private static readonly Dictionary<Material,Material> tintedMaterials=new();
    private static int generation;
    private static bool tintPending;
    private static SkeletonDataAsset? boundTint;

    internal static void Configure(ConfigFile config)
    {
        mode=config.Bind("Visuals","PlayerMarkers",Markers.ArrowAndTint,"Local P1/P2 indicators");
        mode.SettingChanged+=(_,_)=>ApplyTint();
    }
    internal static void Options()
    {
        GUILayout.Label("P1 / P2 视觉标识");
        mode.Value=(Markers)GUILayout.SelectionGrid((int)mode.Value,choices,2);
    }
    internal static void Bind(int actor,SkeletonAnimation rig)
    {
        rigs[actor-1]=rig;
        renderers[actor-1]=rig.GetComponent<Renderer>();
        if(actor==2) ApplyTint();
#if THOIFNET_TEST
        BattleOpeningTest.Bind(actor,rig);
#endif
    }

    internal static async Task Prewarm(string path)
    {
        if((mode.Value&Markers.Tint)==0)
        {
            if((mode.Value&Markers.Arrow)!=0) PrepareCrystals();
            return;
        }
        var current=generation;
        var load=EquipmentVisuals.BeginPrefabLoad(path);
        try
        {
            await load.Task;
            if(current==generation) await Prewarm(EquipmentVisuals.LoadedPrefab(path,load));
        }
        finally {Addressables.Release(load);}
    }

    internal static async Task Prewarm(GameObject player)
    {
        if((mode.Value&Markers.Arrow)!=0) PrepareCrystals();
        if((mode.Value&Markers.Tint)==0) return;
        var actor=player.GetComponentInChildren<Player>(true);
        var skeletons=new[]{actor.NormalAnim,actor.ChickenAnim}
            .Concat(player.GetComponentsInChildren<PlayerSpine>(true).Select(spine=>spine.Anim.skeletonDataAsset));
        var materials=skeletons.Where(data=>data).Distinct().SelectMany(data=>data.atlasAssets)
            .Distinct().SelectMany(atlas=>atlas.Materials).Distinct().ToArray();
        var current=generation;
        var work=new List<Task<Texture2D?>>();
        foreach(var source in materials.Select(material=>material.mainTexture).Distinct())
        {
            work.Add(WarmAtlas(source));
            await Task.Yield();
            if(current!=generation) return;
        }
        await Task.WhenAll(work);
        if(current!=generation) return;
        foreach(var material in materials) PrepareMaterial(material);
    }

    private static Task<Texture2D?> WarmAtlas(Texture source)
    {
        if(!tintedAtlases.TryGetValue(source,out var work)) tintedAtlases.Add(source,work=TintAtlas(source,generation));
        return work;
    }

    private static bool PrepareMaterial(Material material)
    {
        if(tintedMaterials.ContainsKey(material)) return true;
        var work=WarmAtlas(material.mainTexture);
        if(!work.IsCompleted) return false;
        var texture=work.GetAwaiter().GetResult()!;
        tintedMaterials.Add(material,new Material(material) {name=material.name+" (P2)",mainTexture=texture,hideFlags=HideFlags.DontUnloadUnusedAsset});
        return true;
    }

    private static void ApplyTint()
    {
        tintPending=false;
        var rig=rigs[1];
        if(!rig) return;
        boundTint=rig!.skeletonDataAsset;
        var enabled=(mode.Value&Markers.Tint)!=0;
        foreach(var atlas in boundTint.atlasAssets)
        foreach(var material in atlas.Materials)
        {
            if(!enabled) rig.CustomMaterialOverride.Remove(material);
            else if(!PrepareMaterial(material)) tintPending=true;
        }
        if(enabled && !tintPending)
            foreach(var atlas in boundTint.atlasAssets)
            foreach(var material in atlas.Materials) rig.CustomMaterialOverride[material]=tintedMaterials[material];
    }

    private static async Task<Texture2D?> TintAtlas(Texture source,int current)
    {
        await Task.Yield();
        if(current!=generation || !source) return null;
        var linear=!source.isDataSRGB;
        int width=source.width,height=source.height;
        bool mip=source.mipmapCount>1;
        var label=source.name;
        var filter=source.filterMode;
        var wrapU=source.wrapModeU;var wrapV=source.wrapModeV;
        int anisotropy=source.anisoLevel;
        var linearProject=QualitySettings.activeColorSpace==ColorSpace.Linear;
        // Keep the native render target and ReadPixels conversion for exact color encoding.
        // Prewarm calls this during the load and staggers atlas captures across frames.
        var texture=new Texture2D(width,height,TextureFormat.RGBA32,mip,linear) {hideFlags=HideFlags.DontUnloadUnusedAsset};
        var target=RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGB32,
            linear?RenderTextureReadWrite.Linear:RenderTextureReadWrite.sRGB);
        var previous=RenderTexture.active;
        var srgbWrite=GL.sRGBWrite;
        try
        {
            Color32[] pixels;
            try
            {
                GL.sRGBWrite=!linear && linearProject;
                Graphics.Blit(source,target);
                RenderTexture.active=target;
                texture.ReadPixels(new Rect(0,0,width,height),0,0,false);
                pixels=texture.GetPixels32();
            }
            finally {RenderTexture.active=previous;GL.sRGBWrite=srgbWrite;RenderTexture.ReleaseTemporary(target);}
            await Task.Run(()=>Recolor(pixels,linear && linearProject));
            if(current!=generation) {UnityEngine.Object.Destroy(texture);return null;}
            texture.SetPixels32(pixels);
            texture.name=label+" (P2)";
            texture.filterMode=filter;
            texture.wrapModeU=wrapU;
            texture.wrapModeV=wrapV;
            texture.anisoLevel=anisotropy;
            texture.Apply(true,true);
            return texture;
        }
        catch
        {
            UnityEngine.Object.Destroy(texture);
            throw;
        }
    }

    private static void Recolor(Color32[] pixels,bool convertGamma)
    {
        for(int i=0;i<pixels.Length;i++)
        {
            var pixel=pixels[i];
            if(pixel.a==0 || pixel.b<=pixel.r) continue;
            Color original=pixel;
            var encoded=convertGamma?original.gamma:original;
            Color.RGBToHSV(encoded,out var hue,out var saturation,out var value);
            var weight=Mathf.SmoothStep(0,1,(hue-.43f)/.04f)*
                Mathf.SmoothStep(0,1,(.78f-hue)/.055f)*
                Mathf.SmoothStep(0,1,(saturation-.05f)/.09f)*
                Mathf.SmoothStep(0,1,(value-.19f)/.13f);
            if(weight==0) continue;
            var rose=Mathf.Lerp(.90f,.81f,Mathf.InverseLerp(.47f,.72f,hue));
            var color=Color.HSVToRGB(Mathf.Lerp(hue,rose,weight),saturation*(1-.22f*weight),value);
            if(convertGamma) color=color.linear;
            color.a=pixel.a/255f;
            pixels[i]=color;
        }
    }
    internal static void ClearBindings()
    {
        tintPending=false;boundTint=null;
        if(rigs[1])
            foreach(var material in tintedMaterials.Keys) rigs[1]!.CustomMaterialOverride.Remove(material);
        Array.Clear(rigs,0,rigs.Length);
        Array.Clear(renderers,0,renderers.Length);
    }

    internal static void Release()
    {
        generation++;
        ClearBindings();
        foreach(var material in tintedMaterials.Values) UnityEngine.Object.Destroy(material);
        foreach(var work in tintedAtlases.Values)
            if(work.IsCompletedSuccessfully) UnityEngine.Object.Destroy(work.Result);
        tintedMaterials.Clear();
        tintedAtlases.Clear();
        if(overlay) UnityEngine.Object.Destroy(overlay!.gameObject);
        overlay=null;
        Array.Clear(markers,0,markers.Length);
        for(int i=0;i<crystals.Length;i++)
        {
            if(!crystals[i]) continue;
            UnityEngine.Object.Destroy(crystals[i].texture);
            UnityEngine.Object.Destroy(crystals[i]);
        }
        Array.Clear(crystals,0,crystals.Length);
    }

    private static bool CanPresent()
    {
        if(!CoopSession.Active || CoopSession.Starting || CoopSession.Finished ||
            (mode.Value&Markers.Arrow)==0 || Plugin.Instance.Paused ||
            Plugin.Instance.GuestPausePreview || Plugin.Instance.LeavingRoom || RoundPresentation.Blocked || Time.timeScale==0)
            return false;
        if(CoopSession.Hero is HeroRun run)
        {
            if(run.Leaving || run.Trade.LocalPage!=TradePage.None || run.Trade.Awaiting ||
                run.Camp.Phase is not (CampPhase.Free or CampPhase.Fighting) ||
                (run.Level==-1 && (CoopSession.Host?HeroModePerformance.Performance || Player.IsPerformancing:run.FixedView.CampCameraLocked)))
                return false;
        }
        else if(!NetworkSession.Instance!.InBattle || CoopSession.Host && Player.IsPerformancing) return false;
        var modal=DynamicPanel.Instance;
        return !modal.ExistFrame && !modal.ExistTeaching && !modal.ExistTC && !PausePanel.Instance.gameObject.activeInHierarchy &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && !DialoguePanel.Instance.gameObject.activeInHierarchy;
    }

    internal static void Present()
    {
        if(tintPending || rigs[1] && rigs[1]!.skeletonDataAsset!=boundTint) ApplyTint();
        var camera=CanPresent()?Camera.main:null;
        if(!camera)
        {
            if(overlay) overlay!.enabled=false;
            return;
        }
        if(!overlay) overlay=CreateOverlay();
        var canvas=overlay!;
        var scale=Screen.height/1080f;
        canvas.scaleFactor=scale;
        canvas.enabled=true;
        var screenSize=new Vector2(Screen.width,Screen.height)/scale;
        var room=NetworkSession.Instance!;
        for(int i=0;i<2;i++)
        {
            var marker=markers[i];
            var dead=CoopSession.Host ? i>=ActorContexts.Actors.Count || ActorContexts.Actors[i].Dead : room.World.Dead[i];
            var renderer=renderers[i];
            if(dead || !renderer || !renderer!.enabled || !renderer.gameObject.activeInHierarchy)
            {
                marker.gameObject.SetActive(false);
                continue;
            }
            // On the guest this is the already predicted visual transform.
            var origin=rigs[i]!.transform.position;
            origin.y=renderer.bounds.max.y;
            var point=camera!.WorldToScreenPoint(origin);
            var breath=Mathf.Sin(Time.unscaledTime*2.8f+i);
            var tip=new Vector2(point.x,point.y)/scale+new Vector2(0,5+1.5f*breath);
            var visible=point.z>0 && tip.x>=ArrowWidth/2 && tip.x<=screenSize.x-ArrowWidth/2 &&
                tip.y>=0 && tip.y+MarkerHeight<=screenSize.y;
            marker.gameObject.SetActive(visible);
            if(!visible) continue;
            var local=i==(CoopSession.Host?0:1);
            marker.alpha=(local?.95f:.85f)+.02f*breath;
            ((RectTransform)marker.transform).anchoredPosition=tip;
        }
    }

    private static Canvas CreateOverlay()
    {
        var root=new GameObject("THOIFNet-PlayerMarkers",typeof(RectTransform),typeof(Canvas));
        UnityEngine.Object.DontDestroyOnLoad(root);
        var canvas=root.GetComponent<Canvas>();
        canvas.renderMode=RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder=-2; // Native panels sort at zero and the teammate HUD at -1.
        var font=DynamicPanel.Instance.NpcTip.font;
        PrepareCrystals();
        for(int i=0;i<markers.Length;i++)
        {
            var name=i==0?"P1":"P2";
            var ink=i==0?new Color32(18,40,65,255):new Color32(63,23,59,255);
            var body=new GameObject(name,typeof(RectTransform),typeof(CanvasGroup));
            var rect=(RectTransform)body.transform;
            rect.SetParent(root.transform,false);
            rect.anchorMin=rect.anchorMax=Vector2.zero;
            rect.pivot=new Vector2(.5f,0);
            rect.sizeDelta=new Vector2(ArrowWidth,MarkerHeight);
            markers[i]=body.GetComponent<CanvasGroup>();
            var arrow=new GameObject("Crystal",typeof(RectTransform),typeof(Image)).GetComponent<Image>();
            arrow.rectTransform.SetParent(rect,false);
            arrow.rectTransform.anchorMin=arrow.rectTransform.anchorMax=new Vector2(.5f,0);
            arrow.rectTransform.pivot=new Vector2(.5f,0);
            arrow.rectTransform.anchoredPosition=Vector2.zero;
            arrow.rectTransform.sizeDelta=new Vector2(ArrowWidth,ArrowHeight);
            arrow.raycastTarget=false;
            arrow.sprite=crystals[i];
            var label=new GameObject("Label",typeof(RectTransform),typeof(Text),typeof(Outline)).GetComponent<Text>();
            label.rectTransform.SetParent(rect,false);
            label.rectTransform.anchorMin=label.rectTransform.anchorMax=new Vector2(.5f,1);
            label.rectTransform.pivot=new Vector2(.5f,1);
            label.rectTransform.anchoredPosition=Vector2.zero;
            label.rectTransform.sizeDelta=new Vector2(ArrowWidth+8,MarkerHeight-ArrowHeight);
            label.font=font;
            label.fontSize=32;
            label.fontStyle=FontStyle.Bold;
            label.alignment=TextAnchor.MiddleCenter;
            label.verticalOverflow=VerticalWrapMode.Overflow;
            label.color=Color.white;
            label.raycastTarget=false;
            label.text=name;
            var outline=label.GetComponent<Outline>();
            outline.effectColor=ink;
            outline.effectDistance=new Vector2(1.6f,1.6f);
        }
        return canvas;
    }

    private const int CrystalWidth=(int)ArrowWidth*2,CrystalHeight=(int)ArrowHeight*2;
    private const int Samples=3,SampleWidth=CrystalWidth*Samples;

    private static void PrepareCrystals()
    {
        if(crystals[0]) return;
        byte[] shape=CrystalShape();
        crystals[0]=Crystal(shape,new Color32(18,40,65,255),new Color32(106,216,255,255));
        crystals[1]=Crystal(shape,new Color32(63,23,59,255),new Color32(255,140,224,255));
    }

    // A scanline intersects the outline and the round stroke of each edge in intervals.
    // Both colors reuse the same 3×3 sample coverage at twice the reference resolution.
    private static byte[] CrystalShape()
    {
        var contour=new[] {new Vector2(24,1),new Vector2(1,23),new Vector2(8,27),new Vector2(24,20),
            new Vector2(40,27),new Vector2(47,23)};
        var edges=new (Vector2 Start,Vector2 Delta,float Length)[contour.Length];
        for(int i=0;i<contour.Length;i++)
        {
            var delta=contour[(i+1)%contour.Length]-contour[i];
            edges[i]=(contour[i],delta,delta.magnitude);
        }
        var shape=new byte[SampleWidth*CrystalHeight*Samples];
        Span<byte> stroke=stackalloc byte[SampleWidth];
        var crosses=new float[contour.Length];
        for(int row=0;row<CrystalHeight*Samples;row++)
        {
            stroke.Clear();
            float y=(row+.5f)/6;
            int count=0;
            foreach(var (a,d,_) in edges)
                if((a.y>y)!=(a.y+d.y>y)) crosses[count++]=d.x*(y-a.y)/d.y+a.x;
            Array.Sort(crosses,0,count);
            if(count==0) continue;
            foreach(var (a,d,length) in edges) Stroke(stroke,y,a,d,length,3.8f,3);
            foreach(var (a,d,length) in edges) Stroke(stroke,y,a,d,length,2.5f,4);
            for(int i=0;i<count;i+=2)
            {
                int start=(int)Math.Ceiling(crosses[i]*6-.5f),end=(int)Math.Ceiling(crosses[i+1]*6-.5f);
                for(int x=start;x<end;x++)
                    shape[row*SampleWidth+x]=stroke[x]!=0?stroke[x]:(byte)((x+.5f)/6>24+(y-12)*.12f?2:1);
            }
        }
        return shape;
    }

    private static void Stroke(Span<byte> row,float y,Vector2 a,Vector2 delta,float length,float radius,byte color)
    {
        if(y<=Math.Min(a.y,a.y+delta.y)-radius || y>=Math.Max(a.y,a.y+delta.y)+radius) return;
        float dy=y-a.y;
        float center=a.x+delta.x*dy/delta.y;
        float half=radius*length/Math.Abs(delta.y);
        float start=a.x-delta.y*dy/delta.x,end=start+length*length/delta.x;
        FillStroke(row,Math.Max(center-half,Math.Min(start,end)),Math.Min(center+half,Math.Max(start,end)),color);
        float cap=radius*radius-dy*dy;
        if(cap>0)
        {
            var extent=MathF.Sqrt(cap);
            FillStroke(row,a.x-extent,a.x+extent,color);
        }
    }

    private static void FillStroke(Span<byte> row,float left,float right,byte color)
    {
        int start=Math.Max(0,(int)Math.Floor(left*6-.5f)+1);
        int end=Math.Min(row.Length,(int)Math.Ceiling(right*6-.5f));
        if(start<end) row.Slice(start,end-start).Fill(color);
    }

    private static Sprite Crystal(byte[] shape,Color ink,Color fill)
    {
        var texture=new Texture2D(CrystalWidth,CrystalHeight,TextureFormat.RGBA32,false) {
            name="THOIFNet crystal chevron",wrapMode=TextureWrapMode.Clamp,hideFlags=HideFlags.DontUnloadUnusedAsset
        };
        var palette=new[]{Color.clear,fill,Color.Lerp(fill,ink,.26f),Color.white,ink};
        var pixels=new Color32[CrystalWidth*CrystalHeight];
        for(int y=0;y<CrystalHeight;y++)
        for(int x=0;x<CrystalWidth;x++)
        {
            var color=Color.clear;
            for(int sy=0;sy<Samples;sy++)
            for(int sx=0;sx<Samples;sx++) color+=palette[shape[(y*Samples+sy)*SampleWidth+x*Samples+sx]];
            if(color.a>0) pixels[y*CrystalWidth+x]=new Color(color.r/color.a,color.g/color.a,color.b/color.a,color.a/9);
        }
        texture.SetPixels32(pixels);
        texture.Apply(false,true);
        var sprite=Sprite.Create(texture,new Rect(0,0,CrystalWidth,CrystalHeight),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect);
        sprite.hideFlags=HideFlags.DontUnloadUnusedAsset;
        return sprite;
    }
}
