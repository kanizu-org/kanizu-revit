import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { RpcEnvelope } from '$lib/bridge/rpc'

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

function reply(req: RpcEnvelope, payload: unknown): void {
  const event = new MessageEvent('message', {
    data: { kind: 'res', id: req.id, method: req.method, payload } satisfies RpcEnvelope
  })
  messageHandlers.forEach((handler) => handler(event))
}

function replyError(req: RpcEnvelope, code: string, message: string): void {
  const event = new MessageEvent('message', {
    data: { kind: 'res', id: req.id, method: req.method, error: { code, message } } satisfies RpcEnvelope
  })
  messageHandlers.forEach((handler) => handler(event))
}

function emitEvent(method: string, payload: unknown): void {
  const event = new MessageEvent('message', {
    data: { kind: 'evt', method, payload } satisfies RpcEnvelope
  })
  messageHandlers.forEach((handler) => handler(event))
}

function sent(method: string): RpcEnvelope[] {
  return postedMessages.filter((message) => message.method === method)
}

function sampleInspect(mode: 'template' | 'project', prepared = false) {
  const projectApplicable = mode === 'project'
  const groups = [
    {
      id: 'parameters',
      title: 'Shared parameters & standard',
      status: prepared ? 'pass' : 'fail',
      passCount: prepared ? 2 : 0,
      warnCount: 0,
      failCount: prepared ? 0 : 2,
      notApplicableCount: 0,
      items: [
        {
          id: 'standard-version',
          title: 'Kanizu GIS standard version',
          status: prepared ? 'pass' : 'fail',
          detail: prepared ? 'Stamped at current Kanizu GIS standard v2.' : 'gis_standard_version is not stamped.',
          action: prepared ? 'none' : 'prepareTemplate',
          elementIds: []
        },
        {
          id: 'shared-parameters',
          title: 'Shared parameters (15 frozen GUIDs)',
          status: prepared ? 'pass' : 'fail',
          detail: prepared ? 'All 15 shared parameters match.' : 'Missing shared parameters.',
          action: prepared ? 'none' : 'prepareTemplate',
          elementIds: []
        }
      ]
    },
    {
      id: 'template-views',
      title: 'QA schedules & export view template',
      status: prepared ? 'pass' : 'fail',
      passCount: prepared ? 5 : 0,
      warnCount: 0,
      failCount: prepared ? 0 : 5,
      notApplicableCount: 0,
      items: [
        {
          id: 'qa-schedule-floors',
          title: 'Kanizu GIS - Floors',
          status: prepared ? 'pass' : 'fail',
          detail: prepared ? 'Present.' : 'Missing QA schedule.',
          action: prepared ? 'none' : 'prepareTemplate',
          elementIds: []
        },
        {
          id: 'view-template-export-plan',
          title: 'GIS Export',
          status: prepared ? 'pass' : 'fail',
          detail: prepared ? 'Present.' : 'Missing view template.',
          action: prepared ? 'none' : 'prepareTemplate',
          elementIds: []
        }
      ]
    },
    {
      id: 'project-setup',
      title: 'Project georeferencing, Model IDs & levels',
      status: projectApplicable ? 'fail' : 'not_applicable',
      passCount: 0,
      warnCount: 0,
      failCount: projectApplicable ? 3 : 0,
      notApplicableCount: projectApplicable ? 0 : 3,
      items: [
        {
          id: 'project-crs',
          title: 'Japan Plane Rectangular CRS (EPSG:6669–6687)',
          status: projectApplicable ? 'fail' : 'not_applicable',
          detail: projectApplicable ? 'No georeference CRS configured yet.' : 'Not required in Template mode.',
          action: 'none',
          elementIds: []
        }
      ]
    }
  ]

  const applicableCount = projectApplicable ? 7 : 4
  const passCount = prepared ? 4 : 0
  const failCount = applicableCount - passCount

  return {
    documentKey: 'path:D:\\TEMPLATES\\KANIZUSTATIONMASTER2024.RTE',
    documentTitle: 'KanizuStationMaster2024.rte',
    reviewStamp: 'stamp-a1' as string | null | undefined,
    standardVersion: 2,
    modelVersion: prepared ? '2' : '',
    exportSummary: prepared ? 'Kanizu GIS standard 2: current.' : 'Kanizu GIS standard: not set up.',
    exportBlockers: [],
    findings: [],
    setupLines: prepared ? [] : ['Bind parameter gis_category'],
    proposals: [],
    unmatched: [],
    fixBlocker: '',
    readiness: {
      mode,
      suggestedMode: 'template',
      scorePercent: Math.round((100 * passCount) / applicableCount),
      isReady: failCount === 0,
      applicableCount,
      passCount,
      warnCount: 0,
      failCount,
      notApplicableCount: projectApplicable ? 0 : 3,
      canPrepareTemplate: !prepared,
      canSetupModel: !prepared,
      canFixFloorTypes: false,
      prepareTemplateLines: prepared
        ? []
        : [
            'Create QA schedule Kanizu GIS - Floors (gis_category, gis_restriction, category)',
            'Create view template GIS Export'
          ],
      groups
    }
  }
}

describe('GisStandardRoute readiness checklist & Prepare Template', () => {
  let cleanupInstance: (() => void) | undefined

  beforeEach(() => {
    messageHandlers = []
    postedMessages = []
    window.location.hash = '#/check'
    vi.resetModules()
    setupMockWebView()
  })

  afterEach(() => {
    cleanupInstance?.()
    cleanupInstance = undefined
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  const flushWith = (flushSync: () => void) => async () => {
    await Promise.resolve()
    await new Promise((resolve) => setTimeout(resolve, 0))
    flushSync()
  }

  const headerButton = (target: HTMLElement, name: RegExp) =>
    Array.from(target.querySelectorAll<HTMLButtonElement>('header button')).find((btn) => name.test(btn.textContent ?? ''))

  /** Opens the page as the ribbon does. Nothing has asked Revit to audit the model yet. */
  async function openRoute() {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: GisStandardRoute } = await import('../GisStandardRoute.svelte')
    const flush = flushWith(flushSync)

    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(GisStandardRoute, { target })
    cleanupInstance = () => unmount(instance)
    flushSync()
    await flush()

    return { target, flush }
  }

  /** Presses Check model, the one way the page starts an audit before it has a result. */
  async function pressCheckModel(target: HTMLElement, flush: () => Promise<void>) {
    const before = sent('gisStandard.inspect').length
    const button = headerButton(target, /^\s*Check model\s*$/)
    expect(button, 'Check model is offered').toBeDefined()
    expect(button!.disabled).toBe(false)
    button!.click()
    await flush()
    expect(sent('gisStandard.inspect')).toHaveLength(before + 1)
    return sent('gisStandard.inspect')[before]
  }

  /** Opens the page and checks the model on request. */
  async function openChecked(payload: unknown) {
    const { target, flush } = await openRoute()
    expect(sent('gisStandard.inspect')).toEqual([])
    reply(await pressCheckModel(target, flush), payload)
    await flush()
    return { target, flush }
  }

  const mountRoute = (initialMode: 'template' | 'project' = 'template', prepared = false) =>
    openChecked(sampleInspect(initialMode, prepared))

  it('switches between Template and Project mode via keyboard arrow keys and re-inspects with mode', async () => {
    const { target, flush } = await mountRoute('template', true)

    expect(target.textContent).toContain('100%')
    expect(target.textContent).toContain('Not required in Template mode')

    const templateRadio = target.querySelector<HTMLButtonElement>('[data-slot="segmented-control-item"][data-checked]')
    expect(templateRadio).not.toBeNull()
    expect(templateRadio!.textContent?.trim()).toBe('Template')
    expect(templateRadio!.getAttribute('role')).toBe('radio')
    expect(templateRadio!.getAttribute('aria-checked')).toBe('true')

    templateRadio!.focus()
    templateRadio!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }))
    await flush()

    const inspectCalls = sent('gisStandard.inspect')
    expect(inspectCalls).toHaveLength(2)
    expect(inspectCalls[1].payload).toEqual({ stationFolder: '', mode: 'project' })

    reply(inspectCalls[1], sampleInspect('project', true))
    await flush()

    expect(target.textContent).toContain('No georeference CRS configured yet.')
    expect(target.textContent).toContain('57%')
  })

  it('shows mode-aware not-applicable label for template-hygiene in Project mode', async () => {
    const { target, flush } = await openRoute()

    const payload = sampleInspect('project', true)
    payload.readiness.groups.splice(2, 0, {
      id: 'template-hygiene',
      title: 'Template zero-identity hygiene',
      status: 'not_applicable',
      passCount: 0,
      warnCount: 0,
      failCount: 0,
      notApplicableCount: 2,
      items: [
        {
          id: 'template-identity',
          title: 'No baked-in project identity',
          status: 'not_applicable',
          detail: 'Not applicable in Project mode — identities belong on a per-project .rvt.',
          action: 'none',
          elementIds: []
        }
      ]
    })

    reply(await pressCheckModel(target, flush), payload)
    await flush()

    expect(target.textContent).toContain('Template zero-identity hygiene')
    expect(target.textContent).toContain('Not required in Project mode')
    expect(target.textContent).not.toContain('Not required in Template mode')
  })

  it('toggles readiness checklist accordion sections with Enter and preserves ARIA expanded state', async () => {
    const { target, flush } = await mountRoute('template', false)

    const triggers = Array.from(target.querySelectorAll<HTMLButtonElement>('[data-slot="accordion-trigger"]'))
    expect(triggers.length).toBe(3)
    expect(triggers[0].getAttribute('aria-expanded')).toBe('true')
    expect(triggers[2].getAttribute('aria-expanded')).toBe('false')

    triggers[2].focus()
    triggers[2].click()
    await flush()
    expect(triggers[2].getAttribute('aria-expanded')).toBe('true')
    expect(target.textContent).toContain('Not required in Template mode.')

    triggers[0].click()
    await flush()
    expect(triggers[0].getAttribute('aria-expanded')).toBe('false')
  })

  it('runs Prepare Template RPC, shows log banner, and refreshes readiness to 100%', async () => {
    const { target, flush } = await mountRoute('template', false)

    const prepButton = Array.from(target.querySelectorAll<HTMLButtonElement>('[data-slot="button"]')).find((btn) =>
      /Prepare template/.test(btn.textContent ?? '')
    )
    expect(prepButton).toBeDefined()
    expect(prepButton!.disabled).toBe(false)

    prepButton!.click()
    await flush()

    const prepReq = sent('gisStandard.prepareTemplate')[0]
    expect(prepReq).toBeDefined()
    reply(prepReq, {
      log: ['Created QA schedule Kanizu GIS - Floors', 'Created view template GIS Export'],
      skipped: []
    })
    await flush()

    const inspectCalls = sent('gisStandard.inspect')
    expect(inspectCalls).toHaveLength(2)
    reply(inspectCalls[1], sampleInspect('template', true))
    await flush()

    expect(target.textContent).toContain('Template prepared')
    expect(target.textContent).toContain('Created view template GIS Export')
    expect(target.textContent).toContain('100%')
  })

  it('validates an external .rfa folder through dialog.openFolder and gisStandard.validateRfaFolder', async () => {
    const { target, flush } = await mountRoute('template', true)

    const rfaButton = Array.from(target.querySelectorAll<HTMLButtonElement>('[data-slot="button"]')).find((btn) =>
      /Validate \.rfa folder/.test(btn.textContent ?? '')
    )
    expect(rfaButton).toBeDefined()
    rfaButton!.click()
    await flush()

    const folderReq = sent('dialog.openFolder')[0]
    expect(folderReq).toBeDefined()
    reply(folderReq, { path: 'C:\\Families' })
    await flush()

    const rfaReq = sent('gisStandard.validateRfaFolder')[0]
    expect(rfaReq).toBeDefined()
    expect(rfaReq.payload).toEqual({ folderPath: 'C:\\Families' })
    reply(rfaReq, {
      folderPath: 'C:\\Families',
      totalFilesFound: 245,
      inspectedFileCount: 200,
      truncated: true,
      passCount: 1,
      warnCount: 0,
      failCount: 1,
      items: [
        {
          familyName: 'j EV : EV_1500',
          category: 'OST_MechanicalEquipment',
          status: 'pass',
          detail: 'Matches standard elevator family with gis_kind = elevator.',
          filePath: 'C:\\Families\\j EV.rfa'
        },
        {
          familyName: 'BadLift : A',
          category: 'OST_GenericModel',
          status: 'fail',
          detail: "Invalid gis_kind 'lift'.",
          filePath: 'C:\\Families\\BadLift.rfa'
        }
      ]
    })
    await flush()

    const results = target.querySelector('[data-testid="rfa-validation-results"]')
    expect(results).not.toBeNull()
    expect(results!.textContent).toContain('Only the first 200 of 245 .rfa files were inspected.')
    expect(results!.textContent).toContain('C:\\Families: 1 passed, 0 warning(s), 1 failed')
    expect(results!.textContent).toContain('BadLift : A')
  })

  it('distinguishes empty .rfa folders from folders with only non-GIS families', async () => {
    const { target, flush } = await mountRoute('template', true)

    const rfaButton = Array.from(target.querySelectorAll<HTMLButtonElement>('[data-slot="button"]')).find((btn) =>
      /Validate \.rfa folder/.test(btn.textContent ?? '')
    )!

    rfaButton.click()
    await flush()
    reply(sent('dialog.openFolder')[0], { path: 'C:\\Empty' })
    await flush()
    reply(sent('gisStandard.validateRfaFolder')[0], {
      folderPath: 'C:\\Empty',
      totalFilesFound: 0,
      inspectedFileCount: 0,
      truncated: false,
      passCount: 0,
      warnCount: 0,
      failCount: 0,
      items: []
    })
    await flush()

    expect(target.querySelector('[data-testid="rfa-validation-results"]')!.textContent).toContain(
      'No .rfa family files were found in C:\\Empty.'
    )

    rfaButton.click()
    await flush()
    reply(sent('dialog.openFolder')[1], { path: 'C:\\FurnitureOnly' })
    await flush()
    reply(sent('gisStandard.validateRfaFolder')[1], {
      folderPath: 'C:\\FurnitureOnly',
      totalFilesFound: 3,
      inspectedFileCount: 3,
      truncated: false,
      passCount: 0,
      warnCount: 0,
      failCount: 0,
      items: []
    })
    await flush()

    const resultsText = target.querySelector('[data-testid="rfa-validation-results"]')!.textContent ?? ''
    expect(resultsText).toContain('Inspected 3 .rfa file(s) in C:\\FurnitureOnly; none were in GIS-validated categories (circulation or doors).')
    expect(resultsText).not.toContain('No .rfa family files were found')
  })

  it('keeps auto-detection on Check again, and a new document waits for Check model with the mode override reset', async () => {
    const { target, flush } = await mountRoute('template', true)

    const refreshButton = headerButton(target, /Check again/)
    expect(refreshButton).toBeDefined()
    refreshButton!.click()
    await flush()

    expect(sent('gisStandard.inspect')).toHaveLength(2)
    expect(sent('gisStandard.inspect')[1].payload).toEqual({ stationFolder: '' })
    reply(sent('gisStandard.inspect')[1], sampleInspect('template', true))
    await flush()

    const projectRadio = Array.from(target.querySelectorAll<HTMLButtonElement>('[data-slot="segmented-control-item"]')).find(
      (btn) => btn.textContent?.trim() === 'Project'
    )!
    projectRadio.click()
    await flush()
    expect(sent('gisStandard.inspect')[2].payload).toEqual({ stationFolder: '', mode: 'project' })
    reply(sent('gisStandard.inspect')[2], sampleInspect('project', true))
    await flush()

    emitEvent('document.changed', { documentId: 'doc-2', documentTitle: 'StationB.rvt' })
    await flush()

    // The other document is not audited until asked, and nothing of the last one stays on screen.
    expect(sent('gisStandard.inspect')).toHaveLength(3)
    expect(target.querySelector('[data-testid="check-model-guide"]')?.textContent).toContain('The active model changed')
    expect(target.textContent).not.toContain('Standard version')
    expect(target.textContent).not.toContain('No georeference CRS configured yet.')
    expect(headerButton(target, /Check again/)).toBeUndefined()

    const next = await pressCheckModel(target, flush)
    expect(next.payload).toEqual({ stationFolder: '' })
  })

  describe('entering Check', () => {
    it('audits nothing on entry and says how to start, on every tab', async () => {
      const { target, flush } = await openRoute()

      expect(sent('gisStandard.inspect')).toEqual([])
      const guide = target.querySelector('[data-testid="check-model-guide"]')
      expect(guide?.textContent).toContain('This model has not been checked yet')
      expect(guide?.textContent).toContain('Check model')
      expect(guide?.textContent).toContain('changes nothing')
      expect(headerButton(target, /^\s*Check model\s*$/)!.disabled).toBe(false)
      expect(target.textContent).not.toContain('Reading the model')
      expect(target.textContent).not.toContain('Standard version')
      expect(target.querySelector('[data-testid="continue-bar"]')).toBeNull()

      const tabs = Array.from(target.querySelectorAll<HTMLButtonElement>('[role="radio"]'))
      expect(tabs.map((tab) => tab.textContent?.trim())).toEqual(['Standard', 'Parameters', 'GDB edits', 'Network', 'Handover'])
      for (const tab of [...tabs.slice(1), tabs[0]]) {
        tab.click()
        await flush()
        expect(tab.getAttribute('aria-checked')).toBe('true')
        expect(sent('gisStandard.inspect')).toEqual([])
      }
      // Back on Standard the guide is still there.
      expect(target.querySelector('[data-testid="check-model-guide"]')).not.toBeNull()
    })

    it('opens the drift address on GDB edits, which reads the drift file and not the model audit', async () => {
      window.location.hash = '#/check/drift'
      const { target } = await openRoute()

      const tab = Array.from(target.querySelectorAll('[role="radio"]')).find((radio) => radio.getAttribute('aria-checked') === 'true')
      expect(tab?.textContent?.trim()).toBe('GDB edits')
      expect(sent('gisDrift.inspect')).toHaveLength(1)
      expect(sent('gisDrift.inspect')[0].payload).toEqual({ path: '', pick: false })
      expect(sent('gisStandard.inspect')).toEqual([])
    })

    it('follows a later address while it stays open, and keeps a tab picked on the page', async () => {
      const checkedTab = (target: HTMLElement) =>
        Array.from(target.querySelectorAll('[role="radio"]')).find((radio) => radio.getAttribute('aria-checked') === 'true')?.textContent?.trim()
      const navigate = async (hash: string, flush: () => Promise<void>) => {
        const changed = new Promise((resolve) => window.addEventListener('hashchange', resolve, { once: true }))
        window.location.hash = hash
        await changed
        await flush()
      }
      const { target, flush } = await openRoute()
      expect(checkedTab(target)).toBe('Standard')

      // The earlier export link opens GDB edits on the page already open.
      await navigate('#/gis-standard/drift', flush)
      expect(checkedTab(target)).toBe('GDB edits')
      expect(sent('gisDrift.inspect')).toHaveLength(1)

      // A tab picked on the page stays until the address changes again.
      Array.from(target.querySelectorAll<HTMLButtonElement>('[role="radio"]')).find((radio) => radio.textContent?.trim() === 'Parameters')!.click()
      await flush()
      expect(checkedTab(target)).toBe('Parameters')

      await navigate('#/check/drift', flush)
      expect(checkedTab(target)).toBe('GDB edits')

      // The status bar's Check segment goes back to Standard.
      await navigate('#/check', flush)
      expect(checkedTab(target)).toBe('Standard')

      // The Settings address opens a dialog over the page: the tab stays.
      Array.from(target.querySelectorAll<HTMLButtonElement>('[role="radio"]')).find((radio) => radio.textContent?.trim() === 'Network')!.click()
      await flush()
      await navigate('#/settings', flush)
      expect(checkedTab(target)).toBe('Network')
      expect(sent('gisStandard.inspect')).toEqual([])
    })

    it('reads the model once per press, shows it is reading, and then offers Check again', async () => {
      const { target, flush } = await openRoute()

      const request = await pressCheckModel(target, flush)
      expect(request.payload).toEqual({ stationFolder: '' })
      expect(target.textContent).toContain('Reading the model')
      expect(target.querySelector('[data-testid="check-model-guide"]')).toBeNull()
      // Busy: a second press cannot start a second audit.
      const reading = headerButton(target, /Check model/)!
      expect(reading.disabled).toBe(true)
      reading.click()
      await flush()
      expect(sent('gisStandard.inspect')).toHaveLength(1)

      reply(request, sampleInspect('template', false))
      await flush()

      expect(target.textContent).toContain('Standard version')
      expect(target.querySelector('[data-testid="check-model-guide"]')).toBeNull()
      expect(headerButton(target, /^\s*Check model\s*$/)).toBeUndefined()
      expect(headerButton(target, /Check again/)!.disabled).toBe(false)
      expect(target.querySelector('[data-testid="continue-bar"]')).not.toBeNull()
    })

    it('keeps the guide and the action when the check fails', async () => {
      const { target, flush } = await openRoute()
      const request = await pressCheckModel(target, flush)
      messageHandlers.forEach((handler) =>
        handler(
          new MessageEvent('message', {
            data: { kind: 'res', id: request.id, method: request.method, error: { code: 'failed', message: 'No model is open.' } } satisfies RpcEnvelope
          })
        )
      )
      await flush()

      expect(target.querySelector('[role="alert"]')?.textContent).toContain('No model is open.')
      expect(target.querySelector('[data-testid="check-model-guide"]')).not.toBeNull()
      expect(headerButton(target, /^\s*Check model\s*$/)!.disabled).toBe(false)
    })
  })

  describe('replies for a document that is no longer active', () => {
    const repairable = (title: string, message: string) => ({
      ...sampleInspect('template', false),
      documentTitle: title,
      findings: [{ severity: 'error', topic: 'floor types', message, elementIds: [11], fix: 'resetFloorType', fixTargetId: 11 }]
    })
    const repairButtons = (target: HTMLElement) =>
      Array.from(target.querySelectorAll<HTMLButtonElement>('button')).filter((btn) =>
        /Reset to standard|Prepare template|Apply \d+ change|Apply to \d+ type|Select \d+/.test(btn.textContent ?? '')
      )

    it('drops a late audit of the earlier document: nothing of it shows and nothing can be repaired', async () => {
      const { target, flush } = await openRoute()
      const docAReq = await pressCheckModel(target, flush)

      emitEvent('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()

      // No audit of the new document starts by itself, and the page is not left reading.
      expect(sent('gisStandard.inspect')).toHaveLength(1)
      expect(target.textContent).not.toContain('Reading the model')
      expect(headerButton(target, /^\s*Check model\s*$/)!.disabled).toBe(false)

      reply(docAReq, repairable('ModelA.rvt', 'Stale Model A finding'))
      await flush()

      expect(target.textContent).not.toContain('Stale Model A finding')
      expect(target.textContent).not.toContain('Standard version')
      expect(target.textContent).not.toContain('Bind parameter gis_category')
      expect(repairButtons(target)).toEqual([])
      expect(target.querySelector('[data-testid="continue-bar"]')).toBeNull()
      expect(target.querySelector('[data-testid="check-model-guide"]')?.textContent).toContain('The active model changed')
      expect(sent('gisStandard.inspect')).toHaveLength(1)
      expect(postedMessages.filter((message) => /^gisStandard\.(setup|prepareTemplate|fixFloorTypes|resetFloorType)$/.test(message.method))).toEqual([])
    })

    it('shows the new document when the earlier audit answers after it', async () => {
      const { target, flush } = await openRoute()
      const docAReq = await pressCheckModel(target, flush)

      emitEvent('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()
      const docBReq = await pressCheckModel(target, flush)

      reply(docBReq, {
        ...sampleInspect('project', true),
        documentTitle: 'ModelB.rvt',
        findings: [{ severity: 'warning', topic: 'levels', message: 'Model B finding', elementIds: [], fix: '', fixTargetId: 0 }]
      })
      await flush()
      expect(target.textContent).toContain('Model B finding')

      reply(docAReq, repairable('ModelA.rvt', 'Stale Model A finding'))
      await flush()
      expect(target.textContent).toContain('Model B finding')
      expect(target.textContent).not.toContain('Stale Model A finding')
      expect(repairButtons(target)).toEqual([])
    })

    it('drops the earlier audit when it answers while the new document is being read', async () => {
      const { target, flush } = await openRoute()
      const docAReq = await pressCheckModel(target, flush)
      emitEvent('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()
      const docBReq = await pressCheckModel(target, flush)

      reply(docAReq, repairable('ModelA.rvt', 'Stale Model A finding'))
      await flush()

      // Still reading B: A's answer neither shows nor ends the read.
      expect(target.textContent).not.toContain('Stale Model A finding')
      expect(repairButtons(target)).toEqual([])
      expect(target.textContent).toContain('Reading the model')
      expect(headerButton(target, /Check model/)!.disabled).toBe(true)

      reply(docBReq, repairable('ModelB.rvt', 'Model B finding'))
      await flush()
      expect(target.textContent).toContain('Model B finding')
      expect(repairButtons(target).length).toBeGreaterThan(0)
    })

    it('drops a late repair reply of the earlier document and does not audit the new one for it', async () => {
      const { target, flush } = await openChecked(repairable('ModelA.rvt', 'Model A finding'))

      repairButtons(target).find((btn) => /Reset to standard/.test(btn.textContent ?? ''))!.click()
      await flush()
      const resetReq = sent('gisStandard.resetFloorType')[0]
      expect(resetReq.payload).toEqual({ floorTypeId: 11, reviewStamp: 'stamp-a1' })

      emitEvent('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()
      expect(repairButtons(target)).toEqual([])
      // The repair is still running in Revit, so a check cannot start over it.
      expect(headerButton(target, /Check model/)!.disabled).toBe(true)

      reply(resetReq, { log: ['Reset floor type 11'], skipped: [] })
      await flush()

      expect(target.textContent).not.toContain('Floor type reset to the standard')
      expect(target.textContent).not.toContain('Model A finding')
      expect(repairButtons(target)).toEqual([])
      expect(sent('gisStandard.inspect')).toHaveLength(1)
      expect(headerButton(target, /^\s*Check model\s*$/)!.disabled).toBe(false)
    })
  })

  it('reads the model again after an explicit repair, without another press', async () => {
    const { target, flush } = await openChecked({
      ...sampleInspect('template', false),
      findings: [{ severity: 'error', topic: 'floor types', message: 'Changed category', elementIds: [], fix: 'resetFloorType', fixTargetId: 11 }]
    })

    Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((btn) => /Reset to standard/.test(btn.textContent ?? ''))!.click()
    await flush()
    reply(sent('gisStandard.resetFloorType')[0], { log: ['Reset floor type 11'], skipped: [] })
    await flush()

    expect(sent('gisStandard.inspect')).toHaveLength(2)
    expect(sent('gisStandard.inspect')[1].payload).toEqual({ stationFolder: '' })
    reply(sent('gisStandard.inspect')[1], sampleInspect('template', false))
    await flush()
    expect(target.textContent).toContain('Floor type reset to the standard')
    expect(target.textContent).not.toContain('Changed category')
  })

  it('exposes named ui-sdk controls to createAgent and allows switching mode via agent.act', async () => {
    const { createAgent } = await import('@ui-sdk/svelte/agent')
    const agent = createAgent()
    const { flush } = await mountRoute('template', false)

    const entries = agent.snapshot().filter((entry) => !entry.offPage && entry.component !== 'more')
    expect(entries.length).toBeGreaterThan(0)
    for (const entry of entries) {
      expect(entry.label, `${entry.component} ${entry.ref} has no name`).toBeTruthy()
    }

    const labels = entries.map((entry) => entry.label)
    expect(labels).toContain('Readiness mode')
    expect(labels).toContain('Readiness score')
    expect(labels).toContain('Readiness checklist groups')
    expect(labels).toContain('Prepare template')

    const result = await agent.act({
      steps: [{ ref: 'Readiness mode', action: 'setValue', args: ['Project'] }]
    })
    expect(result.ok, result.error?.message).toBe(true)
    await flush()

    const inspectCalls = sent('gisStandard.inspect')
    expect(inspectCalls.at(-1)?.payload).toEqual({ stationFolder: '', mode: 'project' })
  })

  it('names Project mode button for what it creates, replaces Set up model button with Included in the step above, and shows only one pine primary button in the bottom bar (rgs-13, rgs-17)', async () => {
    const { target, flush } = await openRoute()

    const payload: Record<string, any> = sampleInspect('project', false)
    payload.readiness.prepareTemplateLines = [
      'Create QA schedule Kanizu GIS - Floors (gis_category, gis_restriction, category)',
      'Create QA schedule Kanizu GIS - Circulation (gis_kind, gis_direction, gis_levels_served)',
      'Create QA schedule Kanizu GIS - Doors (gis_door, gis_access_con)',
      'Create view template GIS Export'
    ]
    payload.proposals = [
      {
        floorTypeId: 10,
        floorTypeName: '1F 床',
        floorCount: 4,
        standardTypeName: 'j ラチ内コンコース_床',
        gisCategory: 'walkway',
        gisRestriction: 'rachi_nai',
        material: 'GIS_ラチ内コンコース',
        reason: 'words',
        newName: ''
      }
    ]

    reply(await pressCheckModel(target, flush), payload)
    await flush()

    // Page header keeps only Check again + problems pill, no committing buttons.
    const header = target.querySelector('header')!
    expect(header.textContent).toContain('Check again')
    expect(header.textContent).not.toContain('Create 3 schedules')

    // Set up model card replaces its button with "Included in the step above".
    const includedNote = target.querySelector('[data-testid="setup-included-note"]')
    expect(includedNote).not.toBeNull()
    expect(includedNote!.textContent?.trim()).toBe('Included in the step above')

    // Bottom bar holds the single primary pine button with the Project mode label, and Fix floor types as secondary.
    const continueBar = target.querySelector('[data-testid="continue-bar"]')
    expect(continueBar).not.toBeNull()
    const primaryButtons = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).filter((btn) =>
      btn.className.includes('bg-primary')
    )
    expect(primaryButtons).toHaveLength(1)
    expect(primaryButtons[0].textContent?.trim()).toBe('Create 3 schedules and the view template')
    expect(continueBar!.contains(primaryButtons[0])).toBe(true)

    const fixButton = Array.from(continueBar!.querySelectorAll<HTMLButtonElement>('button')).find((btn) =>
      /Apply to 1 type\(s\)/.test(btn.textContent ?? '')
    )
    expect(fixButton).toBeDefined()
    expect(fixButton!.className).not.toContain('bg-primary')
  })

  it('falls through to Set up model on a Project-mode model when schedules & view template already exist', async () => {
    const { target, flush } = await openRoute()

    const payload = sampleInspect('project', false)
    // C# sets canPrepareTemplate = canSetupModel || templatePlan.HasActionableSteps.
    // Here schedules and view template already exist (prepareTemplateLines empty), only setupLines remain.
    payload.readiness.canPrepareTemplate = true
    payload.readiness.canSetupModel = true
    payload.readiness.prepareTemplateLines = []
    payload.setupLines = ['Bind parameter gis_category', 'Set gis_standard_version 2']

    reply(await pressCheckModel(target, flush), payload)
    await flush()

    // Must NOT claim "Included in the step above" when no prepare preview exists.
    expect(target.querySelector('[data-testid="setup-included-note"]')).toBeNull()

    const continueBar = target.querySelector('[data-testid="continue-bar"]')!
    expect(continueBar.textContent).toContain('Set up model · 2 change(s)')
    const primaryButtons = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).filter((btn) =>
      btn.className.includes('bg-primary')
    )
    expect(primaryButtons).toHaveLength(1)
    expect(primaryButtons[0].textContent?.trim()).toBe('Apply 2 change(s)')

    // Clicking runs gisStandard.setup (not prepareTemplate) and shows the setup-done banner.
    primaryButtons[0].click()
    await flush()

    expect(sent('gisStandard.prepareTemplate')).toHaveLength(0)
    const setupReq = sent('gisStandard.setup')[0]
    expect(setupReq).toBeDefined()
    reply(setupReq, { log: ['Bound gis_category', 'Stamped v2'], skipped: [] })
    await flush()
    reply(sent('gisStandard.inspect')[1], sampleInspect('project', true))
    await flush()

    expect(target.textContent).toContain('Set up model applied')
    expect(target.textContent).not.toContain('Schedules and view template created')
  })
  describe('review stamp: a repair applies only to the check it was chosen in', () => {
    const STALE = 'GIS_STANDARD_REVIEW_STALE'
    const staleText = 'The model changed after it was checked, or another model is active now. Nothing was changed. Press Check again, review the preview, then apply it again.'
    const withFix = (stamp: string | null | undefined) => ({
      ...sampleInspect('project', false),
      reviewStamp: stamp,
      setupLines: ['Bind parameter gis_category'],
      findings: [{ severity: 'error', topic: 'floor types', message: 'Changed category', elementIds: [11], fix: 'resetFloorType', fixTargetId: 11 }],
      proposals: [
        { floorTypeId: 10, floorTypeName: '1F 床', floorCount: 4, standardTypeName: 'j ラチ内コンコース_床', gisCategory: 'walkway', gisRestriction: 'rachi_nai', material: 'GIS_ラチ内コンコース', reason: 'words', newName: '' }
      ]
    })
    const button = (target: HTMLElement, name: RegExp) =>
      Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((btn) => name.test(btn.textContent ?? ''))
    const repairs = () => postedMessages.filter((message) => /^gisStandard\.(setup|prepareTemplate|fixFloorTypes|resetFloorType)$/.test(message.method))

    it.each([
      ['prepareTemplate', /Create 1 schedule and the view template/, { documentKey: 'path:D:\\TEMPLATES\\KANIZUSTATIONMASTER2024.RTE', reviewStamp: 'stamp-a1' }],
      ['fixFloorTypes', /Apply to 1 type/, { accepted: [{ floorTypeId: 10, standardTypeName: 'j ラチ内コンコース_床' }], reviewStamp: 'stamp-a1' }],
      ['resetFloorType', /Reset to standard/, { floorTypeId: 11, reviewStamp: 'stamp-a1' }]
    ])('echoes the stamp of the check shown on %s', async (method, name, payload) => {
      const { target, flush } = await openChecked(withFix('stamp-a1'))

      button(target, name)!.click()
      await flush()

      expect(repairs().map((message) => message.method)).toEqual([`gisStandard.${method}`])
      expect(sent(`gisStandard.${method}`)[0].payload).toEqual(payload)
    })

    it('echoes the stamp on Set up model', async () => {
      const payload = { ...sampleInspect('project', false), reviewStamp: 'stamp-a1' }
      payload.readiness.prepareTemplateLines = []
      payload.setupLines = ['Bind parameter gis_category']
      const { target, flush } = await openChecked(payload)

      button(target, /Apply 1 change/)!.click()
      await flush()

      expect(sent('gisStandard.setup')[0].payload).toEqual({ reviewStamp: 'stamp-a1' })
    })

    it('shows a stale refusal with Check again, keeps the preview and does not read the model by itself', async () => {
      const { target, flush } = await openChecked(withFix('stamp-a1'))

      button(target, /Reset to standard/)!.click()
      await flush()
      replyError(sent('gisStandard.resetFloorType')[0], STALE, staleText)
      await flush()

      expect(target.textContent).toContain('Press Check again')
      expect(target.textContent).toContain('Changed category')
      expect(target.textContent).not.toContain('Floor type reset to the standard')
      expect(sent('gisStandard.inspect')).toHaveLength(1)

      // Only the user's Check again reads the model, and the next repair carries the new check's stamp.
      headerButton(target, /Check again/)!.click()
      await flush()
      expect(sent('gisStandard.inspect')).toHaveLength(2)
      reply(sent('gisStandard.inspect')[1], withFix('stamp-a2'))
      await flush()
      expect(target.textContent).not.toContain('Press Check again')

      button(target, /Reset to standard/)!.click()
      await flush()
      expect(sent('gisStandard.resetFloorType')[1].payload).toEqual({ floorTypeId: 11, reviewStamp: 'stamp-a2' })
    })

    it('falls back to the localized stale text when the host sends none', async () => {
      const { target, flush } = await openChecked(withFix('stamp-a1'))

      button(target, /Apply to 1 type/)!.click()
      await flush()
      replyError(sent('gisStandard.fixFloorTypes')[0], STALE, '')
      await flush()

      expect(target.textContent).toContain(staleText)
      expect(sent('gisStandard.inspect')).toHaveLength(1)
    })

    it('still reads the model again after any other failure, as before', async () => {
      const { target, flush } = await openChecked(withFix('stamp-a1'))

      button(target, /Reset to standard/)!.click()
      await flush()
      replyError(sent('gisStandard.resetFloorType')[0], 'HANDLER_ERROR', 'Open an editable project model to change it.')
      await flush()

      expect(sent('gisStandard.inspect')).toHaveLength(2)
    })

    it('after switching A to B and back to A, offers no repair until Check again and then uses the new stamp', async () => {
      const { target, flush } = await openChecked(withFix('stamp-a1'))

      emitEvent('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()
      emitEvent('document.changed', { documentId: 'doc-a', documentTitle: 'ModelA.rvt' })
      await flush()

      expect(button(target, /Reset to standard|Apply to 1 type|Apply \d+ change|Create 1 schedule and the view template/)).toBeUndefined()
      expect(sent('gisStandard.inspect')).toHaveLength(1)

      reply(await pressCheckModel(target, flush), withFix('stamp-a3'))
      await flush()
      button(target, /Apply to 1 type/)!.click()
      await flush()

      expect(repairs()).toHaveLength(1)
      expect((sent('gisStandard.fixFloorTypes')[0].payload as { reviewStamp: string }).reviewStamp).toBe('stamp-a3')
    })

    it('sends no stamp it was not given, so the host refuses a check from an older host', async () => {
      const { target, flush } = await openChecked(withFix(undefined))

      button(target, /Reset to standard/)!.click()
      await flush()

      expect(sent('gisStandard.resetFloorType')[0].payload).toEqual({ floorTypeId: 11, reviewStamp: null })
    })
  })
})
