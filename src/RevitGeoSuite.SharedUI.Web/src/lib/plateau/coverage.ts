// What a local folder scan read from file and folder names about the selected tiles: which PLATEAU themes have
// files for them. A theme here means a file is there, never how many objects it holds. Pure, no bridge.
import { OPT_IN_FEATURE_TYPES, type FeatureType } from './selection'

/** The themes the local import reads, in the order the review lists them. Other themes follow alphabetically. */
export const THEME_ORDER = ['bldg', 'tran', 'brid', 'veg', 'luse', 'dem', 'rwy', 'wtr', 'squr', 'frn'] as const

export interface ThemeCount {
  theme: string
  /** Selected tiles with at least one file of this theme, their own or a coarser one that covers them. */
  tiles: number
}

export interface ThemeCoverage {
  /** Selected tiles the scan named themes for. Zero when the scan named none, as an older host does. */
  known: number
  /** Selected tiles with a file whose name tells no theme, so their list may be short. */
  unthemed: number
  themes: ThemeCount[]
}

interface ScannedTile {
  id: string
  themes?: unknown
  unthemedFiles?: unknown
}

export function themeCoverage(tiles: readonly ScannedTile[], selected: ReadonlySet<string>): ThemeCoverage {
  const counts = new Map<string, number>()
  let known = 0
  let unthemed = 0
  for (const tile of tiles) {
    if (!selected.has(tile.id) || !Array.isArray(tile.themes)) continue
    known++
    if (tile.unthemedFiles === true) unthemed++
    for (const theme of new Set(tile.themes.filter((value): value is string => typeof value === 'string' && value !== ''))) {
      counts.set(theme, (counts.get(theme) ?? 0) + 1)
    }
  }
  const rank = (theme: string) => {
    const index = (THEME_ORDER as readonly string[]).indexOf(theme)
    return index < 0 ? THEME_ORDER.length : index
  }
  const themes = [...counts]
    .map(([theme, count]) => ({ theme, tiles: count }))
    .sort((a, b) => rank(a.theme) - rank(b.theme) || (a.theme < b.theme ? -1 : a.theme > b.theme ? 1 : 0))
  return { known, unthemed, themes }
}

// The themes whose files the host scans for each category (PlateauFolderScanService.BuildAllowedThemes). Choosing
// any of the first six reads the files of all six, because their files can hold each other's features.
const LEGACY_THEMES = ['bldg', 'brid', 'tran', 'veg', 'luse']
const OPT_IN_THEMES: Record<(typeof OPT_IN_FEATURE_TYPES)[number], string[]> = {
  Railway: ['rwy', 'tran'],
  WaterBody: ['wtr'],
  Square: ['squr', 'tran'],
  CityFurniture: ['frn']
}

/** The themes a local import reads for these categories; null for the request of before, which reads the first six. */
export function themesRead(output: 'solids' | 'dxf' | 'ground', featureTypes: readonly FeatureType[] | null): string[] {
  if (output === 'ground') return ['dem']
  const chosen = featureTypes ?? []
  const read = new Set<string>()
  if (featureTypes === null || chosen.some((type) => !(type in OPT_IN_THEMES))) LEGACY_THEMES.forEach((theme) => read.add(theme))
  for (const type of chosen) OPT_IN_THEMES[type as keyof typeof OPT_IN_THEMES]?.forEach((theme) => read.add(theme))
  return [...read]
}

/**
 * True only when the names prove it: every selected tile was named, none has a file the names leave open, and no
 * selected tile has a file of any theme the import reads.
 */
export function provenEmpty(coverage: ThemeCoverage, selectedCount: number, read: readonly string[]): boolean {
  return (
    selectedCount > 0 &&
    read.length > 0 &&
    coverage.known === selectedCount &&
    coverage.unthemed === 0 &&
    !coverage.themes.some((count) => read.includes(count.theme))
  )
}
