using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Spine;

namespace THOIFNet;

[HarmonyPatch(typeof(SkeletonClipping),nameof(SkeletonClipping.ClipTriangles),new[]{typeof(float[]),typeof(int[]),typeof(int),typeof(float[])})]
internal static class SpineClipBuffers
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var append=AccessTools.Method(typeof(SpineClipBuffers),nameof(Append));
        int patched=0;
        foreach(var instruction in instructions)
        {
            if(instruction.operand is MethodInfo method && method.Name==nameof(ExposedList<float>.Resize) &&
                (method.DeclaringType==typeof(ExposedList<float>) || method.DeclaringType==typeof(ExposedList<int>)))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=append.MakeGenericMethod(method.DeclaringType.GetGenericArguments());
                patched++;
            }
            yield return instruction;
        }
        if(patched!=6) throw new InvalidOperationException("Spine clipping buffer writes changed");
    }

    // Each clipping branch immediately writes the entire appended range. The normal Resize also
    // zeros the unused capacity, which makes repeated triangle appends quadratic.
    private static ExposedList<T> Append<T>(ExposedList<T> buffer,int count)
    {
#if THOIFNET_TEST
        if(HeroCampStabilityTest.NativeClipBuffers) return buffer.Resize(count);
#endif
        if(CoopSession.Host || !CoopSession.Active) return buffer.Resize(count);
        if(count>buffer.Items.Length) Array.Resize(ref buffer.Items,Math.Max(count,buffer.Items.Length*2));
        buffer.Count=count;
        return buffer;
    }
}
