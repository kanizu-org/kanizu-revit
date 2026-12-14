import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.hoisted(() => {
  window.matchMedia = ((query: string) => ({
    matches: false,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {}
  })) as unknown as typeof window.matchMedia
})

import type { RpcEnvelope } from '$lib/bridge/rpc'

type MessageHandler = (event: MessageEvent) => void

let messageHandlers: MessageHandler[] = []
let postedMessages: RpcEnvelope[] = []

function setupMockWebView(): void {
  Object.defineProperty(window, 'chrome', {
    value: {
      webview: {
        addEventListener: vi.fn((event: string, handler: MessageHandler) => {
          if (event === 'message') messageHandlers.push(handler)
        }),
        postMessage: vi.fn((msg: RpcEnvelope) => {
          postedMessages.push(msg)
        })
      }
    },
    writable: true,
    configurable: true
  })
}

function emit(envelope: RpcEnvelope): void {
  const event = new MessageEvent('message', { data: envelope })
  messageHandlers.forEach((handler) => handler(event))
}

function reply(req: RpcEnvelope, payload: unknown): void {
  emit({ kind: 'res', id: req.id, method: req.method, payload })
}

function replyError(req: RpcEnvelope, message: string, code = 'RPC_ERROR'): void {
  emit({ kind: 'res', id: req.id, method: req.method, error: { code, message } })
}

function sent(method: string): RpcEnvelope[] {
  return postedMessages.filter((m) => m.method === method)
}

function makeInitialState(extra: Record<string, unknown> = {}) {
  return {
    documentName: 'TokyoStation.rvt',
    version: '1.0.0',
    coordinateStatus: 'Source EPSG:6677',
    coordinateDetail: '',
    settings: {
      outputDirectory: 'C:\\Exports\\Tokyo',
      auditErrorsAccepted: false,
      targetEpsg: 6677,
      coordinateMode: 'shared',
      outputFormat: 'geopackage',
      outputNamePrefix: '',
      incrementalExportMode: 'all',
      packagingMode: 'perFeature',
      selectedViewIds: [101],
      selectedLinkIds: [],
      includeLinkedModels: false,
      unit: true,
      detail: true,
      opening: true,
      level: true,
      fixture: true,
      generateDiagnosticsReport: true,
      generatePackageOutput: false,
      includePackageLegend: true,
      validateAfterWrite: true,
      generateQgisArtifacts: false,
      openOutputFolder: false,
      launchQgis: false,
      unitGeometrySource: 'floors',
      unitAttributeSource: 'floors',
      roomCategoryParameterName: 'Name',
      activeSchemaProfileName: 'Core',
      activeValidationPolicyProfileName: 'Recommended',
      simplifyStairUnits: false,
      simplifyEscalatorUnits: false,
      unitCategories: [],
      use3DSectionBoxExport: false,
      sectionBoxAboveFloorMeters: 1.2,
      sectionBoxBelowFloorMeters: 0,
      keep3DTempViewsForDebug: false,
      selectedProfileName: null
    },
    views: [{ id: 101, name: 'GIS_1F', levelName: '1F', displayName: 'GIS_1F [Level: 1F]' }],
    links: [],
    profiles: [],
    schemaProfiles: [{ name: 'Core' }],
    validationPolicies: [{ name: 'Recommended' }],
    crsPresetGroups: [],
    unitCategoryOptions: [],
    ...extra
  }
}

function makePreviewState() {
  const view = {
    viewId: 101,
    viewName: 'GIS_1F',
    levelName: '1F',
    featureCount: 1,
    warningCount: 0,
    unassignedFloorCount: 0,
    overriddenFloorCount: 0,
    bounds: { minX: 0, minY: 0, maxX: 10, maxY: 10, isEmpty: false },
    features: [],
    legend: [],
    warnings: [],
    unassignedFloors: [],
    pendingChangeCount: 0,
    hasPendingChanges: false,
    pendingChangeSummary: ''
  }
  return {
    language: 'english',
    views: [{ id: 101, name: 'GIS_1F', levelName: '1F', displayName: 'GIS_1F [Level: 1F]' }],
    currentView: view,
    supportedCategories: ['walkway'],
    readiness: {
      viewCount: 1,
      warningCount: 0,
      unassignedFloorTypeCount: 0,
      canExport: true,
      summary: 'Ready'
    },
    assignmentSummary: {
      floorTypeCount: 0,
      unassignedCount: 0,
      overriddenCount: 0,
      pendingChangeCount: 0,
      rows: []
    },
    basemapUrlTemplate: '',
    basemapAttribution: ''
  }
}

function makeSuccessResult() {
  return {
    language: 'english',
    title: 'Export Results',
    message: 'GeoPackage export completed.',
    outputDirectory: 'C:\\Exports\\Tokyo',
    canOpenOutputDirectory: true,
    summary: {
      viewCount: 1,
      artifactCount: 2,
      writtenArtifactCount: 2,
      reusedArtifactCount: 0,
      featureCount: 10,
      warningCount: 0,
      packageErrorCount: 0,
      packageWarningCount: 0
    },
    files: [],
    warnings: [],
    changes: [],
    packageLines: [],
    timings: []
  }
}

describe('FloorPlanExportRoute cancellation and job recovery', () => {
  let cleanupInstance: (() => void) | undefined
  async function flush() {
    const { flushSync } = await import('svelte')
    await Promise.resolve()
    await new Promise((resolve) => setTimeout(resolve, 0))
    flushSync()
  }

  async function mountRoute(initialStateExtra: Record<string, unknown> = {}) {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: FloorPlanExportRoute } = await import('../FloorPlanExportRoute.svelte')
    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(FloorPlanExportRoute, { target })
    let mounted = true
    cleanupInstance = () => {
      if (mounted) unmount(instance)
      mounted = false
    }
    flushSync()
    reply(sent('floorplan.getInitialState')[0], makeInitialState(initialStateExtra))
    const waitingReq = sent('gisDrift.waiting')[0]
    if (waitingReq) reply(waitingReq, { count: 0 })
    await flush()
    return target
  }

  function findButton(target: HTMLElement, label: RegExp): HTMLButtonElement | undefined {
    return Array.from(target.querySelectorAll('button')).find((b) => label.test(b.textContent?.trim() ?? ''))
  }

  async function advanceToRunningExport(target: HTMLElement) {
    const previewBtn = findButton(target, /^Preview$/i)
    expect(previewBtn).toBeDefined()
    previewBtn!.click()
    await flush()
    reply(sent('floorplan.preparePreview').at(-1)!, makePreviewState())
    await flush()
    const langReq = sent('localization.setLanguage').at(-1)
    if (langReq) {
      reply(langReq, { success: true, language: 'english' })
      await flush()
    }
    const getAllReq = sent('localization.getAll').at(-1)
    if (getAllReq) {
      reply(getAllReq, { language: 'english', strings: {} })
      await flush()
    }

    const exportBtn = findButton(target, /^Export 1 view$/i)
    expect(exportBtn).toBeDefined()
    exportBtn!.click()
    await flush()

    const auditReq = sent('gisStandard.inspect').at(-1)
    if (auditReq) {
      reply(auditReq, { findings: [] })
      await flush()
    }
  }

  beforeEach(() => {
    messageHandlers = []
    postedMessages = []
    window.location.hash = '#/export/geopackage'
    vi.resetModules()
    setupMockWebView()
  })

  afterEach(() => {
    cleanupInstance?.()
    cleanupInstance = undefined
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  it('requests cancellation from the running UI without claiming rollback, and surfaces partial output path on cancel', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)

    expect(sent('floorplan.run')).toHaveLength(1)
    const cancelBtn = findButton(target, /^Cancel$/i)
    expect(cancelBtn).toBeDefined()
    cancelBtn!.click()
    await flush()

    expect(sent('floorplan.cancel')).toHaveLength(1)
    // While floorplan.run is still in flight, UI must show honest "Cancelling..." state (not completed/rolled back).
    expect(target.textContent).toContain('Cancelling')
    expect(target.textContent).not.toContain('Export cancelled')
    const cancellingBtn = findButton(target, /Cancelling/i)
    expect(cancellingBtn?.disabled).toBe(true)

    // Reply that cancellation took effect with partial output.
    reply(sent('floorplan.run')[0], {
      success: false,
      cancelled: true,
      partialOutput: true,
      outputDirectory: 'C:\\Exports\\Tokyo',
      error: 'Export was cancelled before completion. Partial output was written and was not rolled back. Inspect: C:\\Exports\\Tokyo'
    })
    await flush()

    expect(target.textContent).toContain('Export cancelled')
    expect(target.textContent).toContain('C:\\Exports\\Tokyo')
  })

  it('reports actual success if a late cancel arrives after commit', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)

    const cancelBtn = findButton(target, /^Cancel$/i)
    expect(cancelBtn).toBeDefined()
    cancelBtn!.click()
    await flush()

    // Host committed before observing late cancel and returns actual success.
    reply(sent('floorplan.run')[0], {
      success: true,
      cancelled: false,
      result: makeSuccessResult()
    })
    await flush()
    const postLangReq = sent('localization.setLanguage').at(-1)
    if (postLangReq) {
      reply(postLangReq, { success: true, language: 'english' })
      await flush()
    }
    const postGetAllReq = sent('localization.getAll').at(-1)
    if (postGetAllReq) {
      reply(postGetAllReq, { language: 'english', strings: {} })
      await flush()
    }

    expect(target.textContent).toContain('GeoPackage export completed.')
    expect(target.textContent).not.toContain('Export cancelled')
  })

  it('closes the page by discarding preview edits, not by cancelling a job, and allows a subsequent export after cancellation', async () => {
    const target = await mountRoute()

    // Outside an active run on the Views step, Cancel closes the page: it discards unsaved preview
    // edits through their own request and never sends a job cancel.
    const viewsCancelBtn = findButton(target, /^Cancel$/i)
    expect(viewsCancelBtn).toBeDefined()
    viewsCancelBtn!.click()
    await flush()
    expect(sent('floorplan.cancel')).toHaveLength(0)
    expect(sent('floorplan.preview.discardOnClose')).toHaveLength(1)
    reply(sent('floorplan.preview.discardOnClose')[0], null)
    await flush()
    expect(window.location.hash).toBe('#/export')

    // Now start an export, cancel it, and retry a subsequent export cleanly.
    window.location.hash = '#/export/geopackage'
    await advanceToRunningExport(target)
    const runCancelBtn = findButton(target, /^Cancel$/i)
    runCancelBtn!.click()
    await flush()
    reply(sent('floorplan.run')[0], {
      success: false,
      cancelled: true,
      partialOutput: false,
      error: 'Export was cancelled before output files were written.'
    })
    await flush()
    expect(target.textContent).toContain('Export cancelled')

    const retryBtn = findButton(target, /^Retry$/i)
    expect(retryBtn).toBeDefined()
    retryBtn!.click()
    await flush()
    const auditReq2 = sent('gisStandard.inspect').at(-1)
    if (auditReq2) {
      reply(auditReq2, { findings: [] })
      await flush()
    }
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()
    expect(sent('floorplan.run')).toHaveLength(2)
    reply(sent('floorplan.run')[1], {
      success: true,
      cancelled: false,
      result: makeSuccessResult()
    })
    await flush()
    expect(target.textContent).toContain('GeoPackage export completed.')
  })

  function runJobId(index: number): string {
    const payload = sent('floorplan.run')[index].payload as { jobId?: string }
    return payload.jobId ?? ''
  }

  async function retryRun(target: HTMLElement) {
    findButton(target, /^Retry$/i)!.click()
    await flush()
    const auditReq = sent('gisStandard.inspect').at(-1)
    if (auditReq) {
      reply(auditReq, { findings: [] })
      await flush()
    }
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()
  }

  it('sends its own job id with floorplan.run and with a Cancel pressed before the host replies', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)

    const jobId = runJobId(0)
    expect(jobId).toMatch(/^[A-Za-z0-9_-]{8,64}$/)

    findButton(target, /^Cancel$/i)!.click()
    await flush()
    expect(sent('floorplan.cancel').map((m) => m.payload)).toEqual([{ jobId }])
    expect(sent('floorplan.preview.discardOnClose')).toHaveLength(0)
  })

  it('gives every run a fresh job id', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)
    reply(sent('floorplan.run')[0], { success: false, cancelled: true, partialOutput: false, jobId: runJobId(0), error: 'Cancelled.' })
    await flush()
    await retryRun(target)

    expect(sent('floorplan.run')).toHaveLength(2)
    expect(runJobId(1)).not.toBe('')
    expect(runJobId(1)).not.toBe(runJobId(0))
  })

  it('shows progress only from its own job', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)
    const jobId = runJobId(0)

    emit({ kind: 'evt', method: 'floorplan.execution.progress.updated', payload: { jobId: 'someone-else', statusText: 'Other job writing', completedSteps: 1, totalSteps: 2, isCancelling: true, startedAtUtc: '' } })
    await flush()
    expect(target.textContent).not.toContain('Other job writing')
    expect(target.textContent).not.toContain('Cancelling')

    emit({ kind: 'evt', method: 'floorplan.execution.progress.updated', payload: { jobId, statusText: 'Writing view 1', completedSteps: 1, totalSteps: 2, isCancelling: false, startedAtUtc: '' } })
    await flush()
    expect(target.textContent).toContain('Writing view 1')
  })

  it('opens the folder of the cancelled run it shows, not an earlier run', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)
    reply(sent('floorplan.run')[0], { success: false, cancelled: true, partialOutput: true, outputDirectory: 'C:\\Exports\\X', jobId: runJobId(0), error: 'Cancelled at X.' })
    await flush()
    await retryRun(target)

    const second = runJobId(1)
    reply(sent('floorplan.run')[1], { success: false, cancelled: true, partialOutput: true, outputDirectory: 'C:\\Exports\\Y', jobId: second, error: 'Cancelled at Y.' })
    await flush()
    expect(target.textContent).toContain('C:\\Exports\\Y')

    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId: second }])
  })

  it('opens the folder of the finished run it shows', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)
    const jobId = runJobId(0)
    reply(sent('floorplan.run')[0], { success: true, cancelled: false, jobId, result: { ...makeSuccessResult(), jobId } })
    await flush()

    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId }])
  })

  it('shows the partial output of a failed run and opens it', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)
    const jobId = runJobId(0)
    reply(sent('floorplan.run')[0], { success: false, cancelled: false, partialOutput: true, outputDirectory: 'C:\\Exports\\Z', jobId, error: 'Disk full.' })
    await flush()

    expect(target.textContent).toContain('Export failed')
    expect(target.textContent).toContain('Disk full.')
    expect(target.textContent).toContain('C:\\Exports\\Z')
    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId }])
  })

  it('opens the folder of the recovered latest job by its id', async () => {
    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-prev-1',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'cancelled',
        completedAtUtc: '2026-12-14T10:15:00Z',
        warningCount: 0,
        outputPath: 'C:\\Exports\\Tokyo\\Partial',
        hasPartialOutput: true,
        message: 'Cancelled.'
      }
    })

    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId: 'job-prev-1' }])
  })

  it('recovers and shows the latest job summary when reopening the web shell on the same live document', async () => {
    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-prev-1',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'succeeded',
        completedAtUtc: '2026-12-14T10:15:00Z',
        warningCount: 2,
        outputPath: 'C:\\Exports\\Tokyo\\Prev',
        hasPartialOutput: false,
        message: 'GeoPackage export completed with warnings.'
      }
    })

    expect(target.textContent).toContain('C:\\Exports\\Tokyo\\Prev')
    expect(target.textContent).toContain('2')
  })

  async function advanceToPreview(target: HTMLElement) {
    const previewBtn = findButton(target, /^Preview$/i)
    expect(previewBtn).toBeDefined()
    previewBtn!.click()
    await flush()
    reply(sent('floorplan.preparePreview').at(-1)!, makePreviewState())
    await flush()
    const langReq = sent('localization.setLanguage').at(-1)
    if (langReq) {
      reply(langReq, { success: true, language: 'english' })
      await flush()
    }
    const getAllReq = sent('localization.getAll').at(-1)
    if (getAllReq) {
      reply(getAllReq, { language: 'english', strings: {} })
      await flush()
    }
  }

  it('dispatches the job before a delayed frame can send Cancel', async () => {
    const target = await mountRoute()
    await advanceToPreview(target)
    findButton(target, /^Export 1 view$/i)!.click()
    await flush()
    vi.spyOn(window, 'requestAnimationFrame').mockReturnValue(1)
    reply(sent('gisStandard.inspect')[0], { findings: [] })
    await flush()
    findButton(target, /^Cancel$/i)!.click()
    await flush()
    expect(postedMessages.filter(m => ['floorplan.run', 'floorplan.cancel'].includes(m.method))
      .map(m => m.method)).toEqual(['floorplan.run', 'floorplan.cancel'])
    expect(sent('floorplan.cancel')[0].payload).toEqual({ jobId: runJobId(0) })
  })

  it('ignores duplicate Export clicks while GIS audit is pending and preserves running job cancellation', async () => {
    const target = await mountRoute()
    await advanceToPreview(target)

    const exportBtn = findButton(target, /^Export 1 view$/i)
    expect(exportBtn).toBeDefined()

    // Click twice rapidly before the pending audit finishes (both synchronous and after flush).
    exportBtn!.click()
    exportBtn!.click()
    await flush()

    expect(exportBtn!.disabled).toBe(true)
    expect(sent('gisStandard.inspect')).toHaveLength(1)

    reply(sent('gisStandard.inspect')[0], { findings: [] })
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()

    expect(sent('floorplan.run')).toHaveLength(1)
    const jobId = runJobId(0)
    expect(jobId).not.toBe('')

    // Cancel must still target the active first job.
    const cancelBtn = findButton(target, /^Cancel$/i)
    expect(cancelBtn).toBeDefined()
    cancelBtn!.click()
    await flush()
    expect(sent('floorplan.cancel').map((m) => m.payload)).toEqual([{ jobId }])
    expect(target.textContent).toContain('Cancelling')
  })

  it('blocks duplicate Retry clicks while audit is pending and recovers after RPC failure', async () => {
    const target = await mountRoute()
    await advanceToRunningExport(target)

    // Reject the first floorplan.run RPC call to verify failure resets the lock cleanly.
    const firstRunReq = sent('floorplan.run')[0]
    replyError(firstRunReq, 'Host disconnected.')
    await flush()
    expect(target.textContent).toContain('Host disconnected.')

    const retryBtn = findButton(target, /^Retry$/i)
    expect(retryBtn).toBeDefined()
    retryBtn!.click()
    retryBtn!.click()
    await flush()
    retryBtn!.click()
    await flush()

    expect(sent('gisStandard.inspect')).toHaveLength(2)

    reply(sent('gisStandard.inspect')[1], { findings: [] })
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()

    expect(sent('floorplan.run')).toHaveLength(2)
    const secondJobId = runJobId(1)
    expect(secondJobId).not.toBe(runJobId(0))

    findButton(target, /^Cancel$/i)!.click()
    await flush()
    expect(sent('floorplan.cancel').map((m) => m.payload)).toEqual([{ jobId: secondJobId }])
  })

  it('protects the audit confirmation/override path against double clicks and allows retry after dismiss', async () => {
    const target = await mountRoute()
    await advanceToPreview(target)

    findButton(target, /^Export 1 view$/i)!.click()
    await flush()
    reply(sent('gisStandard.inspect')[0], {
      findings: [{ severity: 'error', message: 'Missing target CRS' }]
    })
    await flush()

    expect(target.textContent).toContain('Missing target CRS')
    expect(sent('floorplan.run')).toHaveLength(0)

    const exportAnywayBtn = findButton(target, /^Export anyway$/i)
    expect(exportAnywayBtn).toBeDefined()
    expect(exportAnywayBtn!.disabled).toBe(true)

    // Dismiss the dialog via its close button and verify a fresh audit can run afterwards.
    const closeDialogBtn = target.querySelector('dialog button[aria-label="Close"]') as HTMLButtonElement | null
    expect(closeDialogBtn).not.toBeNull()
    closeDialogBtn!.click()
    await flush()

    findButton(target, /^Export 1 view$/i)!.click()
    await flush()
    expect(sent('gisStandard.inspect')).toHaveLength(2)
    reply(sent('gisStandard.inspect')[1], {
      findings: [{ severity: 'error', message: 'Missing target CRS' }]
    })
    await flush()

    const checkbox = target.querySelector('dialog input[type="checkbox"]') as HTMLInputElement | null
    expect(checkbox).not.toBeNull()
    checkbox!.click()
    await flush()

    const overrideBtn = findButton(target, /^Export anyway$/i)
    expect(overrideBtn).toBeDefined()
    expect(overrideBtn!.disabled).toBe(false)

    // Rapid double-click on "Export anyway" must only launch one run.
    overrideBtn!.click()
    overrideBtn!.click()
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()

    expect(sent('floorplan.run')).toHaveLength(1)
    expect((sent('floorplan.run')[0].payload as { auditErrorsAccepted?: boolean }).auditErrorsAccepted).toBe(true)

    const jobId = runJobId(0)
    findButton(target, /^Cancel$/i)!.click()
    await flush()
    expect(sent('floorplan.cancel').map((m) => m.payload)).toEqual([{ jobId }])
  })

  it('prevents stale audit continuations when navigating Back from Preview or from Export Retry', async () => {
    const target = await mountRoute()
    await advanceToPreview(target)

    // Start audit on Preview, then immediately go Back to Views before audit resolves.
    findButton(target, /^Export 1 view$/i)!.click()
    await flush()
    expect(sent('gisStandard.inspect')).toHaveLength(1)

    findButton(target, /^Back$/i)!.click()
    await flush()

    // Resolving the stale audit must neither open the dialog nor start floorplan.run.
    reply(sent('gisStandard.inspect')[0], {
      findings: [{ severity: 'error', message: 'Stale preview error' }]
    })
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()
    expect(target.textContent).not.toContain('Stale preview error')
    expect(sent('floorplan.run')).toHaveLength(0)

    // Now advance to a cancelled export, click Retry, then click Back to Preview before Retry audit resolves.
    await advanceToRunningExport(target)
    reply(sent('floorplan.run')[0], {
      success: false,
      cancelled: true,
      partialOutput: false,
      jobId: runJobId(0),
      error: 'Cancelled first run.'
    })
    await flush()

    const auditsBeforeRetry = sent('gisStandard.inspect').length
    findButton(target, /^Retry$/i)!.click()
    await flush()
    expect(sent('gisStandard.inspect')).toHaveLength(auditsBeforeRetry + 1)

    // Navigate Back to Preview while Retry's audit is still pending.
    findButton(target, /^Back$/i)!.click()
    await flush()

    // Late clean reply from the abandoned Retry audit must NOT start a run.
    reply(sent('gisStandard.inspect').at(-1)!, { findings: [] })
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()
    expect(sent('floorplan.run')).toHaveLength(1)

    // User can still start a fresh export from Preview cleanly.
    const exportBtn = findButton(target, /^Export 1 view$/i)
    expect(exportBtn).toBeDefined()
    expect(exportBtn!.disabled).toBe(false)
    exportBtn!.click()
    await flush()
    reply(sent('gisStandard.inspect').at(-1)!, { findings: [] })
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()
    expect(sent('floorplan.run')).toHaveLength(2)
  })

  it('replaces recovered job A summary with cancelled job B partial output when returning to Views', async () => {
    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-A',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'succeeded',
        completedAtUtc: '2026-12-14T10:00:00Z',
        warningCount: 3,
        outputPath: 'C:\\Exports\\Tokyo\\JobA',
        hasPartialOutput: false,
        message: 'Export A completed.'
      }
    })

    expect(target.textContent).toContain('Export A completed.')
    expect(target.textContent).toContain('C:\\Exports\\Tokyo\\JobA')

    await advanceToRunningExport(target)
    const jobB = runJobId(0)

    findButton(target, /^Cancel$/i)!.click()
    await flush()
    reply(sent('floorplan.run')[0], {
      success: false,
      cancelled: true,
      partialOutput: true,
      outputDirectory: 'C:\\Exports\\Tokyo\\JobB-Partial',
      jobId: jobB,
      error: 'Job B cancelled with partial output.'
    })
    await flush()

    // Back from Export -> Preview, then Back from Preview -> Views.
    findButton(target, /^Back$/i)!.click()
    await flush()
    findButton(target, /^Back$/i)!.click()
    await flush()

    expect(target.textContent).toContain('Job B cancelled with partial output.')
    expect(target.textContent).toContain('C:\\Exports\\Tokyo\\JobB-Partial')
    expect(target.textContent).not.toContain('Export A completed.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(target.textContent).not.toContain('3 warning(s)')

    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId: jobB }])
  })

  it('updates Views summary for cancellation without partial output and prevents recovered job A from resurrecting', async () => {
    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-A',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'succeeded',
        completedAtUtc: '2026-12-14T10:00:00Z',
        warningCount: 0,
        outputPath: 'C:\\Exports\\Tokyo\\JobA',
        hasPartialOutput: false,
        message: 'Export A completed.'
      }
    })

    await advanceToRunningExport(target)
    const jobB = runJobId(0)

    reply(sent('floorplan.run')[0], {
      success: false,
      cancelled: true,
      partialOutput: false,
      outputDirectory: null,
      jobId: jobB,
      error: 'Cancelled before writing files.'
    })
    await flush()

    findButton(target, /^Back$/i)!.click()
    await flush()
    findButton(target, /^Back$/i)!.click()
    await flush()

    expect(target.textContent).toContain('Cancelled before writing files.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(target.textContent).not.toContain('Export A completed.')
    expect(findButton(target, /^Open folder$/i)).toBeUndefined()

    // Saving a profile whose response still carries stale job-A must not resurrect job-A.
    const saveProfileBtn = findButton(target, /^Save profile$/i)
    expect(saveProfileBtn).toBeDefined()
    saveProfileBtn!.click()
    await flush()
    const nameInput = target.querySelector('#floorplan-profile-name') as HTMLInputElement | null
    expect(nameInput).not.toBeNull()
    nameInput!.value = 'CustomProfile'
    nameInput!.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    const form = target.querySelector('#floorplan-save-profile') as HTMLFormElement | null
    expect(form).not.toBeNull()
    form!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
    expect(sent('floorplan.saveProfile')).toHaveLength(1)
    reply(sent('floorplan.saveProfile')[0], makeInitialState({
      latestJobSummary: {
        jobId: 'job-A',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'succeeded',
        completedAtUtc: '2026-12-14T10:00:00Z',
        warningCount: 0,
        outputPath: 'C:\\Exports\\Tokyo\\JobA',
        hasPartialOutput: false,
        message: 'Export A completed.'
      }
    }))
    await flush()

    expect(target.textContent).toContain('Cancelled before writing files.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(findButton(target, /^Open folder$/i)).toBeUndefined()
  })

  it('updates Views summary for failed runs (with and without partial output) without resurrecting job A', async () => {
    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-A',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'succeeded',
        completedAtUtc: '2026-12-14T10:00:00Z',
        warningCount: 0,
        outputPath: 'C:\\Exports\\Tokyo\\JobA',
        hasPartialOutput: false,
        message: 'Export A completed.'
      }
    })

    // First run fails with partial output.
    await advanceToRunningExport(target)
    const jobB = runJobId(0)
    reply(sent('floorplan.run')[0], {
      success: false,
      cancelled: false,
      partialOutput: true,
      outputDirectory: 'C:\\Exports\\Tokyo\\JobB-FailedPartial',
      jobId: jobB,
      error: 'Disk full during layer 2.'
    })
    await flush()

    findButton(target, /^Back$/i)!.click()
    await flush()
    findButton(target, /^Back$/i)!.click()
    await flush()

    const alertBanner = target.querySelector('[role="alert"]')
    expect(alertBanner?.textContent).toContain('Disk full during layer 2.')
    expect(target.textContent).toContain('C:\\Exports\\Tokyo\\JobB-FailedPartial')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId: jobB }])

    // Second run fails via RPC error without partial output: previous partial folder must not remain.
    await advanceToRunningExport(target)
    const runReq2 = sent('floorplan.run')[1]
    replyError(runReq2, 'Bridge crashed.')
    await flush()

    findButton(target, /^Back$/i)!.click()
    await flush()
    findButton(target, /^Back$/i)!.click()
    await flush()

    expect(target.querySelector('[role="alert"]')?.textContent).toContain('Bridge crashed.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobB-FailedPartial')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(findButton(target, /^Open folder$/i)).toBeUndefined()
  })

  it('updates Views summary on success, clears stale result while next run is pending, and keeps latest outcome', async () => {
    const { get } = await import('svelte/store')
    const { workflow } = await import('$lib/shell')

    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-A',
        jobType: 'floorplan.export',
        documentId: 'doc-live-A',
        outcome: 'cancelled',
        completedAtUtc: '2026-12-14T10:00:00Z',
        warningCount: 0,
        outputPath: 'C:\\Exports\\Tokyo\\JobA-Partial',
        hasPartialOutput: true,
        message: 'Job A cancelled.'
      }
    })

    // Run job B to success with warnings.
    await advanceToRunningExport(target)
    const jobB = runJobId(0)
    const resultB = {
      ...makeSuccessResult(),
      jobId: jobB,
      message: 'Job B succeeded with 1 warning.',
      outputDirectory: 'C:\\Exports\\Tokyo\\JobB-Success',
      summary: {
        ...makeSuccessResult().summary,
        warningCount: 1
      },
      warnings: ['Unassigned room category']
    }
    reply(sent('floorplan.run')[0], {
      success: true,
      cancelled: false,
      jobId: jobB,
      outputDirectory: resultB.outputDirectory,
      result: resultB
    })
    await flush()

    // Navigate back to Views via workflow step navigation (the sidebar path from a finished export).
    get(workflow)?.onStep?.('views')
    await flush()

    expect(target.textContent).toContain('Job B succeeded with 1 warning.')
    expect(target.textContent).toContain('C:\\Exports\\Tokyo\\JobB-Success')
    expect(target.textContent).toContain('1 warning(s)')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA-Partial')
    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId: jobB }])

    // Start job C: while pending, previous success must not show and workflow cannot jump back to Views.
    await advanceToRunningExport(target)
    expect(target.textContent).not.toContain('Job B succeeded with 1 warning.')
    get(workflow)?.onStep?.('views')
    await flush()
    expect(get(workflow)?.current).toBe('export')

    // Fail job C without partial output, return to Views: job B must NOT resurrect.
    const jobC = runJobId(1)
    reply(sent('floorplan.run')[1], {
      success: false,
      cancelled: false,
      partialOutput: false,
      jobId: jobC,
      error: 'Job C validation failed.'
    })
    await flush()

    findButton(target, /^Back$/i)!.click()
    await flush()
    findButton(target, /^Back$/i)!.click()
    await flush()

    expect(target.textContent).toContain('Job C validation failed.')
    expect(target.textContent).not.toContain('Job B succeeded with 1 warning.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobB-Success')
    expect(findButton(target, /^Open folder$/i)).toBeUndefined()
  })

  it('prevents stale continuation when audit rejects after navigating Back or when unmounted while audit is pending', async () => {
    const target = await mountRoute()
    await advanceToPreview(target)

    // Start audit on Preview, navigate Back to Views, then reject the stale audit RPC.
    findButton(target, /^Export 1 view$/i)!.click()
    await flush()
    expect(sent('gisStandard.inspect')).toHaveLength(1)
    findButton(target, /^Back$/i)!.click()
    await flush()

    replyError(sent('gisStandard.inspect')[0], 'Audit service unavailable')
    await new Promise((resolve) => setTimeout(resolve, 30))
    await flush()
    expect(sent('floorplan.run')).toHaveLength(0)

    // Advance to Preview again, start audit, then unmount before audit resolves.
    await advanceToPreview(target)
    findButton(target, /^Export 1 view$/i)!.click()
    await flush()
    expect(sent('gisStandard.inspect')).toHaveLength(2)

    cleanupInstance?.()
    cleanupInstance = undefined

    reply(sent('gisStandard.inspect')[1], { findings: [] })
    await new Promise((resolve) => setTimeout(resolve, 30))
    expect(sent('floorplan.run')).toHaveLength(0)
  })
  async function setLiveDocument(documentId: string | null) {
    const { projectSnapshot } = await import('$lib/project/snapshot')
    projectSnapshot.set(documentId ? { state: 'active', documentId, revision: 1 } : { state: 'none', revision: 0 })
    await flush()
  }

  function modelBState(extra: Record<string, unknown> = {}) {
    const base = makeInitialState()
    return makeInitialState({
      documentName: 'ModelB.rvt',
      settings: { ...base.settings, outputDirectory: 'C:\\Exports\\ModelB', selectedViewIds: [202] },
      views: [{ id: 202, name: 'B_GF', levelName: 'GF', displayName: 'B_GF' }],
      ...extra
    })
  }

  async function finishRunA(target: HTMLElement) {
    await advanceToRunningExport(target)
    const jobA = runJobId(0)
    reply(sent('floorplan.run')[0], {
      success: true,
      cancelled: false,
      jobId: jobA,
      outputDirectory: 'C:\\Exports\\Tokyo\\JobA',
      result: { ...makeSuccessResult(), jobId: jobA, message: 'Export A completed.', outputDirectory: 'C:\\Exports\\Tokyo\\JobA' }
    })
    await flush()
    return jobA
  }

  async function submitProfile(target: HTMLElement, name: string) {
    findButton(target, /^Save profile$/i)!.click()
    await flush()
    const nameInput = target.querySelector('#floorplan-profile-name') as HTMLInputElement
    nameInput.value = name
    nameInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    const form = target.querySelector('#floorplan-save-profile') as HTMLFormElement
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    await flush()
  }

  it('drops model A job outcome when the live document switches to model B, and B profile replies keep it gone', async () => {
    const { get } = await import('svelte/store')
    const { workflow } = await import('$lib/shell')
    await setLiveDocument('doc-A')
    const target = await mountRoute()
    await finishRunA(target)
    get(workflow)?.onStep?.('views')
    await flush()
    expect(target.textContent).toContain('Export A completed.')
    expect(sent('floorplan.getInitialState')).toHaveLength(1)

    // The project watcher clears the snapshot first, then reads model B.
    await setLiveDocument(null)
    expect(target.textContent).not.toContain('Export A completed.')
    await setLiveDocument('doc-B')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(sent('floorplan.getInitialState')).toHaveLength(2)
    reply(sent('floorplan.getInitialState')[1], modelBState())
    await flush()
    expect(target.textContent).toContain('B_GF')
    expect(target.textContent).not.toContain('Export A completed.')
    expect(findButton(target, /^Open folder$/i)).toBeUndefined()

    // Model B has no job: a profile reply without a summary must not bring A back.
    await submitProfile(target, 'BProfile')
    reply(sent('floorplan.saveProfile')[0], modelBState())
    await flush()
    expect(target.textContent).toContain('B_GF')
    expect(target.textContent).not.toContain('Export A completed.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(findButton(target, /^Open folder$/i)).toBeUndefined()

    // Model B's own latest job shows.
    await submitProfile(target, 'BProfile2')
    reply(sent('floorplan.saveProfile')[1], modelBState({
      latestJobSummary: {
        jobId: 'job-B', jobType: 'floorplan.export', documentId: 'doc-B', outcome: 'succeeded',
        completedAtUtc: '2026-12-14T11:00:00Z', warningCount: 0, outputPath: 'C:\\Exports\\ModelB\\JobB',
        hasPartialOutput: false, message: 'Export B completed.'
      }
    }))
    await flush()
    expect(target.textContent).toContain('Export B completed.')
    findButton(target, /^Open folder$/i)!.click()
    await flush()
    expect(sent('floorplan.execution.result.openOutputFolder').map((m) => m.payload)).toEqual([{ jobId: 'job-B' }])
  })

  it('ignores a model A reply that lands after the switch to model B', async () => {
    await setLiveDocument('doc-A')
    const target = await mountRoute()
    await submitProfile(target, 'AProfile')
    expect(sent('floorplan.saveProfile')).toHaveLength(1)

    await setLiveDocument('doc-B')
    reply(sent('floorplan.saveProfile')[0], makeInitialState({
      latestJobSummary: {
        jobId: 'job-A', jobType: 'floorplan.export', documentId: 'doc-A', outcome: 'succeeded',
        completedAtUtc: '2026-12-14T10:00:00Z', warningCount: 0, outputPath: 'C:\\Exports\\Tokyo\\JobA',
        hasPartialOutput: false, message: 'Export A completed.'
      }
    }))
    await flush()
    expect(target.textContent).not.toContain('Export A completed.')

    reply(sent('floorplan.getInitialState').at(-1)!, modelBState())
    await flush()
    expect(target.textContent).toContain('B_GF')
    expect(target.textContent).not.toContain('GIS_1F')
    expect(target.textContent).not.toContain('Export A completed.')
  })

  async function enableCesiumAndRun(target: HTMLElement) {
    const checkbox = Array.from(target.querySelectorAll('label'))
      .find((label) => /Send to Cesium viewer/.test(label.textContent ?? ''))
      ?.querySelector('input') as HTMLInputElement
    expect(checkbox).toBeDefined()
    checkbox.click()
    await flush()
    await advanceToRunningExport(target)
  }

  function succeed(index: number, folder: string, language = 'japanese') {
    const jobId = runJobId(index)
    reply(sent('floorplan.run')[index], {
      success: true,
      cancelled: false,
      jobId,
      outputDirectory: folder,
      result: { ...makeSuccessResult(), jobId, language, outputDirectory: folder }
    })
    return jobId
  }

  function cesiumFolders(): string[] {
    return sent('cesium.push').map((m) => (m.payload as { folder: string }).folder)
  }

  it('sends to Cesium once, for the folder the job started with, even when Done is clicked while localization is pending', async () => {
    const target = await mountRoute()
    await enableCesiumAndRun(target)
    succeed(0, 'C:\\Exports\\Tokyo')
    await flush()
    // localization.setLanguage is still pending.
    expect(cesiumFolders()).toEqual(['C:\\Exports\\Tokyo'])

    findButton(target, /^Done$/i)!.click()
    await flush()
    reply(sent('localization.setLanguage').at(-1)!, { success: true, language: 'japanese', strings: { a: 'b' } })
    await flush()
    expect(cesiumFolders()).toEqual(['C:\\Exports\\Tokyo'])
  })

  it('does not send a folder changed after the job started', async () => {
    const { get } = await import('svelte/store')
    const { workflow } = await import('$lib/shell')
    const target = await mountRoute()
    await enableCesiumAndRun(target)
    succeed(0, 'C:\\Exports\\Tokyo')
    await flush()
    get(workflow)?.onStep?.('views')
    await flush()
    const input = target.querySelector('#floorplan-output-folder') as HTMLInputElement
    input.value = 'C:\\Elsewhere'
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    reply(sent('localization.setLanguage').at(-1)!, { success: true, language: 'japanese', strings: { a: 'b' } })
    await flush()
    expect(cesiumFolders()).toEqual(['C:\\Exports\\Tokyo'])
  })

  it('does not send to Cesium when the box is ticked only after the job started', async () => {
    const { get } = await import('svelte/store')
    const { workflow } = await import('$lib/shell')
    const target = await mountRoute()
    await advanceToRunningExport(target)
    succeed(0, 'C:\\Exports\\Tokyo')
    await flush()
    get(workflow)?.onStep?.('views')
    await flush()
    const checkbox = Array.from(target.querySelectorAll('label'))
      .find((label) => /Send to Cesium viewer/.test(label.textContent ?? ''))
      ?.querySelector('input') as HTMLInputElement
    checkbox.click()
    await flush()
    reply(sent('localization.setLanguage').at(-1)!, { success: true, language: 'japanese', strings: { a: 'b' } })
    await flush()
    expect(cesiumFolders()).toEqual([])
  })

  it('keeps a late Cesium result for job A off the page of job B and of another model', async () => {
    const { get } = await import('svelte/store')
    const { workflow } = await import('$lib/shell')
    await setLiveDocument('doc-A')
    const target = await mountRoute()
    await enableCesiumAndRun(target)
    succeed(0, 'C:\\Exports\\Tokyo', 'english')
    await flush()
    const pushA = sent('cesium.push')[0]
    reply(pushA, { jobId: 'push-A' })
    await flush()

    get(workflow)?.onStep?.('views')
    await flush()
    await advanceToRunningExport(target)
    expect(sent('floorplan.run')).toHaveLength(2)
    emit({ kind: 'evt', method: 'job.completed', payload: { jobId: 'push-A', result: { pushed: true, message: 'Pushed job A.' } } })
    await flush()
    expect(target.textContent).not.toContain('Pushed job A.')

    succeed(1, 'C:\\Exports\\Tokyo', 'english')
    await flush()
    expect(cesiumFolders()).toHaveLength(2)
    reply(sent('cesium.push')[1], { jobId: 'push-B' })
    await flush()
    await setLiveDocument('doc-other')
    emit({ kind: 'evt', method: 'job.completed', payload: { jobId: 'push-B', result: { pushed: true, message: 'Pushed job B.' } } })
    await flush()
    expect(target.textContent).not.toContain('Pushed job B.')
  })
  it('discards the first load if the first live snapshot belongs to a different document', async () => {
    const target = await mountRoute({
      latestJobSummary: {
        jobId: 'job-A', jobType: 'floorplan.export', documentId: 'doc-A',
        outcome: 'succeeded', completedAtUtc: '2026-12-14T10:00:00Z',
        warningCount: 0, outputPath: 'folder-A', hasPartialOutput: false, message: 'Old success.'
      }
    })
    expect(target.textContent).toContain('Old success.')
    await setLiveDocument('doc-B')
    expect(target.textContent).not.toContain('Old success.')
    expect(sent('floorplan.getInitialState')).toHaveLength(2)
    reply(sent('floorplan.getInitialState')[1], modelBState())
    await flush()
    expect(target.textContent).toContain('B_GF')
  })

  it('refreshes an earlier document when its export ends after switching away and back', async () => {
    await setLiveDocument('doc-A')
    const previous = {
      jobId: 'old', jobType: 'floorplan.export', documentId: 'doc-A',
      outcome: 'succeeded', completedAtUtc: '2026-12-14T10:00:00Z',
      warningCount: 0, outputPath: 'folder-A', hasPartialOutput: false, message: 'Old success.'
    }
    const target = await mountRoute({ latestJobSummary: previous })
    await advanceToRunningExport(target)
    const jobId = runJobId(0)
    await setLiveDocument('doc-B')
    reply(sent('floorplan.getInitialState')[1], modelBState())
    await flush()
    await setLiveDocument('doc-A')
    reply(sent('floorplan.getInitialState')[2], makeInitialState({ latestJobSummary: previous }))
    await flush()
    reply(sent('floorplan.run')[0], {
      success: false, cancelled: true, partialOutput: true, jobId, outputDirectory: 'partial-A', error: 'Stopped.'
    })
    await flush()
    expect(target.textContent).not.toContain('Old success.')
    expect(sent('floorplan.getInitialState')).toHaveLength(4)
    reply(sent('floorplan.getInitialState')[3], makeInitialState({
      latestJobSummary: { ...previous, jobId, outcome: 'cancelled', outputPath: 'partial-A', hasPartialOutput: true, message: 'Stopped.' }
    }))
    await flush()
    expect(target.textContent).toContain('partial-A')
    expect(target.textContent).toContain('Stopped.')
  })

  it('binds the Cesium request to the completed export and its actual output subfolder', async () => {
    const target = await mountRoute()
    await enableCesiumAndRun(target)
    const folder = 'C:\\Exports\\Tokyo\\revision'
    const exportJobId = succeed(0, folder)
    await flush()
    expect(sent('cesium.push')[0]?.payload).toEqual({ folder, exportJobId })
  })

  it.each([true, false])('does not show settings from A when B fails to load (failure before completion: %s)', async (failFirst) => {
    await setLiveDocument('doc-A')
    const target = await mountRoute()
    await advanceToRunningExport(target)
    await setLiveDocument('doc-B')
    const loadB = sent('floorplan.getInitialState').at(-1)!
    if (failFirst) {
      replyError(loadB, 'No views for B')
      await flush()
      expect(findButton(target, /^Cancel$/i)).toBeDefined()
    }
    succeed(0, 'partial-A')
    await flush()
    expect(target.textContent).not.toContain('GIS_1F')
    if (!failFirst) {
      replyError(loadB, 'No views for B')
      await flush()
    }
    expect(target.textContent).toContain('No views for B')
    expect(target.textContent).not.toContain('GIS_1F')
    findButton(target, /^Retry$/i)!.click()
    await flush()
    reply(sent('floorplan.getInitialState').at(-1)!, modelBState())
    await flush()
    expect(target.textContent).toContain('B_GF')
  })

  it('keeps a model A run that ends after the switch out of model B', async () => {
    await setLiveDocument('doc-A')
    const target = await mountRoute()
    await enableCesiumAndRun(target)
    await setLiveDocument('doc-B')
    // The run is still A's to cancel while it lasts.
    expect(findButton(target, /^Cancel$/i)).toBeDefined()
    reply(sent('floorplan.getInitialState').at(-1)!, modelBState())
    await flush()
    const jobA = runJobId(0)
    reply(sent('floorplan.run')[0], {
      success: true, cancelled: false, jobId: jobA, outputDirectory: 'C:\\Exports\\Tokyo\\JobA',
      result: { ...makeSuccessResult(), jobId: jobA, message: 'Export A completed.', outputDirectory: 'C:\\Exports\\Tokyo\\JobA' }
    })
    await flush()
    expect(cesiumFolders()).toEqual([])
    expect(target.textContent).toContain('B_GF')
    expect(target.textContent).not.toContain('Export A completed.')
    expect(target.textContent).not.toContain('C:\\Exports\\Tokyo\\JobA')
    expect(findButton(target, /^Preview$/i)).toBeDefined()
    const push = Array.from(target.querySelectorAll('label'))
      .find((label) => /Send to Cesium viewer/.test(label.textContent ?? ''))
      ?.querySelector('input') as HTMLInputElement
    expect(push.checked).toBe(false)

  })
})
