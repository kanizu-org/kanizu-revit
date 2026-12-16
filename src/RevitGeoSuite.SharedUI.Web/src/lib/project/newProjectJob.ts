import { get, writable } from 'svelte/store'
import type {
  JobProgress, NewProjectGenerateStarterKitResponse, NewProjectRunRequest, NewProjectRunResponse,
  NewProjectValidateResponse
} from '$lib/bridge/contracts.generated'
import { JobCancelledError, startJob, type JobHandle } from '$lib/bridge/jobs'
import { BridgeError, request } from '$lib/bridge/rpc'
import { notifyProjectContextChanged } from '$lib/projectContext'
import { refreshProjectSnapshot } from './snapshot'

interface Job<T> {
  running: boolean
  cancelling: boolean
  handle: JobHandle<T> | null
  progress: JobProgress | null
  result: T | null
  error: string | null
  errorCode: string | null
  cancelled: boolean
}

interface KitJob extends Job<NewProjectGenerateStarterKitResponse> {
  lastGeneratedTemplatePath: string | null
  pendingGeneratedTemplatePath: string | null
}

interface RunJob extends Job<NewProjectRunResponse> {
  submittedRequest: NewProjectRunRequest | null
  target: { mode: string; documentId?: string | null; revision?: number | null; documentTitle?: string | null; saveAsRvtPath?: string | null } | null
}

const idle = {
  running: false, cancelling: false, handle: null, progress: null, result: null,
  error: null, errorCode: null, cancelled: false
}

// These belong to the window, not a particular visit to /project/new.
export const starterKit = writable<KitJob>({ ...idle, lastGeneratedTemplatePath: null, pendingGeneratedTemplatePath: null })
export const run = writable<RunJob>({ ...idle, submittedRequest: null, target: null })

function failure(err: unknown) {
  if (err instanceof JobCancelledError) return { cancelled: true }
  return { error: err instanceof Error ? err.message : String(err), errorCode: err instanceof BridgeError ? err.code : null }
}

export function cancelNewProjectJob() {
  const current = get(run)
  const { handle, cancelling } = current.running ? current : get(starterKit)
  if (!handle || cancelling) return
  if (current.running) run.update(job => ({ ...job, cancelling: true }))
  else starterKit.update(job => ({ ...job, cancelling: true }))
  handle.cancel() // A committed job can still succeed. Only the terminal event decides.
}

export function clearRun() {
  if (!get(run).running) run.set({ ...idle, submittedRequest: null, target: null })
}

export async function generateStarterKit(initialPath: string, title: string) {
  if (get(run).running || get(starterKit).running) return
  starterKit.update(job => ({ ...job, ...idle, running: true }))
  clearRun()
  try {
    const folder = await request('dialog.openFolder', { initialPath, title })
    if (folder.error) throw new Error(folder.error)
    if (!folder.path) return
    const handle = startJob<NewProjectGenerateStarterKitResponse>('newProject.generateStarterKit', { outputDirectory: folder.path }, {
      onProgress: progress => starterKit.update(job => ({ ...job, progress }))
    })
    starterKit.update(job => ({ ...job, handle }))
    const result = await handle.result
    starterKit.update(job => ({ ...job, result, lastGeneratedTemplatePath: result.templatePath, pendingGeneratedTemplatePath: result.templatePath }))
  } catch (err) {
    starterKit.update(job => ({ ...job, ...failure(err) }))
  } finally {
    starterKit.update(job => ({ ...job, running: false, cancelling: false, handle: null }))
  }
}

/** The caller passes a detached snapshot. Never read a newer document or form after a dialog opens. */
export async function runNewProject(submitted: NewProjectRunRequest, documentTitle: string | null | undefined,
  validate: () => Promise<NewProjectValidateResponse | null>, saveTitle: string) {
  if (get(run).running || get(starterKit).running) return
  const target = {
    mode: submitted.initializationMode, documentId: submitted.documentId, revision: submitted.revision,
    documentTitle, saveAsRvtPath: submitted.saveAsRvtPath
  }
  run.set({ ...idle, running: true, submittedRequest: submitted, target })
  starterKit.update(job => ({ ...job, ...idle }))
  try {
    const plan = await validate()
    if (!plan?.isValid) return
    if (target.mode === 'createFromTemplate' && !target.saveAsRvtPath) {
      const file = await request('dialog.saveFile', { filter: 'rvt', title: saveTitle, fileName: plan.suggestedRvtFileName })
      if (file.error) throw new Error(file.error)
      if (!file.path) return
      submitted = { ...submitted, saveAsRvtPath: file.path }
      run.update(job => ({ ...job, submittedRequest: submitted, target: { ...target, saveAsRvtPath: file.path } }))
    }
    const handle = startJob<NewProjectRunResponse>('newProject.run', submitted, {
      onProgress: progress => run.update(job => ({ ...job, progress }))
    })
    run.update(job => ({ ...job, handle }))
    const result = await handle.result
    run.update(job => ({ ...job, result }))
    void refreshProjectSnapshot()
    notifyProjectContextChanged()
  } catch (err) {
    run.update(job => ({ ...job, ...failure(err) }))
  } finally {
    run.update(job => ({ ...job, running: false, cancelling: false, handle: null }))
  }
}
