using System.Collections.Generic;

namespace THOIFNet;

internal enum ActionStatus : byte { Accepted=1, Rejected, Expired, Cancelled, Completed, LocalTimedOut, LocalCancelled }
internal enum ActionMode : byte { None, Sprint, Fly, Jump, Shoot, SpellE, SpellQ, DefaultShoot }

internal readonly struct ActionResult
{
    internal readonly uint Edge,Version;
    internal readonly ushort Button;
    internal readonly ActionStatus Status;
    internal readonly ActionMode Mode;
    internal readonly float StartedAt;
    internal static bool Sustained(ActionMode mode)=>mode is ActionMode.Sprint or ActionMode.Fly or ActionMode.Shoot or ActionMode.DefaultShoot;
    internal static ushort ButtonFor(ActionMode mode)=>mode switch
    {
        ActionMode.Sprint or ActionMode.Fly=>32,
        ActionMode.Jump=>16,
        ActionMode.Shoot or ActionMode.DefaultShoot=>64,
        ActionMode.SpellE=>128,
        ActionMode.SpellQ=>256,
        _=>throw new System.ArgumentOutOfRangeException(nameof(mode))
    };

    internal ActionResult(uint edge,ushort button,ActionStatus status,ActionMode mode=ActionMode.None,float startedAt=0,uint version=1)
    {
        Edge=edge;Button=button;Status=status;Mode=mode;StartedAt=startedAt;Version=version;
    }

    internal ActionResult End(ActionStatus status)=>new ActionResult(Edge,Button,status,Mode,StartedAt,2);
}

internal sealed class PendingActions
{
    internal const int Capacity=128;
    internal const float Timeout=2f;
    private readonly Dictionary<uint,(ushort Button,float Deadline,bool Released,ActionResult Result)> entries=new();
    private readonly List<uint> expired=new();
    internal int Count=>entries.Count;

    internal bool TryAdd(uint edge,ushort button,float now)
    {
        if(entries.Count==Capacity) return false;
        entries.Add(edge,(button,now+Timeout,false,default));
        return true;
    }

    internal bool Resolve(ActionResult result)
    {
        if(!entries.TryGetValue(result.Edge,out var entry) || entry.Button!=result.Button ||
            !Protocol.Newer(result.Version,entry.Result.Version)) return false;
        if(result.Status==ActionStatus.Accepted && ActionResult.Sustained(result.Mode))
            entries[result.Edge]=(entry.Button,entry.Released?entry.Deadline:float.PositiveInfinity,entry.Released,result);
        else entries.Remove(result.Edge);
        return true;
    }

    internal void Release(uint edge,float now)
    {
        if(entries.TryGetValue(edge,out var entry))
            entries[edge]=(entry.Button,entry.Result.Status==ActionStatus.Accepted?now+Timeout:entry.Deadline,true,entry.Result);
    }

    internal void Expire(float now,System.Action<ActionResult> finish)
    {
        expired.Clear();
        foreach(var entry in entries)
            if(now>entry.Value.Deadline) expired.Add(entry.Key);
        foreach(var id in expired)
        {
            var entry=entries[id];
            entries.Remove(id);
            finish(new ActionResult(id,entry.Button,ActionStatus.LocalTimedOut,entry.Result.Mode,entry.Result.StartedAt,0));
        }
    }

    internal void Clear(System.Action<ActionResult> finish)
    {
        foreach(var entry in entries)
            finish(new ActionResult(entry.Key,entry.Value.Button,ActionStatus.LocalCancelled,
                entry.Value.Result.Mode,entry.Value.Result.StartedAt,0));
        entries.Clear();
    }
}
