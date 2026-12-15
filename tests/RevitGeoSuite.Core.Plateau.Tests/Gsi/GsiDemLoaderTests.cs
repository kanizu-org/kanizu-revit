using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Gsi;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Gsi;

/// <summary>
/// The resolution cascade, the shared cache format and the failure kinds. Every case is offline: the transport
/// is a map of synthetic tiles.
/// </summary>
public sealed class GsiDemLoaderTests
{
    private const int X = GsiDemFixtures.X15, Y = GsiDemFixtures.Y15;

    private static Uri Url(GsiDemLayer layer, int x, int y) => GsiDemLayers.TileUrl(layer, x, y);

    private static Task<GsiDemGrid> Load(GsiDemLoader loader, List<string>? warnings = null, CancellationToken cancellationToken = default)
    {
        (double west, double south, double east, double north) = GsiDemFixtures.Inside(0.25);
        return loader.LoadAsync(west, south, east, north, warnings ?? new List<string>(), null, cancellationToken);
    }

    private static (double Lon, double Lat) At(double fx, double fy)
    {
        (double west, double south, double east, double north) = GsiTileMath.TileBounds(15, X, Y);
        return (west + (fx * (east - west)), south + (fy * (north - south)));
    }

    private static double Sample(GsiDemGrid grid, double fx, double fy, out GsiDemLayer layer)
    {
        (double lon, double lat) = At(fx, fy);
        Assert.True(grid.TrySample(lon, lat, out double z, out layer));
        return z;
    }

    [Fact]
    public async Task Cascades_dem5a_to_dem5b_to_dem10b_and_reloads_from_the_cache_offline()
    {
        string root = GsiDemFixtures.FreshCacheRoot();
        var cache = new GsiDemTileCache(root);
        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            // dem5a: 50 m on the west half, empty on the east half; dem5b: 404; dem (z14): 32 m.
            [Url(GsiDemLayer.Dem5a, X, Y)] = GsiDemFixtures.TileBytes((column, _) => column < 128 ? 50f : null),
            [Url(GsiDemLayer.Dem10b, X / 2, Y / 2)] = GsiDemFixtures.TileBytes((_, _) => 32f),
        });

        GsiDemGrid grid = await Load(new GsiDemLoader(cache, transport));

        Assert.Equal(2, grid.TileCount);
        Assert.Equal(50d, Sample(grid, 0.2, 0.5, out GsiDemLayer west), 3);
        Assert.Equal(GsiDemLayer.Dem5a, west);
        Assert.Equal(32d, Sample(grid, 0.8, 0.5, out GsiDemLayer east), 3);
        Assert.Equal(GsiDemLayer.Dem10b, east);
        Assert.True(File.Exists(Path.Combine(root, "gsi-dem5a", "15", X.ToString(), Y + ".txt")));
        Assert.Equal(0, new FileInfo(Path.Combine(root, "gsi-dem5b", "15", X.ToString(), Y + ".txt")).Length);
        Assert.True(File.Exists(Path.Combine(root, "gsi-dem10b", "14", (X / 2).ToString(), (Y / 2) + ".txt")));
        Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));

        // Fresh tiles and the 404 marker are used without any request.
        FakeGsiTransport offline = FakeGsiTransport.Unreachable();
        GsiDemGrid again = await Load(new GsiDemLoader(cache, offline));
        Assert.Empty(offline.Requests);
        Assert.Equal(50d, Sample(again, 0.2, 0.5, out _), 3);
        Assert.Equal(32d, Sample(again, 0.8, 0.5, out _), 3);
    }

    [Fact]
    public async Task A_complete_dem5b_tile_takes_precedence_and_skips_dem10b()
    {
        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            [Url(GsiDemLayer.Dem5b, X, Y)] = GsiDemFixtures.TileBytes((_, _) => 44f),
            [Url(GsiDemLayer.Dem10b, X / 2, Y / 2)] = GsiDemFixtures.TileBytes((_, _) => 20f),
        });

        GsiDemGrid grid = await Load(new GsiDemLoader(null, transport));

        Assert.Equal(44d, Sample(grid, 0.2, 0.5, out GsiDemLayer layer), 3);
        Assert.Equal(GsiDemLayer.Dem5b, layer);
        Assert.Equal(1, grid.TileCount);
        Assert.DoesNotContain(Url(GsiDemLayer.Dem10b, X / 2, Y / 2), transport.Requests);
    }

    [Fact]
    public async Task A_complete_dem5a_tile_needs_no_other_layer()
    {
        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            [Url(GsiDemLayer.Dem5a, X, Y)] = GsiDemFixtures.TileBytes((_, _) => 7f),
        });

        await Load(new GsiDemLoader(null, transport));

        Assert.Equal(new[] { Url(GsiDemLayer.Dem5a, X, Y) }, transport.Requests);
    }

    [Theory]
    [InlineData("<html>503</html>")]
    [InlineData("1,2,3")]
    public async Task A_corrupt_response_fails_and_is_not_cached(string body)
    {
        string root = GsiDemFixtures.FreshCacheRoot();
        var cache = new GsiDemTileCache(root);
        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            [Url(GsiDemLayer.Dem5a, X, Y)] = System.Text.Encoding.UTF8.GetBytes(body),
        });

        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() => Load(new GsiDemLoader(cache, transport)));

        Assert.Equal(GsiDemFailure.Corrupt, error.Failure);
        Assert.Contains("not changed", error.Message);
        Assert.False(File.Exists(cache.PathFor(GsiDemLayer.Dem5a, X, Y)));
    }

    [Fact]
    public async Task A_tile_over_the_size_limit_is_corrupt()
    {
        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            [Url(GsiDemLayer.Dem5a, X, Y)] = new byte[GsiDemLayers.MaxTileBytes + 1],
        });

        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() => Load(new GsiDemLoader(null, transport)));

        Assert.Equal(GsiDemFailure.Corrupt, error.Failure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_request_without_a_cached_copy_is_a_request_failure(bool offline)
    {
        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() =>
            Load(new GsiDemLoader(new GsiDemTileCache(GsiDemFixtures.FreshCacheRoot()), FakeGsiTransport.Unreachable(offline))));

        Assert.Equal(GsiDemFailure.RequestFailed, error.Failure);
        Assert.Contains("could not be downloaded", error.Message);
    }

    [Fact]
    public async Task A_stale_tile_stands_in_only_when_gsi_cannot_be_reached()
    {
        var cache = new GsiDemTileCache(GsiDemFixtures.FreshCacheRoot());
        cache.Write(GsiDemLayer.Dem5a, X, Y, GsiDemFixtures.TileBytes((_, _) => 12f));
        File.SetLastWriteTimeUtc(cache.PathFor(GsiDemLayer.Dem5a, X, Y), DateTime.UtcNow - GsiDemTileCache.Fresh - TimeSpan.FromHours(1));

        var warnings = new List<string>();
        GsiDemGrid grid = await Load(new GsiDemLoader(cache, FakeGsiTransport.Unreachable(offline: true)), warnings);
        Assert.Equal(12d, Sample(grid, 0.5, 0.5, out _), 3);
        Assert.Contains(warnings, warning => warning.Contains("older than 30 days"));

        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() =>
            Load(new GsiDemLoader(cache, FakeGsiTransport.Unreachable(offline: false))));
        Assert.Equal(GsiDemFailure.RequestFailed, error.Failure);
    }

    [Fact]
    public async Task A_stale_tile_is_refreshed_when_gsi_answers()
    {
        var cache = new GsiDemTileCache(GsiDemFixtures.FreshCacheRoot());
        cache.Write(GsiDemLayer.Dem5a, X, Y, GsiDemFixtures.TileBytes((_, _) => 12f));
        File.SetLastWriteTimeUtc(cache.PathFor(GsiDemLayer.Dem5a, X, Y), DateTime.UtcNow - GsiDemTileCache.Fresh - TimeSpan.FromHours(1));
        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            [Url(GsiDemLayer.Dem5a, X, Y)] = GsiDemFixtures.TileBytes((_, _) => 13f),
        });

        GsiDemGrid grid = await Load(new GsiDemLoader(cache, transport));

        Assert.Equal(13d, Sample(grid, 0.5, 0.5, out _), 3);
        Assert.True(cache.TryRead(GsiDemLayer.Dem5a, X, Y)!.IsFresh);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("oversized")]
    public async Task A_bad_cached_file_is_fetched_again_and_replaced(string kind)
    {
        var cache = new GsiDemTileCache(GsiDemFixtures.FreshCacheRoot());
        string path = cache.PathFor(GsiDemLayer.Dem5a, X, Y);
        cache.Write(GsiDemLayer.Dem5a, X, Y, GsiDemFixtures.TileBytes((_, _) => 12f));
        if (kind == "truncated")
        {
            File.WriteAllText(path, "12.00,12.00\n");
        }
        else
        {
            File.WriteAllBytes(path, new byte[GsiDemLayers.MaxTileBytes + 1]);
        }

        var transport = new FakeGsiTransport(new Dictionary<Uri, byte[]>
        {
            [Url(GsiDemLayer.Dem5a, X, Y)] = GsiDemFixtures.TileBytes((_, _) => 14f),
        });

        GsiDemGrid grid = await Load(new GsiDemLoader(cache, transport));

        Assert.Equal(14d, Sample(grid, 0.5, 0.5, out _), 3);
        Assert.Single(transport.Requests);
        Assert.True(new FileInfo(path).Length < GsiDemLayers.MaxTileBytes);
    }

    [Fact]
    public async Task A_bad_cached_file_with_gsi_unreachable_is_a_request_failure_not_a_zero_ground()
    {
        var cache = new GsiDemTileCache(GsiDemFixtures.FreshCacheRoot());
        cache.Write(GsiDemLayer.Dem5a, X, Y, System.Text.Encoding.UTF8.GetBytes("12.00\n"));

        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() =>
            Load(new GsiDemLoader(cache, FakeGsiTransport.Unreachable(offline: true))));

        Assert.Equal(GsiDemFailure.RequestFailed, error.Failure);
    }

    [Fact]
    public async Task Cancellation_is_not_reported_as_a_failed_or_missing_tile()
    {
        using var cancel = new CancellationTokenSource();
        var transport = new FakeGsiTransport(_ => GsiDemResponse.NotFound)
        {
            BeforeAnswer = (_, _) => cancel.Cancel(),
            ThrowsOnCancel = false,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Load(new GsiDemLoader(null, transport), cancellationToken: cancel.Token));

        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task Too_many_tiles_are_refused_before_any_request()
    {
        FakeGsiTransport transport = FakeGsiTransport.Unreachable();

        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() =>
            new GsiDemLoader(null, transport).LoadAsync(139.0, 35.0, 139.2, 35.2, new List<string>(), null, CancellationToken.None));

        Assert.Equal(GsiDemFailure.AreaTooLarge, error.Failure);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public void Pruning_removes_only_the_oldest_txt_tiles_of_one_layer()
    {
        string root = GsiDemFixtures.FreshCacheRoot();
        var cache = new GsiDemTileCache(root);
        for (int i = 0; i < 4; i++)
        {
            cache.Write(GsiDemLayer.Dem5a, X, Y + i, new byte[10]);
            File.SetLastWriteTimeUtc(cache.PathFor(GsiDemLayer.Dem5a, X, Y + i), DateTime.UtcNow.AddMinutes(i - 10));
        }

        cache.Write(GsiDemLayer.Dem5b, X, Y, new byte[10]);
        string other = Path.Combine(root, "gsi-dem5a", "keep.rvt");
        File.WriteAllBytes(other, new byte[1000]);

        int removed = cache.Prune(GsiDemLayer.Dem5a, budgetBytes: 25);

        Assert.Equal(2, removed);
        Assert.False(File.Exists(cache.PathFor(GsiDemLayer.Dem5a, X, Y)));
        Assert.False(File.Exists(cache.PathFor(GsiDemLayer.Dem5a, X, Y + 1)));
        Assert.True(File.Exists(cache.PathFor(GsiDemLayer.Dem5a, X, Y + 3)));
        Assert.True(File.Exists(cache.PathFor(GsiDemLayer.Dem5b, X, Y)));
        Assert.True(File.Exists(other));
    }

    [Theory]
    [InlineData("readme.txt")]
    [InlineData("15/29100/notes.txt")]
    [InlineData("15/29100/001.txt")]
    [InlineData("15/29100/32768.txt")]
    [InlineData("15/32768/0.txt")]
    [InlineData("15/archive/1000.txt")]
    [InlineData("15/29100/12900.bak.txt")]
    [InlineData("14/14550/6450.txt")]
    [InlineData("15/29100/backups/12900.txt")]
    public void Pruning_leaves_unrelated_text_files_alone(string relative)
    {
        var cache = new GsiDemTileCache(GsiDemFixtures.FreshCacheRoot());
        cache.Write(GsiDemLayer.Dem5a, X, Y, new byte[8]);
        string note = Path.Combine(cache.Root, "gsi-dem5a", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(note)!);
        File.WriteAllText(note, "Keep this file");

        Assert.Equal(1, cache.Prune(GsiDemLayer.Dem5a, 0));
        Assert.False(File.Exists(cache.PathFor(GsiDemLayer.Dem5a, X, Y)));
        Assert.Equal("Keep this file", File.ReadAllText(note));
    }
}
