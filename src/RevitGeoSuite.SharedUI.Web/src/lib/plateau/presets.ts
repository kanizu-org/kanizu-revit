import { importedMeshes, type Stamp } from './partitions'
import { FEATURE_TYPES, OPT_IN_FEATURE_TYPES, type FeatureType, type SolidGeometry } from './selection'

export type SourceMode = 'local' | 'online'
export type Category = 'buildings' | 'roads' | 'landuse'
export type Output = 'solids' | 'dxf' | 'ground'
export const presets = ['station', 'plan', 'detailed', 'underground'] as const
export type Preset = typeof presets[number]
export interface Options {
  solids: boolean
  dxf: boolean
  ground: boolean
  geometry: SolidGeometry
  unchecked: Set<FeatureType>
  categories: Set<Category>
  terrain: 'local' | 'gsi' | 'online'
  spacing: number
  radius: number
  geoid: number | null
}

export function onlyFeature(feature: FeatureType) {
  const optIn: readonly FeatureType[] = OPT_IN_FEATURE_TYPES
  return new Set(FEATURE_TYPES.filter(code => optIn.includes(code) === (code === feature)))
}

export function applyPreset(id: Preset, source: SourceMode, hasDem = false, radius = 250): Options {
  const detailed = id === 'detailed'
  return {
    solids: detailed || id === 'station', dxf: true, ground: detailed,
    geometry: detailed ? 'DetailedDirectShape' : 'LightweightExtrusion',
    unchecked: onlyFeature('Building'),
    categories: new Set(id === 'underground' ? ['buildings', 'roads'] : ['buildings', 'roads', 'landuse']),
    terrain: source === 'local' && hasDem ? 'local' : 'gsi',
    radius: id === 'station' ? 250 : radius, spacing: 10, geoid: null
  }
}

export function partialDxf(options: Options, source: SourceMode) {
  return source === 'online' && options.dxf && options.categories.size > 0 && options.categories.size < 3
}

export function computeContextOverlap(selected: string[], inventory: { entries: (Stamp & { status: string; isProtected: boolean })[]; legacyCount: number }) {
  const imported = importedMeshes(inventory.entries)
  return {
    newMeshes: selected.filter(id => !imported.has(id)),
    overlaps: selected.filter(id => imported.has(id)),
    protectedEntries: inventory.entries.filter(e => e.isProtected || e.status !== 'original').length,
    legacyCount: inventory.legacyCount
  }
}

// Advisory only: listed bytes and mesh count are not Revit element or time estimates.
export function budgetRemedies(count: number, bytes: number, options: Options) {
  if (count <= 16 && bytes <= 256 * 1024 * 1024) return []
  const remedies = []
  if (count > 1) remedies.push('area')
  if (options.solids) remedies.push('plan')
  return remedies
}
