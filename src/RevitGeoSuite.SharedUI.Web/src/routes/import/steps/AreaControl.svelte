<!-- Part of AreaStep.svelte: selects whole grids by a radius around the project, only when asked. -->
<script lang="ts">
  import type { RadiusOutcome, SelectionContextStatus, SourceType } from './types'
  import { t } from '$lib/i18n'
  import { Button, Segmented, Input, Field } from '$lib/kit'
  import { maxRadius, validRadius, RADIUS_CHOICES_METERS, type RadiusMeters } from '$lib/plateau/radius'

  interface Props {
    /** Whether the host reported a project location for this project. */
    hasCentre: boolean
    gsi: boolean
    fmt: (template: string, ...args: (string | number)[]) => string
    outcome: RadiusOutcome | null
    radiusMeters: RadiusMeters
    selectWithinRadius: () => void
    source: SourceType
    status: SelectionContextStatus
  }

  let { hasCentre, gsi, fmt, outcome, radiusMeters = $bindable(), selectWithinRadius, source, status }: Props = $props()

  const distance = (meters: number) => (meters >= 1000 ? `${meters / 1000} km` : `${meters} m`)
  const usable = $derived(status === 'ready' && hasCentre)
  // The host answered and knows no location: that is set in Coordinates.
  const noLocation = $derived(status === 'ready' && !hasCentre)
  const grids = $derived(source === 'online')

  const options = $derived(RADIUS_CHOICES_METERS.map((meters) => ({ value: meters, label: distance(meters), disabled: !usable })))

  // Why the radius cannot be used, in place of how it works.
  const help = $derived.by(() => {
    if (usable) {
      return grids
        ? $t('Import.Selection.Area.HelpGrids', 'Selects every grid the circle touches, as whole grids, and replaces the current selection. Click grids on the map to add or remove them.')
        : $t('Import.Selection.Area.HelpTiles', 'Selects every tile the circle touches, as whole tiles, and replaces the current selection. Click tiles on the map to add or remove them.')
    }
    if (status === 'loading') return $t('Import.Selection.Area.Reading', 'Reading the project location…')
    if (status === 'ready') return $t('Import.Selection.Area.NoLocation', 'This project has no confirmed location, so the radius cannot be used. Pick on the map instead.')
    if (status === 'unavailable') return $t('Import.Selection.Area.Unavailable', 'The project location could not be read, so the radius cannot be used. Pick on the map instead.')
    return $t('Import.Selection.Area.NoProject', 'No project is confirmed, so the radius cannot be used. Pick on the map instead.')
  })

  const result = $derived.by(() => {
    if (!usable || !outcome || outcome.radiusMeters !== radiusMeters) return ''
    if (outcome.count === 0) {
      return fmt(
        grids
          ? $t('Import.Selection.Area.NoneGrids', 'No grid touches the {0} circle around the project base point. Pick grids on the map.')
          : $t('Import.Selection.Area.NoneTiles', 'No tile touches the {0} circle around the project base point. Pick tiles on the map.'),
        distance(outcome.radiusMeters)
      )
    }
    return fmt(
      grids
        ? $t('Import.Selection.Area.OutcomeGrids', 'The {0} circle touches {1} of {2} grids.')
        : $t('Import.Selection.Area.OutcomeTiles', 'The {0} circle touches {1} of {2} tiles.'),
      distance(outcome.radiusMeters),
      outcome.count,
      outcome.total
    )
  })
</script>

<section aria-labelledby="import-area-title" class="flex flex-col gap-1.5">
  <h2 id="import-area-title" class="text-small font-medium text-foreground">{$t('Import.Selection.Area.Title', 'Select by radius')}</h2>
  <span class="text-small text-muted-foreground">{$t('Import.Selection.Area.RadiusLabel', 'Radius around the project base point')}</span>
  <Segmented fill {options} bind:value={radiusMeters} label={$t('Import.Selection.Area.RadiusLabel', 'Radius around the project base point')} />
  <Field id="area-radius" label={$t('Import.Flow2.Radius', 'Custom radius (m)')}>
    <Input id="area-radius" type="number" min="50" max={String(maxRadius(gsi))} disabled={!usable} bind:value={radiusMeters} />
  </Field>
  <Button class="w-full" icon="crosshair" disabled={!usable || !validRadius(radiusMeters, gsi)} aria-describedby="import-area-help" onclick={selectWithinRadius}>
    {fmt($t('Import.Selection.Area.Action', 'Select within {0}'), distance(radiusMeters))}
  </Button>
  <p id="import-area-help" class="text-small text-muted-foreground">{help}</p>
  {#if noLocation}
    <Button size="sm" icon="map-pin" class="self-start" onclick={() => (window.location.hash = '/georeference')}>{$t('Import.Context.Crs.Open', 'Open Coordinates')}</Button>
  {/if}
  <p role="status" class="text-small font-medium text-foreground empty:hidden">{result}</p>
</section>
