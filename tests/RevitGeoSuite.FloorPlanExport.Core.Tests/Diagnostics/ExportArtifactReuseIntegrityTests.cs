using System;
using System.IO;
using System.Threading;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Diagnostics;

/// <summary>
/// A changed-views-only export reuses an artifact only when the file on disk is still the one
/// the baseline recorded. A cancelled export that overwrote it in the same folder, before it
/// could save its own baseline, must not leak its content into the next export.
/// </summary>
public sealed class ExportArtifactReuseIntegrityTests : IDisposable
{
    private const string Mode = "PerBuildingGeoPackage";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "revitgeosuite-reuse-integrity-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Cancelled_digest_neither_replaces_the_recorded_hash_nor_reuses_the_file()
    {
        string path = WriteArtifact("building.gpkg", "geometry");
        var snapshot = SnapshotFor(path);
        ExportArtifactReuse.RecordArtifactDigests(snapshot);
        string? original = snapshot.Artifacts[0].ContentSha256;
        File.WriteAllText(path, "new geometry");
        var token = new CancellationToken(canceled: true);

        Assert.Throws<OperationCanceledException>(() => ExportArtifactReuse.RecordArtifactDigests(snapshot, token));
        Assert.Equal(original, snapshot.Artifacts[0].ContentSha256);
        Assert.Throws<OperationCanceledException>(() =>
            ExportArtifactReuse.FindReusableArtifactPath(snapshot, "building", Mode, token));
    }

    [Fact]
    public void Locked_previous_output_is_not_a_reuse_candidate()
    {
        string path = WriteArtifact("building.gpkg", "geometry");
        var snapshot = SnapshotFor(path);
        ExportArtifactReuse.RecordArtifactDigests(snapshot);

        using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Null(ExportArtifactReuse.FindReusableArtifactPath(snapshot, "building", Mode));
    }

    [Fact]
    public void Artifact_overwritten_by_a_cancelled_export_is_not_reused()
    {
        string artifact = WriteArtifact("building.gpkg", "geometry A");
        ExportBaselineSnapshot baselineA = SnapshotFor(artifact);
        ExportArtifactReuse.RecordArtifactDigests(baselineA);

        // Export B rewrites the artifact in the same folder, then is cancelled before it
        // saves its baseline. The model is undone back to A.
        File.WriteAllText(artifact, "geometry B");

        Assert.Null(ExportArtifactReuse.FindReusableArtifactPath(baselineA, "building", Mode));
    }

    [Fact]
    public void Artifact_still_matching_the_baseline_is_reused()
    {
        string artifact = WriteArtifact("building.gpkg", "geometry A");
        ExportBaselineSnapshot baselineA = SnapshotFor(artifact);
        ExportArtifactReuse.RecordArtifactDigests(baselineA);

        Assert.Equal(artifact, ExportArtifactReuse.FindReusableArtifactPath(baselineA, "building", Mode));
    }

    [Fact]
    public void Baseline_without_a_recorded_digest_is_not_trusted()
    {
        string artifact = WriteArtifact("building.gpkg", "geometry B");
        ExportBaselineSnapshot legacyBaseline = SnapshotFor(artifact);

        Assert.Null(ExportArtifactReuse.FindReusableArtifactPath(legacyBaseline, "building", Mode));
    }

    [Fact]
    public void Shapefile_sidecar_overwritten_by_a_cancelled_export_is_not_reused()
    {
        string shp = WriteArtifact("unit.shp", "shp A");
        foreach (string extension in new[] { ".shx", ".dbf", ".prj", ".cpg" })
        {
            File.WriteAllText(Path.ChangeExtension(shp, extension), extension + " A");
        }

        ExportBaselineSnapshot baselineA = SnapshotFor(shp, "PerLayerShapefile", "unit");
        ExportArtifactReuse.RecordArtifactDigests(baselineA);
        File.WriteAllText(Path.ChangeExtension(shp, ".dbf"), ".dbf B");

        Assert.Null(ExportArtifactReuse.FindReusableArtifactPath(baselineA, "unit", "PerLayerShapefile"));
    }

    [Fact]
    public void Recorded_digest_survives_a_baseline_round_trip_and_rebased_publication()
    {
        string staged = WriteArtifact(Path.Combine(".package.staging", "building.gpkg"), "geometry A");
        ExportBaselineSnapshot snapshot = SnapshotFor(staged);
        snapshot.BaselineKey = "project__profile";
        ExportArtifactReuse.RecordArtifactDigests(snapshot);

        string published = Path.Combine(_root, "package", "building.gpkg");
        Directory.CreateDirectory(Path.GetDirectoryName(published)!);
        File.Move(staged, published);
        snapshot.Artifacts[0].OutputFilePath = published;
        var store = new ExportBaselineStore(Path.Combine(_root, "baselines"));
        store.Save(snapshot.BaselineKey, new ExportDiagnosticsReport(), new ExportPackageManifest(), snapshot);

        ExportBaselineSnapshot loaded = store.Load(snapshot.BaselineKey).Snapshot!;
        Assert.Equal(published, ExportArtifactReuse.FindReusableArtifactPath(loaded, "building", Mode));
    }

    private string WriteArtifact(string relativePath, string content)
    {
        string path = Path.Combine(_root, "out", relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static ExportBaselineSnapshot SnapshotFor(string path, string mode = Mode, string key = "building")
    {
        return new ExportBaselineSnapshot
        {
            Views = { new ExportBaselineViewSnapshot { ViewId = 1 } },
            Artifacts =
            {
                new ExportBaselineArtifactSnapshot
                {
                    ArtifactKey = key,
                    PackagingMode = mode,
                    OutputFilePath = path,
                },
            },
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
