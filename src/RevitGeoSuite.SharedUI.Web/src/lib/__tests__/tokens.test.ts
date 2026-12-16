import { describe, expect, it } from 'vitest'
import sheet from '../../styles/kanizu-framed-sheet.css?raw'
import appCss from '../../app.css?raw'
import shellWindowXaml from '../../../../RevitGeoSuite.SharedUI/Shell/WebShellWindow.xaml?raw'
import ribbonIcons from '../../../../RevitGeoSuite.Shell/RibbonIconFactory.cs?raw'
import newProjectDialog from '../../../../RevitGeoSuite.FloorPlanExport/StarterKit/NewKanizuProjectDialog.cs?raw'
import newProjectResult from '../../../../RevitGeoSuite.FloorPlanExport/StarterKit/NewKanizuProjectResultDialog.cs?raw'
import { resolveMapPalette } from '../ui/mapTokens'

// The Framed sheet tokens are copied from Kanizu unchanged. This hash pins the copy, so an
// edit here fails the test: change the colours in Kanizu and copy the file again instead.
const KANIZU_FIXTURE_SHA256 = '5de81516124782b9765660f254767832b6041e8f8b7a3d48168ac63720749dca'

function vendoredBody(source: string): string {
  const end = source.indexOf('*/')
  return source.slice(source.indexOf('\n', end) + 1)
}

async function sha256(text: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text))
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, '0')).join('')
}

describe('Kanizu Framed sheet tokens', () => {
  it('match the copied Kanizu fixture byte for byte', async () => {
    expect(await sha256(vendoredBody(sheet.replace(/\r\n/g, '\n')))).toBe(KANIZU_FIXTURE_SHA256)
  })

  it('define light and dark values for every token the app reads', () => {
    for (const name of [
      'background',
      'card',
      'primary',
      'border',
      'ring',
      'warning-surface',
      'warning-text',
      'info-text',
      'input-frame',
      'scrim',
      'help-ring',
      'overlay-edited',
      'overlay-ambiguous',
    ]) {
      expect(sheet.match(new RegExp(`--${name}:`, 'g'))).toHaveLength(2)
    }
    expect(sheet).toContain('.dark')
  })
})

/** The light `--primary` of the vendored sheet as #RRGGBB. */
function lightPine(): string {
  const [h, sPct, lPct] = sheet.match(/--primary:\s*([\d.]+)\s+([\d.]+)%\s+([\d.]+)%/)!.slice(1).map(Number)
  const s = sPct / 100
  const l = lPct / 100
  const a = s * Math.min(l, 1 - l)
  const channel = (n: number) => {
    const k = (n + h / 30) % 12
    return Math.round(255 * (l - a * Math.max(-1, Math.min(k - 3, 9 - k, 1))))
  }
  return '#' + [0, 8, 4].map((n) => channel(n).toString(16).padStart(2, '0')).join('').toUpperCase()
}

describe('colours outside the web sheet', () => {
  it('paint native pine (ribbon icons, WebView2 recovery, New project) with the sheet\'s pine', () => {
    const pine = lightPine()
    expect(pine).toBe('#144A3F')
    const rgb = `Color.FromRgb(0x${pine.slice(1, 3)}, 0x${pine.slice(3, 5)}, 0x${pine.slice(5, 7)})`
    expect(shellWindowXaml).toContain(`Background="${pine}"`)
    for (const source of [ribbonIcons, newProjectDialog, newProjectResult]) expect(source).toContain(rgb)
    for (const source of [shellWindowXaml, ribbonIcons, newProjectDialog, newProjectResult]) expect(source).not.toMatch(/1D5E51|0x1D, 0x5E, 0x51/i)
  })

  it('give CSS the same Modern Blue canvas accent Leaflet gets, in light and dark', () => {
    const light = appCss.match(/:root\s*\{[^}]*--canvas-accent:\s*(#[0-9a-f]{6})/i)?.[1]
    const dark = appCss.match(/\.dark\s*\{[^}]*--canvas-accent:\s*(#[0-9a-f]{6})/i)?.[1]
    expect(light?.toUpperCase()).toBe(resolveMapPalette('light').accent.toUpperCase())
    expect(dark?.toUpperCase()).toBe(resolveMapPalette('dark').accent.toUpperCase())
    expect(appCss).toMatch(/--map-accent:\s*var\(--canvas-accent\)/)
  })
})
