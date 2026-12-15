<!-- Part of SelectStep.svelte: what a local solids import brings in, from what the host says it can do. -->
<script lang="ts">
  import { t } from '$lib/i18n'
  import { Checkbox } from '$lib/kit'
  import type { FeatureType, SolidGeometry, SolidsChoice } from '$lib/plateau/selection'

  interface Props {
    /** The effective choice; a null field is one the host offers no control for. */
    choice: SolidsChoice
    /** The categories the host can filter by, in the order to list them. */
    featureTypes: FeatureType[]
    solidGeometries: SolidGeometry[]
    selectGeometry: (geometry: SolidGeometry) => void
    toggleFeatureType: (code: FeatureType) => void
  }

  let { choice, featureTypes, solidGeometries, selectGeometry, toggleFeatureType }: Props = $props()

  const featureLabels = $derived<Record<FeatureType, string>>({
    Building: $t('Import.Selection.Feature.Building', 'Buildings'),
    Bridge: $t('Import.Selection.Feature.Bridge', 'Bridges'),
    Road: $t('Import.Selection.Feature.Road', 'Roads'),
    Sidewalk: $t('Import.Selection.Feature.Sidewalk', 'Sidewalks'),
    Vegetation: $t('Import.Selection.Feature.Vegetation', 'Vegetation'),
    LandUse: $t('Import.Selection.Feature.LandUse', 'Land use'),
    Railway: $t('Import.Selection.Feature.Railway', 'Railways'),
    WaterBody: $t('Import.Selection.Feature.WaterBody', 'Water bodies'),
    Square: $t('Import.Selection.Feature.Square', 'Squares'),
    CityFurniture: $t('Import.Selection.Feature.CityFurniture', 'City furniture')
  })

  const geometries = $derived<Record<SolidGeometry, { label: string; description: string }>>({
    LightweightExtrusion: {
      label: $t('Import.Selection.Geometry.LightweightExtrusion', 'Lightweight extrusions'),
      description: $t('Import.Selection.Geometry.LightweightExtrusionDesc', 'Fast extruded masses. The default.')
    },
    DetailedDirectShape: {
      label: $t('Import.Selection.Geometry.DetailedDirectShape', 'Detailed shapes'),
      description: $t('Import.Selection.Geometry.DetailedDirectShapeDesc', 'Faceted shapes from the detailed source surfaces. May take longer.')
    },
    LightweightMassOnRelief: {
      label: $t('Import.Selection.Geometry.LightweightMassOnRelief', 'Lightweight masses on relief'),
      description: $t('Import.Selection.Geometry.LightweightMassOnReliefDesc', 'Extruded masses placed at terrain height. Needs local terrain (DEM) data in the folder.')
    }
  })

  const noCategory = $derived(choice.featureTypes?.length === 0)
</script>

{#if choice.featureTypes}
  <fieldset class="flex min-w-0 flex-col gap-0.5" aria-describedby="import-categories-hint">
    <legend class="text-small font-medium text-foreground">{$t('Import.Selection.Options.Categories', 'Categories')}</legend>
    <div class="grid grid-cols-2 gap-x-3">
      {#each featureTypes as code (code)}
        <Checkbox label={featureLabels[code]} checked={choice.featureTypes.includes(code)} onchange={() => toggleFeatureType(code)} />
      {/each}
    </div>
    <p id="import-categories-hint" role="status" class="text-small {noCategory ? 'text-destructive-text' : 'text-muted-foreground'}">
      {noCategory
        ? $t('Import.Selection.Options.CategoriesEmpty', 'Select at least one category to import.')
        : $t('Import.Selection.Options.CategoriesHint', 'Unchecked categories are not imported. Shapes already in the model for them are left as they are.')}
    </p>
  </fieldset>
{/if}

{#if choice.geometry}
  <fieldset class="flex min-w-0 flex-col gap-1">
    <legend class="mb-1 text-small font-medium text-foreground">{$t('Import.Selection.Options.Geometry', 'Solid geometry')}</legend>
    {#each solidGeometries as code (code)}
      {@const selected = choice.geometry === code}
      <label
        class="flex cursor-pointer items-start gap-2 rounded-control border px-2.5 py-1.5 transition-colors {selected ? 'border-primary/40 bg-accent' : 'border-input bg-card hover:bg-accent'}"
      >
        <input type="radio" name="import-solid-geometry" value={code} checked={selected} class="mt-0.5 h-3.5 w-3.5 shrink-0 accent-primary" onchange={() => selectGeometry(code)} />
        <span class="min-w-0">
          <span class="block text-body font-medium {selected ? 'text-primary-text' : 'text-foreground'}">{geometries[code].label}</span>
          <span class="block text-small text-muted-foreground">{geometries[code].description}</span>
        </span>
      </label>
    {/each}
  </fieldset>
{/if}
