using System.Collections.Generic;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.History;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.Download.TrackedDownloads
{
    [TestFixture]
    public class TrackedDownloadAlreadyImportedFixture : CoreTest<TrackedDownloadAlreadyImported>
    {
        private Movie _movie;
        private TrackedDownload _trackedDownload;
        private List<MovieHistory> _historyItems;

        [SetUp]
        public void Setup()
        {
            _movie = Builder<Movie>.CreateNew().Build();

            var remoteMovie = Builder<RemoteMovie>.CreateNew()
                                                      .With(r => r.Movie = _movie)
                                                      .Build();

            var downloadItem = Builder<DownloadClientItem>.CreateNew()
                                                         .With(i => i.MovieVersionId = null)
                                                         .With(i => i.MovieVersionRevision = null)
                                                         .With(i => i.GrabbedMovieId = null)
                                                         .Build();

            _trackedDownload = Builder<TrackedDownload>.CreateNew()
                                                       .With(t => t.RemoteMovie = remoteMovie)
                                                       .With(t => t.DownloadItem = downloadItem)
                                                       .Build();

            _historyItems = new List<MovieHistory>();
        }

        public void GivenHistoryForMovie(Movie movie, params MovieHistoryEventType[] eventTypes)
        {
            foreach (var eventType in eventTypes)
            {
                _historyItems.Add(
                    Builder<MovieHistory>.CreateNew()
                                            .With(h => h.MovieVersionId = null)
                                            .With(h => h.MovieVersionRevision = null)
                                            .With(h => h.MovieId = movie.Id)
                                            .With(h => h.EventType = eventType)
                                            .Build());
            }
        }

        [Test]
        public void should_only_accept_a_receipt_for_the_exact_client_version_revision_and_source()
        {
            var item = _trackedDownload.DownloadItem;
            item.DownloadClientInfo = new DownloadClientItemClientInfo { Id = 3 };
            item.MovieVersionId = 8;
            item.MovieVersionRevision = 2;
            item.OutputPath = new OsPath(@"C:\Test\Downloads\Movie".AsOsAgnostic());
            _movie.Versions.Add(new MovieVersion { Id = 8, Revision = 3 });
            _movie.Versions.Add(new MovieVersion { Id = 9, Revision = 2 });
            var receipt = new MovieHistory
            {
                EventType = MovieHistoryEventType.DownloadFolderImported,
                MovieId = _movie.Id,
                DownloadId = item.DownloadId,
                MovieVersionId = 8,
                MovieVersionRevision = 2
            };
            receipt.Data[MovieHistory.DOWNLOAD_CLIENT_ID] = "3";
            receipt.Data["droppedPath"] = @"C:\Test\Downloads\Movie\Feature.mkv".AsOsAgnostic();
            _historyItems.Add(receipt);

            Subject.IsImported(_trackedDownload, _historyItems).Should().BeTrue();
            receipt.MovieVersionId = 9;
            Subject.IsImported(_trackedDownload, _historyItems).Should().BeFalse();
            receipt.MovieVersionId = 8;
            receipt.MovieVersionRevision = 1;
            Subject.IsImported(_trackedDownload, _historyItems).Should().BeFalse();
            receipt.MovieVersionRevision = 2;
            receipt.Data[MovieHistory.DOWNLOAD_CLIENT_ID] = "19";
            Subject.IsImported(_trackedDownload, _historyItems).Should().BeFalse();
            receipt.Data[MovieHistory.DOWNLOAD_CLIENT_ID] = "3";
            receipt.Data["droppedPath"] = @"C:\Test\Downloads\Other\Feature.mkv".AsOsAgnostic();
            Subject.IsImported(_trackedDownload, _historyItems).Should().BeFalse();
        }

        [Test]
        public void should_return_false_if_there_is_no_history()
        {
            Subject.IsImported(_trackedDownload, _historyItems)
                   .Should()
                   .BeFalse();
        }

        [Test]
        public void should_return_false_if_single_movie_download_is_not_imported()
        {
            GivenHistoryForMovie(_movie, MovieHistoryEventType.Grabbed);

            Subject.IsImported(_trackedDownload, _historyItems)
                   .Should()
                   .BeFalse();
        }

        [Test]
        public void should_return_true_if_single_movie_download_is_imported()
        {
            GivenHistoryForMovie(_movie, MovieHistoryEventType.DownloadFolderImported, MovieHistoryEventType.Grabbed);

            Subject.IsImported(_trackedDownload, _historyItems)
                   .Should()
                   .BeTrue();
        }
    }
}
