using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.Core.Plateau.Schema;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauP0CoverageAndGeometryTests
{
    private const double MetersToFeet = 1.0 / 0.3048d;

    [Theory]
    [InlineData("dem")]
    [InlineData("custom")]
    public void Terrain_is_only_loaded_for_ground_even_when_the_folder_name_is_unfamiliar(string folder)
    {
        string root = CreateTempDirectory("ContextAndGround");
        try
        {
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"),
                "bldg", "building", 0, 0, 10, 10, 0, 12);
            WriteDemGmlInTile(Path.Combine(root, "udx", folder, "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d);
            var selected = new[] { "53394536" };
            var context = PlateauImportTilesHandler.ScanLocalContextFolder(root, null, selected);
            Assert.Equal("53394536_bldg_6697_op.gml", Path.GetFileName(Assert.Single(context.SupportedFilePaths)));
            var terrain = PlateauGroundImportHandler.ScanLocalGroundFolder(root, selected);
            Assert.Equal("533945_dem_6697_op.gml", Path.GetFileName(Assert.Single(terrain.SupportedFilePaths)));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ScanFolder_includes_six_digit_parent_meshes_for_selected_child_per_theme_without_unrelated_children()
    {
        string root = CreateTempDirectory("P0ScanParentCoverage");
        try
        {
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"), "bldg", "bldg-36", 0, 0, 10, 10, 0, 12);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "bldg", "53394537_bldg_6697_op.gml"), "bldg", "bldg-37", 20, 0, 30, 10, 0, 12);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), "tran", "road-parent", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "luse", "533945_luse_6697_op.gml"), "luse", "luse-parent", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "dem", "dem-parent", 0, 0, 10, 10, 5, 5);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "533946_tran_6697_op.gml"), "tran", "road-other-parent", 0, 0, 10, 10, 0, 0);

            PlateauFolderScanResult result = new PlateauFolderScanService(new CityGmlParser())
                .ScanFolder(root, selectedTileIds: new[] { "53394536" });

            string[] scannedFileNames = result.SupportedFilePaths
                .Select(Path.GetFileName)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray()!;

            Assert.Equal(
                new[]
                {
                    "53394536_bldg_6697_op.gml",
                    "533945_dem_6697_op.gml",
                    "533945_luse_6697_op.gml",
                    "533945_tran_6697_op.gml"
                },
                scannedFileNames);
            Assert.DoesNotContain(scannedFileNames, name => name.StartsWith("53394537_", StringComparison.Ordinal));
            Assert.DoesNotContain(scannedFileNames, name => name.StartsWith("533946_", StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ScanFolder_does_not_duplicate_six_digit_parent_when_same_theme_has_selected_child_or_multiple_children_selected()
    {
        string root = CreateTempDirectory("P0ScanNoDuplication");
        try
        {
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), "tran", "road-parent", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml"), "tran", "road-36", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "53394537_tran_6697_op.gml"), "tran", "road-37", 20, 0, 30, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "luse", "533945_luse_6697_op.gml"), "luse", "luse-parent", 0, 0, 10, 10, 0, 0);

            PlateauFolderScanService service = new PlateauFolderScanService(new CityGmlParser());

            // Single child: tran already has 53394536, so 533945_tran must NOT be added; luse falls back to 533945_luse.
            PlateauFolderScanResult singleChild = service.ScanFolder(root, selectedTileIds: new[] { "53394536" });
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml", "533945_luse_6697_op.gml" },
                singleChild.SupportedFilePaths.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());

            // Two children sharing 533945_luse: parent appears exactly once.
            PlateauFolderScanResult twoChildren = service.ScanFolder(root, selectedTileIds: new[] { "53394536", "53394537" });
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml", "53394537_tran_6697_op.gml", "533945_luse_6697_op.gml" },
                twoChildren.SupportedFilePaths.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ScanFolder_flat_folder_supports_per_theme_parent_fallback_without_unrelated_children()
    {
        string root = CreateTempDirectory("P0FlatScan");
        try
        {
            WriteSimpleFeatureGml(Path.Combine(root, "53394536_bldg_sample.gml"), "bldg", "bldg-36", 0, 0, 10, 10, 0, 12);
            WriteSimpleFeatureGml(Path.Combine(root, "53394537_bldg_sample.gml"), "bldg", "bldg-37", 20, 0, 30, 10, 0, 12);
            WriteSimpleFeatureGml(Path.Combine(root, "533945_tran_sample.gml"), "tran", "road-parent", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "533945_dem_sample.gml"), "dem", "dem-parent", 0, 0, 10, 10, 5, 5);

            PlateauFolderScanResult result = new PlateauFolderScanService(new CityGmlParser())
                .ScanFolder(root, selectedTileIds: new[] { "53394536" });

            Assert.Equal(
                new[] { "53394536_bldg_sample.gml", "533945_dem_sample.gml", "533945_tran_sample.gml" },
                result.SupportedFilePaths.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void BuildPlan_clips_parent_mesh_roads_to_uncovered_selected_children_without_duplication_or_spillover()
    {
        ProjectedCoordinate center36 = GetTileCenterProjected("53394536");
        ProjectedCoordinate center37 = GetTileCenterProjected("53394537");
        ProjectedCoordinate center38 = GetTileCenterProjected("53394538");

        PlateauCityModel parentTran = new PlateauCityModel
        {
            SourcePath = "533945_tran_6697_op.gml",
            FileTileId = "533945",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                CreateRoad("parent-road-in-36", "533945", center36.Easting - 20, center36.Northing - 20, center36.Easting + 20, center36.Northing + 20),
                CreateRoad("parent-road-in-37", "533945", center37.Easting - 20, center37.Northing - 20, center37.Easting + 20, center37.Northing + 20),
                CreateRoad("parent-road-in-38", "533945", center38.Easting - 20, center38.Northing - 20, center38.Easting + 20, center38.Northing + 20)
            }
        };

        PlateauCityModel child36Tran = new PlateauCityModel
        {
            SourcePath = "53394536_tran_6697_op.gml",
            FileTileId = "53394536",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                CreateRoad("child-road-in-36", "53394536", center36.Easting - 20, center36.Northing - 20, center36.Easting + 20, center36.Northing + 20)
            }
        };

        ContextGeometryBuilder builder = new ContextGeometryBuilder();

        // Parent only, selecting 53394536: keeps road in 36, drops roads in 37 and 38.
        ContextImportPlan parentOnlyPlan = builder.BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parentTran } },
            BuildIdentityReferenceContext(),
            new[] { PlateauFeatureType.Road },
            new[] { "53394536" });

        ContextShapePlan onlyRoad = Assert.Single(parentOnlyPlan.Shapes);
        Assert.Equal("parent-road-in-36", onlyRoad.SourceFeatureId);

        // Parent + child 36, selecting 36 and 38: child covers 36 (no duplicate from parent), parent covers only 38 (drops 37).
        ContextImportPlan mixedPlan = builder.BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { parentTran, child36Tran } },
            BuildIdentityReferenceContext(),
            new[] { PlateauFeatureType.Road },
            new[] { "53394536", "53394538" });

        Assert.Equal(
            new[] { "child-road-in-36", "parent-road-in-38" },
            mixedPlan.Shapes.Select(s => s.SourceFeatureId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void GroundScan_scans_dem_only_including_six_digit_parent_and_skips_other_themes()
    {
        string root = CreateTempDirectory("P0DemOnlyScan");
        try
        {
            // Malformed non-DEM files prove they are never even parsed by ground scan.
            Directory.CreateDirectory(Path.Combine(root, "udx", "bldg"));
            Directory.CreateDirectory(Path.Combine(root, "udx", "tran"));
            File.WriteAllText(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"), "<not-valid-xml");
            File.WriteAllText(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), "<not-valid-xml");
            WriteDemGmlInTile(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d);
            WriteDemGmlInTile(Path.Combine(root, "udx", "dem", "533946_dem_6697_op.gml"), "53394600", elevationMeters: 25d);

            PlateauFolderScanResult result = PlateauGroundImportHandler.ScanLocalGroundFolder(root, new[] { "53394536" });

            Assert.Empty(result.WarningMessages);
            Assert.Equal(
                new[] { "533945_dem_6697_op.gml" },
                result.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            List<string> warnings = new List<string>();
            DemSampler? sampler = new ContextGeometryBuilder()
                .BuildReliefSampler(result, BuildIdentityReferenceContext(), new[] { "53394536" }, warnings);

            Assert.NotNull(sampler);
            Assert.False(sampler!.IsEmpty);
            Assert.Empty(sampler.Gaps);
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");
            Assert.True(sampler.TrySampleElevation(center36.Easting, center36.Northing, out double elevation));
            Assert.Equal(15d, elevation, 3);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("53394600")] // No file for the selected tile.
    [InlineData("53394537")] // The same parent covers the tile but has no triangles there.
    public void GroundScan_marks_selected_tiles_without_terrain_as_incomplete(string missing)
    {
        string root = CreateTempDirectory("P0MissingDem");
        try
        {
            WriteDemGmlInTile(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d);
            string[] tiles = { "53394536", missing };
            PlateauFolderScanResult result = PlateauGroundImportHandler.ScanLocalGroundFolder(root, tiles);
            DemSampler? sampler = new ContextGeometryBuilder()
                .BuildReliefSampler(result, BuildIdentityReferenceContext(), tiles, new List<string>());

            Assert.NotNull(sampler);
            Assert.False(sampler!.IsEmpty);
            Assert.Contains(missing, Assert.Single(sampler.Gaps));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void GroundScan_reports_a_selected_dem_file_it_cannot_parse_as_a_gap_and_keeps_it_through_the_cache()
    {
        string root = CreateTempDirectory("P0UnreadableDem");
        try
        {
            WriteDemGmlInTile(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d);
            File.WriteAllText(Path.Combine(root, "udx", "dem", "533946_dem_6697_op.gml"), "<not-valid-xml");
            string[] tiles = { "53394536", "53394600" };

            PlateauFolderScanResult first = PlateauGroundImportHandler.ScanLocalGroundFolder(root, tiles);
            PlateauFolderScanResult cached = PlateauGroundImportHandler.ScanLocalGroundFolder(root, tiles);

            Assert.True(cached.IsFromCache);
            foreach (PlateauFolderScanResult result in new[] { first, cached, first.ForFeatureTypes(new[] { PlateauFeatureType.Relief }) })
            {
                Assert.Equal(new[] { "533946_dem_6697_op.gml" }, result.UnreadableFilePaths.Select(Path.GetFileName).ToArray());
                DemSampler? sampler = new ContextGeometryBuilder()
                    .BuildReliefSampler(result, BuildIdentityReferenceContext(), tiles, new List<string>());

                Assert.NotNull(sampler);
                Assert.False(sampler!.IsEmpty);
                string gap = Assert.Single(sampler.Gaps);
                Assert.Contains("533946_dem_6697_op.gml", gap);
                Assert.Contains("download", gap);
            }
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void GroundScan_reports_relief_without_usable_geometry_as_a_gap()
    {
        string root = CreateTempDirectory("P0RejectedRelief");
        try
        {
            WriteDemGmlInTile(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d, withBrokenTriangle: true);

            PlateauFolderScanResult result = PlateauGroundImportHandler.ScanLocalGroundFolder(root, new[] { "53394536" });
            DemSampler? sampler = new ContextGeometryBuilder()
                .BuildReliefSampler(result, BuildIdentityReferenceContext(), new[] { "53394536" }, new List<string>());

            Assert.Empty(result.UnreadableFilePaths);
            Assert.NotNull(sampler);
            Assert.False(sampler!.IsEmpty);
            string gap = Assert.Single(sampler.Gaps);
            Assert.Contains("533945_dem_6697_op.gml", gap);
            Assert.Contains("no usable geometry", gap);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void GroundScan_reports_a_dem_file_whose_only_relief_is_unusable_as_unreadable()
    {
        string root = CreateTempDirectory("P0OnlyRejectedRelief");
        try
        {
            WriteDemGmlInTile(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d, onlyBrokenTriangle: true);

            PlateauFolderScanResult result = PlateauGroundImportHandler.ScanLocalGroundFolder(root, new[] { "53394536" });

            Assert.Equal(new[] { "533945_dem_6697_op.gml" }, result.UnreadableFilePaths.Select(Path.GetFileName).ToArray());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void GroundScan_handles_lone_six_digit_dem_package_and_untagged_flat_dem_file()
    {
        string loneDemRoot = CreateTempDirectory("P0LoneDem");
        string flatUntaggedRoot = CreateTempDirectory("P0FlatUntaggedDem");
        try
        {
            // 1) DEM-only folder with lone 6-digit secondary mesh selected directly
            WriteDemGmlInTile(Path.Combine(loneDemRoot, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 22d);

            PlateauFolderScanResult loneResult = PlateauGroundImportHandler.ScanLocalGroundFolder(loneDemRoot, new[] { "533945" });
            Assert.Single(loneResult.SupportedFilePaths);
            List<string> loneWarnings = new List<string>();
            DemSampler? loneSampler = new ContextGeometryBuilder()
                .BuildReliefSampler(loneResult, BuildIdentityReferenceContext(), new[] { "533945" }, loneWarnings);
            Assert.NotNull(loneSampler);
            Assert.False(loneSampler!.IsEmpty);

            // 2) Flat folder with a tagged non-DEM file (skipped) and an untagged 6-digit DEM file (kept)
            File.WriteAllText(Path.Combine(flatUntaggedRoot, "53394536_bldg_sample.gml"), "<not-valid-xml");
            WriteDemGmlInTile(Path.Combine(flatUntaggedRoot, "533945.gml"), "53394536", elevationMeters: 18d);

            PlateauFolderScanResult flatResult = PlateauGroundImportHandler.ScanLocalGroundFolder(flatUntaggedRoot, new[] { "53394536" });
            Assert.Empty(flatResult.WarningMessages);
            Assert.Equal(new[] { "533945.gml" }, flatResult.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            List<string> flatWarnings = new List<string>();
            DemSampler? flatSampler = new ContextGeometryBuilder()
                .BuildReliefSampler(flatResult, BuildIdentityReferenceContext(), new[] { "53394536" }, flatWarnings);
            Assert.NotNull(flatSampler);
            Assert.False(flatSampler!.IsEmpty);
        }
        finally
        {
            DeleteTempDirectory(loneDemRoot);
            DeleteTempDirectory(flatUntaggedRoot);
        }
    }

    [Fact]
    public void BuildPlan_preserves_real_positive_short_building_heights_at_or_below_three_meters()
    {
        PlateauCityModel model = new PlateauCityModel
        {
            SourcePath = "53394536_bldg_sample.gml",
            FileTileId = "53394536",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                CreateBuilding("bldg-1_8m", "Kiosk 1.8m", "53394536", 0d, 0d, 10d, 10d, baseZ: 5.0d, topZ: 6.8d),
                CreateBuilding("bldg-2_5m", "Shed 2.5m", "53394536", 20d, 0d, 30d, 10d, baseZ: 42.0d, topZ: 44.5d),
                CreateBuilding("bldg-3_0m", "Garage 3.0m", "53394536", 40d, 0d, 50d, 10d, baseZ: 10.0d, topZ: 13.0d),
                CreateBuilding("bldg-noise", "Flat Noise", "53394536", 60d, 0d, 70d, 10d, baseZ: 10.0d, topZ: 10.0005d)
            }
        };

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            model,
            BuildIdentityReferenceContext(),
            PlateauGeometryImportMode.LightweightExtrusion);

        Assert.Equal(4, plan.Shapes.Count);
        Assert.Equal(1.8d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-1_8m").HeightFeet, 6);
        Assert.Equal(2.5d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-2_5m").HeightFeet, 6);
        Assert.Equal(3.0d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-3_0m").HeightFeet, 6);
        Assert.Equal(10.0d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-noise").HeightFeet, 6);
        Assert.Single(plan.WarningMessages, w => w.IndexOf("Flat Noise", StringComparison.Ordinal) >= 0);
        Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("Kiosk 1.8m", StringComparison.Ordinal) >= 0);
        Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("Shed 2.5m", StringComparison.Ordinal) >= 0);
        Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("Garage 3.0m", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void ParseFile_and_BuildPlan_preserve_short_measuredHeight_and_fallback_when_zero_or_missing()
    {
        string root = CreateTempDirectory("P0MeasuredHeight");
        try
        {
            string gmlPath = Path.Combine(root, "53394536_bldg_measured.gml");
            string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
                srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-measured-short"">
      <gml:name>Short Measured</gml:name>
      <bldg:measuredHeight uom=""m"">2.4</bldg:measuredHeight>
      <bldg:lod0FootPrint><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(0, 0, 10, 10, 5)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod0FootPrint>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-measured-zero"">
      <gml:name>Zero Measured</gml:name>
      <bldg:measuredHeight uom=""m"">0</bldg:measuredHeight>
      <bldg:lod0FootPrint><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(20, 0, 30, 10, 5)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod0FootPrint>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-unmeasured"">
      <gml:name>Unmeasured</gml:name>
      <bldg:lod0FootPrint><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(40, 0, 50, 10, 5)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod0FootPrint>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>";
            File.WriteAllText(gmlPath, xml);

            PlateauCityModel model = new CityGmlParser().ParseFile(gmlPath);
            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, BuildIdentityReferenceContext());

            Assert.Equal(2.4d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-measured-short").HeightFeet, 6);
            Assert.Equal(10.0d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-measured-zero").HeightFeet, 6);
            Assert.Equal(10.0d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-unmeasured").HeightFeet, 6);
            Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("Short Measured", StringComparison.Ordinal) >= 0);
            Assert.Contains(plan.WarningMessages, w => w.IndexOf("Zero Measured", StringComparison.Ordinal) >= 0);
            Assert.Contains(plan.WarningMessages, w => w.IndexOf("Unmeasured", StringComparison.Ordinal) >= 0);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ParseFile_and_BuildPlan_preserve_courtyard_interior_rings_for_single_polygon_and_unioned_wings()
    {
        string root = CreateTempDirectory("P0CourtyardEndToEnd");
        try
        {
            string gmlPath = Path.Combine(root, "53394536_bldg_courtyard.gml");
            string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
                srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-courtyard-single"">
      <gml:name>Single Courtyard</gml:name>
      <bldg:boundedBy>
        <bldg:GroundSurface>
          <bldg:lod2MultiSurface>
            <gml:MultiSurface>
              <gml:surfaceMember>
                <gml:Polygon>
                  <gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(0, 0, 20, 20, 0)}</gml:posList></gml:LinearRing></gml:exterior>
                  <gml:interior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(6, 6, 14, 14, 0)}</gml:posList></gml:LinearRing></gml:interior>
                </gml:Polygon>
              </gml:surfaceMember>
            </gml:MultiSurface>
          </bldg:lod2MultiSurface>
        </bldg:GroundSurface>
      </bldg:boundedBy>
      <bldg:boundedBy>
        <bldg:RoofSurface>
          <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(0, 0, 20, 20, 12)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
        </bldg:RoofSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-courtyard-wings"">
      <gml:name>Courtyard Wings</gml:name>
      <bldg:boundedBy>
        <bldg:GroundSurface>
          <bldg:lod2MultiSurface>
            <gml:MultiSurface>
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">30 0 0 50 0 0 50 6 0 30 6 0 30 0 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">30 14 0 50 14 0 50 20 0 30 20 0 30 14 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">30 6 0 36 6 0 36 14 0 30 14 0 30 6 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">44 6 0 50 6 0 50 14 0 44 14 0 44 6 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
            </gml:MultiSurface>
          </bldg:lod2MultiSurface>
        </bldg:GroundSurface>
      </bldg:boundedBy>
      <bldg:boundedBy>
        <bldg:RoofSurface>
          <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(30, 0, 50, 20, 12)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
        </bldg:RoofSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>";
            File.WriteAllText(gmlPath, xml);

            PlateauCityModel model = new CityGmlParser().ParseFile(gmlPath);
            Assert.Equal(2, model.Features.Count);
            Assert.All(model.Features, f => Assert.Single(f.InteriorRings));

            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
                model,
                BuildIdentityReferenceContext(),
                PlateauGeometryImportMode.LightweightExtrusion);

            Assert.Equal(2, plan.Shapes.Count);
            foreach (ContextShapePlan shape in plan.Shapes)
            {
                IReadOnlyCollection<(double XFeet, double YFeet)> hole = Assert.Single(shape.InteriorFootprintRingsFeet);
                List<string> warnings = new List<string>();
                Assert.True(PlateauExtrusionProfileBuilder.TryBuildProfile(
                    shape,
                    new PlateauFootprintSanitizer(),
                    0.00256d,
                    warnings,
                    shape.DisplayName,
                    out PlateauExtrusionProfile? profile));
                Assert.NotNull(profile);
                Assert.Empty(warnings);
                Assert.True(PlateauExtrusionProfileBuilder.ComputeSignedArea(profile!.OuterRingFeet) > 0d);
                IReadOnlyList<(double XFeet, double YFeet)> validatedHole = Assert.Single(profile.InteriorRingsFeet);
                Assert.True(PlateauExtrusionProfileBuilder.ComputeSignedArea(validatedHole) < 0d);

                double expectedHoleAreaSqFeet = (8d * MetersToFeet) * (8d * MetersToFeet);
                Assert.Equal(expectedHoleAreaSqFeet, Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(validatedHole)), 3);
                Assert.True(hole.Count >= 4);
            }
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void BuildPlan_transforms_geographic_courtyard_with_rotated_reference_frame_and_preserves_clipped_holes()
    {
        CoordinateTransformer transformer = new CoordinateTransformer(new CrsRegistry());
        CrsReference crs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
        ProjectedCoordinate center = GetTileCenterProjected("53394536");

        GeographicCoordinate ToGeo(double dx, double dy) =>
            transformer.Unproject(new ProjectedCoordinate(center.Easting + dx, center.Northing + dy), crs);

        PlateauCoordinate3D[] GeoRect(double minX, double minY, double maxX, double maxY, double z)
        {
            GeographicCoordinate p0 = ToGeo(minX, minY);
            GeographicCoordinate p1 = ToGeo(maxX, minY);
            GeographicCoordinate p2 = ToGeo(maxX, maxY);
            GeographicCoordinate p3 = ToGeo(minX, maxY);
            return new[]
            {
                new PlateauCoordinate3D(p0.Latitude, p0.Longitude, z),
                new PlateauCoordinate3D(p1.Latitude, p1.Longitude, z),
                new PlateauCoordinate3D(p2.Latitude, p2.Longitude, z),
                new PlateauCoordinate3D(p3.Latitude, p3.Longitude, z),
                new PlateauCoordinate3D(p0.Latitude, p0.Longitude, z)
            };
        }

        PlateauCityModel model = new PlateauCityModel
        {
            SourcePath = "533945_luse_6697_op.gml",
            FileTileId = "533945",
            EpsgCode = 6697,
            SrsName = "urn:ogc:def:crs:EPSG::6697",
            Features = new PlateauContextFeature[]
            {
                new PlateauContextFeature
                {
                    FeatureType = PlateauFeatureType.LandUse,
                    Id = "luse-courtyard-6697",
                    Name = "Geographic LandUse With Hole",
                    TileId = "533945",
                    ExteriorRing = GeoRect(-30, -30, 30, 30, 0),
                    InteriorRings = new IReadOnlyCollection<PlateauCoordinate3D>[]
                    {
                        GeoRect(-10, -10, 10, 10, 0)
                    }
                }
            }
        };

        PlateauImportReferenceContext rotatedRef = new PlateauImportReferenceContext
        {
            ProjectCrs = crs,
            AnchorProjectedCoordinate = center,
            AnchorElevationMeters = 0d,
            AnchorXFeet = 0d,
            AnchorYFeet = 0d,
            AnchorZFeet = 0d,
            SharedEastToLocalX = 0d,
            SharedEastToLocalY = 1d,
            SharedNorthToLocalX = -1d,
            SharedNorthToLocalY = 0d
        };

        ContextImportPlan plan = new ContextGeometryBuilder(transformer).BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { model } },
            rotatedRef,
            new[] { PlateauFeatureType.LandUse },
            new[] { "53394536" });

        ContextShapePlan shape = Assert.Single(plan.Shapes);
        Assert.Single(shape.InteriorFootprintRingsFeet);

        List<string> warnings = new List<string>();
        Assert.True(PlateauExtrusionProfileBuilder.TryBuildProfile(
            shape,
            new PlateauFootprintSanitizer(),
            0.00256d,
            warnings,
            shape.DisplayName,
            out PlateauExtrusionProfile? profile));
        Assert.Empty(warnings);
        Assert.Single(profile!.InteriorRingsFeet);
        Assert.True(PlateauExtrusionProfileBuilder.ComputeSignedArea(profile.OuterRingFeet) > 0d);
        Assert.True(PlateauExtrusionProfileBuilder.ComputeSignedArea(profile.InteriorRingsFeet[0]) < 0d);
    }

    [Fact]
    public void ExtrusionProfileBuilder_honors_multiple_valid_courtyards_and_filters_invalid_inner_loops()
    {
        // Outer 0..100 x 0..100 given CW intentionally; valid inner loops given CCW intentionally to verify re-orientation.
        ContextShapePlan shape = new ContextShapePlan
        {
            DisplayName = "Mixed Courtyards",
            SourceFeatureId = "mixed-courtyards",
            FootprintPointsFeet = new (double, double)[]
            {
                (0, 0), (0, 100), (100, 100), (100, 0), (0, 0)
            },
            InteriorFootprintRingsFeet = new IReadOnlyCollection<(double, double)>[]
            {
                // Valid courtyard #1 (CCW input -> must become CW)
                new (double, double)[] { (10, 10), (30, 10), (30, 30), (10, 30), (10, 10) },
                // Valid courtyard #2 (disjoint from #1)
                new (double, double)[] { (60, 60), (80, 60), (80, 80), (60, 80), (60, 60) },
                // Invalid #1: outside outer ring
                new (double, double)[] { (120, 120), (140, 120), (140, 140), (120, 140), (120, 120) },
                // Invalid #2: crosses outer boundary
                new (double, double)[] { (90, 10), (110, 10), (110, 20), (90, 20), (90, 10) },
                // Invalid #3: touches outer boundary at x = 0
                new (double, double)[] { (0, 40), (10, 40), (10, 50), (0, 50), (0, 40) },
                // Invalid #4: overlaps valid courtyard #1
                new (double, double)[] { (20, 20), (40, 20), (40, 40), (20, 40), (20, 20) },
                // Invalid #5: self-intersecting bowtie
                new (double, double)[] { (45, 10), (55, 20), (55, 10), (45, 20), (45, 10) },
                // Invalid #6: degenerate below short-curve tolerance
                new (double, double)[] { (45, 45), (45.001, 45), (45.001, 45.001), (45, 45) }
            }
        };

        List<string> warnings = new List<string>();
        bool ok = PlateauExtrusionProfileBuilder.TryBuildProfile(
            shape,
            new PlateauFootprintSanitizer(),
            0.01d,
            warnings,
            shape.DisplayName,
            out PlateauExtrusionProfile? profile);

        Assert.True(ok);
        Assert.NotNull(profile);
        Assert.True(PlateauExtrusionProfileBuilder.ComputeSignedArea(profile!.OuterRingFeet) > 0d);
        Assert.Equal(2, profile.InteriorRingsFeet.Count);
        Assert.All(profile.InteriorRingsFeet, hole => Assert.True(PlateauExtrusionProfileBuilder.ComputeSignedArea(hole) < 0d));
        Assert.Single(warnings);
        Assert.Contains("Skipped 6 invalid", warnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ScanFolder_selecting_six_digit_tile_keeps_exact_parent_without_child_duplication_and_keeps_children_when_no_parent()
    {
        string root = CreateTempDirectory("P0SixDigitSelection");
        try
        {
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), "tran", "road-parent", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml"), "tran", "road-36", 0, 0, 10, 10, 0, 0);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"), "bldg", "bldg-36", 0, 0, 10, 10, 0, 10);
            WriteSimpleFeatureGml(Path.Combine(root, "udx", "bldg", "53394537_bldg_6697_op.gml"), "bldg", "bldg-37", 20, 0, 30, 10, 0, 10);

            PlateauFolderScanResult result = new PlateauFolderScanService(new CityGmlParser())
                .ScanFolder(root, selectedTileIds: new[] { "533945" });

            Assert.Equal(
                new[]
                {
                    "53394536_bldg_6697_op.gml",
                    "53394537_bldg_6697_op.gml",
                    "533945_tran_6697_op.gml"
                },
                result.SupportedFilePaths.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void BuildReliefSampler_prefers_finer_child_dem_without_duplicating_parent_and_falls_back_for_uncovered_child()
    {
        ProjectedCoordinate center36 = GetTileCenterProjected("53394536");
        ProjectedCoordinate center38 = GetTileCenterProjected("53394538");

        PlateauCityModel parentDem = new PlateauCityModel
        {
            SourcePath = "533945_dem_6697_op.gml",
            FileTileId = "533945",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                CreateReliefFeature("dem-parent-36", "533945", center36, elevationMeters: 10d),
                CreateReliefFeature("dem-parent-38", "533945", center38, elevationMeters: 10d)
            }
        };

        PlateauCityModel child36Dem = new PlateauCityModel
        {
            SourcePath = "53394536_dem_6697_op.gml",
            FileTileId = "53394536",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                CreateReliefFeature("dem-child-36", "53394536", center36, elevationMeters: 25d)
            }
        };

        List<string> warnings = new List<string>();
        DemSampler? sampler = new ContextGeometryBuilder().BuildReliefSampler(
            new PlateauFolderScanResult { CityModels = new[] { parentDem, child36Dem } },
            BuildIdentityReferenceContext(),
            new[] { "53394536", "53394538" },
            warnings);

        Assert.NotNull(sampler);
        Assert.True(sampler!.TrySampleElevation(center36.Easting, center36.Northing, out double z36));
        Assert.True(sampler.TrySampleElevation(center38.Easting, center38.Northing, out double z38));
        Assert.Equal(25d, z36, 3);
        Assert.Equal(10d, z38, 3);
    }

    [Fact]
    public void BuildPlan_mass_on_relief_preserves_short_building_height_and_courtyard_interior_ring()
    {
        ProjectedCoordinate center = GetTileCenterProjected("53394536");
        double ox = center.Easting;
        double oy = center.Northing;

        PlateauCityModel model = new PlateauCityModel
        {
            SourcePath = "53394536_mixed.gml",
            FileTileId = "53394536",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                new PlateauBuildingFeature
                {
                    Id = "short-courtyard-bldg",
                    Name = "Short Courtyard Pavilion",
                    TileId = "53394536",
                    BaseElevationMeters = 0d,
                    TopElevationMeters = 2.4d,
                    ExteriorRing = new[]
                    {
                        new PlateauCoordinate3D(ox - 10, oy - 10, 0),
                        new PlateauCoordinate3D(ox + 10, oy - 10, 0),
                        new PlateauCoordinate3D(ox + 10, oy + 10, 0),
                        new PlateauCoordinate3D(ox - 10, oy + 10, 0),
                        new PlateauCoordinate3D(ox - 10, oy - 10, 0)
                    },
                    InteriorRings = new IReadOnlyCollection<PlateauCoordinate3D>[]
                    {
                        new[]
                        {
                            new PlateauCoordinate3D(ox - 4, oy - 4, 0),
                            new PlateauCoordinate3D(ox + 4, oy - 4, 0),
                            new PlateauCoordinate3D(ox + 4, oy + 4, 0),
                            new PlateauCoordinate3D(ox - 4, oy + 4, 0),
                            new PlateauCoordinate3D(ox - 4, oy - 4, 0)
                        }
                    }
                },
                CreateReliefFeature("relief-1", "53394536", center, elevationMeters: 5d)
            }
        };

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
            model,
            BuildIdentityReferenceContext(),
            PlateauGeometryImportMode.LightweightMassOnRelief);

        ContextShapePlan building = Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.Building);
        Assert.Equal(5.0d * MetersToFeet, building.BaseElevationFeet, 4);
        Assert.Equal(2.4d * MetersToFeet, building.HeightFeet, 4);
        Assert.Single(building.InteriorFootprintRingsFeet);
        Assert.DoesNotContain(plan.WarningMessages, w => w.IndexOf("default 10.0 m height", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public void BuildPlan_clipping_courtyard_straddling_tile_border_opens_hole_cleanly()
    {
        JapanMeshCalculator calc = new JapanMeshCalculator();
        MeshBounds bounds = calc.GetBounds(new MeshCode { Value = "53394536" });
        double midLat = (bounds.SouthLatitude + bounds.NorthLatitude) / 2d;
        CoordinateTransformer transformer = new CoordinateTransformer(new CrsRegistry());
        CrsReference crs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
        ProjectedCoordinate eastBorder = transformer.Project(new GeographicCoordinate(midLat, bounds.EastLongitude), crs);

        // Outer box and courtyard both straddle the eastern border of 53394536 -> clipped shape becomes a C-shape with 0 holes.
        PlateauCityModel model = new PlateauCityModel
        {
            SourcePath = "533945_luse_6697_op.gml",
            FileTileId = "533945",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                new PlateauContextFeature
                {
                    FeatureType = PlateauFeatureType.LandUse,
                    Id = "luse-straddle-hole",
                    Name = "Straddling Courtyard",
                    TileId = "533945",
                    ExteriorRing = new[]
                    {
                        new PlateauCoordinate3D(eastBorder.Easting - 50, eastBorder.Northing - 50, 0),
                        new PlateauCoordinate3D(eastBorder.Easting + 50, eastBorder.Northing - 50, 0),
                        new PlateauCoordinate3D(eastBorder.Easting + 50, eastBorder.Northing + 50, 0),
                        new PlateauCoordinate3D(eastBorder.Easting - 50, eastBorder.Northing + 50, 0),
                        new PlateauCoordinate3D(eastBorder.Easting - 50, eastBorder.Northing - 50, 0)
                    },
                    InteriorRings = new IReadOnlyCollection<PlateauCoordinate3D>[]
                    {
                        new[]
                        {
                            new PlateauCoordinate3D(eastBorder.Easting - 20, eastBorder.Northing - 20, 0),
                            new PlateauCoordinate3D(eastBorder.Easting + 20, eastBorder.Northing - 20, 0),
                            new PlateauCoordinate3D(eastBorder.Easting + 20, eastBorder.Northing + 20, 0),
                            new PlateauCoordinate3D(eastBorder.Easting - 20, eastBorder.Northing + 20, 0),
                            new PlateauCoordinate3D(eastBorder.Easting - 20, eastBorder.Northing - 20, 0)
                        }
                    }
                }
            }
        };

        ContextImportPlan plan = new ContextGeometryBuilder(transformer).BuildPlan(
            new PlateauFolderScanResult { CityModels = new[] { model } },
            BuildIdentityReferenceContext(),
            new[] { PlateauFeatureType.LandUse },
            new[] { "53394536" });

        ContextShapePlan shape = Assert.Single(plan.Shapes);
        Assert.Empty(shape.InteriorFootprintRingsFeet);
        Assert.True(shape.FootprintPointsFeet.Count >= 6);
    }

    private static PlateauContextFeature CreateReliefFeature(
        string id,
        string tileId,
        ProjectedCoordinate center,
        double elevationMeters)
    {
        double minX = center.Easting - 50d;
        double maxX = center.Easting + 50d;
        double minY = center.Northing - 50d;
        double maxY = center.Northing + 50d;
        return new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.Relief,
            Id = id,
            Name = id,
            TileId = tileId,
            ExteriorRing = new[]
            {
                new PlateauCoordinate3D(minX, minY, elevationMeters),
                new PlateauCoordinate3D(maxX, minY, elevationMeters),
                new PlateauCoordinate3D(maxX, maxY, elevationMeters),
                new PlateauCoordinate3D(minX, maxY, elevationMeters),
                new PlateauCoordinate3D(minX, minY, elevationMeters)
            },
            GeometrySurfaces = new[]
            {
                new PlateauGeometrySurface
                {
                    SurfaceId = id + "-t1",
                    Lod = 1,
                    ExteriorRing = new[]
                    {
                        new PlateauCoordinate3D(minX, minY, elevationMeters),
                        new PlateauCoordinate3D(maxX, minY, elevationMeters),
                        new PlateauCoordinate3D(maxX, maxY, elevationMeters),
                        new PlateauCoordinate3D(minX, minY, elevationMeters)
                    }
                },
                new PlateauGeometrySurface
                {
                    SurfaceId = id + "-t2",
                    Lod = 1,
                    ExteriorRing = new[]
                    {
                        new PlateauCoordinate3D(minX, minY, elevationMeters),
                        new PlateauCoordinate3D(maxX, maxY, elevationMeters),
                        new PlateauCoordinate3D(minX, maxY, elevationMeters),
                        new PlateauCoordinate3D(minX, minY, elevationMeters)
                    }
                }
            }
        };
    }

    private static ProjectedCoordinate GetTileCenterProjected(string tileId)
    {
        JapanMeshCalculator calc = new JapanMeshCalculator();
        MeshBounds bounds = calc.GetBounds(new MeshCode { Value = tileId });
        double centerLat = (bounds.SouthLatitude + bounds.NorthLatitude) / 2d;
        double centerLon = (bounds.WestLongitude + bounds.EastLongitude) / 2d;
        CoordinateTransformer transformer = new CoordinateTransformer(new CrsRegistry());
        CrsReference crs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
        return transformer.Project(new GeographicCoordinate(centerLat, centerLon), crs);
    }

    private static PlateauBuildingFeature CreateBuilding(
        string id,
        string name,
        string tileId,
        double minX,
        double minY,
        double maxX,
        double maxY,
        double baseZ,
        double topZ)
    {
        PlateauCoordinate3D[] ring =
        {
            new PlateauCoordinate3D(minX, minY, baseZ),
            new PlateauCoordinate3D(maxX, minY, baseZ),
            new PlateauCoordinate3D(maxX, maxY, baseZ),
            new PlateauCoordinate3D(minX, maxY, baseZ),
            new PlateauCoordinate3D(minX, minY, baseZ)
        };
        return new PlateauBuildingFeature
        {
            Id = id,
            Name = name,
            TileId = tileId,
            ExteriorRing = ring,
            BaseElevationMeters = baseZ,
            TopElevationMeters = topZ
        };
    }

    private static PlateauContextFeature CreateRoad(
        string id,
        string tileId,
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        return new PlateauContextFeature
        {
            FeatureType = PlateauFeatureType.Road,
            Id = id,
            Name = id,
            TileId = tileId,
            ExteriorRing = new[]
            {
                new PlateauCoordinate3D(minX, minY, 0d),
                new PlateauCoordinate3D(maxX, minY, 0d),
                new PlateauCoordinate3D(maxX, maxY, 0d),
                new PlateauCoordinate3D(minX, maxY, 0d),
                new PlateauCoordinate3D(minX, minY, 0d)
            }
        };
    }

    internal static PlateauImportReferenceContext BuildIdentityReferenceContext()
    {
        return new PlateauImportReferenceContext
        {
            ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" },
            AnchorProjectedCoordinate = new ProjectedCoordinate(0d, 0d),
            AnchorElevationMeters = 0d,
            AnchorXFeet = 0d,
            AnchorYFeet = 0d,
            AnchorZFeet = 0d
        };
    }

    internal static void WriteSimpleFeatureGml(
        string path,
        string theme,
        string featureId,
        double minX,
        double minY,
        double maxX,
        double maxY,
        double baseZ,
        double topZ)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string body = theme switch
        {
            "bldg" => $@"<bldg:Building gml:id=""{featureId}"">
      <gml:name>{featureId}</gml:name>
      <bldg:boundedBy><bldg:GroundSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(minX, minY, maxX, maxY, baseZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:GroundSurface></bldg:boundedBy>
      <bldg:boundedBy><bldg:RoofSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(minX, minY, maxX, maxY, topZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:RoofSurface></bldg:boundedBy>
    </bldg:Building>",
            "tran" => $@"<tran:Road gml:id=""{featureId}"">
      <gml:name>{featureId}</gml:name>
      <tran:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(minX, minY, maxX, maxY, baseZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></tran:lod1MultiSurface>
    </tran:Road>",
            "luse" => $@"<luse:LandUse gml:id=""{featureId}"">
      <gml:name>{featureId}</gml:name>
      <luse:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{RectPosList(minX, minY, maxX, maxY, baseZ)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></luse:lod1MultiSurface>
    </luse:LandUse>",
            "dem" => $@"<dem:ReliefFeature gml:id=""{featureId}"">
      <gml:name>{featureId}</gml:name>
      <dem:reliefComponent><dem:TINRelief gml:id=""{featureId}-tin""><dem:lod>1</dem:lod><dem:tin><gml:TriangulatedSurface><gml:trianglePatches><gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{minX} {minY} {baseZ} {maxX} {minY} {baseZ} {minX} {maxY} {baseZ} {minX} {minY} {baseZ}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle></gml:trianglePatches></gml:TriangulatedSurface></dem:tin></dem:TINRelief></dem:reliefComponent>
    </dem:ReliefFeature>",
            _ => throw new ArgumentOutOfRangeException(nameof(theme))
        };

        string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
                xmlns:tran=""{PlateauConstants.TransportationNamespace.NamespaceName}""
                xmlns:luse=""{PlateauConstants.LandUseNamespace.NamespaceName}""
                xmlns:dem=""{PlateauConstants.ReliefNamespace.NamespaceName}""
                srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    {body}
  </core:cityObjectMember>
</core:CityModel>";
        File.WriteAllText(path, xml);
    }

    internal static void WriteDemGmlInTile(string path, string tileId, double elevationMeters, bool withBrokenTriangle = false, bool onlyBrokenTriangle = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ProjectedCoordinate c = GetTileCenterProjected(tileId);
        double minX = c.Easting - 50d;
        double maxX = c.Easting + 50d;
        double minY = c.Northing - 50d;
        double maxY = c.Northing + 50d;
        string goodTriangles = string.Format(
            CultureInfo.InvariantCulture,
            @"                <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{0} {1} {4} {2} {1} {4} {2} {3} {4} {0} {1} {4}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
                <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{0} {1} {4} {2} {3} {4} {0} {3} {4} {0} {1} {4}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>",
            minX,
            minY,
            maxX,
            maxY,
            elevationMeters);
        // Two positions cannot close a triangle, so the parser rejects this patch.
        string brokenTriangle = string.Format(
            CultureInfo.InvariantCulture,
            @"                <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{0} {1} {2} {0} {1} {2}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>",
            minX,
            minY,
            elevationMeters);
        string patches = onlyBrokenTriangle ? brokenTriangle : withBrokenTriangle ? goodTriangles + "\n" + brokenTriangle : goodTriangles;

        string xml = string.Format(
            CultureInfo.InvariantCulture,
            @"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{0}""
                xmlns:gml=""{1}""
                xmlns:dem=""{2}""
                srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <dem:ReliefFeature gml:id=""dem-{3}"">
      <gml:name>DEM {3}</gml:name>
      <dem:reliefComponent>
        <dem:TINRelief gml:id=""tin-{3}"">
          <dem:lod>1</dem:lod>
          <dem:tin>
            <gml:TriangulatedSurface>
              <gml:trianglePatches>
{9}
              </gml:trianglePatches>
            </gml:TriangulatedSurface>
          </dem:tin>
        </dem:TINRelief>
      </dem:reliefComponent>
    </dem:ReliefFeature>
  </core:cityObjectMember>
</core:CityModel>",
            PlateauConstants.CoreNamespace.NamespaceName,
            PlateauConstants.GmlNamespace.NamespaceName,
            PlateauConstants.ReliefNamespace.NamespaceName,
            tileId,
            minX,
            minY,
            maxX,
            maxY,
            elevationMeters,
            patches);
        File.WriteAllText(path, xml);
    }

    private static string RectPosList(double minX, double minY, double maxX, double maxY, double z)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} {1} {4} {2} {1} {4} {2} {3} {4} {0} {3} {4} {0} {1} {4}",
            minX,
            minY,
            maxX,
            maxY,
            z);
    }

    internal static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), "RevitGeoSuite_" + prefix + "_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
