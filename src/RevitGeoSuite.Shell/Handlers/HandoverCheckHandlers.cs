using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Commands;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// <c>handover.check.run</c>: the Contractor Handover Check as a host job on Check. Bound to the document and revision
/// the page shows; one check at a time. Revit runs the check in one turn, so a cancel lands before the check starts
/// or after it ends. The job then commits before it writes the receipt: a cancel accepted before that writes and
/// keeps nothing, and a cancel after it is refused.
/// </summary>
public sealed class HandoverCheckRunHandler : IRpcHandler
{
    public const string StaleCode = "HANDOVER_CHECK_STALE";
    public const string BusyCode = "HANDOVER_CHECK_BUSY";

    private static readonly ExclusiveJobSlot Slot = new();
    private readonly JobManager jobs;

    public HandoverCheckRunHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "handover.check.run";

    public async Task<object?> HandleAsync(object? payload)
    {
        HandoverCheckRunRequest request = CesiumExportSupport.ReadPayload<HandoverCheckRunRequest>(payload);
        // Refused before any work when the page shows another model or an older revision. The await comes back to the
        // UI thread on purpose: JobManager captures its context for the job events.
        await RevitContext.Instance.InvokeWithDocumentAsync(document => EnsureBound(document, request));

        string? jobId = jobs.StartExclusive(
            Slot,
            new JobStartOptions
            {
                DocumentId = request.DocumentId,
                JobType = "handover.check",
                SummarizeResult = result => result is HandoverCheckReport report
                    ? new JobResultSummaryInfo
                    {
                        WarningCount = report.Rules.Count(rule => rule.Status == "warn" && !rule.Waived),
                        OutputPath = report.ReceiptHtmlPath,
                        Message = string.Format(CultureInfo.CurrentCulture, Text("Handover.Outcome"), Text(VerdictKey(report.Verdict))),
                    }
                    : new JobResultSummaryInfo(),
            },
            ctx => RunAsync(request, ctx));
        if (jobId == null)
        {
            throw new RpcFailureException(BusyCode, Text("Handover.Error.Busy"));
        }

        return new JobStarted { JobId = jobId };
    }

    private static async Task<object?> RunAsync(HandoverCheckRunRequest request, JobExecutionContext job)
    {
        CancellationToken ct = job.CancellationToken;
        job.Progress.Report(new JobProgress { Phase = "check", Percent = 5, Message = Text("Handover.Progress.Check") });

        var run = await RevitContext.Instance.InvokeWithExpectedDocumentAsync(
            request.DocumentId,
            "the handover check",
            document =>
            {
                EnsureBound(document, request);
                ct.ThrowIfCancellationRequested();
                ContractorHandoverCheckResult result = ContractorHandoverCheckCommand.RunWithRealExporters(document.Application, document);
                return (
                    Result: result,
                    Path: document.PathName,
                    Current: IsCurrent(document, result.Receipt.Model),
                    CheckedAt: HandoverCheckReports.CurrencyOf(request.DocumentId));
            },
            cancellationToken: ct).ConfigureAwait(false);

        job.Progress.Report(new JobProgress { Phase = "receipt", Percent = 90, Message = Text("Handover.Progress.Receipt") });

        var options = new ContractorHandoverCheckOptions();
        string outputDirectory = ContractorHandoverCheckCommand.ResolveOutputDirectory(options.OutputDirectory, run.Path);
        string baseFileName = ContractorHandoverCheckOptions.BuildReceiptBaseFileName(options.BaseFileName, run.Path);
        return await CommitReceiptAsync(
            job,
            () => run.Result.WriteArtifacts(outputDirectory, baseFileName),
            paths => RevitContext.Instance.InvokeAsync(app => HandoverCheckReports.Keep(
                HandoverCheckReports.Describe(
                    run.Result.Receipt,
                    run.Result.Diagnostics,
                    request.DocumentId,
                    request.Revision,
                    paths.JsonPath,
                    paths.HtmlPath,
                    run.Current),
                run.CheckedAt,
                IsLiveCurrent(app, request.DocumentId, run.Result.Receipt.Model)))).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the receipt only past the job's commit boundary: a cancel accepted before it, also one Revit queued while
    /// the check ran, ends the job cancelled with no file written and nothing kept. <paramref name="keep"/> reads the
    /// live model as it keeps the report, on Revit's thread.
    /// </summary>
    internal static async Task<HandoverCheckReport> CommitReceiptAsync(
        JobExecutionContext job,
        Func<(string JsonPath, string HtmlPath)> write,
        Func<(string JsonPath, string HtmlPath), Task<HandoverCheckReport>> keep)
    {
        if (!job.TryCommit())
        {
            throw new OperationCanceledException(job.CancellationToken);
        }

        return await keep(write()).ConfigureAwait(false);
    }

    /// <summary>Whether the checked model is open and still the saved version the receipt names. Revit's thread only.</summary>
    private static bool IsLiveCurrent(Autodesk.Revit.UI.UIApplication app, string documentId, HandoverReceiptModel model)
    {
        foreach (Document document in app.Application.Documents)
        {
            if (string.Equals(ProjectObserver.IdentityOf(document), documentId?.Trim(), StringComparison.Ordinal))
            {
                return IsCurrent(document, model);
            }
        }

        return false;
    }

    private static bool EnsureBound(Document document, HandoverCheckRunRequest request)
    {
        if (ProjectObserver.IdentityOf(document) is not string live
            || !string.Equals(live, request.DocumentId?.Trim(), StringComparison.Ordinal)
            || ProjectObserver.Instance.Ledger.Revision != request.Revision)
        {
            throw new RpcFailureException(StaleCode, Text("Handover.Error.Stale"));
        }

        return true;
    }

    /// <summary>True while the model has no unsaved edits and its saved version is the one the receipt names.</summary>
    internal static bool IsCurrent(Document document, HandoverReceiptModel model)
    {
        if (model.DocumentVersionGuid == Guid.Empty || document.IsModified)
        {
            return false;
        }

        using DocumentVersion? version = Document.GetDocumentVersion(document);
        return version is not null
            && version.VersionGUID == model.DocumentVersionGuid
            && version.NumberOfSaves == model.NumberOfSaves;
    }

    private static string VerdictKey(string verdict) => verdict switch
    {
        "pass" => "Handover.Verdict.Pass",
        "passWithWaivers" => "Handover.Verdict.PassWithWaivers",
        _ => "Handover.Verdict.Fail",
    };

    private static string Text(string key) => UiLocalizer.Instance.Get(key);
}

/// <summary><c>handover.check.getLatest</c>: the last check of the active model, marked current or not.</summary>
public sealed class HandoverCheckLatestHandler : IRpcHandler
{
    public string Method => "handover.check.getLatest";

    public Task<object?> HandleAsync(object? payload) =>
        RevitContext.Instance.InvokeAsync<object?>(app =>
        {
            Document? document = ProjectObserver.ProjectDocument(app.ActiveUIDocument?.Document);
            HandoverCheckReport? report = HandoverCheckReports.Latest(ProjectObserver.IdentityOf(document));
            return new HandoverCheckLatestResponse
            {
                Report = report is null || document is null
                    ? null
                    : report.WithCurrent(report.Current && HandoverCheckRunHandler.IsCurrent(document, HandoverCheckReports.ModelOf(report))),
            };
        });
}

/// <summary><c>handover.check.openReceipt</c>: opens the HTML receipt of the active model's last check. The page sends no path.</summary>
public sealed class HandoverCheckOpenReceiptHandler : IRpcHandler
{
    public string Method => "handover.check.openReceipt";

    public async Task<object?> HandleAsync(object? payload)
    {
        string? documentId = await RevitContext.Instance
            .InvokeAsync(app => ProjectObserver.IdentityOf(app.ActiveUIDocument?.Document))
            .ConfigureAwait(false);
        string? path = HandoverCheckReports.Latest(documentId)?.ReceiptHtmlPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new HandoverCheckOpenReceiptResponse { Opened = false };
        }

        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        return new HandoverCheckOpenReceiptResponse { Opened = true };
    }
}

/// <summary>
/// Turns a receipt into the page's verdict sheet and keeps the last one per live document, so Check shows it again
/// after the window closes. Bounded; a reopened file gets a new document token and so starts empty.
/// </summary>
internal static class HandoverCheckReports
{
    private const int Memory = 8;
    private static readonly object Gate = new();
    private static readonly List<HandoverCheckReport> Reports = new();
    // Edits and saves per document. Only the checked model's own count matters: the project revision also moves when
    // the check closes its scratch copy and Revit reports the unchanged host active again.
    private static readonly Dictionary<string, long> Changes = new(StringComparer.Ordinal);

    public static HandoverCheckReport Describe(
        HandoverReceipt receipt,
        IReadOnlyList<string> diagnostics,
        string documentId,
        long revision,
        string jsonPath,
        string htmlPath,
        bool current)
    {
        return new HandoverCheckReport
        {
            DocumentId = documentId,
            Revision = revision,
            Verdict = receipt.Verdict switch
            {
                HandoverReceiptVerdict.Pass => "pass",
                HandoverReceiptVerdict.PassWithWaivers => "passWithWaivers",
                _ => "fail",
            },
            ScorePercent = receipt.ScorePercent,
            GeneratedAtUtc = receipt.GeneratedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            DocumentVersionGuid = receipt.Model.DocumentVersionGuid.ToString("D"),
            NumberOfSaves = receipt.Model.NumberOfSaves,
            // Failures first, then warnings, then the rest, each in catalog order.
            Rules = receipt.Rules
                .Select((rule, index) => (rule, index))
                .OrderBy(entry => entry.rule.Status switch { HandoverRuleStatus.Fail => 0, HandoverRuleStatus.Warn => 1, _ => 2 })
                .ThenBy(entry => entry.index)
                .Select(entry => new HandoverCheckRule
                {
                    RuleId = entry.rule.RuleId,
                    Severity = entry.rule.Severity.ToString().ToLowerInvariant(),
                    Status = entry.rule.Status == HandoverRuleStatus.NotApplicable ? "notApplicable" : entry.rule.Status.ToString().ToLowerInvariant(),
                    Count = entry.rule.Count,
                    Summary = entry.rule.Summary,
                    Waived = entry.rule.Waiver != null,
                })
                .ToList(),
            WaiverIssueCount = receipt.WaiverIssues.Count,
            Diagnostics = diagnostics.ToList(),
            ReceiptJsonPath = jsonPath,
            ReceiptHtmlPath = htmlPath,
            Current = current,
        };
    }

    public static HandoverReceiptModel ModelOf(HandoverCheckReport report) =>
        new(
            "model-1",
            Guid.TryParse(report.DocumentVersionGuid, out Guid guid) ? guid : Guid.Empty,
            report.NumberOfSaves,
            "host");

    /// <summary>Where a check read the model: the edits and saves of that document seen so far.</summary>
    public static long CurrencyOf(string? documentId)
    {
        lock (Gate)
        {
            return ChangesOf(documentId);
        }
    }

    /// <summary>An edit, undo or redo in this document. Another document's changes, a scratch copy's included, leave its count alone.</summary>
    public static void NoteChanged(string? documentId)
    {
        if (!string.IsNullOrWhiteSpace(documentId))
        {
            lock (Gate)
            {
                Changes[documentId!] = ChangesOf(documentId) + 1;
            }
        }
    }

    /// <summary>A save of the model: its kept check no longer describes it, whether or not Revit's version moved.</summary>
    public static void NoteSaved(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return;
        }

        lock (Gate)
        {
            Changes[documentId!] = ChangesOf(documentId) + 1;
            int kept = Reports.FindLastIndex(report => report.DocumentId == documentId);
            if (kept >= 0)
            {
                Reports[kept] = Reports[kept].WithCurrent(false);
            }
        }
    }

    /// <summary>
    /// Keeps the report of a written receipt. Current only when the check found it current, the live model still is,
    /// and no edit or save of that document came between the check and now.
    /// </summary>
    public static HandoverCheckReport Keep(HandoverCheckReport report, long checkedAt, bool liveCurrent)
    {
        lock (Gate)
        {
            bool unchanged = checkedAt == ChangesOf(report.DocumentId);
            HandoverCheckReport kept = report.WithCurrent(report.Current && liveCurrent && unchanged);
            Remember(kept);
            return kept;
        }
    }

    private static long ChangesOf(string? documentId) =>
        documentId != null && Changes.TryGetValue(documentId, out long changes) ? changes : 0;

    public static void Remember(HandoverCheckReport report)
    {
        lock (Gate)
        {
            Reports.RemoveAll(existing => existing.DocumentId == report.DocumentId);
            Reports.Add(report);
            if (Reports.Count > Memory)
            {
                Reports.RemoveAt(0);
            }
        }
    }

    public static HandoverCheckReport? Latest(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return null;
        }

        lock (Gate)
        {
            return Reports.LastOrDefault(report => report.DocumentId == documentId);
        }
    }
}
