using System.Linq;

namespace NzbDrone.Core.MediaFiles;

// A bounded set of gates also covers movies deleted and re-added during a scan.
// Collisions only serialize operations. Never hold two gates at once.
public static class MovieFileOperationLock
{
    private static readonly object[] Gates = Enumerable.Range(0, 257).Select(_ => new object()).ToArray();

    public static object For(int movieId) => Gates[(uint)movieId % Gates.Length];
}
