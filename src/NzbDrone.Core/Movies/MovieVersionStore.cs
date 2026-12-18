using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Profiles.Qualities;

namespace NzbDrone.Core.Movies;

internal static class MovieVersionStore
{
    // The projection is for old API clients only. Never use this fallback to decide which file to replace.
    public static void RefreshProjection(IDbConnection connection, IDbTransaction transaction, int? movieId = null)
    {
        var filter = movieId.HasValue ? """ WHERE "Id" = @movieId """ : string.Empty;
        connection.Execute("""
            UPDATE "Movies" SET "MovieFileId" = COALESCE((
                SELECT f."Id" FROM "MovieFiles" f
                LEFT JOIN "MovieVersions" v ON v."Id" = f."MovieVersionId" AND v."MovieId" = f."MovieId"
                WHERE f."MovieId" = "Movies"."Id"
                ORDER BY CASE WHEN v."IsDefault" THEN 0 WHEN v."Id" IS NOT NULL THEN 1 ELSE 2 END, v."Id", f."Id"
                LIMIT 1
            ), 0),
            "QualityProfileId" = COALESCE((
                SELECT "QualityProfileId" FROM "MovieVersions"
                WHERE "MovieId" = "Movies"."Id" AND "IsDefault"
            ), "QualityProfileId")
            """ + filter,
            new { movieId },
            transaction);
    }

    public static void CreateDefault(IDbConnection connection, IDbTransaction transaction, Movie movie)
    {
        if (movie.AddOptions?.MovieVersionSetId == null)
        {
            movie.Versions = new List<MovieVersion>
            {
                new()
                {
                    Label = "Default",
                    IsDefault = true,
                    QualityProfileId = movie.QualityProfileId,
                    QualityProfile = movie.QualityProfile,
                    LastSearchTime = movie.LastSearchTime,
                    Revision = 1
                }
            };
        }

        foreach (var version in movie.Versions)
        {
            version.MovieId = movie.Id;
            version.Id = Insert(connection, transaction, version);
        }
    }

    public static int Insert(IDbConnection connection, IDbTransaction transaction, MovieVersion version)
    {
        return connection.ExecuteScalar<int>("""
            INSERT INTO "MovieVersions"
                ("MovieId", "Label", "Cut", "Presentation", "Remastered", "Resolution", "QualityProfileId", "Monitored", "IsDefault", "LastSearchTime")
            VALUES (@MovieId, @Label, @Cut, @Presentation, @Remastered, @Resolution, @QualityProfileId, @Monitored, @IsDefault, @LastSearchTime)
            RETURNING "Id"
            """,
            version,
            transaction);
    }

    public static List<Movie> Hydrate(IDatabase database, IEnumerable<Movie> movies, IQualityProfileRepository profiles, Dictionary<int, QualityProfile> knownProfiles = null)
    {
        var result = movies.ToList();
        if (result.Count == 0)
        {
            return result;
        }

        var byId = result.ToDictionary(m => m.Id);
        var profileMap = knownProfiles ?? result.Where(m => m.QualityProfile != null)
            .GroupBy(m => m.QualityProfileId).ToDictionary(g => g.Key, g => g.First().QualityProfile);
        using var connection = database.OpenConnection();

        // Join to versions separately so file count never multiplies title or translation rows.
        foreach (var batch in byId.Keys.Chunk(500))
        {
            var predicate = database.DatabaseType == DatabaseType.SQLite ? "IN @batch" : "= ANY(@batch)";
            var versions = connection.Query<MovieVersion>($"""
                SELECT v.*, f."Id" AS "MovieFileId", f."RelativePath"
                FROM "MovieVersions" v LEFT JOIN "MovieFiles" f
                  ON f."MovieVersionId" = v."Id" AND f."MovieId" = v."MovieId"
                WHERE v."MovieId" {predicate} ORDER BY v."Id"
                """,
                new { batch }).ToList();

            var missing = versions.Select(v => v.QualityProfileId).Distinct().Where(id => !profileMap.ContainsKey(id)).ToList();
            if (missing.Count != 0)
            {
                foreach (var profile in profiles.Get(missing))
                {
                    profileMap[profile.Id] = profile;
                }
            }

            // Most movies already include the default file. Load just the additional files in
            // batches, without multiplying the movie rows by the number of titles or versions.
            var files = batch.Select(id => byId[id].MovieFile).Where(file => file != null).ToDictionary(file => file.Id);
            var extra = versions.Where(v => v.MovieFileId.HasValue && !files.ContainsKey(v.MovieFileId.Value))
                .Select(v => v.MovieFileId.Value);
            foreach (var ids in extra.Chunk(500))
            {
                var filter = database.DatabaseType == DatabaseType.SQLite ? "IN @ids" : "= ANY(@ids)";
                foreach (var file in connection.Query<MovieFile>($"""SELECT * FROM "MovieFiles" WHERE "Id" {filter}""", new { ids }))
                {
                    files[file.Id] = file;
                }
            }

            foreach (var version in versions)
            {
                version.QualityProfile = profileMap.GetValueOrDefault(version.QualityProfileId);
                if (version.MovieFileId is int fileId && files.TryGetValue(fileId, out var file) &&
                    file.MovieVersionId == version.Id && file.MovieId == version.MovieId)
                {
                    version.AssignedFile = file;
                }

                byId[version.MovieId].Versions.Add(version);
            }

            foreach (var id in connection.Query<int>($"""
                SELECT DISTINCT "MovieId" FROM "MovieFiles" WHERE "MovieVersionId" IS NULL AND "MovieId" {predicate}
                """,
                new { batch }))
            {
                byId[id].HasUnassignedFiles = true;
            }
        }

        return result;
    }

    public static void IncrementRevision(IDbConnection connection, IDbTransaction transaction, int id, int movieId, int? revision = null)
    {
        var matches = connection.Execute("""
            UPDATE "MovieVersions" SET "Revision" = "Revision" + 1, "NeedsReview" = FALSE
            WHERE "Id" = @id AND "MovieId" = @movieId AND "Revision" = COALESCE(@revision, "Revision")
            """,
            new { id, movieId, revision },
            transaction);
        if (matches != 1)
        {
            throw new InvalidOperationException("A movie version changed while this operation was pending. Refresh and try again.");
        }
    }
}
