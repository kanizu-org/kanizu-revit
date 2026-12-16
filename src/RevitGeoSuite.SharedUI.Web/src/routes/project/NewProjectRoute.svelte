<script lang="ts">
  import { untrack } from 'svelte'
  import type { NewProjectLevelItem, NewProjectStateResponse, NewProjectValidateRequest, NewProjectValidateResponse } from '$lib/bridge/contracts.generated'
  import { request } from '$lib/bridge/rpc'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Checkbox, Field, Input, ProgressCard, Result, Segmented, Select, Table } from '$lib/kit'
  import { ContinueBar, ToolSheet, format } from '$lib/shell'
  import { projectSnapshot } from '$lib/project/snapshot'
  import { cancelNewProjectJob, clearRun, generateStarterKit, run, runNewProject, starterKit } from '$lib/project/newProjectJob'

  let current = $state<NewProjectStateResponse>()
  let reading = $state(true)
  let switched = $state(false)
  let error = $state('')
  let validation = $state<NewProjectValidateResponse | null>(null)
  let readGeneration = 0
  let mode = $state('createFromTemplate')
  let template = $state('')
  let station = $state('')
  let code = $state('')
  let slug = $state('')
  let federation = $state('standalone')
  let hub = $state('')
  let levels = $state<NewProjectLevelItem[]>([])
  let worksharing = $state(false)
  let exportPlans = $state(true)
  let workingPlans = $state(true)
  let areaPlans = $state(true)
  let clearIdentity = $state(false)

  const create = $derived(mode === 'createFromTemplate')
  const busy = $derived($run.running || $starterKit.running)
  const active = $derived($run.running ? $run : $starterKit)
  const outcome = $derived($run.result)
  const target = $derived($run.target?.documentTitle || $run.target?.saveAsRvtPath)
  const identity = $derived(current?.staleIdentity)
  const blocked = $derived(reading || busy || !current || (create ? !template.trim() :
    !current.hasEditableActiveDocument || identity?.isShowcaseModel || (identity?.hasStaleIdentity && !clearIdentity)))
  const snapshotKey = $derived(JSON.stringify([$projectSnapshot.documentId, $projectSnapshot.revision]))

  $effect(() => {
    snapshotKey
    untrack(() => void readState())
  })

  async function readState() {
    const mine = ++readGeneration
    reading = true
    clearIdentity = false
    validation = null
    error = ''
    try {
      const next = await request('newProject.getState', {})
      if (mine !== readGeneration) return
      if (!current) {
        mode = next.defaultMode
        template = next.defaultTemplatePath ?? ''
        station = next.initialStationName
        worksharing = next.initialEnableWorksharing
        levels = next.defaultLevels.map(level => ({ ...level }))
      } else if (!create && current.documentId !== next.documentId) {
        switched = true
        station = next.initialStationName
        worksharing = next.initialEnableWorksharing
      }
      current = next
      reading = false
    } catch (err) {
      if (mine === readGeneration) error = (err as Error).message
    }
  }

  // A new kit is selected once, including when the job finished on a different page.
  $effect(() => {
    const path = $starterKit.pendingGeneratedTemplatePath
    if (!path || !current || reading) return
    template = path
    mode = 'createFromTemplate'
    clearIdentity = false
    validation = null
    starterKit.update(job => ({ ...job, pendingGeneratedTemplatePath: null }))
  })

  function addLevel() {
    const last = levels.at(-1)
    levels.push({ name: '', ordinal: (last?.ordinal ?? -1) + 1, elevationMeters: last ? last.elevationMeters + 4.5 : 0 })
    invalidate()
  }

  function resetLevels() {
    levels = current!.defaultLevels.map(level => ({ ...level }))
    invalidate()
  }

  function invalidate() {
    ++readGeneration
    validation = null
    error = ''
  }

  async function browse() {
    invalidate()
    try {
      const file = await request('dialog.openFile', {
        title: $t('Project.New.Template', 'Revit template (.rte)'), initialPath: template, filter: 'rte', multiSelect: false
      })
      if (file.path) template = file.path
      if (file.error) error = file.error
    } catch (err) { error = (err as Error).message }
  }

  function fields(): NewProjectValidateRequest {
    return {
      initializationMode: mode, templatePath: create ? template : null, stationName: station, stationCode: code,
      buildingSlug: slug, federationMode: federation, hubModelId: federation === 'spoke' ? hub : null,
      levels: $state.snapshot(levels), enableWorksharing: worksharing, createExportPlanViews: exportPlans,
      createWorkingPlanViews: workingPlans, createAreaPlanViews: areaPlans, clearStaleIdentity: !create && clearIdentity
    }
  }

  async function validate(input: NewProjectValidateRequest) {
    const mine = ++readGeneration
    error = ''
    validation = null
    if (levels.some(l => !Number.isInteger(l.ordinal) || !Number.isFinite(l.elevationMeters))) {
      error = $t('Project.New.Numbers', 'Enter a whole ordinal and a numeric elevation for every level.')
      return null
    }
    try {
      const plan = await request('newProject.validate', input)
      if (mine !== readGeneration) return null
      validation = plan
      return plan
    } catch (err) {
      if (mine === readGeneration) error = (err as Error).message
      return null
    }
  }

  function submit() {
    if (!current || blocked) return
    const input = fields()
    const binding = create ? {} : { documentId: current.documentId, revision: current.revision }
    void runNewProject({ ...input, ...binding }, create ? null : current.documentTitle, () => validate(input), $t('Project.New.Save', 'Save project as (.rvt)'))
  }
</script>

<ToolSheet title={$t('Project.None.NewProject', 'New project')} promise={$t('Project.New.Intro', 'Create a station project or initialize the open model for GIS authoring.')}>
  <div class="flex flex-col gap-3">
    {#if busy}
      <ProgressCard title={$starterKit.running ? $t('Project.New.Generate', 'Generate Starter Kit') : $t('Project.None.NewProject', 'New project')}
        message={active.progress?.message ?? ''} percent={active.progress?.percent || null}
        oncancel={active.handle ? cancelNewProjectJob : null} cancelDisabled={active.cancelling}
        cancelLabel={active.cancelling ? $t('Project.New.Cancelling', 'Cancelling…') : $t('Project.New.Cancel', 'Cancel')} />
      {#if $run.running && target}<p class="break-all text-small text-muted-foreground">{target}</p>{/if}
    {:else if outcome}
      <Result tone={outcome.postInitReady ? 'success' : 'warning'}
        title={outcome.createdFromTemplate ? $t('Project.New.Saved', 'Project saved') : $t('Project.New.Initialized', 'Initialized in Revit')}>
        <p class="break-all font-medium text-foreground">{target || outcome.documentTitle}</p>
        {#if outcome.openedInRevit && outcome.postInitReady}<p>{$t('Project.New.Ready', 'Ready and open in Revit')}</p>{/if}
        <p class="break-all font-mono tabular-nums">{outcome.modelId}</p>
        <p>{format($t('Project.New.Summary', '{0} levels · {1} views · {2} worksets'), outcome.levels.length, outcome.createdViews.length, outcome.createdWorksets.length)}</p>
        {#if outcome.templateSeedSummary}<p>{outcome.templateSeedSummary}</p>{/if}
        {#snippet actions()}
          <Button onclick={() => { clearRun(); void readState() }}>{$t('Project.New.Another', 'Start another')}</Button>
          <Button variant="primary" onclick={() => (window.location.hash = '/project')}>{$t('Project.New.Project', 'Open Project')}</Button>
        {/snippet}
      </Result>
      {#if !outcome.openedInRevit}
        <Banner tone="warning" title={$t('Project.New.NotOpened', 'Saved but not opened. Open this file in Revit:')}><span class="break-all">{outcome.savedRvtPath}</span></Banner>
      {:else if !outcome.postInitReady}
        <Banner tone="warning" title={$t('Project.New.Kept', 'Readiness checks found issues. Changes were kept in the document.')}>
          {#each outcome.postInitReadinessFailures as failure}<p>{failure}</p>{/each}
        </Banner>
      {/if}
      {#each outcome.warnings as warning}<Banner tone="warning">{warning}</Banner>{/each}
    {:else}
      {#if $run.error || $starterKit.error}
        <Banner tone="danger" title={$run.errorCode ?? $starterKit.errorCode ?? undefined}>
          {#if $run.error && target}<p class="break-all">{target}</p>{/if}
          {$run.error || $starterKit.error}
        </Banner>
      {:else if $run.cancelled || $starterKit.cancelled}
        <Banner tone="warning">{$t('Project.New.Cancelled', 'Cancelled')} {$run.cancelled ? target ?? '' : ''}</Banner>
      {:else if $starterKit.result}
        <Banner tone="success">{$t('Project.New.Generated', 'Starter Kit generated')}: {$starterKit.result.templatePath}</Banner>
      {/if}
      {#if error}<Banner tone="danger">{error}</Banner>{/if}
      {#if reading}
        {#if error}<Button onclick={readState}>{$t('Project.New.Retry', 'Retry')}</Button>
        {:else}<p role="status">{$t('Project.Reading', 'Reading the project…')}</p>{/if}
      {:else if current}
        <fieldset class="flex min-w-0 flex-col gap-3" oninput={invalidate}>
          <Card title={$t('Project.New.Mode', 'Mode')} description={`Revit ${current.revitYear} · Starter Kit ${current.kitVersion}`}>
            <Segmented label={$t('Project.New.Mode', 'Mode')} bind:value={mode} onchange={() => { clearIdentity = false; switched = false; invalidate() }} options={[
              { value: 'createFromTemplate', label: $t('Project.New.CreateMode', 'Create from template') },
              { value: 'initializeOpenDocument', label: $t('Project.New.OpenMode', 'Initialize open document'), disabled: !current.hasEditableActiveDocument }
            ]} />
          </Card>
          {#if create}
            <Card title={$t('Project.New.Paths', 'Template and destination')}>
              <Field id="template" label={$t('Project.New.Template', 'Revit template (.rte)')} hint={$t('Project.New.Destination', 'Create project opens Save As. Choose the destination .rvt there.')}>
                <div class="flex flex-wrap gap-2">
                  <Input id="template" class="flex-1" mono bind:value={template} />
                  <Button onclick={browse}>{$t('Project.New.Browse', 'Browse…')}</Button>
                  <Button onclick={() => generateStarterKit(current!.defaultStarterKitOutputDir, $t('Project.New.SelectFolder', 'Choose a Starter Kit output folder'))}>{$t('Project.New.Generate', 'Generate Starter Kit')}</Button>
                </div>
              </Field>
            </Card>
          {:else}
            <Card title={current.documentTitle || $t('Project.New.OpenMode', 'Initialize open document')}>
              {#if switched}<Banner tone="warning">{$t('Project.New.Switched', 'The active document changed. Review the new target and settings before initializing.')}</Banner>{/if}
              {#if !current.hasEditableActiveDocument}<Banner tone="danger">{$t('Project.New.NotEditable', 'Open an editable Revit project.')}</Banner>
              {:else if identity?.isShowcaseModel}<Banner tone="danger">{$t('Project.New.Showcase', 'Showcase models cannot be initialized.')}</Banner>
              {:else if identity?.hasStaleIdentity}
                <Banner tone="warning" title={$t('Project.New.Identity', 'This document already has Kanizu identity data.')}>
                  {#each identity.findings as finding}<p>{finding.message}</p>{/each}
                </Banner>
                <Checkbox bind:checked={clearIdentity} label={$t('Project.New.Clear', 'Clear existing model, level and element identities and station link')} />
              {/if}
            </Card>
          {/if}
          <Card title={$t('Project.New.Station', 'Station and federation')}>
            <div class="grid grid-cols-2 gap-2">
              <Field id="station" label={$t('Project.New.Name', 'Station name')} required><Input id="station" bind:value={station} /></Field>
              <Field id="code" label={$t('Project.New.Code', 'Station code')}><Input id="code" bind:value={code} /></Field>
              <Field id="slug" label={$t('Project.New.Slug', 'Building slug')}><Input id="slug" bind:value={slug} /></Field>
              <Field id="federation" label={$t('Project.New.Federation', 'Federation')}>
                <Select id="federation" bind:value={federation} options={[
                  { value: 'standalone', label: $t('Project.New.Standalone', 'Standalone') }, { value: 'hub', label: $t('Project.New.Hub', 'Hub') },
                  { value: 'spoke', label: $t('Project.New.Spoke', 'Spoke') }, { value: 'independent', label: $t('Project.New.Independent', 'Independent') }
                ]} />
              </Field>
              {#if federation === 'spoke'}<Field id="hub" label={$t('Project.New.HubId', 'Hub model ID')} required><Input id="hub" mono bind:value={hub} /></Field>{/if}
            </div>
          </Card>
          <Card title={$t('Project.New.Levels', 'Levels')}>
            {#snippet actions()}
              <Button size="sm" onclick={addLevel}>{$t('Project.New.Add', 'Add level')}</Button>
              <Button size="sm" variant="ghost" onclick={resetLevels}>{$t('Project.New.Reset', 'Reset defaults')}</Button>
            {/snippet}
            <Table>
              <thead><tr><th>{$t('Project.New.Level', 'Name')}</th><th>{$t('Project.New.Short', 'Short name')}</th><th>{$t('Project.New.Ordinal', 'Ordinal')}</th><th>{$t('Project.New.Height', 'Elevation (m)')}</th><th></th></tr></thead>
              <tbody>
                {#each levels as level, i}
                  <tr>
                    <td><Input aria-label={$t('Project.New.Level', 'Name')} bind:value={level.name} /></td>
                    <td><Input aria-label={$t('Project.New.Short', 'Short name')} bind:value={level.shortName} /></td>
                    <td><Input aria-label={$t('Project.New.Ordinal', 'Ordinal')} mono type="number" bind:value={level.ordinal} /></td>
                    <td><Input aria-label={$t('Project.New.Height', 'Elevation (m)')} mono type="number" step="any" bind:value={level.elevationMeters} /></td>
                    <td><Button variant="ghost" size="sm" onclick={() => { levels.splice(i, 1); invalidate() }}>{$t('Project.New.Remove', 'Remove')}</Button></td>
                  </tr>
                {/each}
              </tbody>
            </Table>
          </Card>
          <Card title={$t('Project.New.Views', 'Worksets and views')}>
            <div class="grid grid-cols-2 gap-2">
              <Checkbox bind:checked={worksharing} label={$t('Project.New.Worksharing', 'Enable worksharing and Kanizu worksets')} />
              <Checkbox bind:checked={exportPlans} label={$t('Project.New.Export', 'GIS export plans')} />
              <Checkbox bind:checked={workingPlans} label={$t('Project.New.Working', 'Working plans')} />
              <Checkbox bind:checked={areaPlans} label={$t('Project.New.Area', 'Area plans')} />
            </div>
          </Card>
        </fieldset>
        {#if validation}
          {#each validation.errors as item}<Banner tone="danger">{item.message}</Banner>{/each}
          {#each validation.warnings as item}<Banner tone="warning">{item.message}</Banner>{/each}
          {#if validation.isValid}<p class="text-small">{validation.projectKey} · {format($t('Project.New.Summary', '{0} levels · {1} views · {2} worksets'), levels.length, validation.plannedViewCount, validation.plannedWorksetCount)}</p>{/if}
        {/if}
      {/if}
    {/if}
  </div>
  {#snippet footer()}
    {#if !outcome && !busy}
      <ContinueBar context={create ? undefined : current?.documentTitle ?? undefined}>
        <Button disabled={blocked} onclick={() => validate(fields())}>{$t('Project.New.Validate', 'Check settings')}</Button>
        <Button disabled={blocked} variant="primary" onclick={submit}>{create ? $t('Project.New.Create', 'Create project') : $t('Project.New.Initialize', 'Initialize document')}</Button>
      </ContinueBar>
    {/if}
  {/snippet}
</ToolSheet>
