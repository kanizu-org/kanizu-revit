using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace RevitGeoSuite.Core.Plateau.Catalog.RemoteZip;

/// <summary>
/// The durable marker of a grid (partial) package. A folder that holds it, or sits below one that does, holds only
/// some meshes of its source ZIP, so imports from it must never treat missing geometry as removed. Its presence
/// alone decides this: a damaged or unreadable marker still marks the package as partial.
/// </summary>
public static class PlateauPartialPackage
{
    /// <summary>File name of the marker in the package root.</summary>
    public const string MarkerFileName = ".kanizu-partial-package.json";

    /// <summary>
    /// The marker that governs <paramref name="folderPath"/>: one in the folder itself or in any parent, so picking
    /// <c>udx</c> or <c>udx/bldg</c> inside a grid package still finds it. Null for complete packages.
    /// </summary>
    public static string? FindMarker(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return null;
        DirectoryInfo? current;
        try
        {
            current = new DirectoryInfo(Path.GetFullPath(folderPath));
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
        {
            return null;
        }

        for (; current is not null; current = current.Parent)
        {
            string marker = Path.Combine(current.FullName, MarkerFileName);
            if (File.Exists(marker)) return marker;
        }

        return null;
    }

    internal static void Write(string packageRoot, PlateauPartialPackageInfo info)
    {
        string path = Path.Combine(packageRoot, MarkerFileName);
        byte[] json = new UTF8Encoding(false).GetBytes(JsonConvert.SerializeObject(info, Formatting.Indented));
        using FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(json, 0, json.Length);
        stream.Flush(flushToDisk: true);
    }
}

/// <summary>What a grid package holds and where it came from. Written once, before the package is published.</summary>
internal sealed class PlateauPartialPackageInfo
{
    public int Format { get; set; } = 1;
    public string Kind { get; set; } = "plateau-grid-subset";
    public string SourceUrl { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Year { get; set; }
    public string ArchiveStamp { get; set; } = string.Empty;
    public long ArchiveBytes { get; set; }
    public string ArchiveETag { get; set; } = string.Empty;
    public string DownloadedUtc { get; set; } = string.Empty;
    public List<string> MeshIds { get; set; } = new List<string>();
    public List<PlateauPartialPackageFile> Files { get; set; } = new List<PlateauPartialPackageFile>();
}

internal sealed class PlateauPartialPackageFile
{
    public string Path { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public string Crc32 { get; set; } = string.Empty;
}
