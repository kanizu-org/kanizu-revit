<!--
  Settings: a card over the page in use, never a page of its own, so closing it leaves the page and its tab
  as they were. Appearance applies to every Kanizu window at once. Colours come from the generated tokens.
-->
<script lang="ts">
  import { i18n, currentLanguage, t } from '$lib/i18n'
  import { Dialog, Field, Segmented } from '$lib/kit'
  import { theme, type Theme } from '$lib/ui/theme'

  let { open = $bindable(false) }: { open?: boolean } = $props()
</script>

<Dialog bind:open title={$t('Settings.Title', 'Settings')} size="lg" closeLabel={$t('Common.Close', 'Close')}>
  <div class="grid gap-3 pb-2 sm:grid-cols-2">
    <section class="flex flex-col gap-4 rounded-card border border-border bg-card p-3" aria-labelledby="settings-appearance">
      <h3 id="settings-appearance" class="text-body font-semibold text-foreground">{$t('Settings.Appearance', 'Appearance')}</h3>
      <Field label={$t('Settings.Theme', 'Theme')} hint={$t('Settings.Theme.Hint', 'System follows the Windows light or dark app setting.')}>
        <Segmented
          label={$t('Settings.Theme', 'Theme')}
          value={$theme}
          options={[
            { value: 'system', label: $t('Theme.System', 'System') },
            { value: 'light', label: $t('Theme.Light', 'Light'), icon: 'sun' },
            { value: 'dark', label: $t('Theme.Dark', 'Dark'), icon: 'moon' }
          ]}
          onchange={(value: Theme) => theme.set(value)}
        />
      </Field>
      <Field label={$t('Settings.Language', 'Language')}>
        <Segmented
          label={$t('Settings.Language', 'Language')}
          value={$currentLanguage}
          options={[
            { value: 'english', label: 'English' },
            { value: 'japanese', label: '日本語' }
          ]}
          onchange={(language) => i18n.setLanguage(language)}
        />
      </Field>
    </section>

    <section class="flex flex-col gap-2 rounded-card border border-border bg-card p-3" aria-labelledby="settings-updates">
      <h3 id="settings-updates" class="text-body font-semibold text-foreground">{$t('Settings.Updates', 'Updates and help')}</h3>
      <p class="text-small text-muted-foreground">{$t('Settings.Updates.Hint', 'Updates on the Kanizu Revit tab looks for a newer Kanizu Revit. Nothing is installed without your OK.')}</p>
      <p class="text-small text-muted-foreground">{$t('Settings.Help.Hint', 'Help on the same tab explains the five jobs and the tools that work without this window.')}</p>
    </section>
  </div>
</Dialog>
