using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGeoSuite.Core.Plateau.Gsi;

/// <summary>
/// Loads the GSI tiles covering a lon/lat box, the way Kanizu's <c>fetch_dem_grid</c> does: per z15 tile,
/// <c>dem5a</c>; then <c>dem5b</c> when <c>dem5a</c> is missing or has empty cells; then the z14 <c>dem</c> tile
/// wherever the two 5 m layers together still leave a cell empty. Fresh cache files and 404 markers are used
/// without a request. A stale file is used only when GSI can't be reached, with a warning.
/// The first failure stops the load with a <see cref="GsiDemException"/>; nothing is retried.
/// </summary>
public sealed class GsiDemLoader
{
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly GsiDemTileCache? cache;
    private readonly IGsiDemTransport transport;
    private readonly HashSet<GsiDemLayer> written = new();

    public GsiDemLoader(GsiDemTileCache? cache, IGsiDemTransport transport)
    {
        this.cache = cache;
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public async Task<GsiDemGrid> LoadAsync(
        double west,
        double south,
        double east,
        double north,
        ICollection<string> warnings,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (warnings is null) throw new ArgumentNullException(nameof(warnings));

        IReadOnlyList<(int X, int Y)> z15 = GsiTileMath.Covering(west, south, east, north, GsiDemLayers.Zoom(GsiDemLayer.Dem5a), GsiDemLayers.MaxTiles);
        var grid = new GsiDemGrid();
        var need10m = new SortedSet<(int X, int Y)>();
        int staleCount = 0;
        for (int i = 0; i < z15.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (int x, int y) = z15[i];
            progress?.Report(string.Format(CultureInfo.InvariantCulture, "GSI elevation tile {0} of {1}", i + 1, z15.Count));

            GsiDemTile? fine = await LoadTileAsync(GsiDemLayer.Dem5a, x, y, () => staleCount++, cancellationToken).ConfigureAwait(false);
            GsiDemTile? photo = fine is null || fine.HasNodata
                ? await LoadTileAsync(GsiDemLayer.Dem5b, x, y, () => staleCount++, cancellationToken).ConfigureAwait(false)
                : null;
            if (fine is not null) grid.Add(fine);
            if (photo is not null) grid.Add(photo);
            if (!CoveredAt5m(fine, photo))
            {
                need10m.Add((x / 2, y / 2));
            }
        }

        foreach ((int x, int y) in need10m)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GsiDemTile? coarse = await LoadTileAsync(GsiDemLayer.Dem10b, x, y, () => staleCount++, cancellationToken).ConfigureAwait(false);
            if (coarse is not null) grid.Add(coarse);
        }

        if (staleCount > 0)
        {
            warnings.Add(string.Format(
                CultureInfo.InvariantCulture,
                "GSI could not be reached or sent an unreadable tile, so {0} elevation tile(s) came from a cached copy older than {1} days.",
                staleCount,
                (int)GsiDemTileCache.Fresh.TotalDays));
        }

        if (cache is not null)
        {
            foreach (GsiDemLayer layer in written)
            {
                cache.Prune(layer);
            }
        }

        return grid;
    }

    private static bool CoveredAt5m(GsiDemTile? fine, GsiDemTile? photo)
    {
        if (fine is not null && !fine.HasNodata) return true;
        if (photo is null) return false;
        if (fine is null) return !photo.HasNodata;
        for (int i = 0; i < GsiDemLayers.TileSize * GsiDemLayers.TileSize; i++)
        {
            if (!fine.HasValue(i) && !photo.HasValue(i)) return false;
        }

        return true;
    }

    private async Task<GsiDemTile?> LoadTileAsync(GsiDemLayer layer, int x, int y, Action usedStale, CancellationToken cancellationToken)
    {
        string name = GsiDemLayers.Describe(layer, x, y);
        GsiDemCachedTile? cached = cache?.TryRead(layer, x, y);
        GsiDemTile? cachedTile = null;
        bool cachedUsable = cached is not null && (cached.IsAbsenceMarker || TryParse(layer, x, y, cached.Bytes, out cachedTile, out _));
        if (cachedUsable && cached!.IsFresh)
        {
            return cachedTile;
        }

        GsiDemResponse response;
        try
        {
            response = await transport.GetAsync(GsiDemLayers.TileUrl(layer, x, y), GsiDemLayers.MaxTileBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (GsiDemTransportException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ex.Offline && cachedUsable)
            {
                usedStale();
                return cachedTile;
            }

            throw new GsiDemException(
                GsiDemFailure.RequestFailed,
                $"GSI elevation tile {name} could not be downloaded ({ex.Message}). The ground was not changed. Check the connection and import again.",
                ex);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (response.Kind == GsiDemResponseKind.NotFound)
        {
            Store(layer, x, y, Array.Empty<byte>());
            return null;
        }

        string? reason = "it is larger than the 2 MiB limit.";
        if (response.Kind == GsiDemResponseKind.Found && TryParse(layer, x, y, response.Bytes, out GsiDemTile? tile, out reason))
        {
            Store(layer, x, y, response.Bytes);
            return tile;
        }

        if (cachedUsable)
        {
            usedStale();
            return cachedTile;
        }

        throw new GsiDemException(
            GsiDemFailure.Corrupt,
            $"GSI elevation tile {name} is not a complete elevation tile: {reason} The ground was not changed. Import again later.");
    }

    private void Store(GsiDemLayer layer, int x, int y, byte[] bytes)
    {
        if (cache is null) return;
        try
        {
            cache.Write(layer, x, y, bytes);
            written.Add(layer);
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            // The cache is disposable: a failed write only means the next import downloads the tile again.
        }
    }

    private static bool TryParse(GsiDemLayer layer, int x, int y, byte[] bytes, out GsiDemTile? tile, out string? reason)
    {
        tile = null;
        reason = null;
        if (bytes.Length > GsiDemLayers.MaxTileBytes)
        {
            reason = "it is too large.";
            return false;
        }

        try
        {
            tile = GsiDemTile.Parse(layer, x, y, StrictUtf8.GetString(bytes));
            return true;
        }
        catch (DecoderFallbackException)
        {
            reason = "it is not UTF-8 text.";
        }
        catch (FormatException ex)
        {
            reason = ex.Message;
        }

        return false;
    }
}
