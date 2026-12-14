using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.StarterKit;

/// <summary>
/// Template seeds after Revit has opened them: a seed that verified as a Starter Kit is not called a generic
/// fallback because of its file name, and a seed that failed readiness is refused with the failed checks.
/// </summary>
public sealed class CreateProjectSeedGuardTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "SeedGuard_" + Guid.NewGuid().ToString("N"));

    public CreateProjectSeedGuardTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("Station.rte")]
    [InlineData("KanizuStationStarter.rte")]
    public void BundlePreview_WaitsForInspectionRegardlessOfFileName(string name)
    {
        string path = CreateDummyFile(Path.Combine(_tempRoot, "seeds", name));
        KanizuBootstrapSyncPlan plan = PlanCreatedProject(path, null);
        Assert.Equal(TemplateSeedKind.Unknown, plan.TemplatePlan.SeedKind);
        Assert.Contains(plan.Warnings, w => w.Contains(name) && w.Contains("will verify"));
    }

    [Fact]
    public void BundleCreate_WithAVerifiedSeedUnderAnotherFileName_HasNoGenericFallbackWarning()
    {
        string seedPath = CreateDummyFile(Path.Combine(_tempRoot, "seeds", "Station.rte"));
        ResolvedTemplateSeed verified = OpenedSeed(seedPath, missingFamily: null);
        Assert.True(verified.IsStarterKit);

        KanizuBootstrapSyncPlan plan = PlanCreatedProject(seedPath, verified);

        Assert.Equal(TemplateSeedKind.StarterKit, plan.TemplatePlan.SeedKind);
        Assert.Equal(TemplateSeedResolutionSource.ExplicitPath, plan.TemplatePlan.ResolutionSource);
        Assert.Equal(Path.GetFullPath(seedPath), plan.TemplatePlan.ResolvedTemplatePath);
        Assert.DoesNotContain(plan.Warnings, w => w.IndexOf("fallback", StringComparison.OrdinalIgnoreCase) >= 0);
        Assert.DoesNotContain(plan.Warnings, w => w.IndexOf("Station.rte", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public void BundleCreate_WithAnOpenedSeedThatFailedVerification_StillWarns()
    {
        string seedPath = CreateDummyFile(Path.Combine(_tempRoot, "seeds", "KanizuStationStarter.rte"));
        ResolvedTemplateSeed incomplete = OpenedSeed(seedPath, missingFamily: "KNZ_COL_Rect");
        Assert.True(incomplete.IsFallbackGeneric);

        KanizuBootstrapSyncPlan plan = PlanCreatedProject(seedPath, incomplete);

        Assert.Equal(TemplateSeedKind.GenericFallback, plan.TemplatePlan.SeedKind);
        Assert.Contains(plan.Warnings, w => w.IndexOf("KanizuStationStarter.rte", StringComparison.Ordinal) >= 0
            && w.IndexOf("14/15", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void BundleCreate_StarterInitFailure_DoesNotBlameAMissingDocumentWhenTheBootstrapperClosedIt()
    {
        string seedPath = CreateDummyFile(Path.Combine(_tempRoot, "seeds", "KanizuStationStarter.rte"));
        ResolvedTemplateSeed incomplete = OpenedSeed(seedPath, missingFamily: "KNZ_COL_Rect");

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
                documentCreated: false,
                succeeded: false,
                mintedModelId: Guid.NewGuid().ToString("D"),
                postInitReadiness: MissingColumnFamilyReadiness(),
                warnings: null,
                resolvedTemplateSeed: incomplete));

        Assert.Equal("BS-STARTER-INIT", ex.Code);
        Assert.Contains("KNZ_COL_Rect", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did not return a Revit document", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateProject_RefusalMessage_NamesTheFailedChecksTheSeedAndThatNothingWasSaved()
    {
        string seedPath = Path.Combine(_tempRoot, "seeds", "KanizuStationStarter.rte");
        string savePath = Path.Combine(_tempRoot, "out", "YKH.rvt");
        ResolvedTemplateSeed incomplete = OpenedSeed(seedPath, missingFamily: "KNZ_COL_Rect");

        string english = NewKanizuProjectStrings.FormatCreateProjectRefused(
            NewKanizuProjectLanguage.English, MissingColumnFamilyReadiness(), incomplete, savePath);
        Assert.Contains("T9-POST-FAMILIES", english, StringComparison.Ordinal);
        Assert.Contains("KNZ_COL_Rect", english, StringComparison.Ordinal);
        Assert.Contains("KanizuStationStarter.rte", english, StringComparison.Ordinal);
        Assert.Contains(savePath, english, StringComparison.Ordinal);
        Assert.Contains("not saved", english, StringComparison.Ordinal);
        Assert.DoesNotContain("T9-POST-MODELID", english, StringComparison.Ordinal);

        string japanese = NewKanizuProjectStrings.FormatCreateProjectRefused(
            NewKanizuProjectLanguage.Japanese, MissingColumnFamilyReadiness(), incomplete, saveAsPath: null);
        Assert.Contains("T9-POST-FAMILIES", japanese, StringComparison.Ordinal);
        Assert.Contains("KNZ_COL_Rect", japanese, StringComparison.Ordinal);
        Assert.Contains("保存していません", japanese, StringComparison.Ordinal);
    }

    private KanizuBootstrapSyncPlan PlanCreatedProject(string seedPath, ResolvedTemplateSeed? openedSeed)
    {
        string bundleDir = Path.Combine(_tempRoot, "revit-bootstrap");
        Directory.CreateDirectory(bundleDir);
        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.Load(WriteMinimalBootstrapManifest(bundleDir));
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.CreateNewProject,
            ExplicitTemplatePath = seedPath,
            IncludeSiteMapDxf = false,
            IncludeFloorGdbDxfs = false,
            IncludeContextBuildings3D = false,
            IncludeShellImport = false,
            IncludeVerticalImport = false,
        };

        return KanizuBootstrapSyncPlanner.PlanAgainstDocument(
            loaded,
            options,
            new KanizuBootstrapExistingDocumentState(),
            KanizuBootstrapHandoverPreflight.Validate(loaded, options),
            createdFromTemplate: true,
            openedTemplateSeed: openedSeed);
    }

    /// <summary>The seed as the coordinator holds it after Revit opened it and the bootstrapper inspected it.</summary>
    private static ResolvedTemplateSeed OpenedSeed(string seedPath, string? missingFamily)
    {
        IReadOnlyList<string> required = TemplateSeedResolver.GetExpectedRequiredFamilyNames(StarterKitSpecLoaderTests.LoadShippedSpec());
        return TemplateSeedResolver.ClassifyOpenedSeed(
            new ResolvedTemplateSeed(Path.GetFullPath(seedPath), TemplateSeedResolver.ClassifyByFileName(seedPath), TemplateSeedResolutionSource.ExplicitPath),
            createdFromTemplate: true,
            preStampKitVersionByGuid: "3.0.0",
            hasExportPlanViewTemplate: true,
            preloadedFamilyNames: required.Where(f => f != missingFamily).ToList(),
            expectedRequiredFamilyNames: required);
    }

    private static ProjectInitializationReadinessSummary MissingColumnFamilyReadiness() =>
        new(
            "post-init",
            new[]
            {
                new ProjectInitializationCheckItem(
                    "T9-POST-MODELID",
                    ProjectInitializationCheckStatus.Pass,
                    "ModelId persisted",
                    "ModelId 保存確認",
                    "ModelId read back.",
                    "ModelId を読み戻しました。"),
                new ProjectInitializationCheckItem(
                    "T9-POST-FAMILIES",
                    ProjectInitializationCheckStatus.Fail,
                    "Expected Starter Kit families loaded",
                    "必須スターターキットファミリのロード確認",
                    "Missing 1/15 required Starter Kit family(ies): KNZ_COL_Rect.",
                    "必須スターターキットファミリが 1/15 件不足しています: KNZ_COL_Rect。"),
            });

    private static string CreateDummyFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "synthetic-rte");
        return path;
    }

    private static string WriteMinimalBootstrapManifest(string bundleDir)
    {
        string path = Path.Combine(bundleDir, "kanizu-bootstrap.json");
        File.WriteAllText(path, """
        {
          "schema": "kanizu.revit-bootstrap",
          "schemaVersion": 1,
          "stationId": "synthetic-station",
          "stationUuid": "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4",
          "stationName": "Synthetic Station",
          "crs": { "projectEpsg": 6677 },
          "anchor": {
            "latitude": 35.681236,
            "longitude": 139.767125,
            "eastingM": -6200.0,
            "northingM": -35200.0,
            "elevationTpM": 4.2,
            "trueNorthAngleDeg": 0.0
          },
          "levels": [ { "id": "lvl-1f", "name": "1F", "ordinal": 0, "elevationTpM": 4.2 } ]
        }
        """);
        return path;
    }
}
