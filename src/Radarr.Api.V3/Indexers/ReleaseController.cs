using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.EnsureThat;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Validation;
using Radarr.Http;
using HttpStatusCode = System.Net.HttpStatusCode;

namespace Radarr.Api.V3.Indexers
{
    [V3ApiController]
    public class ReleaseController : ReleaseControllerBase
    {
        private readonly IFetchAndParseRss _rssFetcherAndParser;
        private readonly ISearchForReleases _releaseSearchService;
        private readonly IMakeDownloadDecision _downloadDecisionMaker;
        private readonly IPrioritizeDownloadDecision _prioritizeDownloadDecision;
        private readonly IDownloadService _downloadService;
        private readonly IMovieService _movieService;
        private readonly IHistoryService _historyService;
        private readonly Logger _logger;

        private readonly ICached<DownloadDecision> _decisionCache;

        public ReleaseController(IFetchAndParseRss rssFetcherAndParser,
                             ISearchForReleases releaseSearchService,
                             IMakeDownloadDecision downloadDecisionMaker,
                             IPrioritizeDownloadDecision prioritizeDownloadDecision,
                             IDownloadService downloadService,
                             IMovieService movieService,
                             IHistoryService historyService,
                             ICacheManager cacheManager,
                             IQualityProfileService qualityProfileService,
                             Logger logger)
            : base(qualityProfileService)
        {
            _rssFetcherAndParser = rssFetcherAndParser;
            _releaseSearchService = releaseSearchService;
            _downloadDecisionMaker = downloadDecisionMaker;
            _prioritizeDownloadDecision = prioritizeDownloadDecision;
            _downloadService = downloadService;
            _movieService = movieService;
            _historyService = historyService;
            _logger = logger;

            PostValidator.RuleFor(s => s.IndexerId).ValidId();
            PostValidator.RuleFor(s => s.Guid).NotEmpty();

            _decisionCache = cacheManager.GetCache<DownloadDecision>(GetType(), "releaseDecisions");
        }

        [HttpPost]
        [Consumes("application/json")]
        public async Task<Results<Ok<ReleaseResource>, NotFound>> DownloadRelease([FromBody] ReleaseResource release)
        {
            ValidateVersionPair(release.MovieVersionId, release.MovieVersionRevision);
            var cached = _decisionCache.Find(GetCacheKey(release));

            if (cached == null)
            {
                _logger.Debug("Couldn't find requested release in cache, cache timeout probably expired.");

                throw new NzbDroneClientException(HttpStatusCode.NotFound, "Couldn't find requested release in cache, try searching again");
            }

            var remoteMovie = cached.RemoteMovie;
            try
            {
                if (release.MovieVersionId.HasValue)
                {
                    ValidateVersionRequest(release, cached);
                    await _downloadService.DownloadReport(remoteMovie, release.DownloadClientId);
                    var result = cached.ToResource();
                    result.MovieId = remoteMovie.Movie.Id;
                    result.DownloadClientId = release.DownloadClientId;
                    return TypedResults.Ok(result);
                }

                if (remoteMovie.Movie?.RequiresVersionSelection == true)
                {
                    throw new NzbDroneClientException(HttpStatusCode.Conflict, remoteMovie.MovieVersionMatchReason ?? "Select a matching version before grabbing this release.");
                }

                if (release.ShouldOverride != true && release.MovieId.HasValue && remoteMovie.Movie != null && release.MovieId != remoteMovie.Movie.Id)
                {
                    throw new NzbDroneClientException(HttpStatusCode.Conflict, "This release belongs to another movie. Search again.");
                }

                if (release.ShouldOverride == true)
                {
                    Ensure.That(release.MovieId, () => release.MovieId).IsNotNull();
                    Ensure.That(release.Quality, () => release.Quality).IsNotNull();
                    Ensure.That(release.Languages, () => release.Languages).IsNotNull();

                    // Clone the remote episode so we don't overwrite anything on the original
                    remoteMovie = new RemoteMovie
                    {
                        Release = remoteMovie.Release,
                        ParsedMovieInfo = remoteMovie.ParsedMovieInfo.JsonClone(),
                        MovieRequested = remoteMovie.MovieRequested,
                        DownloadAllowed = remoteMovie.DownloadAllowed,
                        SeedConfiguration = remoteMovie.SeedConfiguration,
                        CustomFormats = remoteMovie.CustomFormats,
                        CustomFormatScore = remoteMovie.CustomFormatScore,
                        MovieMatchType = remoteMovie.MovieMatchType,
                        ReleaseSource = remoteMovie.ReleaseSource
                    };

                    remoteMovie.Movie = _movieService.GetMovie(release.MovieId!.Value);
                    remoteMovie.ParsedMovieInfo.Quality = release.Quality;
                    remoteMovie.Languages = release.Languages;
                }

                if (remoteMovie.Movie == null)
                {
                    if (release.MovieId.HasValue)
                    {
                        var movie = _movieService.GetMovie(release.MovieId.Value);

                        remoteMovie.Movie = movie;
                    }
                    else
                    {
                        throw new NzbDroneClientException(HttpStatusCode.NotFound, "Unable to find matching movie, will need to be manually provided");
                    }
                }

                // The search cache can predate a user's version edits.
                remoteMovie.Movie = _movieService.GetMovie(remoteMovie.Movie.Id);
                if (remoteMovie.Movie.RequiresVersionSelection)
                {
                    throw new NzbDroneClientException(HttpStatusCode.Conflict, "The movie now requires a version. Search again and select a matching release.");
                }

                await _downloadService.DownloadReport(remoteMovie, release.DownloadClientId);
            }
            catch (ReleaseDownloadException ex)
            {
                _logger.Error(ex, ex.Message);
                throw new NzbDroneClientException(HttpStatusCode.Conflict, "Getting release from indexer failed");
            }

            return TypedResults.Ok(release);
        }

        private void ValidateVersionRequest(ReleaseResource request, DownloadDecision cached)
        {
            var remote = cached.RemoteMovie;
            if (request.ShouldOverride == true || remote.Movie == null ||
                remote.MovieVersionId != request.MovieVersionId || remote.MovieVersionRevision != request.MovieVersionRevision ||
                (request.MovieId.HasValue && request.MovieId != remote.Movie.Id) ||
                (request.MappedMovieId.HasValue && request.MappedMovieId != remote.Movie.Id))
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict, "A versioned release cannot be redirected or overridden. Search for the intended version.");
            }

            if (!cached.Approved || !remote.DownloadAllowed)
            {
                var reason = cached.Rejections.FirstOrDefault()?.Message ?? remote.MovieVersionMatchReason ?? "This release cannot be grabbed for this version.";
                throw new NzbDroneClientException(HttpStatusCode.Conflict, reason);
            }

            // DownloadService re-evaluates the cached report under its grab lock.
            ValidateTarget(_movieService.GetMovie(remote.Movie.Id), request.MovieVersionId, request.MovieVersionRevision);
        }

        private static void ValidateTarget(Movie movie, int? versionId, int? revision)
        {
            var version = movie.Versions.SingleOrDefault(v => v.Id == versionId);
            if (version == null || version.Revision != revision || version.NeedsReview)
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict, "The version is unavailable, changed or needs review. Refresh the movie and try again.");
            }
        }

        [HttpGet]
        [Produces("application/json")]
        public async Task<Results<Ok<List<ReleaseResource>>, BadRequest>> GetReleases(int? movieId, int? movieVersionId = null, int? movieVersionRevision = null)
        {
            ValidateVersionPair(movieVersionId, movieVersionRevision);
            if (movieVersionId.HasValue)
            {
                if (!movieId.HasValue)
                {
                    throw new NzbDroneClientException(HttpStatusCode.BadRequest, "A movie ID is required for a version search.");
                }

                ValidateTarget(_movieService.GetMovie(movieId.Value), movieVersionId, movieVersionRevision);
            }

            if (movieId.HasValue)
            {
                return TypedResults.Ok(await GetMovieReleases(movieId.Value, movieVersionId, movieVersionRevision));
            }

            return TypedResults.Ok(await GetRss());
        }

        private async Task<List<ReleaseResource>> GetMovieReleases(int movieId, int? movieVersionId, int? movieVersionRevision)
        {
            try
            {
                var decisions = await _releaseSearchService.MovieSearch(movieId, true, true, movieVersionId);
                if (movieVersionId.HasValue)
                {
                    decisions = decisions.Where(d => d.RemoteMovie.MovieVersionId == movieVersionId &&
                        d.RemoteMovie.MovieVersionRevision == movieVersionRevision && d.RemoteMovie.Movie?.Id == movieId).ToList();
                }

                var prioritizedDecisions = _prioritizeDownloadDecision.PrioritizeDecisionsForMovies(decisions);
                var history = _historyService.FindByMovieId(movieId);

                return MapDecisions(prioritizedDecisions, history);
            }
            catch (SearchFailedException ex)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Movie search failed: " + ex.Message);
                throw new NzbDroneClientException(HttpStatusCode.InternalServerError, ex.Message);
            }
        }

        private async Task<List<ReleaseResource>> GetRss()
        {
            var reports = await _rssFetcherAndParser.Fetch();
            var decisions = _downloadDecisionMaker.GetRssDecision(reports);
            var prioritizedDecisions = _prioritizeDownloadDecision.PrioritizeDecisionsForMovies(decisions);

            return MapDecisions(prioritizedDecisions);
        }

        protected override ReleaseResource MapDecision(DownloadDecision decision, int initialWeight)
        {
            var resource = base.MapDecision(decision, initialWeight);
            _decisionCache.Set(GetCacheKey(resource), decision, TimeSpan.FromMinutes(30));

            return resource;
        }

        private static string GetCacheKey(ReleaseResource resource)
        {
            // GUIDs are indexer-local. Distinguish two simultaneous evaluations of one report
            // and leave older revisions addressable only for an explicit stale-result error.
            return $"{resource.IndexerId}:{resource.MovieVersionId}:{resource.MovieVersionRevision}:{resource.Guid}";
        }

        private List<ReleaseResource> MapDecisions(IEnumerable<DownloadDecision> decisions, List<MovieHistory> history)
        {
            var result = new List<ReleaseResource>();

            var byVersion = history.GroupBy(h => h.MovieVersionId ?? 0).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var downloadDecision in decisions)
            {
                var release = MapDecision(downloadDecision, result.Count);

                if (byVersion.TryGetValue(release.MovieVersionId ?? 0, out var versionHistory))
                {
                    release.History = AddHistory(downloadDecision.RemoteMovie.Release, versionHistory);
                }

                result.Add(release);
            }

            return result;
        }

        private ReleaseHistoryResource AddHistory(ReleaseInfo release, List<MovieHistory> history)
        {
            var grabbed = history.FirstOrDefault(h => h.EventType == MovieHistoryEventType.Grabbed &&
                                                      ((h.Data.TryGetValue("guid", out var guid) && guid == release.Guid) ||
                                                       (h.Data.TryGetValue("nzbInfoUrl", out var infoUrl) && infoUrl.IsNotNullOrWhiteSpace() && infoUrl.Equals(release.InfoUrl, StringComparison.Ordinal))));

            if (grabbed == null && release.DownloadProtocol == DownloadProtocol.Torrent)
            {
                if (release is not TorrentInfo torrentInfo)
                {
                    return null;
                }

                if (torrentInfo.InfoHash.IsNotNullOrWhiteSpace())
                {
                    grabbed = history.FirstOrDefault(h => h.EventType == MovieHistoryEventType.Grabbed &&
                                                          ReleaseComparer.SameTorrent(new ReleaseComparerModel(h),
                                                              torrentInfo));
                }

                if (grabbed == null)
                {
                    grabbed = history.FirstOrDefault(h => h.EventType == MovieHistoryEventType.Grabbed &&
                                                          h.SourceTitle == release.Title &&
                                                          (DownloadProtocol)Convert.ToInt32(
                                                              h.Data.GetValueOrDefault("protocol")) ==
                                                          DownloadProtocol.Torrent &&
                                                          ReleaseComparer.SameTorrent(new ReleaseComparerModel(h),
                                                              torrentInfo));
                }
            }
            else if (grabbed == null)
            {
                grabbed = history.FirstOrDefault(h => h.EventType == MovieHistoryEventType.Grabbed &&
                                                      ReleaseComparer.SameNzb(new ReleaseComparerModel(h),
                                                          release));
            }

            if (grabbed != null)
            {
                var resource = new ReleaseHistoryResource
                {
                    Grabbed = grabbed.Date,
                };

                var failedHistory = history.FirstOrDefault(h => h.EventType == MovieHistoryEventType.DownloadFailed &&
                                                                h.DownloadId == grabbed.DownloadId &&
                                                                h.GetDownloadClientId() == grabbed.GetDownloadClientId());

                if (failedHistory != null)
                {
                    resource.Failed = failedHistory.Date;
                }

                return resource;
            }

            return null;
        }
    }
}
