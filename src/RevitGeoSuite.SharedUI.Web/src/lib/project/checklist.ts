import type { ProjectOutcome } from '$lib/bridge/contracts.generated'
import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
import { format } from '$lib/shell/nav'
import type { Problem, ProblemTarget } from '$lib/shell/readiness'
import type { Tone } from '$lib/kit/tone'
import { reviewHeightDatum } from './heightDatum'
import { hasProject, type ProjectSnapshot } from './snapshot'
import { SYNC_ACTIONS } from './syncActions'
import type { WaitingEdits } from './waitingEdits'

// The Project page's checklist, built from the one project snapshot, the frame's readiness problems
// and the count of waiting GDB edits. Every step names what Revit reported and where it is set up;
// a value Revit did not report reads as "not known", never as done.

type Translate = (key: string, fallback?: string) => string

export type StepId = 'station' | 'coordinates' | 'heights' | 'standard' | 'sync'

/** The id of the height question on the Project page, where the heights step is answered. */
export const HEIGHT_DATUM_ANCHOR = 'project-height-datum'
export type StepState = 'done' | 'todo' | 'attention' | 'unknown'

export type ChecklistStep = {
  id: StepId
  state: StepState
  title: string
  /** What Revit reported for this step, or what is missing. */
  detail: string
  /** A second, quieter line. */
  note?: string
  /** Values such as EPSG codes read better in the mono face. */
  mono?: boolean
  /** `anchor`: the step is done on the Project page itself, at the element with this id. */
  action: { label: string; route: string; target?: ProblemTarget; anchor?: string }
}

export const STATE_TONE: Record<StepState, Tone> = {
  done: 'success',
  todo: 'neutral',
  attention: 'warning',
  unknown: 'neutral'
}

function station(snapshot: ProjectSnapshot, t: Translate): ChecklistStep {
  const title = t('Project.Step.Station', 'Station link')
  const linked = snapshot.station
  if (!linked) {
    return {
      id: 'station',
      state: 'todo',
      title,
      detail: t('Project.Step.Station.Todo', 'Not linked to a Kanizu station yet. Receiving the station from Kanizu links it.'),
      action: { label: t('Project.Step.Station.Action', 'Receive from Kanizu'), route: '/sync/receive' }
    }
  }
  return {
    id: 'station',
    state: 'done',
    title,
    detail: linked.name ? `${linked.name} (${linked.id})` : linked.id,
    action: { label: t('Project.Open.Sync', 'Open Kanizu Sync'), route: '/sync' }
  }
}

function coordinates(snapshot: ProjectSnapshot, problems: Problem[], t: Translate): ChecklistStep {
  const title = t('Project.Step.Coordinates', 'Coordinates (CRS and T.P. datum)')
  const open = { label: t('Project.Open.Georeference', 'Open Georeference'), route: '/georeference' }
  if (snapshot.crsEpsg == null) {
    return {
      id: 'coordinates',
      state: 'todo',
      title,
      detail: t('Project.Step.Coordinates.Todo', 'No coordinate system yet. Set it up in Georeference, or receive the station from Kanizu.'),
      action: { ...open, label: t('Project.Step.Coordinates.Action', 'Set up Georeference') }
    }
  }
  const vertical =
    snapshot.verticalDatumEpsg != null
      ? format(t('Project.Step.Coordinates.Vertical', 'Vertical datum EPSG:{0}'), snapshot.verticalDatumEpsg)
      : t('Project.Step.Coordinates.NoVertical', 'Vertical datum not recorded. Receiving the station from Kanizu records it.')
  const error = problems.find((problem) => problem.severity === 'error' && problem.target?.route === '/georeference')
  return {
    id: 'coordinates',
    state: error ? 'attention' : 'done',
    title,
    detail: formatCrsLabel(snapshot.crsEpsg, t),
    note: error ? error.message : vertical,
    action: error
      ? { label: t('Project.Step.Coordinates.Fix', 'Fix in Georeference'), route: '/georeference', target: error.target ?? undefined }
      : open
  }
}

function heights(snapshot: ProjectSnapshot, t: Translate): ChecklistStep {
  const title = t('Project.Step.Heights', 'Height reference (T.P.)')
  const here = { label: t('Project.Step.Heights.View', 'Show the answer'), route: '/project', anchor: HEIGHT_DATUM_ANCHOR }
  const answer = { ...here, label: t('Project.Step.Heights.Action', 'Answer below') }
  const review = reviewHeightDatum(snapshot)
  switch (review.kind) {
    case 'answered':
      return {
        id: 'heights',
        state: 'done',
        title,
        detail:
          review.answer === 'TP'
            ? t('Project.Step.Heights.Tp', 'Confirmed: the survey point elevation was set from T.P.')
            : t('Project.Step.Heights.NotTp', 'Answered: not set from T.P., or not checked. Kanizu receives the heights as unknown.'),
        action: here
      }
    case 'stale':
      return {
        id: 'heights',
        state: 'attention',
        title,
        detail: t('Project.Step.Heights.Stale', 'The placement changed after the question was answered, so the answer no longer applies. Answer again.'),
        action: answer
      }
    case 'unanswered':
      return {
        id: 'heights',
        state: 'todo',
        title,
        detail: t('Project.Step.Heights.Todo', 'Not answered yet. Until then Kanizu receives the heights as unknown.'),
        action: answer
      }
    default:
      // Not a to-do of its own: the coordinates step is the one that makes the question answerable.
      return {
        id: 'heights',
        state: 'unknown',
        title,
        detail: t('Project.Step.Heights.NoFrame', 'Revit cannot check this project\'s placement yet, so the question cannot be answered. Georeference the project first.'),
        action: { label: t('Project.Open.Georeference', 'Open Georeference'), route: '/georeference' }
      }
  }
}

function standard(snapshot: ProjectSnapshot, t: Translate): ChecklistStep {
  const title = t('Project.Step.Standard', 'GIS standard and template')
  const open = { label: t('Project.Open.Standard', 'Open GIS standard'), route: '/check' }
  switch (snapshot.templateStatus) {
    case 'current':
      return { id: 'standard', state: 'done', title, detail: t('Project.Step.Standard.Current', 'On the current GIS standard.'), action: open }
    case 'notSetUp':
      return {
        id: 'standard',
        state: 'todo',
        title,
        detail: t('Project.Step.Standard.NotSetUp', 'Set up model has not run. The GIS parameters, materials and floor types are missing.'),
        action: { ...open, label: t('Project.Step.Standard.Action', 'Set up the model') }
      }
    case 'updateAvailable':
      return {
        id: 'standard',
        state: 'attention',
        title,
        detail: t('Project.Step.Standard.Update', 'On an older GIS standard. Exports still work, with a warning.'),
        action: { ...open, label: t('Project.Step.Standard.UpdateAction', 'Update the model') }
      }
    case 'unsupported':
      return {
        id: 'standard',
        state: 'attention',
        title,
        detail: t('Project.Step.Standard.Unsupported', 'On a GIS standard too old to export. Exports are blocked until it is updated.'),
        action: { ...open, label: t('Project.Step.Standard.UpdateAction', 'Update the model') }
      }
    default:
      return {
        id: 'standard',
        state: 'unknown',
        title,
        detail: snapshot.templateStatus
          ? format(t('Project.Step.Standard.Other', 'Revit reports the state "{0}". Check it on the GIS standard page.'), snapshot.templateStatus)
          : t('Project.Step.Standard.Unknown', 'Revit could not read the GIS standard state. Check it on the GIS standard page.'),
        action: open
      }
  }
}

const ROUND_TRIP: Record<string, [string, string]> = {
  inSync: ['RoundTrip.InSync', 'In sync'],
  revitAhead: ['RoundTrip.RevitAhead', 'Revit ahead'],
  gdbAhead: ['RoundTrip.GdbAhead', 'GDB ahead'],
  bothChanged: ['RoundTrip.BothChanged', 'Both changed'],
  blocked: ['RoundTrip.Blocked', 'Blocked']
}

/** The station's round-trip word and what it means, as the ribbon and the status bar show it. */
function roundTripNote(state: string | null | undefined, t: Translate): string {
  const known = state ? ROUND_TRIP[state] : undefined
  if (!known) return t('StatusBar.Sync.NotSent.Hint', 'The station folder holds no export of this model yet. Open Kanizu Sync to send one.')
  const [key, word] = known
  const hint = t(`${key}.Hint`, '')
  return hint ? `${t(key, word)}: ${hint}` : t(key, word)
}

function sync(snapshot: ProjectSnapshot, waiting: WaitingEdits | undefined, t: Translate): ChecklistStep {
  const title = t('Project.Step.Sync', 'Round trip with Kanizu')
  const open = { label: t('Project.Open.Sync', 'Open Kanizu Sync'), route: '/sync' }
  if (waiting === undefined) {
    return { id: 'sync', state: 'unknown', title, detail: t('Project.Step.Sync.Checking', 'Checking for GDB edits…'), action: open }
  }
  if (waiting === null) {
    return {
      id: 'sync',
      state: 'unknown',
      title,
      detail: t('Project.Step.Sync.Unknown', 'Revit could not say whether GDB edits wait for this model.'),
      action: open
    }
  }
  if (waiting.count > 0) {
    return {
      id: 'sync',
      state: 'attention',
      title,
      detail: format(t('Project.Step.Sync.Waiting', '{0} GDB edit(s) wait for review. Sending now would write the model\'s values over them.'), waiting.count),
      action: { label: t(SYNC_ACTIONS.pull.labelKey, SYNC_ACTIONS.pull.fallback), route: SYNC_ACTIONS.pull.route }
    }
  }
  return {
    id: 'sync',
    // With no station there is nothing to be in step with yet; the station step is the one to do.
    state: snapshot.station ? 'done' : 'unknown',
    title,
    detail: t('Project.Step.Sync.None', 'No GDB edits wait for this model.'),
    note: roundTripNote(snapshot.syncState, t),
    action: open
  }
}

/**
 * The checklist for the open project, in the order a new project is set up. Empty without a project.
 * `waiting` is undefined while the count of GDB edits is still being read.
 */
export function buildChecklist(snapshot: ProjectSnapshot, problems: Problem[], waiting: WaitingEdits | undefined, t: Translate): ChecklistStep[] {
  if (!hasProject(snapshot)) return []
  return [station(snapshot, t), coordinates(snapshot, problems, t), heights(snapshot, t), standard(snapshot, t), sync(snapshot, waiting, t)]
}

/** The first step that still needs the user, or null when none does. */
export function nextStep(steps: ChecklistStep[]): ChecklistStep | null {
  return steps.find((step) => step.state === 'todo' || step.state === 'attention') ?? null
}

const KIND: Record<string, [string, string]> = {
  bootstrapSync: ['Project.Outcome.Kind.Receive', 'Receive from Kanizu'],
  'handover.check': ['Project.Outcome.Kind.Handover', 'Handover check']
}

const OUTCOME: Record<string, { tone: Tone; key: string; fallback: string }> = {
  succeeded: { tone: 'success', key: 'Project.Outcome.Succeeded', fallback: 'Succeeded' },
  failed: { tone: 'danger', key: 'Project.Outcome.Failed', fallback: 'Failed' },
  cancelled: { tone: 'neutral', key: 'Project.Outcome.Cancelled', fallback: 'Cancelled' },
  refused: { tone: 'warning', key: 'Project.Outcome.Refused', fallback: 'Refused' }
}

export type OutcomeLine = { what: string; outcome: string; tone: Tone; when: string; warnings: number; detail: string }

/** The most recent sync or job outcome Revit knows for the project, in words. Unknown kinds show as reported. */
export function describeOutcome(outcome: ProjectOutcome | null | undefined, t: Translate, language: string): OutcomeLine | null {
  if (!outcome) return null
  const kind = KIND[outcome.kind]
  const known = OUTCOME[outcome.outcome]
  const finished = outcome.finishedAtUtc ? new Date(outcome.finishedAtUtc) : null
  return {
    what: kind ? t(kind[0], kind[1]) : outcome.kind,
    outcome: known ? t(known.key, known.fallback) : outcome.outcome,
    tone: known?.tone ?? 'neutral',
    when:
      finished && !Number.isNaN(finished.getTime())
        ? finished.toLocaleString(language === 'japanese' ? 'ja-JP' : 'en-GB', { dateStyle: 'medium', timeStyle: 'short' })
        : '',
    warnings: outcome.warningCount ?? 0,
    detail: outcome.detail ?? ''
  }
}
