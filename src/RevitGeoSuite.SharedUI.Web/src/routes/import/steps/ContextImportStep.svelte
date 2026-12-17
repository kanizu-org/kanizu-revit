<script lang="ts">
  import { t } from '$lib/i18n'
  import { Button, ProgressCard } from '$lib/kit'
  import { cancelContextImport, contextJob, retryContextImport } from '$lib/plateau/contextJob'

  let { documentId, goBack, resetImport, fmt }: {
    documentId: string; goBack: () => void; resetImport: () => void; fmt: (template: string, ...values: (string | number)[]) => string
  } = $props()
  const job = $derived($contextJob?.plan.documentId === documentId ? $contextJob : null)
  const labels = $derived({ solids: $t('Import.GeometryMode.Solids', '3D context (solids)'), dxf: $t('Import.Selection.Dxf.Title', 'Linked DXF files'), ground: $t('Import.GeometryMode.Ground', 'Ground / terrain (topography)') })
  const complete = $derived(job?.outcomes.every(o => o.status === 'succeeded'))
  const failed = $derived(job?.outcomes.some(o => o.status === 'failed'))
  const progress = $derived(job?.outcomes.find(o => o.status === 'running')?.progress)
</script>

{#if job}
  {#if job.running}
    <ProgressCard title={$t('Import.ImportingTiles', 'Importing tiles...')} message={progress?.message || $t('Import.Preparing', 'Preparing...')} percent={progress?.percent}
      oncancel={job.cancelRequested ? null : cancelContextImport} cancelLabel={$t('Import.CancelImport', 'Cancel import')} />
  {:else}
    <h2 class="font-medium">{complete ? $t('Import.Complete.Title', 'Import Complete') : failed ? $t('Import.Error.Failed', 'Import failed') : $t('Import.Context.Cancelled.Title', 'Import cancelled')}</h2>
    {#if !complete && !failed}{$t('Import.Error.Stopped', 'The import stopped before it finished.')}{/if}
  {/if}
  {#each job.outcomes as outcome, index}
    {@const output = job.plan.stages[index].output}
    {@const result = outcome.result}
    <div role="status" class="space-y-1 break-words rounded-card border border-border p-3 text-small">
      <h3 class="font-medium">{index + 1}. {labels[output]}</h3>
      {#if outcome.status === 'succeeded'}
        <p class="text-success-text">{$t('Import.Flow2.Finished', 'Completed')}</p>
        {#if typeof result?.summary === 'string' && result.summary.trim()}<p>{result.summary}</p>{:else if output !== 'solids'}<p>{$t('Import.Complete.NoSummary', 'The import finished, but Revit did not report what changed.')}</p>{/if}
        {#if output === 'solids'}
          {#if result?.importedElements == null}{$t('Import.Complete.NoCount', 'Revit did not report how many elements were created.')}
          {:else}{result.importedElements} {result.importedElements === 1 ? $t('Import.Complete.ElementsOne', 'element imported') : $t('Import.Complete.ElementsOther', 'elements imported')}{result.groups ? fmt($t('Import.Complete.InGroups', ' in {0} group(s)'), result.groups) : ''}{/if}
        {/if}
        {#if result?.warnings?.length}
          <p class="text-warning-text">{fmt($t('Import.Warnings', '{0} warning(s)'), result.warnings.length)}</p>
          <ul class="ml-4 max-h-40 list-disc overflow-y-auto">{#each result.warnings as warning}<li>{warning}</li>{/each}</ul>
        {/if}
      {:else if outcome.status === 'not-started'}{$t('Import.Flow2.Pending', 'Not started')}
      {:else if outcome.error}<p class="text-warning-text">{outcome.error}</p>{/if}
    </div>
  {/each}
  {#if !job.running}
    {#if complete}<Button variant="primary" onclick={resetImport}>{$t('Common.Done', 'Done')}</Button>
    {:else}
      <Button onclick={goBack}>{$t('Common.Back', 'Back')}</Button>
      <Button variant="primary" onclick={() => retryContextImport(documentId)}>{$t('Common.Retry', 'Retry')}</Button>
    {/if}
  {/if}
{/if}
