using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using FluentValidation;
using FluentValidation.Results;
using NzbDrone.Core.Profiles.Qualities;

namespace NzbDrone.Core.Movies;

internal static class MovieVersionSetStore
{
    // Read the set and its ordered rows together so the revision always describes these rows.
    public static List<MovieVersionSet> Read(IDbConnection connection, int? id = null, IDbTransaction transaction = null)
    {
        var sets = new Dictionary<int, MovieVersionSet>();
        var filter = id.HasValue ? """ WHERE s."Id" = @id """ : string.Empty;
        connection.Query<MovieVersionSet, MovieVersion, MovieVersionSet>("""
            SELECT s."Id", s."Name", s."Revision",
                   v."Label", v."Cut", v."Presentation", v."Remastered", v."Resolution",
                   v."QualityProfileId", v."Monitored", v."IsDefault"
            FROM "MovieVersionSets" s JOIN "MovieVersionSetItems" v ON s."Id" = v."MovieVersionSetId"
            """ + filter + """ ORDER BY s."Name", v."Id" """,
            (set, item) =>
            {
                sets.TryAdd(set.Id, set);
                sets[set.Id].Versions.Add(item);
                return set;
            },
            new { id },
            transaction,
            splitOn: "Label");
        return sets.Values.ToList();
    }

    public static void Validate(MovieVersionSet set, IQualityProfileRepository profiles)
    {
        set.Name = set.Name?.Trim();
        if (string.IsNullOrEmpty(set.Name))
        {
            throw new ArgumentException("A version set name is required.");
        }

        if (set.Versions == null || set.Versions.Any(v => v == null) || set.Versions.Count(v => v.IsDefault) != 1)
        {
            throw new ArgumentException("Select exactly one default version.");
        }

        var selected = new List<MovieVersion>();
        foreach (var version in set.Versions)
        {
            version.QualityProfile = profiles.Find(version.QualityProfileId);
            MovieVersionService.NormalizeAndValidate(version, version.QualityProfile);
            if (selected.Any(v => Conflicts(v, version)))
            {
                throw new ArgumentException("Each version in a set needs distinct criteria and a distinct label.");
            }

            selected.Add(version);
        }
    }

    public static bool Conflicts(MovieVersion a, MovieVersion b)
    {
        return MovieVersionService.SameCriteria(a, b) || string.Equals(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
    }

    public static MovieVersion Copy(MovieVersion version, int movieId, bool isDefault = false)
    {
        return new MovieVersion
        {
            MovieId = movieId,
            Label = version.Label,
            Cut = version.Cut,
            Presentation = version.Presentation,
            Remastered = version.Remastered,
            Resolution = version.Resolution,
            QualityProfileId = version.QualityProfileId,
            QualityProfile = version.QualityProfile,
            Monitored = version.Monitored,
            IsDefault = isDefault,
            Revision = 1
        };
    }

    public static void PrepareAdd(IDbConnection connection,
                                  IDbTransaction transaction,
                                  Movie movie,
                                  IQualityProfileRepository profiles,
                                  Dictionary<int, MovieVersionSet> cache)
    {
        if (movie.AddOptions?.MovieVersionSetId is not int id)
        {
            return;
        }

        try
        {
            if (!cache.TryGetValue(id, out var set))
            {
                set = Read(connection, id, transaction).SingleOrDefault() ?? throw new ArgumentException("Select an existing movie version set.");
                Validate(set, profiles);
                cache.Add(id, set);
            }

            if (movie.AddOptions.MovieVersionSetRevision.HasValue && movie.AddOptions.MovieVersionSetRevision != set.Revision)
            {
                throw new ArgumentException("The version set changed. Preview it again before adding movies.");
            }

            var primary = set.Versions.Single(v => v.IsDefault);
            movie.QualityProfileId = primary.QualityProfileId;
            movie.QualityProfile = primary.QualityProfile;
            movie.Versions = set.Versions.Select(v => Copy(v, 0, v.IsDefault)).ToList();
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException(new[] { new ValidationFailure("AddOptions.MovieVersionSetId", ex.Message) });
        }
    }
}
