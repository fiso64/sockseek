<script lang="ts">
  import Icon from '../../components/Icon.svelte';
  import { onMount, untrack } from 'svelte';
  import Modal from '../../components/Modal.svelte';
  import SettingsRows from '../../components/SettingsRows.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import SearchConfigPanel from '../../components/SearchConfigPanel.svelte';
  import DownloadOptionsPanel from '../../components/DownloadOptionsPanel.svelte';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';
  import { createEmptySearchConditions } from '../search/config-state';
  import { conditionsSectionDiffers, conditionsSectionSet, dropInheritedEdits, mergeSearchSettings, nextConditionSession, replaceConditionsSection, searchConditionsPatchForFamily, type ConditionSession } from '../search/config-mapping';
  import { buildDownloadOptionsPatch, downloadOptionsFromResolved, mergeSettingsPatch, type DownloadOptions } from '../jobs/download-options';

  type Wishlist = Schema<'WishlistDto'>;
  let { wishlist, deleting = false, onclose, onsaved, ondeleted }: {
    /** The wishlist to change; none creates one. */
    wishlist: Wishlist | null;
    /** Opens asking whether to delete it. */
    deleting?: boolean;
    onclose: () => void;
    onsaved: (wishlist: Wishlist) => void;
    ondeleted: (wishlistId: string) => void;
  } = $props();

  // svelte-ignore state_referenced_locally
  const saved = wishlist?.settings;
  let name = $state(saved?.name ?? '');
  let onFound = $state(saved?.onFound ?? 'Download');
  let automatic = $state(saved?.automatic ?? true);
  let searchOnAdd = $state(saved?.searchOnAdd ?? true);
  let exportPath = $state(saved?.exportPath ?? '');
  let conditions = $state<ConditionSession | null>(null);
  // As for the conditions: the daemon's settings, those with this wishlist's own on top, and the edited values.
  let download = $state<{ defaults: DownloadOptions; carried: DownloadOptions; values: DownloadOptions } | null>(null);
  const capabilities = { albumFolderEnrichment: true, playlistOutput: true, nameFormat: true, libraryCheck: true };
  // What every item starts from: one row a section, as the
  // automatic download dialog has them. Download options mean nothing while a wishlist only searches.
  type Section = 'filtering' | 'ranking' | 'download';
  let section = $state<Section | null>(null);
  let downloadChanged = $derived.by(() => {
    if (!download) return false;
    const patch = buildDownloadOptionsPatch(download.values, download.defaults, capabilities);
    return patch.outputParentDir != null || Object.keys(patch.downloadSettings ?? {}).length > 0;
  });
  let sections = $derived([
    { id: 'filtering' as const, label: 'Filtering', customized: Boolean(conditions && conditionsSectionDiffers(conditions.values, conditions.defaults, 'filtering')),
      clearable: Boolean(conditions && conditionsSectionSet(conditions.values, 'filtering')) },
    { id: 'ranking' as const, label: 'Ranking', customized: Boolean(conditions && conditionsSectionDiffers(conditions.values, conditions.defaults, 'ranking')),
      clearable: Boolean(conditions && conditionsSectionSet(conditions.values, 'ranking')) },
    ...(onFound === 'Download' ? [{ id: 'download' as const, label: 'Download',
      customized: downloadChanged }] : []),
  ]);
  function reset(which: Section): void {
    if (which === 'download') { if (download) download.values = { ...download.defaults }; }
    else if (conditions) conditions.values = replaceConditionsSection(conditions.values, which, conditions.defaults, true);
  }
  function clear(which: Section): void {
    if (conditions && which !== 'download') conditions.values = replaceConditionsSection(conditions.values, which, createEmptySearchConditions(), true);
  }
  let settingsError = $state<Error | null>(null);
  let error = $state<Error | null>(null);
  let busy = $state(false);
  let confirmingDelete = $state(untrack(() => deleting));

  onMount(() => {
    const abort = new AbortController();
    void (async () => {
      try {
        const resolved = await daemonApi.resolveEffectiveSettings({ job: { kind: 'Extract', input: '', inputType: 'string' },
          options: { profileNames: [...(saved?.profileNames ?? [])] } }, abort.signal);
        if (!resolved.settings.values.search) throw new Error('The daemon did not return resolved search settings.');
        conditions = nextConditionSession(null, resolved.settings.values.search, { searchSettings: saved?.downloadSettings?.search ?? undefined });
        const carried = downloadOptionsFromResolved({ ...resolved.settings, values: mergeSettingsPatch(resolved.settings.values, saved?.downloadSettings ?? {}) });
        download = { defaults: downloadOptionsFromResolved(resolved.settings), carried, values: { ...carried } };
      } catch (cause) {
        if (!abort.signal.aborted) settingsError = cause instanceof Error ? cause : new Error(String(cause));
      }
    })();
    return () => abort.abort();
  });

  async function act(action: () => Promise<void>): Promise<void> {
    busy = true;
    error = null;
    try { await action(); }
    catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
    finally { busy = false; }
  }

  /** What was changed from the settings the wishlist had, or from its defaults. */
  function changesFrom(start: 'carried' | 'defaults'): Schema<'DownloadSettingsPatchDto'> {
    const changes: Schema<'DownloadSettingsPatchDto'> = {};
    if (download) {
      // An emptied directory means the default one.
      const values = { ...download.values, outputParentDir: download.values.outputParentDir || download.defaults.outputParentDir };
      const patch = buildDownloadOptionsPatch(values, download[start], capabilities);
      Object.assign(changes, patch.downloadSettings);
      if (patch.outputParentDir != null) changes.output = { ...changes.output, parentDir: patch.outputParentDir };
    }
    if (conditions) {
      const search = searchConditionsPatchForFamily('mixed', conditions[start], conditions.values);
      if (Object.keys(search).length) changes.search = mergeSearchSettings(changes.search ?? undefined, search);
    }
    return changes;
  }

  const save = () => act(async () => {
    const edits = changesFrom('carried');
    const downloadSettings = dropInheritedEdits(mergeSettingsPatch(saved?.downloadSettings ?? undefined, edits), edits, changesFrom('defaults'));
    const settings: Schema<'WishlistSettingsDto'> = { name: name.trim(), onFound, automatic, searchOnAdd, exportPath: exportPath.trim() || null, profileNames: saved?.profileNames,
      downloadSettings: Object.keys(downloadSettings).length ? downloadSettings : null };
    onsaved(wishlist ? await daemonApi.updateWishlist(wishlist.wishlistId, settings) : await daemonApi.createWishlist(settings));
  });

  // The dialog is headed by the wishlist's name, which is renamed in place. A new wishlist has a name field instead.
  let renaming = $state(false);
  let nameBefore = '';
  function rename(): void {
    nameBefore = name;
    renaming = true;
  }
  function nameKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && !event.ctrlKey && !event.isComposing) { event.preventDefault(); if (name.trim()) finishRename(); }
    else if (event.key === 'Escape') {
      // Escape gives the name back, not the dialog up.
      event.preventDefault();
      event.stopPropagation();
      name = nameBefore;
      finishRename();
    }
  }
  // The keyboard returns to the pencil it renamed from.
  let renamedByKey = false;
  function finishRename(): void {
    renamedByKey = true;
    renaming = false;
  }
  const focusOnMount = (input: HTMLInputElement) => { input.focus(); input.select(); };
  const focusAfterRename = (button: HTMLButtonElement) => { if (renamedByKey) button.focus(); renamedByKey = false; };

  const remove = () => act(async () => {
    await daemonApi.deleteWishlist(wishlist!.wishlistId);
    ondeleted(wishlist!.wishlistId);
  });
</script>

<Modal title={saved ? name.trim() || saved.name : 'New wishlist'} heading={saved ? title : undefined} top flush focusField={!saved} locked={busy} {onclose}>
  <div class="wishlist-settings" class:new={!saved} data-testid="wishlist-settings">
    {#if !saved}
      <label class="wishlist-settings-name"><span>Name</span><input class="field" type="text" data-testid="wishlist-name" bind:value={name} use:focusOnMount /></label>
    {/if}
    <div class="wishlist-settings-panel">
      <!-- One row per setting, as the System settings list them: what it does on the left, its control on the right. -->
      <ul class="panel inset setting-rows">
        <li>
          <div>
            <div class="setting-title"><strong>Mode</strong></div>
            <p>{onFound === 'SearchOnly' ? 'Keeps the results on each item for you to choose from. Songs and albums only.' : 'Downloads the best match automatically.'}</p>
          </div>
          <div class="segmented-control" role="group" aria-label="Mode">
            <button type="button" data-testid="wishlist-on-found-download" class:active={onFound === 'Download'} aria-pressed={onFound === 'Download'} onclick={() => (onFound = 'Download')}>Download</button>
            <button type="button" data-testid="wishlist-on-found-search-only" class:active={onFound === 'SearchOnly'} aria-pressed={onFound === 'SearchOnly'} onclick={() => { onFound = 'SearchOnly'; if (section === 'download') section = null; }}>Search only</button>
          </div>
        </li>
        {@render toggle('wishlist-automatic', 'Run automatically', 'Searches for one item each time the Soulseek server allows a wishlist search. When off, the wishlist runs only when you press Run now.',
          automatic, () => (automatic = !automatic))}
        {@render toggle('wishlist-search-on-add', 'Search on add', 'Runs a search as soon as an item is added. When off, a new item waits for the next run.',
          searchOnAdd, () => (searchOnAdd = !searchOnAdd))}
        <li class="wishlist-export">
          <div>
            <div class="setting-title"><label for="wishlist-export">Export to file</label></div>
            <p>Keeps a list file up to date with the items still wanted. Notes are included as comments.</p>
            {#if wishlist?.exportError && exportPath.trim() === saved?.exportPath}<p class="wishlist-export-error" role="alert">{wishlist.exportError}</p>{/if}
          </div>
          <input id="wishlist-export" data-testid="wishlist-export" class="field" type="text" autocomplete="off" spellcheck="false" placeholder="Full path on the daemon's machine" bind:value={exportPath} />
        </li>
      </ul>
      <h3 class="wishlist-settings-heading">Settings</h3>
      {#if settingsError}<p role="alert">{settingsError.message}</p>
      {:else if !conditions || !download}<LoadingIndicator label="Loading effective settings" />
      {:else}
        <SettingsRows id="wishlist-settings" testId="wishlist-settings" {sections} bind:open={section} disabled={busy} onreset={reset} onclear={clear}>
          {#snippet panel(shown)}
            {#if shown === 'download'}
              <DownloadOptionsPanel bind:value={download!.values} {capabilities} />
            {:else}
              <SearchConfigPanel showActions={false} mode="track" configurationFamily="mixed" bind:conditions={conditions!.values}
                loadDefaults={() => conditions!.defaults} section={shown === 'filtering' ? 'conditions' : 'ranking'} embedded automatic singleItem={false} />
            {/if}
          {/snippet}
        </SettingsRows>
      {/if}
    </div>
    <!-- Outside what scrolls, so that a refused save always says why. -->
    {#if error}<p class="mutation-status rejected wishlist-settings-error" role="alert">{error.message}</p>{/if}
    <footer class="wishlist-settings-footer">
      {#if wishlist && confirmingDelete}
        <span class="wishlist-settings-confirm">Delete this wishlist and its items?</span>
        <button type="button" class="button action-button" disabled={busy} onclick={() => (confirmingDelete = false)}>Cancel</button>
        <button type="button" class="button primary danger action-button" data-testid="wishlist-delete-confirm" disabled={busy} onclick={() => void remove()}>Delete wishlist</button>
      {:else}
        {#if wishlist}<button type="button" class="button quiet danger action-button" data-testid="wishlist-delete" disabled={busy} onclick={() => (confirmingDelete = true)}>Delete wishlist</button>{/if}
        <button type="button" class="button primary action-button" data-testid="wishlist-save" aria-keyshortcuts="Control+Enter" disabled={busy || !name.trim()} onclick={() => void save()}>{wishlist ? 'Save' : 'Create wishlist'}</button>
      {/if}
    </footer>
  </div>
</Modal>

<!-- The switch is the keyboard control; the row is a larger target for the pointer. -->
{#snippet toggle(testId: string, title: string, detail: string, on: boolean, flip: () => void)}
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
  <li class="toggles" onclick={(event) => { if (!(event.target as Element).closest('button')) flip(); }}>
    <div><div class="setting-title"><strong>{title}</strong></div><p>{detail}</p></div>
    <button type="button" class="choice setting-switch" role="switch" data-testid={testId} aria-label={title} aria-checked={on} onclick={flip}>
      <span class="switch large" class:on aria-hidden="true"></span>
    </button>
  </li>
{/snippet}

{#snippet title()}
  <span class="wishlist-settings-title">
    {#if renaming}
      <input class="field" type="text" data-testid="wishlist-name" aria-label="Wishlist name" bind:value={name}
        use:focusOnMount onkeydown={nameKeydown} onblur={() => { if (name.trim()) renaming = false; }} />
    {:else}
      <span>{name}</span>
      <button type="button" class="button quiet" data-testid="wishlist-rename" aria-label="Rename wishlist" title="Rename" disabled={busy} onclick={rename} use:focusAfterRename><Icon name="pencil" /></button>
    {/if}
  </span>
{/snippet}
