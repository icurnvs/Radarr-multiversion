using System;
using NzbDrone.Core.Movies;
using Radarr.Http.REST;

namespace Radarr.Api.V3.Movies
{
    public class MovieVersionResource : RestResource
    {
        public int MovieId { get; set; }
        public string Label { get; set; }
        public string Cut { get; set; }
        public string Presentation { get; set; }
        public bool? Remastered { get; set; }
        public int? Resolution { get; set; }
        public int QualityProfileId { get; set; }
        public bool Monitored { get; set; } = true;
        public bool IsDefault { get; set; }
        public int Revision { get; set; }
        public DateTime? LastSearchTime { get; set; }
        public int? MovieFileId { get; set; }
        public string RelativePath { get; set; }
        public bool WantedMissing { get; set; }
        public bool WantedCutoff { get; set; }
        public string UpgradeReason { get; set; }
        public bool NeedsReview { get; set; }
        public string State => NeedsReview ? "review" : MovieFileId.HasValue ? "available" : "missing";

        public MovieVersion ToModel()
        {
            // Ownership and review status may only be changed through explicit file actions.
            return new MovieVersion
            {
                Id = Id,
                MovieId = MovieId,
                Label = Label,
                Cut = Cut,
                Presentation = Presentation,
                Remastered = Remastered,
                Resolution = Resolution,
                QualityProfileId = QualityProfileId,
                Monitored = Monitored,
                IsDefault = IsDefault,
                Revision = Revision
            };
        }
    }

    public class MovieVersionAssignmentResource
    {
        public int MovieFileId { get; set; }
        public int Revision { get; set; }
        public int? SourceVersionId { get; set; }
    }

    public static class MovieVersionResourceMapper
    {
        public static MovieVersionResource ToResource(this MovieVersion version, MovieVersionStatus status = default)
        {
            return new MovieVersionResource
            {
                Id = version.Id,
                MovieId = version.MovieId,
                Label = version.Label,
                Cut = version.Cut,
                Presentation = version.Presentation,
                Remastered = version.Remastered,
                Resolution = version.Resolution,
                QualityProfileId = version.QualityProfileId,
                Monitored = version.Monitored,
                IsDefault = version.IsDefault,
                Revision = version.Revision,
                LastSearchTime = version.LastSearchTime,
                MovieFileId = version.MovieFileId,
                RelativePath = version.RelativePath,
                WantedMissing = status.Missing,
                WantedCutoff = status.CutoffUnmet,
                UpgradeReason = status.UpgradeReason,
                NeedsReview = version.NeedsReview
            };
        }
    }
}
