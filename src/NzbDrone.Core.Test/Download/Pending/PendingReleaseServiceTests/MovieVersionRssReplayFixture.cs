using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Download.Pending.PendingReleaseServiceTests;

[TestFixture]
public class MovieVersionRssReplayFixture : DbTest
{
    private IPendingReleaseRepository _pending;
    private PendingReleaseService _service;

    [SetUp]
    public void Setup()
    {
        _pending = Mocker.Resolve<PendingReleaseRepository>();
        Mocker.SetConstant(_pending);
        _service = Mocker.Resolve<PendingReleaseService>();
        Mocker.SetConstant<IPendingReleaseService>(_service);
        Mocker.GetMock<IIndexerStatusService>().Setup(s => s.GetBlockedProviders()).Returns([]);
    }

    private static DownloadDecision Decision(ReleaseInfo release, int versionId, int revision = 4)
    {
        return new DownloadDecision(new RemoteMovie
        {
            Movie = new Movie { Id = 5 },
            MovieVersionId = versionId,
            MovieVersionRevision = revision,
            Release = release,
            ParsedMovieInfo = new ParsedMovieInfo { MovieTitles = { "Movie" }, Quality = new QualityModel(Quality.Bluray2160p) }
        });
    }

    private List<ReleaseInfo> Sync(params ReleaseInfo[] incoming)
    {
        List<ReleaseInfo> evaluated = null;
        Mocker.GetMock<IFetchAndParseRss>().Setup(s => s.Fetch()).ReturnsAsync(incoming.ToList());
        Mocker.GetMock<IMakeDownloadDecision>().Setup(s => s.GetRssDecision(It.IsAny<List<ReleaseInfo>>(), false))
            .Callback<List<ReleaseInfo>, bool>((reports, pushed) => evaluated = reports)
            .Returns([]);
        Mocker.GetMock<IProcessDownloadDecisions>().Setup(s => s.ProcessDecisions(It.IsAny<List<DownloadDecision>>()))
            .ReturnsAsync(new ProcessedDecisions([], [], []));
        Mocker.Resolve<RssSyncService>().Execute(new RssSyncCommand());
        return evaluated;
    }

    [Test]
    public void a_batch_keeps_distinct_version_intents_and_never_demotes_a_duplicate_to_fallback()
    {
        var report = new ReleaseInfo { IndexerId = 7, Guid = "release-guid", Title = "Movie.2022.2160p" };
        var first = Decision(report, 31);
        _service.AddMany([
            Tuple.Create(first, PendingReleaseReason.Delay),
            Tuple.Create(first, PendingReleaseReason.Fallback),
            Tuple.Create(Decision(report, 32), PendingReleaseReason.DownloadClientUnavailable)
        ]);

        _pending.All().Should().HaveCount(2);
        var replay = Sync(report);
        replay.Should().HaveCount(2);
        replay.Single(r => r.PendingMovieVersionId == 31).PendingReleaseReason.Should().Be(PendingReleaseReason.Delay);
        replay.Single(r => r.PendingMovieVersionId == 32).PendingReleaseReason.Should().Be(PendingReleaseReason.DownloadClientUnavailable);
        report.PendingMovieVersionId.Should().BeNull();
    }

    [Test]
    public void a_delayed_empty_version_uses_its_profile_and_excludes_other_revisions_from_the_delay_clock()
    {
        var movie = new Movie { Id = 5, Monitored = true, QualityProfileId = 1, Title = "Movie" };
        movie.Versions.Add(new MovieVersion { Id = 31, MovieId = 5, Revision = 4, Resolution = 2160, QualityProfileId = 7, QualityProfile = new QualityProfile() });
        movie.Versions.Add(new MovieVersion { Id = 32, MovieId = 5, Revision = 7, Resolution = 1080 });
        Mocker.GetMock<IMovieService>().Setup(s => s.GetMovies(It.IsAny<IEnumerable<int>>())).Returns([movie]);
        var release = new ReleaseInfo { IndexerId = 7, Guid = "shared", Title = "Movie.2022.2160p" };
        _service.Add(Decision(release, 31, 3), PendingReleaseReason.Fallback);
        _service.Add(Decision(release, 31, 4), PendingReleaseReason.Delay);

        var oldest = _service.OldestPendingRelease(5, 31);
        oldest.MovieVersionRevision.Should().Be(4);
        oldest.Movie.QualityProfileId.Should().Be(7);
        _service.OldestPendingRelease(5, 32).Should().BeNull();
        _service.GetPendingRemoteMovies(5).Should().ContainSingle();
        Mocker.GetMock<IMediaFileService>().Verify(s => s.GetFilesByMovie(5), Times.Never());
    }

    [Test]
    public void stale_rejection_deletes_the_saved_row_even_if_the_parser_now_maps_to_another_version()
    {
        var original = new ReleaseInfo { IndexerId = 7, Guid = "release-guid", Title = "Movie.2022.2160p" };
        _service.Add(Decision(original, 31, 4), PendingReleaseReason.Delay);
        _service.Add(Decision(original, 31, 5), PendingReleaseReason.Delay);

        var stale = Sync(original).Single(r => r.PendingMovieVersionRevision == 4);
        var rejected = new DownloadDecision(new RemoteMovie { Release = stale, Movie = new Movie { Id = 9 }, MovieVersionId = 32 });
        _service.Handle(new RssSyncCompleteEvent(new ProcessedDecisions([], [], [rejected])));

        _pending.All().Should().ContainSingle().Which.MovieVersionRevision.Should().Be(5);
    }

    [Test]
    public void a_persisted_torrent_keeps_its_hash_and_original_intent_across_indexers()
    {
        var report = new TorrentInfo
        {
            DownloadProtocol = DownloadProtocol.Torrent,
            InfoHash = "1122abc",
            IndexerId = 1,
            Guid = "first",
            Title = "Movie.2022.Extended.2160p"
        };
        _service.Add(Decision(report, 31), PendingReleaseReason.Delay);
        var replay = Sync(new TorrentInfo { DownloadProtocol = DownloadProtocol.Torrent, InfoHash = "1122ABC", IndexerId = 2, Guid = "second" });

        replay.Should().ContainSingle().Which.PendingMovieVersionId.Should().Be(31);
        replay.Single().Should().BeOfType<TorrentInfo>().Which.InfoHash.Should().Be("1122abc");
    }

    [Test]
    public void missing_identifiers_do_not_merge_unrelated_titles()
    {
        var report = new ReleaseInfo { Title = "Movie.2022.Extended.2160p", PublishDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        _service.Add(Decision(report, 31), PendingReleaseReason.Delay);
        var other = new ReleaseInfo { Title = "Movie.2022.Theatrical.1080p", PublishDate = report.PublishDate };
        var replay = Sync(report, other);
        replay.Should().HaveCount(2);
        replay.Should().Contain(other);
        replay.Single(r => r.Title == report.Title).PendingMovieVersionId.Should().Be(31);
    }
}
