using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using UnityEngine;
using static THOIFNet.HeroCampTest;

namespace THOIFNet;

internal static class PairHistoryTest
{
    internal static bool Enabled=>HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="PairHistory";

    internal static IEnumerator Run(NetworkSession room,long pairStarted)
    {
        var pair=room.Pair!;
        var store=pair.Store;
        int history=store.Lines.Count;
        Plugin.Log.LogInfo(FormattableString.Invariant($"PAIR HISTORY synchronized={history} elapsedMs={Elapsed(pairStarted):F3}"));
        Check(history is 5 or 300,"pair history fixture length");
        if(room.Host) room.BeginHero();
        yield return Wait("actors",()=>CoopSession.Hero?.CampEntered==true && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && pair.Ready &&
            (!room.Host || room.RemoteReady && ActorContexts.Actors[1].Ready));
        int owner=pair.Owner(2);
        int coins=store.Current!.Players[owner].Coins;
        Mark(room.Host?"history-ready-host":"history-ready-guest");
        yield return Wait("both camps ready",()=>Seen(room.Host?"history-ready-guest":"history-ready-host"));
        if(room.Host)
        {
            var start=Stopwatch.GetTimestamp();
            pair.Trade("bench-commit",2,1,0,null);
            double call=Elapsed(start);
            yield return Wait("pair history trade acknowledgment",()=>pair.Ready);
            Plugin.Log.LogInfo(FormattableString.Invariant($"PAIR HISTORY commit history={history} mainMs={call:F3} acknowledgedMs={Elapsed(start):F3}"));
            pair.Trade("bench-commit",2,1,0,null);
        }
        yield return Wait("pair history trade applied",()=>pair.Ready && store.Applied("trade/bench-commit"));
        Check(store.Current!.Players[owner].Coins==coins+1,"one durable history trade");
        Mark(room.Host?"history-trade-host":"history-trade-guest");
        yield return Wait("both durable",()=>Seen(room.Host?"history-trade-guest":"history-trade-host"));
        Performance.Save();
        if(room.Host) room.EndHero();
        yield return Wait("pair history exit flush",()=>!CoopSession.Active && pair.Ready && store.Current!.Final!=null);
        Plugin.Log.LogInfo($"HERO CAMP PASS pair history {history} head={store.Head}");
        Application.Quit();
    }

    private static double Elapsed(long start)=>(Stopwatch.GetTimestamp()-start)*1000d/Stopwatch.Frequency;

    [HarmonyPatch(typeof(HeroPairSession),nameof(HeroPairSession.Read))]
    private static class DecodeTest
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(Message type,out long __state)=>__state=type==Message.PairEnd?Stopwatch.GetTimestamp():0;
        private static void Postfix(HeroPairSession __instance,long __state)
        {
            if(__state!=0)
                Plugin.Log.LogInfo(FormattableString.Invariant($"PAIR HISTORY decode revision={__instance.Store.Lines.Count} mainMs={Elapsed(__state):F3}"));
        }
    }

    [HarmonyPatch(typeof(NetworkSession),nameof(NetworkSession.Send))]
    private static class VerifyAckTest
    {
        private static bool Prepare()=>Enabled;
        private static void Prefix(NetworkSession __instance,Message type)
        {
            if(type!=Message.PairAck) return;
            var store=__instance.Pair!.Store;
            if(store.Lines.Count==0) return;
            using var file=File.OpenText(store.FilePath);
            var head=file.ReadLine();
            if(head=="THOIFNet Pair Journal 1") head=file.ReadLine();
            Check(head==store.Head,"PairAck follows durable disk index");
        }
    }
}
