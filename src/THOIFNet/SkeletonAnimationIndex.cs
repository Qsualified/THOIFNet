using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Spine;

namespace THOIFNet;

// Animation IDs are one-based on both replication streams. Zero carries no clip.
internal sealed class SkeletonAnimationIndex
{
    private static readonly ConditionalWeakTable<SkeletonData,SkeletonAnimationIndex> indexes=new();
    private static readonly ConditionalWeakTable<SkeletonData,SkeletonAnimationIndex>.CreateValueCallback
        create=data=>new SkeletonAnimationIndex(data);
    private static readonly SkeletonAnimationIndex empty=new(null);
    private readonly string[] names;
    private readonly Dictionary<string,ushort> ids;

    private SkeletonAnimationIndex(SkeletonData? data)
    {
        int count=data?.Animations.Count??0;
        names=new string[count+1];names[0]="";
        ids=new Dictionary<string,ushort>(count,StringComparer.Ordinal);
        for(int i=0;i<count;i++)
        {
            names[i+1]=data!.Animations.Items[i].Name;
            ids.Add(names[i+1],(ushort)(i+1));
        }
    }

    internal static SkeletonAnimationIndex For(SkeletonData? data)=>data==null?empty:indexes.GetValue(data,create);
    internal int Count=>names.Length-1;
    internal void Validate(ushort id,uint entity,int node)
    {
        if(id>Count)
            throw new System.IO.InvalidDataException($"Entity {entity} node {node}: animation {id} exceeds {Count}");
    }
    internal string this[ushort id]=>names[id];
    internal ushort this[string name]=>ids[name];
    internal bool TryGetValue(string name,out ushort id)=>ids.TryGetValue(name,out id);
}
