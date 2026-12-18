using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Events;
using NzbDrone.Core.Movies.Translations;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;

namespace NzbDrone.Core.IndexerSearch
{
    public interface ISearchForReleases
    {
        Task<List<DownloadDecision>> MovieSearch(int movieId, bool userInvokedSearch, bool interactiveSearch, int? movieVersionId = null);
        Task<List<DownloadDecision>> MovieSearch(Movie movie, bool userInvokedSearch, bool interactiveSearch, int? movieVersionId = null, IReadOnlySet<int> movieVersionIds = null);
    }

    public class ReleaseSearchService : ISearchForReleases
    {
        private readonly IIndexerFactory _indexerFactory;
        private readonly IMakeDownloadDecision _makeDownloadDecision;
        private readonly IMovieService _movieService;
        private readonly IMovieTranslationService _movieTranslationService;
        private readonly IQualityProfileService _qualityProfileService;
        private readonly IMovieVersionService _versions;
        private readonly IEventAggregator _events;
        private readonly Logger _logger;

        public ReleaseSearchService(IIndexerFactory indexerFactory,
                                IMakeDownloadDecision makeDownloadDecision,
                                IMovieService movieService,
                                IMovieTranslationService movieTranslationService,
                                IQualityProfileService qualityProfileService,
                                IMovieVersionService versions,
                                IEventAggregator events,
                                Logger logger)
        {
            _indexerFactory = indexerFactory;
            _makeDownloadDecision = makeDownloadDecision;
            _movieService = movieService;
            _movieTranslationService = movieTranslationService;
            _qualityProfileService = qualityProfileService;
            _versions = versions;
            _events = events;
            _logger = logger;
        }

        public async Task<List<DownloadDecision>> MovieSearch(int movieId, bool userInvokedSearch, bool interactiveSearch, int? movieVersionId = null)
        {
            var movie = _movieService.GetMovie(movieId);
            return await MovieSearch(movie, userInvokedSearch, interactiveSearch, movieVersionId);
        }

        public async Task<List<DownloadDecision>> MovieSearch(Movie movie, bool userInvokedSearch, bool interactiveSearch, int? movieVersionId = null, IReadOnlySet<int> movieVersionIds = null)
        {
            var targets = movie.Versions.Where(v =>
                (!movieVersionId.HasValue || v.Id == movieVersionId) &&
                (movieVersionIds == null || movieVersionIds.Contains(v.Id)) &&
                (interactiveSearch || (v.Monitored && !v.NeedsReview))).ToList();
            if ((movieVersionId.HasValue || movie.RequiresVersionSelection) && targets.Count == 0)
            {
                return new List<DownloadDecision>();
            }

            var searchSpec = Get<MovieSearchCriteria>(movie, userInvokedSearch, interactiveSearch, targets);
            searchSpec.MovieVersionId = movieVersionId;
            var decisions = await Dispatch(indexer => indexer.Fetch(searchSpec), searchSpec, targets);
            if (movieVersionIds != null)
            {
                decisions = decisions.Where(d => d.RemoteMovie.MovieVersionId is int id && movieVersionIds.Contains(id)).ToList();
            }

            return DeDupeDecisions(decisions);
        }

        private TSpec Get<TSpec>(Movie movie, bool userInvokedSearch, bool interactiveSearch, List<MovieVersion> targets)
            where TSpec : SearchCriteriaBase, new()
        {
            var spec = new TSpec
            {
                Movie = movie,
                UserInvokedSearch = userInvokedSearch,
                InteractiveSearch = interactiveSearch
            };

            var wantedLanguages = targets.Select(v => v.QualityProfileId).DefaultIfEmpty(movie.QualityProfileId).Distinct()
                .SelectMany(id => _qualityProfileService.GetAcceptableLanguages(id) ?? new List<Languages.Language>()).ToHashSet();
            var translations = _movieTranslationService.GetAllTranslationsForMovieMetadata(movie.MovieMetadataId);
            movie.MovieMetadata.Value.Translations = translations;

            var queryTranslations = new List<string>
            {
                movie.MovieMetadata.Value.Title,
                movie.MovieMetadata.Value.OriginalTitle
            };

            // Add Translation of wanted languages to search query
            foreach (var translation in translations.Where(a => wantedLanguages.Contains(a.Language)))
            {
                queryTranslations.Add(translation.Title);
            }

            spec.SceneTitles = queryTranslations.Where(t => t.IsNotNullOrWhiteSpace()).Distinct(StringComparer.InvariantCultureIgnoreCase).ToList();

            return spec;
        }

        private async Task<List<DownloadDecision>> Dispatch(Func<IIndexer, Task<IList<ReleaseInfo>>> searchAction, SearchCriteriaBase criteriaBase, List<MovieVersion> targets)
        {
            var indexers = criteriaBase.InteractiveSearch ?
                _indexerFactory.InteractiveSearchEnabled() :
                _indexerFactory.AutomaticSearchEnabled();

            // Filter indexers to untagged indexers and indexers with intersecting tags
            indexers = indexers.Where(i => i.Definition.Tags.Empty() || i.Definition.Tags.Intersect(criteriaBase.Movie.Tags).Any()).ToList();

            _logger.ProgressInfo("Searching indexers for {0}. {1} active indexers", criteriaBase, indexers.Count);

            var tasks = indexers.Select(indexer => DispatchIndexer(searchAction, indexer, criteriaBase));

            var batch = await Task.WhenAll(tasks);

            var reports = batch.SelectMany(x => x).ToList();

            _logger.ProgressDebug("Total of {0} reports were found for {1} from {2} indexers", reports.Count, criteriaBase, indexers.Count);

            // Update the last search time for movie if at least 1 indexer was searched.
            if (indexers.Any())
            {
                var lastSearchTime = DateTime.UtcNow;
                _logger.Debug("Setting last search time to: {0}", lastSearchTime);

                criteriaBase.Movie.LastSearchTime = lastSearchTime;
                _movieService.UpdateLastSearchTime(criteriaBase.Movie);
                if (criteriaBase.Movie.RequiresVersionSelection || criteriaBase.MovieVersionId.HasValue)
                {
                    _versions.MarkSearched(criteriaBase.Movie.Id, targets.Select(v => v.Id), lastSearchTime);
                    _events.PublishEvent(new MovieVersionStatusChangedEvent(criteriaBase.Movie.Id));
                }
            }

            return _makeDownloadDecision.GetSearchDecision(reports, criteriaBase).ToList();
        }

        private async Task<IList<ReleaseInfo>> DispatchIndexer(Func<IIndexer, Task<IList<ReleaseInfo>>> searchAction, IIndexer indexer, SearchCriteriaBase criteriaBase)
        {
            try
            {
                return await searchAction(indexer);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error while searching for {0}", criteriaBase);
            }

            return Array.Empty<ReleaseInfo>();
        }

        private List<DownloadDecision> DeDupeDecisions(List<DownloadDecision> decisions)
        {
            // An indexer GUID can have distinct previews for different versions.
            return decisions.GroupBy(d =>
                {
                    var release = d.RemoteMovie.Release;
                    var identity = string.IsNullOrWhiteSpace(release.Guid) ? ReleaseIdentity.Key(release) ?? release.Title : release.Guid;
                    return (release.IndexerId, identity, d.RemoteMovie.MovieVersionId);
                })
                .Select(d => d.OrderBy(v => v.Rejections.Count()).ThenBy(v => v.RemoteMovie?.Release?.IndexerPriority ?? IndexerDefinition.DefaultPriority).First())
                .ToList();
        }
    }
}
