using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Extras.Metadata.Files;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.Extras.Subtitles;
using NzbDrone.Core.History;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles;

[TestFixture]
public class VersionImportServiceFixture : CoreTest<VersionImportService>
{
    private string _root;
    private Movie _movie;
    private List<MovieFile> _files;
    private LocalMovie _candidate;
    private string _destination;

    [SetUp]
    public void SetUpLibrary()
    {
        _root = Directory.CreateTempSubdirectory("radarr-versions-").FullName;
        _movie = new Movie { Id = 12, Path = Path.Combine(_root, "Movie") };
        Directory.CreateDirectory(_movie.Path);
        _files = new List<MovieFile>();

        foreach (var id in Enumerable.Range(1, 4))
        {
            var version = new MovieVersion
            {
                Id = id,
                MovieId = _movie.Id,
                Revision = 3,
                Resolution = id % 2 == 0 ? 2160 : 1080,
                QualityProfileId = (id % 2) + 1,
                Cut = id > 2 ? "Director's Cut" : "Theatrical",
                Label = $"Version {id}"
            };
            _movie.Versions.Add(version);
            var file = new MovieFile { Id = 10 + id, MovieId = _movie.Id, RelativePath = $"{id}.mkv", MovieVersionId = id };
            _files.Add(file);
            File.WriteAllText(Path.Combine(_movie.Path, file.RelativePath), $"Original {id}");
        }

        _destination = Path.Combine(_movie.Path, "4.mkv");
        _candidate = new LocalMovie
        {
            Movie = _movie,
            MovieVersionId = 4,
            MovieVersionRevision = 3,
            ExpectedMovieFileId = 14,
            Path = Path.Combine(_root, "New.mkv"),
            Quality = new QualityModel(Quality.Bluray2160p)
        };
        File.WriteAllText(_candidate.Path, "Replacement");

        Mocker.GetMock<IAppFolderInfo>().SetupGet(f => f.AppDataFolder).Returns(_root);
        Mocker.GetMock<IMovieRepository>().Setup(r => r.Get(_movie.Id)).Returns(_movie);
        Mocker.GetMock<IMovieRepository>().Setup(r => r.AllMoviePaths()).Returns(new Dictionary<int, string> { [_movie.Id] = _movie.Path });
        Mocker.GetMock<IMediaFileService>().Setup(r => r.GetFilesByMovie(_movie.Id)).Returns(_files);
        Mocker.GetMock<ISubtitleFileService>().Setup(s => s.GetFilesByMovieFile(14)).Returns(new List<SubtitleFile>());
        Mocker.GetMock<IMetadataFileService>().Setup(s => s.GetFilesByMovieFile(14)).Returns(new List<MetadataFile>());
        Mocker.GetMock<IOtherExtraFileService>().Setup(s => s.GetFilesByMovieFile(14)).Returns(new List<OtherExtraFile>());
        Mocker.GetMock<IHistoryService>().Setup(s => s.CreateImportHistory(It.IsAny<MovieFileImportedEvent>()))
            .Returns((MovieFileImportedEvent e) => new MovieHistory { MovieId = e.ImportedMovie.MovieId, MovieVersionId = e.MovieVersionId });
        Mocker.GetMock<IBuildFileNames>()
            .Setup(b => b.BuildFileName(_movie, It.IsAny<MovieFile>(), null, It.IsAny<List<CustomFormat>>()))
            .Returns("4");
        Mocker.GetMock<IBuildFileNames>().Setup(b => b.BuildFilePath(_movie, "4", ".mkv")).Returns(() => _destination);
        Mocker.GetMock<IDiskTransferService>()
            .Setup(d => d.TransferFile(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TransferMode>(), false))
            .Returns((string from, string to, TransferMode mode, bool overwrite) =>
            {
                File.Copy(from, to);
                return TransferMode.Copy;
            });
        Mocker.GetMock<IRecycleBinProvider>().Setup(r => r.DeleteFile(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string path, string folder) =>
            {
                File.ReadAllText(path).Should().Be("Original 4");
                File.Delete(path);
                return path;
            });
    }

    [TearDown]
    public void RemoveTemporaryLibrary()
    {
        Directory.Delete(_root, true);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void should_replace_only_the_selected_cut_and_resolution(bool copy)
    {
        Mocker.GetMock<IMediaFileService>().Setup(m => m.Replace(It.IsAny<MovieFile>(), _files[3], 3, It.IsAny<MovieHistory>()))
            .Returns((MovieFile incoming, MovieFile old, int revision, MovieHistory history) =>
            {
                File.ReadAllText(_destination).Should().Be("Replacement");
                File.Exists(_candidate.Path).Should().BeTrue();
                incoming.MovieVersionId.Should().Be(4);
                history.MovieId.Should().Be(_movie.Id);
                history.MovieVersionId.Should().Be(4);
                incoming.Id = 42;
                _files[3] = incoming;
                return incoming;
            });

        var result = Subject.Import(_candidate.ToMovieFile(), _candidate, copy);

        result.OldFiles.Single().MovieFile.Id.Should().Be(14);
        result.MovieFile.Id.Should().Be(42);
        File.Exists(_candidate.Path).Should().Be(copy);
        File.ReadAllText(_destination).Should().Be("Replacement");
        AssertSiblingsIntact();
        Directory.GetFiles(_movie.Path).Should().HaveCount(4);
    }

    [Test]
    public void should_register_an_untracked_in_place_file_with_history_for_the_selected_version()
    {
        _files.RemoveAt(3);
        _candidate.Path = _destination;
        _candidate.ExistingFile = true;
        _candidate.ExpectedMovieFileId = 0;
        Mocker.GetMock<IMediaFileService>().Setup(m => m.Replace(It.IsAny<MovieFile>(), null, 3, It.IsAny<MovieHistory>()))
            .Returns((MovieFile incoming, MovieFile old, int revision, MovieHistory history) =>
            {
                history.MovieVersionId.Should().Be(4);
                history.EventType.Should().Be(MovieHistoryEventType.MovieFolderImported);
                incoming.Id = 42;
                return incoming;
            });

        var result = Subject.Import(_candidate.ToMovieFile(), _candidate, false);

        result.MovieFile.Id.Should().Be(42);
        result.MovieFile.RelativePath.Should().Be("4.mkv");
        File.ReadAllText(_destination).Should().Be("Original 4");
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
        Mocker.GetMock<IRecycleBinProvider>().VerifyNoOtherCalls();
        AssertSiblingsIntact();
    }

    [Test]
    public void should_restore_the_original_if_commit_fails()
    {
        Mocker.GetMock<IMediaFileService>().Setup(m => m.Replace(It.IsAny<MovieFile>(), It.IsAny<MovieFile>(), 3, It.IsAny<MovieHistory>()))
            .Throws(new InvalidOperationException("Simulated commit failure"));

        Assert.Throws<InvalidOperationException>(() => Subject.Import(_candidate.ToMovieFile(), _candidate, false));

        File.ReadAllText(_destination).Should().Be("Original 4");
        File.ReadAllText(_candidate.Path).Should().Be("Replacement");
        AssertSiblingsIntact();
        Directory.GetFiles(_movie.Path).Should().HaveCount(4);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void should_recover_an_interrupted_swap_using_the_database_assignment(bool committed)
    {
        var incoming = _candidate.ToMovieFile();
        var journal = VersionImportJournal.Begin(Path.Combine(_root, "version-imports", "12.json"), incoming, _destination, _files[3]);
        File.Copy(_candidate.Path, journal.StagingPath);
        journal.Install();
        if (committed)
        {
            incoming.Id = 42;
            incoming.RelativePath = "4.mkv";
            _files[3] = incoming;
        }

        Subject.Handle(new ApplicationStartedEvent());
        Subject.Recover(_movie);

        File.ReadAllText(_destination).Should().Be(committed ? "Replacement" : "Original 4");
        File.ReadAllText(_candidate.Path).Should().Be("Replacement");
        Directory.GetFiles(_movie.Path).Should().HaveCount(4);
        AssertSiblingsIntact();
    }

    [TestCase(2, 14)]
    [TestCase(3, 0)]
    [TestCase(3, 12)]
    [TestCase(3, null)]
    public void should_reject_stale_or_incomplete_replacement_intent(int revision, int? expected)
    {
        _candidate.MovieVersionRevision = revision;
        _candidate.ExpectedMovieFileId = expected;
        Assert.Throws<CommandFailedException>(() => Subject.ValidateBatch(new[] { _candidate }));
        File.ReadAllText(_destination).Should().Be("Original 4");
        AssertSiblingsIntact();
    }

    [Test]
    public void should_reject_a_destination_owned_by_a_sibling()
    {
        _destination = Path.Combine(_movie.Path, "2.mkv");
        Assert.Throws<CommandFailedException>(() => Subject.Import(_candidate.ToMovieFile(), _candidate, false));
        AssertSiblingsIntact();
    }

    [Test]
    public void should_reject_duplicate_targets_before_any_transfer()
    {
        var competing = new LocalMovie { Movie = _movie, Path = Path.Combine(_root, "Other.mkv"), MovieVersionId = 4 };
        Assert.Throws<CommandFailedException>(() => Subject.ValidateBatch(new[] { _candidate, competing }));
        File.ReadAllText(_destination).Should().Be("Original 4");
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
    }

    [TestCase("4.en.srt")]
    [TestCase("4-poster.jpg")]
    [TestCase("4.nfo")]
    [TestCase("4.MP4")]
    public void should_reject_unowned_extras_at_the_destination_before_any_transfer(string relativePath)
    {
        var path = Path.Combine(_movie.Path, relativePath);
        File.WriteAllText(path, "Unrelated");
        Assert.Throws<CommandFailedException>(() => Subject.ValidateBatch(new[] { _candidate }));
        File.ReadAllText(path).Should().Be("Unrelated");
        File.ReadAllText(_destination).Should().Be("Original 4");
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
    }

    [Test]
    public void should_allow_the_original_files_owned_subtitles_at_the_same_stem()
    {
        var subtitle = new SubtitleFile { MovieId = _movie.Id, MovieFileId = 14, RelativePath = "4.en.srt" };
        File.WriteAllText(Path.Combine(_movie.Path, subtitle.RelativePath), "Original English");
        Mocker.GetMock<ISubtitleFileService>().Setup(s => s.GetFilesByMovieFile(14)).Returns(new List<SubtitleFile> { subtitle });

        Subject.ValidateBatch(new[] { _candidate });

        File.ReadAllText(Path.Combine(_movie.Path, subtitle.RelativePath)).Should().Be("Original English");
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
    }

    [Test]
    public void should_reject_the_same_source_for_different_versions()
    {
        var competing = new LocalMovie { Movie = _movie, Path = _candidate.Path, MovieVersionId = 2 };
        Assert.Throws<CommandFailedException>(() => Subject.ValidateBatch(new[] { _candidate, competing }));
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
    }

    [Test]
    public void should_not_move_a_source_from_a_different_movie_folder()
    {
        Mocker.GetMock<IMovieRepository>().Setup(r => r.AllMoviePaths()).Returns(new Dictionary<int, string> { [97] = _root });

        Assert.Throws<CommandFailedException>(() => Subject.Import(_candidate.ToMovieFile(), _candidate, false));

        File.ReadAllText(_candidate.Path).Should().Be("Replacement");
        File.ReadAllText(_destination).Should().Be("Original 4");
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
    }

    [TestCase(1080)]
    [TestCase(null)]
    public void should_not_replace_a_version_with_incompatible_or_unknown_resolution(int? resolution)
    {
        _candidate.Quality = new QualityModel(resolution == 1080 ? Quality.Bluray1080p : Quality.Unknown);
        Assert.Throws<CommandFailedException>(() => Subject.ValidateBatch(new[] { _candidate }));
        Mocker.GetMock<IDiskTransferService>().VerifyNoOtherCalls();
        AssertSiblingsIntact();
    }

    [Test]
    public void should_reject_a_partial_transfer_before_moving_the_original()
    {
        Mocker.GetMock<IDiskTransferService>()
            .Setup(d => d.TransferFile(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TransferMode>(), false))
            .Returns((string source, string stage, TransferMode mode, bool overwrite) =>
            {
                File.WriteAllText(stage, "Partial");
                return TransferMode.Copy;
            });

        Assert.Throws<IOException>(() => Subject.Import(_candidate.ToMovieFile(), _candidate, false));

        File.ReadAllText(_destination).Should().Be("Original 4");
        File.ReadAllText(_candidate.Path).Should().Be("Replacement");
        Directory.GetFiles(_movie.Path).Should().HaveCount(4);
        Mocker.GetMock<IRecycleBinProvider>().VerifyNoOtherCalls();
        AssertSiblingsIntact();
    }

    [Test]
    public void should_restore_a_backup_when_interrupted_before_installation()
    {
        var journal = VersionImportJournal.Begin(Path.Combine(_root, "version-imports", "12.json"), _candidate.ToMovieFile(), _destination, _files[3]);
        File.Copy(_candidate.Path, journal.StagingPath);
        File.Move(_destination, Path.ChangeExtension(journal.StagingPath, ".previous"));

        Subject.Handle(new ApplicationStartedEvent());

        File.ReadAllText(_destination).Should().Be("Original 4");
        File.ReadAllText(_candidate.Path).Should().Be("Replacement");
        Directory.GetFiles(_movie.Path).Should().HaveCount(4);
        AssertSiblingsIntact();
    }

    [TestCase(true)]
    [TestCase(false)]
    public void should_retain_both_copies_if_the_installed_file_changed_before_recovery(bool committed)
    {
        var journalPath = Path.Combine(_root, "version-imports", "12.json");
        var journal = VersionImportJournal.Begin(journalPath, _candidate.ToMovieFile(), _destination, _files[3]);
        File.Copy(_candidate.Path, journal.StagingPath);
        journal.Install();
        if (committed)
        {
            _files[3].Id = 42;
        }

        File.WriteAllText(_destination, "External change");
        Assert.Throws<IOException>(() => Subject.Recover(_movie));

        File.ReadAllText(_destination).Should().Be("External change");
        File.ReadAllText(Path.ChangeExtension(journal.StagingPath, ".previous")).Should().Be("Original 4");
        File.ReadAllText(_candidate.Path).Should().Be("Replacement");
        File.Exists(journalPath).Should().BeTrue();
        Mocker.GetMock<IRecycleBinProvider>().VerifyNoOtherCalls();
        AssertSiblingsIntact();
    }

    [Test]
    public void should_retry_cleanup_after_recycling_fails_without_reimporting_the_movie()
    {
        var journalPath = Path.Combine(_root, "version-imports", "12.json");
        var journal = VersionImportJournal.Begin(journalPath, _candidate.ToMovieFile(), _destination, _files[3]);
        File.Copy(_candidate.Path, journal.StagingPath);
        journal.Install();
        _files[3].Id = 42;
        var recycle = new Mock<IRecycleBinProvider>();
        recycle.Setup(p => p.DeleteFile(It.IsAny<string>(), It.IsAny<string>())).Throws(new IOException("Recycle bin unavailable"));

        Assert.Throws<IOException>(() => journal.Finish(recycle.Object));
        File.Exists(journalPath).Should().BeTrue();
        Subject.Handle(new ApplicationStartedEvent());
        Subject.Recover(_movie);

        File.Exists(journalPath).Should().BeFalse();
        File.ReadAllText(_destination).Should().Be("Replacement");
        Directory.GetFiles(_movie.Path).Should().HaveCount(4);
        Mocker.GetMock<IRecycleBinProvider>().Verify(p => p.DeleteFile(It.IsAny<string>(), It.IsAny<string>()), Times.Once());
        AssertSiblingsIntact();
    }

    private void AssertSiblingsIntact()
    {
        foreach (var id in Enumerable.Range(1, 3))
        {
            File.ReadAllText(Path.Combine(_movie.Path, $"{id}.mkv")).Should().Be($"Original {id}");
        }
    }
}
