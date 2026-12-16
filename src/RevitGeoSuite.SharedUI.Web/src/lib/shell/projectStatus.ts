import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
import type { IconName } from '$lib/kit'
import { reviewHeightDatum } from '$lib/project/heightDatum'
import { hasProject, type ProjectSnapshot } from '$lib/project/snapshot'
import { SYNC_ACTIONS, nextSyncAction } from '$lib/project/syncActions'
import { format } from './nav'

// The Project Status Bar: station, coordinates and T.P., GIS standard, and round trip, each read from
// the one project snapshot and each opening the page where it is put right. The host decides every
// state word; this file only picks the words and where they lead.

type Translate = (key: string, fallback?: string) => string

export type SegmentId = 'station' | 'coordinates' | 'template' | 'sync'

/** `review` and `blocked` carry an icon besides their colour, so tone never rests on colour alone. */
export type SegmentTone = 'calm' | 'review' | 'blocked' | 'unknown'

export type StatusSegment = {
  id: SegmentId
  tone: SegmentTone
  icon: IconName
  text: string
  /** The tooltip: the full value and what it means. */
  title: string
  route: string
}

function station(snapshot: ProjectSnapshot, t: Translate): StatusSegment {
  const linked = snapshot.station
  if (!linked) {
    return {
      id: 'station',
      tone: 'review',
      icon: 'building-2',
      text: t('StatusBar.Station.NotLinked', 'Not linked'),
      title: t('StatusBar.Station.NotLinked.Hint', 'This model is not linked to a Kanizu station. Open Project to link it.'),
      route: '/project'
    }
  }
  const name = linked.name || linked.id
  return {
    id: 'station',
    tone: 'calm',
    icon: 'building-2',
    text: name,
    title: format(t('StatusBar.Station.Hint', 'Kanizu station {0}. Open Kanizu Sync.'), linked.name ? `${linked.name} (${linked.id})` : linked.id),
    route: '/sync'
  }
}

function coordinates(snapshot: ProjectSnapshot, meshCode: string, t: Translate): StatusSegment {
  if (snapshot.crsEpsg == null) {
    return {
      id: 'coordinates',
      tone: 'blocked',
      icon: 'globe',
      text: t('StatusBar.Crs.None', 'No coordinate system'),
      title: t('Project.Step.Coordinates.Todo', 'No coordinate system yet. Set it up in Georeference, or receive the station from Kanizu.'),
      route: '/georeference'
    }
  }
  const crs = formatCrsLabel(snapshot.crsEpsg, t)
  const mesh = meshCode ? `\n${format(t('StatusBar.MeshCode', 'Mesh code {0}'), meshCode)}` : ''
  const height = reviewHeightDatum(snapshot)
  if (height.kind === 'answered') {
    const tp = height.answer === 'TP'
    return {
      id: 'coordinates',
      tone: 'calm',
      icon: 'globe',
      text: `${crs} · ${tp ? 'T.P.' : t('StatusBar.Height.NotTp', 'Not T.P.')}`,
      title:
        crs +
        mesh +
        '\n' +
        (tp
          ? t('Project.Step.Heights.Tp', 'Confirmed: the survey point elevation was set from T.P.')
          : t('Project.Step.Heights.NotTp', 'Answered: not set from T.P., or not checked. Kanizu receives the heights as unknown.')),
      route: '/georeference'
    }
  }
  const answerable = height.kind === 'unanswered' || height.kind === 'stale'
  return {
    id: 'coordinates',
    tone: 'review',
    icon: 'globe',
    text: `${crs} · ${t('StatusBar.Height.NotConfirmed', 'T.P. not confirmed')}`,
    title:
      crs +
      mesh +
      '\n' +
      (height.kind === 'stale'
        ? t('Project.Step.Heights.Stale', 'The placement changed after the question was answered, so the answer no longer applies. Answer again.')
        : answerable
          ? t('Project.Step.Heights.Todo', 'Not answered yet. Until then Kanizu receives the heights as unknown.')
          : t('Project.Step.Heights.NoFrame', "Revit cannot check this project's placement yet, so the question cannot be answered. Georeference the project first.")),
    route: answerable ? '/project' : '/georeference'
  }
}

const TEMPLATE: Record<string, { tone: SegmentTone; key: string; fallback: string; hintKey: string; hint: string }> = {
  current: {
    tone: 'calm',
    key: 'StatusBar.Template.Current',
    fallback: 'GIS standard current',
    hintKey: 'Project.Step.Standard.Current',
    hint: 'On the current GIS standard.'
  },
  updateAvailable: {
    tone: 'review',
    key: 'StatusBar.Template.Update',
    fallback: 'GIS standard update available',
    hintKey: 'Project.Step.Standard.Update',
    hint: 'On an older GIS standard. Exports still work, with a warning.'
  },
  newerThanTools: {
    tone: 'review',
    key: 'StatusBar.Template.Newer',
    fallback: 'Update Kanizu Revit',
    hintKey: 'StatusBar.Template.Newer.Hint',
    hint: 'The model is on a newer GIS standard than this Kanizu Revit. Update Kanizu Revit.'
  },
  unsupported: {
    tone: 'blocked',
    key: 'StatusBar.Template.Unsupported',
    fallback: 'GIS standard too old',
    hintKey: 'Project.Step.Standard.Unsupported',
    hint: 'On a GIS standard too old to export. Exports are blocked until it is updated.'
  },
  notSetUp: {
    tone: 'blocked',
    key: 'StatusBar.Template.NotSetUp',
    fallback: 'Model not set up',
    hintKey: 'Project.Step.Standard.NotSetUp',
    hint: 'Set up model has not run. The GIS parameters, materials and floor types are missing.'
  }
}

function template(snapshot: ProjectSnapshot, t: Translate): StatusSegment {
  const known = snapshot.templateStatus ? TEMPLATE[snapshot.templateStatus] : undefined
  if (!known) {
    return {
      id: 'template',
      tone: 'unknown',
      icon: 'list-checks',
      text: t('StatusBar.Template.Unknown', 'GIS standard unknown'),
      title: t('Project.Step.Standard.Unknown', 'Revit could not read the GIS standard state. Check it on the GIS standard page.'),
      route: '/check'
    }
  }
  return { id: 'template', tone: known.tone, icon: 'list-checks', text: t(known.key, known.fallback), title: t(known.hintKey, known.hint), route: '/check' }
}

// The five words both apps share. Blocked shows amber, as Desktop shows it. Each word opens the Kanizu
// Sync action it asks for, or Kanizu Sync itself when it asks for none.
const SYNC: Record<string, { tone: SegmentTone; key: string; fallback: string }> = {
  inSync: { tone: 'calm', key: 'RoundTrip.InSync', fallback: 'In sync' },
  revitAhead: { tone: 'review', key: 'RoundTrip.RevitAhead', fallback: 'Revit ahead' },
  gdbAhead: { tone: 'review', key: 'RoundTrip.GdbAhead', fallback: 'GDB ahead' },
  bothChanged: { tone: 'review', key: 'RoundTrip.BothChanged', fallback: 'Both changed' },
  blocked: { tone: 'review', key: 'RoundTrip.Blocked', fallback: 'Blocked' }
}

function sync(snapshot: ProjectSnapshot, t: Translate): StatusSegment {
  const state = snapshot.syncState
  if (!state) {
    return {
      id: 'sync',
      tone: 'calm',
      icon: 'arrow-right-left',
      text: t('StatusBar.Sync.NotSent', 'Not sent yet'),
      title: t('StatusBar.Sync.NotSent.Hint', 'The station folder holds no export of this model yet. Open Kanizu Sync to send one.'),
      route: '/sync'
    }
  }
  const known = SYNC[state]
  if (!known) {
    return { id: 'sync', tone: 'unknown', icon: 'arrow-right-left', text: state, title: state, route: '/sync' }
  }
  const action = nextSyncAction(state)
  return {
    id: 'sync',
    tone: known.tone,
    icon: 'arrow-right-left',
    text: t(known.key, known.fallback),
    title: t(`${known.key}.Hint`, known.fallback) + (action ? `\n${t(SYNC_ACTIONS[action].labelKey, SYNC_ACTIONS[action].fallback)}` : ''),
    route: action ? SYNC_ACTIONS[action].route : '/sync'
  }
}

/** The bar's four segments for the open project, or none without one. */
export function buildProjectStatus(snapshot: ProjectSnapshot, meshCode: string, t: Translate): StatusSegment[] {
  if (!hasProject(snapshot)) return []
  return [station(snapshot, t), coordinates(snapshot, meshCode, t), template(snapshot, t), sync(snapshot, t)]
}
