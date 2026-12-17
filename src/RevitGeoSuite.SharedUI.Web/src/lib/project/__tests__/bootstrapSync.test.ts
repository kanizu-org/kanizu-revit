import { beforeEach, describe, expect, it, vi } from 'vitest'
import { readable } from 'svelte/store'
import { createFakeBridge, settle, snapshot } from './fakeBridge'

let bridge: ReturnType<typeof createFakeBridge>

async function load() {
  vi.resetModules()
  bridge = createFakeBridge()
  vi.doMock('$lib/bridge/rpc', async (original) => ({
    ...(await original<typeof import('$lib/bridge/rpc')>()),
    request: bridge.request,
    on: bridge.on
  }))
  vi.doMock('$lib/i18n', () => ({ t: readable((key: string, fallback?: string) => `${key}|${fallback ?? ''}`) }))
  const rpc = await import('$lib/bridge/rpc')
  const sync = await import('../bootstrapSync')
  const snap = await import('../snapshot')
  return { rpc, sync, snap }
}

const original = { manifestPath: 'C:/bundle/kanizu-bootstrap.json', allowReanchor: false }
const plan = (documentId: string, revision: number, planId = 'plan-1') => ({ planId, documentId, revision, stationId: 'st', warnings: [] })

describe('bootstrap sync review client', () => {
  let m: Awaited<ReturnType<typeof load>>
  beforeEach(async () => {
    m = await load()
  })

  async function review(documentId = 'doc-a', revision = 7) {
    const pending = m.sync.reviewBootstrapSync(original)
    bridge.take('project.getSnapshot').resolve(snapshot(documentId, revision))
    await settle()
    const inspect = bridge.take('bootstrapSync.inspect')
    return { pending, inspect }
  }

  it('binds the inspection to the fresh snapshot and applies with the plan id', async () => {
    const { pending, inspect } = await review()
    expect(inspect.payload).toMatchObject({ manifestPath: 'C:/bundle/kanizu-bootstrap.json', documentId: 'doc-a', revision: 7, allowReanchor: false })
    inspect.resolve(plan('doc-a', 7))
    const reviewed = await pending
    expect(reviewed).toMatchObject({ kind: 'ok', value: { planId: 'plan-1', documentId: 'doc-a', revision: 7 } })
    if (reviewed.kind !== 'ok') return
    expect(m.sync.isReviewCurrent(reviewed.value)).toBe(true)

    const applying = m.sync.applyBootstrapSync(reviewed.value, original)
    const run = bridge.take('bootstrapSync.run')
    expect(run.payload).toEqual({ ...original, planId: 'plan-1', documentId: 'doc-a', revision: 7 })
    run.resolve({ succeeded: true })
    expect(await applying).toEqual({ kind: 'ok', value: { succeeded: true } })
  })

  it('displays a blocked cascade preview but never sends it to run', async () => {
    const { pending, inspect } = await review()
    inspect.resolve({ ...plan('doc-a', 7, ''), requiresPlannedDeletionsToApply: true })
    const preview = await pending
    expect(preview).toMatchObject({ kind: 'ok', value: { planId: '' } })
    if (preview.kind !== 'ok') return
    expect(m.sync.isPreviewCurrent(preview.value)).toBe(true)
    expect(m.sync.isReviewCurrent(preview.value)).toBe(false)
    expect(await m.sync.applyBootstrapSync(preview.value, original)).toMatchObject({ kind: 'refused', code: 'BOOTSTRAP_PLAN_EXPIRED' })
    expect(bridge.sent('bootstrapSync.run')).toBe(0)
  })

  it('inspects nothing when the choices were made for a project state that has passed', async () => {
    const pending = m.sync.reviewBootstrapSync({ ...original, allowReanchor: true }, { documentId: 'doc-a', revision: 7 })
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 8))

    expect(await pending).toMatchObject({ kind: 'refused', code: 'BOOTSTRAP_REVIEW_STALE' })
    expect(bridge.sent('bootstrapSync.inspect')).toBe(0)
  })

  it('inspects when the project is still in the state the choices were made for', async () => {
    const pending = m.sync.reviewBootstrapSync({ ...original, allowReanchor: true }, { documentId: 'doc-a', revision: 7 })
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 7))
    await settle()
    const inspect = bridge.take('bootstrapSync.inspect')
    expect(inspect.payload).toMatchObject({ allowReanchor: true, revision: 7 })
    inspect.resolve(plan('doc-a', 7))
    expect(await pending).toMatchObject({ kind: 'ok' })
  })

  it('drops an inspection that lands after the project switched', async () => {
    const off = m.snap.watchProjectSnapshot()
    const { pending, inspect } = await review('doc-a', 7)

    bridge.emit('document.changed', { documentId: 'doc-b', documentTitle: 'B.rvt' })
    inspect.resolve(plan('doc-a', 7))

    expect(await pending).toEqual({ kind: 'superseded' })
    off()
  })

  it('drops a late inspection as soon as the same model changes, before refresh returns', async () => {
    const off = m.snap.watchProjectSnapshot()
    const { pending, inspect } = await review()
    bridge.emit('project.changed', { documentId: 'doc-a', revision: 8 })
    inspect.resolve(plan('doc-a', 7))
    expect(await pending).toEqual({ kind: 'superseded' })
    off()
  })

  it('does not use an earlier reanchor choice when the options object changes', async () => {
    const options = { ...original, allowReanchor: true }
    const pending = m.sync.reviewBootstrapSync(options)
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 7))
    await settle()
    const inspect = bridge.take('bootstrapSync.inspect')
    expect(inspect.payload.allowReanchor).toBe(true)
    inspect.resolve(plan('doc-a', 7))
    const reviewed = await pending
    if (reviewed.kind !== 'ok') throw new Error('review failed')
    options.allowReanchor = false
    const outcome = m.sync.applyBootstrapSync(reviewed.value, options)
    expect(bridge.sent('bootstrapSync.run')).toBe(0)
    expect(await outcome).toMatchObject({ kind: 'refused', code: 'BOOTSTRAP_REVIEW_STALE' })
  })

  it('expires a review when another inspection starts even when it later fails', async () => {
    const first = await review()
    first.inspect.resolve(plan('doc-a', 7))
    const reviewed = await first.pending
    if (reviewed.kind !== 'ok') throw new Error('review failed')
    const next = await review()
    next.inspect.reject(new Error('unreadable manifest'))
    expect((await next.pending).kind).toBe('failed')
    expect(m.sync.isReviewCurrent(reviewed.value)).toBe(false)
    const outcome = m.sync.applyBootstrapSync(reviewed.value, original)
    expect(bridge.sent('bootstrapSync.run')).toBe(0)
    expect(await outcome).toMatchObject({ kind: 'refused', code: 'BOOTSTRAP_PLAN_EXPIRED' })
  })

  it('does not send another inspection while Revit is applying the reviewed plan', async () => {
    const first = await review()
    first.inspect.resolve(plan('doc-a', 7))
    const reviewed = await first.pending
    if (reviewed.kind !== 'ok') throw new Error('review failed')
    const applying = m.sync.applyBootstrapSync(reviewed.value, original)
    const run = bridge.take('bootstrapSync.run')
    const count = bridge.sent('project.getSnapshot')
    const late = m.sync.reviewBootstrapSync(original)
    await settle()
    expect(bridge.sent('project.getSnapshot')).toBe(count)
    expect(await late).toEqual({ kind: 'superseded' })
    run.resolve({ succeeded: true })
    expect((await applying).kind).toBe('ok')
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 8))
    await settle()
    const next = await review('doc-a', 8)
    next.inspect.resolve(plan('doc-a', 8, 'plan-2'))
    expect((await next.pending).kind).toBe('ok')
  })

  it('ignores a completed apply for the previous document', async () => {
    const off = m.snap.watchProjectSnapshot()
    const first = await review()
    first.inspect.resolve(plan('doc-a', 7))
    const reviewed = await first.pending
    if (reviewed.kind !== 'ok') throw new Error('review failed')
    const pending = m.sync.applyBootstrapSync(reviewed.value, original)
    const run = bridge.take('bootstrapSync.run')
    bridge.emit('document.changed', { documentId: 'doc-b' })
    run.resolve({ succeeded: true })
    expect(await pending).toEqual({ kind: 'superseded' })
    off()
  })

  it('lets only the newest review land', async () => {
    const first = await review('doc-a', 7)
    const second = await review('doc-a', 8)

    first.inspect.resolve(plan('doc-a', 7, 'plan-old'))
    second.inspect.resolve(plan('doc-a', 8, 'plan-new'))

    expect(await first.pending).toEqual({ kind: 'superseded' })
    expect(await second.pending).toMatchObject({ kind: 'ok', value: { planId: 'plan-new' } })
  })

  it('reports host refusals by code in the UI language and other failures as text', async () => {
    const { pending, inspect } = await review()
    inspect.reject(new m.rpc.BridgeError('BOOTSTRAP_REVIEW_STALE', 'host text'))
    expect(await pending).toEqual({ kind: 'refused', code: 'BOOTSTRAP_REVIEW_STALE', message: 'BootstrapReview.StaleReview|host text' })

    const again = await review()
    again.inspect.reject(new m.rpc.BridgeError('HANDLER_ERROR', 'manifestPath is required.'))
    expect(await again.pending).toEqual({ kind: 'failed', message: 'manifestPath is required.' })
  })

  it.each(['BOOTSTRAP_DOCUMENT_CHANGED', 'BOOTSTRAP_SOURCE_CHANGED', 'BOOTSTRAP_PLAN_EXPIRED'])(
    'maps the %s run refusal to its text',
    async (code) => {
      const { pending, inspect } = await review()
      inspect.resolve(plan('doc-a', 7))
      const reviewed = await pending
      if (reviewed.kind !== 'ok') throw new Error('review failed')

      const applying = m.sync.applyBootstrapSync(reviewed.value, original)
      bridge.take('bootstrapSync.run').reject(new m.rpc.BridgeError(code, 'host'))
      const outcome = await applying
      expect(outcome).toMatchObject({ kind: 'refused', code })
      expect(outcome.kind === 'refused' && outcome.message.startsWith('BootstrapReview.')).toBe(true)
    }
  )

  it('refuses to apply a review of another project without asking Revit', async () => {
    const off = m.snap.watchProjectSnapshot()
    const { pending, inspect } = await review('doc-a', 7)
    inspect.resolve(plan('doc-a', 7))
    const reviewed = await pending
    if (reviewed.kind !== 'ok') throw new Error('review failed')

    bridge.emit('document.changed', { documentId: 'doc-b', documentTitle: 'B.rvt' })
    expect(m.sync.isReviewCurrent(reviewed.value)).toBe(false)

    expect(await m.sync.applyBootstrapSync(reviewed.value, original)).toMatchObject({ kind: 'refused', code: 'BOOTSTRAP_DOCUMENT_CHANGED' })
    expect(bridge.sent('bootstrapSync.run')).toBe(0)
    off()
  })

  it('does not inspect when no project is open', async () => {
    const pending = m.sync.reviewBootstrapSync({ manifestPath: 'C:/bundle/kanizu-bootstrap.json' })
    bridge.take('project.getSnapshot').resolve(snapshot(null, 3))
    expect(await pending).toMatchObject({ kind: 'refused', code: 'BOOTSTRAP_DOCUMENT_CHANGED' })
    expect(bridge.sent('bootstrapSync.inspect')).toBe(0)
  })

  it('treats a review as out of date after an edit', async () => {
    const off = m.snap.watchProjectSnapshot()
    const { pending, inspect } = await review('doc-a', 7)
    inspect.resolve(plan('doc-a', 7))
    const reviewed = await pending
    if (reviewed.kind !== 'ok') throw new Error('review failed')

    bridge.emit('project.changed', { documentId: 'doc-a', revision: 8 })
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 8))
    await settle()

    expect(m.sync.isReviewCurrent(reviewed.value)).toBe(false)
    off()
  })
})
