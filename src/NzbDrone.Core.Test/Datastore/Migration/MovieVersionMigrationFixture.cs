using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FizzWare.NBuilder;
using FluentAssertions;
using NLog;
using NLog.Config;
using NLog.Targets;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Migration;

[TestFixture]
public class MovieVersionMigrationFixture : DbTest
{
    [SetUp]
    public override void SetupDb()
    {
        SetupContainer();
    }

    [Test]
    public void migrate_once_and_assign_only_a_valid_legacy_pointer()
    {
        // An explicit upstream version skips fork migrations and the cached, already migrated database.
        var legacy = WithTestDb(new MigrationContext(MigrationType.Main, 243) { BeforeMigration = _ => { } });
        var movies = Builder<Movie>.CreateListOfSize(2).All().With(m => m.MovieFileId = 0).BuildListOfNew();
        movies[0].LastSearchTime = new DateTime(2025, 10, 9, 8, 7, 6, DateTimeKind.Utc);
        movies[0].Monitored = false;
        legacy.InsertMany(movies);
        var files = Builder<MovieFile>.CreateListOfSize(2)
            .All()
            .With(f => f.MovieId = movies[0].Id)
            .With(f => f.Quality = new QualityModel(Quality.Bluray1080p))
            .With(f => f.Languages = new List<Language> { Language.English })
            .BuildListOfNew();
        legacy.InsertMany(files);
        movies[0].MovieFileId = files[0].Id;
        movies[1].MovieFileId = files[1].Id;
        legacy.Update(movies[0]);
        legacy.Update(movies[1]);

        var database = Mocker.Resolve<IMainDatabase>();
        using var logging = new LogFactory();
        var warnings = new MemoryTarget { Layout = "${message}" };
        var configuration = new LoggingConfiguration();
        configuration.AddRule(LogLevel.Warn, LogLevel.Fatal, warnings);
        logging.Configuration = configuration;
        var logger = logging.GetLogger(nameof(MovieVersionMigration));
        MovieVersionMigration.Apply(database, logger);
        MovieVersionMigration.Apply(database, logger);

        var versions = legacy.All<MovieVersion>();
        versions.Should().HaveCount(2);
        versions.Should().OnlyContain(v => v.IsDefault && v.Monitored && v.Revision == 1);
        var first = versions.Single(v => v.MovieId == movies[0].Id);
        first.QualityProfileId.Should().Be(movies[0].QualityProfileId);
        first.LastSearchTime.Should().Be(movies[0].LastSearchTime);
        var observed = legacy.All<MovieFile>().OrderBy(f => f.Id).ToList();
        observed.Select(f => f.RelativePath).Should().Equal(files.Select(f => f.RelativePath));
        observed[0].MovieVersionId.Should().Be(first.Id);
        observed[1].MovieVersionId.Should().BeNull();
        var upgraded = legacy.All<Movie>().OrderBy(m => m.Id).ToList();
        upgraded[0].Monitored.Should().BeFalse();
        upgraded[0].MovieFileId.Should().Be(files[0].Id);
        upgraded[1].MovieFileId.Should().Be(0);
        using var connection = legacy.OpenConnection();
        connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM "MovieVersionMigrations" """).Should().Be(2);
        database.Migration.Should().Be(243);
        warnings.Logs.Should().ContainSingle().Which.Should().Contain("1 unassigned files and 1 stale movie file references");
    }
}
