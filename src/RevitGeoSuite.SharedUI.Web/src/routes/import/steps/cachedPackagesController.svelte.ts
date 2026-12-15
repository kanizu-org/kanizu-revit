// Asking the host which CityGML folders the Kanizu desktop cache holds. It asks only when told to,
// and a reply that was asked for before the list was cleared is dropped.
import { request } from '$lib/bridge/rpc'
import { parseCachedPackages, type CachedPackage } from './cachedPackages'

export type CacheLookup =
  | { status: 'idle' }
  | { status: 'checking' }
  | { status: 'failed'; reason: 'invalid' | 'error'; message?: string }
  | { status: 'ready'; packages: CachedPackage[]; incomplete: boolean }

export function createCachedPackagesController() {
  let lookup = $state<CacheLookup>({ status: 'idle' })
  // Raised by every clear and every new look. A reply to an older number is dropped.
  let generation = 0

  /** Forgets the list and stops waiting for one. */
  function clear() {
    generation++
    lookup = { status: 'idle' }
  }

  /** Lists the cached folders. It reads the cache only: no download, scan or import. */
  async function check() {
    if (lookup.status === 'checking') return
    const run = ++generation
    lookup = { status: 'checking' }

    let reply: unknown
    try {
      // The host method is newer than the generated contract, so the reply is read as unknown.
      reply = await request<unknown>('plateau.cachedPackages', {})
    } catch (err) {
      if (run === generation) lookup = { status: 'failed', reason: 'error', message: err instanceof Error ? err.message : '' }
      return
    }
    if (run !== generation) return

    const listing = parseCachedPackages(reply)
    lookup = listing.ok
      ? { status: 'ready', packages: listing.packages, incomplete: listing.incomplete }
      : { status: 'failed', reason: 'invalid' }
  }

  return {
    get lookup() { return lookup },
    clear,
    check
  }
}

export type CachedPackagesController = ReturnType<typeof createCachedPackagesController>
