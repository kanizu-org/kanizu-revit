using System;
using System.Collections.Generic;
using System.Globalization;

namespace RevitGeoSuite.Core.Plateau.Gsi;

/// <summary>
/// A public GSI elevation tile layer (地理院 標高タイル), ordered from the finest to the coarsest.
/// See https://maps.gsi.go.jp/development/demtile.html.
/// </summary>
public enum GsiDemLayer
{
    /// <summary>5 m airborne laser DEM, <c>dem5a</c> at z15.</summary>
    Dem5a,

    /// <summary>5 m photogrammetry DEM, <c>dem5b</c> at z15.</summary>
    Dem5b,

    /// <summary>10 m nationwide DEM10B, published as <c>dem</c> at z14.</summary>
    Dem10b,
}

/// <summary>URLs, zooms and cache folders of the GSI DEM layers, as in Kanizu's <c>gsi_dem.rs</c>.</summary>
public static class GsiDemLayers
{
    /// <summary>Every tile is 256 rows of 256 comma-separated cells.</summary>
    public const int TileSize = 256;

    /// <summary>The largest tile body that is read, from the network or the cache (2 MiB).</summary>
    public const int MaxTileBytes = 2 * 1024 * 1024;

    /// <summary>The most z15 tiles one ground may need (about 8 by 8 km at 35° N).</summary>
    public const int MaxTiles = 64;

    /// <summary>The finest first, the order a sample tries them.</summary>
    public static IReadOnlyList<GsiDemLayer> All { get; } = new[] { GsiDemLayer.Dem5a, GsiDemLayer.Dem5b, GsiDemLayer.Dem10b };

    /// <summary>The XYZ path segment: <c>dem5a</c>, <c>dem5b</c> or <c>dem</c>.</summary>
    public static string PathName(GsiDemLayer layer) => layer switch
    {
        GsiDemLayer.Dem5a => "dem5a",
        GsiDemLayer.Dem5b => "dem5b",
        GsiDemLayer.Dem10b => "dem",
        _ => throw new ArgumentOutOfRangeException(nameof(layer)),
    };

    public static int Zoom(GsiDemLayer layer) => layer == GsiDemLayer.Dem10b ? 14 : 15;

    public static double NominalResolutionMeters(GsiDemLayer layer) => layer == GsiDemLayer.Dem10b ? 10d : 5d;

    /// <summary>The cache folder under the Kanizu cache root, shared with the Kanizu app.</summary>
    public static string CacheFolder(GsiDemLayer layer) => layer switch
    {
        GsiDemLayer.Dem5a => "gsi-dem5a",
        GsiDemLayer.Dem5b => "gsi-dem5b",
        GsiDemLayer.Dem10b => "gsi-dem10b",
        _ => throw new ArgumentOutOfRangeException(nameof(layer)),
    };

    public static Uri TileUrl(GsiDemLayer layer, int x, int y) => new Uri(string.Format(
        CultureInfo.InvariantCulture,
        "https://cyberjapandata.gsi.go.jp/xyz/{0}/{1}/{2}/{3}.txt",
        PathName(layer),
        Zoom(layer),
        x,
        y));

    /// <summary>Like <c>dem5a 15/29100/12900</c>, for messages.</summary>
    public static string Describe(GsiDemLayer layer, int x, int y) =>
        string.Format(CultureInfo.InvariantCulture, "{0} {1}/{2}/{3}", PathName(layer), Zoom(layer), x, y);
}

/// <summary>One decoded tile. A cell without an elevation (<c>e</c>, empty or the -9999 sentinel) is NaN, never zero.</summary>
public sealed class GsiDemTile
{
    private const float NodataFloorMeters = -999f;
    private readonly float[] cells;

    private GsiDemTile(GsiDemLayer layer, int x, int y, float[] cells)
    {
        Layer = layer;
        X = x;
        Y = y;
        this.cells = cells;
    }

    public GsiDemLayer Layer { get; }

    public int X { get; }

    public int Y { get; }

    public bool HasNodata
    {
        get
        {
            foreach (float cell in cells)
            {
                if (float.IsNaN(cell)) return true;
            }

            return false;
        }
    }

    /// <summary>The elevation in metres of a cell, or null when it has none or is outside the tile.</summary>
    public double? Value(int column, int row)
    {
        if (column < 0 || row < 0 || column >= GsiDemLayers.TileSize || row >= GsiDemLayers.TileSize)
        {
            return null;
        }

        float value = cells[(row * GsiDemLayers.TileSize) + column];
        return float.IsNaN(value) ? null : value;
    }

    internal bool HasValue(int index) => !float.IsNaN(cells[index]);

    /// <summary>
    /// Parses the published text format: 256 lines of 256 comma-separated elevations in metres. Blank lines are
    /// skipped. Throws <see cref="FormatException"/> for any other shape or an unreadable number.
    /// </summary>
    public static GsiDemTile Parse(GsiDemLayer layer, int x, int y, string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));

        string name = GsiDemLayers.Describe(layer, x, y);
        const int size = GsiDemLayers.TileSize;
        float[] cells = new float[size * size];
        int rows = 0;
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            rows++;
            if (rows > size)
            {
                throw new FormatException($"GSI tile {name} has more than {size} rows.");
            }

            string[] tokens = trimmed.Split(',');
            if (tokens.Length != size)
            {
                throw new FormatException($"GSI tile {name} row {rows} has {tokens.Length} columns, expected {size}.");
            }

            for (int column = 0; column < size; column++)
            {
                cells[((rows - 1) * size) + column] = ParseCell(tokens[column].Trim(), name, rows, column + 1);
            }
        }

        if (rows != size)
        {
            throw new FormatException($"GSI tile {name} has {rows} rows, expected {size}.");
        }

        return new GsiDemTile(layer, x, y, cells);
    }

    private static float ParseCell(string cell, string name, int row, int column)
    {
        if (cell.Length == 0 || string.Equals(cell, "e", StringComparison.OrdinalIgnoreCase))
        {
            return float.NaN;
        }

        if (!float.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
        {
            throw new FormatException($"GSI tile {name} row {row} column {column} has an unreadable elevation '{Shorten(cell)}'.");
        }

        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            throw new FormatException($"GSI tile {name} row {row} column {column} has a non-finite elevation.");
        }

        return value <= NodataFloorMeters ? float.NaN : value;
    }

    private static string Shorten(string value) => value.Length <= 16 ? value : value.Substring(0, 16) + "…";
}
