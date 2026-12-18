using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Movies;

public sealed record MovieVersionEvidence(string Source, string Title, int? Resolution = null, string Edition = null);

public sealed record MovieVersionMatch(MovieVersion Version, string Reason);

public static class MovieVersionMatcher
{
    private static readonly Regex Separators = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);
    private static readonly Regex Director = new(@"\bdirector(?: ?s)?(?: (?:cut|edition|version))?\b", RegexOptions.Compiled);
    private static readonly Regex CutSuffix = new(@"\b(theatrical|extended|uncut|unrated|final|assembly|special|ultimate|redux|collector?s) (?:cut|edition|version)\b", RegexOptions.Compiled);
    private static readonly Regex OriginalMaster = new(@"\b(?:original master|unremastered|non remaster(?:ed)?|not remastered)\b", RegexOptions.Compiled);
    private static readonly Regex ResolutionLabel = new(@"\b(?:480|576|720|1080|2160|4320)[pi]\b", RegexOptions.Compiled);
    private static readonly string[] KnownCuts = { "director", "theatrical", "extended", "uncut", "unrated", "final cut", "assembly cut", "special edition", "redux" };

    internal static string Normalize(string text)
    {
        return Separators.Replace((text ?? string.Empty).ToLowerInvariant().Replace("'", "").Replace("’", ""), " ").Trim();
    }

    internal static string NormalizeCut(string value)
    {
        return CutSuffix.Replace(Director.Replace(Normalize(value), "director"), "$1");
    }

    public static MovieVersionMatch MatchRelease(Movie movie, RemoteMovie remote)
    {
        var info = remote.ParsedMovieInfo;
        var result = Match(movie,
            new MovieVersionEvidence("release", remote.Release.Title, Edition: info?.Edition),
            new MovieVersionEvidence("indexer", remote.Release.Resolution));
        if (result.Version?.Resolution is int resolution && info?.Quality?.Quality?.Resolution != resolution)
        {
            return new(null, $"The parsed quality does not confirm the {resolution}p version.");
        }

        return result;
    }

    public static string IneligibleReason(Movie movie, MovieVersion target, bool checkMovieMonitoring = true)
    {
        if ((checkMovieMonitoring && !movie.Monitored) || !target.Monitored)
        {
            return "Monitoring is paused for this movie or version.";
        }

        if (target.NeedsReview || (!target.HasCriteria && movie.HasUnassignedFiles))
        {
            return "Review the file assignment before downloading this version.";
        }

        if (target.QualityProfile == null)
        {
            return "This version needs a valid quality profile.";
        }

        return null;
    }

    public static MovieVersionMatch Match(Movie movie, params MovieVersionEvidence[] evidence)
    {
        var cuts = new HashSet<string>();
        var presentations = new HashSet<string>();
        var masters = new HashSet<bool>();
        var resolutions = new HashSet<int>();
        var configuredCuts = movie.Versions.Select(v => v.Cut).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        var configuredPresentations = movie.Versions.Select(v => Normalize(v.Presentation)).Where(p => p.Length > 0).ToList();
        var movieTitle = Normalize(movie.Title);
        var sources = new List<string>();

        foreach (var item in evidence)
        {
            if (item == null)
            {
                continue;
            }

            var text = Normalize(item.Title);
            if (movieTitle.Length > 0 && (text == movieTitle || text.StartsWith(movieTitle + " ", StringComparison.Ordinal)))
            {
                text = text[movieTitle.Length..].TrimStart();
            }

            var edition = Normalize(item.Edition);
            if (edition != movieTitle && !Contains(movieTitle, edition))
            {
                text = $"{text} {edition}".Trim();
            }

            // Keep observations separate. A disagreement cannot be fixed by a better score.
            var normalized = NormalizeCut(text);
            foreach (var cut in KnownCuts.Concat(configuredCuts))
            {
                var key = NormalizeCut(cut);
                var isGenericWord = key is "final" or "special" or "assembly";
                if (isGenericWord ? Contains(text, Normalize(cut)) : Contains(normalized, key))
                {
                    cuts.Add(key);
                }
            }

            foreach (var presentation in configuredPresentations.Append("imax").Append("open matte"))
            {
                if (Contains(text, presentation))
                {
                    presentations.Add(presentation);
                }
            }

            if (OriginalMaster.IsMatch(text))
            {
                masters.Add(false);
                text = OriginalMaster.Replace(text, " ");
            }

            if (Contains(text, "remastered") || Contains(text, "remaster"))
            {
                masters.Add(true);
            }

            foreach (Match label in ResolutionLabel.Matches(text))
            {
                resolutions.Add(int.Parse(label.Value[..^1]));
            }

            var parsed = (int)QualityParser.ParseResolution(text);
            if (parsed > 0)
            {
                resolutions.Add(parsed);
            }

            if (item.Resolution is > 0)
            {
                resolutions.Add(item.Resolution.Value);
            }

            if (text.Length != 0 || item.Resolution is > 0)
            {
                sources.Add(item.Source);
            }
        }

        var observed = cuts.Concat(presentations)
            .Concat(masters.Select(m => m ? "remastered" : "original master"))
            .Concat(resolutions.Select(r => $"{r}p")).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var description = observed.Count == 0 ? "no edition or resolution evidence" : string.Join(", ", observed);

        if (cuts.Count > 1 || presentations.Count > 1 || masters.Count > 1 || resolutions.Count > 1)
        {
            return new(null, $"Conflicting version evidence from {string.Join(", ", sources)} ({description}). Review the files manually.");
        }

        var matches = movie.Versions.Where(v =>
            (v.Cut == null || cuts.Contains(NormalizeCut(v.Cut))) &&
            (v.Presentation == null || presentations.Contains(Normalize(v.Presentation))) &&
            (!v.Remastered.HasValue || masters.Contains(v.Remastered.Value)) &&
            (!v.Resolution.HasValue || resolutions.Contains(v.Resolution.Value))).ToList();

        // Compare sets of constraints, not their sizes. Monitoring and cutoff apply only after ownership.
        var owners = matches.Where(v => !matches.Any(other => MoreSpecific(other, v))).ToList();
        if (owners.Count == 0)
        {
            return new(null, $"No configured version matches {description}. Missing labels are unknown.");
        }

        if (owners.Count > 1)
        {
            var labels = owners.Select(v => v.Label).OrderBy(s => s, StringComparer.Ordinal);
            return new(null, $"Ambiguous version ({description}): {string.Join(", ", labels)}. Choose a version manually.");
        }

        return new(owners[0], $"Matched {owners[0].Label} ({description}).");
    }

    private static bool Contains(string text, string phrase)
    {
        return phrase.Length > 0 && $" {text} ".Contains($" {phrase} ", StringComparison.Ordinal);
    }

    private static bool MoreSpecific(MovieVersion a, MovieVersion b)
    {
        // All candidates already agree on every constrained axis.
        var left = Axes(a);
        var right = Axes(b);
        return left != right && (left & right) == right;
    }

    private static int Axes(MovieVersion version)
    {
        return (version.Cut == null ? 0 : 1) | (version.Presentation == null ? 0 : 2) |
               (version.Remastered.HasValue ? 4 : 0) | (version.Resolution.HasValue ? 8 : 0);
    }
}
