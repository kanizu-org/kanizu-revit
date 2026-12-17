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
const TOKEN_KEY = 'import.osm.ionToken'
const SYNTHETIC_TOKEN = 'synthetic-ion-token'

/** Every method that changes a model, downloads data or stops a job. Choosing a terrain source posts none of them. */
const ACTIONS = ['plateau.importTiles', 'plateau.importGround', 'plateau.onlineImport', 'plateau.ckanDownload', 'osm.importBuildings', 'job.cancel']

const labels = {
  english: { group: 'Terrain source', plateau: 'PLATEAU (Cesium ion)', gsi: 'GSI elevation tiles', ground: /^Ground \/ terrain/, dxf: /^2D basemap \(DXF\)/, importGround: 'Import Ground' },
  japanese: { group: '地形データソース', plateau: 'PLATEAU（Cesium ion）', gsi: '地理院 標高タイル', ground: /^地面 \/ 地形/, dxf: /^2Dベースマップ（DXF）/, importGround: '地形を取込' }
}

describe('online ground terrain source', () => {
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
  const field = (id: string) => target.querySelector<HTMLInputElement>(`#${id}`)
  const type = async (id: string, value: string) => {
    const element = field(id)
    if (!element) throw new Error(`no field #${id}`)
    element.value = value
    element.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const actions = () => web.posted.map((message) => message.method).filter((method) => ACTIONS.includes(method))

  const sourceGroup = (language: MockLanguage = 'english') => target.querySelector<HTMLElement>(`[role="radiogroup"][aria-label="${labels[language].group}"]`)
  /** The terrain source the control shows as chosen, by its label. */
  const chosen = (language: MockLanguage = 'english') => {
    const group = sourceGroup(language)
    if (!group) throw new Error('no terrain source control')
    return Array.from(group.querySelectorAll('[role="radio"][aria-checked="true"]')).map((radio) => radio.textContent?.trim())
  }
  const choices = (language: MockLanguage = 'english') => Array.from(sourceGroup(language)?.querySelectorAll('[role="radio"]') ?? []).map((radio) => radio.textContent?.trim())
  const note = () => target.querySelector('#ground-source-note')?.textContent?.trim() ?? ''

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
  async function openLocalSelection() {
    await openImport('english', false)
    await chooseSource(0)
    await type('import-folder-path', FOLDER)
    await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
    await finishJob('plateau.scanFolder', { tiles: TILES })
    await openSingleOutput(target, flush)
  }

  /** Online catalog, one area, its grids loaded: the page is on the Select step. */
  async function openOnlineSelection(language: MockLanguage = 'english', failedRead = false) {
    await openImport(language, failedRead)
    await chooseSource(1)
    // After a failed first read the catalog names no project either, so none is confirmed yet.
    await finishJob('plateau.onlineCatalog', { areaCount: 1, datasetCount: 1, dracoAvailable: true, dracoMessage: '', documentId: failedRead ? '' : 'doc-a', suggestion: null, areas: [ONLINE_AREA] })
    await click(button(/Synthetic City \(99101\)/))
    await finishJob('plateau.onlineGrids', { areaCode: '99101', areaCodes: ['99101'], areaLabel: 'Synthetic City', areaLabels: ['Synthetic City'], datasetLod: '2', datasetTexture: false, gridCount: ONLINE_GRIDS.length, grids: ONLINE_GRIDS })
    await openSingleOutput(target, flush)
  }

  /** The online source on the ground output: the terrain source control is in view. */
  async function openOnlineGround(language: MockLanguage = 'english', failedRead = false) {
    await openOnlineSelection(language, failedRead)
    await click(button(labels[language].ground))
  }
  async function importGround(documentId: string, language: MockLanguage = 'english') {
    await throughReview(target, flush)
    await click(button(labels[language].importGround))
    await confirmProject(documentId)
  }

  const PLATEAU_DEFAULT = (documentId: string) => ({ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, documentId })
  const GSI_DEFAULT = (documentId: string) => ({ source: 'gsi', radiusMeters: 600, gridSpacingMeters: 10, documentId })

  // ─── The control ──────────────────────────────────────────────────────────
  describe('control', () => {
    it('offers two sources, starts on PLATEAU terrain and sends the PLATEAU request as before', async () => {
      await openOnlineGround()

      expect(choices()).toEqual([labels.english.plateau, labels.english.gsi])
      expect(chosen()).toEqual([labels.english.plateau])
      expect(field('ground-ion-token')).not.toBeNull()
      expect(field('ground-geoid')).not.toBeNull()
      expect(field('ground-radius')?.value).toBe('600')
      expect(field('ground-spacing')?.value).toBe('10')
      expect(actions()).toEqual([])

      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([PLATEAU_DEFAULT('doc-a')])
    })

    it('keeps the spacing and the radius for GSI, and drops the ion token, the geoid and every grid control', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))

      expect(chosen()).toEqual([labels.english.gsi])
      expect(field('ground-spacing')?.value).toBe('10')
      expect(field('ground-radius')?.value).toBe('600')
      expect(field('ground-ion-token')).toBeNull()
      expect(field('ground-geoid')).toBeNull()
      expect(target.querySelector('input[type="password"]')).toBeNull()
      expect(text()).not.toContain('Select within')
      expect(text()).not.toContain('Selected Grids')
      expect(all('[role="radio"]').map((radio) => radio.textContent?.trim()).filter((label) => /^(250 m|500 m|1 km)$/.test(label ?? ''))).toEqual([])
    })

    it('starts nothing and asks Revit nothing when the source is chosen', async () => {
      await openOnlineGround()
      const posted = web.posted.length

      await click(button(labels.english.gsi))
      await click(button(labels.english.plateau))
      await click(button(labels.english.gsi))

      expect(web.posted).toHaveLength(posted)
      expect(actions()).toEqual([])
      expect(button('Review').disabled).toBe(false)
    })

    it('names the group, ties the explanation to it and follows the arrow keys', async () => {
      await openOnlineGround()

      const section = target.querySelector<HTMLElement>('section[aria-describedby="ground-source-note"]')!
      expect(document.getElementById(section.getAttribute('aria-labelledby')!)?.textContent?.trim()).toBe('Terrain source')
      expect(section.contains(sourceGroup())).toBe(true)

      const [plateau, gsi] = Array.from(sourceGroup()!.querySelectorAll<HTMLButtonElement>('[role="radio"]'))
      expect([plateau.tabIndex, gsi.tabIndex]).toEqual([0, -1])
      plateau.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }))
      await flush()
      expect(chosen()).toEqual([labels.english.gsi])
      expect(actions()).toEqual([])
    })

    it('is not shown for the local source or for the other online outputs', async () => {
      await openOnlineSelection()
      expect(sourceGroup()).toBeNull()
      await click(button(labels.english.dxf))
      expect(sourceGroup()).toBeNull()
      expect(target.querySelector('#ground-source-note')).toBeNull()
    })
  })

  // ─── What is sent ─────────────────────────────────────────────────────────
  describe('request', () => {
    it('reaches GSI from the online selection with no Cesium ion token anywhere', async () => {
      expect(localStorage.getItem(TOKEN_KEY)).toBeNull()
      await openOnlineGround()
      await click(button(labels.english.gsi))

      await throughReview(target, flush)
      await click(button('Import Ground'))
      expect(sent('plateau.importGround')).toEqual([])
      await confirmProject('doc-a')

      expect(sent('plateau.importGround')).toEqual([GSI_DEFAULT('doc-a')])
      expect(text()).not.toContain('Enter a Cesium Ion access token')
      expect(localStorage.getItem(TOKEN_KEY)).toBeNull()
      // The job the host starts is followed as any other, to its result.
      await finishJob('plateau.importGround', { mode: 'ground', surfaceId: 4711, pointCount: 14641, replaced: 0, spacingMeters: 10, summary: 'Synthetic host summary: toposolid created from GSI elevation tiles (DEM5A, 5 m).', warnings: [] })
      expect(text()).toContain('Synthetic host summary: toposolid created from GSI elevation tiles (DEM5A, 5 m).')
    })

    it('never sends a folder, grids, an ion token or a typed geoid offset for GSI', async () => {
      await openOnlineSelection()
      fireMapEvent('overlayClick', { featureId: 'c00' })
      await flush()
      await click(button(labels.english.ground))
      await type('ground-geoid', '36.5')
      await type('ground-radius', '1000')
      await type('ground-spacing', '5')
      await click(button(labels.english.gsi))

      await importGround('doc-a')

      const payload = sent('plateau.importGround')[0] as Record<string, unknown>
      expect(payload).toEqual({ source: 'gsi', radiusMeters: 1000, gridSpacingMeters: 5, documentId: 'doc-a' })
      expect(Object.keys(payload).sort()).toEqual(['documentId', 'gridSpacingMeters', 'radiusMeters', 'source'])
      expect(localStorage.getItem(TOKEN_KEY)).toBeNull()
    })

    it('keeps the geoid offset for the same project while GSI is chosen, and leaves the ion token to the host for PLATEAU', async () => {
      await openOnlineGround()
      await type('ground-geoid', '36.5')

      await click(button(labels.english.gsi))
      await click(button(labels.english.plateau))

      expect(field('ground-geoid')?.value).toBe('36.5')
      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'online', radiusMeters: 600, gridSpacingMeters: 10, geoidOffsetMeters: 36.5, documentId: 'doc-a' }])
    })

    it('saves a typed ion token to the host, never to the page, and keeps it out of the import request', async () => {
      await openOnlineGround()
      web.reply(web.next('cesiumIon.token.get'), { hasToken: false })
      await flush()
      expect(text()).toContain('No token is saved.')

      await type('ground-ion-token', `  ${SYNTHETIC_TOKEN}  `)
      await click(button('Save token'))
      expect(sent('cesiumIon.token.set')).toEqual([{ token: SYNTHETIC_TOKEN, ifAbsent: false }])
      web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
      await flush()

      expect(text()).toContain('A token is saved.')
      expect(field('ground-ion-token')).toBeNull()
      expect(localStorage.getItem(TOKEN_KEY)).toBeNull()
      await importGround('doc-a')
      expect(JSON.stringify(web.sent('plateau.importGround'))).not.toContain(SYNTHETIC_TOKEN)
    })

    it('asks for another press when the source changes while the project is being confirmed', async () => {
      await openOnlineGround()
      await throughReview(target, flush)
      await click(button('Import Ground'))
      await click(button(labels.english.gsi))
      await confirmProject('doc-a')

      expect(sent('plateau.importGround')).toEqual([])
      expect(text()).toContain('Review the new selection and start the import again.')

      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([GSI_DEFAULT('doc-a')])
    })

    it('leaves the local ground request and the other online requests as they were', async () => {
      await openLocalSelection()
      fireMapEvent('overlayClick', { featureId: 'c00' })
      await flush()
      await click(button(labels.english.ground))
      expect(sourceGroup()).toBeNull()
      expect(field('ground-ion-token')).toBeNull()
      expect(text()).toContain('Requires tiles that include a dem (Relief) dataset.')
      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([{ source: 'local', path: FOLDER, tileIds: ['c00'], gridSpacingMeters: 10, documentId: 'doc-a' }])
    })

    it('leaves the online DXF request untouched by a GSI choice made for ground', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))
      await click(button(labels.english.dxf))
      fireMapEvent('overlayClick', { featureId: 'c00' })
      await flush()
      await throughReview(target, flush)
      await click(button(/^Import 2D Basemap$/))
      await confirmProject('doc-a')

      expect(sent('plateau.importGround')).toEqual([])
      const [online] = sent('plateau.onlineImport') as Record<string, unknown>[]
      expect(online.mode).toBe('dxf')
      expect(online.documentId).toBe('doc-a')
      expect(JSON.stringify(online)).not.toContain('gsi')
    })
  })

  // ─── The choice belongs to the project it was made for ────────────────────
  describe('project', () => {
    it('goes back to PLATEAU when another project becomes active, and that is what is sent', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))

      await switchProject('doc-b', 'Station B.rvt')

      expect(chosen()).toEqual([labels.english.plateau])
      expect(field('ground-ion-token')).not.toBeNull()
      expect(actions()).toEqual([])
      await importGround('doc-b')
      expect(sent('plateau.importGround')).toEqual([PLATEAU_DEFAULT('doc-b')])
    })

    it('goes back to PLATEAU when the model closes, and stays there when the same project comes back', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))

      await switchProject('')
      expect(chosen()).toEqual([labels.english.plateau])

      await switchProject('doc-a', 'Station A.rvt')
      expect(chosen()).toEqual([labels.english.plateau])
      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([PLATEAU_DEFAULT('doc-a')])
    })

    it.each(['an announcement', 'the check before an import'])('goes back to PLATEAU when the project is first identified by %s after a failed read', async (via) => {
      await openOnlineGround('english', true)
      await click(button(labels.english.gsi))

      if (via === 'an announcement') await switchProject('doc-a', 'Station A.rvt')
      else await importGround('doc-a')

      expect(chosen()).toEqual([labels.english.plateau])
      expect(sent('plateau.importGround')).toEqual([])
    })

    it('keeps GSI while the same project stays active, across another output and a re-announcement', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))

      await switchProject('doc-a', 'Station A (renamed).rvt')
      expect(chosen()).toEqual([labels.english.gsi])
      await click(button(labels.english.dxf))
      await click(button(labels.english.ground))
      expect(chosen()).toEqual([labels.english.gsi])

      await importGround('doc-a')
      expect(sent('plateau.importGround')).toEqual([GSI_DEFAULT('doc-a')])
    })

    it('is not brought back by a GSI import that answers late for the previous project', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))
      await importGround('doc-a')
      const oldJob = await startJob('plateau.importGround')

      await switchProject('doc-b', 'Station B.rvt')
      expect(sent('job.cancel')).toEqual([{ jobId: oldJob }])
      expect(chosen()).toEqual([labels.english.plateau])

      web.event('job.progress', { jobId: oldJob, percent: 90, message: 'Late GSI progress' })
      web.event('job.completed', { jobId: oldJob, result: { mode: 'ground', source: 'gsi', surfaceId: 4711, pointCount: 14641, replaced: 0, spacingMeters: 10, summary: 'Late GSI summary', warnings: [] } })
      await flush()
      await flush()

      expect(text()).not.toContain('Late GSI')
      expect(chosen()).toEqual([labels.english.plateau])
      await importGround('doc-b')
      expect(sent('plateau.importGround')).toHaveLength(2)
      expect(sent('plateau.importGround')[1]).toEqual(PLATEAU_DEFAULT('doc-b'))
    })

    it('ignores a late failure of the previous project instead of showing it or changing the source', async () => {
      await openOnlineGround()
      await importGround('doc-a')
      const oldJob = await startJob('plateau.importGround')
      await switchProject('doc-b', 'Station B.rvt')
      await click(button(labels.english.gsi))

      web.event('job.failed', { jobId: oldJob, error: 'Late PLATEAU failure' })
      await flush()
      await flush()

      expect(text()).not.toContain('Late PLATEAU failure')
      expect(chosen()).toEqual([labels.english.gsi])
      await importGround('doc-b')
      expect(sent('plateau.importGround')[1]).toEqual(GSI_DEFAULT('doc-b'))
    })
  })

  // ─── A failure never changes the dataset ──────────────────────────────────
  describe('failure', () => {
    it('keeps PLATEAU after a failed PLATEAU request and retries the same request', async () => {
      await openOnlineGround()
      await importGround('doc-a')
      const job = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: job, error: 'Synthetic ion failure: token rejected' })
      await flush()

      expect(text()).toContain('Synthetic ion failure: token rejected')
      expect(sent('plateau.importGround')).toHaveLength(1)

      await click(button('Retry'))
      await confirmProject('doc-a')
      expect(sent('plateau.importGround')).toEqual([PLATEAU_DEFAULT('doc-a'), PLATEAU_DEFAULT('doc-a')])

      const second = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: second, error: 'Synthetic ion failure: token rejected' })
      await flush()
      await click(button('Back'))
      expect(chosen()).toEqual([labels.english.plateau])
      expect(sent('plateau.importGround')).toHaveLength(2)
    })

    it('keeps GSI after a failed GSI request and retries the same request', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))
      await importGround('doc-a')
      const job = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: job, error: 'Synthetic GSI failure: coverage incomplete' })
      await flush()

      expect(text()).toContain('Synthetic GSI failure: coverage incomplete')
      await click(button('Retry'))
      await confirmProject('doc-a')
      expect(sent('plateau.importGround')).toEqual([GSI_DEFAULT('doc-a'), GSI_DEFAULT('doc-a')])

      const second = await startJob('plateau.importGround')
      web.event('job.failed', { jobId: second, cancelled: true, error: 'Cancelled' })
      await flush()
      await click(button('Back'))
      expect(chosen()).toEqual([labels.english.gsi])
      expect(sent('plateau.importGround')).toHaveLength(2)
    })

    it('shows the source, resolution and coarser fallback exactly as the host reports them', async () => {
      await openOnlineGround()
      await click(button(labels.english.gsi))
      await importGround('doc-a')
      await finishJob('plateau.importGround', {
        mode: 'ground',
        surfaceId: 4711,
        pointCount: 3721,
        replaced: 1,
        spacingMeters: 10,
        summary: 'Synthetic host summary: toposolid replaced from GSI elevation tiles.',
        warnings: ['Synthetic warning: 5 m tiles were unavailable, so GSI DEM10B (10 m) was used.']
      })

      expect(text()).toContain('Synthetic host summary: toposolid replaced from GSI elevation tiles.')
      expect(text()).toContain('Synthetic warning: 5 m tiles were unavailable, so GSI DEM10B (10 m) was used.')
    })
  })

  // ─── Explanation and attribution ──────────────────────────────────────────
  describe('explanation', () => {
    it('explains each source in English and credits 国土地理院 for GSI', async () => {
      await openOnlineGround()

      expect(note()).toContain('Cesium ion access token is needed')
      expect(note()).not.toContain('国土地理院')
      expect(text()).toContain('EGM2008')

      await click(button(labels.english.gsi))
      expect(note()).toContain('Geospatial Information Authority of Japan')
      expect(note()).toContain('国土地理院')
      expect(note()).toMatch(/no Cesium ion account or token/i)
      expect(note()).toMatch(/no geoid correction/i)
      expect(text()).not.toContain('EGM2008')
    })

    it('labels the alternative 地理院 標高タイル in Japanese, credits 国土地理院 and sends the same request', async () => {
      await openOnlineGround('japanese')

      expect(choices('japanese')).toEqual([labels.japanese.plateau, labels.japanese.gsi])
      expect(chosen('japanese')).toEqual([labels.japanese.plateau])
      await click(button(labels.japanese.gsi))

      expect(note()).toContain('出典：国土地理院')
      expect(note()).toContain('ジオイド補正は行いません')
      expect(field('ground-ion-token')).toBeNull()
      expect(field('ground-geoid')).toBeNull()
      // No English fallback is left in the Japanese panel.
      expect(text()).not.toContain('Terrain source')
      expect(text()).not.toContain('GSI elevation tiles')

      await importGround('doc-a', 'japanese')
      expect(sent('plateau.importGround')).toEqual([GSI_DEFAULT('doc-a')])
    })

    it.each(['english', 'japanese'] as const)('makes no claim in %s that the project height datum is verified', async (language) => {
      await openOnlineGround(language)
      const claims = /T\.P\.|Tokyo Peil|東京湾平均海面|verified|検証済/
      expect(text()).not.toMatch(claims)
      await click(button(labels[language].gsi))
      expect(text()).not.toMatch(claims)
    })

    it.each(['english', 'japanese'] as const)('describes the ground output by the chosen source in %s', async (language) => {
      await openOnlineGround(language)
      const card = () => button(labels[language].ground).textContent ?? ''
      expect(card()).toContain('Cesium Ion')
      await click(button(labels[language].gsi))
      expect(card()).not.toContain('Cesium')
      expect(card()).toContain(language === 'english' ? 'GSI elevation tiles' : '地理院 標高タイル')
    })
  })
})
