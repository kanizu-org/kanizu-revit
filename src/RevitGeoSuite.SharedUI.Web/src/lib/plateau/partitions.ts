import { FEATURE_TYPES, type FeatureType } from './selection'

export type Stamp = { contextId: string; layer: string; partition: string }
export type Partition =
  | { kind: 'clay'; meshId: string; feature: FeatureType }
  | { kind: 'local'; meshId: string }
  | { kind: 'online'; meshId: string; areaCode: string }
  | { kind: 'ground' }

// View ids are redacted to eight hex digits by the host inventory reader.
export function parsePartition({ contextId, layer, partition }: Stamp): Partition | null {
  if (contextId === 'terrain' && layer === 'ground' && partition === 'project') return { kind: 'ground' }
  if (contextId === 'local' && layer !== 'dxf') {
    const feature = FEATURE_TYPES.find(code => code[0].toLowerCase() + code.slice(1) === layer)
    const cell = /^(\d{6}(?:\d{2})?)\/200m\/(0|-?[1-9]\d*)_(0|-?[1-9]\d*)$/.exec(partition)
    return feature && cell && cell.slice(2).every(n => Number.isSafeInteger(Number(n)))
      ? { kind: 'clay', meshId: cell[1], feature } : null
  }
  if (layer !== 'dxf') return null
  if (contextId === 'local') {
    const tile = /^grid:(\d{6}(?:\d{2})?)\|(?:shared|view:[a-fA-F\d]{8})$/.exec(partition)
    if (tile) return { kind: 'local', meshId: tile[1] }
  }
  if (contextId === 'online') {
    const grid = /^grid:(\d{6}(?:\d{2})?)-(\d{5})\|shared$/.exec(partition)
    if (grid) return { kind: 'online', meshId: grid[1], areaCode: grid[2] }
  }
  return null
}

export function importedMeshes(entries: Stamp[]) {
  const ids = new Set<string>()
  for (const entry of entries) {
    const part = parsePartition(entry)
    if (part && part.kind !== 'ground') ids.add(part.meshId)
  }
  return ids
}
