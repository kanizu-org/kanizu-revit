import type { BootstrapSyncInspectResponse } from '$lib/bridge/contracts.generated'
import { formatCrsLabel } from '$lib/georeference/coordinateFormat'
import type { BootstrapSyncOptions } from './bootstrapSync'
import type { ProjectSnapshot } from './snapshot'

// Receive from Kanizu: the choices sent to bootstrapSync.inspect, the authorizations Revit can ask
// for, and the words for a reviewed plan.

type Translate = (key: string, fallback?: string) => string

/** The parts of a bundle a receive can leave out. All are on unless the user unticks one. */
export type ReceiveParts = { siteMap: boolean; floors: boolean; context: boolean; shell: boolean; vertical: boolean }

export const ALL_PARTS: ReceiveParts = { siteMap: true, floors: true, context: true, shell: true, vertical: true }

export const PARTS: { id: keyof ReceiveParts; key: string; fallback: string; hintKey: string; hint: string }[] = [
  { id: 'siteMap', key: 'Sync.Receive.Part.SiteMap', fallback: 'Site map DXF', hintKey: 'Sync.Receive.Part.SiteMap.Hint', hint: 'Links the station site map as a reference DXF.' },
  { id: 'floors', key: 'Sync.Receive.Part.Floors', fallback: 'Floor GDB DXFs', hintKey: 'Sync.Receive.Part.Floors.Hint', hint: 'Links one reference DXF per level, drawn from the GDB.' },
  { id: 'context', key: 'Sync.Receive.Part.Context', fallback: '3D context buildings', hintKey: 'Sync.Receive.Part.Context.Hint', hint: 'Builds simple masses for the buildings around the station.' },
  { id: 'shell', key: 'Sync.Receive.Part.Shell', fallback: 'Station shell', hintKey: 'Sync.Receive.Part.Shell.Hint', hint: 'Creates or updates the floors and walls handed over by Kanizu.' },
  { id: 'vertical', key: 'Sync.Receive.Part.Vertical', fallback: 'Stairs, escalators and lifts', hintKey: 'Sync.Receive.Part.Vertical.Hint', hint: 'Creates or updates the vertical circulation handed over by Kanizu.' }
]

/**
 * The four changes Revit refuses unless the user authorizes them by name. A conflicting model ID
 * is not among them: Revit never lets that through.
 */
export type GateFlag = 'allowProjectAdoption' | 'allowCrsChange' | 'allowLevelMetadataOverwrite' | 'allowReanchor'

export const GATES: Record<GateFlag, { key: string; fallback: string; hintKey: string; hint: string }> = {
  allowProjectAdoption: {
    key: 'Sync.Gate.Adoption',
    fallback: 'Bind this project to the incoming station',
    hintKey: 'Sync.Gate.Adoption.Hint',
    hint: 'Adopts or switches the station this project belongs to. Tick it only when this Revit project really is that station.'
  },
  allowCrsChange: {
    key: 'Sync.Gate.Crs',
    fallback: 'Change this project\'s coordinate system to the incoming one',
    hintKey: 'Sync.Gate.Crs.Hint',
    hint: 'Changes the projected CRS, the vertical datum or the north reference already set in this project.'
  },
  allowLevelMetadataOverwrite: {
    key: 'Sync.Gate.Levels',
    fallback: 'Replace level IDs, short names or ordinals already set on matched levels',
    hintKey: 'Sync.Gate.Levels.Hint',
    hint: 'Overwrites level metadata this project already holds with the incoming values.'
  },
  allowReanchor: {
    key: 'Sync.Gate.Reanchor',
    fallback: 'Move this project\'s placement to the incoming anchor',
    hintKey: 'Sync.Gate.Reanchor.Hint',
    hint: 'Changes a placement that is already established. Everything positioned from it moves with it.'
  }
}

/** One authorization Revit asked for, with its own words for why, and whether the user granted it. */
export type Gate = { flag: GateFlag; reason: string; granted: boolean }

const FLAG_IN_REFUSAL = /\bAllow(ProjectAdoption|CrsChange|LevelMetadataOverwrite|Reanchor)\b/

/**
 * The authorization a refused inspection asks for, read from the option name in Revit's text.
 * bootstrapSync.inspect has no structured field for it yet. Null for any other failure, which
 * includes the hard stops that no authorization lifts.
 */
export function gateFromRefusal(message: string): GateFlag | null {
  const match = FLAG_IN_REFUSAL.exec(message)
  return match ? (`allow${match[1]}` as GateFlag) : null
}

/** Adds the gate a refusal asks for, keeping earlier ones and what the user already granted. */
export function withGate(gates: Gate[], flag: GateFlag, reason: string): Gate[] {
  return gates.some((gate) => gate.flag === flag)
    ? gates.map((gate) => (gate.flag === flag ? { ...gate, reason, granted: false } : gate))
    : [...gates, { flag, reason, granted: false }]
}

/**
 * What a set of authorizations was asked and given for: one bundle, read against one state of one
 * project. Revit's reason for asking described that state, so the answer is worth nothing for another.
 */
export type GateScope = { manifestPath: string; documentId: string; revision: number }

/** The authorizations that still hold: all of them while `now` is the scope they were given for, else none. */
export function gatesInScope(gates: Gate[], heldFor: GateScope | null, now: GateScope | null): Gate[] {
  const holds =
    !!heldFor && !!now && heldFor.manifestPath === now.manifestPath && heldFor.documentId === now.documentId && heldFor.revision === now.revision
  return holds ? gates : []
}

/** The options for inspect and run. Only granted authorizations are sent; an absent one is refused by Revit. */
export function receiveOptions(manifestPath: string, parts: ReceiveParts, gates: Gate[], allowPlannedDeletions = false): BootstrapSyncOptions {
  const options: BootstrapSyncOptions = {
    manifestPath,
    includeSiteMapDxf: parts.siteMap,
    includeFloorGdbDxfs: parts.floors,
    includeContextBuildings3D: parts.context,
    includeShellImport: parts.shell,
    includeVerticalImport: parts.vertical
  }
  for (const gate of gates) if (gate.granted) options[gate.flag] = true
  if (allowPlannedDeletions === true) options.allowPlannedDeletions = true
  return options
}

export function preservationReasonLabel(reasonCode: string, t: Translate): string {
  switch (reasonCode) {
    case 'incomplete-scope': return t('Sync.Review.Preserved.Reason.Scope', 'Partial handover scope')
    case 'missing-stream-baseline': case 'unverified-stream-identity': case 'ambiguous-stream-identity':
      return t('Sync.Review.Preserved.Reason.Stream', 'Stream identity or baseline cannot be verified')
    case 'non-monotonic-seq': return t('Sync.Review.Preserved.Reason.Sequence', 'Bundle sequence is not newer than last sync')
    case 'suppressed': return t('Sync.Review.Preserved.Reason.Suppressed', 'Suppressed in handover')
    case 'revit-stewarded-level': return t('Sync.Review.Preserved.Reason.RevitLevel', 'Revit-managed level')
    case 'out-of-scope-kind': return t('Sync.Review.Preserved.Reason.OutOfScopeKind', 'Element kind outside bundle scope')
    case 'already-missing': case 'partial-composite-missing': return t('Sync.Review.Preserved.Reason.Missing', 'Missing or incomplete in Revit')
    case 'ownership-mismatch': case 'ambiguous-binding-identity': case 'binding-kind-mismatch':
      return t('Sync.Review.Preserved.Reason.Ownership', 'Ownership or binding cannot be verified')
    case 'workshared-document': return t('Sync.Review.Preserved.Reason.Workshared', 'Protected in workshared model')
    case 'pinned': case 'in-group': case 'in-design-option': return t('Sync.Review.Preserved.Reason.Protected', 'Pinned, grouped, or in a design option')
    case 'unverified-edit-state': return t('Sync.Review.Preserved.Reason.UnverifiedEdit', 'Edit state cannot be verified')
    case 'user-modified': return t('Sync.Review.Preserved.Reason.UserModified', 'Modified in Revit since last sync')
    case 'has-active-dependent': case 'has-protected-dependent': return t('Sync.Review.Preserved.Reason.HasDependent', 'Has active or protected dependent elements')
    default: return reasonCode
  }
}

const ACTIONS: Record<string, [string, string]> = {
  ApplySharedCoordinates: ['Sync.Action.Coordinates.Apply', 'Sets the shared coordinates'],
  UpdateSharedCoordinates: ['Sync.Action.Coordinates.Update', 'Updates the shared coordinates'],
  SkipUnchangedAdoptedFrame: ['Sync.Action.Coordinates.Keep', 'Keeps the coordinates: they already match'],
  CreateLevel: ['Sync.Action.Level.Create', 'Create'],
  ReuseExistingLevel: ['Sync.Action.Level.Reuse', 'Reuse'],
  CreateNewLink: ['Sync.Action.Dxf.Create', 'New link'],
  ReloadExistingLink: ['Sync.Action.Dxf.Reload', 'Reload'],
  SkipMissingSource: ['Sync.Action.Dxf.Missing', 'Skipped: not in the bundle'],
  ExecuteImport: ['Sync.Action.Import', 'Import'],
  SkipMissingFile: ['Sync.Action.Import.Missing', 'Skipped: not in the bundle'],
  Create: ['Sync.Action.Context.Create', 'Create'],
  ReplaceExisting: ['Sync.Action.Context.Replace', 'Replace the existing ones'],
  SkipEmpty: ['Sync.Action.Context.None', 'None to build in the bundle'],
  SkipDisabled: ['Sync.Action.Skip', 'Not included']
}

/** The words for a plan action. An action this client does not know shows as Revit named it. */
export function actionLabel(action: string, t: Translate): string {
  const known = ACTIONS[action]
  return known ? t(known[0], known[1]) : action
}

/**
 * What a context buildings action that builds nothing does to the ones an earlier receive built.
 * The two differ: with the part ticked and nothing in the bundle, Apply deletes them; with the part
 * unticked, Apply leaves them. Revit does not report whether the project has any, so the removal
 * is stated as conditional. Null for the actions that build, whose own words say what happens.
 */
export function contextNote(action: string): { tone: 'warning' | 'neutral'; key: string; fallback: string } | null {
  if (action === 'SkipEmpty') {
    return {
      tone: 'warning',
      key: 'Sync.Review.Act.Context.Removes', fallback: 'Apply removes the context buildings an earlier receive built in this project, if it has any. To keep them, untick 3D context buildings and review again.'
    }
  }
  if (action === 'SkipDisabled') {
    return { tone: 'neutral', key: 'Sync.Review.Act.Context.Kept', fallback: 'Context buildings already in this project stay as they are.' }
  }
  return null
}

/** True for the actions that leave a part of the bundle out. */
export function isSkipped(action: string): boolean {
  return action.startsWith('Skip')
}

export type Change = 'same' | 'changes' | 'new' | null

export type ComparisonRow = {
  id: string
  label: string
  existing: string
  incoming: string
  change: Change
  mono: boolean
  /** Longer names for the two values, for a tooltip. */
  existingTitle?: string
  incomingTitle?: string
}

function compare(existing: string | number | null | undefined, incoming: string | number | null | undefined): Change {
  const before = existing == null ? '' : String(existing).trim()
  const after = incoming == null ? '' : String(incoming).trim()
  if (!after) return null
  if (!before) return 'new'
  return before.toLowerCase() === after.toLowerCase() ? 'same' : 'changes'
}

/**
 * What the project holds beside what the bundle brings, for the values a receive can set.
 * `project` is the snapshot the inspection was bound to. Revit reports the bundle's station UUID,
 * north reference and anchor revision but not the project's, so those rows have no existing value.
 */
export function comparisonRows(project: ProjectSnapshot, plan: BootstrapSyncInspectResponse, t: Translate, language: string): ComparisonRow[] {
  const none = t('Sync.Review.None', 'Not set')
  const notReported = t('Sync.Review.NotReported', 'Not reported by Revit')
  // The code alone: it is what must match, and it fits the column. Its full name goes in the tooltip.
  const epsg = (code: number | null | undefined) => (code != null ? `EPSG:${code}` : '')
  const name = (language === 'japanese' && plan.stationNameJa) || plan.stationName
  const rows: ComparisonRow[] = [
    {
      id: 'station',
      label: t('Sync.Review.Row.Station', 'Station'),
      existing: project.station ? (project.station.name ? `${project.station.name} (${project.station.id})` : project.station.id) : '',
      incoming: name ? `${name} (${plan.stationId})` : plan.stationId,
      change: compare(project.station?.id, plan.stationId),
      mono: false
    },
    {
      id: 'model',
      label: t('Sync.Review.Row.Model', 'Model ID'),
      existing: project.modelId ?? '',
      incoming: plan.modelId ?? '',
      change: compare(project.modelId, plan.modelId),
      mono: true
    },
    {
      id: 'crs',
      label: t('Sync.Review.Row.Crs', 'Coordinate system'),
      existing: epsg(project.crsEpsg),
      incoming: epsg(plan.projectEpsg),
      change: compare(project.crsEpsg, plan.projectEpsg),
      mono: true,
      existingTitle: project.crsEpsg != null ? formatCrsLabel(project.crsEpsg, t) : undefined,
      incomingTitle: formatCrsLabel(plan.projectEpsg, t)
    },
    {
      id: 'vertical',
      label: t('Sync.Review.Row.Vertical', 'Vertical datum'),
      existing: epsg(project.verticalDatumEpsg),
      incoming: epsg(plan.verticalDatumEpsg),
      change: compare(project.verticalDatumEpsg, plan.verticalDatumEpsg),
      mono: true
    }
  ]
  const incomingOnly: [string, string, string, string | number | null | undefined][] = [
    ['stationUuid', 'Sync.Review.Row.StationUuid', 'Station UUID', plan.stationUuid],
    ['north', 'Sync.Review.Row.North', 'North reference', plan.northReference],
    ['anchor', 'Sync.Review.Row.Anchor', 'Anchor revision', plan.anchorRevision]
  ]
  for (const [id, key, fallback, value] of incomingOnly) {
    if (value == null || value === '') continue
    rows.push({ id, label: t(key, fallback), existing: notReported, incoming: String(value), change: null, mono: true })
  }
  return rows.map((row) => ({ ...row, existing: row.existing || none, incoming: row.incoming || none }))
}

/** How many items take each action, in the order the actions first appear. */
export function countByAction(items: { action: string }[]): { action: string; count: number }[] {
  const counts = new Map<string, number>()
  for (const item of items) counts.set(item.action, (counts.get(item.action) ?? 0) + 1)
  return [...counts].map(([action, count]) => ({ action, count }))
}
