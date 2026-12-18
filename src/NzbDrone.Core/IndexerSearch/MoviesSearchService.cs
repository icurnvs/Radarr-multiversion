using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Queue;

namespace NzbDrone.Core.IndexerSearch
{
    public class MovieSearchService : IExecute<MoviesSearchCommand>, IExecute<MissingMoviesSearchCommand>, IExecute<CutoffUnmetMoviesSearchCommand>
    {
        private readonly IMovieService _movieService;
        private readonly IMovieCutoffService _movieCutoffService;
        private readonly ISearchForReleases _releaseSearchService;
        private readonly IProcessDownloadDecisions _processDownloadDecisions;
        private readonly IQueueService _queueService;
        private readonly IUpgradableSpecification _upgrade;
        private readonly ICustomFormatCalculationService _formats;
        private readonly Logger _logger;

        public MovieSearchService(IMovieService movieService,
                                   IMovieCutoffService movieCutoffService,
                                   ISearchForReleases releaseSearchService,
                                   IProcessDownloadDecisions processDownloadDecisions,
                                   IQueueService queueService,
                                   IUpgradableSpecification upgrade,
                                   ICustomFormatCalculationService formats,
                                   Logger logger)
        {
            _movieService = movieService;
            _movieCutoffService = movieCutoffService;
            _releaseSearchService = releaseSearchService;
            _processDownloadDecisions = processDownloadDecisions;
            _queueService = queueService;
            _upgrade = upgrade;
            _formats = formats;
            _logger = logger;
        }

        public void Execute(MoviesSearchCommand message)
        {
            if ((message.MovieVersionRevision.HasValue && !message.MovieVersionId.HasValue) ||
                (message.MovieVersionIds != null && (message.MovieVersionId.HasValue || message.MovieVersionIds.Count == 0)))
            {
                return;
            }

            var movies = _movieService.GetMovies(message.MovieIds)
                .Where(m => (m.Monitored && m.IsAvailable()) || message.Trigger == CommandTrigger.Manual);
            SearchForBulkMovies(movies, message).GetAwaiter().GetResult();
        }

        public void Execute(MissingMoviesSearchCommand message)
        {
            var movies = _movieService.MoviesWithoutFiles(WantedSearch()).Records;
            SearchForBulkMovies(movies, message).GetAwaiter().GetResult();
        }

        public void Execute(CutoffUnmetMoviesSearchCommand message)
        {
            var movies = _movieCutoffService.MoviesWhereCutoffUnmet(WantedSearch()).Records;
            SearchForBulkMovies(movies, message).GetAwaiter().GetResult();
        }

        private static PagingSpec<Movie> WantedSearch()
        {
            var spec = new PagingSpec<Movie> { Page = 1, PageSize = int.MaxValue, SortKey = "Movies.Id" };
            spec.FilterExpressions.Add(m => m.Monitored == true);
            return spec;
        }

        private async Task SearchForBulkMovies(IEnumerable<Movie> candidates, Command command)
        {
            var requested = command as MoviesSearchCommand;
            var selected = requested?.MovieVersionIds?.ToHashSet();
            var manual = command.Trigger == CommandTrigger.Manual;
            var movies = candidates.DistinctBy(m => m.Id).OrderBy(m => m.LastSearchTime ?? DateTime.MinValue).ToList();
            var queued = _queueService.GetQueue().Where(q => q.Movie != null && q.TrackedDownloadState != TrackedDownloadState.FailedPending)
                .ToLookup(q => q.Movie.Id, q => q.RemoteMovie?.MovieVersionId);
            var downloadedCount = 0;
            _logger.ProgressInfo("Performing search for {0} movies", movies.Count);

            foreach (var movie in movies)
            {
                try
                {
                    var versionId = requested?.MovieVersionId;

                    // A selected row for the unrestricted default still uses the legacy workflow.
                    if (selected != null && (!movie.Monitored || !movie.Versions.Any(v => selected.Contains(v.Id))))
                    {
                        continue;
                    }

                    HashSet<int> targets = null;
                    if (movie.RequiresVersionSelection || versionId.HasValue)
                    {
                        if (!movie.Monitored || (requested?.IsRetry == true && !versionId.HasValue))
                        {
                            continue;
                        }

                        targets = movie.Versions.Where(v =>
                            (!versionId.HasValue || v.Id == versionId) &&
                            (selected == null || selected.Contains(v.Id)) &&
                            (requested?.MovieVersionRevision == null || requested.MovieVersionRevision == v.Revision) &&
                            !queued[movie.Id].Contains(v.Id) && MovieVersionMatcher.IneligibleReason(movie, v) == null &&
                            (command is not MissingMoviesSearchCommand || MovieVersionStatus.IsMissing(movie, v)) &&
                            (command is not CutoffUnmetMoviesSearchCommand || MovieVersionStatus.Evaluate(movie, v, _upgrade, _formats).CutoffUnmet))
                            .Select(v => v.Id).ToHashSet();

                        if (targets.Count == 0)
                        {
                            continue;
                        }
                    }
                    else if ((requested == null || selected != null) && queued.Contains(movie.Id))
                    {
                        continue;
                    }

                    var decisions = await _releaseSearchService.MovieSearch(movie, manual, false, versionId, targets);
                    if (targets != null)
                    {
                        decisions = decisions.Where(d => d.RemoteMovie.Movie?.Id == movie.Id &&
                            d.RemoteMovie.MovieVersionId is int id && targets.Contains(id) &&
                            (requested?.MovieVersionRevision == null || requested.MovieVersionRevision == d.RemoteMovie.MovieVersionRevision)).ToList();
                    }

                    downloadedCount += (await _processDownloadDecisions.ProcessDecisions(decisions)).Grabbed.Count;
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Unable to search for movie: [{0}]", movie.Id);
                }
            }

            _logger.ProgressInfo("Completed search for {0} movies. {1} reports downloaded.", movies.Count, downloadedCount);
        }
    }
}
