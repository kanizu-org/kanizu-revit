using System;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.Verticals.Handover;

namespace RevitGeoSuite.FloorPlanExport.Export;

public sealed class FloorGeoPackageExportResult
{
    private readonly List<ExportArtifactResult> _artifacts = new();
    private readonly List<string> _warnings = new();
    private readonly List<ExportDiagnosticsPhaseTiming> _phaseTimings = new();

    public IReadOnlyList<ExportArtifactResult> ArtifactResults => _artifacts;

    public IReadOnlyList<ViewExportResult> ViewResults => _artifacts
        .Select(artifact => new ViewExportResult(
            artifact.ContributingViewNames.FirstOrDefault() ?? artifact.ArtifactName,
            artifact.ContributingLevelNames.FirstOrDefault() ?? string.Empty,
            artifact.LayerSummary,
            artifact.OutputFilePath,
            artifact.FeatureCount))
        .ToList();

    public IReadOnlyList<string> Warnings => _warnings;

    public IReadOnlyList<ExportDiagnosticsPhaseTiming> PhaseTimings => _phaseTimings;

    public string? DiagnosticsReportPath { get; private set; }

    public string? PackageDirectoryPath { get; private set; }

    public string? PackageManifestPath { get; private set; }

    /// <summary>The QGIS project written beside the exported files, when QGIS artifacts were asked for.</summary>
    public string? QgisProjectPath { get; private set; }

    /// <summary>Every QGIS file written beside the exported files (project, layer styles, layer-group metadata); empty when none were asked for.</summary>
    public IReadOnlyList<string> QgisArtifactPaths { get; private set; } = Array.Empty<string>();

    /// <summary>The symmetrical <c>kanizu.vertical-circulation</c> v2 sidecar written beside the exported files, when vertical circulation elements were exported.</summary>
    public string? VerticalCirculationSidecarPath { get; private set; }

    /// <summary>
    /// Exact UTF-8 JSON bytes of <see cref="VerticalCirculationSidecarPath"/> captured when published under
    /// the standalone lock, so packaging copies the current export's handover instead of rereading the public
    /// file after lock release.
    /// </summary>
    public string? VerticalCirculationSidecarJson { get; private set; }

    /// <summary>
    /// Deferred standalone vertical-circulation handover waiting for <see cref="ExportBaselineCommit"/> to
    /// succeed before touching the public file or durable lineage store.
    /// </summary>
    internal VerticalHandoverV2StandalonePlan? PendingStandaloneVerticalCirculation { get; private set; }

    /// <summary>
    /// The EPSG code the export wrote its files in: the model's shared CRS when it exports shared
    /// coordinates, else the target CRS. A configured target that was not used is not this.
    /// </summary>
    public int OutputEpsg { get; private set; }

    /// <summary>How the export placed its geometry, after any station profile applied.</summary>
    public CoordinateExportMode CoordinateMode { get; private set; }

    public void SetOutputCrs(int outputEpsg, CoordinateExportMode coordinateMode)
    {
        OutputEpsg = outputEpsg;
        CoordinateMode = coordinateMode;
    }

    /// <summary>The rules this export used, as the package manifest's <c>gis.rules</c> says it.</summary>
    public GisRulesStamp? GisRules { get; set; }

    public ExportChangeSummary? ChangeSummary { get; private set; }

    public ExportExecutionSummary? ExecutionSummary { get; private set; }

    public PackageValidationResult? PackageValidationResult { get; private set; }

    public ExportBaselineSnapshot? PendingBaselineSnapshot { get; private set; }

    public ExportDiagnosticsReport? PendingBaselineReport { get; private set; }

    public ExportPackageManifest? PendingBaselineManifest { get; private set; }

    public void AddArtifactResult(ExportArtifactResult result)
    {
        if (result is null)
        {
            throw new ArgumentNullException(nameof(result));
        }

        _artifacts.Add(result);
    }

    public void AddWarning(string warning)
    {
        if (string.IsNullOrWhiteSpace(warning))
        {
            return;
        }

        _warnings.Add(warning.Trim());
    }
    public void AddWarnings(IEnumerable<string> warnings)
    {
        if (warnings is null)
        {
            throw new ArgumentNullException(nameof(warnings));
        }

        _warnings.AddRange(warnings);
    }

    public void SetDiagnosticsReportPath(string? diagnosticsReportPath)
    {
        DiagnosticsReportPath = string.IsNullOrWhiteSpace(diagnosticsReportPath)
            ? null
            : diagnosticsReportPath!.Trim();
    }

    public void SetPackagePaths(string? packageDirectoryPath, string? packageManifestPath)
    {
        PackageDirectoryPath = string.IsNullOrWhiteSpace(packageDirectoryPath) ? null : packageDirectoryPath!.Trim();
        PackageManifestPath = string.IsNullOrWhiteSpace(packageManifestPath) ? null : packageManifestPath!.Trim();
    }

    public void SetQgisProjectPath(string? qgisProjectPath)
    {
        QgisProjectPath = string.IsNullOrWhiteSpace(qgisProjectPath) ? null : qgisProjectPath!.Trim();
    }

    public void SetQgisArtifactPaths(IEnumerable<string> qgisArtifactPaths)
    {
        QgisArtifactPaths = (qgisArtifactPaths ?? throw new ArgumentNullException(nameof(qgisArtifactPaths)))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim())
            .ToList();
    }

    public void SetVerticalCirculationSidecarPath(string? sidecarPath)
    {
        VerticalCirculationSidecarPath = string.IsNullOrWhiteSpace(sidecarPath) ? null : sidecarPath!.Trim();
        VerticalCirculationSidecarJson = null;
    }

    public void SetVerticalCirculationSidecar(string? sidecarPath, string? sidecarJson)
    {
        VerticalCirculationSidecarPath = string.IsNullOrWhiteSpace(sidecarPath) ? null : sidecarPath!.Trim();
        VerticalCirculationSidecarJson = VerticalCirculationSidecarPath == null ? null : sidecarJson;
    }

    internal void SetPendingStandaloneVerticalCirculation(VerticalHandoverV2StandalonePlan? plan)
    {
        PendingStandaloneVerticalCirculation = plan;
    }

    public void SetChangeSummary(ExportChangeSummary? changeSummary)
    {
        ChangeSummary = changeSummary;
    }

    public void SetExecutionSummary(ExportExecutionSummary? executionSummary)
    {
        ExecutionSummary = executionSummary;
    }

    public void SetPackageValidationResult(PackageValidationResult? validationResult)
    {
        PackageValidationResult = validationResult;
    }

    public void SetPendingBaselineSnapshot(ExportBaselineSnapshot? snapshot)
    {
        PendingBaselineSnapshot = snapshot;
    }

    public void SetPendingBaselineUpdate(ExportDiagnosticsReport report, ExportPackageManifest manifest)
    {
        PendingBaselineReport = report ?? throw new ArgumentNullException(nameof(report));
        PendingBaselineManifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
    }

    public void CommitPendingBaseline(
        string sourceRoot,
        string destinationRoot,
        ExportBaselineStore? baselineStore = null)
    {
        if (PendingBaselineSnapshot is null || PendingBaselineReport is null || PendingBaselineManifest is null)
        {
            return;
        }

        foreach (ExportBaselineArtifactSnapshot artifact in PendingBaselineSnapshot.Artifacts)
        {
            artifact.OutputFilePath = RebasePath(artifact.OutputFilePath, sourceRoot, destinationRoot);
        }
        foreach (ExportDiagnosticsOutputFile outputFile in PendingBaselineReport.OutputFiles)
        {
            outputFile.Path = RebasePath(outputFile.Path, sourceRoot, destinationRoot);
        }
        PendingBaselineManifest.PackageDirectory = RebasePath(
            PendingBaselineManifest.PackageDirectory, sourceRoot, destinationRoot);
        foreach (ExportPackageManifestFile file in PendingBaselineManifest.Files)
        {
            file.OutputFilePath = RebasePath(file.OutputFilePath, sourceRoot, destinationRoot);
        }

        (baselineStore ?? new ExportBaselineStore()).Save(
            PendingBaselineSnapshot.BaselineKey,
            PendingBaselineReport,
            PendingBaselineManifest,
            PendingBaselineSnapshot);
    }

    private static string RebasePath(string path, string sourceRoot, string destinationRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        string source = Path.GetFullPath(sourceRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullPath = Path.GetFullPath(path);
        if (!fullPath.Equals(source, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(source + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        string relative = fullPath.Substring(source.Length)
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.Combine(destinationRoot, relative);
    }

    public void AddPhaseTiming(string phaseName, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(phaseName))
        {
            return;
        }

        _phaseTimings.Add(new ExportDiagnosticsPhaseTiming
        {
            PhaseName = phaseName.Trim(),
            DurationMilliseconds = (long)Math.Max(0d, duration.TotalMilliseconds),
        });
    }
}

public sealed class ViewExportResult
{
    public ViewExportResult(
        string viewName,
        string levelName,
        string featureType,
        string outputFilePath,
        int featureCount)
    {
        ViewName = viewName ?? throw new ArgumentNullException(nameof(viewName));
        LevelName = levelName ?? throw new ArgumentNullException(nameof(levelName));
        FeatureType = featureType ?? throw new ArgumentNullException(nameof(featureType));
        OutputFilePath = outputFilePath ?? throw new ArgumentNullException(nameof(outputFilePath));
        FeatureCount = featureCount;
    }

    public string ViewName { get; }

    public string LevelName { get; }

    public string FeatureType { get; }

    public string OutputFilePath { get; }

    public int FeatureCount { get; }
}
