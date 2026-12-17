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
import type { ProjectSnapshot } from '$lib/project/snapshot'
import { hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'

// Synthetic grid cells and folder. c00 has buildings and the roads of its coarser parent; c01 also has DEM.
function cell(id: string, west: number, south: number, themes?: string[], unthemedFiles = false) {
  const east = west + 0.0125
  const north = south + 1 / 120
  return {
    id,
    fileSize: 1_048_576,
    ...(themes ? { themes, unthemedFiles } : {}),
    geometry: { type: 'Polygon', coordinates: [[[west, south], [east, south], [east, north], [west, north], [west, south]]] }
  }
}
const TILES = [
  cell('c00', 139.75, 35.675, ['bldg', 'tran']),
  cell('c01', 139.75, 35.675 + 1 / 120, ['bldg', 'dem', 'tran']),
  cell('c10', 139.7625, 35.675, ['luse'], true)
]
const UNNAMED_TILES = TILES.map(({ themes, unthemedFiles, ...tile }) => tile)
const FOLDER = 'C:\\Synthetic\\plateau'
const CONTEXT = {
  documentId: 'doc-a',
  latitude: 35.6858,
  longitude: 139.76,
  footprintGeoJson: '',
  featureTypes: ['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse'],
  geometryModes: ['LightweightExtrusion']
}

describe('PLATEAU Context preflight', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let nextJob: number
  let fireMapEvent: (type: 'overlayClick', detail: unknown) => void

  beforeEach(() => {
    vi.resetModules()
    vi.doMock('$lib/ui/LeafletMap.svelte', async () => await import('./MapStub.svelte'))
    web = installWebView()
    nextJob = 1
    window.location.hash = '#/context'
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
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const clickCell = async (featureId: string) => {
    fireMapEvent('overlayClick', { featureId })
    await flush()
  }
  /** The project facts beside the selection, term to value. */
  const facts = () => Object.fromEntries(all('dl dt').map((term) => [term.textContent?.trim(), term.nextElementSibling?.textContent?.trim()]))
  /** The data list of the review, one "label: count" line per theme. */
  const coverage = () => all('[data-testid="import-coverage"] li').map((row) => Array.from(row.children).map((part) => part.textContent?.trim()).join(': '))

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

  async function openImport(snapshot: ProjectSnapshot | null = null, language: MockLanguage = 'english') {
    const { flushSync, mount, unmount } = await import('svelte')
    fireMapEvent = (await import('./MapStub.svelte')).fireMapEvent
    // The frame keeps the snapshot current; here the test sets what it would have read.
    if (snapshot) (await import('$lib/project/snapshot')).projectSnapshot.set(snapshot)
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

  const READY = { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } }

  async function chooseLocal(readiness: unknown = READY) {
    await click(all<HTMLButtonElement>('ul button')[0])
    web.reply(web.next('readiness.getStatus'), readiness)
    await flush()
  }

  async function startScan() {
    const folder = target.querySelector<HTMLInputElement>('#import-folder-path')!
    folder.value = FOLDER
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
    expect(sent('plateau.scanFolder')).toEqual([{ path: FOLDER }])
  }

  /** Local folder, scanned, project context answered: the page is on the Select step. */
  async function openLocalSelection(tiles: unknown[] = TILES, snapshot: ProjectSnapshot | null = null, context: unknown = CONTEXT, language: MockLanguage = 'english') {
    await openImport(snapshot, language)
    await chooseLocal()
    await startScan()
    await finishJob('plateau.scanFolder', { tiles })
    await openSingleOutput(target, flush)
    web.reply(web.next('plateau.selectionContext'), context)
    await flush()
  }

  async function startLocalImport(): Promise<string> {
    await clickCell('c00')
    await throughReview(target, flush)
    await click(button('Import Selected Tiles'))
    answerStage(web, 'doc-a', 'Station A.rvt')
    await flush()
    return await startJob('plateau.importTiles')
  }

  // ─── Cancelling ───────────────────────────────────────────────────────────
  describe('cancel', () => {
    it('goes back to the folder options when a scan is cancelled, with no error and no grids from it', async () => {
      await openImport()
      await chooseLocal()
      await startScan()
      const jobId = await startJob('plateau.scanFolder')

      await click(button('Cancel scan'))
      expect(sent('job.cancel')).toEqual([{ jobId }])
      web.event('job.failed', { jobId, cancelled: true, error: 'Cancelled' })
      await flush()

      expect(target.querySelector('#import-folder-path')).not.toBeNull()
      expect(target.querySelector('[role="alert"]')).toBeNull()
      expect(text()).not.toContain('Cancelled')
      expect(text()).not.toContain('Scan failed')
      // A later scan that fails is still reported.
      await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
      const second = await startJob('plateau.scanFolder')
      web.event('job.failed', { jobId: second, error: 'Synthetic host failure' })
      await flush()
      expect(text()).toContain('Synthetic host failure')
    })

    it('says an import was cancelled, not that it failed, and offers it again', async () => {
      await openLocalSelection()
      const jobId = await startLocalImport()

      await click(button('Cancel import'))
      expect(sent('job.cancel')).toEqual([{ jobId }])
      web.event('job.failed', { jobId, cancelled: true, error: 'Cancelled' })
      await flush()

      expect(text()).toContain('Import cancelled')
      expect(text()).not.toContain('Import failed')
      expect(text()).toContain('The import stopped before it finished.')
      expect(target.querySelector('[role="alert"]')).toBeNull()

      await click(button('Retry'))
      answerStage(web, 'doc-a', 'Station A.rvt')
      await flush()
      expect(sent('plateau.importTiles')).toHaveLength(2)
      expect(text()).not.toContain('Import cancelled')
    })

    it('passes on what the host says a cancel left behind', async () => {
      await openLocalSelection()
      const jobId = await startLocalImport()
      const partial = 'Cancelled before completion. Partial output may remain and was not rolled back.'
      web.event('job.failed', { jobId, cancelled: true, error: partial })
      await flush()

      expect(text()).toContain('Import cancelled')
      expect(text()).toContain(partial)
    })

    it('still says an import failed when it failed', async () => {
      await openLocalSelection()
      const jobId = await startLocalImport()
      web.event('job.failed', { jobId, error: 'Synthetic host failure' })
      await flush()

      expect(text()).toContain('Import failed')
      expect(text()).not.toContain('Import cancelled')
    })
  })

  // ─── What the selected tiles hold ─────────────────────────────────────────
  describe('data in the selected tiles', () => {
    it('counts the selected tiles with files of each theme, as the scan named them', async () => {
      await openLocalSelection()
      expect(coverage()).toEqual([])

      await clickCell('c00')
      await clickCell('c01')
      expect(coverage()).toEqual(['Buildings: 2 of 2 tiles', 'Transportation: 2 of 2 tiles', 'Relief (DEM): 1 of 2 tiles'])
      expect(text()).toContain('Counted from file and folder names, including coarser files that cover a tile. A file can still hold no objects.')
      expect(text()).not.toContain('do not say what they hold')

      await clickCell('c10')
      expect(coverage()).toEqual(['Buildings: 2 of 3 tiles', 'Transportation: 2 of 3 tiles', 'Land use: 1 of 3 tiles', 'Relief (DEM): 1 of 3 tiles'])
      expect(text()).toContain('Some selected tiles have files whose names do not say what they hold, so this list may be incomplete.')
    })

    it('warns before a ground import that no selected tile has DEM files, only when the names prove it', async () => {
      await openLocalSelection()
      await clickCell('c00')
      await click(button(/^Ground \/ terrain/))
      const warning = 'None of the selected tiles has DEM (relief) files. A ground import builds from them, so pick tiles that include them.'
      expect(text()).toContain(warning)

      // c01 brings DEM.
      await clickCell('c01')
      expect(text()).not.toContain(warning)

      // c10 has a file the names leave open: no proof either way.
      await clickCell('c00')
      await clickCell('c01')
      await clickCell('c10')
      expect(text()).not.toContain(warning)
    })

    it('warns when no selected tile has files of the data a solids import reads', async () => {
      const tiles = [cell('c00', 139.75, 35.675, ['dem']), cell('c01', 139.75, 35.675 + 1 / 120, ['bldg'])]
      await openLocalSelection(tiles)
      await clickCell('c00')
      const warning = 'None of the selected tiles has files of the data this import reads, so it would find nothing to build.'
      expect(text()).toContain(warning)

      await clickCell('c01')
      expect(text()).not.toContain(warning)
    })

    it('says nothing about the data when the scan named none', async () => {
      await openLocalSelection(UNNAMED_TILES)
      await clickCell('c00')
      await click(button(/^Ground \/ terrain/))

      expect(target.querySelector('[data-testid="import-coverage"]')).toBeNull()
      expect(text()).not.toContain('None of the selected tiles')
    })
  })

  // ─── Where the context is placed ──────────────────────────────────────────
  describe('project coordinates', () => {
    const snapshot = (crsEpsg: number | null, documentId = 'doc-a'): ProjectSnapshot => ({ state: 'active', documentId, revision: 3, crsEpsg })

    it('names the project coordinate system beside the project', async () => {
      await openLocalSelection(TILES, snapshot(6677))

      expect(facts().Coordinates).toBe('JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)')
      expect(text()).not.toContain('No coordinate system')
    })

    it('names no system of another project', async () => {
      await openLocalSelection(TILES, snapshot(6677, 'doc-b'))

      expect(facts().Coordinates).toBeUndefined()
    })

    // What readiness.getStatus answers for a project with geo metadata but no CRS: ProjectHealthChecker reports
    // missing-crs as an error and ExportReadinessChecker always marks a project without a CRS as blocked.
    const missingCrsReadiness = (findings = [{ code: 'missing-crs', severity: 'error', message: 'CRS reference is missing from GeoProjectInfo.' }]) => ({
      status: 'Blocking Issues Found',
      statusMessage: 'Canonical georeference data is incomplete or invalid. Fix the blocking items below before relying on later mesh, import, or export modules.',
      findings,
      exportReadiness: {
        status: 'blocked',
        statusTitle: 'Blocked',
        statusMessage: 'Downstream modules are blocked until the missing or invalid canonical geo data is fixed.',
        items: [{ title: 'Canonical CRS reference', isSatisfied: false, detail: 'Run Georeference Setup and save a CRS reference first.', statusText: 'Needs Attention' }]
      }
    })

    it('links to Coordinates while readiness blocks a project with no coordinate system, and keeps the import closed', async () => {
      await openImport(snapshot(null))
      await chooseLocal(missingCrsReadiness())

      expect(text()).toContain('No coordinate system')
      expect(text()).toContain('PLATEAU context is placed from the project coordinate system. Set it up in Coordinates first.')
      // One banner: the CRS one stands in for the generic blocked notice.
      expect(hasButton('Go to problem')).toBe(false)
      // Readiness still gates the import: no folder to scan, nothing sent.
      expect(target.querySelector('#import-folder-path')).toBeNull()
      expect(sent('plateau.scanFolder')).toEqual([])

      await click(button('Open Coordinates'))
      expect(window.location.hash).toBe('#/georeference')
    })

    it('links to Coordinates when the project has no metadata at all', async () => {
      await openImport(snapshot(null))
      await chooseLocal(missingCrsReadiness([{ code: 'missing-info', severity: 'error', message: 'Shared geo metadata is missing. Run Georeference Setup before relying on downstream mesh, import, or export workflows.' }]))

      expect(text()).toContain('No coordinate system')
      expect(hasButton('Go to problem')).toBe(false)
      expect(target.querySelector('#import-folder-path')).toBeNull()
      await click(button('Open Coordinates'))
      expect(window.location.hash).toBe('#/georeference')
    })

    it('keeps the generic blocked notice when the project has a coordinate system', async () => {
      await openImport(snapshot(6677))
      await chooseLocal(missingCrsReadiness([{ code: 'missing-origin', severity: 'error', message: 'Canonical origin is missing from GeoProjectInfo.' }]))

      expect(hasButton('Go to problem')).toBe(true)
      expect(text()).not.toContain('No coordinate system')
      expect(target.querySelector('#import-folder-path')).toBeNull()
    })

    it('still links to Coordinates beside the options when readiness gates nothing', async () => {
      await openImport(snapshot(null))
      await chooseLocal()

      expect(text()).toContain('No coordinate system')
      expect(target.querySelector('#import-folder-path')).not.toBeNull()
      await click(button('Open Coordinates'))
      expect(window.location.hash).toBe('#/georeference')
    })

    it('offers Coordinates where the radius cannot be used for want of a location', async () => {
      await openLocalSelection(TILES, snapshot(null), { ...CONTEXT, latitude: null, longitude: null })

      expect(facts().Coordinates).toBe('Not set')
      expect(button('Select within 250 m').disabled).toBe(true)
      await click(button('Open Coordinates'))
      expect(window.location.hash).toBe('#/georeference')
    })

    it('offers no Coordinates link while the location is known', async () => {
      await openLocalSelection(TILES, snapshot(6677))

      expect(hasButton('Open Coordinates')).toBe(false)
    })
  })

  describe('in Japanese', () => {
    it('names the data and the coordinates from the host table', async () => {
      await openLocalSelection(TILES, { state: 'active', documentId: 'doc-a', revision: 3, crsEpsg: null }, { ...CONTEXT, latitude: null, longitude: null }, 'japanese')
      await clickCell('c01')

      expect(coverage()[0]).toMatch(/^建築物: /)
      expect(hasButton('座標を開く')).toBe(true)
    })
  })
})
