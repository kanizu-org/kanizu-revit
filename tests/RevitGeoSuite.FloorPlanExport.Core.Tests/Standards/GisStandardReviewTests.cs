using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Standards;

/// <summary>
/// The review stamp of Check model: one check, of one open document at one project revision. The ledger is the
/// real <see cref="ProjectReviewLedger"/> the host reads, driven as Revit's events drive it, with invented
/// documents A and B.
/// </summary>
public sealed class GisStandardReviewTests
{
    private const string DocumentA = "doc-a";
    private const string DocumentB = "doc-b";

    /// <summary>What the host does for a check and for a repair: observe the live document, then read the revision.</summary>
    private static string Check(ProjectReviewLedger ledger, string documentId)
    {
        ledger.Observe(documentId);
        return GisStandardReview.Stamp(documentId, ledger.Revision);
    }

    private static void Repair(ProjectReviewLedger ledger, string documentId, string? stamp)
    {
        ledger.Observe(documentId);
        GisStandardReview.Verify(stamp, documentId, ledger.Revision);
    }

    private static void Stale(Action repair)
    {
        GisStandardReviewStaleException stale = Assert.Throws<GisStandardReviewStaleException>(repair);
        Assert.Equal("GIS_STANDARD_REVIEW_STALE", stale.Code);
    }

    [Fact]
    public void ACheckHasANonEmptyStampThatARepairOfTheSameModelPasses()
    {
        ProjectReviewLedger ledger = new();
        string stamp = Check(ledger, DocumentA);

        Assert.StartsWith("gsr1:", stamp, StringComparison.Ordinal);
        Assert.Equal(stamp, Check(ledger, DocumentA));
        Repair(ledger, DocumentA, stamp);
    }

    [Fact]
    public void MovingBetweenViewsOfTheCheckedModelKeepsTheCheck()
    {
        ProjectReviewLedger ledger = new();
        string stamp = Check(ledger, DocumentA);

        ledger.Observe(DocumentA);
        ledger.Observe(DocumentA);

        Repair(ledger, DocumentA, stamp);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AMissingStampIsRefused(string? stamp)
    {
        ProjectReviewLedger ledger = new();
        Check(ledger, DocumentA);

        Stale(() => Repair(ledger, DocumentA, stamp));
    }

    [Fact]
    public void ACheckOfAIsRefusedOnB()
    {
        ProjectReviewLedger ledger = new();
        string stampA = Check(ledger, DocumentA);

        Stale(() => Repair(ledger, DocumentB, stampA));
    }

    [Fact]
    public void ACheckOfAIsRefusedAfterSwitchingToBAndBackToA()
    {
        ProjectReviewLedger ledger = new();
        string stampA = Check(ledger, DocumentA);

        ledger.Observe(DocumentB);
        ledger.Observe(DocumentA);

        Stale(() => Repair(ledger, DocumentA, stampA));
        // A new check of A is good again.
        Repair(ledger, DocumentA, Check(ledger, DocumentA));
    }

    [Fact]
    public void ACheckIsRefusedAfterAnEditUndoOrSaveAs()
    {
        ProjectReviewLedger ledger = new();
        string beforeEdit = Check(ledger, DocumentA);
        ledger.NoteModelChanged();
        Stale(() => Repair(ledger, DocumentA, beforeEdit));

        string beforeSaveAs = Check(ledger, DocumentA);
        ledger.NoteSavedAs();
        Stale(() => Repair(ledger, DocumentA, beforeSaveAs));
    }

    [Fact]
    public void ACheckIsSpentByTheRepairItAllowed()
    {
        ProjectReviewLedger ledger = new();
        string stamp = Check(ledger, DocumentA);
        Repair(ledger, DocumentA, stamp);

        // The repair's own transaction is a DocumentChanged.
        ledger.NoteModelChanged();

        Stale(() => Repair(ledger, DocumentA, stamp));
    }

    [Fact]
    public void ACheckIsRefusedAfterTheModelIsClosedAndReopened()
    {
        ProjectReviewLedger ledger = new();
        string stamp = Check(ledger, DocumentA);

        ledger.NoteDocumentClosed();
        // Reopened, the same file is a new live document with a new token.
        Stale(() => Repair(ledger, "doc-a-reopened", stamp));
        // Even a reused token is at a later revision.
        Stale(() => Repair(ledger, DocumentA, stamp));
    }

    [Fact]
    public void ACopiedModelAtTheSameRevisionIsAnotherCheck()
    {
        Assert.NotEqual(GisStandardReview.Stamp(DocumentA, 7), GisStandardReview.Stamp(DocumentB, 7));
        Stale(() => GisStandardReview.Verify(GisStandardReview.Stamp(DocumentA, 7), DocumentB, 7));
    }

    [Fact]
    public void FieldsCannotSlideIntoEachOther()
    {
        Assert.NotEqual(GisStandardReview.Stamp("doc-1", 23), GisStandardReview.Stamp("doc-12", 3));
    }

    [Theory]
    [InlineData("gsr1:")]
    [InlineData("doc-a")]
    [InlineData("mock-standard-0")]
    public void AForgedStampIsRefused(string stamp)
    {
        Stale(() => GisStandardReview.Verify(stamp, DocumentA, 0));
    }

    [Fact]
    public void AnAlteredStampIsRefused()
    {
        string stamp = GisStandardReview.Stamp(DocumentA, 4);
        string altered = stamp.Substring(0, stamp.Length - 1) + (stamp.EndsWith("0", StringComparison.Ordinal) ? "1" : "0");

        Stale(() => GisStandardReview.Verify(altered, DocumentA, 4));
        Stale(() => GisStandardReview.Verify(stamp.ToUpperInvariant(), DocumentA, 4));
    }

    [Fact]
    public void EveryCheckModelRepairVerifiesTheStampBeforeItWrites()
    {
        string handlers = File.ReadAllText(Path.Combine(RepoRoot(), "src", "RevitGeoSuite.Shell", "Handlers", "GisStandardHandlers.cs"));

        foreach ((string handler, string write) in new[]
        {
            ("GisStandardSetupHandler", "GisStandardWriter.ApplySetup("),
            ("GisStandardPrepareTemplateHandler", "TemplateStandardWriter.PrepareTemplate("),
            ("GisFixFloorTypesHandler", "GisStandardWriter.ApplyProposals("),
            ("GisResetFloorTypeHandler", "GisStandardWriter.ResetFloorType("),
        })
        {
            string body = ClassBody(handlers, handler);
            int callback = body.IndexOf("InvokeWithDocumentAsync(doc =>", StringComparison.Ordinal);
            int verify = body.IndexOf("GisStandardWork.Reviewed(doc, request.ReviewStamp)", StringComparison.Ordinal);
            int plan = body.IndexOf("ModelSnapshotReader.Read(doc)", StringComparison.Ordinal);
            int writes = body.IndexOf(write, StringComparison.Ordinal);

            Assert.True(callback >= 0, $"{handler} does not run in the Revit callback.");
            Assert.True(verify > callback, $"{handler} does not check the stamp inside the Revit callback.");
            Assert.True(plan > verify && writes > verify, $"{handler} plans or writes before it checks the stamp.");
            Assert.Contains("GisStandardWork.Refusing(", body, StringComparison.Ordinal);
        }

        // The document key stays as the named-model check; the stamp is the guard that also covers A -> B -> A.
        string prepare = ClassBody(handlers, "GisStandardPrepareTemplateHandler");
        int pathCheck = prepare.IndexOf("GisStandardWork.RequireDocumentKey(doc, expectedDocumentKey)", StringComparison.Ordinal);
        Assert.True(pathCheck > prepare.IndexOf("GisStandardWork.Reviewed(doc, request.ReviewStamp)", StringComparison.Ordinal),
            "Save As must return the localized stale review refusal before the path mismatch.");

        string work = ClassBody(handlers, "GisStandardWork");
        Assert.Equal(2, Regex.Matches(work, @"ReviewStamp = reviewStamp,").Count);
        Assert.Contains("DocumentIdentity.Create(document)", work, StringComparison.Ordinal);
        Assert.Contains("ProjectObserver.Instance.Ledger", work, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRefusalIsLocalizedInEnglishAndJapaneseAndPointsAtCheckAgain()
    {
        string localizer = File.ReadAllText(Path.Combine(RepoRoot(), "src", "RevitGeoSuite.SharedUI", "Localization", "UiLocalizer.cs"));

        string[] refusal = Texts(localizer, "GisStandard.Refused.ReviewStale");
        string[] button = Texts(localizer, "GisStandard.Refresh");

        Assert.Equal(2, refusal.Length);
        Assert.Contains("Nothing was changed", refusal[0], StringComparison.Ordinal);
        Assert.Contains(button[0], refusal[0], StringComparison.Ordinal);
        Assert.Contains("何も変更されていません", refusal[1], StringComparison.Ordinal);
        Assert.Contains("「" + button[1] + "」", refusal[1], StringComparison.Ordinal);
    }

    private static string[] Texts(string localizer, string key) =>
        Regex.Matches(localizer, "\\[\"" + Regex.Escape(key) + "\"\\] = \"(?<text>[^\"]+)\"")
            .Cast<Match>()
            .Select(match => match.Groups["text"].Value)
            .ToArray();

    private static string ClassBody(string text, string className)
    {
        int start = text.IndexOf($"class {className}", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{className} not found.");
        int next = text.IndexOf("\npublic sealed class ", start + 1, StringComparison.Ordinal);
        int nextInternal = text.IndexOf("\ninternal static class ", start + 1, StringComparison.Ordinal);
        int end = new[] { next, nextInternal, text.Length }.Where(index => index > start).Min();
        return text.Substring(start, end - start);
    }

    private static string RepoRoot([CallerFilePath] string sourceFilePath = "")
    {
        foreach (string start in new[] { Path.GetDirectoryName(sourceFilePath) ?? string.Empty, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            string? dir = start;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "RevitGeoSuite.sln")))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
