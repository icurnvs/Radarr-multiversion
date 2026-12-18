using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine.Specifications;

namespace NzbDrone.Core.Movies;

public interface IMovieCutoffService
{
    PagingSpec<Movie> MoviesWhereCutoffUnmet(PagingSpec<Movie> pagingSpec);
}

public class MovieCutoffService : IMovieCutoffService
{
    private readonly IMovieRepository _movies;
    private readonly IUpgradableSpecification _upgrade;
    private readonly ICustomFormatCalculationService _formats;

    public MovieCutoffService(IMovieRepository movies, IUpgradableSpecification upgrade, ICustomFormatCalculationService formats)
    {
        _movies = movies;
        _upgrade = upgrade;
        _formats = formats;
    }

    public PagingSpec<Movie> MoviesWhereCutoffUnmet(PagingSpec<Movie> pagingSpec)
    {
        // Custom formats depend on parsed file metadata and cannot be inferred from a stored
        // quality ID. Count matches before paging while retaining only this page in memory.
        var offset = (long)Math.Max(0, pagingSpec.Page - 1) * pagingSpec.PageSize;
        pagingSpec.Records = new List<Movie>();
        pagingSpec.TotalRecords = 0;

        foreach (var movie in _movies.CutoffCandidates(pagingSpec))
        {
            if (!movie.Versions.Any(v => MovieVersionStatus.Evaluate(movie, v, _upgrade, _formats).CutoffUnmet))
            {
                continue;
            }

            if (pagingSpec.TotalRecords >= offset && pagingSpec.Records.Count < pagingSpec.PageSize)
            {
                pagingSpec.Records.Add(movie);
            }

            pagingSpec.TotalRecords++;
        }

        return pagingSpec;
    }
}
