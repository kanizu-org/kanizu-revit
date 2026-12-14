import { describe, expect, it } from 'vitest'
import { parseUiLocalizer } from '../../bridge/mock/strings'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

// Every source file of the app, as text. Tests, the generated contracts and the dev mock are not UI.
const sources = import.meta.glob(['/src/**/*.svelte', '/src/**/*.ts', '!/src/**/__tests__/**', '!/src/lib/bridge/**'], {
  query: '?raw',
  import: 'default',
  eager: true
}) as Record<string, string>

// Translation keys of the PLATEAU Select step, with the English fallback written beside each.
const USE = /\$t\(\s*'(Import\.Selection\.[A-Za-z0-9.]+|Import\.Complete\.NoCount)'\s*,\s*'((?:[^'\\]|\\.)*)'\s*\)/g
const KEY = /'(Import\.Selection\.[A-Za-z0-9.]+|Import\.Complete\.NoCount)'/g
const PLACEHOLDER = /\{\d+\}/g
const placeholders = (text: string) => (text.match(PLACEHOLDER) ?? []).sort()

describe('PLATEAU selection translations', () => {
  const host = parseUiLocalizer(uiLocalizerSource)
  const fallbacks = new Map<string, Set<string>>()
  const mentioned = new Set<string>()
  for (const text of Object.values(sources)) {
    for (const match of text.matchAll(KEY)) mentioned.add(match[1])
    for (const match of text.matchAll(USE)) {
      if (!fallbacks.has(match[1])) fallbacks.set(match[1], new Set())
      fallbacks.get(match[1])!.add(match[2].replace(/\\'/g, "'"))
    }
  }
  const registered = Object.keys(host.english).filter((key) => key.startsWith('Import.Selection.') || key === 'Import.Complete.NoCount')

  it('finds the step in the scan', () => {
    expect(Object.keys(sources).some((path) => path.endsWith('/routes/import/steps/AreaControl.svelte'))).toBe(true)
    expect(fallbacks.size).toBeGreaterThanOrEqual(45)
  })

  it('writes every key with its English fallback, so none is used bare', () => {
    expect([...mentioned].sort()).toEqual([...fallbacks.keys()].sort())
  })

  it('registers every key the step uses in English and Japanese, and nothing it does not use', () => {
    expect(registered.sort()).toEqual([...fallbacks.keys()].sort())
    for (const key of fallbacks.keys()) {
      expect(host.english[key], key).toBeTruthy()
      expect(host.japanese[key], key).toBeTruthy()
    }
  })

  it('shows the same English in Revit as the fallback in the code', () => {
    for (const [key, texts] of fallbacks) expect([...texts], key).toEqual([host.english[key]])
  })

  it('keeps the placeholders of each sentence the same in both languages', () => {
    for (const key of fallbacks.keys()) expect(placeholders(host.japanese[key]), key).toEqual(placeholders(host.english[key]))
  })

  it('translates every sentence: no Japanese entry repeats its English, bar a number with a unit', () => {
    for (const key of fallbacks.keys()) expect(host.japanese[key], key).not.toBe(host.english[key])
    for (const key of fallbacks.keys()) expect(host.japanese[key], key).toMatch(/[぀-ヿ一-鿿]/)
  })
})
