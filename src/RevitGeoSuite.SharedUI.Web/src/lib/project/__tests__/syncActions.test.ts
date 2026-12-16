import { describe, expect, it } from 'vitest'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'
import ribbonLayout from '../../../../../RevitGeoSuite.Shell/KanizuRibbonLayout.cs?raw'
import pullCommand from '../../../../../RevitGeoSuite.Shell/Commands/KanizuSyncPullCommand.cs?raw'
import sendCommand from '../../../../../RevitGeoSuite.Shell/Commands/KanizuSyncSendCommand.cs?raw'
import { parseUiLocalizer } from '$lib/bridge/mock/strings'
import { SYNC_ACTIONS, nextSyncAction } from '../syncActions'

describe('Kanizu Sync actions', () => {
  it('open the same routes with the same words from the ribbon menu and the web shell', () => {
    expect(pullCommand).toContain(`public const string Route = "${SYNC_ACTIONS.pull.route}";`)
    expect(sendCommand).toContain(`public const string Route = "${SYNC_ACTIONS.send.route}";`)
    expect(ribbonLayout).toContain(`SyncPullKey = "${SYNC_ACTIONS.pull.labelKey}";`)
    expect(ribbonLayout).toContain(`SyncSendKey = "${SYNC_ACTIONS.send.labelKey}";`)

    const tables = parseUiLocalizer(uiLocalizerSource)
    for (const { labelKey, fallback } of Object.values(SYNC_ACTIONS)) {
      expect(tables.english[labelKey]).toBe(fallback)
      expect(tables.japanese[labelKey], labelKey).toMatch(/[぀-鿿]/)
    }
    expect(tables.english['Sync.Action.PullCount']).toBe('Pull latest ({0})')
    expect(tables.japanese['Sync.Action.PullCount']).toBe(`${tables.japanese['Sync.Action.Pull']}（{0}）`)
  })

  it('follow the host round-trip word: pull GDB edits first, send a newer export, nothing otherwise', () => {
    expect(['gdbAhead', 'bothChanged', 'revitAhead', 'inSync', 'blocked', null, 'somethingNew'].map(nextSyncAction)).toEqual([
      'pull',
      'pull',
      'send',
      null,
      null,
      null,
      null
    ])
  })
})
