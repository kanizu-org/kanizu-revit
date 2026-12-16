import { writable } from 'svelte/store'
import type { IconName } from '$lib/kit'

/**
 * `ungated` entries carry no "Set up Georeference first" mark: they are where a project gets set up.
 * `under` is the route of the job a smaller page sits beneath; an entry without it is one of the
 * ribbon's large buttons.
 */
export type NavEntry = { route: string; labelKey: string; fallback: string; icon: IconName; ungated?: boolean; under?: string }
export type NavGroup = { labelKey: string; fallback: string; entries: NavEntry[] }

/**
 * Sidebar groups, matching the Kanizu Revit ribbon: the panels Project / Station / Deliver, and in
 * each the large buttons in ribbon order, on the addresses the ribbon opens. The labels use their
 * own Shell.Nav keys, so renaming a job here never renames a title or an action inside a page.
 */
export const NAV: NavGroup[] = [
  {
    labelKey: 'Shell.Nav.Group.Project',
    fallback: 'Project',
    entries: [
      { route: '/project', labelKey: 'Shell.Nav.Project', fallback: 'Project', icon: 'building-2', ungated: true },
      { route: '/georeference', labelKey: 'Shell.Nav.Coordinates', fallback: 'Coordinates', icon: 'map-pin', under: '/project' }
    ]
  },
  {
    labelKey: 'Shell.Nav.Group.Station',
    fallback: 'Station',
    entries: [
      { route: '/sync', labelKey: 'Shell.Nav.Sync', fallback: 'Kanizu Sync', icon: 'arrow-right-left', ungated: true },
      { route: '/context', labelKey: 'Shell.Nav.PlateauContext', fallback: 'PLATEAU Context', icon: 'download' }
    ]
  },
  {
    labelKey: 'Shell.Nav.Group.Deliver',
    fallback: 'Deliver',
    entries: [
      { route: '/export', labelKey: 'Shell.Nav.Export', fallback: 'Export', icon: 'upload' },
      { route: '/export/geopackage', labelKey: 'Shell.Nav.GeoPackage', fallback: 'GeoPackage', icon: 'layers', under: '/export' },
      { route: '/check', labelKey: 'Shell.Nav.Check', fallback: 'Check', icon: 'list-checks' }
    ]
  }
]

export const ALL_ENTRIES = NAV.flatMap((group) => group.entries)

// Addresses that moved keep working, for saved links, journals and UI-test scripts. Send to Kanizu moved
// into Kanizu Sync and opens on its Send tab; the ribbon's #/send/now no longer sends by itself. Import
// became PLATEAU Context, and GIS standard became Check.
const MOVED: Record<string, string> = {
  '/send': '/sync/send',
  '/send/now': '/sync/send',
  '/import': '/context',
  '/gis-standard': '/check',
  '/gis-standard/drift': '/check/drift'
}

/** The page a new window opens on when the address names none. */
export const HOME_ROUTE = '/project'

/** Not a page: the address opens the Settings dialog over the page in use. */
export const SETTINGS_ROUTE = '/settings'

/** True while the Settings dialog is open, from the sidebar or from the address. */
export const settingsOpen = writable(false)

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
