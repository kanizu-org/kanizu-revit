<script lang="ts">
  import { onDestroy, tick, untrack } from 'svelte'
  import { parsePartition } from '$lib/plateau/partitions'
  import { request } from '$lib/bridge/rpc'
  import { activeDocument, cancelManage, completion, inspect, invalidate, manageInventory, manageJob, refuseInventory, runManage } from './manageJob'
  import { t } from '$lib/i18n'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'
  import { Banner, Button, Chip, Dialog, Progress, type Tone } from '$lib/kit'
  import {
    addedThemeOfLayer,
    knownStatus,
    readSelection,
    refusalOf,
    type AddedTheme,
    type ContextEntry,
    type ContextGroup,
    type ContextIdentity,
    type KnownStatus,
    type Refusal
  } from './inventory'

  interface Props {
    open: boolean
    onrefresh: (documentId: string, entry: ContextEntry) => void
    fmt: (template: string, ...args: (string | number)[]) => string
  }

  let { open = $bindable(), fmt, onrefresh }: Props = $props()

  const view = $derived($manageInventory)
  const job = $derived($manageJob?.documentId === $activeDocument ? $manageJob : null)
  let removing = $state.raw<ContextEntry | null>(null)
  let confirmingRvt = $state.raw<{ entry: ContextEntry; action: 'unload' | 'reload' } | null>(null)
  let selecting = $state<string | null>(null)
  const working = $derived(view.kind === 'loading' || selecting !== null || !!$manageJob?.running)
  /** What Revit answered to the last Select in Revit. Only a confirmed, non-zero count is a success. */
  let outcome = $state<{ entryId: string; ok: boolean; message: string } | null>(null)

  // Advanced by close, a new inspection, a model change and unmount. A reply holding an older one is dropped.
  let ticket = 0

  let dialog: HTMLDialogElement | undefined = $state()
  let opener: HTMLElement | null = null
  const uid = Math.random().toString(36).slice(2, 9)
  const titleId = `manage-title-${uid}`

  const STATUS_TONE: Record<KnownStatus, Tone> = { original: 'success', copy: 'info', ambiguous: 'warning', unreadable: 'warning' }

  const statusLabels = $derived<Record<KnownStatus, string>>({
    original: $t('Import.Manage.Status.Original', 'Original'),
    copy: $t('Import.Manage.Status.Copy', 'Copy'),
    ambiguous: $t('Import.Manage.Status.Ambiguous', 'Uncertain'),
    unreadable: $t('Import.Manage.Status.Unreadable', 'Unreadable')
  })
  const legend = $derived<{ status: KnownStatus; text: string }[]>([
    { status: 'original', text: $t('Import.Manage.Legend.Original', 'The elements an import created in this project.') },
    { status: 'copy', text: $t('Import.Manage.Legend.Copy', 'Duplicates of imported elements, for example made by copying or mirroring.') },
    { status: 'ambiguous', text: $t('Import.Manage.Legend.Ambiguous', 'More than one set of elements claims to be the same original, so the owner cannot be told.') },
    { status: 'unreadable', text: $t('Import.Manage.Legend.Unreadable', 'The ownership record on these elements could not be read.') }
  ])

  function statusLabel(status: string): string {
    const known = knownStatus(status)
    if (known) return statusLabels[known]
    return status ? fmt($t('Import.Manage.Status.Unrecognized', 'Unrecognized status: {0}'), status) : $t('Import.Manage.Status.Unknown', 'Unknown status')
  }
  function statusTone(status: string): Tone {
    const known = knownStatus(status)
    return known ? STATUS_TONE[known] : 'neutral'
  }
  const elements = (count: number) => (count === 1 ? $t('Import.Manage.Count.One', '1 element') : fmt($t('Import.Manage.Count.Many', '{0} elements'), count))
  const entriesLabel = (count: number) => (count === 1 ? $t('Import.Manage.Entries.One', '1 entry') : fmt($t('Import.Manage.Entries.Many', '{0} entries'), count))
  const sources = $derived(new Map([
    ['local', $t('Import.Manage.Local', 'Local')], ['online', $t('Import.Manage.Online', 'Online')], ['terrain', $t('Import.Manage.Terrain', 'Terrain')]
  ]))
  const layers = $derived(new Map([
    ['building', $t('Import.Selection.Feature.Building', 'Buildings')], ['road', $t('Import.Selection.Feature.Road', 'Roads')],
    ['sidewalk', $t('Import.Selection.Feature.Sidewalk', 'Sidewalks')], ['bridge', $t('Import.Selection.Feature.Bridge', 'Bridges')],
    ['vegetation', $t('Import.Selection.Feature.Vegetation', 'Vegetation')], ['landUse', $t('Import.Selection.Feature.LandUse', 'Land use')],
    ['ground', $t('Import.Manage.Ground', 'Ground')], ['relief', $t('Import.Manage.Terrain', 'Terrain')], ['dxf', $t('Import.Manage.Dxf', 'Linked DXF')],
    ['rvt', $t('Import.Manage.Rvt', 'Linked Revit')]
  ]))
  const sourceName = (group: ContextGroup) => sources.get(group.contextId) ?? (group.contextId || $t('Import.Manage.Unknown.Source', 'Unknown source'))
  // The added local themes carry the names the Select step gives their categories.
  const themeNames = $derived<Record<AddedTheme, string>>({
    Railway: $t('Import.Selection.Feature.Railway', 'Railways'),
    WaterBody: $t('Import.Selection.Feature.WaterBody', 'Water bodies'),
    Square: $t('Import.Selection.Feature.Square', 'Squares'),
    CityFurniture: $t('Import.Selection.Feature.CityFurniture', 'City furniture')
  })
  const layerName = (group: ContextGroup) => {
    const theme = addedThemeOfLayer(group.layer)
    return theme ? themeNames[theme] : layers.get(group.layer) ?? (group.layer || $t('Import.Manage.Unknown.Layer', 'Unknown layer'))
  }

  const representations = $derived(new Map([
    ['embedded', $t('Import.Manage.Embedded', 'Embedded')], ['ground', $t('Import.Manage.Toposolid', 'Toposolid')],
    ['linked-dxf', $t('Import.Manage.Dxf', 'Linked DXF')], ['linked-rvt', $t('Import.Manage.Rvt', 'Linked Revit')]
  ]))
  const linkLabels = $derived(new Map([
    ['loaded', $t('Import.Manage.Loaded', 'Loaded')], ['unloaded', $t('Import.Manage.Unloaded', 'Unloaded')],
    ['not-found', $t('Import.Manage.Missing', 'File missing')], ['locally-unloaded', $t('Import.Manage.LocallyUnloaded', 'Unloaded (local)')]
  ]))
  const reasons = $derived(new Map([
    ['pinned', $t('Import.Manage.Pinned', 'Pinned')], ['in-group', $t('Import.Manage.Group', 'In a group')],
    ['shared-link', $t('Import.Manage.Shared', 'Shared link type')], ['edited', $t('Import.Manage.Edited', 'Edited')],
    ['painted', $t('Import.Manage.Painted', 'Painted faces')], ['has-dependents', $t('Import.Manage.Dependents', 'Dependent elements')],
    ['has-subdivisions', $t('Import.Manage.Subdivisions', 'Subdivisions')], ['has-inserts', $t('Import.Manage.Inserts', 'Inserts')],
    ['has-excavations', $t('Import.Manage.Excavations', 'Excavations')], ['moved-or-reanchored', $t('Import.Manage.Moved', 'Placement changed')],
    ['placement-unverified', $t('Import.Manage.PlacementUnverified', 'Placement cannot be verified')],
    ['unmanaged-file', $t('Import.Manage.Unmanaged', 'Not the managed file')]
  ]))
  const explain = (codes: string[]) => codes.map(code => reasons.get(code)).filter(Boolean).join(' · ')
  const missing = $derived($t('Import.Manage.Restore', 'The linked DXF file is missing from the project\'s _PLATEAU folder. Restore the file and reload it, or remove this link and re-import the area.'))
  const missingRvt = $derived($t('Import.Manage.RestoreRvt', 'The linked Revit file is missing from the project\'s _PLATEAU folder. Restore the file and reload it, or remove this link.'))
  const missingFor = (representation: string) => representation === 'linked-rvt' ? missingRvt : missing
  const errors = $derived<Record<Refusal, string>>({
    'no-project': $t('Import.Manage.NoProject.Title', 'No project is open'),
    stale: $t('Import.Manage.Stale.Revision.Title', 'The project changed'),
    unavailable: $t('Import.Manage.Failed', 'Revit could not complete the operation. Check the model before retrying.'),
    busy: $t('Import.Manage.Busy', 'Wait for the current PLATEAU operation to finish.'),
    'read-only': $t('Import.Manage.ReadOnly', 'This project is read-only.'),
    family: $t('Import.Manage.Family', 'Open a project instead of a family.'),
    'not-owned': $t('Import.Manage.NotOwned', 'Only a verified original can be changed.'),
    protected: $t('Import.Manage.Protected', 'Protected'),
    unsupported: $t('Import.Manage.Unsupported', 'This action is not available for this entry.'),
    missing,
    cascade: $t('Import.Manage.Cascade', 'Revit tried to remove a different set of elements. Check the model before retrying.')
  })

  $effect(() => {
    if (!open || view.kind !== 'ready') {
      ticket++
      selecting = null
      removing = null
      confirmingRvt = null
      outcome = null
      if (open) void tick().then(() => {
        if (dialog && !dialog.contains(document.activeElement)) dialog.querySelector<HTMLElement>('[data-manage-recheck]')?.focus()
      })
    }
  })

  onDestroy(() => {
    ticket++
    invalidate()
  })

  $effect(() => {
    if (!dialog) return
    if (open) untrack(show)
    else untrack(hide)
  })

  function show() {
    if (!dialog || dialog.open) return
    opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    // jsdom and old engines have no showModal; the attribute keeps them working.
    if (typeof dialog.showModal === 'function') dialog.showModal()
    else dialog.setAttribute('open', '')
    if (view.kind !== 'ready' && view.kind !== 'loading') void inspect()
    void tick().then(() => dialog?.querySelector<HTMLElement>('[data-manage-close]')?.focus())
  }

  function hide() {
    if (!dialog || !dialog.open) return
    // A pending frame inspection still belongs to the badge when the drawer closes.
    if (view.kind === 'loading' && !hasProject($projectSnapshot)) invalidate()
    if (typeof dialog.close === 'function') dialog.close()
    else dialog.removeAttribute('open')
    // Back to the control that opened Manage, when it is still on the page.
    if (opener?.isConnected) opener.focus()
    opener = null
  }

  function close() {
    open = false
  }

  async function confirmRemoval(entry: ContextEntry) {
    removing = entry
    await tick()
    dialog?.querySelector<HTMLElement>('[data-cancel-remove]')?.focus()
  }

  async function confirmRvtAction(entry: ContextEntry, action: 'unload' | 'reload') {
    confirmingRvt = { entry, action }
    await tick()
    dialog?.querySelector<HTMLElement>('[data-cancel-rvt-action]')?.focus()
  }

  async function select(entry: ContextEntry) {
    if (working || view.kind !== 'ready') return
    const mine = ticket
    const asked: ContextIdentity = { documentId: view.inventory.documentId, revision: view.inventory.revision }
    selecting = entry.entryId
    outcome = null
    try {
      const reply = await request('plateau.context.select', { ...asked, entryId: entry.entryId })
      if (mine !== ticket) return
      const selected = readSelection(reply, asked)
      if (selected === 'stale') {
        invalidate({ kind: 'stale', reason: 'revision' })
      } else if (selected === null) {
        outcome = { entryId: entry.entryId, ok: false, message: $t('Import.Manage.Select.Unconfirmed', 'Revit did not confirm the selection. Check the selection in Revit, or inspect again.') }
      } else if (selected === 0) {
        outcome = { entryId: entry.entryId, ok: false, message: $t('Import.Manage.Select.Nothing', 'Revit selected no elements for this entry. Inspect again to check the list.') }
      } else {
        outcome = {
          entryId: entry.entryId,
          ok: true,
          message: selected === 1 ? $t('Import.Manage.Selected.One', '1 element selected in Revit.') : fmt($t('Import.Manage.Selected.Many', '{0} elements selected in Revit.'), selected)
        }
      }
    } catch (err) {
      if (mine !== ticket) return
      const refusal = refusalOf(err)
      if (refusal === 'stale' || refusal === 'no-project') {
        refuseInventory(refusal)
      } else {
        outcome = {
          entryId: entry.entryId,
          ok: false,
          message:
            refusal === 'unavailable'
              ? $t('Import.Manage.Select.Unavailable', 'Revit cannot select these elements right now. Inspect again, then try once more.')
              : $t('Import.Manage.Select.Unconfirmed', 'Revit did not confirm the selection. Check the selection in Revit, or inspect again.')
        }
      }
    } finally {
      if (mine === ticket) {
        selecting = null
      }
    }
  }

  function oncancel(event: Event) {
    event.preventDefault()
    close()
  }

  function onclick(event: MouseEvent) {
    // A click on the backdrop lands on the <dialog> itself.
    if (event.target === dialog) close()
  }
</script>

<dialog
  bind:this={dialog}
  data-manage
  aria-labelledby={titleId}
  class="manage-drawer fixed inset-y-0 left-auto right-0 m-0 h-full max-h-none w-[min(480px,100vw)] max-w-none overflow-hidden rounded-l-2xl border-l border-border bg-card p-0 text-foreground shadow-[var(--shadow-card)]"
  {oncancel}
  {onclick}
>
  {#if open}
    <div class="flex h-full min-h-0 flex-col">
      <header class="shrink-0 border-b border-border px-5 pb-3 pt-4">
        <div class="flex items-start justify-between gap-3">
          <h2 id={titleId} class="min-w-0 text-title font-semibold text-foreground">{$t('Import.Manage.Title', 'Manage PLATEAU context')}</h2>
          <span aria-live="polite" class="shrink-0">
            {#if view.kind === 'ready'}<Chip>{entriesLabel(view.inventory.entries.length)}</Chip>{/if}
          </span>
        </div>
        {#if view.kind === 'ready' && view.title}
          <p class="mt-0.5 truncate text-small text-foreground" title={view.title}>{view.title}</p>
        {/if}
        <p class="mt-1 text-small text-muted-foreground">
          {$t('Import.Manage.Intro', 'Review imported context. Revit checks for edits and dependencies before making changes.')}
        </p>
      </header>

      <div class="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto px-5 py-4">
        {#if job}
          <section aria-live="polite" class="flex flex-col gap-1.5 text-small">
            <span class="break-all font-mono">{job.partitionLabel}</span>
            {#if job.running}
              {@const label = job.action === 'remove' ? $t('Import.Manage.Removing', 'Removing context…')
                : job.action === 'unload' ? $t('Import.Manage.Unloading', 'Unloading linked Revit model…')
                : job.representation === 'linked-rvt' ? $t('Import.Manage.ReloadingRvt', 'Reloading linked Revit model…')
                : $t('Import.Manage.Reloading', 'Reloading linked DXF…')}
              <Progress {label} value={job.progress?.percent == null ? null : job.progress.percent / 100} />
              <Button disabled={job.cancelling} onclick={cancelManage}>{$t('Common.Cancel', 'Cancel')}</Button>
            {:else if job.result}
              <p class="text-success-text">{completion(job.action, job.representation)}</p>
            {:else if job.error}
              <p role="alert" class="text-destructive-text">{job.error === 'missing' ? missingFor(job.representation) : errors[job.error]} {explain(job.protectionReasons)}</p>
            {:else if job.cancelled}
              {$t('Import.Manage.Cancelled', 'Operation cancelled.')}
            {/if}
          </section>
        {/if}
        {#if view.kind === 'loading'}
          <Progress label={$t('Import.Manage.Loading', 'Reading the PLATEAU context in this project…')} />
        {:else if view.kind === 'none'}
          <Banner tone="neutral" title={$t('Import.Manage.NoProject.Title', 'No project is open')}>
            {$t('Import.Manage.NoProject.Body', 'Open a Revit project, then inspect again.')}
          </Banner>
        {:else if view.kind === 'stale'}
          {#if view.reason === 'project'}
            <Banner tone="warning" title={$t('Import.Manage.Stale.Project.Title', 'The active project changed')}>
              {$t('Import.Manage.Stale.Project.Body', 'The list belonged to the project that was active before, so it was cleared. Inspect again to read this project.')}
            </Banner>
          {:else}
            <Banner tone="warning" title={$t('Import.Manage.Stale.Revision.Title', 'The project changed')}>
              {$t('Import.Manage.Stale.Revision.Body', 'The model changed after the list was read, so the list was cleared and nothing can be selected from it. Inspect again to read the current context.')}
            </Banner>
          {/if}
        {:else if view.kind === 'error'}
          <Banner tone="danger" title={$t('Import.Manage.Error.Title', 'The PLATEAU context could not be read.')}>
            {view.reason === 'unavailable'
              ? $t('Import.Manage.Error.Unavailable', 'Revit cannot list the PLATEAU context right now. Inspect again in a moment.')
              : $t('Import.Manage.Error.Unreadable', 'Revit did not return a list that can be shown. Inspect again.')}
          </Banner>
        {:else if view.kind === 'ready'}
          {#if view.inventory.entries.length === 0 && view.inventory.legacyCount === 0}
            <div class="flex flex-col gap-1">
              <p class="text-body font-medium text-foreground">{$t('Import.Manage.Empty.Title', 'This project has no PLATEAU context yet.')}</p>
              <p class="text-small text-muted-foreground">{$t('Import.Manage.Empty.Body', 'Close Manage and import an area to add some.')}</p>
            </div>
          {/if}

          {#if view.inventory.entries.length > 0}
            <div class="flex flex-col gap-1.5">
              <p class="text-small text-muted-foreground">
                {$t('Import.Manage.StatusNote', 'Status describes ownership only. An original can still have edits that prevent it from being replaced.')}
              </p>
              <details class="rounded-control border border-border px-3 py-2 text-small">
                <summary class="cursor-pointer font-medium text-foreground">{$t('Import.Manage.Legend.Title', 'What each status means')}</summary>
                <dl class="mt-2 grid grid-cols-[auto_minmax(0,1fr)] items-baseline gap-x-3 gap-y-1.5">
                  {#each legend as item (item.status)}
                    <dt><Chip tone={STATUS_TONE[item.status]}>{statusLabels[item.status]}</Chip></dt>
                    <dd class="text-muted-foreground">{item.text}</dd>
                  {/each}
                </dl>
              </details>
            </div>

            {#each view.groups as group, index (group.key)}
              <section data-group aria-labelledby="manage-group-{uid}-{index}" class="flex flex-col gap-1.5">
                <h3 id="manage-group-{uid}-{index}" class="break-words text-small font-medium text-foreground">{`${sourceName(group)} · ${layerName(group)}`}</h3>
                <ul class="rounded-card border border-border bg-card">
                  {#each group.entries as entry, position (entry.entryId)}
                    {@const rowId = `manage-entry-${uid}-${index}-${position}`}
                    <li data-entry={entry.entryId} class="flex flex-col gap-1.5 border-b border-border px-3 py-2 last:border-b-0">
                      <div class="flex flex-wrap items-center justify-between gap-x-3 gap-y-1.5">
                        <div id={rowId} class="flex min-w-0 flex-col gap-1">
                          <span class="break-all font-mono text-small text-foreground">{entry.partition || $t('Import.Manage.Unknown.Partition', 'Unnamed partition')}</span>
                          <span class="flex flex-wrap items-center gap-1.5">
                            <Chip tone={statusTone(entry.status)}>{statusLabel(entry.status)}</Chip>
                            {#if representations.has(entry.representation)}<Chip>{representations.get(entry.representation)}</Chip>{/if}
                            {#if entry.linkStatus && linkLabels.has(entry.linkStatus)}<Chip tone={entry.linkStatus === 'not-found' ? 'warning' : 'neutral'}>{linkLabels.get(entry.linkStatus)}</Chip>{/if}
                            {#if entry.lod}<Chip>{entry.lod}</Chip>{/if}
                            {#if entry.isProtected}<Chip tone="warning">{errors.protected}</Chip>{explain(entry.protectionReasons)}{/if}
                            <span class="font-mono text-caption tabular-nums text-muted-foreground">{elements(entry.count)}</span>
                          </span>
                        </div>
                        <Button
                          size="sm"
                          icon="crosshair"
                          aria-describedby="{rowId} manage-select-note-{uid}"
                          busy={selecting === entry.entryId}
                          disabled={working || !entry.supportedActions.includes('select')}
                          onclick={() => select(entry)}
                        >
                          {$t('Import.Manage.Select', 'Select in Revit')}
                        </Button>
                        {#if entry.supportedActions.includes('reload') && entry.linkStatus !== 'not-found'}
                          <Button size="sm" icon="refresh-cw" disabled={working} onclick={() => entry.representation === 'linked-rvt'
                            ? confirmRvtAction(entry, 'reload') : runManage(entry, 'reload')}>{$t('Import.Manage.Reload', 'Reload')}</Button>
                        {/if}
                        {#if entry.representation === 'linked-rvt' && entry.linkStatus === 'loaded' && entry.supportedActions.includes('unload')}
                          <Button size="sm" disabled={working} onclick={() => confirmRvtAction(entry, 'unload')}>{$t('Import.Manage.Unload', 'Unload')}</Button>
                        {/if}
                        {#if entry.supportedActions.includes('refresh') && entry.status === 'original' && !entry.isProtected && entry.linkStatus !== 'not-found' && parsePartition(entry)}
                          <Button size="sm" disabled={working} onclick={() => {
                            if (view.kind !== 'ready') return
                            open = false
                            onrefresh(view.inventory.documentId, entry)
                          }}>{$t('Import.Manage.Refresh', 'Refresh')}</Button>
                        {/if}
                        {#if entry.supportedActions.includes('remove')}
                          <Button size="sm" icon="trash-2" disabled={working} onclick={() => confirmRemoval(entry)}>{$t('Import.Manage.Remove', 'Remove')}</Button>
                        {/if}
                      </div>
                      {#if entry.linkStatus === 'not-found'}<p class="text-small text-muted-foreground">{missingFor(entry.representation)}</p>{/if}
                      {#if outcome?.entryId === entry.entryId}
                        <p role={outcome.ok ? 'status' : 'alert'} class="text-small font-medium {outcome.ok ? 'text-success-text' : 'text-destructive-text'}">{outcome.message}</p>
                      {/if}
                    </li>
                  {/each}
                </ul>
              </section>
            {/each}

            <p id="manage-select-note-{uid}" class="text-small text-muted-foreground">
              {$t('Import.Manage.SelectNote', 'Select in Revit replaces the current Revit selection with the elements of one entry. Visibility and the model stay as they are.')}
            </p>
          {/if}

          {#if view.inventory.legacyCount > 0}
            <section data-legacy aria-labelledby="manage-legacy-{uid}" class="flex flex-col gap-1">
              <h3 id="manage-legacy-{uid}" class="text-small font-medium text-foreground">{$t('Import.Manage.Legacy.Title', 'Older PLATEAU elements')}</h3>
              <p class="text-small text-muted-foreground">
                {view.inventory.legacyCount === 1
                  ? $t('Import.Manage.Legacy.One', '1 element from an earlier version has no current context record. Its ownership is not verified, so it is only counted here.')
                  : fmt($t('Import.Manage.Legacy.Many', '{0} elements from an earlier version have no current context record. Their ownership is not verified, so they are only counted here.'), view.inventory.legacyCount)}
              </p>
            </section>
          {/if}

          <section aria-labelledby="manage-update-{uid}" class="flex flex-col gap-1">
            <h3 id="manage-update-{uid}" class="text-small font-medium text-foreground">{$t('Import.Manage.Update.Title', 'Updating context')}</h3>
            <p class="text-small text-muted-foreground">
              {$t('Import.Manage.Update.Body', 'To update an area, close Manage and import the same area again. An import replaces only what Revit lets it replace: edited or protected elements can stay as they are.')}
            </p>
          </section>
        {/if}
      </div>

      <footer class="flex shrink-0 flex-wrap justify-end gap-1.5 border-t border-border bg-muted px-5 py-3">
        <Button
          data-manage-recheck
          variant={view.kind === 'ready' || view.kind === 'loading' ? 'secondary' : 'primary'}
          icon="refresh-cw"
          disabled={working}
          onclick={() => inspect()}
        >
          {$t('Import.Manage.Recheck', 'Inspect again')}
        </Button>
        <Button data-manage-close onclick={close}>{$t('Common.Close', 'Close')}</Button>
        <p class="text-caption text-muted-foreground">{$t('Import.Manage.Links', 'The Revit API cannot unload CAD links. Use Manage Links in Revit.')}</p>
      </footer>
      {#if confirmingRvt}
        {@const { entry, action } = confirmingRvt}
        {@const title = action === 'unload' ? $t('Import.Manage.ConfirmUnload', 'Unload this linked Revit model?')
          : $t('Import.Manage.ConfirmReloadRvt', 'Reload this linked Revit model?')}
        <Dialog open size="sm" {title} closeLabel={$t('Common.Close', 'Close')} onclose={() => (confirmingRvt = null)}>
          <p class="break-all font-mono">{entry.partition} · {elements(entry.count)}</p>
          <p>{action === 'unload'
            ? $t('Import.Manage.UnloadWarn', 'Unloading a linked Revit model cannot be undone and clears Revit\'s Undo history.')
            : $t('Import.Manage.ReloadRvtWarn', 'Reloading a linked Revit model cannot be undone and clears Revit\'s Undo history.')}</p>
          {#if action === 'unload'}<p>{$t('Import.Manage.KeepRvt', 'The .rvt file stays on disk.')}</p>{/if}
          {#snippet footer()}
            <Button data-cancel-rvt-action onclick={() => (confirmingRvt = null)}>{$t('Common.Cancel', 'Cancel')}</Button>
            <Button variant="danger" disabled={working} onclick={() => { void runManage(entry, action); confirmingRvt = null }}>
              {action === 'unload' ? $t('Import.Manage.Unload', 'Unload') : $t('Import.Manage.Reload', 'Reload')}
            </Button>
          {/snippet}
        </Dialog>
      {/if}
      {#if removing}
        {@const entry = removing}
        <Dialog open size="sm" title={$t('Import.Manage.Confirm', 'Remove this context from Revit?')} closeLabel={$t('Common.Close', 'Close')} onclose={() => (removing = null)}>
          <p class="break-all font-mono">{entry.partition} · {elements(entry.count)}</p>
          <p>{$t('Import.Manage.Undo', 'You can undo this change in Revit with Ctrl+Z.')}</p>
          {#if entry.representation === 'linked-dxf'}<p>{$t('Import.Manage.Keep', 'The .dxf file stays on disk.')}</p>{/if}
          {#if entry.representation === 'linked-rvt'}<p>{$t('Import.Manage.KeepRvt', 'The .rvt file stays on disk.')}</p>{/if}
          {#snippet footer()}
            <Button data-cancel-remove onclick={() => (removing = null)}>{$t('Common.Cancel', 'Cancel')}</Button>
            <Button variant="danger" disabled={working} onclick={() => { void runManage(entry, 'remove'); removing = null }}>{$t('Import.Manage.Remove', 'Remove')}</Button>
          {/snippet}
        </Dialog>
      {/if}
    </div>
  {/if}
</dialog>

<style>
  .manage-drawer::backdrop {
    background: var(--scrim-flow);
  }
</style>
