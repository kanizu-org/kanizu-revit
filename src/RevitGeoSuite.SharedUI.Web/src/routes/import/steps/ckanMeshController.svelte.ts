// Looking inside one geospatial.jp ZIP and downloading some of its grids. Everything shown or sent
// belongs to one archive, folder and project: a change to any of them clears it, and a reply that
// was asked for before the change is dropped.
import { request } from '$lib/bridge/rpc'
import { JobCancelledError, startJob, type JobProgress } from '$lib/bridge/jobs'
import type { PlateauCkanDownloadResponse } from '$lib/bridge/contracts.generated'
import { parseMeshInspection, type CkanMesh } from './ckanMeshes'

export interface CkanMeshContext {
  code: string
  year: string
  areaName: string
  destinationFolder: string
  /** The single ticked ZIP, or null when the selection is anything else. */
  resource: { url: string; fileName: string } | null
}

export type MeshLookup =
  | { status: 'idle' }
  | { status: 'checking' }
  | { status: 'failed'; reason: 'unsupported' | 'invalid' | 'tooMany' | 'error'; count?: number; message?: string }
  | { status: 'ready'; key: string; fileName: string; archiveStamp: string; meshes: CkanMesh[] }

interface Dependencies {
  /** The area, year, folder and ZIP as they are now. */
  context: () => CkanMeshContext | null
  /** True while the page is busy with something else for the same download. */
  blocked: () => boolean
  /** A partial package was published at this folder. */
  onDownloaded: (folderPath: string) => void | Promise<void>
}

const keyOf = (context: CkanMeshContext | null) =>
  context?.resource ? JSON.stringify([context.code, context.year, context.areaName, context.destinationFolder, context.resource.url]) : ''

export function createCkanMeshController(deps: Dependencies) {
  let lookup = $state<MeshLookup>({ status: 'idle' })
  let selected = $state<Set<string>>(new Set())
  let download = $state<{ progress: JobProgress | null } | null>(null)
  let downloadError = $state<{ message: string } | null>(null)
  // Raised by every clear and every new look. Work started under an older number is dropped.
  let generation = 0
  let cancelJob: (() => void) | null = null

  const busy = () => lookup.status === 'checking' || download !== null

  /** Forgets the inspection and the ticks, and asks the host to stop a grid download in progress. */
  function clear() {
    generation++
    cancelJob?.()
    cancelJob = null
    lookup = { status: 'idle' }
    selected = new Set()
    download = null
    downloadError = null
  }

  /** Reads the grid list of the one ticked ZIP. It downloads nothing. */
  async function check() {
    const context = deps.context()
    if (!context?.resource || busy() || deps.blocked()) return
    const run = ++generation
    const key = keyOf(context)
    selected = new Set()
    downloadError = null
    lookup = { status: 'checking' }

    let reply: unknown
    try {
      reply = await request<unknown>('plateau.ckanDownloadCheck', {
        code: context.code,
        year: context.year,
        areaName: context.areaName,
        destinationFolder: context.destinationFolder,
        resourceUrls: [context.resource.url],
        inspectMeshes: true
      })
    } catch (err) {
      if (run !== generation) return
      lookup = { status: 'failed', reason: 'error', message: err instanceof Error ? err.message : '' }
      return
    }
    if (run !== generation) return
    if (keyOf(deps.context()) !== key) {
      lookup = { status: 'idle' }
      return
    }

    const inspection = parseMeshInspection(reply)
    lookup = inspection.ok
      ? { status: 'ready', key, fileName: context.resource.fileName || context.resource.url, archiveStamp: inspection.archiveStamp, meshes: inspection.meshes }
      : { status: 'failed', reason: inspection.reason, count: inspection.reason === 'tooMany' ? inspection.count : undefined }
  }

  /** Stops waiting for the grid list. The reply, if it still comes, is dropped. */
  function stopCheck() {
    if (lookup.status !== 'checking') return
    generation++
    lookup = { status: 'idle' }
  }

  function toggle(meshId: string) {
    if (lookup.status !== 'ready' || download !== null || !lookup.meshes.some((mesh) => mesh.meshId === meshId)) return
    const next = new Set(selected)
    if (!next.delete(meshId)) next.add(meshId)
    selected = next
  }

  function failDownload(message: string) {
    clear()
    downloadError = { message }
  }

  /** Downloads the ticked grids of the inspected ZIP as a partial package. */
  async function downloadSelected() {
    if (lookup.status !== 'ready' || selected.size === 0 || busy() || deps.blocked()) return
    const context = deps.context()
    if (!context?.resource || keyOf(context) !== lookup.key) {
      clear()
      return
    }
    const meshIds = lookup.meshes.filter((mesh) => selected.has(mesh.meshId)).map((mesh) => mesh.meshId)
    const run = generation
    downloadError = null
    download = { progress: null }

    const job = startJob<PlateauCkanDownloadResponse>('plateau.ckanDownload', {
      code: context.code,
      year: context.year,
      resourceUrls: [context.resource.url],
      destinationFolder: context.destinationFolder,
      areaName: context.areaName,
      meshIds,
      archiveStamp: lookup.archiveStamp
    }, { onProgress: (progress) => { if (run === generation) download = { progress } } })
    cancelJob = job.cancel

    let folderPath: string
    try {
      const result = await job.result
      if (run !== generation) return
      folderPath = typeof result?.folderPath === 'string' ? result.folderPath : ''
    } catch (err) {
      if (run !== generation) return
      cancelJob = null
      download = null
      // A cancelled download leaves the list and the ticks for another try.
      if (!(err instanceof JobCancelledError)) failDownload(err instanceof Error ? err.message : '')
      return
    }
    cancelJob = null
    download = null
    if (!folderPath.trim()) {
      failDownload('')
      return
    }
    await deps.onDownloaded(folderPath)
  }

  return {
    get lookup() { return lookup },
    get selected() { return selected },
    get downloading() { return download !== null },
    get progress() { return download?.progress ?? null },
    get downloadError() { return downloadError },
    /** A look or a grid download is running. */
    get busy() { return busy() },
    /** The page is busy with the whole-file download. */
    get blocked() { return deps.blocked() },
    /** Whether exactly one ZIP is ticked, so there is something to inspect. */
    get canCheck() { return deps.context()?.resource != null },
    clear,
    check,
    stopCheck,
    toggle,
    downloadSelected,
    cancelDownload: () => cancelJob?.(),
    dismissDownloadError: () => { downloadError = null }
  }
}

export type CkanMeshController = ReturnType<typeof createCkanMeshController>
