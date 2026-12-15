using System;

namespace RevitGeoSuite.PlateauImport;

/// <summary>
/// Compares the project placement a ground import started from with the one it is about to commit into.
/// Ground built for one placement lands in the wrong place, or at the wrong height, under another.
/// </summary>
public static class PlateauGroundPlacement
{
    private const double MetersTolerance = 1e-6;
    private const double FeetTolerance = 1e-6;
    private const double DegreesTolerance = 1e-9;
    private const double BasisTolerance = 1e-9;

    /// <summary>Null when <paramref name="current"/> is the placement the ground was built for, else what changed.</summary>
    public static string? Change(PlateauImportReferenceContext built, PlateauImportReferenceContext? current)
    {
        if (built is null) throw new ArgumentNullException(nameof(built));
        if (current is null) return "the project is no longer georeferenced";
        if (built.ProjectCrs.EpsgCode != current.ProjectCrs.EpsgCode) return "the project coordinate system changed";
        if (!Near(built.AnchorProjectedCoordinate.Easting, current.AnchorProjectedCoordinate.Easting, MetersTolerance)
            || !Near(built.AnchorProjectedCoordinate.Northing, current.AnchorProjectedCoordinate.Northing, MetersTolerance)
            || !Near(built.AnchorLatitude, current.AnchorLatitude, DegreesTolerance)
            || !Near(built.AnchorLongitude, current.AnchorLongitude, DegreesTolerance)
            || !Near(built.AnchorXFeet, current.AnchorXFeet, FeetTolerance)
            || !Near(built.AnchorYFeet, current.AnchorYFeet, FeetTolerance))
        {
            return "the project base point moved";
        }

        if (!Near(built.AnchorElevationMeters, current.AnchorElevationMeters, MetersTolerance)
            || !Near(built.AnchorZFeet, current.AnchorZFeet, FeetTolerance))
        {
            return "the project elevation changed";
        }

        if (!Near(built.SharedEastToLocalX, current.SharedEastToLocalX, BasisTolerance)
            || !Near(built.SharedEastToLocalY, current.SharedEastToLocalY, BasisTolerance)
            || !Near(built.SharedNorthToLocalX, current.SharedNorthToLocalX, BasisTolerance)
            || !Near(built.SharedNorthToLocalY, current.SharedNorthToLocalY, BasisTolerance))
        {
            return "the project rotation changed";
        }

        return null;
    }

    // NaN never matches, so an unreadable placement counts as changed.
    private static bool Near(double a, double b, double tolerance) => Math.Abs(a - b) <= tolerance;
}
