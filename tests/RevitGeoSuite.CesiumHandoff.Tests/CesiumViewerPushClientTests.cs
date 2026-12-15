using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.CesiumHandoff;
using Xunit;

namespace RevitGeoSuite.CesiumHandoff.Tests;

public sealed class CesiumViewerPushClientTests : IDisposable
{
    private readonly string _packageRoot;

    public CesiumViewerPushClientTests()
    {
        _packageRoot = Path.Combine(Path.GetTempPath(), "cesium-push-tests", Guid.NewGuid().ToString("N"));
        var builder = new CesiumPackageLayoutBuilder();
        CesiumPackageLayout layout = builder.CreateLayout(_packageRoot);
        File.WriteAllText(
            Path.Combine(layout.TilesDirectory, "tileset.json"),
            "{\"asset\":{},\"root\":{\"content\":{\"uri\":\"content.glb\"}}}");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "content.glb"), "GLBBYTES");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "tower.gpkg"), "GPKG");
        File.WriteAllText(Path.Combine(_packageRoot, "unrelated-secret.txt"), "PRIVATE");
        builder.WriteManifest(layout, new CesiumPackageBuildInputs
        {
            BuildingId = "tower",
            BuildingName = "Tower",
            GeneratorVersion = "1.0.0",
        });
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_packageRoot))
            {
                Directory.Delete(_packageRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class StubServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public StubServer(int statusCode, string responseBody)
        {
            Port = FindFreePort();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }

                    RequestPath = context.Request.Url?.AbsolutePath;
                    AuthorizationHeader = context.Request.Headers["Authorization"];
                    ContentType = context.Request.ContentType;
                    using (var memory = new MemoryStream())
                    {
                        await context.Request.InputStream.CopyToAsync(memory).ConfigureAwait(false);
                        RequestBody = Encoding.UTF8.GetString(memory.ToArray());
                    }

                    byte[] body = Encoding.UTF8.GetBytes(responseBody);
                    context.Response.StatusCode = statusCode;
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(body, 0, body.Length);
                    context.Response.Close();
                }
            });
        }

        public int Port { get; }

        public string? RequestPath { get; private set; }

        public string? AuthorizationHeader { get; private set; }

        public string? ContentType { get; private set; }

        public string? RequestBody { get; private set; }

        private static int FindFreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public void Dispose()
        {
            try
            {
                _listener.Stop();
                _listener.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    [Fact]
    public async Task PushAsync_SendsMultipartWithManifestAndFiles()
    {
        using var server = new StubServer(200, "{\"ok\":true,\"packageId\":\"p1\"}");
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Equal("/api/import-package", server.RequestPath);
        Assert.StartsWith("multipart/form-data", server.ContentType);
        Assert.Contains("cesium-package.json", server.RequestBody);
        Assert.Contains("tiles/tileset.json", server.RequestBody);
        Assert.Contains("tiles/content.glb", server.RequestBody);
        Assert.Contains("gis/tower.gpkg", server.RequestBody);
        Assert.DoesNotContain("unrelated-secret.txt", server.RequestBody);
        Assert.DoesNotContain("PRIVATE", server.RequestBody);
    }

    [Theory]
    [InlineData("Files", "RelativePath")]
    [InlineData("files", "relativePath")]
    public async Task PushAsync_SendsPackageManifestReferences(
        string filesProperty,
        string relativePathProperty)
    {
        string gisDirectory = Path.Combine(_packageRoot, "gis");
        File.WriteAllText(Path.Combine(gisDirectory, "preview.png"), "PREVIEW");
        File.WriteAllText(
            Path.Combine(gisDirectory, "package-manifest.json"),
            $"{{\"{filesProperty}\":[{{\"{relativePathProperty}\":\"preview.png\"}}]}}");
        new CesiumPackageLayoutBuilder().WriteManifest(new CesiumPackageLayout(_packageRoot), new CesiumPackageBuildInputs
        {
            BuildingId = "tower",
            BuildingName = "Tower",
            GeneratorVersion = "1.0.0",
        });
        using var server = new StubServer(200, "{\"ok\":true}");
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Contains("gis/package-manifest.json", server.RequestBody);
        Assert.Contains("gis/preview.png", server.RequestBody);
        Assert.Contains("PREVIEW", server.RequestBody);
    }

    [Fact]
    public async Task PushAsync_SendsManifestReferencedShapefileSidecars()
    {
        string gisDirectory = Path.Combine(_packageRoot, "gis");
        File.WriteAllText(Path.Combine(gisDirectory, "legacy.shp"), "SHPDATA");
        File.WriteAllText(Path.Combine(gisDirectory, "legacy.dbf"), "DBFDATA");
        File.WriteAllText(Path.Combine(gisDirectory, "legacy.shx"), "SHXDATA");
        File.WriteAllText(
            Path.Combine(gisDirectory, "package-manifest.json"),
            "{\"Files\":[{\"RelativePath\":\"legacy.shp\"}]}");
        new CesiumPackageLayoutBuilder().WriteManifest(new CesiumPackageLayout(_packageRoot), new CesiumPackageBuildInputs
        {
            BuildingId = "tower",
            BuildingName = "Tower",
            GeneratorVersion = "1.0.0",
        });
        using var server = new StubServer(200, "{\"ok\":true}");
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Contains("gis/legacy.shp", server.RequestBody);
        Assert.Contains("gis/legacy.dbf", server.RequestBody);
        Assert.Contains("gis/legacy.shx", server.RequestBody);
        Assert.Contains("DBFDATA", server.RequestBody);
    }

    [Fact]
    public async Task PushAsync_SendsBearerTokenWhenConfigured()
    {
        using var server = new StubServer(200, "{\"ok\":true}");
        var client = new CesiumViewerPushClient();

        await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
                Token = "secret-token",
            },
            CancellationToken.None);

        Assert.Equal("Bearer secret-token", server.AuthorizationHeader);
    }

    [Fact]
    public async Task PushAsync_ServerErrorReportsServerError()
    {
        using var server = new StubServer(401, "{\"error\":\"unauthorized\"}");
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.ServerError, result.Status);
        Assert.Contains("401", result.Message);
    }

    [Fact]
    public async Task PushAsync_UnreachableViewerReportsUnreachable()
    {
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                // A port from the TEST-NET range that nothing listens on locally.
                ViewerUrl = "http://localhost:1",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Unreachable, result.Status);
    }

    [Fact]
    public async Task PushAsync_MissingManifestThrows()
    {
        var client = new CesiumViewerPushClient();
        string emptyRoot = Path.Combine(Path.GetTempPath(), "cesium-push-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyRoot);
        try
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() => client.PushAsync(
                new CesiumViewerPushRequest { ViewerUrl = "http://localhost:1", PackageRoot = emptyRoot },
                CancellationToken.None));
        }
        finally
        {
            Directory.Delete(emptyRoot, recursive: true);
        }
    }


    [Fact]
    public async Task PushAsync_SendsTheIndexesAndTheFieldListOfTheGisExport()
    {
        var layout = new CesiumPackageLayout(_packageRoot);
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "levels.json"), "LEVELSJSON");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "elements.json"), "ELEMENTSJSON");
        File.WriteAllText(Path.Combine(layout.TilesDirectory, "rooms.json"), "ROOMSJSON");
        File.WriteAllText(Path.Combine(layout.GisDirectory, "gis-fields.json"), "FIELDSJSON");
        new CesiumPackageLayoutBuilder().WriteManifest(layout, new CesiumPackageBuildInputs
        {
            BuildingId = "tower",
            BuildingName = "Tower",
            GeneratorVersion = "1.0.0",
            ModelId = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a",
        });
        using var server = new StubServer(200, "{\"ok\":true}");
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Contains("tiles/levels.json", server.RequestBody);
        Assert.Contains("tiles/elements.json", server.RequestBody);
        Assert.Contains("ELEMENTSJSON", server.RequestBody);
        Assert.Contains("tiles/rooms.json", server.RequestBody);
        Assert.Contains("ROOMSJSON", server.RequestBody);
        Assert.Contains("gis/gis-fields.json", server.RequestBody);
        Assert.Contains("FIELDSJSON", server.RequestBody);
        Assert.Contains("8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a", server.RequestBody);
        Assert.DoesNotContain("PRIVATE", server.RequestBody);
    }

    [Fact]
    public async Task PushAsync_OlderManifestWithoutTheField_StillPushesItsVerticalCirculationSibling()
    {
        var layout = new CesiumPackageLayout(_packageRoot);
        const string sidecarPayload = "{\"schema_version\":\"2.0\",\"handover_id\":\"h:0123456789abcdef\",\"elements\":[]}";
        File.WriteAllText(
            Path.Combine(layout.GisDirectory, "vertical_circulation.v2.json"),
            sidecarPayload);
        // Written as packages were before gis.verticalCirculationV2 existed, so its contentHash covered the sibling.
        CesiumPackageManifest legacy = new CesiumPackageLayoutBuilder().WriteManifest(layout, new CesiumPackageBuildInputs
        {
            BuildingId = "tower",
            BuildingName = "Tower",
            GeneratorVersion = "1.0.0",
        });
        File.WriteAllText(Path.Combine(layout.GisDirectory, "vertical_circulation.v2.json"), sidecarPayload);
        File.WriteAllText(layout.ManifestPath, CesiumPackageManifestSerializer.Serialize(legacy));
        using var server = new StubServer(200, "{\"ok\":true}");
        var client = new CesiumViewerPushClient();

        CesiumViewerPushResult result = await client.PushAsync(
            new CesiumViewerPushRequest
            {
                ViewerUrl = $"http://localhost:{server.Port}",
                PackageRoot = _packageRoot,
            },
            CancellationToken.None);

        Assert.Equal(CesiumViewerPushStatus.Success, result.Status);
        Assert.Contains("gis/vertical_circulation.v2.json", server.RequestBody);
        Assert.Contains("h:0123456789abcdef", server.RequestBody);
    }
}
