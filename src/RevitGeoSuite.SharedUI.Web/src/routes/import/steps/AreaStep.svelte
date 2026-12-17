<script lang="ts">
  import type { RadiusOutcome, SelectionContextStatus, SourceType } from './types'
  import { t } from '$lib/i18n'
  import { formatFileSize, type SelectionContext } from '$lib/plateau/selection'
  import AreaControl from './AreaControl.svelte'
  import RemovableChip from './RemovableChip.svelte'

  interface Props {
    activeOnlineAreas: { code: string; displayLabel: string }[]
    context: SelectionContext | null
    contextStatus: SelectionContextStatus
    fmt: (template: string, ...args: (string | number)[]) => string
    folderPath: string
    projectCrs: string | null | undefined
    projectTitle: string
    radiusMeters: number
    radiusOutcome: RadiusOutcome | null
    removeOnlineArea: (code: string) => void
    selectWithinRadius: () => void
    selectedTiles: Set<string>
    source: SourceType
    tiles: any[]
    onlineGround: boolean
    gsi: boolean
  }

  let { activeOnlineAreas, context, contextStatus, fmt, folderPath, projectCrs, projectTitle, radiusMeters = $bindable(),
    radiusOutcome, removeOnlineArea, selectWithinRadius, selectedTiles, source, tiles, onlineGround, gsi }: Props = $props()
</script>

<div class="flex flex-col gap-3">
  <dl class="grid grid-cols-[auto_minmax(0,1fr)] items-baseline gap-x-3 gap-y-1 text-small">
    <dt class="text-muted-foreground">{$t('Import.Selection.Context.Project', 'Project')}</dt>
    <dd class="truncate font-medium text-foreground" title={projectTitle}>
      {projectTitle || $t('Import.Selection.Context.ProjectUnknown', 'Not confirmed')}
    </dd>
    {#if projectCrs !== undefined}
      <dt class="text-muted-foreground">{$t('Import.Context.Crs.Term', 'Coordinates')}</dt>
      <dd class="truncate font-mono text-foreground" title={projectCrs ?? ''}>{projectCrs ?? $t('Import.Context.Crs.NotSet', 'Not set')}</dd>
    {/if}
    {#if source === 'local' && folderPath}
      <dt class="text-muted-foreground">{$t('Import.Selection.Context.Folder', 'Folder')}</dt>
      <dd class="truncate font-mono text-foreground" title={folderPath}>{folderPath}</dd>
    {/if}
    {#if source === 'online' && !onlineGround && activeOnlineAreas.length > 0}
      <dt class="text-muted-foreground">{$t('Import.Selection.Context.Areas', 'Areas')}</dt>
      <dd class="flex min-w-0 flex-wrap gap-1">
        {#each activeOnlineAreas as area (area.code)}
          <RemovableChip label={area.displayLabel} removeLabel={$t('Common.Remove', 'Remove')} onremove={() => removeOnlineArea(area.code)} />
        {/each}
      </dd>
    {/if}
  </dl>

  {#if !onlineGround}
    <AreaControl {gsi} hasCentre={!!context?.centre} {fmt} outcome={radiusOutcome} bind:radiusMeters {selectWithinRadius} {source} status={contextStatus} />

    <section aria-labelledby="import-selected-title" class="flex flex-col gap-1.5">
      <h2 id="import-selected-title" class="text-small font-medium text-foreground">
        {source === 'online' ? $t('Import.Online.SelectedGrids', 'Selected Grids') : $t('Import.SelectedTiles.Title', 'Selected Tiles')}
      </h2>
      {#if selectedTiles.size === 0}
        <p class="text-small text-muted-foreground">
          {source === 'online' ? $t('Import.Online.NoGridsSelected', 'No grids selected') : $t('Import.SelectedTiles.Empty', 'No tiles selected')}
        </p>
      {:else}
        <div class="max-h-48 overflow-y-auto rounded-card border border-border bg-card">
          {#each tiles.filter((tile) => selectedTiles.has(tile.id)) as tile (tile.id)}
            <div class="flex items-baseline justify-between gap-2 border-b border-border px-3 py-1 last:border-b-0">
              <span class="font-mono text-small text-foreground">{tile.id}</span>
              <span class="truncate text-right font-mono text-caption tabular-nums text-muted-foreground">
                {[tile.lod ? `LOD${tile.lod}` : '', tile.featureCount ? `${tile.featureCount} ${$t('Import.SelectedTiles.Features', 'features')}` : '', tile.fileSize > 0 ? formatFileSize(tile.fileSize) : '', source === 'online' ? (tile.areaLabels ?? []).join(', ') : ''].filter(Boolean).join(' · ')}
              </span>
            </div>
          {/each}
        </div>
      {/if}
    </section>
  {/if}

</div>
