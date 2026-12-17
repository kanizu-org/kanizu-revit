<!-- Part of ImportRoute.svelte: how many grids the building dataset has a tile over, for online building solids. -->
<script lang="ts">
  import { t } from '$lib/i18n'
  import type { BuildingTileCounts } from '$lib/plateau/buildingTiles'

  interface Props {
    /** True when every selected grid is confirmed to have no building tile. */
    blocked: boolean
    counts: BuildingTileCounts
    fmt: (template: string, ...args: (string | number)[]) => string
  }

  let { blocked, counts, fmt }: Props = $props()

  const rows = $derived([
    { label: $t('Import.Online.BuildingTiles.Present', 'Overlaps a building tile'), value: counts.present },
    { label: $t('Import.Online.BuildingTiles.Absent', 'No building tile'), value: counts.absent },
    { label: $t('Import.Online.BuildingTiles.Unknown', 'Not known'), value: counts.unknown }
  ])
</script>

<section id="import-building-tiles" aria-labelledby="import-building-tiles-title" class="flex flex-col gap-1.5">
  <h2 id="import-building-tiles-title" class="text-small font-medium text-foreground">{$t('Import.Online.BuildingTiles.Title', 'Building tiles')}</h2>
  <p class="text-small text-muted-foreground">
    {counts.scope === 'selected'
      ? fmt($t('Import.Online.BuildingTiles.ScopeSelected', 'Selected grids counted: {0}.'), counts.total)
      : fmt($t('Import.Online.BuildingTiles.ScopeAll', 'Available grids counted: {0}. Nothing is selected yet.'), counts.total)}
  </p>
  <dl class="rounded-card border border-border bg-card">
    {#each rows as row (row.label)}
      <div class="flex items-baseline justify-between gap-2 border-b border-border px-3 py-1 last:border-b-0">
        <dt class="min-w-0 text-small text-foreground">{row.label}</dt>
        <dd class="shrink-0 font-mono text-small tabular-nums text-foreground">{row.value}</dd>
      </div>
    {/each}
  </dl>
  <p class="text-small text-muted-foreground">
    {$t('Import.Online.BuildingTiles.Note', 'An estimate from the tile bounds of the building dataset. It cannot count buildings, and a grid with no building tile can still have buildings or other features on the ground.')}
  </p>
  {#if blocked}
    <p id="import-building-tiles-blocked" role="status" class="text-small font-medium text-foreground">
      {$t('Import.Online.BuildingTiles.Blocked', 'Every selected grid is confirmed to have no building tile, so there are no building solids to import from this selection. Select other grids, or choose the 2D basemap or the ground instead. The selection is unchanged.')}
    </p>
  {/if}
</section>
