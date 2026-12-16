import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'
import type { RpcEnvelope } from '../rpc'
import type {
  BootstrapSyncInspectResponse,
  BootstrapSyncRequest,
  BootstrapSyncRunResponse,
  JobStarted,
  PlateauCkanCatalogRequest,
  PlateauCkanDownloadCheckRequest,
  PlateauCkanDownloadCheckResponse,
  PlateauCkanDownloadRequest,
  PlateauCkanResourcesRequest,
  PlateauCkanResourcesResponse,
  PlateauGroundImportRequest,
  ProjectChangedEvent,
  ProjectSnapshotRequest,
  ProjectSnapshotResponse,
  RpcEvents,
  RpcMethods,
  WindowEmptyRequest,
  WindowResizeRequest
} from '../contracts.generated'

type MessageHandler = (event: MessageEvent) => void

let messageHandlers: MessageHandler[] = []
let postedMessages: unknown[] = []

function setupMockWebView(): void {
  const mockWebview = {
    addEventListener: vi.fn((event: string, handler: MessageHandler) => {
      if (event === 'message') {
        messageHandlers.push(handler)
      }
    }),
    postMessage: vi.fn((msg: unknown) => {
      postedMessages.push(msg)
    })
  }

  Object.defineProperty(window, 'chrome', {
    value: { webview: mockWebview },
    writable: true,
    configurable: true
  })
}

function simulateResponse(envelope: RpcEnvelope): void {
  const event = new MessageEvent('message', { data: envelope })
  messageHandlers.forEach(handler => handler(event))
}

/**
 * Transport tests use method names no contract registers, or partial payloads, so they call through the untyped
 * wire shape. Production code cannot: `request` and `on` accept only registered methods.
 */
type LooseRequest = (method: string, payload?: unknown) => Promise<any>
type LooseOn = (method: string, handler: (payload: any) => void) => () => void

describe('rpc bridge', () => {
  beforeEach(() => {
    messageHandlers = []
    postedMessages = []
    vi.resetModules()
    setupMockWebView()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('request sends envelope with correct structure', async () => {
    const { request } = await import('../rpc')

    const promise = (request as LooseRequest)('test.method', { foo: 'bar' })

    expect(postedMessages).toHaveLength(1)
    const sent = postedMessages[0] as RpcEnvelope
    expect(sent.kind).toBe('req')
    expect(sent.method).toBe('test.method')
    expect(sent.payload).toEqual({ foo: 'bar' })
    expect(sent.id).toBeDefined()

    simulateResponse({
      kind: 'res',
      id: sent.id,
      method: 'test.method',
      payload: { result: 'ok' }
    })

    const result = await promise
    expect(result).toEqual({ result: 'ok' })
  })

  it('request rejects with BridgeError on error response', async () => {
    const { request, BridgeError } = await import('../rpc')

    const promise = (request as LooseRequest)('test.error')

    const sent = postedMessages[0] as RpcEnvelope

    simulateResponse({
      kind: 'res',
      id: sent.id,
      method: 'test.error',
      error: { code: 'TEST_ERROR', message: 'something failed' }
    })

    await expect(promise).rejects.toThrow(BridgeError)
    await expect(promise).rejects.toThrow('something failed')
  })

  it('on registers event handler and receives events', async () => {
    const { on } = await import('../rpc')

    const handler = vi.fn()
    const onAny = on as LooseOn
    onAny('test.event', handler)

    simulateResponse({
      kind: 'evt',
      method: 'test.event',
      payload: { data: 42 }
    })

    expect(handler).toHaveBeenCalledWith({ data: 42 })
  })

  it('on returns unsubscribe function', async () => {
    const { on } = await import('../rpc')

    const handler = vi.fn()
    const unsubscribe = (on as LooseOn)('test.event', handler)

    unsubscribe()

    simulateResponse({
      kind: 'evt',
      method: 'test.event',
      payload: { data: 42 }
    })

    expect(handler).not.toHaveBeenCalled()
  })

  it('off removes event handler', async () => {
    const { on, off } = await import('../rpc')

    const handler = vi.fn()
    const onAny = on as LooseOn
    onAny('test.event', handler)
    off('test.event', handler)

    simulateResponse({
      kind: 'evt',
      method: 'test.event',
      payload: { data: 42 }
    })

    expect(handler).not.toHaveBeenCalled()
  })

  it('multiple requests resolve independently', async () => {
    const { request } = await import('../rpc')

    const promise1 = (request as LooseRequest)('method.a', { n: 1 })
    const promise2 = (request as LooseRequest)('method.b', { n: 2 })

    const sent1 = postedMessages[0] as RpcEnvelope
    const sent2 = postedMessages[1] as RpcEnvelope

    simulateResponse({
      kind: 'res',
      id: sent2.id,
      method: 'method.b',
      payload: 'result-b'
    })

    simulateResponse({
      kind: 'res',
      id: sent1.id,
      method: 'method.a',
      payload: 'result-a'
    })

    const [result1, result2] = await Promise.all([promise1, promise2])
    expect(result1).toBe('result-a')
    expect(result2).toBe('result-b')
  })

  it('ignores non-response messages for pending requests', async () => {
    const { request } = await import('../rpc')

    const promise = (request as LooseRequest)('test.method')
    const sent = postedMessages[0] as RpcEnvelope

    simulateResponse({
      kind: 'evt',
      method: 'unrelated.event',
      payload: null
    })

    simulateResponse({
      kind: 'res',
      id: sent.id,
      method: 'test.method',
      payload: 'done'
    })

    const result = await promise
    expect(result).toBe('done')
  })

  it('rejects with RPC_TIMEOUT when the host never responds', async () => {
    vi.useFakeTimers()
    try {
      const { request, BridgeError, DEFAULT_REQUEST_TIMEOUT_MS } = await import('../rpc')

      const promise = request('georeference.getCurrentState', {})
      const assertion = expect(promise).rejects.toMatchObject({
        name: 'BridgeError',
        code: 'RPC_TIMEOUT'
      })

      await vi.advanceTimersByTimeAsync(DEFAULT_REQUEST_TIMEOUT_MS + 10)
      await assertion
      await expect(promise).rejects.toBeInstanceOf(BridgeError)
    } finally {
      vi.useRealTimers()
    }
  })

  it('does not apply a client timeout to modal OS file/folder pickers or host-committed writes', async () => {
    vi.useFakeTimers()
    try {
      const { request, LONG_REQUEST_TIMEOUT_MS } = await import('../rpc')

      const exemptMethods = [
        'dialog.openFolder',
        'dialog.openFile',
        'dialog.saveFile',
        'gisParameters.write',
        'gisParameters.read',
        'gisDrift.inspect',
        'gisDrift.keep',
        'georeference.apply',
        'georeference.revert',
        'floorplan.run',
        'bootstrapSync.run',
        'unitFloors.create',
        'verticalImport.apply',
        'shellImport.apply'
      ]

      const pending = exemptMethods.map((method) => ({
        method,
        promise: (request as LooseRequest)(method, {})
      }))
      const sent = postedMessages.slice() as RpcEnvelope[]

      await vi.advanceTimersByTimeAsync(LONG_REQUEST_TIMEOUT_MS * 2)

      sent.forEach((envelope, idx) => {
        simulateResponse({
          kind: 'res',
          id: envelope.id,
          method: envelope.method,
          payload: { ok: idx }
        })
      })

      const results = await Promise.all(pending.map((item) => item.promise))
      expect(results).toEqual(exemptMethods.map((_, idx) => ({ ok: idx })))
    } finally {
      vi.useRealTimers()
    }
  })

  it.each([
    ['plateau.context.inspect', { documentId: 'project' }],
    ['plateau.ckanDownloadCheck', { inspectMeshes: true }]
  ] as const)('lets %s finish a slow inspection and times out a stalled one', async (method, payload) => {
    vi.useFakeTimers()
    try {
      const { request, LONG_REQUEST_TIMEOUT_MS } = await import('../rpc')
      const completed = (request as LooseRequest)(method, payload)
      const response = expect(completed).resolves.toEqual({ ok: true })
      const stalled = expect((request as LooseRequest)(method, payload)).rejects.toMatchObject({ code: 'RPC_TIMEOUT' })
      const sent = postedMessages[0] as RpcEnvelope

      await vi.advanceTimersByTimeAsync(90_000)
      simulateResponse({ kind: 'res', id: sent.id, method, payload: { ok: true } })
      await response
      await vi.advanceTimersByTimeAsync(LONG_REQUEST_TIMEOUT_MS)
      await stalled
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps the quick local ZIP presence check on the default timeout', async () => {
    vi.useFakeTimers()
    try {
      const { request, DEFAULT_REQUEST_TIMEOUT_MS } = await import('../rpc')
      const result = expect((request as LooseRequest)('plateau.ckanDownloadCheck', {})).rejects.toMatchObject({ code: 'RPC_TIMEOUT' })
      await vi.advanceTimersByTimeAsync(DEFAULT_REQUEST_TIMEOUT_MS + 10)
      await result
    } finally {
      vi.useRealTimers()
    }
  })

  it('still times out hung job-start RPCs at the default timeout', async () => {
    vi.useFakeTimers()
    try {
      const { request, DEFAULT_REQUEST_TIMEOUT_MS } = await import('../rpc')

      const promise = (request as LooseRequest)('plateau.onlineImport', {})
      const assertion = expect(promise).rejects.toMatchObject({
        name: 'BridgeError',
        code: 'RPC_TIMEOUT'
      })

      await vi.advanceTimersByTimeAsync(DEFAULT_REQUEST_TIMEOUT_MS + 10)
      await assertion
    } finally {
      vi.useRealTimers()
    }
  })

  it('typed RpcMethods cover window, plateau CKAN/ground, bootstrapSync and project snapshot contracts', async () => {
    const { request } = await import('../rpc')

    // Compile-time assertions on generated RpcMethods signatures (verified by tsc and svelte-check).
    type AssertEqual<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : never
    const _checks: [
      AssertEqual<RpcMethods['window.close'], { request: WindowEmptyRequest; response: void }>,
      AssertEqual<RpcMethods['window.minimize'], { request: WindowEmptyRequest; response: void }>,
      AssertEqual<RpcMethods['window.maximize'], { request: WindowEmptyRequest; response: void }>,
      AssertEqual<RpcMethods['window.resize'], { request: WindowResizeRequest; response: void }>,
      AssertEqual<RpcMethods['plateau.ckanCatalog'], { request: PlateauCkanCatalogRequest; response: JobStarted }>,
      AssertEqual<RpcMethods['plateau.ckanResources'], { request: PlateauCkanResourcesRequest; response: PlateauCkanResourcesResponse }>,
      AssertEqual<RpcMethods['plateau.ckanDownloadCheck'], { request: PlateauCkanDownloadCheckRequest; response: PlateauCkanDownloadCheckResponse }>,
      AssertEqual<RpcMethods['plateau.ckanDownload'], { request: PlateauCkanDownloadRequest; response: JobStarted }>,
      AssertEqual<RpcMethods['plateau.importGround'], { request: PlateauGroundImportRequest; response: JobStarted }>,
      AssertEqual<RpcMethods['bootstrapSync.inspect'], { request: BootstrapSyncRequest; response: BootstrapSyncInspectResponse }>,
      AssertEqual<RpcMethods['bootstrapSync.run'], { request: BootstrapSyncRequest; response: BootstrapSyncRunResponse }>,
      AssertEqual<BootstrapSyncInspectResponse['anchorRevision'], number | null | undefined>,
      AssertEqual<BootstrapSyncInspectResponse['stationNameJa'], string | null | undefined>,
      AssertEqual<BootstrapSyncRunResponse['failureReason'], string | null | undefined>,
      AssertEqual<RpcMethods['project.getSnapshot'], { request: ProjectSnapshotRequest; response: ProjectSnapshotResponse }>,
      AssertEqual<RpcEvents['project.changed'], ProjectChangedEvent>,
      AssertEqual<BootstrapSyncInspectResponse['planId'], string>,
      AssertEqual<'echo' extends keyof RpcMethods ? true : false, false>
    ] = [true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true]
    expect(_checks).toHaveLength(18)

    const p = request('window.resize', { direction: 'bottom-right' })
    const sent = postedMessages[0] as RpcEnvelope
    expect(sent.method).toBe('window.resize')
    expect(sent.payload).toEqual({ direction: 'bottom-right' })
    simulateResponse({ kind: 'res', id: sent.id, method: 'window.resize', payload: null })
    await expect(p).resolves.toBeNull()
  })
})
