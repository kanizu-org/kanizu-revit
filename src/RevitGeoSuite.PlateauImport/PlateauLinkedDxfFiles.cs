using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace RevitGeoSuite.PlateauImport;

internal enum ManagedFileProbe { RegularFile, Missing, ReparsePoint, Directory, Unreadable }

/// <summary>
/// The files of one linked linework run, all inside the project's managed folder. New DXFs are written to a
/// staging folder there first, then moved to the one name of their grid and full revision. A name a file or a
/// CAD link already uses is refused, never taken over or varied, so the name the stamp implies proves which file
/// the import wrote. A run never overwrites, moves or deletes a file it did not write: a link that is not kept by
/// the model, for example after an undo or closing without saving, still finds its earlier file. Rollback
/// removes only the files this run wrote, and only while they still hold the bytes it wrote. Everything that
/// could not be removed or put back is listed in <see cref="Problems"/>.
/// </summary>
public sealed class PlateauLinkedDxfFiles : IDisposable
{
    internal const string StagingFolderName = ".kanizu-staging";
    internal const string RvtProcessingVersion = "plateau-rvt/linked-shared/1";
    internal Func<string, ManagedFileProbe> ProbeFile { get; set; } = DefaultProbeFile;

    private readonly List<Promotion> promotions = new List<Promotion>();
    private readonly HashSet<string> staged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> problems = new List<string>();
    private readonly bool createdDirectory;
    private bool finished;

    internal PlateauLinkedDxfFiles(string directory, bool readOnly = false)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A folder is required.", nameof(directory));
        Directory = SafeFullPath(directory)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            ?? throw new PlateauLinkedDxfRefusedException("The managed folder path is invalid.");
        StagingDirectory = Path.Combine(Directory, StagingFolderName);
        if (readOnly)
        {
            // Manage must not create staging folders, or clean up files needed by Undo.
            finished = true;
            if (ProbeFile(Directory) is not (ManagedFileProbe.Directory or ManagedFileProbe.Missing))
                throw new PlateauLinkedDxfRefusedException("The managed folder is not a readable regular directory.");
            return;
        }
        try
        {
            createdDirectory = !System.IO.Directory.Exists(Directory);
            System.IO.Directory.CreateDirectory(StagingDirectory);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            throw new PlateauLinkedDxfRefusedException(
                "The folder " + Directory + " for linked PLATEAU linework can't be written (" + ex.Message.TrimEnd('.') + "). Check that the project folder is writable.");
        }

        if (IsLink(Directory) || IsLink(StagingDirectory))
        {
            throw new PlateauLinkedDxfRefusedException("The folder " + Directory + " for linked PLATEAU linework is a symbolic link or junction. Use a regular folder next to the project.");
        }
    }

    /// <summary>The managed folder that keeps the linked files.</summary>
    public string Directory { get; }

    internal string StagingDirectory { get; }

    /// <summary>Files this run could not remove or leave as it should have, each with where it is.</summary>
    internal IReadOnlyList<string> Problems => problems;

    /// <summary>Deletes one file. Tests replace it to simulate files that can't be removed.</summary>
    internal Action<string> DeleteFile { get; set; } = File.Delete;

    /// <summary>
    /// Writes a new DXF into the staging folder and fingerprints exactly what was written. Null when the writer
    /// wrote no file, for example because the grid had no linework.
    /// </summary>
    public PlateauLinkedDxfStagedFile? Stage(Action<string> write)
    {
        if (write is null) throw new ArgumentNullException(nameof(write));
        EnsureOpen();
        string path = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N") + ".dxf");
        staged.Add(path);
        write(path);
        if (!File.Exists(path))
        {
            staged.Remove(path);
            return null;
        }

        return new PlateauLinkedDxfStagedFile(path, PlateauLinkedDxfPartition.RevisionOf(File.ReadAllBytes(path)));
    }

    // A retained revision may still belong to a saved model or its Undo history.
    // On a byte-identical collision, give the new file a distinct revision with a DXF
    // comment (group 999). The stamp and filename still cover every byte.
    private const string RefreshComment = "999\r\nKanizu PLATEAU refresh ";

    internal PlateauLinkedDxfStagedFile ForRefresh(PlateauLinkedDxfStagedFile file, string stem)
    {
        string target = Path.Combine(Directory, RevisionName(stem, file.Revision) + ".dxf");
        if (!string.Equals(TryReadRevision(target), file.Revision, StringComparison.Ordinal)) return file;

        EnsureStaged(file);
        byte[] header = Encoding.ASCII.GetBytes(RefreshComment + Guid.NewGuid().ToString("N") + "\r\n");
        PlateauLinkedDxfStagedFile distinct = Stage(path =>
        {
            using FileStream source = File.OpenRead(file.Path);
            using FileStream destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            destination.Write(header, 0, header.Length);
            source.CopyTo(destination);
        }) ?? throw new InvalidOperationException("Could not stage the new DXF revision.");
        if (TryReadRevision(distinct.Path, out var drawing) != distinct.Revision || drawing != file.Revision)
        {
            throw new InvalidOperationException("The staged drawing changed while preparing the new DXF revision.");
        }
        Discard(file);
        return distinct;
    }

    /// <summary>Removes a staged file that will not be linked.</summary>
    internal void Discard(PlateauLinkedDxfStagedFile file)
    {
        if (staged.Remove(file.Path))
        {
            TryDelete(file.Path, "the unused staged file " + file.Path);
        }
    }

    /// <summary>
    /// Moves a staged file to "&lt;stem&gt; &lt;revision&gt;.dxf" in the managed folder, with the full revision.
    /// Throws when a file, a folder or a CAD link already uses that name: it may be left from an undone or unsaved
    /// import, or be a copy, and the import never takes over a file it did not write in this run.
    /// </summary>
    internal string Promote(PlateauLinkedDxfStagedFile file, string stem, Func<string, bool> isLinked)
    {
        EnsureOpen();
        EnsureStaged(file);
        string target = Path.Combine(Directory, RevisionName(stem, file.Revision) + ".dxf");
        if (File.Exists(target) || System.IO.Directory.Exists(target) || isLinked(target))
        {
            throw Occupied(target);
        }

        // A move never overwrites: a name taken in the meantime is refused like one taken before.
        try
        {
            File.Move(file.Path, target);
        }
        catch (IOException) when (File.Exists(target) || System.IO.Directory.Exists(target))
        {
            throw Occupied(target);
        }

        staged.Remove(file.Path);
        promotions.Add(new Promotion(target, file.Revision));
        return target;
    }

    /// <summary>Removes the file this run promoted to <paramref name="target"/>, while it holds what was written.</summary>
    internal void Undo(string target)
    {
        int index = promotions.FindLastIndex(p => string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            Promotion promotion = promotions[index];
            promotions.RemoveAt(index);
            Remove(promotion);
        }
    }

    /// <summary>
    /// Keeps the file this run promoted to <paramref name="target"/> whatever happens to the run, for example
    /// because Revit could not roll back a change that may link it.
    /// </summary>
    internal void Keep(string target)
        => promotions.RemoveAll(p => string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes every file this run promoted, newest first, and its staged files.</summary>
    internal void RollBack()
    {
        if (finished)
        {
            return;
        }

        finished = true;
        for (int index = promotions.Count - 1; index >= 0; index--)
        {
            Remove(promotions[index]);
        }

        promotions.Clear();
        CleanUp();
    }

    /// <summary>Keeps every promoted file and removes the staged ones.</summary>
    internal void Commit()
    {
        if (finished)
        {
            return;
        }

        finished = true;
        promotions.Clear();
        CleanUp();
    }

    /// <summary>A run that never committed is rolled back.</summary>
    public void Dispose() => RollBack();

    /// <summary>True for a .dxf file directly inside the managed folder.</summary>
    internal bool IsManagedFile(string path)
    {
        string? full = SafeFullPath(path);
        return full is not null
            && string.Equals(Path.GetDirectoryName(full), Directory, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetExtension(full), ".dxf", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when <paramref name="path"/> is in the managed folder and is the one name <see cref="Promote"/>
    /// writes for <paramref name="stem"/> and <paramref name="revision"/>. Its bytes are checked separately.
    /// </summary>
    internal bool IsRevisionFile(string path, string stem, string revision)
        => IsManagedFile(path)
            && PlateauContextOwnership.IsRevision(revision)
            && string.Equals(Path.GetFileNameWithoutExtension(SafeFullPath(path)!), RevisionName(stem, revision), StringComparison.OrdinalIgnoreCase);

    internal bool IsManagedRvtRevisionFile(string path, string stem, string revision)
    {
        string? full = SafeFullPath(path);
        return full is not null && PlateauContextOwnership.IsRevision(revision)
            && string.Equals(Path.GetDirectoryName(full), Directory, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetExtension(full), ".rvt", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileNameWithoutExtension(full), RevisionName(stem, revision), StringComparison.OrdinalIgnoreCase);
    }

    internal string? TryReadRvtRevision(string path, string? lod)
    {
        if (ProbeFile(path) != ManagedFileProbe.RegularFile) return null;
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using SHA256 sha = SHA256.Create();
            string hex = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            return PlateauContextOwnership.ComputeRevision(RvtProcessingVersion, "rvt-sha256=" + hex, lod: lod);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }

    /// <summary>True when <paramref name="directory"/> is this run's managed folder.</summary>
    internal bool IsDirectory(string? directory)
    {
        string? full = directory is null ? null : SafeFullPath(directory);
        return full is not null
            && string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Directory, StringComparison.OrdinalIgnoreCase);
    }

    internal bool SamePath(string? a, string b)
    {
        string? left = a is null ? null : SafeFullPath(a);
        string? right = SafeFullPath(b);
        return left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The revision of a file's current bytes, or null when it is missing, a link or can't be read.</summary>
    internal string? TryReadRevision(string path) => TryReadRevision(path, out _);

    internal string? TryReadRevision(string path, out string? drawingRevision)
    {
        drawingRevision = null;
        try
        {
            if (ProbeFile(path) != ManagedFileProbe.RegularFile) return null;
            byte[] bytes = File.ReadAllBytes(path);
            string revision = PlateauLinkedDxfPartition.RevisionOf(bytes);
            int headerLength = RefreshComment.Length + 32 + 2;
            if (bytes.Length > headerLength && bytes[0] == '9'
                && Encoding.ASCII.GetString(bytes, 0, RefreshComment.Length) == RefreshComment
                && Guid.TryParseExact(Encoding.ASCII.GetString(bytes, RefreshComment.Length, 32), "N", out _)
                && bytes[headerLength - 2] == '\r' && bytes[headerLength - 1] == '\n')
            {
                drawingRevision = PlateauLinkedDxfPartition.RevisionOf(bytes, headerLength);
            }
            return revision;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string RevisionName(string stem, string revision) => stem + " " + revision;

    private static InvalidOperationException Occupied(string target)
        => new InvalidOperationException(
            "the file " + target + " already exists or another CAD link uses that name. It may be left from an import that was undone or not saved, or belong to a copy of this project, and the import never takes over a file it did not just write. Review the existing file and its links before retrying");

    private void Remove(Promotion promotion)
    {
        if (!File.Exists(promotion.Target))
        {
            return;
        }

        if (!string.Equals(TryReadRevision(promotion.Target), promotion.WrittenRevision, StringComparison.Ordinal))
        {
            problems.Add("Left " + promotion.Target + " in place, because it changed after the import wrote it.");
            return;
        }

        TryDelete(promotion.Target, promotion.Target + ", which this import wrote but did not link");
    }

    private void CleanUp()
    {
        foreach (string path in staged.ToList())
        {
            TryDelete(path, "the unused staged file " + path);
        }

        staged.Clear();
        TryDeleteEmptyFolder(StagingDirectory);

        // A folder this run created and left empty goes again.
        if (createdDirectory)
        {
            TryDeleteEmptyFolder(Directory);
        }
    }

    private void TryDelete(string path, string description)
    {
        try
        {
            DeleteFile(path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            problems.Add("Could not remove " + description + " (" + ex.Message.TrimEnd('.') + ").");
        }
    }

    private void TryDeleteEmptyFolder(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path) && !System.IO.Directory.EnumerateFileSystemEntries(path).Any())
            {
                System.IO.Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            problems.Add("Could not remove the empty folder " + path + " (" + ex.Message.TrimEnd('.') + ").");
        }
    }

    private void EnsureOpen()
    {
        if (finished)
        {
            throw new InvalidOperationException("This linked linework run has already finished.");
        }
    }

    private void EnsureStaged(PlateauLinkedDxfStagedFile file)
    {
        if (file is null) throw new ArgumentNullException(nameof(file));
        if (!staged.Contains(file.Path))
        {
            throw new InvalidOperationException("The file " + file.Path + " was not staged by this run.");
        }

        if (!string.Equals(TryReadRevision(file.Path), file.Revision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the staged file " + file.Path + " changed before it was linked");
        }
    }

    private static string? SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static bool IsLink(string directory) => DefaultProbeFile(directory) != ManagedFileProbe.Directory;

    private static ManagedFileProbe DefaultProbeFile(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return ManagedFileProbe.ReparsePoint;
            return (attrs & FileAttributes.Directory) != 0 ? ManagedFileProbe.Directory : ManagedFileProbe.RegularFile;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return ManagedFileProbe.Missing; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or SecurityException)
        {
            return ManagedFileProbe.Unreadable;
        }
    }

    private sealed class Promotion
    {
        public Promotion(string target, string writtenRevision)
        {
            Target = target;
            WrittenRevision = writtenRevision;
        }

        public string Target { get; }

        public string WrittenRevision { get; }
    }
}
