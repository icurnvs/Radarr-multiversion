using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.EnsureThat;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Common.TPL;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download.Clients;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Download
{
    public interface IDownloadService
    {
        Task DownloadReport(RemoteMovie remoteMovie, int? downloadClientId);
    }

    public class DownloadService : IDownloadService
    {
        private static readonly ConcurrentDictionary<string, byte> InFlight = new();
        private readonly IMakeDownloadDecision _decisions;
        private readonly IHistoryService _history;
        private readonly IProvideDownloadClient _downloadClientProvider;
        private readonly IDownloadClientStatusService _downloadClientStatusService;
        private readonly IIndexerFactory _indexerFactory;
        private readonly IIndexerStatusService _indexerStatusService;
        private readonly IRateLimitService _rateLimitService;
        private readonly IEventAggregator _eventAggregator;
        private readonly ISeedConfigProvider _seedConfigProvider;
        private readonly IMovieService _movieService;
        private readonly Logger _logger;

        public DownloadService(IProvideDownloadClient downloadClientProvider,
                               IDownloadClientStatusService downloadClientStatusService,
                               IIndexerFactory indexerFactory,
                               IIndexerStatusService indexerStatusService,
                               IRateLimitService rateLimitService,
                               IEventAggregator eventAggregator,
                               ISeedConfigProvider seedConfigProvider,
                               IMovieService movieService,
                               IMakeDownloadDecision decisions,
                               IHistoryService history,
                               Logger logger)
        {
            _downloadClientProvider = downloadClientProvider;
            _downloadClientStatusService = downloadClientStatusService;
            _indexerFactory = indexerFactory;
            _indexerStatusService = indexerStatusService;
            _rateLimitService = rateLimitService;
            _eventAggregator = eventAggregator;
            _seedConfigProvider = seedConfigProvider;
            _movieService = movieService;
            _decisions = decisions;
            _history = history;
            _logger = logger;
        }

        public async Task DownloadReport(RemoteMovie remoteMovie, int? downloadClientId)
        {
            if (!remoteMovie.MovieVersionId.HasValue)
            {
                // A cached legacy release may predate the creation of additional versions.
                if (remoteMovie.Movie?.RequiresVersionSelection == true ||
                    (remoteMovie.Movie?.Id > 0 && _movieService.GetMovie(remoteMovie.Movie.Id)?.RequiresVersionSelection == true))
                {
                    throw new NzbDroneClientException(HttpStatusCode.Conflict, "Search again to select a matching movie version.");
                }

                await SendToClient(remoteMovie, downloadClientId);
                return;
            }

            // Reserve both identities across RSS, command and interactive handlers until grab history is durable.
            var target = $"version:{remoteMovie.MovieVersionId}";
            var key = ReleaseIdentity.Key(remoteMovie.Release);
            if (!InFlight.TryAdd(target, 0))
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict, "This version is already being grabbed.");
            }

            try
            {
                if (key != null && !InFlight.TryAdd(key, 0))
                {
                    throw new NzbDroneClientException(HttpStatusCode.Conflict, "This release is already being grabbed.");
                }

                try
                {
                    await SendToClient(remoteMovie, downloadClientId);
                }
                finally
                {
                    if (key != null)
                    {
                        InFlight.TryRemove(key, out _);
                    }
                }
            }
            finally
            {
                InFlight.TryRemove(target, out _);
            }
        }

        private RemoteMovie Revalidate(RemoteMovie previous)
        {
            var movie = _movieService.GetMovie(previous.Movie.Id);
            var version = movie?.Versions.Find(v => v.Id == previous.MovieVersionId);
            if (version == null || version.Revision != previous.MovieVersionRevision ||
                (version.MovieFileId ?? 0) != previous.Movie.MovieFileId ||
                version.QualityProfileId != previous.Movie.QualityProfileId)
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict, "The selected version or file has changed. Search again.");
            }

            // Queue refresh is asynchronous. A second search may arrive after the grab but before the client poll.
            var key = ReleaseIdentity.Key(previous.Release);
            var recent = _history.GetByMovieId(movie.Id, null).Where(h => h.Date >= DateTime.UtcNow.AddMinutes(-2)).ToList();
            if (recent.Any(h => h.EventType == MovieHistoryEventType.Grabbed &&
                (h.MovieVersionId == version.Id || (key != null && key == ReleaseIdentity.Key(h))) &&
                !recent.Any(end => end.Date >= h.Date && end.MovieVersionId == h.MovieVersionId && end.DownloadId == h.DownloadId && end.GetDownloadClientId() == h.GetDownloadClientId() &&
                    end.EventType is MovieHistoryEventType.DownloadFailed or MovieHistoryEventType.DownloadIgnored or MovieHistoryEventType.DownloadFolderImported)))
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict, "This version or release was just grabbed.");
            }

            var reports = new List<ReleaseInfo> { previous.Release };

            // A delay expiring in RSS must not be reclassified as a new search and delayed by itself.
            var decisions = previous.ReleaseSource is ReleaseSourceType.Rss or ReleaseSourceType.ReleasePush
                ? _decisions.GetRssDecision(reports, previous.ReleaseSource == ReleaseSourceType.ReleasePush)
                : _decisions.GetSearchDecision(reports, new MovieSearchCriteria
                {
                    Movie = movie,
                    MovieVersionId = version.Id,
                    UserInvokedSearch = previous.ReleaseSource is ReleaseSourceType.InteractiveSearch or ReleaseSourceType.UserInvokedSearch,
                    InteractiveSearch = previous.ReleaseSource == ReleaseSourceType.InteractiveSearch,
                    SceneTitles = new List<string> { movie.Title }
                });

            var decision = decisions.SingleOrDefault(d => d.RemoteMovie.Movie?.Id == movie.Id &&
                d.RemoteMovie.MovieVersionId == version.Id && d.RemoteMovie.MovieVersionRevision == version.Revision);
            if (decision == null || !decision.Approved || !decision.RemoteMovie.DownloadAllowed)
            {
                var reason = decision == null ? "The release no longer matches this version." : string.Join(" ", decision.Rejections.Select(r => r.Message));
                throw new NzbDroneClientException(HttpStatusCode.Conflict, reason);
            }

            decision.RemoteMovie.ReleaseSource = previous.ReleaseSource;
            return decision.RemoteMovie;
        }

        private async Task SendToClient(RemoteMovie remoteMovie, int? downloadClientId)
        {
            var filterBlockedClients = remoteMovie.Release.PendingReleaseReason == PendingReleaseReason.DownloadClientUnavailable;

            var tags = remoteMovie.Movie?.Tags;

            var downloadClient = downloadClientId.HasValue
                ? _downloadClientProvider.Get(downloadClientId.Value)
                : _downloadClientProvider.GetDownloadClient(remoteMovie.Release.DownloadProtocol, remoteMovie.Release.IndexerId, filterBlockedClients, tags);

            await DownloadReport(remoteMovie, downloadClient);
        }

        private async Task DownloadReport(RemoteMovie remoteMovie, IDownloadClient downloadClient)
        {
            Ensure.That(remoteMovie.Movie, () => remoteMovie.Movie).IsNotNull();

            var downloadTitle = remoteMovie.Release.Title;

            if (downloadClient == null)
            {
                throw new DownloadClientUnavailableException($"{remoteMovie.Release.DownloadProtocol} Download client isn't configured yet");
            }

            // Limit grabs to 2 per second.
            if (remoteMovie.Release.DownloadUrl.IsNotNullOrWhiteSpace() && !remoteMovie.Release.DownloadUrl.StartsWith("magnet:"))
            {
                var url = new HttpUri(remoteMovie.Release.DownloadUrl);
                await _rateLimitService.WaitAndPulseAsync(url.Host, TimeSpan.FromSeconds(2));
            }

            if (remoteMovie.MovieVersionId.HasValue)
            {
                remoteMovie = Revalidate(remoteMovie);
            }

            remoteMovie.SeedConfiguration = _seedConfigProvider.GetSeedConfiguration(remoteMovie);
            IIndexer indexer = null;

            if (remoteMovie.Release.IndexerId > 0)
            {
                indexer = _indexerFactory.GetInstance(_indexerFactory.Get(remoteMovie.Release.IndexerId));
            }

            string downloadClientId;
            try
            {
                downloadClientId = await downloadClient.Download(remoteMovie, indexer);
                _downloadClientStatusService.RecordSuccess(downloadClient.Definition.Id);
                _indexerStatusService.RecordSuccess(remoteMovie.Release.IndexerId);
            }
            catch (ReleaseUnavailableException)
            {
                _logger.Trace("Release {0} no longer available on indexer.", remoteMovie);
                throw;
            }
            catch (ReleaseBlockedException)
            {
                _logger.Trace("Release {0} previously added to blocklist, not sending to download client again.", remoteMovie);
                throw;
            }
            catch (DownloadClientRejectedReleaseException)
            {
                _logger.Trace("Release {0} rejected by download client, possible duplicate.", remoteMovie);
                throw;
            }
            catch (ReleaseDownloadException ex)
            {
                if (ex.InnerException is TooManyRequestsException http429)
                {
                    _indexerStatusService.RecordFailure(remoteMovie.Release.IndexerId, http429.RetryAfter);
                }
                else
                {
                    _indexerStatusService.RecordFailure(remoteMovie.Release.IndexerId);
                }

                throw;
            }

            var movieGrabbedEvent = new MovieGrabbedEvent(remoteMovie, downloadTitle);
            movieGrabbedEvent.DownloadClient = downloadClient.Name;
            movieGrabbedEvent.DownloadClientId = downloadClient.Definition.Id;
            movieGrabbedEvent.DownloadClientName = downloadClient.Definition.Name;

            if (downloadClientId.IsNotNullOrWhiteSpace())
            {
                movieGrabbedEvent.DownloadId = downloadClientId;
            }

            _logger.ProgressInfo("Report for {0} ({1}) sent to {2} from indexer {3}. {4}", remoteMovie.Movie.Title, remoteMovie.Movie.Year, downloadClient.Definition.Name, remoteMovie.Release.Indexer, downloadTitle);
            _eventAggregator.PublishEvent(movieGrabbedEvent);
        }
    }
}
