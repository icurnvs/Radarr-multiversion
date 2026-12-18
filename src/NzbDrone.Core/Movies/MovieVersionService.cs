using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies.Events;
using NzbDrone.Core.Profiles.Qualities;

namespace NzbDrone.Core.Movies;

public interface IMovieVersionService
{
    List<MovieVersion> GetByMovie(int movieId);
    MovieVersion Get(int id);
    MovieVersion Add(MovieVersion version);
    void MarkSearched(int movieId, IEnumerable<int> versionIds, DateTime searched);
    MovieVersion Update(MovieVersion version);
    void Delete(int id, int revision);
    MovieVersion AssignFile(int versionId, int movieFileId, int revision, int? sourceVersionId);
    MovieVersion UnassignFile(int versionId, int movieFileId, int revision);
}

public class MovieVersionService : IMovieVersionService
{
    private readonly IMainDatabase _database;
    private readonly IMovieRepository _movies;
    private readonly IQualityProfileRepository _profiles;
    private readonly IEventAggregator _events;

    public MovieVersionService(IMainDatabase database, IMovieRepository movies, IQualityProfileRepository profiles, IEventAggregator events)
    {
        _database = database;
        _movies = movies;
        _profiles = profiles;
        _events = events;
    }

    public List<MovieVersion> GetByMovie(int movieId) => _movies.Get(movieId).Versions;

    public MovieVersion Get(int id) => GetByMovie(FindMovie(id)).SingleOrDefault(v => v.Id == id)
        ?? throw new ModelNotFoundException(typeof(MovieVersion), id);

    private int FindMovie(int id)
    {
        using var connection = _database.OpenConnection();
        return connection.QuerySingleOrDefault<int?>("""
            SELECT "MovieId" FROM "MovieVersions" WHERE "Id" = @id
            """,
            new { id }) ?? throw new ModelNotFoundException(typeof(MovieVersion), id);
    }

    public void MarkSearched(int movieId, IEnumerable<int> versionIds, DateTime searched)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        connection.Execute("""
            UPDATE "MovieVersions" SET "LastSearchTime" = @searched WHERE "MovieId" = @movieId AND "Id" = @id
            """,
            versionIds.Select(id => new { movieId, id, searched }),
            transaction);
        transaction.Commit();
    }

    public MovieVersion Add(MovieVersion version)
    {
        if (version.Id != 0)
        {
            throw new ArgumentException("A new version cannot have an ID.");
        }

        return Change(version.MovieId, (movie, connection, transaction) =>
        {
            Validate(version, movie);
            if (version.IsDefault)
            {
                DemoteDefault(connection, transaction, movie.Id);
            }

            return connection.ExecuteScalar<int>("""
                INSERT INTO "MovieVersions"
                    ("MovieId", "Label", "Cut", "Presentation", "Remastered", "Resolution", "QualityProfileId", "Monitored", "IsDefault")
                VALUES (@MovieId, @Label, @Cut, @Presentation, @Remastered, @Resolution, @QualityProfileId, @Monitored, @IsDefault)
                RETURNING "Id"
                """,
                version,
                transaction);
        });
    }

    public MovieVersion Update(MovieVersion version)
    {
        return Change(FindMovie(version.Id), (movie, connection, transaction) =>
        {
            var current = RequireVersion(movie, version.Id, version.Revision);
            if (current.IsDefault && !version.IsDefault)
            {
                throw new InvalidOperationException("Select another default version first.");
            }

            Validate(version, movie);
            if (version.IsDefault && !current.IsDefault)
            {
                DemoteDefault(connection, transaction, movie.Id);
            }

            version.NeedsReview = current.MovieFileId.HasValue && (current.NeedsReview || !SameCriteria(version, current));
            var count = connection.Execute("""
                UPDATE "MovieVersions"
                SET "Label" = @Label, "Cut" = @Cut, "Presentation" = @Presentation,
                    "Remastered" = @Remastered, "Resolution" = @Resolution, "QualityProfileId" = @QualityProfileId,
                    "Monitored" = @Monitored, "IsDefault" = @IsDefault, "NeedsReview" = @NeedsReview, "Revision" = "Revision" + 1
                WHERE "Id" = @Id AND "MovieId" = @MovieId AND "Revision" = @Revision
                """,
                version,
                transaction);
            RequireOne(count);
            return version.Id;
        });
    }

    public void Delete(int id, int revision)
    {
        Change(FindMovie(id), (movie, connection, transaction) =>
        {
            var version = RequireVersion(movie, id, revision);
            if (version.IsDefault)
            {
                throw new InvalidOperationException("Select another default version before removing this version.");
            }

            connection.Execute("""
                UPDATE "MovieFiles" SET "MovieVersionId" = NULL WHERE "MovieVersionId" = @id AND "MovieId" = @movieId
                """,
                new { id, movieId = movie.Id },
                transaction);
            RequireOne(connection.Execute("""
                DELETE FROM "MovieVersions" WHERE "Id" = @id AND "Revision" = @revision
                """,
                new { id, revision },
                transaction));
            return 0;
        });
    }

    public MovieVersion AssignFile(int versionId, int movieFileId, int revision, int? sourceVersionId)
    {
        return Change(FindMovie(versionId), (movie, connection, transaction) =>
        {
            var target = RequireVersion(movie, versionId, revision);
            if (target.MovieFileId.HasValue && target.MovieFileId != movieFileId)
            {
                throw new InvalidOperationException("The destination version already has a file.");
            }

            if (target.Resolution.HasValue)
            {
                var selected = connection.QuerySingleOrDefault<MovieFile>("""
                    SELECT "Quality" FROM "MovieFiles" WHERE "Id" = @movieFileId AND "MovieId" = @movieId
                    """,
                    new { movieFileId, movieId = movie.Id },
                    transaction);
                if (selected?.Quality?.Quality?.Resolution != target.Resolution.Value)
                {
                    throw new InvalidOperationException("The file's quality must match the version resolution. Check the file and its quality before assigning it.");
                }
            }

            if (sourceVersionId.HasValue && sourceVersionId != versionId)
            {
                MovieVersionStore.IncrementRevision(connection, transaction, sourceVersionId.Value, movie.Id);
            }

            MovieVersionStore.IncrementRevision(connection, transaction, versionId, movie.Id, revision);
            RequireOne(connection.Execute("""
                UPDATE "MovieFiles" SET "MovieVersionId" = @versionId
                WHERE "Id" = @movieFileId AND "MovieId" = @movieId AND COALESCE("MovieVersionId", 0) = @source
                """,
                new { movieFileId, versionId, movieId = movie.Id, source = sourceVersionId ?? 0 },
                transaction));
            return versionId;
        });
    }

    public MovieVersion UnassignFile(int versionId, int movieFileId, int revision)
    {
        return Change(FindMovie(versionId), (movie, connection, transaction) =>
        {
            RequireVersion(movie, versionId, revision);
            MovieVersionStore.IncrementRevision(connection, transaction, versionId, movie.Id, revision);
            RequireOne(connection.Execute("""
                UPDATE "MovieFiles" SET "MovieVersionId" = NULL
                WHERE "Id" = @movieFileId AND "MovieId" = @movieId AND "MovieVersionId" = @versionId
                """,
                new { movieFileId, versionId, movieId = movie.Id },
                transaction));
            return versionId;
        });
    }

    private MovieVersion Change(int movieId, Func<Movie, IDbConnection, IDbTransaction, int> mutate)
    {
        lock (MovieFileOperationLock.For(movieId))
        {
            var original = _movies.Get(movieId);
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var id = mutate(original, connection, transaction);
            MovieVersionStore.RefreshProjection(connection, transaction, movieId);
            transaction.Commit();
            var movie = _movies.Get(movieId);
            _events.PublishEvent(new MovieEditedEvent(movie, original));
            return id == 0 ? null : movie.Versions.Single(v => v.Id == id);
        }
    }

    private void Validate(MovieVersion version, Movie movie)
    {
        if (version.MovieId != movie.Id)
        {
            throw new ArgumentException("A version cannot change its movie.");
        }

        version.Label = Trim(version.Label);
        version.Cut = Trim(version.Cut);
        version.Presentation = Trim(version.Presentation);
        if (version.Label == null)
        {
            throw new ArgumentException("A version label is required.");
        }

        if (movie.Versions.Any(v => v.Id != version.Id && SameCriteria(v, version)))
        {
            throw new InvalidOperationException("This movie already has a version with these criteria.");
        }

        if (movie.Versions.Any(v => v.Id != version.Id && string.Equals(v.Label, version.Label, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Choose a distinct version label.");
        }

        var profile = _profiles.Find(version.QualityProfileId) ?? throw new ArgumentException("Select an existing quality profile.");
        if (version.Resolution is int resolution)
        {
            if (resolution is not (480 or 576 or 720 or 1080 or 2160 or 4320))
            {
                throw new ArgumentException("Unsupported resolution.");
            }

            var allowed = profile.Items.Where(item => item.Allowed).SelectMany(item => item.GetQualities())
                .Where(quality => quality.Resolution == resolution).ToList();
            if (allowed.Count == 0 || (profile.UpgradeAllowed && !allowed.Any(q => profile.GetIndex(q).Index >= profile.GetIndex(profile.Cutoff).Index)))
            {
                throw new ArgumentException("Select a profile that allows this resolution and has a reachable cutoff.");
            }
        }
    }

    private static string Trim(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool SameCriteria(MovieVersion a, MovieVersion b)
    {
        return MovieVersionMatcher.NormalizeCut(a.Cut) == MovieVersionMatcher.NormalizeCut(b.Cut) &&
               MovieVersionMatcher.Normalize(a.Presentation) == MovieVersionMatcher.Normalize(b.Presentation) &&
               a.Remastered == b.Remastered && a.Resolution == b.Resolution;
    }

    private static MovieVersion RequireVersion(Movie movie, int id, int revision)
    {
        var version = movie.Versions.SingleOrDefault(v => v.Id == id) ?? throw new ModelNotFoundException(typeof(MovieVersion), id);
        if (version.Revision != revision)
        {
            throw new InvalidOperationException("This version has changed. Refresh and try again.");
        }

        return version;
    }

    private static void DemoteDefault(IDbConnection connection, IDbTransaction transaction, int movieId)
    {
        RequireOne(connection.Execute("""
            UPDATE "MovieVersions" SET "IsDefault" = FALSE, "Revision" = "Revision" + 1
            WHERE "MovieId" = @movieId AND "IsDefault"
            """,
            new { movieId },
            transaction));
    }

    private static void RequireOne(int rowCount)
    {
        if (rowCount != 1)
        {
            throw new InvalidOperationException("The movie, version or file assignment has changed. Refresh and try again.");
        }
    }
}
