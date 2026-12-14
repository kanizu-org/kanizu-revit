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
    private static readonly JsonLoadSettings StrictJsonLoadSettings = new()
    {
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
    };

    /// <summary>
    /// Resolves shell-import linkage strictly from model-owned <paramref name="modelOwnedLinkJson"/> when present,
    /// or (for existing projects without model-owned linkage yet) reads and validates a legacy
    /// <c>*.shell-import.json</c> sidecar read-only against live Revit <c>UniqueId</c>s in the open document.
    /// Rejects corrupt, ambiguous, station-mismatched, or completely unmatched sidecars cleanly instead of
    /// silently falling back to null and duplicating elements.
    /// </summary>
    public static HandoverLinkResolutionResult<ShellImportLinkFile> ResolveShellLink(
        string? modelOwnedLinkJson,
        string? handoverFilePath,
        KanizuBootstrapManifest manifest,
        bool isExistingProjectSync,
        Func<string, bool> elementExistsByUniqueId)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        if (elementExistsByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(elementExistsByUniqueId));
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
            e => e.ElementUniqueId,
            elementExistsByUniqueId,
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
            $"Migrated {liveElements.Count} validated station-shell linkage mapping(s) from read-only legacy sidecar '{legacyPath}' into model-owned ModuleStateStorage (legacy sidecar left untouched).",
        };
        if (missingCount > 0)
        {
            warnings.Add(
                $"Legacy station-shell sidecar '{legacyPath}' contained {missingCount} element(s) whose Revit UniqueId no longer exists in the open document; those element(s) will be recreated.");
        }

        return new HandoverLinkResolutionResult<ShellImportLinkFile>(
            migrated,
            legacyPath,
            liveElements.Count,
            missingCount,
            Array.AsReadOnly(warnings.ToArray()));
    }

    /// <summary>
    /// Resolves vertical-import linkage strictly from model-owned <paramref name="modelOwnedLinkJson"/> when present,
    /// or (for existing projects without model-owned linkage yet) reads and validates a legacy
    /// <c>*.vertical-import.json</c> sidecar read-only against live Revit <c>UniqueId</c>s in the open document.
    /// </summary>
    public static HandoverLinkResolutionResult<VerticalImportLinkFile> ResolveVerticalLink(
        string? modelOwnedLinkJson,
        string? handoverFilePath,
        KanizuBootstrapManifest manifest,
        bool isExistingProjectSync,
        Func<string, bool> elementExistsByUniqueId)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        if (elementExistsByUniqueId is null)
        {
            throw new ArgumentNullException(nameof(elementExistsByUniqueId));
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
            e => e.ElementUniqueId,
            elementExistsByUniqueId,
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
            $"Migrated {liveElements.Count} validated vertical-circulation linkage mapping(s) from read-only legacy sidecar '{legacyPath}' into model-owned ModuleStateStorage (legacy sidecar left untouched).",
        };
        if (missingCount > 0)
        {
            warnings.Add(
                $"Legacy vertical-circulation sidecar '{legacyPath}' contained {missingCount} element(s) whose Revit UniqueId no longer exists in the open document; those element(s) will be recreated.");
        }

        return new HandoverLinkResolutionResult<VerticalImportLinkFile>(
            migrated,
            legacyPath,
            liveElements.Count,
            missingCount,
            Array.AsReadOnly(warnings.ToArray()));
    }

    private static string? FindLegacySidecarPath(
        string handoverFilePath,
        string canonicalSidecarPath,
        string suffix,
        string handoverKind)
    {
        if (File.Exists(canonicalSidecarPath))
        {
            return canonicalSidecarPath;
        }

        string? handoverDir = Path.GetDirectoryName(handoverFilePath);
        if (string.IsNullOrWhiteSpace(handoverDir) || !Directory.Exists(handoverDir))
        {
            return null;
        }

        string[] matchingSidecars = Directory
            .GetFiles(handoverDir!, "*" + suffix, SearchOption.TopDirectoryOnly)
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

    private static string ReadSidecarReadOnly(string path, string handoverKind)
    {
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new(fs, Encoding.UTF8);
            string json = reader.ReadToEnd();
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
            root = JObject.Parse(json, StrictJsonLoadSettings);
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

    private static List<TElement> ValidateAndFilterEntries<TElement>(
        List<TElement>? elements,
        string sidecarPath,
        string handoverKind,
        Func<TElement, string?> getCanonicalId,
        Func<TElement, string?> getUniqueId,
        Func<string, bool> elementExistsByUniqueId,
        out int missingCount)
        where TElement : class
    {
        missingCount = 0;
        if (elements is null)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-CORRUPT",
                $"Legacy {handoverKind} sidecar '{sidecarPath}' has a null elements list.");
        }

        HashSet<string> seenCanonicalIds = new(StringComparer.Ordinal);
        Dictionary<string, string> canonicalByUniqueId = new(StringComparer.Ordinal);
        List<TElement> live = new();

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
            string uniqueId = (getUniqueId(entry) ?? string.Empty).Trim();
            if (canonicalId.Length == 0 || uniqueId.Length == 0)
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-LINK-LEGACY-CORRUPT",
                    $"Legacy {handoverKind} sidecar '{sidecarPath}' entry elements[{i}] is missing canonicalId or elementUniqueId.");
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

            if (elementExistsByUniqueId(uniqueId))
            {
                live.Add(entry);
            }
            else
            {
                missingCount++;
            }
        }

        if (elements.Count > 0 && live.Count == 0)
        {
            throw new KanizuBootstrapPreflightException(
                "BS-LINK-LEGACY-UNMATCHED",
                $"Legacy {handoverKind} sidecar '{sidecarPath}' references {elements.Count} Revit element(s), none of which exist in the open document. " +
                "Refusing to adopt an unrelated/stale legacy sidecar or silently duplicate elements.");
        }

        return live;
    }
}
