using NzbDrone.Common.Messaging;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Download
{
    public class MovieGrabbedEvent : IEvent
    {
        public RemoteMovie Movie { get; private set; }
        public int? MovieVersionId { get; }
        public int? MovieVersionRevision { get; }
        public string MovieVersionLabel { get; }
        public string OriginalReleaseTitle { get; }
        public int DownloadClientId { get; set; }
        public string DownloadClient { get; set; }
        public string DownloadClientName { get; set; }
        public string DownloadId { get; set; }

        public MovieGrabbedEvent(RemoteMovie movie, string originalReleaseTitle = null)
        {
            Movie = movie;
            MovieVersionId = movie.MovieVersionId;
            MovieVersionRevision = movie.MovieVersionRevision;
            MovieVersionLabel = movie.MovieVersionLabel;
            OriginalReleaseTitle = originalReleaseTitle ?? movie.Release?.Title;
        }
    }
}
