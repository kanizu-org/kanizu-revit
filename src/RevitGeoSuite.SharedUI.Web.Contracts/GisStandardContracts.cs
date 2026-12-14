using System;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Payload of a GIS standard call with nothing to choose.</summary>
[TsExport]
public sealed class GisStandardEmptyRequest
{
}

/// <summary>The audit. With a station folder, the station-specific rules are read from it instead of the folder the model records, as a send to that folder will export with them.</summary>
[TsExport]
public sealed class GisStandardInspectRequest
{
    public string StationFolder { get; set; } = string.Empty;

    /// <summary>Optional readiness mode override: "project" or "template". Empty/null auto-detects from the active model.</summary>
    public string? Mode { get; set; }
}

/// <summary>Payload of <c>gisStandard.setup</c>.</summary>
[TsExport]
public sealed class GisStandardSetupRequest
{
    /// <summary>The <see cref="GisStandardInspectResponse.ReviewStamp"/> or <see cref="GisTemplateReadinessResponse.ReviewStamp"/> of the check this repair was chosen in. Missing or stale refuses with <c>GIS_STANDARD_REVIEW_STALE</c> before any edit.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>Payload of <c>gisStandard.prepareTemplate</c>. Optional <see cref="DocumentKey"/> names the model the page showed; <see cref="ReviewStamp"/> binds the check itself.</summary>
[TsExport]
public sealed class GisStandardPrepareTemplateRequest
{
    public string? DocumentKey { get; set; }

    /// <summary>The <see cref="GisStandardInspectResponse.ReviewStamp"/> or <see cref="GisTemplateReadinessResponse.ReviewStamp"/> of the check this repair was chosen in. Missing or stale refuses with <c>GIS_STANDARD_REVIEW_STALE</c> before any edit.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>One missing or attention-needed template prerequisite surfaced before GIS/GDB import.</summary>
[TsExport]
public sealed class GisTemplateReadinessItem
{
    /// <summary>standard-version, shared-parameters, gis-materials, standard-floor-types, view-template-export-plan, qa-schedules, model-id, or gis-area-scheme.</summary>
    public string Id { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    /// <summary>fail or warn.</summary>
    public string Severity { get; set; } = string.Empty;

    public bool FixableByPrepare { get; set; }
}

/// <summary>Compact pre-flight Kanizu template readiness summary for GIS/GDB import workflows.</summary>
[TsExport]
public sealed class GisTemplateReadinessResponse
{
    public string DocumentKey { get; set; } = string.Empty;

    public string DocumentTitle { get; set; } = string.Empty;

    /// <summary>ready, needs_attention, or not_prepared.</summary>
    public string Status { get; set; } = string.Empty;

    public bool IsReady { get; set; }

    public bool CanPrepareTemplate { get; set; }

    public bool IsReadOnly { get; set; }

    public bool HasGisAreaScheme { get; set; }

    public bool MissingGisAreaScheme { get; set; }

    public int PrepareStepCount { get; set; }

    public GisTemplateReadinessItem[] MissingItems { get; set; } = Array.Empty<GisTemplateReadinessItem>();

    /// <summary>Opaque stamp of the open document and revision this was read at. Echo it on the repair the user chooses from it.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>Where the active model stands against the Kanizu GIS standard, and what the tools would change.</summary>
[TsExport]
public sealed class GisStandardInspectResponse
{
    public string DocumentKey { get; set; } = string.Empty;

    public string DocumentTitle { get; set; } = string.Empty;

    /// <summary>The standard version this RevitGeoSuite ships.</summary>
    public int StandardVersion { get; set; }

    /// <summary>The model's <c>gis_standard_version</c>; empty when it was never set up.</summary>
    public string ModelVersion { get; set; } = string.Empty;

    /// <summary>The export's own check: one line on whether the model exports.</summary>
    public string ExportSummary { get; set; } = string.Empty;

    /// <summary>The export check's issues that stop the export.</summary>
    public string[] ExportBlockers { get; set; } = Array.Empty<string>();

    public GisAuditFindingItem[] Findings { get; set; } = Array.Empty<GisAuditFindingItem>();

    /// <summary>Set up model's preview, one line per change; empty when the model is on the standard.</summary>
    public string[] SetupLines { get; set; } = Array.Empty<string>();

    public GisFloorTypeProposalItem[] Proposals { get; set; } = Array.Empty<GisFloorTypeProposalItem>();

    /// <summary>Floor types that need a category but match no standard type.</summary>
    public GisUnmatchedFloorTypeItem[] Unmatched { get; set; } = Array.Empty<GisUnmatchedFloorTypeItem>();

    /// <summary>Why Fix floor types cannot write yet, such as gis_category not bound; empty when it can.</summary>
    public string FixBlocker { get; set; } = string.Empty;

    /// <summary>Structured Template / Project readiness checklist evaluated for the active document.</summary>
    public GisReadinessSummary? Readiness { get; set; }

    /// <summary>Opaque stamp of the open document and revision this was read at. Echo it on the repair the user chooses from it.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>Structured readiness checklist summary for Template or Project mode.</summary>
[TsExport]
public sealed class GisReadinessSummary
{
    public int ApplicableCount { get; set; }

    public bool CanFixFloorTypes { get; set; }

    public bool CanPrepareTemplate { get; set; }

    public bool CanSetupModel { get; set; }

    public int FailCount { get; set; }

    public GisReadinessGroup[] Groups { get; set; } = Array.Empty<GisReadinessGroup>();

    public bool IsReady { get; set; }

    /// <summary>Active evaluation mode: project or template.</summary>
    public string Mode { get; set; } = string.Empty;

    public int NotApplicableCount { get; set; }

    public int PassCount { get; set; }

    /// <summary>Preview lines for QA schedules and export view template changes beyond Set up model.</summary>
    public string[] PrepareTemplateLines { get; set; } = Array.Empty<string>();

    public int ScorePercent { get; set; }

    /// <summary>Auto-detected mode from document (.rte or empty model -> template, otherwise project).</summary>
    public string SuggestedMode { get; set; } = string.Empty;

    public int WarnCount { get; set; }
}

/// <summary>One expandable group in the readiness checklist.</summary>
[TsExport]
public sealed class GisReadinessGroup
{
    public int FailCount { get; set; }

    public string Id { get; set; } = string.Empty;

    public GisReadinessItem[] Items { get; set; } = Array.Empty<GisReadinessItem>();

    public int NotApplicableCount { get; set; }

    public int PassCount { get; set; }

    /// <summary>pass, warn, fail or not_applicable.</summary>
    public string Status { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public int WarnCount { get; set; }
}

/// <summary>One individual readiness check item.</summary>
[TsExport]
public sealed class GisReadinessItem
{
    /// <summary>none, prepareTemplate, setupModel or fixFloorTypes.</summary>
    public string Action { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    public long[] ElementIds { get; set; } = Array.Empty<long>();

    public string Id { get; set; } = string.Empty;

    /// <summary>pass, warn, fail or not_applicable.</summary>
    public string Status { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
}

/// <summary>Payload of <c>gisStandard.validateRfaFolder</c>: folder containing .rfa family files.</summary>
[TsExport]
public sealed class GisRfaValidationRequest
{
    public string FolderPath { get; set; } = string.Empty;
}

/// <summary>One family type result from validating a folder of .rfa files.</summary>
[TsExport]
public sealed class GisRfaValidationItem
{
    public string Category { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    public string FamilyName { get; set; } = string.Empty;

    public string FilePath { get; set; } = string.Empty;

    /// <summary>pass, warn or fail.</summary>
    public string Status { get; set; } = string.Empty;
}

/// <summary>Results of validating .rfa files in a folder against standards/families.json and door rules.</summary>
[TsExport]
public sealed class GisRfaValidationResponse
{
    public int FailCount { get; set; }

    public string FolderPath { get; set; } = string.Empty;

    public int InspectedFileCount { get; set; }

    public GisRfaValidationItem[] Items { get; set; } = Array.Empty<GisRfaValidationItem>();

    public int PassCount { get; set; }

    public int TotalFilesFound { get; set; }

    public bool Truncated { get; set; }

    public int WarnCount { get; set; }
}

/// <summary>One audit finding: something that would need fixing by hand after a GDB export.</summary>
[TsExport]
public sealed class GisAuditFindingItem
{
    /// <summary>error, warning or info.</summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary>standard, parameters, floor types, floors, levels, families or network.</summary>
    public string Topic { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public long[] ElementIds { get; set; } = Array.Empty<long>();

    /// <summary>The one-click repair: empty, or resetFloorType (write the standard type's values back).</summary>
    public string Fix { get; set; } = string.Empty;

    /// <summary>The element the repair changes, such as the floor type to reset; 0 without one.</summary>
    public long FixTargetId { get; set; }
}

/// <summary>Payload of <c>gisStandard.resetFloorType</c>: the floor type with a standard name to reset.</summary>
[TsExport]
public sealed class GisResetFloorTypeRequest
{
    public long FloorTypeId { get; set; }

    /// <summary>The <see cref="GisStandardInspectResponse.ReviewStamp"/> or <see cref="GisTemplateReadinessResponse.ReviewStamp"/> of the check this repair was chosen in. Missing or stale refuses with <c>GIS_STANDARD_REVIEW_STALE</c> before any edit.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>Fix floor types' proposal: give a floor type the category of the standard type it matches.</summary>
[TsExport]
public sealed class GisFloorTypeProposalItem
{
    public long FloorTypeId { get; set; }

    public string FloorTypeName { get; set; } = string.Empty;

    public int FloorCount { get; set; }

    public string StandardTypeName { get; set; } = string.Empty;

    public string GisCategory { get; set; } = string.Empty;

    public string GisRestriction { get; set; } = string.Empty;

    public string Material { get; set; } = string.Empty;

    /// <summary>The standard name Fix floor types renames the floor type to; empty when the name stays.</summary>
    public string NewName { get; set; } = string.Empty;

    /// <summary>name (the zone names are equal), oldName (a former name) or words (words in the name).</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A floor type that needs a category but matches no standard type.</summary>
[TsExport]
public sealed class GisUnmatchedFloorTypeItem
{
    public long FloorTypeId { get; set; }

    public string Name { get; set; } = string.Empty;

    public long[] FloorIds { get; set; } = Array.Empty<long>();
}

/// <summary>One accepted proposal: a floor type and the standard type it becomes.</summary>
[TsExport]
public sealed class GisAcceptedProposal
{
    public long FloorTypeId { get; set; }

    public string StandardTypeName { get; set; } = string.Empty;
}

/// <summary>Payload of <c>gisStandard.fixFloorTypes</c>: the proposals the user accepted.</summary>
[TsExport]
public sealed class GisFixFloorTypesRequest
{
    public GisAcceptedProposal[] Accepted { get; set; } = Array.Empty<GisAcceptedProposal>();

    /// <summary>The <see cref="GisStandardInspectResponse.ReviewStamp"/> or <see cref="GisTemplateReadinessResponse.ReviewStamp"/> of the check this repair was chosen in. Missing or stale refuses with <c>GIS_STANDARD_REVIEW_STALE</c> before any edit.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>What <c>gisStandard.setup</c> or <c>gisStandard.fixFloorTypes</c> changed, one line per change.</summary>
[TsExport]
public sealed class GisStandardApplyResponse
{
    /// <summary>After a drift write, the stamp the next inspect must match to retain unsubmitted choices.</summary>
    public string? ExpectedReviewStamp { get; set; }

    public string[] Log { get; set; } = Array.Empty<string>();

    /// <summary>Accepted changes that no longer apply to the model as it is now, one line each.</summary>
    public string[] Skipped { get; set; } = Array.Empty<string>();
}

/// <summary>Payload of <c>gisStandard.select</c>: the elements to select and show in Revit.</summary>
[TsExport]
public sealed class GisSelectElementsRequest
{
    public long[] ElementIds { get; set; } = Array.Empty<long>();
}

/// <summary>How many of the requested elements are still in the model and now selected.</summary>
[TsExport]
public sealed class GisSelectElementsResponse
{
    public int Selected { get; set; }
}

/// <summary>One cell the edited Parameters CSV changes.</summary>
[TsExport]
public sealed class GisParameterChangeItem
{
    public string ElementId { get; set; } = string.Empty;

    /// <summary>floor, room, stair, family or level.</summary>
    public string Kind { get; set; } = string.Empty;

    public string Column { get; set; } = string.Empty;

    public string OldValue { get; set; } = string.Empty;

    public string NewValue { get; set; } = string.Empty;
}

/// <summary>Where <c>gisParameters.write</c> wrote the table; Path is empty when the user cancelled.</summary>
[TsExport]
public sealed class GisParametersWriteResponse
{
    public string Path { get; set; } = string.Empty;

    public int RowCount { get; set; }
}

/// <summary>What the CSV the user picked would change; Path is empty when the user cancelled.</summary>
[TsExport]
public sealed class GisParametersReadResponse
{
    public string Path { get; set; } = string.Empty;

    public int RowCount { get; set; }

    public GisParameterChangeItem[] Changes { get; set; } = Array.Empty<GisParameterChangeItem>();

    /// <summary>Rows and cells that will not be written, one line each.</summary>
    public string[] Problems { get; set; } = Array.Empty<string>();
}

/// <summary>Payload of <c>gisParameters.apply</c>: the changes the user kept ticked.</summary>
[TsExport]
public sealed class GisParametersApplyRequest
{
    public GisParameterChangeItem[] Changes { get; set; } = Array.Empty<GisParameterChangeItem>();
}

/// <summary>Payload of <c>gisDrift.inspect</c>: the station folder's drift file, a path read before, or a file the user picks.</summary>
[TsExport]
public sealed class GisDriftInspectRequest
{
    /// <summary>A drift file to read again; empty for the station folder's file.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>True to let the user pick a drift file.</summary>
    public bool Pick { get; set; }
}

/// <summary>How many GDB edits in the model's own drift file the model does not match yet.</summary>
[TsExport]
public sealed class GisDriftWaitingResponse
{
    /// <summary>Value changes, rows to change by hand and shapes still waiting; 0 when there is no drift file.</summary>
    public int Count { get; set; }

    /// <summary>The drift file counted; empty when the model has none.</summary>
    public string Path { get; set; } = string.Empty;
}

/// <summary>The GDB edits a drift file holds for the open model.</summary>
[TsExport]
public sealed class GisDriftInspectResponse
{
    /// <summary>True when the user closed the file picker; nothing else is set.</summary>
    public bool Cancelled { get; set; }

    /// <summary>station (Kanizu's file for this model), picked (chosen by hand) or none (no file yet).</summary>
    public string Source { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string DocumentTitle { get; set; } = string.Empty;

    /// <summary>The open model's key (its model id in lower case); empty when it has none yet.</summary>
    public string ModelKey { get; set; } = string.Empty;

    /// <summary>The model the drift file was written for.</summary>
    public string FileModel { get; set; } = string.Empty;

    public string StationFolder { get; set; } = string.Empty;

    /// <summary>Where Kanizu writes this model's drift file; empty without a model id and station folder.</summary>
    public string ExpectedPath { get; set; } = string.Empty;

    public string AppliedVersion { get; set; } = string.Empty;

    public GisDriftChangeItem[] Changes { get; set; } = Array.Empty<GisDriftChangeItem>();

    /// <summary>Shape edits the page can apply, each previewed before anything changes.</summary>
    public GisShapeEditItem[] Shapes { get; set; } = Array.Empty<GisShapeEditItem>();

    /// <summary>The standard floor types this model has, for the page to offer on a hand-drawn unit; empty when no shape edit creates a floor.</summary>
    public string[] ShapeFloorTypes { get; set; } = Array.Empty<string>();

    /// <summary>Rows and shape edits that cannot be applied, one line each.</summary>
    public string[] Problems { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Opaque stamp of this review: the open document, the project revision, the station and model, the file's
    /// path and the exact bytes read. Set on every inspect that read a file; null when the picker was cancelled
    /// or there is no file. <c>gisDrift.apply</c>, <c>gisDrift.keep</c> and <c>gisDrift.applyShapes</c> must
    /// echo it; a missing or outdated stamp is refused with <c>GIS_DRIFT_REVIEW_STALE</c> before anything is written.
    /// </summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>One shape edit from the GDB: the floor's outline now and the GDB's, in model metres for the page's drawing.</summary>
[TsExport]
public sealed class GisShapeEditItem
{
    /// <summary>The floor's UniqueId: what the page sends back to show or apply the edit.</summary>
    public string UniqueId { get; set; } = string.Empty;

    /// <summary>reshape, split, merge or create</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>A split's floors once applied (the kept floor and each new one); a merge's floors before it (the kept floor and each one deleted); 1 for a reshape.</summary>
    public int Floors { get; set; } = 1;

    public long ElementId { get; set; }

    /// <summary>The unit's name, or its unique id.</summary>
    public string Feature { get; set; } = string.Empty;

    /// <summary>For a create: the standard floor type its GDB category and restriction name; empty when the page has to ask.</summary>
    public string TypeName { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    /// <summary>The floor's outline now, and a merge's floors to delete: rings of [x, y] in metres, model coordinates.</summary>
    public double[][][] Before { get; set; } = Array.Empty<double[][]>();

    /// <summary>The GDB's outline, and a split's new floors: rings of [x, y] in metres, model coordinates.</summary>
    public double[][][] After { get; set; } = Array.Empty<double[][]>();
}

/// <summary>Payload of <c>gisDrift.showShape</c>: draw one edit's outlines over the floor's plan in Revit.</summary>
[TsExport]
public sealed class GisShapeShowRequest
{
    public string Path { get; set; } = string.Empty;

    public string UniqueId { get; set; } = string.Empty;
}

/// <summary>Where the outlines were drawn.</summary>
[TsExport]
public sealed class GisShapeShowResponse
{
    /// <summary>The plan view the outlines are drawn in; empty when no plan shows the floor's level.</summary>
    public string View { get; set; } = string.Empty;
}

/// <summary>Payload of <c>gisDrift.applyShapes</c>: the drift file and the shape edits the user kept ticked, by floor UniqueId.</summary>
[TsExport]
public sealed class GisShapeApplyRequest
{
    public string Path { get; set; } = string.Empty;

    public string[] UniqueIds { get; set; } = Array.Empty<string>();

    /// <summary>The floor type the user picked for each hand-drawn unit, by its key.</summary>
    public GisShapeTypeChoice[] Types { get; set; } = Array.Empty<GisShapeTypeChoice>();

    /// <summary>The <see cref="GisDriftInspectResponse.ReviewStamp"/> of the review these edits were chosen in.</summary>
    public string? ReviewStamp { get; set; }
}

/// <summary>A floor type picked on the page for one hand-drawn unit.</summary>
[TsExport]
public sealed class GisShapeTypeChoice
{
    public string UniqueId { get; set; } = string.Empty;

    public string TypeName { get; set; } = string.Empty;
}

/// <summary>One GDB value to accept into one Revit parameter.</summary>
[TsExport]
public sealed class GisDriftChangeItem
{
    public string UniqueId { get; set; } = string.Empty;

    /// <summary>unit, fixture, level, ...</summary>
    public string Layer { get; set; } = string.Empty;

    /// <summary>The GDB field.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>The feature's name, or its unique id.</summary>
    public string Feature { get; set; } = string.Empty;

    public string Parameter { get; set; } = string.Empty;

    /// <summary>instance or type; a type parameter changes every element of the type.</summary>
    public string Binding { get; set; } = string.Empty;

    public string OldValue { get; set; } = string.Empty;

    public string NewValue { get; set; } = string.Empty;

    /// <summary>Revit changed the field too since the last apply; starts unticked.</summary>
    public bool Conflict { get; set; }

    public string Label { get; set; } = string.Empty;
}

/// <summary>
/// Payload of <c>gisDrift.apply</c> (Accept GDB) and <c>gisDrift.keep</c> (Keep Revit's): the drift file and
/// the value rows given that one choice, each with the Revit value and GDB value the review showed.
/// </summary>
[TsExport]
public sealed class GisDriftApplyRequest
{
    public string Path { get; set; } = string.Empty;

    public GisDriftChangeItem[] Changes { get; set; } = Array.Empty<GisDriftChangeItem>();

    /// <summary>The <see cref="GisDriftInspectResponse.ReviewStamp"/> of the review these rows were chosen in.</summary>
    public string? ReviewStamp { get; set; }
}

[TsExport]
public sealed class GisNetworkShowRequest
{
    /// <summary>True to draw the network in the review views, false to hide it.</summary>
    public bool Show { get; set; }
}

/// <summary>Kanizu's walking network for this model: where the file is, what it holds and whether it is drawn.</summary>
[TsExport]
public sealed class GisNetworkResponse
{
    public string DocumentTitle { get; set; } = string.Empty;

    /// <summary>none (no file, or no model id or station folder), unreadable, or station.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Where Kanizu writes the file for this model; empty without a model id or station folder.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Why the file could not be read.</summary>
    public string Problem { get; set; } = string.Empty;

    /// <summary>Why the file is not drawn in this model, such as another CRS.</summary>
    public string Refused { get; set; } = string.Empty;

    public string BasedOn { get; set; } = string.Empty;

    public string WrittenUtc { get; set; } = string.Empty;

    public string Kanizu { get; set; } = string.Empty;

    public int Links { get; set; }

    public int Connectors { get; set; }

    /// <summary>Findings drawn on a floor.</summary>
    public int Findings { get; set; }

    /// <summary>Links, connectors and findings on a level_id no level of this model has.</summary>
    public int UnknownLevel { get; set; }

    /// <summary>What Kanizu left out because its floor has no level of this model.</summary>
    public int NotShown { get; set; }

    public bool Shown { get; set; }

    /// <summary>Every finding in the file, in the audit's words.</summary>
    public GisAuditFindingItem[] Items { get; set; } = Array.Empty<GisAuditFindingItem>();
}
