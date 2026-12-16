using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using RevitGeoSuite.CesiumHandoff;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.UnitFloors;

namespace RevitGeoSuite.FloorPlanExport.Core.GisTools;

/// <summary>
/// The pieces of each floor as the model's previous export numbered them, so that a floor drawn in
/// several pieces keeps each piece's <c>revit_key</c> part number when a piece is added, removed or
/// reshaped. Kanizu keeps the GDB's own values on the row with that key, so a piece that took
/// another piece's number would carry that piece's values (P1-6).
/// </summary>
public sealed class FloorPartHistory
{
    /// <summary>The layer the export writes floors and rooms into.</summary>
    public const string UnitLayerName = "unit";

    /// <summary>
    /// The share of the smaller piece two pieces must overlap by to be the same piece. Pieces that
    /// only touch along an edge, or overlap by a repair sliver, stay apart.
    /// </summary>
    private const double MinimumOverlapShare = 0.01;

    private static readonly GeometryFactory Factory = new();

    private readonly IReadOnlyDictionary<string, List<(int Part, NtsGeometry Outline)>> _pieces;

    private FloorPartHistory(int epsg, IReadOnlyDictionary<string, List<(int Part, NtsGeometry Outline)>> pieces)
    {
        Epsg = epsg;
        _pieces = pieces;
    }

    /// <summary>No previous export: every floor numbers its pieces south to north, then west to east.</summary>
    public static FloorPartHistory None { get; } = new(0, new Dictionary<string, List<(int, NtsGeometry)>>());

    /// <summary>The EPSG code the outlines are in; 0 for <see cref="None"/>.</summary>
    public int Epsg { get; }

    /// <summary>
    /// The history of unit features as an export wrote them, each with its <c>level_id</c>,
    /// <c>revit_key</c> and outline in EPSG:<paramref name="epsg"/>. A feature without a key that
    /// reads as <c>model|UniqueId|part</c> or without a polygon is left out.
    /// </summary>
    public static FloorPartHistory FromFeatures(int epsg, IEnumerable<(string? LevelId, string? RevitKey, NtsGeometry? Outline)> features)
    {
        if (features is null)
        {
            throw new ArgumentNullException(nameof(features));
        }

        var pieces = new Dictionary<string, List<(int, NtsGeometry)>>(StringComparer.Ordinal);
        foreach ((string? levelId, string? revitKey, NtsGeometry? outline) in features)
        {
            if (outline is null || outline.IsEmpty || outline.Area <= 0d ||
                !RevitKey.TryParse(revitKey, out string model, out string uniqueId, out int part))
            {
                continue;
            }

            string key = Key(levelId, model, uniqueId);
            if (!pieces.TryGetValue(key, out List<(int, NtsGeometry)>? list))
            {
                list = new List<(int, NtsGeometry)>();
                pieces.Add(key, list);
            }

            list.Add((part, outline));
        }

        return pieces.Count == 0 ? None : new FloorPartHistory(epsg, pieces);
    }

    /// <summary>
    /// The history the newest version of model <paramref name="modelId"/> in
    /// <paramref name="stationFolder"/> holds, or <see cref="None"/> when the station has no
    /// version of it with GIS output.
    /// </summary>
    public static FloorPartHistory ReadLatest(string? stationFolder, string? modelId, ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(stationFolder) || string.IsNullOrWhiteSpace(modelId))
        {
            return None;
        }

        string? version = CesiumStationFolder.LatestVersion(stationFolder!, modelId!);
        return version is null ? None : ReadVersion(version, warnings);
    }

    /// <summary>
    /// The unit features of every GeoPackage at the top of <paramref name="versionDirectory"/>'s
    /// <c>gis</c> folder. A GeoPackage that cannot be read, or that has a keyed unit whose geometry
    /// cannot be read, is skipped with a warning, so its floors number their pieces as if exported
    /// for the first time. GeoPackages in different CRSs give no history at all.
    /// </summary>
    public static FloorPartHistory ReadVersion(string versionDirectory, ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(versionDirectory))
        {
            throw new ArgumentException("A version folder is required.", nameof(versionDirectory));
        }

        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        string gis = new CesiumPackageLayout(versionDirectory).GisDirectory;
        List<string> files;
        try
        {
            files = Directory.Exists(gis)
                ? Directory.EnumerateFiles(gis, "*.gpkg", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add(Unread(gis, ex.Message));
            return None;
        }

        var features = new List<(string?, string?, NtsGeometry?)>();
        int? epsg = null;
        foreach (string file in files)
        {
            GisFeatureTable table;
            try
            {
                if (!GeoPackageFeatureReader.ListTables(file).Any(info => string.Equals(info.Name, UnitLayerName, StringComparison.Ordinal)))
                {
                    continue;
                }

                table = GeoPackageFeatureReader.Read(file, UnitLayerName);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or InvalidCastException or FormatException)
            {
                warnings.Add(Unread(file, ex.Message));
                continue;
            }

            // A floor whose pieces are only partly known would give a remaining piece's number to a
            // new one, so a file with an unreadable unit is used not at all.
            string? unreadable = table.Warnings.FirstOrDefault() ?? table.Features
                .Where(feature => feature.Geometry is null && RevitKey.TryParse(Attribute(feature, RevitKey.AttributeName), out _, out _, out _))
                .Select(feature => string.Format(CultureInfo.InvariantCulture, "row {0} has no readable geometry", feature.Fid))
                .FirstOrDefault();
            if (unreadable is not null)
            {
                warnings.Add(Unread(file, unreadable));
                continue;
            }

            int fileEpsg = table.SourceEpsg ?? 0;
            if (fileEpsg <= 0 || (epsg.HasValue && epsg.Value != fileEpsg))
            {
                string crs = fileEpsg <= 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0} names no EPSG code", Path.GetFileName(file))
                    : string.Format(CultureInfo.InvariantCulture, "{0} is in EPSG:{1}, an earlier one in EPSG:{2}", Path.GetFileName(file), fileEpsg, epsg);
                warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "The previous export's GeoPackages do not share one known CRS ({0}), so floors drawn in several pieces were numbered as on a first export. Kanizu may keep GDB values with another piece of such a floor.",
                    crs));
                return None;
            }

            epsg = fileEpsg;
            features.AddRange(table.Features.Select(feature => (
                Attribute(feature, "level_id"),
                Attribute(feature, RevitKey.AttributeName),
                feature.Geometry)));
        }

        return epsg.HasValue ? FromFeatures(epsg.Value, features) : None;
    }

    /// <summary>
    /// This history when its outlines lie in the frame the export draws floors in: the output
    /// EPSG:<paramref name="outputEpsg"/>, written without reprojection. Otherwise
    /// <see cref="None"/>, with a warning.
    /// </summary>
    public FloorPartHistory ForOutput(int outputEpsg, bool reprojected, ICollection<string> warnings)
    {
        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        if (ReferenceEquals(this, None))
        {
            return None;
        }

        if (!reprojected && Epsg == outputEpsg)
        {
            return this;
        }

        warnings.Add(string.Format(
            CultureInfo.InvariantCulture,
            "The previous export is in EPSG:{0} and this one {1} EPSG:{2}, so floors drawn in several pieces were numbered as on a first export. Kanizu may keep GDB values with another piece of such a floor.",
            Epsg,
            reprojected ? "is reprojected to" : "is in",
            outputEpsg));
        return None;
    }

    /// <summary>
    /// Numbering for one export. Each view of the export numbers the floors it shows, and a view
    /// can show pieces an earlier view of the same level also showed.
    /// </summary>
    public FloorPartNumbering StartExport() => new(this);

    /// <summary>
    /// The key a floor's pieces are numbered under, or null when the floor has no model key or
    /// UniqueId and so no <c>revit_key</c>.
    /// </summary>
    internal static string? FloorKey(string? levelId, string? modelKey, string? uniqueId) =>
        string.IsNullOrWhiteSpace(modelKey) || string.IsNullOrWhiteSpace(uniqueId)
            ? null
            : Key(levelId, modelKey!.Trim(), uniqueId!.Trim());

    /// <summary>
    /// The part number of each of <paramref name="pieces"/>, the pieces of floor
    /// <paramref name="floorKey"/> that one view shows. <paramref name="claimed"/> holds the numbers
    /// earlier views of this export gave the floor. A piece that overlaps a piece of the floor in
    /// the previous export takes its number unless an earlier view claimed it, largest overlap
    /// first. The other pieces take the lowest numbers that no piece of the floor had in the
    /// previous export and no earlier view claimed, south to north, then west to east, so a floor
    /// with no history is numbered as before (0, 1, 2 ...). A new piece that took an earlier
    /// number would take that piece's GDB values.
    /// </summary>
    internal int[] Number(string? floorKey, IReadOnlyList<Polygon2D> pieces, IReadOnlyCollection<int> claimed)
    {
        int count = pieces.Count;
        int[] southToNorth = Enumerable.Range(0, count)
            .Select(index => (Index: index, Centroid: DisplayPointCalculator.CalculateCentroid(pieces[index])))
            .OrderBy(piece => piece.Centroid.Y)
            .ThenBy(piece => piece.Centroid.X)
            .Select(piece => piece.Index)
            .ToArray();
        int[] rank = new int[count];
        for (int position = 0; position < count; position++)
        {
            rank[southToNorth[position]] = position;
        }

        int[] parts = Enumerable.Repeat(-1, count).ToArray();
        var taken = new HashSet<int>(claimed);
        if (count > 0 && floorKey is not null && _pieces.TryGetValue(floorKey, out List<(int Part, NtsGeometry Outline)>? previous))
        {
            var reserved = new HashSet<int>(previous.Select(piece => piece.Part));
            var matches = new List<(int Index, int Part, double Overlap)>();
            for (int index = 0; index < count; index++)
            {
                NtsGeometry? outline = ToGeometry(pieces[index]);
                if (outline is null)
                {
                    continue;
                }

                foreach ((int part, NtsGeometry earlier) in previous)
                {
                    double overlap = OverlapArea(outline, earlier);
                    if (overlap > 0d && overlap >= MinimumOverlapShare * Math.Min(outline.Area, earlier.Area))
                    {
                        matches.Add((index, part, overlap));
                    }
                }
            }

            foreach ((int index, int part, _) in matches
                .OrderByDescending(match => match.Overlap)
                .ThenBy(match => rank[match.Index])
                .ThenBy(match => match.Part))
            {
                if (parts[index] < 0 && !taken.Contains(part))
                {
                    parts[index] = part;
                    taken.Add(part);
                }
            }

            taken.UnionWith(reserved);
        }

        int next = 0;
        foreach (int index in southToNorth)
        {
            if (parts[index] >= 0)
            {
                continue;
            }

            while (taken.Contains(next))
            {
                next++;
            }

            parts[index] = next;
            taken.Add(next);
        }

        return parts;
    }

    private static string Key(string? levelId, string model, string uniqueId) =>
        string.Concat((levelId ?? string.Empty).Trim(), "\u001f", model, RevitKey.Separator.ToString(), uniqueId);

    private static string? Attribute(GisFeature feature, string name) =>
        feature.Attributes.TryGetValue(name, out string? value) ? value : null;

    private static string Unread(string path, string reason) => string.Format(
        CultureInfo.InvariantCulture,
        "The previous export's {0} could not be read ({1}), so its floors drawn in several pieces were numbered as on a first export. Kanizu may keep GDB values with another piece of such a floor.",
        Path.GetFileName(path),
        reason);

    private static double OverlapArea(NtsGeometry current, NtsGeometry earlier)
    {
        try
        {
            return current.Intersection(Valid(earlier)).Area;
        }
        catch (TopologyException)
        {
            return 0d;
        }
    }

    private static NtsGeometry Valid(NtsGeometry geometry) => geometry.IsValid ? geometry : geometry.Buffer(0d);

    private static NtsGeometry? ToGeometry(Polygon2D polygon)
    {
        LinearRing? shell = Ring(polygon.ExteriorRing);
        if (shell is null)
        {
            return null;
        }

        LinearRing[] holes = polygon.InteriorRings
            .Select(Ring)
            .Where(ring => ring is not null)
            .Cast<LinearRing>()
            .ToArray();
        NtsGeometry geometry = Valid(Factory.CreatePolygon(shell, holes));
        return geometry.IsEmpty || geometry.Area <= 0d ? null : geometry;
    }

    private static LinearRing? Ring(IReadOnlyList<Point2D> points)
    {
        List<Coordinate> coordinates = points.Select(point => new Coordinate(point.X, point.Y)).ToList();
        if (coordinates.Count > 0 && !coordinates[0].Equals2D(coordinates[coordinates.Count - 1]))
        {
            coordinates.Add(coordinates[0].Copy());
        }

        return coordinates.Count < 4 ? null : Factory.CreateLinearRing(coordinates.ToArray());
    }
}
