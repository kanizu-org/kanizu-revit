using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Bootstrap;

/// <summary>
/// Comprehensive Wave 1 W1-R1 acceptance tests covering:
/// - P0-1: external DXF output isolation, reparse-point escape rejection, legacy CAD link migration, and staging rollback.
/// - P0-3: additive manifest fields, project/model identity protection, CRS change authorization, 5-tier level matching,
///         ordinal-0 metadata protection, and StarterKit desired level IDs.
/// - P0-4: anchor-drift tolerances (0.0005 m, 1e-8 rad wrapped, 1e-8 deg), live drift rejection, higher anchorRevision
///         + AllowReanchor enforcement, and unchanged adopted frame placement skipping.
/// - P0-2: fail-fast handover preflight (blank/missing/corrupt/duplicate-property/unsupported v2) and strict apply-outcome validation.
/// Uses synthetic coordinates and station fixtures only.
/// </summary>
public sealed class KanizuBootstrapSafetyGuardsTests : IDisposable
{
    private const string SyntheticStationUuid = "84ec2d28-ada9-4dd7-b9f8-51c39c21d9f4";
    private const string OtherStationUuid = "11111111-2222-4333-8444-555555555555";
    private const string SyntheticModelId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string OtherModelId = "99999999-8888-4777-8666-555555555555";

    private readonly string _tempRoot;
    private readonly string _bundleDir;

    public KanizuBootstrapSafetyGuardsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "BootstrapP0_" + Guid.NewGuid().ToString("N"));
        _bundleDir = Path.Combine(_tempRoot, "revit-bootstrap");
        Directory.CreateDirectory(_bundleDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                // Remove any Windows junctions created during reparse-point tests before recursive delete.
                foreach (string dir in Directory.GetDirectories(_tempRoot))
                {
                    try
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        {
                            Directory.Delete(dir, recursive: false);
                        }
                    }
                    catch
                    {
                        // Ignore per-directory cleanup failure.
                    }
                }

                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    // -------------------------------------------------------------------------
    // P0-1: External DXF Path Isolation, Reparse-Point Rejection & Migration
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_1_DefaultDxfDirectory_IsExternalSiblingWithDashDxfRefSuffix()
    {
        string resolved = KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(_bundleDir, explicitDir: null);
        string expected = Path.Combine(_tempRoot, "revit-bootstrap-dxf-ref");

        Assert.Equal(expected, resolved);
        Assert.False(KanizuBootstrapDxfPathResolver.IsEqualOrBeneath(resolved, _bundleDir));
    }

    [Fact]
    public void P0_1_ExplicitDxfDirectory_EqualToOrBeneathBundle_RejectedAcrossCaseAndSeparators()
    {
        string[] forbiddenPaths =
        {
            _bundleDir,
            _bundleDir + Path.DirectorySeparatorChar,
            _bundleDir.Replace('\\', '/'),
            _bundleDir.ToUpperInvariant(),
            Path.Combine(_bundleDir, "dxf-ref"),
            Path.Combine(_bundleDir, "DXF-REF", "nested"),
            Path.Combine(_tempRoot, "revit-bootstrap-dxf-ref", "..", "revit-bootstrap", "dxf-ref"),
        };

        foreach (string forbidden in forbiddenPaths)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(_bundleDir, forbidden));
            Assert.Contains("bootstrap bundle", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Sibling sharing a name prefix ("revit-bootstrap-dxf-ref" / "revit-bootstrap-external") MUST be accepted.
        string validSibling = Path.Combine(_tempRoot, "revit-bootstrap-external");
        Assert.Equal(validSibling, KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(_bundleDir, validSibling));
    }

    [Fact]
    public void P0_1_ExplicitDxfDirectory_ReparsePointEscapeIntoBundle_Rejected()
    {
        string junctionPath = Path.Combine(_tempRoot, "external-junction-to-bundle");
        bool created = TryCreateDirectoryLink(junctionPath, _bundleDir);
        if (!created)
        {
            // Skip silently only if environment blocks link creation; on Windows CI mklink /J succeeds without elevation.
            return;
        }

        // Direct junction pointing to B must be rejected.
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(_bundleDir, junctionPath));

        // Non-existent nested path beneath a junction pointing to B must also be rejected!
        string nestedUnderJunction = Path.Combine(junctionPath, "sub", "dxf");
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(_bundleDir, nestedUnderJunction));
    }

    [Fact]
    public void P0_1_ManagedCadLinkMigration_DetectsLegacyPathFilenameAndOwnerView_AndDoesNotCrossMatchViews()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        string legacySiteDxf = Path.Combine(_bundleDir, "dxf-ref", "KNZ_Ref_SiteMap.dxf");
        string legacy1fDxf = Path.Combine(_bundleDir, "dxf-ref", "KNZ_Ref_GDB_1F.dxf");
        string legacyB1fWrongViewDxf = Path.Combine(_bundleDir, "dxf-ref", "KNZ_Ref_GDB_B1F.dxf");

        KanizuBootstrapExistingDocumentState existingDoc = BuildAdoptedDocumentState();
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 701,
            FileName = "KNZ_Ref_SiteMap.dxf",
            FullPath = legacySiteDxf,
            IsViewSpecific = false,
        });
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 702,
            FileName = "KNZ_Ref_GDB_1F.dxf",
            FullPath = legacy1fDxf,
            IsViewSpecific = true,
            OwnerViewId = 201,
        });
        // Link for B1F sits on wrong OwnerViewId (999 instead of 200) -> must NOT match B1F!
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 703,
            FileName = "KNZ_Ref_GDB_B1F.dxf",
            FullPath = legacyB1fWrongViewDxf,
            IsViewSpecific = true,
            OwnerViewId = 999,
        });

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            existingDoc,
            siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapDxfLinkAction.ReloadExistingLink, plan.SiteMapDxfPlan.Action);
        Assert.Equal(701, plan.SiteMapDxfPlan.ExistingCadLinkTypeId);
        Assert.True(plan.SiteMapDxfPlan.IsMigrationFromLegacyBundleDir);
        Assert.Equal(legacySiteDxf, plan.SiteMapDxfPlan.LegacySourcePath);

        BootstrapDxfLinkPlan f1 = plan.FloorGdbDxfPlans.Single(p => p.TargetLevelName == "1F");
        Assert.Equal(BootstrapDxfLinkAction.ReloadExistingLink, f1.Action);
        Assert.Equal(702, f1.ExistingCadLinkTypeId);
        Assert.Equal(201, f1.ExistingOwnerViewId);
        Assert.True(f1.IsMigrationFromLegacyBundleDir);
        Assert.Equal(legacy1fDxf, f1.LegacySourcePath);

        BootstrapDxfLinkPlan b1f = plan.FloorGdbDxfPlans.Single(p => p.TargetLevelName == "B1F");
        Assert.Equal(BootstrapDxfLinkAction.CreateNewLink, b1f.Action);
        Assert.Null(b1f.ExistingCadLinkTypeId);
        Assert.False(b1f.IsMigrationFromLegacyBundleDir);

        Assert.Contains(legacySiteDxf, plan.LegacyFilesForCleanup);
        Assert.Contains(legacy1fDxf, plan.LegacyFilesForCleanup);
        Assert.DoesNotContain(legacyB1fWrongViewDxf, plan.LegacyFilesForCleanup);
    }

    [Fact]
    public void P0_1_P0_4_ExternalDxfStage_RollbackRestoresExistingBytesAndDeletesNewFiles()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);

        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] originalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nOLD_SITE_MAP\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalBytes);

        using (KanizuBootstrapExternalDxfStage stage = new(_bundleDir))
        {
            stage.StageWriteText(existingDxf, "0\nSECTION\nNEW_MODIFIED\n0\nEOF\n");
            stage.StageWriteText(newDxf, "0\nSECTION\nBRAND_NEW\n0\nEOF\n");
            Assert.True(File.Exists(newDxf));
            Assert.NotEqual(originalBytes, File.ReadAllBytes(existingDxf));

            // Simulate failure -> rollback (explicit or via Dispose without Commit).
            stage.Rollback();
        }

        Assert.Equal(originalBytes, File.ReadAllBytes(existingDxf));
        Assert.False(File.Exists(newDxf));
    }

    [Fact]
    public void P0_1_ExternalDxfStage_RejectsWritingInsideBundleDirectory()
    {
        string forbiddenFile = Path.Combine(_bundleDir, "dxf-ref", "KNZ_Ref_SiteMap.dxf");
        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);

        Assert.Throws<InvalidOperationException>(() => stage.StageWriteText(forbiddenFile, "DXF"));
        Assert.False(File.Exists(forbiddenFile));
    }

    // -------------------------------------------------------------------------
    // P0-3: Manifest Additive Fields, Project Identity, CRS & Level Metadata
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_3_ManifestLoader_ParsesAdditiveFieldsAndRejectsInvalidValues()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(
            checkFilesExist: false,
            stationUuid: SyntheticStationUuid,
            modelId: SyntheticModelId,
            anchorRevision: 3,
            verticalDatumEpsg: 11317,
            northReference: "trueNorth",
            handoverLabels1f: new[] { "1F", "BldgA:1F" });

        Assert.Equal(SyntheticStationUuid, loaded.Manifest.StationUuid);
        Assert.Equal(SyntheticModelId, loaded.Manifest.ModelId);
        Assert.Equal(3, loaded.Manifest.AnchorRevision);
        Assert.Equal(11317, loaded.Manifest.Crs!.VerticalDatumEpsg);
        Assert.Equal("trueNorth", loaded.Manifest.Crs.NorthReference);
        Assert.Equal(new[] { "1F", "BldgA:1F" }, loaded.Manifest.Levels.Single(l => l.Name == "1F").HandoverLabels);

        // Reject uppercase / non-UUID stationUuid
        Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(checkFilesExist: false, stationUuid: SyntheticStationUuid.ToUpperInvariant()));
        Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(checkFilesExist: false, stationUuid: "not-a-uuid"));

        // Reject anchorRevision <= 0
        Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(checkFilesExist: false, anchorRevision: 0));

        // Reject unsupported verticalDatumEpsg (only 6695 or 11317 allowed)
        Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(checkFilesExist: false, verticalDatumEpsg: 4326));

        // Reject unsupported northReference
        Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(checkFilesExist: false, northReference: "magneticNorth"));

        // Reject duplicate handoverLabels across levels
        Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(
                checkFilesExist: false,
                handoverLabels1f: new[] { "SHARED" },
                handoverLabelsB1f: new[] { "SHARED" }));

        // Reject duplicate JSON properties
        string dupPropJson = BuildSyntheticManifestJson().Replace(
            "\"stationId\": \"synthetic\",",
            "\"stationId\": \"synthetic\",\n  \"stationId\": \"synthetic-2\",");
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapManifestLoader.ParseAndValidate(dupPropJson, _bundleDir, checkFilesExist: false));
    }

    [Fact]
    public void P0_3_WrongNonEmptyModelId_UnconditionallyRejectedEvenWithAllAllowFlags()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false, modelId: OtherModelId);
        KanizuBootstrapExistingDocumentState existingDoc = BuildAdoptedDocumentState(modelId: SyntheticModelId);

        KanizuBootstrapSyncOptions allFlags = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = true,
            AllowCrsChange = true,
            AllowLevelMetadataOverwrite = true,
            AllowReanchor = true,
        };

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, existingDoc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ID-MODEL-MISMATCH", ex.Code);

        // Also rejected when target document has no ModelId (cannot clone identity onto unbound doc).
        existingDoc.ExistingModelId = null;
        Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, existingDoc, siteMapGeoJsonContentOverride: "{}"));

        // Also rejected in CreateNewProject mode.
        allFlags.Mode = KanizuBootstrapSyncMode.CreateNewProject;
        KanizuBootstrapPreflightException exNew = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, existingDocument: null, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ID-MODEL-CLONE", exNew.Code);
    }

    [Fact]
    public void P0_3_WrongStationUuid_RejectedWithoutAllowProjectAdoption_IndependentOfOtherFlags()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false, stationUuid: OtherStationUuid);
        KanizuBootstrapExistingDocumentState existingDoc = BuildAdoptedDocumentState(stationUuid: SyntheticStationUuid);

        // Other 3 flags do NOT authorize station switch!
        KanizuBootstrapSyncOptions wrongFlags = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = false,
            AllowCrsChange = true,
            AllowLevelMetadataOverwrite = true,
            AllowReanchor = true,
        };

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, wrongFlags, existingDoc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ID-STATION-MISMATCH", ex.Code);

        // Succeeds ONLY with AllowProjectAdoption = true.
        KanizuBootstrapSyncOptions authorized = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = true,
        };
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, authorized, existingDoc, siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(OtherStationUuid, plan.Manifest.StationUuid);
    }

    [Fact]
    public void P0_3_LegacyManifestIntoPopulatedDoc_DisplayNameMatchGrantsNoAuthority_RequiresAllowProjectAdoption()
    {
        // Legacy manifest omits stationUuid completely, even though stationName & stationId match existing doc.
        LoadedKanizuBootstrap legacy = LoadSyntheticManifest(checkFilesExist: false, stationUuid: null);
        KanizuBootstrapExistingDocumentState populated = BuildAdoptedDocumentState(stationUuid: null);
        populated.ExistingStationId = "synthetic";
        populated.ExistingStationName = "Synthetic Station";

        KanizuBootstrapSyncOptions defaultOpts = new() { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument };
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(legacy, defaultOpts, populated, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ID-LEGACY-ADOPT", ex.Code);

        // Explicit AllowProjectAdoption allows adopting the legacy manifest.
        defaultOpts.AllowProjectAdoption = true;
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(legacy, defaultOpts, populated, siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(2, plan.Levels.Count);
    }

    [Theory]
    [InlineData(6674, 6695, "gridNorth", "BS-CRS-EPSG")]
    [InlineData(6677, 11317, "gridNorth", "BS-CRS-VDATUM")]
    [InlineData(6677, 6695, "trueNorth", "BS-CRS-NORTH")]
    public void P0_3_CrsVerticalDatumAndNorthReferenceChanges_EachRequireAllowCrsChange(
        int incomingEpsg,
        int incomingVDatum,
        string incomingNorth,
        string expectedErrorCode)
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(
            checkFilesExist: false,
            projectEpsg: incomingEpsg,
            verticalDatumEpsg: incomingVDatum,
            northReference: incomingNorth);
        KanizuBootstrapExistingDocumentState existingDoc = BuildAdoptedDocumentState();

        // Other flags alone do NOT bypass AllowCrsChange.
        KanizuBootstrapSyncOptions unauthorized = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = true,
            AllowCrsChange = false,
            AllowLevelMetadataOverwrite = true,
            AllowReanchor = true,
        };

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, unauthorized, existingDoc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal(expectedErrorCode, ex.Code);

        // Explicit AllowCrsChange permits the change.
        KanizuBootstrapSyncOptions authorized = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowCrsChange = true,
        };
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, authorized, existingDoc, siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapCoordinateAction.UpdateSharedCoordinates, plan.CoordinatePlan.Action);
        Assert.Equal(incomingEpsg, plan.CoordinatePlan.ProjectEpsg);
        Assert.Equal(incomingVDatum, plan.CoordinatePlan.VerticalDatumEpsg);
    }

    [Fact]
    public void P0_3_LevelMetadataProtection_ProtectsPopulatedShortNameAndOrdinalZero_FillsEmptyAndPreservesEqual()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);

        // 1. Conflicting populated short_name -> rejected without AllowLevelMetadataOverwrite
        KanizuBootstrapExistingDocumentState badShortName = BuildAdoptedDocumentState();
        badShortName.ExistingLevels.Single(l => l.Name == "1F").GisShortName = "L1-Custom";

        KanizuBootstrapPreflightException exShort = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                loaded,
                new KanizuBootstrapSyncOptions
                {
                    Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
                    AllowProjectAdoption = true,
                    AllowCrsChange = true,
                    AllowReanchor = true,
                },
                badShortName,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-LVL-META-SHORTNAME", exShort.Code);

        // Succeeds with AllowLevelMetadataOverwrite = true
        KanizuBootstrapSyncPlan okShort = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions
            {
                Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
                AllowLevelMetadataOverwrite = true,
            },
            badShortName,
            siteMapGeoJsonContentOverride: "{}");
        Assert.True(okShort.Levels.Single(l => l.Name == "1F").WriteGisShortName);

        // 2. Populated ordinal 0 vs incoming ordinal 1 -> 0 MUST be treated as populated and rejected!
        LoadedKanizuBootstrap manifestWithOrdinal1 = LoadSyntheticManifest(checkFilesExist: false, ordinal1f: 1);
        KanizuBootstrapExistingDocumentState existingWithOrdinalZero = BuildAdoptedDocumentState();
        existingWithOrdinalZero.ExistingLevels.Single(l => l.Name == "1F").GisOrdinal = 0;

        KanizuBootstrapPreflightException exOrd = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                manifestWithOrdinal1,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
                existingWithOrdinalZero,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-LVL-META-ORDINAL", exOrd.Code);

        // Authorized overwrite succeeds
        KanizuBootstrapSyncPlan okOrd = KanizuBootstrapSyncPlanner.Plan(
            manifestWithOrdinal1,
            new KanizuBootstrapSyncOptions
            {
                Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
                AllowLevelMetadataOverwrite = true,
            },
            existingWithOrdinalZero,
            siteMapGeoJsonContentOverride: "{}");
        Assert.True(okOrd.Levels.Single(l => l.Name == "1F").WriteGisOrdinal);

        // 3. Genuinely empty metadata (null GisOrdinal, null GisShortName) -> filled without needing AllowLevelMetadataOverwrite
        KanizuBootstrapExistingDocumentState emptyMeta = BuildAdoptedDocumentState();
        ExistingBootstrapLevelSnapshot lvl1f = emptyMeta.ExistingLevels.Single(l => l.Name == "1F");
        lvl1f.GisShortName = null;
        lvl1f.GisOrdinal = null;
        KanizuBootstrapSyncPlan filledPlan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            emptyMeta,
            siteMapGeoJsonContentOverride: "{}");
        BootstrapLevelSyncItem planned1f = filledPlan.Levels.Single(l => l.Name == "1F");
        Assert.False(planned1f.WriteGisLevelId);
        Assert.True(planned1f.WriteGisShortName);
        Assert.True(planned1f.WriteGisOrdinal);
    }

    [Fact]
    public void P0_3_LevelMatching_EnforcesStrictFiveTierPriorityAndRejectsAmbiguityOrStrongIdConflicts()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);

        // Tier 1 (sync.adopts) wins over name/elevation; Tier 2 (persisted binding) wins over name/elevation.
        KanizuBootstrapExistingDocumentState doc = BuildAdoptedDocumentState();
        doc.ExistingLevels.Clear();
        doc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
        {
            ElementId = 501,
            UniqueId = "uid-adopted-1f",
            Name = "Ground Renamed",
            InternalElevationMeters = 0.25d, // > 10mm away
            GisLevelId = null,
            GisShortName = null,
            GisOrdinal = null,
        });
        doc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
        {
            ElementId = 502,
            UniqueId = "uid-bound-b1f",
            Name = "Basement Renamed",
            InternalElevationMeters = -4.20d, // > 10mm away
            GisLevelId = null,
            GisShortName = null,
            GisOrdinal = null,
        });
        doc.LevelAdoptsByManifestLevelId["level:1F"] = "uid-adopted-1f";
        doc.PersistedLevelBindings.Add(new PersistedBootstrapLevelBinding
        {
            ManifestLevelId = "level:B1F",
            RevitLevelUniqueId = "uid-bound-b1f",
            RevitLevelElementId = 502,
        });

        KanizuBootstrapSyncPlan matchedPlan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            doc,
            siteMapGeoJsonContentOverride: "{}");

        BootstrapLevelSyncItem item1f = matchedPlan.Levels.Single(l => l.LevelId == "level:1F");
        BootstrapLevelSyncItem itemB1f = matchedPlan.Levels.Single(l => l.LevelId == "level:B1F");
        Assert.Equal(501, item1f.MatchedLevelElementId);
        Assert.Equal("sync.adopts", item1f.MatchMethod);
        Assert.Equal(502, itemB1f.MatchedLevelElementId);
        Assert.Equal("persisted-binding", itemB1f.MatchMethod);

        // Ambiguous elevation within 10 mm -> HARD BLOCK
        KanizuBootstrapExistingDocumentState ambiguousElevDoc = BuildAdoptedDocumentState();
        ambiguousElevDoc.ExistingLevels.Clear();
        ambiguousElevDoc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot { ElementId = 601, UniqueId = "u1", Name = "Lvl A", InternalElevationMeters = 0.002d });
        ambiguousElevDoc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot { ElementId = 602, UniqueId = "u2", Name = "Lvl B", InternalElevationMeters = -0.003d });

        KanizuBootstrapPreflightException exAmb = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                loaded,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
                ambiguousElevDoc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-LVL-ELEV-AMBIGUOUS", exAmb.Code);

        // Conflicting strong IDs (sync.adopts targets uid-a while another level carries GisLevelId = level:1F) -> HARD BLOCK
        KanizuBootstrapExistingDocumentState strongConflictDoc = BuildAdoptedDocumentState();
        strongConflictDoc.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
        {
            ElementId = 701,
            UniqueId = "uid-other-1f",
            Name = "Other 1F",
            InternalElevationMeters = 0.5d,
        });
        strongConflictDoc.LevelAdoptsByManifestLevelId["level:1F"] = "uid-other-1f";

        KanizuBootstrapPreflightException exStrong = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                loaded,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
                strongConflictDoc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-LVL-STRONG-CONFLICT", exStrong.Code);
    }

    [Fact]
    public void P0_3_StarterKit_DesiredLevelId_PreservedWithoutMintingConflictingGuid()
    {
        NewKanizuProjectOptions opts = new()
        {
            StationName = "Synthetic Station",
            StationCode = "synthetic",
            InitializationMode = NewKanizuProjectInitializationMode.CreateFromTemplate,
            Levels = new[]
            {
                new NewKanizuLevelSpec("B1F", ordinal: -1, elevationMeters: -4.5d, shortName: "B1F", desiredLevelId: "level:B1F"),
                new NewKanizuLevelSpec("1F", ordinal: 0, elevationMeters: 0.0d, shortName: "1F", desiredLevelId: "level:1F"),
            },
        };

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(opts, existingDocument: null);
        Assert.True(plan.IsValid);
        Assert.Equal("level:B1F", plan.Levels[0].LevelId);
        Assert.Equal("level:1F", plan.Levels[1].LevelId);
    }

    // -------------------------------------------------------------------------
    // P0-4: Revit Anchor-Drift Guard Tolerances, Live Drift & Reanchor Rules
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_4_UnchangedAdoptedFrameWithinExactTolerances_SkipsPlacementCompletely()
    {
        // Perturbations strictly inside P0-4 tolerances (0.0005 m, 1e-8 rad, 1e-8 deg), plus wrapped angle -180 vs +180.
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(
            checkFilesExist: false,
            eastingM: 100.0004d,
            northingM: 200.0004d,
            elevationTpM: 10.8004d,
            trueNorthAngleDeg: 180.0d,
            latitude: 36.000000005d,
            longitude: 139.833333335d);

        KanizuBootstrapExistingDocumentState doc = BuildAdoptedDocumentState(
            eastingM: 100.0d,
            northingM: 200.0d,
            elevationTpM: 10.8d,
            trueNorthAngleDeg: -180.0d, // Wrapped equivalent to +180.0 deg!
            latitude: 36.0d,
            longitude: 139.833333333d);

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            doc,
            siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, plan.CoordinatePlan.Action);
    }

    [Theory]
    [InlineData(0.0006, 0.0, 0.0, 0.0, 0.0, 0.0)]       // easting > 0.0005 m
    [InlineData(0.0, 0.0006, 0.0, 0.0, 0.0, 0.0)]       // northing > 0.0005 m
    [InlineData(0.0, 0.0, 0.0006, 0.0, 0.0, 0.0)]       // elevation > 0.0005 m
    [InlineData(0.0, 0.0, 0.0, 2e-8, 0.0, 0.0)]         // angle > 1e-8 rad
    [InlineData(0.0, 0.0, 0.0, 0.0, 2e-8, 0.0)]         // lat > 1e-8 deg
    [InlineData(0.0, 0.0, 0.0, 0.0, 0.0, 2e-8)]         // lon > 1e-8 deg
    public void P0_4_UnexplainedLiveDocumentDrift_RejectedUnconditionallyAcrossAllComponents(
        double dE, double dN, double dZ, double dAngleRad, double dLat, double dLon)
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        KanizuBootstrapExistingDocumentState doc = BuildAdoptedDocumentState();
        doc.LiveTransform!.SurveyPointEastWestMeters += dE;
        doc.LiveTransform.SurveyPointNorthSouthMeters += dN;
        doc.LiveTransform.SurveyPointElevationMeters += dZ;
        doc.LiveTransform.TrueNorthAngleRadians += dAngleRad;
        doc.LiveTransform.SiteLatitudeDeg += dLat;
        doc.LiveTransform.SiteLongitudeDeg += dLon;

        KanizuBootstrapSyncOptions allFlags = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = true,
            AllowCrsChange = true,
            AllowLevelMetadataOverwrite = true,
            AllowReanchor = true,
        };

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, doc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-LIVE", ex.Code);
    }

    [Fact]
    public void P0_4_ChangedIncomingAnchor_RequiresHigherAnchorRevisionAndAllowReanchor_PlusAllowCrsChangeWhenCrsChanges()
    {
        KanizuBootstrapExistingDocumentState doc = BuildAdoptedDocumentState(anchorRevision: 1);

        // 1. Moved anchor with SAME revision (1) -> HARD BLOCK even with AllowReanchor = true!
        LoadedKanizuBootstrap movedSameRev = LoadSyntheticManifest(checkFilesExist: false, anchorRevision: 1, eastingM: 105.0d);
        KanizuBootstrapPreflightException exRev = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                movedSameRev,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowReanchor = true },
                doc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ANCHOR-REV", exRev.Code);

        // 2. Moved anchor with HIGHER revision (2) but AllowReanchor = false -> REJECTED!
        LoadedKanizuBootstrap movedHigherRev = LoadSyntheticManifest(checkFilesExist: false, anchorRevision: 2, eastingM: 105.0d);
        KanizuBootstrapPreflightException exNoFlag = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                movedHigherRev,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowReanchor = false },
                doc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ANCHOR-REANCHOR", exNoFlag.Code);

        // 3. Moved anchor with HIGHER revision (2) AND AllowReanchor = true -> ALLOWED (UpdateSharedCoordinates)!
        KanizuBootstrapSyncPlan reanchorPlan = KanizuBootstrapSyncPlanner.Plan(
            movedHigherRev,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowReanchor = true },
            doc,
            siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapCoordinateAction.UpdateSharedCoordinates, reanchorPlan.CoordinatePlan.Action);
        Assert.Equal(2, reanchorPlan.CoordinatePlan.AnchorRevision);

        // 4. Moved anchor + CRS change with higher rev + AllowReanchor ONLY (missing AllowCrsChange) -> REJECTED!
        LoadedKanizuBootstrap movedAndCrs = LoadSyntheticManifest(checkFilesExist: false, anchorRevision: 2, eastingM: 105.0d, projectEpsg: 6674);
        KanizuBootstrapPreflightException exCrs = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                movedAndCrs,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowReanchor = true, AllowCrsChange = false },
                doc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-CRS-EPSG", exCrs.Code);

        // 5. Moved anchor + CRS change with higher rev + AllowReanchor + AllowCrsChange -> ALLOWED!
        KanizuBootstrapSyncPlan bothPlan = KanizuBootstrapSyncPlanner.Plan(
            movedAndCrs,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowReanchor = true, AllowCrsChange = true },
            doc,
            siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapCoordinateAction.UpdateSharedCoordinates, bothPlan.CoordinatePlan.Action);
        Assert.Equal(6674, bothPlan.CoordinatePlan.ProjectEpsg);
    }

    // -------------------------------------------------------------------------
    // P0-2: Fail-Fast Handover Preflight & Strict Apply Result Validation
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_2_Preflight_BlankMissingCorruptDuplicateOrV2DeclaredHandovers_FailFastBeforeMutation()
    {
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        KanizuBootstrapSyncOptions enabledOpts = new()
        {
            IncludeShellImport = true,
            IncludeVerticalImport = false,
        };

        // 1. Declared blank path ("") when enabled -> fails fast!
        LoadedKanizuBootstrap blankShell = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "", verticalCirculationPath: null);
        KanizuBootstrapPreflightException exBlank = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(blankShell, enabledOpts));
        Assert.Equal("BS-HO-BLANK", exBlank.Code);

        // Same blank path when disabled -> explicitly skipped (no error)!
        KanizuBootstrapHandoverPreflight.Validate(blankShell, new KanizuBootstrapSyncOptions { IncludeShellImport = false, IncludeVerticalImport = false });

        // 2. Declared missing file when enabled -> fails fast!
        LoadedKanizuBootstrap missingShell = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/missing-shell.json", verticalCirculationPath: null);
        KanizuBootstrapPreflightException exMissing = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(missingShell, enabledOpts));
        Assert.Equal("BS-HO-MISSING", exMissing.Code);

        // 3a. Declared .v2.json handover carrying schema_version 1 -> fails fast (must require version 2)!
        string v2WrongVerPath = Path.Combine(handoverDir, "station-shell.v2.json");
        File.WriteAllText(v2WrongVerPath, "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1}", Encoding.UTF8);
        LoadedKanizuBootstrap v2WrongVer = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/station-shell.v2.json", verticalCirculationPath: null);
        KanizuBootstrapPreflightException exV2WrongVer = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(v2WrongVer, enabledOpts));
        Assert.Equal("BS-HO-VERSION", exV2WrongVer.Code);

        // 3b. Unsupported schema_version 3 -> fails fast with BS-HO-VERSION!
        string v3ShellPath = Path.Combine(handoverDir, "station-shell.v3.json");
        File.WriteAllText(v3ShellPath, "{\"schema\":\"kanizu.station-shell\",\"schema_version\":3,\"elements\":[]}", Encoding.UTF8);
        LoadedKanizuBootstrap v3Shell = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/station-shell.v3.json", verticalCirculationPath: null);
        KanizuBootstrapPreflightException exV3 = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(v3Shell, enabledOpts));
        Assert.Equal("BS-HO-VERSION", exV3.Code);

        // 3c. Truncated/incomplete v2 handover -> fails strict v2 validation before any mutation!
        File.WriteAllText(v2WrongVerPath, "{\"schema\":\"kanizu.station-shell\",\"schema_version\":2,\"elements\":[]}", Encoding.UTF8);
        KanizuBootstrapPreflightException exV2Incomplete = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(v2WrongVer, enabledOpts));
        Assert.StartsWith("BS-HO-V2-", exV2Incomplete.Code);

        // 4. Duplicate JSON property in handover -> fails fast!
        string dupJsonPath = Path.Combine(handoverDir, "dup-shell.json");
        File.WriteAllText(dupJsonPath, "{\"schema\":\"kanizu.station-shell\",\"schema\":\"kanizu.station-shell\",\"schema_version\":1}", Encoding.UTF8);
        LoadedKanizuBootstrap dupShell = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/dup-shell.json", verticalCirculationPath: null);
        KanizuBootstrapPreflightException exDup = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(dupShell, enabledOpts));
        Assert.Equal("BS-HO-JSON", exDup.Code);

        // 5. Omitted optional handover path (null) when enabled -> passes cleanly (no handover)!
        LoadedKanizuBootstrap omitted = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: null, verticalCirculationPath: null);
        KanizuBootstrapHandoverPreflightResult okOmitted = KanizuBootstrapHandoverPreflight.Validate(
            omitted,
            new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });
        Assert.Null(okOmitted.ValidatedShellV1);
        Assert.Null(okOmitted.ValidatedVerticalV1);
    }

    [Fact]
    public void P0_2_Preflight_ValidV1Handovers_PassAndCacheDocuments()
    {
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);

        string v1ShellPath = Path.Combine(handoverDir, "station_shell.json");
        File.WriteAllText(
            v1ShellPath,
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"walls\":[],\"openings\":[],\"ticket_gates\":[]}",
            Encoding.UTF8);

        string v1VertPath = Path.Combine(handoverDir, "vertical_circulation.json");
        File.WriteAllText(
            v1VertPath,
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"flights\":[],\"shafts\":[],\"voided_openings\":[]}",
            Encoding.UTF8);

        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(
            checkFilesExist: true,
            stationShellPath: "handover/station_shell.json",
            verticalCirculationPath: "handover/vertical_circulation.json");

        KanizuBootstrapHandoverPreflightResult result = KanizuBootstrapHandoverPreflight.Validate(
            loaded,
            new KanizuBootstrapSyncOptions { IncludeShellImport = true, IncludeVerticalImport = true });

        Assert.NotNull(result.ValidatedShellV1);
        Assert.NotNull(result.ValidatedVerticalV1);
        Assert.Equal("Synthetic", result.ValidatedShellV1!.StationName);
        Assert.Equal("Synthetic", result.ValidatedVerticalV1!.StationName);
    }

    [Fact]
    public void P0_2_ValidateApplyOutcome_AllowsVerifiedSkipExisting_RejectsFailedAndUnrequestedSkips()
    {
        // Allowed: Created, Updated, and verified SkipExisting
        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
            "station-shell",
            failedCount: 0,
            new[]
            {
                ("wall-1", "wall", "Create", "Created", "ok"),
                ("wall-2", "wall", "Update", "Updated", "ok"),
                ("wall-3", "wall", "SkipExisting", "Skipped", "Unchanged"),
            });

        // Rejected: failedCount > 0
        Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome("station-shell", failedCount: 1, Array.Empty<(string, string, string, string, string)>()));

        // Rejected: individual item Status == "Failed"
        Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
                "station-shell",
                failedCount: 0,
                new[] { ("wall-1", "wall", "Create", "Failed", "No WallType") }));

        // Rejected: unrequested skip (Status == "Skipped" with Action != "SkipExisting")
        Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
                "vertical-circulation",
                failedCount: 0,
                new[] { ("void-1", "void", "Create", "Skipped", "No host floor") }));
    }

    // -------------------------------------------------------------------------
    // Round-2 Audit Regression Tests (Findings 1 through 12)
    // -------------------------------------------------------------------------

    [Fact]
    public void R2_F01_DestinationDxfFileSymlinkIntoBundle_RejectedBeforeBackupOrWrite()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);

        string bundleSecretFile = Path.Combine(_bundleDir, "protected-target.dxf");
        byte[] sentinelBytes = Encoding.ASCII.GetBytes("0\nSECTION\nPROTECTED_BUNDLE_FILE\n0\nEOF\n");
        File.WriteAllBytes(bundleSecretFile, sentinelBytes);

        // Case A: File symlink at the destination DXF path pointing into B.
        string fileSymlinkPath = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        if (TryCreateFileSymlink(fileSymlinkPath, bundleSecretFile))
        {
            Assert.Throws<InvalidOperationException>(() =>
                KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bundleDir, fileSymlinkPath));

            using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
            Assert.Throws<InvalidOperationException>(() =>
                stage.StageWriteText(fileSymlinkPath, "OVERWRITTEN"));
            Assert.Equal(0, stage.StagedFileCount);
            Assert.Equal(sentinelBytes, File.ReadAllBytes(bundleSecretFile));
        }

        // Case B: Reparse point / directory junction occupying the exact destination DXF path (works without elevation on Windows).
        string junctionAtFilePath = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        if (TryCreateDirectoryLink(junctionAtFilePath, _bundleDir))
        {
            try
            {
                Assert.Throws<InvalidOperationException>(() =>
                    KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bundleDir, junctionAtFilePath));

                using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
                Assert.Throws<InvalidOperationException>(() =>
                    stage.StageWriteText(junctionAtFilePath, "OVERWRITTEN"));
                Assert.Equal(0, stage.StagedFileCount);
            }
            finally
            {
                try
                {
                    Directory.Delete(junctionAtFilePath, recursive: false);
                }
                catch
                {
                    // Ignore cleanup failure.
                }
            }
        }
    }

    [Fact]
    public void R2_F02_UnrelatedSameFilenameCadLink_NeverMatchedOrRepointed()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        string otherProjectDir = Path.Combine(_tempRoot, "other-station-project");
        string unrelatedSiteDxf = Path.Combine(otherProjectDir, "KNZ_Ref_SiteMap.dxf");
        string unrelated1fDxf = Path.Combine(otherProjectDir, "KNZ_Ref_GDB_1F.dxf");

        KanizuBootstrapExistingDocumentState existingDoc = BuildAdoptedDocumentState();
        // Same filenames AND matching owner views, but from an unrelated external project directory -> MUST NOT match!
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 801,
            FileName = "KNZ_Ref_SiteMap.dxf",
            FullPath = unrelatedSiteDxf,
            IsViewSpecific = false,
        });
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 802,
            FileName = "KNZ_Ref_GDB_1F.dxf",
            FullPath = unrelated1fDxf,
            IsViewSpecific = true,
            OwnerViewId = 201,
        });
        // Blank FullPath with matching filename -> MUST NOT match!
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 803,
            FileName = "KNZ_Ref_GDB_B1F.dxf",
            FullPath = string.Empty,
            IsViewSpecific = true,
            OwnerViewId = 200,
        });

        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            existingDoc,
            siteMapGeoJsonContentOverride: "{}");

        Assert.Equal(BootstrapDxfLinkAction.CreateNewLink, plan.SiteMapDxfPlan.Action);
        Assert.Null(plan.SiteMapDxfPlan.ExistingCadLinkTypeId);
        Assert.False(plan.SiteMapDxfPlan.IsMigrationFromLegacyBundleDir);

        foreach (BootstrapDxfLinkPlan floorDxf in plan.FloorGdbDxfPlans)
        {
            Assert.Equal(BootstrapDxfLinkAction.CreateNewLink, floorDxf.Action);
            Assert.Null(floorDxf.ExistingCadLinkTypeId);
            Assert.False(floorDxf.IsMigrationFromLegacyBundleDir);
        }

        Assert.Empty(plan.LegacyFilesForCleanup);

        // Positive control: canonical expected external path + matching owner view DOES reload in place.
        string expectedExternalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        existingDoc.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
        {
            CadLinkTypeId = 804,
            FileName = "KNZ_Ref_SiteMap.dxf",
            FullPath = Path.Combine(expectedExternalDir, "KNZ_Ref_SiteMap.dxf"),
            IsViewSpecific = false,
        });

        KanizuBootstrapSyncPlan matchedPlan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            existingDoc,
            siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapDxfLinkAction.ReloadExistingLink, matchedPlan.SiteMapDxfPlan.Action);
        Assert.Equal(804, matchedPlan.SiteMapDxfPlan.ExistingCadLinkTypeId);
        Assert.False(matchedPlan.SiteMapDxfPlan.IsMigrationFromLegacyBundleDir);
    }

    [Fact]
    public void R2_F03_FailedDxfBackupRestore_PreservesBackupDirectoryAndReportsPath()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);

        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        byte[] originalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nORIGINAL_LOCKED\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalBytes);

        string? preservedBackupDir = null;
        try
        {
            using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
            stage.StageWriteText(existingDxf, "0\nSECTION\nMUTATED_CONTENT\n0\nEOF\n");
            preservedBackupDir = stage.BackupDirectoryPath;
            Assert.True(Directory.Exists(preservedBackupDir));

            // Lock destination file exclusively on Windows so File.Copy(..., overwrite: true) fails during Rollback.
            using (FileStream lockStream = new(existingDxf, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stage.Rollback();
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.True(stage.HasRollbackErrors);
                Assert.True(stage.BackupDirectoryPreserved);
                Assert.True(Directory.Exists(preservedBackupDir));
                string[] backupFiles = Directory.GetFiles(preservedBackupDir, "*.bak");
                Assert.Single(backupFiles);
                Assert.Equal(originalBytes, File.ReadAllBytes(backupFiles[0]));

                string report = stage.FormatRollbackErrorReport();
                Assert.Contains(preservedBackupDir, report, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("KNZ_Ref_SiteMap.dxf", report, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(preservedBackupDir) && Directory.Exists(preservedBackupDir))
            {
                try
                {
                    Directory.Delete(preservedBackupDir, recursive: true);
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }
        }
    }

    [Fact]
    public void R2_F04_StarterKitRejection_FailsClosedWithNoRawFallback()
    {
        ProjectInitializationReadinessSummary ready = new(
            "post-init",
            new[]
            {
                new ProjectInitializationCheckItem("T9-POST-MODELID", ProjectInitializationCheckStatus.Pass, "ModelId", "ModelId", "ok", "ok"),
            });

        // Happy path passes.
        KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
            documentCreated: true,
            succeeded: true,
            mintedModelId: SyntheticModelId,
            postInitReadiness: ready);

        // Succeeded=false -> fails closed!
        KanizuBootstrapPreflightException exFailed = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
                documentCreated: true,
                succeeded: false,
                mintedModelId: SyntheticModelId,
                postInitReadiness: ready));
        Assert.Equal("BS-STARTER-INIT", exFailed.Code);

        // Failing readiness item -> fails closed with check code!
        ProjectInitializationReadinessSummary notReady = new(
            "post-init",
            new[]
            {
                new ProjectInitializationCheckItem("T9-STALE-ID", ProjectInitializationCheckStatus.Fail, "Stale", "Stale", "Template carried stale ModelId", "stale"),
            });
        KanizuBootstrapPreflightException exReadiness = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
                documentCreated: true,
                succeeded: true,
                mintedModelId: SyntheticModelId,
                postInitReadiness: notReady));
        Assert.Equal("BS-STARTER-INIT", exReadiness.Code);
        Assert.Contains("T9-STALE-ID", exReadiness.Message, StringComparison.Ordinal);

        // Missing minted ModelId -> fails closed!
        KanizuBootstrapPreflightException exNoId = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
                documentCreated: true,
                succeeded: true,
                mintedModelId: "  ",
                postInitReadiness: ready));
        Assert.Equal("BS-STARTER-INIT", exNoId.Code);
    }

    [Theory]
    [InlineData(4326)]   // WGS84 geographic (degrees)
    [InlineData(6668)]   // JGD2011 geographic (degrees)
    [InlineData(3857)]   // Web Mercator (unsupported in CrsRegistry)
    [InlineData(10267)]  // Legacy invalid JGD2024 placeholder code
    [InlineData(999999)] // Arbitrary unknown EPSG
    [InlineData(0)]
    [InlineData(-6677)]
    public void R2_F05_UnsupportedGeographicOrNonMetricEpsg_RejectedDuringPreflight(int invalidEpsg)
    {
        // 1. Manifest loader rejects during preflight.
        InvalidOperationException loaderEx = Assert.Throws<InvalidOperationException>(() =>
            LoadSyntheticManifest(checkFilesExist: false, projectEpsg: invalidEpsg));
        Assert.Contains("projectEpsg", loaderEx.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Direct resolver throws BS-CRS-UNSUPPORTED (never constructs fallback CrsReference).
        KanizuBootstrapPreflightException resEx = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapManifestLoader.ResolveSupportedMetricProjectedCrs(invalidEpsg));
        Assert.Equal("BS-CRS-UNSUPPORTED", resEx.Code);

        // 3. Planner also enforces strict registry check if a manifest object was mutated in memory.
        LoadedKanizuBootstrap validLoaded = LoadSyntheticManifest(checkFilesExist: false, projectEpsg: 6677);
        validLoaded.Manifest.Crs!.ProjectEpsg = invalidEpsg;
        KanizuBootstrapPreflightException planEx = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                validLoaded,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.CreateNewProject },
                existingDocument: null,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-CRS-UNSUPPORTED", planEx.Code);
    }

    [Fact]
    public void R2_F06_LevelMetadataWriteFailureAndReadbackMismatch_FailClosed()
    {
        // Parameter write checks: missing, read-only, incompatible storage type, Set()==false all throw.
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite("1F", 101, "level_id", parameterFound: false, isReadOnly: false, storageTypeCompatible: false, "String", "None", setSucceeded: false));
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite("1F", 101, "short_name", parameterFound: true, isReadOnly: true, storageTypeCompatible: true, "String", "String", setSucceeded: false));
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite("1F", 101, "ordinal", parameterFound: true, isReadOnly: false, storageTypeCompatible: false, "Integer", "Double", setSucceeded: false));
        Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite("1F", 101, "level_id", parameterFound: true, isReadOnly: false, storageTypeCompatible: true, "String", "String", setSucceeded: false));

        // Valid write passes.
        KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite("1F", 101, "level_id", parameterFound: true, isReadOnly: false, storageTypeCompatible: true, "String", "String", setSucceeded: true);

        // Readback verification
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        KanizuBootstrapExistingDocumentState doc = BuildAdoptedDocumentState();
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(
            loaded,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            doc,
            siteMapGeoJsonContentOverride: "{}");

        List<PersistedBootstrapLevelBinding> bindings = new()
        {
            new() { ManifestLevelId = "level:B1F", RevitLevelUniqueId = "uid-level-b1f", RevitLevelElementId = 100 },
            new() { ManifestLevelId = "level:1F", RevitLevelUniqueId = "uid-level-1f", RevitLevelElementId = 101 },
        };

        // Exact readback (including ordinal 0) passes!
        KanizuBootstrapSyncPlanner.VerifyFinalLevelMetadataReadback(plan.Levels, bindings, doc.ExistingLevels);

        // Missing/mismatched ordinal (null instead of 0) fails closed!
        doc.ExistingLevels.Single(l => l.Name == "1F").GisOrdinal = null;
        KanizuBootstrapPreflightException exOrd = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.VerifyFinalLevelMetadataReadback(plan.Levels, bindings, doc.ExistingLevels));
        Assert.Equal("BS-VERIFY-LVL-META", exOrd.Code);
        Assert.Contains("ordinal", exOrd.Message, StringComparison.OrdinalIgnoreCase);

        // Mismatched level_id fails closed!
        doc.ExistingLevels.Single(l => l.Name == "1F").GisOrdinal = 0;
        doc.ExistingLevels.Single(l => l.Name == "1F").GisLevelId = "level:WRONG";
        KanizuBootstrapPreflightException exId = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.VerifyFinalLevelMetadataReadback(plan.Levels, bindings, doc.ExistingLevels));
        Assert.Equal("BS-VERIFY-LVL-META", exId.Code);
        Assert.Contains("level_id", exId.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void R2_F07_LiveTransformSamplingFailure_FailsClosedWhenAdoptedTransformExists()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        KanizuBootstrapExistingDocumentState doc = BuildAdoptedDocumentState();
        doc.LiveTransform = null;
        doc.LiveTransformSamplingError = "Simulated ActiveProjectLocation.GetProjectPosition exception";

        KanizuBootstrapSyncOptions allFlags = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = true,
            AllowCrsChange = true,
            AllowLevelMetadataOverwrite = true,
            AllowReanchor = true,
        };

        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, doc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-SAMPLE-FAILED", ex.Code);
        Assert.Contains("Simulated ActiveProjectLocation", ex.Message, StringComparison.Ordinal);

        // Even without an explicit error string, null LiveTransform with non-null PersistedTransform fails closed!
        doc.LiveTransformSamplingError = null;
        KanizuBootstrapPreflightException exNull = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, doc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-SAMPLE-FAILED", exNull.Code);
    }

    [Fact]
    public void R2_F08_SkippedPlacement_PreservesOriginalAdoptedBaseline_BlocksCumulativeZeroPointFourMmCreep()
    {
        // Run 1 original adopted baseline at E = 100.0000 m.
        KanizuBootstrapExistingDocumentState run1Doc = BuildAdoptedDocumentState(eastingM: 100.0000d);
        KanizuBootstrapSyncState persistedAfterRun1 = new()
        {
            AdoptedAnchor = run1Doc.AdoptedAnchor,
            AdoptedTransform = run1Doc.PersistedTransform,
        };

        // Run 2 incoming shifts by +0.4 mm (within 0.5 mm tolerance) -> placement skipped!
        LoadedKanizuBootstrap run2Manifest = LoadSyntheticManifest(checkFilesExist: false, eastingM: 100.0004d);
        run1Doc.LiveTransform!.SurveyPointEastWestMeters = 100.0004d;
        KanizuBootstrapSyncPlan run2Plan = KanizuBootstrapSyncPlanner.Plan(
            run2Manifest,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
            run1Doc,
            siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapCoordinateAction.SkipUnchangedAdoptedFrame, run2Plan.CoordinatePlan.Action);

        // Baseline persistence after Run 2 MUST preserve original 100.0000 m (NOT overwrite to 100.0004 m)!
        (AdoptedBootstrapAnchorSnapshot afterRun2Anchor, SampledSharedCoordinateTransformSnapshot afterRun2Transform) =
            KanizuBootstrapSyncPlanner.ResolveNextPersistedBaseline(
                run2Plan.CoordinatePlan,
                persistedAfterRun1,
                run1Doc.LiveTransform);

        Assert.Equal(100.0000d, afterRun2Anchor.EastingMeters, 6);
        Assert.Equal(100.0000d, afterRun2Transform.SurveyPointEastWestMeters, 6);

        // Run 3 adds another +0.4 mm (100.0008 m total = 0.8 mm > 0.5 mm from original 100.0000 m) -> MUST BE BLOCKED!
        KanizuBootstrapExistingDocumentState run3Doc = BuildAdoptedDocumentState(eastingM: 100.0000d);
        run3Doc.AdoptedAnchor = afterRun2Anchor;
        run3Doc.PersistedTransform = afterRun2Transform;
        run3Doc.LiveTransform!.SurveyPointEastWestMeters = 100.0004d;

        LoadedKanizuBootstrap run3Manifest = LoadSyntheticManifest(checkFilesExist: false, eastingM: 100.0008d);
        KanizuBootstrapPreflightException exCreepAnchor = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                run3Manifest,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
                run3Doc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ANCHOR-REV", exCreepAnchor.Code);

        // Live transform creeping another +0.4 mm (100.0008 m) -> MUST ALSO BE BLOCKED!
        run3Doc.LiveTransform.SurveyPointEastWestMeters = 100.0008d;
        KanizuBootstrapPreflightException exCreepLive = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(
                run2Manifest,
                new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument },
                run3Doc,
                siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-LIVE", exCreepLive.Code);

        // Explicitly authorized re-anchor (rev 2 + AllowReanchor) DOES update the persisted baseline.
        run3Doc.LiveTransform.SurveyPointEastWestMeters = 100.0000d;
        LoadedKanizuBootstrap reanchorManifest = LoadSyntheticManifest(checkFilesExist: false, anchorRevision: 2, eastingM: 105.0d);
        KanizuBootstrapSyncPlan reanchorPlan = KanizuBootstrapSyncPlanner.Plan(
            reanchorManifest,
            new KanizuBootstrapSyncOptions { Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument, AllowReanchor = true },
            run3Doc,
            siteMapGeoJsonContentOverride: "{}");
        Assert.Equal(BootstrapCoordinateAction.UpdateSharedCoordinates, reanchorPlan.CoordinatePlan.Action);

        SampledSharedCoordinateTransformSnapshot postReanchorLive = new()
        {
            ActiveProjectLocationName = "Internal",
            ActiveProjectLocationUniqueId = "loc-uid-1",
            SiteLatitudeDeg = 36.0d,
            SiteLongitudeDeg = 139.833333333d,
            SurveyPointEastWestMeters = 105.0d,
            SurveyPointNorthSouthMeters = 200.0d,
            SurveyPointElevationMeters = 10.8d,
            TrueNorthAngleRadians = 0.0d,
        };
        (AdoptedBootstrapAnchorSnapshot updatedAnchor, SampledSharedCoordinateTransformSnapshot updatedTransform) =
            KanizuBootstrapSyncPlanner.ResolveNextPersistedBaseline(
                reanchorPlan.CoordinatePlan,
                persistedAfterRun1,
                postReanchorLive);
        Assert.Equal(105.0d, updatedAnchor.EastingMeters, 6);
        Assert.Equal(2, updatedAnchor.AnchorRevision);
        Assert.Equal(105.0d, updatedTransform.SurveyPointEastWestMeters, 6);
    }

    [Fact]
    public void R2_F09_SaveAsFailure_RestoresExternalDxfBackupsAndDeletesNewFiles()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);

        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] originalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nBEFORE_SAVEAS\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalBytes);

        // 1. Failing SaveAs callback: backups MUST still exist when callback begins, and MUST be restored on throw.
        using (KanizuBootstrapExternalDxfStage failingStage = new(_bundleDir))
        {
            failingStage.StageWriteText(existingDxf, "0\nSECTION\nNEW_SITE_MAP\n0\nEOF\n");
            failingStage.StageWriteText(newDxf, "0\nSECTION\nNEW_1F\n0\nEOF\n");

            bool backupsExistedDuringSaveAs = false;
            Assert.Throws<IOException>(() =>
                failingStage.CommitAfter(() =>
                {
                    backupsExistedDuringSaveAs = Directory.Exists(failingStage.BackupDirectoryPath);
                    throw new IOException("Simulated SaveAs disk full error.");
                }));

            Assert.True(backupsExistedDuringSaveAs);
            Assert.False(Directory.Exists(failingStage.BackupDirectoryPath));
        }

        Assert.Equal(originalBytes, File.ReadAllBytes(existingDxf));
        Assert.False(File.Exists(newDxf));

        // 2. Succeeding SaveAs callback: backups exist during SaveAs and are cleaned up ONLY after SaveAs completes.
        using (KanizuBootstrapExternalDxfStage okStage = new(_bundleDir))
        {
            okStage.StageWriteText(existingDxf, "0\nSECTION\nCOMMITTED_AFTER_SAVEAS\n0\nEOF\n");
            bool backupsExistedDuringSaveAs = false;
            okStage.CommitAfter(() =>
            {
                backupsExistedDuringSaveAs = Directory.Exists(okStage.BackupDirectoryPath);
            });

            Assert.True(backupsExistedDuringSaveAs);
            Assert.False(Directory.Exists(okStage.BackupDirectoryPath));
        }

        Assert.Equal("0\nSECTION\nCOMMITTED_AFTER_SAVEAS\n0\nEOF\n", File.ReadAllText(existingDxf, Encoding.ASCII));
    }

    [Fact]
    public void R2_F10_SemanticV1HandoverPreflight_RejectsWrongStationMissingLevelMissingHostAndDegenerateGeometry()
    {
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        KanizuBootstrapSyncOptions shellOnlyOpts = new() { IncludeShellImport = true, IncludeVerticalImport = false };
        KanizuBootstrapSyncOptions vertOnlyOpts = new() { IncludeShellImport = false, IncludeVerticalImport = true };

        // 1. Wrong station_name -> BS-HO-STATION-MISMATCH
        string wrongStationPath = Path.Combine(handoverDir, "wrong-station-shell.json");
        File.WriteAllText(
            wrongStationPath,
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Other Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"walls\":[],\"openings\":[],\"ticket_gates\":[]}",
            Encoding.UTF8);
        LoadedKanizuBootstrap wrongStation = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/wrong-station-shell.json");
        KanizuBootstrapPreflightException exStation = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(wrongStation, shellOnlyOpts));
        Assert.Equal("BS-HO-STATION-MISMATCH", exStation.Code);

        // 2. Wall referencing unknown / unmapped level -> BS-HO-SHELL-SEMANTIC
        string badLevelWallPath = Path.Combine(handoverDir, "bad-level-shell.json");
        File.WriteAllText(
            badLevelWallPath,
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0},{\"level_id\":\"level:99F\",\"ordinal\":99,\"name\":\"99F\",\"z_m\":200.0}],\"walls\":[{\"id\":\"w1\",\"level_id\":\"level:99F\",\"wall_class\":\"perimeter\",\"start_xy\":[0,0],\"end_xy\":[5,0],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0}],\"openings\":[],\"ticket_gates\":[]}",
            Encoding.UTF8);
        LoadedKanizuBootstrap badLevelWall = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/bad-level-shell.json");
        KanizuBootstrapPreflightException exWallLvl = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(badLevelWall, shellOnlyOpts));
        Assert.Equal("BS-HO-SHELL-SEMANTIC", exWallLvl.Code);

        // 3. Opening referencing missing host_wall_id -> BS-HO-SHELL-SEMANTIC
        string missingHostPath = Path.Combine(handoverDir, "missing-host-shell.json");
        File.WriteAllText(
            missingHostPath,
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"walls\":[{\"id\":\"w1\",\"level_id\":\"level:1F\",\"wall_class\":\"perimeter\",\"start_xy\":[0,0],\"end_xy\":[5,0],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0}],\"openings\":[{\"id\":\"op1\",\"level_id\":\"level:1F\",\"host_wall_id\":\"w-missing\",\"center_xy\":[2,0],\"start_xy\":[1.5,0],\"end_xy\":[2.5,0],\"width_m\":1.0,\"height_m\":2.1,\"door_kind\":\"swing\"}],\"ticket_gates\":[]}",
            Encoding.UTF8);
        LoadedKanizuBootstrap missingHost = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/missing-host-shell.json");
        KanizuBootstrapPreflightException exHost = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(missingHost, shellOnlyOpts));
        Assert.Equal("BS-HO-SHELL-SEMANTIC", exHost.Code);
        Assert.Contains("w-missing", exHost.Message, StringComparison.Ordinal);

        // 4. Degenerate zero-length wall -> BS-HO-SHELL-SEMANTIC
        string degWallPath = Path.Combine(handoverDir, "degenerate-wall-shell.json");
        File.WriteAllText(
            degWallPath,
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"walls\":[{\"id\":\"w-short\",\"level_id\":\"level:1F\",\"wall_class\":\"perimeter\",\"start_xy\":[1,1],\"end_xy\":[1,1],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0}],\"openings\":[],\"ticket_gates\":[]}",
            Encoding.UTF8);
        LoadedKanizuBootstrap degWall = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/degenerate-wall-shell.json");
        KanizuBootstrapPreflightException exDeg = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(degWall, shellOnlyOpts));
        Assert.Equal("BS-HO-SHELL-SEMANTIC", exDeg.Code);

        // 5. Vertical flight referencing missing upper level & void referencing missing flight -> BS-HO-VERTICAL-SEMANTIC
        string badVertPath = Path.Combine(handoverDir, "bad-vertical.json");
        File.WriteAllText(
            badVertPath,
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:B1F\",\"ordinal\":-1,\"name\":\"B1F\",\"z_m\":-4.5},{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"flights\":[{\"id\":\"st1\",\"recipe\":\"stairs\",\"shape\":\"straight\",\"lower_level_id\":\"level:B1F\",\"upper_level_id\":\"level:MISSING\",\"z0_m\":-4.5,\"z1_m\":0.0,\"obb\":{\"center_xy\":[0,0],\"u_axis\":[1,0],\"half_len_m\":3.0,\"half_width_m\":1.0}}],\"shafts\":[],\"voided_openings\":[]}",
            Encoding.UTF8);
        LoadedKanizuBootstrap badVert = LoadSyntheticManifest(checkFilesExist: true, verticalCirculationPath: "handover/bad-vertical.json");
        KanizuBootstrapPreflightException exVert = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(badVert, vertOnlyOpts));
        Assert.Equal("BS-HO-VERTICAL-SEMANTIC", exVert.Code);
    }

    [Fact]
    public void R2_F11_SkipExisting_VerifiesLiveRevitElementExistence_RecreatesDeletedAndRejectsGhostSkip()
    {
        // 1. ShellImportPlanner: live element -> SkipExisting, manually deleted element -> Create!
        StationShellDocument shellDoc = StationShellParser.ParseJson(
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"walls\":[{\"id\":\"w-live\",\"level_id\":\"level:1F\",\"wall_class\":\"perimeter\",\"start_xy\":[0,0],\"end_xy\":[5,0],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0},{\"id\":\"w-deleted\",\"level_id\":\"level:1F\",\"wall_class\":\"perimeter\",\"start_xy\":[0,5],\"end_xy\":[5,5],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0}],\"openings\":[],\"ticket_gates\":[]}");

        VerticalImportTargetLevel[] targets =
        {
            new(101, "uid-level-1f", "1F", 0.0d, gisLevelId: "level:1F", shortName: "1F", ordinal: 0),
        };

        ShellImportPlan initialShell = ShellImportPlanner.Plan(shellDoc, targets);
        ShellImportLinkFile shellLink = new()
        {
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "w-live", Kind = "wall", ElementUniqueId = "revit-uid-live", ElementId = 1001, ContentHash = initialShell.Walls[0].Metadata.ContentHash },
                new() { CanonicalId = "w-deleted", Kind = "wall", ElementUniqueId = "revit-uid-deleted", ElementId = 1002, ContentHash = initialShell.Walls[1].Metadata.ContentHash },
            },
        };

        ShellImportPlanOptions shellOpts = new()
        {
            ElementExistsByUniqueId = uid => string.Equals(uid, "revit-uid-live", StringComparison.Ordinal),
        };
        ShellImportPlan replannedShell = ShellImportPlanner.Plan(shellDoc, targets, options: shellOpts, existingLink: shellLink);
        Assert.Equal(ShellImportElementAction.SkipExisting, replannedShell.Walls.Single(w => w.Id == "w-live").Action);
        Assert.Equal(ShellImportElementAction.Create, replannedShell.Walls.Single(w => w.Id == "w-deleted").Action);

        // 2. VerticalImportPlanner: manually deleted stair -> Create (NOT SkipExisting)!
        VerticalCirculationDocument vertDoc = VerticalCirculationParser.ParseJson(
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8,\"levels\":[{\"level_id\":\"level:B1F\",\"ordinal\":-1,\"name\":\"B1F\",\"z_m\":-4.5},{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],\"flights\":[{\"id\":\"st-deleted\",\"recipe\":\"stairs\",\"shape\":\"straight\",\"lower_level_id\":\"level:B1F\",\"upper_level_id\":\"level:1F\",\"z0_m\":-4.5,\"z1_m\":0.0,\"obb\":{\"center_xy\":[0,0],\"u_axis\":[1,0],\"half_len_m\":4.0,\"half_width_m\":1.2}}],\"shafts\":[],\"voided_openings\":[]}");

        VerticalImportTargetLevel[] vertTargets =
        {
            new(100, "uid-level-b1f", "B1F", -4.5d, gisLevelId: "level:B1F", shortName: "B1F", ordinal: -1),
            new(101, "uid-level-1f", "1F", 0.0d, gisLevelId: "level:1F", shortName: "1F", ordinal: 0),
        };
        VerticalImportPlan initialVert = VerticalImportPlanner.Plan(vertDoc, vertTargets);
        VerticalImportLinkFile vertLink = new()
        {
            Elements = new List<VerticalImportLinkElement>
            {
                new() { CanonicalId = "st-deleted", Kind = "stairs", ElementUniqueId = "revit-uid-stair-gone", ElementId = 2001, ContentHash = initialVert.Stairs[0].Metadata.ContentHash },
            },
        };
        VerticalImportPlanOptions vertOpts = new()
        {
            ElementExistsByUniqueId = _ => false,
        };
        VerticalImportPlan replannedVert = VerticalImportPlanner.Plan(vertDoc, vertTargets, options: vertOpts, existingLinkFile: vertLink);
        Assert.Equal(VerticalImportElementAction.Create, replannedVert.Stairs[0].Action);

        // 3. ValidateApplyOutcome with elementExistsByUniqueId rejects SkipExisting for missing or blank UniqueId!
        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
            "station-shell",
            failedCount: 0,
            new[] { ("w-live", "wall", "SkipExisting", "Skipped", "Unchanged", (string?)"revit-uid-live") },
            uid => uid == "revit-uid-live");

        KanizuBootstrapPreflightException exGhost = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
                "station-shell",
                failedCount: 0,
                new[] { ("w-deleted", "wall", "SkipExisting", "Skipped", "Unchanged", (string?)"revit-uid-deleted") },
                uid => uid == "revit-uid-live"));
        Assert.Equal("BS-HO-APPLY", exGhost.Code);
        Assert.Contains("does not exist", exGhost.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void R2_F12_LegacyV1SidecarMigration_ValidatesLiveUniqueIdsAndRejectsCorruptOrAmbiguousReadOnly()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);

        string shellPath = Path.Combine(handoverDir, "station_shell.json");
        string sidecarPath = ShellImportLinkFile.PathFor(shellPath);

        // 1. Valid legacy sidecar with 1 live UniqueId + 1 deleted UniqueId -> migrates live entry read-only, leaves file untouched!
        ShellImportLinkFile validSidecar = new()
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "w1", Kind = "wall", ElementUniqueId = "uid-live-1", ElementId = 1001, ContentHash = "abc" },
                new() { CanonicalId = "w2", Kind = "wall", ElementUniqueId = "uid-deleted-2", ElementId = 1002, ContentHash = "def" },
            },
        };
        validSidecar.Save(sidecarPath);
        byte[] sidecarBytesBefore = File.ReadAllBytes(sidecarPath);

        HandoverLinkResolutionResult<ShellImportLinkFile> migrated = KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
            modelOwnedLinkJson: null,
            handoverFilePath: shellPath,
            manifest: loaded.Manifest,
            isExistingProjectSync: true,
            resolveLiveElement: uid => uid == "uid-live-1" ? StampedShellElement(uid, "Wall", "OST_Walls", "w1") : null);

        Assert.True(migrated.WasMigratedFromLegacySidecar);
        Assert.NotNull(migrated.LinkFile);
        Assert.Equal(1, migrated.LiveMatchedCount);
        Assert.Equal(1, migrated.MissingElementCount);

        // F11 (round 4): the missing entry stays linked so the planner sees the same evidence as the sidecar.
        Assert.Equal(new[] { "uid-live-1", "uid-deleted-2" }, migrated.LinkFile!.Elements.Select(e => e.ElementUniqueId).ToArray());
        // Bundle sidecar MUST remain untouched (read-only)!
        Assert.Equal(sidecarBytesBefore, File.ReadAllBytes(sidecarPath));

        // 2. Non-empty sidecar whose UniqueIds match ZERO live elements -> BS-LINK-LEGACY-UNMATCHED!
        KanizuBootstrapPreflightException exUnmatched = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-LEGACY-UNMATCHED", exUnmatched.Code);

        // 3. Duplicate elementUniqueId mapped to two canonical IDs -> BS-LINK-LEGACY-AMBIGUOUS!
        ShellImportLinkFile ambiguousSidecar = new()
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "w1", Kind = "wall", ElementUniqueId = "uid-shared", ElementId = 1001, ContentHash = "abc" },
                new() { CanonicalId = "w2", Kind = "wall", ElementUniqueId = "uid-shared", ElementId = 1001, ContentHash = "def" },
            },
        };
        ambiguousSidecar.Save(sidecarPath);
        KanizuBootstrapPreflightException exAmb = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-LEGACY-AMBIGUOUS", exAmb.Code);

        // 4. Corrupt JSON sidecar -> BS-LINK-LEGACY-CORRUPT!
        File.WriteAllText(sidecarPath, "{not valid json", Encoding.UTF8);
        KanizuBootstrapPreflightException exCorrupt = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-LEGACY-CORRUPT", exCorrupt.Code);

        // 5. Corrupt model-owned JSON -> BS-LINK-CORRUPT (never silently returns null)!
        KanizuBootstrapPreflightException exModelCorrupt = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: "{corrupt",
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-CORRUPT", exModelCorrupt.Code);

        // 6. Multiple ambiguous *.shell-import.json files when canonical sidecar is absent -> BS-LINK-LEGACY-AMBIGUOUS!
        File.Delete(sidecarPath);
        File.WriteAllText(Path.Combine(handoverDir, "a.shell-import.json"), "{}", Encoding.UTF8);
        File.WriteAllText(Path.Combine(handoverDir, "b.shell-import.json"), "{}", Encoding.UTF8);
        KanizuBootstrapPreflightException exMulti = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-LEGACY-AMBIGUOUS", exMulti.Code);

        // 7. Valid legacy vertical-import sidecar migrates read-only into model-owned storage!
        string vertPath = Path.Combine(handoverDir, "vertical_circulation.json");
        string vertSidecarPath = VerticalImportLinkFile.PathFor(vertPath);
        VerticalImportLinkFile validVertSidecar = new()
        {
            Source = new VerticalImportLinkSource { Path = vertPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<VerticalImportLinkElement>
            {
                new() { CanonicalId = "st1", Kind = "stairs", ElementUniqueId = "uid-stair-live-1", ElementId = 3001, ContentHash = "xyz" },
            },
        };
        validVertSidecar.Save(vertSidecarPath);
        byte[] vertBytesBefore = File.ReadAllBytes(vertSidecarPath);

        HandoverLinkResolutionResult<VerticalImportLinkFile> migratedVert = KanizuBootstrapLegacySidecarMigrator.ResolveVerticalLink(
            modelOwnedLinkJson: null,
            handoverFilePath: vertPath,
            manifest: loaded.Manifest,
            isExistingProjectSync: true,
            resolveLiveElement: uid => uid == "uid-stair-live-1" ? StampedVerticalElement(uid, "Stairs", "OST_Stairs", "st1") : null);
        Assert.True(migratedVert.WasMigratedFromLegacySidecar);
        Assert.NotNull(migratedVert.LinkFile);
        Assert.Single(migratedVert.LinkFile!.Elements);
        Assert.Equal(vertBytesBefore, File.ReadAllBytes(vertSidecarPath));
    }

    // -------------------------------------------------------------------------
    // Round-3 Audit Regression Tests (F1, F3, F7, F10, F11, F12)
    // -------------------------------------------------------------------------

    [Fact]
    public void R3_F01_ExternalDxfStage_Rollback_RejectsReplacedParentJunctionIntoBundle_ProtectsRestoreAndDelete()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);

        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] originalExternalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nORIGINAL_EXTERNAL\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalExternalBytes);

        // Protected files inside B with matching filenames: rollback MUST NEVER overwrite or delete these!
        string bundleExistingSentinel = Path.Combine(_bundleDir, "KNZ_Ref_SiteMap.dxf");
        string bundleNewSentinel = Path.Combine(_bundleDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] bundleExistingBytes = Encoding.ASCII.GetBytes("0\nSECTION\nPROTECTED_BUNDLE_EXISTING\n0\nEOF\n");
        byte[] bundleNewBytes = Encoding.ASCII.GetBytes("0\nSECTION\nPROTECTED_BUNDLE_NEW\n0\nEOF\n");
        File.WriteAllBytes(bundleExistingSentinel, bundleExistingBytes);
        File.WriteAllBytes(bundleNewSentinel, bundleNewBytes);

        string? preservedBackupDir = null;
        try
        {
            using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
            stage.StageWriteText(existingDxf, "0\nSECTION\nSTAGED_UPDATE\n0\nEOF\n");
            stage.StageWriteText(newDxf, "0\nSECTION\nSTAGED_NEW\n0\nEOF\n");
            preservedBackupDir = stage.BackupDirectoryPath;

            // Replace the entire parent directory with a junction/symlink pointing into B before Rollback() runs!
            Directory.Delete(externalDir, recursive: true);
            // R4/F1: never pass silently. Windows CI creates junctions with mklink /J without elevation; Linux uses ln -s.
            Assert.True(
                TryCreateDirectoryLink(externalDir, _bundleDir),
                $"Could not create a directory link at '{externalDir}'; this test must not pass without exercising the junction.");

            stage.Rollback();

            Assert.True(stage.HasRollbackErrors);
            Assert.Equal(2, stage.RollbackErrors.Count);
            Assert.True(stage.BackupDirectoryPreserved);
            Assert.True(Directory.Exists(preservedBackupDir));

            // Neither file inside B may be modified or deleted via the replaced parent junction!
            Assert.Equal(bundleExistingBytes, File.ReadAllBytes(bundleExistingSentinel));
            Assert.True(File.Exists(bundleNewSentinel));
            Assert.Equal(bundleNewBytes, File.ReadAllBytes(bundleNewSentinel));

            // Original pre-existing external DXF backup must remain intact in the preserved backup directory.
            string[] backups = Directory.GetFiles(preservedBackupDir, "*.bak");
            Assert.Single(backups);
            Assert.Equal(originalExternalBytes, File.ReadAllBytes(backups[0]));
        }
        finally
        {
            try
            {
                if (Directory.Exists(externalDir)
                    && KanizuBootstrapDxfPathResolver.IsReparsePointOrSymlinkEntry(externalDir))
                {
                    Directory.Delete(externalDir, recursive: false);
                }
            }
            catch
            {
                // Ignore junction cleanup failure.
            }

            if (!string.IsNullOrWhiteSpace(preservedBackupDir) && Directory.Exists(preservedBackupDir))
            {
                try
                {
                    Directory.Delete(preservedBackupDir, recursive: true);
                }
                catch
                {
                    // Ignore backup dir cleanup failure.
                }
            }
        }
    }

    [Fact]
    public void R3_F03_ExternalDxfStage_StartExceptionAfterStaging_RollsBackAndPropagatesBackupErrorReport()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);

        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        byte[] originalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nBEFORE_START_FAILURE\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalBytes);

        // 1. When TransactionGroup.Start() throws AND rollback fails, ExecuteWithRollbackOnFailure MUST
        //    explicitly invoke Rollback(), report PreservedDxfBackupDirectory + FormatRollbackErrorReport(),
        //    and preserve the backup directory intact instead of letting Dispose() swallow rollback errors!
        string? preservedBackupDir = null;
        string? reportedFailure = null;
        string? reportedBackupDir = null;
        IReadOnlyList<string>? reportedRollbackErrors = null;

        try
        {
            using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
            InvalidOperationException startBoom = new("Simulated TransactionGroup.Start() failure.");

            KanizuBootstrapRollbackFailedException propagated = Assert.Throws<KanizuBootstrapRollbackFailedException>(() =>
                stage.ExecuteWithRollbackOnFailure<string>(
                    () =>
                    {
                        stage.StageWriteText(existingDxf, "0\nSECTION\nMUTATED_BEFORE_START\n0\nEOF\n");
                        preservedBackupDir = stage.BackupDirectoryPath;

                        // Sabotage destination file path (replace with a directory) so rollback fails deterministically on all OSes.
                        File.Delete(existingDxf);
                        Directory.CreateDirectory(existingDxf);

                        throw startBoom;
                    },
                    onFailure: (msg, backupDir, errs) =>
                    {
                        reportedFailure = msg;
                        reportedBackupDir = backupDir;
                        reportedRollbackErrors = errs;
                    }));

            Assert.Same(startBoom, propagated.InnerException);
            Assert.True(stage.HasRollbackErrors);
            Assert.True(stage.BackupDirectoryPreserved);
            Assert.Equal(preservedBackupDir, reportedBackupDir);
            Assert.NotNull(reportedRollbackErrors);
            Assert.NotEmpty(reportedRollbackErrors!);
            Assert.Contains("Simulated TransactionGroup.Start() failure.", propagated.Message, StringComparison.Ordinal);
            Assert.Contains(preservedBackupDir!, propagated.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(propagated.Message, reportedFailure);

            string[] backupFiles = Directory.GetFiles(preservedBackupDir!, "*.bak");
            Assert.Single(backupFiles);
            Assert.Equal(originalBytes, File.ReadAllBytes(backupFiles[0]));
        }
        finally
        {
            if (Directory.Exists(existingDxf))
            {
                Directory.Delete(existingDxf, recursive: true);
            }

            if (!string.IsNullOrWhiteSpace(preservedBackupDir) && Directory.Exists(preservedBackupDir))
            {
                Directory.Delete(preservedBackupDir, recursive: true);
            }
        }

        // 2. Clean rollback path when TransactionGroup.Start() throws without rollback errors:
        //    restores bytes cleanly, reports null PreservedDxfBackupDirectory, and rethrows original exception.
        File.WriteAllBytes(existingDxf, originalBytes);
        string? cleanBackupDir = "sentinel";
        IReadOnlyList<string>? cleanErrors = null;
        using (KanizuBootstrapExternalDxfStage cleanStage = new(_bundleDir))
        {
            InvalidOperationException startEx = Assert.Throws<InvalidOperationException>(() =>
                cleanStage.ExecuteWithRollbackOnFailure<string>(
                    () =>
                    {
                        cleanStage.StageWriteText(existingDxf, "0\nSECTION\nMUTATED_CLEAN\n0\nEOF\n");
                        throw new InvalidOperationException("TransactionGroup.Start() refused.");
                    },
                    onFailure: (_, backupDir, errs) =>
                    {
                        cleanBackupDir = backupDir;
                        cleanErrors = errs;
                    }));

            Assert.Equal("TransactionGroup.Start() refused.", startEx.Message);
            Assert.False(cleanStage.HasRollbackErrors);
            Assert.Null(cleanBackupDir);
            Assert.NotNull(cleanErrors);
            Assert.Empty(cleanErrors!);
        }

        Assert.Equal(originalBytes, File.ReadAllBytes(existingDxf));
    }

    [Fact]
    public void R3_F07_MissingSiteLocationAndNonFiniteTransformOrAnchor_FailClosed()
    {
        // 1. Null SiteLocation MUST fail closed (never fabricate 0.0 / 0.0 latitude/longitude!).
        bool sampledNullSite = KanizuBootstrapSyncPlanner.TryCreateSampledTransformSnapshot(
            hasActiveProjectLocation: true,
            hasSurveyPoint: true,
            hasSurveyPosition: true,
            hasSiteLocation: false,
            activeProjectLocationName: "Internal",
            activeProjectLocationUniqueId: "loc-uid-1",
            siteLatitudeDeg: 0.0d,
            siteLongitudeDeg: 0.0d,
            surveyPointEastWestMeters: 100.0d,
            surveyPointNorthSouthMeters: 200.0d,
            surveyPointElevationMeters: 10.8d,
            surveyPointInternalElevationMeters: 0.0d,
            trueNorthAngleRadians: 0.0d,
            out SampledSharedCoordinateTransformSnapshot? nullSiteSnapshot,
            out string? nullSiteError);
        Assert.False(sampledNullSite);
        Assert.Null(nullSiteSnapshot);
        Assert.Contains("SiteLocation", nullSiteError ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 2. Non-finite live sampled component (NaN / Infinity) MUST fail closed during sampling!
        bool sampledNaN = KanizuBootstrapSyncPlanner.TryCreateSampledTransformSnapshot(
            hasActiveProjectLocation: true,
            hasSurveyPoint: true,
            hasSurveyPosition: true,
            hasSiteLocation: true,
            activeProjectLocationName: "Internal",
            activeProjectLocationUniqueId: "loc-uid-1",
            siteLatitudeDeg: double.NaN,
            siteLongitudeDeg: 139.833333333d,
            surveyPointEastWestMeters: 100.0d,
            surveyPointNorthSouthMeters: 200.0d,
            surveyPointElevationMeters: 10.8d,
            surveyPointInternalElevationMeters: 0.0d,
            trueNorthAngleRadians: 0.0d,
            out SampledSharedCoordinateTransformSnapshot? nanSnapshot,
            out string? nanError);
        Assert.False(sampledNaN);
        Assert.Null(nanSnapshot);
        Assert.Contains("non-finite", nanError ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 3. DetectTransformDrift MUST fail closed (return true) when ANY persisted or live component is NaN or Infinity!
        KanizuBootstrapExistingDocumentState baseDoc = BuildAdoptedDocumentState();
        SampledSharedCoordinateTransformSnapshot nanLive = new()
        {
            ActiveProjectLocationName = baseDoc.PersistedTransform!.ActiveProjectLocationName,
            ActiveProjectLocationUniqueId = baseDoc.PersistedTransform.ActiveProjectLocationUniqueId,
            SiteLatitudeDeg = baseDoc.PersistedTransform.SiteLatitudeDeg,
            SiteLongitudeDeg = baseDoc.PersistedTransform.SiteLongitudeDeg,
            SurveyPointEastWestMeters = double.NaN,
            SurveyPointNorthSouthMeters = baseDoc.PersistedTransform.SurveyPointNorthSouthMeters,
            SurveyPointElevationMeters = baseDoc.PersistedTransform.SurveyPointElevationMeters,
            TrueNorthAngleRadians = baseDoc.PersistedTransform.TrueNorthAngleRadians,
        };
        Assert.True(KanizuBootstrapSyncPlanner.DetectTransformDrift(baseDoc.PersistedTransform, nanLive, out string nanDriftDetail));
        Assert.Contains("non-finite", nanDriftDetail, StringComparison.OrdinalIgnoreCase);

        // 4. DetectAnchorDifference MUST fail closed (return true) when ANY anchor component is NaN or Infinity!
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        AdoptedBootstrapAnchorSnapshot nanAdopted = new()
        {
            ProjectEpsg = 6677,
            EastingMeters = 100.0d,
            NorthingMeters = 200.0d,
            ElevationTpMeters = double.PositiveInfinity,
            TrueNorthAngleDeg = 0.0d,
            Latitude = 36.0d,
            Longitude = 139.833333333d,
        };
        Assert.True(KanizuBootstrapSyncPlanner.DetectAnchorDifference(nanAdopted, loaded.Manifest.Anchor!, out string nanAnchorDetail));
        Assert.Contains("non-finite", nanAnchorDetail, StringComparison.OrdinalIgnoreCase);

        // 5. Planner MUST unconditionally hard-block non-finite live/persisted transforms even with ALL Allow* flags set!
        KanizuBootstrapSyncOptions allFlags = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            AllowProjectAdoption = true,
            AllowCrsChange = true,
            AllowLevelMetadataOverwrite = true,
            AllowReanchor = true,
        };

        KanizuBootstrapExistingDocumentState nanLiveDoc = BuildAdoptedDocumentState();
        nanLiveDoc.LiveTransform!.SurveyPointEastWestMeters = double.NaN;
        KanizuBootstrapPreflightException exLiveNaN = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, nanLiveDoc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-SAMPLE-FAILED", exLiveNaN.Code);

        KanizuBootstrapExistingDocumentState infPersistedDoc = BuildAdoptedDocumentState();
        infPersistedDoc.PersistedTransform!.TrueNorthAngleRadians = double.NegativeInfinity;
        KanizuBootstrapPreflightException exPersistedInf = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, infPersistedDoc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-DRIFT-SAMPLE-FAILED", exPersistedInf.Code);

        KanizuBootstrapExistingDocumentState nanAnchorDoc = BuildAdoptedDocumentState();
        nanAnchorDoc.AdoptedAnchor!.Latitude = double.NaN;
        KanizuBootstrapPreflightException exAnchorNaN = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapSyncPlanner.Plan(loaded, allFlags, nanAnchorDoc, siteMapGeoJsonContentOverride: "{}"));
        Assert.Equal("BS-ANCHOR-NONFINITE", exAnchorNaN.Code);
    }

    [Fact]
    public void R3_F10_CrossKindDuplicateCanonicalIds_RejectedInShellAndVerticalPreflight()
    {
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        KanizuBootstrapSyncOptions shellOnlyOpts = new() { IncludeShellImport = true, IncludeVerticalImport = false };
        KanizuBootstrapSyncOptions vertOnlyOpts = new() { IncludeShellImport = false, IncludeVerticalImport = true };

        // 1. Station shell: a wall and an opening sharing the exact same canonical ID ("shared-id-1") -> REJECTED!
        string shellWallOpeningDupPath = Path.Combine(handoverDir, "shell-cross-kind-dup-opening.json");
        string shellWallOpeningDupJson =
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}]," +
            "\"walls\":[{\"id\":\"shared-id-1\",\"level_id\":\"level:1F\",\"wall_class\":\"perimeter\",\"start_xy\":[0,0],\"end_xy\":[5,0],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0}]," +
            "\"openings\":[{\"id\":\"shared-id-1\",\"level_id\":\"level:1F\",\"host_wall_id\":\"shared-id-1\",\"center_xy\":[2.5,0],\"start_xy\":[2.0,0],\"end_xy\":[3.0,0],\"width_m\":1.0,\"height_m\":2.1,\"door_kind\":\"swing\"}]," +
            "\"ticket_gates\":[]}";
        File.WriteAllText(shellWallOpeningDupPath, shellWallOpeningDupJson, Encoding.UTF8);

        InvalidDataException shellParseEx = Assert.Throws<InvalidDataException>(() =>
            StationShellParser.ParseJson(shellWallOpeningDupJson, shellWallOpeningDupPath));
        Assert.Contains("duplicate canonical id", shellParseEx.Message, StringComparison.OrdinalIgnoreCase);

        LoadedKanizuBootstrap loadedShellDup = LoadSyntheticManifest(
            checkFilesExist: true,
            stationShellPath: "handover/shell-cross-kind-dup-opening.json");
        KanizuBootstrapPreflightException shellPreflightEx = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loadedShellDup, shellOnlyOpts));
        Assert.Equal("BS-HO-SHELL-INVALID", shellPreflightEx.Code);
        Assert.Contains("shared-id-1", shellPreflightEx.Message, StringComparison.Ordinal);

        // 2. Station shell: a wall and a ticket_gate sharing the exact same canonical ID -> REJECTED!
        string shellWallGateDupJson =
            "{\"schema\":\"kanizu.station-shell\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}]," +
            "\"walls\":[{\"id\":\"shared-gate-1\",\"level_id\":\"level:1F\",\"wall_class\":\"perimeter\",\"start_xy\":[0,0],\"end_xy\":[5,0],\"thickness_m\":0.25,\"height_m\":3.0,\"z0_m\":0.0}]," +
            "\"openings\":[]," +
            "\"ticket_gates\":[{\"id\":\"shared-gate-1\",\"level_id\":\"level:1F\",\"obb\":{\"center_xy\":[2.5,2.0],\"u_axis\":[1,0],\"v_axis\":[0,1],\"half_len_m\":1.5,\"half_width_m\":0.6},\"width_m\":3.0,\"depth_m\":1.2,\"height_m\":1.0,\"lane_count\":3}]}";
        Assert.Throws<InvalidDataException>(() => StationShellParser.ParseJson(shellWallGateDupJson));

        // 3. Vertical circulation: a flight and a shaft sharing the exact same canonical ID ("shared-vert-1") -> REJECTED!
        string vertFlightShaftDupPath = Path.Combine(handoverDir, "vert-cross-kind-dup-shaft.json");
        string vertFlightShaftDupJson =
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:B1F\",\"ordinal\":-1,\"name\":\"B1F\",\"z_m\":-4.5},{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}]," +
            "\"flights\":[{\"id\":\"shared-vert-1\",\"recipe\":\"stairs\",\"shape\":\"straight\",\"lower_level_id\":\"level:B1F\",\"upper_level_id\":\"level:1F\",\"z0_m\":-4.5,\"z1_m\":0.0,\"obb\":{\"center_xy\":[0,0],\"u_axis\":[1,0],\"half_len_m\":3.0,\"half_width_m\":1.0}}]," +
            "\"shafts\":[{\"id\":\"shared-vert-1\",\"stop_level_ids\":[\"level:B1F\",\"level:1F\"],\"min_z_m\":-4.5,\"max_z_m\":0.0,\"obb\":{\"center_xy\":[10,0],\"u_axis\":[1,0],\"half_len_m\":1.2,\"half_width_m\":1.0}}]," +
            "\"voided_openings\":[]}";
        File.WriteAllText(vertFlightShaftDupPath, vertFlightShaftDupJson, Encoding.UTF8);

        InvalidDataException vertParseEx = Assert.Throws<InvalidDataException>(() =>
            VerticalCirculationParser.ParseJson(vertFlightShaftDupJson, vertFlightShaftDupPath));
        Assert.Contains("duplicate canonical id", vertParseEx.Message, StringComparison.OrdinalIgnoreCase);

        LoadedKanizuBootstrap loadedVertDup = LoadSyntheticManifest(
            checkFilesExist: true,
            verticalCirculationPath: "handover/vert-cross-kind-dup-shaft.json");
        KanizuBootstrapPreflightException vertPreflightEx = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loadedVertDup, vertOnlyOpts));
        Assert.Equal("BS-HO-VERTICAL-INVALID", vertPreflightEx.Code);
        Assert.Contains("shared-vert-1", vertPreflightEx.Message, StringComparison.Ordinal);

        // 4. Vertical circulation: a flight and a voided_opening sharing the exact same canonical ID -> REJECTED!
        string vertFlightVoidDupJson =
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:B1F\",\"ordinal\":-1,\"name\":\"B1F\",\"z_m\":-4.5},{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}]," +
            "\"flights\":[{\"id\":\"shared-void-1\",\"recipe\":\"stairs\",\"shape\":\"straight\",\"lower_level_id\":\"level:B1F\",\"upper_level_id\":\"level:1F\",\"z0_m\":-4.5,\"z1_m\":0.0,\"obb\":{\"center_xy\":[0,0],\"u_axis\":[1,0],\"half_len_m\":3.0,\"half_width_m\":1.0}}]," +
            "\"shafts\":[]," +
            "\"voided_openings\":[{\"id\":\"shared-void-1\",\"level_id\":\"level:1F\",\"ring_xy\":[[0,0],[4,0],[4,2],[0,2],[0,0]],\"area_m2\":8.0,\"reason\":\"flight_upper\",\"source_unit_id\":\"u1\"}]}";
        Assert.Throws<InvalidDataException>(() => VerticalCirculationParser.ParseJson(vertFlightVoidDupJson));
    }

    [Fact]
    public void R3_F11_MultiHostVoid_DeletedSecondaryHostOpening_NeverSurvivesAsStaleSkipExisting()
    {
        VerticalCirculationDocument vertDoc = VerticalCirculationParser.ParseJson(
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}]," +
            "\"flights\":[],\"shafts\":[]," +
            "\"voided_openings\":[{\"id\":\"void:1f:st1\",\"level_id\":\"level:1F\",\"ring_xy\":[[0,0],[4,0],[4,2],[0,2],[0,0]],\"area_m2\":8.0,\"reason\":\"flight_upper\",\"source_unit_id\":\"u1\"}]}");

        VerticalImportTargetLevel[] targets =
        {
            new(101, "uid-level-1f", "1F", 0.0d, gisLevelId: "level:1F", shortName: "1F", ordinal: 0),
        };

        VerticalImportPlan initialPlan = VerticalImportPlanner.Plan(vertDoc, targets);
        string voidHash = Assert.Single(initialPlan.Voids).ContentHash;

        // Multi-host void with 1 primary opening + 2 secondary ::host: openings.
        VerticalImportLinkFile multiHostLink = new()
        {
            Elements = new List<VerticalImportLinkElement>
            {
                new() { CanonicalId = "void:1f:st1", Kind = "void", ElementUniqueId = "uid-void-primary", ElementId = 4001, BuildMode = "Opening", ContentHash = voidHash },
                new() { CanonicalId = "void:1f:st1::host:501", Kind = "void", ElementUniqueId = "uid-void-host-501", ElementId = 4002, BuildMode = "Opening", ContentHash = voidHash },
                new() { CanonicalId = "void:1f:st1::host:502", Kind = "void", ElementUniqueId = "uid-void-host-502", ElementId = 4003, BuildMode = "Opening", ContentHash = voidHash },
            },
        };

        // 1. All 3 linked openings exist -> SkipExisting.
        HashSet<string> allLive = new(StringComparer.Ordinal) { "uid-void-primary", "uid-void-host-501", "uid-void-host-502" };
        VerticalImportPlan allLivePlan = VerticalImportPlanner.Plan(
            vertDoc,
            targets,
            options: new VerticalImportPlanOptions
            {
                UpdateExistingOnChange = false,
                ElementExistsByUniqueId = uid => allLive.Contains(uid),
            },
            existingLinkFile: multiHostLink);
        Assert.Equal(VerticalImportElementAction.SkipExisting, allLivePlan.Voids[0].Action);

        // 2. Primary + host:501 exist, but secondary host:502 was DELETED -> MUST NOT SkipExisting (plans Update to cleanly replace & re-cut all hosts)!
        HashSet<string> missingSecondary = new(StringComparer.Ordinal) { "uid-void-primary", "uid-void-host-501" };
        VerticalImportPlan missingSecondaryPlan = VerticalImportPlanner.Plan(
            vertDoc,
            targets,
            options: new VerticalImportPlanOptions
            {
                UpdateExistingOnChange = false,
                ElementExistsByUniqueId = uid => missingSecondary.Contains(uid),
            },
            existingLinkFile: multiHostLink);
        Assert.Equal(VerticalImportElementAction.Update, missingSecondaryPlan.Voids[0].Action);

        // 3. All 3 openings deleted -> plans Create.
        VerticalImportPlan allDeletedPlan = VerticalImportPlanner.Plan(
            vertDoc,
            targets,
            options: new VerticalImportPlanOptions { ElementExistsByUniqueId = _ => false },
            existingLinkFile: multiHostLink);
        Assert.Equal(VerticalImportElementAction.Create, allDeletedPlan.Voids[0].Action);

        // 4. ValidateApplyOutcome checks ALL linked ::host: UIDs on SkipExisting voids (rejects deleted secondary UID even when primary exists)!
        Dictionary<string, IReadOnlyList<string>> linkedUids = new(StringComparer.Ordinal)
        {
            ["void:1f:st1"] = new[] { "uid-void-primary", "uid-void-host-501", "uid-void-host-502" },
        };
        (string Id, string Kind, string Action, string Status, string Message, string? UniqueId)[] skipOutcome =
        {
            ("void:1f:st1", "void", "SkipExisting", "Skipped", "Unchanged", "uid-void-primary"),
        };

        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
            "vertical-circulation",
            failedCount: 0,
            skipOutcome,
            uid => allLive.Contains(uid),
            linkedUids);

        KanizuBootstrapPreflightException exDeletedSecondary = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
                "vertical-circulation",
                failedCount: 0,
                skipOutcome,
                uid => missingSecondary.Contains(uid),
                linkedUids));
        Assert.Equal("BS-HO-APPLY", exDeletedSecondary.Code);
        Assert.Contains("uid-void-host-502", exDeletedSecondary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void R3_F12_LegacySidecarMigration_RejectsWrongElementKindMetadataMismatchAndEmptyMappings()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);

        string shellPath = Path.Combine(handoverDir, "station_shell.json");
        string shellSidecarPath = ShellImportLinkFile.PathFor(shellPath);
        string vertPath = Path.Combine(handoverDir, "vertical_circulation.json");
        string vertSidecarPath = VerticalImportLinkFile.PathFor(vertPath);

        // 1. Shell legacy sidecar pointing a "wall" entry at a live Revit Level -> REJECTED (BS-LINK-LEGACY-MISMATCH)!
        ShellImportLinkFile wrongKindShellSidecar = new()
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "w1", Kind = "wall", GisId = "w1", ElementUniqueId = "uid-actually-a-level", ElementId = 101, BuildMode = "NativeBasicWall", ContentHash = "abc" },
            },
        };
        wrongKindShellSidecar.Save(shellSidecarPath);

        KanizuBootstrapPreflightException exWrongWallClass = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: uid => uid == "uid-actually-a-level"
                    ? new LiveRevitElementDescriptor(uid, "Level", "OST_Levels")
                    : null));
        Assert.Equal("BS-LINK-LEGACY-MISMATCH", exWrongWallClass.Code);
        Assert.Contains("Wall", exWrongWallClass.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Shell legacy sidecar pointing a FallbackDirectShape ticket_gate at a non-Kanizu DirectShape -> REJECTED!
        ShellImportLinkFile wrongAppIdSidecar = new()
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "gate-1", Kind = "ticket_gate", GisId = "gate-1", ElementUniqueId = "uid-other-ds", ElementId = 202, BuildMode = "FallbackDirectShape", ContentHash = "def" },
            },
        };
        wrongAppIdSidecar.Save(shellSidecarPath);

        KanizuBootstrapPreflightException exWrongAppId = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: uid => uid == "uid-other-ds"
                    ? new LiveRevitElementDescriptor(uid, "DirectShape", "OST_SpecialityEquipment", directShapeApplicationId: "ThirdParty.Plugin", directShapeApplicationDataId: "gate-1")
                    : null));
        Assert.Equal("BS-LINK-LEGACY-MISMATCH", exWrongAppId.Code);
        Assert.Contains("ApplicationId", exWrongAppId.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Shell legacy sidecar pointing a "wall" at a Wall stamped with a DIFFERENT Kanizu gis_id -> REJECTED!
        wrongKindShellSidecar.Elements[0].ElementUniqueId = "uid-other-wall";
        wrongKindShellSidecar.Save(shellSidecarPath);
        KanizuBootstrapPreflightException exWrongGisId = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: uid => uid == "uid-other-wall"
                    ? new LiveRevitElementDescriptor(uid, "Wall", "OST_Walls", gisId: "completely-different-wall")
                    : null));
        Assert.Equal("BS-LINK-LEGACY-MISMATCH", exWrongGisId.Code);

        // 4. Vertical legacy sidecar pointing "stairs" at a live Floor -> REJECTED!
        VerticalImportLinkFile wrongVertSidecar = new()
        {
            Source = new VerticalImportLinkSource { Path = vertPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<VerticalImportLinkElement>
            {
                new() { CanonicalId = "st1", Kind = "stairs", GisId = "st1", ElementUniqueId = "uid-actually-a-floor", ElementId = 301, BuildMode = "NativeStraightRuns", ContentHash = "xyz" },
            },
        };
        wrongVertSidecar.Save(vertSidecarPath);

        KanizuBootstrapPreflightException exWrongStairs = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveVerticalLink(
                modelOwnedLinkJson: null,
                handoverFilePath: vertPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: uid => uid == "uid-actually-a-floor"
                    ? new LiveRevitElementDescriptor(uid, "Floor", "OST_Floors")
                    : null));
        Assert.Equal("BS-LINK-LEGACY-MISMATCH", exWrongStairs.Code);

        // 5. Empty-mappings legacy sidecars ("elements": []) MUST be rejected cleanly instead of bypassing unmatched checks!
        ShellImportLinkFile emptyShellSidecar = new()
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>(),
        };
        emptyShellSidecar.Save(shellSidecarPath);
        KanizuBootstrapPreflightException exEmptyShell = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-LEGACY-UNMATCHED", exEmptyShell.Code);

        VerticalImportLinkFile emptyVertSidecar = new()
        {
            Source = new VerticalImportLinkSource { Path = vertPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<VerticalImportLinkElement>(),
        };
        emptyVertSidecar.Save(vertSidecarPath);
        KanizuBootstrapPreflightException exEmptyVert = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveVerticalLink(
                modelOwnedLinkJson: null,
                handoverFilePath: vertPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: _ => null));
        Assert.Equal("BS-LINK-LEGACY-UNMATCHED", exEmptyVert.Code);

        // 6. Positive control: matching live Revit element classes, categories, DirectShape ApplicationId, and Kanizu metadata succeed read-only!
        ShellImportLinkFile validShellSidecar = new()
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "w1", Kind = "wall", GisId = "w1", ElementUniqueId = "uid-wall-ok", ElementId = 1001, BuildMode = "NativeBasicWall", ContentHash = "h1" },
                new() { CanonicalId = "op1", Kind = "opening", GisId = "op1", ElementUniqueId = "uid-door-ok", ElementId = 1002, BuildMode = "HostedDoorFamily", ContentHash = "h2" },
                new() { CanonicalId = "gate-1", Kind = "ticket_gate", GisId = "gate-1", ElementUniqueId = "uid-gate-ds-ok", ElementId = 1003, BuildMode = "FallbackDirectShape", ContentHash = "h3" },
            },
        };
        validShellSidecar.Save(shellSidecarPath);
        Dictionary<string, LiveRevitElementDescriptor> liveElements = new(StringComparer.Ordinal)
        {
            ["uid-wall-ok"] = new("uid-wall-ok", "Wall", "OST_Walls", gisId: "w1"),
            ["uid-door-ok"] = new("uid-door-ok", "FamilyInstance", "OST_Doors", gisId: "op1"),
            ["uid-gate-ds-ok"] = new("uid-gate-ds-ok", "DirectShape", "OST_SpecialityEquipment", KanizuBootstrapLegacySidecarMigrator.ShellDirectShapeApplicationId, "gate-1", gisId: "gate-1"),
        };

        HandoverLinkResolutionResult<ShellImportLinkFile> migratedOk = KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
            modelOwnedLinkJson: null,
            handoverFilePath: shellPath,
            manifest: loaded.Manifest,
            isExistingProjectSync: true,
            resolveLiveElement: uid => liveElements.TryGetValue(uid, out LiveRevitElementDescriptor? d) ? d : null);
        Assert.True(migratedOk.WasMigratedFromLegacySidecar);
        Assert.Equal(3, migratedOk.LiveMatchedCount);
    }

    // -------------------------------------------------------------------------
    // Round-4 Audit Regression Tests (F1, F3, F10, F11, F12): one test per Astra round-3 probe.
    // -------------------------------------------------------------------------

    [Fact]
    public void R4_F01_Rollback_OutputDirectorySwappedForSymlinkToAnotherExternalDirectory_NeverTouchesUnrelatedFiles()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] originalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nORIGINAL_EXTERNAL\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalBytes);

        // An unrelated external directory (NOT inside B) holding files with the same names.
        string unrelatedDir = Path.Combine(_tempRoot, "unrelated-external");
        Directory.CreateDirectory(unrelatedDir);
        string unrelatedExisting = Path.Combine(unrelatedDir, "KNZ_Ref_SiteMap.dxf");
        string unrelatedNew = Path.Combine(unrelatedDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] unrelatedExistingBytes = Encoding.ASCII.GetBytes("UNRELATED_EXISTING");
        byte[] unrelatedNewBytes = Encoding.ASCII.GetBytes("UNRELATED_NEW");
        File.WriteAllBytes(unrelatedExisting, unrelatedExistingBytes);
        File.WriteAllBytes(unrelatedNew, unrelatedNewBytes);

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        stage.StageWriteText(existingDxf, "0\nSECTION\nSTAGED_UPDATE\n0\nEOF\n");
        stage.StageWriteText(newDxf, "0\nSECTION\nSTAGED_NEW\n0\nEOF\n");
        string backupDir = stage.BackupDirectoryPath;

        // Astra probe: replace the output directory with a link to ANOTHER EXTERNAL directory, then roll back.
        Directory.Delete(externalDir, recursive: true);
        Assert.True(TryCreateDirectoryLink(externalDir, unrelatedDir), $"Could not create a directory link at '{externalDir}'.");
        try
        {
            stage.Rollback();

            Assert.Equal(2, stage.RollbackErrors.Count);
            Assert.True(stage.BackupDirectoryPreserved);
            Assert.Equal(unrelatedExistingBytes, File.ReadAllBytes(unrelatedExisting));
            Assert.True(File.Exists(unrelatedNew));
            Assert.Equal(unrelatedNewBytes, File.ReadAllBytes(unrelatedNew));
            Assert.Equal(originalBytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(backupDir, "*.bak"))));
        }
        finally
        {
            Directory.Delete(externalDir, recursive: false);
            DeleteDirectoryQuietly(backupDir);
        }
    }

    [Fact]
    public void R4_F01_Rollback_OutputDirectoryRenamedAndRecreated_RefusesSubstitutedDirectory()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        File.WriteAllBytes(existingDxf, Encoding.ASCII.GetBytes("ORIGINAL"));

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        stage.StageWriteText(existingDxf, "STAGED_UPDATE");
        stage.StageWriteText(newDxf, "STAGED_NEW");
        string backupDir = stage.BackupDirectoryPath;

        // Substitute a different REAL directory (no links) holding unrelated files with the same names.
        Directory.Move(externalDir, externalDir + "-moved");
        Directory.CreateDirectory(externalDir);
        File.WriteAllBytes(existingDxf, Encoding.ASCII.GetBytes("UNRELATED_A"));
        File.WriteAllBytes(newDxf, Encoding.ASCII.GetBytes("UNRELATED_B"));
        try
        {
            stage.Rollback();

            Assert.Equal(2, stage.RollbackErrors.Count);
            Assert.All(stage.RollbackErrors, e => Assert.Contains("replaced after staging", e, StringComparison.Ordinal));
            Assert.Equal("UNRELATED_A", File.ReadAllText(existingDxf));
            Assert.Equal("UNRELATED_B", File.ReadAllText(newDxf));
        }
        finally
        {
            DeleteDirectoryQuietly(backupDir);
        }
    }

    [Fact]
    public void R4_F01_StageWrite_HardLinkToProtectedBundleFile_RejectedBeforeBackupOrWrite()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string protectedBundleFile = Path.Combine(_bundleDir, "protected.dxf");
        byte[] protectedBytes = Encoding.ASCII.GetBytes("PROTECTED_BUNDLE_CONTENT");
        File.WriteAllBytes(protectedBundleFile, protectedBytes);

        // Astra probe: an external filename that is a hard link to a protected file inside B.
        string externalAlias = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        Assert.True(TryCreateHardLink(externalAlias, protectedBundleFile), $"Could not create a hard link at '{externalAlias}'.");

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            stage.StageWriteText(externalAlias, "0\nSECTION\nOVERWRITE_ATTEMPT\n0\nEOF\n"));

        Assert.Contains("hard links", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, stage.StagedFileCount);
        Assert.Equal(protectedBytes, File.ReadAllBytes(protectedBundleFile));
    }

    [Fact]
    public void R4_F01_Rollback_SubstitutedOrHardLinkedStagedFiles_NeverOverwrittenOrDeleted()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        File.WriteAllBytes(existingDxf, Encoding.ASCII.GetBytes("ORIGINAL"));

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        stage.StageWriteText(existingDxf, "STAGED_UPDATE");
        stage.StageWriteText(newDxf, "STAGED_NEW");
        string backupDir = stage.BackupDirectoryPath;

        // 1. Replace the staged NEW file with an unrelated file (atomic rename, so it is a different file).
        string replacement = newDxf + ".tmp";
        File.WriteAllText(replacement, "UNRELATED_REPLACEMENT");
        File.Delete(newDxf);
        File.Move(replacement, newDxf);

        // 2. Hard-link the staged EXISTING file from inside B: restoring through it would also rewrite B.
        string bundleAlias = Path.Combine(_bundleDir, "alias.dxf");
        Assert.True(TryCreateHardLink(bundleAlias, existingDxf), $"Could not create a hard link at '{bundleAlias}'.");
        try
        {
            stage.Rollback();

            Assert.Equal(2, stage.RollbackErrors.Count);
            Assert.True(stage.BackupDirectoryPreserved);
            Assert.Equal("UNRELATED_REPLACEMENT", File.ReadAllText(newDxf));
            Assert.Equal("STAGED_UPDATE", File.ReadAllText(bundleAlias));
            Assert.Equal("STAGED_UPDATE", File.ReadAllText(existingDxf));
        }
        finally
        {
            DeleteDirectoryQuietly(backupDir);
        }
    }

    [Fact]
    public void R4_F01_StageWrite_AncestorLinkToAnotherExternalDirectory_Rejected()
    {
        string unrelatedDir = Path.Combine(_tempRoot, "unrelated-target");
        Directory.CreateDirectory(unrelatedDir);
        string linkedParent = Path.Combine(_tempRoot, "linked-parent");
        Assert.True(TryCreateDirectoryLink(linkedParent, unrelatedDir), $"Could not create a directory link at '{linkedParent}'.");
        try
        {
            string target = Path.Combine(linkedParent, "sub", "KNZ_Ref_SiteMap.dxf");
            using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => stage.StageWriteText(target, "X"));
            Assert.Contains("symbolic link, junction, or reparse point", ex.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(unrelatedDir, "sub")));
        }
        finally
        {
            Directory.Delete(linkedParent, recursive: false);
        }
    }

    [Fact]
    public void R4_F01_CleanRollback_StillRestoresExistingAndDeletesNewFiles()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string newDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        File.WriteAllText(existingDxf, "ORIGINAL");

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        stage.StageWriteText(existingDxf, "STAGED_UPDATE");
        stage.StageWriteText(existingDxf, "STAGED_UPDATE_AGAIN");
        stage.StageWriteText(newDxf, "STAGED_NEW");
        stage.Rollback();

        Assert.False(stage.HasRollbackErrors);
        Assert.Equal("ORIGINAL", File.ReadAllText(existingDxf));
        Assert.False(File.Exists(newDxf));
    }

    [Fact]
    public void R4_F03_RevitRollbackFailureStatusOrException_IsRaisedWithThePrimaryFailure()
    {
        InvalidOperationException primary = new("Simulated Step 7 failure.");

        // 1. RollBack() returns a status other than RolledBack.
        KanizuBootstrapRollbackFailedException statusEx = Assert.Throws<KanizuBootstrapRollbackFailedException>(() =>
            KanizuBootstrapRevitRollback.Run<int>(
                () => throw primary,
                groupNeedsRollback: () => true,
                rollBack: () => "TransactionGroup.RollBack() returned Error instead of RolledBack."));
        Assert.Same(primary, statusEx.PrimaryFailure);
        Assert.True(statusEx.RevitRestorationFailed);
        Assert.Contains("returned Error", Assert.Single(statusEx.RevitRollbackFailures).Message, StringComparison.Ordinal);
        Assert.Contains("Simulated Step 7 failure.", statusEx.Message, StringComparison.Ordinal);
        Assert.Contains("Revit rollback FAILED", statusEx.Message, StringComparison.Ordinal);

        // 2. RollBack() throws.
        InvalidOperationException rollbackThrow = new("Revit refused to roll back.");
        KanizuBootstrapRollbackFailedException throwEx = Assert.Throws<KanizuBootstrapRollbackFailedException>(() =>
            KanizuBootstrapRevitRollback.Run<int>(
                () => throw primary,
                groupNeedsRollback: () => true,
                rollBack: () => throw rollbackThrow));
        Assert.Same(primary, throwEx.PrimaryFailure);
        Assert.Same(rollbackThrow, Assert.Single(throwEx.RevitRollbackFailures));

        // 3. Clean rollback: the original exception propagates unchanged.
        bool rolledBack = false;
        InvalidOperationException clean = Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapRevitRollback.Run<int>(
                () => throw primary,
                groupNeedsRollback: () => true,
                rollBack: () =>
                {
                    rolledBack = true;
                    return null;
                }));
        Assert.Same(primary, clean);
        Assert.True(rolledBack);

        // 4. Group already closed (e.g. assimilated): rollback is not attempted.
        bool attempted = false;
        Assert.Same(primary, Assert.Throws<InvalidOperationException>(() =>
            KanizuBootstrapRevitRollback.Run<int>(
                () => throw primary,
                groupNeedsRollback: () => false,
                rollBack: () =>
                {
                    attempted = true;
                    return null;
                })));
        Assert.False(attempted);
    }

    [Fact]
    public void R4_F03_RevitAndDxfRollbackFailures_PropagateTogetherThroughTheDxfStage()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        File.WriteAllText(existingDxf, "ORIGINAL");
        InvalidOperationException primary = new("Simulated level sync failure.");

        // 1. Revit rollback fails while the DXF rollback also fails: one exception carries all three.
        string? reported = null;
        string? backupDir = null;
        using (KanizuBootstrapExternalDxfStage stage = new(_bundleDir))
        {
            KanizuBootstrapRollbackFailedException ex = Assert.Throws<KanizuBootstrapRollbackFailedException>(() =>
                stage.ExecuteWithRollbackOnFailure(
                    () =>
                    {
                        stage.StageWriteText(existingDxf, "STAGED");
                        backupDir = stage.BackupDirectoryPath;
                        File.Delete(existingDxf);
                        Directory.CreateDirectory(existingDxf);
                        return KanizuBootstrapRevitRollback.Run<int>(
                            () => throw primary,
                            groupNeedsRollback: () => true,
                            rollBack: () => "TransactionGroup.RollBack() returned Failed instead of RolledBack.");
                    },
                    onFailure: (message, _, _) => reported = message));

            Assert.Same(primary, ex.PrimaryFailure);
            Assert.True(ex.RevitRestorationFailed);
            Assert.True(ex.DxfRestorationFailed);
            Assert.Equal(backupDir, ex.PreservedDxfBackupDirectory);
            Assert.Equal(ex.Message, reported);
            Assert.Contains("Revit rollback FAILED", ex.Message, StringComparison.Ordinal);
            Assert.Contains("External DXF rollback", ex.Message, StringComparison.Ordinal);
        }

        Directory.Delete(existingDxf);
        DeleteDirectoryQuietly(backupDir);

        // 2. Revit rollback fails but the DXF rollback succeeds: the Revit failure still surfaces.
        File.WriteAllText(existingDxf, "ORIGINAL");
        using (KanizuBootstrapExternalDxfStage stage = new(_bundleDir))
        {
            KanizuBootstrapRollbackFailedException ex = Assert.Throws<KanizuBootstrapRollbackFailedException>(() =>
                stage.ExecuteWithRollbackOnFailure(
                    () =>
                    {
                        stage.StageWriteText(existingDxf, "STAGED");
                        return KanizuBootstrapRevitRollback.Run<int>(
                            () => throw primary,
                            groupNeedsRollback: () => true,
                            rollBack: () => throw new InvalidOperationException("RollBack threw."));
                    }));

            Assert.Same(primary, ex.PrimaryFailure);
            Assert.True(ex.RevitRestorationFailed);
            Assert.False(ex.DxfRestorationFailed);
        }

        Assert.Equal("ORIGINAL", File.ReadAllText(existingDxf));
    }

    [Fact]
    public void R4_F10_SourceCanonicalIdsContainingHostSeparator_RejectedInParserAndPreflight()
    {
        const string header =
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:B1F\",\"ordinal\":-1,\"name\":\"B1F\",\"z_m\":-4.5},{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}],";
        const string ring = "\"ring_xy\":[[0,0],[4,0],[4,2],[0,2],[0,0]],\"area_m2\":8.0,\"reason\":\"flight_upper\",\"source_unit_id\":\"u1\"";

        // Astra probe: two source voids 'v' and 'v::host:501'.
        string collidingVoids = header + "\"flights\":[],\"shafts\":[],\"voided_openings\":[" +
            "{\"id\":\"v\",\"level_id\":\"level:1F\"," + ring + "}," +
            "{\"id\":\"v::host:501\",\"level_id\":\"level:1F\"," + ring + "}]}";
        InvalidDataException parseEx = Assert.Throws<InvalidDataException>(() => VerticalCirculationParser.ParseJson(collidingVoids));
        Assert.Contains("v::host:501", parseEx.Message, StringComparison.Ordinal);
        Assert.Contains("reserved", parseEx.Message, StringComparison.Ordinal);

        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        File.WriteAllText(Path.Combine(handoverDir, "vert-host-collision.json"), collidingVoids, Encoding.UTF8);
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: true, verticalCirculationPath: "handover/vert-host-collision.json");
        KanizuBootstrapPreflightException preflightEx = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(loaded, new KanizuBootstrapSyncOptions { IncludeShellImport = false, IncludeVerticalImport = true }));
        Assert.Equal("BS-HO-VERTICAL-INVALID", preflightEx.Code);
        Assert.Contains("v::host:501", preflightEx.Message, StringComparison.Ordinal);

        // The separator is reserved in every source id kind, not only voids.
        string flight = header + "\"flights\":[{\"id\":\"f::host:1\",\"recipe\":\"stairs\",\"shape\":\"straight\",\"lower_level_id\":\"level:B1F\",\"upper_level_id\":\"level:1F\",\"z0_m\":-4.5,\"z1_m\":0.0,\"obb\":{\"center_xy\":[0,0],\"u_axis\":[1,0],\"half_len_m\":3.0,\"half_width_m\":1.0}}],\"shafts\":[],\"voided_openings\":[]}";
        Assert.Throws<InvalidDataException>(() => VerticalCirculationParser.ParseJson(flight));
        string shaft = header + "\"flights\":[],\"shafts\":[{\"id\":\"s::host:1\",\"stop_level_ids\":[\"level:B1F\",\"level:1F\"],\"min_z_m\":-4.5,\"max_z_m\":0.0,\"obb\":{\"center_xy\":[10,0],\"u_axis\":[1,0],\"half_len_m\":1.2,\"half_width_m\":1.0}}],\"voided_openings\":[]}";
        Assert.Throws<InvalidDataException>(() => VerticalCirculationParser.ParseJson(shaft));

        // A plain void id still parses.
        string plain = header + "\"flights\":[],\"shafts\":[],\"voided_openings\":[{\"id\":\"v\",\"level_id\":\"level:1F\"," + ring + "}]}";
        Assert.Single(VerticalCirculationParser.ParseJson(plain).VoidedOpenings);
    }

    [Fact]
    public void R4_F11_LegacyMigration_KeepsMissingSecondaryOpening_PlanStaysUpdateBeforeAndAfterMigration()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        VerticalCirculationDocument vertDoc = VerticalCirculationParser.ParseJson(
            "{\"schema\":\"kanizu.vertical-circulation\",\"schema_version\":1,\"station_name\":\"Synthetic Station\",\"origin_wgs84\":{\"lon\":139.83333333,\"lat\":36.0,\"height_m\":10.8},\"origin_tp_m\":10.8," +
            "\"levels\":[{\"level_id\":\"level:1F\",\"ordinal\":0,\"name\":\"1F\",\"z_m\":0.0}]," +
            "\"flights\":[],\"shafts\":[]," +
            "\"voided_openings\":[{\"id\":\"void:1f:st1\",\"level_id\":\"level:1F\",\"ring_xy\":[[0,0],[4,0],[4,2],[0,2],[0,0]],\"area_m2\":8.0,\"reason\":\"flight_upper\",\"source_unit_id\":\"u1\"}]}");
        VerticalImportTargetLevel[] targets = { new(101, "uid-level-1f", "1F", 0.0d, gisLevelId: "level:1F", shortName: "1F", ordinal: 0) };
        string voidHash = Assert.Single(VerticalImportPlanner.Plan(vertDoc, targets).Voids).ContentHash;

        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        string vertPath = Path.Combine(handoverDir, "vertical_circulation.json");
        VerticalImportLinkFile sidecar = new()
        {
            Source = new VerticalImportLinkSource { Path = vertPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<VerticalImportLinkElement>
            {
                new() { CanonicalId = "void:1f:st1", Kind = "void", GisId = "u1", ElementUniqueId = "uid-void-primary", ElementId = 4001, BuildMode = "Opening", ContentHash = voidHash },
                new() { CanonicalId = "void:1f:st1::host:502", Kind = "void", GisId = "u1", ElementUniqueId = "uid-void-host-502", ElementId = 4003, BuildMode = "Opening", ContentHash = voidHash },
            },
        };
        sidecar.Save(VerticalImportLinkFile.PathFor(vertPath));

        // Live primary opening, deleted secondary opening.
        Func<string, LiveRevitElementDescriptor?> liveDoc = uid => uid == "uid-void-primary"
            ? StampedVerticalElement(uid, "Opening", "OST_FloorOpening", "void:1f:st1")
            : null;
        VerticalImportPlanOptions planOptions = new()
        {
            UpdateExistingOnChange = false,
            ElementExistsByUniqueId = uid => liveDoc(uid) is not null,
        };

        VerticalImportElementAction original = VerticalImportPlanner.Plan(vertDoc, targets, options: planOptions, existingLinkFile: sidecar).Voids[0].Action;

        HandoverLinkResolutionResult<VerticalImportLinkFile> migrated = KanizuBootstrapLegacySidecarMigrator.ResolveVerticalLink(
            modelOwnedLinkJson: null,
            handoverFilePath: vertPath,
            manifest: loaded.Manifest,
            isExistingProjectSync: true,
            resolveLiveElement: liveDoc);
        VerticalImportElementAction afterMigration = VerticalImportPlanner.Plan(vertDoc, targets, options: planOptions, existingLinkFile: migrated.LinkFile).Voids[0].Action;

        Assert.Equal(VerticalImportElementAction.Update, original);
        Assert.Equal(original, afterMigration);
        Assert.Equal(1, migrated.MissingElementCount);
        Assert.Equal(1, migrated.LiveMatchedCount);
        Assert.Contains(migrated.LinkFile!.Elements, e => e.CanonicalId == "void:1f:st1::host:502");
    }

    [Fact]
    public void R4_F11_PartialMultiHostVoidCut_IsFailedAndRolledBack_NeverUpdated()
    {
        long[] hosts = { 501, 502 };

        // Astra probe: host 501 cuts, host 502 fails.
        bool committed = false;
        bool rolledBack = false;
        VoidHostCutResult<FakeElement> partial = VoidHostCutPolicy.CutAllOrNothing(
            hosts,
            hostId => hostId == 502 ? throw new InvalidOperationException("Revit could not cut floor 502.") : new FakeElement("uid-opening-" + hostId),
            _ => true,
            () =>
            {
                committed = true;
                return null;
            },
            () => rolledBack = true);
        Assert.False(partial.Succeeded);
        Assert.Empty(partial.Openings);
        Assert.False(committed);
        Assert.True(rolledBack);
        Assert.Contains(partial.Errors, e => e.IndexOf("Floor 502", StringComparison.Ordinal) >= 0);
        Assert.Contains("1 of 2", partial.Errors[0], StringComparison.Ordinal);

        // A created opening that cannot be found again also fails the whole void.
        rolledBack = false;
        VoidHostCutResult<FakeElement> ghost = VoidHostCutPolicy.CutAllOrNothing(
            hosts,
            hostId => new FakeElement("uid-opening-" + hostId),
            opening => opening.UniqueId != "uid-opening-502",
            () => null,
            () => rolledBack = true);
        Assert.False(ghost.Succeeded);
        Assert.True(rolledBack);

        // A refused commit fails the whole void.
        rolledBack = false;
        VoidHostCutResult<FakeElement> refused = VoidHostCutPolicy.CutAllOrNothing(
            hosts,
            hostId => new FakeElement("uid-opening-" + hostId),
            _ => true,
            () => "Revit did not commit (status: RolledBack).",
            () => rolledBack = true);
        Assert.False(refused.Succeeded);
        Assert.True(rolledBack);

        // All hosts cut and verified: every opening is returned in host order.
        VoidHostCutResult<FakeElement> full = VoidHostCutPolicy.CutAllOrNothing(
            hosts,
            hostId => new FakeElement("uid-opening-" + hostId),
            _ => true,
            () => null,
            () => throw new InvalidOperationException("must not roll back"));
        Assert.True(full.Succeeded);
        Assert.Equal(new[] { 501L, 502L }, full.Openings.Select(o => o.HostId).ToArray());

        // The outcome verifier now checks existence of Created/Updated items, including every ::host: opening.
        Dictionary<string, IReadOnlyList<string>> linked = new(StringComparer.Ordinal)
        {
            ["void:1f:st1"] = new[] { "uid-opening-501", "uid-opening-502" },
        };
        (string Id, string Kind, string Action, string Status, string Message, string? UniqueId)[] updated =
        {
            ("void:1f:st1", "void", "Update", "Updated", "Cut 2 host floor(s).", "uid-opening-501"),
        };
        KanizuBootstrapPreflightException missingSecondary = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome("vertical-circulation", 0, updated, uid => uid == "uid-opening-501", linked));
        Assert.Equal("BS-HO-APPLY", missingSecondary.Code);
        Assert.Contains("uid-opening-502", missingSecondary.Message, StringComparison.Ordinal);
        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome("vertical-circulation", 0, updated, _ => true, linked);

        (string Id, string Kind, string Action, string Status, string Message, string? UniqueId)[] createdGhost =
        {
            ("w1", "wall", "Create", "Created", "Created", "uid-ghost-wall"),
        };
        Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.ValidateApplyOutcome("station-shell", 0, createdGhost, _ => false, null));
    }

    [Fact]
    public void R4_F11_FailedDeletion_ThrowsInsteadOfLeavingAnOrphan()
    {
        VerticalImportLinkElement entry = new() { CanonicalId = "void:1f:st1", Kind = "void", ElementUniqueId = "uid-old-opening", ElementId = 4001, BuildMode = "Opening" };
        FakeDocument doc = new();
        doc.Add(new FakeElement("uid-old-opening"), StampedVerticalElement("uid-old-opening", "Opening", "OST_FloorOpening", "void:1f:st1"));

        // 1. delete() silently does nothing: the element still exists afterwards -> explicit failure.
        InvalidOperationException survived = Assert.Throws<InvalidOperationException>(() =>
            KanizuLinkedElementGuard.DeleteOwnedVerticalElement(entry, doc.Get, doc.Describe, _ => { }));
        Assert.Contains("still exists after deletion", survived.Message, StringComparison.Ordinal);

        // 2. delete() throws -> explicit failure that names the element.
        InvalidOperationException threw = Assert.Throws<InvalidOperationException>(() =>
            KanizuLinkedElementGuard.DeleteOwnedVerticalElement(entry, doc.Get, doc.Describe, _ => throw new InvalidOperationException("Revit refused.")));
        Assert.Contains("uid-old-opening", threw.Message, StringComparison.Ordinal);
        Assert.Contains("Revit refused.", threw.Message, StringComparison.Ordinal);

        // 3. A real delete succeeds and is verified; a second delete reports the element already absent.
        Assert.True(KanizuLinkedElementGuard.DeleteOwnedVerticalElement(entry, doc.Get, doc.Describe, doc.Delete));
        Assert.Null(doc.Get("uid-old-opening"));
        Assert.False(KanizuLinkedElementGuard.DeleteOwnedVerticalElement(entry, doc.Get, doc.Describe, doc.Delete));
    }

    [Fact]
    public void R4_F12_Adoption_SidecarOmittingGisIds_RejectsWallCarryingDifferentLiveGisIds()
    {
        LoadedKanizuBootstrap loaded = LoadSyntheticManifest(checkFilesExist: false);
        string handoverDir = Path.Combine(_bundleDir, "handover");
        Directory.CreateDirectory(handoverDir);
        string shellPath = Path.Combine(handoverDir, "station_shell.json");
        new ShellImportLinkFile
        {
            Source = new ShellImportLinkSource { Path = shellPath, StationName = "Synthetic Station", ProjectEpsg = 6677 },
            Elements = new List<ShellImportLinkElement>
            {
                new() { CanonicalId = "w1", Kind = "wall", ElementUniqueId = "uid-someone-elses-wall", ElementId = 1001, BuildMode = "NativeBasicWall", ContentHash = "h1" },
            },
        }.Save(ShellImportLinkFile.PathFor(shellPath));

        // Astra probe: the sidecar omits GIS ids; the live wall carries DIFFERENT GIS ids.
        KanizuBootstrapPreflightException ex = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handoverFilePath: shellPath,
                manifest: loaded.Manifest,
                isExistingProjectSync: true,
                resolveLiveElement: uid => new LiveRevitElementDescriptor(uid, "Wall", "OST_Walls", gisId: "other-wall", gisRevitKey: "other-key")));
        Assert.Equal("BS-LINK-LEGACY-MISMATCH", ex.Code);
        Assert.Contains("omits gisId", ex.Message, StringComparison.Ordinal);

        // A GIS key the sidecar omits is rejected on its own too.
        ShellImportLinkElement withGisId = new() { CanonicalId = "w1", Kind = "wall", GisId = "w1", ElementUniqueId = "u", BuildMode = "NativeBasicWall" };
        Assert.False(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForShellLink(
            withGisId, new LiveRevitElementDescriptor("u", "Wall", "OST_Walls", gisId: "w1", gisRevitKey: "unexpected-key"), out string? keyReason));
        Assert.Contains("omits gisRevitKey", keyReason, StringComparison.Ordinal);
    }

    [Fact]
    public void R4_F12_Deletion_RejectsUnstampedWallAndUnrelatedFloorOpening()
    {
        ShellImportLinkElement wallEntry = new() { CanonicalId = "w1", Kind = "wall", GisId = "w1", ElementUniqueId = "uid-wall", BuildMode = "NativeBasicWall" };
        VerticalImportLinkElement voidEntry = new() { CanonicalId = "void:1f:st1", Kind = "void", GisId = "u1", ElementUniqueId = "uid-opening", BuildMode = "Opening" };

        // Astra probe: an unstamped wall and an unrelated floor opening (class Opening only).
        Assert.False(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForShellLink(
            wallEntry, new LiveRevitElementDescriptor("uid-wall", "Wall", "OST_Walls"), out string? wallReason));
        Assert.Contains("no Kanizu ownership evidence", wallReason, StringComparison.Ordinal);
        Assert.False(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForVerticalLink(
            voidEntry, new LiveRevitElementDescriptor("uid-opening", "Opening", "OST_FloorOpening"), out string? openingReason));
        Assert.Contains("no Kanizu ownership evidence", openingReason, StringComparison.Ordinal);

        // Stamps for another link key or another owner are contradictions, not evidence.
        Assert.False(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForVerticalLink(
            voidEntry, StampedVerticalElement("uid-opening", "Opening", "OST_FloorOpening", "void:1f:st1::host:501"), out _));
        Assert.False(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForVerticalLink(
            voidEntry, StampedShellElement("uid-opening", "Opening", "OST_FloorOpening", "void:1f:st1"), out _));

        // The guard used by both import handlers never deletes either element.
        FakeDocument doc = new();
        doc.Add(new FakeElement("uid-wall"), new LiveRevitElementDescriptor("uid-wall", "Wall", "OST_Walls"));
        doc.Add(new FakeElement("uid-opening"), new LiveRevitElementDescriptor("uid-opening", "Opening", "OST_FloorOpening"));
        Assert.Throws<InvalidOperationException>(() => KanizuLinkedElementGuard.DeleteOwnedShellElement(wallEntry, doc.Get, doc.Describe, doc.Delete));
        Assert.Throws<InvalidOperationException>(() => KanizuLinkedElementGuard.DeleteOwnedVerticalElement(voidEntry, doc.Get, doc.Describe, doc.Delete));
        Assert.Equal(0, doc.DeleteCount);

        // Legitimately stamped Kanizu elements are still accepted.
        Assert.True(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForShellLink(
            wallEntry, new LiveRevitElementDescriptor("uid-wall", "Wall", "OST_Walls", gisId: "w1"), out _));
        Assert.True(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForShellLink(
            wallEntry, StampedShellElement("uid-wall", "Wall", "OST_Walls", "w1"), out _));
        Assert.True(KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForVerticalLink(
            voidEntry, StampedVerticalElement("uid-opening", "Opening", "OST_FloorOpening", "void:1f:st1"), out _));
    }

    [Fact]
    public void R4_F12_ResolveExistingWall_WrongClassUniqueIdNeverFallsBackToNumericElementId()
    {
        // ElementId 4242 names a stamped Kanizu wall, but the link's populated UniqueId resolves to a Level.
        ShellImportLinkElement entry = new() { CanonicalId = "w1", Kind = "wall", GisId = "w1", ElementUniqueId = "uid-actually-a-level", ElementId = 4242, BuildMode = "NativeBasicWall" };
        FakeDocument doc = new();
        doc.Add(new FakeElement("uid-actually-a-level"), new LiveRevitElementDescriptor("uid-actually-a-level", "Level", "OST_Levels"));
        doc.Add(new FakeElement("uid-wall-4242"), StampedShellElement("uid-wall-4242", "Wall", "OST_Walls", "w1"));

        Assert.Null(KanizuLinkedElementGuard.ResolveOwnedShellElement(entry, doc.Get, doc.Describe));
        Assert.Equal(new[] { "uid-actually-a-level" }, doc.Lookups.ToArray());

        // A UniqueId that resolves to another owner's wall is also refused.
        entry.ElementUniqueId = "uid-wall-4242";
        entry.CanonicalId = "w2";
        Assert.Null(KanizuLinkedElementGuard.ResolveOwnedShellElement(entry, doc.Get, doc.Describe));

        // Positive control: the right stamped wall resolves.
        entry.CanonicalId = "w1";
        Assert.NotNull(KanizuLinkedElementGuard.ResolveOwnedShellElement(entry, doc.Get, doc.Describe));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void R4_F12_BlankUniqueIdMappings_NeverResolveOrDeleteByNumericElementId(string? blankUniqueId)
    {
        FakeDocument doc = new();
        doc.Add(new FakeElement("uid-4001"), StampedShellElement("uid-4001", "Wall", "OST_Walls", "w1"));

        ShellImportLinkElement shellEntry = new() { CanonicalId = "w1", Kind = "wall", ElementUniqueId = blankUniqueId!, ElementId = 4001, BuildMode = "NativeBasicWall" };
        VerticalImportLinkElement vertEntry = new() { CanonicalId = "st1", Kind = "stairs", ElementUniqueId = blankUniqueId!, ElementId = 4001, BuildMode = "NativeStraightRuns" };

        Assert.Null(KanizuLinkedElementGuard.ResolveOwnedShellElement(shellEntry, doc.Get, doc.Describe));
        Assert.Null(KanizuLinkedElementGuard.ResolveOwnedVerticalElement(vertEntry, doc.Get, doc.Describe));

        InvalidOperationException shellEx = Assert.Throws<InvalidOperationException>(() =>
            KanizuLinkedElementGuard.DeleteOwnedShellElement(shellEntry, doc.Get, doc.Describe, doc.Delete));
        InvalidOperationException vertEx = Assert.Throws<InvalidOperationException>(() =>
            KanizuLinkedElementGuard.DeleteOwnedVerticalElement(vertEntry, doc.Get, doc.Describe, doc.Delete));
        Assert.Contains("numeric ElementId is never trusted", shellEx.Message, StringComparison.Ordinal);
        Assert.Contains("numeric ElementId is never trusted", vertEx.Message, StringComparison.Ordinal);

        Assert.Empty(doc.Lookups);
        Assert.Equal(0, doc.DeleteCount);
        Assert.NotNull(doc.Get("uid-4001"));
    }

    /// <summary>Revit test double: elements addressable only by UniqueId, as the import handlers see them through the guard.</summary>
    private sealed class FakeElement
    {
        public FakeElement(string uniqueId) => UniqueId = uniqueId;

        public string UniqueId { get; }
    }

    private sealed class FakeDocument
    {
        private readonly Dictionary<string, (FakeElement Element, LiveRevitElementDescriptor Descriptor)> _byUniqueId = new(StringComparer.Ordinal);

        public List<string> Lookups { get; } = new();

        public int DeleteCount { get; private set; }

        public void Add(FakeElement element, LiveRevitElementDescriptor descriptor) => _byUniqueId[element.UniqueId] = (element, descriptor);

        public FakeElement? Get(string uniqueId)
        {
            Lookups.Add(uniqueId);
            return _byUniqueId.TryGetValue(uniqueId, out var found) ? found.Element : null;
        }

        public LiveRevitElementDescriptor Describe(FakeElement element) => _byUniqueId[element.UniqueId].Descriptor;

        public void Delete(FakeElement element)
        {
            DeleteCount++;
            _byUniqueId.Remove(element.UniqueId);
        }
    }

    // -------------------------------------------------------------------------
    // Synthetic Helpers (Zero Private Station Data)
    // -------------------------------------------------------------------------

    private LoadedKanizuBootstrap LoadSyntheticManifest(
        bool checkFilesExist,
        string? stationUuid = SyntheticStationUuid,
        string? modelId = "",
        int? anchorRevision = 1,
        int projectEpsg = 6677,
        int? verticalDatumEpsg = 6695,
        string? northReference = "gridNorth",
        double eastingM = 100.0d,
        double northingM = 200.0d,
        double elevationTpM = 10.8d,
        double trueNorthAngleDeg = 0.0d,
        double latitude = 36.0d,
        double longitude = 139.833333333d,
        int ordinal1f = 0,
        string[]? handoverLabels1f = null,
        string[]? handoverLabelsB1f = null,
        string? stationShellPath = null,
        string? verticalCirculationPath = null)
    {
        string json = BuildSyntheticManifestJson(
            stationUuid,
            modelId,
            anchorRevision,
            projectEpsg,
            verticalDatumEpsg,
            northReference,
            eastingM,
            northingM,
            elevationTpM,
            trueNorthAngleDeg,
            latitude,
            longitude,
            ordinal1f,
            handoverLabels1f,
            handoverLabelsB1f,
            stationShellPath,
            verticalCirculationPath);

        return KanizuBootstrapManifestLoader.ParseAndValidate(json, _bundleDir, checkFilesExist: checkFilesExist);
    }

    private static string BuildSyntheticManifestJson(
        string? stationUuid = SyntheticStationUuid,
        string? modelId = "",
        int? anchorRevision = 1,
        int projectEpsg = 6677,
        int? verticalDatumEpsg = 6695,
        string? northReference = "gridNorth",
        double eastingM = 100.0d,
        double northingM = 200.0d,
        double elevationTpM = 10.8d,
        double trueNorthAngleDeg = 0.0d,
        double latitude = 36.0d,
        double longitude = 139.833333333d,
        int ordinal1f = 0,
        string[]? handoverLabels1f = null,
        string[]? handoverLabelsB1f = null,
        string? stationShellPath = null,
        string? verticalCirculationPath = null)
    {
        StringBuilder sb = new();
        sb.AppendLine("{");
        sb.AppendLine("  \"schema\": \"kanizu.revit-bootstrap\",");
        sb.AppendLine("  \"schemaVersion\": 1,");
        sb.AppendLine("  \"stationId\": \"synthetic\",");
        if (stationUuid is not null)
        {
            sb.AppendLine($"  \"stationUuid\": \"{stationUuid}\",");
        }

        sb.AppendLine("  \"stationName\": \"Synthetic Station\",");
        if (modelId is not null)
        {
            sb.AppendLine($"  \"modelId\": \"{modelId}\",");
        }

        if (anchorRevision.HasValue)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"anchorRevision\": {0},", anchorRevision.Value));
        }

        sb.AppendLine("  \"crs\": {");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"projectEpsg\": {0},", projectEpsg));
        if (verticalDatumEpsg.HasValue)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"verticalDatumEpsg\": {0},", verticalDatumEpsg.Value));
        }

        if (northReference is not null)
        {
            sb.AppendLine($"    \"northReference\": \"{northReference}\",");
        }

        sb.AppendLine("    \"combinedScaleFactor\": 0.9999,");
        sb.AppendLine("    \"meridianConvergenceRad\": 0.0");
        sb.AppendLine("  },");

        sb.AppendLine("  \"anchor\": {");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"latitude\": {0:R},", latitude));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"longitude\": {0:R},", longitude));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"eastingM\": {0:R},", eastingM));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"northingM\": {0:R},", northingM));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"elevationTpM\": {0:R},", elevationTpM));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"trueNorthAngleDeg\": {0:R}", trueNorthAngleDeg));
        sb.AppendLine("  },");

        sb.AppendLine("  \"levels\": [");
        sb.AppendLine("    {");
        sb.AppendLine("      \"id\": \"level:B1F\",");
        sb.AppendLine("      \"name\": \"B1F\",");
        sb.AppendLine("      \"ordinal\": -1,");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      \"elevationTpM\": {0:R},", elevationTpM - 4.5d));
        if (handoverLabelsB1f is not null)
        {
            sb.AppendLine("      \"handoverLabels\": [" + string.Join(", ", handoverLabelsB1f.Select(l => $"\"{l}\"")) + "],");
        }

        sb.AppendLine("      \"gdb2dGeoJsonPath\": \"gdb-2d/b1f.geojson\"");
        sb.AppendLine("    },");
        sb.AppendLine("    {");
        sb.AppendLine("      \"id\": \"level:1F\",");
        sb.AppendLine("      \"name\": \"1F\",");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      \"ordinal\": {0},", ordinal1f));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "      \"elevationTpM\": {0:R},", elevationTpM));
        if (handoverLabels1f is not null)
        {
            sb.AppendLine("      \"handoverLabels\": [" + string.Join(", ", handoverLabels1f.Select(l => $"\"{l}\"")) + "],");
        }

        sb.AppendLine("      \"gdb2dGeoJsonPath\": \"gdb-2d/1f.geojson\"");
        sb.AppendLine("    }");
        sb.AppendLine("  ],");

        sb.AppendLine("  \"siteMap\": {");
        sb.AppendLine("    \"geoJsonPath\": \"site-map/site-map.geojson\",");
        sb.AppendLine("    \"dxfFileName\": \"KNZ_Ref_SiteMap.dxf\",");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "    \"elevationTpM\": {0:R}", elevationTpM));
        sb.AppendLine("  },");

        sb.AppendLine("  \"handover\": {");
        List<string> hoFields = new();
        if (stationShellPath is not null)
        {
            hoFields.Add($"    \"stationShellPath\": \"{stationShellPath}\"");
        }

        if (verticalCirculationPath is not null)
        {
            hoFields.Add($"    \"verticalCirculationPath\": \"{verticalCirculationPath}\"");
        }

        sb.AppendLine(string.Join(",\n", hoFields));
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static KanizuBootstrapExistingDocumentState BuildAdoptedDocumentState(
        string? stationUuid = SyntheticStationUuid,
        string? modelId = SyntheticModelId,
        int anchorRevision = 1,
        int projectEpsg = 6677,
        int? verticalDatumEpsg = 6695,
        NorthReference? northReference = NorthReference.GridNorth,
        double eastingM = 100.0d,
        double northingM = 200.0d,
        double elevationTpM = 10.8d,
        double trueNorthAngleDeg = 0.0d,
        double latitude = 36.0d,
        double longitude = 139.833333333d)
    {
        double angleRad = trueNorthAngleDeg * (Math.PI / 180.0d);
        SampledSharedCoordinateTransformSnapshot transform = new()
        {
            ActiveProjectLocationName = "Internal",
            ActiveProjectLocationUniqueId = "loc-uid-1",
            SiteLatitudeDeg = latitude,
            SiteLongitudeDeg = longitude,
            SurveyPointEastWestMeters = eastingM,
            SurveyPointNorthSouthMeters = northingM,
            SurveyPointElevationMeters = elevationTpM,
            TrueNorthAngleRadians = angleRad,
        };

        return new KanizuBootstrapExistingDocumentState
        {
            IsPopulatedDocument = true,
            IsGeoreferenced = true,
            ExistingStationUuid = stationUuid,
            ExistingStationId = "synthetic",
            ExistingStationName = "Synthetic Station",
            ExistingModelId = modelId,
            ExistingProjectEpsg = projectEpsg,
            ExistingVerticalDatumEpsg = verticalDatumEpsg,
            ExistingNorthReference = northReference,
            AdoptedAnchor = new AdoptedBootstrapAnchorSnapshot
            {
                ProjectEpsg = projectEpsg,
                VerticalDatumEpsg = verticalDatumEpsg,
                NorthReference = northReference,
                AnchorRevision = anchorRevision,
                Latitude = latitude,
                Longitude = longitude,
                EastingMeters = eastingM,
                NorthingMeters = northingM,
                ElevationTpMeters = elevationTpM,
                TrueNorthAngleDeg = trueNorthAngleDeg,
            },
            PersistedTransform = new SampledSharedCoordinateTransformSnapshot
            {
                ActiveProjectLocationName = transform.ActiveProjectLocationName,
                ActiveProjectLocationUniqueId = transform.ActiveProjectLocationUniqueId,
                SiteLatitudeDeg = transform.SiteLatitudeDeg,
                SiteLongitudeDeg = transform.SiteLongitudeDeg,
                SurveyPointEastWestMeters = transform.SurveyPointEastWestMeters,
                SurveyPointNorthSouthMeters = transform.SurveyPointNorthSouthMeters,
                SurveyPointElevationMeters = transform.SurveyPointElevationMeters,
                TrueNorthAngleRadians = transform.TrueNorthAngleRadians,
            },
            LiveTransform = transform,
            ExistingLevels = new List<ExistingBootstrapLevelSnapshot>
            {
                new()
                {
                    ElementId = 100,
                    UniqueId = "uid-level-b1f",
                    Name = "B1F",
                    InternalElevationMeters = -4.5d,
                    GisLevelId = "level:B1F",
                    GisShortName = "B1F",
                    GisOrdinal = -1,
                    FloorPlanViewId = 200,
                    FloorPlanViewName = "B1F",
                },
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
        };
    }

    // -------------------------------------------------------------------------
    // Round-5 Audit Regression Tests (F1 backup integrity, F11B host discovery): one test per Astra round-4 probe.
    // -------------------------------------------------------------------------

    private enum BackupTamper
    {
        SymlinkToDecoy,
        HardLinkToDecoy,
        TruncatedInPlace,
    }

    [Fact]
    public void R5_F01_Rollback_BackupReplacedBySymlink_DestinationPresent_RefusesAndPreservesBackup()
    {
        AssertTamperedBackupIsRefused(BackupTamper.SymlinkToDecoy, destinationPresent: true);
    }

    [Fact]
    public void R5_F01_Rollback_BackupReplacedBySymlink_DestinationAbsent_RefusesAndPreservesBackup()
    {
        AssertTamperedBackupIsRefused(BackupTamper.SymlinkToDecoy, destinationPresent: false);
    }

    [Fact]
    public void R5_F01_Rollback_BackupReplacedByHardLink_DestinationPresent_RefusesAndPreservesBackup()
    {
        AssertTamperedBackupIsRefused(BackupTamper.HardLinkToDecoy, destinationPresent: true);
    }

    [Fact]
    public void R5_F01_Rollback_BackupReplacedByHardLink_DestinationAbsent_RefusesAndPreservesBackup()
    {
        AssertTamperedBackupIsRefused(BackupTamper.HardLinkToDecoy, destinationPresent: false);
    }

    [Fact]
    public void R5_F01_Rollback_BackupTruncated_DestinationPresent_RefusesAndPreservesBackup()
    {
        AssertTamperedBackupIsRefused(BackupTamper.TruncatedInPlace, destinationPresent: true);
    }

    [Fact]
    public void R5_F01_Rollback_BackupTruncated_DestinationAbsent_RefusesAndPreservesBackup()
    {
        AssertTamperedBackupIsRefused(BackupTamper.TruncatedInPlace, destinationPresent: false);
    }

    [Fact]
    public void R5_F01_Rollback_UntamperedBackup_RestoresOriginalBytesWithDestinationPresentOrAbsent()
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string presentDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        string absentDxf = Path.Combine(externalDir, "KNZ_Ref_GDB_1F.dxf");
        byte[] presentOriginal = Encoding.ASCII.GetBytes("0\nSECTION\nORIGINAL_PRESENT\n0\nEOF\n");
        byte[] absentOriginal = Encoding.ASCII.GetBytes("0\nSECTION\nORIGINAL_ABSENT\n0\nEOF\n");
        File.WriteAllBytes(presentDxf, presentOriginal);
        File.WriteAllBytes(absentDxf, absentOriginal);

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        stage.StageWriteText(presentDxf, "STAGED_PRESENT");
        stage.StageWriteText(absentDxf, "STAGED_ABSENT");
        File.Delete(absentDxf);
        stage.Rollback();

        Assert.False(stage.HasRollbackErrors, stage.FormatRollbackErrorReport());
        Assert.False(stage.BackupDirectoryPreserved);
        Assert.Equal(presentOriginal, File.ReadAllBytes(presentDxf));
        Assert.Equal(absentOriginal, File.ReadAllBytes(absentDxf));
    }

    private void AssertTamperedBackupIsRefused(BackupTamper tamper, bool destinationPresent)
    {
        string externalDir = KanizuBootstrapDxfPathResolver.GetDefaultExternalDirectory(_bundleDir);
        Directory.CreateDirectory(externalDir);
        string existingDxf = Path.Combine(externalDir, "KNZ_Ref_SiteMap.dxf");
        byte[] originalBytes = Encoding.ASCII.GetBytes("0\nSECTION\nORIGINAL_EXTERNAL\n0\nEOF\n");
        byte[] stagedBytes = Encoding.ASCII.GetBytes("0\nSECTION\nSTAGED_UPDATE\n0\nEOF\n");
        File.WriteAllBytes(existingDxf, originalBytes);

        using KanizuBootstrapExternalDxfStage stage = new(_bundleDir);
        stage.StageWrite(existingDxf, path => File.WriteAllBytes(path, stagedBytes));
        string backupDir = stage.BackupDirectoryPath;
        string backupFile = Assert.Single(Directory.GetFiles(backupDir, "*.bak"));
        Assert.Equal(originalBytes, File.ReadAllBytes(backupFile));

        // Astra probe: swap the backup for wrong bytes, then roll back.
        string decoy = Path.Combine(_tempRoot, "decoy-" + tamper + ".dxf");
        byte[] wrongBytes = Encoding.ASCII.GetBytes("0\nSECTION\nATTACKER_BYTES\n0\nEOF\n");
        File.WriteAllBytes(decoy, wrongBytes);
        string expectedError;
        switch (tamper)
        {
            case BackupTamper.SymlinkToDecoy:
                File.Delete(backupFile);
                Assert.True(TryCreateFileSymlink(backupFile, decoy), $"Could not create a file symlink at '{backupFile}'.");
                expectedError = "symbolic link, junction, or reparse point";
                break;
            case BackupTamper.HardLinkToDecoy:
                File.Delete(backupFile);
                Assert.True(TryCreateHardLink(backupFile, decoy), $"Could not create a hard link at '{backupFile}'.");
                expectedError = "was substituted after staging";
                break;
            default:
                File.WriteAllBytes(backupFile, originalBytes.Take(originalBytes.Length / 2).ToArray());
                expectedError = "no longer holds the content";
                break;
        }

        if (!destinationPresent)
        {
            File.Delete(existingDxf);
        }

        try
        {
            stage.Rollback();

            string error = Assert.Single(stage.RollbackErrors);
            Assert.Contains(existingDxf, error, StringComparison.Ordinal);
            Assert.Contains(expectedError, error, StringComparison.Ordinal);
            Assert.True(stage.HasRollbackErrors);
            Assert.Contains(backupDir, stage.FormatRollbackErrorReport(), StringComparison.Ordinal);
            Assert.True(stage.BackupDirectoryPreserved);
            Assert.True(Directory.Exists(backupDir));
            if (destinationPresent)
            {
                Assert.Equal(stagedBytes, File.ReadAllBytes(existingDxf));
            }
            else
            {
                Assert.False(File.Exists(existingDxf));
            }

            Assert.Equal(wrongBytes, File.ReadAllBytes(decoy));
        }
        finally
        {
            DeleteDirectoryQuietly(backupDir);
        }
    }

    private sealed class SyntheticHostFloor
    {
        public SyntheticHostFloor(long id, double minX, double maxX)
        {
            Id = id;
            Outline = new NetTopologySuite.Geometries.GeometryFactory().ToGeometry(
                new NetTopologySuite.Geometries.Envelope(minX, maxX, 0.0d, 10.0d));
        }

        public long Id { get; }

        public NetTopologySuite.Geometries.Geometry Outline { get; }
    }

    private static (SyntheticHostFloor[] Floors, NetTopologySuite.Geometries.Geometry Void) TwoOverlappingHostFloors()
    {
        // Floors 501 and 502 overlap each other and the void, as in Astra's round-4 probe.
        SyntheticHostFloor[] floors = { new(501, 0.0d, 10.0d), new(502, 5.0d, 15.0d) };
        NetTopologySuite.Geometries.Geometry voidPolygon = new NetTopologySuite.Geometries.GeometryFactory().ToGeometry(
            new NetTopologySuite.Geometries.Envelope(6.0d, 9.0d, 2.0d, 8.0d));
        return (floors, voidPolygon);
    }

    [Fact]
    public void R5_F11B_HostDiscovery_BothOverlappingFloorsEvaluate_ReturnsBothHosts()
    {
        (SyntheticHostFloor[] floors, NetTopologySuite.Geometries.Geometry voidPolygon) = TwoOverlappingHostFloors();

        List<(SyntheticHostFloor Host, NetTopologySuite.Geometries.Geometry Outline)> outlines =
            VoidHostDiscovery.ReadOutlines(floors, f => f.Id, f => new[] { f.Outline });
        List<SyntheticHostFloor> hosts = VoidHostDiscovery.SelectHosts(outlines, f => f.Id, voidPolygon, minOverlapArea: 0.01d);

        Assert.Equal(new long[] { 501, 502 }, hosts.Select(f => f.Id).ToArray());
    }

    [Fact]
    public void R5_F11B_HostDiscovery_SecondFloorGeometryQueryThrows_FailsInsteadOfReturningOnlyFloor501()
    {
        (SyntheticHostFloor[] floors, NetTopologySuite.Geometries.Geometry voidPolygon) = TwoOverlappingHostFloors();
        int cuts = 0;

        VoidHostDiscoveryException ex = Assert.Throws<VoidHostDiscoveryException>(() =>
        {
            List<(SyntheticHostFloor Host, NetTopologySuite.Geometries.Geometry Outline)> outlines = VoidHostDiscovery.ReadOutlines(
                floors,
                f => f.Id,
                f => f.Id == 502
                    ? throw new InvalidOperationException("Simulated HostObjectUtils.GetTopFaces failure.")
                    : new[] { f.Outline });
            List<SyntheticHostFloor> hosts = VoidHostDiscovery.SelectHosts(outlines, f => f.Id, voidPolygon, minOverlapArea: 0.01d);
            VoidHostCutPolicy.CutAllOrNothing(
                hosts.Select(f => f.Id).ToList(),
                id =>
                {
                    cuts++;
                    return new object();
                },
                _ => true,
                () => null,
                () => { });
        });

        Assert.Equal(502, ex.HostId);
        Assert.Contains("top-face geometry of floor 502", ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal(0, cuts);
    }

    [Fact]
    public void R5_F11B_HostDiscovery_SecondFloorIntersectionThrows_FailsInsteadOfReturningOnlyFloor501()
    {
        (SyntheticHostFloor[] floors, NetTopologySuite.Geometries.Geometry voidPolygon) = TwoOverlappingHostFloors();
        List<(SyntheticHostFloor Host, NetTopologySuite.Geometries.Geometry Outline)> outlines =
            VoidHostDiscovery.ReadOutlines(floors, f => f.Id, f => new[] { f.Outline });
        Assert.Equal(2, outlines.Count);
        int cuts = 0;

        VoidHostDiscoveryException ex = Assert.Throws<VoidHostDiscoveryException>(() =>
        {
            List<SyntheticHostFloor> hosts = VoidHostDiscovery.SelectHosts(
                outlines,
                f => f.Id,
                voidPolygon,
                minOverlapArea: 0.01d,
                intersect: (outline, polygon) => ReferenceEquals(outline, floors[1].Outline)
                    ? throw new NetTopologySuite.Geometries.TopologyException("Simulated side-location conflict.")
                    : outline.Intersection(polygon));
            VoidHostCutPolicy.CutAllOrNothing(
                hosts.Select(f => f.Id).ToList(),
                id =>
                {
                    cuts++;
                    return new object();
                },
                _ => true,
                () => null,
                () => { });
        });

        Assert.Equal(502, ex.HostId);
        Assert.Contains("overlaps the void", ex.Message, StringComparison.Ordinal);
        Assert.IsType<NetTopologySuite.Geometries.TopologyException>(ex.InnerException);
        Assert.Equal(0, cuts);
    }

    private static LiveRevitElementDescriptor StampedShellElement(string uniqueId, string elementClass, string category, string linkKey) =>
        new(uniqueId, elementClass, category, kanizuOwnerApplicationId: KanizuBootstrapLegacySidecarMigrator.ShellDirectShapeApplicationId, kanizuOwnerLinkKey: linkKey);

    private static LiveRevitElementDescriptor StampedVerticalElement(string uniqueId, string elementClass, string category, string linkKey) =>
        new(uniqueId, elementClass, category, kanizuOwnerApplicationId: KanizuBootstrapLegacySidecarMigrator.VerticalDirectShapeApplicationId, kanizuOwnerLinkKey: linkKey);

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                ProcessStartInfo psi = new("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using Process? proc = Process.Start(psi);
                if (proc is null)
                {
                    return false;
                }

                proc.WaitForExit(5000);
                return proc.ExitCode == 0 && Directory.Exists(linkPath);
            }

            ProcessStartInfo unixPsi = new("ln", $"-s \"{targetPath}\" \"{linkPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using Process? unixProc = Process.Start(unixPsi);
            if (unixProc is null)
            {
                return false;
            }

            unixProc.WaitForExit(5000);
            return unixProc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateHardLink(string linkPath, string targetFilePath)
    {
        try
        {
            ProcessStartInfo psi = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new("cmd.exe", $"/c mklink /H \"{linkPath}\" \"{targetFilePath}\"")
                : new("ln", $"\"{targetFilePath}\" \"{linkPath}\"");
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && File.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteDirectoryQuietly(string? path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetFilePath)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                ProcessStartInfo psi = new("cmd.exe", $"/c mklink \"{linkPath}\" \"{targetFilePath}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using Process? proc = Process.Start(psi);
                if (proc is null)
                {
                    return false;
                }

                proc.WaitForExit(5000);
                return proc.ExitCode == 0 && File.Exists(linkPath);
            }

            ProcessStartInfo unixPsi = new("ln", $"-s \"{targetFilePath}\" \"{linkPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using Process? unixProc = Process.Start(unixPsi);
            if (unixProc is null)
            {
                return false;
            }

            unixProc.WaitForExit(5000);
            return unixProc.ExitCode == 0 && File.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }
}
