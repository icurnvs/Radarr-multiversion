using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Queue;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.IndexerSearchTests;

[TestFixture]
public class MovieVersionSearchFixture : CoreTest<MovieSearchService>
{
    private Movie _movie;
    private List<int> _requested;
    private List<int?> _processed;
    private List<Queue.Queue> _queue;

    [SetUp]
    public void Setup()
    {
        _movie = new Movie { Id = 14, Title = "Example", Year = 2020, Monitored = true, MovieFileId = 50 };
        _queue = new List<Queue.Queue>();
        _requested = new List<int>();
        _processed = new List<int?>();
        foreach (var id in new[] { 1, 2, 3, 4 })
        {
            _movie.Versions.Add(new MovieVersion
            {
                Id = id,
                MovieId = 14,
                Revision = 9,
                Monitored = id != 4,
                MovieFileId = id == 1 ? 50 : null,
                QualityProfile = new QualityProfile { Id = id, UpgradeAllowed = true }
            });
        }

        Mocker.GetMock<IMovieService>().Setup(s => s.GetMovies(It.IsAny<IEnumerable<int>>())).Returns(new List<Movie> { _movie });
        Mocker.GetMock<IMovieService>().Setup(s => s.MoviesWithoutFiles(It.IsAny<PagingSpec<Movie>>()))
            .Returns(new PagingSpec<Movie> { Records = new List<Movie> { _movie } });
        Mocker.GetMock<IQueueService>().Setup(s => s.GetQueue()).Returns(_queue);
        Mocker.GetMock<ISearchForReleases>()
            .Setup(s => s.MovieSearch(_movie, It.IsAny<bool>(), false, It.IsAny<int?>(), It.IsAny<IReadOnlySet<int>>()))
            .Returns<Movie, bool, bool, int?, IReadOnlySet<int>>((movie, _, _, _, ids) =>
            {
                _requested.AddRange(ids);
                return Task.FromResult(movie.Versions.Select(v => new DownloadDecision(new RemoteMovie
                {
                    Movie = movie,
                    MovieVersionId = v.Id,
                    MovieVersionRevision = v.Revision
                })).ToList());
            });

        Mocker.GetMock<IProcessDownloadDecisions>()
            .Setup(s => s.ProcessDecisions(It.IsAny<List<DownloadDecision>>()))
            .Returns<List<DownloadDecision>>(decisions =>
            {
                _processed.AddRange(decisions.Select(d => d.RemoteMovie.MovieVersionId));
                return Task.FromResult(new ProcessedDecisions(decisions, new List<DownloadDecision>(), new List<DownloadDecision>()));
            });
    }

    [Test]
    public void wanted_selection_only_searches_the_selected_monitored_versions_on_this_movie()
    {
        Subject.Execute(new MoviesSearchCommand
        {
            Trigger = CommandTrigger.Manual,
            MovieIds = new List<int> { 14 },
            MovieVersionIds = new List<int> { 2, 2, 4, 99 }
        });

        _requested.Should().Equal(2);
        _processed.Should().Equal(2);
    }

    [Test]
    public void missing_search_finds_a_sibling_even_with_a_default_file_and_a_queued_download()
    {
        _queue.Add(new Queue.Queue { Movie = _movie, RemoteMovie = new RemoteMovie { MovieVersionId = 2 } });
        Subject.Execute(new MissingMoviesSearchCommand());
        _requested.Should().Equal(3);
        _processed.Should().Equal(3);
    }

    [TestCase(9, 1)]
    [TestCase(8, 0)]
    public void retry_is_limited_to_the_original_target_and_revision(int revision, int expected)
    {
        _queue.Add(new Queue.Queue { Movie = _movie, RemoteMovie = new RemoteMovie { MovieVersionId = 2 } });
        _queue.Add(new Queue.Queue
        {
            Movie = _movie,
            RemoteMovie = new RemoteMovie { MovieVersionId = 3 },
            TrackedDownloadState = TrackedDownloadState.FailedPending
        });
        Subject.Execute(new MoviesSearchCommand
        {
            Trigger = CommandTrigger.Manual,
            IsRetry = true,
            MovieIds = new List<int> { 14 },
            MovieVersionId = 3,
            MovieVersionRevision = revision
        });

        _requested.Should().Equal(Enumerable.Repeat(3, expected));
        _processed.Should().Equal(Enumerable.Repeat<int?>(3, expected));
    }

    [Test]
    public void command_queue_distinguishes_a_retry_from_a_fresh_search_even_with_null_version_fields()
    {
        var search = new MoviesSearchCommand { MovieIds = new List<int> { 14 } };
        var retry = new MoviesSearchCommand { MovieIds = new List<int> { 14 }, IsRetry = true };
        CommandEqualityComparer.Instance.Equals(search, retry).Should().BeFalse();
    }

    [Test]
    public void cutoff_search_checks_each_assigned_file_against_its_own_profile()
    {
        _movie.Versions[1].MovieFileId = 51;
        Mocker.GetMock<IMovieCutoffService>().Setup(s => s.MoviesWhereCutoffUnmet(It.IsAny<PagingSpec<Movie>>()))
            .Returns(new PagingSpec<Movie> { Records = new List<Movie> { _movie } });
        _movie.Versions[0].AssignedFile = new MovieFile { Id = 50, MovieId = 14, MovieVersionId = 1, Quality = new QualityModel(Quality.Bluray1080p) };
        _movie.Versions[1].AssignedFile = new MovieFile { Id = 51, MovieId = 14, MovieVersionId = 2, Quality = new QualityModel(Quality.WEBDL2160p) };
        _movie.Versions[1].QualityProfile.Items = Qualities.QualityFixture.GetDefaultQualities();
        _movie.Versions[1].QualityProfile.Cutoff = Quality.Bluray2160p.Id;
        Mocker.GetMock<IUpgradableSpecification>()
            .Setup(s => s.QualityCutoffNotMet(_movie.Versions[1].QualityProfile, It.Is<QualityModel>(q => q.Quality == Quality.WEBDL2160p), null))
            .Returns(true);

        Subject.Execute(new CutoffUnmetMoviesSearchCommand());
        _requested.Should().Equal(2);
        _processed.Should().Equal(2);
    }
}
