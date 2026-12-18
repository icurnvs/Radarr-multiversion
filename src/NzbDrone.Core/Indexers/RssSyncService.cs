using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Indexers
{
    public class RssSyncService : IExecute<RssSyncCommand>
    {
        private readonly IFetchAndParseRss _rssFetcherAndParser;
        private readonly IMakeDownloadDecision _downloadDecisionMaker;
        private readonly IProcessDownloadDecisions _processDownloadDecisions;
        private readonly IPendingReleaseService _pendingReleaseService;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        public RssSyncService(IFetchAndParseRss rssFetcherAndParser,
                              IMakeDownloadDecision downloadDecisionMaker,
                              IProcessDownloadDecisions processDownloadDecisions,
                              IPendingReleaseService pendingReleaseService,
                              IEventAggregator eventAggregator,
                              Logger logger)
        {
            _rssFetcherAndParser = rssFetcherAndParser;
            _downloadDecisionMaker = downloadDecisionMaker;
            _processDownloadDecisions = processDownloadDecisions;
            _pendingReleaseService = pendingReleaseService;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        private async Task<ProcessedDecisions> Sync()
        {
            _logger.ProgressInfo("Starting RSS Sync");

            var rssReleases = await _rssFetcherAndParser.Fetch();
            var pendingReleases = _pendingReleaseService.GetPending();

            var reports = MergeReports(rssReleases, pendingReleases);
            var decisions = _downloadDecisionMaker.GetRssDecision(reports);
            var processed = await _processDownloadDecisions.ProcessDecisions(decisions);

            if (processed.Pending.Any())
            {
                _logger.ProgressInfo("RSS Sync Completed. Reports found: {0}, Reports grabbed: {1}, Reports pending: {2}", reports.Count, processed.Grabbed.Count, processed.Pending.Count);
            }
            else
            {
                _logger.ProgressInfo("RSS Sync Completed. Reports found: {0}, Reports grabbed: {1}", reports.Count, processed.Grabbed.Count);
            }

            return processed;
        }

        private static List<ReleaseInfo> MergeReports(List<ReleaseInfo> incoming, List<ReleaseInfo> pending)
        {
            // Re-evaluate the saved intent even when the release is still in the feed. A fresh
            // copy without that intent could silently select a different version after an edit.
            var reports = new List<ReleaseInfo>(pending.Count + incoming.Count);
            var pendingKeys = new HashSet<string>();
            var pendingTargets = new HashSet<(string Key, int? MovieId, int? VersionId, int? Revision)>();
            foreach (var report in pending)
            {
                var key = ReplayKey(report);
                if (key != null)
                {
                    pendingKeys.Add(key);
                    if (!pendingTargets.Add((key, report.PendingMovieId, report.PendingMovieVersionId, report.PendingMovieVersionRevision)))
                    {
                        continue;
                    }
                }

                reports.Add(report);
            }

            reports.AddRange(incoming.Where(report => !pendingKeys.Contains(ReplayKey(report))));
            return reports;
        }

        private static string ReplayKey(ReleaseInfo report)
        {
            var key = ReleaseIdentity.Key(report);
            if (key != null || string.IsNullOrWhiteSpace(report.Title))
            {
                return key;
            }

            // Some legacy reports have neither an indexer GUID nor a download URL.
            return $"legacy:{report.IndexerId}:{report.Indexer}:{report.PublishDate.Ticks}:{report.Title}";
        }

        public void Execute(RssSyncCommand message)
        {
            var processed = Sync().GetAwaiter().GetResult();

            _eventAggregator.PublishEvent(new RssSyncCompleteEvent(processed));
        }
    }
}
