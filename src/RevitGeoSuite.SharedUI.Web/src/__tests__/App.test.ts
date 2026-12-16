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
import { MUTATING, activeProject, hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'

// The frame as Revit loads it: the real App, driven by the address the ribbon opens and by the
// addresses the host navigates an open window to. Synthetic data only.

/** The five ribbon jobs: panel, large button and the address it opens, in ribbon order. */
const JOBS = [
  { panel: 'Project', primary: 'Project', route: '/project', panelJa: 'プロジェクト', primaryJa: 'プロジェクト' },
  { panel: 'Station', primary: 'Kanizu Sync', route: '/sync', panelJa: '駅', primaryJa: 'Kanizu 同期' },
  { panel: 'Station', primary: 'PLATEAU Context', route: '/context', panelJa: '駅', primaryJa: 'PLATEAU コンテキスト' },
  { panel: 'Deliver', primary: 'Export', route: '/export', panelJa: '納品', primaryJa: 'エクスポート' },
  { panel: 'Deliver', primary: 'Check', route: '/check', panelJa: '納品', primaryJa: 'チェック' }
]

/** What opening a page may ask Revit: reads only. Anything that starts work, writes or sends is not one. */
const WRITES = /(^|\.)(run|apply\w*|keep|setup|prepare\w*|confirm\w*|start|cancel|save\w*|write\w*|export|import|send|publish|delete\w*|remove\w*|create\w*|set\w*)$/

describe('App', () => {
  let App: typeof import('../App.svelte').default
  let web: WebView
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>
  let project: unknown
  let language: 'english' | 'japanese'

  /** Answers the reads the frame and the open page are waiting on. */
  async function answerReads() {
    const replies: Record<string, () => unknown> = {
      'localization.getAll': () => hostStrings(language),
      'project.getSnapshot': () => project,
      'readiness.getStatus': () => ({ exportReadiness: { status: 'ready' }, findings: [] }),
      'mesh.getOverlay': () => ({}),
      'gisDrift.waiting': () => ({ count: 0, path: '' })
    }
    for (let round = 0; round < 6; round++) {
      for (const [method, reply] of Object.entries(replies)) {
        for (;;) {
          let open
          try {
            open = web.next(method)
          } catch {
            break
          }
          web.reply(open, reply())
        }
      }
      await flush()
    }
  }

  /** Loads the frame on an address, as a new shared window does. */
  async function open(hash: string) {
    window.location.hash = hash
    const { flushSync, mount, unmount } = await import('svelte')
    flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }
    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(App, { target })
    cleanup = () => unmount(instance)
    flushSync()
    await answerReads()
    return target
  }

  /** Moves an open window to an address, as the host does for a ribbon button. */
  async function hostNavigates(route: string) {
    window.location.hash = `#${route}`
    await flush()
    await answerReads()
  }

  /** An entry's name, without the readiness mark beside it. */
  const label = (entry: Element | null | undefined) => entry?.querySelector('span.truncate')?.textContent?.trim()
  const current = (target: HTMLElement) => target.querySelector('nav [aria-current="page"]')
  const heading = (target: HTMLElement) => target.querySelector('main h1')?.textContent?.trim()
  const settings = () => Array.from(document.querySelectorAll('dialog')).filter((dialog) => dialog.hasAttribute('open') || dialog.open)
  const settingsButton = (target: HTMLElement) =>
    Array.from(target.querySelectorAll<HTMLButtonElement>('nav > button')).find((button) => /Settings|環境設定/.test(button.textContent ?? ''))!
  const dismiss = async () => {
    settings()[0].querySelector<HTMLButtonElement>('header button')!.click()
    await flush()
  }
  const writes = () => web.posted.map((message) => message.method).filter((method) => MUTATING.includes(method) || WRITES.test(method))
  /** The model audit: a whole-model read in Revit. Only Check model, a repair or a send may ask for it. */
  const audits = () => web.sent('gisStandard.inspect')
  const checkModelButton = (target: HTMLElement) =>
    Array.from(target.querySelectorAll<HTMLButtonElement>('main header button')).find((button) =>
      /^(Check model|モデルをチェック)$/.test(button.textContent?.trim() ?? '')
    )

  beforeEach(async () => {
    vi.resetModules()
    web = installWebView()
    App = (await import('../App.svelte')).default
    project = activeProject()
    language = 'english'
  })

  afterEach(() => {
    cleanup?.()
    cleanup = undefined
    document.body.innerHTML = ''
    window.location.hash = ''
    localStorage.clear()
  })

  describe('the five ribbon jobs', () => {
    it.each(JOBS)('opens $primary on $route under $panel, and asks Revit to change nothing', async (job) => {
      const target = await open(`#${job.route}`)

      expect(label(current(target))).toBe(job.primary)
      expect(current(target)?.closest('div')?.querySelector('h2')?.textContent).toBe(job.panel)
      expect(target.querySelector('header')?.textContent).toContain(`/ ${job.primary}`)
      expect(target.querySelector('main')?.children.length).toBeGreaterThan(0)
      expect(writes()).toEqual([])
      expect(audits()).toEqual([])
    })

    it.each(JOBS)('does not audit the model when the host moves an open window to $primary or switches documents there', async (job) => {
      const target = await open(job.route === '/project' ? '#/export' : '#/project')
      await hostNavigates(job.route)
      expect(label(current(target))).toBe(job.primary)
      expect(audits()).toEqual([])

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      await answerReads()
      expect(audits()).toEqual([])
      expect(writes()).toEqual([])
    })

    it.each(JOBS)('names $primary and its panel in Japanese', async (job) => {
      language = 'japanese'
      const target = await open(`#${job.route}`)

      expect(label(current(target))).toBe(job.primaryJa)
      expect(current(target)?.closest('div')?.querySelector('h2')?.textContent).toBe(job.panelJa)
      expect(target.querySelector('header')?.textContent).toContain(`/ ${job.primaryJa}`)
    })

    it('lists the panels and large buttons in ribbon order, with the smaller pages under their job', async () => {
      const target = await open('#/project')
      const groups = Array.from(target.querySelectorAll('nav h2')).map((caption) => ({
        panel: caption.textContent,
        entries: Array.from(caption.parentElement!.querySelectorAll(':scope > button')).map((button) => label(button))
      }))

      expect(groups).toEqual([
        { panel: 'Project', entries: ['Project', 'Coordinates'] },
        { panel: 'Station', entries: ['Kanizu Sync', 'PLATEAU Context'] },
        { panel: 'Deliver', entries: ['Export', 'GeoPackage', 'Check'] }
      ])
      expect(settingsButton(target)).toBeTruthy()
    })
  })

  describe('addresses', () => {
    it('opens Project on an empty address', async () => {
      const target = await open('')
      expect(label(current(target))).toBe('Project')
      expect(heading(target)).toBe('Project')
    })

    it('opens Project with no project open, with the way to start one, and no error', async () => {
      project = { state: 'none', revision: 0 }
      const target = await open('#/project')

      expect(label(current(target))).toBe('Project')
      expect(target.querySelector('[data-testid="no-project"]')?.textContent).toContain('No project is open')
      expect(target.querySelector('[data-testid="no-project"]')?.textContent).toContain('New project or Sync from Kanizu')
      expect(target.querySelector('a[href="#/sync/bundle"]')?.textContent?.trim()).toBe('Sync from Kanizu bundle')
      expect(target.querySelector('a[href="#/project/new"]')?.textContent?.trim()).toBe('New project')
      expect(writes()).toEqual([])

      // Settings stays reachable with no project.
      settingsButton(target).click()
      await flush()
      expect(settings()).toHaveLength(1)
    })

    it.each([
      { address: '/project/new', entry: 'Project' },
      { address: '/georeference', entry: 'Coordinates' },
      { address: '/export/geopackage', entry: 'GeoPackage' },
      { address: '/check/drift', entry: 'Check' },
      { address: '/gis-standard', entry: 'Check' },
      { address: '/gis-standard/drift', entry: 'Check' },
      { address: '/import', entry: 'PLATEAU Context' },
      { address: '/sync/bundle', entry: 'Kanizu Sync' },
      { address: '/sync/receive', entry: 'Kanizu Sync' },
      { address: '/sync/review', entry: 'Kanizu Sync' },
      { address: '/sync/send', entry: 'Kanizu Sync' }
    ])('keeps $address working, under $entry', async ({ address, entry }) => {
      const target = await open(`#${address}`)
      expect(label(current(target))).toBe(entry)
      expect(window.location.hash).toBe(`#${address}`)
      if (address === '/sync/bundle') expect(heading(target)).toBe('Sync from Kanizu bundle')
      if (address === '/project/new') {
        expect(heading(target)).toBe('New project')
        expect(web.sent('newProject.getState').length).toBeGreaterThan(0)
      }
      expect(writes()).toEqual([])
      expect(audits()).toEqual([])
    })

    it.each(['/check/drift', '/gis-standard/drift'])('opens %s on the GDB edits tab of Check', async (address) => {
      const target = await open(`#${address}`)
      const tab = Array.from(target.querySelectorAll('main [role="radio"]')).find((radio) => radio.getAttribute('aria-checked') === 'true')
      expect(tab?.textContent?.trim()).toBe('GDB edits')
      // The drift file is read for the tab. The model audit waits for Check model, on this tab and after a document switch.
      expect(web.sent('gisDrift.inspect')).toHaveLength(1)
      expect(audits()).toEqual([])
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      expect(audits()).toEqual([])
    })

    it.each(['/send', '/send/now'])('opens the old %s address on the Send tab for review, and sends nothing', async (address) => {
      const target = await open(`#${address}`)

      expect(label(current(target))).toBe('Kanizu Sync')
      expect(window.location.hash).toBe('#/sync/send')
      const tab = Array.from(target.querySelectorAll('main [role="radio"]')).find((radio) => radio.getAttribute('aria-checked') === 'true')
      expect(tab?.textContent?.trim()).toBe('Send changes')
      expect(web.sent('gisStandard.inspect')).toEqual([])
      expect(writes()).toEqual([])
    })

    it('moves an open window between the jobs when the host navigates it', async () => {
      const target = await open('#/project')
      for (const job of JOBS) {
        await hostNavigates(job.route)
        expect(label(current(target))).toBe(job.primary)
      }
      expect(writes()).toEqual([])
      expect(audits()).toEqual([])
    })
  })

  describe('Check', () => {
    const guide = (target: HTMLElement) => target.querySelector('main [data-testid="check-model-guide"]')?.textContent ?? ''
    const audit = (documentTitle: string, message: string) => ({
      documentTitle,
      standardVersion: 2,
      modelVersion: '2',
      exportSummary: '',
      exportBlockers: [],
      findings: [{ severity: 'error', topic: 'floor types', message, elementIds: [], fix: 'resetFloorType', fixTargetId: 11 }],
      setupLines: [],
      proposals: [],
      unmatched: [],
      fixBlocker: ''
    })

    it('waits for Check model, then audits once and offers the repair', async () => {
      const target = await open('#/check')

      expect(audits()).toEqual([])
      expect(guide(target)).toContain('This model has not been checked yet')
      expect(guide(target)).toContain('It changes nothing')

      checkModelButton(target)!.click()
      await flush()
      expect(audits()).toHaveLength(1)
      web.reply(audits()[0], audit('Station.rvt', 'Model A finding'))
      await flush()

      expect(target.querySelector('main')?.textContent).toContain('Model A finding')
      expect(target.querySelector('main')?.textContent).toContain('Reset to standard')
      expect(checkModelButton(target)).toBeUndefined()
      expect(target.querySelector('main header')?.textContent).toContain('Check again')
      expect(audits()).toHaveLength(1)
      expect(writes()).toEqual([])
    })

    it('offers Check model and its guide in Japanese, from the host table', async () => {
      language = 'japanese'
      const target = await open('#/check')
      const strings = hostStrings('japanese').strings

      expect(strings['GisStandard.CheckModel']).toBe('モデルをチェック')
      expect(checkModelButton(target)?.textContent?.trim()).toBe(strings['GisStandard.CheckModel'])
      expect(guide(target)).toContain(strings['GisStandard.CheckModel.Guide.Title'])
      expect(guide(target)).toContain(strings['GisStandard.CheckModel.Guide.Body'])
      expect(guide(target)).not.toMatch(/has not been checked|Check model/)
      expect(audits()).toEqual([])

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      expect(guide(target)).toContain(strings['GisStandard.CheckModel.Guide.DocumentChanged'])
      expect(audits()).toEqual([])
    })

    it('has every Check model string in both host tables', () => {
      for (const key of ['GisStandard.CheckModel', 'GisStandard.CheckModel.Guide.Title', 'GisStandard.CheckModel.Guide.Body', 'GisStandard.CheckModel.Guide.DocumentChanged']) {
        const english = hostStrings('english').strings[key]
        const japanese = hostStrings('japanese').strings[key]
        expect(english, key).toBeTruthy()
        expect(japanese, key).toBeTruthy()
        expect(japanese, key).not.toBe(english)
      }
    })

    it('shows nothing of a model audit that answers after the document changed, and offers no repair for it', async () => {
      const target = await open('#/check')
      checkModelButton(target)!.click()
      await flush()
      const stale = audits()[0]

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      await answerReads()
      expect(audits()).toHaveLength(1)

      web.reply(stale, audit('Station.rvt', 'Stale Model A finding'))
      await flush()

      const page = target.querySelector('main')!
      expect(page.textContent).not.toContain('Stale Model A finding')
      expect(page.textContent).not.toContain('Reset to standard')
      expect(page.textContent).not.toContain('Standard version')
      expect(guide(target)).toContain('The active model changed')
      expect(checkModelButton(target)!.disabled).toBe(false)
      expect(audits()).toHaveLength(1)
      expect(writes()).toEqual([])
      expect(web.sent('gisStandard.resetFloorType')).toEqual([])

      // Asked again, the page reads the document that is active now.
      checkModelButton(target)!.click()
      await flush()
      expect(audits()).toHaveLength(2)
      web.reply(audits()[1], audit('Other.rvt', 'Model B finding'))
      await flush()
      expect(page.textContent).toContain('Model B finding')
      expect(page.textContent).not.toContain('Stale Model A finding')
    })
  })

  describe('Settings', () => {
    it('opens over Project on a cold start and leaves Project when dismissed', async () => {
      const target = await open('#/settings')

      expect(settings()).toHaveLength(1)
      expect(settings()[0].querySelector('h2')?.textContent).toBe('Settings')
      expect(settings()[0].getAttribute('aria-labelledby')).toBe(settings()[0].querySelector('h2')?.id)
      expect(label(current(target))).toBe('Project')
      expect(heading(target)).toBe('Project')
      expect(writes()).toEqual([])

      await dismiss()
      expect(settings()).toHaveLength(0)
      expect(label(current(target))).toBe('Project')
      expect(heading(target)).toBe('Project')
    })

    it('opens over the page in use, keeps its unsaved work, and opens again each time the host asks', async () => {
      const target = await open('#/sync/receive')
      const page = target.querySelector('[data-testid="receive-panel"]')!
      // Unsaved work: a bundle chosen but not reviewed or applied.
      Array.from(page.querySelectorAll('button')).find((button) => button.textContent?.trim() === 'Choose')!.click()
      await flush()
      web.reply(web.next('dialog.openFile'), { path: 'C:\\synthetic\\kanizu-bootstrap.json', paths: ['C:\\synthetic\\kanizu-bootstrap.json'] })
      await flush()
      expect(page.textContent).toContain('kanizu-bootstrap.json')
      const snapshots = web.sent('project.getSnapshot').length

      for (let visit = 0; visit < 3; visit++) {
        await hostNavigates('/settings')
        expect(settings()).toHaveLength(1)
        // The same page, not a fresh one: its node and its work are still there.
        expect(target.querySelector('[data-testid="receive-panel"]')).toBe(page)
        expect(page.textContent).toContain('kanizu-bootstrap.json')
        expect(label(current(target))).toBe('Kanizu Sync')
        // The address is the page's again, so the next ribbon press is a new navigation.
        expect(window.location.hash).toBe('#/sync/receive')

        await dismiss()
        expect(settings()).toHaveLength(0)
        expect(target.querySelector('[data-testid="receive-panel"]')).toBe(page)
        expect(window.location.hash).toBe('#/sync/receive')
      }

      // Opening Settings read nothing again and changed nothing.
      expect(web.sent('project.getSnapshot')).toHaveLength(snapshots)
      expect(writes()).toEqual([])
    })

    it('stays one dialog when the host asks while it is open', async () => {
      const target = await open('#/export')
      await hostNavigates('/settings')
      await hostNavigates('/settings')

      expect(settings()).toHaveLength(1)
      expect(label(current(target))).toBe('Export')
      await dismiss()
      expect(settings()).toHaveLength(0)
    })

    it('opens the same dialog from the sidebar, and a job chosen afterwards opens normally', async () => {
      const target = await open('#/check/drift')
      const button = settingsButton(target)
      expect(button.getAttribute('aria-haspopup')).toBe('dialog')

      button.click()
      await flush()
      expect(settings()).toHaveLength(1)
      expect(window.location.hash).toBe('#/check/drift')
      await dismiss()

      await hostNavigates('/settings')
      expect(settings()).toHaveLength(1)
      expect(window.location.hash).toBe('#/check/drift')
      await dismiss()

      await hostNavigates('/export')
      expect(settings()).toHaveLength(0)
      expect(label(current(target))).toBe('Export')
    })

    it('is titled and labelled in Japanese', async () => {
      language = 'japanese'
      const target = await open('#/settings')

      expect(settings()[0].querySelector('h2')?.textContent).toBe('環境設定')
      expect(settings()[0].querySelector('header button')?.getAttribute('aria-label')).toBe(hostStrings('japanese').strings['Common.Close'])
      expect(settingsButton(target).textContent?.trim()).toBe('環境設定')
    })
  })
})
