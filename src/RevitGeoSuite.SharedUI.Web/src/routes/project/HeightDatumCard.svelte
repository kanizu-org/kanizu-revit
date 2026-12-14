<!--
  The project's answer to "Was the survey point elevation set from T.P.?". It is asked here and
  nowhere else, and holds for the placement Revit reports now. Opening the page changes nothing:
  the model is written only when the user picks an answer and presses Save answer. ProjectRoute
  mounts one card per document, so nothing picked or reported for one project shows on another.
-->
<script lang="ts">
  import { untrack } from 'svelte'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Chip } from '$lib/kit'
  import type { Tone } from '$lib/kit/tone'
  import { format } from '$lib/shell'
  import { HEIGHT_DATUM_ANCHOR } from '$lib/project/checklist'
  import { confirmHeightDatum, reviewHeightDatum, type ConfirmOutcome, type HeightDatumAnswer } from '$lib/project/heightDatum'
  import { projectSnapshot } from '$lib/project/snapshot'

  /** The answer picked but not saved yet. Never filled from the model, an export or an earlier placement. */
  let draft = $state<'' | HeightDatumAnswer>('')
  let saving = $state(false)
  let outcome = $state<Exclude<ConfirmOutcome, { kind: 'superseded' }> | null>(null)

  const review = $derived(reviewHeightDatum($projectSnapshot))
  const frame = $derived('frame' in review ? review.frame : null)
  const current = $derived(review.kind === 'answered' ? review.answer : '')
  const selected = $derived(draft || current)

  const choices = $derived<{ value: HeightDatumAnswer; label: string; consequence: string }[]>([
    {
      value: 'TP',
      label: $t('Export.Cesium.HeightDatum.Yes', 'Yes, it was set from T.P.'),
      consequence: $t('Export.Cesium.HeightDatum.TpConsequence', "Kanizu applies the heights of this model's levels to the floors paired with them, and may use a height to suggest a level's floor. If the elevation was not set from T.P., every floor height in Kanizu will be wrong.")
    },
    {
      value: 'notTp',
      label: $t('Export.Cesium.HeightDatum.NotTp', 'No, or I have not checked'),
      consequence: $t('Export.Cesium.HeightDatum.NotTpConsequence', "Kanizu shows the heights but never applies them, and does not use them to find a level's floor. Floor heights stay as set in Kanizu.")
    }
  ])
  const labelOf = (answer: HeightDatumAnswer | null) => choices.find((choice) => choice.value === answer)?.label ?? ''

  const status = $derived.by((): { chip: string; tone: Tone; text: string } => {
    switch (review.kind) {
      case 'answered':
        return review.answer === 'TP'
          ? {
              chip: $t('Project.HeightDatum.Chip.Tp', 'T.P. confirmed'),
              tone: 'success',
              text: $t('Project.HeightDatum.Status.Tp', 'Confirmed for this project\'s current placement. Exports and Send tell Kanizu the heights are T.P.')
            }
          : {
              chip: $t('Project.HeightDatum.Chip.NotTp', 'Not T.P.'),
              tone: 'neutral',
              text: $t('Project.HeightDatum.Status.NotTp', 'Answered for the current placement: not set from T.P., or not checked. Kanizu receives the heights as unknown.')
            }
      case 'stale':
        return {
          chip: $t('Project.HeightDatum.Chip.Stale', 'Answer again'),
          tone: 'warning',
          text: format(
            $t('Project.HeightDatum.Status.Stale', 'You answered "{0}" for an earlier placement. The placement or coordinate system changed since, so that answer no longer applies. Kanizu receives the heights as unknown until you answer again.'),
            labelOf(review.previous)
          )
        }
      case 'unanswered':
        return {
          chip: $t('Project.HeightDatum.Chip.Unanswered', 'Not answered'),
          tone: 'warning',
          text: $t('Project.HeightDatum.Status.Unanswered', 'Not answered yet. Until you answer, Kanizu receives the heights as unknown.')
        }
      default:
        return {
          chip: $t('Project.HeightDatum.Chip.NoFrame', 'Cannot be checked'),
          tone: 'neutral',
          text: $t('Project.HeightDatum.Status.NoFrame', 'Revit cannot check this project\'s placement, so the question cannot be answered yet. Georeference the project first. Kanizu receives the heights as unknown.')
        }
    }
  })

  // A pick belongs to the placement it was made for: when Revit reports another, it is dropped.
  let pickedFor: string | null = null
  $effect(() => {
    const now = frame
    untrack(() => {
      if (now !== pickedFor) draft = ''
      pickedFor = now
    })
  })

  function pick(answer: HeightDatumAnswer) {
    draft = answer === current ? '' : answer
    outcome = null
  }

  async function save() {
    const documentId = $projectSnapshot.documentId
    if (!draft || saving || !frame || !documentId) return
    saving = true
    outcome = null
    const result = await confirmHeightDatum({ documentId, revision: $projectSnapshot.revision, heightDatumFrame: frame }, draft)
    saving = false
    if (result.kind === 'superseded') return
    outcome = result
    // Unless Revit only could not write, the pick is spent: the model's own state is shown again.
    if (result.kind !== 'refused' || result.reviewAgain) draft = ''
  }
</script>

{#if review.kind !== 'noProject'}
  <div id={HEIGHT_DATUM_ANCHOR} data-testid="height-datum" data-state={review.kind} data-answer={current || undefined}>
    <Card title={$t('Project.Step.Heights', 'Height reference (T.P.)')}>
      {#snippet actions()}
        <Chip tone={status.tone}>{status.chip}</Chip>
      {/snippet}
      <div class="flex flex-col gap-3">
        <div class="flex flex-col gap-0.5">
          <p class="text-small text-foreground" data-testid="height-datum-status">{status.text}</p>
          {#if review.kind === 'noFrame' && review.previous}
            <p class="text-small text-muted-foreground">
              {format($t('Project.HeightDatum.Status.NoFrame.Previous', 'The earlier answer "{0}" does not apply.'), labelOf(review.previous))}
            </p>
          {/if}
        </div>

        <!-- Native radios, so arrow keys, focus and the group's name come from the browser. -->
        <fieldset class="flex flex-col gap-1.5" disabled={saving || !frame}>
          <legend class="mb-1.5 text-small font-medium text-foreground">
            {$t('Export.Cesium.HeightDatum.Question', 'Was the survey point elevation set from T.P. (Tokyo Peil)?')}
          </legend>
          {#each choices as choice (choice.value)}
            {@const on = selected === choice.value}
            <label
              class="flex cursor-pointer items-start gap-2 rounded-control border px-3 py-2 transition-colors has-[:focus-visible]:ring-2 has-[:focus-visible]:ring-ring has-[:disabled]:cursor-not-allowed has-[:disabled]:opacity-55 {on ? 'border-primary/40 bg-accent' : 'border-input bg-card hover:bg-accent'}"
            >
              <input
                type="radio"
                name="project-height-datum"
                value={choice.value}
                checked={on}
                onchange={() => pick(choice.value)}
                aria-labelledby="project-datum-{choice.value}-label"
                aria-describedby="project-datum-{choice.value}"
                class="mt-1 h-3.5 w-3.5 shrink-0 cursor-[inherit] accent-primary"
              />
              <span class="min-w-0">
                <span id="project-datum-{choice.value}-label" class="block text-body font-medium {on ? 'text-primary-text' : 'text-foreground'}">{choice.label}</span>
                <span id="project-datum-{choice.value}" class="block text-small text-muted-foreground">{choice.consequence}</span>
              </span>
            </label>
          {/each}
        </fieldset>

        {#if outcome?.kind === 'saved'}
          <Banner tone="success">{$t('Project.HeightDatum.Saved', 'Saved in the model.')}</Banner>
        {:else if outcome?.kind === 'refused'}
          <Banner tone="warning" title={$t('Project.HeightDatum.Refused.Title', 'Not saved. The model was not changed.')}>{outcome.message}</Banner>
        {:else if outcome?.kind === 'failed'}
          <Banner tone="danger" title={$t('Project.HeightDatum.Failed.Title', 'Revit did not confirm that the answer was saved')}>
            {#if outcome.message}<p class="break-words">{outcome.message}</p>{/if}
            <p>{$t('Project.HeightDatum.Failed.Detail', 'The project was read again. What this page shows is what the model holds now.')}</p>
          </Banner>
        {/if}

        <div class="flex flex-wrap items-center justify-between gap-x-3 gap-y-2">
          <p class="min-w-0 flex-1 basis-60 text-small text-muted-foreground">
            {$t('Project.HeightDatum.OnlyHere', 'Only the answer saved here counts. A vertical datum code or an earlier export does not confirm it.')}
          </p>
          {#if frame}
            <Button variant="primary" icon="check" busy={saving} disabled={!draft || saving} onclick={save}>
              {saving ? $t('Project.HeightDatum.Saving', 'Saving in the model…') : $t('Project.HeightDatum.Save', 'Save answer')}
            </Button>
          {:else}
            <Button iconAfter="arrow-right" onclick={() => (window.location.hash = '/georeference')}>{$t('Project.Open.Georeference', 'Open Georeference')}</Button>
          {/if}
        </div>
      </div>
    </Card>
  </div>
{/if}
