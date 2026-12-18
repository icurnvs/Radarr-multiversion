using System;
using System.Collections.Generic;
using NzbDrone.Common;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Languages;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport.Manual
{
    public class ManualImportFile : IEquatable<ManualImportFile>
    {
        public string Path { get; set; }
        public string FolderName { get; set; }
        public QualityModel Quality { get; set; } = new();
        public List<Language> Languages { get; set; } = [];
        public string ReleaseGroup { get; set; }
        public int IndexerFlags { get; set; }
        public string DownloadId { get; set; }
        public int? DownloadClientId { get; set; }
        public int MovieId { get; set; }
        public int? MovieVersionId { get; set; }
        public int? MovieVersionRevision { get; set; }
        public int? ExpectedMovieFileId { get; set; }

        public bool Equals(ManualImportFile other)
        {
            if (other == null)
            {
                return false;
            }

            return MovieId == other.MovieId && MovieVersionId == other.MovieVersionId && DownloadClientId == other.DownloadClientId &&
                   DownloadId == other.DownloadId &&
                   MovieVersionRevision == other.MovieVersionRevision && ExpectedMovieFileId == other.ExpectedMovieFileId &&
                   Path.PathEquals(other.Path);
        }

        public override bool Equals(object obj)
        {
            return obj is ManualImportFile file && Equals(file);
        }

        public override int GetHashCode()
        {
            var pathHash = Path == null ? 0 : PathEqualityComparer.Instance.GetHashCode(Path);
            return HashCode.Combine(MovieId, MovieVersionId, MovieVersionRevision, ExpectedMovieFileId, DownloadClientId, DownloadId, pathHash);
        }
    }
}
