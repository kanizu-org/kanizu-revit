using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
/// Pure safety guards for standalone station-shell and vertical-circulation imports (P0-1 and P0-2):
/// validates sidecar model identity on load, rejects numeric-only or non-owned element targets, and
/// enforces atomic rollback instead of assimilating partial destruction when any replacement fails
/// after pre-delete.
/// </summary>
public static class StandaloneImportSafety
{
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
    /// Executes a standalone import transaction-group lifecycle with P0-2 rollback discipline:
    /// runs the import work, verifies replacements after any pre-delete, assimilates ONLY on full
    /// replacement success, and rolls back cleanly (skipping sidecar persistence) on any failure.
    /// </summary>
    public static TResult ExecuteWithReplacementRollbackGuard<TResult>(
        string handoverKind,
        Action startGroup,
        Func<(TResult Result, StandaloneReplacementOutcome Outcome)> runWork,
        Action assimilateGroup,
        Func<bool> rollBackGroup,
        Action<TResult> persistSidecar)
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
        TResult result;
        try
        {
            (TResult workResult, StandaloneReplacementOutcome outcome) = runWork();
            EnsureReplacementsSucceededAfterPreDelete(handoverKind, outcome);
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

            if (!rolledBack)
            {
                string rollbackDetail = rollbackError?.Message ?? "TransactionGroup.RollBack() did not report RolledBack.";
                throw new InvalidOperationException(
                    $"{ex.Message} Additionally, rolling back the {handoverKind} transaction group failed: {rollbackDetail}",
                    rollbackError ?? ex);
            }

            throw;
        }

        persistSidecar(result);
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
