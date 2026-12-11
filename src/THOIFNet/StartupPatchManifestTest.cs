using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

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
