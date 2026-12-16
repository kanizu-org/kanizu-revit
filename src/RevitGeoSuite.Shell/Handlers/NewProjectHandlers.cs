using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.FloorPlanExport.StarterKit;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Mode = RevitGeoSuite.FloorPlanExport.Core.StarterKit.NewKanizuProjectInitializationMode;
using static RevitGeoSuite.FloorPlanExport.StarterKit.StarterKitInAppHelpers;
using static RevitGeoSuite.Shell.Handlers.NewProjectHandlers;

namespace RevitGeoSuite.Shell.Handlers;

internal static class NewProjectHandlers
{
    internal static readonly ExclusiveJobSlot Slot = new();
    internal static NewKanizuProjectLanguage Language => UiLocalizer.Instance.IsJapanese
        ? NewKanizuProjectLanguage.Japanese : NewKanizuProjectLanguage.English;
    internal static string Text(string key) => UiLocalizer.Instance.Get("Project.New." + key);
    internal static RpcFailureException Invalid(string message) => new("NEW_PROJECT_INVALID", message);

    internal static T Read<T>(object? payload) where T : class
    {
        try { return (payload as JObject)?.ToObject<T>() ?? throw Invalid(Text("Invalid")); }
        catch (JsonException) { throw Invalid(Text("Invalid")); }
    }

    internal static NewKanizuProjectOptions Options(NewProjectValidateRequest request)
    {
        if (request.Levels == null || request.Levels.Any(l => l == null)) throw Invalid(Text("Invalid"));
        return new NewKanizuProjectOptions
        {
            Language = Language,
            ModelRole = ShowcaseExportGuard.AuthoringModelRole,
            InitializationMode = request.InitializationMode switch
            {
                "createFromTemplate" => Mode.CreateFromTemplate,
                "initializeOpenDocument" => Mode.InitializeOpenDocument,
                _ => throw Invalid(Text("Invalid")),
            },
            TemplatePath = request.InitializationMode == "createFromTemplate" ? request.TemplatePath?.Trim() : null,
            StationName = request.StationName,
            StationCode = request.StationCode,
            BuildingSlug = request.BuildingSlug,
            FederationMode = request.FederationMode switch
            {
                "standalone" => KanizuFederationMode.Standalone,
                "hub" => KanizuFederationMode.Hub,
                "spoke" => KanizuFederationMode.Spoke,
                "independent" => KanizuFederationMode.Independent,
                _ => throw Invalid(Text("Invalid")),
            },
            HubModelId = request.HubModelId,
            Levels = request.Levels.Select(l => new NewKanizuLevelSpec(l.Name, l.Ordinal, l.ElevationMeters, l.ShortName)).ToArray(),
            EnableWorksharing = request.EnableWorksharing,
            CreateExportPlanViews = request.CreateExportPlanViews,
            CreateWorkingPlanViews = request.CreateWorkingPlanViews,
            CreateAreaPlanViews = request.CreateAreaPlanViews,
            ClearStaleIdentity = request.InitializationMode == "initializeOpenDocument" && request.ClearStaleIdentity,
        };
    }

    internal static NewProjectStaleIdentity Identity(StaleIdentityReport report) => new()
    {
        HasStaleIdentity = report.HasStaleIdentity,
        IsShowcaseModel = report.IsShowcaseModel,
        Findings = report.Findings.Select(f => new NewProjectStaleFinding
        {
            Kind = f.Kind.ToString(), Severity = f.Severity.ToString(), Code = f.Code, Message = f.GetMessage(Language),
        }).ToArray(),
    };

    // Start on the RPC dispatcher. The job, not the start request, waits for Revit's ExternalEvent.
    internal static string Start(JobManager jobs, string method, Func<JobExecutionContext, Task<object?>> work,
        string documentId = "")
    {
        var options = new JobStartOptions { JobType = method, DocumentId = documentId };
        return jobs.StartExclusive(Slot, options, async job =>
        {
            try
            {
                job.Progress.Report(new JobProgress { Phase = method, Message = Text("Waiting") });
                return await work(job).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (RpcFailureException) { throw; }
            catch (Exception ex)
            {
                bool kit = method == "newProject.generateStarterKit";
                throw new RpcFailureException(kit ? "STARTER_KIT_GENERATION_FAILED" : "NEW_PROJECT_FAILED",
                    Text(kit ? "KitFailed" : "Failed") + ": " + ex.Message, ex);
            }
        }) ?? throw new RpcFailureException("NEW_PROJECT_BUSY", Text("Busy"));
    }

    internal static void Commit(JobExecutionContext job)
    {
        var ct = job.CancellationToken;
        ct.ThrowIfCancellationRequested();
        if (!job.TryCommit()) throw new OperationCanceledException(ct);
    }
}

public sealed class NewProjectGetStateHandler : IRpcHandler
{
    public string Method => "newProject.getState";

    public async Task<object?> HandleAsync(object? payload) => await RevitContext.Instance.InvokeAsync(uiApp =>
    {
        Document? doc = ProjectObserver.ProjectDocument(uiApp.ActiveUIDocument?.Document);
        ProjectObserver.Instance.Observe(doc);
        bool editable = doc != null && !doc.IsReadOnly;
        var stale = editable ? NewKanizuProjectBootstrapper.ReadStaleIdentitySnapshot(doc!) : null;
        string year = ResolveRevitYear(uiApp.Application);
        var (version, fileName) = ResolveEmbeddedKitMetadata();
        var settings = new StarterKitSettingsStore();
        string? template = settings.ResolveExistingTemplatePath(year, version, fileName);
        var mode = StarterKitSettingsStore.ResolveDefaultInitializationMode(editable, template);
        var (station, worksharing) = StarterKitSettingsStore.ResolveInitialFieldDefaults(mode, stale);
        return new NewProjectStateResponse
        {
            HasEditableActiveDocument = editable, DocumentId = ProjectObserver.IdentityOf(doc),
            Revision = ProjectObserver.Instance.Ledger.Revision, DocumentTitle = doc?.Title,
            IsWorkshared = doc?.IsWorkshared ?? false, RevitYear = year, KitVersion = version,
            DefaultTemplatePath = template, DefaultStarterKitOutputDir = settings.GetDefaultOutputDirectory(version, year),
            DefaultMode = mode == Mode.CreateFromTemplate ? "createFromTemplate" : "initializeOpenDocument",
            InitialStationName = station, InitialEnableWorksharing = worksharing,
            DefaultLevels = NewKanizuProjectOptions.DefaultLevels.Select(l => new NewProjectLevelItem
            {
                Name = l.Name, ShortName = l.ShortName, Ordinal = l.Ordinal!.Value, ElevationMeters = l.ElevationMeters,
            }).ToArray(),
            StaleIdentity = Identity(NewKanizuProjectPlanner.InspectStaleIdentity(stale)),
        };
    }).ConfigureAwait(false);
}

public sealed class NewProjectValidateHandler : IRpcHandler
{
    public string Method => "newProject.validate";

    public async Task<object?> HandleAsync(object? payload)
    {
        var options = Options(Read<NewProjectValidateRequest>(payload));
        StaleIdentitySnapshot? stale = null;
        if (options.InitializationMode == Mode.InitializeOpenDocument)
        {
            stale = await RevitContext.Instance.InvokeAsync(uiApp =>
            {
                var doc = ProjectObserver.ProjectDocument(uiApp.ActiveUIDocument?.Document);
                if (doc == null || doc.IsReadOnly || doc.IsModifiable) throw Invalid(Text("NotEditable"));
                return NewKanizuProjectBootstrapper.ReadStaleIdentitySnapshot(doc);
            }).ConfigureAwait(false);
        }
        var plan = NewKanizuProjectPlanner.Plan(options, stale);
        NewProjectValidationItem Item(NewKanizuProjectValidationFinding f) => new()
        {
            Code = f.Code, Severity = f.Severity.ToString(), Field = f.Field, Message = f.GetMessage(options.Language),
        };
        return new NewProjectValidateResponse
        {
            IsValid = plan.IsValid, ProjectKey = plan.ProjectKey, SuggestedRvtFileName = plan.ProjectKey + ".rvt",
            PlannedViewCount = plan.PlannedViews.Count, PlannedWorksetCount = plan.WorksetPlan.Worksets.Count,
            Errors = plan.Errors.Select(Item).ToArray(), Warnings = plan.Warnings.Select(Item).ToArray(),
            StaleIdentity = Identity(plan.StaleIdentity),
        };
    }
}

public sealed class NewProjectGenerateStarterKitHandler(JobManager jobs) : IRpcHandler
{
    public string Method => "newProject.generateStarterKit";

    public Task<object?> HandleAsync(object? payload)
    {
        string? directory = Read<NewProjectGenerateStarterKitRequest>(payload).OutputDirectory?.Trim();
        if (string.IsNullOrEmpty(directory)) throw Invalid(Text("SelectFolder"));
        string id = Start(jobs, Method, async job => await RevitContext.Instance.InvokeAsync(uiApp =>
        {
            var app = uiApp.Application;
            string year = ResolveRevitYear(app);
            var settings = new StarterKitSettingsStore();
            Commit(job);
            var kit = GenerateStarterKitInApp(app, Language, year, directory!, settings);
            if (!kit.Succeeded) throw new RpcFailureException("STARTER_KIT_GENERATION_FAILED", kit.ErrorMessage!);
            return new NewProjectGenerateStarterKitResponse
            {
                TemplatePath = kit.TemplatePath!, TemplateFileName = kit.TemplateFileName!,
                OutputDirectory = kit.OutputDirectory!, FamilyCount = kit.FamilyCount,
            };
        }, job.CancellationToken).ConfigureAwait(false));
        return Task.FromResult<object?>(new JobStarted { JobId = id });
    }
}

public sealed class NewProjectRunHandler(JobManager jobs) : IRpcHandler
{
    public string Method => "newProject.run";

    public Task<object?> HandleAsync(object? payload)
    {
        var request = Read<NewProjectRunRequest>(payload);
        var options = Options(request);
        string documentId = Prepare(request, options);
        string id = Start(jobs, Method, async job => await RevitContext.Instance.InvokeAsync(uiApp =>
        {
            job.CancellationToken.ThrowIfCancellationRequested();
            if (options.InitializationMode == Mode.CreateFromTemplate)
            {
                var app = uiApp.Application;
                var settings = new StarterKitSettingsStore();
                string year = ResolveRevitYear(app);
                string path = options.SaveAsRvtPath!;
                Commit(job);
                var (_, created) = NewKanizuProjectBootstrapper.CreateNewProject(app, options,
                    saveAsRvtPath: path, closeAfterSave: true);
                if (!created.Succeeded)
                    throw new RpcFailureException("NEW_PROJECT_REFUSED", NewKanizuProjectStrings.FormatCreateProjectRefused(
                        options.Language, created.PostInitReadiness, created.TemplateSeed, path));
                TryRememberTemplatePath(settings, year, options.TemplatePath!);
                return OpenSaved(Response(created), path, p => uiApp.OpenAndActivateDocument(p));
            }

            var doc = ProjectObserver.ProjectDocument(uiApp.ActiveUIDocument?.Document);
            var observer = ProjectObserver.Instance;
            observer.Observe(doc);
            CheckTarget(request, ProjectObserver.IdentityOf(doc), observer.Ledger.Revision);
            if (doc == null || doc.IsReadOnly || doc.IsModifiable) throw Invalid(Text("NotEditable"));
            if (GisStandardStateReader.IsShowcaseDocument(doc)) throw Invalid(Text("Showcase"));
            RequireValid(options, NewKanizuProjectBootstrapper.ReadStaleIdentitySnapshot(doc));
            Commit(job);
            var initialized = NewKanizuProjectBootstrapper.InitializeOpenDocument(doc, options);
            var response = Response(initialized);
            observer.RecordOutcome(documentId, new ProjectOutcome
            {
                Kind = "newProject", Outcome = "succeeded", FinishedAtUtc = ProjectObserver.NowUtc(),
                WarningCount = response.Warnings.Length + response.PostInitReadinessFailures.Length,
            });
            return response;
        }, job.CancellationToken).ConfigureAwait(false), documentId);
        return Task.FromResult<object?>(new JobStarted { JobId = id });
    }

    internal static string Prepare(NewProjectRunRequest request, NewKanizuProjectOptions options)
    {
        bool create = options.InitializationMode == Mode.CreateFromTemplate;
        if (create)
        {
            string? save = request.SaveAsRvtPath?.Trim();
            if (options.TemplatePath?.EndsWith(".rte", StringComparison.OrdinalIgnoreCase) != true || !File.Exists(options.TemplatePath))
                throw Invalid(Text("MissingTemplate"));
            if (save?.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) != true) throw Invalid(Text("Save"));
            try
            {
                options.TemplatePath = Path.GetFullPath(options.TemplatePath!);
                options.SaveAsRvtPath = Path.GetFullPath(save!);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                throw Invalid(ex.Message);
            }
        }
        else if (string.IsNullOrWhiteSpace(request.DocumentId) || !request.Revision.HasValue)
            throw new RpcFailureException("NEW_PROJECT_STALE", Text("Stale"));
        RequireValid(options, null);
        return create ? string.Empty : request.DocumentId!;
    }

    internal static void CheckTarget(NewProjectRunRequest request, string? id, long revision)
    {
        if (id == null || id != request.DocumentId || revision != request.Revision)
            throw new RpcFailureException("NEW_PROJECT_STALE", Text("Stale"));
    }

    private static void RequireValid(NewKanizuProjectOptions options, StaleIdentitySnapshot? stale)
    {
        var plan = NewKanizuProjectPlanner.Plan(options, stale);
        if (!plan.IsValid) throw Invalid(string.Join("\n", plan.Errors.Select(e => e.GetMessage(options.Language))));
    }

    internal static NewProjectRunResponse OpenSaved(NewProjectRunResponse response, string path, Action<string> activate)
    {
        response.SavedRvtPath = path;
        try { activate(path); }
        catch (Exception ex)
        {
            response.OpenedInRevit = false;
            string warning = string.Format(Text("ActivationWarning"), path, ex.Message);
            response.Warnings = response.Warnings.Concat(new[] { warning }).ToArray();
        }
        return response;
    }

    // In-place readiness is evaluated after commit. A failed check isn't a rollback.
    internal static NewProjectRunResponse Response(NewKanizuProjectResult result) => new()
    {
        ModelId = result.ModelId, DocumentTitle = result.DocumentTitle, CreatedFromTemplate = result.CreatedFromTemplate,
        OpenedInRevit = true, ModelRole = result.Plan.ModelRole, KitVersion = result.Plan.KitVersion,
        GisStandardVersion = result.Plan.GisStandardVersion, PostInitReady = result.PostInitReadiness.IsReady,
        PostInitReadinessFailures = result.PostInitReadiness.Items.Where(i => i.Status == ProjectInitializationCheckStatus.Fail)
            .Select(i => $"{i.GetTitle(Language)}: {i.GetDetail(Language)}").ToArray(),
        TemplateSeedSummary = result.TemplateSeed.Describe(Language), StaleIdentityCleared = result.StaleIdentityCleared,
        WorksharingEnabled = result.WorksharingEnabled, CreatedWorksets = result.CreatedWorksets.ToArray(),
        CreatedViews = result.CreatedViews.ToArray(), Warnings = result.Warnings.ToArray(),
        Levels = result.Levels.Select(l => new NewProjectInitializedLevel
        {
            LevelName = l.LevelName, ShortName = l.ShortName, Ordinal = l.Ordinal, ElevationMeters = l.ElevationMeters,
            LevelId = l.LevelId, WasCreated = l.WasCreated,
        }).ToArray(),
    };
}
