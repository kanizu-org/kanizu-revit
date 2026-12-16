<!-- Part of ImportRoute.svelte: the running job, then how it ended. -->
<script lang="ts">
  import { t } from '$lib/i18n'
  import { Button, ProgressCard, Result } from '$lib/kit'

  interface Props {
    /** The import ended because the user cancelled it. */
    cancelled: boolean
    error: string | null
    fmt: (...args: any[]) => any
    goBack: () => void
    importCancel: (() => void) | null
    importProgress: any
    /** How many elements Revit reported, or null when it reported none. Never the number of selected grids. */
    importedCount: number | null
    importing: boolean
    resetImport: () => void
    retryImport: () => void
  }

  let { cancelled, error, fmt, goBack, importCancel, importProgress, importedCount, importing, resetImport, retryImport }: Props = $props()

  // Terrain and linked DXF can end with nothing new: a surface left unchanged, grids kept or reused.
  // Only the host knows which, so its own sentence is shown as sent and nothing is read out of it.
  const hostDescribes = $derived(importProgress?.mode === 'ground' || importProgress?.mode === 'dxf')
  const hostSummary = $derived(typeof importProgress?.summary === 'string' ? importProgress.summary.trim() : '')
  // The host's bare "Cancelled" says nothing more; anything else (output a cancel left behind) is passed on.
  const cancelNote = $derived(cancelled && error && error.trim() !== 'Cancelled' ? error : '')
</script>

{#if importing}
  <ProgressCard
    title={$t('Import.ImportingTiles', 'Importing tiles...')}
    message={importProgress?.message || $t('Import.Preparing', 'Preparing...')}
    percent={importProgress?.percent}
    oncancel={importCancel}
    cancelLabel={$t('Import.CancelImport', 'Cancel import')}
  />
{:else if importProgress?.complete}
  <Result title={$t('Import.Complete.Title', 'Import Complete')}>
    {#if hostDescribes}
      <p class="break-words">{hostSummary || $t('Import.Complete.NoSummary', 'The import finished, but Revit did not report what changed.')}</p>
    {:else if importedCount === null}
      {$t('Import.Complete.NoCount', 'Revit did not report how many elements were created.')}
    {:else}
      {importedCount} {importedCount === 1 ? $t('Import.Complete.ElementsOne', 'element imported') : $t('Import.Complete.ElementsOther', 'elements imported')}{importProgress.groups ? fmt($t('Import.Complete.InGroups', ' in {0} group(s)'), importProgress.groups) : ''}
    {/if}
    {#if importProgress.warnings?.length > 0}
      <p class="mt-2 text-warning-text">{fmt($t('Import.Warnings', '{0} warning(s)'), importProgress.warnings.length)}</p>
      <ul class="ml-4 max-h-32 list-disc overflow-y-auto text-small">
        {#each importProgress.warnings.slice(0, 20) as warning}<li>{warning}</li>{/each}
      </ul>
    {/if}
    {#snippet actions()}
      <Button variant="primary" onclick={resetImport}>{$t('Common.Done', 'Done')}</Button>
    {/snippet}
  </Result>
{:else if cancelled}
  <!-- Cancelled: the user's choice, not a failure. Offer the same import again with the same selection. -->
  <Result tone="warning" title={$t('Import.Context.Cancelled.Title', 'Import cancelled')}>
    {$t('Import.Error.Stopped', 'The import stopped before it finished.')}
    {#if cancelNote}<p class="mt-1 break-words">{cancelNote}</p>{/if}
    {#snippet actions()}
      <Button icon="arrow-left" onclick={goBack}>{$t('Common.Back', 'Back')}</Button>
      <Button variant="primary" icon="refresh-cw" onclick={retryImport}>{$t('Common.Retry', 'Retry')}</Button>
    {/snippet}
  </Result>
{:else}
  <!-- Failed: say why and offer the same import again with the same selection. -->
  <Result tone="danger" title={$t('Import.Error.Failed', 'Import failed')}>
    {error || $t('Import.Error.Stopped', 'The import stopped before it finished.')}
    {#snippet actions()}
      <Button icon="arrow-left" onclick={goBack}>{$t('Common.Back', 'Back')}</Button>
      <Button variant="primary" icon="refresh-cw" onclick={retryImport}>{$t('Common.Retry', 'Retry')}</Button>
    {/snippet}
  </Result>
{/if}
