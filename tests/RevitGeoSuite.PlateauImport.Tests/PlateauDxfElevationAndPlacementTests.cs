using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.PlateauImport;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Verifies shared-placement DXF Z elevation consistency (local and online: polylines, open lines,
/// R12 SOLID fills, modern HATCH fills, and marker all land at the intended internal elevation) and
/// full 3D placement transform verification (Z translation, Y/Z axes, scale, rotation, tilt, reflection).
/// </summary>
public sealed class PlateauDxfElevationAndPlacementTests : IDisposable
{
    private readonly string root;

    public PlateauDxfElevationAndPlacementTests()
    {
        root = Path.Combine(Path.GetTempPath(), "plateau-dxf-elev-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(25.0, 0.0)]   // Internal Z0 at shared +25m -> emitted at +25m -> unmaps to internal Z = 0m
    [InlineData(-25.0, 0.0)]  // Shared origin at internal +25m (internal Z0 at shared -25m) -> emitted at -25m -> unmaps to internal Z = 0m
    [InlineData(25.0, 4.2)]   // Non-zero target internal elevation (+4.2m) -> emitted at +29.2m -> unmaps to internal Z = +4.2m
    public void Shared_online_outline_dxf_lands_all_geometry_at_intended_internal_elevation(
        double originElevationMetres,
        double intendedInternalElevationMetres)
    {
        PlateauLinkedDxfFrame frame = new PlateauLinkedDxfFrame(
            Math.Cos(0.35), -Math.Sin(0.35),
            Math.Sin(0.35), Math.Cos(0.35),
            originEastMetres: -12000d,
            originNorthMetres: 34000d,
            originElevationMetres: originElevationMetres);

        string dxfPath = Path.Combine(root, $"online-{originElevationMetres}-{intendedInternalElevationMetres}.dxf");
        PlateauContextOutlinesDxfWriter.OutlineFeature[] outlines =
        {
            new("PLATEAU_BUILDINGS", new (double X, double Y)[] { (10, 20), (30, 20), (30, 40), (10, 40) }, "b1")
        };
        PlateauContextOutlinesDxfWriter.AreaFeature[] areas =
        {
            new("PLATEAU_ROADS", new (double X, double Y)[] { (50, 0), (70, 0), (70, 10), (50, 10) }, sourceId: "r1")
        };
        PlateauContextOutlinesDxfWriter.LineFeature[] lines =
        {
            new("PLATEAU_ROADS", new (double X, double Y)[] { (80, 0), (95, 15) }, "l1")
        };

        PlateauImportReferenceContext referenceContext = new PlateauImportReferenceContext
        {
            AnchorXFeet = 0d,
            AnchorYFeet = 0d,
            AnchorZFeet = 10d // 3.048 m internal marker Z
        };

        new PlateauContextDxfImporter().WriteOutlineDxf(
            outlines,
            areas,
            lines,
            referenceContext,
            dxfPath,
            fileFrame: frame,
            internalElevationMetres: intendedInternalElevationMetres);

        string dxf = File.ReadAllText(dxfPath);
        double expectedSharedZ = intendedInternalElevationMetres + originElevationMetres;

        // Every POLYLINE header, VERTEX, and SOLID vertex must carry the exact mapped shared Z.
        List<Vector3d> geometryPoints = ExtractEntityPoints(dxf, "VERTEX", "SOLID");
        Assert.NotEmpty(geometryPoints);
        foreach (Vector3d sharedPt in geometryPoints)
        {
            Assert.Equal(expectedSharedZ, sharedPt.Z, 6);
            Vector3d roundTrippedInternal = frame.Unmap(sharedPt);
            Assert.Equal(intendedInternalElevationMetres, roundTrippedInternal.Z, 6);
        }

        List<double> polylineHeaderZ = ExtractEntityZValues(dxf, "POLYLINE");
        Assert.Equal(2, polylineHeaderZ.Count); // 1 building outline + 1 open road line
        Assert.All(polylineHeaderZ, z => Assert.Equal(expectedSharedZ, z, 6));

        // Marker still lands at its own AnchorZ after unmapping.
        List<double> markerZ = ExtractEntityZValues(dxf, "CIRCLE", "LINE");
        Assert.NotEmpty(markerZ);
        double expectedMarkerSharedZ = (referenceContext.AnchorZFeet * 0.3048d) + originElevationMetres;
        Assert.All(markerZ, z => Assert.Equal(expectedMarkerSharedZ, z, 6));
    }

    [Fact]
    public void Shared_local_model_dxf_writes_outlines_and_dissolved_roads_at_mapped_internal_z0()
    {
        PlateauLinkedDxfFrame frame = new PlateauLinkedDxfFrame(
            Math.Cos(-0.2), -Math.Sin(-0.2),
            Math.Sin(-0.2), Math.Cos(-0.2),
            originEastMetres: 500d,
            originNorthMetres: -800d,
            originElevationMetres: 25d);

        ContextImportPlan plan = new ContextImportPlan
        {
            ReferenceContext = new PlateauImportReferenceContext(),
            SelectedTileIds = new[] { "53394611" },
            Shapes = new[]
            {
                new ContextShapePlan
                {
                    TileId = "53394611",
                    SourceFeatureId = "bldg-1",
                    FeatureType = PlateauFeatureType.Building,
                    FootprintPointsFeet = new (double, double)[] { (0, 0), (30, 0), (30, 30), (0, 30) }
                },
                new ContextShapePlan
                {
                    TileId = "53394611",
                    SourceFeatureId = "road-1",
                    FeatureType = PlateauFeatureType.Road,
                    FootprintPointsFeet = new (double, double)[] { (40, 0), (80, 0), (80, 20), (40, 20) }
                }
            }
        };

        string dxfPath = Path.Combine(root, "local-shared.dxf");
        PlateauContextDxfImporter.DxfBuildResult result = new PlateauContextDxfImporter().WriteModelDxf(plan, dxfPath, frame);
        Assert.True(result.OutlineCount > 0);
        Assert.True(result.AreaFillCount > 0);

        string dxf = File.ReadAllText(dxfPath);
        List<double> zValues = ExtractEntityZValues(dxf, "POLYLINE", "VERTEX", "SOLID");
        Assert.NotEmpty(zValues);
        Assert.All(zValues, z => Assert.Equal(25d, z, 6));
    }

    [Fact]
    public void Modern_hatch_mode_writes_requested_elevation_in_group_code_30()
    {
        PlateauContextOutlinesDxfWriter.AreaFeature[] areas =
        {
            new("PLATEAU_ROADS", new (double X, double Y)[] { (0, 0), (10, 0), (10, 10), (0, 10) }, sourceId: "r1")
        };

        using StringWriter writer = new StringWriter();
        PlateauContextOutlinesDxfWriter.Write(
            writer,
            Array.Empty<PlateauContextOutlinesDxfWriter.OutlineFeature>(),
            areas,
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new Vector3d(0, 0, 25d),
            Vector3d.Zero,
            PlateauDxfRoadFillMode.ModernHatch,
            elevationMetres: 25d);

        List<double> hatchZ = ExtractEntityZValues(writer.ToString(), "HATCH");
        Assert.Single(hatchZ);
        Assert.Equal(25d, hatchZ[0], 6);
    }

    [Fact]
    public void Legacy_model_frame_dxf_without_shared_frame_stays_at_z0()
    {
        string dxfPath = Path.Combine(root, "legacy-model.dxf");
        PlateauContextOutlinesDxfWriter.OutlineFeature[] outlines =
        {
            new("PLATEAU_BUILDINGS", new (double X, double Y)[] { (0, 0), (10, 0), (10, 10), (0, 10) }, "b1")
        };

        new PlateauContextDxfImporter().WriteOutlineDxf(
            outlines,
            Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
            Array.Empty<PlateauContextOutlinesDxfWriter.LineFeature>(),
            new PlateauImportReferenceContext(),
            dxfPath,
            fileFrame: null);

        List<double> zValues = ExtractEntityZValues(File.ReadAllText(dxfPath), "POLYLINE", "VERTEX");
        Assert.NotEmpty(zValues);
        Assert.All(zValues, z => Assert.Equal(0d, z, 6));
    }

    [Fact]
    public void Frame_equality_detects_elevation_change()
    {
        PlateauLinkedDxfFrame a = new PlateauLinkedDxfFrame(1d, 0d, 0d, 1d, 100d, 200d, 0d);
        PlateauLinkedDxfFrame b = new PlateauLinkedDxfFrame(1d, 0d, 0d, 1d, 100d, 200d, 25d);
        PlateauLinkedDxfFrame c = new PlateauLinkedDxfFrame(1d, 0d, 0d, 1d, 100d, 200d, 0.0005d);

        Assert.False(a.Equals(b));
        Assert.True(a.Equals(c));
    }

    [Fact]
    public void Placement_verifier_accepts_exact_and_within_tolerance_rigid_shared_transform()
    {
        double angle = 0.42;
        Vector3d origin = new Vector3d(120d, -340d, -82.021d); // -25m in feet
        Vector3d bx = new Vector3d(Math.Cos(angle), Math.Sin(angle), 0d);
        Vector3d by = new Vector3d(-Math.Sin(angle), Math.Cos(angle), 0d);
        Vector3d bz = new Vector3d(0d, 0d, 1d);

        Assert.True(PlateauLinkedDxfFrame.PlacementTransformMatches(origin, bx, by, bz, origin, bx, by, bz));

        // Tiny drift within 0.01 ft tolerance still matches.
        Vector3d nudged = new Vector3d(origin.X + 0.005d, origin.Y - 0.005d, origin.Z + 0.005d);
        Assert.True(PlateauLinkedDxfFrame.PlacementTransformMatches(nudged, bx, by, bz, origin, bx, by, bz));
    }

    [Fact]
    public void Placement_verifier_rejects_z_move_xy_move_rotation_scale_shear_tilt_and_reflections()
    {
        double angle = 0.42;
        Vector3d origin = new Vector3d(120d, -340d, -82.021d);
        Vector3d bx = new Vector3d(Math.Cos(angle), Math.Sin(angle), 0d);
        Vector3d by = new Vector3d(-Math.Sin(angle), Math.Cos(angle), 0d);
        Vector3d bz = new Vector3d(0d, 0d, 1d);

        // User moved in Z (e.g., 0.1 ft vertical nudge).
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            new Vector3d(origin.X, origin.Y, origin.Z + 0.1d), bx, by, bz, origin, bx, by, bz));

        // User moved in X or Y.
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            new Vector3d(origin.X + 0.05d, origin.Y, origin.Z), bx, by, bz, origin, bx, by, bz));
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            new Vector3d(origin.X, origin.Y - 0.05d, origin.Z), bx, by, bz, origin, bx, by, bz));

        // User reflected/mirrored across X axis (BasisX unchanged, BasisY negated -> determinant = -1).
        Vector3d mirroredBy = new Vector3d(-by.X, -by.Y, -by.Z);
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin, bx, mirroredBy, bz, origin, bx, by, bz));

        // User reflected/mirrored across Y axis (BasisX negated).
        Vector3d mirroredBx = new Vector3d(-bx.X, -bx.Y, -bx.Z);
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin, mirroredBx, by, bz, origin, bx, by, bz));

        // User flipped Z axis (BasisZ negated).
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin, bx, by, new Vector3d(0d, 0d, -1d), origin, bx, by, bz));

        // User scaled uniformly (2x) — previously hidden by BasisX.Normalize()!
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin,
            new Vector3d(bx.X * 2d, bx.Y * 2d, bx.Z * 2d),
            new Vector3d(by.X * 2d, by.Y * 2d, by.Z * 2d),
            new Vector3d(0d, 0d, 2d),
            origin, bx, by, bz));

        // User scaled non-uniformly on Y axis or sheared Y axis.
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin, bx, new Vector3d(by.X * 1.1d, by.Y * 1.1d, 0d), bz, origin, bx, by, bz));

        // User rotated slightly in plan.
        double badAngle = angle + 0.001;
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin,
            new Vector3d(Math.Cos(badAngle), Math.Sin(badAngle), 0d),
            new Vector3d(-Math.Sin(badAngle), Math.Cos(badAngle), 0d),
            bz,
            origin, bx, by, bz));

        // User tilted out of XY plane.
        double tilt = 0.01;
        Vector3d tiltedBy = new Vector3d(by.X * Math.Cos(tilt), by.Y * Math.Cos(tilt), Math.Sin(tilt));
        Vector3d tiltedBz = new Vector3d(-by.X * Math.Sin(tilt), -by.Y * Math.Sin(tilt), Math.Cos(tilt));
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            origin, bx, tiltedBy, tiltedBz, origin, bx, by, bz));

        // Non-finite input rejected.
        Assert.False(PlateauLinkedDxfFrame.PlacementTransformMatches(
            new Vector3d(double.NaN, origin.Y, origin.Z), bx, by, bz, origin, bx, by, bz));
    }

    private static List<double> ExtractEntityZValues(string dxf, params string[] entityTypes)
    {
        HashSet<string> wanted = new HashSet<string>(entityTypes, StringComparer.Ordinal);
        string[] lines = dxf.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        List<double> result = new List<double>();
        string? currentEntity = null;
        for (int i = 0; i + 1 < lines.Length; i += 2)
        {
            if (!int.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
            {
                continue;
            }

            string value = lines[i + 1].Trim();
            if (code == 0)
            {
                currentEntity = value;
                continue;
            }

            if (currentEntity is not null && wanted.Contains(currentEntity) && (code == 30 || code == 31 || code == 32 || code == 33))
            {
                result.Add(double.Parse(value, CultureInfo.InvariantCulture));
            }
        }

        return result;
    }

    private static List<Vector3d> ExtractEntityPoints(string dxf, params string[] entityTypes)
    {
        HashSet<string> wanted = new HashSet<string>(entityTypes, StringComparer.Ordinal);
        string[] lines = dxf.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        List<Vector3d> points = new List<Vector3d>();
        string? currentEntity = null;
        Dictionary<int, double> current = new Dictionary<int, double>();

        void Flush()
        {
            if (currentEntity is null || !wanted.Contains(currentEntity))
            {
                return;
            }

            for (int corner = 0; corner <= 3; corner++)
            {
                if (current.TryGetValue(10 + corner, out double x)
                    && current.TryGetValue(20 + corner, out double y)
                    && current.TryGetValue(30 + corner, out double z))
                {
                    points.Add(new Vector3d(x, y, z));
                }
            }
        }

        for (int i = 0; i + 1 < lines.Length; i += 2)
        {
            if (!int.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
            {
                continue;
            }

            string value = lines[i + 1].Trim();
            if (code == 0)
            {
                Flush();
                currentEntity = value;
                current.Clear();
                continue;
            }

            if (currentEntity is not null && wanted.Contains(currentEntity)
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                current[code] = parsed;
            }
        }

        Flush();
        return points;
    }
}
