<!-- Part of SelectStep.svelte: what is selected, what is known about it, and what is not known yet. -->
<script lang="ts">
  import type { SourceType } from './types'
  import { t } from '$lib/i18n'
  import { SummaryStrip } from '$lib/kit'
  import { formatFileSize, listedFileSize } from '$lib/plateau/selection'

  interface Props {
    fmt: (template: string, ...args: (string | number)[]) => string
    selectedTiles: Set<string>
    source: SourceType
    tiles: { id: string; fileSize?: unknown }[]
  }

  let { fmt, selectedTiles, source, tiles }: Props = $props()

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
  <p class="text-small text-muted-foreground">
    {online
      ? $t('Import.Selection.Review.UnknownOnline', 'Not known until the grids are downloaded: the download size, how many objects they hold and how long the import takes.')
      : $t('Import.Selection.Review.UnknownLocal', 'Not known until the files are read: how many objects they hold and how long the import takes.')}
  </p>
</section>
