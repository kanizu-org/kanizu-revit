import { beforeEach, describe, expect, it, vi } from 'vitest'
import { get } from 'svelte/store'
import { createFakeBridge, settle, snapshot } from './fakeBridge'

let bridge: ReturnType<typeof createFakeBridge>

async function load() {
  vi.resetModules()
  bridge = createFakeBridge()
  vi.doMock('$lib/bridge/rpc', async (original) => ({
    ...(await original<typeof import('$lib/bridge/rpc')>()),
    request: bridge.request,
    on: bridge.on
  }))
  return import('../snapshot')
}

describe('project snapshot', () => {
  let mod: Awaited<ReturnType<typeof load>>
  beforeEach(async () => {
    mod = await load()
  })

  it('drops a late reply for the previous project after a document switch', async () => {
    const off = mod.watchProjectSnapshot()
    void mod.refreshProjectSnapshot()
    const forA = bridge.take('project.getSnapshot')

    bridge.emit('document.changed', { documentId: 'doc-b', documentTitle: 'B.rvt' })
    const forB = bridge.take('project.getSnapshot')

    forA.resolve(snapshot('doc-a', 4, 'A.rvt'))
    await settle()
    expect(get(mod.projectSnapshot).documentId).toBeUndefined()

    forB.resolve(snapshot('doc-b', 5, 'B.rvt'))
    await settle()
    expect(get(mod.projectSnapshot)).toMatchObject({ documentId: 'doc-b', revision: 5, title: 'B.rvt' })
    off()
  })

  it('clears the previous project at once when the document changes', async () => {
    const off = mod.watchProjectSnapshot()
    void mod.refreshProjectSnapshot()
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 1, 'A.rvt'))
    await settle()
    expect(get(mod.projectSnapshot).title).toBe('A.rvt')

    bridge.emit('project.changed', { documentId: 'doc-b', revision: 2 })

    expect(mod.hasProject(get(mod.projectSnapshot))).toBe(false)
    expect(get(mod.projectSnapshot).title).toBeUndefined()
    off()
  })

  it('reads again on a new revision of the same project, not on a repeat', async () => {
    const off = mod.watchProjectSnapshot()
    void mod.refreshProjectSnapshot()
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 3))
    await settle()

    bridge.emit('project.changed', { documentId: 'doc-a', revision: 3 })
    expect(bridge.sent('project.getSnapshot')).toBe(0)

    bridge.emit('project.changed', { documentId: 'doc-a', revision: 4 })
    expect(bridge.sent('project.getSnapshot')).toBe(1)
    expect(get(mod.projectSnapshot).documentId).toBe('doc-a')
    off()
  })

  it('reads again when the shown project reports a change outside the model, and ignores other projects', async () => {
    const off = mod.watchProjectSnapshot()
    void mod.refreshProjectSnapshot()
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 3))
    await settle()

    bridge.emit('project.statusChanged', { documentId: 'doc-b' })
    expect(bridge.sent('project.getSnapshot')).toBe(0)

    bridge.emit('project.statusChanged', { documentId: 'doc-a' })
    expect(bridge.sent('project.getSnapshot')).toBe(1)
    bridge.take('project.getSnapshot').resolve({ ...snapshot('doc-a', 3), syncState: 'gdbAhead' })
    await settle()
    // The revision did not move, so a review bound to it stays valid.
    expect(get(mod.projectSnapshot)).toMatchObject({ documentId: 'doc-a', revision: 3, syncState: 'gdbAhead' })
    off()
  })

  it('shows the empty state, and no project, when nothing is open or the read fails', async () => {
    void mod.refreshProjectSnapshot()
    bridge.take('project.getSnapshot').resolve(snapshot(null, 9))
    await settle()
    expect(get(mod.projectSnapshot)).toEqual({ state: 'none', revision: 9 })
    expect(mod.hasProject(get(mod.projectSnapshot))).toBe(false)

    void mod.refreshProjectSnapshot()
    bridge.take('project.getSnapshot').resolve(snapshot('doc-a', 10))
    await settle()
    void mod.refreshProjectSnapshot()
    bridge.take('project.getSnapshot').reject(new Error('Revit busy'))
    await settle()
    expect(get(mod.projectSnapshot)).toEqual(mod.NO_PROJECT)
  })
})
