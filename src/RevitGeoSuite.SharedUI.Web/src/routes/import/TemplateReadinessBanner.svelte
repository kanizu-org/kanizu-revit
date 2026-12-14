<!--
  Pre-flight Kanizu template readiness status for GIS / GDB import workflows.
  When the active model is ready, renders a compact calm green status pill; when template items
  are missing, renders a soft-amber inline alert with one-click in-place preparation, a shortcut
  to #/gis-standard, and an explicit non-blocking Continue anyway option.
-->
<script lang="ts">
  import { onMount } from 'svelte'
  import { on, request } from '$lib/bridge/rpc'
  import type {
    GisStandardApplyResponse,
    GisTemplateReadinessItem,
    GisTemplateReadinessResponse
  } from '$lib/bridge/contracts.generated'
  import { t } from '$lib/i18n'
  import { Banner, Button, Chip } from '$lib/kit'
  import { refreshReadiness } from '$lib/shell'

  interface Props {
    onprepared?: () => void
  }

  let { onprepared }: Props = $props()

  let readiness = $state<GisTemplateReadinessResponse | null>(null)
  let loading = $state(true)
  let preparing = $state(false)
  let preparedPartial = $state(false)
  let acknowledged = $state(false)
  let error = $state<string | null>(null)

  let documentGeneration = 0
  let checkGeneration = 0
  let lastDocumentKey = ''

  const ITEM_KEYS: Record<string, string> = {
    'standard-version': 'Import.TemplateReadiness.Item.StandardVersion',
    'shared-parameters': 'Import.TemplateReadiness.Item.SharedParameters',
    'gis-materials': 'Import.TemplateReadiness.Item.GisMaterials',
    'standard-floor-types': 'Import.TemplateReadiness.Item.StandardFloorTypes',
    'view-template-export-plan': 'Import.TemplateReadiness.Item.ExportViewTemplate',
    'qa-schedules': 'Import.TemplateReadiness.Item.QaSchedules',
    'model-id': 'Import.TemplateReadiness.Item.ModelId',
    'gis-area-scheme': 'Import.TemplateReadiness.Item.GisAreaScheme'
  }

  function itemLabel(item: GisTemplateReadinessItem): string {
    const key = ITEM_KEYS[item.id]
    return key ? $t(key, item.label) : item.label
  }

  onMount(() => {
    void checkReadiness()
    const offDocumentChanged = on('document.changed', () => {
      documentGeneration += 1
      checkGeneration += 1
      lastDocumentKey = ''
      readiness = null
      loading = true
      preparing = false
      preparedPartial = false
      acknowledged = false
      error = null
      void checkReadiness()
    })
    return () => {
      documentGeneration += 1
      checkGeneration += 1
      offDocumentChanged()
    }
  })

  async function checkReadiness(options?: { preserveError?: boolean; afterPrepare?: boolean }) {
    const gen = ++checkGeneration
    loading = true
    if (!options?.preserveError) {
      error = null
    }
    try {
      const next = await request<GisTemplateReadinessResponse>('gisStandard.templateReadiness', {})
      if (gen !== checkGeneration) return
      const switchedDocument = lastDocumentKey !== '' && next.documentKey !== lastDocumentKey
      lastDocumentKey = next.documentKey
      if (switchedDocument) {
        acknowledged = false
        preparedPartial = false
      }
      readiness = next
      if (next.isReady || next.status === 'ready') {
        acknowledged = false
        preparedPartial = false
      } else if (options?.afterPrepare) {
        preparedPartial = true
      }
    } catch (err: any) {
      if (gen !== checkGeneration) return
      error = err?.message || $t('Import.TemplateReadiness.Error.Check', 'Could not check Kanizu GIS template readiness.')
    } finally {
      if (gen === checkGeneration) {
        loading = false
      }
    }
  }

  async function prepareCurrentModel() {
    if (!readiness || !readiness.canPrepareTemplate || preparing) return
    const docGen = documentGeneration
    const expectedDocumentKey = readiness.documentKey
    const reviewStamp = readiness.reviewStamp ?? null
    preparing = true
    error = null
    preparedPartial = false
    try {
      await request<GisStandardApplyResponse>(
        'gisStandard.prepareTemplate',
        expectedDocumentKey ? { documentKey: expectedDocumentKey, reviewStamp } : { reviewStamp }
      )
      if (docGen !== documentGeneration) return
      void refreshReadiness()
      onprepared?.()
      await checkReadiness({ afterPrepare: true })
    } catch (err: any) {
      if (docGen !== documentGeneration) return
      error = err?.message || $t('Import.TemplateReadiness.Error.Prepare', 'Could not prepare the current model.')
      await checkReadiness({ preserveError: true })
    } finally {
      if (docGen === documentGeneration) {
        preparing = false
      }
    }
  }

  function openGisStandard() {
    window.location.hash = '#/gis-standard'
  }

  function continueAnyway() {
    acknowledged = true
  }

  const isReady = $derived(!!readiness && (readiness.isReady || readiness.status === 'ready'))
</script>

{#if error}
  <Banner
    tone="danger"
    onclose={() => (error = null)}
    closeLabel={$t('Common.Dismiss', 'Dismiss')}
  >
    {error}
  </Banner>
{/if}

{#if loading && !readiness}
  <div class="flex items-center gap-2 text-small text-muted-foreground" data-testid="template-readiness-loading">
    <span>{$t('Import.TemplateReadiness.Checking', 'Checking Kanizu GIS template readiness…')}</span>
  </div>
{:else if readiness}
  {#if isReady}
    <div class="flex items-center justify-between gap-2" data-testid="template-readiness-ready">
      <Chip tone="success" icon="circle-check">
        {$t('Import.TemplateReadiness.Ready', 'Kanizu GIS template ready')}
      </Chip>
    </div>
  {:else if acknowledged}
    <div class="flex flex-wrap items-center justify-between gap-2" data-testid="template-readiness-acknowledged">
      <Chip tone="warning" icon="triangle-alert">
        {$t('Import.TemplateReadiness.ContinuingAnyway', 'Kanizu GIS template incomplete — continuing anyway')}
      </Chip>
      <Button variant="ghost" size="sm" onclick={() => (acknowledged = false)}>
        {$t('Import.TemplateReadiness.ShowDetails', 'Details')}
      </Button>
    </div>
  {:else}
    <div data-testid="template-readiness-alert">
      <Banner
        tone="warning"
        title={readiness.status === 'not_prepared'
          ? $t('Import.TemplateReadiness.NotPrepared.Title', 'Kanizu GIS template is not prepared on this model')
          : $t('Import.TemplateReadiness.NeedsAttention.Title', 'Kanizu GIS template needs attention')}
      >
        <p class="text-small text-foreground/90">
          {#if preparedPartial}
            {$t(
              'Import.TemplateReadiness.PreparedPartial',
              'In-place model preparation finished. Remaining item(s) require a Starter Kit (.rte) or project setup.'
            )}
          {:else if readiness.status === 'not_prepared'}
            {$t(
              'Import.TemplateReadiness.NotPrepared.Description',
              'Prepare the active model before authoring GIS geometry so standard parameters, floor types, and export views are ready.'
            )}
          {:else}
            {$t(
              'Import.TemplateReadiness.NeedsAttention.Description',
              'The Kanizu GIS standard is partially configured, but the following item(s) still need attention:'
            )}
          {/if}
        </p>

        {#if readiness.missingItems.length > 0}
          <ul class="mt-1.5 ml-4 list-disc space-y-0.5 text-small text-foreground/90" data-testid="template-readiness-missing">
            {#each readiness.missingItems as item (item.id)}
              <li>
                <span class="font-medium text-foreground">{itemLabel(item)}</span>
              </li>
            {/each}
          </ul>
        {/if}

        {#if readiness.missingGisAreaScheme}
          <p class="mt-1.5 text-small text-foreground/85" data-testid="template-readiness-gis-area-note">
            {$t(
              'Import.TemplateReadiness.GisAreaNote',
              "AreaScheme 'GIS Area' cannot be created in-place by Prepare current model — start from a Kanizu Starter Kit (.rte) if you need GIS Area plans."
            )}
          </p>
        {/if}

        {#if readiness.isReadOnly}
          <p class="mt-1.5 text-small text-foreground/85">
            {$t(
              'Import.TemplateReadiness.ReadOnlyNote',
              'This model is read-only, so Prepare current model is unavailable.'
            )}
          </p>
        {/if}

        {#snippet actions()}
          {#if readiness?.canPrepareTemplate}
            <Button
              variant="primary"
              size="sm"
              icon="layers"
              onclick={prepareCurrentModel}
              disabled={preparing}
              busy={preparing}
            >
              {preparing
                ? $t('Import.TemplateReadiness.Preparing', 'Preparing model…')
                : $t('Import.TemplateReadiness.PrepareAction', 'Prepare current model')}
            </Button>
          {/if}
          <Button
            variant="secondary"
            size="sm"
            icon="list-checks"
            onclick={openGisStandard}
            disabled={preparing}
          >
            {$t('Import.TemplateReadiness.OpenGisStandard', 'Open GIS standard')}
          </Button>
          <Button
            variant="ghost"
            size="sm"
            onclick={continueAnyway}
            disabled={preparing}
          >
            {$t('Import.TemplateReadiness.ContinueAnyway', 'Continue anyway')}
          </Button>
        {/snippet}
      </Banner>
    </div>
  {/if}
{/if}
