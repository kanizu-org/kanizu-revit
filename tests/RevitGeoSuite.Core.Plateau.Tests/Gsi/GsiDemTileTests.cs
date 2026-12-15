using System;
using System.Linq;
using RevitGeoSuite.Core.Plateau.Gsi;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Gsi;

/// <summary>The GSI text format, URLs, cache paths and sampling, checked against the cases in Kanizu's gsi_dem.rs.</summary>
public sealed class GsiDemTileTests
{
    [Fact]
    public void Tile_urls_match_the_gsi_xyz_endpoints()
    {
        Assert.Equal("https://cyberjapandata.gsi.go.jp/xyz/dem5a/15/29100/12900.txt", GsiDemLayers.TileUrl(GsiDemLayer.Dem5a, 29100, 12900).AbsoluteUri);
        Assert.Equal("https://cyberjapandata.gsi.go.jp/xyz/dem5b/15/29100/12900.txt", GsiDemLayers.TileUrl(GsiDemLayer.Dem5b, 29100, 12900).AbsoluteUri);
        Assert.Equal("https://cyberjapandata.gsi.go.jp/xyz/dem/14/14550/6450.txt", GsiDemLayers.TileUrl(GsiDemLayer.Dem10b, 14550, 6450).AbsoluteUri);
    }

    [Fact]
    public void Cache_paths_match_the_kanizu_tile_store()
    {
        var cache = new GsiDemTileCache(System.IO.Path.Combine("root", "cache"));
        string Relative(GsiDemLayer layer, int x, int y) =>
            cache.PathFor(layer, x, y).Substring(cache.Root.Length + 1).Replace('\\', '/');

        Assert.Equal("gsi-dem5a/15/29100/12900.txt", Relative(GsiDemLayer.Dem5a, 29100, 12900));
        Assert.Equal("gsi-dem5b/15/29100/12900.txt", Relative(GsiDemLayer.Dem5b, 29100, 12900));
        Assert.Equal("gsi-dem10b/14/14550/6450.txt", Relative(GsiDemLayer.Dem10b, 14550, 6450));
    }

    [Fact]
    public void Missing_cells_stay_missing_and_samples_interpolate_bilinearly()
    {
        string text = GsiDemFixtures.TileText((column, row) => column == 0 && row == 0 ? null : 10f + (column * 0.5f) + (row * 0.25f));
        GsiDemTile tile = GsiDemTile.Parse(GsiDemLayer.Dem5a, GsiDemFixtures.X15, GsiDemFixtures.Y15, text);

        Assert.True(tile.HasNodata);
        Assert.Null(tile.Value(0, 0));
        Assert.Equal(20d, tile.Value(10, 20)!.Value, 3);

        var grid = new GsiDemGrid();
        grid.Add(tile);
        (double west, double south, double east, double north) = GsiTileMath.TileBounds(15, GsiDemFixtures.X15, GsiDemFixtures.Y15);
        Assert.True(grid.TrySample((west + east) / 2, (south + north) / 2, out double middle, out GsiDemLayer layer));
        Assert.Equal(GsiDemLayer.Dem5a, layer);
        Assert.True(Math.Abs(middle - 105.625) < 0.5, $"got {middle}");

        // Squarely inside the missing cell: no value, not zero.
        double nwLon = west + ((east - west) * (0.25 / 256));
        double nwLat = north - ((north - south) * (0.25 / 256));
        Assert.False(grid.TrySample(nwLon, nwLat, out _, out _));
    }

    [Fact]
    public void A_point_on_a_missing_cell_falls_back_to_a_coarser_layer_instead_of_smearing_neighbours()
    {
        var grid = new GsiDemGrid();
        grid.Add(GsiDemTile.Parse(GsiDemLayer.Dem5a, GsiDemFixtures.X15, GsiDemFixtures.Y15,
            GsiDemFixtures.TileText((column, row) => column == 10 && row == 10 ? null : 50f)));
        (double west, _, double east, _) = GsiTileMath.TileBounds(15, GsiDemFixtures.X15, GsiDemFixtures.Y15);
        double lon = west + ((east - west) * (10.3 / 256));
        double lat = TileLatitude(15, GsiDemFixtures.Y15 + (10.3 / 256));

        // Inside missing cell (10, 10), next to three valid cells: no 5 m value is invented there.
        Assert.False(grid.TrySample(lon, lat, out _, out _));

        grid.Add(GsiDemTile.Parse(GsiDemLayer.Dem10b, GsiDemFixtures.X15 / 2, GsiDemFixtures.Y15 / 2, GsiDemFixtures.TileText((_, _) => 7f)));
        Assert.True(grid.TrySample(lon, lat, out double z, out GsiDemLayer layer));
        Assert.Equal(GsiDemLayer.Dem10b, layer);
        Assert.Equal(7d, z, 6);
    }

    private static double TileLatitude(int zoom, double row) =>
        Math.Atan(Math.Sinh(Math.PI * (1d - (2d * row / (1 << zoom))))) * 180d / Math.PI;

    [Theory]
    [InlineData("-9999")]
    [InlineData("-999")]
    [InlineData("e")]
    [InlineData("E")]
    [InlineData("")]
    public void Sentinels_and_blanks_are_missing_never_zero(string cell)
    {
        string text = GsiDemFixtures.TileText((_, _) => 5f).Replace("5.00,5.00\n", "5.00," + cell + "\n");
        GsiDemTile tile = GsiDemTile.Parse(GsiDemLayer.Dem5a, 1, 1, text);

        Assert.Null(tile.Value(255, 0));
        Assert.Equal(5d, tile.Value(254, 0));
    }

    [Theory]
    [InlineData("not,valid,csv")]
    [InlineData("<html>503</html>")]
    [InlineData("rows-255")]
    [InlineData("rows-257")]
    [InlineData("columns-255")]
    [InlineData("columns-257")]
    [InlineData("bad-number")]
    [InlineData("infinite")]
    public void Malformed_tiles_are_rejected(string kind)
    {
        string full = GsiDemFixtures.TileText((_, _) => 1f);
        string[] lines = full.TrimEnd('\n').Split('\n');
        string text = kind switch
        {
            "rows-255" => string.Join("\n", lines.Take(255)),
            "rows-257" => full + lines[0] + "\n",
            "columns-255" => full.Substring(0, full.IndexOf('\n')).Substring(5) + full.Substring(full.IndexOf('\n')),
            "columns-257" => "1.00," + full,
            "bad-number" => "1.2.3" + full.Substring(4),
            "infinite" => "Infinity" + full.Substring(4),
            _ => kind,
        };

        Assert.Throws<FormatException>(() => GsiDemTile.Parse(GsiDemLayer.Dem5a, 1, 1, text));
    }

    [Fact]
    public void A_sample_on_a_tile_seam_uses_both_tiles()
    {
        var grid = new GsiDemGrid();
        grid.Add(GsiDemTile.Parse(GsiDemLayer.Dem5a, GsiDemFixtures.X15, GsiDemFixtures.Y15, GsiDemFixtures.TileText((_, _) => 10f)));
        grid.Add(GsiDemTile.Parse(GsiDemLayer.Dem5a, GsiDemFixtures.X15 + 1, GsiDemFixtures.Y15, GsiDemFixtures.TileText((_, _) => 20f)));
        (_, double south, double seam, double north) = GsiTileMath.TileBounds(15, GsiDemFixtures.X15, GsiDemFixtures.Y15);

        Assert.True(grid.TrySample(seam, (south + north) / 2, out double z, out _));

        Assert.Equal(15d, z, 6);
    }

    [Fact]
    public void A_larger_area_is_refused_before_any_tile_list_is_made()
    {
        GsiDemException error = Assert.Throws<GsiDemException>(() => GsiTileMath.Covering(130, 30, 140, 40, 15, GsiDemLayers.MaxTiles));

        Assert.Equal(GsiDemFailure.AreaTooLarge, error.Failure);
        Assert.Equal(64, GsiDemLayers.MaxTiles);
    }
}
