using System;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>
/// Payload of the <c>bootstrapSync.inspect</c> and <c>bootstrapSync.run</c> requests. Inspect binds to
/// <see cref="DocumentId"/> and <see cref="Revision"/> from <c>project.getSnapshot</c>. Run needs only
/// <see cref="PlanId"/>; any manifest path or option it repeats must equal the reviewed ones.
/// </summary>
[TsExport]
public sealed class BootstrapSyncRequest
{
    public string ManifestPath { get; set; } = string.Empty;

    /// <summary>The one-use plan id a successful inspect returned. Required by run.</summary>
    public string? PlanId { get; set; }

    /// <summary>The live document token the client reviewed. Required by inspect.</summary>
    public string? DocumentId { get; set; }

    /// <summary>The project revision the client reviewed. Required by inspect.</summary>
    public long? Revision { get; set; }

    public string? DxfOutputDirectory { get; set; }

    public bool? IncludeSiteMapDxf { get; set; }

    public bool? IncludeFloorGdbDxfs { get; set; }

    public bool? IncludeContextBuildings3D { get; set; }

    public bool? IncludeShellImport { get; set; }

    public bool? IncludeVerticalImport { get; set; }

    public bool? AllowProjectAdoption { get; set; }

    public bool? AllowPlannedDeletions { get; set; }

    public bool? AllowCrsChange { get; set; }

    public bool? AllowLevelMetadataOverwrite { get; set; }

    public bool? AllowReanchor { get; set; }

    public double? ContextBuildingsMaxRadiusMeters { get; set; }

    public double? ContextBuildingsMinAreaSqMeters { get; set; }

    public int? ContextBuildingsMaxCount { get; set; }
}

[TsExport]
public sealed class BootstrapCreateInspectRequest
{
    public string ManifestPath { get; set; } = string.Empty;
    public string? ExplicitTemplatePath { get; set; }
    public string? DxfOutputDirectory { get; set; }
    public string? SaveAsRvtPath { get; set; }
    public bool? IncludeSiteMapDxf { get; set; }
    public bool? IncludeFloorGdbDxfs { get; set; }
    public bool? IncludeContextBuildings3D { get; set; }
    public bool? IncludeShellImport { get; set; }
    public bool? IncludeVerticalImport { get; set; }
    public double? ContextBuildingsMaxRadiusMeters { get; set; }
    public double? ContextBuildingsMinAreaSqMeters { get; set; }
    public int? ContextBuildingsMaxCount { get; set; }
}

[TsExport]
public sealed class BootstrapCreateRunRequest
{
    public string PlanId { get; set; } = string.Empty;
    public string SaveAsRvtPath { get; set; } = string.Empty;
}

[TsExport]
public sealed class BootstrapTemplateSeedPreview
{
    public string? Path { get; set; }
    public string? FileName { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public bool IsStarterKit { get; set; }
    public bool IsFallbackGeneric { get; set; }
    public bool IsProvisional { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? ResolutionError { get; set; }
}

/// <summary>One planned station level summary in <see cref="BootstrapSyncInspectResponse"/>.</summary>
[TsExport]
public sealed class BootstrapSyncLevelPlanItem
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int Ordinal { get; set; }

    public double ElevationTpM { get; set; }

    public double InternalElevationM { get; set; }

    public string Action { get; set; } = string.Empty;

    public string MatchMethod { get; set; } = string.Empty;

    public bool NeedsFloorPlanView { get; set; }
}

/// <summary>Planned site-map DXF summary in <see cref="BootstrapSyncInspectResponse"/>.</summary>
[TsExport]
public sealed class BootstrapSyncSiteMapDxfPlan
{
    public string Action { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string OutputPath { get; set; } = string.Empty;

    public bool ThisViewOnly { get; set; }

    public bool IsMigrationFromLegacyBundleDir { get; set; }

    public string? LegacySourcePath { get; set; }
}

/// <summary>Planned per-floor 2D GDB DXF summary in <see cref="BootstrapSyncInspectResponse"/>.</summary>
[TsExport]
public sealed class BootstrapSyncFloorGdbDxfPlan
{
    public string? LevelName { get; set; }

    public string Action { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string OutputPath { get; set; } = string.Empty;

    public bool ThisViewOnly { get; set; }

    public bool IsMigrationFromLegacyBundleDir { get; set; }

    public string? LegacySourcePath { get; set; }
}

/// <summary>Planned 3D surrounding context buildings summary in <see cref="BootstrapSyncInspectResponse"/>.</summary>
[TsExport]
public sealed class BootstrapSyncContextBuildingsPlan
{
    public string ElementName { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public int BuildingCount { get; set; }

    public int SkippedByCap { get; set; }
}

[TsExport]
public sealed class BootstrapSyncDeletionItem
{
    public string SyncKey { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string DiagnosticId { get; set; } = string.Empty;
    public string LevelName { get; set; } = string.Empty;
    /// <summary>Physical Revit elements owned by this binding.</summary>
    public int ElementCount { get; set; }
}

[TsExport]
public sealed class BootstrapSyncPreservedItem
{
    public string SyncKey { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string DiagnosticId { get; set; } = string.Empty;
    public string LevelName { get; set; } = string.Empty;
    public int ElementCount { get; set; }
    public string ReasonCode { get; set; } = string.Empty;
    public string ReasonDetail { get; set; } = string.Empty;
}

/// <summary>Response of the <c>bootstrapSync.inspect</c> request.</summary>
[TsExport]
public sealed class BootstrapSyncInspectResponse : BootstrapPlanSummary
{
    /// <summary>Opaque one-use id of the reviewed plan; pass it to <c>bootstrapSync.run</c>.</summary>
    public string PlanId { get; set; } = string.Empty;

    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }

    public string[] LegacyFilesForCleanup { get; set; } = Array.Empty<string>();
    public bool AllowPlannedDeletions { get; set; }
    public bool RequiresPlannedDeletionsToApply { get; set; }
    public string? ApplyBlockedReason { get; set; }
    public int EligibleDeleteCount { get; set; }
    public int EligibleDeleteElementCount { get; set; }
    public int PlannedDeleteCount { get; set; }
    public int PlannedDeleteElementCount { get; set; }
    public BootstrapSyncDeletionItem[] EligibleDeletions { get; set; } = Array.Empty<BootstrapSyncDeletionItem>();
    public BootstrapSyncPreservedItem[] PreservedOmittedItems { get; set; } = Array.Empty<BootstrapSyncPreservedItem>();
}

[TsExport]
public sealed class BootstrapCreateInspectResponse : BootstrapPlanSummary
{
    public string? PlanId { get; set; }
    public string DefaultRvtFileName { get; set; } = string.Empty;
    public string? SaveAsRvtPath { get; set; }
    public BootstrapTemplateSeedPreview TemplateSeed { get; set; } = new();
}

public abstract class BootstrapPlanSummary
{
    public string StationId { get; set; } = string.Empty;

    public string? StationUuid { get; set; }

    public string StationName { get; set; } = string.Empty;

    public string? StationNameJa { get; set; }

    public string? ModelId { get; set; }

    public int? AnchorRevision { get; set; }

    public string DxfOutputDirectory { get; set; } = string.Empty;

    public string CoordinateAction { get; set; } = string.Empty;

    public int ProjectEpsg { get; set; }

    public int? VerticalDatumEpsg { get; set; }

    public string? NorthReference { get; set; }

    public string[] OrderedSteps { get; set; } = Array.Empty<string>();

    public BootstrapSyncLevelPlanItem[] Levels { get; set; } = Array.Empty<BootstrapSyncLevelPlanItem>();

    public BootstrapSyncSiteMapDxfPlan SiteMapDxf { get; set; } = new();

    public BootstrapSyncFloorGdbDxfPlan[] FloorGdbDxfs { get; set; } = Array.Empty<BootstrapSyncFloorGdbDxfPlan>();

    public BootstrapSyncContextBuildingsPlan ContextBuildings3D { get; set; } = new();

    public string ShellImportAction { get; set; } = string.Empty;

    public string VerticalImportAction { get; set; } = string.Empty;

    public string[] Warnings { get; set; } = Array.Empty<string>();
}

/// <summary>One step execution summary in <see cref="BootstrapSyncRunResponse"/>.</summary>
[TsExport]
public sealed class BootstrapSyncStepSummary
{
    public string StepId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;
}

/// <summary>Response of the <c>bootstrapSync.run</c> request.</summary>
[TsExport]
public sealed class BootstrapSyncRunResponse
{
    public bool Succeeded { get; set; }

    public string? FailureReason { get; set; }

    public string StationId { get; set; } = string.Empty;

    public string? StationUuid { get; set; }

    public string StationName { get; set; } = string.Empty;

    public string? ModelId { get; set; }

    public string DocumentTitle { get; set; } = string.Empty;

    public string? SavedRvtPath { get; set; }

    public string DxfOutputDirectory { get; set; } = string.Empty;

    public int ProjectEpsg { get; set; }

    public int LevelsCreated { get; set; }

    public int LevelsReused { get; set; }

    public int FloorPlanViewsCreated { get; set; }

    public int DxfLinksCreated { get; set; }

    public int DxfLinksReloaded { get; set; }

    public int ContextBuildingsExtruded { get; set; }

    public bool ContextBuildingsReplaced { get; set; }

    public int ShellElementsCreated { get; set; }

    public int ShellElementsUpdated { get; set; }
    public int ShellElementsDeleted { get; set; }
    public int VerticalElementsDeleted { get; set; }
    public int ShellRevitElementsDeleted { get; set; }
    public int VerticalRevitElementsDeleted { get; set; }

    public int VerticalElementsCreated { get; set; }

    public int VerticalElementsUpdated { get; set; }

    public string[] LegacyFilesForCleanup { get; set; } = Array.Empty<string>();

    public string? PreservedDxfBackupDirectory { get; set; }

    public BootstrapSyncStepSummary[] Steps { get; set; } = Array.Empty<BootstrapSyncStepSummary>();

    public string[] Warnings { get; set; } = Array.Empty<string>();
}
