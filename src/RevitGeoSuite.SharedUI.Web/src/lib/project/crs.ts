import { formatCrsLabel, type TranslateFn } from '$lib/georeference/coordinateFormat'

// The coordinate system an export writes, set beside the project's from the one project snapshot, so Export
// names the same system as the status bar and says so when the two differ.

/** The EPSG code a CRS text names, such as `EPSG:6677` or `JGD2011 / … (EPSG:6677)`; null when it names none. */
export function epsgIn(crs: string | null | undefined): number | null {
  const match = /EPSG:\s*(\d+)/i.exec(crs ?? '')
  return match ? Number(match[1]) : null
}

export type ExportCrs = {
  /** The export's CRS, named in the active language. */
  label: string
  /** The project's CRS as the status bar names it; null when the project has none. */
  project: string | null
  /** Both are known and they name different systems. */
  differs: boolean
}

export function exportCrs(crs: string | null | undefined, projectEpsg: number | null | undefined, t: TranslateFn): ExportCrs {
  const written = epsgIn(crs)
  const project = projectEpsg ?? null
  return {
    label: formatCrsLabel(written ?? crs, t, written == null ? crs ?? undefined : undefined),
    project: project == null ? null : formatCrsLabel(project, t),
    differs: written != null && project != null && written !== project
  }
}
