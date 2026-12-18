using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Extras;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Metadata.Files;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.Extras.Subtitles;
using NzbDrone.Core.History;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Messaging;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.MediaFiles;

public interface IVersionImportService
{
    void ValidateBatch(IReadOnlyCollection<LocalMovie> candidates);
    MovieFileMoveResult Import(MovieFile file, LocalMovie local, bool copyOnly);
    void Recover(Movie movie);
}

public class VersionImportService : IVersionImportService, IHandle<ApplicationStartedEvent>
{
    private readonly IMovieRepository _movies;
    private readonly IMediaFileService _media;
    private readonly IBuildFileNames _names;
    private readonly IMoveMovieFiles _mover;
    private readonly IDiskTransferService _transfer;
    private readonly IRecycleBinProvider _recycle;
    private readonly IConfigService _config;
    private readonly IAppFolderInfo _folders;
    private readonly IHistoryService _history;
    private readonly IVersionUpgradePolicy _upgrades;
    private readonly ILocalMovieCustomFormatCalculationService _formats;
    private readonly ISubtitleFileService _subtitles;
    private readonly IMetadataFileService _metadata;
    private readonly IOtherExtraFileService _extras;
    private readonly Logger _logger;

    public VersionImportService(IMovieRepository movies,
                                IMediaFileService media,
                                IBuildFileNames names,
                                IMoveMovieFiles mover,
                                IDiskTransferService transfer,
                                IRecycleBinProvider recycle,
                                IConfigService config,
                                IAppFolderInfo folders,
                                IHistoryService history,
                                IVersionUpgradePolicy upgrades,
                                ILocalMovieCustomFormatCalculationService formats,
                                ISubtitleFileService subtitles,
                                IMetadataFileService metadata,
                                IOtherExtraFileService extras,
                                Logger logger)
    {
        _movies = movies;
        _media = media;
        _names = names;
        _mover = mover;
        _transfer = transfer;
        _recycle = recycle;
        _config = config;
        _folders = folders;
        _history = history;
        _upgrades = upgrades;
        _formats = formats;
        _subtitles = subtitles;
        _metadata = metadata;
        _extras = extras;
        _logger = logger;
    }

    public void ValidateBatch(IReadOnlyCollection<LocalMovie> candidates)
    {
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<(int Movie, int? Version)>();

        foreach (var local in candidates)
        {
            var movie = local.Movie;
            var source = Path.GetFullPath(local.Path).Normalize();
            var target = local.MovieVersionId ?? movie.Versions.SingleOrDefault(v => v.IsDefault)?.Id;
            if (!sources.Add(source) || !targets.Add((movie.Id, target)))
            {
                throw new CommandFailedException("Choose each source file and movie version only once.");
            }

            if (!local.MovieVersionId.HasValue)
            {
                if (movie.RequiresVersionSelection || local.MovieVersionRevision.HasValue || local.ExpectedMovieFileId.HasValue)
                {
                    throw new CommandFailedException("Choose a version for {0} before importing.", movie.Title);
                }

                continue;
            }

            lock (MovieFileOperationLock.For(movie.Id))
            {
                Recover(movie);
                var destination = Validate(local.ToMovieFile(), local);
                if (!destinations.Add(Path.ChangeExtension(destination, null).Normalize()))
                {
                    throw new CommandFailedException("The selected versions would use the same filename. Change the version labels.");
                }
            }
        }
    }

    public MovieFileMoveResult Import(MovieFile file, LocalMovie local, bool copyOnly)
    {
        lock (MovieFileOperationLock.For(file.MovieId))
        {
            Recover(local.Movie);
            var destination = Validate(file, local);
            var previous = local.VersionFile;
            var result = new MovieFileMoveResult();
            file.RelativePath = local.Movie.Path.GetRelativePath(destination);
            var history = _history.CreateImportHistory(new MovieFileImportedEvent(local, file, result.OldFiles, !local.ExistingFile, local.DownloadItem));
            if (local.ExistingFile)
            {
                // In-place registration changes no media and never replaces a different library file.
                history.EventType = MovieHistoryEventType.MovieFolderImported;
                result.MovieFile = _media.Replace(file, null, local.MovieVersionRevision.Value, history);
                return result;
            }

            _mover.EnsureMovieFolder(file, local.Movie, destination);
            var journal = VersionImportJournal.Begin(JournalPath(file.MovieId), file, destination, previous);
            try
            {
                var mode = copyOnly && _config.CopyUsingHardlinks ? TransferMode.HardLinkOrCopy : TransferMode.Copy;
                _transfer.TransferFile(local.Path, journal.StagingPath, mode);
                journal.Install();

                file.Path = destination;
                result.MovieFile = _media.Replace(file, previous, local.MovieVersionRevision.Value, history);
            }
            catch
            {
                // Inspect the committed association even if the database threw after committing.
                Recover(local.Movie);
                throw;
            }

            string recyclePath = null;
            try
            {
                recyclePath = journal.Finish(_recycle);
                if (!copyOnly)
                {
                    journal.RemoveSourceIfUnchanged();
                }

                _mover.ApplyAttributes(result.MovieFile, local.Movie, destination);
            }
            catch (Exception ex)
            {
                // The assignment is committed. A failed recycle can be retried on the next scan.
                _logger.Warn(ex, "Version {0} was installed but cleanup needs attention", file.MovieVersionId);
            }

            if (previous != null)
            {
                result.OldFiles.Add(new DeletedMovieFile(previous, recyclePath));
            }

            local.OldFiles = result.OldFiles;
            return result;
        }
    }

    [EventHandleOrder(EventHandleOrder.First)]
    public void Handle(ApplicationStartedEvent message)
    {
        var directory = Path.GetDirectoryName(JournalPath(0));
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                if (int.TryParse(Path.GetFileNameWithoutExtension(path), out var movieId))
                {
                    Recover(_movies.Get(movieId));
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Cannot recover version import {0}. Review the movie folder before retrying.", path);
            }
        }
    }

    public void Recover(Movie movie)
    {
        lock (MovieFileOperationLock.For(movie.Id))
        {
            var journal = VersionImportJournal.Read(JournalPath(movie.Id));
            if (journal == null)
            {
                return;
            }

            var files = _media.GetFilesByMovie(movie.Id);
            journal.Recover(movie, files, _recycle);
            _logger.Info("Recovered interrupted import for movie {0}, version {1}", movie.Id, journal.VersionId);
        }
    }

    private string JournalPath(int id) => Path.Combine(_folders.AppDataFolder, "version-imports", $"{id}.json");

    private string Validate(MovieFile file, LocalMovie local)
    {
        if (file.MovieId != local.Movie.Id || file.MovieVersionId != local.MovieVersionId || !file.Path.PathEquals(local.Path))
        {
            throw new CommandFailedException("The file or selected movie version changed. Refresh Manual Import.");
        }

        var movie = _movies.Get(file.MovieId);
        var version = movie.Versions.SingleOrDefault(v => v.Id == file.MovieVersionId);
        var files = _media.GetFilesByMovie(movie.Id);
        var current = files.SingleOrDefault(f => f.MovieVersionId == file.MovieVersionId);
        if (version == null || version.NeedsReview || version.Revision != local.MovieVersionRevision ||
            (current?.Id ?? 0) != local.ExpectedMovieFileId || !movie.Path.PathEquals(local.Movie.Path))
        {
            throw new CommandFailedException("The selected version or its file changed. Refresh Manual Import and review the replacement.");
        }

        if (version.Resolution.HasValue && local.Quality?.Quality?.Resolution != version.Resolution.Value)
        {
            throw new CommandFailedException("The selected quality does not match the requested resolution for {0}.", version.Label);
        }

        local.Movie = movie;
        local.VersionFile = current;
        file.Movie = movie;

        if (local.AutomaticVersionImport)
        {
            if (MovieVersionMatcher.IneligibleReason(movie, version) != null || local.OtherVideoFiles ||
                version.QualityProfileId != local.VersionProfile?.Id || AutomaticVersionImport.Match(movie, local).Version?.Id != version.Id)
            {
                throw new CommandFailedException("The file no longer matches an eligible version. Review the download in Manual Import.");
            }

            local.VersionProfile = version.QualityProfile;
            _formats.UpdateMovieCustomFormats(local);
            var decision = _upgrades.Evaluate(local);
            if (!decision.Accepted)
            {
                throw new CommandFailedException("{0}", decision.Message);
            }
        }

        var source = Path.GetFullPath(local.Path);
        var videoExtensions = MediaFileExtensions.Extensions;
        if (!File.Exists(source) || new FileInfo(source).Length == 0 || !videoExtensions.Contains(Path.GetExtension(source)))
        {
            throw new CommandFailedException("The selected source is missing, empty or not a supported movie file.");
        }

        if (local.ExistingFile)
        {
            if (!movie.Path.IsParentPath(source) || current != null ||
                files.Any(f => Path.Combine(movie.Path, f.RelativePath).PathEquals(source)))
            {
                throw new CommandFailedException("Use the version editor to assign an existing library file to an empty version.");
            }

            return source;
        }

        if (_config.UseScriptImport)
        {
            throw new CommandFailedException("Version imports require staged file transfers. Disable the custom import script or assign a file already in the movie folder.");
        }

        if (_movies.AllMoviePaths().Any(p => p.Key != movie.Id && p.Value.IsParentPath(source)))
        {
            throw new CommandFailedException("The source is in a different movie's library folder. Import from outside the library.");
        }

        var name = _names.BuildFileName(movie, file, null, local.CustomFormats);
        var destination = Path.GetFullPath(_names.BuildFilePath(movie, name, Path.GetExtension(source)));
        var previousPath = current == null ? null : Path.GetFullPath(Path.Combine(movie.Path, current.RelativePath));
        if (!movie.Path.IsParentPath(destination) || movie.Path.IsParentPath(source) ||
            (previousPath != null && (!movie.Path.IsParentPath(previousPath) || !File.Exists(previousPath) ||
                (current.Size > 0 && new FileInfo(previousPath).Length != current.Size))))
        {
            throw new CommandFailedException("The movie folder or original file is unavailable. Review the library before importing.");
        }

        var folder = Path.GetDirectoryName(destination);
        var stem = Path.ChangeExtension(destination, null);
        var otherFiles = files.Where(f => f.Id != current?.Id).Select(f => Path.Combine(movie.Path, f.RelativePath));
        if (Directory.Exists(folder))
        {
            var entries = Directory.EnumerateFileSystemEntries(folder).Where(p => p != previousPath).ToList();
            otherFiles = otherFiles.Concat(entries.Where(p => videoExtensions.Contains(Path.GetExtension(p))));
            var sidecars = entries.Where(p => !videoExtensions.Contains(Path.GetExtension(p)) &&
                                              VersionSidecar.Matches(destination.Normalize(), p.Normalize())).ToList();
            if (sidecars.Count > 0 && (current == null || !OwnsSidecars(movie, current, files, sidecars)))
            {
                throw new CommandFailedException("An unrelated subtitle or extra file already uses the destination name for {0}.", version.Label);
            }
        }

        if (otherFiles.Any(p => string.Equals(Path.ChangeExtension(p, null).Normalize(), stem.Normalize(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new CommandFailedException("A different file already uses the destination name for {0}.", version.Label);
        }

        return destination;
    }

    private bool OwnsSidecars(Movie movie, MovieFile current, List<MovieFile> files, List<string> sidecars)
    {
        var owned = _subtitles.GetFilesByMovieFile(current.Id).Cast<ExtraFile>()
            .Concat(_metadata.GetFilesByMovieFile(current.Id))
            .Concat(_extras.GetFilesByMovieFile(current.Id))
            .Where(extra => extra.MovieId == movie.Id && extra.MovieFileId == current.Id)
            .Select(extra => extra.RelativePath)
            .ToHashSet(StringComparer.Ordinal);

        return sidecars.Select(path => movie.Path.GetRelativePath(path))
            .All(path => owned.Contains(path) && VersionSidecar.FindOwner(files, path)?.Id == current.Id);
    }
}
