using System.Collections.Generic;
using System.Linq;
using NzbDrone.Common.Crypto;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.MediaFiles.MovieImport.Manual;
using NzbDrone.Core.Qualities;
using Radarr.Api.V3.CustomFormats;
using Radarr.Api.V3.Movies;
using Radarr.Http.REST;

namespace Radarr.Api.V3.ManualImport
{
    public class ManualImportResource : RestResource
    {
        public string Path { get; set; }
        public string RelativePath { get; set; }
        public string FolderName { get; set; }
        public string Name { get; set; }
        public long Size { get; set; }
        public MovieResource Movie { get; set; }
        public int? MovieVersionId { get; set; }
        public int? MovieVersionRevision { get; set; }
        public int? ExpectedMovieFileId { get; set; }
        public int? MovieFileId { get; set; }
        public string ReleaseGroup { get; set; }
        public QualityModel Quality { get; set; }
        public List<Language> Languages { get; set; }
        public int QualityWeight { get; set; }
        public string DownloadId { get; set; }
        public int? DownloadClientId { get; set; }
        public List<CustomFormatResource> CustomFormats { get; set; }
        public int CustomFormatScore { get; set; }
        public int IndexerFlags { get; set; }
        public IEnumerable<ImportRejectionResource> Rejections { get; set; }
    }

    public static class ManualImportResourceMapper
    {
        public static ManualImportResource ToResource(this ManualImportItem model)
        {
            if (model == null)
            {
                return null;
            }

            var customFormats = model.CustomFormats;
            var versions = model.Movie?.Versions;
            var version = versions?.FirstOrDefault(v => v.Id == model.MovieVersionId ||
                (model.MovieFileId.HasValue && v.MovieFileId == model.MovieFileId));

            if (version == null && !model.MovieVersionId.HasValue && !model.MovieFileId.HasValue && versions?.Count == 1 && model.Movie.RequiresVersionSelection)
            {
                version = versions[0];
            }

            var profile = version?.QualityProfile ?? model.Movie?.QualityProfile;
            var customFormatScore = profile?.CalculateCustomFormatScore(customFormats) ?? 0;

            return new ManualImportResource
            {
                Id = HashConverter.GetHashInt31(model.Path),
                Path = model.Path,
                RelativePath = model.RelativePath,
                FolderName = model.FolderName,
                Name = model.Name,
                Size = model.Size,
                Movie = model.Movie.ToResource(0),
                MovieFileId = model.MovieFileId,
                MovieVersionId = version?.Id,
                MovieVersionRevision = model.MovieVersionRevision ?? version?.Revision,
                ExpectedMovieFileId = version == null ? null : model.ExpectedMovieFileId ?? version.MovieFileId ?? 0,
                ReleaseGroup = model.ReleaseGroup,
                Quality = model.Quality,
                Languages = model.Languages,
                CustomFormats = customFormats.ToResource(false),
                CustomFormatScore = customFormatScore,

                // QualityWeight
                DownloadId = model.DownloadId,
                DownloadClientId = model.DownloadClientId,
                IndexerFlags = model.IndexerFlags,
                Rejections = model.Rejections.Select(r => r.ToResource())
            };
        }

        public static List<ManualImportResource> ToResource(this IEnumerable<ManualImportItem> models)
        {
            return models.Select(ToResource).ToList();
        }
    }

    public class ImportRejectionResource
    {
        public string Reason { get; set; }
        public RejectionType Type { get; set; }
    }

    public static class ImportRejectionResourceMapper
    {
        public static ImportRejectionResource ToResource(this ImportRejection rejection)
        {
            if (rejection == null)
            {
                return null;
            }

            return new ImportRejectionResource
            {
                Reason = rejection.Message,
                Type = rejection.Type
            };
        }
    }
}
