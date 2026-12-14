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
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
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

        // 3. Declared v2 handover (unsupported before W1-R2 adds v2 readers) -> fails fast with clear diagnostic!
        string v2ShellPath = Path.Combine(handoverDir, "station-shell.v2.json");
        File.WriteAllText(v2ShellPath, "{\"schema\":\"kanizu.station-shell\",\"schema_version\":2,\"elements\":[]}", Encoding.UTF8);
        LoadedKanizuBootstrap v2Shell = LoadSyntheticManifest(checkFilesExist: true, stationShellPath: "handover/station-shell.v2.json", verticalCirculationPath: null);
        KanizuBootstrapPreflightException exV2 = Assert.Throws<KanizuBootstrapPreflightException>(() =>
            KanizuBootstrapHandoverPreflight.Validate(v2Shell, enabledOpts));
        Assert.Equal("BS-HO-VERSION", exV2.Code);
        Assert.Contains("schema_version 2", exV2.Message, StringComparison.OrdinalIgnoreCase);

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
}
