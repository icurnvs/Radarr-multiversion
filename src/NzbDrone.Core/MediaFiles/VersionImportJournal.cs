using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Movies;

namespace NzbDrone.Core.MediaFiles;

// One journal per movie in application data. The database assignment is the commit marker.
// Staging and recovery paths use non-video extensions on the destination filesystem.
internal sealed class VersionImportJournal
{
    public int MovieId { get; init; }
    public int VersionId { get; init; }
    public int PreviousId { get; init; }
    public Guid Operation { get; init; }
    public string Source { get; init; }
    public string Destination { get; init; }
    public string Previous { get; init; }
    public string IncomingHash { get; init; }
    public string PreviousHash { get; init; }

    [JsonIgnore]
    public string StagingPath => Path.Combine(Path.GetDirectoryName(Destination), $".radarr-{Operation:N}.stage");

    private string BackupPath => Path.Combine(Path.GetDirectoryName(Previous), $".radarr-{Operation:N}.previous");

    private string _journalPath;

    public static VersionImportJournal Begin(string journalPath, MovieFile file, string destination, MovieFile previous)
    {
        var previousPath = previous == null ? null : Path.GetFullPath(Path.Combine(file.Movie.Path, previous.RelativePath));
        var journal = new VersionImportJournal
        {
            _journalPath = journalPath,
            Operation = Guid.NewGuid(),
            MovieId = file.MovieId,
            VersionId = file.MovieVersionId.Value,
            PreviousId = previous?.Id ?? 0,
            Previous = previousPath,
            Source = file.Path,
            Destination = destination,
            IncomingHash = Hash(file.Path),
            PreviousHash = previousPath == null ? null : Hash(previousPath)
        };

        Directory.CreateDirectory(Path.GetDirectoryName(journalPath));
        var temporary = journalPath + "." + journal.Operation.ToString("N");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, journal);
            stream.Flush(true);
        }

        File.Move(temporary, journalPath);
        return journal;
    }

    public static VersionImportJournal Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var journal = JsonSerializer.Deserialize<VersionImportJournal>(File.ReadAllBytes(path))
            ?? throw new IOException("The version import journal is unreadable. Review the movie folder before continuing.");
        journal._journalPath = path;
        return journal;
    }

    public void Install()
    {
        Verify(StagingPath, IncomingHash);
        if (Previous != null)
        {
            Verify(Previous, PreviousHash);
            File.Move(Previous, BackupPath);
        }

        File.Move(StagingPath, Destination);
    }

    public void Recover(Movie movie, List<MovieFile> files, IRecycleBinProvider recycle)
    {
        if (MovieId != movie.Id || !Directory.Exists(movie.Path) ||
            !movie.Path.IsParentPath(Destination) || (Previous != null && !movie.Path.IsParentPath(Previous)))
        {
            throw new IOException("An interrupted import belongs to an unavailable movie folder. Restore its original path before continuing.");
        }

        var active = files.SingleOrDefault(f => f.MovieVersionId == VersionId);
        if (active != null && active.Id != PreviousId && Path.Combine(movie.Path, active.RelativePath).PathEquals(Destination))
        {
            Finish(recycle);
            return;
        }

        if ((active?.Id ?? 0) != PreviousId ||
            (active != null && !Path.Combine(movie.Path, active.RelativePath).PathEquals(Previous)) ||
            files.Any(f => f.Id != PreviousId && Path.Combine(movie.Path, f.RelativePath).PathEquals(Destination)))
        {
            throw new IOException("Version ownership changed during an interrupted import. Review both files before continuing.");
        }

        // The old assignment is still authoritative. Never overwrite an unexpected file on disk.
        var hasBackup = Previous != null && File.Exists(BackupPath);
        if (hasBackup)
        {
            Verify(BackupPath, PreviousHash);
        }

        if (!File.Exists(StagingPath) && File.Exists(Destination) && (Previous == null || hasBackup))
        {
            Verify(Destination, IncomingHash);
            File.Move(Destination, StagingPath);
        }

        if (hasBackup)
        {
            File.Move(BackupPath, Previous);
        }

        if (Previous != null)
        {
            Verify(Previous, PreviousHash);
        }

        if (File.Exists(StagingPath))
        {
            // A partial or rolled-back transfer can only be discarded with an intact source.
            Verify(Source, IncomingHash);
            File.Delete(StagingPath);
        }

        File.Delete(_journalPath);
    }

    public string Finish(IRecycleBinProvider recycle)
    {
        Verify(Destination, IncomingHash);
        string recyclePath = null;
        if (Previous != null && File.Exists(BackupPath))
        {
            Verify(BackupPath, PreviousHash);
            recyclePath = recycle.DeleteFile(BackupPath, Path.GetFileName(Path.GetDirectoryName(Previous)));
        }

        File.Delete(_journalPath);
        return recyclePath;
    }

    public void RemoveSourceIfUnchanged()
    {
        Verify(Source, IncomingHash);
        File.Delete(Source);
    }

    private static void Verify(string path, string expectedHash)
    {
        if (!File.Exists(path) || Hash(path) != expectedHash)
        {
            throw new IOException($"Cannot verify the file at '{path}'. Review the interrupted version import.");
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
