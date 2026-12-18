using System.Collections.Generic;
using NzbDrone.Core.History;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Download;

// Search results can be evaluated against several profiles, but a download has a single owner.
public static class ReleaseIdentity
{
    public static string Key(ReleaseInfo release)
    {
        return Key((release as TorrentInfo)?.InfoHash, release.IndexerId.ToString(), release.Guid, release.DownloadUrl);
    }

    public static string Key(MovieHistory grab)
    {
        return Key(
            grab.Data.GetValueOrDefault("torrentInfoHash") ?? grab.Data.GetValueOrDefault("TorrentInfoHash"),
            grab.Data.GetValueOrDefault("indexerId") ?? grab.Data.GetValueOrDefault("IndexerId"),
            grab.Data.GetValueOrDefault("guid") ?? grab.Data.GetValueOrDefault("Guid"),
            grab.Data.GetValueOrDefault("downloadUrl") ?? grab.Data.GetValueOrDefault("DownloadUrl"));
    }

    private static string Key(string hash, string indexer, string guid, string url)
    {
        if (!string.IsNullOrWhiteSpace(hash))
        {
            return "torrent:" + hash.ToUpperInvariant();
        }

        if (!string.IsNullOrWhiteSpace(guid))
        {
            return $"guid:{indexer}:{guid}";
        }

        return string.IsNullOrWhiteSpace(url) ? null : "url:" + url;
    }
}
