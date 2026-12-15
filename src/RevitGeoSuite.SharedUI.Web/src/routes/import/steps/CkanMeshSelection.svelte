<!-- Part of LocalOptions.svelte: what one geospatial.jp ZIP holds, grid by grid, and a partial download of some of it. -->
<script lang="ts">
  import { t } from '$lib/i18n'
  import { Banner, Button, Checkbox, Input, Progress, ProgressCard } from '$lib/kit'
  import { MAX_MESH_ROWS, filterMeshes } from './ckanMeshes'
  import type { CkanMeshController } from './ckanMeshController.svelte'

  interface Props {
    mesh: CkanMeshController
    fmt: (template: string, ...args: (string | number)[]) => string
    formatBytes: (bytes: number) => string
  }

  let { mesh, fmt, formatBytes }: Props = $props()

  let query = $state('')
  const lookup = $derived(mesh.lookup)
  const meshes = $derived(lookup.status === 'ready' ? lookup.meshes : [])
  const shown = $derived(filterMeshes(meshes, query, MAX_MESH_ROWS))
  const selectedBytes = $derived(meshes.reduce((sum, m) => (mesh.selected.has(m.meshId) ? sum + m.compressedBytes : sum), 0))

  // A search belongs to the list it was typed for.
  $effect(() => {
    if (lookup.status !== 'ready') query = ''
  })

  const failureReason = $derived.by(() => {
    if (lookup.status !== 'failed') return ''
    if (lookup.reason === 'unsupported') return $t('Import.Download.Mesh.Failed.Unsupported', 'Revit did not return grid coverage for this file.')
    if (lookup.reason === 'invalid') return $t('Import.Download.Mesh.Failed.Invalid', 'The grid coverage reply was not valid, so it was discarded.')
    if (lookup.reason === 'tooMany') return fmt($t('Import.Download.Mesh.Failed.TooMany', 'This ZIP lists more grids than can be shown ({0}).'), lookup.count ?? 0)
    return lookup.message ?? ''
  })
</script>

<div class="flex flex-col gap-2 border-t border-border pt-2">
  {#if mesh.downloadError}
    <Banner tone="danger" onclose={mesh.dismissDownloadError} closeLabel={$t('Common.Dismiss', 'Dismiss')}>
      {$t('Import.Download.Mesh.Error.Download', 'The grid download failed. Check grid coverage again before retrying.')}
      {mesh.downloadError.message}
    </Banner>
  {/if}

  {#if lookup.status === 'checking'}
    <Progress label={$t('Import.Download.Mesh.Checking', 'Reading the ZIP file list…')} />
    <Button variant="ghost" size="sm" class="self-end" onclick={mesh.stopCheck}>{$t('Common.Cancel', 'Cancel')}</Button>
  {:else if lookup.status === 'ready'}
    <div class="flex flex-col gap-0.5">
      <h4 class="break-all text-small font-medium text-foreground">{fmt($t('Import.Download.Mesh.Contents.Title', 'ZIP contents: {0}'), lookup.fileName)}</h4>
      <p class="text-small text-muted-foreground">{$t('Import.Download.Mesh.Contents.Note', 'Listed from the files inside this ZIP. It does not show that the area is complete.')}</p>
    </div>

    {#if meshes.length === 0}
      <p class="text-small text-muted-foreground">{$t('Import.Download.Mesh.Empty', 'This ZIP has no supported CityGML grids.')}</p>
    {:else}
      <Input
        type="search"
        mono
        data-mesh-search
        aria-label={$t('Import.Download.Mesh.SearchLabel', 'Search grid codes')}
        placeholder={$t('Import.Download.Mesh.SearchLabel', 'Search grid codes')}
        bind:value={query}
      />
      <p class="text-small text-muted-foreground" aria-live="polite">
        {shown.rows.length < shown.matched
          ? fmt($t('Import.Download.Mesh.ShownLimited', 'Showing the first {0} of {1} grids. Search to narrow the list.'), shown.rows.length, shown.matched)
          : fmt($t('Import.Download.Mesh.Shown', '{0} of {1} grids'), shown.matched, meshes.length)}
      </p>
      <div
        data-mesh-list
        role="group"
        aria-label={$t('Import.Download.Mesh.ListLabel', 'Grids in this ZIP')}
        class="flex max-h-60 flex-col overflow-y-auto rounded-control border border-border px-2"
      >
        {#each shown.rows as m (m.meshId)}
          <Checkbox
            checked={mesh.selected.has(m.meshId)}
            onchange={() => mesh.toggle(m.meshId)}
            disabled={mesh.downloading}
            hint={fmt($t('Import.Download.Mesh.RowHint', '{0} · {1} file(s) · {2} compressed'), m.themes.join(', ') || '—', m.fileCount, formatBytes(m.compressedBytes))}
          >
            <span class="font-mono tabular-nums">{m.meshId}</span>
          </Checkbox>
        {:else}
          <p class="py-1.5 text-small text-muted-foreground">{$t('Import.Download.Mesh.NoMatch', 'No matching grids')}</p>
        {/each}
      </div>

      <p class="text-small text-muted-foreground">
        {$t('Import.Download.Mesh.PartialNote', 'Grid downloads are partial. They go to their own folder and do not replace existing geometry.')}
        {$t('Import.Download.Mesh.SizeNote', 'Sizes are the compressed files only, without ZIP lookups or transfer overhead.')}
      </p>

      {#if mesh.downloading}
        <ProgressCard
          title={$t('Import.Download.Mesh.Downloading', 'Downloading selected grids…')}
          message={mesh.progress?.message || ''}
          percent={mesh.progress?.percent}
          oncancel={mesh.cancelDownload}
          cancelLabel={$t('Common.Cancel', 'Cancel')}
        />
      {:else}
        <Button class="w-full" icon="download" onclick={mesh.downloadSelected} disabled={mesh.selected.size === 0 || mesh.blocked}>
          {mesh.selected.size === 0
            ? $t('Import.Download.Mesh.DownloadNone', 'Download selected grids')
            : fmt($t('Import.Download.Mesh.DownloadButton', 'Download selected grids ({0}) · {1} compressed'), mesh.selected.size, formatBytes(selectedBytes))}
        </Button>
      {/if}
    {/if}
  {:else}
    {#if lookup.status === 'failed'}
      <Banner tone="warning" title={$t('Import.Download.Mesh.Failed.Title', 'Grid coverage could not be read')}>
        {failureReason}
        {$t('Import.Download.Mesh.Failed.Hint', 'The whole-file download above is still available.')}
      </Banner>
    {/if}
    <Button class="w-full" icon="grid-3x3" onclick={mesh.check} disabled={!mesh.canCheck || mesh.blocked} aria-describedby="ckan-mesh-check-hint">
      {$t('Import.Download.Mesh.CheckButton', 'Check grid coverage')}
    </Button>
    <p id="ckan-mesh-check-hint" class="text-small text-muted-foreground">
      {mesh.canCheck
        ? $t('Import.Download.Mesh.CheckHint', 'Reads only the list of files in the ZIP. Nothing is downloaded.')
        : $t('Import.Download.Mesh.NeedOneZip', 'Select exactly one ZIP file to check which grids it contains.')}
    </p>
  {/if}
</div>
