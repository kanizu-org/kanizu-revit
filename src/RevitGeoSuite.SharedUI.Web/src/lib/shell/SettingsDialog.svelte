<!--
  Settings: a card over the page in use, never a page of its own, so closing it leaves the page and its tab
  as they were. Appearance applies to every Kanizu window at once. Colours come from the generated tokens.
-->
<script lang="ts">
  import { request } from '$lib/bridge/rpc'
  import type { UpdatesCheckResponse } from '$lib/bridge/contracts.generated'
  import { i18n, currentLanguage, t } from '$lib/i18n'
  import { Banner, Button, Dialog, Field, Segmented } from '$lib/kit'
  import IonTokenField from '$lib/settings/IonTokenField.svelte'
  import { updateMessage } from '$lib/settings/updateCheck'
  import { textScale, TEXT_SCALES, type TextScale } from '$lib/ui/textScale'
  import { theme, type Theme } from '$lib/ui/theme'

  let { open = $bindable(false) }: { open?: boolean } = $props()

  // undefined before the first check; null when the host could not answer.
  let checking = $state(false)
  let checked = $state<UpdatesCheckResponse | null | undefined>(undefined)
  const update = $derived(checked === undefined ? null : updateMessage(checked, $t))

  async function checkNow() {
    checking = true
    try {
      checked = await request('updates.check', {})
    } catch {
      checked = null
    } finally {
      checking = false
    }
  }
</script>

<Dialog bind:open title={$t('Settings.Title', 'Settings')} size="lg" closeLabel={$t('Common.Close', 'Close')}>
  <div class="grid gap-3 pb-2 sm:grid-cols-2">
    <section class="flex flex-col gap-4 rounded-card border border-border bg-card p-3" aria-labelledby="settings-appearance">
      <h3 id="settings-appearance" class="text-body font-semibold text-foreground">{$t('Settings.Appearance', 'Appearance')}</h3>
      <Field label={$t('Settings.Theme', 'Theme')} hint={$t('Settings.Theme.Hint', 'Match Revit follows Revit\'s light or dark theme.')}>
        <Segmented
          label={$t('Settings.Theme', 'Theme')}
          value={$theme}
          options={[
            { value: 'revit', label: $t('Theme.MatchRevit', 'Match Revit') },
            { value: 'light', label: $t('Theme.Light', 'Light'), icon: 'sun' },
            { value: 'dark', label: $t('Theme.Dark', 'Dark'), icon: 'moon' }
          ]}
          onchange={(value: Theme) => theme.set(value)}
        />
      </Field>
      <Field label={$t('Settings.TextSize', 'Text size')}>
        <Segmented
          label={$t('Settings.TextSize', 'Text size')}
          value={$textScale}
          options={TEXT_SCALES.map((scale) => ({ value: scale, label: `${scale}%` }))}
          onchange={(value: TextScale) => textScale.set(value)}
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
      <p class="text-small text-muted-foreground">{$t('Settings.Updates.Hint', 'Check now looks for a newer Kanizu Revit, as Updates on the Kanizu Revit tab does. Nothing is installed without your OK.')}</p>
      <div>
        <Button icon="refresh-cw" busy={checking} onclick={checkNow}>{$t('Settings.Updates.CheckNow', 'Check now')}</Button>
      </div>
      {#if checking}
        <p class="text-small text-muted-foreground" role="status">{$t('Settings.Updates.Checking', 'Checking for a newer Kanizu Revit…')}</p>
      {:else if update}
        <Banner tone={update.tone}>
          {#each update.lines as line (line)}<p>{line}</p>{/each}
        </Banner>
      {/if}
      <p class="text-small text-muted-foreground">{$t('Settings.Help.Hint', 'Help on the same tab explains the five jobs and the tools that work without this window.')}</p>
    </section>

    <section class="flex flex-col gap-2 rounded-card border border-border bg-card p-3 sm:col-span-2" aria-labelledby="settings-ion">
      <h3 id="settings-ion" class="text-body font-semibold text-foreground">{$t('Settings.Ion', 'Cesium ion')}</h3>
      <p class="text-small text-muted-foreground">{$t('Settings.Ion.Hint', 'OSM Buildings and PLATEAU terrain imports use this access token. It is kept on this computer, protected for your Windows account, and never in the page or the model.')}</p>
      <IonTokenField id="settings-ion-token" />
    </section>
  </div>
</Dialog>
