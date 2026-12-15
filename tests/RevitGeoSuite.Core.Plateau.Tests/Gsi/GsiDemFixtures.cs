using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Plateau.Gsi;

namespace RevitGeoSuite.Core.Plateau.Tests.Gsi;

/// <summary>Synthetic GSI tiles and an offline transport. Nothing here reaches the network.</summary>
internal static class GsiDemFixtures
{
    public const int X15 = 29100;
    public const int Y15 = 12900;

    /// <summary>A tile in the published text format; null cells are written as <c>e</c>, values with 2 decimals.</summary>
    public static string TileText(Func<int, int, float?> cell)
    {
        var text = new StringBuilder(GsiDemLayers.TileSize * GsiDemLayers.TileSize * 6);
        for (int row = 0; row < GsiDemLayers.TileSize; row++)
        {
            for (int column = 0; column < GsiDemLayers.TileSize; column++)
            {
                if (column > 0) text.Append(',');
                float? value = cell(column, row);
                text.Append(value.HasValue ? value.Value.ToString("0.00", CultureInfo.InvariantCulture) : "e");
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    public static byte[] TileBytes(Func<int, int, float?> cell) => Encoding.UTF8.GetBytes(TileText(cell));

    public static string FreshCacheRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "kanizu-gsi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>The window strictly inside tile (X15, Y15), shrunk by <paramref name="inset"/> of its size on every side.</summary>
    public static (double West, double South, double East, double North) Inside(double inset)
    {
        (double west, double south, double east, double north) = GsiTileMath.TileBounds(15, X15, Y15);
        double dx = east - west, dy = north - south;
        return (west + (inset * dx), south + (inset * dy), east - (inset * dx), north - (inset * dy));
    }
}

/// <summary>Answers from a map of URL to bytes; any other URL is a 404. Records every request.</summary>
internal sealed class FakeGsiTransport : IGsiDemTransport
{
    private readonly Func<Uri, GsiDemResponse> answer;

    public FakeGsiTransport(IDictionary<Uri, byte[]> responses)
        : this(url => responses.TryGetValue(url, out byte[]? bytes) ? GsiDemResponse.Found(bytes) : GsiDemResponse.NotFound)
    {
    }

    public FakeGsiTransport(Func<Uri, GsiDemResponse> answer)
    {
        this.answer = answer;
    }

    public List<Uri> Requests { get; } = new();

    public Action<Uri, CancellationToken>? BeforeAnswer { get; set; }

    /// <summary>False makes the transport answer even after cancellation, so the caller's own checks are tested.</summary>
    public bool ThrowsOnCancel { get; set; } = true;

    public Task<GsiDemResponse> GetAsync(Uri url, int maxBytes, CancellationToken cancellationToken)
    {
        Requests.Add(url);
        BeforeAnswer?.Invoke(url, cancellationToken);
        if (ThrowsOnCancel) cancellationToken.ThrowIfCancellationRequested();
        GsiDemResponse response = answer(url);
        if (response.Kind == GsiDemResponseKind.Found && response.Bytes.Length > maxBytes)
        {
            return Task.FromResult(GsiDemResponse.TooLarge);
        }

        return Task.FromResult(response);
    }

    /// <summary>A transport that must never be called.</summary>
    public static FakeGsiTransport Unreachable(bool offline = true) => new(url =>
        throw new GsiDemTransportException($"no network in tests: {url}", offline));
}
