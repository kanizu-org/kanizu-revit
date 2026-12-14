using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

namespace RevitGeoSuite.FloorPlanExport.Core.ShellImport;

/// <summary>Configuration knobs for <see cref="ShellImportPlanner"/>.</summary>
public sealed class ShellImportPlanOptions
{
    public const string DefaultPerimeterWallTypeName = "KNZ_Wall_Perimeter_250";
    public const string DefaultPartitionWallTypeName = "KNZ_Wall_Partition_150";
    public const string DefaultGuardWallTypeName = "KNZ_Wall_GlassGuard_1100";

    public const string DefaultDoorSwingFamilyName = StarterKitCatalogSelector.DoorSwingId;
    public const string DefaultDoorSlideFamilyName = StarterKitCatalogSelector.DoorSlideId;
    public const string DefaultDoorAutoFamilyName = StarterKitCatalogSelector.DoorAutoId;
    public const string DefaultShutterFamilyName = StarterKitCatalogSelector.ShutterId;
    public const string DefaultOpeningFamilyName = StarterKitCatalogSelector.OpeningId;
    public const string DefaultTicketGateFamilyName = StarterKitCatalogSelector.TicketGateBankId;

    /// <summary>Minimum Revit wall length accepted before skipping degenerate micro-segments (metres).</summary>
    public double MinWallLengthMeters { get; set; } = 0.05d;

    /// <summary>Minimum unconnected Revit wall height clamped safely (metres).</summary>
    public double MinWallHeightMeters { get; set; } = 0.30d;

    /// <summary>Minimum cuttable opening width (metres).</summary>
    public double MinOpeningWidthMeters { get; set; } = 0.20d;

    /// <summary>Minimum cuttable opening height (metres).</summary>
    public double MinOpeningHeightMeters { get; set; } = 0.30d;

    /// <summary>
    /// Total margin reserved inside a host wall (<c>openingWidth &lt;= hostWallLength - MinOpeningHostMarginMeters</c>,
    /// split evenly across both wall ends) so Revit never throws a "Cannot cut host wall" exception.
    /// </summary>
    public double MinOpeningHostMarginMeters { get; set; } = 0.10d;

    /// <summary>Maximum elevation delta when matching Kanizu levels to Revit levels by elevation (metres).</summary>
    public double LevelElevationToleranceMeters { get; set; } = VerticalImportLevelMatcher.DefaultElevationToleranceMeters;

    public string PerimeterWallTypeName { get; set; } = DefaultPerimeterWallTypeName;

    public string PartitionWallTypeName { get; set; } = DefaultPartitionWallTypeName;

    public string GuardWallTypeName { get; set; } = DefaultGuardWallTypeName;

    public long? PerimeterWallTypeId { get; set; }

    public long? PartitionWallTypeId { get; set; }

    public long? GuardWallTypeId { get; set; }

    /// <summary>Fallback Basic WallType name when the preferred Starter Kit wall type is absent.</summary>
    public string FallbackBasicWallTypeName { get; set; } = string.Empty;

    /// <summary>Fallback Basic WallType ElementId when the preferred Starter Kit wall type is absent.</summary>
    public long? FallbackBasicWallTypeId { get; set; }

    public string DoorSwingFamilyName { get; set; } = DefaultDoorSwingFamilyName;

    public string DoorSlideFamilyName { get; set; } = DefaultDoorSlideFamilyName;

    public string DoorAutoFamilyName { get; set; } = DefaultDoorAutoFamilyName;

    public string ShutterFamilyName { get; set; } = DefaultShutterFamilyName;

    public string OpeningFamilyName { get; set; } = DefaultOpeningFamilyName;

    public string TicketGateFamilyName { get; set; } = DefaultTicketGateFamilyName;

    /// <summary>
    /// When false, plans ticket-gate banks as <see cref="TicketGateBuildMode.FallbackDirectShape"/> so preview
    /// accurately surfaces the fallback when <c>KNZ_FIX_TicketGateBank</c> is not loaded in the Revit document.
    /// </summary>
    public bool TicketGateFamilyAvailable { get; set; } = true;

    public bool IncludePerimeterWalls { get; set; } = true;

    public bool IncludePartitionWalls { get; set; } = true;

    public bool IncludeGuardWalls { get; set; } = true;

    public bool IncludeOpenings { get; set; } = true;

    public bool IncludeTicketGates { get; set; } = true;

    /// <summary>When true, existing linked elements whose geometry or metadata changed are marked <see cref="ShellImportElementAction.Update"/>.</summary>
    public bool UpdateExistingOnChange { get; set; } = true;

    /// <summary>Optional user overrides mapping Kanizu <c>level_id</c> to Revit <c>Level.Id</c>.</summary>
    public IReadOnlyDictionary<string, long>? LevelOverridesByKanizuId { get; set; }

    /// <summary>
    /// Optional live-document existence verifier for linked Revit <c>Element.UniqueId</c> values.
    /// When supplied, any linked entry whose <c>ElementUniqueId</c> is blank or no longer exists in the
    /// active Revit document is planned as <see cref="ShellImportElementAction.Create"/> rather than
    /// <see cref="ShellImportElementAction.SkipExisting"/>.
    /// </summary>
    public Func<string, bool>? ElementExistsByUniqueId { get; set; }
}

public enum ShellImportElementAction
{
    Create = 0,
    Update = 1,
    SkipExisting = 2,
    SkipUnmatchedLevel = 3,
    SkipUnhosted = 4,
    SkipInvalid = 5,
    SkipDisabled = 6,
}

public enum WallBuildMode
{
    /// <summary>Built with native Revit <c>Wall.Create</c> using a Basic <c>WallType</c>.</summary>
    NativeBasicWall = 0,

    /// <summary>Cannot be placed (unmatched level, disabled wall class, or degenerate length).</summary>
    Skipped = 1,
}

public enum OpeningBuildMode
{
    /// <summary>Built as a wall-hosted <c>OST_Doors</c> <c>FamilyInstance</c> (<c>KNZ_OPEN_*</c>) cutting its host wall.</summary>
    HostedDoorFamily = 0,

    /// <summary>Freestanding or missing-host opening (e.g. unhosted <c>pedestrian.transit</c> threshold) skipped safely with warning.</summary>
    UnhostedOpening = 1,

    /// <summary>Cannot be placed (host wall too short, unmatched level, or disabled).</summary>
    Skipped = 2,
}

public enum TicketGateBuildMode
{
    /// <summary>Built as a Starter Kit <c>KNZ_FIX_TicketGateBank</c> <c>FamilyInstance</c>.</summary>
    FamilyInstance = 0,

    /// <summary>Built as a <c>DirectShape</c> (<c>OST_SpecialityEquipment</c>) prism when <c>KNZ_FIX_TicketGateBank</c> is unavailable.</summary>
    FallbackDirectShape = 1,

    /// <summary>Cannot be placed (unmatched level, invalid geometry, or disabled).</summary>
    Skipped = 2,
}

/// <summary>Structured warning with a stable localization key for the Web UI.</summary>
public sealed class ShellImportWarning
{
    public ShellImportWarning(
        string code,
        string localizationKey,
        string itemId,
        VerticalImportWarningSeverity severity,
        string message)
    {
        Code = code ?? string.Empty;
        LocalizationKey = localizationKey ?? string.Empty;
        ItemId = itemId ?? string.Empty;
        Severity = severity;
        Message = message ?? string.Empty;
    }

    public string Code { get; }

    public string LocalizationKey { get; }

    public string ItemId { get; }

    public VerticalImportWarningSeverity Severity { get; }

    public string Message { get; }
}

/// <summary>Round-trip Kanizu GIS identity and shared-parameter values carried on every planned shell element.</summary>
public sealed class ShellImportMetadata
{
    public ShellImportMetadata(
        string canonicalSourceId,
        string gisId,
        string gisRevitKey,
        IReadOnlyList<string> sourceIds,
        IReadOnlyList<string> sourceRevitKeys,
        string name,
        string buildingKey,
        string levelId,
        string gisOpeningCategory,
        string gisDoor,
        string gisAccessCon,
        string gisKind,
        string gisCategory,
        string gisFixtureType,
        string contentHash)
    {
        CanonicalSourceId = canonicalSourceId ?? string.Empty;
        GisId = gisId ?? string.Empty;
        GisRevitKey = gisRevitKey ?? string.Empty;
        SourceIds = sourceIds ?? Array.Empty<string>();
        SourceRevitKeys = sourceRevitKeys ?? Array.Empty<string>();
        Name = name ?? string.Empty;
        BuildingKey = buildingKey ?? string.Empty;
        LevelId = levelId ?? string.Empty;
        GisOpeningCategory = gisOpeningCategory ?? string.Empty;
        GisDoor = gisDoor ?? string.Empty;
        GisAccessCon = gisAccessCon ?? string.Empty;
        GisKind = gisKind ?? string.Empty;
        GisCategory = gisCategory ?? string.Empty;
        GisFixtureType = gisFixtureType ?? string.Empty;
        ContentHash = contentHash ?? string.Empty;
    }

    public string CanonicalSourceId { get; }

    /// <summary>Deterministic value for Revit shared parameter <c>id</c>.</summary>
    public string GisId { get; }

    /// <summary>Deterministic value for Revit shared parameter <c>gis_key</c> / link tracking.</summary>
    public string GisRevitKey { get; }

    public IReadOnlyList<string> SourceIds { get; }

    public IReadOnlyList<string> SourceRevitKeys { get; }

    public string Name { get; }

    public string BuildingKey { get; }

    /// <summary>Round-trip <c>level_id</c> token (matched target level's <c>GisLevelId</c> when set, else Kanizu <c>level_id</c>).</summary>
    public string LevelId { get; }

    /// <summary>Closed-domain <c>gis_opening_category</c> for <c>OST_Doors</c> openings (empty on walls/gates).</summary>
    public string GisOpeningCategory { get; }

    /// <summary>Closed-domain <c>gis_door</c> for <c>OST_Doors</c> openings (empty on walls/gates).</summary>
    public string GisDoor { get; }

    /// <summary>Closed-domain <c>gis_access_con</c> for <c>OST_Doors</c> openings (empty on walls/gates).</summary>
    public string GisAccessCon { get; }

    /// <summary>Closed-domain <c>gis_kind</c> (e.g. <c>ticket_gate</c> on ticket-gate banks).</summary>
    public string GisKind { get; }

    /// <summary>Closed-domain <c>gis_category</c> (e.g. <c>fixture</c> on ticket-gate banks).</summary>
    public string GisCategory { get; }

    /// <summary>Closed-domain <c>gis_fixture_type</c> (e.g. <c>turnstile</c> on ticket-gate banks).</summary>
    public string GisFixtureType { get; }

    /// <summary>Deterministic SHA-256 prefix hash of the planned geometry and metadata for idempotent updates.</summary>
    public string ContentHash { get; }
}

/// <summary>Complete Revit-API-free plan for one native Revit <c>Wall</c>.</summary>
public sealed class WallPlan
{
    public WallPlan(
        string id,
        StationWallClass wallClass,
        WallBuildMode buildMode,
        ShellImportElementAction action,
        string? existingElementUniqueId,
        string kanizuLevelId,
        VerticalImportTargetLevel? targetLevel,
        VerticalImportPoint2D start,
        VerticalImportPoint2D end,
        double lengthMeters,
        double lengthFeet,
        double thicknessMeters,
        double thicknessFeet,
        double heightMeters,
        double heightFeet,
        double baseElevationMeters,
        double topElevationMeters,
        double baseElevationFeet,
        double topElevationFeet,
        bool wasHeightClamped,
        Vec2D directionUnitLocal,
        double yawRadians,
        string preferredWallTypeName,
        long? preferredWallTypeId,
        string fallbackWallTypeName,
        long? fallbackWallTypeId,
        ShellImportMetadata metadata,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        WallClass = wallClass;
        BuildMode = buildMode;
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        KanizuLevelId = kanizuLevelId ?? string.Empty;
        TargetLevel = targetLevel;
        Start = start;
        End = end;
        LengthMeters = lengthMeters;
        LengthFeet = lengthFeet;
        ThicknessMeters = thicknessMeters;
        ThicknessFeet = thicknessFeet;
        HeightMeters = heightMeters;
        HeightFeet = heightFeet;
        BaseElevationMeters = baseElevationMeters;
        TopElevationMeters = topElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        TopElevationFeet = topElevationFeet;
        WasHeightClamped = wasHeightClamped;
        DirectionUnitLocal = directionUnitLocal;
        YawRadians = yawRadians;
        PreferredWallTypeName = preferredWallTypeName ?? string.Empty;
        PreferredWallTypeId = preferredWallTypeId;
        FallbackWallTypeName = fallbackWallTypeName ?? string.Empty;
        FallbackWallTypeId = fallbackWallTypeId;
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string Id { get; }

    public StationWallClass WallClass { get; }

    public WallBuildMode BuildMode { get; }

    public ShellImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public string KanizuLevelId { get; }

    public VerticalImportTargetLevel? TargetLevel { get; }

    public VerticalImportPoint2D Start { get; }

    public VerticalImportPoint2D End { get; }

    public double LengthMeters { get; }

    public double LengthFeet { get; }

    public double ThicknessMeters { get; }

    public double ThicknessFeet { get; }

    public double HeightMeters { get; }

    public double HeightFeet { get; }

    public double BaseElevationMeters { get; }

    public double TopElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double TopElevationFeet { get; }

    public bool WasHeightClamped { get; }

    public Vec2D DirectionUnitLocal { get; }

    public double YawRadians { get; }

    public string PreferredWallTypeName { get; }

    public long? PreferredWallTypeId { get; }

    public string FallbackWallTypeName { get; }

    public long? FallbackWallTypeId { get; }

    public ShellImportMetadata Metadata { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }

    /// <summary>True when this wall will exist in the Revit model (created, updated, or already linked) and can host doors/openings.</summary>
    public bool IsActiveHost =>
        BuildMode == WallBuildMode.NativeBasicWall &&
        (Action == ShellImportElementAction.Create ||
         Action == ShellImportElementAction.Update ||
         Action == ShellImportElementAction.SkipExisting);
}

/// <summary>Complete Revit-API-free plan for one wall-hosted <c>OST_Doors</c> (<c>KNZ_OPEN_*</c>) or unhosted opening.</summary>
public sealed class OpeningPlan
{
    public OpeningPlan(
        string id,
        string name,
        StationOpeningDoorKind doorKind,
        string category,
        OpeningBuildMode buildMode,
        ShellImportElementAction action,
        string? existingElementUniqueId,
        string kanizuLevelId,
        VerticalImportTargetLevel? targetLevel,
        string? hostWallId,
        double? hostWallOffsetMeters,
        VerticalImportPoint2D center,
        VerticalImportPoint2D start,
        VerticalImportPoint2D end,
        double requestedWidthMeters,
        double widthMeters,
        double widthFeet,
        double heightMeters,
        double heightFeet,
        double sillHeightMeters,
        double sillHeightFeet,
        double baseElevationMeters,
        double baseElevationFeet,
        double sillElevationFeet,
        bool wasWidthClamped,
        bool wasOffsetClamped,
        bool wasHeightClamped,
        string familyName,
        IReadOnlyDictionary<string, double> dimensionsMm,
        ShellImportMetadata metadata,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? string.Empty;
        DoorKind = doorKind;
        Category = category ?? string.Empty;
        BuildMode = buildMode;
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        KanizuLevelId = kanizuLevelId ?? string.Empty;
        TargetLevel = targetLevel;
        HostWallId = hostWallId;
        HostWallOffsetMeters = hostWallOffsetMeters;
        Center = center;
        Start = start;
        End = end;
        RequestedWidthMeters = requestedWidthMeters;
        WidthMeters = widthMeters;
        WidthFeet = widthFeet;
        HeightMeters = heightMeters;
        HeightFeet = heightFeet;
        SillHeightMeters = sillHeightMeters;
        SillHeightFeet = sillHeightFeet;
        BaseElevationMeters = baseElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        SillElevationFeet = sillElevationFeet;
        WasWidthClamped = wasWidthClamped;
        WasOffsetClamped = wasOffsetClamped;
        WasHeightClamped = wasHeightClamped;
        FamilyName = familyName ?? string.Empty;
        DimensionsMm = ShellImportDimensionHelper.ToReadOnly(dimensionsMm);
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string Name { get; }

    public StationOpeningDoorKind DoorKind { get; }

    public string Category { get; }

    public OpeningBuildMode BuildMode { get; }

    public ShellImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public string KanizuLevelId { get; }

    public VerticalImportTargetLevel? TargetLevel { get; }

    public string? HostWallId { get; }

    /// <summary>Clamped distance from host wall <c>Start</c> to opening <c>Center</c> along the host wall (metres).</summary>
    public double? HostWallOffsetMeters { get; }

    /// <summary>Placement point lying directly on the host wall centerline when hosted.</summary>
    public VerticalImportPoint2D Center { get; }

    public VerticalImportPoint2D Start { get; }

    public VerticalImportPoint2D End { get; }

    public double RequestedWidthMeters { get; }

    public double WidthMeters { get; }

    public double WidthFeet { get; }

    public double HeightMeters { get; }

    public double HeightFeet { get; }

    public double SillHeightMeters { get; }

    public double SillHeightFeet { get; }

    public double BaseElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double SillElevationFeet { get; }

    public bool WasWidthClamped { get; }

    public bool WasOffsetClamped { get; }

    public bool WasHeightClamped { get; }

    /// <summary>Starter Kit opening family ID (<c>KNZ_OPEN_DoorSwing</c>, <c>KNZ_OPEN_DoorSlide</c>, <c>KNZ_OPEN_DoorAuto</c>, <c>KNZ_OPEN_Shutter</c>, or <c>KNZ_OPEN_Opening</c>).</summary>
    public string FamilyName { get; }

    /// <summary>Dimensional parameters in millimetres (<c>Width</c>, <c>Height</c>).</summary>
    public IReadOnlyDictionary<string, double> DimensionsMm { get; }

    public ShellImportMetadata Metadata { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>Complete Revit-API-free plan for one <c>KNZ_FIX_TicketGateBank</c> (with <c>DirectShape</c> fallback footprint).</summary>
public sealed class TicketGatePlan
{
    public TicketGatePlan(
        string id,
        string name,
        TicketGateBuildMode buildMode,
        ShellImportElementAction action,
        string? existingElementUniqueId,
        string kanizuLevelId,
        VerticalImportTargetLevel? targetLevel,
        VerticalImportPoint2D center,
        VerticalImportPoint2D placementOrigin,
        Vec2D widthAxisUnitLocal,
        Vec2D depthAxisUnitLocal,
        double familyRotationRadians,
        double widthMeters,
        double widthFeet,
        double depthMeters,
        double depthFeet,
        double heightMeters,
        double heightFeet,
        double baseElevationMeters,
        double topElevationMeters,
        double baseElevationFeet,
        double topElevationFeet,
        int laneCount,
        int clampedVariantLaneCount,
        string familyName,
        string preferredFamilyTypeName,
        string? sourceOpeningId,
        VerticalImportRing? footprintRing,
        IReadOnlyDictionary<string, double> dimensionsMm,
        ShellImportMetadata metadata,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? string.Empty;
        BuildMode = buildMode;
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        KanizuLevelId = kanizuLevelId ?? string.Empty;
        TargetLevel = targetLevel;
        Center = center;
        PlacementOrigin = placementOrigin;
        WidthAxisUnitLocal = widthAxisUnitLocal;
        DepthAxisUnitLocal = depthAxisUnitLocal;
        FamilyRotationRadians = familyRotationRadians;
        WidthMeters = widthMeters;
        WidthFeet = widthFeet;
        DepthMeters = depthMeters;
        DepthFeet = depthFeet;
        HeightMeters = heightMeters;
        HeightFeet = heightFeet;
        BaseElevationMeters = baseElevationMeters;
        TopElevationMeters = topElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        TopElevationFeet = topElevationFeet;
        LaneCount = laneCount;
        ClampedVariantLaneCount = clampedVariantLaneCount;
        FamilyName = familyName ?? string.Empty;
        PreferredFamilyTypeName = preferredFamilyTypeName ?? string.Empty;
        SourceOpeningId = sourceOpeningId;
        FootprintRing = footprintRing;
        DimensionsMm = ShellImportDimensionHelper.ToReadOnly(dimensionsMm);
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string Name { get; }

    public TicketGateBuildMode BuildMode { get; }

    public ShellImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public string KanizuLevelId { get; }

    public VerticalImportTargetLevel? TargetLevel { get; }

    /// <summary>Geometric center of the ticket-gate bank footprint.</summary>
    public VerticalImportPoint2D Center { get; }

    /// <summary>
    /// Lower-left corner matching <c>KNZ_FIX_TicketGateBank</c>'s local origin <c>(0, 0, 0)</c>
    /// (<c>center - halfWidth * u_axis - halfDepth * v_axis</c>).
    /// </summary>
    public VerticalImportPoint2D PlacementOrigin { get; }

    /// <summary>Unit vector along bank width across lanes (aligns with family local <c>+X</c>).</summary>
    public Vec2D WidthAxisUnitLocal { get; }

    /// <summary>Unit vector along passenger walk-through depth (aligns with family local <c>+Y</c>).</summary>
    public Vec2D DepthAxisUnitLocal { get; }

    /// <summary>CCW rotation around <c>+Z</c> (radians) aligning family local <c>+X</c> with <see cref="WidthAxisUnitLocal"/> and <c>+Y</c> with <see cref="DepthAxisUnitLocal"/>.</summary>
    public double FamilyRotationRadians { get; }

    public double WidthMeters { get; }

    public double WidthFeet { get; }

    public double DepthMeters { get; }

    public double DepthFeet { get; }

    public double HeightMeters { get; }

    public double HeightFeet { get; }

    public double BaseElevationMeters { get; }

    public double TopElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double TopElevationFeet { get; }

    public int LaneCount { get; }

    /// <summary>Lane count clamped to Starter Kit <see cref="StarterKitArrayExpander"/> variant bounds (<c>1..10</c>).</summary>
    public int ClampedVariantLaneCount { get; }

    public string FamilyName { get; }

    /// <summary>Preferred Starter Kit family type name (e.g. <c>5-Lane</c>).</summary>
    public string PreferredFamilyTypeName { get; }

    public string? SourceOpeningId { get; }

    /// <summary>CCW 4-corner footprint ring ready for <c>DirectShape</c> extrusion fallback when <c>KNZ_FIX_TicketGateBank</c> is not loaded.</summary>
    public VerticalImportRing? FootprintRing { get; }

    /// <summary>Dimensional parameters in millimetres (<c>Width</c>, <c>Depth</c>, <c>Height</c>).</summary>
    public IReadOnlyDictionary<string, double> DimensionsMm { get; }

    public ShellImportMetadata Metadata { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>Complete dry-run plan produced by <see cref="ShellImportPlanner"/>.</summary>
public sealed class ShellImportPlan
{
    private readonly Dictionary<string, int> _hostedOpeningCountByWallId;

    public ShellImportPlan(
        string stationName,
        int projectEpsg,
        IReadOnlyList<VerticalImportLevelMatch> levelMatches,
        IReadOnlyList<WallPlan> walls,
        IReadOnlyList<OpeningPlan> openings,
        IReadOnlyList<TicketGatePlan> ticketGates,
        IReadOnlyList<ShellImportWarning> warnings)
    {
        StationName = stationName ?? string.Empty;
        ProjectEpsg = projectEpsg;
        LevelMatches = levelMatches ?? Array.Empty<VerticalImportLevelMatch>();
        Walls = walls ?? Array.Empty<WallPlan>();
        Openings = openings ?? Array.Empty<OpeningPlan>();
        TicketGates = ticketGates ?? Array.Empty<TicketGatePlan>();
        Warnings = warnings ?? Array.Empty<ShellImportWarning>();

        _hostedOpeningCountByWallId = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (OpeningPlan opening in Openings)
        {
            if (opening.BuildMode == OpeningBuildMode.HostedDoorFamily &&
                !string.IsNullOrWhiteSpace(opening.HostWallId))
            {
                _hostedOpeningCountByWallId[opening.HostWallId!] =
                    _hostedOpeningCountByWallId.TryGetValue(opening.HostWallId!, out int count)
                        ? count + 1
                        : 1;
            }
        }
    }

    public string StationName { get; }

    public int ProjectEpsg { get; }

    public IReadOnlyList<VerticalImportLevelMatch> LevelMatches { get; }

    public IReadOnlyList<WallPlan> Walls { get; }

    public IReadOnlyList<OpeningPlan> Openings { get; }

    public IReadOnlyList<TicketGatePlan> TicketGates { get; }

    public IReadOnlyList<ShellImportWarning> Warnings { get; }

    public int TotalItems => Walls.Count + Openings.Count + TicketGates.Count;

    public int CreateCount =>
        Walls.Count(w => w.Action == ShellImportElementAction.Create) +
        Openings.Count(o => o.Action == ShellImportElementAction.Create) +
        TicketGates.Count(g => g.Action == ShellImportElementAction.Create);

    public int UpdateCount =>
        Walls.Count(w => w.Action == ShellImportElementAction.Update) +
        Openings.Count(o => o.Action == ShellImportElementAction.Update) +
        TicketGates.Count(g => g.Action == ShellImportElementAction.Update);

    public int SkipCount => TotalItems - CreateCount - UpdateCount;

    public int UnmatchedLevelCount => LevelMatches.Count(m => !m.IsMatched);

    public int HostedOpeningCount => Openings.Count(o => o.BuildMode == OpeningBuildMode.HostedDoorFamily);

    public int UnhostedOpeningCount => Openings.Count(o => o.BuildMode == OpeningBuildMode.UnhostedOpening);

    public int DirectShapeFallbackGateCount => TicketGates.Count(g => g.BuildMode == TicketGateBuildMode.FallbackDirectShape);

    public int GetHostedOpeningCount(string wallId) =>
        !string.IsNullOrWhiteSpace(wallId) && _hostedOpeningCountByWallId.TryGetValue(wallId, out int count)
            ? count
            : 0;
}

internal static class ShellImportDimensionHelper
{
    public static IReadOnlyDictionary<string, double> ToReadOnly(IReadOnlyDictionary<string, double>? source)
    {
        Dictionary<string, double> copy = new(StringComparer.Ordinal);
        if (source != null)
        {
            foreach (KeyValuePair<string, double> pair in source)
            {
                copy[pair.Key] = pair.Value;
            }
        }

        return new ReadOnlyDictionary<string, double>(copy);
    }
}
