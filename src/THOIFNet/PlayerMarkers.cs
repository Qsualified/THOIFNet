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
#if THOIFNET_TEST
        if(Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_B15") is string mode)
            outline.Value=mode!="off";
#endif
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
        if(!Tint && !OutlineEnabled)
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
        bool tintEnabled=Tint,outlineEnabled=OutlineEnabled;
#if THOIFNET_TEST
        var mode=Environment.GetEnvironmentVariable("THOIFNET_B15");
        if(mode=="cold") outlineEnabled=false;
        if(mode!=null) Plugin.Log.LogInfo($"B15 prewarm outline={outlineEnabled} enabled={OutlineEnabled} cached={masks.Count}");
#endif
        if(!tintEnabled && !outlineEnabled) return;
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
            if(tintEnabled) work.Add(WarmAtlas(source,color));
            if(outlineEnabled && OutlineEnabled) work.Add(WarmMask(source));
            await Task.Yield();
            if(current!=generation) return;
        }
        await Task.WhenAll(work);
        if(current!=generation) return;
#if THOIFNET_TEST
        if(mode!=null) Plugin.Log.LogInfo($"B15 prewarm complete ready={masks.Values.Count(mask=>mask.IsCompleted)}");
#endif
        if(tintEnabled) foreach(var material in materials) PrepareMaterial(material,color);
    }

    private static Task<Texture2D?> WarmAtlas(Texture source,Palette color)
    {
        var key=(source,color);
        if(!tintedAtlases.TryGetValue(key,out var work) || work.IsFaulted || work.IsCanceled)
            tintedAtlases[key]=work=TintAtlas(source,generation,color);
        return work;
    }

    private static Task<Texture2D?> WarmMask(Texture source)
    {
        if(!masks.TryGetValue(source,out var work) || work.IsFaulted || work.IsCanceled)
            masks[source]=work=OutlineAtlas(source,generation);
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
        // Each transform owns the readback and edits it in place. The finished
        // GPU textures are cached, so a room need not keep the source pixels.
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
        await Task.Run(()=>Recolor(pixels,convertGamma,color));
        return current==generation?Upload(source,pixels," (P2)",linear):null;
    }

    private static async Task<Texture2D?> OutlineAtlas(Texture source,int current)
    {
        var pixels=await SourcePixels(source);
        if(current!=generation) return null;
        await Task.Run(()=>
        {
            for(int i=0;i<pixels.Length;i++)
            {
                byte alpha=pixels[i].a;
                pixels[i]=new Color32(alpha,alpha,alpha,alpha);
            }
        });
        return current==generation?Upload(source,pixels," (outline)",true):null;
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
        // Adjacent texels often share the same RGB and differ only in alpha.
        // Validate the full RGB key so a collision only costs another conversion.
        var colors=new (int Rgb,Color32 Color)[4096];
        for(int i=0;i<pixels.Length;i++)
        {
            var pixel=pixels[i];
            if(pixel.a==0 || pixel.b<=pixel.r) continue;
            int rgb=(pixel.r<<16)|(pixel.g<<8)|pixel.b;
            ref var cached=ref colors[((pixel.r*31+pixel.g)*31+pixel.b)&(colors.Length-1)];
            if(cached.Rgb==rgb)
            {
                pixels[i]=cached.Color;
                pixels[i].a=pixel.a;
                continue;
            }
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
            cached=(rgb,pixels[i]);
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

#if THOIFNET_TEST
    internal static Renderer? TestRenderer(int actor)=>renderers[actor-1];
#endif

    internal static float PredictionWeight(Vector3 first,Vector3 second)
    {
        if(!renderers[0] || !renderers[1] || !renderers[0]!.enabled || !renderers[1]!.enabled) return 1;
        var extent=renderers[0]!.bounds.extents+renderers[1]!.bounds.extents;
        var distance=second-first;
        if(extent.x<=0 || Mathf.Abs(distance.y)>extent.y) return 1;
        // Preserve local response while separating. Only exact overlap removes
        // the whole prediction offset, with no step at the vertical boundary.
        float overlapX=Mathf.Clamp01(1-Mathf.Abs(distance.x)/extent.x);
        float overlapY=extent.y>0?1-Mathf.Abs(distance.y)/extent.y:1;
        return 1-overlapX*overlapY;
    }

    internal static void Present()
    {
        var first=renderers[0];
        var second=renderers[1];
        if(first && second && first!.sortingLayerID==second!.sortingLayerID && first.sortingOrder==second.sortingOrder)
            second.sortingOrder=first.sortingOrder+1;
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
            var dead=
                i == 1 && HeroDualCombatBridge.HostSingleP1Active ? HeroDualCombatSync.RemoteDead :
                i == 1 && HeroDualCombatBridge.GuestLocalCombatActive ? ActorContexts.Primary?.Dead != false :
#if THOIFNET_TEST
                room.Pilot is {} pilot ? pilot.MarkerDead(i+1) :
#endif
                CoopSession.Host ? i>=ActorContexts.Actors.Count || ActorContexts.Actors[i].Dead : room.World.Dead[i];
            var renderer=renderers[i];
            if(dead || !renderer || !renderer!.enabled || !renderer.gameObject.activeInHierarchy)
            {
                marker.gameObject.SetActive(false);
                continue;
            }
            var rig=rigs[i]!.transform;
            var origin=rig.position;
            origin.y=renderer.bounds.max.y;
            // Native P2 receives its render offset after LateUpdate. Replicas
            // already have their final visual position at this point.
            if(i==1 && !CoopSession.Host && ActorContexts.LocalGuestActive &&
                ActorContexts.Primary is { Id:2, Dead:false } guest && guest.Player &&
                rig.IsChildOf(guest.Player.transform))
                origin+=CoopCamera.RenderPosition(guest.Player)-guest.Player.transform.position;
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
#if THOIFNET_TEST
        private readonly long created=System.Diagnostics.Stopwatch.GetTimestamp();
        private bool firstVisible;
#endif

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
                        var work=WarmMask(atlas);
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
#if THOIFNET_TEST
            if(!firstVisible && Environment.GetEnvironmentVariable("THOIFNET_B15")!=null)
            {
                firstVisible=true;
                Plugin.Log.LogInfo(FormattableString.Invariant($"B15 first outline ms={(System.Diagnostics.Stopwatch.GetTimestamp()-created)*1000.0/System.Diagnostics.Stopwatch.Frequency:F1}"));
            }
#endif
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
    private static void PrepareCrystals()
    {
        if(crystals[0]) return;
        crystals[0]=LoadCrystal(false);
        crystals[1]=LoadCrystal(true);
    }

    internal static Sprite LoadCrystal(bool guest)
    {
        var resource=guest?"THOIFNet.Art.PlayerArrowP2.rgba":"THOIFNet.Art.PlayerArrowP1.rgba";
        using var bytes=new System.IO.BinaryReader(typeof(PlayerMarkers).Assembly.GetManifestResourceStream(resource)!);
        var texture=new Texture2D(CrystalWidth,CrystalHeight,TextureFormat.RGBA32,false) {
            name="THOIFNet crystal chevron",wrapMode=TextureWrapMode.Clamp,hideFlags=HideFlags.DontUnloadUnusedAsset
        };
        try
        {
            texture.LoadRawTextureData(bytes.ReadBytes(CrystalWidth*CrystalHeight*4));
#if THOIFNET_TEST
            Wp7CrystalTest.CheckPixels(texture,guest);
#endif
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
