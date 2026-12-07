using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace THOIFNet;

// Access private game fields once while compiling these delegates. The hot path
// copies their actual types, avoiding reflection, boxing and snapshot arrays.
internal static class ActorFields
{
    private static readonly Type stateType;
    private static readonly FieldInfo[] stateFields;
    internal static readonly Action<object> CapturePlayer,CaptureInput,ApplyPlayer,ApplyInput;
    static ActorFields()
    {
        var assembly=AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("THOIFNet.ActorState"),AssemblyBuilderAccess.Run);
        var builder=assembly.DefineDynamicModule("State").DefineType("ActorState",TypeAttributes.Public|TypeAttributes.Sealed);
        builder.DefineDefaultConstructor(MethodAttributes.Public);
        for(var i=0;i<ActorContexts.Fields.Length;i++) builder.DefineField("F"+i,ActorContexts.Fields[i].FieldType,FieldAttributes.Public);
        stateType=builder.CreateTypeInfo()!.AsType();
        stateFields=new FieldInfo[ActorContexts.Fields.Length];
        for(var i=0;i<stateFields.Length;i++) stateFields[i]=stateType.GetField("F"+i)!;
        CapturePlayer=Compile(false,false);CaptureInput=Compile(false,true);
        ApplyPlayer=Compile(true,false);ApplyInput=Compile(true,true);
    }
    internal static object Create()
    {
        var value=Activator.CreateInstance(stateType)!;
        CapturePlayer(value);CaptureInput(value);return value;
    }
    internal static object? Get(object state,int index)=>stateFields[index].GetValue(state);
    internal static void Set(object state,int index,object? value)=>stateFields[index].SetValue(state,value);
    private static Action<object> Compile(bool apply,bool input)
    {
        var method=new DynamicMethod((apply?"Apply":"Capture")+(input?"Input":"Player"),typeof(void),new[]{typeof(object)},typeof(ActorFields).Module,true);
        var il=method.GetILGenerator();
        var state=il.DeclareLocal(stateType);
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,stateType);il.Emit(OpCodes.Stloc,state);
        LocalBuilder? spell=null;
        for(var i=0;i<stateFields.Length;i++)
        {
            var source=ActorContexts.Fields[i];
            if((source.DeclaringType==typeof(InputMgr))!=input) continue;
            if(!source.IsStatic && spell==null)
            {
                spell=il.DeclareLocal(typeof(SpellChange));
                LoadSpell(il);il.Emit(OpCodes.Stloc,spell);
            }
            if(apply)
            {
                if(!source.IsStatic) il.Emit(OpCodes.Ldloc,spell!);
                il.Emit(OpCodes.Ldloc,state);il.Emit(OpCodes.Ldfld,stateFields[i]);
                il.Emit(source.IsStatic?OpCodes.Stsfld:OpCodes.Stfld,source);
            }
            else
            {
                il.Emit(OpCodes.Ldloc,state);
                if(!source.IsStatic) il.Emit(OpCodes.Ldloc,spell!);
                il.Emit(source.IsStatic?OpCodes.Ldsfld:OpCodes.Ldfld,source);il.Emit(OpCodes.Stfld,stateFields[i]);
            }
        }
        il.Emit(OpCodes.Ret);return (Action<object>)method.CreateDelegate(typeof(Action<object>));
    }
    private static void LoadSpell(ILGenerator il)
    {
        il.Emit(OpCodes.Call,AccessTools.PropertyGetter(typeof(BattlePanel),nameof(BattlePanel.Instance)));
        il.Emit(OpCodes.Ldfld,AccessTools.Field(typeof(BattlePanel),nameof(BattlePanel.SpellChange)));
    }
}
