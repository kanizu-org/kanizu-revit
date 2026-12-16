import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// jsdom here has no localStorage; older builds kept the ion token in it.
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

import { parseUiLocalizer } from '$lib/bridge/mock/strings'
import { hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

const LEGACY = 'import.osm.ionToken'
const TOKEN = 'synthetic-ion-token'
const RELEASES = 'https://github.com/kanizu-org/kanizu-revit/releases/latest'

let web: WebView
let target: HTMLElement
let cleanup: (() => void) | undefined
let flushSync: () => void = () => {}

const flush = async () => {
  await Promise.resolve()
  await new Promise((resolve) => setTimeout(resolve, 0))
  flushSync()
}
const text = () => target.textContent ?? ''
const button = (label: string) => {
  const found = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) => b.textContent?.trim() === label)
  if (!found) throw new Error(`no button ${label}`)
  return found
}
const click = async (element: HTMLElement) => {
  element.click()
  await flush()
}
const type = async (id: string, value: string) => {
  const input = target.querySelector<HTMLInputElement>(`#${id}`)!
  input.value = value
  input.dispatchEvent(new Event('input', { bubbles: true }))
  await flush()
}

beforeEach(() => {
  vi.resetModules()
  web = installWebView()
})

afterEach(() => {
  cleanup?.()
  cleanup = undefined
  document.body.innerHTML = ''
  localStorage.clear()
})

async function openSettings() {
  const svelte = await import('svelte')
  flushSync = svelte.flushSync
  const { default: SettingsDialog } = await import('$lib/shell/SettingsDialog.svelte')
  target = document.createElement('div')
  document.body.appendChild(target)
  const instance = svelte.mount(SettingsDialog, { target, props: { open: true } })
  cleanup = () => svelte.unmount(instance)
  flushSync()
  web.reply(web.next('localization.getAll'), hostStrings('english'))
  await flush()
}

describe('Cesium ion token kept by the host', () => {
  it('moves a token an older build left in the page to the host, then removes it from the page', async () => {
    localStorage.setItem(LEGACY, `${TOKEN}\n`)
    const { ionToken, loadIonToken } = await import('../ionToken')
    const { get } = await import('svelte/store')

    const loading = loadIonToken()
    await Promise.resolve()
    // Only into an empty slot: the host keeps a token the user saved since.
    expect(web.sent('cesiumIon.token.set').map((m) => m.payload)).toEqual([{ token: TOKEN, ifAbsent: true }])
    web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
    await loading

    expect(localStorage.getItem(LEGACY)).toBeNull()
    expect(get(ionToken)).toEqual({ known: true, hasToken: true })
    expect(web.sent('cesiumIon.token.get')).toEqual([])
    // Once per page.
    await loadIonToken()
    expect(web.sent('cesiumIon.token.set')).toHaveLength(1)
  })

  it('keeps the old token in the page while the host cannot be reached, and moves it on the next try', async () => {
    localStorage.setItem(LEGACY, TOKEN)
    const { loadIonToken } = await import('../ionToken')

    const first = loadIonToken()
    await Promise.resolve()
    web.fail(web.next('cesiumIon.token.set'), 'RPC_TIMEOUT', 'Synthetic timeout')
    await first
    expect(localStorage.getItem(LEGACY)).toBe(TOKEN)

    const second = loadIonToken()
    await Promise.resolve()
    web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
    await second
    expect(localStorage.getItem(LEGACY)).toBeNull()
  })

  it('keeps the old token in the page when the host cannot store it, and moves it on the next try', async () => {
    localStorage.setItem(LEGACY, TOKEN)
    const { ionToken, loadIonToken } = await import('../ionToken')
    const { get } = await import('svelte/store')

    const first = loadIonToken()
    await Promise.resolve()
    web.fail(web.next('cesiumIon.token.set'), 'ION_TOKEN_UNAVAILABLE', 'Synthetic DPAPI failure')
    await first
    expect(localStorage.getItem(LEGACY)).toBe(TOKEN)
    expect(get(ionToken).known).toBe(false)

    const second = loadIonToken()
    await Promise.resolve()
    expect(web.sent('cesiumIon.token.set').map((m) => m.payload)).toEqual([
      { token: TOKEN, ifAbsent: true },
      { token: TOKEN, ifAbsent: true }
    ])
    web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
    await second
    expect(localStorage.getItem(LEGACY)).toBeNull()
  })

  it('keeps the old token in the page when the host answers without a saved token, and moves it on the next try', async () => {
    localStorage.setItem(LEGACY, TOKEN)
    const { ionToken, loadIonToken } = await import('../ionToken')
    const { get } = await import('svelte/store')

    const first = loadIonToken()
    await Promise.resolve()
    web.reply(web.next('cesiumIon.token.set'), { hasToken: false })
    await first
    expect(localStorage.getItem(LEGACY)).toBe(TOKEN)
    expect(get(ionToken)).toEqual({ known: true, hasToken: false })

    // The next launch.
    vi.resetModules()
    const second = (await import('../ionToken')).loadIonToken()
    await Promise.resolve()
    expect(web.sent('cesiumIon.token.set').map((m) => m.payload)).toEqual([
      { token: TOKEN, ifAbsent: true },
      { token: TOKEN, ifAbsent: true }
    ])
    web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
    await second
    expect(localStorage.getItem(LEGACY)).toBeNull()
  })

  it.each([
    ['saving a new token', 'cesiumIon.token.set', true],
    ['removing the token', 'cesiumIon.token.clear', false]
  ])('retires an old token left in the page when %s, so a reload cannot bring it back', async (_, method, hasToken) => {
    localStorage.setItem(LEGACY, TOKEN)
    const { clearIonToken, saveIonToken } = await import('../ionToken')

    const done = hasToken ? saveIonToken('synthetic-new-token') : clearIonToken()
    await flush()
    web.reply(web.next(method), { hasToken })
    await done
    expect(localStorage.getItem(LEGACY)).toBeNull()

    // The next launch.
    vi.resetModules()
    const { ionToken, loadIonToken } = await import('../ionToken')
    const { get } = await import('svelte/store')
    const loading = loadIonToken()
    await Promise.resolve()
    web.reply(web.next('cesiumIon.token.get'), { hasToken })
    await loading
    expect(web.sent('cesiumIon.token.set').filter((m) => (m.payload as { ifAbsent: boolean }).ifAbsent)).toEqual([])
    expect(get(ionToken)).toEqual({ known: true, hasToken })
  })

  it('lets Save and Remove wait for a move still under way, so the move cannot land after them', async () => {
    localStorage.setItem(LEGACY, TOKEN)
    const { clearIonToken, loadIonToken } = await import('../ionToken')

    const loading = loadIonToken()
    await Promise.resolve()
    const clearing = clearIonToken()
    await flush()
    expect(web.sent('cesiumIon.token.clear')).toEqual([])

    web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
    await loading
    await flush()
    web.reply(web.next('cesiumIon.token.clear'), { hasToken: false })
    await clearing
    expect(localStorage.getItem(LEGACY)).toBeNull()
  })

  it('drops an old token the host refuses and asks whether one is saved', async () => {
    localStorage.setItem(LEGACY, 'not a token')
    const { ionToken, loadIonToken } = await import('../ionToken')
    const { get } = await import('svelte/store')

    const loading = loadIonToken()
    await Promise.resolve()
    web.fail(web.next('cesiumIon.token.set'), 'ION_TOKEN_INVALID', 'Synthetic refusal')
    await flush()
    web.reply(web.next('cesiumIon.token.get'), { hasToken: false })
    await loading

    expect(localStorage.getItem(LEGACY)).toBeNull()
    expect(get(ionToken)).toEqual({ known: true, hasToken: false })
  })

  it('saves, replaces and removes the token from Settings without the page keeping it', async () => {
    await openSettings()
    web.reply(web.next('cesiumIon.token.get'), { hasToken: false })
    await flush()
    expect(text()).toContain('No token is saved.')
    expect(button('Save token').disabled).toBe(true)

    await type('settings-ion-token', `  ${TOKEN} `)
    await click(button('Save token'))
    expect(web.sent('cesiumIon.token.set').map((m) => m.payload)).toEqual([{ token: TOKEN, ifAbsent: false }])
    web.reply(web.next('cesiumIon.token.set'), { hasToken: true })
    await flush()
    expect(text()).toContain('A token is saved.')
    expect(target.querySelector('#settings-ion-token')).toBeNull()
    expect(target.innerHTML).not.toContain(TOKEN)

    await click(button('Replace'))
    expect(target.querySelector<HTMLInputElement>('#settings-ion-token')!.value).toBe('')
    await click(button('Cancel'))
    expect(target.querySelector('#settings-ion-token')).toBeNull()

    await click(button('Remove'))
    web.reply(web.next('cesiumIon.token.clear'), { hasToken: false })
    await flush()
    expect(text()).toContain('No token is saved.')
    expect(localStorage.getItem(LEGACY)).toBeNull()
  })

  it('says why the host refused a token and keeps what was typed', async () => {
    await openSettings()
    web.reply(web.next('cesiumIon.token.get'), { hasToken: false })
    await flush()

    await type('settings-ion-token', 'two words')
    await click(button('Save token'))
    web.fail(web.next('cesiumIon.token.set'), 'ION_TOKEN_INVALID', 'Synthetic refusal')
    await flush()
    expect(text()).toContain('That is not a Cesium ion access token. Paste it as one line with no spaces.')
    expect(target.querySelector<HTMLInputElement>('#settings-ion-token')!.value).toBe('two words')

    await click(button('Save token'))
    web.fail(web.next('cesiumIon.token.set'), 'ION_TOKEN_UNAVAILABLE', 'Synthetic DPAPI failure')
    await flush()
    expect(text()).toContain('The token could not be saved on this computer.')
  })
})

describe('Settings, Updates, Check now', () => {
  const result = (status: string, latestVersion = '0.1.61') => ({ status, currentVersion: '0.1.60', latestVersion, revitYear: '2024', releasesUrl: RELEASES })
  const banner = () => target.querySelector('section[aria-labelledby="settings-updates"] [role="status"], section[aria-labelledby="settings-updates"] [role="alert"]')?.textContent?.trim() ?? ''

  async function check(answer: (request: ReturnType<WebView['next']>) => void) {
    await click(button('Check now'))
    expect(text()).toContain('Checking for a newer Kanizu Revit…')
    expect(button('Check now').disabled).toBe(true)
    answer(web.next('updates.check'))
    await flush()
  }

  it.each([
    ['upToDate', 'Kanizu Revit 0.1.60 is the latest version.'],
    ['available', 'Kanizu Revit 0.1.61 is available (you have 0.1.60).Revit asks in its update dialog whether to install it.'],
    ['ready', 'Kanizu Revit 0.1.61 is downloaded and ready (you have 0.1.60).Revit asks in its update dialog whether to install it.'],
    ['pending', 'Kanizu Revit 0.1.61 will be installed when Revit closes.'],
    ['noInstallerForYear', 'Kanizu Revit 0.1.61 has no installer for Revit 2024 yet.'],
    ['busy', 'Kanizu Revit is already checking for or downloading an update.'],
    ['devBuild', 'This is a development build without a release version, so it does not check for updates.'],
    ['failed', `Could not check for updates.Check the internet connection, or open the releases page: ${RELEASES}`]
  ])('shows %s from the host check', async (status, shown) => {
    await openSettings()
    await check((request) => web.reply(request, result(status)))
    expect(web.sent('updates.check').map((m) => m.payload)).toEqual([{}])
    expect(banner()).toBe(shown)
    expect(button('Check now').disabled).toBe(false)
  })

  it('says the check failed when the host does not answer, and can check again', async () => {
    await openSettings()
    await check((request) => web.fail(request, 'RPC_TIMEOUT', 'Synthetic timeout'))
    expect(banner()).toBe('Could not check for updates.')

    await check((request) => web.reply(request, result('upToDate')))
    expect(banner()).toBe('Kanizu Revit 0.1.60 is the latest version.')
    expect(web.sent('updates.check')).toHaveLength(2)
  })
})

describe('Settings translations', () => {
  const sources = import.meta.glob(['/src/lib/shell/SettingsDialog.svelte', '/src/lib/settings/*.svelte', '/src/lib/settings/*.ts'], { query: '?raw', import: 'default', eager: true }) as Record<string, string>
  const USE = /\$?t\(\s*'([A-Za-z][A-Za-z0-9.]+)'\s*,\s*'((?:[^'\\]|\\.)*)'\s*\)/g
  const host = parseUiLocalizer(uiLocalizerSource)
  const fallbacks = new Map<string, Set<string>>()
  for (const source of Object.values(sources)) {
    for (const match of source.matchAll(USE)) {
      if (!fallbacks.has(match[1])) fallbacks.set(match[1], new Set())
      fallbacks.get(match[1])!.add(match[2].replace(/\\'/g, "'"))
    }
  }
  const placeholders = (value: string) => (value.match(/\{\d+\}/g) ?? []).sort()

  it('registers every key it uses in English and Japanese, with the fallback as the English', () => {
    expect(fallbacks.size).toBeGreaterThanOrEqual(30)
    for (const [key, texts] of fallbacks) {
      expect([...texts], key).toEqual([host.english[key]])
      expect(host.japanese[key], key).toBeTruthy()
    }
  })

  it('translates each sentence and keeps its placeholders', () => {
    for (const key of fallbacks.keys()) {
      expect(placeholders(host.japanese[key]), key).toEqual(placeholders(host.english[key]))
      // "Cesium ion" is a product name in both languages.
      if (key !== 'Settings.Ion') expect(host.japanese[key], key).toMatch(/[぀-ヿ一-鿿]/)
    }
  })
})
