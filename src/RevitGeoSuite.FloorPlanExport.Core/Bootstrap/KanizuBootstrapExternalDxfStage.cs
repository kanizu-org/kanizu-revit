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

    /// <summary>
    /// Validates <paramref name="targetPath"/> is strictly outside the bootstrap bundle directory,
    /// preserves a byte-for-byte backup if the file already exists, and writes the new DXF content.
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

        string normalizedTarget = KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(targetPath);
        string? targetDir = Path.GetDirectoryName(normalizedTarget);
        if (string.IsNullOrEmpty(targetDir))
        {
            throw new InvalidOperationException($"Cannot determine target directory for DXF '{normalizedTarget}'.");
        }

        // Defense in depth: re-verify target directory is external to B.
        KanizuBootstrapDxfPathResolver.ResolveOutputDirectory(_bootstrapDirectory, targetDir);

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
        writeFileAction(normalizedTarget);
    }

    /// <summary>Convenience overload for writing ASCII DXF text directly.</summary>
    public void StageWriteText(string targetPath, string content, Encoding? encoding = null)
    {
        StageWrite(targetPath, path => File.WriteAllText(path, content ?? string.Empty, encoding ?? Encoding.ASCII));
    }

    /// <summary>Finalizes staged external DXFs and deletes temporary backups after successful Revit assimilation.</summary>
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
    /// created external DXF files staged during this run.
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
                if (entry.ExistedBefore && !string.IsNullOrEmpty(entry.BackupFilePath) && File.Exists(entry.BackupFilePath))
                {
                    string? parent = Path.GetDirectoryName(entry.TargetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    File.Copy(entry.BackupFilePath, entry.TargetPath, overwrite: true);
                }
                else if (!entry.ExistedBefore && File.Exists(entry.TargetPath))
                {
                    File.Delete(entry.TargetPath);
                }
            }
            catch (Exception)
            {
                // Continue restoring remaining files on best-effort rollback.
            }
        }

        CleanupBackupDirectoryBestEffort();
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
