<!-- Part of ImportRoute.svelte. -->
<script lang="ts">
  import type { OnlineBasemapCategory, RadiusOutcome, SelectionContextStatus, SourceType } from './types'
  import { t } from '$lib/i18n'
  import { Button, Checkbox, Field, Input, Segmented } from '$lib/kit'
  import { countBuildingTiles, noSelectedGridHasBuildingTiles } from '$lib/plateau/buildingTiles'
  import { themesRead } from '$lib/plateau/coverage'
  import type { RadiusMeters } from '$lib/plateau/radius'
  import { formatFileSize, resolveSolidsChoice, type FeatureType, type SelectionContext, type SolidGeometry } from '$lib/plateau/selection'
  import AreaControl from './AreaControl.svelte'
  import BuildingTileCoverage from './BuildingTileCoverage.svelte'
  import RemovableChip from './RemovableChip.svelte'
  import SelectionReview from './SelectionReview.svelte'
  import SolidsOptions from './SolidsOptions.svelte'

  interface Props {
    activeOnlineAreas: any
    /** What the host said about the confirmed project, once it has. */
    context: SelectionContext | null
    contextStatus: SelectionContextStatus
    fmt: (template: string, ...args: (string | number)[]) => string
    folderPath: string
    geometryMode: 'solids' | 'dxf' | 'ground'
    groundGeoidOffsetMeters: number | null
    groundRadiusMeters: number
    groundSpacingMeters: number
    /** Where online terrain comes from: PLATEAU terrain on Cesium ion, or the GSI elevation tiles. */
    groundTerrainSource: 'plateau' | 'gsi'
    ionToken: string
    onlineBasemapCategories: Set<OnlineBasemapCategory>
    onlineBasemapCategoryOptions: { id: OnlineBasemapCategory; label: string; description: string }[]
    /** The project coordinate system's name: undefined while not read for this project, null when it has none. */
    projectCrs: string | null | undefined
    /** The confirmed project's title; empty while no project is confirmed. */
    projectTitle: string
    radiusMeters: RadiusMeters
    radiusOutcome: RadiusOutcome | null
    removeOnlineArea: (...args: any[]) => any
    runImport: (...args: any[]) => any
    selectGeometry: (geometry: SolidGeometry) => void
    selectWithinRadius: () => void
    selectedTiles: Set<string>
    solidGeometry: SolidGeometry | null
    source: SourceType
    /** True while the project is confirmed again before an import is sent. */
    submitting: boolean
    tiles: any[]
    toggleFeatureType: (code: FeatureType) => void
    toggleOnlineBasemapCategory: (...args: any[]) => any
    uncheckedFeatureTypes: Set<FeatureType>
  }

  let { activeOnlineAreas, context, contextStatus, fmt, folderPath, geometryMode = $bindable(), groundGeoidOffsetMeters = $bindable(), groundRadiusMeters = $bindable(), groundSpacingMeters = $bindable(), groundTerrainSource = $bindable(), ionToken = $bindable(), onlineBasemapCategories, onlineBasemapCategoryOptions, projectCrs, projectTitle, radiusMeters = $bindable(), radiusOutcome, removeOnlineArea, runImport, selectGeometry, selectWithinRadius, selectedTiles, solidGeometry, source, submitting, tiles, toggleFeatureType, toggleOnlineBasemapCategory, uncheckedFeatureTypes }: Props = $props()

  const modes = $derived([
    {
      id: 'solids' as const,
      label: $t('Import.GeometryMode.Solids', '3D context (solids)'),
      description: source === 'online'
        ? $t('Import.Online.GeometryMode.SolidsDesc', 'Online building solids from PLATEAU 3D Tiles')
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
        ? groundTerrainSource === 'gsi'
          ? $t('Import.Online.GeometryMode.GroundDescGsi', 'Native Revit topography from GSI elevation tiles, around the project')
          : $t('Import.Online.GeometryMode.GroundDesc', 'Native Revit topography from PLATEAU terrain (Cesium Ion), around the project')
        : $t('Import.GeometryMode.GroundDesc', 'Native Revit topography from the PLATEAU DEM, at correct heights')
    }
  ])

  // The solids controls belong to a local solids import only; every other output keeps its own request.
  const solidsChoice = $derived(resolveSolidsChoice(source === 'local' && geometryMode === 'solids' ? context : null, uncheckedFeatureTypes, solidGeometry))
  const onlineGround = $derived(source === 'online' && geometryMode === 'ground')
  const gsiGround = $derived(onlineGround && groundTerrainSource === 'gsi')
  const terrainSources = $derived([
    { value: 'plateau' as const, label: $t('Import.Ground.Source.Plateau', 'PLATEAU (Cesium ion)') },
    { value: 'gsi' as const, label: $t('Import.Ground.Source.Gsi', 'GSI elevation tiles') }
  ])
  const noCategory = $derived(solidsChoice.featureTypes?.length === 0)
  // Building tiles matter to online building solids only. DXF and ground keep every grid: roads and
  // water can lie where the building dataset has no tile.
  const buildingTiles = $derived(source === 'online' && geometryMode === 'solids' ? countBuildingTiles(tiles, selectedTiles) : null)
  const noBuildingTiles = $derived(!!buildingTiles && noSelectedGridHasBuildingTiles(buildingTiles))
  // The themes whose files a local import reads: the DEM for the ground, else those of the categories it sends.
  // DXF and a host with no context send no categories, which the host reads as the first six.
  const read = $derived(source === 'local' ? themesRead(geometryMode, geometryMode === 'solids' ? solidsChoice.featureTypes : null) : [])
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
    <AreaControl hasCentre={!!context?.centre} {fmt} outcome={radiusOutcome} bind:radiusMeters {selectWithinRadius} {source} status={contextStatus} />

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

  <div role="radiogroup" aria-labelledby="import-mode-label" class="flex flex-col gap-1">
    <span id="import-mode-label" class="text-small font-medium text-foreground">{$t('Import.GeometryMode.Title', 'Import as')}</span>
    {#each modes as mode (mode.id)}
      {@const selected = geometryMode === mode.id}
      <button
        type="button"
        role="radio"
        aria-checked={selected}
        class="flex items-start gap-2 rounded-control border px-2.5 py-1.5 text-left transition-colors {selected ? 'border-primary/40 bg-accent' : 'border-input bg-card hover:bg-accent'}"
        onclick={() => (geometryMode = mode.id)}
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
  </div>

  {#if context && (solidsChoice.featureTypes || solidsChoice.geometry)}
    <SolidsOptions choice={solidsChoice} featureTypes={context.featureTypes} solidGeometries={context.solidGeometries} {selectGeometry} {toggleFeatureType} />
  {/if}

  {#if buildingTiles}
    <BuildingTileCoverage blocked={noBuildingTiles} counts={buildingTiles} {fmt} />
  {/if}

  {#if onlineGround}
    <!-- Which dataset the terrain comes from. Choosing one sends nothing; only the import button does. -->
    <section aria-labelledby="ground-source-title" aria-describedby="ground-source-note" class="flex flex-col gap-1.5">
      <h2 id="ground-source-title" class="text-small font-medium text-foreground">{$t('Import.Ground.Source.Title', 'Terrain source')}</h2>
      <Segmented fill options={terrainSources} bind:value={groundTerrainSource} label={$t('Import.Ground.Source.Title', 'Terrain source')} />
      <div id="ground-source-note" class="flex flex-col gap-1 text-small text-muted-foreground">
        {#if gsiGround}
          <p>{$t('Import.Ground.Source.GsiNote', 'Elevation tiles published by the Geospatial Information Authority of Japan (GSI), fetched around the georeferenced project. No Cesium ion account or token is needed. The heights are already elevations, so no geoid correction is applied. The result states the resolution that was used.')}</p>
          <p>{$t('Import.Ground.Source.GsiAttribution', 'Source: GSI elevation tiles, Geospatial Information Authority of Japan (国土地理院)')}</p>
        {:else}
          <p>{$t('Import.Ground.Source.PlateauNote', 'PLATEAU terrain streamed from Cesium ion. A Cesium ion access token is needed. Without an ion account, choose GSI elevation tiles instead.')}</p>
        {/if}
      </div>
    </section>
  {/if}

  {#if geometryMode === 'ground'}
    <div class="flex flex-col gap-2">
      <span class="text-small font-medium text-foreground">{$t('Import.Ground.Title', 'Ground resolution')}</span>
      <Field label={$t('Import.Ground.GridSpacing', 'Grid spacing (m)')} id="ground-spacing">
        <Input id="ground-spacing" type="number" mono min="2" max="100" step="1" bind:value={groundSpacingMeters} />
      </Field>
      {#if source === 'online'}
        <!-- GSI needs no ion token, and its heights are elevations already: no geoid control. -->
        {#if !gsiGround}
          <Field label={$t('Import.Osm.TokenLabel', 'Cesium Ion Access Token')} id="ground-ion-token" hint={$t('Import.Osm.TokenHelp', 'Get a free token at ion.cesium.com')}>
            <Input id="ground-ion-token" type="password" mono bind:value={ionToken} placeholder={$t('Import.Osm.TokenPlaceholder', 'Paste your Cesium Ion token...')} />
          </Field>
        {/if}
        <Field label={$t('Import.Ground.Radius', 'Radius around project (m)')} id="ground-radius">
          <Input id="ground-radius" type="number" mono min="100" max="5000" step="50" bind:value={groundRadiusMeters} />
        </Field>
        {#if !gsiGround}
          <Field label={$t('Import.Ground.GeoidOffset', 'Geoid undulation (m)')} id="ground-geoid">
            <Input id="ground-geoid" type="number" mono min="-150" max="150" step="0.1" placeholder="EGM2008" bind:value={groundGeoidOffsetMeters} />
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

  {#if geometryMode === 'dxf'}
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

  {#if source === 'online' && geometryMode === 'dxf'}
    <div class="flex flex-col gap-1.5">
      <span class="text-small font-medium text-foreground">{$t('Import.Online.BasemapLayers', 'Basemap layers')}</span>
      {#each onlineBasemapCategoryOptions as option (option.id)}
        <Checkbox
          label={option.label}
          hint={option.description}
          checked={onlineBasemapCategories.has(option.id)}
          disabled={onlineBasemapCategories.size === 1 && onlineBasemapCategories.has(option.id)}
          onchange={() => toggleOnlineBasemapCategory(option.id)}
        />
      {/each}
    </div>
  {/if}

  {#if !onlineGround}
    <SelectionReview {fmt} ground={geometryMode === 'ground'} {read} {selectedTiles} {source} {tiles} />
  {/if}

  <Button
    variant="primary"
    size="lg"
    class="w-full"
    icon="download"
    busy={submitting}
    aria-describedby={geometryMode === 'dxf' ? 'import-dxf-note' : noBuildingTiles ? 'import-building-tiles-blocked' : undefined}
    onclick={runImport}
    disabled={(selectedTiles.size === 0 && !onlineGround) || (source === 'online' && geometryMode === 'dxf' && onlineBasemapCategories.size === 0) || noCategory || noBuildingTiles}
  >
    {#if geometryMode === 'ground'}
      {$t('Import.Button.ImportGround', 'Import Ground')}
    {:else if source === 'online'}
      {geometryMode === 'dxf' ? $t('Import.Online.ImportDxf', 'Import 2D Basemap') : $t('Import.Online.ImportSelectedGrids', 'Import Selected Grids')}
    {:else}
      {geometryMode === 'dxf' ? $t('Import.Button.ImportDxf', 'Import 2D Basemap') : $t('Import.Button.Import', 'Import Selected Tiles')}
    {/if}
  </Button>
</div>
