using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Handlers;
using Xunit;

namespace RevitGeoSuite.Georeference.Tests;

// The handover job hands Check a verdict sheet built from the receipt, and keeps the last one per live document
// so the page finds it again after the window closes. Synthetic receipts only.
public sealed class HandoverCheckReportsTests
{
    private static readonly Guid Version = new("11111111-2222-3333-4444-555555555555");

    private static HandoverReceipt Receipt(HandoverReceiptVerdict verdict) => new(
        kitVersion: "1.0.0",
        standardVersion: 2,
        kanizuRevitVersion: "2027.0.0",
        generatedUtc: new DateTime(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc),
        mode: "project",
        profile: "contractor",
        verdict: verdict,
        scorePercent: 80,
        model: new HandoverReceiptModel("model-1", Version, 4, "host"),
        rules: new[]
        {
            new HandoverRuleRow("KZ-HO-001", string.Empty, HandoverRuleSeverity.Error, HandoverRuleStatus.Pass, 0, "pass"),
            new HandoverRuleRow("KZ-HO-003", string.Empty, HandoverRuleSeverity.Warning, HandoverRuleStatus.Warn, 2, "warn"),
            new HandoverRuleRow("KZ-HO-002", string.Empty, HandoverRuleSeverity.Error, HandoverRuleStatus.Fail, 1, "fail", new HandoverWaiver("KZ-HO-002", "r", "m")),
        });

    [Fact]
    public void The_sheet_lists_failures_first_and_names_the_saved_version_it_binds_to()
    {
        var report = HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.PassWithWaivers), new[] { "note" }, "doc-a", 7, "a.json", "a.html", current: true);

        Assert.Equal("passWithWaivers", report.Verdict);
        Assert.Equal(new[] { "KZ-HO-002", "KZ-HO-003", "KZ-HO-001" }, report.Rules.Select(rule => rule.RuleId));
        Assert.Equal(new[] { "fail", "warn", "pass" }, report.Rules.Select(rule => rule.Status));
        Assert.True(report.Rules[0].Waived);
        Assert.Equal("error", report.Rules[0].Severity);
        Assert.Equal(Version.ToString("D"), report.DocumentVersionGuid);
        Assert.Equal(4, report.NumberOfSaves);
        Assert.Equal("2026-12-16T09:30:00Z", report.GeneratedAtUtc);
        Assert.Equal(("doc-a", 7L, "a.html"), (report.DocumentId, report.Revision, report.ReceiptHtmlPath));

        var model = HandoverCheckReports.ModelOf(report);
        Assert.Equal((Version, 4), (model.DocumentVersionGuid, model.NumberOfSaves));
    }

    [Fact]
    public void The_last_check_per_document_is_kept_and_marking_it_stale_leaves_the_kept_one_alone()
    {
        var first = HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.Fail), Array.Empty<string>(), "doc-keep", 1, "1.json", "1.html", current: true);
        var second = HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.Pass), Array.Empty<string>(), "doc-keep", 2, "2.json", "2.html", current: true);
        HandoverCheckReports.Remember(first);
        HandoverCheckReports.Remember(second);

        Assert.Same(second, HandoverCheckReports.Latest("doc-keep"));
        Assert.Null(HandoverCheckReports.Latest("doc-never-checked"));
        Assert.Null(HandoverCheckReports.Latest(null));

        var stale = second.WithCurrent(false);
        Assert.False(stale.Current);
        Assert.True(HandoverCheckReports.Latest("doc-keep")!.Current);
    }

    [Fact]
    public void A_save_or_an_edit_while_the_receipt_is_written_keeps_it_stale()
    {
        HandoverCheckReport Checked(string documentId) =>
            HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.Pass), Array.Empty<string>(), documentId, 7, "k.json", "k.html", current: true);

        var clean = HandoverCheckReports.CurrencyOf("doc-clean");
        Assert.True(HandoverCheckReports.Keep(Checked("doc-clean"), clean, liveCurrent: true).Current);
        Assert.True(HandoverCheckReports.Latest("doc-clean")!.Current);

        // A plain save between the check and the write: Revit's version may not move, the save still counts.
        var beforeSave = HandoverCheckReports.CurrencyOf("doc-saved");
        HandoverCheckReports.NoteSaved("doc-saved");
        Assert.False(HandoverCheckReports.Keep(Checked("doc-saved"), beforeSave, liveCurrent: true).Current);
        Assert.False(HandoverCheckReports.Latest("doc-saved")!.Current);

        // An edit, undo or redo of the checked model.
        var beforeEdit = HandoverCheckReports.CurrencyOf("doc-edited");
        HandoverCheckReports.NoteChanged("doc-edited");
        Assert.False(HandoverCheckReports.Keep(Checked("doc-edited"), beforeEdit, liveCurrent: true).Current);

        // A save after the receipt was kept outdates the kept report too.
        HandoverCheckReports.NoteSaved("doc-clean");
        Assert.False(HandoverCheckReports.Latest("doc-clean")!.Current);
    }

    [Fact]
    public void Closing_the_scratch_copy_leaves_a_receipt_of_the_unchanged_host_current()
    {
        HandoverCheckReport Checked(string documentId) =>
            HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.Pass), Array.Empty<string>(), documentId, 1, "s.json", "s.html", current: true);

        // The check reads the host, then edits and closes its scratch copy, and Revit reports the host active again,
        // as the notifier relays those events: the project revision moves, the host's own changes do not.
        var ledger = new ProjectReviewLedger();
        ledger.Observe("doc-host");
        long revisionAtCheck = ledger.Revision;
        var checkedAt = HandoverCheckReports.CurrencyOf("doc-host");
        ledger.NoteModelChanged();
        HandoverCheckReports.NoteChanged("doc-scratch");
        ledger.NoteDocumentClosed();
        ledger.Observe("doc-host");
        Assert.NotEqual(revisionAtCheck, ledger.Revision);

        Assert.True(HandoverCheckReports.Keep(Checked("doc-host"), checkedAt, liveCurrent: true).Current);
        Assert.True(HandoverCheckReports.Latest("doc-host")!.Current);

        // A real edit or save of the host between the check and the keep still leaves the receipt stale.
        var beforeEdit = HandoverCheckReports.CurrencyOf("doc-host");
        HandoverCheckReports.NoteChanged("doc-host");
        Assert.False(HandoverCheckReports.Keep(Checked("doc-host"), beforeEdit, liveCurrent: true).Current);

        var beforeSave = HandoverCheckReports.CurrencyOf("doc-host");
        HandoverCheckReports.NoteSaved("doc-host");
        Assert.False(HandoverCheckReports.Keep(Checked("doc-host"), beforeSave, liveCurrent: true).Current);
    }

    [Fact]
    public async Task A_cancel_accepted_after_the_check_writes_no_receipt_and_keeps_nothing()
    {
        var queue = new ManualWorkQueue();
        var events = new JobEvents();
        var manager = new JobManager(events.Record, null, queue.Schedule);
        var checkEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int written = 0;

        string jobId = manager.Start(
            new JobStartOptions { DocumentId = "doc-cancel", JobType = "handover.check" },
            async ctx =>
            {
                await checkEnded.Task;
                return await HandoverCheckRunHandler.CommitReceiptAsync(
                    ctx,
                    () =>
                    {
                        written++;
                        return ("c.json", "c.html");
                    },
                    paths => Task.FromResult(HandoverCheckReports.Keep(
                        HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.Pass), Array.Empty<string>(), "doc-cancel", 7, paths.JsonPath, paths.HtmlPath, current: true),
                        HandoverCheckReports.CurrencyOf("doc-cancel"),
                        liveCurrent: true)));
            });

        Task body = queue.RunAllAsync();
        // The check ended past its last cancellation check, and job.cancel lands before the receipt is written.
        Assert.True(manager.Cancel(jobId));
        checkEnded.SetResult(true);
        await body;

        Assert.Equal(0, written);
        Assert.Null(HandoverCheckReports.Latest("doc-cancel"));
        Assert.Equal(new[] { "job.failed" }, await events.EndedAsync());
    }

    [Fact]
    public async Task A_cancel_that_arrives_once_the_receipt_is_being_written_is_refused()
    {
        var queue = new ManualWorkQueue();
        var events = new JobEvents();
        var manager = new JobManager(events.Record, null, queue.Schedule);
        string? jobId = null;
        bool lateCancelAccepted = true;

        jobId = manager.Start(
            new JobStartOptions { DocumentId = "doc-commit", JobType = "handover.check" },
            async ctx => await HandoverCheckRunHandler.CommitReceiptAsync(
                ctx,
                () =>
                {
                    lateCancelAccepted = manager.Cancel(jobId);
                    return ("w.json", "w.html");
                },
                paths => Task.FromResult(HandoverCheckReports.Keep(
                    HandoverCheckReports.Describe(Receipt(HandoverReceiptVerdict.Pass), Array.Empty<string>(), "doc-commit", 7, paths.JsonPath, paths.HtmlPath, current: true),
                    HandoverCheckReports.CurrencyOf("doc-commit"),
                    liveCurrent: true))));

        await queue.RunAllAsync();

        Assert.False(lateCancelAccepted);
        Assert.Equal("w.html", HandoverCheckReports.Latest("doc-commit")!.ReceiptHtmlPath);
        Assert.Equal(new[] { "job.completed" }, await events.EndedAsync());
    }

    /// <summary>
    /// Job events as the web page receives them. JobManager posts each one through the SynchronizationContext that
    /// started the job, and xUnit's runs it later on its own threads, so read them once the job has ended.
    /// </summary>
    private sealed class JobEvents
    {
        private readonly List<string> names = new();
        private readonly TaskCompletionSource<bool> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Record(string name, object? payload)
        {
            lock (names)
            {
                names.Add(name);
            }

            if (name is "job.completed" or "job.failed")
            {
                ended.TrySetResult(true);
            }
        }

        public async Task<string[]> EndedAsync()
        {
            Assert.Same(ended.Task, await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(10))));
            lock (names)
            {
                return names.ToArray();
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
