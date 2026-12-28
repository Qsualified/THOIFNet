#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;

namespace THOIFNet;

// Unity normally drives nested iterators separately. Keep failures on the parent
// test's path and unwind every active iterator on failure or cancellation.
internal static class TrialDriverTest
{
    internal static IEnumerable<object?> Run(IEnumerator body, Action tick, Action<Exception> failed,
        bool propagate = true, Func<IEnumerator, bool>? yieldToEngine = null)
    {
        var pending = new Stack<IEnumerator>();
        pending.Push(body);
        try
        {
            while (pending.Count > 0)
            {
                object? value;
                try
                {
                    tick();
                    var current = pending.Peek();
                    if (!current.MoveNext())
                    {
                        (pending.Pop() as IDisposable)?.Dispose();
                        continue;
                    }
                    value = current.Current;
                    if (value is IEnumerator child && yieldToEngine?.Invoke(child) != true)
                    {
                        pending.Push(child);
                        continue;
                    }
                }
                catch (Exception error)
                {
                    failed(error);
                    if (propagate) throw;
                    yield break;
                }
                yield return value;
            }
        }
        finally
        {
            while (pending.Count > 0) (pending.Pop() as IDisposable)?.Dispose();
        }
    }

    internal static IEnumerator Wait(Func<bool> ready, double seconds, Func<double> now,
        Func<string> describe, Func<string?>? failure = null)
    {
        double deadline = now() + seconds;
        while (true)
        {
            if (failure?.Invoke() is string error)
                throw new InvalidOperationException(describe() + ": " + error);
            if (ready()) yield break;
            if (now() >= deadline) throw new TimeoutException(describe());
            yield return null;
        }
    }
}
#endif
