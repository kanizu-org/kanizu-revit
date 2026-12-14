using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetTopologySuite.Geometries;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Mvt;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.PlateauImport.Online;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauOnlineDxfCompletenessTests : IDisposable
{
    private const string GridA = "53394611";
    private const string GridB = "53394612"; // Directly east of GridA; shares seam A.East == B.West.
    private const string GridC = "53394610"; // Directly west of GridA; shares seam C.East == A.West.

    private static readonly MeshBounds BoundsA = new JapanMeshCalculator().GetBounds(new MeshCode { Value = GridA });
    private static readonly MeshBounds BoundsB = new JapanMeshCalculator().GetBounds(new MeshCode { Value = GridB });
    private static readonly MeshBounds BoundsC = new JapanMeshCalculator().GetBounds(new MeshCode { Value = GridC });

    private static readonly PlateauLinkedDxfFrame Frame = new(1d, 0d, 0d, 1d, 1000d, 2000d, 25d);

    private const int Zoom = 16;
    private const int TileX = 58499;
    private const int TileY = 24066;
    private const int Extent = 4096;
    private const string UrlTemplate = "https://tiles.test/{z}/{x}/{y}.mvt";

    private readonly string root;
    private readonly string folder;

    public PlateauOnlineDxfCompletenessTests()
    {
        root = Path.Combine(Path.GetTempPath(), "plateau-online-dxf-holds-" + Guid.NewGuid().ToString("N"));
        folder = Path.Combine(root, "Online_PLATEAU");
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    // Grid seam point and line degeneracy

    [Fact]
    public void Area_touching_grid_seam_along_boundary_line_does_not_recurse_and_keeps_valid_grid_complete()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // Area strictly in GridA whose eastern edge lies exactly on the A|B seam (LineString intersection with GridB).
        PlateauContextOutlinesDxfWriter.AreaFeature edgeTouchingArea = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            Rect(ax0 + (0.2 * w), ay0 + (0.2 * h), seamX, ay0 + (0.8 * h)),
            sourceId: "13104-tran-seam-touch");

        List<string> warnings = new List<string>();
        IReadOnlyList<PlateauOnlineGridLinework> result = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { edgeTouchingArea },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 0, 0, 1, 0, 0) },
            project,
            unproject,
            warnings);

        Assert.Empty(warnings);
        PlateauOnlineGridLinework partA = result.Single(g => g.GridId == GridA);
        PlateauOnlineGridLinework partB = result.Single(g => g.GridId == GridB);
        Assert.True(partA.IsComplete);
        Assert.True(partB.IsComplete);
        Assert.Single(partA.Areas);
        Assert.Empty(partB.Areas);
    }

    [Fact]
    public void Area_touching_grid_corner_at_single_point_does_not_recurse()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // Triangle in GridA whose single eastern tip touches the GridB seam at one Point.
        (double X, double Y)[] triangle =
        {
            (ax0 + (0.2 * w), ay0 + (0.3 * h)),
            (seamX, ay0 + (0.5 * h)),
            (ax0 + (0.2 * w), ay0 + (0.7 * h))
        };
        PlateauContextOutlinesDxfWriter.AreaFeature pointTouchingArea = new(
            PlateauOnlineBasemapFeatureBuilder.LandUseLayer,
            triangle,
            sourceId: "13104-luse-point-touch");

        List<string> warnings = new List<string>();
        IReadOnlyList<PlateauOnlineGridLinework> result = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { pointTouchingArea },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 0, 0, 1, 0, 0) },
            project,
            unproject,
            warnings);

        Assert.Empty(warnings);
        Assert.Single(result.Single(g => g.GridId == GridA).Areas);
        Assert.Empty(result.Single(g => g.GridId == GridB).Areas);
    }

    [Fact]
    public void Line_touching_grid_seam_at_single_point_does_not_recurse()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // Line strictly in GridA terminating at a single Point on the A|B seam (Point intersection with GridB).
        PlateauContextOutlinesDxfWriter.LineFeature pointTouchingLine = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            new[] { (ax0 + (0.2 * w), ay0 + (0.5 * h)), (seamX, ay0 + (0.5 * h)) },
            sourceId: "13104-tran-line-point-touch");

        List<string> warnings = new List<string>();
        IReadOnlyList<PlateauOnlineGridLinework> result = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            new[] { pointTouchingLine },
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 0, 0, 0, 0, 1) },
            project,
            unproject,
            warnings);

        Assert.Empty(warnings);
        Assert.Single(result.Single(g => g.GridId == GridA).Lines);
        Assert.Empty(result.Single(g => g.GridId == GridB).Lines);
    }

    [Fact]
    public void Mixed_polygon_and_boundary_line_geometry_collection_extracts_only_polygon()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, _) = project(BoundsB.NorthLatitude, BoundsB.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // L-shaped polygon whose lower part is in GridA touching the A|B seam, while its upper arm enters GridB:
        // Intersecting with GridB yields a GeometryCollection containing a Polygon (upper arm) + LineString (lower seam touch).
        (double X, double Y)[] lShape =
        {
            (ax0 + (0.3 * w), ay0 + (0.2 * h)),
            (seamX, ay0 + (0.2 * h)),
            (seamX, ay0 + (0.6 * h)),
            (seamX + (0.4 * (bx1 - seamX)), ay0 + (0.6 * h)),
            (seamX + (0.4 * (bx1 - seamX)), ay0 + (0.8 * h)),
            (ax0 + (0.3 * w), ay0 + (0.8 * h))
        };
        PlateauContextOutlinesDxfWriter.AreaFeature area = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            lShape,
            sourceId: "13104-tran-lshape-gc");

        List<string> warnings = new List<string>();
        IReadOnlyList<PlateauOnlineGridLinework> result = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { area },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 0, 0, 1, 0, 0) },
            project,
            unproject,
            warnings);

        Assert.Empty(warnings);
        Assert.Single(result.Single(g => g.GridId == GridA).Areas);
        Assert.Single(result.Single(g => g.GridId == GridB).Areas);
    }

    [Fact]
    public async Task Mvt_line_touching_clip_mask_at_single_point_does_not_recurse()
    {
        // Line outside the grid mask whose endpoint touches the buffered clip mask boundary at one Point.
        // Coordinates are chosen right on the southern edge of TightTileBounds().
        (double lonW, double latN) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 1024, 1024, Extent);
        (double lonE, double latS) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 3072, 3072, Extent);
        MvtGridBounds maskBounds = new MvtGridBounds(lonW, latS, lonE, latN);

        // Tile line from south of the mask up to the exact southern edge (y = 3072 -> latS).
        // MoveTo(2048, 4000) -> LineTo(2048, 3072): touches mask south edge at a single point (or tiny buffered overlap).
        // Also test a diagonal line touching a corner at (1024, 1024): MoveTo(500, 500) -> LineTo(1024, 1024).
        byte[] tile = BuildRawFeatureTile(
            "Road",
            Extent,
            MvtGeometryType.LineString,
            new uint[]
            {
                9, ZigZag(500), ZigZag(500),
                10, ZigZag(1024 - 500), ZigZag(1024 - 500)
            });

        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(_ => Task.FromResult(tile)));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { maskBounds }, IdentityTransformer(), warnings, zoomCap: Zoom);

        Assert.True(result.IsComplete);
        Assert.Empty(warnings);
    }

    // Omitted regions during narrower selection after wider import

    [Fact]
    public void Narrower_selection_after_wider_import_does_not_truncate_building_spanning_omitted_leaf()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, _) = project(BoundsB.NorthLatitude, BoundsB.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // Interior building safely inside GridA.
        PlateauTilesetFeature bldgInside = MakeBuildingFeature(
            "bldg-inside",
            GridA,
            RectTriangles(ax0 + (0.15 * w), ay0 + (0.2 * h), ax0 + (0.35 * w), ay0 + (0.4 * h)));

        // Spanning building: west wing in Leaf 1 (GridA), east wing in Leaf 2 (GridB).
        // Full building spans [seamX - 60, seamX + 20] -> full centre at seamX - 20 (owned by GridA).
        PlateauTilesetTriangle[] westWing = RectTriangles(seamX - 60d, ay0 + (0.5 * h), seamX, ay0 + (0.7 * h));
        PlateauTilesetTriangle[] eastWing = RectTriangles(seamX, ay0 + (0.5 * h), seamX + 20d, ay0 + (0.7 * h));
        PlateauTilesetFeature fullSpan = MakeBuildingFeature("bldg-span", GridA, westWing.Concat(eastWing).ToArray());
        PlateauTilesetFeature truncatedSpan = MakeBuildingFeature("bldg-span", GridA, westWing);

        // Interior building in GridB so GridB also creates a link on the wider import.
        PlateauTilesetFeature bldgInB = MakeBuildingFeature(
            "bldg-in-b",
            GridB,
            RectTriangles(seamX + (0.3 * (bx1 - seamX)), ay0 + (0.2 * h), seamX + (0.6 * (bx1 - seamX)), ay0 + (0.4 * h)));

        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        PlateauOnlineFootprintBuilder footprintBuilder = new PlateauOnlineFootprintBuilder();

        // Run 1: Wider import (GridA + GridB), no omitted regions.
        PlateauTilesetModel widerModel = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgInside, fullSpan, bldgInB },
            new[] { GridA, GridB });
        List<string> widerWarnings = new List<string>();
        PlateauOnlineOmittedBuildingsResult widerFiltered = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            widerModel, new[] { GridA, GridB }, project, "Shinjuku", widerWarnings);
        Assert.Empty(widerWarnings);
        Assert.Empty(widerFiltered.IncompleteGridIds);

        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> widerOutlines = footprintBuilder.Build(widerFiltered.Model, widerWarnings);
        IReadOnlyList<PlateauOnlineGridLinework> widerPerGrid = PlateauOnlineLineworkGridSplitter.Split(
            widerOutlines,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, widerOutlines.Count, 0, 0, 0, 0, widerFiltered.IncompleteGridIds) },
            project,
            unproject,
            widerWarnings);
        Assert.Equal(2, widerPerGrid.Single(g => g.GridId == GridA).Outlines.Count);
        Assert.Single(widerPerGrid.Single(g => g.GridId == GridB).Outlines);

        PlateauLinkedDxfSummary widerSummary = LinkOnlineGrids(host, widerPerGrid);
        Assert.Equal(2, widerSummary.Created);
        var linkABefore = host.Model.Values.Single(l => l.Path.Contains(GridA));
        string typePathABefore = host.Types[linkABefore.TypeId];
        string contentABefore = Assert.IsType<string>(linkABefore.LoadedContent);

        // Run 2: Narrower import (GridA only); Leaf 2 covering GridB is omitted.
        PlateauTilesetModel narrowModel = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgInside, truncatedSpan },
            new[] { GridA },
            new[] { (seamX, ay0, bx1, ay1) });
        List<string> narrowWarnings = new List<string>();
        PlateauOnlineOmittedBuildingsResult narrowFiltered = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            narrowModel, new[] { GridA }, project, "Shinjuku", narrowWarnings);

        // Uncertain spanning building is skipped, diagnostic warning emitted, GridA marked incomplete.
        Assert.Equal(1, narrowFiltered.SkippedUncertainCount);
        Assert.Equal(new[] { GridA }, narrowFiltered.IncompleteGridIds);
        Assert.Single(narrowFiltered.Model.Features);
        Assert.Equal("bldg-inside", narrowFiltered.Model.Features[0].Id);
        Assert.Contains(narrowWarnings, w => w.IndexOf("omitted tileset regions", StringComparison.OrdinalIgnoreCase) >= 0 && w.IndexOf(GridA, StringComparison.Ordinal) >= 0);

        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> narrowOutlines = footprintBuilder.Build(narrowFiltered.Model, narrowWarnings);
        IReadOnlyList<PlateauOnlineGridLinework> narrowPerGrid = PlateauOnlineLineworkGridSplitter.Split(
            narrowOutlines,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, narrowOutlines.Count, 0, 0, 0, 0, narrowFiltered.IncompleteGridIds) },
            project,
            unproject,
            narrowWarnings);

        PlateauOnlineGridLinework narrowPartA = Assert.Single(narrowPerGrid);
        Assert.False(narrowPartA.IsComplete);
        Assert.Single(narrowPartA.Outlines);
        Assert.DoesNotContain(narrowPartA.Outlines, o => o.SourceId == "bldg-span");

        // Linked refresh must KEEP GridA's earlier complete DXF link (with full un-truncated bldg-span)!
        PlateauLinkedDxfSummary narrowSummary = LinkOnlineGrids(host, narrowPerGrid);
        Assert.Equal(1, narrowSummary.Kept);
        Assert.Equal(0, narrowSummary.Replaced);
        Assert.Equal(typePathABefore, host.Types[linkABefore.TypeId]);
        Assert.Equal(contentABefore, host.Model[linkABefore.Id].LoadedContent);
    }

    [Fact]
    public void Narrower_selection_does_not_duplicate_incomplete_building_owned_by_omitted_grid()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, _) = project(BoundsB.NorthLatitude, BoundsB.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // Building owned by GridB: small west wing [seamX - 10, seamX] in Leaf 1 (GridA),
        // large east wing [seamX, seamX + 60] in Leaf 2 (GridB). Full centre = seamX + 25 (GridB).
        // On an A-only import, the truncated west wing alone has naive centre seamX - 5 (inside GridA!).
        PlateauTilesetTriangle[] westWing = RectTriangles(seamX - 10d, ay0 + (0.4 * h), seamX, ay0 + (0.6 * h));
        PlateauTilesetFeature truncatedOwnedByB = MakeBuildingFeature("bldg-owned-by-b", GridA, westWing);
        PlateauTilesetFeature bldgInsideA = MakeBuildingFeature(
            "bldg-inside-a",
            GridA,
            RectTriangles(ax0 + (0.15 * w), ay0 + (0.2 * h), ax0 + (0.35 * w), ay0 + (0.4 * h)));

        PlateauTilesetModel narrowModel = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgInsideA, truncatedOwnedByB },
            new[] { GridA },
            new[] { (seamX, ay0, bx1, ay1) });

        List<string> warnings = new List<string>();
        PlateauOnlineOmittedBuildingsResult filtered = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            narrowModel, new[] { GridA }, project, "Shinjuku", warnings);

        PlateauOnlineFootprintBuilder footprintBuilder = new PlateauOnlineFootprintBuilder();
        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines = footprintBuilder.Build(filtered.Model, warnings);
        IReadOnlyList<PlateauOnlineGridLinework> perGrid = PlateauOnlineLineworkGridSplitter.Split(
            outlines,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, outlines.Count, 0, 0, 0, 0, filtered.IncompleteGridIds) },
            project,
            unproject,
            warnings);

        // Even on a brand-new GridA import, bldg-owned-by-b must NOT be duplicated under GridA!
        PlateauOnlineGridLinework partA = Assert.Single(perGrid);
        Assert.False(partA.IsComplete);
        Assert.Single(partA.Outlines);
        Assert.Equal("bldg-inside-a", partA.Outlines[0].SourceId);
        Assert.DoesNotContain(partA.Outlines, o => o.SourceId == "bldg-owned-by-b");
    }

    [Fact]
    public void Legitimate_narrow_import_and_valid_refresh_succeed_when_buildings_do_not_overlap_omitted_regions()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, _) = project(BoundsB.NorthLatitude, BoundsB.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        PlateauOnlineFootprintBuilder footprintBuilder = new PlateauOnlineFootprintBuilder();

        // Initial narrow import of GridA (with GridB omitted): building sits strictly inside GridA.
        PlateauTilesetFeature bldgV1 = MakeBuildingFeature(
            "bldg-clean",
            GridA,
            RectTriangles(ax0 + (0.2 * w), ay0 + (0.2 * h), ax0 + (0.5 * w), ay0 + (0.5 * h)));
        PlateauTilesetModel modelV1 = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgV1 },
            new[] { GridA },
            new[] { (seamX, ay0, bx1, ay1) });

        List<string> warningsV1 = new List<string>();
        PlateauOnlineOmittedBuildingsResult filteredV1 = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            modelV1, new[] { GridA }, project, "Shinjuku", warningsV1);
        Assert.Empty(warningsV1);
        Assert.Empty(filteredV1.IncompleteGridIds);

        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlinesV1 = footprintBuilder.Build(filteredV1.Model, warningsV1);
        IReadOnlyList<PlateauOnlineGridLinework> perGridV1 = PlateauOnlineLineworkGridSplitter.Split(
            outlinesV1,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, outlinesV1.Count, 0, 0, 0, 0, filteredV1.IncompleteGridIds) },
            project,
            unproject,
            warningsV1);

        Assert.True(Assert.Single(perGridV1).IsComplete);
        PlateauLinkedDxfSummary created = LinkOnlineGrids(host, perGridV1);
        Assert.Equal(1, created.Created);

        // Updated building strictly inside GridA -> valid narrow refresh MUST replace!
        PlateauTilesetFeature bldgV2 = MakeBuildingFeature(
            "bldg-clean",
            GridA,
            RectTriangles(ax0 + (0.2 * w), ay0 + (0.2 * h), ax0 + (0.6 * w), ay0 + (0.6 * h)));
        PlateauTilesetModel modelV2 = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgV2 },
            new[] { GridA },
            new[] { (seamX, ay0, bx1, ay1) });

        List<string> warningsV2 = new List<string>();
        PlateauOnlineOmittedBuildingsResult filteredV2 = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            modelV2, new[] { GridA }, project, "Shinjuku", warningsV2);
        Assert.Empty(warningsV2);
        Assert.Empty(filteredV2.IncompleteGridIds);

        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlinesV2 = footprintBuilder.Build(filteredV2.Model, warningsV2);
        IReadOnlyList<PlateauOnlineGridLinework> perGridV2 = PlateauOnlineLineworkGridSplitter.Split(
            outlinesV2,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, outlinesV2.Count, 0, 0, 0, 0, filteredV2.IncompleteGridIds) },
            project,
            unproject,
            warningsV2);

        Assert.True(Assert.Single(perGridV2).IsComplete);
        PlateauLinkedDxfSummary refreshed = LinkOnlineGrids(host, perGridV2);
        Assert.Equal(1, refreshed.Replaced);
        Assert.Equal(0, refreshed.Kept);
    }

    [Fact]
    public void Omitted_region_affecting_only_one_selected_grid_still_allows_unaffected_sibling_grid_to_refresh()
    {
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double cx0, double ay0) = project(BoundsC.SouthLatitude, BoundsC.WestLongitude);
        (double ax0, double ay1) = project(BoundsA.NorthLatitude, BoundsA.WestLongitude);
        (double seamX, _) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, _) = project(BoundsB.NorthLatitude, BoundsB.EastLongitude);
        double wC = ax0 - cx0;
        double wA = seamX - ax0;
        double h = ay1 - ay0;

        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        PlateauOnlineFootprintBuilder footprintBuilder = new PlateauOnlineFootprintBuilder();

        // Run 1: Complete import of GridC + GridA.
        PlateauTilesetFeature bldgCV1 = MakeBuildingFeature("bldg-c", GridC, RectTriangles(cx0 + (0.2 * wC), ay0 + (0.2 * h), cx0 + (0.5 * wC), ay0 + (0.5 * h)));
        PlateauTilesetFeature bldgAV1 = MakeBuildingFeature("bldg-a", GridA, RectTriangles(ax0 + (0.2 * wA), ay0 + (0.2 * h), ax0 + (0.4 * wA), ay0 + (0.4 * h)));
        PlateauTilesetModel modelV1 = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgCV1, bldgAV1 },
            new[] { GridC, GridA });
        List<string> warnings1 = new List<string>();
        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines1 = footprintBuilder.Build(modelV1, warnings1);
        IReadOnlyList<PlateauOnlineGridLinework> perGrid1 = PlateauOnlineLineworkGridSplitter.Split(
            outlines1,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridC, GridA }, true, 0, outlines1.Count, 0, 0, 0, 0) },
            project,
            unproject,
            warnings1);
        Assert.Equal(2, LinkOnlineGrids(host, perGrid1).Created);

        // Run 2: GridC + GridA updated; GridB is omitted and touches an uncertain building on GridA's east seam only.
        PlateauTilesetFeature bldgCV2 = MakeBuildingFeature("bldg-c", GridC, RectTriangles(cx0 + (0.2 * wC), ay0 + (0.2 * h), cx0 + (0.6 * wC), ay0 + (0.6 * h)));
        PlateauTilesetFeature bldgAV2 = MakeBuildingFeature("bldg-a", GridA, RectTriangles(ax0 + (0.2 * wA), ay0 + (0.2 * h), ax0 + (0.45 * wA), ay0 + (0.45 * h)));
        PlateauTilesetFeature uncertainA = MakeBuildingFeature("bldg-seam-ab", GridA, RectTriangles(seamX - 30d, ay0 + (0.5 * h), seamX, ay0 + (0.7 * h)));
        PlateauTilesetModel modelV2 = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgCV2, bldgAV2, uncertainA },
            new[] { GridC, GridA },
            new[] { (seamX, ay0, bx1, ay1) });

        List<string> warnings2 = new List<string>();
        PlateauOnlineOmittedBuildingsResult filtered2 = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            modelV2, new[] { GridC, GridA }, project, "Shinjuku", warnings2);
        Assert.Equal(new[] { GridA }, filtered2.IncompleteGridIds);

        IReadOnlyList<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines2 = footprintBuilder.Build(filtered2.Model, warnings2);
        IReadOnlyList<PlateauOnlineGridLinework> perGrid2 = PlateauOnlineLineworkGridSplitter.Split(
            outlines2,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridC, GridA }, true, 0, outlines2.Count, 0, 0, 0, 0, filtered2.IncompleteGridIds) },
            project,
            unproject,
            warnings2);

        Assert.True(perGrid2.Single(g => g.GridId == GridC).IsComplete);
        Assert.False(perGrid2.Single(g => g.GridId == GridA).IsComplete);

        PlateauLinkedDxfSummary summary2 = LinkOnlineGrids(host, perGrid2);
        Assert.Equal(1, summary2.Replaced); // GridC refreshed!
        Assert.Equal(1, summary2.Kept);     // GridA kept!
    }

    [Fact]
    public void Building_overlapping_omitted_region_whose_true_centre_cannot_enter_selected_grid_does_not_block_refresh()
    {
        (Func<double, double, (double X, double Y)> project, _) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, _) = project(BoundsB.NorthLatitude, BoundsB.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        // Building mostly in GridB [seamX - 2, seamX + 40] (min possible centre >= seamX + 19, strictly outside GridA).
        PlateauTilesetFeature bldgClearlyB = MakeBuildingFeature(
            "bldg-clearly-b",
            GridA,
            RectTriangles(seamX - 2d, ay0 + (0.4 * h), seamX + 40d, ay0 + (0.6 * h)));
        PlateauTilesetFeature bldgInsideA = MakeBuildingFeature(
            "bldg-inside-a",
            GridA,
            RectTriangles(ax0 + (0.2 * w), ay0 + (0.2 * h), ax0 + (0.4 * w), ay0 + (0.4 * h)));

        PlateauTilesetModel model = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { bldgInsideA, bldgClearlyB },
            new[] { GridA },
            new[] { (seamX, ay0, bx1, ay1) });

        List<string> warnings = new List<string>();
        PlateauOnlineOmittedBuildingsResult filtered = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            model, new[] { GridA }, project, "Shinjuku", warnings);

        Assert.Single(filtered.Model.Features);
        Assert.Equal("bldg-inside-a", filtered.Model.Features[0].Id);
        Assert.Empty(filtered.IncompleteGridIds);
        Assert.Equal(0, filtered.SkippedUncertainCount);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Rotated_frame_detects_uncertain_building_at_omitted_leaf_seam_and_keeps_interior_buildings()
    {
        double rotationRad = 0.55d;
        double cos = Math.Cos(rotationRad);
        double sin = Math.Sin(rotationRad);
        double originLon = BoundsA.WestLongitude;
        double originLat = BoundsA.SouthLatitude;

        (double X, double Y) Project(double lat, double lon)
        {
            double e = (lon - originLon) * 100_000d;
            double n = (lat - originLat) * 100_000d;
            return ((cos * e) - (sin * n), (sin * e) + (cos * n));
        }

        // Compute rotated AABB for GridB omitted region just as PlateauTilesetDownloader does.
        (double X, double Y)[] bCorners =
        {
            Project(BoundsB.SouthLatitude, BoundsB.WestLongitude),
            Project(BoundsB.SouthLatitude, BoundsB.EastLongitude),
            Project(BoundsB.NorthLatitude, BoundsB.WestLongitude),
            Project(BoundsB.NorthLatitude, BoundsB.EastLongitude)
        };
        (double MinX, double MinY, double MaxX, double MaxY) omittedB = (
            bCorners.Min(p => p.X),
            bCorners.Min(p => p.Y),
            bCorners.Max(p => p.X),
            bCorners.Max(p => p.Y));

        // Building strictly in west interior of GridA (away from GridB's rotated AABB).
        (double X, double Y) innerSw = Project(
            BoundsA.SouthLatitude + (0.2 * (BoundsA.NorthLatitude - BoundsA.SouthLatitude)),
            BoundsA.WestLongitude + (0.1 * (BoundsA.EastLongitude - BoundsA.WestLongitude)));
        (double X, double Y) innerNe = Project(
            BoundsA.SouthLatitude + (0.3 * (BoundsA.NorthLatitude - BoundsA.SouthLatitude)),
            BoundsA.WestLongitude + (0.2 * (BoundsA.EastLongitude - BoundsA.WestLongitude)));
        PlateauTilesetFeature innerBldg = MakeBuildingFeature(
            "bldg-rot-inner",
            GridA,
            RectTriangles(Math.Min(innerSw.X, innerNe.X), Math.Min(innerSw.Y, innerNe.Y), Math.Max(innerSw.X, innerNe.X), Math.Max(innerSw.Y, innerNe.Y)));

        // Building touching the rotated A|B seam.
        (double X, double Y) seamMid = Project(
            (BoundsA.SouthLatitude + BoundsA.NorthLatitude) / 2d,
            BoundsA.EastLongitude);
        PlateauTilesetFeature seamBldg = MakeBuildingFeature(
            "bldg-rot-seam",
            GridA,
            RectTriangles(seamMid.X - 20d, seamMid.Y - 10d, seamMid.X, seamMid.Y + 10d));

        PlateauTilesetModel model = new PlateauTilesetModel(
            "https://example.test/bldg/tileset.json", "bldg", "2", false, "13104",
            new[] { innerBldg, seamBldg },
            new[] { GridA },
            new[] { omittedB });

        List<string> warnings = new List<string>();
        PlateauOnlineOmittedBuildingsResult filtered = PlateauOnlineLineworkGridSplitter.FilterBuildingsForOmittedRegions(
            model, new[] { GridA }, Project, "Shinjuku", warnings);

        Assert.Equal(1, filtered.SkippedUncertainCount);
        Assert.Equal(new[] { GridA }, filtered.IncompleteGridIds);
        Assert.Single(filtered.Model.Features);
        Assert.Equal("bldg-rot-inner", filtered.Model.Features[0].Id);
        Assert.NotEmpty(warnings);
    }

    // MvtFeatureDownloader.IsNotFound distinguishes actual 404 from statusless network errors

    [Theory]
    [InlineData("Host not found")]
    [InlineData("Resource not found")]
    [InlineData("Not Found")]
    [InlineData("NotFound")]
    [InlineData("Name or service not known")]
    [InlineData("Connection refused to 10.0.0.1:404")]
    [InlineData("Failed to fetch https://tiles.test/16/404/24066.mvt")]
    [InlineData("Timed out after 404 ms")]
    public void Statusless_non_404_http_exceptions_are_not_treated_as_absent_tiles(string message)
    {
        HttpRequestException ex = new HttpRequestException(message);

        Assert.False(MvtFeatureDownloader.IsNotFound(ex));
    }

    [Fact]
    public void Wrapped_transport_exception_is_not_treated_as_absent_tile()
    {
        HttpRequestException ex = new HttpRequestException("404 (no tile)", new IOException("Socket reset"));

        Assert.False(MvtFeatureDownloader.IsNotFound(ex));
    }

    [Theory]
    [InlineData("404 (no tile)")]
    [InlineData("404 Not Found")]
    [InlineData("HTTP 404 Not Found")]
    [InlineData("HTTP/1.1 404 Not Found")]
    [InlineData("Response status code does not indicate success: 404 (Not Found).")]
    public void Actual_404_status_messages_are_recognized_as_absent_tiles(string message)
    {
        HttpRequestException ex = new HttpRequestException(message);

        Assert.True(MvtFeatureDownloader.IsNotFound(ex));
    }

    [Fact]
    public async Task Host_not_found_marks_mvt_download_incomplete_and_preserves_existing_complete_link()
    {
        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(
            _ => Task.FromException<byte[]>(new HttpRequestException("Host not found"))));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), warnings);

        Assert.False(result.IsComplete);
        Assert.Contains(warnings, w => w.IndexOf("Failed to fetch MVT tile", StringComparison.Ordinal) >= 0);

        // End-to-end check: a run whose roads failed with "Host not found" must never overwrite an earlier complete link.
        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        (Func<double, double, (double X, double Y)> project, Func<(double X, double Y), (double Lat, double Lon)?> unproject) = CreateLinearProjection();
        (double ax0, double ay0) = project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        double w = seamX - ax0;
        double h = ay1 - ay0;

        PlateauContextOutlinesDxfWriter.OutlineFeature buildingV1 = new(
            PlateauOnlineBasemapFeatureBuilder.BuildingsLayer,
            Rect(ax0 + (0.2 * w), ay0 + (0.2 * h), ax0 + (0.4 * w), ay0 + (0.4 * h)),
            "bldg-1");
        PlateauContextOutlinesDxfWriter.LineFeature roadV1 = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            new[] { (ax0 + (0.1 * w), ay0 + (0.8 * h)), (ax0 + (0.9 * w), ay0 + (0.8 * h)) },
            "road-1");

        IReadOnlyList<PlateauOnlineGridLinework> complete = PlateauOnlineLineworkGridSplitter.Split(
            new[] { buildingV1 },
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            new[] { roadV1 },
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, 1, 0, 0, 0, 1) },
            project,
            unproject,
            new List<string>());
        Assert.Equal(1, LinkOnlineGrids(host, complete).Created);
        var linkBefore = host.Model.Values.Single();
        string contentBefore = Assert.IsType<string>(linkBefore.LoadedContent);

        // Second run: building still present, roads missing because MVT returned IsComplete == false.
        IReadOnlyList<PlateauOnlineGridLinework> partial = PlateauOnlineLineworkGridSplitter.Split(
            new[] { buildingV1 },
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, result.IsComplete, 0, 1, 0, 0, 0, 0) },
            project,
            unproject,
            new List<string>());
        PlateauLinkedDxfSummary kept = LinkOnlineGrids(host, partial);
        Assert.Equal(1, kept.Kept);
        Assert.Equal(0, kept.Replaced);
        Assert.Equal(contentBefore, host.Model[linkBefore.Id].LoadedContent);
    }

    // Empty MVT category adds warning BEFORE completeness classification

    [Fact]
    public void Empty_mvt_category_warns_and_marks_incomplete_so_existing_complete_link_is_kept()
    {
        MvtProjectedFeatures emptyProjected = new MvtProjectedFeatures(polygonArea: null, Array.Empty<LineString>(), isComplete: true);
        List<PlateauContextOutlinesDxfWriter.AreaFeature> areas = new List<PlateauContextOutlinesDxfWriter.AreaFeature>();
        List<PlateauContextOutlinesDxfWriter.LineFeature> lines = new List<PlateauContextOutlinesDxfWriter.LineFeature>();
        List<string> warnings = new List<string>();

        bool complete = PlateauOnlineImportHandler.AppendMvtCategoryFeatures(
            emptyProjected,
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            "13104-tran",
            "roads",
            "Shinjuku",
            areas,
            lines,
            warnings,
            warningsBeforeDownload: 0);

        Assert.False(complete);
        Assert.Contains(warnings, w => w.IndexOf("No roads MVT geometry intersected", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void Non_empty_valid_mvt_category_remains_complete_with_no_warnings()
    {
        GeometryFactory factory = new GeometryFactory();
        LineString roadLine = factory.CreateLineString(new[] { new Coordinate(0d, 0d), new Coordinate(10d, 0d) });
        MvtProjectedFeatures validProjected = new MvtProjectedFeatures(polygonArea: null, new[] { roadLine }, isComplete: true);
        List<PlateauContextOutlinesDxfWriter.AreaFeature> areas = new List<PlateauContextOutlinesDxfWriter.AreaFeature>();
        List<PlateauContextOutlinesDxfWriter.LineFeature> lines = new List<PlateauContextOutlinesDxfWriter.LineFeature>();
        List<string> warnings = new List<string>();

        bool complete = PlateauOnlineImportHandler.AppendMvtCategoryFeatures(
            validProjected,
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            "13104-tran",
            "roads",
            "Shinjuku",
            areas,
            lines,
            warnings,
            warningsBeforeDownload: 0);

        Assert.True(complete);
        Assert.Empty(warnings);
        Assert.Single(lines);
    }

    // Truncated MVT LineTo marks download incomplete without leaking partial paths

    [Fact]
    public async Task Truncated_mvt_lineto_marks_incomplete_warns_and_never_emits_partial_paths()
    {
        // Tile with a truncated LineTo command (MoveTo(500,500) + LineTo count=2 with only 3 param integers).
        byte[] truncatedTile = BuildRawFeatureTile(
            "Road",
            Extent,
            MvtGeometryType.LineString,
            new uint[] { 9, 1000, 1000, 18, 2000, 0, 0 });

        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(_ => Task.FromResult(truncatedTile)));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { TightTileBounds() }, IdentityTransformer(), warnings);

        Assert.False(result.IsComplete);
        Assert.Empty(result.Lines);
        Assert.Contains(warnings, w => w.IndexOf("Skipped MVT tile", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public async Task Partial_mvt_download_with_truncated_sibling_preserves_valid_tile_geometry_and_marks_incomplete()
    {
        // Two horizontally adjacent tiles: TileX has a valid line, TileX+1 has a truncated LineTo.
        byte[] validTile = BuildRawFeatureTile(
            "Road",
            Extent,
            MvtGeometryType.LineString,
            new uint[] { 9, 1000, 2000, 10, 4000, 0 }); // MoveTo(500,1000), LineTo(2500,1000)
        byte[] truncatedTile = BuildRawFeatureTile(
            "Road",
            Extent,
            MvtGeometryType.LineString,
            new uint[] { 9, 1000, 2000, 18, 2000, 0, 0 }); // Truncated LineTo

        string validUrl = UrlTemplate
            .Replace("{z}", Zoom.ToString())
            .Replace("{x}", TileX.ToString())
            .Replace("{y}", TileY.ToString());
        string badUrl = UrlTemplate
            .Replace("{z}", Zoom.ToString())
            .Replace("{x}", (TileX + 1).ToString())
            .Replace("{y}", TileY.ToString());

        (double lonW, double latN) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 200, 200, Extent);
        (double lonE, double latS) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX + 1, TileY, 3800, 3800, Extent);
        MvtGridBounds twoTileBounds = new MvtGridBounds(lonW, latS, lonE, latN);

        MvtFeatureDownloader downloader = new MvtFeatureDownloader(new StubHttpClient(uri =>
        {
            if (uri.AbsoluteUri == validUrl) return Task.FromResult(validTile);
            if (uri.AbsoluteUri == badUrl) return Task.FromResult(truncatedTile);
            return Task.FromException<byte[]>(new HttpRequestException("404 (no tile)"));
        }));
        List<string> warnings = new List<string>();

        MvtProjectedFeatures result = await downloader.DownloadAsync(
            TileJson(), new[] { twoTileBounds }, IdentityTransformer(), warnings, zoomCap: Zoom);

        Assert.False(result.IsComplete);
        Assert.Single(result.Lines); // Valid sibling tile geometry preserved, truncated tile dropped.
        Assert.Contains(warnings, w => w.IndexOf($"{Zoom}/{TileX + 1}/{TileY}", StringComparison.Ordinal) >= 0);
    }

    // --- Helpers ---

    private PlateauLinkedDxfSummary LinkOnlineGrids(
        PlateauLinkedDxfRefreshTests.FakeHost host,
        IReadOnlyList<PlateauOnlineGridLinework> perGrid)
    {
        PlateauContextDxfImporter writer = new PlateauContextDxfImporter();
        PlateauImportReferenceContext referenceContext = new PlateauImportReferenceContext();
        using PlateauLinkedDxfFiles files = new PlateauLinkedDxfFiles(folder);
        List<PlateauLinkedDxfGrid> grids = new List<PlateauLinkedDxfGrid>();
        foreach (PlateauOnlineGridLinework grid in perGrid)
        {
            if (grid.FeatureCount == 0)
            {
                continue;
            }

            PlateauContextDxfImporter.DxfBuildResult? build = null;
            PlateauLinkedDxfStagedFile? staged = files.Stage(path => build = writer.WriteOutlineDxf(
                grid.Outlines,
                grid.Areas,
                grid.Lines,
                referenceContext,
                path,
                fileFrame: Frame));
            if (staged is not null && build!.FeatureCount > 0)
            {
                grids.Add(new PlateauLinkedDxfGrid(grid.PartitionId, staged, grid.IsComplete && build.Warnings.Count == 0, build.FeatureCount));
            }
        }

        return PlateauLinkedDxfRefresh.Run(host, files, PlateauLinkedDxfSource.Online, PlateauLinkedDxfPlacement.SiteShared, Frame, grids, CancellationToken.None);
    }

    private static PlateauTilesetFeature MakeBuildingFeature(string id, string gridId, IReadOnlyList<PlateauTilesetTriangle> triangles)
        => new(id, new Dictionary<string, object?>(StringComparer.Ordinal), triangles.ToList(), gridId);

    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static PlateauTilesetTriangle[] RectTriangles(double x0, double y0, double x1, double y1)
    {
        Vector3d sw = new Vector3d(x0, y0, 0d);
        Vector3d se = new Vector3d(x1, y0, 0d);
        Vector3d ne = new Vector3d(x1, y1, 0d);
        Vector3d nw = new Vector3d(x0, y1, 0d);
        return new[]
        {
            new PlateauTilesetTriangle(sw, se, ne),
            new PlateauTilesetTriangle(sw, ne, nw)
        };
    }

    private static (Func<double, double, (double X, double Y)> Project, Func<(double X, double Y), (double Lat, double Lon)?> Unproject)
        CreateLinearProjection()
    {
        double originLon = BoundsA.WestLongitude;
        double originLat = BoundsA.SouthLatitude;
        (double X, double Y) Project(double lat, double lon) => ((lon - originLon) * 100_000d, (lat - originLat) * 100_000d);
        (double Lat, double Lon)? Unproject((double X, double Y) pt) => (originLat + (pt.Y / 100_000d), originLon + (pt.X / 100_000d));
        return (Project, Unproject);
    }

    private static (double X, double Y)[] Rect(double x0, double y0, double x1, double y1)
        => new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) };

    private static MvtTileJson TileJson()
        => new MvtTileJson(new[] { UrlTemplate }, minZoom: 10, maxZoom: 16, bounds: null, vectorLayerIds: new[] { "Road" });

    private static MvtGridBounds TightTileBounds()
    {
        (double lonW, double latN) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 1024, 1024, Extent);
        (double lonE, double latS) = WebMercatorTileMath.TileLocalToLonLat(Zoom, TileX, TileY, 3072, 3072, Extent);
        return new MvtGridBounds(lonW, latS, lonE, latN);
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

    private static byte[] BuildRawFeatureTile(string layerName, uint extent, MvtGeometryType type, uint[] geometryCommands)
    {
        ProtoWriter feature = new ProtoWriter();
        feature.WriteVarintField(3, (ulong)(int)type);
        feature.WritePackedField(4, geometryCommands);

        ProtoWriter layer = new ProtoWriter();
        layer.WriteVarintField(15, 2);
        layer.WriteStringField(1, layerName);
        layer.WriteMessageField(2, feature.ToArray());
        layer.WriteVarintField(5, extent);

        ProtoWriter tile = new ProtoWriter();
        tile.WriteMessageField(3, layer.ToArray());
        return tile.ToArray();
    }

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
            => throw new NotImplementedException();
    }

    private sealed class ProtoWriter
    {
        private readonly List<byte> bytes = new List<byte>();

        public void WriteVarintField(int field, ulong value)
        {
            WriteTag(field, 0);
            WriteVarint(value);
        }

        public void WriteStringField(int field, string value)
        {
            byte[] payload = Encoding.UTF8.GetBytes(value);
            WriteTag(field, 2);
            WriteVarint((ulong)payload.Length);
            bytes.AddRange(payload);
        }

        public void WriteMessageField(int field, byte[] payload)
        {
            WriteTag(field, 2);
            WriteVarint((ulong)payload.Length);
            bytes.AddRange(payload);
        }

        public void WritePackedField(int field, uint[] values)
        {
            ProtoWriter packed = new ProtoWriter();
            foreach (uint value in values)
            {
                packed.WriteVarint(value);
            }

            WriteMessageField(field, packed.ToArray());
        }

        public byte[] ToArray() => bytes.ToArray();

        private void WriteTag(int field, int wireType) => WriteVarint((ulong)((field << 3) | wireType));

        private void WriteVarint(ulong value)
        {
            while (value >= 0x80)
            {
                bytes.Add((byte)(value | 0x80));
                value >>= 7;
            }

            bytes.Add((byte)value);
        }
    }
}
