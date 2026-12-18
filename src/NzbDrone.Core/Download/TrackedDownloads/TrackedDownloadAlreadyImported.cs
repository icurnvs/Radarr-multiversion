using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.History;

namespace NzbDrone.Core.Download.TrackedDownloads
{
    public interface ITrackedDownloadAlreadyImported
    {
        bool IsImported(TrackedDownload trackedDownload, List<MovieHistory> historyItems);
    }

    public class TrackedDownloadAlreadyImported : ITrackedDownloadAlreadyImported
    {
        private readonly Logger _logger;

        public TrackedDownloadAlreadyImported(Logger logger)
        {
            _logger = logger;
        }

        public bool IsImported(TrackedDownload trackedDownload, List<MovieHistory> historyItems)
        {
            _logger.Trace("Checking if all movies for '{0}' have been imported", trackedDownload.DownloadItem.Title);

            if (historyItems.Empty())
            {
                _logger.Trace("No history for {0}", trackedDownload.DownloadItem.Title);
                return false;
            }

            var movie = trackedDownload.RemoteMovie?.Movie;
            var item = trackedDownload.DownloadItem;
            if (movie == null || (movie.RequiresVersionSelection && !item.MovieVersionId.HasValue))
            {
                return false;
            }

            var relevant = historyItems.ForDownloadClient(item.DownloadClientInfo?.Id ?? trackedDownload.DownloadClient)
                .Where(h => h.MovieId == movie.Id);
            if (item.MovieVersionId.HasValue)
            {
                if (!item.MovieVersionRevision.HasValue || movie.Versions.All(v => v.Id != item.MovieVersionId))
                {
                    return false;
                }

                relevant = relevant.Where(h => h.DownloadId == item.DownloadId && h.MovieVersionId == item.MovieVersionId &&
                                               h.MovieVersionRevision == item.MovieVersionRevision);
            }

            var lastHistoryItem = relevant.OrderByDescending(h => h.Date).ThenByDescending(h => h.Id).FirstOrDefault();

            if (lastHistoryItem == null)
            {
                _logger.Trace("No history for movie: {0}", movie.ToString());
                return false;
            }

            var allMoviesImportedInHistory = lastHistoryItem.EventType == MovieHistoryEventType.DownloadFolderImported;
            if (allMoviesImportedInHistory && item.MovieVersionId.HasValue)
            {
                var source = lastHistoryItem.Data?.GetValueOrDefault("droppedPath") ?? lastHistoryItem.Data?.GetValueOrDefault("DroppedPath");
                var output = (trackedDownload.ImportItem ?? item).OutputPath.FullPath;
                allMoviesImportedInHistory = source.IsNotNullOrWhiteSpace() && output.IsNotNullOrWhiteSpace() &&
                    (output.PathEquals(source) || output.IsParentPath(source));
            }

            _logger.Trace("Last event for movie: {0} is: {1}", movie, lastHistoryItem.EventType);

            _logger.Trace("All movies for '{0}' have been imported: {1}", trackedDownload.DownloadItem.Title, allMoviesImportedInHistory);
            return allMoviesImportedInHistory;
        }
    }
}
