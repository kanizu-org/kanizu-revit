using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.SharedUI.Tests;

/// <summary>
/// Job control at the handler seams: the floor-plan run reserves its job before its first queued
/// Revit callback, cancel and progress are bound to the job id, queued-but-skipped jobs still
/// release their exclusive slot, and closed documents or shutdown revoke late summary writes.
/// </summary>
public sealed class HostJobControlTests
{
    [Fact]
    public void Cesium_follow_up_requires_the_latest_successful_job_in_the_same_document_and_folder()
    {
        var store = new HostJobSummaryStore();
        void Record(string job, HostJobOutcome outcome, bool partial = false) => store.Record(new HostJobSummary
        {
            JobId = job,
            JobType = FloorPlanExportRunCoordinator.FloorPlanJobType,
            DocumentId = "doc-A",
            OutputPath = "out",
            Outcome = outcome,
            HasPartialOutput = partial,
        });

        Record("job-A", HostJobOutcome.Succeeded);
        Assert.True(store.CanPushFloorPlanOutput("doc-A", "job-A", "out"));
        Assert.False(store.CanPushFloorPlanOutput("doc-B", "job-A", "out"));
        Assert.False(store.CanPushFloorPlanOutput("doc-A", "job-A", "other"));
        Record("job-B", HostJobOutcome.Cancelled, partial: true);
        Assert.False(store.CanPushFloorPlanOutput("doc-A", "job-A", "out"));
        Assert.False(store.CanPushFloorPlanOutput("doc-A", "job-B", "out"));
        Record("job-C", HostJobOutcome.Failed);
        Assert.False(store.CanPushFloorPlanOutput("doc-A", "job-C", "out"));
        Record("job-D", HostJobOutcome.Succeeded);
        store.ClearDocument("doc-A");
        Assert.False(store.CanPushFloorPlanOutput("doc-A", "job-D", "out"));
    }

    [Fact]
    public async Task Cancel_and_baseline_commit_make_one_decision()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);
        var cancelled = await coordinator.RunAsync(
            "doc-A", "out", null,
            ctx =>
            {
                Assert.True(coordinator.CancelJob(ctx.JobId));
                ctx.CommitBaseline();
                return Task.FromResult(new FloorPlanExportWorkResult<string>("A"));
            }, jobId: "first");
        Assert.True(cancelled.Cancelled);

        var completed = await coordinator.RunAsync(
            "doc-A", "out", null,
            ctx =>
            {
                ctx.CommitBaseline();
                Assert.False(coordinator.CancelJob(ctx.JobId));
                return Task.FromResult(new FloorPlanExportWorkResult<string>("B"));
            }, jobId: "second");
        Assert.True(completed.Succeeded);
    }

    [Fact]
    public async Task FloorPlanRun_CancelBeforeFirstQueuedRevitCallback_CancelsThatJobAndSkipsTheExport()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);
        var revit = new QueuedRevitCallbacks();
        bool callbackRan = false;
        bool exportRan = false;

        // floorplan.run dispatch: nothing has reached Revit yet, the first callback is only queued.
        Task<FloorPlanExportRunOutcome<string>> run = coordinator.RunAsync(
            documentId: "doc-A",
            outputDirectory: null,
            onProgress: null,
            executeAsync: async ctx =>
            {
                await revit.InvokeAsync(() =>
                {
                    callbackRan = true;
                    ctx.BindDocument("doc-A");
                    return 0;
                }, ctx.CancellationToken);
                exportRan = true;
                return new FloorPlanExportWorkResult<string>("exported");
            },
            jobId: "ui-job-1");

        Assert.Equal(1, revit.Pending);
        Assert.Equal("ui-job-1", coordinator.ActiveJobId);

        // The UI's Cancel carries the job id it sent with floorplan.run; an empty cancel targets nothing.
        Assert.False(coordinator.CancelJob(null));
        Assert.False(coordinator.CancelJob(""));
        Assert.True(coordinator.CancelJob("ui-job-1"));

        revit.RunAll();
        FloorPlanExportRunOutcome<string> outcome = await run;

        Assert.True(outcome.Cancelled);
        Assert.False(outcome.Succeeded);
        Assert.Equal("ui-job-1", outcome.JobId);
        Assert.False(callbackRan);
        Assert.False(exportRan);
        Assert.Null(coordinator.ActiveJobId);

        HostJobSummary? summary = store.TryGetLatestForDocument("doc-A");
        Assert.NotNull(summary);
        Assert.Equal("ui-job-1", summary!.JobId);
        Assert.Equal(HostJobOutcome.Cancelled, summary.Outcome);
    }

    [Fact]
    public async Task FloorPlanRun_StaleCancelForFinishedJob_NeverHitsTheReplacementRun()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);

        FloorPlanExportRunOutcome<string> first = await coordinator.RunAsync(
            "doc-A",
            @"C:\out\X",
            null,
            _ => Task.FromResult(new FloorPlanExportWorkResult<string>("A", outputPath: @"C:\out\X")),
            jobId: "job-A");
        Assert.True(first.Succeeded);

        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<FloorPlanExportRunOutcome<string>> second = coordinator.RunAsync(
            "doc-A",
            @"C:\out\Y",
            null,
            async ctx =>
            {
                await release.Task;
                ctx.CancellationToken.ThrowIfCancellationRequested();
                return new FloorPlanExportWorkResult<string>("B", outputPath: @"C:\out\Y");
            },
            jobId: "job-B");

        Assert.False(coordinator.CancelJob("job-A"));
        Assert.False(coordinator.CancelJob(null));
        Assert.Equal("job-B", coordinator.ActiveJobId);

        release.SetResult(true);
        FloorPlanExportRunOutcome<string> outcome = await second;
        Assert.True(outcome.Succeeded);
        Assert.Equal("B", outcome.Value);
    }

    [Fact]
    public async Task FloorPlanRun_SecondRunWhileOneIsReserved_IsRefusedWithoutTouchingTheFirst()
    {
        using var coordinator = new FloorPlanExportRunCoordinator(new HostJobSummaryStore());
        var revit = new QueuedRevitCallbacks();

        Task<FloorPlanExportRunOutcome<string>> first = coordinator.RunAsync(
            "doc-A",
            null,
            null,
            async ctx =>
            {
                await revit.InvokeAsync(() => 0, ctx.CancellationToken);
                return new FloorPlanExportWorkResult<string>("first");
            },
            jobId: "job-1");

        FloorPlanExportRunOutcome<string> refused = await coordinator.RunAsync(
            "doc-A",
            null,
            null,
            _ => Task.FromResult(new FloorPlanExportWorkResult<string>("second")),
            jobId: "job-2");

        Assert.False(refused.Succeeded);
        Assert.False(refused.Cancelled);
        Assert.Equal("job-1", coordinator.ActiveJobId);

        revit.RunAll();
        Assert.True((await first).Succeeded);
    }

    [Fact]
    public async Task FloorPlanRun_ProgressAndCancellingProgress_CarryTheJobId()
    {
        using var coordinator = new FloorPlanExportRunCoordinator(new HostJobSummaryStore());
        var events = new List<ExecutionProgressPayload>();
        var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FloorPlanExportRunOutcome<string>> run = coordinator.RunAsync(
            "doc-A",
            null,
            p =>
            {
                lock (events)
                {
                    events.Add(p);
                }
            },
            async ctx =>
            {
                ctx.ReportProgress(new ExecutionProgressPayload { StatusText = "view 1", CompletedSteps = 1, TotalSteps = 3 });
                reported.SetResult(true);
                await release.Task;
                ctx.CancellationToken.ThrowIfCancellationRequested();
                return new FloorPlanExportWorkResult<string>("unreachable");
            },
            jobId: "job-P");

        await reported.Task;
        Assert.True(coordinator.CancelJob("job-P"));
        release.SetResult(true);
        FloorPlanExportRunOutcome<string> outcome = await run;

        Assert.True(outcome.Cancelled);
        lock (events)
        {
            Assert.Equal(2, events.Count);
            Assert.All(events, e => Assert.Equal("job-P", e.JobId));
            Assert.True(events[1].IsCancelling);
        }
    }

    [Fact]
    public async Task FloorPlanRun_FirstCallbackOnADifferentModel_FailsInsteadOfExportingIt()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);
        bool exportRan = false;

        FloorPlanExportRunOutcome<string> outcome = await coordinator.RunAsync(
            "doc-A",
            null,
            null,
            ctx =>
            {
                ctx.BindDocument("doc-B");
                exportRan = true;
                return Task.FromResult(new FloorPlanExportWorkResult<string>("wrong model"));
            },
            jobId: "job-M");

        Assert.False(outcome.Succeeded);
        Assert.False(outcome.Cancelled);
        Assert.False(exportRan);
        Assert.Null(store.TryGetLatestForDocument("doc-B"));
    }

    [Fact]
    public async Task FloorPlanRun_UnboundReservation_BindsTheLiveDocumentFromTheFirstCallback()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);

        FloorPlanExportRunOutcome<string> outcome = await coordinator.RunAsync(
            "",
            null,
            null,
            ctx =>
            {
                ctx.BindDocument("doc-live");
                return Task.FromResult(new FloorPlanExportWorkResult<string>("ok", outputPath: @"C:\out"));
            },
            jobId: "job-U");

        Assert.True(outcome.Succeeded);
        Assert.Equal("doc-live", outcome.DocumentId);
        Assert.Equal("job-U", store.TryGetLatestForDocument("doc-live")?.JobId);
    }

    [Fact]
    public async Task FloorPlanRun_RejectedBeforeStarting_RecordsNoJobSummary()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);

        FloorPlanExportRunOutcome<string> outcome = await coordinator.RunAsync<string>(
            "doc-A",
            null,
            null,
            _ => throw new FloorPlanExportRejectedException("Select at least one view."),
            jobId: "job-R");

        Assert.False(outcome.Succeeded);
        Assert.False(outcome.Cancelled);
        Assert.Equal("Select at least one view.", outcome.ErrorMessage);
        Assert.Null(store.TryGetLatestForDocument("doc-A"));
        Assert.Null(coordinator.ActiveJobId);
    }

    [Fact]
    public async Task FloorPlanRun_CancelDuringActiveWrite_ReportsThePartialOutputOfThatJob()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);
        var writing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FloorPlanExportRunOutcome<string>> run = coordinator.RunAsync(
            "doc-A",
            @"C:\out\Y",
            null,
            async ctx =>
            {
                await Task.Run(async () =>
                {
                    ctx.NotePartialOutput(@"C:\out\Y");
                    writing.SetResult(true);
                    await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
                });
                return new FloorPlanExportWorkResult<string>("unreachable");
            },
            jobId: "job-W");

        await writing.Task;
        Assert.True(coordinator.CancelJob("job-W"));
        FloorPlanExportRunOutcome<string> outcome = await run;

        Assert.True(outcome.Cancelled);
        Assert.True(outcome.HasPartialOutput);
        Assert.Equal(@"C:\out\Y", outcome.OutputPath);
        Assert.Equal(@"C:\out\Y", store.TryGetFloorPlanOutputPath("doc-A", "job-W"));
    }

    [Fact]
    public async Task OpenFolder_AfterSuccessThenCancelledPartialRun_UsesTheDisplayedJob()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);

        FloorPlanExportRunOutcome<string> a = await coordinator.RunAsync(
            "doc-A",
            @"C:\out\X",
            null,
            _ => Task.FromResult(new FloorPlanExportWorkResult<string>("A", outputPath: @"C:\out\X")),
            jobId: "job-A");
        store.RecordFloorPlanResult("doc-A", new ExportResultInitialStateResponse { JobId = a.JobId, OutputDirectory = @"C:\out\X" });

        FloorPlanExportRunOutcome<string> b = await coordinator.RunAsync<string>(
            "doc-A",
            @"C:\out\Y",
            null,
            ctx =>
            {
                ctx.NotePartialOutput(@"C:\out\Y");
                throw new OperationCanceledException();
            },
            jobId: "job-B");
        Assert.True(b.Cancelled);

        Assert.Equal(@"C:\out\Y", store.TryGetFloorPlanOutputPath("doc-A", "job-B"));
        Assert.Equal(@"C:\out\Y", store.TryGetFloorPlanOutputPath("doc-A", null));
        Assert.Equal(@"C:\out\X", store.TryGetFloorPlanOutputPath("doc-A", "job-A"));
        Assert.Null(store.TryGetFloorPlanOutputPath("doc-other", "job-B"));

        // Job A's detailed result is no longer the displayed job once B ended after it.
        Assert.Null(store.TryGetLatestFloorPlanResult("doc-A"));
    }

    [Fact]
    public async Task OpenFolder_FailedRunWithPartialOutput_ResolvesItsPath()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);

        FloorPlanExportRunOutcome<string> failed = await coordinator.RunAsync<string>(
            "doc-A",
            @"C:\out\Z",
            null,
            ctx =>
            {
                ctx.NotePartialOutput(@"C:\out\Z");
                throw new System.IO.IOException("disk full");
            },
            jobId: "job-F");

        Assert.False(failed.Succeeded);
        Assert.False(failed.Cancelled);
        Assert.True(failed.HasPartialOutput);
        Assert.Equal(@"C:\out\Z", failed.OutputPath);
        Assert.Equal(@"C:\out\Z", store.TryGetFloorPlanOutputPath("doc-A", "job-F"));
    }

    [Fact]
    public async Task FloorPlanRun_DocumentClosedWhileFinishing_DropsLateSuccessSummaryAndPayload()
    {
        var store = new HostJobSummaryStore();
        using var coordinator = new FloorPlanExportRunCoordinator(store);
        var committed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FloorPlanExportRunOutcome<string>> run = coordinator.RunAsync(
            "doc-C",
            @"C:\out\C",
            null,
            async ctx =>
            {
                ctx.MarkCommitted();
                committed.SetResult(true);
                await release.Task;
                return new FloorPlanExportWorkResult<string>("done", outputPath: @"C:\out\C");
            },
            jobId: "job-C");

        await committed.Task;
        store.ClearDocument("doc-C");
        release.SetResult(true);
        FloorPlanExportRunOutcome<string> outcome = await run;
        Assert.True(outcome.Succeeded);

        // What the session does with a successful outcome after the document is gone.
        store.RecordFloorPlanResult("doc-C", new ExportResultInitialStateResponse { JobId = "job-C", OutputDirectory = @"C:\out\C" });

        Assert.Empty(store.GetAll());
        Assert.Null(store.TryGetLatestFloorPlanResult("doc-C"));

        // Other live documents keep recording.
        store.Record(new HostJobSummary { JobId = "job-D", DocumentId = "doc-D", Outcome = HostJobOutcome.Succeeded });
        Assert.Equal("job-D", store.TryGetLatestForDocument("doc-D")?.JobId);
    }

    [Fact]
    public async Task JobManager_TerminalSummaryAfterShutdown_IsDropped()
    {
        var store = new HostJobSummaryStore();
        var queue = new ManualWorkQueue();
        var manager = new JobManager((_, _) => { }, store, queue.Schedule);

        manager.Start(
            new JobStartOptions { DocumentId = "doc-S", JobType = "station.send" },
            _ => Task.FromResult<object?>("sent"));

        store.Close();
        await queue.RunAllAsync();
        store.RecordFloorPlanResult("doc-S", new ExportResultInitialStateResponse { JobId = "x" });

        Assert.Empty(store.GetAll());
        Assert.Null(store.TryGetLatestFloorPlanResult("doc-S"));
    }

    [Fact]
    public async Task JobManager_CancelledWhileQueued_StillReleasesItsExclusiveSlotExactlyOnce()
    {
        var queue = new ManualWorkQueue();
        var store = new HostJobSummaryStore();
        var manager = new JobManager((_, _) => { }, store, queue.Schedule);
        var slot = new ExclusiveJobSlot();
        int ran = 0;

        Task<object?> Work(JobExecutionContext _)
        {
            ran++;
            return Task.FromResult<object?>(null);
        }

        string? first = manager.StartExclusive(slot, new JobStartOptions { JobType = "station.send" }, Work);
        Assert.NotNull(first);
        Assert.Null(manager.StartExclusive(slot, new JobStartOptions { JobType = "station.send" }, Work));

        // Window close or job.cancel arrives before the thread pool picks the job up.
        Assert.True(manager.Cancel(first));
        await queue.RunAllAsync();
        Assert.Equal(0, ran);
        Assert.Equal(HostJobOutcome.Cancelled, Assert.Single(store.GetAll()).Outcome);

        string? second = manager.StartExclusive(slot, new JobStartOptions { JobType = "station.send" }, Work);
        Assert.NotNull(second);

        // The first job is long gone; nothing it left behind may free the second job's slot.
        Assert.Null(manager.StartExclusive(slot, new JobStartOptions { JobType = "station.send" }, Work));

        await queue.RunAllAsync();
        Assert.Equal(1, ran);
        Assert.NotNull(manager.StartExclusive(slot, new JobStartOptions { JobType = "station.send" }, Work));
    }

    [Fact]
    public async Task JobManager_FailingExclusiveJob_ReleasesItsSlot()
    {
        var queue = new ManualWorkQueue();
        var manager = new JobManager((_, _) => { }, null, queue.Schedule);
        var slot = new ExclusiveJobSlot();

        Assert.NotNull(manager.StartExclusive(slot, new JobStartOptions(), _ => throw new InvalidOperationException("boom")));
        await queue.RunAllAsync();

        Assert.NotNull(manager.StartExclusive(slot, new JobStartOptions(), _ => Task.FromResult<object?>(null)));
    }

    /// <summary>Stand-in for RevitContext: callbacks wait in a queue until Revit raises the external event.</summary>
    private sealed class QueuedRevitCallbacks
    {
        private readonly Queue<Action> queue = new();

        public int Pending => queue.Count;

        public Task<T> InvokeAsync<T>(Func<T> work, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            queue.Enqueue(() =>
            {
                registration.Dispose();
                if (tcs.Task.IsCompleted)
                {
                    return;
                }

                try
                {
                    tcs.TrySetResult(work());
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public void RunAll()
        {
            while (queue.Count > 0)
            {
                queue.Dequeue()();
            }
        }
    }

    /// <summary>Stand-in for the thread pool: queued job bodies start only when the test says so.</summary>
    private sealed class ManualWorkQueue
    {
        private readonly Queue<Func<Task>> queue = new();

        public Task Schedule(Func<Task> work)
        {
            queue.Enqueue(work);
            return Task.CompletedTask;
        }

        public async Task RunAllAsync()
        {
            while (queue.Count > 0)
            {
                await queue.Dequeue()();
            }
        }
    }
}
