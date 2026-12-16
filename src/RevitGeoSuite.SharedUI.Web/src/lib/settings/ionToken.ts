// The Cesium ion access token lives in the host, protected for the Windows user. The page only knows whether one
// is saved; it hands a new token over once and never reads it back or keeps it.
import { writable } from 'svelte/store'
import { BridgeError, request } from '$lib/bridge/rpc'

/** Where older builds kept the token in the page. Moved to the host once, then removed. */
export const LEGACY_TOKEN_KEY = 'import.osm.ionToken'
export const INVALID_TOKEN_CODE = 'ION_TOKEN_INVALID'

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
      // The host keeps a token the user saved since: the old one only fills an empty slot.
      const { hasToken } = await request('cesiumIon.token.set', { token: legacy, ifAbsent: true })
      // The page forgets its copy only once the host says a token is saved; otherwise it tries again next launch.
      if (hasToken) settle(hasToken)
      else ionToken.set({ known: true, hasToken })
      return
    } catch (error) {
      // Only a token the host refuses as malformed is dropped unsaved. Any other failure keeps it for the next launch.
      if (!(error instanceof BridgeError) || error.code !== INVALID_TOKEN_CODE) throw error
      storage()?.removeItem(LEGACY_TOKEN_KEY)
    }
  }
  ionToken.set({ known: true, hasToken: (await request('cesiumIon.token.get', {})).hasToken })
}

// Save and Remove wait for a move still under way, so it can never land after them.
export async function saveIonToken(token: string) {
  await loading
  settle((await request('cesiumIon.token.set', { token: token.trim(), ifAbsent: false })).hasToken)
}

export async function clearIonToken() {
  await loading
  settle((await request('cesiumIon.token.clear', {})).hasToken)
}

/** The host answered for the token, so a token an older build left in the page can never come back on a reload. */
function settle(hasToken: boolean) {
  storage()?.removeItem(LEGACY_TOKEN_KEY)
  ionToken.set({ known: true, hasToken })
}

function storage(): Storage | null {
  return typeof localStorage !== 'undefined' && typeof localStorage?.getItem === 'function' ? localStorage : null
}
