import { get, writable } from 'svelte/store'
import type { BootstrapCreateRunRequest, BootstrapSyncRunResponse, JobProgress } from '$lib/bridge/contracts.generated'
import { JobCancelledError, startJob, type JobHandle } from '$lib/bridge/jobs'
import { BridgeError } from '$lib/bridge/rpc'
import { notifyProjectContextChanged } from '$lib/projectContext'
import { refreshProjectSnapshot } from './snapshot'
import type { ReceiveParts } from './receive'

export type BundleFields = {
  manifestPath: string
  saveAsRvtPath: string
  explicitTemplatePath: string
  dxfOutputDirectory: string
  parts: ReceiveParts
}

type BundleJob = {
  submittedRequest: BootstrapCreateRunRequest | null
  target: (BundleFields & { stationName: string }) | null
  running: boolean
  cancelling: boolean
  handle: JobHandle<BootstrapSyncRunResponse> | null
  progress: JobProgress | null
  result: BootstrapSyncRunResponse | null
  error: string | null
  errorCode: string | null
  cancelled: boolean
}

const idle: BundleJob = {
  submittedRequest: null, target: null, running: false, cancelling: false, handle: null,
  progress: null, result: null, error: null, errorCode: null, cancelled: false
}
export const bundleSyncJob = writable<BundleJob>(idle)

let pendingBundleManifest = ''
export function receiveBundle(path: string) {
  pendingBundleManifest = path
  window.location.hash = '/sync/receive'
}

export function takeBundleManifest() {
  const path = pendingBundleManifest
  pendingBundleManifest = ''
  return path
}

export function clearBundleJob() {
  if (!get(bundleSyncJob).running) bundleSyncJob.set(idle)
}

export function cancelBundleJob() {
  const { handle, cancelling } = get(bundleSyncJob)
  if (!handle || cancelling) return
  bundleSyncJob.update(job => ({ ...job, cancelling: true }))
  handle.cancel() // Only the host knows if the job passed its commit point.
}

export async function createFromBundle(planId: string, stationName: string, fields: BundleFields) {
  if (get(bundleSyncJob).running) return
  const target = { ...fields, parts: { ...fields.parts }, stationName }
  const submittedRequest = { planId, saveAsRvtPath: target.saveAsRvtPath }
  bundleSyncJob.set({ ...idle, submittedRequest, target, running: true })
  try {
    const handle = startJob<BootstrapSyncRunResponse>('bootstrapSync.create.run', submittedRequest, {
      onProgress: progress => bundleSyncJob.update(job => ({ ...job, progress }))
    })
    bundleSyncJob.update(job => ({ ...job, handle }))
    const result = await handle.result
    bundleSyncJob.update(job => ({ ...job, result }))
    void refreshProjectSnapshot()
    notifyProjectContextChanged()
  } catch (err) {
    bundleSyncJob.update(job => err instanceof JobCancelledError ? { ...job, cancelled: true } : {
      ...job, error: err instanceof Error ? err.message : String(err), errorCode: err instanceof BridgeError ? err.code : null
    })
  } finally {
    bundleSyncJob.update(job => ({ ...job, running: false, cancelling: false, handle: null }))
  }
}
