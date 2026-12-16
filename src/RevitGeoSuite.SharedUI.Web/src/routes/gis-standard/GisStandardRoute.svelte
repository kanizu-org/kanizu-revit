<!--
  GIS standard: audits the active model against the Kanizu GIS standard and brings it there.
  The audit reads the whole model, so it runs when Check model is pressed and after a repair made
  here. Opening the page, changing tabs and switching documents never start it.
  Set up model binds the shared parameters and adds the GIS_ materials and standard floor types;
  Fix floor types gives non-standard floor types the category of the standard type they match.
  Both preview first, plan again in Revit when applied, and run in one transaction each.
  Every repair echoes the review stamp of the check it was chosen in; Revit refuses it before any
  edit when another model is active or this one changed, and the page then waits for Check again.
-->
<script lang="ts">
  import { onMount, type Snippet } from 'svelte'
  import { Button as UiButton } from '@ui-sdk/svelte/button'
  import { on, request } from '$lib/bridge/rpc'
  import type {
    GisAuditFindingItem,
    GisFloorTypeProposalItem,
    GisRfaValidationResponse,
    GisStandardApplyResponse,
    GisStandardInspectResponse
  } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Checkbox, Chip, Icon, Segmented, SummaryStrip, Table, type Tone } from '$lib/kit'
  import { ContinueBar, ToolSheet, canonicalRoute, format, refreshReadiness } from '$lib/shell'
  import { allFloorsHint, initiallyTicked, proposalKey, toggled } from '$lib/gisStandard/fixSelection'
  import {
    isSetupIncludedInPrepare,
    prepareActionLabel,
    prepareDoneLabel,
    preparePendingLabel,
    primaryStandardStep
  } from '$lib/gisStandard/readinessActions'
  import AppliedBanner from './AppliedBanner.svelte'
  import DriftPanel from './DriftPanel.svelte'
  import HandoverPanel from './HandoverPanel.svelte'
  import NetworkPanel from './NetworkPanel.svelte'
  import ParametersPanel from './ParametersPanel.svelte'
  import ReadinessChecklist from './ReadinessChecklist.svelte'

  type Tab = 'standard' | 'parameters' | 'drift' | 'network' | 'handover'
  const REVIEW_STALE = 'GIS_STANDARD_REVIEW_STALE'
  // #/check/drift, and the earlier #/gis-standard/drift, open on the GDB edits tab: the export page links there.
  // #/check/handover, the ribbon's Contractor handover check, opens on Handover. #/check opens on Standard. Any
  // other address, such as #/settings, leaves the tab as it is.
  const ADDRESS_TABS: Record<string, Tab> = { '/check': 'standard', '/check/drift': 'drift', '/check/handover': 'handover' }
  const addressTab = (hash: string): Tab | null => ADDRESS_TABS[canonicalRoute(hash.replace(/^#/, ''))] ?? null
  let tab = $state<Tab>(addressTab(window.location.hash) ?? 'standard')
  let tabFooter = $state<Snippet | null>(null)

  // The page stays mounted between #/check and #/check/drift, so a later address picks the tab too.
  onMount(() => {
    const onHashChange = (event: HashChangeEvent) => {
      const next = addressTab(new URL(event.newURL).hash)
      if (next) tab = next
    }
    window.addEventListener('hashchange', onHashChange)
    return () => window.removeEventListener('hashchange', onHashChange)
  })

  let model = $state<GisStandardInspectResponse | null>(null)
  let selectedMode = $state<'template' | 'project' | null>(null)
  let loading = $state(false)
  let applying = $state<'setup' | 'prepareTemplate' | 'fix' | 'reset' | null>(null)
  let validatingRfa = $state(false)
  let rfaResult = $state<GisRfaValidationResponse | null>(null)
  let rfaError = $state<string | null>(null)
  let error = $state<string | null>(null)
  let applied = $state<{ title: string; log: string[]; skipped: string[] } | null>(null)
  let ticked = $state<Set<string>>(new Set())
  /** The document changed under the page, so the next check reads another model than the last one shown. */
  let documentSwitched = $state(false)
  let documentGeneration = 0
  let inspectGeneration = 0
  let rfaGeneration = 0

  const findings = $derived(model?.findings ?? [])
  const count = (severity: string) => findings.filter((finding) => finding.severity === severity).length
  const accepted = $derived((model?.proposals ?? []).filter((proposal) => ticked.has(proposalKey(proposal))))
  const candidateCounts = $derived.by(() => {
    const counts = new Map<number, number>()
    for (const proposal of model?.proposals ?? []) counts.set(proposal.floorTypeId, (counts.get(proposal.floorTypeId) ?? 0) + 1)
    return counts
  })
  const busy = $derived(loading || applying !== null || validatingRfa)
  const readinessMode = $derived<'template' | 'project'>(model?.readiness?.mode === 'template' ? 'template' : 'project')
  const primaryStep = $derived(primaryStandardStep(model))
  const setupIncluded = $derived(isSetupIncludedInPrepare(model))
  const canFix = $derived(!!model && !model.fixBlocker && model.proposals.length > 0)
  const prepareLabel = $derived(model?.readiness ? prepareActionLabel(model.readiness, $t) : '')
  const standardFooterSummary = $derived.by(() => {
    if (!model) return ''
    if (primaryStep === 'prepareTemplate' && model.readiness) {
      if (readinessMode === 'template') {
        const steps = model.setupLines.length + model.readiness.prepareTemplateLines.length
        return format($t('GisStandard.Readiness.Summary.Template', 'Template · {0} step(s)'), steps)
      }
      if (setupIncluded && model.readiness.prepareTemplateLines.length > 0) {
        return format(
          $t('GisStandard.Readiness.Summary.ProjectWithSetup', 'Set up model ({0}) · {1} item(s) to create'),
          model.setupLines.length,
          model.readiness.prepareTemplateLines.length
        )
      }
      if (model.readiness.prepareTemplateLines.length > 0) {
        return format(
          $t('GisStandard.Readiness.Summary.Project', 'Project · {0} item(s) to create'),
          model.readiness.prepareTemplateLines.length
        )
      }
      return format($t('GisStandard.Setup.Summary', 'Set up model · {0} change(s)'), model.setupLines.length)
    }
    if (primaryStep === 'setup') {
      return format($t('GisStandard.Setup.Summary', 'Set up model · {0} change(s)'), model.setupLines.length)
    }
    if (primaryStep === 'fix') {
      return format($t('GisStandard.Fix.Summary', 'Fix floor types · {0} type(s) selected'), accepted.length)
    }
    return ''
  })

  const SEVERITY: Record<string, { tone: Tone; key: string; fallback: string }> = {
    error: { tone: 'danger', key: 'GisStandard.Severity.Error', fallback: 'Error' },
    warning: { tone: 'warning', key: 'GisStandard.Severity.Warning', fallback: 'Warning' },
    info: { tone: 'info', key: 'GisStandard.Severity.Info', fallback: 'Note' }
  }

  onMount(() =>
    on('document.changed', () => {
      documentGeneration += 1
      // A read in flight is for the last document: its reply is dropped, so end the wait here.
      inspectGeneration += 1
      loading = false
      rfaGeneration += 1
      documentSwitched = true
      model = null
      selectedMode = null
      applied = null
      rfaResult = null
      rfaError = null
      error = null
      ticked = new Set()
      validatingRfa = false
    })
  )

  async function inspect(modeOverride?: 'template' | 'project' | null) {
    const gen = ++inspectGeneration
    const explicitMode = modeOverride !== undefined ? modeOverride : selectedMode
    loading = true
    error = null
    try {
      const next = await request(
        'gisStandard.inspect',
        explicitMode ? { stationFolder: '', mode: explicitMode } : { stationFolder: '' }
      )
      if (gen !== inspectGeneration) return
      documentSwitched = false
      model = next
      ticked = initiallyTicked(next.proposals)
    } catch (err: any) {
      if (gen !== inspectGeneration) return
      error = err.message || $t('GisStandard.Error.Read', 'Could not read the model.')
    } finally {
      if (gen === inspectGeneration) {
        loading = false
      }
    }
  }

  async function changeReadinessMode(next: 'template' | 'project') {
    selectedMode = next
    await inspect(next)
  }

  async function apply(kind: 'setup' | 'prepareTemplate' | 'fix') {
    const docGen = documentGeneration
    const reviewStamp = model?.reviewStamp ?? null
    applying = kind
    error = null
    applied = null
    let refused = false
    try {
      const response: GisStandardApplyResponse =
        kind === 'setup'
          ? await request('gisStandard.setup', { reviewStamp })
          : kind === 'prepareTemplate'
            ? await request('gisStandard.prepareTemplate', model?.documentKey ? { documentKey: model.documentKey, reviewStamp } : { reviewStamp })
            : await request('gisStandard.fixFloorTypes', { accepted: accepted.map((proposal) => ({ floorTypeId: proposal.floorTypeId, standardTypeName: proposal.standardTypeName })), reviewStamp })
      if (docGen !== documentGeneration) return
      applied = {
        title:
          kind === 'setup'
            ? $t('GisStandard.Setup.Done', 'Set up model applied')
            : kind === 'prepareTemplate'
              ? prepareDoneLabel(readinessMode, $t)
              : format($t('GisStandard.Fix.Done', '{0} floor type(s) fixed'), accepted.length - response.skipped.length),
        log: response.log,
        skipped: response.skipped
      }
      void refreshReadiness()
    } catch (err: any) {
      if (docGen !== documentGeneration) return
      refused = err?.code === REVIEW_STALE
      error = refused ? staleMessage(err) : err.message || $t('GisStandard.Error.Apply', 'Revit did not apply the change. The model is unchanged.')
    } finally {
      applying = null
    }
    if (docGen === documentGeneration && !refused) {
      await inspect()
    }
  }

  /** Nothing was written: the preview stays as it was shown, and only Check again reads the model. */
  function staleMessage(err: { message?: string }) {
    return (
      err.message ||
      $t(
        'GisStandard.Refused.ReviewStale',
        'The model changed after it was checked, or another model is active now. Nothing was changed. Press Check again, review the preview, then apply it again.'
      )
    )
  }

  async function validateRfaFolder() {
    const gen = ++rfaGeneration
    validatingRfa = true
    rfaError = null
    try {
      const picked = await request('dialog.openFolder', {
        title: $t('GisStandard.Readiness.ValidateRfa.Title', 'Select a folder of .rfa family files')
      })
      if (gen !== rfaGeneration) return
      if (picked.error) {
        rfaError = picked.error
        return
      }
      if (!picked.path) {
        return
      }
      const next = await request('gisStandard.validateRfaFolder', { folderPath: picked.path })
      if (gen !== rfaGeneration) return
      rfaResult = next
    } catch (err: any) {
      if (gen !== rfaGeneration) return
      rfaError = err.message || $t('GisStandard.Readiness.ValidateRfa.Error', 'Could not validate the .rfa folder.')
    } finally {
      if (gen === rfaGeneration) {
        validatingRfa = false
      }
    }
  }

  // The audit's one-click repair: writes the standard type's values back onto a floor type with a standard name.
  async function resetFloorType(floorTypeId: number) {
    const docGen = documentGeneration
    const reviewStamp = model?.reviewStamp ?? null
    applying = 'reset'
    error = null
    applied = null
    let refused = false
    try {
      const response = await request('gisStandard.resetFloorType', { floorTypeId, reviewStamp })
      if (docGen !== documentGeneration) return
      applied = {
        title: response.log.length
          ? $t('GisStandard.ResetFloorType.Done', 'Floor type reset to the standard')
          : $t('GisStandard.ResetFloorType.Nothing', 'Nothing was reset'),
        log: response.log,
        skipped: response.skipped
      }
      void refreshReadiness()
    } catch (err: any) {
      if (docGen !== documentGeneration) return
      refused = err?.code === REVIEW_STALE
      error = refused ? staleMessage(err) : err.message || $t('GisStandard.Error.Apply', 'Revit did not apply the change. The model is unchanged.')
    } finally {
      applying = null
    }
    if (docGen === documentGeneration && !refused) {
      await inspect()
    }
  }

  function toggle(proposal: GisFloorTypeProposalItem, checked: boolean) {
    ticked = toggled(model?.proposals ?? [], ticked, proposal, checked)
  }

  async function select(ids: number[]) {
    try {
      await request('gisStandard.select', { elementIds: ids })
    } catch (err: any) {
      error = err.message || $t('GisStandard.Error.Select', 'Could not select the elements in Revit.')
    }
  }

  function severity(finding: GisAuditFindingItem) {
    return SEVERITY[finding.severity] ?? SEVERITY.info
  }
</script>

<ToolSheet
  title={$t('GisStandard.Title', 'GIS standard')}
  promise={$t('GisStandard.Promise', 'Check the model against the Kanizu GIS standard and bring it there. Nothing changes until you apply it.')}
>
  {#snippet actions()}
    {#if model}
      <Button icon="refresh-cw" onclick={() => inspect()} disabled={busy} busy={loading}>{$t('GisStandard.Refresh', 'Check again')}</Button>
    {:else}
      <Button variant="primary" icon="list-checks" onclick={() => inspect()} disabled={busy} busy={loading} aria-describedby={tab === 'standard' && !loading ? 'check-model-guide' : undefined}>
        {$t('GisStandard.CheckModel', 'Check model')}
      </Button>
    {/if}
  {/snippet}
  {#snippet summary()}
    {#if model}
      <SummaryStrip
        items={[
          { label: $t('GisStandard.Errors', 'Errors'), value: count('error'), tone: count('error') > 0 ? 'danger' : 'neutral' },
          { label: $t('GisStandard.Warnings', 'Warnings'), value: count('warning'), tone: count('warning') > 0 ? 'warning' : 'neutral' },
          { label: $t('GisStandard.Notes', 'Notes'), value: count('info') },
          {
            label: $t('GisStandard.Version', 'Standard version'),
            value: `${model.modelVersion || '–'} / ${model.standardVersion}`,
            tone: model.modelVersion === String(model.standardVersion) ? 'success' : 'warning',
            mono: true
          }
        ]}
      />
    {/if}
  {/snippet}

  <div class="flex flex-col gap-3">
    <Segmented
      label={$t('GisStandard.Tabs', 'GIS standard tools')}
      bind:value={tab}
      options={[
        { value: 'standard', label: $t('GisStandard.Tab.Standard', 'Standard'), icon: 'list-checks' },
        { value: 'parameters', label: $t('GisStandard.Tab.Parameters', 'Parameters'), icon: 'download' },
        { value: 'drift', label: $t('GisStandard.Tab.Drift', 'GDB edits'), icon: 'refresh-cw' },
        { value: 'network', label: $t('GisStandard.Tab.Network', 'Network'), icon: 'route' },
        { value: 'handover', label: $t('GisStandard.Tab.Handover', 'Handover'), icon: 'file-down' }
      ]}
    />

    {#if tab === 'parameters'}
      <ParametersPanel onfooter={(snippet) => (tabFooter = snippet)} />
    {:else if tab === 'drift'}
      <DriftPanel onfooter={(snippet) => (tabFooter = snippet)} />
    {:else if tab === 'network'}
      <NetworkPanel />
    {:else if tab === 'handover'}
      <HandoverPanel />
    {:else}
      {#if error}<Banner tone="danger" onclose={() => (error = null)}>{error}</Banner>{/if}

      {#if applied}
        <AppliedBanner
          title={applied.title}
          log={applied.log}
          skipped={applied.skipped}
          skippedTitle={format($t('GisStandard.Fix.Skipped', '{0} accepted floor type(s) were skipped because the model changed since the preview:'), applied.skipped.length)}
          onclose={() => (applied = null)}
        />
      {/if}

      {#if !model}
        {#if loading}
          <p class="text-small text-muted-foreground" role="status">{$t('GisStandard.Reading', 'Reading the model…')}</p>
        {:else}
          <div id="check-model-guide" data-testid="check-model-guide">
            <Banner tone="info" title={$t('GisStandard.CheckModel.Guide.Title', 'This model has not been checked yet')}>
              {#if documentSwitched}
                <p>{$t('GisStandard.CheckModel.Guide.DocumentChanged', 'The active model changed, so the last result was cleared.')}</p>
              {/if}
              <p>{$t('GisStandard.CheckModel.Guide.Body', 'Press Check model at the top of this page to read the active model against the Kanizu GIS standard. It changes nothing. On a large model it can take a while.')}</p>
            </Banner>
          </div>
        {/if}
      {:else}
        {#if model.exportBlockers.length}
          <Banner tone="danger" title={model.exportSummary}>
            <ul class="ml-4 list-disc">
              {#each model.exportBlockers as blocker, index (index)}<li>{blocker}</li>{/each}
            </ul>
          </Banner>
        {/if}

        {#if model.readiness}
          <ReadinessChecklist
            readiness={model.readiness}
            {busy}
            {validatingRfa}
            {rfaResult}
            {rfaError}
            onModeChange={changeReadinessMode}
            onValidateRfaFolder={validateRfaFolder}
            onSelectElements={select}
            onDismissRfaError={() => (rfaError = null)}
          />
        {/if}

        <Card title={$t('GisStandard.Setup.Title', 'Set up model')} description={$t('GisStandard.Setup.Description', 'Binds the shared parameters and adds the GIS_ materials and standard floor types. Nothing is deleted and no floor changes type.')}>
          {#if model.setupLines.length === 0}
            <p class="text-small text-muted-foreground">{format($t('GisStandard.Setup.Current', 'The model is on standard version {0}. Nothing to set up.'), model.standardVersion)}</p>
          {:else}
            <ul class="ml-4 max-h-56 list-disc overflow-y-auto text-small">
              {#each model.setupLines as line, index (index)}<li>{line}</li>{/each}
            </ul>
          {/if}
          {#snippet actions()}
            {#if setupIncluded}
              <span class="text-small text-muted-foreground" data-testid="setup-included-note">
                {$t('GisStandard.Setup.IncludedAbove', 'Included in the step above')}
              </span>
            {/if}
          {/snippet}
        </Card>

        <Card title={$t('GisStandard.Fix.Title', 'Fix floor types')} description={$t('GisStandard.Fix.Description', 'Gives each floor type without a category the category of the standard type it matches, and renames a type that has an old name. Floors keep their type.')}>
          {#if model.fixBlocker}
            <Banner tone="warning">{model.fixBlocker}</Banner>
          {:else if model.proposals.length === 0}
            <p class="text-small text-muted-foreground">{$t('GisStandard.Fix.None', 'No floor type needs a category that can be matched by name.')}</p>
          {:else}
            <Table maxHeight="40vh">
              <thead>
                <tr>
                  <th class="w-8"></th>
                  <th>{$t('GisStandard.Fix.FloorType', 'Floor type')}</th>
                  <th class="w-16 text-right">{$t('GisStandard.Fix.Floors', 'Floors')}</th>
                  <th>{$t('GisStandard.Fix.Becomes', 'Becomes')}</th>
                </tr>
              </thead>
              <tbody>
                {#each model.proposals as proposal (proposalKey(proposal))}
                  <tr>
                    <td>
                      <Checkbox
                        checked={ticked.has(proposalKey(proposal))}
                        onchange={(event) => toggle(proposal, event.currentTarget.checked)}
                        aria-label={`${proposal.floorTypeName} to ${proposal.standardTypeName}`}
                      />
                    </td>
                    <td class="max-w-0"><div class="truncate" title={proposal.floorTypeName}>{proposal.floorTypeName}</div></td>
                    <td class="text-right font-mono tabular-nums">{proposal.floorCount}</td>
                    <td class="max-w-0">
                      <div class="truncate" title={proposal.standardTypeName}>
                        {proposal.standardTypeName}
                        <span class="font-mono text-muted-foreground">{proposal.gisCategory}{proposal.gisRestriction ? `, ${proposal.gisRestriction}` : ''}</span>
                        {#if proposal.reason === 'words'}
                          <Chip tone="info" title={$t('GisStandard.Fix.ByWordsHint', 'Matched by words in the name, not the whole name. Check it.')}>{$t('GisStandard.Fix.ByWords', 'by words')}</Chip>
                        {:else if proposal.reason === 'oldName'}
                          <Chip tone="warning" title={$t('GisStandard.Fix.OldNameHint', 'An old floor type name. The standard has a new name for it.')}>{$t('GisStandard.Fix.OldName', 'old name')}</Chip>
                        {/if}
                        {#if (candidateCounts.get(proposal.floorTypeId) ?? 0) > 1}
                          <Chip tone="neutral" title={$t('GisStandard.Fix.ChooseOneHint', 'This floor type fits more than one standard type. Tick the one it is.')}>{$t('GisStandard.Fix.ChooseOne', 'choose one')}</Chip>
                        {/if}
                      </div>
                      {#if proposal.newName}
                        <div class="truncate text-small text-muted-foreground" title={proposal.newName}>
                          {format($t('GisStandard.Fix.RenamesTo', 'renames to {0}'), proposal.newName)}
                        </div>
                      {/if}
                      {#if (candidateCounts.get(proposal.floorTypeId) ?? 0) > 1}
                        <div class="whitespace-normal text-small text-muted-foreground">
                          {allFloorsHint($t('GisStandard.Fix.AllFloors', 'All {0} floors of this type become {1}. If some belong to the other choice, duplicate the type for those floors first.'), proposal)}
                        </div>
                      {/if}
                    </td>
                  </tr>
                {/each}
              </tbody>
            </Table>
          {/if}
          {#if model.unmatched.length > 0}
            <details class="mt-2 rounded-control border border-border px-3 py-2 text-small">
              <summary class="cursor-pointer">{format($t('GisStandard.Fix.Unmatched', '{0} floor type(s) match no standard type: decide by hand'), model.unmatched.length)}</summary>
              <ul class="mt-1 max-h-40 overflow-y-auto">
                {#each model.unmatched as floorType (floorType.floorTypeId)}
                  <li class="flex items-center justify-between gap-2 py-0.5">
                    <span class="truncate">{floorType.name} <span class="text-muted-foreground">({floorType.floorIds.length})</span></span>
                    <Button size="sm" variant="ghost" icon="crosshair" onclick={() => select(floorType.floorIds)}>{$t('GisStandard.Select', 'Select')}</Button>
                  </li>
                {/each}
              </ul>
            </details>
          {/if}
        </Card>

        <Card title={$t('GisStandard.Audit.Title', 'Audit')} description={$t('GisStandard.Audit.Description', 'What would need fixing by hand after a GDB export. Errors make the export come out wrong; warnings make it guess.')}>
          {#if findings.length === 0}
            <p class="text-small text-muted-foreground">{$t('GisStandard.Audit.Clean', 'Nothing to fix.')}</p>
          {:else}
            <ul class="flex flex-col divide-y divide-border">
              {#each findings as finding, index (index)}
                <li class="flex items-start gap-2 py-1.5 text-small">
                  <Chip tone={severity(finding).tone}>{$t(severity(finding).key, severity(finding).fallback)}</Chip>
                  <span class="min-w-0 flex-1"><span class="text-muted-foreground">{finding.topic}:</span> {finding.message}</span>
                  {#if finding.fix === 'resetFloorType'}
                    <Button size="sm" icon="rotate-ccw" onclick={() => resetFloorType(finding.fixTargetId)} disabled={busy} busy={applying === 'reset'}>
                      {$t('GisStandard.ResetFloorType', 'Reset to standard')}
                    </Button>
                  {/if}
                  {#if finding.elementIds.length}
                    <Button size="sm" variant="ghost" icon="crosshair" onclick={() => select(finding.elementIds)}>
                      {format($t('GisStandard.SelectCount', 'Select {0}'), finding.elementIds.length)}
                    </Button>
                  {/if}
                </li>
              {/each}
            </ul>
          {/if}
        </Card>
      {/if}
    {/if}
  </div>

  {#snippet footer()}
    {#if tab === 'standard' && model && primaryStep !== null}
      <ContinueBar context={standardFooterSummary}>
        {#if canFix && primaryStep !== 'fix'}
          <Button variant="secondary" icon="check" onclick={() => apply('fix')} disabled={busy || accepted.length === 0} busy={applying === 'fix'}>
            {format($t('GisStandard.Fix.Apply', 'Apply to {0} type(s)'), accepted.length)}
          </Button>
        {/if}
        {#if primaryStep === 'prepareTemplate' && model.readiness}
          <UiButton
            disabled={busy || !model.readiness.canPrepareTemplate}
            pendingAnnouncement={preparePendingLabel(readinessMode, $t)}
            onclick={() => apply('prepareTemplate')}
            class="inline-flex h-7 shrink-0 items-center justify-center gap-1.5 rounded-control border border-primary bg-primary px-3 text-body font-medium leading-none text-primary-foreground transition-colors hover:enabled:bg-primary/90 data-disabled:cursor-not-allowed data-disabled:opacity-55 data-pending:opacity-75"
          >
            {#if applying === 'prepareTemplate'}
              <Icon name="loader-circle" size={14} class="animate-spin kit-loading" />
            {:else}
              <Icon name="layers" size={14} />
            {/if}
            {prepareLabel}
          </UiButton>
        {:else if primaryStep === 'setup'}
          <Button variant="primary" icon="check" onclick={() => apply('setup')} disabled={busy} busy={applying === 'setup'}>
            {format($t('GisStandard.Setup.Apply', 'Apply {0} change(s)'), model.setupLines.length)}
          </Button>
        {:else if primaryStep === 'fix'}
          <Button variant="primary" icon="check" onclick={() => apply('fix')} disabled={busy || accepted.length === 0} busy={applying === 'fix'}>
            {format($t('GisStandard.Fix.Apply', 'Apply to {0} type(s)'), accepted.length)}
          </Button>
        {/if}
      </ContinueBar>
    {:else if (tab === 'drift' || tab === 'parameters') && tabFooter}
      {@render tabFooter()}
    {/if}
  {/snippet}
</ToolSheet>
