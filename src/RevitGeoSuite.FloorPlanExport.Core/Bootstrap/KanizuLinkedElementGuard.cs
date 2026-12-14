using System;
using System.Collections.Generic;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// The only way import handlers look up or delete a previously linked Revit element (F11 / F12).
/// Elements are found by <c>ElementUniqueId</c> alone: a numeric <c>ElementId</c> is never used, because
/// Revit reuses numeric ids and a stale id can name an unrelated element. Every element must also carry
/// affirmative Kanizu ownership evidence for its link entry before it is reused or deleted.
/// Revit access is passed in as delegates so the policy runs without Revit.
/// </summary>
public static class KanizuLinkedElementGuard
{
    /// <summary>
    /// Returns the live element linked by <paramref name="entry"/>, or null when the entry has no UniqueId, the
    /// UniqueId resolves to nothing, or the element is the wrong class, category, or owner.
    /// <paramref name="getByUniqueId"/> must return null for a missing or invalid element.
    /// </summary>
    public static TElement? ResolveOwnedShellElement<TElement>(
        ShellImportLinkElement entry,
        Func<string, TElement?> getByUniqueId,
        Func<TElement, LiveRevitElementDescriptor> describe)
        where TElement : class
    {
        return ResolveOwned(entry?.ElementUniqueId, getByUniqueId, describe, d => ShellMismatch(entry!, d));
    }

    /// <inheritdoc cref="ResolveOwnedShellElement{TElement}"/>
    public static TElement? ResolveOwnedVerticalElement<TElement>(
        VerticalImportLinkElement entry,
        Func<string, TElement?> getByUniqueId,
        Func<TElement, LiveRevitElementDescriptor> describe)
        where TElement : class
    {
        return ResolveOwned(entry?.ElementUniqueId, getByUniqueId, describe, d => VerticalMismatch(entry!, d));
    }

    /// <summary>
    /// Deletes the element linked by <paramref name="entry"/> and proves it is gone. Returns false when the
    /// element was already absent. Throws when the entry has no UniqueId (a numeric ElementId is never trusted),
    /// when the live element is not Kanizu-owned for this entry, when <paramref name="delete"/> fails, or when
    /// the element still exists afterwards, so an old element can never survive as an orphan.
    /// </summary>
    public static bool DeleteOwnedShellElement<TElement>(
        ShellImportLinkElement entry,
        Func<string, TElement?> getByUniqueId,
        Func<TElement, LiveRevitElementDescriptor> describe,
        Action<TElement> delete)
        where TElement : class
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        return DeleteOwned("station-shell", entry.CanonicalId, entry.ElementUniqueId, getByUniqueId, describe, d => ShellMismatch(entry, d), delete);
    }

    /// <inheritdoc cref="DeleteOwnedShellElement{TElement}"/>
    public static bool DeleteOwnedVerticalElement<TElement>(
        VerticalImportLinkElement entry,
        Func<string, TElement?> getByUniqueId,
        Func<TElement, LiveRevitElementDescriptor> describe,
        Action<TElement> delete)
        where TElement : class
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        return DeleteOwned("vertical-circulation", entry.CanonicalId, entry.ElementUniqueId, getByUniqueId, describe, d => VerticalMismatch(entry, d), delete);
    }

    private static TElement? ResolveOwned<TElement>(
        string? uniqueId,
        Func<string, TElement?> getByUniqueId,
        Func<TElement, LiveRevitElementDescriptor> describe,
        Func<LiveRevitElementDescriptor, string?> mismatch)
        where TElement : class
    {
        if (getByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(getByUniqueId));
        }

        if (describe is null)
        {
            throw new ArgumentNullException(nameof(describe));
        }

        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return null;
        }

        TElement? element = getByUniqueId(uniqueId!.Trim());
        if (element is null)
        {
            return null;
        }

        return mismatch(describe(element)) is null ? element : null;
    }

    private static bool DeleteOwned<TElement>(
        string handoverKind,
        string? canonicalId,
        string? uniqueId,
        Func<string, TElement?> getByUniqueId,
        Func<TElement, LiveRevitElementDescriptor> describe,
        Func<LiveRevitElementDescriptor, string?> mismatch,
        Action<TElement> delete)
        where TElement : class
    {
        if (getByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(getByUniqueId));
        }

        if (describe is null)
        {
            throw new ArgumentNullException(nameof(describe));
        }

        if (delete is null)
        {
            throw new ArgumentNullException(nameof(delete));
        }

        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            throw new InvalidOperationException(
                $"Refusing to delete {handoverKind} element '{canonicalId}': its link has no ElementUniqueId, and a numeric ElementId is never trusted for deletion.");
        }

        string uid = uniqueId!.Trim();
        TElement? element = getByUniqueId(uid);
        if (element is null)
        {
            return false;
        }

        string? reason = mismatch(describe(element));
        if (reason is not null)
        {
            throw new InvalidOperationException(
                $"Refusing to delete {handoverKind} element '{canonicalId}' (UniqueId '{uid}'): {reason}.");
        }

        try
        {
            delete(element);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to delete {handoverKind} element '{canonicalId}' (UniqueId '{uid}'): {ex.Message}",
                ex);
        }

        if (getByUniqueId(uid) is not null)
        {
            throw new InvalidOperationException(
                $"{handoverKind} element '{canonicalId}' (UniqueId '{uid}') still exists after deletion; refusing to continue with an orphaned element.");
        }

        return true;
    }

    private static string? ShellMismatch(ShellImportLinkElement entry, LiveRevitElementDescriptor descriptor) =>
        KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForShellLink(entry, descriptor, out string? reason)
            ? null
            : reason ?? "live element does not match its link";

    private static string? VerticalMismatch(VerticalImportLinkElement entry, LiveRevitElementDescriptor descriptor) =>
        KanizuBootstrapLegacySidecarMigrator.ValidateLiveElementForVerticalLink(entry, descriptor, out string? reason)
            ? null
            : reason ?? "live element does not match its link";
}

/// <summary>Result of cutting one void through every host floor it overlaps.</summary>
public sealed class VoidHostCutResult<TOpening>
    where TOpening : class
{
    internal VoidHostCutResult(IReadOnlyList<(TOpening Opening, long HostId)> openings, IReadOnlyList<string> errors)
    {
        Openings = openings;
        Errors = errors;
    }

    /// <summary>Every created opening with its host id. Empty unless every host was cut and verified.</summary>
    public IReadOnlyList<(TOpening Opening, long HostId)> Openings { get; }

    public IReadOnlyList<string> Errors { get; }

    public bool Succeeded => Errors.Count == 0 && Openings.Count > 0;
}

/// <summary>
/// All-or-nothing policy for multi-host void cuts (F11): a void is only Created/Updated when every expected
/// host opening was created and verified to exist. If any host cut fails, every opening created for the void
/// is rolled back, so a partial replacement can never be reported as Updated or assimilated.
/// </summary>
public static class VoidHostCutPolicy
{
    /// <param name="hostIds">Ids of every host floor the void overlaps.</param>
    /// <param name="cut">Creates the opening in one host. Throws on failure.</param>
    /// <param name="existsAfterCut">Returns true when the created opening is valid and found again by its UniqueId.</param>
    /// <param name="commit">Commits all cuts together (called only when every cut succeeded). Returns null on success or a failure description.</param>
    /// <param name="rollBack">Rolls back every cut made for this void.</param>
    public static VoidHostCutResult<TOpening> CutAllOrNothing<TOpening>(
        IReadOnlyList<long> hostIds,
        Func<long, TOpening> cut,
        Func<TOpening, bool> existsAfterCut,
        Func<string?> commit,
        Action rollBack)
        where TOpening : class
    {
        if (hostIds is null || hostIds.Count == 0)
        {
            throw new ArgumentException("At least one host is required.", nameof(hostIds));
        }

        List<(TOpening Opening, long HostId)> created = new();
        List<string> errors = new();
        foreach (long hostId in hostIds)
        {
            try
            {
                TOpening opening = cut(hostId)
                    ?? throw new InvalidOperationException("Revit returned no opening.");
                created.Add((opening, hostId));
            }
            catch (Exception ex)
            {
                errors.Add($"Floor {hostId}: {ex.Message}");
            }
        }

        if (errors.Count == 0)
        {
            foreach ((TOpening opening, long hostId) in created)
            {
                if (!existsAfterCut(opening))
                {
                    errors.Add($"Floor {hostId}: the created opening could not be found again in the document.");
                }
            }
        }

        if (errors.Count == 0)
        {
            string? commitFailure = commit();
            if (commitFailure is null)
            {
                return new VoidHostCutResult<TOpening>(created.AsReadOnly(), Array.Empty<string>());
            }

            errors.Add(commitFailure);
        }

        rollBack();
        errors.Insert(
            0,
            $"Cut {created.Count} of {hostIds.Count} host floor(s); every opening for this void was rolled back.");
        return new VoidHostCutResult<TOpening>(Array.Empty<(TOpening, long)>(), errors.AsReadOnly());
    }
}
