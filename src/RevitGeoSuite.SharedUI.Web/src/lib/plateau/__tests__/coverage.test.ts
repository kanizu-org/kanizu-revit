import { describe, expect, it } from 'vitest'
import { provenEmpty, themeCoverage, themesRead } from '../coverage'

const TILES = [
  { id: 'a', themes: ['tran', 'bldg', 'dem'], unthemedFiles: false },
  { id: 'b', themes: ['bldg', 'urf', 'tran'], unthemedFiles: false },
  { id: 'c', themes: ['luse'], unthemedFiles: true },
  { id: 'd' }
]

describe('theme coverage of the selected tiles', () => {
  it('counts selected tiles per theme, importable themes first in a fixed order', () => {
    expect(themeCoverage(TILES, new Set(['a', 'b']))).toEqual({
      known: 2,
      unthemed: 0,
      themes: [
        { theme: 'bldg', tiles: 2 },
        { theme: 'tran', tiles: 2 },
        { theme: 'dem', tiles: 1 },
        { theme: 'urf', tiles: 1 }
      ]
    })
  })

  it('counts a tile the scan named no themes for as not known, never as empty', () => {
    expect(themeCoverage(TILES, new Set(['c', 'd']))).toEqual({ known: 1, unthemed: 1, themes: [{ theme: 'luse', tiles: 1 }] })
    expect(themeCoverage(TILES, new Set(['d']))).toEqual({ known: 0, unthemed: 0, themes: [] })
  })
})

describe('themes a local import reads', () => {
  it('reads DEM for the ground and the first six together for any of them', () => {
    expect(themesRead('ground', ['Building'])).toEqual(['dem'])
    expect(themesRead('dxf', null).sort()).toEqual(['bldg', 'brid', 'luse', 'tran', 'veg'])
    expect(themesRead('solids', ['Building']).sort()).toEqual(['bldg', 'brid', 'luse', 'tran', 'veg'])
  })

  it('reads an added theme from its own files and, for railways and squares, from transport files', () => {
    expect(themesRead('solids', ['WaterBody']).sort()).toEqual(['wtr'])
    expect(themesRead('solids', ['Railway']).sort()).toEqual(['rwy', 'tran'])
    expect(themesRead('solids', ['Road', 'CityFurniture']).sort()).toEqual(['bldg', 'brid', 'frn', 'luse', 'tran', 'veg'])
  })
})

describe('an import proven to find nothing', () => {
  it('is proven only when every selected tile was named and none has a file left open', () => {
    const selected = new Set(['a', 'b'])
    expect(provenEmpty(themeCoverage(TILES, selected), 2, ['wtr'])).toBe(true)
    expect(provenEmpty(themeCoverage(TILES, selected), 2, ['dem'])).toBe(false)
    // A file whose name tells no theme may hold anything.
    expect(provenEmpty(themeCoverage(TILES, new Set(['c'])), 1, ['dem'])).toBe(false)
    // A tile the scan named nothing for is not known to be empty.
    expect(provenEmpty(themeCoverage(TILES, new Set(['a', 'd'])), 2, ['wtr'])).toBe(false)
    expect(provenEmpty(themeCoverage(TILES, new Set()), 0, ['dem'])).toBe(false)
  })
})
