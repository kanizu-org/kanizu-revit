using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Validation;

namespace RevitGeoSuite.FloorPlanExport.UI;

public sealed class ExportDialogResult
{
    public ExportDialogResult(
        IReadOnlyList<ViewPlan> selectedViews,
        string outputDirectory,
        int targetEpsg,
        ExportFeatureType featureTypes,
        IncrementalExportMode incrementalExportMode,
        bool generateDiagnosticsReport,
        bool generatePackageOutput,
        bool includePackageLegend,
        PackagingMode packagingMode,
        bool validateAfterWrite,
        bool generateQgisArtifacts,
        PostExportActionOptions? postExportActions,
        GeometryRepairOptions geometryRepairOptions,
        string? selectedProfileName,
        UiLanguage uiLanguage,
        UnitSource unitSource,
        UnitGeometrySource unitGeometrySource,
        UnitAttributeSource unitAttributeSource,
        string roomCategoryParameterName,
        bool simplifyStairUnits = false,
        bool simplifyEscalatorUnits = false,
        LinkExportOptions? linkExportOptions = null,
        SchemaProfile? activeSchemaProfile = null,
        ValidationPolicyProfile? activeValidationPolicyProfile = null,
        bool use3DSectionBoxExport = false,
        double sectionBoxAboveFloorMeters = 1.2,
        double sectionBoxBelowFloorMeters = 0.0,
        bool keep3DTempViewsForDebug = false,
        IReadOnlyList<string>? unitCategories = null)
        : this(
            selectedViews,
            outputDirectory,
            targetEpsg,
            featureTypes,
            incrementalExportMode,
            generateDiagnosticsReport,
            generatePackageOutput,
            includePackageLegend,
            packagingMode,
            validateAfterWrite,
            generateQgisArtifacts,
            postExportActions,
            geometryRepairOptions,
            selectedProfileName,
            uiLanguage,
            CoordinateExportMode.SharedCoordinates,
            unitSource,
            unitGeometrySource,
            unitAttributeSource,
            roomCategoryParameterName,
            simplifyStairUnits,
            simplifyEscalatorUnits,
            linkExportOptions,
            activeSchemaProfile,
            activeValidationPolicyProfile,
            use3DSectionBoxExport,
            sectionBoxAboveFloorMeters,
            sectionBoxBelowFloorMeters,
            keep3DTempViewsForDebug,
            unitCategories)
    {
    }

    public ExportDialogResult(
        IReadOnlyList<ViewPlan> selectedViews,
        string outputDirectory,
        int targetEpsg,
        ExportFeatureType featureTypes,
        IncrementalExportMode incrementalExportMode,
        bool generateDiagnosticsReport,
        bool generatePackageOutput,
        bool includePackageLegend,
        PackagingMode packagingMode,
        bool validateAfterWrite,
        bool generateQgisArtifacts,
        PostExportActionOptions? postExportActions,
        GeometryRepairOptions geometryRepairOptions,
        string? selectedProfileName,
        UiLanguage uiLanguage,
        CoordinateExportMode coordinateMode,
        UnitSource unitSource,
        UnitGeometrySource unitGeometrySource,
        UnitAttributeSource unitAttributeSource,
        string roomCategoryParameterName,
        bool simplifyStairUnits = false,
        bool simplifyEscalatorUnits = false,
        LinkExportOptions? linkExportOptions = null,
        SchemaProfile? activeSchemaProfile = null,
        ValidationPolicyProfile? activeValidationPolicyProfile = null,
        bool use3DSectionBoxExport = false,
        double sectionBoxAboveFloorMeters = 1.2,
        double sectionBoxBelowFloorMeters = 0.0,
        bool keep3DTempViewsForDebug = false,
        IReadOnlyList<string>? unitCategories = null)
    {
        string? normalizedSelectedProfileName = selectedProfileName?.Trim();
        string normalizedRoomCategoryParameterName = roomCategoryParameterName?.Trim() ?? string.Empty;
        GeometryRepairOptions normalizedGeometryRepairOptions = geometryRepairOptions ?? throw new ArgumentNullException(nameof(geometryRepairOptions));

        if (string.IsNullOrEmpty(normalizedSelectedProfileName))
        {
            normalizedSelectedProfileName = null;
        }

        if (normalizedRoomCategoryParameterName.Length == 0)
        {
            normalizedRoomCategoryParameterName = "Name";
        }

        SelectedViews = selectedViews ?? throw new ArgumentNullException(nameof(selectedViews));
        OutputDirectory = outputDirectory ?? throw new ArgumentNullException(nameof(outputDirectory));
        TargetEpsg = targetEpsg;
        FeatureTypes = featureTypes;
        IncrementalExportMode = incrementalExportMode;
        GenerateDiagnosticsReport = generateDiagnosticsReport;
        GeneratePackageOutput = generatePackageOutput;
        IncludePackageLegend = includePackageLegend;
        PackagingMode = packagingMode;
        ValidateAfterWrite = validateAfterWrite;
        GenerateQgisArtifacts = generateQgisArtifacts;
        PostExportActions = postExportActions?.Clone() ?? new PostExportActionOptions();
        GeometryRepairOptions = normalizedGeometryRepairOptions.Clone();
        SelectedProfileName = normalizedSelectedProfileName;
        UiLanguage = uiLanguage;
        CoordinateMode = coordinateMode;
        UnitGeometrySource = UnitExportSettingsResolver.ResolveGeometrySource(unitSource, unitGeometrySource);
        UnitAttributeSource = UnitExportSettingsResolver.ResolveAttributeSource(unitSource, UnitGeometrySource, unitAttributeSource);
        UnitSource = UnitExportSettingsResolver.ToLegacy(UnitGeometrySource, UnitAttributeSource);
        RoomCategoryParameterName = normalizedRoomCategoryParameterName;
        SimplifyStairUnits = simplifyStairUnits;
        SimplifyEscalatorUnits = simplifyEscalatorUnits;
        LinkExportOptions = linkExportOptions?.Clone() ?? new LinkExportOptions();
        ActiveSchemaProfile = activeSchemaProfile?.Clone() ?? SchemaProfile.CreateCoreProfile();
        ActiveValidationPolicyProfile = activeValidationPolicyProfile?.Clone() ?? ValidationPolicyProfile.CreateRecommendedProfile();
        Use3DSectionBoxExport = use3DSectionBoxExport;
        SectionBoxAboveFloorMeters =
            (sectionBoxAboveFloorMeters > 0d && !double.IsNaN(sectionBoxAboveFloorMeters) && !double.IsInfinity(sectionBoxAboveFloorMeters))
                ? sectionBoxAboveFloorMeters
                : 1.2;
        SectionBoxBelowFloorMeters =
            (!double.IsNaN(sectionBoxBelowFloorMeters) && !double.IsInfinity(sectionBoxBelowFloorMeters))
                ? sectionBoxBelowFloorMeters
                : 0.0;
        Keep3DTempViewsForDebug = keep3DTempViewsForDebug;
        UnitCategories = unitCategories ?? Array.Empty<string>();
    }

    public IReadOnlyList<ViewPlan> SelectedViews { get; }

    public string OutputDirectory { get; }

    public int TargetEpsg { get; }

    public ExportFeatureType FeatureTypes { get; }

    public IncrementalExportMode IncrementalExportMode { get; }

    public bool GenerateDiagnosticsReport { get; }

    public bool GeneratePackageOutput { get; }

    public bool IncludePackageLegend { get; }

    public PackagingMode PackagingMode { get; }

    public bool ValidateAfterWrite { get; }

    public bool GenerateQgisArtifacts { get; }

    public PostExportActionOptions PostExportActions { get; }

    public GeometryRepairOptions GeometryRepairOptions { get; }

    public string? SelectedProfileName { get; }

    public UiLanguage UiLanguage { get; }

    public CoordinateExportMode CoordinateMode { get; }

    public UnitSource UnitSource { get; }

    public UnitGeometrySource UnitGeometrySource { get; }

    public UnitAttributeSource UnitAttributeSource { get; }

    public string RoomCategoryParameterName { get; }

    public LinkExportOptions LinkExportOptions { get; }

    public bool SimplifyStairUnits { get; }

    public bool SimplifyEscalatorUnits { get; }

    public bool Use3DSectionBoxExport { get; }

    public double SectionBoxAboveFloorMeters { get; }

    public double SectionBoxBelowFloorMeters { get; }

    public bool Keep3DTempViewsForDebug { get; }

    public IReadOnlyList<string> UnitCategories { get; }

    public SchemaProfile ActiveSchemaProfile { get; }

    public ValidationPolicyProfile ActiveValidationPolicyProfile { get; }

    public ExportFormat OutputFormat { get; set; } = ExportFormat.GeoPackage;

    public string OutputNamePrefix { get; set; } = string.Empty;

    /// <summary>
    /// True when the output folder is a package's staging <c>gis/</c>: <c>vertical_circulation.v2.json</c> is
    /// then a draft that the package publisher chains to its destination's lineage. False (default) for a
    /// standalone export, which continues the output folder's own lineage.
    /// </summary>
    public bool StageVerticalCirculationForPackage { get; set; }

    /// <summary>
    /// The pieces of each floor as the model's previous station export numbered them, so each piece
    /// keeps its <c>revit_key</c>. <see cref="FloorPartHistory.None"/> numbers them as on a first export.
    /// </summary>
    public FloorPartHistory FloorPartHistory { get; set; } = FloorPartHistory.None;
}
