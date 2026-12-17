<!-- Stands in for LeafletMap in the PLATEAU selection tests: records what the page draws and lets a
     test click a cell. It draws nothing and loads no tiles. -->
<script lang="ts" module>
  export type MapCall = { method: string; args: unknown[] }
  export const mapCalls: MapCall[] = []
  let dispatchToPage: ((type: string, detail: unknown) => void) | null = null

  /** Fires a map event at the page, as a click on a cell does. */
  export function fireMapEvent(type: 'overlayClick' | 'overlayRectangleSelect' | 'areaClick', detail: unknown) {
    if (!dispatchToPage) throw new Error('no map is mounted')
    dispatchToPage(type, detail)
  }
</script>

<script lang="ts">
  import { createEventDispatcher, onDestroy } from 'svelte'

  const dispatch = createEventDispatcher()
  dispatchToPage = dispatch
  onDestroy(() => {
    if (dispatchToPage === dispatch) dispatchToPage = null
  })

  const record = (method: string) => (...args: unknown[]) => {
    mapCalls.push({ method, args })
  }

  export const setView = record('setView')
  export const showReferenceMarkers = record('showReferenceMarkers')
  export const clearReferenceMarkers = record('clearReferenceMarkers')
  export const showSelectableAreas = record('showSelectableAreas')
  export const clearSelectableAreas = record('clearSelectableAreas')
  export const showFeatureSelectionOverlay = record('showFeatureSelectionOverlay')
  export const clearFeatureSelectionOverlay = record('clearFeatureSelectionOverlay')
  export const showImportedOverlay = record('showImportedOverlay')
  export const clearImportedOverlay = record('clearImportedOverlay')
  export const showContextOutline = record('showContextOutline')
  export const clearContextOutline = record('clearContextOutline')
  export const showRadiusRing = record('showRadiusRing')
  export const clearRadiusRing = record('clearRadiusRing')
</script>

<div data-testid="map"></div>
