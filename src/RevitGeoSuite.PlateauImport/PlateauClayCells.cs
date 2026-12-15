using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using NetTopologySuite.Geometries;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.PlateauImport;

/// <summary>
/// The stable project grid that lightweight PLATEAU context is batched on: square cells of
/// <see cref="CellSizeMeters"/> in the project's metre frame, counted from its origin.
/// </summary>
internal static class PlateauClayGrid
{
    public const double CellSizeMeters = 200d;

    public const string ContextId = "local";

    private const double MetersPerFoot = 0.3048d;

    public static double CellSizeFeet => CellSizeMeters / MetersPerFoot;

    public static (long X, long Y) CellOf(double xFeet, double yFeet)
        => ((long)Math.Floor(xFeet * MetersPerFoot / CellSizeMeters), (long)Math.Floor(yFeet * MetersPerFoot / CellSizeMeters));

    /// <summary><c>&lt;tile&gt;/200m/&lt;x&gt;_&lt;y&gt;</c>: the tile and the cell. Neither year nor LOD.</summary>
    public static string Partition(string tileId, (long X, long Y) cell)
        => string.Format(CultureInfo.InvariantCulture, "{0}/{1:0}m/{2}_{3}", tileId, CellSizeMeters, cell.X, cell.Y);

    /// <summary>The tile of a partition this grid wrote; false for anything else.</summary>
    public static bool TryParsePartition(string? partition, out string tileId, out (long X, long Y) cell)
    {
        tileId = string.Empty;
        cell = default;
        string[] parts = (partition ?? string.Empty).Split('/');
        string size = string.Format(CultureInfo.InvariantCulture, "{0:0}m", CellSizeMeters);
        if (parts.Length != 3 || parts[0].Length == 0 || !string.Equals(parts[1], size, StringComparison.Ordinal))
        {
            return false;
        }

        string[] xy = parts[2].Split('_');
        if (xy.Length != 2
            || !long.TryParse(xy[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long x)
            || !long.TryParse(xy[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long y)
            || !string.Equals(Partition(parts[0], (x, y)), partition, StringComparison.Ordinal))
        {
            return false;
        }

        tileId = parts[0];
        cell = (x, y);
        return true;
    }

    public static Polygon Square((long X, long Y) cell, GeometryFactory factory)
    {
        double size = CellSizeFeet;
        double minX = cell.X * size;
        double minY = cell.Y * size;
        return factory.CreatePolygon(new[]
        {
            new Coordinate(minX, minY),
            new Coordinate(minX + size, minY),
            new Coordinate(minX + size, minY + size),
            new Coordinate(minX, minY + size),
            new Coordinate(minX, minY)
        });
    }

    /// <summary>The layer name stamped for a feature kind; one of <see cref="PlateauContextOwnership"/>'s known layers.</summary>
    public static string LayerOf(PlateauFeatureType featureType) => featureType switch
    {
        PlateauFeatureType.Building => "building",
        PlateauFeatureType.Bridge => "bridge",
        PlateauFeatureType.Road => "road",
        PlateauFeatureType.Sidewalk => "sidewalk",
        PlateauFeatureType.Vegetation => "vegetation",
        PlateauFeatureType.Relief => "relief",
        PlateauFeatureType.LandUse => "landUse",
        PlateauFeatureType.Railway => "railway",
        PlateauFeatureType.WaterBody => "waterBody",
        PlateauFeatureType.Square => "square",
        PlateauFeatureType.CityFurniture => "cityFurniture",
        _ => throw new ArgumentOutOfRangeException(nameof(featureType))
    };

    public static bool TryFeatureTypeOf(string? layer, out PlateauFeatureType featureType)
    {
        foreach (PlateauFeatureType candidate in Enum.GetValues(typeof(PlateauFeatureType)))
        {
            if (string.Equals(LayerOf(candidate), layer, StringComparison.Ordinal))
            {
                featureType = candidate;
                return true;
            }
        }

        featureType = default;
        return false;
    }

    /// <summary>Whole structures go to one cell; area surfaces are clipped at cell edges.</summary>
    public static bool KeepsWhole(PlateauFeatureType featureType)
        => featureType == PlateauFeatureType.Building
            || featureType == PlateauFeatureType.Bridge
            || featureType == PlateauFeatureType.CityFurniture;
}

/// <summary>One extrusion inside a clay cell: a source feature, or the piece of an area feature inside the cell.</summary>
internal sealed class PlateauClayMember
{
    public PlateauClayMember(string featureId, PlateauExtrusionProfile profile, double baseElevationFeet, double heightFeet)
    {
        FeatureId = featureId;
        Profile = profile;
        BaseElevationFeet = baseElevationFeet;
        HeightFeet = heightFeet;
    }

    public string FeatureId { get; }

    /// <summary>The exact loops the Revit adapter extrudes: outer counter-clockwise, holes clockwise.</summary>
    public PlateauExtrusionProfile Profile { get; }

    public double BaseElevationFeet { get; }

    public double HeightFeet { get; }

    /// <summary>Exact (round-trip) text of the member. Sorted members of a cell form its revision.</summary>
    public string CanonicalText()
    {
        StringBuilder text = new StringBuilder();
        text.Append("feature=").Append(FeatureId).Append('\n');
        text.Append("base=").Append(Exact(BaseElevationFeet)).Append(" height=").Append(Exact(HeightFeet)).Append('\n');
        AppendRing(text, "outer", Profile.OuterRingFeet);
        foreach (IReadOnlyList<(double XFeet, double YFeet)> hole in Profile.InteriorRingsFeet)
        {
            AppendRing(text, "hole", hole);
        }

        return text.ToString();
    }

    /// <summary>
    /// The side walls of the extrusion as outward triangles. Top and bottom are horizontal, so they add nothing
    /// to <see cref="PlateauClayFingerprint"/>'s x-flux; the walls alone carry the solid's moments.
    /// </summary>
    public IReadOnlyList<PlateauClayTriangle> WallTriangles()
    {
        double bottom = BaseElevationFeet;
        double top = BaseElevationFeet + HeightFeet;
        List<PlateauClayTriangle> triangles = new List<PlateauClayTriangle>();
        foreach (IReadOnlyList<(double XFeet, double YFeet)> ring in new[] { Profile.OuterRingFeet }.Concat(Profile.InteriorRingsFeet))
        {
            for (int i = 0; i < ring.Count; i++)
            {
                (double x0, double y0) = ring[i];
                (double x1, double y1) = ring[(i + 1) % ring.Count];
                triangles.Add(new PlateauClayTriangle((x0, y0, bottom), (x1, y1, bottom), (x1, y1, top)));
                triangles.Add(new PlateauClayTriangle((x0, y0, bottom), (x1, y1, top), (x0, y0, top)));
            }
        }

        return triangles;
    }

    public double Volume()
        => (Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(Profile.OuterRingFeet))
            - Profile.InteriorRingsFeet.Sum(hole => Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(hole)))) * HeightFeet;

    private static void AppendRing(StringBuilder text, string kind, IReadOnlyList<(double XFeet, double YFeet)> ring)
    {
        text.Append(kind);
        foreach ((double x, double y) in ring)
        {
            text.Append(' ').Append(Exact(x)).Append(',').Append(Exact(y));
        }

        text.Append('\n');
    }

    internal static string Exact(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>A surface triangle in internal feet, wound so its normal points out of the solid.</summary>
internal readonly struct PlateauClayTriangle
{
    public PlateauClayTriangle((double X, double Y, double Z) a, (double X, double Y, double Z) b, (double X, double Y, double Z) c)
    {
        A = a;
        B = b;
        C = c;
    }

    public (double X, double Y, double Z) A { get; }

    public (double X, double Y, double Z) B { get; }

    public (double X, double Y, double Z) C { get; }
}

/// <summary>One face of a solid as Revit reads it back: its boundary loops (outer and holes) as vertex cycles in internal feet.</summary>
internal sealed class PlateauClayFace
{
    public PlateauClayFace(IReadOnlyList<IReadOnlyList<(double X, double Y, double Z)>> loops)
    {
        Loops = loops ?? throw new ArgumentNullException(nameof(loops));
    }

    public IReadOnlyList<IReadOnlyList<(double X, double Y, double Z)>> Loops { get; }
}

/// <summary>
/// The exact identity of a cell's geometry as Revit holds it: every solid, every face, every boundary loop with
/// its absolute vertex positions, so a move, turn, mirror, reshape or lost hole changes it. Canonical, so it does
/// not depend on the order of solids, faces or loops, a loop's start vertex or winding, or extra vertices on a
/// straight edge. Coordinates are quantized to <see cref="QuantumFeet"/>; the digest of the readback taken at
/// creation is compared with the digest of a later readback of the same element, never with the plan.
/// </summary>
internal static class PlateauClayDigest
{
    public const double QuantumFeet = 1e-6d;

    private const string Version = "plateau-clay-digest/1";

    /// <summary>Null when there is nothing to identify: no solid, or a solid with no faces.</summary>
    public static string? Of(IReadOnlyList<IReadOnlyList<PlateauClayFace>>? solids)
    {
        if (solids is null || solids.Count == 0 || solids.Any(s => s is null || s.Count == 0))
        {
            return null;
        }

        IEnumerable<string> canonicalSolids = solids
            .Select(solid => PlateauContextOwnership.Sha256Hex(string.Join("\n", solid.Select(CanonicalFace).OrderBy(f => f, StringComparer.Ordinal))))
            .OrderBy(s => s, StringComparer.Ordinal);
        return PlateauContextOwnership.Sha256Hex(Version + "\n" + string.Join("\n", canonicalSolids));
    }

    private static string CanonicalFace(PlateauClayFace face)
        => "face " + string.Join(" | ", face.Loops.Select(CanonicalLoop).OrderBy(l => l, StringComparer.Ordinal));

    internal static string CanonicalLoop(IReadOnlyList<(double X, double Y, double Z)> loop)
    {
        List<(long X, long Y, long Z)> points = Simplify(loop.Select(p => (Q(p.X), Q(p.Y), Q(p.Z))).ToList());
        if (points.Count == 0)
        {
            return "()";
        }

        // The lexicographically smallest of every start vertex in both directions.
        (long, long, long) low = points.Min();
        List<(long, long, long)>? best = null;
        for (int start = 0; start < points.Count; start++)
        {
            if (!points[start].Equals(low))
            {
                continue;
            }

            foreach (int step in new[] { 1, -1 })
            {
                List<(long, long, long)> candidate = Enumerable.Range(0, points.Count)
                    .Select(i => points[((start + step * i) % points.Count + points.Count) % points.Count])
                    .ToList();
                if (best is null || Compare(candidate, best) < 0)
                {
                    best = candidate;
                }
            }
        }

        return "(" + string.Join(" ", best!.Select(p => string.Format(CultureInfo.InvariantCulture, "{0},{1},{2}", p.Item1, p.Item2, p.Item3))) + ")";
    }

    private static long Q(double value)
        => double.IsNaN(value) || double.IsInfinity(value) ? long.MinValue : (long)Math.Round(value / QuantumFeet, MidpointRounding.AwayFromZero);

    // Drops repeated vertices and vertices that lie on the straight edge between their neighbours.
    private static List<(long X, long Y, long Z)> Simplify(List<(long X, long Y, long Z)> points)
    {
        bool changed = true;
        while (changed && points.Count > 2)
        {
            changed = false;
            for (int i = 0; i < points.Count && points.Count > 2; i++)
            {
                (long X, long Y, long Z) a = points[(i - 1 + points.Count) % points.Count];
                (long X, long Y, long Z) b = points[i];
                (long X, long Y, long Z) c = points[(i + 1) % points.Count];
                if (b.Equals(a) || IsOnSegment(a, b, c))
                {
                    points.RemoveAt(i);
                    changed = true;
                    i--;
                }
            }
        }

        return points;
    }

    private static bool IsOnSegment((long X, long Y, long Z) a, (long X, long Y, long Z) b, (long X, long Y, long Z) c)
    {
        double abx = b.X - a.X, aby = b.Y - a.Y, abz = b.Z - a.Z;
        double bcx = c.X - b.X, bcy = c.Y - b.Y, bcz = c.Z - b.Z;
        double acx = c.X - a.X, acy = c.Y - a.Y, acz = c.Z - a.Z;
        double length = Math.Sqrt(acx * acx + acy * acy + acz * acz);
        if (length == 0 || abx * bcx + aby * bcy + abz * bcz <= 0)
        {
            return false;
        }

        // Distance of b from the line a-c, in quanta.
        double cx = aby * acz - abz * acy, cy = abz * acx - abx * acz, cz = abx * acy - aby * acx;
        return Math.Sqrt(cx * cx + cy * cy + cz * cz) / length <= 1d;
    }

    private static int Compare(List<(long, long, long)> left, List<(long, long, long)> right)
    {
        for (int i = 0; i < left.Count; i++)
        {
            int cmp = left[i].CompareTo(right[i]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }
}

/// <summary>
/// Volume moments that tell apart cells with the same solid count, extent and volume: a building turned,
/// mirrored, moved inside the cell or reshaped changes them. Computed from closed outward surfaces by the
/// divergence theorem (x-flux), exactly for polyhedra, so the plan's walls and Revit's triangulated faces give
/// the same numbers. Layout: the cell's moments of order 1 and 2 about <c>origin</c> in cell-size units, then
/// the sum over solids of each solid's own moments of order 2 and 3 about its extent's centre, in half-extent
/// units. The first family moves with any solid; the second sees a solid's shape even in a dense cell.
/// </summary>
internal static class PlateauClayFingerprint
{
    private static readonly (int A, int B, int C)[] CellExponents = Exponents(1, 2);

    private static readonly (int A, int B, int C)[] SolidExponents = Exponents(2, 3);

    // Dunavant's degree-4 rule: exact for the degree-4 integrands of moments up to order 3.
    private static readonly (double Weight, double L0, double L1, double L2)[] Rule =
    {
        (0.223381589678011, 0.108103018168070, 0.445948490915965, 0.445948490915965),
        (0.223381589678011, 0.445948490915965, 0.108103018168070, 0.445948490915965),
        (0.223381589678011, 0.445948490915965, 0.445948490915965, 0.108103018168070),
        (0.109951743655322, 0.816847572980459, 0.091576213509771, 0.091576213509771),
        (0.109951743655322, 0.091576213509771, 0.816847572980459, 0.091576213509771),
        (0.109951743655322, 0.091576213509771, 0.091576213509771, 0.816847572980459)
    };

    public static int Length => CellExponents.Length + SolidExponents.Length;

    /// <summary>One closed, outward surface per solid. Empty solids are ignored.</summary>
    public static double[] Of(IEnumerable<IReadOnlyList<PlateauClayTriangle>> solids, (double X, double Y, double Z) origin)
    {
        double[] moments = new double[Length];
        double cell = PlateauClayGrid.CellSizeFeet;
        foreach (IReadOnlyList<PlateauClayTriangle> solid in solids)
        {
            if (solid.Count == 0)
            {
                continue;
            }

            List<(double X, double Y, double Z)> points = solid.SelectMany(t => new[] { t.A, t.B, t.C }).ToList();
            (double X, double Y, double Z) low = (points.Min(p => p.X), points.Min(p => p.Y), points.Min(p => p.Z));
            (double X, double Y, double Z) high = (points.Max(p => p.X), points.Max(p => p.Y), points.Max(p => p.Z));
            Accumulate(solid, origin, (cell, cell, cell), CellExponents, moments, 0);
            Accumulate(
                solid,
                ((low.X + high.X) / 2, (low.Y + high.Y) / 2, (low.Z + high.Z) / 2),
                (Half(low.X, high.X), Half(low.Y, high.Y), Half(low.Z, high.Z)),
                SolidExponents,
                moments,
                CellExponents.Length);
        }

        return moments;
    }

    /// <summary>Whether two fingerprints of cells of this volume agree within numerical noise.</summary>
    public static bool Matches(IReadOnlyList<double> expected, IReadOnlyList<double>? actual, double volume, double relativeTolerance)
    {
        if (actual is null || actual.Count != expected.Count)
        {
            return false;
        }

        double tolerance = relativeTolerance * Math.Max(Math.Abs(volume), 1e-6d);
        return expected.Zip(actual, (e, a) => Math.Abs(e - a) <= tolerance).All(near => near);
    }

    private static double Half(double low, double high) => Math.Max((high - low) / 2, 1e-9d);

    private static void Accumulate(
        IReadOnlyList<PlateauClayTriangle> triangles,
        (double X, double Y, double Z) origin,
        (double X, double Y, double Z) scale,
        (int A, int B, int C)[] exponents,
        double[] moments,
        int offset)
    {
        foreach (PlateauClayTriangle t in triangles)
        {
            // x component of (B - A) x (C - A): twice the triangle's area times its normal's x.
            double nx = (t.B.Y - t.A.Y) * (t.C.Z - t.A.Z) - (t.B.Z - t.A.Z) * (t.C.Y - t.A.Y);
            if (nx == 0)
            {
                continue;
            }

            foreach ((double weight, double l0, double l1, double l2) in Rule)
            {
                double u = (l0 * t.A.X + l1 * t.B.X + l2 * t.C.X - origin.X) / scale.X;
                double v = (l0 * t.A.Y + l1 * t.B.Y + l2 * t.C.Y - origin.Y) / scale.Y;
                double w = (l0 * t.A.Z + l1 * t.B.Z + l2 * t.C.Z - origin.Z) / scale.Z;
                for (int k = 0; k < exponents.Length; k++)
                {
                    (int a, int b, int c) = exponents[k];

                    // d/dx of scale.X * u^(a+1) / (a+1) is u^a.
                    double antiderivative = scale.X * Math.Pow(u, a + 1) / (a + 1) * Math.Pow(v, b) * Math.Pow(w, c);
                    moments[offset + k] += weight * antiderivative * nx / 2;
                }
            }
        }
    }

    private static (int A, int B, int C)[] Exponents(int minOrder, int maxOrder)
    {
        List<(int, int, int)> exponents = new List<(int, int, int)>();
        for (int order = minOrder; order <= maxOrder; order++)
        {
            for (int a = order; a >= 0; a--)
            {
                for (int b = order - a; b >= 0; b--)
                {
                    exponents.Add((a, b, order - a - b));
                }
            }
        }

        return exponents.ToArray();
    }
}

/// <summary>Axis-aligned extent in internal feet.</summary>
internal readonly struct PlateauClayBounds
{
    public PlateauClayBounds(double minX, double minY, double minZ, double maxX, double maxY, double maxZ)
    {
        MinX = minX;
        MinY = minY;
        MinZ = minZ;
        MaxX = maxX;
        MaxY = maxY;
        MaxZ = maxZ;
    }

    public double MinX { get; }

    public double MinY { get; }

    public double MinZ { get; }

    public double MaxX { get; }

    public double MaxY { get; }

    public double MaxZ { get; }

    public double[] ToArray() => new[] { MinX, MinY, MinZ, MaxX, MaxY, MaxZ };

    public bool IsNear(PlateauClayBounds other, double tolerance)
        => ToArray().Zip(other.ToArray(), (a, b) => Math.Abs(a - b) <= tolerance).All(near => near);
}

/// <summary>
/// The member identity a clay cell carries on its DirectShape (as <c>ApplicationDataId</c>), apart from the
/// six-key ownership stamp: the cell revision, the sorted source feature ids, the solid count, extent, volume and
/// <see cref="PlateauClayFingerprint"/> the plan gives, and the <see cref="PlateauClayDigest"/> of Revit's readback
/// at creation. A shape counts as unedited only when a later readback matches both. No paths.
/// </summary>
internal sealed class PlateauClayManifest
{
    /// <summary>Version 1 had no fingerprint and version 2 no digest; such a cell can't be proven unedited and is kept.</summary>
    public const int CurrentVersion = 3;

    /// <summary>Larger manifests are not written; such a cell is not built.</summary>
    public const int MaxJsonLength = 65536;

    private static readonly string[] PropertyOrder = { "version", "revision", "features", "solids", "bounds", "volume", "moments", "digest" };

    public PlateauClayManifest(string revision, IReadOnlyList<string> featureIds, int solids, PlateauClayBounds bounds, double volume, IReadOnlyList<double> moments, string? digest = null)
    {
        Revision = revision;
        FeatureIds = featureIds;
        Solids = solids;
        Bounds = bounds;
        Volume = volume;
        Moments = moments;
        Digest = digest;
    }

    public string Revision { get; }

    /// <summary>Distinct source feature ids, sorted ordinally.</summary>
    public IReadOnlyList<string> FeatureIds { get; }

    public int Solids { get; }

    public PlateauClayBounds Bounds { get; }

    public double Volume { get; }

    /// <summary><see cref="PlateauClayFingerprint"/> of the cell about the minimum corner of <see cref="Bounds"/>.</summary>
    public IReadOnlyList<double> Moments { get; }

    /// <summary>
    /// <see cref="PlateauClayDigest"/> of the readback when the cell was created. Null in the plan: JSON without it
    /// never parses, so a shape can't count as unedited before its readback is recorded.
    /// </summary>
    public string? Digest { get; }

    public PlateauClayManifest WithDigest(string digest) => new(Revision, FeatureIds, Solids, Bounds, Volume, Moments, digest);

    /// <summary>The integer version of a manifest this build can't read, such as an earlier one; null otherwise.</summary>
    public static long? UnsupportedVersionOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json!.Length > MaxJsonLength || TryParse(json, out _))
        {
            return null;
        }

        try
        {
            return JToken.Parse(json) is JObject { } obj && obj.Property("version", StringComparison.Ordinal)?.Value is JValue { Type: JTokenType.Integer } version
                ? version.Value<long>()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson()
    {
        StringBuilder builder = new StringBuilder();
        using (StringWriter text = new StringWriter(builder, CultureInfo.InvariantCulture))
        using (JsonTextWriter writer = new JsonTextWriter(text) { Formatting = Formatting.None })
        {
            writer.WriteStartObject();
            writer.WritePropertyName("version");
            writer.WriteValue(CurrentVersion);
            writer.WritePropertyName("revision");
            writer.WriteValue(Revision);
            writer.WritePropertyName("features");
            writer.WriteStartArray();
            foreach (string id in FeatureIds)
            {
                writer.WriteValue(id);
            }

            writer.WriteEndArray();
            writer.WritePropertyName("solids");
            writer.WriteValue(Solids);
            writer.WritePropertyName("bounds");
            writer.WriteStartArray();
            foreach (double value in Bounds.ToArray())
            {
                writer.WriteValue(value);
            }

            writer.WriteEndArray();
            writer.WritePropertyName("volume");
            writer.WriteValue(Volume);
            writer.WritePropertyName("moments");
            writer.WriteStartArray();
            foreach (double value in Moments)
            {
                writer.WriteValue(value);
            }

            writer.WriteEndArray();
            if (Digest is not null)
            {
                writer.WritePropertyName("digest");
                writer.WriteValue(Digest);
            }

            writer.WriteEndObject();
        }

        return builder.ToString();
    }

    /// <summary>Strict: exactly these eight properties, the current version, SHA-256 revision and digest, sorted distinct ids, finite numbers.</summary>
    public static bool TryParse(string? json, out PlateauClayManifest? manifest)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(json) || json!.Length > MaxJsonLength)
        {
            return false;
        }

        JObject obj;
        try
        {
            using JsonTextReader reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Double };
            JToken token = JToken.ReadFrom(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (token is not JObject parsed || reader.Read())
            {
                return false;
            }

            obj = parsed;
        }
        catch (JsonException)
        {
            return false;
        }

        if (obj.Count != PropertyOrder.Length || PropertyOrder.Any(name => obj.Property(name, StringComparison.Ordinal) is null))
        {
            return false;
        }

        if (obj["version"]!.Type != JTokenType.Integer || obj["version"]!.Value<long>() != CurrentVersion
            || obj["revision"]!.Type != JTokenType.String || !PlateauContextOwnership.IsRevision(obj["revision"]!.Value<string>())
            || obj["features"] is not JArray features || features.Any(f => f.Type != JTokenType.String || string.IsNullOrEmpty(f.Value<string>()))
            || obj["solids"]!.Type != JTokenType.Integer || obj["solids"]!.Value<long>() < 1 || obj["solids"]!.Value<long>() > int.MaxValue
            || obj["bounds"] is not JArray bounds || bounds.Count != 6 || bounds.Any(b => !IsNumber(b))
            || !IsNumber(obj["volume"]!)
            || obj["moments"] is not JArray moments || moments.Count != PlateauClayFingerprint.Length || moments.Any(v => !IsNumber(v))
            || obj["digest"]!.Type != JTokenType.String || !PlateauContextOwnership.IsRevision(obj["digest"]!.Value<string>()))
        {
            return false;
        }

        List<string> ids = features.Select(f => f.Value<string>()!).ToList();
        if (ids.Count == 0 || !ids.SequenceEqual(ids.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
        {
            return false;
        }

        double[] b = bounds.Select(v => v.Value<double>()).ToArray();
        double volume = obj["volume"]!.Value<double>();
        double[] fingerprint = moments.Select(v => v.Value<double>()).ToArray();
        if (b.Concat(fingerprint).Concat(new[] { volume }).Any(v => double.IsNaN(v) || double.IsInfinity(v)))
        {
            return false;
        }

        manifest = new PlateauClayManifest(
            obj["revision"]!.Value<string>()!,
            ids,
            (int)obj["solids"]!.Value<long>(),
            new PlateauClayBounds(b[0], b[1], b[2], b[3], b[4], b[5]),
            volume,
            fingerprint,
            obj["digest"]!.Value<string>()!);
        return true;
    }

    private static bool IsNumber(JToken token) => token.Type == JTokenType.Float || token.Type == JTokenType.Integer;
}

/// <summary>One DirectShape: every member of one tile, layer and grid cell, with one material.</summary>
internal sealed class PlateauClayCell
{
    public const string ProcessingVersion = "plateau-clay-cell/1";

    public PlateauClayCell(string tileId, PlateauFeatureType featureType, (long X, long Y) cell, IReadOnlyList<PlateauClayMember> members)
    {
        TileId = tileId;
        FeatureType = featureType;
        Cell = cell;
        Members = members
            .OrderBy(m => m.FeatureId, StringComparer.Ordinal)
            .ThenBy(m => m.CanonicalText(), StringComparer.Ordinal)
            .ToList();
        Identity = new PlateauContextIdentity(PlateauClayGrid.ContextId, PlateauClayGrid.LayerOf(featureType), PlateauClayGrid.Partition(tileId, cell));

        StringBuilder text = new StringBuilder();
        text.Append("layer=").Append(Identity.Layer).Append("\npartition=").Append(Identity.Partition)
            .Append("\nmembers=").Append(Members.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (PlateauClayMember member in Members)
        {
            text.Append(member.CanonicalText());
        }

        Revision = PlateauContextOwnership.ComputeRevision(ProcessingVersion, text.ToString());
        PlateauClayBounds bounds = BoundsOf(Members);
        Manifest = new PlateauClayManifest(
            Revision,
            Members.Select(m => BaseFeatureId(m.FeatureId)).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList(),
            Members.Count,
            bounds,
            Members.Sum(m => m.Volume()),
            PlateauClayFingerprint.Of(Members.Select(m => m.WallTriangles()), (bounds.MinX, bounds.MinY, bounds.MinZ)));
    }

    public string TileId { get; }

    public PlateauFeatureType FeatureType { get; }

    public (long X, long Y) Cell { get; }

    public PlateauContextIdentity Identity { get; }

    public IReadOnlyList<PlateauClayMember> Members { get; }

    public string Revision { get; }

    public PlateauClayManifest Manifest { get; }

    public string DisplayName => string.Format(
        CultureInfo.InvariantCulture, "PLATEAU {0} {1} {2},{3}", TileId, FeatureType.GetPluralDisplayName(), Cell.X, Cell.Y);

    /// <summary>The source feature a member came from: clipped pieces (<c>:partN</c>, <c>#N</c>) and bridge parts (<c>::N</c>) share it.</summary>
    internal static string BaseFeatureId(string memberId)
    {
        string id = memberId;
        int hash = id.LastIndexOf('#');
        if (hash > 0 && IsDigits(id, hash + 1)) id = id.Substring(0, hash);
        int part = id.LastIndexOf(":part", StringComparison.Ordinal);
        if (part > 0 && IsDigits(id, part + 5)) id = id.Substring(0, part);
        int bridge = id.LastIndexOf("::", StringComparison.Ordinal);
        if (bridge > 0 && IsDigits(id, bridge + 2)) id = id.Substring(0, bridge);
        return id;
    }

    private static bool IsDigits(string text, int start)
        => start < text.Length && text.Skip(start).All(c => c >= '0' && c <= '9');

    private static PlateauClayBounds BoundsOf(IReadOnlyList<PlateauClayMember> members)
    {
        IEnumerable<(double XFeet, double YFeet)> points = members.SelectMany(m => m.Profile.OuterRingFeet).ToList();
        return new PlateauClayBounds(
            points.Min(p => p.XFeet),
            points.Min(p => p.YFeet),
            members.Min(m => m.BaseElevationFeet),
            points.Max(p => p.XFeet),
            points.Max(p => p.YFeet),
            members.Max(m => m.BaseElevationFeet + m.HeightFeet));
    }
}

/// <summary>Every planned cell of one tile and feature kind. Cells of a scope are replaced together or not at all.</summary>
internal sealed class PlateauClayScope
{
    public PlateauClayScope(
        string tileId,
        PlateauFeatureType featureType,
        IReadOnlyList<PlateauClayCell> cells,
        IReadOnlyList<string> incompleteReasons,
        bool perFeatureOnly,
        IReadOnlyList<ContextShapePlan> sourceShapes)
    {
        TileId = tileId;
        FeatureType = featureType;
        Cells = cells;
        IncompleteReasons = incompleteReasons;
        PerFeatureOnly = perFeatureOnly;
        SourceShapes = sourceShapes;
    }

    public string TileId { get; }

    public PlateauFeatureType FeatureType { get; }

    public string Layer => PlateauClayGrid.LayerOf(FeatureType);

    public IReadOnlyList<PlateauClayCell> Cells { get; }

    /// <summary>Why the planned cells may miss source features. Empty when the scope is complete.</summary>
    public IReadOnlyList<string> IncompleteReasons { get; }

    public bool IsComplete => IncompleteReasons.Count == 0;

    /// <summary>Shapes that are not lightweight extrusions; such a scope keeps the per-feature lifecycle.</summary>
    public bool PerFeatureOnly { get; }

    /// <summary>The plan's shapes for this scope, for the per-feature lifecycle.</summary>
    public IReadOnlyList<ContextShapePlan> SourceShapes { get; }

    public string Label => string.Format(CultureInfo.InvariantCulture, "{0} in tile {1}", FeatureType.GetPluralDisplayName().ToLowerInvariant(), TileId);

    public bool Contains(PlateauContextIdentity identity)
        => string.Equals(identity.ContextId, PlateauClayGrid.ContextId, StringComparison.Ordinal)
            && string.Equals(identity.Layer, Layer, StringComparison.Ordinal)
            && PlateauClayGrid.TryParsePartition(identity.Partition, out string tileId, out _)
            && string.Equals(tileId, TileId, StringComparison.Ordinal);
}

internal sealed class PlateauClayCellPlan
{
    public PlateauClayCellPlan(ContextImportPlan source, IReadOnlyList<PlateauClayScope> scopes, IReadOnlyList<string> warnings)
    {
        Source = source;
        Scopes = scopes;
        Warnings = warnings;
    }

    public ContextImportPlan Source { get; }

    public IReadOnlyList<PlateauClayScope> Scopes { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>
/// Turns a lightweight local import plan into clay cells: one DirectShape per tile, 200 m project cell and
/// layer. Buildings and bridges go whole to the cell of a deterministic interior point; area surfaces are
/// clipped at cell edges, keeping holes. Base elevation and height carry over unchanged. Pure.
/// </summary>
internal static class PlateauClayCellPlanner
{
    /// <summary>Clipped slivers smaller than this (square feet) are numerical noise from cutting on a cell edge.</summary>
    internal const double SliverAreaSquareFeet = 1e-6d;

    public static PlateauClayCellPlan Plan(ContextImportPlan plan, double minSegmentLengthFeet, PlateauFootprintSanitizer? sanitizer = null)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        sanitizer ??= new PlateauFootprintSanitizer();
        GeometryFactory factory = new GeometryFactory();
        List<string> warnings = new List<string>();
        HashSet<(string, PlateauFeatureType)> skipped = new HashSet<(string, PlateauFeatureType)>(plan.SkippedFeatures);

        // A tile layer whose every feature was skipped still gets a scope: it is incomplete, never silently absent.
        ILookup<(string TileId, PlateauFeatureType Type), ContextShapePlan> byScope = plan.Shapes.ToLookup(s => (s.TileId, s.FeatureType));
        List<PlateauClayScope> scopes = new List<PlateauClayScope>();
        foreach ((string tileId, PlateauFeatureType type) in byScope.Select(g => g.Key)
                     .Concat(plan.SkippedFeatures)
                     .Distinct()
                     .OrderBy(k => k.Item1, StringComparer.Ordinal)
                     .ThenBy(k => k.Item2))
        {
            List<ContextShapePlan> shapes = byScope[(tileId, type)].ToList();
            List<string> reasons = new List<string>();
            if (plan.IncompleteScan) reasons.Add("the source scan reported problems");
            if (skipped.Contains((tileId, type))) reasons.Add("some features could not be prepared");

            bool perFeatureOnly = shapes.Any(s => s.GeometryMode != PlateauGeometryImportMode.LightweightExtrusion);
            List<PlateauClayCell> cells = new List<PlateauClayCell>();
            if (!perFeatureOnly)
            {
                Dictionary<(long, long), List<PlateauClayMember>> byCell = new Dictionary<(long, long), List<PlateauClayMember>>();
                foreach (var placed in PlaceMembers(shapes, type, factory, minSegmentLengthFeet, sanitizer, warnings, reasons))
                {
                    if (!byCell.TryGetValue(placed.Cell, out List<PlateauClayMember>? members))
                    {
                        members = new List<PlateauClayMember>();
                        byCell[placed.Cell] = members;
                    }

                    members.Add(placed.Member);
                }

                foreach (KeyValuePair<(long, long), List<PlateauClayMember>> entry in byCell.OrderBy(e => e.Key.Item1).ThenBy(e => e.Key.Item2))
                {
                    PlateauClayCell cell = new PlateauClayCell(tileId, type, entry.Key, entry.Value);
                    if (cell.Manifest.WithDigest(new string('0', 64)).ToJson().Length > PlateauClayManifest.MaxJsonLength)
                    {
                        reasons.Add($"cell {entry.Key.Item1},{entry.Key.Item2} holds too many features to record");
                        continue;
                    }

                    cells.Add(cell);
                }
            }

            scopes.Add(new PlateauClayScope(tileId, type, cells, reasons, perFeatureOnly, shapes));
        }

        return new PlateauClayCellPlan(plan, scopes, warnings);
    }

    /// <summary>
    /// The members of every shape and their cells. Buildings and bridges go whole to the anchor of their structure.
    /// An area surface is clipped only when its sanitized pieces cover exactly the area of the sanitized whole
    /// shape; otherwise it goes whole to its anchor cell, so a cut never loses a hole or a piece that sanitizing
    /// the whole shape keeps. A shape with no valid footprint is reported in <paramref name="reasons"/>, which
    /// makes its scope incomplete.
    /// </summary>
    internal static IReadOnlyList<((long X, long Y) Cell, PlateauClayMember Member)> PlaceMembers(
        IReadOnlyList<ContextShapePlan> shapes,
        PlateauFeatureType type,
        GeometryFactory factory,
        double minSegmentLengthFeet,
        PlateauFootprintSanitizer sanitizer,
        ICollection<string> warnings,
        ICollection<string> reasons)
    {
        List<((long X, long Y) Cell, PlateauClayMember Member)> placed = new List<((long X, long Y), PlateauClayMember)>();
        if (PlateauClayGrid.KeepsWhole(type))
        {
            foreach (((long X, long Y) cell, ContextShapePlan shape) in Structures(shapes, factory))
            {
                if (TryMember(shape, minSegmentLengthFeet, sanitizer, warnings, out PlateauClayMember? member))
                {
                    RequireEveryHole(shape, member!, reasons);
                    placed.Add((cell, member!));
                }
                else
                {
                    reasons.Add($"'{shape.SourceFeatureId}' has no valid footprint");
                }
            }

            return placed;
        }

        foreach (ContextShapePlan shape in shapes)
        {
            List<string> wholeWarnings = new List<string>();
            if (!TryMember(shape, minSegmentLengthFeet, sanitizer, wholeWarnings, out PlateauClayMember? whole))
            {
                foreach (string warning in wholeWarnings) warnings.Add(warning);
                reasons.Add($"'{shape.SourceFeatureId}' has no valid footprint");
                continue;
            }

            // A cut is used only when it covers the whole shape's area, so the whole shape decides whether a hole was lost.
            RequireEveryHole(shape, whole!, reasons);
            List<string> pieceWarnings = new List<string>();
            List<((long X, long Y) Cell, PlateauClayMember Member)>? cut = Cut(shape, factory, minSegmentLengthFeet, sanitizer, pieceWarnings);
            double wholeArea = Area(whole!);
            if (cut is not null && Math.Abs(cut.Sum(c => Area(c.Member)) - wholeArea) <= Math.Max(SliverAreaSquareFeet, wholeArea * 1e-9d))
            {
                foreach (string warning in pieceWarnings) warnings.Add(warning);
                placed.AddRange(cut);
            }
            else
            {
                foreach (string warning in wholeWarnings) warnings.Add(warning);
                placed.Add((AnchorCell(shape, factory), whole!));
            }
        }

        return placed;
    }

    private static double Area(PlateauClayMember member) => member.Volume() / member.HeightFeet;

    /// <summary>
    /// Sanitizing at Revit's short-curve tolerance drops a hole too narrow to build. For the opt-in themes that would
    /// replace a lake with one that has lost its island, so the scope is incomplete and keeps its earlier cells.
    /// </summary>
    private static void RequireEveryHole(ContextShapePlan shape, PlateauClayMember member, ICollection<string> reasons)
    {
        int lost = shape.InteriorFootprintRingsFeet.Count - member.Profile.InteriorRingsFeet.Count;
        if (lost > 0 && shape.FeatureType.IsExtendedLocalTheme())
        {
            reasons.Add($"'{shape.SourceFeatureId}' lost {lost} interior loop(s) that Revit's short-curve tolerance can't keep");
        }
    }

    /// <summary>Parts of one structure (bridge decks) stay together, at the anchor of the largest part.</summary>
    private static IEnumerable<((long X, long Y) Cell, ContextShapePlan Shape)> Structures(IReadOnlyList<ContextShapePlan> shapes, GeometryFactory factory)
    {
        foreach (IGrouping<string, ContextShapePlan> structure in shapes
                     .GroupBy(s => PlateauClayCell.BaseFeatureId(s.SourceFeatureId), StringComparer.Ordinal)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            ContextShapePlan anchor = structure
                .OrderByDescending(s => Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(s.FootprintPointsFeet.ToList())))
                .ThenBy(s => s.SourceFeatureId, StringComparer.Ordinal)
                .First();
            (long, long) cell = AnchorCell(anchor, factory);
            foreach (ContextShapePlan shape in structure)
            {
                yield return (cell, shape);
            }
        }
    }

    /// <summary>
    /// The sanitized members of an area surface cut at cell edges. Null when it is not cut (one cell, or invalid)
    /// or a piece has no valid footprint; the caller then keeps it whole.
    /// </summary>
    private static List<((long X, long Y) Cell, PlateauClayMember Member)>? Cut(
        ContextShapePlan shape, GeometryFactory factory, double minSegmentLengthFeet, PlateauFootprintSanitizer sanitizer, ICollection<string> warnings)
    {
        Polygon? polygon = TryPolygon(shape, factory);
        if (polygon is null || !polygon.IsValid)
        {
            // Clipping an invalid polygon could change it; keep it whole instead.
            return null;
        }

        Envelope envelope = polygon.EnvelopeInternal;
        (long X, long Y) low = PlateauClayGrid.CellOf(envelope.MinX, envelope.MinY);
        (long X, long Y) high = PlateauClayGrid.CellOf(envelope.MaxX, envelope.MaxY);
        if (low.Equals(high))
        {
            return null;
        }

        List<((long, long) Cell, ContextShapePlan Piece)>? pieces = TryClip(shape, polygon, low, high, factory);
        if (pieces is null)
        {
            return null;
        }

        List<((long X, long Y) Cell, PlateauClayMember Member)> members = new List<((long X, long Y), PlateauClayMember)>();
        foreach (((long, long) cell, ContextShapePlan piece) in pieces)
        {
            if (!TryMember(piece, minSegmentLengthFeet, sanitizer, warnings, out PlateauClayMember? member))
            {
                return null;
            }

            members.Add((cell, member!));
        }

        return members;
    }

    private static List<((long, long) Cell, ContextShapePlan Piece)>? TryClip(
        ContextShapePlan shape, Polygon polygon, (long X, long Y) low, (long X, long Y) high, GeometryFactory factory)
    {
        List<((long, long), ContextShapePlan)> pieces = new List<((long, long), ContextShapePlan)>();
        try
        {
            for (long x = low.X; x <= high.X; x++)
            {
                for (long y = low.Y; y <= high.Y; y++)
                {
                    Geometry clipped = polygon.Intersection(PlateauClayGrid.Square((x, y), factory));
                    List<Polygon> parts = ContextGeometryBuilder.CollectAreaPolygons(clipped)
                        .Where(p => p.Area > SliverAreaSquareFeet)
                        .OrderBy(p => p.EnvelopeInternal.MinX).ThenBy(p => p.EnvelopeInternal.MinY)
                        .ToList();
                    for (int index = 0; index < parts.Count; index++)
                    {
                        string id = parts.Count == 1 ? shape.SourceFeatureId : shape.SourceFeatureId + "#" + (index + 1).ToString(CultureInfo.InvariantCulture);
                        pieces.Add(((x, y), PieceOf(shape, parts[index], id)));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            return null;
        }

        // The pieces must cover the source: anything else means the cut lost geometry.
        double covered = pieces.Sum(p => Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(p.Item2.FootprintPointsFeet.ToList()))
            - p.Item2.InteriorFootprintRingsFeet.Sum(h => Math.Abs(PlateauExtrusionProfileBuilder.ComputeSignedArea(h.ToList()))));
        return Math.Abs(covered - polygon.Area) <= Math.Max(1e-6d, polygon.Area * 1e-9d) ? pieces : null;
    }

    private static ContextShapePlan PieceOf(ContextShapePlan shape, Polygon part, string id) => new ContextShapePlan
    {
        DisplayName = shape.DisplayName,
        SourceFeatureId = id,
        FeatureType = shape.FeatureType,
        TileId = shape.TileId,
        SourceFilePath = shape.SourceFilePath,
        GeometryMode = shape.GeometryMode,
        SurfaceCount = shape.SurfaceCount,
        FootprintPointsFeet = Ring(part.ExteriorRing),
        InteriorFootprintRingsFeet = part.InteriorRings.Select(r => (IReadOnlyCollection<(double XFeet, double YFeet)>)Ring(r)).ToArray(),
        BaseElevationFeet = shape.BaseElevationFeet,
        HeightFeet = shape.HeightFeet,
        ClassCode = shape.ClassCode,
        ClassName = shape.ClassName
    };

    private static (double XFeet, double YFeet)[] Ring(LineString ring)
        => ring.Coordinates.Take(ring.Coordinates.Length - 1).Select(c => (c.X, c.Y)).ToArray();

    private static (long X, long Y) AnchorCell(ContextShapePlan shape, GeometryFactory factory)
    {
        Coordinate? point = null;
        try
        {
            Polygon? polygon = TryPolygon(shape, factory);
            Point? interior = polygon?.InteriorPoint;
            if (interior is not null && !interior.IsEmpty)
            {
                point = interior.Coordinate;
            }
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
        }

        if (point is null)
        {
            List<(double XFeet, double YFeet)> ring = shape.FootprintPointsFeet.ToList();
            point = ring.Count == 0
                ? new Coordinate(0, 0)
                : new Coordinate((ring.Min(p => p.XFeet) + ring.Max(p => p.XFeet)) / 2, (ring.Min(p => p.YFeet) + ring.Max(p => p.YFeet)) / 2);
        }

        return PlateauClayGrid.CellOf(point.X, point.Y);
    }

    private static Polygon? TryPolygon(ContextShapePlan shape, GeometryFactory factory)
    {
        try
        {
            LinearRing? shell = PlateauPolygonHelpers.CreateLinearRing(factory, shape.FootprintPointsFeet.Select(p => (p.XFeet, p.YFeet)).ToList());
            if (shell is null)
            {
                return null;
            }

            List<LinearRing> holes = new List<LinearRing>();
            foreach (IReadOnlyCollection<(double XFeet, double YFeet)> hole in shape.InteriorFootprintRingsFeet)
            {
                LinearRing? ring = PlateauPolygonHelpers.CreateLinearRing(factory, hole.Select(p => (p.XFeet, p.YFeet)).ToList());
                if (ring is null)
                {
                    return null;
                }

                holes.Add(ring);
            }

            return factory.CreatePolygon(shell, holes.ToArray());
        }
        catch (Exception ex) when (ex is TopologyException || ex is ArgumentException || ex is InvalidOperationException)
        {
            return null;
        }
    }

    private static bool TryMember(ContextShapePlan piece, double minSegmentLengthFeet, PlateauFootprintSanitizer sanitizer, ICollection<string> warnings, out PlateauClayMember? member)
    {
        member = null;
        if (!IsFinite(piece.BaseElevationFeet) || !IsFinite(piece.HeightFeet) || piece.HeightFeet <= 0
            || !PlateauExtrusionProfileBuilder.TryBuildProfile(piece, sanitizer, minSegmentLengthFeet, warnings, piece.SourceFeatureId, out PlateauExtrusionProfile? profile)
            || profile is null)
        {
            return false;
        }

        member = new PlateauClayMember(piece.SourceFeatureId, profile, piece.BaseElevationFeet, piece.HeightFeet);
        return true;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
