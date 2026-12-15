<!-- Part of LocalOptions.svelte: CityGML folders already in the Kanizu desktop cache, offered for the folder field. -->
<script lang="ts">
  import { onDestroy } from 'svelte'
  import { t } from '$lib/i18n'
  import { Banner, Button, Field, Select } from '$lib/kit'
  import type { CachedPackagesController } from './cachedPackagesController.svelte'

  interface Props {
    cache: CachedPackagesController
    fmt: (template: string, ...args: (string | number)[]) => string
    /** The manual folder field. Only Use folder writes to it. */
    folderPath: string
  }

  let { cache, fmt, folderPath = $bindable() }: Props = $props()

  let chosenKey = $state('')
  const lookup = $derived(cache.lookup)
  const packages = $derived(lookup.status === 'ready' ? lookup.packages : [])
  const chosen = $derived(packages.find((p) => p.key === chosenKey) ?? null)

  // A choice belongs to the list it was made in.
  $effect(() => {
    if (lookup.status !== 'ready') chosenKey = ''
  })

  // The cache can change while the step is away, so the list does not outlive it.
  onDestroy(() => cache.clear())
</script>

<div class="flex flex-col gap-1.5">
  <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
    <Button size="sm" icon="search" busy={lookup.status === 'checking'} onclick={() => cache.check()} aria-describedby="import-cache-hint">
      {$t('Import.Cache.CheckButton', 'Check Kanizu cache')}
    </Button>
    {#if lookup.status === 'checking'}
      <span class="text-small text-muted-foreground">{$t('Import.Cache.Checking', 'Reading the Kanizu cache…')}</span>
    {/if}
  </div>
  <p id="import-cache-hint" class="text-small text-muted-foreground">
    {$t('Import.Cache.Hint', 'Lists CityGML folders the Kanizu desktop app has already extracted on this computer. Nothing is downloaded, scanned or imported.')}
  </p>

  <div class="flex flex-col gap-1.5" aria-live="polite">
    {#if lookup.status === 'failed'}
      <Banner tone="warning" title={$t('Import.Cache.Failed.Title', 'The Kanizu cache could not be read')}>
        {lookup.reason === 'invalid' ? $t('Import.Cache.Failed.Invalid', 'The cache reply was not valid, so it was discarded.') : lookup.message}
        {$t('Import.Cache.Failed.Hint', 'You can still enter or browse to a folder below.')}
      </Banner>
    {:else if lookup.status === 'ready'}
      {#if packages.length === 0}
        <p class="text-small text-muted-foreground">{$t('Import.Cache.Empty', 'No extracted CityGML folders were found in the Kanizu cache.')}</p>
      {:else}
        <Field label={$t('Import.Cache.SelectLabel', 'Cached folder')} id="import-cache-folder">
          <div class="flex gap-1.5">
            <Select
              id="import-cache-folder"
              class="flex-1"
              bind:value={chosenKey}
              options={[
                { value: '', label: $t('Import.Cache.Placeholder', 'Choose a cached folder…') },
                ...packages.map((p) => ({ value: p.key, label: fmt($t('Import.Cache.Option', '{0} · {1} · {2} CityGML file(s)'), p.code, p.year, p.fileCount) }))
              ]}
            />
            <Button disabled={!chosen} onclick={() => { if (chosen) folderPath = chosen.folderPath }}>{$t('Import.Cache.Use', 'Use folder')}</Button>
          </div>
        </Field>
      {/if}
      {#if lookup.incomplete}
        <p class="text-small text-warning-text">{$t('Import.Cache.Incomplete', 'The cache could not be read in full, so folders may be missing from this list.')}</p>
      {/if}
      {#if packages.length > 0}
        <p class="text-small text-muted-foreground">
          {$t('Import.Cache.PartialNote', 'Cached folders are partial sources. An import from one cannot remove earlier geometry, and cannot create or replace ground.')}
          {$t('Import.Cache.UseHint', 'Use folder only fills the folder field below. Scan Folder stays a separate step.')}
        </p>
      {/if}
    {/if}
  </div>
</div>
