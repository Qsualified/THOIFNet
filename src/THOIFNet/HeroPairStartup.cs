using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace THOIFNet;

internal sealed class HeroPairStartup
{
    private readonly Task<(string Notice,string Log,bool Error)> scan;
    private bool superseded;

    internal HeroPairStartup(string directory) => scan=Task.Run(()=>InspectPending(directory));
    internal void Supersede() => superseded=true;
    internal bool Completed => scan.IsCompleted;

    // The Unity thread polls the completed task and owns all notice updates.
    internal bool TryTake(out (string Notice,string Log,bool Error) result)
    {
        result=scan.GetAwaiter().GetResult();
        return !superseded && result.Notice.Length!=0;
    }

    internal static (string Notice,string Log,bool Error) InspectPending(string directory)
    {
        (string Notice,string Log,bool Error) result=("", "", false);
        try
        {
            if(!Directory.Exists(directory)) return result;
            string local=HeroPairStore.Identity(directory);
            var pairs=Directory.GetFiles(directory,"*.pair*").Select(Path.GetFileName)
                .Where(name=>name.EndsWith(".pair") || name.EndsWith(".pair.bak"))
                .Select(name=>name.Split('.')[0]).Distinct();
            foreach(var key in pairs)
            {
                var members=key.Split('-');
                if(members.Length!=2 || !members.Contains(local))
                    throw new InvalidDataException("玩家身份与已有配对档不符："+key);
                var store=new HeroPairStore(directory,local,members[0]==local?members[1]:members[0]);
                if(store.Current?.Open is SettlementBasis basis)
                {
                    string notice=PendingNotice(store,basis,local);
                    result=(notice,$"HERO pending pair={store.Pair} run={basis.Run} head={store.Head} {notice}",false);
                }
            }
            return result;
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            string notice="勇者配对档需要恢复："+ex.Message;
            return (notice,notice,true);
        }
    }

    internal static string PendingNotice(HeroPairStore store,SettlementBasis basis,string local) =>
        "上局结算待同组核对，预计个人收益 "+basis.Credits()[store.Index(local)]+"，尚未计入钱包";
}
