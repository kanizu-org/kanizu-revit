import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// jsdom here has no localStorage; the import page reads its last choices from it.
vi.hoisted(() => {
  const store = new Map<string, string>()
  Object.defineProperty(globalThis, 'localStorage', {
    configurable: true,
    value: {
      getItem: (key: string) => store.get(key) ?? null,
      setItem: (key: string, value: string) => void store.set(key, String(value)),
      removeItem: (key: string) => void store.delete(key),
      clear: () => store.clear()
    }
  })
})

import { answerStage, openSingleOutput, throughReview } from './contextNavigation'
import type { MockLanguage } from '$lib/bridge/mock/strings'
import { hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import type { MapCall } from './MapStub.svelte'

// Cells of one third-level mesh each (1/80 by 1/120 of a degree). The project sits in c01,
// 226 m from c11 to the east, 300 m from c00 to the south and 375 m from the corner of c10.
function cell(id: string, west: number, south: number, fileSize?: unknown) {
  const east = west + 0.0125
  const north = south + 1 / 120
  return {
    id,
    ...(fileSize === undefined ? {} : { fileSize }),
    geometry: { type: 'Polygon', coordinates: [[[west, south], [east, south], [east, north], [west, north], [west, south]]] }
  }
}
const SOUTH = 35.675
const NORTH = SOUTH + 1 / 120
const TILES = [
  cell('c00', 139.75, SOUTH, 10_485_760),
  cell('c10', 139.7625, SOUTH),
  cell('c01', 139.75, NORTH, 20_971_520),
  cell('c11', 139.7625, NORTH, 0),
  cell('far', 139.8, 35.7, 5_242_880)
]
const CENTRE = { latitude: NORTH + 0.0027, longitude: 139.76 }
const FOOTPRINT = {
  type: 'Polygon',
  coordinates: [[[139.7598, 35.6858], [139.7602, 35.6858], [139.7602, 35.6862], [139.7598, 35.6862], [139.7598, 35.6858]]]
}
const ALL_FEATURES = ['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse']
const ALL_GEOMETRIES = ['LightweightExtrusion', 'DetailedDirectShape', 'LightweightMassOnRelief']
const FOLDER = 'C:\\Synthetic\\plateau'

function hostContext(documentId = 'doc-a', overrides: Record<string, unknown> = {}) {
  return {
    documentId,
    latitude: CENTRE.latitude,
    longitude: CENTRE.longitude,
    footprintGeoJson: JSON.stringify(FOOTPRINT),
    featureTypes: ALL_FEATURES,
    geometryModes: ALL_GEOMETRIES,
    ...overrides
  }
}

/** Every method that changes a model, downloads data or stops a job. Entering a step posts none of them. */
const ACTIONS = ['plateau.importTiles', 'plateau.importGround', 'plateau.onlineImport', 'plateau.ckanDownload', 'osm.importBuildings', 'job.cancel']

describe('PLATEAU selection', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let mapCalls: MapCall[]
  let fireMapEvent: (type: 'overlayClick' | 'overlayRectangleSelect' | 'areaClick', detail: unknown) => void
  let nextJob: number

  beforeEach(() => {
    vi.resetModules()
    // The page under test, with a recording stand-in for the Leaflet map. Synthetic data only.
    // Registered per test so the stand-in is compiled against the same fresh Svelte as the page.
    vi.doMock('$lib/ui/LeafletMap.svelte', async () => await import('./MapStub.svelte'))
    web = installWebView()
    nextJob = 1
  })

  afterEach(() => {
    cleanup?.()
    cleanup = undefined
    document.body.innerHTML = ''
    localStorage.clear()
  })

  // ─── Driving the page ─────────────────────────────────────────────────────
  const text = () => target.textContent ?? ''
  const all = <T extends HTMLElement>(selector: string) => Array.from(target.querySelectorAll<T>(selector))
  const button = (label: string | RegExp) => {
    const found = all<HTMLButtonElement>('button').find((b) => (typeof label === 'string' ? b.textContent?.trim() === label : label.test(b.textContent?.trim() ?? '')))
    if (!found) throw new Error(`no button ${label}; have: ${all('button').map((b) => b.textContent?.trim()).join(' | ')}`)
    return found
  }
  const hasButton = (label: string) => all('button').some((b) => b.textContent?.trim() === label)
  const click = async (element: HTMLElement) => {
    element.click()
    await flush()
  }
  const input = (label: string) => {
    const found = all<HTMLLabelElement>('label').find((l) => l.textContent?.trim().startsWith(label))?.querySelector('input')
    if (!found) throw new Error(`no input labelled ${label}`)
    return found
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const actions = () => web.posted.map((message) => message.method).filter((method) => ACTIONS.includes(method))

  /** The cells the page last drew as selected. */
  const selectedOnMap = () => {
    const draws = mapCalls.filter((call) => call.method === 'showFeatureSelectionOverlay')
    const drawn = JSON.parse(draws[draws.length - 1].args[0] as string) as { features: { properties: { featureId: string; isSelected: boolean } }[] }
    return drawn.features.filter((feature) => feature.properties.isSelected).map((feature) => feature.properties.featureId)
  }
  const lastMapCall = (...methods: string[]) => [...mapCalls].reverse().find((call) => methods.includes(call.method))
  const clickCell = async (featureId: string) => {
    fireMapEvent('overlayClick', { featureId })
    await flush()
  }

  async function startJob(method: string): Promise<string> {
    const jobId = `job-${nextJob++}`
    web.reply(web.next(method), { jobId })
    await flush()
    return jobId
  }
  async function finishJob(method: string, result: unknown) {
    const jobId = await startJob(method)
    web.event('job.completed', { jobId, result })
    await flush()
    await flush()
  }
  const currentState = (documentId: string | null, documentTitle = 'Station A.rvt') => ({ documentId, documentTitle })
  /** Answers the question the page asks Revit before it sends an import. */
  async function confirmProject(documentId: string | null = 'doc-a', documentTitle = 'Station A.rvt') {
    answerStage(web, documentId, documentTitle)
    await flush()
  }
  async function answerContext(reply: unknown = hostContext()) {
    web.reply(web.next('plateau.selectionContext'), reply)
    await flush()
  }

  async function openImport(language: MockLanguage = 'english', failedRead = false) {
    const { flushSync, mount, unmount } = await import('svelte')
    const stub = await import('./MapStub.svelte')
    mapCalls = stub.mapCalls
    mapCalls.length = 0
    fireMapEvent = stub.fireMapEvent
    const { default: ImportRoute } = await import('../ImportRoute.svelte')
    flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }
    target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(ImportRoute, { target })
    cleanup = () => unmount(instance)
    flushSync()
    web.reply(web.next('localization.getAll'), hostStrings(language))
    const initial = web.next('georeference.getCurrentState')
    if (failedRead) web.fail(initial, 'HANDLER_ERROR', 'Synthetic host failure')
    else web.reply(initial, currentState('doc-a'))
    await flush()
  }

  async function chooseSource(index: number) {
    await click(all<HTMLButtonElement>('ul button')[index])
    web.reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await flush()
  }

  /** Local folder, scanned: the page is on the Select step with the context still unanswered. */
  async function openLocalSelection(language: MockLanguage = 'english', tiles: unknown[] = TILES, failedRead = false) {
    await openImport(language, failedRead)
    await chooseSource(0)
    const folder = target.querySelector<HTMLInputElement>('#import-folder-path')!
    folder.value = FOLDER
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
    expect(sent('plateau.scanFolder')).toEqual([{ path: FOLDER }])
    await finishJob('plateau.scanFolder', { tiles })
    await openSingleOutput(target, flush)
  }

  const ONLINE_AREA = { aliases: [], city: 'Synthetic City', code: '99101', codeLabel: '99101', displayLabel: 'Synthetic City (99101)', hasBuildings: true, label: 'Synthetic City', latitude: 35.68, longitude: 139.76, prefecture: 'Synthetic', searchTokens: 'synthetic 99101', ward: '' }
  const ONLINE_GRIDS = TILES.slice(0, 4).map(({ id, geometry }) => ({ id, label: id, lod: '2', texture: false, geometry, areaCodes: ['99101'], areaLabels: ['Synthetic City'] }))

  /** Online catalog, one area, its grids loaded: the page is on the Select step with the context unanswered. */
  async function openOnlineSelection(language: MockLanguage = 'english') {
    await openImport(language)
    await chooseSource(1)
    await finishJob('plateau.onlineCatalog', { areaCount: 1, datasetCount: 1, dracoAvailable: true, dracoMessage: '', documentId: 'doc-a', suggestion: null, areas: [ONLINE_AREA] })
    await click(button(/Synthetic City \(99101\)/))
    expect(sent('plateau.onlineGrids')).toEqual([{ areaCode: '99101', areaCodes: ['99101'] }])
    await finishJob('plateau.onlineGrids', { areaCode: '99101', areaCodes: ['99101'], areaLabel: 'Synthetic City', areaLabels: ['Synthetic City'], datasetLod: '2', datasetTexture: false, gridCount: ONLINE_GRIDS.length, grids: ONLINE_GRIDS })
    await openSingleOutput(target, flush)
  }

  // ─── Entry ────────────────────────────────────────────────────────────────
  describe('on entry', () => {
    it('reads the context once for the confirmed project and starts nothing', async () => {
      await openLocalSelection()

      expect(sent('plateau.selectionContext')).toEqual([{ documentId: 'doc-a' }])
      expect(actions()).toEqual([])
      expect(selectedOnMap()).toEqual([])
      expect(text()).toContain('No tiles selected')
      expect(mapCalls.some((call) => call.method === 'showContextOutline' || call.method === 'showRadiusRing')).toBe(false)

      await answerContext()

      // The context draws the footprint, the project base point and the default ring. It selects nothing.
      expect(lastMapCall('showContextOutline')?.args).toEqual([FOOTPRINT])
      expect(lastMapCall('showReferenceMarkers')?.args).toEqual([[{ ...CENTRE, title: 'Project base point', kind: 'projectBasePoint' }]])
      expect(lastMapCall('showRadiusRing')?.args).toEqual([CENTRE.latitude, CENTRE.longitude, 250])
      expect(selectedOnMap()).toEqual([])
      expect(all('[role="radio"][aria-checked="true"]').map((radio) => radio.textContent?.trim())).toContain('250 m')
      expect(actions()).toEqual([])

      // Working in the step does not ask again.
      await clickCell('c00')
      await click(button('500 m'))
      expect(sent('plateau.selectionContext')).toHaveLength(1)
      expect(actions()).toEqual([])
    })

    it('keeps the project, the folder and the source in view', async () => {
      await openLocalSelection()
      await answerContext()

      const context = Object.fromEntries(all('dl dt').map((term) => [term.textContent?.trim(), term.nextElementSibling?.textContent?.trim()]))
      expect(context.Project).toBe('Station A.rvt')
      expect(context.Folder).toBe(FOLDER)
      expect(target.querySelector('aside')?.getAttribute('aria-label')).toBe('Local Folder')
    })
  })

  // ─── Radius ───────────────────────────────────────────────────────────────
  describe('radius', () => {
    it('selects whole cells the circle touches only when asked, and leaves them open to refinement', async () => {
      await openLocalSelection()
      await answerContext()

      await click(button('Select within 250 m'))
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(text()).toContain('The 250 m circle touches 2 of 5 tiles.')

      // Choosing another radius moves the ring and nothing else.
      await click(button('500 m'))
      expect(lastMapCall('showRadiusRing')?.args).toEqual([CENTRE.latitude, CENTRE.longitude, 500])
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(text()).not.toContain('The 250 m circle touches')

      await click(button('Select within 500 m'))
      expect(selectedOnMap()).toEqual(['c00', 'c10', 'c01', 'c11'])
      expect(text()).toContain('The 500 m circle touches 4 of 5 tiles.')

      await click(button('1 km'))
      await click(button('Select within 1 km'))
      expect(selectedOnMap()).toEqual(['c00', 'c10', 'c01', 'c11'])

      // Manual refinement after the radius: one cell out, one far cell in.
      await clickCell('c00')
      await clickCell('far')
      expect(selectedOnMap()).toEqual(['c10', 'c01', 'c11', 'far'])
      fireMapEvent('overlayRectangleSelect', { featureIds: ['c00'] })
      await flush()
      expect(selectedOnMap()).toEqual(['c00', 'c10', 'c01', 'c11', 'far'])

      // The radius replaces the selection instead of adding to it.
      await click(button('250 m'))
      await click(button('Select within 250 m'))
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(actions()).toEqual([])
    })

    it('says so when the circle touches nothing', async () => {
      await openLocalSelection('english', [TILES[4]])
      await answerContext()

      await click(button('Select within 250 m'))
      expect(selectedOnMap()).toEqual([])
      expect(text()).toContain('No tile touches the 250 m circle around the project base point. Pick tiles on the map.')
    })

    it('stays off, with the reason, while the project has no confirmed location, and manual selection still works', async () => {
      await openLocalSelection()
      expect(button('Select within 250 m').disabled).toBe(true)
      expect(text()).toContain('Reading the project location…')

      await answerContext(hostContext('doc-a', { latitude: null, longitude: null }))

      expect(button('Select within 250 m').disabled).toBe(true)
      expect(all<HTMLButtonElement>('[role="radio"]').filter((radio) => /^(250 m|500 m|1 km)$/.test(radio.textContent?.trim() ?? '')).every((radio) => radio.disabled)).toBe(true)
      expect(text()).toContain('This project has no confirmed location, so the radius cannot be used. Pick on the map instead.')
      const help = document.getElementById(button('Select within 250 m').getAttribute('aria-describedby')!)
      expect(help?.textContent).toContain('no confirmed location')
      // The footprint still shows; no centre or ring is invented.
      expect(lastMapCall('showContextOutline')?.args).toEqual([FOOTPRINT])
      expect(mapCalls.some((call) => call.method === 'showReferenceMarkers' || call.method === 'showRadiusRing')).toBe(false)

      await clickCell('c00')
      expect(selectedOnMap()).toEqual(['c00'])
      await click(button('All'))
      expect(selectedOnMap()).toEqual(TILES.map((tile) => tile.id))
      await click(button('None'))
      expect(selectedOnMap()).toEqual([])
    })

    it('uses the centre when there is no footprint to draw', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { footprintGeoJson: '' }))

      expect(mapCalls.some((call) => call.method === 'showContextOutline')).toBe(false)
      expect(lastMapCall('showRadiusRing')?.args).toEqual([CENTRE.latitude, CENTRE.longitude, 250])
      await click(button('Select within 250 m'))
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
    })
  })

  // ─── Local solids options and exact requests ──────────────────────────────
  describe('local solids', () => {
    it('sends every category and lightweight extrusion by default, with the confirmed project', async () => {
      await openLocalSelection()
      await answerContext()

      expect(all<HTMLInputElement>('fieldset input[type="checkbox"]').map((box) => box.checked)).toEqual([true, true, true, true, true, true])
      expect(input('Lightweight extrusions').checked).toBe(true)
      expect(text()).toContain('May take longer.')
      expect(text()).toContain('Needs local terrain (DEM) data in the folder.')

      await click(button('Select within 250 m'))
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      // Nothing is sent until Revit confirms the project is still the same one.
      expect(sent('plateau.importTiles')).toEqual([])
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c01', 'c11'], mode: 'solids', documentId: 'doc-a', featureTypes: ALL_FEATURES, geometryMode: 'LightweightExtrusion' }
      ])
    })

    it('sends exactly the chosen categories and geometry', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')

      await click(input('Roads'))
      await click(input('Sidewalks'))
      await click(input('Lightweight masses on relief'))
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: ['Building', 'Bridge', 'Vegetation', 'LandUse'], geometryMode: 'LightweightMassOnRelief' }
      ])
    })

    it('offers only what the host reports', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: ['Road', 'Building', 'Tunnel'], geometryModes: ['DetailedDirectShape', 'LightweightExtrusion'] }))
      await clickCell('c00')

      expect(all('fieldset label').map((label) => label.querySelector('span span')?.textContent?.trim())).toEqual(['Buildings', 'Roads', 'Lightweight extrusions', 'Detailed shapes'])
      await click(input('Detailed shapes'))
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: ['Building', 'Road'], geometryMode: 'DetailedDirectShape' }
      ])
    })

    it('cannot import with no category', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: ['Building', 'Road'] }))
      await clickCell('c00')
      expect(button('Review').disabled).toBe(false)

      await click(input('Buildings'))
      await click(input('Roads'))

      expect(button('Review').disabled).toBe(true)
      expect(text()).toContain('Select at least one category to import.')
      await click(button('Review'))
      expect(sent('plateau.importTiles')).toEqual([])
      expect(web.sent('georeference.getCurrentState')).toHaveLength(1)

      await click(input('Roads'))
      expect(button('Review').disabled).toBe(false)
    })

    it.each(['mode', 'grids', 'category', 'geometry', 'close'])('does not submit after a %s change during project confirmation', async change => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      if (change === 'mode') await click(button(/^Ground \/ terrain/))
      if (change === 'grids') await clickCell('c11')
      if (change === 'category') await click(input('Roads'))
      if (change === 'geometry') await click(input('Detailed shapes'))
      if (change === 'close') {
        cleanup?.()
        cleanup = undefined
      }
      await confirmProject('doc-a')
      expect(actions()).toEqual([])
      if (change !== 'close') expect(text()).toContain('Review the new selection and start the import again.')
    })

    it.each([
      ['PLATEAU_SELECTION_DOCUMENT_CHANGED', 'The active project changed. Review the selection again.'],
      ['PLATEAU_SELECTION_DOCUMENT_REQUIRED', 'Confirm the active project and review the selection again.'],
      ['PLATEAU_SELECTION_NO_PROJECT', 'Open a Revit project and review the selection again.']
    ])('explains the project refusal %s', async (code, message) => {
      await openLocalSelection()
      web.fail(web.next('plateau.selectionContext'), code, 'Raw host detail')
      await flush()
      expect(text()).toContain(message)
      expect(text()).not.toContain('Raw host detail')
      expect(actions()).toEqual([])
    })

    it('explains a rejected set of local options', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      web.fail(web.next('plateau.importTiles'), 'PLATEAU_IMPORT_CHOICES_INVALID', 'Raw host detail')
      await flush()
      expect(text()).toContain('Review the categories and geometry, then try again.')
      expect(text()).not.toContain('Raw host detail')
    })

    it('keeps the previous request and manual selection on a host that cannot report a context', async () => {
      await openLocalSelection()
      web.fail(web.next('plateau.selectionContext'), 'METHOD_NOT_FOUND', "No handler for 'plateau.selectionContext'")
      await flush()

      expect(button('Select within 250 m').disabled).toBe(true)
      expect(text()).toContain('The project location could not be read, so the radius cannot be used. Pick on the map instead.')
      expect(text()).not.toContain('METHOD_NOT_FOUND')
      expect(text()).not.toContain('No handler')
      expect(target.querySelector('fieldset')).toBeNull()

      await clickCell('c00')
      await clickCell('c11')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([{ path: FOLDER, tileIds: ['c00', 'c11'], mode: 'solids', documentId: 'doc-a' }])
      expect(sent('plateau.selectionContext')).toHaveLength(1)
    })

    it('sends the previous request when the import is pressed before the context has answered', async () => {
      await openLocalSelection()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([{ path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a' }])
    })
  })

  // ─── Output modes ─────────────────────────────────────────────────────────
  describe('output modes', () => {
    it('never sends the solids controls with the DXF or ground output, and keeps them for solids', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')
      await click(input('Roads'))
      await click(input('Detailed shapes'))

      await click(button(/^2D basemap \(DXF\)/))
      expect(target.querySelector('fieldset')).toBeNull()
      await throughReview(target, flush)
      await click(button('Import 2D Basemap'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')).toEqual([{ path: FOLDER, tileIds: ['c00'], mode: 'dxf', documentId: 'doc-a' }])

      // Back from the running job to the selection, without a result.
      const dxfJob = await startJob('plateau.importTiles')
      web.event('job.failed', { jobId: dxfJob, error: 'Synthetic stop' })
      await flush()
      await click(button('Back'))

      await click(button(/^Ground \/ terrain/))
      expect(target.querySelector('fieldset')).toBeNull()
      await throughReview(target, flush)
      await click(button('Import Ground'))
      await confirmProject('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'local', path: FOLDER, tileIds: ['c00'], gridSpacingMeters: 10, documentId: 'doc-a' }])
      const groundJob = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: groundJob, error: 'Synthetic stop' })
      await flush()
      await click(button('Back'))

      // The choices made for solids are still there when solids comes back.
      await click(button(/^3D context \(solids\)/))
      expect(input('Roads').checked).toBe(false)
      expect(input('Detailed shapes').checked).toBe(true)
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')[1]).toEqual({
        path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: ['Building', 'Bridge', 'Sidewalk', 'Vegetation', 'LandUse'], geometryMode: 'DetailedDirectShape'
      })
      expect(sent('plateau.selectionContext')).toHaveLength(1)
    })
  })

  // ─── Online source ────────────────────────────────────────────────────────
  describe('online source', () => {
    it('reads the context once, downloads nothing on entry and offers no local controls', async () => {
      await openOnlineSelection()

      expect(sent('plateau.selectionContext')).toEqual([{ documentId: 'doc-a' }])
      expect(actions()).toEqual([])
      await answerContext()

      expect(target.querySelector('fieldset')).toBeNull()
      expect(text()).toContain('4 grids overlap the chosen areas. Some may have no data. Nothing is downloaded until you import.')
      expect(text()).toContain('Not known until the grids are downloaded: the download size, how many objects they hold and how long the import takes.')
      expect(text()).not.toContain('Listed files')
      expect(all('dl dt').map((term) => term.textContent?.trim())).toEqual(expect.arrayContaining(['Project', 'Areas', 'Candidates', 'Selected']))
      expect(selectedOnMap()).toEqual([])
      expect(actions()).toEqual([])
    })

    it('selects grids by radius and sends the online request unchanged, with the confirmed project', async () => {
      await openOnlineSelection()
      await answerContext()

      await click(button('Select within 250 m'))
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(text()).toContain('The 250 m circle touches 2 of 4 grids.')
      await throughReview(target, flush)
      await click(button('Import Selected Grids'))
      await confirmProject('doc-a')

      expect(sent('plateau.onlineImport')).toEqual([
        { areaCode: '99101', areaCodes: ['99101'], gridIds: ['c01', 'c11'], areaSelections: [{ areaCode: '99101', gridIds: ['c01', 'c11'] }], mode: 'solids', categories: ['buildings'], documentId: 'doc-a' }
      ])
      expect(sent('plateau.importTiles')).toEqual([])
    })

    it('sends the online DXF and terrain requests without local controls', async () => {
      await openOnlineSelection()
      await answerContext()
      await clickCell('c00')

      await click(button(/^2D basemap \(DXF\)/))
      await throughReview(target, flush)
      await click(button('Import 2D Basemap'))
      await confirmProject('doc-a')
      expect(sent('plateau.onlineImport')).toEqual([
        { areaCode: '99101', areaCodes: ['99101'], gridIds: ['c00'], areaSelections: [{ areaCode: '99101', gridIds: ['c00'] }], mode: 'dxf', categories: ['buildings', 'roads', 'landuse'], documentId: 'doc-a' }
      ])
      const job = await startJob('plateau.onlineImport')
      web.event('job.failed', { jobId: job, error: 'Synthetic stop' })
      await flush()
      await click(button('Back'))

      await click(button(/^Ground \/ terrain/))
      await throughReview(target, flush)
      await click(button('Import Ground'))
      await confirmProject('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId: 'doc-a' }])
    })
  })

  // ─── Guards ───────────────────────────────────────────────────────────────
  describe('guards', () => {
    it('ignores a context that answers late for the previous project', async () => {
      await openLocalSelection()
      const forA = web.next('plateau.selectionContext')

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(sent('plateau.selectionContext')).toEqual([{ documentId: 'doc-a' }, { documentId: 'doc-b' }])

      web.reply(forA, hostContext('doc-a'))
      await flush()
      expect(button('Select within 250 m').disabled).toBe(true)
      expect(text()).toContain('Reading the project location…')
      expect(mapCalls.some((call) => call.method === 'showContextOutline' || call.method === 'showRadiusRing')).toBe(false)
      expect(target.querySelector('fieldset')).toBeNull()

      await answerContext(hostContext('doc-b', { latitude: 35.7, longitude: 139.8 }))
      expect(button('Select within 250 m').disabled).toBe(false)
      expect(lastMapCall('showRadiusRing')?.args).toEqual([35.7, 139.8, 250])
      expect(text()).toContain('Station B.rvt')
    })

    it('refuses a context that names another project than the one asked about', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-z'))

      expect(button('Select within 250 m').disabled).toBe(true)
      expect(text()).toContain('The project location could not be read')
      expect(target.querySelector('fieldset')).toBeNull()
      expect(mapCalls.some((call) => call.method === 'showContextOutline')).toBe(false)
    })

    it('clears the selection and the choices when the project changes, and says so', async () => {
      await openLocalSelection()
      await answerContext()
      await click(button('Select within 250 m'))
      await click(input('Roads'))
      await click(input('Detailed shapes'))

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      expect(selectedOnMap()).toEqual([])
      expect(text()).toContain('The active project changed, so the selection was cleared. Check the project, then select again.')
      expect(text()).not.toContain('The 250 m circle touches')
      expect(button('Review').disabled).toBe(true)
      expect(lastMapCall('showContextOutline', 'clearContextOutline')?.method).toBe('clearContextOutline')
      expect(lastMapCall('showRadiusRing', 'clearRadiusRing')?.method).toBe('clearRadiusRing')
      expect(actions()).toEqual([])

      await answerContext(hostContext('doc-b'))
      expect(input('Roads').checked).toBe(true)
      expect(input('Lightweight extrusions').checked).toBe(true)
    })

    it('forgets the selection when the model closes, and reads nothing for no project', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')

      web.event('document.changed', { documentId: '', documentTitle: '' })
      await flush()

      expect(selectedOnMap()).toEqual([])
      expect(sent('plateau.selectionContext')).toHaveLength(1)
      expect(button('Select within 250 m').disabled).toBe(true)
      expect(text()).toContain('No project is confirmed, so the radius cannot be used. Pick on the map instead.')
      expect(text()).toContain('Not confirmed')
    })

    it.each(['event', 'confirm'])('clears local choices made before the first project was identified by %s', async (via) => {
      await openLocalSelection('english', TILES, true)
      await clickCell('c00')
      expect(selectedOnMap()).toEqual(['c00'])
      if (via === 'event') {
        web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
        await flush()
      } else {
        await throughReview(target, flush)
        await click(button('Import Selected Tiles'))
        await confirmProject('doc-b', 'Station B.rvt')
      }
      expect(selectedOnMap()).toEqual([])
      expect(actions()).toEqual([])
      expect(button('Review').disabled).toBe(true)
      expect(sent('plateau.selectionContext')).toEqual([{ documentId: 'doc-b' }])
    })

    it('shows only the terrain extent controls for online ground and restores the grids for DXF', async () => {
      await openOnlineSelection()
      await answerContext()
      await clickCell('c00')
      mapCalls.length = 0
      await click(button(/^Ground \/ terrain/))
      expect(target.querySelector<HTMLInputElement>('#ground-radius')?.value).toBe('600')
      expect(text()).not.toContain('Select within 250 m')
      expect(text()).not.toContain('Selected Grids')
      expect(text()).not.toContain('grids overlap')
      expect(lastMapCall('clearRadiusRing')).toBeDefined()
      expect(lastMapCall('clearFeatureSelectionOverlay')).toBeDefined()
      expect(lastMapCall('showRadiusRing')).toBeUndefined()
      await clickCell('c01')
      await click(button(/^2D basemap/))
      expect(selectedOnMap()).toEqual(['c00'])
      expect(lastMapCall('showRadiusRing')?.args).toEqual([CENTRE.latitude, CENTRE.longitude, 250])
    })

    it('sends nothing when Revit reports another project at the moment of import', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')

      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-b', 'Station B.rvt')

      expect(actions()).toEqual([])
      expect(selectedOnMap()).toEqual([])
      expect(text()).toContain('The active project changed, so the selection was cleared.')
      expect(sent('plateau.selectionContext')).toEqual([{ documentId: 'doc-a' }, { documentId: 'doc-b' }])
    })

    it('sends nothing when the project cannot be confirmed', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')

      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      web.fail(web.next('georeference.getCurrentState'), 'HANDLER_ERROR', 'Synthetic host failure')
      await flush()

      expect(actions()).toEqual([])
      expect(text()).toContain('The active project could not be confirmed, so nothing was sent to Revit. Try again.')
      expect(text()).not.toContain('Synthetic host failure')
      expect(selectedOnMap()).toEqual(['c00'])

      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject(null)
      expect(actions()).toEqual([])
    })

    it.each([false, true])('drops grids from the previous project after a failed initial read = %s', async (failedRead) => {
      await openImport('english', failedRead)
      await chooseSource(1)
      await finishJob('plateau.onlineCatalog', {
        areaCount: 1, datasetCount: 1, dracoAvailable: true, dracoMessage: '',
        documentId: 'doc-a', suggestion: { areaCode: '99101', latitude: 35.68, longitude: 139.76 }, areas: [ONLINE_AREA]
      })
      const jobId = await startJob('plateau.onlineGrids')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      web.event('job.completed', { jobId, result: { areaCode: '99101', areaCodes: ['99101'], grids: ONLINE_GRIDS } })
      await flush()
      expect(sent('plateau.selectionContext')).toHaveLength(0)
      expect(sent('job.cancel')).toEqual([{ jobId }])
      expect(hasButton('Import Selected Grids')).toBe(false)
    })

    it('does not display a completed import under a different project', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      await finishJob('plateau.importTiles', { tilesImported: 1, importedElements: 77, groups: 1, mode: 'solids', warnings: [] })
      expect(text()).toContain('Import Complete')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(text()).not.toContain('Import Complete')
      expect(sent('job.cancel')).toEqual([])
    })

    it('cancels an import the project changed under and drops its late reply', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      const jobId = await startJob('plateau.importTiles')
      web.event('job.progress', { jobId, percent: 40, message: 'Synthetic progress' })
      await flush()
      expect(text()).toContain('Synthetic progress')

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      expect(sent('job.cancel')).toEqual([{ jobId }])
      expect(text()).toContain('The active project changed. The selection was cleared and cancellation was requested for the previous import.')
      expect(selectedOnMap()).toEqual([])

      web.event('job.progress', { jobId, percent: 90, message: 'Late progress' })
      web.event('job.completed', { jobId, result: { tilesImported: 1, importedElements: 77, groups: 1, mode: 'solids', warnings: [] } })
      await flush()

      expect(text()).not.toContain('Import Complete')
      expect(text()).not.toContain('77')
      expect(text()).not.toContain('Late progress')
      expect(hasButton('Review')).toBe(true)
      expect(sent('plateau.importTiles')).toHaveLength(1)
      // The step list does not mark an import as done for the new project either.
      const { workflow } = await import('$lib/shell')
      const { get } = await import('svelte/store')
      expect(get(workflow)?.current).toBe('data')
      expect([...(get(workflow)?.completed ?? [])]).not.toContain('import')
    })

    it('stops on Cancel, keeps the selection and the choices, and does not read the context again', async () => {
      await openLocalSelection()
      await answerContext()
      await click(button('Select within 250 m'))
      await click(input('Roads'))
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      const jobId = await startJob('plateau.importTiles')

      await click(button('Cancel import'))
      expect(sent('job.cancel')).toEqual([{ jobId }])
      web.event('job.failed', { jobId, cancelled: true, error: 'Cancelled' })
      await flush()

      expect(text()).toContain('Import cancelled')
      expect(text()).not.toContain('Import failed')
      expect(text()).not.toContain('Import Complete')
      await click(button('Back'))

      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(input('Roads').checked).toBe(false)
      expect(sent('plateau.selectionContext')).toHaveLength(1)
      expect(sent('plateau.importTiles')).toHaveLength(1)
    })

    it('confirms the project again before a retry', async () => {
      await openLocalSelection()
      await answerContext()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      const jobId = await startJob('plateau.importTiles')
      web.event('job.failed', { jobId, error: 'Synthetic host failure' })
      await flush()
      expect(text()).toContain('Synthetic host failure')

      await click(button('Retry'))
      expect(sent('plateau.importTiles')).toHaveLength(1)
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toHaveLength(2)
      expect(sent('plateau.importTiles')[1]).toEqual(sent('plateau.importTiles')[0])
    })
  })

  // ─── Honest figures ───────────────────────────────────────────────────────
  describe('figures', () => {
    const figures = () => Object.fromEntries(all('section dl dt').map((term) => [term.textContent?.trim(), term.nextElementSibling?.textContent?.trim()]))

    it('counts grids in the folder, selected grids and measured file sizes as three different things', async () => {
      await openLocalSelection()
      await answerContext()

      expect(figures()).toEqual({ 'In folder': '5', Selected: '0' })
      expect(text()).toContain('5 tiles have files in this folder. They are already on this computer.')
      expect(text()).toContain('Not known until the files are read: how many objects they hold and how long the import takes.')

      // c00 and c01 were measured; together 30 MB.
      await clickCell('c00')
      await clickCell('c01')
      expect(figures()).toEqual({ 'In folder': '5', Selected: '2', 'Listed files': '30.0 MB' })
      expect(text()).toContain('Listed files is the size of the files named for the selected tiles. Files that cover a wider area are not counted.')

      // c11 reports 0 bytes and c10 reports no size: unknown, never added as zero.
      await clickCell('c11')
      await clickCell('c10')
      expect(figures()).toEqual({ 'In folder': '5', Selected: '4', 'Listed files': '30.0 MB' })
      expect(text()).toContain('Listed files covers 2 of 4 selected tiles. The size of the others is not known.')

      await clickCell('c00')
      await clickCell('c01')
      expect(figures()).toEqual({ 'In folder': '5', Selected: '2' })
      expect(text()).toContain('The file size of the selected tiles is not known.')
      expect(text()).not.toContain('0.0 MB')
    })

    it('shows no time or object estimate', async () => {
      await openLocalSelection()
      await answerContext()
      await click(button('All'))

      expect(text()).not.toMatch(/~\s*\d|\bmin\b|Time/)
      expect(Object.keys(figures())).toEqual(['In folder', 'Selected', 'Listed files'])
    })

    it('reports what Revit reported, with its warnings, and never the selection as a result', async () => {
      await openLocalSelection()
      await answerContext()
      await click(button('Select within 250 m'))
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      await finishJob('plateau.importTiles', { tilesImported: 2, importedElements: 1596, groups: 2, mode: 'solids', summary: '', warnings: ['Synthetic warning: relief fallback used'] })

      expect(text()).toContain('Import Complete')
      expect(text()).toContain('1596 elements imported')
      expect(text()).toContain('Synthetic warning: relief fallback used')
    })

    it('says the count is unknown when Revit reports none', async () => {
      await openLocalSelection()
      await answerContext()
      await click(button('Select within 250 m'))
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      await finishJob('plateau.importTiles', { tilesImported: 2, mode: 'solids', warnings: [] })

      expect(text()).toContain('Revit did not report how many elements were created.')
      expect(text()).not.toMatch(/2 elements imported/)
    })
  })

  // ─── Japanese ─────────────────────────────────────────────────────────────
  describe('in Japanese', () => {
    it('shows the area, the options and the review from the host table and sends the same request', async () => {
      await openLocalSelection('japanese')
      await answerContext()

      expect(lastMapCall('showReferenceMarkers')?.args).toEqual([[{ ...CENTRE, title: 'プロジェクト基準点', kind: 'projectBasePoint' }]])
      for (const phrase of ['半径で選択', 'プロジェクト基準点からの半径', 'カテゴリ', '建築物', '土地利用', 'ソリッドの形状', '時間がかかる場合があります。', 'ローカルの地形 (DEM) データが必要です。', '確認', 'フォルダー内', 'ファイルを読み込むまで不明']) {
        expect(text(), phrase).toContain(phrase)
      }

      await click(button('250 m 以内を選択'))
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(text()).toContain('半径 250 m の円は 5 件中 2 件のタイルに触れています。')

      await click(input('道路'))
      await click(input('詳細なシェイプ'))
      await throughReview(target, flush)
      await click(button('選択したタイルを取込'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c01', 'c11'], mode: 'solids', documentId: 'doc-a', featureTypes: ['Building', 'Bridge', 'Sidewalk', 'Vegetation', 'LandUse'], geometryMode: 'DetailedDirectShape' }
      ])
    })

    it('explains in Japanese why the radius is off and what a project change did', async () => {
      await openLocalSelection('japanese')
      await answerContext(hostContext('doc-a', { latitude: null, longitude: null }))
      expect(text()).toContain('このプロジェクトには確認済みの位置がないため、半径は使用できません。マップ上で選択してください。')

      await clickCell('c00')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(text()).toContain('アクティブなプロジェクトが変わったため、選択を解除しました。')
    })

    it('names grids, not tiles, for the online source', async () => {
      await openOnlineSelection('japanese')
      await answerContext()

      await click(button('250 m 以内を選択'))
      expect(text()).toContain('半径 250 m の円は 4 件中 2 件のメッシュに触れています。')
      expect(text()).toContain('取込を実行するまでダウンロードは行いません。')
    })
  })

  // ─── Narrow window and assistive technology ───────────────────────────────
  describe('layout and accessibility', () => {
    it('names every control group and ties each explanation to its control', async () => {
      await openLocalSelection()
      await answerContext()

      const named = (id: string | null) => (id ? document.getElementById(id)?.textContent?.trim() : undefined)
      expect(all('section[aria-labelledby]').map((section) => named(section.getAttribute('aria-labelledby')))).toEqual(['Select by radius', 'Selected Tiles', 'Review'])
      expect(all('[role="radiogroup"]').map((group) => group.getAttribute('aria-label') ?? named(group.getAttribute('aria-labelledby')))).toEqual(['Radius around the project base point', 'Import as'])
      expect(all('fieldset legend').map((legend) => legend.textContent?.trim())).toEqual(['Categories', 'Solid geometry'])
      expect(named(target.querySelector('fieldset')!.getAttribute('aria-describedby'))).toContain('Unchecked categories are not imported.')
      expect(named(button('Select within 250 m').getAttribute('aria-describedby'))).toContain('as whole tiles')
      // Results of an action are announced without moving focus.
      expect(all('[role="status"]').length).toBeGreaterThanOrEqual(2)
      // Every checkbox and radio is a native input inside its label.
      expect(all('fieldset input').every((control) => control.closest('label') !== null)).toBe(true)
      expect(all<HTMLInputElement>('fieldset input[type="radio"]').every((radio) => radio.name === 'import-solid-geometry')).toBe(true)
    })

    it('keeps the map and the selection usable when the panel is folded away in a narrow window', async () => {
      window.matchMedia = ((query: string) => ({ matches: true, media: query, addEventListener: () => {}, removeEventListener: () => {} })) as unknown as typeof window.matchMedia
      await openLocalSelection()
      await answerContext()
      await click(button('500 m'))
      await click(input('Roads'))

      const panel = target.querySelector('aside')!
      expect(panel.className).toContain('absolute')
      expect(panel.className).toContain('w-[300px]')
      await click(panel.querySelector<HTMLButtonElement>('header button')!)

      expect(target.querySelector('aside')).toBeNull()
      expect(target.querySelector('[data-testid="map"]')).not.toBeNull()
      await clickCell('c00')
      expect(selectedOnMap()).toEqual(['c00'])

      await click(button('Data'))
      expect(all('[role="radio"][aria-checked="true"]').map((radio) => radio.textContent?.trim())).toContain('500 m')
      expect(input('Roads').checked).toBe(false)
      expect(text()).toContain('Selected Tiles')
      expect(sent('plateau.selectionContext')).toHaveLength(1)
      expect(actions()).toEqual([])
    })
  })

  // ─── The four added local themes ──────────────────────────────────────────
  describe('added local themes', () => {
    const ADDED = ['Railway', 'WaterBody', 'Square', 'CityFurniture']
    const TEN = [...ALL_FEATURES, ...ADDED]
    const categories = () => all<HTMLLabelElement>('fieldset label').filter((label) => label.querySelector('input[type="checkbox"]'))
    const categoryNames = () => categories().map((label) => label.querySelector('span span')?.textContent?.trim())
    const categoryChecks = () => categories().map((label) => label.querySelector('input')!.checked)

    it('lists them after the six in the same checkboxes, unchecked, and imports only the six until asked', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')

      expect(categoryNames()).toEqual(['Buildings', 'Bridges', 'Roads', 'Sidewalks', 'Vegetation', 'Land use', 'Railways', 'Water bodies', 'Squares', 'City furniture'])
      expect(categoryChecks()).toEqual([true, true, true, true, true, true, false, false, false, false])
      expect(all('fieldset legend').map((legend) => legend.textContent?.trim())).toEqual(['Categories', 'Solid geometry'])
      // Offering them starts nothing.
      expect(actions()).toEqual([])

      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: ALL_FEATURES, geometryMode: 'LightweightExtrusion' }
      ])
    })

    it('sends the added themes the user checked, in the agreed order, beside the earlier choices', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')

      await click(input('City furniture'))
      await click(input('Roads'))
      await click(input('Railways'))
      expect(categoryChecks()).toEqual([true, true, false, true, true, true, true, false, false, true])
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: ['Building', 'Bridge', 'Sidewalk', 'Vegetation', 'LandUse', 'Railway', 'CityFurniture'], geometryMode: 'LightweightExtrusion' }
      ])
    })

    it.each([
      ['Railways', 'Railway'],
      ['Water bodies', 'WaterBody'],
      ['Squares', 'Square'],
      ['City furniture', 'CityFurniture']
    ])('imports %s alone when it is the only category checked', async (label, code) => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')
      for (const name of ['Buildings', 'Bridges', 'Roads', 'Sidewalks', 'Vegetation', 'Land use']) await click(input(name))
      expect(button('Review').disabled).toBe(true)
      expect(text()).toContain('Select at least one category to import.')

      await click(input(label))
      expect(button('Review').disabled).toBe(false)
      expect(text()).not.toContain('Select at least one category to import.')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: [code], geometryMode: 'LightweightExtrusion' }
      ])
    })

    it('takes an added theme out again when its box is cleared', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')

      await click(input('Squares'))
      expect(input('Squares').checked).toBe(true)
      await click(input('Squares'))
      expect(input('Squares').checked).toBe(false)
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')[0]).toMatchObject({ featureTypes: ALL_FEATURES })
    })

    it('shows only the added themes the host offers, and none on a host from before them', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: ['WaterBody', ...ALL_FEATURES, 'Tunnel'] }))
      await clickCell('c00')
      expect(categoryNames()).toEqual(['Buildings', 'Bridges', 'Roads', 'Sidewalks', 'Vegetation', 'Land use', 'Water bodies'])
      for (const absent of ['Railways', 'Squares', 'City furniture']) expect(text()).not.toContain(absent)

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      await answerContext(hostContext('doc-b'))
      expect(categoryNames()).toEqual(['Buildings', 'Bridges', 'Roads', 'Sidewalks', 'Vegetation', 'Land use'])
      expect(categoryChecks()).toEqual([true, true, true, true, true, true])
      for (const absent of ['Railways', 'Water bodies', 'Squares', 'City furniture']) expect(text()).not.toContain(absent)
    })

    it('goes back to unchecked when the project changes', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')
      await click(input('Railways'))
      await click(input('Water bodies'))
      await click(input('Roads'))

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(actions()).toEqual([])
      await answerContext(hostContext('doc-b', { featureTypes: TEN }))

      expect(categoryChecks()).toEqual([true, true, true, true, true, true, false, false, false, false])
      await clickCell('c11')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-b', 'Station B.rvt')
      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c11'], mode: 'solids', documentId: 'doc-b', featureTypes: ALL_FEATURES, geometryMode: 'LightweightExtrusion' }
      ])
    })

    it('keeps a checked added theme through the DXF output, which still sends the request of before', async () => {
      await openLocalSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')
      await click(input('Water bodies'))

      await click(button(/^2D basemap \(DXF\)/))
      expect(target.querySelector('fieldset')).toBeNull()
      await throughReview(target, flush)
      await click(button('Import 2D Basemap'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')).toEqual([{ path: FOLDER, tileIds: ['c00'], mode: 'dxf', documentId: 'doc-a' }])
      const dxfJob = await startJob('plateau.importTiles')
      web.event('job.failed', { jobId: dxfJob, error: 'Synthetic stop' })
      await flush()
      await click(button('Back'))

      await click(button(/^3D context \(solids\)/))
      expect(input('Water bodies').checked).toBe(true)
      expect(input('Railways').checked).toBe(false)
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')[1]).toEqual({
        path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: [...ALL_FEATURES, 'WaterBody'], geometryMode: 'LightweightExtrusion'
      })
      expect(sent('plateau.selectionContext')).toHaveLength(1)
    })

    it('sends the request of before, with no theme named, to a host that reports no context', async () => {
      await openLocalSelection()
      web.fail(web.next('plateau.selectionContext'), 'METHOD_NOT_FOUND', "No handler for 'plateau.selectionContext'")
      await flush()
      expect(target.querySelector('fieldset')).toBeNull()
      await clickCell('c00')
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      expect(sent('plateau.importTiles')).toEqual([{ path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a' }])
    })

    it('offers none of them for the online source', async () => {
      await openOnlineSelection()
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      expect(target.querySelector('fieldset input[type="checkbox"]')).toBeNull()
      for (const absent of ['Railways', 'Water bodies', 'Squares', 'City furniture']) expect(text()).not.toContain(absent)
      expect(actions()).toEqual([])
    })

    it('names them in Japanese from the host table and sends the same codes', async () => {
      await openLocalSelection('japanese')
      await answerContext(hostContext('doc-a', { featureTypes: TEN }))
      await clickCell('c00')

      expect(categoryNames()).toEqual(['建築物', '橋梁', '道路', '歩道', '植生', '土地利用', '鉄道', '水部', '広場', '都市設備'])
      expect(categoryChecks()).toEqual([true, true, true, true, true, true, false, false, false, false])
      await click(input('水部'))
      await click(input('都市設備'))
      await throughReview(target, flush)
      await click(button('選択したタイルを取込'))
      await confirmProject('doc-a')

      expect(sent('plateau.importTiles')).toEqual([
        { path: FOLDER, tileIds: ['c00'], mode: 'solids', documentId: 'doc-a', featureTypes: [...ALL_FEATURES, 'WaterBody', 'CityFurniture'], geometryMode: 'LightweightExtrusion' }
      ])
    })
  })
})
