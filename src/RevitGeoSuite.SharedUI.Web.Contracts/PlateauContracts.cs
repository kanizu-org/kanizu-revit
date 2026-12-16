using System;
using System.Collections.Generic;

namespace RevitGeoSuite.SharedUI.Web.Contracts;

/// <summary>Payload of the <c>plateau.scanFolder</c> request.</summary>
[TsExport]
public sealed class PlateauScanRequest
{
    public string Path { get; set; } = string.Empty;
}

/// <summary>Payload of the <c>plateau.importTiles</c> request.</summary>
[TsExport]
public sealed class PlateauImportRequest
{
    public string Path { get; set; } = string.Empty;
    public string[] TileIds { get; set; } = Array.Empty<string>();

    /// <summary>"solids" (default) builds 3D DirectShapes; "dxf" imports a lightweight 2D CAD basemap.</summary>
    public string Mode { get; set; } = "solids";

    /// <summary>Optional active document identity captured before starting the import. Required with <see cref="FeatureTypes"/> or <see cref="GeometryMode"/>.</summary>
    public string? DocumentId { get; set; }

    /// <summary>
    /// Local solids only: themes to build and replace, from <c>plateau.selectionContext</c> <c>featureTypes</c>.
    /// Omit for all six. Unknown or empty explicit selections are refused with <c>PLATEAU_IMPORT_CHOICES_INVALID</c>.
    /// </summary>
    public string[]? FeatureTypes { get; set; }

    /// <summary>
    /// Local solids only: one of <c>plateau.selectionContext</c> <c>geometryModes</c>. Omit for
    /// <c>LightweightExtrusion</c>. <c>LightweightMassOnRelief</c> samples local DEM without importing terrain.
    /// </summary>
    public string? GeometryMode { get; set; }
}

/// <summary>Payload of the <c>plateau.selectionContext</c> request.</summary>
[TsExport]
public sealed class PlateauSelectionContextRequest
{
    /// <summary>The <c>documentId</c> from <c>project.getSnapshot</c>.</summary>
    public string DocumentId { get; set; } = string.Empty;
}

/// <summary>
/// Response of <c>plateau.selectionContext</c>: read-only selection context for the verified project. Location
/// values are null when unknown. Refused with a <c>PLATEAU_SELECTION_*</c> code when the project is no longer active.
/// </summary>
[TsExport]
public sealed class PlateauSelectionContextResponse
{
    public string DocumentId { get; set; } = string.Empty;

    /// <summary>WGS84 latitude of the working project base point, as PLATEAU import places it.</summary>
    public double? Latitude { get; set; }

    /// <summary>WGS84 longitude of the working project base point, as PLATEAU import places it.</summary>
    public double? Longitude { get; set; }

    /// <summary>Approximate station footprint: a GeoJSON FeatureCollection with one lon/lat Polygon, the convex hull of host floor extents.</summary>
    public string? FootprintGeoJson { get; set; }

    /// <summary>Theme codes the local solids import accepts.</summary>
    public string[] FeatureTypes { get; set; } = Array.Empty<string>();

    /// <summary>Geometry codes the local solids import accepts.</summary>
    public string[] GeometryModes { get; set; } = Array.Empty<string>();
}

/// <summary>Payload of the <c>plateau.importGround</c> request.</summary>
[TsExport]
public sealed class PlateauGroundImportRequest
{
    /// <summary>"local" (default) reads Relief (dem) from a local PLATEAU folder; "online" fetches Cesium Ion PLATEAU terrain.</summary>
    public string? Source { get; set; }

    /// <summary>Local PLATEAU folder path (required when <see cref="Source"/> is "local").</summary>
    public string? Path { get; set; }

    /// <summary>Selected tile IDs to read DEM surfaces from (required non-empty when <see cref="Source"/> is "local").</summary>
    public string[]? TileIds { get; set; }

    /// <summary>Grid sampling spacing in metres (defaults to 10 m).</summary>
    public double? GridSpacingMeters { get; set; }

    /// <summary>Sampling radius in metres around the anchor when <see cref="Source"/> is "online" (defaults to 600 m).</summary>
    public double? RadiusMeters { get; set; }

    /// <summary>Optional manual geoid height offset in metres for online ellipsoidal terrain; omits to use EGM2008.</summary>
    public double? GeoidOffsetMeters { get; set; }

    /// <summary>Optional active document identity captured before starting the import.</summary>
    public string? DocumentId { get; set; }
}

/// <summary>Result payload emitted by the <c>plateau.importGround</c> job.</summary>
[TsExport]
public sealed class PlateauGroundImportResponse
{
    public string Mode { get; set; } = "ground";

    public long SurfaceId { get; set; }

    public int PointCount { get; set; }

    public int Replaced { get; set; }

    public double SpacingMeters { get; set; }

    public string Summary { get; set; } = string.Empty;

    public string[] Warnings { get; set; } = Array.Empty<string>();
}

/// <summary>Payload of the <c>gis.export</c> request.</summary>
[TsExport]
public sealed class GisExportRequest
{
    public string Path { get; set; } = string.Empty;

    public string[] Paths { get; set; } = Array.Empty<string>();

    public string BasemapName { get; set; } = string.Empty;

    public string OutputFolder { get; set; } = string.Empty;

    public GisExportFileAssignment[] FileAssignments { get; set; } = Array.Empty<GisExportFileAssignment>();

    public GisExportCategoryColor[] CategoryColors { get; set; } = Array.Empty<GisExportCategoryColor>();
}

/// <summary>One selected GIS file and the Revit level its DXF should be grouped under.</summary>
[TsExport]
public sealed class GisExportFileAssignment
{
    public string Path { get; set; } = string.Empty;

    public long? LevelId { get; set; }

    public string Category { get; set; } = "detail";
}

/// <summary>Editable DXF layer colour for a GIS export category.</summary>
[TsExport]
public sealed class GisExportCategoryColor
{
    public string Category { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;
}

/// <summary>Payload of the <c>gis.exportOptions</c> request.</summary>
[TsExport]
public sealed class GisExportOptionsRequest
{
}

/// <summary>Response of the <c>gis.exportOptions</c> request.</summary>
[TsExport]
public sealed class GisExportOptionsResponse
{
    public GisLevelOption[] Levels { get; set; } = Array.Empty<GisLevelOption>();

    public long? DefaultLevelId { get; set; }
}

/// <summary>One Revit level available for floor-aware GIS DXF export.</summary>
[TsExport]
public sealed class GisLevelOption
{
    public long Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public double ElevationFeet { get; set; }
}

/// <summary>Payload of the <c>plateau.onlineCatalog</c> request.</summary>
[TsExport]
public sealed class PlateauOnlineCatalogRequest
{
}

/// <summary>Payload of the <c>plateau.areaLocation</c> request.</summary>
[TsExport]
public sealed class PlateauAreaLocationRequest
{
    public string AreaCode { get; set; } = string.Empty;
}

/// <summary>Representative map location for a searchable PLATEAU Online area.</summary>
[TsExport]
public sealed class PlateauAreaLocationResponse
{
    public string AreaCode { get; set; } = string.Empty;

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public int Zoom { get; set; }
}

/// <summary>One searchable PLATEAU Online municipality/ward row.</summary>
[TsExport]
public sealed class PlateauOnlineArea
{
    public string Code { get; set; } = string.Empty;
    public string[] Aliases { get; set; } = Array.Empty<string>();
    public string Label { get; set; } = string.Empty;
    public string Prefecture { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string Ward { get; set; } = string.Empty;
    public string DisplayLabel { get; set; } = string.Empty;
    public string CodeLabel { get; set; } = string.Empty;
    public string SearchTokens { get; set; } = string.Empty;
    public bool HasBuildings { get; set; }

    /// <summary>Representative point (bbox center) for plotting the area on the import map; null when unknown.</summary>
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

/// <summary>One area in a multi-municipality suggestion (border-area detection).</summary>
[TsExport]
public sealed class PlateauOnlineSuggestionArea
{
    public string AreaCode { get; set; } = string.Empty;
    public string DisplayLabel { get; set; } = string.Empty;
    public string CodeLabel { get; set; } = string.Empty;
    public double NearestDistanceMeters { get; set; }
}

/// <summary>Project-location based PLATEAU Online area suggestion.</summary>
[TsExport]
public sealed class PlateauOnlineSuggestion
{
    public string AreaCode { get; set; } = string.Empty;
    public string AreaLabel { get; set; } = string.Empty;
    public string DisplayLabel { get; set; } = string.Empty;
    public string CodeLabel { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public PlateauOnlineSuggestionArea[] Areas { get; set; } = Array.Empty<PlateauOnlineSuggestionArea>();
}

/// <summary>Result payload emitted by the <c>plateau.onlineCatalog</c> job.</summary>
[TsExport]
public sealed class PlateauOnlineCatalogResponse
{
    public PlateauOnlineArea[] Areas { get; set; } = Array.Empty<PlateauOnlineArea>();
    public PlateauOnlineSuggestion? Suggestion { get; set; }
    public int AreaCount { get; set; }
    public int DatasetCount { get; set; }
    public string? DocumentId { get; set; }
    public bool DracoAvailable { get; set; }
    public string DracoMessage { get; set; } = string.Empty;
}

/// <summary>Payload of the <c>plateau.onlineGrids</c> request.</summary>
[TsExport]
public sealed class PlateauOnlineGridsRequest
{
    public string AreaCode { get; set; } = string.Empty;
    public string[] AreaCodes { get; set; } = Array.Empty<string>();
}

/// <summary>One selectable online PLATEAU grid cell for an area.</summary>
[TsExport]
public sealed class PlateauOnlineGrid
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Lod { get; set; } = string.Empty;
    public bool? Texture { get; set; }
    public object? Geometry { get; set; }
    public string[] AreaCodes { get; set; } = Array.Empty<string>();
    public string[] AreaLabels { get; set; } = Array.Empty<string>();
    /// <summary>Area codes whose building tileset metadata has a downloadable leaf overlapping this grid.</summary>
    public string[]? BuildingTileAreaCodes { get; set; }
    /// <summary>Area codes whose complete, trusted building tileset metadata has no leaf for this grid.</summary>
    public string[]? NoBuildingTileAreaCodes { get; set; }
    /// <summary>Area codes whose building tileset metadata is inconclusive for this grid.</summary>
    public string[]? UnknownBuildingTileAreaCodes { get; set; }
}

/// <summary>Result payload emitted by the <c>plateau.onlineGrids</c> job.</summary>
[TsExport]
public sealed class PlateauOnlineGridsResponse
{
    public string AreaCode { get; set; } = string.Empty;
    public string AreaLabel { get; set; } = string.Empty;
    public string[] AreaCodes { get; set; } = Array.Empty<string>();
    public string[] AreaLabels { get; set; } = Array.Empty<string>();
    public PlateauOnlineGrid[] Grids { get; set; } = Array.Empty<PlateauOnlineGrid>();
    public int GridCount { get; set; }
    public string DatasetLod { get; set; } = string.Empty;
    public bool? DatasetTexture { get; set; }
}

/// <summary>Selected grids grouped by PLATEAU Online area for multi-municipality imports.</summary>
[TsExport]
public sealed class PlateauOnlineAreaGridSelection
{
    public string AreaCode { get; set; } = string.Empty;
    public string[] GridIds { get; set; } = Array.Empty<string>();
}

/// <summary>Payload of the <c>plateau.onlineImport</c> request.</summary>
[TsExport]
public sealed class PlateauOnlineImportRequest
{
    public string AreaCode { get; set; } = string.Empty;
    public string[] GridIds { get; set; } = Array.Empty<string>();
    public string[] AreaCodes { get; set; } = Array.Empty<string>();
    public PlateauOnlineAreaGridSelection[] AreaSelections { get; set; } = Array.Empty<PlateauOnlineAreaGridSelection>();

    /// <summary>"solids" (default) builds 3D DirectShapes; "dxf" imports a lightweight 2D CAD basemap.</summary>
    public string Mode { get; set; } = "solids";

    /// <summary>Online DXF basemap categories: "buildings", "roads", "landuse".</summary>
    public string[] Categories { get; set; } = Array.Empty<string>();

    /// <summary>Optional active document identity captured before starting the import.</summary>
    public string? DocumentId { get; set; }
}

/// <summary>Per-area result from a multi-area PLATEAU Online import.</summary>
[TsExport]
public sealed class PlateauOnlineImportAreaResult
{
    public string AreaCode { get; set; } = string.Empty;
    public string AreaLabel { get; set; } = string.Empty;
    public int ImportedElements { get; set; }
    public int Groups { get; set; }
    public string[] Warnings { get; set; } = Array.Empty<string>();
}

/// <summary>One searchable municipality that has downloadable CityGML on geospatial.jp (CKAN).</summary>
[TsExport]
public sealed class PlateauCkanArea
{
    public string Code { get; set; } = string.Empty;
    public string DisplayLabel { get; set; } = string.Empty;
    public string CodeLabel { get; set; } = string.Empty;

    /// <summary>Romanized area name (e.g. "Sumida-ku") used to label downloaded folders.</summary>
    public string EnglishName { get; set; } = string.Empty;

    /// <summary>SOH-delimited, lowercased EN/JP/romaji/code token bag (same shape as <see cref="PlateauOnlineArea"/>).</summary>
    public string SearchTokens { get; set; } = string.Empty;

    public double? Latitude { get; set; }
    public double? Longitude { get; set; }

    /// <summary>Available fiscal years for this municipality, newest-first.</summary>
    public string[] Years { get; set; } = Array.Empty<string>();
    public string LatestYear { get; set; } = string.Empty;

    /// <summary>Maps each year to its exact CKAN dataset slug.</summary>
    public Dictionary<string, string> SlugByYear { get; set; } = new();
}

/// <summary>Payload of the <c>plateau.ckanCatalog</c> request.</summary>
[TsExport]
public sealed class PlateauCkanCatalogRequest
{
}

/// <summary>Result payload emitted by the <c>plateau.ckanCatalog</c> job.</summary>
[TsExport]
public sealed class PlateauCkanCatalogResponse
{
    public PlateauCkanArea[] Areas { get; set; } = Array.Empty<PlateauCkanArea>();
    public int AreaCount { get; set; }
}

/// <summary>Payload of the <c>plateau.ckanResources</c> request (one dataset slug).</summary>
[TsExport]
public sealed class PlateauCkanResourcesRequest
{
    public string Slug { get; set; } = string.Empty;
}

/// <summary>One downloadable CityGML resource (a feature/LOD ZIP) within a dataset.</summary>
[TsExport]
public sealed class PlateauCkanResource
{
    public string Id { get; set; } = string.Empty;
    public string FeatureKey { get; set; } = string.Empty;
    public string FeatureLabel { get; set; } = string.Empty;
    public string Lod { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Url { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>True for resources pre-checked in the UI (highest-LOD buildings).</summary>
    public bool DefaultSelected { get; set; }
}

/// <summary>Result payload of the <c>plateau.ckanResources</c> request.</summary>
[TsExport]
public sealed class PlateauCkanResourcesResponse
{
    public string Slug { get; set; } = string.Empty;
    public PlateauCkanResource[] Resources { get; set; } = Array.Empty<PlateauCkanResource>();
}

/// <summary>Payload of the <c>plateau.ckanDownload</c> request.</summary>
[TsExport]
public sealed class PlateauCkanDownloadRequest
{
    public string Code { get; set; } = string.Empty;
    public string? Year { get; set; }
    public string[] ResourceUrls { get; set; } = Array.Empty<string>();

    /// <summary>Optional root folder to save into; empty uses the default app-data downloads folder.</summary>
    public string? DestinationFolder { get; set; }

    /// <summary>Optional romanized area name appended to the package folder, e.g. "Sumida-ku".</summary>
    public string? AreaName { get; set; }

    /// <summary>When true, re-download and overwrite resources already present on disk.</summary>
    public bool? Force { get; set; }

    /// <summary>
    /// Optional mesh codes from a grid coverage check. Sent together with <see cref="ArchiveStamp"/> and exactly one
    /// resource URL, it downloads only those grids into a new partial package. Omit both for the whole resource.
    /// </summary>
    public string[]? MeshIds { get; set; }

    /// <summary>The <c>archiveStamp</c> of the grid coverage check that listed <see cref="MeshIds"/>.</summary>
    public string? ArchiveStamp { get; set; }
}

/// <summary>Payload of the <c>plateau.ckanDownloadCheck</c> request.</summary>
[TsExport]
public sealed class PlateauCkanDownloadCheckRequest
{
    public string Code { get; set; } = string.Empty;
    public string? Year { get; set; }
    public string[] ResourceUrls { get; set; } = Array.Empty<string>();

    /// <summary>Optional root folder to check; empty uses the default app-data downloads folder.</summary>
    public string? DestinationFolder { get; set; }

    /// <summary>Optional romanized area name appended to the package folder, e.g. "Sumida-ku".</summary>
    public string? AreaName { get; set; }

    /// <summary>
    /// When true, also reads the directory of the single selected ZIP through byte ranges and returns the mesh codes
    /// it holds with <see cref="PlateauCkanDownloadCheckResponse.ArchiveStamp"/>. Requires exactly one resource URL.
    /// </summary>
    public bool? InspectMeshes { get; set; }
}

/// <summary>ZIP contents for one mesh code. Not a claim about geographic coverage.</summary>
[TsExport]
public sealed class PlateauCkanMeshCoverage
{
    /// <summary>6- or 8-digit mesh code exactly as found in member names; a parent and its children are separate.</summary>
    public string MeshId { get; set; } = string.Empty;

    /// <summary>Supported PLATEAU theme folders with members for this code, e.g. "bldg", "dem".</summary>
    public string[] Themes { get; set; } = Array.Empty<string>();

    public int FileCount { get; set; }

    /// <summary>Compressed member bytes, without ZIP lookups or protocol overhead.</summary>
    public long CompressedBytes { get; set; }
}

/// <summary>Result of <c>plateau.ckanDownloadCheck</c>: which selected resources already exist locally.</summary>
[TsExport]
public sealed class PlateauCkanDownloadCheckResponse
{
    /// <summary>URLs (from the request) already downloaded in the target folder.</summary>
    public string[] ExistingUrls { get; set; } = Array.Empty<string>();

    /// <summary>With <c>inspectMeshes</c>: the mesh codes the ZIP holds, sorted. Absent otherwise.</summary>
    public PlateauCkanMeshCoverage[]? Meshes { get; set; }

    /// <summary>With <c>inspectMeshes</c>: opaque stamp of the inspected ZIP, URL, code, year, area and destination.</summary>
    public string? ArchiveStamp { get; set; }
}

/// <summary>Result payload emitted by the <c>plateau.ckanDownload</c> job.</summary>
[TsExport]
public sealed class PlateauCkanDownloadResponse
{
    public string FolderPath { get; set; } = string.Empty;
    public int FilesExtracted { get; set; }
    public string[] Warnings { get; set; } = Array.Empty<string>();
}

/// <summary>Result payload emitted by the <c>plateau.onlineImport</c> job.</summary>
[TsExport]
public sealed class PlateauOnlineImportResponse
{
    public string AreaCode { get; set; } = string.Empty;
    public string AreaLabel { get; set; } = string.Empty;
    public int ImportedElements { get; set; }
    public int Groups { get; set; }
    public string Mode { get; set; } = "solids";
    public string Summary { get; set; } = string.Empty;
    public string[] Warnings { get; set; } = Array.Empty<string>();
    public PlateauOnlineImportAreaResult[] AreaResults { get; set; } = Array.Empty<PlateauOnlineImportAreaResult>();
}

/// <summary>Payload of the <c>plateau.context.inspect</c> request.</summary>
[TsExport]
public sealed class PlateauContextInspectRequest
{
    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }
}

/// <summary>One grouped PLATEAU context inventory entry in the open project.</summary>
[TsExport]
public sealed class PlateauContextEntry
{
    public string EntryId { get; set; } = string.Empty;

    public string ContextId { get; set; } = string.Empty;

    public string Layer { get; set; } = string.Empty;

    public string Partition { get; set; } = string.Empty;

    public int Count { get; set; }

    /// <summary>One of <c>original</c>, <c>copy</c>, <c>ambiguous</c> or <c>unreadable</c>.</summary>
    public string Status { get; set; } = string.Empty;

    public string Representation { get; set; } = "unknown";
    public string? LinkStatus { get; set; }
    public string? Lod { get; set; }
    public bool IsProtected { get; set; }
    public string[] ProtectionReasons { get; set; } = Array.Empty<string>();
    public string[] SupportedActions { get; set; } = Array.Empty<string>();
}

[TsExport]
public sealed class PlateauContextEntryActionRequest
{
    public string DocumentId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string EntryId { get; set; } = string.Empty;
}

[TsExport]
public sealed class PlateauContextMutationResponse
{
    public string DocumentId { get; set; } = string.Empty;
    public long PreviousRevision { get; set; }
    public long NewRevision { get; set; }
    public string EntryId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public int AffectedCount { get; set; }
    public bool Undoable { get; set; }
    public string? LinkStatus { get; set; }
    public string Summary { get; set; } = string.Empty;
}

/// <summary>Response of the <c>plateau.context.inspect</c> request.</summary>
[TsExport]
public sealed class PlateauContextInspectResponse
{
    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }

    public PlateauContextEntry[] Entries { get; set; } = Array.Empty<PlateauContextEntry>();

    public int LegacyCount { get; set; }
}

/// <summary>Payload of the <c>plateau.context.select</c> request.</summary>
[TsExport]
public sealed class PlateauContextSelectRequest
{
    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }

    public string EntryId { get; set; } = string.Empty;
}

/// <summary>Response of the <c>plateau.context.select</c> request.</summary>
[TsExport]
public sealed class PlateauContextSelectResponse
{
    public string DocumentId { get; set; } = string.Empty;

    public long Revision { get; set; }

    public int SelectedCount { get; set; }
}

/// <summary>Empty payload of the read-only <c>plateau.cachedPackages</c> request.</summary>
[TsExport]
public sealed class PlateauCachedPackagesRequest
{
}

/// <summary>One extracted PLATEAU CityGML package found in the Kanizu desktop cache.</summary>
[TsExport]
public sealed class PlateauCachedPackage
{
    /// <summary>Five-digit JIS X 0402 municipality code (leading zeroes preserved).</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Four-digit PLATEAU dataset year.</summary>
    public int Year { get; set; }

    /// <summary>Full path to the cached package directory.</summary>
    public string FolderPath { get; set; } = string.Empty;

    /// <summary>Count of extracted, supported CityGML files found under <c>udx</c>.</summary>
    public int FileCount { get; set; }
}

/// <summary>Response of the read-only <c>plateau.cachedPackages</c> request.</summary>
[TsExport]
public sealed class PlateauCachedPackagesResponse
{
    public PlateauCachedPackage[] Packages { get; set; } = Array.Empty<PlateauCachedPackage>();

    public bool Incomplete { get; set; }
}
