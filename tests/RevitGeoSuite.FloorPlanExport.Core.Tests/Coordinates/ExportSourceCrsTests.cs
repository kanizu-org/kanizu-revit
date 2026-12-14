using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Coordinates;

/// <summary>
/// The CRS a model's shared coordinates are in, from Revit's site CRS or the project CRS Kanizu saved
/// when it placed the model, and whether an authoritative GIS package can claim it (W2-R1 P1-2).
/// </summary>
public sealed class ExportSourceCrsTests
{
    private const int SavedProject = 6677;
    private const int ProfileTarget = 6678;

    [Fact]
    public void ABlankSiteCrsFallsBackToTheSavedProjectCrsNotTheProfileTarget()
    {
        // Observed: saved project EPSG:6677, Revit site CRS blank, shared-coordinates profile with target 6678.
        ExportSourceCrs source = ExportSourceCrs.Resolve(siteEpsg: null, siteDeclaresCrs: false, savedProjectEpsg: SavedProject);

        Assert.Equal(SavedProject, source.Epsg);
        Assert.Equal(ExportSourceCrsOrigin.SavedProject, source.Origin);
        Assert.Equal(SavedProject, ExportSourceCrs.OutputEpsg(CoordinateExportMode.SharedCoordinates, source.Epsg, ProfileTarget));
        Assert.Null(source.AuthoritativeOutputProblem(CoordinateExportMode.SharedCoordinates));
    }

    [Fact]
    public void AConvertingProfileStillWritesItsTarget()
    {
        ExportSourceCrs source = ExportSourceCrs.Resolve(siteEpsg: null, siteDeclaresCrs: false, savedProjectEpsg: SavedProject);

        Assert.Equal(ProfileTarget, ExportSourceCrs.OutputEpsg(CoordinateExportMode.ConvertToTargetCrs, source.Epsg, ProfileTarget));
        Assert.Null(source.AuthoritativeOutputProblem(CoordinateExportMode.ConvertToTargetCrs));
    }

    [Fact]
    public void ASharedCoordinatesSendWithoutAProvenCrsIsRefusedWithAWayOut()
    {
        ExportSourceCrs source = ExportSourceCrs.Resolve(siteEpsg: null, siteDeclaresCrs: false, savedProjectEpsg: null);

        Assert.Null(source.Epsg);
        // Standalone exports keep the old label so they still run; an authoritative package does not.
        Assert.Equal(ProfileTarget, ExportSourceCrs.OutputEpsg(CoordinateExportMode.SharedCoordinates, source.Epsg, ProfileTarget));
        string? problem = source.AuthoritativeOutputProblem(CoordinateExportMode.SharedCoordinates);
        Assert.NotNull(problem);
        Assert.Contains("project CRS", problem);
    }

    [Fact]
    public void TheSiteCrsWinsAndASavedProjectCrsThatAgreesIsFine()
    {
        ExportSourceCrs source = ExportSourceCrs.Resolve(siteEpsg: 6677, siteDeclaresCrs: true, savedProjectEpsg: 6677);

        Assert.Equal((6677, ExportSourceCrsOrigin.SiteLocation), (source.Epsg!.Value, source.Origin));
        Assert.Null(source.AuthoritativeOutputProblem(CoordinateExportMode.SharedCoordinates));

        // A legacy JGD2024 code for the same zone is the same CRS.
        Assert.Null(ExportSourceCrs.Resolve(10275, true, 6677).Conflict);
    }

    [Fact]
    public void ASiteCrsThatDisagreesWithTheSavedProjectCrsCannotBeSentInEitherMode()
    {
        ExportSourceCrs source = ExportSourceCrs.Resolve(siteEpsg: 6676, siteDeclaresCrs: true, savedProjectEpsg: SavedProject);

        Assert.Equal(6676, source.Epsg);
        Assert.NotNull(source.Conflict);
        Assert.Contains("EPSG:6676", source.AuthoritativeOutputProblem(CoordinateExportMode.SharedCoordinates));
        Assert.Contains("EPSG:6677", source.AuthoritativeOutputProblem(CoordinateExportMode.ConvertToTargetCrs));
    }

    [Fact]
    public void ASiteCrsThatNamesNoEpsgIsNotReplacedByTheSavedProjectCrs()
    {
        // Revit has a CRS we cannot read as an EPSG code; the saved one may not be it.
        ExportSourceCrs source = ExportSourceCrs.Resolve(siteEpsg: null, siteDeclaresCrs: true, savedProjectEpsg: SavedProject);

        Assert.Null(source.Epsg);
        Assert.NotNull(source.AuthoritativeOutputProblem(CoordinateExportMode.SharedCoordinates));
        // Converting reads the site's own definition, as before.
        Assert.Null(source.AuthoritativeOutputProblem(CoordinateExportMode.ConvertToTargetCrs));
    }
}
