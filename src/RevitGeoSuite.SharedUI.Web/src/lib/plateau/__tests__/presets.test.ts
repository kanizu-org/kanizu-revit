import { describe, expect, it } from 'vitest'
import { applyPreset, budgetRemedies, computeContextOverlap, partialDxf } from '../presets'
import { maxRadius, validRadius } from '../radius'
import { FEATURE_TYPES, SOLID_GEOMETRIES, readSelectionContext, resolveSolidsChoice } from '../selection'

describe('context presets', () => {
  it('starts at 250 m with buildings and linked linework; retains every local theme for custom choices', () => {
    const station = applyPreset('station', 'local', true, 1000)
    const context = readSelectionContext({ documentId: 'a', featureTypes: FEATURE_TYPES, geometryModes: SOLID_GEOMETRIES }, 'a')!
    expect(context.featureTypes).toHaveLength(10)
    expect(context.featureTypes).toContain('Sidewalk')
    expect(station).toMatchObject({ radius: 250, solids: true, dxf: true, ground: false })
    expect(resolveSolidsChoice(context, station.unchecked, station.geometry)).toEqual({ featureTypes: ['Building'], geometry: 'LightweightExtrusion' })
    expect(applyPreset('station', 'online').solids).toBe(true)
  })

  it('keeps the chosen radius for the other presets, prefers available local DEM and warns only for partial online layers', () => {
    expect(applyPreset('plan', 'local', false, 500)).toMatchObject({ radius: 500, solids: false, dxf: true, ground: false })
    expect(applyPreset('detailed', 'local', true)).toMatchObject({ geometry: 'DetailedDirectShape', terrain: 'local', ground: true })
    expect(applyPreset('detailed', 'local').terrain).toBe('gsi')
    expect(applyPreset('detailed', 'online', true).terrain).toBe('gsi')
    const underground = applyPreset('underground', 'online')
    expect([...underground.categories]).toEqual(['buildings', 'roads'])
    expect(partialDxf(underground, 'local')).toBe(false)
    expect(partialDxf(underground, 'online')).toBe(true)
    expect(partialDxf(applyPreset('plan', 'online'), 'online')).toBe(false)
  })

  it('caps GSI at 3,000 m and offers only actionable budget remedies', () => {
    expect(maxRadius(true)).toBe(3000)
    expect(validRadius(3000, true)).toBe(true)
    for (const invalid of [NaN, 49, 3001, 5000]) expect(validRadius(invalid, true)).toBe(false)
    expect(validRadius(5000, false)).toBe(true)
    expect(budgetRemedies(17, 0, applyPreset('station', 'local'))).toEqual(['area', 'plan'])
    expect(budgetRemedies(2, 300_000_000, applyPreset('plan', 'local'))).toEqual(['area'])
  })

  it('reports overlap without claiming a replacement or locating legacy elements', () => {
    const entry = { contextId: 'local', layer: 'dxf', partition: 'grid:53394611|shared', status: 'original', isProtected: false }
    const inventory = { entries: [entry, { ...entry, status: 'copy' }, { ...entry, partition: '', status: 'unreadable' }], legacyCount: 12 }
    expect(computeContextOverlap(['53394611', '53394612'], inventory)).toEqual({
      newMeshes: ['53394612'], overlaps: ['53394611'], protectedEntries: 2, legacyCount: 12
    })
  })
})
