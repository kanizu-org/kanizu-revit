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
import { activeProject, hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import type { MapCall } from './MapStub.svelte'

// Synthetic data only: two made-up sources, no path, file name or element id.
function entry(entryId: string, contextId: string, layer: string, partition: string, count: number, status: string) {
  return { entryId, contextId, layer, partition, count, status }
}
const SOURCE_A = 'Synthetic City 99101 (2024)'
const SOURCE_B = 'Synthetic Town 99102 (2023)'
const ENTRIES = [
  entry('e-1', SOURCE_A, 'Buildings', '53394611', 128, 'original'),
  entry('e-2', SOURCE_A, 'Buildings', '53394612', 1, 'copy'),
  entry('e-3', SOURCE_A, 'Terrain', '53394611', 1, 'original'),
  entry('e-4', SOURCE_B, 'Roads', '53394621', 17, 'ambiguous'),
  entry('e-5', SOURCE_B, 'Roads', '', 2, 'unreadable')
]
function inventory(documentId = 'doc-a', revision = 7, entries: unknown[] = ENTRIES, legacyCount = 0) {
  return { documentId, revision, entries, legacyCount }
}

function cell(id: string, west: number, south: number) {
  const east = west + 0.0125
  const north = south + 1 / 120
  return { id, geometry: { type: 'Polygon', coordinates: [[[west, south], [east, south], [east, north], [west, north], [west, south]]] } }
}
const TILES = [cell('c00', 139.75, 35.675), cell('c10', 139.7625, 35.675)]
const FOLDER = 'C:\\Synthetic\\plateau'

/** The only methods Manage may post. */
const MANAGE_METHODS = ['project.getSnapshot', 'plateau.context.inspect', 'plateau.context.select']
/** Every method that changes a model, downloads data, writes files or stops a job. */
const ACTIONS = ['plateau.importTiles', 'plateau.importGround', 'plateau.onlineImport', 'plateau.ckanDownload', 'plateau.ckanDownloadCheck', 'plateau.scanFolder', 'osm.importBuildings', 'job.cancel', 'dialog.openFolder']

describe('Manage PLATEAU context', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let mapCalls: MapCall[]
  let fireMapEvent: (type: 'overlayClick' | 'overlayRectangleSelect' | 'areaClick', detail: unknown) => void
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

  // ─── Driving the page ─────────────────────────────────────────────────────
  const all = <T extends HTMLElement>(selector: string, root: ParentNode = target) => Array.from(root.querySelectorAll<T>(selector))
  const labelled = (b: HTMLElement, label: string | RegExp) => (typeof label === 'string' ? b.textContent?.trim() === label : label.test(b.textContent?.trim() ?? ''))
  const button = (label: string | RegExp, root: ParentNode = target) => {
    const found = all<HTMLButtonElement>('button', root).find((b) => labelled(b, label))
    if (!found) throw new Error(`no button ${label}; have: ${all('button', root).map((b) => b.textContent?.trim()).join(' | ')}`)
    return found
  }
  const hasButton = (label: string, root: ParentNode = target) => all('button', root).some((b) => labelled(b, label))
  const click = async (element: HTMLElement) => {
    element.click()
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const posted = (methods: string[]) => web.posted.map((message) => message.method).filter((method) => methods.includes(method))
  const unanswered = (method: string) => {
    try {
      web.next(method)
      return true
    } catch {
      return false
    }
  }

  // ─── The drawer ───────────────────────────────────────────────────────────
  const drawer = () => target.querySelector<HTMLDialogElement>('dialog[data-manage]')
  const isOpen = () => !!drawer()?.open
  const shown = () => drawer()?.textContent?.replace(/\s+/g, ' ').trim() ?? ''
  const inDrawer = (label: string | RegExp) => button(label, drawer()!)
  const rows = () => all<HTMLLIElement>('li[data-entry]', drawer()!)
  const row = (entryId: string) => {
    const found = rows().find((item) => item.dataset.entry === entryId)
    if (!found) throw new Error(`no entry ${entryId}; have: ${rows().map((item) => item.dataset.entry).join(', ')}`)
    return found
  }
  const groups = () => all('section[data-group] h3', drawer()!).map((heading) => heading.textContent?.replace(/\s+/g, ' ').trim())
  const selectButtons = () => all<HTMLButtonElement>('li[data-entry] button', drawer()!)
  const pressEscape = async () => {
    drawer()!.dispatchEvent(new Event('cancel', { cancelable: true }))
    await flush()
  }

  async function answerSnapshot(snapshot: unknown = activeProject()) {
    web.reply(web.next('project.getSnapshot'), snapshot)
    await flush()
  }
  async function answerInspect(reply: unknown = inventory()) {
    web.reply(web.next('plateau.context.inspect'), reply)
    await flush()
  }
  async function openManage() {
    await click(button(/^Manage(?: \(\d+\))?$/))
  }
  /** Manage opened and its inventory answered: the list is on screen. */
  async function openInventory(reply: unknown = inventory(), snapshot: unknown = activeProject()) {
    await openManage()
    await answerSnapshot(snapshot)
    await answerInspect(reply)
  }
  async function selectEntry(entryId: string) {
    await click(button('Select in Revit', row(entryId)))
  }
  async function answerSelect(reply: unknown) {
    web.reply(web.next('plateau.context.select'), reply)
    await flush()
  }

  // ─── The page around it ───────────────────────────────────────────────────
  async function finishJob(method: string, result: unknown) {
    const jobId = `job-${nextJob++}`
    web.reply(web.next(method), { jobId })
    await flush()
    web.event('job.completed', { jobId, result })
    await flush()
    await flush()
  }

  async function openImport(language: MockLanguage = 'english') {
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
    if (index >= 2) await click(button('Other tools…'))
    await click(all<HTMLButtonElement>('ul button')[index >= 2 ? index - 2 : index])
    web.reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await flush()
  }

  /** Local folder options: the PLATEAU source view. */
  async function openLocalOptions(language: MockLanguage = 'english') {
    await openImport(language)
    await chooseSource(0)
  }

  /** Local folder, scanned: the PLATEAU selection view. */
  async function openLocalSelection(language: MockLanguage = 'english') {
    await openLocalOptions(language)
    const folder = target.querySelector<HTMLInputElement>('#import-folder-path')!
    folder.value = FOLDER
    folder.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
    await finishJob('plateau.scanFolder', { tiles: TILES })
    await openSingleOutput(target, flush)
    web.reply(web.next('plateau.selectionContext'), { documentId: 'doc-a', featureTypes: ['Building'], geometryModes: ['LightweightExtrusion'] })
    await flush()
  }

  const selectedOnMap = () => {
    const draws = mapCalls.filter((call) => call.method === 'showFeatureSelectionOverlay')
    const drawn = JSON.parse(draws[draws.length - 1].args[0] as string) as { features: { properties: { featureId: string; isSelected: boolean } }[] }
    return drawn.features.filter((feature) => feature.properties.isSelected).map((feature) => feature.properties.featureId)
  }

  // ─── Entry points ─────────────────────────────────────────────────────────
  describe('guided refresh', () => {
    it.each([
      ['local', 'sidewalk', '53394611/200m/-1_2', 'local', 'solids'],
      ['local', 'dxf', 'grid:53394611|shared', 'local', 'dxf'],
      ['online', 'dxf', 'grid:53394611-13101|shared', 'online', 'dxf'],
      ['terrain', 'ground', 'project', 'online', 'ground']
    ] as const)('seeds %s %s from the partition without starting an import', async (contextId, layer, partition, source, output) => {
      await openLocalOptions()
      const link = layer === 'dxf'
      const item = { ...entry('seed', contextId, layer, partition, 1, 'original'),
        representation: link ? 'linked-dxf' : layer === 'ground' ? 'ground' : 'embedded', linkStatus: link ? 'loaded' : null,
        isProtected: false, protectionReasons: [], supportedActions: ['select', 'refresh', 'remove'] }
      await openInventory(inventory('doc-a', 7, [item]))
      await click(inDrawer('Refresh'))
      expect(isOpen()).toBe(false)
      expect(target.textContent).toContain('Guided re-import')
      const { contextDraft } = await import('$lib/plateau/contextDraft')
      const { get } = await import('svelte/store')
      const draft = get(contextDraft)
      expect(draft.sourceMode).toBe(source)
      expect(draft.options[output]).toBe(true)
      expect(draft.folderPath).toBe('')
      expect([...draft.selectedTiles]).toEqual(layer === 'ground' ? [] : ['53394611'])
      if (contextId === 'online') expect([...draft.municipalities]).toEqual(['13101'])
      if (layer === 'ground') expect(target.textContent).toContain('does not store the previous terrain source')
      expect(posted(['plateau.importTiles', 'plateau.onlineImport', 'plateau.importGround'])).toEqual([])
    })
  })

  describe('entry points', () => {
    it('offers Manage on the PLATEAU source views and nowhere it does not belong', async () => {
      await openImport()
      expect(hasButton('Manage')).toBe(true)

      await chooseSource(0)
      expect(hasButton('Manage')).toBe(true)
      // Nothing is read until the user asks.
      expect(posted(MANAGE_METHODS)).toEqual([])

      await click(button('Back'))
      await chooseSource(1)
      expect(hasButton('Manage')).toBe(true)

      await click(button('Back'))
      await chooseSource(2)
      expect(hasButton('Manage')).toBe(false)
    })

    it('offers Manage on the selection view and not while a scan or an import runs', async () => {
      await openLocalOptions()
      const folder = target.querySelector<HTMLInputElement>('#import-folder-path')!
      folder.value = FOLDER
      folder.dispatchEvent(new Event('input', { bubbles: true }))
      await flush()
      await click(all<HTMLButtonElement>('button').filter((b) => !b.disabled).at(-2)!)
      expect(hasButton('Manage')).toBe(false)

      await finishJob('plateau.scanFolder', { tiles: TILES })
      await openSingleOutput(target, flush)
      expect(hasButton('Manage')).toBe(true)
      expect(posted(MANAGE_METHODS)).toEqual([])

      web.reply(web.next('plateau.selectionContext'), { documentId: 'doc-a', featureTypes: ['Building'], geometryModes: ['LightweightExtrusion'] })
      await flush()
      fireMapEvent('overlayClick', { featureId: 'c00' })
      await flush()
      await throughReview(target, flush)
      await click(button('Import Selected Tiles'))
      answerStage(web, 'doc-a', 'Station A.rvt')
      await flush()
      expect(sent('plateau.importTiles')).toHaveLength(1)
      expect(hasButton('Manage')).toBe(false)
    })

    it('names the button for what it manages', async () => {
      await openLocalOptions()
      const manage = button('Manage')
      const described = manage.getAttribute('aria-describedby')
      expect(described).toBeTruthy()
      expect(document.getElementById(described!)?.textContent?.trim()).toBe('PLATEAU context in this project')
    })
  })

  // ─── Opening ──────────────────────────────────────────────────────────────
  describe('opening', () => {
    it('reads the snapshot identity, then the inventory once, and shows a loading state meanwhile', async () => {
      await openLocalOptions()
      await openManage()

      expect(isOpen()).toBe(true)
      expect(drawer()!.getAttribute('aria-labelledby')).toBeTruthy()
      expect(document.getElementById(drawer()!.getAttribute('aria-labelledby')!)?.textContent?.trim()).toBe('Manage PLATEAU context')
      expect(shown()).toContain('Reading the PLATEAU context in this project…')
      expect(sent('project.getSnapshot')).toEqual([{}])
      expect(sent('plateau.context.inspect')).toEqual([])

      await answerSnapshot(activeProject('doc-a', 7))
      expect(sent('plateau.context.inspect')).toEqual([{ documentId: 'doc-a', revision: 7 }])
      expect(shown()).toContain('Reading the PLATEAU context in this project…')
      // The number of entries is not known yet.
      expect(shown()).not.toMatch(/\d+ entr/)

      await answerInspect()
      expect(shown()).not.toContain('Reading the PLATEAU context')
      expect(shown()).toContain('5 entries')
      expect(shown()).toContain('Station.rvt')
      expect(sent('project.getSnapshot')).toHaveLength(1)
      expect(sent('plateau.context.inspect')).toHaveLength(1)
      expect(posted(ACTIONS)).toEqual([])
    })

    it('says one entry in the singular', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, ENTRIES.slice(0, 1)))
      expect(shown()).toContain('1 entry')
      expect(shown()).not.toContain('1 entries')
    })

    it('uses the latest project and revision on a second opening', async () => {
      await openLocalOptions()
      await openInventory()
      await click(inDrawer('Close'))
      expect(isOpen()).toBe(false)

      web.event('project.changed', { documentId: 'doc-a', revision: 9 })
      await flush()
      await openManage()
      // Nothing from the first opening is shown while the second one loads.
      expect(rows()).toEqual([])
      expect(shown()).toContain('Reading the PLATEAU context in this project…')
      await answerSnapshot(activeProject('doc-a', 9))
      expect(sent('plateau.context.inspect')).toEqual([{ documentId: 'doc-a', revision: 7 }, { documentId: 'doc-a', revision: 9 }])
      await answerInspect(inventory('doc-a', 9, ENTRIES.slice(0, 2)))
      expect(shown()).toContain('2 entries')

      await click(inDrawer('Close'))
      web.event('document.changed', { documentId: 'doc-b' })
      await flush()
      await openManage()
      await answerSnapshot(activeProject('doc-b', 2, { title: 'Station B.rvt' }))
      expect(sent('plateau.context.inspect').at(-1)).toEqual({ documentId: 'doc-b', revision: 2 })
    })

    it('moves focus into the drawer and back to Manage on close, by button or by Escape', async () => {
      await openLocalOptions()
      const manage = button('Manage')
      manage.focus()
      await openManage()
      expect(drawer()!.contains(document.activeElement)).toBe(true)

      await answerSnapshot()
      await answerInspect()
      await click(inDrawer('Close'))
      expect(isOpen()).toBe(false)
      expect(document.activeElement).toBe(button('Manage (5)'))

      await openManage()
      expect(drawer()!.contains(document.activeElement)).toBe(true)
      await pressEscape()
      expect(isOpen()).toBe(false)
      expect(document.activeElement).toBe(button('Manage (5)'))
    })

    it('keeps the grid selection and the import controls in place when it closes', async () => {
      await openLocalSelection()
      fireMapEvent('overlayClick', { featureId: 'c10' })
      await flush()
      await click(button(/^2D basemap \(DXF\)/))
      expect(selectedOnMap()).toEqual(['c10'])

      await openInventory()
      await selectEntry('e-1')
      await answerSelect({ documentId: 'doc-a', revision: 7, selectedCount: 128 })
      await click(inDrawer('Close'))

      expect(selectedOnMap()).toEqual(['c10'])
      expect(all('[role="radio"][aria-checked="true"]').map((radio) => radio.textContent?.trim()).some((label) => label?.startsWith('2D basemap (DXF)'))).toBe(true)
      expect(button('Review').disabled).toBe(false)
      expect(sent('plateau.selectionContext')).toHaveLength(1)
      expect(posted(ACTIONS)).toEqual(['plateau.scanFolder'])
    })
  })

  // ─── The list ─────────────────────────────────────────────────────────────
  describe('the list', () => {
    it('groups entries by source and layer, in the order Revit sent them', async () => {
      await openLocalOptions()
      await openInventory()

      expect(groups()).toEqual([`${SOURCE_A} · Buildings`, `${SOURCE_A} · Terrain`, `${SOURCE_B} · Roads`])
      expect(rows().map((item) => item.dataset.entry)).toEqual(['e-1', 'e-2', 'e-3', 'e-4', 'e-5'])
      expect(row('e-1').textContent).toContain('53394611')
      expect(row('e-1').textContent).toContain('128 elements')
      expect(row('e-1').textContent).toContain('Original')
      expect(row('e-2').textContent).toContain('1 element')
      expect(row('e-2').textContent).not.toContain('1 elements')
      expect(row('e-2').textContent).toContain('Copy')
      expect(row('e-4').textContent).toContain('Uncertain')
      expect(row('e-5').textContent).toContain('Unreadable')
      expect(row('e-5').textContent).toContain('Unnamed partition')
    })

    it('joins entries of one source and layer that arrive apart', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [ENTRIES[0], ENTRIES[3], ENTRIES[1]]))
      expect(groups()).toEqual([`${SOURCE_A} · Buildings`, `${SOURCE_B} · Roads`])
      expect(rows().map((item) => item.dataset.entry)).toEqual(['e-1', 'e-2', 'e-4'])
    })

    it('explains that the status is about ownership only, how to update, and what Select in Revit does', async () => {
      await openLocalOptions()
      await openInventory()

      expect(shown()).toContain('Status describes ownership only. An original can still have edits that prevent it from being replaced.')
      expect(shown()).toContain('To update an area, close Manage and import the same area again.')
      expect(shown()).toContain('Select in Revit replaces the current Revit selection with the elements of one entry. Visibility and the model stay as they are.')
      // No promise for protected data, and no way to delete.
      expect(shown()).toContain('edited or protected elements can stay as they are')
      expect(shown()).not.toMatch(/delete|remove|refresh/i)
      expect(all('button', drawer()!).map((b) => b.textContent?.trim()).filter((label) => label && !['Select in Revit', 'Inspect again', 'Close'].includes(label))).toEqual([])
    })

    it('shows text from the document as plain text', async () => {
      await openLocalOptions()
      const hostile = '<img src=x onerror="window.__hit = 1"><b>bold</b>'
      await openInventory(inventory('doc-a', 7, [entry('e-x', hostile, '<script>window.__hit = 1</script>', '<i>part</i>', 3, 'original')]), activeProject('doc-a', 7, { title: '<u>Station</u>.rvt' }))

      expect(drawer()!.querySelector('img, b, i, u, script')).toBeNull()
      expect(shown()).toContain(hostile)
      expect(shown()).toContain('<i>part</i>')
      expect(shown()).toContain('<u>Station</u>.rvt')
      expect((window as unknown as { __hit?: number }).__hit).toBeUndefined()
    })

    it('surfaces an unrecognized status and unknown fields without assuming an owner', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [entry('e-u', '', '', '', 6, 'adopted'), entry('e-v', '', '', 'p-2', 1, '')]))

      expect(groups()).toEqual(['Unknown source · Unknown layer'])
      expect(row('e-u').textContent).toContain('Unrecognized status: adopted')
      expect(row('e-u').textContent).toContain('Unnamed partition')
      expect(row('e-u').textContent).not.toMatch(/Original|Copy|Uncertain|Unreadable/)
      expect(row('e-v').textContent).toContain('Unknown status')
      expect(row('e-v').textContent).not.toMatch(/Original|Copy|Uncertain|Unreadable/)
    })

    it('reports unverified older elements apart from the entries, with no ownership and no action', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, ENTRIES.slice(0, 1), 14))

      const legacy = drawer()!.querySelector<HTMLElement>('[data-legacy]')!
      expect(legacy.textContent).toContain('Older PLATEAU elements')
      expect(legacy.textContent).toContain('14 elements')
      expect(legacy.textContent).toContain('ownership is not verified')
      expect(legacy.querySelector('button')).toBeNull()
      expect(legacy.textContent).not.toMatch(/Original|Copy|Uncertain|Unreadable/)
      expect(legacy.querySelector('li[data-entry]')).toBeNull()
      // The older elements are not counted as entries.
      expect(shown()).toContain('1 entry')
      expect(selectButtons()).toHaveLength(1)
    })

    it('shows older elements alone when there is no current entry', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [], 1))
      expect(shown()).toContain('0 entries')
      expect(drawer()!.querySelector('[data-legacy]')?.textContent).toContain('1 element ')
      expect(shown()).not.toContain('This project has no PLATEAU context yet.')
    })

    it('shows the list in Japanese', async () => {
      await openLocalOptions('japanese')
      await click(button('管理'))
      expect(shown()).toContain('このプロジェクトの PLATEAU コンテキストを読み込んでいます…')
      await answerSnapshot()
      await answerInspect(inventory('doc-a', 7, ENTRIES, 3))

      expect(document.getElementById(drawer()!.getAttribute('aria-labelledby')!)?.textContent?.trim()).toBe('PLATEAU コンテキストの管理')
      expect(shown()).toContain('5 件')
      expect(row('e-1').textContent).toContain('128 要素')
      expect(row('e-1').textContent).toContain('オリジナル')
      expect(row('e-2').textContent).toContain('コピー')
      expect(hasButton('Revit で選択', row('e-1'))).toBe(true)
      expect(hasButton('再確認', drawer()!)).toBe(true)
      expect(hasButton('閉じる', drawer()!)).toBe(true)
      // No English sentence is left in the Japanese drawer, apart from the document's own text.
      expect(shown()).not.toMatch(/Status describes|To update|Select in Revit|Older PLATEAU|entries|elements/)
    })
  })

  // ─── States ───────────────────────────────────────────────────────────────
  describe('states', () => {
    it('shows an empty state when the project has no context', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [], 0))

      expect(shown()).toContain('This project has no PLATEAU context yet.')
      expect(shown()).toContain('0 entries')
      expect(rows()).toEqual([])
      expect(drawer()!.querySelector('[data-legacy]')).toBeNull()
      expect(drawer()!.querySelector('[role="alert"]')).toBeNull()
    })

    it('shows the no-project state without asking for an inventory', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot({ state: 'none', revision: 0 })

      expect(shown()).toContain('No project is open')
      expect(sent('plateau.context.inspect')).toEqual([])
      expect(shown()).not.toMatch(/\d+ entr/)

      // A recheck starts from the snapshot again.
      await click(inDrawer('Inspect again'))
      await answerSnapshot()
      expect(sent('plateau.context.inspect')).toEqual([{ documentId: 'doc-a', revision: 7 }])
      await answerInspect()
      expect(shown()).toContain('5 entries')
    })

    it('translates the no-project refusal', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot()
      web.fail(web.next('plateau.context.inspect'), 'PLATEAU_CONTEXT_NO_PROJECT', 'Synthetic host text')
      await flush()

      expect(shown()).toContain('No project is open')
      expect(shown()).not.toContain('Synthetic host text')
      expect(rows()).toEqual([])
    })

    it('translates the stale refusal and offers a fresh inspection', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot()
      web.fail(web.next('plateau.context.inspect'), 'PLATEAU_CONTEXT_STALE', 'Synthetic host text')
      await flush()

      expect(shown()).toContain('The project changed')
      expect(shown()).not.toContain('Synthetic host text')
      expect(rows()).toEqual([])

      await click(inDrawer('Inspect again'))
      await answerSnapshot(activeProject('doc-a', 8))
      expect(sent('plateau.context.inspect').at(-1)).toEqual({ documentId: 'doc-a', revision: 8 })
      await answerInspect(inventory('doc-a', 8))
      expect(shown()).toContain('5 entries')
      expect(shown()).not.toContain('The project changed')
    })

    it('translates the unavailable refusal as an error with a recheck', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot()
      web.fail(web.next('plateau.context.inspect'), 'PLATEAU_CONTEXT_UNAVAILABLE', 'Synthetic host text')
      await flush()

      expect(drawer()!.querySelector('[role="alert"]')?.textContent).toContain('Revit cannot list the PLATEAU context right now.')
      expect(shown()).not.toContain('Synthetic host text')
      expect(inDrawer('Inspect again').disabled).toBe(false)
    })

    it('shows an error when the snapshot or the inventory fails for any other reason', async () => {
      await openLocalOptions()
      await openManage()
      web.fail(web.next('project.getSnapshot'), 'HANDLER_ERROR', 'Synthetic host failure C:\\Synthetic\\secret.rvt')
      await flush()
      expect(drawer()!.querySelector('[role="alert"]')?.textContent).toContain('The PLATEAU context could not be read.')
      expect(shown()).not.toContain('secret')
      expect(sent('plateau.context.inspect')).toEqual([])

      await click(inDrawer('Inspect again'))
      await answerSnapshot()
      web.fail(web.next('plateau.context.inspect'), 'HANDLER_ERROR', 'Synthetic host failure C:\\Synthetic\\secret.rvt')
      await flush()
      expect(drawer()!.querySelector('[role="alert"]')?.textContent).toContain('The PLATEAU context could not be read.')
      expect(shown()).not.toContain('secret')
    })

    it.each([
      ['no reply', null],
      ['entries that are not a list', { documentId: 'doc-a', revision: 7, entries: 'none', legacyCount: 0 }],
      ['an entry without an id', inventory('doc-a', 7, [entry('', SOURCE_A, 'Buildings', 'p', 1, 'original')])],
      ['a repeated entry id', inventory('doc-a', 7, [ENTRIES[0], ENTRIES[0]])],
      ['a count that is not a whole number', inventory('doc-a', 7, [entry('e-1', SOURCE_A, 'Buildings', 'p', 1.5, 'original')])],
      ['a negative legacy count', inventory('doc-a', 7, ENTRIES, -1)],
      ['a display field that is not text', inventory('doc-a', 7, [{ ...ENTRIES[0], layer: 4 }])]
    ])('shows an error, not a guess, for %s', async (_name, reply) => {
      await openLocalOptions()
      await openInventory(reply)
      expect(drawer()!.querySelector('[role="alert"]')?.textContent).toContain('The PLATEAU context could not be read.')
      expect(rows()).toEqual([])
      expect(shown()).not.toMatch(/\d+ entr/)
    })

    it.each([
      ['another project', inventory('doc-b', 7)],
      ['another revision', inventory('doc-a', 8)]
    ])('refuses an inventory that answers for %s', async (_name, reply) => {
      await openLocalOptions()
      await openInventory(reply)
      expect(shown()).toContain('The project changed')
      expect(rows()).toEqual([])
    })
  })

  // ─── Select in Revit ──────────────────────────────────────────────────────
  describe('Select in Revit', () => {
    it('sends the entry with the inventory identity and reports what Revit selected', async () => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-4')

      expect(sent('plateau.context.select')).toEqual([{ documentId: 'doc-a', revision: 7, entryId: 'e-4' }])
      expect(row('e-4').querySelector('[role="status"]')).toBeNull()

      await answerSelect({ documentId: 'doc-a', revision: 7, selectedCount: 17 })
      expect(row('e-4').querySelector('[role="status"]')?.textContent).toContain('17 elements selected in Revit.')
      expect(drawer()!.querySelector('[role="alert"]')).toBeNull()
      expect(isOpen()).toBe(true)
      expect(posted(ACTIONS)).toEqual([])
      expect(web.posted.map((message) => message.method).filter((method) => method.startsWith('plateau.context.') || method === 'project.getSnapshot')).toEqual(['project.getSnapshot', 'plateau.context.inspect', 'plateau.context.select'])
    })

    it('allows one request at a time', async () => {
      await openLocalOptions()
      await openManage()
      // While the inventory loads, a recheck cannot start a second read.
      expect(inDrawer('Inspect again').disabled).toBe(true)
      await answerSnapshot()
      expect(inDrawer('Inspect again').disabled).toBe(true)
      await answerInspect()
      expect(inDrawer('Inspect again').disabled).toBe(false)

      await selectEntry('e-1')
      expect(selectButtons().every((b) => b.disabled)).toBe(true)
      expect(inDrawer('Inspect again').disabled).toBe(true)
      for (const b of selectButtons()) b.click()
      inDrawer('Inspect again').click()
      await flush()
      expect(sent('plateau.context.select')).toHaveLength(1)
      expect(sent('project.getSnapshot')).toHaveLength(1)

      await answerSelect({ documentId: 'doc-a', revision: 7, selectedCount: 128 })
      expect(selectButtons().every((b) => !b.disabled)).toBe(true)

      // The outcome of one entry is replaced by the next one's.
      await selectEntry('e-2')
      expect(drawer()!.querySelectorAll('li[data-entry] [role="status"]')).toHaveLength(0)
      await answerSelect({ documentId: 'doc-a', revision: 7, selectedCount: 1 })
      expect(row('e-2').querySelector('[role="status"]')?.textContent).toContain('1 element selected in Revit.')
      expect(row('e-1').querySelector('[role="status"]')).toBeNull()
    })

    it.each([
      ['a failure', (w: WebView) => w.fail(w.next('plateau.context.select'), 'HANDLER_ERROR', 'Synthetic host failure'), 'Revit did not confirm the selection.'],
      ['an unavailable refusal', (w: WebView) => w.fail(w.next('plateau.context.select'), 'PLATEAU_CONTEXT_UNAVAILABLE', 'Synthetic host text'), 'Revit cannot select these elements right now.'],
      ['a reply without a count', (w: WebView) => w.reply(w.next('plateau.context.select'), { documentId: 'doc-a', revision: 7 }), 'Revit did not confirm the selection.'],
      ['a reply that selected nothing', (w: WebView) => w.reply(w.next('plateau.context.select'), { documentId: 'doc-a', revision: 7, selectedCount: 0 }), 'Revit selected no elements for this entry.']
    ])('never reports %s as a success', async (_name, answer, message) => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      answer(web)
      await flush()

      expect(row('e-1').querySelector('[role="alert"]')?.textContent).toContain(message)
      expect(shown()).not.toContain('selected in Revit.')
      expect(shown()).not.toContain('Synthetic host')
      expect(drawer()!.querySelector('li[data-entry] [role="status"]')).toBeNull()
      // The list stays, so the user can try again or inspect again.
      expect(rows()).toHaveLength(5)
      expect(selectButtons().every((b) => !b.disabled)).toBe(true)
      expect(inDrawer('Inspect again').disabled).toBe(false)
    })

    it.each([
      ['a stale refusal', (w: WebView) => w.fail(w.next('plateau.context.select'), 'PLATEAU_CONTEXT_STALE', 'Synthetic host text')],
      ['a reply for another revision', (w: WebView) => w.reply(w.next('plateau.context.select'), { documentId: 'doc-a', revision: 8, selectedCount: 128 })],
      ['a reply for another project', (w: WebView) => w.reply(w.next('plateau.context.select'), { documentId: 'doc-b', revision: 7, selectedCount: 128 })]
    ])('clears the list on %s', async (_name, answer) => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      answer(web)
      await flush()

      expect(shown()).toContain('The project changed')
      expect(shown()).not.toContain('selected in Revit.')
      expect(rows()).toEqual([])
      expect(inDrawer('Inspect again').disabled).toBe(false)
    })

    it('shows the no-project state when Revit refuses a selection for lack of a project', async () => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      web.fail(web.next('plateau.context.select'), 'PLATEAU_CONTEXT_NO_PROJECT', 'Synthetic host text')
      await flush()
      expect(shown()).toContain('No project is open')
      expect(rows()).toEqual([])
    })
  })

  // ─── Stale guards ─────────────────────────────────────────────────────────
  describe('when the model changes', () => {
    it('refuses stale actions after a revision change and offers a fresh inspection', async () => {
      await openLocalOptions()
      await openInventory()

      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()

      expect(shown()).toContain('The project changed')
      expect(rows()).toEqual([])
      expect(selectButtons()).toEqual([])
      expect(shown()).not.toMatch(/\d+ entr/)
      // Nothing is read again until the user asks.
      expect(sent('project.getSnapshot')).toHaveLength(1)
      expect(drawer()!.contains(document.activeElement)).toBe(true)

      await click(inDrawer('Inspect again'))
      await answerSnapshot(activeProject('doc-a', 8))
      await answerInspect(inventory('doc-a', 8, ENTRIES.slice(0, 3)))
      expect(shown()).toContain('3 entries')
      await selectEntry('e-3')
      expect(sent('plateau.context.select')).toEqual([{ documentId: 'doc-a', revision: 8, entryId: 'e-3' }])
    })

    it('keeps the list for a revision it already has', async () => {
      await openLocalOptions()
      await openInventory()
      web.event('project.changed', { documentId: 'doc-a', revision: 7 })
      web.event('project.changed', { documentId: 'doc-a', revision: 6 })
      web.event('document.changed', { documentId: 'doc-a', documentTitle: 'Station A renamed.rvt' })
      await flush()
      expect(rows()).toHaveLength(5)
      expect(shown()).not.toContain('The project changed')
    })

    it('clears the inventory when another project becomes active', async () => {
      await openLocalOptions()
      await openInventory()

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      expect(shown()).toContain('The active project changed')
      expect(shown()).not.toContain('Station.rvt')
      expect(rows()).toEqual([])
      expect(sent('project.getSnapshot')).toHaveLength(1)

      await click(inDrawer('Inspect again'))
      await answerSnapshot(activeProject('doc-b', 3, { title: 'Station B.rvt' }))
      expect(sent('plateau.context.inspect').at(-1)).toEqual({ documentId: 'doc-b', revision: 3 })
    })

    it('clears the inventory when a project change is announced by its revision event', async () => {
      await openLocalOptions()
      await openInventory()
      web.event('project.changed', { documentId: 'doc-b', revision: 1 })
      await flush()
      expect(shown()).toContain('The active project changed')
      expect(rows()).toEqual([])
    })

    it('shows the no-project state when the project closes', async () => {
      await openLocalOptions()
      await openInventory()
      web.event('document.changed', { documentId: '', documentTitle: '' })
      await flush()
      expect(shown()).toContain('No project is open')
      expect(rows()).toEqual([])
    })

    it('drops a snapshot that arrives after a project switch', async () => {
      await openLocalOptions()
      await openManage()
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      expect(shown()).toContain('The active project changed')

      // The late snapshot of the first read must not start an inventory.
      await answerSnapshot(activeProject('doc-a', 7))
      expect(sent('plateau.context.inspect')).toEqual([])
      expect(shown()).toContain('The active project changed')
      expect(inDrawer('Inspect again').disabled).toBe(false)
    })

    it('drops an inventory that arrives after a project switch', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot(activeProject('doc-a', 7))
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      await answerInspect(inventory('doc-a', 7))
      expect(rows()).toEqual([])
      expect(shown()).toContain('The active project changed')
      expect(shown()).not.toMatch(/\d+ entr/)
    })

    it('drops an inventory that arrives after a revision change', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot(activeProject('doc-a', 7))
      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()
      expect(shown()).toContain('The project changed')

      await answerInspect(inventory('doc-a', 7))
      expect(rows()).toEqual([])
      expect(shown()).toContain('The project changed')
    })

    it('drops a late inventory once a fresh inspection has started, and shows only the fresh one', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot(activeProject('doc-a', 7))
      const first = web.next('plateau.context.inspect')
      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()
      await click(inDrawer('Inspect again'))
      await answerSnapshot(activeProject('doc-a', 8))

      web.reply(first, inventory('doc-a', 7, ENTRIES.slice(0, 1)))
      await flush()
      expect(rows()).toEqual([])
      expect(shown()).toContain('Reading the PLATEAU context in this project…')
      expect(inDrawer('Inspect again').disabled).toBe(true)

      await answerInspect(inventory('doc-a', 8, ENTRIES.slice(0, 2)))
      expect(rows().map((item) => item.dataset.entry)).toEqual(['e-1', 'e-2'])
    })

    it('drops a selection reply that arrives after a revision change', async () => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()

      await answerSelect({ documentId: 'doc-a', revision: 7, selectedCount: 128 })
      expect(shown()).not.toContain('selected in Revit.')
      expect(shown()).toContain('The project changed')
      expect(inDrawer('Inspect again').disabled).toBe(false)
    })

    it('drops a failed selection that arrives after a project switch', async () => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      web.fail(web.next('plateau.context.select'), 'HANDLER_ERROR', 'Synthetic host failure')
      await flush()
      expect(shown()).toContain('The active project changed')
      expect(drawer()!.querySelector('li[data-entry]')).toBeNull()
      expect(shown()).not.toContain('Revit did not confirm')
    })
  })

  // ─── Close, reopen and unmount ────────────────────────────────────────────
  describe('late replies', () => {
    it('drops a snapshot and an inventory that arrive after close', async () => {
      await openLocalOptions()
      await openManage()
      const snapshot = web.next('project.getSnapshot')
      await click(inDrawer('Close'))
      web.reply(snapshot, activeProject('doc-a', 7))
      await flush()
      expect(sent('plateau.context.inspect')).toEqual([])
      expect(isOpen()).toBe(false)

      await openManage()
      await answerSnapshot(activeProject('doc-a', 7))
      const inspect = web.next('plateau.context.inspect')
      await pressEscape()
      web.reply(inspect, inventory())
      await flush()
      expect(isOpen()).toBe(false)
      expect(drawer()?.querySelector('li[data-entry]') ?? null).toBeNull()
    })

    it('shows only the second opening when the first inventory arrives after a close and reopen', async () => {
      await openLocalOptions()
      await openManage()
      await answerSnapshot(activeProject('doc-a', 7))
      const first = web.next('plateau.context.inspect')
      await click(inDrawer('Close'))

      await openManage()
      expect(sent('project.getSnapshot')).toHaveLength(2)
      web.reply(first, inventory('doc-a', 7, ENTRIES.slice(0, 1)))
      await flush()
      expect(rows()).toEqual([])
      expect(shown()).toContain('Reading the PLATEAU context in this project…')

      await answerSnapshot(activeProject('doc-a', 9))
      // The first opening's answer is spent; only the second opening asks for revision 9.
      expect(sent('plateau.context.inspect')).toEqual([{ documentId: 'doc-a', revision: 7 }, { documentId: 'doc-a', revision: 9 }])
      await answerInspect(inventory('doc-a', 9, ENTRIES.slice(0, 2)))
      expect(rows().map((item) => item.dataset.entry)).toEqual(['e-1', 'e-2'])
    })

    it('drops the first opening when its snapshot arrives after a reopen', async () => {
      await openLocalOptions()
      await openManage()
      const first = web.next('project.getSnapshot')
      await click(inDrawer('Close'))
      await openManage()

      web.reply(first, activeProject('doc-a', 7))
      await flush()
      expect(sent('plateau.context.inspect')).toEqual([])

      await answerSnapshot(activeProject('doc-a', 9))
      expect(sent('plateau.context.inspect')).toEqual([{ documentId: 'doc-a', revision: 9 }])
    })

    it('drops a selection reply that arrives after a close and reopen', async () => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      const select = web.next('plateau.context.select')
      await click(inDrawer('Close'))
      await openManage()
      expect(sent('plateau.context.inspect')).toHaveLength(1)

      web.reply(select, { documentId: 'doc-a', revision: 7, selectedCount: 128 })
      await flush()
      expect(shown()).not.toContain('selected in Revit.')
      expect(selectButtons().every((b) => !b.disabled)).toBe(true)
    })

    it('ignores model changes while it is closed', async () => {
      await openLocalOptions()
      await openInventory()
      await click(inDrawer('Close'))
      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      web.event('document.changed', { documentId: 'doc-a', documentTitle: 'Station A.rvt' })
      await flush()
      expect(isOpen()).toBe(false)
      expect(sent('project.getSnapshot')).toHaveLength(1)
    })

    it('drops every reply after the page is left', async () => {
      await openLocalOptions()
      await openManage()
      const snapshot = web.next('project.getSnapshot')
      cleanup?.()
      cleanup = undefined
      web.reply(snapshot, activeProject('doc-a', 7))
      await flush()
      expect(sent('plateau.context.inspect')).toEqual([])
      expect(unanswered('plateau.context.inspect')).toBe(false)
    })

    it('drops a selection reply and a model change after the page is left', async () => {
      await openLocalOptions()
      await openInventory()
      await selectEntry('e-1')
      const select = web.next('plateau.context.select')
      cleanup?.()
      cleanup = undefined
      web.reply(select, { documentId: 'doc-a', revision: 7, selectedCount: 128 })
      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()
      expect(document.body.textContent).not.toContain('selected in Revit.')
    })
  })

  describe('mutation jobs', () => {
    const link = { ...entry('link', 'local', 'dxf', 'grid:53394611|shared', 1, 'original'),
      representation: 'linked-dxf', isProtected: false, protectionReasons: [], linkStatus: 'unloaded', supportedActions: ['select', 'reload', 'remove'] }
    const payload = { documentId: 'doc-a', revision: 7, entryId: 'link' }
    const result = { ...payload, previousRevision: 7, newRevision: 10, affectedCount: 1, undoable: true }

    const rvt = { ...link, layer: 'rvt', representation: 'linked-rvt', linkStatus: 'loaded', lod: 'LOD2',
      supportedActions: ['select', 'reload', 'unload', 'remove'] }
    const confirmation = () => drawer()!.querySelector('dialog[open]')!
    async function openRvt() {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [rvt]))
    }

    it('shows only stamped LOD and offers Unload only on supported, loaded RVT rows', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [rvt,
        ...['unloaded', 'locally-unloaded', 'not-found'].map(status => ({ ...rvt, entryId: status, linkStatus: status, lod: null })),
        ...['linked-dxf', 'ground', 'embedded'].map(representation => ({ ...link, entryId: representation, representation, linkStatus: 'loaded' })),
        { ...rvt, entryId: 'select-only', supportedActions: ['select'] }]))
      const loaded = row('link')
      for (const text of ['LOD2', 'Linked Revit', 'Loaded']) expect(loaded.textContent).toContain(text)
      for (const label of ['Unload', 'Reload', 'Remove']) expect(hasButton(label, loaded)).toBe(true)
      expect(hasButton('Refresh', loaded)).toBe(false)
      expect(row('unloaded').textContent).not.toContain('LOD')
      expect(row('locally-unloaded').textContent).toContain('Unloaded (local)')
      expect(rows().filter(item => hasButton('Unload', item))).toEqual([loaded])
      expect(row('not-found').textContent).toContain('linked Revit file is missing')
      expect(row('not-found').textContent).not.toContain('re-import the area')
    })

    it.each(['Unload', 'Reload'])('focuses Cancel and warns that %s clears Undo before sending any RPC', async label => {
      await openRvt()
      await click(inDrawer(label))
      const confirm = confirmation()
      expect(document.activeElement).toBe(button('Cancel', confirm))
      expect(confirm.textContent).toContain(`${label} this linked Revit model?`)
      expect(confirm.textContent).toContain('grid:53394611|shared')
      expect(confirm.textContent).toContain("cannot be undone and clears Revit's Undo history")
      if (label === 'Unload') expect(confirm.textContent).toContain('.rvt file stays on disk')
      await click(button('Cancel', confirm))
      expect(confirmation()).toBeNull()
      expect(posted(['plateau.context.reload', 'plateau.context.unload'])).toEqual([])
    })

    it.each([
      ['Unload', 'unloaded', 'Unloading linked Revit model…', 'Linked Revit model unloaded. Cannot be undone.'],
      ['Reload', 'loaded', 'Reloading linked Revit model…', 'Linked Revit model reloaded. Cannot be undone.'],
      ['Remove', null, 'Removing context…', 'Removed from Revit. Press Ctrl+Z to undo.']
    ] as const)('confirms RVT %s, invalidates rows and retains the right toast and banner', async (label, linkStatus, progress, title) => {
      await openRvt()
      await click(inDrawer(label))
      if (label === 'Remove') {
        expect(confirmation().textContent).toContain('.rvt file stays on disk')
        expect(confirmation().textContent).toContain('Ctrl+Z')
      }
      await click(button(label, confirmation()))
      const action = label.toLowerCase()
      expect(sent(`plateau.context.${action}`)).toEqual([payload])
      expect(shown()).toContain(progress)
      await finishJob(`plateau.context.${action}`, { ...result, action, undoable: label === 'Remove', linkStatus })
      expect(rows()).toHaveLength(0)
      expect(shown()).toContain(title)
      const { get } = await import('svelte/store')
      const { toasts } = await import('$lib/kit/toast')
      expect(get(toasts)).toMatchObject([{ title, tone: 'success', message: rvt.partition }])
    })

    it.each([
      ['PLATEAU_CONTEXT_FILE_MISSING', 'missing', 'linked Revit file is missing'],
      ['PLATEAU_CONTEXT_PROTECTED', 'placement-unverified', 'Placement cannot be verified']
    ])('retains RVT-specific guidance on %s', async (code, error, message) => {
      await openRvt()
      await click(inDrawer('Reload'))
      await click(button('Reload', confirmation()))
      web.reply(web.next('plateau.context.reload'), { jobId: 'rvt' })
      await flush()
      web.event('job.failed', { jobId: 'rvt', code, error })
      await flush()
      expect(shown()).toContain(message)
      expect(shown()).not.toContain('re-import the area')
    })

    it.each([
      [rvt, 'Unload', true, 'unloaded', 10], [rvt, 'Reload', true, 'loaded', 10],
      [rvt, 'Remove', false, null, 10], [link, 'Reload', false, 'loaded', 10],
      [rvt, 'Unload', false, 'loaded', 10], [rvt, 'Reload', false, undefined, 10],
      [link, 'Reload', true, undefined, 10], [rvt, 'Remove', true, 'loaded', 10],
      [rvt, 'Unload', false, 'unloaded', 7], [rvt, 'Reload', false, 'loaded', 6],
      [link, 'Reload', true, 'loaded', 7.5], [rvt, 'Remove', true, null, '10']
    ] as const)('refuses malformed mutation completion %#', async (item, label, undoable, linkStatus, newRevision) => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [item]))
      await click(inDrawer(label))
      if (item === rvt) await click(button(label, confirmation()))
      else expect(confirmation()).toBeNull()
      const action = label.toLowerCase()
      await finishJob(`plateau.context.${action}`, { ...result, action, undoable, linkStatus, newRevision })
      expect(shown()).toContain('Revit could not complete the operation')
      const { get } = await import('svelte/store')
      const { toasts } = await import('$lib/kit/toast')
      expect(get(toasts)).toHaveLength(0)
    })

    it('shares the frame inventory with the badge and drops it on a new revision', async () => {
      await openLocalOptions()
      const { projectSnapshot } = await import('$lib/project/snapshot')
      projectSnapshot.set(activeProject())
      await flush()
      await answerInspect(inventory('doc-a', 7, [link]))
      await click(button('Manage (1)'))
      expect(sent('plateau.context.inspect')).toHaveLength(1)
      expect(shown()).toContain('Unloaded')
      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()
      expect(hasButton('Manage')).toBe(true)
      expect(rows()).toHaveLength(0)
    })

    it('offers removal but no reload, refresh or unload for a missing link and focuses Cancel', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [{ ...link, linkStatus: 'not-found', supportedActions: ['select', 'remove'] }]))
      expect(shown()).toContain('_PLATEAU')
      expect(shown()).toContain('re-import the area')
      for (const label of ['Reload', 'Refresh', 'Unload']) expect(hasButton(label, drawer()!)).toBe(false)
      await click(inDrawer('Remove'))
      const confirm = drawer()!.querySelector('dialog[open]')!
      expect(confirm.textContent).toContain('grid:53394611|shared')
      expect(confirm.textContent).toContain('1 element')
      expect(confirm.textContent).toContain('Ctrl+Z')
      expect(confirm.textContent).toContain('.dxf file stays on disk')
      expect(document.activeElement).toBe(button('Cancel', confirm))
      await click(button('Cancel', confirm))
      expect(sent('plateau.context.remove')).toEqual([])
    })

    it('retains the actual terminal result when the commit invalidates the rows', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [link]))
      await click(inDrawer('Remove'))
      await click(button('Remove', drawer()!.querySelector('dialog[open]')!))
      expect(sent('plateau.context.remove')).toEqual([payload])
      web.event('project.changed', { documentId: 'doc-a', revision: 10 })
      await flush()
      expect(rows()).toHaveLength(0)
      await finishJob('plateau.context.remove', { ...result, action: 'remove' })
      expect(shown()).toContain('Removed from Revit. Press Ctrl+Z to undo.')
    })

    it('reattaches on reopen and translates only closed protection codes', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [link]))
      await click(inDrawer('Reload'))
      web.reply(web.next('plateau.context.reload'), { jobId: 'running' })
      await click(inDrawer('Close'))
      await openManage()
      expect(shown()).toContain('Reloading linked DXF')
      web.event('job.failed', { jobId: 'running', code: 'PLATEAU_CONTEXT_PROTECTED', error: 'moved-or-reanchored,secret.dxf' })
      await flush()
      expect(shown()).toContain('Placement changed')
      expect(shown()).not.toContain('secret.dxf')
    })

    it('requests cancellation once and waits for the real terminal result', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [link]))
      await click(inDrawer('Reload'))
      web.reply(web.next('plateau.context.reload'), { jobId: 'committed' })
      await flush()
      await click(inDrawer('Cancel'))
      expect(sent('job.cancel')).toEqual([{ jobId: 'committed' }])
      expect(inDrawer('Cancel').disabled).toBe(true)
      web.reply(web.next('job.cancel'), {})
      web.event('job.completed', { jobId: 'committed', result: { ...result, action: 'reload', linkStatus: 'loaded' } })
      await flush()
      expect(shown()).toContain('Linked DXF reloaded.')
      expect(shown()).not.toContain('Operation cancelled.')
    })

    it('keeps a result tagged to its own project without a success toast after navigation and project switch', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [link]))
      await click(inDrawer('Reload'))
      cleanup?.()
      cleanup = undefined
      web.event('document.changed', { documentId: 'doc-b' })
      await finishJob('plateau.context.reload', { ...result, action: 'reload', linkStatus: 'loaded' })
      const { get } = await import('svelte/store')
      const { manageJob } = await import('../manage/manageJob')
      const { toasts } = await import('$lib/kit/toast')
      expect(get(manageJob)).toMatchObject({ running: false, documentId: 'doc-a', result: { newRevision: 10 } })
      expect(get(toasts)).toHaveLength(0)
    })
  })

  // ─── The four added local themes ──────────────────────────────────────────
  describe('added local themes', () => {
    const ADDED = [
      entry('t-1', SOURCE_A, 'railway', '53394611', 4, 'original'),
      entry('t-2', SOURCE_A, 'waterBody', '53394611', 2, 'original'),
      entry('t-3', SOURCE_A, 'square', '53394612', 1, 'copy'),
      entry('t-4', SOURCE_B, 'cityFurniture', '53394621', 31, 'original')
    ]

    it('names their layers as the Select step names the categories', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, ADDED))

      expect(groups()).toEqual([`${SOURCE_A} · Railways`, `${SOURCE_A} · Water bodies`, `${SOURCE_A} · Squares`, `${SOURCE_B} · City furniture`])
      expect(rows().map((item) => item.dataset.entry)).toEqual(['t-1', 't-2', 't-3', 't-4'])
      expect(row('t-4').textContent).toContain('31 elements')
      expect(row('t-3').textContent).toContain('Copy')
    })

    it('names them in Japanese from the host table', async () => {
      await openLocalOptions('japanese')
      await click(button('管理'))
      await answerSnapshot()
      await answerInspect(inventory('doc-a', 7, ADDED))

      expect(groups()).toEqual([`${SOURCE_A} · 鉄道`, `${SOURCE_A} · 水部`, `${SOURCE_A} · 広場`, `${SOURCE_B} · 都市設備`])
    })

    it('reads the layer code whichever way the host capitalizes it', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [entry('t-5', SOURCE_A, 'WaterBody', '53394611', 2, 'original'), entry('t-6', SOURCE_A, 'CityFurniture', '53394611', 2, 'original')]))
      expect(groups()).toEqual([`${SOURCE_A} · Water bodies`, `${SOURCE_A} · City furniture`])
    })

    it('keeps two layer codes apart even when they read the same', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [entry('t-7', SOURCE_A, 'railway', '53394611', 2, 'original'), entry('t-8', SOURCE_A, 'Railway', '53394612', 3, 'original')]))
      expect(groups()).toEqual([`${SOURCE_A} · Railways`, `${SOURCE_A} · Railways`])
      expect(rows().map((item) => item.dataset.entry)).toEqual(['t-7', 't-8'])
    })

    it('localizes known layers and preserves unknown layer names', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, [...ENTRIES, entry('t-9', SOURCE_B, 'building', '53394621', 5, 'original'), entry('t-10', SOURCE_B, 'Railway station', '53394621', 1, 'original'), entry('t-11', SOURCE_B, 'squares', '53394621', 1, 'original')]))
      expect(groups()).toEqual([`${SOURCE_A} · Buildings`, `${SOURCE_A} · Terrain`, `${SOURCE_B} · Roads`, `${SOURCE_B} · Buildings`, `${SOURCE_B} · Railway station`, `${SOURCE_B} · squares`])
    })

    it('selects an added theme entry in Revit like any other, and changes nothing else', async () => {
      await openLocalOptions()
      await openInventory(inventory('doc-a', 7, ADDED))
      await selectEntry('t-2')
      expect(sent('plateau.context.select')).toEqual([{ documentId: 'doc-a', revision: 7, entryId: 't-2' }])
      await answerSelect({ documentId: 'doc-a', revision: 7, selectedCount: 2 })
      expect(row('t-2').textContent).toContain('2 elements selected in Revit.')
      expect(posted(ACTIONS)).toEqual([])
    })
  })
})
