<script lang="ts">
  import { t } from '$lib/i18n'
  import { Button } from '$lib/kit'
  import { budgetRemedies, computeContextOverlap, partialDxf, type SourceMode, type Options } from '$lib/plateau/presets'
  import { manageInventory } from '../manage/manageJob'

  let { options, source, selected, bytes, reduceArea, usePlan, runImport, disabled, submitting }: {
    options: Options; source: SourceMode; selected: string[]; bytes: number
    reduceArea: () => void; usePlan: () => void; runImport: () => void; disabled: boolean; submitting: boolean
  } = $props()
  const overlap = $derived($manageInventory.kind === 'ready' ? computeContextOverlap(selected, $manageInventory.inventory) : null)
  const remedies = $derived(budgetRemedies(selected.length, bytes, options))
  const multiple = $derived(Number(options.solids) + Number(options.dxf) + Number(options.ground) > 1)
</script>

<div class="flex flex-col gap-2 text-small">
  <ol class="ml-5 list-decimal font-medium">
    {#if options.solids}<li>{source === 'online' ? $t('Import.Flow2.Tiles', '3D Tiles (LOD2 untextured)') : $t('Import.GeometryMode.Solids', '3D context (solids)')}</li>{/if}
    {#if options.dxf}<li>{$t('Import.Selection.Dxf.Title', 'Linked DXF files')}</li>{/if}
    {#if options.ground}
      <li>{options.terrain === 'local' ? $t('Import.Flow2.Dem', 'Local DEM') : options.terrain === 'gsi' ? $t('Import.Ground.Source.Gsi', 'GSI elevation tiles') : $t('Import.Ground.Source.Plateau', 'PLATEAU (Cesium ion)')}
        {options.terrain === 'local' ? '' : ` · ${options.radius} m`} · {$t('Import.Ground.GridSpacing', 'Grid spacing (m)')}: {options.spacing}</li>
    {/if}
  </ol>
  {#if partialDxf(options, source)}<p class="text-warning-text">{$t('Import.Flow2.Partial', 'A partial selection creates missing links but leaves existing links unchanged. Select all three layers to update existing links.')}</p>{/if}
  {#if overlap}
    {#if selected.length}
      <p>{$t('Import.Flow2.New', 'New meshes (no matching stamps)')}: {overlap.newMeshes.length}</p>
      <p>{$t('Import.Flow2.Overlap', 'Overlaps existing context')}: {overlap.overlaps.length}</p>
    {/if}
    <p>{$t('Import.Flow2.Kept', 'Protected, copy or unreadable entries in project')}: {overlap.protectedEntries}</p>
    <p>{$t('Import.Flow2.Legacy', 'Older / detailed elements')}: {overlap.legacyCount}</p>
    <p class="text-muted-foreground">{$t('Import.Flow2.Explain', 'Revit may replace unedited originals. Edited or protected items and copies stay unchanged. Detailed local shapes and online 3D Tiles lack current stamps and count as older / detailed elements.')}</p>
  {:else}
    <p>{$t('Import.Flow2.Unknown', 'Overlap unknown until inspection.')}</p>
  {/if}
  {#if remedies.length}
    <p class="text-warning-text">{$t('Import.Flow2.Budget', 'Large selection. Reduce the area or simplify the output to limit memory use.')}</p>
    {#if remedies.includes('area')}<Button onclick={reduceArea}>{$t('Import.Flow2.Reduce', 'Reduce to one mesh')}</Button>{/if}
    {#if remedies.includes('plan')}<Button onclick={usePlan}>{$t('Import.Flow2.Plan', '2D Site Plan Only')}</Button>{/if}
  {/if}
  <Button variant="primary" icon="download" busy={submitting} {disabled} onclick={runImport}>
    {#if multiple}{$t('Import.Flow.Import', 'Import')}
    {:else if options.ground}{$t('Import.Button.ImportGround', 'Import Ground')}
    {:else if source === 'online'}{options.dxf ? $t('Import.Online.ImportDxf', 'Import 2D Basemap') : $t('Import.Online.ImportSelectedGrids', 'Import Selected Grids')}
    {:else}{options.dxf ? $t('Import.Button.ImportDxf', 'Import 2D Basemap') : $t('Import.Button.Import', 'Import Selected Tiles')}{/if}
  </Button>
</div>
