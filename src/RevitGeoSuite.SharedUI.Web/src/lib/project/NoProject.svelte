<script lang="ts">
  import { t } from '$lib/i18n'
  import { Icon } from '$lib/kit'

  // Shown in place of a page that works on the open project when Revit has none, or while the
  // first snapshot is still being read. Nothing here can change a model.
  let { loading = false, hint }: { loading?: boolean; hint?: string } = $props()
</script>

{#if loading}
  <p class="text-small text-muted-foreground" role="status">{$t('Project.Reading', 'Reading the project…')}</p>
{:else}
  <div class="flex flex-col items-center gap-2 px-6 py-12 text-center" role="status" data-testid="no-project">
    <span class="flex h-10 w-10 items-center justify-center rounded-full bg-muted text-muted-foreground">
      <Icon name="building-2" size={20} />
    </span>
    <h2 class="text-title font-semibold text-foreground">{$t('Project.None.Title', 'No project is open')}</h2>
    <p class="max-w-md text-body text-muted-foreground">
      {hint ?? $t('Project.None.Hint', 'Open a Revit project to see what it is set up for. To start a new station project, use New project or Sync from Kanizu on the Revit ribbon.')}
    </p>
    <a href="#/project/new" class="inline-flex h-7 items-center rounded-control bg-primary px-3 text-body font-medium text-primary-foreground hover:bg-primary/90">
      {$t('Project.None.NewProject', 'New project')}
    </a>
    <a href="#/sync/bundle" class="inline-flex h-7 items-center rounded-control border border-border bg-card px-3 text-body font-medium hover:bg-muted">
      {$t('Project.None.SyncBundle', 'Sync from Kanizu bundle')}
    </a>
  </div>
{/if}
