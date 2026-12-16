import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { activeProject, hostStrings, installWebView, MUTATING, type WebView } from '$lib/project/__tests__/webview'

const manifest = 'C:/bundle/kanizu-bootstrap.json'
const destination = 'C:/Station.rvt'
const reviewMethod = 'bootstrapSync.create.inspect'
const runMethod = 'bootstrapSync.create.run'
const preview = {
  stationName: 'Sample Station', stationId: 'sample', defaultRvtFileName: 'sample.rvt', planId: 'p1', saveAsRvtPath: destination,
  templateSeed: { description: 'Revit will verify the template on open.', isProvisional: true },
  dxfOutputDirectory: 'C:/dxf-ref', projectEpsg: 6677, coordinateAction: 'ApplySharedCoordinates', levels: [{ name: '1F' }],
  siteMapDxf: { action: 'CreateNewLink' }, floorGdbDxfs: [], contextBuildings3D: { action: 'Create', buildingCount: 12 },
  shellImportAction: 'ExecuteImport', verticalImportAction: 'SkipMissingFile', warnings: []
}
const saved = {
  succeeded: true, stationName: preview.stationName, documentTitle: 'Station', savedRvtPath: destination,
  dxfOutputDirectory: 'C:/dxf-ref', levelsCreated: 1, levelsReused: 0, floorPlanViewsCreated: 1, dxfLinksCreated: 1,
  dxfLinksReloaded: 0, contextBuildingsExtruded: 12, shellElementsCreated: 5, shellElementsUpdated: 0,
  verticalElementsCreated: 0, verticalElementsUpdated: 0, steps: [], warnings: ['Saved but could not open']
}

let web: WebView
let target: HTMLElement
let leave: () => void
let flush: () => Promise<void>
const button = (label: string) => [...target.querySelectorAll('button')].find(b => b.textContent?.trim() === label)!
const input = (id: string) => target.querySelector<HTMLInputElement>(`#${id}`)!
const writes = () => web.posted.filter(m => MUTATING.includes(m.method))

async function mountRoute(receive = false) {
  const { mount, unmount, flushSync } = await import('svelte')
  const { default: Route } = receive ? await import('../ReceivePanel.svelte') : await import('../BundleSyncRoute.svelte')
  flush = async () => {
    await new Promise(resolve => setTimeout(resolve, 0))
    flushSync()
  }
  target = document.createElement('div')
  document.body.appendChild(target)
  const instance = mount(Route, { target })
  leave = () => { void unmount(instance); target.remove() }
  flushSync()
  if (web.sent('localization.getAll').length === 1 && !localized) {
    web.reply(web.next('localization.getAll'), hostStrings('english'))
    localized = true
  }
  await flush()
}

let localized: boolean
beforeEach(() => {
  vi.resetModules()
  localized = false
  web = installWebView()
  window.history.replaceState(null, '', '#/sync/bundle')
})
afterEach(() => {
  leave?.()
  document.body.innerHTML = ''
})

async function edit(id: string, value: string) {
  input(id).value = value
  input(id).dispatchEvent(new Event('input', { bubbles: true }))
  await flush()
}

async function changeDocument(id: string | null, editable = true) {
  const { projectSnapshot, NO_PROJECT } = await import('$lib/project/snapshot')
  projectSnapshot.set(id ? activeProject(id, 2, { title: `${id}.rvt` }) : NO_PROJECT)
  await flush()
  if (id) {
    web.reply(web.next('newProject.getState'), { hasEditableActiveDocument: editable, documentId: id })
    await flush()
  }
}

async function review() {
  await mountRoute()
  await edit('manifestPath', manifest)
  await edit('saveAsRvtPath', destination)
  button('Review').click()
  const inspect = web.next(reviewMethod)
  expect(inspect.payload).toMatchObject({ manifestPath: manifest, saveAsRvtPath: destination, includeContextBuildings3D: true })
  expect(inspect.payload).not.toHaveProperty('documentId')
  web.reply(inspect, preview)
  await flush()
  expect(button('Create project').disabled).toBe(false)
}

function start() {
  const create = button('Create project')
  create.click()
  create.click()
  expect(writes()).toHaveLength(1)
  const request = web.next(runMethod)
  expect(request.payload).toEqual({ planId: 'p1', saveAsRvtPath: destination })
  return request
}

it('opens at Home without writes, previews the seed and uses the suggested file name before re-review', async () => {
  await mountRoute()
  expect(target.querySelector('[data-testid="no-project"]')).toBeNull()
  expect(target.querySelector('[role=radio]')).toBeNull()
  expect(web.sent(reviewMethod)).toHaveLength(0)
  expect(button('Review').disabled).toBe(true)
  button('Browse…').click()
  const picker = web.next('dialog.openFile')
  expect(picker.payload).toMatchObject({ filter: 'bootstrap', multiSelect: false })
  web.reply(picker, { paths: [manifest] })
  await flush()
  button('Review').click()
  web.reply(web.next(reviewMethod), { ...preview, planId: null, saveAsRvtPath: null })
  await flush()
  expect(target.textContent).toContain('Provisional — verified on open')
  expect(target.textContent).toContain(preview.templateSeed.description)
  expect(target.textContent).toContain('Choose a .rvt destination')
  expect(button('Create project').disabled).toBe(true)
  input('saveAsRvtPath').parentElement!.querySelector('button')!.click()
  const save = web.next('dialog.saveFile')
  expect(save.payload).toMatchObject({ filter: 'rvt', fileName: 'sample.rvt' })
  web.reply(save, { path: destination })
  await flush()
  expect(input('saveAsRvtPath').value).toBe(destination)
  expect(button('Create project').disabled).toBe(true)
  expect(writes()).toEqual([])
})

it('offers a direct template picker but no create action when seed resolution fails', async () => {
  await review()
  button('Review again').click()
  web.reply(web.next(reviewMethod), { ...preview, planId: null, templateSeed: { resolutionError: 'Template not found' } })
  await flush()
  expect(target.textContent).toContain('Template not found')
  expect(button('Create project').disabled).toBe(true)
  button('Choose .rte template').click()
  const pick = web.next('dialog.openFile')
  expect(pick.payload).toMatchObject({ filter: 'rte', multiSelect: false })
  web.reply(pick, { path: 'C:/kit.rte' })
  await flush()
  input('dxfOutputDirectory').parentElement!.querySelector('button')!.click()
  web.reply(web.next('dialog.openFolder'), { path: 'C:/refs' })
  await flush()
  button('Review again').click()
  expect(web.next(reviewMethod).payload).toMatchObject({ explicitTemplatePath: 'C:/kit.rte', dxfOutputDirectory: 'C:/refs' })
  expect(writes()).toEqual([])
})

it('offers only editable projects and hands the manifest to Receive exactly once', async () => {
  await mountRoute()
  await edit('manifestPath', manifest)
  await changeDocument('readonly', false)
  expect(target.querySelector('[role=radio]')).toBeNull()
  await changeDocument('Original')
  button('Re-sync into open project (Original.rvt)').click()
  expect(window.location.hash).toBe('#/sync/receive')
  leave()
  await mountRoute(true)
  expect(target.textContent).toContain(manifest)
  expect(target.querySelector('a[href="#/sync/bundle"]')).not.toBeNull()
  leave()
  await mountRoute(true)
  expect(target.textContent).not.toContain(manifest)
  expect(writes()).toEqual([])
})

it.each(['manifestPath', 'saveAsRvtPath', 'explicitTemplatePath', 'dxfOutputDirectory', 'parts'])('invalidates review on %s edits', async id => {
  await review()
  if (id === 'parts') target.querySelector<HTMLInputElement>('input[type=checkbox]')!.click()
  else await edit(id, 'different')
  await flush()
  expect(button('Create project').disabled).toBe(true)
  expect(target.textContent).toContain('The bundle settings changed')
  expect(writes()).toEqual([])
})

it('ignores an older inspect reply after an edit and a new review', async () => {
  await mountRoute()
  await edit('manifestPath', manifest)
  button('Review').click()
  const old = web.next(reviewMethod)
  await edit('saveAsRvtPath', destination)
  button('Review again').click()
  web.reply(web.sent(reviewMethod)[1], preview)
  web.reply(old, { ...preview, stationName: 'Wrong station', planId: null })
  await flush()
  expect(target.textContent).not.toContain('Wrong station')
  expect(button('Create project').disabled).toBe(false)
})

it('retains the unbound review and running job when unrelated documents change or close', async () => {
  await review()
  await changeDocument('Other')
  await changeDocument(null)
  expect(button('Create project').disabled).toBe(false)
  web.reply(start(), { jobId: 'job' })
  await changeDocument('Another')
  expect(target.textContent).toContain(preview.stationName)
  expect(target.textContent).toContain(destination)
  expect(web.sent('job.cancel')).toHaveLength(0)
  expect(web.sent(reviewMethod)).toHaveLength(1)
})

it.each([
  ['BOOTSTRAP_SOURCE_CHANGED', 'bootstrap files changed'], ['BOOTSTRAP_PLAN_EXPIRED', 'expired or was already used'],
  ['BOOTSTRAP_REVIEW_STALE', 'project changed'], ['BOOTSTRAP_SYNC_BUSY', 'Another Kanizu sync is running']
])('shows a localized %s refusal and requires another review', async (code, text) => {
  await review()
  const submitted = start()
  if (code === 'BOOTSTRAP_SYNC_BUSY') web.fail(submitted, code, 'host fallback')
  else {
    web.reply(submitted, { jobId: 'job' })
    web.event('job.failed', { jobId: 'job', code, error: 'host fallback' })
  }
  await flush()
  expect(target.textContent).toContain(text)
  expect(button('Create project').disabled).toBe(true)
  button('Review again').click()
  expect(web.sent(reviewMethod)).toHaveLength(2)
})

it.each(['success', 'failure', 'cancelled', 'late cancel'])('retains progress and %s across navigation', async terminal => {
  await review()
  web.reply(start(), { jobId: 'job' })
  await flush()
  leave()
  web.event('job.progress', { jobId: 'job', message: 'In Revit', percent: 42 })
  await mountRoute()
  expect(target.textContent).toContain('In Revit')
  expect(target.textContent).toContain(destination)
  if (terminal.includes('cancel')) {
    button('Cancel').click()
    web.reply(web.next('job.cancel'), { cancelled: terminal === 'cancelled' })
    await flush()
    expect(button('Cancelling…').disabled).toBe(true)
    expect(target.textContent).not.toContain('Cancelled')
  }
  leave()
  if (terminal === 'failure') web.event('job.failed', { jobId: 'job', code: 'BOOTSTRAP_CREATE_FAILED', error: 'Save refused' })
  else if (terminal === 'cancelled') web.event('job.failed', { jobId: 'job', cancelled: true })
  else web.event('job.completed', { jobId: 'job', result: saved })
  await flush()
  await mountRoute()
  if (terminal === 'failure' || terminal === 'cancelled') {
    expect(target.textContent).toContain(terminal === 'failure' ? 'Save refused' : 'Cancelled')
    expect(input('manifestPath').value).toBe(manifest)
    expect(button('Create project').disabled).toBe(true)
  } else {
    expect(target.textContent).toContain('Project saved')
    expect(target.textContent).toContain('Saved but could not open')
    expect(target.textContent).toContain(destination)
    expect(target.textContent).not.toContain('Cancelled')
    expect(web.sent('project.getSnapshot')).toHaveLength(1)
    button('Create another').click()
    await flush()
    expect(input('manifestPath').value).toBe('')
  }
  expect(writes()).toHaveLength(1)
})
