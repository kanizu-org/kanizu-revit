using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>Configurable filtering options for lightweight 3D surrounding PLATEAU buildings (<c>KNZ_Ref_ContextBuildings_3D</c>).</summary>
public sealed class ContextBuildingsPlanOptions
{
    public const double DefaultMaxRadiusMeters = 250.0d;
    public const double DefaultMinFootprintAreaSqMeters = 16.0d;
    public const double DefaultMinHeightMeters = 0.5d;
    public const int DefaultMaxBuildings = 300;

    public bool Enabled { get; set; } = true;

    public double MaxRadiusMeters { get; set; } = DefaultMaxRadiusMeters;

    public double MinFootprintAreaSqMeters { get; set; } = DefaultMinFootprintAreaSqMeters;

    public double MinHeightMeters { get; set; } = DefaultMinHeightMeters;

    public int MaxBuildings { get; set; } = DefaultMaxBuildings;
}

/// <summary>Planned action for the single toggleable 3D surrounding context buildings <c>DirectShape</c>.</summary>
public enum BootstrapContextBuildingsAction
{
    Create = 0,
    ReplaceExisting = 1,
    SkipDisabled = 2,
    SkipEmpty = 3,
}

/// <summary>One flat-roof LOD1 prism extrusion planned from a <c>KNZ_SITE_BUILDING</c> polygon feature.</summary>
public sealed class BootstrapContextBuildingPrism
{
    public BootstrapContextBuildingPrism(
        string sourceId,
        string? name,
        IReadOnlyList<(double X, double Y)> exteriorRingMetres,
        IReadOnlyList<IReadOnlyList<(double X, double Y)>> interiorRingsMetres,
        double baseElevationTpMeters,
        double heightMeters,
        double footprintAreaSqMeters,
        double distanceFromAnchorMeters)
    {
        SourceId = sourceId ?? string.Empty;
        Name = name;
        ExteriorRingMetres = exteriorRingMetres ?? throw new ArgumentNullException(nameof(exteriorRingMetres));
        InteriorRingsMetres = interiorRingsMetres ?? Array.Empty<IReadOnlyList<(double X, double Y)>>();
        BaseElevationTpMeters = baseElevationTpMeters;
        HeightMeters = heightMeters;
        FootprintAreaSqMeters = footprintAreaSqMeters;
        DistanceFromAnchorMeters = distanceFromAnchorMeters;
    }

    public string SourceId { get; }

    public string? Name { get; }

    public IReadOnlyList<(double X, double Y)> ExteriorRingMetres { get; }

    public IReadOnlyList<IReadOnlyList<(double X, double Y)>> InteriorRingsMetres { get; }

    public double BaseElevationTpMeters { get; }

    public double HeightMeters { get; }

    public double FootprintAreaSqMeters { get; }

    public double DistanceFromAnchorMeters { get; }
}

/// <summary>Deterministic plan for materializing or replacing the single <c>KNZ_Ref_ContextBuildings_3D</c> LOD1 DirectShape.</summary>
public sealed class BootstrapContextBuildingsPlan
{
    public BootstrapContextBuildingsPlan(
        BootstrapContextBuildingsAction action,
        long? existingElementId,
        IReadOnlyList<BootstrapContextBuildingPrism> buildings,
        int totalBuildingFeaturesSeen,
        int skippedMissingOrLowHeightCount,
        int skippedTooSmallAreaCount,
        int skippedOutsideRadiusCount,
        int skippedByCapCount,
        IReadOnlyList<string> warnings)
    {
        Action = action;
        ExistingElementId = existingElementId;
        Buildings = buildings ?? Array.Empty<BootstrapContextBuildingPrism>();
        TotalBuildingFeaturesSeen = totalBuildingFeaturesSeen;
        SkippedMissingOrLowHeightCount = skippedMissingOrLowHeightCount;
        SkippedTooSmallAreaCount = skippedTooSmallAreaCount;
        SkippedOutsideRadiusCount = skippedOutsideRadiusCount;
        SkippedByCapCount = skippedByCapCount;
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string ElementName => KanizuBootstrapContract.ContextBuildingsElementName;

    public string ApplicationId => KanizuBootstrapContract.ContextBuildingsApplicationId;

    public string MaterialName => KanizuBootstrapContract.ContextBuildingsMaterialName;

    public BootstrapContextBuildingsAction Action { get; }

    public long? ExistingElementId { get; }

    public IReadOnlyList<BootstrapContextBuildingPrism> Buildings { get; }

    public int TotalBuildingFeaturesSeen { get; }

    public int SkippedMissingOrLowHeightCount { get; }

    public int SkippedTooSmallAreaCount { get; }

    public int SkippedOutsideRadiusCount { get; }

    public int SkippedByCapCount { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>
/// Pure-C# planner that extracts lightweight LOD1 flat-roof building prisms from
/// <c>KNZ_SITE_BUILDING</c> features in <c>site-map/site-map.geojson</c>, applying height,
/// minimum-area, anchor-radius, and nearest-first building-cap filters so Revit stays snappy.
/// </summary>
public static class KanizuBootstrapContextBuildingsPlanner
{
    /// <summary>Reads <paramref name="siteMapGeoJsonPath"/> from disk and builds a <see cref="BootstrapContextBuildingsPlan"/>.</summary>
    public static BootstrapContextBuildingsPlan PlanFromGeoJsonFile(
        string siteMapGeoJsonPath,
        double anchorEastingMeters,
        double anchorNorthingMeters,
        double fallbackBaseElevationTpMeters,
        ContextBuildingsPlanOptions? options = null,
        long? existingElementId = null)
    {
        ContextBuildingsPlanOptions effective = options ?? new ContextBuildingsPlanOptions();
        if (!effective.Enabled)
        {
            return CreateEmptyPlan(BootstrapContextBuildingsAction.SkipDisabled, existingElementId);
        }

        if (string.IsNullOrWhiteSpace(siteMapGeoJsonPath) || !BootstrapInputSnapshot.FileExists(siteMapGeoJsonPath))
        {
            return CreateEmptyPlan(BootstrapContextBuildingsAction.SkipEmpty, existingElementId);
        }

        string json = BootstrapInputSnapshot.ReadAllText(siteMapGeoJsonPath);
        return PlanFromGeoJson(
            json,
            anchorEastingMeters,
            anchorNorthingMeters,
            fallbackBaseElevationTpMeters,
            effective,
            existingElementId);
    }

    /// <summary>Plans LOD1 surrounding context building prisms from projected-meter <c>site-map.geojson</c> content.</summary>
    public static BootstrapContextBuildingsPlan PlanFromGeoJson(
        string? siteMapGeoJsonContent,
        double anchorEastingMeters,
        double anchorNorthingMeters,
        double fallbackBaseElevationTpMeters,
        ContextBuildingsPlanOptions? options = null,
        long? existingElementId = null)
    {
        ContextBuildingsPlanOptions effective = options ?? new ContextBuildingsPlanOptions();
        if (!effective.Enabled)
        {
            return CreateEmptyPlan(BootstrapContextBuildingsAction.SkipDisabled, existingElementId);
        }

        if (string.IsNullOrWhiteSpace(siteMapGeoJsonContent))
        {
            return CreateEmptyPlan(BootstrapContextBuildingsAction.SkipEmpty, existingElementId);
        }

        JObject root;
        try
        {
            root = JObject.Parse(siteMapGeoJsonContent!);
        }
        catch (JsonException ex)
        {
            return new BootstrapContextBuildingsPlan(
                BootstrapContextBuildingsAction.SkipEmpty,
                existingElementId,
                Array.Empty<BootstrapContextBuildingPrism>(),
                0,
                0,
                0,
                0,
                0,
                new[] { $"Could not parse site-map GeoJSON for 3D context buildings: {ex.Message}" });
        }

        double maxRadius = KanizuBootstrapManifestLoader.IsFinite(effective.MaxRadiusMeters) && effective.MaxRadiusMeters > 0.0d
            ? effective.MaxRadiusMeters
            : ContextBuildingsPlanOptions.DefaultMaxRadiusMeters;
        double minArea = KanizuBootstrapManifestLoader.IsFinite(effective.MinFootprintAreaSqMeters) && effective.MinFootprintAreaSqMeters >= 0.0d
            ? effective.MinFootprintAreaSqMeters
            : ContextBuildingsPlanOptions.DefaultMinFootprintAreaSqMeters;
        double minHeight = KanizuBootstrapManifestLoader.IsFinite(effective.MinHeightMeters) && effective.MinHeightMeters >= 0.0d
            ? effective.MinHeightMeters
            : ContextBuildingsPlanOptions.DefaultMinHeightMeters;
        int maxBuildings = effective.MaxBuildings > 0
            ? effective.MaxBuildings
            : ContextBuildingsPlanOptions.DefaultMaxBuildings;

        List<BootstrapContextBuildingPrism> candidates = new();
        List<string> warnings = new();
        int totalSeen = 0;
        int skippedHeight = 0;
        int skippedArea = 0;
        int skippedRadius = 0;

        int featureIndex = 0;
        foreach (JObject feature in KanizuBootstrapDxfPlanner.EnumerateFeatures(root))
        {
            featureIndex++;
            JObject? properties = feature["properties"] as JObject;
            string? rawLayer = properties?.Value<string>("layer");
            if (!string.Equals(rawLayer?.Trim(), KanizuBootstrapContract.SiteBuildingLayerName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            JObject? geometry = feature["geometry"] as JObject;
            if (geometry is null)
            {
                continue;
            }

            string? geomType = geometry.Value<string>("type");
            bool isPolygon = string.Equals(geomType, "Polygon", StringComparison.OrdinalIgnoreCase);
            bool isMultiPolygon = string.Equals(geomType, "MultiPolygon", StringComparison.OrdinalIgnoreCase);
            if (!isPolygon && !isMultiPolygon)
            {
                continue;
            }

            totalSeen++;

            if (!KanizuBootstrapDxfPlanner.TryReadFiniteDouble(properties?["heightM"], out double heightM)
                || heightM <= minHeight)
            {
                skippedHeight++;
                continue;
            }

            double baseZTpM = KanizuBootstrapDxfPlanner.TryReadFiniteDouble(properties?["baseZTpM"], out double explicitBaseZ)
                ? explicitBaseZ
                : fallbackBaseElevationTpMeters;

            string baseId = properties?.Value<string>("featureId")
                ?? properties?.Value<string>("id")
                ?? feature["id"]?.ToString()
                ?? $"bldg-{featureIndex}";
            string? name = properties?.Value<string>("name");

            if (isPolygon && geometry["coordinates"] is JArray singleRings)
            {
                TryAddPolygonCandidate(
                    singleRings,
                    baseId,
                    name,
                    baseZTpM,
                    heightM,
                    anchorEastingMeters,
                    anchorNorthingMeters,
                    minArea,
                    maxRadius,
                    candidates,
                    ref skippedArea,
                    ref skippedRadius);
            }
            else if (isMultiPolygon && geometry["coordinates"] is JArray multiPolygons)
            {
                int partIndex = 0;
                foreach (JToken polyToken in multiPolygons)
                {
                    partIndex++;
                    if (polyToken is JArray partRings)
                    {
                        TryAddPolygonCandidate(
                            partRings,
                            $"{baseId}#{partIndex}",
                            name,
                            baseZTpM,
                            heightM,
                            anchorEastingMeters,
                            anchorNorthingMeters,
                            minArea,
                            maxRadius,
                            candidates,
                            ref skippedArea,
                            ref skippedRadius);
                    }
                }
            }
        }

        List<BootstrapContextBuildingPrism> ordered = candidates
            .OrderBy(b => b.DistanceFromAnchorMeters)
            .ThenBy(b => b.SourceId, StringComparer.Ordinal)
            .ToList();

        int skippedByCap = 0;
        if (ordered.Count > maxBuildings)
        {
            skippedByCap = ordered.Count - maxBuildings;
            ordered = ordered.Take(maxBuildings).ToList();
        }

        BootstrapContextBuildingsAction action;
        if (ordered.Count == 0)
        {
            action = BootstrapContextBuildingsAction.SkipEmpty;
        }
        else if (existingElementId.HasValue && existingElementId.Value > 0)
        {
            action = BootstrapContextBuildingsAction.ReplaceExisting;
        }
        else
        {
            action = BootstrapContextBuildingsAction.Create;
        }

        return new BootstrapContextBuildingsPlan(
            action,
            existingElementId,
            Array.AsReadOnly(ordered.ToArray()),
            totalSeen,
            skippedHeight,
            skippedArea,
            skippedRadius,
            skippedByCap,
            Array.AsReadOnly(warnings.ToArray()));
    }

    private static void TryAddPolygonCandidate(
        JArray rings,
        string sourceId,
        string? name,
        double baseZTpM,
        double heightM,
        double anchorEastingMeters,
        double anchorNorthingMeters,
        double minAreaSqMeters,
        double maxRadiusMeters,
        List<BootstrapContextBuildingPrism> candidates,
        ref int skippedArea,
        ref int skippedRadius)
    {
        if (rings.Count == 0 || rings[0] is not JArray exteriorArray)
        {
            return;
        }

        List<(double X, double Y)> exterior = KanizuBootstrapDxfPlanner.ReadVertices(exteriorArray, isRing: true);
        if (exterior.Count < 3)
        {
            return;
        }

        double exteriorArea = Math.Abs(ComputeSignedArea(exterior));
        List<IReadOnlyList<(double X, double Y)>> holes = new();
        double holeAreaSum = 0.0d;
        for (int index = 1; index < rings.Count; index++)
        {
            if (rings[index] is not JArray holeArray)
            {
                continue;
            }

            List<(double X, double Y)> hole = KanizuBootstrapDxfPlanner.ReadVertices(holeArray, isRing: true);
            if (hole.Count >= 3)
            {
                double holeArea = Math.Abs(ComputeSignedArea(hole));
                if (holeArea > 1e-6d)
                {
                    holes.Add(hole);
                    holeAreaSum += holeArea;
                }
            }
        }

        double netArea = Math.Max(0.0d, exteriorArea - holeAreaSum);
        if (netArea < minAreaSqMeters)
        {
            skippedArea++;
            return;
        }

        (double cx, double cy) = ComputeCentroid(exterior);
        double dx = cx - anchorEastingMeters;
        double dy = cy - anchorNorthingMeters;
        double distanceMeters = Math.Sqrt((dx * dx) + (dy * dy));
        if (distanceMeters > maxRadiusMeters)
        {
            skippedRadius++;
            return;
        }

        candidates.Add(new BootstrapContextBuildingPrism(
            sourceId,
            name,
            exterior,
            holes,
            baseZTpM,
            heightM,
            netArea,
            distanceMeters));
    }

    public static double ComputeSignedArea(IReadOnlyList<(double X, double Y)> ring)
    {
        if (ring.Count < 3)
        {
            return 0.0d;
        }

        // Shift by ring[0] before accumulating cross products to avoid IEEE-754 cancellation
        // on large projected coordinates (e.g. UTM ~500,000 E / 4,000,000 N).
        double ox = ring[0].X;
        double oy = ring[0].Y;
        double sum = 0.0d;
        for (int i = 0; i < ring.Count; i++)
        {
            double x0 = ring[i].X - ox;
            double y0 = ring[i].Y - oy;
            int next = (i + 1) % ring.Count;
            double x1 = ring[next].X - ox;
            double y1 = ring[next].Y - oy;
            sum += (x0 * y1) - (x1 * y0);
        }

        return sum * 0.5d;
    }

    public static (double X, double Y) ComputeCentroid(IReadOnlyList<(double X, double Y)> ring)
    {
        if (ring.Count == 0)
        {
            return (0.0d, 0.0d);
        }

        double ox = ring[0].X;
        double oy = ring[0].Y;
        double signedArea2 = 0.0d;
        double cx = 0.0d;
        double cy = 0.0d;

        for (int i = 0; i < ring.Count; i++)
        {
            double x0 = ring[i].X - ox;
            double y0 = ring[i].Y - oy;
            int next = (i + 1) % ring.Count;
            double x1 = ring[next].X - ox;
            double y1 = ring[next].Y - oy;
            double cross = (x0 * y1) - (x1 * y0);
            signedArea2 += cross;
            cx += (x0 + x1) * cross;
            cy += (y0 + y1) * cross;
        }

        if (Math.Abs(signedArea2) > 1e-9d)
        {
            double factor = 1.0d / (3.0d * signedArea2);
            return (ox + (cx * factor), oy + (cy * factor));
        }

        double sumDx = 0.0d;
        double sumDy = 0.0d;
        for (int i = 0; i < ring.Count; i++)
        {
            sumDx += ring[i].X - ox;
            sumDy += ring[i].Y - oy;
        }

        return (ox + (sumDx / ring.Count), oy + (sumDy / ring.Count));
    }

    private static BootstrapContextBuildingsPlan CreateEmptyPlan(
        BootstrapContextBuildingsAction action,
        long? existingElementId)
    {
        return new BootstrapContextBuildingsPlan(
            action,
            existingElementId,
            Array.Empty<BootstrapContextBuildingPrism>(),
            0,
            0,
            0,
            0,
            0,
            Array.Empty<string>());
    }
}
