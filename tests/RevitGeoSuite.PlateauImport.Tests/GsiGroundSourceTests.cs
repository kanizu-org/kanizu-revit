using System;
using RevitGeoSuite.SharedUI.Shell;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Gsi;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary>
/// The host side of the <c>gsi</c> ground source: what a request may carry, the height basis of the built grid,
/// full coverage of the grid, and the placement check before the commit. Offline, without Revit.
/// </summary>
public sealed class GsiGroundSourceTests
{
    private const double MetersToFeet = 1d / 0.3048d;
    private static readonly CrsReference Zone9 = new() { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };
    private static readonly CoordinateTransformer Transformer = new(new CrsRegistry());

    private static PlateauImportReferenceContext Reference()
    {
        ProjectedCoordinate anchor = Transformer.Project(new GeographicCoordinate(35.6812, 139.7671), Zone9);
        return new PlateauImportReferenceContext
        {
            ProjectCrs = new CrsReference { EpsgCode = 6677, NameSnapshot = Zone9.NameSnapshot },
            AnchorProjectedCoordinate = anchor,
            AnchorLatitude = 35.6812,
            AnchorLongitude = 139.7671,
            AnchorElevationMeters = 4d,
            AnchorXFeet = 0,
            AnchorYFeet = 0,
            AnchorZFeet = 0,
        };
    }

    [Fact]
    public void A_minimal_gsi_request_is_accepted()
    {
        PlateauGroundImportHandler.ValidateGsiRequest(JObject.Parse(
            "{\"source\":\"gsi\",\"documentId\":\"doc-1\",\"jobId\":\"job-1\",\"radiusMeters\":600,\"gridSpacingMeters\":10,\"ionToken\":null}"));
    }

    [Theory]
    [InlineData("path", "\"C:/plateau\"")]
    [InlineData("tileIds", "[\"53394536\"]")]
    [InlineData("gridIds", "[\"53394536\"]")]
    [InlineData("ionToken", "\"secret\"")]
    [InlineData("ionToken", "\"\"")]
    [InlineData("geoidOffsetMeters", "36.7")]
    [InlineData("geoidOffsetMeters", "0")]
    public void A_gsi_request_carrying_another_sources_field_is_refused(string field, string json)
    {
        JObject request = JObject.Parse($"{{\"source\":\"gsi\",\"documentId\":\"doc-1\",\"{field}\":{json}}}");

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => PlateauGroundImportHandler.ValidateGsiRequest(request));

        Assert.Contains(field, error.Message);
    }

    [Theory]
    [InlineData("{\"source\":\"gsi\"}")]
    [InlineData("{\"source\":\"gsi\",\"documentId\":\"  \"}")]
    public void A_gsi_request_must_name_its_project(string json)
    {
        Assert.Throws<InvalidOperationException>(() => PlateauGroundImportHandler.ValidateGsiRequest(JObject.Parse(json)));
    }

    [Fact]
    public void The_same_placement_passes()
    {
        Assert.Null(PlateauGroundPlacement.Change(Reference(), Reference()));
        PlateauGroundImportHandler.EnsureSamePlacement(Reference(), Reference());
    }

    public static IEnumerable<object[]> Moves()
    {
        yield return new object[] { "coordinate system", new Action<PlateauImportReferenceContext>(r => r.ProjectCrs = new CrsReference { EpsgCode = 6678 }) };
        yield return new object[] { "base point", new Action<PlateauImportReferenceContext>(r => r.AnchorProjectedCoordinate = new ProjectedCoordinate(r.AnchorProjectedCoordinate.Easting + 0.01, r.AnchorProjectedCoordinate.Northing)) };
        yield return new object[] { "base point", new Action<PlateauImportReferenceContext>(r => r.AnchorXFeet = 1) };
        yield return new object[] { "base point", new Action<PlateauImportReferenceContext>(r => r.AnchorLatitude = double.NaN) };
        yield return new object[] { "elevation", new Action<PlateauImportReferenceContext>(r => r.AnchorElevationMeters = 4.5) };
        yield return new object[] { "elevation", new Action<PlateauImportReferenceContext>(r => r.AnchorZFeet = 2) };
        yield return new object[] { "rotation", new Action<PlateauImportReferenceContext>(r => { r.SharedEastToLocalX = Math.Cos(0.01); r.SharedEastToLocalY = Math.Sin(0.01); }) };
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void A_placement_change_before_the_commit_refuses_the_ground(string what, Action<PlateauImportReferenceContext> move)
    {
        PlateauImportReferenceContext current = Reference();
        move(current);

        Assert.Contains(what, PlateauGroundPlacement.Change(Reference(), current));
        var error = Assert.Throws<RpcFailureException>(() => PlateauGroundImportHandler.EnsureSamePlacement(Reference(), current));
        Assert.Equal(PlateauContextCodes.Stale, error.Code);
        Assert.Contains("model is unchanged", error.Message);
    }

    [Fact]
    public void A_project_that_lost_its_georeference_refuses_the_ground()
    {
        var error = Assert.Throws<RpcFailureException>(() => PlateauGroundImportHandler.EnsureSamePlacement(Reference(), null));
        Assert.Equal(PlateauContextCodes.NotGeoreferenced, error.Code);
    }

    [Fact]
    public async Task The_gsi_grid_is_fully_covered_and_keeps_gsi_heights_as_elevations()
    {
        PlateauImportReferenceContext reference = Reference();
        var transport = new ConstantTransport(42.5f);
        GsiGround gsi = await GsiGroundSampler.BuildAsync(
            new GsiDemLoader(null, transport),
            reference.AnchorProjectedCoordinate,
            radiusMeters: 600,
            gridSpacingMeters: 10,
            Transformer,
            reference.ProjectCrs,
            PlateauGroundSurfaceBuilder.DefaultMaxPoints,
            null,
            CancellationToken.None);

        PlateauGroundSurfaceBuilder.GroundSurfaceResult ground =
            new PlateauGroundSurfaceBuilder().Build(gsi.Sampler, reference, 10, geoidOffsetMeters: 0d);
        PlateauGroundImportHandler.EnsureCompleteGsiGround(ground);

        Assert.Equal(0, ground.SkippedSampleCount);
        Assert.Equal(gsi.NodeSpacingMeters, ground.EffectiveSpacingMeters, 6);
        Assert.Equal(121 * 121, ground.PointCount);
        double expectedFeet = (42.5 - reference.AnchorElevationMeters) * MetersToFeet;
        Assert.All(ground.Points, point => Assert.Equal(expectedFeet, point.ZFeet, 6));
        Assert.InRange(ground.Points.Max(point => point.XFeet) - ground.Points.Min(point => point.XFeet), 1200 * MetersToFeet - 1e-6, 1200 * MetersToFeet + 1e-6);
    }

    [Fact]
    public void A_grid_with_skipped_points_is_refused()
    {
        var ground = new PlateauGroundSurfaceBuilder.GroundSurfaceResult(Array.Empty<ContextShapePoint3D>(), 10, 10, 1, Array.Empty<string>());

        GsiDemException error = Assert.Throws<GsiDemException>(() => PlateauGroundImportHandler.EnsureCompleteGsiGround(ground));

        Assert.Equal(GsiDemFailure.NoCoverage, error.Failure);
    }

    private sealed class ConstantTransport : IGsiDemTransport
    {
        private static readonly Regex Dem5a = new("/xyz/dem5a/");
        private readonly byte[] tile;

        public ConstantTransport(float meters)
        {
            var text = new System.Text.StringBuilder();
            string row = string.Join(",", Enumerable.Repeat(meters.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), 256));
            for (int i = 0; i < 256; i++) text.Append(row).Append('\n');
            tile = System.Text.Encoding.UTF8.GetBytes(text.ToString());
        }

        public Task<GsiDemResponse> GetAsync(Uri url, int maxBytes, CancellationToken cancellationToken) =>
            Task.FromResult(Dem5a.IsMatch(url.AbsoluteUri) ? GsiDemResponse.Found(tile) : GsiDemResponse.NotFound);
    }
}
