using System;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.SharedUI.Shell;

public sealed class FloorPlanExportWorkResult<T>
{
    public FloorPlanExportWorkResult(T value, int warningCount = 0, string? outputPath = null, string? message = null)
    {
        Value = value;
        WarningCount = Math.Max(0, warningCount);
        OutputPath = string.IsNullOrWhiteSpace(outputPath) ? null : outputPath!.Trim();
        Message = string.IsNullOrWhiteSpace(message) ? null : message!.Trim();
    }

    public T Value { get; }

    public int WarningCount { get; }

    public string? OutputPath { get; }

    public string? Message { get; }
}

/// <summary>
/// Thrown by run work that refuses to start (invalid settings, audit not accepted). The run ends
/// without a job summary, because no export was attempted.
/// </summary>
public sealed class FloorPlanExportRejectedException : Exception
{
    public FloorPlanExportRejectedException(string message)
        : base(message)
    {
    }
}

public sealed class FloorPlanExportRunContext
{
    private readonly FloorPlanExportRunCoordinator.ActiveRun run;
    private readonly Action<ExecutionProgressPayload> reportProgress;

    internal FloorPlanExportRunContext(
        FloorPlanExportRunCoordinator.ActiveRun run,
        Action<ExecutionProgressPayload> reportProgress)
    {
        this.run = run;
        this.reportProgress = reportProgress;
    }

    public string JobId => run.JobId;

    public string DocumentId => run.DocumentId;

    public CancellationToken CancellationToken => run.Token;

    public void NotePartialOutput(string? outputPath) => run.NotePartialOutput(outputPath);

    public void MarkCommitted() => run.MarkCommitted();

    /// <summary>Commits a reversible save only if Cancel has not already won.</summary>
    public void CommitBaseline() => run.MarkCommitted(requireActive: true);

    public void ReportProgress(ExecutionProgressPayload progress) => reportProgress(progress);

    /// <summary>
    /// Binds the run to the live document its first Revit callback found. A run reserved for one
    /// document refuses to continue on another, so a model switch never exports the wrong model.
    /// </summary>
    public void BindDocument(string? documentId) => run.BindDocument(documentId);
}

public sealed class FloorPlanExportRunOutcome<T>
{
    public string JobId { get; init; } = string.Empty;

    public string DocumentId { get; init; } = string.Empty;

    public bool Succeeded { get; init; }

    public bool Cancelled { get; init; }

    public bool HasPartialOutput { get; init; }

    public string? OutputPath { get; init; }

    public string? ErrorMessage { get; init; }

    public T? Value { get; init; }
}

/// <summary>
/// Window-scoped lifetime and cancellation state machine for floor-plan export runs. A run is
/// reserved synchronously when <see cref="RunAsync{T}"/> is called, before its work queues any
/// Revit callback, so a cancel for its job id always finds it. Cancellation only ever targets a
/// job by id; it never discards preview edits. Progress is stamped with the job id. Late cancels
/// after commit keep the actual success, and cancelled or failed runs name their partial output.
/// </summary>
public sealed class FloorPlanExportRunCoordinator : IDisposable
{
    public const string FloorPlanJobType = "floorplan.export";

    private const int MaxClientJobIdLength = 64;

    private readonly object gate = new();
    private readonly HostJobSummaryStore? summaryStore;
    private ActiveRun? activeRun;
    private bool disposed;

    public FloorPlanExportRunCoordinator(HostJobSummaryStore? summaryStore = null)
    {
        this.summaryStore = summaryStore;
    }

    public bool HasActiveRun
    {
        get
        {
            lock (gate)
            {
                return activeRun != null;
            }
        }
    }

    public string? ActiveJobId
    {
        get
        {
            lock (gate)
            {
                return activeRun?.JobId;
            }
        }
    }

    public ActiveJobSnapshot? TryGetActiveJob(string? documentId = null)
    {
        lock (gate)
        {
            if (activeRun == null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(documentId) &&
                !string.Equals(activeRun.DocumentId, documentId!.Trim(), StringComparison.Ordinal))
            {
                return null;
            }

            return new ActiveJobSnapshot
            {
                JobId = activeRun.JobId,
                DocumentId = activeRun.DocumentId,
                JobType = FloorPlanJobType,
                State = activeRun.GetState(),
                IsCancelling = activeRun.IsCancelling,
                IsCommitted = activeRun.IsCommitted,
            };
        }
    }

    /// <summary>
    /// Reserves the run synchronously, then runs <paramref name="executeAsync"/> with a fresh
    /// cancellation token and records a bounded terminal summary. <paramref name="jobId"/> is the
    /// id the client will cancel with; a missing or malformed id gets a fresh one.
    /// <paramref name="documentId"/> may be empty when the live document is only known inside the
    /// first Revit callback, which then calls <see cref="FloorPlanExportRunContext.BindDocument"/>.
    /// </summary>
    public async Task<FloorPlanExportRunOutcome<T>> RunAsync<T>(
        string? documentId,
        string? outputDirectory,
        Action<ExecutionProgressPayload>? onProgress,
        Func<FloorPlanExportRunContext, Task<FloorPlanExportWorkResult<T>>> executeAsync,
        bool isJapanese = false,
        string? jobId = null)
    {
        if (executeAsync is null)
        {
            throw new ArgumentNullException(nameof(executeAsync));
        }

        string runJobId = NormalizeJobId(jobId);
        ActiveRun run;

        lock (gate)
        {
            if (disposed)
            {
                return new FloorPlanExportRunOutcome<T>
                {
                    JobId = runJobId,
                    DocumentId = documentId?.Trim() ?? string.Empty,
                    Cancelled = true,
                    ErrorMessage = BuildCancelledMessage(hasPartialOutput: false, outputPath: null, isJapanese: isJapanese),
                };
            }

            if (activeRun != null)
            {
                return new FloorPlanExportRunOutcome<T>
                {
                    JobId = runJobId,
                    DocumentId = documentId?.Trim() ?? string.Empty,
                    ErrorMessage = isJapanese
                        ? "別のエクスポートがすでに実行中です。"
                        : "An export is already running.",
                };
            }

            run = new ActiveRun(runJobId, documentId, outputDirectory, isJapanese, onProgress);
            activeRun = run;
        }

        var context = new FloorPlanExportRunContext(run, payload => Forward(run, payload));

        try
        {
            FloorPlanExportWorkResult<T> workResult = await executeAsync(context).ConfigureAwait(false);
            run.MarkCommitted();

            string? finalOutputPath = workResult.OutputPath ?? run.PartialOutputPath ?? outputDirectory;
            RecordSummary(run, HostJobOutcome.Succeeded, workResult.WarningCount, finalOutputPath, hasPartialOutput: false, workResult.Message);

            return new FloorPlanExportRunOutcome<T>
            {
                JobId = runJobId,
                DocumentId = run.DocumentId,
                Succeeded = true,
                OutputPath = finalOutputPath,
                Value = workResult.Value,
            };
        }
        catch (FloorPlanExportRejectedException rejected)
        {
            return new FloorPlanExportRunOutcome<T>
            {
                JobId = runJobId,
                DocumentId = run.DocumentId,
                ErrorMessage = rejected.Message,
            };
        }
        catch (OperationCanceledException)
        {
            bool hasPartial = run.HasPartialOutput;
            string? inspectPath = hasPartial ? run.PartialOutputPath : null;
            string message = BuildCancelledMessage(hasPartial, inspectPath, isJapanese);
            RecordSummary(run, HostJobOutcome.Cancelled, 0, inspectPath, hasPartial, message);

            return new FloorPlanExportRunOutcome<T>
            {
                JobId = runJobId,
                DocumentId = run.DocumentId,
                Cancelled = true,
                HasPartialOutput = hasPartial,
                OutputPath = inspectPath,
                ErrorMessage = message,
            };
        }
        catch (Exception ex)
        {
            bool hasPartial = run.HasPartialOutput;
            string? inspectPath = hasPartial ? run.PartialOutputPath : null;
            RecordSummary(run, HostJobOutcome.Failed, 0, inspectPath, hasPartial, ex.Message);

            return new FloorPlanExportRunOutcome<T>
            {
                JobId = runJobId,
                DocumentId = run.DocumentId,
                HasPartialOutput = hasPartial,
                OutputPath = inspectPath,
                ErrorMessage = ex.Message,
            };
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(activeRun, run))
                {
                    activeRun = null;
                }
            }

            run.Dispose();
        }
    }

    /// <summary>
    /// Requests cancellation of the active run with this job id. Returns false for an empty,
    /// stale or unknown id, after commit, and after dispose. Never touches preview edits.
    /// </summary>
    public bool CancelJob(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        ActiveRun? target;
        lock (gate)
        {
            target = activeRun;
            if (disposed ||
                target == null ||
                !string.Equals(target.JobId, jobId!.Trim(), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return RequestCancel(target);
    }

    public bool CancelForDocument(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return false;
        }

        ActiveRun? target;
        lock (gate)
        {
            target = activeRun;
            if (target == null ||
                !string.Equals(target.DocumentId, documentId!.Trim(), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return RequestCancel(target);
    }

    public void Dispose()
    {
        ActiveRun? runToCancel;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            runToCancel = activeRun;
        }

        runToCancel?.TryRequestCancel();
    }

    public static string BuildCancelledMessage(bool hasPartialOutput, string? outputPath, bool isJapanese)
    {
        if (hasPartialOutput && !string.IsNullOrWhiteSpace(outputPath))
        {
            return isJapanese
                ? $"エクスポートが完了前にキャンセルされました。一部の出力が書き込まれており、自動的には取り消されていません。出力先を確認してください: {outputPath}"
                : $"Export was cancelled before completion. Partial output was written and was not rolled back. Inspect: {outputPath}";
        }

        if (hasPartialOutput)
        {
            return isJapanese
                ? "エクスポートが完了前にキャンセルされました。出力フォルダーに一部の出力が残っている可能性があります。自動的には取り消されていません。"
                : "Export was cancelled before completion. Partial output may remain in the output folder and was not rolled back.";
        }

        return isJapanese
            ? "出力ファイルが書き込まれる前にエクスポートがキャンセルされました。"
            : "Export was cancelled before output files were written.";
    }

    private static string NormalizeJobId(string? jobId)
    {
        string trimmed = jobId?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxClientJobIdLength)
        {
            return Guid.NewGuid().ToString("N");
        }

        foreach (char c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_'))
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        return trimmed;
    }

    private bool RequestCancel(ActiveRun run)
    {
        if (!run.TryRequestCancel())
        {
            return false;
        }

        ExecutionProgressPayload? previous = run.LastProgress;
        Forward(run, new ExecutionProgressPayload
        {
            StatusText = run.IsJapanese ? "エクスポートをキャンセル中..." : "Cancelling export...",
            CompletedSteps = previous?.CompletedSteps ?? 0,
            TotalSteps = Math.Max(1, previous?.TotalSteps ?? 1),
            IsCancelling = true,
            StartedAtUtc = !string.IsNullOrWhiteSpace(previous?.StartedAtUtc)
                ? previous!.StartedAtUtc
                : DateTimeOffset.UtcNow.ToString("O"),
        });
        return true;
    }

    private void Forward(ActiveRun run, ExecutionProgressPayload? payload)
    {
        if (payload is null)
        {
            return;
        }

        lock (gate)
        {
            if (!ReferenceEquals(activeRun, run))
            {
                return;
            }

            payload.JobId = run.JobId;
            if (run.IsCancelling)
            {
                payload.IsCancelling = true;
            }

            run.LastProgress = payload;
        }

        try
        {
            run.OnProgress?.Invoke(payload);
        }
        catch
        {
            // Progress delivery must never fail the export.
        }
    }

    private void RecordSummary(
        ActiveRun run,
        HostJobOutcome outcome,
        int warningCount,
        string? outputPath,
        bool hasPartialOutput,
        string? message)
    {
        summaryStore?.Record(new HostJobSummary
        {
            JobId = run.JobId,
            JobType = FloorPlanJobType,
            DocumentId = run.DocumentId,
            Outcome = outcome,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            WarningCount = warningCount,
            OutputPath = outputPath,
            HasPartialOutput = hasPartialOutput,
            Message = message,
        });
    }

    internal sealed class ActiveRun
    {
        private readonly object runGate = new();
        private readonly CancellationTokenSource cts = new();
        private string documentId;
        private bool cancelling;
        private bool committed;
        private bool disposed;
        private bool hasPartialOutput;
        private string? partialOutputPath;

        public ActiveRun(
            string jobId,
            string? documentId,
            string? defaultOutputDirectory,
            bool isJapanese,
            Action<ExecutionProgressPayload>? onProgress)
        {
            JobId = jobId;
            this.documentId = documentId?.Trim() ?? string.Empty;
            partialOutputPath = string.IsNullOrWhiteSpace(defaultOutputDirectory) ? null : defaultOutputDirectory!.Trim();
            IsJapanese = isJapanese;
            OnProgress = onProgress;
        }

        public string JobId { get; }

        public bool IsJapanese { get; }

        public Action<ExecutionProgressPayload>? OnProgress { get; }

        public ExecutionProgressPayload? LastProgress { get; set; }

        public CancellationToken Token => cts.Token;

        public string DocumentId
        {
            get
            {
                lock (runGate)
                {
                    return documentId;
                }
            }
        }

        public bool IsCancelling
        {
            get
            {
                lock (runGate)
                {
                    return cancelling;
                }
            }
        }

        public bool IsCommitted
        {
            get
            {
                lock (runGate)
                {
                    return committed;
                }
            }
        }

        public bool HasPartialOutput
        {
            get
            {
                lock (runGate)
                {
                    return hasPartialOutput;
                }
            }
        }

        public string? PartialOutputPath
        {
            get
            {
                lock (runGate)
                {
                    return partialOutputPath;
                }
            }
        }

        public JobLifecycleState GetState()
        {
            lock (runGate)
            {
                if (committed) return JobLifecycleState.Committed;
                if (cancelling) return JobLifecycleState.Cancelling;
                return JobLifecycleState.Running;
            }
        }

        public void BindDocument(string? liveDocumentId)
        {
            string live = liveDocumentId?.Trim() ?? string.Empty;
            if (live.Length == 0)
            {
                return;
            }

            lock (runGate)
            {
                if (documentId.Length == 0)
                {
                    documentId = live;
                    return;
                }

                if (!string.Equals(documentId, live, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(IsJapanese
                        ? "エクスポートを開始した後にアクティブなモデルが変わりました。モデルを戻してからもう一度エクスポートしてください。"
                        : "The active model changed after the export was started. Switch back to that model and export again.");
                }
            }
        }

        public void NotePartialOutput(string? outputPath)
        {
            lock (runGate)
            {
                hasPartialOutput = true;
                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    partialOutputPath = outputPath!.Trim();
                }
            }
        }

        public void MarkCommitted(bool requireActive = false)
        {
            lock (runGate)
            {
                if (requireActive)
                {
                    cts.Token.ThrowIfCancellationRequested();
                }

                committed = true;
            }
        }

        public bool TryRequestCancel()
        {
            lock (runGate)
            {
                if (disposed || committed)
                {
                    return false;
                }

                cancelling = true;
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (runGate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                cts.Dispose();
            }
        }
    }
}
