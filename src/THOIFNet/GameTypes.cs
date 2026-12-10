using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace THOIFNet;

// Assembly.GetTypes() is expensive and several TargetMethods scanners call it while
// Harmony builds its patch list, which made startup take ~15s. The game assembly never
// changes at runtime, so the result is cached once and shared.
internal static class GameTypes
{
    private static Type[]? all;
    private static IReadOnlyList<Type>? valueTypes;
    private static Dictionary<Type, Type[]>? derivedFrom;
    private static Dictionary<Type,Type>? roots;
    private static readonly Dictionary<MethodBase,HashSet<string>> callsByMethod=new();
    private static readonly Dictionary<short,OpCode> opcodes=typeof(OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static)
        .Select(field=>(OpCode)field.GetValue(null)).ToDictionary(opcode=>opcode.Value);

    internal static Type[] All(Assembly assembly)
    {
        if (all != null) return all;
        all = assembly.GetTypes();
        return all;
    }

    // Async state machines are value types; caching the filter avoids rescanning for each patch.
    internal static IReadOnlyList<Type> AsyncStateMachines(Assembly assembly)
    {
        return valueTypes ??= Array.AsReadOnly(All(assembly).Where(t => t.IsValueType && typeof(System.Runtime.CompilerServices.IAsyncStateMachine).IsAssignableFrom(t)).ToArray());
    }

    internal static Type Root(Type type)
    {
        roots ??= new();
        if(roots.TryGetValue(type,out var root)) return root;
        root=type;
        while(root.DeclaringType!=null) root=root.DeclaringType;
        roots.Add(type,root);
        return root;
    }

    internal static bool CallsInstantiate(MethodBase method) => CallsAny(method,"Instantiate");

    internal static void ReleaseInstantiationScan() {roots=null;callsByMethod.Clear();}

    // Harmony transpiles every method it is given, so returning thousands of methods that never
    // call the target costs seconds at startup. This pre-filters by scanning the IL once and only
    // keeps methods that actually reference one of the wanted call targets.
    internal static bool CallsAny(MethodBase method, params string[] callNames)
    {
        if(!callsByMethod.TryGetValue(method,out var calls))
            callsByMethod.Add(method,calls=IndexCalls(method));
        foreach(var name in callNames)
            if(calls.Contains(name)) return true;
        return false;
    }

    private static HashSet<string> IndexCalls(MethodBase method)
    {
        var calls=new HashSet<string>(StringComparer.Ordinal);
        var il=method.GetMethodBody()?.GetILAsByteArray();
        if(il==null) return calls;
        var module = method.Module;
        var typeArgs = method.DeclaringType != null && method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for(var offset=0;offset<il.Length;)
        {
            short value=il[offset++];
            if(value==0xfe) value=unchecked((short)(0xfe00|il[offset++]));
            var opcode=opcodes[value];
            if(opcode==OpCodes.Call || opcode==OpCodes.Callvirt || opcode==OpCodes.Newobj)
                calls.Add(module.ResolveMethod(BitConverter.ToInt32(il,offset),typeArgs,methodArgs).Name);
            offset+=opcode.OperandType switch
            {
                OperandType.InlineNone=>0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar=>1,
                OperandType.InlineVar=>2,
                OperandType.InlineI8 or OperandType.InlineR=>8,
                OperandType.InlineSwitch=>4*(1+BitConverter.ToInt32(il,offset)),
                _=>4
            };
        }
        return calls;
    }

    // Types deriving from a base, memoised per base type.
    internal static Type[] DerivedFrom(Assembly assembly, Type baseType)
    {
        derivedFrom ??= new Dictionary<Type, Type[]>();
        if (derivedFrom.TryGetValue(baseType, out var cached)) return cached;
        var result = All(assembly).Where(baseType.IsAssignableFrom).ToArray();
        derivedFrom[baseType] = result;
        return result;
    }
}
