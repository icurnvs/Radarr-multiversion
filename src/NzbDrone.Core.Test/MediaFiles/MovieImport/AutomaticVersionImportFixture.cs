using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Download;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.MediaFiles.MovieImport.Aggregation;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.MovieImport;

[TestFixture]
public class AutomaticVersionImportFixture : CoreTest<ImportDecisionMaker>
{
    private Movie _movie;
    private DownloadClientItem _download;
    private List<MovieFile> _files;
    private string _folder;

    [SetUp]
    public void GivenFourVersions()
    {
        _folder = @"C:\Test\Downloads".AsOsAgnostic();
        _movie = new Movie { Id = 12, Title = "Movie", Path = @"C:\Test\Movies\Movie".AsOsAgnostic(), Monitored = true };
        var hd = new QualityProfile { Id = 1 };
        var uhd = new QualityProfile { Id = 2 };
        for (var id = 1; id <= 4; id++)
        {
            var profile = id % 2 == 0 ? uhd : hd;
            _movie.Versions.Add(new MovieVersion
            {
                Id = id,
                MovieId = _movie.Id,
                IsDefault = id == 1,
                Cut = id > 2 ? "Director's Cut" : "Theatrical",
                Resolution = id % 2 == 0 ? 2160 : 1080,
                QualityProfile = profile,
                QualityProfileId = profile.Id,
                Revision = 3
            });
        }

        _download = new DownloadClientItem
        {
            Title = "Movie.2020",
            OriginalReleaseTitle = "Movie.2020.Directors.Cut.2160p.BluRay",
            MovieVersionId = 4,
            MovieVersionRevision = 3,
            GrabbedMovieId = 12
        };
        _files = new List<MovieFile>();
        Mocker.GetMock<IMediaFileService>().Setup(s => s.GetFilesByMovie(12)).Returns(_files);
        Mocker.GetMock<IAggregationService>().Setup(s => s.Augment(It.IsAny<LocalMovie>(), It.IsAny<DownloadClientItem>()))
            .Callback<LocalMovie, DownloadClientItem>((local, _) =>
            {
                local.MediaResolution = local.Path.Contains("1080p") ? 1080 : 2160;
                local.Quality = new QualityModel(local.MediaResolution == 1080 ? Quality.Bluray1080p : Quality.Bluray2160p);
            });
        Mocker.SetConstant(Enumerable.Empty<IImportDecisionEngineSpecification>());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void should_use_only_the_grabbed_versions_profile_and_file_regardless_of_order(bool reverse)
    {
        foreach (var version in _movie.Versions)
        {
            version.MovieFileId = version.Id + 20;
            _files.Add(new MovieFile { Id = version.MovieFileId.Value, MovieId = 12, MovieVersionId = version.Id });
        }

        if (reverse)
        {
            _movie.Versions.Reverse();
            _files.Reverse();
        }

        var decision = GetDownload("Movie.2020.2160p.mkv");
        decision.Approved.Should().BeTrue();
        decision.LocalMovie.MovieVersionId.Should().Be(4);
        decision.LocalMovie.ExpectedMovieFileId.Should().Be(24);
        decision.LocalMovie.VersionFile.Id.Should().Be(24);
        decision.LocalMovie.VersionProfile.Id.Should().Be(2);
        decision.LocalMovie.MovieVersionRevision.Should().Be(3);
        decision.LocalMovie.AutomaticVersionImport.Should().BeTrue();
    }

    [TestCase("Movie.2020.Theatrical.2160p.mkv")]
    [TestCase("Movie.2020.Directors.Cut.1080p.mkv")]
    public void should_hold_disagreement_between_the_file_and_original_grab_before_scoring(string filename)
    {
        var decision = GetDownload(filename);

        decision.Approved.Should().BeFalse();
        decision.Rejections.Single().Reason.Should().Be(ImportRejectionReason.MovieVersionRequired);
        decision.LocalMovie.MovieVersionId.Should().BeNull();
        Mocker.GetMock<ILocalMovieCustomFormatCalculationService>().VerifyNoOtherCalls();
    }

    [Test]
    public void should_hold_a_cropped_hd_file_in_a_uhd_grab_even_when_the_filename_says_uhd()
    {
        Mocker.GetMock<IAggregationService>().Setup(s => s.Augment(It.IsAny<LocalMovie>(), _download))
            .Callback<LocalMovie, DownloadClientItem>((local, _) =>
            {
                local.MediaResolution = 1080;
                local.Quality = new QualityModel(Quality.Bluray2160p);
            });

        GetDownload("Movie.2020.Directors.Cut.2160p.mkv").Approved.Should().BeFalse();
        Mocker.GetMock<ILocalMovieCustomFormatCalculationService>().VerifyNoOtherCalls();
    }

    [Test]
    public void should_hold_a_multi_file_download_before_selecting_the_largest_file()
    {
        var paths = new List<string> { Path.Combine(_folder, "Movie.2020.2160p.mkv"), Path.Combine(_folder, "Movie.2020.1080p.mkv") };
        var decisions = Subject.GetImportDecisions(paths, _movie, _download, null, true, false);

        decisions.Should().HaveCount(2);
        decisions.Should().OnlyContain(d => !d.Approved && d.LocalMovie.MovieVersionId == null);
        Mocker.GetMock<ILocalMovieCustomFormatCalculationService>().VerifyNoOtherCalls();
    }

    [TestCase(2, 3)]
    [TestCase(4, 2)]
    [TestCase(88, 3)]
    [TestCase(null, null)]
    [TestCase(4, null)]
    public void should_not_retarget_a_stale_or_missing_grab(int? id, int? revision)
    {
        _download.MovieVersionId = id;
        _download.MovieVersionRevision = revision;

        GetDownload("Movie.2020.Directors.Cut.2160p.mkv").Approved.Should().BeFalse();
        Mocker.GetMock<ILocalMovieCustomFormatCalculationService>().VerifyNoOtherCalls();
    }

    [Test]
    public void should_bind_unique_library_files_and_leave_ambiguous_or_competing_files_unassigned()
    {
        var paths = new List<string>
        {
            Path.Combine(_movie.Path, "Movie.2020.Directors.Cut.2160p.mkv"),
            Path.Combine(_movie.Path, "Movie.2020.Theatrical.1080p.mkv"),
            Path.Combine(_movie.Path, "Movie.2020.Theatrical.1080p.mp4"),
            Path.Combine(_movie.Path, "Movie.2020.2160p.mkv")
        };

        var decisions = Subject.GetImportDecisions(paths, _movie, false);
        decisions.Should().OnlyContain(d => d.Approved);
        decisions.Select(d => d.LocalMovie.MovieVersionId).Should().Equal(new int?[] { 4, null, null, null });
    }

    private ImportDecision GetDownload(string filename)
    {
        var paths = new List<string> { Path.Combine(_folder, filename) };
        return Subject.GetImportDecisions(paths, _movie, _download, null, true, false).Single();
    }
}
