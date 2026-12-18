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

public interface IMovieVersionSetService
{
    List<MovieVersionSet> All();
    MovieVersionSet Get(int id);
    bool Exists(int id);
    bool UsesProfile(int profileId);
    MovieVersionSet Save(MovieVersionSet set);
    void Delete(int id, int revision);
    List<MovieVersionSetResult> Apply(int id, int revision, List<int> movieIds, bool preview);
}

public class MovieVersionSetService : IMovieVersionSetService
{
    private readonly IMainDatabase _database;
    private readonly IMovieRepository _movies;
    private readonly IQualityProfileRepository _profiles;
    private readonly IEventAggregator _events;

    public MovieVersionSetService(IMainDatabase database, IMovieRepository movies, IQualityProfileRepository profiles, IEventAggregator events)
    {
        _database = database;
        _movies = movies;
        _profiles = profiles;
        _events = events;
    }

    public List<MovieVersionSet> All()
    {
        using var connection = _database.OpenConnection();
        return MovieVersionSetStore.Read(connection);
    }

    public MovieVersionSet Get(int id)
    {
        using var connection = _database.OpenConnection();
        return MovieVersionSetStore.Read(connection, id).SingleOrDefault() ?? throw new ModelNotFoundException(typeof(MovieVersionSet), id);
    }

    public bool Exists(int id)
    {
        using var connection = _database.OpenConnection();
        return connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM "MovieVersionSets" WHERE "Id" = @id """, new { id }) != 0;
    }

    public bool UsesProfile(int profileId)
    {
        using var connection = _database.OpenConnection();
        return connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM "MovieVersionSetItems" WHERE "QualityProfileId" = @profileId """, new { profileId }) != 0;
    }

    public MovieVersionSet Save(MovieVersionSet set)
    {
        MovieVersionSetStore.Validate(set, _profiles);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        if (connection.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM "MovieVersionSets" WHERE LOWER("Name") = LOWER(@Name) AND "Id" <> @Id
            """,
            new { set.Name, set.Id },
            transaction) > 0)
        {
            throw new ArgumentException("Choose a distinct version set name.");
        }

        if (set.Id == 0)
        {
            set.Id = connection.ExecuteScalar<int>("""
                INSERT INTO "MovieVersionSets" ("Name") VALUES (@Name) RETURNING "Id"
                """,
                new { set.Name },
                transaction);
        }
        else
        {
            var updated = connection.Execute("""
                UPDATE "MovieVersionSets" SET "Name" = @Name, "Revision" = "Revision" + 1
                WHERE "Id" = @Id AND "Revision" = @Revision
                """,
                new { set.Name, set.Id, set.Revision },
                transaction);
            if (updated != 1)
            {
                throw new InvalidOperationException("The version set changed. Reload it before editing.");
            }

            DeleteItems(connection, transaction, set.Id);
        }

        connection.Execute("""
            INSERT INTO "MovieVersionSetItems"
                ("MovieVersionSetId", "Label", "Cut", "Presentation", "Remastered", "Resolution", "QualityProfileId", "Monitored", "IsDefault")
            VALUES (@Id, @Label, @Cut, @Presentation, @Remastered, @Resolution, @QualityProfileId, @Monitored, @IsDefault)
            """,
            set.Versions.Select(v => new { set.Id, v.Label, v.Cut, v.Presentation, v.Remastered, v.Resolution, v.QualityProfileId, v.Monitored, v.IsDefault }),
            transaction);
        transaction.Commit();
        return Get(set.Id);
    }

    public void Delete(int id, int revision)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        CheckRevision(connection, transaction, id, revision);
        var references = connection.ExecuteScalar<int>("""
            SELECT (SELECT COUNT(*) FROM "ImportLists" WHERE "MovieVersionSetId" = @id) +
                   (SELECT COUNT(*) FROM "Collections" WHERE "MovieVersionSetId" = @id)
            """,
            new { id },
            transaction);
        if (references != 0)
        {
            throw new InvalidOperationException("Remove this version set from import lists and collections before deleting it.");
        }

        DeleteItems(connection, transaction, id);
        if (connection.Execute("""DELETE FROM "MovieVersionSets" WHERE "Id" = @id AND "Revision" = @revision """, new { id, revision }, transaction) != 1)
        {
            throw new InvalidOperationException("The version set changed. Reload it before deleting.");
        }

        transaction.Commit();
    }

    public List<MovieVersionSetResult> Apply(int id, int revision, List<int> movieIds, bool preview)
    {
        if (movieIds == null || movieIds.Count == 0 || movieIds.Any(movieId => movieId <= 0))
        {
            throw new ArgumentException("Select one or more movies.");
        }

        var set = Get(id);
        if (set.Revision != revision)
        {
            throw new InvalidOperationException("The version set changed. Preview it again.");
        }

        MovieVersionSetStore.Validate(set, _profiles);
        var ids = movieIds.Distinct().ToList();
        Dictionary<int, Movie> movies;
        try
        {
            movies = ids.Chunk(500).SelectMany(chunk => _movies.Get(chunk)).ToDictionary(movie => movie.Id);
        }
        catch (ApplicationException ex)
        {
            // BasicRepository.Get throws when the database returned fewer IDs than requested.
            throw new ArgumentException("A selected movie no longer exists. Refresh the selection.", ex);
        }

        if (preview)
        {
            return ids.Select(movieId => Plan(movies[movieId], set)).ToList();
        }

        var results = new List<MovieVersionSetResult>();
        foreach (var movieId in ids)
        {
            // Recompute conflicts under the same lock used by imports and manual assignments.
            lock (MovieFileOperationLock.For(movieId))
            {
                var original = _movies.Get(movieId);
                var result = Plan(original, set);
                if (result.Added.Count > 0)
                {
                    using var connection = _database.OpenConnection();
                    using var transaction = connection.BeginTransaction();
                    CheckRevision(connection, transaction, id, revision);
                    foreach (var version in result.Added)
                    {
                        version.Id = MovieVersionStore.Insert(connection, transaction, version);
                    }

                    transaction.Commit();
                    _events.PublishEvent(new MovieEditedEvent(_movies.Get(movieId), original));
                }

                results.Add(result);
            }
        }

        return results;
    }

    private static MovieVersionSetResult Plan(Movie movie, MovieVersionSet set)
    {
        var result = new MovieVersionSetResult { MovieId = movie.Id };
        foreach (var item in set.Versions)
        {
            // Keep the movie's existing default, file ownership, monitoring and profile choices intact.
            var target = movie.Versions.Any(v => MovieVersionSetStore.Conflicts(v, item)) ? result.Skipped : result.Added;
            target.Add(MovieVersionSetStore.Copy(item, movie.Id));
        }

        return result;
    }

    private static void CheckRevision(IDbConnection connection, IDbTransaction transaction, int id, int revision)
    {
        var current = connection.ExecuteScalar<int?>("""SELECT "Revision" FROM "MovieVersionSets" WHERE "Id" = @id """, new { id }, transaction);
        if (!current.HasValue)
        {
            throw new ModelNotFoundException(typeof(MovieVersionSet), id);
        }

        if (current != revision)
        {
            throw new InvalidOperationException("The version set changed. Preview it again.");
        }
    }

    private static void DeleteItems(IDbConnection connection, IDbTransaction transaction, int id)
    {
        connection.Execute("""DELETE FROM "MovieVersionSetItems" WHERE "MovieVersionSetId" = @id """, new { id }, transaction);
    }
}
