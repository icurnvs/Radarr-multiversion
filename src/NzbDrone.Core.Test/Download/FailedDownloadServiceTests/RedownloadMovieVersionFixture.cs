using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Queue;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Download.FailedDownloadServiceTests;

[TestFixture]
public class RedownloadMovieVersionFixture : CoreTest<RedownloadFailedDownloadService>
{
    private Movie _movie;
    private DownloadFailedEvent _failure;

    [SetUp]
    public void Setup()
    {
        _movie = new Movie { Id = 11, Monitored = true };
        _movie.Versions.Add(new MovieVersion { Id = 31, IsDefault = true, Revision = 1, MovieId = 11 });
        _movie.Versions.Add(new MovieVersion { Id = 32, MovieId = 11, Revision = 8, Cut = "Extended", Resolution = 2160 });
        _failure = new DownloadFailedEvent { MovieId = 11, MovieVersionId = 32, MovieVersionRevision = 8 };
        Mocker.GetMock<IConfigService>().SetupGet(c => c.AutoRedownloadFailed).Returns(true);
        Mocker.GetMock<IMovieService>().Setup(m => m.GetMovie(11)).Returns(_movie);
    }

    [Test]
    public void removes_only_the_matching_failed_snapshot_before_the_retry_can_see_it()
    {
        _failure.DownloadId = "abc";
        _failure.DownloadClientId = 8;
        _failure.TrackedDownload = new TrackedDownload { DownloadClient = 8 };
        var target = new RemoteMovie { Movie = _movie, MovieVersionId = 32, MovieVersionRevision = 8 };
        var sibling = new RemoteMovie { Movie = _movie, MovieVersionId = 31, MovieVersionRevision = 1 };
        var queue = new List<Queue.Queue>
        {
            new() { Id = 1, Movie = _movie, DownloadClientId = 9, DownloadId = "abc", RemoteMovie = target },
            new() { Id = 2, Movie = _movie, DownloadClientId = 8, DownloadId = "def", RemoteMovie = sibling },
            new() { Id = 3, Movie = _movie, DownloadClientId = 8, DownloadId = "abc", RemoteMovie = target, TrackedDownloadState = TrackedDownloadState.ImportPending }
        };
        Mocker.GetMock<IQueueService>().Setup(s => s.GetQueue()).Returns(queue);
        Mocker.GetMock<IQueueService>().Setup(s => s.Remove(It.IsAny<Queue.Queue>())).Callback<Queue.Queue>(item => queue.Remove(item));
        var queueAtSearch = new List<Queue.Queue>();
        Mocker.GetMock<IManageCommandQueue>()
            .Setup(q => q.Push(It.IsAny<MoviesSearchCommand>(), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()))
            .Callback(() => queueAtSearch.AddRange(queue));

        Subject.Handle(_failure);

        queueAtSearch.Should().HaveCount(2).And.OnlyContain(q => q.Id == 1 || q.Id == 2);
    }

    [Test]
    public void retries_only_the_failed_version_with_its_original_revision()
    {
        Subject.Handle(_failure);
        Mocker.GetMock<IManageCommandQueue>().Verify(q => q.Push(
            It.Is<MoviesSearchCommand>(c => c.MovieIds.Count == 1 && c.MovieIds[0] == 11 && c.MovieVersionId == 32 && c.MovieVersionRevision == 8 && c.IsRetry),
            CommandPriority.Normal,
            CommandTrigger.Unspecified),
            Times.Once());
    }

    [TestCase("deleted")]
    [TestCase("reassigned")]
    [TestCase("unmonitored")]
    [TestCase("paused")]
    [TestCase("requires-review")]
    [TestCase("legacy")]
    [TestCase("skip")]
    [TestCase("interactive")]
    public void cannot_retry_an_unsafe_or_disabled_target(string scenario)
    {
        switch (scenario)
        {
            case "deleted":
                _movie.Versions.RemoveAt(1);
                break;
            case "reassigned":
                _movie.Versions[1].Revision++;
                break;
            case "unmonitored":
                _movie.Monitored = false;
                break;
            case "paused":
                _movie.Versions[1].Monitored = false;
                break;
            case "requires-review":
                _movie.Versions[1].NeedsReview = true;
                break;
            case "legacy":
                _failure.MovieVersionId = null;
                _failure.MovieVersionRevision = null;
                break;
            case "skip":
                _failure.SkipRedownload = true;
                break;
            case "interactive":
                _failure.ReleaseSource = ReleaseSourceType.InteractiveSearch;
                break;
        }

        Subject.Handle(_failure);
        Mocker.GetMock<IManageCommandQueue>().Verify(q => q.Push(It.IsAny<MoviesSearchCommand>(), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()), Times.Never());
    }

    [Test]
    public void legacy_retry_requires_an_unrestricted_default_and_revalidation_on_execution()
    {
        _movie.Versions.RemoveAt(1);
        Subject.Handle(new DownloadFailedEvent { MovieId = 11 });
        Mocker.GetMock<IManageCommandQueue>().Verify(q => q.Push(
            It.Is<MoviesSearchCommand>(c => c.IsRetry && c.MovieVersionId == null && c.MovieVersionRevision == null),
            CommandPriority.Normal,
            CommandTrigger.Unspecified),
            Times.Once());
    }
}
