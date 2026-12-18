using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.MovieStats;
using NzbDrone.Core.Qualities;

namespace Radarr.Api.V3.Movies
{
    public class MovieStatisticsResource
    {
        public int MovieFileCount { get; set; }
        public int VersionCount { get; set; }
        public int FulfilledVersionCount { get; set; }
        public int MonitoredVersionCount { get; set; }
        public int AvailableMonitoredVersionCount { get; set; }
        public int MissingVersionCount { get; set; }
        public int CutoffUnmetVersionCount { get; set; }
        public int UnassignedFileCount { get; set; }
        public long SizeOnDisk { get; set; }
        public List<string> ReleaseGroups { get; set; }
        public List<Quality> MovieFileQualities { get; set; }
    }

    public static class MovieStatisticsResourceMapper
    {
        public static MovieStatisticsResource ToResource(this MovieStatistics model, MovieResource movie)
        {
            if (model == null)
            {
                return null;
            }

            return new MovieStatisticsResource
            {
                MovieFileCount = model.MovieFileCount,
                VersionCount = model.VersionCount,
                FulfilledVersionCount = model.FulfilledVersionCount,
                MonitoredVersionCount = movie.Versions.Count(v => v.Monitored),
                AvailableMonitoredVersionCount = movie.Versions.Count(v => v.Monitored && !v.NeedsReview && v.MovieFileId.HasValue),
                MissingVersionCount = movie.Versions.Count(v => v.WantedMissing),
                CutoffUnmetVersionCount = movie.Versions.Count(v => v.WantedCutoff),
                UnassignedFileCount = Math.Max(0, model.MovieFileCount - movie.Versions.Count(v => v.MovieFileId.HasValue)),
                SizeOnDisk = model.SizeOnDisk,
                ReleaseGroups = model.ReleaseGroups,
                MovieFileQualities = model.MovieFileQualities,
            };
        }
    }
}
