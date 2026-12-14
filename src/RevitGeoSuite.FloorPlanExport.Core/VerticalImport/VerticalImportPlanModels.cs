using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.UnitFloors;

namespace RevitGeoSuite.FloorPlanExport.Core.VerticalImport;

/// <summary>Configuration knobs for <see cref="VerticalImportPlanner"/>.</summary>
public sealed class VerticalImportPlanOptions
{
    public const string DefaultStairTypeNameValue = "KNZ_Stair_Monolithic";
    public const string DefaultEscalatorFamilyName = "KNZ_CIRC_Escalator";
    public const string DefaultMovingWalkwayFamilyName = "KNZ_CIRC_MovingWalkway";
    public const string DefaultElevatorFamilyName = "KNZ_CIRC_Elevator";

    /// <summary>Maximum riser height allowed for a native Revit <c>StairsType</c> straight run (metres).</summary>
    public double MaxRiserHeightMeters { get; set; } = 0.19d;

    /// <summary>Minimum riser height target when solving riser counts (metres).</summary>
    public double MinRiserHeightMeters { get; set; } = 0.12d;

    /// <summary>Preferred nominal riser height when solving riser counts (metres).</summary>
    public double PreferredRiserHeightMeters { get; set; } = 0.175d;

    /// <summary>Minimum tread depth allowed for a native Revit <c>StairsType</c> straight run (metres).</summary>
    public double MinTreadDepthMeters { get; set; } = 0.25d;

    /// <summary>Maximum tread depth clamped on a native Revit <c>StairsType</c> straight run (metres).</summary>
    public double MaxTreadDepthMeters { get; set; } = 0.45d;

    /// <summary>Minimum run width accepted for native Revit straight stair runs (metres).</summary>
    public double MinRunWidthMeters { get; set; } = 0.60d;

    /// <summary>Minimum horizontal run length accepted for native Revit straight stair runs (metres).</summary>
    public double MinRunLengthMeters { get; set; } = 0.50d;

    /// <summary>Minimum vertical rise required to build a stair flight (metres).</summary>
    public double MinStairRiseMeters { get; set; } = 0.30d;

    /// <summary>Minimum polygon area required for stairwell/shaft slab cutouts (square metres).</summary>
    public double MinVoidAreaSquareMeters { get; set; } = 0.25d;

    /// <summary>Minimum polygon edge length kept for Revit sketches (metres, avoids short-curve errors).</summary>
    public double MinSegmentMeters { get; set; } = UnitFloorRings.DefaultMinSegmentMetres;

    /// <summary>Maximum elevation delta when matching Kanizu levels to Revit levels by elevation (metres).</summary>
    public double LevelElevationToleranceMeters { get; set; } = VerticalImportLevelMatcher.DefaultElevationToleranceMeters;

    public string DefaultStairTypeName { get; set; } = DefaultStairTypeNameValue;

    public string EscalatorFamilyName { get; set; } = DefaultEscalatorFamilyName;

    public string MovingWalkwayFamilyName { get; set; } = DefaultMovingWalkwayFamilyName;

    public string ElevatorFamilyName { get; set; } = DefaultElevatorFamilyName;

    public bool IncludeStairs { get; set; } = true;

    public bool IncludeEscalators { get; set; } = true;

    public bool IncludeMovingWalkways { get; set; } = true;

    public bool IncludeElevators { get; set; } = true;

    public bool IncludeVoidCutouts { get; set; } = true;

    /// <summary>When true, existing linked elements whose geometry/metadata changed are marked <see cref="VerticalImportElementAction.Update"/>; when false, all existing elements are marked <see cref="VerticalImportElementAction.SkipExisting"/>.</summary>
    public bool UpdateExistingOnChange { get; set; } = true;

    /// <summary>Optional user overrides mapping Kanizu <c>level_id</c> to Revit <c>Level.Id</c>.</summary>
    public IReadOnlyDictionary<string, long>? LevelOverridesByKanizuId { get; set; }

    /// <summary>
    /// Optional live-document existence verifier for linked Revit <c>Element.UniqueId</c> values.
    /// When supplied, any linked entry whose <c>ElementUniqueId</c> is blank or no longer exists in the
    /// active Revit document is planned as <see cref="VerticalImportElementAction.Create"/> rather than
    /// <see cref="VerticalImportElementAction.SkipExisting"/>.
    /// </summary>
    public Func<string, bool>? ElementExistsByUniqueId { get; set; }
}

public enum VerticalImportElementAction
{
    Create = 0,
    Update = 1,
    SkipExisting = 2,
    SkipUnmatchedLevel = 3,
    SkipInvalid = 4,
    SkipDisabled = 5,
}

public enum StairBuildMode
{
    /// <summary>Built with native Revit <c>StairsEditScope</c> + <c>StairsRun.CreateStraightRun</c> (+ <c>StairsLanding.CreateSketchedLanding</c>).</summary>
    NativeStraightRuns = 0,

    /// <summary>Built with native Revit <c>StairsRun.CreateSketchedRun</c> using the cleaned stair boundary outline.</summary>
    FallbackSketchedRun = 1,

    /// <summary>Built as a stepped <c>DirectShape</c> (OST_Stairs) when native stair creation is impossible (irregular, top-down stub, missing upper level).</summary>
    FallbackSteppedDirectShape = 2,

    /// <summary>Cannot be placed (e.g. unmatched base level or degenerate geometry).</summary>
    Skipped = 3,
}

public enum VerticalImportWarningSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>Structured warning with a stable localization key for the Web UI.</summary>
public sealed class VerticalImportWarning
{
    public VerticalImportWarning(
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

/// <summary>Validated, non-degenerate CCW closed polygon outer ring (open vertex list: closing vertex not repeated).</summary>
public sealed class VerticalImportRing
{
    public VerticalImportRing(IReadOnlyList<VerticalImportPoint2D> vertices, double areaSquareMeters)
    {
        Vertices = vertices ?? throw new ArgumentNullException(nameof(vertices));
        AreaSquareMeters = areaSquareMeters;
    }

    /// <summary>Open CCW vertex list (<c>Count >= 3</c>); edges are <c>Vertices[i] -> Vertices[(i + 1) % Count]</c>.</summary>
    public IReadOnlyList<VerticalImportPoint2D> Vertices { get; }

    public double AreaSquareMeters { get; }

    public bool IsValid => Vertices.Count >= 3 && AreaSquareMeters > 1e-6;
}

/// <summary>Round-trip Kanizu GIS identity and shared-parameter values carried on every planned element.</summary>
public sealed class VerticalImportMetadata
{
    public VerticalImportMetadata(
        string canonicalSourceId,
        string gisId,
        string gisRevitKey,
        IReadOnlyList<string> sourceUnitIds,
        IReadOnlyList<string> sourceRevitKeys,
        string name,
        string buildingKey,
        string gisCategory,
        string gisKind,
        string gisDirection,
        string gisLevelsServed,
        string contentHash)
    {
        CanonicalSourceId = canonicalSourceId ?? string.Empty;
        GisId = gisId ?? string.Empty;
        GisRevitKey = gisRevitKey ?? string.Empty;
        SourceUnitIds = sourceUnitIds ?? Array.Empty<string>();
        SourceRevitKeys = sourceRevitKeys ?? Array.Empty<string>();
        Name = name ?? string.Empty;
        BuildingKey = buildingKey ?? string.Empty;
        GisCategory = gisCategory ?? string.Empty;
        GisKind = gisKind ?? string.Empty;
        GisDirection = gisDirection ?? string.Empty;
        GisLevelsServed = gisLevelsServed ?? string.Empty;
        ContentHash = contentHash ?? string.Empty;
    }

    public string CanonicalSourceId { get; }

    /// <summary>Deterministic value for Revit shared parameter <c>id</c>.</summary>
    public string GisId { get; }

    /// <summary>Deterministic value for Revit shared parameter <c>gis_key</c> / link tracking.</summary>
    public string GisRevitKey { get; }

    public IReadOnlyList<string> SourceUnitIds { get; }

    public IReadOnlyList<string> SourceRevitKeys { get; }

    public string Name { get; }

    public string BuildingKey { get; }

    public string GisCategory { get; }

    public string GisKind { get; }

    /// <summary>Normalized <c>gis_direction</c>: <c>up</c>, <c>down</c>, <c>both</c>, or empty.</summary>
    public string GisDirection { get; }

    /// <summary>Comma-separated stop level tokens for <c>gis_levels_served</c> on elevators.</summary>
    public string GisLevelsServed { get; }

    /// <summary>Deterministic SHA-256 prefix hash of the planned geometry and metadata for idempotent updates.</summary>
    public string ContentHash { get; }
}

/// <summary>One straight stair run ready for Revit <c>StairsRun.CreateStraightRun</c>.</summary>
public sealed class StairRunPlan
{
    public StairRunPlan(
        int runIndex,
        VerticalImportPoint2D start,
        VerticalImportPoint2D end,
        double runLengthMeters,
        double widthMeters,
        double baseElevationMeters,
        double topElevationMeters,
        double baseElevationFeet,
        double topElevationFeet,
        double baseOffsetFromStairMeters,
        double topOffsetFromStairMeters,
        int desiredRisers,
        double actualRiserHeightMeters,
        double actualTreadDepthMeters,
        double rawTreadDepthMeters,
        bool fitsStairsTypeLimits,
        Vec2D directionUnitLocal)
    {
        RunIndex = runIndex;
        Start = start;
        End = end;
        RunLengthMeters = runLengthMeters;
        WidthMeters = widthMeters;
        BaseElevationMeters = baseElevationMeters;
        TopElevationMeters = topElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        TopElevationFeet = topElevationFeet;
        BaseOffsetFromStairMeters = baseOffsetFromStairMeters;
        TopOffsetFromStairMeters = topOffsetFromStairMeters;
        DesiredRisers = desiredRisers;
        ActualRiserHeightMeters = actualRiserHeightMeters;
        ActualTreadDepthMeters = actualTreadDepthMeters;
        RawTreadDepthMeters = rawTreadDepthMeters;
        FitsStairsTypeLimits = fitsStairsTypeLimits;
        DirectionUnitLocal = directionUnitLocal;
    }

    public int RunIndex { get; }

    public VerticalImportPoint2D Start { get; }

    public VerticalImportPoint2D End { get; }

    public double RunLengthMeters { get; }

    public double RunLengthFeet => RunLengthMeters * VerticalImportReferenceFrame.MetersToFeet;

    public double WidthMeters { get; }

    public double WidthFeet => WidthMeters * VerticalImportReferenceFrame.MetersToFeet;

    public double BaseElevationMeters { get; }

    public double TopElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double TopElevationFeet { get; }

    public double BaseOffsetFromStairMeters { get; }

    public double BaseOffsetFromStairFeet => BaseOffsetFromStairMeters * VerticalImportReferenceFrame.MetersToFeet;

    public double TopOffsetFromStairMeters { get; }

    public double TopOffsetFromStairFeet => TopOffsetFromStairMeters * VerticalImportReferenceFrame.MetersToFeet;

    public int DesiredRisers { get; }

    public int TreadCount => Math.Max(1, DesiredRisers - 1);

    public double ActualRiserHeightMeters { get; }

    public double ActualRiserHeightFeet => ActualRiserHeightMeters * VerticalImportReferenceFrame.MetersToFeet;

    public double ActualTreadDepthMeters { get; }

    public double ActualTreadDepthFeet => ActualTreadDepthMeters * VerticalImportReferenceFrame.MetersToFeet;

    public double RawTreadDepthMeters { get; }

    public bool FitsStairsTypeLimits { get; }

    public Vec2D DirectionUnitLocal { get; }
}

/// <summary>One closed horizontal landing polygon ready for Revit <c>StairsLanding.CreateSketchedLanding</c>.</summary>
public sealed class StairLandingPlan
{
    public StairLandingPlan(
        int landingIndex,
        double elevationMeters,
        double elevationFeet,
        double offsetFromStairMeters,
        VerticalImportRing boundaryRing,
        bool isUpperBridge = false)
    {
        LandingIndex = landingIndex;
        ElevationMeters = elevationMeters;
        ElevationFeet = elevationFeet;
        OffsetFromStairMeters = offsetFromStairMeters;
        BoundaryRing = boundaryRing ?? throw new ArgumentNullException(nameof(boundaryRing));
        IsUpperBridge = isUpperBridge;
    }

    public int LandingIndex { get; }

    public double ElevationMeters { get; }

    public double ElevationFeet { get; }

    public double OffsetFromStairMeters { get; }

    public double OffsetFromStairFeet => OffsetFromStairMeters * VerticalImportReferenceFrame.MetersToFeet;

    public VerticalImportRing BoundaryRing { get; }

    public bool IsUpperBridge { get; }
}

/// <summary>Complete Revit-independent build plan for a single stair flight.</summary>
public sealed class StairPlan
{
    public StairPlan(
        string id,
        string name,
        VerticalFlightShape shape,
        StairBuildMode buildMode,
        string stairTypeName,
        VerticalImportLevelMatch? baseLevelMatch,
        VerticalImportLevelMatch? topLevelMatch,
        double baseElevationMeters,
        double topElevationMeters,
        double baseElevationFeet,
        double topElevationFeet,
        double widthMeters,
        double lengthMeters,
        int totalDesiredRisers,
        IReadOnlyList<StairRunPlan> runs,
        IReadOnlyList<StairLandingPlan> landings,
        VerticalImportRing? outlineRing,
        bool topDownStub,
        bool complex,
        string direction,
        VerticalImportMetadata metadata,
        VerticalImportElementAction action,
        string? existingElementUniqueId,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? string.Empty;
        Shape = shape;
        BuildMode = buildMode;
        StairTypeName = stairTypeName ?? string.Empty;
        BaseLevelMatch = baseLevelMatch;
        TopLevelMatch = topLevelMatch;
        BaseElevationMeters = baseElevationMeters;
        TopElevationMeters = topElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        TopElevationFeet = topElevationFeet;
        WidthMeters = widthMeters;
        LengthMeters = lengthMeters;
        TotalDesiredRisers = totalDesiredRisers;
        Runs = runs ?? Array.Empty<StairRunPlan>();
        Landings = landings ?? Array.Empty<StairLandingPlan>();
        OutlineRing = outlineRing;
        TopDownStub = topDownStub;
        Complex = complex;
        Direction = direction ?? string.Empty;
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string Name { get; }

    public VerticalFlightShape Shape { get; }

    public StairBuildMode BuildMode { get; }

    public string StairTypeName { get; }

    public VerticalImportLevelMatch? BaseLevelMatch { get; }

    public VerticalImportLevelMatch? TopLevelMatch { get; }

    public double BaseElevationMeters { get; }

    public double TopElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double TopElevationFeet { get; }

    public double TotalRiseMeters => Math.Max(0.0d, TopElevationMeters - BaseElevationMeters);

    public double WidthMeters { get; }

    public double LengthMeters { get; }

    public int TotalDesiredRisers { get; }

    public IReadOnlyList<StairRunPlan> Runs { get; }

    public IReadOnlyList<StairLandingPlan> Landings { get; }

    public VerticalImportRing? OutlineRing { get; }

    public bool TopDownStub { get; }

    public bool Complex { get; }

    public string Direction { get; }

    public VerticalImportMetadata Metadata { get; }

    public VerticalImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>Placement plan for a Starter Kit escalator (<c>KNZ_CIRC_Escalator</c>) or moving walkway (<c>KNZ_CIRC_MovingWalkway</c>).</summary>
public sealed class EscalatorPlacementPlan
{
    public EscalatorPlacementPlan(
        string id,
        string name,
        bool isMovingWalkway,
        string familyName,
        string typeName,
        VerticalImportLevelMatch? baseLevelMatch,
        VerticalImportLevelMatch? topLevelMatch,
        VerticalImportPoint2D placementOrigin,
        VerticalImportPoint2D center,
        double familyRotationRadians,
        double climbDirectionYawRadians,
        double widthMeters,
        double lengthMeters,
        double riseMeters,
        double heightMeters,
        double baseElevationMeters,
        double topElevationMeters,
        double baseElevationFeet,
        double topElevationFeet,
        string direction,
        VerticalImportRing? outlineRing,
        IReadOnlyDictionary<string, double> dimensionParametersMm,
        VerticalImportMetadata metadata,
        VerticalImportElementAction action,
        string? existingElementUniqueId,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings,
        bool topDownStub = false)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? string.Empty;
        IsMovingWalkway = isMovingWalkway;
        FamilyName = familyName ?? string.Empty;
        TypeName = typeName ?? string.Empty;
        BaseLevelMatch = baseLevelMatch;
        TopLevelMatch = topLevelMatch;
        PlacementOrigin = placementOrigin;
        Center = center;
        FamilyRotationRadians = familyRotationRadians;
        ClimbDirectionYawRadians = climbDirectionYawRadians;
        WidthMeters = widthMeters;
        LengthMeters = lengthMeters;
        RiseMeters = riseMeters;
        HeightMeters = heightMeters;
        BaseElevationMeters = baseElevationMeters;
        TopElevationMeters = topElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        TopElevationFeet = topElevationFeet;
        Direction = direction ?? string.Empty;
        OutlineRing = outlineRing;
        DimensionParametersMm = dimensionParametersMm ?? new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal));
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
        TopDownStub = topDownStub;
    }

    public string Id { get; }

    public string Name { get; }

    public bool IsMovingWalkway { get; }

    public bool TopDownStub { get; }

    public string FamilyName { get; }

    public string TypeName { get; }

    public VerticalImportLevelMatch? BaseLevelMatch { get; }

    public VerticalImportLevelMatch? TopLevelMatch { get; }

    /// <summary>Family origin <c>(0, 0, 0)</c> in world/Revit coordinates, matching Starter Kit box origin.</summary>
    public VerticalImportPoint2D PlacementOrigin { get; }

    public VerticalImportPoint2D Center { get; }

    /// <summary>CCW rotation around +Z (radians) aligning family local <c>+Y</c> with climb direction <c>u_axis</c>.</summary>
    public double FamilyRotationRadians { get; }

    /// <summary>CCW yaw angle (radians from Revit local +X) of <c>u_axis</c>.</summary>
    public double ClimbDirectionYawRadians { get; }

    public double WidthMeters { get; }

    public double LengthMeters { get; }

    public double RiseMeters { get; }

    public double HeightMeters { get; }

    public double BaseElevationMeters { get; }

    public double TopElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double TopElevationFeet { get; }

    /// <summary>Normalized <c>gis_direction</c>: <c>up</c>, <c>down</c>, <c>both</c>, or empty when unknown.</summary>
    public string Direction { get; }

    public VerticalImportRing? OutlineRing { get; }

    /// <summary>Dimensional parameters in millimetres matching <c>FamilyGeometryPlanBuilder.BuildDimensionParameters</c> (<c>Width</c>, <c>Length</c>, <c>Height</c>, and <c>Rise</c> for escalators).</summary>
    public IReadOnlyDictionary<string, double> DimensionParametersMm { get; }

    public VerticalImportMetadata Metadata { get; }

    public VerticalImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>One floor stop of an elevator shaft, including per-stop door facing for pass-through shafts.</summary>
public sealed class ElevatorStopPlan
{
    public ElevatorStopPlan(
        string kanizuLevelId,
        VerticalImportLevelMatch levelMatch,
        double elevationMeters,
        double elevationFeet,
        Vec2D? doorFacingLocal,
        double familyRotationRadians,
        VerticalImportPoint2D placementOrigin)
    {
        KanizuLevelId = kanizuLevelId ?? string.Empty;
        LevelMatch = levelMatch ?? throw new ArgumentNullException(nameof(levelMatch));
        ElevationMeters = elevationMeters;
        ElevationFeet = elevationFeet;
        DoorFacingLocal = doorFacingLocal;
        FamilyRotationRadians = familyRotationRadians;
        PlacementOrigin = placementOrigin;
    }

    public string KanizuLevelId { get; }

    public VerticalImportLevelMatch LevelMatch { get; }

    public double ElevationMeters { get; }

    public double ElevationFeet { get; }

    public Vec2D? DoorFacingLocal { get; }

    public double FamilyRotationRadians { get; }

    public VerticalImportPoint2D PlacementOrigin { get; }
}

/// <summary>Placement plan for a Starter Kit elevator shaft (<c>KNZ_CIRC_Elevator</c>).</summary>
public sealed class ElevatorShaftPlan
{
    public ElevatorShaftPlan(
        string id,
        string name,
        string familyName,
        string typeName,
        VerticalImportLevelMatch? baseLevelMatch,
        VerticalImportLevelMatch? topLevelMatch,
        IReadOnlyList<ElevatorStopPlan> stops,
        string gisLevelsServedValue,
        VerticalImportPoint2D placementOrigin,
        VerticalImportPoint2D center,
        double familyRotationRadians,
        Vec2D? doorFacingLocal,
        double widthMeters,
        double depthMeters,
        double heightMeters,
        double baseElevationMeters,
        double topElevationMeters,
        double baseElevationFeet,
        double topElevationFeet,
        VerticalImportRing? outlineRing,
        IReadOnlyDictionary<string, double> dimensionParametersMm,
        VerticalImportMetadata metadata,
        VerticalImportElementAction action,
        string? existingElementUniqueId,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Name = name ?? string.Empty;
        FamilyName = familyName ?? string.Empty;
        TypeName = typeName ?? string.Empty;
        BaseLevelMatch = baseLevelMatch;
        TopLevelMatch = topLevelMatch;
        Stops = stops ?? Array.Empty<ElevatorStopPlan>();
        GisLevelsServedValue = gisLevelsServedValue ?? string.Empty;
        PlacementOrigin = placementOrigin;
        Center = center;
        FamilyRotationRadians = familyRotationRadians;
        DoorFacingLocal = doorFacingLocal;
        WidthMeters = widthMeters;
        DepthMeters = depthMeters;
        HeightMeters = heightMeters;
        BaseElevationMeters = baseElevationMeters;
        TopElevationMeters = topElevationMeters;
        BaseElevationFeet = baseElevationFeet;
        TopElevationFeet = topElevationFeet;
        OutlineRing = outlineRing;
        DimensionParametersMm = dimensionParametersMm ?? new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(StringComparer.Ordinal));
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string Name { get; }

    public string FamilyName { get; }

    public string TypeName { get; }

    public VerticalImportLevelMatch? BaseLevelMatch { get; }

    public VerticalImportLevelMatch? TopLevelMatch { get; }

    public IReadOnlyList<ElevatorStopPlan> Stops { get; }

    public string GisLevelsServedValue { get; }

    public VerticalImportPoint2D PlacementOrigin { get; }

    public VerticalImportPoint2D Center { get; }

    /// <summary>CCW rotation around +Z (radians) aligning family local <c>-Y</c> (door side) with <see cref="DoorFacingLocal"/>.</summary>
    public double FamilyRotationRadians { get; }

    public Vec2D? DoorFacingLocal { get; }

    public double WidthMeters { get; }

    public double DepthMeters { get; }

    public double HeightMeters { get; }

    public double BaseElevationMeters { get; }

    public double TopElevationMeters { get; }

    public double BaseElevationFeet { get; }

    public double TopElevationFeet { get; }

    public VerticalImportRing? OutlineRing { get; }

    /// <summary>Dimensional parameters in millimetres (<c>Width</c>, <c>Depth</c>, <c>Height</c>).</summary>
    public IReadOnlyDictionary<string, double> DimensionParametersMm { get; }

    public VerticalImportMetadata Metadata { get; }

    public VerticalImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>Validated slab opening cutout plan for <c>doc.Create.NewOpening(hostFloor, curves, true)</c>.</summary>
public sealed class StairwellVoidPlan
{
    public StairwellVoidPlan(
        string id,
        string reason,
        VerticalImportLevelMatch? targetLevelMatch,
        double elevationMeters,
        double elevationFeet,
        VerticalImportRing? boundaryRing,
        double areaSquareMeters,
        string sourceUnitId,
        string? sourceFlightId,
        string? sourceShaftId,
        string contentHash,
        VerticalImportElementAction action,
        string? existingElementUniqueId,
        IReadOnlyList<string> warningKeys,
        IReadOnlyList<string> warnings)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Reason = reason ?? string.Empty;
        TargetLevelMatch = targetLevelMatch;
        ElevationMeters = elevationMeters;
        ElevationFeet = elevationFeet;
        BoundaryRing = boundaryRing;
        AreaSquareMeters = areaSquareMeters;
        SourceUnitId = sourceUnitId ?? string.Empty;
        SourceFlightId = sourceFlightId;
        SourceShaftId = sourceShaftId;
        ContentHash = contentHash ?? string.Empty;
        Action = action;
        ExistingElementUniqueId = existingElementUniqueId;
        WarningKeys = warningKeys ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string Reason { get; }

    public VerticalImportLevelMatch? TargetLevelMatch { get; }

    public double ElevationMeters { get; }

    public double ElevationFeet { get; }

    public VerticalImportRing? BoundaryRing { get; }

    public double AreaSquareMeters { get; }

    public string SourceUnitId { get; }

    public string? SourceFlightId { get; }

    public string? SourceShaftId { get; }

    public string ContentHash { get; }

    public VerticalImportElementAction Action { get; }

    public string? ExistingElementUniqueId { get; }

    public IReadOnlyList<string> WarningKeys { get; }

    public IReadOnlyList<string> Warnings { get; }
}

/// <summary>Aggregated deterministic import plan produced by <see cref="VerticalImportPlanner"/>.</summary>
public sealed class VerticalImportPlan
{
    public VerticalImportPlan(
        string stationName,
        string sourceSchema,
        int sourceSchemaVersion,
        int projectEpsg,
        IReadOnlyList<VerticalImportLevelMatch> levelMatches,
        IReadOnlyList<StairPlan> stairs,
        IReadOnlyList<EscalatorPlacementPlan> escalators,
        IReadOnlyList<EscalatorPlacementPlan> movingWalkways,
        IReadOnlyList<ElevatorShaftPlan> elevators,
        IReadOnlyList<StairwellVoidPlan> voids,
        IReadOnlyList<VerticalImportWarning> warnings)
    {
        StationName = stationName ?? string.Empty;
        SourceSchema = sourceSchema ?? string.Empty;
        SourceSchemaVersion = sourceSchemaVersion;
        ProjectEpsg = projectEpsg;
        LevelMatches = levelMatches ?? Array.Empty<VerticalImportLevelMatch>();
        Stairs = stairs ?? Array.Empty<StairPlan>();
        Escalators = escalators ?? Array.Empty<EscalatorPlacementPlan>();
        MovingWalkways = movingWalkways ?? Array.Empty<EscalatorPlacementPlan>();
        Elevators = elevators ?? Array.Empty<ElevatorShaftPlan>();
        Voids = voids ?? Array.Empty<StairwellVoidPlan>();
        Warnings = warnings ?? Array.Empty<VerticalImportWarning>();
    }

    public string StationName { get; }

    public string SourceSchema { get; }

    public int SourceSchemaVersion { get; }

    public int ProjectEpsg { get; }

    public IReadOnlyList<VerticalImportLevelMatch> LevelMatches { get; }

    public IReadOnlyList<StairPlan> Stairs { get; }

    public IReadOnlyList<EscalatorPlacementPlan> Escalators { get; }

    public IReadOnlyList<EscalatorPlacementPlan> MovingWalkways { get; }

    public IReadOnlyList<ElevatorShaftPlan> Elevators { get; }

    public IReadOnlyList<StairwellVoidPlan> Voids { get; }

    public IReadOnlyList<VerticalImportWarning> Warnings { get; }

    public int TotalItems => Stairs.Count + Escalators.Count + MovingWalkways.Count + Elevators.Count;

    public int NativeStairCount => Stairs.Count(s => s.BuildMode == StairBuildMode.NativeStraightRuns && IsActionable(s.Action));

    public int FallbackStairCount => Stairs.Count(s =>
        (s.BuildMode == StairBuildMode.FallbackSketchedRun || s.BuildMode == StairBuildMode.FallbackSteppedDirectShape) &&
        IsActionable(s.Action));

    public int CreateCount =>
        Stairs.Count(x => x.Action == VerticalImportElementAction.Create) +
        Escalators.Count(x => x.Action == VerticalImportElementAction.Create) +
        MovingWalkways.Count(x => x.Action == VerticalImportElementAction.Create) +
        Elevators.Count(x => x.Action == VerticalImportElementAction.Create) +
        Voids.Count(x => x.Action == VerticalImportElementAction.Create);

    public int UpdateCount =>
        Stairs.Count(x => x.Action == VerticalImportElementAction.Update) +
        Escalators.Count(x => x.Action == VerticalImportElementAction.Update) +
        MovingWalkways.Count(x => x.Action == VerticalImportElementAction.Update) +
        Elevators.Count(x => x.Action == VerticalImportElementAction.Update) +
        Voids.Count(x => x.Action == VerticalImportElementAction.Update);

    public int SkipCount =>
        Stairs.Count(x => !IsActionable(x.Action)) +
        Escalators.Count(x => !IsActionable(x.Action)) +
        MovingWalkways.Count(x => !IsActionable(x.Action)) +
        Elevators.Count(x => !IsActionable(x.Action)) +
        Voids.Count(x => !IsActionable(x.Action));

    public int UnmatchedLevelCount => LevelMatches.Count(m => !m.IsMatched);

    private static bool IsActionable(VerticalImportElementAction action) =>
        action == VerticalImportElementAction.Create || action == VerticalImportElementAction.Update;
}
