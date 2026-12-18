using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.Test.MovieTests;

[TestFixture]
public class MovieVersionMatcherFixture
{
    private Movie _movie;

    [SetUp]
    public void SetUp()
    {
        _movie = new Movie { Id = 1, Title = "The Director", Monitored = true };
        foreach (var cut in new[] { "Theatrical", "Director's Cut" })
        {
            foreach (var resolution in new[] { 1080, 2160 })
            {
                _movie.Versions.Add(new MovieVersion
                {
                    Id = _movie.Versions.Count + 1,
                    Label = $"{cut} {resolution}p",
                    Cut = cut,
                    Resolution = resolution
                });
            }
        }
    }

    [TestCase("Theatrical.1080p", 1)]
    [TestCase("THEATRICAL.CUT.2160p", 2)]
    [TestCase("Director’s Cut 1080p", 3)]
    [TestCase("Directors.Cut.4K.BluRay", 4)]
    [TestCase("1080p", null)]
    [TestCase("Theatrical", null)]
    [TestCase("Directors.Cut.1080p.2160p", null)]
    [TestCase("Directors.Cut.Theatrical.2160p", null)]
    [TestCase("Directors.Cut.4K.Remaster.1080p", 3)]
    public void only_positive_evidence_selects_a_cut_and_resolution(string suffix, int? expected)
    {
        var evidence = new MovieVersionEvidence("release", "The.Director.2020." + suffix);
        MovieVersionMatcher.Match(_movie, evidence).Version?.Id.Should().Be(expected);
        _movie.Versions.Reverse();
        MovieVersionMatcher.Match(_movie, evidence).Version?.Id.Should().Be(expected);
    }

    [Test]
    public void paused_specific_owner_never_falls_back_to_a_broader_version()
    {
        _movie.Versions.Add(new MovieVersion { Id = 5, Resolution = 2160 });
        _movie.Versions.Last(v => v.Cut != null).Monitored = false;
        var result = MovieVersionMatcher.Match(_movie, new MovieVersionEvidence("release", "Directors.Cut.2160p"));
        result.Version.Id.Should().Be(4);
        MovieVersionMatcher.IneligibleReason(_movie, result.Version).Should().Contain("paused");
        MovieVersionMatcher.Match(_movie, new MovieVersionEvidence("file", "2160p")).Version.Id.Should().Be(5);
    }

    [Test]
    public void independent_rules_require_review_until_a_strict_superset_matches()
    {
        _movie.Versions.Clear();
        _movie.Versions.Add(new MovieVersion { Id = 1, Presentation = "IMAX", Resolution = 2160 });
        _movie.Versions.Add(new MovieVersion { Id = 2, Remastered = true });
        var evidence = new MovieVersionEvidence("release", "IMAX.Remastered.2160p");
        MovieVersionMatcher.Match(_movie, evidence).Reason.Should().Contain("Ambiguous");
        _movie.Versions.Add(new MovieVersion { Id = 3, Presentation = "IMAX", Resolution = 2160, Remastered = true });
        MovieVersionMatcher.Match(_movie, evidence).Version.Id.Should().Be(3);
    }

    [Test]
    public void unknown_master_is_not_evidence_of_an_original_master()
    {
        _movie.Versions.Add(new MovieVersion { Id = 5, Remastered = false });
        MovieVersionMatcher.Match(_movie, new MovieVersionEvidence("release", "Bluray")).Version.Should().BeNull();
        MovieVersionMatcher.Match(_movie, new MovieVersionEvidence("release", "Original.Master")).Version.Id.Should().Be(5);
    }

    [Test]
    public void raw_evidence_must_agree_with_the_actual_quality_and_with_other_sources()
    {
        var remote = new RemoteMovie
        {
            Release = new ReleaseInfo { Title = "Theatrical.2160p" },
            ParsedMovieInfo = new ParsedMovieInfo { Quality = new QualityModel(Quality.Bluray1080p) }
        };
        MovieVersionMatcher.MatchRelease(_movie, remote).Version.Should().BeNull();

        var result = MovieVersionMatcher.Match(
            _movie,
            new MovieVersionEvidence("grab", "Theatrical.2160p"),
            new MovieVersionEvidence("media", null, 1080));
        result.Version.Should().BeNull();
        result.Reason.Should().Contain("grab").And.Contain("media");
    }
}
