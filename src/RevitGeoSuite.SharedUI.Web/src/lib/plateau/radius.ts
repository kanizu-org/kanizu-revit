// Selects whole grid cells by a radius around a point. Pure geometry, no map and no bridge.

/** A geographic position in degrees. GeoJSON positions are the other way round: [longitude, latitude]. */
export interface GeoPoint {
  latitude: number
  longitude: number
}

export const RADIUS_CHOICES_METERS = [250, 500, 1000] as const
export type RadiusMeters = number
export const maxRadius = (gsi: boolean) => gsi ? 3000 : 5000
export const validRadius = (meters: number, gsi: boolean) => Number.isFinite(meters) && meters >= 50 && meters <= maxRadius(gsi)
export const DEFAULT_RADIUS_METERS: RadiusMeters = 250

type XY = readonly [number, number]

// WGS84.
const SEMI_MAJOR_AXIS = 6_378_137
const ECCENTRICITY_SQUARED = 0.006_694_379_990_14

export function isGeoPoint(point: unknown): point is GeoPoint {
  const p = point as GeoPoint | null | undefined
  return (
    !!p &&
    typeof p.latitude === 'number' &&
    typeof p.longitude === 'number' &&
    Number.isFinite(p.latitude) &&
    Number.isFinite(p.longitude) &&
    Math.abs(p.latitude) <= 90 &&
    Math.abs(p.longitude) <= 180
  )
}

/**
 * Local metres on a plane touching the ellipsoid at the centre: north by the meridian radius, east by
 * the radius of the parallel, so a degree of longitude shrinks with latitude. Good to centimetres over
 * the few kilometres a radius covers.
 */
function projector(centre: GeoPoint): (position: unknown) => XY | null {
  const phi = (centre.latitude * Math.PI) / 180
  const w = Math.sqrt(1 - ECCENTRICITY_SQUARED * Math.sin(phi) ** 2)
  const northPerDegree = ((SEMI_MAJOR_AXIS * (1 - ECCENTRICITY_SQUARED)) / w ** 3) * (Math.PI / 180)
  const eastPerDegree = ((SEMI_MAJOR_AXIS * Math.cos(phi)) / w) * (Math.PI / 180)

  return (position) => {
    if (!Array.isArray(position)) return null
    const [longitude, latitude] = position as unknown[]
    if (typeof longitude !== 'number' || typeof latitude !== 'number' || !Number.isFinite(longitude) || !Number.isFinite(latitude)) return null
    // The short way round the antimeridian.
    const deltaLongitude = ((((longitude - centre.longitude + 180) % 360) + 360) % 360) - 180
    return [deltaLongitude * eastPerDegree, (latitude - centre.latitude) * northPerDegree]
  }
}

/** The polygons of a GeoJSON geometry or feature, each as its rings: the outline first, then holes. */
function polygonsOf(geometry: unknown): unknown[][] {
  const g = geometry as { type?: unknown; coordinates?: unknown; geometry?: unknown; geometries?: unknown } | null | undefined
  if (!g || typeof g !== 'object') return []
  if (g.type === 'Feature') return polygonsOf(g.geometry)
  if (g.type === 'GeometryCollection') return Array.isArray(g.geometries) ? g.geometries.flatMap(polygonsOf) : []
  if (g.type === 'Polygon') return Array.isArray(g.coordinates) ? [g.coordinates] : []
  if (g.type === 'MultiPolygon') return Array.isArray(g.coordinates) ? g.coordinates.filter(Array.isArray) : []
  return []
}

/** A ring in local metres, or null when it is not an area or any position is unusable. */
function projectRing(ring: unknown, project: (position: unknown) => XY | null): XY[] | null {
  if (!Array.isArray(ring)) return null
  const points: XY[] = []
  for (const position of ring) {
    const point = project(position)
    if (!point) return null
    points.push(point)
  }
  const last = points[points.length - 1]
  if (points.length > 1 && last[0] === points[0][0] && last[1] === points[0][1]) points.pop()
  return points.length >= 3 ? points : null
}

/** Squared distance from the origin to the nearest point of a closed ring's edges. */
function squaredDistanceToRing(ring: XY[]): number {
  let nearest = Number.POSITIVE_INFINITY
  for (let i = 0; i < ring.length; i++) {
    const [ax, ay] = ring[i]
    const [bx, by] = ring[(i + 1) % ring.length]
    const dx = bx - ax
    const dy = by - ay
    const lengthSquared = dx * dx + dy * dy
    const along = lengthSquared === 0 ? 0 : Math.min(1, Math.max(0, -(ax * dx + ay * dy) / lengthSquared))
    const x = ax + along * dx
    const y = ay + along * dy
    nearest = Math.min(nearest, x * x + y * y)
  }
  return nearest
}

/** Whether the origin is inside a closed ring (even-odd rule). */
function ringContainsOrigin(ring: XY[]): boolean {
  let inside = false
  for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
    const [xi, yi] = ring[i]
    const [xj, yj] = ring[j]
    if (yi > 0 !== yj > 0 && xi + ((0 - yi) * (xj - xi)) / (yj - yi) > 0) inside = !inside
  }
  return inside
}

/**
 * Whether a cell and the disc share any point: the disc reaches an edge of the cell (its outline or a
 * hole), or its centre lies in the cell's area, which also covers a cell that contains the whole disc.
 * A disc that sits wholly inside a hole touches nothing.
 */
export function cellIntersectsDisc(geometry: unknown, centre: GeoPoint, radiusMeters: number): boolean {
  if (!isGeoPoint(centre) || !Number.isFinite(radiusMeters) || radiusMeters <= 0) return false
  const project = projector(centre)
  const radiusSquared = radiusMeters * radiusMeters

  return polygonsOf(geometry).some((polygon) => {
    const [outline, ...holes] = polygon.map((ring) => projectRing(ring, project))
    if (!outline) return false
    const usableHoles = holes.filter((hole): hole is XY[] => hole !== null)
    if ([outline, ...usableHoles].some((ring) => squaredDistanceToRing(ring) <= radiusSquared)) return true
    return ringContainsOrigin(outline) && !usableHoles.some(ringContainsOrigin)
  })
}

/** The ids of the cells the disc touches, in their listed order. */
export function selectCellsWithinRadius(cells: readonly { id: string; geometry?: unknown }[], centre: GeoPoint, radiusMeters: number): string[] {
  return cells.filter((cell) => cellIntersectsDisc(cell.geometry, centre, radiusMeters)).map((cell) => cell.id)
}
