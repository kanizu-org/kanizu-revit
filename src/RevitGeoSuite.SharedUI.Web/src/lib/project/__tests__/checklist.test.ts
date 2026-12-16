import { describe, expect, it } from 'vitest'
import { HEIGHT_DATUM_ANCHOR, buildChecklist, describeOutcome, nextStep } from '../checklist'
import type { Problem } from '$lib/shell/readiness'

const t = (_key: string, fallback?: string) => fallback ?? ''
const project = (overrides: Record<string, unknown> = {}) => ({
  state: 'active',
  documentId: 'doc-a',
  revision: 1,
  title: 'Station.rvt',
  station: { id: 'st-1', name: null },
  crsEpsg: 6677,
  verticalDatumEpsg: null,
  templateStatus: 'current',
  ...overrides
})
const TP = { heightDatumFrame: 'hdf1:aa', heightDatumAnswer: 'TP', heightDatumStale: false }
const states = (steps: ReturnType<typeof buildChecklist>) => Object.fromEntries(steps.map((step) => [step.id, step.state]))

describe('project checklist', () => {
  it('is empty without a project', () => {
    expect(buildChecklist({ state: 'none', revision: 0 }, [], null, t)).toEqual([])
  })

  it('is done when Revit reports every step and nothing waits', () => {
    const steps = buildChecklist(project(TP), [], { count: 0, path: '' }, t)
    expect(states(steps)).toEqual({ station: 'done', coordinates: 'done', heights: 'done', standard: 'done', sync: 'done' })
    expect(steps[0].detail).toBe('st-1')
    expect(steps[1].note).toContain('Vertical datum not recorded')
    expect(nextStep(steps)).toBeNull()
  })

  it('names the round-trip state Revit reports when no GDB edit waits', () => {
    const hints: Record<string, string> = { 'RoundTrip.RevitAhead.Hint': 'A new export waits for the GDB.' }
    const withHints = (key: string, fallback?: string) => hints[key] ?? fallback ?? ''
    const note = (syncState: string | null) => buildChecklist(project({ ...TP, syncState }), [], { count: 0, path: '' }, withHints)[4].note
    expect(note('revitAhead')).toBe('Revit ahead: A new export waits for the GDB.')
    expect(note('inSync')).toBe('In sync')
    expect(note(null)).toContain('holds no export of this model yet')
  })

  it('sends a georeference error to the place it is fixed', () => {
    const problems: Problem[] = [
      { code: 'stale-mesh', severity: 'warning', message: 'warn', target: { route: '/georeference', step: 'review' } },
      { code: 'outside-japan-range', severity: 'error', message: 'The origin is outside Japan.', target: { route: '/georeference', step: 'review' } }
    ]
    const coordinates = buildChecklist(project(), problems, { count: 0, path: '' }, t)[1]
    expect(coordinates).toMatchObject({ state: 'attention', note: 'The origin is outside Japan.' })
    expect(coordinates.action).toMatchObject({ route: '/georeference', target: { route: '/georeference', step: 'review' } })
  })

  it.each([
    ['notSetUp', 'todo', 'Set up the model'],
    ['updateAvailable', 'attention', 'Update the model'],
    ['unsupported', 'attention', 'Update the model'],
    ['somethingNewer', 'unknown', 'Open GIS standard'],
    [null, 'unknown', 'Open GIS standard']
  ])('reads the GIS standard state %s as %s', (templateStatus, state, label) => {
    const standard = buildChecklist(project({ templateStatus }), [], { count: 0, path: '' }, t)[3]
    expect(standard.state).toBe(state)
    expect(standard.action).toEqual({ label, route: '/gis-standard' })
  })

  it('makes the first step that needs the user the next one', () => {
    const steps = buildChecklist(project({ station: null, templateStatus: 'notSetUp' }), [], { count: 2, path: '' }, t)
    expect(states(steps)).toEqual({ station: 'todo', coordinates: 'done', heights: 'unknown', standard: 'todo', sync: 'attention' })
    expect(nextStep(steps)?.id).toBe('station')
    expect(steps[4].action.route).toBe('/sync/review')
  })

  it('reads the height question from the answer Revit reports for the current placement, never from the vertical EPSG', () => {
    const heights = (overrides: Record<string, unknown>) =>
      buildChecklist(project({ verticalDatumEpsg: 6695, ...overrides }), [], { count: 0, path: '' }, t).find((step) => step.id === 'heights')!
    const here = { route: '/project', anchor: HEIGHT_DATUM_ANCHOR }

    const unanswered = heights({ heightDatumFrame: 'hdf1:aa' })
    expect(unanswered.state).toBe('todo')
    expect(unanswered.action).toEqual({ label: 'Answer below', ...here })

    const yes = heights(TP)
    expect(yes.state).toBe('done')
    expect(yes.detail).toContain('was set from T.P.')
    expect(yes.action).toEqual({ label: 'Show the answer', ...here })

    // An explicit no is an answer of its own: done, and worded differently from unanswered.
    const no = heights({ ...TP, heightDatumAnswer: 'notTp' })
    expect(no.state).toBe('done')
    expect(no.detail).toContain('not set from T.P.')
    expect(no.detail).not.toBe(unanswered.detail)

    const stale = heights({ ...TP, heightDatumStale: true })
    expect(stale.state).toBe('attention')
    expect(stale.detail).toContain('no longer applies')
    expect(stale.action).toEqual({ label: 'Answer below', ...here })

    // Without a frame the coordinates step is the one to do; this one is not claimed either way.
    const noFrame = heights({ heightDatumAnswer: 'TP', heightDatumStale: true })
    expect(noFrame.state).toBe('unknown')
    expect(noFrame.action).toEqual({ label: 'Open Georeference', route: '/georeference' })
  })

  it('makes an unanswered or stale height question the next step once coordinates are set', () => {
    expect(nextStep(buildChecklist(project({ heightDatumFrame: 'hdf1:aa' }), [], { count: 0, path: '' }, t))?.id).toBe('heights')
    expect(nextStep(buildChecklist(project({ ...TP, heightDatumStale: true }), [], { count: 0, path: '' }, t))?.id).toBe('heights')
    expect(nextStep(buildChecklist(project({ ...TP, heightDatumAnswer: 'notTp' }), [], { count: 0, path: '' }, t))).toBeNull()
  })
})

describe('last outcome', () => {
  it('names what it knows and shows the rest as reported', () => {
    expect(describeOutcome(null, t, 'english')).toBeNull()
    expect(describeOutcome({ kind: 'bootstrapSync', outcome: 'refused', detail: 'BOOTSTRAP_REVIEW_STALE' }, t, 'english')).toMatchObject({
      what: 'Receive from Kanizu',
      outcome: 'Refused',
      tone: 'warning',
      when: '',
      warnings: 0,
      detail: 'BOOTSTRAP_REVIEW_STALE'
    })
    expect(describeOutcome({ kind: 'gis.export', outcome: 'partial', finishedAtUtc: 'not a date' }, t, 'english')).toMatchObject({
      what: 'gis.export',
      outcome: 'partial',
      tone: 'neutral',
      when: ''
    })
    expect(describeOutcome({ kind: 'bootstrapSync', outcome: 'succeeded', finishedAtUtc: '2026-11-02T03:04:05Z' }, t, 'japanese')!.when).not.toBe('')
  })
})
