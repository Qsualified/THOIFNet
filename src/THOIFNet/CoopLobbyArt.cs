using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal sealed class CoopLobbyArt
{
    internal readonly Sprite Rounded,Focus,Photograph,Primary;
    private readonly Color32[] original;
    private readonly Sprite portrait,silhouette;
    private readonly (Sprite P1,Sprite P2) arrows;
    private readonly Dictionary<int,Sprite> palettes=new();
    private readonly List<Object> owned=new();
    private static readonly Color ice=new Color32(106,216,255,255);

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

    internal CoopLobbyArt(Sprite frame,Sprite figure,Sprite orangeTab)
    {
        const int size=36;
        var fill=new Color32[size*size];
        var focus=new Color32[size*size];
        var button=new Color32[size*size];
        var tab=Read(orangeTab,256,out int tabWidth,out int tabHeight);
        var orange=(Color)tab[tabHeight*tabWidth*3/5+tabWidth/2];
        var crust=new Color32(121,61,30,255);
        for(int y=0;y<size;y++)
        for(int x=0;x<size;x++)
        {
            var corner=new Vector2(Mathf.Max(0,Mathf.Abs(x+.5f-size/2)-7),Mathf.Max(0,Mathf.Abs(y+.5f-size/2)-7));
            float edge=11-corner.magnitude;
            byte opacity=(byte)(255*Mathf.Clamp01(edge+.25f));
            var paper=Color.Lerp(new Color32(106,77,53,255),Color.white,Mathf.Clamp01(edge-1.6f));
            paper.a=opacity/255f;
            fill[y*size+x]=paper;
            var glaze=Color.Lerp(crust,orange,Mathf.SmoothStep(.49f,.96f,(float)y/size));
            var enamel=Color.Lerp(crust,glaze,Mathf.Clamp01(edge-.8f));
            enamel.a=opacity/255f;
            button[y*size+x]=enamel;
            focus[y*size+x]=new Color32(255,255,255,(byte)(opacity*Mathf.Clamp01(3.2f-edge)));
        }
        var border=new Vector4(13,13,13,13);
        Rounded=Create(fill,size,size,"Paper slot",border);
        Focus=Create(focus,size,size,"Focus edge",border);
        Primary=Create(button,size,size,"Caramel button",border);

        var photo=Read(frame,1250,out int width,out int height);
        for(int y=0;y<height;y++)
        for(int x=0;x<width;x++)
        {
            float horizontal=(float)x/width;
            float vertical=(float)y/height;
            if(horizontal is <.085f or >.92f || vertical is <.101f or >.923f) continue;
            int index=y*width+x;
            Color32 pixel=photo[index];
            int brightness=Mathf.Max(pixel.r,pixel.g,pixel.b);
            float weight=Mathf.InverseLerp(198,151,brightness);
            if(weight==0 || pixel.a==0) continue;
            // Lighten the baked-in dark photo while keeping the paper edges and tape artwork.
            float light=vertical<.22f && horizontal is >.12f and <.88f?.68f:Mathf.InverseLerp(80,167,brightness);
            var paper=new Color32((byte)(224+20*light),(byte)(216+18*light),(byte)(199+19*light),pixel.a);
            photo[index]=Color.Lerp(pixel,paper,weight);
        }
        Photograph=Create(photo,width,height,"Polaroid on warm paper");

        original=Read(figure,770,out width,out height);
        portrait=Create(original,width,height,"Cirno");
        silhouette=Create(original.Select(pixel=>new Color32(255,255,255,pixel.a)).ToArray(),width,height,"Cirno silhouette");
        arrows=PlayerMarkers.CreateCrystals();
        owned.AddRange(new Object[]{arrows.P1,arrows.P1.texture,arrows.P2,arrows.P2.texture});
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
        if(view.Guest && PlayerMarkers.Tint && !palettes.TryGetValue(PlayerMarkers.ColorIndex,out sprite))
        {
            var pixels=(Color32[])original.Clone();
            PlayerMarkers.RecolorPortrait(pixels);
            sprite=Create(pixels,portrait.texture.width,portrait.texture.height,PlayerMarkers.PaletteName);
            palettes.Add(PlayerMarkers.ColorIndex,sprite);
        }
        view.Figure.sprite=sprite;
        view.Figure.color=new Color(1,1,1,occupied?1:.24f);
        view.Rim.enabled=occupied && PlayerMarkers.OutlineEnabled;
        var outline=view.Rim.GetComponent<Outline>();
        outline.effectColor=view.Guest?PlayerMarkers.PaletteColor:ice;
        view.Arrow.enabled=occupied && PlayerMarkers.Arrows;
        view.Arrow.color=view.Guest?Color.Lerp(Color.white,PlayerMarkers.PaletteColor,.35f):Color.white;
    }

    private static Color32[] Read(Sprite sprite,int maxSide,out int width,out int height)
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
        width=Mathf.RoundToInt(sourceWidth*scale);
        height=Mathf.RoundToInt(sourceHeight*scale);
        var target=RenderTexture.GetTemporary(width,height,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);
        var previous=RenderTexture.active;
        var srgbWrite=GL.sRGBWrite;
        var readable=new Texture2D(width,height,TextureFormat.RGBA32,false);
        try
        {
            GL.sRGBWrite=QualitySettings.activeColorSpace==ColorSpace.Linear;
            Graphics.Blit(sprite.texture,target,span,min);
            RenderTexture.active=target;
            readable.ReadPixels(new Rect(0,0,width,height),0,0,false);
            return readable.GetPixels32();
        }
        finally
        {
            RenderTexture.active=previous;
            GL.sRGBWrite=srgbWrite;
            RenderTexture.ReleaseTemporary(target);
            Object.Destroy(readable);
        }
    }

    private Sprite Create(Color32[] pixels,int width,int height,string name,Vector4 border=default)
    {
        var texture=new Texture2D(width,height,TextureFormat.RGBA32,false) {name=name,wrapMode=TextureWrapMode.Clamp};
        texture.SetPixels32(pixels);
        texture.Apply(false,true);
        var sprite=Sprite.Create(texture,new Rect(0,0,width,height),new Vector2(.5f,.5f),100,0,SpriteMeshType.FullRect,border);
        owned.Add(texture);
        owned.Add(sprite);
        return sprite;
    }

    internal void Release()
    {
        foreach(var item in owned) Object.Destroy(item);
    }
}
