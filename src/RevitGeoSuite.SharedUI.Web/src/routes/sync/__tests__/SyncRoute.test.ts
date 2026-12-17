import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { MUTATING, activeProject, hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'
import { PROJECT_CONTEXT_CHANGED_EVENT } from '$lib/projectContext'

const BUNDLE = 'D:/synthetic/bundle/kanizu-bootstrap.json'
const ADOPTION_REFUSAL =
  "Populated document has no bound stationUuid; adopting station 'Shin-Example' (uuid-1) requires explicit AllowProjectAdoption authorization."
const REANCHOR_REFUSAL = 'Incoming anchor (revision 4) differs from adopted placement (dx=1.250). Re-anchoring requires explicit AllowReanchor authorization.'
const FOLDER_A = 'D:/synthetic/stations/A'
const FOLDER_B = 'D:/synthetic/stations/B'
const HIGASHI = { station: { id: 'st-2', name: 'Higashi-Example' } }

function plan(documentId = 'doc-a', revision = 7, planId = 'plan-1') {
  return {
    planId,
    documentId,
    revision,
    stationId: 'st-2',
    stationName: 'Higashi-Example',
    stationNameJa: '東サンプル',
    stationUuid: 'uuid-2',
    modelId: 'model-a',
    anchorRevision: 4,
    projectEpsg: 6677,
    verticalDatumEpsg: 6695,
    northReference: 'grid',
    dxfOutputDirectory: 'D:/synthetic/bundle-dxf-ref',
    coordinateAction: 'UpdateSharedCoordinates',
    orderedSteps: ['coordinates', 'levels'],
    levels: [
      { id: 'L1', name: '1F', ordinal: 0, elevationTpM: 3.5, internalElevationM: 0, action: 'ReuseExistingLevel', matchMethod: 'level_id', needsFloorPlanView: false },
      { id: 'B1', name: 'B1F', ordinal: -1, elevationTpM: -2.25, internalElevationM: -5.75, action: 'CreateLevel', matchMethod: 'none', needsFloorPlanView: true }
    ],
    siteMapDxf: { action: 'CreateNewLink', fileName: 'KNZ_Ref_SiteMap.dxf', outputPath: 'D:/synthetic/bundle-dxf-ref/KNZ_Ref_SiteMap.dxf', thisViewOnly: false, isMigrationFromLegacyBundleDir: false },
    floorGdbDxfs: [
      { action: 'ReloadExistingLink', fileName: 'KNZ_Ref_GDB_1F.dxf', levelName: '1F', outputPath: 'x', thisViewOnly: true, isMigrationFromLegacyBundleDir: false },
      { action: 'CreateNewLink', fileName: 'KNZ_Ref_GDB_B1F.dxf', levelName: 'B1F', outputPath: 'y', thisViewOnly: true, isMigrationFromLegacyBundleDir: false }
    ],
    legacyFilesForCleanup: [],
    contextBuildings3D: { action: 'ReplaceExisting', elementName: 'KNZ_Context', buildingCount: 12, skippedByCap: 0 },
    shellImportAction: 'ExecuteImport',
    verticalImportAction: 'SkipMissingFile',
    warnings: ['Level B1F has no matching view template.']
  }
}

function omissions(enabled = false, blocked = false) {
  const item = { kind: 'void', schema: 'kanizu.vertical-circulation', syncKey: 'void:cut', levelName: '1F', elementCount: 2, diagnosticId: 'cut' }
  return {
    ...plan('doc-a', 7, blocked ? '' : enabled ? 'on' : 'off'),
    requiresPlannedDeletionsToApply: blocked, allowPlannedDeletions: enabled,
    eligibleDeleteCount: 1, eligibleDeleteElementCount: 2, eligibleDeletions: [item],
    plannedDeleteCount: enabled ? 1 : 0, plannedDeleteElementCount: enabled ? 2 : 0,
    preservedOmittedItems: [{ ...item, syncKey: 'void:kept', reasonCode: 'pinned', reasonDetail: 'kept: pinned' }]
  }
}

function runResult() {
  return {
    succeeded: true,
    documentTitle: 'Station.rvt',
    stationId: 'st-2',
    stationName: 'Higashi-Example',
    projectEpsg: 6677,
    dxfOutputDirectory: 'D:/synthetic/bundle-dxf-ref',
    levelsCreated: 1,
    levelsReused: 1,
    floorPlanViewsCreated: 1,
    dxfLinksCreated: 2,
    dxfLinksReloaded: 1,
    shellElementsCreated: 40,
    shellElementsUpdated: 2,
    verticalElementsCreated: 0,
    verticalElementsUpdated: 0,
    contextBuildingsExtruded: 12,
    contextBuildingsReplaced: true,
    legacyFilesForCleanup: [],
    steps: [{ stepId: 'levels', title: 'Levels', status: 'Succeeded', detail: '1 created, 1 reused' }],
    warnings: []
  }
}

function sendState(documentKey: string, stationFolder = 'station') {
  return { stationFolder, profileName: 'Default', documentKey, linkStamp: 'link-1', folderKind: 'station', lastSentFromAnotherFile: false }
}

describe('SyncRoute', () => {
  let web: WebView
  let cleanup: (() => void) | undefined
  let flush: () => Promise<void>

  /** Mounts the page as App does: the snapshot watcher runs for the whole frame. */
  async function mountRoute(hash: string, options: { language?: 'english' | 'japanese'; project?: unknown; waiting?: number } = {}) {
    window.location.hash = hash
    const { flushSync, mount, unmount } = await import('svelte')
    const { watchProjectSnapshot } = await import('$lib/project/snapshot')
    const { default: SyncRoute } = await import('../SyncRoute.svelte')
    flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }
    const offSnapshot = watchProjectSnapshot()
    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(SyncRoute, { target })
    cleanup = () => {
      unmount(instance)
      offSnapshot()
    }
    flushSync()
    web.reply(web.next('localization.getAll'), hostStrings(options.language ?? 'english'))
    web.reply(web.next('project.getSnapshot'), options.project ?? activeProject())
    await flush()
    if (web.sent('gisDrift.waiting').length > 0) {
      web.reply(web.next('gisDrift.waiting'), { count: options.waiting ?? 0, path: '' })
      await flush()
    }
    return target
  }

  const visible = (element: Element) => !element.closest('[hidden]')
  const button = (target: HTMLElement, label: RegExp) =>
    Array.from(target.querySelectorAll('button')).find((b) => b.getAttribute('role') !== 'radio' && visible(b) && label.test((b.textContent ?? '').trim()))
  const tab = (target: HTMLElement, label: RegExp) =>
    Array.from(target.querySelectorAll<HTMLButtonElement>('[role="radio"]')).find((b) => label.test((b.textContent ?? '').trim()))!
  const mutations = () => web.posted.filter((message) => MUTATING.includes(message.method))

  async function chooseBundle(target: HTMLElement) {
    button(target, /^Choose$/)!.click()
    await flush()
    const picker = web.next('dialog.openFile')
    expect(picker.payload).toMatchObject({ filter: 'json', multiSelect: false })
    web.reply(picker, { path: BUNDLE, paths: [BUNDLE] })
    await flush()
  }

  /** Presses Review (or Review again) and answers the snapshot the review binds to. Returns the inspect request. */
  async function pressReview(target: HTMLElement, project: unknown = activeProject()) {
    button(target, /^Review( again)?$/)!.click()
    await flush()
    web.reply(web.next('project.getSnapshot'), project)
    await flush()
    return web.next('bootstrapSync.inspect')
  }

  async function openTab(target: HTMLElement, label: RegExp) {
    tab(target, label).click()
    await flush()
    window.dispatchEvent(new HashChangeEvent('hashchange'))
    await flush()
  }

  /** Presses Send (or Send anyway) and answers the read that checks the model still records what the tab shows. */
  async function pressSend(target: HTMLElement, state: unknown = sendState('path:A'), label = /^Send$/) {
    button(target, label)!.click()
    await flush()
    web.reply(web.next('station.send.getState'), state)
    await flush()
  }

  /** Answers every read of the send state that is still open, oldest first. */
  async function answerSendReads(state: unknown) {
    for (;;) {
      let open
      try {
        open = web.next('station.send.getState')
      } catch {
        return
      }
      web.reply(open, state)
      await flush()
    }
  }
  const replyRead = (state: unknown) => web.reply(web.next('station.send.getState'), state)
  const sendBar = (target: HTMLElement) => target.querySelector('[data-testid="continue-bar"]')!.textContent!
  /** Everything the page asked Revit to audit or publish. */
  const audited = () => web.sent('gisStandard.inspect').map((message) => (message.payload as { stationFolder: string }).stationFolder)
  const published = () => web.sent('station.send.run').map((message) => (message.payload as { stationFolder: string }).stationFolder)

  /** Receive: a refusal that asks for re-anchoring, ticked. */
  async function grantReanchor(target: HTMLElement) {
    await chooseBundle(target)
    web.fail(await pressReview(target), 'HANDLER_ERROR', REANCHOR_REFUSAL)
    await flush()
    const gate = target.querySelector<HTMLElement>('[data-testid="receive-gate"]')!
    expect(gate.dataset.flag).toBe('allowReanchor')
    gate.querySelector('input')!.click()
    await flush()
  }

  beforeEach(() => {
    vi.resetModules()
    web = installWebView()
  })

  afterEach(() => {
    cleanup?.()
    cleanup = undefined
    document.body.innerHTML = ''
  })

  describe('Receive', () => {
    const toggle = (target: HTMLElement) => target.querySelector<HTMLInputElement>('[data-testid="receive-allow-planned-deletions"]')
    async function toggleAndInspect(target: HTMLElement) {
      toggle(target)!.click()
      await flush()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      web.reply(web.next('project.getSnapshot'), activeProject())
      await flush()
      return web.next('bootstrapSync.inspect')
    }

    it.each([false, true])('reviews omitted items before applying with fresh consent (blocked: %s)', async blocked => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      const inspect = await pressReview(target)
      expect(inspect.payload).not.toHaveProperty('allowPlannedDeletions')
      web.reply(inspect, omissions(false, blocked))
      await flush()
      expect(toggle(target)!.checked).toBe(false)
      const eligible = target.querySelector('[data-testid="receive-planned-deletions"]')!
      expect(eligible.textContent).toContain('1 item(s), 2 Revit element(s)')
      expect(eligible.textContent).toContain(blocked ? 'An updated host element' : 'Omitted Kanizu items listed below will be kept')
      expect(eligible.textContent).toContain('void:cut')
      expect(eligible.textContent).not.toContain('void:kept')
      expect(eligible.querySelector('details')!.open).toBe(blocked)
      const kept = target.querySelector('[data-testid="receive-preserved-omitted"]')!
      expect(kept.textContent).toContain('void:kept')
      expect(kept.textContent).toContain('Pinned, grouped')
      expect(kept.textContent).toContain('will not be deleted')
      expect(!!button(target, /^Apply to this project$/)).toBe(!blocked)
      const on = await toggleAndInspect(target)
      expect(on.payload).toMatchObject({ documentId: 'doc-a', revision: 7, allowPlannedDeletions: true })
      web.reply(on, omissions(true))
      await flush()
      expect(toggle(target)!.checked).toBe(true)
      expect(target.querySelector('[data-testid="receive-authorized"]')!.textContent).toContain('Delete 1 unmodified')
      button(target, /^Apply to this project$/)!.click()
      await flush()
      const run = web.next('bootstrapSync.run')
      expect(run.payload).toMatchObject({ allowPlannedDeletions: true, planId: 'on' })
      web.reply(run, { ...runResult(), shellElementsDeleted: 0, verticalElementsDeleted: 1, shellRevitElementsDeleted: 0, verticalRevitElementsDeleted: 2 })
      await flush()
      expect(target.textContent).toContain('Vertical deleted')
      expect(target.textContent).toContain('Applied with your authorization')
      expect(target.textContent).toContain('Delete 1 unmodified Kanizu-owned item(s) (2 Revit element(s))')
    })

    it.each(['uncheck', 'zero eligible'])('uses the third, clean OFF review after %s', async scenario => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), omissions())
      await flush()
      const on = await toggleAndInspect(target)
      web.reply(on, scenario === 'uncheck' ? omissions(true) : { ...omissions(true), eligibleDeleteCount: 0 })
      await flush()
      if (scenario === 'uncheck') toggle(target)!.click()
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject())
      await flush()
      const off = web.next('bootstrapSync.inspect')
      expect(off.payload).not.toHaveProperty('allowPlannedDeletions')
      web.reply(off, { ...omissions(), planId: 'third', eligibleDeleteCount: 0, eligibleDeletions: [] })
      await flush()
      expect(toggle(target)).toBeNull()
      expect(target.querySelector('[data-testid="receive-preserved-omitted"]')).not.toBeNull()
      button(target, /^Apply to this project$/)!.click()
      await flush()
      const run = web.next('bootstrapSync.run')
      expect(run.payload).toMatchObject({ planId: 'third' })
      expect(run.payload).not.toHaveProperty('allowPlannedDeletions')
    })

    it('binds deletion-only consent to the original revision before sending inspect', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), omissions())
      await flush()
      toggle(target)!.click()
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 8))
      await flush()
      expect(web.sent('bootstrapSync.inspect')).toHaveLength(1)
      expect((await pressReview(target, activeProject('doc-a', 8))).payload).not.toHaveProperty('allowPlannedDeletions')
    })

    it.each(['part', 'gate', 'refused', 'failed', 'bundle', 'document', 'revision'])('drops deletion consent on %s change or failure', async scenario => {
      const target = await mountRoute('#/sync/receive')
      if (scenario === 'gate') await grantReanchor(target)
      else await chooseBundle(target)
      web.reply(await pressReview(target), omissions())
      await flush()
      const on = await toggleAndInspect(target)
      if (scenario === 'refused' || scenario === 'failed') web.fail(on, scenario === 'refused' ? 'BOOTSTRAP_REVIEW_STALE' : 'HANDLER_ERROR', 'refused')
      else web.reply(on, omissions(true))
      await flush()
      let snapshot = activeProject()
      if (scenario === 'part') target.querySelector<HTMLInputElement>('[data-testid="receive-panel"] input')!.click()
      if (scenario === 'gate') target.querySelector<HTMLInputElement>('[data-testid="receive-gate"] input')!.click()
      if (scenario === 'bundle') {
        button(target, /^Change$/)!.click()
        await flush()
        web.reply(web.next('dialog.openFile'), { path: BUNDLE })
      }
      if (scenario === 'document' || scenario === 'revision') {
        if (scenario === 'document') web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
        else web.event('project.changed', { documentId: 'doc-a', revision: 8 })
        await flush()
        snapshot = activeProject(scenario === 'document' ? 'doc-b' : 'doc-a', 8)
        web.reply(web.next('project.getSnapshot'), snapshot)
      }
      await flush()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      expect((await pressReview(target, snapshot)).payload).not.toHaveProperty('allowPlannedDeletions')
    })

    it('shows the destination, existing and incoming values and every action before Apply, then applies the reviewed plan once', async () => {
      const target = await mountRoute('#/sync')
      expect(button(target, /^Review$/)!.disabled).toBe(true)

      await chooseBundle(target)
      const inspect = await pressReview(target)
      expect(inspect.payload).toEqual({
        manifestPath: BUNDLE,
        includeSiteMapDxf: true,
        includeFloorGdbDxfs: true,
        includeContextBuildings3D: true,
        includeShellImport: true,
        includeVerticalImport: true,
        documentId: 'doc-a',
        revision: 7
      })
      web.reply(inspect, plan())
      await flush()

      const review = target.querySelector<HTMLElement>('[data-testid="receive-review"]')!
      expect(review.dataset.stale).toBe('false')
      expect(review.textContent).toContain('Station.rvt')
      expect(review.textContent).toContain('D:/synthetic/bundle-dxf-ref')
      const station = review.querySelector('[data-row="station"]')!
      expect(station.textContent).toContain('Shin-Example (st-1)')
      expect(station.textContent).toContain('Higashi-Example (st-2)')
      expect(station.textContent).toContain('Changes')
      expect(review.querySelector('[data-row="crs"]')!.textContent).toContain('Same')
      expect(review.querySelector('[data-row="anchor"]')!.textContent).toContain('Not reported by Revit')
      const actions = review.querySelector('[data-testid="receive-actions"]')!.textContent!
      expect(actions).toContain('Updates the shared coordinates')
      expect(actions).toContain('1 × Reuse, 1 × Create')
      expect(actions).toContain('1 × Reload, 1 × New link')
      expect(actions).toContain('Replace the existing ones')
      expect(actions).toContain('12 building(s)')
      expect(actions).toContain('Skipped: not in the bundle')
      expect(review.textContent).toContain('Level B1F has no matching view template.')
      expect(target.querySelector('[data-testid="continue-bar"]')!.textContent).toContain('Reviewed: Higashi-Example into Station.rvt')
      expect(mutations()).toEqual([])

      button(target, /^Apply to this project$/)!.click()
      await flush()
      const run = web.next('bootstrapSync.run')
      expect(run.payload).toMatchObject({ planId: 'plan-1', documentId: 'doc-a', revision: 7, manifestPath: BUNDLE })
      expect(target.textContent).toContain('Applying to Station.rvt in Revit')
      expect(tab(target, /^Send changes$/).disabled).toBe(true)
      web.reply(run, runResult())
      await flush()

      const result = target.querySelector('[data-testid="receive-result"]')!
      expect(result.textContent).toContain('Received from Kanizu')
      expect(result.textContent).toContain('Higashi-Example was received into Station.rvt.')
      expect(result.textContent).toContain('Nothing was sent to Kanizu')
      expect(web.sent('bootstrapSync.run')).toHaveLength(1)
      // Receiving never sends, audits or leaves the page by itself.
      expect(web.sent('station.send.run')).toHaveLength(0)
      expect(web.sent('station.send.getState')).toHaveLength(0)
      expect(web.sent('gisStandard.inspect')).toHaveLength(0)
      expect(window.location.hash).toBe('#/sync')
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
    })

    it('marks the review out of date when the project changes, and offers only another review', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), plan())
      await flush()
      expect(button(target, /^Apply to this project$/)).toBeDefined()

      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()

      expect(target.textContent).toContain('This review is out of date')
      expect(target.querySelector<HTMLElement>('[data-testid="receive-review"]')!.dataset.stale).toBe('true')
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      expect(mutations()).toEqual([])

      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 8))
      await flush()
      const again = await pressReview(target, activeProject('doc-a', 8))
      expect(again.payload).toMatchObject({ documentId: 'doc-a', revision: 8 })
      web.reply(again, plan('doc-a', 8, 'plan-2'))
      await flush()
      expect(target.querySelector<HTMLElement>('[data-testid="receive-review"]')!.dataset.stale).toBe('false')
      expect(button(target, /^Apply to this project$/)).toBeDefined()
    })

    it('marks the review out of date when a choice changes after it', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), plan())
      await flush()

      const context = Array.from(target.querySelectorAll('label')).find((label) => label.textContent!.includes('3D context buildings'))!
      context.querySelector('input')!.click()
      await flush()

      expect(target.textContent).toContain('This review is out of date')
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      const again = await pressReview(target)
      expect(again.payload).toMatchObject({ includeContextBuildings3D: false })
    })

    it('reports a stale refusal from Revit as not applied and drops the used review', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), plan())
      await flush()

      button(target, /^Apply to this project$/)!.click()
      await flush()
      web.fail(web.next('bootstrapSync.run'), 'BOOTSTRAP_REVIEW_STALE', 'The project changed after this sync was reviewed. Review it again before applying.')
      await flush()

      expect(target.textContent).toContain('Not applied. The project was not changed.')
      expect(target.textContent).toContain('The project changed after this sync was reviewed.')
      expect(target.querySelector('[data-testid="receive-result"]')).toBeNull()
      expect(target.querySelector('[data-testid="receive-review"]')).toBeNull()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      expect(web.sent('bootstrapSync.run')).toHaveLength(1)
      expect(button(target, /^Review$/)!.disabled).toBe(false)
    })

    it('offers the authorization Revit asks for by name, sends it only once ticked, and says who authorized what', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.fail(await pressReview(target), 'HANDLER_ERROR', ADOPTION_REFUSAL)
      await flush()

      const gate = target.querySelector<HTMLElement>('[data-testid="receive-gate"]')!
      expect(gate.dataset.flag).toBe('allowProjectAdoption')
      expect(gate.textContent).toContain(ADOPTION_REFUSAL)
      expect(gate.textContent).toContain('Bind this project to the incoming station')
      expect(gate.querySelector('input')!.checked).toBe(false)
      expect(target.querySelector('[data-testid="receive-review"]')).toBeNull()
      expect(mutations()).toEqual([])

      // Reviewing again without the tick asks Revit the same question.
      const unticked = await pressReview(target)
      expect(unticked.payload).not.toHaveProperty('allowProjectAdoption')
      web.fail(unticked, 'HANDLER_ERROR', ADOPTION_REFUSAL)
      await flush()
      expect(target.querySelectorAll('[data-testid="receive-gate"]')).toHaveLength(1)

      target.querySelector<HTMLInputElement>('[data-testid="receive-gate"] input')!.click()
      await flush()
      expect(web.sent('bootstrapSync.inspect')).toHaveLength(2)
      const ticked = await pressReview(target)
      expect(ticked.payload).toMatchObject({ allowProjectAdoption: true })
      expect(ticked.payload).not.toHaveProperty('allowCrsChange')
      web.reply(ticked, plan())
      await flush()
      expect(target.querySelector('[data-testid="receive-authorized"]')!.textContent).toContain('Bind this project to the incoming station')

      button(target, /^Apply to this project$/)!.click()
      await flush()
      const run = web.next('bootstrapSync.run')
      expect(run.payload).toMatchObject({ planId: 'plan-1', allowProjectAdoption: true })
      web.reply(run, runResult())
      await flush()
      const result = target.querySelector('[data-testid="receive-result"]')!
      expect(result.textContent).toContain('Applied with your authorization')
      expect(result.textContent).toContain('Bind this project to the incoming station')
    })

    it('offers no authorization for a refusal that names none, such as another model ID', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.fail(
        await pressReview(target),
        'HANDLER_ERROR',
        "Manifest modelId 'model-z' does not match existing document ModelId 'model-a'. Refusing to overwrite or clone model identity."
      )
      await flush()

      expect(target.textContent).toContain('Revit refused this bundle. Nothing was changed.')
      expect(target.textContent).toContain("Manifest modelId 'model-z' does not match")
      expect(target.querySelector('[data-testid="receive-gate"]')).toBeNull()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
    })

    it('starts one review at a time and drops a reply that lands after another project became active', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      const inspect = await pressReview(target)
      expect(button(target, /^Review( again)?$/)!.disabled).toBe(true)
      button(target, /^Review( again)?$/)!.click()
      await flush()
      expect(web.sent('bootstrapSync.inspect')).toHaveLength(1)

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 9, { title: 'Other.rvt', station: null }))
      await flush()
      web.reply(inspect, plan('doc-a', 7))
      await flush()

      expect(target.querySelector('[data-testid="receive-review"]')).toBeNull()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      expect(target.textContent).toContain('A different project is active now')
      expect(target.querySelector('[data-testid="sync-destination"]')!.textContent).toContain('Other.rvt')
      expect(mutations()).toEqual([])
    })

    it('drops a reviewed plan and its authorizations when another project becomes active', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.fail(await pressReview(target), 'HANDLER_ERROR', ADOPTION_REFUSAL)
      await flush()
      target.querySelector<HTMLInputElement>('[data-testid="receive-gate"] input')!.click()
      await flush()
      web.reply(await pressReview(target), plan())
      await flush()
      expect(button(target, /^Apply to this project$/)).toBeDefined()

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 9, { title: 'Other.rvt' }))
      await flush()

      expect(target.querySelector('[data-testid="receive-review"]')).toBeNull()
      expect(target.querySelector('[data-testid="receive-gate"]')).toBeNull()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      const next = await pressReview(target, activeProject('doc-b', 9, { title: 'Other.rvt' }))
      expect(next.payload).toMatchObject({ documentId: 'doc-b', revision: 9 })
      expect(next.payload).not.toHaveProperty('allowProjectAdoption')
    })

    it('does not show the outcome of a receive that finishes after another project became active', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), plan())
      await flush()
      button(target, /^Apply to this project$/)!.click()
      await flush()
      const run = web.next('bootstrapSync.run')

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 9, { title: 'Other.rvt' }))
      await flush()
      web.reply(run, runResult())
      await flush()

      expect(target.querySelector('[data-testid="receive-result"]')).toBeNull()
      expect(target.textContent).toContain('The receive was started for the earlier project.')
    })

    it('drops a ticked authorization when Revit says the bundle changed after the review, and asks without it', async () => {
      const target = await mountRoute('#/sync/receive')
      await grantReanchor(target)
      const reviewed = await pressReview(target)
      expect(reviewed.payload).toMatchObject({ allowReanchor: true })
      web.reply(reviewed, plan())
      await flush()
      expect(target.querySelector('[data-testid="receive-authorized"]')).not.toBeNull()

      button(target, /^Apply to this project$/)!.click()
      await flush()
      web.fail(web.next('bootstrapSync.run'), 'BOOTSTRAP_SOURCE_CHANGED', 'The Kanizu bootstrap files changed after this sync was reviewed. Review it again before applying.')
      await flush()

      expect(target.textContent).toContain('Not applied. The project was not changed.')
      expect(target.textContent).toContain('The Kanizu bootstrap files changed after this sync was reviewed.')
      expect(target.textContent).toContain('The authorizations asked for or given before were dropped')
      expect(target.querySelector('[data-testid="receive-gate"]')).toBeNull()
      expect(target.querySelector('[data-testid="receive-authorized"]')).toBeNull()
      expect(target.textContent).not.toContain(REANCHOR_REFUSAL)

      // The snapshot read that follows every apply.
      web.reply(web.next('project.getSnapshot'), activeProject())
      await flush()
      const again = await pressReview(target)
      expect(again.payload).not.toHaveProperty('allowReanchor')
    })

    it('drops a ticked authorization and its details when the project changes, and asks without it', async () => {
      const target = await mountRoute('#/sync/receive')
      await grantReanchor(target)
      web.reply(await pressReview(target), plan())
      await flush()
      expect(target.querySelector('[data-testid="receive-authorized"]')).not.toBeNull()

      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()

      expect(target.querySelector<HTMLElement>('[data-testid="receive-review"]')!.dataset.stale).toBe('true')
      expect(target.querySelector('[data-testid="receive-gate"]')).toBeNull()
      expect(target.querySelector('[data-testid="receive-authorized"]')).toBeNull()
      expect(target.textContent).not.toContain(REANCHOR_REFUSAL)
      expect(target.textContent).toContain('Your authorizations were dropped')

      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 8))
      await flush()
      const again = await pressReview(target, activeProject('doc-a', 8))
      expect(again.payload).toMatchObject({ documentId: 'doc-a', revision: 8 })
      expect(again.payload).not.toHaveProperty('allowReanchor')
    })

    it('sends no ticked authorization when Review finds the project already changed', async () => {
      const target = await mountRoute('#/sync/receive')
      await grantReanchor(target)

      // No event has said so yet: the snapshot Review reads is the first news of the change.
      button(target, /^Review again$/)!.click()
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 8))
      await flush()

      expect(web.sent('bootstrapSync.inspect')).toHaveLength(1)
      expect(target.querySelector('[data-testid="receive-gate"]')).toBeNull()
      expect(target.textContent).toContain('Your authorizations were dropped')

      const again = await pressReview(target, activeProject('doc-a', 8))
      expect(again.payload).toMatchObject({ revision: 8 })
      expect(again.payload).not.toHaveProperty('allowReanchor')
    })

    it('drops the review and a ticked authorization when the same bundle is chosen again', async () => {
      const target = await mountRoute('#/sync/receive')
      await grantReanchor(target)
      web.reply(await pressReview(target), plan())
      await flush()
      expect(button(target, /^Apply to this project$/)).toBeDefined()

      button(target, /^Change$/)!.click()
      await flush()
      web.reply(web.sent('dialog.openFile')[1], { path: BUNDLE, paths: [BUNDLE] })
      await flush()

      expect(target.querySelector('[data-testid="receive-review"]')).toBeNull()
      expect(target.querySelector('[data-testid="receive-gate"]')).toBeNull()
      expect(button(target, /^Apply to this project$/)).toBeUndefined()
      expect(target.textContent).toContain('Your authorizations were dropped')
      const again = await pressReview(target)
      expect(again.payload).not.toHaveProperty('allowReanchor')
      expect(mutations()).toEqual([])
    })

    it('keeps a ticked authorization through an unchanged review and apply', async () => {
      const target = await mountRoute('#/sync/receive')
      await grantReanchor(target)
      web.reply(await pressReview(target), plan())
      await flush()
      // The same revision reported again is no change.
      web.event('project.changed', { documentId: 'doc-a', revision: 7 })
      await flush()

      expect(target.querySelector('[data-testid="receive-authorized"]')!.textContent).toContain("Move this project's placement to the incoming anchor")
      button(target, /^Apply to this project$/)!.click()
      await flush()
      expect(web.next('bootstrapSync.run').payload).toMatchObject({ planId: 'plan-1', allowReanchor: true })
    })

    it.each([
      ['english', 'SkipEmpty', 'warning', 'None to build in the bundle', 'Apply removes the context buildings an earlier receive built in this project, if it has any.'],
      ['english', 'SkipDisabled', 'neutral', 'Not included', 'Context buildings already in this project stay as they are.'],
      ['japanese', 'SkipEmpty', 'warning', 'バンドルに作成する建物がありません', '適用すると削除されます'],
      ['japanese', 'SkipDisabled', 'neutral', '対象外', 'そのまま残ります']
    ] as const)('says in %s what %s does to context buildings the project already has', async (language, action, tone, label, note) => {
      const target = await mountRoute('#/sync/receive', { language })
      button(target, language === 'english' ? /^Choose$/ : /^選ぶ$/)!.click()
      await flush()
      web.reply(web.next('dialog.openFile'), { path: BUNDLE, paths: [BUNDLE] })
      await flush()
      button(target, language === 'english' ? /^Review$/ : /^確認$/)!.click()
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject())
      await flush()
      web.reply(web.next('bootstrapSync.inspect'), { ...plan(), contextBuildings3D: { action, elementName: 'KNZ_Ref_ContextBuildings_3D', buildingCount: 0, skippedByCap: 0 } })
      await flush()

      const row = target.querySelector<HTMLElement>('[data-testid="receive-context"]')!
      expect(row.textContent).toContain(label)
      const said = row.querySelector<HTMLElement>('[data-testid="receive-context-note"]')!
      expect(said.dataset.tone).toBe(tone)
      expect(said.textContent).toContain(note)
      expect(row.textContent).not.toContain('Skipped: none in the bundle')
    })

    it('adds no note about existing context buildings when the bundle brings some', async () => {
      const target = await mountRoute('#/sync/receive')
      await chooseBundle(target)
      web.reply(await pressReview(target), plan())
      await flush()
      expect(target.querySelector('[data-testid="receive-context"]')!.textContent).toContain('Replace the existing ones')
      expect(target.querySelector('[data-testid="receive-context-note"]')).toBeNull()
    })
  })

  describe('Send', () => {
    it.each(['#/send/now', '#/send'])('opens %s on the Send tab without auditing or sending', async (hash) => {
      const target = await mountRoute(hash)
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()

      expect(window.location.hash).toBe('#/sync/send')
      expect(tab(target, /^Send changes$/).getAttribute('aria-checked')).toBe('true')
      expect(target.querySelector('[data-testid="send-panel"]')).not.toBeNull()
      expect(target.textContent!.includes('Nothing has been sent')).toBe(hash === '#/send/now')
      expect(web.sent('gisStandard.inspect')).toHaveLength(0)
      expect(web.sent('station.send.run')).toHaveLength(0)
      expect(mutations()).toEqual([])
    })

    it('sends only when Send is pressed, audit first, and reports the outcome', async () => {
      const target = await mountRoute('#/send/now')
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()

      await pressSend(target)
      expect(web.sent('station.send.run')).toHaveLength(0)
      web.reply(web.next('gisStandard.inspect'), { findings: [], exportBlockers: [] })
      await flush()

      const run = web.next('station.send.run')
      expect(run.payload).toEqual({ stationFolder: 'station', documentKey: 'path:A', linkStamp: 'link-1', confirmNewFolder: false })
      expect(tab(target, /^Receive$/).disabled).toBe(true)
      web.reply(run, { jobId: 'job-1' })
      await flush()
      web.event('job.completed', {
        jobId: 'job-1',
        result: { changesCounted: true, hasPrevious: true, elementsAdded: 1, elementsEdited: 2, elementsRemoved: 0, elementsChanged: 3, layers: [], rulesDiffer: false, seconds: 4, versionFolder: 'station/v2', warnings: [] }
      })
      await flush()

      expect(target.textContent).toContain('Sent to Kanizu')
      expect(target.textContent).toContain('3 element(s) changed since the last send')
      expect(target.textContent).not.toContain('Nothing has been sent')
      expect(web.sent('station.send.run')).toHaveLength(1)
      expect(tab(target, /^Receive$/).disabled).toBe(false)
    })

    it('keeps the audit stop and its distinct Send anyway action', async () => {
      const target = await mountRoute('#/sync/send')
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()
      await pressSend(target)
      web.reply(web.next('gisStandard.inspect'), { findings: [{ severity: 'error', topic: 'Units', message: 'A unit has no category' }], exportBlockers: [] })
      await flush()

      expect(target.textContent).toContain('The audit found 1 error(s). Nothing was sent.')
      expect(web.sent('station.send.run')).toHaveLength(0)
      await pressSend(target, sendState('path:A'), /^Send anyway$/)
      expect(web.sent('station.send.run')).toHaveLength(1)
      expect(web.sent('gisStandard.inspect')).toHaveLength(1)
    })

    it('requires a new audit when picking another folder after a blocked send', async () => {
      const target = await mountRoute('#/sync/send')
      replyRead(sendState('path:A'))
      await flush()
      await pressSend(target)
      web.reply(web.next('gisStandard.inspect'), { findings: [], exportBlockers: ['Missing category'] })
      await flush()
      expect(button(target, /^Send anyway$/)).toBeTruthy()
      button(target, /^Change$/)!.click()
      await flush()
      web.reply(web.next('dialog.openFolder'), { path: FOLDER_B })
      await flush()
      web.reply(web.next('station.send.getState'), sendState('path:A', FOLDER_B))
      await flush()
      expect(button(target, /^Send anyway$/)).toBeFalsy()
      await pressSend(target)
      expect(web.next('gisStandard.inspect').payload).toEqual({ stationFolder: FOLDER_B })
      expect(published()).toEqual([])
    })

    it('reads the new model when another becomes active, so the send carries its document key', async () => {
      const target = await mountRoute('#/send')
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 9, { title: 'ModelB.rvt' }))
      await flush()
      expect(web.sent('station.send.getState')).toHaveLength(2)
      web.reply(web.next('station.send.getState'), sendState('path:B'))
      await flush()

      await pressSend(target, sendState('path:B'))
      web.reply(web.next('gisStandard.inspect'), { findings: [], exportBlockers: [] })
      await flush()

      const run = web.sent('station.send.run')
      expect(run).toHaveLength(1)
      expect((run[0].payload as { documentKey: string }).documentKey).toBe('path:B')
    })

    it('waits for a running audit to end, then drops its error list and reads the new model', async () => {
      const target = await mountRoute('#/send')
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()

      await pressSend(target)
      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 9, { title: 'ModelB.rvt' }))
      await flush()
      expect(web.sent('station.send.getState')).toHaveLength(2)

      web.reply(web.next('gisStandard.inspect'), { findings: [{ severity: 'error', topic: 'Units', message: 'Model A has an error' }], exportBlockers: [] })
      await flush()

      expect(web.sent('station.send.getState')).toHaveLength(3)
      web.reply(web.next('station.send.getState'), sendState('path:B'))
      await flush()
      expect(target.textContent).not.toContain('Model A has an error')
      expect(button(target, /^Send anyway$/)).toBeUndefined()
      expect(web.sent('station.send.run')).toHaveLength(0)
    })

    it('reads Send again from the model after a receive binds it to another station, and audits and publishes only there', async () => {
      const target = await mountRoute('#/sync/send')
      replyRead(sendState('path:A', FOLDER_A))
      await flush()
      expect(sendBar(target)).toContain(`GIS package → ${FOLDER_A}`)

      await openTab(target, /^Receive$/)
      await chooseBundle(target)
      web.reply(await pressReview(target), plan())
      await flush()
      button(target, /^Apply to this project$/)!.click()
      await flush()
      web.reply(web.next('bootstrapSync.run'), runResult())
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 8, HIGASHI))
      await flush()

      await openTab(target, /^Send changes$/)
      expect(target.querySelector('[data-testid="sync-destination"]')!.textContent).toContain('Higashi-Example')
      // Until the model is read again, nothing of the previous station is left to send to.
      expect(sendBar(target)).not.toContain(FOLDER_A)
      expect(button(target, /^Send$/)!.disabled).toBe(true)
      expect(web.sent('station.send.getState').length).toBeGreaterThan(1)

      await answerSendReads(sendState('path:A', FOLDER_B))
      expect(sendBar(target)).toContain(`GIS package → ${FOLDER_B}`)
      expect(target.querySelector('[data-testid="send-panel"]')!.textContent).toContain('Send was read again from the model')

      await pressSend(target, sendState('path:A', FOLDER_B))
      web.reply(web.next('gisStandard.inspect'), { findings: [], exportBlockers: [] })
      await flush()
      expect(audited()).toEqual([FOLDER_B])
      expect(published()).toEqual([FOLDER_B])
    })

    it('drops a send state that Revit answers after the station context changed', async () => {
      const target = await mountRoute('#/sync/send')
      const before = web.next('station.send.getState')

      window.dispatchEvent(new CustomEvent(PROJECT_CONTEXT_CHANGED_EVENT))
      await flush()
      const reads = web.sent('station.send.getState')
      expect(reads).toHaveLength(2)
      web.reply(reads[1], sendState('path:A', FOLDER_B))
      await flush()
      web.reply(before, sendState('path:A', FOLDER_A))
      await flush()

      expect(sendBar(target)).toContain(FOLDER_B)
      expect(sendBar(target)).not.toContain(FOLDER_A)
    })

    it('does not send when the station changes while the audit runs', async () => {
      const target = await mountRoute('#/sync/send')
      replyRead(sendState('path:A', FOLDER_A))
      await flush()
      await pressSend(target, sendState('path:A', FOLDER_A))
      const audit = web.next('gisStandard.inspect')

      web.event('project.changed', { documentId: 'doc-a', revision: 8 })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 8, HIGASHI))
      await flush()
      web.reply(audit, { findings: [], exportBlockers: [] })
      await flush()

      expect(published()).toEqual([])
      await answerSendReads(sendState('path:A', FOLDER_B))
      const panel = target.querySelector('[data-testid="send-panel"]')!.textContent!
      expect(panel).toContain('Nothing was sent')
      expect(sendBar(target)).toContain(FOLDER_B)

      await pressSend(target, sendState('path:A', FOLDER_B))
      web.reply(web.next('gisStandard.inspect'), { findings: [], exportBlockers: [] })
      await flush()
      expect(audited()).toEqual([FOLDER_A, FOLDER_B])
      expect(published()).toEqual([FOLDER_B])
    })

    it('withdraws Send anyway and the audit list when the station context changes', async () => {
      const target = await mountRoute('#/sync/send')
      replyRead(sendState('path:A', FOLDER_A))
      await flush()
      await pressSend(target, sendState('path:A', FOLDER_A))
      web.reply(web.next('gisStandard.inspect'), { findings: [{ severity: 'error', topic: 'Units', message: 'Station A has an error' }], exportBlockers: [] })
      await flush()
      expect(button(target, /^Send anyway$/)).toBeDefined()

      window.dispatchEvent(new CustomEvent(PROJECT_CONTEXT_CHANGED_EVENT))
      await flush()
      expect(button(target, /^Send anyway$/)).toBeUndefined()
      expect(button(target, /^Send$/)!.disabled).toBe(true)
      await answerSendReads(sendState('path:A', FOLDER_B))

      expect(target.textContent).not.toContain('Station A has an error')
      expect(button(target, /^Send anyway$/)).toBeUndefined()
      expect(target.querySelector('[data-testid="send-panel"]')!.textContent).toContain('Send was read again from the model')
      expect(sendBar(target)).toContain(FOLDER_B)
      expect(published()).toEqual([])
    })

    it('checks the model when Send is pressed and stops when it records another folder than the one shown', async () => {
      const target = await mountRoute('#/sync/send')
      replyRead(sendState('path:A', FOLDER_A))
      await flush()

      // Nothing told the page: the folder was changed from the Revit ribbon.
      await pressSend(target, sendState('path:A', FOLDER_B))

      expect(audited()).toEqual([])
      expect(published()).toEqual([])
      await answerSendReads(sendState('path:A', FOLDER_B))
      expect(target.querySelector('[data-testid="send-panel"]')!.textContent).toContain('Nothing was sent')
      expect(sendBar(target)).toContain(FOLDER_B)
    })

    it('stops when the model was relinked under the same document key and folder', async () => {
      const target = await mountRoute('#/sync/send')
      const initial = sendState('path:A', FOLDER_A)
      replyRead(initial)
      await flush()
      const relinked = { ...initial, linkStamp: 'link-2' }
      await pressSend(target, relinked)
      expect(audited()).toEqual([])
      expect(published()).toEqual([])
      await answerSendReads(relinked)
      expect(target.querySelector('[data-testid="send-panel"]')!.textContent).toContain('Nothing was sent')
    })

    it('drops a folder picked for the previous station, also when the pick is answered late', async () => {
      const target = await mountRoute('#/sync/send')
      replyRead(sendState('path:A', FOLDER_A))
      await flush()
      const picked = 'D:/synthetic/stations/Picked'

      button(target, /^Change$/)!.click()
      await flush()
      web.reply(web.next('dialog.openFolder'), { path: picked })
      await flush()
      const pickRead = web.next('station.send.getState')
      expect(pickRead.payload).toEqual({ stationFolder: picked })
      web.reply(pickRead, sendState('path:A', picked))
      await flush()
      expect(sendBar(target)).toContain(picked)

      // A second pick is still open in Revit when the station context changes.
      button(target, /^Change$/)!.click()
      await flush()
      const dialog = web.sent('dialog.openFolder')[1]
      window.dispatchEvent(new CustomEvent(PROJECT_CONTEXT_CHANGED_EVENT))
      await flush()
      await answerSendReads(sendState('path:A', FOLDER_B))
      expect(sendBar(target)).toContain(FOLDER_B)
      web.reply(dialog, { path: picked })
      await flush()
      await answerSendReads(sendState('path:A', picked))

      expect(sendBar(target)).toContain(FOLDER_B)
      expect(sendBar(target)).not.toContain(picked)
    })

    it('stops listening once unmounted', async () => {
      await mountRoute('#/send')
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()
      cleanup?.()
      cleanup = undefined

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'ModelB.rvt' })
      await Promise.resolve()

      expect(web.sent('station.send.getState')).toHaveLength(1)
    })

    it('places Send in the bottom bar with the GIS package summary to its left and keeps the header free of committing buttons (rgs-17)', async () => {
      const target = await mountRoute('#/send')
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()

      const header = target.querySelector('header')!
      expect(Array.from(header.querySelectorAll('button')).some((b) => /^\s*Send\s*$/.test(b.textContent ?? ''))).toBe(false)

      const continueBar = target.querySelector('[data-testid="continue-bar"]')
      expect(continueBar).not.toBeNull()
      expect(continueBar!.textContent).toContain('GIS package → station')
      expect(continueBar!.contains(button(target, /^Send$/)!)).toBe(true)
    })

    it('warns that waiting GDB edits would be overwritten and leads to their review, without blocking Send', async () => {
      const target = await mountRoute('#/sync/send', { waiting: 3 })
      web.reply(web.next('station.send.getState'), sendState('path:A'))
      await flush()

      expect(target.querySelector('[data-testid="send-panel"]')!.textContent).toContain('3 GDB edit(s) wait for review')
      expect(button(target, /^Send$/)!.disabled).toBe(false)
      button(target, /^Pull latest$/)!.click()
      await flush()
      expect(window.location.hash).toBe('#/sync/review')
    })
  })

  describe('Review edits', () => {
    it('counts the waiting GDB edits on its tab and opens the existing GDB edits review', async () => {
      const target = await mountRoute('#/sync/review', { waiting: 3 })

      expect(tab(target, /^Pull latest \(3\)$/).getAttribute('aria-checked')).toBe('true')
      const panel = target.querySelector('[data-testid="review-edits-panel"]')!
      expect(panel.textContent).toContain('GDB ahead')
      expect(panel.textContent).toContain('3 edit(s) wait for review')

      button(target, /^Review GDB edits$/)!.click()
      expect(window.location.hash).toBe('#/check/drift')
      expect(web.sent('gisDrift.inspect')).toHaveLength(0)
      expect(mutations()).toEqual([])
    })

    it('says so when Revit cannot count the edits', async () => {
      const target = await mountRoute('#/sync/review', { project: activeProject() })
      // mountRoute answered the first count; ask again and fail it.
      button(target, /^Check again$/)!.click()
      await flush()
      web.fail(web.next('gisDrift.waiting'), 'HANDLER_ERROR', 'unreachable')
      await flush()

      expect(target.querySelector('[data-testid="review-edits-panel"]')!.textContent).toContain('Revit could not say whether GDB edits wait')
      expect(button(target, /^Open GDB edits$/)).toBeDefined()
    })
  })

  it('keeps a tab\'s work while another tab is looked at', async () => {
    const target = await mountRoute('#/sync/receive')
    await chooseBundle(target)
    web.reply(await pressReview(target), plan())
    await flush()

    tab(target, /^Pull latest$/).click()
    await flush()
    window.dispatchEvent(new HashChangeEvent('hashchange'))
    await flush()
    expect(button(target, /^Apply to this project$/)).toBeUndefined()

    tab(target, /^Receive$/).click()
    await flush()
    window.dispatchEvent(new HashChangeEvent('hashchange'))
    await flush()
    expect(button(target, /^Apply to this project$/)).toBeDefined()
    expect(web.sent('bootstrapSync.inspect')).toHaveLength(1)
  })

  it('shows the empty state without a project and reads nothing from the tabs', async () => {
    const target = await mountRoute('#/send/now', { project: { state: 'none', revision: 2 } })

    expect(target.querySelector('[data-testid="no-project"]')!.textContent).toContain('Kanizu Sync works on an open Revit project')
    expect(target.querySelector('[role="radiogroup"]')).toBeNull()
    expect(target.querySelector('[data-testid="continue-bar"]')).toBeNull()
    expect(web.sent('station.send.getState')).toHaveLength(0)
    expect(web.sent('gisDrift.waiting')).toHaveLength(0)
    expect(mutations()).toEqual([])
  })

  it('reads in Japanese, review included', async () => {
    const target = await mountRoute('#/sync/receive', { language: 'japanese' })
    expect(target.querySelector('h1')!.textContent).toBe('Kanizu 同期')
    expect(tab(target, /^受け取る$/).getAttribute('aria-checked')).toBe('true')
    expect(tab(target, /^最新を取り込む$/)).toBeDefined()
    expect(tab(target, /^変更を送る$/)).toBeDefined()

    button(target, /^選ぶ$/)!.click()
    await flush()
    web.reply(web.next('dialog.openFile'), { path: BUNDLE, paths: [BUNDLE] })
    await flush()
    button(target, /^確認$/)!.click()
    await flush()
    web.reply(web.next('project.getSnapshot'), activeProject())
    await flush()
    web.reply(web.next('bootstrapSync.inspect'), omissions())
    await flush()

    const review = target.querySelector('[data-testid="receive-review"]')!
    expect(review.textContent).toContain('Kanizu 管理項目 1 件（Revit 要素 2 個）を削除する')
    expect(review.textContent).toContain('ピン固定・グループ・デザインオプション内')
    expect(review.textContent).toContain('適用先')
    expect(review.querySelector('[data-row="station"]')!.textContent).toContain('東サンプル (st-2)')
    expect(review.textContent).toContain('共有座標を更新します')
    expect(button(target, /^このプロジェクトに適用$/)).toBeDefined()
    expect(target.querySelector('[data-testid="continue-bar"]')!.textContent).toContain('確認済み：東サンプル → Station.rvt')
  })
})
