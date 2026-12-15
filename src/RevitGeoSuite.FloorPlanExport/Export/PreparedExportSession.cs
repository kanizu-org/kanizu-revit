using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Diagnostics;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.Validation;

namespace RevitGeoSuite.FloorPlanExport.Export;

/// <summary>
/// Detached per-view diagnostics metadata snapshotted on the Revit UI thread so diagnostics
/// report construction can run safely off-thread without touching Revit API objects.
/// </summary>
public sealed class ExportDiagnosticsViewSeed
{
    public ExportDiagnosticsViewSeed(
        long viewId,
        string viewName,
        string levelName,
        IReadOnlyList<ExportDiagnosticsFamilyOccurrence> unsupportedOpeningFamilies)
    {
        ViewId = viewId;
        ViewName = viewName ?? string.Empty;
        LevelName = levelName ?? string.Empty;
        UnsupportedOpeningFamilies = unsupportedOpeningFamilies ?? Array.Empty<ExportDiagnosticsFamilyOccurrence>();
    }

    public long ViewId { get; }

    public string ViewName { get; }

    public string LevelName { get; }

    public IReadOnlyList<ExportDiagnosticsFamilyOccurrence> UnsupportedOpeningFamilies { get; }
}

public sealed class PreparedExportSession
{
    public PreparedExportSession(
        string outputDirectory,
        int targetEpsg,
        ExportFeatureType featureTypes,
        IReadOnlyList<ViewPlan> selectedViews,
        IReadOnlyList<ViewExportContext> contexts,
        FloorExportPreparationResult prepared,
        IncrementalExportMode incrementalExportMode,
        IReadOnlyDictionary<string, string> floorCategoryOverrides,
        IReadOnlyDictionary<string, string> roomCategoryOverrides,
        IReadOnlyDictionary<string, string> familyCategoryOverrides,
        IReadOnlyList<string> acceptedOpeningFamilies,
        GeometryRepairOptions geometryRepairOptions,
        ExportPackageOptions packageOptions,
        string? profileName,
        string baselineKey,
        string sourceDocumentKey,
        string sourceModelName,
        CoordinateExportMode coordinateMode,
        int? sourceEpsg,
        string? sourceCoordinateSystemId,
        string? sourceCoordinateSystemDefinition,
        UnitSource unitSource,
        UnitGeometrySource unitGeometrySource,
        UnitAttributeSource unitAttributeSource,
        string roomCategoryParameterName,
        LinkExportOptions? linkExportOptions,
        SchemaProfile? activeSchemaProfile,
        ValidationPolicyProfile? activeValidationPolicyProfile,
        IReadOnlyList<LinkedModelSummary>? includedLinks,
        string? sourceModelId = null,
        bool emitVerticalCirculationSidecar = true)
    {
        OutputDirectory = string.IsNullOrWhiteSpace(outputDirectory)
            ? throw new ArgumentException("An output directory is required.", nameof(outputDirectory))
            : outputDirectory.Trim();
        TargetEpsg = targetEpsg;
        FeatureTypes = featureTypes;
        SelectedViews = selectedViews ?? throw new ArgumentNullException(nameof(selectedViews));
        Contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        Prepared = prepared ?? throw new ArgumentNullException(nameof(prepared));
        IncrementalExportMode = incrementalExportMode;
        FloorCategoryOverrides = floorCategoryOverrides ?? throw new ArgumentNullException(nameof(floorCategoryOverrides));
        RoomCategoryOverrides = roomCategoryOverrides ?? throw new ArgumentNullException(nameof(roomCategoryOverrides));
        FamilyCategoryOverrides = familyCategoryOverrides ?? throw new ArgumentNullException(nameof(familyCategoryOverrides));
        AcceptedOpeningFamilies = acceptedOpeningFamilies ?? throw new ArgumentNullException(nameof(acceptedOpeningFamilies));
        GeometryRepairOptions = geometryRepairOptions?.Clone() ?? throw new ArgumentNullException(nameof(geometryRepairOptions));
        PackageOptions = packageOptions ?? throw new ArgumentNullException(nameof(packageOptions));
        ProfileName = string.IsNullOrWhiteSpace(profileName) ? null : profileName.Trim();
        BaselineKey = string.IsNullOrWhiteSpace(baselineKey) ? throw new ArgumentException("A baseline key is required.", nameof(baselineKey)) : baselineKey.Trim();
        SourceDocumentKey = string.IsNullOrWhiteSpace(sourceDocumentKey)
            ? throw new ArgumentException("A source document key is required.", nameof(sourceDocumentKey))
            : sourceDocumentKey.Trim();
        SourceModelName = string.IsNullOrWhiteSpace(sourceModelName) ? "Model" : sourceModelName.Trim();
        CoordinateMode = coordinateMode;
        SourceEpsg = sourceEpsg;
        SourceCoordinateSystemId = string.IsNullOrWhiteSpace(sourceCoordinateSystemId) ? null : sourceCoordinateSystemId.Trim();
        SourceCoordinateSystemDefinition = string.IsNullOrWhiteSpace(sourceCoordinateSystemDefinition) ? null : sourceCoordinateSystemDefinition.Trim();
        OutputEpsg = ExportSourceCrs.OutputEpsg(coordinateMode, sourceEpsg, targetEpsg);
        UnitSource = unitSource;
        UnitGeometrySource = UnitExportSettingsResolver.ResolveGeometrySource(unitSource, unitGeometrySource);
        UnitAttributeSource = UnitExportSettingsResolver.ResolveAttributeSource(unitSource, UnitGeometrySource, unitAttributeSource);
        RoomCategoryParameterName = string.IsNullOrWhiteSpace(roomCategoryParameterName) ? "Name" : roomCategoryParameterName.Trim();
        LinkExportOptions = linkExportOptions?.Clone() ?? new LinkExportOptions();
        ActiveSchemaProfile = activeSchemaProfile?.Clone() ?? SchemaProfile.CreateCoreProfile();
        ActiveValidationPolicyProfile = activeValidationPolicyProfile?.Clone() ?? ValidationPolicyProfile.CreateRecommendedProfile();
        IncludedLinks = includedLinks ?? Array.Empty<LinkedModelSummary>();
        SourceModelId = !string.IsNullOrWhiteSpace(sourceModelId) && !RevitKey.IsDocumentModelKey(sourceModelId)
            ? sourceModelId!.Trim()
            : string.Empty;
        EmitVerticalCirculationSidecar = emitVerticalCirculationSidecar;
        DiagnosticsViewSeeds = BuildDiagnosticsViewSeeds(Contexts);
    }

    public string OutputDirectory { get; }

    public int TargetEpsg { get; }

    public ExportFeatureType FeatureTypes { get; }

    public IReadOnlyList<ViewPlan> SelectedViews { get; }

    public IReadOnlyList<ViewExportContext> Contexts { get; }

    public FloorExportPreparationResult Prepared { get; }

    public IncrementalExportMode IncrementalExportMode { get; }

    public IReadOnlyDictionary<string, string> FloorCategoryOverrides { get; }

    public IReadOnlyDictionary<string, string> RoomCategoryOverrides { get; }

    public IReadOnlyDictionary<string, string> FamilyCategoryOverrides { get; }

    public IReadOnlyList<string> AcceptedOpeningFamilies { get; }

    public GeometryRepairOptions GeometryRepairOptions { get; }

    public ExportPackageOptions PackageOptions { get; }

    public string? ProfileName { get; }

    public string BaselineKey { get; }

    public string SourceDocumentKey { get; }

    /// <summary>
    /// Stable model GUID from <c>RevitModelKeyResolver</c> (empty when the model has no persisted GUID
    /// so local filesystem paths are never leaked into handover sidecars).
    /// </summary>
    public string SourceModelId { get; }

    public string SourceModelName { get; }

    public CoordinateExportMode CoordinateMode { get; }

    public int? SourceEpsg { get; }

    public string? SourceCoordinateSystemId { get; }

    public string? SourceCoordinateSystemDefinition { get; }

    public int OutputEpsg { get; }

    public UnitSource UnitSource { get; }

    public UnitGeometrySource UnitGeometrySource { get; }

    public UnitAttributeSource UnitAttributeSource { get; }

    public string RoomCategoryParameterName { get; }

    public LinkExportOptions LinkExportOptions { get; }

    public SchemaProfile ActiveSchemaProfile { get; }

    public ValidationPolicyProfile ActiveValidationPolicyProfile { get; }

    public IReadOnlyList<LinkedModelSummary> IncludedLinks { get; }

    public ExportFormat OutputFormat { get; set; } = ExportFormat.GeoPackage;

    public string OutputNamePrefix { get; set; } = string.Empty;

    /// <summary>
    /// When true (default), emits <c>vertical_circulation.v2.json</c> beside the exported artifacts
    /// whenever vertical circulation elements are present.
    /// </summary>
    public bool EmitVerticalCirculationSidecar { get; set; } = true;

    /// <summary>
    /// True when the output folder is a package's staging <c>gis/</c>: <c>vertical_circulation.v2.json</c> is
    /// then a draft that the package publisher chains to its destination's lineage. False (default) for a
    /// standalone export, which continues the output folder's own lineage.
    /// </summary>
    public bool StageVerticalCirculationForPackage { get; set; }

    /// <summary>Detached per-view diagnostics metadata snapshotted on the Revit UI thread.</summary>
    public IReadOnlyList<ExportDiagnosticsViewSeed> DiagnosticsViewSeeds { get; }

    /// <summary>
    /// Optional deferred field list to write as <c>gis-fields.json</c> during the write phase
    /// (avoids writing files to the output directory if cancelled during Revit preparation).
    /// </summary>
    public GisFieldList? PendingFieldList { get; set; }

    private static IReadOnlyList<ExportDiagnosticsViewSeed> BuildDiagnosticsViewSeeds(
        IReadOnlyList<ViewExportContext> contexts)
    {
        List<ExportDiagnosticsViewSeed> seeds = new(contexts.Count);
        foreach (ViewExportContext context in contexts)
        {
            List<ExportDiagnosticsFamilyOccurrence> unsupported = context.UnsupportedOpenings
                .Concat(context.LinkedSources.SelectMany(source => source.UnsupportedOpenings))
                .GroupBy(opening => OpeningFamilyClassifier.GetFamilyName(opening), StringComparer.OrdinalIgnoreCase)
                .Select(group => new ExportDiagnosticsFamilyOccurrence
                {
                    FamilyName = group.Key,
                    Count = group.Count(),
                })
                .OrderBy(group => group.FamilyName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            seeds.Add(new ExportDiagnosticsViewSeed(
                context.View.Id.Value,
                context.View.Name ?? string.Empty,
                context.Level.Name ?? string.Empty,
                unsupported));
        }

        return seeds;
    }
}
