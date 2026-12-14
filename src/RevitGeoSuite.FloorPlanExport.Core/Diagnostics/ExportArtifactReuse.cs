using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using RevitGeoSuite.FloorPlanExport.Core.Models;

namespace RevitGeoSuite.FloorPlanExport.Core.Diagnostics;

/// <summary>
/// Rules for reusing a previously published export artifact instead of regenerating it.
/// </summary>
/// <remarks>
/// This is pure path and file logic with no Revit dependency. It lives in Core - rather
/// than on the Revit-coupled exporter - so it stays exercisable from a test project that
/// runs without Revit installed.
/// </remarks>
public static class ExportArtifactReuse
{
    private static readonly string[] ShapefileComponentExtensions =
        { ".shp", ".shx", ".dbf", ".prj", ".cpg" };

    /// <summary>
    /// Returns the published artifact a staged export can be copied from, or null when the
    /// baseline holds no match whose file is still the one the baseline recorded.
    /// </summary>
    /// <remarks>
    /// Existence is not enough: an export cancelled after it overwrote an artifact, but before it
    /// saved its own baseline, leaves the old baseline pointing at the new content. A baseline
    /// without a recorded digest predates this check and is not trusted.
    /// </remarks>
    /// <param name="packagingMode">
    /// The packaging mode's name. This is a string rather than an enum because that is how
    /// <see cref="ExportBaselineArtifactSnapshot.PackagingMode"/> persists it.
    /// </param>
    public static string? FindReusableArtifactPath(
        ExportBaselineSnapshot? baselineSnapshot,
        string artifactKey,
        string packagingMode,
        CancellationToken cancellationToken = default)
    {
        ExportBaselineArtifactSnapshot? baselineArtifact = baselineSnapshot?.Artifacts.FirstOrDefault(artifact =>
            string.Equals(artifact.ArtifactKey, artifactKey, StringComparison.Ordinal) &&
            string.Equals(artifact.PackagingMode, packagingMode, StringComparison.Ordinal));
        if (baselineArtifact?.ContentSha256 is not { Length: > 0 } recordedDigest ||
            !File.Exists(baselineArtifact.OutputFilePath))
        {
            return null;
        }

        try
        {
            string digest = ComputeArtifactDigest(baselineArtifact.OutputFilePath, cancellationToken);
            return string.Equals(digest, recordedDigest, StringComparison.Ordinal)
                ? baselineArtifact.OutputFilePath
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked or inaccessible old file is a cache miss. Errors writing the new file still propagate.
            return null;
        }
    }

    /// <summary>
    /// Records what each artifact holds now, so a later export can tell whether the file is
    /// still the one this baseline describes. Call it just before the baseline is saved.
    /// </summary>
    public static void RecordArtifactDigests(ExportBaselineSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
        foreach (ExportBaselineArtifactSnapshot artifact in snapshot.Artifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            artifact.ContentSha256 = File.Exists(artifact.OutputFilePath)
                ? ComputeArtifactDigest(artifact.OutputFilePath, cancellationToken)
                : null;
        }
    }

    private static string ComputeArtifactDigest(string path, CancellationToken cancellationToken)
    {
        string[] components = path.EndsWith(".shp", StringComparison.OrdinalIgnoreCase)
            ? ShapefileComponentExtensions.Select(extension => Path.ChangeExtension(path, extension)).ToArray()
            : new[] { path };
        using SHA256 sha = SHA256.Create();
        byte[] buffer = new byte[81920];
        foreach (string component in components)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Name each component and say whether it exists, so a removed sidecar changes the digest.
            bool exists = File.Exists(component);
            byte[] header = System.Text.Encoding.UTF8.GetBytes($"{Path.GetExtension(component).ToLowerInvariant()}:{exists}\n");
            sha.TransformBlock(header, 0, header.Length, null, 0);
            if (!exists) continue;
            using FileStream stream = new(component, FileMode.Open, FileAccess.Read, FileShare.Read);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return BitConverter.ToString(sha.Hash!).Replace("-", string.Empty).ToLowerInvariant();
    }

    /// <summary>
    /// Copies a reusable artifact into place, bringing the sidecar components along when the
    /// artifact is a shapefile (a .shp alone is not a usable dataset).
    /// </summary>
    public static void CopyReusableArtifact(string sourcePath, string destinationPath)
    {
        string source = Path.GetFullPath(sourcePath);
        string destination = Path.GetFullPath(destinationPath);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!source.EndsWith(".shp", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(source, destination, overwrite: true);
            return;
        }

        foreach (string extension in ShapefileComponentExtensions)
        {
            string componentSource = Path.ChangeExtension(source, extension);
            if (File.Exists(componentSource))
            {
                File.Copy(componentSource, Path.ChangeExtension(destination, extension), overwrite: true);
            }
        }
    }

    /// <summary>
    /// Fingerprint contribution for the output format, so a format switch invalidates reuse
    /// of artifacts written in the previous format.
    /// </summary>
    public static string BuildOutputFormatFingerprintInput(ExportFormat outputFormat)
    {
        return $"outputFormat:{outputFormat}";
    }
}
