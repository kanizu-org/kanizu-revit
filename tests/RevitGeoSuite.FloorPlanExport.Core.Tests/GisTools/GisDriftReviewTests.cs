using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using Xunit;
using static RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools.GisToolsFixtures;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.GisTools;

/// <summary>
/// The review stamp of Review GDB edits: one inspected file, of one open document at one revision, for one
/// station and model. Every case uses invented projects A and B and drift files in a private temp folder.
/// </summary>
public sealed class GisDriftReviewTests : IDisposable
{
    private static readonly GisDriftReviewScope ProjectA = new("doc-a", 7, @"C:\stations\a", "model-a");

    private readonly string folder = Path.Combine(Path.GetTempPath(), "rgs-drift-review-" + Guid.NewGuid().ToString("N"));

    public GisDriftReviewTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Drift(string gdb, string revit = "改札", string model = "model-a") =>
        new JObject
        {
            ["schema"] = GisDrift.Schema,
            ["version"] = GisDrift.Version,
            ["model"] = model,
            ["appliedVersion"] = "v/2",
            ["rows"] = new JArray(new JObject
            {
                ["revitKey"] = "model|u-1|0",
                ["uniqueId"] = "u-1",
                ["layer"] = "unit",
                ["field"] = "name",
                ["parameter"] = "",
                ["guid"] = "",
                ["binding"] = "",
                ["label"] = "改札",
                ["revit"] = revit,
                ["gdb"] = gdb,
                ["base"] = revit,
                ["conflict"] = false,
            }),
        }.ToString();

    private string Write(string name, string text, bool bom = false)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, text, new UTF8Encoding(bom));
        return path;
    }

    private static string Reviewed(GisDriftReviewScope scope, string path) =>
        GisDriftReview.Stamp(scope, GisDriftReview.Read(path));

    private static GisDriftReviewStaleException Stale(Action action) =>
        Assert.Throws<GisDriftReviewStaleException>(action);

    [Fact]
    public void AnInspectedFileHasANonEmptyStampThatItsOwnReviewPasses()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));

        GisDriftReviewedFile read = GisDriftReview.Read(path);
        string stamp = GisDriftReview.Stamp(ProjectA, read);

        Assert.False(string.IsNullOrWhiteSpace(stamp));
        Assert.Equal(stamp, GisDriftReview.Stamp(ProjectA, GisDriftReview.Read(path)));
        GisDriftReviewedFile verified = GisDriftReview.Verify(stamp, ProjectA, path);
        Assert.Equal("北改札", Assert.Single(verified.File.Rows).Gdb);
        Assert.Equal(GisDriftReview.StaleCode, "GIS_DRIFT_REVIEW_STALE");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AMissingStampIsRefusedAsStaleBeforeTheFileIsRead(string? stamp)
    {
        string absent = Path.Combine(folder, "never-written.gis-drift.json");

        GisDriftReviewStaleException refused = Stale(() => GisDriftReview.Verify(stamp, ProjectA, absent));

        Assert.Equal("GIS_DRIFT_REVIEW_STALE", refused.Code);
        Assert.False(File.Exists(absent));
    }

    [Fact]
    public void AnEmptyPathIsRefusedAsStale()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);

        Stale(() => GisDriftReview.Verify(stamp, ProjectA, string.Empty));
    }

    public static IEnumerable<object[]> MovedOn() => new[]
    {
        // A copied model whose element ids match is still another open document.
        new object[] { "copied document", new GisDriftReviewScope("doc-b", 7, @"C:\stations\a", "model-a") },
        new object[] { "edit, undo or project switch", new GisDriftReviewScope("doc-a", 8, @"C:\stations\a", "model-a") },
        new object[] { "another station", new GisDriftReviewScope("doc-a", 7, @"C:\stations\b", "model-a") },
        new object[] { "another model id", new GisDriftReviewScope("doc-a", 7, @"C:\stations\a", "model-b") },
    };

    [Theory]
    [MemberData(nameof(MovedOn))]
    public void ADecisionDoesNotSurviveTheProjectMovingOn(string why, GisDriftReviewScope now)
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);

        Assert.NotEqual(stamp, Reviewed(now, path));
        Stale(() => GisDriftReview.Verify(stamp, now, path));
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Fact]
    public void SwitchingToProjectBAndBackIsStillStaleBecauseTheRevisionAdvanced()
    {
        // The ledger advances once when B becomes active and again when A does.
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);
        GisDriftReviewScope backOnA = new("doc-a", ProjectA.Revision + 2, ProjectA.Station, ProjectA.Model);

        Stale(() => GisDriftReview.Verify(stamp, backOnA, path));
    }

    [Fact]
    public void FieldsCannotSlideIntoEachOther()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        GisDriftReviewedFile read = GisDriftReview.Read(path);

        string[] stamps =
        {
            GisDriftReview.Stamp(new GisDriftReviewScope("doc-a", 7, "ab", "c"), read),
            GisDriftReview.Stamp(new GisDriftReviewScope("doc-a", 7, "a", "bc"), read),
            GisDriftReview.Stamp(new GisDriftReviewScope("doc-a", 71, "", "c"), read),
            GisDriftReview.Stamp(new GisDriftReviewScope("doc-a7", 1, "", "c"), read),
        };

        Assert.Equal(stamps.Length, stamps.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AReplacementOfTheSameLengthIsStale()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);
        long length = new FileInfo(path).Length;

        Write("model-a.gis-drift.json", Drift("南改札"));

        Assert.Equal(length, new FileInfo(path).Length);
        Stale(() => GisDriftReview.Verify(stamp, ProjectA, path));
    }

    [Fact]
    public void AFileWrittenAgainWithTheSameBytesKeepsItsReview()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);

        Write("model-a.gis-drift.json", Drift("北改札"));

        GisDriftReview.Verify(stamp, ProjectA, path);
    }

    [Fact]
    public void TheSameBytesAtAnotherPathAreAnotherReview()
    {
        string reviewed = Write("model-a.gis-drift.json", Drift("北改札"));
        string copy = Write("copy.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, reviewed);

        Stale(() => GisDriftReview.Verify(stamp, ProjectA, copy));
    }

    [Fact]
    public void TheSamePathSpelledAnotherWayIsTheSameReview()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);
        string spelled = Path.Combine(folder, ".", "sub", "..", "model-a.gis-drift.json");

        Assert.Equal(Path.GetFullPath(path), GisDriftReview.Read(spelled).Path);
        GisDriftReview.Verify(stamp, ProjectA, spelled);
    }

    [Fact]
    public void ADeletedFileIsStale()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);

        File.Delete(path);

        Stale(() => GisDriftReview.Verify(stamp, ProjectA, path));
    }

    [Fact]
    public void AnInvalidStampIsStaleEvenWhenEverythingElseMatches()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);

        Stale(() => GisDriftReview.Verify(stamp.ToUpperInvariant() + "x", ProjectA, path));
        Stale(() => GisDriftReview.Verify("gdr1:" + new string('0', 64), ProjectA, path));
    }

    [Fact]
    public void VerifyPlansFromTheBytesItCheckedNotFromASecondRead()
    {
        string path = Write("model-a.gis-drift.json", Drift("北改札"));
        string stamp = Reviewed(ProjectA, path);

        GisDriftReviewedFile verified = GisDriftReview.Verify(stamp, ProjectA, path);
        Write("model-a.gis-drift.json", Drift("南改札"));

        // The verified file is what the stamp names, whatever the disk holds now.
        Assert.Equal("北改札", Assert.Single(verified.File.Rows).Gdb);
        Assert.Equal(stamp, GisDriftReview.Stamp(ProjectA, verified));
        Assert.Equal("model-a", verified.File.Model);
    }

    [Fact]
    public void ReadParsesExactlyAsTheExistingReaderDoesWithOrWithoutAByteOrderMark()
    {
        string plain = Write("plain.gis-drift.json", Drift("北改札"));
        string marked = Write("marked.gis-drift.json", Drift("北改札"), bom: true);

        foreach (string path in new[] { plain, marked })
        {
            GisDriftFile expected = GisDrift.Read(path);
            GisDriftFile actual = GisDriftReview.Read(path).File;
            Assert.Equal(expected.Model, actual.Model);
            Assert.Equal(expected.AppliedVersion, actual.AppliedVersion);
            Assert.Equal(expected.Rows.Select(row => (row.UniqueId, row.Field, row.Gdb, row.Revit)), actual.Rows.Select(row => (row.UniqueId, row.Field, row.Gdb, row.Revit)));
        }

        // Different bytes are a different review, even when they parse alike.
        Assert.NotEqual(Reviewed(ProjectA, plain), Reviewed(ProjectA, marked));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"version\":999}")]
    public void AnInvalidReplacementInvalidatesThePreviousReview(string replacement)
    {
        string path = Write("station.json", Drift("North"));
        string stamp = Reviewed(ProjectA, path);
        Write("station.json", replacement);
        Stale(() => GisDriftReview.Verify(stamp, ProjectA, path));
        Assert.Throws<FormatException>(() => GisDriftReview.Read(path));
    }

    [Fact]
    public void TheNextReviewMustUseTheOriginalBytesAtThePostWriteRevision()
    {
        string path = Write("station.json", Drift("North"));
        GisDriftReviewedFile file = GisDriftReview.Verify(Reviewed(ProjectA, path), ProjectA, path);
        GisDriftReviewScope committed = new(ProjectA.DocumentId, ProjectA.Revision + 1, ProjectA.Station, ProjectA.Model);
        string expected = GisDriftReview.Stamp(committed, file);
        Assert.Equal(expected, Reviewed(committed, path));
        GisDriftReviewScope edited = new(ProjectA.DocumentId, committed.Revision + 1, ProjectA.Station, ProjectA.Model);
        Assert.NotEqual(expected, Reviewed(edited, path));
        Write("station.json", Drift("South"));
        Assert.NotEqual(expected, Reviewed(committed, path));
    }

    [Fact]
    public void AnUnreadableFileKeepsItsFormatError()
    {
        string path = Write("broken.gis-drift.json", "{ not json");

        Assert.Throws<FormatException>(() => GisDriftReview.Read(path));
    }

    [Fact]
    public void TheReviewedOldValueMustStillBeRevitsValue()
    {
        GisDriftFile file = GisDriftReview.Read(Write("model-a.gis-drift.json", Drift("北改札"))).File;
        var (planned, _) = GisDrift.Plan(file, (_, _, _) => "改札", Standard);
        GisDriftChange change = Assert.Single(planned);

        var (accepted, skipped) = GisDrift.Accept(planned, new[]
        {
            (change.UniqueId, change.Parameter, change.Binding, "旧改札", change.NewValue, "stale old value"),
        });

        Assert.Empty(accepted);
        Assert.Contains("Skipped stale old value", Assert.Single(skipped));

        (accepted, skipped) = GisDrift.Accept(planned, new[]
        {
            (change.UniqueId, change.Parameter, change.Binding, change.OldValue, change.NewValue, "current old value"),
        });

        Assert.Same(change, Assert.Single(accepted));
        Assert.Empty(skipped);
    }

    [Fact]
    public void EveryWritingDriftHandlerChecksTheReviewBeforeItWrites()
    {
        string handlers = File.ReadAllText(Path.Combine(RepoRoot(), "src", "RevitGeoSuite.Shell", "Handlers", "GisDriftHandlers.cs"));

        foreach ((string handler, string write) in new[]
        {
            ("GisDriftApplyHandler", "GisStandardWriter.ApplyDrift("),
            ("GisDriftKeepHandler", "GisKeep.Add("),
            ("GisShapeApplyHandler", "ShapeEditWork.Apply("),
        })
        {
            string body = ClassBody(handlers, handler);
            int verify = body.IndexOf("GisDriftWork.Reviewed(", StringComparison.Ordinal);
            int writes = body.IndexOf(write, StringComparison.Ordinal);
            Assert.True(verify >= 0, $"{handler} does not check the review stamp.");
            Assert.True(writes > verify, $"{handler} writes before it checks the review stamp.");
            Assert.True(body.IndexOf("request.ReviewStamp", StringComparison.Ordinal) >= 0, $"{handler} does not take the stamp from its request.");

            Assert.Contains("ExpectedReviewStamp = ", body, StringComparison.Ordinal);

            // One read of the reviewed path: no second read of the request's path.
            Assert.DoesNotContain("GisDriftWork.Read(request.Path)", body, StringComparison.Ordinal);
            Assert.DoesNotContain("GisDriftWork.ReadFor(doc, request.Path)", body, StringComparison.Ordinal);
        }

        Assert.Contains("ReviewStamp = ", ClassBody(handlers, "GisDriftInspectHandler"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheStaleRefusalIsLocalizedInEnglishAndJapanese()
    {
        string localizer = File.ReadAllText(Path.Combine(RepoRoot(), "src", "RevitGeoSuite.SharedUI", "Localization", "UiLocalizer.cs"));

        MatchCollection texts = Regex.Matches(localizer, "\\[\"GisDrift\\.Refused\\.ReviewStale\"\\] = \"(?<text>[^\"]+)\"");

        Assert.Equal(2, texts.Count);
        Assert.Contains("again", texts[0].Groups["text"].Value, StringComparison.Ordinal);
        Assert.Contains("もう一度", texts[1].Groups["text"].Value, StringComparison.Ordinal);
    }

    private static string ClassBody(string text, string className)
    {
        int start = text.IndexOf($"class {className} ", StringComparison.Ordinal);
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

        throw new InvalidOperationException("Could not locate RevitGeoSuite.sln.");
    }
}
