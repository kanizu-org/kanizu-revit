import type { CircleMarkerOptions, PathOptions } from 'leaflet'

// Map colours, adapted from Kanizu docs/design/tokens.css (commit 2bf2a05f) for Leaflet, which
// takes literal colours instead of CSS variables. Two accents never mix: Modern Blue marks what
// the pointer selects or may select on the map, and pine stays on the chrome around it.

export type MapTheme = 'light' | 'dark'
export type ShapeState = 'idle' | 'suggested' | 'selected'

export interface MapPalette {
  /** --canvas-accent: selection, candidates, pins that can be picked, the marquee. */
  accent: string
  /** --canvas-wash and --canvas-hover-wash alphas. */
  wash: number
  hoverWash: number
  /** --canvas-halo: backs accent strokes and rings points so they hold on any tile. */
  halo: string
  haloOpacity: number
  /** Fill of a pin that can be picked but is not. */
  handleFill: string
  /** Idle linework. */
  line: string
  lineOpacity: number
  /** Point identities, matching the dots on the inspector's point cards. */
  surveyPoint: string
  projectBasePoint: string
  neutralPoint: string
}

type CanvasTokens = Pick<MapPalette, 'accent' | 'wash' | 'hoverWash' | 'halo' | 'haloOpacity' | 'handleFill'>

const CANVAS: Record<MapTheme, CanvasTokens> = {
  light: { accent: '#0B7AD1', wash: 0.1, hoverWash: 0.05, halo: '#FFFFFF', haloOpacity: 0.9, handleFill: '#FFFFFF' },
  dark: { accent: '#38A8FF', wash: 0.13, hoverWash: 0.06, halo: '#0E1312', haloOpacity: 0.92, handleFill: '#15201E' }
}

// The OpenStreetMap tiles stay light in the dark theme, so idle linework keeps the light
// --canvas-shell value in both: the dark value is drawn for a dark ground and vanishes on them.
const LINE = { line: '#3A4C4F', lineOpacity: 0.72 }

// Used only when the Framed sheet is not loaded (unit tests).
const POINT_FALLBACK: Record<MapTheme, Pick<MapPalette, 'surveyPoint' | 'projectBasePoint' | 'neutralPoint'>> = {
  light: { surveyPoint: '#144A3F', projectBasePoint: '#2563A8', neutralPoint: '#505A56' },
  dark: { surveyPoint: '#6CC2AC', projectBasePoint: '#86B6EE', neutralPoint: '#A6B0AC' }
}

// tokens.css canvas geometry, in px.
const SELECTED_WIDTH = 2
const SELECTED_HALO_WIDTH = 3.5
const CANDIDATE_WIDTH = 1.5
const CANDIDATE_HALO_WIDTH = 3
const IDLE_WIDTH = 1.5
const DASH = '6 4'

// The token washes are tuned for the flat --canvas-bg. Raster tiles are busier, so fills double.
const RASTER_WASH = 2

type TokenSource = Pick<CSSStyleDeclaration, 'getPropertyValue'>

export function resolveMapPalette(theme?: MapTheme, tokens?: TokenSource): MapPalette {
  const hasDocument = typeof document !== 'undefined'
  const resolved = theme ?? (hasDocument && document.documentElement.classList.contains('dark') ? 'dark' : 'light')
  const source = tokens ?? (hasDocument ? getComputedStyle(document.documentElement) : undefined)
  const fallback = POINT_FALLBACK[resolved]

  // The Framed sheet stores colours as HSL triplets.
  const read = (name: string, otherwise: string) => {
    const triplet = source?.getPropertyValue(name).trim()
    return triplet ? `hsl(${triplet})` : otherwise
  }

  return {
    ...CANVAS[resolved],
    ...LINE,
    surveyPoint: read('--primary', fallback.surveyPoint),
    projectBasePoint: read('--info', fallback.projectBasePoint),
    neutralPoint: read('--muted-foreground', fallback.neutralPoint)
  }
}

/** Survey Point, Project Base Point or any other reference point, ringed by the halo. */
export function referencePointStyle(palette: MapPalette, kind?: string): CircleMarkerOptions {
  const ring = { color: palette.halo, weight: 2, fillOpacity: 1 }
  if (kind === 'survey') return { ...ring, radius: 8, fillColor: palette.surveyPoint }
  if (kind === 'projectBasePoint') return { ...ring, radius: 8, fillColor: palette.projectBasePoint }
  return { ...ring, radius: 7, fillColor: palette.neutralPoint }
}

/** A pin that can be picked: hollow with an accent ring until picked, then solid accent. */
export function selectableAreaStyle(palette: MapPalette, selected?: boolean): CircleMarkerOptions {
  return selected
    ? { radius: 7, color: palette.halo, weight: 2, fillColor: palette.accent, fillOpacity: 1 }
    : { radius: 6, color: palette.accent, weight: 2, fillColor: palette.handleFill, fillOpacity: 1 }
}

/** Grid cells, tiles and meshes. Every state keeps a fill so the whole shape takes clicks. */
export function shapeStyle(palette: MapPalette, state: ShapeState): PathOptions {
  if (state === 'selected') {
    return {
      color: palette.accent,
      weight: SELECTED_WIDTH,
      opacity: 1,
      dashArray: undefined,
      fillColor: palette.accent,
      fillOpacity: palette.wash * RASTER_WASH
    }
  }
  if (state === 'suggested') {
    return {
      color: palette.accent,
      weight: CANDIDATE_WIDTH,
      opacity: 1,
      dashArray: DASH,
      fillColor: palette.accent,
      fillOpacity: palette.hoverWash * RASTER_WASH
    }
  }
  return {
    color: palette.line,
    weight: IDLE_WIDTH,
    opacity: palette.lineOpacity,
    dashArray: DASH,
    fillColor: palette.line,
    fillOpacity: 0.08
  }
}

/** The stroke drawn under an accent outline, or null for a state that has none. */
export function shapeHaloStyle(palette: MapPalette, state: ShapeState): PathOptions | null {
  if (state === 'idle') return null
  return {
    color: palette.halo,
    weight: state === 'selected' ? SELECTED_HALO_WIDTH : CANDIDATE_HALO_WIDTH,
    opacity: palette.haloOpacity,
    dashArray: state === 'selected' ? undefined : DASH,
    fill: false,
    interactive: false
  }
}

export function importedShapeStyle(palette: MapPalette): PathOptions {
  return { color: palette.line, weight: 3, dashArray: '1 6', lineCap: 'round', fill: false, interactive: false }
}

/** The model's own footprint: idle linework colour, solid and unfilled, and never a pointer target. */
export function contextOutlineStyle(palette: MapPalette): PathOptions {
  return {
    color: palette.line,
    weight: SELECTED_WIDTH,
    opacity: 1,
    dashArray: undefined,
    fill: false,
    interactive: false
  }
}

/** The ring a radius action would select within: the marquee stroke without its wash. */
/** The Shift+drag rectangle. */
export function marqueeStyle(palette: MapPalette): PathOptions {
  return {
    color: palette.accent,
    weight: CANDIDATE_WIDTH,
    dashArray: '4 4',
    fillColor: palette.accent,
    fillOpacity: palette.wash
  }
}

/** The ring a radius action would select within: the marquee stroke without its wash. */
export function radiusRingStyle(palette: MapPalette): PathOptions {
  return { ...marqueeStyle(palette), fill: false, interactive: false }
}
