import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.hoisted(() => {
  window.matchMedia = ((query: string) => ({
    matches: false,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {}
  })) as unknown as typeof window.matchMedia
})
const bridge = vi.hoisted(() => ({
  documentKey: 'path:model-a',
  floorPlanProfiles: ['station'] as string[],
  lastOutputFolder: 'C:\\Exports\\Cesium',
  lastHeightDatum: 'unknown',
  // What project.getSnapshot answers. The height answer lives here, not in the Cesium state.
  snapshot: { state: 'none', revision: 0 } as Record<string, unknown>,
  getStateHandler: null as null | (() => Promise<any>),
  jobHandler: null as null | ((method: string, payload: any) => Promise<any>),
  listeners: new Map<string, Set<(payload: any) => void>>(),
  jobs: [] as { method: string; payload: any }[],
  // Fails every job a test left running, so the window's Cesium run never carries into the next test.
  endJobs: [] as ((err: Error) => void)[]
}))
vi.mock('$lib/bridge/rpc', async (importOriginal) => {
  const real = await importOriginal<typeof import('$lib/bridge/rpc')>()
  return {
    ...real,
    on: vi.fn((event: string, handler: (payload: any) => void) => {
      let set = bridge.listeners.get(event)
      if (!set) {
        set = new Set()
        bridge.listeners.set(event, set)
      }
      set.add(handler)
      return () => {
        set!.delete(handler)
      }
    }),
    request: vi.fn(async (method: string, payload: any) => {
      if (method === 'cesium.export.getState') {
        if (bridge.getStateHandler) return bridge.getStateHandler()
        return {
          documentKey: bridge.documentKey,
          firstRun: false,
          floorPlanProfiles: bridge.floorPlanProfiles,
          hasToken: false,
          lastHeightDatum: bridge.lastHeightDatum,
          lastKeepVersions: true,
          lastOutputFolder: bridge.lastOutputFolder,
          viewerUrl: ''
        }
      }
      if (method === 'project.getSnapshot') return bridge.snapshot
      if (method === 'cesium.settings.save') return { hasToken: false, viewerUrl: payload?.viewerUrl ?? '' }
      if (method === 'readiness.getStatus') return { exportReadiness: { status: 'ready' }, findings: [] }
      return {}
    })
  }
})
vi.mock('$lib/bridge/jobs', () => ({
  startJob: vi.fn((method: string, payload: any) => {
    bridge.jobs.push({ method, payload })
    const result = new Promise((resolve, reject) => {
      bridge.endJobs.push(reject)
      ;(bridge.jobHandler ? bridge.jobHandler(method, payload) : new Promise(() => {})).then(resolve, reject)
    })
    return { result, cancel: () => {} }
  })
}))
import { flushSync, mount, tick, unmount } from 'svelte'
import ExportRoute from '../ExportRoute.svelte'
import CesiumPanel from '../steps/CesiumPanel.svelte'
import { NO_PROJECT, projectSnapshot, watchProjectSnapshot } from '$lib/project/snapshot'

const FRAME = 'hdf1:aa'
function project(documentId: string, height: Record<string, unknown> = {}, revision = 3) {
  return { state: 'active', documentId, revision, title: `${documentId}.rvt`, crsEpsg: 6677, verticalDatumEpsg: 6695, ...height }
}
const UNANSWERED = { heightDatumFrame: FRAME }
const TP = { heightDatumFrame: FRAME, heightDatumAnswer: 'TP', heightDatumStale: false }
const NOT_TP = { ...TP, heightDatumAnswer: 'notTp' }
const STALE_TP = { ...TP, heightDatumStale: true }
const PANEL = '[data-testid="cesium-panel"]'
const heights = () => document.querySelector<HTMLElement>(`${PANEL} [data-testid="cesium-height-datum"]`)!
const heightBanner = () => heights().closest('[role="status"]') as HTMLElement

describe('Export to Cesium panel', () => {
  let instance: ReturnType<typeof mount> | undefined
  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    document.body.innerHTML = ''
    window.location.hash = ''
    bridge.snapshot = { state: 'none', revision: 0 }
    projectSnapshot.set(NO_PROJECT)
  })

  async function render(snapshot: Record<string, unknown>) {
    bridge.snapshot = snapshot
    projectSnapshot.set(snapshot as any)
    const values: Record<string, unknown> = {
      cesiumError: null,
      cesiumKeepVersions: true,
      cesiumLod: 'coarse',
      cesiumOutputFolder: 'C:\\station',
      cesiumPreciseCrs: true,
      cesiumProfile: 'Station',
      cesiumProgress: null,
      cesiumPush: false,
      cesiumResult: null,
      cesiumRunning: false,
      cesiumState: { firstRun: false, floorPlanProfiles: ['Station'], lastHeightDatum: 'TP' } as any,
      cesiumViewerUrl: '',
      closeCesiumExport: vi.fn(),
      pickCesiumOutputFolder: vi.fn(),
      runCesiumExport: vi.fn()
    }
    const props: Record<string, unknown> = {}
    for (const key of Object.keys(values)) {
      Object.defineProperty(props, key, { get: () => values[key], set: (v) => (values[key] = v), enumerable: true })
    }
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(CesiumPanel, { target, props: props as any })
    flushSync()
    await tick()
    await new Promise((resolve) => setTimeout(resolve, 0))
    flushSync()
    const exportButton = [...document.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Export') as HTMLButtonElement
    const link = heightBanner().querySelector('button') as HTMLButtonElement
    return { values, exportButton, link }
  }

  it('asks nothing itself: it shows the project\'s answer and where to give it', async () => {
    const { values, exportButton, link } = await render(project('doc-a', UNANSWERED))
    expect(document.querySelectorAll(`${PANEL} input[type="radio"]`)).toHaveLength(0)
    expect(document.getElementById('cesium-datum-required')).toBeNull()
    expect(heightBanner().textContent).toContain('Heights are sent as unknown')
    expect(heights().textContent).toContain('The T.P. question is not answered on Project yet.')
    expect(heights().dataset.heightDatum).toBe('unknown')
    // An unanswered question does not hold the export back; the heights just go out as unknown.
    expect(exportButton.disabled).toBe(false)
    exportButton.click()
    expect(values.runCesiumExport).toHaveBeenCalledWith('unknown')

    expect(link.textContent).toContain('Answer on Project')
    link.click()
    expect(values.closeCesiumExport).toHaveBeenCalledTimes(1)
    expect(window.location.hash).toBe('#/project')
  })

  it('sends TP only for a yes that is verified for the current placement', async () => {
    const { values, link, exportButton } = await render(project('doc-a', TP))
    expect(heightBanner().textContent).toContain('Heights are sent as T.P.')
    expect(heights().textContent).toContain('Confirmed on Project')
    expect(heights().dataset.heightDatum).toBe('TP')
    exportButton.click()
    expect(values.runCesiumExport).toHaveBeenCalledWith('TP')
    expect(link.textContent).toContain('Open Project')
  })

  it.each([
    ['an explicit no', NOT_TP, 'was not set from T.P., or was not checked', 'Open Project'],
    ['a stale yes', STALE_TP, 'was given for an earlier placement and no longer applies', 'Answer on Project'],
    ['a yes without a verifiable frame', { ...TP, heightDatumFrame: null }, 'cannot check this model', 'Open Project'],
    ['no project', { state: 'none', revision: 0 }, 'cannot check this model', 'Open Project']
  ])('sends unknown for %s and says why', async (_name, height, why, linkLabel) => {
    const snapshot = 'state' in height ? height : project('doc-a', height)
    const { values, exportButton, link } = await render(snapshot)
    expect(heightBanner().textContent).toContain('Heights are sent as unknown')
    expect(heights().textContent).toContain(why)
    expect(link.textContent).toContain(linkLabel)
    expect(heights().dataset.heightDatum).toBe('unknown')
    exportButton.click()
    expect(values.runCesiumExport).toHaveBeenCalledTimes(1)
    expect(values.runCesiumExport).toHaveBeenCalledWith('unknown')
  })

  it('words an explicit no differently from an unanswered question', async () => {
    const no = (await render(project('doc-a', NOT_TP))).values && heights().textContent
    unmount(instance!)
    instance = undefined
    document.body.innerHTML = ''
    await render(project('doc-a', UNANSWERED))
    expect(heights().textContent).not.toBe(no)
  })
})

describe('Export to Cesium from the export page', () => {
  let instance: ReturnType<typeof mount> | undefined
  let offSnapshot: (() => void) | undefined
  beforeEach(() => {
    // The app frame keeps the one project snapshot current; the export page only reads it.
    offSnapshot = watchProjectSnapshot()
  })
  afterEach(async () => {
    if (instance) unmount(instance)
    instance = undefined
    bridge.endJobs.splice(0).forEach((end) => end(new Error('Test ended')))
    await new Promise((resolve) => setTimeout(resolve, 0))
    offSnapshot?.()
    document.body.innerHTML = ''
    bridge.snapshot = { state: 'none', revision: 0 }
    projectSnapshot.set(NO_PROJECT)
    bridge.documentKey = 'path:model-a'
    bridge.floorPlanProfiles = ['station']
    bridge.lastOutputFolder = 'C:\\Exports\\Cesium'
    bridge.lastHeightDatum = 'unknown'
    bridge.getStateHandler = null
    bridge.jobHandler = null
    bridge.listeners.clear()
    bridge.jobs = []
  })

  async function settle() {
    for (let i = 0; i < 5; i++) {
      await tick()
      await new Promise((resolve) => setTimeout(resolve, 0))
    }
    flushSync()
  }

  function emit(event: string, payload: unknown = {}) {
    bridge.listeners.get(event)?.forEach((handler) => handler(payload))
  }

  const cesiumRow = () => [...document.querySelectorAll('button')].find((b) => b.textContent?.includes('Export to Cesium')) as HTMLButtonElement
  const backButton = () => [...document.querySelectorAll(`${PANEL} button`)].find((b) => b.textContent?.trim() === 'Back') as HTMLButtonElement
  const exportButton = () => [...document.querySelectorAll(`${PANEL} button`)].find((b) => b.textContent?.trim() === 'Export') as HTMLButtonElement
  const runs = () => bridge.jobs.filter((job) => job.method === 'cesium.export.run')

  async function exportWith(snapshot: Record<string, unknown>, lastHeightDatum: string) {
    bridge.snapshot = snapshot
    bridge.lastHeightDatum = lastHeightDatum
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(ExportRoute, { target, props: {} })
    await settle()
    cesiumRow().click()
    await settle()
  }

  it('opens on the Export sheet in place of the format list, not as a dialog, and Back returns to the list', async () => {
    await exportWith(project('doc-a', TP), 'TP')
    expect(document.querySelector('dialog')).toBeNull()
    expect(document.querySelector(`${PANEL} h1`)?.textContent).toContain('Export to Cesium')
    expect(cesiumRow()).toBeUndefined()

    backButton().click()
    await settle()
    expect(document.querySelector(PANEL)).toBeNull()
    expect(cesiumRow()).toBeDefined()
  })

  it('keeps Back disabled while an export runs, so the run is never left without its panel', async () => {
    bridge.jobHandler = () => new Promise(() => {})
    await exportWith(project('doc-a', TP), 'TP')
    expect(backButton().disabled).toBe(false)
    exportButton().click()
    await settle()
    expect(runs()).toHaveLength(1)
    expect(backButton().disabled).toBe(true)
    expect(exportButton().disabled).toBe(true)
  })

  it.each([
    ['finishes', (job: { resolve: (value: any) => void }) => job.resolve({
      packageRoot: 'C:\\Other', manifestPath: '', tilesetPath: '', gisArtifacts: [], pushed: false, pushMessage: '',
      summary: 'Package written to C:\\Other', warnings: []
    }), 'Package written to C:\\Other'],
    ['fails', (job: { reject: (err: Error) => void }) => job.reject(new Error('Revit stopped the export')), 'Revit stopped the export']
  ])('shows a run again after a visit to another page and starts no second one until it %s', async (_end, end, outcome) => {
    const job = {} as { resolve: (value: any) => void; reject: (err: Error) => void }
    bridge.jobHandler = () => new Promise((resolve, reject) => Object.assign(job, { resolve, reject }))
    await exportWith(project('doc-a', TP), 'TP')
    const folder = document.getElementById('cesiumFolderInput') as HTMLInputElement
    folder.value = 'C:\\Other'
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    exportButton().click()
    await settle()
    expect(runs()).toHaveLength(1)

    // The sidebar takes the user to Project and back to Export while the run goes on.
    unmount(instance!)
    document.body.innerHTML = ''
    window.location.hash = '/project'
    await settle()
    window.location.hash = '/export'
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(ExportRoute, { target, props: {} })
    await settle()

    expect(document.querySelector(PANEL)).not.toBeNull()
    expect(cesiumRow()).toBeUndefined()
    expect((document.getElementById('cesiumFolderInput') as HTMLInputElement).value).toBe('C:\\Other')
    expect(backButton().disabled).toBe(true)
    expect(exportButton().disabled).toBe(true)
    exportButton().click()
    await settle()
    expect(runs()).toHaveLength(1)

    end(job as any)
    await settle()
    expect(document.querySelector(PANEL)!.textContent).toContain(outcome)
    expect(backButton().disabled).toBe(false)
    expect(exportButton().disabled).toBe(false)
    exportButton().click()
    await settle()
    expect(runs()).toHaveLength(2)
  })

  it('sends unknown, with the document key, for a project that never answered, whatever an earlier export recorded', async () => {
    // The Cesium state still carries TP from an old run; history never confirms T.P.
    await exportWith(project('doc-a', UNANSWERED), 'TP')
    expect(document.querySelectorAll(`${PANEL} input[type="radio"]`)).toHaveLength(0)
    expect(heights().dataset.heightDatum).toBe('unknown')
    expect(exportButton().disabled).toBe(false)
    exportButton().click()
    await settle()
    expect(runs()).toHaveLength(1)
    expect(runs()[0].payload.heightDatum).toBe('unknown')
    expect(runs()[0].payload.documentKey).toBe('path:model-a')
  })

  it('sends TP for a yes verified on Project, even when the Cesium state has no record of it', async () => {
    await exportWith(project('doc-a', TP), 'unknown')
    expect(heightBanner().textContent).toContain('Heights are sent as T.P.')
    exportButton().click()
    await settle()
    expect(runs()[0].payload.heightDatum).toBe('TP')
  })

  it.each([
    ['an explicit no', NOT_TP, 'notTp'],
    ['a stale yes', STALE_TP, 'TP'],
    ['a project without a verifiable frame', { heightDatumAnswer: 'TP', heightDatumStale: true }, 'TP']
  ])('sends unknown for %s', async (_name, height, lastHeightDatum) => {
    await exportWith(project('doc-a', height), lastHeightDatum)
    expect(heightBanner().textContent).toContain('Heights are sent as unknown')
    exportButton().click()
    await settle()
    expect(runs()[0].payload.heightDatum).toBe('unknown')
  })

  it('reads the project again when the panel opens, so an answer given on Project since then counts', async () => {
    await exportWith(project('doc-a', UNANSWERED), 'unknown')
    expect(heights().dataset.heightDatum).toBe('unknown')
    backButton().click()
    await settle()

    bridge.snapshot = project('doc-a', TP, 4)
    cesiumRow().click()
    await settle()
    expect(heights().dataset.heightDatum).toBe('TP')
    exportButton().click()
    await settle()
    expect(runs()[0].payload.heightDatum).toBe('TP')
  })

  it('stops sending TP at once when the placement changes', async () => {
    await exportWith(project('doc-a', TP), 'TP')
    expect(heights().dataset.heightDatum).toBe('TP')

    // The placement moved: Revit raises the revision and reports the answer as stale.
    bridge.snapshot = project('doc-a', STALE_TP, 4)
    emit('project.changed', { documentId: 'doc-a', revision: 4 })
    await settle()
    expect(heights().dataset.heightDatum).toBe('unknown')
    expect(heights().textContent).toContain('no longer applies')
    exportButton().click()
    await settle()
    expect(runs()[0].payload.heightDatum).toBe('unknown')
  })

  it('never carries Model A\'s T.P. onto Model B on document.changed, including while B is still loading', async () => {
    await exportWith(project('doc-a', TP), 'TP')
    expect(heights().dataset.heightDatum).toBe('TP')

    // Model B becomes active; its snapshot has not arrived yet.
    let releaseB!: (value: unknown) => void
    const pendingB = new Promise((resolve) => { releaseB = resolve })
    bridge.snapshot = pendingB as any
    bridge.documentKey = 'path:model-b'
    bridge.lastHeightDatum = 'TP'
    emit('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
    await settle()
    expect(heights().dataset.heightDatum).toBe('unknown')

    // B is unanswered: unknown goes out under B's document key.
    releaseB(project('doc-b', UNANSWERED, 8))
    await settle()
    expect(heights().dataset.heightDatum).toBe('unknown')
    expect(heights().textContent).toContain('not answered on Project yet')
    exportButton().click()
    await settle()
    expect(runs()).toHaveLength(1)
    expect(runs()[0].payload.heightDatum).toBe('unknown')
    expect(runs()[0].payload.documentKey).toBe('path:model-b')
  })

  it('keeps cesiumResult visible when document.changed arrives during a succeeding export, while reloading the new model', async () => {
    bridge.documentKey = 'path:model-a'
    bridge.lastHeightDatum = 'TP'
    bridge.snapshot = project('doc-a', TP)
    let resolveJob!: (value: any) => void
    bridge.jobHandler = () => new Promise((resolve) => { resolveJob = resolve })
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(ExportRoute, { target, props: {} })
    await settle()

    cesiumRow().click()
    await settle()
    exportButton().click()
    await settle()

    // Switch to Model B while the export is in flight.
    bridge.documentKey = 'path:model-b'
    bridge.lastHeightDatum = 'unknown'
    bridge.snapshot = project('doc-b', UNANSWERED, 8)
    emit('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
    await settle()

    // Export finishes with summary and a warning; both must stay visible after deferred reload.
    resolveJob({
      packageRoot: 'C:\\Station\\revit\\ModelA\\v1',
      manifestPath: 'C:\\Station\\revit\\ModelA\\v1\\cesium-package.json',
      tilesetPath: 'C:\\Station\\revit\\ModelA\\v1\\tiles\\tileset.json',
      gisArtifacts: [],
      pushed: false,
      pushMessage: 'Viewer offline',
      summary: 'Package written to C:\\Station\\revit\\ModelA\\v1',
      warnings: ['Another model is active now. Open Export to Cesium again from that model.']
    })
    await settle()

    const panel = document.querySelector(PANEL)!
    expect(panel.textContent).toContain('Package written to C:\\Station\\revit\\ModelA\\v1')
    expect(panel.textContent).toContain('Another model is active now.')
    // The run for Model A went out as T.P.; what the panel would send next is Model B's own state.
    expect(runs()[0].payload.heightDatum).toBe('TP')
    expect(heights().dataset.heightDatum).toBe('unknown')
    expect(exportButton().disabled).toBe(false)
  })

  it('keeps cesiumError visible when document.changed arrives during a failing export, while reloading the new model', async () => {
    bridge.documentKey = 'path:model-a'
    bridge.lastHeightDatum = 'TP'
    bridge.snapshot = project('doc-a', TP)
    let rejectJob!: (err: Error) => void
    bridge.jobHandler = () => new Promise((_, reject) => { rejectJob = reject })
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(ExportRoute, { target, props: {} })
    await settle()

    cesiumRow().click()
    await settle()
    exportButton().click()
    await settle()

    // Switch to Model B while the export is in flight, then the handler refuses with OtherModel.
    bridge.documentKey = 'path:model-b'
    bridge.lastHeightDatum = 'unknown'
    bridge.snapshot = project('doc-b', UNANSWERED, 8)
    emit('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
    await settle()

    rejectJob(new Error('Another model is active now. Open Export to Cesium again from that model.'))
    await settle()

    const panel = document.querySelector(PANEL)!
    expect(panel.textContent).toContain('Another model is active now. Open Export to Cesium again from that model.')
    // The run for Model A went out as T.P.; what the panel would send next is Model B's own state.
    expect(runs()[0].payload.heightDatum).toBe('TP')
    expect(heights().dataset.heightDatum).toBe('unknown')
    expect(exportButton().disabled).toBe(false)
  })

  it('preserves chosen output folder and profile on same documentKey reopen or reload, and resets them on a different model', async () => {
    bridge.documentKey = 'path:model-a'
    bridge.floorPlanProfiles = ['gis-default', 'station-profile']
    bridge.lastOutputFolder = 'C:\\GIS\\ModelA'
    bridge.lastHeightDatum = 'TP'
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(ExportRoute, { target, props: {} })
    await settle()

    cesiumRow().click()
    await settle()

    const folderInput = () => document.getElementById('cesiumFolderInput') as HTMLInputElement
    const profileSelect = () => document.getElementById('cesiumProfileSelect') as HTMLSelectElement
    expect(folderInput().value).toBe('C:\\GIS\\ModelA')
    expect(profileSelect().value).toBe('gis-default')

    // User picks a custom station folder and second profile.
    folderInput().value = 'D:\\StationShare'
    folderInput().dispatchEvent(new Event('input', { bubbles: true }))
    profileSelect().value = 'station-profile'
    profileSelect().dispatchEvent(new Event('change', { bubbles: true }))
    await settle()

    // Spurious same-model document.changed preserves folder and profile.
    emit('document.changed', { documentId: 'doc-a', documentTitle: 'ModelA.rvt' })
    await settle()
    expect(folderInput().value).toBe('D:\\StationShare')
    expect(profileSelect().value).toBe('station-profile')

    // Closing and reopening on the same model preserves folder and profile too.
    backButton().click()
    await settle()
    cesiumRow().click()
    await settle()
    expect(folderInput().value).toBe('D:\\StationShare')
    expect(profileSelect().value).toBe('station-profile')

    // Switching to a different model resets folder and profile to Model B's defaults.
    bridge.documentKey = 'path:model-b'
    bridge.floorPlanProfiles = ['model-b-profile']
    bridge.lastOutputFolder = 'E:\\ModelB'
    bridge.lastHeightDatum = 'unknown'
    emit('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
    await settle()
    expect(folderInput().value).toBe('E:\\ModelB')
    expect(profileSelect().value).toBe('model-b-profile')
  })
})
