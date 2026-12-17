<!-- The outcome of one applied Receive from Kanizu: what Revit did, to which project, on whose authorization. -->
<script lang="ts">
  import type { BootstrapSyncRunResponse } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { Banner, Chip, Result, SummaryStrip, Table, type Tone } from '$lib/kit'
  import { format } from '$lib/shell'
  import { GATES, type Gate } from '$lib/project/receive'

  let { result, authorized = [], deletions = false, title }: { result: BootstrapSyncRunResponse; authorized?: Gate[]; deletions?: boolean; title?: string } = $props()

  const figures = $derived([
    { label: $t('Sync.Result.LevelsCreated', 'Levels created'), value: result.levelsCreated },
    { label: $t('Sync.Result.LevelsReused', 'Levels reused'), value: result.levelsReused },
    { label: $t('Sync.Result.Views', 'Views created'), value: result.floorPlanViewsCreated },
    { label: $t('Sync.Result.DxfCreated', 'DXF links created'), value: result.dxfLinksCreated },
    { label: $t('Sync.Result.DxfReloaded', 'DXF links reloaded'), value: result.dxfLinksReloaded },
    { label: $t('Sync.Result.Shell', 'Shell elements'), value: result.shellElementsCreated + result.shellElementsUpdated },
    { label: $t('Sync.Result.Vertical', 'Vertical elements'), value: result.verticalElementsCreated + result.verticalElementsUpdated },
    { label: $t('Sync.Result.Context', 'Context buildings'), value: result.contextBuildingsExtruded },
    ...((result.shellElementsDeleted ?? 0) > 0 ? [{ label: $t('Sync.Result.ShellDeleted', 'Shell deleted'), value: result.shellElementsDeleted }] : []),
    ...((result.verticalElementsDeleted ?? 0) > 0 ? [{ label: $t('Sync.Result.VerticalDeleted', 'Vertical deleted'), value: result.verticalElementsDeleted }] : [])
  ])

  // Revit names each step's status itself. Known words get a tone; anything else shows as reported.
  function statusTone(status: string): Tone {
    const word = status.toLowerCase()
    if (/fail|error/.test(word)) return 'danger'
    if (/warn/.test(word)) return 'warning'
    if (/skip/.test(word)) return 'neutral'
    if (/succe|complete|done|ok/.test(word)) return 'success'
    return 'neutral'
  }
</script>

<div class="flex flex-col gap-3" data-testid="receive-result">
  <Result title={title ?? $t('Sync.Result.Title', 'Received from Kanizu')}>
    <p>{format($t('Sync.Result.Where', '{0} was received into {1}.'), result.stationName || result.stationId, result.documentTitle)}</p>
    <p class="mt-1">{$t('Sync.Result.NotSent', 'Nothing was sent to Kanizu. Open the Send tab when the model is ready to go back.')}</p>
  </Result>

  <SummaryStrip items={figures} />

  {#if authorized.length > 0 || deletions}
    <Banner tone="info" title={$t('Sync.Result.Authorized', 'Applied with your authorization')}>
      <ul class="ml-4 list-disc">
        {#if deletions}
          <li>{format($t('Sync.Review.Deletions.Authorized', 'Delete {0} unmodified Kanizu-owned item(s) ({1} Revit element(s)) removed from Kanizu'),
            result.shellElementsDeleted + result.verticalElementsDeleted, result.shellRevitElementsDeleted + result.verticalRevitElementsDeleted)}</li>
        {/if}
        {#each authorized as gate (gate.flag)}<li>{$t(GATES[gate.flag].key, GATES[gate.flag].fallback)}</li>{/each}
      </ul>
    </Banner>
  {/if}

  {#if result.warnings.length > 0}
    <Banner tone="warning" title={format($t('Send.Warnings', '{0} warning(s)'), result.warnings.length)}>
      <ul class="ml-4 list-disc">
        {#each result.warnings as warning, index (index)}<li>{warning}</li>{/each}
      </ul>
    </Banner>
  {/if}

  {#if result.steps.length > 0}
    <Table>
      <thead>
        <tr>
          <th>{$t('Sync.Result.Step', 'Step')}</th>
          <th class="w-28">{$t('Sync.Result.Status', 'Status')}</th>
          <th>{$t('Sync.Result.Detail', 'Detail')}</th>
        </tr>
      </thead>
      <tbody>
        {#each result.steps as step (step.stepId)}
          <tr>
            <td class="max-w-0"><div class="truncate" title={step.title}>{step.title}</div></td>
            <td><Chip tone={statusTone(step.status)}>{step.status}</Chip></td>
            <td class="max-w-0"><div class="truncate text-muted-foreground" title={step.detail}>{step.detail}</div></td>
          </tr>
        {/each}
      </tbody>
    </Table>
  {/if}

  <dl class="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1 text-small">
    {#if result.savedRvtPath}
      <dt class="text-muted-foreground">{$t('Sync.Bundle.Destination', 'Project file (.rvt)')}</dt>
      <dd class="break-all font-mono">{result.savedRvtPath}</dd>
    {/if}
    <dt class="text-muted-foreground">{$t('Sync.Review.Destination.Dxf', 'Reference DXF folder')}</dt>
    <dd class="truncate font-mono" title={result.dxfOutputDirectory}>{result.dxfOutputDirectory}</dd>
    {#if result.preservedDxfBackupDirectory}
      <dt class="text-muted-foreground">{$t('Sync.Result.Backup', 'Earlier DXFs kept in')}</dt>
      <dd class="truncate font-mono" title={result.preservedDxfBackupDirectory}>{result.preservedDxfBackupDirectory}</dd>
    {/if}
  </dl>
</div>
