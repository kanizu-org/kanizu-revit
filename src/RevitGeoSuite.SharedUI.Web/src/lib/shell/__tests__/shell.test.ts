import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// jsdom has no matchMedia; the theme store and the fold query read it when they load.
vi.hoisted(() => {
  window.matchMedia = ((query: string) => ({
    matches: false,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {}
  })) as unknown as typeof window.matchMedia
})
// The status bar checks need Japanese strings too, so $t reads a dictionary the tests set.
const lang = vi.hoisted(() => ({ set: (_: Record<string, string>) => {} }))
vi.mock('$lib/i18n', async (importOriginal) => {
  const real = await importOriginal<typeof import('$lib/i18n')>()
  const { derived, writable } = await import('svelte/store')
  const strings = writable<Record<string, string>>({})
  lang.set = strings.set
  return { ...real, t: derived(strings, ($s) => (key: string, fallback?: string) => $s[key] || fallback || key) }
})
import { flushSync, mount, unmount } from 'svelte'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

// Japanese strings as UiLocalizer.cs ships them: the second definition of each key is Japanese.
const japanese: Record<string, string> = (() => {
  const source = uiLocalizerSource
  const out: Record<string, string> = {}
  const seen = new Set<string>()
  for (const match of source.matchAll(/\["(Status\.[A-Za-z]+)"\] = "([^"]*)"/g)) {
    if (seen.has(match[1])) out[match[1]] = match[2]
    seen.add(match[1])
  }
  return out
})()
import Sidebar from '../Sidebar.svelte'
import StatusBar from '../StatusBar.svelte'
import TitleBar from '../TitleBar.svelte'
import ContinueBar from '../ContinueBar.svelte'
import FormatChooser from '../../../routes/export/steps/FormatChooser.svelte'
import SettingsDialog from '../SettingsDialog.svelte'
import { parseUiLocalizer } from '$lib/bridge/mock/strings'
import { i18n } from '$lib/i18n'
import { focusRequest, readiness } from '../readiness'
import { NO_PROJECT, projectSnapshot } from '$lib/project/snapshot'
import { ALL_ENTRIES, NAV, canonicalRoute, entryFor, format } from '../nav'
import { stepNumber, workflow } from '../workflow'

describe('nav', () => {
  // The ribbon's five jobs (REVIT-RIBBON): panel, large button, address.
  const JOBS = [
    ['Project', 'Project', '/project'],
    ['Station', 'Kanizu Sync', '/sync'],
    ['Station', 'PLATEAU Context', '/context'],
    ['Deliver', 'Export', '/export'],
    ['Deliver', 'Check', '/check']
  ]

  it('lists the ribbon panels and large buttons, in ribbon order, on the ribbon addresses', () => {
    const primaries = NAV.flatMap((group) => group.entries.filter((entry) => !entry.under).map((entry) => [group.fallback, entry.fallback, entry.route]))
    expect(primaries).toEqual(JOBS)
    expect(NAV.map((group) => group.fallback)).toEqual(['Project', 'Station', 'Deliver'])
  })

  it('keeps Coordinates under Project and GeoPackage under Export, right after their job', () => {
    const under = (route: string) => {
      const group = NAV.find((g) => g.entries.some((entry) => entry.route === route))!
      const index = group.entries.findIndex((entry) => entry.route === route)
      return { parent: group.entries[index].under, before: group.entries[index - 1]?.route, label: group.entries[index].fallback }
    }
    expect(under('/georeference')).toEqual({ parent: '/project', before: '/project', label: 'Coordinates' })
    expect(under('/export/geopackage')).toEqual({ parent: '/export', before: '/export', label: 'GeoPackage' })
  })

  it('maps every route, including sub-routes, to its sidebar entry', () => {
    expect(entryFor('/georeference')?.fallback).toBe('Coordinates')
    expect(entryFor('/export/geopackage')?.route).toBe('/export/geopackage')
    expect(entryFor('/export/tiles3d')?.route).toBe('/export')
    expect(entryFor('/check/drift')?.route).toBe('/check')
    expect(entryFor('/check')?.fallback).toBe('Check')
    expect(entryFor('/settings')).toBeUndefined()
    expect(entryFor('/nowhere')).toBeUndefined()
  })

  it('opens the old Send addresses in Kanizu Sync and lists Send nowhere else', () => {
    expect(canonicalRoute('/send')).toBe('/sync/send')
    expect(canonicalRoute('/send/now')).toBe('/sync/send')
    expect(canonicalRoute('/export')).toBe('/export')
    expect(entryFor(canonicalRoute('/send/now'))?.route).toBe('/sync')
    expect(entryFor('/project')?.fallback).toBe('Project')
    expect(ALL_ENTRIES.some((entry) => entry.route.startsWith('/send'))).toBe(false)
    expect(new Set(ALL_ENTRIES.map((e) => e.route)).size).toBe(ALL_ENTRIES.length)
  })

  it('opens the earlier Import and GIS standard addresses on Context and Check, and lists them nowhere', () => {
    expect(canonicalRoute('/import')).toBe('/context')
    expect(canonicalRoute('/gis-standard')).toBe('/check')
    expect(canonicalRoute('/gis-standard/drift')).toBe('/check/drift')
    expect(entryFor(canonicalRoute('/import'))?.fallback).toBe('PLATEAU Context')
    expect(entryFor(canonicalRoute('/gis-standard/drift'))?.fallback).toBe('Check')
    expect(ALL_ENTRIES.some((entry) => entry.route.startsWith('/import') || entry.route.startsWith('/gis-standard'))).toBe(false)
  })

  it('names the frame with its own keys, in English and Japanese, and no page borrows them', () => {
    const tables = parseUiLocalizer(uiLocalizerSource)
    const chrome = [...NAV, ...ALL_ENTRIES]
    for (const { labelKey, fallback } of chrome) {
      expect(labelKey, labelKey).toMatch(/^Shell\.Nav\./)
      expect(tables.english[labelKey], labelKey).toBe(fallback)
      expect(tables.japanese[labelKey], labelKey).toBeTruthy()
    }
    expect(new Set(chrome.map((item) => item.labelKey)).size).toBe(chrome.length)
    // Japanese names every job; only the product and format names stay as they are.
    const same = chrome.filter(({ labelKey }) => tables.japanese[labelKey] === tables.english[labelKey]).map((item) => item.fallback)
    expect(same).toEqual(['GeoPackage'])

    const pages = import.meta.glob(['/src/**/*.svelte', '/src/**/*.ts', '!/src/**/__tests__/**', '!/src/lib/shell/nav.ts'], { query: '?raw', import: 'default', eager: true }) as Record<string, string>
    expect(Object.keys(pages).length).toBeGreaterThan(50)
    for (const [path, text] of Object.entries(pages)) expect(text.includes('Shell.Nav.'), path).toBe(false)
  })

  it('fills numbered placeholders', () => {
    expect(format('Step {0} of {1}', 2, 5)).toBe('Step 2 of 5')
    expect(format('ステップ {0} / {1}', 3, 6)).toBe('ステップ 3 / 6')
  })

  it('counts the current step from 1', () => {
    expect(stepNumber({ steps: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], current: 'b' })).toBe(2)
  })
})

describe('Sidebar', () => {
  let instance: ReturnType<typeof mount> | undefined
  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    workflow.set(null)
    document.body.innerHTML = ''
  })

  function sidebar(currentRoute: string) {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(Sidebar, { target, props: { currentRoute } })
    flushSync()
    return target
  }

  it('marks the active entry and lists its published steps', () => {
    workflow.set({
      route: '/georeference',
      steps: [
        { id: 'review', label: 'Review' },
        { id: 'apply', label: 'Apply' }
      ],
      current: 'apply',
      completed: new Set(['review'])
    })
    const target = sidebar('/georeference')

    expect(target.querySelector('[aria-current="page"]')?.textContent).toContain('Coordinates')
    expect(target.querySelector('[aria-current="step"]')?.textContent).toContain('Apply')
    expect(target.querySelectorAll('ol li')).toHaveLength(2)
  })

  it('keeps the readiness marks: waiting on the jobs that need coordinates, never on Project or Kanizu Sync', () => {
    readiness.set({ status: 'blocked', findings: [{ code: 'missing-crs', severity: 'error', message: 'No CRS' } as any], loaded: true })
    const target = sidebar('/project')
    const mark = (label: string) =>
      Array.from(target.querySelectorAll('nav > div button')).find((button) => button.textContent?.trim().startsWith(label))?.querySelector('.sr-only')?.textContent ?? null

    expect(mark('Coordinates')).toBe('1 error(s) to fix here')
    expect(mark('Project')).toBeNull()
    expect(mark('Kanizu Sync')).toBeNull()
    for (const label of ['PLATEAU Context', 'Export', 'GeoPackage', 'Check']) expect(mark(label), label).toBe('Set up Georeference first')
    // A mark is guidance: every entry still opens its page.
    expect(target.querySelectorAll('nav > div button:disabled')).toHaveLength(0)
    readiness.set({ status: 'unknown', findings: [], loaded: false })
  })

  it('names every entry and Settings for the keyboard and screen readers on the narrow rail', async () => {
    vi.resetModules()
    const matchMedia = window.matchMedia
    window.matchMedia = ((query: string) => ({ matches: true, media: query, addEventListener: () => {}, removeEventListener: () => {} })) as unknown as typeof window.matchMedia
    try {
      // A fresh module graph, so the fold query is read again; the component and its runtime go together.
      const fresh = await import('svelte')
      const { default: NarrowSidebar } = await import('../Sidebar.svelte')
      const target = document.createElement('div')
      document.body.appendChild(target)
      const rail = fresh.mount(NarrowSidebar, { target, props: { currentRoute: '/context' } })
      fresh.flushSync()

      const labels = Array.from(target.querySelectorAll('nav button')).map((button) => button.getAttribute('aria-label'))
      expect(labels).toEqual(['Project', 'Coordinates', 'Kanizu Sync', 'PLATEAU Context', 'Export', 'GeoPackage', 'Check', 'Settings'])
      expect(target.querySelector('[aria-current="page"]')?.getAttribute('title')).toBe('PLATEAU Context')
      expect(target.querySelectorAll('nav h2')).toHaveLength(0)
      fresh.unmount(rail)
    } finally {
      window.matchMedia = matchMedia
    }
  })
})

describe('Status bar and title bar', () => {
  let instance: ReturnType<typeof mount> | undefined
  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    readiness.set({ status: 'unknown', findings: [], loaded: false })
    focusRequest.set(null)
    lang.set({})
    window.location.hash = ''
    document.body.innerHTML = ''
  })

  const text = (line: Element) => line.textContent?.replace(/\s+/g, ' ').trim()

  function render(component: any) {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(component, { target, props: {} })
    flushSync()
    return target
  }

  it('names the georeference as the subject of the readiness line', () => {
    readiness.set({
      status: 'needsattention',
      findings: [{ code: 'unknown-confidence', severity: 'warning', message: 'Confidence not recorded' } as any],
      loaded: true
    })
    const line = render(StatusBar).querySelector('[role="status"]')!
    expect(line.textContent?.replace(/\s+/g, ' ').trim()).toMatch(/^Georeference: \S/)
    // The status word is for screen readers only; the dot and the tooltip show it.
    expect([...line.querySelectorAll(':not(.sr-only)')].some((e) => e.childNodes[0]?.textContent === 'Needs attention')).toBe(false)
    expect(line.querySelector('.sr-only')?.textContent).toBe('Needs attention')
    expect(line.hasAttribute('title')).toBe(false)
    expect(line.querySelector('[title="Needs attention"]')?.getAttribute('aria-hidden')).toBe('true')
  })

  it('says the georeference is ready when nothing needs fixing', () => {
    readiness.set({ status: 'ready', findings: [], loaded: true })
    const line = render(StatusBar).querySelector('[role="status"]')!
    expect(line.textContent?.replace(/\s+/g, ' ').trim()).toBe('Georeference: Ready')
  })

  it('links a problem that has a place to be fixed, and says the status to screen readers', () => {
    readiness.set({
      status: 'blocked',
      findings: [
        { code: 'unknown-confidence', severity: 'warning', message: 'Confidence not recorded' } as any,
        { code: 'missing-crs', severity: 'error', message: 'No CRS' } as any
      ],
      loaded: true
    })
    const line = render(StatusBar).querySelector('[role="status"]')!
    const link = line.querySelector('button')!
    // Errors come first, so the line names the missing CRS, not the warning.
    expect(link.textContent).toBe('Missing crs')
    expect(line.querySelector('.sr-only')?.textContent).toBe('Blocked')
    link.click()
    expect(window.location.hash).toBe('#/georeference')
  })

  it('shows a model finding with nowhere to go as text, without the georeference subject', () => {
    lang.set({ 'Georef.Finding.read-only-document': 'Read-only model' })
    readiness.set({ status: 'blocked', findings: [{ code: 'read-only-document', severity: 'error', message: 'Read-only' } as any], loaded: true })
    const line = render(StatusBar).querySelector('[role="status"]')!
    expect(line.querySelector('button')).toBeNull()
    expect(text(line)).toBe('Read-only model Blocked')
  })

  it('does not name the georeference when the only model finding is an info, as for a read-only model', () => {
    readiness.set({ status: 'needsattention', findings: [{ code: 'read-only-document', severity: 'info', message: 'Read-only' } as any], loaded: true })
    const line = render(StatusBar).querySelector('[role="status"]')!
    expect(text(line)).toBe('Needs attention')
  })

  it('says unknown when readiness could not be checked', () => {
    readiness.set({ status: 'unknown', findings: [], loaded: true })
    const line = render(StatusBar).querySelector('[role="status"]')!
    expect(text(line)).toBe('Georeference: Unknown')
    expect(line.querySelector('.sr-only')).toBeNull()
  })

  it('keeps one space after the subject in English and none after the Japanese colon', () => {
    // Nothing else spaces the subject from what follows (the wrapper has no gap), so the string
    // carries its own space and must keep it.
    readiness.set({ status: 'ready', findings: [], loaded: true })
    const subject = () => document.querySelector('[role="status"] .whitespace-pre')!.textContent
    render(StatusBar)
    expect(subject()).toBe('Georeference: ')
    unmount(instance!)
    document.body.innerHTML = ''
    // The shipped Japanese strings, read from the localizer itself.
    lang.set(japanese)
    instance = undefined
    render(StatusBar)
    expect(subject()).toBe(japanese['Status.Subject'])
    expect(subject()).toMatch(/：$/)
    expect(document.querySelector('[role="status"] [title]')!.getAttribute('title')).toBe(japanese['Status.Ready'])
  })

  it('switches the language from Settings', () => {
    const setLanguage = vi.spyOn(i18n, 'setLanguage').mockResolvedValue(undefined as any)
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(SettingsDialog, { target, props: { open: true } })
    flushSync()
    const japanese = [...document.querySelectorAll('[role="radio"], button')].find((e) => e.textContent?.trim() === '日本語') as HTMLElement
    expect(japanese).toBeTruthy()
    japanese.click()
    expect(setLanguage).toHaveBeenCalledWith('japanese')
    setLanguage.mockRestore()
  })

  it('lays Settings out as Appearance beside Updates and help, with Cesium ion below', () => {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(SettingsDialog, { target, props: { open: true } })
    flushSync()
    const headings = [...document.querySelectorAll('section > h3')].map((h) => h.textContent?.trim())
    expect(headings).toEqual(['Appearance', 'Updates and help', 'Cesium ion'])
  })

  it('has no language switch: it lives in Settings only', () => {
    const bar = render(TitleBar)
    expect(bar.textContent).not.toContain('日本語')
    expect(bar.querySelector('[role="radiogroup"]')).toBeNull()
  })

  it('names the CRS with its EPSG code in the status bar in both English and Japanese (rgs-14)', () => {
    const tables = parseUiLocalizer(uiLocalizerSource)
    lang.set(tables.english)
    projectSnapshot.set({ state: 'active', documentId: 'doc-a', revision: 1, crsEpsg: 6677 })
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(StatusBar, { target, props: {} })
    flushSync()
    expect(target.textContent).toContain('JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)')

    unmount(instance)
    document.body.innerHTML = ''
    lang.set(tables.japanese)
    const targetJa = document.createElement('div')
    document.body.appendChild(targetJa)
    instance = mount(StatusBar, { target: targetJa, props: {} })
    flushSync()
    expect(targetJa.textContent).toContain('JGD2011 平面直角座標系 第IX系（EPSG:6677）')
    projectSnapshot.set(NO_PROJECT)
  })

  it('opens where each project segment is put right, and marks review and blocked with an icon as well as colour', () => {
    projectSnapshot.set({ state: 'active', documentId: 'doc-a', revision: 1, crsEpsg: null, templateStatus: 'current', syncState: 'gdbAhead' })
    const bar = render(StatusBar)
    const segment = (id: string) => bar.querySelector(`[data-segment="${id}"]`) as HTMLButtonElement
    expect([...bar.querySelectorAll('[data-segment]')].map((e) => e.getAttribute('data-segment'))).toEqual(['station', 'coordinates', 'template', 'sync'])
    expect(segment('coordinates').dataset.tone).toBe('blocked')
    expect(segment('coordinates').className).toContain('text-destructive-text')
    expect(segment('coordinates').querySelector('svg')).not.toBeNull()
    segment('sync').click()
    expect(window.location.hash).toBe('#/sync/review')
    segment('coordinates').click()
    expect(window.location.hash).toBe('#/georeference')
    projectSnapshot.set(NO_PROJECT)
    flushSync()
    expect(bar.querySelector('[data-segment]')).toBeNull()
  })

  it('supports an x icon or none on ContinueBar Cancel instead of forcing a back arrow (rgs-17)', () => {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(ContinueBar, {
      target,
      props: { onback: () => {}, backLabel: 'Cancel', backIcon: 'x', context: 'GIS package → \\\\share\\JRTokyoSta' }
    })
    flushSync()

    const cancelButton = target.querySelector('button')!
    expect(cancelButton.textContent).toContain('Cancel')
    expect(cancelButton.querySelector('svg')?.getAttribute('data-icon')).toBe('x')
    expect(target.textContent).toContain('GIS package → \\\\share\\JRTokyoSta')
  })
})

describe('TitleBar', () => {
  let instance: ReturnType<typeof mount> | undefined
  beforeEach(() => lang.set({}))
  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    document.body.innerHTML = ''
  })

  it('displays Kanizu Revit branding instead of RevitGeoSuite', () => {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(TitleBar, { target, props: { toolName: 'Georeference', documentName: 'Station.rvt' } })
    flushSync()

    expect(target.textContent).toContain('Kanizu Revit')
    expect(target.textContent).not.toContain('RevitGeoSuite')
  })
})

describe('FormatChooser', () => {
  let instance: ReturnType<typeof mount> | undefined
  beforeEach(() => lang.set({}))
  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    document.body.innerHTML = ''
  })

  it('hides CityGML export for Kanizu Revit v1', () => {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(FormatChooser, {
      target,
      props: {
        openCesiumExport: () => {},
        openFloorPlanExport: () => {},
        selectFormat: () => {}
      }
    })
    flushSync()

    expect(target.textContent).not.toContain('CityGML')
    expect(target.textContent).toContain('3D Tiles')
    expect(target.textContent).toContain('GeoPackage / Shapefile')
  })
})
