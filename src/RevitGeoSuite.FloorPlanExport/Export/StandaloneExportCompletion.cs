using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.Verticals.Handover;

namespace RevitGeoSuite.FloorPlanExport.Export;

/// <summary>
/// Runs the detached, Revit-free post-preparation export pipeline: artifact writing, diagnostics,
/// handoff packaging, baseline commit, and post-commit standalone vertical-circulation publication.
/// Standalone vertical-circulation handovers are published only after <see cref="ExportBaselineCommit"/>
/// commits so cancellation or failure at any earlier stage leaves the public file and durable lineage
/// untouched.
/// </summary>
public static class StandaloneExportCompletion
{
    public static FloorGeoPackageExportResult Run(
        Func<CancellationToken, FloorGeoPackageExportResult> writePreparedExport,
        Func<FloorGeoPackageExportResult, TimeSpan, ExportDiagnosticsReport> buildDiagnosticsReport,
        Func<ExportDiagnosticsReport, FloorGeoPackageExportResult, CancellationToken, ExportPackageResult> buildPackage,
        ExportPackageService packageService,
        ExportBaselineStore baselineStore,
        string outputDirectory,
        string baselineKey,
        int fallbackViewCount,
        bool generateDiagnosticsReport,
        bool persistBaseline,
        ExportCommitPoint commit,
        Action<string>? onOutputWritten = null,
        CancellationToken cancellationToken = default)
    {
        if (writePreparedExport is null)
        {
            throw new ArgumentNullException(nameof(writePreparedExport));
        }

        if (buildDiagnosticsReport is null)
        {
            throw new ArgumentNullException(nameof(buildDiagnosticsReport));
        }

        if (buildPackage is null)
        {
            throw new ArgumentNullException(nameof(buildPackage));
        }

        if (packageService is null)
        {
            throw new ArgumentNullException(nameof(packageService));
        }

        if (baselineStore is null)
        {
            throw new ArgumentNullException(nameof(baselineStore));
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("An output directory is required.", nameof(outputDirectory));
        }

        if (commit is null)
        {
            throw new ArgumentNullException(nameof(commit));
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        Stopwatch phaseStopwatch = Stopwatch.StartNew();
        FloorGeoPackageExportResult result = writePreparedExport(cancellationToken);

        phaseStopwatch.Stop();
        result.AddPhaseTiming("Artifact writing", phaseStopwatch.Elapsed);

        stopwatch.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        ExportDiagnosticsReport diagnosticsReport = buildDiagnosticsReport(result, stopwatch.Elapsed);

        if (generateDiagnosticsReport)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                phaseStopwatch.Restart();
                ExportDiagnosticsWriter diagnosticsWriter = new();
                string diagnosticsPath = diagnosticsWriter.WriteJson(outputDirectory, diagnosticsReport);
                phaseStopwatch.Stop();
                result.AddPhaseTiming("Diagnostics report", phaseStopwatch.Elapsed);
                result.SetDiagnosticsReportPath(diagnosticsPath);
                onOutputWritten?.Invoke(outputDirectory);
            }
            catch (Exception diagnosticsException) when (diagnosticsException is not OperationCanceledException)
            {
                result.AddWarnings(
                    new[]
                    {
                        $"Diagnostics report could not be written: {diagnosticsException.Message}",
                    });
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        phaseStopwatch.Restart();
        ExportPackageResult packageResult = buildPackage(diagnosticsReport, result, cancellationToken);
        phaseStopwatch.Stop();
        result.AddPhaseTiming("Package build", phaseStopwatch.Elapsed);
        result.SetPackagePaths(packageResult.PackageDirectory, packageResult.ManifestPath);
        result.SetQgisProjectPath(packageResult.QgisProjectPath);
        result.SetQgisArtifactPaths(packageResult.QgisArtifactPaths);
        result.SetPackageValidationResult(packageResult.ValidationResult);

        cancellationToken.ThrowIfCancellationRequested();
        phaseStopwatch.Restart();
        ExportBaselineLoadResult baseline = baselineStore.Load(baselineKey);
        result.AddWarnings(baseline.Warnings);
        ChangeSummaryService changeSummaryService = new();
        result.SetChangeSummary(changeSummaryService.Compare(
            baseline.Snapshot,
            baseline.Report,
            diagnosticsReport,
            baseline.Manifest,
            packageResult.Manifest,
            result.ExecutionSummary?.ChangedViewCount ?? fallbackViewCount,
            result.ExecutionSummary?.ReusedViewCount ?? 0,
            result.ArtifactResults.Count(artifact => artifact.Disposition == ArtifactDisposition.Written),
            result.ArtifactResults.Count(artifact => artifact.Disposition == ArtifactDisposition.ReusedFromBaseline),
            result.ExecutionSummary?.MissingBaselineArtifactCount ?? 0,
            result.ExecutionSummary?.FullRewriteReason));

        ExportBaselineCommit.Run(
            baselineStore,
            baselineKey,
            diagnosticsReport,
            packageResult.Manifest,
            packageResult.ValidationResult,
            result,
            persistBaseline,
            commit,
            cancellationToken);

        phaseStopwatch.Stop();
        result.AddPhaseTiming("Baseline update", phaseStopwatch.Elapsed);

        FinalizeStandaloneVerticalCirculation(
            result,
            diagnosticsReport,
            packageService,
            packageResult,
            outputDirectory,
            onOutputWritten);

        if (generateDiagnosticsReport && !string.IsNullOrWhiteSpace(result.DiagnosticsReportPath))
        {
            diagnosticsReport.PhaseTimings = result.PhaseTimings.ToList();
            diagnosticsReport.PackageValidationResult = result.PackageValidationResult;
            diagnosticsReport.ExportWarnings = result.Warnings.ToList();
            try
            {
                File.WriteAllText(
                    result.DiagnosticsReportPath,
                    Newtonsoft.Json.JsonConvert.SerializeObject(diagnosticsReport, Newtonsoft.Json.Formatting.Indented));
                if (!string.IsNullOrWhiteSpace(result.PackageDirectoryPath))
                {
                    string packagedDiagnosticsPath = Path.Combine(
                        result.PackageDirectoryPath,
                        Path.GetFileName(result.DiagnosticsReportPath));
                    if (File.Exists(packagedDiagnosticsPath))
                    {
                        File.Copy(result.DiagnosticsReportPath, packagedDiagnosticsPath, overwrite: true);
                    }
                }
            }
            catch (Exception diagnosticsException)
            {
                result.AddWarning($"Diagnostics report timing details could not be refreshed: {diagnosticsException.Message}");
            }
        }

        return result;
    }

    private static void FinalizeStandaloneVerticalCirculation(
        FloorGeoPackageExportResult result,
        ExportDiagnosticsReport diagnosticsReport,
        ExportPackageService packageService,
        ExportPackageResult packageResult,
        string outputDirectory,
        Action<string>? onOutputWritten)
    {
        VerticalHandoverV2StandalonePlan? pendingPlan = result.PendingStandaloneVerticalCirculation;
        if (pendingPlan is null)
        {
            return;
        }

        result.SetPendingStandaloneVerticalCirculation(null);
        List<string> publishWarnings = new();
        // ExportBaselineCommit.Run has already committed this export (cancel can no longer abort it),
        // so standalone handover publication completes under the destination lock without cancelling.
        VerticalHandoverV2PublishedSidecar? published = VerticalHandoverV2SidecarWriter.PublishStandalone(
            pendingPlan,
            publishWarnings,
            CancellationToken.None);
        result.AddWarnings(publishWarnings);

        if (published != null)
        {
            result.SetVerticalCirculationSidecar(published.Path, published.Json);
            onOutputWritten?.Invoke(outputDirectory);
            try
            {
                packageService.AttachPublishedVerticalCirculation(
                    packageResult,
                    published.Path,
                    published.Json,
                    onOutputWritten);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                result.AddWarning(
                    $"Could not copy {Path.GetFileName(published.Path)} into the handoff package: {ex.Message}");
            }
        }
        else
        {
            result.SetVerticalCirculationSidecar(null, null);
        }

        if (publishWarnings.Count > 0 || result.Warnings.Count != diagnosticsReport.ExportWarnings.Count)
        {
            diagnosticsReport.ExportWarnings = result.Warnings.ToList();
            try
            {
                packageService.RefreshQaReport(diagnosticsReport, packageResult);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                result.AddWarning($"Could not refresh package QA report warnings: {ex.Message}");
            }
        }
    }
}
