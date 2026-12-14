using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.StarterKit;

public sealed class T9NewKanizuProjectTests
{
    [Fact]
    public void Planner_ConsecutiveCallsAlwaysMintDistinctModelIdsAndLevelIds()
    {
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();
        NewKanizuProjectOptions options = new()
        {
            StationName = "Tokyo Station",
            StationCode = "TYO",
            BuildingSlug = "Main Concourse",
            EnableWorksharing = true,
            TemplatePath = "KanizuStationStarter.rte",
        };

        NewKanizuProjectPlan first = NewKanizuProjectPlanner.Plan(options, existingDocument: null, kitSpec: spec);
        NewKanizuProjectPlan second = NewKanizuProjectPlanner.Plan(options, existingDocument: null, kitSpec: spec);

        Assert.True(first.IsValid, string.Join("; ", first.Errors.Select(e => e.ToString())));
        Assert.True(second.IsValid, string.Join("; ", second.Errors.Select(e => e.ToString())));

        // Fresh RFC-4122 GUIDs, strictly distinct across runs (zero baked/shared identity).
        Assert.True(Guid.TryParse(first.ModelId, out Guid firstGuid));
        Assert.True(Guid.TryParse(second.ModelId, out Guid secondGuid));
        Assert.NotEqual(Guid.Empty, firstGuid);
        Assert.NotEqual(Guid.Empty, secondGuid);
        Assert.NotEqual(first.ModelId, second.ModelId, StringComparer.OrdinalIgnoreCase);

        // Default levels: B1F (-1, -4.5m), 1F (0, 0.0m), 2F (1, 4.5m)
        Assert.Equal(3, first.Levels.Count);
        Assert.Equal(new[] { "B1F", "1F", "2F" }, first.Levels.Select(l => l.Name).ToArray());
        Assert.Equal(new[] { -1, 0, 1 }, first.Levels.Select(l => l.Ordinal).ToArray());

        // Every level_id is unique within a plan and strictly distinct between consecutive calls.
        HashSet<string> allIds = new(StringComparer.OrdinalIgnoreCase) { first.ModelId, second.ModelId };
        foreach (PlannedKanizuLevel level in first.Levels.Concat(second.Levels))
        {
            Assert.True(Guid.TryParse(level.LevelId, out Guid lvlGuid));
            Assert.NotEqual(Guid.Empty, lvlGuid);
            Assert.True(allIds.Add(level.LevelId), $"Duplicate identity minted: {level.LevelId}");
        }

        // Canonical stamps on ProjectInformation
        Assert.Equal(ShowcaseExportGuard.AuthoringModelRole, first.ModelRole);
        Assert.Equal("authoring", first.ProjectInfoStamps[GisSharedParameters.GisModelRole]);
        Assert.Equal(spec.Header.KitVersion, first.ProjectInfoStamps[GisSharedParameters.GisKitVersion]);
        Assert.Equal("3", first.ProjectInfoStamps[GisSharedParameters.GisStandardVersion]);
        Assert.Equal("main-concourse", first.BuildingSlug);
        Assert.Equal("tyo-main-concourse", first.ProjectKey);

        // Per-level views planned cleanly (3 views x 3 levels = 9 views)
        Assert.Equal(9, first.PlannedViews.Count);
        Assert.Contains(first.PlannedViews, v => v.ViewName == "GIS_1F" && v.ViewTemplateName == "GIS Export");
        Assert.Contains(first.PlannedViews, v => v.ViewName == "WORK_1F" && v.ViewTemplateName == "GIS Working Plan");
        Assert.Contains(first.PlannedViews, v => v.ViewName == "GIS Area - 1F" && v.AreaSchemeName == "GIS Area");
    }

    [Theory]
    [InlineData("showcase", "T9-ROLE-001")]
    [InlineData("SHOWCASE", "T9-ROLE-001")]
    [InlineData("  Showcase  ", "T9-ROLE-001")]
    [InlineData("invalid_role", "T9-ROLE-002")]
    public void Planner_LocksModelRoleToAuthoringAndRejectsShowcaseOrInvalidRoles(string requestedRole, string expectedCode)
    {
        NewKanizuProjectOptions options = new()
        {
            StationName = "Shinjuku",
            ModelRole = requestedRole,
        };

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(options);

        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Code == expectedCode);
        Assert.False(plan.PreFlightReadiness.IsReady);
        Assert.Equal(ShowcaseExportGuard.AuthoringModelRole, plan.ModelRole);
    }

    [Fact]
    public void Planner_WorksharingEnabledCreatesFiveStandardWorksetsAndNonHidingQaFilters()
    {
        NewKanizuProjectOptions options = new()
        {
            StationName = "Shibuya",
            EnableWorksharing = true,
        };

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(options);

        Assert.True(plan.IsValid, string.Join("; ", plan.Errors.Select(e => e.ToString())));
        Assert.True(plan.WorksetPlan.EnableWorksharing);
        Assert.Equal(NewKanizuProjectPlanner.DefaultSharedLevelsWorksetName, plan.WorksetPlan.DefaultSharedLevelsWorksetName);
        Assert.Equal(KanizuWorksetSpec.GisAreasName, plan.WorksetPlan.DefaultActiveWorksetName);

        Assert.Equal(
            new[]
            {
                "KNZ_GIS_Areas",
                "KNZ_Circulation",
                "KNZ_Structure",
                "KNZ_Fixtures",
                "KNZ_Links",
            },
            plan.WorksetPlan.Worksets.Select(w => w.Name).ToArray());

        // Every workset MUST stay visible in GIS Export views (KZ-VIEW-004).
        Assert.All(plan.WorksetPlan.Worksets, w => Assert.True(w.VisibleInGisExportViews));

        // Workset filters MUST be visible=true and NEVER target canonical "GIS Export".
        Assert.Equal(5, plan.WorksetPlan.WorksetViewFilters.Count);
        Assert.All(plan.WorksetPlan.WorksetViewFilters, filter =>
        {
            Assert.True(filter.Visible);
            Assert.StartsWith("KNZ_WS_", filter.FilterName, StringComparison.Ordinal);
            Assert.DoesNotContain(TemplateStandardDefinitions.ExportPlanViewTemplateName, filter.TargetViewTemplateNames);
            Assert.Contains("GIS Working Plan", filter.TargetViewTemplateNames);
            Assert.Contains("GIS QA Plan", filter.TargetViewTemplateNames);
            Assert.Contains("GIS QA 3D", filter.TargetViewTemplateNames);
        });
    }

    [Fact]
    public void Planner_NonWorksharedFallbackProducesZeroWorksetsAndBilingualGuidance()
    {
        NewKanizuProjectOptions options = new()
        {
            StationName = "Ueno",
            EnableWorksharing = false,
        };

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(options);

        Assert.True(plan.IsValid);
        Assert.False(plan.WorksetPlan.EnableWorksharing);
        Assert.Empty(plan.WorksetPlan.Worksets);
        Assert.Empty(plan.WorksetPlan.WorksetViewFilters);
        Assert.Contains("zero worksets", plan.WorksetPlan.FallbackNoteEn, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ワークセット", plan.WorksetPlan.FallbackNoteJa, StringComparison.Ordinal);
        Assert.True(plan.ExpectedPostInitReadiness.IsReady);
    }

    [Fact]
    public void Planner_RejectsHiddenGisWorksetToProtectKzView004()
    {
        NewKanizuProjectOptions options = new()
        {
            StationName = "Shinagawa",
            EnableWorksharing = true,
            Worksets = new[]
            {
                new KanizuWorksetSpec(
                    "KNZ_GIS_Areas",
                    "Areas",
                    "エリア",
                    new[] { "OST_Floors" },
                    visibleInGisExportViews: false),
            },
        };

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(options);

        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Code == "T9-WS-003");
    }

    [Fact]
    public void Planner_ValidatesLevelsDuplicatesNonFiniteMissingOrdinalsAndMonotonicOrdering()
    {
        // Duplicate names
        NewKanizuProjectPlan dupName = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Ikebukuro",
            Levels = new[]
            {
                new NewKanizuLevelSpec("1F", 0, 0.0, "1F"),
                new NewKanizuLevelSpec("1f", 1, 4.5, "1F_alt"),
            },
        });
        Assert.False(dupName.IsValid);
        Assert.Contains(dupName.Errors, e => e.Code == "T9-LVL-003");

        // NaN and Infinity elevations (net48-safe IsFiniteDouble check)
        Assert.False(NewKanizuProjectPlanner.IsFiniteDouble(double.NaN));
        Assert.False(NewKanizuProjectPlanner.IsFiniteDouble(double.PositiveInfinity));
        Assert.False(NewKanizuProjectPlanner.IsFiniteDouble(double.NegativeInfinity));
        Assert.True(NewKanizuProjectPlanner.IsFiniteDouble(-12.5));

        NewKanizuProjectPlan nonFinite = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Ikebukuro",
            Levels = new[]
            {
                new NewKanizuLevelSpec("B1F", -1, double.NaN),
                new NewKanizuLevelSpec("1F", 0, double.PositiveInfinity),
                new NewKanizuLevelSpec("2F", 1, double.NegativeInfinity),
            },
        });
        Assert.False(nonFinite.IsValid);
        Assert.Equal(3, nonFinite.Errors.Count(e => e.Code == "T9-LVL-005"));

        // Missing ordinal
        NewKanizuProjectPlan missingOrdinal = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Ikebukuro",
            Levels = new[]
            {
                new NewKanizuLevelSpec("1F", ordinal: null, elevationMeters: 0.0),
            },
        });
        Assert.False(missingOrdinal.IsValid);
        Assert.Contains(missingOrdinal.Errors, e => e.Code == "T9-LVL-007");

        // Non-monotonic elevation (2F lower than 1F)
        NewKanizuProjectPlan invertedElev = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Ikebukuro",
            Levels = new[]
            {
                new NewKanizuLevelSpec("1F", 0, 4.0),
                new NewKanizuLevelSpec("2F", 1, 2.0),
            },
        });
        Assert.False(invertedElev.IsValid);
        Assert.Contains(invertedElev.Errors, e => e.Code == "T9-LVL-009");

        // Empty level list explicitly passed
        NewKanizuProjectPlan emptyLevels = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Ikebukuro",
            Levels = Array.Empty<NewKanizuLevelSpec>(),
        });
        Assert.False(emptyLevels.IsValid);
        Assert.Contains(emptyLevels.Errors, e => e.Code == "T9-LVL-001");

        // Deep negative basement ordinals (-3, -2, -1, 0, 1) sorted cleanly even when passed out of order!
        NewKanizuProjectPlan deepBasements = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Otemachi",
            Levels = new[]
            {
                new NewKanizuLevelSpec("2F", 1, 5.0, "2F"),
                new NewKanizuLevelSpec("B3F", -3, -15.5, "B3F"),
                new NewKanizuLevelSpec("1F", 0, 0.0, "1F"),
                new NewKanizuLevelSpec("B1F", -1, -5.0, "B1F"),
                new NewKanizuLevelSpec("B2F", -2, -10.2, "B2F"),
            },
        });
        Assert.True(deepBasements.IsValid, string.Join("; ", deepBasements.Errors.Select(e => e.ToString())));
        Assert.Equal(new[] { -3, -2, -1, 0, 1 }, deepBasements.Levels.Select(l => l.Ordinal).ToArray());
        Assert.Equal(new[] { "B3F", "B2F", "B1F", "1F", "2F" }, deepBasements.Levels.Select(l => l.Name).ToArray());
    }

    [Fact]
    public void StaleIdentityDetector_FlagsCopiedModelIdDuplicateLevelIdsAndRequiresExplicitClearOptIn()
    {
        string copiedModelId = "11111111-2222-4333-8444-555555555555";
        string dupLevelId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";

        StaleIdentitySnapshot copiedDoc = new()
        {
            DocumentTitle = "CopiedStation.rvt",
            ExistingModelId = copiedModelId,
            ExistingStationFolder = @"\\share\stations\old-station",
            ExistingModelRole = "authoring",
            KnownOtherProjectModelIds = new[] { copiedModelId },
            ExistingLevels = new[]
            {
                new ExistingLevelIdentityEntry(101, "1F", dupLevelId, 0, "1F", 0.0),
                new ExistingLevelIdentityEntry(102, "2F", dupLevelId, 1, "2F", 4.5),
            },
            ElementsWithIdentityCount = 42,
            ElementsWithIdentitySample = new long[] { 1001, 1002 },
        };

        StaleIdentityReport report = NewKanizuProjectPlanner.InspectStaleIdentity(copiedDoc);
        Assert.True(report.HasStaleIdentity);
        Assert.True(report.HasCopiedModelIdCollision);
        Assert.True(report.HasDuplicateLevelIds);
        Assert.False(report.IsShowcaseModel);
        Assert.Contains(report.Findings, f => f.Kind == StaleIdentityIssueKind.CopiedModelIdCollision);
        Assert.Contains(report.Findings, f => f.Kind == StaleIdentityIssueKind.DuplicateLevelId);
        Assert.Contains(report.Findings, f => f.Kind == StaleIdentityIssueKind.ExistingStationFolder);
        Assert.Contains(report.Findings, f => f.Kind == StaleIdentityIssueKind.ExistingElementIdentity);

        // Without ClearStaleIdentity = true, planner blocks initialization!
        NewKanizuProjectPlan blocked = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "Akihabara",
                InitializationMode = NewKanizuProjectInitializationMode.InitializeOpenDocument,
                ClearStaleIdentity = false,
            },
            existingDocument: copiedDoc);
        Assert.False(blocked.IsValid);
        Assert.Contains(blocked.Errors, e => e.Code == "T9-STALE-001");
        Assert.False(blocked.ShouldClearStaleIdentity);

        // With explicit ClearStaleIdentity = true, planner succeeds, marks ShouldClearStaleIdentity = true,
        // and guarantees the newly minted ModelId and level_ids never match any stale ID!
        NewKanizuProjectPlan cleared = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "Akihabara",
                InitializationMode = NewKanizuProjectInitializationMode.InitializeOpenDocument,
                ClearStaleIdentity = true,
            },
            existingDocument: copiedDoc);
        Assert.True(cleared.IsValid, string.Join("; ", cleared.Errors.Select(e => e.ToString())));
        Assert.True(cleared.ShouldClearStaleIdentity);
        Assert.NotEqual(copiedModelId, cleared.ModelId, StringComparer.OrdinalIgnoreCase);
        Assert.All(cleared.Levels, l => Assert.NotEqual(dupLevelId, l.LevelId, StringComparer.OrdinalIgnoreCase));

        // Showcase document MUST always be blocked even with ClearStaleIdentity = true!
        StaleIdentitySnapshot showcaseDoc = new()
        {
            DocumentTitle = "Tokyo_GIS_Showcase.rvt",
            ExistingModelRole = ShowcaseExportGuard.ShowcaseModelRole,
        };
        NewKanizuProjectPlan blockedShowcase = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "Tokyo",
                InitializationMode = NewKanizuProjectInitializationMode.InitializeOpenDocument,
                ClearStaleIdentity = true,
            },
            existingDocument: showcaseDoc);
        Assert.False(blockedShowcase.IsValid);
        Assert.Contains(blockedShowcase.Errors, e => e.Code == "T9-STALE-SHOWCASE");
    }

    [Fact]
    public void Planner_ValidatesFederationModesAndRejectsSpokeWithoutHubModelId()
    {
        NewKanizuProjectPlan invalidSpoke = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Tokyo East Wing",
            FederationMode = KanizuFederationMode.Spoke,
            HubModelId = null,
        });
        Assert.False(invalidSpoke.IsValid);
        Assert.Contains(invalidSpoke.Errors, e => e.Code == "T9-FED-001");

        string hubId = "99999999-8888-4777-8666-555555555555";
        NewKanizuProjectPlan validSpoke = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Tokyo East Wing",
            FederationMode = KanizuFederationMode.Spoke,
            HubModelId = hubId,
        });
        Assert.True(validSpoke.IsValid, string.Join("; ", validSpoke.Errors.Select(e => e.ToString())));
        Assert.Equal(KanizuFederationMode.Spoke, validSpoke.FederationMode);
        Assert.Equal(hubId, validSpoke.HubModelId);
        Assert.NotEqual(hubId, validSpoke.ModelId, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluatePostInitReadiness_IntegratesWithTemplateReadinessCheckAndVerifiesAllInvariants()
    {
        GisToolStandard standard = GisToolStandard.LoadEmbedded();
        StarterKitSpec spec = StarterKitSpecLoaderTests.LoadShippedSpec();

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(
            new NewKanizuProjectOptions
            {
                StationName = "Yokohama",
                StationCode = "YKH",
                EnableWorksharing = true,
            },
            kitSpec: spec);
        Assert.True(plan.IsValid);

        // Simulate a freshly initialized Starter Kit project snapshot (pre-georef or post-georef)
        ReadinessCheckSnapshot snapshot = new()
        {
            DocumentTitle = "Yokohama.rvt",
            DocumentPath = "Yokohama.rvt",
            IsEmptyModel = false,
            StandardVersionText = "3",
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

        IReadOnlyList<string> requiredFamilies = TemplateSeedResolver.GetExpectedRequiredFamilyNames(spec);
        PostInitVerificationSnapshot verification = new()
        {
            TemplateSeed = new ResolvedTemplateSeed(
                "KanizuStationStarter.rte",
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
            ExportViews = plan.Levels
                .Select((l, idx) => new ObservedGisExportViewInfo(
                    3000 + idx,
                    l.ExportPlanViewName,
                    1000 + idx,
                    l.Name,
                    isFloorPlan: true,
                    isTemplate: false,
                    appliedViewTemplateName: TemplateStandardDefinitions.ExportPlanViewTemplateName))
                .ToList(),
            ExpectedRequiredFamilyNames = requiredFamilies,
            RequireStrictGuidBindings = true,
        };

        ProjectInitializationReadinessSummary postInit = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan,
            snapshot,
            actualLevels,
            plan.KitVersion,
            standard,
            verification,
            spec);

        Assert.True(postInit.IsReady);
        Assert.Equal(0, postInit.FailCount);
        Assert.NotNull(postInit.TemplateReadinessReport);
        Assert.True(postInit.TemplateReadinessReport!.IsReady);
        Assert.Equal(100, postInit.TemplateReadinessReport.ScorePercent);

        // If a hide filter were somehow present on GIS Export, post-init readiness MUST fail!
        snapshot.ExportViewHideFilterNames = new[] { "BadHideFilter" };
        ProjectInitializationReadinessSummary failedGuard = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan,
            snapshot,
            actualLevels,
            plan.KitVersion,
            standard,
            verification,
            spec);
        Assert.False(failedGuard.IsReady);
        Assert.Contains(failedGuard.Items, i => i.Code == "T9-POST-VIEWGUARD" && i.Status == ProjectInitializationCheckStatus.Fail);
    }

    [Fact]
    public void BilingualStringsOptionsJsonAndDialogLevelParser_WorkCleanlyInEnglishAndJapanese()
    {
        NewKanizuProjectOptions options = new()
        {
            StationName = "東京駅",
            StationCode = "TYO",
            BuildingSlug = "marunouchi",
            FederationMode = KanizuFederationMode.Hub,
            EnableWorksharing = true,
            TemplatePath = "KanizuStationStarter.rte",
            Language = NewKanizuProjectLanguage.Japanese,
        };

        NewKanizuProjectOptions roundTripped = NewKanizuProjectOptions.FromJson(options.ToJson());
        Assert.Equal("東京駅", roundTripped.StationName);
        Assert.Equal("TYO", roundTripped.StationCode);
        Assert.Equal("marunouchi", roundTripped.BuildingSlug);
        Assert.Equal(KanizuFederationMode.Hub, roundTripped.FederationMode);
        Assert.True(roundTripped.EnableWorksharing);
        Assert.Equal(NewKanizuProjectLanguage.Japanese, roundTripped.Language);

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(roundTripped);
        Assert.True(plan.IsValid);
        Assert.Contains("New Kanizu Project Plan", plan.SummaryEn, StringComparison.Ordinal);
        Assert.Contains("新規 Kanizu プロジェクト計画", plan.SummaryJa, StringComparison.Ordinal);
        Assert.Contains(plan.ModelId, plan.SummaryEn, StringComparison.Ordinal);
        Assert.Contains(plan.ModelId, plan.SummaryJa, StringComparison.Ordinal);
        Assert.Contains("kanizu.new-project-plan", plan.ToCanonicalJson(), StringComparison.Ordinal);

        // Bilingual UI strings present in both EN and JA
        Assert.NotEqual(
            NewKanizuProjectStrings.CommandTitle(NewKanizuProjectLanguage.English),
            NewKanizuProjectStrings.CommandTitle(NewKanizuProjectLanguage.Japanese));
        Assert.Contains("ModelId", NewKanizuProjectStrings.DialogSubtitle(NewKanizuProjectLanguage.English), StringComparison.Ordinal);
        Assert.Contains("ModelId", NewKanizuProjectStrings.DialogSubtitle(NewKanizuProjectLanguage.Japanese), StringComparison.Ordinal);

        // Completion body formatting
        string completionEn = NewKanizuProjectStrings.FormatCompletionDialogBody(
            NewKanizuProjectLanguage.English,
            plan.ModelId,
            plan.KitVersion,
            plan.GisStandardVersion,
            plan.Levels.Select(l => (l.Name, l.Ordinal, l.ElevationMeters, l.LevelId)).ToList(),
            plan.WorksetPlan.Worksets.Select(w => w.Name).ToList(),
            plan.PlannedViews.Select(v => v.ViewName).ToList(),
            postInitReady: true,
            warnings: Array.Empty<string>());
        string completionJa = NewKanizuProjectStrings.FormatCompletionDialogBody(
            NewKanizuProjectLanguage.Japanese,
            plan.ModelId,
            plan.KitVersion,
            plan.GisStandardVersion,
            plan.Levels.Select(l => (l.Name, l.Ordinal, l.ElevationMeters, l.LevelId)).ToList(),
            plan.WorksetPlan.Worksets.Select(w => w.Name).ToList(),
            plan.PlannedViews.Select(v => v.ViewName).ToList(),
            postInitReady: true,
            warnings: Array.Empty<string>());
        Assert.Contains("READY", completionEn, StringComparison.Ordinal);
        Assert.Contains("合格 (READY)", completionJa, StringComparison.Ordinal);

        // Dialog level editor parser round-trip
        string formatted = NewKanizuProjectPlanner.FormatLevelsText(NewKanizuProjectOptions.DefaultLevels);
        Assert.True(NewKanizuProjectPlanner.TryParseLevelsText(formatted, NewKanizuProjectLanguage.English, out List<NewKanizuLevelSpec> parsed, out string? error));
        Assert.Null(error);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(-1, parsed[0].Ordinal);
        Assert.Equal(-4.5, parsed[0].ElevationMeters, precision: 3);

        // Invalid editor input returns localized error
        Assert.False(NewKanizuProjectPlanner.TryParseLevelsText("1F, notAnInt, 0.0", NewKanizuProjectLanguage.Japanese, out _, out string? jaError));
        Assert.Contains("整数", jaError!, StringComparison.Ordinal);

        // Federation persistence note explains gis-model.json cleanly in EN and JA
        Assert.Contains("gis-model.json", NewKanizuProjectStrings.FederationPersistenceNote(NewKanizuProjectLanguage.English), StringComparison.Ordinal);
        Assert.Contains("gis-model.json", NewKanizuProjectStrings.FederationPersistenceNote(NewKanizuProjectLanguage.Japanese), StringComparison.Ordinal);
        Assert.Contains("gis-model.json", plan.SummaryEn, StringComparison.Ordinal);
        Assert.Contains("gis-model.json", plan.SummaryJa, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1F:Main", ':')]
    [InlineData("1F\\East", '\\')]
    [InlineData("Level{1}", '{')]
    [InlineData("Level[1]", '[')]
    [InlineData("1F|2F", '|')]
    [InlineData("1F;A", ';')]
    [InlineData("1F<A>", '<')]
    [InlineData("1F?", '?')]
    [InlineData("1F`", '`')]
    [InlineData("1F~", '~')]
    [InlineData("1F\tTab", '\t')]
    public void Planner_RejectsRevitForbiddenCharactersInLevelNames(string badLevelName, char expectedChar)
    {
        Assert.True(NewKanizuProjectPlanner.TryFindForbiddenRevitNameChar(badLevelName, out char actual));
        Assert.Equal(expectedChar, actual);

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Tokyo",
            Levels = new[]
            {
                new NewKanizuLevelSpec(badLevelName, 0, 0.0, "1F"),
            },
        });

        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Code == "T9-LVL-010");
    }

    [Fact]
    public void PlanLevelReconciliation_ReusesTemplateSeedLevelsAndDeletesLeftoversOnFreshTemplate()
    {
        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Tokyo",
            // Default levels: B1F (-4.5m), 1F (0.0m), 2F (4.5m)
        });
        Assert.True(plan.IsValid);

        // Typical Autodesk metric .rte seed: Level 1 at 0.0m, Level 2 at 4.0m (no ordinal/short_name)
        ExistingLevelCandidate[] metricSeed =
        {
            new(10, "Level 1", 0.0, hasOrdinal: false, hasShortName: false),
            new(11, "Level 2", 4.0 / 0.3048, hasOrdinal: false, hasShortName: false),
        };

        LevelReconciliationPlan fromTemplate = NewKanizuProjectPlanner.PlanLevelReconciliation(
            plan.Levels,
            metricSeed,
            createdFromTemplate: true);

        // Level 1 matches 1F by elevation (0.0m); Level 2 is reused for B1F (or remaining unmatched) instead of orphaned!
        Assert.Equal(3, fromTemplate.Actions.Count);
        Assert.Equal(2, fromTemplate.Actions.Count(a => a.ReusedExistingLevelId.HasValue));
        Assert.Equal(1, fromTemplate.Actions.Count(a => a.CreateNew));
        Assert.Empty(fromTemplate.UnclaimedSeedLevelIdsToDelete);
        Assert.Empty(fromTemplate.UnclaimedLevelsMissingMetadata);

        // If a template has MORE seed levels than requested (e.g., 3 seed levels for a 1-level project),
        // leftover unreferenced seed levels are scheduled for deletion.
        NewKanizuProjectPlan singleLevelPlan = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "SmallStation",
            Levels = new[] { new NewKanizuLevelSpec("1F", 0, 0.0, "1F") },
        });
        ExistingLevelCandidate[] threeSeeds =
        {
            new(10, "Level 1", 0.0, hasOrdinal: false, hasShortName: false),
            new(11, "Level 2", 4.0 / 0.3048, hasOrdinal: false, hasShortName: false),
            new(12, "Level 3", 8.0 / 0.3048, hasOrdinal: false, hasShortName: false),
        };
        LevelReconciliationPlan trimPlan = NewKanizuProjectPlanner.PlanLevelReconciliation(
            singleLevelPlan.Levels,
            threeSeeds,
            createdFromTemplate: true);
        Assert.Equal(new long[] { 11, 12 }, trimPlan.UnclaimedSeedLevelIdsToDelete.ToArray());

        // On an already-open document (createdFromTemplate: false), unclaimed levels are NEVER deleted
        // and any lacking ordinal/short_name are flagged in UnclaimedLevelsMissingMetadata.
        LevelReconciliationPlan openDocPlan = NewKanizuProjectPlanner.PlanLevelReconciliation(
            plan.Levels,
            metricSeed,
            createdFromTemplate: false);
        Assert.Empty(openDocPlan.UnclaimedSeedLevelIdsToDelete);
        ExistingLevelCandidate missing = Assert.Single(openDocPlan.UnclaimedLevelsMissingMetadata);
        Assert.Equal(11, missing.ElementId);
        Assert.Equal("Level 2", missing.Name);
    }

    [Fact]
    public void FilterWorksetFilterableCategories_DropsUnfilterableCategoriesLikeRvtLinksCleanly()
    {
        const long ostFloors = -2000032;
        const long ostRooms = -2000160;
        const long ostRvtLinks = -2001352;
        const long ostGrids = -2000220;

        long[] allFilterable = { ostFloors, ostRooms, ostGrids }; // OST_RvtLinks not filterable
        HashSet<long> supportsPartition = new() { ostFloors, ostGrids }; // OST_Rooms lacks ELEM_PARTITION_PARAM

        // KNZ_Links (OST_RvtLinks only) -> returns empty cleanly without throwing
        IReadOnlyList<long> linksResult = NewKanizuProjectPlanner.FilterWorksetFilterableCategories(
            new[] { ostRvtLinks },
            allFilterable,
            supportsPartition.Contains);
        Assert.Empty(linksResult);

        // Mixed categories -> retains only filterable categories supporting ELEM_PARTITION_PARAM (deduplicated)
        IReadOnlyList<long> mixedResult = NewKanizuProjectPlanner.FilterWorksetFilterableCategories(
            new[] { ostFloors, ostRooms, ostRvtLinks, ostGrids, ostFloors },
            allFilterable,
            supportsPartition.Contains);
        Assert.Equal(new[] { ostFloors, ostGrids }, mixedResult.ToArray());
    }

    [Fact]
    public void ValidateHeadlessOptions_RequiresSaveAsRvtPathForTemplateModeAndActiveDocForOpenDocMode()
    {
        NewKanizuProjectOptions missingSavePath = new()
        {
            StationName = "Tokyo",
            InitializationMode = NewKanizuProjectInitializationMode.CreateFromTemplate,
            TemplatePath = "KanizuStationStarter.rte",
            SaveAsRvtPath = null,
        };
        Assert.Throws<ArgumentException>(() => NewKanizuProjectPlanner.ValidateHeadlessOptions(missingSavePath, hasActiveDocument: false));

        missingSavePath.SaveAsRvtPath = "Tokyo.rvt";
        NewKanizuProjectPlanner.ValidateHeadlessOptions(missingSavePath, hasActiveDocument: false);

        NewKanizuProjectOptions openDocMode = new()
        {
            StationName = "Tokyo",
            InitializationMode = NewKanizuProjectInitializationMode.InitializeOpenDocument,
        };
        Assert.Throws<InvalidOperationException>(() => NewKanizuProjectPlanner.ValidateHeadlessOptions(openDocMode, hasActiveDocument: false));
        NewKanizuProjectPlanner.ValidateHeadlessOptions(openDocMode, hasActiveDocument: true);
    }

    [Fact]
    public void EvaluatePostInitReadiness_CatchesMissingOrDuplicatePersistedLevelIds()
    {
        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(new NewKanizuProjectOptions
        {
            StationName = "Shinagawa",
        });
        Assert.True(plan.IsValid);

        // Simulate persisted Revit levels where one level failed to persist its level_id
        ExistingLevelIdentityEntry[] missingPersisted =
        {
            new(1, "B1F", plan.Levels[0].LevelId, -1, "B1F", -4.5),
            new(2, "1F", string.Empty, 0, "1F", 0.0),
            new(3, "2F", plan.Levels[2].LevelId, 1, "2F", 4.5),
        };
        ProjectInitializationReadinessSummary missingResult = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan,
            postInitSnapshot: null,
            actualLevels: missingPersisted,
            actualKitVersion: plan.KitVersion);
        Assert.False(missingResult.IsReady);
        Assert.Contains(missingResult.Items, i => i.Code == "T9-POST-LEVELIDS" && i.Status == ProjectInitializationCheckStatus.Fail);

        // Simulate an extra unclaimed level carrying a duplicate level_id
        ExistingLevelIdentityEntry[] duplicatePersisted =
        {
            new(1, "B1F", plan.Levels[0].LevelId, -1, "B1F", -4.5),
            new(2, "1F", plan.Levels[1].LevelId, 0, "1F", 0.0),
            new(3, "2F", plan.Levels[2].LevelId, 1, "2F", 4.5),
            new(4, "Extra", plan.Levels[1].LevelId, 2, "EX", 9.0),
        };
        ProjectInitializationReadinessSummary dupResult = NewKanizuProjectPlanner.EvaluatePostInitReadiness(
            plan,
            postInitSnapshot: null,
            actualLevels: duplicatePersisted,
            actualKitVersion: plan.KitVersion);
        Assert.False(dupResult.IsReady);
        Assert.Contains(dupResult.Items, i => i.Code == "T9-POST-LEVELIDS" && i.Status == ProjectInitializationCheckStatus.Fail);
    }

    [Theory]
    [InlineData(1920, 1040, 660, 820, 560, 480, 936)] // 1080p @ 100% DPI: full default form fits without scrolling
    [InlineData(1536, 832, 660, 748, 560, 480, 748)]  // 1080p @ 125% DPI: clamped to 90% work area height
    [InlineData(1280, 693.33, 660, 623, 560, 480, 623)] // 1080p @ 150% DPI: clamped to 90% work area height
    [InlineData(800, 500, 660, 450, 560, 450, 450)]   // Compact display: MinHeight never exceeds MaxHeight
    [InlineData(500, 600, 475, 540, 475, 480, 540)]   // Narrow display: MinWidth never exceeds MaxWidth
    public void DialogMetrics_ClampsToWorkAreaAcrossDpiScales(
        double workAreaWidth,
        double workAreaHeight,
        double expectedWidth,
        double expectedHeight,
        double expectedMinWidth,
        double expectedMinHeight,
        double expectedMaxHeight)
    {
        NewKanizuProjectDialogMetrics metrics = NewKanizuProjectDialogMetrics.ComputeForWorkArea(
            workAreaWidth,
            workAreaHeight);

        Assert.Equal(expectedWidth, metrics.Width);
        Assert.Equal(expectedHeight, metrics.Height);
        Assert.Equal(expectedMinWidth, metrics.MinWidth);
        Assert.Equal(expectedMinHeight, metrics.MinHeight);
        Assert.Equal(expectedMaxHeight, metrics.MaxHeight);
        Assert.True(metrics.MinHeight <= metrics.Height && metrics.Height <= metrics.MaxHeight);
        Assert.True(metrics.MinWidth <= metrics.Width && metrics.Width <= metrics.MaxWidth);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-100, -100)]
    [InlineData(double.NaN, double.PositiveInfinity)]
    public void DialogMetrics_FallsBackSafelyWhenWorkAreaIsUnavailable(double workAreaWidth, double workAreaHeight)
    {
        NewKanizuProjectDialogMetrics metrics = NewKanizuProjectDialogMetrics.ComputeForWorkArea(
            workAreaWidth,
            workAreaHeight);

        Assert.Equal(NewKanizuProjectDialogMetrics.PreferredWidth, metrics.Width);
        Assert.Equal(NewKanizuProjectDialogMetrics.PreferredHeight, metrics.Height);
        Assert.Equal(NewKanizuProjectDialogMetrics.PreferredMinWidth, metrics.MinWidth);
        Assert.Equal(NewKanizuProjectDialogMetrics.PreferredMinHeight, metrics.MinHeight);
        Assert.Equal(NewKanizuProjectDialogMetrics.PreferredHeight, metrics.MaxHeight);
        Assert.True(metrics.MinHeight <= metrics.Height && metrics.Height <= metrics.MaxHeight);
    }

    [Theory]
    [InlineData(1920, 1040, false, 640, 540, 520, 380, 884)] // 1080p @ 100% DPI without warnings (85% of 1040 = 884)
    [InlineData(1920, 1040, true, 640, 640, 520, 380, 884)]  // 1080p @ 100% DPI with warnings
    [InlineData(1280, 693.33, true, 640, 589, 520, 380, 589)] // 1080p @ 150% DPI clamped to 85% work area height
    [InlineData(800, 400, true, 640, 340, 520, 340, 340)]    // Compact display: MinHeight <= MaxHeight
    public void ResultDialogMetrics_ClampsTo85PercentWorkArea(
        double workAreaWidth,
        double workAreaHeight,
        bool hasWarnings,
        double expectedWidth,
        double expectedHeight,
        double expectedMinWidth,
        double expectedMinHeight,
        double expectedMaxHeight)
    {
        NewKanizuProjectDialogMetrics metrics = NewKanizuProjectDialogMetrics.ComputeResultDialogForWorkArea(
            workAreaWidth,
            workAreaHeight,
            hasWarnings);

        Assert.Equal(expectedWidth, metrics.Width);
        Assert.Equal(expectedHeight, metrics.Height);
        Assert.Equal(expectedMinWidth, metrics.MinWidth);
        Assert.Equal(expectedMinHeight, metrics.MinHeight);
        Assert.Equal(expectedMaxHeight, metrics.MaxHeight);
        Assert.True(metrics.MinHeight <= metrics.Height && metrics.Height <= metrics.MaxHeight);
        Assert.True(metrics.MinWidth <= metrics.Width && metrics.Width <= metrics.MaxWidth);
    }

    [Fact]
    public void ResultDialogStrings_ProvideCleanBilingualLabels()
    {
        Assert.Equal("READY", NewKanizuProjectStrings.ResultStatusPillLabel(NewKanizuProjectLanguage.English, isReady: true));
        Assert.Equal("NEEDS ATTENTION", NewKanizuProjectStrings.ResultStatusPillLabel(NewKanizuProjectLanguage.English, isReady: false));
        Assert.Equal("合格 (READY)", NewKanizuProjectStrings.ResultStatusPillLabel(NewKanizuProjectLanguage.Japanese, isReady: true));
        Assert.Equal("要確認", NewKanizuProjectStrings.ResultStatusPillLabel(NewKanizuProjectLanguage.Japanese, isReady: false));
        Assert.Equal("Close", NewKanizuProjectStrings.CloseButtonLabel(NewKanizuProjectLanguage.English));
        Assert.Equal("閉じる", NewKanizuProjectStrings.CloseButtonLabel(NewKanizuProjectLanguage.Japanese));
        Assert.Equal("Initialized Levels (3)", NewKanizuProjectStrings.ResultLevelsSectionHeader(NewKanizuProjectLanguage.English, 3));
        Assert.Equal("初期化されたレベル (3)", NewKanizuProjectStrings.ResultLevelsSectionHeader(NewKanizuProjectLanguage.Japanese, 3));
        Assert.Equal("Warnings (2)", NewKanizuProjectStrings.ResultWarningsHeader(NewKanizuProjectLanguage.English, 2));
        Assert.Equal("警告 (2)", NewKanizuProjectStrings.ResultWarningsHeader(NewKanizuProjectLanguage.Japanese, 2));
    }
}
