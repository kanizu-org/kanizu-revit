import { get } from 'svelte/store'
import { BridgeError, request } from '$lib/bridge/rpc'
import { adoptProjectSnapshot, hasProject, projectSnapshot, refreshProjectSnapshot, type ProjectSnapshot } from './snapshot'

// "Was the survey point elevation set from T.P.?" belongs to the project. Only the answer Revit
// reports for the project's current frame counts: nothing here reads one out of a vertical EPSG
// code, an earlier export or a previous placement, and anything unclear is unanswered or stale.

export type HeightDatumAnswer = 'TP' | 'notTp'

export type HeightDatumReview =
  | { kind: 'noProject' }
  /** Revit cannot verify the placement, so the question cannot be answered yet. */
  | { kind: 'noFrame'; previous: HeightDatumAnswer | null }
  | { kind: 'unanswered'; frame: string }
  /** An answer exists, but for a placement that no longer matches. It does not apply. */
  | { kind: 'stale'; frame: string; previous: HeightDatumAnswer }
  | { kind: 'answered'; frame: string; answer: HeightDatumAnswer }

function parseAnswer(value: unknown): HeightDatumAnswer | null {
  return value === 'TP' || value === 'notTp' ? value : null
}

export function reviewHeightDatum(snapshot: ProjectSnapshot): HeightDatumReview {
  if (!hasProject(snapshot)) return { kind: 'noProject' }
  const answer = parseAnswer(snapshot.heightDatumAnswer)
  const frame = typeof snapshot.heightDatumFrame === 'string' && snapshot.heightDatumFrame.trim() ? snapshot.heightDatumFrame : null
  if (!frame) return { kind: 'noFrame', previous: answer }
  if (!answer) return { kind: 'unanswered', frame }
  // Only an explicit "not stale" makes the answer current.
  if (snapshot.heightDatumStale !== false) return { kind: 'stale', frame, previous: answer }
  return { kind: 'answered', frame, answer }
}

/** The `heightDatum` an export sends: TP only for a current, verified yes. Revit checks it again. */
export function exportHeightDatum(snapshot: ProjectSnapshot): 'TP' | 'unknown' {
  const review = reviewHeightDatum(snapshot)
  return review.kind === 'answered' && review.answer === 'TP' ? 'TP' : 'unknown'
}

/** What the user reviewed when they answered; Revit refuses the answer if any of it changed. */
export type ReviewedProject = { documentId: string; revision: number; heightDatumFrame: string }

export type ConfirmOutcome =
  | { kind: 'saved'; answer: HeightDatumAnswer }
  /** Revit refused before writing. `reviewAgain`: the project is no longer what the user reviewed. */
  | { kind: 'refused'; code: string; message: string; reviewAgain: boolean }
  /** No confirmation that the answer was saved. The project is read again to show what the model holds. */
  | { kind: 'failed'; message: string }
  /** Another project became active before the reply; nothing about it is shown. */
  | { kind: 'superseded' }

const REVIEW_AGAIN = new Set(['HEIGHT_DATUM_REVIEW_STALE', 'HEIGHT_DATUM_DOCUMENT_CHANGED', 'HEIGHT_DATUM_FRAME_UNAVAILABLE'])

/** Stores the user's deliberate answer for the project they reviewed. The only call here that changes a model. */
export async function confirmHeightDatum(reviewed: ReviewedProject, answer: HeightDatumAnswer): Promise<ConfirmOutcome> {
  const stillShown = () => get(projectSnapshot).documentId === reviewed.documentId
  try {
    const next = await request('project.confirmHeightDatum', { ...reviewed, answer })
    if (!stillShown()) return { kind: 'superseded' }
    const mine = !!next && next.state === 'active' && next.documentId === reviewed.documentId
    if (!mine || !adoptProjectSnapshot(next)) void refreshProjectSnapshot()
    const after = mine ? reviewHeightDatum(next) : null
    return after?.kind === 'answered' && after.answer === answer ? { kind: 'saved', answer } : { kind: 'failed', message: '' }
  } catch (err) {
    if (!stillShown()) return { kind: 'superseded' }
    void refreshProjectSnapshot()
    const message = err instanceof Error ? err.message : ''
    if (err instanceof BridgeError && err.code.startsWith('HEIGHT_DATUM_')) {
      return { kind: 'refused', code: err.code, message, reviewAgain: REVIEW_AGAIN.has(err.code) }
    }
    return { kind: 'failed', message }
  }
}
