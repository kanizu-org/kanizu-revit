using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.CesiumHandoff;
using RevitGeoSuite.Core.Coordinates;
using RevitGeoSuite.Core.ProjectMetadata;
using RevitGeoSuite.FloorPlanExport.Commands;
using RevitGeoSuite.FloorPlanExport.Core;
using RevitGeoSuite.FloorPlanExport.Core.GisTools;
using RevitGeoSuite.FloorPlanExport.Core.Models;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Export;
using RevitGeoSuite.FloorPlanExport.UI;
using RevitGeoSuite.Georeference;
using RevitGeoSuite.RevitInterop;
using RevitGeoSuite.RevitInterop.GeoPlacement;
using RevitGeoSuite.RevitInterop.Storage;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Tiles3DExport;
using RevitGeoSuite.Shell.Standards;
using RevitGeoSuite.Verticals.Handover;

namespace RevitGeoSuite.Shell.Handlers;

internal sealed class GisStepResult
{
    public string ProjectKey = string.Empty;
    public string BuildingName = string.Empty;
    public string SourceModel = string.Empty;
    public string CoordinateMode = string.Empty;
    public int GisEpsg;
    public List<string> ArtifactPaths = new();
    public List<CesiumPackageLevelMapEntry> LevelMap = new();
    public FloorGeoPackageExportResult ExportResult = new();
    public CesiumPackageGisRules? Rules;

    /// <summary>The link instances whose elements the GIS export took, so the room index can take the same.</summary>
    public List<long> LinkInstanceIds = new();
}

internal static class CesiumExportSupport
{
    public static T ReadPayload<T>(object? payload) where T : new()
    {
        if (payload is JObject jObject)
        {
            return jObject.ToObject<T>() ?? new T();
        }

        if (payload is null)
        {
            return new T();
        }

        return JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(payload)) ?? new T();
    }

    /// <summary>The model's floor plan profile by name; throws when it has none by that name.</summary>
    public static ExportProfile FindProfile(Document document, string profileName)
    {
        string projectKey = DocumentProjectKeyBuilder.Create(document);
        IReadOnlyList<ExportProfile> profiles = new ExportProfileStore(rules: GisRulesSourceFactory.For(document)).LoadWithDiagnostics(projectKey).Value;
        return profiles.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, profileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                string.Format(UiLocalizer.Instance.Get("Export.Error.NoSuchProfile"), profileName));
    }

    /// <summary>
    /// Runs the floor plan export of profile <paramref name="profileName"/> into
    /// <paramref name="gisDirectory"/> as one GeoPackage per building, for a station package.
    /// <paramref name="baselineName"/> keeps this caller's change baseline apart from the others'.
    /// Each floor drawn in several pieces keeps the part numbers the model's newest version in
    /// <paramref name="stationFolder"/> gave its pieces.
    /// </summary>
    public static GisStepResult RunGisExport(
        Document document,
        string profileName,
        string gisDirectory,
        string baselineName,
        string? stationFolder,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        string projectKey = DocumentProjectKeyBuilder.Create(document);
        ExportProfile profile = FindProfile(document, profileName);

        ModelCoordinateInfo coordinateInfo = new ModelCoordinateInfoReader().Read(document);
        ExportDialogSettings settings = profile.ToSettings();
        // The links as the export resolves them, read before it runs: it records its links in
        // gis-model.json. Its own warning for a listed link that is gone is enough.
        LinkExportOptions links = GisModelSettings.ApplyRecordedLinks(document, settings.LinkExportOptions, new List<string>());
        string? modelId = new GeoProjectInfoStorage().Load(new RevitDocumentHandle(document))?.ModelId;
        FloorPartHistory floorParts = FloorPartHistory.ReadLatest(stationFolder, modelId, warnings);
        var exporter = new FloorPlanHeadlessExporter(document, uiDocument: null);
        FloorGeoPackageExportResult result = exporter.Export(
            profile,
            coordinateInfo,
            outputDirectoryOverride: gisDirectory,
            packagingModeOverride: PackagingMode.PerBuildingGeoPackage,
            outputFormatOverride: ExportFormat.GeoPackage,
            progressCallback: null,
            cancellationToken: cancellationToken,
            baselineKeyOverride: $"{projectKey}__{profile.Name}__{baselineName}",
            persistBaseline: false,
            stageVerticalCirculationForPackage: true,
            floorPartHistory: floorParts);
        warnings.AddRange(result.Warnings);

        return new GisStepResult
        {
            ProjectKey = projectKey,
            BuildingName = DocumentProjectKeyBuilder.CreateDisplayName(document),
            SourceModel = Path.GetFileName(document.PathName ?? string.Empty),
            // What the export wrote, not the profile's target: a shared-coordinates export writes the
            // model's shared CRS, and a station profile may change both. Every GeoPackage layer must
            // say the same, or the package is refused before anything is published.
            CoordinateMode = result.CoordinateMode == CoordinateExportMode.ConvertToTargetCrs
                ? "ConvertToTargetCrs"
                : "SharedCoordinates",
            GisEpsg = GisPackageCrs.Verify(gisDirectory, result.OutputEpsg),
            ArtifactPaths = result.ArtifactResults.Select(artifact => artifact.OutputFilePath).ToList(),
            LevelMap = CesiumExportSupport.BuildLevelMap(document),
            ExportResult = result,
            Rules = result.GisRules == null
                ? null
                : new CesiumPackageGisRules { Source = result.GisRules.Source, Profile = result.GisRules.Profile, Hash = result.GisRules.Hash },
            LinkInstanceIds = links.IncludeLinkedModels
                ? links.SelectedLinkInstanceIds.Distinct().ToList()
                : new List<long>(),
        };
    }

    /// <summary>
    /// Pairs each host-document level's persisted GIS <c>level_id</c> (written by the floor-plan
    /// export) with the 3D Tiles level key (slug of the level name). Levels without a persisted id
    /// are skipped — they exported no GIS features.
    /// </summary>
    public static List<CesiumPackageLevelMapEntry> BuildLevelMap(Document document)
    {
        var entries = new List<CesiumPackageLevelMapEntry>();
        IList<Element> levels = new FilteredElementCollector(document)
            .OfClass(typeof(Level))
            .ToElements();
        foreach (Element element in levels)
        {
            if (element is not Level level)
            {
                continue;
            }

            string? gisLevelId = SharedParameterManager.ReadLevelId(level);
            if (string.IsNullOrWhiteSpace(gisLevelId))
            {
                continue;
            }

            entries.Add(new CesiumPackageLevelMapEntry
            {
                GisLevelId = gisLevelId!.Trim(),
                TilesLevelKey = Tiles3DLevelMetadata.BuildLevelKey(level.Name),
                Name = level.Name ?? string.Empty,
            });
        }

        return entries;
    }
}

/// <summary>
/// <c>cesium.export.getState</c> — saved floor-plan profiles, viewer settings, and the
/// first-run flag for the combined "Export to Cesium" card.
/// </summary>
public sealed class CesiumExportStateHandler : IRpcHandler
{
    public string Method => "cesium.export.getState";

    public Task<object?> HandleAsync(object? payload)
    {
        return RevitContext.Instance.InvokeWithDocumentAsync<object?>(document =>
        {
            string projectKey = DocumentProjectKeyBuilder.Create(document);
            IReadOnlyList<ExportProfile> profiles = new ExportProfileStore(rules: GisRulesSourceFactory.For(document)).LoadWithDiagnostics(projectKey).Value;
            CesiumViewerSettings viewerSettings = new CesiumViewerSettingsStore().Load();
            Tiles3DExportState? tilesState = new Tiles3DExportStateService().Load(new RevitDocumentHandle(document));

            return new CesiumExportStateResponse
            {
                FloorPlanProfiles = profiles.Select(profile => profile.Name).ToArray(),
                LastOutputFolder = profiles.FirstOrDefault()?.OutputDirectory ?? string.Empty,
                ViewerUrl = viewerSettings.ViewerUrl,
                HasToken = !string.IsNullOrEmpty(viewerSettings.Token),
                FirstRun = profiles.Count == 0,
                LastHeightDatum = CurrentAnswer(HeightDatumFrameReader.Evaluate(document)),
                LastKeepVersions = tilesState?.LastKeepVersions ?? false,
                DocumentKey = projectKey,
            };
        });
    }

    // The project's answer while it still applies to the current frame. A stale or missing one reads as
    // unknown, so an older dialog asks again; whatever it then sends cannot promote the export.
    private static string CurrentAnswer(HeightDatumStatus status) =>
        status.Answer is not null && !status.Stale ? status.Answer : CesiumHeightDatums.Unknown;
}

/// <summary>
/// <c>cesium.export.run</c> — background job that runs the 3D Tiles export into
/// <c>&lt;outputFolder&gt;/tiles/</c>, the floor-plan GIS export into <c>&lt;outputFolder&gt;/gis/</c>,
/// writes <c>cesium-package.json</c>, and optionally pushes the package to the viewer.
/// Only the two export steps touch the Revit API; manifest assembly and the HTTP push run
/// on the job thread (WebView2 shares Revit's UI thread, so nothing heavy may run there).
/// </summary>
public sealed class CesiumExportRunHandler : IRpcHandler
{
    public const string BusyCode = "CESIUM_EXPORT_BUSY";

    // One Cesium export at a time: a second start from a reopened Export page must not run beside the first.
    // The job manager frees the slot when the job ends, also when it is cancelled before it runs.
    private static readonly ExclusiveJobSlot Slot = new();
    private readonly JobManager jobs;

    public CesiumExportRunHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "cesium.export.run";

    public Task<object?> HandleAsync(object? payload)
    {
        CesiumExportRunRequest request = CesiumExportSupport.ReadPayload<CesiumExportRunRequest>(payload);
        if (string.IsNullOrWhiteSpace(request.OutputFolder))
        {
            throw new InvalidOperationException("Output folder is required.");
        }

        if (string.IsNullOrWhiteSpace(request.FloorPlanProfileName))
        {
            throw new InvalidOperationException("Floor plan profile is required.");
        }

        string expectedDocumentKey = request.DocumentKey?.Trim() ?? string.Empty;
        // The page saves the viewer settings just before it starts the export, so the push goes where they say now.
        CesiumViewerSettings? viewerSettings = request.Push ? new CesiumViewerSettingsStore().Load() : null;

        string? jobId = jobs.StartExclusive(
            Slot,
            new JobStartOptions
            {
                JobType = "cesium.export",
                SummarizeResult = result => result is CesiumExportRunResponse resp
                    ? new JobResultSummaryInfo
                    {
                        WarningCount = resp.Warnings?.Length ?? 0,
                        OutputPath = resp.PackageRoot,
                    }
                    : new JobResultSummaryInfo(),
            },
            async jobContext =>
            {
                CancellationToken ct = jobContext.CancellationToken;
                IProgress<JobProgress> progress = jobContext.Progress;
                var builder = new CesiumPackageLayoutBuilder();
                if (!request.KeepVersions)
                {
                    // P1-4: Fail fast before running expensive exports if the destination has unowned tiles/ or gis/.
                    builder.ValidatePublishDestination(request.OutputFolder);
                }

                CesiumPackageLayout stagingLayout = request.KeepVersions
                    ? CesiumStationFolder.CreateStagingLayout(request.OutputFolder)
                    : builder.CreateStagingLayout(request.OutputFolder);
                CesiumPackageLayout layout = stagingLayout;
                try
                {
                    var warnings = new List<string>();
                    Document? bound = null;

                    progress.Report(new JobProgress { Phase = "tiles", Percent = 5, Message = "Exporting 3D Tiles…" });
                    ct.ThrowIfCancellationRequested();

                    Tiles3DStepResult tiles = await RevitContext.Instance
                        .InvokeWithDocumentAsync(document =>
                        {
                            RequireDocument(document, expectedDocumentKey, bound);
                            bound = document;
                            jobContext.BindDocument(DocumentIdentity.Create(document));
                            return RunTilesExport(document, request, layout, warnings);
                        }, ct)
                        .ConfigureAwait(false);

                    progress.Report(new JobProgress { Phase = "gis", Percent = 45, Message = "Exporting floor plans…" });
                    ct.ThrowIfCancellationRequested();

                    GisStepResult gis = await RevitContext.Instance
                        .InvokeWithDocumentAsync(document =>
                        {
                            RequireDocument(document, expectedDocumentKey, bound);
                            return RunGisExport(document, request, layout, warnings, ct);
                        }, ct)
                        .ConfigureAwait(false);

            progress.Report(new JobProgress { Phase = "manifest", Percent = 85, Message = "Writing package manifest…" });

                // The height answer comes from the project, never from the request: T.P. only when the answer was
                // a confirmed T.P. for the same frame at preparation and at this last check before publishing.
                HeightDatumStatus atPublish = await RevitContext.Instance
                    .InvokeWithDocumentAsync(document =>
                    {
                        RequireDocument(document, expectedDocumentKey, bound);
                        return HeightDatumFrameReader.Evaluate(document);
                    }, ct)
                    .ConfigureAwait(false);
                string heightDatum = HeightDatumExport.Resolve(tiles.HeightDatum, atPublish, request.HeightDatum);
                if (HeightDatumExport.ClaimNotPublished(heightDatum, atPublish, request.HeightDatum))
                {
                    warnings.Add(UiLocalizer.Instance.Get("HeightDatum.Warning.NotVerified"));
                }

                var packageInputs = new CesiumPackageBuildInputs
                {
                BuildingId = CesiumBuildingIdentity.CreateId(gis.ProjectKey, gis.BuildingName),
                BuildingName = gis.BuildingName,
                SourceModel = gis.SourceModel,
                DocumentKey = gis.ProjectKey,
                GeneratorVersion = typeof(CesiumExportRunHandler).Assembly.GetName().Version?.ToString() ?? string.Empty,
                ProjectEpsg = tiles.ProjectEpsg,
                CoordinateMode = gis.CoordinateMode,
                GisEpsg = gis.GisEpsg,
                AnchorLat = tiles.AnchorLat,
                AnchorLon = tiles.AnchorLon,
                AnchorElevationMeters = tiles.AnchorElevationMeters,
                GeoidOffsetMeters = tiles.GeoidOffsetMeters,
                GeoidModel = tiles.GeoidModel,
                HeightDatum = heightDatum,
                AnchorEasting = tiles.AnchorEasting,
                AnchorNorthing = tiles.AnchorNorthing,
                VerticalDatumEpsg = tiles.VerticalDatumEpsg,
                NorthReference = tiles.NorthReference,
                CombinedScaleFactor = tiles.CombinedScaleFactor,
                MeridianConvergenceRad = tiles.MeridianConvergenceRad,
                ControlPointEastingM = tiles.ControlPointEastingM,
                ControlPointNorthingM = tiles.ControlPointNorthingM,
                ModelId = tiles.ModelId,
                ModelRole = tiles.ModelRole,
                LevelMap = gis.LevelMap,
                GisLayers = new List<string> { "unit", "detail", "opening", "fixture", "level" },
                GisRules = gis.Rules,
                GisDiagnosticsPath = gis.ExportResult.DiagnosticsReportPath,
                GisGeneratedFilePaths = gis.ExportResult.QgisArtifactPaths.ToList(),
                Export = tiles.Export,
                };

                // Holding the destination's publication lock, the vertical-circulation handover continues this
                // model's sequence there (the station folder's versions, or the package it replaces), and the
                // package is published and committed.
                string stagedRoot = layout.RootDirectory;
                layout = CesiumVerticalCirculationV2.PublishPackage(
                    request.KeepVersions
                        ? CesiumVerticalCirculationDestination.StationFolder(request.OutputFolder)
                        : CesiumVerticalCirculationDestination.InPlace(request.OutputFolder),
                    builder,
                    layout,
                    packageInputs,
                    gis.ExportResult.VerticalCirculationSidecarPath,
                    VerticalHandoverV2Lineage.Resequence,
                    warnings,
                    jobContext.MarkCommitted,
                    ct,
                    out _);
                if (request.KeepVersions)
                {
                    GisStandardNotifier.Instance.NoteExportPublished();
                }
                tiles.TilesetPath = RebasePackagePath(tiles.TilesetPath, stagedRoot, layout.RootDirectory);
                gis.ArtifactPaths = gis.ArtifactPaths
                    .Select(path => RebasePackagePath(path, stagedRoot, layout.RootDirectory))
                    .ToList();
                tiles.State.LastExportPath = layout.TilesDirectory;
                await RevitContext.Instance
                    .InvokeWithDocumentAsync(document => PersistTilesState(document, tiles.State, expectedDocumentKey, bound, warnings))
                    .ConfigureAwait(false);
                gis.ExportResult.CommitPendingBaseline(stagedRoot, layout.RootDirectory);

            bool pushed = false;
            string pushMessage = string.Empty;
            if (viewerSettings is not null)
            {
                progress.Report(new JobProgress { Phase = "push", Percent = 90, Message = "Pushing to Cesium viewer…" });
                using var pushClient = new CesiumViewerPushClient();
                CesiumViewerPushResult pushResult = await pushClient.PushAsync(
                    new CesiumViewerPushRequest
                    {
                        ViewerUrl = viewerSettings.ViewerUrl,
                        PackageRoot = layout.RootDirectory,
                        Token = viewerSettings.Token,
                    },
                    ct).ConfigureAwait(false);
                pushed = pushResult.Status == CesiumViewerPushStatus.Success;
                pushMessage = pushResult.Message;
                if (!pushed)
                {
                    warnings.Add(pushResult.Message);
                }
            }

            progress.Report(new JobProgress { Phase = "completed", Percent = 100, Message = "Export complete" });

                return (object?)new CesiumExportRunResponse
                {
                    PackageRoot = layout.RootDirectory,
                    ManifestPath = layout.ManifestPath,
                    TilesetPath = tiles.TilesetPath,
                    GisArtifacts = gis.ArtifactPaths.ToArray(),
                    Pushed = pushed,
                    PushMessage = pushMessage,
                    Summary = $"Package written to {layout.RootDirectory}",
                    Warnings = warnings.ToArray(),
                };
            }
            finally
            {
                builder.DeleteStagingLayout(stagingLayout);
            }
        });
        if (jobId == null)
        {
            throw new RpcFailureException(BusyCode, UiLocalizer.Instance.Get("Export.Cesium.Error.Busy"));
        }

        return Task.FromResult<object?>(new JobStarted { JobId = jobId });
    }

    private static string RebasePackagePath(string path, string sourceRoot, string destinationRoot)
    {
        string relative = Path.GetFullPath(path).Substring(
            Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length)
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.Combine(destinationRoot, relative);
    }

    private sealed class Tiles3DStepResult
    {
        public string TilesetPath = string.Empty;
        public int ProjectEpsg;
        public double AnchorLat;
        public double AnchorLon;
        public double AnchorElevationMeters;
        public double? GeoidOffsetMeters;
        public string GeoidModel = string.Empty;
        public double AnchorEasting;
        public double AnchorNorthing;
        public int? VerticalDatumEpsg;
        public string? NorthReference;
        public double? CombinedScaleFactor;
        public double? MeridianConvergenceRad;
        public double? ControlPointEastingM;
        public double? ControlPointNorthingM;
        public string? ModelId;
        public string? ModelRole;
        public Tiles3DExportState State = new();
        public CesiumPackageExport? Export;
        public HeightDatumStatus HeightDatum = HeightDatumStatus.Evaluate(null, null);
    }

    private static Tiles3DStepResult RunTilesExport(
        Document document,
        CesiumExportRunRequest request,
        CesiumPackageLayout layout,
        List<string> warnings)
    {
        var (handle, currentState, info) = ExportHandlerSupport.ReadContext(document);
        var (coordinator, reference, scopeSelection) = Tiles3DExportSupport.Resolve(
            document, handle, currentState, info, request.Scope, request.SelectedViewUniqueId);
        // Checked again at the final callback before publishing.
        HeightDatumStatus heightDatum = Tiles3DExportSupport.HeightDatumFor(document, reference);
        Tiles3DExportSupport.ApplySelectedLinks(scopeSelection, document, request.SelectedLinkUniqueIds);

        Tiles3DLevelOfDetail lod = (request.Lod ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "1" or "coarse" => Tiles3DLevelOfDetail.Coarse,
            "2" or "medium" => Tiles3DLevelOfDetail.Medium,
            _ => Tiles3DLevelOfDetail.Fine,
        };

        Tiles3DExportPreparationResult prep = coordinator.Prepare(
            handle, reference, scopeSelection, lod, request.PreciseCrs, request.GeoidOffset);
        Tiles3DExportState? existingState = new Tiles3DExportStateService().Load(handle);
        Tiles3DExportResult exportResult = coordinator.Export(
            handle,
            prep.Package,
            layout.TilesDirectory,
            Tiles3DExportSupport.ReferenceSource,
            scopeSelection,
            existingState,
            persistState: false);

        warnings.AddRange(Tiles3DExportSupport.ScopeWarnings(request.Scope));
        warnings.AddRange(prep.Warnings);
        exportResult.UpdatedState.LastKeepVersions = request.KeepVersions;
        string? modelId = new ModelIdentityService().GetOrCreate(document, warnings);

        Tiles3DExportReferenceContext context = prep.Package.ReferenceContext;
        bool useProjectBasePointControl = currentState.ProjectBasePoint.HasSharedPosition
            && currentState.ProjectBasePoint.HasEstimatedLocation;
        double controlEastingM = useProjectBasePointControl
            ? JapanGridScaleCalculator.FeetToMeters(currentState.ProjectBasePoint.SharedEastWestFeet!.Value)
            : context.AnchorProjectedCoordinate.Easting;
        double controlNorthingM = useProjectBasePointControl
            ? JapanGridScaleCalculator.FeetToMeters(currentState.ProjectBasePoint.SharedNorthSouthFeet!.Value)
            : context.AnchorProjectedCoordinate.Northing;
        double controlLatitude = useProjectBasePointControl
            ? currentState.ProjectBasePoint.EstimatedLatitudeDegrees!.Value
            : context.AnchorLatitude;
        double controlLongitude = useProjectBasePointControl
            ? currentState.ProjectBasePoint.EstimatedLongitudeDegrees!.Value
            : context.AnchorLongitude;
        double geoidOffsetM = prep.Package.GeoidHeightOffsetMeters;
        double orthometricHeightM = (useProjectBasePointControl
            ? JapanGridScaleCalculator.FeetToMeters(currentState.ProjectBasePoint.SharedElevationFeet!.Value)
            : (context.AnchorElevationMeters - geoidOffsetM));
        bool controlIsFinite = !double.IsNaN(controlEastingM) && !double.IsInfinity(controlEastingM)
            && !double.IsNaN(controlNorthingM) && !double.IsInfinity(controlNorthingM)
            && !double.IsNaN(controlLatitude) && !double.IsInfinity(controlLatitude)
            && !double.IsNaN(controlLongitude) && !double.IsInfinity(controlLongitude)
            && !double.IsNaN(orthometricHeightM) && !double.IsInfinity(orthometricHeightM)
            && !double.IsNaN(geoidOffsetM) && !double.IsInfinity(geoidOffsetM);
        JapanGridScaleResult? gridScale = controlIsFinite && JapanGridScaleCalculator.IsJapanPlaneZone(context.ProjectCrs.EpsgCode)
            ? JapanGridScaleCalculator.Evaluate(
                context.ProjectCrs.EpsgCode,
                controlLatitude,
                controlLongitude,
                controlEastingM,
                orthometricHeightM,
                geoidOffsetM)
            : null;

        return new Tiles3DStepResult
        {
            TilesetPath = exportResult.TilesetPath,
            ProjectEpsg = context.ProjectCrs.EpsgCode,
            AnchorLat = context.AnchorLatitude,
            AnchorLon = context.AnchorLongitude,
            AnchorElevationMeters = context.AnchorElevationMeters,
            GeoidOffsetMeters = prep.Package.GeoidHeightOffsetMeters,
            GeoidModel = prep.Package.GeoidModel,
            AnchorEasting = context.AnchorProjectedCoordinate.Easting,
            AnchorNorthing = context.AnchorProjectedCoordinate.Northing,
            VerticalDatumEpsg = info?.VerticalDatumEpsg,
            NorthReference = info?.NorthReference?.ToContractString(),
            CombinedScaleFactor = gridScale?.CombinedScaleFactor,
            MeridianConvergenceRad = gridScale?.MeridianConvergenceRadians,
            ControlPointEastingM = gridScale is not null ? controlEastingM : (double?)null,
            ControlPointNorthingM = gridScale is not null ? controlNorthingM : (double?)null,
            ModelId = modelId,
            ModelRole = prep.Package.ModelRole ?? GisStandardStateReader.ReadModelRole(document),
            State = exportResult.UpdatedState,
            Export = Tiles3DExportSupport.DescribeExport(scopeSelection, lod, prep.Package.UsedExactPlacement),
            HeightDatum = heightDatum,
        };
    }

    private static bool IsDocument(Document document, string expectedDocumentKey, Document? bound) =>
        (bound is null || DocumentIdentity.IsSameDocument(document, bound))
        && string.Equals(DocumentProjectKeyBuilder.Create(document), expectedDocumentKey, StringComparison.Ordinal);

    private static void RequireDocument(Document document, string expectedDocumentKey, Document? bound = null)
    {
        if (!IsDocument(document, expectedDocumentKey, bound))
        {
            throw new InvalidOperationException(UiLocalizer.Instance.Get("Export.Cesium.OtherModel"));
        }
    }

    private static object? PersistTilesState(
        Document document,
        Tiles3DExportState state,
        string expectedDocumentKey,
        Document? bound,
        List<string> warnings)
    {
        if (!IsDocument(document, expectedDocumentKey, bound))
        {
            warnings.Add(UiLocalizer.Instance.Get("Export.Cesium.OtherModel"));
            return null;
        }

        var (handle, _, _) = ExportHandlerSupport.ReadContext(document);
        new Tiles3DExportCoordinator().PersistState(handle, state);
        return null;
    }

    private static GisStepResult RunGisExport(
        Document document,
        CesiumExportRunRequest request,
        CesiumPackageLayout layout,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        // Look the profile up first, as before the send shared this step: a missing profile must
        // fail before the station folder is recorded.
        CesiumExportSupport.FindProfile(document, request.FloorPlanProfileName);
        if (request.KeepVersions)
        {
            // The station folder holds the model's gis-model.json; remember it so every later
            // export of this model, from the dialog too, reads and updates the same file.
            new ModelIdentityService().RecordStationFolder(document, request.OutputFolder, warnings);
        }

        return CesiumExportSupport.RunGisExport(
            document,
            request.FloorPlanProfileName,
            layout.GisDirectory,
            "cesium",
            request.KeepVersions ? request.OutputFolder : null,
            warnings,
            cancellationToken);
    }
}

/// <summary>
/// <c>cesium.push</c> — background job that wraps an existing export folder (3D Tiles bundle
/// or floor-plan GIS output) in a <c>cesium-package.json</c> and pushes it to the viewer.
/// Backs the per-dialog "Send to Cesium viewer" post-export action; partial packages
/// (tiles-only / GIS-only) are expected and handled by the viewer via <c>building.id</c>.
/// </summary>
public sealed class CesiumPushHandler : IRpcHandler
{
    private readonly JobManager jobs;

    public CesiumPushHandler(JobManager jobs)
    {
        this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public string Method => "cesium.push";

    public Task<object?> HandleAsync(object? payload)
    {
        CesiumPushRequest request = CesiumExportSupport.ReadPayload<CesiumPushRequest>(payload);
        if (string.IsNullOrWhiteSpace(request.Folder) || !Directory.Exists(request.Folder))
        {
            throw new InvalidOperationException("A valid export folder is required.");
        }

        string jobId = jobs.Start(async (ct, progress) =>
        {
            progress.Report(new JobProgress { Phase = "manifest", Percent = 10, Message = "Describing export…" });

            // Building identity + level map need Revit reads; everything else stays off the UI thread.
            CesiumPackageBuildInputs inputs = await RevitContext.Instance
                .InvokeWithDocumentAsync(document =>
                {
                    // The active document can change between the web reply
                    // and this callback. Never label A's files with B's model.
                    if (request.ExportJobId is string exportJobId &&
                        !HostJobLifetime.Instance.SummaryStore.CanPushFloorPlanOutput(
                            DocumentIdentity.Create(document), exportJobId, request.Folder))
                    {
                        throw new InvalidOperationException(UiLocalizer.Instance.Get("Export.Cesium.StaleOutput"));
                    }

                    string rawModelRole = GisStandardStateReader.ReadModelRoleText(document);
                    ShowcaseExportGuard.ThrowIfAuthoringExportBlocked(rawModelRole, "Cesium push");

                    string projectKey = DocumentProjectKeyBuilder.Create(document);
                    string buildingName = DocumentProjectKeyBuilder.CreateDisplayName(document);
                    string modelKey = RevitModelKeyResolver.Resolve(document);
                    return new CesiumPackageBuildInputs
                    {
                        BuildingId = CesiumBuildingIdentity.CreateId(projectKey, buildingName),
                        BuildingName = buildingName,
                        SourceModel = Path.GetFileName(document.PathName ?? string.Empty),
                        DocumentKey = projectKey,
                        ModelId = RevitKey.IsDocumentModelKey(modelKey) ? null : modelKey,
                        ModelRole = ShowcaseExportGuard.NormalizeModelRole(rawModelRole),
                        GeneratorVersion = typeof(CesiumPushHandler).Assembly.GetName().Version?.ToString() ?? string.Empty,
                        LevelMap = CesiumExportSupport.BuildLevelMap(document),
                    };
                })
                .ConfigureAwait(false);

            progress.Report(new JobProgress { Phase = "push", Percent = 40, Message = "Pushing to Cesium viewer…" });
            CesiumViewerSettings viewerSettings = new CesiumViewerSettingsStore().Load();
            using var pushClient = new CesiumViewerPushClient();
            (_, CesiumViewerPushResult pushResult) = await CesiumPackageFolderComposer.PushFolderAsync(
                request.Folder,
                inputs,
                pushClient.PushAsync,
                viewerSettings.ViewerUrl,
                viewerSettings.Token,
                ct,
                validateBeforePush: manifest =>
                {
                    if (CesiumModelRoles.IsShowcase(manifest.Source?.ModelRole))
                    {
                        ShowcaseExportGuard.ThrowIfAuthoringExportBlocked(manifest.Source!.ModelRole, "Cesium push");
                    }
                }).ConfigureAwait(false);

            progress.Report(new JobProgress { Phase = "completed", Percent = 100, Message = pushResult.Message });
            return (object?)new CesiumPushResponse
            {
                Pushed = pushResult.Status == CesiumViewerPushStatus.Success,
                Message = pushResult.Message,
            };
        });

        return Task.FromResult<object?>(new JobStarted { JobId = jobId });
    }
}

/// <summary>
/// <c>cesium.settings.get</c> / <c>cesium.settings.save</c> — viewer URL + token. The token is
/// never echoed back; the UI only sees whether one is stored.
/// </summary>
public sealed class CesiumViewerSettingsGetHandler : IRpcHandler
{
    public string Method => "cesium.settings.get";

    public Task<object?> HandleAsync(object? payload)
    {
        CesiumViewerSettings settings = new CesiumViewerSettingsStore().Load();
        return Task.FromResult<object?>(new CesiumViewerSettingsPayload
        {
            ViewerUrl = settings.ViewerUrl,
            Token = null,
            HasToken = !string.IsNullOrEmpty(settings.Token),
        });
    }
}

public sealed class CesiumViewerSettingsSaveHandler : IRpcHandler
{
    public string Method => "cesium.settings.save";

    public Task<object?> HandleAsync(object? payload)
    {
        CesiumViewerSettingsSaveRequest request = CesiumExportSupport.ReadPayload<CesiumViewerSettingsSaveRequest>(payload);
        var store = new CesiumViewerSettingsStore();
        CesiumViewerSettings existing = store.Load();

        string nextViewerUrl = string.IsNullOrWhiteSpace(request.ViewerUrl)
            ? CesiumViewerSettings.DefaultViewerUrl
            : request.ViewerUrl.Trim();
        bool sameOrigin = SameOrigin(existing.ViewerUrl, nextViewerUrl);

        var updated = new CesiumViewerSettings
        {
            ViewerUrl = nextViewerUrl,
            // null = keep the stored token only when the viewer origin is unchanged; empty string = clear it.
            Token = request.Token is null
                ? (sameOrigin ? existing.Token : null)
                : (request.Token.Length == 0 ? null : request.Token),
        };
        store.Save(updated);

        return Task.FromResult<object?>(new CesiumViewerSettingsPayload
        {
            ViewerUrl = updated.ViewerUrl,
            Token = null,
            HasToken = !string.IsNullOrEmpty(updated.Token),
        });
    }

    private static bool SameOrigin(string? leftUrl, string? rightUrl)
    {
        if (!Uri.TryCreate(leftUrl, UriKind.Absolute, out Uri? left) ||
            !Uri.TryCreate(rightUrl, UriKind.Absolute, out Uri? right))
        {
            return false;
        }

        return string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port;
    }
}
