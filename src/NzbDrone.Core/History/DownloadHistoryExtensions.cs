using System.Collections.Generic;
using System.Linq;

namespace NzbDrone.Core.History;

public static class DownloadHistoryExtensions
{
    public static int? GetDownloadClientId(this MovieHistory history)
    {
        return int.TryParse(history.Data?.GetValueOrDefault(MovieHistory.DOWNLOAD_CLIENT_ID), out var id) && id > 0 ? id : null;
    }

    public static IEnumerable<MovieHistory> ForDownloadClient(this IEnumerable<MovieHistory> history, int? downloadClientId)
    {
        var rows = history as IList<MovieHistory> ?? history.ToList();
        if (rows.Any(row => row.GetDownloadClientId().HasValue))
        {
            return rows.Where(row => downloadClientId > 0 && row.GetDownloadClientId() == downloadClientId);
        }

        // Before client IDs were recorded a grab could only refer to the unrestricted default.
        return rows.Where(row => !row.MovieVersionId.HasValue);
    }
}
