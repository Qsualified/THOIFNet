using System;
using System.Collections;
using System.IO;
using System.Diagnostics;
using HarmonyLib;
using static THOIFNet.HeroCampTest;
using System.Linq;
using UnityEngine;

namespace THOIFNet;

internal static class HeroPairTest
{
    internal static bool Enabled => Environment.GetCommandLineArgs().Contains("--thoifnet-hero-pair-test");
    private static bool dropped;
    internal static bool DropAcknowledgement(HeroPairStore store)
    {
        if (!Enabled || dropped || store.Current?.Operation!="trade/A-item") return false;
        dropped=true;
        Plugin.Log.LogInfo("HERO PAIR dropped durable trade ACK "+store.Head);
        return true;
    }

    private static void Check(bool value,string name)
    {
        if (!value) throw new InvalidOperationException("HERO PAIR "+name);
    }

    private static bool CampReady(HeroPairSession pair) =>
        CoopSession.Hero?.CampEntered == true && !CoopSession.Starting && pair.Ready &&
        !LoadingPanel.Instance.gameObject.activeInHierarchy;

    internal static double Elapsed(long start) =>
        (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

    internal static IEnumerator Run(NetworkSession session)
    {
        Plugin.Instance.TestRunning=true;
        BaseSingleTon<SaveManager>.Instance.SetCurSaveData(1);
        string round=Environment.GetEnvironmentVariable("THOIFNET_PAIR_ROUND");
        string address=round=="BA"?"127.0.0.2":"127.0.0.1";
        string sync=Path.Combine(Directory.GetParent(Environment.GetEnvironmentVariable("THOIFNET_PAIR_PROFILE")).FullName,round+"-signal");
        IEnumerator Await(string step, Func<bool> ready, int seconds = 120) =>
            TrialDriverTest.Wait(ready, seconds, () => Time.realtimeSinceStartupAsDouble,
                () => $"HERO PAIR {round}: {step}", () => NetworkSession.Instance == session ? null : "session ended");
        IEnumerator Signal(string suffix) => Await("peer signal " + round + suffix, () => File.Exists(sync + suffix));

        if(session.Host)
        {
            Check(session.Listen(17777,System.Net.IPAddress.Parse(address)),"listen");
            File.WriteAllText(sync,"");
        }
        else
        {
            yield return Signal("");
            Check(session.Connect(address,17777),"connect");
        }
        yield return Await("reconcile", () => session.Pair?.Ready == true);
        var pair = session.Pair!;
        Plugin.Log.LogInfo($"HERO PAIR handshake address={address} local={pair.Local} pair={pair.Store.Pair}");
        var store=pair.Store;
        if (round=="BA")
        {
            if (PairStartupTest.ExpectStale)
                yield return Await("stale startup notice discarded", () => PairStartupTest.VerifiedStale, 10);
            var prior=store.Current!.Final!;
            Check(prior.Reason=="abandon" && prior.Basis.Authority==(session.Host?pair.Remote:pair.Local),"recovered original authority");
            Check(prior.Credits[store.Index(prior.Basis.Authority)]==2 && prior.Credits.Sum()==3,"one settlement");
        }
        else Check(store.Current==null,"new pair");
        if (!session.Host) File.WriteAllText(sync+".ready","");
        if (session.Host)
        {
            yield return Signal(".ready");
            session.BeginHero();
        }
        yield return Await("both players in camp", () => CampReady(pair));
        var run=CoopSession.Hero!;
        int a=session.Host?store.Index(pair.Local):store.Index(pair.Remote);
        int b=1-a;
        var p1=run.Personal(1); var p2=run.Personal(2);
        if (round=="BA")
        {
            Check(p1.CoinOut==28 && p2.CoinOut==19 && p1.StrengthValue==p2.StrengthValue+1 &&
                p2.Knapsack.Contains(418), "swapped native owners");
            Plugin.Log.LogInfo($"HERO PAIR BA recovered P1={p1.CoinOut} P2={p2.CoinOut}");
        }
        else Check(p1.CoinOut==20 && p2.CoinOut==20,"native starting wallets");
        if (round=="AB")
        {
            if (!session.Host) File.WriteAllText(sync+".trade","");
            if (session.Host)
            {
                yield return Signal(".trade");
                pair.Trade("A-item",1,-3,0,418);
                yield return Await("durable trade after dropped ACK", () => pair.Ready);
                pair.Trade("A-item",1,-3,0,418);
                pair.Trade("B-strength",2,7,1,null);
                p1.CoinTotal=149; p2.CoinTotal=51;
            }
            yield return Await("pending scores", () => pair.Ready && store.Current?.Open?.Scores[a].CoinTotal == 149);
            Check(store.Current!.Players[a].Coins==17 && store.Current.Players[b].Coins==27 &&
                store.Current.Open!.Scores[b].Reward==1 && store.Current.Open.Scores[a].Reward==2,"pending outside wallet");
            Check(p1.CoinOut==17 && p2.CoinOut==27,"live native wallets");
            Plugin.Log.LogInfo($"HERO PAIR AB CRASH ARMED local={pair.Local} head={store.Head} wallets=17,27 pending=2,1");
            while(true) yield return null;
        }
        if (!session.Host) File.WriteAllText(sync+".leave","");
        if (session.Host)
        {
            yield return Signal(".leave");
            session.EndHero();
        }
        yield return Await("final settlement", () => !CoopSession.Active && pair.Ready && store.Current?.Final != null);
        Check(store.Current!.Final!.Credits.Sum()==0,"empty camp final");
        Plugin.Log.LogInfo($"HERO PAIR {round} PASS local={pair.Local} head={store.Head}");
        Application.Quit();
    }

    internal static bool HistoryEnabled=>HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="PairHistory";

    internal static IEnumerator RunHistory(NetworkSession room,long pairStarted)
    {
        var pair=room.Pair!;
        var store=pair.Store;
        int history=store.Lines.Count;
        Plugin.Log.LogInfo(FormattableString.Invariant($"PAIR HISTORY synchronized={history} elapsedMs={Elapsed(pairStarted):F3}"));
        HeroCampTest.Check(history is 5 or 300,"pair history fixture length");
        if(room.Host) room.BeginHero();
        yield return Wait("actors",()=>CampReady(pair) &&
            (!room.Host || room.RemoteReady && ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1].Ready));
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
        HeroCampTest.Check(store.Current!.Players[owner].Coins==coins+1,"one durable history trade");
        Mark(room.Host?"history-trade-host":"history-trade-guest");
        yield return Wait("both durable",()=>Seen(room.Host?"history-trade-guest":"history-trade-host"));
        Performance.Save();
        if(room.Host) room.EndHero();
        yield return Wait("pair history exit flush",()=>!CoopSession.Active && pair.Ready && store.Current!.Final!=null);
        Plugin.Log.LogInfo($"HERO CAMP PASS pair history {history} head={store.Head}");
        Application.Quit();
    }

    [HarmonyPatch(typeof(HeroPairSession),nameof(HeroPairSession.Read))]
    private static class DecodeTest
    {
        private static bool Prepare()=>HistoryEnabled;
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
        private static bool Prepare()=>HistoryEnabled;
        private static void Prefix(NetworkSession __instance,Message type)
        {
            if(type!=Message.PairAck) return;
            var store=__instance.Pair!.Store;
            if(store.Lines.Count==0) return;
            using var file=File.OpenText(store.FilePath);
            var head=file.ReadLine();
            if(head=="THOIFNet Pair Journal 1") head=file.ReadLine();
            HeroCampTest.Check(head==store.Head,"PairAck follows durable disk index");
        }
    }
}

internal static class PairStartupTest
{
    internal static readonly string? Profile=Environment.GetEnvironmentVariable("THOIFNET_STARTUP_PROFILE");
    private static readonly string? mode=Environment.GetEnvironmentVariable("THOIFNET_STARTUP_SCAN");
    internal static bool Enabled=>Plugin.Isolated && mode!=null;
    internal static bool Synchronous=>Enabled && mode=="sync";
    internal static bool ExpectStale => Enabled && mode == "stale";
    internal static bool CanPublish=>!ExpectStale || NetworkSession.Instance?.Pair?.Ready==true;
    internal static bool VerifiedStale { get; private set; }
    private static int unityThread;
    private static long started;

    internal static void Begin()
    {
        if(!Enabled) return;
        unityThread=Environment.CurrentManagedThreadId;
        started=Stopwatch.GetTimestamp();
    }

    private static double Elapsed=>HeroPairTest.Elapsed(started);

    internal static void Scheduled()
    {
        if(Enabled) Plugin.Log.LogInfo(FormattableString.Invariant($"STARTUP SCAN mode={mode} mainMs={Elapsed:F3} unityThread={unityThread}"));
    }

    internal static void Published((string Notice,string Log,bool Error) result,bool applied,string current)
    {
        if(!Enabled) return;
        int thread=Environment.CurrentManagedThreadId;
        if(thread!=unityThread) throw new InvalidOperationException("Startup notice was published outside Unity's thread");
        if(ExpectStale)
        {
            if(applied || result.Error || result.Notice.Length==0 || current.Length!=0)
                throw new InvalidOperationException("Startup scan did not preserve the reconciled session notice");
            VerifiedStale=true;
        }
        Plugin.Log.LogInfo(FormattableString.Invariant($"STARTUP SCAN result error={result.Error} applied={applied} elapsedMs={Elapsed:F3} thread={thread} notice={result.Notice}"));
    }

    internal static void CheckMenu(string current)
    {
        string expected=Environment.GetEnvironmentVariable("THOIFNET_STARTUP_EXPECT_ERROR")=="1"?
            "勇者配对档需要恢复：" : "上局结算待同组核对";
        if(!current.StartsWith(expected,StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected main menu startup notice: "+current);
        Plugin.Log.LogInfo("STARTUP MENU PASS "+current);
    }
}
