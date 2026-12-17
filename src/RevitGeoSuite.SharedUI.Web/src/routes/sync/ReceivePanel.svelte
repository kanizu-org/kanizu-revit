<!--
  Receive from Kanizu: reads a kanizu-bootstrap.json bundle against the open project, shows the
  plan (destination, what the project holds beside what the bundle brings, every action), and
  applies it only on Apply, and only while that review still describes the project and the
  choices on screen. A change Revit refuses without authorization is offered as a named tick box,
  one at a time, with Revit's own reason. Nothing here sends to Kanizu.
-->
<script lang="ts">
  import { onDestroy, untrack, type Snippet } from 'svelte'
  import { get } from 'svelte/store'
  import { request } from '$lib/bridge/rpc'
  import type { BootstrapSyncRunResponse } from '$lib/bridge/contracts.generated'
  import { currentLanguage, t } from '$lib/i18n'
  import { Banner, Button, Card, Checkbox, Progress, type Tone } from '$lib/kit'
  import { ContinueBar, format } from '$lib/shell'
  import { notifyProjectContextChanged } from '$lib/projectContext'
  import { applyBootstrapSync, isPreviewCurrent, isReviewCurrent, reviewBootstrapSync, sameOptions, type BootstrapReview } from '$lib/project/bootstrapSync'
  import { ALL_PARTS, GATES, PARTS, gateFromRefusal, gatesInScope, receiveOptions, withGate, type Gate, type GateScope, type ReceiveParts } from '$lib/project/receive'
  import { projectSnapshot, type ProjectSnapshot } from '$lib/project/snapshot'
  import { takeBundleManifest } from '$lib/project/bundleSyncJob'
  import ReceiveReview from './ReceiveReview.svelte'
  import ReceiveResult from './ReceiveResult.svelte'

  let { onfooter, onbusy }: { onfooter?: (snippet: Snippet | null) => void; onbusy?: (busy: boolean) => void } = $props()

  type Notice = { tone: Tone; title: string; text: string }

  let manifestPath = $state(takeBundleManifest())
  let parts = $state<ReceiveParts>({ ...ALL_PARTS })
  /** The authorizations Revit asked for, as stored. Read `gates`, which holds them only while they are in scope. */
  let askedGates = $state<Gate[]>([])
  /** The bundle and project state `askedGates` were asked and given for. */
  let gateScope = $state<GateScope | null>(null)
  let phase = $state<'idle' | 'picking' | 'reviewing' | 'applying'>('idle')
  let review = $state<BootstrapReview | null>(null)
  /** The project as it was when `review` was made: the "existing" side of the comparison. */
  let reviewedProject = $state<ProjectSnapshot | null>(null)
  let reviewedGates = $state<Gate[]>([])
  let allowPlannedDeletions = $state(false)
  let deletionConsentScope = $state<GateScope | null>(null)
  let reviewedPlannedDeletions = $state(false)
  let result = $state<{ value: BootstrapSyncRunResponse; authorized: Gate[]; deletions: boolean } | null>(null)
  let notice = $state<Notice | null>(null)
  /** Only the newest review or apply started here may write to the page. */
  let run = 0
  let shownDocument: string | null = get(projectSnapshot).documentId ?? null
  let shownRevision = get(projectSnapshot).revision

  const scope = $derived<GateScope | null>(
    manifestPath && $projectSnapshot.documentId ? { manifestPath, documentId: $projectSnapshot.documentId, revision: $projectSnapshot.revision } : null
  )
  const gates = $derived(gatesInScope(askedGates, gateScope, scope))
  const options = $derived(receiveOptions(manifestPath, parts, gates, allowPlannedDeletions))
  const title = $derived($projectSnapshot.title ?? '')
  // Current means: the newest review, of the document and revision on screen, with these choices.
  const previewCurrent = $derived.by(() => {
    void $projectSnapshot
    return !!review && phase === 'idle' && isPreviewCurrent(review) && sameOptions(review.options, options)
  })
  const canApply = $derived(previewCurrent && isReviewCurrent(review) && Boolean(review?.planId) && !review?.plan.requiresPlannedDeletionsToApply)
  const stationName = $derived(
    review ? ($currentLanguage === 'japanese' && review.plan.stationNameJa) || review.plan.stationName || review.plan.stationId : ''
  )
  const context = $derived(
    result
      ? format($t('Sync.Receive.Context.Done', 'Received into {0}'), result.value.documentTitle)
      : previewCurrent
        ? format($t('Sync.Receive.Context.Reviewed', 'Reviewed: {0} into {1}'), stationName, title)
        : manifestPath
          ? $t('Sync.Receive.Context.Review', 'Nothing is applied until you review it')
          : $t('Sync.Receive.Context.Choose', 'Choose a Kanizu bundle to receive')
  )

  function clearDeletionConsent() {
    allowPlannedDeletions = false
    deletionConsentScope = null
    reviewedPlannedDeletions = false
  }

  /** Drops every authorization asked for or given, with the record of those a review was made with. True if there were any. */
  function dropGates(): boolean {
    const had = askedGates.length > 0 || reviewedGates.length > 0 || allowPlannedDeletions
    clearDeletionConsent()
    askedGates = []
    gateScope = null
    reviewedGates = []
    return had
  }

  const droppedNotice = (): Notice => ({
    tone: 'warning',
    title: $t('Sync.Receive.Dropped.Title', 'Your authorizations were dropped'),
    text: $t('Sync.Receive.Dropped', 'They were asked for or given for the project and the bundle as they were. Review again: Revit asks again for any it still needs.')
  })

  /** The words of a refusal or failure, saying too that the authorizations went with the plan. */
  const withDropped = (text: string, had: boolean) =>
    had ? `${text} ${$t('Sync.Receive.DroppedToo', 'The authorizations asked for or given before were dropped as well. Review again: Revit asks again for any it still needs.')}` : text

  // A review, its authorizations and an outcome belong to one open document. When another becomes
  // active, or the project goes away, drop them at once; a switch away and back counts too.
  // An authorization belongs to one revision of it as well: Revit's reason for asking described
  // that state, so a change to the project withdraws the answer.
  $effect(() => {
    const documentId = $projectSnapshot.documentId ?? null
    const revision = $projectSnapshot.revision
    untrack(() => {
      if (documentId !== shownDocument) {
        const had = shownDocument !== null && (review !== null || result !== null || askedGates.length > 0 || phase !== 'idle')
        shownDocument = documentId
        shownRevision = revision
        review = null
        result = null
        dropGates()
        if (had) {
          notice = {
            tone: 'warning',
            title: $t('Sync.Receive.Switched.Title', 'A different project is active now'),
            text: $t('Sync.Receive.Switched', 'The earlier review and its authorizations were dropped. Review the bundle again for this project.')
          }
        }
        return
      }
      if (revision === shownRevision) return
      shownRevision = revision
      // An apply moves the revision itself, and settles its authorizations when it ends.
      if (phase === 'applying') return
      if (dropGates()) notice = droppedNotice()
    })
  })

  $effect(() => {
    onbusy?.(phase !== 'idle')
  })
  $effect(() => {
    onfooter?.(footerBar)
  })
  onDestroy(() => {
    onfooter?.(null)
    onbusy?.(false)
  })

  async function pick() {
    if (phase !== 'idle') return
    phase = 'picking'
    try {
      const response = await request('dialog.openFile', {
        title: $t('Sync.Receive.Pick', 'Choose the Kanizu bundle (kanizu-bootstrap.json)'),
        filter: 'json',
        multiSelect: false
      })
      if (response?.error) {
        notice = { tone: 'danger', title: $t('Sync.Receive.PickFailed', 'The file could not be chosen'), text: response.error }
        return
      }
      const picked = response?.path || response?.paths?.[0]
      if (!picked) return
      // A review and its authorizations were given for one bundle as it was. Choosing a bundle
      // starts with none, the same path included: the file there may have been written again.
      manifestPath = picked
      review = null
      result = null
      notice = dropGates() ? droppedNotice() : null
    } catch (err: any) {
      notice = { tone: 'danger', title: $t('Sync.Receive.PickFailed', 'The file could not be chosen'), text: err?.message ?? String(err) }
    } finally {
      phase = 'idle'
    }
  }

  function togglePlannedDeletions(next: boolean) {
    if (phase !== 'idle' || allowPlannedDeletions === next) return
    if (next) {
      deletionConsentScope = review ? { manifestPath, documentId: review.documentId, revision: review.revision } : scope
      if (!deletionConsentScope) return
    } else clearDeletionConsent()
    allowPlannedDeletions = next
    void startReview(next)
  }

  async function startReview(explicitAllowDeletions?: boolean) {
    if (!manifestPath || phase !== 'idle') return
    const nextAllowDeletions = typeof explicitAllowDeletions === 'boolean' ? explicitAllowDeletions : allowPlannedDeletions
    const mine = ++run
    const asked = receiveOptions(manifestPath, parts, gates, nextAllowDeletions)
    const granted = gates.filter((gate) => gate.granted)
    const hadGates = gates.length > 0 || nextAllowDeletions
    if (nextAllowDeletions && (!deletionConsentScope || deletionConsentScope.manifestPath !== manifestPath ||
        (gateScope && (gateScope.documentId !== deletionConsentScope.documentId || gateScope.revision !== deletionConsentScope.revision)))) {
      dropGates()
      review = null
      notice = droppedNotice()
      return
    }
    const held = granted.length && gateScope ? gateScope : nextAllowDeletions ? deletionConsentScope : null
    const chosenFor = held ? { documentId: held.documentId, revision: held.revision } : undefined
    phase = 'reviewing'
    review = null
    result = null
    notice = null
    const outcome = await reviewBootstrapSync(asked, chosenFor)
    if (mine !== run) return
    phase = 'idle'
    if (outcome.kind !== 'ok') clearDeletionConsent()
    if (outcome.kind === 'ok') {
      if (asked.allowPlannedDeletions && (outcome.value.plan.eligibleDeleteCount ?? 0) === 0) {
        clearDeletionConsent()
        void startReview(false)
        return
      }
      reviewedPlannedDeletions = !!asked.allowPlannedDeletions && outcome.value.plan.plannedDeleteCount > 0
      review = outcome.value
      reviewedProject = get(projectSnapshot)
      reviewedGates = granted
    } else if (outcome.kind === 'refused') {
      dropGates()
      notice = hadGates ? droppedNotice() : { tone: 'warning', title: $t('Sync.Receive.NotReviewed', 'Not reviewed'), text: outcome.message }
    } else if (outcome.kind === 'failed') {
      const flag = gateFromRefusal(outcome.message)
      if (flag) {
        askedGates = withGate(gates, flag, outcome.message)
        gateScope = scope
      } else notice = { tone: 'danger', title: $t('Sync.Receive.ReviewFailed', 'Revit refused this bundle. Nothing was changed.'), text: outcome.message }
    } else {
      notice ??= {
        tone: 'warning',
        title: $t('Sync.Receive.NotReviewed', 'Not reviewed'),
        text: $t('Sync.Receive.Superseded', 'The project changed while Revit was reading the bundle. Review it again.')
      }
    }
  }

  async function apply() {
    if (!review || !canApply) return
    const reviewed = review
    const deletions = reviewedPlannedDeletions
    const authorized = reviewedGates
    const hadGates = gates.length > 0 || authorized.length > 0 || deletions
    const mine = ++run
    phase = 'applying'
    notice = null
    const outcome = await applyBootstrapSync(reviewed, options)
    if (mine !== run) return
    phase = 'idle'
    // A plan is used once, whatever came of it, and so are the authorizations it was made with:
    // a refusal says the project or the bundle is no longer what they were given for.
    review = null
    dropGates()
    if (outcome.kind === 'ok') {
      result = { value: outcome.value, authorized, deletions }
      notifyProjectContextChanged()
    } else if (outcome.kind === 'refused') {
      notice = { tone: 'warning', title: $t('Sync.Receive.NotApplied', 'Not applied. The project was not changed.'), text: withDropped(outcome.message, hadGates) }
    } else if (outcome.kind === 'failed') {
      notice = { tone: 'danger', title: $t('Sync.Receive.ApplyFailed', 'Revit reported a failure while applying'), text: withDropped(outcome.message, hadGates) }
      notifyProjectContextChanged()
    } else {
      notice = {
        tone: 'warning',
        title: $t('Sync.Receive.Switched.Title', 'A different project is active now'),
        text: $t('Sync.Receive.ApplySuperseded', 'The receive was started for the earlier project. Its outcome is not shown here: open that project to check it.')
      }
    }
  }

  function setPart(id: keyof ReceiveParts, checked: boolean) {
    clearDeletionConsent()
    parts[id] = checked
  }

  function setGate(flag: Gate['flag'], granted: boolean) {
    clearDeletionConsent()
    askedGates = gates.map((gate) => (gate.flag === flag ? { ...gate, granted } : gate))
  }
</script>

{#snippet footerBar()}
  <ContinueBar {context}>
    {#if result}
      <Button icon="folder-open" onclick={() => (result = null)}>{$t('Sync.Receive.Another', 'Receive another bundle')}</Button>
      <Button variant="primary" iconAfter="arrow-right" onclick={() => (window.location.hash = '/project')}>{$t('Sync.Receive.OpenProject', 'Open Project')}</Button>
    {:else if review && previewCurrent}
      <Button icon="refresh-cw" onclick={() => void startReview()}>{$t('Sync.Receive.ReviewAgain', 'Review again')}</Button>
      {#if canApply}<Button variant="primary" icon="check" onclick={apply}>{$t('Sync.Receive.Apply', 'Apply to this project')}</Button>{/if}
    {:else if phase === 'applying'}
      <Button variant="primary" icon="check" busy>{$t('Sync.Receive.Apply', 'Apply to this project')}</Button>
    {:else}
      <Button variant="primary" icon="search" onclick={() => void startReview()} disabled={!manifestPath || phase !== 'idle'} busy={phase === 'reviewing'}>
        {review || gates.length > 0 ? $t('Sync.Receive.ReviewAgain', 'Review again') : $t('Sync.Receive.Review', 'Review')}
      </Button>
    {/if}
  </ContinueBar>
{/snippet}

<div class="flex flex-col gap-3" data-testid="receive-panel">
  {#if notice}
    <Banner tone={notice.tone} title={notice.title} closeLabel={$t('Common.Dismiss', 'Dismiss')} onclose={() => (notice = null)}>{notice.text}</Banner>
  {/if}

  {#if result}
    <ReceiveResult result={result.value} authorized={result.authorized} deletions={result.deletions} />
  {:else if phase === 'applying'}
    <Progress label={format($t('Sync.Receive.Applying', 'Applying to {0} in Revit…'), title)} />
  {:else}
    <Card
      title={$t('Sync.Receive.Bundle', 'Kanizu bundle')}
      description={$t('Sync.Receive.Bundle.Description', 'The kanizu-bootstrap.json that Kanizu wrote for the station. Reviewing reads it; only Apply changes the project.')}
    >
      <div class="flex items-center gap-2">
        {#if manifestPath}
          <span class="min-w-0 flex-1 truncate font-mono text-small" title={manifestPath}>{manifestPath}</span>
        {:else}
          <span class="min-w-0 flex-1 text-small text-muted-foreground">{$t('Sync.Receive.Bundle.None', 'No bundle chosen yet.')}</span>
        {/if}
        <Button size="sm" icon="folder-open" onclick={pick} disabled={phase !== 'idle'}>
          {manifestPath ? $t('Send.Folder.Change', 'Change') : $t('Send.Folder.Choose', 'Choose')}
        </Button>
      </div>
      <p class="mt-2 text-small text-muted-foreground">
        {format($t('Sync.Receive.Into', 'It will be received into the open project: {0}'), title)}
      </p>
      <a href="#/sync/bundle" class="text-small text-foreground underline">{$t('Sync.Receive.CreateNewLink', 'Create new project (.rvt) from bundle')}</a>
    </Card>

    <Card title={$t('Sync.Receive.Parts', 'What to receive')}>
      <div class="grid grid-cols-1 gap-x-6 md:grid-cols-2">
        {#each PARTS as part (part.id)}
          <Checkbox checked={parts[part.id]} onchange={(e) => setPart(part.id, e.currentTarget.checked)} disabled={phase !== 'idle'} label={$t(part.key, part.fallback)} hint={$t(part.hintKey, part.hint)} />
        {/each}
      </div>
    </Card>

    {#each gates as gate (gate.flag)}
      <Banner tone="warning" title={$t('Sync.Gate.Title', 'Revit will not do this without your authorization')}>
        <div data-testid="receive-gate" data-flag={gate.flag}>
          <p class="break-words text-small">{gate.reason}</p>
          <Checkbox
            class="mt-1"
            checked={gate.granted}
            disabled={phase !== 'idle'}
            onchange={(event) => setGate(gate.flag, event.currentTarget.checked)}
            label={$t(GATES[gate.flag].key, GATES[gate.flag].fallback)}
            hint={$t(GATES[gate.flag].hintKey, GATES[gate.flag].hint)}
          />
          <p class="text-small text-muted-foreground">{$t('Sync.Gate.Note', 'Ticking it applies nothing. Review again to see the plan with it.')}</p>
        </div>
      </Banner>
    {/each}

    {#if phase === 'reviewing'}
      <Progress label={format($t('Sync.Receive.Reviewing', 'Reading the bundle against {0}…'), title)} />
    {:else if review && reviewedProject}
      {#if !previewCurrent}
        <Banner tone="warning" title={$t('Sync.Receive.Stale.Title', 'This review is out of date')}>
          {$t('Sync.Receive.Stale', 'The project or the choices changed after it was made. Review again before applying.')}
        </Banner>
      {/if}
      <ReceiveReview plan={review.plan} project={reviewedProject} authorized={reviewedGates} stale={!previewCurrent}
        busy={phase !== 'idle'} {allowPlannedDeletions} ontoggledeletions={togglePlannedDeletions} />
    {/if}
  {/if}
</div>
