import { describe, expect, it } from 'vitest'
import { parseUiLocalizer } from '../../bridge/mock/strings'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

// Every source file of the app, as text. Tests, the generated contracts and the dev mock are not UI.
const sources = import.meta.glob(['/src/**/*.svelte', '/src/**/*.ts', '!/src/**/__tests__/**', '!/src/lib/bridge/**'], {
  query: '?raw',
  import: 'default',
  eager: true
}) as Record<string, string>

// Translation keys used by the Project and Kanizu Sync pages.
const PROJECT_KEY = /'((?:Project|Sync)\.[A-Za-z0-9.]+|Nav\.(?:Project|Sync|Group\.Project))'/g
const PLACEHOLDER = /\{\d+\}/g

/** key -> the English fallbacks written beside it in the code. */
function usedKeys(): Map<string, Set<string>> {
  const used = new Map<string, Set<string>>()
  const fallback = /'((?:Project|Sync)\.[A-Za-z0-9.]+|Nav\.(?:Project|Sync|Group\.Project))'\s*,\s*(?:(?:fallback|hint):\s*)?'((?:[^'\\]|\\.)*)'/g
  for (const text of Object.values(sources)) {
    for (const match of text.matchAll(PROJECT_KEY)) if (!used.has(match[1])) used.set(match[1], new Set())
    for (const match of text.matchAll(fallback)) used.get(match[1])!.add(match[2].replace(/\\'/g, "'"))
  }
  return used
}

describe('Project and Sync translations', () => {
  const host = parseUiLocalizer(uiLocalizerSource)
  const used = usedKeys()

  it('finds the new pages in the scan', () => {
    expect(Object.keys(sources).some((path) => path.endsWith('/routes/sync/ReceivePanel.svelte'))).toBe(true)
    expect(used.size).toBeGreaterThan(100)
  })

  it('registers English and Japanese in the host with matching placeholders', () => {
    for (const [key, fallbacks] of used) {
      expect(host.english[key], key).toBeTruthy()
      expect(host.japanese[key], key).toBeTruthy()
      const placeholders = (text: string) => (text.match(PLACEHOLDER) ?? []).sort()
      expect(placeholders(host.english[key]), key).toEqual(placeholders(host.japanese[key]))
      for (const fallback of fallbacks) {
        expect(placeholders(fallback), key).toEqual(placeholders(host.english[key]))
      }
    }
  })
})
