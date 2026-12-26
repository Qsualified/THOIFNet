#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace THOIFNet;

[Flags]
internal enum HeroTeaching : ushort
{
    InnerShop=1, OuterShop=2, Difficulty=4, Reward=8, SpellUses=16, Retry=32,
    Settlement=64, DifficultyNotice=128, UnknownShop=256, Reisen=512, SpellMerge=1024, All=2047
}

internal sealed class HeroMeta
{
    public int Coins, Strength, PropSlots, CardSlots, Clears, Completions, MaxDifficulty;
    public bool UnknownShop, ObtainedGem;
    public int[] Owned = {}, Unlocked = {}, Cards = {}, Props = {}, Hots = {}, Granted = {}, PendingGrants = {};
    public HeroTeaching Teaching;
    public string[] SeenPopups = {};
    internal HeroMeta Copy() => (HeroMeta)MemberwiseClone();
}

internal sealed class HeroCampProgress
{
    public Dictionary<string,string> Performances = new();
    public string[] IntermissionTcs = {};
    public int[] OldPatchIds = {}, CurCantRepeatPatchIDs = {};

}

internal sealed class HeroGrade
{
    public int Level, BaseAward, NoAttackAward, NoHitAward;
    public bool First, Second;
    [JsonIgnore] public int Reward => !First && Second ? 0 :
        checked(BaseAward + (First ? (Second ? NoAttackAward : NoHitAward) : 0));
}

internal sealed class HeroScore
{
    public int CoinTotal;
    public HeroGrade[] History = {};
    [JsonIgnore] public int Reward => checked(CoinTotal / 50 + History.Sum(g => g.Reward));
}

internal sealed class BattleReward
{
    internal const int TakeAll = -3;
    internal const int NoticeDone = -4;
    internal const int Equip = -5;
    public int Coins, Exchange;
    public int[] Breakdown = {};
    public float Multiplier = 1;
    public int Wallet;
    public bool HasAll;
    public int[] Items = {};
    public BattleNotice[] Notices = {};
    // -3 takes all, -2 awaits a choice, -1 exchanges, >=0 selects a native shop item.
    public int Choice = -2;
    public int Step, EquipPrompt, ExtraItem=-1, ExtraExchange;
    [JsonIgnore] internal bool Finished => Choice!=-2 && EquipPrompt==0 && ExtraItem<0;
    internal BattleReward Copy() => (BattleReward)MemberwiseClone();
}

internal sealed class BattleNotice
{
    public int Text, Value, Extra;
}

internal sealed class HeroHeat
{
    public int Id, FirstAward, RepeatAward;
    public int[] Items={};
    public bool[] First={false,false};
}

internal sealed class HeroEnding
{
    public string Reason="";
    public int Difficulty;
    public HeroHeat[] Heat={};
    public int Bonus(int index)=>Heat.Sum(h=>h.First[index]?h.FirstAward:h.RepeatAward);
}

internal sealed class SettlementBasis
{
    public string Run = "", Authority = "", Phase = "camp", Attempt = "", GemOwner = "";
    public int Level = -1;
    public BattleReward[]? Rewards;
    public HeroEnding? Ending;
    internal string EndReason=>Ending?.Reason ?? (Phase=="battle"?"failure":"abandon");
    internal int[] Credits()=>Scores.Select((s,i)=>checked(s.Reward+(Ending?.Bonus(i)??0))).ToArray();
    // The pair header fixes the ordering of both players. Each basis revision
    // inherits the previous economic operations through the commit parent.
    public HeroScore[] Scores = { new HeroScore(), new HeroScore() };
}

internal sealed class PendingSettlement
{
    public string Key="", Reason="";
    public int BasisRevision;
    public int[] Credits={};
}

internal sealed class RunSettlement
{
    public SettlementBasis Basis = null!;
    public string Reason = "";
    public int[] Credits = {};
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public ExpeditionExit? Expedition;
}

internal sealed class ExpeditionExit
{
    public uint Epoch { get; set; }
    public string Phase { get; set; } = "";
    public string Reason { get; set; } = "";
}

internal sealed class HeroPairCommit
{
    [JsonProperty(Required = Required.Always)] public int Format;
    [JsonProperty(Required = Required.Always)] public string Rules = "";
    public string Pair = "", Parent = "", Operation = "";
    public int Revision, EconomyRevision;
    public int PreviousVictory = -1;
    internal int NativeVictory => Final==null || Final.Reason=="abandon" && Final.Basis.Scores.All(s=>s.History.Length==0)
        ? PreviousVictory : Final.Reason=="victory" ? 1 : 0;
    public HeroMeta[] Players = {};
    public int[] SharedUnlocks = {};
    public HeroCampProgress Camp = new();
    public SettlementBasis? Open;
    public RunSettlement? Final;
    public PendingSettlement? Pending;
}

// The exact bytes of each revision are retained. A digest attests to those
// bytes, including both identities, the preceding revision and the operation.
internal sealed class HeroPairStore
{
    // Serialized pair history identifier, independent of the supported game build.
    internal const string Rules = "1.0.91/camp-1";
    internal readonly string First, Second, Pair, FilePath, PartsPath, BackupPartsPath;
    internal readonly List<string> Lines = new List<string>();
    internal HeroPairCommit? Current { get; private set; }
    internal string Head { get; private set; } = "";
    private readonly HashSet<string> operations = new HashSet<string>(StringComparer.Ordinal);
    private const int HistoryCacheEntries=4,HistoryCacheBytes=2*1024*1024;
    private static readonly List<(string Path,ValidatedLine[] Lines,long Bytes)> histories=new();
    private static long historyBytes;
    private readonly struct ValidatedLine
    {
        internal readonly string Text,Parent,Operation;
        internal ValidatedLine(string text,string parent,string operation)
        {Text=text;Parent=parent;Operation=operation;}
    }
    private const string Journal = "THOIFNet Pair Journal 1";
    private readonly bool background;
    private string segment = "";
    private string[]? legacy;
    internal Task PendingWrite { get; private set; } = Task.CompletedTask;
    private int durableRevision;
    internal int DurableRevision => System.Threading.Volatile.Read(ref durableRevision);

    internal static string Identity(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory,"player.id");
        if (!File.Exists(path) && Directory.EnumerateFiles(directory,"*.pair*").Any())
            throw new InvalidDataException("已有配对档缺少 player.id，请恢复原玩家身份");
        if (!File.Exists(path))
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                Write(tmp, Guid.NewGuid().ToString("N"));
                try { File.Move(tmp,path); }
                catch (IOException) when (File.Exists(path)) { /* Concurrent creator published first. */ }
            }
            finally { File.Delete(tmp); }
        }
        var id = File.ReadAllText(path);
        ValidateId(id);
        return id;
    }

    internal static void ValidateId(string id)
    {
        if (!Guid.TryParseExact(id,"N",out var value) || value == Guid.Empty || value.ToString("N") != id)
            throw new InvalidDataException("无效的勇者玩家身份");
    }

    internal HeroPairStore(string directory,string local,string remote,bool background=false)
    {
        this.background=background;
        ValidateId(local); ValidateId(remote);
        if (local == remote) throw new InvalidDataException("双方玩家身份相同，请选择独立的勇者档案目录");
        bool ordered = string.CompareOrdinal(local,remote) < 0;
        First = ordered ? local : remote; Second = ordered ? remote : local;
        Pair = First + "-" + Second;
        FilePath = Path.Combine(directory, Pair + ".pair");
        PartsPath = Path.Combine(directory,"parts");
        BackupPartsPath = Path.Combine(directory,"bak");
        if (File.Exists(FilePath)) Load(FilePath,PartsPath);
        else if (File.Exists(FilePath + ".bak"))
        {
            Load(FilePath + ".bak",BackupPartsPath);
            // A backup can be restored even if its entire primary segment directory was lost.
            legacy=Lines.ToArray();
        }
        durableRevision=Lines.Count;
    }

    internal int Index(string id) => id == First ? 0 : id == Second ? 1 :
        throw new InvalidDataException("玩家不属于此配对");
    internal bool Applied(string op) => operations.Contains(op);
    private static string Digest(string payload)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(payload))).Replace("-","").ToLowerInvariant();
    }

    private static string CheckedPayload(string line)
    {
        if (line.Length < 66 || line[64] != ' ') throw new InvalidDataException("配对档提交不完整");
        string payload = line.Substring(65);
        if (Digest(payload) != line.Substring(0,64)) throw new InvalidDataException("配对档校验失败");
        return payload;
    }

    private HeroPairCommit Parse(string payload,string previous,int revision)
    {
        var item = Deserialize(payload);
        if (item.Format != 1 || item.Rules != Rules || item.Pair != Pair || item.Parent != previous ||
            item.Revision != revision || item.EconomyRevision<0 || item.EconomyRevision>revision || string.IsNullOrEmpty(item.Operation) || item.Players?.Length != 2)
            throw new InvalidDataException("配对档格式、规则、身份或提交链不兼容");
        foreach (var player in item.Players)
            if (player == null || player.Coins < 0 || player.Strength < 0 || player.Owned == null ||
                player.Unlocked == null || player.Props == null || player.Cards == null || player.Hots == null ||
                player.Granted == null || player.PendingGrants == null || player.SeenPopups == null ||
                (player.Teaching & ~HeroTeaching.All)!=0)
                throw new InvalidDataException("配对档个人成长不完整");
        if(item.Camp?.Performances==null || item.Camp.IntermissionTcs==null ||
            item.Camp.OldPatchIds==null || item.Camp.CurCantRepeatPatchIDs==null)
            throw new InvalidDataException("配对档营地进度不完整");
        if (item.Open != null && item.Final != null) throw new InvalidDataException("配对档结算状态冲突");
        var basis = item.Open ?? item.Final?.Basis;
        if (basis != null)
        {
            ValidateId(basis.Run); Index(basis.Authority);
            if(basis.GemOwner!="") Index(basis.GemOwner);
            if (basis.Ending is HeroEnding end && (end.Reason is not ("victory" or "failure" or "abandon") ||
                end.Heat==null || end.Heat.Any(h=>h==null || h.First?.Length!=2 || h.Items==null || h.FirstAward<0 || h.RepeatAward<0) ||
                end.Reason!="victory" && end.Heat.Length!=0))
                throw new InvalidDataException("无效的已决终局");
            if ((basis.Phase != "camp" && basis.Phase != "battle" && basis.Phase != "reward") || basis.Scores?.Length != 2 ||
                basis.Scores.Any(s => s == null || s.CoinTotal < 0 || s.History == null) ||
                (basis.Phase == "reward" && (basis.Rewards?.Length != 2 || basis.Rewards.Any(r => r == null ||
                    r.Breakdown == null || r.Breakdown.Length is not (0 or 7) || r.Coins < 0 || r.Exchange < 0 || r.Items == null || r.Items.Length > 99 ||
                    r.Step < 0 || r.ExtraItem < -1 || r.ExtraExchange < 0 || r.EquipPrompt is not (0 or 110401 or 110402 or 110403) ||
                    (r.Choice==-2 && (r.EquipPrompt!=0 || r.ExtraItem>=0)) ||
                    r.Notices == null || r.Notices.Length > 4 || r.Notices.Any(n=>n==null ||
                        n.Text is not (56353025 or 30002 or (>=30011 and <=30017) or 110510)) ||
                    (r.Choice != -2 && r.Choice != -1 && !(r.Choice==BattleReward.TakeAll && r.HasAll && r.Items.Length>0) && !r.Items.Contains(r.Choice))))) ||
                (basis.Phase != "camp" && (basis.Level < 0 || string.IsNullOrEmpty(basis.Attempt))))
                throw new InvalidDataException("配对档结算依据不完整");
            if(basis.Ending is HeroEnding decided && ((decided.Reason=="abandon")!=(basis.Phase!="battle") ||
                decided.Reason=="victory" && basis.Scores.Any(s=>s.History.Length==0 || s.History.Last().Level!=basis.Level)))
                throw new InvalidDataException("终局类型或最后一关与结算依据不符");
        }
        if (item.Open != null)
        {
            var pending=item.Pending;
            if (pending==null || pending.Key!=Pair+"/"+item.Open.Run || pending.BasisRevision!=revision ||
                pending.Reason!=item.Open.EndReason ||
                !pending.Credits.SequenceEqual(item.Open.Credits()))
                throw new InvalidDataException("待核对记录与结算依据不符");
        }
        else if (item.Pending!=null) throw new InvalidDataException("已结束的局仍有待核对金额");
        if (item.Final != null && (basis == null ||
            item.Operation != "end/" + basis.Run && item.Operation != $"progress/{basis.Run}/{revision}" ||
            item.Final.Reason!=basis.EndReason || !item.Final.Credits.SequenceEqual(basis.Credits())))
            throw new InvalidDataException("配对档终局记录不匹配");
        if (item.Final?.Expedition is { } expedition &&
            (expedition.Epoch == 0 || expedition.Phase is not ("compass" or "equipment" or "loading" or "battle") ||
            expedition.Reason is not ("leave" or "disconnect") || item.Final.Reason != "abandon" ||
            basis!.Phase != "camp" || basis.Scores.Any(score=>score.History.Length!=0)))
            throw new InvalidDataException("配对档远征退出审计无效");
        return item;
    }

    private static HeroPairCommit Deserialize(string payload) =>
        JsonConvert.DeserializeObject<HeroPairCommit>(payload) ?? throw new InvalidDataException("配对档为空");

    private void Load(string path,string parts)
    {
        var cacheKey=Path.GetFullPath(path);
        ValidatedLine[]? cached;
        lock(histories)
        {
            var index=histories.FindIndex(entry=>entry.Path==cacheKey);
            cached=index<0?null:histories[index].Lines;
        }
        var validated=new List<ValidatedLine>(cached?.Length??0);
        string? tipPayload=null;
        // The open index remains a consistent snapshot across atomic replacement.
        using var file=new StreamReader(new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete));
        string? header=file.ReadLine();
        if(header==Journal)
        {
            string expected=file.ReadLine() ?? "";
            segment=file.ReadLine() ?? "";
            ValidateDigest(expected);ValidateDigest(segment);
            if(file.ReadLine()!=null) throw new InvalidDataException("配对档索引包含额外数据");
            var history=new Stack<string>();
            for(var id=segment;id!="";)
            {
                ValidateDigest(id);
                string part=File.ReadAllText(Path.Combine(parts,id));
                int newline=part.IndexOf('\n');
                if(newline<0 || Digest(part)!=id) throw new InvalidDataException("配对档分段校验失败："+id);
                history.Push(part.Substring(newline+1));
                id=part.Substring(0,newline);
            }
            foreach(var body in history)
            {
                using var lines=new StringReader(body);
                ReadLines(lines);
            }
            if(Head!=expected) throw new InvalidDataException("配对档索引与提交链不符："+path);
        }
        else
        {
            ReadLines(file);
            if(Lines.Count==0 || Head!=header) throw new InvalidDataException("配对档头与提交链不符："+path);
            legacy=Lines.ToArray();
        }
        // Only the tip is needed at runtime. Its object graph belongs to this store.
        if(tipPayload!=null) Current=Deserialize(tipPayload);
        // Count the UTF-16 text retained by the process, including validation metadata.
        long bytes=validated.Sum(line=>2L*(line.Text.Length+line.Parent.Length+line.Operation.Length));
        lock(histories)
        {
            var index=histories.FindIndex(entry=>entry.Path==cacheKey);
            if(index>=0)
            {
                historyBytes-=histories[index].Bytes;
                histories.RemoveAt(index);
            }
            if(bytes<=HistoryCacheBytes)
            {
                while(histories.Count>=HistoryCacheEntries || historyBytes+bytes>HistoryCacheBytes)
                {
                    historyBytes-=histories[0].Bytes;
                    histories.RemoveAt(0);
                }
                histories.Add((cacheKey,validated.ToArray(),bytes));
                historyBytes+=bytes;
            }
        }

        void ReadLines(TextReader reader)
        {
            for(string? line;(line=reader.ReadLine())!=null;)
            {
                var payload=CheckedPayload(line);
                int index=Lines.Count;
                ValidatedLine entry;
                // The exact line was validated for this pair and revision. Check its
                // parent again against the chain read from disk in this load.
                if(cached!=null && index<cached.Length && cached[index].Text==line && cached[index].Parent==Head)
                {
                    entry=cached[index];
                    tipPayload=payload;
                }
                else
                {
                    Current=Parse(payload,Head,index+1);
                    entry=new ValidatedLine(line,Current.Parent,Current.Operation);
                    tipPayload=null;
                }
                if(!operations.Add(entry.Operation)) throw new InvalidDataException("配对档操作重复");
                validated.Add(entry);
                Lines.Add(entry.Text);Head=line.Substring(0,64);
            }
        }
    }

    private static void ValidateDigest(string digest)
    {
        if(digest.Length!=64 || digest.Any(c=>c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("无效的配对档分段标识");
    }

    private static void Write(string path,string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(bytes,0,bytes.Length); stream.Flush(true);
    }

    // start is the sender's common prefix length. Verify the whole suffix
    // before modifying the local replica; identical retransmissions are no-ops.
    internal void Adopt(int start,IReadOnlyList<string> incoming,string end)
    {
        if (start < 0 || start > Lines.Count) throw new InvalidDataException("配对档缺少共同前序");
        string previous = start == 0 ? "" : Lines[start-1].Substring(0,64);
        var additions = new List<string>();
        var addedIds = new HashSet<string>();
        var tip = Current;
        for (int i = 0; i < incoming.Count; i++)
        {
            var line = incoming[i];
            int index = start+i;
            if (index < Lines.Count)
            {
                if (line != Lines[index]) throw new InvalidDataException("配对档历史分叉，双方副本已保留");
            }
            else
            {
                tip = Parse(CheckedPayload(line),previous,index+1);
                if (operations.Contains(tip.Operation) || !addedIds.Add(tip.Operation)) throw new InvalidDataException("配对档操作重复");
                additions.Add(line);
            }
            previous = line.Substring(0,64);
        }
        if (previous != end) throw new InvalidDataException("配对档传输不完整");
        if (additions.Count == 0) return;
        var parent=Head;
        int revision=Lines.Count+additions.Count;
        if(background)
        {
            var prior=PendingWrite;
            PendingWrite=Task.Run(async ()=>{
                await prior.ConfigureAwait(false);
                Persist(parent,end,additions);
                System.Threading.Volatile.Write(ref durableRevision,revision);
            });
        }
        else {Persist(parent,end,additions);durableRevision=revision;}
        Lines.AddRange(additions); operations.UnionWith(addedIds); Current=tip;Head=end;
    }

    private string PublishSegment(string previous,IReadOnlyList<string> lines)
    {
        var body=previous+"\n"+string.Join("\n",lines)+"\n";
        var id=Digest(body);
        PublishPart(Path.Combine(PartsPath,id),body);
        PublishPart(Path.Combine(BackupPartsPath,id),body);
        return id;
    }

    private static void PublishPart(string path,string body)
    {
        // A verified segment can be left behind if publishing its index was interrupted.
        if(!File.Exists(path))
        {
            var tmp=path+".tmp";
            File.Delete(tmp);
            Write(tmp,body);
            if(File.ReadAllText(tmp)!=body) throw new IOException("配对档分段回读校验失败");
            File.Move(tmp,path);
        }
        else if(File.ReadAllText(path)!=body) throw new IOException("已有配对档分段校验失败："+path);
    }

    private void Persist(string parent,string end,IReadOnlyList<string> additions)
    {
        var tmp = FilePath + ".tmp";
        using var mutex = new FileStream(FilePath+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var existing = File.Exists(FilePath);
        var prior = existing ? FilePath : FilePath+".bak";
        string? diskHead="";
        if(File.Exists(prior))
        {
            using var index=File.OpenText(prior);
            diskHead=index.ReadLine();
            if(diskHead==Journal)
            {
                diskHead=index.ReadLine();
                // An unchanged head alone cannot identify an intact index. Never
                // rotate a damaged or replaced index over the known-good backup.
                if(diskHead==parent && (index.ReadLine()!=segment || index.ReadLine()!=null))
                    throw new IOException("配对档索引已变化或损坏，请重新载入");
            }
            else if(segment!="") throw new IOException("配对档索引格式已变化，请重新载入");
        }
        if(diskHead!=parent)
            throw new IOException("配对档已被另一进程修改，请重新载入");
        Directory.CreateDirectory(PartsPath);
        Directory.CreateDirectory(BackupPartsPath);
        var previous=legacy==null ? segment : PublishSegment("",legacy);
        var next=PublishSegment(previous,additions);
        var body=Journal+"\n"+end+"\n"+next+"\n";
        if(File.Exists(tmp)) File.Delete(tmp);
        Write(tmp,body);
        if (File.ReadAllText(tmp) != body) throw new IOException("配对档临时文件校验失败");
        if (existing) File.Replace(tmp,FilePath,FilePath+".bak");
        else File.Move(tmp,FilePath);
        segment=next;legacy=null;
    }

    private void Commit(string op,HeroPairCommit next)
    {
        next.Operation=op; next.Format=1; next.Rules=Rules; next.Pair=Pair;
        next.Parent=Head; next.Revision=Lines.Count+1;
        next.EconomyRevision=op.StartsWith("trade/",StringComparison.Ordinal) || op.StartsWith("end/",StringComparison.Ordinal) ||
            op.StartsWith("choice/",StringComparison.Ordinal)
            ? next.Revision : Current?.EconomyRevision ?? 0;
        next.Pending=next.Open==null ? null : new PendingSettlement {
            Key=Pair+"/"+next.Open.Run, BasisRevision=next.Revision,
            Reason=next.Open.EndReason, Credits=next.Open.Credits()
        };
        var json=JsonConvert.SerializeObject(next);
        var hash=Digest(json);
        Adopt(Lines.Count,new[]{hash+" "+json},hash);
    }

    private HeroPairCommit Next() => JsonConvert.DeserializeObject<HeroPairCommit>(
        JsonConvert.SerializeObject(Current))!;

    internal void Begin(string run,string authority,HeroMeta[] nativeDefaults)
    {
        ValidateId(run); Index(authority);
        if (Applied("begin/"+run)) return;
        if (Current?.Open != null) throw new InvalidOperationException("上局尚待核对");
        var next = new HeroPairCommit { Players=Current?.Players ?? nativeDefaults, SharedUnlocks=Current?.SharedUnlocks ?? Array.Empty<int>(),
            Camp=Current?.Camp ?? new HeroCampProgress(),
            PreviousVictory=Current?.NativeVictory ?? -1, Open=new SettlementBasis { Run=run, Authority=authority } };
        Commit("begin/"+run,next);
    }

    internal void Trade(string op,string owner,int delta,int strength,int? purchased)
    {
        if (Applied("trade/"+op)) return;
        var next=Next();
        if (next.Open == null || next.Open.Ending!=null) throw new InvalidOperationException("尚未开始勇者局");
        var m=next.Players[Index(owner)];
        m.Coins=checked(m.Coins+delta); m.Strength=checked(m.Strength+strength);
        if (purchased.HasValue && !m.Owned.Contains(purchased.Value)) m.Owned=m.Owned.Append(purchased.Value).ToArray();
        Commit("trade/"+op,next);
    }

    internal void SavePurchase(string operation,string owner,HeroMeta result,int coinTotal,HeroCampProgress? camp=null)
    {
        if (Applied("trade/"+operation)) return;
        var next=Next();
        if (next.Open==null || next.Open.Ending!=null) throw new InvalidOperationException("购买缺少当前勇者局");
        int index=Index(owner);
        next.Players[index]=result;
        if(camp!=null) next.Camp=camp;
        next.Open.Scores[index].CoinTotal=coinTotal;
        Commit("trade/"+operation,next);
    }

    internal void Checkpoint(SettlementBasis basis,string? operation=null,HeroMeta[]? players=null,HeroCampProgress? camp=null)
    {
        if (Current?.Open?.Run != basis.Run || Current.Open.Authority != basis.Authority)
            throw new InvalidOperationException("结算依据不属于当前局");
        if (Current.Open.Ending!=null) return;
        if (players==null && camp==null && JsonConvert.SerializeObject(Current.Open)==JsonConvert.SerializeObject(basis)) return;
        var next=Next(); next.Open=basis;
        if(players!=null) next.Players=players;
        if(camp!=null) next.Camp=camp;
        Commit(operation ?? "basis/"+basis.Run+"/"+(Lines.Count+1),next);
    }

    internal void SaveFinalTeaching(HeroMeta[] players)
    {
        var next=Next();
        next.Players=players;
        Commit($"progress/{next.Final!.Basis.Run}/{next.Revision+1}",next);
    }

    internal void Finish(string run, ExpeditionExit? expedition=null)
    {
        if (Applied("end/"+run)) return;
        var next=Next();
        var basis=next.Open ?? throw new InvalidOperationException("缺少结算依据");
        if (basis.Run!=run) throw new InvalidOperationException("结算属于另一局");
        bool battle=basis.Phase=="battle" && basis.EndReason!="victory";
        if (battle)
            foreach (var score in basis.Scores)
                score.History=score.History.Append(new HeroGrade { Level=basis.Level, Second=true }).ToArray();
        var credits=basis.Credits();
        for(int i=0;i<credits.Length;i++)
        {
            var meta=next.Players[i];
            meta.Coins=checked(meta.Coins+credits[i]);
            if(basis.Ending is not {Reason:"victory"} win) continue;
            meta.Completions++;
            if(meta.MaxDifficulty<=win.Difficulty) meta.MaxDifficulty=Math.Min(4,meta.MaxDifficulty+1);
            if(basis.Scores[i].History.Last().Level==16) meta.Clears=1;
            foreach(var h in win.Heat.Where(h=>h.First[i]))
            {
                meta.Hots=meta.Hots.Append(h.Id).ToArray();
                meta.Owned=meta.Owned.Concat(h.Items).Distinct().ToArray();
            }
        }
        next.Final=new RunSettlement {Basis=basis,Reason=basis.EndReason,Credits=credits,Expedition=expedition};
        next.Open=null;
        Commit("end/"+run,next);
    }
}
