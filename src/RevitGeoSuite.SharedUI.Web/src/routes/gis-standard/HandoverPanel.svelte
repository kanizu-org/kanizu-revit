<!--
  Contractor Handover Check: a host job that checks the saved model the way a handover does and writes a JSON and
  an HTML receipt beside it. Opening the tab only reads the last check of the model on screen; the check starts on
  Run. The job, its progress and its result belong to the model it started on, and outlive leaving the page.
-->
<script lang="ts">
  import { untrack } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import { t } from '$lib/i18n'
  import { Banner, Button, Card, Chip, ProgressCard, Result, SummaryStrip, Table } from '$lib/kit'
  import { format } from '$lib/shell'
  import { hasProject, projectSnapshot } from '$lib/project/snapshot'
  import {
    RULE_STATUS,
    cancelHandoverCheck,
    handoverCheck,
    readLatestHandover,
    ruleCounts,
    runHandoverCheck,
    verdictOf
  } from '$lib/gisStandard/handoverCheck'

  const documentId = $derived($projectSnapshot.documentId ?? null)
  const revision = $derived($projectSnapshot.revision)
  const active = $derived(hasProject($projectSnapshot))
  const run = $derived($handoverCheck.run)
  const runningHere = $derived(!!run && run.documentId === documentId)
  const report = $derived($handoverCheck.report?.documentId === documentId ? $handoverCheck.report : null)
  const failure = $derived($handoverCheck.failure?.documentId === documentId ? $handoverCheck.failure : null)
  const counts = $derived(report ? ruleCounts(report.rules) : null)
  const verdict = $derived(report ? verdictOf(report) : null)
  let openError = $state<string | null>(null)

  // A save or an edit decides whether the last receipt still describes the model, so read it again on each.
  $effect(() => {
    const id = documentId
    void revision
    untrack(() => void readLatestHandover(id))
  })

  // A plain save leaves the revision as it was, and Revit then says only that the project's status moved.
  $effect(() =>
    on('project.statusChanged', (evt) => {
      if (documentId && evt?.documentId === documentId) void readLatestHandover(documentId)
    })
  )

  async function openReceipt() {
    openError = null
    try {
      const { opened } = await request('handover.check.openReceipt', {})
      if (!opened) openError = $t('Handover.Error.Open', 'The receipt file is no longer there. Run the check again.')
    } catch (err: any) {
      openError = err?.message || $t('Handover.Error.Open', 'The receipt file is no longer there. Run the check again.')
    }
  }
</script>

<Card
  title={$t('Handover.Title', 'Contractor handover check')}
  description={$t('Handover.Description', 'Checks the saved model the way a handover does: readiness, federation, the ten heaviest families, and a 2D and 3D export of a scratch copy. Writes a JSON and an HTML receipt beside the model. The model is not changed.')}
>
  {#snippet actions()}
    <Button
      variant={report ? 'secondary' : 'primary'}
      icon="list-checks"
      onclick={() => runHandoverCheck($projectSnapshot)}
      disabled={!active || !!run}
      busy={runningHere}
    >
      {report ? $t('Handover.RunAgain', 'Run again') : $t('Handover.Run', 'Run handover check')}
    </Button>
  {/snippet}

  <div class="flex flex-col gap-3">
    <p class="text-small text-muted-foreground">{$t('Handover.SaveFirst', 'The check reads the saved .rvt, so save the model first. Revit stays busy while it runs.')}</p>

    {#if !active}
      <Banner tone="info">{$t('Handover.NoProject', 'Open a project model to run the handover check.')}</Banner>
    {:else if run && !runningHere}
      <Banner tone="info">{$t('Handover.OtherModel', 'A handover check is running for another model. Switch back to it to follow or cancel it.')}</Banner>
    {/if}

    {#if runningHere && run}
      <ProgressCard
        title={$t('Handover.Running', 'Running the handover check')}
        message={run.cancelling ? $t('Handover.Cancelling', 'Cancelling. A check already running in Revit finishes first, and its result is discarded.') : run.progress?.message ?? undefined}
        percent={run.progress?.percent ?? null}
        oncancel={cancelHandoverCheck}
        cancelLabel={$t('Common.Cancel', 'Cancel')}
        cancelDisabled={run.cancelling}
      />
    {/if}

    {#if failure && !runningHere}
      {#if failure.cancelled}
        <Banner tone="neutral">{$t('Handover.Cancelled', 'The handover check was cancelled. No receipt was written.')}</Banner>
      {:else if failure.stale}
        <Banner tone="warning">{$t('Handover.Error.Stale', 'The model changed since this page read it. Run the check again.')}</Banner>
      {:else}
        <Banner tone="danger" title={$t('Handover.Failed', 'The handover check failed')}>{failure.message}</Banner>
      {/if}
    {/if}

    {#if report && verdict && counts}
      <Result tone={verdict.tone} title={format($t('Handover.VerdictTitle', '{0} · score {1}%'), $t(verdict.key, verdict.fallback), report.scorePercent)}>
        {format($t('Handover.Bound', 'Receipt for save {0} of the model, written {1}.'), report.numberOfSaves, new Date(report.generatedAtUtc).toLocaleString())}
        {#snippet actions()}
          <Button size="sm" icon="external-link" onclick={openReceipt}>{$t('Handover.OpenReceipt', 'Open receipt')}</Button>
        {/snippet}
      </Result>

      {#if !report.current}
        <Banner tone="warning">{$t('Handover.NotCurrent', 'The model was edited or saved after this check, so the receipt describes an earlier model. Save, then run the check again.')}</Banner>
      {/if}
      {#if openError}<Banner tone="danger" onclose={() => (openError = null)}>{openError}</Banner>{/if}

      <SummaryStrip
        items={[
          { label: $t('Handover.Status.Fail', 'Fail'), value: counts.fail, tone: counts.fail > 0 ? 'danger' : 'neutral' },
          { label: $t('Handover.Status.Warn', 'Warning'), value: counts.warn, tone: counts.warn > 0 ? 'warning' : 'neutral' },
          { label: $t('Handover.Status.Pass', 'Pass'), value: counts.pass },
          { label: $t('Handover.Waived', 'Waived'), value: counts.waived }
        ]}
      />

      {#if report.waiverIssueCount > 0}
        <Banner tone="warning">{format($t('Handover.WaiverIssues', '{0} waiver(s) were rejected or have expired.'), report.waiverIssueCount)}</Banner>
      {/if}

      <Table maxHeight="40vh">
        <thead>
          <tr>
            <th class="w-28">{$t('Handover.Rule', 'Rule')}</th>
            <th class="w-28">{$t('Handover.Result', 'Result')}</th>
            <th>{$t('Handover.Summary', 'Summary')}</th>
            <th class="w-16 text-right">{$t('Handover.Count', 'Count')}</th>
          </tr>
        </thead>
        <tbody>
          <!-- A rule can apply to many targets, so its id repeats: KZ-TPL-003 has a row per QA schedule. -->
          {#each report.rules as rule, index (`${rule.ruleId}:${index}`)}
            {@const status = RULE_STATUS[rule.status] ?? RULE_STATUS.notApplicable}
            <tr>
              <td class="font-mono">{rule.ruleId}</td>
              <td>
                <Chip tone={rule.waived ? 'neutral' : status.tone}>{rule.waived ? $t('Handover.Waived', 'Waived') : $t(status.key, status.fallback)}</Chip>
              </td>
              <td class="max-w-0"><div class="truncate" title={rule.summary}>{rule.summary}</div></td>
              <td class="text-right font-mono tabular-nums">{rule.count}</td>
            </tr>
          {/each}
        </tbody>
      </Table>

      <dl class="flex flex-col divide-y divide-border rounded-control border border-border">
        <div class="flex flex-col gap-0.5 px-2.5 py-1.5">
          <dt class="text-caption text-muted-foreground">{$t('Handover.ReceiptHtml', 'HTML receipt')}</dt>
          <dd class="break-all font-mono text-body text-foreground">{report.receiptHtmlPath}</dd>
        </div>
        <div class="flex flex-col gap-0.5 px-2.5 py-1.5">
          <dt class="text-caption text-muted-foreground">{$t('Handover.ReceiptJson', 'JSON receipt')}</dt>
          <dd class="break-all font-mono text-body text-foreground">{report.receiptJsonPath}</dd>
        </div>
        <div class="flex flex-col gap-0.5 px-2.5 py-1.5">
          <dt class="text-caption text-muted-foreground">{$t('Handover.DocumentVersion', 'Document version')}</dt>
          <dd class="break-all font-mono text-body text-foreground">{report.documentVersionGuid}</dd>
        </div>
      </dl>

      {#if report.diagnostics.length > 0}
        <details class="text-small text-muted-foreground">
          <summary class="cursor-pointer select-none">{format($t('Handover.Diagnostics', 'Diagnostics ({0})'), report.diagnostics.length)}</summary>
          <ul class="ml-4 mt-1 max-h-40 list-disc overflow-y-auto">
            {#each report.diagnostics as line, index (index)}<li>{line}</li>{/each}
          </ul>
        </details>
      {/if}
    {/if}
  </div>
</Card>
