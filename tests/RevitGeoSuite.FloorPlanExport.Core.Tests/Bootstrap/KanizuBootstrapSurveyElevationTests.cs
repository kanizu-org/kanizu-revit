using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Bootstrap;

/// <summary>
/// Placement writes <c>anchor.elevationTpM</c> at the survey point, wherever that point sits in internal Z.
/// These tests run planned level elevations through a model of that placement and read back each level's
/// shared (T.P.) elevation. Synthetic coordinates only.
/// </summary>
public sealed class KanizuBootstrapSurveyElevationTests : IDisposable
{
    private const string StationUuid = "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4";
    private const string ModelId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const double AnchorTp = 10.0d;
    private const double ReadbackToleranceMeters = KanizuBootstrapSyncPlanner.AnchorProjectedToleranceMeters;

    private readonly string _tempRoot;
    private readonly string _bundleDir;

    public KanizuBootstrapSurveyElevationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "SurveyZ_" + Guid.NewGuid().ToString("N"));
        _bundleDir = Path.Combine(_tempRoot, "revit-bootstrap");
        Directory.CreateDirectory(_bundleDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    /// <summary>
    /// Revit's vertical shared-coordinate frame: <c>SetProjectPosition(surveyPoint, anchor)</c> fixes the shared
    /// elevation at the survey point's internal Z; true north rotation and XY offsets never change Z.
    /// </summary>
    private sealed class FakeVerticalFrame
    {
        public FakeVerticalFrame(double surveyInternalZ, double sharedAtSurvey, double eastingM = 100.0d, double northingM = 200.0d)
        {
            SurveyInternalZ = surveyInternalZ;
            SharedAtSurvey = sharedAtSurvey;
            EastingM = eastingM;
            NorthingM = northingM;
        }

        public double SurveyInternalZ { get; }

        public double SharedAtSurvey { get; private set; }

        public double EastingM { get; private set; }

        public double NorthingM { get; private set; }

        public double SharedElevationOf(double internalZ) => SharedAtSurvey + (internalZ - SurveyInternalZ);

        public void ApplyStep2(BootstrapCoordinateSetupPlan coordinatePlan)
        {
            if (coordinatePlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame)
            {
                return;
            }

            SharedAtSurvey = coordinatePlan.ElevationTpMeters;
            EastingM = coordinatePlan.EastingMeters;
            NorthingM = coordinatePlan.NorthingMeters;
        }

        public SampledSharedCoordinateTransformSnapshot Sample() => new()
        {
            ActiveProjectLocationName = "Internal",
            ActiveProjectLocationUniqueId = "loc-uid-1",
            SiteLatitudeDeg = 36.0d,
            SiteLongitudeDeg = 139.833333333d,
            SurveyPointEastWestMeters = EastingM,
            SurveyPointNorthSouthMeters = NorthingM,
            SurveyPointElevationMeters = SharedAtSurvey,
            SurveyPointInternalElevationMeters = SurveyInternalZ,
            TrueNorthAngleRadians = 0.0d,
        };
    }

    [Theory]
    [InlineData(3.0d)]
    [InlineData(-2.5d)]
    [InlineData(0.0d)]
    public void NewProjectFromTemplate_LevelsLandOnManifestTp_ForAnySurveyPointZ(double surveyInternalZ)
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: 0.0d, eastingM: 0.0d, northingM: 0.0d);
        KanizuBootstrapExistingDocumentState template = new() { LiveTransform = frame.Sample() };

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.CreateNewProject },
            template,
            siteMapGeoJsonContentOverride: "{}");

        Assert.NotEqual(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, plan.CoordinatePlan.Action);
        frame.ApplyStep2(plan.CoordinatePlan);
        AssertLevelsLandOnTp(plan, frame);
        Assert.Equal(14.0d - AnchorTp + surveyInternalZ, Level(plan, "level:2F").InternalElevationMeters, 9);
    }

    [Theory]
    [InlineData(3.0d)]
    [InlineData(-2.5d)]
    public void UnplacedExistingModel_FirstPlacement_LevelsLandOnManifestTp(double surveyInternalZ)
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp, modelId: string.Empty);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: surveyInternalZ, eastingM: 0.0d, northingM: 0.0d);
        KanizuBootstrapExistingDocumentState doc = new() { LiveTransform = frame.Sample() };

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowProjectAdoption = true },
            doc,
            siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapCoordinateAction.ApplySharedCoordinates, plan.CoordinatePlan.Action);
        frame.ApplyStep2(plan.CoordinatePlan);
        AssertLevelsLandOnTp(plan, frame);
    }

    [Theory]
    [InlineData(3.0d, 0.0d)]
    [InlineData(-2.5d, 0.0d)]
    [InlineData(3.0d, 0.0004d)] // retained frame within the 0.5 mm anchor tolerance: levels follow the live frame
    [InlineData(0.0d, -0.0004d)]
    public void UnchangedAdoptedFrame_RetainedPlacement_LevelsLandOnManifestTp(double surveyInternalZ, double liveOffset)
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: AnchorTp + liveOffset);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: _ => null);

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, plan.CoordinatePlan.Action);
        frame.ApplyStep2(plan.CoordinatePlan);
        foreach (BootstrapLevelSyncItem item in plan.Levels)
        {
            Assert.Equal(item.ElevationTpMeters, frame.SharedElevationOf(item.InternalElevationMeters), 9);
        }
    }

    [Fact]
    public void ElevationOnlyReanchor_ReappliedPlacement_LevelsLandOnManifestTp()
    {
        const double surveyInternalZ = 3.0d;
        LoadedKanizuBootstrap loaded = Load(anchorTp: 11.0d, anchorRevision: 2);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: tp => tp - AnchorTp + surveyInternalZ);

        KanizuBootstrapSyncOptions options = SyncOptions();
        options.AllowReanchor = true;
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, options, doc, siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapCoordinateAction.UpdateSharedCoordinates, plan.CoordinatePlan.Action);
        frame.ApplyStep2(plan.CoordinatePlan);
        AssertLevelsLandOnTp(plan, frame);
        Assert.Equal(14.0d - 11.0d + surveyInternalZ, Level(plan, "level:2F").InternalElevationMeters, 9);
    }

    [Theory]
    [InlineData(3.0d)]
    [InlineData(-2.5d)]
    public void UnidentifiedExistingLevel_AtTheSameSharedHeight_IsMatchedByElevation(double surveyInternalZ)
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: _ => null);
        doc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
        {
            ElementId = 500,
            UniqueId = "uid-unnamed-14",
            Name = "Level 2",
            InternalElevationMeters = 14.0d - AnchorTp + surveyInternalZ,
        });

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");

        BootstrapLevelSyncItem upper = Level(plan, "level:2F");
        Assert.Equal(BootstrapLevelAction.ReuseExistingLevel, upper.Action);
        Assert.Equal(500L, upper.MatchedLevelElementId);
        Assert.Equal("elevation", upper.MatchMethod);
    }

    [Theory]
    [InlineData(3.0d)]
    [InlineData(0.0d)]
    public void RepeatedSync_AfterLevelsLandOnTp_PlansNoLevelMove(double surveyInternalZ)
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: tp => tp - AnchorTp + surveyInternalZ);

        for (int run = 0; run < 2; run++)
        {
            KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");
            Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, plan.CoordinatePlan.Action);
            foreach (BootstrapLevelSyncItem item in plan.Levels)
            {
                ExistingBootstrapLevelSnapshot existing = doc.ExistingLevels.Single(e => e.ElementId == item.MatchedLevelElementId);
                Assert.Equal(existing.InternalElevationMeters, item.InternalElevationMeters, 9);
            }
        }
    }

    [Fact]
    public void PredictedHandoverFrame_PutsEachManifestLevelTpOnItsPlannedLevel()
    {
        const double surveyInternalZ = 3.0d;
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(surveyInternalZ, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: _ => null);

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");
        ProjectedHandoverTransform predicted = ProjectedHandoverV2Planner.PredictTransform(plan.CoordinatePlan);

        foreach (BootstrapLevelSyncItem item in plan.Levels)
        {
            Assert.Equal(
                item.InternalElevationMeters * ProjectedHandoverTransform.MetersToFeet,
                predicted.ToLocalElevationFeet(item.ElevationTpMeters),
                6);
        }
    }

    [Fact]
    public void SurveyPointMovedVertically_SinceAdoption_IsLiveDrift()
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame adoptedFrame = new(0.0d, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(adoptedFrame, levelInternal: tp => tp - AnchorTp);
        doc.LiveTransform = new FakeVerticalFrame(3.0d, sharedAtSurvey: AnchorTp).Sample();

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-LIVE", ex.Code);
    }

    [Fact]
    public void TransformPersistedBeforeSurveyZWasRecorded_IsNotDrift()
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(0.0d, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: tp => tp - AnchorTp);
        doc.PersistedTransform!.SurveyPointInternalElevationMeters = null;

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, plan.CoordinatePlan.Action);
        Assert.Equal(4.0d, Level(plan, "level:2F").InternalElevationMeters, 9);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransformPersistedBeforeSurveyZWasRecorded_ASuccessfulSyncBackfillsIt_SoALaterVerticalMoveIsRefused(bool persistedAnchor)
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(0.0d, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: tp => tp - AnchorTp);
        SampledSharedCoordinateTransformSnapshot legacy = doc.PersistedTransform!;
        legacy.SurveyPointInternalElevationMeters = null;
        // The adopted baseline sits within tolerance of the live frame; that offset must stay as persisted.
        legacy.SurveyPointElevationMeters = AnchorTp - 0.0003d;

        KanizuBootstrapSyncPlan first = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, first.CoordinatePlan.Action);
        KanizuBootstrapSyncState existing = new()
        {
            AdoptedAnchor = persistedAnchor ? doc.AdoptedAnchor : null,
            AdoptedTransform = legacy,
        };
        (_, SampledSharedCoordinateTransformSnapshot next) =
            KanizuBootstrapSyncPlanner.ResolveNextPersistedBaseline(first.CoordinatePlan, existing, frame.Sample());

        Assert.Equal(0.0d, next.SurveyPointInternalElevationMeters);
        Assert.Equal(AnchorTp - 0.0003d, next.SurveyPointElevationMeters, 12);
        Assert.Null(legacy.SurveyPointInternalElevationMeters);

        // Later the survey point moves up 3 m with its shared height unchanged: every bound level would rise 3 m.
        KanizuBootstrapExistingDocumentState later = AdoptedDocument(frame, levelInternal: tp => tp - AnchorTp);
        later.PersistedTransform = next;
        later.LiveTransform = new FakeVerticalFrame(3.0d, sharedAtSurvey: AnchorTp).Sample();
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), later, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-LIVE", ex.Code);
    }

    [Fact]
    public void RecordedSurveyZ_IsKeptAsPersisted_WhenTheFrameIsRetained()
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(3.0d, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: tp => tp - AnchorTp + 3.0d);
        doc.PersistedTransform!.SurveyPointInternalElevationMeters = 3.0003d;

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");
        (_, SampledSharedCoordinateTransformSnapshot next) = KanizuBootstrapSyncPlanner.ResolveNextPersistedBaseline(
            plan.CoordinatePlan,
            new KanizuBootstrapSyncState { AdoptedAnchor = doc.AdoptedAnchor, AdoptedTransform = doc.PersistedTransform },
            frame.Sample());

        Assert.Equal(3.0003d, next.SurveyPointInternalElevationMeters);
    }

    [Fact]
    public void LevelSharedElevationReadback_AcceptsWithinToleranceAndRejectsBeyondIt()
    {
        LoadedKanizuBootstrap loaded = Load(anchorTp: AnchorTp);
        FakeVerticalFrame frame = new(3.0d, sharedAtSurvey: AnchorTp);
        KanizuBootstrapExistingDocumentState doc = AdoptedDocument(frame, levelInternal: _ => null);
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, SyncOptions(), doc, siteMapGeoJsonContentOverride: "{}");

        Dictionary<string, double> landed = plan.Levels.ToDictionary(
            l => l.LevelId,
            l => frame.SharedElevationOf(l.InternalElevationMeters) + (ReadbackToleranceMeters * 0.9d));
        KanizuBootstrapSyncPlanner.VerifyLevelSharedElevationReadback(plan.Levels, landed);

        // The pre-fix outcome: levels placed as if the survey point sat at internal Z = 0.
        Dictionary<string, double> offByLocalZ = plan.Levels.ToDictionary(
            l => l.LevelId,
            l => frame.SharedElevationOf(l.ElevationTpMeters - AnchorTp));
        InvalidOperationException wrong = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyLevelSharedElevationReadback(plan.Levels, offByLocalZ));
        Assert.Contains("2F", wrong.Message, StringComparison.Ordinal);

        Dictionary<string, double> missing = new() { ["level:1F"] = AnchorTp };
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyLevelSharedElevationReadback(plan.Levels, missing));
    }

    private static void AssertLevelsLandOnTp(KanizuBootstrapSyncPlan plan, FakeVerticalFrame frame)
    {
        Assert.NotEmpty(plan.Levels);
        foreach (BootstrapLevelSyncItem item in plan.Levels)
        {
            double shared = frame.SharedElevationOf(item.InternalElevationMeters);
            Assert.True(
                Math.Abs(shared - item.ElevationTpMeters) <= 1e-9d,
                $"Level {item.Name}: planned internal {item.InternalElevationMeters:F4} m lands at {shared:F4} m T.P., manifest {item.ElevationTpMeters:F4} m.");
        }
    }

    private static BootstrapLevelSyncItem Level(KanizuBootstrapSyncPlan plan, string levelId) =>
        plan.Levels.Single(l => l.LevelId == levelId);

    private static KanizuBootstrapSyncOptions SyncOptions() => new() { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument };

    /// <summary>
    /// An adopted document whose persisted and live transforms both match <paramref name="frame"/>. Levels bound to
    /// the manifest IDs exist when <paramref name="levelInternal"/> returns an internal elevation for their T.P.
    /// </summary>
    private static KanizuBootstrapExistingDocumentState AdoptedDocument(FakeVerticalFrame frame, Func<double, double?> levelInternal)
    {
        KanizuBootstrapExistingDocumentState doc = new()
        {
            IsPopulatedDocument = true,
            IsGeoreferenced = true,
            ExistingStationUuid = StationUuid,
            ExistingStationId = "synthetic",
            ExistingStationName = "Synthetic Station",
            ExistingModelId = ModelId,
            ExistingProjectEpsg = 6677,
            ExistingVerticalDatumEpsg = 6695,
            AdoptedAnchor = new AdoptedBootstrapAnchorSnapshot
            {
                ProjectEpsg = 6677,
                VerticalDatumEpsg = 6695,
                AnchorRevision = 1,
                Latitude = 36.0d,
                Longitude = 139.833333333d,
                EastingMeters = frame.EastingM,
                NorthingMeters = frame.NorthingM,
                ElevationTpMeters = AnchorTp,
                TrueNorthAngleDeg = 0.0d,
            },
            PersistedTransform = frame.Sample(),
            LiveTransform = frame.Sample(),
        };

        long id = 100;
        foreach ((string levelId, string name, double tp) in new[] { ("level:1F", "1F", AnchorTp), ("level:2F", "2F", 14.0d) })
        {
            double? internalZ = levelInternal(tp);
            if (internalZ.HasValue)
            {
                doc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
                {
                    ElementId = id,
                    UniqueId = "uid-" + name,
                    Name = name,
                    InternalElevationMeters = internalZ.Value,
                    GisLevelId = levelId,
                    GisShortName = name,
                    GisOrdinal = name == "1F" ? 0 : 1,
                });
            }

            id++;
        }

        return doc;
    }

    private LoadedKanizuBootstrap Load(double anchorTp, int anchorRevision = 1, string modelId = "")
    {
        StringBuilder sb = new();
        sb.AppendLine("{");
        sb.AppendLine("  \"schema\": \"kanizu.revit-bootstrap\",");
        sb.AppendLine("  \"schemaVersion\": 1,");
        sb.AppendLine("  \"stationId\": \"synthetic\",");
        sb.AppendLine($"  \"stationUuid\": \"{StationUuid}\",");
        sb.AppendLine("  \"stationName\": \"Synthetic Station\",");
        sb.AppendLine($"  \"modelId\": \"{modelId}\",");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"anchorRevision\": {0},", anchorRevision));
        sb.AppendLine("  \"crs\": { \"projectEpsg\": 6677, \"verticalDatumEpsg\": 6695, \"combinedScaleFactor\": 0.9999, \"meridianConvergenceRad\": 0.0 },");
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "  \"anchor\": {{ \"latitude\": 36.0, \"longitude\": 139.833333333, \"eastingM\": 100.0, \"northingM\": 200.0, \"elevationTpM\": {0:R}, \"trueNorthAngleDeg\": 0.0 }},",
            anchorTp));
        sb.AppendLine("  \"levels\": [");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    {{ \"id\": \"level:1F\", \"name\": \"1F\", \"ordinal\": 0, \"elevationTpM\": {0:R}, \"gdb2dGeoJsonPath\": \"gdb-2d/1f.geojson\" }},", AnchorTp));
        sb.AppendLine("    { \"id\": \"level:2F\", \"name\": \"2F\", \"ordinal\": 1, \"elevationTpM\": 14.0, \"gdb2dGeoJsonPath\": \"gdb-2d/2f.geojson\" }");
        sb.AppendLine("  ],");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"siteMap\": {{ \"geoJsonPath\": \"site-map/site-map.geojson\", \"dxfFileName\": \"KNZ_Ref_SiteMap.dxf\", \"elevationTpM\": {0:R} }},", AnchorTp));
        sb.AppendLine("  \"handover\": { }");
        sb.AppendLine("}");
        return KanizuBootstrapManifestLoader.ParseAndValidate(sb.ToString(), _bundleDir, checkFilesExist: false);
    }
}
