<!-- Part of ImportRoute.svelte: what is selected, what is known about it, and what is not known yet. -->
<script lang="ts">
  import type { SourceType } from './types'
  import { t } from '$lib/i18n'
  import { SummaryStrip } from '$lib/kit'
  import { provenEmpty, themeCoverage } from '$lib/plateau/coverage'
  import { formatFileSize, listedFileSize } from '$lib/plateau/selection'

  interface Props {
    fmt: (template: string, ...args: (string | number)[]) => string
    /** The import builds the ground, from DEM files. */
    ground: boolean
    /** The themes whose files the import reads; empty when the source lists none. */
    read: string[]
    selectedTiles: Set<string>
    source: SourceType
    tiles: { id: string; fileSize?: unknown; themes?: unknown; unthemedFiles?: unknown }[]
  }

  let { fmt, ground, read, selectedTiles, source, tiles }: Props = $props()

  const online = $derived(source === 'online')
  // Only a local scan lists files, and only a size it measured is a size.
  const size = $derived(listedFileSize(tiles, selectedTiles))

  const summary = $derived([
    {
      label: online ? $t('Import.Selection.Review.Candidates', 'Candidates') : $t('Import.Selection.Review.InFolder', 'In folder'),
      value: tiles.length
    },
    { label: $t('Import.Selection.Review.Selected', 'Selected'), value: selectedTiles.size },
    ...(!online && size.measured > 0
      ? [{ label: $t('Import.Selection.Review.ListedFiles', 'Listed files'), value: formatFileSize(size.bytes), mono: true }]
      : [])
  ])

  // What the local scan read from file names: which themes have files for the selected tiles. Nothing is parsed.
  const coverage = $derived(online ? null : themeCoverage(tiles, selectedTiles))
  const empty = $derived(!!coverage && provenEmpty(coverage, selectedTiles.size, read))
  const themeLabels: Record<string, string> = $derived({
    bldg: $t('Import.Context.Theme.Buildings', 'Buildings'),
    tran: $t('Import.Context.Theme.Transportation', 'Transportation'),
    brid: $t('Import.Context.Theme.Bridges', 'Bridges'),
    veg: $t('Import.Context.Theme.Vegetation', 'Vegetation'),
    luse: $t('Import.Context.Theme.LandUse', 'Land use'),
    dem: $t('Import.Context.Theme.Relief', 'Relief (DEM)'),
    rwy: $t('Import.Context.Theme.Railways', 'Railways'),
    wtr: $t('Import.Context.Theme.WaterBodies', 'Water bodies'),
    squr: $t('Import.Context.Theme.Squares', 'Squares'),
    frn: $t('Import.Context.Theme.CityFurniture', 'City furniture')
  })

  const sizeNote = $derived.by(() => {
    if (online || selectedTiles.size === 0) return ''
    if (size.measured === 0) return $t('Import.Selection.Review.ListedFilesUnknown', 'The file size of the selected tiles is not known.')
    if (size.unknown > 0) {
      return fmt(
        $t('Import.Selection.Review.ListedFilesPartial', 'Listed files covers {0} of {1} selected tiles. The size of the others is not known.'),
        size.measured,
        size.measured + size.unknown
      )
    }
    return $t('Import.Selection.Review.ListedFilesNote', 'Listed files is the size of the files named for the selected tiles. Files that cover a wider area are not counted.')
  })
</script>

<section aria-labelledby="import-review-title" class="flex flex-col gap-1.5">
  <h2 id="import-review-title" class="text-small font-medium text-foreground">{$t('Import.Selection.Review.Title', 'Review')}</h2>
  <SummaryStrip items={summary} />
  <p class="text-small text-muted-foreground">
    {online
      ? fmt($t('Import.Selection.Review.CandidatesOnline', '{0} grids overlap the chosen areas. Some may have no data. Nothing is downloaded until you import.'), tiles.length)
      : fmt($t('Import.Selection.Review.CoverageLocal', '{0} tiles have files in this folder. They are already on this computer.'), tiles.length)}
  </p>
  {#if sizeNote}<p class="text-small text-muted-foreground">{sizeNote}</p>{/if}
  {#if coverage && coverage.known > 0}
    <h3 id="import-coverage-title" class="text-small font-medium text-foreground">{$t('Import.Context.Coverage.Title', 'Data in the selected tiles')}</h3>
    <ul data-testid="import-coverage" aria-labelledby="import-coverage-title" class="flex flex-col rounded-card border border-border bg-card">
      {#each coverage.themes as count (count.theme)}
        <li class="flex items-baseline justify-between gap-2 border-b border-border px-3 py-1 last:border-b-0">
          <span class="text-small text-foreground {themeLabels[count.theme] ? '' : 'font-mono'}">{themeLabels[count.theme] ?? count.theme}</span>
          <span class="text-small tabular-nums text-muted-foreground">{fmt($t('Import.Context.Coverage.Tiles', '{0} of {1} tiles'), count.tiles, selectedTiles.size)}</span>
        </li>
      {/each}
    </ul>
    <p class="text-small text-muted-foreground">{$t('Import.Context.Coverage.Note', 'Counted from file and folder names, including coarser files that cover a tile. A file can still hold no objects.')}</p>
    {#if coverage.unthemed > 0}
      <p class="text-small text-muted-foreground">{$t('Import.Context.Coverage.Unthemed', 'Some selected tiles have files whose names do not say what they hold, so this list may be incomplete.')}</p>
    {/if}
  {/if}
  {#if empty}
    <p class="text-small font-medium text-warning-text">
      {ground
        ? $t('Import.Context.Coverage.NoDem', 'None of the selected tiles has DEM (relief) files. A ground import builds from them, so pick tiles that include them.')
        : $t('Import.Context.Coverage.NoData', 'None of the selected tiles has files of the data this import reads, so it would find nothing to build.')}
    </p>
  {/if}
  <p class="text-small text-muted-foreground">
    {online
      ? $t('Import.Selection.Review.UnknownOnline', 'Not known until the grids are downloaded: the download size, how many objects they hold and how long the import takes.')
      : $t('Import.Selection.Review.UnknownLocal', 'Not known until the files are read: how many objects they hold and how long the import takes.')}
  </p>
</section>
