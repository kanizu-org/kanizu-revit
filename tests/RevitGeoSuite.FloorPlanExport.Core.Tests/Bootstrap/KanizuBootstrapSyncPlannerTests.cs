using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Bootstrap;

public sealed class KanizuBootstrapSyncPlannerTests : IDisposable
{
    private readonly string _tempDir;

    public KanizuBootstrapSyncPlannerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "BootstrapSync_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [Fact]
    public void Plan_FromScratch_SortsLevelsPlansPerFloorThisViewOnlyDxfsAndResolvesTemplate()
    {
        string templatesDir = Path.Combine(_tempDir, "Templates");
        Directory.CreateDirectory(Path.Combine(templatesDir, "US Metric"));
        Directory.CreateDirectory(Path.Combine(templatesDir, "English_I"));
        string metricRte = Path.Combine(templatesDir, "US Metric", "DefaultMetric.rte");
        File.WriteAllText(metricRte, "rte", Encoding.ASCII);
        File.WriteAllText(Path.Combine(templatesDir, "English_I", "DefaultMetric.rte"), "imperial", Encoding.ASCII);

        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.ParseAndValidate(
            KanizuBootstrapManifestLoaderTests.BuildSampleManifestJson(),
            _tempDir,
            checkFilesExist: false);

        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.CreateNewProject,
            ProjectTemplatesDirectory = templatesDir,
        };

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, options, existingDocument: null, siteMapGeoJsonContentOverride: "{}");

        // Deterministic ordered steps
        Assert.Equal(8, plan.OrderedStepIds.Count);
        Assert.Equal(KanizuBootstrapSyncPlanner.StepTemplate, plan.OrderedStepIds[0]);
        Assert.Equal(KanizuBootstrapSyncPlanner.StepVerticalImport, plan.OrderedStepIds[7]);

        // Template resolved to metric .rte (ignoring English_I)
        Assert.Equal(BootstrapTemplateAction.CreateFromTemplate, plan.TemplatePlan.Action);
        Assert.Equal(Path.GetFullPath(metricRte), plan.TemplatePlan.ResolvedTemplatePath);

        // Shared coordinates
        Assert.Equal(BootstrapCoordinateAction.ApplySharedCoordinates, plan.CoordinatePlan.Action);
        Assert.Equal(6677, plan.CoordinatePlan.ProjectEpsg);
        Assert.Equal(6695, plan.CoordinatePlan.VerticalDatumEpsg);
        Assert.Equal(NorthReference.GridNorth, plan.CoordinatePlan.NorthReference);

        // Levels sorted ascending by elevationTpM: B1F (10.70) before 1F (15.20)
        Assert.Equal(2, plan.Levels.Count);
        Assert.Equal("B1F", plan.Levels[0].Name);
        Assert.Equal(-4.50d, plan.Levels[0].InternalElevationMeters, 4);
        Assert.Equal(BootstrapLevelAction.CreateLevel, plan.Levels[0].Action);
        Assert.True(plan.Levels[0].NeedsFloorPlanView);

        Assert.Equal("1F", plan.Levels[1].Name);
        Assert.Equal(0.0d, plan.Levels[1].InternalElevationMeters, 4);

        // P0-1: Default DXF output directory is external sibling <B.Parent>/<B.Name>-dxf-ref (never inside B).
        string expectedExternalDxfDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_tempDir);
        Assert.Equal(expectedExternalDxfDir, plan.DxfOutputDirectory);
        Assert.False(KanizuBootstrapDxfPathResolver.IsEqualOrBeneath(plan.DxfOutputDirectory, _tempDir));

        // Site map DXF: Shared placement, NOT ThisViewOnly, targeting ground floor 1F, written externally
        Assert.Equal(BootstrapDxfLinkAction.CreateNewLink, plan.SiteMapDxfPlan.Action);
        Assert.Equal("KNZ_Ref_SiteMap.dxf", plan.SiteMapDxfPlan.OutputDxfFileName);
        Assert.Equal(Path.Combine(expectedExternalDxfDir, "KNZ_Ref_SiteMap.dxf"), plan.SiteMapDxfPlan.OutputDxfPath);
        Assert.True(plan.SiteMapDxfPlan.UseSharedPlacement);
        Assert.False(plan.SiteMapDxfPlan.ThisViewOnly);
        Assert.Equal("1F", plan.SiteMapDxfPlan.TargetLevelName);

        // Per-floor 2D GDB DXFs: Shared placement AND ThisViewOnly = true on each floor's ViewPlan
        Assert.Equal(2, plan.FloorGdbDxfPlans.Count);
        Assert.Equal("KNZ_Ref_GDB_B1F.dxf", plan.FloorGdbDxfPlans[0].OutputDxfFileName);
        Assert.True(plan.FloorGdbDxfPlans[0].ThisViewOnly);
        Assert.True(plan.FloorGdbDxfPlans[0].UseSharedPlacement);
        Assert.Equal("B1F", plan.FloorGdbDxfPlans[0].TargetLevelName);

        Assert.Equal("KNZ_Ref_GDB_1F.dxf", plan.FloorGdbDxfPlans[1].OutputDxfFileName);
        Assert.True(plan.FloorGdbDxfPlans[1].ThisViewOnly);
        Assert.Equal("1F", plan.FloorGdbDxfPlans[1].TargetLevelName);

        // Handovers
        Assert.Equal(BootstrapHandoverAction.ExecuteImport, plan.ShellImportPlan.Action);
        Assert.Equal(BootstrapHandoverAction.ExecuteImport, plan.VerticalImportPlan.Action);
    }

    [Fact]
    public void Plan_IdempotentResync_ReloadsExistingCadLinksAndReplacesContextBuildings()
    {
        const string stationUuid = "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4";
        string manifestWithIdentity = KanizuBootstrapManifestLoaderTests.BuildSampleManifestJson()
            .Replace("\"stationId\": \"shibuya-station\",", $"\"stationId\": \"shibuya-station\",\n  \"stationUuid\": \"{stationUuid}\",\n  \"anchorRevision\": 1,");

        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.ParseAndValidate(
            manifestWithIdentity,
            _tempDir,
            checkFilesExist: false);

        string legacySiteDxf = Path.Combine(_tempDir, "dxf-ref", "KNZ_Ref_SiteMap.dxf");
        string legacy1fDxf = Path.Combine(_tempDir, "dxf-ref", "KNZ_Ref_GDB_1F.dxf");

        KanizuBootstrapExistingDocumentState existingDoc = new()
        {
            IsGeoreferenced = true,
            ExistingStationUuid = stationUuid,
            ExistingProjectEpsg = 6677,
            ExistingVerticalDatumEpsg = 6695,
            ExistingNorthReference = NorthReference.GridNorth,
            AdoptedAnchor = new AdoptedBootstrapAnchorSnapshot
            {
                ProjectEpsg = 6677,
                VerticalDatumEpsg = 6695,
                NorthReference = NorthReference.GridNorth,
                AnchorRevision = 1,
                Latitude = 35.658034d,
                Longitude = 139.701636d,
                EastingMeters = -11912.345d,
                NorthingMeters = -37930.123d,
                ElevationTpMeters = 15.20d,
                TrueNorthAngleDeg = 0.0d,
            },
            ExistingLevels = new List<ExistingBootstrapLevelSnapshot>
            {
                new()
                {
                    ElementId = 101,
                    UniqueId = "uid-level-1f",
                    Name = "1F",
                    InternalElevationMeters = 0.0d,
                    GisLevelId = "level:1F",
                    GisShortName = "1F",
                    GisOrdinal = 0,
                    FloorPlanViewId = 201,
                    FloorPlanViewName = "1F",
                },
            },
            ExistingCadLinks = new List<ExistingCadLinkSnapshot>
            {
                new()
                {
                    CadLinkTypeId = 500,
                    FileName = "KNZ_Ref_SiteMap.dxf",
                    FullPath = legacySiteDxf,
                    IsViewSpecific = false,
                },
                new()
                {
                    CadLinkTypeId = 501,
                    FileName = "KNZ_Ref_GDB_1F.dxf",
                    FullPath = legacy1fDxf,
                    IsViewSpecific = true,
                    OwnerViewId = 201,
                },
            },
            ExistingContextBuildingsElementId = 900,
        };

        string siteMapWithBuilding = BuildSiteMapWithBuildings(
            anchorE: -11912.345d,
            anchorN: -37930.123d,
            new[]
            {
                ("b-near", 20.0d, 0.0d, 10.0d, 10.0d, (double?)14.5d, (double?)25.0d),
            });

        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
        };

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, options, existingDoc, siteMapWithBuilding);

        Assert.Equal(BootstrapTemplateAction.UseExistingDocument, plan.TemplatePlan.Action);
        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, plan.CoordinatePlan.Action);

        // B1F is missing -> CreateLevel; 1F exists -> ReuseExistingLevel with existing view & preserved metadata
        Assert.Equal(BootstrapLevelAction.CreateLevel, plan.Levels[0].Action);
        Assert.True(plan.Levels[0].NeedsFloorPlanView);
        Assert.Equal(BootstrapLevelAction.ReuseExistingLevel, plan.Levels[1].Action);
        Assert.Equal(101, plan.Levels[1].MatchedLevelElementId);
        Assert.False(plan.Levels[1].WriteGisLevelId);
        Assert.False(plan.Levels[1].WriteGisShortName);
        Assert.False(plan.Levels[1].WriteGisOrdinal);
        Assert.False(plan.Levels[1].NeedsFloorPlanView);
        Assert.Equal(201, plan.Levels[1].MatchedFloorPlanViewId);

        // SiteMap and 1F GDB DXFs reload/migrate existing CADLinkTypes externally instead of duplicating!
        Assert.Equal(BootstrapDxfLinkAction.ReloadExistingLink, plan.SiteMapDxfPlan.Action);
        Assert.Equal(500, plan.SiteMapDxfPlan.ExistingCadLinkTypeId);
        Assert.True(plan.SiteMapDxfPlan.IsMigrationFromLegacyBundleDir);
        Assert.Equal(legacySiteDxf, plan.SiteMapDxfPlan.LegacySourcePath);

        BootstrapDxfLinkPlan b1fDxf = plan.FloorGdbDxfPlans.Single(p => p.TargetLevelName == "B1F");
        BootstrapDxfLinkPlan f1Dxf = plan.FloorGdbDxfPlans.Single(p => p.TargetLevelName == "1F");
        Assert.Equal(BootstrapDxfLinkAction.CreateNewLink, b1fDxf.Action);
        Assert.Equal(BootstrapDxfLinkAction.ReloadExistingLink, f1Dxf.Action);
        Assert.Equal(501, f1Dxf.ExistingCadLinkTypeId);
        Assert.True(f1Dxf.IsMigrationFromLegacyBundleDir);
        Assert.Equal(legacy1fDxf, f1Dxf.LegacySourcePath);
        Assert.Contains(legacySiteDxf, plan.LegacyFilesForCleanup);
        Assert.Contains(legacy1fDxf, plan.LegacyFilesForCleanup);

        // Context buildings replace existing KNZ_Ref_ContextBuildings_3D in place!
        Assert.Equal(BootstrapContextBuildingsAction.ReplaceExisting, plan.ContextBuildingsPlan.Action);
        Assert.Equal(900, plan.ContextBuildingsPlan.ExistingElementId);
        Assert.Single(plan.ContextBuildingsPlan.Buildings);
        Assert.Equal(14.5d, plan.ContextBuildingsPlan.Buildings[0].BaseElevationTpMeters, 3);
        Assert.Equal(25.0d, plan.ContextBuildingsPlan.Buildings[0].HeightMeters, 3);
    }

    [Fact]
    public void ContextBuildingsPlanner_FiltersHeightAreaRadiusCapAndSortsNearestFirst()
    {
        const double anchorE = 1000.0d;
        const double anchorN = 2000.0d;
        const double fallbackZ = 15.20d;

        string siteMapJson = BuildSiteMapWithBuildings(
            anchorE,
            anchorN,
            new[]
            {
                // Valid, far-ish (distance ~120 m), explicit baseZTpM
                ("b-120m", 120.0d, 0.0d, 10.0d, 10.0d, (double?)18.0d, (double?)30.0d),
                // Valid, nearest (distance ~30 m), missing baseZTpM -> falls back to 15.20
                ("b-30m", 30.0d, 0.0d, 10.0d, 10.0d, (double?)null, (double?)20.0d),
                // Valid, mid (distance ~80 m)
                ("b-80m", 0.0d, 80.0d, 10.0d, 10.0d, (double?)15.0d, (double?)12.0d),
                // Too small area: 3m x 4m = 12 m² (< 16 m²)
                ("b-shed", 15.0d, 0.0d, 3.0d, 4.0d, (double?)15.0d, (double?)4.0d),
                // Missing heightM
                ("b-no-height", 20.0d, 0.0d, 10.0d, 10.0d, (double?)15.0d, (double?)null),
                // Height too low (<= 0.5 m)
                ("b-low-height", 25.0d, 0.0d, 10.0d, 10.0d, (double?)15.0d, (double?)0.5d),
                // Outside radius (> 250 m)
                ("b-outside", 300.0d, 0.0d, 20.0d, 20.0d, (double?)15.0d, (double?)40.0d),
            });

        ContextBuildingsPlanOptions opts = new()
        {
            Enabled = true,
            MaxRadiusMeters = 250.0d,
            MinFootprintAreaSqMeters = 16.0d,
            MinHeightMeters = 0.5d,
            MaxBuildings = 2, // Cap at 2 so nearest two (b-30m, b-80m) win and b-120m is capped
        };

        BootstrapContextBuildingsPlan plan = KanizuBootstrapContextBuildingsPlanner.PlanFromGeoJson(
            siteMapJson,
            anchorE,
            anchorN,
            fallbackZ,
            opts,
            existingElementId: null);

        Assert.Equal(BootstrapContextBuildingsAction.Create, plan.Action);
        Assert.Equal("KNZ_Ref_ContextBuildings_3D", plan.ElementName);
        Assert.Equal(7, plan.TotalBuildingFeaturesSeen);
        Assert.Equal(2, plan.SkippedMissingOrLowHeightCount);
        Assert.Equal(1, plan.SkippedTooSmallAreaCount);
        Assert.Equal(1, plan.SkippedOutsideRadiusCount);
        Assert.Equal(1, plan.SkippedByCapCount);

        Assert.Equal(2, plan.Buildings.Count);
        Assert.Equal("b-30m", plan.Buildings[0].SourceId);
        Assert.Equal(fallbackZ, plan.Buildings[0].BaseElevationTpMeters, 4);
        Assert.Equal("b-80m", plan.Buildings[1].SourceId);
        Assert.True(plan.Buildings[0].DistanceFromAnchorMeters < plan.Buildings[1].DistanceFromAnchorMeters);
    }

    [Fact]
    public void ContextBuildingsPlanner_LargeUtmCoordinates_ComputesExactAreaAndCentroidWithoutCancellation()
    {
        // Large UTM Zone 54N coordinates (~400,000 E / 3,950,000 N) where naive shoelace suffers precision loss.
        const double anchorE = 382450.125d;
        const double anchorN = 3946820.750d;

        string siteMapJson = BuildSiteMapWithBuildings(
            anchorE,
            anchorN,
            new[]
            {
                ("utm-tower", 50.0d, -30.0d, 10.0d, 20.0d, (double?)12.0d, (double?)42.0d),
            });

        BootstrapContextBuildingsPlan plan = KanizuBootstrapContextBuildingsPlanner.PlanFromGeoJson(
            siteMapJson,
            anchorE,
            anchorN,
            fallbackBaseElevationTpMeters: 10.0d,
            options: new ContextBuildingsPlanOptions { MaxRadiusMeters = 250.0d, MinFootprintAreaSqMeters = 16.0d });

        Assert.Equal(BootstrapContextBuildingsAction.Create, plan.Action);
        Assert.Single(plan.Buildings);
        BootstrapContextBuildingPrism prism = plan.Buildings[0];
        Assert.Equal(200.0d, prism.FootprintAreaSqMeters, 9);
        double expectedDist = Math.Sqrt((50.0d * 50.0d) + (-30.0d * -30.0d));
        Assert.Equal(expectedDist, prism.DistanceFromAnchorMeters, 9);

        (double cx, double cy) = KanizuBootstrapContextBuildingsPlanner.ComputeCentroid(prism.ExteriorRingMetres);
        Assert.Equal(anchorE + 50.0d, cx, 9);
        Assert.Equal(anchorN - 30.0d, cy, 9);
    }

    [Fact]
    public void Plan_SanitizedFloorDxfFilenameCollision_AppendsDeterministicSuffix()
    {
        string json = KanizuBootstrapManifestLoaderTests.BuildSampleManifestJson()
            .Replace("\"name\": \"1F\"", "\"name\": \"1F/A\"")
            .Replace("\"name\": \"B1F\"", "\"name\": \"1F:A\"");

        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.ParseAndValidate(
            json,
            _tempDir,
            checkFilesExist: false);

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.CreateNewProject },
            existingDocument: null,
            siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(2, plan.FloorGdbDxfPlans.Count);
        Assert.Equal("KNZ_Ref_GDB_1F_A.dxf", plan.FloorGdbDxfPlans[0].OutputDxfFileName);
        Assert.Equal("KNZ_Ref_GDB_1F_A_2.dxf", plan.FloorGdbDxfPlans[1].OutputDxfFileName);
        Assert.NotEqual(plan.FloorGdbDxfPlans[0].OutputDxfPath, plan.FloorGdbDxfPlans[1].OutputDxfPath);
    }

    [Fact]
    public void SelectPreferredFloorPlanView_AvoidsGisExportAndPrefersExactOrWorkingPlan()
    {
        // Only GIS_Export_* present -> returns null so a clean working FloorPlan is created.
        var onlyExport = new[]
        {
            new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(10, "GIS_Export_1F", hasViewTemplate: true),
        };
        Assert.Null(KanizuBootstrapSyncPlanner.SelectPreferredFloorPlanView("1F", onlyExport));

        // Exact level name beats GIS_Working_* and untemplated/templated plans.
        var mixed = new[]
        {
            new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(10, "GIS_Export_1F", hasViewTemplate: true),
            new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(11, "Level 1 Copy", hasViewTemplate: true),
            new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(12, "Level 1 Working", hasViewTemplate: false),
            new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(13, "GIS_Working_1F", hasViewTemplate: true),
            new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(14, "1F", hasViewTemplate: false),
        };
        Assert.Equal(14, KanizuBootstrapSyncPlanner.SelectPreferredFloorPlanView("1F", mixed)!.ElementId);

        // Without exact level name, GIS_Working_* wins over arbitrary untemplated plan.
        var noExact = mixed.Where(c => c.ElementId != 14).ToList();
        Assert.Equal(13, KanizuBootstrapSyncPlanner.SelectPreferredFloorPlanView("1F", noExact)!.ElementId);

        // Without GIS_Working_*, untemplated non-export view wins over templated view.
        var noWorking = noExact.Where(c => c.ElementId != 13).ToList();
        Assert.Equal(12, KanizuBootstrapSyncPlanner.SelectPreferredFloorPlanView("1F", noWorking)!.ElementId);
    }

    [Fact]
    public void SanitizeFileNameStem_StripsInvalidCharsAndFallsBack()
    {
        Assert.Equal("shibuya_station_v1", KanizuBootstrapSyncPlanner.SanitizeFileNameStem("shibuya/station:v1"));
        Assert.Equal("station", KanizuBootstrapSyncPlanner.SanitizeFileNameStem("///:::", "station"));
    }

    private static string BuildSiteMapWithBuildings(
        double anchorE,
        double anchorN,
        IEnumerable<(string Id, double Dx, double Dy, double W, double H, double? BaseZ, double? Height)> buildings)
    {
        List<string> features = new();
        foreach (var b in buildings)
        {
            double x0 = anchorE + b.Dx - (b.W * 0.5d);
            double x1 = anchorE + b.Dx + (b.W * 0.5d);
            double y0 = anchorN + b.Dy - (b.H * 0.5d);
            double y1 = anchorN + b.Dy + (b.H * 0.5d);

            string baseZProp = b.BaseZ.HasValue
                ? string.Format(CultureInfo.InvariantCulture, ", \"baseZTpM\": {0}", b.BaseZ.Value)
                : string.Empty;
            string heightProp = b.Height.HasValue
                ? string.Format(CultureInfo.InvariantCulture, ", \"heightM\": {0}", b.Height.Value)
                : string.Empty;

            features.Add(string.Format(
                CultureInfo.InvariantCulture,
                "{{\"type\":\"Feature\",\"properties\":{{\"layer\":\"KNZ_SITE_BUILDING\",\"featureId\":\"{0}\"{1}{2}}},\"geometry\":{{\"type\":\"Polygon\",\"coordinates\":[[[{3},{4}],[{5},{4}],[{5},{6}],[{3},{6}],[{3},{4}]]]}}}}",
                b.Id,
                baseZProp,
                heightProp,
                x0,
                y0,
                x1,
                y1));
        }

        // Add a non-building road feature to verify only KNZ_SITE_BUILDING is extruded.
        features.Add(string.Format(
            CultureInfo.InvariantCulture,
            "{{\"type\":\"Feature\",\"properties\":{{\"layer\":\"KNZ_SITE_ROAD\",\"heightM\":10.0}},\"geometry\":{{\"type\":\"Polygon\",\"coordinates\":[[[{0},{1}],[{2},{1}],[{2},{3}],[{0},{3}],[{0},{1}]]]}}}}",
            anchorE,
            anchorN,
            anchorE + 50,
            anchorN + 10));

        return "{\"type\":\"FeatureCollection\",\"features\":[" + string.Join(",", features) + "]}";
    }
}
