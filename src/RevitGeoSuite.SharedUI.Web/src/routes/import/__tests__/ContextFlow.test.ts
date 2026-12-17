import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { get } from 'svelte/store'
import { activeProject, hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import { answerStage } from './contextNavigation'

const sources = import.meta.glob(['/src/routes/import/**/*.svelte', '/src/lib/plateau/*.ts'], {
  query: '?raw', import: 'default', eager: true
}) as Record<string, string>

it('registers every flow fallback in English and Japanese', () => {
  const english = hostStrings('english').strings
  const japanese = hostStrings('japanese').strings
  const keys = new Set<string>()
  for (const source of Object.values(sources)) {
    for (const [, key, fallback] of source.matchAll(/\$t\('(Import\.Flow2\.\w+)', '([^']+)'\)/g)) {
      keys.add(key)
      expect(english[key], key).toBe(fallback)
      expect(japanese[key], key).toMatch(/[぀-ヿ一-鿿]/)
    }
  }
  expect(keys.size).toBeGreaterThan(25)
  for (const strings of [english, japanese]) expect(Object.keys(strings).filter(key => key.startsWith('Import.Flow2.')).sort()).toEqual([...keys].sort())
})

describe('Area → Data → Review → Import', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: () => void
  let flush: () => Promise<void>
  const button = (name: string) => Array.from(target.querySelectorAll('button')).find(b => b.textContent?.trim().startsWith(name))!
  const click = async (name: string) => { button(name).click(); await flush() }
  const ready = async () => {
    web.reply(web.next('readiness.getStatus'), { exportReadiness: { status: 'ready' } })
    await flush()
  }
  const finish = async (method: string, result: unknown) => {
    web.reply(web.next(method), { jobId: method })
    web.event('job.completed', { jobId: method, result })
    await flush()
  }
  async function mountRoute() {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: ImportRoute } = await import('../ImportRoute.svelte')
    flush = async () => { await new Promise(resolve => setTimeout(resolve, 0)); flushSync() }
    target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(ImportRoute, { target })
    cleanup = () => { void unmount(instance); target.remove() }
    flushSync()
    web.reply(web.next('georeference.getCurrentState'), { documentId: 'doc-a', documentTitle: 'Station' })
    await flush()
  }

  beforeEach(async () => {
    vi.resetModules()
    vi.stubGlobal('localStorage', { getItem: () => null, setItem: vi.fn(), removeItem: vi.fn() })
    vi.doMock('$lib/ui/LeafletMap.svelte', async () => await import('./MapStub.svelte'))
    web = installWebView()
    await mountRoute()
    web.reply(web.next('localization.getAll'), hostStrings('english'))
    await flush()
  })
  afterEach(() => { cleanup(); vi.unstubAllGlobals() })

  it('uses one inventory for the badge, verified overlay and overlap, and resumes the active stage after navigation', async () => {
    const { projectSnapshot } = await import('$lib/project/snapshot')
    const { workflow } = await import('$lib/shell')
    const { mapCalls, fireMapEvent } = await import('./MapStub.svelte')
    expect(get(workflow)?.steps.map(step => step.label)).toEqual(['Area', 'Data', 'Review', 'Import'])
    projectSnapshot.set(activeProject())
    await flush()
    web.reply(web.next('plateau.context.inspect'), { documentId: 'doc-a', revision: 7, legacyCount: 12, entries: [
      { entryId: 'a', contextId: 'local', layer: 'building', partition: '53394611/200m/0_0', count: 1, status: 'original' },
      { entryId: 'b', contextId: 'terrain', layer: 'ground', partition: 'project', count: 1, status: 'original' }
    ] })
    await flush()
    expect(button('Manage (2)')).toBeDefined()
    await click('Local PLATEAU Folder')
    await ready()
    const folder = target.querySelector<HTMLInputElement>('#import-folder-path')!
    folder.value = 'synthetic'
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    await click('Scan Folder')
    const tile = (id: string) => ({ id, geometry: { type: 'Polygon', coordinates: [[[139, 35], [140, 35], [140, 36], [139, 35]]] } })
    await finish('plateau.scanFolder', { tiles: [tile('53394611'), tile('53394612')] })
    web.reply(web.next('plateau.selectionContext'), { documentId: 'doc-a', featureTypes: ['Building', 'Sidewalk'], geometryModes: ['LightweightExtrusion'] })
    fireMapEvent('overlayClick', { featureId: '53394611' })
    await flush()
    expect(mapCalls.find(c => c.method === 'showImportedOverlay')?.args[0]).toMatchObject({ features: [{ geometry: tile('').geometry }] })
    await click('Data')
    expect(button('Fast Station Context').getAttribute('aria-pressed')).toBe('true')
    expect(target.textContent).toContain('Not available yet')
    await click('Review')
    expect(target.textContent).toContain('Overlaps existing context: 1')
    expect(target.textContent).toContain('Older / detailed elements: 12')
    expect(web.sent('plateau.context.inspect')).toHaveLength(1)
    await click('Import')
    answerStage(web, 'doc-a', 'Station')
    await flush()
    expect(web.next('plateau.importTiles').payload).toMatchObject({ mode: 'solids', featureTypes: ['Building'] })
    expect(button('Other tools').disabled).toBe(true)
    cleanup()
    await mountRoute()
    await ready()
    expect(get(workflow)?.current).toBe('import')
    await finish('plateau.importTiles', { summary: 'Buildings created.' })
    answerStage(web, 'doc-a', 'Station')
    await flush()
    expect(web.next('plateau.importTiles').payload).toEqual({ mode: 'dxf', documentId: 'doc-a', tileIds: ['53394611'], path: 'synthetic' })
    await finish('plateau.importTiles', { summary: 'Kept one link.' })
    expect(target.textContent).toContain('Buildings created.')
    expect(target.textContent).toContain('Kept one link.')
  })

  it('allows terrain before a catalog or grid selection, enforces GSI limits and sends no grid fields', async () => {
    await click('PLATEAU Online')
    await ready()
    await click('Terrain only')
    const radius = target.querySelector<HTMLInputElement>('#ground-radius')!
    expect(radius.max).toBe('3000')
    for (const value of ['3001', '3000']) {
      radius.value = value
      radius.dispatchEvent(new Event('input', { bubbles: true }))
      await flush()
      expect(button('Review').disabled).toBe(value === '3001')
    }
    await click('Review')
    await click('Import Ground')
    answerStage(web, 'doc-a', 'Station')
    await flush()
    expect(web.next('plateau.importGround').payload).toEqual({ source: 'gsi', documentId: 'doc-a', radiusMeters: 3000, gridSpacingMeters: 10 })
    expect(web.sent('plateau.onlineGrids')).toHaveLength(0)
  })

  it('blocks Draco-dependent outputs and allows partial linework with an explicit warning', async () => {
    await click('PLATEAU Online')
    await ready()
    await finish('plateau.onlineCatalog', { documentId: 'doc-a', dracoAvailable: false, dracoMessage: 'No decoder',
      areas: [{ code: '13101', displayLabel: 'Synthetic City', hasBuildings: true, searchTokens: '' }] })
    await click('Synthetic City')
    await finish('plateau.onlineGrids', { grids: [{ id: '53394611', areaCodes: ['13101'] }] })
    await click('All')
    await click('Data')
    expect(button('Review').disabled).toBe(true)
    await click('Underground Coordination')
    expect(target.textContent).toContain('leaves existing links unchanged')
    expect(button('Review').disabled).toBe(true)
    Array.from(target.querySelectorAll('label')).find(l => l.textContent?.includes('Buildings'))!.querySelector('input')!.click()
    await flush()
    expect(button('Review').disabled).toBe(false)
    expect(target.textContent).toContain('Custom')
  })

  it.each(['OSM Buildings', 'Local GIS files', 'Unit floors from GIS', 'Vertical circulation', 'Station shell'])('opens %s from the same shallow switcher', async label => {
    await click('Other tools')
    await click(label)
    await ready()
    expect(target.textContent).toContain(label)
    if (label !== 'OSM Buildings') expect(web.sent('gisStandard.templateReadiness')).toHaveLength(1)
    else expect(target.textContent).toContain('Cesium')
  })
})
