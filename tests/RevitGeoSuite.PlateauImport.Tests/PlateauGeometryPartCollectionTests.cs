using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Overlay results can mix polygons with points and lines. A walker that recurses through
/// GetGeometryN on every geometry never ends on those, so these tests bound any such walk
/// instead of letting it overflow the test host's stack.
/// </summary>
public sealed class PlateauGeometryPartCollectionTests
{
    private const double FeetToMeters = 0.3048d;
    private static readonly GeometryFactory Factory = new GeometryFactory();
    private static readonly CrsReference ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
    private static readonly CoordinateTransformer Transformer = new CoordinateTransformer(new CrsRegistry());

    [Fact]
    public void Nts_points_and_lines_return_themselves_from_GetGeometryN_so_a_naive_walk_never_ends()
    {
        Geometry[] nonPolygons =
        {
            Factory.CreatePoint(new Coordinate(1, 1)),
            Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(1, 0) }),
            Factory.CreateLinearRing(new[] { new Coordinate(0, 0), new Coordinate(1, 0), new Coordinate(1, 1), new Coordinate(0, 0) })
        };

        foreach (Geometry geometry in nonPolygons)
        {
            Assert.Equal(1, geometry.NumGeometries);
            Assert.Same(geometry, geometry.GetGeometryN(0));
            Assert.Throws<InvalidOperationException>(() => NaiveBoundedWalk(geometry, depth: 0));
        }
    }

    [Fact]
    public void CollectAreaPolygons_keeps_polygons_from_nested_mixed_collections_and_drops_points_lines_and_slivers()
    {
        Polygon a = Square(0, 0, 10);
        Polygon b = Square(20, 0, 5);
        Polygon c = Square(40, 0, 2);
        Polygon zeroArea = Factory.CreatePolygon(new[] { new Coordinate(0, 0), new Coordinate(5, 0), new Coordinate(10, 0), new Coordinate(0, 0) });
        Geometry mixed = Factory.CreateGeometryCollection(new Geometry[]
        {
            Factory.CreatePoint(new Coordinate(1, 1)),
            a,
            Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(1, 0) }),
            Factory.CreateMultiLineString(new[] { Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(0, 1) }) }),
            Factory.CreateGeometryCollection(new Geometry[]
            {
                Factory.CreateMultiPoint(new[] { Factory.CreatePoint(new Coordinate(3, 3)) }),
                zeroArea,
                Factory.CreateMultiPolygon(new[] { b, c })
            }),
            Polygon.Empty
        });

        List<Polygon> polygons = ContextGeometryBuilder.CollectAreaPolygons(mixed);

        Assert.Equal(new[] { a, b, c }, polygons);
        Assert.Empty(ContextGeometryBuilder.CollectAreaPolygons(Factory.CreatePoint(new Coordinate(0, 0))));
        Assert.Empty(ContextGeometryBuilder.CollectAreaPolygons(Factory.CreateLineString(new[] { new Coordinate(0, 0), new Coordinate(1, 0) })));
    }

    [Fact]
    public void Land_use_touching_its_tile_edge_from_outside_keeps_only_the_area_inside()
    {
        // Two consecutive projected samples of the tile's south edge, built exactly as the clip region is.
        MeshBounds bounds = new JapanMeshCalculator().GetBounds(new MeshCode { Value = "53394536" });
        Coordinate p0 = SouthEdgeSample(bounds, 3);
        Coordinate p1 = SouthEdgeSample(bounds, 4);
        Coordinate q = SouthEdgeSample(bounds, 7);
        double y = p1.Y;

        // The polygon lies south of the tile except one tab reaching north into it; its edge p0-p1 runs
        // along the tile edge, so the raw intersection is a line plus a polygon.
        Coordinate[] shell =
        {
            p0,
            p1,
            new Coordinate(p1.X, y - 20),
            new Coordinate(q.X, y - 20),
            new Coordinate(q.X, y + 20),
            new Coordinate(q.X + 10, y + 20),
            new Coordinate(q.X + 10, y - 30),
            new Coordinate(p0.X, y - 30),
            p0
        };
        Geometry raw = Factory.CreatePolygon(shell).Intersection(TileRegion(bounds));
        Assert.Contains(Flatten(raw), part => part is LineString);
        Assert.Contains(Flatten(raw), part => part is Polygon);

        PlateauContextFeature landUse = new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.LandUse,
            Id = "edge-tab",
            Name = "edge-tab",
            TileId = "53394536",
            ExteriorRing = shell.Select(c => new PlateauCoordinate3D(c.X, c.Y, 0d)).ToArray()
        };

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            new PlateauFolderScanResult
            {
                CityModels = new[]
                {
                    new PlateauCityModel { SourcePath = "53394536_luse_6697_op.gml", FileTileId = "53394536", EpsgCode = 6677, Features = new[] { landUse } }
                }
            },
            new PlateauImportReferenceContext { ProjectCrs = ProjectCrs, AnchorProjectedCoordinate = new ProjectedCoordinate(0d, 0d) },
            new[] { PlateauFeatureType.LandUse },
            new[] { "53394536" });

        ContextShapePlan shape = Assert.Single(plan.Shapes);
        Assert.Equal("53394536", shape.TileId);
        Assert.Empty(plan.SkippedFeatures);
        double area = Math.Abs(shape.FootprintPointsFeet.Select((p, i) =>
        {
            (double XFeet, double YFeet) next = shape.FootprintPointsFeet.ElementAt((i + 1) % shape.FootprintPointsFeet.Count);
            return (p.XFeet * next.YFeet) - (next.XFeet * p.YFeet);
        }).Sum() / 2d) * FeetToMeters * FeetToMeters;
        Assert.Equal(CollectArea(raw), area, 0.01d);
    }

    private static void NaiveBoundedWalk(Geometry geometry, int depth)
    {
        if (depth > 64)
        {
            throw new InvalidOperationException("The walk did not terminate.");
        }

        if (geometry is Polygon)
        {
            return;
        }

        for (int index = 0; index < geometry.NumGeometries; index++)
        {
            NaiveBoundedWalk(geometry.GetGeometryN(index), depth + 1);
        }
    }

    private static IEnumerable<Geometry> Flatten(Geometry geometry)
    {
        if (geometry is GeometryCollection collection)
        {
            return Enumerable.Range(0, collection.NumGeometries).SelectMany(index => Flatten(collection.GetGeometryN(index)));
        }

        return new[] { geometry };
    }

    private static double CollectArea(Geometry geometry) => Flatten(geometry).OfType<Polygon>().Sum(polygon => polygon.Area);

    private static Polygon Square(double x, double y, double size) => Factory.CreatePolygon(new[]
    {
        new Coordinate(x, y),
        new Coordinate(x + size, y),
        new Coordinate(x + size, y + size),
        new Coordinate(x, y + size),
        new Coordinate(x, y)
    });

    private static Coordinate SouthEdgeSample(MeshBounds bounds, int index)
    {
        double t = (double)index / 12;
        ProjectedCoordinate projected = Transformer.Project(
            new GeographicCoordinate(bounds.SouthLatitude, bounds.WestLongitude + (t * (bounds.EastLongitude - bounds.WestLongitude))),
            ProjectCrs);
        return new Coordinate(projected.Easting, projected.Northing);
    }

    private static Polygon TileRegion(MeshBounds bounds)
    {
        List<Coordinate> ring = new List<Coordinate>();
        for (int i = 0; i < 12; i++)
        {
            double t = (double)i / 12;
            ring.Add(Project(bounds.SouthLatitude, bounds.WestLongitude + (t * (bounds.EastLongitude - bounds.WestLongitude))));
        }

        for (int i = 0; i < 12; i++)
        {
            double t = (double)i / 12;
            ring.Add(Project(bounds.SouthLatitude + (t * (bounds.NorthLatitude - bounds.SouthLatitude)), bounds.EastLongitude));
        }

        for (int i = 0; i < 12; i++)
        {
            double t = (double)i / 12;
            ring.Add(Project(bounds.NorthLatitude, bounds.EastLongitude - (t * (bounds.EastLongitude - bounds.WestLongitude))));
        }

        for (int i = 0; i < 12; i++)
        {
            double t = (double)i / 12;
            ring.Add(Project(bounds.NorthLatitude - (t * (bounds.NorthLatitude - bounds.SouthLatitude)), bounds.WestLongitude));
        }

        ring.Add(new Coordinate(ring[0]));
        return Factory.CreatePolygon(ring.ToArray());
    }

    private static Coordinate Project(double latitude, double longitude)
    {
        ProjectedCoordinate projected = Transformer.Project(new GeographicCoordinate(latitude, longitude), ProjectCrs);
        return new Coordinate(projected.Easting, projected.Northing);
    }
}
