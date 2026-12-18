using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Download.Aggregation;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.DecisionEngine
{
    public interface IMakeDownloadDecision
    {
        List<DownloadDecision> GetRssDecision(List<ReleaseInfo> reports, bool pushedRelease = false);
        List<DownloadDecision> GetSearchDecision(List<ReleaseInfo> reports, SearchCriteriaBase searchCriteriaBase);
    }

    public class DownloadDecisionMaker : IMakeDownloadDecision
    {
        private readonly IEnumerable<IDownloadDecisionEngineSpecification> _specifications;
        private readonly IParsingService _parsingService;
        private readonly ICustomFormatCalculationService _formatCalculator;
        private readonly IRemoteMovieAggregationService _aggregationService;
        private readonly IMediaFileService _files;
        private readonly Logger _logger;

        public DownloadDecisionMaker(IEnumerable<IDownloadDecisionEngineSpecification> specifications,
                                     IParsingService parsingService,
                                     ICustomFormatCalculationService formatCalculator,
                                     IRemoteMovieAggregationService aggregationService,
                                     IMediaFileService files,
                                     Logger logger)
        {
            _specifications = specifications;
            _parsingService = parsingService;
            _formatCalculator = formatCalculator;
            _aggregationService = aggregationService;
            _files = files;
            _logger = logger;
        }

        public List<DownloadDecision> GetRssDecision(List<ReleaseInfo> reports, bool pushedRelease = false)
        {
            return GetDecisions(reports, pushedRelease).ToList();
        }

        public List<DownloadDecision> GetSearchDecision(List<ReleaseInfo> reports, SearchCriteriaBase searchCriteriaBase)
        {
            return GetDecisions(reports, false, searchCriteriaBase).ToList();
        }

        private IEnumerable<DownloadDecision> GetDecisions(List<ReleaseInfo> reports, bool pushedRelease = false, SearchCriteriaBase searchCriteria = null)
        {
            if (reports.Any())
            {
                _logger.ProgressInfo("Processing {0} releases", reports.Count);
            }
            else
            {
                _logger.ProgressInfo("No results found");
            }

            var filesByMovie = new Dictionary<int, List<MovieFile>>();
            var reportNumber = 1;

            foreach (var report in reports)
            {
                DownloadDecision decision = null;
                ParsedMovieInfo parsedMovieInfo = null;
                _logger.ProgressTrace("Processing release {0}/{1}", reportNumber, reports.Count);
                _logger.Debug("Processing release '{0}' from '{1}'", report.Title, report.Indexer);

                try
                {
                    parsedMovieInfo = Parser.Parser.ParseMovieTitle(report.Title);

                    if (parsedMovieInfo != null && !parsedMovieInfo.PrimaryMovieTitle.IsNullOrWhiteSpace())
                    {
                        var remoteMovie = _parsingService.Map(parsedMovieInfo, report.ImdbId.ToString(), report.TmdbId, searchCriteria);
                        remoteMovie.Release = report;
                        remoteMovie.ReleaseSource = GetReleaseSource(pushedRelease, searchCriteria);

                        if (remoteMovie.Movie == null)
                        {
                            decision = new DownloadDecision(remoteMovie, new DownloadRejection(DownloadRejectionReason.UnknownMovie, pushedRelease ? "Unknown Movie. Unable to match to existing movie in Library using release title." : "Unknown Movie. Unable to match to correct movie using release title."));
                        }
                        else
                        {
                            _aggregationService.Augment(remoteMovie);
                            decision = EvaluateRelease(remoteMovie, pushedRelease, searchCriteria, filesByMovie);
                        }
                    }

                    if (searchCriteria != null)
                    {
                        if (parsedMovieInfo == null)
                        {
                            parsedMovieInfo = new ParsedMovieInfo
                            {
                                Languages = LanguageParser.ParseLanguages(report.Title),
                                Quality = QualityParser.ParseQuality(report.Title)
                            };
                        }

                        if (parsedMovieInfo.PrimaryMovieTitle.IsNullOrWhiteSpace())
                        {
                            var remoteMovie = new RemoteMovie
                            {
                                Release = report,
                                ReleaseSource = GetReleaseSource(pushedRelease, searchCriteria),
                                ParsedMovieInfo = parsedMovieInfo,
                                Languages = parsedMovieInfo.Languages,
                            };

                            decision = new DownloadDecision(remoteMovie, new DownloadRejection(DownloadRejectionReason.UnableToParse, "Unable to parse release"));
                        }
                    }
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Couldn't process release.");

                    parsedMovieInfo ??= new ParsedMovieInfo
                    {
                        Languages = LanguageParser.ParseLanguages(report.Title),
                        Quality = QualityParser.ParseQuality(report.Title)
                    };

                    var remoteMovie = new RemoteMovie
                    {
                        Release = report,
                        ReleaseSource = GetReleaseSource(pushedRelease, searchCriteria),
                        ParsedMovieInfo = parsedMovieInfo,
                        Languages = parsedMovieInfo.Languages,
                    };
                    decision = new DownloadDecision(remoteMovie, new DownloadRejection(DownloadRejectionReason.Error, "Unexpected error processing release"));
                }

                reportNumber++;

                if (decision != null)
                {
                    if (decision.Rejections.Any())
                    {
                        _logger.Debug("Release '{0}' from '{1}' rejected for the following reasons: {2}", report.Title, report.Indexer, string.Join(", ", decision.Rejections));
                    }
                    else
                    {
                        _logger.Debug("Release '{0}' from '{1}' accepted", report.Title, report.Indexer);
                    }

                    yield return decision;
                }
            }
        }

        private DownloadDecision EvaluateRelease(RemoteMovie remote, bool pushed, SearchCriteriaBase criteria, Dictionary<int, List<MovieFile>> filesByMovie)
        {
            var movie = remote.Movie;
            var release = remote.Release;
            if (movie.RequiresVersionSelection || criteria?.MovieVersionId != null || release.PendingMovieVersionId.HasValue)
            {
                var result = MovieVersionMatcher.MatchRelease(movie, remote);
                var requestedId = release.PendingMovieVersionId ?? criteria?.MovieVersionId;
                var target = requestedId.HasValue ? movie.Versions.Find(v => v.Id == requestedId) : result.Version;
                remote.MovieVersionId = requestedId ?? target?.Id;
                remote.MovieVersionRevision = release.PendingMovieVersionRevision ?? target?.Revision;
                remote.MovieVersionLabel = target?.Label;
                remote.MovieVersionMatchReason = result.Reason;

                string rejection = null;
                if (release.PendingMovieId.HasValue &&
                    (movie.Id != release.PendingMovieId || release.PendingMovieVersionId != target?.Id ||
                     release.PendingMovieVersionRevision != target?.Revision))
                {
                    rejection = "The delayed release's movie version changed. Search again.";
                }
                else if (target == null || target.Id != result.Version?.Id)
                {
                    rejection = target != null && result.Version != null
                        ? $"This release belongs to {result.Version.Label}. You requested {target.Label}."
                        : result.Reason;
                }
                else if (criteria?.MovieVersionId != null && movie.Id != criteria.Movie.Id)
                {
                    rejection = "The release belongs to another movie.";
                }
                else
                {
                    rejection = MovieVersionMatcher.IneligibleReason(movie, target);
                }

                if (rejection == null)
                {
                    MovieFile file = null;
                    if (target.MovieFileId.HasValue)
                    {
                        if (!filesByMovie.TryGetValue(movie.Id, out var files))
                        {
                            files = _files.GetFilesByMovie(movie.Id);
                            filesByMovie[movie.Id] = files;
                        }

                        file = files.Find(f => f.Id == target.MovieFileId && f.MovieVersionId == target.Id);
                        if (file == null)
                        {
                            rejection = "The assigned movie file changed. Search again.";
                        }
                    }

                    if (rejection == null)
                    {
                        remote.Movie = movie.ForVersion(target, file);
                    }
                }

                if (rejection != null)
                {
                    remote.MovieVersionMatchReason = rejection;
                    remote.DownloadAllowed = false;
                    return new DownloadDecision(remote, new DownloadRejection(DownloadRejectionReason.MovieVersionRequired, rejection));
                }
            }
            else if (release.PendingMovieId.HasValue && release.PendingMovieId != movie.Id)
            {
                return new DownloadDecision(remote, new DownloadRejection(DownloadRejectionReason.WrongMovie, "The delayed release belongs to another movie."));
            }

            remote.CustomFormats = _formatCalculator.ParseCustomFormat(remote, release.Size);
            remote.CustomFormatScore = remote.Movie.QualityProfile?.CalculateCustomFormatScore(remote.CustomFormats) ?? 0;
            remote.DownloadAllowed = true;
            _logger.Trace("Custom Format Score of '{0}' [{1}] calculated for '{2}'", remote.CustomFormatScore, remote.CustomFormats?.ConcatToString(), release.Title);
            return GetDecisionForReport(remote, new ReleaseDecisionInformation(pushed, criteria));
        }

        private DownloadDecision GetDecisionForReport(RemoteMovie remoteMovie, ReleaseDecisionInformation information)
        {
            var reasons = Array.Empty<DownloadRejection>();

            foreach (var specifications in _specifications.GroupBy(v => v.Priority).OrderBy(v => v.Key))
            {
                reasons = specifications.Select(c => EvaluateSpec(c, remoteMovie, information))
                                        .Where(c => c != null)
                                        .ToArray();

                if (reasons.Any())
                {
                    break;
                }
            }

            return new DownloadDecision(remoteMovie, reasons.ToArray());
        }

        private DownloadRejection EvaluateSpec(IDownloadDecisionEngineSpecification spec, RemoteMovie remoteMovie, ReleaseDecisionInformation information)
        {
            try
            {
                var result = spec.IsSatisfiedBy(remoteMovie, information);

                if (!result.Accepted)
                {
                    return new DownloadRejection(result.Reason, result.Message, spec.Type);
                }
            }
            catch (NotImplementedException)
            {
                _logger.Trace("Spec " + spec.GetType().Name + " does not care about movies.");
            }
            catch (Exception e)
            {
                e.Data.Add("report", remoteMovie.Release.ToJson());
                e.Data.Add("parsed", remoteMovie.ParsedMovieInfo.ToJson());
                _logger.Error(e, "Couldn't evaluate decision on {0}, with spec: {1}", remoteMovie.Release.Title, spec.GetType().Name);
                return new DownloadRejection(DownloadRejectionReason.DecisionError, $"{spec.GetType().Name}: {e.Message}");
            }

            return null;
        }

        private ReleaseSourceType GetReleaseSource(bool pushedRelease, SearchCriteriaBase searchCriteria = null)
        {
            if (searchCriteria == null)
            {
                return pushedRelease ? ReleaseSourceType.ReleasePush : ReleaseSourceType.Rss;
            }

            if (searchCriteria.InteractiveSearch)
            {
                return ReleaseSourceType.InteractiveSearch;
            }
            else if (searchCriteria.UserInvokedSearch)
            {
                return ReleaseSourceType.UserInvokedSearch;
            }
            else
            {
                return ReleaseSourceType.Search;
            }
        }
    }
}
