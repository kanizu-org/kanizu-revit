<script lang="ts">
  import { t } from '$lib/i18n'
  import { Checkbox, Field, Input, Segmented } from '$lib/kit'
  import IonTokenField from '$lib/settings/IonTokenField.svelte'
  import { maxRadius } from '$lib/plateau/radius'
  import { presets, partialDxf, type Options, type Preset, type Output, type Category, type SourceMode } from '$lib/plateau/presets'
  import type { FeatureType, SelectionContext, SolidsChoice } from '$lib/plateau/selection'
  import SolidsOptions from './SolidsOptions.svelte'

  interface Props {
    source: SourceMode
    options: Options
    preset: Preset | null
    choosePreset: (id: Preset) => void
    context: SelectionContext | null
    solidsChoice: SolidsChoice
    dracoAvailable: boolean
    dracoMessage: string
  }
  let { source, options = $bindable(), preset = $bindable(), choosePreset, context, solidsChoice, dracoAvailable, dracoMessage }: Props = $props()
  const names = $derived({
    station: $t('Import.Flow2.Station', 'Fast Station Context'),
    plan: $t('Import.Flow2.Plan', '2D Site Plan Only'),
    detailed: $t('Import.Flow2.Detailed', 'Detailed 3D'),
    underground: $t('Import.Flow2.UndergroundPreset', 'Underground Coordination')
  })
  function selectTerrain(value: Options['terrain']) {
    options.terrain = value
    if (value === 'gsi' && options.radius > maxRadius(true)) options.radius = maxRadius(true)
    preset = null
  }
  const onlineBasemapCategoryOptions = $derived([
    { id: 'buildings' as const, label: $t('Import.Context.Theme.Buildings', 'Buildings') },
    { id: 'roads' as const, label: $t('Import.Selection.Feature.Road', 'Roads') },
    { id: 'landuse' as const, label: $t('Import.Context.Theme.LandUse', 'Land use') }
  ])
  const onlineGround = $derived(options.ground && options.terrain !== 'local')
  const gsiGround = $derived(options.terrain === 'gsi')
  const terrainSources = $derived([
    ...(source === 'local' ? [{ value: 'local' as const, label: $t('Import.Flow2.Dem', 'Local DEM') }] : []),
    { value: 'online' as const, label: $t('Import.Ground.Source.Plateau', 'PLATEAU (Cesium ion)') },
    { value: 'gsi' as const, label: $t('Import.Ground.Source.Gsi', 'GSI elevation tiles') }
  ])
  const outputs: Output[] = ['solids', 'dxf', 'ground']
  const multiple = $derived(outputs.filter(id => options[id]).length > 1)
  function selectOnly(id: Output) {
    if (preset) {
      options.unchecked = new Set()
      options.radius = 600
      options.terrain = source
    }
    preset = null
    for (const key of outputs) options[key] = key === id
  }
  function toggle<T extends FeatureType | Category>(values: Set<T>, code: T) {
    const next = new Set(values)
    if (next.has(code)) next.delete(code)
    else next.add(code)
    return next
  }
  const modes = $derived([
    {
      id: 'solids' as const,
      label: $t('Import.GeometryMode.Solids', '3D context (solids)'),
      description: source === 'online'
        ? $t('Import.Flow2.Tiles', '3D Tiles (LOD2 untextured)')
        : $t('Import.GeometryMode.SolidsDesc', 'Extruded building & road masses')
    },
    {
      id: 'dxf' as const,
      label: $t('Import.GeometryMode.Dxf', '2D basemap (DXF)'),
      description: source === 'online'
        ? $t('Import.Online.GeometryMode.DxfDesc', 'Buildings, roads, and land use as one layered CAD basemap')
        : $t('Import.GeometryMode.DxfDesc', 'Lightweight CAD outlines on layers — buildings, roads, vegetation & more')
    },
    {
      id: 'ground' as const,
      label: $t('Import.GeometryMode.Ground', 'Ground / terrain (topography)'),
      description: source === 'online'
        ? gsiGround
          ? $t('Import.Online.GeometryMode.GroundDescGsi', 'Native Revit topography from GSI elevation tiles, around the project')
          : $t('Import.Online.GeometryMode.GroundDesc', 'Native Revit topography from PLATEAU terrain (Cesium Ion), around the project')
        : $t('Import.GeometryMode.GroundDesc', 'Native Revit topography from the PLATEAU DEM, at correct heights')
    }
  ])

</script>

<div class="flex flex-col gap-3" onchange={() => preset = null} role="group" aria-label={$t('Import.Flow2.Data', 'Data')}>
  <div class="grid grid-cols-2 gap-1">
    {#each presets as id}
      <button class="rounded-control border border-input px-2 py-1.5 text-small hover:bg-accent aria-pressed:border-primary aria-pressed:bg-accent" aria-pressed={preset === id} onclick={() => choosePreset(id)}>{names[id]}</button>
    {/each}
  </div>
  {#if !preset}<span class="self-start rounded-control bg-muted px-2 text-small">{$t('Import.Flow2.Custom', 'Custom')}</span>{/if}
  <div role="radiogroup" aria-labelledby="import-mode-label" class="flex flex-col gap-1">
    <span id="import-mode-label" class="text-small font-medium text-foreground">{$t('Import.GeometryMode.Title', 'Import as')}</span>
    {#each modes as mode (mode.id)}
      {@const selected = !multiple && options[mode.id]}
      <button
        type="button"
        role="radio"
        aria-checked={selected}
        class="flex items-start gap-2 rounded-control border px-2.5 py-1.5 text-left transition-colors {selected ? 'border-primary/40 bg-accent' : 'border-input bg-card hover:bg-accent'}"
        onclick={() => selectOnly(mode.id)}
      >
        <span class="mt-1 flex h-3 w-3 shrink-0 items-center justify-center rounded-full border {selected ? 'border-primary' : 'border-input'}">
          {#if selected}<span class="h-1.5 w-1.5 rounded-full bg-primary"></span>{/if}
        </span>
        <span class="min-w-0">
          <span class="block text-body font-medium {selected ? 'text-primary-text' : 'text-foreground'}">{mode.label}</span>
          <span class="block text-small text-muted-foreground">{mode.description}</span>
        </span>
      </button>
    {/each}
    <button role="radio" aria-checked={multiple} class="rounded-control border border-input px-2 py-1.5 text-left text-small aria-checked:bg-accent" onclick={() => {
      if (!multiple) { options.solids = true; options.dxf = true; preset = null }
    }}>{$t('Import.Flow2.Combine', 'Combine outputs')}</button>
  </div>
  {#if multiple}
    {#each modes as mode}
      <Checkbox label={mode.label} checked={options[mode.id]} onchange={() => { options[mode.id] = !options[mode.id]; preset = null }} />
    {/each}
  {/if}
  <Checkbox disabled checked={false} label={$t('Import.Flow2.Underground', 'Underground')} hint={$t('Import.Flow2.Later', 'Not available yet')} />
  {#if source === 'online' && !dracoAvailable}
    <p class="text-small text-warning-text">{dracoMessage || $t('Import.Online.DracoUnavailable', 'Draco mesh decoder is not available')}</p>
  {/if}

  {#if context && (solidsChoice.featureTypes || solidsChoice.geometry)}
    <SolidsOptions choice={solidsChoice} featureTypes={context.featureTypes} solidGeometries={context.solidGeometries} selectGeometry={code => { options.geometry = code; preset = null }} toggleFeatureType={code => { options.unchecked = toggle(options.unchecked, code); preset = null }} />
  {/if}

  {#if options.ground && (source === 'online' || multiple || options.terrain !== 'local')}
    <!-- Which dataset the terrain comes from. Choosing one sends nothing; only the import button does. -->
    <section aria-labelledby="ground-source-title" aria-describedby="ground-source-note" class="flex flex-col gap-1.5">
      <h2 id="ground-source-title" class="text-small font-medium text-foreground">{$t('Import.Ground.Source.Title', 'Terrain source')}</h2>
      <Segmented fill options={terrainSources} value={options.terrain} onchange={selectTerrain} label={$t('Import.Ground.Source.Title', 'Terrain source')} />
      <div id="ground-source-note" class="flex flex-col gap-1 text-small text-muted-foreground">
        {#if gsiGround}
          <p>{$t('Import.Ground.Source.GsiNote', 'Elevation tiles published by the Geospatial Information Authority of Japan (GSI), fetched around the georeferenced project. No Cesium ion account or token is needed. The heights are already elevations, so no geoid correction is applied. The result states the resolution that was used.')}</p>
          <p>{$t('Import.Ground.Source.GsiAttribution', 'Source: GSI elevation tiles, Geospatial Information Authority of Japan (国土地理院)')}</p>
        {:else if onlineGround}
          <p>{$t('Import.Ground.Source.PlateauNote', 'PLATEAU terrain streamed from Cesium ion. A Cesium ion access token is needed. Without an ion account, choose GSI elevation tiles instead.')}</p>
        {/if}
      </div>
    </section>
  {/if}

  {#if options.ground}
    <div class="flex flex-col gap-2">
      <span class="text-small font-medium text-foreground">{$t('Import.Ground.Title', 'Ground resolution')}</span>
      <Field label={$t('Import.Ground.GridSpacing', 'Grid spacing (m)')} id="ground-spacing">
        <Input id="ground-spacing" type="number" mono min="2" max="100" step="1" bind:value={options.spacing} />
      </Field>
      {#if onlineGround}
        <!-- GSI needs no ion token, and its heights are elevations already: no geoid control. -->
        {#if !gsiGround}
          <IonTokenField id="ground-ion-token" />
        {/if}
        <Field label={$t('Import.Ground.Radius', 'Radius around project (m)')} id="ground-radius">
          <Input id="ground-radius" type="number" mono min="50" max={String(maxRadius(gsiGround))} step="50" bind:value={options.radius} />
        </Field>
        {#if gsiGround}
          <p class="text-small text-muted-foreground">{$t('Import.Flow2.Cap', 'GSI radius: 50–3,000 m.')}</p>
        {:else}
          <Field label={$t('Import.Ground.GeoidOffset', 'Geoid undulation (m)')} id="ground-geoid">
            <Input id="ground-geoid" type="number" mono min="-150" max="150" step="0.1" placeholder="EGM2008" bind:value={options.geoid} />
          </Field>
          <p class="text-small text-muted-foreground">
            {$t('Import.Ground.OnlineHint', 'PLATEAU terrain is fetched around the georeferenced project. Cesium heights are ellipsoidal — local EGM2008 geoid correction is applied automatically by default. Leave blank for EGM2008, or enter a manual override in metres.')}
          </p>
        {/if}
      {:else}
        <p class="text-small text-muted-foreground">
          {$t('Import.Ground.Hint', 'Smaller spacing = more detail and more points. Requires tiles that include a dem (Relief) dataset.')}
        </p>
      {/if}
    </div>
  {/if}

  {#if options.dxf}
    <!-- What a DXF import leaves on disk, and which projects it stops for, said before the import. -->
    <section id="import-dxf-note" aria-labelledby="import-dxf-note-title" class="flex flex-col gap-1.5">
      <h2 id="import-dxf-note-title" class="text-small font-medium text-foreground">{$t('Import.Selection.Dxf.Title', 'Linked DXF files')}</h2>
      <p class="text-small text-muted-foreground">
        {source === 'online'
          ? $t('Import.Selection.Dxf.FilesGrids', 'Each selected grid is saved as a DXF file in a folder next to the project file and linked into the project. Keep that folder with the project.')
          : $t('Import.Selection.Dxf.FilesTiles', 'Each selected tile is saved as a DXF file in a folder next to the project file and linked into the project. Keep that folder with the project.')}
      </p>
      <p class="text-small text-muted-foreground">
        {$t('Import.Selection.Dxf.Requires', 'The project must be saved on this computer or a network drive. A project that is unsaved, stored in the cloud or workshared cannot keep linked files, so the import stops and the project is not changed.')}
      </p>
      <p class="text-small text-muted-foreground">
        {$t('Import.Selection.Dxf.Legacy', '2D basemaps that an earlier version imported into the project are kept. Delete them yourself if the linked files replace them.')}
      </p>
    </section>
  {/if}

  {#if source === 'online' && options.dxf}
    <div class="flex flex-col gap-1.5">
      <span class="text-small font-medium text-foreground">{$t('Import.Online.BasemapLayers', 'Basemap layers')}</span>
      {#each onlineBasemapCategoryOptions as option (option.id)}
        <Checkbox
          label={option.label}
          checked={options.categories.has(option.id)}
          disabled={(options.categories.size === 1 && options.categories.has(option.id)) || (!dracoAvailable && option.id === 'buildings' && !options.categories.has(option.id))}
          onchange={() => { options.categories = toggle(options.categories, option.id); preset = null }}
        />
      {/each}
    </div>
  {/if}

  {#if partialDxf(options, source)}
    <p class="text-small text-warning-text">{$t('Import.Flow2.Partial', 'A partial selection creates missing links but leaves existing links unchanged. Select all three layers to update existing links.')}</p>
  {/if}
</div>
