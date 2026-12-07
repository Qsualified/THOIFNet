using System;
using System.Collections;
using System.IO;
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

    internal static IEnumerator Run(NetworkSession session)
    {
        Plugin.Instance.TestRunning=true;
        BaseSingleTon<SaveManager>.Instance.SetCurSaveData(1);
        string round=Environment.GetEnvironmentVariable("THOIFNET_PAIR_ROUND");
        string address=round=="BA"?"127.0.0.2":"127.0.0.1";
        string sync=Path.Combine(Directory.GetParent(Environment.GetEnvironmentVariable("THOIFNET_PAIR_PROFILE")).FullName,round+"-signal");
        if(session.Host)
        {
            Check(session.Listen(17777,System.Net.IPAddress.Parse(address)),"listen");
            File.WriteAllText(sync,"");
        }
        else
        {
            while (!File.Exists(sync)) yield return null;
            Check(session.Connect(address,17777),"connect");
        }
        while(session.Pair?.Ready!=true)
        {
            Check(NetworkSession.Instance==session,"connection ended before reconciliation");
            yield return null;
        }
        Plugin.Log.LogInfo($"HERO PAIR handshake address={address} local={session.Pair.Local} pair={session.Pair.Store.Pair}");
        var pair=session.Pair!;
        var store=pair.Store;
        if (round=="BA")
        {
            if(PairStartupTest.Enabled)
            {
                float deadline=Time.realtimeSinceStartup+10;
                while(!PairStartupTest.VerifiedStale && Time.realtimeSinceStartup<deadline) yield return null;
                Check(PairStartupTest.VerifiedStale,"stale startup notice discarded after real reconciliation");
            }
            var prior=store.Current!.Final!;
            Check(prior.Reason=="abandon" && prior.Basis.Authority==(session.Host?pair.Remote:pair.Local),"recovered original authority");
            Check(prior.Credits[store.Index(prior.Basis.Authority)]==2 && prior.Credits.Sum()==3,"one settlement");
        }
        else Check(store.Current==null,"new pair");
        if (!session.Host) File.WriteAllText(sync+".ready","");
        if (session.Host)
        {
            while (!File.Exists(sync+".ready")) yield return null;
            session.BeginHero();
        }
        while (CoopSession.Hero?.CampEntered!=true || CoopSession.Starting || !pair.Ready ||
            LoadingPanel.Instance.gameObject.activeInHierarchy) yield return null;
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
                while (!File.Exists(sync+".trade")) yield return null;
                pair.Trade("A-item",1,-3,0,418);
                while(!pair.Ready) yield return null;
                pair.Trade("A-item",1,-3,0,418);
                pair.Trade("B-strength",2,7,1,null);
                p1.CoinTotal=149; p2.CoinTotal=51;
            }
            while(!pair.Ready || store.Current!.Open!.Scores[a].CoinTotal!=149) yield return null;
            Check(store.Current!.Players[a].Coins==17 && store.Current.Players[b].Coins==27 &&
                store.Current.Open!.Scores[b].Reward==1 && store.Current.Open.Scores[a].Reward==2,"pending outside wallet");
            Check(p1.CoinOut==17 && p2.CoinOut==27,"live native wallets");
            Plugin.Log.LogInfo($"HERO PAIR AB CRASH ARMED local={pair.Local} head={store.Head} wallets=17,27 pending=2,1");
            while(true) yield return null;
        }
        if (!session.Host) File.WriteAllText(sync+".leave","");
        if (session.Host)
        {
            while (!File.Exists(sync+".leave")) yield return null;
            session.EndHero();
        }
        while(CoopSession.Active || !pair.Ready) yield return null;
        Check(store.Current!.Final!.Credits.Sum()==0,"empty camp final");
        Plugin.Log.LogInfo($"HERO PAIR {round} PASS local={pair.Local} head={store.Head}");
        Application.Quit();
    }
}
