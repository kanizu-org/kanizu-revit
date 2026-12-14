using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace RevitGeoSuite.FloorPlanExport.Core.Gis;

/// <summary>
/// Safe DXF output path reservation and <c>.prj</c> sidecar writer for GIS basemap exports (P1-3).
/// Guarantees that a generated <c>.prj</c> sidecar is written strictly into the output directory
/// alongside the exported DXF and NEVER overwrites a source input <c>.prj</c> or pre-existing
/// shapefile sidecar in place.
/// </summary>
public static class GisDxfOutputPathPlanner
{
    public static string SanitizeFileName(string? value)
    {
        string sanitized = string.IsNullOrWhiteSpace(value) ? "GIS Basemap" : value!.Trim();
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            sanitized = sanitized.Replace(invalid, '_');
        }

        return string.IsNullOrWhiteSpace(sanitized) ? "GIS Basemap" : sanitized;
    }

    /// <summary>
    /// Reserves a unique <c>.dxf</c> output path inside <paramref name="outputFolder"/> whose
    /// companion <c>.prj</c> sidecar will not collide with any source input file's <c>.prj</c>,
    /// any pre-existing <c>.prj</c>, or any shapefile sharing the same stem.
    /// </summary>
    public static string ReserveUniqueDxfPath(
        string outputFolder,
        string outputName,
        ISet<string> usedPaths,
        IEnumerable<string>? sourceInputPaths = null)
    {
        if (string.IsNullOrWhiteSpace(outputFolder))
        {
            throw new ArgumentException("Output folder is required.", nameof(outputFolder));
        }

        if (usedPaths is null)
        {
            throw new ArgumentNullException(nameof(usedPaths));
        }

        string resolvedOutputFolder = Path.GetFullPath(outputFolder);
        HashSet<string> protectedPrjPaths = BuildProtectedSourcePrjPaths(sourceInputPaths);
        string safeName = SanitizeFileName(outputName);

        string firstPath = Path.Combine(resolvedOutputFolder, safeName + ".dxf");
        if (TryReserveDxfPath(firstPath, usedPaths, protectedPrjPaths))
        {
            return firstPath;
        }

        for (int index = 2; index < 1000; index++)
        {
            string candidate = Path.Combine(
                resolvedOutputFolder,
                string.Format(CultureInfo.InvariantCulture, "{0} ({1}).dxf", safeName, index));
            if (TryReserveDxfPath(candidate, usedPaths, protectedPrjPaths))
            {
                return candidate;
            }
        }

        string fallback = Path.Combine(resolvedOutputFolder, safeName + " " + Guid.NewGuid().ToString("N") + ".dxf");
        usedPaths.Add(fallback);
        return fallback;
    }

    /// <summary>
    /// Writes a <c>.prj</c> sidecar beside <paramref name="dxfPath"/> inside
    /// <paramref name="expectedOutputFolder"/> only when the target <c>.prj</c> path is strictly inside
    /// the output folder, does not match any source input <c>.prj</c>, does not collide with a
    /// shapefile sharing the same stem, and does not already exist on disk.
    /// Returns the written <c>.prj</c> path, or null when skipped to protect an existing/source file.
    /// </summary>
    public static string? TryWritePrjSidecar(
        string dxfPath,
        string wkt,
        string expectedOutputFolder,
        IEnumerable<string>? sourceInputPaths = null)
    {
        if (string.IsNullOrWhiteSpace(dxfPath)
            || string.IsNullOrWhiteSpace(wkt)
            || string.IsNullOrWhiteSpace(expectedOutputFolder))
        {
            return null;
        }

        string resolvedOutputFolder = NormalizeDirectoryPrefix(expectedOutputFolder);
        string prjPath = Path.GetFullPath(Path.ChangeExtension(dxfPath, ".prj"));
        if (!prjPath.StartsWith(resolvedOutputFolder, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        HashSet<string> protectedPrjPaths = BuildProtectedSourcePrjPaths(sourceInputPaths);
        if (protectedPrjPaths.Contains(prjPath)
            || File.Exists(prjPath)
            || File.Exists(Path.ChangeExtension(prjPath, ".shp")))
        {
            return null;
        }

        try
        {
            byte[] bytes = Encoding.ASCII.GetBytes(wkt);
            using FileStream stream = new(prjPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
            return prjPath;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryReserveDxfPath(
        string candidateDxfPath,
        ISet<string> usedPaths,
        HashSet<string> protectedPrjPaths)
    {
        if (File.Exists(candidateDxfPath))
        {
            return false;
        }

        string candidatePrjPath = Path.GetFullPath(Path.ChangeExtension(candidateDxfPath, ".prj"));
        if (protectedPrjPaths.Contains(candidatePrjPath)
            || File.Exists(candidatePrjPath)
            || File.Exists(Path.ChangeExtension(candidatePrjPath, ".shp")))
        {
            return false;
        }

        return usedPaths.Add(candidateDxfPath);
    }

    private static HashSet<string> BuildProtectedSourcePrjPaths(IEnumerable<string>? sourceInputPaths)
    {
        HashSet<string> protectedPaths = new(StringComparer.OrdinalIgnoreCase);
        if (sourceInputPaths is null)
        {
            return protectedPaths;
        }

        foreach (string sourcePath in sourceInputPaths)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                continue;
            }

            try
            {
                string fullSource = Path.GetFullPath(sourcePath.Trim());
                string sourcePrj = Path.ChangeExtension(fullSource, ".prj");
                if (!string.IsNullOrWhiteSpace(sourcePrj))
                {
                    protectedPaths.Add(sourcePrj);
                }
            }
            catch
            {
                // Ignore malformed paths when building the protection set.
            }
        }

        return protectedPaths;
    }

    private static string NormalizeDirectoryPrefix(string folder)
    {
        string full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }
}
