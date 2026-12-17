import { beforeEach, describe, expect, it, vi } from 'vitest'
import { get } from 'svelte/store'
import { installWebView, type WebView } from '$lib/project/__tests__/webview'
import { applyPreset } from '../presets'
import { FEATURE_TYPES, SOLID_GEOMETRIES, readSelectionContext } from '../selection'

const selection = () => ({ documentId: 'doc', sourceMode: 'online' as const, folderPath: '', selectedTiles: ['53394611'],
  areaSelections: ['13101', '13102'].map(areaCode => ({ areaCode, gridIds: ['53394611'] })) })

describe('context stage runner', () => {
  let web: WebView
  let jobs: typeof import('../contextJob')
  const status = () => get(jobs.contextJob)!.outcomes.map(o => o.status)
  const plan = () => jobs.buildRunPlan(selection(), applyPreset('detailed', 'online'), null)
  const flush = () => new Promise(resolve => setTimeout(resolve, 0))
  async function verify(doc = 'doc', crs: number | null = 6677, status = 'ready') {
    web.reply(web.next('georeference.getCurrentState'), { documentId: doc, storedCrsEpsgCode: crs })
    web.reply(web.next('readiness.getStatus'), { exportReadiness: { status } })
    await flush()
  }
  async function begin(jobId: string, method = 'plateau.onlineImport') {
    await verify()
    web.reply(web.next(method), { jobId })
    await flush()
  }
  const complete = (jobId: string) => web.event('job.completed', { jobId, result: { summary: 'host summary', warnings: ['host warning'] } })

  beforeEach(async () => {
    vi.resetModules()
    web = installWebView()
    jobs = await import('../contextJob')
  })

  it('deep freezes border municipalities, serialized choices and restricted terrain payloads', () => {
    const source = selection()
    const options = applyPreset('detailed', 'online')
    options.geoid = 35
    const run = jobs.buildRunPlan(source, options, null)
    source.areaSelections[0].gridIds.pop()
    options.categories.clear()
    expect(Object.isFrozen(run.stages[0].payload)).toBe(true)
    expect(Object.isFrozen(run.areaSelections[0].gridIds)).toBe(true)
    expect(run.stages[0].payload).toMatchObject({ areaSelections: selection().areaSelections, mode: 'solids', categories: ['buildings'] })
    expect(run.stages[1].payload).toMatchObject({ mode: 'dxf', categories: ['buildings', 'roads', 'landuse'] })
    expect(run.stages[2].payload).toEqual({ source: 'gsi', documentId: 'doc', radiusMeters: 250, gridSpacingMeters: 10 })
    options.radius = 3001
    expect(() => jobs.buildRunPlan(source, options, null)).toThrow(RangeError)
  })

  it('never adds local solids fields to a bundled DXF', () => {
    const context = readSelectionContext({ documentId: 'doc', featureTypes: FEATURE_TYPES, geometryModes: SOLID_GEOMETRIES }, 'doc')
    const run = jobs.buildRunPlan({ ...selection(), sourceMode: 'local', folderPath: 'synthetic' }, applyPreset('detailed', 'local', true), context)
    expect(run.stages[0].payload).toMatchObject({ geometryMode: 'DetailedDirectShape', featureTypes: ['Building'] })
    expect(run.stages[1].payload).toEqual({ path: 'synthetic', documentId: 'doc', mode: 'dxf', tileIds: ['53394611'] })
    expect(run.stages[2].payload).toMatchObject({ source: 'local', path: 'synthetic', tileIds: ['53394611'] })
  })

  it('waits for the real terminal result after a late cancel loses to commit', async () => {
    const done = jobs.startContextImport(plan())
    await begin('a')
    jobs.cancelContextImport()
    expect(web.next('job.cancel').payload).toEqual({ jobId: 'a' })
    expect(get(jobs.contextJob)?.running).toBe(true)
    complete('a')
    await done
    expect(status()).toEqual(['succeeded', 'not-started', 'not-started'])
    expect(get(jobs.contextJob)?.outcomes[0].result).toEqual({ summary: 'host summary', warnings: ['host warning'] })
  })

  it('latches cancel while rechecking the next stage with no active handle', async () => {
    const done = jobs.startContextImport(plan())
    await begin('a')
    complete('a')
    await flush()
    jobs.cancelContextImport()
    await verify('other')
    await done
    expect(web.sent('plateau.onlineImport')).toHaveLength(1)
    expect(web.sent('job.cancel')).toHaveLength(0)
    expect(status()).toEqual(['succeeded', 'not-started', 'not-started'])
  })

  it('preserves incomplete rollback detail and retries only the remaining stages after revalidation', async () => {
    const done = jobs.startContextImport(plan())
    await begin('a')
    complete('a')
    await flush()
    await begin('b')
    web.event('job.failed', { jobId: 'b', error: 'Rollback incomplete. Files kept.' })
    await done
    expect(status()).toEqual(['succeeded', 'failed', 'not-started'])
    expect(get(jobs.contextJob)?.outcomes[1].error).toBe('Rollback incomplete. Files kept.')
    expect(jobs.retryContextImport('other')).toBeUndefined()
    const retry = jobs.retryContextImport('doc')
    expect(web.sent('plateau.onlineImport')).toHaveLength(2)
    await begin('c')
    expect(web.sent('plateau.onlineImport')[2].payload).toEqual(web.sent('plateau.onlineImport')[1].payload)
    complete('c')
    await flush()
    await begin('d', 'plateau.importGround')
    complete('d')
    await retry
    expect(status()).toEqual(['succeeded', 'succeeded', 'succeeded'])
  })

  it.each([['other', 6677, 'ready'], ['doc', null, 'ready'], ['doc', 6677, 'blocked']] as const)('refuses an unready next stage: %s %s %s', async (id, crs, state) => {
    const done = jobs.startContextImport(plan())
    await begin('a')
    complete('a')
    await flush()
    await verify(id, crs, state)
    await done
    expect(status()).toEqual(['succeeded', 'failed', 'not-started'])
    expect(web.sent('plateau.onlineImport')).toHaveLength(1)
  })

  it('resets the draft on switch, suppresses late progress and leaves prior results tagged to the old project', async () => {
    const { contextDraft, newDraft } = await import('../contextDraft')
    contextDraft.set(newDraft('doc', 'online'))
    const done = jobs.startContextImport(plan())
    await begin('a')
    complete('a')
    await flush()
    await begin('b')
    web.event('document.changed', { documentId: 'other' })
    web.event('job.progress', { jobId: 'b', message: 'stale' })
    expect(get(contextDraft)).toEqual(newDraft('other'))
    expect(get(jobs.contextJob)?.outcomes[1].progress).toBeUndefined()
    expect(web.next('job.cancel').payload).toEqual({ jobId: 'b' })
    web.event('job.failed', { jobId: 'b', cancelled: true, error: 'cancelled' })
    await done
    expect(status()).toEqual(['succeeded', 'cancelled', 'not-started'])
    expect(get(jobs.contextJob)?.plan.documentId).toBe('doc')
  })
})
