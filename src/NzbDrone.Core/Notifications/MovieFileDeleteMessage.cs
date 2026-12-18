using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;

namespace NzbDrone.Core.Notifications
{
    public class MovieFileDeleteMessage
    {
        public MovieVersionInfo MovieVersion => MovieVersionInfo.From(Movie, MovieFile?.MovieVersionId);
        public string Message { get; set; }
        public Movie Movie { get; set; }
        public MovieFile MovieFile { get; set; }

        public DeleteMediaFileReason Reason { get; set; }

        public override string ToString()
        {
            return Message;
        }
    }
}
