import { describe, expect, it } from 'vitest'
import { parseUiLocalizer } from '$lib/bridge/mock/strings'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'

// The Manage sources of the import page, as text.
const sources = import.meta.glob(['/src/routes/import/**/*.svelte', '/src/routes/import/**/*.ts', '!/src/**/__tests__/**'], {
  query: '?raw',
  import: 'default',
  eager: true
}) as Record<string, string>

// Translation keys of Manage, with the English fallback written beside each.
const USE = /\$t\(\s*'(Import\.Manage\.[A-Za-z0-9.]+)'\s*,\s*'((?:[^'\\]|\\.)*)'\s*\)/g
const KEY = /'(Import\.Manage\.[A-Za-z0-9.]+)'/g
const PLACEHOLDER = /\{\d+\}/g
const placeholders = (text: string) => (text.match(PLACEHOLDER) ?? []).sort()

describe('Manage PLATEAU context translations', () => {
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
  const registered = Object.keys(host.english).filter((key) => key.startsWith('Import.Manage.'))

  it('finds the drawer in the scan', () => {
    expect(Object.keys(sources).some((path) => path.endsWith('/routes/import/manage/ManageDrawer.svelte'))).toBe(true)
    expect(fallbacks.size).toBeGreaterThanOrEqual(30)
  })

  it('writes every key with its English fallback, so none is used bare', () => {
    expect([...mentioned].sort()).toEqual([...fallbacks.keys()].sort())
  })

  it('registers every key Manage uses in English and Japanese, and nothing it does not use', () => {
    expect(registered.sort()).toEqual([...fallbacks.keys()].sort())
    expect(Object.keys(host.japanese).filter((key) => key.startsWith('Import.Manage.')).sort()).toEqual(registered)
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

  it('translates every sentence into Japanese', () => {
    for (const key of fallbacks.keys()) {
      expect(host.japanese[key], key).not.toBe(host.english[key])
      expect(host.japanese[key], key).toMatch(/[぀-ヿ一-鿿]/)
    }
  })

  it('explains Undo and keeps missing-link guidance distinct from automatic refresh', () => {
    for (const strings of [host.english, host.japanese]) {
      expect(strings['Import.Manage.Undo']).toContain('Ctrl+Z')
      expect(strings['Import.Manage.Keep']).toContain('.dxf')
      expect(strings['Import.Manage.KeepRvt']).toContain('.rvt')
      expect(strings['Import.Manage.RestoreRvt']).toContain('_PLATEAU')
      expect(strings['Import.Manage.RestoreRvt']).not.toMatch(/refresh|更新されます/i)
      for (const warning of ['Import.Manage.UnloadWarn', 'Import.Manage.ReloadRvtWarn']) {
        expect(strings[warning]).toMatch(/cannot be undone|元に戻せず/)
        expect(strings[warning]).toMatch(/clears Revit's Undo history|元に戻す履歴が消去/)
      }
      expect(strings['Import.Manage.Restore']).toContain('_PLATEAU')
      expect(strings['Import.Manage.Restore']).not.toMatch(/refresh|更新されます/i)
    }
  })
})
