<script lang="ts">
  import { t } from '$lib/i18n'
  import { Icon } from '$lib/kit'
  import { projectSnapshot } from '$lib/project/snapshot'
  import { mapCursor } from './cursor'
  import { buildProjectStatus, type SegmentTone } from './projectStatus'
  import { findingHintKey, findingTitleKey, goToProblem, problems, readiness, targetFor } from './readiness'
  import type { ReadinessStatus } from './status'

  // The Project Status Bar on the frame. At the left, one button per part of the project: station,
  // coordinates and T.P., GIS standard, and round trip, all from the one project snapshot, each opening
  // where it is put right. Then the map position under the pointer, and georeference readiness at the
  // right. Every readiness finding is about the georeference, so the line names it: "Georeference:
  // Confidence not recorded", the first problem as a link to where it is fixed, or "Georeference: Ready"
  // when there is none. The status itself is the dot, its tooltip and a screen-reader word. GIS-standard
  // audit findings are not readiness findings: they stay on the GIS standard page and its problems pill.
  // A read-only or unsupported document is about the model, not its georeference, and has nowhere to be
  // fixed, so it shows without the subject. The subject keeps its own spacing ("Georeference: " ends in a
  // space, the Japanese full-width colon needs none), so no gap follows it.
  let { meshCode = '' }: { meshCode?: string } = $props()

  const segments = $derived(buildProjectStatus($projectSnapshot, meshCode, $t))

  // Review and blocked add an icon to their colour; calm and unknown stay quiet.
  const TONE: Record<SegmentTone, { text: string; icon?: 'triangle-alert' | 'circle-alert' }> = {
    calm: { text: '' },
    unknown: { text: '' },
    review: { text: 'text-warning-text', icon: 'triangle-alert' },
    blocked: { text: 'text-destructive-text', icon: 'circle-alert' }
  }

  function open(route: string) {
    if (window.location.hash.replace(/^#/, '') !== route) window.location.hash = route
  }

  const status = $derived<ReadinessStatus>($readiness.status)
  const first = $derived($problems[0] ?? null)
  const firstTitle = $derived(first ? $t(...findingTitleKey(first.code)) : '')
  const firstHint = $derived(first ? $t(findingHintKey(first.code), first.message) : '')
  // With no problem to show, a model finding of any severity (read-only is only info) still keeps the
  // subject off: the status is then about the model, not its georeference.
  const showSubject = $derived(first ? first.target != null : !$readiness.findings.some((f) => targetFor(f.code) == null))

  const DOT: Record<ReadinessStatus, string> = {
    ready: 'bg-success',
    blocked: 'bg-destructive',
    needsattention: 'bg-warning',
    unknown: 'bg-muted-foreground'
  }

  const label = $derived(
    status === 'ready'
      ? $t('Status.Ready', 'Ready')
      : status === 'blocked'
        ? $t('Status.Blocked', 'Blocked')
        : status === 'needsattention'
          ? $t('Status.NeedsAttention', 'Needs attention')
          : $t('Status.Unknown', 'Unknown')
  )
</script>

<footer class="flex h-7 shrink-0 items-center gap-4 bg-background px-3 text-small text-muted-foreground">
  {#if segments.length}
    <nav class="flex min-w-0 shrink items-center gap-3" aria-label={$t('StatusBar.Project', 'Project status')}>
      {#each segments as segment (segment.id)}
        {@const tone = TONE[segment.tone]}
        <button
          type="button"
          class="flex min-w-0 items-center gap-1.5 rounded-chip underline-offset-2 hover:text-foreground hover:underline {tone.text}"
          title={segment.title}
          data-segment={segment.id}
          data-tone={segment.tone}
          onclick={() => open(segment.route)}
        >
          <Icon name={tone.icon ?? segment.icon} size={12} class="shrink-0" />
          <span class="truncate">{segment.text}</span>
        </button>
      {/each}
    </nav>
  {/if}
  {#if $mapCursor}
    <span class="flex items-center gap-1.5 font-mono tabular-nums" title={$t('StatusBar.Cursor', 'Cursor')}>
      <Icon name="crosshair" size={12} />{$mapCursor.lat.toFixed(6)}, {$mapCursor.lon.toFixed(6)}
    </span>
  {/if}
  <span class="ml-auto flex min-w-0 shrink items-center gap-1.5" role="status">
    <span class="h-2 w-2 shrink-0 rounded-full {DOT[status]}" aria-hidden="true" title={label}></span>
    <span class="flex min-w-0 items-center">
      {#if showSubject}<span class="shrink-0 whitespace-pre">{$t('Status.Subject', 'Georeference: ')}</span>{/if}
      {#if first}
        {#if first.target}
          {@const target = first.target}
          <button
            type="button"
            class="min-w-0 truncate rounded-chip text-foreground underline-offset-2 hover:underline"
            title={firstHint}
            onclick={() => goToProblem(target)}
          >{firstTitle}</button>
        {:else}
          <span class="min-w-0 truncate text-foreground" title={firstHint}>{firstTitle}</span>
        {/if}
      {:else}
        <span class="shrink-0">{label}</span>
      {/if}
    </span>
    {#if first}<span class="sr-only">{label}</span>{/if}
  </span>
</footer>
