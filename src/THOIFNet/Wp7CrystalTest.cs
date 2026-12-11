using System;
using System.IO;
using System.Security.Cryptography;
using Newtonsoft.Json;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

internal static class Wp7CrystalTest
{
    internal static readonly bool Enabled=Environment.GetEnvironmentVariable("THOIFNET_WP7_ART")=="1";

    internal static void CheckPixels(Texture2D texture,bool guest)
    {
        if(!Enabled) return;
        using var sha=SHA256.Create();
        var digest=BitConverter.ToString(sha.ComputeHash(texture.GetRawTextureData())).Replace("-","");
        var expected=guest?"1DD422F55664CF508A59C816F5659CCEA8BC3C8F7B98AE9C3F3703E220B9EEE6":
            "A1BE638A1C015B8E91D454871BA37C922C79358999E3D02461ABC3153CBF3BDA";
        if(digest!=expected) throw new InvalidDataException("D04 arrow RGBA differs from the original rasterizer");
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,guest?"arrow-p2.sha256":"arrow-p1.sha256"),digest);
    }

    internal static void Run()
    {
        foreach(var guest in new[]{false,true})
        {
            var sprite=PlayerMarkers.LoadCrystal(guest);
            var texture=sprite.texture;
            try
            {
                if(sprite.rect!=new Rect(0,0,96,56) || sprite.pivot!=new Vector2(48,28) || sprite.pixelsPerUnit!=100 ||
                    texture.width!=96 || texture.height!=56 || texture.format!=TextureFormat.RGBA32 ||
                    texture.filterMode!=FilterMode.Bilinear || texture.wrapMode!=TextureWrapMode.Clamp ||
                    texture.mipmapCount!=1 || texture.isReadable)
                    throw new InvalidDataException("D04 arrow sprite settings differ from the original");
                var settings=new {Width=texture.width,Height=texture.height,PivotX=sprite.pivot.x,PivotY=sprite.pivot.y,
                    sprite.pixelsPerUnit,Format=texture.format.ToString(),Wrap=texture.wrapMode.ToString(),
                    Filter=texture.filterMode.ToString(),texture.mipmapCount,texture.isReadable};
                File.WriteAllText(Path.Combine(Plugin.SaveDirectory,guest?"arrow-p2.json":"arrow-p1.json"),
                    JsonConvert.SerializeObject(settings));
            }
            finally {Object.Destroy(texture);Object.Destroy(sprite);}
        }
        Plugin.Log.LogInfo("WP7 D04 PASS: both arrows match the original RGBA and sprite settings");
    }
}
