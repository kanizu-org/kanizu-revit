using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

/// <summary>
/// <c>&lt;vertical_circulation&gt;.vertical-import.json</c>: tracks which Revit vertical circulation
/// elements (stairs, escalators, moving walkways, elevators, and stairwell void cutouts) were created
/// from which Kanizu <c>kanizu.vertical-circulation</c> v1 entries, enabling idempotent re-imports
/// and deterministic round-trip metadata.
/// </summary>
public sealed class VerticalImportLinkFile
{
    public const string Format = "revitgeosuite.vertical-circulation-import";
    public const int CurrentVersion = 1;
    public const string Suffix = ".vertical-import.json";
    public const string VoidAdditionalHostSeparator = "::host:";

    [JsonProperty("format")]
    public string FileFormat { get; set; } = Format;

    [JsonProperty("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonProperty("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonProperty("source")]
    public VerticalImportLinkSource Source { get; set; } = new();

    [JsonProperty("model")]
    public VerticalImportLinkModel Model { get; set; } = new();

    [JsonProperty("elements")]
    public List<VerticalImportLinkElement> Elements { get; set; } = new();

    [JsonProperty("skipped")]
    public List<VerticalImportLinkSkipped> Skipped { get; set; } = new();

    /// <summary>Canonical sidecar path beside the source <c>vertical_circulation.json</c> file.</summary>
    public static string PathFor(string verticalCirculationJsonPath)
    {
        if (string.IsNullOrWhiteSpace(verticalCirculationJsonPath))
        {
            throw new ArgumentException("Source file path is required.", nameof(verticalCirculationJsonPath));
        }

        string folder = Path.GetDirectoryName(verticalCirculationJsonPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(verticalCirculationJsonPath);
        return Path.Combine(folder, SafeName(stem) + Suffix);
    }

    public static VerticalImportLinkFile Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Link file path is required.", nameof(path));
        }

        VerticalImportLinkFile? file = JsonConvert.DeserializeObject<VerticalImportLinkFile>(File.ReadAllText(path, Encoding.UTF8));
        if (file is null || !string.Equals(file.FileFormat, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{path} is not a vertical circulation import link file.");
        }

        if (file.Version < 1 || file.Version > CurrentVersion)
        {
            throw new InvalidDataException($"{path} has version {file.Version}; this build reads versions 1..{CurrentVersion}.");
        }

        return file;
    }

    /// <summary>Builds a lookup by <see cref="VerticalImportLinkElement.CanonicalId"/> for idempotent planning.</summary>
    public Dictionary<string, VerticalImportLinkElement> IndexByCanonicalId()
    {
        Dictionary<string, VerticalImportLinkElement> map = new(StringComparer.Ordinal);
        foreach (VerticalImportLinkElement item in Elements)
        {
            if (!string.IsNullOrWhiteSpace(item.CanonicalId) && !map.ContainsKey(item.CanonicalId))
            {
                map[item.CanonicalId] = item;
            }
        }

        return map;
    }

    /// <summary>
    /// Strips any <see cref="VoidAdditionalHostSeparator"/> (<c>::host:&lt;floorId&gt;</c>) suffix
    /// from a linked void entry's <see cref="VerticalImportLinkElement.CanonicalId"/>.
    /// </summary>
    public static string GetBaseCanonicalId(string? canonicalId)
    {
        if (string.IsNullOrWhiteSpace(canonicalId))
        {
            return string.Empty;
        }

        string trimmed = canonicalId!.Trim();
        int sepIdx = trimmed.IndexOf(VoidAdditionalHostSeparator, StringComparison.Ordinal);
        return sepIdx > 0 ? trimmed.Substring(0, sepIdx) : trimmed;
    }

    /// <summary>
    /// Returns ALL linked elements associated with <paramref name="canonicalId"/>, including both the
    /// primary entry and every secondary multi-host <c>::host:</c> opening entry (F11).
    /// </summary>
    public IReadOnlyList<VerticalImportLinkElement> FindEntriesForCanonicalId(string canonicalId)
    {
        if (string.IsNullOrWhiteSpace(canonicalId) || Elements is null || Elements.Count == 0)
        {
            return Array.Empty<VerticalImportLinkElement>();
        }

        string prefix = canonicalId + VoidAdditionalHostSeparator;
        List<VerticalImportLinkElement> matches = new();
        foreach (VerticalImportLinkElement item in Elements)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.CanonicalId))
            {
                continue;
            }

            if (string.Equals(item.CanonicalId, canonicalId, StringComparison.Ordinal)
                || item.CanonicalId.StartsWith(prefix, StringComparison.Ordinal))
            {
                matches.Add(item);
            }
        }

        return Array.AsReadOnly(matches.ToArray());
    }

    /// <summary>Serializes this link sidecar to canonical indented JSON.</summary>
    public string SerializeJson() => JsonConvert.SerializeObject(this, Formatting.Indented);

    /// <summary>Atomic write through a temporary file + replace/move so readers never observe partial JSON.</summary>
    public void Save(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Link file path is required.", nameof(path));
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory!);
        }

        string json = SerializeJson();
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static string SafeName(string name)
    {
        StringBuilder builder = new(name.Length);
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in name)
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        return builder.ToString();
    }
}

public sealed class VerticalImportLinkSource
{
    [JsonProperty("path")]
    public string Path { get; set; } = string.Empty;

    [JsonProperty("schema")]
    public string Schema { get; set; } = VerticalCirculationDocument.ExpectedSchema;

    [JsonProperty("schemaVersion")]
    public int SchemaVersion { get; set; } = VerticalCirculationDocument.SupportedSchemaVersion;

    [JsonProperty("stationName")]
    public string StationName { get; set; } = string.Empty;

    [JsonProperty("projectEpsg")]
    public int ProjectEpsg { get; set; }
}

public sealed class VerticalImportLinkModel
{
    [JsonProperty("modelId", NullValueHandling = NullValueHandling.Ignore)]
    public string? ModelId { get; set; }

    [JsonProperty("title")]
    public string Title { get; set; } = string.Empty;

    [JsonProperty("path")]
    public string Path { get; set; } = string.Empty;
}

public sealed class VerticalImportLinkElement
{
    [JsonProperty("canonicalId")]
    public string CanonicalId { get; set; } = string.Empty;

    /// <summary>stairs, escalator, movingwalkway, elevator, or void.</summary>
    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("gisId")]
    public string GisId { get; set; } = string.Empty;

    [JsonProperty("gisRevitKey")]
    public string GisRevitKey { get; set; } = string.Empty;

    [JsonProperty("sourceUnitIds")]
    public List<string> SourceUnitIds { get; set; } = new();

    [JsonProperty("elementUniqueId")]
    public string ElementUniqueId { get; set; } = string.Empty;

    [JsonProperty("elementId")]
    public long ElementId { get; set; }

    [JsonProperty("buildMode")]
    public string BuildMode { get; set; } = string.Empty;

    [JsonProperty("familyOrTypeName")]
    public string FamilyOrTypeName { get; set; } = string.Empty;

    [JsonProperty("baseLevelId")]
    public string BaseLevelId { get; set; } = string.Empty;

    [JsonProperty("topLevelId")]
    public string? TopLevelId { get; set; }

    [JsonProperty("contentHash")]
    public string ContentHash { get; set; } = string.Empty;
}

public sealed class VerticalImportLinkSkipped
{
    [JsonProperty("canonicalId")]
    public string CanonicalId { get; set; } = string.Empty;

    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("reason")]
    public string Reason { get; set; } = string.Empty;
}
