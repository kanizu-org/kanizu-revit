using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Dem;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// A 6-digit parent mesh file that stands in for selected 8-digit children must produce geometry
/// owned by those children (tile ID, extent and relief), never by the parent.
/// 53394536 | 53394537 | 53394538 lie west to east; 53394546 is north of 53394536.
/// </summary>
public sealed class PlateauParentChildScopeTests
{
    private const string Parent = "533945";
    private const string T36 = "53394536";
    private const string T37 = "53394537";
    private const string T38 = "53394538";
    private const string T46 = "53394546";
    private const double FeetToMeters = 0.3048d;
    private static readonly CrsReference ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
    private static readonly CoordinateTransformer Transformer = new CoordinateTransformer(new CrsRegistry());
    private static readonly JapanMeshCalculator Mesh = new JapanMeshCalculator();

    public static IEnumerable<object[]> AreaTypes() => new[]
    {
        new object[] { PlateauFeatureType.Road },
        new object[] { PlateauFeatureType.Sidewalk },
        new object[] { PlateauFeatureType.LandUse },
        new object[] { PlateauFeatureType.Relief }
    };

    [Theory]
    [MemberData(nameof(AreaTypes))]
    public void Parent_area_features_are_clipped_into_each_uncovered_child_under_the_child_tile_id(PlateauFeatureType type)
    {
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c37 = Center(T37);
        ProjectedCoordinate c38 = Center(T38);
        double border3637 = EastBorder(T36).Easting;
        double border3738 = EastBorder(T37).Easting;

        PlateauCityModel parent = Model(Parent, new[]
        {
            Area(type, "wide", Parent, c36.Easting, c36.Northing - 20, c38.Easting, c38.Northing + 20, 0d),
            Area(type, "inside-37", Parent, c37.Easting - 20, c37.Northing - 20, c37.Easting + 20, c37.Northing + 20, 0d),
            Area(type, "in-unselected-39", Parent, Center("53394539").Easting - 20, c37.Northing - 20, Center("53394539").Easting + 20, c37.Northing + 20, 0d)
        });
        PlateauCityModel child37 = Model(T37, new[]
        {
            Area(type, "child-37", T37, c37.Easting - 30, c37.Northing - 30, c37.Easting + 30, c37.Northing + 30, 0d)
        });

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parent, child37 } },
            IdentityContext(),
            new[] { type },
            new[] { T36, T37, T38 });

        Assert.DoesNotContain(plan.Shapes, shape => shape.TileId == Parent);
        Assert.Empty(plan.SkippedFeatures);

        ContextShapePlan[] wide = plan.Shapes.Where(shape => shape.SourceFeatureId.StartsWith("wide", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { T36, T38 }, wide.Select(shape => shape.TileId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Equal(wide.Length, wide.Select(shape => shape.SourceFeatureId).Distinct(StringComparer.Ordinal).Count());
        foreach (ContextShapePlan shape in wide)
        {
            AssertFootprintInsideTile(shape, shape.TileId);
        }

        ContextShapePlan part36 = wide.Single(shape => shape.TileId == T36);
        ContextShapePlan part38 = wide.Single(shape => shape.TileId == T38);
        double height = c38.Northing - c36.Northing + 40d;
        Assert.Equal((border3637 - c36.Easting) * height, FootprintAreaSquareMeters(part36), 0.5d);
        Assert.Equal((c38.Easting - border3738) * height, FootprintAreaSquareMeters(part38), 0.5d);

        Assert.DoesNotContain(plan.Shapes, shape => shape.SourceFeatureId.StartsWith("inside-37", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Shapes, shape => shape.SourceFeatureId.StartsWith("in-unselected-39", StringComparison.Ordinal));
        Assert.Equal(T37, Assert.Single(plan.Shapes, shape => shape.SourceFeatureId == "child-37").TileId);
    }

    [Fact]
    public void Parent_buildings_stay_whole_and_belong_to_exactly_one_selected_child_across_reimport_scopes()
    {
        double border3637 = EastBorder(T36).Easting;
        double border3738 = EastBorder(T37).Easting;
        double y = Center(T36).Northing;

        PlateauCityModel parent = Model(Parent, new PlateauContextFeature[]
        {
            Building("mostly-36", Parent, border3637 - 30, y - 10, border3637 + 10, y + 10),
            Building("mostly-37", Parent, border3637 - 10, y - 10, border3637 + 30, y + 10),
            Building("mostly-38", Parent, border3738 - 10, y - 10, border3738 + 30, y + 10),
            Building("far-38", Parent, Center(T38).Easting - 10, y - 10, Center(T38).Easting + 10, y + 10)
        });
        PlateauFolderScanResult scan = new PlateauFolderScanResult { CityModels = new[] { parent } };
        ContextGeometryBuilder builder = new ContextGeometryBuilder();

        ContextImportPlan both = builder.BuildPlan(scan, IdentityContext(), new[] { PlateauFeatureType.Building }, new[] { T36, T37 });
        Assert.Equal(
            new[] { ("mostly-36", T36), ("mostly-37", T37) },
            both.Shapes.Select(shape => (shape.SourceFeatureId, shape.TileId)).OrderBy(item => item.SourceFeatureId, StringComparer.Ordinal).ToArray());
        Assert.All(both.Shapes, shape => Assert.Equal(4, shape.FootprintPointsFeet.Count));
        Assert.Empty(both.SkippedFeatures);

        ContextImportPlan only36 = builder.BuildPlan(scan, IdentityContext(), new[] { PlateauFeatureType.Building }, new[] { T36 });
        Assert.Equal(("mostly-36", T36), Single(only36));
        Assert.Empty(only36.SkippedFeatures);

        ContextImportPlan only37 = builder.BuildPlan(scan, IdentityContext(), new[] { PlateauFeatureType.Building }, new[] { T37 });
        Assert.Equal(("mostly-37", T37), Single(only37));
        Assert.Empty(only37.SkippedFeatures);
    }

    [Fact]
    public void Parent_bridge_is_kept_whole_under_the_child_that_owns_it()
    {
        double border = EastBorder(T36).Easting;
        double y = Center(T36).Northing;
        PlateauContextFeature bridge = Bridge("bridge-37", Parent, border - 20, y - 5, border + 60, y + 5);
        PlateauFolderScanResult scan = new PlateauFolderScanResult { CityModels = new[] { Model(Parent, new[] { bridge }) } };
        ContextGeometryBuilder builder = new ContextGeometryBuilder();

        ContextImportPlan only36 = builder.BuildPlan(scan, IdentityContext(), new[] { PlateauFeatureType.Bridge }, new[] { T36 });
        Assert.Empty(only36.Shapes);
        Assert.Empty(only36.SkippedFeatures);

        ContextImportPlan both = builder.BuildPlan(scan, IdentityContext(), new[] { PlateauFeatureType.Bridge }, new[] { T36, T37 });
        ContextShapePlan shape = Assert.Single(both.Shapes);
        Assert.Equal(T37, shape.TileId);
        Assert.Equal(80d * 10d, FootprintAreaSquareMeters(shape), 3);
    }

    [Fact]
    public void Detailed_mode_clips_parent_relief_triangles_per_child_and_keeps_buildings_whole()
    {
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c37 = Center(T37);
        ProjectedCoordinate c38 = Center(T38);
        double border3637 = EastBorder(T36).Easting;
        double x0 = c36.Easting;
        Func<double, double> plane = x => 10d + (0.002d * (x - x0));

        PlateauCityModel parentDem = Model(Parent, new[]
        {
            Relief("parent-dem", Parent, c36.Easting, c36.Northing - 40, c38.Easting, c38.Northing + 40, plane)
        });
        PlateauCityModel child37Dem = Model(T37, new[]
        {
            Relief("child-dem-37", T37, c37.Easting - 50, c37.Northing - 50, c37.Easting + 50, c37.Northing + 50, _ => 25d)
        });
        PlateauCityModel parentBldg = Model(Parent, new PlateauContextFeature[]
        {
            DetailedBuilding("straddle-36", Parent, border3637 - 30, c36.Northing - 10, border3637 + 10, c36.Northing + 10)
        });

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parentDem, child37Dem, parentBldg } },
            IdentityContext(),
            new[] { PlateauFeatureType.Relief, PlateauFeatureType.Building },
            new[] { T36, T37, T38 },
            PlateauGeometryImportMode.DetailedDirectShape);

        Assert.DoesNotContain(plan.Shapes, shape => shape.TileId == Parent);
        Assert.Empty(plan.SkippedFeatures);

        ContextShapePlan[] parentParts = plan.Shapes.Where(shape => shape.SourceFeatureId.StartsWith("parent-dem", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { T36, T38 }, parentParts.Select(shape => shape.TileId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        foreach (ContextShapePlan part in parentParts)
        {
            foreach (ContextShapeTriangle triangle in part.Triangles)
            {
                foreach (ContextShapePoint3D point in new[] { triangle.A, triangle.B, triangle.C })
                {
                    double xm = point.XFeet * FeetToMeters;
                    double ym = point.YFeet * FeetToMeters;
                    AssertInsideTile(part.TileId, xm, ym);
                    Assert.Equal(plane(xm), point.ZFeet * FeetToMeters, 6);
                }
            }
        }

        ContextShapePlan part36 = parentParts.Single(shape => shape.TileId == T36);
        Assert.Equal((border3637 - c36.Easting) * (c38.Northing - c36.Northing + 80d), TriangleAreaSquareMeters(part36), 0.5d);
        Assert.Equal(T37, Assert.Single(plan.Shapes, shape => shape.SourceFeatureId == "child-dem-37").TileId);

        ContextShapePlan building = Assert.Single(plan.Shapes, shape => shape.FeatureType == PlateauFeatureType.Building);
        Assert.Equal(T36, building.TileId);
        Assert.Equal(40d * 20d, TriangleAreaSquareMeters(building), 3);
    }

    [Theory]
    [InlineData(PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData(PlateauGeometryImportMode.DetailedDirectShape)]
    public void Geographic_parent_source_and_rotated_project_frame_clip_to_the_child(PlateauGeometryImportMode mode)
    {
        MeshBounds b36 = Mesh.GetBounds(new MeshCode { Value = T36 });
        double midLat = (b36.SouthLatitude + b36.NorthLatitude) / 2d;
        double east = b36.EastLongitude;
        PlateauContextFeature road = Area(PlateauFeatureType.Road, "geo-road", Parent, midLat - 0.0002, east - 0.0004, midLat + 0.0002, east + 0.0004, 0d);
        PlateauCityModel parent = new PlateauCityModel
        {
            SourcePath = Parent + "_tran_6697_op.gml",
            FileTileId = Parent,
            EpsgCode = 6697,
            Features = new[] { road }
        };

        const double angle = Math.PI / 6d;
        ProjectedCoordinate anchor = Center(T36);
        PlateauImportReferenceContext rotated = IdentityContext();
        rotated.AnchorProjectedCoordinate = anchor;
        rotated.SharedEastToLocalX = Math.Cos(angle);
        rotated.SharedNorthToLocalX = -Math.Sin(angle);
        rotated.SharedEastToLocalY = Math.Sin(angle);
        rotated.SharedNorthToLocalY = Math.Cos(angle);

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parent } },
            rotated,
            new[] { PlateauFeatureType.Road },
            new[] { T36 },
            mode);

        ContextShapePlan shape = Assert.Single(plan.Shapes);
        Assert.Equal(T36, shape.TileId);
        Assert.Empty(plan.SkippedFeatures);

        IEnumerable<(double X, double Y)> localPoints = mode == PlateauGeometryImportMode.DetailedDirectShape
            ? shape.Triangles.SelectMany(t => new[] { (t.A.XFeet, t.A.YFeet), (t.B.XFeet, t.B.YFeet), (t.C.XFeet, t.C.YFeet) })
            : shape.FootprintPointsFeet.Select(p => (p.XFeet, p.YFeet));
        foreach ((double x, double y) in localPoints)
        {
            double dE = (Math.Cos(angle) * x) + (Math.Sin(angle) * y);
            double dN = (-Math.Sin(angle) * x) + (Math.Cos(angle) * y);
            AssertInsideTile(T36, anchor.Easting + (dE * FeetToMeters), anchor.Northing + (dN * FeetToMeters));
        }

        ProjectedCoordinate sw = Project(midLat - 0.0002, east - 0.0004);
        ProjectedCoordinate border = Project(midLat - 0.0002, east);
        ProjectedCoordinate nw = Project(midLat + 0.0002, east - 0.0004);
        double expected = Math.Abs(border.Easting - sw.Easting) * Math.Abs(nw.Northing - sw.Northing);
        double actual = mode == PlateauGeometryImportMode.DetailedDirectShape ? TriangleAreaSquareMeters(shape) : FootprintAreaSquareMeters(shape);
        Assert.Equal(expected, actual, expected * 0.01);
    }

    [Fact]
    public void Unbuildable_clip_region_or_geometry_protects_the_child_partitions_instead_of_the_parent()
    {
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c38 = Center(T38);
        PlateauContextFeature degenerate = new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.Road,
            Id = "two-points",
            TileId = Parent,
            ExteriorRing = new[] { new PlateauCoordinate3D(c36.Easting, c36.Northing, 0), new PlateauCoordinate3D(c36.Easting + 5, c36.Northing, 0) }
        };
        PlateauCityModel parent = Model(Parent, new[]
        {
            Area(PlateauFeatureType.Road, "road-36", Parent, c36.Easting - 10, c36.Northing - 10, c36.Easting + 10, c36.Northing + 10, 0d),
            Area(PlateauFeatureType.Road, "road-38", Parent, c38.Easting - 10, c38.Northing - 10, c38.Easting + 10, c38.Northing + 10, 0d),
            degenerate
        });

        ContextImportPlan plan = new ContextGeometryBuilder(new FailingInsideTileTransformer(T38)).BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parent } },
            IdentityContext(),
            new[] { PlateauFeatureType.Road },
            new[] { T36, T38 });

        Assert.Equal(T36, Assert.Single(plan.Shapes).TileId);
        Assert.DoesNotContain(plan.SkippedFeatures, skipped => skipped.TileId == Parent);
        Assert.Contains((T38, PlateauFeatureType.Road), plan.SkippedFeatures);
        Assert.Contains((T36, PlateauFeatureType.Road), plan.SkippedFeatures);
    }

    [Theory]
    [InlineData(PlateauGeometryImportMode.LightweightExtrusion)]
    [InlineData(PlateauGeometryImportMode.DetailedDirectShape)]
    public void Failed_parent_geometry_protects_only_the_children_it_touches(PlateauGeometryImportMode mode)
    {
        ProjectedCoordinate c36 = Center(T36);
        PlateauCoordinate3D[] collinear =
        {
            new PlateauCoordinate3D(c36.Easting, c36.Northing, 0),
            new PlateauCoordinate3D(c36.Easting + 5, c36.Northing, 0),
            new PlateauCoordinate3D(c36.Easting + 10, c36.Northing, 0)
        };
        PlateauContextFeature broken = mode == PlateauGeometryImportMode.DetailedDirectShape
            ? Area(PlateauFeatureType.Road, "half-broken", Parent, c36.Easting - 10, c36.Northing - 10, c36.Easting + 10, c36.Northing + 10, 0d)
            : new PlateauContextFeature { FeatureType = PlateauFeatureType.Road, Id = "broken", TileId = Parent, ExteriorRing = collinear.Take(2).ToArray() };
        if (mode == PlateauGeometryImportMode.DetailedDirectShape)
        {
            broken.GeometrySurfaces = broken.GeometrySurfaces
                .Concat(new[] { new PlateauGeometrySurface { SurfaceId = "flat", Lod = 1, ExteriorRing = collinear } })
                .ToArray();
        }

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { Model(Parent, new[] { broken }) } },
            IdentityContext(),
            new[] { PlateauFeatureType.Road },
            new[] { T36, T38 },
            mode);

        Assert.Equal(new[] { (T36, PlateauFeatureType.Road) }, plan.SkippedFeatures.ToArray());
        Assert.All(plan.Shapes, shape => Assert.Equal(T36, shape.TileId));
    }

    [Fact]
    public void Unresolvable_owner_protects_every_uncovered_child_of_the_building_type()
    {
        ProjectedCoordinate c38 = Center(T38);
        PlateauCityModel parent = Model(Parent, new PlateauContextFeature[]
        {
            Building("in-38", Parent, c38.Easting - 10, c38.Northing - 10, c38.Easting + 10, c38.Northing + 10)
        });

        ContextImportPlan plan = new ContextGeometryBuilder(new FailingInsideTileTransformer(T38)).BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parent } },
            IdentityContext(),
            new[] { PlateauFeatureType.Building },
            new[] { T36, T38 });

        Assert.Empty(plan.Shapes);
        Assert.Equal(
            new[] { T36, T38 },
            plan.SkippedFeatures.Select(skipped => skipped.TileId).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Controls_selected_parent_child_files_adjacent_meshes_and_untouched_ids_keep_their_scope()
    {
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c46 = Center(T46);
        PlateauContextFeature spanning = Area(PlateauFeatureType.Road, "span-36-46", Parent, c36.Easting - 10, c36.Northing, c36.Easting + 10, c46.Northing, 0d);
        PlateauCityModel parent = Model(Parent, new PlateauContextFeature[]
        {
            spanning,
            Building("parent-bldg", Parent, c36.Easting - 5, c36.Northing - 5, c36.Easting + 5, c36.Northing + 5)
        });
        PlateauCityModel otherParent = Model("533946", new[]
        {
            Area(PlateauFeatureType.Road, "other-parent", "533946", c36.Easting - 10, c36.Northing - 10, c36.Easting + 10, c36.Northing + 10, 0d)
        });
        PlateauCityModel child36 = Model(T36, new PlateauContextFeature[]
        {
            Area(PlateauFeatureType.Road, "child-36-road", T36, c36.Easting - 10, c36.Northing - 10, c36.Easting + 2000, c36.Northing + 10, 0d)
        });
        ContextGeometryBuilder builder = new ContextGeometryBuilder();
        PlateauFeatureType[] types = { PlateauFeatureType.Road, PlateauFeatureType.Building };

        // A normal full parent tile keeps its own ID and whole geometry.
        ContextImportPlan full = builder.BuildPlan(new PlateauFolderScanResult { CityModels = new[] { parent, otherParent } }, IdentityContext(), types, new[] { Parent });
        Assert.All(full.Shapes, shape => Assert.Equal(Parent, shape.TileId));
        Assert.Equal(new[] { "parent-bldg", "span-36-46" }, full.Shapes.Select(s => s.SourceFeatureId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Equal(4, full.Shapes.Single(s => s.SourceFeatureId == "span-36-46").FootprintPointsFeet.Count);

        // Adjacent meshes: the parent road splits into the two selected children; another parent stays untouched.
        ContextImportPlan adjacent = builder.BuildPlan(new PlateauFolderScanResult { CityModels = new[] { parent, otherParent } }, IdentityContext(), types, new[] { T36, T46 });
        Assert.DoesNotContain(adjacent.Shapes, shape => shape.SourceFeatureId == "other-parent");
        Assert.Equal(
            new[] { T36, T46 },
            adjacent.Shapes.Where(s => s.SourceFeatureId.StartsWith("span-36-46", StringComparison.Ordinal)).Select(s => s.TileId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Equal(T36, adjacent.Shapes.Single(s => s.SourceFeatureId == "parent-bldg").TileId);
        Assert.Empty(adjacent.SkippedFeatures);

        // A selected child file keeps its ID and is not clipped like a parent fallback.
        ContextImportPlan child = builder.BuildPlan(new PlateauFolderScanResult { CityModels = new[] { child36 } }, IdentityContext(), types, new[] { T36 });
        ContextShapePlan childRoad = Assert.Single(child.Shapes);
        Assert.Equal(T36, childRoad.TileId);
        Assert.Equal(4, childRoad.FootprintPointsFeet.Count);
    }

    [Fact]
    public void Relief_sampler_uses_central_child_dem_and_clips_parent_dem_to_the_outer_children()
    {
        (PlateauCityModel parentDem, PlateauCityModel child37Dem, Func<double, double> plane) = BuildDemFixture();
        List<string> warnings = new List<string>();

        DemSampler? sampler = new ContextGeometryBuilder().BuildReliefSampler(
            new PlateauFolderScanResult { CityModels = new[] { parentDem, child37Dem } },
            IdentityContext(),
            new[] { T36, T37, T38 },
            warnings);

        Assert.NotNull(sampler);
        AssertReliefOwnership(sampler!, plane);
    }

    [Fact]
    public void Mass_on_relief_bases_buildings_on_central_child_dem_and_clipped_parent_dem()
    {
        (PlateauCityModel parentDem, PlateauCityModel child37Dem, Func<double, double> plane) = BuildDemFixture();
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c37 = Center(T37);
        double nearBorder = EastBorder(T36).Easting - 15;
        PlateauCityModel bldg36 = Model(T36, new PlateauContextFeature[]
        {
            Building("b36", T36, c36.Easting - 5, c36.Northing - 5, c36.Easting + 5, c36.Northing + 5),
            Building("b36-border", T36, nearBorder - 5, c36.Northing - 5, nearBorder + 5, c36.Northing + 5)
        });
        PlateauCityModel bldg37 = Model(T37, new PlateauContextFeature[]
        {
            Building("b37", T37, c37.Easting - 5, c37.Northing - 5, c37.Easting + 5, c37.Northing + 5)
        });

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parentDem, child37Dem, bldg36, bldg37 } },
            IdentityContext(),
            new[] { PlateauFeatureType.Building, PlateauFeatureType.Relief },
            new[] { T36, T37, T38 },
            PlateauGeometryImportMode.LightweightMassOnRelief);

        Assert.Equal(25d, BaseMeters(plan, "b37"), 3);
        Assert.Equal(plane(c36.Easting), BaseMeters(plan, "b36"), 3);
        Assert.Equal(plane(nearBorder), BaseMeters(plan, "b36-border"), 3);
    }

    private static (PlateauCityModel ParentDem, PlateauCityModel Child37Dem, Func<double, double> Plane) BuildDemFixture()
    {
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c37 = Center(T37);
        ProjectedCoordinate c38 = Center(T38);
        double west = c36.Easting - 300;
        double east = c38.Easting + 300;
        Func<double, double> plane = x => 10d + (0.001d * (x - west));

        // Two triangles span all three children, so the parent DEM straddles both borders.
        PlateauCityModel parentDem = Model(Parent, new[]
        {
            Relief("parent-dem", Parent, west, c36.Northing - 200, east, c38.Northing + 200, plane)
        });
        PlateauCityModel child37Dem = Model(T37, new[]
        {
            Relief("child-dem-37", T37, c37.Easting - 50, c37.Northing - 50, c37.Easting + 50, c37.Northing + 50, _ => 25d)
        });
        return (parentDem, child37Dem, plane);
    }

    private static void AssertReliefOwnership(DemSampler sampler, Func<double, double> plane)
    {
        ProjectedCoordinate c36 = Center(T36);
        ProjectedCoordinate c37 = Center(T37);
        ProjectedCoordinate c38 = Center(T38);
        double border3637 = EastBorder(T36).Easting;
        double border3738 = EastBorder(T37).Easting;

        Assert.True(sampler.TrySampleElevation(c37.Easting, c37.Northing, out double z37));
        Assert.Equal(25d, z37, 6);

        // No parent triangle reaches into the central child, even away from its own DEM.
        Assert.False(sampler.TrySampleElevation(c37.Easting + 200, c37.Northing, out _));
        Assert.False(sampler.TrySampleElevation(border3637 + 5, c37.Northing, out _));
        Assert.False(sampler.TrySampleElevation(border3738 - 5, c37.Northing, out _));

        foreach (double x in new[] { c36.Easting, border3637 - 5, border3738 + 5, c38.Easting })
        {
            Assert.True(sampler.TrySampleElevation(x, c36.Northing, out double z), $"no relief at x={x}");
            Assert.Equal(plane(x), z, 6);
        }
    }

    private static double BaseMeters(ContextImportPlan plan, string id)
        => plan.Shapes.Single(shape => shape.SourceFeatureId == id).BaseElevationFeet * FeetToMeters;

    private static (string Id, string TileId) Single(ContextImportPlan plan)
    {
        ContextShapePlan shape = Assert.Single(plan.Shapes);
        return (shape.SourceFeatureId, shape.TileId);
    }

    private static void AssertFootprintInsideTile(ContextShapePlan shape, string tileId)
    {
        foreach ((double xFeet, double yFeet) in shape.FootprintPointsFeet)
        {
            AssertInsideTile(tileId, xFeet * FeetToMeters, yFeet * FeetToMeters);
        }
    }

    private static void AssertInsideTile(string tileId, double eastingMeters, double northingMeters)
    {
        const double toleranceDegrees = 1e-7;
        MeshBounds bounds = Mesh.GetBounds(new MeshCode { Value = tileId });
        GeographicCoordinate point = Transformer.Unproject(new ProjectedCoordinate(eastingMeters, northingMeters), ProjectCrs);
        Assert.True(
            point.Latitude >= bounds.SouthLatitude - toleranceDegrees && point.Latitude <= bounds.NorthLatitude + toleranceDegrees
            && point.Longitude >= bounds.WestLongitude - toleranceDegrees && point.Longitude <= bounds.EastLongitude + toleranceDegrees,
            $"({eastingMeters:F3}, {northingMeters:F3}) is outside tile {tileId}");
    }

    private static double FootprintAreaSquareMeters(ContextShapePlan shape)
    {
        (double XFeet, double YFeet)[] points = shape.FootprintPointsFeet.ToArray();
        double twice = 0d;
        for (int index = 0; index < points.Length; index++)
        {
            (double x1, double y1) = points[index];
            (double x2, double y2) = points[(index + 1) % points.Length];
            twice += (x1 * y2) - (x2 * y1);
        }

        double holes = shape.InteriorFootprintRingsFeet.Sum(ring =>
        {
            (double XFeet, double YFeet)[] hole = ring.ToArray();
            double h = 0d;
            for (int index = 0; index < hole.Length; index++)
            {
                h += (hole[index].XFeet * hole[(index + 1) % hole.Length].YFeet) - (hole[(index + 1) % hole.Length].XFeet * hole[index].YFeet);
            }

            return Math.Abs(h / 2d);
        });
        return (Math.Abs(twice / 2d) - holes) * FeetToMeters * FeetToMeters;
    }

    private static double TriangleAreaSquareMeters(ContextShapePlan shape)
    {
        return shape.Triangles.Sum(t => Math.Abs(
            ((t.B.XFeet - t.A.XFeet) * (t.C.YFeet - t.A.YFeet)) - ((t.C.XFeet - t.A.XFeet) * (t.B.YFeet - t.A.YFeet))) / 2d)
            * FeetToMeters * FeetToMeters;
    }

    private static ProjectedCoordinate Project(double latitude, double longitude)
        => Transformer.Project(new GeographicCoordinate(latitude, longitude), ProjectCrs);

    private static ProjectedCoordinate Center(string tileId)
    {
        MeshBounds bounds = Mesh.GetBounds(new MeshCode { Value = tileId });
        return Project((bounds.SouthLatitude + bounds.NorthLatitude) / 2d, (bounds.WestLongitude + bounds.EastLongitude) / 2d);
    }

    private static ProjectedCoordinate EastBorder(string tileId)
    {
        MeshBounds bounds = Mesh.GetBounds(new MeshCode { Value = tileId });
        return Project((bounds.SouthLatitude + bounds.NorthLatitude) / 2d, bounds.EastLongitude);
    }

    private static PlateauImportReferenceContext IdentityContext() => new PlateauImportReferenceContext
    {
        ProjectCrs = ProjectCrs,
        AnchorProjectedCoordinate = new ProjectedCoordinate(0d, 0d)
    };

    private static PlateauCityModel Model(string tileId, IReadOnlyCollection<PlateauContextFeature> features) => new PlateauCityModel
    {
        SourcePath = tileId + "_synthetic_6677.gml",
        FileTileId = tileId,
        EpsgCode = 6677,
        Features = features
    };

    private static PlateauCoordinate3D[] Rect(double minX, double minY, double maxX, double maxY, Func<double, double> z) => new[]
    {
        new PlateauCoordinate3D(minX, minY, z(minX)),
        new PlateauCoordinate3D(maxX, minY, z(maxX)),
        new PlateauCoordinate3D(maxX, maxY, z(maxX)),
        new PlateauCoordinate3D(minX, maxY, z(minX)),
        new PlateauCoordinate3D(minX, minY, z(minX))
    };

    private static PlateauContextFeature Area(PlateauFeatureType type, string id, string tileId, double minX, double minY, double maxX, double maxY, double z)
    {
        PlateauCoordinate3D[] ring = Rect(minX, minY, maxX, maxY, _ => z);
        return new PlateauContextFeature
        {
            FeatureType = type,
            Id = id,
            Name = id,
            TileId = tileId,
            ExteriorRing = ring,
            GeometrySurfaces = new[] { new PlateauGeometrySurface { SurfaceId = id + "-s", Lod = 1, ExteriorRing = ring } }
        };
    }

    private static PlateauContextFeature Relief(string id, string tileId, double minX, double minY, double maxX, double maxY, Func<double, double> z)
    {
        PlateauCoordinate3D sw = new PlateauCoordinate3D(minX, minY, z(minX));
        PlateauCoordinate3D se = new PlateauCoordinate3D(maxX, minY, z(maxX));
        PlateauCoordinate3D ne = new PlateauCoordinate3D(maxX, maxY, z(maxX));
        PlateauCoordinate3D nw = new PlateauCoordinate3D(minX, maxY, z(minX));
        return new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.Relief,
            Id = id,
            Name = id,
            TileId = tileId,
            ExteriorRing = new[] { sw, se, ne, nw, sw },
            GeometrySurfaces = new[]
            {
                new PlateauGeometrySurface { SurfaceId = id + "-t1", Lod = 1, ExteriorRing = new[] { sw, se, ne, sw } },
                new PlateauGeometrySurface { SurfaceId = id + "-t2", Lod = 1, ExteriorRing = new[] { sw, ne, nw, sw } }
            }
        };
    }

    private static PlateauBuildingFeature Building(string id, string tileId, double minX, double minY, double maxX, double maxY) => new PlateauBuildingFeature
    {
        Id = id,
        Name = id,
        TileId = tileId,
        ExteriorRing = Rect(minX, minY, maxX, maxY, _ => 0d),
        BaseElevationMeters = 0d,
        TopElevationMeters = 12d
    };

    private static PlateauBuildingFeature DetailedBuilding(string id, string tileId, double minX, double minY, double maxX, double maxY)
    {
        PlateauBuildingFeature building = Building(id, tileId, minX, minY, maxX, maxY);
        building.GeometrySurfaces = new[]
        {
            new PlateauGeometrySurface { SurfaceId = id + "-roof", Lod = 2, ExteriorRing = Rect(minX, minY, maxX, maxY, _ => 12d) }
        };
        return building;
    }

    private static PlateauContextFeature Bridge(string id, string tileId, double minX, double minY, double maxX, double maxY)
    {
        double mid = (minX + maxX) / 2d;
        return new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.Bridge,
            Id = id,
            Name = id,
            TileId = tileId,
            ExteriorRing = Rect(minX, minY, maxX, maxY, _ => 5d),
            GeometrySurfaces = new[]
            {
                new PlateauGeometrySurface { SurfaceId = id + "-w", Lod = 2, ExteriorRing = Rect(minX, minY, mid, maxY, _ => 5d) },
                new PlateauGeometrySurface { SurfaceId = id + "-e", Lod = 2, ExteriorRing = Rect(mid, minY, maxX, maxY, _ => 6d) }
            }
        };
    }

    /// <summary>Fails every conversion that touches the given tile, like a CRS grid gap would.</summary>
    private sealed class FailingInsideTileTransformer : ICoordinateTransformer
    {
        private readonly MeshBounds bounds;

        public FailingInsideTileTransformer(string tileId)
        {
            bounds = Mesh.GetBounds(new MeshCode { Value = tileId });
        }

        public ProjectedCoordinate Project(GeographicCoordinate coordinate, CrsReference targetCrs)
        {
            ThrowIfInside(coordinate);
            return Transformer.Project(coordinate, targetCrs);
        }

        public GeographicCoordinate Unproject(ProjectedCoordinate coordinate, CrsReference sourceCrs)
        {
            GeographicCoordinate geographic = Transformer.Unproject(coordinate, sourceCrs);
            ThrowIfInside(geographic);
            return geographic;
        }

        private void ThrowIfInside(GeographicCoordinate coordinate)
        {
            if (coordinate.Latitude >= bounds.SouthLatitude && coordinate.Latitude <= bounds.NorthLatitude
                && coordinate.Longitude >= bounds.WestLongitude && coordinate.Longitude <= bounds.EastLongitude)
            {
                throw new InvalidOperationException("Synthetic transform failure.");
            }
        }
    }
}
