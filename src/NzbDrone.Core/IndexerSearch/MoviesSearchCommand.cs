using System.Collections.Generic;
using NzbDrone.Core.Messaging.Commands;

namespace NzbDrone.Core.IndexerSearch
{
    public class MoviesSearchCommand : Command
    {
        public List<int> MovieIds { get; set; }
        public int? MovieVersionId { get; set; }
        public List<int> MovieVersionIds { get; set; }
        public int? MovieVersionRevision { get; set; }
        public bool IsRetry { get; set; }

        public override bool SendUpdatesToClient => true;
    }
}
