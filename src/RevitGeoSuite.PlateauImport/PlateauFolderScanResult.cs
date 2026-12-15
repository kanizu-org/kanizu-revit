using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.PlateauImport;

public sealed class PlateauFolderScanResult
{
    public string FolderPath { get; set; } = string.Empty;

    public string SearchRootPath { get; set; } = string.Empty;

    public bool IsRecursivePackageScan { get; set; }

    public IReadOnlyCollection<string> SupportedFilePaths { get; set; } = new string[0];

    public IReadOnlyCollection<PlateauCityModel> CityModels { get; set; } = new PlateauCityModel[0];

    public IReadOnlyCollection<string> WarningMessages { get; set; } = new string[0];

    /// <summary>
    /// Selected files that were left out because they could not be parsed or none of their supported
    /// features had usable geometry. Their content is missing from <see cref="CityModels"/>.
    /// </summary>
    public IReadOnlyCollection<string> UnreadableFilePaths { get; set; } = new string[0];

    public bool IsFromCache { get; set; }

    /// <summary>
    /// The folder belongs to a grid (partial) package: it holds only some meshes of its source, so nothing missing
    /// from it may be treated as removed. Set from the package marker alone, whatever the individual files say.
    /// </summary>
    public bool IsPartialPackage { get; set; }

    /// <summary>Keep the scan and its warnings intact in the cache. Mixed files can contribute several themes.</summary>
    public PlateauFolderScanResult ForFeatureTypes(IReadOnlyCollection<PlateauFeatureType> types)
    {
        var models = new List<PlateauCityModel>();
        foreach (var model in CityModels)
        {
            // Terrain files are added only for sampling. Their other contents must never
            // change which context features are replaced when the geometry mode changes.
            bool terrain = PlateauFolderScanService.TryExtractThemeFromPath(
                model.SourcePath, SearchRootPath, IsRecursivePackageScan) == "dem";
            bool Include(PlateauFeatureType kind) =>
                (!terrain || kind == PlateauFeatureType.Relief) && types.Contains(kind);

            if (model.Features.All(feature => Include(feature.FeatureType))
                && model.RejectedFeatureTypes.All(Include))
            {
                models.Add(model);
                continue;
            }

            var features = model.Features.Where(feature => Include(feature.FeatureType)).ToArray();
            var rejected = model.RejectedFeatureTypes.Where(Include).ToArray();
            if (features.Length == 0 && rejected.Length == 0) continue;
            models.Add(new PlateauCityModel
            {
                SourcePath = model.SourcePath,
                FileTileId = model.FileTileId,
                SrsName = model.SrsName,
                EpsgCode = model.EpsgCode,
                Features = features,
                RejectedFeatureTypes = rejected
            });
        }

        return new PlateauFolderScanResult
        {
            FolderPath = FolderPath,
            SearchRootPath = SearchRootPath,
            IsRecursivePackageScan = IsRecursivePackageScan,
            SupportedFilePaths = SupportedFilePaths,
            CityModels = models,
            WarningMessages = WarningMessages,
            UnreadableFilePaths = UnreadableFilePaths,
            IsFromCache = IsFromCache,
            IsPartialPackage = IsPartialPackage
        };
    }
}
