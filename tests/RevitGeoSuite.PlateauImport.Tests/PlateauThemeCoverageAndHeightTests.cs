using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Mesh;
using RevitGeoSuite.Core.Plateau.Schema;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

public sealed class PlateauThemeCoverageAndHeightTests
{
    private const double MetersToFeet = 1.0 / 0.3048d;

    [Fact]
    public void ScanFolder_and_BuildPlan_single_child_selection_recovers_parent_sidewalk_when_child_tran_has_only_road()
    {
        string root = CreateTempDirectory("ThemeCoverageSingleChildTran");
        try
        {
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");
            ProjectedCoordinate center38 = GetTileCenterProjected("53394538");

            // Child 36 tran has only a road (no sidewalk).
            WriteTranGml(
                Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml"),
                includeRoad: true,
                includeSidewalk: false,
                ("child-road-36", center36));

            // Parent 533945 tran has Road + Sidewalk covering both 36 and 38.
            WriteTranGml(
                Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"),
                includeRoad: true,
                includeSidewalk: true,
                ("parent-36", center36),
                ("parent-38", center38));

            // Unrelated sibling 37 is malformed to prove it is never scanned/parsed.
            Directory.CreateDirectory(Path.Combine(root, "udx", "tran"));
            File.WriteAllText(Path.Combine(root, "udx", "tran", "53394537_tran_6697_op.gml"), "<not-valid-xml");

            PlateauFolderScanService scanner = new PlateauFolderScanService(new CityGmlParser());

            // Single child 36 selection must still recover sidewalk from 533945_tran.
            PlateauFolderScanResult singleScan = scanner.ScanFolder(root, selectedTileIds: new[] { "53394536" });
            Assert.Empty(singleScan.WarningMessages);
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml", "533945_tran_6697_op.gml" },
                singleScan.SupportedFilePaths.Select(Path.GetFileName).ToArray());
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml", "533945_tran_6697_op.gml" },
                singleScan.CityModels.Select(m => Path.GetFileName(m.SourcePath)).ToArray());

            ContextImportPlan singlePlan = new ContextGeometryBuilder().BuildPlan(
                singleScan,
                BuildIdentityReferenceContext(),
                selectedFeatureTypes: null,
                selectedTileIds: new[] { "53394536" });

            ContextShapePlan roadShape = Assert.Single(singlePlan.Shapes, s => s.FeatureType == PlateauFeatureType.Road);
            Assert.Equal("child-road-36-road", roadShape.SourceFeatureId);
            Assert.Equal("53394536", roadShape.TileId);

            ContextShapePlan sidewalkShape = Assert.Single(singlePlan.Shapes, s => s.FeatureType == PlateauFeatureType.Sidewalk);
            Assert.Equal("parent-36-road:sidewalk", sidewalkShape.SourceFeatureId);
            Assert.Equal("53394536", sidewalkShape.TileId);

            // Multi-child 36+38 selection must produce the exact same sidewalk in 36.
            PlateauFolderScanResult multiScan = scanner.ScanFolder(root, selectedTileIds: new[] { "53394536", "53394538" });
            Assert.Empty(multiScan.WarningMessages);
            ContextImportPlan multiPlan = new ContextGeometryBuilder().BuildPlan(
                multiScan,
                BuildIdentityReferenceContext(),
                selectedFeatureTypes: null,
                selectedTileIds: new[] { "53394536", "53394538" });

            Assert.Contains(multiPlan.Shapes, s => s.FeatureType == PlateauFeatureType.Road && s.SourceFeatureId == "child-road-36-road");
            Assert.DoesNotContain(multiPlan.Shapes, s => s.FeatureType == PlateauFeatureType.Road && s.SourceFeatureId == "parent-36-road");
            Assert.Contains(multiPlan.Shapes, s => s.FeatureType == PlateauFeatureType.Sidewalk && s.SourceFeatureId == "parent-36-road:sidewalk");
            Assert.Contains(multiPlan.Shapes, s => s.FeatureType == PlateauFeatureType.Sidewalk && s.SourceFeatureId == "parent-38-road:sidewalk");
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ScanFolder_skips_parent_tran_when_child_tran_already_covers_all_requested_tran_feature_kinds()
    {
        string rootBoth = CreateTempDirectory("ThemeCoverageChildBothTran");
        string rootRoadOnly = CreateTempDirectory("ThemeCoverageRoadOnlyFilter");
        try
        {
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");

            // Case 1: Child 36 has both a road and a sidewalk; parent is malformed to prove parent is never parsed.
            WriteTranGml(
                Path.Combine(rootBoth, "udx", "tran", "53394536_tran_6697_op.gml"),
                includeRoad: true,
                includeSidewalk: true,
                ("child-36", center36));
            File.WriteAllText(Path.Combine(rootBoth, "udx", "tran", "533945_tran_6697_op.gml"), "<not-valid-xml");

            PlateauFolderScanService scanner = new PlateauFolderScanService(new CityGmlParser());
            PlateauFolderScanResult bothResult = scanner.ScanFolder(rootBoth, selectedTileIds: new[] { "53394536" });
            Assert.Empty(bothResult.WarningMessages);
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml" },
                bothResult.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            // Case 2: Child 36 has Road only, user requests ONLY Road; parent is malformed -> never parsed.
            WriteTranGml(
                Path.Combine(rootRoadOnly, "udx", "tran", "53394536_tran_6697_op.gml"),
                includeRoad: true,
                includeSidewalk: false,
                ("child-36", center36));
            File.WriteAllText(Path.Combine(rootRoadOnly, "udx", "tran", "533945_tran_6697_op.gml"), "<not-valid-xml");

            PlateauFolderScanResult roadOnlyResult = scanner.ScanFolder(
                rootRoadOnly,
                selectedTileIds: new[] { "53394536" },
                selectedFeatureTypes: new[] { PlateauFeatureType.Road });
            Assert.Empty(roadOnlyResult.WarningMessages);
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml" },
                roadOnlyResult.SupportedFilePaths.Select(Path.GetFileName).ToArray());
        }
        finally
        {
            DeleteTempDirectory(rootBoth);
            DeleteTempDirectory(rootRoadOnly);
        }
    }

    [Fact]
    public void ScanFolder_handles_mixed_themes_and_untagged_files_with_child_precedence_and_deterministic_order()
    {
        string packageRoot = CreateTempDirectory("ThemeCoverageMixedPackage");
        string flatRoot = CreateTempDirectory("ThemeCoverageMixedFlat");
        try
        {
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");

            // Package with mixed themes:
            // - bldg has 53394536 (valid), 533945 (malformed -> proves not parsed), 53394537 (malformed -> sibling not parsed)
            // - tran has 53394536 (Road only) + 533945 (Road + Sidewalk) + 53394537 (malformed sibling)
            // - luse has 533945 (LandUse)
            // - dem has 533945 (Relief)
            WriteSimpleBuildingGml(Path.Combine(packageRoot, "udx", "bldg", "53394536_bldg_6697_op.gml"), "bldg-36", center36);
            File.WriteAllText(Path.Combine(packageRoot, "udx", "bldg", "533945_bldg_6697_op.gml"), "<not-valid-xml");
            File.WriteAllText(Path.Combine(packageRoot, "udx", "bldg", "53394537_bldg_6697_op.gml"), "<not-valid-xml");

            WriteTranGml(Path.Combine(packageRoot, "udx", "tran", "53394536_tran_6697_op.gml"), includeRoad: true, includeSidewalk: false, ("child-36", center36));
            WriteTranGml(Path.Combine(packageRoot, "udx", "tran", "533945_tran_6697_op.gml"), includeRoad: true, includeSidewalk: true, ("parent-36", center36));
            File.WriteAllText(Path.Combine(packageRoot, "udx", "tran", "53394537_tran_6697_op.gml"), "<not-valid-xml");

            WriteSimpleLandUseGml(Path.Combine(packageRoot, "udx", "luse", "533945_luse_6697_op.gml"), "luse-parent", center36);
            WriteSimpleDemGml(Path.Combine(packageRoot, "udx", "dem", "533945_dem_6697_op.gml"), "dem-parent", center36, 12d);

            PlateauFolderScanService scanner = new PlateauFolderScanService(new CityGmlParser());
            PlateauFolderScanResult pkgResult = scanner.ScanFolder(packageRoot, selectedTileIds: new[] { "53394536" });

            Assert.Empty(pkgResult.WarningMessages);
            string[] expectedFileNames =
            {
                "53394536_bldg_6697_op.gml",
                "533945_dem_6697_op.gml",
                "533945_luse_6697_op.gml",
                "53394536_tran_6697_op.gml",
                "533945_tran_6697_op.gml"
            };
            Assert.Equal(expectedFileNames, pkgResult.SupportedFilePaths.Select(Path.GetFileName).ToArray());
            Assert.Equal(expectedFileNames, pkgResult.CityModels.Select(m => Path.GetFileName(m.SourcePath)).ToArray());

            // Flat folder with untagged mixed files:
            // - 53394536.gml has Road only
            // - 533945.gml has Road + Sidewalk
            // - 53394537.gml is malformed sibling
            WriteTranGml(Path.Combine(flatRoot, "53394536.gml"), includeRoad: true, includeSidewalk: false, ("flat-child-36", center36));
            WriteTranGml(Path.Combine(flatRoot, "533945.gml"), includeRoad: true, includeSidewalk: true, ("flat-parent-36", center36));
            File.WriteAllText(Path.Combine(flatRoot, "53394537.gml"), "<not-valid-xml");

            PlateauFolderScanResult flatResult = scanner.ScanFolder(flatRoot, selectedTileIds: new[] { "53394536" });
            Assert.Empty(flatResult.WarningMessages);
            Assert.Equal(
                new[] { "533945.gml", "53394536.gml" },
                flatResult.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            // Now replace 533945.gml so it only has Road (already covered by 53394536.gml) -> parent dropped.
            WriteTranGml(Path.Combine(flatRoot, "533945.gml"), includeRoad: true, includeSidewalk: false, ("flat-parent-road-only", center36));
            File.SetLastWriteTimeUtc(Path.Combine(flatRoot, "533945.gml"), DateTime.UtcNow.AddMinutes(5));
            PlateauFolderScanResult flatDedupResult = scanner.ScanFolder(flatRoot, selectedTileIds: new[] { "53394536" });
            Assert.Empty(flatDedupResult.WarningMessages);
            Assert.Equal(
                new[] { "53394536.gml" },
                flatDedupResult.SupportedFilePaths.Select(Path.GetFileName).ToArray());
        }
        finally
        {
            DeleteTempDirectory(packageRoot);
            DeleteTempDirectory(flatRoot);
        }
    }

    [Fact]
    public void GroundScan_keeps_dem_only_behavior_and_skips_parent_dem_when_child_dem_covers_relief()
    {
        string root = CreateTempDirectory("ThemeCoverageDemChildPrecedence");
        try
        {
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");
            Directory.CreateDirectory(Path.Combine(root, "udx", "bldg"));
            Directory.CreateDirectory(Path.Combine(root, "udx", "tran"));
            Directory.CreateDirectory(Path.Combine(root, "udx", "dem"));

            File.WriteAllText(Path.Combine(root, "udx", "bldg", "53394536_bldg_6697_op.gml"), "<not-valid-xml");
            File.WriteAllText(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), "<not-valid-xml");
            WriteSimpleDemGml(Path.Combine(root, "udx", "dem", "53394536_dem_6697_op.gml"), "dem-36", center36, 20d);
            File.WriteAllText(Path.Combine(root, "udx", "dem", "533945_dem_6697_op.gml"), "<not-valid-xml");
            File.WriteAllText(Path.Combine(root, "udx", "dem", "53394537_dem_6697_op.gml"), "<not-valid-xml");

            PlateauFolderScanResult result = PlateauGroundImportHandler.ScanLocalGroundFolder(root, new[] { "53394536" });
            Assert.Empty(result.WarningMessages);
            Assert.Equal(
                new[] { "53394536_dem_6697_op.gml" },
                result.SupportedFilePaths.Select(Path.GetFileName).ToArray());
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ScanFolder_sidewalk_only_selection_recovers_parent_sidewalk_and_drops_parent_without_sidewalk()
    {
        string rootWithSidewalk = CreateTempDirectory("ThemeCoverageSidewalkOnlyFound");
        string rootRoadOnly = CreateTempDirectory("ThemeCoverageSidewalkOnlyMissing");
        try
        {
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");

            WriteTranGml(Path.Combine(rootWithSidewalk, "udx", "tran", "53394536_tran_6697_op.gml"), includeRoad: true, includeSidewalk: false, ("child-36", center36));
            WriteTranGml(Path.Combine(rootWithSidewalk, "udx", "tran", "533945_tran_6697_op.gml"), includeRoad: true, includeSidewalk: true, ("parent-36", center36));

            PlateauFolderScanService scanner = new PlateauFolderScanService(new CityGmlParser());
            PlateauFolderScanResult found = scanner.ScanFolder(
                rootWithSidewalk,
                selectedTileIds: new[] { "53394536" },
                selectedFeatureTypes: new[] { PlateauFeatureType.Sidewalk });

            Assert.Empty(found.WarningMessages);
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml", "533945_tran_6697_op.gml" },
                found.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            WriteTranGml(Path.Combine(rootRoadOnly, "udx", "tran", "53394536_tran_6697_op.gml"), includeRoad: true, includeSidewalk: false, ("child-36", center36));
            WriteTranGml(Path.Combine(rootRoadOnly, "udx", "tran", "533945_tran_6697_op.gml"), includeRoad: true, includeSidewalk: false, ("parent-36", center36));

            PlateauFolderScanResult missing = scanner.ScanFolder(
                rootRoadOnly,
                selectedTileIds: new[] { "53394536" },
                selectedFeatureTypes: new[] { PlateauFeatureType.Sidewalk });

            Assert.Empty(missing.WarningMessages);
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml" },
                missing.SupportedFilePaths.Select(Path.GetFileName).ToArray());
        }
        finally
        {
            DeleteTempDirectory(rootWithSidewalk);
            DeleteTempDirectory(rootRoadOnly);
        }
    }

    [Theory]
    [InlineData("m", "2.4", 2.4)]
    [InlineData("cm", "240", 2.4)]
    [InlineData("mm", "2400", 2.4)]
    [InlineData("ft", "8", 2.4384)]
    [InlineData("urn:ogc:def:uom:OGC::m", "2.4", 2.4)]
    [InlineData("urn:ogc:def:uom:OGC::cm", "240", 2.4)]
    [InlineData("m", null, null)]
    [InlineData("m", "NaN", null)]
    public void Sloping_ground_is_not_a_roof(string unit, string? value, double? expectedMeters)
    {
        string root = CreateTempDirectory("SlopedFootprint");
        try
        {
            string gmlPath = Path.Combine(root, "53394536_bldg_sloped.gml");
            string measurement = value == null ? string.Empty : $"<bldg:measuredHeight uom='{unit}'>{value}</bldg:measuredHeight>";
            File.WriteAllText(gmlPath, $@"<core:CityModel xmlns:core='{PlateauConstants.CoreNamespace.NamespaceName}'
                xmlns:gml='{PlateauConstants.GmlNamespace.NamespaceName}'
                xmlns:bldg='{PlateauConstants.BuildingNamespace.NamespaceName}'
                srsName='urn:ogc:def:crs:EPSG::6677'>
  <core:cityObjectMember>
    <bldg:Building gml:id='bldg-slope'>
      <gml:name>Sloped footprint</gml:name>
      {measurement}
      <bldg:lod0FootPrint>
        <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
          <gml:posList srsDimension='3'>0 0 5.0 10 0 5.1 10 10 5.2 0 10 5.1 0 0 5.0</gml:posList>
        </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
      </bldg:lod0FootPrint>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>");

            PlateauCityModel model = new CityGmlParser().ParseFile(gmlPath);
            PlateauBuildingFeature building = Assert.IsType<PlateauBuildingFeature>(Assert.Single(model.Features));
            Assert.Equal(5.0, building.BaseElevationMeters!.Value, 6);
            Assert.Null(building.TopElevationMeters);
            if (expectedMeters.HasValue) Assert.Equal(expectedMeters.Value, building.MeasuredHeightMeters!.Value, 6);
            else Assert.Null(building.MeasuredHeightMeters);

            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, BuildIdentityReferenceContext());
            ContextShapePlan shape = Assert.Single(plan.Shapes);
            Assert.Equal(5.0 * MetersToFeet, shape.BaseElevationFeet, 6);
            Assert.Equal((expectedMeters ?? 10.0) * MetersToFeet, shape.HeightFeet, 6);
            if (expectedMeters.HasValue) Assert.Empty(plan.WarningMessages);
            else Assert.Single(plan.WarningMessages, message => message.Contains("Sloped footprint"));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("lod1MultiSurface", "0 0 5 10 0 5 10 10 5 0 0 5", "0 0 17 10 0 17 10 10 17 0 0 17", 12.0)]
    [InlineData("lod2MultiSurface", "0 0 5 10 0 5 10 10 5 0 0 5", "0 0 17 10 0 17 10 10 17 0 0 17", 12.0)]
    // A single sloped surface split along its diagonal still needs the measured height.
    [InlineData("lod2MultiSurface", "0 0 5 10 0 7 10 10 7 0 0 5", "0 0 5 10 10 7 0 10 5 0 0 5", 8.0)]
    // The peak stays at 21 m regardless of which vertex closes the roof triangle.
    [InlineData("lod2MultiSurface", "0 0 5 10 0 5 10 10 5 0 0 5", "0 0 13 10 0 13 10 10 21 0 0 13", 16.0)]
    [InlineData("lod2MultiSurface", "0 0 5 10 0 5 10 10 5 0 0 5", "10 10 21 0 0 13 10 0 13 10 10 21", 16.0)]
    public void Unlabelled_multisurface_height_requires_vertical_separation_and_preserves_peaks(
        string property, string first, string second, double expected)
    {
        string root = CreateTempDirectory("MultiSurface");
        try
        {
            string Face(string points) => $@"<gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
                <gml:posList srsDimension='3'>{points}</gml:posList>
                </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>";
            string path = Path.Combine(root, "53394536_bldg_volume.gml");
            File.WriteAllText(path, $@"<core:CityModel xmlns:core='{PlateauConstants.CoreNamespace.NamespaceName}'
                xmlns:gml='{PlateauConstants.GmlNamespace.NamespaceName}'
                xmlns:bldg='{PlateauConstants.BuildingNamespace.NamespaceName}' srsName='urn:ogc:def:crs:EPSG::6677'>
                <core:cityObjectMember><bldg:Building gml:id='volume'>
                    <bldg:measuredHeight uom='m'>8</bldg:measuredHeight>
                    <bldg:{property}><gml:MultiSurface>{Face(first)}{Face(second)}</gml:MultiSurface></bldg:{property}>
                </bldg:Building></core:cityObjectMember></core:CityModel>");
            PlateauCityModel model = new CityGmlParser().ParseFile(path);
            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, BuildIdentityReferenceContext());
            Assert.Equal(expected * MetersToFeet, Assert.Single(plan.Shapes).HeightFeet, 6);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_frame_gables_prove_volume_even_without_stacked_vertices(bool rotated, bool splitEdge)
    {
        string root = CreateTempDirectory("Gables");
        try
        {
            string Face(string points)
            {
                if (rotated)
                {
                    var vertices = points.Split(' ');
                    for (int i = 0; i < vertices.Length; i += 3)
                    {
                        (vertices[i], vertices[i + 1]) = (vertices[i], vertices[i + 1]) switch
                        {
                            ("0", "0") => ("1000.3", "1000.2"),
                            ("2.5", "0") => ("1002.35", "1001.75"),
                            ("7.5", "10") => ("1000.25", "1013.05"),
                            ("10", "0") => ("1008.5", "1006.4"),
                            ("5", "0") => ("1004.4", "1003.3"),
                            ("0", "10") => ("994.1", "1008.4"),
                            ("10", "10") => ("1002.3", "1014.6"),
                            ("5", "10") => ("998.2", "1011.5"),
                            _ => throw new InvalidOperationException()
                        };
                    }
                    points = string.Join(" ", vertices);
                }
                return $@"<gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
                <gml:posList srsDimension='3'>{points}</gml:posList>
                </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>";
            }
            string path = Path.Combine(root, "53394536_bldg_gable.gml");
            File.WriteAllText(path, $@"<core:CityModel xmlns:core='{PlateauConstants.CoreNamespace.NamespaceName}'
                xmlns:gml='{PlateauConstants.GmlNamespace.NamespaceName}'
                xmlns:bldg='{PlateauConstants.BuildingNamespace.NamespaceName}' srsName='urn:ogc:def:crs:EPSG::6677'>
                <core:cityObjectMember><bldg:Building gml:id='gable'>
                  <bldg:lod2MultiSurface><gml:MultiSurface>
                    {Face("0 0 5 0 10 5 10 10 5 10 0 5 0 0 5")}
                    {Face(splitEdge ? "0 0 5 2.5 0 5 10 0 5 5 0 21 0 0 5" : "0 0 5 10 0 5 5 0 21 0 0 5")}
                    {Face(splitEdge ? "10 10 5 7.5 10 5 0 10 5 5 10 21 10 10 5" : "0 10 5 5 10 21 10 10 5 0 10 5")}
                    {Face("0 0 5 5 0 21 5 10 21 0 10 5 0 0 5")}
                    {Face("5 0 21 10 0 5 10 10 5 5 10 21 5 0 21")}
                  </gml:MultiSurface></bldg:lod2MultiSurface>
                </bldg:Building></core:cityObjectMember></core:CityModel>");
            var plan = new ContextGeometryBuilder().BuildPlan(new CityGmlParser().ParseFile(path), BuildIdentityReferenceContext());
            Assert.Equal(16 * MetersToFeet, Assert.Single(plan.Shapes).HeightFeet, 6);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void An_explicit_footprint_does_not_inherit_a_skylight_from_the_roof()
    {
        string root = CreateTempDirectory("RoofHole");
        try
        {
            string Surface(string lod, int z, bool skylight)
            {
                string hole = skylight ? $@"<gml:interior><gml:LinearRing>
                    <gml:posList srsDimension='3'>1 1 {z} 1 3 {z} 3 3 {z} 3 1 {z} 1 1 {z}</gml:posList>
                    </gml:LinearRing></gml:interior>" : "";
                return $@"<bldg:{lod}><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
                    <gml:posList srsDimension='3'>0 0 {z} 10 0 {z} 10 10 {z} 0 10 {z} 0 0 {z}</gml:posList>
                    </gml:LinearRing></gml:exterior>{hole}</gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:{lod}>";
            }
            string path = Path.Combine(root, "53394536_bldg_roof.gml");
            File.WriteAllText(path, $@"<core:CityModel xmlns:core='{PlateauConstants.CoreNamespace.NamespaceName}'
                xmlns:gml='{PlateauConstants.GmlNamespace.NamespaceName}'
                xmlns:bldg='{PlateauConstants.BuildingNamespace.NamespaceName}' srsName='urn:ogc:def:crs:EPSG::6677'>
                <core:cityObjectMember><bldg:Building gml:id='skylight'>
                    {Surface("lod0FootPrint", 5, false)}
                    <bldg:boundedBy><bldg:RoofSurface>{Surface("lod2MultiSurface", 17, true)}</bldg:RoofSurface></bldg:boundedBy>
                </bldg:Building></core:cityObjectMember></core:CityModel>");
            var plan = new ContextGeometryBuilder().BuildPlan(new CityGmlParser().ParseFile(path), BuildIdentityReferenceContext());
            Assert.Empty(Assert.Single(plan.Shapes).InteriorFootprintRingsFeet);
            Assert.Equal(12 * MetersToFeet, plan.Shapes.Single().HeightFeet, 6);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData(PlateauFeatureType.Building)]
    [InlineData(PlateauFeatureType.Sidewalk)]
    [InlineData(PlateauFeatureType.Road)]
    public void Rejected_parent_geometry_cannot_clear_a_child_with_one_valid_feature(PlateauFeatureType kind)
    {
        string root = CreateTempDirectory("PartialBuildings");
        try
        {
            var center = GetTileCenterProjected("53394536");
            if (kind is PlateauFeatureType.Sidewalk or PlateauFeatureType.Road)
            {
                string path = Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml");
                bool road = kind == PlateauFeatureType.Road;
                WriteTranGml(path, road, !road, ("valid", center), ("broken", center));
                var source = System.Xml.Linq.XDocument.Load(path);
                // A road with only a vertical face parses, then emits nothing.
                source.Descendants(PlateauConstants.GmlNamespace + "posList").Last().Value =
                    road ? "1 1 0 2 1 0 2 1 2 1 1 2 1 1 0" : "1 1 0 2 2 0";
                source.Save(path);
            }
            else
            {
                string file = Path.Combine(root, "udx", "bldg", "533945_bldg_6697_op.gml");
                WriteSimpleBuildingGml(file, "valid", center);
                const string broken = @"<core:cityObjectMember><bldg:Building gml:id='broken'><bldg:lod0FootPrint>
                <gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension='3'>1 1 0 2 2 0</gml:posList>
                    </gml:LinearRing></gml:exterior></gml:Polygon></bldg:lod0FootPrint></bldg:Building></core:cityObjectMember>";
                File.WriteAllText(file, File.ReadAllText(file).Replace("</core:CityModel>", broken + "</core:CityModel>"));
            }
            var tiles = new[] { "53394536" };
            var types = new[] { kind };
            var scan = new PlateauFolderScanService(new CityGmlParser()).ScanFolder(root, selectedTileIds: tiles, selectedFeatureTypes: types);
            var plan = new ContextGeometryBuilder().BuildPlan(scan, BuildIdentityReferenceContext(), selectedTileIds: tiles, selectedFeatureTypes: types);
            var shape = Assert.Single(plan.Shapes);
            Assert.Equal("53394536", shape.TileId);
            string partition = PlateauContextImporter.PartitionOf(shape);
            var ledger = PlateauContextImporter.PlanLedger(plan);
            ledger.Built(partition, string.Empty);
            Assert.False(ledger.IsPartitionComplete(partition));
            Assert.NotEmpty(plan.WarningMessages);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Selected_parent_with_only_roads_still_finds_child_sidewalks()
    {
        string root = CreateTempDirectory("ParentRoad");
        try
        {
            ProjectedCoordinate center = GetTileCenterProjected("53394536");
            WriteTranGml(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), true, false, ("parent", center));
            WriteTranGml(Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml"), false, true, ("child", center));
            var tiles = new[] { "533945" };
            var types = new[] { PlateauFeatureType.Sidewalk };
            var scan = new PlateauFolderScanService(new CityGmlParser()).ScanFolder(root, selectedTileIds: tiles, selectedFeatureTypes: types);
            var plan = new ContextGeometryBuilder().BuildPlan(scan, BuildIdentityReferenceContext(), selectedTileIds: tiles, selectedFeatureTypes: types);
            Assert.Equal(PlateauFeatureType.Sidewalk, Assert.Single(plan.Shapes).FeatureType);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void Roof_opening_does_not_cut_a_solid_ground_footprint()
    {
        PlateauCoordinate3D[] Ring(double a, double b, double z) => new[] {
            new PlateauCoordinate3D(a, a, z), new PlateauCoordinate3D(b, a, z),
            new PlateauCoordinate3D(b, b, z), new PlateauCoordinate3D(a, b, z), new PlateauCoordinate3D(a, a, z) };
        var building = new PlateauBuildingFeature {
            Id = "skylight", TileId = "53394536", ExteriorRing = Ring(0, 10, 5),
            BaseElevationMeters = 5, TopElevationMeters = 17,
            GeometrySurfaces = new[] {
                new PlateauGeometrySurface {
                    SemanticSurfaceType = "RoofSurface", ExteriorRing = Ring(0, 10, 17),
                    InteriorRings = new IReadOnlyCollection<PlateauCoordinate3D>[] { Ring(3, 5, 17) }
                }
            }
        };
        var model = new PlateauCityModel { EpsgCode = 6677, Features = new[] { building } };
        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, BuildIdentityReferenceContext());
        Assert.Empty(Assert.Single(plan.Shapes).InteriorFootprintRingsFeet);
    }

    [Fact]
    public void BuildPlan_ResolveElevationAndHeight_ignores_sloped_exterior_ring_z_range_when_top_elevation_is_absent()
    {
        PlateauCoordinate3D[] slopedRing =
        {
            new PlateauCoordinate3D(0d, 0d, 5.0d),
            new PlateauCoordinate3D(10d, 0d, 5.1d),
            new PlateauCoordinate3D(10d, 10d, 5.2d),
            new PlateauCoordinate3D(0d, 10d, 5.1d),
            new PlateauCoordinate3D(0d, 0d, 5.0d)
        };

        PlateauCityModel model = new PlateauCityModel
        {
            SourcePath = "53394536_bldg_direct.gml",
            FileTileId = "53394536",
            EpsgCode = 6677,
            Features = new PlateauContextFeature[]
            {
                new PlateauBuildingFeature
                {
                    Id = "direct-base-and-measured",
                    Name = "Direct Base And Measured",
                    TileId = "53394536",
                    ExteriorRing = slopedRing,
                    BaseElevationMeters = 5.0d,
                    TopElevationMeters = null,
                    MeasuredHeightMeters = 2.4d
                },
                new PlateauBuildingFeature
                {
                    Id = "direct-ring-base-and-measured",
                    Name = "Direct Ring Base And Measured",
                    TileId = "53394536",
                    ExteriorRing = slopedRing,
                    BaseElevationMeters = null,
                    TopElevationMeters = null,
                    MeasuredHeightMeters = 2.4d
                },
                new PlateauBuildingFeature
                {
                    Id = "direct-no-top-no-measured",
                    Name = "Direct Default Fallback",
                    TileId = "53394536",
                    ExteriorRing = slopedRing,
                    BaseElevationMeters = 5.0d,
                    TopElevationMeters = null,
                    MeasuredHeightMeters = null
                }
            }
        };

        ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, BuildIdentityReferenceContext());

        ContextShapePlan s1 = plan.Shapes.Single(s => s.SourceFeatureId == "direct-base-and-measured");
        Assert.Equal(5.0d * MetersToFeet, s1.BaseElevationFeet, 6);
        Assert.Equal(2.4d * MetersToFeet, s1.HeightFeet, 6);

        ContextShapePlan s2 = plan.Shapes.Single(s => s.SourceFeatureId == "direct-ring-base-and-measured");
        Assert.Equal(5.0d * MetersToFeet, s2.BaseElevationFeet, 6);
        Assert.Equal(2.4d * MetersToFeet, s2.HeightFeet, 6);

        ContextShapePlan s3 = plan.Shapes.Single(s => s.SourceFeatureId == "direct-no-top-no-measured");
        Assert.Equal(5.0d * MetersToFeet, s3.BaseElevationFeet, 6);
        Assert.Equal(10.0d * MetersToFeet, s3.HeightFeet, 6);
        Assert.Single(plan.WarningMessages, w => w.IndexOf("Direct Default Fallback", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void ParseFile_and_BuildPlan_distinguishes_real_low_roof_and_lod1Solid_from_sloped_ground_or_roofEdge_only()
    {
        string root = CreateTempDirectory("SlopedVsRealRoof");
        try
        {
            string gmlPath = Path.Combine(root, "53394536_bldg_mixed_heights.gml");
            string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
                srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-low-roof-on-slope"">
      <gml:name>Low Roof On Slope</gml:name>
      <bldg:measuredHeight uom=""m"">9.0</bldg:measuredHeight>
      <bldg:boundedBy>
        <bldg:GroundSurface>
          <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension=""3"">0 0 5.0 10 0 5.1 10 10 5.2 0 10 5.1 0 0 5.0</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
        </bldg:GroundSurface>
      </bldg:boundedBy>
      <bldg:boundedBy>
        <bldg:RoofSurface>
          <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension=""3"">0 0 6.8 10 0 6.8 10 10 6.8 0 10 6.8 0 0 6.8</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
        </bldg:RoofSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-low-lod1-solid"">
      <gml:name>Low Lod1 Solid</gml:name>
      <bldg:lod0FootPrint><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
        <gml:posList srsDimension=""3"">20 0 0 30 0 0 30 10 0 20 10 0 20 0 0</gml:posList>
      </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod0FootPrint>
      <bldg:lod1Solid>
        <gml:Solid>
          <gml:exterior>
            <gml:CompositeSurface>
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">20 0 5.0 30 0 5.0 30 10 5.0 20 10 5.0 20 0 5.0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">20 0 5.8 30 0 5.8 30 10 5.8 20 10 5.8 20 0 5.8</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
            </gml:CompositeSurface>
          </gml:exterior>
        </gml:Solid>
      </bldg:lod1Solid>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-sloped-ground-only"">
      <gml:name>Sloped Ground Only</gml:name>
      <bldg:measuredHeight uom=""m"">2.4</bldg:measuredHeight>
      <bldg:boundedBy>
        <bldg:GroundSurface>
          <bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension=""3"">40 0 5.0 50 0 5.1 50 10 5.2 40 10 5.1 40 0 5.0</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface>
        </bldg:GroundSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-sloped-roofedge-only"">
      <gml:name>Sloped RoofEdge Only</gml:name>
      <bldg:measuredHeight uom=""m"">2.4</bldg:measuredHeight>
      <bldg:lod0RoofEdge>
        <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
          <gml:posList srsDimension=""3"">60 0 15.0 70 0 15.1 70 10 15.2 60 10 15.1 60 0 15.0</gml:posList>
        </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
      </bldg:lod0RoofEdge>
    </bldg:Building>
  </core:cityObjectMember>
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-lod0-pair"">
      <gml:name>Lod0 Footprint And RoofEdge</gml:name>
      <bldg:lod0FootPrint>
        <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
          <gml:posList srsDimension=""3"">80 0 5.0 90 0 5.1 90 10 5.2 80 10 5.1 80 0 5.0</gml:posList>
        </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
      </bldg:lod0FootPrint>
      <bldg:lod0RoofEdge>
        <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
          <gml:posList srsDimension=""3"">80 0 7.4 90 0 7.4 90 10 7.4 80 10 7.4 80 0 7.4</gml:posList>
        </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
      </bldg:lod0RoofEdge>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>";
            File.WriteAllText(gmlPath, xml);

            PlateauCityModel model = new CityGmlParser().ParseFile(gmlPath);
            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, BuildIdentityReferenceContext());

            Assert.Equal(1.8d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-low-roof-on-slope").HeightFeet, 6);
            Assert.Equal(5.0d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-low-roof-on-slope").BaseElevationFeet, 6);

            Assert.Equal(0.8d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-low-lod1-solid").HeightFeet, 6);
            Assert.Equal(5.0d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-low-lod1-solid").BaseElevationFeet, 6);

            Assert.Equal(2.4d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-sloped-ground-only").HeightFeet, 6);
            Assert.Equal(2.4d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-sloped-roofedge-only").HeightFeet, 6);
            Assert.Equal(2.4d * MetersToFeet, plan.Shapes.Single(s => s.SourceFeatureId == "bldg-lod0-pair").HeightFeet, 6);
            Assert.Empty(plan.WarningMessages);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ScanFolder_recovers_parent_road_when_child_tran_has_only_sidewalk_and_isolates_cache_by_feature_types()
    {
        string root = CreateTempDirectory("ThemeCoverageSidewalkOnlyChildAndCache");
        try
        {
            ProjectedCoordinate center36 = GetTileCenterProjected("53394536");

            WriteTranGml(Path.Combine(root, "udx", "tran", "53394536_tran_6697_op.gml"), includeRoad: false, includeSidewalk: true, ("child-36", center36));
            WriteTranGml(Path.Combine(root, "udx", "tran", "533945_tran_6697_op.gml"), includeRoad: true, includeSidewalk: true, ("parent-36", center36));

            PlateauFolderScanService scanner = new PlateauFolderScanService(new CityGmlParser());

            // Sidewalk-only request: child 36 already covers Sidewalk, so parent is skipped.
            PlateauFolderScanResult sidewalkOnly = scanner.ScanFolder(
                root,
                selectedTileIds: new[] { "53394536" },
                selectedFeatureTypes: new[] { PlateauFeatureType.Sidewalk });
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml" },
                sidewalkOnly.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            // Full request on the same folder must NOT reuse the sidewalk-only cache entry and must recover parent Road.
            PlateauFolderScanResult allTypes = scanner.ScanFolder(
                root,
                selectedTileIds: new[] { "53394536" });
            Assert.False(allTypes.IsFromCache);
            Assert.Equal(
                new[] { "53394536_tran_6697_op.gml", "533945_tran_6697_op.gml" },
                allTypes.SupportedFilePaths.Select(Path.GetFileName).ToArray());

            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(
                allTypes,
                BuildIdentityReferenceContext(),
                selectedFeatureTypes: null,
                selectedTileIds: new[] { "53394536" });

            ContextShapePlan sidewalk = Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.Sidewalk);
            Assert.Equal("child-36-road:sidewalk", sidewalk.SourceFeatureId);
            ContextShapePlan road = Assert.Single(plan.Shapes, s => s.FeatureType == PlateauFeatureType.Road);
            Assert.Equal("parent-36-road", road.SourceFeatureId);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void ParseFile_and_BuildPlan_sloped_geographic_and_multiwing_lod0FootPrint_use_measuredHeight_with_anchor_offset()
    {
        string root = CreateTempDirectory("SlopedGeoMultiWing");
        try
        {
            string gmlPath = Path.Combine(root, "53394536_bldg_geo_sloped.gml");
            string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:bldg=""{PlateauConstants.BuildingNamespace.NamespaceName}""
                srsName=""urn:ogc:def:crs:EPSG::6697"">
  <core:cityObjectMember>
    <bldg:Building gml:id=""bldg-geo-multiwing-sloped"">
      <gml:name>Sloped Geographic Multiwing</gml:name>
      <bldg:measuredHeight>2.4</bldg:measuredHeight>
      <bldg:lod0FootPrint>
        <gml:MultiSurface>
          <gml:surfaceMember>
            <gml:Polygon><gml:exterior><gml:LinearRing>
              <gml:posList srsDimension=""3"">35.69000 139.70000 45.0 35.69000 139.70010 45.1 35.69010 139.70010 45.2 35.69010 139.70000 45.1 35.69000 139.70000 45.0</gml:posList>
            </gml:LinearRing></gml:exterior></gml:Polygon>
          </gml:surfaceMember>
          <gml:surfaceMember>
            <gml:Polygon><gml:exterior><gml:LinearRing>
              <gml:posList srsDimension=""3"">35.69000 139.70010 45.1 35.69000 139.70020 45.2 35.69010 139.70020 45.3 35.69010 139.70010 45.2 35.69000 139.70010 45.1</gml:posList>
            </gml:LinearRing></gml:exterior></gml:Polygon>
          </gml:surfaceMember>
        </gml:MultiSurface>
      </bldg:lod0FootPrint>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>";
            File.WriteAllText(gmlPath, xml);

            PlateauCityModel model = new CityGmlParser().ParseFile(gmlPath);
            PlateauBuildingFeature building = Assert.IsType<PlateauBuildingFeature>(Assert.Single(model.Features));
            Assert.Equal(45.0d, building.BaseElevationMeters!.Value, 6);
            Assert.Null(building.TopElevationMeters);
            Assert.Equal(2.4d, building.MeasuredHeightMeters!.Value, 6);

            PlateauImportReferenceContext offsetRef = new PlateauImportReferenceContext
            {
                ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" },
                AnchorProjectedCoordinate = new ProjectedCoordinate(0d, 0d),
                AnchorElevationMeters = 40.0d,
                AnchorXFeet = 0d,
                AnchorYFeet = 0d,
                AnchorZFeet = 100.0d
            };

            ContextImportPlan plan = new ContextGeometryBuilder().BuildPlan(model, offsetRef);
            ContextShapePlan shape = Assert.Single(plan.Shapes);

            Assert.Equal(100.0d + (5.0d * MetersToFeet), shape.BaseElevationFeet, 6);
            Assert.Equal(2.4d * MetersToFeet, shape.HeightFeet, 6);
            Assert.Empty(plan.WarningMessages);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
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

    private static PlateauImportReferenceContext BuildIdentityReferenceContext()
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

    private static void WriteTranGml(
        string path,
        bool includeRoad,
        bool includeSidewalk,
        params (string Prefix, ProjectedCoordinate Center)[] sites)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        List<string> members = new List<string>();
        foreach ((string prefix, ProjectedCoordinate center) in sites)
        {
            double x0 = center.Easting - 15d;
            double x1 = center.Easting + 15d;
            double y0 = center.Northing - 10d;
            double y1 = center.Northing + 10d;
            List<string> trafficAreas = new List<string>();
            if (includeRoad)
            {
                trafficAreas.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    @"<tran:trafficArea>
        <tran:TrafficArea gml:id=""{0}-road"">
          <gml:name>{0} Road</gml:name>
          <tran:function>1000</tran:function>
          <tran:lod3MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension=""3"">{1} {2} 1 {3} {2} 1 {3} {4} 1 {1} {4} 1 {1} {2} 1</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></tran:lod3MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>",
                    prefix,
                    x0,
                    y0,
                    x1,
                    y1));
            }

            if (includeSidewalk)
            {
                trafficAreas.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    @"<tran:trafficArea>
        <tran:TrafficArea gml:id=""{0}-sidewalk-area"">
          <gml:name>{0} Sidewalk</gml:name>
          <tran:function>2000</tran:function>
          <tran:lod3MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension=""3"">{1} {2} 1 {3} {2} 1 {3} {4} 1 {1} {4} 1 {1} {2} 1</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></tran:lod3MultiSurface>
        </tran:TrafficArea>
      </tran:trafficArea>",
                    prefix,
                    x0,
                    y1,
                    x1,
                    y1 + 3d));
            }

            members.Add($@"  <core:cityObjectMember>
    <tran:Road gml:id=""{prefix}-road"">
      <gml:name>{prefix} Road</gml:name>
      {string.Join("\n      ", trafficAreas)}
    </tran:Road>
  </core:cityObjectMember>");
        }

        string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{PlateauConstants.CoreNamespace.NamespaceName}""
                xmlns:gml=""{PlateauConstants.GmlNamespace.NamespaceName}""
                xmlns:tran=""{PlateauConstants.TransportationNamespace.NamespaceName}""
                srsName=""urn:ogc:def:crs:EPSG::6677"">
{string.Join("\n", members)}
</core:CityModel>";
        File.WriteAllText(path, xml);
    }

    private static void WriteSimpleBuildingGml(string path, string id, ProjectedCoordinate center)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        double x0 = center.Easting - 10d;
        double x1 = center.Easting + 10d;
        double y0 = center.Northing - 10d;
        double y1 = center.Northing + 10d;
        string xml = string.Format(
            CultureInfo.InvariantCulture,
            @"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{0}"" xmlns:gml=""{1}"" xmlns:bldg=""{2}"" srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <bldg:Building gml:id=""{3}"">
      <gml:name>{3}</gml:name>
      <bldg:boundedBy><bldg:GroundSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{4} {5} 0 {6} {5} 0 {6} {7} 0 {4} {7} 0 {4} {5} 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:GroundSurface></bldg:boundedBy>
      <bldg:boundedBy><bldg:RoofSurface><bldg:lod2MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{4} {5} 12 {6} {5} 12 {6} {7} 12 {4} {7} 12 {4} {5} 12</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></bldg:lod2MultiSurface></bldg:RoofSurface></bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>",
            PlateauConstants.CoreNamespace.NamespaceName,
            PlateauConstants.GmlNamespace.NamespaceName,
            PlateauConstants.BuildingNamespace.NamespaceName,
            id,
            x0,
            y0,
            x1,
            y1);
        File.WriteAllText(path, xml);
    }

    private static void WriteSimpleLandUseGml(string path, string id, ProjectedCoordinate center)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        double x0 = center.Easting - 20d;
        double x1 = center.Easting + 20d;
        double y0 = center.Northing - 20d;
        double y1 = center.Northing + 20d;
        string xml = string.Format(
            CultureInfo.InvariantCulture,
            @"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{0}"" xmlns:gml=""{1}"" xmlns:luse=""{2}"" srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <luse:LandUse gml:id=""{3}"">
      <gml:name>{3}</gml:name>
      <luse:lod1MultiSurface><gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{4} {5} 0 {6} {5} 0 {6} {7} 0 {4} {7} 0 {4} {5} 0</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface></luse:lod1MultiSurface>
    </luse:LandUse>
  </core:cityObjectMember>
</core:CityModel>",
            PlateauConstants.CoreNamespace.NamespaceName,
            PlateauConstants.GmlNamespace.NamespaceName,
            PlateauConstants.LandUseNamespace.NamespaceName,
            id,
            x0,
            y0,
            x1,
            y1);
        File.WriteAllText(path, xml);
    }

    private static void WriteSimpleDemGml(string path, string id, ProjectedCoordinate center, double z)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        double x0 = center.Easting - 30d;
        double x1 = center.Easting + 30d;
        double y0 = center.Northing - 30d;
        double y1 = center.Northing + 30d;
        string xml = string.Format(
            CultureInfo.InvariantCulture,
            @"<?xml version=""1.0"" encoding=""utf-8""?>
<core:CityModel xmlns:core=""{0}"" xmlns:gml=""{1}"" xmlns:dem=""{2}"" srsName=""urn:ogc:def:crs:EPSG::6677"">
  <core:cityObjectMember>
    <dem:ReliefFeature gml:id=""{3}"">
      <gml:name>{3}</gml:name>
      <dem:reliefComponent><dem:TINRelief gml:id=""{3}-tin""><dem:lod>1</dem:lod><dem:tin><gml:TriangulatedSurface><gml:trianglePatches>
        <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{4} {5} {8} {6} {5} {8} {6} {7} {8} {4} {5} {8}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
        <gml:Triangle><gml:exterior><gml:LinearRing><gml:posList srsDimension=""3"">{4} {5} {8} {6} {7} {8} {4} {7} {8} {4} {5} {8}</gml:posList></gml:LinearRing></gml:exterior></gml:Triangle>
      </gml:trianglePatches></gml:TriangulatedSurface></dem:tin></dem:TINRelief></dem:reliefComponent>
    </dem:ReliefFeature>
  </core:cityObjectMember>
</core:CityModel>",
            PlateauConstants.CoreNamespace.NamespaceName,
            PlateauConstants.GmlNamespace.NamespaceName,
            PlateauConstants.ReliefNamespace.NamespaceName,
            id,
            x0,
            y0,
            x1,
            y1,
            z);
        File.WriteAllText(path, xml);
    }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), "RevitGeoSuite_" + prefix + "_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
