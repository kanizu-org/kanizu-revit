using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using Xunit;

namespace RevitGeoSuite.SharedUI.Tests;

public class JobManagerTests
{
    [Fact]
    public async Task Start_EmitsCompletedWithResult()
    {
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send);

        string jobId = manager.Start((ct, progress) => Task.FromResult<object?>(new { value = 42 }));

        Assert.True(await WaitAsync(sink.Terminal, 5000), "Job did not complete in time.");
        var completed = Assert.IsType<JobCompleted>(LastPayload(sink, "job.completed"));
        Assert.Equal(jobId, completed.JobId);
        Assert.NotNull(completed.Result);
    }

    [Fact]
    public async Task Start_ForwardsProgress()
    {
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send);

        string jobId = manager.Start((ct, progress) =>
        {
            progress.Report(new JobProgress { Percent = 50, Message = "half" });
            return Task.FromResult<object?>(null);
        });

        Assert.True(await WaitAsync(Task.WhenAll(sink.Progress, sink.Terminal), 5000));
        JobProgress? progressEvent = FindPayload<JobProgress>(sink, "job.progress");
        Assert.NotNull(progressEvent);
        Assert.Equal(jobId, progressEvent!.JobId);
        Assert.Equal(50, progressEvent.Percent);
    }

    [Fact]
    public async Task Start_EmitsFailed_WhenWorkThrows()
    {
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send);

        manager.Start((ct, progress) => throw new InvalidOperationException("boom"));

        Assert.True(await WaitAsync(sink.Terminal, 5000));
        var failed = Assert.IsType<JobFailed>(LastPayload(sink, "job.failed"));
        Assert.False(failed.Cancelled);
        Assert.Contains("boom", failed.Error);
        Assert.Null(failed.Code);
    }

    [Fact]
    public async Task Start_PreservesRpcFailureCode()
    {
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send);
        manager.Start((ct, progress) => throw new RpcFailureException("NEW_PROJECT_STALE", "Changed"));

        Assert.True(await WaitAsync(sink.Terminal, 5000));
        var failed = Assert.IsType<JobFailed>(LastPayload(sink, "job.failed"));
        Assert.False(failed.Cancelled);
        Assert.Equal("NEW_PROJECT_STALE", failed.Code);
        Assert.Equal("Changed", failed.Error);
    }

    [Fact]
    public async Task Cancel_EmitsFailedWithCancelledFlag()
    {
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send);

        string jobId = manager.Start(async (ct, progress) =>
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return null;
        });

        Assert.True(manager.Cancel(jobId));

        Assert.True(await WaitAsync(sink.Terminal, 5000));
        var failed = Assert.IsType<JobFailed>(LastPayload(sink, "job.failed"));
        Assert.True(failed.Cancelled);
        Assert.Null(failed.Code);
    }

    [Fact]
    public void Cancel_ReturnsFalse_ForUnknownJob()
    {
        var manager = new JobManager((_, __) => { });
        Assert.False(manager.Cancel("does-not-exist"));
    }

    [Fact]
    public async Task CancelAll_CancelsAllRunningJobs()
    {
        var sink = new RecordingSink();
        var manager = new JobManager(sink.Send);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        manager.Start(async (ct, _) =>
        {
            started.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return null;
        });

        Assert.True(await WaitAsync(started.Task, 5000));
        int count = manager.CancelAll();

        Assert.Equal(1, count);
        Assert.True(await WaitAsync(sink.Terminal, 5000));
        var failed = Assert.IsType<JobFailed>(LastPayload(sink, "job.failed"));
        Assert.True(failed.Cancelled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exclusive_job_holds_lease_through_commit_or_rollback(bool cancelFirst)
    {
        var sink = new RecordingSink();
        Func<Task>? dispatch = null;
        var manager = new JobManager(sink.Send, null, run => { dispatch = run; return Task.CompletedTask; });
        var slot = new ExclusiveJobSlot();
        bool committed = false;
        string? id = null;
        id = manager.StartExclusive(slot, new JobStartOptions(), ctx =>
        {
            if (cancelFirst) manager.Cancel(id!);
            committed = ctx.TryCommit();
            if (!cancelFirst) manager.Cancel(id!);
            Assert.True(slot.IsHeld);
            if (!committed) throw new OperationCanceledException(ctx.CancellationToken);
            return Task.FromResult<object?>("committed");
        });
        await dispatch!();
        Assert.False(slot.IsHeld);
        Assert.True(await WaitAsync(sink.Terminal, 5000));
        Assert.Equal(!cancelFirst, committed);
        if (cancelFirst) Assert.True(Assert.IsType<JobFailed>(LastPayload(sink, "job.failed")).Cancelled);
        else Assert.Equal("committed", Assert.IsType<JobCompleted>(LastPayload(sink, "job.completed")).Result);
    }

    [Fact]
    public async Task Cancel_DoesNotThrow_WhenRacingWithJobCompletion()
    {
        const int count = 50;
        var sink = new RecordingSink(count);
        var manager = new JobManager(sink.Send);

        for (int i = 0; i < count; i++)
        {
            string id = manager.Start(async (ct, _) =>
            {
                await Task.Yield();
                return i;
            });

            _ = manager.Cancel(id);
            _ = manager.Cancel(id);
        }

        Assert.True(await WaitAsync(sink.Terminal, 5000));
    }

    private static async Task<bool> WaitAsync(Task task, int milliseconds)
    {
        return await Task.WhenAny(task, Task.Delay(milliseconds)).ConfigureAwait(false) == task;
    }

    private static object? LastPayload(RecordingSink sink, string method)
    {
        IReadOnlyList<(string Method, object? Payload)> events = sink.Snapshot();
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Method == method) return events[i].Payload;
        }
        return null;
    }

    private static T? FindPayload<T>(RecordingSink sink, string method) where T : class
    {
        foreach (var (eventMethod, payload) in sink.Snapshot())
        {
            if (eventMethod == method && payload is T typed) return typed;
        }
        return null;
    }

    private sealed class RecordingSink(int expectedTerminals = 1)
    {
        private readonly object gate = new();
        private readonly List<(string Method, object? Payload)> events = new();
        private readonly TaskCompletionSource<bool> terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<bool> progress = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Terminal => terminal.Task;
        public Task Progress => progress.Task;

        public void Send(string method, object? payload)
        {
            lock (gate)
            {
                events.Add((method, payload));
                if (method == "job.progress") progress.TrySetResult(true);
                if ((method is "job.completed" or "job.failed") && --expectedTerminals == 0) terminal.TrySetResult(true);
            }
        }

        public IReadOnlyList<(string Method, object? Payload)> Snapshot()
        {
            lock (gate) { return events.ToArray(); }
        }
    }
}
