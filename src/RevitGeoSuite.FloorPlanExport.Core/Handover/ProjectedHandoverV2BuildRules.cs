using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>Side of an assembly flight, seen walking from <c>path[0]</c> to <c>path[1]</c>.</summary>
public enum AssemblyRailSide
{
    Left = 0,
    Right = 1,
}

/// <summary>One railing the executor builds along a flight side, in Revit local feet.</summary>
public sealed class AssemblyRailPath
{
    public AssemblyRailPath(string flightLabel, AssemblyRailSide side, double startXFeet, double startYFeet, double endXFeet, double endYFeet)
    {
        FlightLabel = flightLabel;
        Side = side;
        StartXFeet = startXFeet;
        StartYFeet = startYFeet;
        EndXFeet = endXFeet;
        EndYFeet = endYFeet;
    }

    public string FlightLabel { get; }

    public AssemblyRailSide Side { get; }

    /// <summary>Child binding key the executor records the railing under (<c>rail:&lt;label&gt;:left|right</c>).</summary>
    public string ChildKey => ChildKeyFor(FlightLabel, Side);

    public static string ChildKeyFor(string flightLabel, AssemblyRailSide side) =>
        $"rail:{flightLabel}:{(side == AssemblyRailSide.Left ? "left" : "right")}";

    public double StartXFeet { get; }

    public double StartYFeet { get; }

    public double EndXFeet { get; }

    public double EndYFeet { get; }
}

/// <summary>
/// Pure build rules the Revit executor applies to projected v2 elements, kept here so they are testable
/// without Revit: per-side flight railings and slab compound-layer thickness.
/// </summary>
public static class ProjectedHandoverV2BuildRules
{
    /// <summary>The sides a flight's <c>rails</c> entry turns on, left first.</summary>
    public static IReadOnlyList<AssemblyRailSide> EnabledRailSides(ProjectedAssemblyFlight flight)
    {
        List<AssemblyRailSide> sides = new(2);
        if (flight.RailLeftOn)
        {
            sides.Add(AssemblyRailSide.Left);
        }

        if (flight.RailRightOn)
        {
            sides.Add(AssemblyRailSide.Right);
        }

        return sides;
    }

    /// <summary>
    /// Railing paths for the sides a flight's <c>rails</c> entry turns on. Each path runs parallel to the
    /// flight centerline at half the flight width; left is the side to the left of the walking direction.
    /// </summary>
    public static IReadOnlyList<AssemblyRailPath> RailPaths(
        ProjectedAssemblyFlight flight,
        double startXFeet,
        double startYFeet,
        double endXFeet,
        double endYFeet,
        double widthFeet)
    {
        if (flight is null)
        {
            throw new ArgumentNullException(nameof(flight));
        }

        double dx = endXFeet - startXFeet;
        double dy = endYFeet - startYFeet;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length <= 0.0d || double.IsNaN(length) || double.IsInfinity(length))
        {
            throw new ArgumentException($"Flight '{flight.Label}' has a degenerate plan path.", nameof(flight));
        }

        // Left normal of the walking direction (rotate +90 degrees).
        double nx = -dy / length;
        double ny = dx / length;
        double half = widthFeet * 0.5d;

        return EnabledRailSides(flight)
            .Select(side =>
            {
                double sign = side == AssemblyRailSide.Left ? 1.0d : -1.0d;
                double ox = sign * nx * half;
                double oy = sign * ny * half;
                return new AssemblyRailPath(flight.Label, side, startXFeet + ox, startYFeet + oy, endXFeet + ox, endYFeet + oy);
            })
            .ToList();
    }

    /// <summary>
    /// Layer widths that give a floor compound structure the requested total thickness. The adjustable layer
    /// (structural or variable layer) absorbs the difference; when that would leave it thinner than
    /// <paramref name="minimumLayerFeet"/>, every layer scales proportionally instead.
    /// </summary>
    public static IReadOnlyList<double> ResizeLayersToThickness(
        IReadOnlyList<double> layerWidthsFeet,
        int adjustableLayerIndex,
        double targetThicknessFeet,
        double minimumLayerFeet)
    {
        if (layerWidthsFeet is null || layerWidthsFeet.Count == 0)
        {
            throw new ArgumentException("A compound structure needs at least one layer.", nameof(layerWidthsFeet));
        }

        if (!(targetThicknessFeet > 0.0d) || double.IsInfinity(targetThicknessFeet))
        {
            throw new ArgumentOutOfRangeException(nameof(targetThicknessFeet), "Target thickness must be finite and positive.");
        }

        double[] widths = layerWidthsFeet.ToArray();
        double total = widths.Sum();
        int adjustable = adjustableLayerIndex >= 0 && adjustableLayerIndex < widths.Length
            ? adjustableLayerIndex
            : Array.IndexOf(widths, widths.Max());

        double adjusted = widths[adjustable] + (targetThicknessFeet - total);
        if (adjusted >= minimumLayerFeet)
        {
            widths[adjustable] = adjusted;
            return widths;
        }

        double scale = targetThicknessFeet / total;
        for (int i = 0; i < widths.Length; i++)
        {
            widths[i] *= scale;
        }

        if (widths.Any(w => w > 0.0d && w < minimumLayerFeet))
        {
            throw new InvalidOperationException(
                $"Cannot reach a {targetThicknessFeet} ft floor with {widths.Length} layer(s): a layer would fall below the {minimumLayerFeet} ft minimum.");
        }

        return widths;
    }
}
