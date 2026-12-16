using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// The exact bytes of every file a reviewed bootstrap sync reads, captured once and served to the sync while
/// the snapshot is active. Each pinned file is read through a handle that stays open with
/// <see cref="FileShare.Read"/> until <see cref="Dispose"/>, so on Windows nothing can write, replace, rename or
/// delete it meanwhile; on every platform the sync reads the pinned bytes, never the disk again. Source paths stay
/// the original ones, so recorded references and output locations are unchanged.
/// </summary>
/// <remarks>
/// Outputs are not pinned (the sync writes them). Their reviewed fingerprints are registered so the DXF stage can
/// refuse to overwrite a destination whose content changed after review, before it writes anything.
/// </remarks>
public sealed class BootstrapInputSnapshot : IDisposable
{
    private static readonly AsyncLocal<BootstrapInputSnapshot?> Current = new();

    private static readonly StringComparer PathComparer =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, byte[]?> files = new(PathComparer);
    private readonly Dictionary<string, string[]?> listings = new(PathComparer);
    private readonly Dictionary<string, BootstrapInputStamp> outputs = new(PathComparer);
    private readonly List<BootstrapInputStamp> stamps = new();
    private readonly Dictionary<string, BootstrapInputStamp> stampsByPath = new(PathComparer);
    private readonly List<FileStream> handles = new();
    private bool disposed;

    /// <summary>The fingerprints of everything pinned, in pin order.</summary>
    public IReadOnlyList<BootstrapInputStamp> Stamps => stamps;

    /// <summary>Whether <paramref name="role"/> is read by the sync and therefore pinned, rather than written or only reported.</summary>
    public static bool IsPinnedRole(string role) =>
        role == BootstrapInputFingerprint.RoleManifest ||
        role == BootstrapInputFingerprint.RoleSource ||
        role == BootstrapInputFingerprint.RoleSidecar ||
        role == BootstrapInputFingerprint.RoleListing;

    /// <summary>
    /// Pins every read input of <paramref name="reviewed"/> and refuses with <see cref="BootstrapReviewFailure.SourceChanged"/>
    /// when any pinned file, or any output or legacy file, differs from what was reviewed.
    /// </summary>
    public static BootstrapInputSnapshot PinReviewed(IReadOnlyList<BootstrapInputStamp> reviewed)
    {
        BootstrapInputSnapshot snapshot = new();
        try
        {
            List<BootstrapInputStamp> unpinned = new();
            foreach (BootstrapInputStamp stamp in reviewed)
            {
                if (IsPinnedRole(stamp.Role))
                {
                    snapshot.Pin(stamp.Role, stamp.Path);
                }
                else
                {
                    unpinned.Add(stamp);
                }
            }

            IReadOnlyList<BootstrapInputStamp> now = snapshot.stamps
                .Concat(BootstrapInputFingerprint.Capture(unpinned.Select(s => new KeyValuePair<string, string>(s.Role, s.Path))))
                .ToArray();
            string? changed = BootstrapInputFingerprint.FirstDifference(reviewed, now);
            if (changed is not null)
            {
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.SourceChanged, changed);
            }

            foreach (BootstrapInputStamp output in unpinned.Where(s => s.Role == BootstrapInputFingerprint.RoleOutput))
            {
                snapshot.outputs[output.Path] = output;
            }

            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Pins one file and returns its stamp. For <see cref="BootstrapInputFingerprint.RoleListing"/>, pins the folder
    /// listing and every file in it, so a file the sync finds by scanning is pinned with the listing that named it.
    /// </summary>
    public BootstrapInputStamp Pin(string role, string path)
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(BootstrapInputSnapshot));
        }

        string full = BootstrapInputFingerprint.FullPath(role, path);
        if (stampsByPath.TryGetValue(full, out BootstrapInputStamp? known))
        {
            return known;
        }

        BootstrapInputStamp stamp = role == BootstrapInputFingerprint.RoleListing ? PinListing(full) : PinFile(role, full);
        stampsByPath[full] = stamp;
        stamps.Add(stamp);
        if (role == BootstrapInputFingerprint.RoleListing && listings[full] is string[] names)
        {
            string directory = Path.GetDirectoryName(full) ?? string.Empty;
            foreach (string name in names)
            {
                Pin(BootstrapInputFingerprint.RoleSidecar, Path.Combine(directory, name));
            }
        }

        return stamp;
    }

    public void PinAll(IEnumerable<KeyValuePair<string, string>> inputs)
    {
        foreach (KeyValuePair<string, string> input in inputs)
        {
            Pin(input.Key, input.Value);
        }
    }

    /// <summary>Serves this snapshot to bootstrap reads on this logical call until the returned scope is disposed.</summary>
    public IDisposable Activate()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(BootstrapInputSnapshot));
        }

        BootstrapInputSnapshot? previous = Current.Value;
        Current.Value = this;
        return new Scope(previous);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (FileStream handle in handles)
        {
            handle.Dispose();
        }

        handles.Clear();
    }

    /// <summary>Text of <paramref name="path"/>: the pinned bytes while a snapshot holding it is active, otherwise the disk.</summary>
    public static string ReadAllText(string path)
    {
        if (TryGetPinned(path, out byte[]? bytes))
        {
            if (bytes is null)
            {
                throw new FileNotFoundException($"Could not find file '{Path.GetFullPath(path)}'.", Path.GetFullPath(path));
            }

            using StreamReader reader = new(new MemoryStream(bytes, writable: false), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    /// <summary>Whether an active snapshot holds <paramref name="path"/>.</summary>
    public static bool IsActiveFor(string path) => TryGetPinned(path, out _);

    /// <summary>Whether <paramref name="path"/> exists: as pinned while a snapshot holding it is active, otherwise on disk.</summary>
    public static bool FileExists(string path)
    {
        return TryGetPinned(path, out byte[]? bytes) ? bytes is not null : File.Exists(path);
    }

    /// <summary>The files matching <paramref name="pattern"/> in <paramref name="directory"/>, as pinned when a snapshot holds that listing.</summary>
    public static string[] GetFiles(string directory, string pattern)
    {
        BootstrapInputSnapshot? active = Current.Value;
        if (active is not null && !string.IsNullOrWhiteSpace(directory))
        {
            string key = Path.Combine(Path.GetFullPath(directory), pattern);
            if (active.listings.TryGetValue(key, out string[]? names))
            {
                return names is null
                    ? throw new DirectoryNotFoundException($"Could not find a part of the path '{directory}'.")
                    : names.Select(name => Path.Combine(Path.GetFullPath(directory), name)).ToArray();
            }
        }

        return Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
    }

    /// <summary>
    /// Refuses with <see cref="BootstrapReviewFailure.SourceChanged"/> when the active snapshot reviewed
    /// <paramref name="path"/> as an output and its content now differs. <paramref name="currentSha256"/> is null
    /// when the destination does not exist. Called by the DXF stage before it backs up or writes.
    /// </summary>
    public static void EnsureOutputAsReviewed(string path, string? currentSha256)
    {
        BootstrapInputSnapshot? active = Current.Value;
        if (active is null || !active.outputs.TryGetValue(Path.GetFullPath(path), out BootstrapInputStamp? reviewed))
        {
            return;
        }

        bool same = currentSha256 is null
            ? !reviewed.Exists
            : reviewed.Exists && string.Equals(reviewed.Sha256, currentSha256, StringComparison.OrdinalIgnoreCase);
        if (!same)
        {
            throw new BootstrapReviewRefusedException(
                BootstrapReviewFailure.SourceChanged,
                BootstrapInputFingerprint.RoleOutput + ": " + Path.GetFileName(path));
        }
    }

    private static bool TryGetPinned(string path, out byte[]? bytes)
    {
        bytes = null;
        BootstrapInputSnapshot? active = Current.Value;
        return active is not null && !string.IsNullOrWhiteSpace(path) && active.files.TryGetValue(Path.GetFullPath(path.Trim()), out bytes);
    }

    private BootstrapInputStamp PinFile(string role, string full)
    {
        FileStream handle;
        try
        {
            handle = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
        {
            files[full] = null;
            return StampOf(role, full, null);
        }
        catch (IOException)
        {
            // Another process has it open for writing: its bytes cannot be bound to the review.
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.SourceChanged, role + ": " + Path.GetFileName(full) + " (in use)");
        }

        handles.Add(handle);
        byte[] bytes = new byte[handle.Length];
        int read = 0;
        while (read < bytes.Length)
        {
            int n = handle.Read(bytes, read, bytes.Length - read);
            if (n == 0)
            {
                throw new BootstrapReviewRefusedException(BootstrapReviewFailure.SourceChanged, role + ": " + Path.GetFileName(full));
            }

            read += n;
        }

        files[full] = bytes;
        return StampOf(role, full, bytes);
    }

    private BootstrapInputStamp PinListing(string pattern)
    {
        string directory = Path.GetDirectoryName(pattern) ?? string.Empty;
        string[]? names = Directory.Exists(directory)
            ? Directory.GetFiles(directory, Path.GetFileName(pattern), SearchOption.TopDirectoryOnly)
                .Select(file => Path.GetFileName(file) ?? string.Empty)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray()
            : null;
        listings[pattern] = names;
        return BootstrapInputFingerprint.ListingStamp(pattern, names);
    }

    private static BootstrapInputStamp StampOf(string role, string path, byte[]? bytes) =>
        bytes is null
            ? new BootstrapInputStamp(role, path, exists: false, length: 0, sha256: string.Empty)
            : new BootstrapInputStamp(role, path, exists: true, bytes.LongLength, BootstrapInputFingerprint.Sha256Hex(bytes));

    private sealed class Scope : IDisposable
    {
        private readonly BootstrapInputSnapshot? previous;
        private bool done;

        public Scope(BootstrapInputSnapshot? previous) => this.previous = previous;

        public void Dispose()
        {
            if (!done)
            {
                done = true;
                Current.Value = previous;
            }
        }
    }
}
