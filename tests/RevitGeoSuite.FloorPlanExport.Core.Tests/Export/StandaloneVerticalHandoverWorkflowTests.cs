using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.Verticals.Geometry;
using RevitGeoSuite.Verticals.Handover;
using RevitGeoSuite.Verticals.Specs;
using Xunit;

namespace RevitGeoSuite.FloorPlanExport.Core.Tests.Export;

/// <summary>
/// End-to-end synthetic workflow coverage for standalone vertical-circulation handover publication:
/// cancellation/failure at any pre-commit stage leaves public files and durable lineage untouched,
/// empty/skipped-success exports withdraw owned stale files only at commit while preserving lineage
/// and foreign files, and <see cref="ExportPackageService"/> copies the exact committed bytes rather
/// than rereading the public file after lock release.
/// </summary>
public sealed class StandaloneVerticalHandoverWorkflowTests : IDisposable
{
    private const string ModelA = "8d7f3c1e-2b4a-4f1e-9a51-0d3c2e1f4b6a";
    private const string ModelB = "0b9a5e7c-1d2f-4a3b-8c4d-5e6f7a8b9c0d";
    private const uint Epsg = 6677;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "fpe-standalone-vc-workflow-tests",
        Guid.NewGuid().ToString("N"));

    private string OutputDir => Path.Combine(_root, "output");
    private string BaselineDir => Path.Combine(_root, "baselines");
    private string SidecarPath => Path.Combine(OutputDir, VerticalCirculationHandoverV2Exporter.DefaultFileName);
    private VerticalHandoverV2LineageStore Store => VerticalHandoverV2LineageStore.At(OutputDir);

    public StandaloneVerticalHandoverWorkflowTests()
    {
        Directory.CreateDirectory(OutputDir);
        Directory.CreateDirectory(BaselineDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static VerticalHandoverV2Options Options(string model = ModelA) => new()
    {
        Epsg = Epsg,
        StationName = "Synthetic Tower",
        Model = model,
    };

    private static VerticalHandoverStairInput[] Stairs(double length = 6d) => new[]
    {
        new VerticalHandoverStairInput(
            "m|st-1|0",
            new StairSpec(
                "m|st-1|0",
                "L1",
                0d,
                "L2",
                3.6d,
                new[]
                {
                    new StairRunSpec(
                        "m|st-1|0-run1",
                        new[] { new VerticalPoint2D(0d, 1d), new VerticalPoint2D(length, 1d) },
                        VerticalPolygon2D.FromRectangle(0d, 0d, length, 2d),
                        2d,
                        0d,
                        3.6d,
                        18,
                        length / 18d),
                },
                Array.Empty<StairLandingSpec>()),
            "1F",
            "2F"),
    };

    private FloorGeoPackageExportResult RunWorkflow(
        double? stairLength,
        string model = ModelA,
        bool generatePackage = true,
        bool generateDiagnostics = true,
        bool persistBaseline = true,
        Action<FloorGeoPackageExportResult>? afterWrite = null,
        Action<ExportDiagnosticsReport>? onDiagnostics = null,
        Action<ExportPackageResult>? onPackageBuilt = null,
        Action? onCommitCallback = null,
        Action<string>? onOutputWritten = null,
        CancellationToken cancellationToken = default,
        Func<FloorGeoPackageExportResult, VerticalHandoverV2StandalonePlan>? customPlanFactory = null,
        string? baselineKey = null,
        string? packageName = null)
    {
        var packageService = new ExportPackageService();
        var baselineStore = new ExportBaselineStore(BaselineDir);
        var commit = new ExportCommitPoint(onCommitCallback);

        return StandaloneExportCompletion.Run(
            writePreparedExport: ct =>
            {
                ct.ThrowIfCancellationRequested();
                string gpkgName = $"tower-{baselineKey ?? "key"}.gpkg";
                string gpkgPath = Path.Combine(OutputDir, gpkgName);
                File.WriteAllText(gpkgPath, $"gpkg-{model}-{stairLength?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "empty"}");

                var result = new FloorGeoPackageExportResult();
                result.AddArtifactResult(new ExportArtifactResult(
                    "building",
                    gpkgName,
                    gpkgPath,
                    PackagingMode.PerBuildingGeoPackage,
                    ArtifactDisposition.Written,
                    new[] { 1L },
                    new[] { "1F" },
                    new[] { "L1" },
                    new[] { "unit" },
                    1));

                VerticalHandoverV2StandalonePlan plan;
                if (customPlanFactory != null)
                {
                    plan = customPlanFactory(result);
                }
                else if (stairLength.HasValue)
                {
                    var prepWarnings = new List<string>();
                    plan = VerticalHandoverV2SidecarWriter.PrepareStandalone(
                        SidecarPath,
                        Options(model),
                        prepWarnings,
                        stairs: Stairs(stairLength.Value));
                    result.AddWarnings(prepWarnings);
                }
                else
                {
                    plan = VerticalHandoverV2StandalonePlan.Empty(SidecarPath);
                }

                result.SetPendingStandaloneVerticalCirculation(plan);
                result.SetPendingBaselineSnapshot(new ExportBaselineSnapshot
                {
                    BaselineKey = baselineKey ?? "key",
                    Views = { new ExportBaselineViewSnapshot { ViewId = 1 } },
                    Artifacts =
                    {
                        new ExportBaselineArtifactSnapshot
                        {
                            ArtifactKey = "building",
                            PackagingMode = "PerBuildingGeoPackage",
                            OutputFilePath = gpkgPath,
                        },
                    },
                });
                afterWrite?.Invoke(result);
                return result;
            },
            buildDiagnosticsReport: (result, _) =>
            {
                var report = new ExportDiagnosticsReport
                {
                    SourceModelName = "Synthetic Tower",
                    ExportWarnings = result.Warnings.ToList(),
                };
                onDiagnostics?.Invoke(report);
                return report;
            },
            buildPackage: (report, result, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                string? pkgDir = null;
                string? manifestPath = null;
                var manifest = new ExportPackageManifest
                {
                    SourceModelName = "Synthetic Tower",
                };
                if (generatePackage)
                {
                    pkgDir = Path.Combine(OutputDir, packageName ?? $"handoff-package-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(pkgDir);
                    manifest.PackageDirectory = pkgDir;
                    manifestPath = Path.Combine(pkgDir, "package-manifest.json");
                    manifest.Files.Add(new ExportPackageManifestFile
                    {
                        Kind = "manifest",
                        RelativePath = "package-manifest.json",
                        OutputFilePath = manifestPath,
                    });
                    if (!string.IsNullOrWhiteSpace(result.DiagnosticsReportPath) && File.Exists(result.DiagnosticsReportPath))
                    {
                        string packagedDiag = Path.Combine(pkgDir, Path.GetFileName(result.DiagnosticsReportPath));
                        File.Copy(result.DiagnosticsReportPath, packagedDiag, overwrite: true);
                    }

                    File.WriteAllText(Path.Combine(pkgDir, "qa-report.json"), JsonConvert.SerializeObject(new { Warnings = report.ExportWarnings }, Formatting.Indented));
                    File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest, Formatting.Indented));
                }

                var pkgResult = new ExportPackageResult(manifest, pkgDir, manifestPath, validationResult: null);
                onPackageBuilt?.Invoke(pkgResult);
                return pkgResult;
            },
            packageService: packageService,
            baselineStore: baselineStore,
            outputDirectory: OutputDir,
            baselineKey: baselineKey ?? "key",
            fallbackViewCount: 1,
            generateDiagnosticsReport: generateDiagnostics,
            persistBaseline: persistBaseline,
            commit: commit,
            onOutputWritten: onOutputWritten,
            cancellationToken: cancellationToken);
    }

    private VerticalHandoverV2Document ReadPublic() =>
        VerticalHandoverV2Lineage.ReadVerified(SidecarPath, out _);

    [Fact]
    public void CancelRightAfterArtifactWrite_DoesNotCommitSidecarOrLineage_AndNextSuccessUsesTrueParent()
    {
        RunWorkflow(stairLength: 6d, generatePackage: false);
        VerticalHandoverV2Document accepted = ReadPublic();
        Assert.Equal(1UL, accepted.Seq);

        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RunWorkflow(
                stairLength: 7d,
                generatePackage: false,
                afterWrite: _ => cts.Cancel(),
                cancellationToken: cts.Token));

        Assert.Equal(1UL, ReadPublic().Seq);
        Assert.Equal(accepted.HandoverId, ReadPublic().HandoverId);
        Assert.Equal(1UL, Store.Read(ModelA).Document!.Seq);

        RunWorkflow(stairLength: 8d, generatePackage: false);
        VerticalHandoverV2Document next = ReadPublic();
        Assert.Equal(2UL, next.Seq);
        Assert.Equal(accepted.HandoverId, next.ParentHandoverId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelOrFailDuringDiagnostics_DoesNotCommitSidecarOrLineage(bool cancel)
    {
        RunWorkflow(stairLength: 6d, generatePackage: false);
        VerticalHandoverV2Document accepted = ReadPublic();

        using var cts = new CancellationTokenSource();
        Exception? ex = Record.Exception(() =>
            RunWorkflow(
                stairLength: 7d,
                generatePackage: false,
                onDiagnostics: _ =>
                {
                    if (cancel)
                    {
                        cts.Cancel();
                    }
                    else
                    {
                        throw new InvalidOperationException("Diagnostics builder failure.");
                    }
                },
                cancellationToken: cts.Token));

        Assert.NotNull(ex);
        if (cancel)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(ex);
        }

        Assert.Equal(1UL, ReadPublic().Seq);
        Assert.Equal(accepted.HandoverId, Store.Read(ModelA).Document!.HandoverId);

        RunWorkflow(stairLength: 8d, generatePackage: false);
        VerticalHandoverV2Document next = ReadPublic();
        Assert.Equal(2UL, next.Seq);
        Assert.Equal(accepted.HandoverId, next.ParentHandoverId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelOrFailDuringPackageBuild_DoesNotCommitSidecarOrLineage(bool cancel)
    {
        RunWorkflow(stairLength: 6d, generatePackage: true);
        VerticalHandoverV2Document accepted = ReadPublic();

        string? failedPkgDir = null;
        using var cts = new CancellationTokenSource();
        Exception? ex = Record.Exception(() =>
            RunWorkflow(
                stairLength: 7d,
                generatePackage: true,
                onPackageBuilt: pkg =>
                {
                    failedPkgDir = pkg.PackageDirectory;
                    if (cancel)
                    {
                        cts.Cancel();
                    }
                    else
                    {
                        throw new IOException("Package build failed.");
                    }
                },
                cancellationToken: cts.Token));

        Assert.NotNull(ex);
        Assert.Equal(1UL, ReadPublic().Seq);
        Assert.Equal(accepted.HandoverId, Store.Read(ModelA).Document!.HandoverId);
        Assert.NotNull(failedPkgDir);
        Assert.False(File.Exists(Path.Combine(failedPkgDir!, VerticalCirculationHandoverV2Exporter.DefaultFileName)));

        RunWorkflow(stairLength: 8d, generatePackage: true);
        VerticalHandoverV2Document next = ReadPublic();
        Assert.Equal(2UL, next.Seq);
        Assert.Equal(accepted.HandoverId, next.ParentHandoverId);
    }

    [Fact]
    public void AcceptedCancelAtBaselineCommitPoint_RollsBackBaselineAndDoesNotCommitSidecarOrLineage()
    {
        RunWorkflow(stairLength: 6d, generatePackage: true);
        VerticalHandoverV2Document accepted = ReadPublic();
        var baselineStore = new ExportBaselineStore(BaselineDir);
        var baselineFilesBefore = Directory.GetFiles(BaselineDir).ToDictionary(p => p, File.ReadAllText);

        string? cancelledPkgDir = null;
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RunWorkflow(
                stairLength: 7d,
                generatePackage: true,
                onPackageBuilt: pkg => cancelledPkgDir = pkg.PackageDirectory,
                onCommitCallback: () =>
                {
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                },
                cancellationToken: cts.Token));

        // Baseline files rolled back cleanly.
        Assert.Equal(baselineFilesBefore.Count, Directory.GetFiles(BaselineDir).Length);
        foreach (KeyValuePair<string, string> entry in baselineFilesBefore)
        {
            Assert.Equal(entry.Value, File.ReadAllText(entry.Key));
        }

        // Neither public sidecar, lineage store, nor package received seq 2.
        Assert.Equal(1UL, ReadPublic().Seq);
        Assert.Equal(accepted.HandoverId, Store.Read(ModelA).Document!.HandoverId);
        Assert.False(File.Exists(Path.Combine(cancelledPkgDir!, VerticalCirculationHandoverV2Exporter.DefaultFileName)));

        // Next successful export publishes seq 2 with parent = seq 1.
        RunWorkflow(stairLength: 8d, generatePackage: true);
        VerticalHandoverV2Document next = ReadPublic();
        Assert.Equal(2UL, next.Seq);
        Assert.Equal(accepted.HandoverId, next.ParentHandoverId);
    }

    [Fact]
    public void CompetingWriterCommitsWhileWorkflowInProgress_AndWorkflowCancels_CompetingSidecarRemainsIntact()
    {
        RunWorkflow(stairLength: 6d, model: ModelA, generatePackage: false);

        using var cts = new CancellationTokenSource();
        string? committedModelBJson = null;

        Assert.ThrowsAny<OperationCanceledException>(() =>
            RunWorkflow(
                stairLength: 7d,
                model: ModelA,
                generatePackage: true,
                onPackageBuilt: _ =>
                {
                    // Competing writer commits Model B while Model A's workflow is still pre-commit.
                    VerticalHandoverV2StandalonePlan planB = VerticalHandoverV2SidecarWriter.PrepareStandalone(
                        SidecarPath,
                        Options(ModelB),
                        new List<string>(),
                        stairs: Stairs(9d));
                    VerticalHandoverV2PublishedSidecar? publishedB = VerticalHandoverV2SidecarWriter.PublishStandalone(
                        planB,
                        new List<string>(),
                        CancellationToken.None);
                    committedModelBJson = publishedB!.Json;

                    // Now Model A cancels before baseline commit.
                    cts.Cancel();
                },
                cancellationToken: cts.Token));

        Assert.True(File.Exists(SidecarPath));
        Assert.Equal(committedModelBJson, File.ReadAllText(SidecarPath));
        Assert.Equal(VerticalHandoverV2RecordState.Found, Store.Read(ModelB).State);
        Assert.Equal(1UL, Store.Read(ModelA).Document!.Seq);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExportPackageService_CopiesExactCurrentHandoverEvenWhenPublicFileIsReplacedOrDeletedAfterLockRelease(bool overwriteWithModelB)
    {
        // Seed seq 1 so current export publishes seq 2.
        RunWorkflow(stairLength: 6d, model: ModelA, generatePackage: false);
        string seq1Id = ReadPublic().HandoverId;

        bool injectedCompetingWriter = false;
        FloorGeoPackageExportResult result = RunWorkflow(
            stairLength: 7d,
            model: ModelA,
            generatePackage: true,
            onOutputWritten: dir =>
            {
                // This callback fires immediately after PublishStandalone releases its lock
                // and right before ExportPackageService.AttachPublishedVerticalCirculation writes
                // into handoff-package-*.
                if (!injectedCompetingWriter
                    && string.Equals(dir, OutputDir, StringComparison.Ordinal)
                    && File.Exists(SidecarPath)
                    && ReadPublic().Seq == 2UL)
                {
                    injectedCompetingWriter = true;
                    if (overwriteWithModelB)
                    {
                        VerticalHandoverV2SidecarWriter.WriteStandalone(
                            SidecarPath,
                            Options(ModelB),
                            new List<string>(),
                            stairs: Stairs(11d));
                    }
                    else
                    {
                        VerticalHandoverV2SidecarWriter.Withdraw(SidecarPath, new List<string>());
                    }
                }
            });

        Assert.True(injectedCompetingWriter);
        Assert.NotNull(result.PackageDirectoryPath);
        Assert.NotNull(result.PackageManifestPath);
        Assert.NotNull(result.VerticalCirculationSidecarJson);

        string packagedSidecar = Path.Combine(result.PackageDirectoryPath!, VerticalCirculationHandoverV2Exporter.DefaultFileName);
        Assert.True(File.Exists(packagedSidecar));
        string packagedText = File.ReadAllText(packagedSidecar);
        Assert.Equal(result.VerticalCirculationSidecarJson, packagedText);

        VerticalHandoverV2Document packagedDoc = VerticalHandoverV2Lineage.ReadVerified(packagedSidecar, out _);
        Assert.Equal(ModelA, packagedDoc.Model);
        Assert.Equal(2UL, packagedDoc.Seq);
        Assert.Equal(seq1Id, packagedDoc.ParentHandoverId);

        // Verify the public file really was replaced/deleted while the package kept Model A's exact bytes.
        if (overwriteWithModelB)
        {
            Assert.Equal(ModelB, ReadPublic().Model);
        }
        else
        {
            Assert.False(File.Exists(SidecarPath));
        }

        // Verify package-manifest.json declares vertical-circulation-v2 pointing to the packaged copy.
        ExportPackageManifest manifest = JsonConvert.DeserializeObject<ExportPackageManifest>(
            File.ReadAllText(result.PackageManifestPath!))!;
        ExportPackageManifestFile vcEntry = Assert.Single(manifest.Files, f => f.Kind == "vertical-circulation-v2");
        Assert.Equal(VerticalCirculationHandoverV2Exporter.DefaultFileName, vcEntry.RelativePath);
        Assert.Equal(packagedSidecar, vcEntry.OutputFilePath);
    }

    [Fact]
    public void EmptyAndSkippedSuccessExports_WithdrawOwnedSidecarAtCommit_KeepLineage_AndProtectForeignFiles()
    {
        RunWorkflow(stairLength: 6d, generatePackage: true);
        VerticalHandoverV2Document first = ReadPublic();

        // 1. Empty success export withdraws owned sidecar at commit, keeps lineage, and package omits it.
        FloorGeoPackageExportResult emptyResult = RunWorkflow(stairLength: null, generatePackage: true);
        Assert.False(File.Exists(SidecarPath));
        Assert.Null(emptyResult.VerticalCirculationSidecarPath);
        Assert.False(File.Exists(Path.Combine(emptyResult.PackageDirectoryPath!, VerticalCirculationHandoverV2Exporter.DefaultFileName)));
        Assert.Equal(1UL, Store.Read(ModelA).Document!.Seq);

        // 2. Next success with elements continues from true last successful parent (seq 1 -> seq 2).
        RunWorkflow(stairLength: 7d, generatePackage: false);
        VerticalHandoverV2Document second = ReadPublic();
        Assert.Equal(2UL, second.Seq);
        Assert.Equal(first.HandoverId, second.ParentHandoverId);

        // 3. Skipped-success (e.g. NaN vertical build error) withdraws owned sidecar at commit and warns.
        FloorGeoPackageExportResult skippedResult = RunWorkflow(
            stairLength: 8d,
            generatePackage: true,
            customPlanFactory: r =>
            {
                var w = new List<string>();
                VerticalHandoverV2Options badOpts = Options();
                badOpts.PointTransform = _ => new VerticalPoint2D(double.NaN, 0d);
                VerticalHandoverV2StandalonePlan plan = VerticalHandoverV2SidecarWriter.PrepareStandalone(
                    SidecarPath, badOpts, w, stairs: Stairs(8d));
                r.AddWarnings(w);
                return plan;
            });
        Assert.False(File.Exists(SidecarPath));
        Assert.Null(skippedResult.VerticalCirculationSidecarPath);
        Assert.NotEmpty(skippedResult.Warnings);

        // 4. Unknown/foreign file is never overwritten or deleted; warning is persisted to diagnostics & QA report.
        const string foreignContent = "{\"note\":\"written by external tool\"}";
        File.WriteAllText(SidecarPath, foreignContent);
        FloorGeoPackageExportResult foreignResult = RunWorkflow(stairLength: 9d, generatePackage: true);
        Assert.Equal(foreignContent, File.ReadAllText(SidecarPath));
        Assert.Null(foreignResult.VerticalCirculationSidecarPath);
        Assert.False(File.Exists(Path.Combine(foreignResult.PackageDirectoryPath!, VerticalCirculationHandoverV2Exporter.DefaultFileName)));
        Assert.Contains(foreignResult.Warnings, w => w.IndexOf("left untouched", StringComparison.Ordinal) >= 0);
        Assert.Contains(
            "left untouched",
            File.ReadAllText(Path.Combine(foreignResult.PackageDirectoryPath!, "qa-report.json")),
            StringComparison.Ordinal);

        // Remove foreign file -> next success continues seq 3 from seq 2 (not restarted at 1).
        File.Delete(SidecarPath);
        RunWorkflow(stairLength: 10d, generatePackage: false);
        VerticalHandoverV2Document third = ReadPublic();
        Assert.Equal(3UL, third.Seq);
        Assert.Equal(second.HandoverId, third.ParentHandoverId);
    }

    [Fact]
    public void LegacySidecar_UntouchedOnWorkflowCancel_AdoptedAndContinuedOnWorkflowSuccess()
    {
        VerticalHandoverV2Document legacyDraft = VerticalCirculationHandoverV2Exporter.Build(
            new VerticalHandoverV2Options { Epsg = Epsg, Model = ModelA, Complete = false },
            stairs: Stairs(6d));
        VerticalHandoverV2Document legacy = VerticalHandoverV2Lineage.Sequence(legacyDraft, predecessor: null);
        VerticalCirculationHandoverV2Exporter.WriteToFile(SidecarPath, legacy);
        Assert.False(Directory.Exists(Store.Directory));

        // Cancel during workflow -> legacy file untouched and store not even created.
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RunWorkflow(stairLength: 7d, afterWrite: _ => cts.Cancel(), cancellationToken: cts.Token));
        Assert.Equal(legacy.HandoverId, ReadPublic().HandoverId);
        Assert.False(Directory.Exists(Store.Directory));

        // Succeed -> legacy file adopted and continued to seq 2.
        RunWorkflow(stairLength: 7d, generatePackage: true);
        VerticalHandoverV2Document next = ReadPublic();
        Assert.Equal(2UL, next.Seq);
        Assert.Equal(legacy.HandoverId, next.ParentHandoverId);
    }

    [Fact]
    public void CorruptLineageRecord_CommitsExportWithoutSidecar_AndNeverRestartsAtSeqOne()
    {
        RunWorkflow(stairLength: 6d, generatePackage: false);
        string recordPath = Store.RecordPath(ModelA);
        File.WriteAllText(recordPath, "{ corrupt");

        FloorGeoPackageExportResult result = RunWorkflow(stairLength: 7d, generatePackage: true);

        Assert.Null(result.VerticalCirculationSidecarPath);
        Assert.Contains(result.Warnings, w => w.IndexOf(recordPath, StringComparison.Ordinal) >= 0);
        Assert.False(File.Exists(Path.Combine(result.PackageDirectoryPath!, VerticalCirculationHandoverV2Exporter.DefaultFileName)));
        Assert.Equal("{ corrupt", File.ReadAllText(recordPath));
    }

    [Fact]
    public void PackageModeDraft_LeavesNoLineageStoreInStaging_AndIsNotDeferred()
    {
        string stagingGis = Path.Combine(_root, "staging", "gis");
        Directory.CreateDirectory(stagingGis);
        string draftPath = Path.Combine(stagingGis, VerticalCirculationHandoverV2Exporter.DefaultFileName);
        var warnings = new List<string>();

        string? written = VerticalHandoverV2SidecarWriter.WriteDraft(draftPath, Options(ModelA), warnings, stairs: Stairs(6d));

        Assert.Equal(draftPath, written);
        Assert.Empty(warnings);
        Assert.False(Directory.Exists(Path.Combine(stagingGis, VerticalHandoverV2LineageStore.FolderName)));
        VerticalHandoverV2Document doc = VerticalHandoverV2Lineage.ReadVerified(draftPath, out _);
        Assert.Equal(1UL, doc.Seq);
        Assert.Null(doc.ParentHandoverId);
    }

    [Fact]
    public async Task ConcurrentStandaloneWorkflows_SerializeLineageAndEachPackageMatchesItsOwnCommittedHandover()
    {
        using var start = new Barrier(2);
        Task<FloorGeoPackageExportResult> t1 = Task.Run(() =>
        {
            start.SignalAndWait();
            return RunWorkflow(stairLength: 6d, generatePackage: true, generateDiagnostics: false, baselineKey: "key-1", packageName: "handoff-package-1");
        });
        Task<FloorGeoPackageExportResult> t2 = Task.Run(() =>
        {
            start.SignalAndWait();
            return RunWorkflow(stairLength: 7d, generatePackage: true, generateDiagnostics: false, baselineKey: "key-2", packageName: "handoff-package-2");
        });

        FloorGeoPackageExportResult[] results = await Task.WhenAll(t1, t2);
        VerticalHandoverV2Document[] packagedDocs = results
            .Select(r => VerticalHandoverV2Lineage.ReadVerified(
                Path.Combine(r.PackageDirectoryPath!, VerticalCirculationHandoverV2Exporter.DefaultFileName),
                out _))
            .OrderBy(d => d.Seq)
            .ToArray();

        Assert.Equal(1UL, packagedDocs[0].Seq);
        Assert.Null(packagedDocs[0].ParentHandoverId);
        Assert.Equal(2UL, packagedDocs[1].Seq);
        Assert.Equal(packagedDocs[0].HandoverId, packagedDocs[1].ParentHandoverId);
        Assert.Equal(2UL, Store.Read(ModelA).Document!.Seq);
    }

    [Fact]
    public void ExportPackageService_AttachPublishedVerticalCirculation_WritesExactJsonEvenWhenPublicFileMissingOrChanged()
    {
        VerticalHandoverV2StandalonePlan planA = VerticalHandoverV2SidecarWriter.PrepareStandalone(
            SidecarPath, Options(ModelA), new List<string>(), stairs: Stairs(6d));
        VerticalHandoverV2PublishedSidecar publishedA = VerticalHandoverV2SidecarWriter.PublishStandalone(
            planA, new List<string>(), CancellationToken.None)!;

        // Replace public file with Model B after lock release.
        VerticalHandoverV2SidecarWriter.WriteStandalone(
            SidecarPath, Options(ModelB), new List<string>(), stairs: Stairs(12d));
        Assert.NotEqual(publishedA.Json, File.ReadAllText(SidecarPath));

        string pkgDir = Path.Combine(OutputDir, "handoff-package-direct");
        Directory.CreateDirectory(pkgDir);
        string manifestPath = Path.Combine(pkgDir, "package-manifest.json");
        var manifest = new ExportPackageManifest { PackageDirectory = pkgDir };
        File.WriteAllText(manifestPath, JsonConvert.SerializeObject(manifest, Formatting.Indented));
        var pkgResult = new ExportPackageResult(manifest, pkgDir, manifestPath, validationResult: null);

        var service = new ExportPackageService();
        service.AttachPublishedVerticalCirculation(pkgResult, publishedA.Path, publishedA.Json);

        string packagedPath = Path.Combine(pkgDir, VerticalCirculationHandoverV2Exporter.DefaultFileName);
        Assert.Equal(publishedA.Json, File.ReadAllText(packagedPath));
        ExportPackageManifest writtenManifest = JsonConvert.DeserializeObject<ExportPackageManifest>(
            File.ReadAllText(manifestPath))!;
        ExportPackageManifestFile entry = Assert.Single(writtenManifest.Files, f => f.Kind == "vertical-circulation-v2");
        Assert.Equal(packagedPath, entry.OutputFilePath);
    }
}
