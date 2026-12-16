<!-- Part of ExportRoute.svelte: one-click 3D Tiles + floor-plan package for Cesium, as a step on the Export sheet. -->
<script lang="ts">
  import type { CesiumExportRunResponse, CesiumExportStateResponse } from '$lib/bridge/contracts.generated'
  import { onMount } from 'svelte'
  import { t } from '$lib/i18n'
  import { Banner, Button, Checkbox, Field, Input, ProgressCard, Select } from '$lib/kit'
  import { ContinueBar, StepBar } from '$lib/shell'
  import type { Tone } from '$lib/kit/tone'
  import { exportHeightDatum, reviewHeightDatum } from '$lib/project/heightDatum'
  import { projectSnapshot, refreshProjectSnapshot } from '$lib/project/snapshot'

  interface Props {
    cesiumError: string | null
    cesiumKeepVersions: boolean
    cesiumLod: string
    cesiumOutputFolder: string
    cesiumPreciseCrs: boolean
    cesiumProfile: string
    cesiumProgress: any
    cesiumPush: boolean
    cesiumResult: CesiumExportRunResponse | null
    cesiumRunning: boolean
    cesiumState: CesiumExportStateResponse | null
    cesiumViewerUrl: string
    closeCesiumExport: () => void
    pickCesiumOutputFolder: () => void
    runCesiumExport: (heightDatum: 'TP' | 'unknown') => void
  }

  let { cesiumError, cesiumKeepVersions = $bindable(), cesiumLod = $bindable(), cesiumOutputFolder = $bindable(), cesiumPreciseCrs = $bindable(), cesiumProfile = $bindable(), cesiumProgress, cesiumPush = $bindable(), cesiumResult, cesiumRunning, cesiumState, cesiumViewerUrl = $bindable(), closeCesiumExport, pickCesiumOutputFolder, runCesiumExport }: Props = $props()

  // The height question is answered on Project. This panel only shows that answer and sends what
  // follows from it: 'TP' for a yes that is verified for the current placement, 'unknown' for
  // everything else. It keeps no choice of its own, and Revit checks the project again on export.
  const heightReview = $derived(reviewHeightDatum($projectSnapshot))
  const heightDatum = $derived(exportHeightDatum($projectSnapshot))
  const heights = $derived.by((): { tone: Tone; title: string; text: string; link: string } => {
    const unknown = $t('Project.HeightDatum.Export.Unknown', 'Heights are sent as unknown')
    const never = $t('Project.HeightDatum.Export.NeverApplied', 'Kanizu shows the heights but never applies them.')
    const answer = $t('Project.HeightDatum.Export.Answer', 'Answer on Project')
    const view = $t('Project.HeightDatum.Export.Open', 'Open Project')
    switch (heightReview.kind) {
      case 'answered':
        return heightReview.answer === 'TP'
          ? {
              tone: 'success',
              title: $t('Project.HeightDatum.Export.Tp', 'Heights are sent as T.P.'),
              text: $t('Project.HeightDatum.Export.Tp.Detail', 'Confirmed on Project for this model\'s current placement. Kanizu applies the level heights to the floors paired with them.'),
              link: view
            }
          : {
              tone: 'info',
              title: unknown,
              text: `${$t('Project.HeightDatum.Export.NotTp', 'Project says the survey point elevation was not set from T.P., or was not checked.')} ${never}`,
              link: view
            }
      case 'stale':
        return {
          tone: 'warning',
          title: unknown,
          text: `${$t('Project.HeightDatum.Export.Stale', 'The answer on Project was given for an earlier placement and no longer applies.')} ${never}`,
          link: answer
        }
      case 'unanswered':
        return {
          tone: 'warning',
          title: unknown,
          text: `${$t('Project.HeightDatum.Export.Unanswered', 'The T.P. question is not answered on Project yet.')} ${never}`,
          link: answer
        }
      default:
        return {
          tone: 'warning',
          title: unknown,
          text: `${$t('Project.HeightDatum.Export.NoFrame', 'Revit cannot check this model\'s placement, so T.P. cannot be confirmed.')} ${never}`,
          link: view
        }
    }
  })

  // Read the project again whenever the panel opens, so it shows the answer as it stands now.
  onMount(() => void refreshProjectSnapshot())

  function exportNow() {
    runCesiumExport(heightDatum)
  }

  function openProject() {
    closeCesiumExport()
    window.location.hash = '/project'
  }
</script>

<section class="flex h-full min-h-0 flex-col" data-testid="cesium-panel">
  <StepBar title={$t('Export.Cesium.Title', 'Export to Cesium')} promise={$t('Export.Format.CesiumDesc', 'One-click 3D Tiles + GeoPackage package for the Cesium viewer')} />
  <div class="min-h-0 flex-1 overflow-auto px-5 pb-5">
    <div class="flex max-w-[560px] flex-col gap-3">
      {#if cesiumState?.firstRun}
        <Banner tone="warning">
          {$t('Export.Cesium.FirstRun', 'No floor-plan export profile exists yet. Open "GeoPackage / Shapefile", configure an export once, and save it as a profile — then it becomes the one-click source here.')}
        </Banner>
      {/if}

      <Field label={$t('Export.Cesium.Profile', 'Floor-plan profile')} id="cesiumProfileSelect">
        <Select
          id="cesiumProfileSelect"
          bind:value={cesiumProfile}
          disabled={cesiumRunning || (cesiumState?.floorPlanProfiles.length ?? 0) === 0}
          options={(cesiumState?.floorPlanProfiles ?? []).map((name) => ({ value: name, label: name }))}
        />
      </Field>

      <Field label={$t('Export.Cesium.Folder', 'Package folder')} id="cesiumFolderInput">
        <div class="flex gap-1.5">
          <Input id="cesiumFolderInput" class="min-w-0 flex-1" mono bind:value={cesiumOutputFolder} disabled={cesiumRunning} placeholder="C:\Exports\Tower-cesium" />
          <Button icon="folder-open" onclick={pickCesiumOutputFolder} disabled={cesiumRunning}>{$t('Common.Browse', 'Browse')}</Button>
        </div>
      </Field>

      <div class="grid grid-cols-2 items-end gap-3">
        <Field label={$t('Export.Cesium.Lod', 'Level of detail')} id="cesiumLodSelect">
          <Select
            id="cesiumLodSelect"
            bind:value={cesiumLod}
            disabled={cesiumRunning}
            options={[
              { value: 'fine', label: $t('Export.Lod.Fine', 'Fine') },
              { value: 'medium', label: $t('Export.Lod.Medium', 'Medium') },
              { value: 'coarse', label: $t('Export.Lod.Coarse', 'Coarse') }
            ]}
          />
        </Field>
        <Checkbox class="pb-1.5" bind:checked={cesiumPreciseCrs} disabled={cesiumRunning} label={$t('Export.Cesium.PreciseCrs', 'Precise CRS')} />
      </div>

      <Banner tone={heights.tone} title={heights.title}>
        <p data-testid="cesium-height-datum" data-height-datum={heightDatum}>{heights.text}</p>
        {#snippet actions()}
          <Button size="sm" iconAfter="arrow-right" onclick={openProject} disabled={cesiumRunning}>{heights.link}</Button>
        {/snippet}
      </Banner>

      <Field label={$t('Export.Cesium.ViewerUrl', 'Cesium viewer URL')} id="cesiumViewerUrlInput">
        <Input id="cesiumViewerUrlInput" mono bind:value={cesiumViewerUrl} disabled={cesiumRunning} placeholder="http://localhost:3001" />
      </Field>

      <Checkbox
        bind:checked={cesiumKeepVersions}
        disabled={cesiumRunning}
        label={$t('Export.Cesium.KeepVersions', 'Station folder for Kanizu: add a new version each time')}
        hint={$t('Export.Cesium.KeepVersions.Hint', 'Writes to revit/<model>/<time>/ inside the output folder and keeps earlier exports. Kanizu cleans up old versions.')}
      />

      <Checkbox
        bind:checked={cesiumPush}
        disabled={cesiumRunning}
        label={$t('Export.Cesium.Push', 'Push to viewer after export (falls back to the folder when the viewer is offline)')}
      />

      {#if cesiumRunning}
        <ProgressCard
          title={$t('Export.Cesium.Running', 'Exporting…')}
          message={cesiumProgress?.message ?? ''}
          percent={cesiumProgress?.percent ?? undefined}
        />
      {/if}

      {#if cesiumResult}
        <Banner tone="success" title={cesiumResult.summary}>
          {#if cesiumResult.pushed}
            <p>{$t('Export.Cesium.Pushed', 'Pushed to the Cesium viewer.')}</p>
          {:else if cesiumPush}
            <p>{cesiumResult.pushMessage}</p>
          {/if}
          {#if cesiumResult.warnings.length > 0}
            <ul class="ml-4 mt-1 list-disc text-warning-text">
              {#each cesiumResult.warnings as warning}<li>{warning}</li>{/each}
            </ul>
          {/if}
        </Banner>
      {/if}

      {#if cesiumError}
        <Banner tone="danger">{cesiumError}</Banner>
      {/if}
    </div>
  </div>
  <ContinueBar onback={closeCesiumExport} backDisabled={cesiumRunning} backLabel={$t('Common.Back', 'Back')}>
    <Button variant="primary" icon="download" onclick={exportNow} disabled={cesiumRunning || !cesiumState || cesiumState.firstRun} busy={cesiumRunning}>{$t('Export.Cesium.Run', 'Export')}</Button>
  </ContinueBar>
</section>
