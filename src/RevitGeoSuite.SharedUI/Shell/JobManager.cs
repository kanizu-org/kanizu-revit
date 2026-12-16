using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.SharedUI.Shell;

public enum JobLifecycleState
{
    Queued,
    Running,
    Cancelling,
    Committed,
    Succeeded,
    Cancelled,
    Failed,
}

public sealed class ActiveJobSnapshot
{
    public string JobId { get; init; } = string.Empty;

    public string DocumentId { get; init; } = string.Empty;

    public string JobType { get; init; } = string.Empty;

    public JobLifecycleState State { get; init; }

    public bool IsCancelling { get; init; }

    public bool IsCommitted { get; init; }
}

public sealed class JobResultSummaryInfo
{
    public int WarningCount { get; init; }

    public string? OutputPath { get; init; }

    public string? Message { get; init; }
}

public sealed class JobStartOptions
{
    public string DocumentId { get; init; } = string.Empty;

    public string JobType { get; init; } = string.Empty;

    public Func<object?, JobResultSummaryInfo>? SummarizeResult { get; init; }
}

public sealed class JobExecutionContext
{
    private readonly Action<string> bindDocument;
    private readonly Action markCommitted;
    private readonly Func<bool> tryCommit;
    private readonly Action<string?> notePartialOutput;
    private readonly Func<string> getDocumentId;

    internal JobExecutionContext(
        string jobId,
        CancellationToken cancellationToken,
        IProgress<JobProgress> progress,
        Func<string> getDocumentId,
        Action<string> bindDocument,
        Action markCommitted,
        Func<bool> tryCommit,
        Action<string?> notePartialOutput)
    {
        JobId = jobId;
        CancellationToken = cancellationToken;
        Progress = progress;
        this.getDocumentId = getDocumentId;
        this.bindDocument = bindDocument;
        this.markCommitted = markCommitted;
        this.tryCommit = tryCommit;
        this.notePartialOutput = notePartialOutput;
    }

    public string JobId { get; }

    public string DocumentId => getDocumentId();

    public CancellationToken CancellationToken { get; }

    public IProgress<JobProgress> Progress { get; }

    /// <summary>Associates the running job with the live Revit document identity token once resolved.</summary>
    public void BindDocument(string? documentId)
    {
        if (!string.IsNullOrWhiteSpace(documentId))
        {
            bindDocument(documentId!.Trim());
        }
    }

    /// <summary>Marks the job as past commit so late cancellations never turn actual success into cancelled.</summary>
    public void MarkCommitted() => markCommitted();

    /// <summary>
    /// Crosses the commit boundary before the first durable write. False when a cancel was accepted first: the job must
    /// then end cancelled without writing. True refuses every later cancel, so the job ends with its result.
    /// </summary>
    public bool TryCommit() => tryCommit();

    /// <summary>Records that partial output was written so cancellation explains which path to inspect.</summary>
    public void NotePartialOutput(string? outputPath) => notePartialOutput(outputPath);
}

/// <summary>
/// Runs cancellable long-running work and streams a standard job protocol to the web layer:
/// a <see cref="JobStarted"/> reply, then <c>job.progress</c> events, terminating in
/// <c>job.completed</c> or <c>job.failed</c>. Revit-agnostic — Revit work is marshalled by the
/// job body itself (e.g. via RevitContext). One <see cref="JobCancelHandler"/> handles
/// <c>job.cancel</c>.
/// </summary>
public sealed class JobManager
{
    private readonly Action<string, object?> sendEvent;
    private readonly HostJobSummaryStore? summaryStore;
    private readonly Func<Func<Task>, Task> scheduleWork;
    private readonly ConcurrentDictionary<string, JobEntry> jobs = new(StringComparer.Ordinal);

    /// <param name="sendEvent">Sink for job events — typically <c>WebRpcBridge.SendEvent</c>.</param>
    /// <param name="summaryStore">Optional application-level bounded store for terminal job summaries.</param>
    public JobManager(Action<string, object?> sendEvent, HostJobSummaryStore? summaryStore = null)
        : this(sendEvent, summaryStore, work => Task.Run(work))
    {
    }

    /// <param name="scheduleWork">Queues a job body; the thread pool in production, a manual queue in tests.</param>
    internal JobManager(Action<string, object?> sendEvent, HostJobSummaryStore? summaryStore, Func<Func<Task>, Task> scheduleWork)
    {
        this.sendEvent = sendEvent ?? throw new ArgumentNullException(nameof(sendEvent));
        this.summaryStore = summaryStore;
        this.scheduleWork = scheduleWork ?? throw new ArgumentNullException(nameof(scheduleWork));
    }

    /// <summary>
    /// Starts <paramref name="work"/> and returns its job id immediately. Progress reported through
    /// the supplied <see cref="IProgress{T}"/> is forwarded as <c>job.progress</c>; the result/error
    /// is forwarded as <c>job.completed</c>/<c>job.failed</c>.
    /// </summary>
    public string Start(Func<CancellationToken, IProgress<JobProgress>, Task<object?>> work)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        return Start(new JobStartOptions(), ctx => work(ctx.CancellationToken, ctx.Progress));
    }

    /// <summary>
    /// Starts document-scoped cancellable work with honest lifecycle tracking and terminal summary recording.
    /// </summary>
    public string Start(
        JobStartOptions options,
        Func<JobExecutionContext, Task<object?>> work)
    {
        return Start(options, work, onFinished: null);
    }

    /// <summary>
    /// Starts work that holds <paramref name="slot"/> for its whole lifetime. Returns null when the
    /// slot is taken. The slot is released exactly once when the job ends, including a job that was
    /// cancelled while queued and never ran its body.
    /// </summary>
    public string? StartExclusive(
        ExclusiveJobSlot slot,
        JobStartOptions options,
        Func<JobExecutionContext, Task<object?>> work)
    {
        if (slot == null) throw new ArgumentNullException(nameof(slot));

        ExclusiveJobSlot.Lease? lease = slot.TryAcquire();
        if (lease == null)
        {
            return null;
        }

        try
        {
            return Start(options, work, lease.Release);
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    private string Start(
        JobStartOptions options,
        Func<JobExecutionContext, Task<object?>> work,
        Action? onFinished)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        if (work == null) throw new ArgumentNullException(nameof(work));

        string jobId = Guid.NewGuid().ToString("N");
        var entry = new JobEntry(jobId, options.DocumentId, options.JobType);
        jobs[jobId] = entry;

        // Capture the calling (UI) SynchronizationContext so every CoreWebView2 post happens on the
        // UI thread, even though the work runs on the thread pool.
        SynchronizationContext? sync = SynchronizationContext.Current;
        void Send(string method, object payload)
        {
            void TrySend()
            {
                try { sendEvent(method, payload); }
                catch { }
            }

            if (sync != null)
            {
                // The callback runs on Revit's WPF dispatcher thread. If sendEvent throws
                // (e.g. PostWebMessageAsJson raises a COMException when WebView2 is in an
                // error state, or serialization fails), the exception propagates uncaught
                // through Dispatcher.BeginInvoke and triggers Revit's unhandled-exception
                // dialog ("A managed exception was thrown by Revit or by one of its external
                // applications"). Swallow here; the UI tab for this job is already gone or
                // broken anyway.
                sync.Post(_ =>
                {
                    TrySend();
                }, null);
            }
            else
            {
                TrySend();
            }
        }

        var progress = new Progress<JobProgress>(p =>
        {
            if (p == null) return;
            p.JobId = jobId;
            Send("job.progress", p);
        });

        var context = new JobExecutionContext(
            jobId,
            entry.Token,
            progress,
            () => entry.DocumentId,
            entry.BindDocument,
            entry.MarkCommitted,
            entry.TryCommit,
            entry.NotePartialOutput);

        _ = scheduleWork(async () =>
        {
            try
            {
                // Guard queued jobs: if cancelled before starting, never invoke work.
                if (!entry.TryEnterRunning())
                {
                    string cancelledBeforeStart = "Cancelled before starting.";
                    entry.MarkTerminal(JobLifecycleState.Cancelled);
                    RecordSummary(entry, HostJobOutcome.Cancelled, 0, null, hasPartialOutput: false, cancelledBeforeStart);
                    Send("job.failed", new JobFailed { JobId = jobId, Error = cancelledBeforeStart, Cancelled = true });
                    return;
                }

                object? result = await work(context).ConfigureAwait(false);
                entry.MarkCommitted();
                entry.MarkTerminal(JobLifecycleState.Succeeded);

                JobResultSummaryInfo? info = null;
                try
                {
                    info = options.SummarizeResult?.Invoke(result);
                }
                catch
                {
                    // Summary extraction is best-effort and must never turn a completed job into a failure.
                }

                RecordSummary(
                    entry,
                    HostJobOutcome.Succeeded,
                    info?.WarningCount ?? 0,
                    info?.OutputPath ?? entry.PartialOutputPath,
                    hasPartialOutput: false,
                    info?.Message);
                Send("job.completed", new JobCompleted { JobId = jobId, Result = result });
            }
            catch (OperationCanceledException)
            {
                entry.MarkTerminal(JobLifecycleState.Cancelled);
                bool hasPartial = entry.HasPartialOutput;
                string? inspectPath = hasPartial ? entry.PartialOutputPath : null;
                string message = hasPartial && !string.IsNullOrWhiteSpace(inspectPath)
                    ? $"Cancelled before completion. Partial output was written and was not rolled back. Inspect: {inspectPath}"
                    : hasPartial
                        ? "Cancelled before completion. Partial output may remain and was not rolled back."
                        : "Cancelled";

                RecordSummary(entry, HostJobOutcome.Cancelled, 0, inspectPath, hasPartial, message);
                Send("job.failed", new JobFailed { JobId = jobId, Error = message, Cancelled = true });
            }
            catch (Exception ex)
            {
                entry.MarkTerminal(JobLifecycleState.Failed);
                bool hasPartial = entry.HasPartialOutput;
                string? inspectPath = hasPartial ? entry.PartialOutputPath : null;
                RecordSummary(entry, HostJobOutcome.Failed, 0, inspectPath, hasPartial, ex.Message);
                Send("job.failed", new JobFailed { JobId = jobId, Code = (ex as RpcFailureException)?.Code, Error = ex.Message });
            }
            finally
            {
                if (jobs.TryRemove(jobId, out var removed))
                {
                    removed.Dispose();
                }

                try { onFinished?.Invoke(); }
                catch { }
            }
        });

        return jobId;
    }

    /// <summary>
    /// Requests cancellation of a running or queued job. Returns false if the job is unknown,
    /// already committed/finished, or belongs to a different document than <paramref name="expectedDocumentId"/>.
    /// </summary>
    public bool Cancel(string? jobId, string? expectedDocumentId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId) || !jobs.TryGetValue(jobId!.Trim(), out var entry))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedDocumentId) &&
            !string.Equals(entry.DocumentId, expectedDocumentId!.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        return entry.TryCancel();
    }

    /// <summary>Requests cancellation of all active jobs scoped to <paramref name="documentId"/>.</summary>
    public int CancelForDocument(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return 0;
        }

        string normalized = documentId!.Trim();
        int cancelled = 0;
        foreach (var pair in jobs)
        {
            if (string.Equals(pair.Value.DocumentId, normalized, StringComparison.Ordinal) &&
                pair.Value.TryCancel())
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    /// <summary>Requests cancellation of all running jobs (for example when the shell window closes).</summary>
    public int CancelAll()
    {
        int cancelled = 0;
        foreach (var pair in jobs)
        {
            if (pair.Value.TryCancel())
            {
                cancelled++;
            }
        }
        return cancelled;
    }

    /// <summary>Returns a detached snapshot of an active job (optionally filtered by live document id).</summary>
    public ActiveJobSnapshot? TryGetActiveJob(string? documentId = null)
    {
        string? normalized = string.IsNullOrWhiteSpace(documentId) ? null : documentId!.Trim();
        foreach (var pair in jobs)
        {
            ActiveJobSnapshot? snapshot = pair.Value.TrySnapshot();
            if (snapshot == null)
            {
                continue;
            }

            if (normalized == null || string.Equals(snapshot.DocumentId, normalized, StringComparison.Ordinal))
            {
                return snapshot;
            }
        }

        return null;
    }

    private void RecordSummary(
        JobEntry entry,
        HostJobOutcome outcome,
        int warningCount,
        string? outputPath,
        bool hasPartialOutput,
        string? message)
    {
        summaryStore?.Record(new HostJobSummary
        {
            JobId = entry.JobId,
            JobType = entry.JobType,
            DocumentId = entry.DocumentId,
            Outcome = outcome,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            WarningCount = warningCount,
            OutputPath = outputPath,
            HasPartialOutput = hasPartialOutput,
            Message = message,
        });
    }

    private sealed class JobEntry
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cts = new();
        private string documentId;
        private JobLifecycleState state = JobLifecycleState.Queued;
        private bool committed;
        private bool hasPartialOutput;
        private string? partialOutputPath;
        private bool disposed;

        public JobEntry(string jobId, string? documentId, string? jobType)
        {
            JobId = jobId;
            this.documentId = documentId?.Trim() ?? string.Empty;
            JobType = jobType?.Trim() ?? string.Empty;
        }

        public string JobId { get; }

        public string JobType { get; }

        public string DocumentId
        {
            get
            {
                lock (gate)
                {
                    return documentId;
                }
            }
        }

        public bool HasPartialOutput
        {
            get
            {
                lock (gate)
                {
                    return hasPartialOutput;
                }
            }
        }

        public string? PartialOutputPath
        {
            get
            {
                lock (gate)
                {
                    return partialOutputPath;
                }
            }
        }

        public CancellationToken Token => cts.Token;

        public void BindDocument(string newDocumentId)
        {
            lock (gate)
            {
                if (!string.IsNullOrWhiteSpace(newDocumentId))
                {
                    documentId = newDocumentId.Trim();
                }
            }
        }

        public bool TryEnterRunning()
        {
            lock (gate)
            {
                if (disposed || state == JobLifecycleState.Cancelling || cts.IsCancellationRequested)
                {
                    return false;
                }

                state = JobLifecycleState.Running;
                return true;
            }
        }

        public void MarkCommitted()
        {
            lock (gate)
            {
                committed = true;
                if (state == JobLifecycleState.Running || state == JobLifecycleState.Cancelling)
                {
                    state = JobLifecycleState.Committed;
                }
            }
        }

        public bool TryCommit()
        {
            lock (gate)
            {
                if (disposed || state == JobLifecycleState.Cancelling || cts.IsCancellationRequested)
                {
                    return false;
                }

                committed = true;
                if (state == JobLifecycleState.Running)
                {
                    state = JobLifecycleState.Committed;
                }

                return true;
            }
        }

        public void NotePartialOutput(string? outputPath)
        {
            lock (gate)
            {
                hasPartialOutput = true;
                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    partialOutputPath = outputPath!.Trim();
                }
            }
        }

        public void MarkTerminal(JobLifecycleState terminalState)
        {
            lock (gate)
            {
                state = terminalState;
            }
        }

        public ActiveJobSnapshot? TrySnapshot()
        {
            lock (gate)
            {
                if (disposed ||
                    state == JobLifecycleState.Succeeded ||
                    state == JobLifecycleState.Cancelled ||
                    state == JobLifecycleState.Failed)
                {
                    return null;
                }

                return new ActiveJobSnapshot
                {
                    JobId = JobId,
                    DocumentId = documentId,
                    JobType = JobType,
                    State = state,
                    IsCancelling = state == JobLifecycleState.Cancelling,
                    IsCommitted = committed,
                };
            }
        }

        public bool TryCancel()
        {
            lock (gate)
            {
                if (disposed || committed ||
                    state == JobLifecycleState.Succeeded ||
                    state == JobLifecycleState.Cancelled ||
                    state == JobLifecycleState.Failed)
                {
                    return false;
                }

                state = JobLifecycleState.Cancelling;
                try
                {
                    if (!cts.IsCancellationRequested)
                    {
                        cts.Cancel();
                    }

                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                cts.Dispose();
            }
        }
    }
}

/// <summary>
/// One-at-a-time gate for jobs such as station sends. Each acquisition hands out its own lease;
/// releasing a lease frees the slot only while that lease still holds it, and only once.
/// </summary>
public sealed class ExclusiveJobSlot
{
    private Lease? holder;

    public Lease? TryAcquire()
    {
        var lease = new Lease(this);
        return Interlocked.CompareExchange(ref holder, lease, null) == null ? lease : null;
    }

    public bool IsHeld => Volatile.Read(ref holder) != null;

    public sealed class Lease
    {
        private readonly ExclusiveJobSlot slot;

        internal Lease(ExclusiveJobSlot slot)
        {
            this.slot = slot;
        }

        public void Release()
        {
            Interlocked.CompareExchange(ref slot.holder, null, this);
        }
    }
}

/// <summary>Handles the <c>job.cancel</c> RPC by cancelling the matching job.</summary>
public sealed class JobCancelHandler : IRpcHandler
{
    private readonly JobManager jobs;

    public JobCancelHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "job.cancel";

    public Task<object?> HandleAsync(object? payload)
    {
        JObject? obj = payload as JObject;
        string? jobId = obj?.Value<string>("jobId");
        string? documentId = obj?.Value<string>("documentId");
        bool cancelled = jobs.Cancel(jobId, documentId);
        return Task.FromResult<object?>(new JobCancelResponse { Cancelled = cancelled });
    }
}
