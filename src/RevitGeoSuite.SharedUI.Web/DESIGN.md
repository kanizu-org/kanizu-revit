# RevitGeoSuite Shared UI Web Design System

## 1. Atmosphere & Identity

RevitGeoSuite web dialogs are compact production tools for GIS/Revit workflows. They use Kanizu's "Framed sheet" design, so people who use both apps feel at home in each: a cool grey frame, white sheets for content, and pine green reserved for action, selection and focus.

## 2. Color

### Source of truth

The colours are Kanizu's. `src/styles/kanizu-tokens.css` is Kanizu's `docs/design/tokens.css`, copied unchanged, and `src/lib/__tests__/tokens.test.ts` pins the copy with a hash. `npm run tokens` generates two files from it: `src/styles/tokens.generated.css` for the web shell, and `RevitGeoSuite.SharedUI/Theme/KanizuTokens.g.cs` for native windows and ribbon icons. The same test fails when either generated file differs from what the copy gives, or when native code paints a colour of its own. To change a colour, change it in Kanizu, copy the file again and run `npm run tokens`. The two colours Kanizu does not have yet live in `src/styles/revit-extensions.css`. Web values are HSL triplets; `app.css` maps each to a Tailwind utility (`bg-card`, `text-muted-foreground`, `border-border`, `bg-primary` ...). The `.dark` class swaps every value, so components never need a `dark:` colour.

### Palette

| Role | Utility | Light | Dark | Usage |
|---|---|---|---|---|
| Frame | `bg-background` | #E7EDEB | #0F1211 | App background around sheets |
| Sheet | `bg-card` | #FFFFFF | #1A1F1D | Panels, cards, fields |
| Muted surface | `bg-muted` | #F0F4F2 | #141817 | Secondary areas, table heads |
| Selected / hover | `bg-accent` | #E3EFEB | #1E3530 | Hover rows, selected chips |
| Text | `text-foreground` | #141716 | #ECF1EF | Main copy |
| Secondary text | `text-muted-foreground` | #505A56 | #A6B0AC | Hints and labels |
| Hairline | `border-border` | #D7DFDC | #2D3432 | Sheets and cards |
| Field border | `border-input` | #889690 | #616D68 | Inputs and buttons |
| Field frame | `border-input-frame` | #788781 | #616D68 | Strong field outline |
| Pine | `bg-primary` / `text-primary` | #144A3F | #6CC2AC | Primary action, active state, focus ring |
| Modern Blue | `mapTokens` | #0B7AD1 | #38A8FF | Map selection and area pins |
| Error | `destructive` | #B42318 | #C4402E | Validation and failures |
| Warning fill | `bg-warning` / `bg-warning-surface` | #E0A23A / #FCF0DC | #E9AE4E / #352812 | Warning marks and surfaces |
| Warning label on fill | `text-warning-foreground` | #141716 | #0F1211 | Only on a `bg-warning` fill |
| Warning text | `text-warning-text` | #8F5200 | #E9AE4E | Warning text and icons on any surface |
| Info | `info` / `text-info-text` | #2563A8 | #86B6EE | Neutral notices |
| Scrim | `bg-scrim` | #090B0B | #050605 | Behind dialogs |

### Rules

- Use pine for primary actions, active controls and keyboard focus. Use Modern Blue for selected areas, meshes and tiles on maps. Dashed outlines mark suggestions.
- Use the surface tokens for hierarchy before adding colour.
- Never use raw Tailwind colour ramps (`neutral-*`, `teal-*`) or hex in components. A new semantic colour goes into Kanizu first.
- The theme follows Windows (light or dark apps setting) unless the user pins one in Settings. The WPF window frame reads the same setting so it matches before the page loads.

## 3. Typography

### Scale

| Level | Size | Weight | Line Height | Usage |
|---|---:|---:|---:|---|
| H1 | 20px | 600 | 1.35 | Dialog headings |
| H2 | 18px | 600 | 1.35 | Panel headings |
| H3 | 15px | 600 | 1.4 | Card and section headings |
| Body | 14px | 400 | 1.5 | Default UI text |
| Body/sm | 12px | 400-500 | 1.45 | Hints, chips, table cells |
| Caption | 12px | 600 | 1.3 | Metadata labels |

### Font Stack

- Primary: Yu Gothic UI for English and Japanese (Kanizu ui/tokens.rs), then Segoe UI and system fallbacks.
- Mono: Geist Mono (bundled, OFL-1.1, `src/styles/fonts/`) for numbers, coordinates, CRS codes and paths.

### Rules

- Keep operational controls compact, but do not render body text below 12px.
- Labels should be short and scannable.

## 4. Spacing & Layout

### Base Unit

All spacing follows a 4px grid.

| Token | Value | Usage |
|---|---:|---|
| --space-1 | 4px | Chip gaps, icon gaps |
| --space-2 | 8px | Compact row gaps |
| --space-3 | 12px | Field grouping |
| --space-4 | 16px | Panel padding |
| --space-6 | 24px | Major groups |

### Grid

- Dialog content uses responsive CSS grid with one column on narrow screens and two columns for forms at `md`.
- Repeated option sets wrap rather than overflow.

### Rules

- Fixed-format controls such as chips and segmented controls must not shift layout when toggled.
- Preserve existing Svelte route patterns before adding new primitives.

## 5. Components

Screens build from the kit in `src/lib/kit` (import from `$lib/kit`), not from raw styled elements: Button, Field, Input, Select, Segmented, Checkbox, Chip, Card, Table, SummaryStrip, Banner, Progress, Result, Dialog, Toaster/`toasts`, and Icon. Every status uses one of five tones (neutral, info, success, warning, danger) from `lib/kit/tone.ts`. Icons come only from the shared Lucide list in `lib/kit/icons.ts`, which uses Kanizu's names. Run `npm run dev` and open `?kit#/kit` to see every component in light and dark.

| Size | Value | Source |
|---|---:|---|
| Control height | 28px (Button md, Input, Select) | Kanizu CONTROL |
| Row height | 26px (Table, Checkbox) | Kanizu ROW |
| Type | caption 12, small 12, body 13, title 15, heading 20 (`text-caption` ...) | Kanizu ui/tokens.rs |


### Disclosure

- **Structure**: native `details` with a compact `summary` row.
- **Variants**: `advanced-section` for the outer group, `sub-disclosure` for nested option groups.
- **Spacing**: 14px outer padding, 6-12px inner gaps.
- **States**: closed, open, disabled content inside the disclosure.
- **Accessibility**: keep native `details` behavior and visible summary text.
- **Motion**: summary chevron rotates over 150ms.

### Chip Group

- **Structure**: `chip-group` wrapping `label.chip > input[type=checkbox] + text`.
- **Variants**: default, active, disabled.
- **Spacing**: 4px wrap gap, 2px by 8px chip padding.
- **States**: default muted, active pine, disabled reduced opacity with not-allowed cursor.
- **Accessibility**: the checkbox remains the semantic control even when visually hidden.
- **Motion**: color and border transition over 120ms.

### Field

- **Structure**: label text above `input` or `select`.
- **Variants**: default, compact, disabled, error.
- **Spacing**: 8-12px within form groups.
- **States**: default, focus, disabled, error.
- **Accessibility**: visible label or adjacent field label for every input.
- **Motion**: none beyond focus color transition. Keyboard focus shows a 2px pine ring on every control.

## 6. Motion & Interaction

| Type | Duration | Easing | Usage |
|---|---:|---|---|
| Micro | 120ms | ease | Chips and button state |
| Standard | 150ms | ease | Disclosure chevrons |

### Rules

- Motion is limited to state feedback.
- Animate color, opacity, and transform only.
- Disabled controls must look and behave disabled.

## 7. Depth & Surface

### Strategy

Mixed, but restrained: thin borders define tool panels, and tonal shifts define nested surfaces. Shadows are reserved for overlays and floating map details.

| Type | Value | Usage |
|---|---|---|
| Border/default | 1px solid `border-border` | Sheets, cards, chips |
| Radius/chip | 4px (`rounded-chip`) | Chips and badges |
| Radius/control | 6px (`rounded-control`) | Fields, buttons, segmented controls |
| Radius/card | 8px (`rounded-card`) | Cards and panels |
| Radius/floating | 10px (`rounded-floating`) | Menus, popovers, and other floating surfaces |
| Radius/sheet | 14px (`rounded-sheet`) | The main sheet and dialogs |

### Rules

- Do not nest decorative cards inside cards.
- Keep operational sections full-width inside the dialog rather than adding ornamental frames.
