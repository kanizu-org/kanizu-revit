// A WebView2 stand-in for component tests: it records what the page posts and lets the test answer
// each request when it chooses, so late and out-of-order replies can be reproduced. Synthetic data only.
import { vi } from 'vitest'
import type { RpcEnvelope } from '$lib/bridge/rpc'
import { parseUiLocalizer, type MockLanguage } from '$lib/bridge/mock/strings'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

const hostTables = parseUiLocalizer(uiLocalizerSource)

/** What localization.getAll answers in Revit: the host's own table for the language. */
export function hostStrings(language: MockLanguage) {
  return { language, strings: hostTables[language] }
}

type MessageHandler = (event: MessageEvent) => void

export function installWebView() {
  const handlers: MessageHandler[] = []
  const posted: RpcEnvelope[] = []

  // jsdom lacks matchMedia; the shell layout store reads it.
  window.matchMedia = ((query: string) => ({
    matches: false,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {}
  })) as unknown as typeof window.matchMedia

  Object.defineProperty(window, 'chrome', {
    value: {
      webview: {
        addEventListener: vi.fn((event: string, handler: MessageHandler) => {
          if (event === 'message') handlers.push(handler)
        }),
        postMessage: vi.fn((message: RpcEnvelope) => {
          posted.push(message)
        })
      }
    },
    writable: true,
    configurable: true
  })

  const answered = new Set<RpcEnvelope>()
  const deliver = (envelope: RpcEnvelope) => handlers.forEach((handler) => handler(new MessageEvent('message', { data: envelope })))

  return {
    posted,
    /** Every request posted for `method`, oldest first. */
    sent: (method: string) => posted.filter((message) => message.method === method),
    /** The oldest request for `method` the test has not answered yet. */
    next(method: string): RpcEnvelope {
      const request = posted.find((message) => message.method === method && !answered.has(message))
      if (!request) throw new Error(`no unanswered ${method}; posted: ${posted.map((message) => message.method).join(', ')}`)
      return request
    },
    reply(request: RpcEnvelope, payload: unknown) {
      answered.add(request)
      deliver({ kind: 'res', id: request.id, method: request.method, payload })
    },
    fail(request: RpcEnvelope, code: string, message: string) {
      answered.add(request)
      deliver({ kind: 'res', id: request.id, method: request.method, error: { code, message } })
    },
    event(method: string, payload: unknown) {
      deliver({ kind: 'evt', method, payload })
    }
  }
}

export type WebView = ReturnType<typeof installWebView>

/** The methods that change a model or write files. A page that only shows state posts none of them. */
export const MUTATING = [
  'newProject.generateStarterKit',
  'newProject.run',
  'bootstrapSync.run',
  'bootstrapSync.create.run',
  'station.send.run',
  'gisDrift.apply',
  'gisDrift.keep',
  'gisDrift.applyShapes',
  'gisStandard.setup',
  'gisStandard.prepareTemplate',
  'georeference.apply',
  'project.confirmHeightDatum'
]

export function activeProject(documentId = 'doc-a', revision = 7, overrides: Record<string, unknown> = {}) {
  return {
    state: 'active',
    documentId,
    revision,
    title: 'Station.rvt',
    modelId: 'model-a',
    station: { id: 'st-1', name: 'Shin-Example' },
    crsEpsg: 6677,
    verticalDatumEpsg: 6695,
    templateStatus: 'current',
    lastOutcome: null,
    ...overrides
  }
}
