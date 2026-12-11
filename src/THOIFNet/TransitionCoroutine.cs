#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace THOIFNet;

internal static class TransitionCoroutine
{
    internal static IEnumerable<object?> Run(IEnumerator body,Action<Exception> failed)
    {
        using var disposable=body as IDisposable;
        while(true)
        {
            object? current;
            try
            {
                if(!body.MoveNext()) yield break;
                current=body.Current;
            }
            catch(Exception exception)
            {
                failed(exception);
                yield break;
            }
            yield return current;
        }
    }

    internal static IEnumerable<object?> WaitFor(Task work)
    {
        while(!work.IsCompleted) yield return null;
        work.GetAwaiter().GetResult();
    }
}
