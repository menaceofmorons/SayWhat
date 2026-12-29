using System.Collections.Concurrent;

namespace SayWhat.Core.ReferenceData;

internal static class ReferenceFileGate
{
    private static readonly ConcurrentDictionary<string, ReaderWriterLockSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static ReaderWriterLockSlim For(string databasePath) =>
        Gates.GetOrAdd(Path.GetFullPath(databasePath), _ => new ReaderWriterLockSlim());
}
