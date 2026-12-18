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
using NzbDrone.Core.MediaFiles;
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
        private readonly IMediaFileService _files;
        private readonly IUpgradableSpecification _upgrade;
        private readonly ICustomFormatCalculationService _formats;
        private readonly Logger _logger;

        public MovieSearchService(IMovieService movieService,
                                   IMovieCutoffService movieCutoffService,
                                   ISearchForReleases releaseSearchService,
                                   IProcessDownloadDecisions processDownloadDecisions,
                                   IQueueService queueService,
                                   IMediaFileService files,
                                   IUpgradableSpecification upgrade,
                                   ICustomFormatCalculationService formats,
                                   Logger logger)
        {
            _movieService = movieService;
            _movieCutoffService = movieCutoffService;
            _releaseSearchService = releaseSearchService;
            _processDownloadDecisions = processDownloadDecisions;
            _queueService = queueService;
            _files = files;
            _upgrade = upgrade;
            _formats = formats;
            _logger = logger;
        }

        public void Execute(MoviesSearchCommand message)
        {
            if (message.MovieVersionRevision.HasValue && !message.MovieVersionId.HasValue)
            {
                return;
            }

            var movies = _movieService.GetMovies(message.MovieIds)
                .Where(m => (m.Monitored && m.IsAvailable()) || message.Trigger == CommandTrigger.Manual);
            SearchForBulkMovies(movies, message).GetAwaiter().GetResult();
        }

        public void Execute(MissingMoviesSearchCommand message)
        {
            var movies = _movieService.GetAllMovies().Where(m => m.Monitored && m.Year > 0 && (!m.HasFile || m.RequiresVersionSelection));
            SearchForBulkMovies(movies, message).GetAwaiter().GetResult();
        }

        public void Execute(CutoffUnmetMoviesSearchCommand message)
        {
            var pagingSpec = new PagingSpec<Movie>
            {
                Page = 1,
                PageSize = 100000,
                SortDirection = SortDirection.Ascending,
                SortKey = "Id"
            };

            pagingSpec.FilterExpressions.Add(v => v.Monitored == true);
            var legacy = _movieCutoffService.MoviesWhereCutoffUnmet(pagingSpec).Records.Where(m => !m.RequiresVersionSelection);
            var managed = _movieService.GetAllMovies().Where(m => m.Monitored && m.RequiresVersionSelection);
            SearchForBulkMovies(legacy.Concat(managed), message).GetAwaiter().GetResult();
        }

        private async Task SearchForBulkMovies(IEnumerable<Movie> candidates, Command command)
        {
            var requested = command as MoviesSearchCommand;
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
                    HashSet<int> targets = null;
                    if (movie.RequiresVersionSelection || versionId.HasValue)
                    {
                        if (!movie.Monitored || (requested?.IsRetry == true && !versionId.HasValue))
                        {
                            continue;
                        }

                        var currentFiles = command is CutoffUnmetMoviesSearchCommand ? _files.GetFilesByMovie(movie.Id) : null;
                        targets = movie.Versions.Where(v =>
                            (!versionId.HasValue || v.Id == versionId) &&
                            (requested?.MovieVersionRevision == null || requested.MovieVersionRevision == v.Revision) &&
                            !queued[movie.Id].Contains(v.Id) && MovieVersionMatcher.IneligibleReason(movie, v) == null &&
                            (command is not MissingMoviesSearchCommand || !v.MovieFileId.HasValue) &&
                            (currentFiles == null || BelowCutoff(movie, v, currentFiles)))
                            .Select(v => v.Id).ToHashSet();

                        if (targets.Count == 0)
                        {
                            continue;
                        }
                    }
                    else if (requested == null && queued.Contains(movie.Id))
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

        private bool BelowCutoff(Movie movie, MovieVersion target, List<MovieFile> files)
        {
            var file = files.Find(f => f.Id == target.MovieFileId && f.MovieVersionId == target.Id);
            if (file == null || !target.QualityProfile.UpgradeAllowed)
            {
                return false;
            }

            var scoped = movie.ForVersion(target, file);
            return _upgrade.CutoffNotMet(target.QualityProfile, file.Quality, _formats.ParseCustomFormat(scoped.MovieFile));
        }
    }
}
