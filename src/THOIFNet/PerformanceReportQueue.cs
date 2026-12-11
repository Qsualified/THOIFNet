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

    // At shutdown, wait for the entire chain. The game thread publishes each job's result.
    internal void Wait() => ((IAsyncResult)tail).AsyncWaitHandle.WaitOne();
}
