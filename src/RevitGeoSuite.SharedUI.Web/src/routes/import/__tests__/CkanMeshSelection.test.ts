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

import { parseUiLocalizer, type MockLanguage } from '$lib/bridge/mock/strings'
import { hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'
import { MAX_MESH_ENTRIES, MAX_MESH_ROWS, filterMeshes, parseMeshInspection, singleZipResource } from '../steps/ckanMeshes'

// Synthetic catalogue, resources and ZIP contents. Nothing here names a delivered dataset.
const AREA = {
  code: '99101',
  displayLabel: 'Synthetic City (99101)',
  codeLabel: '99101',
  englishName: 'Synthetic',
  searchTokens: 'synthetic 99101',
  years: ['2024', '2023'],
  latestYear: '2024',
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
const BLDG = resource('r1', '99101_synthetic_bldg.zip', true)
const TRAN = resource('r2', '99101_synthetic_tran.ZIP', false)
const OTHER = resource('r3', '99101_synthetic_all.7z', false)
const RESOURCES = [BLDG, TRAN, OTHER]

// A six-digit parent beside two of its eight-digit children: three separate entries.
const MESHES = [
  { meshId: '53394611', themes: ['bldg'], fileCount: 1, compressedBytes: 1_048_576 },
  { meshId: '533946', themes: ['dem'], fileCount: 2, compressedBytes: 2048 },
  { meshId: '53394612', themes: ['bldg', 'tran'], fileCount: 3, compressedBytes: 3_145_728 }
]
const STAMP = 'stamp-synthetic-1'
const inspection = (meshes: unknown = MESHES, archiveStamp: unknown = STAMP) => ({ existingUrls: [], meshes, archiveStamp })
const CHECK_REQUEST = { code: '99101', year: '2024', areaName: 'Synthetic', destinationFolder: '', resourceUrls: [BLDG.url], inspectMeshes: true }

const EN = {
  check: 'Check grid coverage',
  needOneZip: 'Select exactly one ZIP file to check which grids it contains.',
  whole: /^Download \d+ selected · /,
  grids: /^Download selected grids/,
  contents: 'ZIP contents: 99101_synthetic_bldg.zip',
  cancel: 'Cancel'
}

describe('CKAN grid coverage', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let nextJob: number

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
  const button = (wanted: string | RegExp) => {
    const found = all<HTMLButtonElement>('button').find((b) => (typeof wanted === 'string' ? label(b) === wanted : wanted.test(label(b))))
    if (!found) throw new Error(`no button ${wanted}; have: ${all('button').map(label).join(' | ')}`)
    return found
  }
  const hasButton = (wanted: string | RegExp) => all('button').some((b) => (typeof wanted === 'string' ? label(b) === wanted : wanted.test(label(b))))
  const click = async (element: HTMLElement) => {
    element.click()
    await flush()
  }
  const checkbox = (startsWith: string) => {
    const found = all<HTMLLabelElement>('label').find((l) => label(l).startsWith(startsWith))?.querySelector<HTMLInputElement>('input[type="checkbox"]')
    if (!found) throw new Error(`no checkbox ${startsWith}; have: ${all('label').map(label).join(' | ')}`)
    return found
  }
  const meshRows = () => all<HTMLLabelElement>('[data-mesh-list] label').map(label)
  const search = () => target.querySelector<HTMLInputElement>('[data-mesh-search]')!
  const type = async (element: HTMLInputElement, value: string) => {
    element.value = value
    element.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const describedBy = (element: HTMLElement) => document.getElementById(element.getAttribute('aria-describedby') ?? '')?.textContent?.trim()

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

  /** The Local step with one area chosen and its resources listed; the building ZIP is ticked. */
  async function openResources(language: MockLanguage = 'english', resources: unknown[] = RESOURCES) {
    const { flushSync, mount, unmount } = await import('svelte')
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
    await click(all<HTMLButtonElement>('ul button')[0])
    web.reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await flush()
    await click(all<HTMLButtonElement>('button').find((b) => /PLATEAU/.test(label(b)))!)
    await finishJob('plateau.ckanCatalog', { areas: [AREA] })
    await click(button(/Synthetic City \(99101\)/))
    expect(sent('plateau.ckanResources')).toEqual([{ slug: 'plateau-99101-synthetic-2024' }])
    web.reply(web.next('plateau.ckanResources'), { resources })
    await flush()
  }

  async function check(reply: unknown = inspection()) {
    await click(button(EN.check))
    web.reply(web.next('plateau.ckanDownloadCheck'), reply)
    await flush()
  }

  // ─── When the check is offered ────────────────────────────────────────────
  describe('offer', () => {
    it('is enabled for exactly one ticked ZIP and posts nothing until pressed', async () => {
      await openResources()

      expect(button(EN.check).disabled).toBe(false)
      expect(describedBy(button(EN.check))).toBe('Reads only the list of files in the ZIP. Nothing is downloaded.')
      expect(sent('plateau.ckanDownloadCheck')).toEqual([])

      // Two ZIPs.
      await click(checkbox('Feature r2'))
      expect(button(EN.check).disabled).toBe(true)
      expect(describedBy(button(EN.check))).toBe(EN.needOneZip)
      // None.
      await click(checkbox('Feature r2'))
      await click(checkbox('Feature r1'))
      expect(button(EN.check).disabled).toBe(true)
      // One file that is not a ZIP.
      await click(checkbox('Feature r3'))
      expect(button(EN.check).disabled).toBe(true)
      expect(describedBy(button(EN.check))).toBe(EN.needOneZip)
      // One ZIP with an upper-case extension.
      await click(checkbox('Feature r3'))
      await click(checkbox('Feature r2'))
      expect(button(EN.check).disabled).toBe(false)

      expect(sent('plateau.ckanDownloadCheck')).toEqual([])
      expect(sent('plateau.ckanDownload')).toEqual([])
    })

    it('leaves the whole-file download as it was: its own check, then the job, with no subset fields', async () => {
      await openResources()

      await click(button(EN.whole))
      expect(sent('plateau.ckanDownloadCheck')).toEqual([{ code: '99101', year: '2024', areaName: 'Synthetic', destinationFolder: '', resourceUrls: [BLDG.url] }])
      // The grid check waits while the whole download asks what is already on disk.
      expect(button(EN.check).disabled).toBe(true)
      web.reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [] })
      await flush()
      expect(sent('plateau.ckanDownload')).toEqual([{ code: '99101', year: '2024', resourceUrls: [BLDG.url], destinationFolder: '', areaName: 'Synthetic', force: false }])

      // And while the whole download runs.
      await startJob('plateau.ckanDownload')
      expect(button(EN.check).disabled).toBe(true)
    })
  })

  // ─── Inspecting ───────────────────────────────────────────────────────────
  describe('inspection', () => {
    it('asks for the one ZIP, downloads nothing, and lists what the ZIP holds', async () => {
      await openResources()
      await click(button(EN.check))

      expect(sent('plateau.ckanDownloadCheck')).toEqual([CHECK_REQUEST])
      expect(text()).toContain('Reading the ZIP file list…')
      // One thing at a time: no second check, no whole download while this one is out.
      expect(hasButton(EN.check)).toBe(false)
      expect(button(EN.whole).disabled).toBe(true)

      web.reply(web.next('plateau.ckanDownloadCheck'), inspection())
      await flush()

      expect(text()).toContain(EN.contents)
      expect(text()).toContain('Listed from the files inside this ZIP. It does not show that the area is complete.')
      // Parent and children are separate entries, in code order.
      expect(meshRows()).toEqual([
        '533946 dem · 2 file(s) · 2 KB compressed',
        '53394611 bldg · 1 file(s) · 1.0 MB compressed',
        '53394612 bldg, tran · 3 file(s) · 3.0 MB compressed'
      ])
      expect(all<HTMLInputElement>('[data-mesh-list] input').every((box) => !box.checked)).toBe(true)
      expect(target.querySelector('[data-mesh-list]')?.getAttribute('role')).toBe('group')
      expect(target.querySelector('[data-mesh-list]')?.getAttribute('aria-label')).toBe('Grids in this ZIP')
      expect(text()).toContain('Grid downloads are partial. They go to their own folder and do not replace existing geometry.')
      expect(text()).toContain('Sizes are the compressed files only, without ZIP lookups or transfer overhead.')
      expect(button(EN.grids).disabled).toBe(true)
      expect(button(EN.whole).disabled).toBe(false)
      // Looking is not downloading.
      expect(sent('plateau.ckanDownload')).toEqual([])
      expect(sent('plateau.scanFolder')).toEqual([])
    })

    it('sends the chosen folder with the check', async () => {
      localStorage.setItem('import.ckanDownloadFolder', 'D:\\Synthetic\\downloads')
      await openResources()
      await click(button(EN.check))
      expect(sent('plateau.ckanDownloadCheck')).toEqual([{ ...CHECK_REQUEST, destinationFolder: 'D:\\Synthetic\\downloads' }])
    })

    it('searches by code or theme and keeps what is ticked while it is filtered away', async () => {
      await openResources()
      await check()

      expect(search().getAttribute('aria-label')).toBe('Search grid codes')
      await click(checkbox('533946 dem'))
      await type(search(), '5339461')
      expect(meshRows().map((row) => row.slice(0, 8))).toEqual(['53394611', '53394612'])
      expect(text()).toContain('2 of 3 grids')
      await type(search(), 'tran')
      expect(meshRows().map((row) => row.slice(0, 8))).toEqual(['53394612'])
      await type(search(), 'zzz')
      expect(meshRows()).toEqual([])
      expect(text()).toContain('No matching grids')
      expect(label(button(EN.grids))).toBe('Download selected grids (1) · 2 KB compressed')
      await type(search(), '')
      expect(checkbox('533946 dem').checked).toBe(true)
    })

    it('draws a bounded number of rows however many grids the ZIP lists', async () => {
      const many = Array.from({ length: MAX_MESH_ROWS + 150 }, (_, i) => ({ meshId: String(53390000 + i), themes: ['bldg'], fileCount: 1, compressedBytes: 1024 }))
      await openResources()
      await check(inspection(many))

      expect(meshRows()).toHaveLength(MAX_MESH_ROWS)
      expect(text()).toContain(`Showing the first ${MAX_MESH_ROWS} of ${many.length} grids. Search to narrow the list.`)
      // The last grid is reachable by searching.
      await type(search(), String(53390000 + many.length - 1))
      expect(meshRows()).toHaveLength(1)
    })

    it('says so when the ZIP holds no supported grid, and offers no grid download', async () => {
      await openResources()
      await check(inspection([]))

      expect(text()).toContain('This ZIP has no supported CityGML grids.')
      expect(hasButton(EN.grids)).toBe(false)
      expect(button(EN.whole).disabled).toBe(false)
    })
  })

  // ─── When the lookup does not succeed ─────────────────────────────────────
  describe('failed lookup', () => {
    const refused = async (reply: unknown, reason: string) => {
      await openResources()
      await check(reply)
      expect(text()).toContain('Grid coverage could not be read')
      expect(text()).toContain(reason)
      expect(text()).toContain('The whole-file download above is still available.')
      expect(target.querySelector('[data-mesh-list]')).toBeNull()
      expect(hasButton(EN.grids)).toBe(false)
      // Nothing is downloaded in its place; both actions stay with the user.
      expect(sent('plateau.ckanDownload')).toEqual([])
      expect(button(EN.whole).disabled).toBe(false)
      expect(button(EN.check).disabled).toBe(false)
    }

    it('shows the host reason, such as no range support, and never downloads the whole file instead', async () => {
      await openResources()
      await click(button(EN.check))
      web.fail(web.next('plateau.ckanDownloadCheck'), 'RANGE_UNSUPPORTED', 'The server does not support range requests.')
      await flush()

      expect(text()).toContain('Grid coverage could not be read')
      expect(text()).toContain('The server does not support range requests.')
      expect(text()).toContain('The whole-file download above is still available.')
      expect(sent('plateau.ckanDownload')).toEqual([])
      expect(button(EN.whole).disabled).toBe(false)

      // The whole download still works, and a second look is the user's choice.
      await click(button(EN.check))
      expect(sent('plateau.ckanDownloadCheck')).toHaveLength(2)
    })

    it('does not treat a reply without grids as coverage', async () => {
      await refused({ existingUrls: [] }, 'Revit did not return grid coverage for this file.')
    })

    it('refuses grids that come without a stamp', async () => {
      await refused(inspection(MESHES, ''), 'The grid coverage reply was not valid, so it was discarded.')
    })

    it('refuses a reply with a malformed or repeated entry', async () => {
      await refused(inspection([MESHES[0], { ...MESHES[1], fileCount: -1 }]), 'The grid coverage reply was not valid, so it was discarded.')
    })

    it('refuses a list beyond the bound instead of showing part of it as the whole', async () => {
      const tooMany = Array.from({ length: MAX_MESH_ENTRIES + 1 }, (_, i) => ({ meshId: String(10_000_000 + i), themes: ['bldg'], fileCount: 1, compressedBytes: 1 }))
      await refused(inspection(tooMany), `This ZIP lists more grids than can be shown (${MAX_MESH_ENTRIES + 1}).`)
    })
  })

  // ─── Downloading a subset ─────────────────────────────────────────────────
  describe('grid download', () => {
    it('sends the ticked codes with the stamp for the one ZIP, then scans the folder it gets back', async () => {
      await openResources()
      await check()
      await click(checkbox('53394612'))
      await click(checkbox('533946 dem'))
      expect(label(button(EN.grids))).toBe('Download selected grids (2) · 3.0 MB compressed')

      await click(button(EN.grids))
      expect(sent('plateau.ckanDownload')).toEqual([
        { code: '99101', year: '2024', resourceUrls: [BLDG.url], destinationFolder: '', areaName: 'Synthetic', meshIds: ['533946', '53394612'], archiveStamp: STAMP }
      ])
      // No second check, and nothing else can start while it runs.
      expect(sent('plateau.ckanDownloadCheck')).toHaveLength(1)
      expect(text()).toContain('Downloading selected grids…')
      expect(button(EN.whole).disabled).toBe(true)
      expect(hasButton(EN.check)).toBe(false)
      expect(hasButton(EN.grids)).toBe(false)
      expect(checkbox('Feature r2').disabled).toBe(true)
      expect(all<HTMLInputElement>('[data-mesh-list] input').every((box) => box.disabled)).toBe(true)

      await finishJob('plateau.ckanDownload', { folderPath: 'C:\\Synthetic\\cache\\partial\\99101-2024', filesExtracted: 4, warnings: [] })
      expect(sent('plateau.scanFolder')).toEqual([{ path: 'C:\\Synthetic\\cache\\partial\\99101-2024' }])
    })

    it('cancels through the job and keeps the list for another try', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))
      await click(button(EN.grids))
      const jobId = await startJob('plateau.ckanDownload')

      await click(button(EN.cancel))
      expect(sent('job.cancel')).toEqual([{ jobId }])
      web.event('job.failed', { jobId, cancelled: true, error: 'Cancelled' })
      await flush()

      expect(checkbox('53394611').checked).toBe(true)
      expect(button(EN.grids).disabled).toBe(false)
      expect(target.querySelector('[role="alert"]')).toBeNull()
      expect(sent('plateau.scanFolder')).toEqual([])
    })

    it('after a refused or failed download shows the reason and asks for a fresh check', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))
      await click(button(EN.grids))
      const jobId = await startJob('plateau.ckanDownload')
      web.event('job.failed', { jobId, error: 'The archive changed since it was checked.' })
      await flush()

      expect(target.querySelector('[role="alert"]')?.textContent).toContain('The grid download failed. Check grid coverage again before retrying.')
      expect(target.querySelector('[role="alert"]')?.textContent).toContain('The archive changed since it was checked.')
      expect(target.querySelector('[data-mesh-list]')).toBeNull()
      expect(button(EN.check).disabled).toBe(false)
      expect(button(EN.whole).disabled).toBe(false)
      expect(sent('plateau.ckanDownload')).toHaveLength(1)
      expect(sent('plateau.scanFolder')).toEqual([])
    })

    it('does not scan a reply that names no folder', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))
      await click(button(EN.grids))
      await finishJob('plateau.ckanDownload', { folderPath: '', filesExtracted: 0, warnings: [] })

      expect(sent('plateau.scanFolder')).toEqual([])
      expect(target.querySelector('[role="alert"]')?.textContent).toContain('The grid download failed.')
    })
  })

  // ─── Changes underneath the inspection ────────────────────────────────────
  describe('changed context', () => {
    const cleared = () => {
      expect(target.querySelector('[data-mesh-list]')).toBeNull()
      expect(text()).not.toContain('ZIP contents')
      expect(hasButton(EN.grids)).toBe(false)
    }

    it('clears the list and the ticks when the resources change, and does not bring them back', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))

      await click(checkbox('Feature r2'))
      cleared()
      await click(checkbox('Feature r2'))
      cleared()
      expect(button(EN.check).disabled).toBe(false)

      await check()
      expect(all<HTMLInputElement>('[data-mesh-list] input').every((box) => !box.checked)).toBe(true)
    })

    it('clears on another year, another folder and another area', async () => {
      localStorage.setItem('import.ckanDownloadFolder', 'D:\\Synthetic\\downloads')
      await openResources()
      await check()

      // Folder back to the default.
      await click(button('Default'))
      cleared()

      await check()
      expect(sent('plateau.ckanDownloadCheck').at(-1)).toEqual(CHECK_REQUEST)
      // Year.
      const year = target.querySelector<HTMLSelectElement>('#ckan-year')!
      year.value = '2023'
      year.dispatchEvent(new Event('change', { bubbles: true }))
      await flush()
      cleared()
      web.reply(web.next('plateau.ckanResources'), { resources: RESOURCES })
      await flush()
      cleared()

      await check()
      expect(sent('plateau.ckanDownloadCheck').at(-1)).toEqual({ ...CHECK_REQUEST, year: '2023' })
      // Area.
      await click(button('Change'))
      await click(button(/Synthetic City \(99101\)/))
      web.reply(web.next('plateau.ckanResources'), { resources: RESOURCES })
      await flush()
      cleared()
    })

    it('ignores a reply that arrives after the selection changed', async () => {
      await openResources()
      await click(button(EN.check))
      const first = web.next('plateau.ckanDownloadCheck')

      await click(checkbox('Feature r2'))
      await click(checkbox('Feature r2'))
      web.reply(first, inspection())
      await flush()
      cleared()

      // Two looks out at once: only the later one counts, whichever lands last.
      await click(button(EN.check))
      const second = web.next('plateau.ckanDownloadCheck')
      await click(button(EN.cancel))
      await click(button(EN.check))
      const third = web.posted.filter((message) => message.method === 'plateau.ckanDownloadCheck').at(-1)!
      web.reply(third, inspection([MESHES[0]], 'stamp-third'))
      await flush()
      web.reply(second, inspection([MESHES[1]], 'stamp-second'))
      await flush()
      expect(meshRows().map((row) => row.slice(0, 8))).toEqual(['53394611'])
    })

    it('stops waiting when the look is cancelled and ignores its reply', async () => {
      await openResources()
      await click(button(EN.check))
      const pending = web.next('plateau.ckanDownloadCheck')

      await click(button(EN.cancel))
      expect(button(EN.check).disabled).toBe(false)
      expect(button(EN.whole).disabled).toBe(false)
      web.reply(pending, inspection())
      await flush()
      cleared()
      expect(sent('job.cancel')).toEqual([])
    })

    it('ignores a look answered after the project changed', async () => {
      await openResources()
      await click(button(EN.check))
      const pending = web.next('plateau.ckanDownloadCheck')

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      web.reply(pending, inspection())
      await flush()

      cleared()
      expect(button(EN.check).disabled).toBe(false)
    })

    it('clears a finished look when the project changes', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      cleared()
      expect(sent('plateau.ckanDownload')).toEqual([])
    })

    it('cancels a grid download when the project changes and never scans its folder', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))
      await click(button(EN.grids))
      const jobId = await startJob('plateau.ckanDownload')

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(sent('job.cancel')).toEqual([{ jobId }])
      cleared()

      // The host finished before it saw the cancel.
      web.event('job.completed', { jobId, result: { folderPath: 'C:\\Synthetic\\cache\\partial\\99101-2024', filesExtracted: 1, warnings: [] } })
      await flush()
      await flush()
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(target.querySelector<HTMLInputElement>('#import-folder-path')!.value).toBe('')
      expect(button(EN.check).disabled).toBe(false)
    })

    it('cancels a grid download whose job id arrives after the project changed', async () => {
      await openResources()
      await check()
      await click(checkbox('53394611'))
      await click(button(EN.grids))

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      const jobId = await startJob('plateau.ckanDownload')
      expect(sent('job.cancel')).toEqual([{ jobId }])
      expect(sent('plateau.scanFolder')).toEqual([])
    })
  })

  // ─── Japanese ─────────────────────────────────────────────────────────────
  describe('Japanese', () => {
    it('runs the same flow with the same requests', async () => {
      await openResources('japanese')

      const checkButton = button('グリッドの収録範囲を確認')
      expect(describedBy(checkButton)).toBe('ZIP 内のファイル一覧だけを読み取ります。ダウンロードは行いません。')
      await click(checkbox('Feature r2'))
      expect(describedBy(button('グリッドの収録範囲を確認'))).toBe('ZIP ファイルを 1 つだけ選択すると、含まれるグリッドを確認できます。')
      await click(checkbox('Feature r2'))

      await click(button('グリッドの収録範囲を確認'))
      expect(text()).toContain('ZIP のファイル一覧を読み取り中…')
      expect(sent('plateau.ckanDownloadCheck')).toEqual([CHECK_REQUEST])
      web.reply(web.next('plateau.ckanDownloadCheck'), inspection())
      await flush()

      expect(text()).toContain('ZIP の内容: 99101_synthetic_bldg.zip')
      expect(text()).toContain('この ZIP に含まれるファイルの一覧です。地域全体がそろっていることを示すものではありません。')
      expect(meshRows()[0]).toBe('533946 dem · 2 ファイル · 圧縮後 2 KB')
      expect(search().getAttribute('aria-label')).toBe('メッシュコードを検索')
      expect(target.querySelector('[data-mesh-list]')?.getAttribute('aria-label')).toBe('この ZIP のグリッド')
      expect(text()).toContain('グリッド単位のダウンロードは部分的なデータです。専用のフォルダーに保存され、既存のジオメトリは置き換えません。')
      expect(text()).toContain('サイズは圧縮されたファイル本体のみで、ZIP の参照や通信のオーバーヘッドは含みません。')
      expect(button('選択したグリッドをダウンロード').disabled).toBe(true)

      await click(checkbox('53394611'))
      await click(button('選択したグリッド 1 件をダウンロード · 圧縮後 1.0 MB'))
      expect(sent('plateau.ckanDownload')).toEqual([
        { code: '99101', year: '2024', resourceUrls: [BLDG.url], destinationFolder: '', areaName: 'Synthetic', meshIds: ['53394611'], archiveStamp: STAMP }
      ])
      expect(text()).toContain('選択したグリッドをダウンロード中…')
      const jobId = await startJob('plateau.ckanDownload')
      await click(button('キャンセル'))
      expect(sent('job.cancel')).toEqual([{ jobId }])
    })

    it('explains a failed lookup', async () => {
      await openResources('japanese')
      await click(button('グリッドの収録範囲を確認'))
      web.reply(web.next('plateau.ckanDownloadCheck'), { existingUrls: [] })
      await flush()

      expect(text()).toContain('グリッドの収録範囲を読み取れませんでした')
      expect(text()).toContain('このファイルのグリッド情報が Revit から返されませんでした。')
      expect(text()).toContain('上のファイル全体のダウンロードは引き続き利用できます。')
      expect(sent('plateau.ckanDownload')).toEqual([])
    })
  })
})

// ─── Reading the reply ──────────────────────────────────────────────────────
describe('grid coverage reply', () => {
  const mesh = (overrides: Record<string, unknown> = {}) => ({ meshId: '53394611', themes: ['bldg'], fileCount: 1, compressedBytes: 10, ...overrides })

  it('accepts a well-formed reply and orders it by code', () => {
    const parsed = parseMeshInspection({ existingUrls: [], meshes: [mesh(), mesh({ meshId: '533946' })], archiveStamp: 's' })
    expect(parsed).toEqual({ ok: true, archiveStamp: 's', meshes: [mesh({ meshId: '533946' }), mesh()] })
  })

  it('keeps an empty list as an answer, not as a failure', () => {
    expect(parseMeshInspection({ meshes: [], archiveStamp: 's' })).toEqual({ ok: true, archiveStamp: 's', meshes: [] })
  })

  it('tells an absent list from an invalid one', () => {
    expect(parseMeshInspection({ existingUrls: [] })).toEqual({ ok: false, reason: 'unsupported' })
    expect(parseMeshInspection(null)).toEqual({ ok: false, reason: 'unsupported' })
    expect(parseMeshInspection({ meshes: null, archiveStamp: 's' })).toEqual({ ok: false, reason: 'unsupported' })
    expect(parseMeshInspection({ meshes: 'x', archiveStamp: 's' })).toEqual({ ok: false, reason: 'invalid' })
  })

  it.each([
    ['no stamp', { meshes: [mesh()] }],
    ['a blank stamp', { meshes: [mesh()], archiveStamp: '   ' }],
    ['a stamp that is not text', { meshes: [mesh()], archiveStamp: 7 }],
    ['an oversized stamp', { meshes: [mesh()], archiveStamp: 'x'.repeat(5000) }],
    ['an empty code', { meshes: [mesh({ meshId: '' })], archiveStamp: 's' }],
    ['a code with a path in it', { meshes: [mesh({ meshId: '../5339' })], archiveStamp: 's' }],
    ['a repeated code', { meshes: [mesh(), mesh()], archiveStamp: 's' }],
    ['themes that are not a list', { meshes: [mesh({ themes: 'bldg' })], archiveStamp: 's' }],
    ['a theme that is not text', { meshes: [mesh({ themes: [1] })], archiveStamp: 's' }],
    ['too many themes', { meshes: [mesh({ themes: Array.from({ length: 65 }, (_, i) => `t${i}`) })], archiveStamp: 's' }],
    ['a fractional count', { meshes: [mesh({ fileCount: 1.5 })], archiveStamp: 's' }],
    ['a negative size', { meshes: [mesh({ compressedBytes: -1 })], archiveStamp: 's' }],
    ['a size that is not a number', { meshes: [mesh({ compressedBytes: '10' })], archiveStamp: 's' }],
    ['an unbounded size', { meshes: [mesh({ compressedBytes: Infinity })], archiveStamp: 's' }]
  ])('refuses %s', (_, reply) => {
    expect(parseMeshInspection(reply)).toEqual({ ok: false, reason: 'invalid' })
  })

  it('refuses more entries than it will hold, before reading them', () => {
    const meshes = new Array(MAX_MESH_ENTRIES + 5)
    expect(parseMeshInspection({ meshes, archiveStamp: 's' })).toEqual({ ok: false, reason: 'tooMany', count: MAX_MESH_ENTRIES + 5 })
  })

  it('filters by every word and caps what it returns', () => {
    const meshes = [mesh({ meshId: '533946', themes: ['dem'] }), mesh({ themes: ['bldg', 'tran'] }), mesh({ meshId: '53394612' })]
    expect(filterMeshes(meshes, '', 2)).toEqual({ rows: meshes.slice(0, 2), matched: 3 })
    expect(filterMeshes(meshes, ' 5339461  TRAN ', 10)).toEqual({ rows: [meshes[1]], matched: 1 })
    expect(filterMeshes(meshes, 'none', 10)).toEqual({ rows: [], matched: 0 })
  })

  it('finds the single ticked ZIP and nothing else', () => {
    expect(singleZipResource(RESOURCES, new Set(['r1']))).toBe(BLDG)
    expect(singleZipResource(RESOURCES, new Set(['r2']))).toBe(TRAN)
    expect(singleZipResource(RESOURCES, new Set(['r3']))).toBeNull()
    expect(singleZipResource(RESOURCES, new Set(['r1', 'r2']))).toBeNull()
    expect(singleZipResource(RESOURCES, new Set(['r1', 'r3']))).toBeNull()
    expect(singleZipResource(RESOURCES, new Set())).toBeNull()
    // A ZIP named only by its link, with a query after it.
    const linked = { ...OTHER, id: 'r4', fileName: '', url: 'https://synthetic.invalid/pack.zip?download=1' }
    expect(singleZipResource([linked], new Set(['r4']))).toBe(linked)
  })
})

// ─── Translations ───────────────────────────────────────────────────────────
describe('grid coverage translations', () => {
  const sources = import.meta.glob(['/src/routes/import/**/*.svelte', '/src/routes/import/**/*.ts', '!/src/**/__tests__/**'], { query: '?raw', import: 'default', eager: true }) as Record<string, string>
  const USE = /\$?t\(\s*'(Import\.Download\.Mesh\.[A-Za-z0-9.]+)'\s*,\s*'((?:[^'\\]|\\.)*)'\s*\)/g
  const KEY = /'(Import\.Download\.Mesh\.[A-Za-z0-9.]+)'/g
  const host = parseUiLocalizer(uiLocalizerSource)
  const fallbacks = new Map<string, Set<string>>()
  const mentioned = new Set<string>()
  for (const source of Object.values(sources)) {
    for (const match of source.matchAll(KEY)) mentioned.add(match[1])
    for (const match of source.matchAll(USE)) {
      if (!fallbacks.has(match[1])) fallbacks.set(match[1], new Set())
      fallbacks.get(match[1])!.add(match[2].replace(/\\'/g, "'"))
    }
  }
  const placeholders = (value: string) => (value.match(/\{\d+\}/g) ?? []).sort()

  it('registers every key it uses in both languages, with the fallback as the English', () => {
    expect(fallbacks.size).toBeGreaterThanOrEqual(20)
    expect([...mentioned].sort()).toEqual([...fallbacks.keys()].sort())
    const registered = (table: Record<string, string>) => Object.keys(table).filter((key) => key.startsWith('Import.Download.Mesh.')).sort()
    expect(registered(host.english)).toEqual([...fallbacks.keys()].sort())
    expect(registered(host.japanese)).toEqual([...fallbacks.keys()].sort())
    for (const [key, texts] of fallbacks) expect([...texts], key).toEqual([host.english[key]])
  })

  it('translates each sentence and keeps its placeholders', () => {
    for (const key of fallbacks.keys()) {
      expect(placeholders(host.japanese[key]), key).toEqual(placeholders(host.english[key]))
      expect(host.japanese[key], key).toMatch(/[぀-ヿ一-鿿]/)
    }
  })
})
