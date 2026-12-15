using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Catalog.RemoteZip;

public sealed class PlateauGridDownloaderTests : IDisposable
{
    private const string Url = "https://example.invalid/dataset/13113_citygml_op.zip";
    private const string Wrapper = "13113_shibuya-ku_city_2023_citygml_1_op/";
    private readonly string temp = Path.Combine(Path.GetTempPath(), "kanizu-grid-tests-" + Guid.NewGuid().ToString("N"));

    public PlateauGridDownloaderTests()
    {
        Directory.CreateDirectory(temp);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Inspection_lists_the_mesh_codes_found_in_supported_member_names()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());

        PlateauGridInspection inspection = await Downloader(server).InspectAsync(Archive(), CancellationToken.None);

        Assert.Equal(new[] { "533945", "53394511", "53394512" }, inspection.Meshes.Select(mesh => mesh.MeshId).ToArray());
        PlateauZipMeshCoverage child = inspection.Meshes.Single(mesh => mesh.MeshId == "53394511");
        Assert.Equal(new[] { "bldg", "veg" }, child.Themes);
        Assert.Equal(3, child.FileCount);
        PlateauZipMeshCoverage parent = inspection.Meshes.Single(mesh => mesh.MeshId == "533945");
        Assert.Equal(new[] { "dem", "tran" }, parent.Themes);
        Assert.Equal(2, parent.FileCount);
        Assert.StartsWith("pgz1-", inspection.ArchiveStamp);

        // The compressed bytes are the members' own, read from the directory.
        RemoteZipArchive archive = await new RemoteZipReader(new FakeRangeServer(PackageZip())).OpenAsync(new Uri(Url), CancellationToken.None);
        long expected = archive.Entries.Where(entry => entry.Name.Contains("/53394511_") && entry.Name.EndsWith(".gml", StringComparison.Ordinal)).Sum(entry => entry.CompressedSize);
        Assert.Equal(expected, child.CompressedBytes);
        Assert.Equal(2, server.Requests.Count); // the tail and the directory, nothing else
    }

    [Fact]
    public async Task Members_with_a_theme_or_mesh_that_disagrees_are_not_counted()
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember("udx/bldg/53394511_tran_6697_op.gml", TestZip.Text("<x/>")),    // folder and name themes differ
            new TestMember("udx/fld/53394511_fld_6697_op.gml", TestZip.Text("<x/>")),      // unsupported theme
            new TestMember("udx/dem/533945_dem_53394512_op.gml", TestZip.Text("<x/>")),    // scanner would read 53394512
            new TestMember("udx/bldg/53394511_bldg_6697_op.xml", TestZip.Text("<x/>")),    // not .gml
            new TestMember("metadata/53394511_bldg_6697_op.gml", TestZip.Text("<x/>")),    // outside udx
            new TestMember("udx/bldg/53394513_bldg_6697_op.gml", TestZip.Text("<x/>"))
        }));

        PlateauGridInspection inspection = await Downloader(server).InspectAsync(Archive(), CancellationToken.None);

        PlateauZipMeshCoverage only = Assert.Single(inspection.Meshes);
        Assert.Equal("53394513", only.MeshId);
        Assert.Equal(1, only.FileCount);
    }

    [Fact]
    public async Task A_grid_download_writes_only_the_chosen_meshes_into_a_new_marked_folder()
    {
        string destination = Path.Combine(temp, "dest");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "operator-notes.txt"), "keep");
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridArchive archive = Archive(destination);
        PlateauGridInspection inspection = await downloader.InspectAsync(archive, CancellationToken.None);

        CityGmlPackageDownloadResult result = await downloader.DownloadAsync(archive, new[] { "53394511" }, inspection.ArchiveStamp, null, CancellationToken.None);

        Assert.StartsWith(destination, result.FolderPath);
        Assert.Contains(" grids ", Path.GetFileName(result.FolderPath));
        Assert.Equal(3, result.FilesExtracted);
        string[] files = Directory.EnumerateFiles(result.FolderPath, "*", SearchOption.AllDirectories)
            .Select(path => path.Substring(result.FolderPath.Length + 1).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[]
        {
            PlateauPartialPackage.MarkerFileName,
            "codelists/Building_usage.xml",
            "udx/bldg/53394511_bldg_6697_appearance/53394511_bldg_6697_op.gml",
            "udx/bldg/53394511_bldg_6697_op.gml",
            "udx/veg/53394511_veg_6697_op.gml"
        }, files);
        Assert.Equal("<bldg 53394511/>", File.ReadAllText(Path.Combine(result.FolderPath, "udx", "bldg", "53394511_bldg_6697_op.gml")));
        Assert.False(Directory.Exists(Path.Combine(result.FolderPath, ".rgs-cache")));
        Assert.Equal(result.FolderPath, Path.GetDirectoryName(PlateauPartialPackage.FindMarker(Path.Combine(result.FolderPath, "udx", "bldg"))));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(destination, "operator-notes.txt")));
        Assert.Equal(new[] { "dest" }, Directory.GetFileSystemEntries(temp).Select(Path.GetFileName).ToArray());
        Assert.Equal(2, Directory.GetFileSystemEntries(destination).Length); // notes + the grid package, no staging left
        Assert.Contains(result.Warnings, warning => warning.Contains("partial package"));
        Assert.DoesNotContain(server.Requests, range => range == "0-" + (server.File.Length - 1));
    }

    [Fact]
    public async Task A_repeated_grid_download_publishes_another_folder_and_leaves_the_first_untouched()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);

        CityGmlPackageDownloadResult first = await downloader.DownloadAsync(Archive(), new[] { "53394511", "53394512" }, inspection.ArchiveStamp, null, CancellationToken.None);
        string[] firstFiles = Directory.GetFiles(first.FolderPath, "*", SearchOption.AllDirectories).OrderBy(f => f).ToArray();
        CityGmlPackageDownloadResult narrower = await downloader.DownloadAsync(Archive(), new[] { "53394512" }, inspection.ArchiveStamp, null, CancellationToken.None);

        Assert.NotEqual(first.FolderPath, narrower.FolderPath);
        Assert.Equal(firstFiles, Directory.GetFiles(first.FolderPath, "*", SearchOption.AllDirectories).OrderBy(f => f).ToArray());
        Assert.False(File.Exists(Path.Combine(narrower.FolderPath, "udx", "bldg", "53394511_bldg_6697_op.gml")));
        Assert.True(File.Exists(Path.Combine(narrower.FolderPath, "udx", "bldg", "53394512_bldg_6697_op.gml")));
    }

    [Theory]
    [InlineData("area")]
    [InlineData("year")]
    [InlineData("destination")]
    [InlineData("url")]
    [InlineData("archive")]
    public async Task A_selection_from_another_check_is_refused_before_anything_is_written(string change)
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);

        PlateauGridArchive changed = change switch
        {
            "area" => new PlateauGridArchive(Url, "13113", "2023", "Shinjuku-ku", null),
            "year" => new PlateauGridArchive(Url, "13113", "2024", "Shibuya-ku", null),
            "destination" => new PlateauGridArchive(Url, "13113", "2023", "Shibuya-ku", Path.Combine(temp, "elsewhere")),
            "url" => new PlateauGridArchive(Url + "?v=2", "13113", "2023", "Shibuya-ku", null),
            _ => Archive()
        };
        if (change == "archive")
        {
            server.File = PackageZip(extraMember: true);
            server.ETag = "\"v2\"";
        }

        int before = server.Requests.Count;
        await Assert.ThrowsAsync<PlateauGridSelectionException>(() =>
            downloader.DownloadAsync(changed, new[] { "53394511" }, inspection.ArchiveStamp, null, CancellationToken.None));

        Assert.Equal(2, server.Requests.Count - before); // the new tail and directory only
        Assert.False(Directory.Exists(GridRoot) && Directory.EnumerateFileSystemEntries(GridRoot).Any());
        Assert.False(Directory.Exists(Path.Combine(temp, "elsewhere")));
    }

    [Theory]
    [InlineData("5339451")]
    [InlineData("53394511a")]
    [InlineData("")]
    public async Task Malformed_mesh_codes_are_refused_before_any_request(string mesh)
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());

        await Assert.ThrowsAsync<PlateauGridSelectionException>(() =>
            Downloader(server).DownloadAsync(Archive(), new[] { mesh }, "pgz1-00", null, CancellationToken.None));

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Empty_or_oversized_selections_and_missing_stamps_are_refused_before_any_request()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server, new PlateauGridLimits { MaxSelectedMeshes = 1 });

        await Assert.ThrowsAsync<PlateauGridSelectionException>(() => downloader.DownloadAsync(Archive(), Array.Empty<string>(), "pgz1-00", null, CancellationToken.None));
        await Assert.ThrowsAsync<PlateauGridSelectionException>(() => downloader.DownloadAsync(Archive(), new[] { "53394511", "53394512" }, "pgz1-00", null, CancellationToken.None));
        await Assert.ThrowsAsync<PlateauGridSelectionException>(() => downloader.DownloadAsync(Archive(), new[] { "53394511" }, " ", null, CancellationToken.None));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_mesh_the_zip_does_not_hold_is_refused_before_anything_is_written()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);

        PlateauGridSelectionException error = await Assert.ThrowsAsync<PlateauGridSelectionException>(() =>
            downloader.DownloadAsync(Archive(), new[] { "53394511", "53394599" }, inspection.ArchiveStamp, null, CancellationToken.None));

        Assert.Contains("53394599", error.Message);
        Assert.False(Directory.Exists(GridRoot));
    }

    [Fact]
    public async Task A_selection_over_the_byte_limit_is_refused_before_anything_is_written()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server, new PlateauGridLimits { MaxSelectedCompressedBytes = 10 });
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);

        await Assert.ThrowsAsync<PlateauGridSelectionException>(() =>
            downloader.DownloadAsync(Archive(), new[] { "53394511" }, inspection.ArchiveStamp, null, CancellationToken.None));
        Assert.False(Directory.Exists(GridRoot));
    }

    [Theory]
    [InlineData("udx/bldg/53394511_bldg_6697_op.gml", "udx/bldg/53394511_BLDG_6697_op.gml")]
    [InlineData("udx/bldg/53394511_bldg_6697_op.gml", "udx/bldg/../bldg/53394511_bldg_6697_op.gml")]
    public async Task Ambiguous_or_unsafe_member_paths_fail_the_inspection(string first, string second)
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember(first, TestZip.Text("<a/>")),
            new TestMember(second, TestZip.Text("<b/>"))
        }));

        RemoteZipException error = await Assert.ThrowsAsync<RemoteZipException>(() => Downloader(server).InspectAsync(Archive(), CancellationToken.None));
        Assert.Equal(RemoteZipFailure.Corrupt, error.Failure);
    }

    [Fact]
    public async Task A_truncated_member_publishes_nothing_and_removes_its_staging()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);
        server.BeforeRequest = (s, index) => s.TruncateBody = index >= 6 ? 2 : 0;

        await Assert.ThrowsAsync<RemoteZipException>(() =>
            downloader.DownloadAsync(Archive(), new[] { "53394511" }, inspection.ArchiveStamp, null, CancellationToken.None));

        Assert.Empty(Directory.EnumerateFileSystemEntries(GridRoot));
    }

    [Fact]
    public async Task A_crash_during_extraction_cannot_leave_unmarked_geometry()
    {
        var server = new FakeRangeServer(PackageZip());
        var downloader = Downloader(server);
        var inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);
        bool sawGeometry = false;
        server.BeforeRequest = (_, _) =>
        {
            if (!Directory.Exists(GridRoot)) return;
            foreach (string file in Directory.EnumerateFiles(GridRoot, "*.gml", SearchOption.AllDirectories))
            {
                sawGeometry = true;
                Assert.NotNull(PlateauPartialPackage.FindMarker(Path.GetDirectoryName(file)));
            }
        };

        await downloader.DownloadAsync(Archive(), new[] { "53394511" }, inspection.ArchiveStamp, null, CancellationToken.None);
        Assert.True(sawGeometry);
    }

    [Fact]
    public async Task Cancelling_the_job_publishes_nothing_and_removes_its_staging()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);
        using CancellationTokenSource cancel = new CancellationTokenSource();
        server.CancelAt = (server.Requests.Count + 3, cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadAsync(Archive(), new[] { "53394511" }, inspection.ArchiveStamp, null, cancel.Token));

        Assert.Empty(Directory.EnumerateFileSystemEntries(GridRoot));
    }

    [Fact]
    public async Task A_destination_inside_an_existing_package_is_refused()
    {
        string unpacked = Path.Combine(temp, "13113-2023 (Shibuya-ku)");
        Directory.CreateDirectory(Path.Combine(unpacked, "udx", "bldg"));
        string marked = Path.Combine(temp, "13113-2022");
        Directory.CreateDirectory(Path.Combine(marked, ".rgs-cache"));
        Directory.CreateDirectory(Path.Combine(marked, "other"));
        string grid = Path.Combine(temp, "13113-2023 grids");
        Directory.CreateDirectory(Path.Combine(grid, "sub"));
        File.WriteAllText(Path.Combine(grid, PlateauPartialPackage.MarkerFileName), "{}");
        FakeRangeServer server = new FakeRangeServer(PackageZip());

        foreach (string destination in new[] { unpacked, Path.Combine(unpacked, "udx", "bldg"), marked, Path.Combine(marked, "other"), Path.Combine(grid, "sub") })
        {
            await Assert.ThrowsAsync<PlateauGridSelectionException>(() => Downloader(server).InspectAsync(Archive(destination), CancellationToken.None));
        }

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_grid_download_does_not_mark_any_whole_resource_as_downloaded()
    {
        FakeRangeServer server = new FakeRangeServer(PackageZip());
        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(temp), CancellationToken.None);
        await downloader.DownloadAsync(Archive(temp), new[] { "53394511" }, inspection.ArchiveStamp, null, CancellationToken.None);

        CityGmlPackageDownloader full = new CityGmlPackageDownloader(new ThrowingHttpClient(), temp);
        Assert.Empty(full.GetAlreadyDownloaded("13113", "2023", "Shibuya-ku", new[] { Url }));
    }

    private string GridRoot => Path.Combine(temp, "cache", "plateau-grids");

    private PlateauGridDownloader Downloader(FakeRangeServer server, PlateauGridLimits? limits = null)
        => new PlateauGridDownloader(server, GridRoot, limits);

    private static PlateauGridArchive Archive(string? destination = null)
        => new PlateauGridArchive(Url, "13113", "2023", "Shibuya-ku", destination);

    private static byte[] PackageZip(bool extraMember = false)
    {
        List<TestMember> members = new List<TestMember>
        {
            new TestMember(Wrapper + "udx/bldg/53394511_bldg_6697_op.gml", TestZip.Text("<bldg 53394511/>")),
            new TestMember(Wrapper + "udx/bldg/53394511_bldg_6697_appearance/53394511_bldg_6697_op.gml", TestZip.Text("<nested/>")),
            new TestMember(Wrapper + "udx/bldg/53394511_bldg_6697_appearance/hnap0001.jpg", TestZip.Noise(64, 3), deflate: false),
            new TestMember(Wrapper + "udx/veg/53394511_veg_6697_op.gml", TestZip.Text("<veg 53394511/>")),
            new TestMember(Wrapper + "udx/bldg/53394512_bldg_6697_op.gml", TestZip.Text("<bldg 53394512/>")),
            new TestMember(Wrapper + "udx/dem/533945_dem_6697_op.gml", TestZip.Text("<dem 533945/>")),
            new TestMember(Wrapper + "udx/tran/533945_tran_6697_op.gml", TestZip.Text("<tran 533945/>")),
            new TestMember(Wrapper + "codelists/Building_usage.xml", TestZip.Text("<codelist/>")),
            new TestMember(Wrapper + "metadata/13113_meta.xml", TestZip.Text("<meta/>")),
            new TestMember(Wrapper + "udx/", Array.Empty<byte>(), deflate: false)
        };
        if (extraMember) members.Add(new TestMember(Wrapper + "udx/bldg/53394513_bldg_6697_op.gml", TestZip.Text("<new/>")));
        return TestZip.Build(members);
    }

    private sealed class ThrowingHttpClient : IPlateauHttpClient
    {
        public Task<string> GetStringAsync(Uri url, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<byte[]> GetBytesAsync(Uri url, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task DownloadAsync(Uri url, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task DownloadResumableAsync(Uri url, string destinationPath, IProgress<double>? progress, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
