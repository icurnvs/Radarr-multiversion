using System;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.History;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Download.DownloadHistoryTests;

[TestFixture]
public class MovieVersionDownloadHistoryFixture : DbTest
{
    private const string DownloadId = "shared-client-identifier";
    private const string OriginalTitle = "Test.Movie.2006.Directors.Cut.2160p.BluRay";
    private HistoryService _history;
    private DownloadHistoryService _downloads;
    private Movie _movie;

    [SetUp]
    public void Setup()
    {
        Mocker.SetConstant<IHistoryRepository>(Mocker.Resolve<HistoryRepository>());
        Mocker.SetConstant<IDownloadHistoryRepository>(Mocker.Resolve<DownloadHistoryRepository>());
        _history = Mocker.Resolve<HistoryService>();
        Mocker.SetConstant<IHistoryService>(_history);
        _downloads = Mocker.Resolve<DownloadHistoryService>();
        Mocker.SetConstant<IDownloadHistoryService>(_downloads);
        _movie = new Movie { Id = 9, Monitored = true, QualityProfileId = 1 };
        _movie.Versions.Add(new MovieVersion { Id = 31, MovieId = 9, Revision = 2, QualityProfileId = 3, Label = "Director UHD" });
        _movie.Versions.Add(new MovieVersion { Id = 32, MovieId = 9, Revision = 4, QualityProfileId = 6, Label = "Theatrical HD" });
        Mocker.GetMock<IParsingService>()
            .Setup(s => s.Map(It.IsAny<ParsedMovieInfo>(), _movie.Id))
            .Returns((ParsedMovieInfo info, int id) => new RemoteMovie { ParsedMovieInfo = info, Movie = _movie });
    }

    private void Grab(int clientId, MovieVersion version, string title)
    {
        var remote = new RemoteMovie
        {
            Movie = _movie,
            MovieVersionId = version.Id,
            MovieVersionRevision = version.Revision,
            MovieVersionLabel = version.Label,
            ParsedMovieInfo = new ParsedMovieInfo { Quality = new QualityModel(Quality.Bluray2160p) },
            Release = new ReleaseInfo { Title = title, PublishDate = DateTime.UtcNow, DownloadProtocol = DownloadProtocol.Usenet }
        };
        var grabbed = new MovieGrabbedEvent(remote) { DownloadClientId = clientId, DownloadId = DownloadId };
        remote.Release.Title = "Different client label";
        remote.MovieVersionId = null;
        _history.Handle(grabbed);
        _downloads.Handle(grabbed);
    }

    private static TrackedDownload Track(TrackedDownloadService service, int clientId)
    {
        return service.TrackDownload(new DownloadClientDefinition { Id = clientId }, new DownloadClientItem
        {
            DownloadId = DownloadId,
            DownloadClientInfo = new DownloadClientItemClientInfo { Id = clientId, Name = "Client" },
            Title = "Renamed by client"
        });
    }

    [Test]
    public void fresh_tracker_restores_original_client_target_title_and_profile_then_isolates_an_ignored_download()
    {
        Grab(1, _movie.Versions[0], OriginalTitle);
        Grab(2, _movie.Versions[1], "Test.Movie.2006.Theatrical.1080p.BluRay");
        var tracker = Mocker.Resolve<TrackedDownloadService>();
        var uhd = Track(tracker, 1);
        var hd = Track(tracker, 2);

        uhd.DownloadItem.OriginalReleaseTitle.Should().Be(OriginalTitle);
        uhd.DownloadItem.MovieVersionRevision.Should().Be(2);
        uhd.RemoteMovie.MovieVersionId.Should().Be(31);
        uhd.RemoteMovie.Movie.QualityProfileId.Should().Be(3);
        hd.RemoteMovie.Movie.QualityProfileId.Should().Be(6);
        _movie.QualityProfileId.Should().Be(1);
        tracker.Find(DownloadId).Should().BeNull();
        tracker.Find(DownloadId, 2).Should().BeSameAs(hd);
        tracker.UpdateTrackable([hd]);
        uhd.IsTrackable.Should().BeFalse();
        hd.IsTrackable.Should().BeTrue();

        DownloadIgnoredEvent ignored = null;
        Mocker.GetMock<IEventAggregator>()
            .Setup(e => e.PublishEvent(It.IsAny<DownloadIgnoredEvent>()))
            .Callback<DownloadIgnoredEvent>(e => ignored = e);
        Mocker.Resolve<IgnoredDownloadService>().IgnoreDownload(uhd).Should().BeTrue();
        _downloads.Handle(ignored);
        _history.Handle(ignored);

        _downloads.GetLatestDownloadHistoryItem(DownloadId, 1).MovieVersionId.Should().Be(31);
        _downloads.GetLatestDownloadHistoryItem(DownloadId, 1).EventType.Should().Be(DownloadHistoryEventType.DownloadIgnored);
        _downloads.GetLatestDownloadHistoryItem(DownloadId, 2).EventType.Should().Be(DownloadHistoryEventType.DownloadGrabbed);
        _history.FindByDownloadId(DownloadId).ForDownloadClient(1).Should().HaveCount(2)
            .And.OnlyContain(h => h.MovieVersionId == 31 && h.MovieVersionRevision == 2 && h.SourceTitle == OriginalTitle);
        tracker.StopTracking(DownloadId, 1);
        tracker.Find(DownloadId).Should().BeSameAs(hd);
    }

    [Test]
    public void failure_preserves_original_target_after_removal_and_does_not_use_another_clients_grab()
    {
        Grab(1, _movie.Versions[0], OriginalTitle);
        Grab(2, _movie.Versions[1], "Test.Movie.2006.Theatrical.1080p.BluRay");
        _movie.Versions.RemoveAt(0);
        var tracker = Mocker.Resolve<TrackedDownloadService>();
        var tracked = Track(tracker, 1);
        tracked.Status.Should().Be(TrackedDownloadStatus.Warning);
        tracked.State = TrackedDownloadState.ImportBlocked;
        Track(tracker, 1).DownloadItem.MovieVersionId.Should().Be(31);

        DownloadFailedEvent failed = null;
        Mocker.GetMock<IEventAggregator>()
            .Setup(e => e.PublishEvent(It.IsAny<DownloadFailedEvent>()))
            .Callback<DownloadFailedEvent>(e => failed = e);
        tracked.State = TrackedDownloadState.FailedPending;
        Mocker.Resolve<FailedDownloadService>().ProcessFailed(tracked);
        failed.MovieVersionId.Should().Be(31);
        failed.MovieVersionRevision.Should().Be(2);
        failed.MovieVersionLabel.Should().Be("Director UHD");
        _history.Handle(failed);
        _downloads.Handle(failed);
        _history.FindByDownloadId(DownloadId).ForDownloadClient(1).Single(h => h.EventType == MovieHistoryEventType.DownloadFailed)
            .MovieVersionId.Should().Be(31);
        _downloads.GetLatestDownloadHistoryItem(DownloadId, 1).MovieVersionId.Should().Be(31);
        _downloads.GetLatestDownloadHistoryItem(DownloadId, 2).MovieVersionId.Should().Be(32);
    }

    [Test]
    public void replacement_import_item_retains_the_original_identity_after_a_client_refresh()
    {
        Grab(1, _movie.Versions[0], OriginalTitle);
        var tracker = Mocker.Resolve<TrackedDownloadService>();
        var tracked = Track(tracker, 1);
        tracked.State = TrackedDownloadState.ImportPending;
        var refreshed = Track(tracker, 1);

        var client = new Mock<IDownloadClient>();
        client.Setup(c => c.GetImportItem(refreshed.DownloadItem, null)).Returns(new DownloadClientItem { Title = "Client file" });
        Mocker.GetMock<IProvideDownloadClient>().Setup(p => p.Get(1)).Returns(client.Object);

        var import = Mocker.Resolve<ProvideImportItemService>().ProvideImportItem(refreshed.DownloadItem, null);
        import.Title.Should().Be("Client file");
        import.DownloadId.Should().Be(DownloadId);
        import.DownloadClientInfo.Id.Should().Be(1);
        import.MovieVersionId.Should().Be(31);
        import.MovieVersionRevision.Should().Be(2);
        import.OriginalReleaseTitle.Should().Be(OriginalTitle);
    }

    [Test]
    public void completing_one_download_does_not_complete_a_different_clients_download_with_the_same_id()
    {
        Grab(1, _movie.Versions[0], OriginalTitle);
        Grab(2, _movie.Versions[1], "Test.Movie.2006.Theatrical.1080p.BluRay");
        var tracked = Track(Mocker.Resolve<TrackedDownloadService>(), 1);
        _downloads.Handle(new DownloadCompletedEvent(tracked, _movie.Id));

        _downloads.DownloadAlreadyImported(DownloadId, 1).Should().BeTrue();
        _downloads.DownloadAlreadyImported(DownloadId, 2).Should().BeFalse();
        _downloads.GetLatestDownloadHistoryItem(DownloadId, 1).MovieVersionLabel.Should().Be("Director UHD");
        _downloads.GetLatestGrab(DownloadId, 2).MovieVersionId.Should().Be(32);
    }
}
