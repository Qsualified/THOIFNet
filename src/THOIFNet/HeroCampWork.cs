using System.Threading.Tasks;

namespace THOIFNet;

internal static class HeroCampWork
{
    internal static Task Append(Task current, Task next) =>
        current.IsCompletedSuccessfully ? next : Task.WhenAll(current, next);
}
