// A bridge whose replies the test releases one by one, to reproduce late and out-of-order responses.

export type Pending = { method: string; payload: any; resolve: (v: unknown) => void; reject: (e: unknown) => void }

export function createFakeBridge() {
  const pending: Pending[] = []
  const handlers = new Map<string, Set<(p: any) => void>>()

  return {
    pending,
    request: (method: string, payload?: unknown) =>
      new Promise((resolve, reject) => {
        pending.push({ method, payload, resolve, reject })
      }),
    on: (method: string, handler: (p: any) => void) => {
      if (!handlers.has(method)) handlers.set(method, new Set())
      handlers.get(method)!.add(handler)
      return () => handlers.get(method)?.delete(handler)
    },
    emit(method: string, payload: unknown) {
      handlers.get(method)?.forEach((h) => h(payload))
    },
    /** The oldest unanswered request for `method`, removed from the queue. */
    take(method: string): Pending {
      const i = pending.findIndex((p) => p.method === method)
      if (i < 0) throw new Error(`no pending ${method}; have ${pending.map((p) => p.method).join(', ')}`)
      return pending.splice(i, 1)[0]
    },
    sent(method: string): number {
      return pending.filter((p) => p.method === method).length
    }
  }
}

export async function settle(): Promise<void> {
  for (let i = 0; i < 5; i++) await Promise.resolve()
}

export function snapshot(documentId: string | null, revision: number, title = 'Station.rvt') {
  return documentId
    ? { state: 'active', documentId, revision, title, crsEpsg: 6677 }
    : { state: 'none', revision }
}
