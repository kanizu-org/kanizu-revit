import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { GisTemplateReadinessResponse } from '$lib/bridge/contracts.generated'
import type { RpcEnvelope } from '$lib/bridge/rpc'

vi.hoisted(() => {
  const storage = new Map<string, string>()
  Object.defineProperty(globalThis, 'localStorage', {
    value: {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => {
        storage.set(key, String(value))
      },
      removeItem: (key: string) => {
        storage.delete(key)
      },
      clear: () => {
        storage.clear()
      }
    },
    writable: true,
    configurable: true
  })
  window.matchMedia = ((query: string) => ({
    matches: false,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {}
  })) as unknown as typeof window.matchMedia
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

function replyError(req: RpcEnvelope, message: string, code = 'HANDLER_ERROR'): void {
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

function readyResponse(documentKey = 'path:D:\\MODELS\\READY.RVT'): GisTemplateReadinessResponse {
  return {
    documentKey,
    documentTitle: 'Ready.rvt',
    status: 'ready',
    isReady: true,
    canPrepareTemplate: false,
    isReadOnly: false,
    hasGisAreaScheme: true,
    missingGisAreaScheme: false,
    prepareStepCount: 0,
    missingItems: [],
    reviewStamp: `stamp:${documentKey}`
  }
}

function missingTemplateResponse(
  documentKey = 'path:D:\\MODELS\\FRESH.RVT',
  includeAreaSchemeMissing = true,
  reviewStamp: string | null = `stamp:${documentKey}`
): GisTemplateReadinessResponse {
  return {
    documentKey,
    reviewStamp,
    documentTitle: 'Fresh.rvt',
    status: 'not_prepared',
    isReady: false,
    canPrepareTemplate: true,
    isReadOnly: false,
    hasGisAreaScheme: !includeAreaSchemeMissing,
    missingGisAreaScheme: includeAreaSchemeMissing,
    prepareStepCount: 5,
    missingItems: [
      {
        id: 'shared-parameters',
        label: 'Shared parameters',
        detail: 'Missing shared parameters.',
        severity: 'fail',
        fixableByPrepare: true
      },
      {
        id: 'standard-floor-types',
        label: 'Standard floor types',
        detail: 'Missing standard floor types.',
        severity: 'fail',
        fixableByPrepare: true
      },
      {
        id: 'view-template-export-plan',
        label: 'GIS Export view template',
        detail: "View template 'GIS Export' is missing.",
        severity: 'fail',
        fixableByPrepare: true
      },
      ...(includeAreaSchemeMissing
        ? [
            {
              id: 'gis-area-scheme',
              label: "AreaScheme 'GIS Area'",
              detail: "AreaScheme 'GIS Area' is missing.",
              severity: 'warn',
              fixableByPrepare: false
            }
          ]
        : [])
    ]
  }
}

function areaSchemeOnlyResponse(documentKey = 'path:D:\\MODELS\\FRESH.RVT'): GisTemplateReadinessResponse {
  return {
    documentKey,
    documentTitle: 'Fresh.rvt',
    status: 'needs_attention',
    isReady: false,
    canPrepareTemplate: false,
    isReadOnly: false,
    hasGisAreaScheme: false,
    missingGisAreaScheme: true,
    prepareStepCount: 0,
    missingItems: [
      {
        id: 'gis-area-scheme',
        label: "AreaScheme 'GIS Area'",
        detail: "AreaScheme 'GIS Area' is missing.",
        severity: 'warn',
        fixableByPrepare: false
      }
    ]
  }
}

describe('TemplateReadinessBanner', () => {
  let cleanupInstance: (() => void) | undefined

  beforeEach(() => {
    messageHandlers = []
    postedMessages = []
    localStorage.clear()
    window.location.hash = '#/context'
    vi.resetModules()
    setupMockWebView()
  })

  afterEach(() => {
    cleanupInstance?.()
    cleanupInstance = undefined
    document.body.innerHTML = ''
    vi.restoreAllMocks()
  })

  async function mountBanner(onprepared?: () => void) {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: TemplateReadinessBanner } = await import('../TemplateReadinessBanner.svelte')

    const flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }

    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(TemplateReadinessBanner, { target, props: { onprepared } })
    cleanupInstance = () => unmount(instance)
    flushSync()

    return { target, flush }
  }

  it('shows a compact calm green pill when the Kanizu GIS template is ready', async () => {
    const { target, flush } = await mountBanner()

    const req = sent('gisStandard.templateReadiness')[0]
    expect(req).toBeDefined()
    reply(req, readyResponse())
    await flush()

    const readyEl = target.querySelector('[data-testid="template-readiness-ready"]')
    expect(readyEl).not.toBeNull()
    expect(readyEl!.textContent).toContain('Kanizu GIS template ready')
    expect(target.querySelector('[data-testid="template-readiness-alert"]')).toBeNull()
  })

  it('renders missing template items, GIS Area note, and actions when model is not prepared', async () => {
    const { target, flush } = await mountBanner()

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\A.RVT', true))
    await flush()

    const alertEl = target.querySelector('[data-testid="template-readiness-alert"]')
    expect(alertEl).not.toBeNull()
    expect(alertEl!.textContent).toContain('Kanizu GIS template is not prepared on this model')
    expect(alertEl!.textContent).toContain('Shared parameters')
    expect(alertEl!.textContent).toContain('Standard floor types')
    expect(alertEl!.textContent).toContain('GIS Export view template')
    expect(alertEl!.textContent).toContain("AreaScheme 'GIS Area'")
    expect(target.querySelector('[data-testid="template-readiness-gis-area-note"]')!.textContent).toContain(
      'Starter Kit (.rte)'
    )

    const buttonLabels = Array.from(alertEl!.querySelectorAll<HTMLButtonElement>('button')).map((b) =>
      b.textContent?.trim()
    )
    expect(buttonLabels).toContain('Prepare current model')
    expect(buttonLabels).toContain('Open GIS standard')
    expect(buttonLabels).toContain('Continue anyway')
  })

  it('runs Prepare current model with documentKey and refreshes to ready state immediately', async () => {
    const onprepared = vi.fn()
    const { target, flush } = await mountBanner(onprepared)

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\A.RVT', false))
    await flush()

    const prepareButton = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Prepare current model')
    )
    expect(prepareButton).toBeDefined()
    prepareButton!.click()
    await flush()

    const prepReq = sent('gisStandard.prepareTemplate')[0]
    expect(prepReq).toBeDefined()
    expect(prepReq.payload).toEqual({ documentKey: 'path:D:\\MODELS\\A.RVT', reviewStamp: 'stamp:path:D:\\MODELS\\A.RVT' })

    reply(prepReq, {
      log: ['Bound shared parameters', 'Created view template GIS Export'],
      skipped: []
    })
    await flush()

    expect(onprepared).toHaveBeenCalledTimes(1)
    const readinessCalls = sent('gisStandard.templateReadiness')
    expect(readinessCalls).toHaveLength(2)

    reply(readinessCalls[1], readyResponse('path:D:\\MODELS\\A.RVT'))
    await flush()

    expect(target.querySelector('[data-testid="template-readiness-ready"]')!.textContent).toContain(
      'Kanizu GIS template ready'
    )
    expect(target.querySelector('[data-testid="template-readiness-alert"]')).toBeNull()
  })

  it('keeps the GIS Area Starter Kit note when in-place prepare finishes with AreaScheme still missing', async () => {
    const { target, flush } = await mountBanner()

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\PLAIN.RVT', true))
    await flush()

    const prepareButton = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Prepare current model')
    )!
    prepareButton.click()
    await flush()

    reply(sent('gisStandard.prepareTemplate')[0], { log: ['Prepared'], skipped: [] })
    await flush()

    reply(sent('gisStandard.templateReadiness')[1], areaSchemeOnlyResponse('path:D:\\MODELS\\PLAIN.RVT'))
    await flush()

    const alertEl = target.querySelector('[data-testid="template-readiness-alert"]')
    expect(alertEl).not.toBeNull()
    expect(alertEl!.textContent).toContain('In-place model preparation finished.')
    expect(alertEl!.textContent).toContain("AreaScheme 'GIS Area'")
    expect(alertEl!.textContent).toContain('Starter Kit (.rte)')
    const buttonLabels = Array.from(alertEl!.querySelectorAll<HTMLButtonElement>('button')).map((b) =>
      b.textContent?.trim()
    )
    expect(buttonLabels).not.toContain('Prepare current model')
    expect(buttonLabels).toContain('Open GIS standard')
    expect(buttonLabels).toContain('Continue anyway')
  })

  it('navigates to #/check and allows Continue anyway without locking out import', async () => {
    const { target, flush } = await mountBanner()

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse())
    await flush()

    const openBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Open GIS standard')
    )!
    openBtn.click()
    expect(window.location.hash).toBe('#/check')

    const continueBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Continue anyway')
    )!
    continueBtn.click()
    await flush()

    expect(target.querySelector('[data-testid="template-readiness-acknowledged"]')!.textContent).toContain(
      'continuing anyway'
    )
    expect(target.querySelector('[data-testid="template-readiness-alert"]')).toBeNull()
  })

  it('resets state on document.changed, discards stale responses, and refreshes cleanly for the new model', async () => {
    const { target, flush } = await mountBanner()

    // Model A is not prepared and user clicks "Continue anyway".
    const docAReq = sent('gisStandard.templateReadiness')[0]
    reply(docAReq, missingTemplateResponse('path:D:\\MODELS\\MODEL_A.RVT', true))
    await flush()

    const continueBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Continue anyway')
    )!
    continueBtn.click()
    await flush()
    expect(target.querySelector('[data-testid="template-readiness-acknowledged"]')).not.toBeNull()

    // Switch to Model B — stale banner and acknowledgement must clear immediately.
    emitEvent('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
    await flush()

    expect(target.querySelector('[data-testid="template-readiness-acknowledged"]')).toBeNull()
    expect(target.querySelector('[data-testid="template-readiness-loading"]')).not.toBeNull()

    const docBReq = sent('gisStandard.templateReadiness')[1]
    expect(docBReq).toBeDefined()

    // Switch quickly to Model C before Model B responds to verify stale response isolation.
    emitEvent('document.changed', { documentId: 'doc-c', documentTitle: 'ModelC.rvt' })
    await flush()

    const docCReq = sent('gisStandard.templateReadiness')[2]
    expect(docCReq).toBeDefined()

    // Model C replies Ready, then stale Model B reply arrives late as not_prepared.
    reply(docCReq, readyResponse('path:D:\\MODELS\\MODEL_C.RVT'))
    await flush()
    reply(docBReq, missingTemplateResponse('path:D:\\MODELS\\MODEL_B.RVT', true))
    await flush()

    expect(target.querySelector('[data-testid="template-readiness-ready"]')!.textContent).toContain(
      'Kanizu GIS template ready'
    )
    expect(target.querySelector('[data-testid="template-readiness-alert"]')).toBeNull()
  })

  it('surfaces backend documentKey mismatch error cleanly and refreshes readiness', async () => {
    const { target, flush } = await mountBanner()

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\MODEL_A.RVT', false))
    await flush()

    const prepareButton = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Prepare current model')
    )!
    prepareButton.click()
    await flush()

    replyError(
      sent('gisStandard.prepareTemplate')[0],
      'Another model is active now. Refresh readiness on that model before preparing it.'
    )
    await flush()

    const refreshReq = sent('gisStandard.templateReadiness')[1]
    expect(refreshReq).toBeDefined()
    reply(refreshReq, readyResponse('path:D:\\MODELS\\MODEL_B.RVT'))
    await flush()

    expect(target.textContent).toContain('Another model is active now.')
    expect(target.querySelector('[data-testid="template-readiness-ready"]')).not.toBeNull()
  })

  it('shows a stale-check refusal, reads readiness again, and the next Prepare carries the new stamp', async () => {
    const { target, flush } = await mountBanner()

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\A.RVT', false, 'stamp-a1'))
    await flush()
    const prepare = () =>
      Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) => b.textContent?.includes('Prepare current model'))!
    prepare().click()
    await flush()
    expect(sent('gisStandard.prepareTemplate')[0].payload).toEqual({ documentKey: 'path:D:\\MODELS\\A.RVT', reviewStamp: 'stamp-a1' })

    replyError(
      sent('gisStandard.prepareTemplate')[0],
      'The model changed after it was checked, or another model is active now. Nothing was changed. Press Check again, review the preview, then apply it again.',
      'GIS_STANDARD_REVIEW_STALE'
    )
    await flush()
    // The banner is a status read, not the Check page: it reads readiness again but never prepares by itself.
    expect(sent('gisStandard.templateReadiness')).toHaveLength(2)
    reply(sent('gisStandard.templateReadiness')[1], missingTemplateResponse('path:D:\\MODELS\\A.RVT', false, 'stamp-a2'))
    await flush()

    expect(target.textContent).toContain('Nothing was changed.')
    expect(sent('gisStandard.prepareTemplate')).toHaveLength(1)

    prepare().click()
    await flush()
    expect(sent('gisStandard.prepareTemplate')[1].payload).toEqual({ documentKey: 'path:D:\\MODELS\\A.RVT', reviewStamp: 'stamp-a2' })
  })

  it('after switching A to B and back to A, prepares with the stamp of the latest read, not the first', async () => {
    const { target, flush } = await mountBanner()

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\A.RVT', false, 'stamp-a1'))
    await flush()

    emitEvent('document.changed', { documentId: 'doc-b' })
    await flush()
    emitEvent('document.changed', { documentId: 'doc-a' })
    await flush()

    const reads = sent('gisStandard.templateReadiness')
    expect(reads).toHaveLength(3)
    // B's read answers late and is dropped; only A's latest read counts.
    reply(reads[1], missingTemplateResponse('path:D:\\MODELS\\B.RVT', false, 'stamp-b1'))
    reply(reads[2], missingTemplateResponse('path:D:\\MODELS\\A.RVT', false, 'stamp-a3'))
    await flush()

    Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) => b.textContent?.includes('Prepare current model'))!.click()
    await flush()

    expect(sent('gisStandard.prepareTemplate')).toHaveLength(1)
    expect(sent('gisStandard.prepareTemplate')[0].payload).toEqual({ documentKey: 'path:D:\\MODELS\\A.RVT', reviewStamp: 'stamp-a3' })
  })

  it('renders inside ImportRoute for Unit floors from GIS without blocking the file browse button', async () => {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: ImportRoute } = await import('../ImportRoute.svelte')

    const flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }

    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(ImportRoute, { target })
    cleanupInstance = () => unmount(instance)
    flushSync()

    Array.from(target.querySelectorAll('button')).find(b => b.textContent?.includes('Other tools'))!.click()
    await flush()
    // Select "Unit floors from GIS" in the secondary switcher.
    const unitFloorsBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Unit floors from GIS')
    )
    expect(unitFloorsBtn).toBeDefined()
    unitFloorsBtn!.click()
    await flush()

    // Reply to shell readiness.getStatus so ImportRoute leaves the checking state.
    const statusReq = sent('readiness.getStatus')[0]
    expect(statusReq).toBeDefined()
    reply(statusReq, {
      status: 'Ready',
      statusMessage: '',
      findings: [],
      exportReadiness: { status: 'ready', statusTitle: 'Ready', statusMessage: '', items: [] }
    })
    await flush()

    // TemplateReadinessBanner mounts and queries gisStandard.templateReadiness.
    const tplReq = sent('gisStandard.templateReadiness')[0]
    expect(tplReq).toBeDefined()
    reply(tplReq, missingTemplateResponse('path:D:\\MODELS\\UNPREPARED.RVT', true))
    await flush()

    expect(target.querySelector('[data-testid="template-readiness-alert"]')).not.toBeNull()
    // Browse button for selecting a GeoPackage remains enabled (not hard-locked).
    const browseBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Browse')
    )
    expect(browseBtn).toBeDefined()
    expect(browseBtn!.disabled).toBe(false)
  })

  it('does not invoke onprepared or follow-up templateReadiness when unmounted while prepareTemplate is in flight', async () => {
    const onprepared = vi.fn()
    const { target, flush } = await mountBanner(onprepared)

    reply(sent('gisStandard.templateReadiness')[0], missingTemplateResponse('path:D:\\MODELS\\A.RVT', false))
    await flush()

    const prepareButton = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Prepare current model')
    )!
    prepareButton.click()
    await flush()

    const prepReq = sent('gisStandard.prepareTemplate')[0]
    expect(prepReq).toBeDefined()

    // Unmount before prepareTemplate resolves.
    cleanupInstance?.()
    cleanupInstance = undefined
    flushSyncIfAvailable: {
      reply(prepReq, { log: ['Prepared'], skipped: [] })
      await new Promise((resolve) => setTimeout(resolve, 0))
      break flushSyncIfAvailable
    }

    expect(onprepared).not.toHaveBeenCalled()
    expect(sent('gisStandard.templateReadiness')).toHaveLength(1)
  })

  it('preserves UnitFloorsTool selections across refreshAfterPrepare and skips refresh while previewing', async () => {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: UnitFloorsTool } = await import('../unitfloors/UnitFloorsTool.svelte')

    const flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }

    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(UnitFloorsTool, {
      target,
      props: { onhome: () => {} }
    }) as { refreshAfterPrepare: () => void }
    cleanupInstance = () => unmount(instance)
    flushSync()

    // Browse and pick a .gpkg file.
    const browseBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Browse')
    )!
    browseBtn.click()
    await flush()
    reply(sent('dialog.openFile')[0], { paths: ['D:\\GIS\\station_units.gpkg'] })
    await flush()

    const inspectPayload = {
      tables: [
        { name: '1f_unit', columns: ['id', 'unit_code', 'category'], featureCount: 12, epsg: 6677 },
        { name: '2f_unit', columns: ['id', 'unit_code', 'category'], featureCount: 8, epsg: 6677 }
      ],
      levels: [
        { id: 10, name: '1F', elevationFeet: 0 },
        { id: 20, name: '2F', elevationFeet: 13.12 }
      ],
      defaultLevelId: 10,
      floorTypes: [{ id: 100, name: 'Existing Floor' }]
    }
    reply(sent('unitFloors.inspect')[0], inspectPayload)
    await flush()

    // User picks non-default table, level, key column, filter column/value, and fallback type.
    const tableSelect = target.querySelector<HTMLSelectElement>('#unit-floors-table')!
    const levelSelect = target.querySelector<HTMLSelectElement>('#unit-floors-level')!
    const keySelect = target.querySelector<HTMLSelectElement>('#unit-floors-key')!
    const fallbackSelect = target.querySelector<HTMLSelectElement>('#unit-floors-fallback')!
    const filterSelect = target.querySelector<HTMLSelectElement>('#unit-floors-filter')!
    const filterInput = target.querySelector<HTMLInputElement>('#unit-floors-filter-value')!

    tableSelect.value = '2f_unit'
    tableSelect.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()

    levelSelect.value = '10'
    levelSelect.dispatchEvent(new Event('change', { bubbles: true }))
    keySelect.value = 'unit_code'
    keySelect.dispatchEvent(new Event('change', { bubbles: true }))
    fallbackSelect.value = '100'
    fallbackSelect.dispatchEvent(new Event('change', { bubbles: true }))
    filterSelect.value = 'category'
    filterSelect.dispatchEvent(new Event('change', { bubbles: true }))
    await flush()
    filterInput.value = 'retail'
    filterInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()

    // Start a preview and verify refreshAfterPrepare() does NOT fire while previewing is in flight.
    const previewBtn = Array.from(target.querySelectorAll<HTMLButtonElement>('button')).find((b) =>
      b.textContent?.includes('Preview')
    )!
    previewBtn.click()
    await flush()
    expect(sent('unitFloors.preview')).toHaveLength(1)

    instance.refreshAfterPrepare()
    await flush()
    expect(sent('unitFloors.inspect')).toHaveLength(1)

    // Complete the preview, then trigger refreshAfterPrepare().
    reply(sent('unitFloors.preview')[0], {
      units: 8,
      matched: 8,
      noHost: 0,
      notPolygon: 0,
      duplicateKey: 0,
      hosts: [],
      unplaced: [],
      warnings: [],
      created: 0,
      deleted: 0,
      failed: 0,
      linkFile: ''
    })
    await flush()

    instance.refreshAfterPrepare()
    await flush()
    expect(sent('unitFloors.inspect')).toHaveLength(2)

    reply(sent('unitFloors.inspect')[1], {
      ...inspectPayload,
      floorTypes: [
        { id: 100, name: 'Existing Floor' },
        { id: 200, name: 'j ラチ内コンコース_床' }
      ]
    })
    await flush()

    // All user selections survive and newly added standard floor type is available.
    expect(target.querySelector<HTMLSelectElement>('#unit-floors-table')!.value).toBe('2f_unit')
    expect(target.querySelector<HTMLSelectElement>('#unit-floors-level')!.value).toBe('10')
    expect(target.querySelector<HTMLSelectElement>('#unit-floors-key')!.value).toBe('unit_code')
    expect(target.querySelector<HTMLSelectElement>('#unit-floors-fallback')!.value).toBe('100')
    expect(target.querySelector<HTMLSelectElement>('#unit-floors-filter')!.value).toBe('category')
    expect(target.querySelector<HTMLInputElement>('#unit-floors-filter-value')!.value).toBe('retail')
    expect(target.querySelector<HTMLSelectElement>('#unit-floors-fallback')!.textContent).toContain(
      'j ラチ内コンコース_床'
    )
  })
})
