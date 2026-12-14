import type { IconName } from '$lib/kit'

/** `ungated` entries carry no "Set up Georeference first" mark: they are where a project gets set up. */
export type NavEntry = { route: string; labelKey: string; fallback: string; icon: IconName; ungated?: boolean }
export type NavGroup = { labelKey: string; fallback: string; entries: NavEntry[] }

/** Sidebar groups, in ribbon order: Project / Set up / Import / Export (プロジェクト / 設定 / インポート / エクスポート). */
export const NAV: NavGroup[] = [
  {
    labelKey: 'Nav.Group.Project',
    fallback: 'Project',
    entries: [
      { route: '/project', labelKey: 'Nav.Project', fallback: 'Project', icon: 'building-2', ungated: true },
      { route: '/sync', labelKey: 'Nav.Sync', fallback: 'Kanizu Sync', icon: 'arrow-right-left', ungated: true }
    ]
  },
  {
    labelKey: 'Nav.Group.SetUp',
    fallback: 'Set up',
    entries: [
      { route: '/georeference', labelKey: 'Nav.Georeference', fallback: 'Georeference', icon: 'map-pin' },
      { route: '/gis-standard', labelKey: 'Nav.GisStandard', fallback: 'GIS standard', icon: 'list-checks' }
    ]
  },
  {
    labelKey: 'Nav.Group.Import',
    fallback: 'Import',
    entries: [{ route: '/import', labelKey: 'Nav.ImportData', fallback: 'Import data', icon: 'download' }]
  },
  {
    labelKey: 'Nav.Group.Export',
    fallback: 'Export',
    entries: [
      { route: '/export', labelKey: 'Nav.ExportData', fallback: 'Export data', icon: 'upload' },
      { route: '/export/geopackage', labelKey: 'Exporter.Title', fallback: 'GeoPackage Export', icon: 'layers' }
    ]
  }
]

export const ALL_ENTRIES = NAV.flatMap((group) => group.entries)

// Send to Kanizu moved into Kanizu Sync. The old addresses still open it, on the Send tab; the
// ribbon's #/send/now no longer sends by itself.
const MOVED: Record<string, string> = { '/send': '/sync/send', '/send/now': '/sync/send' }

/** The route an address shows today: a moved address maps to where its page lives now. */
export function canonicalRoute(route: string): string {
  return MOVED[route] ?? route
}

/** The entry a route belongs to: an exact match first, then the longest matching prefix. */
export function entryFor(route: string): NavEntry | undefined {
  return (
    ALL_ENTRIES.find((entry) => entry.route === route) ??
    [...ALL_ENTRIES]
      .sort((a, b) => b.route.length - a.route.length)
      .find((entry) => route.startsWith(`${entry.route}/`))
  )
}

/** Fills {0}, {1} ... in a localized string. */
export function format(template: string, ...values: (string | number)[]): string {
  return template.replace(/\{(\d+)\}/g, (match, index) => String(values[Number(index)] ?? match))
}
