using System;
using System.Diagnostics;
using System.Linq;
using Newtonsoft.Json.Linq;
using THOIFNet;

// Exercise the startup scanner and performance counters without loading Unity or BepInEx.
internal static class RuntimeChecks
{
    private static class Sample<T>
    {
        public static T Instantiate(T item) => item;
        public static T Create(T item, int selector) => selector switch
        {
            0 => default, 1 => item, 2 => default, 3 => Instantiate(item), 4 => item, _ => default
        };
    }

    internal static void Run(Action<bool,string> check)
    {
        var type = typeof(Sample<string>);
        var assembly = type.Assembly;
        try
        {
            check(GameTypes.Root(type) == typeof(RuntimeChecks), "nested generic type resolves to the patch root");
            check(ReferenceEquals(GameTypes.All(assembly), GameTypes.All(assembly)), "one type scan per startup");
            check(GameTypes.CallsInstantiate(type.GetMethod(nameof(Sample<string>.Create))) &&
                !GameTypes.CallsInstantiate(type.GetMethod(nameof(Sample<string>.Instantiate))),
                "startup scan recognizes a generic call after a switch, not the method name itself");
            GameTypes.ReleaseInstantiationScan();
            var next = typeof(string).Assembly;
            check(GameTypes.All(next).Contains(typeof(string)) && !GameTypes.All(next).Contains(type),
                "release drops the previous assembly's type cache");
        }
        finally { GameTypes.ReleaseInstantiationScan(); }

        var profile = new ReplicaCreationProfile("offline")
        {
            Prefab = "unit", Hits = 3, ColdMisses = 2, Prebuilt = 5, PrebuiltHits = 2, PeakIdle = 4
        };
        long ms = Stopwatch.Frequency / 1000;
        profile.Stage(ReplicaCreationStage.SpineInit, 2 * ms);
        profile.Stage(ReplicaCreationStage.SpineInit, 3 * ms);
        profile.ResourceWait(20 * ms);
        profile.Task(16 * ms);
        profile.Task(17 * ms);
        profile.Task(20 * ms, warm:true);
        var report = JObject.FromObject(profile.Report);
        check((long)report["Hits"] == 3 && (long)report["ColdMisses"] == 2 &&
            (long)report["Prebuilt"] == 5 && (long)report["PrebuiltHits"] == 2 && (int)report["PeakIdle"] == 4,
            "replica profile separates pooled, cold and prebuilt instances");
        check(profile.LongTasks == 1 && profile.TotalTicks == 33 * ms &&
            (long)report["WarmOver16_7Ms"] == 1 && (int)report["Tasks"]["Samples"] == 2,
            "warm and resource wait timings stay out of active frame counts");
        check(profile.StageTotal(ReplicaCreationStage.SpineInit) == 5 * ms &&
            (int)report["Stages"]["SpineInit"]["Samples"] == 2 &&
            report["Stages"]["Activate"]["AverageMs"].Type == JTokenType.Null,
            "replica stages accumulate separately and untouched stages have no mean");
    }
}
