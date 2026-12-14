using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Safety;

/// <summary>
/// Document identity recorded in a standalone import link sidecar (<c>*.shell-import.json</c> or
/// <c>*.vertical-import.json</c>) or read from the active Revit document (P0-1).
/// </summary>
public sealed class StandaloneSidecarModelIdentity
{
    public StandaloneSidecarModelIdentity(string? modelId, string? title, string? path)
    {
        ModelId = Normalize(modelId);
        Title = Normalize(title);
        Path = Normalize(path);
    }

    public string? ModelId { get; }

    public string? Title { get; }

    public string? Path { get; }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
}

/// <summary>
/// Outcome of checking whether a standalone import transaction group may be assimilated after
/// pre-deleting previously linked elements (P0-2).
/// </summary>
public sealed class StandaloneReplacementOutcome
{
    public StandaloneReplacementOutcome(
        IReadOnlyCollection<string> preDeletedCanonicalIds,
        IReadOnlyCollection<string> replacedCanonicalIds,
        IReadOnlyCollection<string> failedItemIds)
    {
        PreDeletedCanonicalIds = preDeletedCanonicalIds ?? throw new ArgumentNullException(nameof(preDeletedCanonicalIds));
        ReplacedCanonicalIds = replacedCanonicalIds ?? throw new ArgumentNullException(nameof(replacedCanonicalIds));
        FailedItemIds = failedItemIds ?? throw new ArgumentNullException(nameof(failedItemIds));
    }

    public IReadOnlyCollection<string> PreDeletedCanonicalIds { get; }

    public IReadOnlyCollection<string> ReplacedCanonicalIds { get; }

    public IReadOnlyCollection<string> FailedItemIds { get; }
}

/// <summary>
/// Manages atomic, recoverable persistence of a standalone import link sidecar across a Revit
/// <c>TransactionGroup</c> assimilation boundary (P0-2): writes and installs the new sidecar with a
/// same-directory backup BEFORE assimilation so save failures roll back Revit cleanly, restores the
/// exact pre-import sidecar (or deletes a newly created one) if assimilation fails, and cleans up the
/// backup once assimilation commits.
/// </summary>
public sealed class StandaloneSidecarTransaction : IDisposable
{
    private byte[]? _originalBytes;
    private bool _completed;

    public StandaloneSidecarTransaction(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Sidecar path is required.", nameof(targetPath));
        }

        TargetPath = Path.GetFullPath(targetPath);
    }

    public string TargetPath { get; }

    public string? BackupPath { get; private set; }

    public bool HadPreviousFile { get; private set; }

    public bool Applied { get; private set; }

    /// <summary>
    /// Atomically installs <paramref name="jsonContent"/> at <see cref="TargetPath"/>, retaining a
    /// backup of any existing file so <see cref="Rollback"/> can restore it if assimilation fails.
    /// </summary>
    public void Apply(string jsonContent)
    {
        if (jsonContent is null)
        {
            throw new ArgumentNullException(nameof(jsonContent));
        }

        if (Directory.Exists(TargetPath))
        {
            throw new IOException($"Cannot write sidecar '{TargetPath}': path exists as a directory.");
        }

        string? directory = Path.GetDirectoryName(TargetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory!);
        }

        if (File.Exists(TargetPath))
        {
            _originalBytes = File.ReadAllBytes(TargetPath);
            HadPreviousFile = true;
            BackupPath = $"{TargetPath}.bak.{Guid.NewGuid():N}";
        }
        else
        {
            _originalBytes = null;
            HadPreviousFile = false;
            BackupPath = null;
        }

        string tempPath = $"{TargetPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tempPath, jsonContent, new UTF8Encoding(false));
            if (HadPreviousFile)
            {
                File.Replace(tempPath, TargetPath, BackupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, TargetPath);
            }

            Applied = true;
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>Finalizes the sidecar update after Revit assimilation commits by removing the backup.</summary>
    public void Complete()
    {
        _completed = true;
        if (!string.IsNullOrWhiteSpace(BackupPath))
        {
            TryDeleteFile(BackupPath!);
        }
    }

    /// <summary>
    /// Restores <see cref="TargetPath"/> to its exact pre-import state after Revit rollback:
    /// restores the previous file from backup (or in-memory bytes), or deletes a newly created file.
    /// </summary>
    public void Rollback()
    {
        if (!Applied)
        {
            return;
        }

        if (HadPreviousFile)
        {
            if (!string.IsNullOrWhiteSpace(BackupPath) && File.Exists(BackupPath))
            {
                if (File.Exists(TargetPath))
                {
                    File.Replace(BackupPath!, TargetPath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(BackupPath!, TargetPath);
                }
            }
            else if (_originalBytes is not null)
            {
                string restoreTemp = $"{TargetPath}.restore.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(restoreTemp, _originalBytes);
                    if (File.Exists(TargetPath))
                    {
                        File.Replace(restoreTemp, TargetPath, null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(restoreTemp, TargetPath);
                    }
                }
                finally
                {
                    TryDeleteFile(restoreTemp);
                }
            }
            else
            {
                throw new IOException($"Cannot restore previous sidecar '{TargetPath}': no backup is available.");
            }
        }
        else if (File.Exists(TargetPath))
        {
            File.Delete(TargetPath);
        }

        Applied = false;
    }

    public void Dispose()
    {
        if (_completed && !string.IsNullOrWhiteSpace(BackupPath))
        {
            TryDeleteFile(BackupPath!);
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Pure safety guards for standalone station-shell and vertical-circulation imports (P0-1 and P0-2):
/// validates sidecar model identity on load, fails closed on unreadable/unsupported existing sidecars,
/// rejects numeric-only or non-owned element targets, and enforces atomic rollback + recoverable
/// sidecar persistence across Revit assimilation boundaries.
/// </summary>
public static class StandaloneImportSafety
{
    /// <summary>
    /// Loads and validates an existing station-shell sidecar, failing closed whenever a sidecar entry
    /// exists on disk but cannot be read, has an unsupported version/format, belongs to a different
    /// model, or references invalid/non-owned elements (P0-1). Returns null ONLY when absent.
    /// </summary>
    public static ShellImportLinkFile? LoadExistingShellSidecar(
        string sidecarPath,
        StandaloneSidecarModelIdentity activeModel,
        Func<string, LiveRevitElementDescriptor?> resolveLiveByUniqueId)
    {
        if (activeModel is null)
        {
            throw new ArgumentNullException(nameof(activeModel));
        }

        if (resolveLiveByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveByUniqueId));
        }

        if (!ProbeExistingSidecar("station-shell", sidecarPath))
        {
            return null;
        }

        ShellImportLinkFile loaded;
        try
        {
            loaded = ShellImportLinkFile.Load(sidecarPath);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            string sidecarLabel = string.IsNullOrWhiteSpace(sidecarPath)
                ? "station-shell link sidecar"
                : $"'{Path.GetFileName(sidecarPath)}'";
            throw new InvalidOperationException(
                $"Refusing to ignore existing station-shell link sidecar {sidecarLabel}: it could not be read or validated ({ex.Message}). " +
                "Fix or remove the sidecar before retrying.",
                ex);
        }

        ValidateSidecarModel(
            "station-shell",
            sidecarPath,
            new StandaloneSidecarModelIdentity(loaded.Model?.ModelId, loaded.Model?.Title, loaded.Model?.Path),
            activeModel,
            loaded.Elements.Count);

        ValidateShellSidecarLinks(loaded, sidecarPath, resolveLiveByUniqueId);
        return loaded;
    }

    /// <summary>
    /// Loads and validates an existing vertical-circulation sidecar, failing closed whenever a sidecar
    /// entry exists on disk but cannot be read, has an unsupported version/format, belongs to a
    /// different model, or references invalid/non-owned elements (P0-1). Returns null ONLY when absent.
    /// </summary>
    public static VerticalImportLinkFile? LoadExistingVerticalSidecar(
        string sidecarPath,
        StandaloneSidecarModelIdentity activeModel,
        Func<string, LiveRevitElementDescriptor?> resolveLiveByUniqueId)
    {
        if (activeModel is null)
        {
            throw new ArgumentNullException(nameof(activeModel));
        }

        if (resolveLiveByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveByUniqueId));
        }

        if (!ProbeExistingSidecar("vertical-circulation", sidecarPath))
        {
            return null;
        }

        VerticalImportLinkFile loaded;
        try
        {
            loaded = VerticalImportLinkFile.Load(sidecarPath);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            string sidecarLabel = string.IsNullOrWhiteSpace(sidecarPath)
                ? "vertical-circulation link sidecar"
                : $"'{Path.GetFileName(sidecarPath)}'";
            throw new InvalidOperationException(
                $"Refusing to ignore existing vertical-circulation link sidecar {sidecarLabel}: it could not be read or validated ({ex.Message}). " +
                "Fix or remove the sidecar before retrying.",
                ex);
        }

        ValidateSidecarModel(
            "vertical-circulation",
            sidecarPath,
            new StandaloneSidecarModelIdentity(loaded.Model?.ModelId, loaded.Model?.Title, loaded.Model?.Path),
            activeModel,
            loaded.Elements.Count);

        ValidateVerticalSidecarLinks(loaded, sidecarPath, resolveLiveByUniqueId);
        return loaded;
    }

    private static bool ProbeExistingSidecar(string handoverKind, string sidecarPath)
    {
        if (string.IsNullOrWhiteSpace(sidecarPath))
        {
            return false;
        }

        string sidecarLabel = $"'{Path.GetFileName(sidecarPath)}'";
        if (Directory.Exists(sidecarPath))
        {
            throw new InvalidOperationException(
                $"Refusing to ignore existing {handoverKind} link sidecar {sidecarLabel}: the sidecar path exists as a directory.");
        }

        if (File.Exists(sidecarPath))
        {
            return true;
        }

        try
        {
            // Distinguish genuine absence from inaccessible paths or broken symlinks (which File.Exists reports as false).
            _ = File.GetAttributes(sidecarPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Refusing to ignore existing {handoverKind} link sidecar {sidecarLabel}: path could not be accessed ({ex.Message}).",
                ex);
        }
    }
    /// <summary>
    /// Verifies that a loaded sidecar's recorded <c>Model</c> matches the active Revit document (P0-1).
    /// Throws <see cref="InvalidOperationException"/> when the sidecar belongs to a different model or
    /// cannot be verified against the active document.
    /// </summary>
    public static void ValidateSidecarModel(
        string handoverKind,
        string sidecarPath,
        StandaloneSidecarModelIdentity sidecarModel,
        StandaloneSidecarModelIdentity activeModel,
        int elementCount)
    {
        if (sidecarModel is null)
        {
            throw new ArgumentNullException(nameof(sidecarModel));
        }

        if (activeModel is null)
        {
            throw new ArgumentNullException(nameof(activeModel));
        }

        string sidecarLabel = string.IsNullOrWhiteSpace(sidecarPath)
            ? $"{handoverKind} link sidecar"
            : $"'{Path.GetFileName(sidecarPath)}'";

        if (sidecarModel.ModelId is not null)
        {
            if (activeModel.ModelId is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to load {handoverKind} sidecar {sidecarLabel}: it belongs to model ID '{sidecarModel.ModelId}', " +
                    "but the active Revit document has no matching ModelId.");
            }

            if (!string.Equals(sidecarModel.ModelId, activeModel.ModelId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Refusing to load {handoverKind} sidecar {sidecarLabel}: it belongs to model ID '{sidecarModel.ModelId}', " +
                    $"which does not match the active Revit document's model ID '{activeModel.ModelId}'.");
            }

            return;
        }

        // Legacy sidecar without ModelId: verify against document path and title.
        string? normalizedSidecarPath = NormalizeModelPath(sidecarModel.Path);
        string? normalizedActivePath = NormalizeModelPath(activeModel.Path);
        if (normalizedSidecarPath is not null && normalizedActivePath is not null)
        {
            if (!string.Equals(normalizedSidecarPath, normalizedActivePath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Refusing to load {handoverKind} sidecar {sidecarLabel}: it belongs to model '{sidecarModel.Path}', " +
                    $"which does not match the active Revit document '{activeModel.Path}'.");
            }

            return;
        }

        string? normalizedSidecarTitle = NormalizeModelTitle(sidecarModel.Title);
        string? normalizedActiveTitle = NormalizeModelTitle(activeModel.Title);
        if (normalizedSidecarTitle is not null && normalizedActiveTitle is not null)
        {
            if (!string.Equals(normalizedSidecarTitle, normalizedActiveTitle, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Refusing to load {handoverKind} sidecar {sidecarLabel}: it belongs to model '{sidecarModel.Title}', " +
                    $"which does not match the active Revit document '{activeModel.Title}'.");
            }

            if (normalizedSidecarPath is not null && normalizedActivePath is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to load {handoverKind} sidecar {sidecarLabel}: it belongs to saved model '{sidecarModel.Path}', " +
                    "but the active Revit document has not been saved to that path.");
            }

            return;
        }

        if (elementCount > 0)
        {
            throw new InvalidOperationException(
                $"Refusing to load {handoverKind} sidecar {sidecarLabel}: it contains {elementCount} linked element(s) " +
                "but does not identify the active Revit model.");
        }
    }

    /// <summary>
    /// Validates every link entry in a standalone <see cref="ShellImportLinkFile"/> against live Revit
    /// elements resolved strictly by <c>ElementUniqueId</c> (P0-1). Refuses blank UniqueIds (no numeric
    /// ElementId fallback) and refuses any live element whose class, category, or Kanizu ownership does
    /// not match its link entry.
    /// </summary>
    public static void ValidateShellSidecarLinks(
        ShellImportLinkFile linkFile,
        string sidecarPath,
        Func<string, LiveRevitElementDescriptor?> resolveLiveByUniqueId)
    {
        if (linkFile is null)
        {
            throw new ArgumentNullException(nameof(linkFile));
        }

        if (resolveLiveByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveByUniqueId));
        }

        string sidecarLabel = string.IsNullOrWhiteSpace(sidecarPath)
            ? "station-shell link sidecar"
            : $"'{Path.GetFileName(sidecarPath)}'";

        foreach (ShellImportLinkElement entry in linkFile.Elements)
        {
            if (entry is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to load station-shell sidecar {sidecarLabel}: it contains a null link entry.");
            }

            if (string.IsNullOrWhiteSpace(entry.ElementUniqueId))
            {
                throw new InvalidOperationException(
                    $"Refusing to load station-shell sidecar {sidecarLabel}: entry '{entry.CanonicalId}' has no ElementUniqueId " +
                    "(numeric ElementId fallback is prohibited).");
            }

            string uid = entry.ElementUniqueId.Trim();
            LiveRevitElementDescriptor? live = resolveLiveByUniqueId(uid);
            if (live is null)
            {
                continue;
            }

            if (!KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForShellLink(entry, live, out string? reason))
            {
                throw new InvalidOperationException(
                    $"Refusing to load station-shell sidecar {sidecarLabel}: linked element '{entry.CanonicalId}' (UniqueId '{uid}') " +
                    $"conflicts with the live Revit element ({reason ?? "ownership or class mismatch"}).");
            }
        }
    }

    /// <summary>
    /// Validates every link entry in a standalone <see cref="VerticalImportLinkFile"/> against live Revit
    /// elements resolved strictly by <c>ElementUniqueId</c> (P0-1). Refuses blank UniqueIds (no numeric
    /// ElementId fallback) and refuses any live element whose class, category, or Kanizu ownership does
    /// not match its link entry.
    /// </summary>
    public static void ValidateVerticalSidecarLinks(
        VerticalImportLinkFile linkFile,
        string sidecarPath,
        Func<string, LiveRevitElementDescriptor?> resolveLiveByUniqueId)
    {
        if (linkFile is null)
        {
            throw new ArgumentNullException(nameof(linkFile));
        }

        if (resolveLiveByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveByUniqueId));
        }

        string sidecarLabel = string.IsNullOrWhiteSpace(sidecarPath)
            ? "vertical-circulation link sidecar"
            : $"'{Path.GetFileName(sidecarPath)}'";

        foreach (VerticalImportLinkElement entry in linkFile.Elements)
        {
            if (entry is null)
            {
                throw new InvalidOperationException(
                    $"Refusing to load vertical-circulation sidecar {sidecarLabel}: it contains a null link entry.");
            }

            if (string.IsNullOrWhiteSpace(entry.ElementUniqueId))
            {
                throw new InvalidOperationException(
                    $"Refusing to load vertical-circulation sidecar {sidecarLabel}: entry '{entry.CanonicalId}' has no ElementUniqueId " +
                    "(numeric ElementId fallback is prohibited).");
            }

            string uid = entry.ElementUniqueId.Trim();
            LiveRevitElementDescriptor? live = resolveLiveByUniqueId(uid);
            if (live is null)
            {
                continue;
            }

            if (!KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForVerticalLink(entry, live, out string? reason))
            {
                throw new InvalidOperationException(
                    $"Refusing to load vertical-circulation sidecar {sidecarLabel}: linked element '{entry.CanonicalId}' (UniqueId '{uid}') " +
                    $"conflicts with the live Revit element ({reason ?? "ownership or class mismatch"}).");
            }
        }
    }

    /// <summary>
    /// Verifies that every pre-deleted element was replaced and no item failed after pre-delete (P0-2).
    /// Throws <see cref="InvalidOperationException"/> when any pre-deleted element was not replaced or
    /// any item failed after pre-delete, preventing the caller from assimilating partial destruction.
    /// </summary>
    public static void EnsureReplacementsSucceededAfterPreDelete(
        string handoverKind,
        StandaloneReplacementOutcome outcome)
    {
        if (outcome is null)
        {
            throw new ArgumentNullException(nameof(outcome));
        }

        if (outcome.PreDeletedCanonicalIds.Count == 0)
        {
            return;
        }

        HashSet<string> replaced = new(outcome.ReplacedCanonicalIds, StringComparer.Ordinal);
        List<string> missingReplacements = outcome.PreDeletedCanonicalIds
            .Where(id => !replaced.Contains(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        if (outcome.FailedItemIds.Count == 0 && missingReplacements.Count == 0)
        {
            return;
        }

        List<string> details = new();
        if (missingReplacements.Count > 0)
        {
            details.Add(string.Format(
                CultureInfo.InvariantCulture,
                "{0} of {1} pre-deleted element(s) were not replaced ({2})",
                missingReplacements.Count,
                outcome.PreDeletedCanonicalIds.Count,
                FormatIdSample(missingReplacements)));
        }

        if (outcome.FailedItemIds.Count > 0)
        {
            details.Add(string.Format(
                CultureInfo.InvariantCulture,
                "{0} item(s) failed during replacement ({1})",
                outcome.FailedItemIds.Count,
                FormatIdSample(outcome.FailedItemIds)));
        }

        throw new InvalidOperationException(
            $"Rolling back {handoverKind} import after pre-deleting {outcome.PreDeletedCanonicalIds.Count} existing element(s): " +
            string.Join("; ", details) +
            ". Previous Revit geometry and link sidecar mappings were preserved.");
    }

    /// <summary>
    /// Executes a standalone import transaction-group lifecycle with P0-2 rollback and recoverable
    /// sidecar persistence discipline: runs the import work, verifies replacements after any
    /// pre-delete, persists the sidecar BEFORE assimilating so save failures roll back Revit cleanly,
    /// assimilates ONLY after persistence succeeds, restores the sidecar if assimilation fails after
    /// Revit rollback, and finalizes the sidecar once assimilation commits.
    /// </summary>
    public static TResult ExecuteWithReplacementRollbackGuard<TResult>(
        string handoverKind,
        Action startGroup,
        Func<(TResult Result, StandaloneReplacementOutcome Outcome)> runWork,
        Action assimilateGroup,
        Func<bool> rollBackGroup,
        Action<TResult> persistSidecar,
        Action? rollbackSidecar = null,
        Action? finalizeSidecar = null)
    {
        if (startGroup is null)
        {
            throw new ArgumentNullException(nameof(startGroup));
        }

        if (runWork is null)
        {
            throw new ArgumentNullException(nameof(runWork));
        }

        if (assimilateGroup is null)
        {
            throw new ArgumentNullException(nameof(assimilateGroup));
        }

        if (rollBackGroup is null)
        {
            throw new ArgumentNullException(nameof(rollBackGroup));
        }

        if (persistSidecar is null)
        {
            throw new ArgumentNullException(nameof(persistSidecar));
        }

        startGroup();
        bool sidecarPersisted = false;
        TResult result;
        try
        {
            (TResult workResult, StandaloneReplacementOutcome outcome) = runWork();
            EnsureReplacementsSucceededAfterPreDelete(handoverKind, outcome);
            persistSidecar(workResult);
            sidecarPersisted = true;
            assimilateGroup();
            result = workResult;
        }
        catch (Exception ex)
        {
            bool rolledBack;
            Exception? rollbackError = null;
            try
            {
                rolledBack = rollBackGroup();
            }
            catch (Exception rbEx)
            {
                rolledBack = false;
                rollbackError = rbEx;
            }

            Exception? sidecarRollbackError = null;
            if (sidecarPersisted && rolledBack && rollbackSidecar is not null)
            {
                try
                {
                    rollbackSidecar();
                }
                catch (Exception scEx)
                {
                    sidecarRollbackError = scEx;
                }
            }

            if (!rolledBack)
            {
                string rollbackDetail = rollbackError?.Message ?? "TransactionGroup.RollBack() did not report RolledBack.";
                string sidecarNote = sidecarPersisted
                    ? " The staged sidecar update and any backup were left intact for recovery."
                    : string.Empty;
                throw new InvalidOperationException(
                    $"{ex.Message} Additionally, rolling back the {handoverKind} transaction group failed: {rollbackDetail}{sidecarNote}",
                    rollbackError ?? ex);
            }

            if (sidecarRollbackError is not null)
            {
                throw new InvalidOperationException(
                    $"{ex.Message} The {handoverKind} transaction group was rolled back, but restoring the previous link sidecar failed: {sidecarRollbackError.Message}",
                    sidecarRollbackError);
            }

            throw;
        }

        if (finalizeSidecar is not null)
        {
            try
            {
                finalizeSidecar();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return result;
    }

    private static string? NormalizeModelPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string trimmed = path!.Trim().Replace('/', '\\');
        return trimmed.TrimEnd('\\');
    }

    private static string? NormalizeModelTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        string trimmed = title!.Trim();
        if (trimmed.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(0, trimmed.Length - 4).TrimEnd();
        }

        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string FormatIdSample(IEnumerable<string> ids)
    {
        List<string> list = ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count <= 5)
        {
            return string.Join(", ", list);
        }

        return string.Join(", ", list.Take(5)) + string.Format(CultureInfo.InvariantCulture, ", +{0} more", list.Count - 5);
    }
}
