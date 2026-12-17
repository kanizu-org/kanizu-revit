using System;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.Storage;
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
        var plans = issued.Plan.V2HandoverPlans;
        string LevelName(string uid) => issued.Plan.Levels.FirstOrDefault(l => l.MatchedLevelUniqueId == uid)?.Name ?? string.Empty;
        return BootstrapSyncHandlers.Summary(issued.Plan, new BootstrapSyncInspectResponse
        {
            PlanId = issued.PlanId,
            DocumentId = issued.Binding.DocumentId,
            Revision = issued.Binding.Revision,
            AllowPlannedDeletions = options.AllowPlannedDeletions,
            RequiresPlannedDeletionsToApply = issued.Plan.RequiresPlannedDeletionsToApply,
            ApplyBlockedReason = issued.CanApply ? null : UiLocalizer.Instance.Get("Sync.Review.Deletions.BlockedCascade"),
            EligibleDeleteCount = plans.Sum(p => p.EligibleDeleteCount),
            EligibleDeleteElementCount = plans.Sum(p => p.EligibleDeleteElementCount),
            PlannedDeleteCount = plans.Sum(p => p.DeleteCount),
            PlannedDeleteElementCount = plans.Sum(p => p.DeleteElementCount),
            EligibleDeletions = plans.SelectMany(p => p.EligibleDeletions).Select(d => new BootstrapSyncDeletionItem
            {
                SyncKey = d.SyncKey, Schema = d.Schema, Kind = d.Kind, DiagnosticId = d.DiagnosticId,
                LevelName = LevelName(d.LevelUniqueId), ElementCount = d.PhysicalElementCount,
            }).ToArray(),
            PreservedOmittedItems = plans.SelectMany(p => p.PreservedOmittedElements).Select(d => new BootstrapSyncPreservedItem
            {
                SyncKey = d.SyncKey, Schema = d.Schema, Kind = d.Kind, DiagnosticId = d.DiagnosticId,
                LevelName = LevelName(d.LevelUniqueId), ElementCount = d.LiveRevitUniqueIds.Count,
                ReasonCode = d.ReasonCode, ReasonDetail = d.ReasonDetail,
            }).ToArray(),
            LegacyFilesForCleanup = issued.Plan.LegacyFilesForCleanup.ToArray(),
        });
    }

    internal static readonly string[] OptionKeys =
    {
        "dxfOutputDirectory", "includeSiteMapDxf", "includeFloorGdbDxfs", "includeContextBuildings3D",
        "includeShellImport", "includeVerticalImport", "allowProjectAdoption", "allowCrsChange",
        "allowLevelMetadataOverwrite", "allowReanchor", "allowPlannedDeletions", "contextBuildingsMaxRadiusMeters",
        "contextBuildingsMinAreaSqMeters", "contextBuildingsMaxCount",
    };

    internal static KanizuBootstrapSyncOptions ParseOptions(JObject? request, bool create = false)
    {
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = create ? KanizuBootstrapSyncMode.CreateNewProject : KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            DxfOutputDirectory = request?.Value<string>("dxfOutputDirectory"),
            IncludeSiteMapDxf = request?.Value<bool?>("includeSiteMapDxf") ?? true,
            IncludeFloorGdbDxfs = request?.Value<bool?>("includeFloorGdbDxfs") ?? true,
            IncludeContextBuildings3D = request?.Value<bool?>("includeContextBuildings3D") ?? true,
            IncludeShellImport = request?.Value<bool?>("includeShellImport") ?? true,
            IncludeVerticalImport = request?.Value<bool?>("includeVerticalImport") ?? true,
        };
        if (create)
        {
            options.ExplicitTemplatePath = request?.Value<string>("explicitTemplatePath");
            options.SaveAsRvtPath = request?.Value<string>("saveAsRvtPath");
        }
        else
        {
            options.AllowProjectAdoption = request?.Value<bool?>("allowProjectAdoption") ?? false;
            options.AllowPlannedDeletions = request?.Value<bool?>("allowPlannedDeletions") ?? false;
            options.AllowCrsChange = request?.Value<bool?>("allowCrsChange") ?? false;
            options.AllowLevelMetadataOverwrite = request?.Value<bool?>("allowLevelMetadataOverwrite") ?? false;
            options.AllowReanchor = request?.Value<bool?>("allowReanchor") ?? false;
        }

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

        return await RunExclusive(() => BootstrapReview.Flow().RunAsync(planId, echoedManifest, echoedOptions)).ConfigureAwait(false);
    }

    internal static async Task<KanizuBootstrapSyncResult> RunExclusive(Func<Task<KanizuBootstrapSyncResult>> run)
    {
        var lease = BootstrapSyncHandlers.Slot.TryAcquire() ?? throw BootstrapSyncHandlers.Busy();
        try
        {
            var result = await BootstrapReview.Refusing(run).ConfigureAwait(false);
            if (!result.Succeeded) throw new InvalidOperationException(result.FailureReason ?? "Kanizu bootstrap sync failed.");
            return result;
        }
        finally
        {
            lease.Release();
        }
    }
}

internal static class BootstrapSyncHandlers
{
    internal static readonly ExclusiveJobSlot Slot = new();
    internal static RpcFailureException Busy() => new("BOOTSTRAP_SYNC_BUSY", UiLocalizer.Instance.Get("Sync.Bundle.Busy"));

    internal static T Summary<T>(KanizuBootstrapSyncPlan plan, T summary) where T : BootstrapPlanSummary
    {
        summary.StationId = plan.Manifest.StationId;
        summary.StationUuid = plan.Manifest.StationUuid;
        summary.StationName = plan.Manifest.StationName;
        summary.StationNameJa = plan.Manifest.StationNameJa;
        summary.ModelId = plan.Manifest.ModelId;
        summary.AnchorRevision = plan.Manifest.AnchorRevision;
        summary.DxfOutputDirectory = plan.DxfOutputDirectory;
        summary.CoordinateAction = plan.CoordinatePlan.Action.ToString();
        summary.ProjectEpsg = plan.CoordinatePlan.ProjectEpsg;
        summary.VerticalDatumEpsg = plan.CoordinatePlan.VerticalDatumEpsg;
        summary.NorthReference = plan.Manifest.Crs?.NorthReference;
        summary.OrderedSteps = plan.OrderedStepIds.ToArray();
        summary.Levels = plan.Levels.Select(l => new BootstrapSyncLevelPlanItem
        {
            Id = l.LevelId, Name = l.Name, Ordinal = l.Ordinal, ElevationTpM = l.ElevationTpMeters,
            InternalElevationM = l.InternalElevationMeters, Action = l.Action.ToString(),
            MatchMethod = l.MatchMethod, NeedsFloorPlanView = l.NeedsFloorPlanView,
        }).ToArray();
        var site = plan.SiteMapDxfPlan;
        summary.SiteMapDxf = new BootstrapSyncSiteMapDxfPlan
        {
            Action = site.Action.ToString(), FileName = site.OutputDxfFileName, OutputPath = site.OutputDxfPath,
            ThisViewOnly = site.ThisViewOnly, IsMigrationFromLegacyBundleDir = site.IsMigrationFromLegacyBundleDir,
            LegacySourcePath = site.LegacySourcePath,
        };
        summary.FloorGdbDxfs = plan.FloorGdbDxfPlans.Select(f => new BootstrapSyncFloorGdbDxfPlan
        {
            LevelName = f.TargetLevelName, Action = f.Action.ToString(), FileName = f.OutputDxfFileName,
            OutputPath = f.OutputDxfPath, ThisViewOnly = f.ThisViewOnly,
            IsMigrationFromLegacyBundleDir = f.IsMigrationFromLegacyBundleDir, LegacySourcePath = f.LegacySourcePath,
        }).ToArray();
        summary.ContextBuildings3D = new BootstrapSyncContextBuildingsPlan
        {
            ElementName = plan.ContextBuildingsPlan.ElementName, Action = plan.ContextBuildingsPlan.Action.ToString(),
            BuildingCount = plan.ContextBuildingsPlan.Buildings.Count, SkippedByCap = plan.ContextBuildingsPlan.SkippedByCapCount,
        };
        summary.ShellImportAction = plan.ShellImportPlan.Action.ToString();
        summary.VerticalImportAction = plan.VerticalImportPlan.Action.ToString();
        summary.Warnings = plan.Warnings.ToArray();
        return summary;
    }
}

public sealed class BootstrapCreateInspectHandler : IRpcHandler
{
    public string Method => "bootstrapSync.create.inspect";

    public async Task<object?> HandleAsync(object? payload)
    {
        var request = payload as JObject;
        var options = BootstrapSyncInspectHandler.ParseOptions(request, create: true);
        var flow = new BootstrapCreateHost().Flow();
        var preview = await BootstrapReview.Refusing(() => flow.InspectAsync(request?.Value<string>("manifestPath") ?? "", options))
            .ConfigureAwait(false);
        var seed = preview.Seed;
        return BootstrapSyncHandlers.Summary(preview.Plan, new BootstrapCreateInspectResponse
        {
            PlanId = preview.PlanId,
            SaveAsRvtPath = preview.SaveAsRvtPath,
            DefaultRvtFileName = KanizuBootstrapSyncPlanner.SanitizeFileNameStem(preview.Plan.Manifest.StationId, "station") + ".rvt",
            TemplateSeed = new BootstrapTemplateSeedPreview
            {
                Path = seed?.Path, FileName = seed?.FileName, Kind = seed?.KindToken ?? "unknown",
                Source = seed?.SourceToken ?? "none", IsStarterKit = seed?.IsStarterKit ?? false,
                IsFallbackGeneric = seed?.IsFallbackGeneric ?? false, IsProvisional = true,
                Description = ResolvedTemplateSeed.DescribePendingInspection(seed?.Path), ResolutionError = preview.ResolutionError,
            },
        });
    }
}

internal sealed class BootstrapCreateHost : IBootstrapCreateReviewHost<KanizuBootstrapSyncResult>
{
    private readonly Autodesk.Revit.ApplicationServices.Application? application;
    internal BootstrapCreateHost(Autodesk.Revit.ApplicationServices.Application? application = null) => this.application = application;
    internal BootstrapCreateReviewFlow<KanizuBootstrapSyncResult> Flow() => new(ProjectObserver.Instance.CreateLedger, this);

    public Task<ResolvedTemplateSeed> ResolveTemplateSeedAsync(KanizuBootstrapSyncOptions options) =>
        RevitContext.Instance.InvokeAsync(app => KanizuBootstrapSyncCoordinator.ResolveRuntimeTemplateSeed(app.Application, options));

    public KanizuBootstrapSyncResult Execute(LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options) =>
        KanizuBootstrapSyncCoordinator.Execute(application!, loaded, options, closeCreatedDocumentAfterSave: true).Result;
}

public sealed class BootstrapCreateRunHandler : IRpcHandler
{
    private readonly JobManager jobs;
    public BootstrapCreateRunHandler(JobManager jobs) => this.jobs = jobs;
    public string Method => "bootstrapSync.create.run";

    public Task<object?> HandleAsync(object? payload)
    {
        var request = payload as JObject;
        string id = request?.Value<string>("planId")?.Trim() ?? "";
        string destination = request?.Value<string>("saveAsRvtPath")?.Trim() ?? "";
        if (id.Length == 0) throw new RpcFailureException(BootstrapReviewCodes.PlanExpired, UiLocalizer.Instance.Get("BootstrapReview.PlanExpired"));
        if (!destination.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase))
            throw new RpcFailureException(BootstrapReviewCodes.StaleReview, UiLocalizer.Instance.Get("BootstrapReview.StaleReview"));

        var options = new JobStartOptions { JobType = "bootstrapSync.create", DocumentId = string.Empty };
        string jobId = jobs.StartExclusive(BootstrapSyncHandlers.Slot, options, job => RunAsync(job, id, destination))
            ?? throw BootstrapSyncHandlers.Busy();
        return Task.FromResult<object?>(new JobStarted { JobId = jobId });
    }

    // Queue the API turn from the job, never from the start RPC. ExecuteReviewed commits only after re-pinning.
    private static async Task<object?> RunAsync(JobExecutionContext job, string planId, string destination)
    {
        var ct = job.CancellationToken;
        try
        {
            job.Progress.Report(new JobProgress { Phase = "bootstrapSync.create", Message = UiLocalizer.Instance.Get("Project.New.Waiting") });
            return await BootstrapReview.Refusing(() => RevitContext.Instance.InvokeAsync(uiApp =>
            {
                var flow = new BootstrapCreateHost(uiApp.Application).Flow();
                var result = flow.ExecuteReviewed(planId, destination, job.TryCommit, ct);
                return OpenSaved(result, path => uiApp.OpenAndActivateDocument(path));
            }, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (RpcFailureException) { throw; }
        catch (Exception ex)
        {
            throw new RpcFailureException("BOOTSTRAP_CREATE_FAILED", UiLocalizer.Instance.Get("Sync.Bundle.Failed") + ": " + ex.Message, ex);
        }
    }

    internal static KanizuBootstrapSyncResult OpenSaved(KanizuBootstrapSyncResult result, Action<string> activate)
    {
        if (!result.Succeeded) throw new RpcFailureException("BOOTSTRAP_CREATE_FAILED", result.FailureReason ?? UiLocalizer.Instance.Get("Sync.Bundle.Failed"));
        try { activate(result.SavedRvtPath!); }
        catch (Exception ex)
        {
            result.Warnings.Add(string.Format(UiLocalizer.Instance.Get("Project.New.ActivationWarning"), result.SavedRvtPath, ex.Message));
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
                KanizuBootstrapSyncCoordinator.ReadExistingDocumentState(document),
                new KanizuSyncStorage().Load(new RevitDocumentHandle(document)),
                KanizuHandoverV2Executor.CreateLiveResolver(document));

        public KanizuBootstrapSyncResult Execute(Document document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options,
            string? expectedReviewedV2PlanFingerprint)
        {
            string documentId = DocumentIdentity.Create(document);
            try
            {
                (_, KanizuBootstrapSyncResult result) = KanizuBootstrapSyncCoordinator.Execute(
                    document.Application,
                    loaded,
                    options,
                    openDocument: document,
                    closeCreatedDocumentAfterSave: false,
                    expectedReviewedV2PlanFingerprint: expectedReviewedV2PlanFingerprint);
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
