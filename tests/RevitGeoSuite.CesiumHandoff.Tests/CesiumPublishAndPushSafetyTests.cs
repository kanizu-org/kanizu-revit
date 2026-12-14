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
#endif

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
