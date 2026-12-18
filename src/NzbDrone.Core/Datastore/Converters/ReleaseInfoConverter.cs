using System.Text.Json;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Datastore.Converters;

public class ReleaseInfoConverter : EmbeddedDocumentConverter<ReleaseInfo>
{
    public override ReleaseInfo Parse(object value)
    {
        var release = base.Parse(value);

        // The embedded document contains the derived fields. Reading only the base type
        // would discard the info hash used to recognize the same torrent after a restart.
        return release?.DownloadProtocol == DownloadProtocol.Torrent
            ? JsonSerializer.Deserialize<TorrentInfo>((string)value, SerializerSettings)
            : release;
    }
}
