import { get, writable } from 'svelte/store'
import { startJob } from '$lib/bridge/jobs'
import type { CesiumExportRunRequest, CesiumExportRunResponse, JobProgress } from '$lib/bridge/contracts.generated'

export interface CesiumJob {
  /** What the running or last export sent; null before the first one. */
  request: CesiumExportRunRequest | null
  running: boolean
  progress: JobProgress | null
  result: CesiumExportRunResponse | null
  error: string | null
}

/**
 * The window's Export to Cesium run. It lives outside ExportRoute, so a run and its outcome outlast a visit to
 * another page: Export shows the running panel again on return, and nothing can start a second run beside it.
 */
export const cesiumJob = writable<CesiumJob>({ request: null, running: false, progress: null, result: null, error: null })

export function setCesiumError(error: string | null): void {
  cesiumJob.update((job) => ({ ...job, error }))
}

export function clearCesiumOutcome(): void {
  cesiumJob.update((job) => ({ ...job, result: null, error: null }))
}

/** Runs one export unless one is already running. `prepare` runs first, while the run already counts as running. */
export async function runCesiumJob(request: CesiumExportRunRequest, prepare: () => Promise<void>): Promise<void> {
  if (get(cesiumJob).running) return
  cesiumJob.set({ request, running: true, progress: null, result: null, error: null })
  await prepare()
  const job = startJob<CesiumExportRunResponse>('cesium.export.run', request, {
    onProgress: (progress) => cesiumJob.update((current) => ({ ...current, progress }))
  })
  try {
    const result = await job.result
    cesiumJob.update((current) => ({ ...current, running: false, result }))
  } catch (err: any) {
    cesiumJob.update((current) => ({ ...current, running: false, error: err?.message ?? 'Export to Cesium failed' }))
  }
}
