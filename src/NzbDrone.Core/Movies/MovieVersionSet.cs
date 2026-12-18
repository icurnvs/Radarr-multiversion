using System.Collections.Generic;
using NzbDrone.Core.Datastore;

namespace NzbDrone.Core.Movies;

public class MovieVersionSet : ModelBase
{
    public string Name { get; set; }
    public int Revision { get; set; }
    public List<MovieVersion> Versions { get; set; } = new();
}

public class MovieVersionSetResult
{
    public int MovieId { get; set; }
    public List<MovieVersion> Added { get; } = new();
    public List<MovieVersion> Skipped { get; } = new();
}
