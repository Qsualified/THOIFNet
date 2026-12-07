using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using THOIFNet;

internal static class PairStoreChecks
{
    internal static void Run(Action<bool,string> check)
    {
        string root=Directory.CreateTempSubdirectory("thoif-pair-").FullName;
        try
        {
            CheckStartup(Path.Combine(root,"startup"),check);
            string d1=Directory.CreateDirectory(Path.Combine(root,"a")).FullName;
            string d2=Directory.CreateDirectory(Path.Combine(root,"b")).FullName;
            var a=HeroPairStore.Identity(d1); var b=HeroPairStore.Identity(d2);
            string renamed=Path.Combine(root,"renamed-profile");
            Directory.Move(d1,renamed); d1=renamed;
            check(a==HeroPairStore.Identity(d1),"profile display folder renamed without changing identity");
            void Refuse(Action action,string label)
            {
                try {action();}
                catch(Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
                {check(true,label); return;}
                throw new Exception("Expected rejection: "+label);
            }
            Refuse(()=>new HeroPairStore(d1,a,a),"duplicate player identity");
            var host=new HeroPairStore(d1,a,b); var guest=new HeroPairStore(d2,b,a);
            check(host.Pair==guest.Pair && a==HeroPairStore.Identity(d1),"unordered pair and stable identity");
            var baseline=new[]{new HeroMeta{Coins=20,Strength=5,PropSlots=4,CardSlots=2,Clears=0},new HeroMeta{Coins=20,Strength=5}};
            var run=Guid.NewGuid().ToString("N");
            host.Begin(run,a,baseline);
            var legacyDir=Directory.CreateDirectory(Path.Combine(root,"v1.0.0-protocol-19")).FullName;
            var legacy=JObject.Parse(host.Lines[0].Substring(65));
            legacy.Remove(nameof(HeroPairCommit.Camp));
            foreach(JObject personal in legacy["Players"])
            {
                personal.Remove(nameof(HeroMeta.Teaching));
                personal.Remove(nameof(HeroMeta.SeenPopups));
            }
            string legacyJson=legacy.ToString(Formatting.None);
            string legacyHead=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(legacyJson))).ToLowerInvariant();
            var upgraded=new HeroPairStore(legacyDir,b,a);
            File.WriteAllText(upgraded.FilePath,legacyHead+"\n"+legacyHead+" "+legacyJson+"\n");
            File.Move(upgraded.FilePath,upgraded.FilePath+".bak");
            upgraded=new HeroPairStore(legacyDir,b,a);
            check(upgraded.Head==legacyHead && upgraded.Current.Players.All(p=>p.Teaching==0 && p.SeenPopups.Length==0) &&
                JsonConvert.SerializeObject(upgraded.Current.Camp)==JsonConvert.SerializeObject(new HeroCampProgress()),
                "old protocol 19 pair defaults camp and teaching fields");
            check(upgraded.Current.Players[0].Coins==20 && upgraded.Current.Players[0].Strength==5 &&
                upgraded.Current.Players[0].PropSlots==4 && upgraded.Current.Players[0].CardSlots==2,"old pair economy and slots preserved");
            var firstCamp=new HeroCampProgress {
                Performances=new() {["勇者模式演出AA"]="",["勇者模式演出B"]="seen",["解锁香薰演出"]=""}, IntermissionTcs=new[]{"lift"},
                OldPatchIds=new[]{101}, CurCantRepeatPatchIDs=new[]{102}
            };
            upgraded.Checkpoint(upgraded.Current.Open,camp:firstCamp);
            upgraded.Finish(run);
            var personalProgress=upgraded.Current.Players.Select(p=>p.Copy()).ToArray();
            personalProgress[upgraded.Index(a)].Teaching=HeroTeaching.All;
            personalProgress[upgraded.Index(a)].SeenPopups=new[]{"notice"};
            personalProgress[upgraded.Index(b)].Teaching=HeroTeaching.OuterShop|HeroTeaching.Settlement;
            upgraded.SaveFinalTeaching(personalProgress);
            upgraded=new HeroPairStore(legacyDir,b,a);
            check(upgraded.Applied("end/"+run) && upgraded.Current.Final.Reason=="abandon" && upgraded.Current.NativeVictory==-1 &&
                JsonConvert.SerializeObject(upgraded.Current.Camp)==JsonConvert.SerializeObject(firstCamp),
                "before-first-battle exit preserves camp without marking a loss");
            upgraded.Begin(Guid.NewGuid().ToString("N"),b,baseline);
            check(JsonConvert.SerializeObject(upgraded.Current.Camp)==JsonConvert.SerializeObject(firstCamp) &&
                upgraded.Current.Players[upgraded.Index(a)].Teaching==HeroTeaching.All &&
                upgraded.Current.Players[upgraded.Index(a)].SeenPopups.SequenceEqual(new[]{"notice"}) &&
                upgraded.Current.Players[upgraded.Index(b)].Teaching==(HeroTeaching.OuterShop|HeroTeaching.Settlement) &&
                upgraded.Current.Players[upgraded.Index(b)].SeenPopups.Length==0,"same pair on reentry stores shared camp and independent tutorials");
            guest.Adopt(0,host.Lines,host.Head);
            var original=File.ReadAllText(host.FilePath);
            Directory.CreateDirectory(host.FilePath+".tmp");
            Refuse(()=>host.Trade("upgrade",b,-3,1,418),"temporary write blocked");
            Directory.Delete(host.FilePath+".tmp");
            check(File.ReadAllText(host.FilePath)==original && !host.Applied("trade/upgrade"),"no partial trade before replace");
            Directory.CreateDirectory(host.FilePath+".bak");
            Refuse(()=>host.Trade("upgrade",b,-3,1,418),"atomic replacement blocked");
            Directory.Delete(host.FilePath+".bak");
            check(File.ReadAllText(host.FilePath)==original && host.Lines.Count==1,"old revision survives failed replace");
            host.Trade("upgrade",b,-3,1,418); var firstTrade=host.Head;
            host.Trade("upgrade",b,-3,1,418);
            var wallet=host.Current.Players[host.Index(b)];
            check(host.Head==firstTrade && wallet.Coins==17 && wallet.Strength==6 && wallet.Owned.SequenceEqual(new[]{418}),"atomic replayed trade");
            check(File.ReadAllText(host.FilePath+".bak")==original,"verified previous revision");
            var replica=new HeroPairStore(d2,b,a);
            replica.Adopt(0,host.Lines,host.Head);
            replica.Adopt(1,host.Lines.Skip(1).ToList(),host.Head);
            check(new HeroPairStore(d2,b,a).Lines.SequenceEqual(host.Lines),"old replica catch-up and repeated delivery");
            var purchaseDir=Directory.CreateDirectory(Path.Combine(root,"native-shop")).FullName;
            var shop=new HeroPairStore(purchaseDir,a,b);
            shop.Adopt(0,host.Lines,host.Head);
            var paid=new HeroMeta {Coins=27,Strength=6,Owned=new[]{119,418},UnknownShop=true,ObtainedGem=true};
            Directory.CreateDirectory(shop.FilePath+".tmp");
            Refuse(()=>shop.SavePurchase("bank",b,paid,51),"native purchase write interrupted");
            Directory.Delete(shop.FilePath+".tmp");
            check(shop.Head==firstTrade && shop.Current.Open.Scores[shop.Index(b)].CoinTotal==0,"failed native purchase preserves wallet and settlement basis");
            shop.SavePurchase("bank",b,paid,51);
            var bankHead=shop.Head;
            shop.SavePurchase("bank",b,paid,51);
            check(shop.Head==bankHead && shop.Current.EconomyRevision==shop.Lines.Count,"repeated native receipt after lost ack");
            shop=new HeroPairStore(purchaseDir,b,a);
            shop.Finish(run);
            check(shop.Current.Players[shop.Index(b)].Coins==28 && shop.Current.Players[shop.Index(a)].Coins==20 &&
                shop.Current.Players[shop.Index(b)].Owned.SequenceEqual(paid.Owned),"one direct meta grant and one formula coin on recovery");
            check(shop.Current.Players[shop.Index(b)].ObtainedGem && !shop.Current.Players[shop.Index(a)].ObtainedGem,
                "permanent gem flag survives a host swap for its owner only");
            var basis=new SettlementBasis {Run=run,Authority=a,Phase="battle",Attempt="attempt-1",Level=4};
            var score=basis.Scores[host.Index(a)];
            score.CoinTotal=149;
            score.History=new[]{
                new HeroGrade{Level=0,BaseAward=10,Second=true},
                new HeroGrade{Level=1,BaseAward=10,First=true,Second=true,NoAttackAward=5},
                new HeroGrade{Level=2,BaseAward=10,First=true,NoHitAward=3},
                new HeroGrade{Level=3,BaseAward=10}
            };
            basis.GemOwner=b;
            host.Checkpoint(basis,"socket/"+run);
            var socketHead=host.Head;
            host.Checkpoint(basis,"socket/"+run);
            check(host.Head==socketHead && new HeroPairStore(d1,b,a).Current.Open.GemOwner==b,
                "socket receipt retains original payer after replay and host swap");
            host=new HeroPairStore(d1,b,a);
            check(host.Current.Pending.Key==host.Pair+"/"+run && host.Current.Pending.Reason=="failure" && host.Current.Pending.Credits[host.Index(a)]==40 && host.Current.Players[host.Index(a)].Coins==20,"pending battle outside spendable wallet");
            host.Finish(run); var final=host.Head; host.Finish(run);
            check(host.Head==final && host.Current.Final.Reason=="failure" && host.Current.Final.Basis.Scores[host.Index(a)].History.Length==5 &&
                host.Current.Players[host.Index(a)].Coins==60,"one failure grade and one final credit");
            var nextRun=Guid.NewGuid().ToString("N");
            host.Begin(nextRun,a,host.Current.Players);
            var won=new SettlementBasis {Run=nextRun,Authority=a,Phase="reward",Level=4,Attempt="attempt-2",
                Rewards=new[]{new BattleReward {Coins=51,Wallet=71,Breakdown=new[]{20,10,0,15,6,0,0},Exchange=12,HasAll=true,Items=new[]{15}},new BattleReward {Coins=99,Exchange=12,Items=new[]{20}}}};
            won.Scores[0].CoinTotal=51; won.Scores[1].CoinTotal=99;
            foreach (var personal in won.Scores) personal.History=new[]{new HeroGrade {Level=4,BaseAward=3}};
            host.Checkpoint(won,"win/"+won.Attempt);
            var cutDir=Directory.CreateDirectory(Path.Combine(root,"reward-cut")).FullName;
            CopyPair(host,cutDir);
            var oneChoice=new HeroPairStore(cutDir,a,b);
            var partiallyClaimed=JsonConvert.DeserializeObject<SettlementBasis>(JsonConvert.SerializeObject(won));
            partiallyClaimed.Rewards[1].Choice=-1;
            partiallyClaimed.Scores[1].CoinTotal+=12;
            oneChoice.Checkpoint(partiallyClaimed,"choice/"+won.Attempt+"/1");
            oneChoice=new HeroPairStore(cutDir,b,a);
            oneChoice.Finish(nextRun); var appliedHead=oneChoice.Head; oneChoice.Finish(nextRun);
            check(oneChoice.Head==appliedHead && oneChoice.Current.Final.Credits.SequenceEqual(new[]{4,5}) &&
                oneChoice.Current.Final.Basis.Rewards.Select(r=>r.Choice).SequenceEqual(new[]{-2,-1}),
                "D08 interrupted after one exchange; other choice remains open and the exchange counts once");
            partiallyClaimed.Rewards[0].Choice=BattleReward.TakeAll;
            partiallyClaimed.Rewards[0].Notices=new[]{new BattleNotice {Text=56353025,Value=320},new BattleNotice {Text=110510,Value=2,Extra=10}};
            var allDir=Directory.CreateDirectory(Path.Combine(root,"all-choice")).FullName;
            CopyPair(host,allDir);
            var allStore=new HeroPairStore(allDir,a,b);
            var updated=JsonConvert.DeserializeObject<HeroMeta[]>(JsonConvert.SerializeObject(allStore.Current.Players));
            updated[0].Unlocked=new[]{15};
            var pendingEquip=JsonConvert.DeserializeObject<SettlementBasis>(JsonConvert.SerializeObject(partiallyClaimed));
            pendingEquip.Rewards[0].Notices=Array.Empty<BattleNotice>();
            pendingEquip.Rewards[0].Step=1;
            pendingEquip.Rewards[0].EquipPrompt=110401;
            allStore.Checkpoint(pendingEquip,"choice/"+won.Attempt+"/0/1",updated);
            var pendingExtra=JsonConvert.DeserializeObject<SettlementBasis>(JsonConvert.SerializeObject(pendingEquip));
            pendingExtra.Rewards[0].Step=2;
            pendingExtra.Rewards[0].EquipPrompt=0;
            pendingExtra.Rewards[0].ExtraItem=442;
            pendingExtra.Rewards[0].ExtraExchange=6;
            allStore.Checkpoint(pendingExtra,"choice/"+won.Attempt+"/0/2",updated);
            var restoredExtra=new HeroPairStore(allDir,b,a).Current.Open.Rewards[0];
            check(!restoredExtra.Finished && restoredExtra.Step==2 && restoredExtra.ExtraItem==442 && restoredExtra.ExtraExchange==6,
                "D08 each pending equip and extra reward has a distinct durable step");
            partiallyClaimed.Rewards[0].Step=3;
            allStore.Checkpoint(partiallyClaimed,"choice/"+won.Attempt+"/0",updated);
            var reopened=new HeroPairStore(allDir,b,a).Current;
            var all=reopened.Open.Rewards[0];
            check(all.HasAll && all.Choice==BattleReward.TakeAll && all.Notices[0].Value==320 &&
                all.Notices[1].Text==110510 && all.Notices[1].Value==2 && all.Notices[1].Extra==10 &&
                reopened.Players[0].Unlocked.SequenceEqual(new[]{15}) && !reopened.Players[1].Unlocked.Contains(15),
                "personal take-all, notices and unlock survive reopening together");
            var recovered=new HeroPairStore(d1,b,a);
            recovered.Finish(nextRun); var victoryHead=recovered.Head; recovered.Finish(nextRun);
            check(recovered.Head==victoryHead && recovered.Current.Final.Reason=="abandon" &&
                recovered.Current.Final.Basis.Scores.All(s=>s.History.Length==1) &&
                recovered.Current.Final.Credits.SequenceEqual(new[]{4,4}) &&
                recovered.Current.Final.Basis.Rewards.All(r=>r.Choice==-2),"D08 crash after victory before either reward page");
            host=recovered;
            string endingRun=Guid.NewGuid().ToString("N");
            host.Begin(endingRun,a,host.Current.Players);
            var victory=new SettlementBasis {Run=endingRun,Authority=a,Phase="battle",Level=16,Attempt="last",
                Ending=new HeroEnding { Reason="victory",Difficulty=0, Heat=new[]{ new HeroHeat {Id=1,FirstAward=12,RepeatAward=3,
                    Items=new[]{22},First=new[]{true,false}}}}};
            victory.Scores[0].CoinTotal=49; victory.Scores[1].CoinTotal=50;
            foreach(var personal in victory.Scores) personal.History=new[]{new HeroGrade {Level=16,BaseAward=8}};
            int[] wallets=host.Current.Players.Select(p=>p.Coins).ToArray();
            host.Checkpoint(victory,"decide/"+endingRun);
            check(host.Current.NativeVictory==0 && host.Current.Pending.Credits.SequenceEqual(new[]{20,12}) && host.Current.Players.Select(p=>p.Coins).SequenceEqual(wallets),
                "D19 decided victory and per-owner heat persisted before payout");
            var finalGuest=new HeroPairStore(Directory.CreateDirectory(Path.Combine(root,"lost-final")).FullName,b,a);
            finalGuest.Adopt(0,host.Lines,host.Head);
            host=new HeroPairStore(d1,b,a);
            for(int i=0;i<10;i++) host.Finish(endingRun);
            check(host.Current.NativeVictory==1 && host.Current.Final.Reason=="victory" && host.Current.Players[0].Coins==wallets[0]+20 &&
                host.Current.Players[1].Coins==wallets[1]+12 && host.Current.Players.All(p=>p.Completions==1 && p.Clears==1 && p.MaxDifficulty==1) &&
                host.Current.Players[0].Owned.Count(x=>x==22)==1 && !host.Current.Players[1].Owned.Contains(22),
                "D19 swapped host completes original result once across ten deliveries");
            int oldCount=finalGuest.Lines.Count;
            for(int i=0;i<10;i++) finalGuest.Adopt(oldCount,host.Lines.Skip(oldCount).ToArray(),host.Head);
            check(finalGuest.Head==host.Head && new HeroPairStore(Path.GetDirectoryName(finalGuest.FilePath),b,a).Lines.SequenceEqual(host.Lines),
                "D11/D12 repeated final record and missing acknowledgement applied once");
            finalGuest.Begin(Guid.NewGuid().ToString("N"),b,host.Current.Players);
            check(new HeroPairStore(Path.GetDirectoryName(finalGuest.FilePath),b,a).Current.NativeVictory==1,
                "next run restores both players' native post-victory eligibility");
            var already=File.ReadAllText(host.FilePath);
            replica.Trade("divergent",a,999,0,null);
            var fork=File.ReadAllText(replica.FilePath);
            Refuse(()=>host.Adopt(0,replica.Lines,replica.Head),"divergent authority chain");
            check(File.ReadAllText(host.FilePath)==already && File.ReadAllText(replica.FilePath)==fork,"both forks preserved");
            File.WriteAllText(replica.FilePath,fork.Replace("999","998")+"!");
            var damaged=File.ReadAllText(replica.FilePath);
            Refuse(()=>new HeroPairStore(d2,b,a),"corrupt primary");
            check(File.ReadAllText(replica.FilePath)==damaged && File.Exists(replica.FilePath+".bak"),"corrupt primary and backup retained");
            var incompatible=JsonConvert.DeserializeObject<HeroPairCommit>(host.Lines[0].Substring(65));
            incompatible.Format++;
            var payload=JsonConvert.SerializeObject(incompatible);
            var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
            File.WriteAllText(replica.FilePath,digest+"\n"+digest+" "+payload+"\n");
            Refuse(()=>new HeroPairStore(d2,b,a),"unknown format with valid checksum");
            check(File.ReadAllText(host.FilePath)==already,"authoritative replica untouched");
            var recoveryDir=Directory.CreateDirectory(Path.Combine(root,"index-recovery")).FullName;
            var recovery=new HeroPairStore(recoveryDir,a,b);
            recovery.Adopt(0,host.Lines.Take(2).ToArray(),host.Lines[1][..64]);
            recovery.Adopt(2,host.Lines.Skip(2).Take(1).ToArray(),host.Lines[2][..64]);
            var backup=File.ReadAllBytes(recovery.FilePath+".bak");
            File.Move(recovery.FilePath,recovery.FilePath+".orphan");
            Directory.Move(recovery.PartsPath,recovery.PartsPath+".missing");
            recovery=new HeroPairStore(recoveryDir,b,a);
            check(recovery.Lines.Count==2,"missing primary and segments recover through independent backup");
            recovery.Adopt(2,host.Lines.Skip(2).Take(1).ToArray(),host.Lines[2][..64]);
            check(recovery.Head==host.Lines[2][..64] && backup.SequenceEqual(File.ReadAllBytes(recovery.FilePath+".bak")),
                "replay after index loss reuses the verified segment and preserves backup");

            MeasureHistory(root,a,b,baseline,check);
            File.Delete(Path.Combine(d2,"player.id"));
            Refuse(()=>HeroPairStore.Identity(d2),"missing identity cannot silently reassign existing growth");
            Console.WriteLine("HERO PAIR STORE PASS identity, atomic trade, write/replace faults, stale copy, fork, corruption, format, pending battle, terminal replay");
        }
        finally {Directory.Delete(root,true);}
    }

    private static void CheckStartup(string dir,Action<bool,string> check)
    {
        var store=SeedStartup(dir,5);
        var startup=new HeroPairStartup(dir);
        check(SpinWait.SpinUntil(()=>startup.Completed,10000),"background startup scan completed");
        check(startup.TryTake(out var pending) && !pending.Error &&
            pending.Notice==HeroPairStartup.PendingNotice(store,store.Current.Open,HeroPairStore.Identity(dir)),
            "background startup scan returns pending notice");
        startup.Supersede();
        check(!startup.TryTake(out _),"completed scan cannot overwrite session notice after handshake");
        File.Move(store.FilePath,store.FilePath+".primary");
        check(HeroPairStartup.InspectPending(dir).Notice==pending.Notice,"startup scan reads backup history");
        File.Move(store.FilePath+".primary",store.FilePath);
        var segment=File.ReadAllLines(store.FilePath)[2];
        File.AppendAllText(Path.Combine(store.PartsPath,segment),"damaged");
        var broken=new HeroPairStartup(dir);
        check(SpinWait.SpinUntil(()=>broken.Completed,10000),"damaged background startup scan completed");
        check(broken.TryTake(out var failure) && failure.Error && failure.Notice.Contains("配对档分段校验失败"),
            "background startup scan reports corruption in primary rather than silently selecting backup");
        broken.Supersede();
        check(!broken.TryTake(out _),"stale recovery error cannot overwrite session notice");
    }

    internal static void CreateStartupFixtures(string root)
    {
        SeedStartup(Path.Combine(root,"short"),5);
        SeedStartup(Path.Combine(root,"long"),300);
        for(int i=0;i<5;i++) SeedStartup(Path.Combine(root,"multiple"),300);
        var broken=SeedStartup(Path.Combine(root,"broken"),5);
        File.AppendAllText(Path.Combine(broken.PartsPath,File.ReadAllLines(broken.FilePath)[2]),"damaged");
    }

    private static HeroPairStore SeedStartup(string dir,int length)
    {
        string local=HeroPairStore.Identity(dir);
        string remote=Guid.NewGuid().ToString("N");
        var store=new HeroPairStore(dir,local,remote,background:true);
        var players=new[]{new HeroMeta{Coins=20,Strength=5},new HeroMeta{Coins=20,Strength=5}};
        store.Begin(Guid.NewGuid().ToString("N"),local,players);
        for(int i=1;i<length;i++) store.Trade("startup/"+i,remote,1,0,null);
        store.PendingWrite.GetAwaiter().GetResult();
        return store;
    }

    private static void CopyPair(HeroPairStore store,string directory)
    {
        string target=Path.Combine(directory,Path.GetFileName(store.FilePath));
        File.Copy(store.FilePath,target);
        foreach(string source in new[]{store.PartsPath,store.BackupPartsPath})
        {
            string parts=Directory.CreateDirectory(Path.Combine(directory,Path.GetFileName(source))).FullName;
            foreach(var part in Directory.GetFiles(source))
                File.Copy(part,Path.Combine(parts,Path.GetFileName(part)));
        }
    }

    private static void MeasureHistory(string root,string a,string b,HeroMeta[] players,Action<bool,string> check)
    {
        foreach(int length in new[]{5,300})
        {
            string dir=Directory.CreateDirectory(Path.Combine(root,"bench"+length)).FullName;
            var host=new HeroPairStore(dir,a,b,background:true);
            host.Begin(Guid.NewGuid().ToString("N"),a,players);
            for(int i=1;i<length;i++) host.Trade("seed/"+i,b,1,0,null);
            host.PendingWrite.GetAwaiter().GetResult();
            var replicaDir=Directory.CreateDirectory(Path.Combine(root,"replica"+length)).FullName;
            var replica=new HeroPairStore(replicaDir,b,a,background:true);
            var watch=Stopwatch.StartNew();
            double catchUpEnqueue=0;
            for(int start=0;start<length;start+=32)
            {
                var batch=host.Lines.Skip(start).Take(32).ToArray();
                var timestamp=watch.Elapsed.TotalMilliseconds;
                replica.Adopt(start,batch,batch[^1][..64]);
                catchUpEnqueue=Math.Max(catchUpEnqueue,watch.Elapsed.TotalMilliseconds-timestamp);
            }
            replica.PendingWrite.GetAwaiter().GetResult();
            double catchUp=watch.Elapsed.TotalMilliseconds;
            var oldParts=Directory.GetFiles(host.PartsPath).ToHashSet();
            watch.Restart();
            host.Trade("live",b,-2,0,null);
            double enqueue=watch.Elapsed.TotalMilliseconds;
            host.PendingWrite.GetAwaiter().GetResult();
            double durable=watch.Elapsed.TotalMilliseconds;
            check(new HeroPairStore(replicaDir,b,a).Lines.SequenceEqual(host.Lines.Take(length)),"FIFO catch-up at "+length);
            check(new HeroPairStore(dir,b,a).Applied("trade/live"),"flush barrier includes last commit at "+length);
            check(new FileInfo(host.FilePath).Length<200,"bounded published index at "+length);
            var appended=Directory.GetFiles(host.PartsPath).Where(path=>!oldParts.Contains(path)).Single();
            check(new FileInfo(appended).Length<4096,"one bounded segment written at "+length);
            Console.WriteLine($"PAIR BENCH history={length} enqueueMs={enqueue:F3} durableMs={durable:F3} catchUpEnqueueMaxMs={catchUpEnqueue:F3} catchUpTotalMs={catchUp:F3}");
            Directory.CreateDirectory(replica.FilePath+".tmp");
            replica.Adopt(length,host.Lines.Skip(length).ToArray(),host.Head);
            try {replica.PendingWrite.GetAwaiter().GetResult();throw new Exception("Failed disk write became acknowledgeable");}
            catch(UnauthorizedAccessException) {check(replica.PendingWrite.IsFaulted,"failed background commit is ineligible for ACK at "+length);}
            check(new HeroPairStore(replicaDir,b,a).Lines.Count==length,"last durable index survives failed background commit at "+length);
        }
    }
}
