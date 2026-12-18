using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using Radarr.Api.V3.Indexers;
using Radarr.Api.V3.Queue;
using Radarr.Http.REST;

namespace NzbDrone.Api.Test.v3.Indexers;

[TestFixture]
public class MovieVersionReleaseFixture
{
    private Movie _movie;
    private ReleaseController _controller;
    private Mock<ISearchForReleases> _search;
    private Mock<IMakeDownloadDecision> _decisions;
    private Mock<IDownloadService> _download;
    private Mock<IQualityProfileService> _profiles;

    [SetUp]
    public void SetUp()
    {
        _movie = new Movie
        {
            Id = 12,
            Title = "Sample",
            Monitored = true,
            QualityProfile = new QualityProfile
            {
                Items = new List<QualityProfileQualityItem> { new() { Quality = Quality.Bluray1080p, Allowed = true } }
            },
            Versions = new List<MovieVersion>
            {
                new() { Id = 21, MovieId = 12, Label = "Theatrical", Revision = 2, IsDefault = true },
                new() { Id = 22, MovieId = 12, Label = "IMAX", Revision = 2 }
            }
        };
        var movies = new Mock<IMovieService>();
        movies.Setup(m => m.GetMovie(12)).Returns(_movie);
        var history = new Mock<IHistoryService>();
        history.Setup(h => h.FindByMovieId(12)).Returns(new List<MovieHistory>());
        var priority = new Mock<IPrioritizeDownloadDecision>();
        priority.Setup(p => p.PrioritizeDecisionsForMovies(It.IsAny<List<DownloadDecision>>()))
            .Returns((List<DownloadDecision> decisions) => decisions);
        _profiles = new Mock<IQualityProfileService>();
        _profiles.Setup(p => p.GetDefaultProfile(string.Empty, null, It.IsAny<Quality[]>())).Returns(_movie.QualityProfile);
        _search = new Mock<ISearchForReleases>();
        _decisions = new Mock<IMakeDownloadDecision>();
        _download = new Mock<IDownloadService>();
        _controller = new ReleaseController(null,
            _search.Object,
            _decisions.Object,
            priority.Object,
            _download.Object,
            movies.Object,
            history.Object,
            new CacheManager(),
            _profiles.Object,
            LogManager.GetCurrentClassLogger());
    }

    [Test]
    public async Task same_guid_for_two_versions_cannot_overwrite_the_selected_report()
    {
        var first = Decision(21);
        var second = Decision(22);
        var selected = await Search(first);
        await Search(second);
        selected.MovieVersionLabel.Should().Be("Theatrical");
        selected.MovieVersionMatchReason.Should().Be("matched");
        selected.DownloadClientId = 7;
        await _controller.DownloadRelease(selected);

        _download.Verify(d => d.DownloadReport(first.RemoteMovie, 7), Times.Once);
        _download.VerifyNoOtherCalls();
    }

    [Test]
    public async Task stale_redirected_or_rejected_selections_cannot_be_grabbed()
    {
        var selected = await Search(Decision(22));
        selected.MovieId = 99;
        await AssertConflict(selected);
        selected.MovieId = 12;
        selected.ShouldOverride = true;
        await AssertConflict(selected);
        selected.ShouldOverride = false;
        var denied = await Search(Decision(21, true));
        await AssertConflict(denied);
        _movie.Versions.Last().Revision++;
        await AssertConflict(selected);
        _download.VerifyNoOtherCalls();
    }

    [Test]
    public void pushed_release_can_choose_a_later_eligible_decision_and_preserves_the_client()
    {
        var rejected = Decision(21, true);
        var winner = Decision(22);
        _decisions.Setup(d => d.GetRssDecision(It.IsAny<List<ReleaseInfo>>(), true))
            .Returns(new List<DownloadDecision> { rejected, winner });
        var processor = new Mock<IProcessDownloadDecisions>();
        var controller = new ReleasePushController(_decisions.Object, processor.Object, null, null, _profiles.Object, LogManager.GetCurrentClassLogger())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        var request = new ReleaseResource
        {
            Title = "Sample.2020.IMAX.1080p",
            DownloadUrl = "https://example.invalid/sample.nzb",
            PublishDate = DateTime.UtcNow,
            Protocol = DownloadProtocol.Usenet,
            DownloadClientId = 7
        };

        var result = (Ok<List<ReleaseResource>>)controller.Create(request).Result;
        result.Value.Should().HaveCount(2);
        processor.Verify(p => p.ProcessDecision(winner, 7), Times.Once);
        request.MovieVersionId = 21;
        request.MovieVersionRevision = 2;
        var excluded = (Ok<List<ReleaseResource>>)controller.Create(request).Result;
        excluded.Value.Single().Rejected.Should().BeTrue();
        processor.VerifyNoOtherCalls();
    }

    [Test]
    public async Task bulk_grab_checks_all_pending_ids_and_submits_each_once()
    {
        var pending = new Mock<IPendingReleaseService>();
        var remote = Decision(22).RemoteMovie;
        pending.Setup(p => p.FindPendingQueueItem(11)).Returns(new NzbDrone.Core.Queue.Queue { Id = 11, RemoteMovie = remote });
        var controller = new QueueActionController(pending.Object, _download.Object);
        var selection = new QueueBulkResource { Ids = new List<int> { 11, 12 } };

        Func<Task> stale = () => controller.Grab(selection);
        await stale.Should().ThrowAsync<NotFoundException>();
        _download.VerifyNoOtherCalls();

        selection.Ids = new List<int> { 11, 11 };
        await controller.Grab(selection);
        _download.Verify(d => d.DownloadReport(remote, null), Times.Once);
        _download.VerifyNoOtherCalls();
    }

    private DownloadDecision Decision(int versionId, bool rejected = false)
    {
        var version = _movie.Versions.Single(v => v.Id == versionId);
        var remote = new RemoteMovie
        {
            Movie = _movie,
            MovieVersionId = version.Id,
            MovieVersionRevision = version.Revision,
            MovieVersionLabel = version.Label,
            MovieVersionMatchReason = rejected ? "wrong version" : "matched",
            DownloadAllowed = !rejected,
            Release = new ReleaseInfo { IndexerId = 6, Guid = "same-guid", Title = "Sample.2020.1080p" },
            ParsedMovieInfo = new ParsedMovieInfo { Quality = new QualityModel(Quality.Bluray1080p) }
        };
        return rejected
            ? new DownloadDecision(remote, new DownloadRejection(DownloadRejectionReason.MovieVersionRequired, "wrong version"))
            : new DownloadDecision(remote);
    }

    private async Task<ReleaseResource> Search(DownloadDecision decision)
    {
        var id = decision.RemoteMovie.MovieVersionId;
        _search.Setup(s => s.MovieSearch(12, true, true, id)).ReturnsAsync(new List<DownloadDecision> { decision });
        var response = await _controller.GetReleases(12, id, 2);
        return ((Ok<List<ReleaseResource>>)response.Result).Value.Single();
    }

    private async Task AssertConflict(ReleaseResource resource)
    {
        Func<Task> action = () => _controller.DownloadRelease(resource);
        var exception = await action.Should().ThrowAsync<NzbDroneClientException>();
        exception.Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}
