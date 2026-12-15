import { describe, expect, it } from 'vitest'
import { classifyGrid, countBuildingTiles, noSelectedGridHasBuildingTiles, readBuildingTileEvidence } from '../buildingTiles'

// Synthetic area codes and grid ids only.
const A = '99101'
const B = '99102'
const C = '99103'

const grid = (id: string, areaCodes: string[], extension: Record<string, unknown> = {}) => ({ id, areaCodes, ...extension })
const tile = (id: string, areaCodes: string[], extension: Record<string, unknown> = {}) => ({
  id,
  areaCodes,
  buildingTiles: readBuildingTileEvidence(grid(id, areaCodes, extension))
})

describe('reading the building tile evidence of one grid', () => {
  it('reads each area code from the one array that names it', () => {
    const evidence = readBuildingTileEvidence(
      grid('g', [A, B, C], { buildingTileAreaCodes: [A], noBuildingTileAreaCodes: [B], unknownBuildingTileAreaCodes: [C] })
    )
    expect([...evidence]).toEqual([[A, 'present'], [B, 'absent'], [C, 'unknown']])
  })

  it('reads an array that is left out or null as empty', () => {
    expect([...readBuildingTileEvidence(grid('g', [A], { buildingTileAreaCodes: [A] }))]).toEqual([[A, 'present']])
    expect([...readBuildingTileEvidence(grid('g', [A], { noBuildingTileAreaCodes: [A], buildingTileAreaCodes: null }))]).toEqual([[A, 'absent']])
  })

  it.each([
    ['no extension at all', grid('g', [A])],
    ['an area code that no array names', grid('g', [A, B], { noBuildingTileAreaCodes: [A] })],
    ['an area code in two arrays', grid('g', [A], { buildingTileAreaCodes: [A], noBuildingTileAreaCodes: [A] })],
    ['an area code twice in one array', grid('g', [A], { noBuildingTileAreaCodes: [A, A] })],
    ['an area code the grid does not have', grid('g', [A], { noBuildingTileAreaCodes: [A, B] })],
    ['an array that is not an array', grid('g', [A], { noBuildingTileAreaCodes: A })],
    ['an array that holds something other than text', grid('g', [A], { noBuildingTileAreaCodes: [A], unknownBuildingTileAreaCodes: [7] })],
    ['an object in place of an array', grid('g', [A], { noBuildingTileAreaCodes: { 0: A, length: 1 } })],
    ['area codes that are not text', { id: 'g', areaCodes: [99101], noBuildingTileAreaCodes: [99101] }],
    ['repeated area codes', grid('g', [A, A], { noBuildingTileAreaCodes: [A] })],
    ['no area codes', { id: 'g', noBuildingTileAreaCodes: [A] }],
    ['nothing', null],
    ['text', 'g']
  ])('reads %s as no evidence', (_, reply) => {
    const evidence = readBuildingTileEvidence(reply)
    expect(evidence.size).toBe(0)
    expect(classifyGrid([A], evidence)).toBe('unknown')
  })
})

describe('classifying one grid', () => {
  const evidence = readBuildingTileEvidence(
    grid('g', [A, B, C], { buildingTileAreaCodes: [A], noBuildingTileAreaCodes: [B], unknownBuildingTileAreaCodes: [C] })
  )

  it('lets a known overlap win', () => {
    expect(classifyGrid([A, B, C], evidence)).toBe('present')
    expect(classifyGrid([B, A], evidence)).toBe('present')
  })

  it('lets unknown win over absence', () => {
    expect(classifyGrid([B, C], evidence)).toBe('unknown')
    expect(classifyGrid([C], evidence)).toBe('unknown')
  })

  it('says absent only when every remaining area code is confirmed absent', () => {
    expect(classifyGrid([B], evidence)).toBe('absent')
  })

  it('says unknown for an area code it has no evidence for, for no area code and for no evidence', () => {
    expect(classifyGrid([B, '99999'], evidence)).toBe('unknown')
    expect(classifyGrid([], evidence)).toBe('unknown')
    expect(classifyGrid([B], undefined)).toBe('unknown')
    expect(classifyGrid('99102', evidence)).toBe('unknown')
  })
})

describe('counting grids', () => {
  const tiles = [
    tile('g1', [A], { buildingTileAreaCodes: [A] }),
    tile('g2', [A], { noBuildingTileAreaCodes: [A] }),
    tile('g3', [A], { unknownBuildingTileAreaCodes: [A] }),
    // On the boundary of two municipalities: one grid, counted once.
    tile('g4', [A, B], { buildingTileAreaCodes: [B], noBuildingTileAreaCodes: [A] }),
    tile('g5', [A, B], { noBuildingTileAreaCodes: [A], unknownBuildingTileAreaCodes: [B] }),
    { id: 'g6', areaCodes: [A] }
  ]

  it('counts every available grid once while nothing is selected', () => {
    expect(countBuildingTiles(tiles, new Set())).toEqual({ scope: 'all', total: 6, present: 2, absent: 1, unknown: 3 })
  })

  it('counts only the selected grids once something is selected', () => {
    expect(countBuildingTiles(tiles, new Set(['g2', 'g4']))).toEqual({ scope: 'selected', total: 2, present: 1, absent: 1, unknown: 0 })
  })

  it('ignores a selected id that is not among the grids', () => {
    expect(countBuildingTiles(tiles, new Set(['gone']))).toEqual({ scope: 'all', total: 6, present: 2, absent: 1, unknown: 3 })
    expect(countBuildingTiles(tiles, new Set(['gone', 'g2']))).toEqual({ scope: 'selected', total: 1, present: 0, absent: 1, unknown: 0 })
  })

  it('counts from the area codes a grid still has, not from the ones it was loaded with', () => {
    const [g4] = tiles.filter((t) => t.id === 'g4')
    expect(countBuildingTiles([{ ...g4, areaCodes: [A] }], new Set())).toMatchObject({ present: 0, absent: 1, unknown: 0 })
    expect(countBuildingTiles([{ ...g4, areaCodes: [B] }], new Set())).toMatchObject({ present: 1, absent: 0, unknown: 0 })
  })
})

describe('blocking the building solids', () => {
  const absent = tile('g2', [A], { noBuildingTileAreaCodes: [A] })
  const unknown = tile('g3', [A], { unknownBuildingTileAreaCodes: [A] })
  const present = tile('g1', [A], { buildingTileAreaCodes: [A] })

  it('blocks only when every selected grid is confirmed to have no building tile', () => {
    expect(noSelectedGridHasBuildingTiles(countBuildingTiles([absent, unknown], new Set(['g2'])))).toBe(true)
    expect(noSelectedGridHasBuildingTiles(countBuildingTiles([absent, unknown], new Set(['g2', 'g3'])))).toBe(false)
    expect(noSelectedGridHasBuildingTiles(countBuildingTiles([absent, present], new Set(['g2', 'g1'])))).toBe(false)
    expect(noSelectedGridHasBuildingTiles(countBuildingTiles([unknown], new Set(['g3'])))).toBe(false)
  })

  it('never blocks on the grids that are merely available', () => {
    expect(noSelectedGridHasBuildingTiles(countBuildingTiles([absent], new Set()))).toBe(false)
    expect(noSelectedGridHasBuildingTiles(countBuildingTiles([], new Set()))).toBe(false)
  })
})
