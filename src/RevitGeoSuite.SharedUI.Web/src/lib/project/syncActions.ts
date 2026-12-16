// The two things Kanizu Sync does, named once for the web shell and the Revit ribbon. The ribbon's
// Kanizu Sync menu opens the same routes with the same UiLocalizer keys; tokens of that are pinned in
// __tests__/syncActions.test.ts, so the two cannot drift apart.

export type SyncAction = 'pull' | 'send'

export const SYNC_ACTIONS: Record<SyncAction, { route: string; labelKey: string; fallback: string }> = {
  pull: { route: '/sync/review', labelKey: 'Sync.Action.Pull', fallback: 'Pull latest' },
  send: { route: '/sync/send', labelKey: 'Sync.Action.Send', fallback: 'Send changes' }
}

/**
 * What the host's round-trip word asks for next: GDB edits wait (pull them first when both sides
 * changed), or a newer export waits for the GDB. In sync, Blocked and an unknown word ask for nothing.
 */
export function nextSyncAction(syncState: string | null | undefined): SyncAction | null {
  switch (syncState) {
    case 'gdbAhead':
    case 'bothChanged':
      return 'pull'
    case 'revitAhead':
      return 'send'
    default:
      return null
  }
}
