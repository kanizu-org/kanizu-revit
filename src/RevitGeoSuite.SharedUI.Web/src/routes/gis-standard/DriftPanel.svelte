<!--
  Review GDB edits: the values someone changed in the station's GDB for fields this model owns, as
  Kanizu recorded them in its drift file. Each value row gets one answer: accept the GDB's value
  into the Revit parameter, keep Revit's in the station's keep file, or leave it undecided. Every
  row starts undecided: keeping changes neither the drift file nor Revit's stamp, so a kept row is
  listed again and must not be on an answer nobody gave. The two answers are written by separate
  buttons, and Revit takes a write only for the review it stamped.
-->
<script lang="ts">
  import { onDestroy, onMount, tick, untrack, type Snippet } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import type { GisDriftInspectResponse, GisStandardApplyResponse } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Chip, Dialog, Segmented, Table } from '$lib/kit'
  import { ContinueBar, format } from '$lib/shell'
  import {
    canKeepRevit,
    carryChoices,
    driftSource,
    hasReviewStamp,
    initialChoices,
    modelMismatch,
    needsConfirm as confirmFirst,
    shapesInitiallyUnticked,
    initialShapeTypes,
    type RowChoice
  } from '$lib/gisStandard/driftReview'
  import AppliedBanner from './AppliedBanner.svelte'
  import ProblemList from './ProblemList.svelte'
  import ShapeEditList from './ShapeEditList.svelte'

  let { onfooter }: { onfooter?: (snippet: Snippet | null) => void } = $props()

  /** The code Revit refuses a write with when the review it was made in is gone or out of date. */
  const REVIEW_STALE = 'GIS_DRIFT_REVIEW_STALE'

  type Write = 'apply' | 'keep' | 'shapes'
  /**
   * How a read treats the choices on screen. `fresh` starts over. `verify` keeps them only if Revit
   * answers with the same stamp. `carry` follows a write and moves the choices of the rows it did
   * not send.
   */
  type Read = { kind: 'fresh' } | { kind: 'verify' } | { kind: 'carry'; sent: Set<number>; expected?: string | null }

  let drift = $state<GisDriftInspectResponse | null>(null)
  let working = $state<'read' | Write | null>(null)
  let error = $state<string | null>(null)
  /** One answer per value row. Only `choose` moves a row off undecided, so every answer is the user's. */
  let choices = $state<RowChoice[]>([])
  let shapesUnticked = $state<Set<string>>(new Set())
  let applied = $state<{ log: string[]; skipped: string[]; kind: Write } | null>(null)
  let confirmOpen = $state(false)
  let confirmShapes = $state(false)
  let confirmKeep = $state(false)
  let keepConfirmEl = $state<HTMLDivElement | null>(null)
  /** Why the review on screen can no longer be written from, and Revit's words for it when it refused. */
  let stale = $state<{ reason: 'refused' | 'unverified'; message: string } | null>(null)
  /** The review was replaced by a different one without the user asking, so their choices are gone. */
  let replaced = $state(false)
  /** The project reported a change: the review must be checked against Revit once nothing else runs. */
  let verifyPending = $state(false)
  // Counts the projects this panel has shown. A reply that started under an earlier one is dropped.
  let context = 0

  const rowsWith = (choice: RowChoice) => (drift?.changes ?? []).filter((_, index) => choices[index] === choice)
  const acceptRows = $derived(rowsWith('accept'))
  const keepRows = $derived(rowsWith('keep'))
  const undecidedCount = $derived((drift?.changes.length ?? 0) - acceptRows.length - keepRows.length)
  const keepConflicts = $derived(keepRows.filter((change) => change.conflict).length)
  const appliedCount = $derived(applied ? applied.log.filter((line) => !line.startsWith(' ')).length : 0)
  const tickedShapes = $derived((drift?.shapes ?? []).filter((shape) => !shapesUnticked.has(shape.uniqueId)))
  // A hand-drawn unit's floor type: the one its GDB category names, until the user picks another.
  let shapeTypes = $state<Record<string, string>>({})
  const untypedShapes = $derived(tickedShapes.filter((shape) => shape.kind === 'create' && !shapeTypes[shape.uniqueId]).length)
  const mismatch = $derived(drift ? modelMismatch(drift) : null)
  const otherModel = $derived(mismatch !== null)
  const needsConfirm = $derived(!!drift && confirmFirst(drift))
  const keepAllowed = $derived(!!drift && canKeepRevit(drift))
  const source = $derived(drift ? driftSource(drift) : null)
  /** Whether anything may be written: Revit stamped this review and has not refused it since. */
  const reviewable = $derived(!!drift && drift.source !== 'none' && !stale)
  /** The file a re-read looks at: the hand-picked one again, else the station's own. */
  const rereadPath = $derived(drift?.source === 'picked' ? drift.path : '')

  onMount(() => {
    void inspect({ path: '', pick: false })
    const offDocument = on('document.changed', startOver)
    const offProject = on('project.changed', () => (verifyPending = true))
    return () => {
      offDocument()
      offProject()
    }
  })

  // An edit in the project ends the review unless Revit still stamps it the same.
  $effect(() => {
    if (!verifyPending || working !== null) return
    untrack(() => {
      verifyPending = false
      if (drift && !stale) void inspect({ path: rereadPath, pick: false }, { kind: 'verify' })
    })
  })

  $effect(() => {
    if (confirmKeep && keepConfirmEl) void tick().then(() => keepConfirmEl?.focus())
  })

  function closeConfirmations() {
    confirmOpen = false
    confirmKeep = false
  }

  /** Another project is active: nothing read, chosen, confirmed or picked for the last one applies. */
  function startOver() {
    context += 1
    working = null
    closeConfirmations()
    drift = null
    choices = []
    applied = null
    error = null
    stale = null
    replaced = false
    verifyPending = false
    void inspect({ path: '', pick: false })
  }

  async function inspect(payload: { path: string; pick: boolean }, read: Read = { kind: 'fresh' }) {
    const mine = context
    working = 'read'
    // A check that finds the review unchanged leaves an open confirmation: it still shows what it asks.
    if (read.kind !== 'verify') closeConfirmations()
    if (read.kind === 'fresh') error = null
    try {
      const response = await request('gisDrift.inspect', payload)
      if (mine !== context) return
      if (response.cancelled) {
        // A cancelled picker leaves the review as it was. A cancelled re-read leaves no review to trust.
        if (read.kind !== 'fresh') {
          closeConfirmations()
          stale = { reason: 'unverified', message: '' }
        }
        return
      }
      const before = drift
      if (read.kind === 'verify' && before && hasReviewStamp(response) && response.reviewStamp === before.reviewStamp) return
      closeConfirmations()
      // Only the host knows the revision after its own transactions. Rewriting
      // a file can change the source rows behind an identical display value.
      const canCarry = read.kind === 'carry' && !!read.expected && response.reviewStamp === read.expected
      replaced = (read.kind === 'verify' || (read.kind === 'carry' && !canCarry)) &&
        !!before && before.changes.length + before.shapes.length > 0
      choices = canCarry && before ? carryChoices(before, choices, read.sent, response) : initialChoices(response)
      drift = response
      shapesUnticked = shapesInitiallyUnticked(response)
      shapeTypes = initialShapeTypes(response.shapes, response.shapeFloorTypes)
      stale = response.source === 'none' || hasReviewStamp(response) ? null : { reason: 'unverified', message: '' }
    } catch (err: any) {
      if (mine !== context) return
      error = err.message || $t('GisStandard.Error.Read', 'Could not read the model.')
      closeConfirmations()
      // The review on screen was not confirmed, so it is not written from.
      if (drift && drift.source !== 'none') stale = { reason: 'unverified', message: '' }
    } finally {
      if (mine === context) working = null
    }
  }

  const indexesWith = (choice: RowChoice) => new Set(choices.flatMap((value, index) => (value === choice ? [index] : [])))

  /**
   * Sends one write for the review on screen and reads the file again after it. A second call while
   * one runs, or for a review that may not be written, sends nothing.
   */
  async function write(kind: Write, send: (path: string, reviewStamp: string) => Promise<GisStandardApplyResponse>, sent: Set<number>, failed: string) {
    if (!drift || !reviewable || working !== null) return
    const mine = context
    const path = drift.path
    const reviewStamp = drift.reviewStamp ?? ''
    closeConfirmations()
    working = kind
    error = null
    let expected: string | null | undefined
    let outcome: 'written' | 'failed' | 'refused' = 'failed'
    try {
      const response = await send(path, reviewStamp)
      if (mine !== context) return
      applied = { ...response, kind }
      expected = response.expectedReviewStamp
      outcome = 'written'
    } catch (err: any) {
      if (mine !== context) return
      if (err?.code === REVIEW_STALE) {
        stale = { reason: 'refused', message: err.message || '' }
        outcome = 'refused'
      } else {
        error = err.message || failed
      }
    } finally {
      if (mine === context) working = null
    }
    if (outcome === 'written') await inspect({ path, pick: false }, { kind: 'carry', sent, expected })
    // A failed keep wrote nothing and leaves the review as it is; Revit may have changed under a failed apply.
    else if (outcome === 'failed' && kind !== 'keep') await inspect({ path, pick: false }, { kind: 'verify' })
  }

  function start() {
    if (!reviewable || working !== null || acceptRows.length === 0) return
    confirmKeep = false
    confirmShapes = false
    if (needsConfirm) confirmOpen = true
    else void apply()
  }

  function startShapes() {
    if (!reviewable || working !== null || tickedShapes.length === 0 || untypedShapes > 0) return
    confirmKeep = false
    confirmShapes = true
    if (needsConfirm) confirmOpen = true
    else void applyShapes()
  }

  function startKeep() {
    if (!reviewable || working !== null || !keepAllowed || keepRows.length === 0) return
    confirmKeep = true
  }

  function applyShapes() {
    const uniqueIds = tickedShapes.map((shape) => shape.uniqueId)
    const types = tickedShapes.filter((shape) => shape.kind === 'create').map((shape) => ({ uniqueId: shape.uniqueId, typeName: shapeTypes[shape.uniqueId] ?? '' }))
    return write(
      'shapes',
      (path, reviewStamp) => request('gisDrift.applyShapes', { path, uniqueIds, types, reviewStamp }),
      new Set(),
      $t('GisStandard.Error.Apply', 'Revit did not apply the change. The model is unchanged.')
    )
  }

  function apply() {
    const changes = acceptRows
    if (changes.length === 0) return
    return write(
      'apply',
      (path, reviewStamp) => request('gisDrift.apply', { path, changes, reviewStamp }),
      indexesWith('accept'),
      $t('GisStandard.Error.Apply', 'Revit did not apply the change. The model is unchanged.')
    )
  }

  function keep() {
    const changes = keepRows
    if (!keepAllowed || changes.length === 0) return
    return write(
      'keep',
      (path, reviewStamp) => request('gisDrift.keep', { path, changes, reviewStamp }),
      indexesWith('keep'),
      $t('GisStandard.Drift.KeepError', 'Could not record the answer in the station keep file.')
    )
  }

  function choose(index: number, choice: RowChoice) {
    // A confirmation answers the choices it showed.
    closeConfirmations()
    choices = choices.map((value, at) => (at === index ? choice : value))
  }

  const choiceOptions = $derived([
    { value: 'accept' as RowChoice, label: $t('GisStandard.Drift.Choice.Accept', 'Accept GDB') },
    ...(keepAllowed ? [{ value: 'keep' as RowChoice, label: $t('GisStandard.Drift.Choice.Keep', "Keep Revit's") }] : []),
    { value: 'undecided' as RowChoice, label: $t('GisStandard.Drift.Choice.Undecided', 'Undecided') }
  ].map((option) => ({ ...option, disabled: working !== null })))

  const applyLabel = $derived(
    mismatch === 'no-model-id'
      ? format($t('GisStandard.Drift.ApplyUnmatched', 'Accept {0} unmatched value change(s)'), acceptRows.length)
      : mismatch === 'other-model'
        ? format($t('GisStandard.Drift.ApplyOther', 'Accept {0} value change(s) from another model'), acceptRows.length)
        : format($t('GisStandard.Drift.Apply', 'Accept {0} value change(s)'), acceptRows.length)
  )
  const empty = (value: string) => (value.length ? value : $t('GisStandard.Empty', '(empty)'))
  const none = $derived($t('GisStandard.Drift.NoModel', '(none)'))
  const hasActions = $derived(reviewable && !!drift && (drift.changes.length > 0 || drift.shapes.length > 0))
  /** The answers on screen, counted per action. Keep is counted only where it is offered. */
  const decisions = $derived(
    keepAllowed
      ? format($t('GisStandard.Drift.Summary.Decisions', '{0} accept · {1} keep · {2} undecided'), acceptRows.length, keepRows.length, undecidedCount)
      : format($t('GisStandard.Drift.Summary.DecisionsNoKeep', '{0} accept · {1} undecided'), acceptRows.length, undecidedCount)
  )
  const pending = $derived(
    hasActions && drift && drift.changes.length > 0 ? format($t('GisStandard.Drift.Pending', 'Still pending: {0}'), decisions) : undefined
  )
  const footerSummary = $derived.by(() => {
    if (!drift) return ''
    const parts = [
      source?.station ?? '',
      drift.changes.length > 0 ? decisions : '',
      drift.shapes.length > 0 ? format($t('GisStandard.Drift.Summary.Shapes', '{0} shape edit(s) selected'), tickedShapes.length) : ''
    ]
    return parts.filter(Boolean).join(' · ')
  })

  $effect(() => {
    onfooter?.(hasActions ? footerBar : null)
  })
  onDestroy(() => onfooter?.(null))
</script>

{#snippet footerBar()}
  {#if hasActions && drift}
    <ContinueBar context={footerSummary}>
      {#if drift.shapes.length > 0}
        <Button
          variant="primary"
          icon="square-pen"
          onclick={startShapes}
          disabled={!reviewable || working !== null || tickedShapes.length === 0 || untypedShapes > 0}
          busy={working === 'shapes'}
          title={untypedShapes > 0 ? $t('GisStandard.Shapes.NeedsType', 'Pick a floor type for each ticked hand-drawn unit first.') : undefined}
        >
          {format($t('GisStandard.Shapes.Apply', 'Apply {0} shape edit(s)'), tickedShapes.length)}
        </Button>
      {/if}
      {#if drift.changes.length > 0}
        {#if keepAllowed}
          <Button icon="pin" onclick={startKeep} disabled={!reviewable || working !== null || keepRows.length === 0 || confirmKeep} busy={working === 'keep'}>
            {format($t('GisStandard.Drift.Keep', "Keep Revit's ({0})"), keepRows.length)}
          </Button>
        {/if}
        <Button variant="primary" icon="check" onclick={start} disabled={!reviewable || working !== null || acceptRows.length === 0} busy={working === 'apply'}>
          {applyLabel}
        </Button>
      {/if}
    </ContinueBar>
  {/if}
{/snippet}

<div class="flex flex-col gap-3">
  {#if error}<Banner tone="danger" onclose={() => (error = null)}>{error}</Banner>{/if}
  {#if applied}
    <AppliedBanner
      title={applied.kind === 'shapes'
        ? format($t('GisStandard.Shapes.Done', '{0} shape edit(s) applied, each one undo step. Export again so Kanizu sees them.'), appliedCount)
        : applied.kind === 'keep'
          ? appliedCount === 0
            ? $t('GisStandard.Drift.KeepNoneTitle', 'No Revit values were kept.')
            : format($t('GisStandard.Drift.Kept', '{0} Revit value(s) kept. Kanizu will take them into the GDB at its next apply.'), appliedCount)
          : format($t('GisStandard.Drift.Done', '{0} GDB value(s) accepted. Export again so Kanizu sees them.'), appliedCount)}
      log={applied.log}
      skipped={applied.skipped}
      {pending}
      undoHint={applied.kind === 'shapes'
        ? $t('GisStandard.Shapes.UndoHint', 'Each edit is its own undo step in Revit.')
        : applied.kind === 'keep'
          ? appliedCount === 0
            ? $t('GisStandard.Drift.KeepNoneHint', 'No keep file was written. Nothing changed in Revit or the station folder.')
            : $t('GisStandard.Drift.KeepHint', 'Nothing changed in Revit. The answer is saved beside the station drift file, and the row stays listed here until Kanizu applies it.')
          : undefined}
      skippedTitle={applied.kind === 'shapes'
        ? format($t('GisStandard.Shapes.Skipped', '{0} ticked shape edit(s) were not applied:'), applied.skipped.length)
        : applied.kind === 'keep'
          ? format($t('GisStandard.Drift.KeepRowsSkipped', "{0} row(s) set to Keep Revit's were not recorded:"), applied.skipped.length)
          : format($t('GisStandard.Drift.AcceptSkipped', '{0} row(s) set to Accept GDB were not written:'), applied.skipped.length)}
      onclose={() => (applied = null)}
    />
  {/if}
  {#if replaced}
    <div data-testid="drift-replaced">
      <Banner tone="info" onclose={() => (replaced = false)}>
        {$t('GisStandard.Drift.Replaced', 'The project or the drift file changed, so this is a new review. Earlier choices were cleared.')}
      </Banner>
    </div>
  {/if}

  <Card
    title={$t('GisStandard.Drift.Title', 'Review GDB edits')}
    description={$t('GisStandard.Drift.Description', "Values someone changed in the station's GDB for fields this model owns. Accepting one writes the GDB's value into the Revit parameter, so the next export keeps it.")}
  >
    {#if !drift}
      <p class="text-small text-muted-foreground">{working === 'read' ? $t('GisStandard.Reading', 'Reading the model…') : ''}</p>
    {:else if drift.source === 'none'}
      <p class="text-small text-muted-foreground" data-testid="drift-none">
        {drift.expectedPath
          ? format($t('GisStandard.Drift.NoFile', 'Kanizu has not recorded GDB edits for this model yet ({0}).'), drift.expectedPath)
          : $t('GisStandard.Drift.NoStation', 'This model has no station folder yet. Export it to a station once, or pick a drift file.')}
      </p>
    {:else}
      <p class="text-small text-muted-foreground" title={drift.path} data-testid="drift-source">
        {source?.applied
          ? format($t('GisStandard.Drift.FromStation', 'GDB edits from {0}, checked against the export of {1}.'), source.station, source.applied.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }))
          : format($t('GisStandard.Drift.FromStationOnly', 'GDB edits from {0}.'), source?.station ?? '')}
      </p>
      {#if needsConfirm}
        <Banner
          tone="warning"
          title={mismatch === 'no-model-id'
            ? $t('GisStandard.Drift.NoModelId', 'This model has no id yet, so the drift file cannot be matched to it')
            : mismatch === 'other-model'
              ? $t('GisStandard.Drift.OtherModel', 'This drift file is for another model')
              : $t('GisStandard.Drift.Picked', 'This drift file was picked by hand')}
        >
          {format($t('GisStandard.Drift.Models', 'File: {0} · Open model: {1} ({2})'), drift.fileModel || none, drift.modelKey || none, drift.documentTitle)}
          {#if mismatch === 'no-model-id'}
            <p class="mt-1">{$t('GisStandard.Drift.NoModelIdHint', 'A model gets its id the first time it is exported to a station. Until then nothing tells which model a drift file belongs to.')}</p>
          {/if}
          {#if otherModel}
            <p class="mt-1">{$t('GisStandard.Drift.OtherModelUndecided', 'Rows match elements by their Revit unique id, which a copied model shares with its source. Accept only values you know belong to this model.')}</p>
          {/if}
        </Banner>
      {/if}
      {#if stale}
        <div class="mt-2" data-testid="drift-stale">
          <Banner
            tone="warning"
            title={stale.reason === 'refused'
              ? $t('GisStandard.Drift.Stale.Title', 'This review is out of date')
              : $t('GisStandard.Drift.Unverified.Title', 'This review cannot be used')}
          >
            {stale.reason === 'refused'
              ? stale.message || $t('GisStandard.Drift.Stale.Body', 'The project or the drift file changed after this review, so nothing was written. Review again to continue.')
              : $t('GisStandard.Drift.Unverified.Body', 'Revit could not confirm the current drift file, so nothing can be written from this page. Review again.')}
            {#snippet actions()}
              <Button variant="primary" icon="refresh-cw" onclick={() => inspect({ path: rereadPath, pick: false })} disabled={working !== null} busy={working === 'read'}>
                {$t('GisStandard.Drift.ReviewAgain', 'Review again')}
              </Button>
            {/snippet}
          </Banner>
        </div>
      {:else}
        {#if drift.changes.length === 0 && drift.shapes.length === 0}
          <p class="mt-2 text-small text-muted-foreground">{$t('GisStandard.Drift.Nothing', 'The model already has every GDB edit it can take.')}</p>
        {:else if drift.changes.length > 0}
          <p class="mt-2 text-small text-muted-foreground" data-testid="drift-choice-help">
            {keepAllowed
              ? $t('GisStandard.Drift.Choice.Help', "Every row starts undecided, and nothing is written for an undecided row. Accept GDB writes the GDB value into Revit. Keep Revit's records Revit's value in the station keep file; a kept row stays listed until Kanizu applies it. Each answer has its own button below.")
              : $t('GisStandard.Drift.Choice.HelpNoKeep', "Every row starts undecided, and nothing is written for an undecided row. Accept GDB writes the GDB value into Revit. Keep Revit's needs this model's own station drift file, so it is not offered here.")}
          </p>
          <Table class="mt-2" maxHeight="45vh">
            <thead>
              <tr>
                <th>{$t('GisStandard.Drift.Feature', 'Feature')}</th>
                <th>{$t('GisStandard.Parameter', 'Parameter')}</th>
                <th>{$t('GisStandard.Drift.Revit', 'In Revit now')}</th>
                <th>{$t('GisStandard.Drift.GdbValue', 'In the GDB')}</th>
                <th>{$t('GisStandard.Drift.Decision', 'Decision')}</th>
              </tr>
            </thead>
            <tbody>
              {#each drift.changes as change, index (index)}
                {@const choice = choices[index] ?? 'undecided'}
                <tr data-testid="drift-row" data-choice={choice}>
                  <td class="max-w-0"><div class="truncate" title={change.label}>{change.feature} <span class="text-muted-foreground">{change.layer} {change.field}</span></div></td>
                  <td>
                    <span class="font-mono">{change.parameter}</span>
                    {#if change.binding === 'type'}
                      <Chip tone="info" title={$t('GisStandard.Drift.TypeHint', 'A type parameter: every element of the type changes.')}>{$t('GisStandard.Drift.Type', 'type')}</Chip>
                    {/if}
                    {#if change.conflict}
                      <Chip tone="warning" title={$t('GisStandard.Drift.ConflictUndecided', 'Revit changed this field too since the last apply. Accept GDB overwrites that Revit edit.')}>{$t('GisStandard.Drift.Conflict', 'conflict')}</Chip>
                    {/if}
                  </td>
                  <!-- The value that stands after the row's answer reads stronger; the choice itself says which. -->
                  <td class="max-w-0"><div class="truncate {choice === 'accept' ? 'text-muted-foreground' : choice === 'keep' ? 'font-medium' : ''}" title={change.oldValue}>{empty(change.oldValue)}</div></td>
                  <td class="max-w-0"><div class="truncate {choice === 'keep' ? 'text-muted-foreground' : choice === 'accept' ? 'font-medium' : ''}" title={change.newValue}>{empty(change.newValue)}</div></td>
                  <td class="w-px whitespace-nowrap">
                    <Segmented
                      size="sm"
                      label={format($t('GisStandard.Drift.DecisionFor', 'Decision for {0}'), change.label)}
                      value={choice}
                      options={choiceOptions}
                      onchange={(value) => choose(index, value)}
                    />
                  </td>
                </tr>
              {/each}
            </tbody>
          </Table>
        {/if}
        {#if drift.shapes.length > 0}
          <!-- A new read starts a new list, so a preview from the old one is cleared and no button says "Hide". -->
          {#key drift}
            <ShapeEditList
              shapes={drift.shapes}
              path={drift.path}
              floorTypes={drift.shapeFloorTypes}
              bind:unticked={shapesUnticked}
              bind:types={shapeTypes}
              disabled={working !== null}
              onerror={(message) => (error = message)}
            />
          {/key}
        {/if}
        <ProblemList problems={drift.problems} />
        {#if confirmKeep && keepAllowed && keepRows.length > 0}
          <div class="mt-3 rounded-card" data-testid="drift-keep-confirm" tabindex="-1" bind:this={keepConfirmEl}>
            <Banner
              tone="warning"
              title={format($t('GisStandard.Drift.KeepRowsConfirmTitle', "Keep Revit's value for {0} row(s)?"), keepRows.length)}
            >
              <p>{format($t('GisStandard.Drift.KeepConfirmBody', "{0} uncontested GDB edit(s) and {1} conflict(s) will be recorded in the station keep file. Kanizu will overwrite those GDB values with Revit's values at its next apply."), keepRows.length - keepConflicts, keepConflicts)}</p>
              <div class="mt-2 flex gap-2">
                <Button onclick={() => (confirmKeep = false)} disabled={working !== null}>{$t('Common.Cancel', 'Cancel')}</Button>
                <Button variant="primary" icon="pin" onclick={keep} disabled={working !== null} busy={working === 'keep'}>
                  {$t('GisStandard.Drift.KeepConfirmAction', 'Confirm keep')}
                </Button>
              </div>
            </Banner>
          </div>
        {/if}
      {/if}
    {/if}
    {#snippet actions()}
      <Button icon="refresh-cw" onclick={() => inspect({ path: rereadPath, pick: false })} disabled={working !== null} busy={working === 'read'}>
        {$t('GisStandard.Refresh', 'Check again')}
      </Button>
      <Button icon="folder-open" onclick={() => inspect({ path: '', pick: true })} disabled={working !== null}>{$t('GisStandard.Drift.Pick', 'Pick a drift file…')}</Button>
    {/snippet}
  </Card>
  {#if !onfooter}
    {@render footerBar()}
  {/if}
</div>

<Dialog
  bind:open={confirmOpen}
  size="sm"
  title={$t('GisStandard.Drift.ConfirmTitle', 'Accept GDB edits from this file?')}
  closeLabel={$t('Common.Close', 'Close')}
>
  {#if drift}
    <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-small" data-testid="drift-confirm">
      <dt class="text-muted-foreground">{$t('GisStandard.Drift.FileModel', 'Drift file for')}</dt>
      <dd class="font-mono">{drift.fileModel || none}</dd>
      <dt class="text-muted-foreground">{$t('GisStandard.Drift.OpenModel', 'Open model')}</dt>
      <dd><span class="font-mono">{drift.modelKey || none}</span> ({drift.documentTitle})</dd>
    </dl>
  {/if}
  {#snippet footer()}
    <Button onclick={() => (confirmOpen = false)}>{$t('Common.Cancel', 'Cancel')}</Button>
    {#if confirmShapes}
      <Button variant="primary" icon="square-pen" onclick={applyShapes} disabled={working !== null}>{format($t('GisStandard.Shapes.Apply', 'Apply {0} shape edit(s)'), tickedShapes.length)}</Button>
    {:else}
      <Button variant="primary" icon="check" onclick={apply} disabled={working !== null}>{applyLabel}</Button>
    {/if}
  {/snippet}
</Dialog>
