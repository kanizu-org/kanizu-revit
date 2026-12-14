using System;
using System.Collections.Generic;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>A 3D point in Revit internal model coordinates (feet).</summary>
public readonly struct LocalPoint3DFeet
{
    public LocalPoint3DFeet(double xFeet, double yFeet, double zFeet)
    {
        XFeet = xFeet;
        YFeet = yFeet;
        ZFeet = zFeet;
    }

    public double XFeet { get; }

    public double YFeet { get; }

    public double ZFeet { get; }

    public double Distance2DTo(LocalPoint3DFeet other)
    {
        double dx = XFeet - other.XFeet;
        double dy = YFeet - other.YFeet;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    public double Distance3DTo(LocalPoint3DFeet other)
    {
        double dx = XFeet - other.XFeet;
        double dy = YFeet - other.YFeet;
        double dz = ZFeet - other.ZFeet;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }
}

/// <summary>
/// Direct projected-grid to Revit internal local-feet coordinate transform for Handover v2 (P0-2).
/// <para>
/// Uses ONLY the inverse live shared-coordinate basis from <see cref="VerticalImportReferenceFrame"/>:
/// <code>
/// XYft     = frame.ToLocalFeet(E, N)
/// levelZft = frame.ToLocalElevationFeet(level.elevationTpM)
/// Zft      = levelZft + h / 0.3048  (or matched Level.ProjectElevation + h / 0.3048)
/// </code>
/// NEVER reprojects through WGS84 or ENU, never applies combined scale factor twice, never adds
/// meridian convergence twice, and preserves arbitrary nonzero survey-point XYZ offsets.
/// </para>
/// </summary>
public sealed class ProjectedHandoverTransform
{
    public const double FeetToMeters = VerticalImportReferenceFrame.FeetToMeters;
    public const double MetersToFeet = VerticalImportReferenceFrame.MetersToFeet;

    private readonly VerticalImportReferenceFrame _frame;

    public ProjectedHandoverTransform(VerticalImportReferenceFrame frame)
    {
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        ValidateFrame(frame);
    }

    public VerticalImportReferenceFrame Frame => _frame;

    public int ProjectEpsg => _frame.ProjectEpsg;

    /// <summary>
    /// Constructs a <see cref="ProjectedHandoverTransform"/> directly from a live sampled
    /// <c>ActiveProjectLocation.GetProjectPosition</c> Jacobian at an arbitrary anchor point
    /// (preserving nonzero SurveyPoint / ProjectBasePoint XYZ offsets and True North rotation).
    /// </summary>
    public static ProjectedHandoverTransform FromSampledProjectLocationBasis(
        int projectEpsg,
        double anchorLocalXFeet,
        double anchorLocalYFeet,
        double anchorLocalZFeet,
        double anchorEastWestFeet,
        double anchorNorthSouthFeet,
        double anchorElevationFeet,
        double plusXEastWestFeet,
        double plusXNorthSouthFeet,
        double plusYEastWestFeet,
        double plusYNorthSouthFeet)
    {
        if (!IsFinite(anchorLocalXFeet) || !IsFinite(anchorLocalYFeet) || !IsFinite(anchorLocalZFeet)
            || !IsFinite(anchorEastWestFeet) || !IsFinite(anchorNorthSouthFeet) || !IsFinite(anchorElevationFeet)
            || !IsFinite(plusXEastWestFeet) || !IsFinite(plusXNorthSouthFeet)
            || !IsFinite(plusYEastWestFeet) || !IsFinite(plusYNorthSouthFeet))
        {
            throw new InvalidOperationException("Sampled live shared-coordinate basis contains non-finite values.");
        }

        double localXToSharedEast = plusXEastWestFeet - anchorEastWestFeet;
        double localXToSharedNorth = plusXNorthSouthFeet - anchorNorthSouthFeet;
        double localYToSharedEast = plusYEastWestFeet - anchorEastWestFeet;
        double localYToSharedNorth = plusYNorthSouthFeet - anchorNorthSouthFeet;

        double determinant = (localXToSharedEast * localYToSharedNorth) - (localYToSharedEast * localXToSharedNorth);
        if (!IsFinite(determinant) || Math.Abs(determinant) < 1e-9d)
        {
            throw new InvalidOperationException(
                "Sampled live shared-coordinate Jacobian is singular and cannot be inverted.");
        }

        VerticalImportReferenceFrame frame = new()
        {
            ProjectEpsg = projectEpsg,
            AnchorEastingMeters = anchorEastWestFeet * FeetToMeters,
            AnchorNorthingMeters = anchorNorthSouthFeet * FeetToMeters,
            AnchorElevationMeters = anchorElevationFeet * FeetToMeters,
            AnchorXFeet = anchorLocalXFeet,
            AnchorYFeet = anchorLocalYFeet,
            AnchorZFeet = anchorLocalZFeet,
            SharedEastToLocalX = localYToSharedNorth / determinant,
            SharedEastToLocalY = -localXToSharedNorth / determinant,
            SharedNorthToLocalX = -localYToSharedEast / determinant,
            SharedNorthToLocalY = localXToSharedEast / determinant,
        };

        return new ProjectedHandoverTransform(frame);
    }

    public (double XFeet, double YFeet) ToLocalFeet(double eastingMeters, double northingMeters)
    {
        if (!IsFinite(eastingMeters) || !IsFinite(northingMeters))
        {
            throw new ArgumentException("Projected easting and northing must be finite.");
        }

        return _frame.ToLocalFeet(eastingMeters, northingMeters);
    }

    public VerticalImportPoint2D ToLocalPoint2D(double eastingMeters, double northingMeters)
    {
        (double xFeet, double yFeet) = ToLocalFeet(eastingMeters, northingMeters);
        return new VerticalImportPoint2D(eastingMeters, northingMeters, xFeet, yFeet);
    }

    public double ToLocalElevationFeet(double elevationTpMeters)
    {
        if (!IsFinite(elevationTpMeters))
        {
            throw new ArgumentException("Elevation must be finite.", nameof(elevationTpMeters));
        }

        return _frame.ToLocalElevationFeet(elevationTpMeters);
    }

    /// <summary>
    /// Transforms a projected v2 point <c>[E, N, h]</c> into Revit internal feet using the
    /// actual matched <c>Level.ProjectElevation</c> (in feet) as the level datum.
    /// </summary>
    public LocalPoint3DFeet ToLocalPoint3D(ProjectedPoint3D point, double matchedLevelProjectElevationFeet)
    {
        if (!IsFinite(matchedLevelProjectElevationFeet) || !IsFinite(point.HeightAboveLevelMeters))
        {
            throw new ArgumentException("Level elevation and relative height must be finite.");
        }

        (double xFeet, double yFeet) = ToLocalFeet(point.EastingMeters, point.NorthingMeters);
        double zFeet = matchedLevelProjectElevationFeet + (point.HeightAboveLevelMeters * MetersToFeet);
        return new LocalPoint3DFeet(xFeet, yFeet, zFeet);
    }

    /// <summary>
    /// Transforms a projected v2 point <c>[E, N, h]</c> into Revit internal feet using the
    /// level's T.P. elevation (<c>levelZft = frame.ToLocalElevationFeet(levelElevationTpMeters)</c>).
    /// </summary>
    public LocalPoint3DFeet ToLocalPoint3DFromLevelTp(ProjectedPoint3D point, double levelElevationTpMeters)
    {
        double levelZFeet = ToLocalElevationFeet(levelElevationTpMeters);
        return ToLocalPoint3D(point, levelZFeet);
    }

    public IReadOnlyList<LocalPoint3DFeet> ToLocalRing(
        IReadOnlyList<ProjectedPoint3D> ring,
        double matchedLevelProjectElevationFeet)
    {
        if (ring is null)
        {
            throw new ArgumentNullException(nameof(ring));
        }

        LocalPoint3DFeet[] result = new LocalPoint3DFeet[ring.Count];
        for (int i = 0; i < ring.Count; i++)
        {
            result[i] = ToLocalPoint3D(ring[i], matchedLevelProjectElevationFeet);
        }

        return Array.AsReadOnly(result);
    }

    public Vec2D SharedDirectionToLocalUnit(Vec2D sharedDirection)
    {
        return _frame.SharedDirectionToLocalUnit(sharedDirection);
    }

    /// <summary>
    /// Resolves a compass or cardinal facing token (e.g. <c>north</c>, <c>south</c>, <c>east</c>,
    /// <c>west</c>, <c>ne</c>, <c>nw</c>, <c>se</c>, <c>sw</c>) into a unit local-XY direction vector.
    /// </summary>
    public Vec2D? TryFacingTokenToLocalUnit(string? facingToken)
    {
        if (string.IsNullOrWhiteSpace(facingToken))
        {
            return null;
        }

        string norm = facingToken!.Trim().ToLowerInvariant();
        Vec2D shared;
        switch (norm)
        {
            case "n":
            case "north":
                shared = new Vec2D(0.0d, 1.0d);
                break;
            case "s":
            case "south":
                shared = new Vec2D(0.0d, -1.0d);
                break;
            case "e":
            case "east":
                shared = new Vec2D(1.0d, 0.0d);
                break;
            case "w":
            case "west":
                shared = new Vec2D(-1.0d, 0.0d);
                break;
            case "ne":
            case "northeast":
                shared = new Vec2D(1.0d, 1.0d).Normalized();
                break;
            case "nw":
            case "northwest":
                shared = new Vec2D(-1.0d, 1.0d).Normalized();
                break;
            case "se":
            case "southeast":
                shared = new Vec2D(1.0d, -1.0d).Normalized();
                break;
            case "sw":
            case "southwest":
                shared = new Vec2D(-1.0d, -1.0d).Normalized();
                break;
            default:
                return null;
        }

        return SharedDirectionToLocalUnit(shared);
    }

    private static void ValidateFrame(VerticalImportReferenceFrame frame)
    {
        if (!IsFinite(frame.AnchorEastingMeters)
            || !IsFinite(frame.AnchorNorthingMeters)
            || !IsFinite(frame.AnchorElevationMeters)
            || !IsFinite(frame.AnchorXFeet)
            || !IsFinite(frame.AnchorYFeet)
            || !IsFinite(frame.AnchorZFeet)
            || !IsFinite(frame.SharedEastToLocalX)
            || !IsFinite(frame.SharedEastToLocalY)
            || !IsFinite(frame.SharedNorthToLocalX)
            || !IsFinite(frame.SharedNorthToLocalY))
        {
            throw new InvalidOperationException("Reference frame for ProjectedHandoverTransform contains non-finite values.");
        }

        double det = (frame.SharedEastToLocalX * frame.SharedNorthToLocalY)
            - (frame.SharedEastToLocalY * frame.SharedNorthToLocalX);
        if (!IsFinite(det) || Math.Abs(det) < 1e-9d)
        {
            throw new InvalidOperationException("Reference frame for ProjectedHandoverTransform has a singular basis matrix.");
        }
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
}
