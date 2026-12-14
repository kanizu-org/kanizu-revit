import { describe, expect, it } from 'vitest'
import { DEFAULT_RADIUS_METERS, RADIUS_CHOICES_METERS, cellIntersectsDisc, selectCellsWithinRadius, type GeoPoint } from '../radius'

// Synthetic cells only. They are laid out in metres around a centre and converted to degrees with
// the published WGS84 series for the length of a degree, which is independent of the code under test.
const TOKYO: GeoPoint = { latitude: 35.68, longitude: 139.76 }

function metresPerDegree(latitude: number) {
  const phi = (latitude * Math.PI) / 180
  return {
    north: 111132.92 - 559.82 * Math.cos(2 * phi) + 1.175 * Math.cos(4 * phi) - 0.0023 * Math.cos(6 * phi),
    east: 111412.84 * Math.cos(phi) - 93.5 * Math.cos(3 * phi) + 0.118 * Math.cos(5 * phi)
  }
}

/** A [longitude, latitude] position `east` and `north` metres from the centre. */
function at(centre: GeoPoint, east: number, north: number): [number, number] {
  const scale = metresPerDegree(centre.latitude)
  return [centre.longitude + east / scale.east, centre.latitude + north / scale.north]
}

function ring(centre: GeoPoint, west: number, south: number, east: number, north: number): [number, number][] {
  return [at(centre, west, south), at(centre, east, south), at(centre, east, north), at(centre, west, north), at(centre, west, south)]
}

function box(centre: GeoPoint, west: number, south: number, east: number, north: number) {
  return { type: 'Polygon', coordinates: [ring(centre, west, south, east, north)] }
}

describe('radius choices', () => {
  it('offers 250 m by default, then 500 m and 1 km', () => {
    expect(DEFAULT_RADIUS_METERS).toBe(250)
    expect([...RADIUS_CHOICES_METERS]).toEqual([250, 500, 1000])
  })
})

describe('cellIntersectsDisc', () => {
  it('selects the cell that contains the whole disc', () => {
    expect(cellIntersectsDisc(box(TOKYO, -5000, -5000, 5000, 5000), TOKYO, 250)).toBe(true)
  })

  it('selects a cell that lies wholly inside the disc', () => {
    expect(cellIntersectsDisc(box(TOKYO, 50, 50, 100, 100), TOKYO, 250)).toBe(true)
  })

  it('selects by the nearest edge, to the metre', () => {
    const near = box(TOKYO, 249, -400, 1249, 600)
    const far = box(TOKYO, 251, -400, 1251, 600)
    expect(cellIntersectsDisc(near, TOKYO, 250)).toBe(true)
    expect(cellIntersectsDisc(far, TOKYO, 250)).toBe(false)
    expect(cellIntersectsDisc(far, TOKYO, 500)).toBe(true)
  })

  it('does not select a cell whose bounding box overlaps the disc but whose nearest corner is outside it', () => {
    // The corner is 200 m east and 200 m north: 283 m away.
    const diagonal = box(TOKYO, 200, 200, 1200, 1200)
    expect(cellIntersectsDisc(diagonal, TOKYO, 250)).toBe(false)
    expect(cellIntersectsDisc(diagonal, TOKYO, 283)).toBe(true)
  })

  it('respects holes: a disc inside a hole touches nothing, a disc reaching the hole edge does', () => {
    const withHole = {
      type: 'Polygon',
      coordinates: [ring(TOKYO, -2000, -2000, 2000, 2000), ring(TOKYO, -600, -600, 600, 600)]
    }
    expect(cellIntersectsDisc(withHole, TOKYO, 250)).toBe(false)
    expect(cellIntersectsDisc(withHole, TOKYO, 500)).toBe(false)
    expect(cellIntersectsDisc(withHole, TOKYO, 1000)).toBe(true)
  })

  it('checks every part of a multipolygon', () => {
    const parts = {
      type: 'MultiPolygon',
      coordinates: [[ring(TOKYO, 3000, 3000, 4000, 4000)], [ring(TOKYO, -300, -100, -200, 100)]]
    }
    expect(cellIntersectsDisc(parts, TOKYO, 250)).toBe(true)
    expect(cellIntersectsDisc({ type: 'MultiPolygon', coordinates: [[ring(TOKYO, 3000, 3000, 4000, 4000)]] }, TOKYO, 250)).toBe(false)
  })

  it('reads a ring that is not closed as closed', () => {
    const open = { type: 'Polygon', coordinates: [ring(TOKYO, -5000, -5000, 5000, 5000).slice(0, 4)] }
    expect(cellIntersectsDisc(open, TOKYO, 250)).toBe(true)
  })

  it('scales longitude by the latitude of the centre and keeps latitude unscaled', () => {
    const degrees = 0.0025
    const eastOf = (centre: GeoPoint) => ({
      type: 'Polygon',
      coordinates: [[
        [centre.longitude + degrees, centre.latitude - 0.001],
        [centre.longitude + degrees + 0.01, centre.latitude - 0.001],
        [centre.longitude + degrees + 0.01, centre.latitude + 0.001],
        [centre.longitude + degrees, centre.latitude + 0.001],
        [centre.longitude + degrees, centre.latitude - 0.001]
      ]]
    })
    const northOf = (centre: GeoPoint) => ({
      type: 'Polygon',
      coordinates: [[
        [centre.longitude - 0.001, centre.latitude + degrees],
        [centre.longitude + 0.001, centre.latitude + degrees],
        [centre.longitude + 0.001, centre.latitude + degrees + 0.01],
        [centre.longitude - 0.001, centre.latitude + degrees + 0.01],
        [centre.longitude - 0.001, centre.latitude + degrees]
      ]]
    })
    const equator: GeoPoint = { latitude: 0, longitude: 139.76 }
    const sapporo: GeoPoint = { latitude: 43.06, longitude: 141.35 }

    // 0.0025 degrees of longitude is 278 m on the equator, 226 m in Tokyo and 204 m in Sapporo.
    expect(cellIntersectsDisc(eastOf(equator), equator, 250)).toBe(false)
    expect(cellIntersectsDisc(eastOf(TOKYO), TOKYO, 250)).toBe(true)
    expect(cellIntersectsDisc(eastOf(TOKYO), TOKYO, 220)).toBe(false)
    expect(cellIntersectsDisc(eastOf(sapporo), sapporo, 210)).toBe(true)
    // The same angle of latitude is 277 m everywhere.
    expect(cellIntersectsDisc(northOf(TOKYO), TOKYO, 250)).toBe(false)
    expect(cellIntersectsDisc(northOf(TOKYO), TOKYO, 280)).toBe(true)
  })

  it('never selects on missing or malformed geometry, a bad centre or a bad radius', () => {
    const good = box(TOKYO, -100, -100, 100, 100)
    for (const geometry of [null, undefined, 'Polygon', {}, { type: 'Point', coordinates: [139.76, 35.68] }, { type: 'Polygon' }, { type: 'Polygon', coordinates: [[[139.76, 'x'], [1, 2], [3, 4]]] }, { type: 'Polygon', coordinates: [[[139.76, 35.68]]] }]) {
      expect(cellIntersectsDisc(geometry, TOKYO, 250)).toBe(false)
    }
    expect(cellIntersectsDisc(good, { latitude: Number.NaN, longitude: 139.76 }, 250)).toBe(false)
    expect(cellIntersectsDisc(good, { latitude: 91, longitude: 139.76 }, 250)).toBe(false)
    expect(cellIntersectsDisc(good, TOKYO, 0)).toBe(false)
    expect(cellIntersectsDisc(good, TOKYO, -250)).toBe(false)
    expect(cellIntersectsDisc(good, TOKYO, Number.POSITIVE_INFINITY)).toBe(false)
  })
})

describe('selectCellsWithinRadius', () => {
  // A 3 x 3 block of 1 km cells; the centre sits 100 m inside the south-west corner of the middle one.
  const origin: GeoPoint = TOKYO
  const cells = [-1, 0, 1].flatMap((row) =>
    [-1, 0, 1].map((column) => ({
      id: `r${row}c${column}`,
      geometry: box(origin, column * 1000 - 100, row * 1000 - 100, column * 1000 + 900, row * 1000 + 900)
    }))
  )

  it('returns whole cells in their listed order, growing with the radius', () => {
    expect(selectCellsWithinRadius(cells, origin, 50)).toEqual(['r0c0'])
    expect(selectCellsWithinRadius(cells, origin, 120)).toEqual(['r-1c0', 'r0c-1', 'r0c0'])
    expect(selectCellsWithinRadius(cells, origin, 250)).toEqual(['r-1c-1', 'r-1c0', 'r0c-1', 'r0c0'])
    // The far corner cell starts 900 m east and 900 m north: 1273 m away.
    expect(selectCellsWithinRadius(cells, origin, 1000)).toEqual(cells.map((cell) => cell.id).filter((id) => id !== 'r1c1'))
    expect(selectCellsWithinRadius(cells, origin, 1300)).toEqual(cells.map((cell) => cell.id))
  })

  it('skips cells without usable geometry and returns nothing far from every cell', () => {
    const mixed = [{ id: 'none' }, { id: 'null', geometry: null }, ...cells]
    expect(selectCellsWithinRadius(mixed, origin, 50)).toEqual(['r0c0'])
    expect(selectCellsWithinRadius(cells, { latitude: 34.0, longitude: 135.0 }, 1000)).toEqual([])
  })
})
