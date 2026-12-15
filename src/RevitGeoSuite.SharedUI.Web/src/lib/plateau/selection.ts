// The PLATEAU Select step's side of the selection contract: what the host says about the project and
// about its local solids import, and the import request built from what the user chose.
import { isGeoPoint, type GeoPoint } from './radius'

export const FEATURE_TYPES = ['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse', 'Railway', 'WaterBody', 'Square', 'CityFurniture'] as const
export type FeatureType = (typeof FEATURE_TYPES)[number]

/** The themes added after the first six. A host that offers one imports it only when the user checks it. */
export const OPT_IN_FEATURE_TYPES = ['Railway', 'WaterBody', 'Square', 'CityFurniture'] as const satisfies readonly FeatureType[]
const OPT_IN: ReadonlySet<string> = new Set(OPT_IN_FEATURE_TYPES)

export const SOLID_GEOMETRIES = ['LightweightExtrusion', 'DetailedDirectShape', 'LightweightMassOnRelief'] as const
export type SolidGeometry = (typeof SOLID_GEOMETRIES)[number]
export const DEFAULT_SOLID_GEOMETRY: SolidGeometry = 'LightweightExtrusion'

/** The reply to `plateau.selectionContext`, checked: nothing here is guessed. */
export interface SelectionContext {
  documentId: string
  /** The project location, or null while the host does not know it. */
  centre: GeoPoint | null
  /** The station footprint as GeoJSON, or null when there is none to draw. */
  footprint: object | null
  /** The categories the host's local solids import can filter by; empty when it cannot. */
  featureTypes: FeatureType[]
  /** The solid geometries the host's local import offers; empty when it offers no choice. */
  solidGeometries: SolidGeometry[]
}

function knownCodes<T extends string>(reported: unknown, known: readonly T[]): T[] {
  if (!Array.isArray(reported)) return []
  return known.filter((code) => reported.includes(code))
}

function parseFootprint(text: unknown): object | null {
  if (typeof text !== 'string' || !text.trim()) return null
  try {
    const parsed = JSON.parse(text) as { type?: unknown } | null
    return parsed && typeof parsed === 'object' && typeof parsed.type === 'string' ? parsed : null
  } catch {
    return null
  }
}

/** Reads a reply for the document that was asked about. Any other reply reads as no context. */
export function readSelectionContext(reply: unknown, documentId: string): SelectionContext | null {
  const r = reply as Record<string, unknown> | null | undefined
  if (!documentId || !r || typeof r !== 'object' || r.documentId !== documentId) return null
  const centre = { latitude: r.latitude, longitude: r.longitude }
  return {
    documentId,
    centre: isGeoPoint(centre) ? centre : null,
    footprint: parseFootprint(r.footprintGeoJson),
    featureTypes: knownCodes(r.featureTypes, FEATURE_TYPES),
    solidGeometries: knownCodes(r.geometryModes, SOLID_GEOMETRIES)
  }
}

/** What a solids import would send: null for a field the host gave no capability for. */
export interface SolidsChoice {
  featureTypes: FeatureType[] | null
  geometry: SolidGeometry | null
}

/**
 * The effective choice: every reported category whose box stands checked, and the chosen geometry
 * when the host offers it, otherwise lightweight extrusion, otherwise the first one offered.
 *
 * `unchecked` holds the boxes the user flipped away from where they start. The first six start
 * checked, so a flip takes one out. The opt-in themes start unchecked, so a flip brings one in.
 */
export function resolveSolidsChoice(context: SelectionContext | null, unchecked: ReadonlySet<string>, geometry: string | null): SolidsChoice {
  if (!context) return { featureTypes: null, geometry: null }
  const offered = context.solidGeometries
  return {
    featureTypes: context.featureTypes.length ? context.featureTypes.filter((code) => OPT_IN.has(code) === unchecked.has(code)) : null,
    geometry: offered.length ? (offered.find((code) => code === geometry) ?? offered.find((code) => code === DEFAULT_SOLID_GEOMETRY) ?? offered[0]) : null
  }
}

export interface LocalImportRequest {
  path: string
  tileIds: string[]
  mode: 'solids' | 'dxf'
  documentId: string
  featureTypes?: string[]
  geometryMode?: string
}

/**
 * The `plateau.importTiles` request. The two solids fields go only with the solids output, and only
 * when the host reported the capability for this same document; every other request is the one sent
 * before the fields existed, which the host reads as the first six categories and lightweight extrusion.
 */
export function buildLocalImportRequest(input: {
  path: string
  tileIds: string[]
  mode: 'solids' | 'dxf'
  documentId: string
  context: SelectionContext | null
  unchecked: ReadonlySet<string>
  geometry: string | null
}): LocalImportRequest {
  const request: LocalImportRequest = { path: input.path, tileIds: input.tileIds, mode: input.mode, documentId: input.documentId }
  if (input.mode !== 'solids' || input.context?.documentId !== input.documentId) return request
  const choice = resolveSolidsChoice(input.context, input.unchecked, input.geometry)
  if (choice.featureTypes) request.featureTypes = choice.featureTypes
  if (choice.geometry) request.geometryMode = choice.geometry
  return request
}

export interface ListedFileSize {
  /** The sum of the sizes that were measured. */
  bytes: number
  /** How many selected grids have a measured size. */
  measured: number
  /** How many selected grids have none. Their size is unknown, not zero. */
  unknown: number
}

/** Sums the file sizes the host listed for the selected grids. A scan reports 0 for a file it could not measure. */
export function listedFileSize(tiles: readonly { id: string; fileSize?: unknown }[], selected: ReadonlySet<string>): ListedFileSize {
  const total: ListedFileSize = { bytes: 0, measured: 0, unknown: 0 }
  for (const tile of tiles) {
    if (!selected.has(tile.id)) continue
    if (typeof tile.fileSize === 'number' && Number.isFinite(tile.fileSize) && tile.fileSize > 0) {
      total.bytes += tile.fileSize
      total.measured++
    } else {
      total.unknown++
    }
  }
  return total
}

export function formatFileSize(bytes: number): string {
  if (bytes >= 1024 ** 3) return `${(bytes / 1024 ** 3).toFixed(2)} GB`
  if (bytes >= 1024 ** 2) return `${(bytes / 1024 ** 2).toFixed(1)} MB`
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(0)} KB`
  return `${bytes} B`
}
