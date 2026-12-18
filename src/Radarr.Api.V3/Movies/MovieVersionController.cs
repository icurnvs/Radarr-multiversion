using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.Movies;
using Radarr.Http;

namespace Radarr.Api.V3.Movies
{
    [V3ApiController]
    public class MovieVersionController : Controller
    {
        private readonly IMovieVersionService _versions;

        public MovieVersionController(IMovieVersionService versions)
        {
            _versions = versions;
        }

        [HttpGet]
        public Ok<List<MovieVersionResource>> GetVersions([FromQuery] int movieId)
        {
            if (movieId <= 0)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, "A movie ID is required.");
            }

            return Execute(() => TypedResults.Ok(_versions.GetByMovie(movieId).Select(v => v.ToResource()).ToList()));
        }

        [HttpGet("{id:int}")]
        public Ok<MovieVersionResource> GetVersion(int id)
        {
            return Execute(() => TypedResults.Ok(_versions.Get(id).ToResource()));
        }

        [HttpPost]
        public Created<MovieVersionResource> CreateVersion([FromBody] MovieVersionResource resource)
        {
            return Execute(() =>
            {
                var version = resource.ToModel();
                version.Id = 0;
                var saved = _versions.Add(version);
                return TypedResults.Created($"{Request.Path}/{saved.Id}", saved.ToResource());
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
                return TypedResults.Ok(_versions.Update(version).ToResource());
            });
        }

        [HttpPut("{id:int}/file")]
        public Ok<MovieVersionResource> AssignFile(int id, [FromBody] MovieVersionAssignmentResource assignment)
        {
            return Execute(() => TypedResults.Ok(_versions.AssignFile(id, assignment.MovieFileId, assignment.Revision, assignment.SourceVersionId).ToResource()));
        }

        [HttpDelete("{id:int}/file")]
        public Ok<MovieVersionResource> UnassignFile(int id, [FromQuery] int movieFileId, [FromQuery] int revision)
        {
            return Execute(() => TypedResults.Ok(_versions.UnassignFile(id, movieFileId, revision).ToResource()));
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

        private static T Execute<T>(Func<T> action)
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
