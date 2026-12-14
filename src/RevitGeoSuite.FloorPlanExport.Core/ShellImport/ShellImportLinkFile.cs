using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace RevitGeoSuite.FloorPlanExport.Core.ShellImport;

/// <summary>
/// <c>&lt;station_shell&gt;.shell-import.json</c>: atomic sidecar tracking which Revit walls,
/// wall-hosted openings/doors, and ticket-gate banks were created from which Kanizu
/// <c>kanizu.station-shell</c> v1 entries, enabling idempotent <c>Create</c>/<c>Update</c>/<c>SkipExisting</c>
/// re-imports via deterministic SHA-256 content hashes.
/// </summary>
public sealed class ShellImportLinkFile
{
    public const string Format = "revitgeosuite.station-shell-import";
    public const int CurrentVersion = 1;
    public const string Suffix = ".shell-import.json";

    [JsonProperty("format")]
    public string FileFormat { get; set; } = Format;

    [JsonProperty("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonProperty("createdUtc")]
    public string CreatedUtc { get; set; } = string.Empty;

    [JsonProperty("source")]
    public ShellImportLinkSource Source { get; set; } = new();

    [JsonProperty("model")]
    public ShellImportLinkModel Model { get; set; } = new();

    [JsonProperty("elements")]
    public List<ShellImportLinkElement> Elements { get; set; } = new();

    [JsonProperty("skipped")]
    public List<ShellImportLinkSkipped> Skipped { get; set; } = new();

    /// <summary>Canonical sidecar path beside the source <c>station_shell.json</c> file.</summary>
    public static string PathFor(string stationShellJsonPath)
    {
        if (string.IsNullOrWhiteSpace(stationShellJsonPath))
        {
            throw new ArgumentException("Source file path is required.", nameof(stationShellJsonPath));
        }

        string folder = Path.GetDirectoryName(stationShellJsonPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(stationShellJsonPath);
        return Path.Combine(folder, SafeName(stem) + Suffix);
    }

    public static ShellImportLinkFile Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Link file path is required.", nameof(path));
        }

        ShellImportLinkFile? file = JsonConvert.DeserializeObject<ShellImportLinkFile>(File.ReadAllText(path, Encoding.UTF8));
        if (file is null || !string.Equals(file.FileFormat, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{path} is not a station shell import link file.");
        }

        if (file.Version < 1 || file.Version > CurrentVersion)
        {
            throw new InvalidDataException($"{path} has version {file.Version}; this build reads versions 1..{CurrentVersion}.");
        }

        return file;
    }

    /// <summary>Builds a lookup by <see cref="ShellImportLinkElement.CanonicalId"/> for idempotent planning.</summary>
    public Dictionary<string, ShellImportLinkElement> IndexByCanonicalId()
    {
        Dictionary<string, ShellImportLinkElement> map = new(StringComparer.Ordinal);
        foreach (ShellImportLinkElement item in Elements)
        {
            if (!string.IsNullOrWhiteSpace(item.CanonicalId) && !map.ContainsKey(item.CanonicalId))
            {
                map[item.CanonicalId] = item;
            }
        }

        return map;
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

public sealed class ShellImportLinkSource
{
    [JsonProperty("path")]
    public string Path { get; set; } = string.Empty;

    [JsonProperty("schema")]
    public string Schema { get; set; } = StationShellDocument.ExpectedSchema;

    [JsonProperty("schemaVersion")]
    public int SchemaVersion { get; set; } = StationShellDocument.SupportedSchemaVersion;

    [JsonProperty("stationName")]
    public string StationName { get; set; } = string.Empty;

    [JsonProperty("projectEpsg")]
    public int ProjectEpsg { get; set; }
}

public sealed class ShellImportLinkModel
{
    [JsonProperty("modelId", NullValueHandling = NullValueHandling.Ignore)]
    public string? ModelId { get; set; }

    [JsonProperty("title")]
    public string Title { get; set; } = string.Empty;

    [JsonProperty("path")]
    public string Path { get; set; } = string.Empty;
}

public sealed class ShellImportLinkElement
{
    [JsonProperty("canonicalId")]
    public string CanonicalId { get; set; } = string.Empty;

    /// <summary>wall, opening, or ticket_gate.</summary>
    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("gisId")]
    public string GisId { get; set; } = string.Empty;

    [JsonProperty("gisRevitKey")]
    public string GisRevitKey { get; set; } = string.Empty;

    [JsonProperty("sourceIds")]
    public List<string> SourceIds { get; set; } = new();

    [JsonProperty("elementUniqueId")]
    public string ElementUniqueId { get; set; } = string.Empty;

    [JsonProperty("elementId")]
    public long ElementId { get; set; }

    [JsonProperty("buildMode")]
    public string BuildMode { get; set; } = string.Empty;

    [JsonProperty("familyOrTypeName")]
    public string FamilyOrTypeName { get; set; } = string.Empty;

    [JsonProperty("levelId")]
    public string LevelId { get; set; } = string.Empty;

    [JsonProperty("hostWallCanonicalId")]
    public string? HostWallCanonicalId { get; set; }

    [JsonProperty("contentHash")]
    public string ContentHash { get; set; } = string.Empty;
}

public sealed class ShellImportLinkSkipped
{
    [JsonProperty("canonicalId")]
    public string CanonicalId { get; set; } = string.Empty;

    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("reason")]
    public string Reason { get; set; } = string.Empty;
}
