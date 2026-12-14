import { beforeEach, describe, expect, it, vi } from 'vitest'
import { get } from 'svelte/store'
import { createFakeBridge, settle } from './fakeBridge'

let bridge: ReturnType<typeof createFakeBridge>

async function load() {
  vi.resetModules()
  bridge = createFakeBridge()
  vi.doMock('$lib/bridge/rpc', async (original) => ({
    ...(await original<typeof import('$lib/bridge/rpc')>()),
    request: bridge.request,
    on: bridge.on
  }))
  const rpc = await import('$lib/bridge/rpc')
  const snapshots = await import('../snapshot')
  const heights = await import('../heightDatum')
  return { ...heights, snapshots, BridgeError: rpc.BridgeError }
}

function project(documentId: string, revision: number, height: Record<string, unknown> = {}) {
  return { state: 'active', documentId, revision, title: `${documentId}.rvt`, crsEpsg: 6677, verticalDatumEpsg: 6695, ...height }
}

describe('what the project says about heights', () => {
  let mod: Awaited<ReturnType<typeof load>>
  beforeEach(async () => {
    mod = await load()
  })

  it('reads the five states from the snapshot', () => {
    expect(mod.reviewHeightDatum({ state: 'none', revision: 3 })).toEqual({ kind: 'noProject' })
    expect(mod.reviewHeightDatum(project('doc-a', 1))).toEqual({ kind: 'noFrame', previous: null })
    expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumAnswer: 'TP', heightDatumStale: true }))).toEqual({ kind: 'noFrame', previous: 'TP' })
    expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa' }))).toEqual({ kind: 'unanswered', frame: 'hdf1:aa' })
    expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'notTp', heightDatumStale: true }))).toEqual({
      kind: 'stale',
      frame: 'hdf1:aa',
      previous: 'notTp'
    })
    expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: false }))).toEqual({
      kind: 'answered',
      frame: 'hdf1:aa',
      answer: 'TP'
    })
    expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'notTp', heightDatumStale: false }))).toEqual({
      kind: 'answered',
      frame: 'hdf1:aa',
      answer: 'notTp'
    })
  })

  it('never reads an answer out of the vertical EPSG, an unknown value or a missing stale flag', () => {
    // A T.P. vertical datum code alone is no answer.
    expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa', verticalDatumEpsg: 6695 })).kind).toBe('unanswered')
    for (const answer of ['tp', 'unknown', 'ellipsoid', '', ' TP', 1, true, null]) {
      expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: answer, heightDatumStale: false })).kind).toBe('unanswered')
    }
    // An answer without an explicit "not stale" does not count as current.
    for (const stale of [undefined, null, 'false', 0]) {
      expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: stale })).kind).toBe('stale')
    }
    for (const frame of ['', '   ', null, 7]) {
      expect(mod.reviewHeightDatum(project('doc-a', 1, { heightDatumFrame: frame, heightDatumAnswer: 'TP', heightDatumStale: false })).kind).toBe('noFrame')
    }
  })

  it('sends TP only for a current, verified yes and unknown for everything else', () => {
    const tp = { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: false }
    expect(mod.exportHeightDatum(project('doc-a', 1, tp))).toBe('TP')
    expect(mod.exportHeightDatum(project('doc-a', 1, { ...tp, heightDatumAnswer: 'notTp' }))).toBe('unknown')
    expect(mod.exportHeightDatum(project('doc-a', 1, { ...tp, heightDatumStale: true }))).toBe('unknown')
    expect(mod.exportHeightDatum(project('doc-a', 1, { ...tp, heightDatumStale: undefined }))).toBe('unknown')
    expect(mod.exportHeightDatum(project('doc-a', 1, { ...tp, heightDatumFrame: null }))).toBe('unknown')
    expect(mod.exportHeightDatum(project('doc-a', 1, { heightDatumFrame: 'hdf1:aa' }))).toBe('unknown')
    expect(mod.exportHeightDatum(project('doc-a', 1))).toBe('unknown')
    expect(mod.exportHeightDatum({ state: 'none', revision: 0 })).toBe('unknown')
    expect(mod.exportHeightDatum({ ...project('doc-a', 1, tp), state: 'none' })).toBe('unknown')
  })
})

describe('confirming the height answer', () => {
  let mod: Awaited<ReturnType<typeof load>>
  const reviewed = { documentId: 'doc-a', revision: 4, heightDatumFrame: 'hdf1:aa' }
  beforeEach(async () => {
    mod = await load()
    mod.snapshots.projectSnapshot.set(project('doc-a', 4, { heightDatumFrame: 'hdf1:aa' }))
  })

  it('sends the reviewed document, revision and frame with the answer, and shows the snapshot Revit returns', async () => {
    const run = mod.confirmHeightDatum(reviewed, 'TP')
    const sent = bridge.take('project.confirmHeightDatum')
    expect(sent.payload).toEqual({ documentId: 'doc-a', revision: 4, heightDatumFrame: 'hdf1:aa', answer: 'TP' })

    // Giving the model its ID changes the frame; the returned snapshot is what counts.
    sent.resolve(project('doc-a', 5, { heightDatumFrame: 'hdf1:bb', heightDatumAnswer: 'TP', heightDatumStale: false }))
    expect(await run).toEqual({ kind: 'saved', answer: 'TP' })
    expect(get(mod.snapshots.projectSnapshot)).toMatchObject({ revision: 5, heightDatumFrame: 'hdf1:bb', heightDatumAnswer: 'TP' })
    expect(mod.exportHeightDatum(get(mod.snapshots.projectSnapshot))).toBe('TP')
  })

  it('keeps an explicit no as its own answer', async () => {
    const run = mod.confirmHeightDatum(reviewed, 'notTp')
    const sent = bridge.take('project.confirmHeightDatum')
    expect(sent.payload.answer).toBe('notTp')
    sent.resolve(project('doc-a', 5, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'notTp', heightDatumStale: false }))
    expect(await run).toEqual({ kind: 'saved', answer: 'notTp' })
    expect(mod.reviewHeightDatum(get(mod.snapshots.projectSnapshot))).toEqual({ kind: 'answered', frame: 'hdf1:aa', answer: 'notTp' })
    expect(mod.exportHeightDatum(get(mod.snapshots.projectSnapshot))).toBe('unknown')
  })

  it('reports a stale refusal with Revit\'s words, changes nothing and reads the project again', async () => {
    const run = mod.confirmHeightDatum(reviewed, 'TP')
    bridge.take('project.confirmHeightDatum').reject(new mod.BridgeError('HEIGHT_DATUM_REVIEW_STALE', 'The project changed after you reviewed it.'))
    expect(await run).toEqual({ kind: 'refused', code: 'HEIGHT_DATUM_REVIEW_STALE', message: 'The project changed after you reviewed it.', reviewAgain: true })
    expect(get(mod.snapshots.projectSnapshot).heightDatumAnswer).toBeUndefined()
    expect(bridge.sent('project.getSnapshot')).toBe(1)
  })

  it('tells the refusals that need a new review from the ones that do not', async () => {
    const expectations: [string, boolean][] = [
      ['HEIGHT_DATUM_DOCUMENT_CHANGED', true],
      ['HEIGHT_DATUM_FRAME_UNAVAILABLE', true],
      ['HEIGHT_DATUM_CRS_INCOMPATIBLE', false],
      ['HEIGHT_DATUM_WRITE_FAILED', false],
      ['HEIGHT_DATUM_ANSWER_INVALID', false]
    ]
    for (const [code, reviewAgain] of expectations) {
      const run = mod.confirmHeightDatum(reviewed, 'TP')
      bridge.take('project.confirmHeightDatum').reject(new mod.BridgeError(code, 'refused'))
      expect(await run, code).toEqual({ kind: 'refused', code, message: 'refused', reviewAgain })
    }
  })

  it('does not claim a save after a failure it cannot explain, and reads the project again', async () => {
    const run = mod.confirmHeightDatum(reviewed, 'TP')
    bridge.take('project.confirmHeightDatum').reject(new mod.BridgeError('TIMEOUT', 'Request timed out'))
    expect(await run).toEqual({ kind: 'failed', message: 'Request timed out' })
    expect(bridge.sent('project.getSnapshot')).toBe(1)
  })

  it('does not claim a save when the returned snapshot does not hold the answer', async () => {
    for (const reply of [
      project('doc-a', 5, { heightDatumFrame: 'hdf1:aa' }),
      project('doc-a', 5, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'notTp', heightDatumStale: false }),
      project('doc-a', 5, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: true }),
      project('doc-b', 5, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: false }),
      { state: 'none', revision: 5 },
      null
    ]) {
      const run = mod.confirmHeightDatum(reviewed, 'TP')
      bridge.take('project.confirmHeightDatum').resolve(reply)
      expect(await run).toEqual({ kind: 'failed', message: '' })
      expect(mod.exportHeightDatum(get(mod.snapshots.projectSnapshot))).toBe('unknown')
      mod.snapshots.projectSnapshot.set(project('doc-a', 4, { heightDatumFrame: 'hdf1:aa' }))
    }
  })

  it('drops a reply that arrives after another project became active, saved or refused', async () => {
    const off = mod.snapshots.watchProjectSnapshot()
    const saved = mod.confirmHeightDatum(reviewed, 'TP')
    const refused = mod.confirmHeightDatum(reviewed, 'TP')
    const first = bridge.take('project.confirmHeightDatum')
    const second = bridge.take('project.confirmHeightDatum')

    bridge.emit('document.changed', { documentId: 'doc-b', documentTitle: 'B.rvt' })
    bridge.take('project.getSnapshot').resolve(project('doc-b', 9, { heightDatumFrame: 'hdf1:zz' }))
    await settle()

    first.resolve(project('doc-a', 5, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: false }))
    second.reject(new mod.BridgeError('HEIGHT_DATUM_DOCUMENT_CHANGED', 'A different Revit project is active.'))
    expect(await saved).toEqual({ kind: 'superseded' })
    expect(await refused).toEqual({ kind: 'superseded' })

    // Project B keeps its own, unanswered state; nothing of A is shown or sent.
    expect(get(mod.snapshots.projectSnapshot)).toMatchObject({ documentId: 'doc-b', revision: 9 })
    expect(mod.reviewHeightDatum(get(mod.snapshots.projectSnapshot))).toEqual({ kind: 'unanswered', frame: 'hdf1:zz' })
    expect(mod.exportHeightDatum(get(mod.snapshots.projectSnapshot))).toBe('unknown')
    expect(bridge.sent('project.getSnapshot')).toBe(0)
    off()
  })

  it('never lets an older returned snapshot replace a newer one already shown', async () => {
    const run = mod.confirmHeightDatum(reviewed, 'TP')
    const sent = bridge.take('project.confirmHeightDatum')
    // The model moved on (revision 8, new placement) before the reply landed.
    mod.snapshots.projectSnapshot.set(project('doc-a', 8, { heightDatumFrame: 'hdf1:cc', heightDatumAnswer: 'TP', heightDatumStale: true }))
    sent.resolve(project('doc-a', 5, { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: false }))
    expect(await run).toEqual({ kind: 'saved', answer: 'TP' })
    expect(get(mod.snapshots.projectSnapshot)).toMatchObject({ revision: 8, heightDatumStale: true })
    expect(mod.exportHeightDatum(get(mod.snapshots.projectSnapshot))).toBe('unknown')
    expect(bridge.sent('project.getSnapshot')).toBe(1)
  })
})
