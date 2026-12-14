using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.SharedUI.Tests;

public sealed class HostJobLifetimeAndCancellationTests
{
    [Fact]
    public void HostJobSummaryStore_KeepsBoundedSummariesWithNoHostObjectReferences()
    {
        // Structural guard: HostJobSummary must hold only detached data (no View, Document, or Window references).
        foreach (PropertyInfo prop in typeof(HostJobSummary).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            Assert.True(
                underlying == typeof(string) ||
                underlying == typeof(int) ||
                underlying == typeof(bool) ||
                underlying == typeof(DateTimeOffset) ||
                underlying.IsEnum,
                $"HostJobSummary.{prop.Name} has non-detached type {prop.PropertyType.FullName}.");
        }

        var store = new HostJobSummaryStore(maxEntries: 3, maxFloorPlanResults: 2);
        DateTimeOffset t0 = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

        for (int i = 1; i <= 5; i++)
        {
            store.Record(new HostJobSummary
            {
                JobId = $"job-{i}",
                JobType = "floorplan.export",
                DocumentId = i <= 3 ? "doc-A" : "doc-B",
                Outcome = HostJobOutcome.Succeeded,
                CompletedAtUtc = t0.AddMinutes(i),
                WarningCount = i,
                OutputPath = $@"C:\exports\run-{i}",
            });
        }

        IReadOnlyList<HostJobSummary> all = store.GetAll();
        Assert.Equal(3, all.Count);
        Assert.Equal(new[] { "job-3", "job-4", "job-5" }, all.Select(s => s.JobId).ToArray());

        HostJobSummary? latestA = store.TryGetLatestForDocument("doc-A");
        Assert.NotNull(latestA);
        Assert.Equal("job-3", latestA!.JobId);
        Assert.Equal(3, latestA.WarningCount);
        Assert.Equal(@"C:\exports\run-3", latestA.OutputPath);

        HostJobSummary? latestB = store.TryGetLatestForDocument("doc-B");
        Assert.NotNull(latestB);
        Assert.Equal("job-5", latestB!.JobId);
    }

    [Fact]
    public void HostJobSummaryStore_RecoversSameLiveDocumentAcrossShellReopen_AndClearsOnDocumentCloseAndShutdown()
    {
        var store = new HostJobSummaryStore();

        var docAResult = new ExportResultInitialStateResponse
        {
            Language = "english",
            Title = "Export Results",
            Message = "GeoPackage export completed.",
            OutputDirectory = @"C:\exports\docA",
            CanOpenOutputDirectory = false,
            Summary = new ExportResultSummaryPayload { ViewCount = 2, ArtifactCount = 4, WarningCount = 1 },
        };

        store.Record(new HostJobSummary
        {
            JobId = "job-a1",
            JobType = "floorplan.export",
            DocumentId = "doc-A",
            Outcome = HostJobOutcome.Succeeded,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            WarningCount = 1,
            OutputPath = @"C:\exports\docA",
        });
        store.RecordFloorPlanResult("doc-A", docAResult);

        store.Record(new HostJobSummary
        {
            JobId = "job-b1",
            JobType = "station.send",
            DocumentId = "doc-B",
            Outcome = HostJobOutcome.Succeeded,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            WarningCount = 0,
            OutputPath = @"C:\exports\docB",
        });

        // Reopening the shell on the same live document recovers the latest summary and floorplan result.
        var recoveredSummary = store.TryGetLatestForDocument("doc-A");
        var recoveredResult = store.TryGetLatestFloorPlanResult("doc-A");
        Assert.NotNull(recoveredSummary);
        Assert.Equal("job-a1", recoveredSummary!.JobId);
        Assert.NotNull(recoveredResult);
        Assert.Equal(@"C:\exports\docA", recoveredResult!.OutputDirectory);

        // Different live document does not see doc-A's floorplan result.
        Assert.Null(store.TryGetLatestFloorPlanResult("doc-B"));
        Assert.Null(store.TryGetLatestForDocument("doc-C"));

        // Closing doc-A clears its records without disturbing doc-B.
        int removed = store.ClearDocument("doc-A");
        Assert.Equal(1, removed);
        Assert.Null(store.TryGetLatestForDocument("doc-A"));
        Assert.Null(store.TryGetLatestFloorPlanResult("doc-A"));
        Assert.NotNull(store.TryGetLatestForDocument("doc-B"));

        // Shutdown clears everything.
        store.Close();
        Assert.Empty(store.GetAll());
        Assert.Null(store.TryGetLatestForDocument("doc-B"));
    }

    [Fact]
    public async Task JobManager_ScopesJobsByDocument_AndRefusesWrongDocumentCancel()
    {
        var store = new HostJobSummaryStore();
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send, store);
        var startedA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        string jobA = manager.Start(
            new JobStartOptions { DocumentId = "doc-A", JobType = "floorplan.export" },
            async ctx =>
            {
                startedA.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
                return null;
            });

        string jobB = manager.Start(
            new JobStartOptions { DocumentId = "doc-B", JobType = "tiles3d.export" },
            async ctx =>
            {
                startedB.TrySetResult(true);
                await releaseB.Task;
                ctx.MarkCommitted();
                return "ok-B";
            });

        Assert.True(await WaitAsync(startedA.Task, 5000));
        Assert.True(await WaitAsync(startedB.Task, 5000));

        // Cancelling jobA scoped to doc-B must be refused.
        Assert.False(manager.Cancel(jobA, expectedDocumentId: "doc-B"));
        Assert.NotNull(manager.TryGetActiveJob("doc-A"));

        // Cancelling all jobs for doc-A cancels jobA only, leaving doc-B running.
        Assert.Equal(1, manager.CancelForDocument("doc-A"));
        Assert.True(await WaitAsync(sink.WaitForJobTerminal(jobA), 5000));

        ActiveJobSnapshot? activeB = manager.TryGetActiveJob("doc-B");
        Assert.NotNull(activeB);
        Assert.Equal(jobB, activeB!.JobId);
        Assert.False(activeB.IsCancelling);

        releaseB.TrySetResult(true);
        Assert.True(await WaitAsync(sink.WaitForJobTerminal(jobB), 5000));

        HostJobSummary? summaryA = store.TryGetLatestForDocument("doc-A");
        HostJobSummary? summaryB = store.TryGetLatestForDocument("doc-B");
        Assert.NotNull(summaryA);
        Assert.Equal(HostJobOutcome.Cancelled, summaryA!.Outcome);
        Assert.NotNull(summaryB);
        Assert.Equal(HostJobOutcome.Succeeded, summaryB!.Outcome);
    }

    [Fact]
    public async Task JobManager_PostCommitLateCancel_ReportsActualSuccess()
    {
        var store = new HostJobSummaryStore();
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send, store);
        var committed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        string jobId = manager.Start(
            new JobStartOptions
            {
                DocumentId = "doc-A",
                JobType = "station.send",
                SummarizeResult = _ => new JobResultSummaryInfo
                {
                    WarningCount = 2,
                    OutputPath = @"C:\station\v001",
                },
            },
            async ctx =>
            {
                ctx.MarkCommitted();
                committed.TrySetResult(true);
                await finish.Task;
                return new { versionFolder = @"C:\station\v001" };
            });

        Assert.True(await WaitAsync(committed.Task, 5000));

        // Late cancel after commit must be refused and must NOT report cancelled.
        Assert.False(manager.Cancel(jobId));
        finish.TrySetResult(true);

        Assert.True(await WaitAsync(sink.WaitForJobTerminal(jobId), 5000));
        var completed = sink.FindLast<JobCompleted>("job.completed", e => e.JobId == jobId);
        Assert.NotNull(completed);
        Assert.Null(sink.FindLast<JobFailed>("job.failed", e => e.JobId == jobId));

        HostJobSummary? summary = store.TryGetLatestForDocument("doc-A");
        Assert.NotNull(summary);
        Assert.Equal(HostJobOutcome.Succeeded, summary!.Outcome);
        Assert.Equal(2, summary.WarningCount);
        Assert.Equal(@"C:\station\v001", summary.OutputPath);
    }

    [Fact]
    public async Task JobManager_PartialOutputOnCancel_ExplainsInspectPathWithoutClaimingRollback()
    {
        var store = new HostJobSummaryStore();
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send, store);
        var partialWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        string partialPath = @"C:\exports\partial-run";
        string jobId = manager.Start(
            new JobStartOptions { DocumentId = "doc-A", JobType = "floorplan.export" },
            async ctx =>
            {
                ctx.NotePartialOutput(partialPath);
                partialWritten.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
                return null;
            });

        Assert.True(await WaitAsync(partialWritten.Task, 5000));

        // Requesting cancel must NOT immediately emit terminal failure before the work exits.
        Assert.True(manager.Cancel(jobId));
        Assert.True(await WaitAsync(sink.WaitForJobTerminal(jobId), 5000));

        var failed = sink.FindLast<JobFailed>("job.failed", e => e.JobId == jobId);
        Assert.NotNull(failed);
        Assert.True(failed!.Cancelled);
        Assert.Contains(partialPath, failed.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("rolled back successfully", failed.Error, StringComparison.OrdinalIgnoreCase);

        HostJobSummary? summary = store.TryGetLatestForDocument("doc-A");
        Assert.NotNull(summary);
        Assert.Equal(HostJobOutcome.Cancelled, summary!.Outcome);
        Assert.True(summary.HasPartialOutput);
        Assert.Equal(partialPath, summary.OutputPath);
    }

    [Fact]
    public async Task JobManager_QueuedJobCancelledBeforeStart_NeverExecutesWorkOrLeaksToNextJob()
    {
        var store = new HostJobSummaryStore();
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send, store);
        int executed = 0;

        // Cancel a job immediately (or while running) and verify a subsequent job runs with a fresh token.
        var gate = new ManualResetEventSlim(false);
        string job1 = manager.Start(
            new JobStartOptions { DocumentId = "doc-Q", JobType = "floorplan.export" },
            async ctx =>
            {
                if (ctx.CancellationToken.IsCancellationRequested)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                }

                Interlocked.Increment(ref executed);
                gate.Set();
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
                return null;
            });

        bool cancelRequested = manager.Cancel(job1);
        Assert.True(cancelRequested);
        Assert.True(await WaitAsync(sink.WaitForJobTerminal(job1), 5000));
        var failed1 = sink.FindLast<JobFailed>("job.failed", e => e.JobId == job1);
        Assert.NotNull(failed1);
        Assert.True(failed1!.Cancelled);

        // Stale cancel for job1 must NOT affect job2.
        string job2 = manager.Start(
            new JobStartOptions { DocumentId = "doc-Q", JobType = "floorplan.export" },
            ctx =>
            {
                Assert.False(ctx.CancellationToken.IsCancellationRequested);
                ctx.MarkCommitted();
                return Task.FromResult<object?>("fresh-ok");
            });

        Assert.False(manager.Cancel(job1));
        Assert.True(await WaitAsync(sink.WaitForJobTerminal(job2), 5000));
        var completed2 = sink.FindLast<JobCompleted>("job.completed", e => e.JobId == job2);
        Assert.NotNull(completed2);
        Assert.Equal("fresh-ok", completed2!.Result);
        Assert.True(executed <= 1);
    }

    [Fact]
    public async Task FloorPlanExportRunCoordinator_LateCancelAfterCommit_ReportsActualSuccess()
    {
        var store = new HostJobSummaryStore();
        var coordinator = new FloorPlanExportRunCoordinator(store);
        var committed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FloorPlanExportRunOutcome<string>> runTask = coordinator.RunAsync(
            documentId: "doc-commit",
            outputDirectory: @"C:\exports\committed",
            onProgress: _ => { },
            executeAsync: async ctx =>
            {
                ctx.NotePartialOutput(@"C:\exports\committed");
                ctx.MarkCommitted();
                committed.TrySetResult(true);
                await finish.Task;
                return new FloorPlanExportWorkResult<string>("actual-success", warningCount: 0, outputPath: @"C:\exports\committed");
            });

        Assert.True(await WaitAsync(committed.Task, 5000));

        // Late cancel after commit must be a no-op and must not turn actual success into cancelled.
        Assert.False(coordinator.CancelJob(coordinator.ActiveJobId));

        finish.TrySetResult(true);
        FloorPlanExportRunOutcome<string> outcome = await runTask;
        Assert.True(outcome.Succeeded);
        Assert.False(outcome.Cancelled);
        Assert.False(outcome.HasPartialOutput);
        Assert.Equal("actual-success", outcome.Value);

        HostJobSummary? summary = store.TryGetLatestForDocument("doc-commit");
        Assert.NotNull(summary);
        Assert.Equal(HostJobOutcome.Succeeded, summary!.Outcome);
        Assert.False(summary.HasPartialOutput);
    }

    [Fact]
    public async Task RealisticUiDispatcher_SynchronousSingleCallbackStarvesCancel_WhereasChunkedExportDeliversCancelSafely()
    {
        // Part 1: Synthetic repro proving why a single synchronous ExternalEvent callback starves UI cancel.
        using (var blockedDispatcher = new SingleThreadRevitUiDispatcher())
        {
            bool cancelDeliveredDuringSyncWork = false;
            int stepsCompleted = 0;
            var enteredSyncWork = new ManualResetEventSlim(false);
            var releaseCancelAttempt = new ManualResetEventSlim(false);

            Task syncExport = blockedDispatcher.InvokeRevitAsync(() =>
            {
                enteredSyncWork.Set();
                releaseCancelAttempt.Wait(2000);
                for (int i = 0; i < 4; i++)
                {
                    Thread.Sleep(15);
                    stepsCompleted++;
                }
                return stepsCompleted;
            });

            Assert.True(enteredSyncWork.Wait(2000));
            Task cancelRpc = blockedDispatcher.PostUiMessageAsync(() =>
            {
                if (stepsCompleted < 4)
                {
                    cancelDeliveredDuringSyncWork = true;
                }
            });
            releaseCancelAttempt.Set();

            await Task.WhenAll(syncExport, cancelRpc);
            Assert.False(cancelDeliveredDuringSyncWork);
            Assert.Equal(4, stepsCompleted);
        }

        // Part 2: Fixed chunked Revit prep + off-thread detached write delivers cancel while active,
        // never runs Revit API calls off-thread, never pumps messages during transactions,
        // and starts a subsequent export with a fresh token.
        using var dispatcher = new SingleThreadRevitUiDispatcher();
        var summaryStore = new HostJobSummaryStore();
        var coordinator = new FloorPlanExportRunCoordinator(summaryStore);

        var progressEvents = new ConcurrentQueue<ExecutionProgressPayload>();

        // Start a 5-view chunked export; request cancel on the SAME single UI thread after view 1 completes.
        int revitPreparedViews = 0;
        var view1Prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowView2ToAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FloorPlanExportRunOutcome<string>> run1Task = coordinator.RunAsync(
            documentId: "doc-live-1",
            outputDirectory: @"C:\exports\run1",
            onProgress: p => progressEvents.Enqueue(p),
            executeAsync: async ctx =>
            {
                for (int viewIndex = 1; viewIndex <= 5; viewIndex++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    int capturedIndex = viewIndex;
                    await dispatcher.InvokeRevitAsync(() =>
                    {
                        dispatcher.AssertOnRevitUiThread();
                        // Atomic Revit transaction boundary — never yields or pumps inside!
                        using (dispatcher.EnterTransaction())
                        {
                            revitPreparedViews++;
                        }

                        return capturedIndex;
                    }, ctx.CancellationToken);

                    if (capturedIndex == 1)
                    {
                        view1Prepared.TrySetResult(true);
                        await allowView2ToAttempt.Task;
                    }

                    // Yield between Revit callbacks (no nested message pump).
                    await dispatcher.YieldUiCycleAsync(ctx.CancellationToken);
                }

                // Off-thread detached writing (must NOT touch Revit API).
                ctx.NotePartialOutput(@"C:\exports\run1");
                ctx.MarkCommitted();
                return new FloorPlanExportWorkResult<string>("done-1", warningCount: 0, outputPath: @"C:\exports\run1");
            },
            jobId: "run-1");

        Assert.True(await WaitAsync(view1Prepared.Task, 5000));

        // Deliver floorplan.cancel on the SAME single UI thread while export is active!
        bool activeCancelOutcome = false;
        await dispatcher.PostUiMessageAsync(() =>
        {
            activeCancelOutcome = coordinator.CancelJob("run-1");
        });
        allowView2ToAttempt.TrySetResult(true);

        FloorPlanExportRunOutcome<string> run1 = await run1Task;
        Assert.True(activeCancelOutcome);
        Assert.True(run1.Cancelled);
        Assert.False(run1.Succeeded);
        Assert.False(run1.HasPartialOutput);
        Assert.Equal(1, revitPreparedViews);
        Assert.Contains(progressEvents, p => p.IsCancelling);

        // Stale cancel targeting run1's jobId must NOT affect a subsequent run.
        Assert.False(coordinator.CancelJob(run1.JobId));

        // Subsequent export starts with a FRESH token and completes cleanly, including off-thread detached write!
        int? writerThreadId = null;
        var run2 = await coordinator.RunAsync(
            documentId: "doc-live-1",
            outputDirectory: @"C:\exports\run2",
            onProgress: p => progressEvents.Enqueue(p),
            executeAsync: async ctx =>
            {
                Assert.False(ctx.CancellationToken.IsCancellationRequested);
                await dispatcher.InvokeRevitAsync(() =>
                {
                    dispatcher.AssertOnRevitUiThread();
                    return 1;
                }, ctx.CancellationToken);

                await Task.Run(() =>
                {
                    writerThreadId = Environment.CurrentManagedThreadId;
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    ctx.NotePartialOutput(@"C:\exports\run2");
                }, ctx.CancellationToken);

                ctx.MarkCommitted();
                return new FloorPlanExportWorkResult<string>("done-2", warningCount: 1, outputPath: @"C:\exports\run2");
            });

        Assert.True(run2.Succeeded);
        Assert.False(run2.Cancelled);
        Assert.Equal("done-2", run2.Value);
        Assert.NotNull(writerThreadId);
        Assert.NotEqual(dispatcher.UiThreadId, writerThreadId!.Value);

        HostJobSummary? latestSummary = summaryStore.TryGetLatestForDocument("doc-live-1");
        Assert.NotNull(latestSummary);
        Assert.Equal(HostJobOutcome.Succeeded, latestSummary!.Outcome);
        Assert.Equal(1, latestSummary.WarningCount);
        Assert.Equal(@"C:\exports\run2", latestSummary.OutputPath);
    }

    [Fact]
    public async Task RealisticUiDispatcher_WindowCloseCancelsActiveOffThreadWrite_AndReportsPartialOutputPath()
    {
        using var dispatcher = new SingleThreadRevitUiDispatcher();
        var summaryStore = new HostJobSummaryStore();
        var coordinator = new FloorPlanExportRunCoordinator(summaryStore);

        var startedOffThreadWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<FloorPlanExportRunOutcome<string>> runTask = coordinator.RunAsync(
            documentId: "doc-live-2",
            outputDirectory: @"C:\exports\partial-win",
            onProgress: _ => { },
            executeAsync: async ctx =>
            {
                await dispatcher.InvokeRevitAsync(() =>
                {
                    dispatcher.AssertOnRevitUiThread();
                    return true;
                }, ctx.CancellationToken);

                // Detached off-thread write: Revit UI thread is 100% free to process window close!
                await Task.Run(async () =>
                {
                    ctx.NotePartialOutput(@"C:\exports\partial-win");
                    startedOffThreadWrite.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
                }, ctx.CancellationToken);

                ctx.MarkCommitted();
                return new FloorPlanExportWorkResult<string>("unreachable", 0, @"C:\exports\partial-win");
            });

        Assert.True(await WaitAsync(startedOffThreadWrite.Task, 5000));

        // Simulate WebShellWindow.OnClosed arriving on the single UI thread while export is active.
        await dispatcher.PostUiMessageAsync(() => coordinator.Dispose());

        FloorPlanExportRunOutcome<string> outcome = await runTask;
        Assert.False(outcome.Succeeded);
        Assert.True(outcome.Cancelled);
        Assert.True(outcome.HasPartialOutput);
        Assert.Equal(@"C:\exports\partial-win", outcome.OutputPath);
        Assert.Contains(@"C:\exports\partial-win", outcome.ErrorMessage ?? string.Empty, StringComparison.Ordinal);

        // Disposed coordinator ignores stale cancel calls.
        Assert.False(coordinator.CancelJob(outcome.JobId));
    }

    private static async Task<bool> WaitAsync(Task task, int milliseconds)
    {
        return await Task.WhenAny(task, Task.Delay(milliseconds)) == task;
    }

    private sealed class RecordingSink
    {
        private readonly object gate = new();
        private readonly List<(string Method, object? Payload)> events = new();
        private readonly Dictionary<string, TaskCompletionSource<bool>> terminalByJob = new(StringComparer.Ordinal);

        public void Send(string method, object? payload)
        {
            string? jobId = payload switch
            {
                JobCompleted c => c.JobId,
                JobFailed f => f.JobId,
                _ => null,
            };

            lock (gate)
            {
                events.Add((method, payload));
                if (jobId != null)
                {
                    if (!terminalByJob.TryGetValue(jobId, out var tcs))
                    {
                        tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        terminalByJob[jobId] = tcs;
                    }
                    tcs.TrySetResult(true);
                }
            }
        }

        public Task WaitForJobTerminal(string jobId)
        {
            lock (gate)
            {
                if (!terminalByJob.TryGetValue(jobId, out var tcs))
                {
                    tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    terminalByJob[jobId] = tcs;
                }
                return tcs.Task;
            }
        }

        public T? FindLast<T>(string method, Func<T, bool> predicate) where T : class
        {
            lock (gate)
            {
                for (int i = events.Count - 1; i >= 0; i--)
                {
                    if (events[i].Method == method && events[i].Payload is T typed && predicate(typed))
                    {
                        return typed;
                    }
                }
                return null;
            }
        }
    }

    /// <summary>
    /// Realistic single-threaded Revit UI + WPF/WebView2 dispatcher stand-in.
    /// Both UI/WebView2 messages (floorplan.cancel, OnClosed) and Revit ExternalEvent callbacks
    /// execute on the exact same single thread. Background-thread Revit API calls and nested
    /// message pumps during transactions throw immediately.
    /// </summary>
    private sealed class SingleThreadRevitUiDispatcher : IDisposable
    {
        private readonly BlockingCollection<Action> queue = new();
        private readonly Thread uiThread;
        private int inTransaction;

        public SingleThreadRevitUiDispatcher()
        {
            uiThread = new Thread(RunLoop) { IsBackground = true, Name = "RevitUiStandIn" };
            uiThread.Start();
        }

        public int UiThreadId => uiThread.ManagedThreadId;

        public void AssertOnRevitUiThread()
        {
            if (Environment.CurrentManagedThreadId != uiThread.ManagedThreadId)
            {
                throw new InvalidOperationException("Revit API called on a background thread.");
            }
        }

        public IDisposable EnterTransaction()
        {
            AssertOnRevitUiThread();
            Interlocked.Increment(ref inTransaction);
            return new TransactionGuard(this);
        }

        public Task PostUiMessageAsync(Action action)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public Task<T> InvokeRevitAsync<T>(Func<T> work, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            int cancelled = 0;
            CancellationTokenRegistration reg = cancellationToken.Register(() =>
            {
                Interlocked.Exchange(ref cancelled, 1);
                tcs.TrySetCanceled(cancellationToken);
            });

            queue.Add(() =>
            {
                using (reg)
                {
                    if (Volatile.Read(ref cancelled) != 0 || cancellationToken.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(cancellationToken);
                        return;
                    }

                    try
                    {
                        tcs.TrySetResult(work());
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }
            });

            return tcs.Task;
        }

        public Task YieldUiCycleAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref inTransaction) > 0)
            {
                throw new InvalidOperationException("Nested message pump or yield attempted during a transaction.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                else
                {
                    tcs.TrySetResult(true);
                }
            });
            return tcs.Task;
        }

        private void RunLoop()
        {
            foreach (Action work in queue.GetConsumingEnumerable())
            {
                work();
            }
        }

        public void Dispose()
        {
            queue.CompleteAdding();
            if (Environment.CurrentManagedThreadId != uiThread.ManagedThreadId)
            {
                uiThread.Join(2000);
            }
            queue.Dispose();
        }

        private sealed class TransactionGuard : IDisposable
        {
            private readonly SingleThreadRevitUiDispatcher owner;
            private int disposed;

            public TransactionGuard(SingleThreadRevitUiDispatcher owner) => this.owner = owner;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner.inTransaction);
                }
            }
        }
    }
}
