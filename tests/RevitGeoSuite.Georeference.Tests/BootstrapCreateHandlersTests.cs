using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Bootstrap;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

public sealed class BootstrapCreateHandlersTests
{
    private static JObject Request(string id = "review", string path = "station.rvt") =>
        new() { ["planId"] = id, ["saveAsRvtPath"] = path };

    [Theory]
    [InlineData(" ", "station.rvt", "BOOTSTRAP_PLAN_EXPIRED")]
    [InlineData("review", "station.rte", "BOOTSTRAP_REVIEW_STALE")]
    public async Task InvalidStartNeverQueuesWork(string planId, string path, string code)
    {
        var jobs = new JobManager((_, _) => { });
        var handler = new BootstrapCreateRunHandler(jobs);
        Assert.Equal(code, (await Assert.ThrowsAsync<RpcFailureException>(() => handler.HandleAsync(Request(planId, path)))).Code);
        Assert.Null(jobs.TryGetActiveJob());
    }

    [Fact]
    public async Task QueuedCreateIsUnboundAndBusyRefusalPreservesInPlaceReview()
    {
        var queue = new List<Func<Task>>();
        var events = new List<object?>();
        var terminal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = new JobManager((method, payload) =>
        {
            lock (events) events.Add(payload);
            if (method is "job.completed" or "job.failed") terminal.TrySetResult(true);
        }, null, work => { queue.Add(work); return Task.CompletedTask; });
        var create = new BootstrapCreateRunHandler(jobs);
        var started = Assert.IsType<JobStarted>(await create.HandleAsync(Request()));
        var queued = jobs.TryGetActiveJob()!;
        Assert.Equal("", queued.DocumentId);
        Assert.Equal("bootstrapSync.create", queued.JobType);
        Assert.False(queued.IsCommitted);
        Assert.Equal(0, jobs.CancelForDocument("unrelated"));
        bool consumed = false;
        Task<KanizuBootstrapSyncResult> Apply() => BootstrapSyncRunHandler.RunExclusive(() =>
        {
            Assert.False(consumed);
            consumed = true;
            return Task.FromResult(new KanizuBootstrapSyncResult { Succeeded = true });
        });
        try
        {
            Assert.Equal("BOOTSTRAP_SYNC_BUSY", (await Assert.ThrowsAsync<RpcFailureException>(Apply)).Code);
            Assert.False(consumed);
            Assert.Equal("BOOTSTRAP_SYNC_BUSY", (await Assert.ThrowsAsync<RpcFailureException>(() => create.HandleAsync(Request()))).Code);
        }
        finally
        {
            jobs.Cancel(started.JobId);
            await Assert.Single(queue)();
        }
        Assert.Same(terminal.Task, await Task.WhenAny(terminal.Task, Task.Delay(5000)));
        lock (events) Assert.True(Assert.IsType<JobFailed>(Assert.Single(events, e => e is JobCompleted or JobFailed)).Cancelled);
        Assert.True((await Apply()).Succeeded);
        Assert.True(consumed);
        Assert.False(BootstrapSyncHandlers.Slot.IsHeld);
    }

    [Fact]
    public async Task InPlaceRefusalReleasesLeaseAndBlocksCreateUntilThen()
    {
        var create = new BootstrapCreateRunHandler(new JobManager((_, _) => { }));
        var failure = await Assert.ThrowsAsync<RpcFailureException>(() => BootstrapSyncRunHandler.RunExclusive(async () =>
        {
            Assert.Equal("BOOTSTRAP_SYNC_BUSY", (await Assert.ThrowsAsync<RpcFailureException>(() => create.HandleAsync(Request()))).Code);
            throw new BootstrapReviewRefusedException(BootstrapReviewFailure.SourceChanged);
        }));
        Assert.Equal(BootstrapReviewCodes.SourceChanged, failure.Code);
        Assert.False(BootstrapSyncHandlers.Slot.IsHeld);
    }

    [Fact]
    public void CreateOptionsNeverGrantInPlaceOverrides()
    {
        var payload = new JObject
        {
            ["allowProjectAdoption"] = true, ["allowReanchor"] = true, ["explicitTemplatePath"] = "kit.rte",
            ["saveAsRvtPath"] = "station.rvt", ["includeContextBuildings3D"] = false, ["contextBuildingsMaxCount"] = 15,
        };
        var options = BootstrapSyncInspectHandler.ParseOptions(payload, create: true);
        Assert.Equal(KanizuBootstrapSyncMode.CreateNewProject, options.Mode);
        Assert.False(options.AllowProjectAdoption);
        Assert.False(options.AllowReanchor);
        Assert.False(options.IncludeContextBuildings3D);
        Assert.Equal(15, options.ContextBuildingsOptions.MaxBuildings);
        Assert.Equal("kit.rte", options.ExplicitTemplatePath);
        Assert.Equal("station.rvt", options.SaveAsRvtPath);
    }

    [Fact]
    public void ActivationFailureKeepsSavedResultAndEarlierWarnings()
    {
        var result = new KanizuBootstrapSyncResult { Succeeded = true, SavedRvtPath = "station.rvt", Warnings = { "earlier" } };
        var saved = BootstrapCreateRunHandler.OpenSaved(result, _ => throw new InvalidOperationException("busy"));
        Assert.True(saved.Succeeded);
        Assert.Equal("station.rvt", saved.SavedRvtPath);
        Assert.Contains("earlier", saved.Warnings);
        Assert.Contains(saved.Warnings, warning => warning.Contains("station.rvt") && warning.Contains("busy"));
        var failed = new KanizuBootstrapSyncResult { FailureReason = "not saved" };
        Assert.Equal("BOOTSTRAP_CREATE_FAILED", Assert.Throws<RpcFailureException>(() =>
            BootstrapCreateRunHandler.OpenSaved(failed, _ => throw new InvalidOperationException())).Code);
    }
}
