using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// Grid (partial) packages, end to end over a synthetic ZIP served through byte ranges: what the folder scan, the
/// context import and the ground import make of them, and how the Ckan handlers validate grid requests.
/// </summary>
public sealed class PlateauGridPackageTests : IDisposable
{
    private const string Url = "https://example.invalid/13113_citygml_op.zip";
    private readonly string root = PlateauP0CoverageAndGeometryTests.CreateTempDirectory("GridPackage");

    public void Dispose() => PlateauP0CoverageAndGeometryTests.DeleteTempDirectory(root);

    [Fact]
    public void A_deep_grid_member_still_belongs_to_the_partial_package()
    {
        string marker = Path.Combine(root, PlateauPartialPackage.MarkerFileName);
        File.WriteAllText(marker, "{}");
        string theme = Path.Combine(root, "udx", "bldg");
        string folder = Path.Combine(theme, string.Concat(Enumerable.Repeat("a/", 62)));
        Assert.Equal(marker, PlateauPartialPackage.FindMarker(folder));
    }

    [Fact]
    public async Task A_grid_package_scans_as_partial_from_its_root_udx_or_theme_folder_and_through_the_cache()
    {
        string package = await DownloadGrids("53394536");

        foreach (string folder in new[] { package, Path.Combine(package, "udx"), Path.Combine(package, "udx", "bldg") })
        {
            PlateauFolderScanResult first = Scan(folder);
            PlateauFolderScanResult cached = Scan(folder);

            Assert.True(cached.IsFromCache);
            foreach (PlateauFolderScanResult result in new[] { first, cached, first.ForFeatureTypes(new[] { PlateauFeatureType.Building }) })
            {
                Assert.True(result.IsPartialPackage, folder);
                Assert.Contains(result.CityModels, model => model.FileTileId == "53394536");
                Assert.DoesNotContain(result.CityModels, model => model.FileTileId == "53394537");
                Assert.Contains(result.WarningMessages, warning => warning.Contains("grid download"));
            }
        }
    }

    [Fact]
    public async Task An_import_from_a_grid_package_adds_its_grids_but_never_retires_anything_it_lacks()
    {
        string initial = await DownloadGrids("53394536", "53394537");
        string narrower = await DownloadGrids("53394537");

        ContextImportPlan first = BuildPlan(initial);
        Assert.NotEmpty(first.Shapes);
        Assert.True(first.IncompleteScan);

        ContextImportPlan repeat = BuildPlan(narrower);
        Assert.True(repeat.IncompleteScan);

        // The marker decides, not the warnings: a copy of the scan without them is still incomplete.
        PlateauFolderScanResult scan = Scan(narrower);
        PlateauFolderScanResult quiet = new PlateauFolderScanResult
        {
            FolderPath = scan.FolderPath,
            SearchRootPath = scan.SearchRootPath,
            IsRecursivePackageScan = scan.IsRecursivePackageScan,
            SupportedFilePaths = scan.SupportedFilePaths,
            CityModels = scan.CityModels,
            IsPartialPackage = scan.IsPartialPackage
        };
        Assert.True(new ContextGeometryBuilder().BuildPlan(quiet, PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), null, null).IncompleteScan);
        Assert.True(Directory.Exists(Path.Combine(initial, "udx", "bldg")));

        // What PlateauContextImporter does with the plan: an old element of a grid the repeat lacks and an old copy
        // of a rebuilt feature are both kept, because a partial source can't prove anything was removed.
        PlateauReplacementLedger ledger = new PlateauReplacementLedger(!repeat.IncompleteScan);
        foreach (ContextShapePlan shape in repeat.Shapes)
        {
            ledger.Plan(shape.TileId, shape.SourceFeatureId);
            ledger.Built(shape.TileId, shape.SourceFeatureId);
        }

        ContextShapePlan rebuilt = repeat.Shapes.First();
        PlateauReplacementDecision decision = PlateauReplacementPolicy.Decide(new[]
        {
            new PlateauReplacementCandidate(1, rebuilt.TileId, rebuilt.SourceFeatureId, PlateauReplacementMatch.SameFeature),
            new PlateauReplacementCandidate(2, rebuilt.TileId, "removed-upstream", PlateauReplacementMatch.SamePartition),
            new PlateauReplacementCandidate(3, "53394536", "bldg-36", PlateauReplacementMatch.None)
        }, ledger);
        Assert.Empty(decision.SupersededElementIds);
    }

    [Fact]
    public async Task A_complete_package_beside_grid_packages_is_unaffected()
    {
        await DownloadGrids("53394536");
        string full = Path.Combine(root, "13113-2023 (Shibuya-ku)");
        WriteSource(full);

        PlateauFolderScanResult result = Scan(full);

        Assert.False(result.IsPartialPackage);
        Assert.Empty(result.WarningMessages);
        Assert.False(BuildPlan(full).IncompleteScan);
    }

    [Fact]
    public void A_cached_scan_cannot_hide_a_new_partial_marker()
    {
        WriteSource(root);
        Assert.False(Scan(root).IsPartialPackage);
        Assert.True(Scan(root).IsFromCache);
        File.WriteAllText(Path.Combine(root, PlateauPartialPackage.MarkerFileName), "{}");

        Assert.True(Scan(root).IsPartialPackage);
        Assert.True(BuildPlan(root).IncompleteScan);
        Assert.True(Scan(root).IsFromCache);
    }

    [Fact]
    public void Scanning_a_parent_with_a_partial_package_under_udx_cannot_authorize_replacement()
    {
        string part = Path.Combine(root, "udx", "subset");
        WriteSource(part);
        File.WriteAllText(Path.Combine(part, PlateauPartialPackage.MarkerFileName), "{}");

        var scan = Scan(root);
        Assert.NotEmpty(scan.CityModels);
        Assert.True(scan.IsPartialPackage);
        Assert.True(BuildPlan(root).IncompleteScan);
    }

    [Fact]
    public async Task The_ground_is_never_created_or_replaced_from_a_grid_package()
    {
        string package = await DownloadGrids("533945");
        string[] tiles = { "53394536" };

        PlateauFolderScanResult result = PlateauGroundImportHandler.ScanLocalGroundFolder(package, tiles);
        DemSampler? sampler = new ContextGeometryBuilder()
            .BuildReliefSampler(result, PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), tiles, new List<string>());

        Assert.NotNull(sampler);
        Assert.False(sampler!.IsEmpty);
        Assert.Contains(sampler.Gaps, gap => gap.Contains("grid download"));
        PlateauGroundRefusedException refused = Assert.Throws<PlateauGroundRefusedException>(() =>
            PlateauGroundPlan.Create(new[] { new ContextShapePoint3D(0, 0, 0), new ContextShapePoint3D(1, 0, 0), new ContextShapePoint3D(0, 1, 0) }, sampler.Gaps));
        Assert.Contains("grid download", refused.Message);
    }

    [Theory]
    [InlineData("{\"meshIds\":[\"53394536\"]}")]
    [InlineData("{\"archiveStamp\":\"pgz1-00\"}")]
    [InlineData("{\"meshIds\":\"53394536\",\"archiveStamp\":\"pgz1-00\"}")]
    [InlineData("{\"meshIds\":[\"5339453\"],\"archiveStamp\":\"pgz1-00\"}")]
    [InlineData("{\"meshIds\":[],\"archiveStamp\":\"pgz1-00\"}")]
    [InlineData("{\"meshIds\":[\"53394536\"],\"archiveStamp\":\"pgz1-00\",\"second\":true}")]
    [InlineData("{\"archiveStamp\":\" \"}")]
    [InlineData("{\"meshIds\":[53394536],\"archiveStamp\":\"pgz1-00\"}")]
    [InlineData("{\"meshIds\":[\"53394536\"],\"archiveStamp\":123}")]
    public async Task Grid_download_requests_are_refused_before_a_job_starts(string json)
    {
        JObject payload = JObject.Parse(json);
        bool second = payload.Remove("second");
        payload["code"] = "13113";
        payload["year"] = "2023";
        payload["resourceUrls"] = second ? new JArray(Url, Url + "2") : new JArray(Url);
        List<string> events = new List<string>();
        int transports = 0;
        PlateauCkanDownloadHandler handler = new PlateauCkanDownloadHandler(
            new JobManager((name, _) => events.Add(name)),
            () => { transports++; return new PlateauGridDownloader(new ServedZip(Array.Empty<byte>()), Path.Combine(root, "cache")); });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => handler.HandleAsync(payload));

        Assert.Empty(events);
        Assert.False(Directory.Exists(Path.Combine(root, "cache")));
    }

    [Fact]
    public async Task The_check_lists_meshes_only_when_asked_and_only_for_one_zip()
    {
        ServedZip server = new ServedZip(BuildZip());
        PlateauCkanDownloadCheckHandler handler = new PlateauCkanDownloadCheckHandler(() => new PlateauGridDownloader(server, Path.Combine(root, "cache")));
        JObject Request(bool? inspect, params string[] urls)
        {
            JObject request = new JObject { ["code"] = "13113", ["year"] = "2023", ["destinationFolder"] = root, ["resourceUrls"] = new JArray(urls) };
            if (inspect.HasValue) request["inspectMeshes"] = inspect.Value;
            return request;
        }

        PlateauCkanDownloadCheckResponse plain = Assert.IsType<PlateauCkanDownloadCheckResponse>(await handler.HandleAsync(Request(null, Url)));
        Assert.Null(plain.Meshes);
        Assert.Null(plain.ArchiveStamp);
        Assert.Empty(server.Requests);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Request(true, Url, Url + "2")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Request(true, "http://example.invalid/a.zip")));
        Assert.Empty(server.Requests);

        PlateauCkanDownloadCheckResponse inspected = Assert.IsType<PlateauCkanDownloadCheckResponse>(await handler.HandleAsync(Request(true, Url)));
        Assert.Equal(new[] { "533945", "53394536", "53394537" }, inspected.Meshes!.Select(mesh => mesh.MeshId).ToArray());
        Assert.Equal(new[] { "bldg" }, inspected.Meshes!.Single(mesh => mesh.MeshId == "53394536").Themes);
        Assert.StartsWith("pgz1-", inspected.ArchiveStamp);
        Assert.Empty(inspected.ExistingUrls);
    }

    private async Task<string> DownloadGrids(params string[] meshes)
    {
        ServedZip server = new ServedZip(BuildZip());
        PlateauGridDownloader downloader = new PlateauGridDownloader(server, Path.Combine(root, "cache", "plateau-grids"));
        PlateauGridArchive archive = new PlateauGridArchive(Url, "13113", "2023", "Shibuya-ku", null);
        PlateauGridInspection inspection = await downloader.InspectAsync(archive, CancellationToken.None);
        CityGmlPackageDownloadResult result = await downloader.DownloadAsync(archive, meshes, inspection.ArchiveStamp, null, CancellationToken.None);
        return result.FolderPath;
    }

    private static PlateauFolderScanResult Scan(string folder) => new PlateauFolderScanService(new CityGmlParser()).ScanFolder(folder);

    private static ContextImportPlan BuildPlan(string folder)
        => new ContextGeometryBuilder().BuildPlan(Scan(folder), PlateauP0CoverageAndGeometryTests.BuildIdentityReferenceContext(), new[] { PlateauFeatureType.Building }, null);

    private static void WriteSource(string folder)
    {
        PlateauP0CoverageAndGeometryTests.WriteSimpleFeatureGml(Path.Combine(folder, "udx", "bldg", "53394536_bldg_6697_op.gml"), "bldg", "bldg-36", 0, 0, 10, 10, 0, 12);
        PlateauP0CoverageAndGeometryTests.WriteSimpleFeatureGml(Path.Combine(folder, "udx", "bldg", "53394537_bldg_6697_op.gml"), "bldg", "bldg-37", 20, 0, 30, 10, 0, 9);
        PlateauP0CoverageAndGeometryTests.WriteDemGmlInTile(Path.Combine(folder, "udx", "dem", "533945_dem_6697_op.gml"), "53394536", elevationMeters: 15d);
    }

    private byte[] BuildZip()
    {
        string source = Path.Combine(root, "source-" + Guid.NewGuid().ToString("N"));
        WriteSource(source);
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(file => ("13113_shibuya-ku_city_2023_citygml_1_op/" + file.Substring(source.Length + 1).Replace('\\', '/'), File.ReadAllBytes(file)))
            .ToArray();
        Directory.Delete(source, recursive: true);
        return StoredZip(files);
    }

    /// <summary>A plain ZIP with stored members, so the test needs no compression library on .NET Framework.</summary>
    private static byte[] StoredZip(IReadOnlyList<(string Name, byte[] Data)> members)
    {
        using MemoryStream zip = new MemoryStream();
        using MemoryStream directory = new MemoryStream();
        void W16(Stream s, int v) { s.WriteByte((byte)v); s.WriteByte((byte)(v >> 8)); }
        void W32(Stream s, uint v) { W16(s, (int)(v & 0xFFFF)); W16(s, (int)(v >> 16)); }
        foreach ((string name, byte[] data) in members)
        {
            byte[] rawName = Encoding.UTF8.GetBytes(name);
            uint crc = 0xFFFFFFFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }

            crc ^= 0xFFFFFFFF;
            uint offset = (uint)zip.Position;
            W32(zip, 0x04034b50); W16(zip, 20); W16(zip, 0x0800); W16(zip, 0); W16(zip, 0); W16(zip, 0);
            W32(zip, crc); W32(zip, (uint)data.Length); W32(zip, (uint)data.Length); W16(zip, rawName.Length); W16(zip, 0);
            zip.Write(rawName, 0, rawName.Length);
            zip.Write(data, 0, data.Length);
            W32(directory, 0x02014b50); W16(directory, 20); W16(directory, 20); W16(directory, 0x0800); W16(directory, 0); W16(directory, 0); W16(directory, 0);
            W32(directory, crc); W32(directory, (uint)data.Length); W32(directory, (uint)data.Length); W16(directory, rawName.Length);
            W16(directory, 0); W16(directory, 0); W16(directory, 0); W16(directory, 0); W32(directory, 0); W32(directory, offset);
            directory.Write(rawName, 0, rawName.Length);
        }

        uint directoryOffset = (uint)zip.Position;
        directory.Position = 0;
        directory.CopyTo(zip);
        W32(zip, 0x06054b50); W16(zip, 0); W16(zip, 0); W16(zip, members.Count); W16(zip, members.Count);
        W32(zip, (uint)directory.Length); W32(zip, directoryOffset); W16(zip, 0);
        return zip.ToArray();
    }

    /// <summary>A byte-range server for one in-memory file with a strong ETag.</summary>
    private sealed class ServedZip : IHttpRangeTransport
    {
        private readonly byte[] file;

        public ServedZip(byte[] file)
        {
            this.file = file;
        }

        public List<string> Requests { get; } = new List<string>();

        public Task<HttpRangeResponse> GetRangeAsync(Uri url, string range, string? ifMatch, CancellationToken cancellationToken)
        {
            Requests.Add(range);
            long start, end;
            if (range.StartsWith("-", StringComparison.Ordinal))
            {
                start = Math.Max(0, file.Length - long.Parse(range.Substring(1), CultureInfo.InvariantCulture));
                end = file.Length - 1;
            }
            else
            {
                string[] parts = range.Split('-');
                start = long.Parse(parts[0], CultureInfo.InvariantCulture);
                end = long.Parse(parts[1], CultureInfo.InvariantCulture);
            }

            byte[] body = file.Skip((int)start).Take((int)(end - start + 1)).ToArray();
            return Task.FromResult(new HttpRangeResponse(206, $"bytes {start}-{end}/{file.Length}", body.Length, "\"zip-1\"", null, new MemoryStream(body)));
        }
    }
}
