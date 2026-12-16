import { get, writable } from 'svelte/store'
import { on, request } from '$lib/bridge/rpc'
import type { ProjectSnapshotResponse } from '$lib/bridge/contracts.generated'

// One snapshot of the open Revit project for the whole frame: the header, the status bar and any review
// that binds to a document and revision. Only the newest request may land, so a late reply for the
// previous project can never repopulate the header or a review after a switch.

export type ProjectSnapshot = ProjectSnapshotResponse

export const NO_PROJECT: ProjectSnapshot = { state: 'none', revision: 0 }

export const projectSnapshot = writable<ProjectSnapshot>(NO_PROJECT)

let generation = 0

/** Whether the snapshot has a project that mutations may target. */
export function hasProject(snapshot: ProjectSnapshot): boolean {
  return snapshot.state === 'active' && !!snapshot.documentId
}

/** Reads the snapshot again. Resolves with the newest snapshot, even when another refresh overtook this one. */
export async function refreshProjectSnapshot(): Promise<ProjectSnapshot> {
  const mine = ++generation
  try {
    const next = await request('project.getSnapshot', {})
    if (mine === generation) projectSnapshot.set(next && next.state === 'active' ? next : { ...NO_PROJECT, revision: next?.revision ?? 0 })
  } catch {
    // An unreadable project disables mutations rather than leaving the previous one in place.
    if (mine === generation) projectSnapshot.set(NO_PROJECT)
  }
  return get(projectSnapshot)
}

/**
 * Shows a snapshot that a change to the model returned. Refused, with false, when another project is
 * shown or a newer revision already is, so a late reply never replaces newer state.
 */
export function adoptProjectSnapshot(next: ProjectSnapshot): boolean {
  const shown = get(projectSnapshot)
  if (next.state !== 'active' || !next.documentId || next.documentId !== shown.documentId || next.revision < shown.revision) return false
  projectSnapshot.set(next)
  return true
}

/** Forgets the shown project at once, so nothing reads it while the next snapshot loads. */
function clearProject(): void {
  generation++
  projectSnapshot.set(NO_PROJECT)
}

/**
 * Keeps the snapshot current: a different document clears it immediately, and any document, revision or
 * status change reads it again. Returns the unsubscribe function.
 */
export function watchProjectSnapshot(): () => void {
  const offDocument = on('document.changed', (evt) => {
    if ((evt?.documentId || null) !== (get(projectSnapshot).documentId || null)) clearProject()
    void refreshProjectSnapshot()
  })
  const offProject = on('project.changed', (evt) => {
    const shown = get(projectSnapshot)
    if ((evt?.documentId || null) !== (shown.documentId || null)) {
      clearProject()
    } else {
      if (evt.revision <= shown.revision) return
      // Invalidate reviews before the asynchronous metadata read can return.
      projectSnapshot.set({ ...shown, revision: evt.revision })
    }
    void refreshProjectSnapshot()
  })
  // Something outside the model changed, such as GDB edits from Kanizu: the revision stays, so only read again.
  const offStatus = on('project.statusChanged', (evt) => {
    if ((evt?.documentId || null) === (get(projectSnapshot).documentId || null)) void refreshProjectSnapshot()
  })
  return () => {
    offDocument()
    offProject()
    offStatus()
  }
}
