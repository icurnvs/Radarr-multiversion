using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NzbDrone.Core.MediaFiles;

namespace NzbDrone.Core.Extras;

public static class VersionSidecar
{
    // A title match alone is unsafe when two cuts share the same directory.
    public static MovieFile FindOwner(IEnumerable<MovieFile> files, string relativePath)
    {
        var owners = files.Where(f => Matches(f.RelativePath, relativePath)).Take(2).ToList();
        return owners.Count == 1 ? owners[0] : null;
    }

    public static bool Matches(string video, string extra)
    {
        if (string.IsNullOrEmpty(video) || string.IsNullOrEmpty(extra) ||
            !string.Equals(Path.GetDirectoryName(video), Path.GetDirectoryName(extra), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(video);
        var name = Path.GetFileName(extra);
        return stem.Length > 0 && (name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase));
    }
}
