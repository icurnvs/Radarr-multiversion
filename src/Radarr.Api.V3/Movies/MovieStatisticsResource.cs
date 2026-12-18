using System.Collections.Generic;
using NzbDrone.Core.MovieStats;
using NzbDrone.Core.Qualities;

namespace Radarr.Api.V3.Movies
{
    public class MovieStatisticsResource
    {
        public int MovieFileCount { get; set; }
        public int VersionCount { get; set; }
        public int FulfilledVersionCount { get; set; }
        public long SizeOnDisk { get; set; }
        public List<string> ReleaseGroups { get; set; }
        public List<Quality> MovieFileQualities { get; set; }
    }

    public static class MovieStatisticsResourceMapper
    {
        public static MovieStatisticsResource ToResource(this MovieStatistics model)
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
                SizeOnDisk = model.SizeOnDisk,
                ReleaseGroups = model.ReleaseGroups,
                MovieFileQualities = model.MovieFileQualities,
            };
        }
    }
}
