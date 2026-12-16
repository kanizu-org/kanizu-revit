<script lang="ts">
  import { onDestroy, onMount, tick } from 'svelte'
  import { startJob } from '$lib/bridge/jobs'
  import { on, request } from '$lib/bridge/rpc'
  import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
  import { parseManualCoordinate } from '$lib/georeference/manualCoordinate'
  import type {
    GeoreferenceGridCandidate,
    GeoreferenceBasePointResponse,
    GeoreferenceBasePointSnapshot,
    GeoreferenceCurrentStateResponse,
    GeoreferenceManualProjectBasePoint,
    PlateauOnlineArea,
    PlateauOnlineCatalogResponse
  } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { filterPlateauAreas, hasPlateauAreaCoordinates } from '$lib/search/plateauAreaSearch'
  import { notifyProjectContextChanged } from '$lib/projectContext'
  import { Banner, Button } from '$lib/kit'
  import { ContinueBar, StepBar, focusRequest, narrow, readiness, refreshReadiness, stepNumber, takeFocusRequest, workflow, type ProblemTarget } from '$lib/shell'
  import LeafletMap from '$lib/ui/LeafletMap.svelte'
  import type { AreaInputMode, CrsGroup } from './steps/types'
  import ReviewStep from './steps/ReviewStep.svelte'
  import CrsStep from './steps/CrsStep.svelte'
  import ConfirmStep from './steps/ConfirmStep.svelte'
  import AreaStep from './steps/AreaStep.svelte'
  import GridsStep from './steps/GridsStep.svelte'
  import PreviewStep from './steps/PreviewStep.svelte'
  import ApplyStep from './steps/ApplyStep.svelte'

  // Fills {0}/{1} placeholders in a localized template (keeps language-specific word order).
  function fmt(template: string, ...args: (string | number)[]): string {
    return template.replace(/\{(\d+)\}/g, (_, i) => String(args[Number(i)] ?? ''))
  }

  // Corrected workflow restored from the original WPF window:
  //   1. Review current setup
  //   2. Select CRS            -> Survey Point resolves automatically to the CRS origin (projected 0,0)
  //   3. Select Area           -> map/search seeds grid candidates, exact coordinates skip grids
  //   4. Select Project Grids  -> map/search only; Project Base Point = south-west corner of the extent
  //   5. Preview               -> review the change before applying
  //   6. Apply
  //
  // When an existing coordinate setup is detected the user can take a shortcut ("Confirm existing
  // setup") that skips the area/grids/preview steps and only asks for the CRS before saving the
  // shared metadata. The stepper reflects that with a 3-step list.
  let inputMode = $state<AreaInputMode>('map')

  const fullSteps = $derived([
    { id: 'review', label: $t('Georef.Wizard.Step.Review', 'Review Current Setup'), description: $t('Georef.Wizard.Step.ReviewDesc', 'Check existing georeference state') },
    { id: 'crs', label: $t('Georef.Wizard.Step.Crs', 'Select CRS'), description: $t('Georef.Wizard.Step.CrsDesc', 'Survey Point resolves to the CRS origin') },
    { id: 'area', label: $t('Georef.Wizard.Step.Area', 'Select Area'), description: $t('Georef.Wizard.Step.AreaDesc', 'Click the map or enter coordinates') },
    ...(inputMode === 'manual' ? [] : [{ id: 'grids', label: $t('Georef.Wizard.Step.Grids', 'Select Project Grids'), description: $t('Georef.Wizard.Step.GridsDesc', 'Project Base Point = south-west corner') }]),
    { id: 'preview', label: $t('Georef.Wizard.Step.Preview', 'Preview Changes'), description: $t('Georef.Wizard.Step.PreviewDesc', 'Review before applying') },
    { id: 'apply', label: $t('Georef.Wizard.Step.Apply', 'Apply'), description: $t('Georef.Wizard.Step.ApplyDesc', 'Commit georeference to Revit') }
  ])
  const confirmSteps = $derived([
    { id: 'review', label: $t('Georef.Wizard.Step.Review', 'Review Current Setup'), description: $t('Georef.Wizard.Step.ReviewDesc', 'Check existing georeference state') },
    { id: 'confirm', label: $t('Georef.Wizard.Step.Confirm', 'Confirm Setup'), description: $t('Georef.Wizard.Step.ConfirmDesc', 'Save metadata for existing coordinates') },
    { id: 'apply', label: $t('Georef.Wizard.Step.Apply', 'Apply'), description: $t('Georef.Wizard.Step.ApplyMetaDesc', 'Commit metadata to Revit') }
  ])

  let currentStep = $state('review')
  let completedSteps = $state(new Set<string>())

  let selectedCrs = $state('EPSG:6677')
  let surveyOrigin = $state<{ lat: number; lon: number } | null>(null)
  let confirmingCrs = $state(false)

  let manualEasting = $state('')
  let manualNorthing = $state('')
  let areaSearchText = $state('')
  let areaSearchCatalog = $state<PlateauOnlineArea[]>([])
  let areaSearchCatalogLoading = $state(false)
  let areaSearchCatalogProgress = $state<any>(null)
  let areaSearchCatalogCancel = $state<(() => void) | null>(null)
  let areaSearchCatalogRun = 0
  let selectedAreaSearchArea = $state<PlateauOnlineArea | null>(null)
  let selectedAreaSearchLocation = $state<{ lat: number; lon: number; zoom: number } | null>(null)
  let areaSearchLocationLoading = $state(false)
  let areaSearchLocationRun = 0

  let gridGeoJson = $state<any | null>(null)
  let candidates = $state<GeoreferenceGridCandidate[]>([])
  let selectedGrids = $state<Set<string>>(new Set())
  let basePoint = $state<GeoreferenceBasePointResponse | null>(null)
  let basePointSource = $state<'grid' | 'manual' | null>(null)

  const hasStoredCrs = $derived($readiness.loaded && !$readiness.findings.some((f) => f.code === 'missing-crs'))

  let currentState = $state<GeoreferenceCurrentStateResponse | null>(null)
  let reviewedDocumentId = $state<string | null>(null)
  let currentStateError = $state<string | null>(null)
  let currentStateLoading = $state(false)
  // Monotonic generation bumped on every reset / document switch so stale in-flight RPC responses
  // from a previous Revit model are dropped instead of mutating the new model's wizard state.
  let documentGeneration = 0

  // The user must explicitly opt into the new-setup flow when the model already has shared
  // coordinates; otherwise the web shell should default to confirming what Revit already says.
  let overrideExistingSetup = $state(false)

  let applyResult = $state<{ success: boolean; message: string } | null>(null)
  let applying = $state(false)
  let error = $state<string | null>(null)

  let hasUndoSnapshot = $state(false)
  let undoSummary = $state('')
  let reverting = $state(false)

  let mapRef = $state<LeafletMap | null>(null)

  let crsGroups = $state<CrsGroup[]>([])
  let crsLoading = $state(false)

  const allCrsOptions = $derived(
    crsGroups.flatMap(g => g.entries.map(e => ({ code: `EPSG:${e.epsgCode}`, name: e.name })))
  )

  onMount(() => {
    const offDocumentChanged = on('document.changed', (evt) => {
      const nextId = evt?.documentId ?? ''
      const currentId = reviewedDocumentId ?? currentState?.documentId ?? ''
      if (currentId && nextId === currentId) {
        // Same open document (e.g. title changed on Save / Save As): keep wizard state intact.
        if (currentState && typeof evt?.documentTitle === 'string') {
          currentState.documentTitle = evt.documentTitle
        }
        return
      }

      // Active Revit model switched, closed, or changed while initial load was still in flight:
      // reset() bumps documentGeneration so every stale in-flight request is dropped.
      const hadReviewedDocument = Boolean(currentId)
      reset()
      reviewedDocumentId = nextId || null
      currentState = null
      hasUndoSnapshot = false
      undoSummary = ''
      if (nextId) {
        void Promise.all([refreshReadiness(), loadCurrentState(), loadUndoState()])
      }
      // An empty event during the initial load has no reviewed document, but still needs a message.
      if (hadReviewedDocument || !nextId) {
        const title = nextId ? evt?.documentTitle : ''
        error = title
          ? $t(
              'Georef.Wizard.Error.DocumentChanged',
              `Active Revit model changed to '${title}'. Review the new model's setup before applying.`
            )
          : $t(
              'Georef.Wizard.Error.DocumentClosed',
              'The active Revit model was closed. Open a project to continue.'
            )
      }
    })
    void Promise.all([refreshReadiness(), loadCurrentState(), loadAvailableCrs(), loadUndoState()])
    return () => {
      offDocumentChanged()
    }
  })

  async function loadAvailableCrs() {
    crsLoading = true
    try {
      const result = await request('georeference.getAvailableCrs', {})
      crsGroups = result.groups ?? []
    } catch {
      crsGroups = []
    } finally {
      crsLoading = false
    }
  }

  async function loadUndoState() {
    const gen = documentGeneration
    try {
      const result = await request('georeference.hasUndoSnapshot', {})
      if (gen !== documentGeneration) return
      hasUndoSnapshot = result.hasSnapshot
      undoSummary = result.summary ?? ''
    } catch {
      if (gen !== documentGeneration) return
      hasUndoSnapshot = false
    }
  }

  async function revertGeoreference() {
    if (reverting) return
    const gen = documentGeneration
    reverting = true
    error = null
    try {
      const result = await request('georeference.revert', {
        documentId: currentState?.documentId
      })
      if (gen !== documentGeneration) return
      if (result.success) {
        hasUndoSnapshot = false
        undoSummary = ''
        await Promise.all([refreshReadiness(), loadCurrentState()])
        if (gen !== documentGeneration) return
        notifyProjectContextChanged()
      }
    } catch (err: any) {
      if (gen !== documentGeneration) return
      error = err.message || $t('Georef.Revert.Error', 'Failed to revert georeference')
    } finally {
      if (gen === documentGeneration) {
        reverting = false
      }
    }
  }

  async function loadCurrentState() {
    const gen = documentGeneration
    currentStateLoading = true
    currentStateError = null
    try {
      const nextState = await request('georeference.getCurrentState', {})
      if (gen !== documentGeneration) return
      if (reviewedDocumentId && nextState.documentId && nextState.documentId !== reviewedDocumentId) {
        // reset() drops the undo-state request that ran beside this one, so ask again.
        reset()
        void loadUndoState()
      }
      currentState = nextState
      reviewedDocumentId = nextState.documentId ?? null
    } catch (err: any) {
      if (gen !== documentGeneration) return
      currentStateError = err.message || $t('Georef.Wizard.Error.ReadState', 'Failed to read the current Revit project state')
      currentState = null
    } finally {
      if (gen === documentGeneration) {
        currentStateLoading = false
      }
    }
  }

  const hasDetectedExistingPointSetup = $derived(
    currentState?.hasDetectedExistingPointSetup ?? false
  )

  // Feet tolerance for "at the internal origin", matching the backend ExistingSetupDetector.
  const ORIGIN_TOLERANCE_FEET = 0.0001

  function isAtInternalOrigin(point: GeoreferenceBasePointSnapshot | undefined): boolean {
    if (!point) return false
    return Math.abs(point.xFeet) < ORIGIN_TOLERANCE_FEET
      && Math.abs(point.yFeet) < ORIGIN_TOLERANCE_FEET
      && Math.abs(point.zFeet) < ORIGIN_TOLERANCE_FEET
  }

  // Pristine new project: both points coincide at the internal origin (0,0) with no
  // project-position offset/angle and no stored GeoSuite metadata. Such a project has
  // nothing real to "confirm", so route it to the new-setup flow instead.
  const isPristineNewProject = $derived.by(() => {
    const s = currentState
    if (!s || s.existingSetupDetected) return false
    return isAtInternalOrigin(s.projectBasePoint) && isAtInternalOrigin(s.surveyPoint)
  })

  // Only treat the model as having an existing setup to confirm when it is NOT pristine.
  const treatAsExistingSetup = $derived(hasDetectedExistingPointSetup && !isPristineNewProject)

  const isConfirmExistingSetupMode = $derived(
    treatAsExistingSetup && !overrideExistingSetup
  )
  const steps = $derived(isConfirmExistingSetupMode ? confirmSteps : fullSteps)

  // When an existing setup is detected, pre-select the stored CRS in the dropdown so the user
  // does not have to re-pick it. Runs once per currentState load; user can still override.
  $effect(() => {
    const stored = currentState?.storedCrsEpsgCode
    if (stored == null) return
    const candidate = `EPSG:${stored}`
    if (!allCrsOptions.some(o => o.code === candidate)) return
    if (selectedCrs !== candidate) {
      selectedCrs = candidate
    }
  })

  function markComplete(stepId: string) {
    completedSteps.add(stepId)
    completedSteps = new Set(completedSteps)
  }

  function handleStepClick(stepId: string) {
    // In confirm-existing mode the area/grids/preview steps are skipped entirely; the stepper
    // still lists them as disabled in the visual layout, but guard against any direct clicks.
    if (isConfirmExistingSetupMode && (stepId === 'area' || stepId === 'grids' || stepId === 'preview')) {
      return
    }
    currentStep = stepId
    if (currentStep === 'grids' && gridGeoJson) {
      renderGrids()
    }
  }

  async function confirmCrs() {
    if (confirmingCrs) return
    const gen = documentGeneration
    confirmingCrs = true
    error = null
    try {
      const origin = await request('georeference.getCrsOrigin', { crsCode: selectedCrs })
      if (gen !== documentGeneration) return
      surveyOrigin = origin
      markComplete('crs')
      currentStep = 'area'
    } catch (err: any) {
      if (gen !== documentGeneration) return
      error = err.message || $t('Georef.Wizard.Error.CrsOrigin', 'Failed to resolve the CRS origin')
    } finally {
      if (gen === documentGeneration) {
        confirmingCrs = false
      }
    }
  }

  function handleMapClick(event: CustomEvent<{ lat: number; lon: number }>) {
    if (currentStep === 'area' && inputMode === 'map') {
      loadGrids(event.detail.lat, event.detail.lon)
    }
  }

  function manualProjectBasePointPayload(): GeoreferenceManualProjectBasePoint | null {
    const easting = parseManualCoordinate(manualEasting)
    const northing = parseManualCoordinate(manualNorthing)
    if (easting === null || northing === null) {
      error = $t('Georef.Wizard.Error.InvalidEastingNorthing', 'Enter valid Easting and Northing values.')
      return null
    }

    return { easting, northing }
  }

  async function resolveManualBasePoint() {
    const projectBasePoint = manualProjectBasePointPayload()
    if (!projectBasePoint) {
      return
    }

    const gen = documentGeneration
    error = null
    try {
      const resolved = await request('georeference.resolveManualBasePoint', {
        crsCode: selectedCrs,
        projectBasePoint
      })
      if (gen !== documentGeneration) return
      basePoint = resolved
      basePointSource = 'manual'
      selectedGrids = new Set()
      candidates = []
      gridGeoJson = null
      mapRef?.clearFeatureSelectionOverlay()
      if (basePoint) {
        mapRef?.setView(basePoint.lat, basePoint.lon, 13)
      }
      markComplete('area')
      markComplete('preview')
      currentStep = 'preview'
    } catch (err: any) {
      if (gen !== documentGeneration) return
      basePoint = null
      basePointSource = null
      error = err.message || $t('Georef.Wizard.Error.BasePoint', 'Failed to resolve the Project Base Point')
    }
  }

  function setInputMode(mode: AreaInputMode) {
    inputMode = mode
    if (mode === 'search') {
      void loadAreaSearchCatalog()
    }
  }

  async function loadAreaSearchCatalog() {
    if (areaSearchCatalogLoading || areaSearchCatalog.length > 0) return

    areaSearchCatalogLoading = true
    areaSearchCatalogProgress = null
    error = null
    const run = ++areaSearchCatalogRun

    const job = startJob<PlateauOnlineCatalogResponse>(
      'plateau.onlineCatalog',
      {},
      { onProgress: (p) => { if (run === areaSearchCatalogRun) areaSearchCatalogProgress = p } }
    )
    areaSearchCatalogCancel = job.cancel

    try {
      const result = await job.result
      if (run === areaSearchCatalogRun) {
        areaSearchCatalog = result.areas || []
      }
    } catch (err: any) {
      if (run === areaSearchCatalogRun) {
        error = err.message || $t('Georef.Wizard.Error.AreaSearchCatalog', 'Failed to load searchable PLATEAU areas')
      }
    } finally {
      if (run === areaSearchCatalogRun) {
        areaSearchCatalogLoading = false
        areaSearchCatalogCancel = null
      }
    }
  }

  function handleAreaSearchInput(event: Event) {
    areaSearchText = (event.currentTarget as HTMLInputElement).value
    areaSearchLocationRun += 1
    selectedAreaSearchArea = null
    selectedAreaSearchLocation = null
    areaSearchLocationLoading = false
  }

  async function selectAreaSearchArea(area: PlateauOnlineArea) {
    const run = ++areaSearchLocationRun
    selectedAreaSearchArea = area
    selectedAreaSearchLocation = null
    areaSearchLocationLoading = false
    error = null

    if (hasPlateauAreaCoordinates(area)) {
      applyAreaSearchLocation(area, area.latitude, area.longitude, 12)
      return
    }

    areaSearchLocationLoading = true
    try {
      const location = await request('plateau.areaLocation', { areaCode: area.code })
      if (run !== areaSearchLocationRun) return
      applyAreaSearchLocation(area, location.latitude, location.longitude, location.zoom || 12)
    } catch (err: any) {
      if (run === areaSearchLocationRun) {
        error = err.message || $t('Georef.Wizard.Error.AreaSearchCoordinates', 'Could not resolve a map location for the selected area.')
      }
    } finally {
      if (run === areaSearchLocationRun) {
        areaSearchLocationLoading = false
      }
    }
  }

  function applyAreaSearchLocation(area: PlateauOnlineArea, lat: number, lon: number, zoom: number) {
    selectedAreaSearchLocation = { lat, lon, zoom }
    mapRef?.clearFeatureSelectionOverlay()
    mapRef?.setView(lat, lon, zoom)
    mapRef?.setMarker(lat, lon, area.displayLabel || area.label || area.code)
  }

  function loadGridsFromSearch() {
    const location = selectedAreaSearchLocation
    if (!location) {
      error = $t('Georef.Wizard.Error.SelectSearchArea', 'Select a search result first.')
      return
    }

    loadGrids(location.lat, location.lon)
  }

  async function loadGrids(lat: number, lon: number) {
    const gen = documentGeneration
    error = null
    basePoint = null
    basePointSource = null
    try {
      const result = await request('georeference.getGridCandidates', { lat, lon, crsCode: selectedCrs })
      if (gen !== documentGeneration) return
      candidates = result.candidates ?? []
      gridGeoJson = JSON.parse(result.overlayGeoJson)
      selectedGrids = new Set()
      markComplete('area')
      currentStep = 'grids'
      mapRef?.setView(lat, lon, 13)
      renderGrids(true)
    } catch (err: any) {
      if (gen !== documentGeneration) return
      error = err.message || $t('Georef.Wizard.Error.GridCandidates', 'Failed to load grid candidates')
    }
  }

  function renderGrids(fitBounds = false) {
    if (!mapRef || !gridGeoJson) return
    for (const feature of gridGeoJson.features ?? []) {
      const id = feature.properties?.featureId ?? feature.properties?.tileId
      feature.properties.isSelected = selectedGrids.has(id)
    }
    mapRef.showFeatureSelectionOverlay(JSON.stringify(gridGeoJson), true, fitBounds)
  }

  function handleOverlayClick(event: CustomEvent<{ featureId: string }>) {
    if (currentStep === 'grids') {
      toggleGrid(event.detail.featureId)
    }
  }

  function handleRectangleSelect(event: CustomEvent<{ featureIds: string[] }>) {
    if (currentStep !== 'grids') return
    for (const id of event.detail.featureIds) {
      selectedGrids.add(id)
    }
    selectedGrids = new Set(selectedGrids)
    renderGrids()
    resolveBasePoint()
  }

  function toggleGrid(featureId: string) {
    if (selectedGrids.has(featureId)) {
      selectedGrids.delete(featureId)
    } else {
      selectedGrids.add(featureId)
    }
    selectedGrids = new Set(selectedGrids)
    renderGrids()
    resolveBasePoint()
  }

  function selectAllGrids() {
    selectedGrids = new Set(candidates.map(c => c.tileId))
    renderGrids()
    resolveBasePoint()
  }

  function clearGrids() {
    selectedGrids = new Set()
    basePoint = null
    basePointSource = null
    renderGrids()
  }

  async function resolveBasePoint() {
    if (selectedGrids.size === 0) {
      basePoint = null
      basePointSource = null
      return
    }
    const gen = documentGeneration
    try {
      const resolved = await request('georeference.resolveGridBasePoint', {
        selectedMeshCodes: Array.from(selectedGrids),
        crsCode: selectedCrs
      })
      if (gen !== documentGeneration) return
      basePoint = resolved
      basePointSource = 'grid'
      markComplete('grids')
      error = null
    } catch (err: any) {
      if (gen !== documentGeneration) return
      basePoint = null
      basePointSource = null
      error = err.message || $t('Georef.Wizard.Error.BasePoint', 'Failed to resolve the Project Base Point')
    }
  }

  function goToPreview() {
    if (selectedGrids.size > 0 && basePoint) {
      markComplete('preview')
      currentStep = 'preview'
    }
  }

  async function applyGeoreference() {
    const gen = documentGeneration
    applying = true
    error = null
    try {
      const manualProjectBasePoint = !isConfirmExistingSetupMode && basePointSource === 'manual' && basePoint
        ? { easting: basePoint.easting, northing: basePoint.northing }
        : null
      const result = await request('georeference.apply', {
        crsCode: selectedCrs,
        documentId: currentState?.documentId,
        selectedMeshCodes: isConfirmExistingSetupMode || basePointSource === 'manual' ? [] : Array.from(selectedGrids),
        ...(manualProjectBasePoint ? { manualProjectBasePoint } : {}),
        confirmExistingSetup: isConfirmExistingSetupMode
      })
      if (gen !== documentGeneration) return
      applyResult = result
      markComplete('apply')
      await Promise.all([refreshReadiness(), loadCurrentState()])
      if (gen !== documentGeneration) return
      notifyProjectContextChanged()
    } catch (err: any) {
      if (gen !== documentGeneration) return
      error = err.message || $t('Georef.Wizard.Error.Apply', 'Failed to apply georeference')
    } finally {
      if (gen === documentGeneration) {
        applying = false
      }
    }
  }

  // The Reset button. reset() drops every in-flight request, including a state load or the reload
  // that follows an apply or revert, so the wizard reads the model again.
  function resetWizard() {
    reset()
    void Promise.all([refreshReadiness(), loadCurrentState(), loadUndoState()])
  }

  function reset() {
    documentGeneration += 1
    inputMode = 'map'
    selectedCrs = 'EPSG:6677'
    surveyOrigin = null
    confirmingCrs = false
    applying = false
    reverting = false
    currentStateLoading = false
    currentStateError = null
    gridGeoJson = null
    candidates = []
    selectedGrids = new Set()
    basePoint = null
    basePointSource = null
    applyResult = null
    error = null
    manualEasting = ''
    manualNorthing = ''
    areaSearchCatalogRun += 1
    areaSearchLocationRun += 1
    areaSearchCatalogCancel?.()
    areaSearchCatalogCancel = null
    areaSearchCatalogLoading = false
    areaSearchLocationLoading = false
    areaSearchText = ''
    areaSearchCatalogProgress = null
    selectedAreaSearchArea = null
    selectedAreaSearchLocation = null
    completedSteps = new Set()
    overrideExistingSetup = false
    currentStep = 'review'
    mapRef?.clearFeatureSelectionOverlay()
    mapRef?.clearMarker()
  }

  // Keep the Survey Point (CRS origin) and Project Base Point visible on the map as confirmation.
  // Reads the reactive state first so the effect stays subscribed even before mapRef is bound.
  $effect(() => {
    const map = mapRef
    if (!map) return

    const refs: Array<{ latitude: number; longitude: number; title?: string; kind?: string }> = []

    if (isConfirmExistingSetupMode && currentState) {
      // Confirm-existing flow: show the coordinates that were detected in the active Revit model
      // so the user can sanity-check them before saving the shared metadata.
      const surveyLat = currentState.surveyPoint.estimatedLatitudeDegrees
      const surveyLon = currentState.surveyPoint.estimatedLongitudeDegrees
      if (surveyLat != null && surveyLon != null) {
        refs.push({ latitude: surveyLat, longitude: surveyLon, title: $t('Georef.Wizard.Marker.SurveyExisting', 'Survey Point (existing)'), kind: 'survey' })
      }
      const pbpLat = currentState.projectBasePoint.estimatedLatitudeDegrees
      const pbpLon = currentState.projectBasePoint.estimatedLongitudeDegrees
      if (pbpLat != null && pbpLon != null) {
        refs.push({ latitude: pbpLat, longitude: pbpLon, title: $t('Georef.Wizard.Marker.PbpExisting', 'Project Base Point (existing)'), kind: 'projectBasePoint' })
      }
    } else {
      // New-setup flow: show the points as they are computed step-by-step.
      const survey = surveyOrigin
      const pbp = basePoint
      if (survey) refs.push({ latitude: survey.lat, longitude: survey.lon, title: $t('Georef.Wizard.Marker.SurveyOrigin', 'Survey Point · CRS origin'), kind: 'survey' })
      if (pbp) refs.push({ latitude: pbp.lat, longitude: pbp.lon, title: $t('Georef.Wizard.ProjectBasePoint', 'Project Base Point'), kind: 'projectBasePoint' })
    }

    if (refs.length > 0) {
      map.clearMarker()
      map.showReferenceMarkers(refs)
    } else {
      map.clearReferenceMarkers()
    }
  })

  const selectedCrsRawName = $derived(allCrsOptions.find(o => o.code === selectedCrs)?.name)
  const selectedCrsDisplay = $derived(formatCrsLabel(selectedCrs, $t, selectedCrsRawName))
  const storedCrsRawName = $derived(
    currentState?.storedCrsEpsgCode != null
      ? allCrsOptions.find(o => o.code === `EPSG:${currentState?.storedCrsEpsgCode}`)?.name
      : undefined
  )
  const storedCrsDisplay = $derived(
    currentState?.storedCrsEpsgCode != null
      ? formatCrsLabel(currentState.storedCrsEpsgCode, $t, storedCrsRawName)
      : ''
  )
  const selectedMeshCodes = $derived(Array.from(selectedGrids).sort())
  const areaSearchResults = $derived(
    filterPlateauAreas(areaSearchCatalog, areaSearchText, {
      limit: 30
    })
  )
  // The sidebar lists the steps under Georeference; a step opens only once it is reached or done,
  // the same rule the old step column used.
  function openStep(stepId: string) {
    const currentIndex = steps.findIndex((s) => s.id === currentStep)
    const index = steps.findIndex((s) => s.id === stepId)
    if (index < 0) return
    if (index <= currentIndex || completedSteps.has(stepId)) handleStepClick(stepId)
  }

  $effect(() => {
    workflow.set({
      route: '/georeference',
      steps: steps.map(({ id, label }) => ({ id, label })),
      current: currentStep,
      completed: completedSteps,
      onStep: openStep
    })
  })
  onDestroy(() => workflow.set(null))

  // "Next problem" lands here from anywhere: open the step that fixes it (the CRS step is the
  // confirm step when an existing setup is being kept) and focus its field.
  const FIELD_IDS: Record<string, string> = { crs: 'crs-select', confirm: 'confirm-crs-select' }

  async function openProblem(target: ProblemTarget) {
    let stepId = target.step
    if (stepId === 'crs' && isConfirmExistingSetupMode) stepId = 'confirm'
    if (!steps.some((s) => s.id === stepId)) stepId = 'review'
    currentStep = stepId
    inspectorOpen = true
    await tick()
    const id = target.field ? FIELD_IDS[stepId] : undefined
    const element = id ? document.getElementById(id) : document.querySelector<HTMLElement>('[data-georef-panel] h1')
    if (element) {
      if (!id) element.setAttribute('tabindex', '-1')
      element.focus()
    }
  }

  $effect(() => {
    if ($focusRequest?.route !== '/georeference' || currentStateLoading || (!currentState && !currentStateError)) return
    const target = takeFocusRequest('/georeference')
    if (target) void openProblem(target)
  })

  const activeStep = $derived(steps.find((s) => s.id === currentStep) ?? steps[0])
  const activeStepNumber = $derived(stepNumber({ steps, current: currentStep }))

  // Below the fold width the inspector floats over the map and can be tucked away.
  let inspectorOpen = $state(true)

  function goBackStep() {
    if (currentStep === 'crs' || currentStep === 'confirm') currentStep = 'review'
    else if (currentStep === 'area') currentStep = 'crs'
    else if (currentStep === 'grids') currentStep = 'area'
    else if (currentStep === 'preview') currentStep = basePointSource === 'manual' ? 'area' : 'grids'
    else if (currentStep === 'apply') currentStep = isConfirmExistingSetupMode ? 'confirm' : 'preview'
  }

  const backButtonLabel = $derived.by(() => {
    if (currentStep === 'preview') {
      return basePointSource === 'manual'
        ? $t('Georef.Wizard.BackToCoordinates', 'Back to Coordinates')
        : $t('Georef.Wizard.BackToGrids', 'Back to Grids')
    }
    if (currentStep === 'apply') {
      return isConfirmExistingSetupMode
        ? $t('Georef.Wizard.BackToConfirmBtn', 'Back to Confirm')
        : $t('Georef.Wizard.BackToPreview', 'Back to Preview')
    }
    return $t('Common.Back', 'Back')
  })

  const showBackInFooter = $derived(currentStep !== 'review' && !(currentStep === 'apply' && applyResult))
  const showFooterBar = $derived(
    !(currentStep === 'apply' && applyResult) &&
    !(currentStep === 'review' && (currentStateLoading || !!currentStateError || !currentState || !currentState.isSupportedDocument))
  )

  const footerSummary = $derived.by(() => {
    if (currentStep === 'review') {
      if (!currentState) return ''
      if (!treatAsExistingSetup) return currentState.documentTitle || ''
      return overrideExistingSetup
        ? $t('Georef.Summary.New', 'Set up new coordinates')
        : fmt($t('Georef.Summary.Keep', 'Keep setup · {0}'), storedCrsDisplay || currentState.documentTitle)
    }
    if (currentStep === 'crs') return selectedCrsDisplay
    if (currentStep === 'confirm') return fmt($t('Georef.Summary.Confirm', 'Save metadata · {0}'), selectedCrsDisplay)
    if (currentStep === 'area') {
      if (inputMode === 'manual') return selectedCrsDisplay
      if (inputMode === 'search') {
        return selectedAreaSearchArea
          ? (selectedAreaSearchArea.displayLabel || selectedAreaSearchArea.label || selectedAreaSearchArea.code)
          : ''
      }
      return $t('Georef.Wizard.MapHint.Area', 'Click on the map to choose your project area')
    }
    if (currentStep === 'grids') return fmt($t('Georef.Wizard.GridsSelected', '{0} of {1} grids selected'), selectedGrids.size, candidates.length)
    if (currentStep === 'preview') return selectedCrsDisplay
    if (currentStep === 'apply') {
      return isConfirmExistingSetupMode
        ? fmt($t('Georef.Summary.Confirm', 'Save metadata · {0}'), selectedCrsDisplay)
        : fmt($t('Georef.Summary.Apply', 'Apply · {0}'), selectedCrsDisplay)
    }
    return ''
  })
</script>

<section class="flex h-full min-h-0 flex-col">
  <div class="relative flex min-h-0 flex-1">
    <div class="relative min-w-0 flex-1">
      <LeafletMap
        bind:this={mapRef}
        on:pointSelected={handleMapClick}
        on:overlayClick={handleOverlayClick}
        on:overlayRectangleSelect={handleRectangleSelect}
      />

      {#if (currentStep === 'area' && inputMode === 'map') || currentStep === 'grids'}
        <div class="pointer-events-none absolute left-1/2 top-3 z-[500] -translate-x-1/2 rounded-control border border-border bg-card/95 px-3 py-1 text-small text-foreground shadow-sm">
          {currentStep === 'grids'
            ? $t('Georef.Wizard.MapHint.Grids', 'Click grids to toggle · Shift+drag to select an area')
            : $t('Georef.Wizard.MapHint.Area', 'Click on the map to choose your project area')}
        </div>
      {/if}

      {#if $narrow && !inspectorOpen}
        <div class="absolute right-3 top-3 z-[1100]">
          <Button icon="panel-right-open" onclick={() => (inspectorOpen = true)}>{activeStep.label}</Button>
        </div>
      {/if}
    </div>

    {#if !$narrow || inspectorOpen}
      <aside
        class="flex w-[300px] shrink-0 flex-col border-l border-border bg-card {$narrow ? 'absolute inset-y-0 right-0 z-[1100] shadow-lg' : ''}"
        aria-label={$t('Georef.Wizard.SetupSteps', 'Setup Steps')}
        data-georef-panel
      >
        {#if $narrow}
          <StepBar compact title={activeStep.label} step={activeStepNumber} of={steps.length} promise={activeStep.description}>
            {#snippet actions()}
              <Button variant="ghost" size="sm" icon="x" aria-label={$t('Common.Hide', 'Hide')} onclick={() => (inspectorOpen = false)} />
            {/snippet}
          </StepBar>
        {:else}
          <StepBar compact title={activeStep.label} step={activeStepNumber} of={steps.length} promise={activeStep.description} />
        {/if}

        <div class="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto px-5 pb-5">
          {#if error}
            <Banner tone="danger">{error}</Banner>
          {/if}

          {#if currentStep === 'review'}
            <ReviewStep
              {currentState}
              {currentStateError}
              {currentStateLoading}
              {hasUndoSnapshot}
              bind:overrideExistingSetup
              {revertGeoreference}
              {reverting}
              storedCrsName={storedCrsRawName}
              {treatAsExistingSetup}
              {undoSummary}
            />
          {:else if currentStep === 'crs'}
            <CrsStep
              {crsGroups}
              {crsLoading}
              bind:selectedCrs
            />
          {:else if currentStep === 'confirm'}
            <ConfirmStep
              {crsGroups}
              {crsLoading}
              {currentState}
              bind:selectedCrs
              storedCrsName={storedCrsRawName}
            />
          {:else if currentStep === 'area'}
            <AreaStep
              {areaSearchCatalog}
              {areaSearchCatalogCancel}
              {areaSearchCatalogLoading}
              {areaSearchCatalogProgress}
              {areaSearchLocationLoading}
              {areaSearchResults}
              {areaSearchText}
              {basePoint}
              {basePointSource}
              {fmt}
              {handleAreaSearchInput}
              {inputMode}
              {loadAreaSearchCatalog}
              bind:manualEasting
              bind:manualNorthing
              {selectAreaSearchArea}
              {selectedAreaSearchArea}
              {selectedAreaSearchLocation}
              {selectedCrsDisplay}
              {setInputMode}
              {surveyOrigin}
            />
          {:else if currentStep === 'grids'}
            <GridsStep
              {basePoint}
              {candidates}
              {clearGrids}
              {fmt}
              {selectAllGrids}
              {selectedGrids}
              {toggleGrid}
            />
          {:else if currentStep === 'preview'}
            <PreviewStep
              {basePoint}
              {basePointSource}
              {currentState}
              {fmt}
              {hasStoredCrs}
              {selectedCrsDisplay}
              {selectedMeshCodes}
              storedCrsName={storedCrsRawName}
              {surveyOrigin}
            />
          {:else if currentStep === 'apply'}
            <ApplyStep
              {applyResult}
              {basePoint}
              {basePointSource}
              {currentState}
              {fmt}
              {isConfirmExistingSetupMode}
              reset={resetWizard}
              {selectedCrsDisplay}
              {selectedMeshCodes}
              {surveyOrigin}
            />
          {/if}
        </div>
      </aside>
    {/if}
  </div>

  {#if showFooterBar}
    <ContinueBar
      onback={showBackInFooter ? goBackStep : undefined}
      backLabel={backButtonLabel}
      backDisabled={applying || confirmingCrs}
      context={footerSummary}
    >
      {#snippet left()}
        {#if currentStep !== 'review' && currentStep !== 'apply'}
          <Button variant="ghost" size="sm" icon="rotate-ccw" onclick={resetWizard}>{$t('Georef.Wizard.Reset', 'Reset')}</Button>
        {/if}
      {/snippet}

      {#if currentStep === 'review' && currentState && currentState.isSupportedDocument}
        {#if treatAsExistingSetup}
          <Button variant="primary" iconAfter="arrow-right" onclick={() => (currentStep = overrideExistingSetup ? 'crs' : 'confirm')}>
            {$t('Common.Continue', 'Continue')}
          </Button>
        {:else}
          <Button variant="primary" iconAfter="arrow-right" onclick={() => (currentStep = 'crs')}>
            {$t('Georef.Wizard.SetupNew', 'Set up new coordinates')}
          </Button>
        {/if}
      {:else if currentStep === 'crs'}
        <Button variant="primary" iconAfter="arrow-right" busy={confirmingCrs} onclick={confirmCrs}>
          {confirmingCrs ? $t('Georef.Wizard.Resolving', 'Resolving…') : $t('Georef.Wizard.ConfirmCrs', 'Confirm CRS')}
        </Button>
      {:else if currentStep === 'confirm'}
        <Button variant="primary" iconAfter="arrow-right" onclick={() => { markComplete('confirm'); currentStep = 'apply' }}>
          {$t('Georef.Wizard.ContinueToSave', 'Continue to Save')}
        </Button>
      {:else if currentStep === 'area'}
        {#if inputMode === 'manual'}
          <Button variant="primary" iconAfter="arrow-right" onclick={resolveManualBasePoint}>
            {$t('Georef.Wizard.UseExactCoordinates', 'Use Exact Coordinates')}
          </Button>
        {:else if inputMode === 'search' && selectedAreaSearchArea}
          <Button variant="primary" iconAfter="arrow-right" onclick={loadGridsFromSearch} disabled={!selectedAreaSearchLocation || areaSearchLocationLoading}>
            {$t('Georef.Wizard.LoadGrids', 'Load Grids')}
          </Button>
        {/if}
      {:else if currentStep === 'grids'}
        <Button variant="primary" iconAfter="arrow-right" onclick={goToPreview} disabled={selectedGrids.size === 0 || !basePoint}>
          {$t('Georef.Wizard.ContinueToPreview', 'Continue to Preview')}
        </Button>
      {:else if currentStep === 'preview'}
        <Button variant="primary" iconAfter="arrow-right" onclick={() => (currentStep = 'apply')}>
          {$t('Georef.Wizard.ApplyChanges', 'Apply Changes')}
        </Button>
      {:else if currentStep === 'apply' && !applyResult}
        <Button variant="primary" onclick={applyGeoreference} busy={applying}>
          {#if isConfirmExistingSetupMode}
            {applying ? $t('Georef.Wizard.Saving', 'Saving…') : $t('Georef.Wizard.SaveMetadata', 'Save Metadata')}
          {:else}
            {applying ? $t('Georef.Wizard.Applying', 'Applying…') : $t('Georef.Wizard.ConfirmApply', 'Confirm Apply')}
          {/if}
        </Button>
      {/if}
    </ContinueBar>
  {/if}
</section>
