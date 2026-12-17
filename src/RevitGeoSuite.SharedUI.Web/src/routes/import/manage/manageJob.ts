import { get, writable } from 'svelte/store'
import { BridgeError, on, request } from '$lib/bridge/rpc'
import { JobCancelledError, startJob, type JobHandle, type JobProgress } from '$lib/bridge/jobs'
import type { PlateauContextMutationResponse as Result } from '$lib/bridge/contracts.generated'
import { t } from '$lib/i18n'
import { toasts } from '$lib/kit/toast'
import { groupEntries, readInventory, refusalOf, type ContextEntry, type ContextGroup, type ContextIdentity, type ContextInventory, type Refusal } from './inventory'

type View =
  | { kind: 'closed' | 'none' | 'loading' }
  | { kind: 'stale'; reason: 'revision' | 'project' }
  | { kind: 'error'; reason: 'unavailable' | 'unreadable' }
  | { kind: 'ready'; inventory: ContextInventory; groups: ContextGroup[]; title: string }

export const manageInventory = writable<View>({ kind: 'closed' })
export const activeDocument = writable<string | null>(null)
let ticket = 0
let key: ContextIdentity | undefined

export function invalidate(next: View = { kind: 'closed' }) {
  ticket++
  key = undefined
  manageInventory.set(next)
}

// Module lifetime, like the job: keep tracking project switches even while another route is mounted.
function changed(documentId: string | null, revision?: number) {
  const different = documentId !== get(activeDocument)
  activeDocument.set(documentId)
  if (different || !documentId) invalidate(documentId ? { kind: 'stale', reason: 'project' } : { kind: 'none' })
  else if (revision !== undefined && (!key || revision > key.revision)) invalidate({ kind: 'stale', reason: 'revision' })
}
on('document.changed', evt => changed(evt?.documentId || null))
on('project.changed', evt => changed(evt?.documentId || null, evt.revision))

export function refuseInventory(reason: Refusal | null) {
  if (reason === 'no-project') changed(null)
  else if (reason === 'stale') invalidate({ kind: 'stale', reason: 'revision' })
  else invalidate({ kind: 'error', reason: reason === 'unavailable' ? 'unavailable' : 'unreadable' })
}

/** The frame can supply a verified snapshot for the badge. Manual rechecks always ask Revit again. */
export async function inspect(snapshot?: ContextIdentity & { title?: string | null }) {
  if (snapshot && key?.documentId === snapshot.documentId && key.revision === snapshot.revision) return
  invalidate({ kind: 'loading' })
  const mine = ticket
  try {
    if (!snapshot) {
      const current = await request('project.getSnapshot', {})
      if (mine !== ticket) return
      if (current?.state !== 'active' || !current.documentId || typeof current.revision !== 'number') return changed(null)
      snapshot = { documentId: current.documentId, revision: current.revision, title: current.title }
    }
    const asked = { documentId: snapshot.documentId, revision: snapshot.revision }
    key = asked
    activeDocument.set(asked.documentId)
    const reply = await request('plateau.context.inspect', asked)
    if (mine !== ticket) return
    const inventory = readInventory(reply, asked)
    if (!inventory || inventory === 'stale') return refuseInventory(inventory)
    manageInventory.set({ kind: 'ready', inventory, groups: groupEntries(inventory.entries), title: snapshot.title ?? '' })
  } catch (err) {
    if (mine === ticket) refuseInventory(refusalOf(err))
  }
}

type Action = 'remove' | 'reload' | 'unload'
interface ManageJob {
  running: boolean
  cancelling: boolean
  handle?: JobHandle<Result>
  documentId: string
  entryId: string
  partitionLabel: string
  representation: string
  action: Action
  progress?: JobProgress
  result?: Result
  error?: Refusal
  errorCode?: string
  protectionReasons: string[]
  cancelled: boolean
}

export const manageJob = writable<ManageJob | null>(null)

export function cancelManage() {
  const job = get(manageJob)
  if (!job?.running || job.cancelling) return
  manageJob.set({ ...job, cancelling: true })
  job.handle?.cancel()
}

export function completion(action: Action, representation?: string) {
  const $t = get(t)
  if (action === 'remove') return $t('Import.Manage.Removed', 'Removed from Revit. Press Ctrl+Z to undo.')
  if (action === 'unload') return $t('Import.Manage.UnloadedOk', 'Linked Revit model unloaded. Cannot be undone.')
  if (representation === 'linked-rvt') return $t('Import.Manage.ReloadedRvt', 'Linked Revit model reloaded. Cannot be undone.')
  return $t('Import.Manage.Reloaded', 'Linked DXF reloaded.')
}

export async function runManage(entry: ContextEntry, action: Action) {
  const view = get(manageInventory)
  if (get(manageJob)?.running || view.kind !== 'ready' || !view.inventory.entries.includes(entry) || !entry.supportedActions.includes(action)) return
  const { documentId, revision } = view.inventory
  const { entryId, representation } = entry
  const job: ManageJob = { documentId, entryId, action, representation, partitionLabel: entry.partition,
    running: true, cancelling: false, protectionReasons: [], cancelled: false }
  manageJob.set(job)
  try {
    const handle = startJob<Result>(`plateau.context.${action}`, { documentId, revision, entryId }, {
      onProgress: progress => manageJob.update(current => current && { ...current, progress })
    })
    manageJob.set({ ...job, handle })
    const result = await handle.result
    const expectedUndoable = action === 'remove' || (action === 'reload' && representation === 'linked-dxf')
    const expectedLinkStatus = action === 'reload' ? 'loaded' : action === 'unload' ? 'unloaded' : null
    if (result?.documentId !== documentId || result.entryId !== entryId || result.previousRevision !== revision
      || typeof result.newRevision !== 'number' || !Number.isInteger(result.newRevision) || result.newRevision <= revision
      || result.action !== action || result.undoable !== expectedUndoable || (result.linkStatus ?? null) !== expectedLinkStatus) throw new Error()
    manageJob.set({ ...job, running: false, result })
    if (get(activeDocument) === documentId) {
      if (key && key.revision < result.newRevision) invalidate({ kind: 'stale', reason: 'revision' })
      toasts.show({ tone: 'success', title: completion(action, representation), message: entry.partition })
    }
  } catch (err) {
    const cancelled = err instanceof JobCancelledError
    const error = cancelled ? undefined : refusalOf(err) ?? 'unavailable'
    const errorCode = err instanceof BridgeError ? err.code : undefined
    const protectionReasons = error === 'protected' && err instanceof BridgeError ? err.message.split(',') : []
    manageJob.set({ ...job, running: false, cancelled, error, errorCode, protectionReasons })
    if (get(manageInventory) === view && (error === 'stale' || error === 'no-project')) refuseInventory(error)
  }
}
