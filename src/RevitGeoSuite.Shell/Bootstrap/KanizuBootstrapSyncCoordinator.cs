using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.Plateau.Tiles3D;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.Core.Storage;
using RevitGeoSuite.Core.Workflow;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.ShellImport;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Core.VerticalImport;
using RevitGeoSuite.FloorPlanExport.GisTools;
using RevitGeoSuite.FloorPlanExport.StarterKit;
using RevitGeoSuite.PlateauImport;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using RevitTransaction = Autodesk.Revit.DB.Transaction;

namespace RevitGeoSuite.Shell.Bootstrap;

/// <summary>One step's execution summary inside <see cref="KanizuBootstrapSyncResult"/>.</summary>
public sealed class KanizuBootstrapStepSummary
{
    public KanizuBootstrapStepSummary(string stepId, string title, string status, string detail)
    {
        StepId = stepId ?? string.Empty;
        Title = title ?? string.Empty;
        Status = status ?? string.Empty;
        Detail = detail ?? string.Empty;
    }

    public string StepId { get; }

    public string Title { get; }

    public string Status { get; }

    public string Detail { get; }
}

/// <summary>Structured execution result returned by <see cref="KanizuBootstrapSyncCoordinator"/>.</summary>
public sealed class KanizuBootstrapSyncResult
{
    /// <summary>
    /// Initialized to <c>false</c>; set to <c>true</c> ONLY after outer <see cref="TransactionGroup"/>
    /// assimilation, final verification, and external-file finalization succeed (P0-2 / P0-4).
    /// </summary>
    public bool Succeeded { get; set; }

    public string? FailureReason { get; set; }

    public string StationId { get; set; } = string.Empty;

    public string? StationUuid { get; set; }

    public string StationName { get; set; } = string.Empty;

    public string? ModelId { get; set; }

    public string DocumentTitle { get; set; } = string.Empty;

    [JsonIgnore]
    internal ResolvedTemplateSeed? ResolvedTemplateSeed { get; set; }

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

    public int VerticalElementsCreated { get; set; }

    public int VerticalElementsUpdated { get; set; }
    public int ShellElementsDeleted { get; set; }
    public int VerticalElementsDeleted { get; set; }
    public int ShellRevitElementsDeleted { get; set; }
    public int VerticalRevitElementsDeleted { get; set; }

    internal static string DeletedSummary(int items, int elements) => items == elements
        ? $"{items} deleted" : $"{items} deleted ({elements} Revit elements)";

    public List<string> LegacyFilesForCleanup { get; set; } = new();

    public string? PreservedDxfBackupDirectory { get; set; }

    public List<KanizuBootstrapStepSummary> Steps { get; set; } = new();

    public List<string> Warnings { get; set; } = new();

    public string FormatHumanSummary()
    {
        StringBuilder sb = new();
        sb.AppendLine($"Kanizu Bootstrap Sync — {StationName} ({StationId}) [{(Succeeded ? "Succeeded" : "Failed")}]");
        if (!Succeeded && !string.IsNullOrWhiteSpace(FailureReason))
        {
            sb.AppendLine($"Failure: {FailureReason}");
        }

        if (!string.IsNullOrWhiteSpace(PreservedDxfBackupDirectory))
        {
            sb.AppendLine($"Preserved DXF Backups: {PreservedDxfBackupDirectory}");
        }

        sb.AppendLine($"Document: {DocumentTitle} | CRS: EPSG:{ProjectEpsg}");
        if (ResolvedTemplateSeed is not null && ResolvedTemplateSeed.Kind != TemplateSeedKind.OpenDocument)
        {
            sb.AppendLine($"Template Seed: {ResolvedTemplateSeed.DescribeEn()}");
            if (!string.IsNullOrWhiteSpace(ResolvedTemplateSeed.Path))
            {
                sb.AppendLine($"Template Seed Path: {ResolvedTemplateSeed.Path}");
            }
        }

        if (!string.IsNullOrWhiteSpace(DxfOutputDirectory))
        {
            sb.AppendLine($"External DXF Directory: {DxfOutputDirectory}");
        }

        sb.AppendLine($"Levels: {LevelsCreated} created, {LevelsReused} reused ({FloorPlanViewsCreated} floor plan views created)");
        sb.AppendLine($"Reference DXFs: {DxfLinksCreated} linked, {DxfLinksReloaded} reloaded in place");
        sb.AppendLine($"3D Context Buildings ({KanizuBootstrapContract.ContextBuildingsElementName}): {ContextBuildingsExtruded} prism(s)"
            + (ContextBuildingsReplaced ? " (replaced in place)" : string.Empty));
        sb.AppendLine($"Native 3D Shell: {ShellElementsCreated} created, {ShellElementsUpdated} updated, {DeletedSummary(ShellElementsDeleted, ShellRevitElementsDeleted)}");
        sb.AppendLine($"Native 3D Verticals: {VerticalElementsCreated} created, {VerticalElementsUpdated} updated, {DeletedSummary(VerticalElementsDeleted, VerticalRevitElementsDeleted)}");

        if (LegacyFilesForCleanup.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Legacy DXF files migrated externally (left untouched for explicit cleanup — {LegacyFilesForCleanup.Count}):");
            foreach (string legacyPath in LegacyFilesForCleanup)
            {
                sb.AppendLine($"  - {legacyPath}");
            }
        }

        if (Steps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Steps:");
            foreach (KanizuBootstrapStepSummary step in Steps)
            {
                sb.AppendLine($"  [{step.Status}] {step.StepId} {step.Title}: {step.Detail}");
            }
        }

        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Warnings ({Warnings.Count}):");
            foreach (string warning in Warnings)
            {
                sb.AppendLine($"  - {warning}");
            }
        }

        return sb.ToString();
    }

    public string ToJson(bool indented = true)
    {
        return JsonConvert.SerializeObject(
            this,
            indented ? Formatting.Indented : Formatting.None)
            .Replace("\r\n", "\n") + (indented ? "\n" : string.Empty);
    }
}

/// <summary>
/// Orchestrates full from-scratch creation and idempotent re-sync of a Revit station project
/// from a Kanizu <c>kanizu-bootstrap.json</c> bundle inside a single rollback-capable outer
/// <see cref="TransactionGroup"/> with fail-fast preflight, P0-1 external DXF isolation/migration,
/// P0-3 identity/CRS/level-metadata protection, and P0-4 anchor-drift guards.
/// </summary>
public static class KanizuBootstrapSyncCoordinator
{
    private const double MetersToFeet = 1.0d / 0.3048d;
    private const double FeetToMeters = 0.3048d;
    private const double RadiansToDegrees = 180.0d / Math.PI;
    private const double LevelMoveToleranceFeet = 1e-4d;

    /// <summary>
    /// Reads the current Revit <see cref="Document"/> state so <see cref="KanizuBootstrapSyncPlanner"/>
    /// can enforce P0-3 identity/metadata guards, P0-4 anchor-drift guards, and compute an idempotent re-sync plan.
    /// </summary>
    public static KanizuBootstrapExistingDocumentState ReadExistingDocumentState(Document doc)
    {
        if (doc is null)
        {
            throw new ArgumentNullException(nameof(doc));
        }

        KanizuBootstrapExistingDocumentState state = new();
        RevitDocumentHandle handle = new(doc);

        GeoProjectInfoStorage geoStore = new();
        GeoProjectInfo? geo = geoStore.Load(handle);
        if (geo is not null)
        {
            if (geo.ProjectCrs is not null && geo.ProjectCrs.EpsgCode > 0)
            {
                state.IsGeoreferenced = true;
                state.ExistingProjectEpsg = geo.ProjectCrs.EpsgCode;
            }

            state.ExistingVerticalDatumEpsg = geo.VerticalDatumEpsg;
            state.ExistingNorthReference = geo.NorthReference;
            state.ExistingModelId = NormalizeOptional(geo.ModelId);
            state.ExistingStationUuid = NormalizeOptional(geo.StationUuid);
            state.ExistingStationId = NormalizeOptional(geo.StationId);
            state.ExistingStationName = NormalizeOptional(geo.StationName);
        }

        ModuleStateStorage moduleStateStore = new();
        KanizuBootstrapSyncState? syncState = moduleStateStore.Load<KanizuBootstrapSyncState>(handle, ModuleStateIds.BootstrapSync);
        if (syncState is not null)
        {
            state.AdoptedAnchor = syncState.AdoptedAnchor;
            state.PersistedTransform = syncState.AdoptedTransform;
            state.PersistedLevelBindings = syncState.LevelBindings is not null
                ? new List<PersistedBootstrapLevelBinding>(syncState.LevelBindings)
                : new List<PersistedBootstrapLevelBinding>();

            state.ExistingStationUuid ??= NormalizeOptional(syncState.StationUuid);
            state.ExistingStationId ??= NormalizeOptional(syncState.StationId);
            state.ExistingStationName ??= NormalizeOptional(syncState.StationName);
            state.ExistingModelId ??= NormalizeOptional(syncState.ModelId);
            if (!state.ExistingProjectEpsg.HasValue && syncState.AdoptedAnchor is not null && syncState.AdoptedAnchor.ProjectEpsg > 0)
            {
                state.ExistingProjectEpsg = syncState.AdoptedAnchor.ProjectEpsg;
                state.IsGeoreferenced = true;
            }

            state.ExistingVerticalDatumEpsg ??= syncState.AdoptedAnchor?.VerticalDatumEpsg;
            state.ExistingNorthReference ??= syncState.AdoptedAnchor?.NorthReference;
        }

        if (TrySampleLiveSharedCoordinateTransform(doc, out SampledSharedCoordinateTransformSnapshot? liveTransform, out string? liveSampleError))
        {
            state.LiveTransform = liveTransform;
            state.LiveTransformSamplingError = null;
        }
        else
        {
            state.LiveTransform = null;
            state.LiveTransformSamplingError = liveSampleError;
        }

        // Group non-template FloorPlan views by GenLevel ID and pick the preferred working/non-export view.
        Dictionary<long, List<ViewPlan>> floorPlanGroups = GroupFloorPlansByLevelId(doc);

        foreach (Level level in new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(l => l.ProjectElevation))
        {
            string? gisLevelId = ReadSharedString(level, GisSharedParameters.LevelId);
            string? gisShortName = ReadSharedString(level, GisSharedParameters.ShortName);
            int? gisOrdinal = ReadSharedInt(level, GisSharedParameters.Ordinal);
            ViewPlan? floorPlan = SelectPreferredFloorPlan(level.Name ?? string.Empty, level.Id.Value, floorPlanGroups);

            state.ExistingLevels.Add(new ExistingBootstrapLevelSnapshot
            {
                ElementId = level.Id.Value,
                UniqueId = level.UniqueId,
                Name = level.Name ?? string.Empty,
                InternalElevationMeters = level.ProjectElevation * FeetToMeters,
                GisLevelId = gisLevelId,
                GisShortName = gisShortName,
                GisOrdinal = gisOrdinal,
                FloorPlanViewId = floorPlan?.Id.Value,
                FloorPlanViewName = floorPlan?.Name,
            });
        }

        // Map existing CADLinkType instances and their view specificity.
        // Require BOTH IsExternalFileReference() AND an active linked ImportInstance so orphaned/non-external types are never treated as reloadable links.
        Dictionary<long, ImportInstance> instanceByTypeId = new();
        foreach (ImportInstance inst in new FilteredElementCollector(doc)
            .OfClass(typeof(ImportInstance))
            .Cast<ImportInstance>()
            .Where(i => i.IsLinked))
        {
            long typeId = inst.GetTypeId().Value;
            if (typeId > 0 && !instanceByTypeId.ContainsKey(typeId))
            {
                instanceByTypeId[typeId] = inst;
            }
        }

        foreach (CADLinkType cadLink in new FilteredElementCollector(doc)
            .OfClass(typeof(CADLinkType))
            .Cast<CADLinkType>())
        {
            if (!cadLink.IsExternalFileReference()
                || !instanceByTypeId.TryGetValue(cadLink.Id.Value, out ImportInstance? inst))
            {
                continue;
            }

            string fullPath = TryGetCadLinkFilePath(cadLink) ?? string.Empty;
            string fileName = !string.IsNullOrWhiteSpace(fullPath)
                ? Path.GetFileName(fullPath)
                : (cadLink.Name ?? string.Empty);

            bool viewSpecific = inst.ViewSpecific;
            long? ownerViewId = viewSpecific && inst.OwnerViewId != ElementId.InvalidElementId
                ? inst.OwnerViewId.Value
                : null;

            state.ExistingCadLinks.Add(new ExistingCadLinkSnapshot
            {
                CadLinkTypeId = cadLink.Id.Value,
                FileName = fileName,
                FullPath = fullPath,
                IsViewSpecific = viewSpecific,
                OwnerViewId = ownerViewId,
            });
        }

        DirectShape? existingContextBuildings = FindExistingContextBuildingsDirectShape(doc);
        if (existingContextBuildings is not null)
        {
            state.ExistingContextBuildingsElementId = existingContextBuildings.Id.Value;
        }

        state.IsPopulatedDocument = state.HasPopulatedState || !string.IsNullOrWhiteSpace(doc.PathName);
        return state;
    }

    /// <summary>
    /// Samples Revit's live <see cref="Document.ActiveProjectLocation"/> and <see cref="Document.SiteLocation"/>
    /// at the exact <see cref="BasePoint.GetSurveyPoint"/> anchor used by <see cref="ProjectLocationWriter"/> (P0-4).
    /// Throws on sampling errors so live drift verification fails closed instead of silently skipping drift checks.
    /// </summary>
    public static SampledSharedCoordinateTransformSnapshot SampleLiveSharedCoordinateTransform(Document doc)
    {
        if (!TrySampleLiveSharedCoordinateTransform(doc, out SampledSharedCoordinateTransformSnapshot? snapshot, out string? error)
            || snapshot is null)
        {
            throw new InvalidOperationException(
                error ?? "Failed to sample live shared-coordinate transform from active Revit document.");
        }

        return snapshot;
    }

    /// <summary>
    /// Attempts to sample Revit's live <see cref="Document.ActiveProjectLocation"/> and <see cref="Document.SiteLocation"/>
    /// at <see cref="BasePoint.GetSurveyPoint"/>, returning a diagnostic <paramref name="error"/> whenever sampling fails
    /// so callers can fail closed on adopted documents rather than silently skipping drift verification.
    /// </summary>
    public static bool TrySampleLiveSharedCoordinateTransform(
        Document doc,
        out SampledSharedCoordinateTransformSnapshot? snapshot,
        out string? error)
    {
        snapshot = null;
        error = null;

        if (doc is null)
        {
            error = "Document is null.";
            return false;
        }

        if (doc.IsFamilyDocument)
        {
            error = "Cannot sample shared-coordinate transform on a family document.";
            return false;
        }

        try
        {
            ProjectLocation? activeLoc = doc.ActiveProjectLocation;
            BasePoint? surveyPoint = activeLoc is not null ? BasePoint.GetSurveyPoint(doc) : null;
            XYZ? surveyPointPos = surveyPoint?.Position;
            ProjectPosition? surveyPos = activeLoc is not null && surveyPointPos is not null
                ? activeLoc.GetProjectPosition(surveyPointPos)
                : null;
            SiteLocation? siteLoc = doc.SiteLocation;

            double angleRad = activeLoc is not null
                ? ProjectLocationTransformHelper.GetTrueNorthAngleRadians(activeLoc)
                : double.NaN;

            // F7: Fail closed when doc.SiteLocation (or any required transform component) is null
            // or when any numeric component is NaN / infinite — never fabricate zero coordinates!
            return KanizuBootstrapSyncPlanner.TryCreateSampledTransformSnapshot(
                hasActiveProjectLocation: activeLoc is not null,
                hasSurveyPoint: surveyPoint is not null && surveyPointPos is not null,
                hasSurveyPosition: surveyPos is not null,
                hasSiteLocation: siteLoc is not null,
                activeProjectLocationName: activeLoc?.Name,
                activeProjectLocationUniqueId: activeLoc?.UniqueId,
                siteLatitudeDeg: siteLoc is not null ? siteLoc.Latitude * RadiansToDegrees : double.NaN,
                siteLongitudeDeg: siteLoc is not null ? siteLoc.Longitude * RadiansToDegrees : double.NaN,
                surveyPointEastWestMeters: surveyPos is not null ? surveyPos.EastWest * FeetToMeters : double.NaN,
                surveyPointNorthSouthMeters: surveyPos is not null ? surveyPos.NorthSouth * FeetToMeters : double.NaN,
                surveyPointElevationMeters: surveyPos is not null ? surveyPos.Elevation * FeetToMeters : double.NaN,
                surveyPointInternalElevationMeters: surveyPointPos is not null ? surveyPointPos.Z * FeetToMeters : double.NaN,
                trueNorthAngleRadians: angleRad,
                out snapshot,
                out error);
        }
        catch (Exception ex)
        {
            error = $"Exception sampling ActiveProjectLocation / SurveyPoint transform: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Executes the full Kanizu bootstrap sync: either creates a brand-new project from the Kanizu
    /// StarterKit template or re-syncs in place on <paramref name="openDocument"/>.
    /// Runs pure preflight (manifest, DXF path isolation, enabled handovers, identity/CRS/drift guards)
    /// BEFORE <c>CreateNewProjectDocument</c>, placement, DXF writes, or any Revit transaction.
    /// </summary>
    public static (Document? Document, KanizuBootstrapSyncResult Result) Execute(
        Application application,
        string manifestPath,
        KanizuBootstrapSyncOptions? options = null,
        Document? openDocument = null,
        bool closeCreatedDocumentAfterSave = false)
    {
        if (application is null)
        {
            throw new ArgumentNullException(nameof(application));
        }

        return Execute(application, KanizuBootstrapManifestLoader.Load(manifestPath), options, openDocument, closeCreatedDocumentAfterSave);
    }

    /// <summary>
    /// Executes an already loaded manifest, such as the record a user reviewed, without reading the manifest
    /// again. Every preflight, identity and confirmation check of the path overload still runs.
    /// </summary>
    public static (Document? Document, KanizuBootstrapSyncResult Result) Execute(
        Application application,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions? options = null,
        Document? openDocument = null,
        bool closeCreatedDocumentAfterSave = false,
        string? expectedReviewedV2PlanFingerprint = null)
    {
        if (application is null)
        {
            throw new ArgumentNullException(nameof(application));
        }

        if (loaded is null)
        {
            throw new ArgumentNullException(nameof(loaded));
        }

        KanizuBootstrapSyncOptions effectiveOptions = options ?? new KanizuBootstrapSyncOptions();

        // Fail-fast preflight BEFORE CreateNewProjectDocument, placement, DXF staging, or any Revit transaction.
        KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(loaded.Paths.BootstrapDirectory, effectiveOptions.DxfOutputDirectory);
        KanizuBootstrapHandoverPreflightResult preflightHandovers = KanizuBootstrapHandoverPreflight.Validate(loaded, effectiveOptions);

        if (effectiveOptions.Mode == KanizuBootstrapSyncMode.SyncIntoOpenDocument)
        {
            if (openDocument is null)
            {
                throw new InvalidOperationException(
                    "SyncIntoOpenDocument mode requires an active editable Revit project document.");
            }

            EnsureEditableProjectDocument(openDocument);
            KanizuBootstrapSyncResult inPlaceResult = ExecuteOnDocument(
                openDocument,
                loaded,
                effectiveOptions,
                preflightHandovers,
                createdFromTemplate: false,
                expectedReviewedV2PlanFingerprint: expectedReviewedV2PlanFingerprint);
            return (openDocument, inPlaceResult);
        }

        // Preflight plan for CreateNewProject before opening/creating any Revit document (enforces ModelId clone guard, template path, etc.).
        KanizuBootstrapSyncPlan newProjectPlan = KanizuBootstrapSyncPlanner.Plan(loaded, effectiveOptions, existingDocument: null);

        // v2 handover model binding and planning (level resolution, assembly levels) also run before the document exists.
        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(preflightHandovers, targetModelId: null, createsNewProject: true);
        KanizuBootstrapHandoverPreflight.PlanV2Handovers(
            newProjectPlan,
            preflightHandovers,
            loaded.Manifest.StationUuid,
            modelId: null,
            Array.Empty<ExistingBootstrapLevelSnapshot>(),
            existingBindings: null,
            _ => null, hasEstablishedStreamIdentity: false);

        // CreateNewProject mode: Step 1 resolves template seed and opens a fresh project document (fail-closed, no raw fallback).
        (Document createdDoc, ResolvedTemplateSeed resolvedTemplateSeed, string starterMintedModelId, HashSet<long> step1CreatedLevelIds, List<string> templateWarnings) =
            CreateNewProjectDocument(application, loaded, effectiveOptions);

        try
        {
            // P0-4 / Finding 9: Run SaveAs inside ExecuteOnDocument AFTER TransactionGroup assimilation
            // while external DXF backups are still retained, so a SaveAs failure cleanly restores external DXFs.
            Action<Document, KanizuBootstrapSyncResult>? saveAsBeforeDxfCommit = null;
            if (!string.IsNullOrWhiteSpace(effectiveOptions.SaveAsRvtPath))
            {
                string fullSavePath = Path.GetFullPath(effectiveOptions.SaveAsRvtPath!.Trim());
                saveAsBeforeDxfCommit = (docToSave, syncRes) =>
                {
                    string? saveDir = Path.GetDirectoryName(fullSavePath);
                    if (!string.IsNullOrEmpty(saveDir))
                    {
                        Directory.CreateDirectory(saveDir);
                    }

                    SaveAsOptions saveOptions = new()
                    {
                        OverwriteExistingFile = true,
                        Compact = true,
                    };
                    if (BootstrapInputSnapshot.IsActiveFor(loaded.Paths.ManifestPath))
                    {
                        KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(loaded.Paths.BootstrapDirectory, fullSavePath);
                        var current = BootstrapInputFingerprint.Stamp(BootstrapInputFingerprint.RoleOutput, fullSavePath);
                        BootstrapInputSnapshot.EnsureOutputAsReviewed(fullSavePath, current.Exists ? current.Sha256 : null);
                    }
                    docToSave.SaveAs(fullSavePath, saveOptions);
                    syncRes.SavedRvtPath = fullSavePath;
                    syncRes.DocumentTitle = docToSave.Title ?? Path.GetFileNameWithoutExtension(fullSavePath);
                };
            }

            KanizuBootstrapSyncResult result = ExecuteOnDocument(
                createdDoc,
                loaded,
                effectiveOptions,
                preflightHandovers,
                createdFromTemplate: true,
                resolvedTemplateSeed: resolvedTemplateSeed,
                expectedCreatedModelId: starterMintedModelId,
                step1CreatedLevelIds: step1CreatedLevelIds,
                initialWarnings: templateWarnings,
                afterAssimilateBeforeDxfCommit: saveAsBeforeDxfCommit);

            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.FailureReason ?? "Kanizu Bootstrap Sync did not complete successfully.");
            }

            if (closeCreatedDocumentAfterSave)
            {
                createdDoc.Close(false);
                return (null, result);
            }

            return (createdDoc, result);
        }
        catch
        {
            if (createdDoc.IsValidObject)
            {
                try
                {
                    createdDoc.Close(false);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of failed unsaved new document.
                }
            }

            throw;
        }
    }

    private static KanizuBootstrapSyncResult ExecuteOnDocument(
        Document doc,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options,
        KanizuBootstrapHandoverPreflightResult preflightHandovers,
        bool createdFromTemplate,
        ResolvedTemplateSeed? resolvedTemplateSeed = null,
        string? expectedCreatedModelId = null,
        HashSet<long>? step1CreatedLevelIds = null,
        IReadOnlyList<string>? initialWarnings = null,
        Action<Document, KanizuBootstrapSyncResult>? afterAssimilateBeforeDxfCommit = null,
        string? expectedReviewedV2PlanFingerprint = null)
    {
        EnsureEditableProjectDocument(doc);
        bool allowPlannedDeletions = !createdFromTemplate && options.AllowPlannedDeletions;
        if (allowPlannedDeletions && string.IsNullOrWhiteSpace(expectedReviewedV2PlanFingerprint))
            throw new KanizuBootstrapPreflightException("BS-HO-DELETION-UNREVIEWED",
                "Planned deletions require an immutable reviewed plan fingerprint from bootstrapSync.inspect.");

        ResolvedTemplateSeed effectiveSeed = resolvedTemplateSeed
            ?? (createdFromTemplate
                ? new ResolvedTemplateSeed(
                    options.ExplicitTemplatePath,
                    TemplateSeedResolver.ClassifyByFileName(options.ExplicitTemplatePath),
                    TemplateSeedResolutionSource.ExplicitPath)
                : ResolvedTemplateSeed.ForOpenDocument());

        KanizuBootstrapExistingDocumentState existingState = ReadExistingDocumentState(doc);

        ModuleStateStorage moduleStateStore = new();
        RevitDocumentHandle docHandle = new(doc);
        KanizuBootstrapSyncState? existingSyncState = moduleStateStore.Load<KanizuBootstrapSyncState>(docHandle, ModuleStateIds.BootstrapSync);

        // Load model-owned kanizu-sync ExtensibleStorage bindings BEFORE DXF staging or opening any transaction
        // so corrupt stored state fails fast with zero transactions.
        bool anyV2Handover = preflightHandovers.HasShellV2 || preflightHandovers.HasVerticalV2;
        KanizuSyncBindingStorePayload? workingV2Bindings = anyV2Handover
            ? new KanizuSyncStorage().Load(docHandle).Clone()
            : null;

        // Pure planning + all P0-1 / P0-3 / P0-4 guards run BEFORE staging external DXFs or starting any Revit transaction.
        // P0-2 / P0-3: v2 level sync.adopts from preflight are merged into existingState first (shared with the RPC review).
        KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.PlanAgainstDocument(
            loaded,
            options,
            existingState,
            preflightHandovers,
            createdFromTemplate,
            createdFromTemplate ? effectiveSeed : null);

        // A reanchor moves every bound element, including ones this sync does not deliver. Bindings written before
        // frames were recorded get the frame they were placed under now, before the adopted anchor moves, so a
        // later sync that delivers them rebuilds them.
        if (workingV2Bindings is null && plan.HandoverFrame.ChangesFrame)
        {
            KanizuSyncBindingStorePayload stored = new KanizuSyncStorage().Load(docHandle).Clone();
            if (stored.Bindings.Any(b => string.IsNullOrWhiteSpace(b.FrameRevision)))
            {
                workingV2Bindings = stored;
            }
        }

        if (workingV2Bindings is not null)
        {
            plan.HandoverFrame.StampUnrecordedBindings(workingV2Bindings);
        }

        // Finding 12 / F12: Resolve model-owned handover linkage OR validate/migrate legacy v1 sidecars read-only BEFORE
        // staging external DXFs or starting any Revit transaction (verifying UID existence, Revit element class/category,
        // DirectShape ApplicationId, and stamped Kanizu ownership metadata so corrupt mappings can never touch unrelated elements).
        Func<string, LiveRevitElementDescriptor?> resolveLiveElementInDoc = uid =>
        {
            if (string.IsNullOrWhiteSpace(uid))
            {
                return null;
            }

            Element? elem = doc.GetElement(uid);
            return elem is not null && elem.IsValidObject ? DescribeLiveElement(elem) : null;
        };
        HandoverLinkResolutionResult<ShellImportLinkFile> resolvedShellLink =
            plan.ShellImportPlan.Action == BootstrapHandoverAction.ExecuteImport && !preflightHandovers.HasShellV2
                ? KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                    existingSyncState?.LegacyShellLinkJson,
                    plan.ShellImportPlan.FilePath,
                    loaded.Manifest,
                    isExistingProjectSync: !createdFromTemplate,
                    resolveLiveElementInDoc)
                : new HandoverLinkResolutionResult<ShellImportLinkFile>(null, null, 0, 0, Array.Empty<string>());

        // v2 handovers: model binding, then full planning with ownership and deletion-cascade checks against the
        // predicted post-level-sync state. Runs before DXF staging or any transaction; step 7 re-plans against the
        // live levels and refuses to apply if the result differs.
        KanizuBootstrapHandoverPreflight.ValidateHandoverModelsAgainstTarget(
            preflightHandovers,
            createdFromTemplate ? expectedCreatedModelId : existingState.ExistingModelId,
            createsNewProject: createdFromTemplate);
        bool established = !createdFromTemplate && existingState.HasEstablishedStreamIdentity(loaded.Manifest.StationUuid);
        IReadOnlyList<ProjectedHandoverV2Plan> preflightV2Plans = KanizuBootstrapHandoverPreflight.PlanV2Handovers(
            plan,
            preflightHandovers,
            loaded.Manifest.StationUuid,
            createdFromTemplate ? expectedCreatedModelId : existingState.ExistingModelId,
            existingState.ExistingLevels,
            workingV2Bindings,
            KanizuHandoverV2Executor.CreateLiveResolver(doc), allowPlannedDeletions, established, allowBlockedDeletionPreview: false);
        if (!string.IsNullOrWhiteSpace(expectedReviewedV2PlanFingerprint))
            ProjectedHandoverV2Planner.EnsureMatchesReviewedFingerprint(expectedReviewedV2PlanFingerprint!, preflightV2Plans);

        HandoverLinkResolutionResult<VerticalImportLinkFile> resolvedVerticalLink =
            plan.VerticalImportPlan.Action == BootstrapHandoverAction.ExecuteImport && !preflightHandovers.HasVerticalV2
                ? KanizuBootstrapLegacySidecarMigrator.ResolveVerticalLink(
                    existingSyncState?.LegacyVerticalLinkJson,
                    plan.VerticalImportPlan.FilePath,
                    loaded.Manifest,
                    isExistingProjectSync: !createdFromTemplate,
                    resolveLiveElementInDoc)
                : new HandoverLinkResolutionResult<VerticalImportLinkFile>(null, null, 0, 0, Array.Empty<string>());

        KanizuBootstrapSyncResult result = new()
        {
            Succeeded = false,
            StationId = loaded.Manifest.StationId,
            StationUuid = NormalizeOptional(loaded.Manifest.StationUuid),
            StationName = loaded.Manifest.StationName,
            DocumentTitle = doc.Title ?? string.Empty,
            ResolvedTemplateSeed = effectiveSeed,
            DxfOutputDirectory = plan.DxfOutputDirectory,
            ProjectEpsg = plan.CoordinatePlan.ProjectEpsg,
        };

        if (initialWarnings is not null)
        {
            result.Warnings.AddRange(initialWarnings);
        }

        result.Warnings.AddRange(plan.Warnings);
        result.Warnings.AddRange(resolvedShellLink.Warnings);
        result.Warnings.AddRange(resolvedVerticalLink.Warnings);

        // Stage all external DXF files BEFORE opening the Revit TransactionGroup, retaining byte-for-byte backups.
        // F3: Execute staging, TransactionGroup construction + Start(), all Revit mutations, and post-assimilate
        // CommitAfter() inside ExecuteWithRollbackOnFailure so ANY thrown exception (including TransactionGroup.Start())
        // explicitly rolls back staged DXFs and reports PreservedDxfBackupDirectory + FormatRollbackErrorReport()
        // instead of letting Dispose() silently swallow rollback errors!
        using KanizuBootstrapExternalDxfStage dxfStage = new(loaded.Paths.BootstrapDirectory);
        Dictionary<string, BootstrapDxfPlanResult> stagedDxfPlansByPath = new(StringComparer.OrdinalIgnoreCase);

        return dxfStage.ExecuteWithRollbackOnFailure(
            () =>
            {
                StagePlannedDxf(loaded.Paths.BootstrapDirectory, plan.SiteMapDxfPlan, plan.CoordinatePlan, dxfStage, stagedDxfPlansByPath, result);
                foreach (BootstrapDxfLinkPlan floorPlan in plan.FloorGdbDxfPlans)
                {
                    StagePlannedDxf(loaded.Paths.BootstrapDirectory, floorPlan, plan.CoordinatePlan, dxfStage, stagedDxfPlansByPath, result);
                }

                // Start ONE outer TransactionGroup covering all Revit document mutations.
                using TransactionGroup outerGroup = new(doc, $"Kanizu Bootstrap Sync: {loaded.Manifest.StationName}");
                if (outerGroup.Start() != TransactionStatus.Started)
                {
                    throw new InvalidOperationException("Revit failed to start the outer Kanizu Bootstrap Sync transaction group.");
                }

                // F3: a failed or refused Revit rollback is raised as KanizuBootstrapRollbackFailedException together
                // with the original failure, never hidden behind the original exception.
                return KanizuBootstrapRevitRollback.Run(
                    () =>
                    {
                        // Step 1 summary
                        result.Steps.Add(new KanizuBootstrapStepSummary(
                            KanizuBootstrapSyncPlanner.StepTemplate,
                            "Template",
                            "ok",
                            createdFromTemplate
                                ? $"Created from {effectiveSeed.DescribeEn()}"
                                    + (string.IsNullOrWhiteSpace(effectiveSeed.Path) ? "." : $" ({effectiveSeed.Path}).")
                                : $"Re-syncing open document '{doc.Title}'."));

                        // Step 2: Shared coordinates & geodetic metadata (skipped when unchanged already-adopted frame)
                        string resolvedModelId = ApplySharedCoordinatesAndMetadata(
                            doc,
                            loaded,
                            plan.CoordinatePlan,
                            createdFromTemplate,
                            expectedCreatedModelId,
                            result);
                        result.ModelId = resolvedModelId;

                        // Step 3: Create / match levels and FloorPlan views (strict required metadata writes)
                        Dictionary<string, (Level Level, ViewPlan FloorPlan)> levelsByKey =
                            SyncLevelsAndFloorPlans(doc, plan.Levels, step1CreatedLevelIds, result, out List<PersistedBootstrapLevelBinding> levelBindings);

                        // Step 4: Site Map DXF (ImportPlacement.Shared, ThisViewOnly = false)
                        ExecuteDxfLinkStep(
                            doc,
                            KanizuBootstrapSyncPlanner.StepSiteMapDxf,
                            "Site Map DXF",
                            plan.SiteMapDxfPlan,
                            stagedDxfPlansByPath,
                            levelsByKey,
                            result);

                        // Step 5: Per-floor 2D GDB Reference DXFs (ImportPlacement.Shared, ThisViewOnly = true)
                        ExecuteFloorGdbDxfSteps(doc, plan.FloorGdbDxfPlans, stagedDxfPlansByPath, levelsByKey, result);

                        // Step 6: Lightweight 3D Surrounding PLATEAU Buildings (KNZ_Ref_ContextBuildings_3D)
                        ExecuteContextBuildingsStep(doc, plan.ContextBuildingsPlan, plan.CoordinatePlan, result);

                        // Re-plan v2 handovers against the live levels and transform; any difference from preflight aborts.
                        var v2Plans = PlanV2AgainstLiveDocument(
                            doc,
                            loaded,
                            plan,
                            preflightHandovers,
                            preflightV2Plans,
                            resolvedModelId,
                            levelBindings,
                            workingV2Bindings, allowPlannedDeletions, established);
                        GlobalV2DeletionResult globalDeletions = KanizuHandoverV2Executor.ExecuteGlobalDeletions(
                            doc, v2Plans, workingV2Bindings);

                        // Step 7: Native 3D ShellImport (v2 projected or v1 legacy, inside outer group, zero sidecars in B, fail-fast)
                        ShellImportLinkFile? updatedShellLink = ExecuteShellImportStep(
                            doc,
                            plan.ShellImportPlan,
                            preflightHandovers,
                            v2Plans.FirstOrDefault(p => p.Document.IsStationShell), globalDeletions,
                            resolvedShellLink.LinkFile,
                            workingV2Bindings,
                            result);

                        // Step 8: Native 3D VerticalImport (v2 projected or v1 legacy, StairsEditScope outside transactions, zero sidecars in B, fail-fast)
                        VerticalImportLinkFile? updatedVerticalLink = ExecuteVerticalImportStep(
                            doc,
                            plan.VerticalImportPlan,
                            preflightHandovers,
                            v2Plans.FirstOrDefault(p => !p.Document.IsStationShell), globalDeletions,
                            resolvedVerticalLink.LinkFile,
                            workingV2Bindings,
                            result);

                        // Both build steps committed and regenerated. Include every void host and stair child via its binding.
                        if (v2Plans.Count > 0)
                        {
                            var mutatedKeys = new HashSet<(string Schema, string SyncKey)>(v2Plans.SelectMany(p => p.Elements
                                .Where(e => e.Action is ProjectedV2ElementAction.Create or ProjectedV2ElementAction.Update)
                                .Select(e => (p.Document.Schema, e.SyncKey))));
                            KanizuHandoverV2Executor.CaptureAppliedElementDigests(doc, workingV2Bindings!, mutatedKeys,
                                loaded.Manifest.StationUuid, resolvedModelId);
                        }

                        // Step 9: Persist bindings, station identity, preserved/updated adopted baseline, v2 kanizu-sync ES bindings, and in-model v1 handover linkage.
                        PersistBootstrapSyncState(
                            doc,
                            loaded,
                            plan.CoordinatePlan,
                            resolvedModelId,
                            levelBindings,
                            existingSyncState,
                            updatedShellLink,
                            updatedVerticalLink,
                            workingV2Bindings);

                        // Step 10: Final state verification (including bound level metadata, created-project readiness, & kanizu-sync readback!) BEFORE assimilation.
                        VerifyFinalDocumentState(doc, plan, resolvedModelId, loaded.Paths.BootstrapDirectory, workingV2Bindings, createdFromTemplate);

                        TransactionStatus assimilateStatus = outerGroup.Assimilate();
                        if (assimilateStatus != TransactionStatus.Committed)
                        {
                            throw new InvalidOperationException(
                                $"Revit did not assimilate the Kanizu Bootstrap Sync transaction group (status: {assimilateStatus}).");
                        }

                        // Finding 9: Retain external DXF backups through post-assimilate persistence (SaveAs for new projects),
                        // deleting backups ONLY after SaveAs succeeds and restoring backups cleanly if SaveAs fails.
                        dxfStage.CommitAfter(afterAssimilateBeforeDxfCommit is null
                            ? null
                            : () => afterAssimilateBeforeDxfCommit(doc, result));

                        if (result.LegacyFilesForCleanup.Count > 0)
                        {
                            result.Warnings.Add(
                                $"Migrated {result.LegacyFilesForCleanup.Count} legacy CAD link(s) to '{plan.DxfOutputDirectory}'. Legacy file(s) under '{Path.Combine(loaded.Paths.BootstrapDirectory, KanizuBootstrapDxfPathResolver.LegacyBundleDxfSubdirectoryName)}' were left untouched for explicit cleanup.");
                        }

                        result.Succeeded = true;
                        return result;
                    },
                    groupNeedsRollback: () => outerGroup.GetStatus() == TransactionStatus.Started,
                    rollBack: () =>
                    {
                        TransactionStatus rollbackStatus = outerGroup.RollBack();
                        return rollbackStatus == TransactionStatus.RolledBack
                            ? null
                            : $"TransactionGroup.RollBack() returned {rollbackStatus} instead of RolledBack for the Kanizu Bootstrap Sync transaction group.";
                    });
            },
            onFailure: (failureMessage, preservedBackupDir, rollbackErrors) =>
            {
                result.Succeeded = false;
                result.FailureReason = failureMessage;
                if (!string.IsNullOrWhiteSpace(preservedBackupDir))
                {
                    result.PreservedDxfBackupDirectory = preservedBackupDir;
                }

                if (rollbackErrors.Count > 0)
                {
                    result.Warnings.AddRange(rollbackErrors);
                }
            });
    }

    private static (Document Document, ResolvedTemplateSeed TemplateSeed, string MintedModelId, HashSet<long> Step1CreatedLevelIds, List<string> Warnings) CreateNewProjectDocument(
        Application app,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncOptions options)
    {
        List<string> warnings = new();
        HashSet<long> step1CreatedLevelIds = new();
        ResolvedTemplateSeed resolvedSeed = ResolveRuntimeTemplateSeed(app, options);
        string templatePath = resolvedSeed.Path
            ?? throw new InvalidOperationException("No Revit .rte template seed path could be resolved.");

        // P0-3 Hard Rule 6: Pass manifest levels[].id as desiredLevelId into StarterKit initialization
        // so StarterKit stamps the exact manifest IDs instead of minting conflicting IDs.
        double anchorTp = loaded.Manifest.Anchor!.ElevationTpM;
        List<NewKanizuLevelSpec> starterLevels = loaded.Manifest.Levels
            .OrderBy(l => l.ElevationTpM)
            .ThenBy(l => l.Ordinal)
            .Select(l => new NewKanizuLevelSpec(
                l.Name.Trim(),
                l.Ordinal,
                l.ElevationTpM - anchorTp,
                l.Name.Trim(),
                desiredLevelId: l.Id.Trim()))
            .ToList();

        // Finding 4 & P1-8: Fail closed on ANY StarterKit seed, identity, readiness, or initialization failure.
        // NEVER catch exceptions or ignore starterResult.Succeeded to fall back to raw NewProjectDocument!
        NewKanizuProjectOptions starterOptions = new()
        {
            StationName = loaded.Manifest.StationName.Trim(),
            StationCode = loaded.Manifest.StationId.Trim(),
            InitializationMode = NewKanizuProjectInitializationMode.CreateFromTemplate,
            TemplatePath = templatePath,
            Levels = starterLevels,
            CreateExportPlanViews = true,
            CreateWorkingPlanViews = true,
            CreateAreaPlanViews = false,
        };

        (Document? doc, NewKanizuProjectResult starterResult) = NewKanizuProjectBootstrapper.CreateNewProject(
            app,
            starterOptions,
            kitSpec: null,
            saveAsRvtPath: null,
            closeAfterSave: false,
            resolvedTemplateSeed: resolvedSeed);

        ResolvedTemplateSeed verifiedSeed = starterResult?.TemplateSeed ?? resolvedSeed;
        try
        {
            KanizuBootstrapSyncPlanner.EnsureStarterKitInitializationSucceeded(
                documentCreated: doc is not null,
                succeeded: starterResult is not null && starterResult.Succeeded,
                mintedModelId: starterResult?.ModelId,
                postInitReadiness: starterResult?.PostInitReadiness,
                warnings: starterResult?.Warnings,
                resolvedTemplateSeed: verifiedSeed);
        }
        catch
        {
            if (doc is not null && doc.IsValidObject)
            {
                try
                {
                    doc.Close(false);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of rejected new project document.
                }
            }

            throw;
        }

        warnings.AddRange(starterResult!.Warnings);
        foreach (InitializedKanizuLevelResult lvl in starterResult.Levels)
        {
            if (lvl.WasCreated && lvl.LevelElementId > 0)
            {
                step1CreatedLevelIds.Add(lvl.LevelElementId);
            }
        }

        return (doc!, verifiedSeed, starterResult.ModelId.Trim(), step1CreatedLevelIds, warnings);
    }

    internal static ResolvedTemplateSeed ResolveRuntimeTemplateSeed(Application app, KanizuBootstrapSyncOptions options)
    {
        // A reviewed seed is already bound. Do not consult mutable settings or Revit defaults again.
        if (!string.IsNullOrWhiteSpace(options.ExplicitTemplatePath))
        {
            return TemplateSeedResolver.ResolveForBootstrap(options.ExplicitTemplatePath, null, null, null, null, null,
                options.PreferJapaneseTemplates);
        }

        string revitYear = ResolveRevitYear(app);
        (string kitVersion, string templateFileName) = ResolveEmbeddedStarterKitMetadata();
        StarterKitSettingsStore settingsStore = new();
        string? remembered = settingsStore.GetRememberedTemplatePath(revitYear);
        string defaultStarterPath = settingsStore.GetDefaultTemplateFilePath(kitVersion, revitYear, templateFileName);
        string? revitDefaultTemplate = SafeRead(() => app.DefaultProjectTemplate);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string programDataTemplatesDir = Path.Combine(programData, "Autodesk", $"RVT {revitYear}", "Templates");

        return TemplateSeedResolver.ResolveForBootstrap(
            explicitTemplatePath: options.ExplicitTemplatePath,
            rememberedStarterKitPath: remembered,
            defaultStarterKitPath: defaultStarterPath,
            projectTemplatesDirectory: options.ProjectTemplatesDirectory,
            revitDefaultProjectTemplatePath: revitDefaultTemplate,
            programDataTemplatesDirectory: programDataTemplatesDir,
            preferJapanese: options.PreferJapaneseTemplates || SafeIsJapanese(app));
    }

    private static (string KitVersion, string TemplateFileName) ResolveEmbeddedStarterKitMetadata()
    {
        try
        {
            StarterKitLoadResult loaded = StarterKitSpecLoader.LoadEmbedded();
            if (loaded.Spec != null)
            {
                return (
                    loaded.Spec.Header.KitVersion,
                    StarterKitPackagePlanner.GetTemplateFileName(loaded.Spec));
            }
        }
        catch (Exception)
        {
            // Fall back cleanly if embedded metadata lookup fails unexpectedly.
        }

        return ("1.0.0", StarterKitSettingsStore.DefaultTemplateFileName);
    }

    private static string ApplySharedCoordinatesAndMetadata(
        Document doc,
        LoadedKanizuBootstrap loaded,
        BootstrapCoordinateSetupPlan coordPlan,
        bool createdFromTemplate,
        string? expectedCreatedModelId,
        KanizuBootstrapSyncResult result)
    {
        GeoProjectInfoStorage geoStore = new();
        RevitDocumentHandle handle = new(doc);
        GeoProjectInfo? previousInfo = geoStore.Load(handle);

        GeoProjectInfo updatedInfo;
        if (coordPlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame)
        {
            // P0-4: Skip Revit ProjectLocation placement completely on an unchanged already-adopted frame.
            updatedInfo = previousInfo ?? new GeoProjectInfo
            {
                ProjectCrs = BuildCrsReference(coordPlan.ProjectEpsg),
                Origin = new ProjectOrigin
                {
                    Latitude = coordPlan.Latitude,
                    Longitude = coordPlan.Longitude,
                    ElevationMeters = coordPlan.ElevationTpMeters,
                },
                TrueNorthAngle = coordPlan.TrueNorthAngleDeg,
                Confidence = GeoConfidenceLevel.Verified,
                SetupSource = $"kanizu.revit-bootstrap:{loaded.Manifest.StationId}",
                GeoSetupDate = DateTime.UtcNow,
            };
        }
        else
        {
            CrsReference crsRef = BuildCrsReference(coordPlan.ProjectEpsg);
            PlacementIntent intent = new()
            {
                SelectedCrs = crsRef,
                SelectedOrigin = new ProjectOrigin
                {
                    Latitude = coordPlan.Latitude,
                    Longitude = coordPlan.Longitude,
                    ElevationMeters = coordPlan.ElevationTpMeters,
                },
                SelectedProjectedCoordinate = new ProjectedCoordinate(coordPlan.EastingMeters, coordPlan.NorthingMeters),
                TrueNorthAngle = coordPlan.TrueNorthAngleDeg,
                Confidence = GeoConfidenceLevel.Verified,
                SetupSource = $"kanizu.revit-bootstrap:{loaded.Manifest.StationId}",
                ApplyMode = PlacementApplyMode.ProjectLocationAndAngle,
                AnchorTarget = PlacementAnchorTarget.SurveyPoint,
            };

            RevitGeoPlacementService placementService = new(geoProjectInfoStore: geoStore);
            PlacementApplyResult applyResult = placementService.ApplyPlacement(handle, intent);
            updatedInfo = applyResult.SavedGeoProjectInfo;
        }

        // P0-3 Hard Rule 2 & Finding 4:
        // For new projects, require the freshly minted StarterKit ModelId (never silently inherit template identity).
        // For existing projects, preserve existing ModelId or mint fresh for an unbound project.
        if (createdFromTemplate)
        {
            if (string.IsNullOrWhiteSpace(expectedCreatedModelId))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-STARTER-INIT",
                    "New project is missing the freshly minted StarterKit ModelId.");
            }

            if (string.IsNullOrWhiteSpace(previousInfo?.ModelId)
                || !string.Equals(previousInfo!.ModelId!.Trim(), expectedCreatedModelId!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new KanizuBootstrapPreflightException(
                    "BS-STARTER-INIT",
                    $"New project GeoProjectInfo.ModelId ('{previousInfo?.ModelId ?? "(none)"}') does not match StarterKit minted ModelId '{expectedCreatedModelId}'.");
            }

            updatedInfo.ModelId = expectedCreatedModelId.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(previousInfo?.ModelId))
        {
            updatedInfo.ModelId = previousInfo!.ModelId;
        }
        else
        {
            updatedInfo.EnsureModelId();
        }

        if (!string.IsNullOrWhiteSpace(previousInfo?.FederationMode))
        {
            updatedInfo.FederationMode = previousInfo!.FederationMode;
            updatedInfo.FederationHubModelId = previousInfo.FederationHubModelId;
        }

        if (coordPlan.VerticalDatumEpsg.HasValue)
        {
            updatedInfo.VerticalDatumEpsg = coordPlan.VerticalDatumEpsg;
        }
        else if (previousInfo?.VerticalDatumEpsg.HasValue == true)
        {
            updatedInfo.VerticalDatumEpsg = previousInfo.VerticalDatumEpsg;
        }

        if (coordPlan.NorthReference.HasValue)
        {
            updatedInfo.NorthReference = coordPlan.NorthReference;
        }
        else if (previousInfo?.NorthReference.HasValue == true)
        {
            updatedInfo.NorthReference = previousInfo.NorthReference;
        }

        if (!string.IsNullOrWhiteSpace(loaded.Manifest.StationUuid))
        {
            updatedInfo.StationUuid = loaded.Manifest.StationUuid!.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(previousInfo?.StationUuid))
        {
            updatedInfo.StationUuid = previousInfo!.StationUuid;
        }

        updatedInfo.StationId = loaded.Manifest.StationId.Trim();
        updatedInfo.StationName = loaded.Manifest.StationName.Trim();

        string? stationFolder = TryInferStationFolder(loaded.Paths.BootstrapDirectory);
        if (!string.IsNullOrWhiteSpace(stationFolder))
        {
            updatedInfo.GisStationFolder = stationFolder;
        }
        else if (!string.IsNullOrWhiteSpace(previousInfo?.GisStationFolder))
        {
            updatedInfo.GisStationFolder = previousInfo!.GisStationFolder;
        }

        RunVerifiedTransaction(doc, "Kanizu Bootstrap: Save Geodetic Metadata", () =>
        {
            geoStore.Save(handle, updatedInfo);
        });

        string vDatum = updatedInfo.VerticalDatumEpsg.HasValue
            ? $" / VDatum EPSG:{updatedInfo.VerticalDatumEpsg.Value}"
            : string.Empty;
        string northText = updatedInfo.NorthReference.HasValue
            ? $" / {updatedInfo.NorthReference.Value.ToContractString()}"
            : string.Empty;

        string detail = coordPlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame
            ? $"Unchanged adopted frame EPSG:{coordPlan.ProjectEpsg}{vDatum}{northText}; skipped ProjectLocation placement."
            : $"Applied EPSG:{coordPlan.ProjectEpsg}{vDatum}{northText} at E={coordPlan.EastingMeters:F3} m, N={coordPlan.NorthingMeters:F3} m, Z={coordPlan.ElevationTpMeters:F2} m T.P., TrueNorth={coordPlan.TrueNorthAngleDeg:F3}°.";

        result.Steps.Add(new KanizuBootstrapStepSummary(
            KanizuBootstrapSyncPlanner.StepCoordinates,
            "Shared Coordinates",
            coordPlan.Action == BootstrapCoordinateAction.SkipUnchangedAdoptedFrame ? "skipped" : "ok",
            detail));

        return updatedInfo.ModelId ?? string.Empty;
    }

    private static CrsReference BuildCrsReference(int projectEpsg)
    {
        // Finding 5: Strictly resolve from CrsRegistry; NEVER construct a fallback CrsReference for unsupported codes.
        return KanizuBootstrapManifestLoader.ResolveSupportedMetricProjectedCrs(projectEpsg).ToReference();
    }

    private static Dictionary<string, (Level Level, ViewPlan FloorPlan)> SyncLevelsAndFloorPlans(
        Document doc,
        IReadOnlyList<BootstrapLevelSyncItem> levelPlans,
        HashSet<long>? step1CreatedLevelIds,
        KanizuBootstrapSyncResult result,
        out List<PersistedBootstrapLevelBinding> levelBindings)
    {
        Dictionary<string, (Level Level, ViewPlan FloorPlan)> map = new(StringComparer.OrdinalIgnoreCase);
        List<PersistedBootstrapLevelBinding> bindings = new(levelPlans.Count);

        ViewFamilyType? floorPlanType = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.FloorPlan);

        bool needsLevelMetadataWrites = levelPlans.Any(i => i.WriteGisLevelId || i.WriteGisShortName || i.WriteGisOrdinal);
        string? sharedParamsPath = needsLevelMetadataWrites ? ScopedSharedParametersFile.EnsureShippedFilePath() : null;

        using (sharedParamsPath is not null ? new ScopedSharedParametersFile(doc.Application, sharedParamsPath) : null)
        {
            RunVerifiedTransaction(doc, "Kanizu Bootstrap: Sync Levels & Floor Plans", () =>
            {
                if (needsLevelMetadataWrites)
                {
                    new SharedParameterManager(doc).EnsureParameters(result.Warnings);
                    doc.Regenerate();
                }

                Dictionary<long, List<ViewPlan>> existingPlanGroups = GroupFloorPlansByLevelId(doc);

                foreach (BootstrapLevelSyncItem item in levelPlans)
                {
                    double targetFeet = item.InternalElevationMeters * MetersToFeet;
                    Level? level = null;

                    if (item.MatchedLevelElementId.HasValue)
                    {
                        level = doc.GetElement(new ElementId(item.MatchedLevelElementId.Value)) as Level;
                    }

                    if (level is null)
                    {
                        level = Level.Create(doc, targetFeet);
                        TryRenameElement(level, item.Name);
                        result.LevelsCreated++;
                    }
                    else
                    {
                        double deltaFeet = targetFeet - level.ProjectElevation;
                        if (Math.Abs(deltaFeet) > LevelMoveToleranceFeet)
                        {
                            ElementTransformUtils.MoveElement(doc, level.Id, new XYZ(0.0d, 0.0d, deltaFeet));
                        }

                        if (step1CreatedLevelIds is not null && step1CreatedLevelIds.Contains(level.Id.Value))
                        {
                            result.LevelsCreated++;
                        }
                        else
                        {
                            result.LevelsReused++;
                        }
                    }

                    // P0-3 Hard Rule 5 & Finding 6: Write fields that are genuinely empty or explicitly authorized
                    // for overwrite, and FAIL immediately on missing, read-only, incompatible, or Set()==false parameters.
                    if (item.WriteGisLevelId)
                    {
                        SetRequiredSharedString(level, GisSharedParameters.LevelId, item.LevelId);
                    }

                    if (item.WriteGisShortName)
                    {
                        SetRequiredSharedString(level, GisSharedParameters.ShortName, item.Name);
                    }

                    if (item.WriteGisOrdinal)
                    {
                        SetRequiredSharedInt(level, GisSharedParameters.Ordinal, item.Ordinal);
                    }

                    bindings.Add(new PersistedBootstrapLevelBinding
                    {
                        ManifestLevelId = item.LevelId,
                        RevitLevelUniqueId = level.UniqueId ?? string.Empty,
                        RevitLevelElementId = level.Id.Value,
                        SyncKey = item.LevelId,
                        HandoverLabels = item.HandoverLabels.ToList(),
                    });

                    ViewPlan? floorPlan = null;
                    if (item.MatchedFloorPlanViewId.HasValue)
                    {
                        ViewPlan? matched = doc.GetElement(new ElementId(item.MatchedFloorPlanViewId.Value)) as ViewPlan;
                        if (matched is not null
                            && !matched.Name.StartsWith("GIS_Export_", StringComparison.OrdinalIgnoreCase))
                        {
                            floorPlan = matched;
                        }
                    }

                    if (floorPlan is null)
                    {
                        floorPlan = SelectPreferredFloorPlan(item.Name, level.Id.Value, existingPlanGroups);
                    }

                    if (floorPlan is null && floorPlanType is not null)
                    {
                        floorPlan = ViewPlan.Create(doc, floorPlanType.Id, level.Id);
                        TryRenameElement(floorPlan, item.TargetFloorPlanViewName);
                        if (!existingPlanGroups.TryGetValue(level.Id.Value, out List<ViewPlan>? group))
                        {
                            group = new List<ViewPlan>();
                            existingPlanGroups[level.Id.Value] = group;
                        }

                        group.Add(floorPlan);
                        result.FloorPlanViewsCreated++;
                    }

                    if (floorPlan is not null)
                    {
                        map[item.LevelId] = (level, floorPlan);
                        map[item.Name] = (level, floorPlan);
                    }
                    else
                    {
                        result.Warnings.Add($"No FloorPlan ViewFamilyType found; level '{item.Name}' has no floor plan view for 2D GDB linking.");
                    }
                }
            });
        }

        levelBindings = bindings;
        result.Steps.Add(new KanizuBootstrapStepSummary(
            KanizuBootstrapSyncPlanner.StepLevels,
            "Levels & Floor Plans",
            "ok",
            $"{result.LevelsCreated} created, {result.LevelsReused} matched, {result.FloorPlanViewsCreated} floor plan view(s) created."));

        return map;
    }

    private static void StagePlannedDxf(
        string bootstrapDirectory,
        BootstrapDxfLinkPlan linkPlan,
        BootstrapCoordinateSetupPlan coordPlan,
        KanizuBootstrapExternalDxfStage dxfStage,
        Dictionary<string, BootstrapDxfPlanResult> stagedPlans,
        KanizuBootstrapSyncResult result)
    {
        if (linkPlan.Action == BootstrapDxfLinkAction.SkipDisabled
            || linkPlan.Action == BootstrapDxfLinkAction.SkipMissingSource)
        {
            return;
        }

        BootstrapDxfPlanResult dxfPlan = KanizuBootstrapDxfPlanner.PlanFromGeoJsonFile(
            linkPlan.SourceGeoJsonPath,
            linkPlan.Kind);
        result.Warnings.AddRange(dxfPlan.Warnings);
        stagedPlans[linkPlan.OutputDxfPath] = dxfPlan;

        if (dxfPlan.IsEmpty)
        {
            return;
        }

        List<PlateauContextOutlinesDxfWriter.OutlineFeature> outlines = dxfPlan.Outlines
            .Select(o => new PlateauContextOutlinesDxfWriter.OutlineFeature(
                o.Layer,
                o.VerticesMetres,
                sourceId: o.SourceId,
                layerColor: new DxfLayerColor(o.Color.TrueColor, o.Color.Aci)))
            .ToList();

        List<PlateauContextOutlinesDxfWriter.LineFeature> lines = dxfPlan.Lines
            .Select(l => new PlateauContextOutlinesDxfWriter.LineFeature(
                l.Layer,
                l.VerticesMetres,
                sourceId: l.SourceId,
                layerColor: new DxfLayerColor(l.Color.TrueColor, l.Color.Aci)))
            .ToList();

        Vector3d crsMarker = new(
            coordPlan.EastingMeters,
            coordPlan.NorthingMeters,
            coordPlan.ElevationTpMeters);

        dxfStage.StageWrite(linkPlan.OutputDxfPath, targetPath =>
        {
            // Finding 1 defense in depth: re-verify destination file path itself is not a symlink/reparse point before opening.
            KanizuBootstrapDxfPathResolver.ValidateOutputFilePath(bootstrapDirectory, targetPath);
            using StreamWriter writer = new(targetPath, append: false, encoding: Encoding.ASCII);
            PlateauContextOutlinesDxfWriter.WriteResult writeResult = PlateauContextOutlinesDxfWriter.Write(
                writer,
                outlines,
                Array.Empty<PlateauContextOutlinesDxfWriter.AreaFeature>(),
                lines,
                crsMarker,
                Vector3d.Zero,
                PlateauDxfRoadFillMode.R12SolidTriangles);
            result.Warnings.AddRange(writeResult.Warnings);
        });
    }

    private static void ExecuteDxfLinkStep(
        Document doc,
        string stepId,
        string stepTitle,
        BootstrapDxfLinkPlan linkPlan,
        Dictionary<string, BootstrapDxfPlanResult> stagedDxfPlansByPath,
        Dictionary<string, (Level Level, ViewPlan FloorPlan)> levelsByKey,
        KanizuBootstrapSyncResult result)
    {
        if (linkPlan.Action == BootstrapDxfLinkAction.SkipDisabled
            || linkPlan.Action == BootstrapDxfLinkAction.SkipMissingSource)
        {
            result.Steps.Add(new KanizuBootstrapStepSummary(
                stepId,
                stepTitle,
                "skipped",
                linkPlan.Action == BootstrapDxfLinkAction.SkipDisabled
                    ? "Disabled by options."
                    : "Source GeoJSON not present."));
            return;
        }

        string detail = LinkOrReloadStagedDxf(doc, linkPlan, stagedDxfPlansByPath, levelsByKey, result);
        result.Steps.Add(new KanizuBootstrapStepSummary(stepId, stepTitle, "ok", detail));
    }

    private static void ExecuteFloorGdbDxfSteps(
        Document doc,
        IReadOnlyList<BootstrapDxfLinkPlan> floorPlans,
        Dictionary<string, BootstrapDxfPlanResult> stagedDxfPlansByPath,
        Dictionary<string, (Level Level, ViewPlan FloorPlan)> levelsByKey,
        KanizuBootstrapSyncResult result)
    {
        int linked = 0;
        int reloaded = 0;
        int skipped = 0;

        foreach (BootstrapDxfLinkPlan linkPlan in floorPlans)
        {
            if (linkPlan.Action == BootstrapDxfLinkAction.SkipDisabled
                || linkPlan.Action == BootstrapDxfLinkAction.SkipMissingSource)
            {
                skipped++;
                continue;
            }

            int beforeCreated = result.DxfLinksCreated;
            int beforeReloaded = result.DxfLinksReloaded;
            LinkOrReloadStagedDxf(doc, linkPlan, stagedDxfPlansByPath, levelsByKey, result);
            linked += result.DxfLinksCreated - beforeCreated;
            reloaded += result.DxfLinksReloaded - beforeReloaded;
        }

        result.Steps.Add(new KanizuBootstrapStepSummary(
            KanizuBootstrapSyncPlanner.StepFloorGdbDxfs,
            "Per-Floor 2D GDB DXFs",
            floorPlans.Count == 0 ? "skipped" : "ok",
            $"{linked} linked (ThisViewOnly), {reloaded} reloaded in place, {skipped} skipped."));
    }

    private static string LinkOrReloadStagedDxf(
        Document doc,
        BootstrapDxfLinkPlan linkPlan,
        Dictionary<string, BootstrapDxfPlanResult> stagedDxfPlansByPath,
        Dictionary<string, (Level Level, ViewPlan FloorPlan)> levelsByKey,
        KanizuBootstrapSyncResult result)
    {
        if (!stagedDxfPlansByPath.TryGetValue(linkPlan.OutputDxfPath, out BootstrapDxfPlanResult? dxfPlan) || dxfPlan.IsEmpty)
        {
            string msg = $"{linkPlan.OutputDxfFileName}: source GeoJSON produced no 2D geometry; skipped.";
            result.Warnings.Add(msg);
            return msg;
        }

        // P0-1: Managed CAD link reload & migration in place.
        // Verify LoadFrom success, TransactionStatus.Committed, AND resulting path; NO fresh-copy fallback on failure!
        if (linkPlan.Action == BootstrapDxfLinkAction.ReloadExistingLink)
        {
            if (!linkPlan.ExistingCadLinkTypeId.HasValue)
            {
                throw new InvalidOperationException(
                    $"Reload/migration plan for '{linkPlan.OutputDxfFileName}' is missing ExistingCadLinkTypeId.");
            }

            CADLinkType? existingLink = doc.GetElement(new ElementId(linkPlan.ExistingCadLinkTypeId.Value)) as CADLinkType;
            if (existingLink is null || !existingLink.IsExternalFileReference())
            {
                throw new InvalidOperationException(
                    $"Cannot reload/migrate CAD link '{linkPlan.OutputDxfFileName}' (type #{linkPlan.ExistingCadLinkTypeId.Value}): CADLinkType is missing or not an external file reference.");
            }

            RunVerifiedTransaction(doc, $"Kanizu Bootstrap: Reload {linkPlan.OutputDxfFileName}", () =>
            {
                LinkLoadResult? reloadResult = existingLink.LoadFrom(linkPlan.OutputDxfPath);
                if (reloadResult is null || !LinkLoadResult.IsCodeSuccess(reloadResult.LoadResult))
                {
                    throw new InvalidOperationException(
                        $"CADLinkType.LoadFrom('{linkPlan.OutputDxfPath}') failed for '{linkPlan.OutputDxfFileName}' (result: {reloadResult?.LoadResult.ToString() ?? "null"}).");
                }
            });

            string? resultingPath = TryGetCadLinkFilePath(existingLink);
            string expectedNormalized = KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(linkPlan.OutputDxfPath);
            string actualNormalized = !string.IsNullOrWhiteSpace(resultingPath)
                ? KanizuBootstrapDxfPathResolver.NormalizeLogicalPath(resultingPath!)
                : string.Empty;
            if (!string.Equals(actualNormalized, expectedNormalized, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"CADLinkType reload verification failed for '{linkPlan.OutputDxfFileName}': expected path '{expectedNormalized}', actual path '{actualNormalized}'.");
            }

            if (linkPlan.IsMigrationFromLegacyBundleDir && !string.IsNullOrWhiteSpace(linkPlan.LegacySourcePath))
            {
                if (!result.LegacyFilesForCleanup.Contains(linkPlan.LegacySourcePath!, StringComparer.OrdinalIgnoreCase))
                {
                    result.LegacyFilesForCleanup.Add(linkPlan.LegacySourcePath!);
                }
            }

            result.DxfLinksReloaded++;
            string migrationTag = linkPlan.IsMigrationFromLegacyBundleDir ? " (migrated externally)" : string.Empty;
            return $"Reloaded existing link '{linkPlan.OutputDxfFileName}'{migrationTag} ({dxfPlan.PolygonCount} poly, {dxfPlan.LineCount} line, {dxfPlan.PointCount} pt).";
        }

        View? targetView = ResolveTargetView(doc, linkPlan, levelsByKey);
        if (linkPlan.ThisViewOnly && targetView is null)
        {
            throw new InvalidOperationException(
                $"Cannot link view-specific DXF '{linkPlan.OutputDxfFileName}': matching FloorPlan view for level '{linkPlan.TargetLevelName ?? linkPlan.TargetLevelId}' was not found.");
        }

        PlateauContextDxfImporter importer = new();
        importer.LinkDxf(
            doc,
            linkPlan.OutputDxfPath,
            targetView,
            linkPlan.UseSharedPlacement ? ImportPlacement.Shared : ImportPlacement.Origin,
            linkPlan.ThisViewOnly);

        result.DxfLinksCreated++;
        string viewInfo = targetView is not null ? $" on view '{targetView.Name}'" : string.Empty;
        string viewOnlyTag = linkPlan.ThisViewOnly ? " [ThisViewOnly]" : " [Shared]";
        return $"Linked '{linkPlan.OutputDxfFileName}'{viewInfo}{viewOnlyTag} ({dxfPlan.PolygonCount} poly, {dxfPlan.LineCount} line, {dxfPlan.PointCount} pt).";
    }

    private static void ExecuteContextBuildingsStep(
        Document doc,
        BootstrapContextBuildingsPlan ctxPlan,
        BootstrapCoordinateSetupPlan coordPlan,
        KanizuBootstrapSyncResult result)
    {
        if (ctxPlan.Action == BootstrapContextBuildingsAction.SkipDisabled)
        {
            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepContextBuildings3D,
                "3D Context Buildings",
                "skipped",
                "Disabled by options."));
            return;
        }

        if (ctxPlan.Action == BootstrapContextBuildingsAction.SkipEmpty)
        {
            bool removedStale = DeleteExistingContextBuildingsIfPresent(doc, ctxPlan.ExistingElementId);
            string detail = $"No qualifying KNZ_SITE_BUILDING features with heightM > 0.5 m (seen: {ctxPlan.TotalBuildingFeaturesSeen})"
                + (removedStale ? "; removed stale KNZ_Ref_ContextBuildings_3D." : ".");
            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepContextBuildings3D,
                "3D Context Buildings",
                "skipped",
                detail));
            return;
        }

        VerticalImportReferenceFrame frame = ResolveContextBuildingsReferenceFrame(doc, coordPlan)
            ?? throw new InvalidOperationException("Could not resolve shared-coordinate reference frame for 3D context buildings.");

        double shortCurveTol = doc.Application.ShortCurveTolerance;
        int extrudedCount = 0;
        bool replaced = false;
        int failedPrisms = 0;
        bool builtAny = false;

        using RevitTransaction tx = new(doc, "Kanizu Bootstrap: Sync 3D Context Buildings");
        if (tx.Start() != TransactionStatus.Started)
        {
            throw new InvalidOperationException("Revit failed to start the 3D context buildings transaction.");
        }

        try
        {
            ElementId materialId = GetOrCreateContextBuildingMaterial(doc, ctxPlan.MaterialName);
            SolidOptions solidOptions = new(materialId, ElementId.InvalidElementId);

            List<GeometryObject> solids = new(ctxPlan.Buildings.Count);

            foreach (BootstrapContextBuildingPrism prism in ctxPlan.Buildings)
            {
                Solid? solid = TryExtrudeBuildingPrism(prism, frame, shortCurveTol, solidOptions);
                if (solid is not null && solid.Volume > 1e-6d)
                {
                    solids.Add(solid);
                }
                else
                {
                    failedPrisms++;
                }
            }

            if (solids.Count == 0)
            {
                tx.RollBack();
                string warn = $"No valid 3D context building extrusions could be built ({failedPrisms} skipped).";
                result.Warnings.Add(warn);
                result.Steps.Add(new KanizuBootstrapStepSummary(
                    KanizuBootstrapSyncPlanner.StepContextBuildings3D,
                    "3D Context Buildings",
                    "skipped",
                    warn));
                return;
            }

            DirectShape? existingDs = ctxPlan.ExistingElementId.HasValue
                ? doc.GetElement(new ElementId(ctxPlan.ExistingElementId.Value)) as DirectShape
                : FindExistingContextBuildingsDirectShape(doc);

            ElementId massCatId = new(BuiltInCategory.OST_Mass);
            DirectShape targetDs;

            if (existingDs is not null
                && existingDs.Category is not null
                && existingDs.Category.Id == massCatId)
            {
                targetDs = existingDs;
                replaced = true;
            }
            else
            {
                if (existingDs is not null)
                {
                    doc.Delete(existingDs.Id);
                    replaced = true;
                }

                targetDs = DirectShape.CreateElement(doc, massCatId);
            }

            targetDs.ApplicationId = ctxPlan.ApplicationId;
            targetDs.ApplicationDataId = ctxPlan.ElementName;
            targetDs.Name = ctxPlan.ElementName;
            targetDs.SetShape(solids);

            TransactionStatus commitStatus = tx.Commit();
            if (commitStatus != TransactionStatus.Committed)
            {
                throw new InvalidOperationException(
                    $"Revit did not commit the 3D context buildings transaction (status: {commitStatus}).");
            }

            extrudedCount = solids.Count;
            builtAny = true;
        }
        catch
        {
            if (tx.GetStatus() == TransactionStatus.Started)
            {
                tx.RollBack();
            }

            throw;
        }

        if (builtAny)
        {
            result.ContextBuildingsExtruded = extrudedCount;
            result.ContextBuildingsReplaced = replaced;
            if (failedPrisms > 0)
            {
                result.Warnings.Add($"Skipped {failedPrisms} malformed surrounding building polygon(s) during 3D prism extrusion.");
            }

            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepContextBuildings3D,
                "3D Context Buildings",
                "ok",
                $"{(replaced ? "Replaced" : "Created")} '{ctxPlan.ElementName}' (OST_Mass) with {extrudedCount} LOD1 prism(s)"
                + (ctxPlan.SkippedByCapCount > 0 ? $" (capped +{ctxPlan.SkippedByCapCount} farther buildings)." : ".")));
        }
    }

    private static ShellImportLinkFile? ExecuteShellImportStep(
        Document doc,
        BootstrapHandoverStepPlan shellPlan,
        KanizuBootstrapHandoverPreflightResult preflightHandovers,
        ProjectedHandoverV2Plan? shell,
        GlobalV2DeletionResult globalDeletions,
        ShellImportLinkFile? existingLink,
        KanizuSyncBindingStorePayload? workingV2Bindings,
        KanizuBootstrapSyncResult result)
    {
        if (shellPlan.Action != BootstrapHandoverAction.ExecuteImport || string.IsNullOrWhiteSpace(shellPlan.FilePath))
        {
            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepShellImport,
                "3D Station Shell Import",
                "skipped",
                shellPlan.Action == BootstrapHandoverAction.SkipDisabled
                    ? "Disabled by options."
                    : "Station shell handover not declared."));
            return null;
        }

        if (preflightHandovers.HasShellV2)
        {
            HandoverV2ExecutionSummary v2Summary = KanizuHandoverV2Executor.Execute(
                doc,
                shell ?? throw new InvalidOperationException("v2 station shell handover was not planned."),
                workingV2Bindings ?? throw new InvalidOperationException("kanizu-sync working bindings were not initialized for v2 shell import."),
                globalDeletions);
            result.ShellElementsDeleted = globalDeletions.ShellDeletedBindings;
            result.ShellRevitElementsDeleted = globalDeletions.ShellDeletedElements;

            result.ShellElementsCreated = v2Summary.Created;
            result.ShellElementsUpdated = v2Summary.Updated;
            result.Warnings.AddRange(v2Summary.Warnings);
            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepShellImport,
                "3D Station Shell Import (v2)",
                "ok",
                $"Created {v2Summary.Created}, updated {v2Summary.Updated}, skipped {v2Summary.Skipped}, levels adopted {v2Summary.LevelsAdopted}, " +
                KanizuBootstrapSyncResult.DeletedSummary(result.ShellElementsDeleted, result.ShellRevitElementsDeleted) + "."));
            return null;
        }

        StationShellDocument sourceDoc = preflightHandovers.ValidatedShellV1
            ?? throw new KanizuBootstrapPreflightException(
                "BS-HO-SHELL-UNCACHED",
                $"Station shell handover '{shellPlan.FilePath}' was not validated in preflight.");

        ShellImportPlanRequest request = new()
        {
            Path = shellPlan.FilePath!,
            UpdateExistingOnChange = shellPlan.UpdateExistingOnChange,
        };

        ShellImportWork.Prepared prepared = ShellImportWork.Prepare(
            doc,
            request,
            sourceDoc,
            existingLinkOverride: existingLink,
            loadSidecarLinkFile: false);

        ShellImportApplyResponse apply = ShellImportWork.Apply(
            doc,
            prepared,
            request,
            useOuterTransactionGroup: true,
            persistSidecarFile: false,
            out ShellImportLinkFile? updatedLink);

        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
            "station-shell",
            apply.Failed,
            apply.Results?.Select(r => (
                r.Id ?? string.Empty,
                r.Kind ?? string.Empty,
                r.Action ?? string.Empty,
                r.Status ?? string.Empty,
                r.Message ?? string.Empty,
                (string?)r.UniqueId)),
            uid => !string.IsNullOrWhiteSpace(uid) && doc.GetElement(uid) is not null);

        result.ShellElementsCreated = apply.Created;
        result.ShellElementsUpdated = apply.Updated;
        if (apply.Warnings is not null)
        {
            foreach (var w in apply.Warnings)
            {
                if (!string.IsNullOrWhiteSpace(w?.Message))
                {
                    result.Warnings.Add($"[ShellImport:{w!.Code}] {w.Message}");
                }
            }
        }

        result.Steps.Add(new KanizuBootstrapStepSummary(
            KanizuBootstrapSyncPlanner.StepShellImport,
            "3D Station Shell Import",
            "ok",
            $"Created {apply.Created}, updated {apply.Updated}, skipped {apply.Skipped}."));

        return updatedLink;
    }

    private static VerticalImportLinkFile? ExecuteVerticalImportStep(
        Document doc,
        BootstrapHandoverStepPlan verticalPlan,
        KanizuBootstrapHandoverPreflightResult preflightHandovers,
        ProjectedHandoverV2Plan? vertical,
        GlobalV2DeletionResult globalDeletions,
        VerticalImportLinkFile? existingLink,
        KanizuSyncBindingStorePayload? workingV2Bindings,
        KanizuBootstrapSyncResult result)
    {
        if (verticalPlan.Action != BootstrapHandoverAction.ExecuteImport || string.IsNullOrWhiteSpace(verticalPlan.FilePath))
        {
            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepVerticalImport,
                "3D Vertical Circulation Import",
                "skipped",
                verticalPlan.Action == BootstrapHandoverAction.SkipDisabled
                    ? "Disabled by options."
                    : "Vertical circulation handover not declared."));
            return null;
        }

        if (preflightHandovers.HasVerticalV2)
        {
            HandoverV2ExecutionSummary v2Summary = KanizuHandoverV2Executor.Execute(
                doc,
                vertical ?? throw new InvalidOperationException("v2 vertical circulation handover was not planned."),
                workingV2Bindings ?? throw new InvalidOperationException("kanizu-sync working bindings were not initialized for v2 vertical import."),
                globalDeletions);
            result.VerticalElementsDeleted = globalDeletions.VerticalDeletedBindings;
            result.VerticalRevitElementsDeleted = globalDeletions.VerticalDeletedElements;

            result.VerticalElementsCreated = v2Summary.Created;
            result.VerticalElementsUpdated = v2Summary.Updated;
            result.Warnings.AddRange(v2Summary.Warnings);
            result.Steps.Add(new KanizuBootstrapStepSummary(
                KanizuBootstrapSyncPlanner.StepVerticalImport,
                "3D Vertical Circulation Import (v2)",
                "ok",
                $"Created {v2Summary.Created}, updated {v2Summary.Updated}, skipped {v2Summary.Skipped}, " +
                KanizuBootstrapSyncResult.DeletedSummary(result.VerticalElementsDeleted, result.VerticalRevitElementsDeleted) + "."));
            return null;
        }

        VerticalCirculationDocument sourceDoc = preflightHandovers.ValidatedVerticalV1
            ?? throw new KanizuBootstrapPreflightException(
                "BS-HO-VERTICAL-UNCACHED",
                $"Vertical circulation handover '{verticalPlan.FilePath}' was not validated in preflight.");

        VerticalImportPlanRequest request = new()
        {
            Path = verticalPlan.FilePath!,
            UpdateExistingOnChange = verticalPlan.UpdateExistingOnChange,
        };

        VerticalImportWork.Prepared prepared = VerticalImportWork.Prepare(
            doc,
            request,
            sourceDoc,
            existingLinkOverride: existingLink,
            loadSidecarLinkFile: false);

        VerticalImportApplyResponse apply = VerticalImportWork.Apply(
            doc,
            prepared,
            request,
            useOuterTransactionGroup: true,
            persistSidecarFile: false,
            out VerticalImportLinkFile? updatedLink);

        // F11: Collect ALL linked Revit UniqueIds per base canonical ID (including every secondary ::host: void opening)
        // so ValidateApplyOutcome verifies live existence of BOTH primary AND every secondary opening on SkipExisting items.
        Dictionary<string, IReadOnlyList<string>>? linkedUniqueIdsByItemId = null;
        if (updatedLink?.Elements is { Count: > 0 })
        {
            Dictionary<string, List<string>> grouped = new(StringComparer.Ordinal);
            foreach (VerticalImportLinkElement linkElem in updatedLink.Elements)
            {
                string baseId = VerticalImportLinkFile.GetBaseCanonicalId(linkElem.CanonicalId);
                if (string.IsNullOrWhiteSpace(baseId))
                {
                    continue;
                }

                if (!grouped.TryGetValue(baseId, out List<string>? uidList))
                {
                    uidList = new List<string>();
                    grouped[baseId] = uidList;
                }

                uidList.Add(linkElem.ElementUniqueId ?? string.Empty);
            }

            linkedUniqueIdsByItemId = grouped.ToDictionary(
                kvp => kvp.Key,
                kvp => (IReadOnlyList<string>)Array.AsReadOnly(kvp.Value.ToArray()),
                StringComparer.Ordinal);
        }

        KanizuBootstrapHandoverPreflight.ValidateApplyOutcome(
            "vertical-circulation",
            apply.Failed,
            apply.Results?.Select(r => (
                r.Id ?? string.Empty,
                r.Kind ?? string.Empty,
                r.Action ?? string.Empty,
                r.Status ?? string.Empty,
                r.Message ?? string.Empty,
                (string?)r.UniqueId)),
            uid => !string.IsNullOrWhiteSpace(uid) && doc.GetElement(uid) is Element elem && elem.IsValidObject,
            linkedUniqueIdsByItemId);

        result.VerticalElementsCreated = apply.Created;
        result.VerticalElementsUpdated = apply.Updated;
        if (apply.Warnings is not null)
        {
            foreach (var w in apply.Warnings)
            {
                if (!string.IsNullOrWhiteSpace(w?.Message))
                {
                    result.Warnings.Add($"[VerticalImport:{w!.Code}] {w.Message}");
                }
            }
        }

        result.Steps.Add(new KanizuBootstrapStepSummary(
            KanizuBootstrapSyncPlanner.StepVerticalImport,
            "3D Vertical Circulation Import",
            "ok",
            $"Created {apply.Created}, updated {apply.Updated}, skipped {apply.Skipped}."));

        return updatedLink;
    }

    private static void PersistBootstrapSyncState(
        Document doc,
        LoadedKanizuBootstrap loaded,
        BootstrapCoordinateSetupPlan coordPlan,
        string resolvedModelId,
        List<PersistedBootstrapLevelBinding> levelBindings,
        KanizuBootstrapSyncState? existingSyncState,
        ShellImportLinkFile? updatedShellLink,
        VerticalImportLinkFile? updatedVerticalLink,
        KanizuSyncBindingStorePayload? updatedV2Bindings)
    {
        // Finding 7 & Finding 8: Always verify live transform can be sampled (fail closed on error),
        // and preserve the ORIGINAL adopted anchor + transform baseline when placement was skipped!
        SampledSharedCoordinateTransformSnapshot liveTransform = SampleLiveSharedCoordinateTransform(doc);
        (AdoptedBootstrapAnchorSnapshot nextAnchor, SampledSharedCoordinateTransformSnapshot nextTransform) =
            KanizuBootstrapSyncPlanner.ResolveNextPersistedBaseline(coordPlan, existingSyncState, liveTransform);

        KanizuBootstrapSyncState nextState = new()
        {
            SchemaVersion = 1,
            StationUuid = NormalizeOptional(loaded.Manifest.StationUuid) ?? existingSyncState?.StationUuid,
            StationId = loaded.Manifest.StationId.Trim(),
            StationName = loaded.Manifest.StationName.Trim(),
            ModelId = resolvedModelId,
            AdoptedAnchor = nextAnchor,
            AdoptedTransform = nextTransform,
            LevelBindings = levelBindings,
            LastSyncedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            LegacyShellLinkJson = updatedShellLink is not null
                ? JsonConvert.SerializeObject(updatedShellLink)
                : existingSyncState?.LegacyShellLinkJson,
            LegacyVerticalLinkJson = updatedVerticalLink is not null
                ? JsonConvert.SerializeObject(updatedVerticalLink)
                : existingSyncState?.LegacyVerticalLinkJson,
        };

        ModuleStateStorage moduleStateStore = new();
        KanizuSyncStorage syncStorage = new();
        RevitDocumentHandle handle = new(doc);
        RunVerifiedTransaction(doc, "Kanizu Bootstrap: Persist Sync State & Adopted Anchor", () =>
        {
            moduleStateStore.Save(handle, ModuleStateIds.BootstrapSync, nextState);
            if (updatedV2Bindings is not null)
            {
                syncStorage.Save(handle, updatedV2Bindings);
            }
        });
    }

    /// <summary>
    /// Shared elevation, in metres, of each bound level by manifest level ID, read from
    /// <see cref="Document.ActiveProjectLocation"/> above the survey point as the live transform is sampled.
    /// </summary>
    private static Dictionary<string, double> ReadLevelSharedElevations(
        Document doc,
        IEnumerable<PersistedBootstrapLevelBinding> bindings)
    {
        ProjectLocation location = doc.ActiveProjectLocation
            ?? throw new InvalidOperationException("Final state verification failed: ActiveProjectLocation is null, so level shared elevations cannot be read back.");
        XYZ surveyPoint = BasePoint.GetSurveyPoint(doc)?.Position
            ?? throw new InvalidOperationException("Final state verification failed: the survey point is missing, so level shared elevations cannot be read back.");

        Dictionary<string, double> sharedByLevelId = new(StringComparer.OrdinalIgnoreCase);
        foreach (PersistedBootstrapLevelBinding binding in bindings)
        {
            if (doc.GetElement(binding.RevitLevelUniqueId) is not Level level)
            {
                continue;
            }

            ProjectPosition position = location.GetProjectPosition(new XYZ(surveyPoint.X, surveyPoint.Y, level.ProjectElevation))
                ?? throw new InvalidOperationException($"Final state verification failed: no shared position for level '{level.Name}'.");
            sharedByLevelId[binding.ManifestLevelId] = position.Elevation * FeetToMeters;
        }

        return sharedByLevelId;
    }

    private static void VerifyFinalDocumentState(
        Document doc,
        KanizuBootstrapSyncPlan plan,
        string expectedModelId,
        string bootstrapDirectory,
        KanizuSyncBindingStorePayload? expectedV2Bindings,
        bool createdFromTemplate)
    {
        RevitDocumentHandle handle = new(doc);
        GeoProjectInfo? storedGeo = new GeoProjectInfoStorage().Load(handle);
        if (storedGeo is null || string.IsNullOrWhiteSpace(storedGeo.ModelId))
        {
            throw new InvalidOperationException("Final state verification failed: GeoProjectInfo or ModelId was not persisted.");
        }

        if (!string.Equals(storedGeo.ModelId!.Trim(), expectedModelId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Final state verification failed: persisted ModelId '{storedGeo.ModelId}' does not match expected '{expectedModelId}'.");
        }

        KanizuBootstrapSyncState? storedState = new ModuleStateStorage().Load<KanizuBootstrapSyncState>(handle, ModuleStateIds.BootstrapSync);
        if (storedState?.AdoptedAnchor is null || storedState.AdoptedTransform is null)
        {
            throw new InvalidOperationException("Final state verification failed: adopted anchor and transform state were not persisted.");
        }

        if (expectedV2Bindings is not null)
        {
            KanizuSyncBindingStorePayload storedV2 = new KanizuSyncStorage().Load(handle);
            if (!storedV2.ContentEquals(expectedV2Bindings, out string difference))
            {
                throw new InvalidOperationException(
                    $"Final state verification failed: persisted kanizu-sync bindings differ from the applied state: {difference}");
            }
        }

        // Finding 6 & P1-8: Read back all bound Revit level metadata (level_id, short_name, ordinal) and confirm exact match before assimilation!
        // Created projects verify strictly by frozen GUID (no name fallback).
        List<ExistingBootstrapLevelSnapshot> actualLevels = new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .Select(lvl => new ExistingBootstrapLevelSnapshot
            {
                ElementId = lvl.Id.Value,
                UniqueId = lvl.UniqueId,
                Name = lvl.Name ?? string.Empty,
                InternalElevationMeters = lvl.ProjectElevation * FeetToMeters,
                GisLevelId = createdFromTemplate
                    ? ReadSharedStringStrictByGuid(lvl, GisSharedParameters.LevelId)
                    : ReadSharedString(lvl, GisSharedParameters.LevelId),
                GisShortName = createdFromTemplate
                    ? ReadSharedStringStrictByGuid(lvl, GisSharedParameters.ShortName)
                    : ReadSharedString(lvl, GisSharedParameters.ShortName),
                GisOrdinal = createdFromTemplate
                    ? ReadSharedIntStrictByGuid(lvl, GisSharedParameters.Ordinal)
                    : ReadSharedInt(lvl, GisSharedParameters.Ordinal),
            })
            .ToList();

        List<PersistedBootstrapLevelBinding> persistedBindings = storedState.LevelBindings ?? new List<PersistedBootstrapLevelBinding>();
        KanizuBootstrapSyncPlanner.VerifyFinalLevelMetadataReadback(
            plan.Levels,
            persistedBindings,
            actualLevels);

        // Every bound level must sit at its manifest T.P. elevation in the live shared frame.
        KanizuBootstrapSyncPlanner.VerifyLevelSharedElevationReadback(
            plan.Levels,
            ReadLevelSharedElevations(doc, persistedBindings));

        // P1-8: For newly created projects, verify shared parameter GUID bindings, ProjectInfo GUID readback,
        // expected loaded Starter Kit families, and real GIS_* export views on every required level BEFORE assimilation.
        if (createdFromTemplate)
        {
            ModelSnapshot finalSnapshot = ModelSnapshotReader.Read(doc);
            ObservedProjectInfoGuidReadback projectInfoReadback = NewKanizuProjectBootstrapper.ReadProjectInfoStrictByGuid(doc);
            List<string> loadedFamilyNames = NewKanizuProjectBootstrapper.ReadLoadedFamilyNames(doc);
            List<ObservedGisExportViewInfo> observedExportViews = NewKanizuProjectBootstrapper.ReadObservedGisExportViews(doc);

            KanizuBootstrapSyncPlanner.VerifyFinalCreatedProjectReadiness(
                plan.Levels,
                persistedBindings,
                finalSnapshot.BoundParameters.Values.ToList(),
                projectInfoReadback,
                loadedFamilyNames,
                observedExportViews);
        }

        // Verify no planned CAD link ended up pointing inside the replaceable bootstrap bundle directory B.
        if (KanizuBootstrapDxfPathResolver.IsEqualOrBeneath(plan.DxfOutputDirectory, bootstrapDirectory))
        {
            throw new InvalidOperationException(
                $"Final state verification failed: DXF output directory '{plan.DxfOutputDirectory}' is inside bootstrap directory '{bootstrapDirectory}'.");
        }
    }

    internal static void RunVerifiedTransaction(Document doc, string name, Action body)
    {
        using RevitTransaction tx = new(doc, name);
        if (tx.Start() != TransactionStatus.Started)
        {
            throw new InvalidOperationException($"Revit failed to start transaction '{name}'.");
        }

        try
        {
            body();
            TransactionStatus commitStatus = tx.Commit();
            if (commitStatus != TransactionStatus.Committed)
            {
                throw new InvalidOperationException(
                    $"Revit did not commit transaction '{name}' (status: {commitStatus}).");
            }
        }
        catch
        {
            if (tx.GetStatus() == TransactionStatus.Started)
            {
                tx.RollBack();
            }

            throw;
        }
    }

    private static Solid? TryExtrudeBuildingPrism(
        BootstrapContextBuildingPrism prism,
        VerticalImportReferenceFrame frame,
        double shortCurveTol,
        SolidOptions solidOptions)
    {
        double baseZFeet = frame.ToLocalElevationFeet(prism.BaseElevationTpMeters);
        double heightFeet = prism.HeightMeters * MetersToFeet;
        if (heightFeet <= shortCurveTol)
        {
            return null;
        }

        CurveLoop? outerLoop = TryBuildCurveLoop(prism.ExteriorRingMetres, frame, baseZFeet, shortCurveTol);
        if (outerLoop is null)
        {
            return null;
        }

        List<CurveLoop> loops = new() { outerLoop };
        foreach (IReadOnlyList<(double X, double Y)> hole in prism.InteriorRingsMetres)
        {
            CurveLoop? holeLoop = TryBuildCurveLoop(hole, frame, baseZFeet, shortCurveTol);
            if (holeLoop is not null)
            {
                loops.Add(holeLoop);
            }
        }

        try
        {
            return GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, heightFeet, solidOptions);
        }
        catch (Exception)
        {
            // Fall back to outer shell only if an interior courtyard ring caused a Revit loop validation error.
            if (loops.Count > 1)
            {
                try
                {
                    return GeometryCreationUtilities.CreateExtrusionGeometry(
                        new List<CurveLoop> { outerLoop },
                        XYZ.BasisZ,
                        heightFeet,
                        solidOptions);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            return null;
        }
    }

    private static CurveLoop? TryBuildCurveLoop(
        IReadOnlyList<(double X, double Y)> ringMetres,
        VerticalImportReferenceFrame frame,
        double zFeet,
        double shortCurveTol)
    {
        if (ringMetres.Count < 3)
        {
            return null;
        }

        List<XYZ> points = new(ringMetres.Count);
        foreach ((double easting, double northing) in ringMetres)
        {
            (double xFeet, double yFeet) = frame.ToLocalFeet(easting, northing);
            XYZ pt = new(xFeet, yFeet, zFeet);
            if (points.Count == 0 || points[points.Count - 1].DistanceTo(pt) > shortCurveTol)
            {
                points.Add(pt);
            }
        }

        while (points.Count > 1 && points[0].DistanceTo(points[points.Count - 1]) <= shortCurveTol)
        {
            points.RemoveAt(points.Count - 1);
        }

        if (points.Count < 3)
        {
            return null;
        }

        try
        {
            CurveLoop loop = new();
            for (int i = 0; i < points.Count; i++)
            {
                XYZ a = points[i];
                XYZ b = points[(i + 1) % points.Count];
                if (a.DistanceTo(b) <= shortCurveTol)
                {
                    return null;
                }

                loop.Append(Line.CreateBound(a, b));
            }

            return loop;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ElementId GetOrCreateContextBuildingMaterial(Document doc, string materialName)
    {
        Material? existing = new FilteredElementCollector(doc)
            .OfClass(typeof(Material))
            .Cast<Material>()
            .FirstOrDefault(m => string.Equals(m.Name, materialName, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            return existing.Id;
        }

        try
        {
            ElementId createdId = Material.Create(doc, materialName);
            if (doc.GetElement(createdId) is Material mat)
            {
                mat.Color = new Color(200, 206, 212);
                mat.Transparency = 45;
                mat.Smoothness = 20;
                mat.Shininess = 10;
            }

            return createdId;
        }
        catch (Exception)
        {
            return ElementId.InvalidElementId;
        }
    }

    private static DirectShape? FindExistingContextBuildingsDirectShape(Document doc)
    {
        return new FilteredElementCollector(doc)
            .OfClass(typeof(DirectShape))
            .Cast<DirectShape>()
            .FirstOrDefault(ds =>
                string.Equals(ds.Name, KanizuBootstrapContract.ContextBuildingsElementName, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(ds.ApplicationId, KanizuBootstrapContract.ContextBuildingsApplicationId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ds.ApplicationDataId, KanizuBootstrapContract.ContextBuildingsElementName, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool DeleteExistingContextBuildingsIfPresent(Document doc, long? existingElementId)
    {
        DirectShape? existingDs = existingElementId.HasValue
            ? doc.GetElement(new ElementId(existingElementId.Value)) as DirectShape
            : FindExistingContextBuildingsDirectShape(doc);

        if (existingDs is null)
        {
            return false;
        }

        RunVerifiedTransaction(doc, "Kanizu Bootstrap: Remove Stale 3D Context Buildings", () =>
        {
            doc.Delete(existingDs.Id);
        });
        return true;
    }

    private static Dictionary<long, List<ViewPlan>> GroupFloorPlansByLevelId(Document doc)
    {
        Dictionary<long, List<ViewPlan>> groups = new();
        foreach (ViewPlan vp in new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel is not null))
        {
            long levelId = vp.GenLevel!.Id.Value;
            if (!groups.TryGetValue(levelId, out List<ViewPlan>? list))
            {
                list = new List<ViewPlan>();
                groups[levelId] = list;
            }

            list.Add(vp);
        }

        return groups;
    }

    private static ViewPlan? SelectPreferredFloorPlan(
        string levelName,
        long levelId,
        Dictionary<long, List<ViewPlan>> floorPlanGroups)
    {
        if (!floorPlanGroups.TryGetValue(levelId, out List<ViewPlan>? views) || views.Count == 0)
        {
            return null;
        }

        List<KanizuBootstrapSyncPlanner.FloorPlanViewCandidate> candidates = views
            .Select(v => new KanizuBootstrapSyncPlanner.FloorPlanViewCandidate(
                v.Id.Value,
                v.Name ?? string.Empty,
                v.ViewTemplateId != ElementId.InvalidElementId))
            .ToList();

        KanizuBootstrapSyncPlanner.FloorPlanViewCandidate? selected =
            KanizuBootstrapSyncPlanner.SelectPreferredFloorPlanView(levelName, candidates);
        if (selected is null)
        {
            return null;
        }

        return views.FirstOrDefault(v => v.Id.Value == selected.ElementId);
    }

    private static View? ResolveTargetView(
        Document doc,
        BootstrapDxfLinkPlan linkPlan,
        Dictionary<string, (Level Level, ViewPlan FloorPlan)> levelsByKey)
    {
        if (!string.IsNullOrWhiteSpace(linkPlan.TargetLevelId)
            && levelsByKey.TryGetValue(linkPlan.TargetLevelId!, out (Level, ViewPlan) byId))
        {
            return byId.Item2;
        }

        if (!string.IsNullOrWhiteSpace(linkPlan.TargetLevelName)
            && levelsByKey.TryGetValue(linkPlan.TargetLevelName!, out (Level, ViewPlan) byName))
        {
            return byName.Item2;
        }

        // For view-specific per-floor overlays (ThisViewOnly == true), NEVER fall back to a different floor's ViewPlan.
        if (linkPlan.ThisViewOnly)
        {
            return null;
        }

        return new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate
                && v.ViewType == ViewType.FloorPlan
                && !v.Name.StartsWith("GIS_Export_", StringComparison.OrdinalIgnoreCase))
            ?? new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
    }

    private static IReadOnlyList<ProjectedHandoverV2Plan> PlanV2AgainstLiveDocument(
        Document doc,
        LoadedKanizuBootstrap loaded,
        KanizuBootstrapSyncPlan plan,
        KanizuBootstrapHandoverPreflightResult preflightHandovers,
        IReadOnlyList<ProjectedHandoverV2Plan> preflightV2Plans,
        string resolvedModelId,
        IReadOnlyList<PersistedBootstrapLevelBinding> levelBindings,
        KanizuSyncBindingStorePayload? workingV2Bindings, bool allowPlannedDeletions, bool established)
    {
        IReadOnlyList<(ProjectedHandoverV2Document Document, bool UpdateExistingOnChange)> documents =
            KanizuBootstrapHandoverPreflight.CollectV2Documents(plan, preflightHandovers);
        if (documents.Count == 0)
        {
            return Array.Empty<ProjectedHandoverV2Plan>();
        }

        IReadOnlyList<ProjectedHandoverV2Plan> livePlans = KanizuHandoverV2Executor.PlanLive(
            doc,
            documents,
            loaded.Manifest.StationUuid,
            resolvedModelId,
            ResolveLiveProjectedHandoverTransform(doc, plan.CoordinatePlan),
            levelBindings,
            workingV2Bindings ?? throw new InvalidOperationException("kanizu-sync working bindings were not initialized for v2 handovers."),
            plan.HandoverFrame, allowPlannedDeletions, established);
        // An unbound project acquires its first model ID in step 2. It cannot authorize omissions.
        if (!established && preflightV2Plans.All(p => p.ModelId.Length == 0))
            preflightV2Plans = preflightV2Plans.Select(p => new ProjectedHandoverV2Plan(p.Document, p.StationUuid,
                resolvedModelId, p.Transform, p.Elements, p.SuppressedKeysNotDeleted, p.OmittedBoundKeysPreserved,
                p.Warnings, p.FrameRevision, p.AllowPlannedDeletions, p.EligibleDeletions, p.PreservedOmittedElements)).ToArray();
        ProjectedHandoverV2Planner.EnsureNoPlanDrift(preflightV2Plans, livePlans);
        return livePlans;
    }

    /// <summary>
    /// Resolves the direct inverse live shared-coordinate transform from <see cref="Document.ActiveProjectLocation"/>
    /// at the SurveyPoint / ProjectBasePoint anchor for projected Handover v2 placement (P0-2).
    /// NEVER reprojects through WGS84/ENU, never applies CSF twice, never adds meridian convergence twice,
    /// and preserves nonzero survey-point XYZ offsets.
    /// </summary>
    private static ProjectedHandoverTransform ResolveLiveProjectedHandoverTransform(
        Document doc,
        BootstrapCoordinateSetupPlan coordPlan)
    {
        ProjectLocation projectLocation = doc.ActiveProjectLocation
            ?? throw new InvalidOperationException("Cannot build ProjectedHandoverTransform: ActiveProjectLocation is null.");

        XYZ anchorPoint = BasePoint.GetSurveyPoint(doc)?.Position
            ?? BasePoint.GetProjectBasePoint(doc)?.Position
            ?? XYZ.Zero;
        ProjectPosition anchor = projectLocation.GetProjectPosition(anchorPoint);
        ProjectPosition plusX = projectLocation.GetProjectPosition(new XYZ(anchorPoint.X + 1.0d, anchorPoint.Y, anchorPoint.Z));
        ProjectPosition plusY = projectLocation.GetProjectPosition(new XYZ(anchorPoint.X, anchorPoint.Y + 1.0d, anchorPoint.Z));

        return ProjectedHandoverTransform.FromSampledProjectLocationBasis(
            coordPlan.ProjectEpsg,
            anchorPoint.X,
            anchorPoint.Y,
            anchorPoint.Z,
            anchor.EastWest,
            anchor.NorthSouth,
            anchor.Elevation,
            plusX.EastWest,
            plusX.NorthSouth,
            plusY.EastWest,
            plusY.NorthSouth);
    }

    private static VerticalImportReferenceFrame? ResolveContextBuildingsReferenceFrame(
        Document doc,
        BootstrapCoordinateSetupPlan coordPlan)
    {
        try
        {
            PlateauImportReferenceContext? reference = ResolveReference(doc);
            if (reference is not null)
            {
                return new VerticalImportReferenceFrame
                {
                    ProjectEpsg = reference.ProjectCrs.EpsgCode > 0 ? reference.ProjectCrs.EpsgCode : coordPlan.ProjectEpsg,
                    AnchorEastingMeters = reference.AnchorProjectedCoordinate.Easting,
                    AnchorNorthingMeters = reference.AnchorProjectedCoordinate.Northing,
                    AnchorElevationMeters = reference.AnchorElevationMeters,
                    AnchorXFeet = reference.AnchorXFeet,
                    AnchorYFeet = reference.AnchorYFeet,
                    AnchorZFeet = reference.AnchorZFeet,
                    SharedEastToLocalX = reference.SharedEastToLocalX,
                    SharedEastToLocalY = reference.SharedEastToLocalY,
                    SharedNorthToLocalX = reference.SharedNorthToLocalX,
                    SharedNorthToLocalY = reference.SharedNorthToLocalY,
                };
            }
        }
        catch (Exception)
        {
            // Fall through to direct ActiveProjectLocation Jacobian fallback (works for EPSGs outside CrsRegistry).
        }

        return TryBuildReferenceFrameFromActiveProjectLocation(doc, coordPlan);
    }

    private static VerticalImportReferenceFrame? TryBuildReferenceFrameFromActiveProjectLocation(
        Document doc,
        BootstrapCoordinateSetupPlan coordPlan)
    {
        try
        {
            ProjectLocation? projectLocation = doc.ActiveProjectLocation;
            if (projectLocation is null)
            {
                return null;
            }

            XYZ anchorPoint = BasePoint.GetProjectBasePoint(doc)?.Position ?? XYZ.Zero;
            ProjectPosition anchor = projectLocation.GetProjectPosition(anchorPoint);
            ProjectPosition plusX = projectLocation.GetProjectPosition(new XYZ(anchorPoint.X + 1.0d, anchorPoint.Y, anchorPoint.Z));
            ProjectPosition plusY = projectLocation.GetProjectPosition(new XYZ(anchorPoint.X, anchorPoint.Y + 1.0d, anchorPoint.Z));

            double localXToSharedEast = plusX.EastWest - anchor.EastWest;
            double localXToSharedNorth = plusX.NorthSouth - anchor.NorthSouth;
            double localYToSharedEast = plusY.EastWest - anchor.EastWest;
            double localYToSharedNorth = plusY.NorthSouth - anchor.NorthSouth;
            double determinant = (localXToSharedEast * localYToSharedNorth) - (localYToSharedEast * localXToSharedNorth);
            if (Math.Abs(determinant) < 1e-9d)
            {
                return null;
            }

            return new VerticalImportReferenceFrame
            {
                ProjectEpsg = coordPlan.ProjectEpsg,
                AnchorEastingMeters = anchor.EastWest * FeetToMeters,
                AnchorNorthingMeters = anchor.NorthSouth * FeetToMeters,
                AnchorElevationMeters = anchor.Elevation * FeetToMeters,
                AnchorXFeet = anchorPoint.X,
                AnchorYFeet = anchorPoint.Y,
                AnchorZFeet = anchorPoint.Z,
                SharedEastToLocalX = localYToSharedNorth / determinant,
                SharedEastToLocalY = -localXToSharedNorth / determinant,
                SharedNorthToLocalX = -localYToSharedEast / determinant,
                SharedNorthToLocalY = localXToSharedEast / determinant,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static PlateauImportReferenceContext? ResolveReference(Document doc)
    {
        GeoProjectInfoStorage geoStore = new();
        ModuleStateStorage moduleStateStore = new();
        ProjectLocationReader reader = new(geoStore, moduleStateStore: moduleStateStore);
        CurrentProjectStateSummary currentState = reader.Read(doc);
        GeoProjectInfo? info = geoStore.Load(new RevitDocumentHandle(doc));
        CoordinateTransformer transformer = new(new CrsRegistry());
        PlateauImportReferenceResolver resolver = new(transformer, new RevitPlateauImportLocalBasisProvider(doc));
        return resolver.Resolve(currentState, info, PlateauImportReferenceSource.WorkingProjectBasePoint);
    }

    private static string? TryGetCadLinkFilePath(CADLinkType cadLink)
    {
        try
        {
            ExternalFileReference? extRef = cadLink.GetExternalFileReference();
            if (extRef is null)
            {
                return null;
            }

            ModelPath? modelPath = extRef.GetAbsolutePath() ?? extRef.GetPath();
            return modelPath is not null
                ? ModelPathUtils.ConvertModelPathToUserVisiblePath(modelPath)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? TryInferStationFolder(string bootstrapDirectory)
    {
        try
        {
            DirectoryInfo dir = new(bootstrapDirectory);
            if (string.Equals(dir.Name, "revit-bootstrap", StringComparison.OrdinalIgnoreCase)
                && dir.Parent is not null)
            {
                return dir.Parent.FullName;
            }
        }
        catch (Exception)
        {
            // Ignore filesystem lookup failure.
        }

        return null;
    }

    private static void EnsureEditableProjectDocument(Document doc)
    {
        if (doc.IsFamilyDocument)
        {
            throw new InvalidOperationException("Kanizu Bootstrap Sync cannot run on a family document.");
        }

        if (doc.IsReadOnly)
        {
            throw new InvalidOperationException("Kanizu Bootstrap Sync requires an editable Revit project document.");
        }

        if (doc.IsModifiable)
        {
            throw new InvalidOperationException("Close any active Revit transaction before running Kanizu Bootstrap Sync.");
        }
    }

    private static void TryRenameElement(Element element, string desiredName)
    {
        if (string.IsNullOrWhiteSpace(desiredName))
        {
            return;
        }

        try
        {
            element.Name = desiredName.Trim();
        }
        catch (Exception)
        {
            // Keep Revit's auto-assigned name if a collision occurs.
        }
    }

    /// <summary>
    /// Builds a pure-C# <see cref="LiveRevitElementDescriptor"/> from a live Revit <see cref="Element"/>
    /// for legacy sidecar validation and safe element deletion guards (F12).
    /// </summary>
    internal static LiveRevitElementDescriptor DescribeLiveElement(Element elem) => DescribeLiveElement(elem, includeDependents: false);

    /// <param name="includeDependents">
    /// When true, also records protected dependents (see <see cref="ClassifyDeletionDependents"/>)
    /// so v2 planning can check deletion cascades.
    /// </param>
    internal static LiveRevitElementDescriptor DescribeLiveElement(Element elem, bool includeDependents)
    {
        string elementClass = elem switch
        {
            Wall => "Wall",
            FamilyInstance => "FamilyInstance",
            Opening => "Opening",
            Autodesk.Revit.DB.Architecture.Stairs => "Stairs",
            DirectShape => "DirectShape",
            _ => elem.GetType().Name,
        };

        string? categoryName = null;
        if (elem.Category is not null && elem.Category.BuiltInCategory != BuiltInCategory.INVALID)
        {
            categoryName = elem.Category.BuiltInCategory.ToString();
        }

        string? dsAppId = null;
        string? dsAppDataId = null;
        if (elem is DirectShape ds)
        {
            dsAppId = ds.ApplicationId;
            dsAppDataId = ds.ApplicationDataId;
        }

        string? gisId = ReadSharedString(elem, GisSharedParameters.Id, fallbackName: "gis_id");
        string? gisRevitKey = ReadSharedString(elem, GisSharedParameters.GisKey, fallbackName: "gis_revit_key");
        KanizuElementOwnershipStorage.TryRead(elem, out string? ownerApplicationId, out string? ownerLinkKey);

        bool isWorksharedBlocked;
        try { isWorksharedBlocked = elem.Document is null || elem.Document.IsWorkshared; }
        catch { isWorksharedBlocked = true; }
        var dependents = includeDependents ? ClassifyDeletionDependents(elem.Document!, elem).Values
            .Where(d => d.RequiresApproval).Select(d => d.UniqueId).OrderBy(uid => uid, StringComparer.Ordinal).ToArray() : null;

        return new LiveRevitElementDescriptor(
            elem.UniqueId ?? string.Empty,
            elementClass,
            categoryName,
            dsAppId,
            dsAppDataId,
            gisId,
            gisRevitKey,
            ownerApplicationId,
            ownerLinkKey,
            dependents, elem.Pinned, elem.GroupId != ElementId.InvalidElementId, elem.DesignOption is not null,
            isWorksharedBlocked, KanizuElementDigestSampler.TryComputeDigest(elem));
    }

    // Only proven, unstamped internals of this host's own sketch may follow it without approval.
    internal static Dictionary<ElementId, (string UniqueId, bool RequiresApproval)> ClassifyDeletionDependents(Document doc, Element host)
    {
        var dependents = host.GetDependentElements(null).Where(id => id != host.Id).Select(id => doc.GetElement(id)
            ?? throw new KanizuBootstrapPreflightException("BS-SYNC-CASCADE-UNEXPECTED", $"Cannot identify dependent #{id.Value}.")).ToList();
        var intrinsic = new HashSet<ElementId>();
        foreach (Sketch sketch in dependents.OfType<Sketch>())
        {
            if (sketch.OwnerId != host.Id || (host is Floor floor && floor.SketchId != sketch.Id)
                || (host is Wall wall && wall.SketchId != sketch.Id)) continue;
            intrinsic.Add(sketch.Id);
            var sketchIds = new HashSet<ElementId>(sketch.GetAllElements());
            foreach (var id in sketchIds)
            {
                if (doc.GetElement(id) is CurveElement curve && (curve.Category?.BuiltInCategory == BuiltInCategory.OST_SketchLines
                    || (curve is ModelCurve && sketch.SketchPlane is SketchPlane owner && curve.SketchPlane?.Id == owner.Id
                        && curve.Category?.CategoryType != CategoryType.Annotation)))
                    intrinsic.Add(id);
            }
            if (sketch.SketchPlane is SketchPlane plane)
            {
                var users = plane.GetDependentElements(null).Where(id => id != plane.Id).ToList();
                if (users.Contains(sketch.Id) && users.All(id => id == sketch.Id || sketchIds.Contains(id)))
                    intrinsic.Add(plane.Id);
            }
        }

        return dependents.ToDictionary(dep => dep.Id, dep => (dep.UniqueId,
            !intrinsic.Contains(dep.Id) || KanizuElementOwnershipStorage.TryRead(dep, out _, out _)));
    }

    private static string? ReadSharedStringStrictByGuid(Element element, string parameterName)
    {
        if (!GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def))
        {
            return null;
        }

        Parameter? param = element.get_Parameter(def.Guid);
        if (param is null || param.StorageType != StorageType.String)
        {
            return null;
        }

        string? value = param.AsString();
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static int? ReadSharedIntStrictByGuid(Element element, string parameterName)
    {
        if (!GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def))
        {
            return null;
        }

        Parameter? param = element.get_Parameter(def.Guid);
        if (param is null || !param.HasValue)
        {
            return null;
        }

        if (param.StorageType == StorageType.Integer)
        {
            return param.AsInteger();
        }

        if (param.StorageType == StorageType.String)
        {
            return GisToolStandard.ParseWholeNumber(param.AsString());
        }

        return null;
    }

    private static string? ReadSharedString(Element element, string parameterName, string? fallbackName = null)
    {
        Parameter? param = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def)
            ? element.get_Parameter(def.Guid)
            : null;
        param ??= element.LookupParameter(parameterName);
        if (param is null && !string.IsNullOrWhiteSpace(fallbackName))
        {
            param = element.LookupParameter(fallbackName!);
        }

        if (param is null || param.StorageType != StorageType.String)
        {
            return null;
        }

        string? value = param.AsString();
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static int? ReadSharedInt(Element element, string parameterName)
    {
        Parameter? param = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def)
            ? element.get_Parameter(def.Guid)
            : null;
        param ??= element.LookupParameter(parameterName);
        if (param is null || !param.HasValue)
        {
            return null;
        }

        if (param.StorageType == StorageType.Integer)
        {
            return param.AsInteger();
        }

        if (param.StorageType == StorageType.String)
        {
            return GisToolStandard.ParseWholeNumber(param.AsString());
        }

        return null;
    }

    private static void SetRequiredSharedString(Element element, string parameterName, string value)
    {
        Parameter? param = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def)
            ? element.get_Parameter(def.Guid)
            : null;
        param ??= element.LookupParameter(parameterName);

        bool found = param is not null;
        bool isReadOnly = found && param!.IsReadOnly;
        bool compatible = found && param!.StorageType == StorageType.String;
        bool setOk = false;
        if (found && !isReadOnly && compatible)
        {
            setOk = param!.Set(value ?? string.Empty);
        }

        KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite(
            element.Name ?? string.Empty,
            element.Id.Value,
            parameterName,
            parameterFound: found,
            isReadOnly: isReadOnly,
            storageTypeCompatible: compatible,
            expectedStorageType: nameof(StorageType.String),
            actualStorageType: found ? param!.StorageType.ToString() : "None",
            setSucceeded: setOk);
    }

    private static void SetRequiredSharedInt(Element element, string parameterName, int value)
    {
        Parameter? param = GisSharedParameters.TryGet(parameterName, out GisParameterDefinition def)
            ? element.get_Parameter(def.Guid)
            : null;
        param ??= element.LookupParameter(parameterName);

        bool found = param is not null;
        bool isReadOnly = found && param!.IsReadOnly;
        bool compatible = found && (param!.StorageType == StorageType.Integer || param.StorageType == StorageType.String);
        bool setOk = false;
        if (found && !isReadOnly && compatible)
        {
            setOk = param!.StorageType == StorageType.Integer
                ? param.Set(value)
                : param.Set(value.ToString(CultureInfo.InvariantCulture));
        }

        KanizuBootstrapSyncPlanner.VerifyRequiredParameterWrite(
            element.Name ?? string.Empty,
            element.Id.Value,
            parameterName,
            parameterFound: found,
            isReadOnly: isReadOnly,
            storageTypeCompatible: compatible,
            expectedStorageType: "Integer or String",
            actualStorageType: found ? param!.StorageType.ToString() : "None",
            setSucceeded: setOk);
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static string ResolveRevitYear(Application app)
    {
#if REVIT2027
        const string fallbackYear = "2027";
#elif REVIT2026
        const string fallbackYear = "2026";
#elif REVIT2025
        const string fallbackYear = "2025";
#else
        const string fallbackYear = "2024";
#endif
        return StarterKitInAppBuildConfigResolver.NormalizeRevitYear(
            SafeRead(() => app.VersionNumber),
            fallbackYear);
    }

    private static string? SafeRead(Func<string?> getter)
    {
        try
        {
            string? value = getter();
            return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool SafeIsJapanese(Application app)
    {
        try
        {
            return app.Language == LanguageType.Japanese;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
