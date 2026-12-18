using System.Collections.Specialized;
using System.Linq;
using NzbDrone.Core.Movies;

namespace NzbDrone.Core.Notifications;

// Carry only version metadata. Never serialize the full profile or the library movie graph.
public sealed class MovieVersionInfo
{
    public int Id { get; private init; }
    public int? Revision { get; private init; }
    public string Label { get; private init; }
    public string Cut { get; private init; }
    public string Presentation { get; private init; }
    public bool? Remastered { get; private init; }
    public int? Resolution { get; private init; }
    public int? QualityProfileId { get; private init; }

    public static MovieVersionInfo From(Movie movie, int? id, int? revision = null, string label = null)
    {
        if (!id.HasValue)
        {
            return null;
        }

        // A blocked download can refer to an earlier revision. Do not describe it using new criteria.
        var target = movie?.Versions?.FirstOrDefault(v => v.Id == id && (!revision.HasValue || v.Revision == revision));
        return new MovieVersionInfo
        {
            Id = id.Value,
            Revision = revision ?? target?.Revision,
            Label = label ?? target?.Label,
            Cut = target?.Cut,
            Presentation = target?.Presentation,
            Remastered = target?.Remastered,
            Resolution = target?.Resolution,
            QualityProfileId = target?.QualityProfileId
        };
    }

    public void AddTo(StringDictionary variables)
    {
        variables.Add("Radarr_MovieVersion_Id", Id.ToString());
        variables.Add("Radarr_MovieVersion_Revision", Revision.ToString());
        variables.Add("Radarr_MovieVersion_Label", Label ?? string.Empty);
        variables.Add("Radarr_MovieVersion_Cut", Cut ?? string.Empty);
        variables.Add("Radarr_MovieVersion_Presentation", Presentation ?? string.Empty);
        variables.Add("Radarr_MovieVersion_Remastered", Remastered.ToString());
        variables.Add("Radarr_MovieVersion_Resolution", Resolution.ToString());
        variables.Add("Radarr_MovieVersion_QualityProfileId", QualityProfileId.ToString());
    }
}
