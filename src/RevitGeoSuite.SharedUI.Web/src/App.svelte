<script lang="ts">
  import { onMount } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import type { MeshOverlayResponse } from '$lib/bridge/contracts.generated'
  import { PROJECT_CONTEXT_CHANGED_EVENT } from '$lib/projectContext'
  import { projectSnapshot, refreshProjectSnapshot, watchProjectSnapshot } from '$lib/project/snapshot'
  // Importing these modules triggers their bottom-of-file side effects: theme applies the initial
  // theme/listener, and i18n fetches localization.getAll.
  import '$lib/ui/theme'
  import '$lib/i18n'
  import { Sidebar, StatusBar, TitleBar, canonicalRoute, entryFor, refreshReadiness } from '$lib/shell'
  import { Toaster } from '$lib/kit'
  import { t } from '$lib/i18n'
  import WindowResizeGrips from '$lib/ui/WindowResizeGrips.svelte'
  import GeoreferenceRoute from './routes/georeference/GeoreferenceRoute.svelte'
  import ImportRoute from './routes/import/ImportRoute.svelte'
  import ExportRoute from './routes/export/ExportRoute.svelte'
  import FloorPlanExportRoute from './routes/export/FloorPlanExportRoute.svelte'
  import GisStandardRoute from './routes/gis-standard/GisStandardRoute.svelte'
  import ProjectRoute from './routes/project/ProjectRoute.svelte'
  import SyncRoute from './routes/sync/SyncRoute.svelte'

  // The route is driven entirely by the URL hash (e.g. index.html#/import). The shell window sets
  // the initial hash via WebShellOptions.InitialRoute; the rail changes it for in-place navigation.
  // A moved address (#/send, #/send/now) shows the page that took it over; the page itself reads the
  // address it was opened with.
  function routeFromHash(): string {
    const hash = window.location.hash.replace(/^#/, '')
    return canonicalRoute(hash || '/georeference')
  }

  let currentRoute = $state(routeFromHash())
  let meshCode = $state('')
  // Title and CRS come from the one project snapshot, which drops replies for a previous project.
  let documentName = $derived($projectSnapshot.title ?? '')
  let crs = $derived($projectSnapshot.crsEpsg != null ? `EPSG:${$projectSnapshot.crsEpsg}` : '')
  let statusRun = 0

  onMount(() => {
    const onHashChange = () => {
      currentRoute = routeFromHash()
      void refreshReadiness()
    }
    const onProjectContextChanged = () => { void refreshStatusBar() }
    const offSnapshot = watchProjectSnapshot()
    const offDocumentChanged = on('document.changed', () => {
      meshCode = ''
      void refreshStatusBar(false)
    })
    window.addEventListener('hashchange', onHashChange)
    window.addEventListener(PROJECT_CONTEXT_CHANGED_EVENT, onProjectContextChanged)
    refreshStatusBar()
    return () => {
      offSnapshot()
      offDocumentChanged()
      window.removeEventListener('hashchange', onHashChange)
      window.removeEventListener(PROJECT_CONTEXT_CHANGED_EVENT, onProjectContextChanged)
    }
  })

  // Pulls the project snapshot, the mesh code and readiness for the pill, status line and sidebar
  // marks. Each fetch is guarded so one failure doesn't blank the bar, and only the newest refresh
  // may write, so a slow reply for the previous project never lands after a switch.
  async function refreshStatusBar(withSnapshot = true) {
    const mine = ++statusRun
    void refreshReadiness()
    if (withSnapshot) void refreshProjectSnapshot()
    const [meshResult] = await Promise.allSettled([request('mesh.getOverlay', {})])
    if (mine !== statusRun) return

    if (meshResult.status === 'fulfilled') {
      const m = (meshResult.value as MeshOverlayResponse | undefined)?.primaryMeshCode
      meshCode = m ?? ''
    }
  }

  function getRouteComponent(route: string) {
    if (route === '/export/geopackage') {
      return FloorPlanExportRoute
    }

    if (route === '/sync' || route.startsWith('/sync/')) {
      return SyncRoute
    }

    switch (route) {
      case '/project':
        return ProjectRoute
      case '/georeference':
        return GeoreferenceRoute
      case '/gis-standard':
      case '/gis-standard/drift':
        return GisStandardRoute
      case '/import':
        return ImportRoute
      case '/export':
        return ExportRoute
      default:
        return GeoreferenceRoute
    }
  }

  let RouteComponent = $derived(getRouteComponent(currentRoute))
  const activeEntry = $derived(entryFor(currentRoute))
</script>

<!-- Kanizu's Framed sheet: title bar, sidebar and status bar sit on the frame; the route is a
     white sheet inset 8 px with a 14 px radius. -->
<div class="flex h-screen flex-col bg-background text-foreground">
  <TitleBar toolName={activeEntry ? $t(activeEntry.labelKey, activeEntry.fallback) : ''} {documentName} />

  <div class="flex min-h-0 flex-1">
    <Sidebar {currentRoute} />

    <div class="flex min-w-0 flex-1 pr-2">
      <main class="min-w-0 flex-1 overflow-auto rounded-sheet border border-border bg-card">
        <RouteComponent />
      </main>
    </div>
  </div>

  <StatusBar {documentName} {crs} {meshCode} />
  <WindowResizeGrips />
  <Toaster closeLabel={$t('Common.Dismiss', 'Dismiss')} />
</div>
