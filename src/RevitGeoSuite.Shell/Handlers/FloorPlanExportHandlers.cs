using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Commands;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.FloorPlanExport.UI;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Handlers;

internal sealed class FloorPlanExportSessionManager : IDocumentScopedSession
{
    private readonly object gate = new();
    private readonly WebRpcBridge bridge;
    private readonly HostJobSummaryStore summaryStore;
    private readonly FloorPlanExportRunCoordinator runCoordinator;
    private FloorPlanExportSession? session;
    private Document? sessionDocument;
    private string? sessionDocumentId;
    private string? sessionProjectKey;
    private string? sessionStationFolder;
    private bool disposed;

    public FloorPlanExportSessionManager(WebRpcBridge bridge, HostJobSummaryStore? summaryStore = null)
    {
        this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        this.summaryStore = summaryStore ?? HostJobLifetime.Instance.SummaryStore;
        runCoordinator = new FloorPlanExportRunCoordinator(this.summaryStore);
    }

    public void RegisterHandlers(WebRpcBridge target)
    {
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.getInitialState", this, s => s.BuildInitialState()));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preparePreview", this, (s, p) => s.PreparePreview(Read<ExporterSettingsPayload>(p))));
        target.RegisterHandler(new FloorPlanRunHandler(this));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.saveProfile", this, (s, p) => s.SaveProfile(Read<ExporterSaveProfileRequest>(p))));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.deleteProfile", this, (s, p) => s.DeleteProfile(Read<ExporterDeleteProfileRequest>(p))));
        target.RegisterHandler(new FloorPlanCancelHandler(this));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preview.getInitialState", this, s => s.GetPreviewInitialState()));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preview.loadView", this, (s, p) => s.LoadPreviewView(Read<PreviewLoadViewRequest>(p).ViewId)));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preview.assignCategory", this, (s, p) => s.AssignPreviewCategory(Read<PreviewAssignmentRequest>(p))));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preview.clearAssignment", this, (s, p) => s.ClearPreviewAssignment(Read<PreviewClearAssignmentRequest>(p))));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preview.saveAssignments", this, s => s.SavePreviewAssignments()));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.preview.discardAssignments", this, s => s.DiscardPreviewAssignments()));
        target.RegisterHandler(new FloorPlanDiscardOnCloseHandler(this));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.execution.progress.getInitialState", this, s => s.BuildProgressInitialState()));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.execution.result.getInitialState", this, s => s.BuildResultInitialState()));
        target.RegisterHandler(new FloorPlanRpcHandler("floorplan.execution.result.openOutputFolder", this, (s, p) => s.OpenOutputDirectory(Read<ExecutionOpenOutputFolderRequest>(p).JobId)));
    }

    public void OnDocumentClosed(string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return;
        }

        runCoordinator.CancelForDocument(documentId.Trim());
        FloorPlanExportSession? toDispose = null;
        lock (gate)
        {
            if (session != null &&
                string.Equals(sessionDocumentId, documentId.Trim(), StringComparison.Ordinal))
            {
                toDispose = session;
                session = null;
                sessionDocument = null;
                sessionDocumentId = null;
                sessionProjectKey = null;
                sessionStationFolder = null;
            }
        }

        toDispose?.Dispose();
    }

    public void Dispose()
    {
        FloorPlanExportSession? toDispose;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            toDispose = session;
            session = null;
            sessionDocument = null;
            sessionDocumentId = null;
            sessionProjectKey = null;
            sessionStationFolder = null;
        }

        runCoordinator.Dispose();
        toDispose?.Dispose();
    }

    private Task<object?> InvokeAsync(Func<FloorPlanExportSession, object?> action)
    {
        return RevitContext.Instance.InvokeAsync(app =>
        {
            FloorPlanExportSession currentSession = GetOrCreateSession(app);
            return action(currentSession);
        });
    }

    /// <summary>
    /// Reserves the export job under the page's job id before anything is queued for Revit, so a
    /// Cancel sent right after Export finds it. The first Revit callback then picks the session,
    /// binds the live document and prepares the request inside that job, with its cancellation.
    /// </summary>
    private async Task<object?> RunExportAsync(ExporterSettingsPayload settingsPayload)
    {
        string? expectedDocumentId;
        lock (gate)
        {
            if (disposed)
            {
                return new ExporterRunResponse { Success = false, Error = "Export could not start." };
            }

            expectedDocumentId = sessionDocumentId;
        }

        FloorPlanExportSession? runSession = null;
        Task<FloorPlanExportRunOutcome<ExportResultInitialStateResponse>> run = runCoordinator.RunAsync(
            expectedDocumentId,
            outputDirectory: null,
            progress => runSession?.EmitProgress(progress),
            async ctx =>
            {
                (FloorPlanExportSession activeSession, ExportDialogResult request) = await RevitContext.Instance.InvokeAsync(app =>
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    FloorPlanExportSession current = GetOrCreateSession(app);
                    ctx.BindDocument(current.DocumentId);
                    (ExportDialogResult? prepared, ExporterRunResponse? failure) = current.PrepareRunOnRevitThread(settingsPayload);
                    if (failure != null || prepared == null)
                    {
                        throw new FloorPlanExportRejectedException(failure?.Error ?? "Export could not start.");
                    }

                    return (current, prepared);
                }, ctx.CancellationToken).ConfigureAwait(false);

                runSession = activeSession;
                // Yield so Revit's ExternalEvent.Execute returns before the export queues its own callbacks.
                await Task.Yield();
                return await activeSession.ExecuteExportWorkAsync(request, ctx).ConfigureAwait(false);
            },
            isJapanese: UiLocalizer.Instance.IsJapanese,
            jobId: settingsPayload.JobId);

        FloorPlanExportRunOutcome<ExportResultInitialStateResponse> outcome = await run.ConfigureAwait(false);
        FloorPlanExportSession? displaySession = runSession ?? CurrentSessionFor(outcome.DocumentId);
        return displaySession != null
            ? displaySession.CompleteRun(outcome)
            : FloorPlanExportSession.ToRunResponse(outcome);
    }

    private FloorPlanExportSession? CurrentSessionFor(string? documentId)
    {
        lock (gate)
        {
            return session != null &&
                   !string.IsNullOrEmpty(documentId) &&
                   string.Equals(sessionDocumentId, documentId, StringComparison.Ordinal)
                ? session
                : null;
        }
    }

    private Task<object?> CancelAsync(string? jobId)
    {
        runCoordinator.CancelJob(jobId);
        return Task.FromResult<object?>(null);
    }

    private Task<object?> DiscardPreviewOnCloseAsync()
    {
        FloorPlanExportSession? current;
        lock (gate)
        {
            current = disposed ? null : session;
        }

        current?.DiscardPreviewOnClose();
        return Task.FromResult<object?>(null);
    }

    private FloorPlanExportSession GetOrCreateSession(UIApplication app)
    {
        lock (gate)
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(FloorPlanExportSessionManager));
            }
        }

        UIDocument? uiDocument = app.ActiveUIDocument;
        Document? document = uiDocument?.Document;
        if (document == null)
        {
            throw new InvalidOperationException("No active Revit document.");
        }

        string documentId = DocumentIdentity.Create(document);
        string projectKey = DocumentProjectKeyBuilder.Create(document);
        GisRulesSource rules = GisRulesSourceFactory.For(document);

        FloorPlanExportSession? previousSession = null;
        lock (gate)
        {
            if (session != null &&
                DocumentIdentity.IsSameDocument(sessionDocument, document) &&
                string.Equals(sessionDocumentId, documentId, StringComparison.Ordinal) &&
                string.Equals(sessionProjectKey, projectKey, StringComparison.Ordinal) &&
                string.Equals(sessionStationFolder, rules.StationFolder, StringComparison.Ordinal))
            {
                return session;
            }

            previousSession = session;
            session = null;
            sessionDocument = null;
            sessionDocumentId = null;
            sessionProjectKey = null;
            sessionStationFolder = null;
        }

        previousSession?.Dispose();

        ViewCollector collector = new();
        IReadOnlyList<ViewPlan> views = collector.GetExportablePlanViews(document);
        if (views.Count == 0)
        {
            throw new InvalidOperationException("No exportable plan views were found.");
        }

        ExportProfileStore profileStore = new(rules: rules);
        SettingsBundle bundle = new(projectKey, profileStore: profileStore, rules: rules);
        SettingsBundleSnapshot snapshot = bundle.Load();
        IReadOnlyList<string> availableFloorTypeNames = GetAvailableFloorTypeNames(document);
        IReadOnlyList<LinkSelectionItem> availableLinks = GetAvailableLinks(document);
        ModelCoordinateInfo coordinateInfo = new ModelCoordinateInfoReader().Read(document);

        ExportWorkflowCoordinator workflow = new(
            document,
            uiDocument,
            projectKey,
            availableFloorTypeNames,
            profileStore);

        var revitInvoker = new RevitContextThreadInvoker(documentId, document);

        FloorPlanExportSession created = new(
            bridge,
            views,
            snapshot.GlobalSettings,
            availableLinks,
            snapshot.Profiles,
            bundle.SaveGlobalSettings,
            workflow.SaveProfile,
            workflow.DeleteProfile,
            (request, progress) => workflow.RunExportCore(request, coordinateInfo, progress),
            coordinateInfo,
            () => workflow.RulesSavedStatus,
            workflow.DescribeStationOverrides,
            runExportAsyncRequested: (request, progress, ct, onPartialOutput, onCommitted) =>
                workflow.RunExportAsync(
                    request,
                    coordinateInfo,
                    new RevisionGuardedRevitInvoker(revitInvoker, () => ProjectObserver.Instance.Ledger.Revision),
                    progressCallback: progress,
                    cancellationToken: ct,
                    onPartialOutputWritten: onPartialOutput,
                    onCommitted: onCommitted),
            jobSummaryStore: summaryStore,
            documentId: documentId,
            runCoordinator: runCoordinator);

        lock (gate)
        {
            if (disposed)
            {
                created.Dispose();
                throw new ObjectDisposedException(nameof(FloorPlanExportSessionManager));
            }

            session = created;
            sessionDocument = document;
            sessionDocumentId = documentId;
            sessionProjectKey = projectKey;
            sessionStationFolder = rules.StationFolder;
            return session;
        }
    }

    private static IReadOnlyList<string> GetAvailableFloorTypeNames(Document document)
    {
        return new FilteredElementCollector(document)
            .OfClass(typeof(FloorType))
            .Cast<FloorType>()
            .Select(type => type.Name?.Trim() ?? string.Empty)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<LinkSelectionItem> GetAvailableLinks(Document document)
    {
        ViewExportContextProvider contextProvider = new(document);
        return contextProvider.GetLoadedLinkInstances()
            .Select(linkInstance =>
            {
                Document? linkedDocument = linkInstance.GetLinkDocument();
                string linkName = string.IsNullOrWhiteSpace(linkInstance.Name)
                    ? $"Link {linkInstance.Id.Value}"
                    : linkInstance.Name.Trim();
                string sourceDocumentName = linkedDocument == null
                    ? string.Empty
                    : DocumentProjectKeyBuilder.CreateDisplayName(linkedDocument);
                string displayName = string.IsNullOrWhiteSpace(sourceDocumentName) ||
                                     string.Equals(linkName, sourceDocumentName, StringComparison.OrdinalIgnoreCase)
                    ? linkName
                    : $"{linkName} [{sourceDocumentName}]";
                return new LinkSelectionItem(linkInstance.Id.Value, displayName, sourceDocumentName);
            })
            .ToList();
    }

    private static T Read<T>(object? payload) where T : new()
    {
        if (payload is JObject jObject)
        {
            return jObject.ToObject<T>() ?? new T();
        }

        if (payload == null)
        {
            return new T();
        }

        string json = JsonConvert.SerializeObject(payload);
        return JsonConvert.DeserializeObject<T>(json) ?? new T();
    }

    private sealed class RevitContextThreadInvoker : IRevitThreadInvoker
    {
        private readonly string expectedDocumentId;
        private readonly Document expectedDocument;

        public RevitContextThreadInvoker(string expectedDocumentId, Document expectedDocument)
        {
            this.expectedDocumentId = expectedDocumentId;
            this.expectedDocument = expectedDocument;
        }

        public async Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            T result = await RevitContext.Instance
                .InvokeWithExpectedDocumentAsync(
                    expectedDocumentId,
                    "floor plan export",
                    _ => action(),
                    expectedDocument,
                    cancellationToken)
                .ConfigureAwait(false);

            // RevitContext runs a callback queued during a turn only in the next turn, so the UI
            // thread handles a Cancel click or window close between this callback and the next.
            return result;
        }

        public Task InvokeCleanupAsync(Action cleanup)
        {
            if (cleanup == null) throw new ArgumentNullException(nameof(cleanup));
            return RevitContext.Instance.InvokeAsync(_ =>
            {
                // Not the active-document guard: the user may have switched models, and the
                // export's views are still in its own model. A closed model took them with it.
                if (expectedDocument.IsValidObject)
                {
                    cleanup();
                }
            });
        }
    }

    private sealed class FloorPlanRpcHandler : IRpcHandler
    {
        private readonly FloorPlanExportSessionManager manager;
        private readonly Func<FloorPlanExportSession, object?, object?> handle;

        public FloorPlanRpcHandler(
            string method,
            FloorPlanExportSessionManager manager,
            Func<FloorPlanExportSession, object?> handle)
            : this(method, manager, (session, _) => handle(session))
        {
        }

        public FloorPlanRpcHandler(
            string method,
            FloorPlanExportSessionManager manager,
            Func<FloorPlanExportSession, object?, object?> handle)
        {
            Method = method ?? throw new ArgumentNullException(nameof(method));
            this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
            this.handle = handle ?? throw new ArgumentNullException(nameof(handle));
        }

        public string Method { get; }

        public Task<object?> HandleAsync(object? payload)
        {
            return manager.InvokeAsync(session => handle(session, payload));
        }
    }

    private sealed class FloorPlanRunHandler : IRpcHandler
    {
        private readonly FloorPlanExportSessionManager manager;

        public FloorPlanRunHandler(FloorPlanExportSessionManager manager)
        {
            this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public string Method => "floorplan.run";

        public Task<object?> HandleAsync(object? payload)
        {
            return manager.RunExportAsync(Read<ExporterSettingsPayload>(payload));
        }
    }

    private sealed class FloorPlanDiscardOnCloseHandler : IRpcHandler
    {
        private readonly FloorPlanExportSessionManager manager;

        public FloorPlanDiscardOnCloseHandler(FloorPlanExportSessionManager manager)
        {
            this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public string Method => "floorplan.preview.discardOnClose";

        public Task<object?> HandleAsync(object? payload) => manager.DiscardPreviewOnCloseAsync();
    }

    private sealed class FloorPlanCancelHandler : IRpcHandler
    {
        private readonly FloorPlanExportSessionManager manager;

        public FloorPlanCancelHandler(FloorPlanExportSessionManager manager)
        {
            this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public string Method => "floorplan.cancel";

        public Task<object?> HandleAsync(object? payload)
        {
            FloorPlanCancelRequest request = Read<FloorPlanCancelRequest>(payload);
            return manager.CancelAsync(request.JobId);
        }
    }
}
