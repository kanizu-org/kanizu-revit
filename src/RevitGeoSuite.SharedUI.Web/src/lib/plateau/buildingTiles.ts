// What `plateau.onlineGrids` says about building tiles over each candidate grid, read on the page.
// The host classifies each grid per municipality from the building dataset's tile bounds. The page
// only counts grids: a tile bound says nothing about buildings or other features on the ground.

/** Whether a downloadable building tile overlaps a grid: shown to, shown not to, or not shown. */
export type BuildingTileEvidence = 'present' | 'absent' | 'unknown'

/** The evidence for one grid, by the area code it was worked out for. */
export type GridBuildingTiles = ReadonlyMap<string, BuildingTileEvidence>

const NO_EVIDENCE: GridBuildingTiles = new Map()

const FIELDS = [
  ['buildingTileAreaCodes', 'present'],
  ['noBuildingTileAreaCodes', 'absent'],
  ['unknownBuildingTileAreaCodes', 'unknown']
] as const

function distinctStrings(value: unknown): value is string[] {
  return Array.isArray(value) && value.every((item) => typeof item === 'string') && new Set(value).size === value.length
}

/**
 * Reads the three optional arrays of one grid in the reply. They count only when together they name
 * every area code of the grid exactly once. Anything else, such as a host that does not send them,
 * reads as no evidence: every area code of the grid is unknown.
 */
export function readBuildingTileEvidence(grid: unknown): GridBuildingTiles {
  if (!grid || typeof grid !== 'object') return NO_EVIDENCE
  const reply = grid as Record<string, unknown>
  if (!distinctStrings(reply.areaCodes)) return NO_EVIDENCE

  const evidence = new Map<string, BuildingTileEvidence>()
  for (const [field, kind] of FIELDS) {
    const codes = reply[field] ?? []
    if (!distinctStrings(codes)) return NO_EVIDENCE
    for (const code of codes) {
      if (evidence.has(code) || !reply.areaCodes.includes(code)) return NO_EVIDENCE
      evidence.set(code, kind)
    }
  }
  return evidence.size === reply.areaCodes.length ? evidence : NO_EVIDENCE
}

/**
 * One grid, for the area codes it has now: a known overlap wins, otherwise unknown wins over absence.
 * Absent needs every one of those area codes confirmed absent.
 */
export function classifyGrid(areaCodes: unknown, evidence: GridBuildingTiles | undefined): BuildingTileEvidence {
  if (!evidence || !Array.isArray(areaCodes) || areaCodes.length === 0) return 'unknown'
  let result: BuildingTileEvidence = 'absent'
  for (const code of areaCodes) {
    const kind = evidence.get(code) ?? 'unknown'
    if (kind === 'present') return 'present'
    if (kind === 'unknown') result = 'unknown'
  }
  return result
}

export interface BuildingTileCounts {
  /** Which grids were counted: the selected ones, or every available one while none is selected. */
  scope: 'all' | 'selected'
  total: number
  present: number
  absent: number
  unknown: number
}

/** Counts each grid once, over the selection when there is one and over every grid otherwise. */
export function countBuildingTiles(
  tiles: readonly { id: string; areaCodes?: unknown; buildingTiles?: GridBuildingTiles }[],
  selected: ReadonlySet<string>
): BuildingTileCounts {
  const chosen = tiles.filter((tile) => selected.has(tile.id))
  const counted = chosen.length > 0 ? chosen : tiles
  const counts: BuildingTileCounts = { scope: chosen.length > 0 ? 'selected' : 'all', total: counted.length, present: 0, absent: 0, unknown: 0 }
  for (const tile of counted) counts[classifyGrid(tile.areaCodes, tile.buildingTiles)]++
  return counts
}

/** True when there is a selection and every grid in it is confirmed to have no building tile. */
export function noSelectedGridHasBuildingTiles(counts: BuildingTileCounts): boolean {
  return counts.scope === 'selected' && counts.absent === counts.total
}
