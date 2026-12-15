using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace RevitGeoSuite.CesiumHandoff;

/// <summary>
/// Root of <c>cesium-package.json</c> — the lightweight handoff manifest a Cesium viewer
/// consumes to ingest a RevitGeoSuite export (3D Tiles and/or GIS artifacts) without
/// fuzzy matching. The <see cref="Tiles"/> and <see cref="Gis"/> sections are independently
/// optional so tiles-only and GIS-only pushes share the same schema.
/// </summary>
public sealed class CesiumPackageManifest
{
    public const string SchemaId = "revitgeosuite.cesium-package";
    public const int CurrentVersion = 1;

    public string Schema { get; set; } = SchemaId;

    public int Version { get; set; } = CurrentVersion;

    public string PackageId { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    public CesiumPackageGenerator? Generator { get; set; }

    public CesiumPackageSource? Source { get; set; }

    public CesiumPackageBuilding? Building { get; set; }

    public CesiumPackageCrs? Crs { get; set; }

    public CesiumPackageAnchor? Anchor { get; set; }

    public CesiumPackageTiles? Tiles { get; set; }

    public CesiumPackageGis? Gis { get; set; }

    public List<CesiumPackageLevelMapEntry>? LevelMap { get; set; }

    /// <summary>
    /// What the 3D Tiles export covered and how: two packages compare element by element only when
    /// these match. Absent on packages from before it was written.
    /// </summary>
    public CesiumPackageExport? Export { get; set; }

    /// <summary>SHA-256 over the payload files; lets the viewer skip unchanged re-pushes.</summary>
    public string? ContentHash { get; set; }
}

public sealed class CesiumPackageGenerator
{
    public string Name { get; set; } = "RevitGeoSuite";

    public string Version { get; set; } = string.Empty;
}

public sealed class CesiumPackageSource
{
    public string Model { get; set; } = string.Empty;

    public string DocumentKey { get; set; } = string.Empty;

    /// <summary>
    /// The model's stable id from <c>GeoProjectInfo.ModelId</c>. Unlike <see cref="DocumentKey"/>,
    /// which hashes the file path, it is the same for every user and survives Save As and moves.
    /// Absent when the model could not be written to (read-only) on its first export.
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>
    /// Role of the exported Revit model (<c>"authoring"</c> or <c>"showcase"</c>), sourced from
    /// <c>gis_model_role</c>. Omitted when unset on legacy v1/v2 authoring models; downstream Kanizu
    /// consumers treat an absent role as <c>"authoring"</c> and reject <c>"showcase"</c> packages
    /// from authoring ingestion.
    /// </summary>
    public string? ModelRole { get; set; }
}

/// <summary>The model role names written to <see cref="CesiumPackageSource.ModelRole"/>.</summary>
public static class CesiumModelRoles
{
    public const string Authoring = "authoring";

    public const string Showcase = "showcase";

    /// <summary>Normalizes a model role to <c>"authoring"</c> or <c>"showcase"</c>, or null when blank or unknown.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value!.Trim();
        if (string.Equals(trimmed, Authoring, StringComparison.OrdinalIgnoreCase))
        {
            return Authoring;
        }

        if (string.Equals(trimmed, Showcase, StringComparison.OrdinalIgnoreCase))
        {
            return Showcase;
        }

        return null;
    }

    /// <summary>True when <paramref name="value"/> identifies a Forma Companion showcase package.</summary>
    public static bool IsShowcase(string? value) =>
        string.Equals(Normalize(value), Showcase, StringComparison.Ordinal);
}

public sealed class CesiumPackageBuilding
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<string>? Aliases { get; set; }
}

public sealed class CesiumPackageCrs
{
    public int ProjectEpsg { get; set; }

    public string CoordinateMode { get; set; } = string.Empty;

    public int GisEpsg { get; set; }

    /// <summary>
    /// Optional explicit vertical datum EPSG code (<c>6695</c> = JGD2011 / GSIGEO2011 vs
    /// <c>11317</c> = JGD2024 / JPGEO2024). Omitted on legacy manifests.
    /// </summary>
    public int? VerticalDatumEpsg { get; set; }

    /// <summary>
    /// Optional north reference indicating whether Revit's "True North" aligns with projected
    /// Zone Grid North (<c>"gridNorth"</c>, <c>DeltaGamma = 0</c>) or geodetic True North
    /// (<c>"trueNorth"</c>, <c>DeltaGamma = gamma</c>). Omitted on legacy manifests.
    /// </summary>
    public string? NorthReference { get; set; }
}

/// <summary>The vertical datum EPSG constants written to <see cref="CesiumPackageCrs.VerticalDatumEpsg"/>.</summary>
public static class CesiumVerticalDatums
{
    /// <summary>JGD2011 (vertical) height — leveling-based Tokyo Peil / GSIGEO2011.</summary>
    public const int Jgd2011Epsg = 6695;

    /// <summary>JGD2024 (vertical) height — geoid-based Tokyo Peil / JPGEO2024 (effective April 1, 2025).</summary>
    public const int Jgd2024Epsg = 11317;

    /// <summary>Normalizes a vertical datum EPSG code, returning null when unset or non-positive.</summary>
    public static int? Normalize(int? epsg) => epsg.HasValue && epsg.Value > 0 ? epsg.Value : null;
}

/// <summary>The north reference values written to <see cref="CesiumPackageCrs.NorthReference"/>.</summary>
public static class CesiumNorthReferences
{
    /// <summary>Revit shared north aligns with Zone Grid North (<c>DeltaGamma = 0</c>).</summary>
    public const string GridNorth = "gridNorth";

    /// <summary>Revit shared north aligns with geodetic/astronomic True North (<c>DeltaGamma = gamma</c>).</summary>
    public const string TrueNorth = "trueNorth";

    /// <summary>
    /// Normalizes a north reference string (<c>"gridNorth"</c>, <c>"GridNorth"</c>, <c>"grid_north"</c>,
    /// <c>"trueNorth"</c>, <c>"TrueNorth"</c>, <c>"true_north"</c>) to its canonical camelCase manifest
    /// token, or null when blank or unknown.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value!.Trim();
        if (string.Equals(trimmed, GridNorth, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "grid_north", StringComparison.OrdinalIgnoreCase))
        {
            return GridNorth;
        }

        if (string.Equals(trimmed, TrueNorth, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "true_north", StringComparison.OrdinalIgnoreCase))
        {
            return TrueNorth;
        }

        return null;
    }
}

/// <summary>
/// Where the tileset's east-north-up frame sits. <see cref="ElevationMeters"/> is ellipsoidal
/// (orthometric + <see cref="GeoidOffsetMeters"/>); the other fields give the source numbers it
/// came from, so a consumer can redo the placement with its own geoid and projection.
/// </summary>
public sealed class CesiumPackageAnchor
{
    public double Lat { get; set; }

    public double Lon { get; set; }

    /// <summary>Height above the WGS84 ellipsoid, as used in the tileset transform.</summary>
    public double ElevationMeters { get; set; }

    /// <summary>The geoid undulation added to the orthometric height. Always written, 0 included.</summary>
    public double? GeoidOffsetMeters { get; set; }

    /// <summary>"EGM2008", or "typed" when the user entered the offset.</summary>
    public string? GeoidModel { get; set; }

    /// <summary>The anchor height before the geoid offset, in the model's own height datum.</summary>
    public double? OrthometricHeightMeters { get; set; }

    /// <summary>What <see cref="OrthometricHeightMeters"/> is measured from: "TP" or "unknown".</summary>
    public string? HeightDatum { get; set; }

    /// <summary>The anchor's easting in <see cref="CesiumPackageCrs.ProjectEpsg"/>, metres.</summary>
    public double? Easting { get; set; }

    /// <summary>The anchor's northing in <see cref="CesiumPackageCrs.ProjectEpsg"/>, metres.</summary>
    public double? Northing { get; set; }

    /// <summary>Optional control-anchored Combined Scale Factor (<c>k_grid * k_elev</c>) for ground-to-grid scaling.</summary>
    public double? CombinedScaleFactor { get; set; }

    /// <summary>Optional meridian convergence <c>gamma</c> at the anchor, in radians.</summary>
    public double? MeridianConvergenceRad { get; set; }

    /// <summary>Optional surveyed control benchmark Easting (metres) anchoring CSF ground-to-grid scaling.</summary>
    public double? ControlPointEastingM { get; set; }

    /// <summary>Optional surveyed control benchmark Northing (metres) anchoring CSF ground-to-grid scaling.</summary>
    public double? ControlPointNorthingM { get; set; }
}

/// <summary>The height datum names written to <see cref="CesiumPackageAnchor.HeightDatum"/>.</summary>
public static class CesiumHeightDatums
{
    /// <summary>Tokyo Peil (東京湾平均海面), Japan's orthometric datum.</summary>
    public const string Tp = "TP";

    public const string Unknown = "unknown";

    /// <summary>
    /// The user's answer "not from T.P., or not checked". Stored in the model's export state only, so
    /// the dialog can tell an answered model from a new one; a manifest says <see cref="Unknown"/>.
    /// </summary>
    public const string NotTp = "notTp";

    /// <summary>Maps a request value ("tp", "TP", anything else) to a manifest value.</summary>
    public static string Normalize(string? value)
    {
        return string.Equals(value?.Trim(), Tp, StringComparison.OrdinalIgnoreCase) ? Tp : Unknown;
    }

    /// <summary>
    /// The datum a stored answer states, for comparing models: <see cref="Tp"/>, empty when it states
    /// none (no answer, <see cref="Unknown"/>, or <see cref="NotTp"/>, "No, or I have not checked"), and
    /// <see cref="Unknown"/> for any other value.
    /// </summary>
    public static string ForComparison(string? stored)
    {
        string answer = Answer(stored);
        if (answer == Tp)
        {
            return Tp;
        }

        string trimmed = stored?.Trim() ?? string.Empty;
        return answer == NotTp || trimmed.Length == 0 || string.Equals(trimmed, Unknown, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : Unknown;
    }

    /// <summary>The answer the model remembers: <see cref="Tp"/>, <see cref="NotTp"/>, or <see cref="Unknown"/> before any answer.</summary>
    public static string Answer(string? value)
    {
        string trimmed = value?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, Tp, StringComparison.OrdinalIgnoreCase))
        {
            return Tp;
        }

        return string.Equals(trimmed, NotTp, StringComparison.OrdinalIgnoreCase) ? NotTp : Unknown;
    }
}

public sealed class CesiumPackageTiles
{
    /// <summary>
    /// <c>tiles/tileset.json</c>. Absent on a package Send to Kanizu wrote, which has GIS and the
    /// level and room indexes but no 3D Tiles.
    /// </summary>
    public string? Tileset { get; set; }

    public string? Levels { get; set; }

    /// <summary>
    /// Per-element geometry hashes (<c>tiles/elements.json</c>), for change lists. Part of the
    /// viewer push payload and of <c>contentHash</c>.
    /// </summary>
    public string? Elements { get; set; }

    /// <summary>
    /// Room footprints (<c>tiles/rooms.json</c>), which Kanizu pairs with the GDB's units. Part of
    /// the viewer push payload and of <c>contentHash</c>.
    /// </summary>
    public string? Rooms { get; set; }
}

/// <summary>
/// The settings a 3D Tiles export ran with. See <c>docs/kanizu-link-contract.md</c>.
/// </summary>
public sealed class CesiumPackageExport
{
    /// <summary>"whole" for the whole model, "view" for the elements one 3D view shows.</summary>
    public string Scope { get; set; } = CesiumExportScopes.Whole;

    /// <summary>The 3D view a "view" export used; absent for "whole".</summary>
    public CesiumPackageExportItem? View { get; set; }

    /// <summary>
    /// The link instances whose elements were exported, by the UniqueId of the instance in the
    /// host. Empty when only the host model was exported.
    /// </summary>
    public List<CesiumPackageExportItem> Links { get; set; } = new();

    /// <summary>"coarse", "medium" or "fine".</summary>
    public string LevelOfDetail { get; set; } = string.Empty;

    /// <summary>
    /// True when every vertex was unprojected from the project CRS (exact placement); false when
    /// plane-grid metres were used as east-north-up around the anchor.
    /// </summary>
    public bool ExactPlacement { get; set; }
}

public sealed class CesiumPackageExportItem
{
    public string UniqueId { get; set; } = string.Empty;

    /// <summary>For display only.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>The scope names written to <see cref="CesiumPackageExport.Scope"/>.</summary>
public static class CesiumExportScopes
{
    public const string Whole = "whole";

    public const string View = "view";
}

public sealed class CesiumPackageGis
{
    public string Format { get; set; } = "geopackage";

    public List<CesiumPackageGisArtifact>? Artifacts { get; set; }

    public string? PackageManifest { get; set; }

    /// <summary>
    /// Relative path to the generated GIS diagnostics report (for example <c>gis/export-diagnostics.json</c>)
    /// when emitted by the export. Recorded explicitly for package ownership verification on repeat
    /// publication; excluded from <see cref="CesiumPackageManifest.ContentHash"/> because diagnostics
    /// include per-run timestamps and phase timings.
    /// </summary>
    public string? Diagnostics { get; set; }

    /// <summary>
    /// Relative paths of the other files the GIS export wrote into <c>gis/</c> (for example the QGIS
    /// project, layer styles and <c>gis/layer-groups.json</c>), as the export listed them. Recorded so
    /// repeat publication owns them. Like <see cref="Diagnostics"/>, they are neither hashed into
    /// <see cref="CesiumPackageManifest.ContentHash"/> nor pushed to the viewer. Absent when there are none.
    /// </summary>
    public List<string>? GeneratedFiles { get; set; }

    /// <summary>The category rules and profile the GIS export used, so a reader can tell when they changed between two exports.</summary>
    public CesiumPackageGisRules? Rules { get; set; }

    /// <summary>
    /// Package-relative path of Revit's <c>kanizu.vertical-circulation</c> v2 handover, normally
    /// <c>gis/vertical_circulation.v2.json</c>. Written only for a fresh, verified export whose
    /// <c>model</c> equals <c>source.modelId</c> and whose frame EPSG equals <c>crs.gisEpsg</c>; part
    /// of <see cref="CesiumPackageManifest.ContentHash"/> and of the package's owned files. Absent
    /// means the package carries no vertical-circulation review data.
    /// </summary>
    public string? VerticalCirculationV2 { get; set; }
}

/// <summary>
/// <c>gis.rules</c>: where the export's category rules came from (<c>station</c>, the station's
/// <c>gis-rules.json</c>, or <c>local</c>, this PC's own), the profile it used, and the sha256 of the
/// canonical JSON of the rules plus that profile.
/// </summary>
public sealed class CesiumPackageGisRules
{
    public string Source { get; set; } = string.Empty;

    public string Profile { get; set; } = string.Empty;

    public string Hash { get; set; } = string.Empty;

    /// <summary>
    /// True when both versions recorded their rules and the rules hash or the profile differ. A
    /// version without a hash (an older export) says nothing, so no difference is claimed.
    /// </summary>
    public static bool Differ(CesiumPackageGisRules? previous, CesiumPackageGisRules? current)
    {
        if (string.IsNullOrEmpty(previous?.Hash) || string.IsNullOrEmpty(current?.Hash))
        {
            return false;
        }

        return !string.Equals(previous!.Hash, current!.Hash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(previous.Profile, current.Profile, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class CesiumPackageGisArtifact
{
    public string Path { get; set; } = string.Empty;

    public List<string>? Layers { get; set; }
}

/// <summary>
/// Maps a GIS <c>level_id</c> attribute value (persisted IMDF level id) onto the
/// 3D Tiles <c>levels.json</c> level key (level-name slug). Only the exporter knows
/// both sides, so the map is computed at export time.
/// </summary>
public sealed class CesiumPackageLevelMapEntry
{
    public string GisLevelId { get; set; } = string.Empty;

    public string TilesLevelKey { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public static class CesiumPackageManifestSerializer
{
    private static readonly JsonSerializerSettings Settings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Ignore,
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
    };

    public static string Serialize(CesiumPackageManifest manifest)
    {
        if (manifest is null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        return JsonConvert.SerializeObject(manifest, Settings);
    }

    public static CesiumPackageManifest Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Manifest JSON is required.", nameof(json));
        }

        JToken token = JToken.Parse(json);
        if (token is not JObject rawObject)
        {
            throw new InvalidOperationException("The manifest JSON root must be a JSON object.");
        }

        JToken? schemaToken = rawObject.GetValue("schema", StringComparison.Ordinal);
        if (schemaToken is null || schemaToken.Type != JTokenType.String)
        {
            throw new InvalidOperationException(
                $"Manifest is missing required string property 'schema' (expected '{CesiumPackageManifest.SchemaId}').");
        }

        string rawSchema = schemaToken.Value<string>() ?? string.Empty;
        if (!string.Equals(rawSchema, CesiumPackageManifest.SchemaId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unexpected manifest schema '{rawSchema}'. Expected '{CesiumPackageManifest.SchemaId}'.");
        }

        JToken? versionToken = rawObject.GetValue("version", StringComparison.Ordinal);
        if (versionToken is null || versionToken.Type != JTokenType.Integer)
        {
            throw new InvalidOperationException(
                $"Manifest is missing required integer property 'version' (supported: 1..{CesiumPackageManifest.CurrentVersion}).");
        }

        int rawVersion = versionToken.Value<int>();
        if (rawVersion < 1 || rawVersion > CesiumPackageManifest.CurrentVersion)
        {
            throw new InvalidOperationException(
                $"Manifest version {rawVersion} is outside supported versions 1..{CesiumPackageManifest.CurrentVersion}.");
        }

        CesiumPackageManifest? manifest = rawObject.ToObject<CesiumPackageManifest>(JsonSerializer.Create(Settings));
        if (manifest is null)
        {
            throw new InvalidOperationException("The manifest JSON deserialized to null.");
        }

        return manifest;
    }
}
