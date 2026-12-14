import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushSync, mount, unmount } from 'svelte'
import L from 'leaflet'
import LeafletMap from '../LeafletMap.svelte'

describe('LeafletMap containment and XSS safety', () => {
  let instance: ReturnType<typeof mount> | undefined

  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    document.body.innerHTML = ''
    delete (window as unknown as { __xss?: unknown }).__xss
  })

  it('renders HTML-like strings in all tooltip paths as inert text, never as DOM elements', () => {
    const target = document.createElement('div')
    target.style.width = '600px'
    target.style.height = '400px'
    document.body.appendChild(target)

    instance = mount(LeafletMap, { target })
    flushSync()

    const mapApi = instance as unknown as {
      setMarker: (lat: number, lon: number, title?: string) => void
      showReferenceMarkers: (markers: Array<{ latitude: number; longitude: number; title?: string; kind?: string }>) => void
      showSelectableAreas: (areas: Array<{ code: string; latitude: number; longitude: number; label?: string; selected?: boolean }>) => void
      showMeshGrid: (geoJsonText: string) => void
      showFeatureSelectionOverlay: (geoJsonText: string, interactive?: boolean, fitBounds?: boolean) => void
    }

    const payload = '<img src=x onerror="window.__xss=1">'

    mapApi.setMarker(35.68, 139.76, payload)
    mapApi.showReferenceMarkers([{ latitude: 35.68, longitude: 139.76, title: payload, kind: 'survey' }])
    mapApi.showSelectableAreas([{ code: '13101', latitude: 35.68, longitude: 139.76, label: payload }])

    const polygon = {
      type: 'Polygon',
      coordinates: [[[139.75, 35.67], [139.77, 35.67], [139.77, 35.69], [139.75, 35.69], [139.75, 35.67]]]
    }
    mapApi.showMeshGrid(JSON.stringify({
      type: 'FeatureCollection',
      features: [{ type: 'Feature', properties: { meshCode: payload, isPrimary: true }, geometry: polygon }]
    }))
    mapApi.showFeatureSelectionOverlay(JSON.stringify({
      type: 'FeatureCollection',
      features: [{ type: 'Feature', properties: { featureId: 'f1', label: payload }, geometry: polygon }]
    }), true, false)

    const tooltips = Array.from(target.querySelectorAll('.leaflet-tooltip'))
    expect(tooltips.length).toBeGreaterThanOrEqual(3)
    for (const tooltip of tooltips) {
      expect(tooltip.querySelector('img')).toBeNull()
      expect(tooltip.textContent).toContain(payload)
    }

    expect((window as unknown as { __xss?: unknown }).__xss).toBeUndefined()
  })

  it('does not render clickable navigation links inside the Leaflet attribution control', () => {
    const target = document.createElement('div')
    document.body.appendChild(target)

    instance = mount(LeafletMap, { target })
    flushSync()

    const attribution = target.querySelector('.leaflet-control-attribution')
    expect(attribution).not.toBeNull()
    expect(attribution!.querySelectorAll('a')).toHaveLength(0)
    expect(attribution!.textContent).toContain('Leaflet')
    expect(attribution!.textContent).toContain('OpenStreetMap')
  })
})

describe('LeafletMap canvas colours', () => {
  let instance: ReturnType<typeof mount> | undefined

  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    document.body.innerHTML = ''
    document.documentElement.classList.remove('dark')
    vi.restoreAllMocks()
  })

  type MapApi = {
    showSelectableAreas: (areas: Array<{ code: string; latitude: number; longitude: number; selected?: boolean }>) => void
    showFeatureSelectionOverlay: (geoJsonText: string, interactive?: boolean, fitBounds?: boolean) => void
    showMeshGrid: (geoJsonText: string) => void
  }

  function mountMap(): MapApi {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(LeafletMap, { target })
    flushSync()
    return instance as unknown as MapApi
  }

  const square = (x: number) => ({
    type: 'Polygon',
    coordinates: [[[x, 35.67], [x + 0.02, 35.67], [x + 0.02, 35.69], [x, 35.69], [x, 35.67]]]
  })

  // The observer that follows the theme delivers on a microtask.
  const themeSettled = () => new Promise((resolve) => setTimeout(resolve, 0))

  it('paints the selected area pin Modern Blue and repaints it when the theme changes', async () => {
    const circleMarker = vi.spyOn(L, 'circleMarker')
    const mapApi = mountMap()

    mapApi.showSelectableAreas([
      { code: '13101', latitude: 35.68, longitude: 139.76, selected: true },
      { code: '13102', latitude: 35.67, longitude: 139.77 }
    ])

    const [selected, idle] = circleMarker.mock.results.map((result) => result.value as L.CircleMarker)
    expect(selected.options.fillColor).toBe('#0B7AD1')
    expect(idle.options.color).toBe('#0B7AD1')

    document.documentElement.classList.add('dark')
    await themeSettled()

    expect(selected.options.fillColor).toBe('#38A8FF')
    expect(idle.options.color).toBe('#38A8FF')
  })

  it('backs selected and suggested cells with a halo that never takes their clicks', () => {
    const geoJson = vi.spyOn(L, 'geoJSON')
    const mapApi = mountMap()

    mapApi.showFeatureSelectionOverlay(JSON.stringify({
      type: 'FeatureCollection',
      features: [
        { type: 'Feature', properties: { featureId: 'picked', isSelected: true }, geometry: square(139.75) },
        { type: 'Feature', properties: { featureId: 'hint', isSuggested: true }, geometry: square(139.77) },
        { type: 'Feature', properties: { featureId: 'plain' }, geometry: square(139.79) }
      ]
    }), true, false)

    const [halo, cells] = geoJson.mock.results.map((result) => result.value as L.GeoJSON)
    const haloPaths = halo.getLayers() as L.Path[]
    const cellPaths = cells.getLayers() as L.Path[]

    expect(haloPaths).toHaveLength(2)
    expect(haloPaths.every((path) => path.options.interactive === false)).toBe(true)
    expect(cellPaths).toHaveLength(3)
    expect(cellPaths.map((path) => path.options.color)).toEqual(['#0B7AD1', '#0B7AD1', cellPaths[2].options.color])
    expect(cellPaths[2].options.color).not.toBe('#0B7AD1')
    expect(cellPaths[0].options.dashArray).toBeUndefined()
    expect(cellPaths[1].options.dashArray).toBeDefined()
  })

  it('still draws an overlay that carries a point feature', () => {
    const mapApi = mountMap()

    expect(() => mapApi.showFeatureSelectionOverlay(JSON.stringify({
      type: 'FeatureCollection',
      features: [
        { type: 'Feature', properties: { featureId: 'pin', isSelected: true }, geometry: { type: 'Point', coordinates: [139.76, 35.68] } },
        { type: 'Feature', properties: { featureId: 'cell' }, geometry: square(139.75) }
      ]
    }), true, false)).not.toThrow()
  })

  it('moves the mesh highlight and its halo to the clicked cell', () => {
    const geoJson = vi.spyOn(L, 'geoJSON')
    const mapApi = mountMap()

    mapApi.showMeshGrid(JSON.stringify({
      type: 'FeatureCollection',
      features: [
        { type: 'Feature', properties: { meshCode: '5339', isPrimary: true }, geometry: square(139.75) },
        { type: 'Feature', properties: { meshCode: '5340' }, geometry: square(139.77) }
      ]
    }))

    const grid = geoJson.mock.results[0].value as L.GeoJSON
    const [primary, other] = grid.getLayers() as L.Path[]
    expect(primary.options.dashArray).toBeUndefined()
    expect(primary.options.color).toBe('#0B7AD1')

    other.fire('click', { originalEvent: new MouseEvent('click') })

    expect(other.options.dashArray).toBeUndefined()
    expect(other.options.color).toBe('#0B7AD1')
    expect(primary.options.dashArray).toBeDefined()
    const halos = geoJson.mock.results.slice(1).map((result) => result.value as L.GeoJSON)
    expect(halos.filter((layer) => layer.getLayers().length > 0 && (layer as unknown as { _map: unknown })._map)).toHaveLength(1)
  })

  type ContextApi = MapApi & {
    showContextOutline: (geoJson: object) => void
    clearContextOutline: () => void
    showRadiusRing: (latitude: number, longitude: number, radiusMeters: number) => void
    clearRadiusRing: () => void
  }
  const onMap = (layer: L.Layer) => !!(layer as unknown as { _map: unknown })._map

  it('outlines the footprint and rings the radius without taking clicks from the cells', () => {
    const geoJson = vi.spyOn(L, 'geoJSON')
    const circle = vi.spyOn(L, 'circle')
    const mapApi = mountMap() as ContextApi

    mapApi.showContextOutline({ type: 'FeatureCollection', features: [{ type: 'Feature', properties: {}, geometry: square(139.755) }] })
    mapApi.showRadiusRing(35.68, 139.76, 250)

    const outline = geoJson.mock.results[0].value as L.GeoJSON
    const [outlinePath] = outline.getLayers() as L.Path[]
    const ring = circle.mock.results[0].value as L.Circle
    expect(onMap(outline)).toBe(true)
    expect(outlinePath.options.interactive).toBe(false)
    expect(outlinePath.options.fill).toBe(false)
    expect(outlinePath.getTooltip()).toBeUndefined()
    expect(ring.getRadius()).toBe(250)
    expect(ring.options.interactive).toBe(false)
    expect(ring.options.fill).toBe(false)

    // Cells drawn afterwards stay clickable, and the context is lifted back over them.
    const outlineFront = vi.spyOn(outline, 'bringToFront')
    const ringFront = vi.spyOn(ring, 'bringToFront')
    mapApi.showFeatureSelectionOverlay(JSON.stringify({
      type: 'FeatureCollection',
      features: [{ type: 'Feature', properties: { featureId: 'cell' }, geometry: square(139.75) }]
    }), true, false)
    const cells = geoJson.mock.results[geoJson.mock.results.length - 1].value as L.GeoJSON
    expect((cells.getLayers()[0] as L.Path).options.interactive).not.toBe(false)
    expect(outlineFront).toHaveBeenCalled()
    expect(ringFront).toHaveBeenCalled()

    mapApi.clearContextOutline()
    mapApi.clearRadiusRing()
    expect(onMap(outline)).toBe(false)
    expect(onMap(ring)).toBe(false)
  })

  it('replaces the previous outline and ring instead of stacking them', () => {
    const geoJson = vi.spyOn(L, 'geoJSON')
    const circle = vi.spyOn(L, 'circle')
    const mapApi = mountMap() as ContextApi

    mapApi.showContextOutline(square(139.75))
    mapApi.showContextOutline(square(139.77))
    mapApi.showRadiusRing(35.68, 139.76, 250)
    mapApi.showRadiusRing(35.68, 139.76, 1000)

    expect(geoJson.mock.results.map((result) => onMap(result.value as L.Layer))).toEqual([false, true])
    expect(circle.mock.results.map((result) => onMap(result.value as L.Layer))).toEqual([false, true])
    expect((circle.mock.results[1].value as L.Circle).getRadius()).toBe(1000)
  })

  it('leaves the map usable when the footprint is not drawable, and draws no marker for a point in it', () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {})
    const marker = vi.spyOn(L, 'marker')
    const mapApi = mountMap() as ContextApi

    expect(() => mapApi.showContextOutline({ type: 'Nonsense' })).not.toThrow()
    expect(error).toHaveBeenCalled()
    expect(() => mapApi.showContextOutline({ type: 'GeometryCollection', geometries: [{ type: 'Point', coordinates: [139.76, 35.68] }, square(139.75)] })).not.toThrow()
    expect(marker).not.toHaveBeenCalled()
    expect(() => mapApi.showRadiusRing(Number.NaN, 139.76, 250)).not.toThrow()
    expect(() => mapApi.showRadiusRing(35.68, 139.76, 0)).not.toThrow()
    expect(() => mapApi.showFeatureSelectionOverlay(JSON.stringify({
      type: 'FeatureCollection',
      features: [{ type: 'Feature', properties: { featureId: 'cell' }, geometry: square(139.75) }]
    }), true, false)).not.toThrow()
  })
})
