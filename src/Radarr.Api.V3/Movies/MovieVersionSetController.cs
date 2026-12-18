using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.Movies;
using Radarr.Http;
using Radarr.Http.REST;
using static Radarr.Api.V3.Movies.MovieVersionController;

namespace Radarr.Api.V3.Movies;

public class MovieVersionSetResource : RestResource
{
    public string Name { get; set; }
    public int Revision { get; set; }
    public List<MovieVersionResource> Versions { get; set; }

    public MovieVersionSet ToModel(int id)
    {
        return new MovieVersionSet
        {
            Id = id,
            Name = Name,
            Revision = Revision,
            Versions = Versions?.Select(v => v?.ToModel()).ToList()
        };
    }
}

public class MovieVersionSetRequest
{
    public int Revision { get; set; }
    public List<int> MovieIds { get; set; }
}

public class MovieVersionSetResultResource
{
    public int MovieId { get; set; }
    public List<MovieVersionResource> Added { get; set; }
    public List<MovieVersionResource> Skipped { get; set; }
}

[V3ApiController]
public class MovieVersionSetController : Controller
{
    private readonly IMovieVersionSetService _sets;

    public MovieVersionSetController(IMovieVersionSetService sets)
    {
        _sets = sets;
    }

    [HttpGet]
    public Ok<List<MovieVersionSetResource>> GetSets()
    {
        return TypedResults.Ok(_sets.All().Select(ToResource).ToList());
    }

    [HttpGet("{id:int}")]
    public Ok<MovieVersionSetResource> GetSet(int id)
    {
        return Execute(() => TypedResults.Ok(ToResource(_sets.Get(id))));
    }

    [HttpPost]
    public Created<MovieVersionSetResource> CreateSet([FromBody] MovieVersionSetResource resource)
    {
        return Execute(() =>
        {
            var saved = _sets.Save(resource.ToModel(0));
            return TypedResults.Created($"{Request.Path}/{saved.Id}", ToResource(saved));
        });
    }

    [HttpPut("{id:int}")]
    public Ok<MovieVersionSetResource> UpdateSet(int id, [FromBody] MovieVersionSetResource resource)
    {
        if (id <= 0 || (resource.Id != 0 && resource.Id != id))
        {
            throw new NzbDroneClientException(HttpStatusCode.BadRequest, "The version set ID does not match the URL.");
        }

        return Execute(() => TypedResults.Ok(ToResource(_sets.Save(resource.ToModel(id)))));
    }

    [HttpDelete("{id:int}")]
    public Ok DeleteSet(int id, [FromQuery] int revision)
    {
        return Execute(() =>
        {
            _sets.Delete(id, revision);
            return TypedResults.Ok();
        });
    }

    [HttpPost("{id:int}/preview")]
    public Ok<List<MovieVersionSetResultResource>> Preview(int id, [FromBody] MovieVersionSetRequest request)
    {
        return ApplySet(id, request, true);
    }

    [HttpPost("{id:int}/apply")]
    public Ok<List<MovieVersionSetResultResource>> Apply(int id, [FromBody] MovieVersionSetRequest request)
    {
        return ApplySet(id, request, false);
    }

    private Ok<List<MovieVersionSetResultResource>> ApplySet(int id, MovieVersionSetRequest request, bool preview)
    {
        return Execute(() => TypedResults.Ok(_sets.Apply(id, request.Revision, request.MovieIds, preview)
            .Select(r => new MovieVersionSetResultResource
            {
                MovieId = r.MovieId,
                Added = r.Added.Select(v => v.ToResource()).ToList(),
                Skipped = r.Skipped.Select(v => v.ToResource()).ToList()
            }).ToList()));
    }

    private static MovieVersionSetResource ToResource(MovieVersionSet set)
    {
        return new MovieVersionSetResource
        {
            Id = set.Id,
            Name = set.Name,
            Revision = set.Revision,
            Versions = set.Versions.Select(v => v.ToResource()).ToList()
        };
    }
}
