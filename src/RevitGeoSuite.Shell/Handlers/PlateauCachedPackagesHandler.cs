using System;
using System.Linq;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Cache;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// Read-only RPC listing extracted PLATEAU CityGML packages in the Kanizu desktop cache.
/// Runs off the caller/Revit UI thread with no project dependency, network access, or writes.
/// </summary>
public sealed class PlateauCachedPackagesHandler : IRpcHandler
{
    private readonly Func<KanizuPlateauCacheListing> listPackages;

    public PlateauCachedPackagesHandler(Func<KanizuPlateauCacheListing>? listPackages = null)
    {
        this.listPackages = listPackages ?? (() => KanizuPlateauCache.ListPackages());
    }

    public string Method => "plateau.cachedPackages";

    public Task<object?> HandleAsync(object? payload)
    {
        return Task.Run<object?>(() =>
        {
            KanizuPlateauCacheListing listing = listPackages();
            return new PlateauCachedPackagesResponse
            {
                Packages = listing.Packages
                    .Select(package => new PlateauCachedPackage
                    {
                        Code = package.Code,
                        Year = package.Year,
                        FolderPath = package.FolderPath,
                        FileCount = package.FileCount
                    })
                    .ToArray(),
                Incomplete = listing.Incomplete
            };
        });
    }
}
