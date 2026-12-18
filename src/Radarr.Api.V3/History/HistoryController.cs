using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Download;
using NzbDrone.Core.History;
using NzbDrone.Core.Movies;
using Radarr.Api.V3.Movies;
using Radarr.Http;
using Radarr.Http.Extensions;

namespace Radarr.Api.V3.History
{
    [V3ApiController]
    public class HistoryController : Controller
    {
        private readonly IHistoryService _historyService;
        private readonly IMovieService _movieService;
        private readonly ICustomFormatCalculationService _formatCalculator;
        private readonly IUpgradableSpecification _upgradableSpecification;
        private readonly IFailedDownloadService _failedDownloadService;

        public HistoryController(IHistoryService historyService,
                             IMovieService movieService,
                             ICustomFormatCalculationService formatCalculator,
                             IUpgradableSpecification upgradableSpecification,
                             IFailedDownloadService failedDownloadService)
        {
            _historyService = historyService;
            _movieService = movieService;
            _formatCalculator = formatCalculator;
            _upgradableSpecification = upgradableSpecification;
            _failedDownloadService = failedDownloadService;
        }

        private List<MovieHistory> LinkVersions(List<MovieHistory> rows)
        {
            // History joins the movie default. Resolve the current profile for versioned rows
            // in batches and keep the original recorded label even after a rename or deletion.
            var movies = rows.Where(h => h.MovieVersionId.HasValue).Select(h => h.MovieId).Distinct()
                .Chunk(500).SelectMany(ids => _movieService.GetMovies(ids)).ToDictionary(m => m.Id);
            foreach (var row in rows)
            {
                if (movies.TryGetValue(row.MovieId, out var movie))
                {
                    row.Movie = movie;
                }
            }

            return rows;
        }

        protected HistoryResource MapToResource(MovieHistory model, bool includeMovie)
        {
            if (model.Movie == null)
            {
                model.Movie = _movieService.GetMovie(model.MovieId);
            }

            var resource = model.ToResource(_formatCalculator);

            if (includeMovie)
            {
                resource.Movie = model.Movie.ToResource(0, null, _upgradableSpecification, _formatCalculator);
            }

            if (model.Movie != null)
            {
                var profile = model.Movie.Versions.FirstOrDefault(v => v.Id == model.MovieVersionId)?.QualityProfile ?? model.Movie.QualityProfile;
                resource.QualityCutoffNotMet = _upgradableSpecification.QualityCutoffNotMet(profile, model.Quality);
            }

            return resource;
        }

        [HttpGet]
        [Produces("application/json")]
        public Ok<PagingResource<HistoryResource>> GetHistory([FromQuery] PagingRequestResource paging, bool includeMovie, [FromQuery(Name = "eventType")] int[] eventTypes, string downloadId, [FromQuery] int[] movieIds = null, [FromQuery] int[] languages = null, [FromQuery] int[] quality = null)
        {
            var pagingResource = new PagingResource<HistoryResource>(paging);
            var pagingSpec = pagingResource.MapToPagingSpec<HistoryResource, MovieHistory>(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "date",
                    "languages",
                    "movieMetadata.sortTitle",
                    "quality"
                },
                "date",
                SortDirection.Descending);

            if (eventTypes != null && eventTypes.Any())
            {
                 pagingSpec.FilterExpressions.Add(v => eventTypes.Contains((int)v.EventType));
            }

            if (downloadId.IsNotNullOrWhiteSpace())
            {
                pagingSpec.FilterExpressions.Add(h => h.DownloadId == downloadId);
            }

            if (movieIds != null && movieIds.Any())
            {
                pagingSpec.FilterExpressions.Add(h => movieIds.Contains(h.MovieId));
            }

            var page = _historyService.Paged(pagingSpec, languages, quality);
            LinkVersions(page.Records);
            return TypedResults.Ok(page.ApplyToPage(p => p, h => MapToResource(h, includeMovie)));
        }

        [HttpGet("since")]
        [Produces("application/json")]
        public Ok<List<HistoryResource>> GetHistorySince(DateTime date, MovieHistoryEventType? eventType = null, bool includeMovie = false)
        {
            return TypedResults.Ok(LinkVersions(_historyService.Since(date, eventType)).Select(h => MapToResource(h, includeMovie)).ToList());
        }

        [HttpGet("movie")]
        [Produces("application/json")]
        public Ok<List<HistoryResource>> GetMovieHistory(int movieId, MovieHistoryEventType? eventType = null, bool includeMovie = false)
        {
            return TypedResults.Ok(LinkVersions(_historyService.GetByMovieId(movieId, eventType)).Select(h => MapToResource(h, includeMovie)).ToList());
        }

        [HttpPost("failed/{id}")]
        public Ok<object> MarkAsFailed([FromRoute] int id)
        {
            _failedDownloadService.MarkAsFailed(id);
            return TypedResults.Ok<object>(new { });
        }
    }
}
