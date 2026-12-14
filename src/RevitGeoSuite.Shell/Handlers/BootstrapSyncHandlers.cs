using System;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Bootstrap;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// Inspects a <c>kanizu-bootstrap.json</c> manifest against the project the client reviewed (its
/// <c>documentId</c> and <c>revision</c> from <c>project.getSnapshot</c>). Read-only. Returns the plan summary
/// and a one-use <c>planId</c> bound to that document, revision, the reviewed options and every input file.
/// </summary>
public sealed class BootstrapSyncInspectHandler : IRpcHandler
{
    public string Method => "bootstrapSync.inspect";

    public async Task<object?> HandleAsync(object? payload)
    {
        JObject? request = payload as JObject;
        string manifestPath = request?.Value<string>("manifestPath")?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new InvalidOperationException("manifestPath is required.");
        }

        KanizuBootstrapSyncOptions options = ParseOptions(request);
        BootstrapReviewBinding binding = new(
            request?.Value<string>("documentId")?.Trim() ?? string.Empty,
            request?.Value<long?>("revision") ?? -1L);

        BootstrapReviewIssued issued = await BootstrapReview.Refusing(() => BootstrapReview.Flow().InspectAsync(manifestPath, options, binding))
            .ConfigureAwait(false);
        KanizuBootstrapSyncPlan plan = issued.Plan;
        return new
        {
            planId = issued.Reviewed.PlanId,
            documentId = issued.Reviewed.Binding.DocumentId,
            revision = issued.Reviewed.Binding.Revision,
            stationId = plan.Manifest.StationId,
            stationUuid = plan.Manifest.StationUuid,
            stationName = plan.Manifest.StationName,
            stationNameJa = plan.Manifest.StationNameJa,
            modelId = plan.Manifest.ModelId,
            anchorRevision = plan.Manifest.AnchorRevision,
            dxfOutputDirectory = plan.DxfOutputDirectory,
            coordinateAction = plan.CoordinatePlan.Action.ToString(),
            projectEpsg = plan.CoordinatePlan.ProjectEpsg,
            verticalDatumEpsg = plan.CoordinatePlan.VerticalDatumEpsg,
            northReference = plan.Manifest.Crs?.NorthReference,
            orderedSteps = plan.OrderedStepIds,
            levels = plan.Levels.Select(l => new
            {
                id = l.LevelId,
                name = l.Name,
                ordinal = l.Ordinal,
                elevationTpM = l.ElevationTpMeters,
                internalElevationM = l.InternalElevationMeters,
                action = l.Action.ToString(),
                matchMethod = l.MatchMethod,
                needsFloorPlanView = l.NeedsFloorPlanView,
            }).ToArray(),
            siteMapDxf = new
            {
                action = plan.SiteMapDxfPlan.Action.ToString(),
                fileName = plan.SiteMapDxfPlan.OutputDxfFileName,
                outputPath = plan.SiteMapDxfPlan.OutputDxfPath,
                thisViewOnly = plan.SiteMapDxfPlan.ThisViewOnly,
                isMigrationFromLegacyBundleDir = plan.SiteMapDxfPlan.IsMigrationFromLegacyBundleDir,
                legacySourcePath = plan.SiteMapDxfPlan.LegacySourcePath,
            },
            floorGdbDxfs = plan.FloorGdbDxfPlans.Select(f => new
            {
                levelName = f.TargetLevelName,
                action = f.Action.ToString(),
                fileName = f.OutputDxfFileName,
                outputPath = f.OutputDxfPath,
                thisViewOnly = f.ThisViewOnly,
                isMigrationFromLegacyBundleDir = f.IsMigrationFromLegacyBundleDir,
                legacySourcePath = f.LegacySourcePath,
            }).ToArray(),
            legacyFilesForCleanup = plan.LegacyFilesForCleanup,
            contextBuildings3D = new
            {
                elementName = plan.ContextBuildingsPlan.ElementName,
                action = plan.ContextBuildingsPlan.Action.ToString(),
                buildingCount = plan.ContextBuildingsPlan.Buildings.Count,
                skippedByCap = plan.ContextBuildingsPlan.SkippedByCapCount,
            },
            shellImportAction = plan.ShellImportPlan.Action.ToString(),
            verticalImportAction = plan.VerticalImportPlan.Action.ToString(),
            warnings = plan.Warnings,
        };
    }

    internal static readonly string[] OptionKeys =
    {
        "dxfOutputDirectory", "includeSiteMapDxf", "includeFloorGdbDxfs", "includeContextBuildings3D",
        "includeShellImport", "includeVerticalImport", "allowProjectAdoption", "allowCrsChange",
        "allowLevelMetadataOverwrite", "allowReanchor", "contextBuildingsMaxRadiusMeters",
        "contextBuildingsMinAreaSqMeters", "contextBuildingsMaxCount",
    };

    internal static KanizuBootstrapSyncOptions ParseOptions(JObject? request)
    {
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            DxfOutputDirectory = request?.Value<string>("dxfOutputDirectory"),
            IncludeSiteMapDxf = request?.Value<bool?>("includeSiteMapDxf") ?? true,
            IncludeFloorGdbDxfs = request?.Value<bool?>("includeFloorGdbDxfs") ?? true,
            IncludeContextBuildings3D = request?.Value<bool?>("includeContextBuildings3D") ?? true,
            IncludeShellImport = request?.Value<bool?>("includeShellImport") ?? true,
            IncludeVerticalImport = request?.Value<bool?>("includeVerticalImport") ?? true,
            AllowProjectAdoption = request?.Value<bool?>("allowProjectAdoption") ?? false,
            AllowCrsChange = request?.Value<bool?>("allowCrsChange") ?? false,
            AllowLevelMetadataOverwrite = request?.Value<bool?>("allowLevelMetadataOverwrite") ?? false,
            AllowReanchor = request?.Value<bool?>("allowReanchor") ?? false,
        };

        double? maxRadius = request?.Value<double?>("contextBuildingsMaxRadiusMeters");
        if (maxRadius.HasValue && maxRadius.Value > 0.0d)
        {
            options.ContextBuildingsOptions.MaxRadiusMeters = maxRadius.Value;
        }

        double? minArea = request?.Value<double?>("contextBuildingsMinAreaSqMeters");
        if (minArea.HasValue && minArea.Value >= 0.0d)
        {
            options.ContextBuildingsOptions.MinFootprintAreaSqMeters = minArea.Value;
        }

        int? maxCount = request?.Value<int?>("contextBuildingsMaxCount");
        if (maxCount.HasValue && maxCount.Value > 0)
        {
            options.ContextBuildingsOptions.MaxBuildings = maxCount.Value;
        }

        return options;
    }
}

/// <summary>
/// Applies a reviewed bootstrap sync to the open project. Accepts only the <c>planId</c> of an inspection of
/// this project at its current revision; re-checks the document, revision and every input file in Revit
/// context immediately before mutating, consumes the plan once and executes the reviewed record. Coordinator
/// preflight, model identity checks and the adoption and reanchor confirmations all still run.
/// </summary>
public sealed class BootstrapSyncRunHandler : IRpcHandler
{
    public string Method => "bootstrapSync.run";

    public async Task<object?> HandleAsync(object? payload)
    {
        JObject? request = payload as JObject;
        string? planId = request?.Value<string>("planId")?.Trim();

        // Older clients resend the manifest and options; they must match what was reviewed.
        string? echoedManifest = request?.Value<string>("manifestPath")?.Trim();
        bool echoesOptions = request is not null && BootstrapSyncInspectHandler.OptionKeys.Any(key => request[key] is not null);
        KanizuBootstrapSyncOptions? echoedOptions = echoesOptions ? BootstrapSyncInspectHandler.ParseOptions(request) : null;

        KanizuBootstrapSyncResult result = await BootstrapReview.Refusing(
            () => BootstrapReview.Flow().RunAsync(planId, echoedManifest, echoedOptions)).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(result.FailureReason ?? "Kanizu bootstrap sync failed.");
        }

        return result;
    }
}

/// <summary>Returns the one snapshot of the open project for the shell header and readiness list.</summary>
public sealed class ProjectGetSnapshotHandler : IRpcHandler
{
    public string Method => "project.getSnapshot";

    public async Task<object?> HandleAsync(object? payload) =>
        await RevitContext.Instance.InvokeAsync(app => ProjectObserver.Instance.ReadSnapshot(app)).ConfigureAwait(false);
}

/// <summary>Binds the review flow to Revit and turns its refusals into coded, localized RPC failures.</summary>
internal static class BootstrapReview
{
    public static BootstrapReviewFlow<Document, KanizuBootstrapSyncResult> Flow() =>
        new(ProjectObserver.Instance.Ledger, new RevitHost());

    public static async Task<T> Refusing<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (BootstrapReviewRefusedException refused)
        {
            string text = UiLocalizer.Instance.Get(LocalizationKey(refused.Failure));
            throw new RpcFailureException(refused.Code, text, refused);
        }
    }

    internal static string LocalizationKey(BootstrapReviewFailure failure) => "BootstrapReview." + failure;

    private sealed class RevitHost : IBootstrapReviewHost<Document, KanizuBootstrapSyncResult>
    {
        public Task<T> OnApiThreadAsync<T>(Func<Document?, T> work) =>
            RevitContext.Instance.InvokeAsync(app => work(ProjectObserver.ProjectDocument(app.ActiveUIDocument?.Document)));

        public string Identify(Document document) => DocumentIdentity.Create(document);

        public KanizuBootstrapSyncPlan Plan(Document document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options) =>
            KanizuBootstrapSyncPlanner.PreviewSyncIntoOpenDocument(
                loaded,
                options,
                KanizuBootstrapSyncCoordinator.ReadExistingDocumentState(document));

        public KanizuBootstrapSyncResult Execute(Document document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options)
        {
            string documentId = DocumentIdentity.Create(document);
            try
            {
                (_, KanizuBootstrapSyncResult result) = KanizuBootstrapSyncCoordinator.Execute(
                    document.Application,
                    loaded,
                    options,
                    openDocument: document,
                    closeCreatedDocumentAfterSave: false);
                ProjectObserver.Instance.RecordOutcome(documentId, new ProjectOutcome
                {
                    Kind = "bootstrapSync",
                    Outcome = result.Succeeded ? "succeeded" : "failed",
                    FinishedAtUtc = ProjectObserver.NowUtc(),
                    WarningCount = result.Warnings.Count,
                    Detail = result.Succeeded ? null : result.FailureReason,
                });
                return result;
            }
            catch (Exception ex)
            {
                ProjectObserver.Instance.RecordOutcome(documentId, new ProjectOutcome
                {
                    Kind = "bootstrapSync",
                    Outcome = "failed",
                    FinishedAtUtc = ProjectObserver.NowUtc(),
                    Detail = ex.Message,
                });
                throw;
            }
        }
    }
}
