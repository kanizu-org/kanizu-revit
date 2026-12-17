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

function cell(id: string, west: number, south: number) {
  const east = west + 0.0125
  const north = south + 1 / 120
  return { id, geometry: { type: 'Polygon', coordinates: [[[west, south], [east, south], [east, north], [west, north], [west, south]]] } }
}
const TILES = [cell('c00', 139.75, 35.675), cell('c10', 139.7625, 35.675)]
const FOLDER = 'C:\\Synthetic\\plateau'
const ONLINE_AREA = { aliases: [], city: 'Synthetic City', code: '99101', codeLabel: '99101', displayLabel: 'Synthetic City (99101)', hasBuildings: true, label: 'Synthetic City', latitude: 35.68, longitude: 139.76, prefecture: 'Synthetic', searchTokens: 'synthetic 99101', ward: '' }
const ONLINE_GRIDS = TILES.map(({ id, geometry }) => ({ id, label: id, lod: '2', texture: false, geometry, areaCodes: ['99101'], areaLabels: ['Synthetic City'] }))

// What the host says happened. The page shows these sentences as they are and reads nothing out of them.
const GROUND_UNCHANGED = 'Synthetic host summary: the toposolid already matches, so it was left unchanged.'
const DXF_MIXED = 'Synthetic host summary: linked for 1 grid(s), files kept in C:\\Synthetic\\Station A_PLATEAU: 0 new, 0 refreshed, 1 already up to date, 1 kept unchanged, 0 failed.'
const KEPT_WARNING = 'Synthetic warning: kept 1 earlier embedded basemap import(s).'
const NO_SUMMARY = { english: 'The import finished, but Revit did not report what changed.', japanese: '取込は終了しましたが、変更内容は Revit から報告されませんでした。' }
// The claims the page made on its own before, whatever the host had done.
const OLD_CLAIMS = /DEM points imported|outlines imported|地形サーフェスとして取込|輪郭を2D DXF/

describe('PLATEAU results and project-bound terrain values', () => {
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
  const field = (id: string) => {
    const found = target.querySelector<HTMLInputElement>(`#${id}`)
    if (!found) throw new Error(`no field #${id}`)
    return found
  }
  const type = async (id: string, value: string) => {
    const element = field(id)
    element.value = value
    element.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const controls = () => all('button, input, select, textarea, [role="radio"], [role="checkbox"]').length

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
  async function switchProject(documentId: string, documentTitle = '') {
    web.event('document.changed', { documentId, documentTitle })
    await flush()
  }

  async function openImport(language: MockLanguage, failedRead: boolean) {
    const { flushSync, mount, unmount } = await import('svelte')
    fireMapEvent = (await import('./MapStub.svelte')).fireMapEvent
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
    else web.reply(initial, { documentId: 'doc-a', documentTitle: 'Station A.rvt' })
    await flush()
  }

  async function chooseSource(index: number) {
    await click(all<HTMLButtonElement>('ul button')[index])
    web.reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await flush()
  }

  /** Local folder, scanned: the page is on the Select step. */
  async function openLocalSelection(language: MockLanguage = 'english') {
    await openImport(language, false)
    await chooseSource(0)
    const folder = field('import-folder-path')
    folder.value = FOLDER
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
    await finishJob('plateau.scanFolder', { tiles: TILES })
    await openSingleOutput(target, flush)
  }

  async function loadOnlineGrids() {
    await click(button(/Synthetic City \(99101\)/))
    await finishJob('plateau.onlineGrids', { areaCode: '99101', areaCodes: ['99101'], areaLabel: 'Synthetic City', areaLabels: ['Synthetic City'], datasetLod: '2', datasetTexture: false, gridCount: ONLINE_GRIDS.length, grids: ONLINE_GRIDS })
    await openSingleOutput(target, flush)
  }

  /** Online catalog, one area, its grids loaded: the page is on the Select step. */
  async function openOnlineSelection(language: MockLanguage = 'english', failedRead = false) {
    await openImport(language, failedRead)
    await chooseSource(1)
    // After a failed first read the catalog names no project either, so none is confirmed yet.
    await finishJob('plateau.onlineCatalog', { areaCount: 1, datasetCount: 1, dracoAvailable: true, dracoMessage: '', documentId: failedRead ? '' : 'doc-a', suggestion: null, areas: [ONLINE_AREA] })
    await loadOnlineGrids()
  }

  const labels = {
    english: { dxf: /^2D basemap \(DXF\)/, ground: /^Ground \/ terrain/, solids: /^3D context \(solids\)/, importDxf: /^Import 2D Basemap$/, importGround: 'Import Ground' },
    japanese: { dxf: /^2Dベースマップ（DXF）/, ground: /^地面 \/ 地形/, solids: /^3Dコンテキスト/, importDxf: /^2D ?ベースマップを取込$/, importGround: '地形を取込' }
  }

  /** Runs one import to its end from the Select step and leaves the page on the result. */
  async function runTo(source: 'local' | 'online', mode: 'dxf' | 'ground', result: Record<string, unknown>, language: MockLanguage = 'english') {
    if (source === 'local') await openLocalSelection(language)
    else await openOnlineSelection(language)
    const l = labels[language]
    await click(button(l[mode]))
    if (!(source === 'online' && mode === 'ground')) {
      fireMapEvent('overlayClick', { featureId: 'c00' })
      await flush()
    }
    await throughReview(target, flush)
    await click(button(mode === 'dxf' ? l.importDxf : l.importGround))
    await confirmProject('doc-a')
    const method = mode === 'ground' ? 'plateau.importGround' : source === 'online' ? 'plateau.onlineImport' : 'plateau.importTiles'
    await finishJob(method, result)
  }

  const groundResult = (extra: Record<string, unknown>) => ({ mode: 'ground', surfaceId: 4711, pointCount: 14641, replaced: 0, spacingMeters: 10, warnings: [], ...extra })
  const localDxfResult = (extra: Record<string, unknown>) => ({ tilesImported: 1, importedElements: 318, groups: 0, mode: 'dxf', warnings: [], ...extra })
  const onlineDxfResult = (extra: Record<string, unknown>) => ({ areaCode: '99101', areaLabel: 'Synthetic City', importedElements: 318, groups: 0, mode: 'dxf', warnings: [], areaResults: [], ...extra })

  // ─── What the result says ─────────────────────────────────────────────────
  describe('result', () => {
    it.each(['local', 'online'] as const)('says what the host said about %s terrain, and does not claim an import the host left unchanged', async (source) => {
      await runTo(source, 'ground', groundResult({ summary: GROUND_UNCHANGED, warnings: ['Synthetic warning: 2 points outside coverage'] }))

      expect(target.querySelector('[role="status"]')?.textContent).toContain(GROUND_UNCHANGED)
      expect(text()).not.toMatch(OLD_CLAIMS)
      expect(text()).not.toContain('14641')
      expect(text()).toContain('1 warning(s)')
      expect(text()).toContain('Synthetic warning: 2 points outside coverage')
    })

    it.each([
      ['local', localDxfResult],
      ['online', onlineDxfResult]
    ] as const)('says what the host said about %s DXF grids that were kept or reused, with its warnings', async (source, build) => {
      await runTo(source, 'dxf', build({ summary: DXF_MIXED, warnings: [KEPT_WARNING, 'Synthetic warning: grid c10 was kept because its link was edited.'] }))

      expect(target.querySelector('[role="status"]')?.textContent).toContain(DXF_MIXED)
      expect(text()).not.toMatch(OLD_CLAIMS)
      expect(text()).not.toContain('318')
      expect(text()).toContain('2 warning(s)')
      expect(text()).toContain(KEPT_WARNING)
      expect(text()).toContain('grid c10 was kept because its link was edited.')
    })

    it.each([
      ['ground', 'no summary', {}],
      ['ground', 'an empty summary', { summary: '   ' }],
      ['ground', 'a summary that is not text', { summary: { text: GROUND_UNCHANGED } }],
      ['dxf', 'no summary', {}],
      ['dxf', 'an empty summary', { summary: '' }]
    ] as const)('stays neutral about a %s import that came back with %s, and keeps the warnings', async (mode, _case, extra) => {
      const build = mode === 'ground' ? groundResult : localDxfResult
      await runTo('local', mode, build({ ...extra, warnings: [KEPT_WARNING] }))

      expect(text()).toContain(NO_SUMMARY.english)
      expect(text()).not.toMatch(OLD_CLAIMS)
      expect(text()).not.toMatch(/14641|318|\[object/)
      expect(text()).toContain(KEPT_WARNING)
    })

    it.each(['ground', 'dxf'] as const)('is neutral in Japanese about a %s import with no summary', async (mode) => {
      const build = mode === 'ground' ? groundResult : localDxfResult
      await runTo('local', mode, build({}), 'japanese')
      expect(text()).toContain(NO_SUMMARY.japanese)
      expect(text()).not.toMatch(OLD_CLAIMS)
    })

    it('still counts the elements of a solids import', async () => {
      await openLocalSelection()
      fireMapEvent('overlayClick', { featureId: 'c00' })
      await flush()
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      await confirmProject('doc-a')
      await finishJob('plateau.importTiles', { tilesImported: 2, importedElements: 1596, groups: 2, mode: 'solids', summary: 'Synthetic host summary for solids.', warnings: [] })

      expect(text()).toContain('1596 elements imported')
      expect(text()).not.toContain(NO_SUMMARY.english)
    })
  })

  // ─── What the selection screen says about linked DXF files ────────────────
  describe('linked DXF files', () => {
    const NOTE = {
      english: {
        title: 'Linked DXF files',
        tiles: 'Each selected tile is saved as a DXF file in a folder next to the project file and linked into the project. Keep that folder with the project.',
        grids: 'Each selected grid is saved as a DXF file in a folder next to the project file and linked into the project. Keep that folder with the project.',
        requires: 'The project must be saved on this computer or a network drive. A project that is unsaved, stored in the cloud or workshared cannot keep linked files, so the import stops and the project is not changed.',
        legacy: '2D basemaps that an earlier version imported into the project are kept. Delete them yourself if the linked files replace them.'
      },
      japanese: {
        title: 'リンクされる DXF ファイル',
        tiles: '選択したタイルごとに DXF ファイルを作成し、プロジェクトファイルと同じ場所にあるフォルダーに保存して、プロジェクトにリンクします。このフォルダーはプロジェクトと一緒に保管してください。',
        grids: '選択したメッシュごとに DXF ファイルを作成し、プロジェクトファイルと同じ場所にあるフォルダーに保存して、プロジェクトにリンクします。このフォルダーはプロジェクトと一緒に保管してください。',
        requires: 'プロジェクトは、このコンピューターまたはネットワークドライブに保存されている必要があります。未保存のプロジェクト、クラウドに保存されたプロジェクト、ワークシェアリングされたプロジェクトではリンクファイルを保持できないため、取込は中止され、プロジェクトは変更されません。',
        legacy: '以前のバージョンでプロジェクトに埋め込まれた 2D ベースマップはそのまま残ります。リンクファイルに置き換える場合は、ご自身で削除してください。'
      }
    }

    it.each([
      ['local', 'english', 'tiles'],
      ['online', 'english', 'grids'],
      ['local', 'japanese', 'tiles'],
      ['online', 'japanese', 'grids']
    ] as const)('explains them before a %s DXF import (%s), as text tied to the import button and with no new control', async (source, language, unit) => {
      if (source === 'local') await openLocalSelection(language)
      else await openOnlineSelection(language)
      const l = labels[language]
      const note = NOTE[language]
      expect(text()).not.toContain(note.title)

      // The ground output has its own fields; compare the DXF output with the plain solids screen.
      const before = controls() - all('fieldset input').length
      await click(button(l.dxf))

      const region = target.querySelector<HTMLElement>('#import-dxf-note')!
      expect(region).not.toBeNull()
      expect(region.textContent).toContain(note.title)
      expect(region.textContent).toContain(note[unit])
      expect(region.textContent).not.toContain(note[unit === 'tiles' ? 'grids' : 'tiles'])
      expect(region.textContent).toContain(note.requires)
      expect(region.textContent).toContain(note.legacy)
      expect(region.querySelector('button, input, select, a, [role="radio"], [role="checkbox"], [role="dialog"]')).toBeNull()
      expect(target.querySelector('[role="dialog"]')).toBeNull()
      expect(button(language === 'english' ? 'Review' : '確認').getAttribute('aria-describedby')).toBe('import-dxf-note')
      // Only the online basemap layers, which were there before, come with the DXF output.
      expect(controls()).toBe(before + (source === 'online' ? 3 : 0))
      expect(web.posted.filter((message) => /import|download/i.test(message.method))).toEqual([])

      await click(button(l.ground))
      expect(target.querySelector('#import-dxf-note')).toBeNull()
      expect(button(language === 'english' ? 'Review' : '確認').getAttribute('aria-describedby')).toBeNull()
      await click(button(l.solids))
      expect(target.querySelector('#import-dxf-note')).toBeNull()
    })
  })

  // ─── Terrain values belong to the project they were entered for ───────────
  describe('manual geoid offset and terrain radius', () => {
    const terrain = () => ({ radius: field('ground-radius').value, geoid: field('ground-geoid').value })
    const DEFAULTS = { radius: '600', geoid: '' }
    const EDITED = { radius: '1000', geoid: '36.5' }

    async function openOnlineGround(failedRead = false) {
      await openOnlineSelection('english', failedRead)
      await click(button(labels.english.ground))
      expect(terrain()).toEqual(DEFAULTS)
    }
    async function edit() {
      await type('ground-radius', EDITED.radius)
      await type('ground-geoid', EDITED.geoid)
      expect(terrain()).toEqual(EDITED)
    }
    async function importGround(documentId: string) {
      await throughReview(target, flush)
      await click(button('Import Ground'))
      await confirmProject(documentId)
    }
    const expectNoAreaRadius = () => {
      expect(text()).not.toContain('Select within')
      expect(all('[role="radio"]').map((radio) => radio.textContent?.trim()).filter((label) => /^(250 m|500 m|1 km)$/.test(label ?? ''))).toEqual([])
    }

    it('go back to no manual offset and 600 m when another project becomes active, and that is what is sent', async () => {
      await openOnlineGround()
      await edit()

      await switchProject('doc-b', 'Station B.rvt')

      expect(terrain()).toEqual(DEFAULTS)
      expectNoAreaRadius()
      await importGround('doc-b')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId: 'doc-b' }])
    })

    it('go back to the defaults when the model closes, and stay there when the same project comes back', async () => {
      await openOnlineGround()
      await edit()

      await switchProject('')
      expect(terrain()).toEqual(DEFAULTS)
      expectNoAreaRadius()

      await switchProject('doc-a', 'Station A.rvt')
      expect(terrain()).toEqual(DEFAULTS)
      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId: 'doc-a' }])
    })

    it.each(['an announcement', 'the check before an import'])('go back to the defaults when the project is first identified by %s after a failed read', async (via) => {
      await openOnlineGround(true)
      await edit()

      if (via === 'an announcement') await switchProject('doc-a', 'Station A.rvt')
      else await importGround('doc-a')

      expect(terrain()).toEqual(DEFAULTS)
      expect(sent('plateau.importGround')).toEqual([])
      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId: 'doc-a' }])
    })

    it('go back to the defaults when the project is first identified while the selection is closed', async () => {
      await openOnlineGround(true)
      await edit()
      await click(button('Back'))
      await click(button('Back'))

      await switchProject('doc-a', 'Station A.rvt')
      await loadOnlineGrids()
      await click(button(labels.english.ground))

      expect(terrain()).toEqual(DEFAULTS)
      expectNoAreaRadius()
    })

    it('keep what the user entered while the same project stays active', async () => {
      await openOnlineGround()
      await edit()

      // The same project, announced again under a new title, and confirmed again before the import.
      await switchProject('doc-a', 'Station A (renamed).rvt')
      expect(terrain()).toEqual(EDITED)
      await click(button(labels.english.dxf))
      await click(button(labels.english.ground))
      expect(terrain()).toEqual(EDITED)
      expectNoAreaRadius()

      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 1000, gridSpacingMeters: 10, geoidOffsetMeters: 36.5, documentId: 'doc-a' }])

      // A failed run and a retry are still the same project.
      const job = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: job, error: 'Synthetic stop' })
      await flush()
      await click(button('Back'))
      expect(terrain()).toEqual(EDITED)
    })

    it('are not brought back by anything that answers late for the previous project', async () => {
      await openOnlineGround()
      await edit()
      const oldContext = web.next('plateau.selectionContext')
      await importGround('doc-a')
      const oldJob = await startJob('plateau.importGround')

      await switchProject('doc-b', 'Station B.rvt')
      expect(terrain()).toEqual(DEFAULTS)

      // Everything still out for doc-a now answers, carrying the old values.
      web.reply(oldContext, { documentId: 'doc-a', latitude: 35.68, longitude: 139.76, radiusMeters: 1000, geoidOffsetMeters: 36.5, groundRadiusMeters: 1000, groundGeoidOffsetMeters: 36.5 })
      web.event('job.progress', { jobId: oldJob, phase: 'building', percent: 75, message: 'Synthetic late progress', radiusMeters: 1000, geoidOffsetMeters: 36.5 })
      web.event('job.completed', { jobId: oldJob, result: groundResult({ summary: GROUND_UNCHANGED, radiusMeters: 1000, geoidOffsetMeters: 36.5, groundRadiusMeters: 1000, groundGeoidOffsetMeters: 36.5 }) })
      await flush()
      await flush()

      expect(text()).not.toContain(GROUND_UNCHANGED)
      expect(terrain()).toEqual(DEFAULTS)
      expectNoAreaRadius()
      await importGround('doc-b')
      expect(sent('plateau.importGround')[1]).toEqual({ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId: 'doc-b' })
    })
  })
})
