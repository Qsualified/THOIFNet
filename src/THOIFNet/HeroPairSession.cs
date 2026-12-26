using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using LiteNetLib.Utils;

namespace THOIFNet;

internal sealed class HeroPairSession
{
    private static readonly UTF8Encoding historyEncoding=new(false,true);
    private readonly NetworkSession room;
    private readonly string directory;
    internal readonly string Local;
    internal string Remote { get; private set; } = "";
    internal bool LocalDualCombat { get; } = HeroDualCombatBridge.CanEnable;
    internal bool PeerDualCombat { get; private set; }
    internal HeroPairStore Store { get; private set; } = null!;
    private bool offered, reconciled;
    private string? acknowledged, requestedHead;
    private int requestedRevision, sent, confirmed;
    private int batchStart, batchEnd, transferEnd;
    private bool transferring;
    private byte[]? record;
    private int recordOffset, priorEconomy, revisionBeforeAdoption;
    private float lastSend;
    private Task<HeroPairStore>? loading;
    private (int End,bool More)? adopting;
    private readonly List<string> receiving = new List<string>();
    private readonly MemoryStream recordChunks=new();
    internal Task PendingWrite => Store?.PendingWrite ?? Task.CompletedTask;
    internal bool Busy => loading!=null || !PendingWrite.IsCompletedSuccessfully;
    internal bool BlocksHistory => Busy || adopting.HasValue;
    internal int DurableRevision => adopting.HasValue ? revisionBeforeAdoption : Store?.DurableRevision ?? 0;
    internal int ConfirmedRevision => confirmed;
    internal bool Reconciled => reconciled;
    internal bool Ready => reconciled && !Busy && acknowledged == Store.Head;

    internal HeroPairSession(NetworkSession room,string directory,string identity)
    {
        this.room=room;
        this.directory=directory;
        Local=identity;
    }

    internal static string ProfileDirectory()
    {
#if THOIFNET_TEST
        if (Plugin.Isolated && PairStartupTest.Profile is string profile) return profile;
        if (HeroPairTest.Enabled || HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_PAIR_PROFILE")!=null) return Environment.GetEnvironmentVariable("THOIFNET_PAIR_PROFILE");
        if (Plugin.Isolated) return Path.Combine(Plugin.SaveDirectory,"HeroPair");
#endif
        return Path.Combine(Paths.ConfigPath,"THOIFNet-Hero");
    }

    internal static void ShowPending(HeroPairStore store,SettlementBasis basis,string local)
    {
        Plugin.Instance.PairNotice=HeroPairStartup.PendingNotice(store,basis,local);
        Plugin.Log.LogInfo($"HERO pending pair={store.Pair} run={basis.Run} head={store.Head} {Plugin.Instance.PairNotice}");
    }

    internal string EntryTip => Path.Combine(directory, Local + ".entry-tip");

    // Only exchange availability for this connection. Never import DLC ownership into a save.
    internal HeroDlc SharedDlc { get; private set; }
    internal void Hello()
    {
        var game=BaseMonoSingleTon<GameManager>.Instance;
        if(game.恋恋DLC) SharedDlc|=HeroDlc.Koishi;
        if(game.妹红辉夜DLC) SharedDlc|=HeroDlc.MokouKaguya;
        if(game.未确定DLC) SharedDlc|=HeroDlc.Third;
        room.Send(Message.PairHello, w => Protocol.WritePairHello(w, Local, SharedDlc, LocalDualCombat));
    }

    internal void Poll()
    {
        if(loading?.IsCompleted==true)
        {
            Store=loading.GetAwaiter().GetResult();
            loading=null;
            if (Store.Current?.Open is SettlementBasis pending)
                Plugin.Log.LogInfo($"HERO pair pending run={pending.Run} projected={string.Join(",",pending.Scores.Select(s=>s.Reward))}");
            if (!room.Host) room.Send(Message.PairOffer,w=>{w.Put(Store.Lines.Count);w.Put(Store.Head);});
        }
        if(adopting is not { } batch || Busy) return;
        adopting=null;
        if (!room.Host && Store.Current is HeroPairCommit record && CoopSession.HeroInFlow is HeroRun active)
        {
            if(active.CampProgressChanged(record.Camp)) active.RestoreCampProgress(record.Camp);
            if(record.Open!=null && priorEconomy!=record.EconomyRevision)
                for(int actor=1;actor<=2;actor++) RestoreMeta(active.Personal(actor),actor);
        }
        if(batch.More) return;
        if(room.Host) {requestedHead=null;SyncHost(batch.End);return;}
        reconciled=true;acknowledged=Store.Head;Plugin.Instance.PairNotice="";
#if THOIFNET_TEST
        if (HeroPairTest.DropAcknowledgement(Store) || HeroTradeTest.DropAck(Store)) return;
#endif
        room.Send(Message.PairAck,w=>{w.Put(Store.Lines.Count);w.Put(Store.Head);});
    }

    internal void FlushWrites()
    {
#if THOIFNET_TEST
        using var wp0=new Wp0MeasurementTest.Segment("Pair.FlushWrites");
#endif
        if(loading!=null) {loading.GetAwaiter().GetResult();Poll();}
        PendingWrite.GetAwaiter().GetResult();
        if(adopting.HasValue) {Poll();PendingWrite.GetAwaiter().GetResult();}
    }

    internal IEnumerable<object?> WaitForWrites()
    {
        while(loading!=null || adopting.HasValue || !PendingWrite.IsCompletedSuccessfully)
        {
            foreach(var frame in TransitionCoroutine.WaitFor((Task?)loading ?? PendingWrite)) yield return frame;
            // Applying a loaded/adopted batch can queue another write on the host.
            Poll();
        }
    }

    private void CheckPrefix(int revision,string head)
    {
        if (revision<0 || revision>Store.Lines.Count || (revision==0?"":Store.Lines[revision-1].Substring(0,64))!=head)
            throw new InvalidDataException("配对档历史分叉，双方副本已保留");
    }

    private void SendFrom(int first)
    {
        sent=batchStart=first;
        transferEnd=Store.Lines.Count;
        batchEnd=batchStart+Math.Min(Protocol.PairBatchSize,transferEnd-batchStart);
        transferring=true;
    }

    internal void SendHistory()
    {
        if(!room.Connected) return;
        if(!transferring && room.Host && reconciled && sent<DurableRevision) SendFrom(sent);
        if(!transferring || batchEnd>DurableRevision) return;
        int mtu=room.MaxReliableDatagram;
        int budget=room.PairSendBudget;
        // Charge one full datagram per chunk or batch marker, including small tails.
        for(int packets=budget/mtu;packets>0;packets--)
        {
            if(sent<batchEnd)
            {
                record ??= Encoding.UTF8.GetBytes(Store.Lines[sent]);
                if(record.Length>Protocol.PairRecordLimit) throw new InvalidDataException("配对档提交长度错误");
                int length=Math.Min(mtu-2,record.Length-recordOffset);
                bool last=recordOffset+length==record.Length;
                var w=room.BeginMessage(Message.PairRecord);
                w.Put(last);w.Put(record,recordOffset,length);
                room.SendWritten(Message.PairRecord);
                if(last) {record=null;recordOffset=0;sent++;}
                else recordOffset+=length;
                continue;
            }
            string head=sent==0?"":Store.Lines[sent-1].Substring(0,64);
            bool more=sent<transferEnd;
            room.Send(Message.PairEnd,w=>{w.Put(batchStart);w.Put(sent);w.Put(head);w.Put(more);});
            if(!more)
            {
                transferring=false;lastSend=UnityEngine.Time.realtimeSinceStartup;
                return;
            }
            batchStart=sent;batchEnd=sent+Math.Min(Protocol.PairBatchSize,transferEnd-sent);
            if(batchEnd>DurableRevision) return;
        }
    }

    internal void RetryAcknowledgement()
    {
        if (room.Host && reconciled && !transferring && !Busy && !Ready && sent==Store.Lines.Count &&
            room.PairIdle && UnityEngine.Time.realtimeSinceStartup-lastSend>=2f)
        {
            Plugin.Log.LogInfo($"HERO pair resend revisions {confirmed}..{Store.Lines.Count}");
            SendFrom(confirmed);
        }
    }

    private void SyncHost(int guestRevision)
    {
        // Only after joining the two histories can the new host settle an
        // interrupted run. Finish uses the recorded players and original basis.
        if (Store.Current?.Open is SettlementBasis pending) Store.Finish(pending.Run);
        reconciled=true; confirmed=guestRevision;
        SendFrom(guestRevision);
    }

    internal void Read(Message type,NetDataReader r)
    {
        if (type==Message.PairHello)
        {
            if (Remote!="") throw new InvalidDataException("玩家身份重复握手");
            var hello = Protocol.ReadPairHello(r);
            Remote = hello.Identity;
            PeerDualCombat = hello.DualCombat;
            SharedDlc &= hello.Dlc;
            loading=Task.Run(()=>new HeroPairStore(directory,Local,Remote,background:true));
            return;
        }
        if (Store==null) throw new InvalidDataException("配对档尚未交换身份");
        switch(type)
        {
            case Message.PairOffer when room.Host && !offered:
                offered=true;
                int revision=r.GetInt(); string head=Protocol.ReadString(r,64);
                if (revision>Store.Lines.Count)
                {
                    requestedRevision=revision; requestedHead=head;
                    room.Send(Message.PairFetch,w=>{w.Put(Store.Lines.Count);w.Put(Store.Head);});
                }
                else {CheckPrefix(revision,head); SyncHost(revision);}
                break;
            case Message.PairFetch when !room.Host && !offered && !reconciled:
                offered=true;
                int from=r.GetInt(); CheckPrefix(from,Protocol.ReadString(r,64)); SendFrom(from);
                break;
            case Message.PairRecord when !room.Host || requestedHead!=null:
                if(receiving.Count>=Protocol.PairBatchSize) throw new InvalidDataException("配对档批次过长");
                bool last=Protocol.ReadPairChunk(r,(int)recordChunks.Length);
                recordChunks.Write(r.GetRemainingBytesSpan());
                if(last)
                {
                    try {receiving.Add(historyEncoding.GetString(recordChunks.GetBuffer(),0,(int)recordChunks.Length));}
                    catch(DecoderFallbackException ex) {throw new InvalidDataException("配对档提交编码错误",ex);}
                    recordChunks.SetLength(0);
                }
                break;
            case Message.PairEnd when !room.Host || requestedHead!=null:
                int start=r.GetInt(), end=r.GetInt(); string digest=Protocol.ReadString(r,64);
                Protocol.Require(r,1);
                byte moreFlag=r.GetByte();bool more=moreFlag==1;
                if (moreFlag>1 || recordChunks.Length!=0 || start<0 || (long)start+receiving.Count!=end || (more && receiving.Count!=Protocol.PairBatchSize) ||
                    (room.Host && (more ? end>=requestedRevision : end!=requestedRevision || digest!=requestedHead)))
                    throw new InvalidDataException("配对档批次不完整");
                if(r.AvailableBytes!=0) throw new InvalidDataException("配对档批次包含额外数据");
                priorEconomy=Store.Current?.EconomyRevision ?? 0;
                revisionBeforeAdoption=Store.DurableRevision;
                Store.Adopt(start,receiving,digest);
                receiving.Clear();
                adopting=(end,more);
                break;
            case Message.PairAck when room.Host && reconciled:
                int committed=r.GetInt(); string ack=Protocol.ReadString(r,64); CheckPrefix(committed,ack);
                confirmed=Math.Max(confirmed,committed);
                if (committed==Store.Lines.Count) { acknowledged=ack; Plugin.Instance.PairNotice=""; }
                break;
            default: throw new InvalidDataException("配对档消息方向或阶段错误");
        }
    }

    internal int Owner(int actor) => Store.Index((actor==1)==room.Host ? Local : Remote);

    internal static HeroMeta Native(PlayerData d) => new HeroMeta {
        ObtainedGem=d.得到过宝石, UnknownShop=d.解锁局外购买未知 || d.CoinOut>150 || d.通关过勇者模式铃仙>0, Completions=d.通关次数, MaxDifficulty=d.MaxLevel, Coins=d.CoinOut, Strength=d.StrengthValue, PropSlots=d.PropSlotCountHero, CardSlots=d.SpellCardSlotCountHero,
        Owned=d.Knapsack.ToArray(), Unlocked=d.Unlock.ToArray(), Cards=d.CurSp1.ToArray(), Props=d.CurProp1.ToArray(),
        Hots=d.Hots.ToArray(), Clears=d.通关过勇者模式铃仙, Granted=d.勇者模式已发放奖励数组.ToArray(), PendingGrants=d.勇者模式待发放奖励数组.ToArray(),
        Teaching=TeachingOf(d), SeenPopups=d.已看过弹窗.Distinct().ToArray()
    };

    private static HeroTeaching TeachingOf(PlayerData d) =>
        (d.局内商店教学 ? HeroTeaching.InnerShop : 0) |
        (d.局外商店教学 ? HeroTeaching.OuterShop : 0) |
        (d.难度选择教学 ? HeroTeaching.Difficulty : 0) |
        (d.奖励界面教学 ? HeroTeaching.Reward : 0) |
        (d.符卡次数教学 ? HeroTeaching.SpellUses : 0) |
        (d.战斗重开教学 ? HeroTeaching.Retry : 0) |
        (d.最终结算教学 ? HeroTeaching.Settlement : 0) |
        (d.看过难度选择界面提示 ? HeroTeaching.DifficultyNotice : 0) |
        (d.解锁局外购买未知提示 ? HeroTeaching.UnknownShop : 0) |
        (d.看过通关铃仙的弹窗 ? HeroTeaching.Reisen : 0) |
        (d.提示过符卡融合 ? HeroTeaching.SpellMerge : 0);

    internal static void ApplyTeaching(PlayerData d,HeroTeaching teaching,IEnumerable<string> popups)
    {
        d.局内商店教学|=(teaching&HeroTeaching.InnerShop)!=0;
        d.局外商店教学|=(teaching&HeroTeaching.OuterShop)!=0;
        d.难度选择教学|=(teaching&HeroTeaching.Difficulty)!=0;
        d.奖励界面教学|=(teaching&HeroTeaching.Reward)!=0;
        d.符卡次数教学|=(teaching&HeroTeaching.SpellUses)!=0;
        d.战斗重开教学|=(teaching&HeroTeaching.Retry)!=0;
        d.最终结算教学|=(teaching&HeroTeaching.Settlement)!=0;
        d.看过难度选择界面提示|=(teaching&HeroTeaching.DifficultyNotice)!=0;
        d.解锁局外购买未知提示|=(teaching&HeroTeaching.UnknownShop)!=0;
        d.看过通关铃仙的弹窗|=(teaching&HeroTeaching.Reisen)!=0;
        d.提示过符卡融合|=(teaching&HeroTeaching.SpellMerge)!=0;
        foreach(var popup in popups)
            if(!d.已看过弹窗.Contains(popup)) d.已看过弹窗.Add(popup);
    }

    internal void SyncGuestTeaching(HeroRun run)
    {
        CoopSession.AssertHeroFlow();
        var d=run.Personal(2);
        var flags=TeachingOf(d);
        if(flags==run.SentTeaching)
        {
            bool changed=false;
            foreach(var popup in d.已看过弹窗)
                if(!run.SentPopups.Contains(popup)) {changed=true;break;}
            if(!changed) return;
        }
        var popups=d.已看过弹窗.Where(p=>!run.SentPopups.Contains(p)).Distinct().ToArray();
        room.Send(Message.HeroTeaching,w=>{
            w.Put(room.Epoch); w.Put((ushort)flags); w.Put((ushort)popups.Length);
            foreach(var popup in popups) w.Put(popup);
        });
        run.SentTeaching=flags;
        run.SentPopups.UnionWith(popups);
    }

    internal void ReceiveTeaching(NetDataReader reader)
    {
        Protocol.Require(reader,8);
        var epoch=reader.GetUInt();
        var flags=(HeroTeaching)reader.GetUShort();
        int count=reader.GetUShort();
        if(!room.Host || (flags&~HeroTeaching.All)!=0 || count>reader.AvailableBytes/2)
            throw new InvalidDataException("无效的勇者教学进度");
        var popups=new string[count];
        for(int i=0;i<count;i++) popups[i]=Protocol.ReadString(reader,128);
        if(epoch==room.Epoch && CoopSession.HeroInFlow is {Leaving:false} run)
            ApplyTeaching(run.Personal(2),flags,popups);
    }

    private HeroMeta[]? CaptureTeaching(HeroRun run,HeroMeta[]? players)
    {
        for(int actor=1;actor<=2;actor++)
        {
            var d=run.Personal(actor);
            int owner=Owner(actor);
            var m=(players ?? Store.Current!.Players)[owner];
            var flags=m.Teaching|TeachingOf(d);
            bool changed=flags!=m.Teaching;
            if(!changed)
                foreach(var popup in d.已看过弹窗)
                    if(Array.IndexOf(m.SeenPopups,popup)<0) {changed=true;break;}
            if(!changed) continue;
            players ??= Store.Current!.Players.Select(p=>p.Copy()).ToArray();
            players[owner].Teaching=flags;
            players[owner].SeenPopups=m.SeenPopups.Union(d.已看过弹窗).ToArray();
        }
        return players;
    }

    internal void RestoreMeta(PlayerData d,int actor)
    {
        var record=Store.Current!;
        var m=record.Players[Owner(actor)];
        if(record.NativeVictory>=0)
        {
            d.结束过一轮转斗=true;
            d.勇者模式胜利=record.NativeVictory;
        }
        d.得到过宝石=m.ObtainedGem;
        d.解锁局外购买未知=m.UnknownShop || m.Coins>150 || m.Clears>0;
        d.CoinOut=d.CoinOut1=m.Coins; d.StrengthValue=m.Strength;
        d.PropSlotCountHero=m.PropSlots; d.SpellCardSlotCountHero=m.CardSlots;
        d.Knapsack=m.Owned.ToList(); d.Unlock=m.Unlocked.ToList(); d.CurSp1=m.Cards.ToList(); d.CurProp1=m.Props.ToList();
        d.通关次数=m.Completions; d.MaxLevel=m.MaxDifficulty; d.Hots=m.Hots.ToList(); d.通关过勇者模式铃仙=m.Clears;
        d.勇者模式已发放奖励数组=m.Granted.ToList(); d.勇者模式待发放奖励数组=m.PendingGrants.ToList();
        ApplyTeaching(d,m.Teaching,m.SeenPopups);
    }

    internal void Open(HeroRun run)
    {
        if (room.Host)
        {
            if(!Ready) throw new InvalidOperationException("双方配对档尚未核对");
            var defaults=new HeroMeta[2];
            for(int actor=1;actor<=2;actor++) defaults[Owner(actor)]=Native(run.Personal(actor));
            Store.Begin(Guid.NewGuid().ToString("N"),Local,defaults);
        }
        if(Store.Current?.Open?.Authority!=(room.Host?Local:Remote))
            throw new InvalidDataException("缺少本局权威基线");
        for(int actor=1;actor<=2;actor++) RestoreMeta(run.Personal(actor),actor);
        run.RestoreCampProgress(Store.Current!.Camp);
    }

    internal bool Capture(HeroRun run, int? departingLevel = null, string? phase=null, BattleReward[]? rewards=null, string? operation=null,HeroEnding? ending=null,HeroMeta[]? players=null,bool atomic=false,bool preserveScores=false)
    {
        if (run.Leaving) return false;
        bool passive=operation==null && !departingLevel.HasValue && (phase==null || phase=="camp") &&
            rewards==null && ending==null && players==null;
        var decision=run.PairBoundary.DecideCapture(Store.Current?.Open,atomic,room.Host,passive,preserveScores);
        if (decision!=HeroCaptureDecision.Write) return HeroPairBoundary.CaptureSucceeded(decision);
        var open=Store.Current!.Open!;
        players=CaptureTeaching(run,players);
        var camp=run.CampProgressChanged(Store.Current.Camp)?run.CampProgress():null;
        bool changed=false;
        if (!preserveScores)
            for(int actor=1;actor<=2;actor++)
            {
                var player=run.Personal(actor);
                var score=open.Scores[Owner(actor)];
                if(player.CoinTotal!=score.CoinTotal || player.Out.Count!=score.History.Length) {changed=true; break;}
                for(int i=0;i<player.Out.Count;i++)
                {
                    var row=player.Out[i]; var saved=score.History[i];
                    if(row.Item1!=saved.Level || row.Item2!=saved.First || row.Item3!=saved.Second) {changed=true; break;}
                }
            }
        if (!changed && camp==null && players==null && !departingLevel.HasValue && phase==null && ending==null) return true;
        var basis=new SettlementBasis {GemOwner=run.GemOwner,Ending=ending,Run=open.Run,Authority=open.Authority,Phase=phase ?? open.Phase,Attempt=open.Attempt,Level=open.Level,Rewards=rewards ?? open.Rewards};
        if (departingLevel.HasValue)
        {
            basis.Rewards=null; basis.Phase="battle"; basis.Level=departingLevel.Value; basis.Attempt=Guid.NewGuid().ToString("N");
        }
        if (preserveScores)
        {
            for(int i=0;i<open.Scores.Length;i++)
            {
                basis.Scores[i].CoinTotal=open.Scores[i].CoinTotal;
                basis.Scores[i].History=open.Scores[i].History.Select(g=>new HeroGrade {
                    Level=g.Level, First=g.First, Second=g.Second,
                    BaseAward=g.BaseAward, NoAttackAward=g.NoAttackAward, NoHitAward=g.NoHitAward
                }).ToArray();
            }
        }
        else
            for(int actor=1;actor<=2;actor++)
            {
                var player=run.Personal(actor);
                var score=basis.Scores[Owner(actor)];
                score.CoinTotal=player.CoinTotal;
                score.History=player.Out.Select(row=>{
                    var award=BaseSingleTon<ConfigManager>.Instance.cfgHeroModeLevelAward[row.Item1];
                    return new HeroGrade { Level=row.Item1, First=row.Item2, Second=row.Item3,
                        BaseAward=award.baseAward, NoAttackAward=award.noAttackAwardOut, NoHitAward=award.noHitAwardOut };
                }).ToArray();
            }
        Store.Checkpoint(basis,operation,players,camp);
        return true;
    }

    internal void Trade(string operation,int actor,int delta,int strength,int? item)
    {
        if (!room.Host || !room.Connected || !Ready || Plugin.Instance.LeavingRoom || CoopSession.HeroInFlow?.Leaving!=false)
            throw new InvalidOperationException("配对交易尚未就绪");
        Store.Trade(operation,actor==1?Local:Remote,delta,strength,item);
        RestoreMeta(CoopSession.RequireHeroFlow().Personal(actor),actor);
    }

    internal void SavePurchase(string operation,int actor,HeroMeta result)
    {
        var run=CoopSession.RequireHeroFlow();
        Store.SavePurchase(operation,actor==1?Local:Remote,result,run.Personal(actor).CoinTotal,run.CampProgress());
        RestoreMeta(run.Personal(actor),actor);
    }

    internal void QueueClose(HeroRun run)
    {
        if(room.Host && Store.Current?.Open is SettlementBasis open)
        {
            // Under 2.0 diverged dual-client battles, never merge live P1 with stale P2 on close;
            // settle directly from the last committed synchronized SettlementBasis.
            if(run.PairBoundary.ShouldCaptureOnClose())
            {
                // A reward/camp interruption may occur between native changes and
                // their checkpoint. Only committed choices may change the scores.
                Capture(run,preserveScores:open.Phase is "reward" or "camp");
            }
            Store.Finish(open.Run);
        }
        else if(room.Host && Store.Current?.Final!=null && CaptureTeaching(run,null) is HeroMeta[] players)
        {
            Store.SaveFinalTeaching(players);
        }
    }
}
