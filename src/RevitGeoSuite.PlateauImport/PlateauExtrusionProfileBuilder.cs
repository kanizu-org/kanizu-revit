using System;
using System.Collections.Generic;
using System.Linq;
using NetTopologySuite.Geometries;

namespace RevitGeoSuite.PlateauImport;

internal sealed class PlateauExtrusionProfile
{
    public PlateauExtrusionProfile(
        IReadOnlyList<(double XFeet, double YFeet)> outerRingFeet,
        IReadOnlyList<IReadOnlyList<(double XFeet, double YFeet)>> interiorRingsFeet)
    {
        OuterRingFeet = outerRingFeet ?? throw new ArgumentNullException(nameof(outerRingFeet));
        InteriorRingsFeet = interiorRingsFeet ?? Array.Empty<IReadOnlyList<(double XFeet, double YFeet)>>();
    }

    public IReadOnlyList<(double XFeet, double YFeet)> OuterRingFeet { get; }

    public IReadOnlyList<IReadOnlyList<(double XFeet, double YFeet)>> InteriorRingsFeet { get; }
}

internal static class PlateauExtrusionProfileBuilder
{
    public static bool TryBuildProfile(
        ContextShapePlan shapePlan,
        PlateauFootprintSanitizer footprintSanitizer,
        double minSegmentLengthFeet,
        ICollection<string>? warnings,
        string? featureLabel,
        out PlateauExtrusionProfile? profile)
    {
        if (shapePlan is null) throw new ArgumentNullException(nameof(shapePlan));
        if (footprintSanitizer is null) throw new ArgumentNullException(nameof(footprintSanitizer));

        profile = null;
        IReadOnlyCollection<(double XFeet, double YFeet)> sanitizedOuterCollection =
            footprintSanitizer.Sanitize(shapePlan.FootprintPointsFeet, minSegmentLengthFeet);
        if (sanitizedOuterCollection.Count < 3)
        {
            return false;
        }

        (double XFeet, double YFeet)[] outerRing = EnsureOrientation(sanitizedOuterCollection.ToArray(), counterClockwise: true);
        IReadOnlyCollection<IReadOnlyCollection<(double XFeet, double YFeet)>> rawInteriorRings =
            shapePlan.InteriorFootprintRingsFeet ?? Array.Empty<IReadOnlyCollection<(double XFeet, double YFeet)>>();
        if (rawInteriorRings.Count == 0)
        {
            profile = new PlateauExtrusionProfile(outerRing, Array.Empty<IReadOnlyList<(double XFeet, double YFeet)>>());
            return true;
        }

        GeometryFactory geometryFactory = new GeometryFactory();
        Polygon? outerPolygon = TryBuildSimplePolygon(geometryFactory, outerRing);
        if (outerPolygon is null)
        {
            warnings?.Add($"Skipped interior loop(s) for {featureLabel ?? shapePlan.SourceFeatureId} because the outer footprint could not be validated as a simple polygon.");
            profile = new PlateauExtrusionProfile(outerRing, Array.Empty<IReadOnlyList<(double XFeet, double YFeet)>>());
            return true;
        }

        double minAreaSquareFeet = minSegmentLengthFeet * minSegmentLengthFeet;
        List<Polygon> acceptedHolePolygons = new List<Polygon>(rawInteriorRings.Count);
        List<IReadOnlyList<(double XFeet, double YFeet)>> acceptedInteriorRings =
            new List<IReadOnlyList<(double XFeet, double YFeet)>>(rawInteriorRings.Count);
        int skippedInteriorCount = 0;

        foreach (IReadOnlyCollection<(double XFeet, double YFeet)> rawInner in rawInteriorRings)
        {
            if (rawInner is null || rawInner.Count < 3)
            {
                skippedInteriorCount++;
                continue;
            }

            IReadOnlyCollection<(double XFeet, double YFeet)> sanitizedInnerCollection =
                footprintSanitizer.Sanitize(rawInner, minSegmentLengthFeet);
            if (sanitizedInnerCollection.Count < 3)
            {
                skippedInteriorCount++;
                continue;
            }

            (double XFeet, double YFeet)[] innerRing = EnsureOrientation(sanitizedInnerCollection.ToArray(), counterClockwise: false);
            Polygon? innerPolygon = TryBuildSimplePolygon(geometryFactory, innerRing);
            if (innerPolygon is null
                || innerPolygon.Area <= minAreaSquareFeet
                || !IsStrictlyInsideWithClearance(outerPolygon, innerPolygon, minSegmentLengthFeet)
                || !IsDisjointFromAcceptedHoles(acceptedHolePolygons, innerPolygon, minSegmentLengthFeet))
            {
                skippedInteriorCount++;
                continue;
            }

            acceptedHolePolygons.Add(innerPolygon);
            acceptedInteriorRings.Add(innerRing);
        }

        if (skippedInteriorCount > 0 && warnings is not null)
        {
            warnings.Add($"Skipped {skippedInteriorCount} invalid or degenerate interior loop(s) for {featureLabel ?? shapePlan.SourceFeatureId}.");
        }

        profile = new PlateauExtrusionProfile(outerRing, acceptedInteriorRings);
        return true;
    }

    private static Polygon? TryBuildSimplePolygon(
        GeometryFactory geometryFactory,
        IReadOnlyList<(double XFeet, double YFeet)> ringPoints)
    {
        try
        {
            LinearRing? linearRing = PlateauPolygonHelpers.CreateLinearRing(geometryFactory, ringPoints);
            if (linearRing is null || !linearRing.IsSimple)
            {
                return null;
            }

            Polygon polygon = geometryFactory.CreatePolygon(linearRing);
            return polygon.IsValid && !polygon.IsEmpty ? polygon : null;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException || ex is InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsStrictlyInsideWithClearance(Polygon outerPolygon, Polygon innerPolygon, double minClearanceFeet)
    {
        try
        {
            return outerPolygon.Contains(innerPolygon)
                && outerPolygon.Boundary.Distance(innerPolygon.Boundary) > minClearanceFeet;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException || ex is InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsDisjointFromAcceptedHoles(
        IReadOnlyList<Polygon> acceptedHoles,
        Polygon candidateHole,
        double minClearanceFeet)
    {
        try
        {
            for (int index = 0; index < acceptedHoles.Count; index++)
            {
                Polygon existing = acceptedHoles[index];
                if (!existing.Disjoint(candidateHole) || existing.Distance(candidateHole) <= minClearanceFeet)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is TopologyException || ex is InvalidOperationException)
        {
            return false;
        }
    }

    private static (double XFeet, double YFeet)[] EnsureOrientation(
        (double XFeet, double YFeet)[] points,
        bool counterClockwise)
    {
        bool isCounterClockwise = ComputeSignedArea(points) > 0d;
        if (isCounterClockwise == counterClockwise)
        {
            return points;
        }

        Array.Reverse(points);
        return points;
    }

    internal static double ComputeSignedArea(IReadOnlyList<(double XFeet, double YFeet)> points)
    {
        double areaTwice = 0d;
        for (int index = 0; index < points.Count; index++)
        {
            (double XFeet, double YFeet) current = points[index];
            (double XFeet, double YFeet) next = points[(index + 1) % points.Count];
            areaTwice += (current.XFeet * next.YFeet) - (next.XFeet * current.YFeet);
        }

        return areaTwice * 0.5d;
    }
}
