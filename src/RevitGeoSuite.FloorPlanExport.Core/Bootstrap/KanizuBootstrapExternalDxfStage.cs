using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Stages external reference DXF writes with byte-for-byte backup retention and rollback restoration (P0-4).
/// Because Revit <c>TransactionGroup.RollBack()</c> cannot undo filesystem writes, all external DXF files
/// are written through this stage before the outer <c>TransactionGroup</c> starts and either finalized after
/// successful assimilation or restored byte-for-byte on any failure.
/// </summary>
public sealed class KanizuBootstrapExternalDxfStage : IDisposable
{
    private sealed class BackupEntry
    {
        public BackupEntry(
            string targetPath,
            string directoryPath,
            bool existedBefore,
            string? backupFilePath,
            FileSystemObjectIdentity? backupIdentity,
            FileSystemObjectIdentity? preWriteIdentity,
            string? preWriteSha256)
        {
            TargetPath = targetPath;
            DirectoryPath = directoryPath;
            ExistedBefore = existedBefore;
            BackupFilePath = backupFilePath;
            BackupIdentity = backupIdentity;
            PreWriteIdentity = preWriteIdentity;
            PreWriteSha256 = preWriteSha256;
        }

        public string TargetPath { get; }

        public string DirectoryPath { get; }

        public bool ExistedBefore { get; }

        public string? BackupFilePath { get; }

        /// <summary>Identity of the backup file this stage created; rollback restores only from that exact file.</summary>
        public FileSystemObjectIdentity? BackupIdentity { get; }

        /// <summary>Identity of the file that existed before staging, if any.</summary>
        public FileSystemObjectIdentity? PreWriteIdentity { get; }

        /// <summary>SHA-256 of the original bytes, which the backup file must still hold when rollback reads it.</summary>
        public string? PreWriteSha256 { get; }

        /// <summary>Identity of the file after the most recent staged write, if the write produced one.</summary>
        public FileSystemObjectIdentity? StagedIdentity { get; set; }

        /// <summary>SHA-256 of the content the most recent staged write left at the destination.</summary>
        public string? StagedSha256 { get; set; }

        /// <summary>The file rollback may touch: the staged file, or the untouched original when no write landed.</summary>
        public FileSystemObjectIdentity? ExpectedIdentity => StagedIdentity ?? PreWriteIdentity;

        public string? ExpectedSha256 => StagedIdentity.HasValue ? StagedSha256 : PreWriteSha256;
    }

    private readonly string _bootstrapDirectory;
    private readonly string _backupRootDirectory;
    private readonly Dictionary<string, BackupEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemObjectIdentity> _directoryIdentities = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _rollbackErrors = new();
    private FileSystemObjectIdentity? _backupDirectoryIdentity;
    private bool _committed;
    private bool _rolledBack;
    private bool _disposed;

    public KanizuBootstrapExternalDxfStage(string bootstrapDirectory)
    {
        if (string.IsNullOrWhiteSpace(bootstrapDirectory))
        {
            throw new ArgumentException("Bootstrap directory is required.", nameof(bootstrapDirectory));
        }

        _bootstrapDirectory = KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(bootstrapDirectory);
        _backupRootDirectory = Path.Combine(
            Path.GetTempPath(),
            "KanizuBootstrapDxfStage_" + Guid.NewGuid().ToString("N"));
    }

    public int StagedFileCount => _entries.Count;

    public string BackupDirectoryPath => _backupRootDirectory;

    public bool BackupDirectoryPreserved { get; private set; }

    public IReadOnlyList<string> RollbackErrors => Array.AsReadOnly(_rollbackErrors.ToArray());

    public bool HasRollbackErrors => _rollbackErrors.Count > 0;

    /// <summary>
    /// Validates that <paramref name="targetPath"/> is strictly outside the bootstrap bundle directory, that no
    /// segment of it is a symlink/reparse point, and that an existing file has a single hard link. Pins the output
    /// directory identity, preserves a byte-for-byte backup if the file already exists, writes the new DXF content,
    /// and records the written file's identity and SHA-256 so rollback only touches that file.
    /// </summary>
    public void StageWrite(string targetPath, Action<string> writeFileAction)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(KanizuBootstrapExternalDxfStage));
        }

        if (_committed || _rolledBack)
        {
            throw new InvalidOperationException("Cannot stage additional files after the DXF stage has been committed or rolled back.");
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target DXF path is required.", nameof(targetPath));
        }

        if (writeFileAction is null)
        {
            throw new ArgumentNullException(nameof(writeFileAction));
        }

        // Defense in depth: validate BOTH the parent directory AND the destination file path itself
        // (rejecting file symlinks/reparse points and targets resolving into B) BEFORE opening, backing up, or writing.
        string normalizedTarget = KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bootstrapDirectory, targetPath);
        string? targetDir = Path.GetDirectoryName(normalizedTarget);
        if (string.IsNullOrEmpty(targetDir))
        {
            throw new InvalidOperationException($"Cannot determine target directory for DXF '{normalizedTarget}'.");
        }

        // F1: no segment of the destination path (file or any ancestor directory) may be a link, wherever it points.
        KanizuBootstrapFileIdentity.EnsureNoLinkedSegments(normalizedTarget, "Destination DXF file");
        Directory.CreateDirectory(targetDir);
        PinDirectoryIdentity(targetDir!);

        if (!_entries.TryGetValue(normalizedTarget, out BackupEntry? entry))
        {
            FileSystemObjectIdentity? preWriteIdentity = ReadExistingSingleLinkFile(normalizedTarget);
            string? backupPath = null;
            FileSystemObjectIdentity? backupIdentity = null;
            string? preWriteSha256 = null;
            if (preWriteIdentity.HasValue)
            {
                // Read the original through a handle verified to be the checked file, and back up exactly those bytes.
                byte[] original = KanizuBootstrapFileIdentity.ReadVerified(normalizedTarget, preWriteIdentity.Value, expectedSha256: null);
                preWriteSha256 = KanizuBootstrapFileIdentity.ComputeSha256(original);

                // A reviewed sync overwrites only the destination the user reviewed.
                BootstrapInputSnapshot.EnsureOutputAsReviewed(normalizedTarget, preWriteSha256);
                PinBackupDirectory();
                backupPath = Path.Combine(_backupRootDirectory, Guid.NewGuid().ToString("N") + ".bak");
                KanizuBootstrapFileIdentity.EnsureNoLinkedSegments(backupPath, "DXF backup file");
                backupIdentity = KanizuBootstrapFileIdentity.WriteNew(backupPath, original);
            }
            else
            {
                BootstrapInputSnapshot.EnsureOutputAsReviewed(normalizedTarget, currentSha256: null);
            }

            entry = new BackupEntry(normalizedTarget, targetDir!, preWriteIdentity.HasValue, backupPath, backupIdentity, preWriteIdentity, preWriteSha256);
            _entries[normalizedTarget] = entry;
        }
        else
        {
            // Re-staging the same file: it must still be the file this stage wrote (or found) earlier.
            FileSystemObjectIdentity? current = ReadExistingSingleLinkFile(normalizedTarget);
            if (current.HasValue != entry.ExpectedIdentity.HasValue
                || (current.HasValue && !current.Value.Equals(entry.ExpectedIdentity!.Value)))
            {
                throw new InvalidOperationException(
                    $"Destination DXF file '{normalizedTarget}' was substituted after it was staged; refusing to overwrite it.");
            }
        }

        // Re-verify the destination path, its directory identity, and the file itself immediately before writing.
        KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bootstrapDirectory, normalizedTarget);
        KanizuBootstrapFileIdentity.EnsureNoLinkedSegments(normalizedTarget, "Destination DXF file");
        VerifyPinnedDirectory(targetDir!);
        ReadExistingSingleLinkFile(normalizedTarget);
        try
        {
            writeFileAction(normalizedTarget);
        }
        finally
        {
            // Record what now sits at the destination (identity and content fingerprint) so rollback only ever
            // touches the file this stage wrote.
            FileSystemObjectIdentity? stagedIdentity = TryReadStagedIdentity(normalizedTarget);
            if (stagedIdentity.HasValue)
            {
                entry.StagedIdentity = stagedIdentity;
                entry.StagedSha256 = TryComputeSha256(normalizedTarget);
            }
        }

        FileSystemObjectIdentity? written = ReadExistingSingleLinkFile(normalizedTarget);
        if (!written.HasValue)
        {
            throw new InvalidOperationException($"DXF writer did not produce '{normalizedTarget}'.");
        }
    }

    /// <summary>Convenience overload for writing ASCII DXF text directly.</summary>
    public void StageWriteText(string targetPath, string content, Encoding? encoding = null)
    {
        StageWrite(targetPath, path => File.WriteAllText(path, content ?? string.Empty, encoding ?? Encoding.ASCII));
    }

    /// <summary>
    /// Executes <paramref name="operation"/> while this DXF stage is active. If <paramref name="operation"/>
    /// throws (including DXF staging failures, <c>TransactionGroup</c> construction/<c>Start()</c> exceptions,
    /// Revit document mutation failures, or post-assimilate failures), explicitly invokes <see cref="Rollback"/>,
    /// reports the preserved backup directory and rollback errors via <paramref name="onFailure"/>, and
    /// raises <see cref="KanizuBootstrapRollbackFailedException"/> (original failure plus every Revit and DXF
    /// rollback failure) whenever any rollback fails, instead of letting <see cref="Dispose"/> silently
    /// swallow rollback errors (P0-4 / F3).
    /// </summary>
    public T ExecuteWithRollbackOnFailure<T>(
        Func<T> operation,
        Action<string, string?, IReadOnlyList<string>>? onFailure = null)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(KanizuBootstrapExternalDxfStage));
        }

        if (_committed || _rolledBack)
        {
            throw new InvalidOperationException("Cannot execute an operation on a DXF stage that has already been committed or rolled back.");
        }

        if (operation is null)
        {
            throw new ArgumentNullException(nameof(operation));
        }

        try
        {
            return operation();
        }
        catch (Exception ex)
        {
            Rollback();
            KanizuBootstrapRollbackFailedException? compound = CombineWithRollbackFailures(ex);
            if (compound is null)
            {
                onFailure?.Invoke(ex.Message, null, Array.Empty<string>());
                throw;
            }

            onFailure?.Invoke(compound.Message, compound.PreservedDxfBackupDirectory, RollbackErrors);
            if (ReferenceEquals(compound, ex))
            {
                throw;
            }

            throw compound;
        }
    }

    /// <summary>
    /// Runs an optional post-assimilate persistence step (such as <c>Document.SaveAs</c> for new projects)
    /// while retaining external DXF backups, finalizing/deleting backups ONLY after it succeeds, and restoring
    /// external DXF backups cleanly if it throws.
    /// </summary>
    public void CommitAfter(Action? postAssimilateAction)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(KanizuBootstrapExternalDxfStage));
        }

        if (_committed || _rolledBack)
        {
            throw new InvalidOperationException("Cannot commit a DXF stage that has already been committed or rolled back.");
        }

        try
        {
            postAssimilateAction?.Invoke();
        }
        catch (Exception ex)
        {
            Rollback();
            KanizuBootstrapRollbackFailedException? compound = CombineWithRollbackFailures(ex);
            if (compound is null || ReferenceEquals(compound, ex))
            {
                throw;
            }

            throw compound;
        }

        Commit();
    }

    /// <summary>Finalizes staged external DXFs and deletes temporary backups after successful Revit assimilation and persistence.</summary>
    public void Commit()
    {
        if (_rolledBack)
        {
            throw new InvalidOperationException("Cannot commit a DXF stage that has already been rolled back.");
        }

        _committed = true;
        CleanupBackupDirectoryBestEffort();
    }

    /// <summary>
    /// Restores every pre-existing external DXF file byte-for-byte from backup and removes any newly
    /// created external DXF files staged during this run. If restoring any file fails, records all
    /// restoration errors and preserves <see cref="BackupDirectoryPath"/> intact so no backups are lost.
    /// </summary>
    public void Rollback()
    {
        if (_committed || _rolledBack)
        {
            return;
        }

        _rolledBack = true;
        foreach (BackupEntry entry in _entries.Values)
        {
            try
            {
                RollbackEntry(entry);
            }
            catch (Exception ex)
            {
                string backupRef = !string.IsNullOrEmpty(entry.BackupFilePath)
                    ? entry.BackupFilePath!
                    : _backupRootDirectory;
                _rollbackErrors.Add(
                    $"Failed to restore '{entry.TargetPath}' (backup preserved at '{backupRef}'): {ex.Message}");
            }
        }

        if (_rollbackErrors.Count > 0)
        {
            BackupDirectoryPreserved = Directory.Exists(_backupRootDirectory);
            return;
        }

        CleanupBackupDirectoryBestEffort();
        BackupDirectoryPreserved = false;
    }

    /// <summary>Formats a user-facing summary of any rollback restoration errors and the preserved backup directory path.</summary>
    public string FormatRollbackErrorReport()
    {
        if (_rollbackErrors.Count == 0)
        {
            return string.Empty;
        }

        return $"External DXF rollback encountered {_rollbackErrors.Count} error(s); backup directory was preserved intact at '{_backupRootDirectory}': "
            + string.Join("; ", _rollbackErrors);
    }

    /// <summary>
    /// Restores or deletes one staged file. Refuses (and records an error, keeping the backup) when the output
    /// directory or any ancestor was replaced by a link or by a different directory, or when the file at the
    /// destination is not the file this stage wrote: a link, a hard-linked file, or a substituted file (F1).
    /// </summary>
    private void RollbackEntry(BackupEntry entry)
    {
        KanizuBootstrapFileIdentity.EnsureNoLinkedSegments(entry.TargetPath, "Staged DXF file");
        if (!KanizuBootstrapFileIdentity.TryGetNoFollow(entry.DirectoryPath, out FileSystemObjectIdentity directoryNow))
        {
            if (entry.ExistedBefore)
            {
                throw new DirectoryNotFoundException(
                    $"Staged DXF directory '{entry.DirectoryPath}' no longer exists; cannot restore '{entry.TargetPath}'.");
            }

            return;
        }

        VerifyPinnedDirectory(entry.DirectoryPath, directoryNow);
        KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bootstrapDirectory, entry.TargetPath);

        bool targetExists = KanizuBootstrapFileIdentity.TryGetNoFollow(entry.TargetPath, out FileSystemObjectIdentity targetNow);
        if (entry.ExistedBefore)
        {
            // Verified before either restore path; on failure nothing is written and the backup directory is kept.
            byte[] original = ReadVerifiedBackup(entry);
            if (!targetExists)
            {
                // The staged file is gone; recreate the original without ever opening an existing entry.
                using (FileStream created = new(entry.TargetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created.Write(original, 0, original.Length);
                    created.Flush(flushToDisk: true);
                }

                ReadExistingSingleLinkFile(entry.TargetPath);
                return;
            }

            KanizuBootstrapFileIdentity.EnsureSameSingleLinkFile(entry.TargetPath, RequireExpectedIdentity(entry), targetNow);
            KanizuBootstrapFileIdentity.OverwriteVerified(entry.TargetPath, RequireExpectedIdentity(entry), RequireExpectedSha256(entry), original);
            return;
        }

        if (!targetExists)
        {
            return;
        }

        KanizuBootstrapFileIdentity.EnsureSameSingleLinkFile(entry.TargetPath, RequireExpectedIdentity(entry), targetNow);
        KanizuBootstrapFileIdentity.DeleteVerified(entry.TargetPath, RequireExpectedIdentity(entry), RequireExpectedSha256(entry));
    }

    /// <summary>
    /// Returns the original bytes from the backup this stage wrote for <paramref name="entry"/>. Throws unless the backup
    /// directory is still the one this stage created, no segment of the backup path is a link, and the open backup handle
    /// is the recorded backup file with one hard link whose bytes hash to the recorded pre-write SHA-256 (F1).
    /// </summary>
    private byte[] ReadVerifiedBackup(BackupEntry entry)
    {
        if (string.IsNullOrEmpty(entry.BackupFilePath)
            || !entry.BackupIdentity.HasValue
            || entry.PreWriteSha256 is null
            || !_backupDirectoryIdentity.HasValue)
        {
            throw new InvalidOperationException(
                $"No verified backup was recorded for '{entry.TargetPath}'; refusing to restore it from an unverified file.");
        }

        KanizuBootstrapFileIdentity.EnsureNoLinkedSegments(entry.BackupFilePath!, "DXF backup file");
        if (!KanizuBootstrapFileIdentity.TryGetNoFollow(_backupRootDirectory, out FileSystemObjectIdentity directoryNow))
        {
            throw new DirectoryNotFoundException($"DXF backup directory '{_backupRootDirectory}' no longer exists.");
        }

        FileSystemObjectIdentity pinned = _backupDirectoryIdentity.Value;
        if (directoryNow.IsLink || !directoryNow.IsDirectory || !directoryNow.Equals(pinned))
        {
            throw new InvalidOperationException(
                $"DXF backup directory '{_backupRootDirectory}' was replaced after staging (expected {pinned}, found {directoryNow}); refusing to restore from it.");
        }

        return KanizuBootstrapFileIdentity.ReadVerified(entry.BackupFilePath!, entry.BackupIdentity.Value, entry.PreWriteSha256);
    }

    /// <summary>Creates the backup directory on first use and records its identity; later calls verify it is unchanged.</summary>
    private void PinBackupDirectory()
    {
        KanizuBootstrapFileIdentity.EnsureNoLinkedSegments(_backupRootDirectory, "DXF backup directory");
        Directory.CreateDirectory(_backupRootDirectory);
        if (!KanizuBootstrapFileIdentity.TryGetNoFollow(_backupRootDirectory, out FileSystemObjectIdentity identity)
            || identity.IsLink
            || !identity.IsDirectory)
        {
            throw new InvalidOperationException(
                $"DXF backup directory '{_backupRootDirectory}' is not a real directory (it is missing, a link, or a reparse point).");
        }

        if (_backupDirectoryIdentity.HasValue && !identity.Equals(_backupDirectoryIdentity.Value))
        {
            throw new InvalidOperationException(
                $"DXF backup directory '{_backupRootDirectory}' was replaced after staging began; refusing to write more backups into it.");
        }

        _backupDirectoryIdentity = identity;
    }

    private static string RequireExpectedSha256(BackupEntry entry)
    {
        return entry.ExpectedSha256
            ?? throw new InvalidOperationException(
                $"No content fingerprint was recorded for '{entry.TargetPath}'; refusing to modify a file this stage cannot prove it wrote.");
    }

    private static string? TryComputeSha256(string path)
    {
        try
        {
            return KanizuBootstrapFileIdentity.ComputeSha256(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static FileSystemObjectIdentity RequireExpectedIdentity(BackupEntry entry)
    {
        return entry.ExpectedIdentity
            ?? throw new InvalidOperationException(
                $"No staged identity was recorded for '{entry.TargetPath}'; refusing to modify a file this stage cannot prove it wrote.");
    }

    /// <summary>Returns the identity of an existing destination file, or null when none exists. Rejects links, directories, and hard-linked files.</summary>
    private static FileSystemObjectIdentity? ReadExistingSingleLinkFile(string path)
    {
        if (!KanizuBootstrapFileIdentity.TryGetNoFollow(path, out FileSystemObjectIdentity identity))
        {
            return null;
        }

        if (identity.IsLink || identity.IsDirectory)
        {
            throw new InvalidOperationException(
                $"Destination DXF file '{path}' is a symbolic link, reparse point, or directory and cannot be backed up or overwritten.");
        }

        if (identity.LinkCount != 1)
        {
            throw new InvalidOperationException(
                $"Destination DXF file '{path}' has {identity.LinkCount} hard links; writing it would also modify another path.");
        }

        return identity;
    }

    private static FileSystemObjectIdentity? TryReadStagedIdentity(string path)
    {
        try
        {
            return KanizuBootstrapFileIdentity.TryGetNoFollow(path, out FileSystemObjectIdentity identity)
                   && !identity.IsLink
                   && !identity.IsDirectory
                ? identity
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void PinDirectoryIdentity(string directory)
    {
        if (!KanizuBootstrapFileIdentity.TryGetNoFollow(directory, out FileSystemObjectIdentity identity)
            || identity.IsLink
            || !identity.IsDirectory)
        {
            throw new InvalidOperationException(
                $"DXF output directory '{directory}' is not a real directory (it is missing, a link, or a reparse point).");
        }

        if (_directoryIdentities.ContainsKey(directory))
        {
            VerifyPinnedDirectory(directory, identity);
            return;
        }

        _directoryIdentities[directory] = identity;
    }

    private void VerifyPinnedDirectory(string directory)
    {
        if (!KanizuBootstrapFileIdentity.TryGetNoFollow(directory, out FileSystemObjectIdentity identity))
        {
            throw new DirectoryNotFoundException($"DXF output directory '{directory}' no longer exists.");
        }

        VerifyPinnedDirectory(directory, identity);
    }

    private void VerifyPinnedDirectory(string directory, FileSystemObjectIdentity current)
    {
        if (!_directoryIdentities.TryGetValue(directory, out FileSystemObjectIdentity pinned))
        {
            throw new InvalidOperationException($"DXF output directory '{directory}' was never staged by this run.");
        }

        if (current.IsLink || !current.IsDirectory || !current.Equals(pinned))
        {
            throw new InvalidOperationException(
                $"DXF output directory '{directory}' was replaced after staging (expected {pinned}, found {current}{(current.IsLink ? ", a link" : string.Empty)}); refusing to restore or delete files through it.");
        }
    }

    /// <summary>
    /// Returns null when neither Revit nor the DXF stage failed to roll back. Otherwise returns one
    /// <see cref="KanizuBootstrapRollbackFailedException"/> that carries the original failure, any Revit rollback
    /// failure already attached to <paramref name="failure"/>, and this stage's DXF rollback errors (F3).
    /// </summary>
    private KanizuBootstrapRollbackFailedException? CombineWithRollbackFailures(Exception failure)
    {
        KanizuBootstrapRollbackFailedException? revitFailure = failure as KanizuBootstrapRollbackFailedException;
        if (!HasRollbackErrors)
        {
            return revitFailure;
        }

        if (revitFailure is not null && revitFailure.DxfRollbackErrors.Count > 0)
        {
            return revitFailure;
        }

        return new KanizuBootstrapRollbackFailedException(
            revitFailure?.PrimaryFailure ?? failure,
            revitFailure?.RevitRollbackFailures ?? Array.Empty<Exception>(),
            RollbackErrors,
            BackupDirectoryPreserved ? _backupRootDirectory : null);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (!_committed && !_rolledBack)
        {
            Rollback();
        }

        _disposed = true;
    }

    private void CleanupBackupDirectoryBestEffort()
    {
        try
        {
            if (Directory.Exists(_backupRootDirectory))
            {
                Directory.Delete(_backupRootDirectory, recursive: true);
            }
        }
        catch (Exception)
        {
            // Ignore temp cleanup failures.
        }
    }
}
