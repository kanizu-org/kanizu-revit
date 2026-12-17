import { get } from 'svelte/store'
import { BridgeError, request } from '$lib/bridge/rpc'
import type { BootstrapSyncInspectResponse, BootstrapSyncRequest, BootstrapSyncRunResponse } from '$lib/bridge/contracts.generated'
import { t } from '$lib/i18n'
import { hasProject, projectSnapshot, refreshProjectSnapshot } from './snapshot'

// Only the latest review of the current document can be applied. Echo the options
// shown at Apply so the host can also check them against its immutable review.

export const REVIEW_CODES = {
  BOOTSTRAP_REVIEW_STALE: 'BootstrapReview.StaleReview',
  BOOTSTRAP_DOCUMENT_CHANGED: 'BootstrapReview.DocumentChanged',
  BOOTSTRAP_SOURCE_CHANGED: 'BootstrapReview.SourceChanged',
  BOOTSTRAP_PLAN_EXPIRED: 'BootstrapReview.PlanExpired'
} as const

export type ReviewCode = keyof typeof REVIEW_CODES

export type BootstrapSyncOptions = Omit<BootstrapSyncRequest, 'planId' | 'documentId' | 'revision'>

export type BootstrapReview = {
  planId: string
  documentId: string
  revision: number
  options: Readonly<BootstrapSyncOptions>
  plan: BootstrapSyncInspectResponse
}

export type ReviewOutcome<T> =
  | { kind: 'ok'; value: T }
  /** The host or this client refused; `message` is in the UI language. Review again. */
  | { kind: 'refused'; code: ReviewCode; message: string }
  | { kind: 'failed'; message: string }
  /** A newer review started, or the project changed while this one waited. Ignore it. */
  | { kind: 'superseded' }

let generation = 0
let pendingId: string | null = null
let applying = false

/** Whether two sets of options ask Revit for the same sync. */
export function sameOptions(a: BootstrapSyncOptions, b: BootstrapSyncOptions): boolean {
  // All options are scalars. Property order and omitted optional values are immaterial.
  const keys = new Set([...Object.keys(a), ...Object.keys(b)] as (keyof BootstrapSyncOptions)[])
  return [...keys].every(key => a[key] === b[key])
}

export function isReviewCode(code: string): code is ReviewCode {
  return Object.prototype.hasOwnProperty.call(REVIEW_CODES, code)
}

/** The UI-language text for a refusal, falling back to the host's text, then to the code. */
export function refusalMessage(code: ReviewCode, hostText?: string): string {
  return get(t)(REVIEW_CODES[code], hostText || code)
}

function refused(code: ReviewCode, hostText?: string): ReviewOutcome<never> {
  return { kind: 'refused', code, message: refusalMessage(code, hostText) }
}

function fromError(err: unknown): ReviewOutcome<never> {
  if (err instanceof BridgeError && isReviewCode(err.code)) return refused(err.code, err.message)
  return { kind: 'failed', message: err instanceof Error ? err.message : String(err) }
}

/** Whether `review` still describes the project on screen: same document, same revision. */
export function isPreviewCurrent(review: BootstrapReview): boolean {
  const shown = get(projectSnapshot)
  return hasProject(shown) && shown.documentId === review.documentId && shown.revision === review.revision &&
    (review.plan.requiresPlannedDeletionsToApply ? pendingId === null : !!review.planId && review.planId === pendingId)
}

export function isReviewCurrent(review: BootstrapReview | null | undefined): boolean {
  return !!review?.planId && !review.plan.requiresPlannedDeletionsToApply && isPreviewCurrent(review)
}

/**
 * Inspects the manifest against the current project. Read-only; supersedes any earlier review.
 * `chosenFor` is the project state the options were chosen for, given when they only make sense
 * for that state (an authorization does). If the project has moved on, nothing is inspected.
 */
export async function reviewBootstrapSync(
  options: BootstrapSyncOptions,
  chosenFor?: { documentId: string; revision: number }
): Promise<ReviewOutcome<BootstrapReview>> {
  // A new inspection on the host expires the plan queued for application.
  if (applying) return { kind: 'superseded' }
  const mine = ++generation
  pendingId = null
  const requested = Object.freeze({ ...options })
  const snapshot = await refreshProjectSnapshot()
  if (mine !== generation) return { kind: 'superseded' }
  if (!hasProject(snapshot)) return refused('BOOTSTRAP_DOCUMENT_CHANGED')
  if (chosenFor && (snapshot.documentId !== chosenFor.documentId || snapshot.revision !== chosenFor.revision)) return refused('BOOTSTRAP_REVIEW_STALE')

  try {
    const plan = await request('bootstrapSync.inspect', {
      ...requested,
      documentId: snapshot.documentId,
      revision: snapshot.revision
    })
    const shown = get(projectSnapshot)
    if (mine !== generation || shown.documentId !== plan.documentId || shown.revision !== plan.revision ||
        snapshot.documentId !== plan.documentId || snapshot.revision !== plan.revision) return { kind: 'superseded' }
    pendingId = plan.requiresPlannedDeletionsToApply ? null : plan.planId || null
    return {
      kind: 'ok',
      value: { planId: pendingId ?? '', documentId: plan.documentId, revision: plan.revision, options: requested, plan }
    }
  } catch (err) {
    const shown = get(projectSnapshot)
    if (mine !== generation || shown.documentId !== snapshot.documentId || shown.revision !== snapshot.revision) return { kind: 'superseded' }
    return fromError(err)
  }
}

/** Applies a reviewed plan once. Any change since the review is refused before Revit is touched. */
export async function applyBootstrapSync(
  review: BootstrapReview,
  current: BootstrapSyncOptions
): Promise<ReviewOutcome<BootstrapSyncRunResponse>> {
  if (get(projectSnapshot).documentId !== review.documentId) return refused('BOOTSTRAP_DOCUMENT_CHANGED')
  if (!review.planId || review.plan.requiresPlannedDeletionsToApply || pendingId !== review.planId) return refused('BOOTSTRAP_PLAN_EXPIRED')
  if (!isReviewCurrent(review) || !sameOptions(review.options, current)) {
    pendingId = null
    return refused('BOOTSTRAP_REVIEW_STALE')
  }

  pendingId = null
  const mine = ++generation
  // Applying a plan may itself advance the document revision.
  applying = true
  const superseded = () => mine !== generation || get(projectSnapshot).documentId !== review.documentId
  try {
    const result = await request('bootstrapSync.run', {
      ...current,
      planId: review.planId,
      documentId: review.documentId,
      revision: review.revision
    })
    return superseded() ? { kind: 'superseded' } : { kind: 'ok', value: result }
  } catch (err) {
    return superseded() ? { kind: 'superseded' } : fromError(err)
  } finally {
    applying = false
    if (!superseded()) void refreshProjectSnapshot()
  }
}
