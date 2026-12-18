using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Events;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Download;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Translations;
using NzbDrone.Core.MovieStats;
using NzbDrone.SignalR;
using Radarr.Http;
using Radarr.Http.Extensions;
using Radarr.Http.REST;

namespace Radarr.Api.V3.Movies
{
    public abstract class MovieControllerWithSignalR : RestControllerWithSignalR<MovieResource, Movie>,
                                                         IHandle<MovieGrabbedEvent>,
                                                         IHandle<MovieFileImportedEvent>,
                                                         IHandle<MovieFileDeletedEvent>
    {
        protected readonly IMovieService _movieService;
        protected readonly IMovieTranslationService _movieTranslationService;
        protected readonly IMovieStatisticsService _movieStatisticsService;
        protected readonly IUpgradableSpecification _upgradableSpecification;
        protected readonly ICustomFormatCalculationService _formatCalculator;
        protected readonly IConfigService _configService;
        protected readonly IMapCoversToLocal _coverMapper;

        protected MovieControllerWithSignalR(IMovieService movieService,
                                           IMovieTranslationService movieTranslationService,
                                           IMovieStatisticsService movieStatisticsService,
                                           IUpgradableSpecification upgradableSpecification,
                                           ICustomFormatCalculationService formatCalculator,
                                           IConfigService configService,
                                           IMapCoversToLocal coverMapper,
                                           IBroadcastSignalRMessage signalRBroadcaster)
            : base(signalRBroadcaster)
        {
            _movieService = movieService;
            _movieTranslationService = movieTranslationService;
            _movieStatisticsService = movieStatisticsService;
            _upgradableSpecification = upgradableSpecification;
            _formatCalculator = formatCalculator;
            _configService = configService;
            _coverMapper = coverMapper;
        }

        protected MovieControllerWithSignalR(IMovieService movieService,
                                           IUpgradableSpecification upgradableSpecification,
                                           ICustomFormatCalculationService formatCalculator,
                                           IBroadcastSignalRMessage signalRBroadcaster,
                                           string resource)
            : base(signalRBroadcaster)
        {
            _movieService = movieService;
            _upgradableSpecification = upgradableSpecification;
            _formatCalculator = formatCalculator;
        }

        protected override MovieResource GetResourceById(int id)
        {
            var movie = _movieService.GetMovie(id);
            var resource = MapToResource(movie);
            return resource;
        }

        protected MovieResource MapToResource(Movie movie)
        {
            if (movie == null)
            {
                return null;
            }

            var availDelay = _configService.AvailabilityDelay;
            var language = (Language)_configService.MovieInfoLanguage;

            var translations = _movieTranslationService.GetAllTranslationsForMovieMetadata(movie.MovieMetadataId);
            var translation = GetMovieTranslation(translations, movie.MovieMetadata, language);

            var resource = movie.ToResource(availDelay, translation, _upgradableSpecification, _formatCalculator);
            FetchAndLinkMovieStatistics(resource);

            _coverMapper.ConvertToLocalUrls(resource.Id, resource.Images, resource.Added);

            return resource;
        }

        protected List<MovieResource> MapToResource(List<Movie> movies)
        {
            var resources = new List<MovieResource>();
            var availDelay = _configService.AvailabilityDelay;
            var language = (Language)_configService.MovieInfoLanguage;

            foreach (var movie in movies)
            {
                if (movie == null)
                {
                    continue;
                }

                var translations = _movieTranslationService.GetAllTranslationsForMovieMetadata(movie.MovieMetadataId);
                var translation = GetMovieTranslation(translations, movie.MovieMetadata, language);

                var resource = movie.ToResource(availDelay, translation, _upgradableSpecification, _formatCalculator);
                FetchAndLinkMovieStatistics(resource);

                resources.Add(resource);
            }

            return resources;
        }

        protected PagingResource<MovieResource> MapWanted(PagingSpec<Movie> page, bool missing)
        {
            var language = (Language)_configService.MovieInfoLanguage;
            var delay = _configService.AvailabilityDelay;
            var batches = page.Records.Chunk(500).ToList();
            var translations = batches.SelectMany(batch => _movieTranslationService.GetTranslationsForMovies(batch.Select(m => m.MovieMetadataId).ToArray()))
                                      .ToLookup(t => t.MovieMetadataId);
            var statistics = batches.SelectMany(batch => _movieStatisticsService.MovieStatistics(batch.Select(m => m.Id).ToArray()))
                                    .ToDictionary(s => s.MovieId);

            return page.ApplyToPage(p => p, movie =>
            {
                var translation = GetMovieTranslation(translations[movie.MovieMetadataId], movie.MovieMetadata, language);
                var resource = movie.ToResource(delay, translation, _upgradableSpecification, _formatCalculator);
                LinkMovieStatistics(resource, statistics.GetValueOrDefault(movie.Id) ?? new MovieStatistics());
                _coverMapper.ConvertToLocalUrls(resource.Id, resource.Images, resource.Added);
                resource.WantedVersionIds = resource.Versions
                    .Where(v => missing ? v.WantedMissing : v.WantedCutoff)
                    .Select(v => v.Id).ToList();
                return resource;
            });
        }

        private MovieTranslation GetMovieTranslation(IEnumerable<MovieTranslation> translations, MovieMetadata movie, Language language)
        {
            if (language == Language.Original)
            {
                return new MovieTranslation
                {
                    Title = movie.OriginalTitle,
                    Overview = movie.Overview
                };
            }

            return translations.FirstOrDefault(t => t.Language == language && t.MovieMetadataId == movie.Id);
        }

        private void FetchAndLinkMovieStatistics(MovieResource resource)
        {
            LinkMovieStatistics(resource, _movieStatisticsService.MovieStatistics(resource.Id));
        }

        private void LinkMovieStatistics(MovieResource resource, MovieStatistics movieStatistics)
        {
            resource.Statistics = movieStatistics.ToResource(resource);
            resource.HasFile = movieStatistics.MovieFileCount > 0;
            resource.SizeOnDisk = movieStatistics.SizeOnDisk;
        }

        [NonAction]
        public void Handle(MovieGrabbedEvent message)
        {
            var resource = GetResourceById(message.Movie.Movie.Id);
            resource.Grabbed = true;

            BroadcastResourceChange(ModelAction.Updated, resource);
        }

        [NonAction]
        public void Handle(MovieFileImportedEvent message)
        {
            BroadcastResourceChange(ModelAction.Updated, message.ImportedMovie.Movie.Id);
        }

        [NonAction]
        public void Handle(MovieFileDeletedEvent message)
        {
            BroadcastResourceChange(ModelAction.Updated, message.MovieFile.Movie.Id);
        }
    }
}
