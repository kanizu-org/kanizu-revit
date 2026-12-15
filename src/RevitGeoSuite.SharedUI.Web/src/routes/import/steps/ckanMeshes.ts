// What a geospatial.jp ZIP holds, grid by grid, as the host read it from the ZIP's own directory.
// The reply is checked here, once, so the rest of the page works with a list it can trust.
import type { PlateauCkanResource } from '$lib/bridge/contracts.generated'

export interface CkanMesh {
  meshId: string
  themes: string[]
  fileCount: number
  compressedBytes: number
}

export type MeshInspection =
  | { ok: true; archiveStamp: string; meshes: CkanMesh[] }
  /** unsupported: the host answered without a grid list. invalid: it sent one that cannot be used. */
  | { ok: false; reason: 'unsupported' | 'invalid' }
  | { ok: false; reason: 'tooMany'; count: number }

/** Grids kept from one reply. A longer list is refused, never cut and shown as the whole. */
export const MAX_MESH_ENTRIES = 5000
/** Rows drawn at once. The search reaches the rest. */
export const MAX_MESH_ROWS = 100
const MAX_STAMP_LENGTH = 4096
const MAX_THEMES = 64
const MAX_THEME_LENGTH = 32
// Mesh codes are digits. Letters, dashes and underscores are allowed for; path characters never are.
const MESH_ID = /^[0-9A-Za-z_-]{1,32}$/

function readMesh(value: unknown): CkanMesh | null {
  if (typeof value !== 'object' || value === null) return null
  const { meshId, themes, fileCount, compressedBytes } = value as Record<string, unknown>
  if (typeof meshId !== 'string' || !MESH_ID.test(meshId)) return null
  if (!Array.isArray(themes) || themes.length > MAX_THEMES) return null
  if (!themes.every((theme) => typeof theme === 'string' && theme.length > 0 && theme.length <= MAX_THEME_LENGTH)) return null
  if (typeof fileCount !== 'number' || !Number.isSafeInteger(fileCount) || fileCount < 0) return null
  if (typeof compressedBytes !== 'number' || !Number.isSafeInteger(compressedBytes) || compressedBytes < 0) return null
  return { meshId, themes: [...themes] as string[], fileCount, compressedBytes }
}

/** Reads the answer to plateau.ckanDownloadCheck with inspectMeshes. Any doubt refuses the whole reply. */
export function parseMeshInspection(reply: unknown): MeshInspection {
  const { meshes, archiveStamp } = (typeof reply === 'object' && reply !== null ? reply : {}) as Record<string, unknown>
  if (meshes === undefined || meshes === null) return { ok: false, reason: 'unsupported' }
  if (!Array.isArray(meshes)) return { ok: false, reason: 'invalid' }
  if (meshes.length > MAX_MESH_ENTRIES) return { ok: false, reason: 'tooMany', count: meshes.length }
  if (typeof archiveStamp !== 'string' || archiveStamp.trim() === '' || archiveStamp.length > MAX_STAMP_LENGTH) return { ok: false, reason: 'invalid' }

  const read: CkanMesh[] = []
  const seen = new Set<string>()
  for (const entry of meshes) {
    const mesh = readMesh(entry)
    if (!mesh || seen.has(mesh.meshId)) return { ok: false, reason: 'invalid' }
    seen.add(mesh.meshId)
    read.push(mesh)
  }
  // Code order puts a six-digit parent just before its eight-digit children; they stay separate entries.
  read.sort((a, b) => (a.meshId < b.meshId ? -1 : a.meshId > b.meshId ? 1 : 0))
  return { ok: true, archiveStamp, meshes: read }
}

/** The grids whose code or themes contain every word of the query, and at most `limit` of them to draw. */
export function filterMeshes(meshes: CkanMesh[], query: string, limit: number): { rows: CkanMesh[]; matched: number } {
  const words = query.trim().toLowerCase().split(/\s+/).filter(Boolean)
  const matches = words.length === 0
    ? meshes
    : meshes.filter((mesh) => {
        const haystack = `${mesh.meshId} ${mesh.themes.join(' ')}`.toLowerCase()
        return words.every((word) => haystack.includes(word))
      })
  return { rows: matches.slice(0, limit), matched: matches.length }
}

function isZip(resource: PlateauCkanResource): boolean {
  const named = (value: string | null | undefined) => /\.zip$/i.test((value ?? '').split(/[?#]/)[0])
  return named(resource.fileName) || (!resource.fileName && named(resource.url))
}

/** The one ticked resource when it is a ZIP. Two ticks, or one that is no ZIP, give nothing to inspect. */
export function singleZipResource(resources: PlateauCkanResource[], selectedIds: Set<string>): PlateauCkanResource | null {
  if (selectedIds.size !== 1) return null
  const selected = resources.filter((resource) => selectedIds.has(resource.id))
  return selected.length === 1 && isZip(selected[0]) ? selected[0] : null
}
