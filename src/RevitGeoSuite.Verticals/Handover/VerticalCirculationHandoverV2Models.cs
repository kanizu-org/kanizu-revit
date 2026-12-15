using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.Verticals.Escalators;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Specs;
using RevitGeoSuite.Verticals.Topology;

namespace RevitGeoSuite.Verticals.Handover;

/// <summary>
/// Optional Revit <c>ProjectPosition</c> frame guard matching Kanizu's <c>RevitFrame</c>.
/// </summary>
public sealed class VerticalHandoverV2RevitFrame
{
    [JsonProperty("epsg")]
    public uint Epsg { get; set; }

    [JsonProperty("ew_ft")]
    public double EastWestFeet { get; set; }

    [JsonProperty("ns_ft")]
    public double NorthSouthFeet { get; set; }

    [JsonProperty("elev_ft")]
    public double ElevationFeet { get; set; }

    [JsonProperty("angle_rad")]
    public double AngleRadians { get; set; }

    [JsonProperty("location")]
    public string Location { get; set; } = string.Empty;
}

/// <summary>
/// Coordinate frame metadata matching Kanizu's <c>HandoverV2Frame</c> 1:1.
/// </summary>
public sealed class VerticalHandoverV2Frame
{
    [JsonProperty("kind")]
    public string Kind { get; set; } = "grid";

    [JsonProperty("epsg")]
    public uint Epsg { get; set; }

    [JsonProperty("quantum_m")]
    public double QuantumMeters { get; set; } = CanonicalFacetHasher.QuantumMeters;

    [JsonProperty("eq_tol_m")]
    public double EqTolMeters { get; set; } = CanonicalFacetHasher.ConvergenceToleranceMeters;

    [JsonProperty("height_basis")]
    public string HeightBasis { get; set; } = "level";

    [JsonProperty("revit_frame", NullValueHandling = NullValueHandling.Include)]
    public VerticalHandoverV2RevitFrame? RevitFrame { get; set; }
}

/// <summary>
/// Scope declaration matching Kanizu's <c>HandoverV2Scope</c>.
/// </summary>
public sealed class VerticalHandoverV2Scope
{
    [JsonProperty("complete")]
    public bool Complete { get; set; } = true;

    [JsonProperty("kinds")]
    public List<string> Kinds { get; set; } = new List<string>();
}

/// <summary>
/// Per-element facets matching Kanizu's <c>HandoverV2Facets</c>.
/// </summary>
public sealed class VerticalHandoverV2Facets
{
    [JsonProperty("geometry")]
    public JObject Geometry { get; set; } = new JObject();

    [JsonProperty("type", NullValueHandling = NullValueHandling.Ignore)]
    public JObject? Type { get; set; }

    [JsonProperty("attrs", NullValueHandling = NullValueHandling.Ignore)]
    public JObject? Attrs { get; set; }

    [JsonProperty("rails", NullValueHandling = NullValueHandling.Ignore)]
    public JObject? Rails { get; set; }
}

/// <summary>
/// Sync envelope matching Kanizu's <c>HandoverV2Sync</c>.
/// </summary>
public sealed class VerticalHandoverV2Sync
{
    [JsonProperty("key")]
    public string Key { get; set; } = string.Empty;

    [JsonProperty("steward")]
    public string Steward { get; set; } = VerticalCirculationHandoverV2Exporter.SourceRevit;

    [JsonProperty("adopts", NullValueHandling = NullValueHandling.Ignore)]
    public string? Adopts { get; set; }

    [JsonProperty("seen", NullValueHandling = NullValueHandling.Ignore)]
    public SortedDictionary<string, string>? Seen { get; set; }

    [JsonProperty("facets")]
    public VerticalHandoverV2Facets Facets { get; set; } = new VerticalHandoverV2Facets();

    [JsonProperty("hashes")]
    public SortedDictionary<string, string> Hashes { get; set; } = new SortedDictionary<string, string>(StringComparer.Ordinal);

    public bool ShouldSerializeSeen() => Seen != null && Seen.Count > 0;
}

/// <summary>
/// One synced vertical-circulation element matching Kanizu's <c>HandoverV2Element</c>.
/// </summary>
public sealed class VerticalHandoverV2Element
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("level")]
    public string Level { get; set; } = string.Empty;

    [JsonProperty("sync")]
    public VerticalHandoverV2Sync Sync { get; set; } = new VerticalHandoverV2Sync();

    [JsonProperty("supplementary", NullValueHandling = NullValueHandling.Ignore)]
    public JObject? Supplementary { get; set; }
}

/// <summary>
/// Top-level symmetrical <c>kanizu.vertical-circulation</c> v2 document emitted by RevitGeoSuite,
/// aligned 1:1 with Kanizu's <c>HandoverV2Document</c> in <c>handover_v2.rs</c>.
/// </summary>
public sealed class VerticalHandoverV2Document
{
    [JsonProperty("schema")]
    public string Schema { get; set; } = VerticalCirculationHandoverV2Exporter.SchemaName;

    [JsonProperty("schema_version")]
    public uint SchemaVersion { get; set; } = VerticalCirculationHandoverV2Exporter.SchemaVersionNumber;

    [JsonProperty("source")]
    public string Source { get; set; } = VerticalCirculationHandoverV2Exporter.SourceRevit;

    [JsonProperty("station_name")]
    public string StationName { get; set; } = string.Empty;

    [JsonProperty("model")]
    public string Model { get; set; } = string.Empty;

    [JsonProperty("handover_id")]
    public string HandoverId { get; set; } = string.Empty;

    [JsonProperty("parent_handover_id", NullValueHandling = NullValueHandling.Include)]
    public string? ParentHandoverId { get; set; }

    [JsonProperty("seq")]
    public ulong Seq { get; set; } = 1;

    [JsonProperty("scope")]
    public VerticalHandoverV2Scope Scope { get; set; } = new VerticalHandoverV2Scope();

    [JsonProperty("frame")]
    public VerticalHandoverV2Frame Frame { get; set; } = new VerticalHandoverV2Frame();

    [JsonProperty("suppressed")]
    public List<string> Suppressed { get; set; } = new List<string>();

    [JsonProperty("elements")]
    public List<VerticalHandoverV2Element> Elements { get; set; } = new List<VerticalHandoverV2Element>();
}

/// <summary>
/// Options controlling <see cref="VerticalCirculationHandoverV2Exporter"/> output.
/// </summary>
public sealed class VerticalHandoverV2Options
{
    public const int DefaultCoordinateDecimals = 6;

    /// <summary>Projected grid CRS EPSG code in metres (matching the exported GeoPackage/Shapefile).</summary>
    public uint Epsg { get; set; }

    public string StationName { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public ulong Seq { get; set; } = 1;

    public string? ParentHandoverId { get; set; }

    public bool Complete { get; set; } = true;

    public VerticalHandoverV2RevitFrame? RevitFrame { get; set; }

    public IReadOnlyList<string>? SuppressedKeys { get; set; }

    /// <summary>Decimal places used to round projected coordinates (default 6 = micrometre precision).</summary>
    public int CoordinateDecimals { get; set; } = DefaultCoordinateDecimals;

    /// <summary>Optional 2D coordinate transform (e.g. CRS reprojection to target EPSG).</summary>
    public Func<VerticalPoint2D, VerticalPoint2D>? PointTransform { get; set; }
}

/// <summary>
/// Optional handrail visibility override for one stair flight inside a <see cref="VerticalHandoverStairInput"/>.
/// </summary>
public readonly struct VerticalHandoverRailState
{
    public VerticalHandoverRailState(bool left, bool right)
    {
        Left = left;
        Right = right;
    }

    public bool Left { get; }

    public bool Right { get; }
}

/// <summary>
/// Pure input describing one stair assembly exported to <c>kanizu.vertical-circulation</c> v2.
/// </summary>
public sealed class VerticalHandoverStairInput
{
    public const string DefaultStairsType = "KNZ_Stair_Concrete";

    public VerticalHandoverStairInput(
        string groupKey,
        StairSpec spec,
        string baseLevelLabel,
        string topLevelLabel,
        string? stairsTypeName = null,
        StairTopology? topology = null,
        IReadOnlyDictionary<string, VerticalHandoverRailState>? railOverrides = null,
        IReadOnlyDictionary<string, string>? landingBranchFloors = null,
        string? adoptsKey = null)
    {
        GroupKey = string.IsNullOrWhiteSpace(groupKey)
            ? throw new ArgumentException("GroupKey is required.", nameof(groupKey))
            : groupKey.Trim();
        Spec = spec ?? throw new ArgumentNullException(nameof(spec));
        BaseLevelLabel = string.IsNullOrWhiteSpace(baseLevelLabel) ? spec.BaseLevelId : baseLevelLabel.Trim();
        TopLevelLabel = string.IsNullOrWhiteSpace(topLevelLabel) ? spec.TopLevelId : topLevelLabel.Trim();
        StairsTypeName = string.IsNullOrWhiteSpace(stairsTypeName) ? DefaultStairsType : stairsTypeName!.Trim();
        Topology = topology;
        RailOverrides = railOverrides;
        LandingBranchFloors = landingBranchFloors;
        AdoptsKey = string.IsNullOrWhiteSpace(adoptsKey) ? null : adoptsKey!.Trim();
    }

    public string GroupKey { get; }

    public StairSpec Spec { get; }

    public string BaseLevelLabel { get; }

    public string TopLevelLabel { get; }

    public string StairsTypeName { get; }

    public StairTopology? Topology { get; }

    public IReadOnlyDictionary<string, VerticalHandoverRailState>? RailOverrides { get; }

    public IReadOnlyDictionary<string, string>? LandingBranchFloors { get; }

    public string? AdoptsKey { get; }
}

/// <summary>
/// Pure input describing one escalator or moving walkway exported to <c>kanizu.vertical-circulation</c> v2.
/// </summary>
public sealed class VerticalHandoverEscalatorInput
{
    public const string DefaultEscalatorFamily = "KNZ_CIRC_Escalator";
    public const string DefaultMovingWalkwayFamily = "KNZ_CIRC_MovingWalkway";

    public VerticalHandoverEscalatorInput(
        string groupKey,
        EscalatorEnvelopeResult envelope,
        string baseLevelLabel,
        string? upperLevelLabel = null,
        string? familyName = null,
        string? adoptsKey = null,
        double? baseLevelElevationMeters = null,
        double? upperBridgeMeters = null,
        string? sourceFamilyName = null,
        string? directionOverride = null)
    {
        GroupKey = string.IsNullOrWhiteSpace(groupKey)
            ? throw new ArgumentException("GroupKey is required.", nameof(groupKey))
            : groupKey.Trim();
        Envelope = envelope ?? throw new ArgumentNullException(nameof(envelope));

        if (baseLevelElevationMeters.HasValue &&
            (double.IsNaN(baseLevelElevationMeters.Value) || double.IsInfinity(baseLevelElevationMeters.Value)))
        {
            throw new ArgumentOutOfRangeException(
                nameof(baseLevelElevationMeters),
                "BaseLevelElevationMeters must be finite when specified.");
        }

        if (upperBridgeMeters.HasValue &&
            (double.IsNaN(upperBridgeMeters.Value) || double.IsInfinity(upperBridgeMeters.Value) || upperBridgeMeters.Value < 0d))
        {
            throw new ArgumentOutOfRangeException(
                nameof(upperBridgeMeters),
                "UpperBridgeMeters must be finite and non-negative when specified.");
        }

        BaseLevelLabel = string.IsNullOrWhiteSpace(baseLevelLabel)
            ? (envelope.BaseLevelId ?? "L0")
            : baseLevelLabel.Trim();

        if (envelope.IsFlatMovingWalkway)
        {
            UpperLevelLabel = string.Empty;
        }
        else if (upperLevelLabel != null)
        {
            UpperLevelLabel = upperLevelLabel.Trim();
        }
        else if (envelope.TopSnapStatus != EscalatorLevelSnapStatus.Unresolved &&
                 !string.IsNullOrWhiteSpace(envelope.TopLevelId))
        {
            UpperLevelLabel = envelope.TopLevelId!.Trim();
        }
        else
        {
            UpperLevelLabel = string.Empty;
        }

        string? trimmedFamily = string.IsNullOrWhiteSpace(familyName) ? null : familyName!.Trim();
        FamilyName = ResolveCanonicalFamilyName(envelope.Kind, envelope.IsFlatMovingWalkway, trimmedFamily);

        string? trimmedSourceFamily = string.IsNullOrWhiteSpace(sourceFamilyName) ? null : sourceFamilyName!.Trim();
        if (trimmedSourceFamily != null)
        {
            SourceFamilyName = trimmedSourceFamily;
        }
        else if (trimmedFamily != null && !string.Equals(trimmedFamily, FamilyName, StringComparison.Ordinal))
        {
            SourceFamilyName = trimmedFamily;
        }
        else
        {
            SourceFamilyName = null;
        }

        AdoptsKey = string.IsNullOrWhiteSpace(adoptsKey) ? null : adoptsKey!.Trim();
        BaseLevelElevationMeters = baseLevelElevationMeters;
        UpperBridgeMeters = upperBridgeMeters;
        DirectionOverride = string.IsNullOrWhiteSpace(directionOverride) ? null : directionOverride!.Trim();
    }

    public string GroupKey { get; }

    public EscalatorEnvelopeResult Envelope { get; }

    public string BaseLevelLabel { get; }

    public string UpperLevelLabel { get; }

    public string FamilyName { get; }

    public string? AdoptsKey { get; }

    public double? BaseLevelElevationMeters { get; }

    public double? UpperBridgeMeters { get; }

    public string? SourceFamilyName { get; }

    public string? DirectionOverride { get; }

    public bool IsMovingWalkway =>
        string.Equals(FamilyName, DefaultMovingWalkwayFamily, StringComparison.Ordinal);

    public VerticalHandoverEscalatorInput WithGroupKey(string newGroupKey)
    {
        return new VerticalHandoverEscalatorInput(
            groupKey: newGroupKey,
            envelope: Envelope,
            baseLevelLabel: BaseLevelLabel,
            upperLevelLabel: UpperLevelLabel,
            familyName: FamilyName,
            adoptsKey: AdoptsKey,
            baseLevelElevationMeters: BaseLevelElevationMeters,
            upperBridgeMeters: UpperBridgeMeters,
            sourceFamilyName: SourceFamilyName,
            directionOverride: DirectionOverride);
    }

    public static string ResolveCanonicalFamilyName(
        MovingCirculationKind kind,
        bool isFlatMovingWalkway,
        string? rawFamilyName = null)
    {
        if (kind == MovingCirculationKind.MovingWalkway || isFlatMovingWalkway)
        {
            return DefaultMovingWalkwayFamily;
        }

        if (!string.IsNullOrWhiteSpace(rawFamilyName) &&
            string.Equals(rawFamilyName!.Trim(), DefaultMovingWalkwayFamily, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultMovingWalkwayFamily;
        }

        return DefaultEscalatorFamily;
    }
}

/// <summary>
/// Pure input describing one elevator shaft exported to <c>kanizu.vertical-circulation</c> v2.
/// </summary>
public sealed class VerticalHandoverShaftInput
{
    public VerticalHandoverShaftInput(
        string groupKey,
        string baseLevelLabel,
        double baseElevationMeters,
        double heightMeters,
        IReadOnlyList<VerticalPoint2D> ring,
        IReadOnlyList<string> stops,
        string? doorFacing = null,
        IReadOnlyDictionary<string, string>? stopDoors = null,
        string enclosure = "matte_white",
        bool glass = false,
        string door = "stainless_recessed",
        string? adoptsKey = null)
    {
        GroupKey = string.IsNullOrWhiteSpace(groupKey)
            ? throw new ArgumentException("GroupKey is required.", nameof(groupKey))
            : groupKey.Trim();
        BaseLevelLabel = string.IsNullOrWhiteSpace(baseLevelLabel)
            ? throw new ArgumentException("BaseLevelLabel is required.", nameof(baseLevelLabel))
            : baseLevelLabel.Trim();
        BaseElevationMeters = baseElevationMeters;
        HeightMeters = heightMeters;
        Ring = ring ?? throw new ArgumentNullException(nameof(ring));
        Stops = stops ?? throw new ArgumentNullException(nameof(stops));
        DoorFacing = string.IsNullOrWhiteSpace(doorFacing) ? "unknown" : doorFacing!.Trim();
        StopDoors = stopDoors;
        Enclosure = string.IsNullOrWhiteSpace(enclosure) ? "matte_white" : enclosure.Trim();
        Glass = glass;
        Door = string.IsNullOrWhiteSpace(door) ? "stainless_recessed" : door.Trim();
        AdoptsKey = string.IsNullOrWhiteSpace(adoptsKey) ? null : adoptsKey!.Trim();
    }

    public string GroupKey { get; }

    public string BaseLevelLabel { get; }

    public double BaseElevationMeters { get; }

    public double HeightMeters { get; }

    public IReadOnlyList<VerticalPoint2D> Ring { get; }

    public IReadOnlyList<string> Stops { get; }

    public string DoorFacing { get; }

    public IReadOnlyDictionary<string, string>? StopDoors { get; }

    public string Enclosure { get; }

    public bool Glass { get; }

    public string Door { get; }

    public string? AdoptsKey { get; }
}
