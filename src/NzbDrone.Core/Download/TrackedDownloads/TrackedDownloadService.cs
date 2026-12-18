using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Download.Aggregation;
using NzbDrone.Core.Download.History;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Events;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Download.TrackedDownloads
{
    public interface ITrackedDownloadService
    {
        TrackedDownload Find(string downloadId);
        TrackedDownload Find(string downloadId, int downloadClientId);
        void StopTracking(string downloadId);
        void StopTracking(string downloadId, int downloadClientId);
        void StopTracking(List<string> downloadIds);
        void StopTracking(List<TrackedDownload> trackedDownloads);
        TrackedDownload TrackDownload(DownloadClientDefinition downloadClient, DownloadClientItem downloadItem);
        List<TrackedDownload> GetTrackedDownloads();
        void UpdateTrackable(List<TrackedDownload> trackedDownloads);
        void StopTrackingMissing(int downloadClientId, List<string> downloadIds);
    }

    public class TrackedDownloadService : ITrackedDownloadService,
                                          IHandle<MovieGrabbedEvent>,
                                          IHandle<MovieAddedEvent>,
                                          IHandle<MovieEditedEvent>,
                                          IHandle<MoviesBulkEditedEvent>,
                                          IHandle<MoviesDeletedEvent>
    {
        private readonly IParsingService _parsingService;
        private readonly IHistoryService _historyService;
        private readonly IDownloadHistoryService _downloadHistoryService;
        private readonly IRemoteMovieAggregationService _aggregationService;
        private readonly ICustomFormatCalculationService _formatCalculator;
        private readonly IMediaFileService _mediaFileService;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        private readonly ICached<TrackedDownload> _cache;

        public TrackedDownloadService(IParsingService parsingService,
                                      IHistoryService historyService,
                                      IDownloadHistoryService downloadHistoryService,
                                      IRemoteMovieAggregationService aggregationService,
                                      ICustomFormatCalculationService formatCalculator,
                                      IMediaFileService mediaFileService,
                                      IEventAggregator eventAggregator,
                                      ICacheManager cacheManager,
                                      Logger logger)
        {
            _parsingService = parsingService;
            _historyService = historyService;
            _downloadHistoryService = downloadHistoryService;
            _aggregationService = aggregationService;
            _formatCalculator = formatCalculator;
            _mediaFileService = mediaFileService;
            _eventAggregator = eventAggregator;
            _logger = logger;

            _cache = cacheManager.GetCache<TrackedDownload>(GetType());
        }

        public TrackedDownload Find(string downloadId)
        {
            var matches = _cache.Values.Where(t => t.DownloadItem.DownloadId == downloadId).Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        public TrackedDownload Find(string downloadId, int downloadClientId)
        {
            return _cache.Find(CacheKey(downloadClientId, downloadId));
        }

        private static string CacheKey(int downloadClientId, string downloadId)
        {
            return $"{downloadClientId}:{downloadId}";
        }

        public void StopTracking(string downloadId)
        {
            StopTracking(new List<string> { downloadId });
        }

        public void StopTracking(string downloadId, int downloadClientId)
        {
            var trackedDownload = Find(downloadId, downloadClientId);
            if (trackedDownload != null)
            {
                StopTracking(new List<TrackedDownload> { trackedDownload });
            }
        }

        public void StopTracking(List<string> downloadIds)
        {
            StopTracking(downloadIds.Select(id => Find(id)).Where(t => t != null).ToList());
        }

        public void StopTracking(List<TrackedDownload> trackedDownloads)
        {
            foreach (var trackedDownload in trackedDownloads)
            {
                _cache.Remove(CacheKey(trackedDownload.DownloadClient, trackedDownload.DownloadItem.DownloadId));
            }

            _eventAggregator.PublishEvent(new TrackedDownloadsRemovedEvent(trackedDownloads));
        }

        public TrackedDownload TrackDownload(DownloadClientDefinition downloadClient, DownloadClientItem downloadItem)
        {
            var existingItem = Find(downloadItem.DownloadId, downloadClient.Id);

            if (existingItem != null && existingItem.State != TrackedDownloadState.Downloading)
            {
                LogItemChange(existingItem, existingItem.DownloadItem, downloadItem);

                downloadItem.CopyGrabFrom(existingItem.DownloadItem);
                existingItem.DownloadItem = downloadItem;
                existingItem.IsTrackable = true;

                return existingItem;
            }

            var trackedDownload = new TrackedDownload
            {
                DownloadClient = downloadClient.Id,
                DownloadItem = downloadItem,
                Protocol = downloadClient.Protocol,
                IsTrackable = true,
                HasNotifiedManualInteractionRequired = existingItem?.HasNotifiedManualInteractionRequired ?? false
            };

            try
            {
                var downloadHistory = _downloadHistoryService.GetLatestDownloadHistoryItem(downloadItem.DownloadId, downloadClient.Id);

                if (downloadHistory != null)
                {
                    var state = GetStateFromHistory(downloadHistory.EventType);
                    trackedDownload.State = state;
                }

                var historyItems = _historyService.FindByDownloadId(downloadItem.DownloadId)
                    .ForDownloadClient(downloadClient.Id)
                    .OrderByDescending(h => h.Date)
                    .ThenByDescending(h => h.Id)
                    .ToList();
                var grabbedEvent = historyItems.FirstOrDefault(v => v.EventType == MovieHistoryEventType.Grabbed);
                var grab = downloadHistory?.EventType == DownloadHistoryEventType.DownloadGrabbed ? downloadHistory : null;

                downloadItem.MovieVersionId = grab == null ? grabbedEvent?.MovieVersionId : grab.MovieVersionId;
                downloadItem.MovieVersionRevision = grab == null ? grabbedEvent?.MovieVersionRevision : grab.MovieVersionRevision;
                downloadItem.MovieVersionLabel = grab == null ? grabbedEvent?.MovieVersionLabel : grab.MovieVersionLabel;
                downloadItem.GrabbedMovieId = grab?.MovieId ?? grabbedEvent?.MovieId;
                downloadItem.OriginalReleaseTitle = grab?.SourceTitle ?? grabbedEvent?.SourceTitle;
                trackedDownload.Indexer = grab?.Release?.Indexer ?? grabbedEvent?.Data?.GetValueOrDefault("indexer");
                trackedDownload.Added = grab?.Date ?? grabbedEvent?.Date;

                var parsedMovieInfo = ParseTitle(downloadItem);
                if (parsedMovieInfo != null)
                {
                    trackedDownload.RemoteMovie = downloadHistory is { EventType: DownloadHistoryEventType.DownloadImported }
                        ? _parsingService.Map(parsedMovieInfo, downloadHistory.MovieId)
                        : MapDownload(downloadItem, parsedMovieInfo);
                }

                if (historyItems.Count > 0 || grab != null)
                {
                    if (!downloadItem.MovieVersionId.HasValue && historyItems.Count > 0 && trackedDownload.RemoteMovie?.Movie == null)
                    {
                        var firstHistoryItem = historyItems[0];
                        parsedMovieInfo = Parser.Parser.ParseMovieTitle(firstHistoryItem.SourceTitle);

                        if (parsedMovieInfo != null)
                        {
                            trackedDownload.RemoteMovie = _parsingService.Map(parsedMovieInfo,
                                firstHistoryItem.MovieId);
                        }
                    }

                    if (trackedDownload.RemoteMovie != null)
                    {
                        trackedDownload.RemoteMovie.Release ??= new ReleaseInfo();
                        trackedDownload.RemoteMovie.Release.Indexer = trackedDownload.Indexer;
                        trackedDownload.RemoteMovie.Release.Title = downloadItem.OriginalReleaseTitle ?? trackedDownload.RemoteMovie.ParsedMovieInfo?.ReleaseTitle;

                        if (Enum.TryParse(grabbedEvent?.Data?.GetValueOrDefault("indexerFlags"), true, out IndexerFlags flags))
                        {
                            trackedDownload.RemoteMovie.Release.IndexerFlags = flags;
                        }

                        if (downloadHistory != null)
                        {
                            trackedDownload.RemoteMovie.Release.IndexerId = downloadHistory.IndexerId;
                        }
                    }
                }

                if (trackedDownload.RemoteMovie != null)
                {
                    ApplyVersion(trackedDownload);
                    _aggregationService.Augment(trackedDownload.RemoteMovie);

                    // Calculate custom formats
                    trackedDownload.RemoteMovie.CustomFormats = _formatCalculator.ParseCustomFormat(trackedDownload.RemoteMovie, downloadItem.TotalSize);
                }

                // Track it so it can be displayed in the queue even though we can't determine which movie it is for
                if (trackedDownload.RemoteMovie == null)
                {
                    _logger.Trace("No Movie found for download '{0}'", trackedDownload.DownloadItem.Title);
                }
            }
            catch (MultipleMoviesFoundException e)
            {
                _logger.Debug(e, "Found multiple movies for " + downloadItem.Title);

                trackedDownload.Warn("Unable to import automatically, found multiple movies: {0}", string.Join(", ", e.Movies));
            }
            catch (Exception e)
            {
                _logger.Debug(e, "Failed to find movie for " + downloadItem.Title);

                trackedDownload.Warn("Unable to parse movie from title");
            }

            LogItemChange(trackedDownload, existingItem?.DownloadItem, trackedDownload.DownloadItem);

            _cache.Set(CacheKey(downloadClient.Id, downloadItem.DownloadId), trackedDownload);
            return trackedDownload;
        }

        public List<TrackedDownload> GetTrackedDownloads()
        {
            return _cache.Values.ToList();
        }

        public void UpdateTrackable(List<TrackedDownload> trackedDownloads)
        {
            var present = trackedDownloads.Select(t => (t.DownloadClient, t.DownloadItem.DownloadId)).ToHashSet();
            var untrackable = GetTrackedDownloads().Where(t => !present.Contains((t.DownloadClient, t.DownloadItem.DownloadId)));

            foreach (var trackedDownload in untrackable)
            {
                trackedDownload.IsTrackable = false;
            }
        }

        public void StopTrackingMissing(int downloadClientId, List<string> downloadIds)
        {
            var present = downloadIds.ToHashSet();
            var missing = GetTrackedDownloads().Where(t => t.DownloadClient == downloadClientId && !present.Contains(t.DownloadItem.DownloadId));

            foreach (var trackedDownload in missing)
            {
                _cache.Remove(CacheKey(downloadClientId, trackedDownload.DownloadItem.DownloadId));
            }
        }

        private void LogItemChange(TrackedDownload trackedDownload, DownloadClientItem existingItem, DownloadClientItem downloadItem)
        {
            if (existingItem == null ||
                existingItem.Status != downloadItem.Status ||
                existingItem.CanBeRemoved != downloadItem.CanBeRemoved ||
                existingItem.CanMoveFiles != downloadItem.CanMoveFiles)
            {
                _logger.Debug("Tracking '{0}:{1}': ClientState={2}{3} RadarrStage={4} Movie='{5}' OutputPath={6}.",
                    downloadItem.DownloadClientInfo.Name,
                    downloadItem.Title,
                    downloadItem.Status,
                    downloadItem.CanBeRemoved ? "" : downloadItem.CanMoveFiles ? " (busy)" : " (readonly)",
                    trackedDownload.State,
                    trackedDownload.RemoteMovie?.ParsedMovieInfo,
                    downloadItem.OutputPath);
            }
        }

        private static ParsedMovieInfo ParseTitle(DownloadClientItem item)
        {
            if (item.MovieVersionId.HasValue && item.OriginalReleaseTitle.IsNotNullOrWhiteSpace())
            {
                return Parser.Parser.ParseMovieTitle(item.OriginalReleaseTitle) ?? Parser.Parser.ParseMovieTitle(item.Title);
            }

            return Parser.Parser.ParseMovieTitle(item.Title);
        }

        private RemoteMovie MapDownload(DownloadClientItem item, ParsedMovieInfo parsedMovieInfo)
        {
            return item.MovieVersionId.HasValue && item.GrabbedMovieId.HasValue
                ? _parsingService.Map(parsedMovieInfo, item.GrabbedMovieId.Value)
                : _parsingService.Map(parsedMovieInfo, "", 0, null);
        }

        private void ApplyVersion(TrackedDownload trackedDownload)
        {
            var item = trackedDownload.DownloadItem;
            var remote = trackedDownload.RemoteMovie;
            if (!item.MovieVersionId.HasValue)
            {
                return;
            }

            remote.MovieVersionId = item.MovieVersionId;
            remote.MovieVersionRevision = item.MovieVersionRevision;
            remote.MovieVersionLabel = item.MovieVersionLabel;
            var version = remote.Movie?.Versions.SingleOrDefault(v => v.Id == item.MovieVersionId);
            if (version == null || version.Revision != item.MovieVersionRevision || !version.Monitored || version.NeedsReview)
            {
                trackedDownload.Warn("The grabbed movie version changed, was paused or no longer exists. Review the download before importing.");
                return;
            }

            var file = version.MovieFileId.HasValue ? _mediaFileService.GetMovie(version.MovieFileId.Value) : null;
            remote.Movie = remote.Movie.ForVersion(version, file);
        }

        private void UpdateCachedItem(TrackedDownload trackedDownload)
        {
            var item = trackedDownload.DownloadItem;
            var parsedMovieInfo = ParseTitle(item);
            var release = trackedDownload.RemoteMovie?.Release;
            try
            {
                trackedDownload.RemoteMovie = parsedMovieInfo == null ? null : MapDownload(item, parsedMovieInfo);
                if (trackedDownload.RemoteMovie != null)
                {
                    trackedDownload.RemoteMovie.Release ??= release;
                    ApplyVersion(trackedDownload);
                    _aggregationService.Augment(trackedDownload.RemoteMovie);
                }
            }
            catch (ModelNotFoundException)
            {
                trackedDownload.RemoteMovie = null;
                trackedDownload.Warn("The original movie or file no longer exists. Review the download before importing.");
            }
        }

        private static TrackedDownloadState GetStateFromHistory(DownloadHistoryEventType eventType)
        {
            switch (eventType)
            {
                case DownloadHistoryEventType.DownloadImported:
                    return TrackedDownloadState.Imported;
                case DownloadHistoryEventType.DownloadFailed:
                    return TrackedDownloadState.Failed;
                case DownloadHistoryEventType.DownloadIgnored:
                    return TrackedDownloadState.Ignored;
                default:
                    return TrackedDownloadState.Downloading;
            }
        }

        public void Handle(MovieGrabbedEvent message)
        {
            if (message.DownloadId.IsNullOrWhiteSpace())
            {
                return;
            }

            // A re-grab can reuse a client ID while a prior import is blocked.
            var trackedDownload = message.DownloadClientId > 0 ? Find(message.DownloadId, message.DownloadClientId) : Find(message.DownloadId);
            if (trackedDownload != null)
            {
                _cache.Remove(CacheKey(trackedDownload.DownloadClient, message.DownloadId));
            }
        }

        public void Handle(MovieAddedEvent message)
        {
            var cachedItems = _cache.Values
                .Where(t =>
                    t.RemoteMovie?.Movie == null ||
                    message.Movie?.TmdbId == t.RemoteMovie.Movie.TmdbId)
                .ToList();

            if (cachedItems.Any())
            {
                cachedItems.ForEach(UpdateCachedItem);

                _eventAggregator.PublishEvent(new TrackedDownloadRefreshedEvent(GetTrackedDownloads()));
            }
        }

        public void Handle(MovieEditedEvent message)
        {
            var cachedItems = _cache.Values
                .Where(t =>
                    t.RemoteMovie?.Movie != null &&
                    (t.RemoteMovie.Movie.Id == message.Movie?.Id || t.RemoteMovie.Movie.TmdbId == message.Movie?.TmdbId))
                .ToList();

            if (cachedItems.Any())
            {
                cachedItems.ForEach(UpdateCachedItem);

                _eventAggregator.PublishEvent(new TrackedDownloadRefreshedEvent(GetTrackedDownloads()));
            }
        }

        public void Handle(MoviesBulkEditedEvent message)
        {
            var cachedItems = _cache.Values
                .Where(t =>
                    t.RemoteMovie?.Movie != null &&
                    message.Movies.Any(m => m.Id == t.RemoteMovie.Movie.Id || m.TmdbId == t.RemoteMovie.Movie.TmdbId))
                .ToList();

            if (cachedItems.Any())
            {
                cachedItems.ForEach(UpdateCachedItem);

                _eventAggregator.PublishEvent(new TrackedDownloadRefreshedEvent(GetTrackedDownloads()));
            }
        }

        public void Handle(MoviesDeletedEvent message)
        {
            var cachedItems = _cache.Values
                .Where(t =>
                    t.RemoteMovie?.Movie != null &&
                    message.Movies.Any(m => m.Id == t.RemoteMovie.Movie.Id || m.TmdbId == t.RemoteMovie.Movie.TmdbId))
                .ToList();

            if (cachedItems.Any())
            {
                cachedItems.ForEach(UpdateCachedItem);

                _eventAggregator.PublishEvent(new TrackedDownloadRefreshedEvent(GetTrackedDownloads()));
            }
        }
    }
}
