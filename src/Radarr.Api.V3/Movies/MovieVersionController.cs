using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.Movies;
using Radarr.Http;

namespace Radarr.Api.V3.Movies
{
    [V3ApiController]
    public class MovieVersionController : Controller
    {
        private readonly IMovieVersionService _versions;
        private readonly IMovieService _movies;
        private readonly IUpgradableSpecification _upgrade;
        private readonly ICustomFormatCalculationService _formats;

        public MovieVersionController(IMovieVersionService versions, IMovieService movies, IUpgradableSpecification upgrade, ICustomFormatCalculationService formats)
        {
            _versions = versions;
            _movies = movies;
            _upgrade = upgrade;
            _formats = formats;
        }

        private MovieVersionResource Map(MovieVersion version)
        {
            var movie = _movies.GetMovie(version.MovieId);
            var current = movie.Versions.SingleOrDefault(v => v.Id == version.Id) ?? throw new ModelNotFoundException(typeof(MovieVersion), version.Id);
            return current.ToResource(MovieVersionStatus.Evaluate(movie, current, _upgrade, _formats));
        }

        [HttpGet]
        public Ok<List<MovieVersionResource>> GetVersions([FromQuery] int movieId)
        {
            if (movieId <= 0)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, "A movie ID is required.");
            }

            return Execute(() =>
            {
                var movie = _movies.GetMovie(movieId);
                return TypedResults.Ok(movie.Versions.Select(v => v.ToResource(MovieVersionStatus.Evaluate(movie, v, _upgrade, _formats))).ToList());
            });
        }

        [HttpGet("{id:int}")]
        public Ok<MovieVersionResource> GetVersion(int id)
        {
            return Execute(() => TypedResults.Ok(Map(_versions.Get(id))));
        }

        [HttpPost]
        public Created<MovieVersionResource> CreateVersion([FromBody] MovieVersionResource resource)
        {
            return Execute(() =>
            {
                var version = resource.ToModel();
                version.Id = 0;
                var saved = _versions.Add(version);
                return TypedResults.Created($"{Request.Path}/{saved.Id}", Map(saved));
            });
        }

        [HttpPut("{id:int}")]
        public Ok<MovieVersionResource> UpdateVersion(int id, [FromBody] MovieVersionResource resource)
        {
            if (resource.Id != 0 && resource.Id != id)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, "The version ID does not match the URL.");
            }

            return Execute(() =>
            {
                var version = resource.ToModel();
                version.Id = id;
                return TypedResults.Ok(Map(_versions.Update(version)));
            });
        }

        [HttpPut("{id:int}/file")]
        public Ok<MovieVersionResource> AssignFile(int id, [FromBody] MovieVersionAssignmentResource assignment)
        {
            return Execute(() => TypedResults.Ok(Map(_versions.AssignFile(id, assignment.MovieFileId, assignment.Revision, assignment.SourceVersionId))));
        }

        [HttpDelete("{id:int}/file")]
        public Ok<MovieVersionResource> UnassignFile(int id, [FromQuery] int movieFileId, [FromQuery] int revision)
        {
            return Execute(() => TypedResults.Ok(Map(_versions.UnassignFile(id, movieFileId, revision))));
        }

        [HttpDelete("{id:int}")]
        public Ok DeleteVersion(int id, [FromQuery] int revision)
        {
            return Execute(() =>
            {
                _versions.Delete(id, revision);
                return TypedResults.Ok();
            });
        }

        internal static T Execute<T>(Func<T> action)
        {
            try
            {
                return action();
            }
            catch (ModelNotFoundException ex)
            {
                throw new NzbDroneClientException(HttpStatusCode.NotFound, ex.Message);
            }
            catch (ArgumentException ex)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict, ex.Message);
            }
        }
    }
}
