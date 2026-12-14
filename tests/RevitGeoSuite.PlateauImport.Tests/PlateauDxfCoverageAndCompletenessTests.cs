using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Mvt;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.PlateauImport.Online;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Completeness guards for local and online linked DXF refreshes:
/// partial/failed grids (SkippedFeatures, IncompleteScan, partial category, missing MVT dataset/URL,
/// failed download, corrupt parse, truncated tiles) may create a link when none exists,
/// but must never replace an earlier complete DXF link.
/// </summary>
public sealed class PlateauDxfCoverageAndCompletenessTests : IDisposable
{
    private const int Zoom = 16;
    private const int TileX = 58499;
    private const int TileY = 24066;
    private const int Extent = 4096;
    private const string UrlTemplate = "https://tiles.test/{z}/{x}/{y}.mvt";

    private static readonly PlateauLinkedDxfFrame Frame = new(1d, 0d, 0d, 1d, 100d, 200d, 25d);

    private readonly string root;
    private readonly string folder;

    public PlateauDxfCoverageAndCompletenessTests()
    {
        root = Path.Combine(Path.GetTempPath(), "plateau-dxf-complete-tests-" + Guid.NewGuid().ToString("N"));
        folder = Path.Combine(root, "Project_PLATEAU");
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Local_plan_with_skipped_features_is_incomplete_even_when_scan_was_clean()
    {
        ContextImportPlan plan = new ContextImportPlan
        {
            IncompleteScan = false,
            SkippedFeatures = new[] { ("53394611", PlateauFeatureType.Building) },
            SelectedTileIds = new[] { "53394611" }
        };

        Assert.False(PlateauLinkedDxfImporter.IsComplete(plan));
        Assert.False(PlateauLinkedDxfImporter.IsComplete(plan, "53394611"));
    }

    [Fact]
    public void Local_per_grid_completeness_isolates_skipped_tile_while_incomplete_scan_blocks_all_tiles()
    {
        ContextImportPlan skippedOne = new ContextImportPlan
        {
            IncompleteScan = false,
            SkippedFeatures = new[] { ("53394612", PlateauFeatureType.Road) },
            SelectedTileIds = new[] { "53394611", "53394612" },
            Shapes = new[]
            {
                BuildShape("53394611", "b1"),
                BuildShape("53394612", "b2")
            }
        };

        Assert.False(PlateauLinkedDxfImporter.IsComplete(skippedOne));
        Assert.True(PlateauLinkedDxfImporter.IsComplete(skippedOne, "53394611"));
        Assert.False(PlateauLinkedDxfImporter.IsComplete(skippedOne, "53394612"));

        List<ContextImportPlan> split = PlateauImportTilesHandler.SplitPlanByTile(skippedOne);
        Assert.Equal(2, split.Count);
        Assert.True(PlateauLinkedDxfImporter.IsComplete(skippedOne, split[0].SelectedTileIds.First()));
        Assert.False(PlateauLinkedDxfImporter.IsComplete(skippedOne, split[1].SelectedTileIds.First()));

        ContextImportPlan incompleteScan = new ContextImportPlan
        {
            IncompleteScan = true,
            SkippedFeatures = Array.Empty<(string, PlateauFeatureType)>(),
            SelectedTileIds = new[] { "53394611", "53394612" },
            Shapes = new[] { BuildShape("53394611", "b1"), BuildShape("53394612", "b2") }
        };

        List<ContextImportPlan> splitScan = PlateauImportTilesHandler.SplitPlanByTile(incompleteScan);
        Assert.All(splitScan, p => Assert.False(PlateauLinkedDxfImporter.IsComplete(incompleteScan, p.SelectedTileIds.First())));
    }

    [Fact]
    public void Local_grid_with_parent_or_blank_skipped_feature_is_marked_incomplete()
    {
        ContextImportPlan parentSkipped = new ContextImportPlan
        {
            IncompleteScan = false,
            SkippedFeatures = new[] { ("533946", PlateauFeatureType.Road) },
            SelectedTileIds = new[] { "53394611", "53394711" }
        };

        Assert.False(PlateauLinkedDxfImporter.IsComplete(parentSkipped, "53394611"));
        Assert.True(PlateauLinkedDxfImporter.IsComplete(parentSkipped, "53394711"));

        ContextImportPlan blankSkipped = new ContextImportPlan
        {
            IncompleteScan = false,
            SkippedFeatures = new[] { (string.Empty, PlateauFeatureType.Building) },
            SelectedTileIds = new[] { "53394611" }
        };

        Assert.False(PlateauLinkedDxfImporter.IsComplete(blankSkipped, "53394611"));
    }

    [Fact]
    public void A_road_lost_during_dxf_writing_keeps_the_previous_complete_link()
    {
        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        var writer = new PlateauContextDxfImporter();
        const string tile = "53394611";
        var road = BuildShape(tile, "road", 50d);
        road.FeatureType = PlateauFeatureType.Road;
        var plan = new ContextImportPlan
        {
            SelectedTileIds = new[] { tile },
            Shapes = new[] { BuildShape(tile, "building"), road }
        };
        Assert.Equal(1, RunLocalRefresh(host, writer, plan).Created);
        string oldPath = host.Types.Values.Single();

        // A sub-centimetre segment collapses on the road cleaner's snap grid.
        road.FootprintPointsFeet = new[] { (50d, 0d), (50.001d, 0d), (50.001d, 0.001d) };
        PlateauLinkedDxfSummary second = RunLocalRefresh(host, writer, plan);

        Assert.Equal(1, second.Kept);
        Assert.Equal(0, second.Replaced);
        Assert.Equal(oldPath, host.Types.Values.Single());
    }

    [Theory]
    [InlineData(PlateauFeatureType.Building)]
    [InlineData(PlateauFeatureType.Road)]
    public void Local_dxf_preserves_the_courtyard_in_shared_coordinates(PlateauFeatureType kind)
    {
        var shape = BuildShape("53394611", "outer");
        shape.FeatureType = kind;
        shape.InteriorFootprintRingsFeet = new IReadOnlyCollection<(double, double)>[]
        {
            new[] { (5d, 5d), (5d, 25d), (25d, 25d), (25d, 5d) }
        };
        var plan = new ContextImportPlan { Shapes = new[] { shape } };
        var features = PlateauContextExportPipeline.BuildOutlineFeatures(plan, (x, y) => (100d + x, 200d + y), null);
        if (kind == PlateauFeatureType.Road)
        {
            var roads = PlateauRoadOutlineCleaner.DissolveRoads(features, new List<string>());
            var inner = Assert.Single(Assert.Single(roads).InteriorRingsMetres);
            Assert.InRange(inner.Min(point => point.X), 104.9d, 105.1d);
        }
        else
        {
            Assert.Contains((105d, 205d), Assert.Single(Assert.Single(features).InteriorRingsMetres));
            string path = Path.Combine(root, "building.dxf");
            var written = new PlateauContextDxfImporter().WriteModelDxf(plan, path, Frame);
            Assert.Equal(2, written.OutlineCount);
            Assert.Empty(written.Warnings);
        }
    }

    [Fact]
    public void Local_partial_grid_from_skipped_features_does_not_replace_old_complete_dxf_while_complete_sibling_refreshes()
    {
        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        PlateauContextDxfImporter writer = new PlateauContextDxfImporter();

        // Initial complete import for 53394611 and 53394612.
        ContextImportPlan initialPlan = new ContextImportPlan
        {
            IncompleteScan = false,
            SkippedFeatures = Array.Empty<(string, PlateauFeatureType)>(),
            SelectedTileIds = new[] { "53394611", "53394612" },
            Shapes = new[] { BuildShape("53394611", "b1", 0d), BuildShape("53394612", "b2", 100d) }
        };

        PlateauLinkedDxfSummary first = RunLocalRefresh(host, writer, initialPlan);
        Assert.Equal(2, first.Created);
        string path11 = host.Types.Values.Single(path => path.Contains("53394611"));
        string path12 = host.Types.Values.Single(path => path.Contains("53394612"));
        byte[] oldBytes11 = File.ReadAllBytes(path11);
        byte[] oldBytes12 = File.ReadAllBytes(path12);

        // Second import: 53394611 updated cleanly; 53394612 updated but lost a feature (SkippedFeatures, clean scan).
        ContextImportPlan secondPlan = new ContextImportPlan
        {
            IncompleteScan = false,
            SkippedFeatures = new[] { ("53394612", PlateauFeatureType.Building) },
            SelectedTileIds = new[] { "53394611", "53394612" },
            Shapes = new[] { BuildShape("53394611", "b1-v2", 5d), BuildShape("53394612", "b2-partial", 105d) }
        };

        PlateauLinkedDxfSummary second = RunLocalRefresh(host, writer, secondPlan);
        Assert.Equal(1, second.Replaced);
        Assert.Equal(1, second.Kept);
        Assert.Contains(second.Warnings, w => w.Contains("53394612") && w.Contains("incomplete"));
        Assert.Equal(oldBytes12, File.ReadAllBytes(path12));
        Assert.Equal(path12, host.Types.Values.Single(path => path.Contains("53394612")));
        string newPath11 = host.Types.Values.Single(path => path.Contains("53394611"));
        Assert.NotEqual(path11, newPath11);
        Assert.Equal(oldBytes11, File.ReadAllBytes(path11));
        Assert.NotEqual(oldBytes11, File.ReadAllBytes(newPath11));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Online_partial_category_selection_is_incomplete(bool buildings, bool roads, bool landUse)
    {
        Assert.False(PlateauOnlineLineworkGridSplitter.IsCategorySelectionComplete(buildings, roads, landUse));
    }

    [Fact]
    public void Online_full_category_selection_is_complete()
    {
        Assert.True(PlateauOnlineLineworkGridSplitter.IsCategorySelectionComplete(true, true, true));
    }

    [Fact]
    public void Online_missing_mvt_dataset_url_or_bounds_is_incomplete_and_warns()
    {
        List<string> warnings = new List<string>();
        Assert.False(PlateauOnlineLineworkGridSplitter.TryValidateMvtDataset(null, gridCount: 1, "Shinjuku", "roads", warnings, out string? url1));
        Assert.Null(url1);
        Assert.Contains(warnings, w => w.Contains("No roads MVT dataset"));

        PlateauDatasetEntry noUrlDataset = new PlateauDatasetEntry { TypeEn = "tran", Url = "   " };
        warnings.Clear();
        Assert.False(PlateauOnlineLineworkGridSplitter.TryValidateMvtDataset(noUrlDataset, gridCount: 1, "Shinjuku", "roads", warnings, out string? url2));
        Assert.Null(url2);
        Assert.Contains(warnings, w => w.Contains("no TileJSON URL"));

        PlateauDatasetEntry validDataset = new PlateauDatasetEntry { TypeEn = "tran", Url = "https://example.test/tiles.json" };
        warnings.Clear();
        Assert.False(PlateauOnlineLineworkGridSplitter.TryValidateMvtDataset(validDataset, gridCount: 0, "Shinjuku", "roads", warnings, out string? url3));
        Assert.Null(url3);
        Assert.Contains(warnings, w => w.Contains("no selected grid bounds"));

        warnings.Clear();
        Assert.True(PlateauOnlineLineworkGridSplitter.TryValidateMvtDataset(validDataset, gridCount: 1, "Shinjuku", "roads", warnings, out string? url4));
        Assert.Equal("https://example.test/tiles.json", url4);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Mvt_non_404_http_error_records_warning_and_marks_incomplete()
    {
        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromException<byte[]>(
#if NETFRAMEWORK
                new HttpRequestException("Response status code does not indicate success: 503 (Service Unavailable).")
#else
                new HttpRequestException(
                    "Response status code does not indicate success: 503 (Service Unavailable).",
                    inner: null,
                    statusCode: HttpStatusCode.ServiceUnavailable)
#endif
            )));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), warnings);

        Assert.False(result.IsComplete);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public async Task Mvt_network_dns_http_exception_without_status_code_marks_incomplete()
    {
        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromException<byte[]>(new HttpRequestException("No such host is known."))));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), warnings);

        Assert.False(result.IsComplete);
        Assert.Contains(warnings, w => w.Contains("Failed to fetch MVT tile"));
    }

    [Fact]
    public async Task Mvt_404_absent_tile_remains_complete_with_no_warning()
    {
        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromException<byte[]>(new HttpRequestException("404 (no tile)"))));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), warnings);

        Assert.True(result.IsComplete);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task Mvt_corrupt_tile_parse_and_corrupt_gzip_mark_incomplete()
    {
        // Truncated varint triggers InvalidDataException in MapboxVectorTileReader.
        MvtFeatureDownloader corruptProto = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromResult(new byte[] { 0xFF, 0xFF, 0xFF })));
        List<string> protoWarnings = new List<string>();
        MvtProjectedFeatures protoResult = await corruptProto.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), protoWarnings);

        Assert.False(protoResult.IsComplete);
        Assert.Contains(protoWarnings, w => w.Contains("Skipped MVT tile"));

        // Gzip magic header (0x1F 0x8B) followed by garbage triggers InvalidDataException in Inflate.
        MvtFeatureDownloader corruptGzip = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromResult(new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xDE, 0xAD, 0xBE, 0xEF })));
        List<string> gzipWarnings = new List<string>();
        MvtProjectedFeatures gzipResult = await corruptGzip.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), gzipWarnings);

        Assert.False(gzipResult.IsComplete);
        Assert.Contains(gzipWarnings, w => w.Contains("Skipped MVT tile"));
    }

    [Fact]
    public async Task Mvt_tile_cap_truncation_warns_and_marks_incomplete()
    {
        // Bounds wide enough to span > 1 tile at zoom 16, with maxTiles: 1.
        (double lonW, double latN) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 0, 0, Extent);
        (double lonE, double latS) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX + 2, TileY + 2, Extent, Extent, Extent);
        MvtGridBounds multiTileBounds = new MvtGridBounds(lonW, latS, lonE, latN);

        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromException<byte[]>(new HttpRequestException("404 (no tile)"))));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { multiTileBounds }, IdentityTransformer(), warnings, zoomCap: Zoom, maxTiles: 1);

        Assert.False(result.IsComplete);
        Assert.Contains(warnings, w => w.Contains("1-tile limit"));
    }

    [Fact]
    public void Online_incomplete_run_never_replaces_existing_full_grid_link()
    {
        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        string partitionId = PlateauOnlineLineworkGridSplitter.BuildPartitionId("53394611", "13104");

        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfStagedFile fullFile = files.Stage(p => File.WriteAllText(p, "FULL-BUILDINGS-ROADS-LANDUSE", Encoding.ASCII))!;
            PlateauLinkedDxfSummary created = PlateauLinkedDxfRefresh.Run(
                host,
                files,
                PlateauLinkedDxfSource.Online,
                PlateauLinkedDxfPlacement.SiteShared,
                Frame,
                new[] { new PlateauLinkedDxfGrid(partitionId, fullFile, isComplete: true, featureCount: 10) },
                CancellationToken.None);
            Assert.Equal(1, created.Created);
        }

        string linkedPath = host.Types.Values.Single();
        byte[] originalBytes = File.ReadAllBytes(linkedPath);

        // Partial category (e.g. buildings only) or missing MVT dataset -> isComplete = false.
        bool partialComplete = PlateauOnlineLineworkGridSplitter.IsCategorySelectionComplete(true, false, false);
        Assert.False(partialComplete);

        using (PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder))
        {
            PlateauLinkedDxfStagedFile partialFile = files.Stage(p => File.WriteAllText(p, "PARTIAL-BUILDINGS-ONLY", Encoding.ASCII))!;
            PlateauLinkedDxfSummary kept = PlateauLinkedDxfRefresh.Run(
                host,
                files,
                PlateauLinkedDxfSource.Online,
                PlateauLinkedDxfPlacement.SiteShared,
                Frame,
                new[] { new PlateauLinkedDxfGrid(partitionId, partialFile, isComplete: partialComplete, featureCount: 3) },
                CancellationToken.None);

            Assert.Equal(1, kept.Kept);
            Assert.Equal(0, kept.Replaced);
            Assert.Equal(linkedPath, host.Types.Values.Single());
            Assert.Equal(originalBytes, File.ReadAllBytes(linkedPath));
        }
    }

    private PlateauLinkedDxfSummary RunLocalRefresh(PlateauLinkedDxfRefreshTests.FakeHost host, PlateauContextDxfImporter writer, ContextImportPlan plan)
    {
        using PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder);
        List<ContextImportPlan> perGrid = PlateauImportTilesHandler.SplitPlanByTile(plan);
        List<PlateauLinkedDxfGrid> grids = new List<PlateauLinkedDxfGrid>();
        foreach (ContextImportPlan gridPlan in perGrid)
        {
            var grid = PlateauImportTilesHandler.StageGrid(writer, files, Frame, plan, gridPlan, new List<string>());
            if (grid is not null) grids.Add(grid);
        }

        return PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Local, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, CancellationToken.None);
    }

    private static ContextShapePlan BuildShape(string tileId, string id, double xOffsetFeet = 0d) => new()
    {
        TileId = tileId,
        SourceFeatureId = id,
        FeatureType = PlateauFeatureType.Building,
        FootprintPointsFeet = new (double XFeet, double YFeet)[]
        {
            (xOffsetFeet, 0d),
            (xOffsetFeet + 30d, 0d),
            (xOffsetFeet + 30d, 30d),
            (xOffsetFeet, 30d)
        }
    };

    private static MvtTileJson TileJson() =>
        new MvtTileJson(new[] { UrlTemplate }, minZoom: 10, maxZoom: Zoom, bounds: null, vectorLayerIds: new[] { "Road" });

    private static MvtGridBounds TightTileBounds()
    {
        (double lonW, double latN) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 0, 0, Extent);
        (double lonE, double latS) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, Extent, Extent, Extent);
        return new MvtGridBounds(lonW + 1e-6, latS + 1e-6, lonE - 1e-6, latN - 1e-6);
    }

    private static EcefToProjectTransformer IdentityTransformer() =>
        new EcefToProjectTransformer(
            new IdentityCoordinateTransformer(),
            new CrsReference(),
            new ProjectedCoordinate(0, 0),
            anchorElevationMeters: 0,
            anchorXFeet: 0,
            anchorYFeet: 0,
            anchorZFeet: 0,
            sharedEastToLocalX: 1,
            sharedEastToLocalY: 0,
            sharedNorthToLocalX: 0,
            sharedNorthToLocalY: 1);

    private sealed class IdentityCoordinateTransformer : ICoordinateTransformer
    {
        public ProjectedCoordinate Project(GeographicCoordinate coordinate, CrsReference targetCrs)
            => new ProjectedCoordinate(coordinate.Longitude, coordinate.Latitude);

        public GeographicCoordinate Unproject(ProjectedCoordinate coordinate, CrsReference sourceCrs)
            => new GeographicCoordinate(coordinate.Northing, coordinate.Easting);
    }

    private sealed class StubHttpClient : IPlateauHttpClient
    {
        private readonly Func<Uri, Task<byte[]>> handler;

        public StubHttpClient(Func<Uri, Task<byte[]>> handler) => this.handler = handler;

        public Task<byte[]> GetBytesAsync(Uri url, CancellationToken cancellationToken) => handler(url);

        public Task<string> GetStringAsync(Uri url, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DownloadAsync(Uri url, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task DownloadResumableAsync(Uri url, string destinationPath, IProgress<double>? progress, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
