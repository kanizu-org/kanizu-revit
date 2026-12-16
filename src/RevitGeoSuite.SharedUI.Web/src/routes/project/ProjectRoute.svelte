<!--
  Project: the landing page. One checklist of what the open Revit project is set up for (station
  link, coordinates, height reference, GIS standard, round trip with Kanizu), read from
  project.getSnapshot, the frame's readiness and the count of waiting GDB edits. Each step opens the
  page where it is done. Opening this page changes nothing; the one thing done here is the height
  question (HeightDatumCard), saved only when the user presses Save answer.
-->
<script lang="ts">
  import { onMount, untrack } from 'svelte'
  import { currentLanguage, t } from '$lib/i18n'
  import { Button, Card, Chip, Icon, SummaryStrip } from '$lib/kit'
  import { ContinueBar, ToolSheet, format, goToProblem, problems } from '$lib/shell'
  import { buildChecklist, describeOutcome, nextStep, type ChecklistStep } from '$lib/project/checklist'
  import NoProject from '$lib/project/NoProject.svelte'
  import HeightDatumCard from './HeightDatumCard.svelte'
  import { hasProject, projectSnapshot, refreshProjectSnapshot } from '$lib/project/snapshot'
  import { readWaitingEdits, type WaitingEdits } from '$lib/project/waitingEdits'

  let loaded = $state(false)
  /** Undefined while the count is being read for the project on screen. */
  let waiting = $state<WaitingEdits | undefined>(undefined)
  let waitingRun = 0

  const active = $derived(hasProject($projectSnapshot))
  const steps = $derived(buildChecklist($projectSnapshot, $problems, waiting, $t))
  const next = $derived(nextStep(steps))
  const done = $derived(steps.filter((step) => step.state === 'done').length)
  const outcome = $derived(describeOutcome($projectSnapshot.lastOutcome, $t, $currentLanguage))

  onMount(() => {
    void refreshProjectSnapshot().then(() => (loaded = true))
  })

  // The count belongs to one document: read it again when another becomes active, and never let a
  // reply for the previous one land.
  $effect(() => {
    const documentId = $projectSnapshot.documentId ?? null
    untrack(() => void loadWaiting(documentId))
  })

  async function loadWaiting(documentId: string | null) {
    const mine = ++waitingRun
    waiting = undefined
    if (!documentId) return
    const read = await readWaitingEdits()
    if (mine === waitingRun) waiting = read
  }

  function go(step: ChecklistStep) {
    if (step.action.anchor) showOnPage(step.action.anchor)
    else if (step.action.target) goToProblem(step.action.target)
    else window.location.hash = step.action.route
  }

  /** Brings a part of this page into view and puts the keyboard on its answer, or on its first control. */
  function showOnPage(id: string) {
    const part = document.getElementById(id)
    part?.scrollIntoView?.({ block: 'nearest' })
    const control = part?.querySelector<HTMLElement>('input:checked:enabled') ?? part?.querySelector<HTMLElement>('input:enabled, button:enabled')
    control?.focus()
  }

  const figures = $derived([
    { label: $t('Project.Summary.Model', 'Revit project'), value: $projectSnapshot.title ?? '' },
    { label: $t('Project.Summary.ModelId', 'Model ID'), value: $projectSnapshot.modelId ?? $t('Project.Summary.NoModelId', 'Not assigned yet'), mono: !!$projectSnapshot.modelId },
    {
      label: $t('Project.Summary.Progress', 'Set up'),
      value: format($t('Project.Summary.ProgressValue', '{0} of {1}'), done, steps.length),
      tone: next ? ('neutral' as const) : ('success' as const)
    }
  ])
</script>

{#snippet strip()}
  <SummaryStrip items={figures} />
{/snippet}

<ToolSheet
  title={$t('Project.Title', 'Project')}
  promise={$t('Project.Promise', 'What this Revit project is set up for, and what is left to do. Each step opens the page where it is done.')}
  summary={active ? strip : undefined}
>
  {#snippet actions()}
    {#if active}
      <Button variant="secondary" onclick={() => (window.location.hash = '/project/new')}>{$t('Project.New.Action', 'New or initialize project')}</Button>
    {/if}
  {/snippet}
  {#if !active}
    <NoProject loading={!loaded} />
  {:else}
    <div class="flex flex-col gap-3">
      <Card title={$t('Project.Checklist.Title', 'Setup checklist')} padded={false}>
        <ul class="flex flex-col divide-y divide-border" data-testid="project-checklist">
          {#each steps as step (step.id)}
            <li class="flex items-start gap-3 px-3 py-2.5" data-step={step.id} data-state={step.state}>
              <span class="mt-0.5 flex h-4 w-4 shrink-0 items-center justify-center">
                {#if step.state === 'done'}
                  <Icon name="circle-check" size={16} class="text-success-text" label={$t('Project.State.Done', 'Done')} />
                {:else if step.state === 'attention'}
                  <Icon name="triangle-alert" size={16} class="text-warning-text" label={$t('Project.State.Attention', 'Needs attention')} />
                {:else if step.state === 'todo'}
                  <span class="h-3.5 w-3.5 rounded-full border-2 border-input" role="img" aria-label={$t('Project.State.Todo', 'To do')}></span>
                {:else}
                  <Icon name="info" size={16} class="text-muted-foreground" label={$t('Project.State.Unknown', 'Not known')} />
                {/if}
              </span>
              <div class="min-w-0 flex-1">
                <p class="text-body font-medium text-foreground">{step.title}</p>
                <p class="text-small {step.state === 'done' ? 'text-foreground' : 'text-muted-foreground'}">{step.detail}</p>
                {#if step.note}<p class="text-small text-muted-foreground">{step.note}</p>{/if}
              </div>
              <Button
                size="sm"
                variant={step.id === next?.id ? 'primary' : step.state === 'done' ? 'ghost' : 'secondary'}
                iconAfter="arrow-right"
                onclick={() => go(step)}
              >
                {step.action.label}
              </Button>
            </li>
          {/each}
        </ul>
      </Card>

      {#key $projectSnapshot.documentId}
        <HeightDatumCard />
      {/key}

      <Card title={$t('Project.Outcome.Title', 'Last run')}>
        {#if outcome}
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-small" data-testid="project-outcome">
            <span class="font-medium text-foreground">{outcome.what}</span>
            <Chip tone={outcome.tone}>{outcome.outcome}</Chip>
            {#if outcome.when}<span class="font-mono tabular-nums text-muted-foreground">{outcome.when}</span>{/if}
            {#if outcome.warnings > 0}
              <span class="text-warning-text">{format($t('Send.Warnings', '{0} warning(s)'), outcome.warnings)}</span>
            {/if}
          </div>
          {#if outcome.detail}<p class="mt-1 break-words text-small text-muted-foreground">{outcome.detail}</p>{/if}
        {:else}
          <p class="text-small text-muted-foreground">{$t('Project.Outcome.None', 'Revit has no sync or export outcome for this project yet.')}</p>
        {/if}
      </Card>
    </div>
  {/if}

  {#snippet footer()}
    {#if active}
      <ContinueBar context={next ? format($t('Project.Next', 'Next: {0}'), next.title) : $t('Project.AllDone', 'Nothing is left to set up.')}>
        {#if next}
          <Button variant="primary" iconAfter="arrow-right" onclick={() => go(next)}>{next.action.label}</Button>
        {:else}
          <Button variant="primary" iconAfter="arrow-right" onclick={() => (window.location.hash = '/sync')}>{$t('Project.Open.Sync', 'Open Kanizu Sync')}</Button>
        {/if}
      </ContinueBar>
    {/if}
  {/snippet}
</ToolSheet>
