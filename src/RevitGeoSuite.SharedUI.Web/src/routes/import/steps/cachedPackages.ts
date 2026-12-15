// CityGML folders the Kanizu desktop app has already extracted into its cache, as the host listed
// them. The reply is checked here, once, so the rest of the page works with a list it can trust.

export interface CachedPackage {
  /** `<code>-<year>`, which is also the folder's name. One per listing. */
  key: string
  /** Five-digit municipality code. */
  code: string
  year: number
  folderPath: string
  /** Extracted, supported CityGML files the host counted. */
  fileCount: number
}

export type CachedPackageListing =
  | { ok: true; packages: CachedPackage[]; incomplete: boolean }
  | { ok: false }

/** Folders kept from one reply. A longer listing is cut and reported as incomplete. */
export const MAX_CACHED_PACKAGES = 500
const MAX_PATH_LENGTH = 4096
const CODE = /^\d{5}$/
const CONTROL_CHARACTER = /[\u0000-\u001f\u007f]/

function readPackage(value: unknown): CachedPackage | null {
  if (typeof value !== 'object' || value === null) return null
  const { code, year, folderPath, fileCount } = value as Record<string, unknown>
  if (typeof code !== 'string' || !CODE.test(code)) return null
  if (typeof year !== 'number' || !Number.isInteger(year) || year < 1000 || year > 9999) return null
  if (typeof fileCount !== 'number' || !Number.isSafeInteger(fileCount) || fileCount < 0) return null
  if (typeof folderPath !== 'string' || folderPath.length > MAX_PATH_LENGTH || CONTROL_CHARACTER.test(folderPath)) return null
  // The folder is the cache directory named for this code and year, not something below or beside it.
  const key = `${code}-${year}`
  if (folderPath.replace(/[\\/]+$/, '').split(/[\\/]/).pop() !== key) return null
  return { key, code, year, folderPath, fileCount }
}

/** Reads the answer to plateau.cachedPackages. Any doubt refuses the whole reply. */
export function parseCachedPackages(reply: unknown): CachedPackageListing {
  if (typeof reply !== 'object' || reply === null) return { ok: false }
  const { packages, incomplete } = reply as Record<string, unknown>
  if (!Array.isArray(packages) || typeof incomplete !== 'boolean') return { ok: false }

  const read: CachedPackage[] = []
  const seen = new Set<string>()
  for (const entry of packages.slice(0, MAX_CACHED_PACKAGES)) {
    const found = readPackage(entry)
    if (!found || seen.has(found.key)) return { ok: false }
    seen.add(found.key)
    read.push(found)
  }
  // The host's order, kept whatever order the reply came in: code, then newest year first.
  read.sort((a, b) => (a.code < b.code ? -1 : a.code > b.code ? 1 : b.year - a.year))
  return { ok: true, packages: read, incomplete: incomplete || packages.length > MAX_CACHED_PACKAGES }
}
