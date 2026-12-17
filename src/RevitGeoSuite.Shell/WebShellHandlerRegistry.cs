using RevitGeoSuite.Shell.Handlers;
using RevitGeoSuite.SharedUI.Shell;

namespace RevitGeoSuite.Shell;

/// <summary>
/// Registers every route's RPC handlers on the shared shell window so rail navigation between
/// GEO/IMP/EXP works regardless of which ribbon command opened the window. Window/localization/job
/// handlers are already registered by <see cref="WebShellWindow"/> itself. Revit-touching handlers
/// resolve the active document via <see cref="RevitContext"/> at execution time.
/// </summary>
internal static class WebShellHandlerRegistry
{
    public static void RegisterAll(WebRpcBridge bridge, JobManager jobs)
    {
        // Georeference route
        bridge.RegisterHandler(new GeoreferenceGetAvailableCrsHandler());
        bridge.RegisterHandler(new MeshGetOverlayHandler());
        bridge.RegisterHandler(new ReadinessGetStatusHandler());
        bridge.RegisterHandler(new ProjectGetSnapshotHandler());
        bridge.RegisterHandler(new ProjectConfirmHeightDatumHandler());
        bridge.RegisterHandler(new GeoreferenceGetCurrentStateHandler());
        bridge.RegisterHandler(new GeoreferenceGetCrsOriginHandler());
        bridge.RegisterHandler(new GeoreferenceGetGridCandidatesHandler());
        bridge.RegisterHandler(new GeoreferenceResolveGridBasePointHandler());
        bridge.RegisterHandler(new GeoreferenceResolveManualBasePointHandler());
        bridge.RegisterHandler(new GeoreferenceApplyHandler());
        bridge.RegisterHandler(new GeoreferenceRevertHandler());
        bridge.RegisterHandler(new GeoreferenceHasUndoSnapshotHandler());

        // New project (also available from Revit Home)
        bridge.RegisterHandler(new NewProjectGetStateHandler());
        bridge.RegisterHandler(new NewProjectValidateHandler());
        bridge.RegisterHandler(new NewProjectGenerateStarterKitHandler(jobs));
        bridge.RegisterHandler(new NewProjectRunHandler(jobs));

        // GIS standard route
        bridge.RegisterHandler(new GisStandardInspectHandler());
        bridge.RegisterHandler(new GisStandardTemplateReadinessHandler());
        bridge.RegisterHandler(new GisStandardSetupHandler());
        bridge.RegisterHandler(new GisStandardPrepareTemplateHandler());
        bridge.RegisterHandler(new GisStandardValidateRfaFolderHandler());
        bridge.RegisterHandler(new GisFixFloorTypesHandler());
        bridge.RegisterHandler(new GisResetFloorTypeHandler());
        bridge.RegisterHandler(new GisSelectElementsHandler());
        bridge.RegisterHandler(new GisParametersWriteHandler());
        bridge.RegisterHandler(new GisParametersReadHandler());
        bridge.RegisterHandler(new GisParametersApplyHandler());
        bridge.RegisterHandler(new GisDriftInspectHandler());
        bridge.RegisterHandler(new GisDriftWaitingHandler());
        bridge.RegisterHandler(new GisDriftApplyHandler());
        bridge.RegisterHandler(new GisDriftKeepHandler());
        bridge.RegisterHandler(new GisShapeShowHandler());
        bridge.RegisterHandler(new GisShapeClearHandler());
        bridge.RegisterHandler(new GisShapeApplyHandler());
        bridge.RegisterHandler(new GisNetworkInspectHandler());
        bridge.RegisterHandler(new GisNetworkShowHandler());
        bridge.RegisterHandler(new HandoverCheckRunHandler(jobs));
        bridge.RegisterHandler(new HandoverCheckLatestHandler());
        bridge.RegisterHandler(new HandoverCheckOpenReceiptHandler());

        // Import route
        bridge.RegisterHandler(new DialogOpenFolderHandler());
        bridge.RegisterHandler(new DialogOpenFileHandler());
        bridge.RegisterHandler(new DialogSaveFileHandler());
        bridge.RegisterHandler(new PlateauScanFolderHandler(jobs));
        bridge.RegisterHandler(new PlateauImportTilesHandler(jobs));
        bridge.RegisterHandler(new PlateauSelectionContextHandler());
        bridge.RegisterHandler(new PlateauContextInspectHandler());
        bridge.RegisterHandler(new PlateauContextSelectHandler());
        bridge.RegisterHandler(new PlateauContextRemoveHandler(jobs));
        bridge.RegisterHandler(new PlateauContextReloadHandler(jobs));
        bridge.RegisterHandler(new PlateauContextUnloadHandler(jobs));
        bridge.RegisterHandler(new PlateauGroundImportHandler(jobs));
        bridge.RegisterHandler(new PlateauOnlineCatalogHandler(jobs));
        bridge.RegisterHandler(new PlateauAreaLocationHandler());
        bridge.RegisterHandler(new PlateauOnlineGridsHandler(jobs));
        bridge.RegisterHandler(new PlateauOnlineImportHandler(jobs));
        bridge.RegisterHandler(new OsmBuildingsImportHandler(jobs));
        bridge.RegisterHandler(new PlateauCkanCatalogHandler(jobs));
        bridge.RegisterHandler(new PlateauCkanResourcesHandler());
        bridge.RegisterHandler(new PlateauCkanDownloadCheckHandler());
        bridge.RegisterHandler(new PlateauCkanDownloadHandler(jobs));
        bridge.RegisterHandler(new PlateauCachedPackagesHandler());

        // Export route
        bridge.RegisterHandler(new GisExportOptionsHandler());
        bridge.RegisterHandler(new GisExportHandler(jobs));
        bridge.RegisterHandler(new UnitFloorsInspectHandler());
        bridge.RegisterHandler(new UnitFloorsPreviewHandler());
        bridge.RegisterHandler(new UnitFloorsCreateHandler());
        bridge.RegisterHandler(new VerticalImportInspectHandler());
        bridge.RegisterHandler(new VerticalImportPreviewHandler());
        bridge.RegisterHandler(new VerticalImportApplyHandler());
        bridge.RegisterHandler(new ShellImportInspectHandler());
        bridge.RegisterHandler(new ShellImportPreviewHandler());
        bridge.RegisterHandler(new ShellImportApplyHandler());
        bridge.RegisterHandler(new BootstrapSyncInspectHandler());
        bridge.RegisterHandler(new BootstrapSyncRunHandler());
        bridge.RegisterHandler(new BootstrapCreateInspectHandler());
        bridge.RegisterHandler(new BootstrapCreateRunHandler(jobs));
        bridge.RegisterHandler(new PlateauExportContextPrepareHandler(jobs));
        bridge.RegisterHandler(new PlateauExportContextHandler(jobs));
        bridge.RegisterHandler(new Tiles3DExportOptionsHandler());
        bridge.RegisterHandler(new Tiles3DExportPrepareHandler());
        bridge.RegisterHandler(new Tiles3DExportHandler(jobs));
        bridge.RegisterHandler(new CityGmlExportPrepareHandler());
        bridge.RegisterHandler(new CityGmlExportHandler(jobs));
        bridge.RegisterHandler(new CesiumExportStateHandler());
        bridge.RegisterHandler(new CesiumExportRunHandler(jobs));
        bridge.RegisterHandler(new StationSendStateHandler());
        bridge.RegisterHandler(new StationSendRunHandler(jobs));
        bridge.RegisterHandler(new CesiumPushHandler(jobs));
        bridge.RegisterHandler(new CesiumViewerSettingsGetHandler());
        bridge.RegisterHandler(new CesiumViewerSettingsSaveHandler());

        // Settings card
        bridge.RegisterHandler(new UpdatesCheckHandler());
        bridge.RegisterHandler(new RevitThemeGetHandler());
        bridge.RegisterHandler(new CesiumIonTokenGetHandler());
        bridge.RegisterHandler(new CesiumIonTokenSetHandler());
        bridge.RegisterHandler(new CesiumIonTokenClearHandler());

        FloorPlanExportSessionManager floorPlanExport = new(bridge, HostJobLifetime.Instance.SummaryStore);
        HostJobLifetime.Instance.RegisterWindowSession(jobs, floorPlanExport);
        floorPlanExport.RegisterHandlers(bridge);
    }
}
