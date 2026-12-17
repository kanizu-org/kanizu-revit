using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Live Revit element metadata snapshot used to verify that a legacy-sidecar or link-file
/// <c>ElementUniqueId</c> resolves to an element of the expected Revit class/category and
/// compatible Kanizu ownership metadata before migration or deletion (P0-1 / F12).
/// </summary>
public sealed class LiveRevitElementDescriptor
{
    public LiveRevitElementDescriptor(
        string uniqueId,
        string elementClass,
        string? categoryName = null,
        string? directShapeApplicationId = null,
        string? directShapeApplicationDataId = null,
        string? gisId = null,
        string? gisRevitKey = null,
        string? kanizuOwnerApplicationId = null,
        string? kanizuOwnerLinkKey = null,
        IReadOnlyList<string>? dependentUniqueIds = null,
        bool isPinned = false,
        bool isInGroup = false,
        bool isInDesignOption = false,
        bool isWorksharedBlocked = false,
        string? liveElementDigest = null)
    {
        UniqueId = uniqueId ?? string.Empty;
        DependentUniqueIds = dependentUniqueIds ?? Array.Empty<string>();
        IsPinned = isPinned;
        IsInGroup = isInGroup;
        IsInDesignOption = isInDesignOption;
        IsWorksharedBlocked = isWorksharedBlocked;
        LiveElementDigest = liveElementDigest;
        ElementClass = elementClass ?? string.Empty;
        CategoryName = string.IsNullOrWhiteSpace(categoryName) ? null : categoryName!.Trim();
        DirectShapeApplicationId = string.IsNullOrWhiteSpace(directShapeApplicationId) ? null : directShapeApplicationId!.Trim();
        DirectShapeApplicationDataId = string.IsNullOrWhiteSpace(directShapeApplicationDataId) ? null : directShapeApplicationDataId!.Trim();
        GisId = string.IsNullOrWhiteSpace(gisId) ? null : gisId!.Trim();
        GisRevitKey = string.IsNullOrWhiteSpace(gisRevitKey) ? null : gisRevitKey!.Trim();
        KanizuOwnerApplicationId = string.IsNullOrWhiteSpace(kanizuOwnerApplicationId) ? null : kanizuOwnerApplicationId!.Trim();
        KanizuOwnerLinkKey = string.IsNullOrWhiteSpace(kanizuOwnerLinkKey) ? null : kanizuOwnerLinkKey!.Trim();
    }

    public string UniqueId { get; }

    /// <summary>Canonical Revit element class token (<c>Wall</c>, <c>FamilyInstance</c>, <c>Opening</c>, <c>Stairs</c>, <c>DirectShape</c>, or CLR type name).</summary>
    public string ElementClass { get; }

    /// <summary>Optional <c>BuiltInCategory</c> name (e.g. <c>OST_Walls</c>, <c>OST_Doors</c>, <c>OST_SpecialityEquipment</c>).</summary>
    public string? CategoryName { get; }

    /// <summary>For <c>DirectShape</c> elements, <c>DirectShape.ApplicationId</c> (e.g. <c>Kanizu.ShellImport</c> or <c>Kanizu.VerticalImport</c>).</summary>
    public string? DirectShapeApplicationId { get; }

    /// <summary>For <c>DirectShape</c> elements, <c>DirectShape.ApplicationDataId</c> (canonical ID).</summary>
    public string? DirectShapeApplicationDataId { get; }

    /// <summary>Optional Kanizu shared parameter <c>id</c> / <c>gis_id</c> stamped on the live Revit element.</summary>
    public string? GisId { get; }

    /// <summary>Optional Kanizu shared parameter <c>gis_key</c> / <c>gis_revit_key</c> stamped on the live Revit element.</summary>
    public string? GisRevitKey { get; }

    /// <summary>
    /// Owner application of the Kanizu element-ownership stamp written when Kanizu created the element
    /// (<c>Kanizu.ShellImport</c> or <c>Kanizu.VerticalImport</c>), or null when the element carries no stamp.
    /// </summary>
    public string? KanizuOwnerApplicationId { get; }

    /// <summary>Exact link key recorded in the Kanizu element-ownership stamp (for example <c>void-1::host:501</c>).</summary>
    public string? KanizuOwnerLinkKey { get; }

    /// <summary>
    /// <c>UniqueId</c>s of protected dependents Revit deletes together with this element,
    /// including hosted openings, railings, tags and other annotations. Internal sketches are excluded.
    /// </summary>
    public IReadOnlyList<string> DependentUniqueIds { get; }
    public bool IsPinned { get; }
    public bool IsInGroup { get; }
    public bool IsInDesignOption { get; }
    public bool IsWorksharedBlocked { get; }
    public string? LiveElementDigest { get; }
}

/// <summary>Outcome of resolving model-owned or read-only migrated legacy v1 handover linkage.</summary>
public sealed class HandoverLinkResolutionResult<TLink>
    where TLink : class
{
    public HandoverLinkResolutionResult(
        TLink? linkFile,
        string? migratedFromLegacySidecarPath,
        int liveMatchedCount,
        int missingElementCount,
        IReadOnlyList<string> warnings)
    {
        LinkFile = linkFile;
        MigratedFromLegacySidecarPath = migratedFromLegacySidecarPath;
        LiveMatchedCount = liveMatchedCount;
        MissingElementCount = missingElementCount;
        Warnings = warnings ?? Array.Empty<string>();
    }

    public TLink? LinkFile { get; }

    public string? MigratedFromLegacySidecarPath { get; }

    public bool WasMigratedFromLegacySidecar => !string.IsNullOrWhiteSpace(MigratedFromLegacySidecarPath);

    public int LiveMatchedCount { get; }

    public int MissingElementCount { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>
/// Read-only validator and safe migrator for legacy v1 <c>*.shell-import.json</c> and
/// <c>*.vertical-import.json</c> sidecar files into model-owned <c>ModuleStateIds.BootstrapSync</c>
/// storage (P0-1 / Finding 12). Never writes, modifies, or deletes any file inside the bootstrap bundle <c>B</c>.
/// </summary>
public static class KanizuBootstrapLegacySidecarMigrator
{
    public const string ShellDirectShapeApplicationId = "Kanizu.ShellImport";
    public const string VerticalDirectShapeApplicationId = "Kanizu.VerticalImport";

    private static readonly HashSet<string> ValidShellKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "wall",
        "opening",
        "ticket_gate",
    };

    private static readonly HashSet<string> ValidVerticalKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "stairs",
        "escalator",
        "movingwalkway",
        "elevator",
        "void",
    };

    private static readonly HashSet<string> ValidOpeningFamilyCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "OST_Doors",
        "OST_Windows",
        "OST_DoorOpening",
        "OST_ArcWallRectOpening",
        "OST_SWallRectOpening",
        "OST_GenericModel",
    };

    private static readonly HashSet<string> ValidTicketGateFamilyCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "OST_SpecialityEquipment",
        "OST_GenericModel",
        "OST_Furniture",
        "OST_Doors",
    };

    private static readonly HashSet<string> ValidTicketGateDirectShapeCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "OST_SpecialityEquipment",
        "OST_GenericModel",
    };

    private static readonly HashSet<string> ValidVerticalEquipmentFamilyCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "OST_SpecialityEquipment",
        "OST_GenericModel",
        "OST_ConveyingEquipment",
        "OST_MechanicalEquipment",
        "OST_Stairs",
        "OST_Ramps",
    };

    private static readonly HashSet<string> ValidVerticalEquipmentDirectShapeCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "OST_SpecialityEquipment",
        "OST_GenericModel",
        "OST_ConveyingEquipment",
        "OST_MechanicalEquipment",
    };

    /// <summary>
    /// Verifies that a live Revit element described by <paramref name="element"/> matches the expected
    /// Revit class, category, <c>DirectShape.ApplicationId</c>, and stamped Kanizu ownership metadata
    /// for <paramref name="entry"/> so corrupt linkage can never migrate or delete an unrelated Revit element (F12).
    /// </summary>
    public static bool ValidateLiveElementForShellLink(
        ShellImportLinkElement entry,
        LiveRevitElementDescriptor element,
        out string? mismatchReason)
    {
        if (entry is null)
        {
            mismatchReason = "Shell link entry is null.";
            return false;
        }

        if (element is null)
        {
            mismatchReason = "Live Revit element descriptor is null.";
            return false;
        }

        string kind = (entry.Kind ?? string.Empty).Trim().ToLowerInvariant();
        string cls = (element.ElementClass ?? string.Empty).Trim();
        string buildMode = (entry.BuildMode ?? string.Empty).Trim();

        switch (kind)
        {
            case "wall":
                if (!string.Equals(cls, "Wall", StringComparison.OrdinalIgnoreCase))
                {
                    mismatchReason = $"expected Wall for kind 'wall', found '{cls}'";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(element.CategoryName)
                    && !string.Equals(element.CategoryName, "OST_Walls", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(element.CategoryName, "Walls", StringComparison.OrdinalIgnoreCase))
                {
                    mismatchReason = $"expected category OST_Walls for kind 'wall', found '{element.CategoryName}'";
                    return false;
                }

                break;

            case "opening":
                bool isOpeningClass = string.Equals(cls, "FamilyInstance", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cls, "Opening", StringComparison.OrdinalIgnoreCase);
                if (!isOpeningClass)
                {
                    mismatchReason = $"expected FamilyInstance or Opening for kind 'opening', found '{cls}'";
                    return false;
                }

                if (string.Equals(cls, "FamilyInstance", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(element.CategoryName)
                    && !ValidOpeningFamilyCategories.Contains(element.CategoryName!))
                {
                    mismatchReason = $"unexpected category '{element.CategoryName}' for shell opening FamilyInstance";
                    return false;
                }

                break;

            case "ticket_gate":
                bool isGateClass = string.Equals(cls, "FamilyInstance", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase);
                if (!isGateClass)
                {
                    mismatchReason = $"expected FamilyInstance or DirectShape for kind 'ticket_gate', found '{cls}'";
                    return false;
                }

                if (string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(element.DirectShapeApplicationId, ShellDirectShapeApplicationId, StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"DirectShape ApplicationId '{element.DirectShapeApplicationId ?? "(none)"}' does not match '{ShellDirectShapeApplicationId}'";
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(element.DirectShapeApplicationDataId)
                        && !string.IsNullOrWhiteSpace(entry.CanonicalId)
                        && !string.Equals(element.DirectShapeApplicationDataId, entry.CanonicalId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"DirectShape ApplicationDataId '{element.DirectShapeApplicationDataId}' does not match canonicalId '{entry.CanonicalId}'";
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(element.CategoryName)
                        && !ValidTicketGateDirectShapeCategories.Contains(element.CategoryName!))
                    {
                        mismatchReason = $"unexpected DirectShape category '{element.CategoryName}' for kind 'ticket_gate'";
                        return false;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(element.CategoryName)
                    && !ValidTicketGateFamilyCategories.Contains(element.CategoryName!))
                {
                    mismatchReason = $"unexpected category '{element.CategoryName}' for ticket_gate FamilyInstance";
                    return false;
                }

                break;

            default:
                mismatchReason = $"unknown or blank shell link kind '{entry.Kind}'";
                return false;
        }

        if (buildMode.Length > 0)
        {
            if (buildMode.IndexOf("DirectShape", StringComparison.OrdinalIgnoreCase) >= 0
                && !string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects DirectShape, found '{cls}'";
                return false;
            }

            if ((string.Equals(buildMode, "FamilyInstance", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(buildMode, "HostedDoorFamily", StringComparison.OrdinalIgnoreCase))
                && !string.Equals(cls, "FamilyInstance", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects FamilyInstance, found '{cls}'";
                return false;
            }

            if (string.Equals(buildMode, "NativeBasicWall", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cls, "Wall", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects Wall, found '{cls}'";
                return false;
            }
        }

        string shellKey = (entry.CanonicalId ?? string.Empty).Trim();
        return ValidateKanizuOwnership(ShellDirectShapeApplicationId, shellKey, shellKey, entry.GisId, entry.GisRevitKey, element, out mismatchReason);
    }

    /// <summary>
    /// Verifies that a live Revit element described by <paramref name="element"/> matches the expected
    /// Revit class, category, <c>DirectShape.ApplicationId</c>, and stamped Kanizu ownership metadata
    /// for <paramref name="entry"/> so corrupt linkage can never migrate or delete an unrelated Revit element (F12).
    /// </summary>
    public static bool ValidateLiveElementForVerticalLink(
        VerticalImportLinkElement entry,
        LiveRevitElementDescriptor element,
        out string? mismatchReason)
    {
        if (entry is null)
        {
            mismatchReason = "Vertical link entry is null.";
            return false;
        }

        if (element is null)
        {
            mismatchReason = "Live Revit element descriptor is null.";
            return false;
        }

        string kind = (entry.Kind ?? string.Empty).Trim().ToLowerInvariant();
        string cls = (element.ElementClass ?? string.Empty).Trim();
        string buildMode = (entry.BuildMode ?? string.Empty).Trim();
        string baseCanonicalId = VerticalImportLinkFile.GetBaseCanonicalId(entry.CanonicalId);

        switch (kind)
        {
            case "stairs":
                bool isStairClass = string.Equals(cls, "Stairs", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase);
                if (!isStairClass)
                {
                    mismatchReason = $"expected Stairs or DirectShape for kind 'stairs', found '{cls}'";
                    return false;
                }

                if (string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(element.DirectShapeApplicationId, VerticalDirectShapeApplicationId, StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"DirectShape ApplicationId '{element.DirectShapeApplicationId ?? "(none)"}' does not match '{VerticalDirectShapeApplicationId}'";
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(element.DirectShapeApplicationDataId)
                        && !string.IsNullOrWhiteSpace(baseCanonicalId)
                        && !string.Equals(element.DirectShapeApplicationDataId, baseCanonicalId, StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"DirectShape ApplicationDataId '{element.DirectShapeApplicationDataId}' does not match canonicalId '{baseCanonicalId}'";
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(element.CategoryName)
                        && !string.Equals(element.CategoryName, "OST_Stairs", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(element.CategoryName, "OST_GenericModel", StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"unexpected DirectShape category '{element.CategoryName}' for kind 'stairs'";
                        return false;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(element.CategoryName)
                    && !string.Equals(element.CategoryName, "OST_Stairs", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(element.CategoryName, "Stairs", StringComparison.OrdinalIgnoreCase))
                {
                    mismatchReason = $"expected category OST_Stairs for kind 'stairs', found '{element.CategoryName}'";
                    return false;
                }

                break;

            case "escalator":
            case "movingwalkway":
            case "elevator":
                bool isEquipClass = string.Equals(cls, "FamilyInstance", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase);
                if (!isEquipClass)
                {
                    mismatchReason = $"expected FamilyInstance or DirectShape for kind '{kind}', found '{cls}'";
                    return false;
                }

                if (string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(element.DirectShapeApplicationId, VerticalDirectShapeApplicationId, StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"DirectShape ApplicationId '{element.DirectShapeApplicationId ?? "(none)"}' does not match '{VerticalDirectShapeApplicationId}'";
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(element.DirectShapeApplicationDataId)
                        && !string.IsNullOrWhiteSpace(baseCanonicalId)
                        && !string.Equals(element.DirectShapeApplicationDataId, baseCanonicalId, StringComparison.OrdinalIgnoreCase))
                    {
                        mismatchReason = $"DirectShape ApplicationDataId '{element.DirectShapeApplicationDataId}' does not match canonicalId '{baseCanonicalId}'";
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(element.CategoryName)
                        && !ValidVerticalEquipmentDirectShapeCategories.Contains(element.CategoryName!))
                    {
                        mismatchReason = $"unexpected DirectShape category '{element.CategoryName}' for kind '{kind}'";
                        return false;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(element.CategoryName)
                    && !ValidVerticalEquipmentFamilyCategories.Contains(element.CategoryName!))
                {
                    mismatchReason = $"unexpected category '{element.CategoryName}' for kind '{kind}' FamilyInstance";
                    return false;
                }

                break;

            case "void":
                if (!string.Equals(cls, "Opening", StringComparison.OrdinalIgnoreCase))
                {
                    mismatchReason = $"expected Opening for kind 'void', found '{cls}'";
                    return false;
                }

                break;

            default:
                mismatchReason = $"unknown or blank vertical link kind '{entry.Kind}'";
                return false;
        }

        if (buildMode.Length > 0)
        {
            if (buildMode.IndexOf("DirectShape", StringComparison.OrdinalIgnoreCase) >= 0
                && !string.Equals(cls, "DirectShape", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects DirectShape, found '{cls}'";
                return false;
            }

            if (string.Equals(buildMode, "FamilyInstance", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cls, "FamilyInstance", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects FamilyInstance, found '{cls}'";
                return false;
            }

            if ((string.Equals(buildMode, "NativeStraightRuns", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(buildMode, "FallbackSketchedRun", StringComparison.OrdinalIgnoreCase))
                && !string.Equals(cls, "Stairs", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects Stairs, found '{cls}'";
                return false;
            }

            if (string.Equals(buildMode, "Opening", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cls, "Opening", StringComparison.OrdinalIgnoreCase))
            {
                mismatchReason = $"link buildMode '{buildMode}' expects Opening, found '{cls}'";
                return false;
            }
        }

        return ValidateKanizuOwnership(
            VerticalDirectShapeApplicationId,
            (entry.CanonicalId ?? string.Empty).Trim(),
            baseCanonicalId,
            entry.GisId,
            entry.GisRevitKey,
            element,
            out mismatchReason);
    }

    /// <summary>
    /// F12: Requires affirmative Kanizu ownership evidence and rejects every contradiction. Evidence is one of:
    /// the Kanizu element-ownership stamp naming <paramref name="ownerApplicationId"/> and exactly
    /// <paramref name="linkKey"/>; a stamped GIS <c>id</c> or <c>gis_key</c> equal to the link's value; or a
    /// Kanizu <c>DirectShape</c> whose <c>ApplicationDataId</c> equals <paramref name="directShapeDataIdKey"/>.
    /// A live identifier that the link omits or contradicts is always rejected, and an element with no
    /// evidence at all (an unstamped wall, an unrelated floor opening) is never adopted or deleted.
    /// </summary>
    private static bool ValidateKanizuOwnership(
        string ownerApplicationId,
        string linkKey,
        string directShapeDataIdKey,
        string? expectedGisId,
        string? expectedGisRevitKey,
        LiveRevitElementDescriptor element,
        out string? mismatchReason)
    {
        string linkGisId = (expectedGisId ?? string.Empty).Trim();
        string linkGisRevitKey = (expectedGisRevitKey ?? string.Empty).Trim();
        bool hasEvidence = false;

        if (element.KanizuOwnerApplicationId is not null || element.KanizuOwnerLinkKey is not null)
        {
            if (!string.Equals(element.KanizuOwnerApplicationId, ownerApplicationId, StringComparison.Ordinal))
            {
                mismatchReason = $"live element is stamped as owned by '{element.KanizuOwnerApplicationId ?? "(none)"}', not '{ownerApplicationId}'";
                return false;
            }

            if (!string.Equals(element.KanizuOwnerLinkKey, linkKey, StringComparison.Ordinal))
            {
                mismatchReason = $"live element is stamped for link key '{element.KanizuOwnerLinkKey ?? "(none)"}', not '{linkKey}'";
                return false;
            }

            hasEvidence = true;
        }

        if (element.GisId is not null)
        {
            if (linkGisId.Length == 0)
            {
                mismatchReason = $"live element carries Kanizu id '{element.GisId}' but the link omits gisId";
                return false;
            }

            if (!string.Equals(element.GisId, linkGisId, StringComparison.Ordinal))
            {
                mismatchReason = $"live element Kanizu id '{element.GisId}' does not match link gisId '{linkGisId}'";
                return false;
            }

            hasEvidence = true;
        }

        if (element.GisRevitKey is not null)
        {
            if (linkGisRevitKey.Length == 0)
            {
                mismatchReason = $"live element carries Kanizu gis_key '{element.GisRevitKey}' but the link omits gisRevitKey";
                return false;
            }

            if (!string.Equals(element.GisRevitKey, linkGisRevitKey, StringComparison.Ordinal))
            {
                mismatchReason = $"live element Kanizu gis_key '{element.GisRevitKey}' does not match link gisRevitKey '{linkGisRevitKey}'";
                return false;
            }

            hasEvidence = true;
        }

        if (string.Equals(element.ElementClass, "DirectShape", StringComparison.OrdinalIgnoreCase)
            && element.DirectShapeApplicationDataId is not null)
        {
            if (!string.Equals(element.DirectShapeApplicationDataId, directShapeDataIdKey, StringComparison.Ordinal))
            {
                mismatchReason = $"DirectShape ApplicationDataId '{element.DirectShapeApplicationDataId}' does not match '{directShapeDataIdKey}'";
                return false;
            }

            if (string.Equals(element.DirectShapeApplicationId, ownerApplicationId, StringComparison.Ordinal))
            {
                hasEvidence = true;
            }
        }

        if (!hasEvidence)
        {
            mismatchReason =
                $"live {element.ElementClass} '{element.UniqueId}' carries no Kanizu ownership evidence " +
                "(no Kanizu ownership stamp, GIS id, GIS key, or Kanizu DirectShape ApplicationDataId); refusing to treat it as Kanizu-owned";
            return false;
        }

        mismatchReason = null;
        return true;
    }

    /// <summary>
    /// Resolves shell-import linkage strictly from model-owned <paramref name="modelOwnedLinkJson"/> when present,
    /// or validates and migrates a legacy <c>*.shell-import.json</c> sidecar read-only against live Revit
    /// element descriptors (verifying UID existence, Revit element class/category, <c>DirectShape.ApplicationId</c>,
    /// and stamped Kanizu ownership metadata so corrupt mappings can never delete an unrelated Revit element — F12).
    /// </summary>
    public static HandoverLinkResolutionResult<ShellImportLinkFile> ResolveShellLink(
        string? modelOwnedLinkJson,
        string? handoverFilePath,
        KanizuBootstrapManifest manifest,
        bool isExistingProjectSync,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElement)
    {
        if (resolveLiveElement is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveElement));
        }

        return ResolveShellLinkCore(
            modelOwnedLinkJson,
            handoverFilePath,
            manifest,
            isExistingProjectSync,
            resolveLiveElement);
    }

    private static HandoverLinkResolutionResult<ShellImportLinkFile> ResolveShellLinkCore(
        string? modelOwnedLinkJson,
        string? handoverFilePath,
        KanizuBootstrapManifest manifest,
        bool isExistingProjectSync,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElement)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        if (!string.IsNullOrWhiteSpace(modelOwnedLinkJson))
        {
            ShellImportLinkFile parsed = ParseStrictLinkJson<ShellImportLinkFile>(
                modelOwnedLinkJson!,
                sourceLabel: "ModuleStateIds.BootstrapSync.LegacyShellLinkJson",
                expectedFormat: ShellImportLinkFile.Format,
                maxVersion: ShellImportLinkFile.CurrentVersion,
                errorCode: "BS-LINK-CORRUPT");
            return new HandoverLinkResolutionResult<ShellImportLinkFile>(
                parsed,
                migratedFromLegacySidecarPath: null,
                liveMatchedCount: parsed.Elements.Count,
                missingElementCount: 0,
                warnings: Array.Empty<string>());
        }

        if (!isExistingProjectSync || string.IsNullOrWhiteSpace(handoverFilePath))
        {
            return new HandoverLinkResolutionResult<ShellImportLinkFile>(
                null,
                null,
                0,
                0,
                Array.Empty<string>());
        }

        string? legacyPath = FindLegacySidecarPath(
            handoverFilePath!,
            ShellImportLinkFile.PathFor(handoverFilePath!),
            ShellImportLinkFile.Suffix,
            "station-shell");
        if (string.IsNullOrWhiteSpace(legacyPath))
        {
            return new HandoverLinkResolutionResult<ShellImportLinkFile>(
                null,
                null,
                0,
                0,
                Array.Empty<string>());
        }

        string rawJson = ReadSidecarReadOnly(legacyPath!, "station-shell");
        ShellImportLinkFile sidecar = ParseStrictLinkJson<ShellImportLinkFile>(
            rawJson,
            sourceLabel: legacyPath!,
            expectedFormat: ShellImportLinkFile.Format,
            maxVersion: ShellImportLinkFile.CurrentVersion,
            errorCode: "BS-LINK-LEGACY-CORRUPT");

        ValidateSidecarStationName(sidecar.Source?.StationName, manifest, legacyPath!, "station-shell");

        List<ShellImportLinkElement> liveElements = ValidateAndFilterEntries(
            sidecar.Elements,
            legacyPath!,
            "station-shell",
            e => e.CanonicalId,
            e => e.Kind,
            ValidShellKinds,
            e => e.ElementUniqueId,
            resolveLiveElement,
            ValidateLiveElementForShellLink,
            out int liveCount,
            out int missingCount);

        ShellImportLinkFile migrated = new()
        {
            FileFormat = sidecar.FileFormat,
            Version = sidecar.Version,
            CreatedUtc = sidecar.CreatedUtc,
            Source = sidecar.Source ?? new ShellImportLinkSource(),
            Model = sidecar.Model ?? new ShellImportLinkModel(),
            Elements = liveElements,
            Skipped = sidecar.Skipped ?? new List<ShellImportLinkSkipped>(),
        };

        List<string> warnings = new()
        {
            $"Migrated {liveElements.Count} station-shell linkage mapping(s) ({liveCount} verified live) from read-only legacy sidecar '{legacyPath}' into model-owned ModuleStateStorage (legacy sidecar left untouched).",
        };
        if (missingCount > 0)
        {
            warnings.Add(
                $"Legacy station-shell sidecar '{legacyPath}' contained {missingCount} element(s) whose Revit UniqueId no longer exists in the open document; their linkage is kept so the planner recreates or replaces them exactly as it would from the sidecar.");
        }

        return new HandoverLinkResolutionResult<ShellImportLinkFile>(
            migrated,
            legacyPath,
            liveCount,
            missingCount,
            Array.AsReadOnly(warnings.ToArray()));
    }

    /// <summary>
    /// Resolves vertical-import linkage strictly from model-owned <paramref name="modelOwnedLinkJson"/> when present,
    /// or validates and migrates a legacy <c>*.vertical-import.json</c> sidecar read-only against live Revit
    /// element descriptors (verifying UID existence, Revit element class/category, <c>DirectShape.ApplicationId</c>,
    /// and stamped Kanizu ownership metadata — F12).
    /// </summary>
    public static HandoverLinkResolutionResult<VerticalImportLinkFile> ResolveVerticalLink(
        string? modelOwnedLinkJson,
        string? handoverFilePath,
        KanizuBootstrapManifest manifest,
        bool isExistingProjectSync,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElement)
    {
        if (resolveLiveElement is null)
        {
            throw new ArgumentNullException(nameof(resolveLiveElement));
        }

        return ResolveVerticalLinkCore(
            modelOwnedLinkJson,
            handoverFilePath,
            manifest,
            isExistingProjectSync,
            resolveLiveElement);
    }

    private static HandoverLinkResolutionResult<VerticalImportLinkFile> ResolveVerticalLinkCore(
        string? modelOwnedLinkJson,
        string? handoverFilePath,
        KanizuBootstrapManifest manifest,
        bool isExistingProjectSync,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElement)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        if (!string.IsNullOrWhiteSpace(modelOwnedLinkJson))
        {
            VerticalImportLinkFile parsed = ParseStrictLinkJson<VerticalImportLinkFile>(
                modelOwnedLinkJson!,
                sourceLabel: "ModuleStateIds.BootstrapSync.LegacyVerticalLinkJson",
                expectedFormat: VerticalImportLinkFile.Format,
                maxVersion: VerticalImportLinkFile.CurrentVersion,
                errorCode: "BS-LINK-CORRUPT");
            return new HandoverLinkResolutionResult<VerticalImportLinkFile>(
                parsed,
                migratedFromLegacySidecarPath: null,
                liveMatchedCount: parsed.Elements.Count,
                missingElementCount: 0,
                warnings: Array.Empty<string>());
        }

        if (!isExistingProjectSync || string.IsNullOrWhiteSpace(handoverFilePath))
        {
            return new HandoverLinkResolutionResult<VerticalImportLinkFile>(
                null,
                null,
                0,
                0,
                Array.Empty<string>());
        }

        string? legacyPath = FindLegacySidecarPath(
            handoverFilePath!,
            VerticalImportLinkFile.PathFor(handoverFilePath!),
            VerticalImportLinkFile.Suffix,
            "vertical-circulation");
        if (string.IsNullOrWhiteSpace(legacyPath))
        {
            return new HandoverLinkResolutionResult<VerticalImportLinkFile>(
                null,
                null,
                0,
                0,
                Array.Empty<string>());
        }

        string rawJson = ReadSidecarReadOnly(legacyPath!, "vertical-circulation");
        VerticalImportLinkFile sidecar = ParseStrictLinkJson<VerticalImportLinkFile>(
            rawJson,
            sourceLabel: legacyPath!,
            expectedFormat: VerticalImportLinkFile.Format,
            maxVersion: VerticalImportLinkFile.CurrentVersion,
            errorCode: "BS-LINK-LEGACY-CORRUPT");

        ValidateSidecarStationName(sidecar.Source?.StationName, manifest, legacyPath!, "vertical-circulation");

        List<VerticalImportLinkElement> liveElements = ValidateAndFilterEntries(
            sidecar.Elements,
            legacyPath!,
            "vertical-circulation",
            e => e.CanonicalId,
            e => e.Kind,
            ValidVerticalKinds,
            e => e.ElementUniqueId,
            resolveLiveElement,
            ValidateLiveElementForVerticalLink,
            out int liveCount,
            out int missingCount);

        VerticalImportLinkFile migrated = new()
        {
            FileFormat = sidecar.FileFormat,
            Version = sidecar.Version,
            CreatedUtc = sidecar.CreatedUtc,
            Source = sidecar.Source ?? new VerticalImportLinkSource(),
            Model = sidecar.Model ?? new VerticalImportLinkModel(),
            Elements = liveElements,
            Skipped = sidecar.Skipped ?? new List<VerticalImportLinkSkipped>(),
        };

        List<string> warnings = new()
        {
            $"Migrated {liveElements.Count} vertical-circulation linkage mapping(s) ({liveCount} verified live) from read-only legacy sidecar '{legacyPath}' into model-owned ModuleStateStorage (legacy sidecar left untouched).",
        };
        if (missingCount > 0)
        {
            warnings.Add(
                $"Legacy vertical-circulation sidecar '{legacyPath}' contained {missingCount} element(s) whose Revit UniqueId no longer exists in the open document; their linkage is kept so the planner recreates or replaces them exactly as it would from the sidecar.");
        }

        return new HandoverLinkResolutionResult<VerticalImportLinkFile>(
            migrated,
            legacyPath,
            liveCount,
            missingCount,
            Array.AsReadOnly(warnings.ToArray()));
    }

    private static string? FindLegacySidecarPath(
        string handoverFilePath,
        string canonicalSidecarPath,
        string suffix,
        string handoverKind)
    {
        if (BootstrapInputSnapshot.FileExists(canonicalSidecarPath))
        {
            return canonicalSidecarPath;
        }

        string? handoverDir = Path.GetDirectoryName(handoverFilePath);
        if (string.IsNullOrWhiteSpace(handoverDir) || !Directory.Exists(handoverDir))
        {
            return null;
        }

        string[] matchingSidecars = BootstrapInputSnapshot
            .GetFiles(handoverDir!, "*" + suffix)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (matchingSidecars.Length == 0)
        {
            return null;
        }

        if (matchingSidecars.Length > 1)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-AMBIGUOUS",
                $"Found {matchingSidecars.Length} ambiguous legacy {handoverKind} sidecar files in '{handoverDir}' " +
                $"({string.Join(", ", matchingSidecars.Select(Path.GetFileName))}) and no exact match for '{Path.GetFileName(canonicalSidecarPath)}'. " +
                "Resolve the ambiguous legacy sidecars before syncing so existing Revit elements are not duplicated.");
        }

        return matchingSidecars[0];
    }

    private static string ReadSharedFromDisk(string path)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(fs, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string ReadSidecarReadOnly(string path, string handoverKind)
    {
        try
        {
            string json = BootstrapInputSnapshot.IsActiveFor(path)
                ? BootstrapInputSnapshot.ReadAllText(path)
                : ReadSharedFromDisk(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-CORRUPT",
                    $"Legacy {handoverKind} sidecar '{path}' is empty.");
            }

            return json;
        }
        catch (KanizuBootstrapPreflightException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-CORRUPT",
                $"Could not read legacy {handoverKind} sidecar '{path}': {ex.Message}",
                ex);
        }
    }

    private static TLink ParseStrictLinkJson<TLink>(
        string json,
        string sourceLabel,
        string expectedFormat,
        int maxVersion,
        string errorCode)
        where TLink : class
    {
        JObject root;
        try
        {
            root = KanizuStrictJson.ParseObject(json);
        }
        catch (JsonException ex)
        {
            throw new KanizuBootstrapPreflightException(
                errorCode,
                $"Handover linkage '{sourceLabel}' contains corrupt JSON or duplicate properties: {ex.Message}",
                ex);
        }

        string? actualFormat = root["format"]?.Type == JTokenType.String ? root["format"]!.Value<string>() : null;
        if (!string.Equals(actualFormat, expectedFormat, StringComparison.Ordinal))
        {
            throw new KanizuBootstrapPreflightException(
                errorCode,
                $"Handover linkage '{sourceLabel}' has invalid format '{actualFormat ?? "(missing)"}' (expected '{expectedFormat}').");
        }

        JToken? versionToken = root["version"];
        if (versionToken is null || versionToken.Type != JTokenType.Integer)
        {
            throw new KanizuBootstrapPreflightException(
                errorCode,
                $"Handover linkage '{sourceLabel}' is missing integer 'version'.");
        }

        int version = versionToken.Value<int>();
        if (version < 1 || version > maxVersion)
        {
            throw new KanizuBootstrapPreflightException(
                errorCode,
                $"Handover linkage '{sourceLabel}' has unsupported version {version} (supported: 1..{maxVersion}).");
        }

        if (root["elements"] is not JArray)
        {
            throw new KanizuBootstrapPreflightException(
                errorCode,
                $"Handover linkage '{sourceLabel}' is missing required 'elements' array.");
        }

        try
        {
            TLink? parsed = root.ToObject<TLink>();
            if (parsed is null)
            {
                throw new KanizuBootstrapPreflightException(
                    errorCode,
                    $"Could not deserialize handover linkage '{sourceLabel}'.");
            }

            return parsed;
        }
        catch (JsonException ex)
        {
            throw new KanizuBootstrapPreflightException(
                errorCode,
                $"Handover linkage '{sourceLabel}' could not be deserialized: {ex.Message}",
                ex);
        }
    }

    private static void ValidateSidecarStationName(
        string? sidecarStationName,
        KanizuBootstrapManifest manifest,
        string sidecarPath,
        string handoverKind)
    {
        string trimmed = (sidecarStationName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        bool matches =
            string.Equals(trimmed, manifest.StationName.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, manifest.StationId.Trim(), StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(manifest.StationNameJa)
                && string.Equals(trimmed, manifest.StationNameJa!.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!matches)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-MISMATCH",
                $"Legacy {handoverKind} sidecar '{sidecarPath}' belongs to station '{trimmed}', which does not match manifest station '{manifest.StationName}' ({manifest.StationId}).");
        }
    }

    private delegate bool LiveElementValidator<TElement>(
        TElement entry,
        LiveRevitElementDescriptor element,
        out string? mismatchReason);

    private static List<TElement> ValidateAndFilterEntries<TElement>(
        List<TElement>? elements,
        string sidecarPath,
        string handoverKind,
        Func<TElement, string?> getCanonicalId,
        Func<TElement, string?> getKind,
        HashSet<string> validKinds,
        Func<TElement, string?> getUniqueId,
        Func<string, LiveRevitElementDescriptor?> resolveLiveElement,
        LiveElementValidator<TElement> validateLiveElement,
        out int liveCount,
        out int missingCount)
        where TElement : class
    {
        missingCount = 0;
        liveCount = 0;
        if (elements is null)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-CORRUPT",
                $"Legacy {handoverKind} sidecar '{sidecarPath}' has a null elements list.");
        }

        // F12: Reject empty-mappings legacy sidecars cleanly so an empty `elements` array cannot
        // bypass unmatched-sidecar rejection and silently duplicate existing elements.
        if (elements.Count == 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-UNMATCHED",
                $"Legacy {handoverKind} sidecar '{sidecarPath}' contains zero element mappings ('elements' is empty). " +
                "Refusing to adopt an empty legacy sidecar that could bypass unmatched-sidecar checks or silently duplicate elements.");
        }

        HashSet<string> seenCanonicalIds = new(StringComparer.Ordinal);
        Dictionary<string, string> canonicalByUniqueId = new(StringComparer.Ordinal);

        // F11: Every validated entry is retained, including entries whose element no longer exists. A missing
        // secondary ::host: opening is evidence the planner needs to schedule Update for its live primary;
        // dropping it would turn the same linkage into a stale SkipExisting after migration.
        List<TElement> retained = new();

        for (int i = 0; i < elements.Count; i++)
        {
            TElement? entry = elements[i];
            if (entry is null)
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-CORRUPT",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' contains a null entry at elements[{i}].");
            }

            string canonicalId = (getCanonicalId(entry) ?? string.Empty).Trim();
            string kind = (getKind(entry) ?? string.Empty).Trim();
            string uniqueId = (getUniqueId(entry) ?? string.Empty).Trim();
            if (canonicalId.Length == 0 || uniqueId.Length == 0)
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-CORRUPT",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' entry elements[{i}] is missing canonicalId or elementUniqueId.");
            }

            if (kind.Length == 0 || !validKinds.Contains(kind))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-CORRUPT",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' entry elements[{i}] ('{canonicalId}') has invalid or missing kind '{kind}'.");
            }

            if (!seenCanonicalIds.Add(canonicalId))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-AMBIGUOUS",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' contains duplicate canonicalId '{canonicalId}'.");
            }

            if (canonicalByUniqueId.TryGetValue(uniqueId, out string? otherCanonical))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-AMBIGUOUS",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' maps the same Revit UniqueId '{uniqueId}' to multiple canonical IDs ('{otherCanonical}' and '{canonicalId}').");
            }

            canonicalByUniqueId[uniqueId] = canonicalId;

            LiveRevitElementDescriptor? liveDescriptor = resolveLiveElement(uniqueId);
            if (liveDescriptor is null)
            {
                missingCount++;
                retained.Add(entry);
                continue;
            }

            if (!validateLiveElement(entry, liveDescriptor, out string? mismatchReason))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-MISMATCH",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' maps '{canonicalId}' (kind='{kind}') to live Revit element '{uniqueId}' that does not match ({mismatchReason}). " +
                    "Refusing to adopt corrupt linkage that could modify or delete an unrelated Revit element.");
            }

            liveCount++;
            retained.Add(entry);
        }

        if (liveCount == 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-UNMATCHED",
                $"Legacy {handoverKind} sidecar '{sidecarPath}' references {elements.Count} Revit element(s), none of which exist in the open document. " +
                "Refusing to adopt an unrelated/stale legacy sidecar or silently duplicate elements.");
        }

        return retained;
    }
}
