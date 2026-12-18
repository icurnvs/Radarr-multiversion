using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Extras.Subtitles;
using NzbDrone.Core.History;
using NzbDrone.Core.Housekeeping.Housekeepers;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.MovieStats;
using NzbDrone.Core.Profiles;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MovieTests;

[TestFixture]
public class MovieVersionServiceFixture : DbTest<MovieVersionService, MovieVersion>
{
    private IMovieRepository _movies;
    private MediaFileRepository _files;
    private Movie _movie;
    private QualityProfile _profile;

    [SetUp]
    public void Setup()
    {
        Mocker.GetMock<ICustomFormatService>().Setup(s => s.All()).Returns(new List<CustomFormat>());
        var profiles = Mocker.Resolve<QualityProfileRepository>();
        Mocker.SetConstant<IQualityProfileRepository>(profiles);
        _profile = profiles.Insert(new QualityProfile
        {
            Name = "Test HD and UHD",
            Items = Qualities.QualityFixture.GetDefaultQualities(Quality.Bluray1080p, Quality.Bluray2160p),
            Cutoff = Quality.Bluray1080p.Id,
            UpgradeAllowed = true
        });

        _movies = Mocker.Resolve<MovieRepository>();
        Mocker.SetConstant<IMovieRepository>(_movies);
        Mocker.SetConstant<IHistoryRepository>(Mocker.Resolve<HistoryRepository>());
        _files = Mocker.Resolve<MediaFileRepository>();
        _movie = AddMovie(123);
    }

    private Movie AddMovie(int tmdbId)
    {
        var metadata = Db.Insert(Builder<MovieMetadata>.CreateNew().With(m => m.TmdbId = tmdbId).BuildNew());
        return _movies.Insert(Builder<Movie>.CreateNew()
            .With(m => m.MovieMetadataId = metadata.Id)
            .With(m => m.Path = "/movies/" + tmdbId)
            .With(m => m.QualityProfileId = _profile.Id)
            .BuildNew());
    }

    private MovieVersion Version(string cut, int resolution)
    {
        return new MovieVersion
        {
            Label = cut + " " + resolution,
            Cut = cut,
            Resolution = resolution,
            MovieId = _movie.Id,
            QualityProfileId = _profile.Id
        };
    }

    private MovieFile FileFor(MovieVersion version, string name)
    {
        return new MovieFile
        {
            MovieId = _movie.Id,
            MovieVersionId = version?.Id,
            Quality = new QualityModel(version?.Resolution == 2160 ? Quality.Bluray2160p : Quality.Bluray1080p),
            Languages = new List<Language> { Language.English },
            RelativePath = name,
            DateAdded = DateTime.UtcNow,
            Size = 100
        };
    }

    [Test]
    public void missing_pages_count_movies_once_and_use_a_stable_order()
    {
        Subject.Add(Version("Theatrical", 2160));
        var second = AddMovie(456);
        var page = new PagingSpec<Movie> { Page = 1, PageSize = 1, SortKey = "Movies.Id", SortDirection = SortDirection.Descending };
        _movies.MoviesWithoutFiles(page);
        page.TotalRecords.Should().Be(2);
        page.Records.Single().Id.Should().Be(second.Id);
        page.Page++;
        _movies.MoviesWithoutFiles(page);
        page.Records.Single().Id.Should().Be(_movie.Id);
        page.Records.Single().Versions.Count(v => MovieVersionStatus.IsMissing(page.Records.Single(), v)).Should().Be(2);

        var single = Subject.GetByMovie(second.Id).Single();
        single.Monitored = false;
        Subject.Update(single);
        page.Page = 1;
        _movies.MoviesWithoutFiles(page);
        page.TotalRecords.Should().Be(1);
        page.Records.Single().Id.Should().Be(_movie.Id);
    }

    [Test]
    public void cutoff_detects_a_negative_custom_format_score_on_a_secondary_file()
    {
        var version = Subject.Add(Version("Director's Cut", 2160));
        _files.Replace(FileFor(version, "director.mkv"), 0, version.Revision);
        var movie = _movies.Get(_movie.Id);
        var target = movie.Versions.Single(v => v.Id == version.Id);
        var format = new CustomFormat { Id = 7, Name = "Penalty" };
        target.QualityProfile.FormatItems.Add(new ProfileFormatItem { Format = format, Score = -5 });
        var formats = Mocker.GetMock<ICustomFormatCalculationService>();
        formats.Setup(f => f.ParseCustomFormat(It.Is<MovieFile>(m => m.MovieVersionId == target.Id))).Returns(new List<CustomFormat> { format });
        var upgrade = Mocker.Resolve<UpgradableSpecification>();

        var status = MovieVersionStatus.Evaluate(movie, target, upgrade, formats.Object);
        status.CutoffUnmet.Should().BeTrue();
        status.UpgradeReason.Should().Contain("-5");
        target.QualityProfile.CutoffFormatScore = -5;
        MovieVersionStatus.Evaluate(movie, target, upgrade, formats.Object).CutoffUnmet.Should().BeFalse();
        target.QualityProfile.CutoffFormatScore = 0;
        target.NeedsReview = true;
        MovieVersionStatus.Evaluate(movie, target, upgrade, formats.Object).CutoffUnmet.Should().BeFalse();
    }

    [Test]
    public void cutoff_pages_skip_satisfied_movies_and_count_each_movie_once()
    {
        var first = Subject.GetByMovie(_movie.Id).Single();
        var second = Subject.Add(Version("Director's Cut", 1080));
        foreach (var version in new[] { first, second })
        {
            var file = FileFor(version, version.Id + ".mkv");
            file.Quality = new QualityModel(Quality.WEBDL1080p);
            _files.Replace(file, 0, version.Revision);
        }

        var other = AddMovie(456);
        var otherVersion = Subject.GetByMovie(other.Id).Single();
        var satisfied = FileFor(otherVersion, "other.mkv");
        satisfied.MovieId = other.Id;
        _files.Replace(satisfied, 0, otherVersion.Revision);

        var service = new MovieCutoffService(_movies, Mocker.Resolve<UpgradableSpecification>(), Mocker.GetMock<ICustomFormatCalculationService>().Object);
        var page = new PagingSpec<Movie> { Page = 1, PageSize = 1, SortKey = "Movies.Id", SortDirection = SortDirection.Descending };
        service.MoviesWhereCutoffUnmet(page);
        page.TotalRecords.Should().Be(1);
        page.Records.Single().Id.Should().Be(_movie.Id);
        page.Page++;
        service.MoviesWhereCutoffUnmet(page).Records.Should().BeEmpty();
    }

    [Test]
    public void four_versions_share_a_profile_and_only_the_selected_file_is_replaced()
    {
        var first = Subject.GetByMovie(_movie.Id).Single();
        first.Cut = "Theatrical";
        first.Resolution = 1080;
        var versions = new[]
        {
            Subject.Update(first),
            Subject.Add(Version("Theatrical", 2160)),
            Subject.Add(Version("Director's Cut", 1080)),
            Subject.Add(Version("Director's Cut", 2160))
        };
        var files = versions.Select(v => _files.Replace(FileFor(v, v.Label + ".mkv"), 0, v.Revision)).ToList();
        var last = Subject.Get(versions.Last().Id);
        Db.Insert(Builder<SubtitleFile>.CreateNew()
            .With(f => f.MovieId = _movie.Id)
            .With(f => f.MovieFileId = files.Last().Id)
            .With(f => f.Language = Language.English)
            .BuildNew());
        var history = Builder<MovieHistory>.CreateNew()
            .With(h => h.MovieId = _movie.Id)
            .With(h => h.MovieVersionId = last.Id)
            .With(h => h.Quality = files.Last().Quality)
            .With(h => h.Languages = files.Last().Languages)
            .With(h => h.EventType = MovieHistoryEventType.DownloadFolderImported)
            .BuildNew();
        var replacement = _files.Replace(FileFor(last, last.RelativePath), files.Last().Id, last.Revision, history);
        replacement.Id.Should().NotBe(files.Last().Id);
        Db.Single<SubtitleFile>().MovieFileId.Should().Be(replacement.Id);
        Db.Single<MovieHistory>().Data["fileId"].Should().Be(replacement.Id.ToString());

        _files.Insert(FileFor(null, "review.mkv"));
        for (var pass = 0; pass < 2; pass++)
        {
            Mocker.Resolve<CleanupOrphanedMovieFiles>().Clean();
            Mocker.Resolve<CleanupOrphanedMovieMovieFileIds>().Clean();
        }

        var current = _movies.Get(_movie.Id);
        current.Versions.Select(v => v.MovieFileId).Should().Equal(files.Take(3).Select(f => (int?)f.Id).Append(replacement.Id));
        current.HasUnassignedFiles.Should().BeTrue();
        current.MovieFileId.Should().Be(files.First().Id);
        var stats = Mocker.Resolve<MovieStatisticsRepository>().MovieStatistics(_movie.Id).Single();
        stats.VersionCount.Should().Be(4);
        stats.FulfilledVersionCount.Should().Be(4);
        stats.MovieFileCount.Should().Be(5);
        stats.SizeOnDisk.Should().Be(500);
    }

    [Test]
    public void explicit_move_and_removal_leave_the_file_protected()
    {
        var original = _movie.Versions.Single();
        var second = Subject.Add(Version("Extended", 1080));
        var file = _files.Insert(FileFor(original, "extended.mkv"));

        Assert.Throws<InvalidOperationException>(() => Subject.AssignFile(second.Id, file.Id, second.Revision, null));
        var moved = Subject.AssignFile(second.Id, file.Id, second.Revision, original.Id);
        Subject.Get(original.Id).MovieFileId.Should().BeNull();
        moved.MovieFileId.Should().Be(file.Id);
        _movies.Get(_movie.Id).MovieFileId.Should().Be(file.Id);

        Subject.Delete(second.Id, moved.Revision);
        _files.Get(file.Id).MovieVersionId.Should().BeNull();
        _movies.Get(_movie.Id).RequiresVersionSelection.Should().BeTrue();
        Assert.Throws<InvalidOperationException>(() => Subject.Delete(original.Id, Subject.Get(original.Id).Revision));
    }

    [Test]
    public void stale_edits_replacements_and_foreign_files_cannot_overwrite_assignments()
    {
        var version = _movie.Versions.Single();
        var file = _files.Insert(FileFor(version, "one.mkv"));
        Assert.Throws<InvalidOperationException>(() => Subject.Update(version));
        Assert.Throws<InvalidOperationException>(() => _files.Replace(FileFor(version, "two.mkv"), file.Id, version.Revision));
        var other = AddMovie(124).Versions.Single();
        Assert.Throws<InvalidOperationException>(() => Subject.AssignFile(other.Id, file.Id, other.Revision, version.Id));

        var occupied = Subject.Get(version.Id);
        var review = _files.Insert(FileFor(null, "review.mkv"));
        Assert.Throws<InvalidOperationException>(() => Subject.AssignFile(version.Id, review.Id, occupied.Revision, null));
        Assert.Throws<InvalidOperationException>(() => _files.Replace(FileFor(occupied, "wrong.mkv"), review.Id, occupied.Revision));
        Subject.Get(version.Id).Revision.Should().Be(occupied.Revision);
        Subject.Get(version.Id).MovieFileId.Should().Be(file.Id);
        _files.Get(review.Id).MovieVersionId.Should().BeNull();
    }

    [Test]
    public void assigning_hd_to_a_uhd_version_is_refused_without_detaching_the_hd_copy()
    {
        var original = _movie.Versions.Single();
        var target = Subject.Add(Version("Theatrical", 2160));
        var file = _files.Insert(FileFor(original, "movie.1080p.mkv"));
        Assert.Throws<InvalidOperationException>(() => Subject.AssignFile(target.Id, file.Id, target.Revision, original.Id));
        Subject.Get(original.Id).MovieFileId.Should().Be(file.Id);
        Subject.Get(target.Id).MovieFileId.Should().BeNull();
        Subject.Get(target.Id).Revision.Should().Be(target.Revision);
    }

    [Test]
    public void criterion_edits_hold_an_attached_file_until_reconfirmed()
    {
        var version = _movie.Versions.Single();
        var file = _files.Insert(FileFor(version, "one.mkv"));
        var edited = Subject.Get(version.Id);
        edited.Cut = "Theatrical";
        edited = Subject.Update(edited);
        edited.NeedsReview.Should().BeTrue();
        var statistics = Mocker.Resolve<MovieStatisticsRepository>().MovieStatistics(_movie.Id).Single();
        statistics.MovieFileCount.Should().Be(1);
        statistics.FulfilledVersionCount.Should().Be(0);
        Subject.AssignFile(edited.Id, file.Id, edited.Revision, edited.Id).NeedsReview.Should().BeFalse();
        var changed = Subject.Get(version.Id);
        var unassigned = Subject.UnassignFile(changed.Id, file.Id, changed.Revision);
        unassigned.MovieFileId.Should().BeNull();
        _files.Get(file.Id).MovieVersionId.Should().BeNull();
    }

    [Test]
    public void legacy_search_and_profile_edits_change_only_the_default()
    {
        _movie.LastSearchTime = new DateTime(2025, 10, 9, 8, 7, 6, DateTimeKind.Utc);
        _movies.UpdateLastSearchTime(_movie);
        var second = Subject.Add(Version("Extended", 2160));
        var movie = _movies.Get(_movie.Id);
        var otherProfile = Db.Insert(new QualityProfile
        {
            Name = "Other HD",
            Items = Qualities.QualityFixture.GetDefaultQualities(Quality.Bluray1080p),
            Cutoff = Quality.Bluray1080p.Id
        });
        movie.QualityProfileId = otherProfile.Id;
        var updated = _movies.Update(movie);
        var first = updated.Versions.Single(v => v.IsDefault);
        first.QualityProfileId.Should().Be(otherProfile.Id);
        first.LastSearchTime.Should().Be(_movie.LastSearchTime);
        Subject.Get(second.Id).QualityProfileId.Should().Be(_profile.Id);
        Subject.Get(second.Id).LastSearchTime.Should().BeNull();
        Subject.Get(second.Id).Revision.Should().Be(second.Revision);
    }

    [Test]
    public void default_switch_and_duplicate_detection_are_independent_of_the_profile()
    {
        var first = _movie.Versions.Single();
        var newDefault = Version("Extended", 2160);
        newDefault.IsDefault = true;
        var saved = Subject.Add(newDefault);
        Subject.GetByMovie(_movie.Id).Single(v => v.IsDefault).Id.Should().Be(saved.Id);
        Subject.Get(first.Id).Revision.Should().BeGreaterThan(first.Revision);
        Assert.Throws<InvalidOperationException>(() => Subject.Add(Version(" extended ", 2160)));
        Assert.Throws<ArgumentException>(() => Subject.Add(Version("Extended", 720)));
    }
}
