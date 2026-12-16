<script lang="ts">
  import { onMount } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import type { MeshOverlayResponse } from '$lib/bridge/contracts.generated'
  import { PROJECT_CONTEXT_CHANGED_EVENT } from '$lib/projectContext'
  import { projectSnapshot, refreshProjectSnapshot, watchProjectSnapshot } from '$lib/project/snapshot'
  // Importing these modules triggers their side effects: theme applies the stored theme and asks Revit
  // for its own, textScale applies the stored text size, and i18n fetches localization.getAll.
  import '$lib/ui/theme'
  import '$lib/ui/textScale'
  import '$lib/i18n'
  import { HOME_ROUTE, SETTINGS_ROUTE, Sidebar, StatusBar, TitleBar, canonicalRoute, entryFor, refreshReadiness, settingsOpen } from '$lib/shell'
  import { Toaster } from '$lib/kit'
  import { loadIonToken } from '$lib/settings/ionToken'
  import { t } from '$lib/i18n'
  import WindowResizeGrips from '$lib/ui/WindowResizeGrips.svelte'
  import GeoreferenceRoute from './routes/georeference/GeoreferenceRoute.svelte'
  import ImportRoute from './routes/import/ImportRoute.svelte'
  import ExportRoute from './routes/export/ExportRoute.svelte'
  import FloorPlanExportRoute from './routes/export/FloorPlanExportRoute.svelte'
  import GisStandardRoute from './routes/gis-standard/GisStandardRoute.svelte'
  import ProjectRoute from './routes/project/ProjectRoute.svelte'
  import NewProjectRoute from './routes/project/NewProjectRoute.svelte'
  import SyncRoute from './routes/sync/SyncRoute.svelte'
  import BundleSyncRoute from './routes/sync/BundleSyncRoute.svelte'

  // The route is driven entirely by the URL hash (e.g. index.html#/context). The shell window sets
  // the initial hash via WebShellOptions.InitialRoute; the rail changes it for in-place navigation.
  // A moved address (#/send, #/import, #/gis-standard) shows the page that took it over; the page itself reads the
  // address it was opened with. An empty address opens Project.
  const addressOf = (url: string) => (url.includes('#') ? url.slice(url.indexOf('#') + 1) : '')

  function routeFromHash(): string {
    return canonicalRoute(addressOf(window.location.hash) || HOME_ROUTE)
  }

  // #/settings is the ribbon's Settings button. It is not a page: it opens the Settings dialog over
  // the page in use (Project in a new window) and hands the address straight back to that page. The
  // page is never replaced, so it keeps its unsaved work, and because the address is never left on
  // #/settings every later press is a new navigation that opens the dialog again.
  function takeSettingsAddress(pageAddress: string): boolean {
    if (addressOf(window.location.hash) !== SETTINGS_ROUTE) return false
    history.replaceState(null, '', `#${pageAddress}`)
    settingsOpen.set(true)
    return true
  }

  let currentRoute = $state(takeSettingsAddress(HOME_ROUTE) ? HOME_ROUTE : routeFromHash())
  let meshCode = $state('')
  // The title comes from the one project snapshot, which drops replies for a previous project. The
  // status bar reads the rest of the snapshot itself.
  let documentName = $derived($projectSnapshot.title ?? '')
  let statusRun = 0

  onMount(() => {
    const onHashChange = (event: HashChangeEvent) => {
      const previous = addressOf(event.oldURL ?? '')
      if (takeSettingsAddress(previous && previous !== SETTINGS_ROUTE ? previous : currentRoute)) return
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
    // Moves a Cesium ion token an older build left in the page to the host, before any page can read it.
    void loadIonToken()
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

    if (route === '/sync/bundle') return BundleSyncRoute
    if (route === '/sync' || route.startsWith('/sync/')) {
      return SyncRoute
    }

    switch (route) {
      case '/project/new':
        return NewProjectRoute
      case '/project':
        return ProjectRoute
      case '/georeference':
        return GeoreferenceRoute
      case '/check':
      case '/check/drift':
      case '/check/handover':
        return GisStandardRoute
      case '/context':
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

  <StatusBar {meshCode} />
  <WindowResizeGrips />
  <Toaster closeLabel={$t('Common.Dismiss', 'Dismiss')} />
</div>
