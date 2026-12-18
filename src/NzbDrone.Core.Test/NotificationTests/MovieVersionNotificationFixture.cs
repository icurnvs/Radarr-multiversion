using System.Collections.Specialized;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Test.NotificationTests;

[TestFixture]
public class MovieVersionNotificationFixture
{
    private Movie _movie;

    [SetUp]
    public void Setup()
    {
        _movie = new Movie();
        _movie.Versions.Add(new MovieVersion
        {
            Id = 17,
            Revision = 4,
            Label = "Director UHD",
            Cut = "Director's Cut",
            Resolution = 2160,
            Remastered = false,
            QualityProfileId = 3
        });
    }

    [Test]
    public void grab_and_import_describe_the_same_version_to_scripts()
    {
        var grab = new GrabMessage { Movie = _movie, RemoteMovie = new RemoteMovie { MovieVersionId = 17, MovieVersionRevision = 4 } };
        var import = new DownloadMessage { Movie = _movie, MovieFile = new MovieFile { MovieVersionId = 17 } };
        grab.MovieVersion.Should().BeEquivalentTo(import.MovieVersion);
        var variables = new StringDictionary();
        import.MovieVersion.AddTo(variables);
        variables["Radarr_MovieVersion_Id"].Should().Be("17");
        variables["Radarr_MovieVersion_Label"].Should().Be(_movie.Versions.Single().Label);
        variables["Radarr_MovieVersion_Resolution"].Should().Be("2160");
        variables["Radarr_MovieVersion_Remastered"].Should().Be("False");
        variables["Radarr_MovieVersion_Presentation"].Should().BeEmpty();
        variables["Radarr_MovieVersion_QualityProfileId"].Should().Be("3");
    }

    [Test]
    public void stale_download_keeps_its_label_without_borrowing_changed_criteria()
    {
        var target = MovieVersionInfo.From(_movie, 17, 2, "Theatrical HD");
        target.Label.Should().Be("Theatrical HD");
        target.Revision.Should().Be(2);
        target.Resolution.Should().BeNull();
        target.QualityProfileId.Should().BeNull();
        target.Cut.Should().BeNull();
    }

    [Test]
    public void untargeted_events_do_not_claim_a_version()
    {
        new GrabMessage { Movie = _movie }.MovieVersion.Should().BeNull();
        new DownloadMessage { Movie = _movie }.MovieVersion.Should().BeNull();
    }
}
