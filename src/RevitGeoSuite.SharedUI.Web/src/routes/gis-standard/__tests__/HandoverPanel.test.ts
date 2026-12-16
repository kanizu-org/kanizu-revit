import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { RpcEnvelope } from '$lib/bridge/rpc'
import type { HandoverCheckReport } from '$lib/bridge/contracts.generated'

declare global {
  var __UI_SDK_STRICT__: boolean | undefined
}

vi.hoisted(() => {
  globalThis.__UI_SDK_STRICT__ = true
  window.matchMedia = ((query: string) => ({
    matches: false,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {}
  })) as unknown as typeof window.matchMedia
  HTMLElement.prototype.showPopover = function () {}
  HTMLElement.prototype.hidePopover = function () {}
  Element.prototype.getAnimations = () => []
  Element.prototype.scrollIntoView = function () {}
  Element.prototype.checkVisibility = () => true
  Element.prototype.getClientRects = () => [] as unknown as DOMRectList
  document.elementFromPoint = () => null
  document.elementsFromPoint = () => []
  globalThis.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  }
})

type MessageHandler = (event: MessageEvent) => void

let messageHandlers: MessageHandler[] = []
let postedMessages: RpcEnvelope[] = []

function setupMockWebView(): void {
  Object.defineProperty(window, 'chrome', {
    value: {
      webview: {
        addEventListener: vi.fn((event: string, handler: MessageHandler) => {
          if (event === 'message') messageHandlers.push(handler)
        }),
        postMessage: vi.fn((msg: RpcEnvelope) => {
          postedMessages.push(msg)
        })
      }
    },
    writable: true,
    configurable: true
  })
}

function deliver(data: RpcEnvelope): void {
  const event = new MessageEvent('message', { data })
  messageHandlers.forEach((handler) => handler(event))
}

const reply = (req: RpcEnvelope, payload: unknown) => deliver({ kind: 'res', id: req.id, method: req.method, payload })
const replyError = (req: RpcEnvelope, code: string, message: string) => deliver({ kind: 'res', id: req.id, method: req.method, error: { code, message } })
const emit = (method: string, payload: unknown) => deliver({ kind: 'evt', method, payload })
const sent = (method: string) => postedMessages.filter((message) => message.method === method)

// Synthetic: no station, path or model from delivered data.
function report(overrides: Partial<HandoverCheckReport> = {}): HandoverCheckReport {
  return {
    current: true,
    diagnostics: [],
    documentId: 'doc-a',
    documentVersionGuid: '11111111-2222-3333-4444-555555555555',
    generatedAtUtc: '2026-12-16T09:30:00Z',
    numberOfSaves: 4,
    receiptHtmlPath: 'C:\\Projects\\Sample\\handover\\sample.handover-receipt.html',
    receiptJsonPath: 'C:\\Projects\\Sample\\handover\\sample.handover-receipt.json',
    revision: 7,
    rules: [
      { count: 1, ruleId: 'KZ-HO-002', severity: 'error', status: 'fail', summary: '3D export skipped a link.', waived: false },
      { count: 0, ruleId: 'KZ-HO-001', severity: 'error', status: 'pass', summary: '2D export wrote every view.', waived: false }
    ],
    scorePercent: 80,
    verdict: 'fail',
    waiverIssueCount: 0,
    ...overrides
  }
}

describe('Check › Handover: the Contractor Handover Check as a host job', () => {
  let cleanup: (() => void) | undefined

  beforeEach(() => {
    messageHandlers = []
    postedMessages = []
    window.location.hash = '#/check/handover'
    vi.resetModules()
    setupMockWebView()
  })

  afterEach(() => {
    cleanup?.()
    cleanup = undefined
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  async function open(documentId = 'doc-a', revision = 7) {
    const { flushSync, mount, unmount } = await import('svelte')
    const { projectSnapshot } = await import('$lib/project/snapshot')
    projectSnapshot.set({ state: 'active', documentId, revision })
    const { default: GisStandardRoute } = await import('../GisStandardRoute.svelte')
    const flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }
    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(GisStandardRoute, { target })
    cleanup = () => unmount(instance)
    flushSync()
    await flush()
    return { target, flush, projectSnapshot }
  }

  const button = (target: HTMLElement, label: RegExp) =>
    Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((element) => label.test(element.textContent ?? ''))
  const checkedTab = (target: HTMLElement) =>
    Array.from(target.querySelectorAll('[role="radio"]')).find((radio) => radio.getAttribute('aria-checked') === 'true')?.textContent?.trim()

  it('opens on Handover from the ribbon address and only reads the last check', async () => {
    const { target, flush } = await open()
    expect(checkedTab(target)).toBe('Handover')
    expect(sent('handover.check.getLatest')).toHaveLength(1)
    reply(sent('handover.check.getLatest')[0], { report: null })
    await flush()

    expect(sent('handover.check.run')).toEqual([])
    expect(sent('gisStandard.inspect')).toEqual([])
    expect(button(target, /Run handover check/)!.disabled).toBe(false)
  })

  it('runs bound to the document and revision on screen, shows progress, and ends in the verdict sheet', async () => {
    const { target, flush } = await open('doc-a', 7)
    reply(sent('handover.check.getLatest')[0], { report: null })
    await flush()

    button(target, /Run handover check/)!.click()
    await flush()
    const run = sent('handover.check.run')
    expect(run).toHaveLength(1)
    expect(run[0].payload).toEqual({ documentId: 'doc-a', revision: 7 })

    reply(run[0], { jobId: 'job-1' })
    await flush()
    emit('job.progress', { jobId: 'job-1', phase: 'check', percent: 5, current: 0, total: 0, message: 'Checking a scratch copy.' })
    await flush()
    expect(target.textContent).toContain('Running the handover check')
    expect(target.textContent).toContain('Checking a scratch copy.')
    // One check at a time.
    expect(button(target, /Run handover check/)!.disabled).toBe(true)

    emit('job.completed', { jobId: 'job-1', result: report() })
    await flush()
    expect(target.textContent).not.toContain('Running the handover check')
    expect(target.textContent).toContain('Fail · score 80%')
    expect(target.textContent).toContain('KZ-HO-002')
    expect(target.textContent).toContain('sample.handover-receipt.html')
    expect(target.textContent).not.toContain('earlier model')

    // The receipt opens through Revit, which picks the file: the page sends no path.
    button(target, /Open receipt/)!.click()
    await flush()
    expect(sent('handover.check.openReceipt')[0].payload).toEqual({})
  })

  it('keeps the running check and its result while another tab is looked at', async () => {
    const { target, flush } = await open()
    reply(sent('handover.check.getLatest')[0], { report: null })
    await flush()
    button(target, /Run handover check/)!.click()
    await flush()
    reply(sent('handover.check.run')[0], { jobId: 'job-2' })
    await flush()

    Array.from(target.querySelectorAll<HTMLButtonElement>('[role="radio"]')).find((radio) => radio.textContent?.trim() === 'Network')!.click()
    await flush()
    emit('job.completed', { jobId: 'job-2', result: report({ verdict: 'pass', scorePercent: 100 }) })
    await flush()

    Array.from(target.querySelectorAll<HTMLButtonElement>('[role="radio"]')).find((radio) => radio.textContent?.trim() === 'Handover')!.click()
    await flush()
    expect(target.textContent).toContain('Pass · score 100%')
    expect(sent('handover.check.run')).toHaveLength(1)
  })

  it('cancels through the job contract and says no receipt was written', async () => {
    const { target, flush } = await open()
    reply(sent('handover.check.getLatest')[0], { report: null })
    await flush()
    button(target, /Run handover check/)!.click()
    await flush()
    reply(sent('handover.check.run')[0], { jobId: 'job-3' })
    await flush()

    button(target, /^\s*Cancel\s*$/)!.click()
    await flush()
    expect(sent('job.cancel')[0].payload).toEqual({ jobId: 'job-3' })

    emit('job.failed', { jobId: 'job-3', error: 'Cancelled', cancelled: true })
    await flush()
    expect(target.textContent).toContain('No receipt was written')
    expect(button(target, /Run handover check/)!.disabled).toBe(false)
  })

  it('says the model changed when Revit refuses a stale run, and reads the snapshot again', async () => {
    const { target, flush } = await open()
    reply(sent('handover.check.getLatest')[0], { report: null })
    await flush()
    button(target, /Run handover check/)!.click()
    await flush()
    replyError(sent('handover.check.run')[0], 'HANDOVER_CHECK_STALE', 'stale')
    await flush()

    expect(target.textContent).toContain('The model changed since this page read it')
    expect(sent('project.getSnapshot')).toHaveLength(1)
  })

  it('lists every row of a rule that applies to many targets, such as the nine QA schedules of KZ-TPL-003', async () => {
    const errors: unknown[] = []
    vi.spyOn(console, 'error').mockImplementation((...args) => void errors.push(args))
    const { target, flush } = await open()
    const schedules = Array.from({ length: 9 }, (_, index) => ({
      count: 1,
      ruleId: 'KZ-TPL-003',
      severity: 'warning',
      status: 'warn',
      summary: `QA schedule ${index + 1} is missing.`,
      waived: false
    }))
    reply(sent('handover.check.getLatest')[0], { report: report({ rules: [...schedules, ...report().rules] }) })
    await flush()

    const rows = Array.from(target.querySelectorAll('tbody tr'))
    expect(rows).toHaveLength(11)
    expect(rows.filter((row) => row.textContent?.includes('KZ-TPL-003'))).toHaveLength(9)
    expect(target.textContent).toContain('QA schedule 9 is missing.')
    expect(errors).toEqual([])
  })

  it('reads the check again from Revit when it ends, so an edit made while it ran marks the receipt stale', async () => {
    const { target, flush, projectSnapshot } = await open('doc-a', 7)
    reply(sent('handover.check.getLatest')[0], { report: null })
    await flush()
    button(target, /Run handover check/)!.click()
    await flush()
    reply(sent('handover.check.run')[0], { jobId: 'job-4' })
    await flush()

    // An edit while the check runs: the read it triggers still sees the earlier check, and answers after the end.
    projectSnapshot.set({ state: 'active', documentId: 'doc-a', revision: 8 })
    await flush()
    const duringRun = sent('handover.check.getLatest')
    expect(duringRun).toHaveLength(2)

    emit('job.completed', { jobId: 'job-4', result: report({ current: true, verdict: 'pass', scorePercent: 100 }) })
    await flush()
    const afterRun = sent('handover.check.getLatest')
    expect(afterRun).toHaveLength(3)

    reply(duringRun[1], { report: null })
    await flush()
    expect(target.textContent).toContain('Pass · score 100%')

    reply(afterRun[2], { report: report({ current: false, verdict: 'pass', scorePercent: 100 }) })
    await flush()
    expect(target.textContent).toContain('Pass · score 100%')
    expect(target.textContent).toContain('the receipt describes an earlier model')
  })

  it.each([
    ['fails', (jobId: string) => emit('job.failed', { jobId, error: 'The 3D export crashed.', cancelled: false })],
    ['is cancelled', (jobId: string) => emit('job.failed', { jobId, error: 'Cancelled', cancelled: true })]
  ])('reads the check again when a rerun %s, so a save made while it ran marks the earlier receipt stale', async (_, end) => {
    const { target, flush } = await open('doc-a', 7)
    reply(sent('handover.check.getLatest')[0], { report: report({ current: true, verdict: 'pass', scorePercent: 100 }) })
    await flush()
    button(target, /Run again/)!.click()
    await flush()
    reply(sent('handover.check.run')[0], { jobId: 'job-5' })
    await flush()

    // A save while the rerun runs: its read answers during the run, which the page sets aside.
    emit('project.statusChanged', { documentId: 'doc-a' })
    await flush()
    const duringRun = sent('handover.check.getLatest')
    expect(duringRun).toHaveLength(2)
    reply(duringRun[1], { report: report({ current: false, verdict: 'pass', scorePercent: 100 }) })
    await flush()

    end('job-5')
    await flush()
    const afterRun = sent('handover.check.getLatest')
    expect(afterRun).toHaveLength(3)
    reply(afterRun[2], { report: report({ current: false, verdict: 'pass', scorePercent: 100 }) })
    await flush()
    expect(target.textContent).toContain('Pass · score 100%')
    expect(target.textContent).toContain('the receipt describes an earlier model')
  })

  it('reads the check again when Revit refuses to start a rerun', async () => {
    const { target, flush } = await open('doc-a', 7)
    reply(sent('handover.check.getLatest')[0], { report: report({ current: true, verdict: 'pass', scorePercent: 100 }) })
    await flush()
    button(target, /Run again/)!.click()
    await flush()
    replyError(sent('handover.check.run')[0], 'HANDOVER_CHECK_BUSY', 'busy')
    await flush()

    const reads = sent('handover.check.getLatest')
    expect(reads).toHaveLength(2)
    reply(reads[1], { report: report({ current: false, verdict: 'pass', scorePercent: 100 }) })
    await flush()
    expect(target.textContent).toContain('the receipt describes an earlier model')
  })

  it.each([
    ['completes', true, (_: RpcEnvelope) => emit('job.completed', { jobId: 'job-6', result: report({ current: true, verdict: 'fail' }) })],
    ['fails', true, (_: RpcEnvelope) => emit('job.failed', { jobId: 'job-6', error: 'The 3D export crashed.', cancelled: false })],
    ['is cancelled', true, (_: RpcEnvelope) => emit('job.failed', { jobId: 'job-6', error: 'Cancelled', cancelled: true })],
    ['is refused at start', false, (run: RpcEnvelope) => replyError(run, 'HANDOVER_CHECK_BUSY', 'busy')]
  ])(
    'reads the model on screen again when a check of another model %s, so a save of it made meanwhile marks its receipt stale',
    async (_, accepted, end) => {
      const { target, flush, projectSnapshot } = await open('doc-a', 7)
      reply(sent('handover.check.getLatest')[0], { report: null })
      await flush()
      button(target, /Run handover check/)!.click()
      await flush()
      const run = sent('handover.check.run')[0]
      if (accepted) {
        reply(run, { jobId: 'job-6' })
        await flush()
      }

      // Model B becomes active while A's check runs, and shows its own passing receipt.
      projectSnapshot.set({ state: 'active', documentId: 'doc-b', revision: 9 })
      await flush()
      const passingB = report({ documentId: 'doc-b', current: true, verdict: 'pass', scorePercent: 100 })
      reply(sent('handover.check.getLatest')[1], { report: passingB })
      await flush()
      expect(target.textContent).toContain('Pass · score 100%')
      expect(target.textContent).not.toContain('earlier model')

      // B is saved, and A's check ends before the read that save started answers.
      emit('project.statusChanged', { documentId: 'doc-b' })
      await flush()
      expect(sent('handover.check.getLatest')).toHaveLength(3)
      end(run)
      await flush()
      const reads = sent('handover.check.getLatest')
      expect(reads).toHaveLength(4)

      const staleB = { ...passingB, current: false }
      reply(reads[2], { report: staleB })
      reply(reads[3], { report: staleB })
      await flush()
      expect(target.textContent).toContain('Pass · score 100%')
      expect(target.textContent).toContain('the receipt describes an earlier model')
    }
  )

  it('reads the check again after a plain save, which leaves the revision as it was', async () => {
    const { target, flush } = await open('doc-a', 7)
    reply(sent('handover.check.getLatest')[0], { report: report({ current: true }) })
    await flush()
    expect(target.textContent).not.toContain('earlier model')

    emit('project.statusChanged', { documentId: 'doc-a' })
    await flush()
    const reads = sent('handover.check.getLatest')
    expect(reads).toHaveLength(2)
    reply(reads[1], { report: report({ current: false }) })
    await flush()
    expect(target.textContent).toContain('the receipt describes an earlier model')

    // Another model's change is not this model's.
    emit('project.statusChanged', { documentId: 'doc-b' })
    await flush()
    expect(sent('handover.check.getLatest')).toHaveLength(2)
  })

  it('marks a receipt of an earlier save, and shows no other model’s check', async () => {
    const { target, flush, projectSnapshot } = await open('doc-a', 7)
    reply(sent('handover.check.getLatest')[0], { report: report({ current: false }) })
    await flush()
    expect(target.textContent).toContain('the receipt describes an earlier model')

    // Another model becomes active: its own last check is read, and doc-a's is not shown for it.
    projectSnapshot.set({ state: 'active', documentId: 'doc-b', revision: 9 })
    await flush()
    expect(target.textContent).not.toContain('KZ-HO-002')
    expect(sent('handover.check.getLatest')).toHaveLength(2)
  })
})
