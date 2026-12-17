using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Gsi;
using Xunit;

namespace RevitGeoSuite.Core.Plateau.Tests.Gsi;

/// <summary>The requested ground must be covered by GSI elevation at every node, including tile seams.</summary>
public sealed class GsiGroundSamplerTests
{
    private static readonly CrsReference Zone9 = new() { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
    private static readonly CoordinateTransformer Transformer = new(new CrsRegistry());
    private static readonly Regex TileUrl = new(@"/xyz/(dem5a|dem5b|dem)/(\d+)/(\d+)/(\d+)\.txt$");

    // Near Tokyo Station, in zone IX.
    private static ProjectedCoordinate Anchor => Transformer.Project(new GeographicCoordinate(35.6812, 139.7671), Zone9);

    /// <summary>Serves every tile of the given layers as a plane rising 1 m per cell to the east, so seams are checkable.</summary>
    private static FakeGsiTransport Plane(params string[] layers) => new(url =>
    {
        Match match = TileUrl.Match(url.AbsoluteUri);
        if (!match.Success || Array.IndexOf(layers, match.Groups[1].Value) < 0)
        {
            return GsiDemResponse.NotFound;
        }

        int x = int.Parse(match.Groups[3].Value);
        return GsiDemResponse.Found(GsiDemFixtures.TileBytes((column, _) => (((x % 4) * 256) + column) * 0.01f + 3f));
    });

    private static Task<GsiGround> Build(FakeGsiTransport transport, double radius = 300, double spacing = 10, CancellationToken cancellationToken = default) =>
        GsiGroundSampler.BuildAsync(new GsiDemLoader(null, transport), Anchor, radius, spacing, Transformer, Zone9, 40_000, null, cancellationToken);

    [Fact]
    public async Task A_covered_ground_spans_exactly_the_requested_square()
    {
        FakeGsiTransport transport = Plane("dem5a");

        GsiGround ground = await Build(transport);

        Assert.Empty(ground.Sampler.Gaps);
        Assert.Equal(Anchor.Easting - 300, ground.Sampler.MinX, 6);
        Assert.Equal(Anchor.Easting + 300, ground.Sampler.MaxX, 6);
        Assert.Equal(Anchor.Northing - 300, ground.Sampler.MinY, 6);
        Assert.Equal(Anchor.Northing + 300, ground.Sampler.MaxY, 6);
        Assert.Equal(10d, ground.NodeSpacingMeters);
        Assert.Equal(new[] { GsiDemLayer.Dem5a }, ground.NodesByLayer.Keys);
        Assert.Null(ground.CoarserFallbackWarning());
    }

    [Fact]
    public async Task A_ground_across_tile_seams_is_covered_without_gaps()
    {
        FakeGsiTransport transport = Plane("dem5a");

        GsiGround ground = await Build(transport, radius: 1500);

        Assert.True(transport.Requests.Count >= 9, $"a 3 km square needs at least 3 by 3 z15 tiles, got {transport.Requests.Count}");
        Assert.True(ground.Sampler.TrySampleElevation(Anchor.Easting + 1499, Anchor.Northing - 1499, out _));
    }

    [Fact]
    public async Task Node_heights_are_the_gsi_elevation_with_no_geoid_correction()
    {
        GsiGround ground = await Build(Plane("dem5a"));
        GeographicCoordinate location = Transformer.Unproject(Anchor, Zone9);
        (int X, int Y) tile = GsiTileMath.Covering(location.Longitude, location.Latitude, location.Longitude, location.Latitude, 15, 1)[0];
        Assert.True(ground.Sampler.TrySampleElevation(Anchor.Easting, Anchor.Northing, out double z));

        // The plane rises 0.01 m per 5 m cell; the anchor height must match it to well under a centimetre,
        // and carries no 30-40 m geoid offset.
        double expected = 3d + 0.01d * (((tile.X % 4) * 256) + ((GsiTileMath.Fractional(location.Longitude, location.Latitude, 15).X - tile.X) * 256) - 0.5);
        Assert.Equal(expected, z, 2);
    }

    [Fact]
    public async Task A_missing_tile_anywhere_in_the_square_refuses_the_whole_ground()
    {
        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() => Build(new FakeGsiTransport(url =>
        {
            Match match = TileUrl.Match(url.AbsoluteUri);
            int x = int.Parse(match.Groups[3].Value);
            int zoom = int.Parse(match.Groups[2].Value);
            GeographicCoordinate anchor = Transformer.Unproject(Anchor, Zone9);
            int anchorX = GsiTileMath.Covering(anchor.Longitude, anchor.Latitude, anchor.Longitude, anchor.Latitude, zoom, 1)[0].X;
            // Only the anchor's own tile column exists; the eastern neighbour is absent in every layer.
            return match.Groups[1].Value == "dem5a" && x <= anchorX
                ? GsiDemResponse.Found(GsiDemFixtures.TileBytes((_, _) => 5f))
                : GsiDemResponse.NotFound;
        }), radius: 1500));

        Assert.Equal(GsiDemFailure.NoCoverage, error.Failure);
        Assert.Contains("not changed", error.Message);
    }

    [Fact]
    public async Task No_gsi_elevation_at_all_is_absence_not_a_failed_request()
    {
        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() => Build(new FakeGsiTransport(_ => GsiDemResponse.NotFound)));

        Assert.Equal(GsiDemFailure.NoCoverage, error.Failure);
        Assert.Contains("no elevation for this area", error.Message);
    }

    [Fact]
    public async Task The_10_m_fallback_is_reported_as_coarser()
    {
        GsiGround ground = await Build(Plane("dem"));

        Assert.Equal(new[] { GsiDemLayer.Dem10b }, ground.NodesByLayer.Keys);
        Assert.Contains("10 m DEM", ground.CoarserFallbackWarning());
        Assert.Contains("dem 10 m 100%", ground.LayersUsed);
    }

    [Fact]
    public async Task The_result_names_gsi_in_both_languages_and_claims_no_datum_check()
    {
        GsiGround ground = await Build(Plane("dem5a"));

        string text = ground.Describe();

        Assert.Contains("国土地理院", text);
        Assert.Contains("GSI", text);
        Assert.Contains("dem5a 5 m 100%", text);
        Assert.Contains("no geoid correction", text);
        Assert.Contains("does not check the project's height datum", text);
        Assert.DoesNotContain("verified", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(double.NaN, 10)]
    [InlineData(3000.01, 10)]
    [InlineData(3001, 10)]
    [InlineData(5000, 10)]
    [InlineData(300, 0)]
    [InlineData(300, double.PositiveInfinity)]
    public async Task Out_of_bounds_requests_are_refused_before_any_request(double radius, double spacing)
    {
        FakeGsiTransport transport = FakeGsiTransport.Unreachable();

        GsiDemException error = await Assert.ThrowsAsync<GsiDemException>(() => Build(transport, radius, spacing));

        Assert.Equal(GsiDemFailure.AreaTooLarge, error.Failure);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task A_fine_spacing_is_coarsened_to_the_point_cap()
    {
        GsiGround ground = await Build(Plane("dem5a"), radius: 600, spacing: 1);

        Assert.Equal(6d, ground.NodeSpacingMeters, 6);
        Assert.InRange(ground.Sampler.TriangleCount, 1, 2 * 200 * 200);
    }

    [Fact]
    public async Task Cancellation_while_loading_stops_without_a_result()
    {
        using var cancel = new CancellationTokenSource();
        FakeGsiTransport transport = Plane("dem5a");
        transport.BeforeAnswer = (_, _) => cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Build(transport, cancellationToken: cancel.Token));
    }
}
