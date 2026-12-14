import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { RpcEnvelope } from '$lib/bridge/rpc'
import { MUTATING } from '$lib/project/__tests__/webview'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'
import panelSource from '../DriftPanel.svelte?raw'
import appliedBannerSource from '../AppliedBanner.svelte?raw'

type MessageHandler = (event: MessageEvent) => void

let messageHandlers: MessageHandler[] = []
let postedMessages: RpcEnvelope[] = []

function setupMockWebView(): void {
  const mockWebview = {
    addEventListener: vi.fn((event: string, handler: MessageHandler) => {
      if (event === 'message') {
        messageHandlers.push(handler)
      }
    }),
    postMessage: vi.fn((msg: RpcEnvelope) => {
      postedMessages.push(msg)
    })
  }

  Object.defineProperty(window, 'chrome', {
    value: { webview: mockWebview },
    writable: true,
    configurable: true
  })
}

function reply(req: RpcEnvelope, payload: unknown): void {
  const event = new MessageEvent('message', {
    data: { kind: 'res', id: req.id, method: req.method, payload } satisfies RpcEnvelope
  })
  messageHandlers.forEach((handler) => handler(event))
}

function replyError(req: RpcEnvelope, message: string, code = 'HOST_ERROR'): void {
  const event = new MessageEvent('message', {
    data: { kind: 'res', id: req.id, method: req.method, error: { code, message } } satisfies RpcEnvelope
  })
  messageHandlers.forEach((handler) => handler(event))
}

function hostEvent(method: string, payload: unknown): void {
  const event = new MessageEvent('message', { data: { kind: 'evt', method, payload } satisfies RpcEnvelope })
  messageHandlers.forEach((handler) => handler(event))
}

// Invented projects A and B, their station folders and drift files. Nothing here is delivered data.
const stationPath = 'P:\\Stations\\A\\gis-drift\\m1.gis-drift.json'
const pickedPath = 'P:\\Scratch\\picked.gis-drift.json'

const uncontested = {
  uniqueId: 'u-1',
  layer: 'unit',
  field: 'name',
  feature: '北改札',
  parameter: 'name',
  binding: 'instance',
  oldValue: '改札',
  newValue: '北改札',
  conflict: false,
  label: 'unit 北改札 name: name 改札 to 北改札'
}
const conflict = {
  uniqueId: 'u-2',
  layer: 'unit',
  field: 'category',
  feature: '店舗',
  parameter: 'category',
  binding: 'instance',
  oldValue: 'retail',
  newValue: 'walkway',
  conflict: true,
  label: 'unit 店舗 category: category retail to walkway (also changed in Revit since the last apply)'
}
const hours = {
  uniqueId: 'u-3',
  layer: 'unit',
  field: 'shop_hours',
  feature: '売店',
  parameter: 'kanizu_shop_hours',
  binding: 'type',
  oldValue: '9-21',
  newValue: '10-20',
  conflict: false,
  label: 'unit 売店 shop_hours: kanizu_shop_hours 9-21 to 10-20'
}

function sampleDrift(overrides: Record<string, unknown> = {}) {
  return {
    cancelled: false,
    source: 'station',
    path: stationPath,
    documentTitle: 'Station.rvt',
    modelKey: 'm1',
    fileModel: 'm1',
    stationFolder: 'P:\\Stations\\A',
    expectedPath: stationPath,
    appliedVersion: 'revit/a/20261110T000000Z-aaaaaaaa',
    reviewStamp: 'stamp-a1',
    changes: [uncontested, conflict],
    shapes: [],
    shapeFloorTypes: [],
    problems: [],
    ...overrides
  }
}

const ACCEPT = 'Accept GDB'
const KEEP = "Keep Revit's"
const UNDECIDED = 'Undecided'

describe('DriftPanel', () => {
  let cleanupInstance: (() => void) | undefined

  beforeEach(() => {
    messageHandlers = []
    postedMessages = []
    vi.resetModules()
    setupMockWebView()
  })

  afterEach(() => {
    cleanupInstance?.()
    cleanupInstance = undefined
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  const sent = (method: string) => postedMessages.filter((m) => m.method === method)

  async function mountPanel(driftOverrides: Record<string, unknown> = {}) {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: DriftPanel } = await import('../DriftPanel.svelte')

    const flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }

    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(DriftPanel, { target })
    cleanupInstance = () => unmount(instance)
    flushSync()

    reply(sent('gisDrift.inspect').at(-1)!, sampleDrift(driftOverrides))
    await flush()

    const button = (text: RegExp, root: ParentNode = target) =>
      Array.from(root.querySelectorAll<HTMLButtonElement>('button:not([role="radio"])')).find((b) => text.test(b.textContent ?? ''))
    const rows = () => Array.from(target.querySelectorAll<HTMLTableRowElement>('[data-testid="drift-row"]'))
    const radios = (row: number) => Array.from(rows()[row].querySelectorAll<HTMLButtonElement>('[role="radio"]'))
    const option = (row: number, label: string) => radios(row).find((radio) => radio.textContent?.trim() === label)
    const chosen = () => rows().map((row) => row.querySelector('[role="radio"][aria-checked="true"]')?.textContent?.trim())
    const choose = async (row: number, label: string) => {
      option(row, label)!.click()
      await flush()
    }
    const summary = () => target.querySelector('[data-testid="continue-bar"] p')?.textContent ?? ''
    const confirmKeep = async () => {
      button(/^\s*Keep Revit's \(\d+\)/)!.click()
      await flush()
      button(/Confirm keep/, target.querySelector('[data-testid="drift-keep-confirm"]')!)!.click()
      await flush()
    }

    return { target, flush, button, rows, radios, option, chosen, choose, summary, confirmKeep }
  }

  it('starts every row undecided, an uncontested one too, so nothing can be written before a choice', async () => {
    const { target, chosen, button, summary, rows, radios } = await mountPanel({ changes: [uncontested, conflict, hours] })

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED, UNDECIDED])
    expect(summary()).toContain('0 accept · 0 keep · 3 undecided')
    expect(button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)
    expect(button(/Keep Revit's \(0\)/)!.disabled).toBe(true)
    button(/Accept 0 value change\(s\)/)!.click()
    button(/Keep Revit's \(0\)/)!.click()
    expect(MUTATING.flatMap(sent)).toHaveLength(0)
    expect(target.querySelector('[data-testid="drift-choice-help"]')!.textContent).toContain('Every row starts undecided')

    // Both values sit side by side, and each row is one named radio group.
    expect(rows()[0].textContent).toContain('改札')
    expect(rows()[0].textContent).toContain('北改札')
    const group = rows()[1].querySelector('[role="radiogroup"]')!
    expect(group.getAttribute('aria-label')).toBe(`Decision for ${conflict.label}`)
    expect(radios(1).map((radio) => radio.textContent?.trim())).toEqual([ACCEPT, KEEP, UNDECIDED])
  })

  it('moves a row choice with the arrow keys', async () => {
    const { chosen, radios, flush } = await mountPanel()

    expect(radios(0).map((radio) => radio.tabIndex)).toEqual([-1, -1, 0])
    radios(0)[2].focus()
    radios(0)[2].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }))
    await flush()
    expect(chosen()).toEqual([KEEP, UNDECIDED])
    expect(document.activeElement).toBe(radios(0)[1])
    radios(0)[1].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }))
    await flush()
    expect(chosen()).toEqual([ACCEPT, UNDECIDED])
  })

  it.each(['stamp-after-our-commit', null])('clears the remaining Keep when the refresh differs from the host stamp %s', async (expectedReviewStamp) => {
    const { flush, button, choose, chosen } = await mountPanel({ changes: [uncontested, conflict] })
    await choose(0, ACCEPT)
    await choose(1, KEEP)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    reply(sent('gisDrift.apply')[0], { log: [uncontested.label], skipped: [], expectedReviewStamp })
    await flush()
    // A later edit or a rewritten file can leave the visible row looking identical.
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [conflict], reviewStamp: 'intervening-change' }))
    await flush()
    expect(chosen()).toEqual([UNDECIDED])
    expect(sent('gisDrift.keep')).toHaveLength(0)
  })

  it('writes opposite choices with separate buttons, dispatching only the matching rows and never chaining the two writes', async () => {
    const { flush, button, choose, chosen, summary, target, confirmKeep } = await mountPanel({ changes: [uncontested, conflict, hours] })

    await choose(0, ACCEPT)
    await choose(1, KEEP)
    expect(summary()).toContain('1 accept · 1 keep · 1 undecided')

    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(1)
    expect(sent('gisDrift.apply')[0].payload).toEqual({ path: stationPath, changes: [uncontested], reviewStamp: 'stamp-a1' })
    expect(sent('gisDrift.keep')).toHaveLength(0)

    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [uncontested.label], skipped: [] })
    await flush()
    // Accept refreshes the review; it does not go on to write the keep file.
    expect(sent('gisDrift.keep')).toHaveLength(0)
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: stationPath, pick: false })
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [conflict, hours], reviewStamp: 'stamp-a2' }))
    await flush()

    // The choice not sent survives: the conflict stays on Keep. The row nobody answered stays undecided.
    expect(chosen()).toEqual([KEEP, UNDECIDED])
    expect(target.textContent).toContain('1 GDB value(s) accepted.')
    expect(target.textContent).toContain('Still pending: 0 accept · 1 keep · 1 undecided')

    await confirmKeep()
    expect(sent('gisDrift.keep')).toHaveLength(1)
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [conflict], reviewStamp: 'stamp-a2' })
    expect(sent('gisDrift.apply')).toHaveLength(1)
  })

  it('dispatches nothing while every row is undecided', async () => {
    const { button, choose } = await mountPanel()

    await choose(0, KEEP)
    await choose(0, UNDECIDED)
    expect(button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)
    expect(button(/Keep Revit's \(0\)/)!.disabled).toBe(true)
    button(/Accept 0 value change\(s\)/)!.click()
    button(/Keep Revit's \(0\)/)!.click()
    expect(MUTATING.flatMap(sent)).toHaveLength(0)
  })

  it('asks before keeping, names the uncontested and conflict counts, and sends nothing when the confirmation is cancelled', async () => {
    const { target, flush, button, choose } = await mountPanel()

    await choose(0, KEEP)
    await choose(1, KEEP)
    button(/Keep Revit's \(2\)/)!.click()
    await flush()
    expect(sent('gisDrift.keep')).toHaveLength(0)

    const confirmBox = target.querySelector<HTMLElement>('[data-testid="drift-keep-confirm"]')!
    expect(confirmBox.textContent).toContain("Keep Revit's value for 2 row(s)?")
    expect(confirmBox.textContent).toContain('1 uncontested GDB edit(s) and 1 conflict(s)')
    expect(document.activeElement).toBe(confirmBox)

    button(/Cancel/, confirmBox)!.click()
    await flush()
    expect(target.querySelector('[data-testid="drift-keep-confirm"]')).toBeNull()
    expect(sent('gisDrift.keep')).toHaveLength(0)

    // A confirmation answers the choices it showed: changing one withdraws it.
    button(/Keep Revit's \(2\)/)!.click()
    await flush()
    await choose(1, UNDECIDED)
    expect(target.querySelector('[data-testid="drift-keep-confirm"]')).toBeNull()
    expect(sent('gisDrift.keep')).toHaveLength(0)
  })

  it('keeps only the rows set to Keep, refreshes on success and reports the kept values', async () => {
    const { target, flush, choose, chosen, confirmKeep } = await mountPanel()

    await choose(1, KEEP)
    await confirmKeep()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [conflict], reviewStamp: 'stamp-a1' })
    expect(sent('gisDrift.apply')).toHaveLength(0)

    reply(sent('gisDrift.keep')[0], { expectedReviewStamp: 'stamp-a1', log: ["unit category of m1|u-2|0: Revit's retail is kept over the GDB's walkway; Kanizu takes it in at its next apply."], skipped: [] })
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: stationPath, pick: false })
    // Keep writes the keep file only: Revit lists the same rows under the same stamp.
    reply(sent('gisDrift.inspect')[1], sampleDrift())
    await flush()

    // The kept row is listed again and is not put on any answer for the user.
    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(target.textContent).toContain('1 Revit value(s) kept.')
    expect(target.textContent).toContain('Nothing changed in Revit. The answer is saved beside the station drift file, and the row stays listed here until Kanizu applies it.')
    expect(target.textContent).toContain('Still pending: 0 accept · 0 keep · 2 undecided')
    expect(sent('gisDrift.apply')).toHaveLength(0)
  })

  it('shows honest no-values-kept copy when every kept row is skipped', async () => {
    const { target, flush, choose, chosen, confirmKeep } = await mountPanel()

    await choose(0, KEEP)
    await confirmKeep()
    reply(sent('gisDrift.keep')[0], {
      expectedReviewStamp: 'stamp-a1',
      log: [],
      skipped: ["unit 北改札 name: Revit changed since the last export — export again before keeping Revit's value."]
    })
    await flush()
    // No keep file was written, and the drift file and the stamp are as they were.
    reply(sent('gisDrift.inspect')[1], sampleDrift())
    await flush()

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])

    expect(target.textContent).toContain('No Revit values were kept.')
    expect(target.textContent).toContain('No keep file was written.')
    expect(target.textContent).not.toContain('saved beside the station drift file')
    expect(target.textContent).toContain("1 row(s) set to Keep Revit's were not recorded:")
    expect(target.textContent).toContain('Revit changed since the last export')
  })

  it('shows an error without refreshing when gisDrift.keep fails', async () => {
    const { target, flush, choose, chosen, confirmKeep } = await mountPanel()

    await choose(0, KEEP)
    await confirmKeep()
    replyError(sent('gisDrift.keep')[0], 'Station share is read-only.')
    await flush()

    expect(sent('gisDrift.inspect')).toHaveLength(1)
    expect(target.textContent).toContain('Station share is read-only.')
    expect(chosen()).toEqual([KEEP, UNDECIDED])
  })

  it('reports rows Revit skipped and leaves them undecided in the new review', async () => {
    const { target, flush, button, choose, chosen } = await mountPanel()

    await choose(0, ACCEPT)
    await choose(1, ACCEPT)
    button(/Accept 2 value change\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.apply')[0].payload).toEqual({ path: stationPath, changes: [uncontested, conflict], reviewStamp: 'stamp-a1' })
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [uncontested.label], skipped: ['unit 店舗 category: the element is read-only.'] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [conflict], reviewStamp: 'stamp-a2' }))
    await flush()

    expect(target.textContent).toContain('1 row(s) set to Accept GDB were not written:')
    expect(target.textContent).toContain('the element is read-only')
    // The skipped conflict was dispatched, so its choice is spent: it is undecided again.
    expect(chosen()).toEqual([UNDECIDED])
  })

  // The host as it is: Keep writes gis-keep.json beside the drift file and nothing else, so the next
  // inspect lists the same rows under the same stamp. Accept edits the model, so the rows it wrote
  // are gone and the stamp is new. `project.changed` follows an Accept on its own time.
  const keptLine = (change: typeof uncontested) =>
    `${change.layer} ${change.field} of m1|${change.uniqueId}|0: Revit's ${change.oldValue} is kept over the GDB's ${change.newValue}; Kanizu takes it in at its next apply.`
  const stationRows = { changes: [uncontested, hours] }

  it('Keep A then Accept B: the kept row is listed again and Accept writes B only', async () => {
    const { target, flush, button, choose, chosen, summary, confirmKeep } = await mountPanel(stationRows)

    await choose(0, KEEP)
    await choose(1, ACCEPT)
    await confirmKeep()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [uncontested], reviewStamp: 'stamp-a1' })
    reply(sent('gisDrift.keep')[0], { expectedReviewStamp: 'stamp-a1', log: [keptLine(uncontested)], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift(stationRows))
    await flush()

    // A is not moved to Accept, and B keeps the answer it was given.
    expect(chosen()).toEqual([UNDECIDED, ACCEPT])
    expect(summary()).toContain('1 accept · 0 keep · 1 undecided')
    expect(target.textContent).toContain('1 Revit value(s) kept.')

    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(1)
    expect(sent('gisDrift.apply')[0].payload).toEqual({ path: stationPath, changes: [hours], reviewStamp: 'stamp-a1' })
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [hours.label], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[2], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    hostEvent('project.changed', { documentId: 'doc-a', revision: 9 })
    await flush()
    reply(sent('gisDrift.inspect')[3], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()

    // A is still Revit's value, and nothing is waiting to overwrite it.
    expect(chosen()).toEqual([UNDECIDED])
    expect(button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)
    expect(button(/Keep Revit's \(0\)/)!.disabled).toBe(true)
    expect(sent('gisDrift.apply')).toHaveLength(1)
    expect(sent('gisDrift.keep')).toHaveLength(1)
  })

  it('Accept B then Keep A: the Keep answer outlives the write and its late project.changed, and only A is kept', async () => {
    const { target, flush, button, choose, chosen, confirmKeep } = await mountPanel(stationRows)

    await choose(0, KEEP)
    await choose(1, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.apply')[0].payload).toEqual({ path: stationPath, changes: [hours], reviewStamp: 'stamp-a1' })
    expect(sent('gisDrift.keep')).toHaveLength(0)
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [hours.label], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    expect(chosen()).toEqual([KEEP])

    // The write's own project.changed arrives late. Revit still stamps the review the same.
    hostEvent('project.changed', { documentId: 'doc-a', revision: 9 })
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(3)
    reply(sent('gisDrift.inspect')[2], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    expect(chosen()).toEqual([KEEP])
    expect(target.querySelector('[data-testid="drift-replaced"]')).toBeNull()

    await confirmKeep()
    expect(sent('gisDrift.keep')).toHaveLength(1)
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [uncontested], reviewStamp: 'stamp-a2' })
    reply(sent('gisDrift.keep')[0], { expectedReviewStamp: 'stamp-a2', log: [keptLine(uncontested)], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[3], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()

    expect(chosen()).toEqual([UNDECIDED])
    expect(button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)
    expect(sent('gisDrift.apply')).toHaveLength(1)
  })

  it('Accept B then Keep A: project.changed during the write and during its refresh is checked once and keeps the answer', async () => {
    const { flush, button, choose, chosen, confirmKeep } = await mountPanel(stationRows)

    await choose(0, KEEP)
    await choose(1, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    hostEvent('project.changed', { documentId: 'doc-a', revision: 9 })
    await flush()
    // Nothing is read while Revit writes.
    expect(sent('gisDrift.inspect')).toHaveLength(1)
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [hours.label], skipped: [] })
    await flush()
    hostEvent('project.changed', { documentId: 'doc-a', revision: 9 })
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(3)
    reply(sent('gisDrift.inspect')[2], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()

    expect(sent('gisDrift.inspect')).toHaveLength(3)
    expect(chosen()).toEqual([KEEP])
    await confirmKeep()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [uncontested], reviewStamp: 'stamp-a2' })
  })

  it('Accept B then Keep A: an open keep confirmation stays through a project.changed that leaves the review the same', async () => {
    const { target, flush, button, choose } = await mountPanel(stationRows)

    await choose(0, KEEP)
    await choose(1, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [hours.label], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    button(/Keep Revit's \(1\)/)!.click()
    await flush()
    hostEvent('project.changed', { documentId: 'doc-a', revision: 9 })
    await flush()

    // While Revit is asked, the confirmation cannot be answered.
    const confirm = () => target.querySelector<HTMLElement>('[data-testid="drift-keep-confirm"]')
    expect(button(/Confirm keep/, confirm()!)!.disabled).toBe(true)
    button(/Confirm keep/, confirm()!)!.click()
    expect(sent('gisDrift.keep')).toHaveLength(0)

    reply(sent('gisDrift.inspect')[2], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    button(/Confirm keep/, confirm()!)!.click()
    await flush()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [uncontested], reviewStamp: 'stamp-a2' })
  })

  it.each([
    ['another stamp', { changes: [uncontested], reviewStamp: 'stamp-a3' }],
    ['a row Revit changed', { changes: [{ ...uncontested, oldValue: '南改札' }], reviewStamp: 'stamp-a3' }]
  ])('Accept B then Keep A: a project.changed that brings %s ends the Keep answer and puts no row on Accept', async (_name, later) => {
    const { target, flush, button, choose, chosen } = await mountPanel(stationRows)

    await choose(0, KEEP)
    await choose(1, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [hours.label], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [uncontested], reviewStamp: 'stamp-a2' }))
    await flush()
    button(/Keep Revit's \(1\)/)!.click()
    await flush()
    hostEvent('project.changed', { documentId: 'doc-a', revision: 10 })
    await flush()
    reply(sent('gisDrift.inspect')[2], sampleDrift(later))
    await flush()

    expect(chosen()).toEqual([UNDECIDED])
    expect(target.querySelector('[data-testid="drift-keep-confirm"]')).toBeNull()
    expect(target.querySelector('[data-testid="drift-replaced"]')!.textContent).toContain('Earlier choices were cleared')
    expect(button(/Keep Revit's \(0\)/)!.disabled).toBe(true)
    expect(button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)
    expect(sent('gisDrift.keep')).toHaveLength(0)
    expect(sent('gisDrift.apply')).toHaveLength(1)
  })

  it('after Keep, Check again and opening the page again start undecided and can overwrite nothing', async () => {
    const first = await mountPanel(stationRows)

    await first.choose(0, KEEP)
    await first.choose(1, KEEP)
    await first.confirmKeep()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [uncontested, hours], reviewStamp: 'stamp-a1' })
    reply(sent('gisDrift.keep')[0], { expectedReviewStamp: 'stamp-a1', log: [keptLine(uncontested), keptLine(hours)], skipped: [] })
    await first.flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift(stationRows))
    await first.flush()
    expect(first.chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(first.button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)

    first.button(/Check again/)!.click()
    await first.flush()
    reply(sent('gisDrift.inspect')[2], sampleDrift(stationRows))
    await first.flush()
    expect(first.chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(first.button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)

    // The page is closed and opened again: the same file, the same rows, the same stamp.
    cleanupInstance?.()
    document.body.innerHTML = ''
    const again = await mountPanel(stationRows)
    expect(sent('gisDrift.inspect')).toHaveLength(4)
    expect(again.chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(again.summary()).toContain('0 accept · 0 keep · 2 undecided')
    again.button(/Accept 0 value change\(s\)/)!.click()
    await again.flush()
    expect(sent('gisDrift.apply')).toHaveLength(0)
    expect(sent('gisDrift.keep')).toHaveLength(1)
  })

  it('a Keep that Revit records in part leaves every sent row undecided and the Accept answer in place', async () => {
    const { target, flush, button, choose, chosen, confirmKeep } = await mountPanel({ changes: [uncontested, conflict, hours] })

    await choose(0, KEEP)
    await choose(1, KEEP)
    await choose(2, ACCEPT)
    await confirmKeep()
    reply(sent('gisDrift.keep')[0], {
      expectedReviewStamp: 'stamp-a1',
      log: [keptLine(uncontested)],
      skipped: ["unit 店舗 category: Revit changed since the last export — export again before keeping Revit's value."]
    })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [uncontested, conflict, hours] }))
    await flush()

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED, ACCEPT])
    expect(target.textContent).toContain('1 Revit value(s) kept.')
    expect(target.textContent).toContain("1 row(s) set to Keep Revit's were not recorded:")
    expect(target.textContent).toContain('Still pending: 1 accept · 0 keep · 2 undecided')

    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.apply')[0].payload).toEqual({ path: stationPath, changes: [hours], reviewStamp: 'stamp-a1' })
  })

  it('a stale refusal of the second write ends every answer, also the one not sent', async () => {
    const { target, flush, button, choose, chosen, confirmKeep } = await mountPanel({ changes: [uncontested, conflict, hours] })

    await choose(0, KEEP)
    await choose(1, KEEP)
    await choose(2, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [hours.label], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [uncontested, conflict], reviewStamp: 'stamp-a2' }))
    await flush()
    await choose(1, UNDECIDED)
    await confirmKeep()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [uncontested], reviewStamp: 'stamp-a2' })
    replyError(sent('gisDrift.keep')[0], 'Review the GDB edits again, then choose again.', 'GIS_DRIFT_REVIEW_STALE')
    await flush()

    expect(target.querySelector('[data-testid="drift-stale"]')!.textContent).toContain('Review the GDB edits again, then choose again.')
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    button(/Review again/)!.click()
    await flush()
    reply(sent('gisDrift.inspect')[2], sampleDrift({ changes: [uncontested, conflict], reviewStamp: 'stamp-a3' }))
    await flush()
    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(sent('gisDrift.keep')).toHaveLength(1)
    expect(sent('gisDrift.apply')).toHaveLength(1)
  })

  it('never offers Keep for a hand-picked file, and accepts from it only after the confirmation that names both models', async () => {
    const { target, flush, button, radios, choose } = await mountPanel({ source: 'picked', path: pickedPath })

    expect(radios(0).map((radio) => radio.textContent?.trim())).toEqual([ACCEPT, UNDECIDED])
    expect(button(/Keep Revit's/)).toBeUndefined()
    expect(target.textContent).toContain('This drift file was picked by hand')
    expect(target.textContent).toContain("Keep Revit's needs this model's own station drift file")
    await choose(0, ACCEPT)

    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(0)
    const dialog = target.querySelector('dialog')!
    expect(dialog.querySelector('[data-testid="drift-confirm"]')!.textContent).toContain('m1')

    button(/Cancel/, dialog)!.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(0)
    expect(target.querySelector('[data-testid="drift-confirm"]')).toBeNull()

    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    const confirm = button(/Accept 1 value change\(s\)/, target.querySelector('dialog')!)!
    // A double click on the confirmation is one write.
    confirm.click()
    confirm.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(1)
    expect(sent('gisDrift.apply')[0].payload).toEqual({ path: pickedPath, changes: [uncontested], reviewStamp: 'stamp-a1' })

    // The refresh after the write reads the picked file again, not the station's.
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [uncontested.label], skipped: [] })
    await flush()
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: pickedPath, pick: false })
  })

  it('starts every row undecided and offers no Keep for a file written for another model', async () => {
    const { target, button, chosen, radios, choose, flush } = await mountPanel({ source: 'picked', path: pickedPath, fileModel: 'm2' })

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(radios(0).map((radio) => radio.textContent?.trim())).toEqual([ACCEPT, UNDECIDED])
    expect(button(/Keep Revit's/)).toBeUndefined()
    expect(target.textContent).toContain('This drift file is for another model')
    expect(target.textContent).toContain('Accept only values you know belong to this model.')

    await choose(0, ACCEPT)
    button(/Accept 1 value change\(s\) from another model/)!.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(0)
    expect(target.querySelector('[data-testid="drift-confirm"]')!.textContent).toContain('m2')
  })

  it('offers no Keep for the station file of another model', async () => {
    const { button, radios } = await mountPanel({ fileModel: 'm2' })

    expect(radios(0).map((radio) => radio.textContent?.trim())).toEqual([ACCEPT, UNDECIDED])
    expect(button(/Keep Revit's/)).toBeUndefined()
  })

  it('sends one write for a double click', async () => {
    const { button, flush, choose } = await mountPanel()

    await choose(0, ACCEPT)
    const accept = button(/Accept 1 value change\(s\)/)!
    accept.click()
    accept.click()
    await flush()
    expect(sent('gisDrift.apply')).toHaveLength(1)
  })

  it('drops a choice after a refresh when the row is no longer the one reviewed', async () => {
    const { flush, button, choose, chosen } = await mountPanel({ changes: [uncontested, conflict, hours] })

    await choose(0, ACCEPT)
    await choose(1, KEEP)
    await choose(2, KEEP)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [uncontested.label], skipped: [] })
    await flush()
    // Revit's value of the conflict changed, and the GDB value of the hours was replaced by one of the same length.
    reply(sent('gisDrift.inspect')[1], sampleDrift({ changes: [{ ...conflict, oldValue: 'office' }, { ...hours, newValue: '11-20' }], reviewStamp: 'stamp-a2' }))
    await flush()

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(button(/Keep Revit's \(0\)/)!.disabled).toBe(true)
    expect(button(/Accept 0 value change\(s\)/)!.disabled).toBe(true)
  })

  it('does not bring choices back after a manual re-read', async () => {
    const { flush, button, choose, chosen } = await mountPanel()

    await choose(0, ACCEPT)
    await choose(1, KEEP)
    button(/Check again/)!.click()
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift())
    await flush()

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
  })

  it('keeps the review when a cancelled picker returns nothing', async () => {
    const { flush, button, choose, chosen } = await mountPanel()

    await choose(1, KEEP)
    button(/Pick a drift file/)!.click()
    await flush()
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: '', pick: true })
    reply(sent('gisDrift.inspect')[1], { cancelled: true })
    await flush()

    expect(chosen()).toEqual([UNDECIDED, KEEP])
  })

  it('requires a fresh review when Revit refuses a stale one, and starts it without the old choices', async () => {
    const { target, flush, button, choose, chosen, rows } = await mountPanel()

    await choose(0, ACCEPT)
    await choose(1, ACCEPT)
    button(/Accept 2 value change\(s\)/)!.click()
    await flush()
    replyError(sent('gisDrift.apply')[0], 'The project changed after these edits were reviewed. Review them again.', 'GIS_DRIFT_REVIEW_STALE')
    await flush()

    // Nothing is read or written on its own, the stale rows are gone and so are the write buttons.
    expect(sent('gisDrift.inspect')).toHaveLength(1)
    const stale = target.querySelector('[data-testid="drift-stale"]')!
    expect(stale.textContent).toContain('This review is out of date')
    expect(stale.textContent).toContain('The project changed after these edits were reviewed. Review them again.')
    expect(rows()).toHaveLength(0)
    expect(button(/Accept \d+ value change/)).toBeUndefined()
    expect(button(/Keep Revit's/)).toBeUndefined()

    button(/Review again/, stale)!.click()
    await flush()
    // The station's own file is asked for as on first load, so the review follows the model's station.
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: '', pick: false })
    reply(sent('gisDrift.inspect')[1], sampleDrift({ reviewStamp: 'stamp-a2' }))
    await flush()

    expect(target.querySelector('[data-testid="drift-stale"]')).toBeNull()
    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(sent('gisDrift.apply')).toHaveLength(1)
  })

  it('requires a fresh review when Revit refuses a stale keep or stale shape edits', async () => {
    const square = [[[0, 0], [10, 0], [10, 10], [0, 10], [0, 0]]]
    const { target, flush, button, choose, confirmKeep } = await mountPanel({
      shapes: [{ uniqueId: 's-1', kind: 'reshape', floors: 1, typeName: '', elementId: 101, feature: 'コンビニ', label: 'コンビニ', before: square, after: square }]
    })

    await choose(0, KEEP)
    await confirmKeep()
    replyError(sent('gisDrift.keep')[0], 'Review the GDB edits again.', 'GIS_DRIFT_REVIEW_STALE')
    await flush()
    expect(target.querySelector('[data-testid="drift-stale"]')!.textContent).toContain('Review the GDB edits again.')
    expect(target.querySelector('[data-testid="shape-edits"]')).toBeNull()
    expect(button(/Apply \d+ shape edit/)).toBeUndefined()

    button(/Review again/)!.click()
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({
      reviewStamp: 'stamp-a2',
      shapes: [{ uniqueId: 's-1', kind: 'reshape', floors: 1, typeName: '', elementId: 101, feature: 'コンビニ', label: 'コンビニ', before: square, after: square }]
    }))
    await flush()
    button(/Apply 1 shape edit\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.applyShapes')[0].payload).toEqual({ path: stationPath, uniqueIds: ['s-1'], types: [], reviewStamp: 'stamp-a2' })
    replyError(sent('gisDrift.applyShapes')[0], '', 'GIS_DRIFT_REVIEW_STALE')
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    expect(target.querySelector('[data-testid="drift-stale"]')!.textContent).toContain('Review again to continue')
  })

  it('offers no write for a review Revit did not stamp', async () => {
    const { target, button, rows } = await mountPanel({ reviewStamp: '' })

    expect(target.querySelector('[data-testid="drift-stale"]')!.textContent).toContain('This review cannot be used')
    expect(rows()).toHaveLength(0)
    expect(button(/Accept \d+ value change/)).toBeUndefined()
    expect(MUTATING.flatMap(sent)).toHaveLength(0)
  })

  it('applies shape edits with the stamp and keeps the value choices across its refresh', async () => {
    const square = [[[0, 0], [10, 0], [10, 10], [0, 10], [0, 0]]]
    const shapes = [
      { uniqueId: 's-1', kind: 'reshape', floors: 1, typeName: '', elementId: 101, feature: 'コンビニ', label: 'コンビニ', before: square, after: square },
      { uniqueId: 'handDrawn:0', kind: 'create', floors: 1, typeName: 'j ラチ外店舗_床', elementId: 0, feature: '休憩所', label: '休憩所', before: [], after: square }
    ]
    const { target, flush, button, choose, chosen } = await mountPanel({ shapes, shapeFloorTypes: ['j ラチ外店舗_床'] })

    await choose(1, KEEP)
    button(/Apply 2 shape edit\(s\)/)!.click()
    await flush()
    expect(sent('gisDrift.applyShapes')[0].payload).toEqual({
      path: stationPath,
      uniqueIds: ['s-1', 'handDrawn:0'],
      types: [{ uniqueId: 'handDrawn:0', typeName: 'j ラチ外店舗_床' }],
      reviewStamp: 'stamp-a1'
    })
    expect(sent('gisDrift.apply')).toHaveLength(0)
    expect(sent('gisDrift.keep')).toHaveLength(0)

    reply(sent('gisDrift.applyShapes')[0], { expectedReviewStamp: 'stamp-a2', log: ['コンビニ', '休憩所'], skipped: [] })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ reviewStamp: 'stamp-a2' }))
    await flush()

    expect(target.textContent).toContain('2 shape edit(s) applied')
    expect(chosen()).toEqual([UNDECIDED, KEEP])
  })

  it('starts over for another project of the same name and drops the late read of the first', async () => {
    const { target, flush, button, choose, chosen, confirmKeep } = await mountPanel()

    await choose(0, ACCEPT)
    await choose(1, KEEP)
    button(/Keep Revit's \(1\)/)!.click()
    await flush()
    expect(target.querySelector('[data-testid="drift-keep-confirm"]')).not.toBeNull()
    button(/Cancel/, target.querySelector('[data-testid="drift-keep-confirm"]')!)!.click()
    await flush()

    // A re-read of project A is still on its way when project B, with the same title, becomes active.
    button(/Check again/)!.click()
    await flush()
    hostEvent('document.changed', { documentId: 'doc-b', documentTitle: 'Station.rvt' })
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(3)
    expect(sent('gisDrift.inspect')[2].payload).toEqual({ path: '', pick: false })

    // B's copy has the same rows, path and model id. Only the stamp tells the reviews apart.
    reply(sent('gisDrift.inspect')[2], sampleDrift({ reviewStamp: 'stamp-b1' }))
    await flush()
    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])

    reply(sent('gisDrift.inspect')[1], sampleDrift({ reviewStamp: 'stamp-a1', changes: [conflict] }))
    await flush()
    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])

    await choose(1, KEEP)
    await confirmKeep()
    expect(sent('gisDrift.keep')[0].payload).toEqual({ path: stationPath, changes: [conflict], reviewStamp: 'stamp-b1' })
  })

  it('withdraws an open confirmation and a picked file when the project changes', async () => {
    const { target, flush, button, choose } = await mountPanel({ source: 'picked', path: pickedPath })

    await choose(0, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    expect(target.querySelector('[data-testid="drift-confirm"]')).not.toBeNull()

    hostEvent('document.changed', { documentId: 'doc-b', documentTitle: 'Station.rvt' })
    await flush()
    expect(target.querySelector('[data-testid="drift-confirm"]')).toBeNull()
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: '', pick: false })
    expect(sent('gisDrift.apply')).toHaveLength(0)
  })

  it('drops the late reply of a write when the project changed while Revit worked', async () => {
    const { target, flush, button, chosen, choose } = await mountPanel()

    await choose(0, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    hostEvent('document.changed', { documentId: 'doc-b', documentTitle: 'Station.rvt' })
    await flush()
    reply(sent('gisDrift.inspect')[1], sampleDrift({ reviewStamp: 'stamp-b1' }))
    await flush()

    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [uncontested.label], skipped: [] })
    await flush()
    // A's result is not shown over B's review, and it starts no read of its own.
    expect(target.textContent).not.toContain('GDB value(s) accepted')
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    // B's review is not left busy by A's reply.
    await choose(0, ACCEPT)
    expect(button(/Accept 1 value change\(s\)/)!.disabled).toBe(false)
  })

  it('keeps the choices when the project reports a change but the review is the same', async () => {
    const { target, flush, choose, chosen } = await mountPanel()

    await choose(1, KEEP)
    hostEvent('project.changed', { documentId: 'doc-a', revision: 8 })
    await flush()
    expect(sent('gisDrift.inspect')).toHaveLength(2)
    expect(sent('gisDrift.inspect')[1].payload).toEqual({ path: '', pick: false })
    reply(sent('gisDrift.inspect')[1], sampleDrift())
    await flush()

    expect(chosen()).toEqual([UNDECIDED, KEEP])
    expect(target.querySelector('[data-testid="drift-replaced"]')).toBeNull()
  })

  it('clears the choices and says so when an edit in the project makes it a new review', async () => {
    const { target, flush, button, choose, chosen } = await mountPanel()

    await choose(0, ACCEPT)
    await choose(1, KEEP)
    button(/Keep Revit's \(1\)/)!.click()
    await flush()
    hostEvent('project.changed', { documentId: 'doc-a', revision: 8 })
    await flush()
    // Same rows, same lengths, another stamp: the review is not the one the choices were made in.
    reply(sent('gisDrift.inspect')[1], sampleDrift({ reviewStamp: 'stamp-a2' }))
    await flush()

    expect(chosen()).toEqual([UNDECIDED, UNDECIDED])
    expect(target.querySelector('[data-testid="drift-keep-confirm"]')).toBeNull()
    expect(target.querySelector('[data-testid="drift-replaced"]')!.textContent).toContain('Earlier choices were cleared')
    expect(sent('gisDrift.keep')).toHaveLength(0)
  })

  it('needs a fresh review when the read after a write fails', async () => {
    const { target, flush, button, rows, choose } = await mountPanel()

    await choose(0, ACCEPT)
    button(/Accept 1 value change\(s\)/)!.click()
    await flush()
    reply(sent('gisDrift.apply')[0], { expectedReviewStamp: 'stamp-a2', log: [uncontested.label], skipped: [] })
    await flush()
    replyError(sent('gisDrift.inspect')[1], 'The station folder is offline.')
    await flush()

    expect(target.textContent).toContain('1 GDB value(s) accepted.')
    expect(target.textContent).toContain('The station folder is offline.')
    expect(target.querySelector('[data-testid="drift-stale"]')!.textContent).toContain('This review cannot be used')
    expect(rows()).toHaveLength(0)
  })

  it('shows the choices in Japanese from the host table', async () => {
    const { hostStrings } = await import('$lib/project/__tests__/webview')
    const { i18n } = await import('$lib/i18n')
    const { radios, summary, flush } = await mountPanel()

    void i18n.init()
    reply(sent('localization.getAll')[0], hostStrings('japanese'))
    await flush()

    expect(radios(0).map((radio) => radio.textContent?.trim())).toEqual(['GDB を採用', 'Revit を維持', '保留'])
    expect(summary()).toContain('採用 0 件・維持 0 件・保留 2 件')
  })

  it('registers every string of the page in English and Japanese with matching placeholders', async () => {
    const { parseUiLocalizer } = await import('$lib/bridge/mock/strings')
    const host = parseUiLocalizer(uiLocalizerSource)
    const keyed = /\$t\('((?:GisStandard|Common)\.[A-Za-z0-9.]+)',\s*(?:'((?:[^'\\]|\\.)*)'|"((?:[^"\\]|\\.)*)")/g
    const placeholders = (text: string) => (text.match(/\{\d+\}/g) ?? []).sort()
    const used = [...`${panelSource}\n${appliedBannerSource}`.matchAll(keyed)]
    expect(used.length).toBeGreaterThan(60)
    for (const [, key, single, double] of used) {
      const fallback = (single ?? double).replace(/\\'/g, "'")
      expect(host.english[key], key).toBe(fallback)
      expect(host.japanese[key], key).toBeTruthy()
      expect(placeholders(host.japanese[key]), key).toEqual(placeholders(fallback))
    }
  })

  it('sorts untyped hand-drawn units first, shows a warning link beside Shape edits that scrolls to the card, and puts committing buttons in the bottom bar (rgs-6, rgs-17)', async () => {
    const square = [[[0, 0], [10, 0], [10, 10], [0, 10], [0, 0]]]
    const { target, flush } = await mountPanel({
      shapes: [
        { uniqueId: 's-1', kind: 'reshape', floors: 1, typeName: '', elementId: 101, feature: 'コンビニ', label: 'コンビニ', before: square, after: square },
        { uniqueId: 's-2', kind: 'split', floors: 2, typeName: '', elementId: 102, feature: '売店', label: '売店', before: square, after: square },
        { uniqueId: 'handDrawn:0', kind: 'create', floors: 1, typeName: '', elementId: 0, feature: '休憩所', label: '休憩所', before: [], after: square }
      ],
      shapeFloorTypes: ['j ラチ外コンコース_床', 'j ラチ外店舗_床']
    })

    // Committing buttons live in the bottom ContinueBar, not in the card header.
    const continueBar = target.querySelector('[data-testid="continue-bar"]')
    expect(continueBar).not.toBeNull()
    const applyShapesBtn = Array.from(continueBar!.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      /Apply 3 shape edit\(s\)/.test(b.textContent ?? '')
    )
    expect(applyShapesBtn).toBeDefined()
    expect(applyShapesBtn!.disabled).toBe(true)
    const acceptValuesBtn = Array.from(continueBar!.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      /Accept 0 value change\(s\)/.test(b.textContent ?? '')
    )
    expect(acceptValuesBtn).toBeDefined()

    // Card needing a floor type is sorted first in the list.
    const cards = Array.from(target.querySelectorAll<HTMLLIElement>('[data-testid="shape-edit"]'))
    expect(cards.map((c) => c.dataset.shapeId)).toEqual(['handDrawn:0', 's-1', 's-2'])

    // Warning link sits beside the Shape edits heading and scrolls to + focuses the card's floor type select.
    const reasonLink = target.querySelector<HTMLButtonElement>('[data-testid="shapes-needs-type-link"]')
    expect(reasonLink).not.toBeNull()
    expect(reasonLink!.textContent?.trim()).toBe('1 hand-drawn unit needs a floor type')

    const scrollSpy = vi.fn()
    cards[0].scrollIntoView = scrollSpy
    reasonLink!.click()
    expect(scrollSpy).toHaveBeenCalledTimes(1)
    expect(document.activeElement).toBe(cards[0].querySelector('select'))

    // Picking a floor type clears the warning link and enables Apply shape edits
    // WITHOUT jumping the card out of its position or blurring the select.
    const select = cards[0].querySelector<HTMLSelectElement>('select')!
    select.value = 'j ラチ外店舗_床'
    select.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()

    expect(target.querySelector('[data-testid="shapes-needs-type-link"]')).toBeNull()
    expect(applyShapesBtn!.disabled).toBe(false)
    const cardsAfterPick = Array.from(target.querySelectorAll<HTMLLIElement>('[data-testid="shape-edit"]'))
    expect(cardsAfterPick.map((c) => c.dataset.shapeId)).toEqual(['handDrawn:0', 's-1', 's-2'])
  })

  it('keeps card order stable when multiple hand-drawn units are answered while updating the warning link and target', async () => {
    const square = [[[0, 0], [10, 0], [10, 10], [0, 10], [0, 0]]]
    const { target, flush } = await mountPanel({
      shapes: [
        { uniqueId: 's-1', kind: 'reshape', floors: 1, typeName: '', elementId: 101, feature: 'コンビニ', label: 'コンビニ', before: square, after: square },
        { uniqueId: 'handDrawn:0', kind: 'create', floors: 1, typeName: '', elementId: 0, feature: '休憩所A', label: '休憩所A', before: [], after: square },
        { uniqueId: 'handDrawn:1', kind: 'create', floors: 1, typeName: '', elementId: 0, feature: '休憩所B', label: '休憩所B', before: [], after: square }
      ],
      shapeFloorTypes: ['j ラチ外コンコース_床', 'j ラチ外店舗_床']
    })

    const initialOrder = () =>
      Array.from(target.querySelectorAll<HTMLLIElement>('[data-testid="shape-edit"]')).map((c) => c.dataset.shapeId)
    expect(initialOrder()).toEqual(['handDrawn:0', 'handDrawn:1', 's-1'])
    expect(target.querySelector('[data-testid="shapes-needs-type-link"]')?.textContent?.trim()).toBe(
      '2 hand-drawn units need a floor type'
    )

    // Pick a floor type on the first untyped card: order stays locked, warning link updates to 1 and targets the second card.
    const firstCard = target.querySelector<HTMLLIElement>('[data-shape-id="handDrawn:0"]')!
    const firstSelect = firstCard.querySelector<HTMLSelectElement>('select')!
    firstSelect.focus()
    firstSelect.value = 'j ラチ外店舗_床'
    firstSelect.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()

    expect(initialOrder()).toEqual(['handDrawn:0', 'handDrawn:1', 's-1'])
    expect(document.activeElement).toBe(firstSelect)

    const link = target.querySelector<HTMLButtonElement>('[data-testid="shapes-needs-type-link"]')!
    expect(link.textContent?.trim()).toBe('1 hand-drawn unit needs a floor type')

    const secondCard = target.querySelector<HTMLLIElement>('[data-shape-id="handDrawn:1"]')!
    const scrollSpy = vi.fn()
    secondCard.scrollIntoView = scrollSpy
    link.click()
    expect(scrollSpy).toHaveBeenCalledTimes(1)
    expect(document.activeElement).toBe(secondCard.querySelector('select'))
  })
})
