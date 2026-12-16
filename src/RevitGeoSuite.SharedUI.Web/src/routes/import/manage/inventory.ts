// The PLATEAU context inventory of the open project, as plateau.context.inspect reports it, and the
// answer of plateau.context.select. Both replies are read here once, at the bridge: a reply that is
// malformed is refused whole, and a reply for another project or revision is stale. Nothing is guessed.
import { BridgeError } from '$lib/bridge/rpc'

/** The project and host revision a request was made for. Every reply must answer for the same pair. */
export interface ContextIdentity {
  documentId: string
  revision: number
}

export type KnownStatus = 'original' | 'copy' | 'ambiguous' | 'unreadable'

export interface ContextEntry {
  /** Opaque to the page: only ever sent back to Revit. */
  entryId: string
  /** Display text from the document. Empty when Revit does not know it. */
  contextId: string
  layer: string
  partition: string
  count: number
  /** One of KnownStatus, or whatever else Revit sent, shown as it is. */
  status: string
  representation: string
  linkStatus: string | null
  lod: string | null
  isProtected: boolean
  protectionReasons: string[]
  supportedActions: string[]
}

export interface ContextInventory extends ContextIdentity {
  entries: ContextEntry[]
  /** Older PLATEAU elements with no current context stamp. Counted only: their ownership is not verified. */
  legacyCount: number
}

export interface ContextGroup {
  key: string
  contextId: string
  layer: string
  entries: ContextEntry[]
}

const KNOWN: readonly string[] = ['original', 'copy', 'ambiguous', 'unreadable']

export function knownStatus(status: string): KnownStatus | null {
  return KNOWN.includes(status) ? (status as KnownStatus) : null
}

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value)
const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isInteger(value) && value >= 0

/** Whether a reply answers for the project and revision that were asked about. */
function answersFor(reply: Record<string, unknown>, asked: ContextIdentity): boolean {
  return reply.documentId === asked.documentId && reply.revision === asked.revision
}

function readEntry(value: unknown): ContextEntry | null {
  if (!isRecord(value)) return null
  const { entryId, contextId, layer, partition, count, status } = value
  if (typeof entryId !== 'string' || entryId === '') return null
  if (typeof contextId !== 'string' || typeof layer !== 'string' || typeof partition !== 'string' || typeof status !== 'string') return null
  if (!isCount(count)) return null
  const { representation, linkStatus, lod, isProtected, protectionReasons, supportedActions } = value
  const strings = (v: unknown): v is string[] => Array.isArray(v) && v.every(item => typeof item === 'string')
  // Older hosts are selection-only. A partial capability record must never enable a write.
  if (representation === undefined && supportedActions === undefined) {
    return { entryId, contextId, layer, partition, count, status, representation: 'unknown', linkStatus: null, lod: null,
      isProtected: false, protectionReasons: [], supportedActions: ['select'] }
  }
  if (typeof representation !== 'string' || typeof isProtected !== 'boolean' || !strings(protectionReasons) || !strings(supportedActions)
    || (linkStatus != null && typeof linkStatus !== 'string') || (lod != null && typeof lod !== 'string')) return null
  return { entryId, contextId, layer, partition, count, status, representation, linkStatus: linkStatus ?? null, lod: lod ?? null,
    isProtected, protectionReasons, supportedActions }
}

/** The inventory in a reply, `stale` when it answers for another project or revision, null when unusable. */
export function readInventory(reply: unknown, asked: ContextIdentity): ContextInventory | 'stale' | null {
  if (!isRecord(reply) || typeof reply.documentId !== 'string' || typeof reply.revision !== 'number') return null
  if (!answersFor(reply, asked)) return 'stale'
  if (!Array.isArray(reply.entries) || !isCount(reply.legacyCount)) return null
  const entries: ContextEntry[] = []
  const seen = new Set<string>()
  for (const value of reply.entries) {
    const entry = readEntry(value)
    if (!entry || seen.has(entry.entryId)) return null
    seen.add(entry.entryId)
    entries.push(entry)
  }
  return { documentId: asked.documentId, revision: asked.revision, entries, legacyCount: reply.legacyCount }
}

/** How many elements Revit selected, `stale` for another project or revision, null when it did not say. */
export function readSelection(reply: unknown, asked: ContextIdentity): number | 'stale' | null {
  if (!isRecord(reply) || typeof reply.documentId !== 'string' || typeof reply.revision !== 'number') return null
  if (!answersFor(reply, asked)) return 'stale'
  return isCount(reply.selectedCount) ? reply.selectedCount : null
}

/** Entries by source and layer. Groups and their entries keep the order Revit sent. */
export function groupEntries(entries: ContextEntry[]): ContextGroup[] {
  const groups = new Map<string, ContextGroup>()
  for (const entry of entries) {
    const key = JSON.stringify([entry.contextId, entry.layer])
    let group = groups.get(key)
    if (!group) {
      group = { key, contextId: entry.contextId, layer: entry.layer, entries: [] }
      groups.set(key, group)
    }
    group.entries.push(entry)
  }
  return [...groups.values()]
}

export type AddedTheme = 'Railway' | 'WaterBody' | 'Square' | 'CityFurniture'

const ADDED_THEMES: ReadonlyMap<string, AddedTheme> = new Map([
  ['railway', 'Railway'],
  ['waterbody', 'WaterBody'],
  ['square', 'Square'],
  ['cityfurniture', 'CityFurniture']
])

/**
 * The added local theme a layer code stands for, whichever way Revit capitalizes the code, or null
 * for every other layer. The entry keeps the layer text it came with; this only picks its name.
 */
export function addedThemeOfLayer(layer: string): AddedTheme | null {
  return ADDED_THEMES.get(layer.toLowerCase()) ?? null
}

export type Refusal = 'no-project' | 'stale' | 'unavailable' | 'busy' | 'read-only' | 'family' | 'not-owned' | 'protected' | 'unsupported' | 'missing' | 'cascade'

/** The refusal Revit gave, or null for any other failure. */
export function refusalOf(err: unknown): Refusal | null {
  if (!(err instanceof BridgeError)) return null
  switch (err.code) {
    case 'PLATEAU_CONTEXT_NO_PROJECT':
      return 'no-project'
    case 'PLATEAU_CONTEXT_STALE':
      return 'stale'
    case 'PLATEAU_CONTEXT_BUSY': return 'busy'
    case 'PLATEAU_CONTEXT_READ_ONLY': return 'read-only'
    case 'PLATEAU_CONTEXT_FAMILY_DOCUMENT': return 'family'
    case 'PLATEAU_CONTEXT_NOT_OWNED': return 'not-owned'
    case 'PLATEAU_CONTEXT_PROTECTED': return 'protected'
    case 'PLATEAU_CONTEXT_UNSUPPORTED_ACTION': return 'unsupported'
    case 'PLATEAU_CONTEXT_FILE_MISSING': return 'missing'
    case 'PLATEAU_CONTEXT_UNEXPECTED_DELETION': return 'cascade'
    case 'PLATEAU_CONTEXT_UNAVAILABLE':
      return 'unavailable'
    default:
      return null
  }
}
