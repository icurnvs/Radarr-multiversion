using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.History;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;

namespace NzbDrone.Core.MediaFiles
{
    public interface IMediaFileRepository : IBasicRepository<MovieFile>
    {
        MovieFile Replace(MovieFile movieFile, int expectedMovieFileId, int expectedRevision, MovieHistory history = null);
        List<MovieFile> GetFilesByMovie(int movieId);
        List<MovieFile> GetFilesByMovies(IEnumerable<int> movieIds);
        List<MovieFile> GetFilesWithoutMediaInfo();
        void DeleteForMovies(List<int> movieIds);

        List<MovieFile> GetFilesWithRelativePath(int movieId, string relativePath);
    }

    public class MediaFileRepository : BasicRepository<MovieFile>, IMediaFileRepository
    {
        private readonly IHistoryRepository _history;

        public MediaFileRepository(IMainDatabase database, IEventAggregator eventAggregator, IHistoryRepository history)
            : base(database, eventAggregator)
        {
            _history = history;
        }

        public override MovieFile Insert(MovieFile movieFile)
        {
            lock (MovieFileOperationLock.For(movieFile.MovieId))
            {
                InsertMany(new[] { movieFile });
                return movieFile;
            }
        }

        public override void InsertMany(IList<MovieFile> files)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (var file in files)
            {
                WriteFile(connection, transaction, file, 0, null);
            }

            transaction.Commit();
        }

        public MovieFile Replace(MovieFile movieFile, int expectedMovieFileId, int expectedRevision, MovieHistory history = null)
        {
            if (movieFile.MovieVersionId == null || expectedMovieFileId < 0 || expectedRevision < 1)
            {
                throw new ArgumentException("Specify a version, its revision and the expected current file.");
            }

            lock (MovieFileOperationLock.For(movieFile.MovieId))
            {
                using var connection = _database.OpenConnection();
                using var transaction = connection.BeginTransaction();
                WriteFile(connection, transaction, movieFile, expectedMovieFileId, expectedRevision);
                if (history != null)
                {
                    history.Data["FileId"] = movieFile.Id.ToString();
                    _history.InsertInTransaction(connection, transaction, history);
                }

                transaction.Commit();
                return movieFile;
            }
        }

        private void WriteFile(IDbConnection connection, IDbTransaction transaction, MovieFile file, int expectedFileId, int? revision)
        {
            if (file.Id != 0)
            {
                throw new InvalidOperationException("Cannot insert an existing file.");
            }

            if (file.MovieVersionId is int versionId)
            {
                MovieVersionStore.IncrementRevision(connection, transaction, versionId, file.MovieId, revision);
                var current = connection.ExecuteScalar<int>("""
                    SELECT COALESCE(MAX("Id"), 0) FROM "MovieFiles" WHERE "MovieId" = @MovieId AND "MovieVersionId" = @versionId
                    """,
                    new { file.MovieId, versionId },
                    transaction);
                if (current != expectedFileId)
                {
                    throw new InvalidOperationException("The current file for this version has changed.");
                }
            }

            // Allocate a distinct ID before retiring the old file, even for a same-path replacement.
            Insert(connection, transaction, file);
            var parameters = new { file.MovieId, file.MovieVersionId, file.Id, expectedFileId };
            if (expectedFileId > 0)
            {
                foreach (var table in new[] { "SubtitleFiles", "MetadataFiles", "ExtraFiles" })
                {
                    connection.Execute($"""
                        UPDATE "{table}" SET "MovieFileId" = @Id WHERE "MovieFileId" = @expectedFileId AND "MovieId" = @MovieId
                        """,
                        parameters,
                        transaction);
                }

                var removed = connection.Execute("""
                    DELETE FROM "MovieFiles" WHERE "Id" = @expectedFileId AND "MovieId" = @MovieId AND "MovieVersionId" = @MovieVersionId
                    """,
                    parameters,
                    transaction);
                if (removed != 1)
                {
                    throw new InvalidOperationException("The previous version file is no longer assigned.");
                }
            }

            if (file.MovieVersionId.HasValue)
            {
                connection.Execute("""
                    UPDATE "MovieFiles" SET "MovieVersionId" = @MovieVersionId WHERE "Id" = @Id AND "MovieId" = @MovieId
                    """,
                    parameters,
                    transaction);
            }

            MovieVersionStore.RefreshProjection(connection, transaction, file.MovieId);
        }

        public override void Delete(int id)
        {
            var file = Get(id);
            lock (MovieFileOperationLock.For(file.MovieId))
            {
                using var connection = _database.OpenConnection();
                using var transaction = connection.BeginTransaction();
                if (file.MovieVersionId.HasValue)
                {
                    MovieVersionStore.IncrementRevision(connection, transaction, file.MovieVersionId.Value, file.MovieId);
                }

                var removed = connection.Execute("""
                    DELETE FROM "MovieFiles" WHERE "Id" = @Id AND "MovieId" = @MovieId
                        AND COALESCE("MovieVersionId", 0) = COALESCE(@MovieVersionId, 0)
                    """,
                    new { file.Id, file.MovieId, file.MovieVersionId },
                    transaction);
                if (removed != 1)
                {
                    throw new InvalidOperationException("The file assignment has changed.");
                }

                MovieVersionStore.RefreshProjection(connection, transaction, file.MovieId);
                transaction.Commit();
            }
        }

        public override void DeleteMany(IEnumerable<int> ids)
        {
            foreach (var id in ids.Distinct())
            {
                Delete(id);
            }
        }

        public List<MovieFile> GetFilesByMovie(int movieId)
        {
            return Query(x => x.MovieId == movieId);
        }

        public List<MovieFile> GetFilesByMovies(IEnumerable<int> movieIds)
        {
            return Query(x => movieIds.Contains(x.MovieId));
        }

        public List<MovieFile> GetFilesWithoutMediaInfo()
        {
            return Query(x => x.MediaInfo == null);
        }

        public void DeleteForMovies(List<int> movieIds)
        {
            Delete(x => movieIds.Contains(x.MovieId));
        }

        public List<MovieFile> GetFilesWithRelativePath(int movieId, string relativePath)
        {
            return Query(c => c.MovieId == movieId && c.RelativePath == relativePath);
        }
    }
}
