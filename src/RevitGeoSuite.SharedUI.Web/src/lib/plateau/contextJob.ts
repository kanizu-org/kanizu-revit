import { get, writable } from 'svelte/store'
import { BridgeError, on, request } from '$lib/bridge/rpc'
import { JobCancelledError, startJob, type JobHandle, type JobProgress } from '$lib/bridge/jobs'
import type { PlateauOnlineAreaGridSelection, RpcMethods } from '$lib/bridge/contracts.generated'
import { blocked, readiness, refreshReadiness } from '$lib/shell/readiness'
import { t } from '$lib/i18n'
import { buildLocalImportRequest, type SelectionContext } from './selection'
import { validRadius } from './radius'
import type { Options, Output, SourceMode } from './presets'

type Method = 'plateau.importTiles' | 'plateau.onlineImport' | 'plateau.importGround'
export interface FrozenStageSpec {
  readonly output: Output
  readonly method: Method
  readonly payload: RpcMethods[Method]['request']
}
interface Selection {
  documentId: string
  sourceMode: SourceMode
  folderPath: string
  selectedTiles: string[]
  areaSelections: PlateauOnlineAreaGridSelection[]
}

// Only fresh wire objects and arrays enter this tree, never Svelte state or Sets.
function freeze<T extends object>(value: T): Readonly<T> {
  for (const child of Object.values(value)) if (child && typeof child === 'object') freeze(child)
  return Object.freeze(value)
}

export function buildRunPlan(selection: Selection, options: Options, context: SelectionContext | null) {
  const { documentId, sourceMode, folderPath } = selection
  const selectedTiles = [...selection.selectedTiles]
  const areaSelections = selection.areaSelections.map(({ areaCode, gridIds }) => ({ areaCode, gridIds: [...gridIds] }))
  const stages: FrozenStageSpec[] = []
  for (const output of ['solids', 'dxf'] as const) {
    if (!options[output]) continue
    if (sourceMode === 'local') {
      const payload = buildLocalImportRequest({ path: folderPath, tileIds: selectedTiles, mode: output, documentId,
        context, unchecked: options.unchecked, geometry: options.geometry })
      stages.push({ output, method: 'plateau.importTiles', payload })
    } else {
      stages.push({ output, method: 'plateau.onlineImport', payload: {
        documentId, mode: output, areaCode: areaSelections[0].areaCode, areaCodes: areaSelections.map(a => a.areaCode),
        gridIds: selectedTiles, areaSelections, categories: output === 'dxf' ? [...options.categories] : ['buildings']
      } })
    }
  }
  const { terrain: source, spacing: gridSpacingMeters, radius: radiusMeters, geoid } = options
  const groundConfig = { source, gridSpacingMeters, documentId,
    ...(source === 'local' ? { path: folderPath, tileIds: selectedTiles } : { radiusMeters }),
    ...(source === 'online' && geoid != null && Number.isFinite(geoid) ? { geoidOffsetMeters: geoid } : {}) }
  if (options.ground) {
    if (source !== 'local' && !validRadius(radiusMeters, source === 'gsi')) throw new RangeError('radiusMeters')
    stages.push({ output: 'ground', method: 'plateau.importGround', payload: groundConfig })
  }
  return freeze({ documentId, sourceMode, folderPath, selectedTiles, areaSelections, groundConfig, stages })
}
export type ContextRunPlan = ReturnType<typeof buildRunPlan>
export interface StageResult {
  summary?: string
  warnings?: string[]
  importedElements?: number
  groups?: number
  mode?: string
}
interface Outcome {
  status: 'not-started' | 'running' | 'succeeded' | 'failed' | 'cancelled'
  result?: StageResult
  error?: string
  errorCode?: string
  progress?: JobProgress
}
interface Run {
  plan: ContextRunPlan
  running: boolean
  cancelRequested: boolean
  outcomes: Outcome[]
}
export const contextJob = writable<Run | null>(null)
let handle: JobHandle<StageResult> | undefined
let active: Run | undefined

function publish(run: Run) {
  contextJob.set({ ...run, outcomes: [...run.outcomes] })
}

export function cancelContextImport() {
  if (!active || active.cancelRequested) return
  active.cancelRequested = true
  publish(active)
  handle?.cancel()
}

on('document.changed', event => {
  const run = get(contextJob)
  if (run && run.plan.documentId !== event?.documentId) cancelContextImport()
})

async function checkStage(documentId: string, observed?: (id: string | null, title: string) => void) {
  const $t = get(t)
  const [state] = await Promise.all([request('georeference.getCurrentState', {}).catch(() => {
    throw new Error($t('Import.Selection.Error.ProjectUnconfirmed', 'The active project could not be confirmed, so nothing was sent to Revit. Try again.'))
  }), refreshReadiness()])
  observed?.(state.documentId || null, state.documentTitle)
  if (state.documentId !== documentId) throw new Error($t('Import.Selection.Error.DocumentChanged', 'The active project changed. Review the selection again.'))
  if (!state.storedCrsEpsgCode) throw new Error($t('Import.Context.Crs.None.Title', 'No coordinate system'))
  if (get(blocked) || get(readiness).status === 'unknown') throw new Error($t('Import.Flow2.Blocked', 'Project readiness could not be confirmed. Check the project before retrying.'))
}

export async function startContextImport(plan: ContextRunPlan, review?: {
  observed: (id: string | null, title: string) => void
  approve: () => boolean
}) {
  if (get(contextJob)?.running) return
  // Keep a changed selection on Review until the user approves it again.
  if (review) {
    await checkStage(plan.documentId, review.observed)
    if (get(contextJob)?.running || !review.approve()) return
  }
  return execute({ plan, running: true, cancelRequested: false, outcomes: plan.stages.map(() => ({ status: 'not-started' })) }, !!review)
}

export function retryContextImport(documentId: string) {
  const run = get(contextJob)
  if (!run || run.running || run.plan.documentId !== documentId || run.outcomes.every(o => o.status === 'succeeded')) return
  return execute({ ...run, outcomes: [...run.outcomes], running: true, cancelRequested: false })
}

async function execute(run: Run, firstVerified = false) {
  active = run
  publish(run)
  for (const [i, spec] of run.plan.stages.entries()) {
    if (run.outcomes[i].status === 'succeeded') continue
    if (run.cancelRequested) break
    const update = (outcome: Outcome) => {
      run.outcomes[i] = outcome
      publish(run)
    }
    try {
      if (i !== 0 || !firstVerified) await checkStage(run.plan.documentId)
      if (run.cancelRequested) break
      handle = startJob<StageResult>(spec.method, spec.payload, {
        onProgress: progress => { if (!run.cancelRequested) update({ status: 'running', progress }) }
      })
      update({ status: 'running' })
      // A cancel is a request, not an outcome. A completed commit wins even after a project switch.
      const result = await handle.result
      handle = undefined
      update({ status: 'succeeded', result })
    } catch (error) {
      // A refused readiness check after inter-stage cancellation did not start a job.
      if (!handle && run.cancelRequested) break
      handle = undefined
      const message = error instanceof BridgeError && error.code === 'PLATEAU_IMPORT_CHOICES_INVALID'
        ? get(t)('Import.Selection.Error.InvalidChoices', 'Review the categories and geometry, then try again.')
        : error instanceof Error ? error.message : String(error)
      update({ status: error instanceof JobCancelledError ? 'cancelled' : 'failed', error: message,
        errorCode: error instanceof BridgeError ? error.code : undefined })
      break
    }
  }
  active = undefined
  run.running = false
  publish(run)
}
