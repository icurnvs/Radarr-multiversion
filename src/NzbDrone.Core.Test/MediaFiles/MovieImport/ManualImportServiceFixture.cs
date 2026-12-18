using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.MediaFiles.MovieImport.Aggregation;
using NzbDrone.Core.MediaFiles.MovieImport.Manual;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.MovieImport
{
    [TestFixture]
    public class ManualImportServiceFixture : CoreTest<ManualImportService>
    {
        private const string DownloadId = "CBC2F69F5B5B3E6B2E9C9C5C0E2A1A55";

        private ManualImportCommand GivenVersionImport()
        {
            var movie = new Movie
            {
                Id = 1,
                Path = @"C:\Test\Movies\Casablanca".AsOsAgnostic(),
                Versions = new List<MovieVersion>
                {
                    new MovieVersion { Id = 3, IsDefault = true, Revision = 1 },
                    new MovieVersion { Id = 5, Revision = 6 }
                }
            };
            Mocker.GetMock<IMovieService>().Setup(s => s.GetMovie(1)).Returns(movie);
            Mocker.GetMock<IMediaFileService>().Setup(s => s.GetFilesByMovie(1))
                .Returns(new List<MovieFile> { new MovieFile { Id = 19, MovieVersionId = 5, MovieId = 1 } });
            Mocker.GetMock<IAggregationService>().Setup(a => a.Augment(It.IsAny<LocalMovie>(), It.IsAny<DownloadClientItem>()))
                .Returns((LocalMovie local, DownloadClientItem _) => local);

            return new ManualImportCommand
            {
                Files = new List<ManualImportFile>
                {
                    new ManualImportFile
                    {
                        MovieId = movie.Id,
                        Path = @"C:\Test\Downloads\Casablanca.1942.1080p.mkv".AsOsAgnostic(),
                        MovieVersionId = 5,
                        MovieVersionRevision = 6,
                        ExpectedMovieFileId = 19,
                        Quality = new QualityModel(Quality.Bluray1080p)
                    }
                }
            };
        }

        [Test]
        public void should_fail_the_command_before_import_when_any_target_fails_preflight()
        {
            var command = GivenVersionImport();
            command.Files.Add(command.Files[0]);
            Mocker.GetMock<IVersionImportService>()
                .Setup(s => s.ValidateBatch(It.Is<IReadOnlyCollection<LocalMovie>>(items => items.Count == 2)))
                .Throws(new CommandFailedException("Duplicate target"));

            Assert.Throws<CommandFailedException>(() => Subject.Execute(command)).Message.Should().Contain("Duplicate target");
            Mocker.GetMock<IImportApprovedMovie>().VerifyNoOtherCalls();
        }

        [Test]
        public void should_report_a_version_conflict_found_after_preflight_to_the_command_caller()
        {
            var command = GivenVersionImport();
            Mocker.GetMock<IImportApprovedMovie>()
                .Setup(s => s.Import(It.IsAny<List<ImportDecision>>(), true, null, command.ImportMode))
                .Returns((List<ImportDecision> decisions, bool download, DownloadClientItem item, ImportMode mode) =>
                {
                    var decision = decisions.Single();
                    decision.LocalMovie.MovieVersionId.Should().Be(5);
                    decision.LocalMovie.MovieVersionRevision.Should().Be(6);
                    decision.LocalMovie.ExpectedMovieFileId.Should().Be(19);
                    decision.LocalMovie.VersionFile.Id.Should().Be(19);
                    return new List<ImportResult> { new ImportResult(decision, "File changed") };
                });

            Assert.Throws<CommandFailedException>(() => Subject.Execute(command)).Message.Should().Contain("File changed");
        }

        [Test]
        public void should_never_fall_back_to_the_default_when_replacement_intent_is_incomplete()
        {
            var command = GivenVersionImport();
            command.Files[0].MovieVersionId = null;

            Assert.Throws<CommandFailedException>(() => Subject.Execute(command));
            Mocker.GetMock<IImportApprovedMovie>().VerifyNoOtherCalls();
        }

        [Test]
        public void should_return_empty_list_when_download_is_not_tracked()
        {
            Mocker.GetMock<ITrackedDownloadService>()
                  .Setup(s => s.Find(DownloadId))
                  .Returns((TrackedDownload)null);

            Subject.GetMediaFiles(null, DownloadId, null, false).Should().BeEmpty();
        }

        [Test]
        public void should_return_empty_list_when_tracked_download_has_no_import_item()
        {
            Mocker.GetMock<ITrackedDownloadService>()
                  .Setup(s => s.Find(DownloadId))
                  .Returns(new TrackedDownload());

            Subject.GetMediaFiles(null, DownloadId, null, false).Should().BeEmpty();
        }

        [Test]
        public void should_use_output_path_of_import_item()
        {
            var outputPath = @"C:\Test\Downloads\Movie.Title.2022".AsOsAgnostic();

            Mocker.GetMock<ITrackedDownloadService>()
                  .Setup(s => s.Find(DownloadId))
                  .Returns(new TrackedDownload
                  {
                      ImportItem = new DownloadClientItem { OutputPath = new OsPath(outputPath) }
                  });

            Subject.GetMediaFiles(null, DownloadId, null, false).Should().BeEmpty();

            Mocker.GetMock<IDiskProvider>().Verify(v => v.FolderExists(outputPath), Times.Once());
        }
    }
}
