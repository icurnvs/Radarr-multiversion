using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Parser.Model;
using Radarr.Http;
using Radarr.Http.REST;

namespace Radarr.Api.V3.Queue
{
    [V3ApiController("queue")]
    public class QueueActionController : Controller
    {
        private readonly IPendingReleaseService _pendingReleaseService;
        private readonly IDownloadService _downloadService;

        public QueueActionController(IPendingReleaseService pendingReleaseService,
                                     IDownloadService downloadService)
        {
            _pendingReleaseService = pendingReleaseService;
            _downloadService = downloadService;
        }

        [HttpPost("grab/{id:int}")]
        public async Task<Results<Ok<object>, NotFound>> Grab([FromRoute] int id)
        {
            var pendingRelease = _pendingReleaseService.FindPendingQueueItem(id);

            if (pendingRelease == null)
            {
                throw new NotFoundException();
            }

            await GrabPending(pendingRelease.RemoteMovie);

            return TypedResults.Ok<object>(new { });
        }

        private Task GrabPending(RemoteMovie remote)
        {
            if (remote.MovieVersionId.HasValue)
            {
                // An explicit queue action can bypass the timer, never the version or upgrade checks.
                remote.ReleaseSource = ReleaseSourceType.UserInvokedSearch;
            }

            return _downloadService.DownloadReport(remote, null);
        }

        [HttpPost("grab/bulk")]
        [Consumes("application/json")]
        public async Task<Results<Ok<object>, NotFound>> Grab([FromBody] QueueBulkResource resource)
        {
            var pending = resource.Ids.Distinct().Select(_pendingReleaseService.FindPendingQueueItem).ToList();
            if (pending.Any(item => item == null))
            {
                throw new NotFoundException();
            }

            foreach (var item in pending)
            {
                await GrabPending(item.RemoteMovie);
            }

            return TypedResults.Ok<object>(new { });
        }
    }
}
