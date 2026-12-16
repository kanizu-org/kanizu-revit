<!--
  Kanizu Sync: one workspace for the round trip with Kanizu. Receive takes a station bundle in,
  Pull latest opens the GDB edits that wait for the model, Send changes writes the GIS package back.
  Pull latest and Send changes are also the ribbon's Kanizu Sync menu, with the same words.
  Each tab acts only on its own button; opening the page, or a tab, changes nothing. The old Send
  addresses (#/send, and the ribbon's #/send/now) open the Send tab.
-->
<script lang="ts">
  import { onMount, untrack, type Snippet } from 'svelte'
  import { t } from '$lib/i18n'
  import { Icon, Segmented } from '$lib/kit'
  import { ToolSheet, format } from '$lib/shell'
  import NoProject from '$lib/project/NoProject.svelte'
  import { hasProject, projectSnapshot, refreshProjectSnapshot } from '$lib/project/snapshot'
  import { readWaitingEdits, type WaitingEdits } from '$lib/project/waitingEdits'
  import { SYNC_ACTIONS } from '$lib/project/syncActions'
  import ReceivePanel from './ReceivePanel.svelte'
  import ReviewEditsPanel from './ReviewEditsPanel.svelte'
  import SendPanel from './SendPanel.svelte'

  type Tab = 'receive' | 'review' | 'send'
  const TABS: Tab[] = ['receive', 'review', 'send']

  /** The tab an address opens, or null when the address is not this page's. */
  function tabFromHash(): Tab | null {
    const route = window.location.hash.replace(/^#/, '')
    if (route === '/send' || route === '/send/now') return 'send'
    if (route === '/sync') return 'receive'
    const tab = route.startsWith('/sync/') ? (route.slice('/sync/'.length) as Tab) : null
    return tab && TABS.includes(tab) ? tab : route.startsWith('/sync/') ? 'receive' : null
  }

  /** True when the ribbon's Send button opened the page. Leaves the address on the Send tab, so a reload does not say so again. */
  function takeRibbonSend(): boolean {
    const route = window.location.hash.replace(/^#/, '')
    if (route !== '/send' && route !== '/send/now') return false
    history.replaceState(null, '', '#/sync/send')
    return route === '/send/now'
  }

  let tab = $state<Tab>(tabFromHash() ?? 'receive')
  let fromRibbon = $state(takeRibbonSend())
  // A tab keeps its work while another is looked at: it mounts when first opened and stays.
  let opened = $state<Tab[]>([untrack(() => tab)])
  let footers = $state<Record<Tab, Snippet | null>>({ receive: null, review: null, send: null })
  let busy = $state<Record<Tab, boolean>>({ receive: false, review: false, send: false })
  let loaded = $state(false)
  // The tabs mount once a project is there and then stay, hidden while Revit has none: a switch
  // between projects passes through "none", and a tab must not lose its work or its notice to that.
  let started = $state(false)
  /** Undefined while the count is being read for the project on screen. */
  let waiting = $state<WaitingEdits | undefined>(undefined)
  let waitingRun = 0

  const active = $derived(hasProject($projectSnapshot))
  const working = $derived(busy.receive || busy.send)
  const footer = $derived(active ? footers[tab] : null)
  const waitingCount = $derived(waiting?.count ?? 0)
  const station = $derived($projectSnapshot.station)

  onMount(() => {
    void refreshProjectSnapshot().then(() => (loaded = true))
    const onHashChange = () => {
      const next = tabFromHash()
      if (next === null) return
      if (takeRibbonSend()) fromRibbon = true
      // Work in Revit belongs to the tab that started it. Stay there until it ends.
      if (working && next !== tab) history.replaceState(null, '', `#/sync/${tab}`)
      else show(next)
    }
    window.addEventListener('hashchange', onHashChange)
    return () => window.removeEventListener('hashchange', onHashChange)
  })

  $effect(() => {
    if (active) started = true
  })

  // The count belongs to one document: read it again when another becomes active, and never let a
  // reply for the previous one land.
  $effect(() => {
    const documentId = $projectSnapshot.documentId ?? null
    untrack(() => void loadWaiting(documentId))
  })

  async function loadWaiting(documentId: string | null) {
    const mine = ++waitingRun
    waiting = undefined
    if (!documentId) return
    const read = await readWaitingEdits()
    if (mine === waitingRun) waiting = read
  }

  function show(next: Tab) {
    tab = next
    if (!opened.includes(next)) opened = [...opened, next]
  }

  function choose(next: Tab) {
    if (window.location.hash !== `#/sync/${next}`) window.location.hash = `/sync/${next}`
  }

  const options = $derived([
    { value: 'receive' as Tab, label: $t('Sync.Tab.Receive', 'Receive'), icon: 'download' as const, disabled: working && tab !== 'receive' },
    {
      value: 'review' as Tab,
      label: waitingCount > 0 ? format($t('Sync.Action.PullCount', 'Pull latest ({0})'), waitingCount) : $t(SYNC_ACTIONS.pull.labelKey, SYNC_ACTIONS.pull.fallback),
      icon: 'square-pen' as const,
      disabled: working && tab !== 'review'
    },
    { value: 'send' as Tab, label: $t(SYNC_ACTIONS.send.labelKey, SYNC_ACTIONS.send.fallback), icon: 'send' as const, disabled: working && tab !== 'send' }
  ])
</script>

{#snippet tabs()}
  <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
    <Segmented label={$t('Sync.Tabs', 'Kanizu Sync steps')} {options} value={tab} onchange={choose} />
    <p class="flex min-w-0 items-center gap-1.5 text-small text-muted-foreground" data-testid="sync-destination">
      <Icon name="file" size={12} />
      <span class="truncate text-foreground">{$projectSnapshot.title ?? ''}</span>
      <Icon name="arrow-right-left" size={12} />
      <span class="truncate">{station ? station.name || station.id : $t('Sync.NoStation', 'No station linked yet')}</span>
    </p>
  </div>
{/snippet}

<ToolSheet
  title={$t('Nav.Sync', 'Kanizu Sync')}
  promise={$t('Sync.Promise', 'Receive a station from Kanizu, review the edits made in its GDB, and send the model back. Nothing is written until you press the action on a tab.')}
  summary={active ? tabs : undefined}
  footer={footer ?? undefined}
>
  {#if !active}
    <NoProject loading={!loaded} hint={$t('Sync.None.Hint', 'Kanizu Sync works on an open Revit project. Open one, or use New project or Native Sync from Kanizu on the Revit ribbon to start a station project.')} />
  {/if}
  {#if started}
   <div hidden={!active}>
    {#if opened.includes('receive')}
      <div hidden={tab !== 'receive'}>
        <ReceivePanel onfooter={(snippet) => (footers.receive = snippet)} onbusy={(value) => (busy.receive = value)} />
      </div>
    {/if}
    {#if opened.includes('review')}
      <div hidden={tab !== 'review'}>
        <ReviewEditsPanel {waiting} onrefresh={() => loadWaiting($projectSnapshot.documentId ?? null)} onfooter={(snippet) => (footers.review = snippet)} />
      </div>
    {/if}
    {#if opened.includes('send')}
      <div hidden={tab !== 'send'}>
        <SendPanel
          {fromRibbon}
          waitingEdits={waitingCount}
          onreviewedits={() => choose('review')}
          onfooter={(snippet) => (footers.send = snippet)}
          onbusy={(value) => (busy.send = value)}
        />
      </div>
    {/if}
   </div>
  {/if}
</ToolSheet>
