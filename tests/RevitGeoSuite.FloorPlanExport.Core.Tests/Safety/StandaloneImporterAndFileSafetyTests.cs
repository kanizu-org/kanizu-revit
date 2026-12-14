using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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

    [Fact]
    public void P0_2_ForcedSidecarSaveFailure_RollsBackInsteadOfAssimilating()
    {
        bool assimilated = false;
        bool rolledBack = false;
        bool saved = false;

        IOException ex = Assert.Throws<IOException>(() =>
            StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                "station-shell",
                startGroup: () => { },
                runWork: () => ("ok", new StandaloneReplacementOutcome(
                    preDeletedCanonicalIds: new[] { "wall-1" },
                    replacedCanonicalIds: new[] { "wall-1" },
                    failedItemIds: Array.Empty<string>())),
                assimilateGroup: () => assimilated = true,
                rollBackGroup: () =>
                {
                    rolledBack = true;
                    return true;
                },
                persistSidecar: _ => throw new IOException("Simulated disk full while saving sidecar")));

        Assert.Contains("Simulated disk full", ex.Message);
        Assert.False(assimilated);
        Assert.True(rolledBack);
        Assert.False(saved);
    }

    [Theory]
    [InlineData("station-shell")]
    [InlineData("vertical-circulation")]
    public void P0_1_LoadExistingSidecar_FailsClosedOnCorruptVersion2DifferentModelOrDirectory(string handoverKind)
    {
        bool isShell = handoverKind == "station-shell";
        StandaloneSidecarModelIdentity activeModel = new("model-guid-active", "ActiveStation.rvt", @"C:\Models\ActiveStation.rvt");

        // 1. Absent file -> returns null cleanly.
        string absentPath = Path.Combine(_tempRoot, $"{handoverKind}-absent.json");
        if (isShell)
        {
            Assert.Null(StandaloneImportSafety.LoadExistingShellSidecar(absentPath, activeModel, _ => null));
        }
        else
        {
            Assert.Null(StandaloneImportSafety.LoadExistingVerticalSidecar(absentPath, activeModel, _ => null));
        }

        // 2. Corrupt JSON -> fails closed (never treated as absent).
        string corruptPath = Path.Combine(_tempRoot, $"{handoverKind}-corrupt.json");
        File.WriteAllText(corruptPath, "{ not valid json");
        Assert.Throws<InvalidOperationException>(() =>
        {
            if (isShell)
            {
                StandaloneImportSafety.LoadExistingShellSidecar(corruptPath, activeModel, _ => null);
            }
            else
            {
                StandaloneImportSafety.LoadExistingVerticalSidecar(corruptPath, activeModel, _ => null);
            }
        });

        // 3. Version-2 sidecar from a different model -> fails closed (never treated as absent).
        string v2DifferentModelPath = Path.Combine(_tempRoot, $"{handoverKind}-v2-other-model.json");
        string format = isShell ? ShellImportLinkFile.Format : VerticalImportLinkFile.Format;
        File.WriteAllText(
            v2DifferentModelPath,
            $"{{\"format\":\"{format}\",\"version\":2,\"model\":{{\"modelId\":\"model-guid-other\",\"title\":\"Other.rvt\",\"path\":\"C:\\\\Other.rvt\"}},\"elements\":[]}}");
        InvalidOperationException v2Ex = Assert.Throws<InvalidOperationException>(() =>
        {
            if (isShell)
            {
                StandaloneImportSafety.LoadExistingShellSidecar(v2DifferentModelPath, activeModel, _ => null);
            }
            else
            {
                StandaloneImportSafety.LoadExistingVerticalSidecar(v2DifferentModelPath, activeModel, _ => null);
            }
        });
        Assert.Contains("version 2", v2Ex.Message);

        // 4. Directory at sidecar path -> fails closed.
        string dirPath = Path.Combine(_tempRoot, $"{handoverKind}-dir.json");
        Directory.CreateDirectory(dirPath);
        Assert.Throws<InvalidOperationException>(() =>
        {
            if (isShell)
            {
                StandaloneImportSafety.LoadExistingShellSidecar(dirPath, activeModel, _ => null);
            }
            else
            {
                StandaloneImportSafety.LoadExistingVerticalSidecar(dirPath, activeModel, _ => null);
            }
        });

        // 5. Valid same-model sidecar -> loads cleanly.
        string validPath = Path.Combine(_tempRoot, $"{handoverKind}-valid.json");
        if (isShell)
        {
            new ShellImportLinkFile
            {
                Model = new ShellImportLinkModel
                {
                    ModelId = "model-guid-active",
                    Title = "ActiveStation.rvt",
                    Path = @"C:\Models\ActiveStation.rvt",
                },
            }.Save(validPath);
            ShellImportLinkFile? loaded = StandaloneImportSafety.LoadExistingShellSidecar(validPath, activeModel, _ => null);
            Assert.NotNull(loaded);
            Assert.Equal("model-guid-active", loaded!.Model.ModelId);
        }
        else
        {
            new VerticalImportLinkFile
            {
                Model = new VerticalImportLinkModel
                {
                    ModelId = "model-guid-active",
                    Title = "ActiveStation.rvt",
                    Path = @"C:\Models\ActiveStation.rvt",
                },
            }.Save(validPath);
            VerticalImportLinkFile? loaded = StandaloneImportSafety.LoadExistingVerticalSidecar(validPath, activeModel, _ => null);
            Assert.NotNull(loaded);
            Assert.Equal("model-guid-active", loaded!.Model.ModelId);
        }
    }

    [Theory]
    [InlineData("station-shell", "oops")]
    [InlineData("vertical-circulation", "oops")]
    [InlineData("station-shell", "\n{\"otherApplication\":\"existing-data\"}")]
    [InlineData("vertical-circulation", "\n{\"otherApplication\":\"existing-data\"}")]
    [InlineData("station-shell", " []")]
    [InlineData("vertical-circulation", "/* trailing */")]
    public void R4_LoadExistingSidecar_FailsClosedOnContentAfterTheEnvelope(string handoverKind, string trailing)
    {
        bool isShell = handoverKind == "station-shell";
        StandaloneSidecarModelIdentity activeModel = new("model-guid-active", "ActiveStation.rvt", @"C:\Models\ActiveStation.rvt");
        string format = isShell ? ShellImportLinkFile.Format : VerticalImportLinkFile.Format;
        string path = Path.Combine(_tempRoot, $"{handoverKind}-trailing.json");
        File.WriteAllText(path, $"{{\"format\":\"{format}\",\"version\":1,\"elements\":[]}}" + trailing);

        Assert.Throws<InvalidDataException>(() =>
        {
            if (isShell)
            {
                ShellImportLinkFile.Load(path);
            }
            else
            {
                VerticalImportLinkFile.Load(path);
            }
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            if (isShell)
            {
                StandaloneImportSafety.LoadExistingShellSidecar(path, activeModel, _ => null);
            }
            else
            {
                StandaloneImportSafety.LoadExistingVerticalSidecar(path, activeModel, _ => null);
            }
        });
    }

    [Theory]
    [InlineData("station-shell")]
    [InlineData("vertical-circulation")]
    public void R4_LoadSidecar_AcceptsTrailingWhitespaceAfterTheEnvelope(string handoverKind)
    {
        bool isShell = handoverKind == "station-shell";
        string format = isShell ? ShellImportLinkFile.Format : VerticalImportLinkFile.Format;
        string path = Path.Combine(_tempRoot, $"{handoverKind}-whitespace.json");
        File.WriteAllText(path, $"{{\"format\":\"{format}\",\"version\":1,\"elements\":[]}}\r\n  \n");

        if (isShell)
        {
            Assert.Empty(ShellImportLinkFile.Load(path).Elements);
        }
        else
        {
            Assert.Empty(VerticalImportLinkFile.Load(path).Elements);
        }
    }

    [Theory]
    [InlineData("station-shell")]
    [InlineData("vertical-circulation")]
    public void P0_2_TransactionalSidecar_ConsistentAcrossSaveFailureAssimilationFailureAndRetry(string handoverKind)
    {
        // Case A: Forced sidecar save failure (path blocked by directory) -> group rolled back, not assimilated, retry succeeds once cleared.
        string blockedPath = Path.Combine(_tempRoot, $"{handoverKind}-blocked.json");
        Directory.CreateDirectory(blockedPath);

        string groupState = "Uninitialized";
        using (StandaloneSidecarTransaction blockedTx = new(blockedPath))
        {
            Assert.Throws<IOException>(() =>
                StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                    handoverKind,
                    startGroup: () => groupState = "Started",
                    runWork: () => ("{\"v\":1}", new StandaloneReplacementOutcome(
                        new[] { "item-1" },
                        new[] { "item-1" },
                        Array.Empty<string>())),
                    assimilateGroup: () => groupState = "Committed",
                    rollBackGroup: () =>
                    {
                        groupState = "RolledBack";
                        return true;
                    },
                    persistSidecar: json => blockedTx.Apply(json),
                    rollbackSidecar: blockedTx.Rollback,
                    finalizeSidecar: blockedTx.Complete));
        }

        Assert.Equal("RolledBack", groupState);

        // Clear blocker and retry -> commits cleanly and writes sidecar.
        Directory.Delete(blockedPath);
        groupState = "Uninitialized";
        using (StandaloneSidecarTransaction retryNewTx = new(blockedPath))
        {
            StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                handoverKind,
                startGroup: () => groupState = "Started",
                runWork: () => ("{\"v\":1}", new StandaloneReplacementOutcome(
                    new[] { "item-1" },
                    new[] { "item-1" },
                    Array.Empty<string>())),
                assimilateGroup: () => groupState = "Committed",
                rollBackGroup: () =>
                {
                    groupState = "RolledBack";
                    return true;
                },
                persistSidecar: json => retryNewTx.Apply(json),
                rollbackSidecar: retryNewTx.Rollback,
                finalizeSidecar: retryNewTx.Complete);
        }

        Assert.Equal("Committed", groupState);
        Assert.Equal("{\"v\":1}", File.ReadAllText(blockedPath));

        // Case B: Assimilation fails AFTER persisting updated sidecar -> Revit rolls back AND previous sidecar is restored byte-for-byte; retry succeeds.
        string existingPath = Path.Combine(_tempRoot, $"{handoverKind}-existing.json");
        const string originalJson = "{\"v\":\"original\"}";
        File.WriteAllText(existingPath, originalJson);

        groupState = "Uninitialized";
        using (StandaloneSidecarTransaction failAssimilateTx = new(existingPath))
        {
            Assert.Throws<InvalidOperationException>(() =>
                StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                    handoverKind,
                    startGroup: () => groupState = "Started",
                    runWork: () => ("{\"v\":\"updated\"}", new StandaloneReplacementOutcome(
                        new[] { "item-1" },
                        new[] { "item-1" },
                        Array.Empty<string>())),
                    assimilateGroup: () => throw new InvalidOperationException("Simulated Revit Assimilate failure"),
                    rollBackGroup: () =>
                    {
                        groupState = "RolledBack";
                        return true;
                    },
                    persistSidecar: json => failAssimilateTx.Apply(json),
                    rollbackSidecar: failAssimilateTx.Rollback,
                    finalizeSidecar: failAssimilateTx.Complete));
        }

        Assert.Equal("RolledBack", groupState);
        Assert.Equal(originalJson, File.ReadAllText(existingPath));
        Assert.Empty(Directory.EnumerateFiles(_tempRoot, $"{handoverKind}-existing.json.bak.*"));

        // Retry after assimilation failure succeeds cleanly.
        groupState = "Uninitialized";
        using (StandaloneSidecarTransaction retryExistingTx = new(existingPath))
        {
            StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                handoverKind,
                startGroup: () => groupState = "Started",
                runWork: () => ("{\"v\":\"updated\"}", new StandaloneReplacementOutcome(
                    new[] { "item-1" },
                    new[] { "item-1" },
                    Array.Empty<string>())),
                assimilateGroup: () => groupState = "Committed",
                rollBackGroup: () =>
                {
                    groupState = "RolledBack";
                    return true;
                },
                persistSidecar: json => retryExistingTx.Apply(json),
                rollbackSidecar: retryExistingTx.Rollback,
                finalizeSidecar: retryExistingTx.Complete);
        }

        Assert.Equal("Committed", groupState);
        Assert.Equal("{\"v\":\"updated\"}", File.ReadAllText(existingPath));
        Assert.Empty(Directory.EnumerateFiles(_tempRoot, $"{handoverKind}-existing.json.bak.*"));

        // Case C: First-time import (no prior sidecar) fails during assimilation -> newly written sidecar is removed cleanly.
        string freshPath = Path.Combine(_tempRoot, $"{handoverKind}-fresh.json");
        groupState = "Uninitialized";
        using (StandaloneSidecarTransaction freshFailTx = new(freshPath))
        {
            Assert.Throws<InvalidOperationException>(() =>
                StandaloneImportSafety.ExecuteWithReplacementRollbackGuard(
                    handoverKind,
                    startGroup: () => groupState = "Started",
                    runWork: () => ("{\"v\":\"first\"}", new StandaloneReplacementOutcome(
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        Array.Empty<string>())),
                    assimilateGroup: () => throw new InvalidOperationException("Simulated Revit Assimilate failure on fresh import"),
                    rollBackGroup: () =>
                    {
                        groupState = "RolledBack";
                        return true;
                    },
                    persistSidecar: json => freshFailTx.Apply(json),
                    rollbackSidecar: freshFailTx.Rollback,
                    finalizeSidecar: freshFailTx.Complete));
        }

        Assert.Equal("RolledBack", groupState);
        Assert.False(File.Exists(freshPath));
    }

    [Fact]
    public void P0_3_PrepareCreationRings_RejectsIncompleteMultipartGeometryInSyntheticHandlerFlow()
    {
        Polygon survivingPart = Box(0, 0, 10, 10);
        Polygon collapsingPart = Box(20, 0, 15020, 0.001);
        MultiPolygon geometry = Factory.CreateMultiPolygon(new[] { survivingPart, collapsingPart });

        HostFloorOutline host = new("host-uid-handler", 402, 1, "Concourse", geometry);
        UnitFloorSource multipartUnit = new("u-multi-handler", geometry);
        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { multipartUnit }, new[] { host });
        PlannedUnitFloor planned = Assert.Single(plan.Units);

        // Synthetic UnitFloorsHandlers.Create loop using UnitFloorPlanner.PrepareCreationRings.
        List<PlannedUnitFloor> createdUnits = new();
        List<PlannedUnitFloor> failedUnits = new();
        UnitFloorRingPreparation ringPrep = UnitFloorPlanner.PrepareCreationRings(planned);
        Assert.False(ringPrep.IsComplete);
        Assert.Single(ringPrep.EmittedPolygons);
        Assert.Single(ringPrep.DroppedPolygons);

        if (!ringPrep.IsComplete)
        {
            failedUnits.Add(planned);
        }
        else
        {
            createdUnits.Add(planned);
        }

        IReadOnlyList<HostFloorCoverage> evaluated = UnitFloorPlanner.EvaluateDeletionEligibility(
            plan,
            createdUnits,
            failedUnits);
        HostFloorCoverage hostResult = Assert.Single(evaluated);
        Assert.Equal(0d, hostResult.CoveredShare, 6);
        Assert.False(hostResult.Replaceable);
    }

    [Fact]
    public void P0_1_P0_2_HandlersFailClosedOnUnreadableOrVersion2SidecarAndSidecarSaveFailure()
    {
        string repoRoot = FindRepoRoot();
        string shellHandler = File.ReadAllText(Path.Combine(repoRoot, "src", "RevitGeoSuite.Shell", "Handlers", "ShellImportHandlers.cs"));
        string verticalHandler = File.ReadAllText(Path.Combine(repoRoot, "src", "RevitGeoSuite.Shell", "Handlers", "VerticalImportHandlers.cs"));

        // Blocker 1: Handlers must NOT catch sidecar load exceptions and treat an existing unreadable/v2 sidecar as absent.
        Assert.DoesNotContain("treating all items as new", shellHandler, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("treating all items as new", verticalHandler, StringComparison.OrdinalIgnoreCase);

        // Blocker 2: Handlers must NOT swallow sidecar save failure into a warning after committing the transaction group.
        Assert.DoesNotContain("link file could not be written", shellHandler, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("link file could not be written", verticalHandler, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void P0_3_MultipartUnitLosingPartOnRingConversion_UsesSurvivingCoverageAndIsNotReplaceable()
    {
        // Host floor covers two disjoint parts: 10m x 10m (100 m^2) + 15000m x 0.001m (15 m^2) = 115 m^2 total.
        // Part 2 has area 15 m^2 >= MinPartArea (0.05 m^2), so UnitFloorPlanner.Plan keeps it,
        // yet its 1 mm width is narrower than UnitFloorRings.DefaultMinSegmentMetres (2 mm), so ring conversion drops Part 2!
        // Surviving coverage is 100 / 115 = 86.9565% (< 95%), so the host floor MUST NOT be reported as 100% replaceable.
        Polygon survivingPart = Box(0, 0, 10, 10);
        Polygon collapsingPart = Box(20, 0, 15020, 0.001);
        Assert.Empty(UnitFloorRings.FromPolygon(collapsingPart));

        MultiPolygon geometry = Factory.CreateMultiPolygon(new[] { survivingPart, collapsingPart });
        HostFloorOutline host = new("host-uid-multi", 401, 1, "Concourse", geometry);
        UnitFloorSource multipartUnit = new("u-multi", geometry);

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { multipartUnit }, new[] { host });
        PlannedUnitFloor planned = Assert.Single(plan.Units);
        Assert.Equal(2, planned.Polygons.Count);

        IReadOnlyList<HostFloorCoverage> evaluated = UnitFloorPlanner.EvaluateDeletionEligibility(
            plan,
            createdUnits: new[] { planned },
            failedUnits: Array.Empty<PlannedUnitFloor>());

        HostFloorCoverage result = Assert.Single(evaluated);
        Assert.InRange(result.CoveredShare, 0.869d, 0.870d);
        Assert.False(result.Replaceable);
    }

    private static string FindRepoRoot([CallerFilePath] string sourceFilePath = "")
    {
        foreach (string start in new[] { Path.GetDirectoryName(sourceFilePath) ?? string.Empty, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            string? dir = start;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "RevitGeoSuite.sln")))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        throw new InvalidOperationException("Could not locate RevitGeoSuite.sln.");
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

    [Fact]
    public void R3_DeletionEligibility_UsesTheAreaOfTheEmittedRingsNotTheSourcePolygon()
    {
        // The source covers 95.02 % of the host, but its (0.9502, 0) corner lies 1.5 mm from the
        // previous one, so the floor sketch drops it and covers only 94.945 %.
        HostFloorOutline host = new("host-uid-r3", 501, 1, "Concourse", Box(0, 0, 1, 10));
        Polygon unit = Factory.CreatePolygon(new[]
        {
            new Coordinate(0, 0), new Coordinate(0.9487, 0), new Coordinate(0.9502, 0),
            new Coordinate(0.9502, 10), new Coordinate(0, 10), new Coordinate(0, 0),
        });

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { new UnitFloorSource("u-r3", unit) }, new[] { host });
        PlannedUnitFloor planned = Assert.Single(plan.Units);
        UnitFloorRingPreparation prepared = UnitFloorPlanner.PrepareCreationRings(planned);
        Assert.True(prepared.IsComplete);
        Assert.Equal(4, Assert.Single(prepared.Rings).Count);

        HostFloorCoverage preview = Assert.Single(plan.Hosts);
        HostFloorCoverage evaluated = Assert.Single(UnitFloorPlanner.EvaluateDeletionEligibility(
            plan, new[] { planned }, Array.Empty<PlannedUnitFloor>()));

        Assert.Equal(0.94945d, evaluated.CoveredShare, 5);
        Assert.False(evaluated.Replaceable);
        Assert.Equal(0.94945d, preview.CoveredShare, 5);
        Assert.False(preview.Replaceable);
    }

    [Fact]
    public void R3_PrepareCreationRings_TreatsADroppedHoleAsIncomplete()
    {
        // A 1 mm hole cannot become a sketch loop. Filling it would change the floor's topology.
        Polygon withTinyHole = Factory.CreatePolygon(
            Factory.CreateLinearRing(Box(0, 0, 10, 10).Shell.Coordinates),
            new[]
            {
                Factory.CreateLinearRing(new[]
                {
                    new Coordinate(5, 5), new Coordinate(5.001, 5), new Coordinate(5.001, 5.001), new Coordinate(5, 5),
                }),
            });
        HostFloorOutline host = new("host-uid-hole", 502, 1, "Concourse", Box(0, 0, 10, 10));

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { new UnitFloorSource("u-hole", withTinyHole) }, new[] { host });
        PlannedUnitFloor planned = Assert.Single(plan.Units);
        UnitFloorRingPreparation prepared = UnitFloorPlanner.PrepareCreationRings(planned);

        Assert.False(prepared.IsComplete);
        Assert.Empty(prepared.EmittedPolygons);
        HostFloorCoverage evaluated = Assert.Single(UnitFloorPlanner.EvaluateDeletionEligibility(
            plan, new[] { planned }, Array.Empty<PlannedUnitFloor>()));
        Assert.False(evaluated.Replaceable);
    }

    [Fact]
    public void R3_PrepareCreationRings_TreatsAnInvalidSimplifiedSketchAsIncomplete()
    {
        // Dropping the corner 1.8 mm after (10, 5) moves the sloped edge 0.5 mm down at x = 5,
        // past the hole corner at (5, 7.5003), so the emitted shell would cut through the hole.
        Polygon source = Factory.CreatePolygon(
            Factory.CreateLinearRing(new[]
            {
                new Coordinate(0, 0), new Coordinate(10, 0), new Coordinate(10, 5),
                new Coordinate(9.999, 5.0015), new Coordinate(0, 10), new Coordinate(0, 0),
            }),
            new[]
            {
                Factory.CreateLinearRing(new[]
                {
                    new Coordinate(4, 7), new Coordinate(6, 7), new Coordinate(5, 7.5003), new Coordinate(4, 7),
                }),
            });
        Assert.True(source.IsValid);
        HostFloorOutline host = new("host-uid-topology", 503, 1, "Concourse", source.Shell.Factory.CreatePolygon(source.Shell));

        UnitFloorPlan plan = UnitFloorPlanner.Plan(new[] { new UnitFloorSource("u-topology", source) }, new[] { host });
        PlannedUnitFloor planned = Assert.Single(plan.Units);
        UnitFloorRingPreparation prepared = UnitFloorPlanner.PrepareCreationRings(planned);

        Assert.False(prepared.IsComplete);
        Assert.Single(prepared.DroppedPolygons);
        Assert.False(Assert.Single(UnitFloorPlanner.EvaluateDeletionEligibility(
            plan, new[] { planned }, Array.Empty<PlannedUnitFloor>())).Replaceable);
    }

    // -------------------------------------------------------------------------
    // R3: link sidecars without an explicit format, version and elements list fail closed
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("station-shell", "{}")]
    [InlineData("station-shell", "{\"otherApplication\":\"existing-data\"}")]
    [InlineData("station-shell", "{\"version\":1,\"elements\":[]}")]
    [InlineData("station-shell", "{\"format\":\"FORMAT\",\"elements\":[]}")]
    [InlineData("station-shell", "{\"format\":\"FORMAT\",\"version\":1}")]
    [InlineData("station-shell", "{\"format\":\"FORMAT\",\"version\":\"1\",\"elements\":[]}")]
    [InlineData("station-shell", "{\"format\":\"FORMAT\",\"version\":1,\"elements\":null}")]
    [InlineData("station-shell", "[]")]
    [InlineData("vertical-circulation", "{}")]
    [InlineData("vertical-circulation", "{\"otherApplication\":\"existing-data\"}")]
    [InlineData("vertical-circulation", "{\"version\":1,\"elements\":[]}")]
    [InlineData("vertical-circulation", "{\"format\":\"FORMAT\",\"elements\":[]}")]
    [InlineData("vertical-circulation", "{\"format\":\"FORMAT\",\"version\":1}")]
    [InlineData("vertical-circulation", "{\"format\":\"FORMAT\",\"version\":\"1\",\"elements\":[]}")]
    [InlineData("vertical-circulation", "{\"format\":\"FORMAT\",\"version\":1,\"elements\":null}")]
    [InlineData("vertical-circulation", "[]")]
    public void R3_LoadExistingSidecar_FailsClosedWithoutExplicitFormatVersionAndElements(string handoverKind, string content)
    {
        bool isShell = handoverKind == "station-shell";
        string format = isShell ? ShellImportLinkFile.Format : VerticalImportLinkFile.Format;
        string path = Path.Combine(_tempRoot, $"{handoverKind}.incomplete.json");
        File.WriteAllText(path, content.Replace("FORMAT", format));
        StandaloneSidecarModelIdentity active = new("model-guid-active", "Active.rvt", @"C:\Models\Active.rvt");

        Assert.Throws<InvalidOperationException>(() =>
        {
            if (isShell)
            {
                StandaloneImportSafety.LoadExistingShellSidecar(path, active, _ => null);
            }
            else
            {
                StandaloneImportSafety.LoadExistingVerticalSidecar(path, active, _ => null);
            }
        });
    }

    [Theory]
    [InlineData("station-shell")]
    [InlineData("vertical-circulation")]
    public void R3_LoadExistingSidecar_AcceptsAMinimalVersion1FileWithoutModelId(string handoverKind)
    {
        bool isShell = handoverKind == "station-shell";
        string format = isShell ? ShellImportLinkFile.Format : VerticalImportLinkFile.Format;
        string path = Path.Combine(_tempRoot, $"{handoverKind}.v1.json");
        File.WriteAllText(
            path,
            $"{{\"format\":\"{format}\",\"version\":1,\"createdUtc\":\"2026-01-01T00:00:00Z\",\"model\":{{\"title\":\"Active.rvt\",\"path\":\"C:\\\\Models\\\\Active.rvt\"}},\"elements\":[],\"skipped\":[]}}");
        StandaloneSidecarModelIdentity active = new("model-guid-active", "Active.rvt", @"C:\Models\Active.rvt");

        if (isShell)
        {
            Assert.NotNull(StandaloneImportSafety.LoadExistingShellSidecar(path, active, _ => null));
        }
        else
        {
            Assert.NotNull(StandaloneImportSafety.LoadExistingVerticalSidecar(path, active, _ => null));
        }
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
