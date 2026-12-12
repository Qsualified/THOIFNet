using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace THOIFNet;

// The game thread owns the queue. Only the captured write jobs run in the background.
internal sealed class PerformanceReportQueue
{
    private readonly Queue<(Task Work,string Path,bool Manual)> pending=new();
    private Task tail=Task.CompletedTask;

    internal void Enqueue(string path,bool manual,Action write)
    {
        tail=tail.ContinueWith(_=>write(),CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
        pending.Enqueue((tail,path,manual));
    }

    internal bool TryTakeCompleted(out (Task Work,string Path,bool Manual) report)
    {
        if(pending.TryPeek(out report) && report.Work.IsCompleted)
        {
            pending.Dequeue();
            return true;
        }
        return false;
    }

    private System.Diagnostics.Stopwatch? shutdown;
    internal bool Wait(int budgetMs)
    {
        shutdown ??= System.Diagnostics.Stopwatch.StartNew();
        if(!pending.TryPeek(out var report)) return false;
        var remaining=(int)Math.Max(0,budgetMs-shutdown.ElapsedMilliseconds);
        return report.Work.IsCompleted || ((IAsyncResult)report.Work).AsyncWaitHandle.WaitOne(remaining);
    }

    internal IEnumerable<string> Unfinished()
    {
        foreach(var report in pending)
            if(!report.Work.IsCompleted) yield return report.Path;
    }
}
