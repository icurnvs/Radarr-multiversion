using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Net;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Qualities;
using NzbDrone.Integration.Test.Client;
using Radarr.Api.V3.Indexers;
using Radarr.Api.V3.MovieFiles;
using Radarr.Api.V3.Movies;
using RestSharp;

namespace NzbDrone.Integration.Test.ApiTests
{
    [TestFixture]
    public class MovieFileFixture : IntegrationTest
    {
        [OneTimeSetUp]
        public void InitializeFixtureMappings()
        {
            TableMapping.Map();
        }

        [Test]
        public void previewing_and_applying_a_version_set_never_reassigns_movie_files()
        {
            var sets = new ClientBase<MovieVersionSetResource>(RestClient, ApiKey);
            var profile = QualityProfiles.All().Single(p => p.Name == "HD-1080p");
            var movie = SeedMovie(profile.Id, 4521);
            var initial = Movies.Get(movie.Id);
            var set = sets.Post(new MovieVersionSetResource
            {
                Name = "Two cuts",
                Versions = new List<MovieVersionResource>
                {
                    new() { Label = "Theatrical", Cut = "Theatrical", IsDefault = true, QualityProfileId = profile.Id, Resolution = 1080 },
                    new() { Label = "Director", Cut = "Director's Cut", QualityProfileId = profile.Id, Resolution = 1080 }
                }
            });
            sets.All().Should().ContainSingle(s => s.Id == set.Id);
            var updated = sets.Get(set.Id);
            updated.Name = "Two HD cuts";
            var edit = sets.BuildRequest(set.Id.ToString());
            edit.AddJsonBody(updated);
            updated = sets.Put<MovieVersionSetResource>(edit, HttpStatusCode.OK);

            RestRequest Request(string operation, int revision)
            {
                var request = sets.BuildRequest($"{set.Id}/{operation}");
                request.AddJsonBody(new MovieVersionSetRequest { Revision = revision, MovieIds = new List<int> { movie.Id } });
                return request;
            }

            sets.Post<object>(Request("apply", set.Revision), HttpStatusCode.Conflict);
            var preview = sets.Post<List<MovieVersionSetResultResource>>(Request("preview", updated.Revision), HttpStatusCode.OK).Single();
            preview.Added.Should().HaveCount(2).And.OnlyContain(v => !v.IsDefault);
            Movies.Get(movie.Id).Versions.Should().HaveCount(1);
            sets.Post<List<MovieVersionSetResultResource>>(Request("apply", updated.Revision), HttpStatusCode.OK).Single().Added.Should().HaveCount(2);
            sets.Post<List<MovieVersionSetResultResource>>(Request("apply", updated.Revision), HttpStatusCode.OK).Single().Skipped.Should().HaveCount(2);
            sets.Delete(sets.BuildRequest($"{set.Id}?revision={updated.Revision}"));
            var stored = Movies.Get(movie.Id);
            stored.Versions.Should().HaveCount(3);
            stored.Versions.Single(v => v.IsDefault).Id.Should().Be(initial.Versions.Single().Id);
            stored.Versions.Should().OnlyContain(v => !v.MovieFileId.HasValue);
        }

        [Test]
        public void version_assignments_are_explicit_and_preserve_sibling_files()
        {
            var versions = new ClientBase<MovieVersionResource>(RestClient, ApiKey);
            var files = new ClientBase<MovieFileResource>(RestClient, ApiKey);
            var profileId = QualityProfiles.All().Single(p => p.Name == "HD-1080p").Id;
            var movie = SeedMovie(profileId);
            var query = new Dictionary<string, object> { ["movieId"] = movie.Id };
            var original = versions.All(query).Single();
            original.IsDefault.Should().BeTrue();
            var alternative = versions.Post(new MovieVersionResource
            {
                MovieId = movie.Id,
                Label = "Director's cut HD",
                Cut = "Director's cut",
                Resolution = 1080,
                QualityProfileId = profileId
            });

            // No indexers are configured. A valid scoped search should be empty while a
            // foreign target, an incomplete selection and stale selections must fail.
            var scoped = new Dictionary<string, object>(query)
            {
                ["movieVersionId"] = alternative.Id,
                ["movieVersionRevision"] = alternative.Revision
            };
            Releases.All(scoped).Should().BeEmpty();
            var missingRevision = Releases.BuildRequest($"?movieId={movie.Id}&movieVersionId={alternative.Id}");
            Releases.Get<object>(missingRevision, HttpStatusCode.BadRequest);
            var unknownVersion = Releases.BuildRequest($"?movieId={movie.Id}&movieVersionId=99999&movieVersionRevision=1");
            Releases.Get<object>(unknownVersion, HttpStatusCode.Conflict);
            Releases.InvalidPost(new ReleaseResource { IndexerId = 1, Guid = "sample", MovieVersionId = alternative.Id });

            var initial = files.All(query).OrderBy(f => f.Id).ToList();
            initial.Should().HaveCount(2);
            initial.Should().OnlyContain(f => !f.MovieVersionId.HasValue);

            RestRequest Assign(MovieVersionResource version, int fileId, int? sourceVersionId = null)
            {
                var request = versions.BuildRequest($"{version.Id}/file");
                request.AddJsonBody(new MovieVersionAssignmentResource
                {
                    MovieFileId = fileId,
                    Revision = version.Revision,
                    SourceVersionId = sourceVersionId
                });
                return request;
            }

            var primary = versions.Put<MovieVersionResource>(Assign(original, initial[0].Id), HttpStatusCode.OK);
            versions.Put<object>(Assign(original, initial[0].Id, primary.Id), HttpStatusCode.Conflict);
            versions.Put<object>(Assign(primary, initial[1].Id), HttpStatusCode.Conflict);
            versions.Put<object>(Assign(alternative, initial[0].Id), HttpStatusCode.Conflict);
            var secondary = versions.Put<MovieVersionResource>(Assign(alternative, initial[1].Id), HttpStatusCode.OK);

            var stale = Releases.BuildRequest($"?movieId={movie.Id}&movieVersionId={alternative.Id}&movieVersionRevision={alternative.Revision}");
            Releases.Get<object>(stale, HttpStatusCode.Conflict);

            secondary.Presentation = "IMAX";
            var edit = versions.BuildRequest(secondary.Id.ToString());
            edit.AddJsonBody(secondary);
            var review = versions.Put<MovieVersionResource>(edit, HttpStatusCode.OK);
            review.NeedsReview.Should().BeTrue();
            review.MovieFileId.Should().Be(initial[1].Id);
            secondary = versions.Put<MovieVersionResource>(Assign(review, initial[1].Id, review.Id), HttpStatusCode.OK);
            secondary.NeedsReview.Should().BeFalse();
            secondary.MovieFileId.Should().Be(initial[1].Id);

            var detail = Movies.Get(movie.Id);
            detail.MovieFileId.Should().Be(initial[0].Id);
            detail.MovieFile.MovieVersionId.Should().Be(primary.Id);
            detail.RequiresVersionSelection.Should().BeTrue();
            detail.Versions.Select(v => v.MovieFileId).Should().BeEquivalentTo(initial.Select(f => (int?)f.Id));
            Movies.All().Single(m => m.Id == movie.Id).Versions.Should().BeEquivalentTo(detail.Versions);

            versions.Delete(versions.BuildRequest($"{primary.Id}/file?movieFileId={initial[0].Id}&revision={primary.Revision}"));
            Movies.Get(movie.Id).MovieFileId.Should().Be(initial[1].Id);
            var empty = versions.Get(primary.Id);
            var moved = versions.Put<MovieVersionResource>(Assign(empty, initial[1].Id, secondary.Id), HttpStatusCode.OK);
            moved.MovieFileId.Should().Be(initial[1].Id);
            versions.Get(secondary.Id).MovieFileId.Should().BeNull();

            var reassigned = versions.Put<MovieVersionResource>(Assign(versions.Get(secondary.Id), initial[0].Id), HttpStatusCode.OK);
            versions.Delete(versions.BuildRequest($"{reassigned.Id}?revision={reassigned.Revision}"));
            var remaining = files.All(query);
            remaining.Should().HaveCount(2);
            remaining.Single(f => f.Id == initial[0].Id).MovieVersionId.Should().BeNull();
            remaining.Single(f => f.Id == initial[1].Id).MovieVersionId.Should().Be(primary.Id);
            Movies.Get(movie.Id).HasFile.Should().BeTrue();
        }

        // Seed the fixture's own database so no metadata service or download client is needed.
        private Movie SeedMovie(int profileId, int tmdbId = 4567)
        {
            var database = new MainDatabase(new Database("integration", OpenFixtureConnection));
            var metadata = new BasicRepository<MovieMetadata>(database, null).Insert(new MovieMetadata
            {
                TmdbId = tmdbId,
                Title = "Sample",
                OriginalTitle = "Sample",
                CleanTitle = "sample",
                CleanOriginalTitle = "sample",
                SortTitle = "sample",
                Year = 2020,
                Status = MovieStatusType.Released
            });
            var movie = new MovieRepository(database, null, null, null).Insert(new Movie
            {
                MovieMetadataId = metadata.Id,
                QualityProfileId = profileId,
                Path = Path.Combine(MovieRootFolder, metadata.Title + tmdbId),
                Added = DateTime.UtcNow,
                Monitored = true
            });
            var files = new BasicRepository<MovieFile>(database, null);
            foreach (var name in new[] { "Sample.1080p.mkv", "Sample.Directors.Cut.1080p.mkv" })
            {
                files.Insert(new MovieFile
                {
                    MovieId = movie.Id,
                    RelativePath = name,
                    Size = 1000000000,
                    DateAdded = DateTime.UtcNow,
                    Quality = new QualityModel(Quality.Bluray1080p),
                    Languages = new List<Language> { Language.English }
                });
            }

            return movie;
        }

        private IDbConnection OpenFixtureConnection()
        {
            IDbConnection connection = PostgresOptions?.Host == null
                ? new SQLiteConnection(new SQLiteConnectionStringBuilder
                {
                    DataSource = Path.Combine(_runner.AppData, "radarr.db"),
                    FailIfMissing = true
                }.ConnectionString)
                : new NpgsqlConnection(new NpgsqlConnectionStringBuilder
                {
                    Host = PostgresOptions.Host,
                    Database = PostgresOptions.MainDb,
                    Port = PostgresOptions.Port,
                    Username = PostgresOptions.User,
                    Password = PostgresOptions.Password,
                    Pooling = false
                }.ConnectionString);
            connection.Open();
            return connection;
        }
    }
}
