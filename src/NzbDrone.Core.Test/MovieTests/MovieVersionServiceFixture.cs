using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Extras.Subtitles;
using NzbDrone.Core.History;
using NzbDrone.Core.Housekeeping.Housekeepers;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.MovieStats;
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
