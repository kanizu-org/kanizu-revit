import { describe, expect, it } from 'vitest'
import kanizuTokens from '../../styles/kanizu-tokens.css?raw'
import generatedCss from '../../styles/tokens.generated.css?raw'
import extensionsCss from '../../styles/revit-extensions.css?raw'
import appCss from '../../app.css?raw'
import nativeTokens from '../../../../RevitGeoSuite.SharedUI/Theme/KanizuTokens.g.cs?raw'
import shellWindowXaml from '../../../../RevitGeoSuite.SharedUI/Shell/WebShellWindow.xaml?raw'
import ribbonIcons from '../../../../RevitGeoSuite.Shell/RibbonIconFactory.cs?raw'
import newProjectDialog from '../../../../RevitGeoSuite.FloorPlanExport/StarterKit/NewKanizuProjectDialog.cs?raw'
import newProjectResult from '../../../../RevitGeoSuite.FloorPlanExport/StarterKit/NewKanizuProjectResultDialog.cs?raw'
import { adaptTokens, opaqueHex } from '../../../tools/tokens-adapter.mjs'
import { resolveMapPalette } from '../ui/mapTokens'
import { TEXT_SCALES } from '../ui/textScale'

// docs/design/tokens.css from kanizu-org/kanizu at 441f7658, copied unchanged. This hash pins the copy,
// so an edit here fails: change the colours in Kanizu, copy the file again and run `npm run tokens`.
const KANIZU_TOKENS_SHA256 = '1d98c7c45348f6a40a4f8bc66c17871f166db4b535304848c7f7daa8f6a4db2c'

const lf = (text: string) => text.replace(/\r\n/g, '\n')

async function sha256(text: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text))
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, '0')).join('')
}

/** The custom properties of the generated `:root` or `.dark` rule, with the add-in's extensions after them. */
function theme(selector: ':root' | '.dark'): Map<string, string> {
  const values = new Map<string, string>()
  for (const css of [generatedCss, extensionsCss]) {
    const body = lf(css).match(new RegExp(`^${selector.replace('.', '\\.')} \\{([^}]*)\\}`, 'm'))?.[1] ?? ''
    for (const [, name, value] of body.matchAll(/--([\w-]+):\s*([^;]+);/g)) values.set(name, value.trim())
  }
  return values
}

describe('Kanizu tokens', () => {
  it('vendor Kanizu tokens.css byte for byte', async () => {
    expect(await sha256(lf(kanizuTokens))).toBe(KANIZU_TOKENS_SHA256)
  })

  it('generate the web sheet and the native colours from it, with nothing edited by hand', () => {
    const { css, csharp } = adaptTokens(kanizuTokens)
    expect(lf(generatedCss)).toBe(css)
    expect(lf(nativeTokens)).toBe(csharp)
  })

  it('give native code the hex tokens.css writes beside each light colour', () => {
    // Native windows are light only. (Two dark comments upstream, primary-hover and primary-active, do not
    // match their own HSL values; the HSL is what renders.)
    const lightRule = lf(kanizuTokens).split(':root[data-scale')[0]
    const annotated = [...lightRule.matchAll(/--([\w-]+):\s*(hsl\([^)]*\));\s*\/\*\s*(#[0-9A-F]{6})/g)]
    expect(annotated.length).toBeGreaterThan(40)
    for (const [, name, value, hex] of annotated) expect(`${name} ${opaqueHex(value)}`).toBe(`${name} ${hex}`)
  })

  it('size text from the tokens.css type scale, with a data-scale preset for every Settings text size', () => {
    const css = lf(generatedCss)
    expect(css).toContain('--ui-scale: 1;')
    expect(css).toContain('--text-body-size: calc(13px * var(--ui-scale));')
    for (const scale of TEXT_SCALES) {
      expect(css).toMatch(new RegExp(`^:root\\[data-scale="${scale}"\\] \\{ --ui-scale: ${Number(scale) / 100}; \\}$`, 'm'))
    }
    // The text utilities the kit uses read the scaled sizes, never fixed pixels.
    const app = lf(appCss)
    for (const [utility, size] of [['caption', 'caption'], ['small', 'caption'], ['body', 'body'], ['title', 'emphasis'], ['heading', 'title']]) {
      expect(app).toContain(`--text-${utility}: var(--text-${size}-size);`)
    }
  })

  it('define light and dark values for every token the app reads', () => {
    const light = theme(':root')
    const dark = theme('.dark')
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
      'canvas-accent',
      'overlay-edited',
      'overlay-ambiguous'
    ]) {
      expect(light.get(name), name).toBeTruthy()
      expect(dark.get(name), name).toBeTruthy()
    }
    // Everything the add-in reads as hsl(var(--name)) is a bare triplet.
    expect(light.get('primary')).toBe('168 57.4% 18.4%')
    expect(dark.get('primary')).toBe('164.7 41.3% 59.2%')
  })
})

describe('colours outside the web sheet', () => {
  it('paint native windows and ribbon icons from the generated tokens, never a copied hex', () => {
    const light = theme(':root')
    const pine = opaqueHex(`hsl(${light.get('primary')})`)!
    expect(pine).toBe('#144A3F')
    expect(nativeTokens).toContain('public static readonly Color Primary = Color.FromRgb(0x14, 0x4A, 0x3F);')
    for (const source of [ribbonIcons, newProjectDialog, newProjectResult]) {
      expect(source).toContain('KanizuTokens.Primary')
      expect(source).not.toMatch(/0x14, 0x4A, 0x3F|1D5E51|0x1D, 0x5E, 0x51/i)
    }

    // XAML cannot read the tokens, so the WebView2 recovery page's colours are checked here instead.
    expect(shellWindowXaml).toContain(`Background="${opaqueHex(`hsl(${light.get('background')})`)}"`)
    expect(shellWindowXaml).toContain(`Background="${pine}"`)
    expect(shellWindowXaml).not.toMatch(/1D5E51/i)
  })

  it('give CSS the same Modern Blue canvas accent Leaflet gets, in light and dark', () => {
    expect(theme(':root').get('canvas-accent')?.toUpperCase()).toBe(resolveMapPalette('light').accent.toUpperCase())
    expect(theme('.dark').get('canvas-accent')?.toUpperCase()).toBe(resolveMapPalette('dark').accent.toUpperCase())
    expect(appCss).toMatch(/--map-accent:\s*var\(--canvas-accent\)/)
    expect(appCss).toContain('@import "./styles/tokens.generated.css";')
  })
})
