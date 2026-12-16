using System;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

[TsExport]
public sealed class NewProjectGetStateRequest { }

[TsExport]
public sealed class NewProjectLevelItem
{
    public string Name { get; set; } = string.Empty;
    public int Ordinal { get; set; }
    public double ElevationMeters { get; set; }
    public string? ShortName { get; set; }
}

[TsExport]
public sealed class NewProjectStaleFinding
{
    public string Kind { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

[TsExport]
public sealed class NewProjectStaleIdentity
{
    public bool HasStaleIdentity { get; set; }
    public bool IsShowcaseModel { get; set; }
    public NewProjectStaleFinding[] Findings { get; set; } = Array.Empty<NewProjectStaleFinding>();
}

[TsExport]
public sealed class NewProjectStateResponse
{
    public bool HasEditableActiveDocument { get; set; }
    public string? DocumentId { get; set; }
    public long Revision { get; set; }
    public string? DocumentTitle { get; set; }
    public bool IsWorkshared { get; set; }
    public string RevitYear { get; set; } = string.Empty;
    public string KitVersion { get; set; } = string.Empty;
    public string? DefaultTemplatePath { get; set; }
    public string DefaultStarterKitOutputDir { get; set; } = string.Empty;
    public string DefaultMode { get; set; } = string.Empty;
    public string InitialStationName { get; set; } = string.Empty;
    public bool InitialEnableWorksharing { get; set; }
    public NewProjectLevelItem[] DefaultLevels { get; set; } = Array.Empty<NewProjectLevelItem>();
    public NewProjectStaleIdentity StaleIdentity { get; set; } = new();
}

[TsExport]
public class NewProjectValidateRequest
{
    public string InitializationMode { get; set; } = string.Empty;
    public string? TemplatePath { get; set; }
    public string StationName { get; set; } = string.Empty;
    public string? StationCode { get; set; }
    public string? BuildingSlug { get; set; }
    public string FederationMode { get; set; } = string.Empty;
    public string? HubModelId { get; set; }
    public NewProjectLevelItem[] Levels { get; set; } = Array.Empty<NewProjectLevelItem>();
    public bool EnableWorksharing { get; set; }
    public bool CreateExportPlanViews { get; set; }
    public bool CreateWorkingPlanViews { get; set; }
    public bool CreateAreaPlanViews { get; set; }
    public bool ClearStaleIdentity { get; set; }
}

[TsExport]
public sealed class NewProjectRunRequest : NewProjectValidateRequest
{
    public string? SaveAsRvtPath { get; set; }
    public string? DocumentId { get; set; }
    public long? Revision { get; set; }
}

[TsExport]
public sealed class NewProjectValidationItem
{
    public string Severity { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Field { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

[TsExport]
public sealed class NewProjectValidateResponse
{
    public bool IsValid { get; set; }
    public string ProjectKey { get; set; } = string.Empty;
    public string SuggestedRvtFileName { get; set; } = string.Empty;
    public int PlannedViewCount { get; set; }
    public int PlannedWorksetCount { get; set; }
    public NewProjectValidationItem[] Errors { get; set; } = Array.Empty<NewProjectValidationItem>();
    public NewProjectValidationItem[] Warnings { get; set; } = Array.Empty<NewProjectValidationItem>();
    public NewProjectStaleIdentity StaleIdentity { get; set; } = new();
}

[TsExport]
public sealed class NewProjectGenerateStarterKitRequest
{
    public string OutputDirectory { get; set; } = string.Empty;
}

[TsExport]
public sealed class NewProjectGenerateStarterKitResponse
{
    public string TemplatePath { get; set; } = string.Empty;
    public string TemplateFileName { get; set; } = string.Empty;
    public string OutputDirectory { get; set; } = string.Empty;
    public int FamilyCount { get; set; }
}

[TsExport]
public sealed class NewProjectInitializedLevel
{
    public string LevelName { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public int Ordinal { get; set; }
    public double ElevationMeters { get; set; }
    public string LevelId { get; set; } = string.Empty;
    public bool WasCreated { get; set; }
}

[TsExport]
public sealed class NewProjectRunResponse
{
    public string ModelId { get; set; } = string.Empty;
    public string DocumentTitle { get; set; } = string.Empty;
    public bool CreatedFromTemplate { get; set; }
    public string? SavedRvtPath { get; set; }
    public bool OpenedInRevit { get; set; }
    public string ModelRole { get; set; } = string.Empty;
    public string KitVersion { get; set; } = string.Empty;
    public int GisStandardVersion { get; set; }
    public bool PostInitReady { get; set; }
    public string[] PostInitReadinessFailures { get; set; } = Array.Empty<string>();
    public string? TemplateSeedSummary { get; set; }
    public bool StaleIdentityCleared { get; set; }
    public bool WorksharingEnabled { get; set; }
    public NewProjectInitializedLevel[] Levels { get; set; } = Array.Empty<NewProjectInitializedLevel>();
    public string[] CreatedWorksets { get; set; } = Array.Empty<string>();
    public string[] CreatedViews { get; set; } = Array.Empty<string>();
    public string[] Warnings { get; set; } = Array.Empty<string>();
}
