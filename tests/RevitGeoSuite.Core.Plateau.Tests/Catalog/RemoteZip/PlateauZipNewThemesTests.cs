using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Catalog;
using RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Catalog.RemoteZip;

/// <summary>
/// Selected-grid ZIP support for the four additional local themes (rwy, wtr, squr, frn):
/// included when complete for a grid, excluded when an unclassified GML/XML member prevents
/// retaining the whole theme for that grid.
/// </summary>
public sealed class PlateauZipNewThemesTests : IDisposable
{
    private const string Url = "https://example.invalid/dataset/13113_citygml_op.zip";
    private const string Wrapper = "13113_shibuya-ku_city_2023_citygml_1_op/";
    private readonly string temp = Path.Combine(Path.GetTempPath(), "kanizu-zip-themes-" + Guid.NewGuid().ToString("N"));

    public PlateauZipNewThemesTests()
    {
        Directory.CreateDirectory(temp);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("udx/53394511_wtr_b.gml")]
    [InlineData("udx/district/wtr/53394511_wtr_b.gml")]
    [InlineData("udx/district/other-53394511-WTR-b.XML")]
    public async Task A_water_file_seen_by_the_scanner_but_missing_from_the_download_withholds_only_its_grid_theme(string other)
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember(Wrapper + "udx/wtr/53394511_wtr_a.gml", TestZip.Text("<lake/>")),
            new TestMember(Wrapper + other, TestZip.Text("<pond/>")),
            new TestMember(Wrapper + "udx/bldg/53394511_bldg_a.gml", TestZip.Text("<building/>")),
            new TestMember(Wrapper + "udx/wtr/53394512_wtr_a.gml", TestZip.Text("<river/>")),
        }));

        PlateauGridInspection inspection = await Downloader(server).InspectAsync(Archive(), CancellationToken.None);

        Assert.Equal(new[] { "bldg" }, inspection.Meshes.Single(m => m.MeshId == "53394511").Themes);
        Assert.Equal(new[] { "wtr" }, inspection.Meshes.Single(m => m.MeshId == "53394512").Themes);
    }

    [Fact]
    public async Task Complete_rwy_wtr_squr_and_frn_members_are_listed_and_downloaded_for_selected_grids()
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            new TestMember(Wrapper + "udx/rwy/53394511_rwy_6697_op.gml", TestZip.Text("<rwy-11/>")),
            new TestMember(Wrapper + "udx/squr/53394511_squr_6697_op.gml", TestZip.Text("<squr-11/>")),
            new TestMember(Wrapper + "udx/frn/53394511_frn_6697_op.gml", TestZip.Text("<frn-11/>")),
            new TestMember(Wrapper + "udx/frn/53394511_frn_6697_appearance/tex.jpg", TestZip.Noise(32, 1), deflate: false),
            new TestMember(Wrapper + "udx/wtr/533945_wtr_6697_op.gml", TestZip.Text("<wtr-parent/>")),
            new TestMember(Wrapper + "codelists/Railway_class.xml", TestZip.Text("<codelist/>")),
        }));

        PlateauGridDownloader downloader = Downloader(server);
        PlateauGridInspection inspection = await downloader.InspectAsync(Archive(), CancellationToken.None);

        Assert.Equal(new[] { "533945", "53394511" }, inspection.Meshes.Select(m => m.MeshId).ToArray());
        PlateauZipMeshCoverage child = inspection.Meshes.Single(m => m.MeshId == "53394511");
        Assert.Equal(new[] { "frn", "rwy", "squr" }, child.Themes);
        Assert.Equal(3, child.FileCount);

        PlateauZipMeshCoverage parent = inspection.Meshes.Single(m => m.MeshId == "533945");
        Assert.Equal(new[] { "wtr" }, parent.Themes);
        Assert.Equal(1, parent.FileCount);

        CityGmlPackageDownloadResult result = await downloader.DownloadAsync(
            Archive(), new[] { "53394511", "533945" }, inspection.ArchiveStamp, null, CancellationToken.None);

        Assert.Equal(4, result.FilesExtracted);
        string[] files = Directory.EnumerateFiles(result.FolderPath, "*", SearchOption.AllDirectories)
            .Select(p => p.Substring(result.FolderPath.Length + 1).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[]
        {
            PlateauPartialPackage.MarkerFileName,
            "codelists/Railway_class.xml",
            "udx/frn/53394511_frn_6697_op.gml",
            "udx/rwy/53394511_rwy_6697_op.gml",
            "udx/squr/53394511_squr_6697_op.gml",
            "udx/wtr/533945_wtr_6697_op.gml",
        }, files);
    }

    [Fact]
    public async Task Incomplete_new_theme_for_a_grid_is_omitted_without_affecting_complete_themes_or_other_grids()
    {
        FakeRangeServer server = new FakeRangeServer(TestZip.Build(new[]
        {
            // Grid 53394511 has rwy .gml AND an unclassified rwy .xml -> rwy cannot be retained whole for 53394511.
            new TestMember(Wrapper + "udx/rwy/53394511_rwy_6697_op.gml", TestZip.Text("<rwy-11/>")),
            new TestMember(Wrapper + "udx/rwy/53394511_rwy_6697_op.xml", TestZip.Text("<rwy-11-xml/>")),
            // Grid 53394511 still has complete bldg.
            new TestMember(Wrapper + "udx/bldg/53394511_bldg_6697_op.gml", TestZip.Text("<bldg-11/>")),
            // Grid 53394512 has complete rwy.
            new TestMember(Wrapper + "udx/rwy/53394512_rwy_6697_op.gml", TestZip.Text("<rwy-12/>")),
            // wtr has a municipality-wide unkeyed .gml -> wtr cannot be retained whole for ANY grid.
            new TestMember(Wrapper + "udx/wtr/53394512_wtr_6697_op.gml", TestZip.Text("<wtr-12/>")),
            new TestMember(Wrapper + "udx/wtr/all_rivers.gml", TestZip.Text("<wtr-all/>")),
            // squr has a 6-digit unclassified .gml -> squr cannot be retained whole for 533945 or its child 53394512.
            new TestMember(Wrapper + "udx/squr/533945_extra.gml", TestZip.Text("<squr-parent-extra/>")),
            new TestMember(Wrapper + "udx/squr/53394512_squr_6697_op.gml", TestZip.Text("<squr-12/>")),
            // frn has a clean 53394512 member.
            new TestMember(Wrapper + "udx/frn/53394512_frn_6697_op.gml", TestZip.Text("<frn-12/>")),
        }));

        PlateauGridInspection inspection = await Downloader(server).InspectAsync(Archive(), CancellationToken.None);

        PlateauZipMeshCoverage m11 = inspection.Meshes.Single(m => m.MeshId == "53394511");
        Assert.Equal(new[] { "bldg" }, m11.Themes);
        Assert.Equal(1, m11.FileCount);

        PlateauZipMeshCoverage m12 = inspection.Meshes.Single(m => m.MeshId == "53394512");
        Assert.Equal(new[] { "frn", "rwy" }, m12.Themes);
        Assert.Equal(2, m12.FileCount);
    }

    private PlateauGridDownloader Downloader(FakeRangeServer server) =>
        new PlateauGridDownloader(server, Path.Combine(temp, "cache", "plateau-grids"));

    private static PlateauGridArchive Archive() =>
        new PlateauGridArchive(Url, "13113", "2023", "Shibuya-ku", null);
}
