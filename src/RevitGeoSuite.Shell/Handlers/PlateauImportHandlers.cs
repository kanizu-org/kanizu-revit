using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

public sealed class PlateauScanFolderHandler : IRpcHandler
{
    private readonly JobManager jobs;

    public PlateauScanFolderHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "plateau.scanFolder";

    public Task<object?> HandleAsync(object? payload)
    {
        var path = (payload as JObject)?.Value<string>("path");
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Path is required.");
        }

        // Enumerating the tile grid is pure file-name work (no parsing, no Revit API), so it runs on
        // the thread pool and returns near-instantly. Parsing every file just to count features loads
        // the whole municipality into memory, which is what crashed large 3D imports.
        string jobId = jobs.Start((ct, progress) =>
        {
            var tileFiles = new PlateauFolderScanService(new CityGmlParser()).EnumerateTileFiles(path!, ct);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<object?>(new { tiles = BuildTileList(tileFiles) });
        });

        return Task.FromResult<object?>(new JobStarted { JobId = jobId });
    }

    // Only leaf tiles are selectable, so a coarse parent (a "tran" or "dem" file named "533945") never draws one
    // ~10 km cell over every 1 km tile inside it. Its features still import with the tiles it covers, and its
    // themes are listed on them, because the scan pulls a coarser file in by mesh-code prefix.
    private static object[] BuildTileList(IReadOnlyList<PlateauTileFileSummary> tileFiles)
    {
        var meshCalculator = new JapanMeshCalculator();
        return PlateauFolderScanService.SelectableTiles(tileFiles)
            .Select(t => new
            {
                id = t.TileId,
                fileSize = t.FileSizeBytes,
                themes = t.Themes,
                unthemedFiles = t.HasUnthemedFiles,
                geometry = BuildTileGeometry(t.TileId, meshCalculator)
            })
            .ToArray();
    }

    private static object? BuildTileGeometry(string tileId, JapanMeshCalculator meshCalculator)
    {
        if (string.IsNullOrWhiteSpace(tileId)) return null;

        MeshBounds bounds;
        try
        {
            bounds = meshCalculator.GetBounds(new MeshCode { Value = tileId });
        }
        catch
        {
            return null;
        }

        return new
        {
            type = "Polygon",
            coordinates = new[]
            {
                new[]
                {
                    new[] { bounds.WestLongitude, bounds.SouthLatitude },
                    new[] { bounds.EastLongitude, bounds.SouthLatitude },
                    new[] { bounds.EastLongitude, bounds.NorthLatitude },
                    new[] { bounds.WestLongitude, bounds.NorthLatitude },
                    new[] { bounds.WestLongitude, bounds.SouthLatitude }
                }
            }
        };
    }
}
