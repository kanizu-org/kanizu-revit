<script lang="ts">
  import { BridgeError, on, request } from '$lib/bridge/rpc'
  import { JobCancelledError, startJob } from '$lib/bridge/jobs'
  import { onDestroy, onMount, tick, untrack } from 'svelte'
  import { t } from '$lib/i18n'
  import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'
  import LeafletMap from '$lib/ui/LeafletMap.svelte'
  import { countBuildingTiles, noSelectedGridHasBuildingTiles, readBuildingTileEvidence } from '$lib/plateau/buildingTiles'
  import { DEFAULT_RADIUS_METERS, selectCellsWithinRadius, type RadiusMeters } from '$lib/plateau/radius'
  import { listedFileSize, resolveSolidsChoice, readSelectionContext, type SelectionContext } from '$lib/plateau/selection'
  import { Banner, Button, Progress } from '$lib/kit'
  import { ionToken } from '$lib/settings/ionToken'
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
  import { inspect, manageInventory, manageJob } from './manage/manageJob'
  import type {
    PlateauOnlineArea,
    PlateauOnlineAreaGridSelection,
    PlateauOnlineCatalogResponse,
    PlateauOnlineGridsResponse,
    PlateauOnlineSuggestion,
    PlateauCkanArea,
    PlateauCkanCatalogResponse,
    PlateauCkanResource,
    PlateauCkanDownloadResponse,
  } from '$lib/bridge/contracts.generated'

  import type { SourceType, ImportState, RadiusOutcome, SelectionContextStatus } from './steps/types'
  import SourceChooser from './steps/SourceChooser.svelte'
  import TileSelectionOverlay from './steps/TileSelectionOverlay.svelte'
  import LocalOptions from './steps/LocalOptions.svelte'
  import { singleZipResource } from './steps/ckanMeshes'
  import { createCkanMeshController } from './steps/ckanMeshController.svelte'
  import { createCachedPackagesController } from './steps/cachedPackagesController.svelte'
  import OsmOptions from './steps/OsmOptions.svelte'
  import OnlineOptions from './steps/OnlineOptions.svelte'
  import ScanStep from './steps/ScanStep.svelte'
  import AreaStep from './steps/AreaStep.svelte'
  import DataStep from './steps/DataStep.svelte'
  import ReviewStep from './steps/ReviewStep.svelte'
  import ContextImportStep from './steps/ContextImportStep.svelte'
  import BuildingTileCoverage from './steps/BuildingTileCoverage.svelte'
  import SelectionReview from './steps/SelectionReview.svelte'
  import { themesRead } from '$lib/plateau/coverage'
  import { validRadius } from '$lib/plateau/radius'
  import { importedMeshes, type Stamp } from '$lib/plateau/partitions'
  import { applyPreset, type Preset } from '$lib/plateau/presets'
  import { contextDraft, newDraft, seedRefreshFromManage, type ContextDraft } from '$lib/plateau/contextDraft'
  import { buildRunPlan, contextJob, startContextImport } from '$lib/plateau/contextJob'

  /** One whole-file download: what is asked about on disk and what is then downloaded. */
  interface CkanDownloadRequest {
    code: string
    year: string
    areaName: string
    destinationFolder: string
    resourceUrls: string[]
  }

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
  let options = $state(applyPreset('station', 'local'))
  let preset = $state<Preset | null>('station')
  let refresh = $state<ContextDraft['refresh']>()
  let toolsOpen = $state(false)
  let error = $state<string | null>(null)
  const importing = $derived(!!$contextJob?.running)
  const choosing = $derived(step === 'select' || step === 'data' || step === 'review')
  const onlineGround = $derived(!options.solids && !options.dxf && options.ground && options.terrain !== 'local')
  const gsi = $derived(options.ground && options.terrain === 'gsi')
  let onlineCatalogLoading = $state(false)
  let onlineCatalogProgress = $state<any>(null)
  let onlineAreas = $state<PlateauOnlineArea[]>([])
  let onlineSuggestion = $state<PlateauOnlineSuggestion | null>(null)
  let onlineCatalogAutoStarted = $state(false)
  let onlineSuggestionViewKey = $state('')
  let onlineSearchText = $state('')
  let selectedOnlineAreaCodes = $state<Set<string>>(new Set())
  let onlineDracoAvailable = $state(false)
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
  let osmRadiusMeters = $state(500)
  let osmMode = $state<'solids' | 'dxf'>('solids')
  let osmImporting = $state(false)
  let osmImportProgress = $state<any>(null)
  let osmImportCancel = $state<(() => void) | null>(null)

  let scanCancel = $state<(() => void) | null>(null)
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
  let submitting = $state(false)
  let disposed = false
  const solidsChoice = $derived(resolveSolidsChoice(source === 'local' && options.solids ? selectionContext : null, options.unchecked, options.geometry))
  const buildingTiles = $derived(source === 'online' && options.solids ? countBuildingTiles(tiles, selectedTiles) : null)
  const noBuildingTiles = $derived(!!buildingTiles && noSelectedGridHasBuildingTiles(buildingTiles))
  const read = $derived(source === 'local' ? [
    ...(options.solids ? themesRead('solids', solidsChoice.featureTypes) : []),
    ...(options.dxf ? themesRead('dxf', null) : []),
    ...(options.ground && options.terrain === 'local' ? ['dem'] : [])
  ] : [])
  const projectCrs = $derived.by<string | null | undefined>(() => {
    const snapshot = $projectSnapshot
    if (!activeDocumentId || !hasProject(snapshot) || snapshot.documentId !== activeDocumentId) return undefined
    return snapshot.crsEpsg != null ? formatCrsLabel(snapshot.crsEpsg, $t) : null
  })
  const contextCrsMissing = $derived((source === 'local' || source === 'online') && projectCrs === null)
  // A preset or guided refresh must not silently fall back to a legacy six-theme import.
  const unavailableChoice = $derived(source === 'local' && options.solids && (preset !== null || refresh?.parsed.kind === 'clay')
    && (!solidsChoice.featureTypes?.length || solidsChoice.geometry !== options.geometry))
  const invalid = $derived(unavailableChoice || !onlineGround && (!selectedTiles.size || (source === 'online' && !buildOnlineAreaSelections().length))
    || (source === 'online' && !onlineDracoAvailable && (options.solids || (options.dxf && options.categories.has('buildings'))))
    || noBuildingTiles || solidsChoice.featureTypes?.length === 0
    || (options.ground && (!(options.spacing >= 2 && options.spacing <= 100)
      || (options.terrain !== 'local' && !validRadius(options.radius, gsi))
      || (options.terrain === 'online' && (($ionToken.known && !$ionToken.hasToken) || (options.geoid != null && Math.abs(options.geoid) > 150)))))
    || $blocked || contextCrsMissing || !!$manageJob?.running || importing)

  let mapRef = $state<LeafletMap | null>(null)

  onMount(() => {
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
    if (!documentKnown) {
      documentKnown = true
      if (documentId && $contextDraft.documentId === documentId && $contextDraft.sourceMode) {
        restore($contextDraft)
        void checkReadiness()
        return
      }
      if (!choosing && step !== 'import' && !onlineGridLoading && !options.ground) return
    }
    documentEpoch++
    contextDraft.set(newDraft(documentId))
    refresh = undefined
    const cancelled = importing && step === 'import'
    error = null
    if (scanning) {
      stopScan()
      step = 'preflight'
    }
    if (onlineGridLoading) {
      stopOnlineGrids()
      selectedOnlineAreaCodes = new Set()
      step = 'preflight'
    }
    if (step === 'import' || step === 'review') step = 'data'
    // Only retain the source browser and its displayed candidates; no approved selection or settings.
    preset = null
    options = { ...applyPreset('station', 'local'), dxf: false, unchecked: new Set(), radius: 600,
      terrain: source === 'online' ? 'online' : 'local',
      solids: options.solids || options.dxf, ground: !options.solids && !options.dxf }
    radiusMeters = DEFAULT_RADIUS_METERS
    // The catalog suggestion was worked out from the previous project's location.
    onlineSuggestion = null
    onlineSuggestionViewKey = ''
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

  function restore(draft: ContextDraft) {
    source = draft.sourceMode
    step = draft.step
    folderPath = draft.folderPath
    selectedTiles = draft.selectedTiles
    tiles = draft.tiles
    selectedOnlineAreaCodes = draft.municipalities
    onlineAreas = draft.areas
    onlineDracoAvailable = draft.dracoAvailable
    onlineDracoMessage = draft.dracoMessage
    options = draft.options
    preset = draft.preset
    radiusMeters = draft.radiusMeters
    refresh = draft.refresh
    onlineCatalogAutoStarted = false
    error = null
  }

  function guidedRefresh(id: string, entry: Stamp) {
    if (busy || id !== activeDocumentId) return
    const draft = seedRefreshFromManage(id, entry)
    if (!draft) return
    leaveLocalOptions()
    restore(draft)
    void checkReadiness()
  }

  function selectSource(type: SourceType) {
    if (busy) return
    toolsOpen = false
    leaveLocalOptions()
    if (type === 'local' || type === 'online') {
      restore(newDraft(activeDocumentId, type))
    } else {
      source = type
      error = null
      step = 'preflight'
    }
    void checkReadiness()
  }

  function choosePreset(id: Preset) {
    if (source !== 'local' && source !== 'online') return
    const dem = tiles.some(tile => selectedTiles.has(tile.id) && tile.themes?.includes('dem'))
    options = applyPreset(id, source, dem, radiusMeters)
    radiusMeters = options.radius
    preset = id
  }

  function selectSeed() {
    const part = refresh?.parsed
    if (!part || part.kind === 'ground') return
    if (tiles.some(tile => tile.id === part.meshId && (part.kind !== 'online' || tile.areaCodes.includes(part.areaCode)))) {
      selectedTiles = new Set([part.meshId])
    }
  }

  // The options open only after a fresh readiness check, never on a result from before.
  let readinessChecked = $state(false)

  async function checkReadiness() {
    readinessChecked = false
    await refreshReadiness()
    readinessChecked = true
  }

  function sourceTitle(): string {
    if (!source) return $t('Import.SourceIntro', 'Select a source to begin importing context data into your Revit project.')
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
      selectSeed()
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
    if (onlineGround || !choosing) return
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
    if (onlineGround || !choosing) return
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

  async function startOsmImport() {
    if (!$ionToken.hasToken) {
      error = $t('Import.Osm.Error.NoToken', 'Enter a Cesium Ion access token')
      return
    }

    osmImporting = true
    error = null
    osmImportProgress = null

    const job = startJob<{ importedElements?: number; groups?: number; summary?: string; warnings?: string[] }>('osm.importBuildings', {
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

  function planFor(documentId: string) {
    if (source !== 'local' && source !== 'online') throw new Error('source')
    return buildRunPlan({ documentId, sourceMode: source, folderPath,
      selectedTiles: onlineGround ? [] : [...selectedTiles], areaSelections: onlineGround ? [] : buildOnlineAreaSelections() }, options, selectionContext)
  }

  async function runImport() {
    if (busy || invalid || step !== 'review') return
    const epoch = documentEpoch
    submitting = true
    error = null
    try {
      if (!activeDocumentId) {
        const state = await request('georeference.getCurrentState', {})
        if (epoch === documentEpoch && !disposed) setActiveDocument(state.documentId || null, state.documentTitle)
        return
      }
      const plan = planFor(activeDocumentId)
      await startContextImport(plan, {
        observed: (id, title) => {
          if (epoch === documentEpoch && !disposed && activeDocumentId !== id) setActiveDocument(id, title)
        },
        approve: () => {
          if (disposed || epoch !== documentEpoch || step !== 'review') return false
          if (invalid || JSON.stringify(planFor(plan.documentId)) !== JSON.stringify(plan)) {
            step = 'data'
            error = $t('Import.Selection.Error.Changed', 'Review the new selection and start the import again.')
            return false
          }
          notice = null
          step = 'import'
          submitting = false
          return true
        }
      })
    } catch (err) {
      if (epoch === documentEpoch) error = (err as Error).message
    } finally {
      submitting = false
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
      if (onlineCatalogCancel !== job.cancel || step !== 'preflight') return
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
      if (onlineCatalogCancel !== job.cancel) return
      error = err.message || $t('Import.Online.Error.Catalog', 'Failed to load PLATEAU online catalog')
    } finally {
      if (onlineCatalogCancel === job.cancel) { onlineCatalogLoading = false; onlineCatalogCancel = null }
    }

    if (source !== 'online' || step !== 'preflight' || onlineGround) return
    const suggestionAreaCodes = refresh?.parsed.kind === 'online' ? [refresh.parsed.areaCode] : getSuggestionAreaCodes(suggestionToLoad)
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
      selectSeed()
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
    if (step === 'preflight') resetImport()
    else if (step === 'scan') {
      stopOnlineGrids()
      stopScan()
      step = 'preflight'
    } else if (step === 'review' || step === 'import') {
      error = null
      step = 'data'
    } else if (step === 'data' && tiles.length) step = 'select'
    else backToOptions()
  }

  function resetImport() {
    if (importing || osmImporting) return
    onlineCatalogCancel?.()
    onlineCatalogCancel = null
    onlineCatalogLoading = false
    osmImportProgress = null
    leaveLocalOptions()
    const draft = newDraft(activeDocumentId)
    contextDraft.set(draft)
    restore(draft)
  }

  function backToOptions() {
    step = 'preflight'
    tiles = []
    selectedTiles = new Set()
    selectedOnlineAreaCodes = new Set()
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
    const selecting = (choosing || step === 'import') && (source === 'local' || source === 'online')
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
    if (!mapRef || !choosing) return
    if (onlineGround) mapRef.clearFeatureSelectionOverlay()
    else untrack(() => loadTilesOnMap())
  })

  const inventory = $derived($manageInventory.kind === 'ready' && $manageInventory.inventory.documentId === activeDocumentId ? $manageInventory.inventory : null)
  const importedTiles = $derived.by(() => {
    if (!inventory || !choosing || onlineGround) return []
    const ids = importedMeshes(inventory.entries)
    return tiles.filter(tile => ids.has(tile.id) && ['Polygon', 'MultiPolygon'].includes(tile.geometry?.type))
  })
  $effect(() => {
    if (!mapRef) return
    if (!importedTiles.length) mapRef.clearImportedOverlay()
    else mapRef.showImportedOverlay({ type: 'FeatureCollection', features: importedTiles.map(tile => ({ type: 'Feature', geometry: tile.geometry })) })
  })

  // The footprint, the project base point and the radius ring are context on the map: drawn only
  // from what the host reported, never clickable, and gone when there is nothing to report.
  $effect(() => {
    if (!mapRef) return
    const context = choosing ? selectionContext : null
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
      if (onlineGround || !validRadius(radiusMeters, gsi)) mapRef.clearRadiusRing()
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
      { id: 'area', label: $t('Import.Flow2.Area', 'Area') },
      { id: 'data', label: $t('Import.Flow2.Data', 'Data') },
      { id: 'review', label: $t('Import.Selection.Review.Title', 'Review') },
      { id: 'import', label: $t('Import.Flow.Import', 'Import') }
    ]
  })

  // OSM and GIS run from their options step; show their job under the last step.
  const flowCurrent = $derived(
    isTool ? (toolPhase === 'options' ? 'preflight' : 'import')
      : source === 'osm' ? (osmImporting || osmImportProgress?.complete ? 'import' : 'preflight')
      : step === 'import' || step === 'data' || step === 'review' ? step : 'area'
  )
  // Every step before the current one is done; the last step is done once its job finished.
  const flowCompleted = $derived.by(() => {
    const index = flowSteps.findIndex((s) => s.id === flowCurrent)
    const done = new Set(flowSteps.slice(0, Math.max(0, index)).map((s) => s.id))
    const finished = isTool ? toolPhase === 'done' : source === 'osm' ? !!osmImportProgress?.complete : step === 'import' && $contextJob?.outcomes.every(o => o.status === 'succeeded')
    if (finished) done.add('import')
    return done
  })
  const flowStep = $derived(flowSteps.find((s) => s.id === flowCurrent) ?? flowSteps[0])
  const busy = $derived(scanning || submitting || !!$manageJob?.running || ckanDownloading || ckanMesh.busy || importing
    || onlineGridLoading || osmImporting || gisPhase === 'running' || floorsPhase === 'running'
    || verticalPhase === 'running' || shellPhase === 'running')
  const switchingBlocked = $derived(busy || ckanCatalogLoading || onlineCatalogLoading)

  // Only steps already passed can be opened from the sidebar, and not while a job runs.
  function openStep(id: string) {
    if (switchingBlocked || isTool || source === 'osm') return
    const target = flowSteps.findIndex((s) => s.id === id)
    const current = flowSteps.findIndex((s) => s.id === flowCurrent)
    if (target < 0 || target >= current) return
    if (id === 'area') step = tiles.length ? 'select' : 'preflight'
    else if (id === 'data' || id === 'review') step = id
  }

  $effect(() => {
    workflow.set({ route: '/context', steps: flowSteps, current: flowCurrent, completed: flowCompleted, onStep: openStep })
  })
  $effect(() => {
    if (source !== 'local' && source !== 'online') return
    contextDraft.set({ sourceMode: source, step: step === 'scan' ? 'preflight' : step, documentId: activeDocumentId,
      folderPath, selectedTiles, tiles, municipalities: selectedOnlineAreaCodes, areas: onlineAreas,
      dracoAvailable: onlineDracoAvailable, dracoMessage: onlineDracoMessage, options, preset, refresh, radiusMeters })
  })
  onDestroy(() => {
    disposed = true
    contextRequest++
    documentEpoch++
    stopOnlineGrids()
    onlineCatalogCancel?.()
    onlineCatalogCancel = null
    leaveLocalOptions()
    workflow.set(null)
  })

  const showMap = $derived(
    (source === 'local' && (step === 'scan' || choosing || step === 'import'))
      || (source === 'online' && onlineAreas.length > 0 && (step === 'preflight' || step === 'scan' || choosing || step === 'import'))
  )
  const canGoBack = $derived(step !== 'source' && step !== 'import' && !importing && !(isTool && toolPhase !== 'options') && !osmImporting)
  let inspectorOpen = $state(true)

  // Manage lists the PLATEAU context already in the project. It opens only when asked, from the
  // PLATEAU source and selection views, and leaves the selection and the import controls as they are.
  let manageOpen = $state(false)
  const canManage = $derived(!source || ((source === 'local' || source === 'online') && (step === 'preflight' || choosing)))
  $effect(() => {
    const { state, documentId, revision, title } = $projectSnapshot
    if (canManage && state === 'active' && documentId && documentId === activeDocumentId) {
      untrack(() => void inspect({ documentId, revision, title }))
    }
  })
</script>

{#snippet panel()}
  {#if notice && !isTool}
    <Banner tone="warning" onclose={() => (notice = null)} closeLabel={$t('Common.Dismiss', 'Dismiss')}>{notice}</Banner>
  {/if}
  {#if error && step !== 'import' && !isTool}
    <Banner tone="danger" onclose={() => (error = null)} closeLabel={$t('Common.Dismiss', 'Dismiss')}>{error}</Banner>
  {/if}

  <div class="flex flex-wrap items-center justify-between gap-2">
    <Button size="sm" disabled={switchingBlocked} aria-expanded={toolsOpen} onclick={() => toolsOpen = !toolsOpen}>{$t('Import.Flow2.Tools', 'Other tools…')}</Button>
    {#if canManage}
      <span id="import-manage-hint" class="sr-only">{$t('Import.Manage.EntryHint', 'PLATEAU context in this project')}</span>
      <Button size="sm" icon="layers" disabled={busy && !$manageJob?.running} aria-describedby="import-manage-hint" aria-haspopup="dialog" onclick={() => (manageOpen = true)}>{$t('Import.Manage.Open', 'Manage')}{$manageInventory.kind === 'ready' ? ` (${$manageInventory.inventory.entries.length})` : ''}</Button>
    {/if}
  </div>
  {#if toolsOpen && !switchingBlocked}<SourceChooser tools {selectSource} />{/if}
  {#if refresh && (step === 'preflight' || step === 'select')}
    <Banner tone="info" title={$t('Import.Flow2.Guided', 'Guided re-import')}>
      <code>{refresh.partition}</code>
      {#if refresh.parsed.kind === 'ground'}{$t('Import.Flow2.GroundNote', 'Revit does not store the previous terrain source, radius or spacing. Choose them again.')}
      {:else}{$t('Import.Flow2.SeedNote', 'Confirm the area, local folder if applicable, and options. Previous settings are not stored.')}{/if}
    </Banner>
  {/if}
  {#if step === 'source'}
    <SourceChooser {selectSource} />
  {:else if step === 'preflight'}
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
        <Button disabled={busy} onclick={() => {
          onlineCatalogCancel?.()
          onlineCatalogCancel = null
          onlineCatalogLoading = false
          onlineCatalogAutoStarted = false
          options = { ...options, solids: false, dxf: false, ground: true, terrain: 'gsi' }
          preset = null
          step = 'data'
        }}>{$t('Import.Flow2.TerrainOnly', 'Terrain only · no grids needed')}</Button>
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
  {:else if choosing && (source === 'local' || source === 'online')}
    <AreaStep {activeOnlineAreas} context={selectionContext} {contextStatus} {fmt} {folderPath} {projectCrs}
      projectTitle={activeDocumentId ? activeDocumentTitle || activeDocumentId : ''} bind:radiusMeters {radiusOutcome}
      {removeOnlineArea} {selectWithinRadius} {selectedTiles} {source} {tiles} {onlineGround} {gsi} />
    {#if importedTiles.length}<p class="text-small text-muted-foreground"><span class="mr-1 inline-block w-6 border-t-2 border-dotted"></span>{$t('Import.Flow2.Imported', 'Imported')}</p>{/if}
    {#if step === 'select'}
      <Button variant="primary" disabled={busy} onclick={() => step = 'data'}>{$t('Import.Flow2.Data', 'Data')}</Button>
    {:else}
      {#snippet settings()}
        <DataStep source={source === 'online' ? 'online' : 'local'} bind:options bind:preset {choosePreset} context={selectionContext} {solidsChoice}
          dracoAvailable={onlineDracoAvailable} dracoMessage={onlineDracoMessage} />
      {/snippet}
      {#if step === 'data'}{@render settings()}
      {:else}<details><summary class="cursor-pointer">{$t('Import.Flow2.Data', 'Data')}</summary>{@render settings()}</details>{/if}
      {#if unavailableChoice}<p class="text-warning-text">{$t('Import.Flow2.Unavailable', 'Check that the project supports the selected categories and geometry before continuing.')}</p>{/if}
      {#if buildingTiles}<BuildingTileCoverage blocked={noBuildingTiles} counts={buildingTiles} {fmt} />{/if}
      {#if !onlineGround}<SelectionReview {fmt} ground={options.ground && options.terrain === 'local'} {read} {selectedTiles} {source} {tiles} />{/if}
      {#if step === 'data'}
        <Button variant="primary" disabled={invalid} aria-describedby={noBuildingTiles ? 'import-building-tiles-blocked' : options.dxf ? 'import-dxf-note' : undefined}
          onclick={() => step = 'review'}>{$t('Import.Selection.Review.Title', 'Review')}</Button>
      {:else}
        <ReviewStep {source} {options} selected={onlineGround ? [] : [...selectedTiles]} bytes={listedFileSize(tiles, selectedTiles).bytes}
          reduceArea={() => { selectedTiles = new Set([...selectedTiles].slice(0, 1)); loadTilesOnMap() }} usePlan={() => choosePreset('plan')}
          {runImport} disabled={invalid} {submitting} />
      {/if}
    {/if}
  {:else if step === 'import' && activeDocumentId}
    <ContextImportStep documentId={activeDocumentId} {fmt} {goBack} {resetImport} />
  {/if}
{/snippet}

{#snippet backBar()}
  {#if canGoBack}
    <div class="shrink-0 border-t border-border px-5 py-2">
      <Button variant="ghost" size="sm" icon="arrow-left" onclick={goBack}>{$t('Common.Back', 'Back')}</Button>
    </div>
  {/if}
{/snippet}

{#if showMap}
  <div class="relative flex h-full min-h-0">
    <div class="relative min-w-0 flex-1">
      <LeafletMap
        bind:this={mapRef}
        on:overlayClick={handleTileClick}
        on:overlayRectangleSelect={handleRectangleSelect}
        on:areaClick={handleAreaClick}
      />
      {#if choosing && tiles.length > 0 && !onlineGround}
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
        class="flex w-[300px] max-w-full shrink-0 flex-col border-l border-border bg-card {$narrow ? 'absolute inset-y-0 right-0 z-[1100] shadow-lg' : ''}"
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

<ManageDrawer bind:open={manageOpen} {fmt} onrefresh={guidedRefresh} />
