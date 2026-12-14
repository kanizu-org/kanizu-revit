<!--
  Station shell import: reads Kanizu's station_shell.json handover file, previews native Revit
  walls (perimeter, partition, guard), wall-hosted OST_Doors openings, and KNZ_FIX_TicketGateBank
  ticket-gate banks, then builds them in one Revit Undo group with an atomic link sidecar for
  idempotent re-imports.
-->
<script lang="ts">
  import { request } from '$lib/bridge/rpc'
  import type {
    GisLevelOption,
    ShellImportApplyResponse,
    ShellImportInspectResponse,
    ShellImportLevelMappingItem,
    ShellImportLevelOverride,
    ShellImportPlanRequest,
    ShellImportPreviewResponse,
    ShellImportTypeOption,
    ShellImportWarningItem
  } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { format } from '$lib/shell'
  import { Banner, Button, Checkbox, Chip, Field, Input, ProgressCard, Result, Select, SummaryStrip, Table, type Tone } from '$lib/kit'
  import type { ShellImportPhase } from './types'

  let { phase = $bindable('options'), onhome }: { phase?: ShellImportPhase; onhome: () => void } = $props()

  const UNMATCHED = ''

  let path = $state('')
  let stationName = $state('')
  let levels = $state<ShellImportLevelMappingItem[]>([])
  let modelLevels = $state<GisLevelOption[]>([])
  let wallTypes = $state<ShellImportTypeOption[]>([])
  let openingFamilies = $state<ShellImportTypeOption[]>([])
  let ticketGateFamilies = $state<ShellImportTypeOption[]>([])
  let hasExistingLinkFile = $state(false)
  let inspectCounts = $state({
    walls: 0,
    perimeter: 0,
    partition: 0,
    guard: 0,
    openings: 0,
    hostedOpenings: 0,
    unhostedOpenings: 0,
    ticketGates: 0
  })
  let inspectWarnings = $state<ShellImportWarningItem[]>([])

  // User selections
  let levelSelectionByKanizuId = $state<Record<string, string>>({})
  let perimeterWallTypeId = $state('')
  let partitionWallTypeId = $state('')
  let guardWallTypeId = $state('')
  let includePerimeterWalls = $state(true)
  let includePartitionWalls = $state(true)
  let includeGuardWalls = $state(true)
  let includeOpenings = $state(true)
  let includeTicketGates = $state(true)
  let updateExistingOnChange = $state(true)

  let inspecting = $state(false)
  let previewing = $state(false)
  let preview = $state<ShellImportPreviewResponse | null>(null)
  let previewKey = $state('')
  let result = $state<ShellImportApplyResponse | null>(null)
  let error = $state<string | null>(null)

  const modelLevelOptions = $derived([
    { value: UNMATCHED, label: $t('ShellImport.UnmatchedLevel', 'Unmatched (skip)') },
    ...modelLevels.map((level) => ({
      value: String(level.id),
      label: `${level.name} (${(level.elevationFeet * 0.3048).toFixed(2)} m)`
    }))
  ])

  const wallTypeOptions = $derived([
    { value: '', label: $t('ShellImport.DefaultWallType', 'Default basic wall') },
    ...wallTypes.map((wt) => {
      const thickness = wt.thicknessMeters != null ? ` (${Math.round(wt.thicknessMeters * 1000)} mm)` : ''
      return {
        value: String(wt.id),
        label: wt.isStarterKit ? `${wt.name}${thickness} ★` : `${wt.name}${thickness}`
      }
    })
  ])

  const levelOverrides = $derived.by<ShellImportLevelOverride[]>(() => {
    const overrides: ShellImportLevelOverride[] = []
    for (const lvl of levels) {
      const selected = levelSelectionByKanizuId[lvl.kanizuLevelId]
      const autoMatched = lvl.matchedLevelId != null ? String(lvl.matchedLevelId) : UNMATCHED
      if (selected && selected !== autoMatched) {
        const numericId = Number(selected)
        if (Number.isFinite(numericId) && numericId > 0) {
          overrides.push({ kanizuLevelId: lvl.kanizuLevelId, revitLevelId: numericId })
        }
      }
    }
    return overrides
  })

  const payload = $derived<ShellImportPlanRequest>({
    path,
    levelOverrides,
    perimeterWallTypeId: perimeterWallTypeId ? Number(perimeterWallTypeId) : undefined,
    partitionWallTypeId: partitionWallTypeId ? Number(partitionWallTypeId) : undefined,
    guardWallTypeId: guardWallTypeId ? Number(guardWallTypeId) : undefined,
    doorSwingFamilyName: '',
    doorSlideFamilyName: '',
    doorAutoFamilyName: '',
    shutterFamilyName: '',
    openingFamilyName: '',
    ticketGateFamilyName: '',
    includePerimeterWalls,
    includePartitionWalls,
    includeGuardWalls,
    includeOpenings,
    includeTicketGates,
    updateExistingOnChange
  })

  const currentKey = $derived(JSON.stringify(payload))
  const previewCurrent = $derived(preview !== null && previewKey === currentKey)
  const hasFile = $derived(
    !!path && (levels.length > 0 || inspectCounts.walls + inspectCounts.openings + inspectCounts.ticketGates > 0)
  )
  const canPreview = $derived(hasFile && !inspecting && !previewing)
  const actionableCount = $derived(preview ? preview.createCount + preview.updateCount : 0)

  const loadedFamilyBadges = $derived([
    ...openingFamilies.filter((f) => f.isStarterKit),
    ...ticketGateFamilies.filter((f) => f.isStarterKit)
  ])

  function fileName(value: string): string {
    return value.split(/[\\/]/).pop() || value
  }

  function wallClassLabel(wallClass: string): string {
    return (
      {
        perimeter: $t('ShellImport.WallClass.Perimeter', 'Perimeter'),
        partition: $t('ShellImport.WallClass.Partition', 'Partition'),
        guard: $t('ShellImport.WallClass.Guard', 'Guard')
      }[wallClass] ?? wallClass
    )
  }

  function doorKindLabel(doorKind: string): string {
    return (
      {
        opening: $t('ShellImport.DoorKind.Opening', 'Opening'),
        swing: $t('ShellImport.DoorKind.Swing', 'Swing door'),
        slide: $t('ShellImport.DoorKind.Slide', 'Sliding door'),
        auto: $t('ShellImport.DoorKind.Auto', 'Automatic door'),
        shutter: $t('ShellImport.DoorKind.Shutter', 'Shutter'),
        transit_gate: $t('ShellImport.DoorKind.TransitGate', 'Transit gate')
      }[doorKind] ?? doorKind
    )
  }

  function modeLabel(mode: string): string {
    return (
      {
        NativeBasicWall: $t('ShellImport.Mode.NativeBasicWall', 'Native wall'),
        HostedDoorFamily: $t('ShellImport.Mode.HostedDoorFamily', 'Hosted door'),
        UnhostedOpening: $t('ShellImport.Mode.UnhostedOpening', 'Unhosted'),
        FamilyInstance: $t('ShellImport.Mode.FamilyInstance', 'Starter Kit family'),
        FallbackDirectShape: $t('ShellImport.Mode.FallbackDirectShape', 'DirectShape fallback'),
        Skipped: $t('ShellImport.Mode.Skipped', 'Skipped')
      }[mode] ?? mode
    )
  }

  function modeTone(mode: string): Tone {
    if (mode === 'NativeBasicWall' || mode === 'HostedDoorFamily' || mode === 'FamilyInstance') return 'success'
    if (mode === 'FallbackDirectShape' || mode === 'UnhostedOpening') return 'warning'
    return 'neutral'
  }

  function actionLabel(action: string): string {
    return (
      {
        Create: $t('ShellImport.Action.Create', 'Create'),
        Update: $t('ShellImport.Action.Update', 'Update'),
        SkipExisting: $t('ShellImport.Action.SkipExisting', 'Skip (unchanged)'),
        SkipUnmatchedLevel: $t('ShellImport.Action.SkipUnmatchedLevel', 'Skip (unmatched level)'),
        SkipUnhosted: $t('ShellImport.Action.SkipUnhosted', 'Skip (unhosted)'),
        SkipInvalid: $t('ShellImport.Action.SkipInvalid', 'Skip (invalid)'),
        SkipDisabled: $t('ShellImport.Action.SkipDisabled', 'Disabled')
      }[action] ?? action
    )
  }

  function actionTone(action: string): Tone {
    if (action === 'Create') return 'success'
    if (action === 'Update') return 'info'
    if (action === 'SkipUnmatchedLevel' || action === 'SkipUnhosted' || action === 'SkipInvalid') return 'warning'
    return 'neutral'
  }

  function warningText(warning: ShellImportWarningItem): string {
    const localized = warning.localizationKey
      ? $t(warning.localizationKey, warning.message || warning.localizationKey)
      : warning.message
    return warning.itemId ? `${warning.itemId}: ${localized}` : localized
  }

  function setLevelSelection(kanizuLevelId: string, value: string) {
    levelSelectionByKanizuId = { ...levelSelectionByKanizuId, [kanizuLevelId]: value }
  }

  function resolveWallTypeSelection(
    preserve: boolean,
    prevValue: string,
    defaultId: number | null | undefined,
    available: ShellImportTypeOption[]
  ): string {
    if (preserve && prevValue && available.some((wt) => String(wt.id) === prevValue)) {
      return prevValue
    }
    return defaultId != null ? String(defaultId) : ''
  }

  async function browse() {
    try {
      const response = await request('dialog.openFile', {
        initialPath: path,
        title: $t('ShellImport.Title', 'Station shell from Kanizu'),
        filter: 'json',
        multiSelect: false
      })
      if (response?.error) return void (error = response.error)
      const picked = response?.paths?.[0] ?? response?.path
      if (picked) await inspect(picked)
    } catch (err: any) {
      error = err.message || 'Failed to open file dialog'
    }
  }

  async function inspect(picked: string, options?: { preserveSelection?: boolean }) {
    if (!picked.toLowerCase().endsWith('.json')) {
      error = $t('ShellImport.Error.NotJson', 'Choose a Kanizu station_shell.json (.json) file.')
      return
    }

    const preserveSelection = options?.preserveSelection === true
    const prevSelections = { ...levelSelectionByKanizuId }
    const prevPerimeter = perimeterWallTypeId
    const prevPartition = partitionWallTypeId
    const prevGuard = guardWallTypeId

    inspecting = true
    error = null
    preview = null
    previewKey = ''
    try {
      const response: ShellImportInspectResponse = await request('shellImport.inspect', { path: picked })
      path = picked
      stationName = response.stationName || ''
      levels = response.levels
      modelLevels = response.modelLevels
      wallTypes = response.wallTypes
      openingFamilies = response.openingFamilies
      ticketGateFamilies = response.ticketGateFamilies
      hasExistingLinkFile = response.hasExistingLinkFile
      inspectCounts = {
        walls: response.wallCount,
        perimeter: response.perimeterWallCount,
        partition: response.partitionWallCount,
        guard: response.guardWallCount,
        openings: response.openingCount,
        hostedOpenings: response.hostedOpeningCount,
        unhostedOpenings: response.unhostedOpeningCount,
        ticketGates: response.ticketGateCount
      }
      inspectWarnings = response.warnings

      const validLevelIds = new Set(modelLevels.map((l) => String(l.id)))
      const nextSelections: Record<string, string> = {}
      for (const lvl of levels) {
        const prev = preserveSelection ? prevSelections[lvl.kanizuLevelId] : undefined
        if (prev && validLevelIds.has(prev)) {
          nextSelections[lvl.kanizuLevelId] = prev
        } else {
          nextSelections[lvl.kanizuLevelId] = lvl.matchedLevelId != null ? String(lvl.matchedLevelId) : UNMATCHED
        }
      }
      levelSelectionByKanizuId = nextSelections

      perimeterWallTypeId = resolveWallTypeSelection(preserveSelection, prevPerimeter, response.defaultPerimeterWallTypeId, wallTypes)
      partitionWallTypeId = resolveWallTypeSelection(preserveSelection, prevPartition, response.defaultPartitionWallTypeId, wallTypes)
      guardWallTypeId = resolveWallTypeSelection(preserveSelection, prevGuard, response.defaultGuardWallTypeId, wallTypes)
    } catch (err: any) {
      error = err.message || $t('ShellImport.Error.Read', 'Could not read the station shell file.')
    } finally {
      inspecting = false
    }
  }

  async function runPreview() {
    if (!canPreview) return
    previewing = true
    error = null
    const key = currentKey
    try {
      preview = await request('shellImport.preview', payload)
      previewKey = key
    } catch (err: any) {
      preview = null
      error = err.message || $t('ShellImport.Error.Preview', 'Could not plan station shell import.')
    } finally {
      previewing = false
    }
  }

  async function apply() {
    if (!previewCurrent || actionableCount === 0) return
    error = null
    result = null
    phase = 'running'
    try {
      result = await request('shellImport.apply', payload)
      phase = 'done'
    } catch (err: any) {
      error = err.message || $t('ShellImport.Error.Apply', 'Could not import station shell.')
      phase = 'failed'
    }
  }

  export function refreshAfterPrepare() {
    if (path && !inspecting && !previewing && phase === 'options') {
      void inspect(path, { preserveSelection: true })
    }
  }

  function startOver() {
    path = ''
    stationName = ''
    levels = []
    modelLevels = []
    wallTypes = []
    openingFamilies = []
    ticketGateFamilies = []
    hasExistingLinkFile = false
    inspectCounts = {
      walls: 0,
      perimeter: 0,
      partition: 0,
      guard: 0,
      openings: 0,
      hostedOpenings: 0,
      unhostedOpenings: 0,
      ticketGates: 0
    }
    inspectWarnings = []
    levelSelectionByKanizuId = {}
    perimeterWallTypeId = ''
    partitionWallTypeId = ''
    guardWallTypeId = ''
    preview = null
    previewKey = ''
    result = null
    error = null
    phase = 'options'
    onhome()
  }
</script>

{#if phase === 'running'}
  <ProgressCard
    title={$t('ShellImport.Applying', 'Building station shell…')}
    message={$t('ShellImport.ApplyingHint', 'Revit is creating native walls, hosted doors/openings, and ticket-gate banks in one Undo group.')}
  />
{:else if phase === 'done' && result}
  <Result
    tone={result.failed > 0 ? 'warning' : 'success'}
    title={format($t('ShellImport.Done', '{0} element(s) imported'), result.created + result.updated)}
  >
    <SummaryStrip
      items={[
        { label: $t('ShellImport.Summary.Created', 'Created'), value: result.created, tone: 'success' },
        { label: $t('ShellImport.Summary.Updated', 'Updated'), value: result.updated, tone: result.updated > 0 ? 'info' : 'neutral' },
        { label: $t('ShellImport.Summary.Skipped', 'Skipped'), value: result.skipped },
        { label: $t('ShellImport.Summary.Failed', 'Failed'), value: result.failed, tone: result.failed > 0 ? 'warning' : 'neutral' }
      ]}
    />
    <div class="mt-2 flex flex-wrap gap-1.5">
      <Chip tone={result.wallsCreated > 0 ? 'success' : 'neutral'}>{$t('ShellImport.Summary.Walls', 'Walls')}: {result.wallsCreated}</Chip>
      <Chip tone={result.openingsCreated > 0 ? 'success' : 'neutral'}>{$t('ShellImport.Summary.HostedOpenings', 'Hosted openings')}: {result.openingsCreated}</Chip>
      <Chip tone={result.ticketGatesCreated > 0 ? 'success' : 'neutral'}>{$t('ShellImport.Summary.TicketGates', 'Ticket gates')}: {result.ticketGatesCreated}</Chip>
    </div>
    {#if result.linkFilePath}
      <div class="mt-2 text-small text-muted-foreground">{$t('ShellImport.LinkFile', 'Link file')}</div>
      <div class="break-all font-mono text-small text-foreground">{result.linkFilePath}</div>
    {/if}
    {#if result.warnings.length > 0}
      <p class="mt-2 text-warning-text">{format($t('Import.Warnings', '{0} warning(s)'), result.warnings.length)}</p>
      <ul class="ml-4 max-h-28 list-disc overflow-y-auto text-small">
        {#each result.warnings.slice(0, 12) as warning, index (index)}
          <li title={warning.message}>{warningText(warning)}</li>
        {/each}
      </ul>
    {/if}
    <p class="mt-2 text-small text-muted-foreground">{$t('ShellImport.UndoHint', 'One Undo in Revit reverts all walls, doors, openings, and ticket-gate banks created or updated here.')}</p>
    {#snippet actions()}
      <Button variant="primary" onclick={startOver}>{$t('Common.Done', 'Done')}</Button>
    {/snippet}
  </Result>
{:else if phase === 'failed'}
  <Result tone="danger" title={$t('ShellImport.Failed', 'Could not import station shell')}>
    {error}
    {#snippet actions()}
      <Button icon="arrow-left" onclick={() => ((phase = 'options'), (error = null))}>{$t('Common.Back', 'Back')}</Button>
    {/snippet}
  </Result>
{:else}
  <div class="flex flex-col gap-3">
    {#if error}<Banner tone="danger" onclose={() => (error = null)}>{error}</Banner>{/if}

    <Field
      label={$t('ShellImport.File', 'Station shell JSON')}
      id="shell-import-path"
      hint={$t('ShellImport.FileHint', "Choose Kanizu's station_shell.json handover file to build native walls, wall-hosted doors/openings, and ticket-gate banks.")}
    >
      <div class="flex gap-1.5">
        <Input
          id="shell-import-path"
          class="min-w-0 flex-1"
          mono
          value={path ? fileName(path) : ''}
          title={path}
          readonly
          placeholder={$t('ShellImport.FilePlaceholder', 'Select a station_shell.json file…')}
        />
        <Button icon="folder-open" onclick={browse} disabled={inspecting}>{$t('Common.Browse', 'Browse')}</Button>
      </div>
    </Field>

    {#if inspecting}
      <p class="text-small text-muted-foreground">{$t('ShellImport.Reading', 'Reading station shell file…')}</p>
    {/if}

    {#if hasFile}
      {#if hasExistingLinkFile}
        <Banner tone="info">{$t('ShellImport.ExistingLinkHint', 'Previous import link file found — unchanged items will be skipped automatically.')}</Banner>
      {/if}

      {#if inspectWarnings.length > 0 && !preview}
        <Banner tone="warning">
          <ul class="ml-4 list-disc text-small">
            {#each inspectWarnings.slice(0, 8) as warning, index (index)}
              <li title={warning.message}>{warningText(warning)}</li>
            {/each}
          </ul>
        </Banner>
      {/if}

      <div class="flex flex-wrap items-center gap-1.5 text-small text-muted-foreground">
        {#if stationName}<span class="font-medium text-foreground">{stationName}</span><span>·</span>{/if}
        <Chip>{$t('ShellImport.Summary.Walls', 'Walls')}: {inspectCounts.walls}</Chip>
        <Chip>{$t('ShellImport.Summary.HostedOpenings', 'Hosted openings')}: {inspectCounts.hostedOpenings}</Chip>
        {#if inspectCounts.unhostedOpenings > 0}
          <Chip tone="warning">{$t('ShellImport.Summary.UnhostedOpenings', 'Unhosted openings')}: {inspectCounts.unhostedOpenings}</Chip>
        {/if}
        <Chip>{$t('ShellImport.Summary.TicketGates', 'Ticket gates')}: {inspectCounts.ticketGates}</Chip>
      </div>

      {#if loadedFamilyBadges.length > 0}
        <div class="flex flex-wrap items-center gap-1 text-caption text-muted-foreground">
          {#each loadedFamilyBadges as fam (fam.familyName)}
            <Chip tone="success">{fam.familyName}</Chip>
          {/each}
        </div>
      {/if}

      <div class="flex flex-col gap-2 rounded-control border border-border bg-card px-3 py-2">
        <div class="text-small font-medium text-foreground">{$t('ShellImport.WallTypesSection', 'Wall types')}</div>
        <Field label={$t('ShellImport.PerimeterWallType', 'Perimeter wall type')} id="shell-import-perimeter-wall-type">
          <Select id="shell-import-perimeter-wall-type" bind:value={perimeterWallTypeId} options={wallTypeOptions} />
        </Field>
        <Field label={$t('ShellImport.PartitionWallType', 'Partition wall type')} id="shell-import-partition-wall-type">
          <Select id="shell-import-partition-wall-type" bind:value={partitionWallTypeId} options={wallTypeOptions} />
        </Field>
        <Field label={$t('ShellImport.GuardWallType', 'Guard wall type')} id="shell-import-guard-wall-type">
          <Select id="shell-import-guard-wall-type" bind:value={guardWallTypeId} options={wallTypeOptions} />
        </Field>
      </div>

      {#if levels.length > 0}
        <div class="flex flex-col gap-1.5">
          <div class="text-small font-medium text-foreground">{$t('ShellImport.LevelMapping', 'Level mapping')}</div>
          <p class="text-caption text-muted-foreground">{$t('ShellImport.LevelMappingHint', 'Verify how Kanizu levels match your Revit levels, or pick an override.')}</p>
          <Table maxHeight="24vh">
            <thead>
              <tr>
                <th>{$t('ShellImport.KanizuLevel', 'Kanizu level')}</th>
                <th>{$t('ShellImport.RevitLevel', 'Revit level')}</th>
              </tr>
            </thead>
            <tbody>
              {#each levels as lvl (lvl.kanizuLevelId)}
                <tr>
                  <td class="align-middle">
                    <div class="flex items-center gap-1.5">
                      <span class="font-medium text-foreground">{lvl.kanizuLevelName}</span>
                      <span class="font-mono text-caption text-muted-foreground">{lvl.kanizuElevationMeters.toFixed(2)} m</span>
                    </div>
                  </td>
                  <td>
                    <Select
                      id={`shell-level-${lvl.kanizuLevelId}`}
                      value={levelSelectionByKanizuId[lvl.kanizuLevelId] ?? UNMATCHED}
                      options={modelLevelOptions}
                      onchange={(event) => setLevelSelection(lvl.kanizuLevelId, event.currentTarget.value)}
                    />
                  </td>
                </tr>
              {/each}
            </tbody>
          </Table>
        </div>
      {/if}

      <div class="flex flex-col gap-1.5 rounded-control border border-border bg-card px-3 py-2">
        <div class="text-small font-medium text-foreground">{$t('ShellImport.IncludeSection', 'Elements to import')}</div>
        <div class="grid grid-cols-2 gap-1.5">
          <Checkbox bind:checked={includePerimeterWalls} label={`${$t('ShellImport.Include.PerimeterWalls', 'Perimeter walls')} (${inspectCounts.perimeter})`} />
          <Checkbox bind:checked={includePartitionWalls} label={`${$t('ShellImport.Include.PartitionWalls', 'Partition walls')} (${inspectCounts.partition})`} />
          <Checkbox bind:checked={includeGuardWalls} label={`${$t('ShellImport.Include.GuardWalls', 'Guard walls')} (${inspectCounts.guard})`} />
          <Checkbox bind:checked={includeOpenings} label={`${$t('ShellImport.Include.Openings', 'Hosted doors & openings')} (${inspectCounts.openings})`} />
          <Checkbox bind:checked={includeTicketGates} label={`${$t('ShellImport.Include.TicketGates', 'Ticket-gate banks')} (${inspectCounts.ticketGates})`} />
        </div>
        <div class="mt-1 border-t border-border pt-2">
          <Checkbox
            bind:checked={updateExistingOnChange}
            label={$t('ShellImport.UpdateExisting', 'Update existing linked elements when geometry changed')}
            hint={$t('ShellImport.UpdateExistingHint', 'Replaces only elements previously created by this import link file.')}
          />
        </div>
      </div>

      <Button icon="eye" onclick={runPreview} disabled={!canPreview} class="w-full">
        {previewing ? $t('ShellImport.Previewing', 'Planning station shell…') : $t('ShellImport.Preview', 'Preview')}
      </Button>
    {/if}

    {#if preview}
      <div class="flex flex-col gap-2 {previewCurrent ? '' : 'opacity-55'}">
        {#if !previewCurrent}
          <Banner tone="warning">{$t('ShellImport.Stale', 'Settings changed. Preview again before importing.')}</Banner>
        {/if}

        <SummaryStrip
          items={[
            { label: $t('ShellImport.Summary.Create', 'Create'), value: preview.createCount, tone: 'success' },
            { label: $t('ShellImport.Summary.Update', 'Update'), value: preview.updateCount, tone: preview.updateCount > 0 ? 'info' : 'neutral' },
            { label: $t('ShellImport.Summary.Skip', 'Skip'), value: preview.skipCount, tone: preview.skipCount > 0 ? 'warning' : 'neutral' }
          ]}
        />

        <div class="flex flex-wrap gap-1.5">
          <Chip tone={preview.wallCount > 0 ? 'success' : 'neutral'}>{$t('ShellImport.Summary.Walls', 'Walls')}: {preview.wallCount}</Chip>
          <Chip tone={preview.hostedOpeningCount > 0 ? 'success' : 'neutral'}>{$t('ShellImport.Summary.HostedOpenings', 'Hosted openings')}: {preview.hostedOpeningCount}</Chip>
          {#if preview.unhostedOpeningCount > 0}
            <Chip tone="warning">{$t('ShellImport.Summary.UnhostedOpenings', 'Unhosted openings')}: {preview.unhostedOpeningCount}</Chip>
          {/if}
          <Chip tone={preview.ticketGateCount > 0 ? 'success' : 'neutral'}>{$t('ShellImport.Summary.TicketGates', 'Ticket gates')}: {preview.ticketGateCount}</Chip>
          {#if preview.directShapeFallbackGateCount > 0}
            <Chip tone="warning">{$t('ShellImport.Summary.FallbackGates', 'Fallback DirectShape gates')}: {preview.directShapeFallbackGateCount}</Chip>
          {/if}
        </div>

        {#if preview.walls.length > 0}
          <div class="flex flex-col gap-1">
            <div class="text-small font-medium text-foreground">{format($t('ShellImport.Tab.Walls', 'Walls ({0})'), preview.walls.length)}</div>
            <Table maxHeight="24vh">
              <thead>
                <tr>
                  <th>{$t('ShellImport.Table.Wall', 'Wall')}</th>
                  <th>{$t('ShellImport.Table.Level', 'Level')}</th>
                  <th>{$t('ShellImport.Table.Mode', 'Build mode')}</th>
                  <th>{$t('ShellImport.Table.Action', 'Action')}</th>
                </tr>
              </thead>
              <tbody>
                {#each preview.walls as wall (wall.id)}
                  <tr>
                    <td class="max-w-0">
                      <div class="truncate font-medium text-foreground" title={`${wall.id} · ${wall.wallTypeName}`}>
                        {wallClassLabel(wall.wallClass)} · {wall.wallTypeName}
                      </div>
                      <div class="truncate text-caption text-muted-foreground">
                        {wall.lengthMeters.toFixed(2)}×{wall.heightMeters.toFixed(2)} m · {Math.round(wall.thicknessMeters * 1000)} mm
                        {#if wall.hostedOpeningCount > 0}
                          · {format($t('ShellImport.HostedCount', '{0} opening(s)'), wall.hostedOpeningCount)}
                        {/if}
                      </div>
                    </td>
                    <td class="whitespace-nowrap font-mono text-caption text-muted-foreground">{wall.levelName || '—'}</td>
                    <td><Chip tone={modeTone(wall.buildMode)}>{modeLabel(wall.buildMode)}</Chip></td>
                    <td><Chip tone={actionTone(wall.action)}>{actionLabel(wall.action)}</Chip></td>
                  </tr>
                {/each}
              </tbody>
            </Table>
          </div>
        {/if}

        {#if preview.openings.length > 0}
          <div class="flex flex-col gap-1">
            <div class="text-small font-medium text-foreground">{format($t('ShellImport.Tab.Openings', 'Doors & openings ({0})'), preview.openings.length)}</div>
            <Table maxHeight="24vh">
              <thead>
                <tr>
                  <th>{$t('ShellImport.Table.Opening', 'Opening')}</th>
                  <th>{$t('ShellImport.Table.Level', 'Level')}</th>
                  <th>{$t('ShellImport.Table.Mode', 'Build mode')}</th>
                  <th>{$t('ShellImport.Table.Action', 'Action')}</th>
                </tr>
              </thead>
              <tbody>
                {#each preview.openings as opening (opening.id)}
                  <tr>
                    <td class="max-w-0">
                      <div class="truncate font-medium text-foreground" title={`${opening.name || opening.id} (${opening.familyName})`}>
                        {opening.name || opening.id}
                      </div>
                      <div class="truncate text-caption text-muted-foreground">
                        {doorKindLabel(opening.doorKind)} · {opening.widthMeters.toFixed(2)}×{opening.heightMeters.toFixed(2)} m · {opening.familyName}
                      </div>
                    </td>
                    <td class="whitespace-nowrap font-mono text-caption text-muted-foreground">{opening.levelName || '—'}</td>
                    <td><Chip tone={modeTone(opening.buildMode)}>{modeLabel(opening.buildMode)}</Chip></td>
                    <td><Chip tone={actionTone(opening.action)}>{actionLabel(opening.action)}</Chip></td>
                  </tr>
                {/each}
              </tbody>
            </Table>
          </div>
        {/if}

        {#if preview.ticketGates.length > 0}
          <div class="flex flex-col gap-1">
            <div class="text-small font-medium text-foreground">{format($t('ShellImport.Tab.TicketGates', 'Ticket gates ({0})'), preview.ticketGates.length)}</div>
            <Table maxHeight="20vh">
              <thead>
                <tr>
                  <th>{$t('ShellImport.Table.TicketGate', 'Ticket gate')}</th>
                  <th>{$t('ShellImport.Table.Level', 'Level')}</th>
                  <th>{$t('ShellImport.Table.Mode', 'Build mode')}</th>
                  <th>{$t('ShellImport.Table.Action', 'Action')}</th>
                </tr>
              </thead>
              <tbody>
                {#each preview.ticketGates as gate (gate.id)}
                  <tr>
                    <td class="max-w-0">
                      <div class="truncate font-medium text-foreground" title={`${gate.name || gate.id} (${gate.familyName}: ${gate.familyTypeName})`}>
                        {gate.name || gate.id}
                      </div>
                      <div class="truncate text-caption text-muted-foreground">
                        {format($t('ShellImport.Lanes', '{0} lane(s)'), gate.laneCount)} · {gate.widthMeters.toFixed(2)}×{gate.depthMeters.toFixed(2)} m · {gate.familyTypeName || gate.familyName}
                      </div>
                    </td>
                    <td class="whitespace-nowrap font-mono text-caption text-muted-foreground">{gate.levelName || '—'}</td>
                    <td><Chip tone={modeTone(gate.buildMode)}>{modeLabel(gate.buildMode)}</Chip></td>
                    <td><Chip tone={actionTone(gate.action)}>{actionLabel(gate.action)}</Chip></td>
                  </tr>
                {/each}
              </tbody>
            </Table>
          </div>
        {/if}

        {#if preview.warnings.length > 0}
          <ul class="ml-4 max-h-28 list-disc overflow-y-auto text-small text-warning-text">
            {#each preview.warnings.slice(0, 12) as warning, index (index)}
              <li title={warning.message}>{warningText(warning)}</li>
            {/each}
          </ul>
        {/if}

        <Button
          variant="primary"
          size="lg"
          class="w-full"
          icon="building"
          onclick={apply}
          disabled={!previewCurrent || actionableCount === 0}
        >
          {format($t('ShellImport.Apply', 'Import {0} item(s)'), actionableCount)}
        </Button>
      </div>
    {/if}
  </div>
{/if}
