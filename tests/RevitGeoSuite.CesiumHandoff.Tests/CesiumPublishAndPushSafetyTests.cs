using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.CesiumHandoff;
using Xunit;

namespace RevitGeoSuite.CesiumHandoff.Tests;

public sealed class CesiumPublishAndPushSafetyTests : IDisposable
{
    private readonly string _root;

    public CesiumPublishAndPushSafetyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cesium-safety-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static CesiumPackageBuildInputs CreateFullInputs(string documentKey = "doc-key-1") => new()
    {
        BuildingId = "synthetic-building",
        BuildingName = "Synthetic Building",
        SourceModel = "Synthetic.rvt",
        DocumentKey = documentKey,
        ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
        GeneratorVersion = "1.0.0",
        ProjectEpsg = 6677,
        CoordinateMode = "SharedCoordinates",
        GisEpsg = 6677,
        AnchorLat = 35.69,
        AnchorLon = 139.70,
        AnchorElevationMeters = 40.2,
        GeoidOffsetMeters = 36.7,
        GeoidModel = "EGM2008",
        HeightDatum = CesiumHeightDatums.Tp,
        AnchorEasting = -5995.25,
        AnchorNorthing = -35370.5,
        VerticalDatumEpsg = CesiumVerticalDatums.Jgd2011Epsg,
        NorthReference = CesiumNorthReferences.GridNorth,
        LevelMap = new List<CesiumPackageLevelMapEntry>
        {
            new() { GisLevelId = "lvl-1f", TilesLevelKey = "1f", Name = "1F" },
        },
        GisRules = new CesiumPackageGisRules { Source = "local", Profile = "default", Hash = "abc123" },
        Export = new CesiumPackageExport
        {
            Scope = CesiumExportScopes.Whole,
            LevelOfDetail = "fine",
            ExactPlacement = true,
        },
    };

    private CesiumPackageLayout CreateStagedValidPackage(CesiumPackageLayoutBuilder builder, string destination)
    {
        CesiumPackageLayout staging = builder.CreateStagingLayout(destination);
        File.WriteAllText(Path.Combine(staging.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "synthetic.gpkg"), "new-gpkg");
        builder.WriteManifest(staging, CreateFullInputs());
        return staging;
    }

    // -------------------------------------------------------------------------
    // P1-4: Non-versioned Cesium publish ownership safety
    // -------------------------------------------------------------------------

    [Fact]
    public void P1_4_PublishLayout_RefusesUnownedTilesDirectoryWithoutManifest()
    {
        string dest = Path.Combine(_root, "unowned-tiles");
        Directory.CreateDirectory(Path.Combine(dest, "tiles"));
        string userFile = Path.Combine(dest, "tiles", "important-user-data.txt");
        File.WriteAllText(userFile, "do-not-delete");

        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = CreateStagedValidPackage(builder, dest);
        try
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                builder.PublishLayout(staging, dest));

            Assert.Contains("cesium-package.json", ex.Message);
            Assert.Equal("do-not-delete", File.ReadAllText(userFile));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }

    [Fact]
    public void P1_4_PublishLayout_RefusesUnownedGisDirectoryWithoutManifest()
    {
        string dest = Path.Combine(_root, "unowned-gis");
        Directory.CreateDirectory(Path.Combine(dest, "gis"));
        string userFile = Path.Combine(dest, "gis", "survey-original.gpkg");
        File.WriteAllText(userFile, "do-not-delete");

        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = CreateStagedValidPackage(builder, dest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging, dest));
            Assert.Equal("do-not-delete", File.ReadAllText(userFile));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }

    [Fact]
    public void P1_4_PublishLayout_RefusesCorruptManifestAndUnexpectedFilesInsideManagedDirs()
    {
        // Case 1: corrupt / non-Kanizu manifest
        string corruptDest = Path.Combine(_root, "corrupt-manifest");
        Directory.CreateDirectory(Path.Combine(corruptDest, "tiles"));
        File.WriteAllText(Path.Combine(corruptDest, "tiles", "tileset.json"), "{}");
        File.WriteAllText(Path.Combine(corruptDest, "cesium-package.json"), "{\"schema\":\"other.tool\"}");

        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging1 = CreateStagedValidPackage(builder, corruptDest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging1, corruptDest));
            Assert.True(File.Exists(Path.Combine(corruptDest, "tiles", "tileset.json")));
        }
        finally
        {
            builder.DeleteStagingLayout(staging1);
        }

        // Case 2: valid Kanizu manifest, but user placed an unowned extra file inside tiles/
        string extraFileDest = Path.Combine(_root, "extra-file-in-tiles");
        CesiumPackageLayout existing = builder.CreateLayout(extraFileDest);
        File.WriteAllText(Path.Combine(existing.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(existing.GisDirectory, "synthetic.gpkg"), "old-gpkg");
        builder.WriteManifest(existing, CreateFullInputs());
        string unexpectedFile = Path.Combine(existing.TilesDirectory, "user-notes.txt");
        File.WriteAllText(unexpectedFile, "keep-me");

        CesiumPackageLayout staging2 = CreateStagedValidPackage(builder, extraFileDest);
        try
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                builder.PublishLayout(staging2, extraFileDest));

            Assert.Contains("user-notes.txt", ex.Message);
            Assert.Equal("keep-me", File.ReadAllText(unexpectedFile));
            Assert.Equal("old-gpkg", File.ReadAllText(Path.Combine(existing.GisDirectory, "synthetic.gpkg")));
        }
        finally
        {
            builder.DeleteStagingLayout(staging2);
        }
    }

#if NET6_0_OR_GREATER
    [Fact]
    public void P1_4_PublishLayout_RefusesSymlinkedTilesDirectoryOrFile()
    {
        string externalDir = Path.Combine(_root, "external-target");
        Directory.CreateDirectory(externalDir);
        File.WriteAllText(Path.Combine(externalDir, "secret.txt"), "untouched");

        string dest = Path.Combine(_root, "symlink-dest");
        Directory.CreateDirectory(dest);
        string tilesLink = Path.Combine(dest, "tiles");
        try
        {
            Directory.CreateSymbolicLink(tilesLink, externalDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Some Windows environments without Developer Mode forbid symlink creation; skip cleanly there.
            return;
        }

        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = CreateStagedValidPackage(builder, dest);
        try
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                builder.PublishLayout(staging, dest));

            Assert.Contains("symbolic link", ex.Message);
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(externalDir, "secret.txt")));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }

    [Fact]
    public void P1_4_PublishLayout_RefusesSymlinkedDestinationAncestor()
    {
        string externalTarget = Path.Combine(_root, "ancestor-external-target");
        Directory.CreateDirectory(externalTarget);
        string linkedParent = Path.Combine(_root, "linked-parent");
        try
        {
            Directory.CreateSymbolicLink(linkedParent, externalTarget);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        string destThroughSymlink = Path.Combine(linkedParent, "nested", "package-dest");
        var builder = new CesiumPackageLayoutBuilder();

        Assert.Throws<InvalidOperationException>(() => builder.ValidatePublishDestination(destThroughSymlink));
        Assert.Throws<InvalidOperationException>(() => builder.CreateStagingLayout(destThroughSymlink));

        // Even with a staging layout prepared elsewhere, PublishLayout must refuse the symlinked ancestor.
        string safeScratchDest = Path.Combine(_root, "safe-scratch-dest");
        CesiumPackageLayout staging = CreateStagedValidPackage(builder, safeScratchDest);
        try
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                builder.PublishLayout(staging, destThroughSymlink));
            Assert.Contains("symbolic link", ex.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(externalTarget));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }
#endif

    [Fact]
    public void P1_4_PublishLayout_RefusesManifestMissingSchemaOrVersion()
    {
        var builder = new CesiumPackageLayoutBuilder();

        string missingSchemaDest = Path.Combine(_root, "missing-schema");
        Directory.CreateDirectory(Path.Combine(missingSchemaDest, "tiles"));
        string tilesFile1 = Path.Combine(missingSchemaDest, "tiles", "tileset.json");
        File.WriteAllText(tilesFile1, "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(
            Path.Combine(missingSchemaDest, "cesium-package.json"),
            "{\"version\":1,\"packageId\":\"pkg-1\",\"tiles\":{\"tileset\":\"tiles/tileset.json\"}}");

        CesiumPackageLayout staging1 = CreateStagedValidPackage(builder, missingSchemaDest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging1, missingSchemaDest));
            Assert.Equal("{\"asset\":{\"version\":\"1.1\"}}", File.ReadAllText(tilesFile1));
        }
        finally
        {
            builder.DeleteStagingLayout(staging1);
        }

        string missingVersionDest = Path.Combine(_root, "missing-version");
        Directory.CreateDirectory(Path.Combine(missingVersionDest, "tiles"));
        string tilesFile2 = Path.Combine(missingVersionDest, "tiles", "tileset.json");
        File.WriteAllText(tilesFile2, "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(
            Path.Combine(missingVersionDest, "cesium-package.json"),
            "{\"schema\":\"revitgeosuite.cesium-package\",\"packageId\":\"pkg-2\",\"tiles\":{\"tileset\":\"tiles/tileset.json\"}}");

        CesiumPackageLayout staging2 = CreateStagedValidPackage(builder, missingVersionDest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging2, missingVersionDest));
            Assert.Equal("{\"asset\":{\"version\":\"1.1\"}}", File.ReadAllText(tilesFile2));
        }
        finally
        {
            builder.DeleteStagingLayout(staging2);
        }
    }

    [Fact]
    public void P1_4_PublishLayout_RefusesUndeclaredNestedManifestAndPreservesUnrelatedFiles()
    {
        string dest = Path.Combine(_root, "undeclared-nested-manifest");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout initial = builder.CreateLayout(dest);
        File.WriteAllText(Path.Combine(initial.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(initial.GisDirectory, "synthetic.gpkg"), "old-gpkg");
        builder.WriteManifest(initial, CreateFullInputs());

        // Plant an unrelated user file in tiles/ and an undeclared nested handoff-package-* manifest
        // attempting to claim ownership of that unrelated file via ".." traversal.
        string unrelatedInTiles = Path.Combine(initial.TilesDirectory, "unrelated-user.txt");
        File.WriteAllText(unrelatedInTiles, "preserve-me-tiles");
        string unrelatedInGis = Path.Combine(initial.GisDirectory, "unrelated-gis.txt");
        File.WriteAllText(unrelatedInGis, "preserve-me-gis");

        string nestedDir = Path.Combine(initial.GisDirectory, "handoff-package-20261214-000000");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(
            Path.Combine(nestedDir, "package-manifest.json"),
            "{\"files\":[{\"relativePath\":\"../../tiles/unrelated-user.txt\"},{\"relativePath\":\"../unrelated-gis.txt\"}]}");

        CesiumPackageLayout staging = CreateStagedValidPackage(builder, dest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging, dest));
            Assert.Equal("preserve-me-tiles", File.ReadAllText(unrelatedInTiles));
            Assert.Equal("preserve-me-gis", File.ReadAllText(unrelatedInGis));
            Assert.Equal("old-gpkg", File.ReadAllText(Path.Combine(initial.GisDirectory, "synthetic.gpkg")));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }

    [Fact]
    public void P1_4_RepeatDefaultCesiumPublication_WithExportDiagnostics_SucceedsAndPreservesRootUnrelatedFiles()
    {
        string dest = Path.Combine(_root, "repeat-default-publish");
        Directory.CreateDirectory(dest);
        string unrelatedRootFile = Path.Combine(dest, "operator-notes.txt");
        File.WriteAllText(unrelatedRootFile, "do-not-touch");

        var builder = new CesiumPackageLayoutBuilder();

        // First real default publication (includes gis/export-diagnostics.json, gis/gis-fields.json, tileset + glb + levels).
        CesiumPackageLayout staging1 = builder.CreateStagingLayout(dest);
        File.WriteAllText(
            Path.Combine(staging1.TilesDirectory, "tileset.json"),
            "{\"asset\":{\"version\":\"1.1\"},\"root\":{\"content\":{\"uri\":\"model.glb\"}}}");
        File.WriteAllText(Path.Combine(staging1.TilesDirectory, "model.glb"), "glb-v1");
        File.WriteAllText(Path.Combine(staging1.TilesDirectory, "levels.json"), "{\"levels\":[]}");
        File.WriteAllText(Path.Combine(staging1.GisDirectory, "synthetic.gpkg"), "gpkg-v1");
        File.WriteAllText(Path.Combine(staging1.GisDirectory, "gis-fields.json"), "{\"fields\":[]}");
        File.WriteAllText(Path.Combine(staging1.GisDirectory, "export-diagnostics.json"), "{\"run\":1}");
        CesiumPackageManifest manifest1 = builder.WriteManifest(staging1, CreateFullInputs());
        CesiumPackageLayout published1 = builder.PublishLayout(staging1, dest);

        Assert.True(File.Exists(Path.Combine(published1.GisDirectory, "export-diagnostics.json")));
        Assert.Equal("do-not-touch", File.ReadAllText(unrelatedRootFile));

        // Second real default publication to the same output folder MUST succeed!
        CesiumPackageLayout staging2 = builder.CreateStagingLayout(dest);
        File.WriteAllText(
            Path.Combine(staging2.TilesDirectory, "tileset.json"),
            "{\"asset\":{\"version\":\"1.1\"},\"root\":{\"content\":{\"uri\":\"model.glb\"}}}");
        File.WriteAllText(Path.Combine(staging2.TilesDirectory, "model.glb"), "glb-v2");
        File.WriteAllText(Path.Combine(staging2.TilesDirectory, "levels.json"), "{\"levels\":[]}");
        File.WriteAllText(Path.Combine(staging2.GisDirectory, "synthetic.gpkg"), "gpkg-v2");
        File.WriteAllText(Path.Combine(staging2.GisDirectory, "gis-fields.json"), "{\"fields\":[]}");
        File.WriteAllText(Path.Combine(staging2.GisDirectory, "export-diagnostics.json"), "{\"run\":2}");
        CesiumPackageManifest manifest2 = builder.WriteManifest(staging2, CreateFullInputs());
        CesiumPackageLayout published2 = builder.PublishLayout(staging2, dest);

        Assert.NotEqual(manifest1.PackageId, manifest2.PackageId);
        Assert.Equal("gis/export-diagnostics.json", manifest1.Gis!.Diagnostics);
        Assert.Equal("gis/export-diagnostics.json", manifest2.Gis!.Diagnostics);
        Assert.Equal("glb-v2", File.ReadAllText(Path.Combine(published2.TilesDirectory, "model.glb")));
        Assert.Equal("gpkg-v2", File.ReadAllText(Path.Combine(published2.GisDirectory, "synthetic.gpkg")));
        Assert.Equal("{\"run\":2}", File.ReadAllText(Path.Combine(published2.GisDirectory, "export-diagnostics.json")));
        Assert.Equal("do-not-touch", File.ReadAllText(unrelatedRootFile));
    }

    [Fact]
    public void P1_4_PublishLayout_RefusesUndeclaredExportDiagnosticsAndPackageManifestTraversal()
    {
        var builder = new CesiumPackageLayoutBuilder();

        // Case 1: gis/export-diagnostics.json exists on disk, but cesium-package.json did NOT declare it.
        string undeclaredDiagDest = Path.Combine(_root, "undeclared-diagnostics");
        CesiumPackageLayout initial1 = builder.CreateLayout(undeclaredDiagDest);
        File.WriteAllText(Path.Combine(initial1.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(initial1.GisDirectory, "synthetic.gpkg"), "old-gpkg");
        CesiumPackageManifest manifest1 = builder.WriteManifest(initial1, CreateFullInputs());
        Assert.Null(manifest1.Gis!.Diagnostics);
        string plantedDiagnostics = Path.Combine(initial1.GisDirectory, "export-diagnostics.json");
        File.WriteAllText(plantedDiagnostics, "{\"user\":\"custom\"}");

        CesiumPackageLayout staging1 = CreateStagedValidPackage(builder, undeclaredDiagDest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging1, undeclaredDiagDest));
            Assert.Equal("{\"user\":\"custom\"}", File.ReadAllText(plantedDiagnostics));
        }
        finally
        {
            builder.DeleteStagingLayout(staging1);
        }

        // Case 2: declared gis/package-manifest.json tries to escape into ../tiles/unrelated.txt.
        string traversalDest = Path.Combine(_root, "manifest-traversal");
        CesiumPackageLayout initial2 = builder.CreateLayout(traversalDest);
        File.WriteAllText(Path.Combine(initial2.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        string unrelatedInTiles = Path.Combine(initial2.TilesDirectory, "unrelated.txt");
        File.WriteAllText(unrelatedInTiles, "keep-tiles-unrelated");
        File.WriteAllText(Path.Combine(initial2.GisDirectory, "synthetic.gpkg"), "old-gpkg");
        File.WriteAllText(
            Path.Combine(initial2.GisDirectory, "package-manifest.json"),
            "{\"files\":[{\"relativePath\":\"../tiles/unrelated.txt\"}]}");
        File.WriteAllText(
            initial2.ManifestPath,
            "{\"schema\":\"revitgeosuite.cesium-package\",\"version\":1,\"packageId\":\"pkg-t\",\"tiles\":{\"tileset\":\"tiles/tileset.json\"},\"gis\":{\"format\":\"geopackage\",\"artifacts\":[{\"path\":\"gis/synthetic.gpkg\"}],\"packageManifest\":\"gis/package-manifest.json\"}}");

        CesiumPackageLayout staging2 = CreateStagedValidPackage(builder, traversalDest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging2, traversalDest));
            Assert.Equal("keep-tiles-unrelated", File.ReadAllText(unrelatedInTiles));
        }
        finally
        {
            builder.DeleteStagingLayout(staging2);
        }
    }

    [Fact]
    public async Task P1_4_ExplicitGisDiagnosticsPath_SurvivesPushAndThirdRepeatPublication()
    {
        string dest = Path.Combine(_root, "explicit-diag-push-repeat");
        var builder = new CesiumPackageLayoutBuilder();

        // Publication 1 with explicit GisDiagnosticsPath (mirroring CesiumExportHandlers).
        CesiumPackageLayout staging1 = builder.CreateStagingLayout(dest);
        File.WriteAllText(Path.Combine(staging1.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(staging1.GisDirectory, "synthetic.gpkg"), "gpkg-1");
        string diagPath1 = Path.Combine(staging1.GisDirectory, "export-diagnostics.json");
        File.WriteAllText(diagPath1, "{\"exportedAtUtc\":\"2026-12-14T00:00:00Z\"}");
        CesiumPackageBuildInputs inputs1 = CreateFullInputs("doc-key-diag");
        inputs1.GisDiagnosticsPath = diagPath1;
        CesiumPackageManifest m1 = builder.WriteManifest(staging1, inputs1);
        Assert.Equal("gis/export-diagnostics.json", m1.Gis!.Diagnostics);
        builder.PublishLayout(staging1, dest);

        // Push to viewer rewrites cesium-package.json and MUST preserve gis.diagnostics.
        var handler = new StubHttpMessageHandler(HttpStatusCode.OK, "{\"ok\":true}");
        using HttpClient okHttp = new(handler);
        using CesiumViewerPushClient pushClient = new(okHttp);
        (CesiumPackageManifest pushedManifest, CesiumViewerPushResult pushResult) = await CesiumPackageFolderComposer.PushFolderAsync(
            dest,
            new CesiumPackageBuildInputs
            {
                BuildingId = "synthetic-building",
                BuildingName = "Synthetic Building",
                SourceModel = "Synthetic.rvt",
                DocumentKey = "doc-key-diag",
                ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
                GeneratorVersion = "1.0.0",
            },
            pushClient.PushAsync,
            "http://localhost:8080",
            token: null,
            CancellationToken.None);
        Assert.Equal(CesiumViewerPushStatus.Success, pushResult.Status);
        Assert.Equal("gis/export-diagnostics.json", pushedManifest.Gis!.Diagnostics);

        // Publication 2 after push MUST still succeed, and ContentHash stays identical when only diagnostics timestamp changes.
        CesiumPackageLayout staging2 = builder.CreateStagingLayout(dest);
        File.WriteAllText(Path.Combine(staging2.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(staging2.GisDirectory, "synthetic.gpkg"), "gpkg-1");
        string diagPath2 = Path.Combine(staging2.GisDirectory, "export-diagnostics.json");
        File.WriteAllText(diagPath2, "{\"exportedAtUtc\":\"2026-12-14T01:00:00Z\"}");
        CesiumPackageBuildInputs inputs2 = CreateFullInputs("doc-key-diag");
        inputs2.GisDiagnosticsPath = diagPath2;
        CesiumPackageManifest m2 = builder.WriteManifest(staging2, inputs2);
        Assert.Equal(m1.ContentHash, m2.ContentHash);
        CesiumPackageLayout published2 = builder.PublishLayout(staging2, dest);
        Assert.Equal("{\"exportedAtUtc\":\"2026-12-14T01:00:00Z\"}", File.ReadAllText(Path.Combine(published2.GisDirectory, "export-diagnostics.json")));
    }

    // -------------------------------------------------------------------------
    // P1-5: cesium.push preserves CRS & Anchor and does NOT mutate manifest before push succeeds
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P1_5_PushFailure_DoesNotOverwriteManifestAndPreservesCrsAndAnchor()
    {
        string pkgDir = Path.Combine(_root, "push-fail-pkg");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(pkgDir);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "synthetic.gpkg"), "gpkg");
        CesiumPackageManifest originalManifest = builder.WriteManifest(layout, CreateFullInputs("doc-key-1"));
        string originalJson = File.ReadAllText(layout.ManifestPath);

        // Simulate cesium.push inputs (which do NOT populate ProjectEpsg/GisEpsg/Anchor*!).
        CesiumPackageBuildInputs pushInputs = new()
        {
            BuildingId = "synthetic-building",
            BuildingName = "Synthetic Building",
            SourceModel = "Synthetic.rvt",
            DocumentKey = "doc-key-1",
            ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
            GeneratorVersion = "1.0.0",
        };

        using HttpClient failingHttp = new(new StubHttpMessageHandler(HttpStatusCode.InternalServerError, "server error"));
        using CesiumViewerPushClient pushClient = new(failingHttp);

        (CesiumPackageManifest composed, CesiumViewerPushResult pushResult) = await CesiumPackageFolderComposer.PushFolderAsync(
            pkgDir,
            pushInputs,
            pushClient.PushAsync,
            "http://localhost:8080",
            token: null,
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.ServerError, pushResult.Status);
        // Composed manifest preserved CRS & Anchor in memory.
        Assert.NotNull(composed.Crs);
        Assert.Equal(6677, composed.Crs!.ProjectEpsg);
        Assert.NotNull(composed.Anchor);
        Assert.Equal(35.69, composed.Anchor!.Lat, 6);
        // Manifest on disk was NOT overwritten on push failure!
        Assert.Equal(originalJson, File.ReadAllText(layout.ManifestPath));
        Assert.Equal(originalManifest.PackageId, CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(layout.ManifestPath)).PackageId);
    }

    [Fact]
    public async Task P1_5_PushFailure_OnFolderWithoutManifest_LeavesNoManifestWritten()
    {
        string folder = Path.Combine(_root, "push-fail-no-manifest");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");

        CesiumPackageBuildInputs pushInputs = new()
        {
            BuildingId = "synthetic-building",
            BuildingName = "Synthetic Building",
            DocumentKey = "doc-key-2",
            GeneratorVersion = "1.0.0",
        };

        using HttpClient failingHttp = new(new StubHttpMessageHandler(HttpStatusCode.Unauthorized, "unauthorized"));
        using CesiumViewerPushClient pushClient = new(failingHttp);

        (_, CesiumViewerPushResult pushResult) = await CesiumPackageFolderComposer.PushFolderAsync(
            folder,
            pushInputs,
            pushClient.PushAsync,
            "http://localhost:8080",
            token: null,
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.ServerError, pushResult.Status);
        Assert.False(File.Exists(Path.Combine(folder, "cesium-package.json")));
    }

    [Fact]
    public async Task P1_5_PushSuccess_PreservesExistingCrsAndAnchorInUploadedAndSavedManifest()
    {
        string pkgDir = Path.Combine(_root, "push-success-pkg");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(pkgDir);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "synthetic.gpkg"), "gpkg");
        builder.WriteManifest(layout, CreateFullInputs("doc-key-1"));

        CesiumPackageBuildInputs pushInputs = new()
        {
            BuildingId = "synthetic-building",
            BuildingName = "Synthetic Building",
            SourceModel = "Synthetic.rvt",
            DocumentKey = "doc-key-1",
            ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
            GeneratorVersion = "1.0.1",
        };

        var handler = new StubHttpMessageHandler(HttpStatusCode.OK, "{\"ok\":true}");
        using HttpClient okHttp = new(handler);
        using CesiumViewerPushClient pushClient = new(okHttp);

        (CesiumPackageManifest composed, CesiumViewerPushResult pushResult) = await CesiumPackageFolderComposer.PushFolderAsync(
            pkgDir,
            pushInputs,
            pushClient.PushAsync,
            "http://localhost:8080",
            token: "test-token",
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, pushResult.Status);
        Assert.NotNull(handler.UploadedManifestJson);

        CesiumPackageManifest uploaded = CesiumPackageManifestSerializer.Deserialize(handler.UploadedManifestJson!);
        Assert.NotNull(uploaded.Crs);
        Assert.Equal(6677, uploaded.Crs!.ProjectEpsg);
        Assert.Equal("SharedCoordinates", uploaded.Crs.CoordinateMode);
        Assert.Equal(CesiumVerticalDatums.Jgd2011Epsg, uploaded.Crs.VerticalDatumEpsg);
        Assert.NotNull(uploaded.Anchor);
        Assert.Equal(35.69, uploaded.Anchor!.Lat, 6);
        Assert.Equal(139.70, uploaded.Anchor.Lon, 6);
        Assert.Equal(40.2, uploaded.Anchor.ElevationMeters, 6);
        Assert.Equal(CesiumHeightDatums.Tp, uploaded.Anchor.HeightDatum);

        // Saved manifest on disk matches composed manifest and keeps valid CRS & Anchor!
        CesiumPackageManifest saved = CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(layout.ManifestPath));
        Assert.Equal(composed.PackageId, saved.PackageId);
        Assert.NotNull(saved.Crs);
        Assert.Equal(6677, saved.Crs!.ProjectEpsg);
        Assert.NotNull(saved.Anchor);
        Assert.Equal(35.69, saved.Anchor!.Lat, 6);
        Assert.Equal("1.0.1", saved.Generator!.Version);
    }

    // -------------------------------------------------------------------------
    // R3: a push never adopts files into a managed package, so a later publish cannot delete them
    // -------------------------------------------------------------------------

    private static CesiumPackageBuildInputs PushInputs(string documentKey = "doc-key-1") => new()
    {
        BuildingId = "synthetic-building",
        BuildingName = "Synthetic Building",
        SourceModel = "Synthetic.rvt",
        DocumentKey = documentKey,
        ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
        GeneratorVersion = "1.0.0",
    };

    private static Func<CesiumViewerPushRequest, CancellationToken, Task<CesiumViewerPushResult>> CountingPush(List<CesiumViewerPushRequest> calls) =>
        (request, _) =>
        {
            calls.Add(request);
            return Task.FromResult(new CesiumViewerPushResult(CesiumViewerPushStatus.Success, "ok"));
        };

    [Theory]
    [InlineData("gis/personal.gpkg", null)]
    [InlineData("gis/notes.txt", "gis/package-manifest.json")]
    [InlineData("tiles/tileset-extra/tileset.json", null)]
    public async Task R3_PushToManagedPackage_RefusesUndeclaredFilesBeforePushAndNextPublishKeepsThem(
        string unexpectedRelative,
        string? nestedManifestRelative)
    {
        string dest = Path.Combine(_root, "managed-push-undeclared");
        var builder = new CesiumPackageLayoutBuilder();
        builder.PublishLayout(CreateStagedValidPackage(builder, dest), dest);
        string manifestBefore = File.ReadAllText(Path.Combine(dest, "cesium-package.json"));

        string unexpected = Path.Combine(dest, unexpectedRelative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(unexpected)!);
        File.WriteAllText(unexpected, "operator data");
        if (nestedManifestRelative is not null)
        {
            File.WriteAllText(
                Path.Combine(dest, nestedManifestRelative.Replace('/', Path.DirectorySeparatorChar)),
                "{\"files\":[{\"relativePath\":\"notes.txt\"}]}");
        }

        var calls = new List<CesiumViewerPushRequest>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CesiumPackageFolderComposer.PushFolderAsync(
            dest, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => CesiumPackageFolderComposer.ComposeFromFolder(dest, PushInputs()));

        Assert.Empty(calls);
        Assert.Equal(manifestBefore, File.ReadAllText(Path.Combine(dest, "cesium-package.json")));

        CesiumPackageLayout staging = CreateStagedValidPackage(builder, dest);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging, dest));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }

        Assert.Equal("operator data", File.ReadAllText(unexpected));
    }

    [Fact]
    public async Task R3_PushToManagedPackage_RefusesToAdoptArtifactsOutsideItsSections()
    {
        string dest = Path.Combine(_root, "managed-push-root-artifact");
        var builder = new CesiumPackageLayoutBuilder();
        builder.PublishLayout(CreateStagedValidPackage(builder, dest), dest);
        string strayGpkg = Path.Combine(dest, "operator-copy.gpkg");
        File.WriteAllText(strayGpkg, "operator data");

        var calls = new List<CesiumViewerPushRequest>();
        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => CesiumPackageFolderComposer.PushFolderAsync(
            dest, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None));

        Assert.Contains("operator-copy.gpkg", refusal.Message);
        Assert.Empty(calls);
        Assert.True(File.Exists(strayGpkg));
    }

    [Fact]
    public async Task R3_PushToManagedPackage_SendsExactlyTheDeclaredPayloadAndAllowsRepublish()
    {
        string dest = Path.Combine(_root, "managed-push-ok");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(dest);
        File.WriteAllText(Path.Combine(staging.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "synthetic.gpkg"), "gpkg");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "gis-fields.json"), "{}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "export-diagnostics.json"), "{}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "package-manifest.json"), "{\"files\":[{\"relativePath\":\"synthetic.gpkg\"}]}");
        CesiumPackageManifest published = builder.WriteManifest(staging, CreateFullInputs());
        builder.PublishLayout(staging, dest);

        var calls = new List<CesiumViewerPushRequest>();
        (CesiumPackageManifest pushed, CesiumViewerPushResult result) = await CesiumPackageFolderComposer.PushFolderAsync(
            dest, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Single(calls);
        Assert.Equal(published.ContentHash, pushed.ContentHash);
        Assert.Equal("gis/export-diagnostics.json", pushed.Gis!.Diagnostics);
        Assert.Equal("gis/package-manifest.json", pushed.Gis.PackageManifest);
        Assert.Equal(published.Source!.ModelId, pushed.Source!.ModelId);
        builder.ValidatePublishDestination(dest);
        builder.PublishLayout(CreateStagedValidPackage(builder, dest), dest);
    }

    [Fact]
    public async Task R3_PushToUnmanagedFolder_StillDescribesNewArtifacts()
    {
        string folder = Path.Combine(_root, "unmanaged-export");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "floor-a.gpkg"), "a");
        var calls = new List<CesiumViewerPushRequest>();
        await CesiumPackageFolderComposer.PushFolderAsync(folder, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None);

        File.WriteAllText(Path.Combine(folder, "floor-b.gpkg"), "b");
        (CesiumPackageManifest second, _) = await CesiumPackageFolderComposer.PushFolderAsync(
            folder, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None);

        Assert.Equal(2, calls.Count);
        Assert.Equal(new[] { "floor-a.gpkg", "floor-b.gpkg" }, second.Gis!.Artifacts!.ConvertAll(artifact => artifact.Path));
    }

    // -------------------------------------------------------------------------
    // R4: files the GIS export generates beside its GeoPackage (a profile with QGIS artifacts on)
    // are declared from the export's own list, so repeat publication and push keep working
    // -------------------------------------------------------------------------

    private static readonly string[] GeneratedQgisFiles = { "Station.qgs", "unit.qml", "layer-groups.json" };

    /// <summary>Stages what the headless GIS export writes into gis/ when the profile asks for QGIS artifacts.</summary>
    private static CesiumPackageLayout StageExportWithGeneratedFiles(
        CesiumPackageLayoutBuilder builder,
        string destination,
        string gpkgContent,
        out CesiumPackageManifest manifest,
        bool declareGenerated = true)
    {
        CesiumPackageLayout staging = builder.CreateStagingLayout(destination);
        File.WriteAllText(Path.Combine(staging.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
        File.WriteAllText(Path.Combine(staging.GisDirectory, "synthetic.gpkg"), gpkgContent);
        var generated = new List<string>();
        foreach (string name in GeneratedQgisFiles)
        {
            string path = Path.Combine(staging.GisDirectory, name);
            File.WriteAllText(path, $"generated {name} {gpkgContent}");
            generated.Add(path);
        }

        CesiumPackageBuildInputs inputs = CreateFullInputs();
        inputs.GisGeneratedFilePaths = declareGenerated ? generated : null;
        manifest = builder.WriteManifest(staging, inputs);
        return staging;
    }

    [Fact]
    public void R4_GeneratedGisFiles_AreDeclaredAndSurviveRepeatPublication()
    {
        string dest = Path.Combine(_root, "generated-repeat");
        var builder = new CesiumPackageLayoutBuilder();

        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-1", out CesiumPackageManifest first), dest);
        Assert.Equal(new[] { "gis/layer-groups.json", "gis/Station.qgs", "gis/unit.qml" }, first.Gis!.GeneratedFiles);

        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-2", out _), dest);

        foreach (string name in GeneratedQgisFiles)
        {
            Assert.Equal($"generated {name} gpkg-2", File.ReadAllText(Path.Combine(dest, "gis", name)));
        }
    }

    [Fact]
    public void R4_GeneratedGisFiles_LeaveTheContentHashAsWithoutThem()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout withGenerated = StageExportWithGeneratedFiles(
            builder, Path.Combine(_root, "hash-with"), "gpkg", out CesiumPackageManifest withManifest);
        CesiumPackageLayout plain = builder.CreateStagingLayout(Path.Combine(_root, "hash-without"));
        try
        {
            File.WriteAllText(Path.Combine(plain.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
            File.WriteAllText(Path.Combine(plain.GisDirectory, "synthetic.gpkg"), "gpkg");
            CesiumPackageManifest plainManifest = builder.WriteManifest(plain, CreateFullInputs());

            Assert.Equal(plainManifest.ContentHash, withManifest.ContentHash);
            Assert.Null(plainManifest.Gis!.GeneratedFiles);
            Assert.DoesNotContain("generatedFiles", File.ReadAllText(plain.ManifestPath));
        }
        finally
        {
            builder.DeleteStagingLayout(withGenerated);
            builder.DeleteStagingLayout(plain);
        }
    }

    [Fact]
    public async Task R4_GeneratedGisFiles_SurvivePushThenRepublishWithoutBeingSent()
    {
        string dest = Path.Combine(_root, "generated-push");
        var builder = new CesiumPackageLayoutBuilder();
        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-1", out CesiumPackageManifest published), dest);

        var calls = new List<CesiumViewerPushRequest>();
        (CesiumPackageManifest pushed, CesiumViewerPushResult result) = await CesiumPackageFolderComposer.PushFolderAsync(
            dest, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Single(calls);
        Assert.Equal(published.Gis!.GeneratedFiles, pushed.Gis!.GeneratedFiles);
        Assert.Equal(published.ContentHash, pushed.ContentHash);
        Assert.Equal(
            published.Gis.GeneratedFiles,
            CesiumPackageManifestSerializer.Deserialize(File.ReadAllText(Path.Combine(dest, "cesium-package.json"))).Gis!.GeneratedFiles);

        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-2", out _), dest);
        foreach (string name in GeneratedQgisFiles)
        {
            Assert.Equal($"generated {name} gpkg-2", File.ReadAllText(Path.Combine(dest, "gis", name)));
        }
    }

    [Fact]
    public async Task R4_PushWithStaleGeneratedPaths_KeepsTheDeclaredFiles()
    {
        string dest = Path.Combine(_root, "generated-push-stale");
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = StageExportWithGeneratedFiles(builder, dest, "gpkg-1", out CesiumPackageManifest published);
        builder.PublishLayout(staging, dest);

        CesiumPackageBuildInputs inputs = PushInputs();
        inputs.GisGeneratedFilePaths = new List<string> { Path.Combine(staging.GisDirectory, "Station.qgs") };
        (CesiumPackageManifest pushed, _) = await CesiumPackageFolderComposer.PushFolderAsync(
            dest, inputs, CountingPush(new List<CesiumViewerPushRequest>()), "offline", null, CancellationToken.None);

        Assert.Equal(published.Gis!.GeneratedFiles, pushed.Gis!.GeneratedFiles);
        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-2", out _), dest);
    }

    [Fact]
    public async Task R4_UndeclaredQgisFiles_AreStillRefusedAndKept()
    {
        string dest = Path.Combine(_root, "generated-undeclared");
        var builder = new CesiumPackageLayoutBuilder();
        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-1", out CesiumPackageManifest published, declareGenerated: false), dest);
        Assert.Null(published.Gis!.GeneratedFiles);

        var calls = new List<CesiumViewerPushRequest>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CesiumPackageFolderComposer.PushFolderAsync(
            dest, PushInputs(), CountingPush(calls), "offline", null, CancellationToken.None));
        Assert.Empty(calls);

        CesiumPackageLayout staging = StageExportWithGeneratedFiles(builder, dest, "gpkg-2", out _);
        try
        {
            Assert.Throws<InvalidOperationException>(() => builder.PublishLayout(staging, dest));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }

        Assert.Equal("generated Station.qgs gpkg-1", File.ReadAllText(Path.Combine(dest, "gis", "Station.qgs")));
    }

    [Fact]
    public async Task R4_PushCannotAdoptOperatorFilesAsGenerated()
    {
        string dest = Path.Combine(_root, "generated-adopt");
        var builder = new CesiumPackageLayoutBuilder();
        builder.PublishLayout(StageExportWithGeneratedFiles(builder, dest, "gpkg-1", out _), dest);
        string operatorFile = Path.Combine(dest, "gis", "operator.qgs");
        File.WriteAllText(operatorFile, "operator data");

        CesiumPackageBuildInputs inputs = PushInputs();
        inputs.GisGeneratedFilePaths = new List<string> { "gis/operator.qgs" };
        var calls = new List<CesiumViewerPushRequest>();
        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => CesiumPackageFolderComposer.PushFolderAsync(
            dest, inputs, CountingPush(calls), "offline", null, CancellationToken.None));

        Assert.Contains("operator.qgs", refusal.Message);
        Assert.Empty(calls);
        Assert.Equal("operator data", File.ReadAllText(operatorFile));
    }

    [Theory]
    [InlineData("tiles/extra.qgs")]
    [InlineData("outside.qgs")]
    [InlineData("../escape.qgs")]
    public void R4_GeneratedPathsOutsideGis_AreRefused(string relative)
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(Path.Combine(_root, "generated-outside"));
        try
        {
            File.WriteAllText(Path.Combine(staging.TilesDirectory, "tileset.json"), "{\"asset\":{\"version\":\"1.1\"}}");
            File.WriteAllText(Path.Combine(staging.GisDirectory, "synthetic.gpkg"), "gpkg");
            string path = Path.GetFullPath(Path.Combine(staging.RootDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
            File.WriteAllText(path, "<qgis/>");
            CesiumPackageBuildInputs inputs = CreateFullInputs();
            inputs.GisGeneratedFilePaths = new List<string> { path };

            Assert.Throws<InvalidOperationException>(() => builder.WriteManifest(staging, inputs));
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }

    [Fact]
    public void R4_GeneratedPathsThatDoNotExist_AreLeftOut()
    {
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout staging = builder.CreateStagingLayout(Path.Combine(_root, "generated-missing"));
        try
        {
            File.WriteAllText(Path.Combine(staging.GisDirectory, "synthetic.gpkg"), "gpkg");
            File.WriteAllText(Path.Combine(staging.GisDirectory, "Station.qgs"), "<qgis/>");
            CesiumPackageBuildInputs inputs = CreateFullInputs();
            inputs.GisGeneratedFilePaths = new List<string>
            {
                Path.Combine(staging.GisDirectory, "Station.qgs"),
                Path.Combine(staging.GisDirectory, "missing.qml"),
                "gis/Station.qgs",
            };

            CesiumPackageManifest manifest = builder.WriteManifest(staging, inputs);

            Assert.Equal(new[] { "gis/Station.qgs" }, manifest.Gis!.GeneratedFiles);
        }
        finally
        {
            builder.DeleteStagingLayout(staging);
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _body;

        public StubHttpMessageHandler(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        public string? UploadedManifestJson { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is MultipartContent multipart)
            {
                foreach (HttpContent part in multipart)
                {
                    string? name = part.Headers.ContentDisposition?.Name?.Trim('"');
                    if (string.Equals(name, "cesium-package.json", StringComparison.Ordinal))
                    {
                        UploadedManifestJson = await part.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }
            }

            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body),
            };
        }
    }
}
