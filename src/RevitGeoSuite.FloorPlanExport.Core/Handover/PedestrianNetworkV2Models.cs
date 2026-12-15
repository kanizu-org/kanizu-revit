using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace RevitGeoSuite.FloorPlanExport.Core.Handover;

/// <summary>Wire contract constants for forward Pedestrian Network v2 documents (<c>kanizu.pedestrian-network</c>).</summary>
public static class PedestrianNetworkV2Contract
{
    public const string Schema = "kanizu.pedestrian-network";
    public const int SupportedSchemaVersion = ProjectedHandoverV2Contract.SupportedSchemaVersion;

    /// <summary>Canonical sorted element kinds owned by <c>kanizu.pedestrian-network</c> v2.</summary>
    public static readonly IReadOnlyList<string> ScopeKinds = Array.AsReadOnly(new[]
    {
        "edge",
        "level",
        "node",
    });

    /// <summary>
    /// Kinds the Rust writer emits in <c>suppressed</c> (<c>is_network_kind</c> in
    /// <c>kanizu-core/src/revit/sync/network_v2.rs</c>). Level suppression is owned by <c>kanizu.station-shell</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> SuppressedKinds = Array.AsReadOnly(new[]
    {
        "edge",
        "node",
    });

    public static readonly IReadOnlyList<string> ValidNodeKinds = Array.AsReadOnly(new[]
    {
        "walk",
        "connector_portal",
        "landing_hub",
    });

    public static readonly IReadOnlyList<string> ValidConnectorKinds = Array.AsReadOnly(new[]
    {
        "walk",
        "elevator",
        "escalator",
        "stairs",
        "ramp",
        "movingwalkway",
    });
}

/// <summary>Semantic role of a node in <c>kanizu.pedestrian-network</c> v2.</summary>
public enum PedestrianNetworkV2NodeKind
{
    Walk = 0,
    ConnectorPortal = 1,
    LandingHub = 2,
}

/// <summary>Connector classification of an edge in <c>kanizu.pedestrian-network</c> v2.</summary>
public enum PedestrianNetworkV2ConnectorKind
{
    Walk = 0,
    Elevator = 1,
    Escalator = 2,
    Stairs = 3,
    Ramp = 4,
    MovingWalkway = 5,
}

/// <summary>Station reference origin shared by <c>kanizu.pedestrian-network</c> v2 documents.</summary>
public sealed class PedestrianNetworkV2Origin
{
    public PedestrianNetworkV2Origin(
        double wgs84Longitude,
        double wgs84Latitude,
        double gridEastingMeters,
        double gridNorthingMeters,
        double elevationTpMeters)
    {
        Wgs84Longitude = wgs84Longitude;
        Wgs84Latitude = wgs84Latitude;
        GridEastingMeters = gridEastingMeters;
        GridNorthingMeters = gridNorthingMeters;
        ElevationTpMeters = elevationTpMeters;
    }

    public double Wgs84Longitude { get; }

    public double Wgs84Latitude { get; }

    public double GridEastingMeters { get; }

    public double GridNorthingMeters { get; }

    public double ElevationTpMeters { get; }
}

/// <summary>One validated level datum in a <c>kanizu.pedestrian-network</c> v2 document.</summary>
public sealed class PedestrianNetworkV2Level
{
    public PedestrianNetworkV2Level(
        string levelId,
        string name,
        string buildingKey,
        long floorOrdinal,
        double elevationMeters,
        string syncKey,
        string? adopts,
        ProjectedHandoverSync sync)
    {
        LevelId = levelId ?? string.Empty;
        Name = name ?? string.Empty;
        BuildingKey = buildingKey ?? string.Empty;
        FloorOrdinal = floorOrdinal;
        ElevationMeters = elevationMeters;
        SyncKey = syncKey ?? string.Empty;
        Adopts = adopts;
        Sync = sync ?? throw new ArgumentNullException(nameof(sync));
    }

    public string LevelId { get; }

    public string Name { get; }

    public string BuildingKey { get; }

    public long FloorOrdinal { get; }

    public double ElevationMeters { get; }

    public string SyncKey { get; }

    public string? Adopts { get; }

    public ProjectedHandoverSync Sync { get; }
}

/// <summary>One validated node in a <c>kanizu.pedestrian-network</c> v2 document.</summary>
public sealed class PedestrianNetworkV2Node
{
    public PedestrianNetworkV2Node(
        string nodeId,
        string syncKey,
        PedestrianNetworkV2NodeKind kind,
        long floorOrdinal,
        string levelId,
        ProjectedPoint3D at,
        string? poiSymbolId,
        ProjectedHandoverSync sync)
    {
        NodeId = nodeId ?? string.Empty;
        SyncKey = syncKey ?? string.Empty;
        Kind = kind;
        FloorOrdinal = floorOrdinal;
        LevelId = levelId ?? string.Empty;
        At = at;
        PoiSymbolId = poiSymbolId;
        Sync = sync ?? throw new ArgumentNullException(nameof(sync));
    }

    public string NodeId { get; }

    public string SyncKey { get; }

    public PedestrianNetworkV2NodeKind Kind { get; }

    public long FloorOrdinal { get; }

    public string LevelId { get; }

    public ProjectedPoint3D At { get; }

    public string? PoiSymbolId { get; }

    public ProjectedHandoverSync Sync { get; }
}

/// <summary>One validated edge in a <c>kanizu.pedestrian-network</c> v2 document.</summary>
public sealed class PedestrianNetworkV2Edge
{
    public PedestrianNetworkV2Edge(
        ulong edgeId,
        string syncKey,
        string fromSyncKey,
        string fromNodeId,
        string toSyncKey,
        string toNodeId,
        string levelId,
        PedestrianNetworkV2ConnectorKind connector,
        bool oneWay,
        bool stepFree,
        double widthMeters,
        double cost,
        bool pinned,
        string? revitKey,
        IReadOnlyList<ProjectedPoint3D> via,
        IReadOnlyList<string> landingHubs,
        IReadOnlyList<string> blockedBy,
        ProjectedHandoverSync sync)
    {
        EdgeId = edgeId;
        SyncKey = syncKey ?? string.Empty;
        FromSyncKey = fromSyncKey ?? string.Empty;
        FromNodeId = fromNodeId ?? string.Empty;
        ToSyncKey = toSyncKey ?? string.Empty;
        ToNodeId = toNodeId ?? string.Empty;
        LevelId = levelId ?? string.Empty;
        Connector = connector;
        OneWay = oneWay;
        StepFree = stepFree;
        WidthMeters = widthMeters;
        Cost = cost;
        Pinned = pinned;
        RevitKey = revitKey;
        Via = via ?? Array.Empty<ProjectedPoint3D>();
        LandingHubs = landingHubs ?? Array.Empty<string>();
        BlockedBy = blockedBy ?? Array.Empty<string>();
        Sync = sync ?? throw new ArgumentNullException(nameof(sync));
    }

    public ulong EdgeId { get; }

    public string SyncKey { get; }

    public string FromSyncKey { get; }

    public string FromNodeId { get; }

    public string ToSyncKey { get; }

    public string ToNodeId { get; }

    public string LevelId { get; }

    public PedestrianNetworkV2ConnectorKind Connector { get; }

    public bool OneWay { get; }

    public bool StepFree { get; }

    /// <summary>
    /// Wire width in metres. The v2 schema carries no measured-vs-default flag; readers must treat
    /// this as a default unless matched externally to measured geometry.
    /// </summary>
    public double WidthMeters { get; }

    public double Cost { get; }

    public bool Pinned { get; }

    public string? RevitKey { get; }

    public IReadOnlyList<ProjectedPoint3D> Via { get; }

    public IReadOnlyList<string> LandingHubs { get; }

    public IReadOnlyList<string> BlockedBy { get; }

    public ProjectedHandoverSync Sync { get; }
}

/// <summary>Validated read-only <c>kanizu.pedestrian-network</c> v2 document.</summary>
public sealed class PedestrianNetworkV2Document
{
    public PedestrianNetworkV2Document(
        string schema,
        int schemaVersion,
        string stationName,
        string model,
        string handoverId,
        string? parentHandoverId,
        ulong seq,
        ProjectedHandoverScope scope,
        PedestrianNetworkV2Origin origin,
        ProjectedHandoverFrame frame,
        IReadOnlyList<PedestrianNetworkV2Level> levels,
        IReadOnlyList<string> suppressed,
        IReadOnlyList<PedestrianNetworkV2Node> nodes,
        IReadOnlyList<PedestrianNetworkV2Edge> edges,
        string? sourcePath = null)
    {
        Schema = schema ?? string.Empty;
        SchemaVersion = schemaVersion;
        StationName = stationName ?? string.Empty;
        Model = model ?? string.Empty;
        HandoverId = handoverId ?? string.Empty;
        ParentHandoverId = parentHandoverId;
        Seq = seq;
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Origin = origin ?? throw new ArgumentNullException(nameof(origin));
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        Levels = levels ?? Array.Empty<PedestrianNetworkV2Level>();
        Suppressed = suppressed ?? Array.Empty<string>();
        Nodes = nodes ?? Array.Empty<PedestrianNetworkV2Node>();
        Edges = edges ?? Array.Empty<PedestrianNetworkV2Edge>();
        SourcePath = sourcePath;

        Dictionary<string, PedestrianNetworkV2Level> levelsById = new(StringComparer.Ordinal);
        Dictionary<string, PedestrianNetworkV2Level> levelsByKey = new(StringComparer.Ordinal);
        foreach (PedestrianNetworkV2Level level in Levels)
        {
            levelsById[level.LevelId] = level;
            levelsByKey[level.SyncKey] = level;
        }

        Dictionary<string, PedestrianNetworkV2Node> nodesByKey = new(StringComparer.Ordinal);
        foreach (PedestrianNetworkV2Node node in Nodes)
        {
            nodesByKey[node.SyncKey] = node;
        }

        Dictionary<string, PedestrianNetworkV2Edge> edgesByKey = new(StringComparer.Ordinal);
        foreach (PedestrianNetworkV2Edge edge in Edges)
        {
            edgesByKey[edge.SyncKey] = edge;
        }

        LevelsById = new ReadOnlyDictionary<string, PedestrianNetworkV2Level>(levelsById);
        LevelsBySyncKey = new ReadOnlyDictionary<string, PedestrianNetworkV2Level>(levelsByKey);
        NodesBySyncKey = new ReadOnlyDictionary<string, PedestrianNetworkV2Node>(nodesByKey);
        EdgesBySyncKey = new ReadOnlyDictionary<string, PedestrianNetworkV2Edge>(edgesByKey);
    }

    public string Schema { get; }

    public int SchemaVersion { get; }

    public string StationName { get; }

    public string Model { get; }

    public string HandoverId { get; }

    public string? ParentHandoverId { get; }

    public ulong Seq { get; }

    public ProjectedHandoverScope Scope { get; }

    public PedestrianNetworkV2Origin Origin { get; }

    public ProjectedHandoverFrame Frame { get; }

    public IReadOnlyList<PedestrianNetworkV2Level> Levels { get; }

    public IReadOnlyList<string> Suppressed { get; }

    public IReadOnlyList<PedestrianNetworkV2Node> Nodes { get; }

    public IReadOnlyList<PedestrianNetworkV2Edge> Edges { get; }

    public string? SourcePath { get; }

    public IReadOnlyDictionary<string, PedestrianNetworkV2Level> LevelsById { get; }

    public IReadOnlyDictionary<string, PedestrianNetworkV2Level> LevelsBySyncKey { get; }

    public IReadOnlyDictionary<string, PedestrianNetworkV2Node> NodesBySyncKey { get; }

    public IReadOnlyDictionary<string, PedestrianNetworkV2Edge> EdgesBySyncKey { get; }
}

/// <summary>
/// Explicit caller-provided context for read-only review of a <c>kanizu.pedestrian-network</c> v2
/// document. No files are discovered or read automatically from disk.
/// </summary>
public sealed class PedestrianNetworkV2ReviewContext
{
    /// <summary>When set, requires <c>station_name</c> to match (trimmed, case-insensitive).</summary>
    public string? ExpectedStationName { get; set; }

    /// <summary>
    /// When set, requires <c>model</c> to match (trimmed, case-insensitive). Empty <c>model</c>
    /// is rejected unless <see cref="AllowUnboundModel"/> is <see langword="true"/>.
    /// </summary>
    public string? ExpectedModelId { get; set; }

    /// <summary>When <see langword="true"/>, allows an empty unbound <c>model</c> even when <see cref="ExpectedModelId"/> is set.</summary>
    public bool AllowUnboundModel { get; set; }

    /// <summary>When set, requires <c>frame.epsg</c> to equal this projected EPSG code.</summary>
    public uint? ExpectedEpsg { get; set; }

    /// <summary>
    /// When set, requires any present <c>frame.revit_frame</c> to match this frame guard. Set
    /// <see cref="RequireRevitFrame"/> to also reject documents whose <c>frame.revit_frame</c> is null.
    /// </summary>
    public ProjectedHandoverRevitFrame? ExpectedRevitFrame { get; set; }

    /// <summary>When <see langword="true"/> alongside <see cref="ExpectedRevitFrame"/>, rejects documents with a null <c>frame.revit_frame</c>.</summary>
    public bool RequireRevitFrame { get; set; }

    /// <summary>When set, requires <c>seq</c> to be strictly greater than this previously observed sequence number.</summary>
    public ulong? PreviousSeq { get; set; }

    /// <summary>When set, requires <c>parent_handover_id</c> to equal this exact handover id.</summary>
    public string? ExpectedParentHandoverId { get; set; }

    /// <summary>Optional explicitly supplied sibling <c>kanizu.station-shell</c> v2 document from the same export bundle.</summary>
    public ProjectedHandoverV2Document? SiblingShell { get; set; }

    /// <summary>Optional explicitly supplied sibling <c>kanizu.vertical-circulation</c> v2 document from the same export bundle.</summary>
    public ProjectedHandoverV2Document? SiblingVertical { get; set; }
}

/// <summary>Per-level read-only review breakdown of a <c>kanizu.pedestrian-network</c> v2 document.</summary>
public sealed class PedestrianNetworkV2LevelSummary
{
    public PedestrianNetworkV2LevelSummary(
        string levelId,
        string name,
        string buildingKey,
        long floorOrdinal,
        double elevationMeters,
        string syncKey,
        string? adopts,
        int nodeCount,
        int edgeCount,
        int landingHubCount,
        int blockedEdgeCount,
        bool isNetworkOnlyLevel)
    {
        LevelId = levelId ?? string.Empty;
        Name = name ?? string.Empty;
        BuildingKey = buildingKey ?? string.Empty;
        FloorOrdinal = floorOrdinal;
        ElevationMeters = elevationMeters;
        SyncKey = syncKey ?? string.Empty;
        Adopts = adopts;
        NodeCount = nodeCount;
        EdgeCount = edgeCount;
        LandingHubCount = landingHubCount;
        BlockedEdgeCount = blockedEdgeCount;
        IsNetworkOnlyLevel = isNetworkOnlyLevel;
    }

    public string LevelId { get; }

    public string Name { get; }

    public string BuildingKey { get; }

    public long FloorOrdinal { get; }

    public double ElevationMeters { get; }

    public string SyncKey { get; }

    public string? Adopts { get; }

    public int NodeCount { get; }

    public int EdgeCount { get; }

    public int LandingHubCount { get; }

    public int BlockedEdgeCount { get; }

    /// <summary>True when a sibling <c>kanizu.station-shell</c> v2 document was provided and does not contain this level.</summary>
    public bool IsNetworkOnlyLevel { get; }
}

/// <summary>Read-only review finding for one blocked edge in a <c>kanizu.pedestrian-network</c> v2 document.</summary>
public sealed class PedestrianNetworkV2BlockedEdgeFinding
{
    public PedestrianNetworkV2BlockedEdgeFinding(
        ulong edgeId,
        string syncKey,
        string levelId,
        PedestrianNetworkV2ConnectorKind connector,
        string fromSyncKey,
        string toSyncKey,
        IReadOnlyList<string> blockedBy,
        IReadOnlyList<string> resolvedSiblingBlockerKeys,
        IReadOnlyList<string> unresolvedOrFeatureIdBlockers)
    {
        EdgeId = edgeId;
        SyncKey = syncKey ?? string.Empty;
        LevelId = levelId ?? string.Empty;
        Connector = connector;
        FromSyncKey = fromSyncKey ?? string.Empty;
        ToSyncKey = toSyncKey ?? string.Empty;
        BlockedBy = blockedBy ?? Array.Empty<string>();
        ResolvedSiblingBlockerKeys = resolvedSiblingBlockerKeys ?? Array.Empty<string>();
        UnresolvedOrFeatureIdBlockers = unresolvedOrFeatureIdBlockers ?? Array.Empty<string>();
    }

    public ulong EdgeId { get; }

    public string SyncKey { get; }

    public string LevelId { get; }

    public PedestrianNetworkV2ConnectorKind Connector { get; }

    public string FromSyncKey { get; }

    public string ToSyncKey { get; }

    public IReadOnlyList<string> BlockedBy { get; }

    public IReadOnlyList<string> ResolvedSiblingBlockerKeys { get; }

    public IReadOnlyList<string> UnresolvedOrFeatureIdBlockers { get; }
}

/// <summary>
/// Immutable read-only review summary produced from a validated <c>kanizu.pedestrian-network</c> v2
/// document. Never infers deletions, writes to Revit, or mutates sync state.
/// </summary>
public sealed class PedestrianNetworkV2ReviewSummary
{
    public PedestrianNetworkV2ReviewSummary(
        PedestrianNetworkV2Document document,
        IReadOnlyDictionary<PedestrianNetworkV2NodeKind, int> nodeCountsByKind,
        IReadOnlyDictionary<PedestrianNetworkV2ConnectorKind, int> edgeCountsByConnector,
        int crossFloorEdgeCount,
        int oneWayEdgeCount,
        int stepFreeEdgeCount,
        int pinnedEdgeCount,
        int revitKeyedEdgeCount,
        int waypointEdgeCount,
        int totalViaWaypointCount,
        int landingHubTraversalEdgeCount,
        int poiNodeCount,
        IReadOnlyList<PedestrianNetworkV2LevelSummary> levels,
        IReadOnlyList<PedestrianNetworkV2BlockedEdgeFinding> blockedEdges,
        IReadOnlyList<string> networkOnlyLevelIds,
        IReadOnlyList<string> notes)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        NodeCountsByKind = nodeCountsByKind ?? throw new ArgumentNullException(nameof(nodeCountsByKind));
        EdgeCountsByConnector = edgeCountsByConnector ?? throw new ArgumentNullException(nameof(edgeCountsByConnector));
        CrossFloorEdgeCount = crossFloorEdgeCount;
        OneWayEdgeCount = oneWayEdgeCount;
        StepFreeEdgeCount = stepFreeEdgeCount;
        PinnedEdgeCount = pinnedEdgeCount;
        RevitKeyedEdgeCount = revitKeyedEdgeCount;
        WaypointEdgeCount = waypointEdgeCount;
        TotalViaWaypointCount = totalViaWaypointCount;
        LandingHubTraversalEdgeCount = landingHubTraversalEdgeCount;
        PoiNodeCount = poiNodeCount;
        Levels = levels ?? Array.Empty<PedestrianNetworkV2LevelSummary>();
        BlockedEdges = blockedEdges ?? Array.Empty<PedestrianNetworkV2BlockedEdgeFinding>();
        NetworkOnlyLevelIds = networkOnlyLevelIds ?? Array.Empty<string>();
        Notes = notes ?? Array.Empty<string>();
    }

    public PedestrianNetworkV2Document Document { get; }

    /// <summary>Always <see langword="true"/>: forward pedestrian network v2 consumption is strictly read-only review.</summary>
    public bool IsReadOnly => true;

    /// <summary>Always <c>0</c>: neither <c>scope.complete</c> nor <c>suppressed</c> ever authorizes inferred deletions.</summary>
    public int InferredDeletionCount => 0;

    public string StationName => Document.StationName;

    public string Model => Document.Model;

    public string HandoverId => Document.HandoverId;

    public string? ParentHandoverId => Document.ParentHandoverId;

    public ulong Seq => Document.Seq;

    public uint Epsg => Document.Frame.Epsg;

    public bool ScopeComplete => Document.Scope.Complete;

    public IReadOnlyList<string> ScopeKinds => Document.Scope.Kinds;

    public int LevelCount => Document.Levels.Count;

    public int NodeCount => Document.Nodes.Count;

    public int EdgeCount => Document.Edges.Count;

    public int SuppressedCount => Document.Suppressed.Count;

    public IReadOnlyList<string> SuppressedKeysNotDeleted => Document.Suppressed;

    public IReadOnlyDictionary<PedestrianNetworkV2NodeKind, int> NodeCountsByKind { get; }

    public IReadOnlyDictionary<PedestrianNetworkV2ConnectorKind, int> EdgeCountsByConnector { get; }

    public int CrossFloorEdgeCount { get; }

    public int OneWayEdgeCount { get; }

    public int StepFreeEdgeCount { get; }

    public int PinnedEdgeCount { get; }

    public int RevitKeyedEdgeCount { get; }

    public int WaypointEdgeCount { get; }

    public int TotalViaWaypointCount { get; }

    public int LandingHubTraversalEdgeCount { get; }

    public int BlockedEdgeCount => BlockedEdges.Count;

    public int PoiNodeCount { get; }

    public IReadOnlyList<PedestrianNetworkV2LevelSummary> Levels { get; }

    public IReadOnlyList<PedestrianNetworkV2BlockedEdgeFinding> BlockedEdges { get; }

    public IReadOnlyList<string> NetworkOnlyLevelIds { get; }

    public IReadOnlyList<string> Notes { get; }
}
