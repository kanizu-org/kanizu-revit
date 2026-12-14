import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { MUTATING, activeProject, hostStrings, installWebView, type WebView } from '$lib/project/__tests__/webview'

describe('ProjectRoute', () => {
  let web: WebView
  let unmountRoute: (() => void) | undefined
  let flush: () => Promise<void>

  async function mountRoute(language: 'english' | 'japanese' = 'english') {
    const { flushSync, mount, unmount } = await import('svelte')
    const { default: ProjectRoute } = await import('../ProjectRoute.svelte')
    flush = async () => {
      await Promise.resolve()
      await new Promise((resolve) => setTimeout(resolve, 0))
      flushSync()
    }
    const target = document.createElement('div')
    document.body.appendChild(target)
    const instance = mount(ProjectRoute, { target })
    unmountRoute = () => unmount(instance)
    flushSync()
    web.reply(web.next('localization.getAll'), hostStrings(language))
    await flush()
    return target
  }

  const step = (target: HTMLElement, id: string) => target.querySelector<HTMLElement>(`[data-step="${id}"]`)!
  const footer = (target: HTMLElement) => target.querySelector<HTMLElement>('[data-testid="continue-bar"]')

  beforeEach(() => {
    vi.resetModules()
    window.location.hash = '#/project'
    web = installWebView()
  })

  afterEach(() => {
    unmountRoute?.()
    unmountRoute = undefined
    document.body.innerHTML = ''
  })

  it('lists what a new project still needs and opens the page for the first step', async () => {
    const target = await mountRoute()
    expect(target.textContent).toContain('Reading the project')

    web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 3, { station: null, modelId: null, crsEpsg: null, verticalDatumEpsg: null, templateStatus: 'notSetUp' }))
    await flush()
    web.reply(web.next('gisDrift.waiting'), { count: 0, path: '' })
    await flush()

    expect(step(target, 'station').dataset.state).toBe('todo')
    expect(step(target, 'coordinates').dataset.state).toBe('todo')
    expect(step(target, 'standard').dataset.state).toBe('todo')
    // With no station there is nothing to be in step with: the round trip is not claimed as done.
    expect(step(target, 'sync').dataset.state).toBe('unknown')
    expect(step(target, 'heights').dataset.state).toBe('unknown')
    expect(target.textContent).toContain('0 of 5')
    expect(target.textContent).toContain('Not assigned yet')

    expect(step(target, 'coordinates').querySelector('button')!.textContent).toContain('Set up Georeference')
    expect(step(target, 'standard').querySelector('button')!.textContent).toContain('Set up the model')
    expect(footer(target)!.textContent).toContain('Next: Station link')
    footer(target)!.querySelector('button')!.click()
    expect(window.location.hash).toBe('#/sync/receive')

    expect(web.posted.filter((message) => MUTATING.includes(message.method))).toEqual([])
  })

  it('shows a set-up project as done, points at waiting GDB edits and reports the last run', async () => {
    const target = await mountRoute()
    web.reply(
      web.next('project.getSnapshot'),
      activeProject('doc-a', 3, { lastOutcome: { kind: 'bootstrapSync', outcome: 'succeeded', finishedAtUtc: '2026-11-02T03:04:05Z', warningCount: 2, detail: null } })
    )
    await flush()
    web.reply(web.next('gisDrift.waiting'), { count: 3, path: 'D:/synthetic/st-1/gis-drift/model-a.gis-drift.json' })
    await flush()

    expect(step(target, 'station').dataset.state).toBe('done')
    expect(step(target, 'station').textContent).toContain('Shin-Example (st-1)')
    expect(step(target, 'coordinates').dataset.state).toBe('done')
    expect(step(target, 'coordinates').textContent).toContain('EPSG:6677')
    expect(step(target, 'coordinates').textContent).toContain('Vertical datum EPSG:6695')
    expect(step(target, 'standard').dataset.state).toBe('done')
    expect(step(target, 'sync').dataset.state).toBe('attention')
    expect(step(target, 'sync').textContent).toContain('3 GDB edit(s) wait for review')
    expect(target.textContent).toContain('3 of 5')

    const outcome = target.querySelector('[data-testid="project-outcome"]')!
    expect(outcome.textContent).toContain('Receive from Kanizu')
    expect(outcome.textContent).toContain('Succeeded')
    expect(outcome.textContent).toContain('2 warning(s)')

    step(target, 'sync').querySelector('button')!.click()
    expect(window.location.hash).toBe('#/sync/review')
  })

  it('says what Revit could not report instead of calling it done', async () => {
    const target = await mountRoute()
    web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 3, { templateStatus: null }))
    await flush()
    web.fail(web.next('gisDrift.waiting'), 'HANDLER_ERROR', 'drift folder unreachable')
    await flush()

    expect(step(target, 'standard').dataset.state).toBe('unknown')
    expect(step(target, 'standard').textContent).toContain('could not read the GIS standard state')
    expect(step(target, 'sync').dataset.state).toBe('unknown')
    expect(step(target, 'sync').textContent).toContain('could not say whether GDB edits wait')
    expect(target.textContent).toContain('2 of 5')
  })

  it('shows the empty state without a project and asks Revit for nothing more', async () => {
    const target = await mountRoute()
    web.reply(web.next('project.getSnapshot'), { state: 'none', revision: 4 })
    await flush()

    expect(target.querySelector('[data-testid="no-project"]')!.textContent).toContain('No project is open')
    expect(target.querySelector('[data-testid="project-checklist"]')).toBeNull()
    expect(footer(target)).toBeNull()
    expect(web.sent('gisDrift.waiting')).toHaveLength(0)
    expect(Array.from(target.querySelectorAll('main button, section button'))).toHaveLength(0)
  })

  it('drops the GDB edit count of the previous project when another becomes active', async () => {
    const snapshots = await import('$lib/project/snapshot')
    const off = snapshots.watchProjectSnapshot()
    const target = await mountRoute()
    web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 3))
    await flush()
    const forA = web.next('gisDrift.waiting')

    web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
    await flush()
    web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 4, { title: 'Other.rvt' }))
    await flush()
    web.reply(forA, { count: 9, path: '' })
    await flush()

    expect(target.textContent).toContain('Other.rvt')
    expect(target.textContent).not.toContain('9 GDB edit(s)')
    expect(step(target, 'sync').textContent).toContain('Checking for GDB edits')

    web.reply(web.sent('gisDrift.waiting')[1], { count: 0, path: '' })
    await flush()
    expect(step(target, 'sync').dataset.state).toBe('done')
    off()
  })

  it('reads in Japanese', async () => {
    const target = await mountRoute('japanese')
    web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 3, { station: null }))
    await flush()
    web.reply(web.next('gisDrift.waiting'), { count: 0, path: '' })
    await flush()

    expect(target.querySelector('h1')!.textContent).toBe('プロジェクト')
    expect(step(target, 'station').textContent).toContain('駅とのリンク')
    expect(step(target, 'station').querySelector('button')!.textContent).toContain('Kanizu から受け取る')
    expect(footer(target)!.textContent).toContain('次の作業：駅とのリンク')
    expect(target.textContent).not.toContain('Station link')
  })

  describe('height reference (T.P.)', () => {
    const FRAME = 'hdf1:aa'
    const unanswered = { heightDatumFrame: FRAME }
    const tp = { heightDatumFrame: FRAME, heightDatumAnswer: 'TP', heightDatumStale: false }
    const card = (target: HTMLElement) => target.querySelector<HTMLElement>('[data-testid="height-datum"]')!
    const radios = (target: HTMLElement) => [...card(target).querySelectorAll<HTMLInputElement>('input[name="project-height-datum"]')]
    const radio = (target: HTMLElement, value: string) => radios(target).find((input) => input.value === value)!
    const checked = (target: HTMLElement) => radios(target).filter((input) => input.checked).map((input) => input.value)
    const save = (target: HTMLElement) => [...card(target).querySelectorAll('button')].find((button) => /Save answer|Saving|回答を保存/.test(button.textContent ?? '')) as HTMLButtonElement
    const status = (target: HTMLElement) => card(target).querySelector('[data-testid="height-datum-status"]')!.textContent

    async function open(height: Record<string, unknown>, language: 'english' | 'japanese' = 'english', overrides: Record<string, unknown> = {}) {
      const target = await mountRoute(language)
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 3, { ...height, ...overrides }))
      await flush()
      web.reply(web.next('gisDrift.waiting'), { count: 0, path: '' })
      await flush()
      return target
    }

    function pick(target: HTMLElement, value: string) {
      radio(target, value).click()
      return flush()
    }

    it('asks the question unanswered, preselects nothing and changes nothing by being opened', async () => {
      // A T.P. vertical datum code is on the project; it is not an answer.
      const target = await open(unanswered, 'english', { verticalDatumEpsg: 6695 })

      expect(card(target).dataset.state).toBe('unanswered')
      expect(card(target).textContent).toContain('Was the survey point elevation set from T.P. (Tokyo Peil)?')
      expect(card(target).textContent).toContain('Not answered')
      expect(checked(target)).toEqual([])
      expect(save(target).disabled).toBe(true)
      expect(step(target, 'heights').dataset.state).toBe('todo')
      expect(footer(target)!.textContent).toContain('Next: Height reference (T.P.)')

      // The step's button stays on the page and puts the keyboard on the question.
      footer(target)!.querySelector('button')!.click()
      expect(window.location.hash).toBe('#/project')
      expect(document.activeElement).toBe(radio(target, 'TP'))

      expect(web.posted.filter((message) => MUTATING.includes(message.method))).toEqual([])
    })

    it('saves a yes only on Save answer, bound to the reviewed document, revision and frame', async () => {
      const target = await open(unanswered)
      await pick(target, 'TP')
      expect(web.sent('project.confirmHeightDatum')).toHaveLength(0)
      expect(save(target).disabled).toBe(false)

      save(target).click()
      await flush()
      const sent = web.next('project.confirmHeightDatum')
      expect(sent.payload).toEqual({ documentId: 'doc-a', revision: 3, heightDatumFrame: FRAME, answer: 'TP' })
      // No second answer can be sent while Revit is writing.
      expect(save(target).disabled).toBe(true)
      expect(radios(target).every((input) => input.matches(':disabled'))).toBe(true)

      web.reply(sent, activeProject('doc-a', 4, { ...tp, heightDatumFrame: 'hdf1:bb' }))
      await flush()
      expect(card(target).dataset.state).toBe('answered')
      expect(card(target).dataset.answer).toBe('TP')
      expect(card(target).textContent).toContain('Saved in the model.')
      expect(card(target).textContent).toContain('T.P. confirmed')
      expect(checked(target)).toEqual(['TP'])
      expect(save(target).disabled).toBe(true)
      expect(step(target, 'heights').dataset.state).toBe('done')
      expect(web.sent('project.confirmHeightDatum')).toHaveLength(1)
    })

    it('keeps an explicit no apart from an unanswered question, and lets the answer be changed', async () => {
      const target = await open({ ...tp, heightDatumAnswer: 'notTp' })
      expect(card(target).dataset.state).toBe('answered')
      expect(card(target).dataset.answer).toBe('notTp')
      expect(card(target).textContent).toContain('Not T.P.')
      expect(card(target).textContent).not.toContain('Not answered')
      expect(status(target)).toContain('Answered for the current placement')
      expect(checked(target)).toEqual(['notTp'])
      expect(step(target, 'heights').dataset.state).toBe('done')
      // Picking the saved answer again is not a change.
      await pick(target, 'TP')
      await pick(target, 'notTp')
      expect(save(target).disabled).toBe(true)

      await pick(target, 'TP')
      save(target).click()
      await flush()
      expect(web.next('project.confirmHeightDatum').payload).toMatchObject({ answer: 'TP', revision: 3, heightDatumFrame: FRAME })
    })

    it('shows a stale answer as not applying and never preselects it', async () => {
      const target = await open({ ...tp, heightDatumStale: true })
      expect(card(target).dataset.state).toBe('stale')
      expect(card(target).dataset.answer).toBeUndefined()
      expect(checked(target)).toEqual([])
      expect(card(target).textContent).toContain('Answer again')
      expect(status(target)).toContain('You answered "Yes, it was set from T.P." for an earlier placement')
      expect(step(target, 'heights').dataset.state).toBe('attention')
      expect(save(target).disabled).toBe(true)
    })

    it('cannot be answered while Revit reports no valid frame', async () => {
      const target = await open({ heightDatumAnswer: 'TP', heightDatumStale: true })
      expect(card(target).dataset.state).toBe('noFrame')
      expect(radios(target).every((input) => input.matches(':disabled'))).toBe(true)
      expect(checked(target)).toEqual([])
      expect(save(target)).toBeUndefined()
      expect(card(target).textContent).toContain('Cannot be checked')
      expect(card(target).textContent).toContain('The earlier answer "Yes, it was set from T.P." does not apply.')
      const georeference = [...card(target).querySelectorAll('button')].find((button) => button.textContent?.includes('Open Georeference'))!
      georeference.click()
      expect(window.location.hash).toBe('#/georeference')
      expect(web.sent('project.confirmHeightDatum')).toHaveLength(0)
    })

    it('shows a stale refusal in Revit\'s words, claims nothing and reads the project again', async () => {
      const target = await open(unanswered)
      await pick(target, 'TP')
      save(target).click()
      await flush()
      web.fail(web.next('project.confirmHeightDatum'), 'HEIGHT_DATUM_REVIEW_STALE', 'The project changed after you reviewed it. Review the project again before you answer.')
      await flush()

      expect(card(target).textContent).toContain('Not saved. The model was not changed.')
      expect(card(target).textContent).toContain('The project changed after you reviewed it.')
      expect(card(target).textContent).not.toContain('Saved in the model.')
      // The pick is dropped: the user reviews the project Revit reports now and answers again.
      expect(checked(target)).toEqual([])
      expect(save(target).disabled).toBe(true)

      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 6, { heightDatumFrame: 'hdf1:cc' }))
      await flush()
      expect(card(target).dataset.state).toBe('unanswered')
      await pick(target, 'TP')
      save(target).click()
      await flush()
      expect(web.next('project.confirmHeightDatum').payload).toEqual({ documentId: 'doc-a', revision: 6, heightDatumFrame: 'hdf1:cc', answer: 'TP' })
    })

    it('keeps the pick when Revit could not write, so the same answer can be saved again', async () => {
      const target = await open(unanswered)
      await pick(target, 'notTp')
      save(target).click()
      await flush()
      web.fail(web.next('project.confirmHeightDatum'), 'HEIGHT_DATUM_WRITE_FAILED', 'The answer could not be saved in the model. Nothing was changed.')
      await flush()
      expect(card(target).textContent).toContain('The answer could not be saved in the model.')
      expect(card(target).dataset.state).toBe('unanswered')
      expect(checked(target)).toEqual(['notTp'])
      expect(save(target).disabled).toBe(false)
    })

    it('drops a pick when the placement changes before it is saved', async () => {
      const snapshots = await import('$lib/project/snapshot')
      const off = snapshots.watchProjectSnapshot()
      const target = await open(unanswered)
      await pick(target, 'TP')
      expect(checked(target)).toEqual(['TP'])

      web.event('project.changed', { documentId: 'doc-a', revision: 5 })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 5, { heightDatumFrame: 'hdf1:moved' }))
      await flush()
      expect(checked(target)).toEqual([])
      expect(save(target).disabled).toBe(true)
      expect(web.sent('project.confirmHeightDatum')).toHaveLength(0)
      off()
    })

    it('keeps a pick across an unrelated edit and sends the newest revision with it', async () => {
      const snapshots = await import('$lib/project/snapshot')
      const off = snapshots.watchProjectSnapshot()
      const target = await open(unanswered)
      await pick(target, 'TP')
      web.event('project.changed', { documentId: 'doc-a', revision: 5 })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-a', 5, unanswered))
      await flush()
      expect(checked(target)).toEqual(['TP'])
      save(target).click()
      await flush()
      expect(web.next('project.confirmHeightDatum').payload).toEqual({ documentId: 'doc-a', revision: 5, heightDatumFrame: FRAME, answer: 'TP' })
      off()
    })

    it('shows nothing of project A when project B becomes active while the answer is being saved', async () => {
      const snapshots = await import('$lib/project/snapshot')
      const off = snapshots.watchProjectSnapshot()
      const target = await open(unanswered)
      await pick(target, 'TP')
      save(target).click()
      await flush()
      const forA = web.next('project.confirmHeightDatum')

      web.event('document.changed', { documentId: 'doc-b', documentTitle: 'Other.rvt' })
      await flush()
      web.reply(web.next('project.getSnapshot'), activeProject('doc-b', 9, { title: 'Other.rvt', heightDatumFrame: 'hdf1:zz' }))
      await flush()
      web.reply(web.next('gisDrift.waiting'), { count: 0, path: '' })
      await flush()

      // B is unanswered, nothing picked, and not held up by A's request.
      expect(target.textContent).toContain('Other.rvt')
      expect(card(target).dataset.state).toBe('unanswered')
      expect(checked(target)).toEqual([])
      expect(radios(target).some((input) => input.matches(':disabled'))).toBe(false)

      // A's late reply, saved as T.P., lands now.
      web.reply(forA, activeProject('doc-a', 4, tp))
      await flush()
      expect(target.textContent).toContain('Other.rvt')
      expect(card(target).dataset.state).toBe('unanswered')
      expect(card(target).textContent).not.toContain('Saved in the model.')
      expect(checked(target)).toEqual([])
      const { get } = await import('svelte/store')
      expect(get(snapshots.projectSnapshot)).toMatchObject({ documentId: 'doc-b', revision: 9 })

      // An answer for B is bound to B.
      await pick(target, 'notTp')
      save(target).click()
      await flush()
      expect(web.next('project.confirmHeightDatum').payload).toEqual({ documentId: 'doc-b', revision: 9, heightDatumFrame: 'hdf1:zz', answer: 'notTp' })
      off()
    })

    it('reads in Japanese, with Revit\'s own refusal text', async () => {
      const target = await open({ ...tp, heightDatumStale: true }, 'japanese')
      expect(card(target).textContent).toContain('高さの基準（T.P.）')
      expect(card(target).textContent).toContain('測量点の標高は T.P.（東京湾平均海面）基準で設定しましたか？')
      expect(card(target).textContent).toContain('再回答が必要')
      expect(status(target)).toContain('以前の配置について「はい、T.P. 基準で設定しました」と回答しました。')
      expect(step(target, 'heights').textContent).toContain('下で回答する')
      expect(card(target).textContent).not.toMatch(/Answer|Height|Saved|placement/)

      await pick(target, 'notTp')
      save(target).click()
      await flush()
      web.fail(web.next('project.confirmHeightDatum'), 'HEIGHT_DATUM_REVIEW_STALE', hostStrings('japanese').strings['HeightDatum.Refused.ReviewStale'])
      await flush()
      expect(card(target).textContent).toContain('保存していません。モデルは変更されていません。')
      expect(card(target).textContent).toContain('確認した後にプロジェクトが変更されました。')
    })
  })
})
