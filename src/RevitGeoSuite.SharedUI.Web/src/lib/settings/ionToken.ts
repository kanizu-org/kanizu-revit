// The Cesium ion access token lives in the host, protected for the Windows user. The page only knows whether one
// is saved; it hands a new token over once and never reads it back or keeps it.
import { writable } from 'svelte/store'
import { BridgeError, request } from '$lib/bridge/rpc'

/** Where older builds kept the token in the page. Moved to the host once, then removed. */
export const LEGACY_TOKEN_KEY = 'import.osm.ionToken'
export const INVALID_TOKEN_CODE = 'ION_TOKEN_INVALID'

/** The host could not be reached, so a token left in the page stays for the next try. */
const UNREACHED = new Set(['BRIDGE_UNAVAILABLE', 'RPC_TIMEOUT', 'POST_FAILED'])

export const ionToken = writable<{ known: boolean; hasToken: boolean }>({ known: false, hasToken: false })

let loading: Promise<void> | null = null

/** Asks the host once per page whether a token is saved. A token an older build left in the page moves first. */
export function loadIonToken(): Promise<void> {
  loading ??= load().catch(() => {
    loading = null
  })
  return loading
}

async function load() {
  const legacy = storage()?.getItem(LEGACY_TOKEN_KEY)?.trim()
  if (legacy) {
    try {
      ionToken.set({ known: true, hasToken: (await request('cesiumIon.token.set', { token: legacy })).hasToken })
      storage()?.removeItem(LEGACY_TOKEN_KEY)
      return
    } catch (error) {
      if (!(error instanceof BridgeError) || UNREACHED.has(error.code)) throw error
      // The host refused it: it is no token worth keeping in the page.
      storage()?.removeItem(LEGACY_TOKEN_KEY)
    }
  }
  ionToken.set({ known: true, hasToken: (await request('cesiumIon.token.get', {})).hasToken })
}

export async function saveIonToken(token: string) {
  ionToken.set({ known: true, hasToken: (await request('cesiumIon.token.set', { token: token.trim() })).hasToken })
}

export async function clearIonToken() {
  ionToken.set({ known: true, hasToken: (await request('cesiumIon.token.clear', {})).hasToken })
}

function storage(): Storage | null {
  return typeof localStorage !== 'undefined' && typeof localStorage?.getItem === 'function' ? localStorage : null
}
