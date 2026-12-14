using System;
using System.Collections.Generic;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>A box standing on <see cref="BaseZFeet"/>, centered on <see cref="Center"/> with its length along <see cref="Axis"/>, in Revit local feet.</summary>
public readonly struct PlanBoxFeet
{
    public PlanBoxFeet(Vec2D center, double baseZFeet, Vec2D axis, double lengthFeet, double widthFeet, double heightFeet)
    {
        Center = center;
        BaseZFeet = baseZFeet;
        Axis = axis;
        LengthFeet = lengthFeet;
        WidthFeet = widthFeet;
        HeightFeet = heightFeet;
    }

    public Vec2D Center { get; }

    public double BaseZFeet { get; }

    /// <summary>Unit vector of the box length.</summary>
    public Vec2D Axis { get; }

    public double LengthFeet { get; }

    public double WidthFeet { get; }

    public double HeightFeet { get; }
}

/// <summary>Insertion point of a family instance and its rotation about +Z through that point, in Revit local feet.</summary>
public readonly struct FamilyPlacementFeet
{
    public FamilyPlacementFeet(Vec2D origin, double zFeet, double rotationRadians)
    {
        Origin = origin;
        ZFeet = zFeet;
        RotationRadians = rotationRadians;
    }

    public Vec2D Origin { get; }

    public double ZFeet { get; }

    public double RotationRadians { get; }
}

/// <summary>
/// A dimension a family type must declare as a type parameter before the executor places that type. A type that
/// does not declare the parameter matches only when <see cref="FeetWhenUndeclared"/> equals the requested value.
/// </summary>
public readonly struct RequiredTypeDimension
{
    public RequiredTypeDimension(string name, double feet, double? feetWhenUndeclared = null)
    {
        Name = name;
        Feet = feet;
        FeetWhenUndeclared = feetWhenUndeclared;
    }

    public string Name { get; }

    public double Feet { get; }

    public double? FeetWhenUndeclared { get; }
}

/// <summary>
/// Where the executor builds one linear fixture or escalator. <see cref="Box"/> is the exact source footprint and
/// the DirectShape geometry. <see cref="Family"/> is the instance placement for a Starter Kit family whose local
/// frame is known; it applies only to a type whose dimensions pass <see cref="TypeMatches"/>.
/// </summary>
public sealed class FixturePlacement
{
    internal FixturePlacement(PlanBoxFeet box, FamilyPlacementFeet? family, IReadOnlyList<RequiredTypeDimension> typeDimensions)
    {
        Box = box;
        Family = family;
        TypeDimensions = typeDimensions;
    }

    public PlanBoxFeet Box { get; }

    /// <summary>Null when the family's local frame is unknown, so no family type can be placed at the source geometry.</summary>
    public FamilyPlacementFeet? Family { get; }

    public IReadOnlyList<RequiredTypeDimension> TypeDimensions { get; }

    /// <summary>
    /// True when a family type, read through <paramref name="typeParameterFeet"/> (null for an undeclared parameter),
    /// builds the source geometry. Starter Kit families carry fixed geometry and type-bound dimensions, so the executor
    /// never resizes them; a type that does not match falls back to <see cref="Box"/>.
    /// </summary>
    public bool TypeMatches(Func<string, double?> typeParameterFeet)
    {
        if (Family is null)
        {
            return false;
        }

        return TypeDimensions.All(d =>
        {
            double? declared = typeParameterFeet(d.Name) ?? d.FeetWhenUndeclared;
            return declared.HasValue && Math.Abs(declared.Value - d.Feet) <= ProjectedHandoverV2Placement.TypeDimensionToleranceFeet;
        });
    }
}

/// <summary>
/// Pure placement rules for v2 gates, lockers, escalators and moving walkways. Starter Kit frames
/// (<c>standards/starter-kit/families/*.family.json</c>, coarse footprint box at origin):
/// <list type="bullet">
///   <item><c>KNZ_FIX_TicketGateBank</c>: footprint <c>X = [0, Width]</c> along the bank, <c>Y = [0, Depth]</c>.</item>
///   <item><c>KNZ_CIRC_Escalator</c> and <c>KNZ_CIRC_MovingWalkway</c>: footprint <c>X = [0, Width]</c>,
///   <c>Y = [0, Length]</c> climbing toward <c>+Y</c>, lower landing at <c>Y = 0</c>.</item>
/// </list>
/// <c>KNZ_FIX_LockerBank</c> is not in the kit, so its frame is unknown and lockers are always built as exact geometry.
/// </summary>
public static class ProjectedHandoverV2Placement
{
    public const double TypeDimensionToleranceFeet = 0.005d * ProjectedHandoverTransform.MetersToFeet;

    private const double MetersToFeet = ProjectedHandoverTransform.MetersToFeet;
    private const double MinEscalatorBoxHeightFeet = 1.0d * MetersToFeet;
    private const double EscalatorBoxHeadroomFeet = 1.0d * MetersToFeet;

    public static FixturePlacement Gate(LocalPoint3DFeet start, LocalPoint3DFeet end, double depthMeters, double heightMeters)
    {
        PlanBoxFeet box = SegmentBox(start, end, depthMeters * MetersToFeet, heightMeters * MetersToFeet);

        // Family +X runs along the bank and +Y to its left; the footprint corner sits at the origin.
        double rotation = VerticalImportCoordinateProjector.ComputeYawRadians(box.Axis);
        Vec2D localCenter = new(box.LengthFeet * 0.5d, box.WidthFeet * 0.5d);
        FamilyPlacementFeet family = new(box.Center - Rotate(localCenter, rotation), box.BaseZFeet, rotation);

        return new FixturePlacement(box, family, new[]
        {
            new RequiredTypeDimension("Width", box.LengthFeet),
            new RequiredTypeDimension("Depth", box.WidthFeet),
            new RequiredTypeDimension("Height", box.HeightFeet),
        });
    }

    public static FixturePlacement Locker(LocalPoint3DFeet start, LocalPoint3DFeet end, double depthMeters, double heightMeters) =>
        new(SegmentBox(start, end, depthMeters * MetersToFeet, heightMeters * MetersToFeet), null, Array.Empty<RequiredTypeDimension>());

    /// <summary>
    /// Places an escalator or moving walkway climbing from the lower path end to the higher one (the later end on a
    /// level path). <paramref name="upperBridgeMeters"/> extends the flat upper landing beyond the higher end; a type
    /// that does not declare <c>UpperBridgeLength</c> has none.
    /// </summary>
    public static FixturePlacement Escalator(
        LocalPoint3DFeet start,
        LocalPoint3DFeet end,
        double widthMeters,
        double? upperBridgeMeters)
    {
        (LocalPoint3DFeet low, LocalPoint3DFeet high) = end.ZFeet >= start.ZFeet ? (start, end) : (end, start);
        Vec2D lowXy = new(low.XFeet, low.YFeet);
        Vec2D highXy = new(high.XFeet, high.YFeet);
        Vec2D axis = (highXy - lowXy).Normalized();
        double runFeet = (highXy - lowXy).Length;
        double riseFeet = high.ZFeet - low.ZFeet;
        double bridgeFeet = Math.Max(0.0d, upperBridgeMeters ?? 0.0d) * MetersToFeet;
        double widthFeet = widthMeters * MetersToFeet;

        double lengthFeet = runFeet + bridgeFeet;
        PlanBoxFeet box = new(
            lowXy + (axis * (lengthFeet * 0.5d)),
            low.ZFeet,
            axis,
            lengthFeet,
            widthFeet,
            Math.Max(MinEscalatorBoxHeightFeet, riseFeet + EscalatorBoxHeadroomFeet));

        // Family +Y climbs along the axis and +X lies to its right; the lower-right corner of the run sits at the origin.
        double rotation = VerticalImportCoordinateProjector.ComputeFamilyRotationRadiansForLocalY(axis);
        Vec2D localLowCenter = new(widthFeet * 0.5d, 0.0d);
        FamilyPlacementFeet family = new(lowXy - Rotate(localLowCenter, rotation), low.ZFeet, rotation);

        return new FixturePlacement(box, family, new[]
        {
            new RequiredTypeDimension("Width", widthFeet),
            new RequiredTypeDimension("Length", runFeet),
            new RequiredTypeDimension("Rise", riseFeet, feetWhenUndeclared: 0.0d),
            new RequiredTypeDimension("UpperBridgeLength", bridgeFeet, feetWhenUndeclared: 0.0d),
        });
    }

    /// <summary>Rotates <paramref name="v"/> counterclockwise about the origin.</summary>
    public static Vec2D Rotate(Vec2D v, double radians)
    {
        double c = Math.Cos(radians);
        double s = Math.Sin(radians);
        return new Vec2D((c * v.X) - (s * v.Y), (s * v.X) + (c * v.Y));
    }

    private static PlanBoxFeet SegmentBox(LocalPoint3DFeet a, LocalPoint3DFeet b, double widthFeet, double heightFeet)
    {
        Vec2D aXy = new(a.XFeet, a.YFeet);
        Vec2D bXy = new(b.XFeet, b.YFeet);
        return new PlanBoxFeet(
            (aXy + bXy) * 0.5d,
            Math.Min(a.ZFeet, b.ZFeet),
            (bXy - aXy).Normalized(),
            (bXy - aXy).Length,
            widthFeet,
            heightFeet);
    }
}
