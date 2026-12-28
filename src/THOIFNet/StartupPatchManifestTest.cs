using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

internal static class StartupPatchManifestTest
{
    internal static void Export(Harmony harmony)
    {
        if(Plugin.Isolated && Wp7CrystalTest.Enabled) Wp7CrystalTest.Run();
        if(!Plugin.Isolated || Environment.GetEnvironmentVariable("THOIFNET_PATCH_MANIFEST")!="1") return;
        var lines=harmony.GetPatchedMethods().SelectMany(original=>
        {
            var info=Harmony.GetPatchInfo(original);
            return Rows(original,"prefix",info.Prefixes).Concat(Rows(original,"postfix",info.Postfixes))
                .Concat(Rows(original,"transpiler",info.Transpilers)).Concat(Rows(original,"finalizer",info.Finalizers));
        }).OrderBy(row=>row,StringComparer.Ordinal);
        File.WriteAllLines(Path.Combine(Plugin.SaveDirectory,"startup-patches.txt"),lines);

        System.Collections.Generic.IEnumerable<string> Rows(MethodBase original,string kind,System.Collections.Generic.IEnumerable<Patch> patches)=>
            patches.Where(patch=>patch.owner==harmony.Id).Select(patch=>$"{Signature(original)}\t{kind}\t{Signature(patch.PatchMethod)}\t{patch.priority}\t{string.Join(",",patch.before)}\t{string.Join(",",patch.after)}");
    }

    private static string Signature(MethodBase method)=>$"{method.Module.Assembly.GetName().Name}:{method.DeclaringType!.FullName}::{method}";
}

internal static class Wp7CrystalTest
{
    internal static readonly bool Enabled=Environment.GetEnvironmentVariable("THOIFNET_WP7_ART")=="1";

    internal static void CheckPixels(Texture2D texture,bool guest)
    {
        if(!Enabled) return;
        // CI checks the pinned resource hashes. Unity must upload those same bytes to the correct player.
        string resource = guest ? "THOIFNet.Art.PlayerArrowP2.rgba" : "THOIFNet.Art.PlayerArrowP1.rgba";
        using var bytes = new BinaryReader(typeof(PlayerMarkers).Assembly.GetManifestResourceStream(resource)!);
        const int size = 96 * 56 * 4;
        if (bytes.BaseStream.Length != size || !texture.GetRawTextureData().SequenceEqual(bytes.ReadBytes(size)))
            throw new InvalidDataException("D04 texture differs from " + resource);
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
            }
            finally {Object.Destroy(texture);Object.Destroy(sprite);}
        }
        Plugin.Log.LogInfo("WP7 D04 PASS: both arrows match the original RGBA and sprite settings");
    }
}
