<!--
  Send to Kanizu, the Send tab of Kanizu Sync: audits the model, then writes its GIS package (with
  the level and room indexes, no 3D Tiles) as a new version in the station folder, and says what
  changed since the last send. It sends only when Send is pressed: opening the page never sends,
  from the ribbon button (#/send/now) included. The first send asks for the station folder once.
  The tab stays mounted beside Receive, so it holds nothing across a change of the station link.
-->
<script lang="ts">
  import { onDestroy, onMount, untrack, type Snippet } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import { startJob, type JobProgress } from '$lib/bridge/jobs'
  import type { GisAuditFindingItem, GisStandardInspectResponse, StationSendRunResponse, StationSendStateResponse } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Chip, Progress, Result, Table } from '$lib/kit'
  import { ContinueBar, format } from '$lib/shell'
  import { changeLine } from '$lib/send/changes'
  import { PROJECT_CONTEXT_CHANGED_EVENT } from '$lib/projectContext'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'

  let {
    fromRibbon = false,
    waitingEdits = 0,
    onreviewedits,
    onfooter,
    onbusy
  }: {
    /** Opened by the ribbon's Send button, which used to send at once. */
    fromRibbon?: boolean
    /** GDB edits that wait for this model; a send writes the model's values over them. */
    waitingEdits?: number
    onreviewedits?: () => void
    onfooter?: (snippet: Snippet | null) => void
    onbusy?: (busy: boolean) => void
  } = $props()

  type Phase = 'loading' | 'ready' | 'auditing' | 'blocked' | 'sending' | 'sent'

  let phase = $state<Phase>('loading')
  let sendState = $state<StationSendStateResponse | null>(null)
  let folder = $state('')
  let folderKind = $state('')
  let errors = $state<string[]>([])
  let errorFindings = $state<GisAuditFindingItem[]>([])
  let progress = $state<JobProgress | null>(null)
  let result = $state<StationSendRunResponse | null>(null)
  let failure = $state<string | null>(null)
  /** Why what the tab shows changed under the user: a pressed Send was stopped, or the state was read again. */
  let notice = $state<'stopped' | 'reset' | null>(null)
  /** A read of the model's send state is on its way. */
  let reading = $state(false)

  const working = $derived(phase === 'auditing' || phase === 'sending')
  let picking = $state(false)
  const busy = $derived(phase === 'loading' || working || reading || picking)

  // What this tab holds (the folder, the document key, an audit's error list and its Send anyway)
  // was read for one station context: the model, and the station and folder it is linked to. A
  // receive, or anything else that changes that link, makes all of it void. `context` counts the
  // contexts seen; every reply is checked against the count it was asked under, so nothing asked
  // for an earlier context can land, and nothing held for one can be sent.
  let context = 0
  /** What was held is dropped and the model must be read again, once no audit or send is running. */
  let stale = $state(true)
  /** What the tab showed when it was dropped, to say so if the model now answers otherwise. */
  let shown: { folder: string; blocked: boolean } | null = null

  const active = $derived(hasProject($projectSnapshot))
  const stationContext = $derived(`${$projectSnapshot.documentId ?? ''}\n${$projectSnapshot.station?.id ?? ''}\n${$projectSnapshot.station?.name ?? ''}`)
  let seenContext: string | null = null

  function invalidate() {
    context++
    shown ??= { folder, blocked: phase === 'blocked' }
    sendState = null
    folder = ''
    folderKind = ''
    errors = []
    errorFindings = []
    if (phase === 'ready' || phase === 'blocked') {
      phase = 'loading'
      failure = null
    }
    stale = true
  }

  $effect(() => {
    const key = stationContext
    untrack(() => {
      if (seenContext !== null && key !== seenContext) invalidate()
      seenContext = key
    })
  })

  // A running audit or send ends first; what it does then is decided where it ends.
  $effect(() => {
    if (!stale || working || !active) return
    untrack(() => {
      stale = false
      void load()
    })
  })

  // Reading the send state is not work to wait for; an audit or a send is.
  $effect(() => {
    onbusy?.(working)
  })
  $effect(() => {
    onfooter?.(footerBar)
  })
  onDestroy(() => {
    onfooter?.(null)
    onbusy?.(false)
  })

  onMount(() => {
    // A receive, a georeference change and a switch of model all change what a send is bound to.
    const offDocument = on('document.changed', () => invalidate())
    const onContext = () => invalidate()
    window.addEventListener(PROJECT_CONTEXT_CHANGED_EVENT, onContext)
    return () => {
      offDocument()
      window.removeEventListener(PROJECT_CONTEXT_CHANGED_EVENT, onContext)
    }
  })

  /** Reads the model's send state. Reading never sends. A send that finished keeps its outcome on screen. */
  async function load() {
    const mine = context
    if (phase !== 'sent') phase = 'loading'
    reading = true
    try {
      const state = await request<StationSendStateResponse>('station.send.getState', {})
      if (mine !== context) return
      sendState = state
      folder = state.stationFolder
      folderKind = state.folderKind
    } catch (err: any) {
      if (mine !== context) return
      failure = err?.message ?? $t('Send.Error.Read', 'Could not read the model.')
    }
    // A read that was overtaken returned above and leaves these to the newer one.
    reading = false
    if (phase === 'loading') phase = 'ready'
    const before = shown
    shown = null
    if (before && notice === null && (before.blocked || (before.folder !== '' && before.folder !== folder))) notice = 'reset'
  }

  async function pickFolder() {
    if (busy) return
    picking = true
    failure = null
    const mine = context
    try {
      // A cancelled picker answers with no path; anything thrown is a real failure.
      const picked = (await request('dialog.openFolder', { title: $t('Send.PickFolder', 'Choose the station folder') })) as { path?: string }
      // A folder picked while the station context changed was picked for the previous one.
      if (!picked?.path || mine !== context) return
      const picks = await request<StationSendStateResponse>('station.send.getState', { stationFolder: picked.path })
      if (mine !== context) return
      // A previous audit and its override belong only to the target it inspected.
      errors = []
      errorFindings = []
      result = null
      phase = 'ready'
      folder = picks.stationFolder
      folderKind = picks.folderKind
      // The picked station's profile is the one the send will use.
      if (sendState) sendState = { ...sendState, lastSentFromAnotherFile: picks.lastSentFromAnotherFile, profileName: picks.profileName }
    } catch (err: any) {
      if (mine === context) failure = err?.message ?? $t('Send.Error.Read', 'Could not read the model.')
    } finally {
      picking = false
    }
  }

  /** Ends a pressed Send that the station context overtook. Nothing was sent; the model is read again. */
  function stop() {
    notice = 'stopped'
    phase = 'loading'
  }

  /**
   * Asks Revit, at the moment of sending, whether the model still records the folder and document
   * key this tab read. Not every change of the link is announced to the page (the ribbon's own
   * Sync from Kanizu is not), so the press itself is checked.
   */
  async function stillAsRead(mine: number): Promise<boolean> {
    const read = sendState
    let now: StationSendStateResponse
    try {
      now = await request<StationSendStateResponse>('station.send.getState', {})
    } catch (err: any) {
      if (mine === context) {
        failure = err?.message ?? $t('Send.Error.Read', 'Could not read the model.')
        phase = 'ready'
      } else stop()
      return false
    }
    if (
      mine === context && read &&
      now.stationFolder === read.stationFolder &&
      now.documentKey === read.documentKey &&
      now.linkStamp === read.linkStamp
    ) return true
    if (mine === context) invalidate()
    stop()
    return false
  }

  /** Audits first unless told to send anyway; stops on errors and lists them. */
  async function send(anyway: boolean) {
    if (busy || (anyway && phase !== 'blocked')) return
    failure = null
    result = null
    notice = null
    const mine = context
    // The audit and the send go to the same folder, for the same document: the ones on screen now.
    const target = {
      stationFolder: folder,
      documentKey: sendState?.documentKey ?? '',
      // The stamp describes the model's original link, even when the user picked another folder.
      linkStamp: sendState?.linkStamp,
      confirmNewFolder: folderKind === 'new'
    }
    progress = null
    phase = anyway ? 'sending' : 'auditing'
    if (!(await stillAsRead(mine))) return

    if (!anyway) {
      try {
        // The audit reads the rules of the folder this send goes to, which the export will use.
        const audit = await request<GisStandardInspectResponse>('gisStandard.inspect', { stationFolder: target.stationFolder })
        if (mine !== context) return stop()
        errorFindings = audit.findings.filter((finding) => finding.severity === 'error')
        errors = audit.exportBlockers
        if (errors.length > 0 || errorFindings.length > 0) {
          phase = 'blocked'
          return
        }
      } catch (err: any) {
        if (mine !== context) return stop()
        failure = err?.message ?? $t('Send.Error.Audit', 'Could not audit the model.')
        phase = 'ready'
        return
      }
    }

    phase = 'sending'
    try {
      const job = startJob<StationSendRunResponse>('station.send.run', target, { onProgress: (p) => (progress = p) })
      result = await job.result
      phase = 'sent'
    } catch (err: any) {
      failure = err?.message ?? $t('Send.Error.Send', 'The send failed.')
      phase = 'ready'
    }
  }

  function openAudit() {
    window.location.hash = '#/gis-standard'
  }

  const LAYER_KEYS: Record<string, string> = {
    unit: 'Send.Layer.Unit',
    detail: 'Send.Layer.Detail',
    opening: 'Send.Layer.Opening',
    fixture: 'Send.Layer.Fixture',
    level: 'Send.Layer.Level'
  }

  const sendSummary = $derived(
    folder
      ? format($t('Send.Summary', 'GIS package → {0}'), folder)
      : $t('Send.SummaryNoFolder', 'Choose a station folder to send')
  )
</script>

{#snippet footerBar()}
  <ContinueBar context={sendSummary}>
    <Button variant="primary" icon="send" onclick={() => send(false)} disabled={busy || !folder || folderKind === 'missing'} busy={phase === 'auditing' || phase === 'sending'}>
      {$t('Send.Send', 'Send')}
    </Button>
  </ContinueBar>
{/snippet}

  <div class="flex flex-col gap-3" data-testid="send-panel">
    <p class="text-body text-muted-foreground">{$t('Send.Promise', 'Audit the model and write its GIS package to the station folder. No 3D Tiles, so it takes seconds; Export to Cesium stays for the 3D viewer.')}</p>

    {#if fromRibbon && phase !== 'sent'}
      <Banner tone="info" title={$t('Sync.Send.NotAuto.Title', 'Nothing has been sent')}>
        {$t('Sync.Send.NotAuto', 'The Send button on the ribbon now opens this page instead of sending at once. Check the station folder, then press Send.')}
      </Banner>
    {/if}

    {#if notice === 'stopped'}
      <Banner tone="warning" title={$t('Sync.Send.Stopped.Title', 'Nothing was sent')} closeLabel={$t('Common.Dismiss', 'Dismiss')} onclose={() => (notice = null)}>
        {$t('Sync.Send.Stopped', 'The project or its station link changed after this tab read the model, so the send was stopped. The station folder was read again: check it, then press Send.')}
      </Banner>
    {:else if notice === 'reset'}
      <Banner tone="warning" title={$t('Sync.Send.Reset.Title', 'Send was read again from the model')} closeLabel={$t('Common.Dismiss', 'Dismiss')} onclose={() => (notice = null)}>
        {$t('Sync.Send.Reset', 'The project or its station link changed, so the station folder and the audit shown before no longer apply. Check the station folder before you send.')}
      </Banner>
    {/if}

    {#if failure}<Banner tone="danger" onclose={() => (failure = null)}>{failure}</Banner>{/if}

    {#if waitingEdits > 0 && phase !== 'sent'}
      <Banner tone="warning" title={format($t('Sync.Edits.Context', '{0} GDB edit(s) wait for review'), waitingEdits)}>
        {$t('Sync.Edits.SendWarning', 'Sending before they are reviewed writes the model\'s values over them.')}
        {#snippet actions()}
          {#if onreviewedits}<Button size="sm" onclick={onreviewedits}>{$t('Project.Step.Sync.Action', 'Review edits')}</Button>{/if}
        {/snippet}
      </Banner>
    {/if}

    <Card
      title={$t('Send.Folder.Title', 'Station folder')}
      description={$t('Send.Folder.Description', 'The model remembers it. Kanizu reads each send as a new export of this model.')}
    >
      <div class="flex items-center gap-2">
        {#if folder}
          <span class="min-w-0 flex-1 truncate font-mono text-small" title={folder}>{folder}</span>
        {:else}
          <span class="min-w-0 flex-1 text-small text-muted-foreground">{$t('Send.Folder.None', 'No station folder yet. Choose the one Kanizu opens for this station.')}</span>
        {/if}
        <Button size="sm" icon="folder-open" onclick={pickFolder} disabled={busy}>
          {folder ? $t('Send.Folder.Change', 'Change') : $t('Send.Folder.Choose', 'Choose')}
        </Button>
      </div>
      {#if folderKind === 'new'}
        <p class="mt-2 text-small text-warning-text">{$t('Send.Folder.New', 'This folder has no Kanizu versions yet. Sending makes it this station\'s folder.')}</p>
      {:else if folderKind === 'missing'}
        <p class="mt-2 text-small text-destructive-text">{$t('Send.Folder.Missing', 'This folder cannot be found. Check that the share is reachable, or choose another.')}</p>
      {/if}
      {#if sendState?.lastSentFromAnotherFile && phase !== 'sent'}
        <p class="mt-2 text-small text-warning-text">{$t('Send.OtherFile', 'The last send of this model came from another file, as after Save As. Check that this file should become the newest version, then Send.')}</p>
      {/if}
      {#if sendState && !sendState.profileName}
        <p class="mt-2 text-small text-warning-text">{$t('Send.NoProfile', 'This model has no floor plan export profile yet. Save one on GeoPackage Export first.')}</p>
      {/if}
    </Card>

    {#if phase === 'auditing'}
      <Progress label={$t('Send.Auditing', 'Auditing the model…')} />
    {:else if phase === 'sending'}
      <Progress value={progress?.percent ?? null} label={progress?.message || $t('Send.Sending', 'Sending…')} />
    {:else if phase === 'blocked'}
      <Banner tone="danger" title={format($t('Send.Blocked.Title', 'The audit found {0} error(s). Nothing was sent.'), errors.length + errorFindings.length)}>
        <ul class="ml-4 list-disc">
          {#each errors as message, index (index)}<li>{message}</li>{/each}
          {#each errorFindings.slice(0, 8) as finding, index (index)}<li><span class="text-muted-foreground">{finding.topic}:</span> {finding.message}</li>{/each}
        </ul>
        {#if errorFindings.length > 8}
          <p class="mt-1">{format($t('Send.Blocked.More', 'And {0} more on the GIS standard page.'), errorFindings.length - 8)}</p>
        {/if}
        <div class="mt-2 flex flex-wrap gap-2">
          <Button size="sm" variant="primary" icon="list-checks" onclick={openAudit}>{$t('Send.Blocked.Open', 'Open the audit')}</Button>
          <Button size="sm" onclick={() => send(true)} disabled={busy}>{$t('Send.Blocked.Anyway', 'Send anyway')}</Button>
        </div>
      </Banner>
    {:else if phase === 'sent' && result}
      <Result title={$t('Send.Done', 'Sent to Kanizu')}>
        <p>{changeLine(result, $t)}</p>
        {#if result.rulesDiffer}
          <p class="mt-1 text-small text-warning-text">{$t('Send.RulesDiffer', 'The last send used other GIS rules or another profile, so some edits may come from the rules rather than the model.')}</p>
        {/if}
        <p class="mt-1 truncate font-mono text-small text-muted-foreground" title={result.versionFolder}>
          {format($t('Send.Done.Where', 'In {0} s, to {1}'), result.seconds, result.versionFolder)}
        </p>
      </Result>
      {#if result.layers.length > 0}
        <Table>
          <thead>
            <tr>
              <th>{$t('Send.Layer', 'Layer')}</th>
              <th class="w-20 text-right">{$t('Send.Added', 'Added')}</th>
              <th class="w-20 text-right">{$t('Send.Edited', 'Edited')}</th>
              <th class="w-20 text-right">{$t('Send.Removed', 'Removed')}</th>
            </tr>
          </thead>
          <tbody>
            {#each result.layers as layer (layer.layer)}
              <tr>
                <td>{LAYER_KEYS[layer.layer] ? $t(LAYER_KEYS[layer.layer], layer.layer) : layer.layer}</td>
                <td class="text-right font-mono tabular-nums">{layer.added}</td>
                <td class="text-right font-mono tabular-nums">{layer.edited}</td>
                <td class="text-right font-mono tabular-nums">{layer.removed}</td>
              </tr>
            {/each}
          </tbody>
        </Table>
      {/if}
      {#if result.warnings.length > 0}
        <Banner tone="warning" title={format($t('Send.Warnings', '{0} warning(s)'), result.warnings.length)}>
          <ul class="ml-4 list-disc">
            {#each result.warnings as warning, index (index)}<li>{warning}</li>{/each}
          </ul>
        </Banner>
      {/if}
    {:else if phase === 'ready' && !folder}
      <p class="text-small text-muted-foreground">{$t('Send.ChooseFirst', 'Choose the station folder, then Send.')}</p>
    {/if}

    {#if phase !== 'sent'}
      <p class="text-small text-muted-foreground">
        <Chip tone="neutral">{$t('Send.NoTiles', 'GIS only')}</Chip>
        {$t('Send.NoTilesHint', 'Kanizu compares the GIS and pairs the levels as usual. Its Revit element change list compares two Export to Cesium versions, so it has nothing to list for a send.')}
      </p>
    {/if}
  </div>
