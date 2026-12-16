import { writable } from 'svelte/store'

/**
 * Settings › Appearance text size. Each value is a `:root[data-scale]` preset in Kanizu's tokens.css,
 * which sets --ui-scale for the type scale (styles/tokens.generated.css).
 */
export const TEXT_SCALES = ['90', '100', '115'] as const
export type TextScale = (typeof TEXT_SCALES)[number]

const STORAGE_KEY = 'textScale'

function readStoredScale(): TextScale {
  try {
    const stored = localStorage.getItem(STORAGE_KEY)
    return TEXT_SCALES.includes(stored as TextScale) ? (stored as TextScale) : '100'
  } catch {
    return '100'
  }
}

function applyScale(scale: TextScale): void {
  if (typeof document !== 'undefined') document.documentElement.dataset.scale = scale
}

function createTextScaleStore() {
  const initial = readStoredScale()
  const { subscribe, set } = writable<TextScale>(initial)
  applyScale(initial)
  return {
    subscribe,
    set: (scale: TextScale) => {
      try {
        localStorage.setItem(STORAGE_KEY, scale)
      } catch {
        // Storage may be unavailable in restricted environments; the choice then lasts for this window.
      }
      set(scale)
      applyScale(scale)
    }
  }
}

export const textScale = createTextScaleStore()
