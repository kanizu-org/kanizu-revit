<!--
  Manage PLATEAU context: a side drawer of ImportRoute.svelte that lists the context already in the
  open project, by source and layer, and can select one entry's elements in Revit. It reads only:
  nothing here downloads data, writes files or changes the model.

  Each opening reads the project snapshot for its document and revision, then the inventory, once.
  Every reply is checked against a ticket that close, a new inspection, a model change and unmount
  all advance, so a late reply never lands. A list read for an earlier revision or project is cleared.
-->
<script lang="ts">
  import { onDestroy, onMount, tick, untrack } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import { t } from '$lib/i18n'
  import { Banner, Button, Chip, Progress, type Tone } from '$lib/kit'
  import {
    addedThemeOfLayer,
    groupEntries,
    knownStatus,
    readInventory,
    readSelection,
    refusalOf,
    type AddedTheme,
    type ContextEntry,
    type ContextGroup,
    type ContextIdentity,
    type ContextInventory,
    type KnownStatus,
    type Refusal
  } from './inventory'

  interface Props {
    open: boolean
    fmt: (template: string, ...args: (string | number)[]) => string
  }

  let { open = $bindable(), fmt }: Props = $props()

  type View =
    | { kind: 'closed' }
    | { kind: 'loading' }
    | { kind: 'none' }
    /** The list was read for an earlier revision, or for the project that was active before. */
    | { kind: 'stale'; reason: 'revision' | 'project' }
    | { kind: 'error'; reason: 'unavailable' | 'unreadable' }
    | { kind: 'ready'; inventory: ContextInventory; groups: ContextGroup[]; title: string }

  let view = $state<View>({ kind: 'closed' })
  /** The one request that is out. Nothing else starts while it is. */
  let working = $state<'inspect' | 'select' | null>(null)
  let selecting = $state<string | null>(null)
  /** What Revit answered to the last Select in Revit. Only a confirmed, non-zero count is a success. */
  let outcome = $state<{ entryId: string; ok: boolean; message: string } | null>(null)

  // Advanced by close, a new inspection, a model change and unmount. A reply holding an older one is dropped.
  let ticket = 0
  // The project this opening last asked about (undefined until a snapshot or an event says), and the
  // revision its inventory was asked for.
  let subject: string | null | undefined
  let revision: number | null = null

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
  const sourceName = (group: ContextGroup) => group.contextId || $t('Import.Manage.Unknown.Source', 'Unknown source')
  // The added local themes carry the names the Select step gives their categories.
  const themeNames = $derived<Record<AddedTheme, string>>({
    Railway: $t('Import.Selection.Feature.Railway', 'Railways'),
    WaterBody: $t('Import.Selection.Feature.WaterBody', 'Water bodies'),
    Square: $t('Import.Selection.Feature.Square', 'Squares'),
    CityFurniture: $t('Import.Selection.Feature.CityFurniture', 'City furniture')
  })
  const layerName = (group: ContextGroup) => {
    const theme = addedThemeOfLayer(group.layer)
    return theme ? themeNames[theme] : group.layer || $t('Import.Manage.Unknown.Layer', 'Unknown layer')
  }

  onMount(() => {
    const offDocument = on('document.changed', (evt) => projectIs(evt?.documentId || null))
    const offProject = on('project.changed', (evt) => {
      // Before the snapshot answered there is no revision to compare; Revit refuses a stale request itself.
      if ((view.kind !== 'loading' && view.kind !== 'ready') || typeof subject !== 'string' || revision === null) return
      const documentId = evt?.documentId || null
      if (documentId !== subject) projectIs(documentId)
      else if (evt.revision > revision) invalidate({ kind: 'stale', reason: 'revision' })
    })
    return () => {
      offDocument()
      offProject()
    }
  })

  onDestroy(() => {
    ticket++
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
    subject = undefined
    void inspect()
    void tick().then(() => dialog?.querySelector<HTMLElement>('[data-manage-close]')?.focus())
  }

  function hide() {
    if (!dialog || !dialog.open) return
    forget({ kind: 'closed' })
    if (typeof dialog.close === 'function') dialog.close()
    else dialog.removeAttribute('open')
    // Back to the control that opened Manage, when it is still on the page.
    if (opener?.isConnected) opener.focus()
    opener = null
  }

  function close() {
    open = false
  }

  /** Drops what was read and whatever is still out. */
  function forget(next: View) {
    ticket++
    working = null
    selecting = null
    outcome = null
    revision = null
    view = next
  }

  /** The model moved on while Manage is open: the list is cleared and a fresh inspection is offered. */
  function invalidate(next: View) {
    forget(next)
    // The control that had focus may have left with the list.
    void tick().then(() => {
      if (open && dialog && !dialog.contains(document.activeElement)) dialog.querySelector<HTMLElement>('[data-manage-recheck]')?.focus()
    })
  }

  /** Revit announced which project is active. Another one, or none, clears the list. */
  function projectIs(documentId: string | null) {
    if (view.kind === 'closed' || (subject !== undefined && documentId === subject)) return
    subject = documentId
    invalidate(documentId ? { kind: 'stale', reason: 'project' } : { kind: 'none' })
  }

  function refused(refusal: Refusal | null): View {
    if (refusal === 'no-project') {
      subject = null
      return { kind: 'none' }
    }
    if (refusal === 'stale') return { kind: 'stale', reason: 'revision' }
    return { kind: 'error', reason: refusal === 'unavailable' ? 'unavailable' : 'unreadable' }
  }

  async function inspect() {
    if (working !== null || !open) return
    const mine = ++ticket
    working = 'inspect'
    outcome = null
    revision = null
    view = { kind: 'loading' }
    try {
      const snapshot = await request('project.getSnapshot', {})
      if (mine !== ticket) return
      if (snapshot?.state !== 'active' || !snapshot.documentId || typeof snapshot.revision !== 'number') {
        subject = null
        view = { kind: 'none' }
        return
      }
      const asked: ContextIdentity = { documentId: snapshot.documentId, revision: snapshot.revision }
      subject = asked.documentId
      revision = asked.revision
      const reply = await request<unknown>('plateau.context.inspect', asked)
      if (mine !== ticket) return
      const inventory = readInventory(reply, asked)
      if (inventory === 'stale') view = { kind: 'stale', reason: 'revision' }
      else if (!inventory) view = { kind: 'error', reason: 'unreadable' }
      else view = { kind: 'ready', inventory, groups: groupEntries(inventory.entries), title: snapshot.title ?? '' }
    } catch (err) {
      if (mine !== ticket) return
      view = refused(refusalOf(err))
    } finally {
      if (mine === ticket) working = null
    }
  }

  async function select(entry: ContextEntry) {
    if (working !== null || view.kind !== 'ready') return
    const mine = ticket
    const asked: ContextIdentity = { documentId: view.inventory.documentId, revision: view.inventory.revision }
    working = 'select'
    selecting = entry.entryId
    outcome = null
    try {
      const reply = await request<unknown>('plateau.context.select', { ...asked, entryId: entry.entryId })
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
        invalidate(refused(refusal))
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
        working = null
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
  class="manage-drawer fixed inset-y-0 left-auto right-0 m-0 h-full max-h-none w-[min(420px,100vw)] max-w-none overflow-hidden border-l border-border bg-card p-0 text-foreground shadow-[0_24px_64px_rgb(0_0_0/0.24)]"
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
          {$t('Import.Manage.Intro', 'The PLATEAU context already in the open project. Nothing here downloads data, writes files or changes the model.')}
        </p>
      </header>

      <div class="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto px-5 py-4">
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
                            <span class="font-mono text-caption tabular-nums text-muted-foreground">{elements(entry.count)}</span>
                          </span>
                        </div>
                        <Button
                          size="sm"
                          icon="crosshair"
                          aria-describedby="{rowId} manage-select-note-{uid}"
                          busy={selecting === entry.entryId}
                          disabled={working !== null}
                          onclick={() => select(entry)}
                        >
                          {$t('Import.Manage.Select', 'Select in Revit')}
                        </Button>
                      </div>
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
          disabled={working !== null}
          onclick={inspect}
        >
          {$t('Import.Manage.Recheck', 'Inspect again')}
        </Button>
        <Button data-manage-close onclick={close}>{$t('Common.Close', 'Close')}</Button>
      </footer>
    </div>
  {/if}
</dialog>

<style>
  .manage-drawer::backdrop {
    background: hsl(160 7% 8% / 0.42);
  }
</style>
