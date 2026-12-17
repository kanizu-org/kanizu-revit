using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;

namespace RevitGeoSuite.FloorPlanExport.Core.Bootstrap;

/// <summary>Execution mode for from-scratch creation vs. in-place re-sync on an open Revit project.</summary>
public enum KanizuBootstrapSyncMode
{
    CreateNewProject = 0,
    SyncIntoOpenDocument = 1,
}

/// <summary>Template resolution action for Step 1 of the bootstrap sync plan.</summary>
public enum BootstrapTemplateAction
{
    CreateFromTemplate = 0,
    UseExistingDocument = 1,
}

/// <summary>Shared coordinate setup action for Step 2 of the bootstrap sync plan.</summary>
public enum BootstrapCoordinateAction
{
    ApplySharedCoordinates = 0,
    UpdateSharedCoordinates = 1,
    SkipUnchangedAdoptedFrame = 2,
}

/// <summary>Per-level action for Step 3 of the bootstrap sync plan.</summary>
public enum BootstrapLevelAction
{
    CreateLevel = 0,
    ReuseExistingLevel = 1,
}

/// <summary>Per-DXF link action for Steps 4 and 5 (supports idempotent reload and external migration in place).</summary>
public enum BootstrapDxfLinkAction
{
    CreateNewLink = 0,
    ReloadExistingLink = 1,
    SkipDisabled = 2,
    SkipMissingSource = 3,
}

/// <summary>Handover execution action for Steps 7 (<c>ShellImport</c>) and 8 (<c>VerticalImport</c>).</summary>
public enum BootstrapHandoverAction
{
    ExecuteImport = 0,
    SkipDisabled = 1,
    SkipMissingFile = 2,
}

/// <summary>User/caller options driving <see cref="KanizuBootstrapSyncPlanner"/>.</summary>
public sealed class KanizuBootstrapSyncOptions
{
    public KanizuBootstrapSyncMode Mode { get; set; } = KanizuBootstrapSyncMode.CreateNewProject;

    /// <summary>Explicit path to <c>KanizuStationStarter.rte</c> (or seed <c>.rte</c>).</summary>
    public string? ExplicitTemplatePath { get; set; }

    /// <summary>Optional Revit project templates folder used with <c>StarterKitProjectTemplateResolver</c>.</summary>
    public string? ProjectTemplatesDirectory { get; set; }

    public bool PreferJapaneseTemplates { get; set; }

    /// <summary>
    /// Directory where generated reference DXFs are written; defaults to external sibling
    /// <c>Path.Combine(B.Parent.FullName, B.Name + "-dxf-ref")</c>. Paths equal to or beneath <c>B</c> are rejected.
    /// </summary>
    public string? DxfOutputDirectory { get; set; }

    /// <summary>Optional destination <c>.rvt</c> save path when creating a new project from scratch.</summary>
    public string? SaveAsRvtPath { get; set; }

    public bool IncludeSiteMapDxf { get; set; } = true;

    public bool IncludeFloorGdbDxfs { get; set; } = true;

    public bool IncludeContextBuildings3D { get; set; } = true;

    public bool IncludeShellImport { get; set; } = true;

    public bool IncludeVerticalImport { get; set; } = true;

    /// <summary>Explicit authorization to bind an unidentified populated project, adopt a legacy manifest into a populated project, or switch station identity (P0-3).</summary>
    public bool AllowProjectAdoption { get; set; }

    public bool AllowPlannedDeletions { get; set; }

    /// <summary>Explicit authorization to change projected EPSG, vertical datum EPSG, or north reference (P0-3).</summary>
    public bool AllowCrsChange { get; set; }

    /// <summary>Explicit authorization to replace conflicting populated level metadata (<c>level_id</c>, <c>short_name</c>, <c>ordinal</c>) (P0-3).</summary>
    public bool AllowLevelMetadataOverwrite { get; set; }

    /// <summary>Explicit authorization to change an established placement when incoming <c>anchorRevision</c> is higher (P0-3 / P0-4).</summary>
    public bool AllowReanchor { get; set; }

    public ContextBuildingsPlanOptions ContextBuildingsOptions { get; set; } = new();
}

/// <summary>Persisted adopted CRS and anchor snapshot saved in model-owned storage (P0-4).</summary>
public sealed class AdoptedBootstrapAnchorSnapshot
{
    public int ProjectEpsg { get; set; }

    public int? VerticalDatumEpsg { get; set; }

    public NorthReference? NorthReference { get; set; }

    public double? CombinedScaleFactor { get; set; }

    public double? MeridianConvergenceRad { get; set; }

    public int? AnchorRevision { get; set; }

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public double EastingMeters { get; set; }

    public double NorthingMeters { get; set; }

    public double ElevationTpMeters { get; set; }

    public double TrueNorthAngleDeg { get; set; }
}

/// <summary>
/// Snapshot of Revit's active <c>ProjectLocation</c> and <c>SiteLocation</c> sampled at the
/// <c>SurveyPoint</c> anchor (matching <c>ProjectLocationWriter.cs</c>) for P0-4 live drift detection.
/// </summary>
public sealed class SampledSharedCoordinateTransformSnapshot
{
    public string ActiveProjectLocationName { get; set; } = string.Empty;

    public string ActiveProjectLocationUniqueId { get; set; } = string.Empty;

    public double SiteLatitudeDeg { get; set; }

    public double SiteLongitudeDeg { get; set; }

    public double SurveyPointEastWestMeters { get; set; }

    public double SurveyPointNorthSouthMeters { get; set; }

    public double SurveyPointElevationMeters { get; set; }

    /// <summary>
    /// The survey point's internal Revit Z (<c>BasePoint.GetSurveyPoint(doc).Position.Z</c>) in metres. Placement
    /// writes <c>anchor.elevationTpM</c> at the survey point, so a level's shared elevation is
    /// <c>SurveyPointElevationMeters + (ProjectElevation - SurveyPointInternalElevationMeters)</c>.
    /// <c>null</c> only in transforms persisted before it was recorded.
    /// </summary>
    public double? SurveyPointInternalElevationMeters { get; set; }

    public double TrueNorthAngleRadians { get; set; }
}

/// <summary>Persisted binding between a manifest level ID / handover labels and a Revit <c>Level.UniqueId</c>.</summary>
public sealed class PersistedBootstrapLevelBinding
{
    public string ManifestLevelId { get; set; } = string.Empty;

    public string RevitLevelUniqueId { get; set; } = string.Empty;

    public long RevitLevelElementId { get; set; }

    public string? SyncKey { get; set; }

    public List<string> HandoverLabels { get; set; } = new();
}

/// <summary>
/// Model-owned ExtensibleStorage state persisted under <c>ModuleStateIds.BootstrapSync</c> (P0-1 / P0-3 / P0-4).
/// Stores station binding, adopted anchor &amp; sampled transform, level bindings, and in-model v1 handover link payloads
/// so bootstrap never writes sidecars inside the replaceable bundle directory.
/// </summary>
public sealed class KanizuBootstrapSyncState
{
    public int SchemaVersion { get; set; } = 1;

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? StationUuid { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? StationId { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? StationName { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? ModelId { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public AdoptedBootstrapAnchorSnapshot? AdoptedAnchor { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public SampledSharedCoordinateTransformSnapshot? AdoptedTransform { get; set; }

    public List<PersistedBootstrapLevelBinding> LevelBindings { get; set; } = new();

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? LastSyncedAtUtc { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? LegacyShellLinkJson { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? LegacyVerticalLinkJson { get; set; }
}

/// <summary>Describes one authorization flag or hard block detected while comparing an incoming manifest to an existing Revit document.</summary>
public sealed class BootstrapAuthorizationRequirement
{
    public BootstrapAuthorizationRequirement(
        string code,
        string? flagName,
        bool isHardBlock,
        string existingValue,
        string incomingValue,
        string message)
    {
        Code = code ?? string.Empty;
        FlagName = flagName;
        IsHardBlock = isHardBlock;
        ExistingValue = existingValue ?? string.Empty;
        IncomingValue = incomingValue ?? string.Empty;
        Message = message ?? string.Empty;
    }

    public string Code { get; }

    /// <summary>Name of the <see cref="KanizuBootstrapSyncOptions"/> boolean that authorizes this change, or <c>null</c> for an unconditional hard block.</summary>
    public string? FlagName { get; }

    public bool IsHardBlock { get; }

    public string ExistingValue { get; }

    public string IncomingValue { get; }

    public string Message { get; }
}

/// <summary>Snapshot of one existing Revit <see cref="Level"/> for idempotent re-sync planning.</summary>
public sealed class ExistingBootstrapLevelSnapshot
{
    public long ElementId { get; set; }

    public string? UniqueId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Revit <c>Level.ProjectElevation</c> in metres (relative to internal Z = 0).</summary>
    public double InternalElevationMeters { get; set; }

    public string? GisLevelId { get; set; }

    public string? GisShortName { get; set; }

    /// <summary>Nullable GIS ordinal; <c>0</c> is preserved as a populated value while <c>null</c> means genuinely empty.</summary>
    public int? GisOrdinal { get; set; }

    public long? FloorPlanViewId { get; set; }

    public string? FloorPlanViewName { get; set; }
}

/// <summary>Snapshot of one existing linked CAD type/instance for idempotent DXF reload and migration planning.</summary>
public sealed class ExistingCadLinkSnapshot
{
    public long CadLinkTypeId { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string FullPath { get; set; } = string.Empty;

    public bool IsViewSpecific { get; set; }

    public long? OwnerViewId { get; set; }
}

/// <summary>Snapshot of an open Revit project used by <see cref="KanizuBootstrapSyncPlanner"/> for safety guards and re-sync idempotency.</summary>
public sealed class KanizuBootstrapExistingDocumentState
{
    public bool IsPopulatedDocument { get; set; }

    public bool IsGeoreferenced { get; set; }

    public int? ExistingProjectEpsg { get; set; }

    public int? ExistingVerticalDatumEpsg { get; set; }

    public NorthReference? ExistingNorthReference { get; set; }

    public string? ExistingStationUuid { get; set; }

    public string? ExistingStationId { get; set; }

    public string? ExistingStationName { get; set; }

    public string? ExistingModelId { get; set; }

    public bool HasEstablishedStreamIdentity(string? stationUuid) =>
        !string.IsNullOrWhiteSpace(ExistingModelId) && !string.IsNullOrWhiteSpace(ExistingStationUuid)
        && string.Equals(ExistingStationUuid!.Trim(), stationUuid?.Trim(), StringComparison.OrdinalIgnoreCase);

    public AdoptedBootstrapAnchorSnapshot? AdoptedAnchor { get; set; }

    public SampledSharedCoordinateTransformSnapshot? PersistedTransform { get; set; }

    public SampledSharedCoordinateTransformSnapshot? LiveTransform { get; set; }

    /// <summary>
    /// Diagnostic error captured when sampling the live Revit <c>ActiveProjectLocation</c> / <c>SurveyPoint</c>
    /// transform fails. Non-empty values (or a null <see cref="LiveTransform"/> whenever <see cref="PersistedTransform"/>
    /// exists) cause P0-4 live drift verification to fail closed instead of silently skipping drift checks.
    /// </summary>
    public string? LiveTransformSamplingError { get; set; }

    public List<PersistedBootstrapLevelBinding> PersistedLevelBindings { get; set; } = new();

    /// <summary>Optional explicit <c>sync.adopts</c> map from manifest level ID (or handover label) to target Revit <c>Level.UniqueId</c>.</summary>
    public Dictionary<string, string> LevelAdoptsByManifestLevelId { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ExistingBootstrapLevelSnapshot> ExistingLevels { get; set; } = new();

    public List<ExistingCadLinkSnapshot> ExistingCadLinks { get; set; } = new();

    public long? ExistingContextBuildingsElementId { get; set; }

    public bool HasPopulatedState =>
        IsPopulatedDocument
        || IsGeoreferenced
        || !string.IsNullOrWhiteSpace(ExistingModelId)
        || !string.IsNullOrWhiteSpace(ExistingStationUuid)
        || !string.IsNullOrWhiteSpace(ExistingStationId)
        || !string.IsNullOrWhiteSpace(ExistingStationName)
        || AdoptedAnchor is not null
        || ExistingLevels.Count > 0
        || ExistingCadLinks.Count > 0
        || ExistingContextBuildingsElementId.HasValue;
}

/// <summary>Step 1: Template resolution plan.</summary>
public sealed class BootstrapTemplatePlan
{
    public BootstrapTemplateAction Action { get; set; }

    public string? ResolvedTemplatePath { get; set; }

    public TemplateSeedKind SeedKind { get; set; } = TemplateSeedKind.Unknown;

    public TemplateSeedResolutionSource ResolutionSource { get; set; } = TemplateSeedResolutionSource.None;

    public string? SaveAsRvtPath { get; set; }
}

/// <summary>Step 2: Shared coordinate &amp; geodetic metadata setup plan.</summary>
public sealed class BootstrapCoordinateSetupPlan
{
    public BootstrapCoordinateAction Action { get; set; }

    public int ProjectEpsg { get; set; }

    public int? VerticalDatumEpsg { get; set; }

    public NorthReference? NorthReference { get; set; }

    public double? CombinedScaleFactor { get; set; }

    public double? MeridianConvergenceRad { get; set; }

    public int? AnchorRevision { get; set; }

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public double EastingMeters { get; set; }

    public double NorthingMeters { get; set; }

    public double ElevationTpMeters { get; set; }

    public double TrueNorthAngleDeg { get; set; }

    /// <summary>Internal Revit Z of the survey point, where step 2 writes or keeps the anchor, in metres.</summary>
    public double SurveyPointInternalElevationMeters { get; set; }

    /// <summary>
    /// Shared (T.P.) elevation at the survey point once step 2 has run: <see cref="ElevationTpMeters"/> when the
    /// placement is written, the live value when an unchanged adopted frame is kept.
    /// </summary>
    public double SurveyPointSharedElevationMeters { get; set; }

    /// <summary>Internal Revit <c>ProjectElevation</c>, in metres, that has shared elevation <paramref name="elevationTpMeters"/> after step 2.</summary>
    public double ToInternalElevationMeters(double elevationTpMeters) =>
        elevationTpMeters - SurveyPointSharedElevationMeters + SurveyPointInternalElevationMeters;
}

/// <summary>Step 3: One ordered station level create/match + FloorPlan view plan.</summary>
public sealed class BootstrapLevelSyncItem
{
    public string LevelId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int Ordinal { get; set; }

    /// <summary>Orthometric Tokyo Peil elevation from <c>kanizu-bootstrap.json</c>.</summary>
    public double ElevationTpMeters { get; set; }

    /// <summary>
    /// Revit internal <c>ProjectElevation</c> in metres that puts the level at <see cref="ElevationTpMeters"/>
    /// (<see cref="BootstrapCoordinateSetupPlan.ToInternalElevationMeters"/>).
    /// </summary>
    public double InternalElevationMeters { get; set; }

    public double? FloorHeightMeters { get; set; }

    public BootstrapLevelAction Action { get; set; }

    public long? MatchedLevelElementId { get; set; }

    public string? MatchedLevelUniqueId { get; set; }

    public string MatchMethod { get; set; } = string.Empty;

    public bool WriteGisLevelId { get; set; } = true;

    public bool WriteGisShortName { get; set; } = true;

    public bool WriteGisOrdinal { get; set; } = true;

    public IReadOnlyList<string> HandoverLabels { get; set; } = Array.Empty<string>();

    public bool NeedsFloorPlanView { get; set; }

    public long? MatchedFloorPlanViewId { get; set; }

    public string TargetFloorPlanViewName { get; set; } = string.Empty;
}

/// <summary>Steps 4 &amp; 5: Planned Site Map DXF or Per-Floor 2D GDB DXF generation &amp; link/reload/migration.</summary>
public sealed class BootstrapDxfLinkPlan
{
    public BootstrapDxfKind Kind { get; set; }

    public BootstrapDxfLinkAction Action { get; set; }

    public string SourceGeoJsonPath { get; set; } = string.Empty;

    public string OutputDxfFileName { get; set; } = string.Empty;

    public string OutputDxfPath { get; set; } = string.Empty;

    /// <summary>Always true for per-floor 2D GDB overlays so each floor toggles independently and stays out of 3D views.</summary>
    public bool ThisViewOnly { get; set; }

    /// <summary>Always true per contract (<c>ImportPlacement.Shared</c> in projected CRS metres).</summary>
    public bool UseSharedPlacement { get; set; } = true;

    public string? TargetLevelId { get; set; }

    public string? TargetLevelName { get; set; }

    public string? TargetViewName { get; set; }

    public long? ExistingCadLinkTypeId { get; set; }

    public long? ExistingOwnerViewId { get; set; }

    public bool IsMigrationFromLegacyBundleDir { get; set; }

    public string? LegacySourcePath { get; set; }
}

/// <summary>Steps 7 &amp; 8: Handover delegation plan for <c>ShellImport</c> or <c>VerticalImport</c>.</summary>
public sealed class BootstrapHandoverStepPlan
{
    public string HandoverKind { get; set; } = string.Empty;

    public BootstrapHandoverAction Action { get; set; }

    public string? FilePath { get; set; }

    public bool UpdateExistingOnChange { get; set; } = true;
}

/// <summary>Complete ordered, deterministic execution plan computed by <see cref="KanizuBootstrapSyncPlanner"/>.</summary>
public sealed class KanizuBootstrapSyncPlan
{
    public KanizuBootstrapSyncPlan(
        KanizuBootstrapManifest manifest,
        KanizuBootstrapResolvedPaths paths,
        KanizuBootstrapSyncMode mode,
        BootstrapTemplatePlan templatePlan,
        BootstrapCoordinateSetupPlan coordinatePlan,
        IReadOnlyList<BootstrapLevelSyncItem> levels,
        BootstrapDxfLinkPlan siteMapDxfPlan,
        IReadOnlyList<BootstrapDxfLinkPlan> floorGdbDxfPlans,
        BootstrapContextBuildingsPlan contextBuildingsPlan,
        BootstrapHandoverStepPlan shellImportPlan,
        BootstrapHandoverStepPlan verticalImportPlan,
        IReadOnlyList<string> orderedStepIds,
        IReadOnlyList<string> warnings,
        string? dxfOutputDirectory = null,
        IReadOnlyList<string>? legacyFilesForCleanup = null,
        HandoverFrameRevision? handoverFrame = null,
        IReadOnlyList<ProjectedHandoverV2Plan>? v2HandoverPlans = null)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Mode = mode;
        TemplatePlan = templatePlan ?? throw new ArgumentNullException(nameof(templatePlan));
        CoordinatePlan = coordinatePlan ?? throw new ArgumentNullException(nameof(coordinatePlan));
        Levels = levels ?? Array.Empty<BootstrapLevelSyncItem>();
        SiteMapDxfPlan = siteMapDxfPlan ?? throw new ArgumentNullException(nameof(siteMapDxfPlan));
        FloorGdbDxfPlans = floorGdbDxfPlans ?? Array.Empty<BootstrapDxfLinkPlan>();
        ContextBuildingsPlan = contextBuildingsPlan ?? throw new ArgumentNullException(nameof(contextBuildingsPlan));
        ShellImportPlan = shellImportPlan ?? throw new ArgumentNullException(nameof(shellImportPlan));
        VerticalImportPlan = verticalImportPlan ?? throw new ArgumentNullException(nameof(verticalImportPlan));
        OrderedStepIds = orderedStepIds ?? Array.Empty<string>();
        Warnings = warnings ?? Array.Empty<string>();
        DxfOutputDirectory = dxfOutputDirectory ?? string.Empty;
        LegacyFilesForCleanup = legacyFilesForCleanup ?? Array.Empty<string>();
        HandoverFrame = handoverFrame ?? HandoverFrameRevision.For(coordinatePlan, existingAdoptedAnchor: null);
        V2HandoverPlans = Array.AsReadOnly(v2HandoverPlans?.ToArray() ?? Array.Empty<ProjectedHandoverV2Plan>());
    }

    public KanizuBootstrapManifest Manifest { get; }

    public KanizuBootstrapResolvedPaths Paths { get; }

    public KanizuBootstrapSyncMode Mode { get; }

    public BootstrapTemplatePlan TemplatePlan { get; }

    public BootstrapCoordinateSetupPlan CoordinatePlan { get; }

    public IReadOnlyList<BootstrapLevelSyncItem> Levels { get; }

    public BootstrapDxfLinkPlan SiteMapDxfPlan { get; }

    public IReadOnlyList<BootstrapDxfLinkPlan> FloorGdbDxfPlans { get; }

    public BootstrapContextBuildingsPlan ContextBuildingsPlan { get; }

    public BootstrapHandoverStepPlan ShellImportPlan { get; }

    public BootstrapHandoverStepPlan VerticalImportPlan { get; }

    public IReadOnlyList<string> OrderedStepIds { get; }

    public IReadOnlyList<string> Warnings { get; }

    public string DxfOutputDirectory { get; }

    public IReadOnlyList<string> LegacyFilesForCleanup { get; }

    /// <summary>Placement frame v2 handover bindings are compared against and stamped with.</summary>
    public HandoverFrameRevision HandoverFrame { get; }

    public IReadOnlyList<ProjectedHandoverV2Plan> V2HandoverPlans { get; }
    public bool RequiresPlannedDeletionsToApply => V2HandoverPlans.Any(p => p.RequiresPlannedDeletionsToApply);

    public KanizuBootstrapSyncPlan WithV2Plans(IReadOnlyList<ProjectedHandoverV2Plan> plans) => new(
        Manifest, Paths, Mode, TemplatePlan, CoordinatePlan, Levels, SiteMapDxfPlan, FloorGdbDxfPlans,
        ContextBuildingsPlan, ShellImportPlan, VerticalImportPlan, OrderedStepIds, Warnings, DxfOutputDirectory,
        LegacyFilesForCleanup, HandoverFrame, plans);
}
