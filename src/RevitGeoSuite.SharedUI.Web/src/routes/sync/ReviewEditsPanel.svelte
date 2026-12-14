<!--
  Review edits: says whether edits made in the station's GDB wait for this model, and opens the
  GDB edits page, where each one is accepted or kept row by row. This page changes nothing.
-->
<script lang="ts">
  import { onDestroy, type Snippet } from 'svelte'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Chip } from '$lib/kit'
  import { ContinueBar, format } from '$lib/shell'
  import type { WaitingEdits } from '$lib/project/waitingEdits'

  let {
    waiting,
    onrefresh,
    onfooter
  }: {
    /** Undefined while the count is being read; null when Revit could not say. */
    waiting: WaitingEdits | undefined
    onrefresh: () => void
    onfooter?: (snippet: Snippet | null) => void
  } = $props()

  const count = $derived(waiting?.count ?? 0)

  function openDrift() {
    window.location.hash = '/gis-standard/drift'
  }

  $effect(() => {
    onfooter?.(footerBar)
  })
  onDestroy(() => onfooter?.(null))
</script>

{#snippet footerBar()}
  <ContinueBar
    context={count > 0
      ? format($t('Sync.Edits.Context', '{0} GDB edit(s) wait for review'), count)
      : $t('Sync.Edits.Context.None', 'Nothing is changed on this page')}
  >
    <Button icon="refresh-cw" onclick={onrefresh} disabled={waiting === undefined} busy={waiting === undefined}>{$t('GisStandard.Refresh', 'Check again')}</Button>
    <Button variant={count > 0 ? 'primary' : 'secondary'} iconAfter="arrow-right" onclick={openDrift}>
      {count > 0 ? $t('Sync.Edits.Open', 'Review GDB edits') : $t('Sync.Edits.OpenAnyway', 'Open GDB edits')}
    </Button>
  </ContinueBar>
{/snippet}

<div class="flex flex-col gap-3" data-testid="review-edits-panel">
  <Card
    title={$t('Sync.Edits.Title', 'GDB edits waiting for this model')}
    description={$t('Sync.Edits.Description', 'Values and shapes someone changed in the station\'s GDB for things this model owns.')}
  >
    {#if waiting === undefined}
      <p class="text-small text-muted-foreground" role="status">{$t('Project.Step.Sync.Checking', 'Checking for GDB edits…')}</p>
    {:else if waiting === null}
      <Banner tone="warning">{$t('Sync.Edits.Unknown', 'Revit could not say whether GDB edits wait for this model. Open the GDB edits page to read the drift file yourself.')}</Banner>
    {:else if waiting.count > 0}
      <div class="flex flex-wrap items-center gap-2">
        <Chip tone="warning" title={$t('RoundTrip.GdbAhead.Hint', 'The GDB holds edits of Revit\'s values or shapes that Revit has not taken in.')}>{$t('RoundTrip.GdbAhead', 'GDB ahead')}</Chip>
        <span class="text-body font-medium text-foreground">{format($t('Sync.Edits.Count', '{0} edit(s) wait for review'), waiting.count)}</span>
      </div>
      {#if waiting.path}<p class="mt-1 truncate font-mono text-small text-muted-foreground" title={waiting.path}>{waiting.path}</p>{/if}
      <p class="mt-2 text-small text-warning-text">{$t('Sync.Edits.SendWarning', 'Sending before they are reviewed writes the model\'s values over them.')}</p>
    {:else}
      <p class="text-body text-foreground">{$t('Project.Step.Sync.None', 'No GDB edits wait for this model.')}</p>
    {/if}
  </Card>

  <p class="text-small text-muted-foreground">
    {$t('Sync.Edits.Where', 'Each edit is accepted into Revit or kept as Revit has it on the GDB edits page, one row at a time.')}
    {$t('Project.Step.Sync.Limit', 'Revit does not report yet whether a newer send waits for the GDB.')}
  </p>
</div>
