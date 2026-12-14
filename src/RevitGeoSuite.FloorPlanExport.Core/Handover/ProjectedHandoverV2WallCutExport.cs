using System;
using System.Collections.Generic;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>The plan line of a hosted wall cut: its width along the wall, at the bottom of the cut, in Revit feet.</summary>
public sealed class WallCutCenterline
{
    public WallCutCenterline(LocalPoint3DFeet start, LocalPoint3DFeet end)
    {
        Start = start;
        End = end;
    }

    public LocalPoint3DFeet Start { get; }

    public LocalPoint3DFeet End { get; }
}

/// <summary>
/// Decides which rectangular wall cuts the GIS export treats as openings, and where. A v2 handover sync builds such a
/// cut (build mode <c>HostedWallCut</c>) for a hosted opening that no door type can build, and stamps it with its owner
/// and sync key. Only those cuts are openings; any other wall cut is a plain hole and stays out of the export.
/// </summary>
public static class ProjectedHandoverV2WallCutExport
{
    /// <summary>The source label of a wall cut feature, named after the build mode that made it.</summary>
    public const string SourceLabel = "HostedWallCut";

    private const double MinimumWidthFeet = ProjectedHandoverV2Placement.TypeDimensionToleranceFeet;

    /// <summary>How far, in feet, the level of a linked cut's wall may sit from the exported level.</summary>
    private const double LevelToleranceFeet = 1.0d;

    /// <summary>True when the ownership stamp says a v2 handover sync made the cut for an opening.</summary>
    public static bool IsKanizuWallCut(string? ownerApplicationId, string? linkKey) =>
        !string.IsNullOrWhiteSpace(linkKey)
        && (string.Equals(ownerApplicationId, ProjectedHandoverV2Planner.ShellOwnerApplicationId, StringComparison.Ordinal)
            || string.Equals(ownerApplicationId, ProjectedHandoverV2Planner.VerticalOwnerApplicationId, StringComparison.Ordinal));

    /// <summary>
    /// The plan line of a cut given by two opposite corners of its rectangle, as Revit's <c>BoundaryRect</c> lists them.
    /// The line joins the corners' plan positions at the bottom of the cut, lower X (then lower Y) first, so the same
    /// cut always gives the same line. Null when the cut has no width in plan.
    /// </summary>
    public static WallCutCenterline? Centerline(LocalPoint3DFeet cornerA, LocalPoint3DFeet cornerB)
    {
        double dx = cornerB.XFeet - cornerA.XFeet;
        double dy = cornerB.YFeet - cornerA.YFeet;
        double width = Math.Sqrt((dx * dx) + (dy * dy));
        if (!(width > MinimumWidthFeet) || double.IsInfinity(width) || double.IsNaN(cornerA.ZFeet) || double.IsNaN(cornerB.ZFeet))
        {
            return null;
        }

        double bottom = Math.Min(cornerA.ZFeet, cornerB.ZFeet);
        bool aFirst = cornerA.XFeet < cornerB.XFeet || (cornerA.XFeet == cornerB.XFeet && cornerA.YFeet <= cornerB.YFeet);
        LocalPoint3DFeet first = aFirst ? cornerA : cornerB;
        LocalPoint3DFeet second = aFirst ? cornerB : cornerA;
        return new WallCutCenterline(
            new LocalPoint3DFeet(first.XFeet, first.YFeet, bottom),
            new LocalPoint3DFeet(second.XFeet, second.YFeet, bottom));
    }

    /// <summary>True when a linked cut's wall stands on the exported level, both elevations in host feet.</summary>
    public static bool IsOnLevel(double wallLevelElevationFeet, double exportLevelElevationFeet) =>
        Math.Abs(wallLevelElevationFeet - exportLevelElevationFeet) <= LevelToleranceFeet;

    /// <summary>
    /// The cuts to export, each element once and in element order. Only an emitted door from the same owner and
    /// with the same sync key takes precedence over a cut.
    /// </summary>
    public static IReadOnlyList<T> Select<T>(
        IEnumerable<T> cuts,
        Func<T, long> elementId,
        Func<T, (string Owner, string Key)?> identity,
        ISet<(string Owner, string Key)> emittedDoors)
    {
        SortedDictionary<long, T> chosen = new();
        foreach (T cut in cuts)
        {
            if (emittedDoors.Count > 0 && identity(cut) is { } key && emittedDoors.Contains(key))
            {
                continue;
            }

            long id = elementId(cut);
            if (!chosen.ContainsKey(id))
            {
                chosen.Add(id, cut);
            }
        }

        return new List<T>(chosen.Values);
    }
}
