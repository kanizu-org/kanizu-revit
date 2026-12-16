import { describe, expect, it } from 'vitest'
import uiLocalizerSource from '../../../../../RevitGeoSuite.SharedUI/Localization/UiLocalizer.cs?raw'
import { parseUiLocalizer } from '$lib/bridge/mock/strings'
import type { ProjectSnapshot } from '$lib/project/snapshot'
import { buildProjectStatus, type StatusSegment } from '../projectStatus'

const tables = parseUiLocalizer(uiLocalizerSource)
const english = (key: string, fallback?: string) => tables.english[key] ?? fallback ?? key
const japanese = (key: string, fallback?: string) => tables.japanese[key] ?? fallback ?? key

function project(overrides: Partial<ProjectSnapshot> = {}): ProjectSnapshot {
  return {
    state: 'active',
    documentId: 'doc-a',
    revision: 4,
    title: 'Station.rvt',
    station: { id: 'st-1', name: 'Sample Station' },
    crsEpsg: 6677,
    templateStatus: 'current',
    heightDatumAnswer: 'TP',
    heightDatumFrame: 'frame-1',
    heightDatumStale: false,
    syncState: 'inSync',
    ...overrides
  }
}

const byId = (segments: StatusSegment[]) => Object.fromEntries(segments.map((s) => [s.id, s]))

describe('project status bar', () => {
  it('shows station, coordinates and T.P., GIS standard and round trip, in that order, and nothing without a project', () => {
    const segments = buildProjectStatus(project(), '', english)
    expect(segments.map((s) => s.id)).toEqual(['station', 'coordinates', 'template', 'sync'])
    expect(segments.map((s) => s.tone)).toEqual(['calm', 'calm', 'calm', 'calm'])
    expect(segments.map((s) => s.text)).toEqual([
      'Sample Station',
      'JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677) · T.P.',
      'GIS standard current',
      'In sync'
    ])
    expect(buildProjectStatus({ state: 'none', revision: 3 }, '', english)).toEqual([])
  })

  it('opens the page where each part is put right', () => {
    const calm = byId(buildProjectStatus(project(), '', english))
    expect([calm.station.route, calm.coordinates.route, calm.template.route, calm.sync.route]).toEqual(['/sync', '/georeference', '/check', '/sync'])

    const todo = byId(
      buildProjectStatus(project({ station: null, heightDatumAnswer: null, templateStatus: 'notSetUp', syncState: 'gdbAhead' }), '', english)
    )
    expect(todo.station).toMatchObject({ tone: 'review', text: 'Not linked', route: '/project' })
    expect(todo.coordinates).toMatchObject({ tone: 'review', route: '/project' })
    expect(todo.coordinates.text).toMatch(/· T\.P\. not confirmed$/)
    expect(todo.template).toMatchObject({ tone: 'blocked', text: 'Model not set up', route: '/check' })
    expect(todo.sync).toMatchObject({ tone: 'review', text: 'GDB ahead', route: '/sync/review' })
  })

  it('blocks on a missing coordinate system and sends a placement it cannot check to Georeference', () => {
    expect(byId(buildProjectStatus(project({ crsEpsg: null }), '', english)).coordinates).toMatchObject({
      tone: 'blocked',
      text: 'No coordinate system',
      route: '/georeference'
    })
    expect(byId(buildProjectStatus(project({ heightDatumFrame: null }), '', english)).coordinates).toMatchObject({ tone: 'review', route: '/georeference' })
    // An answer for a placement that moved no longer applies.
    expect(byId(buildProjectStatus(project({ heightDatumStale: true }), '', english)).coordinates.tone).toBe('review')
  })

  it('uses the five shared round-trip words, Blocked in amber, and says when nothing was sent yet', () => {
    const word = (syncState: string | null) => byId(buildProjectStatus(project({ syncState }), '', english)).sync
    expect(['inSync', 'revitAhead', 'gdbAhead', 'bothChanged', 'blocked'].map((state) => word(state).text)).toEqual([
      'In sync',
      'Revit ahead',
      'GDB ahead',
      'Both changed',
      'Blocked'
    ])
    expect(word('blocked').tone).toBe('review')
    expect(word('revitAhead').title).toBe(`${tables.english['RoundTrip.RevitAhead.Hint']}\nSend changes`)
    expect(word(null)).toMatchObject({ tone: 'calm', text: 'Not sent yet', route: '/sync' })

    // Each word opens the Kanizu Sync action it asks for, named as the ribbon's menu names it.
    expect(['inSync', 'revitAhead', 'gdbAhead', 'bothChanged', 'blocked'].map((state) => word(state).route)).toEqual([
      '/sync',
      '/sync/send',
      '/sync/review',
      '/sync/review',
      '/sync'
    ])
    expect(word('gdbAhead').title.split('\n').at(-1)).toBe('Pull latest')
    expect(word('inSync').title).toBe(tables.english['RoundTrip.InSync.Hint'])

    const ja = byId(buildProjectStatus(project({ syncState: 'bothChanged' }), '', japanese))
    expect(ja.sync.text).toBe('両方で変更あり')
    expect(ja.sync.title.split('\n').at(-1)).toBe('最新を取り込む')
  })

  it('puts the full CRS and the mesh code in the coordinates tooltip', () => {
    const coordinates = byId(buildProjectStatus(project(), '533945', english)).coordinates
    expect(coordinates.title.split('\n').slice(0, 2)).toEqual(['JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)', 'Mesh code 533945'])
  })

  it('has every status bar string in English and Japanese', () => {
    const keys = Object.keys(tables.english).filter((key) => key.startsWith('StatusBar.'))
    expect(keys.length).toBeGreaterThan(10)
    for (const key of keys) expect(tables.japanese[key], key).toBeTruthy()
  })
})
