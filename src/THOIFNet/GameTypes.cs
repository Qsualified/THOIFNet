using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace THOIFNet;

// Assembly.GetTypes() is expensive and several TargetMethods scanners call it while
// Harmony builds its patch list, which made startup take ~15s. The game assembly never
// changes at runtime, so the result is cached once and shared.
internal static class GameTypes
{
    private static Type[]? all;
    private static Type[]? valueTypes;
    private static Dictionary<Type, Type[]>? derivedFrom;
    private static Dictionary<Type,Type>? roots;
    private static readonly Dictionary<MethodBase,bool> instantiateCalls=new();

    internal static Type[] All(Assembly assembly)
    {
        if (all != null) return all;
        all = assembly.GetTypes();
        return all;
    }

    // Async state machines are value types; caching the filter avoids rescanning for each patch.
    internal static Type[] AsyncStateMachines(Assembly assembly)
    {
        return valueTypes ??= All(assembly).Where(t => t.IsValueType && typeof(System.Runtime.CompilerServices.IAsyncStateMachine).IsAssignableFrom(t)).ToArray();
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

    internal static bool CallsInstantiate(MethodBase method)
    {
        if(!instantiateCalls.TryGetValue(method,out var calls))
            instantiateCalls.Add(method,calls=CallsAny(method,"Instantiate"));
        return calls;
    }

    internal static void ReleaseInstantiationScan() {roots=null;instantiateCalls.Clear();}

    // Harmony transpiles every method it is given, so returning thousands of methods that never
    // call the target costs seconds at startup. This pre-filters by scanning the IL once and only
    // keeps methods that actually reference one of the wanted call targets.
    internal static bool CallsAny(MethodBase method, params string[] callNames)
    {
        var body = method.GetMethodBody();
        if (body == null) return false;
        var il = body.GetILAsByteArray();
        if (il == null) return false;
        var module = method.Module;
        var typeArgs = method.DeclaringType != null && method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var i = 0; i + 4 < il.Length; i++)
        {
            // call/callvirt/newobj carry a 4-byte metadata token.
            var op = il[i];
            if (op != 0x28 && op != 0x6F && op != 0x73) continue;
            var token = BitConverter.ToInt32(il, i + 1);
            MethodBase? target;
            try { target = module.ResolveMethod(token, typeArgs, methodArgs); }
            catch (ArgumentException) { continue; }
            if (target == null) continue;
            foreach (var name in callNames) if (target.Name == name) return true;
            i += 4;
        }
        return false;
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
