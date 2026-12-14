using System;
using System.Globalization;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>
/// A rectangular cut through a straight wall, in Revit internal feet: <see cref="Start"/> is the bottom corner and
/// <see cref="End"/> the top corner, both on the wall's location line, <see cref="Along"/> the wall's unit direction.
/// </summary>
public sealed class WallCutRect
{
    public WallCutRect(LocalPoint3DFeet start, LocalPoint3DFeet end, Vec2D along)
    {
        Start = start;
        End = end;
        Along = along;
    }

    public LocalPoint3DFeet Start { get; }

    public LocalPoint3DFeet End { get; }

    public Vec2D Along { get; }
}

/// <summary>The cut a hosted opening makes in its wall, or why the wall cannot take it.</summary>
public sealed class WallCutPlan
{
    private WallCutPlan(WallCutRect? rect, string? error)
    {
        Rect = rect;
        Error = error;
    }

    public WallCutRect? Rect { get; }

    public string? Error { get; }

    internal static WallCutPlan Of(WallCutRect rect) => new(rect, null);

    internal static WallCutPlan Fail(string error) => new(null, error);
}

/// <summary>
/// Plans and checks the rectangular wall cut that stands in for a hosted opening when no door type builds its size.
/// The cut is centred on the opening point projected onto the wall's location line, spans the requested width along
/// the wall and runs from the sill to the sill plus the requested height; it must lie inside the wall.
/// </summary>
public static class ProjectedHandoverV2WallCut
{
    private const double Tolerance = ProjectedHandoverV2Placement.TypeDimensionToleranceFeet;

    public static WallCutPlan Plan(
        LocalPoint3DFeet wallStart,
        LocalPoint3DFeet wallEnd,
        double wallBottomFeet,
        double wallTopFeet,
        LocalPoint3DFeet sillCenter,
        double widthFeet,
        double heightFeet,
        double maxOffsetFeet)
    {
        if (!(widthFeet > Tolerance) || !(heightFeet > Tolerance) || double.IsInfinity(widthFeet) || double.IsInfinity(heightFeet))
        {
            return WallCutPlan.Fail($"size {Meters(widthFeet)} x {Meters(heightFeet)} m is not a valid opening size");
        }

        Vec2D axis = new(wallEnd.XFeet - wallStart.XFeet, wallEnd.YFeet - wallStart.YFeet);
        double length = axis.Length;
        if (!(length > Tolerance))
        {
            return WallCutPlan.Fail("the host wall has no length");
        }

        Vec2D along = axis * (1.0d / length);
        Vec2D toCenter = new(sillCenter.XFeet - wallStart.XFeet, sillCenter.YFeet - wallStart.YFeet);
        double offset = Math.Abs(Vec2D.Cross(along, toCenter));
        if (offset > maxOffsetFeet)
        {
            return WallCutPlan.Fail($"the opening point lies {Meters(offset)} m from host wall's location line");
        }

        double center = Vec2D.Dot(along, toCenter);
        double half = widthFeet * 0.5d;
        if (center - half < -Tolerance || center + half > length + Tolerance)
        {
            return WallCutPlan.Fail(
                $"a {Meters(widthFeet)} m cut centred {Meters(center)} m along the wall does not fit its {Meters(length)} m length");
        }

        double bottom = sillCenter.ZFeet;
        double top = bottom + heightFeet;
        if (bottom < wallBottomFeet - Tolerance || top > wallTopFeet + Tolerance)
        {
            return WallCutPlan.Fail(
                $"the cut from {Meters(bottom)} to {Meters(top)} m leaves the wall height {Meters(wallBottomFeet)} to {Meters(wallTopFeet)} m");
        }

        Vec2D a = new Vec2D(wallStart.XFeet, wallStart.YFeet) + (along * (center - half));
        Vec2D b = new Vec2D(wallStart.XFeet, wallStart.YFeet) + (along * (center + half));
        return WallCutPlan.Of(new WallCutRect(
            new LocalPoint3DFeet(a.X, a.Y, bottom),
            new LocalPoint3DFeet(b.X, b.Y, top),
            along));
    }

    /// <summary>Null when the cut Revit built, given by two opposite corners, is the planned one.</summary>
    public static string? Verify(WallCutRect planned, LocalPoint3DFeet cornerA, LocalPoint3DFeet cornerB)
    {
        (double plannedLow, double plannedHigh) = AlongRange(planned, planned.Start, planned.End);
        (double builtLow, double builtHigh) = AlongRange(planned, cornerA, cornerB);
        double plannedWidth = plannedHigh - plannedLow;
        double plannedHeight = planned.End.ZFeet - planned.Start.ZFeet;
        double builtWidth = builtHigh - builtLow;
        double builtBottom = Math.Min(cornerA.ZFeet, cornerB.ZFeet);
        double builtHeight = Math.Abs(cornerA.ZFeet - cornerB.ZFeet);

        if (Math.Abs(builtWidth - plannedWidth) > Tolerance || Math.Abs(builtHeight - plannedHeight) > Tolerance)
        {
            return $"Revit cut {Meters(builtWidth)} x {Meters(builtHeight)} m instead of {Meters(plannedWidth)} x {Meters(plannedHeight)} m";
        }

        double shift = ((builtLow + builtHigh) - (plannedLow + plannedHigh)) * 0.5d;
        if (Math.Abs(shift) > Tolerance)
        {
            return $"Revit moved the cut centre {Meters(shift)} m along the wall";
        }

        if (Math.Abs(builtBottom - planned.Start.ZFeet) > Tolerance)
        {
            return $"Revit put the sill at {Meters(builtBottom)} m instead of {Meters(planned.Start.ZFeet)} m";
        }

        return null;
    }

    private static (double Low, double High) AlongRange(WallCutRect planned, LocalPoint3DFeet a, LocalPoint3DFeet b)
    {
        double sa = Vec2D.Dot(planned.Along, new Vec2D(a.XFeet, a.YFeet));
        double sb = Vec2D.Dot(planned.Along, new Vec2D(b.XFeet, b.YFeet));
        return (Math.Min(sa, sb), Math.Max(sa, sb));
    }

    private static string Meters(double feet) =>
        (feet / ProjectedHandoverTransform.MetersToFeet).ToString("0.###", CultureInfo.InvariantCulture);
}
