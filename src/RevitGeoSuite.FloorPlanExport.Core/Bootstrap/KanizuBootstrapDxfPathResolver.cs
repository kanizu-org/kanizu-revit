using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Resolves and validates external DXF reference output directories for Kanizu Bootstrap Sync (P0-1).
/// Guarantees generated reference DXFs never live inside the replaceable bootstrap bundle directory
/// <c>B</c>, defending against case/separator variations and Windows reparse-point (junction/symlink) escapes.
/// </summary>
public static class KanizuBootstrapDxfPathResolver
{
    public const string DefaultExternalDirectorySuffix = "-dxf-ref";
    public const string LegacyBundleDxfSubdirectoryName = "dxf-ref";

    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileNameNormalized = 0x0;

    /// <summary>
    /// Computes the default external DXF directory sibling to <paramref name="bootstrapDirectory"/>:
    /// <c>Path.Combine(B.Parent.FullName, B.Name + "-dxf-ref")</c>.
    /// </summary>
    public static string GetDefaultExternalDirectory(string bootstrapDirectory)
    {
        if (string.IsNullOrWhiteSpace(bootstrapDirectory))
        {
            throw new ArgumentException("Bootstrap directory is required.", nameof(bootstrapDirectory));
        }

        string normalizedB = NormalizeLogicalPath(bootstrapDirectory);
        DirectoryInfo info = new(normalizedB);
        if (info.Parent is null || string.IsNullOrWhiteSpace(info.Name))
        {
            throw new InvalidOperationException(
                $"Bootstrap directory '{normalizedB}' has no parent directory; cannot compute an external sibling DXF output directory.");
        }

        string parentPath = NormalizeLogicalPath(info.Parent.FullName);
        return NormalizeLogicalPath(Path.Combine(parentPath, info.Name + DefaultExternalDirectorySuffix));
    }

    /// <summary>
    /// Shared resolver used by interactive, headless (<c>DxfOutputDirectory</c>), and RPC
    /// (<c>dxfOutputDirectory</c>) bootstrap sync entry points.
    /// Rejects any destination equal to or beneath <paramref name="bootstrapDirectory"/> after
    /// normalized, case-insensitive, separator-aware logical and physical path resolution, as well as
    /// reparse-point escapes.
    /// </summary>
    public static string ResolveOutputDirectory(string bootstrapDirectory, string? explicitDirectory)
    {
        if (string.IsNullOrWhiteSpace(bootstrapDirectory))
        {
            throw new ArgumentException("Bootstrap directory is required.", nameof(bootstrapDirectory));
        }

        string logicalB = NormalizeLogicalPath(bootstrapDirectory);
        string physicalB = ResolvePhysicalPathOrThrow(logicalB, allowMissingTail: true, rejectReparseEscapeTarget: null);

        string candidateLogical;
        if (string.IsNullOrWhiteSpace(explicitDirectory))
        {
            candidateLogical = GetDefaultExternalDirectory(logicalB);
        }
        else
        {
            string trimmed = explicitDirectory!.Trim();
            candidateLogical = NormalizeLogicalPath(trimmed);
        }

        // 1. Logical containment check (catches direct paths inside B and reparse points nested inside B).
        if (IsEqualOrBeneath(candidateLogical, logicalB) || IsEqualOrBeneath(candidateLogical, physicalB))
        {
            throw new InvalidOperationException(
                $"DXF output directory '{candidateLogical}' cannot be equal to or inside the replaceable bootstrap bundle directory '{logicalB}'. " +
                $"Use an external directory such as '{GetSafeExampleSibling(logicalB)}'.");
        }

        // 2. Physical path & reparse-point escape check.
        string candidatePhysical = ResolvePhysicalPathOrThrow(
            candidateLogical,
            allowMissingTail: true,
            rejectReparseEscapeTarget: (logicalB, physicalB));

        if (IsEqualOrBeneath(candidatePhysical, logicalB) || IsEqualOrBeneath(candidatePhysical, physicalB))
        {
            throw new InvalidOperationException(
                $"DXF output directory '{candidateLogical}' physically resolves to '{candidatePhysical}', which is equal to or inside the replaceable bootstrap bundle directory '{logicalB}'.");
        }

        return candidateLogical;
    }

    /// <summary>
    /// Validates a destination DXF file path itself (not just its parent directory) before opening,
    /// backing up, writing, or restoring (P0-1). Rejects any destination whose parent or file path is
    /// equal to or beneath <paramref name="bootstrapDirectory"/>, any existing directory at the file
    /// path, any symbolic link or reparse point at the destination file path (including dangling links),
    /// and any file whose resolved physical path lands inside <paramref name="bootstrapDirectory"/>.
    /// </summary>
    public static string ValidateOutputFilePath(string bootstrapDirectory, string targetFilePath)
    {
        if (string.IsNullOrWhiteSpace(bootstrapDirectory))
        {
            throw new ArgumentException("Bootstrap directory is required.", nameof(bootstrapDirectory));
        }

        if (string.IsNullOrWhiteSpace(targetFilePath))
        {
            throw new ArgumentException("Target DXF file path is required.", nameof(targetFilePath));
        }

        string logicalB = NormalizeLogicalPath(bootstrapDirectory);
        string physicalB = ResolvePhysicalPathOrThrow(logicalB, allowMissingTail: true, rejectReparseEscapeTarget: null);

        string candidateFile = NormalizeLogicalPath(targetFilePath);
        string? targetDir = Path.GetDirectoryName(candidateFile);
        if (string.IsNullOrEmpty(targetDir))
        {
            throw new InvalidOperationException($"Cannot determine target directory for DXF '{candidateFile}'.");
        }

        // 1. Validate parent directory is strictly external to B (including ancestor reparse points).
        ResolveOutputDirectory(logicalB, targetDir);

        // 2. Reject logical containment of the file path itself.
        if (IsEqualOrBeneath(candidateFile, logicalB) || IsEqualOrBeneath(candidateFile, physicalB))
        {
            throw new InvalidOperationException(
                $"Destination DXF file '{candidateFile}' cannot be inside the replaceable bootstrap bundle directory '{logicalB}'.");
        }

        // 3. Reject if the destination file path itself is a symlink/reparse point (including dangling symlinks!).
        if (IsReparsePointOrSymlinkEntry(candidateFile))
        {
            throw new InvalidOperationException(
                $"Destination DXF file '{candidateFile}' is a symbolic link or reparse point and cannot be opened, backed up, or overwritten.");
        }

        // 4. Reject if an existing directory occupies the file path.
        if (Directory.Exists(candidateFile))
        {
            throw new InvalidOperationException(
                $"Destination DXF file '{candidateFile}' points to an existing directory.");
        }

        // 5. If the destination file already exists, resolve its physical path and ensure it does not land inside B.
        if (File.Exists(candidateFile))
        {
            string resolvedFile = ResolveExistingPhysicalPathOrThrow(candidateFile, candidateFile);
            if (IsEqualOrBeneath(resolvedFile, logicalB) || IsEqualOrBeneath(resolvedFile, physicalB))
            {
                throw new InvalidOperationException(
                    $"Destination DXF file '{candidateFile}' physically resolves to '{resolvedFile}', which is inside the replaceable bootstrap bundle directory '{logicalB}'.");
            }
        }

        return candidateFile;
    }

    /// <summary>
    /// Best-effort canonical physical path normalization for comparing existing CAD link paths against
    /// expected external or legacy bundle paths.
    /// </summary>
    public static string TryNormalizeCanonicalPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        try
        {
            return TryResolvePhysicalPathBestEffort(rawPath!);
        }
        catch (Exception)
        {
            return rawPath!.Trim();
        }
    }

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> is equal to or strictly beneath
    /// <paramref name="baseDirectory"/> using normalized, case-insensitive, separator-aware comparison.
    /// </summary>
    public static bool IsEqualOrBeneath(string candidatePath, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(baseDirectory))
        {
            return false;
        }

        string normCandidate = NormalizeLogicalPath(candidatePath);
        string normBase = NormalizeLogicalPath(baseDirectory);

        if (string.Equals(normCandidate, normBase, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string baseWithSep = normBase.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? normBase
            : normBase + Path.DirectorySeparatorChar;

        return normCandidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when <paramref name="candidateFilePath"/> is located inside the legacy
    /// <c>&lt;bootstrapDir&gt;/dxf-ref</c> folder (or anywhere beneath <paramref name="bootstrapDirectory"/>)
    /// using normalized, case-insensitive, separator-aware path resolution.
    /// </summary>
    public static bool IsInsideLegacyBundleDxfDirectory(string? candidateFilePath, string bootstrapDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidateFilePath) || string.IsNullOrWhiteSpace(bootstrapDirectory))
        {
            return false;
        }

        string legacyDir = NormalizeLogicalPath(Path.Combine(NormalizeLogicalPath(bootstrapDirectory), LegacyBundleDxfSubdirectoryName));
        if (IsEqualOrBeneath(candidateFilePath!, legacyDir))
        {
            return true;
        }

        try
        {
            string physicalLegacy = TryResolvePhysicalPathBestEffort(legacyDir);
            string physicalCandidate = TryResolvePhysicalPathBestEffort(candidateFilePath!);
            return IsEqualOrBeneath(physicalCandidate, physicalLegacy);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Normalizes a filesystem path to full form with canonical directory separators and no trailing
    /// separator (except for filesystem roots).
    /// </summary>
    public static string NormalizeLogicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(path));
        }

        string normalizedSeparators = path.Trim()
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(normalizedSeparators);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root)
            && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Resolves the physical path of <paramref name="normalizedPath"/>, walking up to the deepest existing
    /// ancestor if trailing directories do not exist yet, and rejecting any broken reparse points or
    /// reparse-point components that escape into <paramref name="rejectReparseEscapeTarget"/>.
    /// </summary>
    private static string ResolvePhysicalPathOrThrow(
        string normalizedPath,
        bool allowMissingTail,
        (string LogicalB, string PhysicalB)? rejectReparseEscapeTarget)
    {
        // Walk path components from root downward to inspect every existing segment for reparse points.
        List<string> missingTail = new();
        string current = normalizedPath;
        while (!Directory.Exists(current) && !File.Exists(current))
        {
            if (!allowMissingTail)
            {
                throw new DirectoryNotFoundException($"Path '{normalizedPath}' does not exist.");
            }

            // Detect broken/dangling symlinks/junctions where Exists() returns false even though a reparse entry exists.
            if (IsReparsePointEntryPresent(current))
            {
                throw new InvalidOperationException(
                    $"DXF output path '{normalizedPath}' traverses an unresolvable or broken reparse point at '{current}'.");
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            string leaf = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(leaf))
            {
                missingTail.Add(leaf);
            }

            current = parent!;
        }

        // Check every existing ancestor component of `current` for reparse points that point into B or cannot be resolved.
        if (rejectReparseEscapeTarget.HasValue)
        {
            ValidateNoReparseEscapeOnAncestors(current, normalizedPath, rejectReparseEscapeTarget.Value);
        }

        string resolvedExisting = ResolveExistingPhysicalPathOrThrow(current, normalizedPath);
        if (missingTail.Count == 0)
        {
            return NormalizeLogicalPath(resolvedExisting);
        }

        missingTail.Reverse();
        string combined = resolvedExisting;
        foreach (string segment in missingTail)
        {
            combined = Path.Combine(combined, segment);
        }

        return NormalizeLogicalPath(combined);
    }

    private static void ValidateNoReparseEscapeOnAncestors(
        string deepestExisting,
        string originalCandidate,
        (string LogicalB, string PhysicalB) targetB)
    {
        string? probe = deepestExisting;
        while (!string.IsNullOrEmpty(probe))
        {
            if (TryGetReparsePointAttribute(probe!, out bool isReparse) && isReparse)
            {
                string resolvedSegment = ResolveExistingPhysicalPathOrThrow(probe!, originalCandidate);
                if (IsEqualOrBeneath(resolvedSegment, targetB.LogicalB)
                    || IsEqualOrBeneath(resolvedSegment, targetB.PhysicalB))
                {
                    throw new InvalidOperationException(
                        $"DXF output directory '{originalCandidate}' traverses a reparse point at '{probe}' that escapes into bootstrap bundle '{targetB.LogicalB}'.");
                }

                // Also reject a reparse point that sits below the bundle's parent and targets an arbitrary location
                // when the component itself is a direct junction/symlink to a forbidden or ambiguous location.
                if (IsEqualOrBeneath(probe!, targetB.LogicalB) || IsEqualOrBeneath(probe!, targetB.PhysicalB))
                {
                    throw new InvalidOperationException(
                        $"DXF output directory '{originalCandidate}' traverses a reparse point inside bootstrap bundle '{targetB.LogicalB}'.");
                }
            }

            string? parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            probe = parent;
        }
    }

    private static string ResolveExistingPhysicalPathOrThrow(string existingPath, string originalCandidate)
    {
        if (!Directory.Exists(existingPath) && !File.Exists(existingPath))
        {
            return NormalizeLogicalPath(existingPath);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string? finalPath = TryGetWindowsFinalPath(existingPath);
            if (finalPath is not null)
            {
                return NormalizeLogicalPath(finalPath);
            }

            if (TryGetReparsePointAttribute(existingPath, out bool isReparse) && isReparse)
            {
                throw new InvalidOperationException(
                    $"DXF output directory '{originalCandidate}' contains a reparse point at '{existingPath}' whose physical target could not be resolved.");
            }

            return NormalizeLogicalPath(existingPath);
        }

#if NET6_0_OR_GREATER
        try
        {
            FileSystemInfo fsi = Directory.Exists(existingPath)
                ? (FileSystemInfo)new DirectoryInfo(existingPath)
                : new FileInfo(existingPath);
            FileSystemInfo? target = fsi.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                return NormalizeLogicalPath(target.FullName);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"DXF output directory '{originalCandidate}' contains an unresolvable symbolic link at '{existingPath}': {ex.Message}",
                ex);
        }
#endif

        return NormalizeLogicalPath(existingPath);
    }

    private static string TryResolvePhysicalPathBestEffort(string path)
    {
        try
        {
            return ResolvePhysicalPathOrThrow(NormalizeLogicalPath(path), allowMissingTail: true, rejectReparseEscapeTarget: null);
        }
        catch (Exception)
        {
            return NormalizeLogicalPath(path);
        }
    }

    private static bool IsReparsePointEntryPresent(string path)
    {
        return IsReparsePointOrSymlinkEntry(path);
    }

    /// <summary>
    /// Returns true if <paramref name="path"/> itself is a Windows reparse point (file symlink,
    /// directory symlink, junction, or dangling symlink) or a POSIX symbolic link.
    /// </summary>
    public static bool IsReparsePointOrSymlinkEntry(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (TryGetReparsePointAttribute(path, out bool isReparse) && isReparse)
        {
            return true;
        }

#if NET6_0_OR_GREATER
        try
        {
            FileInfo fi = new(path);
            if (fi.LinkTarget is not null)
            {
                return true;
            }

            DirectoryInfo di = new(path);
            if (di.LinkTarget is not null)
            {
                return true;
            }
        }
        catch (Exception)
        {
            // Ignore metadata probe errors when path does not exist.
        }
#endif

        return false;
    }

    private static bool TryGetReparsePointAttribute(string path, out bool isReparsePoint)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            isReparsePoint = (attrs & FileAttributes.ReparsePoint) != 0;
            return true;
        }
        catch (Exception)
        {
            isReparsePoint = false;
            return false;
        }
    }

    private static string? TryGetWindowsFinalPath(string existingPath)
    {
        using SafeFileHandle handle = CreateFileW(
            existingPath,
            dwDesiredAccess: 0,
            dwShareMode: FileShareRead | FileShareWrite | FileShareDelete,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: OpenExisting,
            dwFlagsAndAttributes: FileFlagBackupSemantics,
            hTemplateFile: IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        uint required = GetFinalPathNameByHandleW(handle, null, 0, FileNameNormalized);
        if (required == 0)
        {
            return null;
        }

        StringBuilder buffer = new((int)required + 1);
        uint written = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, FileNameNormalized);
        if (written == 0 || written >= buffer.Capacity)
        {
            return null;
        }

        string raw = buffer.ToString();
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + raw.Substring(8);
        }

        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return raw.Substring(4);
        }

        return raw;
    }

    private static string GetSafeExampleSibling(string logicalB)
    {
        try
        {
            return GetDefaultExternalDirectory(logicalB);
        }
        catch (Exception)
        {
            return "<external-directory>";
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder? lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}
