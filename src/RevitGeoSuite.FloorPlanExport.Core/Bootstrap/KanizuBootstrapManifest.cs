using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>
/// Schema constants and DTO models for <c>kanizu-bootstrap.json</c> (schema <c>kanizu.revit-bootstrap</c>, v1).
/// Shared contract between Kanizu (<c>PR-RVT-BootstrapBundle</c>) and RevitGeoSuite (<c>PR-RVT-FromScratchSync</c>).
/// </summary>
public static class KanizuBootstrapContract
{
    public const string ExpectedSchema = "kanizu.revit-bootstrap";
    public const int SupportedSchemaVersion = 1;
    public const string ManifestFileName = "kanizu-bootstrap.json";
    public const string DefaultSiteMapDxfFileName = "KNZ_Ref_SiteMap.dxf";
    public const string FloorGdbDxfFileNamePrefix = "KNZ_Ref_GDB_";
    public const string ContextBuildingsElementName = "KNZ_Ref_ContextBuildings_3D";
    public const string ContextBuildingsApplicationId = "Kanizu.BootstrapContext";
    public const string ContextBuildingsMaterialName = "KNZ_Context_Building_GlassGray";
    public const string SiteBuildingLayerName = "KNZ_SITE_BUILDING";
    public const string DefaultConfigEnvironmentVariable = "KANIZU_BOOTSTRAP_SYNC_CONFIG";
}

/// <summary>Master manifest deserialized from <c>revit-bootstrap/kanizu-bootstrap.json</c>.</summary>
public sealed class KanizuBootstrapManifest
{
    [JsonProperty("schema")]
    public string Schema { get; set; } = string.Empty;

    [JsonProperty("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonProperty("generatedAtUtc")]
    public string? GeneratedAtUtc { get; set; }

    [JsonProperty("stationId")]
    public string StationId { get; set; } = string.Empty;

    [JsonProperty("stationUuid")]
    public string? StationUuid { get; set; }

    [JsonProperty("stationName")]
    public string StationName { get; set; } = string.Empty;

    [JsonProperty("stationNameJa")]
    public string? StationNameJa { get; set; }

    [JsonProperty("modelId")]
    public string? ModelId { get; set; }

    [JsonProperty("anchorRevision")]
    public int? AnchorRevision { get; set; }

    [JsonProperty("crs")]
    public KanizuBootstrapCrs? Crs { get; set; }

    [JsonProperty("anchor")]
    public KanizuBootstrapAnchor? Anchor { get; set; }

    [JsonProperty("levels")]
    public List<KanizuBootstrapLevel> Levels { get; set; } = new();

    [JsonProperty("siteMap")]
    public KanizuBootstrapSiteMap? SiteMap { get; set; }

    [JsonProperty("handover")]
    public KanizuBootstrapHandover? Handover { get; set; }
}

/// <summary>Projected coordinate reference system and geodetic metadata for a Kanizu bootstrap bundle.</summary>
public sealed class KanizuBootstrapCrs
{
    [JsonProperty("projectEpsg")]
    public int ProjectEpsg { get; set; }

    [JsonProperty("verticalDatumEpsg")]
    public int? VerticalDatumEpsg { get; set; }

    [JsonProperty("northReference")]
    public string? NorthReference { get; set; }

    [JsonProperty("combinedScaleFactor")]
    public double? CombinedScaleFactor { get; set; }

    [JsonProperty("meridianConvergenceRad")]
    public double? MeridianConvergenceRad { get; set; }
}

/// <summary>Georeference anchor point pairing WGS84 lat/lon with projected CRS metres and T.P. elevation.</summary>
public sealed class KanizuBootstrapAnchor
{
    [JsonProperty("latitude")]
    public double Latitude { get; set; } = double.NaN;

    [JsonProperty("longitude")]
    public double Longitude { get; set; } = double.NaN;

    [JsonProperty("eastingM")]
    public double EastingM { get; set; } = double.NaN;

    [JsonProperty("northingM")]
    public double NorthingM { get; set; } = double.NaN;

    [JsonProperty("elevationTpM")]
    public double ElevationTpM { get; set; } = double.NaN;

    [JsonProperty("trueNorthAngleDeg")]
    public double TrueNorthAngleDeg { get; set; }
}

/// <summary>One station floor level entry in <c>kanizu-bootstrap.json</c>.</summary>
public sealed class KanizuBootstrapLevel
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("ordinal")]
    public int Ordinal { get; set; }

    [JsonProperty("elevationTpM")]
    public double ElevationTpM { get; set; } = double.NaN;

    [JsonProperty("floorHeightM")]
    public double? FloorHeightM { get; set; }

    [JsonProperty("gdb2dGeoJsonPath")]
    public string? Gdb2dGeoJsonPath { get; set; }

    [JsonProperty("handoverLabels")]
    public List<string>? HandoverLabels { get; set; }
}

/// <summary>Site map GeoJSON and DXF reference metadata.</summary>
public sealed class KanizuBootstrapSiteMap
{
    [JsonProperty("geoJsonPath")]
    public string? GeoJsonPath { get; set; }

    [JsonProperty("dxfFileName")]
    public string? DxfFileName { get; set; }

    [JsonProperty("elevationTpM")]
    public double? ElevationTpM { get; set; }
}

/// <summary>Optional 3D native handover sidecar paths inside the bootstrap bundle.</summary>
public sealed class KanizuBootstrapHandover
{
    [JsonProperty("stationShellPath")]
    public string? StationShellPath { get; set; }

    [JsonProperty("verticalCirculationPath")]
    public string? VerticalCirculationPath { get; set; }
}

/// <summary>Resolved, path-traversal-validated file path for one bootstrap bundle artifact.</summary>
public sealed class ResolvedBootstrapFile
{
    public ResolvedBootstrapFile(
        string relativePath,
        string fullPath,
        bool exists,
        bool isDeclared = true,
        bool isBlank = false)
    {
        RelativePath = relativePath ?? string.Empty;
        FullPath = fullPath ?? string.Empty;
        Exists = exists;
        IsDeclared = isDeclared;
        IsBlank = isBlank;
    }

    public static ResolvedBootstrapFile DeclaredBlank() =>
        new(string.Empty, string.Empty, exists: false, isDeclared: true, isBlank: true);

    public string RelativePath { get; }

    public string FullPath { get; }

    public bool Exists { get; }

    public bool IsDeclared { get; }

    public bool IsBlank { get; }
}

/// <summary>Resolved, validated paths for every file referenced by a <see cref="KanizuBootstrapManifest"/>.</summary>
public sealed class KanizuBootstrapResolvedPaths
{
    public KanizuBootstrapResolvedPaths(
        string manifestPath,
        string bootstrapDirectory,
        ResolvedBootstrapFile? siteMapGeoJson,
        string siteMapDxfFileName,
        IReadOnlyDictionary<string, ResolvedBootstrapFile> levelGdb2dGeoJsonsByLevelId,
        ResolvedBootstrapFile? stationShell,
        ResolvedBootstrapFile? verticalCirculation)
    {
        ManifestPath = manifestPath ?? string.Empty;
        BootstrapDirectory = bootstrapDirectory ?? string.Empty;
        SiteMapGeoJson = siteMapGeoJson;
        SiteMapDxfFileName = string.IsNullOrWhiteSpace(siteMapDxfFileName)
            ? KanizuBootstrapContract.DefaultSiteMapDxfFileName
            : siteMapDxfFileName;
        LevelGdb2dGeoJsonsByLevelId = levelGdb2dGeoJsonsByLevelId
            ?? new Dictionary<string, ResolvedBootstrapFile>(StringComparer.OrdinalIgnoreCase);
        StationShell = stationShell;
        VerticalCirculation = verticalCirculation;
    }

    public string ManifestPath { get; }

    public string BootstrapDirectory { get; }

    public ResolvedBootstrapFile? SiteMapGeoJson { get; }

    public string SiteMapDxfFileName { get; }

    public IReadOnlyDictionary<string, ResolvedBootstrapFile> LevelGdb2dGeoJsonsByLevelId { get; }

    public ResolvedBootstrapFile? StationShell { get; }

    public ResolvedBootstrapFile? VerticalCirculation { get; }
}

/// <summary>Result of loading and validating a <c>kanizu-bootstrap.json</c> manifest.</summary>
public sealed class LoadedKanizuBootstrap
{
    public LoadedKanizuBootstrap(
        KanizuBootstrapManifest manifest,
        KanizuBootstrapResolvedPaths paths,
        IReadOnlyList<string> warnings)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Warnings = warnings ?? Array.Empty<string>();
    }

    public KanizuBootstrapManifest Manifest { get; }

    public KanizuBootstrapResolvedPaths Paths { get; }

    public IReadOnlyList<string> Warnings { get; }
}
