using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>Ordered, quantized fields. A null field means a required observation was unavailable.</summary>
public sealed class ProjectedV2ElementSnapshot
{
    public ProjectedV2ElementSnapshot(string elementClass, string category, IEnumerable<string?> parameters, IEnumerable<string?> geometry)
    {
        ElementClass = elementClass;
        Category = category;
        Parameters = Array.AsReadOnly(parameters.ToArray());
        Geometry = Array.AsReadOnly(geometry.ToArray());
    }

    public string ElementClass { get; }
    public string Category { get; }
    public IReadOnlyList<string?> Parameters { get; }
    public IReadOnlyList<string?> Geometry { get; }
}

public static class ProjectedHandoverV2ElementDigest
{
    public static bool IsCurrentVersion(string? digest) => digest is { Length: 19 }
        && digest.StartsWith("v1:", StringComparison.Ordinal)
        && digest.Skip(3).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string Sha256(string text) => BootstrapInputFingerprint.Sha256Hex(Encoding.UTF8.GetBytes(text)).ToLowerInvariant();

    public static string? Compute(ProjectedV2ElementSnapshot snapshot)
    {
        if (snapshot.ElementClass is not ("Wall" or "Floor" or "Opening" or "FamilyInstance" or "Stairs"
            or "StairsRun" or "StairsLanding" or "Railing" or "DirectShape") || string.IsNullOrWhiteSpace(snapshot.Category)
            || snapshot.Parameters.Count == 0 || snapshot.Geometry.Count == 0) return null;

        var canonical = new StringBuilder("v1:");
        foreach (string? field in new[] { snapshot.ElementClass, snapshot.Category, snapshot.Parameters.Count.ToString(CultureInfo.InvariantCulture) }
            .Concat(snapshot.Parameters).Concat(snapshot.Geometry))
        {
            if (field is null) return null;
            canonical.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field);
        }
        return "v1:" + Sha256(canonical.ToString()).Substring(0, 16);
    }
}
