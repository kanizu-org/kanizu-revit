import { describe, expect, it } from 'vitest'
import {
  DEFAULT_SOLID_GEOMETRY,
  FEATURE_TYPES,
  SOLID_GEOMETRIES,
  buildLocalImportRequest,
  formatFileSize,
  listedFileSize,
  readSelectionContext,
  resolveSolidsChoice
} from '../selection'

const FOOTPRINT = JSON.stringify({
  type: 'Polygon',
  coordinates: [[[139.7, 35.68], [139.701, 35.68], [139.701, 35.681], [139.7, 35.681], [139.7, 35.68]]]
})

function hostContext(overrides: Record<string, unknown> = {}) {
  return {
    documentId: 'doc-a',
    latitude: 35.6805,
    longitude: 139.7005,
    footprintGeoJson: FOOTPRINT,
    featureTypes: [...FEATURE_TYPES],
    geometryModes: [...SOLID_GEOMETRIES],
    ...overrides
  }
}

describe('the codes of the contract', () => {
  it('names the six feature types and three solid geometries, with lightweight extrusion as the default', () => {
    expect([...FEATURE_TYPES]).toEqual(['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse'])
    expect([...SOLID_GEOMETRIES]).toEqual(['LightweightExtrusion', 'DetailedDirectShape', 'LightweightMassOnRelief'])
    expect(DEFAULT_SOLID_GEOMETRY).toBe('LightweightExtrusion')
  })
})

describe('readSelectionContext', () => {
  it('reads the centre, the footprint and the capabilities for the document it asked about', () => {
    const context = readSelectionContext(hostContext(), 'doc-a')
    expect(context).toEqual({
      documentId: 'doc-a',
      centre: { latitude: 35.6805, longitude: 139.7005 },
      footprint: JSON.parse(FOOTPRINT),
      featureTypes: [...FEATURE_TYPES],
      solidGeometries: [...SOLID_GEOMETRIES]
    })
  })

  it('refuses a reply for another document or one that is not a context at all', () => {
    expect(readSelectionContext(hostContext({ documentId: 'doc-b' }), 'doc-a')).toBeNull()
    expect(readSelectionContext(hostContext({ documentId: '' }), 'doc-a')).toBeNull()
    expect(readSelectionContext(hostContext(), '')).toBeNull()
    for (const reply of [null, undefined, 'ok', 7, [], { error: 'no' }]) expect(readSelectionContext(reply, 'doc-a')).toBeNull()
  })

  it('keeps a missing or unusable location unknown instead of guessing a centre', () => {
    const unknown = [
      { latitude: null, longitude: null },
      { latitude: undefined, longitude: undefined },
      { latitude: 35.68, longitude: null },
      { latitude: null, longitude: 139.7 },
      { latitude: '35.68', longitude: '139.7' },
      { latitude: Number.NaN, longitude: 139.7 },
      { latitude: 95, longitude: 139.7 },
      { latitude: 35.68, longitude: 181 }
    ]
    for (const location of unknown) {
      const context = readSelectionContext(hostContext(location), 'doc-a')
      expect(context?.centre, JSON.stringify(location)).toBeNull()
      expect(context?.footprint).not.toBeNull()
    }
  })

  it('keeps the centre when the footprint is empty, missing or not GeoJSON', () => {
    for (const footprintGeoJson of [null, undefined, '', '   ', '{', '"text"', '[]', '{"coordinates":[]}', 42]) {
      const context = readSelectionContext(hostContext({ footprintGeoJson }), 'doc-a')
      expect(context?.footprint, String(footprintGeoJson)).toBeNull()
      expect(context?.centre).toEqual({ latitude: 35.6805, longitude: 139.7005 })
    }
  })

  it('lists only known codes, once each, in the order of the contract', () => {
    const context = readSelectionContext(
      hostContext({
        featureTypes: ['Road', 'Tunnel', 'Building', 'Road', 'building', 5, null],
        geometryModes: ['LightweightMassOnRelief', 'Relief', 'LightweightExtrusion', 'LightweightExtrusion']
      }),
      'doc-a'
    )
    expect(context?.featureTypes).toEqual(['Building', 'Road'])
    expect(context?.solidGeometries).toEqual(['LightweightExtrusion', 'LightweightMassOnRelief'])
  })

  it('reads missing capability lists as none', () => {
    const context = readSelectionContext(hostContext({ featureTypes: undefined, geometryModes: 'all' }), 'doc-a')
    expect(context?.featureTypes).toEqual([])
    expect(context?.solidGeometries).toEqual([])
  })
})

describe('resolveSolidsChoice', () => {
  const context = readSelectionContext(hostContext(), 'doc-a')

  it('selects every reported category and lightweight extrusion by default', () => {
    expect(resolveSolidsChoice(context, new Set(), null)).toEqual({ featureTypes: [...FEATURE_TYPES], geometry: 'LightweightExtrusion' })
  })

  it('drops what the user unchecked and keeps a supported geometry choice', () => {
    expect(resolveSolidsChoice(context, new Set(['Road', 'Sidewalk']), 'DetailedDirectShape')).toEqual({
      featureTypes: ['Building', 'Bridge', 'Vegetation', 'LandUse'],
      geometry: 'DetailedDirectShape'
    })
  })

  it('falls back to a geometry the host reports when the chosen or default one is not offered', () => {
    const limited = readSelectionContext(hostContext({ geometryModes: ['DetailedDirectShape', 'LightweightMassOnRelief'] }), 'doc-a')
    expect(resolveSolidsChoice(limited, new Set(), 'LightweightExtrusion').geometry).toBe('DetailedDirectShape')
    expect(resolveSolidsChoice(limited, new Set(), 'LightweightMassOnRelief').geometry).toBe('LightweightMassOnRelief')
  })

  it('has no choice to offer without a context or without reported capabilities', () => {
    expect(resolveSolidsChoice(null, new Set(), null)).toEqual({ featureTypes: null, geometry: null })
    const bare = readSelectionContext(hostContext({ featureTypes: [], geometryModes: [] }), 'doc-a')
    expect(resolveSolidsChoice(bare, new Set(['Road']), 'DetailedDirectShape')).toEqual({ featureTypes: null, geometry: null })
  })
})

describe('buildLocalImportRequest', () => {
  const context = readSelectionContext(hostContext(), 'doc-a')
  const base = { path: 'C:\\Synthetic\\plateau', tileIds: ['53394611', '53394612'], documentId: 'doc-a' }

  it('sends the default solids choice explicitly when the host reported its capabilities', () => {
    expect(buildLocalImportRequest({ ...base, mode: 'solids', context, unchecked: new Set(), geometry: null })).toEqual({
      path: 'C:\\Synthetic\\plateau',
      tileIds: ['53394611', '53394612'],
      mode: 'solids',
      documentId: 'doc-a',
      featureTypes: ['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse'],
      geometryMode: 'LightweightExtrusion'
    })
  })

  it('sends exactly the chosen categories and geometry', () => {
    expect(
      buildLocalImportRequest({ ...base, mode: 'solids', context, unchecked: new Set(['Bridge', 'Road', 'Sidewalk', 'Vegetation', 'LandUse']), geometry: 'LightweightMassOnRelief' })
    ).toEqual({
      path: 'C:\\Synthetic\\plateau',
      tileIds: ['53394611', '53394612'],
      mode: 'solids',
      documentId: 'doc-a',
      featureTypes: ['Building'],
      geometryMode: 'LightweightMassOnRelief'
    })
  })

  it('sends the previous request, without the new fields, to a host that reported nothing', () => {
    const previous = { path: 'C:\\Synthetic\\plateau', tileIds: ['53394611', '53394612'], mode: 'solids', documentId: 'doc-a' }
    expect(buildLocalImportRequest({ ...base, mode: 'solids', context: null, unchecked: new Set(['Road']), geometry: 'DetailedDirectShape' })).toEqual(previous)
    const bare = readSelectionContext(hostContext({ featureTypes: [], geometryModes: [] }), 'doc-a')
    expect(buildLocalImportRequest({ ...base, mode: 'solids', context: bare, unchecked: new Set(), geometry: null })).toEqual(previous)
  })

  it('sends only the field the host reported a capability for', () => {
    const featuresOnly = readSelectionContext(hostContext({ geometryModes: [] }), 'doc-a')
    const request = buildLocalImportRequest({ ...base, mode: 'solids', context: featuresOnly, unchecked: new Set(['LandUse']), geometry: 'DetailedDirectShape' })
    expect(request).toEqual({ ...base, mode: 'solids', featureTypes: ['Building', 'Bridge', 'Road', 'Sidewalk', 'Vegetation'] })
    expect('geometryMode' in request).toBe(false)
  })

  it('never sends the solids controls with the DXF output', () => {
    const request = buildLocalImportRequest({ ...base, mode: 'dxf', context, unchecked: new Set(['Road']), geometry: 'DetailedDirectShape' })
    expect(request).toEqual({ path: 'C:\\Synthetic\\plateau', tileIds: ['53394611', '53394612'], mode: 'dxf', documentId: 'doc-a' })
  })

  it('never sends controls read for another document', () => {
    const request = buildLocalImportRequest({ ...base, documentId: 'doc-b', mode: 'solids', context, unchecked: new Set(), geometry: null })
    expect(request).toEqual({ path: 'C:\\Synthetic\\plateau', tileIds: ['53394611', '53394612'], mode: 'solids', documentId: 'doc-b' })
  })
})

describe('listedFileSize', () => {
  const tiles = [
    { id: 'a', fileSize: 1_048_576 },
    { id: 'b', fileSize: 2_097_152 },
    { id: 'c', fileSize: 0 },
    { id: 'd' },
    { id: 'e', fileSize: null },
    { id: 'f', fileSize: '900' },
    { id: 'g', fileSize: Number.NaN },
    { id: 'h', fileSize: -4 }
  ]

  it('adds only sizes that were measured and counts the rest as unknown, not as zero', () => {
    expect(listedFileSize(tiles, new Set(['a', 'b']))).toEqual({ bytes: 3_145_728, measured: 2, unknown: 0 })
    expect(listedFileSize(tiles, new Set(['a', 'c', 'd', 'e', 'f', 'g', 'h']))).toEqual({ bytes: 1_048_576, measured: 1, unknown: 6 })
    expect(listedFileSize(tiles, new Set(['d']))).toEqual({ bytes: 0, measured: 0, unknown: 1 })
    expect(listedFileSize(tiles, new Set())).toEqual({ bytes: 0, measured: 0, unknown: 0 })
  })
})

describe('formatFileSize', () => {
  it('writes bytes in the largest unit that keeps the figure readable', () => {
    expect(formatFileSize(512)).toBe('512 B')
    expect(formatFileSize(2048)).toBe('2 KB')
    expect(formatFileSize(3_145_728)).toBe('3.0 MB')
    expect(formatFileSize(1_610_612_736)).toBe('1.50 GB')
  })
})
