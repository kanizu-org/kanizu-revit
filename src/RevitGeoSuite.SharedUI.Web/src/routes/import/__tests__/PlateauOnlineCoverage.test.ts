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

// Synthetic cells of one third-level mesh each. The project sits in c01: a 250 m circle touches
// c01 and c11 only.
function cell(id: string, west: number, south: number) {
  const east = west + 0.0125
  const north = south + 1 / 120
  return { id, geometry: { type: 'Polygon', coordinates: [[[west, south], [east, south], [east, north], [west, north], [west, south]]] } }
}
const SOUTH = 35.675
const NORTH = SOUTH + 1 / 120
const CELLS = [cell('c00', 139.75, SOUTH), cell('c10', 139.7625, SOUTH), cell('c01', 139.75, NORTH), cell('c11', 139.7625, NORTH)]
const CENTRE = { latitude: NORTH + 0.0027, longitude: 139.76 }
const FOLDER = 'C:\\Synthetic\\plateau'

const CITY = '99101'
const TOWN = '99102'
const LABELS: Record<string, string> = { [CITY]: 'Synthetic City', [TOWN]: 'Synthetic Town' }
const area = (code: string) => ({ aliases: [], city: LABELS[code], code, codeLabel: code, displayLabel: `${LABELS[code]} (${code})`, hasBuildings: true, label: LABELS[code], latitude: 35.68, longitude: 139.76, prefecture: 'Synthetic', searchTokens: `synthetic ${code}`, ward: '' })

type Extension = { buildingTileAreaCodes?: unknown; noBuildingTileAreaCodes?: unknown; unknownBuildingTileAreaCodes?: unknown }
const grid = (id: string, areaCodes: string[], extension: Extension = {}) => ({
  id,
  label: id,
  lod: '2',
  texture: false,
  geometry: CELLS.find((c) => c.id === id)!.geometry,
  areaCodes,
  areaLabels: areaCodes.map((code) => LABELS[code]),
  ...extension
})
const present = (...codes: string[]): Extension => ({ buildingTileAreaCodes: codes, noBuildingTileAreaCodes: [], unknownBuildingTileAreaCodes: [] })
const absent = (...codes: string[]): Extension => ({ buildingTileAreaCodes: [], noBuildingTileAreaCodes: codes, unknownBuildingTileAreaCodes: [] })
const unknown = (...codes: string[]): Extension => ({ buildingTileAreaCodes: [], noBuildingTileAreaCodes: [], unknownBuildingTileAreaCodes: codes })

/** One municipality: a building tile over c00, none over c01 and c11, c10 inconclusive. */
const CITY_GRIDS = [grid('c00', [CITY], present(CITY)), grid('c10', [CITY], unknown(CITY)), grid('c01', [CITY], absent(CITY)), grid('c11', [CITY], absent(CITY))]
/** The same grids from a host that sends no building tile evidence. */
const PLAIN_GRIDS = CELLS.map((c) => grid(c.id, [CITY]))

/** Every method that changes a model, downloads data or stops a job. Looking at the counts posts none of them. */
const ACTIONS = ['plateau.importTiles', 'plateau.importGround', 'plateau.onlineImport', 'plateau.ckanDownload', 'osm.importBuildings', 'job.cancel']

const SOLIDS = /^3D context \(solids\)/
const DXF = /^2D basemap \(DXF\)/
const GROUND = /^Ground \/ terrain/
const NOTE = 'An estimate from the tile bounds of the building dataset. It cannot count buildings, and a grid with no building tile can still have buildings or other features on the ground.'
const BLOCKED = 'Every selected grid is confirmed to have no building tile, so there are no building solids to import from this selection. Select other grids, or choose the 2D basemap or the ground instead. The selection is unchanged.'

describe('online building tile coverage', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let nextJob: number
  let mapCalls: MapCall[]
  let fireMapEvent: (type: 'overlayClick', detail: unknown) => void

  beforeEach(() => {
    vi.resetModules()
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
  const click = async (element: HTMLElement) => {
    element.click()
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const actions = () => web.posted.map((message) => message.method).filter((method) => ACTIONS.includes(method))

  /** The cells the page last drew, and the ones it drew as selected. */
  const drawn = () => {
    const draws = mapCalls.filter((call) => call.method === 'showFeatureSelectionOverlay')
    return (JSON.parse(draws[draws.length - 1].args[0] as string) as { features: { properties: { featureId: string; isSelected: boolean } }[] }).features
  }
  const cellsOnMap = () => drawn().map((feature) => feature.properties.featureId)
  const selectedOnMap = () => drawn().filter((feature) => feature.properties.isSelected).map((feature) => feature.properties.featureId)
  const clickCell = async (featureId: string) => {
    fireMapEvent('overlayClick', { featureId })
    await flush()
  }

  /** The building tile section of the selection panel. */
  const section = () => target.querySelector<HTMLElement>('#import-building-tiles')
  const terms = () => Array.from(section()?.querySelectorAll('dt') ?? []).map((term) => term.textContent?.trim())
  /** The three figures as shown: overlaps a building tile, no building tile, not known. */
  const counts = () => Array.from(section()?.querySelectorAll('dd') ?? []).map((value) => Number(value.textContent?.trim()))
  const sectionText = () => section()?.textContent?.replace(/\s+/g, ' ').trim() ?? ''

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
  async function confirmProject(documentId: string | null = 'doc-a', documentTitle = 'Station A.rvt') {
    answerStage(web, documentId, documentTitle)
    await flush()
  }
  async function answerContext(documentId = 'doc-a') {
    web.reply(web.next('plateau.selectionContext'), { documentId, latitude: CENTRE.latitude, longitude: CENTRE.longitude, footprintGeoJson: '', featureTypes: [], geometryModes: [] })
    await flush()
  }

  async function openImport(language: MockLanguage) {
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
    web.reply(web.next('georeference.getCurrentState'), { documentId: 'doc-a', documentTitle: 'Station A.rvt' })
    await flush()
  }

  async function chooseSource(index: number) {
    await click(all<HTMLButtonElement>('ul button')[index])
    web.reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await flush()
  }

  const gridsReply = (grids: ReturnType<typeof grid>[], areaCodes = [CITY]) => ({
    areaCode: areaCodes[0],
    areaCodes,
    areaLabel: LABELS[areaCodes[0]],
    areaLabels: areaCodes.map((code) => LABELS[code]),
    datasetLod: '2',
    datasetTexture: false,
    gridCount: grids.length,
    grids
  })

  /** Online catalog with one area, not yet picked. */
  async function openOnlineCatalog(language: MockLanguage = 'english') {
    await openImport(language)
    await chooseSource(1)
    await finishJob('plateau.onlineCatalog', { areaCount: 1, datasetCount: 1, dracoAvailable: true, dracoMessage: '', documentId: 'doc-a', suggestion: null, areas: [area(CITY)] })
  }

  /** One area, its grids loaded: the page is on the Select step, on the building solids output. */
  async function openOnlineSelection(grids: ReturnType<typeof grid>[] = CITY_GRIDS, language: MockLanguage = 'english') {
    await openOnlineCatalog(language)
    await click(button(/Synthetic City \(99101\)/))
    await finishJob('plateau.onlineGrids', gridsReply(grids))
    await openSingleOutput(target, flush)
  }

  /** Two municipalities suggested for a project on their border, their grids loaded together. */
  async function openBorderSelection(grids: ReturnType<typeof grid>[]) {
    await openImport('english')
    await chooseSource(1)
    const suggested = (code: string) => ({ areaCode: code, displayLabel: `${LABELS[code]} (${code})`, codeLabel: code, nearestDistanceMeters: 0 })
    await finishJob('plateau.onlineCatalog', {
      areaCount: 2,
      datasetCount: 2,
      dracoAvailable: true,
      dracoMessage: '',
      documentId: 'doc-a',
      suggestion: { ...suggested(CITY), latitude: 35.68, longitude: 139.76, message: '', areas: [suggested(CITY), suggested(TOWN)] },
      areas: [area(CITY), area(TOWN)]
    })
    expect(sent('plateau.onlineGrids')).toEqual([{ areaCode: CITY, areaCodes: [CITY, TOWN] }])
    await finishJob('plateau.onlineGrids', gridsReply(grids, [CITY, TOWN]))
    await openSingleOutput(target, flush)
  }

  /** Local folder, scanned: the page is on the Select step. */
  async function openLocalSelection() {
    await openImport('english')
    await chooseSource(0)
    const folder = target.querySelector<HTMLInputElement>('#import-folder-path')!
    folder.value = FOLDER
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
    await finishJob('plateau.scanFolder', { tiles: CELLS })
    await openSingleOutput(target, flush)
  }

  const solidsRequest = (gridIds: string[]) => ({ areaCode: CITY, areaCodes: [CITY], gridIds, areaSelections: [{ areaCode: CITY, gridIds }], mode: 'solids', categories: ['buildings'], documentId: 'doc-a' })

  // ─── The three counts ─────────────────────────────────────────────────────
  describe('counts', () => {
    it('counts every available grid before anything is selected, and starts nothing', async () => {
      await openOnlineSelection()

      expect(document.getElementById(section()!.getAttribute('aria-labelledby')!)?.textContent?.trim()).toBe('Building tiles')
      expect(terms()).toEqual(['Overlaps a building tile', 'No building tile', 'Not known'])
      expect(counts()).toEqual([1, 2, 1])
      expect(sectionText()).toContain('Available grids counted: 4. Nothing is selected yet.')
      expect(selectedOnMap()).toEqual([])
      expect(actions()).toEqual([])
    })

    it('counts only the selected grids once some are selected', async () => {
      await openOnlineSelection()
      await clickCell('c00')
      await clickCell('c10')

      expect(counts()).toEqual([1, 0, 1])
      expect(sectionText()).toContain('Selected grids counted: 2.')
      expect(sectionText()).not.toContain('Available grids counted')

      await clickCell('c00')
      await clickCell('c10')
      expect(counts()).toEqual([1, 2, 1])
      expect(sectionText()).toContain('Available grids counted: 4. Nothing is selected yet.')
    })

    it('says the figures come from tile bounds and cannot count buildings', async () => {
      await openOnlineSelection()
      expect(sectionText()).toContain(NOTE)
      await clickCell('c01')
      expect(sectionText()).toContain(NOTE)
    })

    it('counts a grid on a municipality border once: an overlap wins, then unknown wins over absence', async () => {
      await openBorderSelection([
        grid('c00', [CITY, TOWN], { buildingTileAreaCodes: [TOWN], noBuildingTileAreaCodes: [CITY], unknownBuildingTileAreaCodes: [] }),
        grid('c10', [CITY, TOWN], { buildingTileAreaCodes: [], noBuildingTileAreaCodes: [CITY], unknownBuildingTileAreaCodes: [TOWN] }),
        grid('c01', [CITY, TOWN], absent(CITY, TOWN)),
        grid('c11', [TOWN], present(TOWN))
      ])

      expect(counts()).toEqual([2, 1, 1])
      expect(counts().reduce((sum, n) => sum + n, 0)).toBe(4)
      expect(sectionText()).toContain('Available grids counted: 4.')
    })

    it('shows no counts for the DXF or ground outputs, or for a local folder', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      await click(button(DXF))
      expect(section()).toBeNull()
      expect(text()).not.toContain('Building tiles')
      await click(button(GROUND))
      expect(section()).toBeNull()
      await click(button(SOLIDS))
      expect(counts()).toEqual([0, 1, 0])
    })

    it('shows no counts for a local folder', async () => {
      await openLocalSelection()
      expect(section()).toBeNull()
      await clickCell('c01')
      expect(section()).toBeNull()
      expect(button('Review').disabled).toBe(false)
    })
  })

  // ─── Evidence the page cannot trust ───────────────────────────────────────
  describe('missing or malformed evidence', () => {
    it('counts every grid as not known for a host that sends no evidence, and imports as before', async () => {
      await openOnlineSelection(PLAIN_GRIDS)
      expect(counts()).toEqual([0, 0, 4])

      await clickCell('c01')
      await clickCell('c11')
      expect(counts()).toEqual([0, 0, 2])
      expect(button('Review').disabled).toBe(false)
      await throughReview(target, flush)
      await click(button('Import Selected Grids'))
      await confirmProject('doc-a')
      expect(sent('plateau.onlineImport')).toEqual([solidsRequest(['c01', 'c11'])])
    })

    it('counts a grid with malformed or inconsistent evidence as not known, never as absent', async () => {
      await openOnlineSelection([
        // Named in two arrays.
        grid('c00', [CITY], { buildingTileAreaCodes: [CITY], noBuildingTileAreaCodes: [CITY], unknownBuildingTileAreaCodes: [] }),
        // Not an array.
        grid('c10', [CITY], { noBuildingTileAreaCodes: CITY }),
        // Names an area code the grid does not have.
        grid('c01', [CITY], { noBuildingTileAreaCodes: [CITY, TOWN] }),
        // Not text.
        grid('c11', [CITY], { noBuildingTileAreaCodes: [99101] })
      ])
      expect(counts()).toEqual([0, 0, 4])

      await clickCell('c01')
      expect(counts()).toEqual([0, 0, 1])
      expect(button('Review').disabled).toBe(false)
      expect(text()).not.toContain(BLOCKED)
    })
  })

  // ─── Blocking the building solids, and nothing else ───────────────────────
  describe('a selection with no building tile', () => {
    it('explains why and blocks the building solids, without touching the selection or the map', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      await clickCell('c11')

      expect(counts()).toEqual([0, 2, 0])
      const blocked = target.querySelector<HTMLElement>('#import-building-tiles-blocked')!
      expect(blocked.textContent?.trim()).toBe(BLOCKED)
      expect(section()!.contains(blocked)).toBe(true)
      const importButton = button('Review')
      expect(importButton.disabled).toBe(true)
      expect(importButton.getAttribute('aria-describedby')).toBe('import-building-tiles-blocked')

      await click(importButton)
      expect(actions()).toEqual([])
      expect(web.sent('georeference.getCurrentState')).toHaveLength(1)
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(cellsOnMap()).toEqual(['c00', 'c10', 'c01', 'c11'])
      expect(all('#import-selected-title + div .font-mono.text-small').map((row) => row.textContent?.trim())).toEqual(['c01', 'c11'])
    })

    it('keeps the 2D basemap available for the same selection', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      await click(button(DXF))

      expect(text()).not.toContain(BLOCKED)
      expect(button('Review').disabled).toBe(false)
      await throughReview(target, flush)
      await click(button('Import 2D Basemap'))
      await confirmProject('doc-a')
      expect(sent('plateau.onlineImport')).toEqual([
        { areaCode: CITY, areaCodes: [CITY], gridIds: ['c01'], areaSelections: [{ areaCode: CITY, gridIds: ['c01'] }], mode: 'dxf', categories: ['buildings', 'roads', 'landuse'], documentId: 'doc-a' }
      ])
    })

    it('keeps the ground available for the same selection', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      await click(button(GROUND))

      expect(text()).not.toContain(BLOCKED)
      expect(button('Review').disabled).toBe(false)
      await throughReview(target, flush)
      await click(button('Import Ground'))
      await confirmProject('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId: 'doc-a' }])

      const job = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: job, error: 'Synthetic stop' })
      await flush()
      await click(button('Back'))
      await click(button(SOLIDS))
      // The grid selection is the one made before the ground import.
      expect(selectedOnMap()).toEqual(['c01'])
      expect(button('Review').disabled).toBe(true)
    })

    it('imports a grid that is not known, and every selected grid with it', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      expect(button('Review').disabled).toBe(true)

      await clickCell('c10')
      expect(counts()).toEqual([0, 1, 1])
      expect(text()).not.toContain(BLOCKED)
      expect(button('Review').disabled).toBe(false)
      expect(button('Review').getAttribute('aria-describedby')).toBeNull()

      await throughReview(target, flush)
      await click(button('Import Selected Grids'))
      await confirmProject('doc-a')
      // The grid with no building tile is still sent: the page drops nothing from the selection.
      // Grids go in the order they were selected, and per area in the order the host listed them.
      expect(sent('plateau.onlineImport')).toEqual([{ ...solidsRequest(['c01', 'c10']), areaSelections: [{ areaCode: CITY, gridIds: ['c10', 'c01'] }] }])
    })

    it('blocks nothing while no grid is selected beyond the existing empty selection', async () => {
      await openOnlineSelection([grid('c00', [CITY], absent(CITY)), grid('c10', [CITY], absent(CITY))])
      expect(counts()).toEqual([0, 2, 0])
      expect(text()).not.toContain(BLOCKED)
      expect(target.querySelector('#import-building-tiles-blocked')).toBeNull()
    })
  })

  // ─── Radius, municipalities, projects, late replies ───────────────────────
  describe('interactions', () => {
    it('follows a radius selection and leaves the grids the radius chose selected', async () => {
      await openOnlineSelection()
      await answerContext()
      await clickCell('c00')
      expect(counts()).toEqual([1, 0, 0])

      await click(button('Select within 250 m'))

      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(text()).toContain('The 250 m circle touches 2 of 4 grids.')
      expect(counts()).toEqual([0, 2, 0])
      expect(text()).toContain(BLOCKED)
      expect(button('Review').disabled).toBe(true)
      expect(actions()).toEqual([])

      // Another radius changes nothing until the operator asks.
      await click(button('500 m'))
      expect(selectedOnMap()).toEqual(['c01', 'c11'])
      expect(counts()).toEqual([0, 2, 0])
    })

    it('classifies again from the remaining area codes when a municipality is dropped', async () => {
      await openBorderSelection([
        // The only building tile over c00 belongs to the municipality that is dropped.
        grid('c00', [CITY, TOWN], { buildingTileAreaCodes: [CITY], noBuildingTileAreaCodes: [TOWN], unknownBuildingTileAreaCodes: [] }),
        grid('c10', [CITY, TOWN], { buildingTileAreaCodes: [], noBuildingTileAreaCodes: [TOWN], unknownBuildingTileAreaCodes: [CITY] }),
        grid('c01', [CITY], present(CITY)),
        grid('c11', [TOWN], unknown(TOWN))
      ])
      await clickCell('c00')
      await clickCell('c10')
      expect(counts()).toEqual([1, 0, 1])
      expect(button('Review').disabled).toBe(false)

      await click(target.querySelector<HTMLButtonElement>('button[aria-label="Remove: Synthetic City (99101)"]')!)

      expect(cellsOnMap()).toEqual(['c00', 'c10', 'c11'])
      expect(selectedOnMap()).toEqual(['c00', 'c10'])
      expect(counts()).toEqual([0, 2, 0])
      expect(text()).toContain(BLOCKED)
      expect(button('Review').disabled).toBe(true)

      await clickCell('c00')
      await clickCell('c10')
      expect(counts()).toEqual([0, 2, 1])
      expect(sectionText()).toContain('Available grids counted: 3.')
      expect(actions()).toEqual([])
    })

    it('forgets the evidence when the project changes', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      expect(button('Review').disabled).toBe(true)

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      expect(selectedOnMap()).toEqual([])
      expect(cellsOnMap()).toEqual(['c00', 'c10', 'c01', 'c11'])
      expect(counts()).toEqual([0, 0, 4])
      expect(text()).not.toContain(BLOCKED)

      await clickCell('c01')
      expect(counts()).toEqual([0, 0, 1])
      expect(button('Review').disabled).toBe(false)
      expect(actions()).toEqual([])
    })

    it('forgets the evidence when the grids are loaded again', async () => {
      await openOnlineSelection()
      expect(counts()).toEqual([1, 2, 1])

      await click(button('Back'))
      await click(button('Back'))
      await click(button(/Synthetic City \(99101\)/))
      await finishJob('plateau.onlineGrids', gridsReply(PLAIN_GRIDS))
      await openSingleOutput(target, flush)

      expect(counts()).toEqual([0, 0, 4])
      await clickCell('c01')
      expect(button('Review').disabled).toBe(false)
    })

    it('forgets the evidence when the catalog is loaded again', async () => {
      await openOnlineSelection()
      await click(button('Back'))
      await click(button('Back'))
      await click(button('Back'))
      await chooseSource(1)
      await finishJob('plateau.onlineCatalog', { dracoAvailable: true, documentId: 'doc-a', areas: [area(CITY)] })
      await click(button(/Synthetic City \(99101\)/))
      await finishJob('plateau.onlineGrids', gridsReply([grid('c00', [CITY], unknown(CITY)), grid('c01', [CITY], present(CITY))]))
      await openSingleOutput(target, flush)

      expect(cellsOnMap()).toEqual(['c00', 'c01'])
      expect(counts()).toEqual([1, 0, 1])
    })

    it('ignores the evidence of a grid load that answers after it was replaced', async () => {
      await openOnlineCatalog()
      await click(button(/Synthetic City \(99101\)/))
      const stale = await startJob('plateau.onlineGrids')
      await click(button('Back'))
      await click(button(/Synthetic City \(99101\)/))
      const current = await startJob('plateau.onlineGrids')

      web.event('job.completed', { jobId: stale, result: gridsReply(CELLS.map((c) => grid(c.id, [CITY], absent(CITY)))) })
      await flush()
      await flush()
      expect(section()).toBeNull()

      web.event('job.completed', { jobId: current, result: gridsReply(CITY_GRIDS) })
      await flush()
      await flush()
      await openSingleOutput(target, flush)
      expect(counts()).toEqual([1, 2, 1])

      await clickCell('c00')
      expect(button('Review').disabled).toBe(false)
    })

    it('sends nothing when the output changes to building solids while the project is being confirmed', async () => {
      await openOnlineSelection()
      await clickCell('c01')
      await click(button(DXF))
      await throughReview(target, flush)
      await click(button('Import 2D Basemap'))
      await click(button(SOLIDS))
      await confirmProject('doc-a')

      expect(sent('plateau.onlineImport')).toEqual([])
      expect(text()).toContain('Review the new selection and start the import again.')
      expect(text()).toContain(BLOCKED)
      expect(button('Review').disabled).toBe(true)
      expect(selectedOnMap()).toEqual(['c01'])
    })

    it('sends nothing when the selection loses its last grid with a building tile while the project is being confirmed', async () => {
      await openOnlineSelection()
      await clickCell('c00')
      await clickCell('c01')
      await throughReview(target, flush)
      await click(button('Import Selected Grids'))
      await clickCell('c00')
      await confirmProject('doc-a')

      expect(sent('plateau.onlineImport')).toEqual([])
      expect(text()).toContain('Review the new selection and start the import again.')
      expect(button('Review').disabled).toBe(true)
      expect(selectedOnMap()).toEqual(['c01'])
    })
  })

  // ─── Japanese ─────────────────────────────────────────────────────────────
  describe('in Japanese', () => {
    it('shows the counts, the scope, the caveat and the reason from the host table', async () => {
      await openOnlineSelection(CITY_GRIDS, 'japanese')

      expect(document.getElementById(section()!.getAttribute('aria-labelledby')!)?.textContent?.trim()).toBe('建物タイル')
      expect(terms()).toEqual(['建物タイルと重なる', '建物タイルなし', '不明'])
      expect(counts()).toEqual([1, 2, 1])
      expect(sectionText()).toContain('集計対象：選択可能なメッシュ 4 件。まだ何も選択されていません。')
      expect(sectionText()).toContain('建物データセットのタイル範囲に基づく推定です。建物の数は数えられません。建物タイルがないメッシュでも、現地に建物やその他の地物がある場合があります。')

      await clickCell('c01')
      expect(sectionText()).toContain('集計対象：選択中のメッシュ 1 件。')
      expect(target.querySelector('#import-building-tiles-blocked')?.textContent?.trim()).toBe(
        '選択中のメッシュはすべて、建物タイルがないことが確認されています。そのため、この選択から取り込める建物ソリッドはありません。別のメッシュを選択するか、2Dベースマップまたは地形を選択してください。選択内容は変更していません。'
      )
      expect(button('確認').disabled).toBe(true)
    })
  })
})
