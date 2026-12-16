<!--
  The Cesium ion access token, as Settings and the imports that need it show it. The token goes to the host
  when saved and is never shown again: the field says whether one is saved and lets the user replace or remove it.
-->
<script lang="ts">
  import { onMount } from 'svelte'
  import { BridgeError } from '$lib/bridge/rpc'
  import { t } from '$lib/i18n'
  import { Button, Field, Input } from '$lib/kit'
  import { INVALID_TOKEN_CODE, clearIonToken, ionToken, loadIonToken, saveIonToken } from './ionToken'

  let { id }: { id: string } = $props()

  let draft = $state('')
  let replacing = $state(false)
  let busy = $state(false)
  let error = $state<string | null>(null)
  const editing = $derived(!$ionToken.hasToken || replacing)

  onMount(() => {
    void loadIonToken()
  })

  async function run(work: () => Promise<void>) {
    busy = true
    error = null
    try {
      await work()
      draft = ''
      replacing = false
    } catch (err) {
      error = err instanceof BridgeError && err.code === INVALID_TOKEN_CODE
        ? $t('Settings.Ion.Invalid', 'That is not a Cesium ion access token. Paste it as one line with no spaces.')
        : $t('Settings.Ion.Unavailable', 'The token could not be saved on this computer.')
    } finally {
      busy = false
    }
  }

  const save = () => (draft.trim() ? run(() => saveIonToken(draft)) : undefined)
  const remove = () => run(clearIonToken)
</script>

<Field label={$t('Import.Osm.TokenLabel', 'Cesium Ion Access Token')} {id} {error} hint={$t('Import.Osm.TokenHelp', 'Get a free token at ion.cesium.com')}>
  {#if $ionToken.known}
    <p class="text-small text-muted-foreground" aria-live="polite">
      {$ionToken.hasToken ? $t('Settings.Ion.Saved', 'A token is saved.') : $t('Settings.Ion.None', 'No token is saved.')}
    </p>
  {/if}
  {#if editing}
    <div class="flex min-w-0 items-center gap-2">
      <Input
        {id}
        type="password"
        mono
        autocomplete="off"
        invalid={!!error}
        aria-describedby={error ? `${id}-error` : undefined}
        bind:value={draft}
        placeholder={$t('Import.Osm.TokenPlaceholder', 'Paste your Cesium Ion token...')}
        onkeydown={(event) => { if (event.key === 'Enter') void save() }}
      />
      <Button variant="primary" {busy} disabled={!draft.trim()} onclick={save}>{$t('Settings.Ion.Save', 'Save token')}</Button>
      {#if replacing}
        <Button variant="ghost" disabled={busy} onclick={() => { replacing = false; draft = ''; error = null }}>{$t('Common.Cancel', 'Cancel')}</Button>
      {/if}
    </div>
  {:else}
    <div class="flex flex-wrap items-center gap-2">
      <Button size="sm" disabled={busy} onclick={() => { replacing = true }}>{$t('Settings.Ion.Replace', 'Replace')}</Button>
      <Button size="sm" variant="ghost" {busy} onclick={remove}>{$t('Settings.Ion.Remove', 'Remove')}</Button>
    </div>
  {/if}
</Field>
