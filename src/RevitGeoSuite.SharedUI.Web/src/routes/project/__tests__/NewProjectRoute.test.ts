import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { NewProjectStateResponse } from '$lib/bridge/contracts.generated'
import { activeProject, hostStrings, installWebView, MUTATING, type WebView } from '$lib/project/__tests__/webview'

const empty: NewProjectStateResponse = {
  hasEditableActiveDocument: false, revision: 0, isWorkshared: false, revitYear: '2027', kitVersion: '1.0.0',
  defaultTemplatePath: 'C:/Station.rte', defaultStarterKitOutputDir: 'C:/Kit', defaultMode: 'createFromTemplate',
  initialStationName: 'Station', initialEnableWorksharing: false,
  defaultLevels: ['B1F', '1F', '2F'].map((name, i) => ({ name, shortName: name, ordinal: i - 1, elevationMeters: (i - 1) * 4.5 })),
  staleIdentity: { hasStaleIdentity: false, isShowcaseModel: false, findings: [] }
}
const open = {
  ...empty, hasEditableActiveDocument: true, defaultMode: 'initializeOpenDocument',
  documentId: 'a', revision: 7, documentTitle: 'Original.rvt'
}
const plan = { isValid: true, suggestedRvtFileName: 'station.rvt', projectKey: 'station', errors: [], warnings: [] }
const saved = {
  documentTitle: 'Station', modelId: 'model-a', savedRvtPath: 'C:/station.rvt', createdFromTemplate: true,
  openedInRevit: true, postInitReady: true, levels: [], createdViews: [], createdWorksets: [], warnings: []
}
const generated = { templatePath: 'C:/Kit/generated.rte', templateFileName: 'generated.rte', outputDirectory: 'C:/Kit', familyCount: 10 }

let web: WebView
let target: HTMLElement
let leave: () => void
let flush: () => Promise<void>
const button = (text: string) => [...target.querySelectorAll('button')].find(b => b.textContent?.trim() === text)!
const input = (selector: string) => target.querySelector<HTMLInputElement>(selector)!
const writes = () => web.posted.filter(message => MUTATING.includes(message.method))

async function mountRoute(initial: NewProjectStateResponse = empty, remount = false) {
  const { mount, unmount, flushSync } = await import('svelte')
  const { default: Route } = await import('../NewProjectRoute.svelte')
  flush = async () => {
    await new Promise(resolve => setTimeout(resolve, 0))
    flushSync()
  }
  target = document.createElement('div')
  document.body.appendChild(target)
  const instance = mount(Route, { target })
  leave = () => { void unmount(instance); target.remove() }
  flushSync()
  if (!remount) web.reply(web.next('localization.getAll'), hostStrings('english'))
  web.reply(web.next('newProject.getState'), initial)
  await flush()
}

async function changeDocument(id: string, revision: number) {
  const { projectSnapshot } = await import('$lib/project/snapshot')
  projectSnapshot.set(activeProject(id, revision))
  await flush()
  return web.sent('newProject.getState').at(-1)!
}

async function prepareRun(create = true) {
  const start = button(create ? 'Create project' : 'Initialize document')
  start.click()
  start.click()
  expect(web.sent('newProject.validate')).toHaveLength(1)
  web.reply(web.next('newProject.validate'), plan)
  await flush()
  if (create) {
    const picker = web.next('dialog.saveFile')
    expect(picker.payload).toMatchObject({ filter: 'rvt', fileName: 'station.rvt' })
    web.reply(picker, { path: saved.savedRvtPath })
    await flush()
  }
  expect(writes()).toHaveLength(1)
  return web.next('newProject.run')
}

async function prepareKit() {
  const start = button('Generate Starter Kit')
  start.click()
  start.click()
  expect(web.sent('dialog.openFolder')).toHaveLength(1)
  web.reply(web.next('dialog.openFolder'), { path: 'C:/Kit' })
  await flush()
  expect(writes()).toHaveLength(1)
  return web.next('newProject.generateStarterKit')
}

beforeEach(() => {
  vi.resetModules()
  web = installWebView()
})

afterEach(() => {
  leave?.()
  document.body.innerHTML = ''
})

it('opens read-only from Revit Home with the suggested template and editable default levels', async () => {
  await mountRoute()
  expect(button('Initialize open document').disabled).toBe(true)
  expect(input('#template').value).toBe(empty.defaultTemplatePath)
  expect(input('#station').value).toBe('Station')
  expect(target.querySelectorAll('tbody tr')).toHaveLength(3)
  expect(writes()).toEqual([])
  button('Add level').click()
  await flush()
  expect(target.querySelectorAll('tbody tr')).toHaveLength(4)
  button('Reset defaults').click()
  button('Browse…').click()
  const picker = web.next('dialog.openFile')
  expect(picker.payload).toMatchObject({ filter: 'rte', multiSelect: false })
  web.reply(picker, { path: 'C:/Other.rte' })
  await flush()
  expect(input('#template').value).toBe('C:/Other.rte')
  const run = await prepareRun()
  expect(run.payload).toMatchObject({ templatePath: 'C:/Other.rte', saveAsRvtPath: saved.savedRvtPath, levels: empty.defaultLevels })
  expect(run.payload).not.toHaveProperty('documentId')
  expect(run.payload).not.toHaveProperty('modelRole')
})

it('blocks showcase initialization without a clear-identity override', async () => {
  await mountRoute({ ...open, staleIdentity: { hasStaleIdentity: true, isShowcaseModel: true, findings: [] } })
  expect(target.textContent).toContain('Showcase models cannot be initialized')
  expect(button('Initialize document').disabled).toBe(true)
  expect(target.textContent).not.toContain('Clear existing')
  expect(writes()).toEqual([])
})

it('clears consent on both revision and document changes and drops old validation replies', async () => {
  const stale = { ...open, staleIdentity: { hasStaleIdentity: true, isShowcaseModel: false, findings: [] } }
  await mountRoute(stale)
  for (const id of ['a', 'b']) {
    expect(button('Initialize document').disabled).toBe(true)
    input('input[type=checkbox]').click()
    await flush()
    expect(button('Initialize document').disabled).toBe(false)
    button('Check settings').click()
    const pending = web.next('newProject.validate')
    web.reply(await changeDocument(id, 8), { ...stale, documentId: id, revision: 8 })
    web.reply(pending, { ...plan, errors: [{ message: 'old validation' }] })
    await flush()
    expect(input('input[type=checkbox]').checked).toBe(false)
    expect(target.textContent).not.toContain('old validation')
  }
  expect(target.textContent).toContain('The active document changed')
  expect(writes()).toEqual([])
})

it('ignores late state and preserves create inputs when unrelated projects switch', async () => {
  await mountRoute()
  for (const selector of ['#station', '#template', 'tbody input']) {
    input(selector).value = 'edited'
    input(selector).dispatchEvent(new Event('input', { bubbles: true }))
  }
  const first = await changeDocument('a', 7)
  const second = await changeDocument('b', 8)
  web.reply(second, { ...open, documentId: 'b', documentTitle: 'B.rvt', revision: 8 })
  web.reply(first, open)
  await flush()
  for (const selector of ['#station', '#template', 'tbody input']) expect(input(selector).value).toBe('edited')
  button('Initialize open document').click()
  await flush()
  expect(target.textContent).toContain('B.rvt')
})

it('does not submit to a different document when the target changes during validation', async () => {
  await mountRoute(open)
  button('Initialize document').click()
  const pending = web.next('newProject.validate')
  web.reply(await changeDocument('b', 8), { ...open, documentId: 'b', revision: 8 })
  web.reply(pending, plan)
  await flush()
  expect(writes()).toEqual([])
  expect(target.textContent).toContain('The active document changed')
})

it('labels committed readiness issues with the original document after a switch', async () => {
  await mountRoute(open)
  const run = await prepareRun(false)
  expect(run.payload).toMatchObject({ documentId: 'a', revision: 7 })
  web.reply(run, { jobId: 'init' })
  web.reply(await changeDocument('b', 8), { ...open, documentId: 'b', documentTitle: 'Other.rvt', revision: 8 })
  web.event('job.completed', { jobId: 'init', result: { ...saved, savedRvtPath: null, createdFromTemplate: false, postInitReady: false, postInitReadinessFailures: ['Missing view'] } })
  await flush()
  expect(target.textContent).toContain('Original.rvt')
  expect(target.textContent).not.toContain('Other.rvt')
  expect(target.textContent).toContain('Changes were kept')
  expect(target.textContent).toContain('Missing view')
  expect(web.sent('project.getSnapshot')).toHaveLength(1)
})

it('reports a saved file even when activation fails', async () => {
  await mountRoute()
  web.reply(await prepareRun(), { jobId: 'saved' })
  web.event('job.completed', { jobId: 'saved', result: { ...saved, openedInRevit: false } })
  await flush()
  expect(target.textContent).toContain('Saved but not opened')
  expect(target.textContent).toContain(saved.savedRvtPath)
})

it.each(['NEW_PROJECT_BUSY', 'NEW_PROJECT_STALE'])('shows immediate %s refusal', async code => {
  await mountRoute(open)
  web.fail(await prepareRun(false), code, 'Recheck the model')
  await flush()
  expect(target.textContent).toContain(code)
  expect(target.textContent).toContain('Recheck the model')
})

describe.each(['kit', 'run'])('%s job across navigation', kind => {
  it.each(['success', 'failure', 'cancelled', 'late cancel'])('retains progress and %s while away', async terminal => {
    const kit = kind === 'kit'
    await mountRoute()
    const start = await (kit ? prepareKit() : prepareRun())
    web.reply(start, { jobId: 'job' })
    await flush()
    leave()
    web.event('job.progress', { jobId: 'job', message: 'In Revit', percent: 42 })
    await mountRoute(empty, true)
    expect(target.textContent).toContain('In Revit')
    expect(writes()).toHaveLength(1)
    const cancel = terminal.includes('cancel')
    if (cancel) {
      button('Cancel').click()
      web.reply(web.next('job.cancel'), { cancelled: terminal === 'cancelled' })
      await flush()
      expect(button('Cancelling…').disabled).toBe(true)
      expect(target.textContent).not.toContain('Cancelled')
    }
    leave()
    const code = kit ? 'STARTER_KIT_GENERATION_FAILED' : 'NEW_PROJECT_REFUSED'
    if (terminal === 'failure') web.event('job.failed', { jobId: 'job', code, error: 'Cannot proceed' })
    else if (terminal === 'cancelled') web.event('job.failed', { jobId: 'job', cancelled: true })
    else web.event('job.completed', { jobId: 'job', result: kit ? generated : saved })
    await flush()
    await mountRoute(open, true)
    if (terminal === 'failure') {
      expect(target.textContent).toContain(code)
      expect(target.textContent).toContain('Cannot proceed')
    } else if (terminal === 'cancelled') expect(target.textContent).toContain('Cancelled')
    else if (kit) {
      expect(input('#template').value).toBe(generated.templatePath)
      expect(button('Create from template').getAttribute('aria-checked')).toBe('true')
    } else {
      expect(target.textContent).toContain('Project saved')
      expect(target.textContent).toContain(saved.savedRvtPath)
      expect(target.textContent).not.toContain('Cancelled')
    }
    expect(writes()).toHaveLength(1)
  })
})
