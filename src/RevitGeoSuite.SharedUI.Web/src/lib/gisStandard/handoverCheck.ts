import { get, writable } from 'svelte/store'
import { BridgeError, request } from '$lib/bridge/rpc'
import { JobCancelledError, startJob, type JobProgress } from '$lib/bridge/jobs'
import type { HandoverCheckReport, HandoverCheckRule } from '$lib/bridge/contracts.generated'
import type { Tone } from '$lib/kit'
import { hasProject, projectSnapshot, refreshProjectSnapshot, type ProjectSnapshot } from '$lib/project/snapshot'

// The Contractor Handover Check on Check: one host job at a time, bound to the document and revision the
// page showed when it started. The state lives here, not in the page, so a check keeps running and keeps
// its result while the page or the tab is left. Every value names its document; the page shows only the
// ones for the model on screen.

export const STALE_CODE = 'HANDOVER_CHECK_STALE'

export type HandoverRun = {
  documentId: string
  progress: JobProgress | null
  cancelling: boolean
  cancel: () => void
}

export type HandoverFailure = { documentId: string; cancelled: boolean; stale: boolean; message: string }

export type HandoverState = {
  run: HandoverRun | null
  /** The last check of a model, as Revit reported it. */
  report: HandoverCheckReport | null
  failure: HandoverFailure | null
}

export const handoverCheck = writable<HandoverState>({ run: null, report: null, failure: null })

let readGeneration = 0

/** Reads the last check of the active model again, so its `current` mark follows saves and edits. */
export async function readLatestHandover(documentId: string | null): Promise<void> {
  const mine = ++readGeneration
  if (!documentId) return
  try {
    const { report } = await request('handover.check.getLatest', {})
    if (mine !== readGeneration || get(handoverCheck).run?.documentId === documentId) return
    // Revit holds no check for this model: keep one the page already has only if it is another model's.
    handoverCheck.update((state) => ({
      ...state,
      report: report && report.documentId === documentId ? report : state.report?.documentId === documentId ? null : state.report
    }))
  } catch {
    // Unreadable: keep what is shown rather than claim there was no check.
  }
}

/** Starts the check for the snapshot's model. Does nothing without a project or while a check runs. */
export async function runHandoverCheck(snapshot: ProjectSnapshot): Promise<void> {
  if (!hasProject(snapshot) || get(handoverCheck).run) return
  const documentId = snapshot.documentId!
  readGeneration++
  const job = startJob<HandoverCheckReport>(
    'handover.check.run',
    { documentId, revision: snapshot.revision },
    {
      onProgress: (progress) =>
        handoverCheck.update((state) => (state.run?.documentId === documentId ? { ...state, run: { ...state.run, progress } } : state))
    }
  )
  handoverCheck.update((state) => ({ ...state, failure: null, run: { documentId, progress: null, cancelling: false, cancel: job.cancel } }))
  try {
    const report = await job.result
    handoverCheck.update((state) => ({ ...state, run: null, report }))
  } catch (err) {
    const stale = err instanceof BridgeError && err.code === STALE_CODE
    handoverCheck.update((state) => ({
      ...state,
      run: null,
      failure: { documentId, cancelled: err instanceof JobCancelledError, stale, message: err instanceof Error ? err.message : String(err) }
    }))
    // The page showed an older model: read it again, so the next press binds to what Revit has now.
    if (stale) void refreshProjectSnapshot()
  }
  // However the check ended, edits and saves while it ran were not read, and a result says only what Revit saw as
  // it ended: read the last check of the model now on screen, which may no longer be the one checked, and so
  // overtake every read that started during the run. Without a model there is nothing to read.
  void readLatestHandover(get(projectSnapshot).documentId ?? null)
}

/** Asks Revit to stop the running check. A check already inside Revit finishes, and its result is then discarded. */
export function cancelHandoverCheck(): void {
  const run = get(handoverCheck).run
  if (!run || run.cancelling) return
  handoverCheck.update((state) => (state.run ? { ...state, run: { ...state.run, cancelling: true } } : state))
  run.cancel()
}

export const VERDICT: Record<string, { tone: Extract<Tone, 'success' | 'warning' | 'danger'>; key: string; fallback: string }> = {
  pass: { tone: 'success', key: 'Handover.Verdict.Pass', fallback: 'Pass' },
  passWithWaivers: { tone: 'warning', key: 'Handover.Verdict.PassWithWaivers', fallback: 'Pass with waivers' },
  fail: { tone: 'danger', key: 'Handover.Verdict.Fail', fallback: 'Fail' }
}

export function verdictOf(report: HandoverCheckReport) {
  return VERDICT[report.verdict] ?? VERDICT.fail
}

export const RULE_STATUS: Record<string, { tone: Tone; key: string; fallback: string }> = {
  fail: { tone: 'danger', key: 'Handover.Status.Fail', fallback: 'Fail' },
  warn: { tone: 'warning', key: 'Handover.Status.Warn', fallback: 'Warning' },
  pass: { tone: 'success', key: 'Handover.Status.Pass', fallback: 'Pass' },
  notApplicable: { tone: 'neutral', key: 'Handover.Status.NotApplicable', fallback: 'Not applicable' }
}

/** Pass, warning, failure and waived counts for the summary strip. A waived failure counts as waived only. */
export function ruleCounts(rules: HandoverCheckRule[]) {
  return {
    pass: rules.filter((rule) => rule.status === 'pass').length,
    warn: rules.filter((rule) => rule.status === 'warn' && !rule.waived).length,
    fail: rules.filter((rule) => rule.status === 'fail' && !rule.waived).length,
    waived: rules.filter((rule) => rule.waived).length
  }
}
