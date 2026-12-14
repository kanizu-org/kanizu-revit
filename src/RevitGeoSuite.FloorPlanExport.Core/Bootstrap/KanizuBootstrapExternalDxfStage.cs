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
        public BackupEntry(string targetPath, bool existedBefore, string? backupFilePath)
        {
            TargetPath = targetPath;
            ExistedBefore = existedBefore;
            BackupFilePath = backupFilePath;
        }

        public string TargetPath { get; }

        public bool ExistedBefore { get; }

        public string? BackupFilePath { get; }
    }

    private readonly string _bootstrapDirectory;
    private readonly string _backupRootDirectory;
    private readonly Dictionary<string, BackupEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _rollbackErrors = new();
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
    /// Validates <paramref name="targetPath"/> (both its parent directory and the file path itself) is strictly
    /// outside the bootstrap bundle directory and not a symlink/reparse point, preserves a byte-for-byte backup
    /// if the file already exists, and writes the new DXF content.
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

        if (!_entries.ContainsKey(normalizedTarget))
        {
            bool existedBefore = File.Exists(normalizedTarget);
            string? backupPath = null;
            if (existedBefore)
            {
                Directory.CreateDirectory(_backupRootDirectory);
                backupPath = Path.Combine(_backupRootDirectory, Guid.NewGuid().ToString("N") + ".bak");
                File.Copy(normalizedTarget, backupPath, overwrite: true);
            }

            _entries[normalizedTarget] = new BackupEntry(normalizedTarget, existedBefore, backupPath);
        }

        Directory.CreateDirectory(targetDir);
        // Re-verify the destination file path itself immediately before writing.
        KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bootstrapDirectory, normalizedTarget);
        writeFileAction(normalizedTarget);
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
    /// propagates an exception containing <see cref="FormatRollbackErrorReport"/> whenever rollback fails
    /// instead of letting <see cref="Dispose"/> silently swallow rollback errors (P0-4 / F3).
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
            if (HasRollbackErrors)
            {
                string? preservedBackupDir = BackupDirectoryPreserved ? _backupRootDirectory : null;
                string report = FormatRollbackErrorReport();
                bool alreadyReported = !string.IsNullOrEmpty(report)
                    && ex.Message.IndexOf(_backupRootDirectory, StringComparison.OrdinalIgnoreCase) >= 0;
                string combinedMessage = alreadyReported ? ex.Message : $"{ex.Message} {report}";
                onFailure?.Invoke(combinedMessage, preservedBackupDir, RollbackErrors);
                if (alreadyReported)
                {
                    throw;
                }

                throw new InvalidOperationException(combinedMessage, ex);
            }

            onFailure?.Invoke(ex.Message, null, Array.Empty<string>());
            throw;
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
            if (HasRollbackErrors)
            {
                throw new InvalidOperationException(
                    $"{ex.Message} {FormatRollbackErrorReport()}",
                    ex);
            }

            throw;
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
                // F1: Revalidate BOTH the full parent directory chain (same physical/reparse-point check
                // used during staging) AND the final destination file path itself before restoring or
                // deleting any file, so a replaced parent junction cannot redirect rollback into B.
                KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bootstrapDirectory, entry.TargetPath);

                if (entry.ExistedBefore)
                {
                    if (string.IsNullOrEmpty(entry.BackupFilePath) || !File.Exists(entry.BackupFilePath))
                    {
                        throw new FileNotFoundException(
                            $"Backup file '{entry.BackupFilePath ?? "(null)"}' is missing for '{entry.TargetPath}'.");
                    }

                    string? parent = Path.GetDirectoryName(entry.TargetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    // Re-verify parent chain and target file immediately before overwriting.
                    KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(_bootstrapDirectory, entry.TargetPath);
                    File.Copy(entry.BackupFilePath, entry.TargetPath, overwrite: true);
                }
                else if (File.Exists(entry.TargetPath))
                {
                    File.Delete(entry.TargetPath);
                }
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
