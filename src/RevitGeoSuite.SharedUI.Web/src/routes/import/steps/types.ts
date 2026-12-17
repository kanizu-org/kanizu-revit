export type SourceType = 'local' | 'online' | 'osm' | 'gis' | 'unitfloors' | 'vertical' | 'shell' | null
export type ImportState = 'source' | 'preflight' | 'scan' | 'select' | 'data' | 'review' | 'import'
export type OnlineBasemapCategory = 'buildings' | 'roads' | 'landuse'
/** Where the read of plateau.selectionContext stands: no confirmed project, asked, answered, or failed. */
export type SelectionContextStatus = 'none' | 'loading' | 'ready' | 'unavailable'
/** What the last radius action found, for the radius it used. */
export type RadiusOutcome = { radiusMeters: number; count: number; total: number }
