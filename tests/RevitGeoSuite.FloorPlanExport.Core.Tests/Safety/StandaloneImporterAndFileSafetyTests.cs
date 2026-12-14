using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetTopologySuite.Geometries;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Gis;
using RevitGeoSuite.FloorPlanExport.Core.Safety;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.UnitFloors;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using Xunit;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Polygon = NetTopologySuite.Geometries.Polygon;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Safety;

public sealed class StandaloneImporterAndFileSafetyTests : IDisposable
{
    private static readonly GeometryFactory Factory = new();
    private readonly string _tempRoot;

    public StandaloneImporterAndFileSafetyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "kanizu-a-r3-safety-tests", Guid.NewGuid().ToString("N"));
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // -------------------------------------------------------------------------
    // P0-1: Standalone Shell & Vertical sidecar Model validation & zero numeric ElementId fallback
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_1_SidecarModelValidation_RefusesMismatchedModelId()
    {
        StandaloneSidecarModelIdentity sidecar = new("model-guid-aaa", "StationA.rvt", @"C:\Projects\StationA.rvt");
        StandaloneSidecarModelIdentity active = new("model-guid-bbb", "StationA.rvt", @"C:\Projects\StationA.rvt");

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateSidecarModel("station-shell", "station_shell.shell-import.json", sidecar, active, elementCount: 3));

        Assert.Contains("model-guid-aaa", ex.Message);
        Assert.Contains("model-guid-bbb", ex.Message);
    }

    [Fact]
    public void P0_1_SidecarModelValidation_RefusesWhenSidecarHasModelIdButActiveDocumentHasNone()
    {
        StandaloneSidecarModelIdentity sidecar = new("model-guid-aaa", "StationA.rvt", @"C:\Projects\StationA.rvt");
        StandaloneSidecarModelIdentity active = new(null, "StationA.rvt", @"C:\Projects\StationA.rvt");

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateSidecarModel("vertical-circulation", "vertical.vertical-import.json", sidecar, active, elementCount: 1));

        Assert.Contains("model-guid-aaa", ex.Message);
    }

    [Fact]
    public void P0_1_SidecarModelValidation_AcceptsMatchingModelIdAcrossSaveAsRename()
    {
        StandaloneSidecarModelIdentity sidecar = new("MODEL-GUID-AAA", "StationA.rvt", @"C:\Old\StationA.rvt");
        StandaloneSidecarModelIdentity active = new("model-guid-aaa", "StationA_Copy.rvt", @"D:\New\StationA_Copy.rvt");

        StandaloneImportSafety.ValidateSidecarModel("station-shell", "station_shell.shell-import.json", sidecar, active, elementCount: 5);
    }

    [Fact]
    public void P0_1_SidecarModelValidation_LegacySidecarRefusesMismatchedPathOrTitleOrBlankIdentity()
    {
        StandaloneSidecarModelIdentity legacyA = new(null, "StationA", @"C:\Projects\StationA.rvt");
        StandaloneSidecarModelIdentity activeB = new(null, "StationB", @"C:\Projects\StationB.rvt");
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateSidecarModel("station-shell", "shell.json", legacyA, activeB, elementCount: 2));

        StandaloneSidecarModelIdentity unsavedSameTitle = new(null, "StationA", string.Empty);
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateSidecarModel("station-shell", "shell.json", legacyA, unsavedSameTitle, elementCount: 2));

        StandaloneSidecarModelIdentity blankIdentity = new(null, string.Empty, string.Empty);
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateSidecarModel("vertical-circulation", "vertical.json", blankIdentity, activeB, elementCount: 1));

        // Matching legacy path succeeds.
        StandaloneSidecarModelIdentity activeA = new(null, "StationA", @"C:/Projects/StationA.rvt");
        StandaloneImportSafety.ValidateSidecarModel("station-shell", "shell.json", legacyA, activeA, elementCount: 2);
    }

    [Fact]
    public void P0_1_ValidateShellSidecarLinks_RefusesNumericOnlyEntryAndUnownedOrWrongClassElement()
    {
        ShellImportLinkFile numericOnly = new()
        {
            Elements = new List<ShellImportLinkElement>
            {
                new()
                {
                    CanonicalId = "wall-1",
                    Kind = "wall",
                    ElementUniqueId = "",
                    ElementId = 123456,
                },
            },
        };

        InvalidOperationException blankUidEx = Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateShellSidecarLinks(numericOnly, "shell.json", _ => null));
        Assert.Contains("ElementUniqueId", blankUidEx.Message);

        ShellImportLinkFile wrongClassSidecar = new()
        {
            Elements = new List<ShellImportLinkElement>
            {
                new()
                {
                    CanonicalId = "wall-1",
                    Kind = "wall",
                    GisId = "gis-wall-1",
                    ElementUniqueId = "uid-wall-1",
                    ElementId = 123456,
                },
            },
        };

        // Live element has wrong Revit class (Floor instead of Wall).
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateShellSidecarLinks(
                wrongClassSidecar,
                "shell.json",
                uid => uid == "uid-wall-1"
                    ? new LiveRevitElementDescriptor(
                        uid,
                        "Floor",
                        categoryName: "OST_Floors",
                        gisId: "gis-wall-1",
                        kanizuOwnerApplicationId: KanizuBootstrapLegacySidecarMigrator.ShellDirectShapeApplicationId,
                        kanizuOwnerLinkKey: "wall-1")
                    : null));

        // Live element is a Wall with no Kanizu ownership stamp and no matching GIS id -> refused!
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateShellSidecarLinks(
                wrongClassSidecar,
                "shell.json",
                uid => uid == "uid-wall-1"
                    ? new LiveRevitElementDescriptor(uid, "Wall", categoryName: "OST_Walls")
                    : null));

        // Live element is a Wall with a DIFFERENT GIS id -> refused!
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateShellSidecarLinks(
                wrongClassSidecar,
                "shell.json",
                uid => uid == "uid-wall-1"
                    ? new LiveRevitElementDescriptor(uid, "Wall", categoryName: "OST_Walls", gisId: "gis-other-wall")
                    : null));

        // Properly owned Kanizu Wall passes validation.
        StandaloneImportSafety.ValidateShellSidecarLinks(
            wrongClassSidecar,
            "shell.json",
            uid => uid == "uid-wall-1"
                ? new LiveRevitElementDescriptor(
                    uid,
                    "Wall",
                    categoryName: "OST_Walls",
                    gisId: "gis-wall-1",
                    kanizuOwnerApplicationId: KanizuBootstrapLegacySidecarMigrator.ShellDirectShapeApplicationId,
                    kanizuOwnerLinkKey: "wall-1")
                : null);
    }

    [Fact]
    public void P0_1_ValidateVerticalSidecarLinks_RefusesNumericOnlyAndMismatchedOwnership()
    {
        VerticalImportLinkFile numericOnly = new()
        {
            Elements = new List<VerticalImportLinkElement>
            {
                new()
                {
                    CanonicalId = "stair-1",
                    Kind = "stairs",
                    ElementUniqueId = "   ",
                    ElementId = 555,
                },
            },
        };

        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateVerticalSidecarLinks(numericOnly, "vertical.json", _ => null));

        VerticalImportLinkFile voidSidecar = new()
        {
            Elements = new List<VerticalImportLinkElement>
            {
                new()
                {
                    CanonicalId = "void-1",
                    Kind = "void",
                    GisId = "gis-void-1",
                    ElementUniqueId = "uid-void-1",
                    ElementId = 777,
                },
            },
        };

        // Unowned Opening must be refused as conflict.
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ValidateVerticalSidecarLinks(
                voidSidecar,
                "vertical.json",
                uid => uid == "uid-void-1"
                    ? new LiveRevitElementDescriptor(uid, "Opening", categoryName: "OST_FloorOpening")
                    : null));

        // Kanizu-owned Opening with matching link key passes.
        StandaloneImportSafety.ValidateVerticalSidecarLinks(
            voidSidecar,
            "vertical.json",
            uid => uid == "uid-void-1"
                ? new LiveRevitElementDescriptor(
                    uid,
                    "Opening",
                    categoryName: "OST_FloorOpening",
                    gisId: "gis-void-1",
                    kanizuOwnerApplicationId: KanizuBootstrapLegacySidecarMigrator.VerticalDirectShapeApplicationId,
                    kanizuOwnerLinkKey: "void-1")
                : null);
    }

    [Fact]
    public void P0_1_LinkFileModelId_RoundTripsThroughJson()
    {
        string shellPath = Path.Combine(_tempRoot, "station_shell.shell-import.json");
        ShellImportLinkFile shellLink = new()
        {
            Model = new ShellImportLinkModel
            {
                ModelId = "shell-model-guid-1",
                Title = "SyntheticStation",
                Path = @"C:\Models\SyntheticStation.rvt",
            },
        };
        shellLink.Save(shellPath);
        ShellImportLinkFile reloadedShell = ShellImportLinkFile.Load(shellPath);
        Assert.Equal("shell-model-guid-1", reloadedShell.Model.ModelId);

        string verticalPath = Path.Combine(_tempRoot, "vertical.vertical-import.json");
        VerticalImportLinkFile verticalLink = new()
        {
            Model = new VerticalImportLinkModel
            {
                ModelId = "vertical-model-guid-1",
                Title = "SyntheticStation",
                Path = @"C:\Models\SyntheticStation.rvt",
            },
        };
        verticalLink.Save(verticalPath);
        VerticalImportLinkFile reloadedVertical = VerticalImportLinkFile.Load(verticalPath);
        Assert.Equal("vertical-model-guid-1", reloadedVertical.Model.ModelId);
    }

    // -------------------------------------------------------------------------
    // P0-2: Failed replacements must NOT assimilate after pre-delete
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_2_ReplacementFailureAfterPreDelete_RollsBackAndPreservesOldMappings()
    {
        bool assimilated = false;
        bool rolledBack = false;
        bool sidecarSaved = false;

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                "station-shell",
                startGroup: () => { },
                runWork: () => ("partial-response", new StandaloneReplacementOutcome(
                    preDeletedCanonicalIds: new[] { "wall-1", "wall-2" },
                    replacedCanonicalIds: new[] { "wall-1" },
                    failedItemIds: new[] { "wall-2" })),
                assimilateGroup: () => assimilated = true,
                rollBackGroup: () =>
                {
                    rolledBack = true;
                    return true;
                },
                persistSidecar: _ => sidecarSaved = true));

        Assert.False(assimilated);
        Assert.True(rolledBack);
        Assert.False(sidecarSaved);
        Assert.Contains("wall-2", ex.Message);
    }

    [Fact]
    public void P0_2_MissingReplacementWithoutExplicitFailure_RollsBackInsteadOfAssimilating()
    {
        // E.g. a pre-deleted void whose replacement returned NoHostFloor (0 failed items, but 0/1 replaced).
        bool assimilated = false;
        bool rolledBack = false;
        bool sidecarSaved = false;

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                "vertical-circulation",
                startGroup: () => { },
                runWork: () => ("skipped-void", new StandaloneReplacementOutcome(
                    preDeletedCanonicalIds: new[] { "void-1" },
                    replacedCanonicalIds: Array.Empty<string>(),
                    failedItemIds: Array.Empty<string>())),
                assimilateGroup: () => assimilated = true,
                rollBackGroup: () =>
                {
                    rolledBack = true;
                    return true;
                },
                persistSidecar: _ => sidecarSaved = true));

        Assert.False(assimilated);
        Assert.True(rolledBack);
        Assert.False(sidecarSaved);
        Assert.Contains("void-1", ex.Message);
    }

    [Fact]
    public void P0_2_AllPreDeletedElementsReplaced_AssimilatesAndPersistsSidecar()
    {
        bool assimilated = false;
        bool rolledBack = false;
        bool sidecarSaved = false;

        string result = StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
            "station-shell",
            startGroup: () => { },
            runWork: () => ("ok", new StandaloneReplacementOutcome(
                preDeletedCanonicalIds: new[] { "wall-1", "wall-2" },
                replacedCanonicalIds: new[] { "wall-1", "wall-2" },
                failedItemIds: Array.Empty<string>())),
            assimilateGroup: () => assimilated = true,
            rollBackGroup: () =>
            {
                rolledBack = true;
                return true;
            },
            persistSidecar: _ => sidecarSaved = true);

        Assert.Equal("ok", result);
        Assert.True(assimilated);
        Assert.False(rolledBack);
        Assert.True(sidecarSaved);
    }

    [Fact]
    public void P0_2_RollbackFailureAfterReplacementFailure_SurfacesCombinedError()
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                "vertical-circulation",
                startGroup: () => { },
                runWork: () => ("partial", new StandaloneReplacementOutcome(
                    preDeletedCanonicalIds: new[] { "stair-1" },
                    replacedCanonicalIds: Array.Empty<string>(),
                    failedItemIds: new[] { "stair-1" })),
                assimilateGroup: () => { },
                rollBackGroup: () => false,
                persistSidecar: _ => { }));

        Assert.Contains("stair-1", ex.Message);
        Assert.Contains("rolling back", ex.Message);
    }

    // -------------------------------------------------------------------------
    // P0-3: Unit floors geometric union coverage & never delete host floor after failed creation
    // -------------------------------------------------------------------------

    [Fact]
    public void P0_3_OverlappingUnitFloors_UseGeometricUnionNotSumOfAreas()
    {
        // Host floor is 20m x 10m = 200 m^2.
        // Two overlapping units BOTH cover the left half [0..10, 0..10] = 100 m^2 each.
        // Naive sum would be 200 / 200 = 100% (Replaceable = true), destroying the uncovered right half!
        // True geometric union is 100 / 200 = 50% (Replaceable = false).
        HostFloorOutline host = new("host-uid-1", 101, 1, "SyntheticFloor", Box(0, 0, 20, 10));
        UnitFloorSource unitA = new("u-1", Box(0, 0, 10, 10));
        UnitFloorSource unitB = new("u-2", Box(0, 0, 10, 10));

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { unitA, unitB }, new[] { host });

        HostFloorCoverage coverage = Assert.Single(plan.Hosts);
        Assert.Equal(0.5d, coverage.CoveredShare, 6);
        Assert.False(coverage.Replaceable);
    }

    [Fact]
    public void P0_3_FailedUnitCreation_NeverDeletesAffectedHostFloor_EvenIfOtherCreatedUnitsCoverIt()
    {
        HostFloorOutline hostA = new("host-uid-a", 201, 1, "Concourse", Box(0, 0, 10, 10));
        HostFloorOutline hostB = new("host-uid-b", 202, 1, "Platform", Box(20, 0, 30, 10));

        // On Host A: u-a1 covers 98% and succeeds, u-a2 covers 2% and FAILS.
        // Because u-a2 failed on Host A, Host A MUST NEVER be deleted!
        // On Host B: u-b1 covers 100% and succeeds with zero failures -> Host B IS eligible.
        UnitFloorSource uA1 = new("u-a1", Box(0, 0, 9.8, 10));
        UnitFloorSource uA2 = new("u-a2", Box(9.8, 0, 10, 10));
        UnitFloorSource uB1 = new("u-b1", Box(20, 0, 30, 10));

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { uA1, uA2, uB1 }, new[] { hostA, hostB });
        PlannedUnitFloor plannedA1 = plan.Units.Single(u => u.Unit.Key == "u-a1");
        PlannedUnitFloor plannedA2 = plan.Units.Single(u => u.Unit.Key == "u-a2");
        PlannedUnitFloor plannedB1 = plan.Units.Single(u => u.Unit.Key == "u-b1");

        IReadOnlyList<HostFloorCoverage> evaluated = UnitFloorPlanner.EvaluateDeletionEligibility(
            plan,
            createdUnits: new[] { plannedA1, plannedB1 },
            failedUnits: new[] { plannedA2 });

        HostFloorCoverage resultA = evaluated.Single(h => h.Host.UniqueId == "host-uid-a");
        HostFloorCoverage resultB = evaluated.Single(h => h.Host.UniqueId == "host-uid-b");

        Assert.Equal(0.98d, resultA.CoveredShare, 6);
        Assert.False(resultA.Replaceable);
        Assert.Equal(1.0d, resultB.CoveredShare, 6);
        Assert.True(resultB.Replaceable);
    }

    [Fact]
    public void P0_3_SkippedUnitWithoutFallbackType_IsExcludedFromActualUnionCoverage()
    {
        HostFloorOutline host = new("host-uid-1", 301, 1, "Shop", Box(0, 0, 10, 10));
        // u-1 covers 60% (Matched to host); u-2 straddles outside (only 40% inside host -> NoHost).
        UnitFloorSource u1 = new("u-1", Box(0, 0, 6, 10));
        UnitFloorSource u2 = new("u-2", Box(6, 0, 16, 10));

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { u1, u2 }, new[] { host });
        Assert.Equal(1.0d, Assert.Single(plan.Hosts).CoveredShare, 6);

        // During Create, u-2 is skipped because no fallback FloorType was selected.
        PlannedUnitFloor planned1 = plan.Units.Single(u => u.Unit.Key == "u-1");
        IReadOnlyList<HostFloorCoverage> evaluated = UnitFloorPlanner.EvaluateDeletionEligibility(
            plan,
            createdUnits: new[] { planned1 },
            failedUnits: Array.Empty<PlannedUnitFloor>());

        HostFloorCoverage result = Assert.Single(evaluated);
        Assert.Equal(0.6d, result.CoveredShare, 6);
        Assert.False(result.Replaceable);
    }

    // -------------------------------------------------------------------------
    // P1-3: DXF basemap export must NEVER overwrite source .prj in place
    // -------------------------------------------------------------------------

    [Fact]
    public void P1_3_SameDirectoryOutput_PreservesSourcePrjByteForByteAndWritesSeparateOutputPrj()
    {
        string sourceShp = Path.Combine(_tempRoot, "station_units.shp");
        string sourcePrj = Path.Combine(_tempRoot, "station_units.prj");
        byte[] originalPrjBytes = System.Text.Encoding.ASCII.GetBytes("GEOGCS[\"GCS_WGS_1984\",DATUM[\"D_WGS_1984\"]]");
        File.WriteAllText(sourceShp, "synthetic-shp");
        File.WriteAllBytes(sourcePrj, originalPrjBytes);

        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        string reservedDxf = GisDxfOutputPathPlanner.ReserveUniqueDxfPath(
            _tempRoot,
            "station_units",
            used,
            new[] { sourceShp });

        Assert.NotEqual(Path.Combine(_tempRoot, "station_units.dxf"), reservedDxf);
        string? writtenPrj = GisDxfOutputPathPlanner.TryWritePrjSidecar(
            reservedDxf,
            "PROJCS[\"JGD2011_Zone_IX\"]",
            _tempRoot,
            new[] { sourceShp });

        Assert.NotNull(writtenPrj);
        Assert.NotEqual(sourcePrj, writtenPrj);
        Assert.Equal(originalPrjBytes, File.ReadAllBytes(sourcePrj));
        Assert.Equal("PROJCS[\"JGD2011_Zone_IX\"]", File.ReadAllText(writtenPrj!));
    }

    [Fact]
    public void P1_3_DirectPrjWrite_RefusesToOverwriteSourcePrjOrEscapeOutputFolder()
    {
        string sourceDir = Path.Combine(_tempRoot, "source");
        string outputDir = Path.Combine(_tempRoot, "output");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(outputDir);

        string sourceShp = Path.Combine(sourceDir, "basemap.shp");
        string sourcePrj = Path.Combine(sourceDir, "basemap.prj");
        byte[] originalBytes = System.Text.Encoding.ASCII.GetBytes("ORIGINAL_SOURCE_PRJ");
        File.WriteAllText(sourceShp, "synthetic-shp");
        File.WriteAllBytes(sourcePrj, originalBytes);

        // Even if someone passes a DXF path pointing into sourceDir, TryWritePrjSidecar refuses.
        string? escaped = GisDxfOutputPathPlanner.TryWritePrjSidecar(
            Path.Combine(sourceDir, "basemap.dxf"),
            "OVERWRITE_ATTEMPT",
            outputDir,
            new[] { sourceShp });
        Assert.Null(escaped);
        Assert.Equal(originalBytes, File.ReadAllBytes(sourcePrj));

        // Exporting into separate outputDir writes strictly into outputDir and leaves sourcePrj untouched.
        string outputDxf = GisDxfOutputPathPlanner.ReserveUniqueDxfPath(
            outputDir,
            "basemap",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new[] { sourceShp });
        string? outputPrj = GisDxfOutputPathPlanner.TryWritePrjSidecar(
            outputDxf,
            "PROJCS[\"EPSG_6677\"]",
            outputDir,
            new[] { sourceShp });

        Assert.Equal(Path.Combine(outputDir, "basemap.prj"), outputPrj);
        Assert.Equal("PROJCS[\"EPSG_6677\"]", File.ReadAllText(outputPrj!));
        Assert.Equal(originalBytes, File.ReadAllBytes(sourcePrj));
    }

    private static Polygon Box(double x0, double y0, double x1, double y1)
    {
        return Factory.CreatePolygon(new[]
        {
            new Coordinate(x0, y0),
            new Coordinate(x1, y0),
            new Coordinate(x1, y1),
            new Coordinate(x0, y1),
            new Coordinate(x0, y0),
        });
    }
}
