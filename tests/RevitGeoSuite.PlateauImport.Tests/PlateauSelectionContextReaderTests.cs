using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.PlateauImport.Tests;

/// <summary><c>plateau.selectionContext</c>: identity checks, unknown location and the station footprint.</summary>
public sealed class PlateauSelectionContextReaderTests
{
    private static readonly CrsReference Zone9 = new CrsReference { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };

    [Fact]
    public void Reports_centre_footprint_and_capabilities_for_the_verified_project()
    {
        var host = new FakeHost("doc-a") { Reference = Reference(35.681236, 139.767125) };
        host.Footprint = (_, reference) => Square(reference, halfSideMeters: 40d);

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);

        Assert.Equal("doc-a", response.DocumentId);
        Assert.Equal(35.681236, response.Latitude!.Value, 9);
        Assert.Equal(139.767125, response.Longitude!.Value, 9);
        Assert.False(string.IsNullOrEmpty(response.FootprintGeoJson));
        Assert.Equal(PlateauLocalImportChoices.FeatureTypeCodes, response.FeatureTypes);
        Assert.Equal(PlateauLocalImportChoices.GeometryModeCodes, response.GeometryModes);
        Assert.Equal(1, host.ResolveCalls);
        Assert.Equal(1, host.FootprintCalls);
    }

    [Fact]
    public void Footprint_and_centre_share_one_frame_within_centimetres()
    {
        // A 80 m square centred on the project base point must come back centred on the reported centre,
        // and measure 80 m when the client converts with local metres and longitude scaled by latitude.
        var host = new FakeHost("doc-a") { Reference = Reference(35.681236, 139.767125) };
        host.Footprint = (_, reference) => Square(reference, halfSideMeters: 40d);

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);
        double[][] ring = ParseRing(response.FootprintGeoJson!);

        Assert.Equal(5, ring.Length);
        Assert.Equal(ring[0], ring[4]);
        double lat0 = response.Latitude!.Value;
        double lon0 = response.Longitude!.Value;
        const double MetersPerDegree = 111_320d;
        double[][] local = ring.Take(4)
            .Select(p => new[] { (p[0] - lon0) * MetersPerDegree * Math.Cos(lat0 * Math.PI / 180d), (p[1] - lat0) * MetersPerDegree })
            .ToArray();

        Assert.InRange(local.Average(p => p[0]), -0.05, 0.05);
        Assert.InRange(local.Average(p => p[1]), -0.05, 0.05);
        foreach (double[] corner in local)
        {
            // The local approximation used for the radius is good to well under 1 % at this size.
            Assert.InRange(Math.Abs(corner[0]), 39.6, 40.4);
            Assert.InRange(Math.Abs(corner[1]), 39.6, 40.4);
        }
    }

    [Fact]
    public void A_different_active_project_is_refused_before_anything_is_read()
    {
        var host = new FakeHost("doc-b") { Reference = Reference(35.68, 139.76) };

        RpcFailureException refused = Assert.Throws<RpcFailureException>(
            () => PlateauSelectionContextReader.Read(host.Document, "doc-a", host));

        Assert.Equal(PlateauSelectionContextReader.DocumentChangedCode, refused.Code);
        Assert.Equal(0, host.ResolveCalls);
        Assert.Equal(0, host.FootprintCalls);
    }

    [Fact]
    public void A_closed_or_non_project_document_is_refused()
    {
        var host = new FakeHost("doc-a");

        RpcFailureException refused = Assert.Throws<RpcFailureException>(
            () => PlateauSelectionContextReader.Read<object>(null, "doc-a", host));

        Assert.Equal(PlateauSelectionContextReader.NoProjectCode, refused.Code);
        Assert.Equal(0, host.IdentifyCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_request_without_a_document_id_is_refused(string? documentId)
    {
        var host = new FakeHost("doc-a");

        RpcFailureException refused = Assert.Throws<RpcFailureException>(
            () => PlateauSelectionContextReader.Read(host.Document, documentId, host));

        Assert.Equal(PlateauSelectionContextReader.DocumentRequiredCode, refused.Code);
        Assert.Equal(0, host.ResolveCalls);
    }

    [Fact]
    public void Request_document_id_is_trimmed_like_the_import_check()
    {
        var host = new FakeHost("doc-a") { Reference = Reference(35.68, 139.76) };

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "  doc-a ", host);

        Assert.Equal("doc-a", response.DocumentId);
    }

    [Fact]
    public void An_unresolved_location_stays_unknown_and_still_reports_capabilities()
    {
        var host = new FakeHost("doc-a") { Reference = null };

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);

        Assert.Null(response.Latitude);
        Assert.Null(response.Longitude);
        Assert.Null(response.FootprintGeoJson);
        Assert.Equal(0, host.FootprintCalls);
        Assert.Equal(PlateauLocalImportChoices.FeatureTypeCodes, response.FeatureTypes);
        Assert.Equal(PlateauLocalImportChoices.GeometryModeCodes, response.GeometryModes);
    }

    [Fact]
    public void A_failing_location_read_is_unknown_and_never_leaks_the_exception()
    {
        var host = new FakeHost("doc-a") { ResolveFailure = new InvalidOperationException("Autodesk.Revit.Exceptions.InternalException: secret path C:/x") };

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);

        Assert.Null(response.Latitude);
        Assert.Null(response.Longitude);
        Assert.Null(response.FootprintGeoJson);
    }

    [Theory]
    [InlineData(double.NaN, 139.7)]
    [InlineData(35.6, double.PositiveInfinity)]
    [InlineData(91d, 139.7)]
    [InlineData(35.6, 181d)]
    [InlineData(0d, 0d)]
    public void An_unusable_centre_is_not_exposed(double latitude, double longitude)
    {
        var host = new FakeHost("doc-a") { Reference = Reference(35.681236, 139.767125) };
        host.Reference.AnchorLatitude = latitude;
        host.Reference.AnchorLongitude = longitude;

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);

        Assert.Null(response.Latitude);
        Assert.Null(response.Longitude);
        Assert.Null(response.FootprintGeoJson);
    }

    [Fact]
    public void An_empty_footprint_keeps_the_centre()
    {
        var host = new FakeHost("doc-a") { Reference = Reference(35.681236, 139.767125) };
        host.Footprint = (_, _) => new ModelFootprintOverlayResult { StatusMessage = "No usable floor-based host-model footprint." };

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);

        Assert.NotNull(response.Latitude);
        Assert.NotNull(response.Longitude);
        Assert.Null(response.FootprintGeoJson);
    }

    [Fact]
    public void A_failing_footprint_keeps_the_centre()
    {
        var host = new FakeHost("doc-a") { Reference = Reference(35.681236, 139.767125) };
        host.Footprint = (_, _) => throw new InvalidOperationException("Autodesk.Revit.Exceptions.InvalidObjectException");

        PlateauSelectionContextResponse response = PlateauSelectionContextReader.Read(host.Document, "doc-a", host);

        Assert.NotNull(response.Latitude);
        Assert.Null(response.FootprintGeoJson);
    }

    [Fact]
    public async Task Handler_refuses_a_missing_document_id_before_queuing_revit_work()
    {
        var handler = new PlateauSelectionContextHandler();

        Assert.Equal("plateau.selectionContext", handler.Method);
        var refused = await Assert.ThrowsAsync<RpcFailureException>(() => handler.HandleAsync(new JObject { ["documentId"] = 7 }));
        Assert.Equal(PlateauSelectionContextReader.DocumentRequiredCode, refused.Code);
    }

    private static PlateauImportReferenceContext Reference(double latitude, double longitude)
    {
        ProjectedCoordinate projected = new CoordinateTransformer(new CrsRegistry()).Project(new GeographicCoordinate(latitude, longitude), Zone9);
        return new PlateauImportReferenceContext
        {
            ProjectCrs = Zone9,
            AnchorLatitude = latitude,
            AnchorLongitude = longitude,
            AnchorProjectedCoordinate = projected,
        };
    }

    private static ModelFootprintOverlayResult Square(PlateauImportReferenceContext reference, double halfSideMeters)
    {
        ProjectedCoordinate c = reference.AnchorProjectedCoordinate;
        var points = new[]
        {
            new ProjectedCoordinate(c.Easting - halfSideMeters, c.Northing - halfSideMeters),
            new ProjectedCoordinate(c.Easting + halfSideMeters, c.Northing - halfSideMeters),
            new ProjectedCoordinate(c.Easting + halfSideMeters, c.Northing + halfSideMeters),
            new ProjectedCoordinate(c.Easting - halfSideMeters, c.Northing + halfSideMeters),
        };
        string geoJson = new ProjectedFootprintOverlayGeoJsonBuilder(new CoordinateTransformer(new CrsRegistry()))
            .CreateGeoJson(points, reference.ProjectCrs, "revit-host-model-footprint", "Revit Floor Footprint", 1);
        return new ModelFootprintOverlayResult { GeoJson = geoJson, IncludedElementCount = 1 };
    }

    private static double[][] ParseRing(string geoJson)
    {
        JArray ring = (JArray)JObject.Parse(geoJson)["features"]![0]!["geometry"]!["coordinates"]![0]!;
        return ring.Select(p => new[] { p[0]!.Value<double>(), p[1]!.Value<double>() }).ToArray();
    }

    private sealed class FakeHost : IPlateauSelectionContextHost<object>
    {
        private readonly string identity;

        public FakeHost(string identity)
        {
            this.identity = identity;
        }

        public object Document { get; } = new object();

        public PlateauImportReferenceContext? Reference { get; set; }

        public Exception? ResolveFailure { get; set; }

        public Func<object, PlateauImportReferenceContext, ModelFootprintOverlayResult> Footprint { get; set; } =
            (_, _) => new ModelFootprintOverlayResult();

        public int IdentifyCalls { get; private set; }

        public int ResolveCalls { get; private set; }

        public int FootprintCalls { get; private set; }

        public string Identify(object document)
        {
            IdentifyCalls++;
            Assert.Same(Document, document);
            return identity;
        }

        public PlateauImportReferenceContext? ResolveReference(object document)
        {
            ResolveCalls++;
            if (ResolveFailure is not null)
            {
                throw ResolveFailure;
            }

            return Reference;
        }

        public ModelFootprintOverlayResult BuildFootprint(object document, PlateauImportReferenceContext reference)
        {
            FootprintCalls++;
            return Footprint(document, reference);
        }
    }
}
