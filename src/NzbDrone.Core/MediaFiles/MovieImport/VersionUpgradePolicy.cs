using System.Linq;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.MovieImport;

public interface IVersionUpgradePolicy
{
    ImportSpecDecision Evaluate(LocalMovie local);
}

// Reuse the search rules with the file that actually arrived, including the score after
// renaming. Evaluate again under the movie lock to catch edits to the profile itself.
public class VersionUpgradePolicy : IVersionUpgradePolicy
{
    private readonly IUpgradableSpecification _upgradable;
    private readonly ICustomFormatCalculationService _formats;

    public VersionUpgradePolicy(IUpgradableSpecification upgradable, ICustomFormatCalculationService formats)
    {
        _upgradable = upgradable;
        _formats = formats;
    }

    public ImportSpecDecision Evaluate(LocalMovie local)
    {
        var profile = local.VersionProfile;
        var quality = local.Quality?.Quality;
        if (quality == null || quality == Quality.Unknown ||
            profile?.Items?.Any(item => item.Allowed && item.GetQualities().Contains(quality)) != true)
        {
            return ImportSpecDecision.Reject(ImportRejectionReason.NotQualityUpgrade, "This file's quality is not allowed by the selected version's profile.");
        }

        var score = profile.CalculateCustomFormatScore(local.CustomFormats);
        var beforeRename = profile.CalculateCustomFormatScore(local.OriginalFileNameCustomFormats);
        if (score < profile.MinFormatScore)
        {
            return ImportSpecDecision.Reject(ImportRejectionReason.NotCustomFormatUpgrade,
                "Custom format score {0} is below the version's minimum of {1} after renaming.",
                score,
                profile.MinFormatScore);
        }

        var current = local.VersionFile;
        if (current == null)
        {
            return ImportSpecDecision.Accept();
        }

        if (current.MovieVersionId != local.MovieVersionId || current.Id != local.ExpectedMovieFileId)
        {
            return ImportSpecDecision.Reject(ImportRejectionReason.MovieVersionRequired, "The previous version file has changed.");
        }

        var formats = _formats.ParseCustomFormat(current.ForDecision(local.Movie));
        if (!_upgradable.CutoffNotMet(profile, current.Quality, formats, local.Quality) ||
            !_upgradable.IsUpgradeAllowed(profile, current.Quality, formats, local.Quality, local.CustomFormats))
        {
            return ImportSpecDecision.Reject(ImportRejectionReason.NotQualityUpgrade, "This version meets its cutoff or does not allow the upgrade.");
        }

        var reason = _upgradable.IsUpgradable(profile, current.Quality, formats, local.Quality, local.CustomFormats);
        if (reason == UpgradeableRejectReason.None)
        {
            return ImportSpecDecision.Accept();
        }

        var currentScore = profile.CalculateCustomFormatScore(formats);
        if (score <= currentScore && beforeRename > currentScore)
        {
            return ImportSpecDecision.Reject(ImportRejectionReason.NotCustomFormatUpgradeAfterRename,
                "The custom format score would change from {0} to {1} after renaming. This version already scores {2}.",
                beforeRename,
                score,
                currentScore);
        }

        return ImportSpecDecision.Reject(ImportRejectionReason.NotQualityUpgrade, "This download no longer upgrades the selected version ({0}).", reason);
    }
}
