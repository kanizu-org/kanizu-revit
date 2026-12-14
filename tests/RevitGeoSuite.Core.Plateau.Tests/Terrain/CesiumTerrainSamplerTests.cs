using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.Core.Plateau.Terrain;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Terrain;

/// <summary>
/// A sampler built from only part of the requested terrain must say so, so a ground import can refuse
/// to replace complete terrain with it. Tiles the layer says don't exist are not a gap.
/// </summary>
public sealed class CesiumTerrainSamplerTests
{
    // Level 0 of the geographic scheme has two tiles; this box touches both.
    private const double West = -10, South = -10, East = 10, North = 10;

    [Fact]
    public async Task A_failed_tile_download_marks_the_sampler_incomplete()
    {
        var transport = new Transport(failTile: 1);
        var warnings = new List<string>();

        DemSampler sampler = await Build(transport, Source(availableX: null), warnings);

        Assert.False(sampler.IsEmpty);
        string gap = Assert.Single(sampler.Gaps);
        Assert.Contains("1 of 2 terrain tiles", gap);
        Assert.Contains("import again", gap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Available_tile_without_usable_triangles_is_a_gap(bool degenerate)
    {
        var transport = new Transport { EmptyTile = degenerate
            ? QuantizedMeshDecoderTests.Encode(new ushort[] { 0, 1, 2 }, new ushort[] { 0, 0, 0 },
                new ushort[] { 0, 0, 0 }, new[] { 0, 1, 2 }, 0f, 1f)
            : new byte[96] };
        DemSampler sampler = await Build(transport, Source(availableX: null), new List<string>());

        Assert.False(sampler.IsEmpty);
        Assert.Contains("1 of 2 terrain tiles", Assert.Single(sampler.Gaps));
    }

    [Fact]
    public async Task A_tile_that_fails_to_decode_marks_the_sampler_incomplete()
    {
        var transport = new Transport(corruptTile: 1);

        DemSampler sampler = await Build(transport, Source(availableX: null), new List<string>());

        Assert.False(sampler.IsEmpty);
        Assert.Contains("1 of 2 terrain tiles", Assert.Single(sampler.Gaps));
    }

    [Fact]
    public async Task Complete_downloads_and_tiles_the_layer_lacks_are_not_gaps()
    {
        DemSampler complete = await Build(new Transport(), Source(availableX: null), new List<string>());
        DemSampler partialLayer = await Build(new Transport(), Source(availableX: 0), new List<string>());

        Assert.Empty(complete.Gaps);
        Assert.Empty(partialLayer.Gaps);
        Assert.False(partialLayer.IsEmpty);
    }

    private static Task<DemSampler> Build(Transport transport, CesiumTerrainSource source, List<string> warnings)
        => new CesiumTerrainSampler(transport).BuildAsync(
            source, West, South, East, North, new LonLatTransformer(), new CrsReference { EpsgCode = 0 }, warnings, null, CancellationToken.None, fallbackMaxZoom: 0);

    private static CesiumTerrainSource Source(int? availableX)
    {
        var availability = availableX.HasValue
            ? new List<IReadOnlyList<TerrainTileRange>> { new[] { new TerrainTileRange(availableX.Value, availableX.Value, 0, 0) } }
            : new List<IReadOnlyList<TerrainTileRange>>();
        return new CesiumTerrainSource(new Uri("https://terrain.invalid/"), "{z}/{x}/{y}.terrain", "1.0.0", null, 0, availability);
    }

    private sealed class Transport : ICesiumTerrainTransport
    {
        private readonly int? failTile;
        private readonly int? corruptTile;
        private int calls;
        public byte[]? EmptyTile { get; set; }

        public Transport(int? failTile = null, int? corruptTile = null)
        {
            this.failTile = failTile;
            this.corruptTile = corruptTile;
        }

        public Task<string> GetJsonAsync(Uri url, string? bearerToken, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<byte[]> GetTerrainTileAsync(Uri url, string? bearerToken, CancellationToken cancellationToken)
        {
            int call = calls++;
            if (call == 1 && EmptyTile is { } bytes) return Task.FromResult(bytes);
            if (call == failTile) throw new HttpRequestException("503 Service Unavailable");
            if (call == corruptTile) return Task.FromResult(new byte[10]);
            return Task.FromResult(QuantizedMeshDecoderTests.Encode(
                new ushort[] { 0, 32767, 32767, 0 },
                new ushort[] { 0, 0, 32767, 32767 },
                new ushort[] { 0, 1000, 2000, 3000 },
                new[] { 0, 1, 2, 0, 2, 3 },
                10f,
                20f));
        }
    }

    // Lon/lat straight through as easting/northing, enough to exercise the sampler.
    private sealed class LonLatTransformer : ICoordinateTransformer
    {
        public ProjectedCoordinate Project(GeographicCoordinate coordinate, CrsReference targetCrs) => new(coordinate.Longitude, coordinate.Latitude);

        public GeographicCoordinate Unproject(ProjectedCoordinate coordinate, CrsReference sourceCrs) => throw new NotSupportedException();
    }
}
