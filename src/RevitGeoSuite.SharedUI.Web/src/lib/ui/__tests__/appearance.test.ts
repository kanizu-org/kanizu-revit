import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// jsdom here has no localStorage; Settings keeps the theme and text size in it.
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

let web: WebView
const root = document.documentElement
const dark = () => root.classList.contains('dark')
const flush = async () => {
  await Promise.resolve()
  await new Promise((resolve) => setTimeout(resolve, 0))
}

beforeEach(() => {
  vi.resetModules()
  web = installWebView()
  root.className = ''
  delete root.dataset.scale
})

afterEach(() => {
  document.body.innerHTML = ''
  localStorage.clear()
})

async function loadTheme() {
  const module = await import('../theme')
  return { ...module, revitAsked: web.next('revitTheme.get') }
}

describe('Match Revit theme', () => {
  it('is the default and follows the theme Revit reports when the shell opens', async () => {
    const { theme, revitAsked } = await loadTheme()
    const { get } = await import('svelte/store')
    expect(get(theme)).toBe('revit')
    // Light until Revit answers.
    expect(dark()).toBe(false)
    web.reply(revitAsked, { theme: 'dark' })
    await flush()
    expect(dark()).toBe(true)
  })

  it('changes live when Revit switches its theme', async () => {
    const { revitAsked } = await loadTheme()
    web.reply(revitAsked, { theme: 'light' })
    await flush()
    expect(dark()).toBe(false)

    web.event('revitTheme.changed', { theme: 'dark' })
    expect(dark()).toBe(true)
    web.event('revitTheme.changed', { theme: 'light' })
    expect(dark()).toBe(false)
  })

  it.each([
    ['Revit cannot say', (request: any) => web.reply(request, { theme: 'unknown' })],
    ['the host fails', (request: any) => web.fail(request, 'RPC_TIMEOUT', 'Synthetic timeout')]
  ])('falls back to light when %s', async (_name, answer) => {
    const { revitAsked } = await loadTheme()
    web.event('revitTheme.changed', { theme: 'dark' })
    expect(dark()).toBe(true)
    answer(revitAsked)
    await flush()
    expect(dark()).toBe(false)
  })

  it('keeps a pinned theme whatever Revit reports, and follows Revit again once Match Revit is chosen', async () => {
    const { theme, revitAsked } = await loadTheme()
    web.reply(revitAsked, { theme: 'dark' })
    await flush()

    theme.set('light')
    expect(dark()).toBe(false)
    web.event('revitTheme.changed', { theme: 'dark' })
    expect(dark()).toBe(false)
    expect(localStorage.getItem('theme')).toBe('light')

    theme.set('revit')
    expect(dark()).toBe(true)
    expect(localStorage.getItem('theme')).toBe('revit')
  })

  it('restores a pinned theme on the next start', async () => {
    localStorage.setItem('theme', 'dark')
    const { theme } = await loadTheme()
    const { get } = await import('svelte/store')
    expect(get(theme)).toBe('dark')
    expect(dark()).toBe(true)
  })

  it('turns the System choice of older builds into Match Revit', async () => {
    localStorage.setItem('theme', 'system')
    const { theme, revitAsked } = await loadTheme()
    const { get } = await import('svelte/store')
    expect(get(theme)).toBe('revit')
    web.reply(revitAsked, { theme: 'dark' })
    await flush()
    expect(dark()).toBe(true)
  })
})

describe('Text size', () => {
  it('starts at 100 % and sets data-scale on the root', async () => {
    const { textScale } = await import('../textScale')
    const { get } = await import('svelte/store')
    expect(get(textScale)).toBe('100')
    expect(root.dataset.scale).toBe('100')
  })

  it('applies and keeps the chosen size', async () => {
    const { textScale } = await import('../textScale')
    textScale.set('115')
    expect(root.dataset.scale).toBe('115')
    expect(localStorage.getItem('textScale')).toBe('115')

    vi.resetModules()
    delete root.dataset.scale
    await import('../textScale')
    expect(root.dataset.scale).toBe('115')
  })

  it('ignores a stored size Settings does not offer', async () => {
    localStorage.setItem('textScale', '130')
    const { textScale } = await import('../textScale')
    const { get } = await import('svelte/store')
    expect(get(textScale)).toBe('100')
    expect(root.dataset.scale).toBe('100')
  })
})

describe('Settings › Appearance', () => {
  it('offers Match Revit, Light and Dark, and 90, 100 and 115 % text, and applies each choice', async () => {
    const svelte = await import('svelte')
    const { default: SettingsDialog } = await import('$lib/shell/SettingsDialog.svelte')
    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = svelte.mount(SettingsDialog, { target, props: { open: true } })
    svelte.flushSync()
    web.reply(web.next('localization.getAll'), hostStrings('english'))
    web.reply(web.next('revitTheme.get'), { theme: 'dark' })
    await flush()
    svelte.flushSync()

    const group = (label: string) => target.querySelector<HTMLElement>(`[aria-label="${label}"]`)!
    const option = (label: string, name: string) =>
      Array.from(group(label).querySelectorAll<HTMLButtonElement>('button')).find((b) => b.textContent?.trim() === name)!
    expect(Array.from(group('Theme').querySelectorAll('button'), (b) => b.textContent?.trim())).toEqual(['Match Revit', 'Light', 'Dark'])
    expect(Array.from(group('Text size').querySelectorAll('button'), (b) => b.textContent?.trim())).toEqual(['90%', '100%', '115%'])
    expect(dark()).toBe(true)

    option('Theme', 'Light').click()
    svelte.flushSync()
    expect(dark()).toBe(false)
    option('Text size', '115%').click()
    svelte.flushSync()
    expect(root.dataset.scale).toBe('115')
    expect(localStorage.getItem('textScale')).toBe('115')

    svelte.unmount(instance)
  })
})
