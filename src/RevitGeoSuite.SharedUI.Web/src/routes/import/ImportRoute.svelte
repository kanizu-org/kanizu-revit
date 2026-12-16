<script lang="ts">
  import { BridgeError, on, request } from '$lib/bridge/rpc'
  import { JobCancelledError, startJob } from '$lib/bridge/jobs'
  import { onDestroy, onMount, tick, untrack } from 'svelte'
  import { t } from '$lib/i18n'
  import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'
  import LeafletMap from '$lib/ui/LeafletMap.svelte'
  import { readBuildingTileEvidence } from '$lib/plateau/buildingTiles'
  import { DEFAULT_RADIUS_METERS, selectCellsWithinRadius, type RadiusMeters } from '$lib/plateau/radius'
  import { buildLocalImportRequest, readSelectionContext, type FeatureType, type SelectionContext, type SolidGeometry } from '$lib/plateau/selection'
  import { Banner, Button, Progress } from '$lib/kit'
  import { BlockedNotice, StepBar, blocked, narrow, refreshReadiness, stepNumber, workflow } from '$lib/shell'
  import LocalGisTool from './gis/LocalGisTool.svelte'
  import type { GisPhase } from './gis/types'
  import UnitFloorsTool from './unitfloors/UnitFloorsTool.svelte'
  import type { UnitFloorsPhase } from './unitfloors/types'
  import VerticalImportTool from './vertical/VerticalImportTool.svelte'
  import type { VerticalImportPhase } from './vertical/types'
  import StationShellImportTool from './shell/StationShellImportTool.svelte'
  import type { ShellImportPhase } from './shell/types'
  import TemplateReadinessBanner from './TemplateReadinessBanner.svelte'
  import ManageDrawer from './manage/ManageDrawer.svelte'
  import type {
    PlateauOnlineArea,
    PlateauOnlineAreaGridSelection,
    PlateauOnlineCatalogResponse,
    PlateauOnlineGridsResponse,
    PlateauOnlineImportResponse,
    PlateauOnlineSuggestion,
    PlateauCkanArea,
    PlateauCkanCatalogResponse,
    PlateauCkanResource,
    PlateauCkanDownloadResponse,
  } from '$lib/bridge/contracts.generated'

  import type { SourceType, ImportState, OnlineBasemapCategory, RadiusOutcome, SelectionContextStatus } from './steps/types'
  import SourceChooser from './steps/SourceChooser.svelte'
  import TileSelectionOverlay from './steps/TileSelectionOverlay.svelte'
  import LocalOptions from './steps/LocalOptions.svelte'
  import { singleZipResource } from './steps/ckanMeshes'
  import { createCkanMeshController } from './steps/ckanMeshController.svelte'
  import { createCachedPackagesController } from './steps/cachedPackagesController.svelte'
  import OsmOptions from './steps/OsmOptions.svelte'
  import OnlineOptions from './steps/OnlineOptions.svelte'
  import ScanStep from './steps/ScanStep.svelte'
  import SelectStep from './steps/SelectStep.svelte'
  import ImportStep from './steps/ImportStep.svelte'

  /** One whole-file download: what is asked about on disk and what is then downloaded. */
  interface CkanDownloadRequest {
    code: string
    year: string
    areaName: string
    destinationFolder: string
    resourceUrls: string[]
  }

  const onlineBasemapCategoryOptions: { id: OnlineBasemapCategory; label: string; description: string }[] = [
    { id: 'buildings', label: 'Buildings', description: 'Footprints from online 3D Tiles' },
    { id: 'roads', label: 'Roads', description: 'Road areas and linework from MVT' },
    { id: 'landuse', label: 'Land use', description: 'Land-use polygons from MVT' }
  ]

  // Fills {0}/{1}/{2} placeholders in a localized template (keeps language-specific word order).
  function fmt(template: string, ...args: (string | number)[]): string {
    return template.replace(/\{(\d+)\}/g, (_, i) => String(args[Number(i)] ?? ''))
  }

  let step = $state<ImportState>('source')
  let source = $state<SourceType>(null)
  let folderPath = $state<string>('')
  let scanning = $state(false)
  let scanProgress = $state<any>(null)
  let tiles = $state<any[]>([])
  let selectedTiles = $state<Set<string>>(new Set())
  // 'solids' = 3D DirectShapes; 'dxf' = lightweight 2D CAD basemap; 'ground' = native Revit
  // topography from the PLATEAU DEM (local source only for now).
  let geometryMode = $state<'solids' | 'dxf' | 'ground'>('solids')
  // Ground/terrain grid resolution in metres (used when geometryMode === 'ground').
  let groundSpacingMeters = $state(10)
  // Online terrain: radius (m) around the project to fetch, and an optional manual geoid
  // undulation. Left empty, the backend uses the local EGM2008 value at every ground point.
  const onlineGround = $derived(source === 'online' && geometryMode === 'ground')
  const DEFAULT_GROUND_RADIUS_METERS = 600
  let groundRadiusMeters = $state(DEFAULT_GROUND_RADIUS_METERS)
  let groundGeoidOffsetMeters = $state<number | null>(null)
  // Online terrain comes from PLATEAU terrain on Cesium ion unless the user picks the GSI elevation
  // tiles, which need no ion account. Only the user changes it; a failed request never does.
  let groundTerrainSource = $state<'plateau' | 'gsi'>('plateau')
  let onlineBasemapCategories = $state<Set<OnlineBasemapCategory>>(new Set(['buildings', 'roads', 'landuse']))
  let importing = $state(false)
  let importProgress = $state<any>(null)
  let error = $state<string | null>(null)
  // The last import ended because the user cancelled it; `error` then holds what the host said about it.
  let importCancelled = $state(false)
  let onlineCatalogLoading = $state(false)
  let onlineCatalogProgress = $state<any>(null)
  let onlineAreas = $state<PlateauOnlineArea[]>([])
  let onlineSuggestion = $state<PlateauOnlineSuggestion | null>(null)
  let onlineCatalogAutoStarted = $state(false)
  let onlineSuggestionViewKey = $state('')
  let onlineSearchText = $state('')
  let selectedOnlineAreaCodes = $state<Set<string>>(new Set())
  let onlineDracoAvailable = $state(true)
  let onlineDracoMessage = $state('')
  let onlineGridLoading = $state(false)
  let onlineGridProgress = $state<any>(null)

  // Local "download from geospatial.jp" (CKAN) state.
  let ckanAreas = $state<PlateauCkanArea[]>([])
  let ckanCatalogLoading = $state(false)
  let ckanCatalogProgress = $state<any>(null)
  let ckanSearchText = $state('')
  let selectedCkanArea = $state<PlateauCkanArea | null>(null)
  let ckanSelectedYear = $state<string>('')
  let ckanResources = $state<PlateauCkanResource[]>([])
  let ckanResourcesLoading = $state(false)
  let ckanSelectedResourceIds = $state<Set<string>>(new Set())
  let ckanDownloading = $state(false)
  let ckanDownloadProgress = $state<any>(null)
  let ckanUrlInput = $state('')
  // Optional user-chosen save folder (persisted); empty = default app-data downloads folder.
  let ckanDownloadFolder = $state<string>('')
  // Re-download confirmation: shown only when ≥1 selected resource already exists on disk.
  let ckanConfirmVisible = $state(false)
  let ckanExistingUrls = $state<Set<string>>(new Set())
  // True while the whole-file download asks what is already on disk.
  let ckanWholeChecking = $state(false)
  // Raised by every change of area, year, ticked files, save folder or project, and on leaving the
  // options. A check, confirmation or whole download started under an older number is dropped.
  let ckanEpoch = 0
  // The download the confirmation asks about; the banner's buttons send this and nothing else.
  let ckanPendingDownload: CkanDownloadRequest | null = null
  // The latest request for a file list. An answer to an earlier one is dropped.
  let ckanResourcesRequest = 0
  let ckanCatalogRun = 0
  // One scan owns the grids on screen: the one started last. Replies to any other are dropped.
  let scanRun = 0
  // Raised when a scan starts and on leaving the options, so a folder picked before that is not taken.
  let pickerEpoch = 0
  // Grid coverage of the one ticked ZIP and a partial download of some of its grids.
  const ckanMesh = createCkanMeshController({
    context: () => selectedCkanArea && {
      code: selectedCkanArea.code,
      year: ckanSelectedYear,
      areaName: selectedCkanArea.englishName ?? '',
      destinationFolder: ckanDownloadFolder,
      resource: singleZipResource(ckanResources, ckanSelectedResourceIds)
    },
    blocked: () => ckanDownloading || ckanResourcesLoading || ckanWholeChecking || ckanConfirmVisible,
    // The same scan → select → import path as a whole download, on the partial package's own folder.
    onDownloaded: (path) => scanFolder(path)
  })

  // CityGML folders in the Kanizu desktop cache, listed only when asked.
  const cachedPackages = createCachedPackagesController()

  // OSM Buildings import state.
  let osmIonToken = $state<string>(localStorage.getItem('import.osm.ionToken') ?? '')
  let osmRadiusMeters = $state(500)
  let osmMode = $state<'solids' | 'dxf'>('solids')
  let osmImporting = $state(false)
  let osmImportProgress = $state<any>(null)
  let osmImportCancel = $state<(() => void) | null>(null)

  let scanCancel = $state<(() => void) | null>(null)
  let importCancel = $state<(() => void) | null>(null)
  let onlineCatalogCancel = $state<(() => void) | null>(null)
  let onlineGridCancel = $state<(() => void) | null>(null)
  let ckanCatalogCancel = $state<(() => void) | null>(null)
  let ckanDownloadCancel = $state<(() => void) | null>(null)

  let activeDocumentId = $state<string | null>(null)
  let activeDocumentTitle = $state('')
  let documentKnown = false
  // Raised on every project switch. Work started for an earlier project compares it and drops its reply.
  let documentEpoch = 0
  // Said once after a project switch cleared the selection.
  let notice = $state<string | null>(null)

  // What the host says about the confirmed project: where it is, its footprint, and what a local
  // solids import can do. Read once per entry to the Select step and per project; never guessed.
  let selectionContext = $state<SelectionContext | null>(null)
  let contextStatus = $state<SelectionContextStatus>('none')
  let contextDocumentId: string | null = null
  let contextRequest = 0
  let radiusMeters = $state<RadiusMeters>(DEFAULT_RADIUS_METERS)
  let radiusOutcome = $state<RadiusOutcome | null>(null)
  // The user's own changes to the local solids defaults: the first six reported categories checked,
  // the themes added since unchecked, lightweight extrusion. A category in the set had its box flipped.
  let uncheckedFeatureTypes = $state<Set<FeatureType>>(new Set())
  let solidGeometry = $state<SolidGeometry | null>(null)
  // True while the project is confirmed again before an import is sent.
  let submitting = $state(false)
  let disposed = false

  // Keep a reference to the selection the user approved. A new selection during
  // the asynchronous project check needs another press, including a mode change.
  const submission = $derived({
    step, source, folderPath, tiles, selectedTiles, geometryMode, uncheckedFeatureTypes,
    selectionContext, solidGeometry, groundRadiusMeters, groundSpacingMeters,
    groundGeoidOffsetMeters, groundTerrainSource, osmIonToken, selectedOnlineAreaCodes, onlineBasemapCategories
  })

  let mapRef = $state<LeafletMap | null>(null)

  onMount(() => {
    const lastSource = localStorage.getItem('import.lastSource')
    if (lastSource === 'local' || lastSource === 'online' || lastSource === 'osm' || lastSource === 'gis' || lastSource === 'unitfloors' || lastSource === 'vertical' || lastSource === 'shell') {
      source = lastSource
    }
    ckanDownloadFolder = localStorage.getItem('import.ckanDownloadFolder') ?? ''

    // A switch announced while the first read is still out is newer than that read.
    let announced = false
    const offDocumentChanged = on('document.changed', (evt) => {
      announced = true
      setActiveDocument(evt?.documentId || null, evt?.documentTitle ?? '')
    })
    void request('georeference.getCurrentState', {})
      .then((state) => {
        if (!announced && (!documentKnown || activeDocumentId === state.documentId)) {
          setActiveDocument(state.documentId || null, state.documentTitle ?? '')
        }
      })
      .catch(() => {
        // Status bar handles unavailable state; backend still binds the job to its captured document.
      })

    return () => {
      offDocumentChanged()
    }
  })

  // Another project, or none: nothing chosen or started for the previous one may reach this one.
  function setActiveDocument(documentId: string | null, title: string) {
    activeDocumentTitle = documentId ? title : ''
    if (documentKnown && documentId === activeDocumentId) return
    activeDocumentId = documentId
    resetCkanWork()
    cachedPackages.clear()
    groundRadiusMeters = DEFAULT_GROUND_RADIUS_METERS
    groundGeoidOffsetMeters = null
    groundTerrainSource = 'plateau'
    // A failed initial read can leave choices with no confirmed project.
    // Obtain fresh choices once the project is known, even on the first event.
    const initializing = !documentKnown && step !== 'select' && step !== 'import' && !onlineGridLoading
    documentKnown = true
    if (initializing) return
    documentEpoch++

    const cancelled = importing
    if (importing) {
      importCancel?.()
      importCancel = null
      importing = false
    }
    if (onlineGridLoading) {
      stopOnlineGrids()
      selectedOnlineAreaCodes = new Set()
      step = 'preflight'
    }
    if (step === 'import') {
      importProgress = null
      error = null
      step = tiles.length > 0 ? 'select' : 'preflight'
    }
    // The catalog suggestion was worked out from the previous project's location.
    onlineSuggestion = null
    onlineSuggestionViewKey = ''
    uncheckedFeatureTypes = new Set()
    solidGeometry = null
    radiusOutcome = null
    if (selectedTiles.size > 0 || cancelled) {
      notice = cancelled
        ? $t('Import.Selection.ProjectChangedCancelled', 'The active project changed. The selection was cleared and cancellation was requested for the previous import.')
        : $t('Import.Selection.ProjectChanged', 'The active project changed, so the selection was cleared. Check the project, then select again.')
    }
    selectedTiles = new Set()
    // The building tile evidence was read for the previous project's grids. Until they are loaded
    // again every grid is unknown, which blocks nothing.
    if (source === 'online') tiles = tiles.map(({ buildingTiles, ...tile }) => tile)
    loadTilesOnMap()
  }

  function selectSource(type: SourceType) {
    source = type
    if (type) {
      localStorage.setItem('import.lastSource', type)
    }
    if (type === 'online' && onlineAreas.length === 0) {
      onlineCatalogAutoStarted = false
    }
    error = null
    step = 'preflight'
    void checkReadiness()
  }

  // The options open only after a fresh readiness check, never on a result from before.
  let readinessChecked = $state(false)

  async function checkReadiness() {
    readinessChecked = false
    await refreshReadiness()
    readinessChecked = true
  }

  function sourceTitle(): string {
    if (source === 'local') return $t('Import.Step.Preflight', 'Local Folder')
    if (source === 'osm') return $t('Import.Source.OsmBuildings.Title', 'OSM Buildings')
    if (source === 'gis') return $t('Import.Source.Gis.Title', 'Local GIS files')
    if (source === 'unitfloors') return $t('Import.Source.UnitFloors.Title', 'Unit floors from GIS')
    if (source === 'vertical') return $t('Import.Source.VerticalCirculation.Title', 'Vertical circulation from Kanizu')
    if (source === 'shell') return $t('Import.Source.StationShell.Title', 'Station shell from Kanizu')
    return $t('Import.Source.OnlineApi.Title', 'PLATEAU Online / API')
  }

  async function browseFolder() {
    const asked = pickerEpoch
    try {
      const result = await request('dialog.openFolder', {
        initialPath: folderPath,
        title: $t('Import.FolderLabel', 'PLATEAU Folder')
      })
      if (asked !== pickerEpoch) return
      if (result?.path) {
        folderPath = result.path
      }
    } catch (err: any) {
      if (asked !== pickerEpoch) return
      error = err.message || $t('Import.Error.FolderDialog', 'Failed to open folder dialog')
    }
  }

  // The Scan Folder button. A download scans its own folder when it finishes, so it waits for that.
  function startScan() {
    if (scanning || ckanDownloading || ckanMesh.downloading) return
    // The user took another folder: a download still asking what is on disk starts nothing.
    dropCkanDownload()
    void scanFolder(folderPath)
  }

  function stopScan() {
    scanRun++
    scanCancel?.()
    scanCancel = null
    scanning = false
    scanProgress = null
  }

  /** Scans one folder. Its grids are shown together with that folder, and only if no scan started since. */
  async function scanFolder(path: string) {
    if (!path) {
      error = $t('Import.Error.NoFolder', 'Please select a folder first')
      return
    }

    stopScan()
    const run = scanRun
    pickerEpoch++
    folderPath = path
    scanning = true
    error = null
    tiles = []
    selectedTiles = new Set()
    step = 'scan'

    const job = startJob<{ tiles: any[] }>('plateau.scanFolder', { path }, {
      onProgress: (p) => { if (run === scanRun) scanProgress = p }
    })
    scanCancel = job.cancel

    try {
      const result = await job.result
      if (run !== scanRun) return
      folderPath = path
      tiles = result.tiles || []
      scanning = false
      scanCancel = null
      step = 'select'
      await tick()
      if (run === scanRun) loadTilesOnMap(true)
    } catch (err: any) {
      if (run !== scanRun) return
      // A cancel is the user's choice, not a failure: back to the options with nothing from the scan.
      error = err instanceof JobCancelledError ? null : err.message || $t('Import.Error.ScanFailed', 'Scan failed')
      scanning = false
      scanCancel = null
      step = 'preflight'
    }
  }

  function loadTilesOnMap(fitBounds = false) {
    if (!mapRef || tiles.length === 0 || onlineGround) return

    const geoJson = {
      type: 'FeatureCollection',
      features: tiles.map(tile => ({
        type: 'Feature',
        properties: {
          tileId: tile.id,
          featureId: tile.id,
          label: tile.label || tile.id,
          featureCount: tile.featureCount,
          lod: tile.lod,
          fileSize: tile.fileSize,
          areaCodes: tile.areaCodes || [],
          areaLabels: tile.areaLabels || [],
          isSelected: selectedTiles.has(tile.id)
        },
        geometry: tile.geometry
      }))
    }

    mapRef.showFeatureSelectionOverlay(JSON.stringify(geoJson), true, fitBounds)
  }

  function handleTileClick(event: CustomEvent<{ featureId: string }>) {
    if (onlineGround) return
    const tileId = event.detail.featureId
    if (selectedTiles.has(tileId)) {
      selectedTiles.delete(tileId)
    } else {
      selectedTiles.add(tileId)
    }
    selectedTiles = new Set(selectedTiles)
    loadTilesOnMap()
  }

  function handleRectangleSelect(event: CustomEvent<{ featureIds: string[] }>) {
    if (onlineGround) return
    event.detail.featureIds.forEach(id => selectedTiles.add(id))
    selectedTiles = new Set(selectedTiles)
    loadTilesOnMap()
  }

  // An explicit action only: nothing is selected on entry or when the radius choice changes.
  function selectWithinRadius() {
    const centre = selectionContext?.centre
    if (!centre) return
    const ids = selectCellsWithinRadius(tiles, centre, radiusMeters)
    selectedTiles = new Set(ids)
    radiusOutcome = { radiusMeters, count: ids.length, total: tiles.length }
    loadTilesOnMap()
  }

  function toggleFeatureType(code: FeatureType) {
    const next = new Set(uncheckedFeatureTypes)
    if (next.has(code)) next.delete(code)
    else next.add(code)
    uncheckedFeatureTypes = next
  }

  function selectAll() {
    tiles.forEach(tile => selectedTiles.add(tile.id))
    selectedTiles = new Set(selectedTiles)
    loadTilesOnMap()
  }

  function selectNone() {
    selectedTiles.clear()
    selectedTiles = new Set()
    loadTilesOnMap()
  }

  function selectionRefusal(err: unknown) {
    if (!(err instanceof BridgeError)) return null
    switch (err.code) {
      case 'PLATEAU_SELECTION_DOCUMENT_CHANGED':
        return $t('Import.Selection.Error.DocumentChanged', 'The active project changed. Review the selection again.')
      case 'PLATEAU_SELECTION_DOCUMENT_REQUIRED':
        return $t('Import.Selection.Error.DocumentRequired', 'Confirm the active project and review the selection again.')
      case 'PLATEAU_SELECTION_NO_PROJECT':
        return $t('Import.Selection.Error.NoProject', 'Open a Revit project and review the selection again.')
      case 'PLATEAU_IMPORT_CHOICES_INVALID':
        return $t('Import.Selection.Error.InvalidChoices', 'Review the categories and geometry, then try again.')
      default:
        return null
    }
  }

  async function startImport(documentId: string) {
    if (selectedTiles.size === 0) {
      error = $t('Import.Error.NoTiles', 'Please select at least one tile')
      return
    }
    const mode = geometryMode === 'dxf' ? 'dxf' : 'solids'
    const payload = buildLocalImportRequest({
      path: folderPath,
      tileIds: Array.from(selectedTiles),
      mode,
      documentId,
      context: selectionContext,
      unchecked: uncheckedFeatureTypes,
      geometry: solidGeometry
    })
    if (payload.featureTypes?.length === 0) {
      error = $t('Import.Selection.Options.CategoriesEmpty', 'Select at least one category to import.')
      return
    }

    importing = true
    error = null
    importCancelled = false
    importProgress = null
    step = 'import'

    const epoch = documentEpoch
    const job = startJob<{ tilesImported: number; importedElements?: number; groups?: number; mode?: string; summary?: string; warnings?: string[] }>('plateau.importTiles', payload, {
      onProgress: (p) => { if (epoch === documentEpoch) importProgress = p }
    })
    importCancel = job.cancel

    try {
      const result = await job.result
      if (epoch !== documentEpoch) return
      importProgress = { ...importProgress, complete: true, ...result }
      importing = false
    } catch (err: any) {
      if (epoch !== documentEpoch) return
      error = selectionRefusal(err) || err.message || $t('Import.Error.Failed', 'Import failed')
      importCancelled = err instanceof JobCancelledError
      importing = false
    } finally {
      if (epoch === documentEpoch) importCancel = null
    }
  }

  async function startOsmImport() {
    if (!osmIonToken.trim()) {
      error = $t('Import.Osm.Error.NoToken', 'Enter a Cesium Ion access token')
      return
    }

    osmImporting = true
    error = null
    osmImportProgress = null
    localStorage.setItem('import.osm.ionToken', osmIonToken.trim())

    const job = startJob<{ importedElements?: number; groups?: number; summary?: string; warnings?: string[] }>('osm.importBuildings', {
      ionToken: osmIonToken.trim(),
      radiusMeters: osmRadiusMeters,
      mode: osmMode
    }, {
      onProgress: (p) => { osmImportProgress = p }
    })
    osmImportCancel = job.cancel

    try {
      const result = await job.result
      osmImportProgress = { ...osmImportProgress, complete: true, ...result }
      osmImporting = false
    } catch (err: any) {
      error = err.message || $t('Import.Osm.Error.Failed', 'OSM Buildings import failed')
      osmImporting = false
    } finally {
      osmImportCancel = null
    }
  }

  /**
   * Asks Revit which project is open right now. A project other than the one this page was working
   * for is a switch: the selection is cleared and nothing is sent.
   */
  async function confirmProject(): Promise<string | null> {
    const expected = activeDocumentId
    try {
      const state = await request('georeference.getCurrentState', {})
      const current = state?.documentId || null
      // A switch announced while the question was out already cleared the selection.
      if (disposed || activeDocumentId !== expected) return null
      setActiveDocument(current, state?.documentTitle ?? '')
      return current && (expected === null || current === expected) ? current : null
    } catch {
      return null
    }
  }

  // Dispatches the "select" step's primary button to the right import based on source + mode.
  async function runImport() {
    if (submitting || importing) return
    const reviewed = submission
    const epoch = documentEpoch
    submitting = true
    error = null
    const documentId = await confirmProject()
    submitting = false
    if (disposed || epoch !== documentEpoch) return
    if (reviewed !== submission) {
      if (step === reviewed.step) error = $t('Import.Selection.Error.Changed', 'Review the new selection and start the import again.')
      return
    }
    if (!documentId) {
      if (!notice) error = $t('Import.Selection.Error.ProjectUnconfirmed', 'The active project could not be confirmed, so nothing was sent to Revit. Try again.')
      return
    }
    notice = null

    if (geometryMode === 'ground') {
      void startGroundImport(documentId)
    } else if (source === 'online') {
      void startOnlineImport(documentId)
    } else {
      void startImport(documentId)
    }
  }

  async function startGroundImport(documentId: string) {
    // Local ground needs selected dem tiles; online terrain uses a radius around the project.
    if (source === 'local' && selectedTiles.size === 0) {
      error = $t('Import.Error.NoTiles', 'Please select at least one tile')
      return
    }

    importing = true
    error = null
    importCancelled = false
    importProgress = null
    step = 'import'

    // GSI heights are already elevations and need no ion account, so that request carries the extent
    // and the project only: no folder, grids, ion token or geoid offset.
    const gsi = source === 'online' && groundTerrainSource === 'gsi'
    const payload = gsi
      ? {
          source: 'gsi',
          radiusMeters: groundRadiusMeters,
          gridSpacingMeters: groundSpacingMeters,
          documentId
        }
      : source === 'online'
      ? {
          source: 'online',
          radiusMeters: groundRadiusMeters,
          gridSpacingMeters: groundSpacingMeters,
          ...(typeof groundGeoidOffsetMeters === 'number' && Number.isFinite(groundGeoidOffsetMeters)
            ? { geoidOffsetMeters: groundGeoidOffsetMeters }
            : {}),
          ...(osmIonToken.trim() ? { ionToken: osmIonToken.trim() } : {}),
          documentId
        }
      : {
          source: 'local',
          path: folderPath,
          tileIds: Array.from(selectedTiles),
          gridSpacingMeters: groundSpacingMeters,
          documentId
        }

    if (source === 'online' && !gsi && osmIonToken.trim()) {
      localStorage.setItem('import.osm.ionToken', osmIonToken.trim())
    }

    const epoch = documentEpoch
    const job = startJob<{ surfaceId?: number; pointCount?: number; replaced?: number; spacingMeters?: number; summary?: string; warnings?: string[] }>('plateau.importGround', payload, {
      onProgress: (p) => { if (epoch === documentEpoch) importProgress = p }
    })
    importCancel = job.cancel

    try {
      const result = await job.result
      if (epoch !== documentEpoch) return
      importProgress = { ...importProgress, complete: true, ...result }
      importing = false
    } catch (err: any) {
      if (epoch !== documentEpoch) return
      error = err.message || $t('Import.Error.GroundFailed', 'Ground import failed')
      importCancelled = err instanceof JobCancelledError
      importing = false
    } finally {
      if (epoch === documentEpoch) importCancel = null
    }
  }

  async function loadOnlineCatalog() {
    if (onlineCatalogLoading) return

    onlineCatalogLoading = true
    onlineCatalogProgress = null
    error = null
    let suggestionToLoad: PlateauOnlineSuggestion | null = null

    const epoch = documentEpoch
    const job = startJob<PlateauOnlineCatalogResponse>(
      'plateau.onlineCatalog',
      {},
      { onProgress: (p) => { onlineCatalogProgress = p } }
    )
    onlineCatalogCancel = job.cancel

    try {
      const result = await job.result
      onlineAreas = result.areas || []
      // The areas hold for any project; the suggestion only for the project it was worked out from.
      // The initial read can fail or arrive after the catalog. Bind the suggestion
      // to its own project before loading any grids, so a switch cancels the load.
      if (!documentKnown && epoch === documentEpoch && result.documentId) {
        setActiveDocument(result.documentId, '')
      }
      const forThisProject = epoch === documentEpoch && result.documentId === activeDocumentId && !!activeDocumentId
      onlineSuggestion = forThisProject ? (result.suggestion ?? null) : null
      suggestionToLoad = onlineSuggestion
      selectedOnlineAreaCodes = new Set()
      onlineDracoAvailable = result.dracoAvailable
      onlineDracoMessage = result.dracoMessage || ''
      tiles = []
      selectedTiles = new Set()
    } catch (err: any) {
      error = err.message || $t('Import.Online.Error.Catalog', 'Failed to load PLATEAU online catalog')
    } finally {
      onlineCatalogLoading = false
      onlineCatalogCancel = null
    }

    const suggestionAreaCodes = getSuggestionAreaCodes(suggestionToLoad)
    if (suggestionAreaCodes.length > 0 && source === 'online') {
      await loadOnlineGrids(suggestionAreaCodes)
    }
  }

  function getSuggestionAreaCodes(suggestion: PlateauOnlineSuggestion | null): string[] {
    const codes = (suggestion?.areas || [])
      .map(area => area.areaCode)
      .filter(Boolean)

    if (codes.length === 0 && suggestion?.areaCode) {
      codes.push(suggestion.areaCode)
    }

    return Array.from(new Set(codes))
  }

  function stopOnlineGrids() {
    onlineGridCancel?.()
    onlineGridCancel = null
    onlineGridLoading = false
    onlineGridProgress = null
  }

  async function loadOnlineGrids(areaCodeOrCodes: string | string[]) {
    const areaCodes = (Array.isArray(areaCodeOrCodes) ? areaCodeOrCodes : [areaCodeOrCodes])
      .map(code => code?.trim() ?? '')
      .filter(Boolean)
    const distinctAreaCodes = Array.from(new Set(areaCodes))
    if (distinctAreaCodes.length === 0) return

    selectedOnlineAreaCodes = new Set(distinctAreaCodes)
    onlineGridLoading = true
    onlineGridProgress = null
    error = null
    tiles = []
    selectedTiles = new Set()
    step = 'scan'

    const job = startJob<PlateauOnlineGridsResponse>(
      'plateau.onlineGrids',
      { areaCode: distinctAreaCodes[0], areaCodes: distinctAreaCodes },
      { onProgress: (p) => { if (onlineGridCancel === job.cancel) onlineGridProgress = p } }
    )
    onlineGridCancel = job.cancel

    try {
      const result = await job.result
      if (onlineGridCancel !== job.cancel) return
      tiles = (result.grids || []).map(grid => ({
        id: grid.id,
        label: buildOnlineGridLabel(grid.id, grid.label || grid.id, grid.areaCodes || []),
        lod: grid.lod || result.datasetLod,
        texture: grid.texture ?? result.datasetTexture,
        geometry: grid.geometry,
        areaCodes: grid.areaCodes || [],
        areaLabels: grid.areaLabels || [],
        buildingTiles: readBuildingTileEvidence(grid)
      }))
      selectedOnlineAreaCodes = new Set(result.areaCodes?.length ? result.areaCodes : distinctAreaCodes)
      onlineGridLoading = false
      step = 'select'
      await tick()
      loadTilesOnMap(true)
    } catch (err: any) {
      if (onlineGridCancel !== job.cancel) return
      error = err.message || $t('Import.Online.Error.Grids', 'Failed to load PLATEAU online grids')
      onlineGridLoading = false
      step = 'preflight'
    } finally {
      if (onlineGridCancel === job.cancel) onlineGridCancel = null
    }
  }

  function buildOnlineGridLabel(gridId: string, label: string, areaCodes: string[]): string {
    if (areaCodes.length <= 1) return label || gridId
    return `${label || gridId} · ${areaCodes.length}`
  }

  function toggleOnlineBasemapCategory(category: OnlineBasemapCategory) {
    const next = new Set(onlineBasemapCategories)
    if (next.has(category)) {
      if (next.size === 1) return
      next.delete(category)
    } else {
      next.add(category)
    }
    onlineBasemapCategories = next
  }

  async function startOnlineImport(documentId: string) {
    if (selectedOnlineAreaCodes.size === 0) {
      error = $t('Import.Online.Error.NoArea', 'Please select a PLATEAU area')
      return
    }
    if (selectedTiles.size === 0) {
      error = $t('Import.Online.Error.NoGrids', 'Please select at least one PLATEAU grid')
      return
    }
    const requiresDraco = geometryMode === 'solids' || onlineBasemapCategories.has('buildings')
    if (requiresDraco && !onlineDracoAvailable) {
      error = onlineDracoMessage || $t('Import.Online.DracoUnavailable', 'Draco mesh decoder is not available')
      return
    }

    const areaSelections = buildOnlineAreaSelections()
    if (areaSelections.length === 0) {
      error = $t('Import.Online.Error.NoGrids', 'Please select at least one PLATEAU grid')
      return
    }

    importing = true
    error = null
    importCancelled = false
    importProgress = null
    step = 'import'

    const epoch = documentEpoch
    const job = startJob<PlateauOnlineImportResponse>(
      'plateau.onlineImport',
      {
        areaCode: areaSelections[0].areaCode,
        areaCodes: areaSelections.map(selection => selection.areaCode),
        gridIds: Array.from(selectedTiles),
        areaSelections,
        mode: geometryMode,
        categories: geometryMode === 'dxf' ? Array.from(onlineBasemapCategories) : ['buildings'],
        documentId
      },
      { onProgress: (p) => { if (epoch === documentEpoch) importProgress = p } }
    )
    importCancel = job.cancel

    try {
      const result = await job.result
      if (epoch !== documentEpoch) return
      importProgress = {
        ...importProgress,
        complete: true,
        importedElements: result.importedElements,
        groups: result.groups,
        mode: result.mode,
        summary: result.summary,
        warnings: result.warnings || [],
        areaLabel: result.areaLabel,
        areaResults: result.areaResults || []
      }
      importing = false
    } catch (err: any) {
      if (epoch !== documentEpoch) return
      error = err.message || $t('Import.Online.Error.Import', 'Online import failed')
      importCancelled = err instanceof JobCancelledError
      importing = false
    } finally {
      if (epoch === documentEpoch) importCancel = null
    }
  }

  function buildOnlineAreaSelections(): PlateauOnlineAreaGridSelection[] {
    return Array.from(selectedOnlineAreaCodes)
      .map(areaCode => ({
        areaCode,
        gridIds: tiles
          .filter(tile => selectedTiles.has(tile.id) && (tile.areaCodes || []).includes(areaCode))
          .map(tile => tile.id)
      }))
      .filter(selection => selection.gridIds.length > 0)
  }

  function goBack() {
    if (step === 'preflight') {
      onlineCatalogCancel?.()
      onlineCatalogLoading = false
      leaveLocalOptions()
      step = 'source'
      source = null
    } else if (step === 'scan') {
      stopOnlineGrids()
      stopScan()
      step = 'preflight'
    } else if (step === 'select') {
      backToOptions()
    } else if (step === 'import') {
      error = null
      importProgress = null
      step = tiles.length > 0 ? 'select' : 'preflight'
    }
  }

  // Dismiss the completion result and return to the source picker.
  function resetImport() {
    importProgress = null
    error = null
    importing = false
    tiles = []
    selectedTiles = new Set()
    selectedOnlineAreaCodes = new Set()
    onlineGridLoading = false
    onlineGridProgress = null
    source = null
    step = 'source'
  }

  function backToOptions() {
    step = 'preflight'
    tiles = []
    selectedTiles = new Set()
    selectedOnlineAreaCodes = new Set()
  }

  // Runs the same import again with the same selection after a failure or a cancel.
  function retryImport() {
    error = null
    importCancelled = false
    void runImport()
  }

  // ─── Local "download from geospatial.jp" (CKAN) ────────────────────────────
  async function loadCkanCatalog() {
    if (ckanCatalogLoading) return
    ckanCatalogLoading = true
    ckanCatalogProgress = null
    error = null

    const run = ++ckanCatalogRun
    const job = startJob<PlateauCkanCatalogResponse>('plateau.ckanCatalog', {}, {
      onProgress: (p) => { if (run === ckanCatalogRun) ckanCatalogProgress = p }
    })
    ckanCatalogCancel = job.cancel

    try {
      const result = await job.result
      if (run !== ckanCatalogRun) return
      ckanAreas = result.areas || []
    } catch (err: any) {
      if (run !== ckanCatalogRun) return
      error = err.message || $t('Import.Download.Error.Catalog', 'Failed to load the geospatial.jp dataset catalog')
    }
    ckanCatalogLoading = false
    ckanCatalogCancel = null
  }

  // Forgets a whole download wherever it stands: asking what is on disk, waiting for the user's
  // answer, or running. A running one is asked to stop; whatever it still sends is dropped.
  function dropCkanDownload() {
    ckanEpoch++
    ckanPendingDownload = null
    ckanConfirmVisible = false
    ckanWholeChecking = false
    ckanDownloadCancel?.()
    ckanDownloadCancel = null
    ckanDownloading = false
    ckanDownloadProgress = null
  }

  // The area, year, ticked files, save folder or project changed: nothing asked or started for the
  // earlier ones may show or send anything.
  function resetCkanWork() {
    ckanMesh.clear()
    dropCkanDownload()
  }

  // Back to the source list, or the page closing: end what the options started.
  function leaveLocalOptions() {
    pickerEpoch++
    stopScan()
    ckanCatalogRun++
    ckanCatalogCancel?.()
    ckanCatalogCancel = null
    ckanCatalogLoading = false
    ckanCatalogProgress = null
    // A file list that never arrived leaves no dataset to come back to.
    if (ckanResourcesLoading) clearCkanSelection()
    // A finished look at a ZIP stays for the way back; one still running, or a grid download, ends.
    if (ckanMesh.busy) ckanMesh.clear()
    dropCkanDownload()
  }

  let ckanFilteredAreas = $derived.by(() => {
    const tokens = ckanSearchText.trim().toLowerCase().split(/\s+/).filter(Boolean)
    if (tokens.length === 0) return ckanAreas.slice(0, 40)
    return ckanAreas.filter(area => tokens.every(token => area.searchTokens.indexOf(token) >= 0)).slice(0, 60)
  })

  async function selectCkanArea(area: PlateauCkanArea) {
    selectedCkanArea = area
    ckanSelectedYear = area.latestYear
    await loadCkanResources()
  }

  // Lists the files of the selected area and year. The list of another area or year is never shown
  // under this one: it is emptied first, and an answer to an earlier request is dropped.
  async function loadCkanResources() {
    const asked = ++ckanResourcesRequest
    resetCkanWork()
    ckanResources = []
    ckanSelectedResourceIds = new Set()
    ckanResourcesLoading = false
    const slug = selectedCkanArea?.slugByYear[ckanSelectedYear]
    if (!slug) return

    ckanResourcesLoading = true
    error = null
    try {
      const result = await request('plateau.ckanResources', { slug })
      if (asked !== ckanResourcesRequest) return
      ckanResources = result.resources || []
      ckanSelectedResourceIds = new Set(ckanResources.filter(r => r.defaultSelected).map(r => r.id))
    } catch (err: any) {
      if (asked !== ckanResourcesRequest) return
      error = err.message || $t('Import.Download.Error.Resources', 'Failed to load dataset resources')
    }
    ckanResourcesLoading = false
  }

  function changeCkanYear(year: string) {
    if (year === ckanSelectedYear) return
    ckanSelectedYear = year
    void loadCkanResources()
  }

  function toggleCkanResource(id: string) {
    const next = new Set(ckanSelectedResourceIds)
    if (next.has(id)) next.delete(id)
    else next.add(id)
    ckanSelectedResourceIds = next
    resetCkanWork()
  }

  let ckanSelectedSize = $derived(
    ckanResources
      .filter(r => ckanSelectedResourceIds.has(r.id))
      .reduce((sum, r) => sum + (r.sizeBytes || 0), 0)
  )

  function formatBytes(bytes: number): string {
    if (!bytes || bytes <= 0) return '—'
    if (bytes >= 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`
    if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
    if (bytes >= 1024) return `${(bytes / 1024).toFixed(0)} KB`
    return `${bytes} B`
  }

  function titleizeRomaji(romaji: string): string {
    if (!romaji) return ''
    return romaji.charAt(0).toUpperCase() + romaji.slice(1)
  }

  // Accepts a full geospatial.jp dataset URL or a bare "plateau-13113-shibuya-ku-2023" slug.
  function parseCkanSlug(input: string): { slug: string; code: string; romaji: string; year: string } | null {
    const match = (input || '').trim().match(/plateau-(\d{5})-(.+?)-(\d{4})/)
    if (!match) return null
    return { slug: match[0], code: match[1], romaji: match[2], year: match[3] }
  }

  async function useCkanUrl() {
    const parsed = parseCkanSlug(ckanUrlInput)
    if (!parsed) {
      error = $t('Import.Download.Error.BadUrl', 'Enter a valid geospatial.jp PLATEAU dataset URL or slug.')
      return
    }
    selectedCkanArea = {
      code: parsed.code,
      displayLabel: parsed.slug,
      codeLabel: parsed.code,
      englishName: titleizeRomaji(parsed.romaji),
      searchTokens: '',
      latitude: undefined,
      longitude: undefined,
      years: [parsed.year],
      latestYear: parsed.year,
      slugByYear: { [parsed.year]: parsed.slug }
    } as PlateauCkanArea
    ckanSelectedYear = parsed.year
    await loadCkanResources()
  }

  function clearCkanSelection() {
    ckanResourcesRequest++
    ckanResourcesLoading = false
    resetCkanWork()
    selectedCkanArea = null
    ckanResources = []
    ckanSelectedResourceIds = new Set()
    ckanSelectedYear = ''
  }

  async function chooseCkanFolder() {
    const asked = pickerEpoch
    // The folder buttons are off while a download runs, so an answer that comes then is not taken either.
    const stale = () => asked !== pickerEpoch || ckanDownloading || ckanMesh.downloading
    try {
      const result = await request('dialog.openFolder', {
        initialPath: ckanDownloadFolder,
        title: $t('Import.Download.SaveTo', 'Save downloads to')
      })
      if (stale()) return
      if (result?.path) {
        ckanDownloadFolder = result.path
        localStorage.setItem('import.ckanDownloadFolder', result.path)
        resetCkanWork()
      }
    } catch (err: any) {
      if (stale()) return
      error = err.message || $t('Import.Error.FolderDialog', 'Failed to open folder dialog')
    }
  }

  function resetCkanFolder() {
    ckanDownloadFolder = ''
    localStorage.removeItem('import.ckanDownloadFolder')
    resetCkanWork()
  }

  // The package subfolder the download creates, e.g. "13107-2025 (Sumida-ku)".
  function ckanFolderName(area: PlateauCkanArea | null): string {
    if (!area) return ''
    const base = `${area.code}-${ckanSelectedYear}`
    return area.englishName ? `${base} (${area.englishName})` : base
  }

  // What the download will produce: "<chosen folder>\<folder name>", or the default app-data folder.
  let ckanDestinationDisplay = $derived.by(() => {
    const folderName = ckanFolderName(selectedCkanArea)
    if (!ckanDownloadFolder) {
      const label = $t('Import.Download.DefaultLocation', 'Default app-data folder')
      return folderName ? `${label} · ${folderName}` : label
    }
    if (!selectedCkanArea) return ckanDownloadFolder
    const sep = ckanDownloadFolder.includes('/') && !ckanDownloadFolder.includes('\\') ? '/' : '\\'
    return `${ckanDownloadFolder.replace(/[\\/]+$/, '')}${sep}${folderName}`
  })

  // Resources already on disk among the current selection (for the re-download prompt).
  let ckanExistingResources = $derived(ckanResources.filter(r => ckanSelectedResourceIds.has(r.id) && ckanExistingUrls.has(r.url)))
  let ckanNewSelectedCount = $derived(ckanSelectedResourceIds.size - ckanExistingResources.length)

  // Asks what is already on disk, then downloads. What is asked about and what is downloaded are
  // the same request, read once here; a change in between ends it.
  async function startCkanDownload() {
    if (ckanWholeChecking || ckanDownloading || ckanResourcesLoading || ckanMesh.busy) return
    if (!selectedCkanArea || ckanSelectedResourceIds.size === 0) {
      error = $t('Import.Download.Error.NoResources', 'Select at least one dataset resource to download.')
      return
    }
    dropCkanDownload()
    const epoch = ckanEpoch
    const wanted: CkanDownloadRequest = {
      code: selectedCkanArea.code,
      year: ckanSelectedYear,
      areaName: selectedCkanArea.englishName ?? '',
      destinationFolder: ckanDownloadFolder,
      resourceUrls: ckanResources.filter(r => ckanSelectedResourceIds.has(r.id)).map(r => r.url)
    }

    // Warn only if one or more selected resources already exist in the target folder.
    ckanWholeChecking = true
    let existingUrls: string[] = []
    try {
      const check = await request('plateau.ckanDownloadCheck', wanted)
      existingUrls = check.existingUrls ?? []
    } catch {
      // If the check fails, don't block — fall through to a normal download.
    }
    if (epoch !== ckanEpoch) return
    ckanWholeChecking = false

    if (existingUrls.length > 0) {
      ckanExistingUrls = new Set(existingUrls)
      ckanPendingDownload = wanted
      ckanConfirmVisible = true
      return
    }
    await downloadCkan(wanted, false)
  }

  // The answer to the re-download question, for the download that question was about.
  async function runCkanDownload(force: boolean) {
    const wanted = ckanConfirmVisible ? ckanPendingDownload : null
    ckanConfirmVisible = false
    ckanPendingDownload = null
    if (wanted) await downloadCkan(wanted, force)
  }

  async function downloadCkan(wanted: CkanDownloadRequest, force: boolean) {
    if (ckanDownloading || ckanMesh.busy) return
    const epoch = ckanEpoch
    ckanDownloading = true
    ckanDownloadProgress = null
    error = null

    const job = startJob<PlateauCkanDownloadResponse>('plateau.ckanDownload', {
      code: wanted.code,
      year: wanted.year,
      resourceUrls: wanted.resourceUrls,
      destinationFolder: wanted.destinationFolder,
      areaName: wanted.areaName,
      force
    }, { onProgress: (p) => { if (epoch === ckanEpoch) ckanDownloadProgress = p } })
    ckanDownloadCancel = job.cancel

    let downloaded: string
    try {
      const result = await job.result
      if (epoch !== ckanEpoch) return
      downloaded = result.folderPath
    } catch (err: any) {
      if (epoch !== ckanEpoch) return
      error = err.message || $t('Import.Download.Error.Download', 'Download failed')
      ckanDownloading = false
      ckanDownloadCancel = null
      return
    }
    ckanDownloading = false
    ckanDownloadCancel = null
    // Flow straight into the existing scan → select → import pipeline.
    await scanFolder(downloaded)
  }

  let selectedCount = $derived(selectedTiles.size)
  // Only what Revit reported. The number of selected or imported grids is not a number of objects.
  let importedCount = $derived<number | null>(importProgress?.featuresImported ?? importProgress?.importedElements ?? null)
  let activeOnlineAreas = $derived(
    onlineAreas.filter(area => selectedOnlineAreaCodes.has(area.code))
  )
  let suggestedOnlineAreaCodes = $derived(new Set(getSuggestionAreaCodes(onlineSuggestion)))
  let filteredOnlineAreas = $derived.by(() => {
    const buildingAreas = onlineAreas.filter(area => area.hasBuildings)
    const prioritizeSuggestion = (areas: PlateauOnlineArea[]) => {
      if (suggestedOnlineAreaCodes.size === 0) return areas
      return areas.slice().sort((a, b) => {
        const aSuggested = suggestedOnlineAreaCodes.has(a.code)
        const bSuggested = suggestedOnlineAreaCodes.has(b.code)
        if (aSuggested === bSuggested) return 0
        return aSuggested ? -1 : 1
      })
    }
    const tokens = onlineSearchText
      .trim()
      .toLowerCase()
      .split(/\s+/)
      .filter(Boolean)
    if (tokens.length === 0) return prioritizeSuggestion(buildingAreas).slice(0, 40)
    return prioritizeSuggestion(buildingAreas
      .filter(area => tokens.every(token => area.searchTokens.indexOf(token) >= 0))
    ).slice(0, 60)
  })

  // Map pins are not capped like the list: show every importable area that has a centroid, filtered
  // by the same search text so the map and list stay in sync.
  let onlineMapAreas = $derived.by(() => {
    const withCoords = onlineAreas
      .filter(area => area.hasBuildings)
      .map(area => {
        if (onlineSuggestion && area.code === onlineSuggestion.areaCode) {
          return {
            ...area,
            latitude: onlineSuggestion.latitude,
            longitude: onlineSuggestion.longitude
          }
        }
        return area
      })
      .filter(area => typeof area.latitude === 'number' && typeof area.longitude === 'number')
    const tokens = onlineSearchText.trim().toLowerCase().split(/\s+/).filter(Boolean)
    if (tokens.length === 0) return withCoords
    return withCoords.filter(area => tokens.every(token => area.searchTokens.indexOf(token) >= 0))
  })

  function handleAreaClick(event: CustomEvent<{ code: string }>) {
    loadOnlineGrids(event.detail.code)
  }

  function removeOnlineArea(areaCode: string) {
    if (!selectedOnlineAreaCodes.has(areaCode)) return

    const nextAreaCodes = new Set(selectedOnlineAreaCodes)
    nextAreaCodes.delete(areaCode)
    selectedOnlineAreaCodes = nextAreaCodes

    tiles = tiles
      .map(tile => {
        const areaCodes = (tile.areaCodes || []).filter((code: string) => code !== areaCode)
        const areaLabels = (tile.areaLabels || []).filter((_: string, index: number) => (tile.areaCodes || [])[index] !== areaCode)
        return {
          ...tile,
          areaCodes,
          areaLabels,
          label: buildOnlineGridLabel(tile.id, tile.id, areaCodes)
        }
      })
      .filter(tile => (tile.areaCodes || []).length > 0)

    selectedTiles = new Set(Array.from(selectedTiles).filter(id => tiles.some(tile => tile.id === id)))

    if (nextAreaCodes.size === 0) {
      step = 'preflight'
      tiles = []
      selectedTiles = new Set()
    } else {
      loadTilesOnMap(true)
    }
  }

  $effect(() => {
    if (
      source === 'online'
      && step === 'preflight'
      && readinessChecked
      && !$blocked
      && onlineAreas.length === 0
      && !onlineCatalogLoading
      && !onlineCatalogAutoStarted
    ) {
      onlineCatalogAutoStarted = true
      void loadOnlineCatalog()
    }
  })

  // While browsing the online catalog, paint municipality pins on the map; once an area is picked
  // (grids shown) or we leave online browse, clear them. Grid cells and pins never coexist.
  $effect(() => {
    if (!mapRef) return
    if (source === 'online' && step === 'preflight' && onlineAreas.length > 0) {
      mapRef.clearFeatureSelectionOverlay()
      mapRef.showSelectableAreas(onlineMapAreas.map(area => ({
        code: area.code,
        latitude: area.latitude as number,
        longitude: area.longitude as number,
        label: area.displayLabel,
        selected: selectedOnlineAreaCodes.has(area.code)
      })))
    } else {
      mapRef.clearSelectableAreas()
    }
  })

  $effect(() => {
    if (!mapRef || source !== 'online' || step !== 'preflight' || !onlineSuggestion) return

    const key = `${onlineSuggestion.areaCode}:${onlineSuggestion.latitude}:${onlineSuggestion.longitude}`
    if (onlineSuggestionViewKey === key) return

    onlineSuggestionViewKey = key
    mapRef.setView(onlineSuggestion.latitude, onlineSuggestion.longitude, 11)
  })

  // ─── Select step: project context ───────────────────────────────────────────
  // The context stays for the import that follows the selection, so a retry sends the same choices.
  $effect(() => {
    const selecting = (step === 'select' || step === 'import') && (source === 'local' || source === 'online')
    const documentId = selecting ? activeDocumentId : null
    untrack(() => readContextFor(documentId))
  })

  // Reads the context once for a project. Leaving the selection or changing project forgets it.
  function readContextFor(documentId: string | null) {
    if (documentId === contextDocumentId) return
    contextDocumentId = documentId
    const mine = ++contextRequest
    selectionContext = null
    radiusOutcome = null
    if (!documentId) {
      contextStatus = 'none'
      return
    }

    contextStatus = 'loading'
    request('plateau.selectionContext', { documentId })
      .then((reply) => {
        if (mine !== contextRequest) return
        selectionContext = readSelectionContext(reply, documentId)
        contextStatus = selectionContext ? 'ready' : 'unavailable'
      })
      .catch((err) => {
        if (mine !== contextRequest) return
        contextStatus = 'unavailable'
        const refusal = selectionRefusal(err)
        if (refusal) notice = refusal
      })
  }

  // The project coordinate system as the status bar names it, read from the frame's snapshot for this page's
  // project only: undefined while no snapshot of it is read, null when the project has none.
  const projectCrs = $derived.by<string | null | undefined>(() => {
    const snapshot = $projectSnapshot
    if (!activeDocumentId || !hasProject(snapshot) || snapshot.documentId !== activeDocumentId) return undefined
    return snapshot.crsEpsg != null ? formatCrsLabel(snapshot.crsEpsg, $t) : null
  })
  const contextCrsMissing = $derived((source === 'local' || source === 'online') && projectCrs === null)

  // What the radius found holds only for the grids and the radius it was asked about.
  $effect(() => {
    void tiles
    void radiusMeters
    untrack(() => {
      if (radiusOutcome && (radiusOutcome.radiusMeters !== radiusMeters || radiusOutcome.total !== tiles.length)) radiusOutcome = null
    })
  })

  // Online ground samples a separate extent. Keep the grid selection for
  // switching back to buildings or DXF, with no active grid layer on terrain.
  $effect(() => {
    if (!mapRef || source !== 'online' || step !== 'select') return
    if (onlineGround) mapRef.clearFeatureSelectionOverlay()
    else untrack(() => loadTilesOnMap())
  })

  // The footprint, the project base point and the radius ring are context on the map: drawn only
  // from what the host reported, never clickable, and gone when there is nothing to report.
  $effect(() => {
    if (!mapRef) return
    const context = step === 'select' ? selectionContext : null
    const centre = context?.centre ?? null

    if (context?.footprint) mapRef.showContextOutline(context.footprint)
    else mapRef.clearContextOutline()

    if (centre) {
      mapRef.showReferenceMarkers([{
        latitude: centre.latitude,
        longitude: centre.longitude,
        title: $t('Import.Selection.Map.ProjectBasePoint', 'Project base point'),
        kind: 'projectBasePoint'
      }])
      if (onlineGround) mapRef.clearRadiusRing()
      else mapRef.showRadiusRing(centre.latitude, centre.longitude, radiusMeters)
    } else {
      mapRef.clearReferenceMarkers()
      mapRef.clearRadiusRing()
    }
  })

  // ─── Frame: steps in the sidebar, map or sheet ──────────────────────────────
  let gisPhase = $state<GisPhase>('options')
  let floorsPhase = $state<UnitFloorsPhase>('options')
  let verticalPhase = $state<VerticalImportPhase>('options')
  let shellPhase = $state<ShellImportPhase>('options')
  let unitFloorsToolRef = $state<UnitFloorsTool | null>(null)
  let verticalImportToolRef = $state<VerticalImportTool | null>(null)
  let shellImportToolRef = $state<StationShellImportTool | null>(null)
  // GIS, unit floors, vertical circulation, and station shell are self-contained tools: one options step, then their job.
  const isTool = $derived(source === 'gis' || source === 'unitfloors' || source === 'vertical' || source === 'shell')
  const toolPhase = $derived(
    source === 'unitfloors' ? floorsPhase
      : source === 'vertical' ? verticalPhase
      : source === 'shell' ? shellPhase
      : gisPhase
  )

  const flowSteps = $derived.by(() => {
    if (source === 'gis') return [
      { id: 'preflight', label: $t('Import.Flow.Files', 'Choose files') },
      { id: 'import', label: $t('Import.Flow.Convert', 'Convert') }
    ]
    if (source === 'unitfloors') return [
      { id: 'preflight', label: $t('Import.Flow.Preview', 'Preview') },
      { id: 'import', label: $t('Import.Flow.CreateFloors', 'Create floors') }
    ]
    if (source === 'vertical') return [
      { id: 'preflight', label: $t('Import.Flow.Preview', 'Preview') },
      { id: 'import', label: $t('Import.Flow.ImportVertical', 'Import circulation') }
    ]
    if (source === 'shell') return [
      { id: 'preflight', label: $t('Import.Flow.Preview', 'Preview') },
      { id: 'import', label: $t('Import.Flow.ImportShell', 'Import station shell') }
    ]
    if (source === 'osm') return [
      { id: 'preflight', label: $t('Import.Flow.Options', 'Options') },
      { id: 'import', label: $t('Import.Flow.Import', 'Import') }
    ]
    return [
      { id: 'preflight', label: source === 'online' ? $t('Import.Flow.Area', 'Choose area') : $t('Import.Flow.Data', 'Choose data') },
      { id: 'scan', label: source === 'online' ? $t('Import.Flow.LoadGrids', 'Load grids') : $t('Import.Flow.Scan', 'Scan folder') },
      { id: 'select', label: source === 'online' ? $t('Import.Online.SelectGrids', 'Select Grids') : $t('Import.Step.Select', 'Select Tiles') },
      { id: 'import', label: $t('Import.Flow.Import', 'Import') }
    ]
  })

  // OSM and GIS run from their options step; show their job under the last step.
  const flowCurrent = $derived(
    isTool ? (toolPhase === 'options' ? 'preflight' : 'import')
      : source === 'osm' ? (osmImporting || osmImportProgress?.complete ? 'import' : 'preflight')
      : step
  )
  // Every step before the current one is done; the last step is done once its job finished.
  const flowCompleted = $derived.by(() => {
    const index = flowSteps.findIndex((s) => s.id === flowCurrent)
    const done = new Set(flowSteps.slice(0, Math.max(0, index)).map((s) => s.id))
    const finished = isTool ? toolPhase === 'done' : source === 'osm' ? !!osmImportProgress?.complete : !!importProgress?.complete
    if (finished) done.add('import')
    return done
  })
  const flowStep = $derived(flowSteps.find((s) => s.id === flowCurrent) ?? flowSteps[0])
  const busy = $derived(scanning || importing || onlineGridLoading || osmImporting || gisPhase === 'running' || floorsPhase === 'running' || verticalPhase === 'running' || shellPhase === 'running')

  // Only steps already passed can be opened from the sidebar, and not while a job runs.
  function openStep(id: string) {
    if (busy || isTool || source === 'osm') return
    const target = flowSteps.findIndex((s) => s.id === id)
    const current = flowSteps.findIndex((s) => s.id === step)
    if (target < 0 || target >= current) return
    if (id === 'preflight') backToOptions()
    else if (id === 'select') goBack()
  }

  $effect(() => {
    workflow.set(
      step === 'source' || !source
        ? null
        : {
            route: '/context',
            steps: flowSteps,
            current: flowCurrent,
            completed: flowCompleted,
            onStep: openStep
          }
    )
  })
  onDestroy(() => {
    disposed = true
    contextRequest++
    documentEpoch++
    stopOnlineGrids()
    leaveLocalOptions()
    workflow.set(null)
  })

  const showMap = $derived(
    (source === 'local' && (step === 'scan' || step === 'select' || step === 'import'))
      || (source === 'online' && onlineAreas.length > 0 && (step === 'preflight' || step === 'scan' || step === 'select' || step === 'import'))
  )
  const canGoBack = $derived(step !== 'source' && step !== 'import' && !importing && !(isTool && toolPhase !== 'options') && !osmImporting)
  let inspectorOpen = $state(true)

  // Manage lists the PLATEAU context already in the project. It opens only when asked, from the
  // PLATEAU source and selection views, and leaves the selection and the import controls as they are.
  let manageOpen = $state(false)
  const canManage = $derived((source === 'local' || source === 'online') && (step === 'preflight' || step === 'select'))
</script>

{#snippet panel()}
  {#if notice && !isTool}
    <Banner tone="warning" onclose={() => (notice = null)} closeLabel={$t('Common.Dismiss', 'Dismiss')}>{notice}</Banner>
  {/if}
  {#if error && step !== 'import' && !isTool}
    <Banner tone="danger" onclose={() => (error = null)} closeLabel={$t('Common.Dismiss', 'Dismiss')}>{error}</Banner>
  {/if}

  {#if canManage}
    <div class="flex items-center justify-between gap-2">
      <span id="import-manage-hint" class="min-w-0 text-small text-muted-foreground">{$t('Import.Manage.EntryHint', 'PLATEAU context in this project')}</span>
      <Button size="sm" icon="layers" aria-describedby="import-manage-hint" aria-haspopup="dialog" onclick={() => (manageOpen = true)}>{$t('Import.Manage.Open', 'Manage')}</Button>
    </div>
  {/if}

  {#if step === 'preflight'}
    {#if !readinessChecked}
      <Progress label={$t('Problems.Checking', 'Checking the project…')} />
    {:else}
      {#if contextCrsMissing}
        <!-- Export's pattern: say what is missing and where it is set, before anything is chosen. A project
             without a coordinate system is always readiness-blocked, so this banner stands in for the generic
             blocked notice and the options stay closed until readiness clears. -->
        <Banner tone={$blocked ? 'danger' : 'warning'} title={$t('Import.Context.Crs.None.Title', 'No coordinate system')}>
          {$t('Import.Context.Crs.None', 'PLATEAU context is placed from the project coordinate system. Set it up in Coordinates first.')}
          {#snippet actions()}
            <Button size="sm" icon="map-pin" onclick={() => (window.location.hash = '/georeference')}>{$t('Import.Context.Crs.Open', 'Open Coordinates')}</Button>
          {/snippet}
        </Banner>
      {/if}
      {#if $blocked}
        {#if !contextCrsMissing}
          <BlockedNotice />
        {/if}
      {:else if source === 'local'}
        <LocalOptions
          {browseFolder}
          {cachedPackages}
          {changeCkanYear}
          {chooseCkanFolder}
          {ckanAreas}
          {ckanCatalogCancel}
          {ckanCatalogLoading}
          {ckanCatalogProgress}
          bind:ckanConfirmVisible
          {ckanDestinationDisplay}
          {ckanDownloadCancel}
          {ckanDownloadFolder}
          {ckanDownloadProgress}
          {ckanDownloading}
          {ckanExistingResources}
          {ckanFilteredAreas}
          {ckanMesh}
          {ckanNewSelectedCount}
          {ckanResources}
          {ckanResourcesLoading}
          bind:ckanSearchText
          {ckanSelectedResourceIds}
          {ckanSelectedSize}
          {ckanSelectedYear}
          bind:ckanUrlInput
          {clearCkanSelection}
          {fmt}
          bind:folderPath
          {formatBytes}
          {loadCkanCatalog}
          {resetCkanFolder}
          {runCkanDownload}
          {selectCkanArea}
          {selectedCkanArea}
          {startCkanDownload}
          {startScan}
          {toggleCkanResource}
          {useCkanUrl}
        />
      {:else if source === 'osm'}
        <OsmOptions
          {fmt}
          {osmImportCancel}
          {osmImportProgress}
          {osmImporting}
          bind:osmIonToken
          bind:osmMode
          bind:osmRadiusMeters
          {startOsmImport}
        />
      {:else if source === 'gis'}
        {#if gisPhase === 'options'}
          <TemplateReadinessBanner />
        {/if}
        <LocalGisTool bind:phase={gisPhase} onhome={resetImport} />
      {:else if source === 'unitfloors'}
        {#if floorsPhase === 'options'}
          <TemplateReadinessBanner onprepared={() => unitFloorsToolRef?.refreshAfterPrepare()} />
        {/if}
        <UnitFloorsTool bind:this={unitFloorsToolRef} bind:phase={floorsPhase} onhome={resetImport} />
      {:else if source === 'vertical'}
        {#if verticalPhase === 'options'}
          <TemplateReadinessBanner onprepared={() => verticalImportToolRef?.refreshAfterPrepare()} />
        {/if}
        <VerticalImportTool bind:this={verticalImportToolRef} bind:phase={verticalPhase} onhome={resetImport} />
      {:else if source === 'shell'}
        {#if shellPhase === 'options'}
          <TemplateReadinessBanner onprepared={() => shellImportToolRef?.refreshAfterPrepare()} />
        {/if}
        <StationShellImportTool bind:this={shellImportToolRef} bind:phase={shellPhase} onhome={resetImport} />
      {:else}
        <OnlineOptions
          {activeOnlineAreas}
          {filteredOnlineAreas}
          {fmt}
          {getSuggestionAreaCodes}
          {loadOnlineCatalog}
          {loadOnlineGrids}
          {onlineAreas}
          {onlineCatalogCancel}
          {onlineCatalogLoading}
          {onlineCatalogProgress}
          {onlineDracoAvailable}
          {onlineDracoMessage}
          bind:onlineSearchText
          {onlineSuggestion}
          {removeOnlineArea}
          {selectedOnlineAreaCodes}
        />
      {/if}
    {/if}
  {:else if step === 'scan'}
    <ScanStep {onlineGridCancel} {onlineGridLoading} {onlineGridProgress} {scanCancel} {scanProgress} {scanning} {source} />
  {:else if step === 'select'}
    <SelectStep
      {activeOnlineAreas}
      context={selectionContext}
      {contextStatus}
      {fmt}
      {folderPath}
      bind:geometryMode
      bind:groundGeoidOffsetMeters
      bind:groundRadiusMeters
      bind:groundSpacingMeters
      bind:groundTerrainSource
      bind:ionToken={osmIonToken}
      {onlineBasemapCategories}
      {onlineBasemapCategoryOptions}
      {projectCrs}
      projectTitle={activeDocumentId ? activeDocumentTitle || activeDocumentId : ''}
      bind:radiusMeters
      {radiusOutcome}
      {removeOnlineArea}
      {runImport}
      selectGeometry={(geometry) => (solidGeometry = geometry)}
      {selectWithinRadius}
      {selectedTiles}
      {solidGeometry}
      {source}
      {submitting}
      {tiles}
      {toggleFeatureType}
      {toggleOnlineBasemapCategory}
      {uncheckedFeatureTypes}
    />
  {:else if step === 'import'}
    <ImportStep cancelled={importCancelled} {error} {fmt} {goBack} {importCancel} {importProgress} {importedCount} {importing} {resetImport} {retryImport} />
  {/if}
{/snippet}

{#snippet backBar()}
  {#if canGoBack}
    <div class="shrink-0 border-t border-border px-5 py-2">
      <Button variant="ghost" size="sm" icon="arrow-left" onclick={goBack}>{$t('Common.Back', 'Back')}</Button>
    </div>
  {/if}
{/snippet}

{#if step === 'source'}
  <!-- Home: one row per source on the sheet; the map appears once there is something to show. -->
  <section class="flex h-full min-h-0 flex-col">
    <StepBar title={$t('Import.Sidebar.Title', 'Import PLATEAU')} promise={$t('Import.SourceIntro', 'Select a source to begin importing context data into your Revit project.')} />
    <div class="min-h-0 flex-1 overflow-auto px-5 pb-5">
      <SourceChooser {selectSource} />
    </div>
  </section>
{:else if showMap}
  <div class="relative flex h-full min-h-0">
    <div class="relative min-w-0 flex-1">
      <LeafletMap
        bind:this={mapRef}
        on:overlayClick={handleTileClick}
        on:overlayRectangleSelect={handleRectangleSelect}
        on:areaClick={handleAreaClick}
      />
      {#if step === 'select' && tiles.length > 0 && !onlineGround}
        <TileSelectionOverlay {fmt} {selectAll} {selectNone} {selectedCount} {source} {tiles} />
      {/if}
      {#if $narrow && !inspectorOpen}
        <div class="absolute bottom-8 right-3 z-[1100]">
          <Button icon="panel-right-open" onclick={() => (inspectorOpen = true)}>{flowStep.label}</Button>
        </div>
      {/if}
    </div>

    {#if !$narrow || inspectorOpen}
      <aside
        class="flex w-[300px] shrink-0 flex-col border-l border-border bg-card {$narrow ? 'absolute inset-y-0 right-0 z-[1100] shadow-lg' : ''}"
        aria-label={sourceTitle()}
      >
        <StepBar compact={showMap} title={flowStep.label} step={stepNumber({ steps: flowSteps, current: flowCurrent })} of={flowSteps.length} promise={sourceTitle()}>
          {#snippet actions()}
            {#if $narrow}
              <Button variant="ghost" size="sm" icon="x" aria-label={$t('Common.Hide', 'Hide')} onclick={() => (inspectorOpen = false)} />
            {/if}
          {/snippet}
        </StepBar>
        <div class="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto px-5 pb-5">
          {@render panel()}
        </div>
        {@render backBar()}
      </aside>
    {/if}
  </div>
{:else}
  <!-- No map yet: the tool takes a readable column on the sheet. -->
  <section class="flex h-full min-h-0 flex-col">
    <StepBar compact={showMap} title={flowStep.label} step={stepNumber({ steps: flowSteps, current: flowCurrent })} of={flowSteps.length} promise={sourceTitle()} />
    <div class="min-h-0 flex-1 overflow-auto px-5 pb-5">
      <div class="flex max-w-[560px] flex-col gap-3">
        {@render panel()}
      </div>
    </div>
    {@render backBar()}
  </section>
{/if}

<ManageDrawer bind:open={manageOpen} {fmt} />
