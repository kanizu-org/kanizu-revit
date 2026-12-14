using System;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitGeoSuite.FloorPlanExport.Core.Bootstrap;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.Shell.Bootstrap;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary>
/// Inspects a <c>kanizu-bootstrap.json</c> manifest against the active Revit document and returns
/// the deterministic <see cref="KanizuBootstrapSyncPlan"/> summary for the WebView2 shell UI.
/// </summary>
public sealed class BootstrapSyncInspectHandler : IRpcHandler
{
    public string Method => "bootstrapSync.inspect";

    public async Task<object?> HandleAsync(object? payload)
    {
        JObject? request = payload as JObject;
        string manifestPath = request?.Value<string>("manifestPath")?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new InvalidOperationException("manifestPath is required.");
        }

        LoadedKanizuBootstrap loaded = KanizuBootstrapManifestLoader.Load(manifestPath);
        KanizuBootstrapSyncOptions options = ParseOptions(request);

        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
        {
            KanizuBootstrapExistingDocumentState state = KanizuBootstrapSyncCoordinator.ReadExistingDocumentState(doc);
            options.Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument;
            KanizuBootstrapSyncPlan plan = KanizuBootstrapSyncPlanner.Plan(loaded, options, state);
            return (object?)new
            {
                stationId = plan.Manifest.StationId,
                stationUuid = plan.Manifest.StationUuid,
                stationName = plan.Manifest.StationName,
                stationNameJa = plan.Manifest.StationNameJa,
                modelId = plan.Manifest.ModelId,
                anchorRevision = plan.Manifest.AnchorRevision,
                dxfOutputDirectory = plan.DxfOutputDirectory,
                coordinateAction = plan.CoordinatePlan.Action.ToString(),
                projectEpsg = plan.CoordinatePlan.ProjectEpsg,
                verticalDatumEpsg = plan.CoordinatePlan.VerticalDatumEpsg,
                northReference = plan.Manifest.Crs?.NorthReference,
                orderedSteps = plan.OrderedStepIds,
                levels = plan.Levels.Select(l => new
                {
                    id = l.LevelId,
                    name = l.Name,
                    ordinal = l.Ordinal,
                    elevationTpM = l.ElevationTpMeters,
                    internalElevationM = l.InternalElevationMeters,
                    action = l.Action.ToString(),
                    matchMethod = l.MatchMethod,
                    needsFloorPlanView = l.NeedsFloorPlanView,
                }).ToArray(),
                siteMapDxf = new
                {
                    action = plan.SiteMapDxfPlan.Action.ToString(),
                    fileName = plan.SiteMapDxfPlan.OutputDxfFileName,
                    outputPath = plan.SiteMapDxfPlan.OutputDxfPath,
                    thisViewOnly = plan.SiteMapDxfPlan.ThisViewOnly,
                    isMigrationFromLegacyBundleDir = plan.SiteMapDxfPlan.IsMigrationFromLegacyBundleDir,
                    legacySourcePath = plan.SiteMapDxfPlan.LegacySourcePath,
                },
                floorGdbDxfs = plan.FloorGdbDxfPlans.Select(f => new
                {
                    levelName = f.TargetLevelName,
                    action = f.Action.ToString(),
                    fileName = f.OutputDxfFileName,
                    outputPath = f.OutputDxfPath,
                    thisViewOnly = f.ThisViewOnly,
                    isMigrationFromLegacyBundleDir = f.IsMigrationFromLegacyBundleDir,
                    legacySourcePath = f.LegacySourcePath,
                }).ToArray(),
                legacyFilesForCleanup = plan.LegacyFilesForCleanup,
                contextBuildings3D = new
                {
                    elementName = plan.ContextBuildingsPlan.ElementName,
                    action = plan.ContextBuildingsPlan.Action.ToString(),
                    buildingCount = plan.ContextBuildingsPlan.Buildings.Count,
                    skippedByCap = plan.ContextBuildingsPlan.SkippedByCapCount,
                },
                shellImportAction = plan.ShellImportPlan.Action.ToString(),
                verticalImportAction = plan.VerticalImportPlan.Action.ToString(),
                warnings = plan.Warnings,
            };
        }).ConfigureAwait(false);
    }

    internal static KanizuBootstrapSyncOptions ParseOptions(JObject? request)
    {
        KanizuBootstrapSyncOptions options = new()
        {
            Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument,
            DxfOutputDirectory = request?.Value<string>("dxfOutputDirectory"),
            IncludeSiteMapDxf = request?.Value<bool?>("includeSiteMapDxf") ?? true,
            IncludeFloorGdbDxfs = request?.Value<bool?>("includeFloorGdbDxfs") ?? true,
            IncludeContextBuildings3D = request?.Value<bool?>("includeContextBuildings3D") ?? true,
            IncludeShellImport = request?.Value<bool?>("includeShellImport") ?? true,
            IncludeVerticalImport = request?.Value<bool?>("includeVerticalImport") ?? true,
            AllowProjectAdoption = request?.Value<bool?>("allowProjectAdoption") ?? false,
            AllowCrsChange = request?.Value<bool?>("allowCrsChange") ?? false,
            AllowLevelMetadataOverwrite = request?.Value<bool?>("allowLevelMetadataOverwrite") ?? false,
            AllowReanchor = request?.Value<bool?>("allowReanchor") ?? false,
        };

        double? maxRadius = request?.Value<double?>("contextBuildingsMaxRadiusMeters");
        if (maxRadius.HasValue && maxRadius.Value > 0.0d)
        {
            options.ContextBuildingsOptions.MaxRadiusMeters = maxRadius.Value;
        }

        double? minArea = request?.Value<double?>("contextBuildingsMinAreaSqMeters");
        if (minArea.HasValue && minArea.Value >= 0.0d)
        {
            options.ContextBuildingsOptions.MinFootprintAreaSqMeters = minArea.Value;
        }

        int? maxCount = request?.Value<int?>("contextBuildingsMaxCount");
        if (maxCount.HasValue && maxCount.Value > 0)
        {
            options.ContextBuildingsOptions.MaxBuildings = maxCount.Value;
        }

        return options;
    }
}

/// <summary>
/// Executes an in-place idempotent Kanizu bootstrap sync on the active Revit project document.
/// </summary>
public sealed class BootstrapSyncRunHandler : IRpcHandler
{
    public string Method => "bootstrapSync.run";

    public async Task<object?> HandleAsync(object? payload)
    {
        JObject? request = payload as JObject;
        string manifestPath = request?.Value<string>("manifestPath")?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            throw new InvalidOperationException("manifestPath is required.");
        }

        KanizuBootstrapSyncOptions options = BootstrapSyncInspectHandler.ParseOptions(request);
        options.Mode = KanizuBootstrapSyncMode.SyncIntoOpenDocument;

        return await RevitContext.Instance.InvokeWithDocumentAsync(doc =>
        {
            (_, KanizuBootstrapSyncResult result) = KanizuBootstrapSyncCoordinator.Execute(
                doc.Application,
                manifestPath,
                options,
                openDocument: doc,
                closeCreatedDocumentAfterSave: false);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.FailureReason ?? "Kanizu bootstrap sync failed.");
            }

            return (object?)result;
        }).ConfigureAwait(false);
    }
}
