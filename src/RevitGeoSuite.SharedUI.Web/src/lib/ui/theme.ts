import { writable } from 'svelte/store'
import { on, request } from '$lib/bridge/rpc'
import type { RevitTheme } from '$lib/bridge/contracts.generated'

/** Settings › Appearance: follow Revit's own light or dark UI theme, or pin one. */
export type Theme = 'revit' | 'light' | 'dark'
type Resolved = 'light' | 'dark'

const STORAGE_KEY = 'theme'
const THEMES: readonly Theme[] = ['revit', 'light', 'dark']

/** The stored choice. Older builds stored 'system' (the Windows app theme); that becomes Match Revit. */
function readStoredTheme(): Theme {
  try {
    const stored = localStorage.getItem(STORAGE_KEY)
    return THEMES.includes(stored as Theme) ? (stored as Theme) : 'revit'
  } catch {
    return 'revit'
  }
}

function writeStoredTheme(theme: Theme): void {
  try {
    localStorage.setItem(STORAGE_KEY, theme)
  } catch {
    // Storage may be unavailable in restricted environments; the choice then lasts for this window.
  }
}

// Light until Revit answers, and whenever it cannot say (Revit before 2024, or no host).
let revitTheme: Resolved = 'light'
let current: Theme = readStoredTheme()

function applyTheme(): void {
  if (typeof document === 'undefined') return
  const resolved = current === 'revit' ? revitTheme : current
  document.documentElement.classList.toggle('dark', resolved === 'dark')
}

function takeRevitTheme(answer: RevitTheme | null | undefined): void {
  revitTheme = answer?.theme === 'dark' ? 'dark' : 'light'
  applyTheme()
}

/** Asks Revit for its UI theme again. A failed or missing answer counts as light. */
export async function refreshRevitTheme(): Promise<void> {
  try {
    takeRevitTheme(await request('revitTheme.get', {}))
  } catch {
    takeRevitTheme(null)
  }
}

function createThemeStore() {
  const { subscribe, set } = writable<Theme>(current)
  return {
    subscribe,
    set: (theme: Theme) => {
      current = theme
      writeStoredTheme(theme)
      set(theme)
      applyTheme()
    }
  }
}

export const theme = createThemeStore()

if (typeof window !== 'undefined') {
  applyTheme()
  void refreshRevitTheme()
  // Revit tells the shell when its theme changes; Revit set to follow Windows changes with Windows too.
  on('revitTheme.changed', takeRevitTheme)
  window.matchMedia?.('(prefers-color-scheme: dark)')?.addEventListener?.('change', () => void refreshRevitTheme())
}
