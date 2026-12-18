using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Extras;
using NzbDrone.Core.MediaFiles;

namespace NzbDrone.Core.Test.Extras;

[TestFixture]
public class VersionSidecarFixture
{
    private readonly MovieFile _theatrical = new() { Id = 1, RelativePath = "Film - Theatrical.mkv" };
    private readonly MovieFile _director = new() { Id = 2, RelativePath = "Film - Director.mkv" };

    [TestCase("Film - Director.en.forced.srt")]
    [TestCase("Film - DIRECTOR-poster.jpg")]
    [TestCase("Film - Director.nfo")]
    public void matches_only_the_corresponding_cut(string path)
    {
        VersionSidecar.FindOwner(new[] { _theatrical, _director }, path).Should().BeSameAs(_director);
    }

    [TestCase("poster.jpg")]
    [TestCase("Film - Directors.srt")]
    [TestCase("other/Film - Director.srt")]
    public void does_not_claim_shared_or_unrelated_files(string path)
    {
        VersionSidecar.FindOwner(new[] { _theatrical, _director }, path).Should().BeNull();
    }

    [Test]
    public void overlapping_stems_are_left_for_review()
    {
        var other = new MovieFile { Id = 3, RelativePath = "Film - Director.IMAX.mkv" };
        VersionSidecar.FindOwner(new[] { _director, other }, "Film - Director.IMAX.fr.srt").Should().BeNull();
    }
}
