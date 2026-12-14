using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace RevitGeoSuite.Core.ProjectMetadata;

/// <summary>
/// Receive can assign a different station without changing the document key.
/// Bind the Send form to the link it displayed, including an empty first link.
/// </summary>
public static class StationSendLink
{
    public static string Capture(string documentId, GeoProjectInfo? info)
    {
        string json = JsonConvert.SerializeObject(new[]
        {
            documentId,
            info?.ModelId?.Trim() ?? string.Empty,
            info?.StationUuid?.Trim() ?? string.Empty,
            info?.StationId?.Trim() ?? string.Empty,
            info?.GisStationFolder?.Trim() ?? string.Empty,
        }, Formatting.None);
        using var sha = SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(json)));
    }

    public static bool CanRestore(string? current, string attempted) =>
        string.Equals(current?.Trim(), attempted.Trim(), StringComparison.Ordinal);
}
