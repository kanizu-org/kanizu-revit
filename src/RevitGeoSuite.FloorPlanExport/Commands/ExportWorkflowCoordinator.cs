using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Assignments;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.Validation;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.FloorPlanExport.Resources;
using RevitGeoSuite.FloorPlanExport.UI;

namespace RevitGeoSuite.FloorPlanExport.Commands;

public sealed class ExportWorkflowCoordinator
{
    private readonly Document _document;
    private readonly UIDocument? _uiDocument;
    private readonly string _projectKey;
    private readonly IReadOnlyList<string> _availableFloorTypeNames;
    private readonly ExportProfileStore _profileStore;

    public ExportWorkflowCoordinator(
        Document document,
        UIDocument? uiDocument,
        string projectKey,
        IReadOnlyList<string> availableFloorTypeNames,
        ExportProfileStore profileStore)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _uiDocument = uiDocument;
        _projectKey = string.IsNullOrWhiteSpace(projectKey)
            ? throw new ArgumentException("A project key is required.", nameof(projectKey))
            : projectKey.Trim();
        _availableFloorTypeNames = availableFloorTypeNames ?? throw new ArgumentNullException(nameof(availableFloorTypeNames));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    }

    /// <summary>"Saved for station ..." once a profile went to the station's rules file; null while profiles are this PC's.</summary>
    public string? RulesSavedStatus => _profileStore.SavedStatus;

    /// <summary>
    /// Saves a profile and returns the scope it was saved in. For a model with a station rules file,
    /// a profile named as the station profile the model exports with is saved to the station whatever
    /// scope was asked for, so saving the settings under that name changes the station's on purpose.
    /// </summary>
    public ExportProfileScope SaveProfile(ExportProfileScope scope, string name, ExportDialogSettings profileSettings)
    {
        GisRulesSource rules = GisRulesSourceFactory.For(_document);
        if (rules.IsStation && string.Equals(name.Trim(), StationProfileName(), StringComparison.OrdinalIgnoreCase))
        {
            scope = ExportProfileScope.Project;
        }

        _profileStore.SaveProfile(_projectKey, ExportProfile.FromSettings(name, scope, profileSettings));
        return scope;
    }

    /// <summary>
    /// The settings of <paramref name="request"/> that the station profile will replace when it is
    /// exported, with how to change the station's value instead, for the dialog to show before the
    /// export; null when the model has no station rules file or nothing differs.
    /// </summary>
    public string? DescribeStationOverrides(ExportDialogResult request)
    {
        GisRulesSource rules = GisRulesSourceFactory.For(_document);
        if (!rules.IsStation)
        {
            return null;
        }

        string profile = StationProfileName();
        IReadOnlyList<string> overrides = rules.StationOverrides(profile, GisRulesProfileMapper.FromResult(profile, request));
        if (overrides.Count == 0)
        {
            return null;
        }

        string list = string.Join("; ", overrides);
        return UiLanguageText.Select(
            request.UiLanguage,
            $"Station {rules.StationName} exports with its profile '{profile}', which replaces these settings (yours -> station): {list}. To change the station's value on purpose, save these settings as the profile '{profile}'.",
            $"ステーション「{rules.StationName}」はプロファイル「{profile}」で出力するため、次の設定はステーションの値に置き換わります (自分 -> ステーション): {list}。ステーションの値を意図して変えるには、この設定をプロファイル「{profile}」として保存してください。");
    }

    private string StationProfileName()
    {
        return GisModelSettings.Load(_document, null).File?.ProfileName ?? GisModelFile.DefaultProfileName;
    }

    public void DeleteProfile(ExportProfile profile)
    {
        _profileStore.DeleteProfile(_projectKey, profile);
    }

    public FloorGeoPackageExportResult RunExportCore(
        ExportDialogResult request,
        ModelCoordinateInfo coordinateInfo,
        Action<ExportProgressUpdate>? progressCallback = null,
        CancellationToken cancellationToken = default,
        string? baselineKeyOverride = null,
        bool persistBaseline = true,
        bool recordViewsInGisModel = false,
        bool requireCompleteLinkCoverage = false,
        bool requireProvenOutputCrs = false,
        bool requirePersistedLevelIds = false)
    {
        List<string> rulesWarnings = new();
        GisRulesSource rules = ResolveRulesForExport(rulesWarnings);
        GisRulesStamp rulesStamp;
        (request, rulesStamp) = ApplyStationProfile(request, rules, rulesWarnings);

        // A package Kanizu takes as authoritative states its GIS CRS, so it is refused before anything
        // is written when that CRS is not known. The mode is read after the station profile applied.
        string? outputCrsProblem = coordinateInfo.SourceCrs.AuthoritativeOutputProblem(request.CoordinateMode);
        if (requireProvenOutputCrs && outputCrsProblem != null)
        {
            throw new InvalidOperationException(outputCrsProblem);
        }

        FloorGeoPackageExporter exporter = new(_document);
        ExportValidationSnapshotBuilder snapshotBuilder = new();
        ExportValidationService validationService = new();

        PreparedExportSession session = exporter.PrepareExport(
            request.OutputDirectory,
            request.TargetEpsg,
            request.SelectedViews,
            request.FeatureTypes,
            request.GeometryRepairOptions,
            new ExportPackageOptions
            {
                Enabled = request.GeneratePackageOutput,
                IncludeLegendFile = request.IncludePackageLegend,
                PackagingMode = request.PackagingMode,
                ValidateAfterWrite = request.ValidateAfterWrite,
                GenerateQgisArtifacts = request.GenerateQgisArtifacts,
                PostExportActions = request.PostExportActions.Clone(),
            },
            request.SelectedProfileName,
            string.IsNullOrWhiteSpace(baselineKeyOverride)
                ? BuildBaselineKey(_projectKey, request.SelectedProfileName)
                : baselineKeyOverride!.Trim(),
            request.IncrementalExportMode,
            request.CoordinateMode,
            coordinateInfo.ResolvedSourceEpsg,
            coordinateInfo.SiteCoordinateSystemId,
            coordinateInfo.SiteCoordinateSystemDefinition,
            request.UnitSource,
            request.UnitGeometrySource,
            request.UnitAttributeSource,
            request.RoomCategoryParameterName,
            request.LinkExportOptions,
            request.ActiveSchemaProfile,
            request.ActiveValidationPolicyProfile,
            request.SimplifyStairUnits,
            request.SimplifyEscalatorUnits,
            request.Use3DSectionBoxExport,
            request.SectionBoxAboveFloorMeters,
            request.SectionBoxBelowFloorMeters,
            request.Keep3DTempViewsForDebug,
            request.UnitCategories,
            rules,
            requireCompleteLinkCoverage,
            requirePersistedLevelIds: requirePersistedLevelIds,
            cancellationToken: cancellationToken);
        session.OutputFormat = request.OutputFormat;
        session.OutputNamePrefix = request.OutputNamePrefix;

        cancellationToken.ThrowIfCancellationRequested();

        // Validation feeds diagnostics only. The wizard surfaces readiness inline at Preview,
        // so there are no blocking readiness/validation dialogs in this core path.
        ExportValidationResult validationResult = validationService.Validate(snapshotBuilder.Build(session));
        FloorGeoPackageExportResult result = CompleteExport(session, validationResult, request, progressCallback, cancellationToken, persistBaseline, onOutputWritten: null, new ExportCommitPoint());

        // The model's gis-model.json on the share remembers what this export used. Only the
        // station export (headless) records its views, so a one-off dialog export of a single
        // view does not change what every PC exports next. Every export records its linked models,
        // since a station profile no longer carries them and the dialog is where they are picked.
        List<string> gisModelWarnings = new();
        GisModelSettings.RecordExport(
            _document,
            recordViewsInGisModel ? request.SelectedViews : Array.Empty<ViewPlan>(),
            // The CRS the files were written in, and only when it is known: never a target a
            // shared-coordinates export did not convert to.
            outputCrsProblem == null ? result.OutputEpsg : (int?)null,
            request.LinkExportOptions,
            gisModelWarnings);
        result.AddWarnings(gisModelWarnings);
        result.AddWarnings(rulesWarnings);
        result.GisRules = rulesStamp;
        return result;
    }

    /// <summary>
    /// Runs the export workflow asynchronously by splitting Revit API work into safe-boundary
    /// callbacks via <paramref name="revitInvoker"/> (yielding between views and transactions)
    /// and running detached validation, GeoPackage/Shapefile writing, diagnostics, packaging,
    /// and baseline updates off-thread. Never calls Revit APIs off-thread and never pumps
    /// messages inside a transaction.
    /// </summary>
    public async Task<FloorGeoPackageExportResult> RunExportAsync(
        ExportDialogResult request,
        ModelCoordinateInfo coordinateInfo,
        IRevitThreadInvoker revitInvoker,
        Action<ExportProgressUpdate>? progressCallback = null,
        CancellationToken cancellationToken = default,
        Action<string>? onPartialOutputWritten = null,
        Action? onCommitted = null,
        string? baselineKeyOverride = null,
        bool persistBaseline = true,
        bool recordViewsInGisModel = false,
        bool requireCompleteLinkCoverage = false)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (coordinateInfo is null)
        {
            throw new ArgumentNullException(nameof(coordinateInfo));
        }

        if (revitInvoker is null)
        {
            throw new ArgumentNullException(nameof(revitInvoker));
        }

        cancellationToken.ThrowIfCancellationRequested();

        List<string> rulesWarnings = new();
        (ExportDialogResult effectiveRequest, GisRulesSource rules, GisRulesStamp rulesStamp) = await revitInvoker
            .InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                GisRulesSource resolvedRules = ResolveRulesForExport(rulesWarnings);
                (ExportDialogResult appliedRequest, GisRulesStamp stamp) = ApplyStationProfile(request, resolvedRules, rulesWarnings);
                return (appliedRequest, resolvedRules, stamp);
            }, cancellationToken)
            .ConfigureAwait(false);

        FloorGeoPackageExporter exporter = new(_document);
        (PreparedExportSession session, ExportValidationRequest validationRequest) = await exporter
            .PrepareExportAsync(
                revitInvoker,
                effectiveRequest.OutputDirectory,
                effectiveRequest.TargetEpsg,
                effectiveRequest.SelectedViews,
                effectiveRequest.FeatureTypes,
                effectiveRequest.GeometryRepairOptions,
                new ExportPackageOptions
                {
                    Enabled = effectiveRequest.GeneratePackageOutput,
                    IncludeLegendFile = effectiveRequest.IncludePackageLegend,
                    PackagingMode = effectiveRequest.PackagingMode,
                    ValidateAfterWrite = effectiveRequest.ValidateAfterWrite,
                    GenerateQgisArtifacts = effectiveRequest.GenerateQgisArtifacts,
                    PostExportActions = effectiveRequest.PostExportActions.Clone(),
                },
                effectiveRequest.SelectedProfileName,
                string.IsNullOrWhiteSpace(baselineKeyOverride)
                    ? BuildBaselineKey(_projectKey, effectiveRequest.SelectedProfileName)
                    : baselineKeyOverride!.Trim(),
                effectiveRequest.IncrementalExportMode,
                effectiveRequest.CoordinateMode,
                coordinateInfo.ResolvedSourceEpsg,
                coordinateInfo.SiteCoordinateSystemId,
                coordinateInfo.SiteCoordinateSystemDefinition,
                effectiveRequest.UnitSource,
                effectiveRequest.UnitGeometrySource,
                effectiveRequest.UnitAttributeSource,
                effectiveRequest.RoomCategoryParameterName,
                effectiveRequest.LinkExportOptions,
                effectiveRequest.ActiveSchemaProfile,
                effectiveRequest.ActiveValidationPolicyProfile,
                effectiveRequest.SimplifyStairUnits,
                effectiveRequest.SimplifyEscalatorUnits,
                effectiveRequest.Use3DSectionBoxExport,
                effectiveRequest.SectionBoxAboveFloorMeters,
                effectiveRequest.SectionBoxBelowFloorMeters,
                effectiveRequest.Keep3DTempViewsForDebug,
                effectiveRequest.UnitCategories,
                rules,
                requireCompleteLinkCoverage,
                emitVerticalCirculationSidecar: true,
                progressCallback: progressCallback,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        session.OutputFormat = effectiveRequest.OutputFormat;
        session.OutputNamePrefix = effectiveRequest.OutputNamePrefix;

        cancellationToken.ThrowIfCancellationRequested();

        // Pure detached work: validation, GeoPackage/Shapefile writing, diagnostics, package build,
        // and baseline update run off Revit's UI thread with zero Revit API calls. Saving the
        // baseline commits the export; a cancel after that cannot undo it.
        ExportCommitPoint commit = new(onCommitted);
        FloorGeoPackageExportResult result = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExportValidationService validationService = new();
            ExportValidationResult validationResult = validationService.Validate(validationRequest);
            return CompleteExport(
                session,
                validationResult,
                effectiveRequest,
                progressCallback,
                cancellationToken,
                persistBaseline,
                onPartialOutputWritten,
                commit);
        }, cancellationToken).ConfigureAwait(false);

        commit.ThrowIfCancelledBeforeCommit(result, cancellationToken);

        // Final short Revit UI callback to record the completed export in gis-model.json.
        // All export files are already written; if the active document switched or closed while
        // off-thread writing completed, record a warning rather than failing the completed export.
        List<string> gisModelWarnings = new();
        try
        {
            List<string> recordedWarnings = await revitInvoker
                .InvokeAsync(() =>
                {
                    List<string> warnings = new();
                    GisModelSettings.RecordExport(
                        _document,
                        recordViewsInGisModel ? effectiveRequest.SelectedViews : Array.Empty<ViewPlan>(),
                        coordinateInfo.SourceCrs.AuthoritativeOutputProblem(effectiveRequest.CoordinateMode) == null
                            ? result.OutputEpsg : (int?)null,
                        effectiveRequest.LinkExportOptions,
                        warnings);
                    return warnings;
                }, CancellationToken.None)
                .ConfigureAwait(false);
            gisModelWarnings.AddRange(recordedWarnings);
        }
        catch (ExportModelChangedException)
        {
            gisModelWarnings.Add(
                "Export files were written from the model as the export read it. The model changed after that, " +
                "so gis-model.json was not updated. Export again to record the current model.");
        }
        catch (Exception ex)
        {
            gisModelWarnings.Add($"Export files were written, but gis-model.json metadata could not be updated: {ex.Message}");
        }

        result.AddWarnings(gisModelWarnings);
        result.AddWarnings(rulesWarnings);
        result.GisRules = rulesStamp;

        return result;
    }

    /// <summary>
    /// The rules this export runs on. A model with a station rules file first has this PC's rules and
    /// project profiles added to it. If the station cannot be written, the export runs on this PC's
    /// rules and says so; nothing is set aside then.
    /// </summary>
    private GisRulesSource ResolveRulesForExport(ICollection<string> warnings)
    {
        GisRulesSource rules = GisRulesSourceFactory.For(_document).ForExport(warnings);
        if (!rules.IsStation)
        {
            return rules;
        }

        try
        {
            _profileStore.MoveLocalToStation(_projectKey, rules, warnings);
            return rules;
        }
        catch (IOException ex)
        {
            warnings.Add($"This PC's rules could not be added to the station's rules file ({ex.Message}). This export uses this PC's rules, not the station's, and its package says so.");
            return rules.WithoutStation();
        }
    }

    private (ExportDialogResult Request, GisRulesStamp Stamp) ApplyStationProfile(
        ExportDialogResult request,
        GisRulesSource rules,
        ICollection<string> warnings)
    {
        IEnumerable<MappingRule> categoryRules = rules.Load().Value.Rules;
        if (!rules.IsStation)
        {
            GisRulesProfile local = GisRulesProfileMapper.FromResult(request.SelectedProfileName ?? "Local", request);
            return (request, new GisRulesStamp(GisRulesStamp.LocalKind, local.Name, GisRulesHash.Compute(categoryRules, local)));
        }

        string profileName = GisModelSettings.Load(_document, warnings).File?.ProfileName ?? GisModelFile.DefaultProfileName;
        GisRulesProfile profile = rules.ResolveStationProfile(profileName, GisRulesProfileMapper.FromResult(profileName, request), warnings);
        return (GisRulesProfileMapper.Overlay(request, profile), new GisRulesStamp(GisRulesStamp.StationKind, profile.Name, GisRulesHash.Compute(categoryRules, profile)));
    }

    private FloorGeoPackageExportResult CompleteExport(
        PreparedExportSession session,
        ExportValidationResult validationResult,
        ExportDialogResult request,
        Action<ExportProgressUpdate>? progressCallback,
        CancellationToken cancellationToken,
        bool persistBaseline,
        Action<string>? onOutputWritten,
        ExportCommitPoint commit)
    {
        FloorGeoPackageExporter exporter = new(_document);
        FloorGeoPackageExportResult result;
        Stopwatch stopwatch = Stopwatch.StartNew();
        Stopwatch phaseStopwatch = Stopwatch.StartNew();
        result = exporter.WritePreparedExport(
            session,
            progressCallback: progressCallback,
            cancellationToken: cancellationToken,
            onOutputWritten: onOutputWritten);

        phaseStopwatch.Stop();
        result.AddPhaseTiming("Artifact writing", phaseStopwatch.Elapsed);

        stopwatch.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        ExportDiagnosticsReportBuilder diagnosticsBuilder = new();
        ExportDiagnosticsReport diagnosticsReport = diagnosticsBuilder.Build(
            session,
            validationResult,
            result,
            DateTimeOffset.UtcNow,
            stopwatch.Elapsed);

        if (request.GenerateDiagnosticsReport)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                phaseStopwatch.Restart();
                ExportDiagnosticsWriter diagnosticsWriter = new();
                string diagnosticsPath = diagnosticsWriter.WriteJson(request.OutputDirectory, diagnosticsReport);
                phaseStopwatch.Stop();
                result.AddPhaseTiming("Diagnostics report", phaseStopwatch.Elapsed);
                result.SetDiagnosticsReportPath(diagnosticsPath);
                onOutputWritten?.Invoke(request.OutputDirectory);
            }
            catch (Exception diagnosticsException)
            {
                result.AddWarnings(
                    new[]
                    {
                        $"Diagnostics report could not be written: {diagnosticsException.Message}",
                    });
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        ExportPackageService packageService = new();
        phaseStopwatch.Restart();
        ExportPackageResult packageResult = packageService.BuildPackage(
            session,
            diagnosticsReport,
            result,
            cancellationToken,
            onOutputWritten);
        phaseStopwatch.Stop();
        result.AddPhaseTiming("Package build", phaseStopwatch.Elapsed);
        result.SetPackagePaths(packageResult.PackageDirectory, packageResult.ManifestPath);
        result.SetQgisProjectPath(packageResult.QgisProjectPath);
        result.SetQgisArtifactPaths(packageResult.QgisArtifactPaths);
        result.SetPackageValidationResult(packageResult.ValidationResult);

        cancellationToken.ThrowIfCancellationRequested();
        phaseStopwatch.Restart();
        ExportBaselineStore baselineStore = new();
        ExportBaselineLoadResult baseline = baselineStore.Load(session.BaselineKey);
        result.AddWarnings(baseline.Warnings);
        ChangeSummaryService changeSummaryService = new();
        result.SetChangeSummary(changeSummaryService.Compare(
            baseline.Snapshot,
            baseline.Report,
            diagnosticsReport,
            baseline.Manifest,
            packageResult.Manifest,
            result.ExecutionSummary?.ChangedViewCount ?? session.Prepared.Views.Count,
            result.ExecutionSummary?.ReusedViewCount ?? 0,
            result.ArtifactResults.Count(artifact => artifact.Disposition == ArtifactDisposition.Written),
            result.ArtifactResults.Count(artifact => artifact.Disposition == ArtifactDisposition.ReusedFromBaseline),
            result.ExecutionSummary?.MissingBaselineArtifactCount ?? 0,
            result.ExecutionSummary?.FullRewriteReason));

        ExportBaselineCommit.Run(
            baselineStore,
            session.BaselineKey,
            diagnosticsReport,
            packageResult.Manifest,
            packageResult.ValidationResult,
            result,
            persistBaseline,
            commit,
            cancellationToken);

        phaseStopwatch.Stop();
        result.AddPhaseTiming("Baseline update", phaseStopwatch.Elapsed);

        if (request.GenerateDiagnosticsReport && !string.IsNullOrWhiteSpace(result.DiagnosticsReportPath))
        {
            diagnosticsReport.PhaseTimings = result.PhaseTimings.ToList();
            diagnosticsReport.PackageValidationResult = result.PackageValidationResult;
            try
            {
                File.WriteAllText(result.DiagnosticsReportPath, Newtonsoft.Json.JsonConvert.SerializeObject(diagnosticsReport, Newtonsoft.Json.Formatting.Indented));
                if (!string.IsNullOrWhiteSpace(result.PackageDirectoryPath))
                {
                    string packagedDiagnosticsPath = Path.Combine(result.PackageDirectoryPath, Path.GetFileName(result.DiagnosticsReportPath));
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

    private static string BuildBaselineKey(string projectKey, string? profileName)
    {
        string normalizedProfileName = profileName?.Trim() ?? string.Empty;
        return string.IsNullOrWhiteSpace(normalizedProfileName)
            ? projectKey
            : $"{projectKey}__{normalizedProfileName}";
    }

}
