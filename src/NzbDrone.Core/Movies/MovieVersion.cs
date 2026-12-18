using System;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Profiles.Qualities;

namespace NzbDrone.Core.Movies;

public class MovieVersion : ModelBase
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
    public bool NeedsReview { get; set; }
    public int Revision { get; set; }
    public DateTime? LastSearchTime { get; set; }

    // The file owns the association. These fields are projected for reads only.
    internal MovieFile AssignedFile { get; set; }
    public int? MovieFileId { get; set; }
    public string RelativePath { get; set; }
    public QualityProfile QualityProfile { get; set; }
    public bool HasCriteria => Cut != null || Presentation != null || Remastered.HasValue || Resolution.HasValue;
}
