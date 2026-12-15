using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Dem;
using RevitGeoSuite.Core.Plateau.Tiles3D;

namespace RevitGeoSuite.Core.Plateau.Gsi;

/// <summary>
/// Turns GSI elevation tiles into a <see cref="DemSampler"/> over the requested ground: a square of
/// ±radius around the project anchor in the project CRS, with a node every grid step. Every node must get a
/// GSI elevation, including at tile seams; otherwise nothing is returned. GSI heights are already elevations,
/// so no geoid correction belongs on them.
/// </summary>
public static class GsiGroundSampler
{
    /// <summary>The largest radius accepted, well inside the <see cref="GsiDemLayers.MaxTiles"/> bound.</summary>
    public const double MaxRadiusMeters = 3000d;

    /// <summary>
    /// Builds the ground sampler. The node step is <paramref name="gridSpacingMeters"/>, coarsened only so the
    /// nodes stay within <paramref name="maxPoints"/>, as the ground grid itself does.
    /// </summary>
    public static async Task<GsiGround> BuildAsync(
        GsiDemLoader loader,
        ProjectedCoordinate anchor,
        double radiusMeters,
        double gridSpacingMeters,
        ICoordinateTransformer transformer,
        CrsReference projectCrs,
        int maxPoints,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (loader is null) throw new ArgumentNullException(nameof(loader));
        if (transformer is null) throw new ArgumentNullException(nameof(transformer));
        if (projectCrs is null) throw new ArgumentNullException(nameof(projectCrs));
        if (!GsiTileMath.IsFinite(radiusMeters) || radiusMeters <= 0 || radiusMeters > MaxRadiusMeters)
        {
            throw new GsiDemException(
                GsiDemFailure.AreaTooLarge,
                string.Format(CultureInfo.InvariantCulture, "The ground radius must be more than 0 m and at most {0:0} m for GSI elevation tiles.", MaxRadiusMeters));
        }

        if (!GsiTileMath.IsFinite(gridSpacingMeters) || gridSpacingMeters <= 0)
        {
            throw new GsiDemException(GsiDemFailure.AreaTooLarge, "The ground spacing must be a positive number of metres.");
        }

        if (!anchor.IsFinite || maxPoints < 4)
        {
            throw new GsiDemException(GsiDemFailure.AreaTooLarge, "The project anchor has no usable position for GSI elevation tiles.");
        }

        double minX = anchor.Easting - radiusMeters, maxX = anchor.Easting + radiusMeters;
        double minY = anchor.Northing - radiusMeters, maxY = anchor.Northing + radiusMeters;
        double width = maxX - minX, height = maxY - minY;
        double step = Math.Max(gridSpacingMeters, Math.Sqrt(width * height / maxPoints));
        int stepsX = Math.Max(1, (int)Math.Ceiling(width / step));
        int stepsY = Math.Max(1, (int)Math.Ceiling(height / step));
        int columns = stepsX + 1, rows = stepsY + 1;

        // Every node's lon/lat, and the box the tiles must cover.
        var geographic = new GeographicCoordinate[columns * rows];
        double west = double.PositiveInfinity, south = double.PositiveInfinity;
        double east = double.NegativeInfinity, north = double.NegativeInfinity;
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                GeographicCoordinate location = transformer.Unproject(new ProjectedCoordinate(NodeX(column), NodeY(row)), projectCrs);
                if (!GsiTileMath.IsFinite(location.Longitude) || !GsiTileMath.IsFinite(location.Latitude))
                {
                    throw new GsiDemException(GsiDemFailure.AreaTooLarge, "Part of the ground has no longitude and latitude in the project's coordinate system.");
                }

                geographic[(row * columns) + column] = location;
                west = Math.Min(west, location.Longitude);
                east = Math.Max(east, location.Longitude);
                south = Math.Min(south, location.Latitude);
                north = Math.Max(north, location.Latitude);
            }
        }

        // Two 10 m cells of margin, so the bilinear neighbours of the outer nodes are loaded too.
        double margin = 2d * 360d / (1 << GsiDemLayers.Zoom(GsiDemLayer.Dem10b)) / GsiDemLayers.TileSize;
        var warnings = new List<string>();
        GsiDemGrid grid = await loader.LoadAsync(west - margin, south - margin, east + margin, north + margin, warnings, progress, cancellationToken).ConfigureAwait(false);

        var nodes = new Vector3d[columns * rows];
        var byLayer = new Dictionary<GsiDemLayer, int>();
        int missing = 0;
        GeographicCoordinate? firstMissing = null;
        for (int i = 0; i < nodes.Length; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            GeographicCoordinate location = geographic[i];
            if (!grid.TrySample(location.Longitude, location.Latitude, out double elevation, out GsiDemLayer layer))
            {
                missing++;
                firstMissing ??= location;
                continue;
            }

            byLayer[layer] = byLayer.TryGetValue(layer, out int count) ? count + 1 : 1;
            nodes[i] = new Vector3d(NodeX(i % columns), NodeY(i / columns), elevation);
        }

        if (missing > 0)
        {
            throw new GsiDemException(
                GsiDemFailure.NoCoverage,
                string.Format(
                    CultureInfo.InvariantCulture,
                    missing == nodes.Length
                        ? "GSI elevation tiles have no elevation for this area (checked {1:N0} points around {2:0.######}, {3:0.######}). The ground was not changed."
                        : "GSI elevation tiles have no elevation for {0:N0} of {1:N0} ground points, the first near {2:0.######}, {3:0.######} (latitude, longitude). The ground was not changed. Use a smaller radius that stays inside GSI coverage.",
                    missing,
                    nodes.Length,
                    firstMissing!.Value.Latitude,
                    firstMissing!.Value.Longitude));
        }

        var triangles = new List<(Vector3d A, Vector3d B, Vector3d C)>(stepsX * stepsY * 2);
        for (int row = 0; row < stepsY; row++)
        {
            for (int column = 0; column < stepsX; column++)
            {
                Vector3d a = nodes[(row * columns) + column], b = nodes[(row * columns) + column + 1];
                Vector3d c = nodes[((row + 1) * columns) + column], d = nodes[((row + 1) * columns) + column + 1];
                triangles.Add((a, b, d));
                triangles.Add((a, d, c));
            }
        }

        return new GsiGround(new DemSampler(triangles, step), step, byLayer, warnings);

        double NodeX(int column) => column == stepsX ? maxX : minX + (width * column / stepsX);
        double NodeY(int row) => row == stepsY ? maxY : minY + (height * row / stepsY);
    }
}

/// <summary>The GSI ground sampler and what it was built from.</summary>
public sealed class GsiGround
{
    public const string AttributionJa = "国土地理院 標高タイル";
    public const string AttributionEn = "GSI Japan elevation tiles";

    internal GsiGround(DemSampler sampler, double nodeSpacingMeters, IReadOnlyDictionary<GsiDemLayer, int> nodesByLayer, IReadOnlyList<string> warnings)
    {
        Sampler = sampler;
        NodeSpacingMeters = nodeSpacingMeters;
        NodesByLayer = nodesByLayer;
        Warnings = warnings;
    }

    public DemSampler Sampler { get; }

    public double NodeSpacingMeters { get; }

    /// <summary>How many nodes each layer answered.</summary>
    public IReadOnlyDictionary<GsiDemLayer, int> NodesByLayer { get; }

    /// <summary>Non-blocking notes, such as stale cached tiles or a coarser fallback.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>The finest-to-coarsest layers used, with their share, like <c>dem5a 5 m 80%, dem 10 m 20%</c>.</summary>
    public string LayersUsed
    {
        get
        {
            int total = NodesByLayer.Values.Sum();
            return string.Join(", ", GsiDemLayers.All
                .Where(layer => NodesByLayer.TryGetValue(layer, out int n) && n > 0)
                .Select(layer => string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} {1:0} m {2:0.#}%",
                    GsiDemLayers.PathName(layer),
                    GsiDemLayers.NominalResolutionMeters(layer),
                    100d * NodesByLayer[layer] / Math.Max(1, total))));
        }
    }

    /// <summary>The source sentence for the result: attribution in both languages, layers, and the height basis.</summary>
    public string Describe() => string.Format(
        CultureInfo.InvariantCulture,
        "Source: 出典 {0} ({1}): {2}. Heights are GSI elevations used as published, with no geoid correction; this import does not check the project's height datum.",
        AttributionJa,
        AttributionEn,
        LayersUsed);

    /// <summary>A warning when any part of the ground is coarser than 5 m, or null.</summary>
    public string? CoarserFallbackWarning()
    {
        if (!NodesByLayer.TryGetValue(GsiDemLayer.Dem10b, out int coarse) || coarse == 0)
        {
            return null;
        }

        int total = NodesByLayer.Values.Sum();
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:0.#}% of the ground uses GSI's 10 m DEM because no 5 m elevation covers it there, so it is coarser in that part.",
            100d * coarse / Math.Max(1, total));
    }
}
