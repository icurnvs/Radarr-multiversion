using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Queue;

namespace NzbDrone.Core.Download
{
    public class RedownloadFailedDownloadService : IHandle<DownloadFailedEvent>
    {
        private readonly IConfigService _configService;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly IMovieService _movieService;
        private readonly IQueueService _queue;
        private readonly Logger _logger;

        public RedownloadFailedDownloadService(IConfigService configService,
                                               IManageCommandQueue commandQueueManager,
                                               IMovieService movieService,
                                               IQueueService queue,
                                               Logger logger)
        {
            _configService = configService;
            _commandQueueManager = commandQueueManager;
            _movieService = movieService;
            _queue = queue;
            _logger = logger;
        }

        [EventHandleOrder(EventHandleOrder.Last)]
        public void Handle(DownloadFailedEvent message)
        {
            if (message.SkipRedownload)
            {
                _logger.Debug("Skip redownloading requested by user");
                return;
            }

            if (!_configService.AutoRedownloadFailed)
            {
                _logger.Debug("Auto redownloading failed movies is disabled");
                return;
            }

            if (message.ReleaseSource == ReleaseSourceType.InteractiveSearch && !_configService.AutoRedownloadFailedFromInteractiveSearch)
            {
                _logger.Debug("Auto redownloading failed movies from interactive search is disabled");
                return;
            }

            if (message.MovieId == 0)
            {
                return;
            }

            Movie movie;
            try
            {
                movie = _movieService.GetMovie(message.MovieId);
            }
            catch (ModelNotFoundException)
            {
                return;
            }

            var target = movie.Versions.SingleOrDefault(v => v.Id == message.MovieVersionId);
            if (message.MovieVersionId.HasValue
                ? target == null || !target.Monitored || target.NeedsReview || target.Revision != message.MovieVersionRevision || !movie.Monitored
                : movie.RequiresVersionSelection || message.MovieVersionRevision.HasValue)
            {
                _logger.Debug("Skipping replacement search because the original movie version is unavailable, ambiguous or changed.");
                return;
            }

            // Manual failures and failures during import can still appear active until the next
            // client refresh. Retire just this snapshot before a command worker starts the retry.
            if (message.TrackedDownload != null && message.DownloadClientId is > 0 && !string.IsNullOrWhiteSpace(message.DownloadId))
            {
                var failed = _queue.GetQueue().FirstOrDefault(q =>
                    q.Movie?.Id == message.MovieId &&
                    q.RemoteMovie?.MovieVersionId == message.MovieVersionId &&
                    q.RemoteMovie?.MovieVersionRevision == message.MovieVersionRevision &&
                    q.DownloadClientId == message.DownloadClientId && q.DownloadId == message.DownloadId);
                if (failed != null)
                {
                    _queue.Remove(failed);
                }
            }

            _commandQueueManager.Push(new MoviesSearchCommand
            {
                MovieIds = new List<int> { message.MovieId },
                MovieVersionId = message.MovieVersionId,
                MovieVersionRevision = message.MovieVersionRevision,
                IsRetry = true
            });
        }
    }
}
