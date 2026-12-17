import { describe, expect, it } from 'vitest'
import { importedMeshes, parsePartition } from '../partitions'

const clay = { contextId: 'local', layer: 'sidewalk', partition: '53394611/200m/-1_2' }
const local = { contextId: 'local', layer: 'dxf', partition: 'grid:533946|shared' }
const online = { contextId: 'online', layer: 'dxf', partition: 'grid:53394611-13101|shared' }
const ground = { contextId: 'terrain', layer: 'ground', partition: 'project' }

describe('inventory partitions', () => {
  it('reads only the information written by each importer', () => {
    expect(parsePartition(clay)).toEqual({ kind: 'clay', meshId: '53394611', feature: 'Sidewalk' })
    expect(parsePartition({ ...clay, partition: '53394611/200m/0_0', layer: 'landUse' })?.kind).toBe('clay')
    expect(parsePartition(local)).toEqual({ kind: 'local', meshId: '533946' })
    expect(parsePartition({ ...local, partition: 'grid:53394611|view:1234abcd' })).toEqual({ kind: 'local', meshId: '53394611' })
    expect(parsePartition(online)).toEqual({ kind: 'online', meshId: '53394611', areaCode: '13101' })
    expect(parsePartition(ground)).toEqual({ kind: 'ground' })
    expect([...importedMeshes([clay, local, ground, online])]).toEqual(['53394611', '533946'])
  })

  it.each([{ ...online, contextId: 'local' }, { ...local, contextId: 'online' }, { ...clay, layer: 'unknown' },
    { ...ground, partition: '53394611' }, { ...clay, partition: '53394611/100m/0_0' }, { ...local, partition: 'grid:123|shared' }])(
    'never guesses an extent for %o', entry => expect(parsePartition(entry)).toBeNull())
})
