<!--
  The review of one Receive from Kanizu: where it goes, what the project holds beside what the
  bundle brings, and every action Apply will take, as bootstrapSync.inspect planned them. Reads only.
-->
<script lang="ts">
  import type { BootstrapSyncInspectResponse, BootstrapSyncDeletionItem, BootstrapSyncPreservedItem } from '$lib/bridge/contracts.generated'
  import { currentLanguage, t } from '$lib/i18n'
  import { Banner, Card, Checkbox, Chip, Table, type Tone } from '$lib/kit'
  import { format } from '$lib/shell'
  import { GATES, actionLabel, comparisonRows, contextNote, countByAction, isSkipped, preservationReasonLabel, type Change, type Gate } from '$lib/project/receive'
  import type { ProjectSnapshot } from '$lib/project/snapshot'

  let {
    plan,
    project,
    authorized,
    stale = false,
    busy = false,
    allowPlannedDeletions = false,
    ontoggledeletions
  }: {
    plan: BootstrapSyncInspectResponse; project: ProjectSnapshot; authorized: Gate[]; stale?: boolean
    busy?: boolean; allowPlannedDeletions?: boolean; ontoggledeletions?: (next: boolean) => void
  } = $props()

  const deleting = $derived(allowPlannedDeletions && plan.allowPlannedDeletions && (plan.plannedDeleteCount ?? 0) > 0)

  const rows = $derived(comparisonRows(project, plan, $t, $currentLanguage))
  const levelCounts = $derived(countByAction(plan.levels))
  const floorCounts = $derived(countByAction(plan.floorGdbDxfs))
  const contextSays = $derived(contextNote(plan.contextBuildings3D.action))

  const CHANGE: Record<Exclude<Change, null>, { tone: Tone; key: string; fallback: string }> = {
    same: { tone: 'neutral', key: 'Sync.Review.Same', fallback: 'Same' },
    changes: { tone: 'warning', key: 'Sync.Review.Changes', fallback: 'Changes' },
    new: { tone: 'info', key: 'Sync.Review.New', fallback: 'New' }
  }

  const counts = (list: { action: string; count: number }[]) =>
    list.map((entry) => `${entry.count} × ${actionLabel(entry.action, $t)}`).join(', ')
</script>

{#snippet omissions(items: (BootstrapSyncDeletionItem | BootstrapSyncPreservedItem)[], preserved: boolean)}
  <Table class="mt-2" maxHeight="30vh">
    <thead><tr>
      <th>{$t('Sync.Review.Item.Kind', 'Kind')}</th>
      <th>{$t('Sync.Review.Item.Key', 'Sync key')}</th>
      <th>{$t('Sync.Review.Level.Name', 'Level')}</th>
      <th>{$t('Sync.Review.Item.Elements', 'Revit elements')}</th>
      {#if preserved}<th>{$t('Sync.Review.Item.Reason', 'Reason')}</th>{/if}
    </tr></thead>
    <tbody>
      {#each items as item (item.schema + ':' + item.syncKey)}
        <tr>
          <td>{item.kind}</td><td class="break-all font-mono">{item.syncKey}</td>
          <td>{item.levelName}</td><td class="num">{item.elementCount}</td>
          {#if 'reasonCode' in item}<td title={item.reasonDetail}>{preservationReasonLabel(item.reasonCode, $t)}</td>{/if}
        </tr>
      {/each}
    </tbody>
  </Table>
{/snippet}

<div class="flex flex-col gap-3 {stale ? 'opacity-60' : ''}" data-testid="receive-review" data-stale={stale}>
  <Card title={$t('Sync.Review.Destination', 'Destination')}>
    <dl class="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1 text-small">
      <dt class="text-muted-foreground">{$t('Sync.Review.Destination.Project', 'Revit project')}</dt>
      <dd class="truncate font-medium text-foreground" title={project.title ?? ''}>{project.title ?? ''}</dd>
      <dt class="text-muted-foreground">{$t('Sync.Review.Destination.Dxf', 'Reference DXF folder')}</dt>
      <dd class="truncate font-mono" title={plan.dxfOutputDirectory}>{plan.dxfOutputDirectory}</dd>
    </dl>
  </Card>

  <section class="flex flex-col gap-1.5">
    <h3 class="text-body font-semibold text-foreground">{$t('Sync.Review.Compare', 'In this project and from Kanizu')}</h3>
    <Table>
      <thead>
        <tr>
          <th class="w-40"></th>
          <th>{$t('Sync.Review.Existing', 'In this project')}</th>
          <th>{$t('Sync.Review.Incoming', 'From Kanizu')}</th>
          <th class="w-24"></th>
        </tr>
      </thead>
      <tbody>
        {#each rows as row (row.id)}
          <tr data-row={row.id}>
            <td class="text-muted-foreground">{row.label}</td>
            <td class="max-w-0"><div class="truncate {row.mono ? 'font-mono' : ''}" title={row.existingTitle ?? row.existing}>{row.existing}</div></td>
            <td class="max-w-0"><div class="truncate {row.mono ? 'font-mono' : ''}" title={row.incomingTitle ?? row.incoming}>{row.incoming}</div></td>
            <td>
              {#if row.change}
                {@const change = CHANGE[row.change]}
                <Chip tone={change.tone}>{$t(change.key, change.fallback)}</Chip>
              {/if}
            </td>
          </tr>
        {/each}
      </tbody>
    </Table>
  </section>

  <Card title={$t('Sync.Review.Actions', 'What Apply will do')} padded={false}>
    <dl class="flex flex-col divide-y divide-border text-small" data-testid="receive-actions">
      <div class="flex gap-3 px-3 py-2">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Review.Act.Coordinates', 'Shared coordinates')}</dt>
        <dd class="min-w-0 flex-1">{actionLabel(plan.coordinateAction, $t)}</dd>
      </div>
      <div class="flex gap-3 px-3 py-2">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Review.Act.Levels', 'Levels')}</dt>
        <dd class="min-w-0 flex-1">
          {#if plan.levels.length === 0}
            {$t('Sync.Review.Act.NoLevels', 'None in the bundle')}
          {:else}
            <details>
              <summary class="cursor-pointer">{counts(levelCounts)}</summary>
              <Table class="mt-2" maxHeight="30vh">
                <thead>
                  <tr>
                    <th>{$t('Sync.Review.Level.Name', 'Level')}</th>
                    <th class="w-16 text-right">{$t('Sync.Review.Level.Ordinal', 'Ordinal')}</th>
                    <th class="w-24 text-right">{$t('Sync.Review.Level.TpHeight', 'T.P. (m)')}</th>
                    <th class="w-48">{$t('Sync.Review.Level.Action', 'Action')}</th>
                  </tr>
                </thead>
                <tbody>
                  {#each plan.levels as level (level.id)}
                    <tr>
                      <td class="max-w-0"><div class="truncate" title={`${level.name} · ${level.matchMethod}`}>{level.name}</div></td>
                      <td class="num">{level.ordinal}</td>
                      <td class="num">{level.elevationTpM.toFixed(3)}</td>
                      <td>
                        {actionLabel(level.action, $t)}
                        {#if level.needsFloorPlanView}<Chip tone="info">{$t('Sync.Review.Level.View', 'New view')}</Chip>{/if}
                      </td>
                    </tr>
                  {/each}
                </tbody>
              </Table>
            </details>
          {/if}
        </dd>
      </div>
      <div class="flex gap-3 px-3 py-2">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Receive.Part.SiteMap', 'Site map DXF')}</dt>
        <dd class="min-w-0 flex-1">
          {actionLabel(plan.siteMapDxf.action, $t)}
          {#if plan.siteMapDxf.fileName && !isSkipped(plan.siteMapDxf.action)}
            <span class="font-mono text-muted-foreground">{plan.siteMapDxf.fileName}</span>
          {/if}
        </dd>
      </div>
      <div class="flex gap-3 px-3 py-2">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Receive.Part.Floors', 'Floor GDB DXFs')}</dt>
        <dd class="min-w-0 flex-1">
          {#if plan.floorGdbDxfs.length === 0}
            {$t('Sync.Review.Act.NoFloors', 'None in the bundle')}
          {:else}
            <details>
              <summary class="cursor-pointer">{counts(floorCounts)}</summary>
              <ul class="mt-1 max-h-40 overflow-y-auto">
                {#each plan.floorGdbDxfs as dxf, index (index)}
                  <li class="flex items-baseline justify-between gap-3 py-0.5">
                    <span class="min-w-0 truncate"><span class="font-mono">{dxf.fileName}</span>{#if dxf.levelName}<span class="text-muted-foreground"> · {dxf.levelName}</span>{/if}</span>
                    <span class="shrink-0 text-muted-foreground">{actionLabel(dxf.action, $t)}</span>
                  </li>
                {/each}
              </ul>
            </details>
          {/if}
        </dd>
      </div>
      <div class="flex gap-3 px-3 py-2" data-testid="receive-context">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Receive.Part.Context', '3D context buildings')}</dt>
        <dd class="min-w-0 flex-1">
          {actionLabel(plan.contextBuildings3D.action, $t)}
          {#if !isSkipped(plan.contextBuildings3D.action)}
            <span class="text-muted-foreground">· {format($t('Sync.Review.Act.Buildings', '{0} building(s)'), plan.contextBuildings3D.buildingCount)}</span>
          {/if}
          {#if plan.contextBuildings3D.skippedByCap > 0}
            <span class="text-warning-text">· {format($t('Sync.Review.Act.Capped', '{0} left out by the building limit'), plan.contextBuildings3D.skippedByCap)}</span>
          {/if}
          {#if contextSays}
            <p class="mt-0.5 {contextSays.tone === 'warning' ? 'text-warning-text' : 'text-muted-foreground'}" data-testid="receive-context-note" data-tone={contextSays.tone}>
              {$t(contextSays.key, contextSays.fallback)}
            </p>
          {/if}
        </dd>
      </div>
      <div class="flex gap-3 px-3 py-2">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Receive.Part.Shell', 'Station shell')}</dt>
        <dd class="min-w-0 flex-1">{actionLabel(plan.shellImportAction, $t)}</dd>
      </div>
      <div class="flex gap-3 px-3 py-2">
        <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Receive.Part.Vertical', 'Stairs, escalators and lifts')}</dt>
        <dd class="min-w-0 flex-1">{actionLabel(plan.verticalImportAction, $t)}</dd>
      </div>
      {#if plan.legacyFilesForCleanup.length > 0}
        <div class="flex gap-3 px-3 py-2">
          <dt class="w-40 shrink-0 text-muted-foreground">{$t('Sync.Review.Act.Legacy', 'Older reference files')}</dt>
          <dd class="min-w-0 flex-1">
            <details>
              <summary class="cursor-pointer">{format($t('Sync.Review.Act.LegacyCount', '{0} file(s) from an earlier layout are listed for cleanup'), plan.legacyFilesForCleanup.length)}</summary>
              <ul class="mt-1 max-h-32 overflow-y-auto font-mono">
                {#each plan.legacyFilesForCleanup as file, index (index)}<li class="truncate" title={file}>{file}</li>{/each}
              </ul>
            </details>
          </dd>
        </div>
      {/if}
    </dl>
  </Card>

  {#if (plan.eligibleDeleteCount ?? 0) > 0}
    <section data-testid="receive-planned-deletions">
      <Banner tone={plan.allowPlannedDeletions || plan.requiresPlannedDeletionsToApply ? 'warning' : 'info'}
        title={format($t('Sync.Review.Deletions.Title', 'Omitted Kanizu items ({0} item(s), {1} Revit element(s))'), plan.eligibleDeleteCount, plan.eligibleDeleteElementCount)}>
        {#if plan.requiresPlannedDeletionsToApply}
          {$t('Sync.Review.Deletions.BlockedCascade', 'An updated host element in this bundle requires deleting the omitted item(s) below. Enable planned deletions to review an applicable plan.')}
        {:else if plan.allowPlannedDeletions}
          {format($t('Sync.Review.Deletions.OnNote', 'Apply will delete {0} unmodified Kanizu-owned item(s) ({1} Revit element(s)) listed below.'), plan.plannedDeleteCount, plan.plannedDeleteElementCount)}
        {:else}
          {$t('Sync.Review.Deletions.OffNote', 'Omitted Kanizu items listed below will be kept unless you enable planned deletions.')}
        {/if}
        <Checkbox checked={allowPlannedDeletions} disabled={busy || stale} data-testid="receive-allow-planned-deletions"
          onchange={(e) => ontoggledeletions?.(e.currentTarget.checked)}
          label={format($t('Sync.Review.Deletions.Toggle', 'Delete {0} unmodified Kanizu-owned item(s) ({1} Revit element(s)) removed from Kanizu'), plan.eligibleDeleteCount, plan.eligibleDeleteElementCount)}
          hint={$t('Sync.Review.Deletions.ToggleHint', 'Changing this option reviews the bundle again with a new plan.')} />
        <details open={plan.allowPlannedDeletions || plan.requiresPlannedDeletionsToApply}>
          <summary class="cursor-pointer">{format($t('Sync.Review.Deletions.ListSummary', 'Show {0} eligible item(s)'), plan.eligibleDeleteCount)}</summary>
          {@render omissions(plan.eligibleDeletions, false)}
        </details>
      </Banner>
    </section>
  {/if}

  {#if (plan.preservedOmittedItems?.length ?? 0) > 0}
    <section data-testid="receive-preserved-omitted">
      <Card title={format($t('Sync.Review.Preserved.Title', 'Protected and kept omitted items ({0})'), plan.preservedOmittedItems.length)}
        description={$t('Sync.Review.Preserved.Note', 'These omitted items are kept in Revit and will not be deleted, even if planned deletions are enabled.')}>
        <details>
          <summary class="cursor-pointer">{format($t('Sync.Review.Preserved.ListSummary', 'Show {0} preserved item(s)'), plan.preservedOmittedItems.length)}</summary>
          {@render omissions(plan.preservedOmittedItems, true)}
        </details>
      </Card>
    </section>
  {/if}

  {#if authorized.length > 0 || deleting}
    <Banner tone="warning" title={$t('Sync.Review.Authorized', 'You authorized for this receive')}>
      <ul class="ml-4 list-disc" data-testid="receive-authorized">
        {#if deleting}<li>{format($t('Sync.Review.Deletions.Authorized', 'Delete {0} unmodified Kanizu-owned item(s) ({1} Revit element(s)) removed from Kanizu'), plan.plannedDeleteCount, plan.plannedDeleteElementCount)}</li>{/if}
        {#each authorized as gate (gate.flag)}<li>{$t(GATES[gate.flag].key, GATES[gate.flag].fallback)}</li>{/each}
      </ul>
    </Banner>
  {/if}

  {#if plan.warnings.length > 0}
    <Banner tone="warning" title={format($t('Send.Warnings', '{0} warning(s)'), plan.warnings.length)}>
      <ul class="ml-4 list-disc">
        {#each plan.warnings as warning, index (index)}<li>{warning}</li>{/each}
      </ul>
    </Banner>
  {/if}
</div>
