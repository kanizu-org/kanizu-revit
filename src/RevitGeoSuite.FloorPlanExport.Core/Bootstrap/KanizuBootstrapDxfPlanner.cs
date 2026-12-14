using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>Distinguishes Site Map DXF planning from per-floor 2D GDB DXF planning.</summary>
public enum BootstrapDxfKind
{
    SiteMap = 0,
    FloorGdb2d = 1,
}

/// <summary>Pure-C# AutoCAD DXF layer color (RGB TrueColor + ACI index) mapped directly to <c>DxfLayerColor</c>.</summary>
public sealed class BootstrapDxfColor
{
    public BootstrapDxfColor(int red, int green, int blue, int aci)
    {
        Red = Clamp(red, 0, 255);
        Green = Clamp(green, 0, 255);
        Blue = Clamp(blue, 0, 255);
        Aci = Clamp(aci, 1, 255);
        TrueColor = (Red << 16) | (Green << 8) | Blue;
    }

    public int Red { get; }

    public int Green { get; }

    public int Blue { get; }

    public int Aci { get; }

    public int TrueColor { get; }

    private static int Clamp(int value, int min, int max)
    {
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }
}

/// <summary>Closed 2D polyline outline (polygon exterior ring or hole) in projected CRS metres.</summary>
public sealed class BootstrapDxfOutline
{
    public BootstrapDxfOutline(
        string layer,
        IReadOnlyList<(double X, double Y)> verticesMetres,
        BootstrapDxfColor color,
        bool isHole = false,
        string? sourceId = null)
    {
        Layer = layer ?? throw new ArgumentNullException(nameof(layer));
        VerticesMetres = verticesMetres ?? throw new ArgumentNullException(nameof(verticesMetres));
        Color = color ?? throw new ArgumentNullException(nameof(color));
        IsHole = isHole;
        SourceId = sourceId;
    }

    public string Layer { get; }

    public IReadOnlyList<(double X, double Y)> VerticesMetres { get; }

    public BootstrapDxfColor Color { get; }

    public bool IsHole { get; }

    public string? SourceId { get; }
}

/// <summary>Open 2D polyline (linestring or point crosshair segment) in projected CRS metres.</summary>
public sealed class BootstrapDxfLine
{
    public BootstrapDxfLine(
        string layer,
        IReadOnlyList<(double X, double Y)> verticesMetres,
        BootstrapDxfColor color,
        bool isPointCrosshair = false,
        string? sourceId = null)
    {
        Layer = layer ?? throw new ArgumentNullException(nameof(layer));
        VerticesMetres = verticesMetres ?? throw new ArgumentNullException(nameof(verticesMetres));
        Color = color ?? throw new ArgumentNullException(nameof(color));
        IsPointCrosshair = isPointCrosshair;
        SourceId = sourceId;
    }

    public string Layer { get; }

    public IReadOnlyList<(double X, double Y)> VerticesMetres { get; }

    public BootstrapDxfColor Color { get; }

    public bool IsPointCrosshair { get; }

    public string? SourceId { get; }
}

/// <summary>Pure-C# result of planning DXF outlines and lines from a projected-meter Kanizu GeoJSON.</summary>
public sealed class BootstrapDxfPlanResult
{
    public BootstrapDxfPlanResult(
        IReadOnlyList<BootstrapDxfOutline> outlines,
        IReadOnlyList<BootstrapDxfLine> lines,
        IReadOnlyDictionary<string, BootstrapDxfColor> layerColors,
        int polygonCount,
        int holeCount,
        int lineCount,
        int pointCount,
        int skippedFeatureCount,
        IReadOnlyList<string> warnings)
    {
        Outlines = outlines ?? Array.Empty<BootstrapDxfOutline>();
        Lines = lines ?? Array.Empty<BootstrapDxfLine>();
        LayerColors = layerColors ?? new Dictionary<string, BootstrapDxfColor>(StringComparer.Ordinal);
        PolygonCount = polygonCount;
        HoleCount = holeCount;
        LineCount = lineCount;
        PointCount = pointCount;
        SkippedFeatureCount = skippedFeatureCount;
        Warnings = warnings ?? Array.Empty<string>();
    }

    public IReadOnlyList<BootstrapDxfOutline> Outlines { get; }

    public IReadOnlyList<BootstrapDxfLine> Lines { get; }

    public IReadOnlyDictionary<string, BootstrapDxfColor> LayerColors { get; }

    public int PolygonCount { get; }

    public int HoleCount { get; }

    public int LineCount { get; }

    public int PointCount { get; }

    public int SkippedFeatureCount { get; }

    public IReadOnlyList<string> Warnings { get; }

    public bool IsEmpty => Outlines.Count == 0 && Lines.Count == 0;
}

/// <summary>
/// Pure-C# planner that converts projected-meter Kanizu GeoJSON files (<c>site-map/site-map.geojson</c>
/// and <c>gdb-2d/&lt;slug&gt;.geojson</c>) into layered DXF outlines, lines, and point crosshairs
/// ready for <c>PlateauContextOutlinesDxfWriter</c> with zero CRS re-projection.
/// </summary>
public static class KanizuBootstrapDxfPlanner
{
    public const double DefaultPointCrosshairHalfLengthMeters = 0.5d;
    private const int MaxDxfLayerNameLength = 31;
    private const double CoincidentEpsilon = 1e-9d;

    private static readonly Dictionary<string, BootstrapDxfColor> KnownLayerColors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Site map layers (KNZ_SITE_*) — calm cartographic background palette
            ["KNZ_SITE_ROAD"] = new BootstrapDxfColor(110, 110, 110, aci: 8),
            ["KNZ_SITE_SIDEWALK"] = new BootstrapDxfColor(185, 180, 170, aci: 9),
            ["KNZ_SITE_CROSSWALK"] = new BootstrapDxfColor(245, 245, 245, aci: 7),
            ["KNZ_SITE_GREEN"] = new BootstrapDxfColor(76, 175, 80, aci: 3),
            ["KNZ_SITE_WATER"] = new BootstrapDxfColor(33, 150, 243, aci: 4),
            ["KNZ_SITE_RAIL"] = new BootstrapDxfColor(161, 102, 47, aci: 34),
            ["KNZ_SITE_BUILDING"] = new BootstrapDxfColor(144, 164, 174, aci: 252),
            ["KNZ_SITE_PLAZA"] = new BootstrapDxfColor(215, 196, 158, aci: 51),

            // Per-floor 2D GDB layers (KNZ_GDB_*) — high-contrast drafting overlay palette
            ["KNZ_GDB_SPACE"] = new BootstrapDxfColor(0, 176, 155, aci: 4),
            ["KNZ_GDB_FLOOR"] = new BootstrapDxfColor(30, 136, 229, aci: 5),
            ["KNZ_GDB_OPENING"] = new BootstrapDxfColor(229, 57, 53, aci: 1),
            ["KNZ_GDB_FIXTURE"] = new BootstrapDxfColor(156, 39, 176, aci: 6),
            ["KNZ_GDB_DRAWING"] = new BootstrapDxfColor(158, 158, 158, aci: 8),
            ["KNZ_GDB_POI"] = new BootstrapDxfColor(255, 193, 7, aci: 2),
            ["KNZ_GDB_NETWORK"] = new BootstrapDxfColor(67, 160, 71, aci: 3),
        };

    private static readonly BootstrapDxfColor FallbackSiteColor = new(160, 160, 160, aci: 9);
    private static readonly BootstrapDxfColor FallbackGdbColor = new(220, 220, 220, aci: 7);

    /// <summary>Returns the canonical <see cref="BootstrapDxfColor"/> for a DXF layer name.</summary>
    public static BootstrapDxfColor ResolveLayerColor(string layerName, BootstrapDxfKind kind)
    {
        if (!string.IsNullOrWhiteSpace(layerName)
            && KnownLayerColors.TryGetValue(layerName.Trim(), out BootstrapDxfColor? color))
        {
            return color;
        }

        return kind == BootstrapDxfKind.SiteMap ? FallbackSiteColor : FallbackGdbColor;
    }

    /// <summary>Sanitizes a layer name to AutoCAD R12 safe uppercase ASCII (max 31 chars).</summary>
    public static string SanitizeDxfLayerName(string? rawLayerName, BootstrapDxfKind kind)
    {
        string fallback = kind == BootstrapDxfKind.SiteMap ? "KNZ_SITE_OTHER" : "KNZ_GDB_OTHER";
        string source = string.IsNullOrWhiteSpace(rawLayerName) ? fallback : rawLayerName!.Trim();

        StringBuilder builder = new(source.Length);
        foreach (char ch in source.ToUpperInvariant())
        {
            bool valid = (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch == '_'
                || ch == '-'
                || ch == '$';
            builder.Append(valid ? ch : '_');
        }

        string sanitized = builder.ToString().Trim('_');
        if (sanitized.Length == 0)
        {
            sanitized = fallback;
        }

        return sanitized.Length > MaxDxfLayerNameLength
            ? sanitized.Substring(0, MaxDxfLayerNameLength)
            : sanitized;
    }

    /// <summary>Reads a GeoJSON file from disk and builds its layered DXF plan.</summary>
    public static BootstrapDxfPlanResult PlanFromGeoJsonFile(
        string geoJsonPath,
        BootstrapDxfKind kind,
        double pointCrosshairHalfLengthMeters = DefaultPointCrosshairHalfLengthMeters)
    {
        if (string.IsNullOrWhiteSpace(geoJsonPath))
        {
            throw new ArgumentException("A GeoJSON file path is required.", nameof(geoJsonPath));
        }

        string fullPath = Path.GetFullPath(geoJsonPath.Trim());
        if (!BootstrapInputSnapshot.FileExists(fullPath))
        {
            throw new FileNotFoundException($"GeoJSON file not found at '{fullPath}'.", fullPath);
        }

        string content = BootstrapInputSnapshot.ReadAllText(fullPath);
        return PlanFromGeoJson(content, kind, pointCrosshairHalfLengthMeters);
    }

    /// <summary>
    /// Parses a projected-meter GeoJSON string and emits outlines (polygon exterior + hole rings),
    /// open lines, and point crosshairs grouped by each feature's <c>properties.layer</c>.
    /// </summary>
    public static BootstrapDxfPlanResult PlanFromGeoJson(
        string geoJsonContent,
        BootstrapDxfKind kind,
        double pointCrosshairHalfLengthMeters = DefaultPointCrosshairHalfLengthMeters)
    {
        if (string.IsNullOrWhiteSpace(geoJsonContent))
        {
            return new BootstrapDxfPlanResult(
                Array.Empty<BootstrapDxfOutline>(),
                Array.Empty<BootstrapDxfLine>(),
                new Dictionary<string, BootstrapDxfColor>(StringComparer.Ordinal),
                0,
                0,
                0,
                0,
                0,
                new[] { "GeoJSON content is empty." });
        }

        double halfCross = KanizuBootstrapManifestLoader.IsFinite(pointCrosshairHalfLengthMeters)
            && pointCrosshairHalfLengthMeters > 0.0d
            ? pointCrosshairHalfLengthMeters
            : DefaultPointCrosshairHalfLengthMeters;

        JObject root;
        try
        {
            root = JObject.Parse(geoJsonContent);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid GeoJSON content: {ex.Message}", ex);
        }

        List<BootstrapDxfOutline> outlines = new();
        List<BootstrapDxfLine> lines = new();
        Dictionary<string, BootstrapDxfColor> layerColors = new(StringComparer.Ordinal);
        List<string> warnings = new();
        Counters counters = new();

        IEnumerable<JObject> features = EnumerateFeatures(root);
        int featureIndex = 0;
        foreach (JObject feature in features)
        {
            featureIndex++;
            JObject? properties = feature["properties"] as JObject;
            string? rawLayer = properties?.Value<string>("layer");
            string? sourceId = properties?.Value<string>("featureId")
                ?? properties?.Value<string>("id")
                ?? feature["id"]?.ToString()
                ?? $"feature-{featureIndex}";

            if (string.IsNullOrWhiteSpace(rawLayer))
            {
                warnings.Add($"Feature '{sourceId}' is missing required 'layer' property; assigned to fallback layer.");
            }

            string layerName = SanitizeDxfLayerName(rawLayer, kind);
            BootstrapDxfColor color = ResolveLayerColor(layerName, kind);

            JObject? geometry = feature["geometry"] as JObject;
            if (geometry is null)
            {
                counters.Skipped++;
                continue;
            }

            int beforeCount = outlines.Count + lines.Count;
            EmitGeometry(geometry, layerName, color, sourceId, halfCross, outlines, lines, counters);
            if (outlines.Count + lines.Count > beforeCount)
            {
                if (!layerColors.ContainsKey(layerName))
                {
                    layerColors[layerName] = color;
                }
            }
            else
            {
                counters.Skipped++;
            }
        }

        return new BootstrapDxfPlanResult(
            Array.AsReadOnly(outlines.ToArray()),
            Array.AsReadOnly(lines.ToArray()),
            layerColors,
            counters.Polygons,
            counters.Holes,
            counters.Lines,
            counters.Points,
            counters.Skipped,
            Array.AsReadOnly(warnings.ToArray()));
    }

    internal static IEnumerable<JObject> EnumerateFeatures(JObject root)
    {
        string? rootType = root.Value<string>("type");
        if (string.Equals(rootType, "FeatureCollection", StringComparison.OrdinalIgnoreCase))
        {
            if (root["features"] is JArray array)
            {
                foreach (JToken token in array)
                {
                    if (token is JObject featureObj)
                    {
                        yield return featureObj;
                    }
                }
            }

            yield break;
        }

        if (string.Equals(rootType, "Feature", StringComparison.OrdinalIgnoreCase))
        {
            yield return root;
        }
    }

    private static void EmitGeometry(
        JObject geometry,
        string layerName,
        BootstrapDxfColor color,
        string? sourceId,
        double halfCross,
        List<BootstrapDxfOutline> outlines,
        List<BootstrapDxfLine> lines,
        Counters counters)
    {
        string? geomType = geometry.Value<string>("type");
        if (string.IsNullOrWhiteSpace(geomType))
        {
            return;
        }

        if (string.Equals(geomType, "Polygon", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["coordinates"] is JArray rings)
            {
                EmitPolygon(rings, layerName, color, sourceId, outlines, counters);
            }

            return;
        }

        if (string.Equals(geomType, "MultiPolygon", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["coordinates"] is JArray polygons)
            {
                foreach (JToken polyToken in polygons)
                {
                    if (polyToken is JArray rings)
                    {
                        EmitPolygon(rings, layerName, color, sourceId, outlines, counters);
                    }
                }
            }

            return;
        }

        if (string.Equals(geomType, "LineString", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["coordinates"] is JArray coords)
            {
                EmitLineString(coords, layerName, color, sourceId, lines, counters);
            }

            return;
        }

        if (string.Equals(geomType, "MultiLineString", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["coordinates"] is JArray lineArrays)
            {
                foreach (JToken lineToken in lineArrays)
                {
                    if (lineToken is JArray coords)
                    {
                        EmitLineString(coords, layerName, color, sourceId, lines, counters);
                    }
                }
            }

            return;
        }

        if (string.Equals(geomType, "Point", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["coordinates"] is JArray pt && TryReadPoint(pt, out (double X, double Y) point))
            {
                EmitPointCrosshair(point, layerName, color, sourceId, halfCross, lines, counters);
            }

            return;
        }

        if (string.Equals(geomType, "MultiPoint", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["coordinates"] is JArray points)
            {
                foreach (JToken ptToken in points)
                {
                    if (ptToken is JArray pt && TryReadPoint(pt, out (double X, double Y) point))
                    {
                        EmitPointCrosshair(point, layerName, color, sourceId, halfCross, lines, counters);
                    }
                }
            }

            return;
        }

        if (string.Equals(geomType, "GeometryCollection", StringComparison.OrdinalIgnoreCase))
        {
            if (geometry["geometries"] is JArray children)
            {
                foreach (JToken child in children)
                {
                    if (child is JObject childObj)
                    {
                        EmitGeometry(childObj, layerName, color, sourceId, halfCross, outlines, lines, counters);
                    }
                }
            }
        }
    }

    private static void EmitPolygon(
        JArray rings,
        string layerName,
        BootstrapDxfColor color,
        string? sourceId,
        List<BootstrapDxfOutline> outlines,
        Counters counters)
    {
        if (rings.Count == 0 || rings[0] is not JArray exteriorArray)
        {
            return;
        }

        List<(double X, double Y)> exterior = ReadVertices(exteriorArray, isRing: true);
        if (exterior.Count < 3)
        {
            return;
        }

        outlines.Add(new BootstrapDxfOutline(layerName, exterior, color, isHole: false, sourceId: sourceId));
        counters.Polygons++;

        for (int index = 1; index < rings.Count; index++)
        {
            if (rings[index] is not JArray holeArray)
            {
                continue;
            }

            List<(double X, double Y)> hole = ReadVertices(holeArray, isRing: true);
            if (hole.Count >= 3)
            {
                outlines.Add(new BootstrapDxfOutline(layerName, hole, color, isHole: true, sourceId: sourceId));
                counters.Holes++;
            }
        }
    }

    private static void EmitLineString(
        JArray coords,
        string layerName,
        BootstrapDxfColor color,
        string? sourceId,
        List<BootstrapDxfLine> lines,
        Counters counters)
    {
        List<(double X, double Y)> vertices = ReadVertices(coords, isRing: false);
        if (vertices.Count < 2)
        {
            return;
        }

        lines.Add(new BootstrapDxfLine(layerName, vertices, color, isPointCrosshair: false, sourceId: sourceId));
        counters.Lines++;
    }

    private static void EmitPointCrosshair(
        (double X, double Y) point,
        string layerName,
        BootstrapDxfColor color,
        string? sourceId,
        double halfCross,
        List<BootstrapDxfLine> lines,
        Counters counters)
    {
        lines.Add(new BootstrapDxfLine(
            layerName,
            new[] { (point.X - halfCross, point.Y), (point.X + halfCross, point.Y) },
            color,
            isPointCrosshair: true,
            sourceId: sourceId));

        lines.Add(new BootstrapDxfLine(
            layerName,
            new[] { (point.X, point.Y - halfCross), (point.X, point.Y + halfCross) },
            color,
            isPointCrosshair: true,
            sourceId: sourceId));

        counters.Points++;
    }

    internal static List<(double X, double Y)> ReadVertices(JArray coordinateArray, bool isRing)
    {
        List<(double X, double Y)> result = new(coordinateArray.Count);
        foreach (JToken token in coordinateArray)
        {
            if (token is not JArray pair || !TryReadPoint(pair, out (double X, double Y) pt))
            {
                return new List<(double X, double Y)>();
            }

            if (result.Count == 0 || !IsCoincident(result[result.Count - 1], pt))
            {
                result.Add(pt);
            }
        }

        if (isRing)
        {
            while (result.Count > 1 && IsCoincident(result[0], result[result.Count - 1]))
            {
                result.RemoveAt(result.Count - 1);
            }
        }

        return result;
    }

    internal static bool TryReadPoint(JArray coordinatePair, out (double X, double Y) point)
    {
        point = default;
        if (coordinatePair.Count < 2)
        {
            return false;
        }

        if (!TryReadFiniteDouble(coordinatePair[0], out double x)
            || !TryReadFiniteDouble(coordinatePair[1], out double y))
        {
            return false;
        }

        point = (x, y);
        return true;
    }

    internal static bool TryReadFiniteDouble(JToken? token, out double value)
    {
        value = double.NaN;
        if (token is null)
        {
            return false;
        }

        if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
        {
            double candidate = token.Value<double>();
            if (KanizuBootstrapManifestLoader.IsFinite(candidate))
            {
                value = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool IsCoincident((double X, double Y) a, (double X, double Y) b)
    {
        return Math.Abs(a.X - b.X) < CoincidentEpsilon && Math.Abs(a.Y - b.Y) < CoincidentEpsilon;
    }

    private sealed class Counters
    {
        public int Polygons;
        public int Holes;
        public int Lines;
        public int Points;
        public int Skipped;
    }
}
