using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.GisTools;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.Coordinates;
using RevitGeoSuite.FloorPlanExport.Core.Geometry;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Preview;
using RevitGeoSuite.FloorPlanExport.Core.Schema;
using RevitGeoSuite.FloorPlanExport.Core.Validation;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.FloorPlanExport.UI;

public sealed class FloorPlanExportSession : IDisposable
{
    private readonly IReadOnlyList<ViewPlan> _views;
    private readonly IReadOnlyList<LinkSelectionItem> _availableLinks;
    private readonly Func<ExportDialogResult, Action<ExportProgressUpdate>?, FloorGeoPackageExportResult>? _runExportRequested;
    private readonly Func<ExportDialogResult, Action<ExportProgressUpdate>?, CancellationToken, Action<string>?, Action?, Task<FloorGeoPackageExportResult>>? _runExportAsyncRequested;
    private readonly Func<ExportProfileScope, string, ExportDialogSettings, ExportProfileScope>? _saveProfileRequested;
    private readonly Action<ExportProfile>? _deleteProfileRequested;
    private readonly Action<ExportDialogSettings>? _saveSettingsRequested;
    private readonly ModelCoordinateInfo? _coordinateInfo;
    private readonly WebRpcBridge _bridge;
    private readonly HostJobSummaryStore? _jobSummaryStore;
    private readonly string _documentId;
    private readonly FloorPlanExportRunCoordinator _runCoordinator;
    private readonly bool _ownsRunCoordinator;
    private readonly SynchronizationContext? _uiSyncContext;
    private ExporterSettingsPayload _currentPayload;
    private ExportDialogSettings _baseSettings;
    private List<ExportProfile> _profiles;
    private List<SchemaProfile> _schemaProfiles;
    private List<ValidationPolicyProfile> _validationPolicyProfiles;
    private ExportPreviewController? _previewController;
    private IReadOnlyList<ViewPlan> _previewViews = Array.Empty<ViewPlan>();
    private ViewPlan? _currentPreviewView;
    private PreviewInitialStateResponse? _previewState;
    private ExportResultInitialStateResponse? _lastResultPayload;
    private FloorPlanExportRunOutcome<ExportResultInitialStateResponse>? _lastOutcome;
    private string _lastOutputDirectory = string.Empty;
    private readonly Func<string?>? _rulesSavedStatus;
    private readonly Func<ExportDialogResult, string?>? _stationOverrides;
    private bool _rulesSaved;
    private string? _previewStationOverrides;
    private ExecutionProgressPayload _latestProgress;

    public FloorPlanExportSession(
        WebRpcBridge bridge,
        IReadOnlyList<ViewPlan> views,
        ExportDialogSettings settings,
        IReadOnlyList<LinkSelectionItem>? availableLinks = null,
        IReadOnlyList<ExportProfile>? profiles = null,
        Action<ExportDialogSettings>? saveSettingsRequested = null,
        Func<ExportProfileScope, string, ExportDialogSettings, ExportProfileScope>? saveProfileRequested = null,
        Action<ExportProfile>? deleteProfileRequested = null,
        Func<ExportDialogResult, Action<ExportProgressUpdate>?, FloorGeoPackageExportResult>? runExportRequested = null,
        ModelCoordinateInfo? coordinateInfo = null,
        Func<string?>? rulesSavedStatus = null,
        Func<ExportDialogResult, string?>? stationOverrides = null,
        Func<ExportDialogResult, Action<ExportProgressUpdate>?, CancellationToken, Action<string>?, Action?, Task<FloorGeoPackageExportResult>>? runExportAsyncRequested = null,
        HostJobSummaryStore? jobSummaryStore = null,
        string? documentId = null,
        FloorPlanExportRunCoordinator? runCoordinator = null)
    {
        _rulesSavedStatus = rulesSavedStatus;
        _stationOverrides = stationOverrides;
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _views = views ?? throw new ArgumentNullException(nameof(views));
        _baseSettings = settings ?? throw new ArgumentNullException(nameof(settings));
        _availableLinks = (availableLinks ?? Array.Empty<LinkSelectionItem>()).ToList();
        _profiles = (profiles ?? Array.Empty<ExportProfile>()).Select(CloneProfile).ToList();
        _saveSettingsRequested = saveSettingsRequested;
        _saveProfileRequested = saveProfileRequested;
        _deleteProfileRequested = deleteProfileRequested;
        _runExportRequested = runExportRequested;
        _runExportAsyncRequested = runExportAsyncRequested;
        _coordinateInfo = coordinateInfo;
        _jobSummaryStore = jobSummaryStore;
        _documentId = documentId?.Trim() ?? string.Empty;
        // The shell window shares one coordinator across the sessions it creates, so a run is
        // reserved before the first Revit callback picks (or replaces) the session.
        _ownsRunCoordinator = runCoordinator == null;
        _runCoordinator = runCoordinator ?? new FloorPlanExportRunCoordinator(_jobSummaryStore);
        _uiSyncContext = SynchronizationContext.Current;
        _schemaProfiles = SchemaProfile.NormalizeProfiles(_baseSettings.SchemaProfiles).Select(profile => profile.Clone()).ToList();
        _validationPolicyProfiles = ValidationPolicyProfile.NormalizeProfiles(_baseSettings.ValidationPolicyProfiles).Select(profile => profile.Clone()).ToList();
        _currentPayload = ToPayload(_baseSettings, selectedProfileName: null);
        _latestProgress = BuildInitialProgress(_baseSettings.UiLanguage);
    }

    public ExportDialogSettings BuildSettings()
    {
        return ToSettings(_currentPayload);
    }

    public string DocumentId => _documentId;

    public void Dispose()
    {
        if (_ownsRunCoordinator)
        {
            _runCoordinator.Dispose();
        }

        _previewController?.DiscardPendingChangesOnClose();
    }

    public void RegisterHandlers(WebRpcBridge bridge)
    {
        bridge.RegisterHandler(new GetInitialStateHandler(this));
        bridge.RegisterHandler(new PreparePreviewHandler(this));
        bridge.RegisterHandler(new PreviewGetInitialStateHandler(this));
        bridge.RegisterHandler(new PreviewLoadViewHandler(this));
        bridge.RegisterHandler(new PreviewAssignCategoryHandler(this));
        bridge.RegisterHandler(new PreviewClearAssignmentHandler(this));
        bridge.RegisterHandler(new PreviewSaveAssignmentsHandler(this));
        bridge.RegisterHandler(new PreviewDiscardAssignmentsHandler(this));
        bridge.RegisterHandler(new PreviewDiscardOnCloseHandler(this));
        bridge.RegisterHandler(new RunExportHandler(this));
        bridge.RegisterHandler(new ProgressInitialStateHandler(this));
        bridge.RegisterHandler(new ResultInitialStateHandler(this));
        bridge.RegisterHandler(new OpenOutputFolderHandler(this));
        bridge.RegisterHandler(new SaveProfileHandler(this));
        bridge.RegisterHandler(new DeleteProfileHandler(this));
        bridge.RegisterHandler(new CancelHandler(this));
    }

    public ExporterInitialStateResponse BuildInitialState(ExporterSettingsPayload? payload = null)
    {
        ExporterSettingsPayload nextPayload = ClonePayload(payload ?? _currentPayload);
        return new ExporterInitialStateResponse
        {
            DocumentName = _views.FirstOrDefault()?.Document?.Title ?? ProjectInfo.Name,
            Version = ProjectInfo.VersionTag,
            CoordinateStatus = BuildCoordinateStatus(),
            CoordinateDetail = BuildCoordinateDetail(),
            Settings = nextPayload,
            Views = _views
                .Select(view =>
                {
                    string levelName = view.GenLevel?.Name ?? "<no level>";
                    return new ExporterViewOption
                    {
                        Id = view.Id.Value,
                        Name = view.Name,
                        LevelName = levelName,
                        DisplayName = $"{view.Name} [Level: {levelName}]",
                    };
                })
                .ToList(),
            Links = _availableLinks
                .Select(link => new ExporterLinkOption
                {
                    Id = link.LinkInstanceId,
                    DisplayName = link.DisplayName,
                    SourceDocumentName = link.SourceDocumentName ?? string.Empty,
                })
                .ToList(),
            Profiles = _profiles
                .OrderBy(profile => profile.Scope)
                .ThenBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
                .Select(profile => new ExporterProfileOption
                {
                    Name = profile.Name,
                    Scope = ToScopeString(profile.Scope),
                    DisplayName = $"[{profile.Scope}] {profile.Name}",
                    Settings = ToPayload(profile.ToSettings(), profile.Name),
                })
                .ToList(),
            SchemaProfiles = _schemaProfiles.Select(profile => new ExporterNamedOption { Name = profile.Name }).ToList(),
            ValidationPolicies = _validationPolicyProfiles.Select(profile => new ExporterNamedOption { Name = profile.Name }).ToList(),
            UnitCategoryOptions = ZoneCatalog.CreateDefault().GetKnownCategories(includeUnspecified: true).ToList(),
            LatestJobSummary = _jobSummaryStore?.TryGetLatestForDocument(_documentId)?.ToPayload(),
            CrsPresetGroups = CrsPresetCatalog.GetAllGroups()
                .Select(group => new ExporterCrsPresetGroup
                {
                    Region = group.Region,
                    Entries = group.Entries
                        .Select(entry => new ExporterCrsPreset
                        {
                            Epsg = entry.Epsg,
                            DisplayName = entry.DisplayName,
                        })
                        .ToList(),
                })
                .ToList(),
        };
    }

    private ExporterSettingsPayload ToPayload(ExportDialogSettings settings, string? selectedProfileName)
    {
        ExportFeatureType featureTypes = settings.FeatureTypes == ExportFeatureType.None
            ? ExportFeatureType.All
            : settings.FeatureTypes;
        UnitGeometrySource geometrySource = UnitExportSettingsResolver.ResolveGeometrySource(settings.UnitSource, settings.UnitGeometrySource);
        UnitAttributeSource attributeSource = UnitExportSettingsResolver.ResolveAttributeSource(settings.UnitSource, geometrySource, settings.UnitAttributeSource);
        LinkExportOptions linkOptions = settings.LinkExportOptions?.Clone() ?? new LinkExportOptions();
        List<long> selectedViewIds = (settings.SelectedViewIds == null || settings.SelectedViewIds.Count == 0)
            ? GisModelSettings.ChooseDefaultViews(_views).Select(view => view.Id.Value).ToList()
            : settings.SelectedViewIds.Distinct().ToList();
        string outputDirectory = string.IsNullOrWhiteSpace(settings.OutputDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : settings.OutputDirectory.Trim();

        int payloadTargetEpsg = settings.CoordinateMode == CoordinateExportMode.ConvertToTargetCrs
            ? settings.TargetEpsg
            : (_coordinateInfo?.ResolvedSourceEpsg ?? ProjectInfo.DefaultTargetEpsg);

        return new ExporterSettingsPayload
        {
            OutputDirectory = outputDirectory,
            TargetEpsg = payloadTargetEpsg > 0
                ? JapanPlaneRectangular.NormalizeEpsg(payloadTargetEpsg)
                : ProjectInfo.DefaultTargetEpsg,
            CoordinateMode = settings.CoordinateMode == CoordinateExportMode.ConvertToTargetCrs ? "convert" : "shared",
            OutputFormat = settings.OutputFormat switch
            {
                ExportFormat.Shapefile => "shapefile",
                ExportFormat.LegacyShapefile => "legacy_shapefile",
                _ => "geopackage",
            },
            OutputNamePrefix = settings.OutputNamePrefix?.Trim() ?? string.Empty,
            IncrementalExportMode = settings.IncrementalExportMode == IncrementalExportMode.ChangedViewsOnly ? "changed" : "all",
            PackagingMode = settings.PackagingMode switch
            {
                PackagingMode.PerViewGeoPackage => "perView",
                PackagingMode.PerLevelGeoPackage => "perLevel",
                PackagingMode.PerBuildingGeoPackage => "perBuilding",
                _ => "perFeature",
            },
            SelectedViewIds = selectedViewIds,
            IncludeLinkedModels = linkOptions.IncludeLinkedModels,
            SelectedLinkIds = linkOptions.SelectedLinkInstanceIds?.Distinct().ToList() ?? new List<long>(),
            Unit = featureTypes.HasFlag(ExportFeatureType.Unit),
            Detail = featureTypes.HasFlag(ExportFeatureType.Detail),
            Opening = featureTypes.HasFlag(ExportFeatureType.Opening),
            Level = featureTypes.HasFlag(ExportFeatureType.Level),
            Fixture = featureTypes.HasFlag(ExportFeatureType.Fixture),
            GenerateDiagnosticsReport = settings.GenerateDiagnosticsReport,
            GeneratePackageOutput = settings.GeneratePackageOutput,
            IncludePackageLegend = settings.IncludePackageLegend,
            ValidateAfterWrite = settings.ValidateAfterWrite,
            GenerateQgisArtifacts = settings.GenerateQgisArtifacts,
            OpenOutputFolder = settings.PostExportActions?.OpenOutputFolder == true,
            LaunchQgis = settings.PostExportActions?.LaunchQgis == true,
            UnitGeometrySource = geometrySource == UnitGeometrySource.Rooms ? "rooms" : "floors",
            UnitAttributeSource = attributeSource switch
            {
                UnitAttributeSource.Rooms => "rooms",
                UnitAttributeSource.Hybrid => "hybrid",
                _ => "floors",
            },
            RoomCategoryParameterName = string.IsNullOrWhiteSpace(settings.RoomCategoryParameterName)
                ? "Name"
                : settings.RoomCategoryParameterName.Trim(),
            ActiveSchemaProfileName = SchemaProfile.ResolveActiveName(settings.SchemaProfiles, settings.ActiveSchemaProfileName),
            ActiveValidationPolicyProfileName = ValidationPolicyProfile.ResolveActiveName(settings.ValidationPolicyProfiles, settings.ActiveValidationPolicyProfileName),
            SimplifyStairUnits = settings.SimplifyStairUnits,
            SimplifyEscalatorUnits = settings.SimplifyEscalatorUnits,
            UnitCategories = settings.UnitCategories?.ToList() ?? new List<string>(),
            Use3DSectionBoxExport = settings.Use3DSectionBoxExport,
            SectionBoxAboveFloorMeters = settings.SectionBoxAboveFloorMeters > 0d
                ? settings.SectionBoxAboveFloorMeters
                : Temp3DViewScope.DefaultAboveFloorMeters,
            SectionBoxBelowFloorMeters = double.IsNaN(settings.SectionBoxBelowFloorMeters)
                ? Temp3DViewScope.DefaultBelowFloorMeters
                : settings.SectionBoxBelowFloorMeters,
            Keep3DTempViewsForDebug = settings.Keep3DTempViewsForDebug,
            SelectedProfileName = selectedProfileName,
        };
    }

    private ExportDialogSettings ToSettings(ExporterSettingsPayload payload)
    {
        ExportDialogSettings profileBase = ResolveSelectedProfileSettings(payload);
        List<SchemaProfile> schemaProfiles = SchemaProfile.NormalizeProfiles(profileBase.SchemaProfiles)
            .Select(profile => profile.Clone())
            .ToList();
        List<ValidationPolicyProfile> validationPolicyProfiles = ValidationPolicyProfile.NormalizeProfiles(profileBase.ValidationPolicyProfiles)
            .Select(profile => profile.Clone())
            .ToList();

        if (payload.SelectedProfileName == null)
        {
            schemaProfiles = _schemaProfiles.Select(profile => profile.Clone()).ToList();
            validationPolicyProfiles = _validationPolicyProfiles.Select(profile => profile.Clone()).ToList();
        }

        UnitGeometrySource geometrySource = payload.UnitGeometrySource == "rooms"
            ? UnitGeometrySource.Rooms
            : UnitGeometrySource.Floors;
        UnitAttributeSource attributeSource = payload.UnitAttributeSource switch
        {
            "rooms" => UnitAttributeSource.Rooms,
            "hybrid" when geometrySource != UnitGeometrySource.Rooms => UnitAttributeSource.Hybrid,
            _ => UnitAttributeSource.Floors,
        };
        UnitSource unitSource = UnitExportSettingsResolver.ToLegacy(geometrySource, attributeSource);

        return new ExportDialogSettings
        {
            OutputDirectory = payload.OutputDirectory?.Trim() ?? string.Empty,
            TargetEpsg = payload.TargetEpsg > 0
                ? JapanPlaneRectangular.NormalizeEpsg(payload.TargetEpsg)
                : ProjectInfo.DefaultTargetEpsg,
            FeatureTypes = ToFeatureTypes(payload),
            SelectedViewIds = payload.SelectedViewIds?.Distinct().ToList() ?? new List<long>(),
            IncrementalExportMode = payload.IncrementalExportMode == "changed"
                ? IncrementalExportMode.ChangedViewsOnly
                : IncrementalExportMode.AllSelectedViews,
            GenerateDiagnosticsReport = payload.GenerateDiagnosticsReport,
            GeneratePackageOutput = payload.GeneratePackageOutput,
            IncludePackageLegend = payload.IncludePackageLegend,
            PackagingMode = payload.PackagingMode switch
            {
                "perView" => PackagingMode.PerViewGeoPackage,
                "perLevel" => PackagingMode.PerLevelGeoPackage,
                "perBuilding" => PackagingMode.PerBuildingGeoPackage,
                _ => PackagingMode.PerViewPerFeatureFiles,
            },
            ValidateAfterWrite = payload.ValidateAfterWrite,
            GenerateQgisArtifacts = payload.GenerateQgisArtifacts,
            PostExportActions = new PostExportActionOptions
            {
                OpenOutputFolder = payload.OpenOutputFolder,
                LaunchQgis = payload.LaunchQgis,
            },
            GeometryRepairOptions = new GeometryRepairOptions(),
            UiLanguage = _baseSettings.UiLanguage,
            CoordinateMode = payload.CoordinateMode == "convert"
                ? CoordinateExportMode.ConvertToTargetCrs
                : CoordinateExportMode.SharedCoordinates,
            UnitSource = unitSource,
            UnitGeometrySource = geometrySource,
            UnitAttributeSource = attributeSource,
            RoomCategoryParameterName = string.IsNullOrWhiteSpace(payload.RoomCategoryParameterName)
                ? "Name"
                : payload.RoomCategoryParameterName.Trim(),
            LinkExportOptions = new LinkExportOptions
            {
                IncludeLinkedModels = payload.IncludeLinkedModels,
                SelectedLinkInstanceIds = payload.SelectedLinkIds?.Distinct().ToList() ?? new List<long>(),
            },
            SimplifyStairUnits = payload.SimplifyStairUnits,
            SimplifyEscalatorUnits = payload.SimplifyEscalatorUnits,
            UnitCategories = payload.UnitCategories?.ToList() ?? new List<string>(),
            Use3DSectionBoxExport = payload.Use3DSectionBoxExport,
            SectionBoxAboveFloorMeters = payload.SectionBoxAboveFloorMeters > 0d
                ? payload.SectionBoxAboveFloorMeters
                : Temp3DViewScope.DefaultAboveFloorMeters,
            SectionBoxBelowFloorMeters = double.IsNaN(payload.SectionBoxBelowFloorMeters)
                ? Temp3DViewScope.DefaultBelowFloorMeters
                : payload.SectionBoxBelowFloorMeters,
            Keep3DTempViewsForDebug = payload.Keep3DTempViewsForDebug,
            SchemaProfiles = schemaProfiles,
            ActiveSchemaProfileName = SchemaProfile.ResolveActiveName(schemaProfiles, payload.ActiveSchemaProfileName),
            ValidationPolicyProfiles = validationPolicyProfiles,
            ActiveValidationPolicyProfileName = ValidationPolicyProfile.ResolveActiveName(validationPolicyProfiles, payload.ActiveValidationPolicyProfileName),
            PreviewBasemapUrlTemplate = _baseSettings.PreviewBasemapUrlTemplate,
            PreviewBasemapAttribution = _baseSettings.PreviewBasemapAttribution,
            OutputFormat = payload.OutputFormat switch
            {
                "shapefile" => ExportFormat.Shapefile,
                "legacy_shapefile" => ExportFormat.LegacyShapefile,
                _ => ExportFormat.GeoPackage,
            },
            OutputNamePrefix = payload.OutputNamePrefix?.Trim() ?? string.Empty,
        };
    }

    private ExportDialogSettings ResolveSelectedProfileSettings(ExporterSettingsPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.SelectedProfileName))
        {
            ExportProfile? profile = _profiles.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, payload.SelectedProfileName, StringComparison.OrdinalIgnoreCase));
            if (profile != null)
            {
                return profile.ToSettings();
            }
        }

        return _baseSettings;
    }

    private ExportDialogResult ToResult(ExporterSettingsPayload payload)
    {
        ExportDialogSettings settings = ToSettings(payload);
        List<ViewPlan> selectedViews = ResolveSelectedViews(settings.SelectedViewIds);
        SchemaProfile activeSchemaProfile = SchemaProfile.ResolveActive(settings.SchemaProfiles, settings.ActiveSchemaProfileName);
        ValidationPolicyProfile activeValidationPolicyProfile = ValidationPolicyProfile.NormalizeProfiles(settings.ValidationPolicyProfiles)
            .FirstOrDefault(profile => string.Equals(
                profile.Name,
                ValidationPolicyProfile.ResolveActiveName(settings.ValidationPolicyProfiles, settings.ActiveValidationPolicyProfileName),
                StringComparison.OrdinalIgnoreCase))
            ?.Clone() ?? ValidationPolicyProfile.CreateRecommendedProfile();

        return new ExportDialogResult(
            selectedViews,
            settings.OutputDirectory,
            settings.TargetEpsg,
            settings.FeatureTypes,
            settings.IncrementalExportMode,
            settings.GenerateDiagnosticsReport,
            settings.GeneratePackageOutput,
            settings.IncludePackageLegend,
            settings.PackagingMode,
            settings.ValidateAfterWrite,
            settings.GenerateQgisArtifacts,
            settings.PostExportActions,
            settings.GeometryRepairOptions,
            payload.SelectedProfileName,
            settings.UiLanguage,
            settings.CoordinateMode,
            settings.UnitSource,
            settings.UnitGeometrySource,
            settings.UnitAttributeSource,
            settings.RoomCategoryParameterName,
            settings.SimplifyStairUnits,
            settings.SimplifyEscalatorUnits,
            settings.LinkExportOptions,
            activeSchemaProfile,
            activeValidationPolicyProfile,
            settings.Use3DSectionBoxExport,
            settings.SectionBoxAboveFloorMeters,
            settings.SectionBoxBelowFloorMeters,
            settings.Keep3DTempViewsForDebug,
            settings.UnitCategories)
        {
            OutputFormat = settings.OutputFormat,
            OutputNamePrefix = settings.OutputNamePrefix?.Trim() ?? string.Empty,
        };
    }

    private ExportPreviewRequest ToPreviewRequest(ExporterSettingsPayload payload)
    {
        ExportDialogSettings settings = ToSettings(payload);
        return new ExportPreviewRequest(
            ResolveSelectedViews(settings.SelectedViewIds),
            settings.FeatureTypes,
            new GeometryRepairOptions(),
            settings.UiLanguage,
            settings.CoordinateMode,
            settings.TargetEpsg,
            _coordinateInfo?.ResolvedSourceEpsg,
            _coordinateInfo?.SiteCoordinateSystemId,
            _coordinateInfo?.SiteCoordinateSystemDefinition,
            _coordinateInfo?.SurveyPointSharedCoordinates,
            settings.UnitSource,
            settings.UnitGeometrySource,
            settings.UnitAttributeSource,
            settings.RoomCategoryParameterName,
            settings.LinkExportOptions,
            SchemaProfile.ResolveActive(settings.SchemaProfiles, settings.ActiveSchemaProfileName),
            _baseSettings.PreviewBasemapUrlTemplate,
            _baseSettings.PreviewBasemapAttribution,
            settings.SimplifyStairUnits,
            settings.SimplifyEscalatorUnits,
            settings.Use3DSectionBoxExport,
            settings.SectionBoxAboveFloorMeters,
            settings.SectionBoxBelowFloorMeters,
            settings.Keep3DTempViewsForDebug,
            settings.UnitCategories);
    }

    public PreviewInitialStateResponse PreparePreview(ExporterSettingsPayload payload)
    {
        string? validationError = Validate(payload);
        if (validationError != null)
        {
            throw new InvalidOperationException(validationError);
        }

        _currentPayload = ClonePayload(payload);
        _previewStationOverrides = _stationOverrides?.Invoke(ToResult(_currentPayload));
        ExportPreviewRequest request = ToPreviewRequest(_currentPayload);
        _previewViews = request.SelectedViews.ToList();
        if (_previewViews.Count == 0)
        {
            throw new InvalidOperationException("Select at least one view.");
        }

        ExportPreviewService previewService = new(
            request.SelectedViews.First().Document,
            request.UnitSource,
            request.UnitGeometrySource,
            request.UnitAttributeSource,
            request.RoomCategoryParameterName,
            request.GeometryRepairOptions,
            request.LinkExportOptions,
            request.ActiveSchemaProfile,
            request.SimplifyStairUnits,
            request.SimplifyEscalatorUnits,
            request.Use3DSectionBoxExport,
            request.SectionBoxAboveFloorMeters,
            request.SectionBoxBelowFloorMeters,
            request.Keep3DTempViewsForDebug,
            request.UnitCategories);

        _previewController = new ExportPreviewController(request, previewService);

        int warningCount = 0;
        int unassignedFloorTypeCount = 0;
        List<PreviewViewData> assignmentViews = new();
        foreach (ViewPlan view in _previewViews)
        {
            PreviewDisplayViewState displayState = _previewController.LoadView(view);
            assignmentViews.Add(displayState.SourceViewData);
            warningCount += _previewController.GetWarnings().Count;
            unassignedFloorTypeCount += _previewController.GetUnassignedFloors().Count;
        }

        _currentPreviewView = _previewViews[0];
        PreviewViewPayload currentView = ToViewPayload(
            _previewController,
            _previewController.LoadView(_currentPreviewView));
        _previewState = WebPreviewPayloadMapper.BuildInitialState(
            _previewController,
            _previewViews,
            currentView,
            warningCount,
            unassignedFloorTypeCount,
            WebPreviewPayloadMapper.BuildAssignmentSummary(_previewController, assignmentViews));
        return _previewState;
    }

    public PreviewInitialStateResponse GetPreviewInitialState()
    {
        return _previewState ?? PreparePreview(_currentPayload);
    }

    public PreviewViewPayload LoadPreviewView(long viewId)
    {
        ExportPreviewController controller = EnsurePreviewController();
        ViewPlan view = _previewViews.FirstOrDefault(candidate => candidate.Id.Value == viewId) ??
                        _previewViews.FirstOrDefault() ??
                        throw new InvalidOperationException("No preview views are available.");
        _currentPreviewView = view;
        return ToViewPayload(controller, controller.LoadView(view));
    }

    public PreviewViewPayload AssignPreviewCategory(PreviewAssignmentRequest request)
    {
        ExportPreviewController controller = EnsurePreviewController();
        IReadOnlyList<string> floorTypeNames = WebPreviewPayloadMapper.CleanFloorTypeNames(request.FloorTypeNames);
        if (floorTypeNames.Count > 0 && !string.IsNullOrWhiteSpace(request.Category))
        {
            controller.StageCategoryOverride(floorTypeNames, request.Category.Trim());
            RefreshPreviewReadiness();
        }

        return CurrentPreviewPayload();
    }

    public PreviewViewPayload ClearPreviewAssignment(PreviewClearAssignmentRequest request)
    {
        ExportPreviewController controller = EnsurePreviewController();
        IReadOnlyList<string> floorTypeNames = WebPreviewPayloadMapper.CleanFloorTypeNames(request.FloorTypeNames);
        if (floorTypeNames.Count > 0)
        {
            controller.ClearCategoryOverride(floorTypeNames);
            RefreshPreviewReadiness();
        }

        return CurrentPreviewPayload();
    }

    public PreviewViewPayload SavePreviewAssignments()
    {
        ExportPreviewController controller = EnsurePreviewController();
        controller.SavePendingAssignments();
        RefreshPreviewReadiness();
        return CurrentPreviewPayload();
    }

    public PreviewViewPayload DiscardPreviewAssignments()
    {
        ExportPreviewController controller = EnsurePreviewController();
        controller.DiscardPendingAssignments();
        RefreshPreviewReadiness();
        return CurrentPreviewPayload();
    }

    private PreviewViewPayload CurrentPreviewPayload()
    {
        ExportPreviewController controller = EnsurePreviewController();
        if (controller.CurrentDisplayState != null)
        {
            return ToViewPayload(controller, controller.CurrentDisplayState);
        }

        if (_currentPreviewView != null)
        {
            return LoadPreviewView(_currentPreviewView.Id.Value);
        }

        ViewPlan? firstView = _previewViews.FirstOrDefault();
        if (firstView == null)
        {
            throw new InvalidOperationException("No preview views are available.");
        }

        return LoadPreviewView(firstView.Id.Value);
    }

    private void RefreshPreviewReadiness()
    {
        ExportPreviewController controller = EnsurePreviewController();
        if (_previewViews.Count == 0)
        {
            return;
        }

        long currentViewId = _currentPreviewView?.Id.Value ?? _previewViews[0].Id.Value;
        int warningCount = 0;
        int unassignedFloorTypeCount = 0;
        List<PreviewViewData> assignmentViews = new();
        foreach (ViewPlan view in _previewViews)
        {
            PreviewDisplayViewState displayState = controller.LoadView(view);
            assignmentViews.Add(displayState.SourceViewData);
            warningCount += controller.GetWarnings().Count;
            unassignedFloorTypeCount += controller.GetUnassignedFloors().Count;
        }

        PreviewViewPayload currentView = LoadPreviewView(currentViewId);
        _previewState = WebPreviewPayloadMapper.BuildInitialState(
            controller,
            _previewViews,
            currentView,
            warningCount,
            unassignedFloorTypeCount,
            WebPreviewPayloadMapper.BuildAssignmentSummary(controller, assignmentViews));
    }

    /// <summary>The view's payload, with the station's overrides of the previewed settings as its last warning, so they show before the export.</summary>
    private PreviewViewPayload ToViewPayload(ExportPreviewController controller, PreviewDisplayViewState displayState)
    {
        PreviewViewPayload payload = WebPreviewPayloadMapper.ToPayload(controller, displayState);
        if (!string.IsNullOrEmpty(_previewStationOverrides))
        {
            payload.Warnings.Add(_previewStationOverrides!);
        }

        return payload;
    }

    private ExportPreviewController EnsurePreviewController()
    {
        return _previewController ?? throw new InvalidOperationException("Preview has not been prepared.");
    }

    /// <summary>
    /// Validates and builds the <see cref="ExportDialogResult"/> on Revit's UI thread before
    /// handing off to <see cref="ExecuteExportWorkAsync"/> so no Revit reads happen off-thread.
    /// </summary>
    public (ExportDialogResult? Request, ExporterRunResponse? Failure) PrepareRunOnRevitThread(ExporterSettingsPayload payload)
    {
        string? validationError = Validate(payload);
        if (validationError != null)
        {
            return (null, new ExporterRunResponse { Success = false, Error = validationError });
        }

        Document? document = _views.FirstOrDefault()?.Document;
        int auditErrors = document == null ? 0 : ModelSnapshotReader.AuditErrors(document).Count;
        if (auditErrors > 0 && !payload.AuditErrorsAccepted)
        {
            return (null, new ExporterRunResponse
            {
                Success = false,
                Error = $"The GIS audit found {auditErrors} error(s) that make the export come out wrong. Fix them on the GIS standard page, or confirm Export anyway.",
            });
        }

        if (_runExportAsyncRequested == null && _runExportRequested == null)
        {
            return (null, new ExporterRunResponse
            {
                Success = false,
                Error = "Export is not available in this window.",
            });
        }

        _currentPayload = ClonePayload(payload);
        ExportDialogResult request = ToResult(_currentPayload);
        _lastOutputDirectory = request.OutputDirectory;
        _saveSettingsRequested?.Invoke(BuildSettings());
        return (request, null);
    }

    public bool IsJapanese => ToSettings(_currentPayload).UiLanguage == UiLanguage.Japanese;

    /// <summary>
    /// Standalone-window run: reserves the job under <see cref="ExporterSettingsPayload.JobId"/>
    /// before any work, then prepares and exports inside it.
    /// </summary>
    public async Task<ExporterRunResponse> RunExportAsync(ExporterSettingsPayload payload)
    {
        FloorPlanExportRunOutcome<ExportResultInitialStateResponse> outcome = await _runCoordinator
            .RunAsync(
                _documentId,
                outputDirectory: null,
                EmitProgress,
                ctx =>
                {
                    (ExportDialogResult? request, ExporterRunResponse? failure) = PrepareRunOnRevitThread(payload);
                    if (failure != null || request == null)
                    {
                        throw new FloorPlanExportRejectedException(failure?.Error ?? "Export could not start.");
                    }

                    return ExecuteExportWorkAsync(request, ctx);
                },
                isJapanese: IsJapanese,
                jobId: payload.JobId)
            .ConfigureAwait(false);
        return CompleteRun(outcome);
    }

    /// <summary>Runs a prepared export inside a reserved floor-plan job.</summary>
    public async Task<FloorPlanExportWorkResult<ExportResultInitialStateResponse>> ExecuteExportWorkAsync(
        ExportDialogResult request,
        FloorPlanExportRunContext ctx)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (ctx is null)
        {
            throw new ArgumentNullException(nameof(ctx));
        }

        ExecutionProgressPayload initial = BuildInitialProgress(request.UiLanguage);
        ctx.ReportProgress(initial);
        string startedAtUtc = initial.StartedAtUtc;

        void HandleProgress(ExportProgressUpdate update)
        {
            if (update is null)
            {
                return;
            }

            int total = Math.Max(1, update.TotalSteps);
            int completed = Math.Max(0, Math.Min(update.CompletedSteps, total));
            ctx.ReportProgress(new ExecutionProgressPayload
            {
                StatusText = string.IsNullOrWhiteSpace(update.StatusText)
                    ? "Exporting..."
                    : update.StatusText,
                CompletedSteps = completed,
                TotalSteps = total,
                IsCancelling = ctx.CancellationToken.IsCancellationRequested,
                StartedAtUtc = startedAtUtc,
            });
        }

        FloorGeoPackageExportResult result;
        if (_runExportAsyncRequested != null)
        {
            result = await _runExportAsyncRequested(
                request,
                HandleProgress,
                ctx.CancellationToken,
                ctx.NotePartialOutput,
                ctx.CommitBaseline).ConfigureAwait(false);
        }
        else
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            result = _runExportRequested!(request, HandleProgress);
            ctx.MarkCommitted();
        }

        if (request.PostExportActions.LaunchQgis)
        {
            LaunchQgisProject(result);
        }

        ExportResultInitialStateResponse payload = WebExportResultPayloadBuilder.Build(
            result,
            request.OutputDirectory,
            request.UiLanguage);
        payload.JobId = ctx.JobId;
        return new FloorPlanExportWorkResult<ExportResultInitialStateResponse>(
            payload,
            warningCount: result.Warnings.Count,
            outputPath: payload.OutputDirectory,
            message: payload.Message);
    }

    /// <summary>
    /// Keeps the finished run as this window's displayed result and turns it into the run reply.
    /// A run that did not succeed replaces an earlier success, so the result page and Open folder
    /// never fall back to an older job.
    /// </summary>
    public ExporterRunResponse CompleteRun(FloorPlanExportRunOutcome<ExportResultInitialStateResponse> outcome)
    {
        if (outcome.Succeeded && outcome.Value != null)
        {
            outcome.Value.JobId = outcome.JobId;
            _lastResultPayload = outcome.Value;
            _lastOutcome = null;
            _jobSummaryStore?.RecordFloorPlanResult(_documentId, outcome.Value);
        }
        else
        {
            _lastResultPayload = null;
            _lastOutcome = outcome;
        }

        return ToRunResponse(outcome);
    }

    public static ExporterRunResponse ToRunResponse(FloorPlanExportRunOutcome<ExportResultInitialStateResponse> outcome)
    {
        if (outcome.Succeeded && outcome.Value != null)
        {
            return new ExporterRunResponse
            {
                Success = true,
                OutputDirectory = outcome.Value.OutputDirectory,
                JobId = outcome.JobId,
                Result = outcome.Value,
            };
        }

        return new ExporterRunResponse
        {
            Success = false,
            Cancelled = outcome.Cancelled,
            PartialOutput = outcome.HasPartialOutput,
            OutputDirectory = outcome.OutputPath,
            JobId = outcome.JobId,
            Error = outcome.ErrorMessage,
        };
    }

    public ExecutionProgressInitialStateResponse BuildProgressInitialState()
    {
        UiLanguage language = ToSettings(_currentPayload).UiLanguage;
        return new ExecutionProgressInitialStateResponse
        {
            Language = language == UiLanguage.Japanese ? "japanese" : "english",
            Progress = _latestProgress,
        };
    }

    /// <summary>Opens the export's QGIS project in the program Windows opens .qgs files with.</summary>
    private static void LaunchQgisProject(FloorGeoPackageExportResult result)
    {
        string? projectPath = result.QgisProjectPath;
        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(projectPath))
        {
            result.AddWarning("Launch QGIS needs a QGIS project: turn on Generate QGIS artifacts.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = projectPath,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            result.AddWarning($"QGIS could not be launched: {ex.Message}");
        }
    }

    public ExportResultInitialStateResponse BuildResultInitialState()
    {
        string language = IsJapanese ? "japanese" : "english";
        if (_jobSummaryStore != null)
        {
            ExportResultInitialStateResponse? recovered = _jobSummaryStore.TryGetLatestFloorPlanResult(_documentId);
            if (recovered != null)
            {
                return recovered;
            }

            HostJobSummary? latestSummary = _jobSummaryStore.TryGetLatestForDocument(
                _documentId,
                FloorPlanExportRunCoordinator.FloorPlanJobType);
            if (latestSummary != null)
            {
                string outputDirectory = latestSummary.OutputPath ?? string.Empty;
                return new ExportResultInitialStateResponse
                {
                    JobId = latestSummary.JobId,
                    Language = language,
                    Title = latestSummary.Outcome switch
                    {
                        HostJobOutcome.Cancelled => "Export Cancelled",
                        HostJobOutcome.Failed => "Export Failed",
                        _ => "Export Results",
                    },
                    Message = latestSummary.Message ?? $"Last job ({latestSummary.JobType}) ended with status: {latestSummary.Outcome}.",
                    OutputDirectory = outputDirectory,
                    CanOpenOutputDirectory = !string.IsNullOrWhiteSpace(outputDirectory) && Directory.Exists(outputDirectory),
                    Summary = new ExportResultSummaryPayload
                    {
                        WarningCount = latestSummary.WarningCount,
                    },
                };
            }
        }
        else if (_lastResultPayload != null)
        {
            return _lastResultPayload;
        }

        return new ExportResultInitialStateResponse
        {
            Language = language,
            Title = "Export Results",
            Message = "No export has completed in this window.",
            OutputDirectory = _lastOutputDirectory,
            CanOpenOutputDirectory = false,
        };
    }

    /// <summary>
    /// Opens the folder of the job the page shows: <paramref name="jobId"/> when given, otherwise
    /// the latest floor-plan job of this document. A cancelled or failed job opens its partial output.
    /// </summary>
    public ExecutionActionResponse OpenOutputDirectory(string? jobId)
    {
        UiLanguage language = ToSettings(_currentPayload).UiLanguage;
        string? outputDirectory = _jobSummaryStore != null
            ? _jobSummaryStore.TryGetFloorPlanOutputPath(_documentId, jobId)
            : ResolveLocalOutputDirectory(jobId);

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return new ExecutionActionResponse
            {
                Success = false,
                Error = UiLanguageText.Select(
                    language,
                    "This export has no output folder to open.",
                    "このエクスポートには開ける出力フォルダーがありません。"),
            };
        }

        return WebExportResultPayloadBuilder.OpenOutputDirectory(outputDirectory!, language);
    }

    private string? ResolveLocalOutputDirectory(string? jobId)
    {
        bool any = string.IsNullOrWhiteSpace(jobId);
        if (_lastResultPayload != null && (any || string.Equals(_lastResultPayload.JobId, jobId, StringComparison.Ordinal)))
        {
            return _lastResultPayload.OutputDirectory;
        }

        if (_lastOutcome != null && (any || string.Equals(_lastOutcome.JobId, jobId, StringComparison.Ordinal)))
        {
            return _lastOutcome.OutputPath;
        }

        return null;
    }

    /// <summary>Publishes run progress from the coordinator to the page.</summary>
    public void EmitProgress(ExecutionProgressPayload progress) => SetAndEmitProgress(progress);

    private void SetAndEmitProgress(ExecutionProgressPayload progress)
    {
        if (progress is null)
        {
            return;
        }

        _latestProgress = progress;
        SendProgressEvent(progress);
    }

    private void SendProgressEvent(ExecutionProgressPayload progress)
    {
        void Send()
        {
            try
            {
                _bridge.SendEvent("floorplan.execution.progress.updated", progress);
            }
            catch
            {
                // Keep WebView2 delivery failures from surfacing as unhandled Revit exceptions.
            }
        }

        if (_uiSyncContext != null && SynchronizationContext.Current != _uiSyncContext)
        {
            _uiSyncContext.Post(_ => Send(), null);
            return;
        }

        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke((Action)Send);
            return;
        }

        Send();
    }

    private static ExecutionProgressPayload BuildInitialProgress(UiLanguage language)
    {
        return new ExecutionProgressPayload
        {
            StatusText = UiLanguageText.Select(language, "Preparing export...", "出力を準備中..."),
            CompletedSteps = 0,
            TotalSteps = 1,
            StartedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    private List<ViewPlan> ResolveSelectedViews(IEnumerable<long>? selectedViewIds)
    {
        HashSet<long> selectedIds = new(selectedViewIds ?? Array.Empty<long>());
        return _views
            .Where(view => selectedIds.Contains(view.Id.Value))
            .ToList();
    }

    public ExporterInitialStateResponse SaveProfile(ExporterSaveProfileRequest request)
    {
        string name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new InvalidOperationException("Profile name is required.");
        }

        ExportProfileScope scope = FromScopeString(request.Scope);
        ExportDialogSettings settings = ToSettings(request.Settings);
        scope = _saveProfileRequested?.Invoke(scope, name, settings) ?? scope;
        _rulesSaved = scope == ExportProfileScope.Project;

        ExportProfile profile = ExportProfile.FromSettings(name, scope, settings);
        int existingIndex = _profiles.FindIndex(candidate =>
            candidate.Scope == scope &&
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            _profiles[existingIndex] = profile;
        }
        else
        {
            _profiles.Add(profile);
        }

        _currentPayload = ClonePayload(request.Settings);
        _currentPayload.SelectedProfileName = name;
        return BuildInitialState(_currentPayload);
    }

    public ExporterInitialStateResponse DeleteProfile(ExporterDeleteProfileRequest request)
    {
        ExportProfileScope scope = FromScopeString(request.Scope);
        string name = request.Name?.Trim() ?? string.Empty;
        ExportProfile? profile = _profiles.FirstOrDefault(candidate =>
            candidate.Scope == scope &&
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (profile != null)
        {
            _deleteProfileRequested?.Invoke(profile);
            _rulesSaved = profile.Scope == ExportProfileScope.Project;
            _profiles.Remove(profile);
        }

        _currentPayload.SelectedProfileName = null;
        return BuildInitialState(_currentPayload);
    }

    /// <summary>Requests cancellation of the active export with this job id. Never touches preview edits.</summary>
    public bool Cancel(string? jobId) => _runCoordinator.CancelJob(jobId);

    /// <summary>
    /// Drops unsaved preview assignments when the page closes. Does nothing while an export runs,
    /// because that export reads the assignments.
    /// </summary>
    public void DiscardPreviewOnClose()
    {
        if (_runCoordinator.HasActiveRun)
        {
            return;
        }

        _previewController?.DiscardPendingChangesOnClose();
    }

    private string? Validate(ExporterSettingsPayload payload)
    {
        if (payload.SelectedViewIds == null || payload.SelectedViewIds.Count == 0)
        {
            return "Select at least one view.";
        }

        if (string.IsNullOrWhiteSpace(payload.OutputDirectory))
        {
            return "Select an output folder.";
        }

        if (ToFeatureTypes(payload) == ExportFeatureType.None)
        {
            return "Select at least one feature type.";
        }

        if (payload.TargetEpsg <= 0)
        {
            return "Enter a valid EPSG code.";
        }

        if (payload.CoordinateMode == "convert" && _coordinateInfo?.CanConvert != true)
        {
            return "Conversion requires a recognizable shared/site coordinate system in the current Revit model.";
        }

        return null;
    }

    private static ExportFeatureType ToFeatureTypes(ExporterSettingsPayload payload)
    {
        ExportFeatureType result = ExportFeatureType.None;
        if (payload.Unit) result |= ExportFeatureType.Unit;
        if (payload.Detail) result |= ExportFeatureType.Detail;
        if (payload.Opening) result |= ExportFeatureType.Opening;
        if (payload.Level) result |= ExportFeatureType.Level;
        if (payload.Fixture) result |= ExportFeatureType.Fixture;
        return result;
    }

    private string BuildCoordinateStatus()
    {
        if (_coordinateInfo == null)
        {
            return WithRulesSavedStatus("No coordinate information");
        }

        string status = _coordinateInfo.CanConvert
            ? $"Source EPSG:{_coordinateInfo.ResolvedSourceEpsg?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"
            : "Shared coordinates";

        // Fold the friendly coordinate-system name into the one-line status; the verbose
        // WKT/XML definition is surfaced separately via BuildCoordinateDetail().
        return WithRulesSavedStatus(string.IsNullOrWhiteSpace(_coordinateInfo.SiteCoordinateSystemId)
            ? status
            : $"{status} · {_coordinateInfo.SiteCoordinateSystemId}");
    }

    private string WithRulesSavedStatus(string status)
    {
        string? saved = _rulesSaved ? _rulesSavedStatus?.Invoke() : null;
        string? overrides = _stationOverrides?.Invoke(ToResult(_currentPayload));
        return string.Join(" · ", new[] { status, saved, overrides }.Where(part => !string.IsNullOrEmpty(part)));
    }

    private string BuildCoordinateDetail()
    {
        // Only the raw coordinate-system definition (WKT/XML); the UI shows it collapsed.
        return _coordinateInfo?.SiteCoordinateSystemDefinition ?? string.Empty;
    }

    private static ExporterSettingsPayload ClonePayload(ExporterSettingsPayload payload)
    {
        return new ExporterSettingsPayload
        {
            OutputDirectory = payload.OutputDirectory,
            TargetEpsg = payload.TargetEpsg > 0
                ? JapanPlaneRectangular.NormalizeEpsg(payload.TargetEpsg)
                : payload.TargetEpsg,
            CoordinateMode = payload.CoordinateMode,
            OutputFormat = payload.OutputFormat,
            OutputNamePrefix = payload.OutputNamePrefix ?? string.Empty,
            IncrementalExportMode = payload.IncrementalExportMode,
            PackagingMode = payload.PackagingMode,
            SelectedViewIds = payload.SelectedViewIds?.ToList() ?? new List<long>(),
            SelectedLinkIds = payload.SelectedLinkIds?.ToList() ?? new List<long>(),
            IncludeLinkedModels = payload.IncludeLinkedModels,
            Unit = payload.Unit,
            Detail = payload.Detail,
            Opening = payload.Opening,
            Level = payload.Level,
            Fixture = payload.Fixture,
            GenerateDiagnosticsReport = payload.GenerateDiagnosticsReport,
            GeneratePackageOutput = payload.GeneratePackageOutput,
            IncludePackageLegend = payload.IncludePackageLegend,
            ValidateAfterWrite = payload.ValidateAfterWrite,
            GenerateQgisArtifacts = payload.GenerateQgisArtifacts,
            OpenOutputFolder = payload.OpenOutputFolder,
            LaunchQgis = payload.LaunchQgis,
            UnitGeometrySource = payload.UnitGeometrySource,
            UnitAttributeSource = payload.UnitAttributeSource,
            RoomCategoryParameterName = payload.RoomCategoryParameterName,
            ActiveSchemaProfileName = payload.ActiveSchemaProfileName,
            ActiveValidationPolicyProfileName = payload.ActiveValidationPolicyProfileName,
            SimplifyStairUnits = payload.SimplifyStairUnits,
            SimplifyEscalatorUnits = payload.SimplifyEscalatorUnits,
            UnitCategories = payload.UnitCategories?.ToList() ?? new List<string>(),
            Use3DSectionBoxExport = payload.Use3DSectionBoxExport,
            SectionBoxAboveFloorMeters = payload.SectionBoxAboveFloorMeters,
            SectionBoxBelowFloorMeters = payload.SectionBoxBelowFloorMeters,
            Keep3DTempViewsForDebug = payload.Keep3DTempViewsForDebug,
            SelectedProfileName = payload.SelectedProfileName,
        };
    }

    private static string ToScopeString(ExportProfileScope scope)
    {
        return scope == ExportProfileScope.Project ? "project" : "global";
    }

    private static ExportProfileScope FromScopeString(string? scope)
    {
        return string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
            ? ExportProfileScope.Project
            : ExportProfileScope.Global;
    }

    private static ExportProfile CloneProfile(ExportProfile profile)
    {
        return ExportProfile.FromSettings(profile.Name, profile.Scope, profile.ToSettings());
    }

    private sealed class GetInitialStateHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public GetInitialStateHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.getInitialState";

        public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(_dialog.BuildInitialState());
    }

    private sealed class PreparePreviewHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreparePreviewHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preparePreview";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.PreparePreview(PayloadReader.Read<ExporterSettingsPayload>(payload)));
    }

    private sealed class PreviewGetInitialStateHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewGetInitialStateHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.getInitialState";

        public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(_dialog.GetPreviewInitialState());
    }

    private sealed class PreviewLoadViewHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewLoadViewHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.loadView";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.LoadPreviewView(PayloadReader.Read<PreviewLoadViewRequest>(payload).ViewId));
    }

    private sealed class PreviewAssignCategoryHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewAssignCategoryHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.assignCategory";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.AssignPreviewCategory(PayloadReader.Read<PreviewAssignmentRequest>(payload)));
    }

    private sealed class PreviewClearAssignmentHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewClearAssignmentHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.clearAssignment";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.ClearPreviewAssignment(PayloadReader.Read<PreviewClearAssignmentRequest>(payload)));
    }

    private sealed class PreviewSaveAssignmentsHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewSaveAssignmentsHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.saveAssignments";

        public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(_dialog.SavePreviewAssignments());
    }

    private sealed class PreviewDiscardAssignmentsHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewDiscardAssignmentsHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.discardAssignments";

        public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(_dialog.DiscardPreviewAssignments());
    }

    private sealed class PreviewDiscardOnCloseHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public PreviewDiscardOnCloseHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.preview.discardOnClose";

        public Task<object?> HandleAsync(object? payload)
        {
            _dialog.DiscardPreviewOnClose();
            return Task.FromResult<object?>(null);
        }
    }

    private sealed class RunExportHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public RunExportHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.run";

        public async Task<object?> HandleAsync(object? payload) =>
            await _dialog.RunExportAsync(PayloadReader.Read<ExporterSettingsPayload>(payload)).ConfigureAwait(false);
    }

    private sealed class ProgressInitialStateHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public ProgressInitialStateHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.execution.progress.getInitialState";

        public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(_dialog.BuildProgressInitialState());
    }

    private sealed class ResultInitialStateHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public ResultInitialStateHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.execution.result.getInitialState";

        public Task<object?> HandleAsync(object? payload) => Task.FromResult<object?>(_dialog.BuildResultInitialState());
    }

    private sealed class OpenOutputFolderHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public OpenOutputFolderHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.execution.result.openOutputFolder";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.OpenOutputDirectory(PayloadReader.Read<ExecutionOpenOutputFolderRequest>(payload).JobId));
    }

    private sealed class SaveProfileHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public SaveProfileHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.saveProfile";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.SaveProfile(PayloadReader.Read<ExporterSaveProfileRequest>(payload)));
    }

    private sealed class DeleteProfileHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public DeleteProfileHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.deleteProfile";

        public Task<object?> HandleAsync(object? payload) =>
            Task.FromResult<object?>(_dialog.DeleteProfile(PayloadReader.Read<ExporterDeleteProfileRequest>(payload)));
    }

    private sealed class CancelHandler : IRpcHandler
    {
        private readonly FloorPlanExportSession _dialog;

        public CancelHandler(FloorPlanExportSession dialog) => _dialog = dialog;

        public string Method => "floorplan.cancel";

        public Task<object?> HandleAsync(object? payload)
        {
            FloorPlanCancelRequest request = PayloadReader.Read<FloorPlanCancelRequest>(payload);
            _dialog.Cancel(request.JobId);
            return Task.FromResult<object?>(null);
        }
    }

    private static class PayloadReader
    {
        public static T Read<T>(object? payload) where T : new()
        {
            if (payload is Newtonsoft.Json.Linq.JObject jobj)
            {
                return jobj.ToObject<T>() ?? new T();
            }

            if (payload == null)
            {
                return new T();
            }

            string json = Newtonsoft.Json.JsonConvert.SerializeObject(payload);
            return Newtonsoft.Json.JsonConvert.DeserializeObject<T>(json) ?? new T();
        }
    }
}
