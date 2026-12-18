using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles.MovieImport.Aggregation;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport.Manual
{
    public interface IManualImportService
    {
        List<ManualImportItem> GetMediaFiles(int movieId);
        List<ManualImportItem> GetMediaFiles(string path, string downloadId, int? movieId, bool filterExistingFiles, int? downloadClientId = null);
        ManualImportItem ReprocessItem(string path, string downloadId, int movieId, string releaseGroup, QualityModel quality, List<Language> languages, int indexerFlags, int? movieVersionId = null, int? movieVersionRevision = null, int? expectedMovieFileId = null, int? downloadClientId = null);
    }

    public class ManualImportService : IExecute<ManualImportCommand>, IManualImportService
    {
        private readonly IDiskProvider _diskProvider;
        private readonly IParsingService _parsingService;
        private readonly IDiskScanService _diskScanService;
        private readonly IMakeImportDecision _importDecisionMaker;
        private readonly IMovieService _movieService;
        private readonly IImportApprovedMovie _importApprovedMovie;
        private readonly IAggregationService _aggregationService;
        private readonly ITrackedDownloadService _trackedDownloadService;
        private readonly IDownloadedMovieImportService _downloadedMovieImportService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IVersionImportService _versionImports;
        private readonly ILocalMovieCustomFormatCalculationService _localMovieFormatCalculator;
        private readonly ICustomFormatCalculationService _formatCalculator;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        public ManualImportService(IDiskProvider diskProvider,
                                   IParsingService parsingService,
                                   IDiskScanService diskScanService,
                                   IMakeImportDecision importDecisionMaker,
                                   IMovieService movieService,
                                   IAggregationService aggregationService,
                                   IImportApprovedMovie importApprovedMovie,
                                   ITrackedDownloadService trackedDownloadService,
                                   IDownloadedMovieImportService downloadedMovieImportService,
                                   IMediaFileService mediaFileService,
                                   IVersionImportService versionImports,
                                   ILocalMovieCustomFormatCalculationService localMovieFormatCalculator,
                                   ICustomFormatCalculationService formatCalculator,
                                   IEventAggregator eventAggregator,
                                   Logger logger)
        {
            _diskProvider = diskProvider;
            _parsingService = parsingService;
            _diskScanService = diskScanService;
            _importDecisionMaker = importDecisionMaker;
            _movieService = movieService;
            _aggregationService = aggregationService;
            _importApprovedMovie = importApprovedMovie;
            _trackedDownloadService = trackedDownloadService;
            _downloadedMovieImportService = downloadedMovieImportService;
            _mediaFileService = mediaFileService;
            _versionImports = versionImports;
            _localMovieFormatCalculator = localMovieFormatCalculator;
            _formatCalculator = formatCalculator;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        public List<ManualImportItem> GetMediaFiles(int movieId)
        {
            var movie = _movieService.GetMovie(movieId);
            var directoryInfo = new DirectoryInfo(movie.Path);
            var movieFiles = _mediaFileService.GetFilesByMovie(movieId);

            var items = movieFiles.Select(movieFile => MapItem(movieFile, movie, directoryInfo.Name)).ToList();

            var mediaFiles = _diskScanService.FilterPaths(movie.Path, _diskScanService.GetVideoFiles(movie.Path)).ToList();
            var unmappedFiles = MediaFileService.FilterExistingFiles(mediaFiles, movieFiles, movie);

            items.AddRange(unmappedFiles.Select(file =>
                new ManualImportItem
                {
                    Path = Path.Combine(movie.Path, file),
                    FolderName = directoryInfo.Name,
                    RelativePath = movie.Path.GetRelativePath(file),
                    Name = Path.GetFileNameWithoutExtension(file),
                    Movie = movie,
                    ReleaseGroup = string.Empty,
                    Quality = new QualityModel(Quality.Unknown),
                    Languages = new List<Language> { Language.Unknown },
                    Size = _diskProvider.GetFileSize(file),
                    Rejections = Enumerable.Empty<ImportRejection>()
                }));

            return items;
        }

        public List<ManualImportItem> GetMediaFiles(string path, string downloadId, int? movieId, bool filterExistingFiles, int? downloadClientId = null)
        {
            var trackedDownload = GetTrackedDownload(downloadId, downloadClientId);
            if (downloadId.IsNotNullOrWhiteSpace())
            {
                if (trackedDownload?.ImportItem == null)
                {
                    return new List<ManualImportItem>();
                }

                path = trackedDownload.ImportItem.OutputPath.FullPath;
            }

            if (!_diskProvider.FolderExists(path))
            {
                if (!_diskProvider.FileExists(path))
                {
                    return new List<ManualImportItem>();
                }

                var rootFolder = Path.GetDirectoryName(path);
                return new List<ManualImportItem> { ProcessFile(rootFolder, rootFolder, path, trackedDownload) };
            }

            return ProcessFolder(path, path, trackedDownload, movieId, filterExistingFiles);
        }

        public ManualImportItem ReprocessItem(string path, string downloadId, int movieId, string releaseGroup, QualityModel quality, List<Language> languages, int indexerFlags, int? movieVersionId = null, int? movieVersionRevision = null, int? expectedMovieFileId = null, int? downloadClientId = null)
        {
            var rootFolder = Path.GetDirectoryName(path);
            var movie = _movieService.GetMovie(movieId);

            var languageParse = LanguageParser.ParseLanguages(path);

            if (languageParse.Count <= 1 && languageParse.First() == Language.Unknown && movie != null)
            {
                languageParse = new List<Language> { movie.MovieMetadata.Value.OriginalLanguage };
                _logger.Debug("Language couldn't be parsed from release, fallback to movie original language: {0}", movie.MovieMetadata.Value.OriginalLanguage.Name);
            }

            var downloadClientItem = GetTrackedDownload(downloadId, downloadClientId)?.DownloadItem;
            var finalReleaseGroup = releaseGroup.IsNullOrWhiteSpace()
                ? ReleaseGroupParser.ParseReleaseGroup(path)
                : releaseGroup;
            var finalQuality = (quality?.Quality ?? Quality.Unknown) == Quality.Unknown ? QualityParser.ParseQuality(path) : quality;
            var finalLanguages =
                languages?.Count <= 1 && (languages?.SingleOrDefault() ?? Language.Unknown) == Language.Unknown
                    ? languageParse
                    : languages;

            var localMovie = new LocalMovie();
            localMovie.Movie = movie;
            localMovie.FileMovieInfo = Parser.Parser.ParseMoviePath(path);
            localMovie.DownloadClientMovieInfo = downloadClientItem == null ? null : Parser.Parser.ParseMovieTitle(downloadClientItem.Title);
            localMovie.DownloadItem = downloadClientItem;
            localMovie.Path = path;
            localMovie.SceneSource = SceneSource(movie, rootFolder);
            localMovie.ExistingFile = movie.Path.IsParentPath(path);
            localMovie.Size = _diskProvider.GetFileSize(path);
            localMovie.ReleaseGroup = finalReleaseGroup;
            localMovie.Languages = finalLanguages;
            localMovie.Quality = finalQuality;
            localMovie.IndexerFlags = (IndexerFlags)indexerFlags;
            SelectVersion(localMovie, movieVersionId, movieVersionRevision, expectedMovieFileId);

            _localMovieFormatCalculator.UpdateMovieCustomFormats(localMovie);

            // Augment movie file so imported files have all additional information an automatic import would
            localMovie = _aggregationService.Augment(localMovie, downloadClientItem);

            // Reapply the user-chosen values.
            localMovie.Movie = movie;
            localMovie.ReleaseGroup = finalReleaseGroup;
            localMovie.Quality = finalQuality;
            localMovie.Languages = finalLanguages;
            localMovie.IndexerFlags = (IndexerFlags)indexerFlags;
            _localMovieFormatCalculator.UpdateMovieCustomFormats(localMovie);

            return MapItem(_importDecisionMaker.GetDecision(localMovie, downloadClientItem), rootFolder, downloadId, null);
        }

        private List<ManualImportItem> ProcessFolder(string rootFolder, string baseFolder, TrackedDownload trackedDownload, int? movieId, bool filterExistingFiles)
        {
            var downloadClientItem = trackedDownload?.DownloadItem;
            Movie movie = null;

            var directoryInfo = new DirectoryInfo(baseFolder);

            if (movieId.HasValue)
            {
                movie = _movieService.GetMovie(movieId.Value);
            }
            else
            {
                try
                {
                    movie = _parsingService.GetMovie(directoryInfo.Name);
                }
                catch (MultipleMoviesFoundException e)
                {
                    _logger.Warn(e, "Unable to match movie by title");
                }
            }

            movie ??= trackedDownload?.RemoteMovie?.Movie;

            if (movie == null)
            {
                // Filter paths based on the rootFolder, so files in subfolders that should be ignored are ignored.
                // It will lead to some extra directories being checked for files, but it saves the processing of them and is cleaner than
                // teaching FilterPaths to know whether it's processing a file or a folder and changing it's filtering based on that.
                // If the movie is unknown for the directory and there are more than 100 files in the folder don't process the items before returning.
                var files = _diskScanService.FilterPaths(rootFolder, _diskScanService.GetVideoFiles(baseFolder, false));

                if (files.Count > 100)
                {
                    _logger.Warn("Unable to determine movie from folder name and found more than 100 files. Skipping parsing");

                    return ProcessDownloadDirectory(rootFolder, files, downloadClientItem);
                }

                var subfolders = _diskScanService.FilterPaths(rootFolder, _diskProvider.GetDirectories(baseFolder));

                var processedFiles = files.Select(file => ProcessFile(rootFolder, baseFolder, file, trackedDownload));
                var processedFolders = subfolders.SelectMany(subfolder => ProcessFolder(rootFolder, subfolder, trackedDownload, null, filterExistingFiles));

                return processedFiles.Concat(processedFolders).Where(i => i != null).ToList();
            }

            var folderInfo = Parser.Parser.ParseMovieTitle(directoryInfo.Name);
            var movieFiles = _diskScanService.FilterPaths(rootFolder, _diskScanService.GetVideoFiles(baseFolder).ToList());
            var decisions = _importDecisionMaker.GetImportDecisions(movieFiles, movie, downloadClientItem, folderInfo, SceneSource(movie, baseFolder), filterExistingFiles);

            return decisions.Select(decision => MapItem(decision, rootFolder, downloadClientItem?.DownloadId, directoryInfo.Name)).ToList();
        }

        private ManualImportItem ProcessFile(string rootFolder, string baseFolder, string file, TrackedDownload trackedDownload, Movie movie = null)
        {
            var downloadId = trackedDownload?.DownloadItem?.DownloadId;
            try
            {
                var relativeFile = baseFolder.GetRelativePath(file);

                if (movie == null)
                {
                    movie = _parsingService.GetMovie(relativeFile.Split('\\', '/')[0]);
                }

                if (movie == null)
                {
                    movie = _parsingService.GetMovie(relativeFile);
                }

                if (trackedDownload != null && movie == null)
                {
                    movie = trackedDownload?.RemoteMovie?.Movie;
                }

                if (movie == null)
                {
                    var relativeParseInfo = Parser.Parser.ParseMoviePath(relativeFile);

                    if (relativeParseInfo != null)
                    {
                        movie = _movieService.FindByTitle(relativeParseInfo.PrimaryMovieTitle, relativeParseInfo.Year);
                    }
                }

                if (movie == null)
                {
                    var localMovie = new LocalMovie();
                    localMovie.DownloadItem = trackedDownload?.DownloadItem;
                    localMovie.Path = file;
                    localMovie.ReleaseGroup = ReleaseGroupParser.ParseReleaseGroup(file);
                    localMovie.Quality = QualityParser.ParseQuality(file);
                    localMovie.Languages = LanguageParser.ParseLanguages(file);
                    localMovie.Size = _diskProvider.GetFileSize(file);

                    return MapItem(new ImportDecision(localMovie,
                        new ImportRejection(ImportRejectionReason.UnknownMovie, "Unknown Movie")),
                        rootFolder,
                        downloadId,
                        null);
                }

                var importDecisions = _importDecisionMaker.GetImportDecisions(new List<string> { file }, movie, trackedDownload?.DownloadItem, null, SceneSource(movie, baseFolder));

                if (importDecisions.Any())
                {
                    return MapItem(importDecisions.First(), rootFolder, downloadId, null);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Failed to process file: {0}", file);
            }

            return new ManualImportItem
            {
                DownloadId = downloadId,
                DownloadClientId = trackedDownload?.DownloadClient,
                Path = file,
                RelativePath = rootFolder.GetRelativePath(file),
                Name = Path.GetFileNameWithoutExtension(file),
                Size = _diskProvider.GetFileSize(file),
                Rejections = new List<ImportRejection>()
            };
        }

        private List<ManualImportItem> ProcessDownloadDirectory(string rootFolder, List<string> videoFiles, DownloadClientItem downloadClientItem)
        {
            var items = new List<ManualImportItem>();

            foreach (var file in videoFiles)
            {
                var localMovie = new LocalMovie();
                localMovie.Path = file;
                localMovie.DownloadItem = downloadClientItem;
                localMovie.Quality = new QualityModel(Quality.Unknown);
                localMovie.Languages = new List<Language> { Language.Unknown };
                localMovie.ReleaseGroup = ReleaseGroupParser.ParseReleaseGroup(file);
                localMovie.Size = _diskProvider.GetFileSize(file);

                items.Add(MapItem(new ImportDecision(localMovie), rootFolder, downloadClientItem?.DownloadId, null));
            }

            return items;
        }

        private bool SceneSource(Movie movie, string folder)
        {
            return !(movie.Path.PathEquals(folder) || movie.Path.IsParentPath(folder));
        }

        private TrackedDownload GetTrackedDownload(string downloadId, int? downloadClientId)
        {
            if (downloadId.IsNotNullOrWhiteSpace())
            {
                return downloadClientId is > 0
                    ? _trackedDownloadService.Find(downloadId, downloadClientId.Value)
                    : _trackedDownloadService.Find(downloadId);
            }

            return null;
        }

        private ManualImportItem MapItem(ImportDecision decision, string rootFolder, string downloadId, string folderName)
        {
            var item = new ManualImportItem();

            item.Path = decision.LocalMovie.Path;
            item.FolderName = folderName;
            item.RelativePath = rootFolder.GetRelativePath(decision.LocalMovie.Path);
            item.Name = Path.GetFileNameWithoutExtension(decision.LocalMovie.Path);
            item.DownloadId = downloadId;
            item.DownloadClientId = decision.LocalMovie.DownloadItem?.DownloadClientInfo?.Id;
            item.MovieVersionId = decision.LocalMovie.MovieVersionId;
            item.MovieVersionRevision = decision.LocalMovie.MovieVersionRevision;
            item.ExpectedMovieFileId = decision.LocalMovie.ExpectedMovieFileId;

            item.Quality = decision.LocalMovie.Quality;
            item.Size = _diskProvider.GetFileSize(decision.LocalMovie.Path);
            item.Languages = decision.LocalMovie.Languages;
            item.ReleaseGroup = decision.LocalMovie.ReleaseGroup;
            item.Rejections = decision.Rejections;
            item.IndexerFlags = (int)decision.LocalMovie.IndexerFlags;

            if (decision.LocalMovie.Movie != null)
            {
                item.Movie = decision.LocalMovie.Movie;

                item.CustomFormats = _localMovieFormatCalculator.ParseMovieCustomFormats(decision.LocalMovie);
                item.CustomFormatScore = (decision.LocalMovie.VersionProfile ?? item.Movie.QualityProfile)?.CalculateCustomFormatScore(item.CustomFormats) ?? 0;
            }

            return item;
        }

        private ManualImportItem MapItem(MovieFile movieFile, Movie movie, string folderName)
        {
            var item = new ManualImportItem();

            item.Path = Path.Combine(movie.Path, movieFile.RelativePath);
            item.FolderName = folderName;
            item.RelativePath = movieFile.RelativePath;
            item.Name = Path.GetFileNameWithoutExtension(item.Path);
            item.Movie = movie;
            item.ReleaseGroup = movieFile.ReleaseGroup;
            item.Quality = movieFile.Quality;
            item.Languages = movieFile.Languages;
            item.IndexerFlags = (int)movieFile.IndexerFlags;
            item.Size = _diskProvider.GetFileSize(item.Path);
            item.Rejections = Enumerable.Empty<ImportRejection>();
            item.MovieFileId = movieFile.Id;
            item.MovieVersionId = movieFile.MovieVersionId;
            var version = movie.Versions.SingleOrDefault(v => v.Id == movieFile.MovieVersionId);
            item.MovieVersionRevision = version?.Revision;
            item.ExpectedMovieFileId = movieFile.MovieVersionId.HasValue ? movieFile.Id : null;
            item.CustomFormats = _formatCalculator.ParseCustomFormat(movieFile, movie);
            item.CustomFormatScore = (version?.QualityProfile ?? movie.QualityProfile)?.CalculateCustomFormatScore(item.CustomFormats) ?? 0;

            return item;
        }

        private void SelectVersion(LocalMovie local, int? versionId, int? revision, int? expectedFileId)
        {
            if (!versionId.HasValue)
            {
                if (revision.HasValue || expectedFileId.HasValue)
                {
                    throw new CommandFailedException("Choose the movie version before confirming a replacement.");
                }

                return;
            }

            var version = local.Movie.Versions.SingleOrDefault(v => v.Id == versionId);
            if (version == null)
            {
                throw new CommandFailedException("The selected version does not belong to this movie. Refresh Manual Import.");
            }

            local.MovieVersionId = versionId;
            local.MovieVersionRevision = revision;
            local.ExpectedMovieFileId = expectedFileId;
            local.VersionProfile = version.QualityProfile;
            local.VersionFile = _mediaFileService.GetFilesByMovie(local.Movie.Id).SingleOrDefault(f => f.MovieVersionId == versionId);
        }

        public void Execute(ManualImportCommand message)
        {
            _logger.ProgressTrace("Manually importing {0} files using mode {1}", message.Files.Count, message.ImportMode);

            var imported = new List<ImportResult>();
            var importedTrackedDownload = new List<ManuallyImportedFile>();
            var pending = new List<(LocalMovie Local, TrackedDownload Tracked)>();

            for (var i = 0; i < message.Files.Count; i++)
            {
                _logger.ProgressTrace("Processing file {0} of {1}", i + 1, message.Files.Count);

                var file = message.Files[i];
                var movie = _movieService.GetMovie(file.MovieId);
                var fileMovieInfo = Parser.Parser.ParseMoviePath(file.Path) ?? new ParsedMovieInfo();
                var existingFile = movie.Path.IsParentPath(file.Path);
                TrackedDownload trackedDownload = null;

                var localMovie = new LocalMovie
                {
                    ExistingFile = existingFile,
                    FileMovieInfo = fileMovieInfo,
                    Path = file.Path,
                    ReleaseGroup = file.ReleaseGroup,
                    Quality = file.Quality,
                    Languages = file.Languages,
                    IndexerFlags = (IndexerFlags)file.IndexerFlags,
                    Movie = movie,
                    Size = 0
                };

                if (file.DownloadId.IsNotNullOrWhiteSpace())
                {
                    trackedDownload = GetTrackedDownload(file.DownloadId, file.DownloadClientId);
                    if (trackedDownload == null && (file.MovieVersionId.HasValue || file.DownloadClientId.HasValue))
                    {
                        throw new CommandFailedException("This download is unavailable or ambiguous. Refresh your queue before importing.");
                    }

                    localMovie.DownloadClientMovieInfo = trackedDownload?.RemoteMovie?.ParsedMovieInfo;
                    localMovie.DownloadItem = trackedDownload?.DownloadItem;
                }

                if (file.FolderName.IsNotNullOrWhiteSpace())
                {
                    localMovie.FolderMovieInfo = Parser.Parser.ParseMovieTitle(file.FolderName);
                    localMovie.SceneSource = !existingFile;
                }

                SelectVersion(localMovie, file.MovieVersionId, file.MovieVersionRevision, file.ExpectedMovieFileId);

                // Augment movie file so imported files have all additional information an automatic import would
                localMovie = _aggregationService.Augment(localMovie, trackedDownload?.DownloadItem);

                if (localMovie.MovieVersionId.HasValue && localMovie.Quality?.ResolutionDetectionSource == QualityDetectionSource.MediaInfo &&
                    localMovie.Quality.Quality.Resolution > 0 && localMovie.Quality.Quality.Resolution != file.Quality?.Quality?.Resolution)
                {
                    throw new CommandFailedException("The detected resolution of {0} differs from the selected quality. Review the file before importing.", file.Path);
                }

                // Apply the user-chosen values.
                localMovie.Movie = movie;
                localMovie.ReleaseGroup = file.ReleaseGroup;
                localMovie.Quality = file.Quality;
                localMovie.IndexerFlags = (IndexerFlags)file.IndexerFlags;

                if (file.Languages is { Count: > 0 } && file.Languages.All(l => l is not null && l.IsValid()))
                {
                    localMovie.Languages = file.Languages;
                }

                _localMovieFormatCalculator.UpdateMovieCustomFormats(localMovie);
                pending.Add((localMovie, trackedDownload));
            }

            // A conflicting choice anywhere in the batch must fail before any file is moved.
            _versionImports.ValidateBatch(pending.Select(item => item.Local).ToList());

            foreach (var (localMovie, trackedDownload) in pending)
            {
                // TODO: Cleanup non-tracked downloads
                var importDecision = new ImportDecision(localMovie);

                if (trackedDownload == null)
                {
                    imported.AddRange(_importApprovedMovie.Import(new List<ImportDecision> { importDecision }, !localMovie.ExistingFile, null, message.ImportMode));
                }
                else
                {
                    var importResult = _importApprovedMovie.Import(new List<ImportDecision> { importDecision }, true, trackedDownload.DownloadItem, message.ImportMode).First();

                    imported.Add(importResult);

                    importedTrackedDownload.Add(new ManuallyImportedFile
                    {
                        TrackedDownload = trackedDownload,
                        ImportResult = importResult
                    });
                }
            }

            _logger.ProgressTrace("Manually imported {0} files", imported.Count);

            foreach (var groupedTrackedDownload in importedTrackedDownload.GroupBy(i => (i.TrackedDownload.DownloadClient, i.TrackedDownload.DownloadItem.DownloadId)).ToList())
            {
                var trackedDownload = groupedTrackedDownload.First().TrackedDownload;
                if (groupedTrackedDownload.Any(i => i.ImportResult.Result != ImportResultType.Imported))
                {
                    continue;
                }

                var importMovie = groupedTrackedDownload.First().ImportResult.ImportDecision.LocalMovie.Movie;
                var outputPath = trackedDownload.ImportItem?.OutputPath.FullPath;

                if (!groupedTrackedDownload.Any(i => i.ImportResult.ImportDecision.LocalMovie.MovieVersionId.HasValue) &&
                    outputPath.IsNotNullOrWhiteSpace() && _diskProvider.FolderExists(outputPath))
                {
                    if (_downloadedMovieImportService.ShouldDeleteFolder(
                            new DirectoryInfo(outputPath),
                            importMovie) && trackedDownload.DownloadItem.CanMoveFiles)
                    {
                        _diskProvider.DeleteFolder(outputPath, true);
                    }
                }

                if (groupedTrackedDownload.Select(c => c.ImportResult).Any(c => c.Result == ImportResultType.Imported))
                {
                    trackedDownload.State = TrackedDownloadState.Imported;
                    _eventAggregator.PublishEvent(new DownloadCompletedEvent(trackedDownload, importMovie.Id));
                }
            }

            var errors = imported.Where(i => i.Result != ImportResultType.Imported && i.ImportDecision.LocalMovie.MovieVersionId.HasValue)
                                 .SelectMany(i => i.Errors)
                                 .Distinct()
                                 .ToList();
            if (errors.Count > 0)
            {
                throw new CommandFailedException("{0}", string.Join(" ", errors));
            }
        }
    }
}
