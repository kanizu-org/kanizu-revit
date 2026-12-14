import { afterEach, describe, expect, it } from 'vitest'
import {
  contextOutlineStyle,
  marqueeStyle,
  radiusRingStyle,
  referencePointStyle,
  resolveMapPalette,
  selectableAreaStyle,
  shapeHaloStyle,
  shapeStyle,
  type MapTheme
} from '../mapTokens'
import leafletMapSource from '../LeafletMap.svelte?raw'

const THEMES: MapTheme[] = ['light', 'dark']
const ACCENT = { light: '#0B7AD1', dark: '#38A8FF' }

function styleSheetTokens(tokens: Record<string, string>): CSSStyleDeclaration {
  const el = document.createElement('div')
  for (const [name, value] of Object.entries(tokens)) el.style.setProperty(name, value)
  return el.style
}

describe('map tokens', () => {
  afterEach(() => {
    document.documentElement.classList.remove('dark')
  })

  it('uses Modern Blue for every active selection in light and its dark counterpart in dark', () => {
    for (const theme of THEMES) {
      const palette = resolveMapPalette(theme)
      expect(palette.accent).toBe(ACCENT[theme])
      expect(shapeStyle(palette, 'selected').color).toBe(ACCENT[theme])
      expect(shapeStyle(palette, 'selected').fillColor).toBe(ACCENT[theme])
      expect(selectableAreaStyle(palette, true).fillColor).toBe(ACCENT[theme])
      expect(marqueeStyle(palette).color).toBe(ACCENT[theme])
    }
  })

  it('never paints a selection, candidate or marquee with the pine chrome accent', () => {
    const pine = 'hsl(168 57.4% 18.4%)'
    const palette = resolveMapPalette('light', styleSheetTokens({ '--primary': '168 57.4% 18.4%' }))
    const interaction = [
      shapeStyle(palette, 'selected'),
      shapeStyle(palette, 'suggested'),
      shapeStyle(palette, 'idle'),
      shapeHaloStyle(palette, 'selected'),
      shapeHaloStyle(palette, 'suggested'),
      selectableAreaStyle(palette, true),
      selectableAreaStyle(palette, false),
      marqueeStyle(palette)
    ]
    expect(JSON.stringify(interaction)).not.toContain(pine)
    // Pine stays where it names a thing instead of a selection: the Survey Point identity dot.
    expect(referencePointStyle(palette, 'survey').fillColor).toBe(pine)
  })

  it('reads point identity colours from the live Framed sheet tokens', () => {
    const palette = resolveMapPalette(
      'dark',
      styleSheetTokens({ '--primary': '164.7 41.3% 59.2%', '--info': '212.3 75.4% 72.9%', '--muted-foreground': '156 6% 67.1%' })
    )
    expect(referencePointStyle(palette, 'survey').fillColor).toBe('hsl(164.7 41.3% 59.2%)')
    expect(referencePointStyle(palette, 'projectBasePoint').fillColor).toBe('hsl(212.3 75.4% 72.9%)')
    expect(referencePointStyle(palette, undefined).fillColor).toBe('hsl(156 6% 67.1%)')
  })

  it('keeps the three reference point kinds distinct and ringed by the halo', () => {
    for (const theme of THEMES) {
      const palette = resolveMapPalette(theme)
      const fills = ['survey', 'projectBasePoint', undefined].map((kind) => referencePointStyle(palette, kind).fillColor)
      expect(new Set(fills).size).toBe(3)
      for (const kind of ['survey', 'projectBasePoint', undefined]) {
        const style = referencePointStyle(palette, kind)
        expect(style.color).toBe(palette.halo)
        expect(style.radius).toBeGreaterThanOrEqual(7)
        expect(style.weight).toBe(2)
      }
    }
  })

  it('separates idle, suggested and selected shapes by more than colour', () => {
    for (const theme of THEMES) {
      const palette = resolveMapPalette(theme)
      const idle = shapeStyle(palette, 'idle')
      const suggested = shapeStyle(palette, 'suggested')
      const selected = shapeStyle(palette, 'selected')

      expect(selected.dashArray).toBeUndefined()
      expect(suggested.dashArray).toBeDefined()
      expect(idle.dashArray).toBeDefined()
      expect(idle.color).not.toBe(suggested.color)
      expect(selected.weight!).toBeGreaterThan(suggested.weight!)
      expect(selected.fillOpacity!).toBeGreaterThan(suggested.fillOpacity!)
      expect(suggested.fillOpacity!).toBeGreaterThan(0)

      // Only accent strokes get a halo, and the halo is always wider than the stroke it backs.
      expect(shapeHaloStyle(palette, 'idle')).toBeNull()
      expect(shapeHaloStyle(palette, 'selected')!.weight!).toBeGreaterThan(selected.weight!)
      expect(shapeHaloStyle(palette, 'suggested')!.weight!).toBeGreaterThan(suggested.weight!)
      expect(shapeHaloStyle(palette, 'suggested')!.dashArray).toBe(suggested.dashArray)
      expect(shapeHaloStyle(palette, 'selected')!.interactive).toBe(false)
      expect(shapeHaloStyle(palette, 'selected')!.fill).toBe(false)
    }
  })

  it('keeps every clickable state filled so the whole shape or pin stays a hit target', () => {
    for (const theme of THEMES) {
      const palette = resolveMapPalette(theme)
      for (const state of ['idle', 'suggested', 'selected'] as const) {
        expect(shapeStyle(palette, state).fillOpacity!).toBeGreaterThan(0)
        expect(shapeStyle(palette, state).fill).not.toBe(false)
      }
      expect(selectableAreaStyle(palette, false).radius! + selectableAreaStyle(palette, false).weight! / 2).toBeGreaterThanOrEqual(7)
      expect(selectableAreaStyle(palette, true).radius! + selectableAreaStyle(palette, true).weight! / 2).toBeGreaterThanOrEqual(8)
      expect(selectableAreaStyle(palette, false).fillOpacity).toBe(1)
    }
  })

  it('tells a selected area pin from an idle one by fill, not only by size', () => {
    for (const theme of THEMES) {
      const palette = resolveMapPalette(theme)
      const idle = selectableAreaStyle(palette, false)
      const selected = selectableAreaStyle(palette, true)
      expect(idle.fillColor).toBe(palette.handleFill)
      expect(idle.color).toBe(palette.accent)
      expect(selected.fillColor).toBe(palette.accent)
      expect(selected.color).toBe(palette.halo)
    }
  })

  it('keeps idle linework dark in both themes because the OpenStreetMap tiles are always light', () => {
    expect(shapeStyle(resolveMapPalette('dark'), 'idle').color).toBe(shapeStyle(resolveMapPalette('light'), 'idle').color)
  })

  it('follows the .dark class when no theme is passed', () => {
    expect(resolveMapPalette().accent).toBe(ACCENT.light)
    document.documentElement.classList.add('dark')
    expect(resolveMapPalette().accent).toBe(ACCENT.dark)
  })

  it('draws the footprint and the radius ring from existing roles, unfilled and out of the pointer\'s way', () => {
    for (const theme of THEMES) {
      const palette = resolveMapPalette(theme)
      const outline = contextOutlineStyle(palette)
      const ring = radiusRingStyle(palette)

      // The footprint is the idle linework colour drawn solid, so it reads apart from dashed idle cells.
      expect(outline.color).toBe(shapeStyle(palette, 'idle').color)
      expect(outline.dashArray).toBeUndefined()
      // The ring is the marquee stroke: what a selection gesture would take in.
      expect(ring.color).toBe(marqueeStyle(palette).color)
      expect(ring.dashArray).toBe(marqueeStyle(palette).dashArray)

      for (const style of [outline, ring]) {
        expect(style.fill).toBe(false)
        expect(style.interactive).toBe(false)
      }
    }
  })

  it('leaves no raw colour literal in LeafletMap.svelte', () => {
    expect(leafletMapSource.match(/#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(\s*\d/g)).toBeNull()
  })
})
