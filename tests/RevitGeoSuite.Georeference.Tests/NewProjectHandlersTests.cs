using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.FloorPlanExport.StarterKit;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

public sealed class NewProjectHandlersTests : IDisposable
{
    private readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static NewProjectRunRequest Request() => new()
    {
        InitializationMode = "initializeOpenDocument", DocumentId = "original", Revision = 5,
        StationName = "Station", StationCode = "ST", BuildingSlug = "west", FederationMode = "standalone",
        Levels = new[] { new NewProjectLevelItem { Name = "Concourse", ShortName = "1F", Ordinal = 0, ElevationMeters = 2.5 } },
        EnableWorksharing = true, CreateExportPlanViews = true, CreateAreaPlanViews = true, ClearStaleIdentity = true,
    };

    private NewProjectRunRequest CreateRequest()
    {
        var request = Request();
        request.InitializationMode = "createFromTemplate";
        request.TemplatePath = Path.Combine(folder, "Station.rte");
        File.WriteAllText(request.TemplatePath, "synthetic");
        request.SaveAsRvtPath = Path.Combine(folder, "Station.rvt");
        return request;
    }

    [Fact]
    public void MapsInputsButNeverAcceptsClientRole()
    {
        var payload = JObject.FromObject(Request());
        payload["modelRole"] = "showcase";
        payload["FederationMode"] = "spoke";
        payload["HubModelId"] = Guid.NewGuid().ToString();
        var options = NewProjectHandlers.Options(NewProjectHandlers.Read<NewProjectRunRequest>(payload));
        Assert.Equal("authoring", options.ModelRole);
        Assert.Equal(KanizuFederationMode.Spoke, options.FederationMode);
        Assert.Equal((string?)payload["HubModelId"], options.HubModelId);
        Assert.Equal("ST", options.StationCode);
        Assert.Equal("west", options.BuildingSlug);
        Assert.True(options.EnableWorksharing && options.ClearStaleIdentity && options.CreateExportPlanViews && options.CreateAreaPlanViews);
        Assert.False(options.CreateWorkingPlanViews);
        var level = Assert.Single(options.Levels!);
        Assert.Equal("Concourse", level.Name);
        Assert.Equal("1F", level.ShortName);
        Assert.Equal(0, level.Ordinal);
        Assert.Equal(2.5, level.ElevationMeters);
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("other", 5)]
    [InlineData("original", 6)]
    public void ClosedSwitchedOrEditedDocumentIsStale(string? id, long revision)
    {
        var error = Assert.Throws<RpcFailureException>(() => NewProjectRunHandler.CheckTarget(Request(), id, revision));
        Assert.Equal("NEW_PROJECT_STALE", error.Code);
    }

    [Fact]
    public void RejectsInvalidInputsBeforeQueuing()
    {
        var request = CreateRequest();
        void Refused(string code) => Assert.Equal(code, Assert.Throws<RpcFailureException>(() =>
            NewProjectRunHandler.Prepare(request, NewProjectHandlers.Options(request))).Code);
        request.SaveAsRvtPath = "wrong.rte";
        Refused("NEW_PROJECT_INVALID");
        request.SaveAsRvtPath = "ok.rvt";
        File.Delete(request.TemplatePath!);
        Refused("NEW_PROJECT_INVALID");
        request = Request();
        request.Revision = null;
        Refused("NEW_PROJECT_STALE");
        request = Request();
        request.Levels = Array.Empty<NewProjectLevelItem>();
        Refused("NEW_PROJECT_INVALID");
        request = Request();
        request.FederationMode = "unknown";
        Refused("NEW_PROJECT_INVALID");
    }

    [Theory]
    [InlineData("kit", "")]
    [InlineData("create", "")]
    [InlineData("initialize", "original")]
    public async Task StartsBeforeRevitTurnSharesSlotAndBindsOnlyOpenDocument(string operation, string documentId)
    {
        var sink = new Events();
        var run = new NewProjectRunHandler(sink.Manager);
        var kit = new NewProjectGenerateStarterKitHandler(sink.Manager);
        Task<object?> Generate() => kit.HandleAsync(new JObject { ["outputDirectory"] = folder });
        Task<object?> Initialize() => run.HandleAsync(JObject.FromObject(Request()));
        var started = Assert.IsType<JobStarted>(await (operation switch
        {
            "kit" => Generate(),
            "create" => run.HandleAsync(JObject.FromObject(CreateRequest())),
            _ => Initialize(),
        }));
        Assert.Equal(documentId, sink.Manager.TryGetActiveJob()!.DocumentId);
        var busy = await Assert.ThrowsAsync<RpcFailureException>(operation == "kit" ? Initialize : Generate);
        Assert.Equal("NEW_PROJECT_BUSY", busy.Code);
        Assert.Equal(documentId == "" ? 0 : 1, sink.Manager.CancelForDocument("original"));
        if (documentId == "") Assert.True(sink.Manager.Cancel(started.JobId));
        Assert.True(Assert.IsType<JobFailed>(await sink.Finish()).Cancelled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyCancellationBeforeCommitPreventsTheWrite(bool before)
    {
        var sink = new Events();
        int writes = 0;
        string id = NewProjectHandlers.Start(sink.Manager, "newProject.run", job =>
        {
            if (before) Assert.True(sink.Manager.Cancel(job.JobId));
            NewProjectHandlers.Commit(job);
            writes++;
            Assert.False(sink.Manager.Cancel(job.JobId));
            return Task.FromResult<object?>("saved");
        });
        var terminal = await sink.Finish();
        Assert.Equal(before ? 0 : 1, writes);
        if (before) Assert.True(Assert.IsType<JobFailed>(terminal).Cancelled);
        else Assert.Equal(id, Assert.IsType<JobCompleted>(terminal).JobId);
    }

    [Fact]
    public void ActivationFailureKeepsSavedPathAndWarnings()
    {
        var saved = new NewProjectRunResponse { OpenedInRevit = true, Warnings = new[] { "previous" } };
        var response = NewProjectRunHandler.OpenSaved(saved, "station.rvt", _ => throw new InvalidOperationException("busy"));
        Assert.False(response.OpenedInRevit);
        Assert.Equal("station.rvt", response.SavedRvtPath);
        Assert.Contains("previous", response.Warnings);
        Assert.Contains(response.Warnings, warning => warning.Contains("station.rvt") && warning.Contains("busy"));
    }

    [Fact]
    public void FailedReadinessInOpenDocumentReportsCommittedChanges()
    {
        var plan = NewKanizuProjectPlanner.Plan(NewProjectHandlers.Options(Request()));
        var readiness = new ProjectInitializationReadinessSummary("post", new[]
        {
            new ProjectInitializationCheckItem("test", ProjectInitializationCheckStatus.Fail, "View", "ビュー", "missing", "missing"),
        });
        var result = new NewKanizuProjectResult(false, plan, plan.ModelId, "Original", false, null, true, true,
            Array.Empty<InitializedKanizuLevelResult>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            readiness, Array.Empty<string>(), Array.Empty<string>());
        var response = NewProjectRunHandler.Response(result);
        Assert.True(response.OpenedInRevit);
        Assert.False(response.PostInitReady);
        Assert.Contains("missing", Assert.Single(response.PostInitReadinessFailures));
    }

    private sealed class Events
    {
        private readonly List<Func<Task>> queue = new();
        private readonly List<object?> events = new();
        private readonly TaskCompletionSource<bool> terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JobManager Manager { get; }

        public Events()
        {
            Manager = new JobManager((method, payload) =>
            {
                lock (events) events.Add(payload);
                if (method is "job.completed" or "job.failed") terminal.TrySetResult(true);
            }, null, work => { queue.Add(work); return Task.CompletedTask; });
        }

        public async Task<object?> Finish()
        {
            await Assert.Single(queue)();
            Assert.Same(terminal.Task, await Task.WhenAny(terminal.Task, Task.Delay(5000)));
            lock (events) return Assert.Single(events, e => e is JobCompleted or JobFailed);
        }
    }
}
