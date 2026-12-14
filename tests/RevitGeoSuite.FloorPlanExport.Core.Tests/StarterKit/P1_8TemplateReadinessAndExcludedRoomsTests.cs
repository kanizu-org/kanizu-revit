using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.StarterKit;

/// <summary>
/// Synthetic regression tests for P1-8 template readiness &amp; excluded-room diagnostics:
/// - Explicit template seed resolution and Starter Kit vs. generic fallback classification.
/// - Refusal to report readiness from requested writes when actual post-commit readback is missing.
/// - Strict GUID-bound shared parameter readback (ProjectInfo + levels + 19 bindings).
/// - Expected loaded Starter Kit families (including column families such as KNZ_COL_Rect/Round).
/// - Real non-template GIS export FloorPlan views on every required level with GIS Export template.
/// - Actionable warnings for excluded rooms while preserving intentional view/clip/showcase filters.
/// - Preservation of SyncIntoOpenDocument authorizations and idempotent repeat.
/// </summary>
public sealed class P1_8TemplateReadinessAndExcludedRoomsTests : IDisposable
{
    private readonly string _tempRoot;

    public P1_8TemplateReadinessAndExcludedRoomsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "P1_8_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore best-effort temp cleanup failure.
        }
    }

    [Fact]
    public void TemplateSeedResolver_DistinguishesStarterKitFromGenericFallbackAcrossAllSources()
    {
        string starterRte = CreateDummyFile(Path.Combine(_tempRoot, "starter", "KanizuStationStarter.rte"));
        string defaultStarterRte = CreateDummyFile(Path.Combine(_tempRoot, "default-starter", "KanizuStationStarter.rte"));
        string genericDir = Path.Combine(_tempRoot, "revit-templates", "US Metric");
        string genericRte = CreateDummyFile(Path.Combine(genericDir, "DefaultMetric.rte"));
        string jaGenericRte = CreateDummyFile(Path.Combine(_tempRoot, "revit-templates", "Japan", "意匠(メートル単位).rte"));

        // 1. Explicit Starter Kit path
        ResolvedTemplateSeed explicitStarter = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: starterRte,
            rememberedStarterKitPath: null,
            defaultStarterKitPath: null,
            projectTemplatesDirectory: null,
            revitDefaultProjectTemplatePath: null,
            programDataTemplatesDirectory: null,
            preferJapanese: false);
        Assert.Equal(Path.GetFullPath(starterRte), explicitStarter.Path);
        Assert.Equal(TemplateSeedResolutionSource.ExplicitPath, explicitStarter.Source);
        Assert.Equal(TemplateSeedKind.StarterKit, explicitStarter.Kind);
        Assert.True(explicitStarter.IsStarterKit);
        Assert.False(explicitStarter.IsFallbackGeneric);

        // 2. Explicit generic metric template -> explicitly classified as GenericFallback
        ResolvedTemplateSeed explicitGeneric = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: genericRte,
            rememberedStarterKitPath: starterRte,
            defaultStarterKitPath: defaultStarterRte,
            projectTemplatesDirectory: null,
            revitDefaultProjectTemplatePath: null,
            programDataTemplatesDirectory: null,
            preferJapanese: false);
        Assert.Equal(Path.GetFullPath(genericRte), explicitGeneric.Path);
        Assert.Equal(TemplateSeedResolutionSource.ExplicitPath, explicitGeneric.Source);
        Assert.Equal(TemplateSeedKind.GenericFallback, explicitGeneric.Kind);
        Assert.True(explicitGeneric.IsFallbackGeneric);

        // 3. Remembered Starter Kit wins over default and generic fallback
        ResolvedTemplateSeed remembered = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: null,
            rememberedStarterKitPath: starterRte,
            defaultStarterKitPath: defaultStarterRte,
            projectTemplatesDirectory: Path.Combine(_tempRoot, "revit-templates"),
            revitDefaultProjectTemplatePath: jaGenericRte,
            programDataTemplatesDirectory: Path.Combine(_tempRoot, "revit-templates"),
            preferJapanese: false);
        Assert.Equal(Path.GetFullPath(starterRte), remembered.Path);
        Assert.Equal(TemplateSeedResolutionSource.RememberedStarterKit, remembered.Source);
        Assert.Equal(TemplateSeedKind.StarterKit, remembered.Kind);

        // 4. Default Starter Kit wins when remembered is absent
        ResolvedTemplateSeed defaultStarter = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: null,
            rememberedStarterKitPath: Path.Combine(_tempRoot, "missing.rte"),
            defaultStarterKitPath: defaultStarterRte,
            projectTemplatesDirectory: Path.Combine(_tempRoot, "revit-templates"),
            revitDefaultProjectTemplatePath: jaGenericRte,
            programDataTemplatesDirectory: null,
            preferJapanese: false);
        Assert.Equal(Path.GetFullPath(defaultStarterRte), defaultStarter.Path);
        Assert.Equal(TemplateSeedResolutionSource.DefaultStarterKit, defaultStarter.Source);
        Assert.Equal(TemplateSeedKind.StarterKit, defaultStarter.Kind);

        // 5. Configured templates directory fallback -> GenericFallback
        ResolvedTemplateSeed configuredDirFallback = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: null,
            rememberedStarterKitPath: null,
            defaultStarterKitPath: null,
            projectTemplatesDirectory: Path.Combine(_tempRoot, "revit-templates"),
            revitDefaultProjectTemplatePath: null,
            programDataTemplatesDirectory: null,
            preferJapanese: false);
        Assert.Equal(Path.GetFullPath(genericRte), configuredDirFallback.Path);
        Assert.Equal(TemplateSeedResolutionSource.ConfiguredTemplatesDirectory, configuredDirFallback.Source);
        Assert.Equal(TemplateSeedKind.GenericFallback, configuredDirFallback.Kind);
        Assert.True(configuredDirFallback.IsFallbackGeneric);

        // 6. Revit DefaultProjectTemplate fallback -> GenericFallback (Japanese metric)
        ResolvedTemplateSeed revitDefaultFallback = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: null,
            rememberedStarterKitPath: null,
            defaultStarterKitPath: null,
            projectTemplatesDirectory: null,
            revitDefaultProjectTemplatePath: jaGenericRte,
            programDataTemplatesDirectory: null,
            preferJapanese: true);
        Assert.Equal(Path.GetFullPath(jaGenericRte), revitDefaultFallback.Path);
        Assert.Equal(TemplateSeedResolutionSource.RevitDefaultProjectTemplate, revitDefaultFallback.Source);
        Assert.Equal(TemplateSeedKind.GenericFallback, revitDefaultFallback.Kind);
        Assert.Contains("fallback", revitDefaultFallback.DescribeEn(), StringComparison.OrdinalIgnoreCase);

        // 7. ProgramData templates fallback -> GenericFallback
        ResolvedTemplateSeed programDataFallback = TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: null,
            rememberedStarterKitPath: null,
            defaultStarterKitPath: null,
            projectTemplatesDirectory: null,
            revitDefaultProjectTemplatePath: null,
            programDataTemplatesDirectory: Path.Combine(_tempRoot, "revit-templates"),
            preferJapanese: false);
        Assert.Equal(Path.GetFullPath(genericRte), programDataFallback.Path);
        Assert.Equal(TemplateSeedResolutionSource.RevitProgramDataTemplates, programDataFallback.Source);
        Assert.Equal(TemplateSeedKind.GenericFallback, programDataFallback.Kind);
    }

    [Fact]
    public void TemplateSeedResolver_ClassifyOpenedSeed_CatchesSpoofedOrIncompleteTemplateBeforeStamping()
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        IReadOnlyList<string> requiredFamilies = TemplateSeedResolver.GetExpectedRequiredFamilyNames(spec);
        Assert.Equal(15, requiredFamilies.Count);
        Assert.Contains("KNZ_COL_Rect", requiredFamilies);
        Assert.Contains("KNZ_COL_Round", requiredFamilies);
        Assert.DoesNotContain("KNZ_POI_FacilityMarker", requiredFamilies);

        ResolvedTemplateSeed preliminary = new(
            path: @"C:\Templates\KanizuStationStarter.rte",
            kind: TemplateSeedKind.StarterKit,
            source: TemplateSeedResolutionSource.RememberedStarterKit);

        // Complete Starter Kit seed (pre-stamp gis_kit_version by GUID + all 15 required families)
        ResolvedTemplateSeed verifiedStarter = TemplateSeedResolver.ClassifyOpenedSeed(
            preliminary,
            createdFromTemplate: true,
            preStampKitVersionByGuid: "1.0.0",
            hasExportPlanViewTemplate: true,
            preloadedFamilyNames: requiredFamilies,
            expectedRequiredFamilyNames: requiredFamilies);
        Assert.Equal(TemplateSeedKind.StarterKit, verifiedStarter.Kind);
        Assert.True(verifiedStarter.IsStarterKit);
        Assert.Equal("1.0.0", verifiedStarter.SeedKitVersion);
        Assert.Equal(15, verifiedStarter.PreloadedStarterKitFamilyCount);
        Assert.Equal(15, verifiedStarter.ExpectedStarterKitFamilyCount);

        // Spoofed filename: named KanizuStationStarter.rte, but pre-stamp gis_kit_version missing -> GenericFallback!
        ResolvedTemplateSeed missingKitStamp = TemplateSeedResolver.ClassifyOpenedSeed(
            preliminary,
            createdFromTemplate: true,
            preStampKitVersionByGuid: null,
            hasExportPlanViewTemplate: true,
            preloadedFamilyNames: requiredFamilies,
            expectedRequiredFamilyNames: requiredFamilies);
        Assert.Equal(TemplateSeedKind.GenericFallback, missingKitStamp.Kind);
        Assert.True(missingKitStamp.IsFallbackGeneric);

        // Incomplete Starter Kit: stamped gis_kit_version, but missing required families -> GenericFallback!
        ResolvedTemplateSeed missingFamilies = TemplateSeedResolver.ClassifyOpenedSeed(
            preliminary,
            createdFromTemplate: true,
            preStampKitVersionByGuid: "1.0.0",
            hasExportPlanViewTemplate: true,
            preloadedFamilyNames: requiredFamilies.Where(f => f != "KNZ_COL_Rect").ToList(),
            expectedRequiredFamilyNames: requiredFamilies);
        Assert.Equal(TemplateSeedKind.GenericFallback, missingFamilies.Kind);
        Assert.Equal(14, missingFamilies.PreloadedStarterKitFamilyCount);
        Assert.Equal(15, missingFamilies.ExpectedStarterKitFamilyCount);

        // Open document -> OpenDocument
        ResolvedTemplateSeed openDoc = TemplateSeedResolver.ClassifyOpenedSeed(
            preliminary: null,
            createdFromTemplate: false,
            preStampKitVersionByGuid: null,
            hasExportPlanViewTemplate: false,
            preloadedFamilyNames: Array.Empty<string>(),
            expectedRequiredFamilyNames: requiredFamilies);
        Assert.Equal(TemplateSeedKind.OpenDocument, openDoc.Kind);
        Assert.Equal(TemplateSeedResolutionSource.None, openDoc.Source);
    }

    [Fact]
    public void EvaluatePostInitReadiness_NeverReportsReadyBasedOnRequestedWritesWhenReadbackIsMissing()
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "Yokohama",
                StationCode = "YKH",
                TemplatePath = "KanizuStationStarter.rte",
            },
            kitSpec: spec);
        Assert.True(plan.IsValid);

        // Zero post-commit readback supplied -> MUST NEVER report IsReady=true!
        ProjectInitializationReadinessSummary noReadback = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan,
            postInitSnapshot: null,
            actualLevels: null,
            actualKitVersion: null,
            standard: null,
            verificationSnapshot: null);

        Assert.False(noReadback.IsReady);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-MODELID" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-ROLE" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-KIT" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-STDVER" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-SHAREDPARAMS" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-LEVELIDS" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-VIEWGUARD" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-EXPORTVIEWS" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-FAMILIES" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-SEED" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(noReadback.Items, i => i.Code == "T9-POST-READINESS" && i.Status == ProjectInitializationCheckStatus.Fail);
    }

    [Fact]
    public void EvaluatePostInitReadiness_VerifiesGuidReadbackExpectedFamiliesRealExportViewsAndSeedKind()
    {
        GisToolStandard standard = GisToolStandard.LoadEmbedded();
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "Yokohama",
                StationCode = "YKH",
                TemplatePath = @"C:\StarterKit\KanizuStationStarter.rte",
                CreateExportPlanViews = true,
            },
            kitSpec: spec);

        (ReadinessCheckSnapshot snapshot, List<ExistingLevelIdentityEntry> actualLevels, PostInitVerificationSnapshot verification) =
            BuildFullyReadyPostInitState(plan, standard, spec);

        // Baseline: all actual post-commit readbacks verified -> Ready!
        ProjectInitializationReadinessSummary ready = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan,
            snapshot,
            actualLevels,
            plan.KitVersion,
            standard,
            verification);
        Assert.True(ready.IsReady, string.Join("; ", ready.Items.Where(i => i.Status == ProjectInitializationCheckStatus.Fail).Select(i => $"{i.Code}: {i.DetailEn}")));
        Assert.Equal(0, ready.FailCount);

        // Case 1: Generic fallback template seed -> MUST FAIL T9-POST-SEED
        verification.TemplateSeed = new ResolvedTemplateSeed(
            @"C:\Autodesk\Templates\DefaultMetric.rte",
            TemplateSeedKind.GenericFallback,
            TemplateSeedResolutionSource.RevitProgramDataTemplates,
            seedKitVersion: null,
            preloadedStarterKitFamilyCount: 0,
            expectedStarterKitFamilyCount: 15);
        ProjectInitializationReadinessSummary fallbackResult = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(fallbackResult.IsReady);
        Assert.Contains(fallbackResult.Items, i => i.Code == "T9-POST-SEED" && i.Status == ProjectInitializationCheckStatus.Fail);
        (_, _, verification) = BuildFullyReadyPostInitState(plan, standard, spec);

        // Case 2: ProjectInfo parameters present by name only (NOT by frozen GUID!) -> MUST FAIL
        verification.ProjectInfo!.HasKitVersionByGuid = false;
        verification.ProjectInfo.HasStandardVersionByGuid = false;
        verification.ProjectInfo.HasModelRoleByGuid = false;
        ProjectInitializationReadinessSummary wrongGuidProjectInfo = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(wrongGuidProjectInfo.IsReady);
        Assert.Contains(wrongGuidProjectInfo.Items, i => i.Code == "T9-POST-ROLE" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(wrongGuidProjectInfo.Items, i => i.Code == "T9-POST-KIT" && i.Status == ProjectInitializationCheckStatus.Fail);
        Assert.Contains(wrongGuidProjectInfo.Items, i => i.Code == "T9-POST-STDVER" && i.Status == ProjectInitializationCheckStatus.Fail);
        (snapshot, actualLevels, verification) = BuildFullyReadyPostInitState(plan, standard, spec);

        // Case 3: Legacy-named parameter bound with wrong GUID on CreateFromTemplate -> MUST FAIL T9-POST-SHAREDPARAMS
        snapshot.BoundParameters = snapshot.BoundParameters
            .Select(p => p.Name == GisSharedParameters.LevelId
                ? new BoundParameterInfo(p.Name, Guid.NewGuid(), p.Binding, p.Categories)
                : p)
            .ToList();
        ProjectInitializationReadinessSummary wrongLevelIdGuid = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(wrongLevelIdGuid.IsReady);
        Assert.Contains(wrongLevelIdGuid.Items, i => i.Code == "T9-POST-SHAREDPARAMS" && i.Status == ProjectInitializationCheckStatus.Fail);
        (snapshot, actualLevels, verification) = BuildFullyReadyPostInitState(plan, standard, spec);

        // Case 4: Planned level ordinal or short_name readback mismatch -> MUST FAIL T9-POST-LEVELIDS
        actualLevels[1] = new ExistingLevelIdentityEntry(
            actualLevels[1].ElementId,
            actualLevels[1].LevelName,
            actualLevels[1].LevelId,
            ordinal: null, // failed GUID readback!
            shortName: actualLevels[1].ShortName,
            elevationMeters: actualLevels[1].ElevationMeters);
        ProjectInitializationReadinessSummary missingOrdinal = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(missingOrdinal.IsReady);
        Assert.Contains(missingOrdinal.Items, i => i.Code == "T9-POST-LEVELIDS" && i.Status == ProjectInitializationCheckStatus.Fail);
        (snapshot, actualLevels, verification) = BuildFullyReadyPostInitState(plan, standard, spec);

        // Case 5: Missing required Starter Kit family (e.g., KNZ_COL_Rect & KNZ_FIX_TicketGateBank) -> MUST FAIL T9-POST-FAMILIES
        verification.LoadedFamilyNames = verification.LoadedFamilyNames
            .Where(name => name != "KNZ_COL_Rect" && name != "KNZ_FIX_TicketGateBank")
            .ToList();
        ProjectInitializationReadinessSummary missingFam = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(missingFam.IsReady);
        ProjectInitializationCheckItem famCheck = Assert.Single(missingFam.Items, i => i.Code == "T9-POST-FAMILIES");
        Assert.Equal(ProjectInitializationCheckStatus.Fail, famCheck.Status);
        Assert.Contains("KNZ_COL_Rect", famCheck.DetailEn, StringComparison.Ordinal);
        Assert.Contains("KNZ_FIX_TicketGateBank", famCheck.DetailEn, StringComparison.Ordinal);
        (snapshot, actualLevels, verification) = BuildFullyReadyPostInitState(plan, standard, spec);

        // Case 6: Missing real GIS export view on one required level (2F) -> MUST FAIL T9-POST-EXPORTVIEWS
        verification.ExportViews = verification.ExportViews
            .Where(v => !string.Equals(v.GenLevelName, "2F", StringComparison.OrdinalIgnoreCase))
            .ToList();
        ProjectInitializationReadinessSummary missingView = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(missingView.IsReady);
        ProjectInitializationCheckItem viewCheck = Assert.Single(missingView.Items, i => i.Code == "T9-POST-EXPORTVIEWS");
        Assert.Equal(ProjectInitializationCheckStatus.Fail, viewCheck.Status);
        Assert.Contains("2F", viewCheck.DetailEn, StringComparison.Ordinal);
        (snapshot, actualLevels, verification) = BuildFullyReadyPostInitState(plan, standard, spec);

        // Case 7: GIS export view exists on 2F, but is missing canonical "GIS Export" view template -> MUST FAIL T9-POST-EXPORTVIEWS
        verification.ExportViews = verification.ExportViews
            .Select(v => string.Equals(v.GenLevelName, "2F", StringComparison.OrdinalIgnoreCase)
                ? new ObservedGisExportViewInfo(v.ViewElementId, v.ViewName, v.GenLevelElementId, v.GenLevelName, isFloorPlan: true, isTemplate: false, appliedViewTemplateName: null)
                : v)
            .ToList();
        ProjectInitializationReadinessSummary untemplatedView = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(untemplatedView.IsReady);
        Assert.Contains(untemplatedView.Items, i => i.Code == "T9-POST-EXPORTVIEWS" && i.Status == ProjectInitializationCheckStatus.Fail);

        // Case 8: GIS export view is actually a template (IsTemplate=true) or AreaPlan (IsFloorPlan=false) -> MUST FAIL
        verification.ExportViews = verification.ExportViews
            .Select(v => string.Equals(v.GenLevelName, "2F", StringComparison.OrdinalIgnoreCase)
                ? new ObservedGisExportViewInfo(v.ViewElementId, v.ViewName, v.GenLevelElementId, v.GenLevelName, isFloorPlan: false, isTemplate: false, appliedViewTemplateName: TemplateStandardDefinitions.ExportPlanViewTemplateName)
                : v)
            .ToList();
        ProjectInitializationReadinessSummary nonFloorPlanView = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan, snapshot, actualLevels, plan.KitVersion, standard, verification);
        Assert.False(nonFloorPlanView.IsReady);
        Assert.Contains(nonFloorPlanView.Items, i => i.Code == "T9-POST-EXPORTVIEWS" && i.Status == ProjectInitializationCheckStatus.Fail);
    }

    [Fact]
    public void EvaluatePostInitReadiness_InitializeOpenDocumentWarnsOnMissingStarterKitFamiliesInsteadOfHardBlocking()
    {
        GisToolStandard standard = GisToolStandard.LoadEmbedded();
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        NewKanizuProjectPlan openPlan = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "ExistingStation",
                InitializationMode = NewKanizuProjectInitializationMode.InitializeOpenDocument,
            },
            kitSpec: spec);

        (ReadinessCheckSnapshot snapshot, List<ExistingLevelIdentityEntry> actualLevels, PostInitVerificationSnapshot verification) =
            BuildFullyReadyPostInitState(openPlan, standard, spec);
        verification.TemplateSeed = ResolvedTemplateSeed.ForOpenDocument();
        verification.LoadedFamilyNames = Array.Empty<string>();
        verification.RequireStrictGuidBindings = false;

        ProjectInitializationReadinessSummary result = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            openPlan, snapshot, actualLevels, openPlan.KitVersion, standard, verification);

        Assert.True(result.IsReady);
        Assert.Contains(result.Items, i => i.Code == "T9-POST-FAMILIES" && i.Status == ProjectInitializationCheckStatus.Warn);
        Assert.Contains(result.Items, i => i.Code == "T9-POST-SEED" && i.Status == ProjectInitializationCheckStatus.Pass);
    }

    [Fact]
    public void BootstrapPlanner_EnsureStarterKitInitializationSucceeded_RejectsGenericFallbackAndSurfacesSeedDetails()
    {
        ResolvedTemplateSeed genericSeed = new(
            @"C:\ProgramData\Autodesk\RVT 2027\Templates\US Metric\DefaultMetric.rte",
            TemplateSeedKind.GenericFallback,
            TemplateSeedResolutionSource.RevitProgramDataTemplates,
            seedKitVersion: null,
            preloadedStarterKitFamilyCount: 0,
            expectedStarterKitFamilyCount: 15);

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
                documentCreated: true,
                succeeded: true,
                mintedModelId: Guid.NewGuid().ToString("D"),
                postInitReadiness: null,
                warnings: null,
                resolvedTemplateSeed: genericSeed));

        Assert.Equal("BS-STARTER-INIT", ex.Code);
        Assert.Contains("DefaultMetric.rte", ex.Message, StringComparison.Ordinal);
        Assert.Contains("fallback", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BootstrapPlanner_VerifyFinalCreatedProjectReadiness_EnforcesGuidBindingsFamiliesAndExportViews()
    {
        GisToolStandard standard = GisToolStandard.LoadEmbedded();
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        IReadOnlyList<string> requiredFamilies = TemplateSeedResolver.GetExpectedRequiredFamilyNames(spec);

        List<BootstrapLevelSyncItem> levels = new()
        {
            new() { LevelId = "lvl-b1", Name = "B1F", Ordinal = -1 },
            new() { LevelId = "lvl-1f", Name = "1F", Ordinal = 0 },
        };
        List<PersistedBootstrapLevelBinding> bindings = new()
        {
            new() { ManifestLevelId = "lvl-b1", RevitLevelElementId = 101, RevitLevelUniqueId = "uid-b1" },
            new() { ManifestLevelId = "lvl-1f", RevitLevelElementId = 102, RevitLevelUniqueId = "uid-1f" },
        };
        List<BoundParameterInfo> boundParams = standard.Parameters
            .Select(p => new BoundParameterInfo(p.Name, p.Guid, p.Binding, p.Categories))
            .ToList();
        ObservedProjectInfoGuidReadback projectInfo = new()
        {
            HasModelRoleByGuid = true,
            ModelRole = ShowcaseExportGuard.AuthoringModelRole,
            HasKitVersionByGuid = true,
            KitVersion = spec.Header.KitVersion,
            HasStandardVersionByGuid = true,
            StandardVersion = spec.Header.GisStandardVersion.ToString(),
        };
        List<ObservedGisExportViewInfo> exportViews = new()
        {
            new(201, "GIS_B1F", 101, "B1F", isFloorPlan: true, isTemplate: false, TemplateStandardDefinitions.ExportPlanViewTemplateName),
            new(202, "GIS_1F", 102, "1F", isFloorPlan: true, isTemplate: false, TemplateStandardDefinitions.ExportPlanViewTemplateName),
        };

        // Fully valid created project passes
        KanizuBootstrapSyncPlanner.VerifyFinalCreatedProjectReadiness(
            levels, bindings, boundParams, projectInfo, requiredFamilies, exportViews, standard, spec);

        // Wrong GUID on a shared parameter binding -> throws (rolling back outer TransactionGroup)
        List<BoundParameterInfo> badBindings = boundParams
            .Select(p => p.Name == GisSharedParameters.GisKitVersion
                ? new BoundParameterInfo(p.Name, Guid.NewGuid(), p.Binding, p.Categories)
                : p)
            .ToList();
        InvalidOperationException bindingEx = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyFinalCreatedProjectReadiness(
                levels, bindings, badBindings, projectInfo, requiredFamilies, exportViews, standard, spec));
        Assert.Contains("gis_kit_version", bindingEx.Message, StringComparison.Ordinal);

        // Missing expected Starter Kit family -> throws
        InvalidOperationException familyEx = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyFinalCreatedProjectReadiness(
                levels,
                bindings,
                boundParams,
                projectInfo,
                requiredFamilies.Where(f => f != "KNZ_CIRC_Escalator").ToList(),
                exportViews,
                standard,
                spec));
        Assert.Contains("KNZ_CIRC_Escalator", familyEx.Message, StringComparison.Ordinal);

        // Missing real GIS export view on 1F -> throws
        InvalidOperationException viewEx = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyFinalCreatedProjectReadiness(
                levels,
                bindings,
                boundParams,
                projectInfo,
                requiredFamilies,
                exportViews.Where(v => v.GenLevelElementId != 102).ToList(),
                standard,
                spec));
        Assert.Contains("1F", viewEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BootstrapPlanner_PlanTemplate_ShowsPendingInspectionAndPreservesOpenDocIdempotency()
    {
        string bundleDir = Path.Combine(_tempRoot, "revit-bootstrap");
        Directory.CreateDirectory(bundleDir);
        string manifestPath = WriteMinimalBootstrapManifest(bundleDir);
        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.Load(manifestPath);

        string templatesDir = Path.Combine(_tempRoot, "generic-templates", "US Metric");
        string genericRte = CreateDummyFile(Path.Combine(templatesDir, "DefaultMetric.rte"));

        KanizuBootstrapSyncPlan createPlan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions
            {
                Mode = KanizuBootstrapSyncMode.CreateNewProject,
                ProjectTemplatesDirectory = Path.Combine(_tempRoot, "generic-templates"),
                IncludeSiteMapDxf = false,
                IncludeFloorGdbDxfs = false,
                IncludeContextBuildings3D = false,
                IncludeShellImport = false,
                IncludeVerticalImport = false,
            });

        Assert.Equal(Path.GetFullPath(genericRte), createPlan.TemplatePlan.ResolvedTemplatePath);
        Assert.Equal(TemplateSeedKind.Unknown, createPlan.TemplatePlan.SeedKind);
        Assert.Equal(TemplateSeedResolutionSource.ConfiguredTemplatesDirectory, createPlan.TemplatePlan.ResolutionSource);
        Assert.Contains(createPlan.Warnings, w => w.Contains("DefaultMetric.rte") && w.Contains("will verify"));

        // Existing open document idempotent repeat + authorization guard still preserved
        SampledSharedCoordinateTransformSnapshot liveTransform = new()
        {
            ActiveProjectLocationName = "Site",
            ActiveProjectLocationUniqueId = "site-uid-1",
            SiteLatitudeDeg = 35.681236,
            SiteLongitudeDeg = 139.767125,
            SurveyPointEastWestMeters = -6200.0,
            SurveyPointNorthSouthMeters = -35200.0,
            SurveyPointElevationMeters = 4.2,
            SurveyPointInternalElevationMeters = 0.0,
            TrueNorthAngleRadians = 0.0,
        };
        KanizuBootstrapExistingDocumentState existingDoc = new()
        {
            IsPopulatedDocument = true,
            IsGeoreferenced = true,
            ExistingProjectEpsg = 6677,
            ExistingStationUuid = "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4",
            ExistingStationId = "synthetic-station",
            ExistingStationName = "Synthetic Station",
            ExistingModelId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
            AdoptedAnchor = new AdoptedBootstrapAnchorSnapshot
            {
                ProjectEpsg = 6677,
                Latitude = 35.681236,
                Longitude = 139.767125,
                EastingMeters = -6200.0,
                NorthingMeters = -35200.0,
                ElevationTpMeters = 4.2,
                TrueNorthAngleDeg = 0.0,
            },
            PersistedTransform = liveTransform,
            LiveTransform = liveTransform,
            ExistingLevels = new List<ExistingBootstrapLevelSnapshot>
            {
                new()
                {
                    ElementId = 1001,
                    UniqueId = "lvl-uid-1f",
                    Name = "1F",
                    InternalElevationMeters = 0.0,
                    GisLevelId = "lvl-1f",
                    GisShortName = "1F",
                    GisOrdinal = 0,
                    FloorPlanViewId = 2001,
                    FloorPlanViewName = "1F",
                },
            },
            PersistedLevelBindings = new List<PersistedBootstrapLevelBinding>
            {
                new()
                {
                    ManifestLevelId = "lvl-1f",
                    RevitLevelElementId = 1001,
                    RevitLevelUniqueId = "lvl-uid-1f",
                    SyncKey = "lvl-1f",
                },
            },
        };

        KanizuBootstrapSyncPlan repeatPlan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions
            {
                Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
                IncludeSiteMapDxf = false,
                IncludeFloorGdbDxfs = false,
                IncludeContextBuildings3D = false,
                IncludeShellImport = false,
                IncludeVerticalImport = false,
            },
            existingDoc);

        Assert.Equal(BootstrapTemplateAction.UseExistingDocument, repeatPlan.TemplatePlan.Action);
        Assert.Equal(TemplateSeedKind.OpenDocument, repeatPlan.TemplatePlan.SeedKind);
        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, repeatPlan.CoordinatePlan.Action);
        BootstrapLevelSyncItem levelItem = Assert.Single(repeatPlan.Levels);
        Assert.Equal(BootstrapLevelAction.ReuseExistingLevel, levelItem.Action);
        Assert.False(levelItem.WriteGisLevelId);
        Assert.False(levelItem.WriteGisShortName);
        Assert.False(levelItem.WriteGisOrdinal);
    }

    [Fact]
    public void ExcludedRoomAnalyzer_ReportsActionableWarningsForEveryExclusionCauseAndPreservesIntentionalFilters()
    {
        RoomExclusionCandidate[] candidates =
        {
            // Collected normally -> zero diagnostics
            new(1, "101", "Concourse", isShowcase: false, isPlaced: true, areaSquareFeet: 500d, wasCollectedInView: true,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Showcase room -> intentionally excluded silently by showcase guard
            new(2, "999", "Showcase Room", isShowcase: true, isPlaced: true, areaSquareFeet: 100d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Unplaced / zero-area room
            new(3, "102", "Unenclosed Lobby", isShowcase: false, isPlaced: true, areaSquareFeet: 0d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Rooms category hidden
            new(4, "103", "Ticket Hall", isShowcase: false, isPlaced: true, areaSquareFeet: 200d, wasCollectedInView: false,
                isRoomsCategoryHidden: true, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Per-element hidden
            new(5, "104", "Back Office", isShowcase: false, isPlaced: true, areaSquareFeet: 120d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: true, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Hidden by view filter
            new(6, "105", "Restricted Room", isShowcase: false, isPlaced: true, areaSquareFeet: 150d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: true,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Phase mismatch
            new(7, "106", "Future Expansion", isShowcase: false, isPlaced: true, areaSquareFeet: 300d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: false, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Design option mismatch
            new(8, "107", "Option B Shop", isShowcase: false, isPlaced: true, areaSquareFeet: 90d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: false, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),

            // Workset hidden
            new(9, "108", "MEP Room", isShowcase: false, isPlaced: true, areaSquareFeet: 80d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: false, isLinkVisible: true, isInClipRegion: true),

            // Outside clip/crop region
            new(10, "109", "West Annex", isShowcase: false, isPlaced: true, areaSquareFeet: 250d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: false),

            // View range / other Revit view visibility
            new(11, "110", "Mezzanine Alcove", isShowcase: false, isPlaced: true, areaSquareFeet: 60d, wasCollectedInView: false,
                isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: true, isInClipRegion: true),
        };

        IReadOnlyList<ExcludedRoomDiagnostic> diagnostics = ExcludedRoomAnalyzer.ClassifyExcludedRooms(candidates);

        Assert.Equal(9, diagnostics.Count);
        Assert.DoesNotContain(diagnostics, d => d.ElementId == 1 || d.ElementId == 2);
        Assert.Contains(diagnostics, d => d.ElementId == 3 && d.Reason == RoomExclusionReason.UnplacedOrZeroArea);
        Assert.Contains(diagnostics, d => d.ElementId == 4 && d.Reason == RoomExclusionReason.RoomsCategoryHidden);
        Assert.Contains(diagnostics, d => d.ElementId == 5 && d.Reason == RoomExclusionReason.HiddenInView);
        Assert.Contains(diagnostics, d => d.ElementId == 6 && d.Reason == RoomExclusionReason.HiddenByViewFilter);
        Assert.Contains(diagnostics, d => d.ElementId == 7 && d.Reason == RoomExclusionReason.PhaseMismatch);
        Assert.Contains(diagnostics, d => d.ElementId == 8 && d.Reason == RoomExclusionReason.DesignOptionMismatch);
        Assert.Contains(diagnostics, d => d.ElementId == 9 && d.Reason == RoomExclusionReason.WorksetHidden);
        Assert.Contains(diagnostics, d => d.ElementId == 10 && d.Reason == RoomExclusionReason.OutsideClipRegion);
        Assert.Contains(diagnostics, d => d.ElementId == 11 && d.Reason == RoomExclusionReason.ViewVisibilityOrRange);

        IReadOnlyList<string> warnings = ExcludedRoomAnalyzer.FormatWarnings("GIS_1F", "1F", diagnostics);
        Assert.Equal(9, warnings.Count);
        Assert.Contains(warnings, w => w.IndexOf("102 Unenclosed Lobby", StringComparison.Ordinal) >= 0 && w.IndexOf("zero area", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.Contains(warnings, w => w.IndexOf("103 Ticket Hall", StringComparison.Ordinal) >= 0 && w.IndexOf("Rooms category is hidden", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.Contains(warnings, w => w.IndexOf("105 Restricted Room", StringComparison.Ordinal) >= 0 && w.IndexOf("view filter", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.Contains(warnings, w => w.IndexOf("109 West Annex", StringComparison.Ordinal) >= 0 && w.IndexOf("crop", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.All(warnings, w => Assert.Contains("GIS_1F", w, StringComparison.Ordinal));

        // Linked room excluded because link instance is hidden
        IReadOnlyList<ExcludedRoomDiagnostic> linkedDiagnostics = ExcludedRoomAnalyzer.ClassifyExcludedRooms(
            new[]
            {
                new RoomExclusionCandidate(20, "L1", "Linked Hall", isShowcase: false, isPlaced: true, areaSquareFeet: 400d, wasCollectedInView: false,
                    isRoomsCategoryHidden: false, isHiddenPerElement: false, isHiddenByViewFilter: false,
                    isPhaseVisible: true, isDesignOptionVisible: true, isWorksetVisible: true, isLinkVisible: false, isInClipRegion: true),
            },
            sourceDocumentName: "EastWing.rvt");
        ExcludedRoomDiagnostic linked = Assert.Single(linkedDiagnostics);
        Assert.Equal(RoomExclusionReason.LinkInstanceHidden, linked.Reason);
        IReadOnlyList<string> linkedWarnings = ExcludedRoomAnalyzer.FormatWarnings("GIS_1F", "1F", linkedDiagnostics);
        string linkedWarning = Assert.Single(linkedWarnings);
        Assert.Contains("EastWing.rvt", linkedWarning, StringComparison.Ordinal);
        Assert.Contains("L1 Linked Hall", linkedWarning, StringComparison.Ordinal);
    }

    private static (ReadinessCheckSnapshot Snapshot, List<ExistingLevelIdentityEntry> ActualLevels, PostInitVerificationSnapshot Verification)
        BuildFullyReadyPostInitState(NewKanizuProjectPlan plan, GisToolStandard standard, StarterKitSpec spec)
    {
        IReadOnlyList<string> requiredFamilies = TemplateSeedResolver.GetExpectedRequiredFamilyNames(spec);

        ReadinessCheckSnapshot snapshot = new()
        {
            DocumentTitle = $"{plan.StationName}.rvt",
            DocumentPath = $"{plan.StationName}.rvt",
            IsEmptyModel = false,
            StandardVersionText = plan.GisStandardVersion.ToString(),
            BoundParameters = standard.Parameters
                .Select(p => new BoundParameterInfo(p.Name, p.Guid, p.Binding, p.Categories))
                .ToList(),
            Materials = standard.Materials
                .Select((m, idx) => new MaterialInfo(idx + 1, m.Name, m.FillHex))
                .ToList(),
            FloorTypes = standard.FloorTypes
                .Select((ft, idx) => new FloorTypeInfo(idx + 100, ft.Name, ft.GisCategory, ft.GisRestriction ?? string.Empty, ft.Material))
                .ToList(),
            Levels = plan.Levels
                .Select((l, idx) => new LevelInfo(idx + 1000, l.Name, l.Ordinal, l.ShortName, hasFloors: false))
                .ToList(),
            Schedules = TemplateStandardDefinitions.QaSchedules
                .Select((s, idx) => new QaScheduleInfo(idx + 2000, s.Name, s.RequiredFields, s.CategoryName))
                .ToList(),
            ViewTemplateNames = new[] { "GIS Export", "GIS Working Plan", "GIS QA Plan", "GIS QA 3D", "Kanizu 3D Export" },
            ExportPlanTemplateIssues = Array.Empty<string>(),
            ExportViewHideFilterNames = Array.Empty<string>(),
            ProjectCrsEpsgCode = 6677,
            ProjectCrsName = "JGD2011 / Japan Plane Rectangular CS IX",
            IsGeoreferenceVerified = true,
            HostModelId = plan.ModelId,
            HostModelRole = ShowcaseExportGuard.AuthoringModelRole,
        };

        List<ExistingLevelIdentityEntry> actualLevels = plan.Levels
            .Select((l, idx) => new ExistingLevelIdentityEntry(idx + 1000, l.Name, l.LevelId, l.Ordinal, l.ShortName, l.ElevationMeters))
            .ToList();

        List<ObservedGisExportViewInfo> exportViews = plan.Levels
            .Select((l, idx) => new ObservedGisExportViewInfo(
                3000 + idx,
                l.ExportPlanViewName,
                1000 + idx,
                l.Name,
                isFloorPlan: true,
                isTemplate: false,
                appliedViewTemplateName: TemplateStandardDefinitions.ExportPlanViewTemplateName))
            .ToList();

        PostInitVerificationSnapshot verification = new()
        {
            TemplateSeed = new ResolvedTemplateSeed(
                plan.TemplatePath ?? @"C:\StarterKit\KanizuStationStarter.rte",
                TemplateSeedKind.StarterKit,
                TemplateSeedResolutionSource.ExplicitPath,
                seedKitVersion: plan.KitVersion,
                preloadedStarterKitFamilyCount: requiredFamilies.Count,
                expectedStarterKitFamilyCount: requiredFamilies.Count),
            ProjectInfo = new ObservedProjectInfoGuidReadback
            {
                HasModelRoleByGuid = true,
                ModelRole = plan.ModelRole,
                HasKitVersionByGuid = true,
                KitVersion = plan.KitVersion,
                HasStandardVersionByGuid = true,
                StandardVersion = plan.GisStandardVersion.ToString(),
            },
            LoadedFamilyNames = requiredFamilies.ToList(),
            ExportViews = exportViews,
            ExpectedRequiredFamilyNames = requiredFamilies,
            RequireStrictGuidBindings = plan.InitializationMode == NewKanizuProjectInitializationMode.CreateFromTemplate,
        };

        return (snapshot, actualLevels, verification);
    }

    private static string CreateDummyFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "synthetic-rte");
        return path;
    }

    private static string WriteMinimalBootstrapManifest(string bundleDir)
    {
        string path = Path.Combine(bundleDir, "kanizu-bootstrap.json");
        string json = """
        {
          "schema": "kanizu.revit-bootstrap",
          "schemaVersion": 1,
          "stationId": "synthetic-station",
          "stationUuid": "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4",
          "stationName": "Synthetic Station",
          "crs": {
            "projectEpsg": 6677
          },
          "anchor": {
            "latitude": 35.681236,
            "longitude": 139.767125,
            "eastingM": -6200.0,
            "northingM": -35200.0,
            "elevationTpM": 4.2,
            "trueNorthAngleDeg": 0.0
          },
          "levels": [
            {
              "id": "lvl-1f",
              "name": "1F",
              "ordinal": 0,
              "elevationTpM": 4.2
            }
          ]
        }
        """;
        File.WriteAllText(path, json);
        return path;
    }
}
