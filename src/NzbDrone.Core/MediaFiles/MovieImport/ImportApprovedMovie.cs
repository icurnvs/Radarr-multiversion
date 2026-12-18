using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Download;
using NzbDrone.Core.Extras;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport
{
    public interface IImportApprovedMovie
    {
        List<ImportResult> Import(List<ImportDecision> decisions, bool newDownload, DownloadClientItem downloadClientItem = null, ImportMode importMode = ImportMode.Auto);
    }

    public class ImportApprovedMovie : IImportApprovedMovie
    {
        private readonly IUpgradeMediaFiles _movieFileUpgrader;
        private readonly IVersionImportService _versionImports;
        private readonly IMediaFileService _mediaFileService;
        private readonly IExtraService _extraService;
        private readonly IExistingExtraFiles _existingExtraFiles;
        private readonly IDiskProvider _diskProvider;
        private readonly IHistoryService _historyService;
        private readonly IEventAggregator _eventAggregator;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly Logger _logger;

        public ImportApprovedMovie(IUpgradeMediaFiles movieFileUpgrader,
                                   IVersionImportService versionImports,
                                   IMediaFileService mediaFileService,
                                   IExtraService extraService,
                                   IExistingExtraFiles existingExtraFiles,
                                   IDiskProvider diskProvider,
                                   IHistoryService historyService,
                                   IEventAggregator eventAggregator,
                                   IManageCommandQueue commandQueueManager,
                                   Logger logger)
        {
            _movieFileUpgrader = movieFileUpgrader;
            _versionImports = versionImports;
            _mediaFileService = mediaFileService;
            _extraService = extraService;
            _existingExtraFiles = existingExtraFiles;
            _diskProvider = diskProvider;
            _historyService = historyService;
            _eventAggregator = eventAggregator;
            _commandQueueManager = commandQueueManager;
            _logger = logger;
        }

        public List<ImportResult> Import(List<ImportDecision> decisions, bool newDownload, DownloadClientItem downloadClientItem = null, ImportMode importMode = ImportMode.Auto)
        {
            _logger.Debug("Decisions: {0}", decisions.Count);

            // I added a null op for the rare case that the quality is null. TODO: find out why that would even happen in the first place.
            var qualifiedImports = decisions
                .Where(decision => decision.Approved)
                .GroupBy(decision => (decision.LocalMovie.Movie.Id, decision.LocalMovie.MovieVersionId))
                .SelectMany(group => group
                    .OrderByDescending(decision => decision.LocalMovie.Quality ?? new QualityModel { Quality = Quality.Unknown }, new QualityModelComparer(group.First().LocalMovie.VersionProfile ?? group.First().LocalMovie.Movie.QualityProfile))
                    .ThenByDescending(decision => decision.LocalMovie.Size))
                .ToList();

            var importResults = new List<ImportResult>();
            var targets = new HashSet<(int MovieId, int? VersionId)>();
            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var importDecision in qualifiedImports.OrderByDescending(e => e.LocalMovie.Size))
            {
                var localMovie = importDecision.LocalMovie;
                var oldFiles = new List<DeletedMovieFile>();

                var operationLock = MovieFileOperationLock.For(localMovie.Movie.Id);
                Monitor.Enter(operationLock);
                try
                {
                    var movie = localMovie.Movie;
                    var explicitTarget = localMovie.MovieVersionId.HasValue;
                    var review = !newDownload && !explicitTarget && movie.RequiresVersionSelection;

                    if (newDownload && !explicitTarget && movie.RequiresVersionSelection)
                    {
                        importResults.Add(new ImportResult(importDecision, "Choose a version for this movie in Manual Import."));
                        continue;
                    }

                    if ((!review && !targets.Add((movie.Id, localMovie.MovieVersionId))) ||
                        !sources.Add(localMovie.Path.CleanFilePath()))
                    {
                        importResults.Add(new ImportResult(importDecision, "Movie has already been imported"));
                        continue;
                    }

                    var movieFile = localMovie.ToMovieFile();
                    if (!explicitTarget && !review)
                    {
                        movieFile.MovieVersionId = movie.Versions.SingleOrDefault(v => v.IsDefault)?.Id;
                    }

                    movieFile.Size = _diskProvider.GetFileSize(localMovie.Path);

                    if (downloadClientItem?.DownloadId.IsNotNullOrWhiteSpace() == true)
                    {
                        var grabHistory = _historyService.FindByDownloadId(downloadClientItem.DownloadId)
                            .ForDownloadClient(downloadClientItem.DownloadClientInfo?.Id)
                            .Where(h => h.MovieVersionId == localMovie.MovieVersionId && h.MovieVersionRevision == localMovie.MovieVersionRevision)
                            .OrderByDescending(h => h.Date)
                            .FirstOrDefault(h => h.EventType == MovieHistoryEventType.Grabbed);

                        if (Enum.TryParse(grabHistory?.Data.GetValueOrDefault("indexerFlags"), true, out IndexerFlags flags))
                        {
                            movieFile.IndexerFlags = flags;
                        }
                    }
                    else
                    {
                        movieFile.IndexerFlags = localMovie.IndexerFlags;
                    }

                    bool copyOnly;
                    switch (importMode)
                    {
                        default:
                        case ImportMode.Auto:
                            copyOnly = downloadClientItem is { CanMoveFiles: false };
                            break;
                        case ImportMode.Move:
                            copyOnly = false;
                            break;
                        case ImportMode.Copy:
                            copyOnly = true;
                            break;
                    }

                    if (newDownload && downloadClientItem is { OutputPath.IsEmpty: false })
                    {
                        var outputDirectory = downloadClientItem.OutputPath.Directory.ToString();
                        if (outputDirectory.IsParentPath(localMovie.Path))
                        {
                            movieFile.OriginalFilePath = outputDirectory.GetRelativePath(localMovie.Path);
                        }
                    }

                    if (explicitTarget)
                    {
                        var result = _versionImports.Import(movieFile, localMovie, copyOnly);
                        movieFile = result.MovieFile;
                        oldFiles = result.OldFiles;
                    }
                    else if (newDownload)
                    {
                        oldFiles = _movieFileUpgrader.UpgradeMovieFile(movieFile, localMovie, copyOnly).OldFiles;
                    }
                    else
                    {
                        // Delete existing files from the DB mapped to this path
                        var previousFiles = _mediaFileService.GetFilesWithRelativePath(localMovie.Movie.Id, movieFile.RelativePath);

                        if (review && previousFiles.Any())
                        {
                            importResults.Add(new ImportResult(importDecision, "File already registered. Use the version editor to reassign it."));
                            continue;
                        }

                        foreach (var previousFile in previousFiles)
                        {
                            _mediaFileService.Delete(previousFile, DeleteMediaFileReason.ManualOverride);
                        }
                    }

                    if (!explicitTarget)
                    {
                        movieFile = _mediaFileService.Add(movieFile);
                    }

                    if (!explicitTarget && !review)
                    {
                        localMovie.Movie.MovieFile = movieFile;
                    }
                    else if (explicitTarget)
                    {
                        localMovie.VersionFile = movieFile;
                    }

                    if (newDownload)
                    {
                        if (explicitTarget && oldFiles.Any(f => f.MovieFile.RelativePath != movieFile.RelativePath))
                        {
                            _extraService.MoveFilesAfterRename(localMovie.Movie, movieFile);
                        }

                        if (localMovie.ScriptImported)
                        {
                            _existingExtraFiles.ImportExtraFiles(localMovie.Movie, localMovie.PossibleExtraFiles, localMovie.FileNameBeforeRename);

                            if (localMovie.FileNameBeforeRename != movieFile.RelativePath)
                            {
                                _extraService.MoveFilesAfterRename(localMovie.Movie, movieFile);
                            }
                        }

                        if (!localMovie.ScriptImported || localMovie.ShouldImportExtras)
                        {
                            _extraService.ImportMovie(localMovie, movieFile, copyOnly);
                        }
                    }

                    _eventAggregator.PublishEvent(new MovieFileImportedEvent(localMovie, movieFile, oldFiles, newDownload, downloadClientItem)
                    {
                        HistoryRecorded = explicitTarget
                    });

                    importResults.Add(new ImportResult(importDecision));
                }
                catch (RootFolderNotFoundException e)
                {
                    _logger.Warn(e, "Couldn't import movie " + localMovie);
                    _eventAggregator.PublishEvent(new MovieImportFailedEvent(e, localMovie, newDownload, downloadClientItem));

                    importResults.Add(new ImportResult(importDecision, "Failed to import movie, Root folder missing."));
                }
                catch (DestinationAlreadyExistsException e)
                {
                    _logger.Warn(e, "Couldn't import movie " + localMovie);
                    importResults.Add(new ImportResult(importDecision, "Failed to import movie, Destination already exists."));

                    _commandQueueManager.Push(new RescanMovieCommand(localMovie.Movie.Id));
                }
                catch (RecycleBinException e)
                {
                    _logger.Warn(e, "Couldn't import movie " + localMovie);
                    _eventAggregator.PublishEvent(new MovieImportFailedEvent(e, localMovie, newDownload, downloadClientItem));

                    importResults.Add(new ImportResult(importDecision, "Failed to import movie, unable to move existing file to the Recycle Bin."));
                }
                catch (UnauthorizedAccessException e)
                {
                    _logger.Warn(e, "Couldn't import movie " + localMovie);
                    _eventAggregator.PublishEvent(new MovieImportFailedEvent(e, localMovie, newDownload, downloadClientItem));

                    importResults.Add(new ImportResult(importDecision, "Failed to import movie due to permission issues.", e.Message));
                }
                catch (Exception e)
                {
                    _logger.Warn(e, "Couldn't import movie " + localMovie);
                    importResults.Add(new ImportResult(importDecision, "Failed to import movie", e.Message));
                }
                finally
                {
                    Monitor.Exit(operationLock);
                }
            }

            // Adding all the rejected decisions
            importResults.AddRange(decisions.Where(c => !c.Approved)
                                            .Select(d => new ImportResult(d, d.Rejections.Select(r => r.Message).ToArray())));

            return importResults;
        }
    }
}
