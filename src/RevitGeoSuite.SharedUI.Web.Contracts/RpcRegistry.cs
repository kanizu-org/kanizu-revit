using System;
using RevitGeoSuite.SharedUI.Web.Contracts;

// Typed RPC registry. The contracts generator turns these into `RpcMethods` / `RpcEvents` TS maps so
// the frontend's request()/on() are typed by method name. Every production IRpcHandler method must
// have a matching entry here (enforced by RpcRegistryDriftTests). EchoHandler ("echo") is a test-only
// WebRpcBridge fixture never registered in production and is intentionally omitted.
[assembly: RpcMethod("window.close", typeof(WindowEmptyRequest), typeof(void))]
[assembly: RpcMethod("window.minimize", typeof(WindowEmptyRequest), typeof(void))]
[assembly: RpcMethod("window.maximize", typeof(WindowEmptyRequest), typeof(void))]
[assembly: RpcMethod("window.resize", typeof(WindowResizeRequest), typeof(void))]
[assembly: RpcMethod("window.navigate", typeof(NavigateRequest), typeof(void))]
[assembly: RpcMethod("job.cancel", typeof(JobCancelRequest), typeof(JobCancelResponse))]
[assembly: RpcMethod("dialog.openFolder", typeof(DialogOpenFolderRequest), typeof(DialogOpenFolderResponse))]
[assembly: RpcMethod("dialog.openFile", typeof(DialogOpenFileRequest), typeof(DialogOpenFileResponse))]
[assembly: RpcMethod("dialog.saveFile", typeof(DialogSaveFileRequest), typeof(DialogSaveFileResponse))]
[assembly: RpcMethod("newProject.getState", typeof(NewProjectGetStateRequest), typeof(NewProjectStateResponse))]
[assembly: RpcMethod("newProject.validate", typeof(NewProjectValidateRequest), typeof(NewProjectValidateResponse))]
[assembly: RpcMethod("newProject.generateStarterKit", typeof(NewProjectGenerateStarterKitRequest), typeof(JobStarted))]
[assembly: RpcMethod("newProject.run", typeof(NewProjectRunRequest), typeof(JobStarted))]
[assembly: RpcMethod("readiness.getStatus", typeof(ReadinessStatusRequest), typeof(ReadinessStatusResponse))]
[assembly: RpcMethod("mesh.getOverlay", typeof(MeshOverlayRequest), typeof(MeshOverlayResponse))]
[assembly: RpcMethod("plateau.scanFolder", typeof(PlateauScanRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.importTiles", typeof(PlateauImportRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.selectionContext", typeof(PlateauSelectionContextRequest), typeof(PlateauSelectionContextResponse))]
[assembly: RpcMethod("plateau.context.inspect", typeof(PlateauContextInspectRequest), typeof(PlateauContextInspectResponse))]
[assembly: RpcMethod("plateau.context.select", typeof(PlateauContextSelectRequest), typeof(PlateauContextSelectResponse))]
[assembly: RpcMethod("plateau.context.remove", typeof(PlateauContextEntryActionRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.context.reload", typeof(PlateauContextEntryActionRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.context.unload", typeof(PlateauContextEntryActionRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.importGround", typeof(PlateauGroundImportRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.ckanCatalog", typeof(PlateauCkanCatalogRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.ckanResources", typeof(PlateauCkanResourcesRequest), typeof(PlateauCkanResourcesResponse))]
[assembly: RpcMethod("plateau.ckanDownloadCheck", typeof(PlateauCkanDownloadCheckRequest), typeof(PlateauCkanDownloadCheckResponse))]
[assembly: RpcMethod("plateau.ckanDownload", typeof(PlateauCkanDownloadRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.cachedPackages", typeof(PlateauCachedPackagesRequest), typeof(PlateauCachedPackagesResponse))]
[assembly: RpcMethod("gis.exportOptions", typeof(GisExportOptionsRequest), typeof(GisExportOptionsResponse))]
[assembly: RpcMethod("gis.export", typeof(GisExportRequest), typeof(JobStarted))]
[assembly: RpcMethod("unitFloors.inspect", typeof(UnitFloorsInspectRequest), typeof(UnitFloorsInspectResponse))]
[assembly: RpcMethod("unitFloors.preview", typeof(UnitFloorsRequest), typeof(UnitFloorsResponse))]
[assembly: RpcMethod("unitFloors.create", typeof(UnitFloorsRequest), typeof(UnitFloorsResponse))]
[assembly: RpcMethod("verticalImport.inspect", typeof(VerticalImportInspectRequest), typeof(VerticalImportInspectResponse))]
[assembly: RpcMethod("verticalImport.preview", typeof(VerticalImportPlanRequest), typeof(VerticalImportPreviewResponse))]
[assembly: RpcMethod("verticalImport.apply", typeof(VerticalImportPlanRequest), typeof(VerticalImportApplyResponse))]
[assembly: RpcMethod("shellImport.inspect", typeof(ShellImportInspectRequest), typeof(ShellImportInspectResponse))]
[assembly: RpcMethod("shellImport.preview", typeof(ShellImportPlanRequest), typeof(ShellImportPreviewResponse))]
[assembly: RpcMethod("shellImport.apply", typeof(ShellImportPlanRequest), typeof(ShellImportApplyResponse))]
[assembly: RpcMethod("bootstrapSync.inspect", typeof(BootstrapSyncRequest), typeof(BootstrapSyncInspectResponse))]
[assembly: RpcMethod("bootstrapSync.run", typeof(BootstrapSyncRequest), typeof(BootstrapSyncRunResponse))]
[assembly: RpcMethod("bootstrapSync.create.inspect", typeof(BootstrapCreateInspectRequest), typeof(BootstrapCreateInspectResponse))]
[assembly: RpcMethod("bootstrapSync.create.run", typeof(BootstrapCreateRunRequest), typeof(JobStarted))]
[assembly: RpcMethod("project.getSnapshot", typeof(ProjectSnapshotRequest), typeof(ProjectSnapshotResponse))]
[assembly: RpcMethod("project.confirmHeightDatum", typeof(ProjectConfirmHeightDatumRequest), typeof(ProjectSnapshotResponse))]
[assembly: RpcMethod("plateau.areaLocation", typeof(PlateauAreaLocationRequest), typeof(PlateauAreaLocationResponse))]
[assembly: RpcMethod("plateau.onlineCatalog", typeof(PlateauOnlineCatalogRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.onlineGrids", typeof(PlateauOnlineGridsRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.onlineImport", typeof(PlateauOnlineImportRequest), typeof(JobStarted))]
[assembly: RpcMethod("osm.importBuildings", typeof(OsmBuildingsImportRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.exportContext.prepare", typeof(PlateauContextExportRequest), typeof(JobStarted))]
[assembly: RpcMethod("plateau.exportContext", typeof(PlateauContextExportRequest), typeof(JobStarted))]
[assembly: RpcMethod("tiles3d.exportOptions", typeof(Tiles3DExportOptionsRequest), typeof(Tiles3DExportOptionsResponse))]
[assembly: RpcMethod("tiles3d.export.prepare", typeof(Tiles3DExportPrepareRequest), typeof(Tiles3DExportPrepareResponse))]
[assembly: RpcMethod("tiles3d.export", typeof(Tiles3DExportRequest), typeof(JobStarted))]
[assembly: RpcMethod("citygml.export.prepare", typeof(CityGmlExportPrepareRequest), typeof(CityGmlExportPrepareResponse))]
[assembly: RpcMethod("citygml.export", typeof(CityGmlExportRequest), typeof(JobStarted))]
[assembly: RpcMethod("cesium.export.getState", typeof(CesiumExportStateRequest), typeof(CesiumExportStateResponse))]
[assembly: RpcMethod("cesium.export.run", typeof(CesiumExportRunRequest), typeof(JobStarted))]
[assembly: RpcMethod("station.send.getState", typeof(StationSendStateRequest), typeof(StationSendStateResponse))]
[assembly: RpcMethod("station.send.run", typeof(StationSendRunRequest), typeof(JobStarted))]
[assembly: RpcMethod("cesium.push", typeof(CesiumPushRequest), typeof(JobStarted))]
[assembly: RpcMethod("cesium.settings.get", typeof(CesiumViewerSettingsGetRequest), typeof(CesiumViewerSettingsPayload))]
[assembly: RpcMethod("cesium.settings.save", typeof(CesiumViewerSettingsSaveRequest), typeof(CesiumViewerSettingsPayload))]
[assembly: RpcMethod("floorplan.getInitialState", typeof(ExporterInitialStateRequest), typeof(ExporterInitialStateResponse))]
[assembly: RpcMethod("floorplan.preparePreview", typeof(ExporterSettingsPayload), typeof(PreviewInitialStateResponse))]
[assembly: RpcMethod("floorplan.run", typeof(ExporterSettingsPayload), typeof(ExporterRunResponse))]
[assembly: RpcMethod("floorplan.saveProfile", typeof(ExporterSaveProfileRequest), typeof(ExporterInitialStateResponse))]
[assembly: RpcMethod("floorplan.deleteProfile", typeof(ExporterDeleteProfileRequest), typeof(ExporterInitialStateResponse))]
[assembly: RpcMethod("floorplan.cancel", typeof(FloorPlanCancelRequest), typeof(void))]
[assembly: RpcMethod("floorplan.preview.getInitialState", typeof(PreviewInitialStateRequest), typeof(PreviewInitialStateResponse))]
[assembly: RpcMethod("floorplan.preview.loadView", typeof(PreviewLoadViewRequest), typeof(PreviewViewPayload))]
[assembly: RpcMethod("floorplan.preview.assignCategory", typeof(PreviewAssignmentRequest), typeof(PreviewViewPayload))]
[assembly: RpcMethod("floorplan.preview.clearAssignment", typeof(PreviewClearAssignmentRequest), typeof(PreviewViewPayload))]
[assembly: RpcMethod("floorplan.preview.saveAssignments", typeof(ExporterEmptyRequest), typeof(PreviewViewPayload))]
[assembly: RpcMethod("floorplan.preview.discardAssignments", typeof(ExporterEmptyRequest), typeof(PreviewViewPayload))]
[assembly: RpcMethod("floorplan.preview.discardOnClose", typeof(ExporterEmptyRequest), typeof(void))]
[assembly: RpcMethod("floorplan.execution.progress.getInitialState", typeof(ExecutionProgressInitialStateRequest), typeof(ExecutionProgressInitialStateResponse))]
[assembly: RpcMethod("floorplan.execution.result.getInitialState", typeof(ExportResultInitialStateRequest), typeof(ExportResultInitialStateResponse))]
[assembly: RpcMethod("floorplan.execution.result.openOutputFolder", typeof(ExecutionOpenOutputFolderRequest), typeof(ExecutionActionResponse))]
[assembly: RpcMethod("georeference.getAvailableCrs", typeof(AvailableCrsRequest), typeof(AvailableCrsResponse))]
[assembly: RpcMethod("georeference.getCrsOrigin", typeof(GeoreferenceCrsOriginRequest), typeof(GeoreferencePoint))]
[assembly: RpcMethod("georeference.getGridCandidates", typeof(GeoreferenceGridCandidatesRequest), typeof(GeoreferenceGridCandidatesResponse))]
[assembly: RpcMethod("georeference.resolveGridBasePoint", typeof(GeoreferenceResolveBasePointRequest), typeof(GeoreferenceBasePointResponse))]
[assembly: RpcMethod("georeference.resolveManualBasePoint", typeof(GeoreferenceResolveManualBasePointRequest), typeof(GeoreferenceBasePointResponse))]
[assembly: RpcMethod("georeference.getCurrentState", typeof(GeoreferenceCurrentStateRequest), typeof(GeoreferenceCurrentStateResponse))]
[assembly: RpcMethod("georeference.apply", typeof(GeoreferenceApplyRequest), typeof(GeoreferenceApplyResponse))]
[assembly: RpcMethod("georeference.revert", typeof(GeoreferenceRevertRequest), typeof(GeoreferenceRevertResponse))]
[assembly: RpcMethod("georeference.hasUndoSnapshot", typeof(GeoreferenceRevertRequest), typeof(GeoreferenceHasUndoResponse))]
[assembly: RpcMethod("localization.getAll", typeof(LocalizationGetAllRequest), typeof(LocalizationStrings))]
[assembly: RpcMethod("localization.setLanguage", typeof(LocalizationSetLanguageRequest), typeof(LocalizationSetLanguageResponse))]
[assembly: RpcMethod("gisStandard.inspect", typeof(GisStandardInspectRequest), typeof(GisStandardInspectResponse))]
[assembly: RpcMethod("gisStandard.templateReadiness", typeof(GisStandardEmptyRequest), typeof(GisTemplateReadinessResponse))]
[assembly: RpcMethod("gisStandard.setup", typeof(GisStandardSetupRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisStandard.prepareTemplate", typeof(GisStandardPrepareTemplateRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisStandard.validateRfaFolder", typeof(GisRfaValidationRequest), typeof(GisRfaValidationResponse))]
[assembly: RpcMethod("gisStandard.fixFloorTypes", typeof(GisFixFloorTypesRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisStandard.resetFloorType", typeof(GisResetFloorTypeRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisStandard.select", typeof(GisSelectElementsRequest), typeof(GisSelectElementsResponse))]
[assembly: RpcMethod("gisParameters.write", typeof(GisStandardEmptyRequest), typeof(GisParametersWriteResponse))]
[assembly: RpcMethod("gisParameters.read", typeof(GisStandardEmptyRequest), typeof(GisParametersReadResponse))]
[assembly: RpcMethod("gisParameters.apply", typeof(GisParametersApplyRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisDrift.inspect", typeof(GisDriftInspectRequest), typeof(GisDriftInspectResponse))]
[assembly: RpcMethod("gisDrift.waiting", typeof(GisStandardEmptyRequest), typeof(GisDriftWaitingResponse))]
[assembly: RpcMethod("gisDrift.apply", typeof(GisDriftApplyRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisDrift.keep", typeof(GisDriftApplyRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisDrift.showShape", typeof(GisShapeShowRequest), typeof(GisShapeShowResponse))]
[assembly: RpcMethod("gisDrift.clearShape", typeof(ExporterEmptyRequest), typeof(void))]
[assembly: RpcMethod("gisDrift.applyShapes", typeof(GisShapeApplyRequest), typeof(GisStandardApplyResponse))]
[assembly: RpcMethod("gisNetwork.inspect", typeof(GisStandardEmptyRequest), typeof(GisNetworkResponse))]
[assembly: RpcMethod("gisNetwork.show", typeof(GisNetworkShowRequest), typeof(GisNetworkResponse))]
[assembly: RpcMethod("handover.check.run", typeof(HandoverCheckRunRequest), typeof(JobStarted))]
[assembly: RpcMethod("handover.check.getLatest", typeof(HandoverCheckLatestRequest), typeof(HandoverCheckLatestResponse))]
[assembly: RpcMethod("handover.check.openReceipt", typeof(HandoverCheckLatestRequest), typeof(HandoverCheckOpenReceiptResponse))]
[assembly: RpcMethod("updates.check", typeof(UpdatesCheckRequest), typeof(UpdatesCheckResponse))]
[assembly: RpcMethod("revitTheme.get", typeof(RevitThemeRequest), typeof(RevitTheme))]
[assembly: RpcMethod("cesiumIon.token.get", typeof(CesiumIonTokenRequest), typeof(CesiumIonTokenStatus))]
[assembly: RpcMethod("cesiumIon.token.set", typeof(CesiumIonTokenSetRequest), typeof(CesiumIonTokenStatus))]
[assembly: RpcMethod("cesiumIon.token.clear", typeof(CesiumIonTokenRequest), typeof(CesiumIonTokenStatus))]

[assembly: RpcEvent("document.changed", typeof(DocumentChangedEvent))]
[assembly: RpcEvent("project.changed", typeof(ProjectChangedEvent))]
[assembly: RpcEvent("project.statusChanged", typeof(ProjectStatusChangedEvent))]
[assembly: RpcEvent("revitTheme.changed", typeof(RevitTheme))]
[assembly: RpcEvent("navigate", typeof(NavigateEvent))]
[assembly: RpcEvent("job.progress", typeof(JobProgress))]
[assembly: RpcEvent("job.completed", typeof(JobCompleted))]
[assembly: RpcEvent("job.failed", typeof(JobFailed))]
[assembly: RpcEvent("floorplan.execution.progress.updated", typeof(ExecutionProgressPayload))]

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Maps an RPC method name to its request/response contract types (assembly-level).</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class RpcMethodAttribute : Attribute
{
    public RpcMethodAttribute(string method, Type requestType, Type responseType)
    {
        Method = method;
        RequestType = requestType;
        ResponseType = responseType;
    }

    public string Method { get; }
    public Type RequestType { get; }
    public Type ResponseType { get; }
}

/// <summary>Maps an RPC event name to its payload contract type (assembly-level).</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class RpcEventAttribute : Attribute
{
    public RpcEventAttribute(string method, Type payloadType)
    {
        Method = method;
        PayloadType = payloadType;
    }

    public string Method { get; }
    public Type PayloadType { get; }
}
