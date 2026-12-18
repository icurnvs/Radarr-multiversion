using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies.AlternativeTitles;
using NzbDrone.Core.Movies.Translations;
using NzbDrone.Core.Profiles.Qualities;

namespace NzbDrone.Core.Movies
{
    public interface IMovieRepository : IBasicRepository<Movie>
    {
        bool MoviePathExists(string path);
        List<Movie> FindByTitles(List<string> titles);
        Movie FindByImdbId(string imdbid);
        Movie FindByTmdbId(int tmdbid);
        List<Movie> FindByTmdbId(List<int> tmdbids);
        List<Movie> MoviesBetweenDates(DateTime start, DateTime end, bool includeUnmonitored);
        PagingSpec<Movie> MoviesWithoutFiles(PagingSpec<Movie> pagingSpec);
        List<Movie> GetMoviesByFileId(int fileId);
        void UpdateLastSearchTime(Movie movie);
        List<Movie> GetMoviesByCollectionTmdbId(int collectionId);
        IEnumerable<Movie> CutoffCandidates(PagingSpec<Movie> pagingSpec);
        Movie FindByPath(string path);
        Dictionary<int, string> AllMoviePaths();
        List<int> AllMovieTmdbIds();
        Dictionary<int, List<int>> AllMovieTags();
        List<int> GetRecommendations();
        bool ExistsByMetadataId(int metadataId);
        HashSet<int> AllMovieWithCollectionsTmdbIds();
    }

    public class MovieRepository : BasicRepository<Movie>, IMovieRepository
    {
        private readonly IQualityProfileRepository _profileRepository;
        private readonly IAlternativeTitleRepository _alternativeTitleRepository;

        public MovieRepository(IMainDatabase database,
                               IQualityProfileRepository profileRepository,
                               IAlternativeTitleRepository alternativeTitleRepository,
                               IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
            _profileRepository = profileRepository;
            _alternativeTitleRepository = alternativeTitleRepository;
        }

        public override Movie Insert(Movie movie)
        {
            InsertMany(new[] { movie });
            return movie;
        }

        public override void InsertMany(IList<Movie> movies)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var versionSets = new Dictionary<int, MovieVersionSet>();
            foreach (var movie in movies)
            {
                if (movie.Id != 0)
                {
                    throw new InvalidOperationException("Cannot insert an existing movie.");
                }

                MovieVersionSetStore.PrepareAdd(connection, transaction, movie, _profileRepository, versionSets);
                movie.MovieFileId = 0;
                Insert(connection, transaction, movie);
                MovieVersionStore.CreateDefault(connection, transaction, movie);
            }

            transaction.Commit();
        }

        public override Movie Update(Movie movie)
        {
            var profileChanged = movie.Versions.Any(v => v.IsDefault && v.QualityProfileId != movie.QualityProfileId);
            UpdateMany(new[] { movie });
            return profileChanged ? Get(movie.Id) : movie;
        }

        public void UpdateLastSearchTime(Movie movie)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            connection.Execute("""
                UPDATE "Movies" SET "LastSearchTime" = @LastSearchTime WHERE "Id" = @Id;
                UPDATE "MovieVersions" SET "LastSearchTime" = @LastSearchTime
                WHERE "MovieId" = @Id AND "IsDefault" AND NOT EXISTS (
                    SELECT 1 FROM "MovieVersions" v WHERE v."MovieId" = @Id AND NOT v."IsDefault"
                )
                """,
                new { movie.Id, movie.LastSearchTime },
                transaction);
            transaction.Commit();
        }

        public override void UpdateMany(IList<Movie> movies)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (var movie in movies)
            {
                if (movie.Id == 0)
                {
                    throw new InvalidOperationException("Cannot update an unsaved movie.");
                }

                Update(connection, transaction, movie);

                // Legacy edits change only the default version. A stale movie cannot reassign a file.
                var originalDefault = movie.Versions.SingleOrDefault(v => v.IsDefault);
                if (originalDefault?.QualityProfileId != movie.QualityProfileId)
                {
                    var updated = connection.Execute("""
                        UPDATE "MovieVersions" SET "QualityProfileId" = @QualityProfileId, "Revision" = "Revision" + 1
                        WHERE "MovieId" = @Id AND "IsDefault" AND "Id" = COALESCE(@defaultId, "Id")
                        """,
                        new { movie.Id, movie.QualityProfileId, defaultId = originalDefault?.Id },
                        transaction);
                    if (originalDefault != null && updated != 1)
                    {
                        throw new InvalidOperationException("The default version changed. Refresh and try again.");
                    }
                }

                MovieVersionStore.RefreshProjection(connection, transaction, movie.Id);
            }

            transaction.Commit();
        }

        public override void Delete(int id) => DeleteMany(new[] { id });

        public override void DeleteMany(IEnumerable<int> ids)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            foreach (var id in ids.Distinct())
            {
                connection.Execute("""
                    UPDATE "MovieFiles" SET "MovieVersionId" = NULL WHERE "MovieId" = @id;
                    DELETE FROM "MovieVersions" WHERE "MovieId" = @id;
                    DELETE FROM "Movies" WHERE "Id" = @id;
                    """,
                    new { id },
                    transaction);
            }

            transaction.Commit();
        }

        protected override IEnumerable<Movie> PagedQuery(SqlBuilder builder)
        {
            var movies = _database.QueryJoined<Movie, MovieMetadata>(builder, (movie, movieMetadata) =>
            {
                movie.MovieMetadata = movieMetadata;
                return movie;
            });

            return MovieVersionStore.Hydrate(_database, movies, _profileRepository);
        }

        protected override SqlBuilder Builder() => new SqlBuilder(_database.DatabaseType)
            .Join<Movie, QualityProfile>((m, p) => m.QualityProfileId == p.Id)
            .Join<Movie, MovieMetadata>((m, p) => m.MovieMetadataId == p.Id)
            .LeftJoin<Movie, MovieFile>((m, f) => m.MovieFileId == f.Id)
            .LeftJoin<MovieMetadata, AlternativeTitle>((mm, t) => mm.Id == t.MovieMetadataId);

        private Movie Map(Dictionary<int, Movie> dict, Movie movie, MovieMetadata metadata, QualityProfile qualityProfile, MovieFile movieFile, AlternativeTitle altTitle = null, MovieTranslation translation = null)
        {
            if (!dict.TryGetValue(movie.Id, out var movieEntry))
            {
                movieEntry = movie;
                movieEntry.MovieMetadata = metadata;
                movieEntry.QualityProfile = qualityProfile;
                movieEntry.MovieFile = movieFile;
                dict.Add(movieEntry.Id, movieEntry);
            }

            if (altTitle != null)
            {
                movieEntry.MovieMetadata.Value.AlternativeTitles.Add(altTitle);
            }

            if (translation != null)
            {
                movieEntry.MovieMetadata.Value.Translations.Add(translation);
            }

            return movieEntry;
        }

        protected override List<Movie> Query(SqlBuilder builder)
        {
            var movieDictionary = new Dictionary<int, Movie>();

            _ = _database.QueryJoined<Movie, MovieMetadata, QualityProfile, MovieFile, AlternativeTitle>(
                builder,
                (movie, metadata, qualityProfile, file, altTitle) => Map(movieDictionary, movie, metadata, qualityProfile, file, altTitle));

            return MovieVersionStore.Hydrate(_database, movieDictionary.Values, _profileRepository);
        }

        public override IEnumerable<Movie> All()
        {
            // the skips the join on profile and alternative title and populates manually
            // to avoid repeatedly deserializing the same profile / movie
            var builder = new SqlBuilder(_database.DatabaseType)
                .LeftJoin<Movie, MovieMetadata>((m, f) => m.MovieMetadataId == f.Id)
                .LeftJoin<Movie, MovieFile>((m, f) => m.MovieFileId == f.Id);

            var qualityProfiles = _profileRepository.All().ToDictionary(x => x.Id);
            var alternativeTitles = _alternativeTitleRepository.All()
                .GroupBy(x => x.MovieMetadataId)
                .ToDictionary(x => x.Key, y => y.ToList());

            var movies = _database.QueryJoined<Movie, MovieMetadata, MovieFile>(
                builder,
                (movie, metadata, file) =>
                {
                    movie.MovieMetadata = metadata;
                    movie.MovieFile = file;
                    movie.QualityProfile = qualityProfiles[movie.QualityProfileId];

                    if (alternativeTitles.TryGetValue(movie.MovieMetadataId, out var altTitles))
                    {
                        movie.MovieMetadata.Value.AlternativeTitles = altTitles;
                    }

                    return movie;
                });

            return MovieVersionStore.Hydrate(_database, movies, _profileRepository, qualityProfiles);
        }

        public bool MoviePathExists(string path)
        {
            return Query(x => x.Path == path).Any();
        }

        public List<Movie> FindByTitles(List<string> titles)
        {
            var distinct = titles.Distinct().ToList();

            var results = new List<Movie>();

            results.AddRange(FindByMovieTitles(distinct));
            results.AddRange(FindByAltTitles(distinct));
            results.AddRange(FindByTransTitles(distinct));

            return MovieVersionStore.Hydrate(_database, results.DistinctBy(x => x.Id), _profileRepository);
        }

        // This is a bit of a hack, but if you try to combine / rationalise these then
        // SQLite makes a mess of the query plan and ends up doing a table scan
        private List<Movie> FindByMovieTitles(List<string> titles)
        {
            var movieDictionary = new Dictionary<int, Movie>();

            var builder = new SqlBuilder(_database.DatabaseType)
                .Join<Movie, QualityProfile>((m, p) => m.QualityProfileId == p.Id)
                .Join<Movie, MovieMetadata>((m, p) => m.MovieMetadataId == p.Id)
                .LeftJoin<Movie, MovieFile>((m, f) => m.MovieFileId == f.Id)
                .Where<MovieMetadata>(x => titles.Contains(x.CleanTitle) || titles.Contains(x.CleanOriginalTitle));

            _ = _database.QueryJoined<Movie, MovieMetadata, QualityProfile, MovieFile>(
                builder,
                (movie, metadata, qualityProfile, file) => Map(movieDictionary, movie, metadata, qualityProfile, file));

            return movieDictionary.Values.ToList();
        }

        private List<Movie> FindByAltTitles(List<string> titles)
        {
            var movieDictionary = new Dictionary<int, Movie>();

            var builder = new SqlBuilder(_database.DatabaseType)
                .Join<AlternativeTitle, MovieMetadata>((t, mm) => t.MovieMetadataId == mm.Id)
                .Join<MovieMetadata, Movie>((mm, m) => mm.Id == m.MovieMetadataId)
                .Join<Movie, QualityProfile>((m, p) => m.QualityProfileId == p.Id)
                .LeftJoin<Movie, MovieFile>((m, f) => m.MovieFileId == f.Id)
                .Where<AlternativeTitle>(x => titles.Contains(x.CleanTitle));

            _ = _database.QueryJoined<AlternativeTitle, QualityProfile, Movie, MovieMetadata, MovieFile>(
                builder,
                (altTitle, qualityProfile, movie, metadata, file) =>
                {
                    _ = Map(movieDictionary, movie, metadata, qualityProfile, file, altTitle);
                    return null;
                });

            return movieDictionary.Values.ToList();
        }

        private List<Movie> FindByTransTitles(List<string> titles)
        {
            var movieDictionary = new Dictionary<int, Movie>();

            var builder = new SqlBuilder(_database.DatabaseType)
                .Join<MovieTranslation, MovieMetadata>((t, mm) => t.MovieMetadataId == mm.Id)
                .Join<MovieMetadata, Movie>((mm, m) => mm.Id == m.MovieMetadataId)
                .Join<Movie, QualityProfile>((m, p) => m.QualityProfileId == p.Id)
                .LeftJoin<Movie, MovieFile>((m, f) => m.MovieFileId == f.Id)
                .Where<MovieTranslation>(x => titles.Contains(x.CleanTitle));

            _ = _database.QueryJoined<MovieTranslation, QualityProfile, Movie, MovieMetadata, MovieFile>(
                builder,
                (trans, qualityProfile, movie, metadata, file) =>
                {
                    _ = Map(movieDictionary, movie, metadata, qualityProfile, file, null, trans);
                    return null;
                });

            return movieDictionary.Values.ToList();
        }

        public Movie FindByImdbId(string imdbid)
        {
            var imdbIdWithPrefix = Parser.Parser.NormalizeImdbId(imdbid);
            return imdbIdWithPrefix == null ? null : Query(x => x.MovieMetadata.Value.ImdbId == imdbIdWithPrefix).FirstOrDefault();
        }

        public Movie FindByTmdbId(int tmdbid)
        {
            return Query(x => x.MovieMetadata.Value.TmdbId == tmdbid).FirstOrDefault();
        }

        public List<Movie> FindByTmdbId(List<int> tmdbids)
        {
            return Query(x => tmdbids.Contains(x.TmdbId));
        }

        public List<Movie> GetMoviesByFileId(int fileId)
        {
            return Query(Builder().Where("""
                "Movies"."Id" IN (SELECT "MovieId" FROM "MovieFiles" WHERE "Id" = @fileId)
                """,
                new { fileId }));
        }

        public List<Movie> GetMoviesByCollectionTmdbId(int collectionId)
        {
            return Query(x => x.MovieMetadata.Value.CollectionTmdbId == collectionId);
        }

        public List<Movie> MoviesBetweenDates(DateTime start, DateTime end, bool includeUnmonitored)
        {
            var builder = Builder()
                .Where<Movie>(m =>
                              (m.MovieMetadata.Value.InCinemas >= start && m.MovieMetadata.Value.InCinemas <= end) ||
                              (m.MovieMetadata.Value.PhysicalRelease >= start && m.MovieMetadata.Value.PhysicalRelease <= end) ||
                              (m.MovieMetadata.Value.DigitalRelease >= start && m.MovieMetadata.Value.DigitalRelease <= end));

            if (!includeUnmonitored)
            {
                builder.Where<Movie>(x => x.Monitored == true);
            }

            return Query(builder);
        }

        public PagingSpec<Movie> MoviesWithoutFiles(PagingSpec<Movie> pagingSpec)
        {
            var ids = WantedIds(pagingSpec, true);
            pagingSpec.TotalRecords = ids.Count;
            var offset = (long)Math.Max(0, pagingSpec.Page - 1) * pagingSpec.PageSize;
            pagingSpec.Records = LoadOrdered(ids.Skip((int)Math.Min(offset, ids.Count)).Take(pagingSpec.PageSize)).ToList();
            return pagingSpec;
        }

        public IEnumerable<Movie> CutoffCandidates(PagingSpec<Movie> pagingSpec)
        {
            return LoadOrdered(WantedIds(pagingSpec, false));
        }

        private List<int> WantedIds(PagingSpec<Movie> pagingSpec, bool missing)
        {
            // A correlated existence test keeps each movie on one page, even if several
            // versions qualify. Pausing the parent does not rewrite its child switches.
            var builder = new SqlBuilder(_database.DatabaseType);
            AddFilters(builder, pagingSpec);
            if (missing)
            {
                builder.Where<Movie>(movie => movie.MovieMetadata.Value.Year > 0);
            }

            var fileFilter = missing ? "IS NULL" : "IS NOT NULL";
            var profileFilter = missing ? string.Empty : """AND p."UpgradeAllowed" """;
            builder.Where($"""
                EXISTS (
                    SELECT 1 FROM "MovieVersions" v
                    JOIN "QualityProfiles" p ON p."Id" = v."QualityProfileId"
                    LEFT JOIN "MovieFiles" f ON f."MovieVersionId" = v."Id" AND f."MovieId" = v."MovieId"
                    WHERE v."MovieId" = "Movies"."Id" AND v."Monitored" AND NOT v."NeedsReview"
                    AND f."Id" {fileFilter} {profileFilter}
                    AND (v."Cut" IS NOT NULL OR v."Presentation" IS NOT NULL OR v."Remastered" IS NOT NULL OR v."Resolution" IS NOT NULL
                         OR NOT EXISTS (SELECT 1 FROM "MovieFiles" u WHERE u."MovieId" = v."MovieId" AND u."MovieVersionId" IS NULL))
                )
                """);

            var key = TableMapping.Mapper.GetSortKey(pagingSpec.SortKey ?? "Movies.Id");
            var direction = pagingSpec.SortDirection == SortDirection.Descending ? "DESC" : "ASC";
            builder.OrderBy($"\"{key.Table ?? _table}\".\"{key.Column}\" {direction}, \"Movies\".\"Id\"");
            var query = builder.AddTemplate("""
                SELECT "Movies"."Id" FROM "Movies"
                JOIN "MovieMetadata" ON "Movies"."MovieMetadataId" = "MovieMetadata"."Id"
                /**where**/ /**orderby**/
                """).LogQuery();

            using var connection = _database.OpenConnection();
            return connection.Query<int>(query.RawSql, query.Parameters).AsList();
        }

        private IEnumerable<Movie> LoadOrdered(IEnumerable<int> ids)
        {
            foreach (var batch in ids.Chunk(250))
            {
                var movies = Query(m => batch.Contains(m.Id)).ToDictionary(m => m.Id);
                foreach (var id in batch)
                {
                    if (movies.TryGetValue(id, out var movie))
                    {
                        yield return movie;
                    }
                }
            }
        }

        public Movie FindByPath(string path)
        {
            return Query(x => x.Path == path).FirstOrDefault();
        }

        public Dictionary<int, string> AllMoviePaths()
        {
            using (var conn = _database.OpenConnection())
            {
                var strSql = "SELECT \"Id\" AS \"Key\", \"Path\" AS \"Value\" FROM \"Movies\"";
                return conn.Query<KeyValuePair<int, string>>(strSql).ToDictionary(x => x.Key, x => x.Value);
            }
        }

        public List<int> AllMovieTmdbIds()
        {
            using (var conn = _database.OpenConnection())
            {
                return conn.Query<int>("SELECT \"TmdbId\" FROM \"MovieMetadata\" JOIN \"Movies\" ON (\"Movies\".\"MovieMetadataId\" = \"MovieMetadata\".\"Id\")").ToList();
            }
        }

        public Dictionary<int, List<int>> AllMovieTags()
        {
            using (var conn = _database.OpenConnection())
            {
                var strSql = "SELECT \"Id\" AS \"Key\", \"Tags\" AS \"Value\" FROM \"Movies\" WHERE \"Tags\" IS NOT NULL";
                return conn.Query<KeyValuePair<int, List<int>>>(strSql).ToDictionary(x => x.Key, x => x.Value);
            }
        }

        public List<int> GetRecommendations()
        {
            var recommendations = new List<int>();

            if (_database.DatabaseType == DatabaseType.SQLite && _database.Version < new Version("3.9.0"))
            {
                return recommendations;
            }

            using (var conn = _database.OpenConnection())
            {
                if (_database.DatabaseType == DatabaseType.PostgreSQL)
                {
                    recommendations = conn.Query<int>(@"SELECT DISTINCT ""Rec"" FROM (
                                                    SELECT DISTINCT ""Rec"" FROM
                                                    (
                                                    SELECT DISTINCT CAST(""value"" AS INT) AS ""Rec"" FROM ""MovieMetadata"" JOIN ""Movies"" ON ""Movies"".""MovieMetadataId"" = ""MovieMetadata"".""Id"", json_array_elements_text((""MovieMetadata"".""Recommendations"")::json)
                                                    WHERE CAST(""value"" AS INT) NOT IN (SELECT ""TmdbId"" FROM ""MovieMetadata"" union SELECT ""TmdbId"" from ""ImportExclusions"" as sub1) LIMIT 10
                                                    ) as sub2
                                                    UNION
                                                    SELECT ""Rec"" FROM
                                                    (
                                                    SELECT CAST(""value"" AS INT) AS ""Rec"" FROM ""MovieMetadata"" JOIN ""Movies"" ON ""Movies"".""MovieMetadataId"" = ""MovieMetadata"".""Id"", json_array_elements_text((""MovieMetadata"".""Recommendations"")::json)
                                                    WHERE CAST(""value"" AS INT) NOT IN (SELECT ""TmdbId"" FROM ""MovieMetadata"" union SELECT ""TmdbId"" from ""ImportExclusions"" as sub2)
                                                    GROUP BY ""Rec"" ORDER BY count(*) DESC LIMIT 120
                                                    ) as sub4
                                                    ) as sub5
                                                    LIMIT 100;").ToList();
                }
                else
                {
                    recommendations = conn.Query<int>(@"SELECT DISTINCT ""Rec"" FROM (
                                                    SELECT DISTINCT ""Rec"" FROM
                                                    (
                                                    SELECT DISTINCT CAST(""j"".""value"" AS INT) AS ""Rec"" FROM ""MovieMetadata"" JOIN ""Movies"" ON ""Movies"".""MovieMetadataId"" == ""MovieMetadata"".""Id""
                                                    CROSS JOIN json_each(""MovieMetadata"".""Recommendations"") AS ""j""
                                                    WHERE ""Rec"" NOT IN (SELECT ""TmdbId"" FROM ""MovieMetadata"" union SELECT ""TmdbId"" from ""ImportExclusions"") LIMIT 10
                                                    )
                                                    UNION
                                                    SELECT ""Rec"" FROM
                                                    (
                                                    SELECT CAST(""j"".""value"" AS INT) AS ""Rec"" FROM ""MovieMetadata"" JOIN ""Movies"" ON ""Movies"".""MovieMetadataId"" == ""MovieMetadata"".""Id""
                                                    CROSS JOIN json_each(""MovieMetadata"".""Recommendations"") AS ""j""
                                                    WHERE ""Rec"" NOT IN (SELECT ""TmdbId"" FROM ""MovieMetadata"" union SELECT ""TmdbId"" from ""ImportExclusions"")
                                                    GROUP BY ""Rec"" ORDER BY count(*) DESC LIMIT 120
                                                    )
                                                    )
                                                    LIMIT 100;").ToList();
                }
            }

            return recommendations;
        }

        public bool ExistsByMetadataId(int metadataId)
        {
            return Query(x => x.MovieMetadataId == metadataId).Any();
        }

        public HashSet<int> AllMovieWithCollectionsTmdbIds()
        {
            using var conn = _database.OpenConnection();

            return conn.Query<int>("SELECT \"TmdbId\" FROM \"MovieMetadata\" JOIN \"Movies\" ON (\"Movies\".\"MovieMetadataId\" = \"MovieMetadata\".\"Id\") WHERE \"CollectionTmdbId\" > 0").ToHashSet();
        }
    }
}
