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

import type { MockLanguage } from '$lib/bridge/mock/strings'
import { hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import { MAX_CACHED_PACKAGES, parseCachedPackages } from '../steps/cachedPackages'

// Synthetic cache listing. No path here exists, and no code names a delivered dataset.
const ROOT = 'Z:\\Synthetic\\Kanizu\\cache\\plateau'
const pkg = (code: string, year: number, fileCount: number, root = ROOT) => ({ code, year, folderPath: `${root}\\${code}-${year}`, fileCount })
const A24 = pkg('99101', 2024, 12)
const A23 = pkg('99101', 2023, 1)
const B22 = pkg('99203', 2022, 1234)
// The host's order: code, then newest year first.
const LISTING = { packages: [A24, A23, B22], incomplete: false }

const EN = {
  check: 'Check Kanizu cache',
  hint: 'Lists CityGML folders the Kanizu desktop app has already extracted on this computer. Nothing is downloaded, scanned or imported.',
  use: 'Use folder',
  scan: 'Scan Folder',
  placeholder: 'Choose a cached folder…',
  empty: 'No extracted CityGML folders were found in the Kanizu cache.',
  incomplete: 'The cache could not be read in full, so folders may be missing from this list.',
  failed: 'The Kanizu cache could not be read',
  invalid: 'The cache reply was not valid, so it was discarded.',
  manual: 'You can still enter or browse to a folder below.',
  partial: 'Cached folders are partial sources. An import from one cannot remove earlier geometry, and cannot create or replace ground.',
  useHint: 'Use folder only fills the folder field below. Scan Folder stays a separate step.'
}

describe('reading the plateau.cachedPackages reply', () => {
  it('keeps a valid listing, ordered by code and then newest year', () => {
    expect(parseCachedPackages({ packages: [B22, A23, A24], incomplete: false })).toEqual({
      ok: true,
      incomplete: false,
      packages: [A24, A23, B22].map((p) => ({ ...p, key: `${p.code}-${p.year}` }))
    })
  })

  it('keeps an empty listing and the incomplete flag as sent', () => {
    expect(parseCachedPackages({ packages: [], incomplete: false })).toEqual({ ok: true, incomplete: false, packages: [] })
    expect(parseCachedPackages({ packages: [], incomplete: true })).toEqual({ ok: true, incomplete: true, packages: [] })
    expect(parseCachedPackages({ packages: [A24], incomplete: true })).toMatchObject({ ok: true, incomplete: true })
  })

  it('accepts forward slashes, a trailing separator and a folder with no files', () => {
    const slashes = { code: '99101', year: 2024, folderPath: '/synthetic/cache/plateau/99101-2024/', fileCount: 0 }
    expect(parseCachedPackages({ packages: [slashes], incomplete: false })).toMatchObject({ ok: true, packages: [{ folderPath: slashes.folderPath, fileCount: 0 }] })
  })

  const refused: [string, unknown][] = [
    ['nothing', undefined],
    ['null', null],
    ['a string', 'packages'],
    ['an array', [A24]],
    ['no packages', { incomplete: false }],
    ['packages that are no array', { packages: { 0: A24 }, incomplete: false }],
    ['no incomplete flag', { packages: [A24] }],
    ['an incomplete flag that is no boolean', { packages: [A24], incomplete: 'false' }],
    ['an entry that is no object', { packages: ['99101-2024'], incomplete: false }],
    ['a null entry', { packages: [null], incomplete: false }],
    ['a four-digit code', { packages: [{ ...A24, code: '9910', folderPath: `${ROOT}\\9910-2024` }], incomplete: false }],
    ['a numeric code', { packages: [{ ...A24, code: 99101 }], incomplete: false }],
    ['a code with a letter', { packages: [{ ...A24, code: '9910a', folderPath: `${ROOT}\\9910a-2024` }], incomplete: false }],
    ['a year as text', { packages: [{ ...A24, year: '2024' }], incomplete: false }],
    ['a fractional year', { packages: [{ ...A24, year: 2024.5 }], incomplete: false }],
    ['a three-digit year', { packages: [{ ...A24, year: 999, folderPath: `${ROOT}\\99101-999` }], incomplete: false }],
    ['a five-digit year', { packages: [{ ...A24, year: 20240, folderPath: `${ROOT}\\99101-20240` }], incomplete: false }],
    ['no folder', { packages: [{ code: '99101', year: 2024, fileCount: 1 }], incomplete: false }],
    ['a blank folder', { packages: [{ ...A24, folderPath: '   ' }], incomplete: false }],
    ['a folder named for another year', { packages: [{ ...A24, folderPath: `${ROOT}\\99101-2023` }], incomplete: false }],
    ['a folder named for another code', { packages: [{ ...A24, folderPath: `${ROOT}\\99203-2024` }], incomplete: false }],
    ['a folder below the package folder', { packages: [{ ...A24, folderPath: `${ROOT}\\99101-2024\\udx` }], incomplete: false }],
    ['a folder with a control character', { packages: [{ ...A24, folderPath: `${ROOT}\n\\99101-2024` }], incomplete: false }],
    ['an overlong folder', { packages: [{ ...A24, folderPath: `Z:\\${'x'.repeat(5000)}\\99101-2024` }], incomplete: false }],
    ['a negative file count', { packages: [{ ...A24, fileCount: -1 }], incomplete: false }],
    ['a fractional file count', { packages: [{ ...A24, fileCount: 1.5 }], incomplete: false }],
    ['a file count as text', { packages: [{ ...A24, fileCount: '12' }], incomplete: false }],
    ['an infinite file count', { packages: [{ ...A24, fileCount: Infinity }], incomplete: false }],
    ['the same code and year twice', { packages: [A24, pkg('99101', 2024, 3, 'Z:\\Other')], incomplete: false }],
    ['one bad entry among good ones', { packages: [A24, { ...A23, fileCount: null }, B22], incomplete: false }]
  ]
  it.each(refused)('refuses the whole reply for %s', (_name, reply) => {
    expect(parseCachedPackages(reply)).toEqual({ ok: false })
  })

  it('cuts a listing that is too long and says it is incomplete', () => {
    const many = Array.from({ length: MAX_CACHED_PACKAGES + 3 }, (_, i) => pkg(String(10000 + i), 2024, 1))
    const read = parseCachedPackages({ packages: many, incomplete: false })
    expect(read).toMatchObject({ ok: true, incomplete: true })
    expect(read.ok && read.packages.length).toBe(MAX_CACHED_PACKAGES)
    expect(read.ok && read.packages[0].code).toBe('10000')
  })
})

describe('Kanizu cache in the Local step', () => {
  let web: WebView
  let target: HTMLElement
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>

  beforeEach(() => {
    vi.resetModules()
    vi.doMock('$lib/ui/LeafletMap.svelte', async () => await import('./MapStub.svelte'))
    web = installWebView()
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
  const hasButton = (wanted: string) => all('button').some((b) => label(b) === wanted)
  const click = async (element: HTMLElement) => {
    element.click()
    await flush()
  }
  const sent = (method: string) => web.sent(method).map((message) => message.payload)
  const folderField = () => target.querySelector<HTMLInputElement>('#import-folder-path')!
  const select = () => target.querySelector<HTMLSelectElement>('#import-cache-folder')
  const options = () => Array.from(select()?.options ?? []).map((option) => option.textContent?.trim())
  const type = async (element: HTMLInputElement, value: string) => {
    element.value = value
    element.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  const choose = async (key: string) => {
    const element = select()!
    element.value = key
    element.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
  }
  const before = (first: Element, second: Element) => (first.compareDocumentPosition(second) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0
  const describedBy = (element: HTMLElement) => document.getElementById(element.getAttribute('aria-describedby') ?? '')?.textContent?.trim()

  /** The Local step as it opens: no catalogue loaded, nothing in the folder field. */
  async function openLocal(language: MockLanguage = 'english') {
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
    // The strings are read once per page load; a second opening already has them.
    if (web.sent('localization.getAll').length === 1 && web.sent('georeference.getCurrentState').length === 1) {
      web.reply(web.next('localization.getAll'), hostStrings(language))
    }
    web.reply(web.next('georeference.getCurrentState'), { documentId: 'doc-a', documentTitle: 'Station A.rvt' })
    await flush()
    if (!target.querySelector('#import-folder-path') && all('ul button').length) await click(all<HTMLButtonElement>('ul button')[0])
    web.reply(web.next('readiness.getStatus'), { status: 'Ready', statusMessage: '', findings: [], exportReadiness: { status: 'ready', statusMessage: '', statusTitle: 'Ready', items: [] } })
    await flush()
  }

  async function check(reply: unknown = LISTING) {
    await click(button(EN.check))
    web.reply(web.next('plateau.cachedPackages'), reply)
    await flush()
  }

  // ─── The offer ────────────────────────────────────────────────────────────
  describe('offer', () => {
    it('sits between the download card and the folder field, and asks nothing until pressed', async () => {
      await openLocal()

      const action = button(EN.check)
      expect(action.disabled).toBe(false)
      expect(describedBy(action)).toBe(EN.hint)
      expect(before(button('Browse PLATEAU datasets'), action)).toBe(true)
      expect(before(action, folderField())).toBe(true)
      expect(select()).toBeNull()
      expect(hasButton(EN.use)).toBe(false)
      // A secondary action: the page's primary action is still Scan Folder.
      expect(action.className).not.toContain('bg-primary')
      expect(sent('plateau.cachedPackages')).toEqual([])
    })

    it('leaves the folder field, Browse, Scan Folder and the download card as they were', async () => {
      await openLocal()

      expect(folderField().value).toBe('')
      expect(button(EN.scan).disabled).toBe(true)
      expect(hasButton('Browse...')).toBe(true)
      expect(hasButton('Browse PLATEAU datasets')).toBe(true)
      await type(folderField(), 'D:\\Synthetic\\manual')
      await click(button(EN.scan))
      expect(sent('plateau.scanFolder')).toEqual([{ path: 'D:\\Synthetic\\manual' }])
      expect(sent('plateau.cachedPackages')).toEqual([])
    })
  })

  // ─── Checking ─────────────────────────────────────────────────────────────
  describe('check', () => {
    it('sends one empty request and nothing else, and does not start a second while it waits', async () => {
      await openLocal()
      const earlier = web.posted.length
      await click(button(EN.check))

      expect(sent('plateau.cachedPackages')).toEqual([{}])
      expect(button(EN.check).disabled).toBe(true)
      expect(button(EN.check).getAttribute('aria-busy')).toBe('true')
      expect(text()).toContain('Reading the Kanizu cache…')
      await click(button(EN.check))
      expect(sent('plateau.cachedPackages')).toEqual([{}])
      // The rest of the step stays usable.
      expect(folderField().disabled).toBe(false)
      expect(button('Browse PLATEAU datasets').disabled).toBe(false)

      web.reply(web.next('plateau.cachedPackages'), LISTING)
      await flush()
      expect(web.posted.slice(earlier).map((message) => message.method)).toEqual(['plateau.cachedPackages'])
    })

    it('lists code, year and file count in the host order, with nothing chosen', async () => {
      await openLocal()
      await check()

      expect(options()).toEqual([
        EN.placeholder,
        '99101 · 2024 · 12 CityGML file(s)',
        '99101 · 2023 · 1 CityGML file(s)',
        '99203 · 2022 · 1234 CityGML file(s)'
      ])
      expect(select()!.value).toBe('')
      expect(target.querySelector('label[for="import-cache-folder"]')?.textContent?.trim()).toBe('Cached folder')
      expect(button(EN.use).disabled).toBe(true)
      expect(text()).toContain(EN.partial)
      expect(text()).toContain(EN.useHint)
      expect(text()).not.toContain(EN.incomplete)
      expect(text()).not.toContain(EN.empty)
      // The list sits above the folder field, and the check can be run again.
      expect(before(select()!, folderField())).toBe(true)
      expect(button(EN.check).disabled).toBe(false)
      // Listing chooses nothing, fills nothing and starts nothing.
      expect(folderField().value).toBe('')
      expect(button(EN.scan).disabled).toBe(true)
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(sent('plateau.importTiles')).toEqual([])
    })

    it('does not choose the only folder for the operator', async () => {
      await openLocal()
      await check({ packages: [A24], incomplete: false })

      expect(select()!.value).toBe('')
      expect(button(EN.use).disabled).toBe(true)
      expect(folderField().value).toBe('')
    })

    it('shows the list in Japanese', async () => {
      await openLocal('japanese')
      await click(button('Kanizu のキャッシュを確認'))
      web.reply(web.next('plateau.cachedPackages'), LISTING)
      await flush()

      expect(options()).toEqual([
        'キャッシュ済みのフォルダーを選択…',
        '99101 · 2024 · CityGML ファイル 12 件',
        '99101 · 2023 · CityGML ファイル 1 件',
        '99203 · 2022 · CityGML ファイル 1234 件'
      ])
      expect(hasButton('フォルダーを使用')).toBe(true)
    })
  })

  // ─── Using a folder ───────────────────────────────────────────────────────
  describe('use folder', () => {
    it('puts the chosen folder in the folder field and leaves the scan to Scan Folder', async () => {
      await openLocal()
      await check()
      await choose('99101-2023')

      expect(button(EN.use).disabled).toBe(false)
      // Choosing alone fills nothing.
      expect(folderField().value).toBe('')
      await click(button(EN.use))

      expect(folderField().value).toBe(A23.folderPath)
      expect(sent('plateau.scanFolder')).toEqual([])
      expect(button(EN.scan).disabled).toBe(false)
      // The list stays for another choice.
      expect(select()!.value).toBe('99101-2023')

      await click(button(EN.scan))
      expect(sent('plateau.scanFolder')).toEqual([{ path: A23.folderPath }])
    })

    it('keeps text typed while the check is out, and replaces it only on Use folder', async () => {
      await openLocal()
      await click(button(EN.check))
      await type(folderField(), 'D:\\Synthetic\\typed')
      web.reply(web.next('plateau.cachedPackages'), LISTING)
      await flush()

      expect(folderField().value).toBe('D:\\Synthetic\\typed')
      await choose('99203-2022')
      expect(folderField().value).toBe('D:\\Synthetic\\typed')
      await click(button(EN.use))
      expect(folderField().value).toBe(B22.folderPath)
    })

    it('forgets the choice when the cache is checked again', async () => {
      await openLocal()
      await check()
      await choose('99101-2024')
      await check({ packages: [B22], incomplete: false })

      expect(options()).toEqual([EN.placeholder, '99203 · 2022 · 1234 CityGML file(s)'])
      expect(select()!.value).toBe('')
      expect(button(EN.use).disabled).toBe(true)
      expect(folderField().value).toBe('')
    })
  })

  // ─── Honest outcomes ──────────────────────────────────────────────────────
  describe('empty, incomplete and failed', () => {
    it('says so when the cache has no extracted folder', async () => {
      await openLocal()
      await check({ packages: [], incomplete: false })

      expect(text()).toContain(EN.empty)
      expect(text()).not.toContain(EN.incomplete)
      expect(select()).toBeNull()
      expect(hasButton(EN.use)).toBe(false)
      expect(button(EN.check).disabled).toBe(false)
    })

    it('says the search was incomplete when nothing was found', async () => {
      await openLocal()
      await check({ packages: [], incomplete: true })

      expect(text()).toContain(EN.empty)
      expect(text()).toContain(EN.incomplete)
      expect(select()).toBeNull()
    })

    it('says the list is incomplete beside the folders that were found', async () => {
      await openLocal()
      await check({ packages: [A24], incomplete: true })

      expect(options()).toEqual([EN.placeholder, '99101 · 2024 · 12 CityGML file(s)'])
      expect(text()).toContain(EN.incomplete)
      expect(text()).toContain(EN.partial)
    })

    it('shows a failed search with the reason and keeps the manual way open', async () => {
      await openLocal()
      await click(button(EN.check))
      web.fail(web.next('plateau.cachedPackages'), 'CACHE_UNREADABLE', 'Synthetic: access denied')
      await flush()

      expect(text()).toContain(EN.failed)
      expect(text()).toContain('Synthetic: access denied')
      expect(text()).toContain(EN.manual)
      expect(text()).not.toContain(EN.empty)
      expect(select()).toBeNull()
      expect(folderField().disabled).toBe(false)
      expect(hasButton('Browse...')).toBe(true)
      expect(folderField().value).toBe('')

      // And it can be tried again.
      await check()
      expect(text()).not.toContain(EN.failed)
      expect(options().length).toBe(4)
    })

    it.each([
      ['no reply body', null],
      ['no incomplete flag', { packages: [A24] }],
      ['a folder that does not match its code and year', { packages: [{ ...A24, folderPath: `${ROOT}\\99101-2023` }], incomplete: false }],
      ['one bad entry among good ones', { packages: [A24, { ...A23, fileCount: -1 }], incomplete: false }]
    ])('discards a reply with %s and says so, never as an empty cache', async (_name, reply) => {
      await openLocal()
      await check(reply)

      expect(text()).toContain(EN.failed)
      expect(text()).toContain(EN.invalid)
      expect(text()).not.toContain(EN.empty)
      expect(select()).toBeNull()
      expect(folderField().value).toBe('')
    })
  })

  // ─── Project switch, closing and late replies ─────────────────────────────
  describe('stale results', () => {
    it('clears the list on a project switch and keeps the folder field', async () => {
      await openLocal()
      await check()
      await choose('99101-2024')
      await click(button(EN.use))

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      expect(select()).toBeNull()
      expect(hasButton(EN.use)).toBe(false)
      expect(text()).not.toContain(EN.partial)
      expect(button(EN.check).disabled).toBe(false)
      expect(folderField().value).toBe(A24.folderPath)
      // Nothing is looked up again on its own.
      expect(sent('plateau.cachedPackages')).toEqual([{}])
    })

    it('keeps the list when only the title of the same project is announced', async () => {
      await openLocal()
      await check()
      web.event('document.changed', { documentId: 'doc-a', documentTitle: 'Station A (renamed).rvt' })
      await flush()
      expect(options().length).toBe(4)
    })

    it('clears the list when the project closes, and stays clear when it is opened again', async () => {
      await openLocal()
      await check()

      web.event('document.changed', { documentId: '', documentTitle: '' })
      await flush()
      expect(select()).toBeNull()
      web.event('document.changed', { documentId: 'doc-a', documentTitle: 'Station A.rvt' })
      await flush()
      expect(select()).toBeNull()
      expect(sent('plateau.cachedPackages')).toEqual([{}])
    })

    it('drops a reply that was asked for before a project switch', async () => {
      await openLocal()
      await click(button(EN.check))
      const stale = web.next('plateau.cachedPackages')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()

      // The wait is over at once.
      expect(button(EN.check).disabled).toBe(false)
      expect(text()).not.toContain('Reading the Kanizu cache…')
      web.reply(stale, LISTING)
      await flush()
      expect(select()).toBeNull()
      expect(text()).not.toContain(EN.empty)
      expect(folderField().value).toBe('')
    })

    it('drops a late failure the same way', async () => {
      await openLocal()
      await click(button(EN.check))
      const stale = web.next('plateau.cachedPackages')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      web.fail(stale, 'CACHE_UNREADABLE', 'Synthetic: late failure')
      await flush()
      expect(text()).not.toContain(EN.failed)
      expect(text()).not.toContain('Synthetic: late failure')
    })

    it('shows only the answer to the newest check when an older one comes in between', async () => {
      await openLocal()
      await click(button(EN.check))
      const first = web.next('plateau.cachedPackages')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      await click(button(EN.check))
      expect(sent('plateau.cachedPackages')).toEqual([{}, {}])

      // The older reply arrives while the newer check waits.
      web.reply(first, { packages: [A24, A23], incomplete: true })
      await flush()
      expect(select()).toBeNull()
      expect(text()).not.toContain(EN.incomplete)
      expect(button(EN.check).disabled).toBe(true)

      web.reply(web.next('plateau.cachedPackages'), { packages: [B22], incomplete: false })
      await flush()
      expect(options()).toEqual([EN.placeholder, '99203 · 2022 · 1234 CityGML file(s)'])
    })

    it('shows only the newest answer when the older reply comes last', async () => {
      await openLocal()
      await click(button(EN.check))
      const first = web.next('plateau.cachedPackages')
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Station B.rvt' })
      await flush()
      await click(button(EN.check))
      web.reply(web.sent('plateau.cachedPackages')[1], { packages: [B22], incomplete: false })
      await flush()
      expect(options()).toEqual([EN.placeholder, '99203 · 2022 · 1234 CityGML file(s)'])

      web.reply(first, { packages: [], incomplete: true })
      await flush()
      expect(options()).toEqual([EN.placeholder, '99203 · 2022 · 1234 CityGML file(s)'])
      expect(text()).not.toContain(EN.empty)
      expect(text()).not.toContain(EN.incomplete)
    })

    it('forgets the list when the Local step is left, and asks nothing on return', async () => {
      await openLocal()
      await check()
      await choose('99101-2024')
      await click(button(EN.use))

      // The scan leaves the step; its failure returns to it.
      await click(button(EN.scan))
      web.reply(web.next('plateau.scanFolder'), { jobId: 'job-1' })
      await flush()
      expect(hasButton(EN.check)).toBe(false)
      web.event('job.failed', { jobId: 'job-1', error: { code: 'SCAN_FAILED', message: 'Synthetic: folder is gone' } })
      await flush()
      await flush()

      expect(button(EN.check).disabled).toBe(false)
      expect(select()).toBeNull()
      expect(folderField().value).toBe(A24.folderPath)
      expect(sent('plateau.cachedPackages')).toEqual([{}])
    })

    it('ignores a reply that arrives after the page is closed, and starts clean when opened again', async () => {
      await openLocal()
      await click(button(EN.check))
      const stale = web.next('plateau.cachedPackages')
      cleanup?.()
      cleanup = undefined
      expect(() => web.reply(stale, LISTING)).not.toThrow()

      await openLocal()
      expect(select()).toBeNull()
      expect(button(EN.check).disabled).toBe(false)
      expect(folderField().value).toBe('')
      expect(sent('plateau.cachedPackages')).toEqual([{}])
    })
  })
})
