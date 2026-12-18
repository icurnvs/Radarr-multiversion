using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.DecisionEngine.Specifications;

namespace NzbDrone.Core.Movies;

// Version monitoring is independent of the movie switch. The caller filters the parent so
// an explicitly unmonitored Wanted page can still show what resuming a movie would do.
public readonly record struct MovieVersionStatus(bool Missing, bool CutoffUnmet, string UpgradeReason)
{
    public static bool IsMissing(Movie movie, MovieVersion version)
    {
        return Eligible(movie, version) && !version.MovieFileId.HasValue;
    }

    private static bool Eligible(Movie movie, MovieVersion version)
    {
        return MovieVersionMatcher.IneligibleReason(movie, version, checkMovieMonitoring: false) == null;
    }

    public static MovieVersionStatus Evaluate(Movie movie, MovieVersion version, IUpgradableSpecification upgrade, ICustomFormatCalculationService formats)
    {
        if (!Eligible(movie, version))
        {
            return default;
        }

        if (!version.MovieFileId.HasValue)
        {
            return new(true, false, null);
        }

        var profile = version.QualityProfile;
        var file = version.AssignedFile;
        if (!profile.UpgradeAllowed || file?.Quality == null || upgrade == null)
        {
            return default;
        }

        // Use the same profile, quality groups and post-rename score as UpgradeDiskSpecification.
        if (upgrade.QualityCutoffNotMet(profile, file.Quality))
        {
            var index = profile.GetIndex(profile.Cutoff).Index;
            var cutoff = profile.Items[index];
            return new(false, true, $"{file.Quality.Quality.Name} is below the {cutoff.Name ?? cutoff.Quality?.Name} cutoff.");
        }

        if (formats == null || (profile.CutoffFormatScore <= 0 && !profile.FormatItems.Any(f => f.Score < 0)))
        {
            return default;
        }

        var scoped = movie.ForVersion(version, file);
        var matched = profile.FormatItems.Count == 0 ? new List<CustomFormat>() : formats.ParseCustomFormat(scoped.MovieFile);
        return upgrade.CutoffNotMet(profile, file.Quality, matched)
            ? new(false, true, $"Custom format score {profile.CalculateCustomFormatScore(matched)} is below the cutoff of {profile.CutoffFormatScore}.")
            : default;
    }
}
