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

import { hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import type { RpcEnvelope } from '$lib/bridge/rpc'
import type { MapCall } from './MapStub.svelte'

// Synthetic catalogue, resources, folders and grids. Nothing here names a delivered dataset.
const AREA = {
  code: '99101',
  displayLabel: 'Synthetic City (99101)',
  codeLabel: '99101',
  englishName: 'Synthetic',
  searchTokens: 'synthetic 99101',
  years: ['2024', '2023'],
  latestYear: '2023',
  slugByYear: { '2024': 'plateau-99101-synthetic-2024', '2023': 'plateau-99101-synthetic-2023' }
}
const resource = (id: string, fileName: string, defaultSelected: boolean) => ({
  id,
  fileName,
  defaultSelected,
  featureKey: id,
  featureLabel: `Feature ${id}`,
  lod: '',
  sizeBytes: 104_857_600,
  url: `https://synthetic.invalid/${fileName}`
})
const BLDG_2023 = resource('r1', '99101_2023_bldg.zip', true)
const TRAN_2023 = resource('r2', '99101_2023_tran.zip', false)
const BLDG_2024 = resource('n1', '99101_2024_bldg.zip', true)
const RESOURCES_2023 = [BLDG_2023, TRAN_2023]
const RESOURCES_2024 = [BLDG_2024]
const MESHES = [
  { meshId: '53394611', themes: ['bldg'], fileCount: 1, compressedBytes: 1_048_576 },
  { meshId: '53394612', themes: ['bldg'], fileCount: 1, compressedBytes: 1_048_576 }
]
const inspection = { existingUrls: [], meshes: MESHES, archiveStamp: 'stamp-synthetic-1' }
const PARTIAL = 'C:\\Synthetic\\cache\\partial\\99101-2023'
const WHOLE = 'C:\\Synthetic\\cache\\99101-2023'
const FOLDER_A = 'C:\\Synthetic\\manual-a'
const FOLDER_B = 'C:\\Synthetic\\manual-b'
const tile = (id: string) => ({
  id,
  label: id,
  featureCount: 1,
  lod: '1',
  fileSize: 1,
  geometry: { type: 'Polygon', coordinates: [[[139, 35], [139.01, 35], [139.01, 35.01], [139, 35]]] }
})

const EN = {
  check: 'Check grid coverage',
  whole: /^Download \d+ selected · /,
  grids: /^Download selected grids/,
  scan: 'Scan Folder',
  browse: 'Browse...',
  back: 'Back',
  change: 'Change',
  exists: 'Already downloaded',
  redownload: 'Re-download',
  loading: 'Loading dataset files…',
  home: 'Select a source to begin importing context data into your Revit project.'
}

describe('local PLATEAU folder and download guards', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let nextJob: number
  // The stub the page mounted: modules are reset for every test, so it is read after the import.
  let mapCalls: MapCall[]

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

  const text = () => target.textContent ?? ''
  const all = <T extends HTMLElement>(selector: string) => Array.from(target.querySelectorAll<T>(selector))
  const label = (element: HTMLElement) => element.textContent?.trim() ?? ''
  const matches = (wanted: string | RegExp) => (b: HTMLElement) => (typeof wanted === 'string' ? label(b) === wanted : wanted.test(label(b)))
  const button = (wanted: string | RegExp) => {
    const found = all<HTMLButtonElement>('button').find(matches(wanted))
    if (!found) throw new Error(`no button ${wanted}; have: ${all('button').map(label).join(' | ')}`)
    return found
  }
  const hasButton = (wanted: string | RegExp) => all('button').some(matches(wanted))
  const click = async (element: HTMLElement) => {
    element.click()
    await flush()
  }
  const checkbox = (startsWith: string) => {
    const found = all<HTMLLabelElement>('label').find((l) => label(l).startsWith(startsWith))?.querySelector<HTMLInputElement>('input[type="checkbox"]')
    if (!found) throw new Error(`no checkbox ${startsWith}; have: ${all('label').map(label).join(' | ')}`)
    return found
  }
  const type = async (element: HTMLInputElement, value: string) => {
    element.value = value
    element.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  const folderField = () => target.querySelector<HTMLInputElement>('#import-folder-path')!
  const chooseYear = async (value: string) => {
    const year = target.querySelector<HTMLSelectElement>('#ckan-year')!
    year.value = value
    year.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const reply = async (request: RpcEnvelope, payload: unknown) => {
    web.reply(request, payload)
    await flush()
  }
  /** The grids the map shows now, from the last overlay the page drew. */
  const shownTiles = () => {
    const call = mapCalls.filter((entry) => entry.method === 'showFeatureSelectionOverlay').at(-1)
    return call ? (JSON.parse(call.args[0] as string).features as { properties: { tileId: string } }[]).map((feature) => feature.properties.tileId) : []
  }
  /** The folder the Select step says its grids were read from. */
  const shownFolder = () => target.querySelector<HTMLElement>('dd.font-mono')?.getAttribute('title')
  const onSelect = () => target.querySelector('dd.font-mono') !== null
  const onHome = () => text().includes(EN.home)

  async function startJob(method: string): Promise<string> {
    const jobId = `job-${nextJob++}`
    web.reply(web.next(method), { jobId })
    await flush()
    return jobId
  }
  async function complete(jobId: string, result: unknown) {
    web.event('job.completed', { jobId, result })
    await flush()
    await flush()
  }

  /** The Local step with the catalogue loaded and no area chosen. */
  async function openLocal() {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: ImportRoute } = await import('../ImportRoute.svelte')
    mapCalls = (await import('./MapStub.svelte')).mapCalls
    mapCalls.length = 0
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
    web.reply(web.next('localization.getAll'), hostStrings('english'))
    web.reply(web.next('georeference.getCurrentState'), { documentId: 'doc-a', documentTitle: 'Station A.rvt' })
    await flush()
    await click(all<HTMLButtonElement>('ul button')[0])
    await reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await click(all<HTMLButtonElement>('button').find((b) => /PLATEAU/.test(label(b)))!)
    const jobId = await startJob('plateau.ckanCatalog')
    await complete(jobId, { areas: [AREA] })
  }

  /** The 2023 dataset listed, its building ZIP ticked. */
  async function openResources() {
    await openLocal()
    await click(button(/Synthetic City \(99101\)/))
    await reply(web.next('plateau.ckanResources'), { resources: RESOURCES_2023 })
  }

  /** A grid download of one grid, started and known to the host. */
  async function startGridDownload(): Promise<string> {
    await click(button(EN.check))
    await reply(web.next('plateau.ckanDownloadCheck'), inspection)
    await click(checkbox('53394611'))
    await click(button(EN.grids))
    return startJob('plateau.ckanDownload')
  }

  /** A whole-file download with nothing on disk yet, started and known to the host. */
  async function startWholeDownload(): Promise<string> {
    await click(button(EN.whole))
    await reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [] })
    return startJob('plateau.ckanDownload')
  }

  // ─── The file list belongs to the area and year it was asked for ──────────
  describe('dataset files', () => {
    it('keeps the files of the year chosen last when the earlier year answers last', async () => {
      await openLocal()
      await click(button(/Synthetic City \(99101\)/))
      const older = web.next('plateau.ckanResources')
      expect(older.payload).toEqual({ slug: 'plateau-99101-synthetic-2023' })

      await chooseYear('2024')
      const newer = web.posted.filter((message) => message.method === 'plateau.ckanResources').at(-1)!
      expect(newer.payload).toEqual({ slug: 'plateau-99101-synthetic-2024' })

      await reply(newer, { resources: RESOURCES_2024 })
      await reply(older, { resources: RESOURCES_2023 })

      expect(all('label').map(label).some((l) => l.startsWith('Feature n1'))).toBe(true)
      expect(all('label').map(label).some((l) => l.startsWith('Feature r1'))).toBe(false)

      // The look and both downloads name the 2024 file for the year 2024.
      await click(button(EN.check))
      expect(sent('plateau.ckanDownloadCheck').at(-1)).toMatchObject({ year: '2024', resourceUrls: [BLDG_2024.url], inspectMeshes: true })
      await reply(web.next('plateau.ckanDownloadCheck'), inspection)
      await click(checkbox('53394611'))
      await click(button(EN.grids))
      expect(sent('plateau.ckanDownload')).toEqual([expect.objectContaining({ year: '2024', resourceUrls: [BLDG_2024.url], meshIds: ['53394611'] })])
    })

    it('sends the whole download for the year chosen last when the earlier year answers last', async () => {
      await openLocal()
      await click(button(/Synthetic City \(99101\)/))
      const older = web.next('plateau.ckanResources')
      await chooseYear('2024')
      const newer = web.posted.filter((message) => message.method === 'plateau.ckanResources').at(-1)!
      await reply(newer, { resources: RESOURCES_2024 })
      await reply(older, { resources: RESOURCES_2023 })

      await click(button(EN.whole))
      expect(sent('plateau.ckanDownloadCheck')).toEqual([{ code: '99101', year: '2024', areaName: 'Synthetic', destinationFolder: '', resourceUrls: [BLDG_2024.url] }])
      await reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [] })
      expect(sent('plateau.ckanDownload')).toEqual([{ code: '99101', year: '2024', resourceUrls: [BLDG_2024.url], destinationFolder: '', areaName: 'Synthetic', force: false }])
    })

    it('still waits for the new year while the earlier year has answered', async () => {
      await openLocal()
      await click(button(/Synthetic City \(99101\)/))
      const older = web.next('plateau.ckanResources')
      await chooseYear('2024')

      await reply(older, { resources: RESOURCES_2023 })
      expect(text()).toContain(EN.loading)
      expect(all('label').map(label).some((l) => l.startsWith('Feature r1'))).toBe(false)
    })

    it('drops a file list that arrives after the area was given up', async () => {
      await openLocal()
      await click(button(/Synthetic City \(99101\)/))
      const pending = web.next('plateau.ckanResources')

      await click(button(EN.change))
      await reply(pending, { resources: RESOURCES_2023 })
      expect(hasButton(/Synthetic City \(99101\)/)).toBe(true)

      // Chosen again: the list shown is the one asked for now.
      await click(button(/Synthetic City \(99101\)/))
      expect(text()).toContain(EN.loading)
      await reply(web.next('plateau.ckanResources'), { resources: RESOURCES_2024 })
      expect(all('label').map(label).some((l) => l.startsWith('Feature n1'))).toBe(true)
    })
  })

  // ─── The whole-file download belongs to the selection it was started for ──
  describe('whole download', () => {
    it('asks once however often the button is pressed', async () => {
      await openResources()
      button(EN.whole).click()
      button(EN.whole).click()
      await flush()
      expect(sent('plateau.ckanDownloadCheck')).toHaveLength(1)
      await reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [] })
      expect(sent('plateau.ckanDownload')).toHaveLength(1)
    })

    it('neither asks about nor downloads another selection when its check answers late', async () => {
      await openResources()
      await click(button(EN.whole))
      const pending = web.next('plateau.ckanDownloadCheck')

      await click(checkbox('Feature r2'))
      await reply(pending, { existingUrls: [BLDG_2023.url] })

      expect(text()).not.toContain(EN.exists)
      expect(hasButton(EN.redownload)).toBe(false)
      expect(sent('plateau.ckanDownload')).toEqual([])
      expect(button(EN.whole).disabled).toBe(false)
    })

    it('does not start a download when the check answers after the year changed', async () => {
      await openResources()
      await click(button(EN.whole))
      const pending = web.next('plateau.ckanDownloadCheck')

      await chooseYear('2024')
      await reply(web.next('plateau.ckanResources'), { resources: RESOURCES_2024 })
      await reply(pending, { existingUrls: [] })

      expect(sent('plateau.ckanDownload')).toEqual([])
    })

    it('downloads what the confirmation asked about', async () => {
      await openResources()
      await click(button(EN.whole))
      await reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [BLDG_2023.url] })
      expect(text()).toContain(EN.exists)

      await click(button(EN.redownload))
      expect(sent('plateau.ckanDownload')).toEqual([{ code: '99101', year: '2023', resourceUrls: [BLDG_2023.url], destinationFolder: '', areaName: 'Synthetic', force: true }])
    })

    it('withdraws the confirmation when the project changes', async () => {
      await openResources()
      await click(button(EN.whole))
      await reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [BLDG_2023.url] })
      expect(text()).toContain(EN.exists)

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(text()).not.toContain(EN.exists)
      expect(sent('plateau.ckanDownload')).toEqual([])
    })

    it('cancels when the ticked files change and never scans the old download', async () => {
      await openResources()
      const jobId = await startWholeDownload()

      await click(checkbox('Feature r2'))
      expect(sent('job.cancel')).toEqual([{ jobId }])
      expect(button(EN.whole).disabled).toBe(false)

      // The host finished before it saw the cancel.
      await complete(jobId, { folderPath: WHOLE, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(folderField().value).toBe('')
    })

    it('cancels when the project changes and never scans its folder', async () => {
      await openResources()
      const jobId = await startWholeDownload()

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(sent('job.cancel')).toEqual([{ jobId }])

      await complete(jobId, { folderPath: WHOLE, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(folderField().value).toBe('')
    })
  })

  // ─── Back and close end what the page started ─────────────────────────────
  describe('leaving', () => {
    it('Back during a grid download cancels it and stays on the source list when the result arrives', async () => {
      await openResources()
      const jobId = await startGridDownload()

      await click(button(EN.back))
      expect(onHome()).toBe(true)
      expect(sent('job.cancel')).toEqual([{ jobId }])

      await complete(jobId, { folderPath: PARTIAL, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(onHome()).toBe(true)
      expect(onSelect()).toBe(false)
    })

    it('Back during a whole download cancels it and stays on the source list when the result arrives', async () => {
      await openResources()
      const jobId = await startWholeDownload()

      await click(button(EN.back))
      expect(onHome()).toBe(true)
      expect(sent('job.cancel')).toEqual([{ jobId }])

      await complete(jobId, { folderPath: WHOLE, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(onHome()).toBe(true)
    })

    it('Back while the whole download asks what is on disk starts nothing afterwards', async () => {
      await openResources()
      await click(button(EN.whole))
      const pending = web.next('plateau.ckanDownloadCheck')

      await click(button(EN.back))
      await reply(pending, { existingUrls: [] })
      expect(sent('plateau.ckanDownload')).toEqual([])
      expect(onHome()).toBe(true)
    })

    it('Back during a scan cancels it and does not open its result', async () => {
      await openLocal()
      await type(folderField(), FOLDER_A)
      await click(button(EN.scan))
      const jobId = await startJob('plateau.scanFolder')

      await click(button(EN.back))
      expect(sent('job.cancel')).toEqual([{ jobId }])
      expect(hasButton(EN.scan)).toBe(true)

      await complete(jobId, { tiles: [tile('53394544')] })
      expect(onSelect()).toBe(false)
      expect(hasButton(EN.scan)).toBe(true)
    })

    it('closing the page during a grid download cancels it and scans nothing', async () => {
      await openResources()
      const jobId = await startGridDownload()

      cleanup?.()
      cleanup = undefined
      expect(sent('job.cancel')).toEqual([{ jobId }])
      await complete(jobId, { folderPath: PARTIAL, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([])
    })

    it('closing the page during a whole download cancels it and scans nothing', async () => {
      await openResources()
      const jobId = await startWholeDownload()

      cleanup?.()
      cleanup = undefined
      expect(sent('job.cancel')).toEqual([{ jobId }])
      await complete(jobId, { folderPath: WHOLE, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([])
    })
  })

  // ─── One scan owns the grids on screen ────────────────────────────────────
  describe('scan', () => {
    it('offers no manual scan while a grid download runs', async () => {
      await openResources()
      await type(folderField(), FOLDER_A)
      expect(button(EN.scan).disabled).toBe(false)
      const jobId = await startGridDownload()

      expect(button(EN.scan).disabled).toBe(true)
      await click(button(EN.scan))
      expect(sent('plateau.scanFolder')).toEqual([])

      // The download's own scan is the only one, and its grids are shown with its folder.
      await complete(jobId, { folderPath: PARTIAL, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([{ path: PARTIAL }])
      const scan = await startJob('plateau.scanFolder')
      await complete(scan, { tiles: [tile('53394611')] })
      expect(shownTiles()).toEqual(['53394611'])
      expect(shownFolder()).toBe(PARTIAL)
    })

    it('offers no manual scan while a whole download runs', async () => {
      await openResources()
      await type(folderField(), FOLDER_A)
      await startWholeDownload()

      expect(button(EN.scan).disabled).toBe(true)
      await click(button(EN.scan))
      expect(sent('plateau.scanFolder')).toEqual([])
    })

    it('a manual scan takes over from a whole download that is still asking what is on disk', async () => {
      await openResources()
      await type(folderField(), FOLDER_A)
      await click(button(EN.whole))
      const pending = web.next('plateau.ckanDownloadCheck')

      await click(button(EN.scan))
      expect(sent('plateau.scanFolder')).toEqual([{ path: FOLDER_A }])
      await reply(pending, { existingUrls: [] })
      expect(sent('plateau.ckanDownload')).toEqual([])
    })

    it('shows the grids of the scan started last with its folder, whichever answers last', async () => {
      await openLocal()
      await type(folderField(), FOLDER_A)
      await click(button(EN.scan))
      const first = await startJob('plateau.scanFolder')
      await click(button(EN.back))

      await type(folderField(), FOLDER_B)
      await click(button(EN.scan))
      expect(sent('plateau.scanFolder')).toEqual([{ path: FOLDER_A }, { path: FOLDER_B }])
      const second = await startJob('plateau.scanFolder')

      await complete(second, { tiles: [tile('53394536')] })
      expect(shownTiles()).toEqual(['53394536'])
      expect(shownFolder()).toBe(FOLDER_B)

      // The first scan answers although it was cancelled.
      await complete(first, { tiles: [tile('53394544')] })
      expect(shownTiles()).toEqual(['53394536'])
      expect(shownFolder()).toBe(FOLDER_B)
    })

    it('keeps the scan started last running when an earlier one fails late', async () => {
      await openLocal()
      await type(folderField(), FOLDER_A)
      await click(button(EN.scan))
      const first = await startJob('plateau.scanFolder')
      await click(button(EN.back))
      await type(folderField(), FOLDER_B)
      await click(button(EN.scan))
      const second = await startJob('plateau.scanFolder')

      web.event('job.failed', { jobId: first, cancelled: true, error: 'Cancelled' })
      await flush()
      expect(text()).toContain('Scanning folder...')
      expect(target.querySelector('[role="alert"]')).toBeNull()

      await complete(second, { tiles: [tile('53394536')] })
      expect(shownFolder()).toBe(FOLDER_B)
    })

    it('keeps the scanned folder when a folder picked earlier answers after the scan', async () => {
      await openLocal()
      await type(folderField(), FOLDER_A)
      await click(button(EN.browse))
      const picker = web.next('dialog.openFolder')

      await click(button(EN.scan))
      const scan = await startJob('plateau.scanFolder')
      await complete(scan, { tiles: [tile('53394536')] })
      expect(shownFolder()).toBe(FOLDER_A)

      await reply(picker, { path: FOLDER_B })
      expect(shownFolder()).toBe(FOLDER_A)
    })

    it('does not take a folder picked before Back', async () => {
      await openLocal()
      await click(button(EN.browse))
      const picker = web.next('dialog.openFolder')
      await click(button(EN.back))
      await click(all<HTMLButtonElement>('ul button')[0])
      await reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })

      await reply(picker, { path: FOLDER_B })
      expect(folderField().value).toBe('')
    })

    it('does not move the save folder under a running grid download', async () => {
      await openResources()
      await click(button('Change…'))
      const picker = web.next('dialog.openFolder')
      const jobId = await startGridDownload()

      await reply(picker, { path: 'D:\\Synthetic\\elsewhere' })
      expect(sent('job.cancel')).toEqual([])
      expect(localStorage.getItem('import.ckanDownloadFolder')).toBeNull()
      expect(text()).toContain('Downloading selected grids…')

      await complete(jobId, { folderPath: PARTIAL, filesExtracted: 1, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([{ path: PARTIAL }])
    })
  })
})
