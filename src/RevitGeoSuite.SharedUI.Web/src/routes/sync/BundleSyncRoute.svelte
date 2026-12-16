<script lang="ts">
  import { get } from 'svelte/store'
  import type { BootstrapCreateInspectResponse } from '$lib/bridge/contracts.generated'
  import { BridgeError, request } from '$lib/bridge/rpc'
  import { currentLanguage, t } from '$lib/i18n'
  import { Banner, Button, Card, Checkbox, Chip, Field, Input, ProgressCard, Segmented } from '$lib/kit'
  import { ContinueBar, ToolSheet, format } from '$lib/shell'
  import { isReviewCode, refusalMessage } from '$lib/project/bootstrapSync'
  import { bundleSyncJob as job, cancelBundleJob, clearBundleJob, createFromBundle, receiveBundle, type BundleFields } from '$lib/project/bundleSyncJob'
  import { ALL_PARTS, PARTS, actionLabel, countByAction, receiveOptions } from '$lib/project/receive'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'
  import ReceiveResult from './ReceiveResult.svelte'

  const defaults = (): BundleFields => ({ manifestPath: '', saveAsRvtPath: '', explicitTemplatePath: '', dxfOutputDirectory: '', parts: { ...ALL_PARTS } })
  const previous = get(job).target
  let fields = $state<BundleFields>(previous ? { ...previous, parts: { ...previous.parts } } : defaults())
  let plan = $state<BootstrapCreateInspectResponse | null>(null)
  let stale = $state(false)
  let reviewing = $state(false)
  let picking = $state(false)
  let error = $state('')
  let errorCode = $state('')
  let inspectGeneration = 0

  // The snapshot has no editability flag. Only the mode switch depends on the active document.
  const activeId = $derived(hasProject($projectSnapshot) ? $projectSnapshot.documentId : null)
  let editableId = $state<string | null>(null)
  $effect(() => {
    const id = activeId
    editableId = null
    if (!id) return
    let current = true
    void request('newProject.getState', {}).then(state => {
      if (current && state?.hasEditableActiveDocument && state.documentId === id) editableId = id
    }).catch(() => { /* A failed read leaves the open-document option unavailable. */ })
    return () => { current = false }
  })

  const station = $derived(plan && (($currentLanguage === 'japanese' && plan.stationNameJa) || plan.stationName || plan.stationId))
  const message = $derived($job.error || error)
  const code = $derived($job.errorCode || errorCode)
  const refusal = $derived(code === 'BOOTSTRAP_SYNC_BUSY' ? $t('Sync.Bundle.Busy', 'Another Kanizu sync is running. Review again when it finishes.')
    : isReviewCode(code) ? refusalMessage(code, message) : '')
  const runnable = $derived(!!plan?.planId && !!plan.saveAsRvtPath && !!fields.saveAsRvtPath.trim() && !plan.templateSeed.resolutionError && !picking && !reviewing)

  function invalidate() {
    stale ||= !!plan || reviewing || !!$job.target
    inspectGeneration++
    reviewing = false
    plan = null
    error = errorCode = ''
    clearBundleJob()
  }

  type PathKey = Exclude<keyof BundleFields, 'parts'>
  async function browse(key: PathKey) {
    if (picking) return
    picking = true
    try {
      const response = key === 'saveAsRvtPath' ? await request('dialog.saveFile', { filter: 'rvt', fileName: plan?.defaultRvtFileName ?? 'station.rvt' })
        : key === 'dxfOutputDirectory' ? await request('dialog.openFolder', { initialPath: fields.dxfOutputDirectory })
        : await request('dialog.openFile', { filter: key === 'manifestPath' ? 'bootstrap' : 'rte', multiSelect: false })
      if (response.error) throw new Error(response.error)
      const path = response.path || ('paths' in response && Array.isArray(response.paths) && response.paths[0])
      if (path) {
        fields[key] = path
        invalidate()
      }
    } catch (err) {
      error = err instanceof Error ? err.message : String(err)
    } finally {
      picking = false
    }
  }

  async function inspect() {
    if (reviewing || picking || !fields.manifestPath.trim()) return
    invalidate()
    stale = false
    reviewing = true
    const mine = inspectGeneration
    try {
      const preview = await request('bootstrapSync.create.inspect', {
        ...receiveOptions(fields.manifestPath.trim(), fields.parts, []), saveAsRvtPath: fields.saveAsRvtPath.trim() || null,
        explicitTemplatePath: fields.explicitTemplatePath.trim() || null, dxfOutputDirectory: fields.dxfOutputDirectory.trim() || null
      })
      if (mine === inspectGeneration) plan = preview
    } catch (err) {
      if (mine !== inspectGeneration) return
      error = err instanceof Error ? err.message : String(err)
      errorCode = err instanceof BridgeError ? err.code : ''
    } finally {
      if (mine === inspectGeneration) reviewing = false
    }
  }

  function create() {
    if (!runnable || !plan?.planId || !plan.saveAsRvtPath || $job.running) return
    void createFromBundle(plan.planId, station || plan.stationId, { ...fields, saveAsRvtPath: plan.saveAsRvtPath })
    plan = null
  }
</script>

{#snippet pathField(key: PathKey, label: string)}
  <Field id={key} {label}>
    <div class="flex gap-2">
      <Input id={key} mono bind:value={fields[key]} oninput={invalidate} />
      <Button onclick={() => browse(key)}>{$t('Project.New.Browse', 'Browse…')}</Button>
    </div>
  </Field>
{/snippet}

<ToolSheet title={$t('Project.None.SyncBundle', 'Sync from Kanizu bundle')} promise={$t('Sync.Bundle.Intro', 'Review a station bundle before creating a new Revit project. Opening this page changes nothing.')}>
  <div class="flex flex-col gap-3">
    {#if $job.running}
      <ProgressCard title={$job.target?.stationName ?? ''} message={$job.progress?.message ?? ''} percent={$job.progress?.percent || null}
        oncancel={cancelBundleJob} cancelDisabled={$job.cancelling}
        cancelLabel={$job.cancelling ? $t('Project.New.Cancelling', 'Cancelling…') : $t('Project.New.Cancel', 'Cancel')} />
      <p class="break-all font-mono text-small">{$job.target?.saveAsRvtPath}</p>
    {:else if $job.result}
      <ReceiveResult result={$job.result} title={$t('Project.New.Saved', 'Project saved')} />
    {:else}
      {#if message && !refusal}
        <Banner tone="danger">{message}</Banner>
      {:else if refusal || stale}
        <Banner tone="warning" title={$t('Sync.Receive.ReviewAgain', 'Review again')}>{refusal || $t('Sync.Bundle.Stale', 'The bundle settings changed. Review them again before creating the project.')}</Banner>
      {:else if $job.cancelled}
        <Banner tone="warning">{$t('Project.New.Cancelled', 'Cancelled')}</Banner>
      {/if}
      {#if $job.target}<p class="break-all text-small">{$job.target.stationName} · {$job.target.saveAsRvtPath}</p>{/if}
      {#if activeId && editableId === activeId}
        <Segmented label={$t('Project.New.Mode', 'Mode')} value="create" options={[
          { value: 'create', label: $t('Sync.Bundle.CreateMode', 'Create new station project (.rvt)') },
          { value: 'receive', label: format($t('Sync.Bundle.ReceiveMode', 'Re-sync into open project ({0})'), $projectSnapshot.title ?? '') }
        ]} onchange={() => receiveBundle(fields.manifestPath.trim())} />
      {/if}
      <fieldset class="flex min-w-0 flex-col gap-3" disabled={picking}>
        <Card title={$t('Sync.Bundle.Paths', 'Bundle and destination')}>
          <div class="flex flex-col gap-2">
            {@render pathField('manifestPath', 'kanizu-bootstrap.json')}
            {@render pathField('saveAsRvtPath', $t('Sync.Bundle.Destination', 'Project file (.rvt)'))}
            <details>
              <summary class="cursor-pointer text-small">{$t('Sync.Bundle.Advanced', 'Advanced paths')}</summary>
              <div class="mt-2 flex flex-col gap-2">
                {@render pathField('explicitTemplatePath', $t('Project.New.Template', 'Revit template (.rte)'))}
                {@render pathField('dxfOutputDirectory', $t('Sync.Review.Destination.Dxf', 'Reference DXF folder'))}
              </div>
            </details>
          </div>
        </Card>
        <Card title={$t('Sync.Receive.Parts', 'What to receive')}>
          <div class="grid grid-cols-1 gap-x-6 md:grid-cols-2">
            {#each PARTS as part (part.id)}
              <Checkbox bind:checked={fields.parts[part.id]} onchange={invalidate} label={$t(part.key, part.fallback)} hint={$t(part.hintKey, part.hint)} />
            {/each}
          </div>
        </Card>
      </fieldset>
      {#if plan}
        <Card title={station ?? plan.stationId}>
          <div class="flex flex-col gap-2 text-small">
            {#if plan.templateSeed.resolutionError}
              <Banner tone="danger">
                <p>{plan.templateSeed.resolutionError}</p>
                <Button onclick={() => browse('explicitTemplatePath')}>{$t('Sync.Bundle.ChooseTemplate', 'Choose .rte template')}</Button>
              </Banner>
            {:else}
              <Chip tone="info">{$t('Sync.Bundle.Provisional', 'Provisional — verified on open')}</Chip>
              <p class="break-all">{plan.templateSeed.description}</p>
            {/if}
            {#if !plan.saveAsRvtPath}
              <Banner tone="warning">{$t('Sync.Bundle.ChooseDestination', 'Choose a .rvt destination outside the bundle and review again.')}</Banner>
            {:else}
              <p class="break-all font-mono">{plan.saveAsRvtPath}</p>
            {/if}
            <dl class="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1">
              <dt>{$t('Sync.Review.Destination.Dxf', 'Reference DXF folder')}</dt><dd class="break-all font-mono">{plan.dxfOutputDirectory}</dd>
              <dt>{$t('Sync.Review.Act.Coordinates', 'Shared coordinates')}</dt><dd>EPSG:{plan.projectEpsg} · {actionLabel(plan.coordinateAction, $t)}</dd>
              <dt>{$t('Sync.Review.Act.Levels', 'Levels')}</dt><dd>{plan.levels.map(l => l.name).join(', ')}</dd>
              <dt>{$t('Sync.Receive.Part.SiteMap', 'Site map DXF')}</dt><dd>{actionLabel(plan.siteMapDxf.action, $t)}</dd>
              <dt>{$t('Sync.Receive.Part.Floors', 'Floor GDB DXFs')}</dt><dd>{countByAction(plan.floorGdbDxfs).map(f => `${f.count} × ${actionLabel(f.action, $t)}`).join(', ') || '—'}</dd>
              <dt>{$t('Sync.Receive.Part.Context', '3D context buildings')}</dt><dd>{actionLabel(plan.contextBuildings3D.action, $t)} · {plan.contextBuildings3D.buildingCount}</dd>
              <dt>{$t('Sync.Receive.Part.Shell', 'Station shell')}</dt><dd>{actionLabel(plan.shellImportAction, $t)}</dd>
              <dt>{$t('Sync.Receive.Part.Vertical', 'Stairs, escalators and lifts')}</dt><dd>{actionLabel(plan.verticalImportAction, $t)}</dd>
            </dl>
            {#each plan.warnings as warning}<Banner tone="warning">{warning}</Banner>{/each}
          </div>
        </Card>
      {/if}
    {/if}
  </div>
  {#snippet footer()}
    {#if !$job.running}
      <ContinueBar context={$job.target?.stationName ?? station ?? undefined}>
        {#if $job.result}
          <Button onclick={() => { clearBundleJob(); fields = defaults() }}>{$t('Sync.Bundle.Another', 'Create another')}</Button>
          <Button variant="primary" onclick={() => (window.location.hash = '/project')}>{$t('Sync.Receive.OpenProject', 'Open Project')}</Button>
        {:else}
          <Button onclick={inspect} busy={reviewing} disabled={picking || reviewing || !fields.manifestPath.trim()}>
            {plan || stale || message || $job.cancelled ? $t('Sync.Receive.ReviewAgain', 'Review again') : $t('Sync.Receive.Review', 'Review')}
          </Button>
          <Button variant="primary" onclick={create} disabled={!runnable}>{$t('Project.New.Create', 'Create project')}</Button>
        {/if}
      </ContinueBar>
    {/if}
  {/snippet}
</ToolSheet>
