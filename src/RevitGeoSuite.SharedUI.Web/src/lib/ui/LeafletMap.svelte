<script lang="ts">
  import { onMount, onDestroy } from 'svelte'
  import { createEventDispatcher } from 'svelte'
  import L from 'leaflet'
  import 'leaflet/dist/leaflet.css'
  import markerIcon2x from 'leaflet/dist/images/marker-icon-2x.png'
  import markerIcon from 'leaflet/dist/images/marker-icon.png'
  import markerShadow from 'leaflet/dist/images/marker-shadow.png'
  import { mapCursor } from '$lib/shell/cursor'
  import {
    contextOutlineStyle,
    importedShapeStyle,
    marqueeStyle,
    radiusRingStyle,
    referencePointStyle,
    resolveMapPalette,
    selectableAreaStyle,
    shapeHaloStyle,
    shapeStyle,
    type MapPalette,
    type ShapeState
  } from './mapTokens'

  // Leaflet's default marker resolves its icon PNGs relative to the source CSS, which breaks under
  // Vite bundling + the WebView2 virtual host (markers render as a broken image). Drop Leaflet's
  // path-prefixing override and point the default icon at the bundled asset URLs instead.
  delete (L.Icon.Default.prototype as unknown as { _getIconUrl?: unknown })._getIconUrl
  L.Icon.Default.mergeOptions({
    iconRetinaUrl: markerIcon2x,
    iconUrl: markerIcon,
    shadowUrl: markerShadow
  })

  const dispatch = createEventDispatcher<{
    pointSelected: { lat: number; lon: number }
    overlayClick: { featureId: string }
    overlayRectangleSelect: { featureIds: string[] }
    areaClick: { code: string }
  }>()

  let mapContainer: HTMLDivElement
  let map: L.Map | null = null
  let marker: L.Marker | null = null
  let referenceMarkerLayer: L.LayerGroup | null = null
  let meshGridLayer: L.GeoJSON | null = null
  let selectedMeshLayer: L.Layer | null = null
  let selectedMeshHalo: L.GeoJSON | null = null
  let featureSelectionLayer: L.GeoJSON | null = null
  let featureSelectionHalo: L.GeoJSON | null = null
  let selectableAreaLayer: L.FeatureGroup | null = null
  let contextOutlineLayer: L.GeoJSON | null = null
  let importedLayer: L.GeoJSON | null = null
  let radiusRingLayer: L.Circle | null = null
  let featureSelectionInteractive = false
  let rectangleStart: L.LatLng | null = null
  let rectangleLayer: L.Rectangle | null = null

  // Leaflet takes literal colours, so every overlay remembers how to derive its style from the
  // palette and is repainted when the theme class on <html> changes.
  let palette = resolveMapPalette()
  const themedStyles = new WeakMap<L.Layer, (palette: MapPalette) => L.PathOptions>()
  let themeObserver: MutationObserver | null = null

  // GeoJSON from the host may carry point features, which Leaflet draws as icons without a style.
  function paint<T extends L.Layer>(layer: T, style: (palette: MapPalette) => L.PathOptions): T {
    if (typeof (layer as unknown as L.Path).setStyle !== 'function') return layer
    themedStyles.set(layer, style)
    ;(layer as unknown as L.Path).setStyle(style(palette))
    return layer
  }

  function repaint() {
    palette = resolveMapPalette()
    map?.eachLayer((layer) => {
      const style = themedStyles.get(layer)
      if (style) (layer as L.Path).setStyle(style(palette))
    })
  }

  onMount(() => {
    initMap()
    themeObserver = new MutationObserver(repaint)
    themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['class'] })
  })

  onDestroy(() => {
    themeObserver?.disconnect()
    mapCursor.set(null)
    if (map) {
      map.remove()
      map = null
    }
  })

  // Leaflet's bindTooltip(string) assigns innerHTML. Wrapping every label in a DOM element with
  // textContent ensures untrusted catalog, mesh, or file metadata is always rendered as inert text.
  function createTextTooltipContent(text: string): HTMLElement {
    const el = document.createElement('span')
    el.textContent = text
    return el
  }

  function initMap() {
    if (!mapContainer) return

    // Disable Leaflet's default clickable attribution prefix so clicking it cannot navigate the
    // embedded WebView2 shell away from the local virtual host.
    map = L.map(mapContainer, { zoomControl: true, attributionControl: false }).setView([35.681236, 139.767125], 11)
    L.control.attribution({ prefix: 'Leaflet' }).addTo(map)
    
    L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
      maxZoom: 19,
      attribution: '&copy; OpenStreetMap contributors'
    }).addTo(map)

    map.on('click', handleMapClick)
    map.on('mousedown', handleRectangleStart)
    map.on('mousemove', handleRectangleMove)
    map.on('mouseup', handleRectangleEnd)
    // The status bar shows the latitude and longitude under the pointer.
    map.on('mousemove', (event: L.LeafletMouseEvent) => mapCursor.set({ lat: event.latlng.lat, lon: event.latlng.lng }))
    map.on('mouseout', () => mapCursor.set(null))
  }

  function handleMapClick(event: L.LeafletMouseEvent) {
    if (!map) return

    // Shift+drag is reserved for rectangle selection over an interactive overlay.
    if ((event.originalEvent as MouseEvent | undefined)?.shiftKey) return

    const { lat, lng } = event.latlng

    if (marker) {
      marker.setLatLng([lat, lng])
    } else {
      marker = L.marker([lat, lng]).addTo(map)
    }

    dispatch('pointSelected', { lat, lon: lng })
  }

  export function setView(lat: number, lon: number, zoom?: number) {
    if (!map) return
    map.setView([lat, lon], zoom ?? map.getZoom())
  }

  export function setMarker(lat: number, lon: number, title?: string) {
    if (!map) return

    if (!marker) {
      marker = L.marker([lat, lon]).addTo(map)
    } else {
      marker.setLatLng([lat, lon])
    }

    if (title) {
      marker.bindTooltip(createTextTooltipContent(title), {
        direction: 'top',
        offset: [0, -8],
        opacity: 0.92
      })
    } else if (marker.getTooltip()) {
      marker.unbindTooltip()
    }
  }

  export function clearMarker() {
    if (marker) {
      marker.remove()
      marker = null
    }
  }

  export function showReferenceMarkers(markers: Array<{ latitude: number; longitude: number; title?: string; kind?: string }>) {
    if (!map) return

    clearReferenceMarkers()
    if (markers.length === 0) return

    referenceMarkerLayer = L.layerGroup().addTo(map)
    
    markers.forEach(markerInfo => {
      if (!Number.isFinite(markerInfo.latitude) || !Number.isFinite(markerInfo.longitude)) return

      const circleMarker = paint(
        L.circleMarker([markerInfo.latitude, markerInfo.longitude]),
        (p) => referencePointStyle(p, markerInfo.kind)
      ).addTo(referenceMarkerLayer!)

      if (markerInfo.title) {
        circleMarker.bindTooltip(createTextTooltipContent(markerInfo.title), {
          permanent: true,
          direction: 'top',
          offset: [0, -10],
          opacity: 0.92,
          className: 'context-marker-label'
        })
      }
    })
  }

  export function clearReferenceMarkers() {
    if (referenceMarkerLayer) {
      referenceMarkerLayer.remove()
      referenceMarkerLayer = null
    }
  }

  // Clickable municipality pins for the PLATEAU Online browse step. Kept in their own FeatureGroup
  // so they don't collide with the grid-cell overlay (featureSelectionLayer).
  export function showSelectableAreas(
    areas: Array<{ code: string; latitude: number; longitude: number; label?: string; selected?: boolean }>
  ) {
    if (!map) return

    clearSelectableAreas()
    if (areas.length === 0) return

    const group = L.featureGroup()
    areas.forEach(area => {
      if (!Number.isFinite(area.latitude) || !Number.isFinite(area.longitude)) return

      const circleMarker = paint(L.circleMarker([area.latitude, area.longitude]), (p) => selectableAreaStyle(p, area.selected))
      if (area.label) {
        circleMarker.bindTooltip(createTextTooltipContent(area.label), { direction: 'top', offset: [0, -6], opacity: 0.92 })
      }
      circleMarker.on('click', (event) => {
        L.DomEvent.stop(event)
        dispatch('areaClick', { code: area.code })
      })
      circleMarker.addTo(group)
    })

    selectableAreaLayer = group.addTo(map)

    const bounds = group.getBounds()
    if (bounds.isValid()) {
      map.fitBounds(bounds, { padding: [30, 30], maxZoom: 10 })
    }
  }

  export function clearSelectableAreas() {
    if (selectableAreaLayer) {
      selectableAreaLayer.remove()
      selectableAreaLayer = null
    }
  }

  export function showMeshGrid(geoJsonText: string) {
    if (!map || !geoJsonText) return

    clearMeshGrid()

    let geoJson: any
    try {
      geoJson = JSON.parse(geoJsonText)
    } catch {
      console.error('Mesh grid overlay could not be parsed')
      return
    }

    meshGridLayer = L.geoJSON(geoJson, {
      onEachFeature: (feature, layer) => {
        paint(layer, (p) => shapeStyle(p, meshState(feature)))

        const meshCode = feature?.properties?.meshCode || ''
        const isPrimary = !!feature?.properties?.isPrimary
        
        if (meshCode) {
          layer.bindTooltip(createTextTooltipContent(String(meshCode)), {
            permanent: true,
            direction: 'center',
            className: 'mesh-code-label'
          })
        }

        layer.on('click', (event) => {
          L.DomEvent.stop(event)
          highlightMeshLayer(layer)
        })

        if (isPrimary) {
          selectedMeshLayer = layer
        }
      }
    }).addTo(map)

    if (selectedMeshLayer) {
      highlightMeshLayer(selectedMeshLayer)
    }
  }

  export function clearMeshGrid() {
    if (meshGridLayer) {
      meshGridLayer.remove()
      meshGridLayer = null
    }
    selectedMeshHalo?.remove()
    selectedMeshHalo = null
    selectedMeshLayer = null
  }

  // The mesh under the point is the candidate until a mesh is clicked.
  function meshState(feature: any): ShapeState {
    return feature?.properties?.isPrimary ? 'suggested' : 'idle'
  }

  // Draws the halo strokes for the features that have one, under the outlines added after it.
  function addHalo(geoJson: any, stateOf: (feature: any) => ShapeState): L.GeoJSON {
    return L.geoJSON(geoJson, {
      filter: (feature) => stateOf(feature) !== 'idle',
      onEachFeature: (feature, layer) => {
        paint(layer, (p) => shapeHaloStyle(p, stateOf(feature)) ?? {})
      }
    }).addTo(map!)
  }

  function highlightMeshLayer(layer: any) {
    if (!layer) return

    if (selectedMeshLayer && selectedMeshLayer !== layer) {
      const previous = (selectedMeshLayer as any).feature
      paint(selectedMeshLayer, (p) => shapeStyle(p, meshState(previous)))
    }

    selectedMeshLayer = layer
    selectedMeshHalo?.remove()
    selectedMeshHalo = addHalo(layer.feature, () => 'selected')
    paint(layer, (p) => shapeStyle(p, 'selected'))

    if (layer.bringToFront) {
      layer.bringToFront()
    }
  }

  // Interactive selection overlay shared by the georeference grid picker and the import tile picker.
  // Features carry `featureId`/`tileId`, plus `isSelected`/`isSuggested` flags that drive styling.
  export function showFeatureSelectionOverlay(geoJsonText: string, interactive = false, fitBounds = false) {
    if (!map || !geoJsonText) return

    clearFeatureSelectionOverlay()
    featureSelectionInteractive = interactive

    let geoJson: any
    try {
      geoJson = JSON.parse(geoJsonText)
    } catch {
      console.error('Feature selection overlay could not be parsed')
      return
    }

    featureSelectionHalo = addHalo(geoJson, featureSelectionState)
    featureSelectionLayer = L.geoJSON(geoJson, {
      onEachFeature: (feature, layer) => {
        paint(layer, (p) => shapeStyle(p, featureSelectionState(feature)))

        const props = feature?.properties ?? {}
        const featureId = String(props.featureId ?? props.tileId ?? '')
        const label = String(props.label ?? featureId)

        if (featureId) {
          layer.bindTooltip(createTextTooltipContent(label), {
            permanent: true,
            direction: 'center',
            className: 'mesh-code-label'
          })
        }

        if (interactive && featureId) {
          layer.on('click', (event) => {
            L.DomEvent.stop(event)
            dispatch('overlayClick', { featureId })
          })
        }
      }
    }).addTo(map)

    if (fitBounds) {
      const bounds = featureSelectionLayer.getBounds()
      if (bounds.isValid()) {
        map.fitBounds(bounds, { padding: [40, 40] })
      }
    }

    raiseContextLayers()
  }

  // The footprint and the radius ring are drawn over the cells so they stay readable, but neither
  // takes the pointer: every click still reaches the cell under it.
  function raiseContextLayers() {
    importedLayer?.bringToFront()
    contextOutlineLayer?.bringToFront()
    radiusRingLayer?.bringToFront()
  }

  /** Outlines the model's own footprint. It is context only: no tooltip, no clicks, no fitting. */
  export function showContextOutline(geoJson: object) {
    if (!map) return

    clearContextOutline()
    try {
      contextOutlineLayer = L.geoJSON(geoJson as Parameters<typeof L.geoJSON>[0], {
        interactive: false,
        // An outline has no points to show; Leaflet would draw each one as a marker icon.
        pointToLayer: (_feature, latlng) => L.circleMarker(latlng, { radius: 0, stroke: false, fill: false, interactive: false }),
        onEachFeature: (_feature, layer) => {
          if (!(layer instanceof L.CircleMarker)) paint(layer, contextOutlineStyle)
        }
      }).addTo(map)
    } catch {
      contextOutlineLayer = null
      console.error('Context outline could not be drawn')
    }
    raiseContextLayers()
  }

  export function showImportedOverlay(geoJson: object) {
    clearImportedOverlay()
    if (!map) return
    importedLayer = L.geoJSON(geoJson as Parameters<typeof L.geoJSON>[0], {
      interactive: false,
      onEachFeature: (_, layer) => paint(layer, importedShapeStyle)
    }).addTo(map)
    raiseContextLayers()
  }

  export function clearImportedOverlay() {
    importedLayer?.remove()
    importedLayer = null
  }

  export function clearContextOutline() {
    contextOutlineLayer?.remove()
    contextOutlineLayer = null
  }

  /** Rings the area a radius action selects within. A preview only: it selects nothing. */
  export function showRadiusRing(latitude: number, longitude: number, radiusMeters: number) {
    if (!map) return

    clearRadiusRing()
    if (!Number.isFinite(latitude) || !Number.isFinite(longitude) || !Number.isFinite(radiusMeters) || radiusMeters <= 0) return

    radiusRingLayer = paint(L.circle([latitude, longitude], { radius: radiusMeters, interactive: false }), radiusRingStyle).addTo(map)
    raiseContextLayers()
  }

  export function clearRadiusRing() {
    radiusRingLayer?.remove()
    radiusRingLayer = null
  }

  export function clearFeatureSelectionOverlay() {
    if (featureSelectionLayer) {
      featureSelectionLayer.remove()
      featureSelectionLayer = null
    }
    featureSelectionHalo?.remove()
    featureSelectionHalo = null
    featureSelectionInteractive = false
  }

  function featureSelectionState(feature: any): ShapeState {
    const props = feature?.properties ?? {}
    if (props.isSelected) return 'selected'
    if (props.isSuggested) return 'suggested'
    return 'idle'
  }

  function handleRectangleStart(event: L.LeafletMouseEvent) {
    if (!map || !featureSelectionInteractive) return
    if (!(event.originalEvent as MouseEvent | undefined)?.shiftKey) return

    rectangleStart = event.latlng
    map.dragging.disable()
  }

  function handleRectangleMove(event: L.LeafletMouseEvent) {
    if (!map || !rectangleStart) return

    const bounds = L.latLngBounds(rectangleStart, event.latlng)
    if (rectangleLayer) {
      rectangleLayer.setBounds(bounds)
    } else {
      rectangleLayer = paint(L.rectangle(bounds), marqueeStyle).addTo(map)
    }
  }

  function handleRectangleEnd(event: L.LeafletMouseEvent) {
    if (!map || !rectangleStart) return

    const bounds = L.latLngBounds(rectangleStart, event.latlng)
    rectangleStart = null

    if (rectangleLayer) {
      rectangleLayer.remove()
      rectangleLayer = null
    }
    map.dragging.enable()

    if (!featureSelectionLayer) return

    const featureIds: string[] = []
    featureSelectionLayer.eachLayer((layer: any) => {
      const props = layer.feature?.properties ?? {}
      const featureId = String(props.featureId ?? props.tileId ?? '')
      const layerBounds = typeof layer.getBounds === 'function' ? layer.getBounds() : null
      if (featureId && layerBounds && bounds.intersects(layerBounds)) {
        featureIds.push(featureId)
      }
    })

    if (featureIds.length > 0) {
      dispatch('overlayRectangleSelect', { featureIds })
    }
  }
</script>

<div bind:this={mapContainer} class="w-full h-full bg-muted"></div>

<style>
  /* Leaflet chrome colors are themed via the --map-* CSS variables defined in app.css.
     Light values in :root, dark values in .dark. The map tiles themselves are always
     OpenStreetMap; only the overlays/tooltips/controls get themed. Overlay colours come
     from mapTokens.ts. */
  :global(.context-marker-label) {
    background: var(--map-tooltip-bg);
    border: 1px solid var(--map-tooltip-border);
    border-radius: 4px;
    color: var(--map-tooltip-text);
    font-size: 11px;
    font-weight: 600;
    padding: 2px 6px;
    box-shadow: none;
  }

  :global(.mesh-code-label) {
    background: var(--map-tooltip-bg);
    border: 1px solid var(--map-tooltip-border);
    border-radius: 4px;
    color: var(--map-tooltip-text);
    font-size: 11px;
    font-weight: 600;
    padding: 2px 6px;
    box-shadow: none;
  }

  :global(.leaflet-container) {
    background: var(--map-bg);
    font-family: inherit;
  }

  :global(.leaflet-control-zoom a) {
    background: var(--map-control-bg) !important;
    color: var(--map-control-text) !important;
    border-color: var(--map-control-border) !important;
  }

  :global(.leaflet-control-zoom a:hover) {
    background: var(--map-control-border) !important;
  }

  :global(.leaflet-control-attribution) {
    background: var(--map-tooltip-bg) !important;
    color: var(--map-control-text) !important;
  }

  :global(.leaflet-control-attribution a) {
    color: var(--map-accent) !important;
  }
</style>
