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
/// without Revit: per-side flight railings and compound-layer thickness for slabs and walls.
/// </summary>
public static class ProjectedHandoverV2BuildRules
{
    /// <summary>
    /// How far a cross-floor <c>F:&lt;ordinal&gt;</c> endpoint may sit from that floor's elevation. The Rust
    /// producer measures flight heights from the base floor's <c>z</c>, which levels share, so a correct endpoint
    /// matches to rounding.
    /// </summary>
    public const double AssemblyFloorEndpointToleranceMeters = 0.15d;

    /// <summary>
    /// Checks every <c>F:&lt;ordinal&gt;</c> endpoint of <paramref name="assembly"/> against its flight geometry
    /// and returns one message per inconsistent endpoint.
    /// <list type="bullet">
    ///   <item>The ordinal must name exactly one floor in <paramref name="floors"/>.</item>
    ///   <item>No other floor may be nearer the endpoint's height than the floor it names.</item>
    ///   <item>An endpoint on another floor must sit at that floor's elevation. An endpoint on the base floor
    ///   may sit above it: the producer writes same-floor steps as <c>F:&lt;base&gt;</c> at both ends.</item>
    /// </list>
    /// </summary>
    /// <param name="baseElevationMeters">Elevation of the assembly's base level, in the same datum as <paramref name="floors"/>.</param>
    /// <param name="floors">Every floor an endpoint can name: GIS ordinal and elevation in metres.</param>
    public static IReadOnlyList<string> CheckFloorEndpoints(
        ProjectedAssemblyElement assembly,
        double baseElevationMeters,
        IReadOnlyList<(int Ordinal, double ElevationMeters)> floors)
    {
        if (assembly is null)
        {
            throw new ArgumentNullException(nameof(assembly));
        }

        if (floors is null)
        {
            throw new ArgumentNullException(nameof(floors));
        }

        List<string> errors = new();
        foreach (ProjectedAssemblyFlight flight in assembly.Flights.Values)
        {
            foreach ((AssemblyFlightEndpoint endpoint, double heightMeters) in new[]
            {
                (flight.From, flight.Start.HeightAboveLevelMeters),
                (flight.To, flight.End.HeightAboveLevelMeters),
            })
            {
                if (endpoint.Kind != AssemblyEndpointKind.FloorOrdinal || !endpoint.FloorOrdinal.HasValue)
                {
                    continue;
                }

                int ordinal = endpoint.FloorOrdinal.Value;
                string where = $"Assembly '{assembly.SyncKey}' flight '{flight.Label}' endpoint '{endpoint.Raw}'";
                List<(int Ordinal, double ElevationMeters)> named = floors.Where(f => f.Ordinal == ordinal).ToList();
                if (named.Count != 1)
                {
                    errors.Add($"{where} names floor ordinal {ordinal}, which matches {named.Count} levels; exactly one is required.");
                    continue;
                }

                double endpointElevation = baseElevationMeters + heightMeters;
                double offFloor = Math.Abs(named[0].ElevationMeters - endpointElevation);
                (int Ordinal, double ElevationMeters)? nearer = floors
                    .Where(f => f.Ordinal != ordinal && Math.Abs(f.ElevationMeters - endpointElevation) < offFloor)
                    .OrderBy(f => Math.Abs(f.ElevationMeters - endpointElevation))
                    .Cast<(int Ordinal, double ElevationMeters)?>()
                    .FirstOrDefault();
                bool baseFloor = Math.Abs(named[0].ElevationMeters - baseElevationMeters) <= AssemblyFloorEndpointToleranceMeters;
                if (nearer.HasValue || (!baseFloor && offFloor > AssemblyFloorEndpointToleranceMeters))
                {
                    errors.Add(
                        $"{where} sits {Format(heightMeters)} m above the base level, at elevation {Format(endpointElevation)} m, "
                        + $"but floor {ordinal} is at {Format(named[0].ElevationMeters)} m"
                        + (nearer.HasValue ? $" and floor {nearer.Value.Ordinal} at {Format(nearer.Value.ElevationMeters)} m is nearer." : "."));
                }
            }
        }

        return errors;
    }

    private static string Format(double meters) => meters.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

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

    /// <summary>Allow up to 1 mm of rounding in a wall or floor's total thickness.</summary>
    public static bool MatchesThickness(double actualFeet, double requestedFeet) =>
        Math.Abs(actualFeet - requestedFeet) <= 0.001d * ProjectedHandoverTransform.MetersToFeet;

    /// <summary>
    /// Layer widths that give a compound structure the requested total thickness. The adjustable layer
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
                $"Cannot reach a thickness of {targetThicknessFeet} ft with {widths.Length} layer(s): a layer would fall below the {minimumLayerFeet} ft minimum.");
        }

        return widths;
    }
}
