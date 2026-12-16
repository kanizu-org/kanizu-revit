using System;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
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
}
