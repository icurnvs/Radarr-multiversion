using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Qualities;

namespace NzbDrone.Core.Test.MediaFiles.MovieImport;

[TestFixture]
public class VersionUpgradePolicyFixture
{
    private LocalMovie _candidate;
    private VersionUpgradePolicy _policy;
    private CustomFormat _preferred;

    [SetUp]
    public void SetUp()
    {
        _preferred = new CustomFormat { Id = 7, Name = "Preferred audio" };
        var versionProfile = new QualityProfile
        {
            Id = 9,
            Items = QualityFixture.GetDefaultQualities(Quality.WEBDL1080p, Quality.Bluray1080p),
            UpgradeAllowed = true,
            Cutoff = Quality.Bluray1080p.Id,
            CutoffFormatScore = 100,
            MinUpgradeFormatScore = 20,
            FormatItems = new List<ProfileFormatItem> { new ProfileFormatItem { Format = _preferred, Score = 50 } }
        };
        _candidate = new LocalMovie
        {
            Movie = new Movie
            {
                Id = 10,
                QualityProfile = new QualityProfile { Items = QualityFixture.GetDefaultQualities(Quality.Bluray2160p) },
                MovieFile = new MovieFile { Id = 42, MovieVersionId = 2, Quality = new QualityModel(Quality.Bluray2160p) }
            },
            MovieVersionId = 1,
            ExpectedMovieFileId = 41,
            VersionProfile = versionProfile,
            VersionFile = new MovieFile { Id = 41, MovieVersionId = 1, Quality = new QualityModel(Quality.Bluray1080p) },
            Quality = new QualityModel(Quality.Bluray1080p)
        };

        var formats = new Mock<ICustomFormatCalculationService>();
        formats.Setup(s => s.ParseCustomFormat(It.Is<MovieFile>(f => f.Id == 41))).Returns(new List<CustomFormat>());
        var upgrades = new UpgradableSpecification(Mock.Of<IConfigService>(), LogManager.GetCurrentClassLogger());
        _policy = new VersionUpgradePolicy(upgrades, formats.Object);
    }

    [Test]
    public void should_require_a_real_upgrade_to_the_selected_file_with_its_own_profile()
    {
        _policy.Evaluate(_candidate).Accepted.Should().BeFalse();

        _candidate.CustomFormats.Add(_preferred);
        _policy.Evaluate(_candidate).Accepted.Should().BeTrue();

        _candidate.VersionProfile.MinUpgradeFormatScore = 60;
        _policy.Evaluate(_candidate).Accepted.Should().BeFalse();
        _candidate.VersionProfile.MinUpgradeFormatScore = 20;
        _candidate.VersionProfile.CutoffFormatScore = 0;
        _policy.Evaluate(_candidate).Accepted.Should().BeFalse();
    }

    [Test]
    public void should_not_accept_a_format_score_lost_during_rename()
    {
        _candidate.OriginalFileNameCustomFormats.Add(_preferred);
        _policy.Evaluate(_candidate).Reason.Should().Be(ImportRejectionReason.NotCustomFormatUpgradeAfterRename);
    }

    [Test]
    public void should_recheck_quality_and_minimum_score_even_when_the_version_is_empty()
    {
        _candidate.VersionFile = null;
        _candidate.ExpectedMovieFileId = 0;
        _candidate.VersionProfile.MinFormatScore = 40;
        _policy.Evaluate(_candidate).Accepted.Should().BeFalse();

        _candidate.CustomFormats.Add(_preferred);
        _policy.Evaluate(_candidate).Accepted.Should().BeTrue();
        _candidate.Quality = new QualityModel(Quality.Bluray2160p);
        _policy.Evaluate(_candidate).Accepted.Should().BeFalse();
    }
}
