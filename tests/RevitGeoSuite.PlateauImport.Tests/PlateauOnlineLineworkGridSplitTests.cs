using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NetTopologySuite.Geometries;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.PlateauImport.Online;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Verifies geometric per-grid splitting for online DXF basemaps (areas with holes, lines including
/// shared-seam lines under rotation, buildings with courtyards) and source-area partition identity
/// when multiple municipalities share a grid.
/// </summary>
public sealed class PlateauOnlineLineworkGridSplitTests : IDisposable
{
    private const string GridA = "53394611";
    private const string GridB = "53394612"; // Directly east of GridA; shares vertical seam A.East == B.West.

    private static readonly MeshBounds BoundsA = new JapanMeshCalculator().GetBounds(new MeshCode { Value = GridA });
    private static readonly MeshBounds BoundsB = new JapanMeshCalculator().GetBounds(new MeshCode { Value = GridB });

    private static readonly PlateauLinkedDxfFrame Frame = new(1d, 0d, 0d, 1d, 1000d, 2000d, 25d);

    private readonly string root;
    private readonly string folder;

    public PlateauOnlineLineworkGridSplitTests()
    {
        root = Path.Combine(Path.GetTempPath(), "plateau-online-split-tests-" + Guid.NewGuid().ToString("N"));
        folder = Path.Combine(root, "Online_PLATEAU");
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Area_layer_spanning_A_and_B_splits_geometrically_preserving_holes_and_stays_identical_on_single_grid_reimport()
    {
        // Project degrees linearly into local metres (1 deg = 100_000 m around A's SW corner) so coordinates are clean.
        double originLon = BoundsA.WestLongitude;
        double originLat = BoundsA.SouthLatitude;
        (double X, double Y) Project(double lat, double lon) => ((lon - originLon) * 100_000d, (lat - originLat) * 100_000d);
        (double Lat, double Lon)? Unproject((double X, double Y) pt) => (originLat + (pt.Y / 100_000d), originLon + (pt.X / 100_000d));

        (double ax0, double ay0) = Project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double seamX, double ay1) = Project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        (double bx1, double _) = Project(BoundsB.NorthLatitude, BoundsB.EastLongitude);

        double w = seamX - ax0;
        double h = ay1 - ay0;

        // One dissolved road polygon spanning from A into B with 3 holes:
        // holeA strictly in A, holeSeam straddling the A|B seam, holeB strictly in B.
        (double X, double Y)[] roadExterior = Rect(ax0 + (0.1 * w), ay0 + (0.1 * h), bx1 - (0.1 * w), ay0 + (0.9 * h));
        (double X, double Y)[] holeA = Rect(ax0 + (0.2 * w), ay0 + (0.3 * h), ax0 + (0.4 * w), ay0 + (0.6 * h));
        (double X, double Y)[] holeSeam = Rect(seamX - (0.1 * w), ay0 + (0.35 * h), seamX + (0.1 * w), ay0 + (0.65 * h));
        (double X, double Y)[] holeB = Rect(seamX + (0.4 * w), ay0 + (0.3 * h), seamX + (0.7 * w), ay0 + (0.6 * h));

        PlateauContextOutlinesDxfWriter.AreaFeature spanningRoad = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            roadExterior,
            new IReadOnlyList<(double X, double Y)>[] { holeA, holeSeam, holeB },
            "13104-tran-area-1");

        double expectedNetArea = PolygonArea(spanningRoad);
        List<string> warnings = new List<string>();

        // Run 1: A + B together.
        IReadOnlyList<PlateauOnlineGridLinework> ab = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { spanningRoad },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 0, 0, 1, 0, 0) },
            Project,
            Unproject,
            warnings);

        Assert.Empty(warnings);
        Assert.Equal(2, ab.Count);
        PlateauOnlineGridLinework partA = ab.Single(g => g.GridId == GridA);
        PlateauOnlineGridLinework partB = ab.Single(g => g.GridId == GridB);
        Assert.NotEmpty(partA.Areas);
        Assert.NotEmpty(partB.Areas);
        Assert.Contains(partA.Areas, a => a.InteriorRingsMetres.Count == 1); // holeA preserved
        Assert.Contains(partB.Areas, a => a.InteriorRingsMetres.Count == 1); // holeB preserved

        double areaA = partA.Areas.Sum(PolygonArea);
        double areaB = partB.Areas.Sum(PolygonArea);
        Assert.True(areaA > 0d);
        Assert.True(areaB > 0d);
        Assert.Equal(expectedNetArea, areaA + areaB, 4);

        // Zero geometric overlap between A and B.
        Geometry unionA = BuildUnion(partA.Areas);
        Geometry unionB = BuildUnion(partB.Areas);
        Assert.True(unionA.Intersection(unionB).Area < 1e-6);

        // Run 2: A only (even if input was pre-clipped to A or spanning) produces the exact same A coverage.
        IReadOnlyList<PlateauOnlineGridLinework> onlyA = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { spanningRoad },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, 0, 0, 1, 0, 0) },
            Project,
            Unproject,
            warnings);

        Assert.Single(onlyA);
        Assert.Equal(areaA, onlyA[0].Areas.Sum(PolygonArea), 4);
        Assert.True(unionA.SymmetricDifference(BuildUnion(onlyA[0].Areas)).Area < 1e-6);

        // Run 3: B only produces the exact same B coverage.
        IReadOnlyList<PlateauOnlineGridLinework> onlyB = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { spanningRoad },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridB }, true, 0, 0, 0, 1, 0, 0) },
            Project,
            Unproject,
            warnings);

        Assert.Single(onlyB);
        Assert.Equal(areaB, onlyB[0].Areas.Sum(PolygonArea), 4);
        Assert.True(unionB.SymmetricDifference(BuildUnion(onlyB[0].Areas)).Area < 1e-6);

        // End-to-end linked DXF refresh: A+B, then A only -> A is Unchanged and B stays intact!
        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        PlateauLinkedDxfSummary summaryAB = LinkOnlineGrids(host, ab);
        Assert.Equal(2, summaryAB.Created);
        string pathB = host.Types.Values.Single(path => path.Contains(GridB));
        byte[] bytesB = File.ReadAllBytes(pathB);

        PlateauLinkedDxfSummary summaryOnlyA = LinkOnlineGrids(host, onlyA);
        Assert.Equal(1, summaryOnlyA.Unchanged);
        Assert.Equal(2, host.Model.Count);
        Assert.Equal(pathB, host.Types.Values.Single(path => path.Contains(GridB)));
        Assert.Equal(bytesB, File.ReadAllBytes(pathB));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.55)] // Non-zero True North rotation (~31.5 deg)
    public void Line_layer_crossing_and_running_along_seam_neither_loses_nor_duplicates_across_A_B_runs(double rotationRad)
    {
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

        (double Lat, double Lon)? Unproject((double X, double Y) pt)
        {
            double e = (cos * pt.X) + (sin * pt.Y);
            double n = (-sin * pt.X) + (cos * pt.Y);
            return (originLat + (n / 100_000d), originLon + (e / 100_000d));
        }

        double midLat = (BoundsA.SouthLatitude + BoundsA.NorthLatitude) / 2d;
        double lat1 = BoundsA.SouthLatitude + ((BoundsA.NorthLatitude - BoundsA.SouthLatitude) * 0.25d);
        double lat2 = BoundsA.SouthLatitude + ((BoundsA.NorthLatitude - BoundsA.SouthLatitude) * 0.75d);
        double midLonA = (BoundsA.WestLongitude + BoundsA.EastLongitude) / 2d;
        double midLonB = (BoundsB.WestLongitude + BoundsB.EastLongitude) / 2d;

        // Line 1 crosses A|B seam horizontally.
        PlateauContextOutlinesDxfWriter.LineFeature crossingLine = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            new[] { Project(midLat, midLonA), Project(midLat, midLonB) },
            "crossing-road");

        // Line 2 runs directly along the shared A|B vertical seam (A.East == B.West).
        PlateauContextOutlinesDxfWriter.LineFeature seamLine = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            new[] { Project(lat1, BoundsA.EastLongitude), Project(lat2, BoundsA.EastLongitude) },
            "seam-road");

        double expectedTotalLength = LineLength(crossingLine.VerticesMetres) + LineLength(seamLine.VerticesMetres);
        List<string> warnings = new List<string>();

        IReadOnlyList<PlateauOnlineGridLinework> ab = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            new[] { crossingLine, seamLine },
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 0, 0, 0, 0, 2) },
            Project,
            Unproject,
            warnings);

        Assert.Empty(warnings);
        PlateauOnlineGridLinework partA = ab.Single(g => g.GridId == GridA);
        PlateauOnlineGridLinework partB = ab.Single(g => g.GridId == GridB);

        // Crossing line splits into A and B; seam line belongs exclusively to B (West edge), not A (East edge).
        Assert.Single(partA.Lines);
        Assert.Equal(2, partB.Lines.Count);

        double lenA = partA.Lines.Sum(l => LineLength(l.VerticesMetres));
        double lenB = partB.Lines.Sum(l => LineLength(l.VerticesMetres));
        Assert.Equal(expectedTotalLength, lenA + lenB, 4);

        // Re-running A only or B only produces the exact same per-grid line coverage.
        IReadOnlyList<PlateauOnlineGridLinework> onlyA = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            new[] { crossingLine, seamLine },
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, true, 0, 0, 0, 0, 0, 2) },
            Project,
            Unproject,
            warnings);
        IReadOnlyList<PlateauOnlineGridLinework> onlyB = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            new[] { crossingLine, seamLine },
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridB }, true, 0, 0, 0, 0, 0, 2) },
            Project,
            Unproject,
            warnings);

        Assert.Equal(lenA, onlyA.Single().Lines.Sum(l => LineLength(l.VerticesMetres)), 4);
        Assert.Equal(lenB, onlyB.Single().Lines.Sum(l => LineLength(l.VerticesMetres)), 4);
    }

    [Fact]
    public void Building_outline_straddling_seam_with_courtyard_is_not_duplicated_when_adjacent_grid_imports_alone()
    {
        double originLon = BoundsA.WestLongitude;
        double originLat = BoundsA.SouthLatitude;
        (double X, double Y) Project(double lat, double lon) => ((lon - originLon) * 100_000d, (lat - originLat) * 100_000d);
        (double Lat, double Lon)? Unproject((double X, double Y) pt) => (originLat + (pt.Y / 100_000d), originLon + (pt.X / 100_000d));

        (double seamX, double ay0) = Project(BoundsA.SouthLatitude, BoundsA.EastLongitude);
        double midY = Project((BoundsA.SouthLatitude + BoundsA.NorthLatitude) / 2d, BoundsA.EastLongitude).Y;

        // Exterior straddles A|B but its centre is inside A (x from seamX - 30 to seamX + 10 -> centre = seamX - 10).
        // Courtyard sits slightly on B's side (x from seamX + 1 to seamX + 5).
        PlateauContextOutlinesDxfWriter.OutlineFeature exterior = new(
            PlateauOnlineBasemapFeatureBuilder.BuildingsLayer,
            Rect(seamX - 30d, midY - 10d, seamX + 10d, midY + 10d),
            "bldg-straddle");
        PlateauContextOutlinesDxfWriter.OutlineFeature courtyard = new(
            PlateauOnlineBasemapFeatureBuilder.BuildingsLayer,
            Rect(seamX + 1d, midY - 3d, seamX + 5d, midY + 3d),
            "bldg-straddle-courtyard-1");

        List<string> warnings = new List<string>();
        IReadOnlyList<PlateauOnlineGridLinework> ab = PlateauOnlineLineworkGridSplitter.Split(
            new[] { exterior, courtyard },
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA, GridB }, true, 0, 2, 0, 0, 0, 0) },
            Project,
            Unproject,
            warnings);

        // Both exterior and courtyard belong together in GridA, never in GridB.
        Assert.Equal(2, ab.Single(g => g.GridId == GridA).Outlines.Count);
        Assert.Empty(ab.Single(g => g.GridId == GridB).Outlines);

        // Importing GridB alone must NOT pull bldg-straddle into GridB!
        IReadOnlyList<PlateauOnlineGridLinework> onlyB = PlateauOnlineLineworkGridSplitter.Split(
            new[] { exterior, courtyard },
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridB }, true, 0, 2, 0, 0, 0, 0) },
            Project,
            Unproject,
            warnings);

        Assert.Empty(onlyB.Single().Outlines);
    }

    [Fact]
    public void Multiple_municipalities_sharing_one_grid_keep_distinct_source_area_identity_so_importing_one_cannot_erase_the_other()
    {
        double originLon = BoundsA.WestLongitude;
        double originLat = BoundsA.SouthLatitude;
        (double X, double Y) Project(double lat, double lon) => ((lon - originLon) * 100_000d, (lat - originLat) * 100_000d);
        (double Lat, double Lon)? Unproject((double X, double Y) pt) => (originLat + (pt.Y / 100_000d), originLon + (pt.X / 100_000d));

        (double ax0, double ay0) = Project(BoundsA.SouthLatitude, BoundsA.WestLongitude);
        (double ax1, double ay1) = Project(BoundsA.NorthLatitude, BoundsA.EastLongitude);
        double w = ax1 - ax0;
        double h = ay1 - ay0;

        // Shinjuku (13104) occupies north half of GridA; Shibuya (13113) occupies south half of GridA.
        PlateauContextOutlinesDxfWriter.AreaFeature shinjukuRoadV1 = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            Rect(ax0 + (0.1 * w), ay0 + (0.6 * h), ax0 + (0.9 * w), ay0 + (0.8 * h)),
            sourceId: "13104-tran-1");
        PlateauContextOutlinesDxfWriter.AreaFeature shibuyaRoad = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            Rect(ax0 + (0.1 * w), ay0 + (0.1 * h), ax0 + (0.9 * w), ay0 + (0.3 * h)),
            sourceId: "13113-tran-1");

        List<string> warnings = new List<string>();
        IReadOnlyList<PlateauOnlineGridLinework> both = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { shinjukuRoadV1, shibuyaRoad },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[]
            {
                new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, isComplete: true, 0, 0, 0, 1, 0, 0),
                new PlateauOnlineAreaFeatureSlice("13113", new[] { GridA }, isComplete: true, 0, 0, 1, 2, 0, 0)
            },
            Project,
            Unproject,
            warnings);

        Assert.Equal(2, both.Count);
        Assert.Contains(both, g => g.AreaCode == "13104" && g.PartitionId == GridA + "-13104" && g.IsComplete);
        Assert.Contains(both, g => g.AreaCode == "13113" && g.PartitionId == GridA + "-13113" && g.IsComplete);

        // Link both municipalities into the model.
        var host = new PlateauLinkedDxfRefreshTests.FakeHost { CurrentFrame = Frame, ManagedFolder = folder };
        PlateauLinkedDxfSummary createdBoth = LinkOnlineGrids(host, both);
        Assert.Equal(2, createdBoth.Created);
        Assert.Equal(2, host.Model.Count);

        var shibuyaLinkBefore = host.Model.Values.Single(l => l.Path.Contains("13113")).Clone();
        var shinjukuLinkBefore = host.Model.Values.Single(l => l.Path.Contains("13104")).Clone();
        byte[] shibuyaBytesBefore = File.ReadAllBytes(shibuyaLinkBefore.Path);
        string shibuyaKeyBefore = shibuyaLinkBefore.Key!;

        // Now import ONLY Shinjuku (13104) with updated road geometry!
        PlateauContextOutlinesDxfWriter.AreaFeature shinjukuRoadV2 = new(
            PlateauOnlineBasemapFeatureBuilder.RoadsLayer,
            Rect(ax0 + (0.15 * w), ay0 + (0.6 * h), ax0 + (0.85 * w), ay0 + (0.85 * h)),
            sourceId: "13104-tran-1");
        IReadOnlyList<PlateauOnlineGridLinework> onlyShinjuku = PlateauOnlineLineworkGridSplitter.Split(
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            new[] { shinjukuRoadV2 },
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new[] { new PlateauOnlineAreaFeatureSlice("13104", new[] { GridA }, isComplete: true, 0, 0, 0, 1, 0, 0) },
            Project,
            Unproject,
            warnings);

        PlateauLinkedDxfSummary updatedShinjuku = LinkOnlineGrids(host, onlyShinjuku);
        Assert.Equal(1, updatedShinjuku.Replaced);
        Assert.Equal(2, host.Model.Count);

        // Shibuya's link, stamp, and file bytes are completely untouched (NOT erased!).
        var shibuyaLinkAfter = host.Model[shibuyaLinkBefore.Id];
        Assert.Equal(shibuyaKeyBefore, shibuyaLinkAfter.Key);
        Assert.Equal(shibuyaLinkBefore.Path, host.Types[shibuyaLinkAfter.TypeId]);
        Assert.Equal(shibuyaBytesBefore, File.ReadAllBytes(host.Types[shibuyaLinkAfter.TypeId]));
        // Shinjuku refreshed in place.
        Assert.Equal(shinjukuLinkBefore.Id, host.Model.Values.Single(l => l.Path.Contains("13104")).Id);
        Assert.NotEqual(shinjukuLinkBefore.Path, host.Types[shinjukuLinkBefore.TypeId]);
    }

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

    private static (double X, double Y)[] Rect(double x0, double y0, double x1, double y1)
        => new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) };

    private static double PolygonArea(PlateauContextOutlinesDxfWriter.AreaFeature feature)
        => BuildPolygon(feature).Area;

    private static Geometry BuildUnion(IReadOnlyList<PlateauContextOutlinesDxfWriter.AreaFeature> features)
    {
        GeometryFactory factory = new GeometryFactory();
        return factory.CreateGeometryCollection(features.Select(BuildPolygon).ToArray()).Union();
    }

    private static Polygon BuildPolygon(PlateauContextOutlinesDxfWriter.AreaFeature feature)
    {
        GeometryFactory factory = new GeometryFactory();
        LinearRing shell = factory.CreateLinearRing(Close(feature.ExteriorRingMetres));
        LinearRing[] holes = feature.InteriorRingsMetres.Select(r => factory.CreateLinearRing(Close(r))).ToArray();
        return factory.CreatePolygon(shell, holes);
    }

    private static Coordinate[] Close(IReadOnlyList<(double X, double Y)> ring)
        => ring.Select(p => new Coordinate(p.X, p.Y)).Concat(new[] { new Coordinate(ring[0].X, ring[0].Y) }).ToArray();

    private static double LineLength(IReadOnlyList<(double X, double Y)> vertices)
    {
        double sum = 0d;
        for (int i = 0; i + 1 < vertices.Count; i++)
        {
            double dx = vertices[i + 1].X - vertices[i].X;
            double dy = vertices[i + 1].Y - vertices[i].Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return sum;
    }
}
