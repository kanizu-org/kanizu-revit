using System.Collections.Generic;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.Core.Workflow;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using Xunit;

namespace RevitGeoSuite.Tiles3DExport.Tests;

/// <summary>
/// The anchor height Station Send and the Cesium export publish. A re-anchor moves the shared heights without
/// rewriting the saved Working Project Base Point, so the anchor must carry the live shared elevation at its
/// internal point. Synthetic placement: a working base saved at 10 m with the project base point at internal 0,
/// then a re-anchor that puts the survey point (internal 3 m) at 20 m T.P., so internal 0 sits at 17 m and a
/// 22 m T.P. level sits at internal 5 m.
/// </summary>
public sealed class Tiles3DExportReferenceResolverTests
{
    private const double FeetToMeters = 0.3048d;
    private static readonly CrsReference Epsg6677 = new() { EpsgCode = 6677, NameSnapshot = "JGD2011 / Japan Plane Rectangular CS IX" };

    [Fact]
    public void AfterAReanchorTheSavedWorkingBaseCarriesTheLiveSharedHeight()
    {
        Tiles3DExportReferenceContext reference = Resolve(Reanchored(), Tiles3DExportReferenceSource.WorkingProjectBasePoint);

        Assert.Equal("Working Project Base Point", reference.Title);
        Assert.Equal(17.0d, reference.AnchorElevationMeters, 9);
        Assert.Equal(22.0d, PublishedHeight(reference, levelInternalMeters: 5.0d), 9);

        // Only the height follows the live frame; the saved horizontal placement is published as before.
        Assert.Equal(new ProjectedCoordinate(120.0d, 340.0d), reference.AnchorProjectedCoordinate);
        Assert.Equal(36.001d, reference.AnchorLatitude, 12);
        Assert.Equal(139.834d, reference.AnchorLongitude, 12);
        Assert.Equal(0.0d, reference.AnchorZFeet, 12);
    }

    [Fact]
    public void CentroidRebasingKeepsTheLevelOnItsLiveSharedHeight()
    {
        Tiles3DExportReferenceContext reference = Resolve(Reanchored(), Tiles3DExportReferenceSource.WorkingProjectBasePoint);
        Tiles3DMeshPrimitive mesh = new();
        mesh.Metadata.LevelKey = "level:22";
        mesh.Metadata.LevelElevationMeters = 5.0d;
        mesh.Triangles.Add(new Tiles3DTriangle(new Tiles3DPoint(0, 0, 5), new Tiles3DPoint(10, 0, 5), new Tiles3DPoint(0, 10, 8)));
        Tiles3DExportPackage package = new()
        {
            ReferenceContext = reference,
            Meshes = new List<Tiles3DMeshPrimitive> { mesh },
            BoundingBox = new[] { 5d, 5d, 6.5d, 5d, 0d, 0d, 0d, 5d, 0d, 0d, 0d, 1.5d },
        };

        new Tiles3DPreciseCrsAnchorRebaser(new CoordinateTransformer(new CrsRegistry())).Rebase(package);

        Assert.Equal(22.0d, package.ReferenceContext.AnchorElevationMeters + mesh.Metadata.LevelElevationMeters, 9);
    }

    [Fact]
    public void WithoutASavedWorkingBaseTheProjectBasePointEstimateCarriesItsLiveSharedHeight()
    {
        CurrentProjectStateSummary state = Reanchored();
        state.StoredWorkingProjectBasePoint = null;
        // The survey point's shared height no longer matches the stored origin either.
        Tiles3DExportReferenceContext reference = Resolve(state, Tiles3DExportReferenceSource.WorkingProjectBasePoint, originElevation: 10.0d);

        Assert.Equal("Revit Project Base Point", reference.Title);
        Assert.Equal(22.0d, PublishedHeight(reference, levelInternalMeters: 5.0d), 9);
    }

    [Fact]
    public void TheCanonicalOriginCarriesTheSurveyPointsLiveSharedHeight()
    {
        Tiles3DExportReferenceContext reference = Resolve(Reanchored(), Tiles3DExportReferenceSource.CanonicalOrigin, originElevation: 10.0d);

        Assert.Equal("Canonical Origin", reference.Title);
        Assert.Equal(20.0d, reference.AnchorElevationMeters, 9);
        Assert.Equal(22.0d, PublishedHeight(reference, levelInternalMeters: 5.0d), 9);
    }

    [Fact]
    public void WithoutALiveSharedHeightTheSavedValuesAreKept()
    {
        CurrentProjectStateSummary state = Reanchored();
        state.ProjectBasePoint.SharedElevationFeet = null;
        state.SurveyPoint.SharedElevationFeet = null;

        Assert.Equal(10.0d, Resolve(state, Tiles3DExportReferenceSource.WorkingProjectBasePoint).AnchorElevationMeters, 9);
        Assert.Equal(20.0d, Resolve(state, Tiles3DExportReferenceSource.CanonicalOrigin).AnchorElevationMeters, 9);
    }

    [Theory]
    [InlineData(Tiles3DExportReferenceSource.WorkingProjectBasePoint, NorthReference.TrueNorth)]
    [InlineData(Tiles3DExportReferenceSource.CanonicalOrigin, NorthReference.GridNorth)]
    [InlineData(Tiles3DExportReferenceSource.CanonicalOrigin, null)]
    public void TheAnchorCarriesTheModelsNorthReference(Tiles3DExportReferenceSource source, NorthReference? northReference)
    {
        Tiles3DExportReferenceContext reference = Resolve(Reanchored(), source, northReference: northReference);

        Assert.Equal(northReference, reference.NorthReference);
        Assert.Equal(northReference, reference.Copy().NorthReference);
    }

    [Fact]
    public void WithoutASavedWorkingBaseTheEstimateCarriesTheModelsNorthReference()
    {
        CurrentProjectStateSummary state = Reanchored();
        state.StoredWorkingProjectBasePoint = null;

        Tiles3DExportReferenceContext reference = Resolve(state, Tiles3DExportReferenceSource.WorkingProjectBasePoint, northReference: NorthReference.TrueNorth);

        Assert.Equal("Revit Project Base Point", reference.Title);
        Assert.Equal(NorthReference.TrueNorth, reference.NorthReference);
    }

    private static double PublishedHeight(Tiles3DExportReferenceContext reference, double levelInternalMeters) =>
        reference.AnchorElevationMeters + ((levelInternalMeters / FeetToMeters) - reference.AnchorZFeet) * FeetToMeters;

    private static Tiles3DExportReferenceContext Resolve(
        CurrentProjectStateSummary state,
        Tiles3DExportReferenceSource source,
        double originElevation = 20.0d,
        NorthReference? northReference = null)
    {
        GeoProjectInfo info = new()
        {
            ProjectCrs = Epsg6677,
            Origin = new ProjectOrigin { Latitude = 36.0d, Longitude = 139.8333333333d, ElevationMeters = originElevation },
            NorthReference = northReference,
        };
        return new Tiles3DExportReferenceResolver(new CoordinateTransformer(new CrsRegistry())).Resolve(state, info, source)!;
    }

    private static CurrentProjectStateSummary Reanchored() => new()
    {
        StoredWorkingProjectBasePoint = new WorkingProjectBasePointReference
        {
            ProjectCrs = Epsg6677,
            Origin = new ProjectOrigin { Latitude = 36.001d, Longitude = 139.834d, ElevationMeters = 10.0d },
            ProjectedCoordinate = new ProjectedCoordinate(120.0d, 340.0d),
        },
        ProjectBasePoint = new BasePointSnapshot
        {
            XFeet = 0d,
            YFeet = 0d,
            ZFeet = 0d,
            SharedEastWestFeet = 120.0d / FeetToMeters,
            SharedNorthSouthFeet = 340.0d / FeetToMeters,
            SharedElevationFeet = 17.0d / FeetToMeters,
            EstimatedLatitudeDegrees = 36.001d,
            EstimatedLongitudeDegrees = 139.834d,
        },
        SurveyPoint = new BasePointSnapshot
        {
            XFeet = 0d,
            YFeet = 0d,
            ZFeet = 3.0d / FeetToMeters,
            SharedEastWestFeet = 120.0d / FeetToMeters,
            SharedNorthSouthFeet = 340.0d / FeetToMeters,
            SharedElevationFeet = 20.0d / FeetToMeters,
        },
    };
}
