using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.FloorPlanExport.Core.Handover;
using RevitGeoSuite.FloorPlanExport.Core.Tests.Handover;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Bootstrap;

/// <summary>
/// The reviewed bootstrap sync through the real flow, with a stand-in Revit host whose API-thread work waits
/// in a queue the way ExternalEvent work does, and synthetic bundles on disk. Runs alone because one test
/// changes the process working directory.
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public sealed class BootstrapReviewFlowTests : IDisposable
{
    private readonly string tempDir;
    private readonly string manifestPath;
    private readonly ProjectReviewLedger ledger = new();
    private readonly StandInRevit revit;
    private readonly BootstrapReviewFlow<StandInDocument, string> flow;
    private readonly StandInDocument modelA = new("Station.rvt");
    private readonly StandInDocument modelB = new("Station.rvt");

    public BootstrapReviewFlowTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "RevitGeoSuiteTests", "BootstrapReview_" + Guid.NewGuid().ToString("N"), "bundle");
        Directory.CreateDirectory(Path.Combine(tempDir, "site-map"));
        Directory.CreateDirectory(Path.Combine(tempDir, "gdb-2d"));
        File.WriteAllText(Path.Combine(tempDir, "site-map", "site-map.geojson"), EmptyCollection('a'), Encoding.UTF8);
        File.WriteAllText(Path.Combine(tempDir, "gdb-2d", "1f.geojson"), EmptyCollection('a'), Encoding.UTF8);
        File.WriteAllText(Path.Combine(tempDir, "gdb-2d", "b1f.geojson"), EmptyCollection('a'), Encoding.UTF8);
        manifestPath = Path.Combine(tempDir, "kanizu-bootstrap.json");
        File.WriteAllText(manifestPath, KanizuBootstrapManifestLoaderTests.BuildSampleManifestJson(), Encoding.UTF8);

        revit = new StandInRevit(ledger);
        flow = new BootstrapReviewFlow<StandInDocument, string>(ledger, revit);
        revit.Activate(modelA);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(tempDir)!, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [Fact]
    public async Task Unchanged_review_runs_once_with_the_reviewed_inputs()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        Assert.Equal(modelA.Token, issued.Binding.DocumentId);
        Assert.Empty(revit.Executions);

        string result = await Run(issued.PlanId);

        Assert.Equal("synced " + modelA.Token, result);
        Assert.Single(revit.Executions);
        Assert.Equal("shibuya-station", revit.Executions[0].StationId);
        Assert.Equal(KanizuBootstrapSyncMode.SyncIntoOpenDocument, revit.Executions[0].Options.Mode);
    }

    [Fact]
    public async Task DeletionConsentIsOneUseAndBoundToTheReviewedFingerprint()
    {
        var fixture = new ProjectedHandoverV2Tests.OmissionFixture();
        fixture.Bind("wall", "owned");
        revit.V2Plans = enabled => fixture.Plans(enabled, true);
        var first = await Inspect(Options());
        var enabled = Options();
        enabled.AllowPlannedDeletions = true;
        await AssertRefused(BootstrapReviewFailure.StaleReview, PumpAfter(flow.RunAsync(first.PlanId, manifestPath, enabled)));
        var off = await Inspect(Options());
        var on = await Inspect(enabled);
        Assert.NotEqual(off.Reviewed!.V2PlanFingerprint, on.Reviewed!.V2PlanFingerprint);
        await AssertRefused(BootstrapReviewFailure.PlanExpired, Run(off.PlanId));
        Assert.Empty(revit.Executions);
        string fingerprint = ProjectedHandoverV2Planner.ComputePlanFingerprint(on.Plan.V2HandoverPlans);
        fixture.Live.Clear();
        enabled.AllowPlannedDeletions = false;
        await Run(on.PlanId);
        Assert.Equal(fingerprint, revit.ExecutedFingerprint);
        Assert.True(Assert.Single(revit.Executions).Options.AllowPlannedDeletions);
    }

    [Fact]
    public async Task BlockedPreviewRetiresPreviousIdAndNeverIssuesOne()
    {
        var first = await Inspect(Options());
        var fixture = new ProjectedHandoverV2Tests.OmissionFixture();
        fixture.DeliverHost("slab");
        fixture.Bind("void", "dependent");
        revit.V2Plans = enabled => fixture.Plans(enabled, true);
        var blocked = await Inspect(Options());
        Assert.True(blocked.Plan.RequiresPlannedDeletionsToApply);
        Assert.False(blocked.CanApply);
        Assert.Null(blocked.Reviewed);
        Assert.Empty(blocked.PlanId);
        Assert.Equal(modelA.Token, blocked.Binding.DocumentId);
        await AssertRefused(BootstrapReviewFailure.PlanExpired, Run(first.PlanId));
        var refusal = await Assert.ThrowsAsync<BootstrapReviewRefusedException>(() => flow.RunAsync(blocked.PlanId));
        Assert.Equal(BootstrapReviewFailure.PlanExpired, refusal.Failure);
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task Moving_between_views_of_the_same_document_keeps_the_review()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        revit.Activate(modelA);
        revit.Activate(modelA);

        await Run(issued.PlanId);
        Assert.Single(revit.Executions);
    }

    [Fact]
    public async Task Inspect_queued_for_A_refuses_when_B_is_active_by_the_time_it_runs()
    {
        BootstrapReviewBinding seen = Snapshot();
        Task<BootstrapReviewIssued> inspect = flow.InspectAsync(manifestPath, Options(), seen);

        revit.Activate(modelB);
        revit.Pump();

        await AssertRefused(BootstrapReviewFailure.DocumentChanged, inspect);
        Assert.Equal(0, revit.Plans);
    }

    [Fact]
    public async Task Run_queued_for_A_refuses_when_B_is_active_by_the_time_it_runs()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        Task<string> run = flow.RunAsync(issued.PlanId);

        revit.Activate(modelB);
        revit.Pump();

        await AssertRefused(BootstrapReviewFailure.DocumentChanged, run);
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task Switching_away_and_back_invalidates_the_earlier_review()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        revit.Activate(modelB);
        revit.Activate(modelA);

        await AssertRefused(BootstrapReviewFailure.DocumentChanged, Run(issued.PlanId));
        Assert.Empty(revit.Executions);

        BootstrapReviewIssued again = await Inspect(Options());
        await Run(again.PlanId);
        Assert.Single(revit.Executions);
    }

    [Fact]
    public async Task Close_and_reopen_gets_a_new_token_and_refuses_the_old_review()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        revit.Close(modelA);
        StandInDocument reopened = new(modelA.Title);
        revit.Activate(reopened);

        Assert.NotEqual(modelA.Token, reopened.Token);
        await AssertRefused(BootstrapReviewFailure.DocumentChanged, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task Same_title_documents_are_different_projects()
    {
        Assert.Equal(modelA.Title, modelB.Title);
        BootstrapReviewIssued issued = await Inspect(Options());

        revit.Activate(modelB);

        await AssertRefused(BootstrapReviewFailure.DocumentChanged, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("undo")]
    [InlineData("redo")]
    [InlineData("saveAs")]
    public async Task Any_change_to_the_bound_model_makes_the_review_stale(string change)
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        if (change == "saveAs")
        {
            ledger.NoteSavedAs();
        }
        else
        {
            // Edits, undo and redo all raise DocumentChanged; the observer advances before any element filter.
            ledger.NoteModelChanged();
        }

        await AssertRefused(BootstrapReviewFailure.StaleReview, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task Inspect_refuses_a_revision_the_client_saw_before_an_edit()
    {
        BootstrapReviewBinding seen = Snapshot();
        ledger.NoteModelChanged();

        await AssertRefused(BootstrapReviewFailure.StaleReview, PumpAfter(flow.InspectAsync(manifestPath, Options(), seen)));
        Assert.Equal(0, revit.Plans);
    }

    [Fact]
    public async Task An_edit_between_planning_and_issuing_refuses_the_inspection()
    {
        BootstrapReviewBinding seen = Snapshot();
        revit.AfterPlan = () => ledger.NoteModelChanged();

        await AssertRefused(BootstrapReviewFailure.StaleReview, PumpAfter(flow.InspectAsync(manifestPath, Options(), seen)));
    }

    [Fact]
    public async Task Duplicate_submission_applies_once()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        Task<string> first = flow.RunAsync(issued.PlanId);
        Task<string> second = flow.RunAsync(issued.PlanId);
        revit.Pump();

        await first;
        await AssertRefused(BootstrapReviewFailure.PlanExpired, second);
        Assert.Single(revit.Executions);
    }

    [Theory]
    [InlineData("site-map/site-map.geojson")]
    [InlineData("gdb-2d/b1f.geojson")]
    [InlineData("kanizu-bootstrap.json")]
    public async Task Same_length_replacement_of_an_input_refuses_the_run(string relative)
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        string path = Path.Combine(tempDir, relative);
        byte[] before = File.ReadAllBytes(path);
        byte[] after = (byte[])before.Clone();
        int at = Array.LastIndexOf(after, (byte)(relative.EndsWith(".json", StringComparison.Ordinal) ? ' ' : 'a'));
        Assert.True(at >= 0);
        after[at] = (byte)(after[at] == (byte)' ' ? '\t' : 'b');
        File.WriteAllBytes(path, after);
        Assert.Equal(before.Length, new FileInfo(path).Length);

        await AssertRefused(BootstrapReviewFailure.SourceChanged, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task A_changed_output_destination_refuses_the_run()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        string output = issued.Plan.SiteMapDxfPlan.OutputDxfPath;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, "0\nEOF\n");

        await AssertRefused(BootstrapReviewFailure.SourceChanged, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task A_new_legacy_link_sidecar_refuses_the_run()
    {
        Directory.CreateDirectory(Path.Combine(tempDir, "handover"));
        File.WriteAllText(Path.Combine(tempDir, "handover", "station-shell.v2.json"), "{}");
        BootstrapReviewIssued issued = await Inspect(Options());

        File.WriteAllText(Path.Combine(tempDir, "handover", "old.shell-import.json"), "{}");

        await AssertRefused(BootstrapReviewFailure.SourceChanged, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task An_edited_option_requires_another_inspection()
    {
        KanizuBootstrapSyncOptions reviewed = Options();
        BootstrapReviewIssued issued = await Inspect(reviewed);
        KanizuBootstrapSyncOptions edited = Options();
        edited.AllowReanchor = true;

        await AssertRefused(BootstrapReviewFailure.StaleReview, PumpAfter(flow.RunAsync(issued.PlanId, manifestPath, edited)));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task Echoing_the_reviewed_options_runs_and_later_caller_edits_cannot_reach_the_record()
    {
        KanizuBootstrapSyncOptions reviewed = Options();
        BootstrapReviewIssued issued = await Inspect(reviewed);
        reviewed.AllowProjectAdoption = true;
        reviewed.ContextBuildingsOptions.MaxBuildings = 1;

        await PumpAfter(flow.RunAsync(issued.PlanId, manifestPath, Options()));

        Assert.Single(revit.Executions);
        Assert.False(revit.Executions[0].Options.AllowProjectAdoption);
        Assert.Equal(ContextBuildingsPlanOptions.DefaultMaxBuildings, revit.Executions[0].Options.ContextBuildingsOptions.MaxBuildings);
    }

    [Fact]
    public async Task A_different_manifest_path_refuses_the_run()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        await AssertRefused(
            BootstrapReviewFailure.SourceChanged,
            PumpAfter(flow.RunAsync(issued.PlanId, Path.Combine(tempDir, "other.json"), Options())));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task A_superseding_inspection_expires_the_earlier_plan()
    {
        BootstrapReviewIssued first = await Inspect(Options());
        BootstrapReviewIssued second = await Inspect(Options());
        Assert.NotEqual(first.PlanId, second.PlanId);

        await AssertRefused(BootstrapReviewFailure.PlanExpired, Run(first.PlanId));
        await Run(second.PlanId);
        Assert.Single(revit.Executions);
    }

    [Fact]
    public async Task Closing_the_window_expires_the_plan()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        ledger.ExpirePlans();

        await AssertRefused(BootstrapReviewFailure.PlanExpired, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-plan")]
    public async Task A_missing_or_unknown_plan_is_expired(string? planId)
    {
        await AssertRefused(BootstrapReviewFailure.PlanExpired, PumpAfterLazy(() => flow.RunAsync(planId)));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task No_active_project_refuses_without_mutating()
    {
        BootstrapReviewIssued issued = await Inspect(Options());

        revit.Close(modelA);
        Task<string> run = flow.RunAsync(issued.PlanId);
        revit.Pump();

        await AssertRefused(BootstrapReviewFailure.DocumentChanged, run);
        Assert.Empty(revit.Executions);
        Assert.Null(ledger.ActiveDocumentId);
    }

    [Fact]
    public void Failure_codes_are_stable()
    {
        Assert.Equal("BOOTSTRAP_REVIEW_STALE", BootstrapReviewCodes.For(BootstrapReviewFailure.StaleReview));
        Assert.Equal("BOOTSTRAP_DOCUMENT_CHANGED", BootstrapReviewCodes.For(BootstrapReviewFailure.DocumentChanged));
        Assert.Equal("BOOTSTRAP_SOURCE_CHANGED", BootstrapReviewCodes.For(BootstrapReviewFailure.SourceChanged));
        Assert.Equal("BOOTSTRAP_PLAN_EXPIRED", BootstrapReviewCodes.For(BootstrapReviewFailure.PlanExpired));
        foreach (BootstrapReviewFailure failure in Enum.GetValues(typeof(BootstrapReviewFailure)))
        {
            Assert.Contains("again", BootstrapReviewRefusedException.FallbackText(failure), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_relative_output_directory_is_applied_where_it_was_reviewed_after_the_working_directory_changes()
    {
        string original = Environment.CurrentDirectory;
        string reviewedCwd = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(tempDir)!, "cwd-reviewed")).FullName;
        string laterCwd = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(tempDir)!, "cwd-later")).FullName;
        try
        {
            Environment.CurrentDirectory = reviewedCwd;
            KanizuBootstrapSyncOptions options = Options();
            options.DxfOutputDirectory = "dxf-out";
            BootstrapReviewIssued issued = await Inspect(options);
            string reviewed = issued.Plan.DxfOutputDirectory;
            Assert.Equal(Path.Combine(reviewedCwd, "dxf-out"), reviewed);

            Environment.CurrentDirectory = laterCwd;
            await Run(issued.PlanId);

            Execution execution = Assert.Single(revit.Executions);
            Assert.Equal(reviewed, execution.Options.DxfOutputDirectory);
            Assert.Equal(reviewed, KanizuBootstrapSyncPlanner.ResolveDxfOutputDirectory(tempDir, execution.Options.DxfOutputDirectory));
        }
        finally
        {
            Environment.CurrentDirectory = original;
        }
    }

    [Fact]
    public async Task An_echoed_relative_output_directory_that_now_resolves_elsewhere_is_refused()
    {
        string original = Environment.CurrentDirectory;
        string reviewedCwd = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(tempDir)!, "cwd-reviewed")).FullName;
        string laterCwd = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(tempDir)!, "cwd-later")).FullName;
        try
        {
            Environment.CurrentDirectory = reviewedCwd;
            KanizuBootstrapSyncOptions options = Options();
            options.DxfOutputDirectory = "dxf-out";
            BootstrapReviewIssued issued = await Inspect(options);

            Environment.CurrentDirectory = laterCwd;
            await AssertRefused(BootstrapReviewFailure.StaleReview, PumpAfter(flow.RunAsync(issued.PlanId, manifestPath, options)));
            Assert.Empty(revit.Executions);
        }
        finally
        {
            Environment.CurrentDirectory = original;
        }
    }

    [Fact]
    public async Task Echoing_the_reviewed_absolute_output_directory_runs()
    {
        string original = Environment.CurrentDirectory;
        string reviewedCwd = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(tempDir)!, "cwd-reviewed")).FullName;
        try
        {
            Environment.CurrentDirectory = reviewedCwd;
            KanizuBootstrapSyncOptions options = Options();
            options.DxfOutputDirectory = "dxf-out";
            BootstrapReviewIssued issued = await Inspect(options);

            KanizuBootstrapSyncOptions echoed = Options();
            echoed.DxfOutputDirectory = issued.Plan.DxfOutputDirectory;
            await PumpAfter(flow.RunAsync(issued.PlanId, manifestPath, echoed));
            Assert.Single(revit.Executions);
        }
        finally
        {
            Environment.CurrentDirectory = original;
        }
    }

    [Fact]
    public async Task A_slow_older_inspection_cannot_replace_a_newer_review()
    {
        Task<BootstrapReviewIssued> older = flow.InspectAsync(manifestPath, Options(), Snapshot());
        Task<BootstrapReviewIssued> newer = flow.InspectAsync(manifestPath, Options(), Snapshot());

        revit.PumpNewest();
        BootstrapReviewIssued issued = await newer;
        revit.Pump();

        await AssertRefused(BootstrapReviewFailure.PlanExpired, older);
        await Run(issued.PlanId);
        Assert.Single(revit.Executions);
    }

    [Fact]
    public async Task Closing_the_window_retires_an_inspection_still_in_flight()
    {
        Task<BootstrapReviewIssued> inFlight = flow.InspectAsync(manifestPath, Options(), Snapshot());

        ledger.ExpirePlans();

        await AssertRefused(BootstrapReviewFailure.PlanExpired, PumpAfter(inFlight));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task A_failed_newer_inspection_still_retires_the_earlier_plan()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        BootstrapReviewBinding stale = new(ledger.ActiveDocumentId!, ledger.Revision - 1);

        await AssertRefused(BootstrapReviewFailure.StaleReview, PumpAfter(flow.InspectAsync(manifestPath, Options(), stale)));

        await AssertRefused(BootstrapReviewFailure.PlanExpired, Run(issued.PlanId));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task A_run_still_queued_when_a_newer_inspection_arrives_is_refused()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        Task<string> queuedRun = flow.RunAsync(issued.PlanId);
        Task<BootstrapReviewIssued> newer = flow.InspectAsync(manifestPath, Options(), Snapshot());

        revit.Pump();

        await AssertRefused(BootstrapReviewFailure.PlanExpired, queuedRun);
        await newer;
        Assert.Empty(revit.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_manifest_replaced_during_the_run_is_not_what_the_sync_reads(bool byRename)
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        string replacement = KanizuBootstrapManifestLoaderTests.BuildSampleManifestJson().Replace("shibuya-station", "other-station");
        string? stationRead = null;
        bool replaced = false;
        revit.DuringExecute = _ =>
        {
            replaced = TryReplace(manifestPath, replacement, byRename);
            stationRead = KanizuBootstrapManifestLoader.Load(manifestPath).Manifest.StationId;
        };

        await Run(issued.PlanId);

        Assert.Equal("shibuya-station", stationRead);
        Assert.True(replaced || RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.False(replaced);
        }
    }

    [Fact]
    public async Task A_geojson_replaced_during_the_run_is_not_what_the_sync_stages()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        string siteMap = Path.Combine(tempDir, "site-map", "site-map.geojson");
        BootstrapDxfPlanResult? staged = null;
        revit.DuringExecute = _ =>
        {
            TryReplace(siteMap, "not geojson", byRename: true);
            staged = KanizuBootstrapDxfPlanner.PlanFromGeoJsonFile(siteMap, BootstrapDxfKind.SiteMap);
        };

        await Run(issued.PlanId);

        Assert.NotNull(staged);
        Assert.True(staged!.IsEmpty);
    }

    [Fact]
    public async Task A_legacy_sidecar_added_during_the_run_is_not_scanned()
    {
        string handover = Path.Combine(tempDir, "handover", "station-shell.v2.json");
        Directory.CreateDirectory(Path.GetDirectoryName(handover)!);
        File.WriteAllText(handover, "{}");
        BootstrapReviewIssued issued = await Inspect(Options());
        Exception? scanFailure = null;
        revit.DuringExecute = loaded =>
        {
            File.WriteAllText(Path.Combine(tempDir, "handover", "old.shell-import.json"), "{}");
            scanFailure = Record.Exception(() => KanizuBootstrapLegacySidecarMigrator.ResolveShellLink(
                modelOwnedLinkJson: null,
                handover,
                loaded.Manifest,
                isExistingProjectSync: true,
                _ => null));
        };

        await Run(issued.PlanId);

        Assert.Null(scanFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_output_replaced_after_the_run_was_verified_is_not_overwritten(bool existedAtReview)
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        string output = issued.Plan.SiteMapDxfPlan.OutputDxfPath;
        if (existedAtReview)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, "0\nREVIEWED\n");
            issued = await Inspect(Options());
        }

        revit.DuringExecute = _ =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, "0\nSOMEONE ELSE\n");
            using KanizuBootstrapExternalDxfStage stage = new(tempDir);
            stage.StageWriteText(output, "0\nPLANNED\n");
        };

        await AssertRefused(BootstrapReviewFailure.SourceChanged, Run(issued.PlanId));
        Assert.Equal("0\nSOMEONE ELSE\n", File.ReadAllText(output));
        Assert.Empty(revit.Executions);
    }

    [Fact]
    public async Task An_unchanged_output_is_staged_during_the_run()
    {
        BootstrapReviewIssued issued = await Inspect(Options());
        string output = issued.Plan.SiteMapDxfPlan.OutputDxfPath;
        revit.DuringExecute = _ =>
        {
            using KanizuBootstrapExternalDxfStage stage = new(tempDir);
            stage.StageWriteText(output, "0\nPLANNED\n");
            stage.CommitAfter(null);
        };

        await Run(issued.PlanId);

        Assert.Equal("0\nPLANNED\n", File.ReadAllText(output));
        Assert.Single(revit.Executions);
    }

    private static bool TryReplace(string path, string content, bool byRename)
    {
        try
        {
            if (byRename)
            {
                string temp = path + ".incoming";
                File.WriteAllText(temp, content, Encoding.UTF8);
                File.Replace(temp, path, destinationBackupFileName: null);
            }
            else
            {
                File.WriteAllText(path, content, Encoding.UTF8);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static KanizuBootstrapSyncOptions Options() => new()
    {
        IncludeShellImport = false,
        IncludeVerticalImport = false,
        IncludeContextBuildings3D = false,
    };

    private static string EmptyCollection(char filler) =>
        "{\"type\":\"FeatureCollection\",\"features\":[],\"note\":\"" + new string(filler, 8) + "\"}";

    private BootstrapReviewBinding Snapshot() => new(ledger.ActiveDocumentId!, ledger.Revision);

    private Task<BootstrapReviewIssued> Inspect(KanizuBootstrapSyncOptions options) =>
        PumpAfter(flow.InspectAsync(manifestPath, options, Snapshot()));

    private Task<string> Run(string planId) => PumpAfter(flow.RunAsync(planId));

    private async Task<T> PumpAfter<T>(Task<T> task)
    {
        await Task.Yield();
        revit.Pump();
        return await task;
    }

    private Task<T> PumpAfterLazy<T>(Func<Task<T>> start)
    {
        try
        {
            return PumpAfter(start());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private static async Task AssertRefused<T>(BootstrapReviewFailure expected, Task<T> task)
    {
        BootstrapReviewRefusedException refused = await Assert.ThrowsAsync<BootstrapReviewRefusedException>(() => task);
        Assert.Equal(expected, refused.Failure);
        Assert.Equal(BootstrapReviewCodes.For(expected), refused.Code);
    }

    private sealed class StandInDocument
    {
        public StandInDocument(string title) => Title = title;

        public string Title { get; }

        public string Token { get; } = Guid.NewGuid().ToString("N");
    }

    private sealed class Execution
    {
        public Execution(string documentId, string stationId, KanizuBootstrapSyncOptions options)
        {
            DocumentId = documentId;
            StationId = stationId;
            Options = options;
        }

        public string DocumentId { get; }

        public string StationId { get; }

        public KanizuBootstrapSyncOptions Options { get; }
    }

    /// <summary>API-thread work waits until <see cref="Pump"/>, like ExternalEvent work waits for Revit.</summary>
    private sealed class StandInRevit : IBootstrapReviewHost<StandInDocument, string>
    {
        private readonly ProjectReviewLedger ledger;
        private readonly List<Action> queue = new();
        private StandInDocument? active;

        public StandInRevit(ProjectReviewLedger ledger) => this.ledger = ledger;

        public List<Execution> Executions { get; } = new();

        public int Plans { get; private set; }

        public Action? AfterPlan { get; set; }
        public Func<bool, IReadOnlyList<ProjectedHandoverV2Plan>>? V2Plans { get; set; }
        public string? ExecutedFingerprint { get; private set; }

        /// <summary>Runs inside <see cref="Execute"/>, where the real coordinator reads inputs and stages outputs.</summary>
        public Action<LoadedKanizuBootstrap>? DuringExecute { get; set; }

        /// <summary>ViewActivated or the idle check seeing this document.</summary>
        public void Activate(StandInDocument document)
        {
            active = document;
            ledger.Observe(document.Token);
        }

        public void Close(StandInDocument document)
        {
            if (ReferenceEquals(active, document))
            {
                active = null;
            }

            ledger.NoteDocumentClosed();
        }

        public void Pump()
        {
            while (queue.Count > 0)
            {
                Action next = queue[0];
                queue.RemoveAt(0);
                next();
            }
        }

        /// <summary>Runs only the most recently queued work, as when Revit services a later request first.</summary>
        public void PumpNewest()
        {
            Action next = queue[queue.Count - 1];
            queue.RemoveAt(queue.Count - 1);
            next();
        }

        public Task<T> OnApiThreadAsync<T>(Func<StandInDocument?, T> work)
        {
            TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() =>
            {
                try
                {
                    tcs.TrySetResult(work(active));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public string Identify(StandInDocument document) => document.Token;

        public KanizuBootstrapSyncPlan Plan(StandInDocument document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options)
        {
            Plans++;
            KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.PreviewSyncIntoOpenDocument(loaded, options, new KanizuBootstrapExistingDocumentState());
            AfterPlan?.Invoke();
            return V2Plans is null ? plan : plan.WithV2Plans(V2Plans(options.AllowPlannedDeletions));
        }

        public string Execute(StandInDocument document, LoadedKanizuBootstrap loaded, KanizuBootstrapSyncOptions options, string? expectedReviewedV2PlanFingerprint)
        {
            ExecutedFingerprint = expectedReviewedV2PlanFingerprint;
            DuringExecute?.Invoke(loaded);
            Executions.Add(new Execution(document.Token, loaded.Manifest.StationId, options));
            return "synced " + document.Token;
        }
    }
}

/// <summary>Tests that change process-wide state such as the working directory run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWorkingDirectoryCollection
{
    public const string Name = "Process working directory";
}
