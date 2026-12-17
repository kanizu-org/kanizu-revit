using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Coordinates;
using Xunit;

namespace RevitGeoSuite.Tiles3DExport.Tests;

/// <summary>
/// An element that did not change must land on the same grid position and the same ECEF point
/// wherever the rest of the export moves the centroid, also for a true north model.
/// </summary>
public sealed class Tiles3DTrueNorthRebaseInvarianceTests
{
    private const int Epsg = 6677;
    private const double AnchorEasting = -5995.185d;
    private const double AnchorNorthing = -35367.23d;
    private const double AnchorHeight = 40d;

    private static readonly CoordinateTransformer Transformer = new CoordinateTransformer(new CrsRegistry());
    private static readonly Tiles3DPoint Element = new Tiles3DPoint(10d, 20d, 3d);

    public static IEnumerable<object?[]> Shifts()
    {
        foreach (NorthReference? north in new NorthReference?[] { NorthReference.TrueNorth, NorthReference.GridNorth, null })
        {
            yield return new object?[] { north, 0d, 400d };
            yield return new object?[] { north, 400d, 0d };
        }
    }

    [Theory]
    [MemberData(nameof(Shifts))]
    public void An_unchanged_element_keeps_its_indexed_grid_position_when_the_centroid_moves(
        NorthReference? north,
        double centroidShiftEast,
        double centroidShiftNorth)
    {
        double[] near = IndexedMin(Package(north, Companion(0d, 0d)));
        double[] far = IndexedMin(Package(north, Companion(centroidShiftEast, centroidShiftNorth)));

        (double expectedEasting, double expectedNorthing) = ExpectedGrid(north);
        for (int axis = 0; axis < 3; axis++)
        {
            Assert.True(Math.Abs(near[axis] - far[axis]) <= 0.001d, $"axis {axis}: {near[axis]} vs {far[axis]}");
        }

        Assert.True(Math.Abs(far[0] - expectedEasting) <= 0.001d, $"easting {far[0]} vs {expectedEasting}");
        Assert.True(Math.Abs(far[1] - expectedNorthing) <= 0.001d, $"northing {far[1]} vs {expectedNorthing}");
        Assert.True(Math.Abs(far[2] - (AnchorHeight + Element.Z)) <= 0.001d, $"height {far[2]}");
    }

    [Theory]
    [MemberData(nameof(Shifts))]
    public void An_unchanged_vertex_lands_on_the_same_ecef_point_rebased_or_not(
        NorthReference? north,
        double centroidShiftEast,
        double centroidShiftNorth)
    {
        Tiles3DExportPackage placedOnly = Package(north, Companion(0d, 0d));
        new Tiles3DExactPlacement(Transformer).Place(placedOnly);
        (double X, double Y, double Z) reference = ElementEcef(placedOnly);

        foreach (Tiles3DExportPackage rebased in new[]
        {
            Package(north, Companion(0d, 0d)),
            Package(north, Companion(centroidShiftEast, centroidShiftNorth)),
        })
        {
            new Tiles3DPreciseCrsAnchorRebaser(Transformer).Rebase(rebased);
            new Tiles3DExactPlacement(Transformer).Place(rebased);
            (double X, double Y, double Z) placed = ElementEcef(rebased);

            double drift = Math.Sqrt(
                Math.Pow(placed.X - reference.X, 2) + Math.Pow(placed.Y - reference.Y, 2) + Math.Pow(placed.Z - reference.Z, 2));
            Assert.True(drift < 0.0005d, $"the vertex drifted {drift * 1000d:F3} mm");
        }
    }

    /// <summary>A second element whose position puts the bounding box centre this far from the element.</summary>
    private static Tiles3DPoint Companion(double centroidShiftEast, double centroidShiftNorth) =>
        new Tiles3DPoint(Element.X + (2d * centroidShiftEast), Element.Y + (2d * centroidShiftNorth), Element.Z);

    private static (double Easting, double Northing) ExpectedGrid(NorthReference? north)
    {
        if (north != NorthReference.TrueNorth)
        {
            return (AnchorEasting + Element.X, AnchorNorthing + Element.Y);
        }

        GeographicCoordinate anchor = AnchorGeographic();
        double gamma = JapanGeodesyMath.ComputeMeridianConvergenceRadians(anchor.Latitude, anchor.Longitude, Epsg);
        double cos = Math.Cos(gamma);
        double sin = Math.Sin(gamma);
        return (
            AnchorEasting + (cos * Element.X) - (sin * Element.Y),
            AnchorNorthing + (sin * Element.X) + (cos * Element.Y));
    }

    private static double[] IndexedMin(Tiles3DExportPackage package)
    {
        new Tiles3DPreciseCrsAnchorRebaser(Transformer).Rebase(package);
        return new Tiles3DElementIndexWriter().Build(package).Elements.Single(e => e.UniqueId == "element").Min;
    }

    private static (double X, double Y, double Z) ElementEcef(Tiles3DExportPackage package)
    {
        Tiles3DExportReferenceContext context = package.ReferenceContext;
        Tiles3DPoint enu = package.Meshes.Single(m => m.Metadata.RevitUniqueId == "element").Triangles[0].A;
        double lat = GeospatialTransformBuilder.DegreesToRadians(context.AnchorLatitude);
        double lon = GeospatialTransformBuilder.DegreesToRadians(context.AnchorLongitude);
        (double x, double y, double z) = GeospatialTransformBuilder.ToEcef(lat, lon, context.AnchorElevationMeters);
        double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat), sinLon = Math.Sin(lon), cosLon = Math.Cos(lon);
        return (
            x - (sinLon * enu.X) - (sinLat * cosLon * enu.Y) + (cosLat * cosLon * enu.Z),
            y + (cosLon * enu.X) - (sinLat * sinLon * enu.Y) + (cosLat * sinLon * enu.Z),
            z + (cosLat * enu.Y) + (sinLat * enu.Z));
    }

    private static GeographicCoordinate AnchorGeographic() =>
        Transformer.Unproject(new ProjectedCoordinate(AnchorEasting, AnchorNorthing), new CrsReference { EpsgCode = Epsg });

    private static Tiles3DExportPackage Package(NorthReference? north, Tiles3DPoint companion)
    {
        GeographicCoordinate anchor = AnchorGeographic();
        var meshes = new List<Tiles3DMeshPrimitive>
        {
            Mesh("element", Element),
            Mesh("companion", companion),
        };
        return new Tiles3DExportPackage
        {
            ReferenceContext = new Tiles3DExportReferenceContext
            {
                ProjectCrs = new CrsReference { EpsgCode = Epsg },
                AnchorProjectedCoordinate = new ProjectedCoordinate(AnchorEasting, AnchorNorthing),
                AnchorLatitude = anchor.Latitude,
                AnchorLongitude = anchor.Longitude,
                AnchorElevationMeters = AnchorHeight,
                NorthReference = north,
            },
            Meshes = meshes,
            BoundingBox = new[]
            {
                (Element.X + companion.X) / 2d, (Element.Y + companion.Y) / 2d, (Element.Z + companion.Z) / 2d,
                Math.Max(Math.Abs(companion.X - Element.X) / 2d, 0.01d), 0d, 0d,
                0d, Math.Max(Math.Abs(companion.Y - Element.Y) / 2d, 0.01d), 0d,
                0d, 0d, 0.01d,
            },
        };
    }

    private static Tiles3DMeshPrimitive Mesh(string uniqueId, Tiles3DPoint point) => new Tiles3DMeshPrimitive
    {
        Metadata = new Tiles3DObjectMetadata { RevitUniqueId = uniqueId },
        Triangles = new List<Tiles3DTriangle> { new Tiles3DTriangle(point, point, point) },
    };
}
