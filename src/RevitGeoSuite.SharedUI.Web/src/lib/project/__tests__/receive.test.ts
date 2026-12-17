import { describe, expect, it } from 'vitest'
import { ALL_PARTS, actionLabel, comparisonRows, contextNote, countByAction, gateFromRefusal, gatesInScope, preservationReasonLabel, receiveOptions, withGate, type Gate, type GateScope } from '../receive'

const t = (_key: string, fallback?: string) => fallback ?? ''

describe('receive authorizations', () => {
  it('opts in only for an explicit boolean true', () => {
    expect(receiveOptions('m', ALL_PARTS, [], false)).not.toHaveProperty('allowPlannedDeletions')
    expect(receiveOptions('m', ALL_PARTS, [], true)).toHaveProperty('allowPlannedDeletions', true)
  })

  it('groups all preservation reasons and retains unfamiliar codes', () => {
    const groups = {
      Scope: ['incomplete-scope'], Stream: ['missing-stream-baseline', 'unverified-stream-identity', 'ambiguous-stream-identity'],
      Sequence: ['non-monotonic-seq'], Suppressed: ['suppressed'], RevitLevel: ['revit-stewarded-level'],
      OutOfScopeKind: ['out-of-scope-kind'], Missing: ['already-missing', 'partial-composite-missing'],
      Ownership: ['ownership-mismatch', 'ambiguous-binding-identity', 'binding-kind-mismatch'], Workshared: ['workshared-document'],
      Protected: ['pinned', 'in-group', 'in-design-option'], UnverifiedEdit: ['unverified-edit-state'], UserModified: ['user-modified'],
      HasDependent: ['has-active-dependent', 'has-protected-dependent']
    }
    for (const [group, codes] of Object.entries(groups)) {
      for (const code of codes) expect(preservationReasonLabel(code, key => key)).toBe(`Sync.Review.Preserved.Reason.${group}`)
    }
    expect(preservationReasonLabel('future', t)).toBe('future')
  })

  it.each([
    ["Populated document has no bound stationUuid; adopting station 'A' (u) requires explicit AllowProjectAdoption authorization.", 'allowProjectAdoption'],
    ['Existing document projected CRS EPSG:6677 differs from manifest EPSG:6676. Changing projected CRS requires explicit AllowCrsChange authorization.', 'allowCrsChange'],
    ["Matched level '1F' already has populated level_id 'a' (incoming: 'b'). Overwriting populated level metadata requires AllowLevelMetadataOverwrite.", 'allowLevelMetadataOverwrite'],
    ['Incoming anchor (revision 4) differs from adopted placement (dx=1). Re-anchoring requires explicit AllowReanchor authorization.', 'allowReanchor']
  ])('reads the authorization a refusal names: %s', (message, flag) => {
    expect(gateFromRefusal(message)).toBe(flag)
  })

  it('finds none in a hard stop or any other failure', () => {
    expect(gateFromRefusal("Manifest modelId 'x' does not match existing document ModelId 'y'. Refusing to overwrite or clone model identity.")).toBeNull()
    expect(gateFromRefusal('manifestPath is required.')).toBeNull()
    expect(gateFromRefusal('Disallowed by policy')).toBeNull()
  })

  it('sends an authorization only when it was granted', () => {
    const gates: Gate[] = [
      { flag: 'allowProjectAdoption', reason: 'r', granted: true },
      { flag: 'allowReanchor', reason: 'r', granted: false }
    ]
    expect(receiveOptions('m.json', { ...ALL_PARTS, context: false }, gates)).toEqual({
      manifestPath: 'm.json',
      includeSiteMapDxf: true,
      includeFloorGdbDxfs: true,
      includeContextBuildings3D: false,
      includeShellImport: true,
      includeVerticalImport: true,
      allowProjectAdoption: true
    })
  })

  it('asks again for an authorization Revit names a second time, and keeps the others', () => {
    const first = withGate([], 'allowProjectAdoption', 'why')
    expect(first).toEqual([{ flag: 'allowProjectAdoption', reason: 'why', granted: false }])
    const granted = first.map((gate) => ({ ...gate, granted: true }))
    expect(withGate(granted, 'allowCrsChange', 'crs')).toEqual([
      { flag: 'allowProjectAdoption', reason: 'why', granted: true },
      { flag: 'allowCrsChange', reason: 'crs', granted: false }
    ])
    expect(withGate(granted, 'allowProjectAdoption', 'again')[0]).toEqual({ flag: 'allowProjectAdoption', reason: 'again', granted: false })
  })
})

describe('the scope of receive authorizations', () => {
  const gates: Gate[] = [{ flag: 'allowReanchor', reason: 'r', granted: true }]
  const scope: GateScope = { manifestPath: 'm.json', documentId: 'doc-a', revision: 7 }

  it('keeps them for the bundle and project state they were given for', () => {
    expect(gatesInScope(gates, scope, { ...scope })).toEqual(gates)
  })

  it.each([
    ['another bundle', { ...scope, manifestPath: 'n.json' }],
    ['another document', { ...scope, documentId: 'doc-b' }],
    ['a later revision', { ...scope, revision: 8 }],
    ['no project', null]
  ])('holds none for %s', (_name, now) => {
    expect(gatesInScope(gates, scope, now)).toEqual([])
    expect(receiveOptions('m.json', ALL_PARTS, gatesInScope(gates, scope, now))).not.toHaveProperty('allowReanchor')
  })

  it('holds none that were never bound to a scope', () => {
    expect(gatesInScope(gates, null, scope)).toEqual([])
  })
})

describe('receive review words', () => {
  it('tells an empty bundle, which removes earlier context buildings, from a part left out, which keeps them', () => {
    expect(actionLabel('SkipEmpty', t)).toBe('None to build in the bundle')
    expect(contextNote('SkipEmpty')).toMatchObject({ tone: 'warning', key: 'Sync.Review.Act.Context.Removes' })
    expect(actionLabel('SkipDisabled', t)).toBe('Not included')
    expect(contextNote('SkipDisabled')).toMatchObject({ tone: 'neutral', key: 'Sync.Review.Act.Context.Kept' })
    expect(contextNote('Create')).toBeNull()
    expect(contextNote('ReplaceExisting')).toBeNull()
    expect(contextNote('SomethingNew')).toBeNull()
  })

  it('shows an action this client does not know as Revit named it', () => {
    expect(actionLabel('CreateLevel', t)).toBe('Create')
    expect(actionLabel('SomethingNew', t)).toBe('SomethingNew')
  })

  it('counts actions in the order they first appear', () => {
    expect(countByAction([{ action: 'b' }, { action: 'a' }, { action: 'b' }])).toEqual([
      { action: 'b', count: 2 },
      { action: 'a', count: 1 }
    ])
  })

  it('compares what the project holds with what the bundle brings', () => {
    const project = { state: 'active', documentId: 'd', revision: 1, title: 'T', station: null, modelId: 'Model-A', crsEpsg: 6677, verticalDatumEpsg: null }
    const plan = { stationId: 'st-2', stationName: 'East', stationNameJa: '東', modelId: 'model-a', projectEpsg: 6676, verticalDatumEpsg: 6695, stationUuid: '', northReference: null, anchorRevision: 0 }
    const rows = comparisonRows(project, plan as never, t, 'english')
    const row = (id: string) => rows.find((entry) => entry.id === id)!

    expect(row('station')).toMatchObject({ existing: 'Not set', incoming: 'East (st-2)', change: 'new' })
    expect(row('model').change).toBe('same')
    expect(row('crs')).toMatchObject({ existing: 'EPSG:6677', incoming: 'EPSG:6676', change: 'changes' })
    expect(row('vertical')).toMatchObject({ existing: 'Not set', incoming: 'EPSG:6695', change: 'new' })
    // Anchor revision 0 is a value; an empty UUID and a null north reference are not.
    expect(row('anchor')).toMatchObject({ existing: 'Not reported by Revit', incoming: '0', change: null })
    expect(rows.some((entry) => entry.id === 'stationUuid' || entry.id === 'north')).toBe(false)
    expect(comparisonRows(project, plan as never, t, 'japanese')[0].incoming).toBe('東 (st-2)')
  })
})
