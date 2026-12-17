import { get, writable } from 'svelte/store'
import { on } from '$lib/bridge/rpc'
import { parsePartition, type Stamp, type Partition } from './partitions'
import { applyPreset, onlyFeature, type Options, type Preset, type SourceMode } from './presets'
import type { PlateauOnlineArea } from '$lib/bridge/contracts.generated'

export interface ContextDraft {
  documentId: string | null
  sourceMode: SourceMode | null
  step: 'source' | 'preflight' | 'select' | 'data' | 'review' | 'import'
  preset: Preset | null
  options: Options
  radiusMeters: number
  folderPath: string
  selectedTiles: Set<string>
  tiles: any[]
  municipalities: Set<string>
  areas: PlateauOnlineArea[]
  dracoAvailable: boolean
  dracoMessage: string
  refresh?: { partition: string; parsed: Partition }
}

export function newDraft(documentId: string | null, sourceMode: SourceMode | null = null): ContextDraft {
  return { documentId, sourceMode, step: sourceMode ? 'preflight' : 'source', preset: 'station',
    options: applyPreset('station', sourceMode ?? 'local'), radiusMeters: 250,
    folderPath: '', selectedTiles: new Set(), tiles: [], municipalities: new Set(), areas: [],
    dracoAvailable: false, dracoMessage: '' }
}

export const contextDraft = writable(newDraft(null))
on('document.changed', evt => {
  const id = evt?.documentId || null
  if (id !== get(contextDraft).documentId) contextDraft.set(newDraft(id))
})

export function seedRefreshFromManage(documentId: string, entry: Stamp) {
  const parsed = parsePartition(entry)
  if (!parsed) return null
  const source = parsed.kind === 'online' || parsed.kind === 'ground' ? 'online' : 'local'
  const draft = newDraft(documentId, source)
  draft.refresh = { partition: entry.partition, parsed }
  draft.preset = null
  draft.options.solids = parsed.kind === 'clay'
  draft.options.dxf = parsed.kind === 'local' || parsed.kind === 'online'
  draft.options.ground = parsed.kind === 'ground'
  if (parsed.kind === 'clay') draft.options.unchecked = onlyFeature(parsed.feature)
  if (parsed.kind === 'online') draft.municipalities.add(parsed.areaCode)
  if (parsed.kind !== 'ground') draft.selectedTiles.add(parsed.meshId)
  contextDraft.set(draft)
  return draft
}
