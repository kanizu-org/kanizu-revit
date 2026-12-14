using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Export;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Export;

/// <summary>
/// How a floor-plan export ends when it is cancelled or its model stops being the active one:
/// a cancel after the baseline is saved cannot undo the export, and temporary 3D views are
/// removed from the export's own model even after the user switched to another model.
/// </summary>
public sealed class ExportStopAndCommitTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "revitgeosuite-stop-commit-tests", Guid.NewGuid().ToString("N"));

    private sealed class CancelDuringSerialization : List<string>
    {
        private readonly CancellationTokenSource source;

        public CancelDuringSerialization(CancellationTokenSource source) => this.source = source;

        [System.Runtime.Serialization.OnSerializing]
        private void BeforeWrite(System.Runtime.Serialization.StreamingContext context) => source.Cancel();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_while_writing_the_baseline_keeps_every_previous_file(bool existing)
    {
        Directory.CreateDirectory(_root);
        var store = new ExportBaselineStore(_root);
        if (existing)
        {
            store.Save("key", new ExportDiagnosticsReport { SourceModelName = "old" },
                new ExportPackageManifest(), new ExportBaselineSnapshot { BaselineKey = "old" });
        }
        var before = Directory.GetFiles(_root).ToDictionary(path => path, File.ReadAllText);
        using var cts = new CancellationTokenSource();
        var commit = new ExportCommitPoint();
        var report = new ExportDiagnosticsReport { ExportWarnings = new CancelDuringSerialization(cts) };
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ExportBaselineCommit.Run(store, "key", report, new ExportPackageManifest(), null,
                ResultWithPendingBaseline(), persistBaseline: true, commit, cts.Token));
        Assert.True(cts.IsCancellationRequested);
        Assert.False(commit.IsCommitted);
        Assert.Equal(before.Count, Directory.GetFiles(_root).Length);
        foreach (var pair in before)
        {
            Assert.Equal(pair.Value, File.ReadAllText(pair.Key));
        }
    }

    [Fact]
    public void Accepted_cancel_after_the_snapshot_write_restores_all_three_files()
    {
        var store = new ExportBaselineStore(_root);
        store.Save("key", new ExportDiagnosticsReport { SourceModelName = "old" },
            new ExportPackageManifest(), new ExportBaselineSnapshot { BaselineKey = "old" });
        var before = Directory.GetFiles(_root).ToDictionary(path => path, File.ReadAllText);
        using var cts = new CancellationTokenSource();
        var commit = new ExportCommitPoint(() =>
        {
            Assert.NotNull(store.Load("key").Snapshot);
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
        });

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ExportBaselineCommit.Run(store, "key", new ExportDiagnosticsReport(), new ExportPackageManifest(),
                null, ResultWithPendingBaseline(), persistBaseline: true, commit, cts.Token));

        Assert.False(commit.IsCommitted);
        Assert.Equal(before.Count, Directory.GetFiles(_root).Length);
        foreach (var pair in before)
        {
            Assert.Equal(pair.Value, File.ReadAllText(pair.Key));
        }
    }

    [Fact]
    public void Failure_on_last_file_restores_the_manifest_and_diagnostics()
    {
        Directory.CreateDirectory(_root);
        var store = new ExportBaselineStore(_root);
        Directory.CreateDirectory(Path.Combine(_root, "key-snapshot.json"));
        string manifest = Path.Combine(_root, "key-manifest.json");
        File.WriteAllText(manifest, "previous");
        var commit = new ExportCommitPoint();

        var failure = Record.Exception(() =>
            ExportBaselineCommit.Run(store, "key", new ExportDiagnosticsReport(), new ExportPackageManifest(),
                null, ResultWithPendingBaseline(), persistBaseline: true, commit, CancellationToken.None));

        Assert.NotNull(failure);
        Assert.False(commit.IsCommitted);
        Assert.Equal("previous", File.ReadAllText(manifest));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void Cancel_after_the_baseline_is_saved_ends_in_success_with_a_warning()
    {
        var store = new ExportBaselineStore(Path.Combine(_root, "baselines"));
        FloorGeoPackageExportResult result = ResultWithPendingBaseline();
        using var cts = new CancellationTokenSource();
        int committedCalls = 0;

        // The cancel click lands while the diagnostics report is refreshed after the commit.
        var commit = new ExportCommitPoint(() =>
        {
            committedCalls++;
            cts.Cancel();
        });
        ExportBaselineCommit.Run(store, "key", new ExportDiagnosticsReport(), new ExportPackageManifest(), null, result, persistBaseline: true, commit, cts.Token);

        // What the workflow checks once the detached writing returns.
        commit.ThrowIfCancelledBeforeCommit(result, cts.Token);
        commit.ThrowIfCancelledBeforeCommit(result, cts.Token);

        Assert.NotNull(store.Load("key").Snapshot);
        Assert.Equal(1, committedCalls);
        Assert.True(commit.IsCommitted);
        Assert.Single(result.Warnings, warning => warning.IndexOf("Cancel", StringComparison.Ordinal) >= 0);
    }

    [Fact]
    public void Cancel_before_the_baseline_is_saved_cancels_without_replacing_it()
    {
        var store = new ExportBaselineStore(Path.Combine(_root, "baselines"));
        FloorGeoPackageExportResult result = ResultWithPendingBaseline();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int committedCalls = 0;
        var commit = new ExportCommitPoint(() => committedCalls++);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ExportBaselineCommit.Run(store, "key", new ExportDiagnosticsReport(), new ExportPackageManifest(), null, result, persistBaseline: true, commit, cts.Token));

        Assert.Null(store.Load("key").Snapshot);
        Assert.Equal(0, committedCalls);
        Assert.False(commit.IsCommitted);
    }

    [Fact]
    public void Saved_baseline_records_artifact_digests_for_the_next_changed_views_only_export()
    {
        string artifact = Path.Combine(_root, "out", "building.gpkg");
        Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
        File.WriteAllText(artifact, "geometry A");
        var store = new ExportBaselineStore(Path.Combine(_root, "baselines"));
        FloorGeoPackageExportResult result = ResultWithPendingBaseline(artifact);

        ExportBaselineCommit.Run(store, "key", new ExportDiagnosticsReport(), new ExportPackageManifest(), null, result, persistBaseline: true, new ExportCommitPoint(), CancellationToken.None);
        ExportBaselineSnapshot saved = store.Load("key").Snapshot!;

        Assert.Equal(artifact, ExportArtifactReuse.FindReusableArtifactPath(saved, "building", "PerBuildingGeoPackage"));
        File.WriteAllText(artifact, "geometry B");
        Assert.Null(ExportArtifactReuse.FindReusableArtifactPath(saved, "building", "PerBuildingGeoPackage"));
    }

    [Fact]
    public async Task Temp_views_are_removed_from_the_export_model_after_the_user_switched_models()
    {
        var invoker = new ActiveModelGuardedInvoker { ActiveModelIsExportModel = false };
        var stopReason = new OperationCanceledException();
        int cleanups = 0;

        Exception final = await ExportTempViewCleanup.AfterStopAsync(invoker, () => cleanups++, stopReason);

        Assert.Equal(1, cleanups);
        Assert.Same(stopReason, final);
    }

    [Fact]
    public async Task Temp_view_cleanup_failure_is_reported_with_why_the_export_stopped()
    {
        var invoker = new ActiveModelGuardedInvoker();
        var stopReason = new OperationCanceledException();
        var cleanupError = new InvalidOperationException("Revit refused the delete.");

        Exception final = await ExportTempViewCleanup.AfterStopAsync(invoker, () => throw cleanupError, stopReason);

        Assert.IsNotType<OperationCanceledException>(final);
        Assert.Contains("temporary 3D views", final.Message, StringComparison.Ordinal);
        Assert.Contains(cleanupError.Message, final.Message, StringComparison.Ordinal);
        var inner = Assert.IsType<AggregateException>(final.InnerException);
        Assert.Equal(new Exception[] { stopReason, cleanupError }, inner.InnerExceptions.ToArray());
    }

    private static FloorGeoPackageExportResult ResultWithPendingBaseline(string? artifactPath = null)
    {
        var snapshot = new ExportBaselineSnapshot
        {
            BaselineKey = "key",
            Views = { new ExportBaselineViewSnapshot { ViewId = 1 } },
        };
        if (artifactPath != null)
        {
            snapshot.Artifacts.Add(new ExportBaselineArtifactSnapshot
            {
                ArtifactKey = "building",
                PackagingMode = "PerBuildingGeoPackage",
                OutputFilePath = artifactPath,
            });
        }

        var result = new FloorGeoPackageExportResult();
        result.SetPendingBaselineSnapshot(snapshot);
        return result;
    }

    /// <summary>
    /// Mirrors the Revit host: ordinary export callbacks refuse to run once another model is
    /// active, while cleanup callbacks run against the export's own, still open model.
    /// </summary>
    private sealed class ActiveModelGuardedInvoker : IRevitThreadInvoker
    {
        public bool ActiveModelIsExportModel { get; set; } = true;

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            if (!ActiveModelIsExportModel)
            {
                return Task.FromException<T>(new InvalidOperationException("Active Revit model changed."));
            }

            return Task.FromResult(action());
        }

        public Task InvokeCleanupAsync(Action cleanup)
        {
            cleanup();
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
