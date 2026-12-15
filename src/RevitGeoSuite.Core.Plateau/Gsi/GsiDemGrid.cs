using System;
using System.Collections.Generic;

namespace RevitGeoSuite.Core.Plateau.Gsi;

/// <summary>Web Mercator XYZ tile arithmetic, as in Kanizu's <c>gsi_tiles.rs</c>.</summary>
public static class GsiTileMath
{
    private const double MaxLatitude = 85.051128;

    /// <summary>
    /// The <c>(x, y)</c> of every tile at <paramref name="zoom"/> that covers the lon/lat box. The count is checked
    /// against <paramref name="maxTiles"/> before any list is made; a larger area throws <see cref="GsiDemException"/>.
    /// </summary>
    public static IReadOnlyList<(int X, int Y)> Covering(double west, double south, double east, double north, int zoom, int maxTiles)
    {
        if (!IsFinite(west) || !IsFinite(south) || !IsFinite(east) || !IsFinite(north))
        {
            throw new GsiDemException(GsiDemFailure.AreaTooLarge, "The ground area's bounds are not finite numbers.");
        }

        int n = 1 << zoom;
        int x0 = Column(Math.Min(west, east), n), x1 = Column(Math.Max(west, east), n);
        int y0 = Row(Math.Max(south, north), n), y1 = Row(Math.Min(south, north), n);
        long count = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
        if (count > maxTiles)
        {
            throw new GsiDemException(
                GsiDemFailure.AreaTooLarge,
                $"This ground needs {count} GSI elevation tiles, more than the {maxTiles} allowed. Use a smaller radius.");
        }

        var tiles = new List<(int X, int Y)>((int)count);
        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                tiles.Add((x, y));
            }
        }

        return tiles;
    }

    /// <summary>West, south, east and north of a tile in degrees.</summary>
    public static (double West, double South, double East, double North) TileBounds(int zoom, int x, int y)
    {
        double n = 1 << zoom;
        static double Latitude(double row, double n) => Math.Atan(Math.Sinh(Math.PI * (1d - (2d * row / n)))) * 180d / Math.PI;
        return (x / n * 360d - 180d, Latitude(y + 1, n), (x + 1) / n * 360d - 180d, Latitude(y, n));
    }

    /// <summary>Fractional tile coordinates of a point at <paramref name="zoom"/>.</summary>
    internal static (double X, double Y) Fractional(double longitude, double latitude, int zoom)
    {
        double n = 1 << zoom;
        double x = Clamp((longitude + 180d) / 360d * n, 0d, n);
        double latRad = Clamp(latitude, -MaxLatitude, MaxLatitude) * Math.PI / 180d;
        double y = Clamp((1d - (Asinh(Math.Tan(latRad)) / Math.PI)) * 0.5d * n, 0d, n);
        return (x, y);
    }

    private static int Column(double longitude, int n) =>
        (int)Clamp(Math.Floor((longitude + 180d) / 360d * n), 0d, n - 1);

    private static int Row(double latitude, int n)
    {
        double latRad = Clamp(latitude, -MaxLatitude, MaxLatitude) * Math.PI / 180d;
        return (int)Clamp(Math.Floor((1d - (Asinh(Math.Tan(latRad)) / Math.PI)) / 2d * n), 0d, n - 1);
    }

    // net48 has no Math.Asinh.
    private static double Asinh(double value) => Math.Log(value + Math.Sqrt((value * value) + 1d));

    private static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;

    internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}

/// <summary>
/// The GSI tiles loaded for one area. A sample tries <c>dem5a</c>, then <c>dem5b</c>, then <c>dem</c> (10 m) and
/// interpolates bilinearly between cell centres, the same way as Kanizu's <c>GsiDemGrid::sample_tp_m</c>.
/// </summary>
public sealed class GsiDemGrid
{
    private readonly Dictionary<GsiDemLayer, Dictionary<(int X, int Y), GsiDemTile>> layers = new()
    {
        [GsiDemLayer.Dem5a] = new Dictionary<(int X, int Y), GsiDemTile>(),
        [GsiDemLayer.Dem5b] = new Dictionary<(int X, int Y), GsiDemTile>(),
        [GsiDemLayer.Dem10b] = new Dictionary<(int X, int Y), GsiDemTile>(),
    };

    public int TileCount => layers[GsiDemLayer.Dem5a].Count + layers[GsiDemLayer.Dem5b].Count + layers[GsiDemLayer.Dem10b].Count;

    public void Add(GsiDemTile tile)
    {
        if (tile is null) throw new ArgumentNullException(nameof(tile));
        layers[tile.Layer][(tile.X, tile.Y)] = tile;
    }

    internal GsiDemTile? Get(GsiDemLayer layer, int x, int y) =>
        layers[layer].TryGetValue((x, y), out GsiDemTile? tile) ? tile : null;

    /// <summary>The elevation in metres at a point, and the layer it came from. False where no layer has data.</summary>
    public bool TrySample(double longitude, double latitude, out double elevationMeters, out GsiDemLayer layer)
    {
        elevationMeters = 0;
        layer = GsiDemLayer.Dem5a;
        if (!GsiTileMath.IsFinite(longitude) || !GsiTileMath.IsFinite(latitude))
        {
            return false;
        }

        foreach (GsiDemLayer candidate in GsiDemLayers.All)
        {
            double? value = SampleLayer(layers[candidate], GsiDemLayers.Zoom(candidate), longitude, latitude);
            if (value.HasValue)
            {
                elevationMeters = value.Value;
                layer = candidate;
                return true;
            }
        }

        return false;
    }

    private static double? SampleLayer(Dictionary<(int X, int Y), GsiDemTile> tiles, int zoom, double longitude, double latitude)
    {
        if (tiles.Count == 0)
        {
            return null;
        }

        const int size = GsiDemLayers.TileSize;
        (double tileX, double tileY) = GsiTileMath.Fractional(longitude, latitude, zoom);
        double px = (tileX * size) - 0.5d;
        double py = (tileY * size) - 0.5d;
        long maxCoord = ((long)1 << zoom) * size - 1;

        double? Lookup(long gx, long gy)
        {
            if (gx < 0 || gy < 0 || gx > maxCoord || gy > maxCoord)
            {
                return null;
            }

            return tiles.TryGetValue(((int)(gx / size), (int)(gy / size)), out GsiDemTile? tile)
                ? tile.Value((int)(gx % size), (int)(gy % size))
                : null;
        }

        long x0 = (long)Math.Floor(px);
        long y0 = (long)Math.Floor(py);
        double fx = px - x0;
        double fy = py - y0;
        (double? Value, double Weight)[] corners =
        {
            (Lookup(x0, y0), (1d - fx) * (1d - fy)),
            (Lookup(x0 + 1, y0), fx * (1d - fy)),
            (Lookup(x0, y0 + 1), (1d - fx) * fy),
            (Lookup(x0 + 1, y0 + 1), fx * fy),
        };

        if (corners[0].Value.HasValue && corners[1].Value.HasValue && corners[2].Value.HasValue && corners[3].Value.HasValue)
        {
            return (corners[0].Value!.Value * corners[0].Weight) + (corners[1].Value!.Value * corners[1].Weight)
                + (corners[2].Value!.Value * corners[2].Weight) + (corners[3].Value!.Value * corners[3].Weight);
        }

        // Next to missing cells, interpolate only when the nearest cell has data. A point on a missing cell
        // returns nothing so a coarser layer can answer instead of the gap being smeared over.
        double? nearest = Lookup(
            (long)Math.Round(px, MidpointRounding.AwayFromZero),
            (long)Math.Round(py, MidpointRounding.AwayFromZero));
        if (!nearest.HasValue)
        {
            return null;
        }

        double sum = 0, total = 0;
        foreach ((double? value, double weight) in corners)
        {
            if (value.HasValue && weight > 0)
            {
                sum += value.Value * weight;
                total += weight;
            }
        }

        return total > 0 ? sum / total : nearest;
    }
}

/// <summary>Why GSI elevation could not give a complete ground. Each one leaves the model unchanged.</summary>
public enum GsiDemFailure
{
    /// <summary>The request is out of bounds: too many tiles, or an invalid radius or spacing.</summary>
    AreaTooLarge,

    /// <summary>A tile request failed, and no cached copy could stand in.</summary>
    RequestFailed,

    /// <summary>A tile, downloaded or cached, is not a complete GSI elevation tile.</summary>
    Corrupt,

    /// <summary>GSI publishes no elevation for part of the requested ground.</summary>
    NoCoverage,
}

/// <summary>A GSI elevation failure with a complete, user-facing message.</summary>
public sealed class GsiDemException : Exception
{
    public GsiDemException(GsiDemFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public GsiDemFailure Failure { get; }
}
