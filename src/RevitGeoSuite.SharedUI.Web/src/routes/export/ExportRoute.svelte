<script lang="ts">
  import { on, request } from '$lib/bridge/rpc'
  import { startJob } from '$lib/bridge/jobs'
  import type {
    CesiumExportRunRequest,
    CesiumExportStateResponse,
    CesiumPushResponse,
    PlateauContextExportPreviewResponse,
    Tiles3DLinkOption,
    Tiles3DViewOption
  } from '$lib/bridge/contracts.generated'
  import { onDestroy, onMount } from 'svelte'
  import { t } from '$lib/i18n'
  import { get } from 'svelte/store'
  import { Banner, Button, Field, Input, Progress } from '$lib/kit'
  import { BlockedNotice, ContinueBar, StepBar, blocked, narrow, refreshReadiness, stepNumber, workflow } from '$lib/shell'
  import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'
  import LeafletMap from '$lib/ui/LeafletMap.svelte'
  import type { ExportFormat, ExportState, ScopeMode, PlateauTile, ExportJobResult, ExportPreview } from './steps/types'
  import FormatChooser from './steps/FormatChooser.svelte'
  import PlateauSelectOverlay from './steps/PlateauSelectOverlay.svelte'
  import ExportProgress from './steps/ExportProgress.svelte'
  import PlateauSourcePanel from './steps/PlateauSourcePanel.svelte'
  import PlateauScanStep from './steps/PlateauScanStep.svelte'
  import PlateauSelectPanel from './steps/PlateauSelectPanel.svelte'
  import ScopeStep from './steps/ScopeStep.svelte'
  import PlateauOptions from './steps/PlateauOptions.svelte'
  import Tiles3dOptions from './steps/Tiles3dOptions.svelte'
  import CityGmlOptions from './steps/CityGmlOptions.svelte'
  import ReviewStep from './steps/ReviewStep.svelte'
  import CesiumPanel from './steps/CesiumPanel.svelte'
  import { cesiumJob, clearCesiumOutcome, runCesiumJob, setCesiumError } from './steps/cesiumJob'

  // Fills {0}/{1} placeholders in a localized template so count/number strings can keep
  // language-specific word order (e.g. Japanese "{1} 件中 {0} 件").
  function fmt(template: string, ...args: (string | number)[]): string {
    return template.replace(/\{(\d+)\}/g, (_, i) => String(args[Number(i)] ?? ''))
  }

  function formatSignedMeters(value: number): string {
    const sign = value > 0 ? '+' : ''
    return `${sign}${value.toFixed(2)} m`
  }

  const plateauKibanLayerOptions = [
    { id: 'GSI_SIDEWALKS', labelKey: 'Export.Kiban.Sidewalks', label: 'Sidewalks' },
    { id: 'GSI_RAILWAYS', labelKey: 'Export.Kiban.Railways', label: 'Railways' },
    { id: 'GSI_WATER', labelKey: 'Export.Kiban.Water', label: 'Water' },
    { id: 'GSI_LANDUSE', labelKey: 'Export.Kiban.LandUse', label: 'Land use' }
  ]

  let step = $state<ExportState>('format')
  let format = $state<ExportFormat>(null)
  let scope = $state<ScopeMode>('whole')
  let outputFolder = $state<string>('')
  let exporting = $state(false)
  let preparingPreview = $state(false)
  let exportProgress = $state<any>(null)
  let exportPreview = $state<ExportPreview | null>(null)
  let error = $state<string | null>(null)
  let plateauFolderPath = $state<string>('')
  let plateauKibanFolderPath = $state<string>('')
  let plateauScanning = $state(false)
  let plateauScanProgress = $state<any>(null)
  let plateauTiles = $state<PlateauTile[]>([])
  let selectedPlateauTiles = $state<Set<string>>(new Set())
  let selectedKibanLayers = $state<Set<string>>(new Set(plateauKibanLayerOptions.map(layer => layer.id)))

  let exportCancel = $state<(() => void) | null>(null)
  let plateauScanCancel = $state<(() => void) | null>(null)
  let mapRef = $state<LeafletMap | null>(null)

  // Format-specific options
  let plateauOptions = $state({
    formats: {
      shapefile: true,
      dxf: true
    },
    includeContext: true,
    includeKiban: true,
    includeRevitModel: false
  })

  let tiles3dOptions = $state({
    lod: 'fine',
    geometryMode: 'lightweight',
    splitByLevel: false,
    preciseCrs: true,
    geoidAuto: true,
    geoidOffset: 0,
    selectedViewUniqueId: ''
  })

  let tiles3dLinks = $state<Tiles3DLinkOption[]>([])
  let tiles3dViews = $state<Tiles3DViewOption[]>([])
  let selectedTiles3dLinkIds = $state<Set<string>>(new Set())
  let selectedTiles3dViewUniqueId = $state<string>('')
  let tiles3dLinksLoading = $state(false)

  // Combined "Export to Cesium" panel (3D Tiles + floor-plan GeoPackage in one package), a step of its own on the sheet.
  const cesiumOpen = $derived(step === 'cesium')
  let cesiumState = $state<CesiumExportStateResponse | null>(null)
  let cesiumProfile = $state('')
  let cesiumOutputFolder = $state('')
  let cesiumViewerUrl = $state('')
  let cesiumPush = $state(true)
  let cesiumLod = $state('fine')
  let cesiumPreciseCrs = $state(true)
  let cesiumKeepVersions = $state(false)
  // The run itself outlives this page; see cesiumJob.
  const cesiumRunning = $derived($cesiumJob.running)
  const cesiumProgress = $derived($cesiumJob.progress)
  const cesiumResult = $derived($cesiumJob.result)
  const cesiumError = $derived($cesiumJob.error)
  let cesiumDocumentChanged = $state(false)
  let cesiumStateToken = 0
  let cesiumDocumentKey = ''

  $effect(() => {
    if (!cesiumDocumentChanged || cesiumRunning || !cesiumOpen) return
    cesiumDocumentChanged = false
    void loadCesiumState()
  })

  async function loadCesiumState() {
    const token = ++cesiumStateToken
    // Drop the previous document key while loading. Keep the outcome of a finished export.
    cesiumState = null
    try {
      const state = await request('cesium.export.getState', {})
      if (token !== cesiumStateToken || !cesiumOpen) return
      const sameDocument = cesiumDocumentKey !== '' && state.documentKey === cesiumDocumentKey
      cesiumDocumentKey = state.documentKey
      cesiumState = state
      if (!sameDocument || !cesiumProfile || !state.floorPlanProfiles.includes(cesiumProfile)) {
        cesiumProfile = state.floorPlanProfiles[0] ?? ''
      }
      if (!sameDocument || !cesiumOutputFolder) {
        cesiumOutputFolder = state.lastOutputFolder
      }
      cesiumViewerUrl = state.viewerUrl
      cesiumKeepVersions = state.lastKeepVersions
    } catch (err: any) {
      if (token !== cesiumStateToken || !cesiumOpen) return
      if (!get(cesiumJob).error) setCesiumError(err?.message ?? 'Failed to load Cesium export state')
    }
  }

  async function openCesiumExport() {
    step = 'cesium'
    clearCesiumOutcome()
    cesiumDocumentChanged = false
    await loadCesiumState()
  }

  // Back on Export while a run started earlier is still going: show that run's panel and what it sent, and read
  // the export state again once it ends, as after a document change during a run.
  async function reopenRunningCesiumExport(request: CesiumExportRunRequest) {
    step = 'cesium'
    showCesiumRequest(request)
    await loadCesiumState()
    if (!get(cesiumJob).running) return
    showCesiumRequest(request)
    cesiumDocumentChanged = true
  }

  function showCesiumRequest(request: CesiumExportRunRequest) {
    cesiumDocumentKey = request.documentKey
    cesiumProfile = request.floorPlanProfileName
    cesiumOutputFolder = request.outputFolder
    cesiumLod = request.lod
    cesiumPreciseCrs = request.preciseCrs
    cesiumPush = request.push
    cesiumKeepVersions = request.keepVersions
  }

  function closeCesiumExport() {
    if (cesiumRunning) return
    cesiumStateToken++
    step = 'format'
    cesiumDocumentChanged = false
  }

  async function pickCesiumOutputFolder() {
    try {
      const result = await request('dialog.openFolder', {
        title: $t('Export.Cesium.PickFolder', 'Choose the Cesium package folder')
      }) as { path?: string }
      if (result?.path) cesiumOutputFolder = result.path
    } catch {
      // User cancelled the picker.
    }
  }

  async function saveCesiumViewerUrl() {
    try {
      const saved = await request('cesium.settings.save', {
        viewerUrl: cesiumViewerUrl.trim(),
        token: null
      })
      cesiumViewerUrl = saved.viewerUrl
    } catch (err: any) {
      setCesiumError(err?.message ?? 'Failed to save viewer settings')
    }
  }

  async function runCesiumExport(heightDatum: 'TP' | 'unknown') {
    if (!cesiumOutputFolder.trim()) {
      setCesiumError($t('Export.Cesium.FolderRequired', 'Choose an output folder for the package'))
      return
    }
    if (!cesiumProfile) {
      setCesiumError($t('Export.Cesium.ProfileRequired', 'Choose a floor-plan export profile'))
      return
    }
    if (!cesiumState) return

    await runCesiumJob({
      outputFolder: cesiumOutputFolder.trim(),
      floorPlanProfileName: cesiumProfile,
      documentKey: cesiumState.documentKey,
      push: cesiumPush,
      scope: 'whole',
      lod: cesiumLod,
      preciseCrs: cesiumPreciseCrs,
      heightDatum,
      keepVersions: cesiumKeepVersions,
      selectedLinkUniqueIds: []
    }, saveCesiumViewerUrl)
  }

  let citygmlOptions = $state({
    schemaVersion: '2.0',
    categoryOverrides: {} as Record<string, string>,
    codelistOverrides: {} as Record<string, string>
  })

  onMount(() => {
    const lastFormat = typeof localStorage !== 'undefined' ? localStorage?.getItem('export.lastFormat') : null
    // CityGML is hidden in Kanizu Revit v1, so do not restore it from legacy localStorage state.
    if (lastFormat === 'plateau' || lastFormat === 'tiles3d') {
      format = lastFormat
    }
    if (format === 'tiles3d') {
      void loadTiles3dExportOptions()
    }
    const running = get(cesiumJob)
    if (running.running && running.request) void reopenRunningCesiumExport(running.request)
    // The Cesium panel's document key belongs to the active model.
    return on('document.changed', () => {
      if (!cesiumOpen) {
        cesiumState = null
        return
      }
      if (cesiumRunning) {
        cesiumDocumentChanged = true
        return
      }
      void loadCesiumState()
    })
  })

  function selectFormat(f: ExportFormat) {
    format = f
    if (f) {
      localStorage.setItem('export.lastFormat', f)
    }
    exportPreview = null
    if (f === 'tiles3d') {
      void loadTiles3dExportOptions()
    }
    // Wait on 'preflight' for a fresh readiness check, and stay there only while it is blocked.
    step = 'preflight'
    void checkThenContinue(f)
  }

  let readinessChecked = $state(false)

  async function checkThenContinue(f: ExportFormat) {
    readinessChecked = false
    await refreshReadiness()
    if (format !== f || step !== 'preflight') return
    readinessChecked = true
    if (!get(blocked)) continueToScope()
  }

  function openFloorPlanExport() {
    localStorage.setItem('export.lastFormat', 'geopackage')
    window.location.hash = '/export/geopackage'
  }

  function setScope(mode: ScopeMode) {
    scope = mode
    if (mode === 'view' && !selectedTiles3dViewUniqueId) {
      selectedTiles3dViewUniqueId = tiles3dOptions.selectedViewUniqueId || tiles3dViews[0]?.uniqueId || ''
      tiles3dOptions.selectedViewUniqueId = selectedTiles3dViewUniqueId
    }
    exportPreview = null
  }

  async function browseOutputFolder() {
    try {
      const result = await request('dialog.openFolder', {
        initialPath: outputFolder,
        title: $t('Export.OutputFolder', 'Output Folder')
      })
      if (result?.path) {
        outputFolder = result.path
      }
    } catch (err: any) {
      error = err.message || $t('Export.Error.FolderDialog', 'Failed to open folder dialog')
    }
  }

  async function browsePlateauFolder() {
    try {
      const result = await request('dialog.openFolder', {
        initialPath: plateauFolderPath,
        title: $t('Export.PlateauFolder', 'PLATEAU Folder')
      })
      if (result?.path) {
        plateauFolderPath = result.path
      }
    } catch (err: any) {
      error = err.message || $t('Export.Error.FolderDialog', 'Failed to open folder dialog')
    }
  }

  async function browseKibanFolder() {
    try {
      const result = await request('dialog.openFolder', {
        initialPath: plateauKibanFolderPath,
        title: $t('Export.KibanFolder', 'Kiban Folder')
      })
      if (result?.path) {
        plateauKibanFolderPath = result.path
      }
    } catch (err: any) {
      error = err.message || $t('Export.Error.FolderDialog', 'Failed to open folder dialog')
    }
  }

  async function startPlateauScan() {
    if (!plateauFolderPath) {
      error = $t('Export.Error.SelectPlateauFolder', 'Please select a PLATEAU folder first')
      return
    }

    plateauScanning = true
    error = null
    plateauScanProgress = null
    step = 'plateau-scan'

    const job = startJob<{ tiles: any[] }>('plateau.scanFolder', { path: plateauFolderPath }, {
      onProgress: (p) => { plateauScanProgress = p }
    })
    plateauScanCancel = job.cancel

    try {
      const result = await job.result
      plateauTiles = result.tiles || []
      selectedPlateauTiles = new Set()
      plateauScanning = false
      step = 'plateau-select'
      loadPlateauTilesOnMap(true)
    } catch (err: any) {
      error = err.message || $t('Export.Error.ScanFailed', 'Scan failed')
      plateauScanning = false
      step = 'plateau-source'
    } finally {
      plateauScanCancel = null
    }
  }

  function loadPlateauTilesOnMap(fitBounds = false) {
    if (!mapRef || plateauTiles.length === 0) return

    const geoJson = {
      type: 'FeatureCollection',
      features: plateauTiles.map((tile: PlateauTile) => ({
        type: 'Feature',
        properties: {
          tileId: tile.id,
          featureCount: tile.featureCount,
          lod: tile.lod,
          fileSize: tile.fileSize,
          isSelected: selectedPlateauTiles.has(tile.id)
        },
        geometry: tile.geometry
      }))
    }

    mapRef.showFeatureSelectionOverlay(JSON.stringify(geoJson), true, fitBounds)
  }

  function handlePlateauTileClick(event: CustomEvent<{ featureId: string }>) {
    const tileId = event.detail.featureId
    if (selectedPlateauTiles.has(tileId)) {
      selectedPlateauTiles.delete(tileId)
    } else {
      selectedPlateauTiles.add(tileId)
    }
    selectedPlateauTiles = new Set(selectedPlateauTiles)
    loadPlateauTilesOnMap()
  }

  function handlePlateauRectangleSelect(event: CustomEvent<{ featureIds: string[] }>) {
    event.detail.featureIds.forEach(id => selectedPlateauTiles.add(id))
    selectedPlateauTiles = new Set(selectedPlateauTiles)
    loadPlateauTilesOnMap()
  }

  function selectAllPlateauTiles() {
    plateauTiles.forEach((tile: PlateauTile) => selectedPlateauTiles.add(tile.id))
    selectedPlateauTiles = new Set(selectedPlateauTiles)
    loadPlateauTilesOnMap()
  }

  function selectNoPlateauTiles() {
    selectedPlateauTiles.clear()
    selectedPlateauTiles = new Set()
    loadPlateauTilesOnMap()
  }

  function toggleKibanLayer(layerId: string) {
    if (selectedKibanLayers.has(layerId)) {
      selectedKibanLayers.delete(layerId)
    } else {
      selectedKibanLayers.add(layerId)
    }
    selectedKibanLayers = new Set(selectedKibanLayers)
  }

  function continueToPlateauOptions() {
    if (selectedPlateauTiles.size === 0) {
      error = $t('Export.Error.SelectTile', 'Please select at least one PLATEAU tile')
      return
    }
    error = null
    step = 'options'
  }

  function tiles3dExportOptions() {
    const { geoidAuto, geoidOffset, ...baseTiles3dOptions } = tiles3dOptions
    return {
      ...baseTiles3dOptions,
      selectedViewUniqueId: scope === 'view' ? selectedTiles3dViewUniqueId : '',
      selectedLinkUniqueIds: [...selectedTiles3dLinkIds],
      ...(!geoidAuto ? { geoidOffset } : {})
    }
  }

  function buildExportPayload() {
    if (format === 'plateau') {
      return {
        folderPath: plateauFolderPath,
        kibanFolderPath: plateauOptions.includeKiban ? plateauKibanFolderPath : '',
        selectedTileIds: Array.from(selectedPlateauTiles),
        selectedKibanLayers: Array.from(selectedKibanLayers),
        outputFolder,
        options: plateauOptions
      }
    }

    return {
      scope,
      outputFolder,
      options: format === 'tiles3d' ? tiles3dExportOptions() : citygmlOptions
    }
  }

  function validateExportInputs(): boolean {
    if (!outputFolder) {
      error = $t('Export.Error.SelectOutput', 'Please select an output folder first')
      return false
    }
    if (format === 'plateau') {
      if (!plateauFolderPath || selectedPlateauTiles.size === 0) {
        error = $t('Export.Error.ScanAndSelect', 'Please scan a PLATEAU folder and select at least one tile')
        return false
      }
      if (!plateauOptions.formats.shapefile && !plateauOptions.formats.dxf) {
        error = $t('Export.Error.SelectFormat', 'Please select at least one export format')
        return false
      }
    }
    if (format === 'tiles3d' && scope === 'view' && !selectedTiles3dViewUniqueId) {
      error = $t('Export.Error.Select3dView', 'Select a 3D view before previewing the export')
      return false
    }
    if (
      format === 'tiles3d' &&
      !tiles3dOptions.geoidAuto &&
      typeof tiles3dOptions.geoidOffset !== 'number'
    ) {
      error =
        $t('Export.Error.GeoidOffsetRequired', 'Enter a geoid height offset or enable auto-detect')
      return false
    }

    return true
  }

  async function prepareExport() {
    if (!validateExportInputs()) {
      return
    }

    preparingPreview = true
    exportPreview = null
    exportProgress = null
    error = null

    try {
      if (format === 'plateau') {
        const job = startJob<PlateauContextExportPreviewResponse>('plateau.exportContext.prepare', {
          ...buildExportPayload()
        }, {
          onProgress: (p) => { exportProgress = p }
        })
        exportCancel = job.cancel
        const result = await job.result
        exportPreview = {
          format: 'plateau',
          crs: result.crs,
          warnings: result.warnings || [],
          featureCount: result.featureCount,
          perLayerCounts: result.perLayerCounts
        }
      } else if (format === 'tiles3d') {
        const result = await request('tiles3d.export.prepare', {
          scope,
          options: tiles3dExportOptions()
        })
        exportPreview = {
          format: 'tiles3d',
          crs: result.crs,
          warnings: result.warnings || [],
          elementCount: result.elementCount,
          triangleCount: result.triangleCount,
          geoidOffsetMeters: result.geoidOffsetMeters
        }
      } else if (format === 'citygml') {
        const result = await request('citygml.export.prepare', {
          options: citygmlOptions
        })
        exportPreview = {
          format: 'citygml',
          crs: result.crs,
          warnings: result.warnings || [],
          featureCount: result.featureCount
        }
      }

      if (exportPreview) {
        step = 'review'
      }
    } catch (err: any) {
      error = err.message || $t('Export.Error.Prepare', 'Failed to prepare export')
    } finally {
      preparingPreview = false
      exportCancel = null
    }
  }

  async function startExport() {
    if (!validateExportInputs()) {
      return
    }

    exporting = true
    error = null
    exportProgress = null
    step = 'export'

    const method = format === 'plateau' ? 'plateau.exportContext' :
                   format === 'tiles3d' ? 'tiles3d.export' :
                   'citygml.export'

    const job = startJob<ExportJobResult>(method, {
      ...buildExportPayload()
    }, {
      onProgress: (p) => { exportProgress = p }
    })
    exportCancel = job.cancel

    try {
      const result = await job.result
      exportProgress = { ...exportProgress, complete: true, ...result }
      exporting = false
      if (format === 'tiles3d' && sendToCesiumViewer && outputFolder) {
        await pushFolderToCesiumViewer(outputFolder)
      }
    } catch (err: any) {
      error = err.message || $t('Export.Error.Failed', 'Export failed')
      exporting = false
    } finally {
      exportCancel = null
    }
  }

  // Post-export action shared by the 3D Tiles panel: wraps the finished export
  // folder in a cesium-package.json and pushes it to the configured viewer.
  let sendToCesiumViewer = $state(false)
  let cesiumPushStatus = $state<string | null>(null)

  async function pushFolderToCesiumViewer(folder: string) {
    cesiumPushStatus = $t('Export.Cesium.Pushing', 'Sending to Cesium viewer…')
    try {
      const job = startJob<CesiumPushResponse>('cesium.push', { folder }, {})
      const result = await job.result
      cesiumPushStatus = result.message
    } catch (err: any) {
      cesiumPushStatus = err?.message ?? 'Push to Cesium viewer failed'
    }
  }

  // Dismiss the completion result and return to the format picker so the user can run another
  // export or leave the screen. The result view previously had no way out.
  function resetExport() {
    exportProgress = null
    exportPreview = null
    error = null
    exporting = false
    preparingPreview = false
    step = 'format'
  }

  async function loadTiles3dExportOptions() {
    if (tiles3dLinksLoading) return
    tiles3dLinksLoading = true
    try {
      const result = await request('tiles3d.exportOptions', {})
      tiles3dLinks = result.links || []
      tiles3dViews = result.views || []
      const defaultViewUniqueId = result.defaultViewUniqueId || tiles3dViews[0]?.uniqueId || ''
      if (!selectedTiles3dViewUniqueId || !tiles3dViews.some(view => view.uniqueId === selectedTiles3dViewUniqueId)) {
        selectedTiles3dViewUniqueId = defaultViewUniqueId
        tiles3dOptions.selectedViewUniqueId = defaultViewUniqueId
      }
    } catch (err: any) {
      error = err.message || 'Failed to load 3D Tiles export options'
    } finally {
      tiles3dLinksLoading = false
    }
  }

  function goBack() {
    if (step === 'preflight') {
      step = 'format'
      format = null
    } else if (step === 'plateau-source') {
      step = 'format'
    } else if (step === 'plateau-scan') {
      step = 'plateau-source'
    } else if (step === 'plateau-select') {
      step = 'plateau-source'
    } else if (step === 'scope') {
      step = 'format'
    } else if (step === 'options') {
      step = format === 'plateau' ? 'plateau-select' : 'scope'
    } else if (step === 'review') {
      step = 'options'
    } else if (step === 'export') {
      step = 'review'
    } else if (step === 'cesium') {
      closeCesiumExport()
    }
  }

  function continueToScope() {
    step = format === 'plateau' ? 'plateau-source' : 'scope'
  }

  function continueToOptions() {
    exportPreview = null
    step = 'options'
  }

  let formatLabel = $derived(
    format === 'plateau' ? $t('Export.Format.Plateau', 'PLATEAU Context') :
    format === 'tiles3d' ? $t('Export.Format.Tiles3d', '3D Tiles') :
    format === 'citygml' ? $t('Export.Format.CityGml', 'CityGML') :
    $t('Export.Title', 'Export')
  )

  let selectedPlateauTileCount = $derived(selectedPlateauTiles.size)
  let selectedPlateauSize = $derived(
    plateauTiles
      .filter((tile: PlateauTile) => selectedPlateauTiles.has(tile.id))
      .reduce((sum: number, tile: PlateauTile) => sum + (tile.fileSize || 0), 0)
  )

  // ─── Frame: steps in the sidebar, map or sheet ──────────────────────────────
  const flowSteps = $derived(
    format === 'plateau'
      ? [
          { id: 'plateau-source', label: $t('Import.Flow.Data', 'Choose data') },
          { id: 'plateau-scan', label: $t('Import.Flow.Scan', 'Scan folder') },
          { id: 'plateau-select', label: $t('Export.Tiles.SelectTitle', 'Select Tiles') },
          { id: 'options', label: $t('Export.Flow.Options', 'Options') },
          { id: 'review', label: $t('Export.Flow.Review', 'Review') },
          { id: 'export', label: $t('Export.Flow.Export', 'Export') }
        ]
      : [
          { id: 'scope', label: $t('Export.Flow.Scope', 'Scope') },
          { id: 'options', label: $t('Export.Flow.Options', 'Options') },
          { id: 'review', label: $t('Export.Flow.Review', 'Review') },
          { id: 'export', label: $t('Export.Flow.Export', 'Export') }
        ]
  )
  // The model check runs under the first step.
  const flowCurrent = $derived(step === 'preflight' ? flowSteps[0].id : step)
  const flowCompleted = $derived.by(() => {
    const index = flowSteps.findIndex((s) => s.id === flowCurrent)
    const done = new Set(flowSteps.slice(0, Math.max(0, index)).map((s) => s.id))
    if (exportProgress?.complete) done.add('export')
    return done
  })
  const flowStep = $derived(flowSteps.find((s) => s.id === flowCurrent) ?? flowSteps[0])
  const busy = $derived(exporting || preparingPreview || plateauScanning)

  // Only steps already passed can be opened from the sidebar, and not while a job runs.
  function openStep(id: string) {
    if (busy || id === 'plateau-scan' || id === 'export') return
    const target = flowSteps.findIndex((s) => s.id === id)
    const current = flowSteps.findIndex((s) => s.id === flowCurrent)
    if (target < 0 || target >= current) return
    if (id === 'review' && !exportPreview) return
    if (id === 'plateau-select' && plateauTiles.length === 0) return
    error = null
    step = id as ExportState
  }

  $effect(() => {
    workflow.set(
      step === 'format' || step === 'cesium' || !format
        ? null
        : { route: '/export', steps: flowSteps, current: flowCurrent, completed: flowCompleted, onStep: openStep }
    )
  })
  onDestroy(() => workflow.set(null))

  const showMap = $derived(format === 'plateau' && ['plateau-scan', 'plateau-select', 'options', 'review', 'export'].includes(step))
  const canGoBack = $derived(step !== 'format' && step !== 'export' && !busy)
  let inspectorOpen = $state(true)

  const optionsBlocked = $derived(
    preparingPreview ||
      !outputFolder ||
      (format === 'plateau' && !plateauOptions.formats.shapefile && !plateauOptions.formats.dxf) ||
      (format === 'tiles3d' && scope === 'view' && !selectedTiles3dViewUniqueId)
  )

  const exportBarSummary = $derived(
    outputFolder ? `${formatLabel} → ${outputFolder}` : formatLabel
  )
</script>


{#snippet panel()}
  {#if error && step !== 'export'}
    <Banner tone="danger" onclose={() => (error = null)} closeLabel={$t('Common.Dismiss', 'Dismiss')}>{error}</Banner>
  {/if}

  {#if step === 'preflight'}
    {#if !readinessChecked}
      <Progress label={$t('Problems.Checking', 'Checking the project…')} />
    {:else if $blocked}
      <BlockedNotice />
    {/if}
  {:else if step === 'plateau-source'}
    <PlateauSourcePanel {browsePlateauFolder} bind:plateauFolderPath {startPlateauScan} />
  {:else if step === 'plateau-scan'}
    <PlateauScanStep {plateauScanCancel} {plateauScanProgress} />
  {:else if step === 'plateau-select'}
    <PlateauSelectPanel {continueToPlateauOptions} {plateauTiles} {selectedPlateauSize} {selectedPlateauTileCount} />
  {:else if step === 'scope'}
    <ScopeStep {continueToOptions} {scope} {setScope} />
  {:else if step === 'options'}
    <Field label={$t('Export.OutputFolder', 'Output Folder')} id="export-output-folder">
      <div class="flex gap-1.5">
        <Input id="export-output-folder" class="min-w-0 flex-1" mono bind:value={outputFolder} placeholder={$t('Export.SelectFolder', 'Select folder...')} />
        <Button icon="folder-open" onclick={browseOutputFolder}>{$t('Common.Browse', 'Browse')}</Button>
      </div>
    </Field>

    {#if format === 'plateau'}
      <PlateauOptions
        {browseKibanFolder}
        {plateauFolderPath}
        bind:plateauKibanFolderPath
        {plateauKibanLayerOptions}
        bind:plateauOptions
        {selectedKibanLayers}
        {selectedPlateauTileCount}
        {toggleKibanLayer}
      />
    {:else if format === 'tiles3d'}
      <Tiles3dOptions
        bind:exportPreview
        {scope}
        bind:selectedTiles3dLinkIds
        bind:selectedTiles3dViewUniqueId
        bind:sendToCesiumViewer
        {tiles3dLinks}
        bind:tiles3dOptions
        {tiles3dViews}
      />
    {:else if format === 'citygml'}
      <CityGmlOptions bind:citygmlOptions />
    {/if}
  {:else if step === 'review'}
    <ReviewStep {exportPreview} {fmt} {format} {formatLabel} {formatSignedMeters} {outputFolder} projectEpsg={$projectSnapshot.crsEpsg ?? null} {scope} />
  {:else if step === 'export'}
    <ExportProgress
      {cesiumPushStatus}
      {error}
      {exportCancel}
      {exportProgress}
      {exporting}
      {fmt}
      {formatLabel}
      {goBack}
      {outputFolder}
      projectEpsg={$projectSnapshot.crsEpsg ?? null}
      {resetExport}
      retryExport={startExport}
    />
  {/if}
{/snippet}

{#snippet backBar()}
  {#if step === 'options' || step === 'review'}
    <ContinueBar onback={canGoBack ? goBack : undefined} backLabel={$t('Common.Back', 'Back')} context={exportBarSummary}>
      {#if step === 'options'}
        <Button variant="primary" iconAfter="arrow-right" onclick={prepareExport} disabled={optionsBlocked} busy={preparingPreview}>
          {preparingPreview ? $t('Export.Prepare.Preparing', 'Preparing...') : $t('Export.Action.Preview', 'Preview Export')}
        </Button>
      {:else if step === 'review' && exportPreview}
        <Button variant="primary" icon="download" onclick={startExport} disabled={exporting} busy={exporting}>
          {$t('Export.Action.Export', 'Export')}
        </Button>
      {/if}
    </ContinueBar>
  {:else if canGoBack}
    <ContinueBar onback={goBack} backLabel={$t('Common.Back', 'Back')} />
  {/if}
{/snippet}

{#if step === 'format'}
  <!-- Home: one row per format on the sheet. -->
  <section class="flex h-full min-h-0 flex-col">
    <StepBar title={$t('Export.Title', 'Export')} promise={$t('Export.FormatIntro', 'Select an export format to begin exporting your Revit model.')} />
    <div class="min-h-0 flex-1 overflow-auto px-5 pb-5">
      {#if hasProject($projectSnapshot)}
        <!-- The system every export starts from: the one the status bar names. -->
        {#if $projectSnapshot.crsEpsg != null}
          <p class="mb-3 text-small text-muted-foreground" data-testid="export-project-crs">
            {$t('Export.ProjectCrs', 'Project coordinates')}: <span class="font-mono text-foreground">{formatCrsLabel($projectSnapshot.crsEpsg, $t)}</span>
          </p>
        {:else}
          <Banner tone="warning" class="mb-3" title={$t('Export.ProjectCrs.None.Title', 'No coordinate system')}>
            {$t('Export.ProjectCrs.None', 'Exports need the project coordinate system. Set it up in Coordinates first.')}
            {#snippet actions()}
              <Button size="sm" icon="map-pin" onclick={() => (window.location.hash = '/georeference')}>{$t('Export.ProjectCrs.Open', 'Open Coordinates')}</Button>
            {/snippet}
          </Banner>
        {/if}
      {/if}
      <FormatChooser {openCesiumExport} {openFloorPlanExport} {selectFormat} />
    </div>
  </section>
{:else if step === 'cesium'}
  <CesiumPanel
    {cesiumError}
    bind:cesiumKeepVersions
    bind:cesiumLod
    bind:cesiumOutputFolder
    bind:cesiumPreciseCrs
    bind:cesiumProfile
    {cesiumProgress}
    bind:cesiumPush
    {cesiumResult}
    {cesiumRunning}
    {cesiumState}
    bind:cesiumViewerUrl
    {closeCesiumExport}
    {pickCesiumOutputFolder}
    {runCesiumExport}
  />
{:else if showMap}
  <section class="flex h-full min-h-0 flex-col">
    <div class="relative flex min-h-0 flex-1">
      <div class="relative min-w-0 flex-1">
        <LeafletMap
          bind:this={mapRef}
          on:overlayClick={handlePlateauTileClick}
          on:overlayRectangleSelect={handlePlateauRectangleSelect}
        />
        {#if step === 'plateau-select' && plateauTiles.length > 0}
          <PlateauSelectOverlay {fmt} {plateauTiles} {selectAllPlateauTiles} {selectNoPlateauTiles} {selectedPlateauTileCount} />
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
          aria-label={formatLabel}
        >
          <StepBar compact={showMap} title={flowStep.label} step={stepNumber({ steps: flowSteps, current: flowCurrent })} of={flowSteps.length} promise={formatLabel}>
            {#snippet actions()}
              {#if $narrow}
                <Button variant="ghost" size="sm" icon="x" aria-label={$t('Common.Hide', 'Hide')} onclick={() => (inspectorOpen = false)} />
              {/if}
            {/snippet}
          </StepBar>
          <div class="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto px-5 pb-5">
            {@render panel()}
          </div>
        </aside>
      {/if}
    </div>
    {@render backBar()}
  </section>
{:else}
  <!-- No map: the tool takes a readable column on the sheet. -->
  <section class="flex h-full min-h-0 flex-col">
    <StepBar compact={showMap} title={flowStep.label} step={stepNumber({ steps: flowSteps, current: flowCurrent })} of={flowSteps.length} promise={formatLabel} />
    <div class="min-h-0 flex-1 overflow-auto px-5 pb-5">
      <div class="flex max-w-[560px] flex-col gap-3">
        {@render panel()}
      </div>
    </div>
    {@render backBar()}
  </section>
{/if}
