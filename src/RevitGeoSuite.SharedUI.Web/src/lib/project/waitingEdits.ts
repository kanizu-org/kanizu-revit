import { request } from '$lib/bridge/rpc'

/** GDB edits that wait in the open model's drift file, or null when Revit could not say. */
export type WaitingEdits = { count: number; path: string } | null

/** Reads how many GDB edits wait for the open model. Read-only; a failure reads as "not known". */
export async function readWaitingEdits(): Promise<WaitingEdits> {
  try {
    const waiting = await request('gisDrift.waiting', {})
    return { count: waiting?.count ?? 0, path: waiting?.path ?? '' }
  } catch {
    return null
  }
}
