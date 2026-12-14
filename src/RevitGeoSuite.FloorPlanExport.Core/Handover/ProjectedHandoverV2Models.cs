using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>
/// Exception thrown when a projected Handover v2 document (<c>kanizu.station-shell</c> or
/// <c>kanizu.vertical-circulation</c>, <c>schema_version: 2</c>) fails strict parsing,
/// canonical facet/handover-id hash verification, schema validation, or referential integrity checks.
/// </summary>
public sealed class ProjectedHandoverV2ValidationException : InvalidOperationException
{
    public ProjectedHandoverV2ValidationException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code ?? string.Empty;
    }

    public string Code { get; }
}

/// <summary>Wire contract constants for projected Handover v2 documents (P0-2).</summary>
public static class ProjectedHandoverV2Contract
{
    public const string StationShellSchema = "kanizu.station-shell";
    public const string VerticalCirculationSchema = "kanizu.vertical-circulation";
    public const int SupportedSchemaVersion = 2;

    public const string ExpectedFrameKind = "grid";
    public const double ExpectedQuantumMeters = 0.0001d;
    public const double ExpectedEqTolMeters = 0.0005d;
    public const string ExpectedHeightBasis = "level";

    public const string StewardKanizu = "kanizu";
    public const string StewardRevit = "revit";

    public const string EscalatorFamilyName = "KNZ_CIRC_Escalator";
    public const string MovingWalkwayFamilyName = "KNZ_CIRC_MovingWalkway";

    public const string ReservedHostSeparator = "::host:";

    // Exact fixed values from the P0-2 facet mapping.
    public const string GateFamilyName = "KNZ_FIX_TicketGateBank";
    public const string GateIcPads = "both_ends";
    public const string LockerFamilyName = "KNZ_FIX_LockerBank";
    public const string ShaftEnclosure = "matte_white";
    public const bool ShaftGlass = false;
    public const string ShaftDoor = "stainless_recessed";
    public const string AssemblyStairsType = "KNZ_Stair_Concrete";

    /// <summary>
    /// Shortest horizontal segment or ring edge accepted in preflight. It exceeds four times Revit's
    /// short-curve tolerance (about 0.78 mm), so no builder ever has to drop a segment the planner scheduled.
    /// </summary>
    public const double MinPlanSegmentLengthMeters = 0.005d;

    /// <summary><c>D:&lt;height&gt;m</c> endpoints are written with two decimals, so they match the flight endpoint height within 1 cm.</summary>
    public const double DeckEndpointHeightToleranceMeters = 0.01d;

    public static readonly IReadOnlyList<string> ShellScopeKinds = Array.AsReadOnly(new[]
    {
        "gate",
        "level",
        "locker",
        "opening",
        "slab",
        "tactile",
        "track",
        "wall",
    });

    public static readonly IReadOnlyList<string> VerticalScopeKinds = Array.AsReadOnly(new[]
    {
        "assembly",
        "escalator",
        "shaft",
        "void",
    });

    /// <summary>
    /// Kinds the Rust exporter lists in a station-shell <c>suppressed</c> array: every shell element kind plus
    /// <c>railing</c> (<c>is_shell_kind</c> in <c>kanizu-core/src/revit/sync/handover_v2.rs</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> ShellSuppressedKinds = Array.AsReadOnly(ShellScopeKinds.Append("railing").ToArray());

    /// <summary>
    /// Kind prefix of a canonical sync key <c>&lt;kind&gt;:&lt;id&gt;</c> (Rust <c>SyncKey::kind</c>), or
    /// <see langword="null"/> when the key has no prefix or an empty id.
    /// </summary>
    public static string? KeyKind(string? syncKey)
    {
        string key = syncKey ?? string.Empty;
        int colon = key.IndexOf(':');
        return colon > 0 && colon < key.Length - 1 ? key.Substring(0, colon) : null;
    }

    public static readonly IReadOnlyList<string> ValidWallClasses = Array.AsReadOnly(new[]
    {
        "perimeter",
        "partition",
        "guard",
    });

    public static readonly IReadOnlyList<string> ValidDoorKinds = Array.AsReadOnly(new[]
    {
        "opening",
        "swing",
        "slide",
        "auto",
        "shutter",
        "transit_gate",
    });

    public static readonly IReadOnlyList<string> ValidFlightDirections = Array.AsReadOnly(new[]
    {
        "up",
        "down",
        "bidirectional",
        "unknown",
    });

    public static readonly IReadOnlyList<string> ValidVoidReasons = Array.AsReadOnly(new[]
    {
        "flight_upper",
        "top_down_stub",
        "elevator_shaft",
        "slab_hole",
    });

    public static readonly IReadOnlyList<string> ValidEscalatorFamilies = Array.AsReadOnly(new[]
    {
        EscalatorFamilyName,
        MovingWalkwayFamilyName,
    });
}

/// <summary>Full-precision projected grid point <c>[easting_m, northing_m, height_above_base_level_m]</c>.</summary>
public readonly struct ProjectedPoint3D
{
    public ProjectedPoint3D(double eastingMeters, double northingMeters, double heightAboveLevelMeters)
    {
        EastingMeters = eastingMeters;
        NorthingMeters = northingMeters;
        HeightAboveLevelMeters = heightAboveLevelMeters;
    }

    public double EastingMeters { get; }

    public double NorthingMeters { get; }

    public double HeightAboveLevelMeters { get; }

    public double Distance2DTo(ProjectedPoint3D other)
    {
        double dx = EastingMeters - other.EastingMeters;
        double dy = NorthingMeters - other.NorthingMeters;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}

/// <summary>Optional <c>frame.revit_frame</c> ProjectPosition guard carried by v2 handovers.</summary>
public sealed class ProjectedHandoverRevitFrame
{
    public ProjectedHandoverRevitFrame(
        uint epsg,
        double eastWestFeet,
        double northSouthFeet,
        double elevationFeet,
        double angleRadians,
        string location)
    {
        Epsg = epsg;
        EastWestFeet = eastWestFeet;
        NorthSouthFeet = northSouthFeet;
        ElevationFeet = elevationFeet;
        AngleRadians = angleRadians;
        Location = location ?? string.Empty;
    }

    public uint Epsg { get; }

    public double EastWestFeet { get; }

    public double NorthSouthFeet { get; }

    public double ElevationFeet { get; }

    public double AngleRadians { get; }

    public string Location { get; }
}

/// <summary>Validated <c>frame</c> block from a projected Handover v2 document.</summary>
public sealed class ProjectedHandoverFrame
{
    public ProjectedHandoverFrame(
        string kind,
        uint epsg,
        double quantumMeters,
        double eqTolMeters,
        string heightBasis,
        ProjectedHandoverRevitFrame? revitFrame)
    {
        Kind = kind ?? string.Empty;
        Epsg = epsg;
        QuantumMeters = quantumMeters;
        EqTolMeters = eqTolMeters;
        HeightBasis = heightBasis ?? string.Empty;
        RevitFrame = revitFrame;
    }

    public string Kind { get; }

    public uint Epsg { get; }

    public double QuantumMeters { get; }

    public double EqTolMeters { get; }

    public string HeightBasis { get; }

    public ProjectedHandoverRevitFrame? RevitFrame { get; }
}

/// <summary>Validated <c>scope</c> block from a projected Handover v2 document.</summary>
public sealed class ProjectedHandoverScope
{
    public ProjectedHandoverScope(bool complete, IReadOnlyList<string> kinds)
    {
        Complete = complete;
        Kinds = kinds ?? Array.Empty<string>();
    }

    public bool Complete { get; }

    public IReadOnlyList<string> Kinds { get; }
}

/// <summary>Validated <c>sync</c> envelope for one Handover v2 element.</summary>
public sealed class ProjectedHandoverSync
{
    public ProjectedHandoverSync(
        string key,
        string steward,
        string? adopts,
        IReadOnlyDictionary<string, string> seen,
        JObject geometryFacet,
        JObject? typeFacet,
        JObject? attrsFacet,
        JObject? railsFacet,
        IReadOnlyDictionary<string, string> hashes)
    {
        Key = key ?? string.Empty;
        Steward = steward ?? string.Empty;
        Adopts = adopts;
        Seen = seen ?? new Dictionary<string, string>(StringComparer.Ordinal);
        GeometryFacet = geometryFacet ?? throw new ArgumentNullException(nameof(geometryFacet));
        TypeFacet = typeFacet;
        AttrsFacet = attrsFacet;
        RailsFacet = railsFacet;
        Hashes = hashes ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public string Key { get; }

    public string Steward { get; }

    public string? Adopts { get; }

    public IReadOnlyDictionary<string, string> Seen { get; }

    public JObject GeometryFacet { get; }

    public JObject? TypeFacet { get; }

    public JObject? AttrsFacet { get; }

    public JObject? RailsFacet { get; }

    public IReadOnlyDictionary<string, string> Hashes { get; }
}

/// <summary>Parsed flight endpoint inside an <c>assembly</c> element (<c>F:&lt;ordinal&gt;</c>, <c>L:&lt;label&gt;</c>, or <c>D:&lt;height&gt;m</c>).</summary>
public enum AssemblyEndpointKind
{
    FloorOrdinal = 0,
    LandingLabel = 1,
    DeltaHeightMeters = 2,
}

/// <summary>Validated flight endpoint reference for an <c>assembly</c> flight.</summary>
public sealed class AssemblyFlightEndpoint
{
    public AssemblyFlightEndpoint(
        string raw,
        AssemblyEndpointKind kind,
        int? floorOrdinal = null,
        string? landingLabel = null,
        double? deltaHeightMeters = null)
    {
        Raw = raw ?? string.Empty;
        Kind = kind;
        FloorOrdinal = floorOrdinal;
        LandingLabel = landingLabel;
        DeltaHeightMeters = deltaHeightMeters;
    }

    public string Raw { get; }

    public AssemblyEndpointKind Kind { get; }

    public int? FloorOrdinal { get; }

    public string? LandingLabel { get; }

    public double? DeltaHeightMeters { get; }
}

/// <summary>One flight entry keyed by sticky child label inside an <c>assembly</c> element.</summary>
public sealed class ProjectedAssemblyFlight
{
    public ProjectedAssemblyFlight(
        string label,
        ProjectedPoint3D start,
        ProjectedPoint3D end,
        double widthMeters,
        double treadMeters,
        double riserMeters,
        AssemblyFlightEndpoint from,
        AssemblyFlightEndpoint to,
        bool railLeftOn,
        bool railRightOn)
    {
        Label = label ?? string.Empty;
        Start = start;
        End = end;
        WidthMeters = widthMeters;
        TreadMeters = treadMeters;
        RiserMeters = riserMeters;
        From = from ?? throw new ArgumentNullException(nameof(from));
        To = to ?? throw new ArgumentNullException(nameof(to));
        RailLeftOn = railLeftOn;
        RailRightOn = railRightOn;
    }

    public string Label { get; }

    public ProjectedPoint3D Start { get; }

    public ProjectedPoint3D End { get; }

    public double WidthMeters { get; }

    public double TreadMeters { get; }

    public double RiserMeters { get; }

    public AssemblyFlightEndpoint From { get; }

    public AssemblyFlightEndpoint To { get; }

    public bool RailLeftOn { get; }

    public bool RailRightOn { get; }
}

/// <summary>One landing entry keyed by sticky child label inside an <c>assembly</c> element.</summary>
public sealed class ProjectedAssemblyLanding
{
    public ProjectedAssemblyLanding(
        string label,
        IReadOnlyList<ProjectedPoint3D> ring,
        string branchFloor)
    {
        Label = label ?? string.Empty;
        Ring = ring ?? Array.Empty<ProjectedPoint3D>();
        BranchFloor = branchFloor ?? string.Empty;
    }

    public string Label { get; }

    public IReadOnlyList<ProjectedPoint3D> Ring { get; }

    public string BranchFloor { get; }
}

/// <summary>Base class for all 12 validated projected Handover v2 element kinds.</summary>
public abstract class ProjectedHandoverElement
{
    protected ProjectedHandoverElement(
        string id,
        string kind,
        string level,
        ProjectedHandoverSync sync)
    {
        Id = id ?? string.Empty;
        Kind = kind ?? string.Empty;
        Level = level ?? string.Empty;
        Sync = sync ?? throw new ArgumentNullException(nameof(sync));
    }

    /// <summary>Diagnostic provenance ID (sticky identity is always <see cref="SyncKey"/>).</summary>
    public string Id { get; }

    public string Kind { get; }

    public string Level { get; }

    public ProjectedHandoverSync Sync { get; }

    public string SyncKey => Sync.Key;
}

/// <summary>Shell kind 1: <c>level</c> (<c>steward: "revit"</c>, absolute T.P. elevation in metres).</summary>
public sealed class ProjectedLevelElement : ProjectedHandoverElement
{
    public ProjectedLevelElement(string id, string level, ProjectedHandoverSync sync, double elevationMeters)
        : base(id, "level", level, sync)
    {
        ElevationMeters = elevationMeters;
    }

    public double ElevationMeters { get; }
}

/// <summary>Shell kind 2: <c>wall</c>.</summary>
public sealed class ProjectedWallElement : ProjectedHandoverElement
{
    public ProjectedWallElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        ProjectedPoint3D start,
        ProjectedPoint3D end,
        double heightMeters,
        double thicknessMeters,
        string wallClass,
        string wallType)
        : base(id, "wall", level, sync)
    {
        Start = start;
        End = end;
        HeightMeters = heightMeters;
        ThicknessMeters = thicknessMeters;
        WallClass = wallClass ?? string.Empty;
        WallType = wallType ?? string.Empty;
    }

    public ProjectedPoint3D Start { get; }

    public ProjectedPoint3D End { get; }

    public double HeightMeters { get; }

    public double ThicknessMeters { get; }

    public string WallClass { get; }

    public string WallType { get; }
}

/// <summary>Shell kind 3: <c>slab</c> (flat floor slab or sloped ramp).</summary>
public sealed class ProjectedSlabElement : ProjectedHandoverElement
{
    public ProjectedSlabElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        IReadOnlyList<ProjectedPoint3D> ring,
        double thicknessMeters,
        string floorType,
        string? role)
        : base(id, "slab", level, sync)
    {
        Ring = ring ?? Array.Empty<ProjectedPoint3D>();
        ThicknessMeters = thicknessMeters;
        FloorType = floorType ?? string.Empty;
        Role = role;
    }

    public IReadOnlyList<ProjectedPoint3D> Ring { get; }

    public double ThicknessMeters { get; }

    public string FloorType { get; }

    public string? Role { get; }

    public bool IsRamp => string.Equals(Role, "ramp", StringComparison.Ordinal);
}

/// <summary>Shell kind 4: <c>opening</c> (wall-hosted or freestanding).</summary>
public sealed class ProjectedOpeningElement : ProjectedHandoverElement
{
    public ProjectedOpeningElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        ProjectedPoint3D point,
        double widthMeters,
        double heightMeters,
        string doorKind,
        string family,
        string hostWallKey,
        bool freestanding)
        : base(id, "opening", level, sync)
    {
        Point = point;
        WidthMeters = widthMeters;
        HeightMeters = heightMeters;
        DoorKind = doorKind ?? string.Empty;
        Family = family ?? string.Empty;
        HostWallKey = hostWallKey ?? string.Empty;
        Freestanding = freestanding;
    }

    public ProjectedPoint3D Point { get; }

    public double WidthMeters { get; }

    public double HeightMeters { get; }

    public string DoorKind { get; }

    public string Family { get; }

    public string HostWallKey { get; }

    public bool Freestanding { get; }
}

/// <summary>Shell kind 5: <c>gate</c> (ticket gate bank).</summary>
public sealed class ProjectedGateElement : ProjectedHandoverElement
{
    public ProjectedGateElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        ProjectedPoint3D start,
        ProjectedPoint3D end,
        double depthMeters,
        double heightMeters,
        string family,
        uint lanes,
        string icPads,
        string paidSide,
        bool symmetric)
        : base(id, "gate", level, sync)
    {
        Start = start;
        End = end;
        DepthMeters = depthMeters;
        HeightMeters = heightMeters;
        Family = family ?? string.Empty;
        Lanes = lanes;
        IcPads = icPads ?? string.Empty;
        PaidSide = paidSide ?? string.Empty;
        Symmetric = symmetric;
    }

    public ProjectedPoint3D Start { get; }

    public ProjectedPoint3D End { get; }

    public double DepthMeters { get; }

    public double HeightMeters { get; }

    public string Family { get; }

    public uint Lanes { get; }

    public string IcPads { get; }

    public string PaidSide { get; }

    public bool Symmetric { get; }
}

/// <summary>Shell kind 6: <c>locker</c> (coin locker bank).</summary>
public sealed class ProjectedLockerElement : ProjectedHandoverElement
{
    public ProjectedLockerElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        ProjectedPoint3D start,
        ProjectedPoint3D end,
        double depthMeters,
        double heightMeters,
        string family,
        uint cols,
        IReadOnlyList<uint> tierSeamsMm,
        string classifiedBy,
        string source)
        : base(id, "locker", level, sync)
    {
        Start = start;
        End = end;
        DepthMeters = depthMeters;
        HeightMeters = heightMeters;
        Family = family ?? string.Empty;
        Cols = cols;
        TierSeamsMm = tierSeamsMm ?? Array.Empty<uint>();
        ClassifiedBy = classifiedBy ?? string.Empty;
        Source = source ?? string.Empty;
    }

    public ProjectedPoint3D Start { get; }

    public ProjectedPoint3D End { get; }

    public double DepthMeters { get; }

    public double HeightMeters { get; }

    public string Family { get; }

    public uint Cols { get; }

    public IReadOnlyList<uint> TierSeamsMm { get; }

    public string ClassifiedBy { get; }

    public string Source { get; }
}

/// <summary>Shell kind 7: <c>track</c> (railway track centerline + gauge).</summary>
public sealed class ProjectedTrackElement : ProjectedHandoverElement
{
    public ProjectedTrackElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        IReadOnlyList<ProjectedPoint3D> path,
        double gaugeMeters,
        string family)
        : base(id, "track", level, sync)
    {
        Path = path ?? Array.Empty<ProjectedPoint3D>();
        GaugeMeters = gaugeMeters;
        Family = family ?? string.Empty;
    }

    public IReadOnlyList<ProjectedPoint3D> Path { get; }

    public double GaugeMeters { get; }

    public string Family { get; }
}

/// <summary>Shell kind 8: <c>tactile</c> (platform tactile warning strip).</summary>
public sealed class ProjectedTactileElement : ProjectedHandoverElement
{
    public ProjectedTactileElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        ProjectedPoint3D start,
        ProjectedPoint3D end,
        double widthMeters,
        string finish,
        string facesTrackKey)
        : base(id, "tactile", level, sync)
    {
        Start = start;
        End = end;
        WidthMeters = widthMeters;
        Finish = finish ?? string.Empty;
        FacesTrackKey = facesTrackKey ?? string.Empty;
    }

    public ProjectedPoint3D Start { get; }

    public ProjectedPoint3D End { get; }

    public double WidthMeters { get; }

    public string Finish { get; }

    public string FacesTrackKey { get; }
}

/// <summary>Vertical kind 9: <c>assembly</c> (stair assembly with nested sticky-labeled flights, landings, and rails).</summary>
public sealed class ProjectedAssemblyElement : ProjectedHandoverElement
{
    public ProjectedAssemblyElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        string stairsType,
        IReadOnlyDictionary<string, ProjectedAssemblyFlight> flights,
        IReadOnlyDictionary<string, ProjectedAssemblyLanding> landings)
        : base(id, "assembly", level, sync)
    {
        StairsType = stairsType ?? string.Empty;
        Flights = flights ?? new Dictionary<string, ProjectedAssemblyFlight>(StringComparer.Ordinal);
        Landings = landings ?? new Dictionary<string, ProjectedAssemblyLanding>(StringComparer.Ordinal);
    }

    public string StairsType { get; }

    public IReadOnlyDictionary<string, ProjectedAssemblyFlight> Flights { get; }

    public IReadOnlyDictionary<string, ProjectedAssemblyLanding> Landings { get; }
}

/// <summary>Vertical kind 10: <c>escalator</c> (both <c>KNZ_CIRC_Escalator</c> and <c>KNZ_CIRC_MovingWalkway</c>).</summary>
public sealed class ProjectedEscalatorElement : ProjectedHandoverElement
{
    public ProjectedEscalatorElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        ProjectedPoint3D start,
        ProjectedPoint3D end,
        double widthMeters,
        string family,
        string direction,
        string upperLevel,
        double? upperBridgeSMeters)
        : base(id, "escalator", level, sync)
    {
        Start = start;
        End = end;
        WidthMeters = widthMeters;
        Family = family ?? string.Empty;
        Direction = direction ?? string.Empty;
        UpperLevel = upperLevel ?? string.Empty;
        UpperBridgeSMeters = upperBridgeSMeters;
    }

    public ProjectedPoint3D Start { get; }

    public ProjectedPoint3D End { get; }

    public double WidthMeters { get; }

    public string Family { get; }

    public string Direction { get; }

    public string UpperLevel { get; }

    public double? UpperBridgeSMeters { get; }

    public bool IsMovingWalkway =>
        string.Equals(Family, ProjectedHandoverV2Contract.MovingWalkwayFamilyName, StringComparison.Ordinal);
}

/// <summary>Vertical kind 11: <c>shaft</c> (elevator shaft).</summary>
public sealed class ProjectedShaftElement : ProjectedHandoverElement
{
    public ProjectedShaftElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        IReadOnlyList<ProjectedPoint3D> ring,
        double heightMeters,
        string enclosure,
        bool glass,
        string door,
        IReadOnlyList<string> stops,
        string doorFacing,
        IReadOnlyDictionary<string, string> stopDoors)
        : base(id, "shaft", level, sync)
    {
        Ring = ring ?? Array.Empty<ProjectedPoint3D>();
        HeightMeters = heightMeters;
        Enclosure = enclosure ?? string.Empty;
        Glass = glass;
        Door = door ?? string.Empty;
        Stops = stops ?? Array.Empty<string>();
        DoorFacing = doorFacing ?? string.Empty;
        StopDoors = stopDoors ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public IReadOnlyList<ProjectedPoint3D> Ring { get; }

    public double HeightMeters { get; }

    public string Enclosure { get; }

    public bool Glass { get; }

    public string Door { get; }

    public IReadOnlyList<string> Stops { get; }

    public string DoorFacing { get; }

    public IReadOnlyDictionary<string, string> StopDoors { get; }
}

/// <summary>Vertical kind 12: <c>void</c> (floor slab opening cutout).</summary>
public sealed class ProjectedVoidElement : ProjectedHandoverElement
{
    public ProjectedVoidElement(
        string id,
        string level,
        ProjectedHandoverSync sync,
        IReadOnlyList<ProjectedPoint3D> ring,
        string reason)
        : base(id, "void", level, sync)
    {
        Ring = ring ?? Array.Empty<ProjectedPoint3D>();
        Reason = reason ?? string.Empty;
    }

    public IReadOnlyList<ProjectedPoint3D> Ring { get; }

    public string Reason { get; }
}

/// <summary>
/// Fully validated projected Handover v2 document (<c>kanizu.station-shell</c> or
/// <c>kanizu.vertical-circulation</c>, <c>schema_version: 2</c>).
/// </summary>
public sealed class ProjectedHandoverV2Document
{
    public ProjectedHandoverV2Document(
        string schema,
        int schemaVersion,
        string? source,
        string stationName,
        string model,
        string handoverId,
        string? parentHandoverId,
        ulong seq,
        ProjectedHandoverScope scope,
        ProjectedHandoverFrame frame,
        IReadOnlyList<string> suppressed,
        IReadOnlyList<ProjectedHandoverElement> elements,
        string? sourcePath = null)
    {
        Schema = schema ?? string.Empty;
        SchemaVersion = schemaVersion;
        Source = source;
        StationName = stationName ?? string.Empty;
        Model = model ?? string.Empty;
        HandoverId = handoverId ?? string.Empty;
        ParentHandoverId = parentHandoverId;
        Seq = seq;
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        Suppressed = suppressed ?? Array.Empty<string>();
        Elements = elements ?? Array.Empty<ProjectedHandoverElement>();
        SourcePath = sourcePath;

        List<ProjectedLevelElement> levels = new();
        List<ProjectedWallElement> walls = new();
        List<ProjectedSlabElement> slabs = new();
        List<ProjectedOpeningElement> openings = new();
        List<ProjectedGateElement> gates = new();
        List<ProjectedLockerElement> lockers = new();
        List<ProjectedTrackElement> tracks = new();
        List<ProjectedTactileElement> tactiles = new();
        List<ProjectedAssemblyElement> assemblies = new();
        List<ProjectedEscalatorElement> escalators = new();
        List<ProjectedShaftElement> shafts = new();
        List<ProjectedVoidElement> voids = new();
        Dictionary<string, ProjectedHandoverElement> byKey = new(StringComparer.Ordinal);

        for (int i = 0; i < Elements.Count; i++)
        {
            ProjectedHandoverElement el = Elements[i];
            byKey[el.SyncKey] = el;
            switch (el)
            {
                case ProjectedLevelElement lvl:
                    levels.Add(lvl);
                    break;
                case ProjectedWallElement wall:
                    walls.Add(wall);
                    break;
                case ProjectedSlabElement slab:
                    slabs.Add(slab);
                    break;
                case ProjectedOpeningElement opening:
                    openings.Add(opening);
                    break;
                case ProjectedGateElement gate:
                    gates.Add(gate);
                    break;
                case ProjectedLockerElement locker:
                    lockers.Add(locker);
                    break;
                case ProjectedTrackElement track:
                    tracks.Add(track);
                    break;
                case ProjectedTactileElement tactile:
                    tactiles.Add(tactile);
                    break;
                case ProjectedAssemblyElement assembly:
                    assemblies.Add(assembly);
                    break;
                case ProjectedEscalatorElement escalator:
                    escalators.Add(escalator);
                    break;
                case ProjectedShaftElement shaft:
                    shafts.Add(shaft);
                    break;
                case ProjectedVoidElement voidEl:
                    voids.Add(voidEl);
                    break;
            }
        }

        Levels = Array.AsReadOnly(levels.ToArray());
        Walls = Array.AsReadOnly(walls.ToArray());
        Slabs = Array.AsReadOnly(slabs.ToArray());
        Openings = Array.AsReadOnly(openings.ToArray());
        Gates = Array.AsReadOnly(gates.ToArray());
        Lockers = Array.AsReadOnly(lockers.ToArray());
        Tracks = Array.AsReadOnly(tracks.ToArray());
        Tactiles = Array.AsReadOnly(tactiles.ToArray());
        Assemblies = Array.AsReadOnly(assemblies.ToArray());
        Escalators = Array.AsReadOnly(escalators.ToArray());
        Shafts = Array.AsReadOnly(shafts.ToArray());
        Voids = Array.AsReadOnly(voids.ToArray());
        ElementsBySyncKey = byKey;
    }

    public string Schema { get; }

    public int SchemaVersion { get; }

    /// <summary>Optional incoming source tag (not required on Rust-generated documents).</summary>
    public string? Source { get; }

    public string StationName { get; }

    public string Model { get; }

    public string HandoverId { get; }

    public string? ParentHandoverId { get; }

    public ulong Seq { get; }

    public ProjectedHandoverScope Scope { get; }

    public ProjectedHandoverFrame Frame { get; }

    public IReadOnlyList<string> Suppressed { get; }

    public IReadOnlyList<ProjectedHandoverElement> Elements { get; }

    public string? SourcePath { get; }

    public IReadOnlyList<ProjectedLevelElement> Levels { get; }

    public IReadOnlyList<ProjectedWallElement> Walls { get; }

    public IReadOnlyList<ProjectedSlabElement> Slabs { get; }

    public IReadOnlyList<ProjectedOpeningElement> Openings { get; }

    public IReadOnlyList<ProjectedGateElement> Gates { get; }

    public IReadOnlyList<ProjectedLockerElement> Lockers { get; }

    public IReadOnlyList<ProjectedTrackElement> Tracks { get; }

    public IReadOnlyList<ProjectedTactileElement> Tactiles { get; }

    public IReadOnlyList<ProjectedAssemblyElement> Assemblies { get; }

    public IReadOnlyList<ProjectedEscalatorElement> Escalators { get; }

    public IReadOnlyList<ProjectedShaftElement> Shafts { get; }

    public IReadOnlyList<ProjectedVoidElement> Voids { get; }

    public IReadOnlyDictionary<string, ProjectedHandoverElement> ElementsBySyncKey { get; }

    public bool IsStationShell =>
        string.Equals(Schema, ProjectedHandoverV2Contract.StationShellSchema, StringComparison.Ordinal);

    public bool IsVerticalCirculation =>
        string.Equals(Schema, ProjectedHandoverV2Contract.VerticalCirculationSchema, StringComparison.Ordinal);
}
