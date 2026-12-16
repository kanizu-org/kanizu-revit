import { afterEach, describe, expect, it } from 'vitest'
import { flushSync, mount, unmount } from 'svelte'
import { epsgIn, exportCrs } from '$lib/project/crs'
import ReviewStep from '../steps/ReviewStep.svelte'
import ExportProgress from '../steps/ExportProgress.svelte'

const t = (_key: string, fallback?: string) => fallback ?? ''
const fmt = (template: string, ...args: (string | number)[]) => template.replace(/\{(\d+)\}/g, (_, i) => String(args[Number(i)]))

describe('the CRS an export writes, beside the project’s', () => {
  it('reads the EPSG code from either way the host names a CRS', () => {
    expect(epsgIn('EPSG:6677')).toBe(6677)
    expect(epsgIn('JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)')).toBe(6677)
    expect(epsgIn('Local grid')).toBeNull()
  })

  it('names the system like the status bar and flags only a known difference', () => {
    expect(exportCrs('EPSG:6677', 6677, t)).toEqual({
      label: 'JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)',
      project: 'JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)',
      differs: false
    })
    expect(exportCrs('EPSG:6669', 6677, t).differs).toBe(true)
    expect(exportCrs('EPSG:6677', null, t)).toMatchObject({ project: null, differs: false })
    expect(exportCrs('Local grid', 6677, t)).toMatchObject({ label: 'Local grid', differs: false })
  })
})

describe('Export review and result', () => {
  let instance: ReturnType<typeof mount> | undefined
  afterEach(() => {
    if (instance) unmount(instance)
    instance = undefined
    document.body.innerHTML = ''
  })

  function render(component: any, props: Record<string, unknown>) {
    const target = document.createElement('div')
    document.body.appendChild(target)
    instance = mount(component, { target, props })
    flushSync()
    return target
  }

  const review = (crs: string, projectEpsg: number | null) =>
    render(ReviewStep, {
      exportPreview: { format: 'citygml', crs, warnings: [], featureCount: 3 },
      fmt,
      format: 'citygml',
      formatLabel: 'CityGML',
      formatSignedMeters: String,
      outputFolder: 'C:\\Exports',
      projectEpsg,
      scope: 'whole'
    })

  it('names the review CRS and warns before an export in another system than the project', () => {
    expect(review('EPSG:6677', 6677).textContent).toContain('JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)')
    expect(document.body.textContent).not.toContain('Not the project coordinate system')
    unmount(instance!)
    document.body.innerHTML = ''

    const target = review('EPSG:6669', 6677)
    expect(target.textContent).toContain('Not the project coordinate system')
    expect(target.textContent).toContain('but the project is on JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)')
  })

  it('reports the CRS the host wrote in the result', () => {
    const target = render(ExportProgress, {
      cesiumPushStatus: null,
      error: null,
      exportCancel: null,
      exportProgress: { complete: true, crs: 'EPSG:6677', files: 1, warnings: [] },
      exporting: false,
      fmt,
      formatLabel: 'CityGML',
      goBack: () => {},
      outputFolder: 'C:\\Exports',
      projectEpsg: 6677,
      resetExport: () => {},
      retryExport: () => {}
    })
    expect(target.querySelector('[data-testid="export-result-crs"]')?.textContent).toBe('Written in JGD2011 / Japan Plane Rectangular CS IX (EPSG:6677)')
    expect(target.textContent).not.toContain('but the project is on')
  })
})
