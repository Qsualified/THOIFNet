using System;
using BepInEx.Configuration;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Spine.Unity;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace THOIFNet;

internal static class PlayerMarkers
{
    private enum Markers { Off, Arrow, Tint, ArrowAndTint }
    private enum Palette { Sakura, Crimson, Amber, Emerald, Violet }
    private static ConfigEntry<bool> tint=null!,showArrows=null!,outline=null!;
    private static ConfigEntry<Palette> palette=null!;
    private static readonly string[] paletteKeys={"visual.sakura","visual.crimson","visual.amber","visual.emerald","visual.violet"};
    private static readonly float[] paletteHues={.865f,.985f,.105f,.36f,.755f};
    private static readonly Color32[] paletteColors={
        new(255,140,224,255),new(255,99,121,255),new(255,191,72,255),new(97,237,153,255),new(199,146,255,255)};
    internal static bool Tint {get=>tint.Value;set=>tint.Value=value;}
    internal static bool Arrows {get=>showArrows.Value;set=>showArrows.Value=value;}
    internal static bool OutlineEnabled {get=>outline.Value;set=>outline.Value=value;}
    internal static int ColorIndex {get=>(int)palette.Value;set=>palette.Value=(Palette)value;}
    private static readonly SkeletonAnimation?[] rigs=new SkeletonAnimation?[2];
    private static readonly Renderer?[] renderers=new Renderer?[2];
    private static readonly CanvasGroup[] markers=new CanvasGroup[2];
    private static readonly Image[] arrows=new Image[2];
    private static readonly Text[] names=new Text[2], waiting=new Text[2];
    private static readonly Sprite[] crystals=new Sprite[2];
    private static Canvas? overlay;
    private const float ArrowWidth=48;
    private const float ArrowHeight=28;
    private const float MarkerHeight=56;
    internal static Color PaletteColor=>paletteColors[ColorIndex];
    internal static string PaletteName=>CoopText.Get(paletteKeys[ColorIndex]);
    internal static void CyclePalette(int direction)=>ColorIndex=(ColorIndex+direction+paletteKeys.Length)%paletteKeys.Length;
    internal static void RecolorPortrait(Color32[] pixels,int colorIndex)=>Recolor(pixels,false,(Palette)colorIndex);
    internal static readonly string[] SettingKeys={"visual.tint","visual.palette","visual.arrows","visual.outline"};
    internal static string SettingLabel(int index)=>CoopText.Get(SettingKeys[index],CoopText.Get(index switch {
        0=>Tint?"visual.on":"visual.off",
        1=>paletteKeys[ColorIndex],
        2=>Arrows?"visual.on":"visual.off",
        _=>OutlineEnabled?"visual.on":"visual.off"
    }));
    internal static void ChangeSetting(int index)
    {
        switch(index)
        {
            case 0: Tint=!Tint;break;
            case 1: CyclePalette(1);break;
            case 2: Arrows=!Arrows;break;
            case 3: OutlineEnabled=!OutlineEnabled;break;
        }
    }
    private static readonly Dictionary<(Texture Source,Palette Palette),Task<Texture2D?>> tintedAtlases=new();
    private static readonly Dictionary<(Material Source,Palette Palette),Material> tintedMaterials=new();
    private static readonly Dictionary<Texture,Task<Color32[]>> sourceAtlases=new();
    private static readonly Dictionary<Texture,Task<Texture2D?>> masks=new();
    private static readonly PlayerOutline?[] outlines=new PlayerOutline?[2];
    private static int generation;
    private static bool tintPending;
    private static SkeletonDataAsset? boundTint;

    internal static void Configure(ConfigFile config)
    {
        var legacy=config.Bind("Visuals","PlayerMarkers",Markers.Arrow);
        tint=config.Bind("Visuals","P2Tint",false,"Recolor P2 locally");
        showArrows=config.Bind("Visuals","PlayerArrows",(legacy.Value&Markers.Arrow)!=0,"Show the P1 and P2 arrows locally");
        outline=config.Bind("Visuals","PlayerOutline",false,"Outline both players locally");
        palette=config.Bind("Visuals","P2Palette",Palette.Sakura,"P2 color for recoloring and outline");
        config.Remove(legacy.Definition);
        tint.SettingChanged+=(_,_)=>ApplyTint();
        palette.SettingChanged+=(_,_)=>ApplyTint();
    }
    internal static void Bind(int actor,SkeletonAnimation rig)
    {
        outlines[actor-1]?.Release();
        outlines[actor-1]=null;
        rigs[actor-1]=rig;
        renderers[actor-1]=rig.GetComponent<Renderer>();
        if(actor==2) ApplyTint();
#if THOIFNET_TEST
        BattleOpeningTest.Bind(actor,rig);
#endif
    }

    internal static async Task Prewarm(string path)
    {
        if(!Tint)
        {
            if(Arrows) PrepareCrystals();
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
        if(Arrows) PrepareCrystals();
        if(!Tint) return;
        var actor=player.GetComponentInChildren<Player>(true);
        var skeletons=new[]{actor.NormalAnim,actor.ChickenAnim}
            .Concat(player.GetComponentsInChildren<PlayerSpine>(true).Select(spine=>spine.Anim.skeletonDataAsset));
        var materials=skeletons.Where(data=>data).Distinct().SelectMany(data=>data.atlasAssets)
            .Distinct().SelectMany(atlas=>atlas.Materials).Distinct().ToArray();
        var current=generation;
        var color=palette.Value;
        var work=new List<Task<Texture2D?>>();
        foreach(var source in materials.Select(material=>material.mainTexture).Distinct())
        {
            work.Add(WarmAtlas(source,color));
            await Task.Yield();
            if(current!=generation) return;
        }
        await Task.WhenAll(work);
        if(current!=generation) return;
        foreach(var material in materials) PrepareMaterial(material,color);
    }

    private static Task<Texture2D?> WarmAtlas(Texture source,Palette color)
    {
        var key=(source,color);
        if(!tintedAtlases.TryGetValue(key,out var work) || work.IsFaulted || work.IsCanceled)
            tintedAtlases[key]=work=TintAtlas(source,generation,color);
        return work;
    }

    private static bool PrepareMaterial(Material material,Palette color)
    {
        var key=(material,color);
        if(tintedMaterials.ContainsKey(key)) return true;
        var work=WarmAtlas(material.mainTexture,color);
        if(!work.IsCompleted) return false;
        var texture=work.GetAwaiter().GetResult()!;
        tintedMaterials.Add(key,new Material(material) {name=material.name+" (P2 "+color+")",mainTexture=texture,hideFlags=HideFlags.DontUnloadUnusedAsset});
        return true;
    }

    private static void ApplyTint()
    {
        tintPending=false;
        var rig=rigs[1];
        if(!rig) return;
        boundTint=rig!.skeletonDataAsset;
        var enabled=Tint;
        var color=palette.Value;
        foreach(var atlas in boundTint.atlasAssets)
        foreach(var material in atlas.Materials)
        {
            if(!enabled) rig.CustomMaterialOverride.Remove(material);
            else if(!PrepareMaterial(material,color)) tintPending=true;
        }
        if(enabled && !tintPending)
            foreach(var atlas in boundTint.atlasAssets)
            foreach(var material in atlas.Materials) rig.CustomMaterialOverride[material]=tintedMaterials[(material,color)];
    }

    private static Task<Color32[]> SourcePixels(Texture source)
    {
        if(sourceAtlases.TryGetValue(source,out var cached) && !cached.IsFaulted && !cached.IsCanceled) return cached;
        var linear=!source.isDataSRGB;
        var target=RenderTexture.GetTemporary(source.width,source.height,0,RenderTextureFormat.ARGB32,
            linear?RenderTextureReadWrite.Linear:RenderTextureReadWrite.sRGB);
        var srgbWrite=GL.sRGBWrite;
        var completion=new TaskCompletionSource<Color32[]>();
        try
        {
            GL.sRGBWrite=!linear && QualitySettings.activeColorSpace==ColorSpace.Linear;
            Graphics.Blit(source,target);
            AsyncGPUReadback.Request(target,0,TextureFormat.RGBA32,request=>
            {
                RenderTexture.ReleaseTemporary(target);
                if(request.hasError) completion.SetException(new InvalidOperationException("Player atlas readback failed"));
                else completion.SetResult(request.GetData<Color32>().ToArray());
            });
        }
        finally {GL.sRGBWrite=srgbWrite;}
        sourceAtlases[source]=completion.Task;
        return completion.Task;
    }

    private static async Task<Texture2D?> TintAtlas(Texture source,int current,Palette color)
    {
        await Task.Yield();
        if(current!=generation) return null;
        var pixels=await SourcePixels(source);
        if(current!=generation) return null;
        bool linear=!source.isDataSRGB;
        bool convertGamma=linear && QualitySettings.activeColorSpace==ColorSpace.Linear;
        var recolored=await Task.Run(()=>
        {
            var copy=(Color32[])pixels.Clone();
            Recolor(copy,convertGamma,color);
            return copy;
        });
        return current==generation?Upload(source,recolored," (P2)",linear):null;
    }

    private static async Task<Texture2D?> OutlineAtlas(Texture source,int current)
    {
        var pixels=await SourcePixels(source);
        var mask=await Task.Run(()=>
        {
            var copy=new Color32[pixels.Length];
            for(int i=0;i<copy.Length;i++)
            {
                byte alpha=pixels[i].a;
                copy[i]=new Color32(alpha,alpha,alpha,alpha);
            }
            return copy;
        });
        return current==generation?Upload(source,mask," (outline)",true):null;
    }

    private static Texture2D Upload(Texture source,Color32[] pixels,string suffix,bool linear)
    {
        var texture=new Texture2D(source.width,source.height,TextureFormat.RGBA32,source.mipmapCount>1,linear) {
            hideFlags=HideFlags.DontUnloadUnusedAsset,name=source.name+suffix,filterMode=source.filterMode,
            wrapModeU=source.wrapModeU,wrapModeV=source.wrapModeV,anisoLevel=source.anisoLevel
        };
        texture.SetPixels32(pixels);
        texture.Apply(true,true);
        return texture;
    }

    private static void Recolor(Color32[] pixels,bool convertGamma,Palette colorIndex)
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
            var shifted=paletteHues[(int)colorIndex]+Mathf.Lerp(.045f,-.045f,Mathf.InverseLerp(.47f,.72f,hue));
            var color=Color.HSVToRGB(Mathf.Repeat(hue+Mathf.DeltaAngle(hue*360,shifted*360)*weight/360,1),
                saturation*(1-.22f*weight),value);
            if(convertGamma) color=color.linear;
            color.a=pixel.a/255f;
            pixels[i]=color;
        }
    }
    internal static void ClearBindings()
    {
        tintPending=false;boundTint=null;
        if(rigs[1])
            foreach(var material in tintedMaterials.Keys) rigs[1]!.CustomMaterialOverride.Remove(material.Source);
        Array.Clear(rigs,0,rigs.Length);
        Array.Clear(renderers,0,renderers.Length);
        foreach(var view in outlines) view?.Release();
        Array.Clear(outlines,0,outlines.Length);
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
        foreach(var work in masks.Values)
            if(work.IsCompletedSuccessfully) UnityEngine.Object.Destroy(work.Result);
        masks.Clear();
        sourceAtlases.Clear();
        if(overlay) UnityEngine.Object.Destroy(overlay!.gameObject);
        overlay=null;
        Array.Clear(markers,0,markers.Length);
        Array.Clear(arrows,0,arrows.Length);
        Array.Clear(names,0,names.Length);
        Array.Clear(waiting,0,waiting.Length);
        for(int i=0;i<crystals.Length;i++)
        {
            if(!crystals[i]) continue;
            UnityEngine.Object.Destroy(crystals[i].texture);
            UnityEngine.Object.Destroy(crystals[i]);
        }
        Array.Clear(crystals,0,crystals.Length);
    }

    private static bool CanPresent(bool showArrows,int waitMask)
    {
        if(!CoopSession.Active || CoopSession.Starting || CoopSession.Finished ||
            (!showArrows && waitMask==0) || Plugin.Instance.Paused ||
            Plugin.Instance.GuestPausePreview || Plugin.Instance.LeavingRoom || RoundPresentation.Blocked || Time.timeScale==0)
            return false;
        if(CoopSession.HeroInFlow is HeroRun run)
        {
            if(run.Leaving || run.Trade.LocalPage!=TradePage.None || run.Trade.Awaiting ||
                run.Camp.Phase is not (CampPhase.Free or CampPhase.Fighting) ||
                (run.Level==-1 && (CoopSession.Host?HeroModePerformance.Performance || Player.IsPerformancing:run.FixedView.CampCameraLocked)))
                return false;
        }
        // The local dual-actor test has a battle without a network session.
        else if(NetworkSession.Instance is {InBattle:false} || CoopSession.Host && Player.IsPerformancing) return false;
        var modal=DynamicPanel.Instance;
        return !modal.ExistFrame && !modal.ExistTeaching && !modal.ExistTC && !PausePanel.Instance.gameObject.activeInHierarchy &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && !DialoguePanel.Instance.gameObject.activeInHierarchy;
    }

    internal static void Present()
    {
        if(tintPending || rigs[1] && rigs[1]!.skeletonDataAsset!=boundTint) ApplyTint();
        if(OutlineEnabled)
        {
            var outlineCamera=Camera.main;
            for(int i=0;i<rigs.Length;i++)
                if(rigs[i] && renderers[i] is MeshRenderer source && outlineCamera)
                {
                    outlines[i]??=new PlayerOutline(rigs[i]!,source);
                    outlines[i]!.Present(outlineCamera,i==0?new Color32(106,216,255,255):paletteColors[ColorIndex]);
                }
        }
        else
            foreach(var view in outlines) view?.Hide();
        bool showArrows=Arrows;
        int waitMask=CoopSession.HeroInFlow is {Level:-1} hero?hero.Camp.Waiting:0;
        var camera=CanPresent(showArrows,waitMask)?Camera.main:null;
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
            bool showWaiting=(waitMask&(1<<i))!=0;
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
            float height=showWaiting?(showArrows?108:52):MarkerHeight;
            var visible=(showArrows || showWaiting) && point.z>0 && tip.x>=ArrowWidth/2 &&
                tip.x<=screenSize.x-ArrowWidth/2 && tip.y>=0 && tip.y+height<=screenSize.y;
            marker.gameObject.SetActive(visible);
            if(!visible) continue;
            arrows[i].enabled=names[i].enabled=showArrows;
            waiting[i].enabled=showWaiting;
            if(showWaiting)
            {
                waiting[i].text=CoopText.Get(CoopSession.RequireHeroFlow().Camp.CompassPending?"compass.waiting":"lobby.readyState");
                waiting[i].rectTransform.anchoredPosition=new Vector2(0,showArrows?51:-5);
            }
            var local=i==(CoopSession.Host?0:1);
            marker.alpha=(local?.95f:.85f)+.02f*breath;
            ((RectTransform)marker.transform).anchoredPosition=tip;
        }
    }

    private sealed class PlayerOutline
    {
        private static readonly Vector2[] directions={Vector2.up,Vector2.right,Vector2.down,Vector2.left};
        private readonly MeshRenderer source;
        private readonly MeshFilter mesh;
        private readonly GameObject root;
        private readonly MeshFilter[] copies=new MeshFilter[directions.Length];
        private readonly MeshRenderer[] rims=new MeshRenderer[directions.Length];
        private readonly List<Material> current=new(), applied=new(), ink=new();
        private readonly Dictionary<Material,Material> materials=new();
        private readonly MaterialPropertyBlock color=new();
        private Color appliedColor;

        internal PlayerOutline(SkeletonAnimation rig,MeshRenderer source)
        {
            this.source=source;
            mesh=rig.GetComponent<MeshFilter>();
            root=new GameObject("THOIFNet Character Outline");
            root.transform.SetParent(rig.transform,false);
            root.SetActive(false);
            for(int i=0;i<rims.Length;i++)
            {
                var copy=new GameObject("Outline",typeof(MeshFilter),typeof(MeshRenderer));
                copy.layer=rig.gameObject.layer;
                copy.transform.SetParent(root.transform,false);
                copies[i]=copy.GetComponent<MeshFilter>();
                rims[i]=copy.GetComponent<MeshRenderer>();
                rims[i].shadowCastingMode=ShadowCastingMode.Off;
                rims[i].receiveShadows=false;
            }
        }

        internal void Present(Camera camera,Color value)
        {
            if(!source.enabled || !source.gameObject.activeInHierarchy || !mesh.sharedMesh) {Hide();return;}
            source.GetSharedMaterials(current);
            if(!current.SequenceEqual(applied))
            {
                ink.Clear();
                foreach(var original in current)
                {
                    if(!materials.TryGetValue(original,out var rim))
                    {
                        var atlas=original.mainTexture;
                        foreach(var pair in tintedMaterials)
                            if(pair.Value==original) {atlas=pair.Key.Source.mainTexture;break;}
                        if(!masks.TryGetValue(atlas,out var work)) masks.Add(atlas,work=OutlineAtlas(atlas,generation));
                        if(!work.IsCompleted) {Hide();return;}
                        rim=new Material(original) {mainTexture=work.GetAwaiter().GetResult()};
                        materials.Add(original,rim);
                    }
                    ink.Add(rim);
                }
                foreach(var renderer in rims) renderer.SetSharedMaterials(ink);
                applied.Clear();
                applied.AddRange(current);
            }
            if(appliedColor!=value)
            {
                appliedColor=value;
                color.SetColor("_Color",value);
                foreach(var renderer in rims) renderer.SetPropertyBlock(color);
            }
            root.SetActive(true);
            float width=2*camera.orthographicSize/camera.pixelHeight*3.0f;
            for(int i=0;i<rims.Length;i++)
            {
                var rim=rims[i];
                copies[i].sharedMesh=mesh.sharedMesh;
                rim.sortingLayerID=source.sortingLayerID;
                rim.sortingOrder=source.sortingOrder-1;
                var offset=directions[i]*width;
                rim.transform.position=root.transform.position+camera.transform.right*offset.x+camera.transform.up*offset.y;
            }
        }

        internal void Hide()=>root.SetActive(false);
        internal void Release()
        {
            UnityEngine.Object.Destroy(root);
            foreach(var material in materials.Values) UnityEngine.Object.Destroy(material);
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
            arrows[i]=arrow;
            names[i]=label;
            var status=UnityEngine.Object.Instantiate(label,rect,false);
            status.name="Waiting";
            status.fontSize=36;
            status.rectTransform.sizeDelta=new Vector2(320,48);
            status.GetComponent<Outline>().effectDistance=new Vector2(2.2f,2.2f);
            status.enabled=false;
            waiting[i]=status;
        }
        return canvas;
    }

    private const int CrystalWidth=(int)ArrowWidth*2,CrystalHeight=(int)ArrowHeight*2;
    private const int Samples=3,SampleWidth=CrystalWidth*Samples;

    private static void PrepareCrystals()
    {
        if(crystals[0]) return;
        (crystals[0],crystals[1])=CreateCrystals();
    }

    private static (Sprite P1,Sprite P2) CreateCrystals()
    {
        var pixels=RasterizeCrystals();
        return (UploadCrystal(pixels.P1),UploadCrystal(pixels.P2));
    }

    internal static (Color32[] P1,Color32[] P2) RasterizeCrystals()
    {
        var shape=CrystalShape();
        return (CrystalPixels(shape,new Color32(18,40,65,255),new Color32(106,216,255,255)),
            CrystalPixels(shape,new Color32(63,23,59,255),new Color32(255,140,224,255)));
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

    private static Color32[] CrystalPixels(byte[] shape,Color ink,Color fill)
    {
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
        return pixels;
    }

    internal static Sprite UploadCrystal(Color32[] pixels)
    {
        var texture=new Texture2D(CrystalWidth,CrystalHeight,TextureFormat.RGBA32,false) {
            name="THOIFNet crystal chevron",wrapMode=TextureWrapMode.Clamp,hideFlags=HideFlags.DontUnloadUnusedAsset
        };
        try
        {
            texture.SetPixels32(pixels);
            texture.Apply(false,true);
            var sprite=Sprite.Create(texture,new Rect(0,0,CrystalWidth,CrystalHeight),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect);
            sprite.hideFlags=HideFlags.DontUnloadUnusedAsset;
            return sprite;
        }
        catch
        {
            UnityEngine.Object.Destroy(texture);
            throw;
        }
    }
}
