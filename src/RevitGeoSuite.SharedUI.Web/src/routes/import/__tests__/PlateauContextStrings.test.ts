import { describe, expect, it } from 'vitest'
import { parseUiLocalizer } from '$lib/bridge/mock/strings'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

// The import page's sources, as text.
const sources = import.meta.glob(['/src/routes/import/**/*.svelte', '/src/routes/import/**/*.ts', '!/src/**/__tests__/**'], {
  query: '?raw',
  import: 'default',
  eager: true
}) as Record<string, string>

// Translation keys of the Context preflight, with the English fallback written beside each.
const USE = /\$t\(\s*'(Import\.Context\.[A-Za-z0-9.]+)'\s*,\s*'((?:[^'\\]|\\.)*)'\s*\)/g
const KEY = /'(Import\.Context\.[A-Za-z0-9.]+)'/g
const PLACEHOLDER = /\{\d+\}/g
const placeholders = (text: string) => (text.match(PLACEHOLDER) ?? []).sort()

describe('PLATEAU Context preflight translations', () => {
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
  const registered = Object.keys(host.english).filter((key) => key.startsWith('Import.Context.'))

  it('finds the keys in the scan', () => {
    expect(fallbacks.size).toBeGreaterThanOrEqual(20)
  })

  it('writes every key with its English fallback, so none is used bare', () => {
    expect([...mentioned].sort()).toEqual([...fallbacks.keys()].sort())
  })

  it('registers every key in English and Japanese, and nothing it does not use', () => {
    expect(registered.sort()).toEqual([...fallbacks.keys()].sort())
    expect(Object.keys(host.japanese).filter((key) => key.startsWith('Import.Context.')).sort()).toEqual(registered)
  })

  it('shows the same English in Revit as the fallback in the code', () => {
    for (const [key, texts] of fallbacks) expect([...texts], key).toEqual([host.english[key]])
  })

  it('keeps the placeholders of each sentence the same in both languages', () => {
    for (const key of fallbacks.keys()) expect(placeholders(host.japanese[key]), key).toEqual(placeholders(host.english[key]))
  })

  it('translates every sentence into Japanese', () => {
    for (const key of fallbacks.keys()) {
      expect(host.japanese[key], key).not.toBe(host.english[key])
      expect(host.japanese[key], key).toMatch(/[぀-ヿ一-鿿]/)
    }
  })
})
