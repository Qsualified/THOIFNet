using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Object=UnityEngine.Object;

namespace THOIFNet;

// Only the inactive template is shared. Each presentation starts from its authored
// text, animation, opacity and selection state and can be destroyed independently.
internal sealed class GuestViewTemplates(int capacity)
{
    private readonly Dictionary<GameObject,(GameObject Template,GameObject? Spare)> templates=new();
    private GameObject? staging;

    internal void Prepare(GameObject source,Action<GameObject> sanitize,bool stageCopy=false)
    {
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A16")=="off") return;
#endif
        if(templates.Count==capacity || templates.ContainsKey(source)) return;
        var template=Build(source,sanitize);
        var spare=stageCopy?Object.Instantiate(template,staging!.transform,false):null;
        templates.Add(source,(template,spare));
    }

    internal GameObject Create(GameObject source,Transform parent,Action<GameObject> sanitize)
    {
#if THOIFNET_TEST
        long start=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        bool reused=templates.TryGetValue(source,out var entry);
        GameObject copy;
        if(entry.Spare)
        {
            copy=entry.Spare!;
            templates[source]=(entry.Template,null);
            copy.transform.SetParent(parent,false);
        }
        else if(reused) copy=Object.Instantiate(entry.Template,parent,false);
        else
        {
            copy=Build(source,sanitize);
            copy.transform.SetParent(parent,false);
        }
#if THOIFNET_TEST
        if(Environment.GetEnvironmentVariable("THOIFNET_A16")!=null)
            Plugin.Log.LogInfo(FormattableString.Invariant($"A16 {source.name} reused={reused} ms={(System.Diagnostics.Stopwatch.GetTimestamp()-start)*1000.0/System.Diagnostics.Stopwatch.Frequency:F3}"));
#endif
        return copy;
    }

    private GameObject Build(GameObject source,Action<GameObject> sanitize)
    {
        if(!staging)
        {
            staging=new GameObject("THOIFNet-GuestViewTemplates",typeof(RectTransform));
            staging.SetActive(false);
            staging.transform.SetParent(Plugin.Instance.transform,false);
        }
        var copy=Object.Instantiate(source,staging!.transform,false);
        sanitize(copy);
        return copy;
    }

    internal void Clear()
    {
        HeroFixedView.Remove(staging);
        staging=null;
        templates.Clear();
    }
}

[HarmonyPatch(typeof(AssetManager),nameof(AssetManager.OnClear))]
internal static class InvalidateGuestViewTemplates
{
    private static void Prefix()
    {
        CoopSession.HeroInFlow?.FixedView.InvalidateTemplates();
        CombatTips.InvalidateTemplates();
    }
}
