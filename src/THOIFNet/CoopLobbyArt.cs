using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed class CoopLobbyArt
{
    internal readonly Sprite Rounded,Focus,Photograph,Primary;
    private readonly Color32[] original;
    private readonly Sprite portrait,silhouette;
    private readonly (Sprite P1,Sprite P2) arrows;
    private readonly Dictionary<int,Sprite?> palettes=new();
    private readonly List<Object> owned=new();
    private Task<Color32[]>? paletteWork;
    private int pendingPalette;
    private static readonly Color ice=new Color32(106,216,255,255);
    private const int SlotSize=36;

    internal readonly struct Pixels
    {
        internal readonly Color32[] Data;
        internal readonly int Width,Height;
        internal Pixels(Color32[] data,int width,int height) {Data=data;Width=width;Height=height;}
    }

    internal sealed class Prepared
    {
        internal Pixels Photo,Figure;
        internal (Color32[] P1,Color32[] P2) Crystals;
        internal Color32[] Fill=new Color32[SlotSize*SlotSize],Focus=new Color32[SlotSize*SlotSize],
            Button=new Color32[SlotSize*SlotSize],Silhouette=null!;
    }

    internal sealed class Portrait
    {
        internal readonly Image Figure,Rim,Arrow;
        internal readonly bool Guest;
        internal Portrait(Image figure,Image rim,Image arrow,bool guest)
        {
            Figure=figure;
            Rim=rim;
            Arrow=arrow;
            Guest=guest;
        }
    }

    internal static async Task<Prepared> Prepare(Sprite frame,Sprite figure,Sprite orangeTab,Func<bool> alive)
    {
        var photos=Read(frame,1250,alive);
        var figures=Read(figure,770,alive);
        var tabs=Read(orangeTab,256,alive);
        var pixels=await Task.WhenAll(photos,figures,tabs).ConfigureAwait(false);
        return await Task.Run(()=>Process(pixels[0],pixels[1],pixels[2])).ConfigureAwait(false);
    }

    private static Prepared Process(Pixels photo,Pixels figure,Pixels tab)
    {
        const int size=SlotSize;
        var result=new Prepared {Photo=photo,Figure=figure,Silhouette=new Color32[figure.Data.Length]};
        var orange=(Color)tab.Data[tab.Height*tab.Width*3/5+tab.Width/2];
        var crust=new Color32(121,61,30,255);
        for(int y=0;y<size;y++)
        for(int x=0;x<size;x++)
        {
            var corner=new Vector2(Mathf.Max(0,Mathf.Abs(x+.5f-size/2)-7),Mathf.Max(0,Mathf.Abs(y+.5f-size/2)-7));
            float edge=11-corner.magnitude;
            byte opacity=(byte)(255*Mathf.Clamp01(edge+.25f));
            var paper=Color.Lerp(new Color32(106,77,53,255),Color.white,Mathf.Clamp01(edge-1.6f));
            paper.a=opacity/255f;
            result.Fill[y*size+x]=paper;
            var glaze=Color.Lerp(crust,orange,Mathf.SmoothStep(.49f,.96f,(float)y/size));
            var enamel=Color.Lerp(crust,glaze,Mathf.Clamp01(edge-.8f));
            enamel.a=opacity/255f;
            result.Button[y*size+x]=enamel;
            result.Focus[y*size+x]=new Color32(255,255,255,(byte)(opacity*Mathf.Clamp01(3.2f-edge)));
        }

        int width=photo.Width,height=photo.Height;
        for(int y=0;y<height;y++)
        for(int x=0;x<width;x++)
        {
            float horizontal=(float)x/width;
            float vertical=(float)y/height;
            if(horizontal is <.085f or >.92f || vertical is <.101f or >.923f) continue;
            int index=y*width+x;
            Color32 pixel=photo.Data[index];
            int brightness=Mathf.Max(pixel.r,Mathf.Max(pixel.g,pixel.b));
            float weight=Mathf.InverseLerp(198,151,brightness);
            if(weight==0 || pixel.a==0) continue;
            // Lighten the baked-in dark photo while keeping the paper edges and tape artwork.
            float light=vertical<.22f && horizontal is >.12f and <.88f?.68f:Mathf.InverseLerp(80,167,brightness);
            var paper=new Color32((byte)(224+20*light),(byte)(216+18*light),(byte)(199+19*light),pixel.a);
            photo.Data[index]=Color.Lerp(pixel,paper,weight);
        }
        for(int i=0;i<result.Silhouette.Length;i++) result.Silhouette[i]=new Color32(255,255,255,figure.Data[i].a);
        result.Crystals=PlayerMarkers.RasterizeCrystals();
        return result;
    }

    internal CoopLobbyArt(Prepared pixels)
    {
        try
        {
            var border=new Vector4(13,13,13,13);
            Rounded=Create(pixels.Fill,SlotSize,SlotSize,"Paper slot",border);
            Focus=Create(pixels.Focus,SlotSize,SlotSize,"Focus edge",border);
            Primary=Create(pixels.Button,SlotSize,SlotSize,"Caramel button",border);
            Photograph=Create(pixels.Photo.Data,pixels.Photo.Width,pixels.Photo.Height,"Polaroid on warm paper");
            original=pixels.Figure.Data;
            int width=pixels.Figure.Width,height=pixels.Figure.Height;
            portrait=Create(original,width,height,"Cirno");
            silhouette=Create(pixels.Silhouette,width,height,"Cirno silhouette");
            var p1=PlayerMarkers.UploadCrystal(pixels.Crystals.P1);
            owned.Add(p1.texture);
            owned.Add(p1);
            var p2=PlayerMarkers.UploadCrystal(pixels.Crystals.P2);
            owned.Add(p2.texture);
            owned.Add(p2);
            arrows=(p1,p2);
        }
        catch
        {
            Release();
            throw;
        }
    }

    internal Portrait AddPortrait(Transform parent,string name,float x,float y,float width,float height,bool guest)
    {
        var rim=CoopLobbyPage.Graphic(parent,name+"Outline",x,y,width,height,silhouette,Color.white);
        rim.preserveAspect=true;
        var edge=rim.gameObject.AddComponent<Outline>();
        edge.effectDistance=new Vector2(3.2f,-3.2f);
        var figure=CoopLobbyPage.Graphic(parent,name,x,y,width,height,portrait,Color.white);
        figure.preserveAspect=true;
        var arrow=CoopLobbyPage.Graphic(parent,name+"Arrow",x,y+Mathf.Min(width*.78f,height*.5f),35,21,guest?arrows.P2:arrows.P1,Color.white);
        return new Portrait(figure,rim,arrow,guest);
    }

    internal void Present(Portrait view,bool occupied)
    {
        var sprite=portrait;
        if(view.Guest && PlayerMarkers.Tint)
        {
            int index=PlayerMarkers.ColorIndex;
            if(palettes.TryGetValue(index,out var tinted)) sprite=tinted??portrait;
            else
            {
                // Keep the last rendered portrait until the requested palette is ready.
                sprite=view.Figure.sprite;
                if(paletteWork==null)
                {
                    pendingPalette=index;
                    var source=original;
                    paletteWork=Task.Run(()=>{
                        var copy=(Color32[])source.Clone();
                        PlayerMarkers.RecolorPortrait(copy,index);
                        return copy;
                    });
                }
            }
        }
        if(view.Figure.sprite!=sprite) view.Figure.sprite=sprite;
        view.Figure.color=new Color(1,1,1,occupied?1:.24f);
        view.Rim.enabled=occupied && PlayerMarkers.OutlineEnabled;
        var outline=view.Rim.GetComponent<Outline>();
        outline.effectColor=view.Guest?PlayerMarkers.PaletteColor:ice;
        view.Arrow.enabled=occupied && PlayerMarkers.Arrows;
        view.Arrow.color=view.Guest?Color.Lerp(Color.white,PlayerMarkers.PaletteColor,.35f):Color.white;
    }

    internal bool CompletePalette()
    {
        if(paletteWork is not {IsCompleted:true} work) return false;
        paletteWork=null;
        try
        {
            var pixels=work.GetAwaiter().GetResult();
            if(PlayerMarkers.Tint && PlayerMarkers.ColorIndex==pendingPalette)
                palettes[pendingPalette]=Create(pixels,portrait.texture.width,portrait.texture.height,PlayerMarkers.PaletteName);
        }
        catch(Exception ex)
        {
            palettes[pendingPalette]=null;
            Plugin.Log.LogError($"Co-op lobby portrait palette {pendingPalette} failed: {ex}");
        }
        return true;
    }

    // Submission and the Unity readback callback both run on the main thread.
    // The callback owns the temporary target even if the prewarming page is destroyed.
    private static async Task<Pixels> Read(Sprite sprite,int maxSide,Func<bool> alive)
    {
        var min=Vector2.one;
        var max=Vector2.zero;
        foreach(var uv in sprite.uv)
        {
            min=Vector2.Min(min,uv);
            max=Vector2.Max(max,uv);
        }
        var span=max-min;
        float sourceWidth=span.x*sprite.texture.width,sourceHeight=span.y*sprite.texture.height;
        float scale=Mathf.Min(1,maxSide/Mathf.Max(sourceWidth,sourceHeight));
        int width=Mathf.RoundToInt(sourceWidth*scale),height=Mathf.RoundToInt(sourceHeight*scale);
        var source=sprite.name;
        var previous=RenderTexture.active;
        var srgbWrite=GL.sRGBWrite;
        var target=RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);
        bool queued=false;
        try
        {
            try
            {
                GL.sRGBWrite=QualitySettings.activeColorSpace==ColorSpace.Linear;
                Graphics.Blit(sprite.texture,target,span,min);
            }
            finally
            {
                RenderTexture.active=previous;
                GL.sRGBWrite=srgbWrite;
            }

            if(!SystemInfo.supportsAsyncGPUReadback || !SystemInfo.IsFormatSupported(target.graphicsFormat,GraphicsFormatUsage.ReadPixels))
                return ReadSync(target,width,height);

            var completion=new TaskCompletionSource<Pixels>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Keep the raw encoding of the sRGB/linear blit and request RGBA channel order.
            var format=target.sRGB?GraphicsFormat.R8G8B8A8_SRGB:GraphicsFormat.R8G8B8A8_UNorm;
            try
            {
                AsyncGPUReadback.Request(target,0,format,request=>{
                    try
                    {
                        if(!alive()) completion.SetCanceled();
                        else if(request.hasError)
                        {
                            Plugin.Log.LogWarning($"Co-op lobby async readback failed for {source}; using ReadPixels.");
                            completion.SetResult(ReadSync(target,width,height));
                        }
                        else completion.SetResult(new Pixels(request.GetData<Color32>().ToArray(),width,height));
                    }
                    catch(Exception ex) {completion.SetException(ex);}
                    finally {RenderTexture.ReleaseTemporary(target);}
                });
                queued=true;
            }
            catch(UnityException ex)
            {
                Plugin.Log.LogWarning($"Co-op lobby readback request failed for {source}; using ReadPixels: {ex.Message}");
                return ReadSync(target,width,height);
            }
            return await completion.Task.ConfigureAwait(false);
        }
        finally {if(!queued) RenderTexture.ReleaseTemporary(target);}
    }

    private static Pixels ReadSync(RenderTexture target,int width,int height)
    {
        var previous=RenderTexture.active;
        var readable=new Texture2D(width,height,TextureFormat.RGBA32,false);
        try
        {
            RenderTexture.active=target;
            readable.ReadPixels(new Rect(0,0,width,height),0,0,false);
            return new Pixels(readable.GetPixels32(),width,height);
        }
        finally
        {
            RenderTexture.active=previous;
            Object.Destroy(readable);
        }
    }

    private Sprite Create(Color32[] pixels,int width,int height,string name,Vector4 border=default)
    {
        var texture=new Texture2D(width,height,TextureFormat.RGBA32,false) {name=name,wrapMode=TextureWrapMode.Clamp};
        owned.Add(texture);
        texture.SetPixels32(pixels);
        texture.Apply(false,true);
        var sprite=Sprite.Create(texture,new Rect(0,0,width,height),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect,border);
        owned.Add(sprite);
        return sprite;
    }

    internal void Release()
    {
        paletteWork=null;
        palettes.Clear();
        foreach(var item in owned) Object.Destroy(item);
        owned.Clear();
    }
}
