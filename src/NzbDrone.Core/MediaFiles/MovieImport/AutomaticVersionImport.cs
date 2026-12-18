using System.Collections.Generic;
using System.IO;
using System.Linq;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport;

// Resolve ownership before looking at the profile or existing quality. A rejection never
// retries with a different version. Explicit manual selections do not use this resolver.
internal static class AutomaticVersionImport
{
    public static string Select(LocalMovie local, IReadOnlyCollection<MovieFile> files)
    {
        var movie = local.Movie;
        var download = local.DownloadItem;
        var libraryScan = local.ExistingFile && !local.SceneSource && download == null;

        if (!libraryScan && (local.ExistingFile || local.OtherVideoFiles))
        {
            return "This download contains multiple possible movie files or points into the library. Select the files and versions in Manual Import.";
        }

        if (download != null && (!download.MovieVersionId.HasValue || !download.MovieVersionRevision.HasValue ||
            (download.GrabbedMovieId.HasValue && download.GrabbedMovieId != movie.Id)))
        {
            return "The original grab has no version assignment. Choose a version in Manual Import.";
        }

        var match = Match(movie, local);
        var version = match.Version;
        if (version == null)
        {
            return match.Reason ?? "The evidence does not identify a single movie version.";
        }

        if (download != null && (version.Id != download.MovieVersionId || version.Revision != download.MovieVersionRevision))
        {
            return "The file does not match the original grab or the selected version has changed. Review the download in Manual Import.";
        }

        if (version.NeedsReview || (!version.HasCriteria && movie.HasUnassignedFiles))
        {
            return "Review the existing file assignment before importing this version.";
        }

        if (!libraryScan && MovieVersionMatcher.IneligibleReason(movie, version) is string reason)
        {
            return reason;
        }

        var current = files.SingleOrDefault(f => f.MovieVersionId == version.Id);
        if ((libraryScan && current != null) || current?.Id != version.MovieFileId)
        {
            return "The selected version already has a file or its assignment has changed.";
        }

        if (version.Resolution.HasValue && version.Resolution != local.Quality?.Quality?.Resolution)
        {
            return "The detected file resolution does not match the selected movie version.";
        }

        local.MovieVersionId = version.Id;
        local.MovieVersionRevision = version.Revision;
        local.ExpectedMovieFileId = current?.Id ?? 0;
        local.VersionFile = current?.ForDecision(movie);
        local.VersionProfile = version.QualityProfile;
        local.AutomaticVersionImport = !libraryScan;
        return null;
    }

    public static MovieVersionMatch Match(Movie movie, LocalMovie local)
    {
        var mediaResolution = local.MediaResolution;
        if (!mediaResolution.HasValue && local.Quality?.ResolutionDetectionSource == QualityDetectionSource.MediaInfo)
        {
            mediaResolution = local.Quality.Quality.Resolution;
        }

        return MovieVersionMatcher.Match(movie,
            new MovieVersionEvidence("Release", local.DownloadItem?.OriginalReleaseTitle ?? local.Release?.Title),
            new MovieVersionEvidence("Client", local.DownloadItem?.Title, null, local.DownloadClientMovieInfo?.Edition),
            new MovieVersionEvidence("Folder", local.FolderMovieInfo?.OriginalTitle, null, local.FolderMovieInfo?.Edition),
            new MovieVersionEvidence("Directory", Path.GetFileName(Path.GetDirectoryName(local.Path))),
            new MovieVersionEvidence("File", Path.GetFileNameWithoutExtension(local.Path), null, local.FileMovieInfo?.Edition),
            new MovieVersionEvidence("Media", local.MediaInfo?.Title, mediaResolution));
    }

    public static void LeaveUnassigned(LocalMovie local)
    {
        local.MovieVersionId = null;
        local.MovieVersionRevision = null;
        local.ExpectedMovieFileId = null;
        local.VersionFile = null;
        local.VersionProfile = null;
        local.AutomaticVersionImport = false;
    }
}
